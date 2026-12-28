using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GpuTdrBenchOmega2
{
    // UE5-style 4K frame: GPU culling + ExecuteIndirect, 64-bit atomic software raster, shadow map, 4-target G-buffer with
    // 64 streamed 4K BC7 textures, async ray-traced GI, compute lighting, async bloom + temporal pass, present.
    // Eight submissions per frame across DIRECT / COMPUTE / COPY, joined by GPU-side fence waits.
    // All work is bounded and every shared resource is synchronised, so a hang is not an artefact of an endless shader or a race.
    internal sealed partial class Dx12OmegaEngine
    {
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandSignatureDel(IntPtr dev, IntPtr desc, IntPtr rootSig, ref Guid riid, out IntPtr sig);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ExecuteIndirectDel(IntPtr list, IntPtr sig, uint maxCount, IntPtr args, ulong argOff, IntPtr count, ulong countOff);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyTextureRegionDel(IntPtr list, IntPtr dst, uint x, uint y, uint z, IntPtr src, IntPtr box);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetDescHeapsDel(IntPtr list, uint n, [In] IntPtr[] heaps);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetTableDel(IntPtr list, uint idx, ulong gpuHandle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetGpuHandleDel(IntPtr heap, out ulong handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ViewDel(IntPtr dev, IntPtr res, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dest);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UavViewDel(IntPtr dev, IntPtr res, IntPtr counter, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dest);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ClearDsvDel(IntPtr list, D3D12_CPU_DESCRIPTOR_HANDLE dsv, int flags, float depth, byte stencil, uint numRects, IntPtr rects);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OMSetTargetsDel(IntPtr list, uint num, [In] D3D12_CPU_DESCRIPTOR_HANDLE[] rtvs, int single, [In] D3D12_CPU_DESCRIPTOR_HANDLE[] dsv);

        private const uint UW = 3840, UH = 2160, ShadowSize = 4096, TexSize = 4096;
        private const int TexCount = 64, TexSets = 4, PerSet = TexCount / TexSets, TexMips = 11, BloomMips = 6;
        private const int NPSR = 0x40, PSR = 0x80, DEPTH_WRITE = 0x10, RT = 0x4, UAVS = 0x8;
        private const int SrvTex = 32, UavBase = 128, MaxClusters = 32768;
        private const uint F_RGBA16F = 10, F_RGB10A2 = 24, F_RG16F = 34, F_R32T = 39, F_D32 = 40, F_R32F = 41, F_BC7 = 98;

        private IntPtr _uRoot, _uHeap, _uRtvHeap, _uDsvHeap, _uSig;
        private ulong _uSrvTable, _uUavTable; private uint _uInc;
        private D3D12_CPU_DESCRIPTOR_HANDLE[] _uRtv = new D3D12_CPU_DESCRIPTOR_HANDLE[4];
        private D3D12_CPU_DESCRIPTOR_HANDLE _uDsvDepth, _uDsvShadow;
        private IntPtr[] _gb = new IntPtr[4], _hist = new IntPtr[2], _tex = new IntPtr[TexCount], _gi = new IntPtr[FramesInFlight];
        private IntPtr _depth, _shadow, _hdr, _bloom, _args, _vis;
        private IntPtr _pCull, _pReset, _pVisClear, _pSwRaster, _pGi, _pLight, _pBloom, _pTaa, _pShadow, _pGbuf, _pTone;
        private IntPtr[] _uaD = new IntPtr[FramesInFlight * 5], _ulD = new IntPtr[FramesInFlight * 5];
        private IntPtr[] _uaA = new IntPtr[FramesInFlight * 2], _ulA = new IntPtr[FramesInFlight * 2];
        private ulong _uPrevAsync, _uPrevCopy;
        private uint _uFrame;
        public double UeScale = 0.25;
        public double UeRes = 1.0;  // internal render scale; low values keep power down so clocks can rise
        public uint UeParticles; // explosion quads drawn over the lit scene
        private IntPtr _pBoom; private D3D12_CPU_DESCRIPTOR_HANDLE _uRtvHdr;
        public uint UeFiller;   // bounded narrow-shader iterations after each frame; keeps clocks high instead of idling
        public long UeSubmissions, UeQueueWaits;

        // ---- setup ----------------------------------------------------------------------------------
        private void InitUe()
        {
            CreateLists(D3D12_COMMAND_LIST_TYPE_DIRECT, "UeDirect", _uaD, _ulD);
            CreateLists(D3D12_COMMAND_LIST_TYPE_COMPUTE, "UeAsync", _uaA, _ulA);
            CreateUeRootSignature();

            uint[] gf = { F_RGB10A2, DXGI_FORMAT_R8G8B8A8_UNORM, F_RGBA16F, F_RG16F };
            for (int i = 0; i < 4; i++) _gb[i] = Tex(UW, UH, 1, gf[i], 1, NPSR, IntPtr.Zero, "GBuffer" + i);
            IntPtr clr = Marshal.AllocHGlobal(20);
            for (int i = 0; i < 20; i += 4) Marshal.WriteInt32(clr, i, 0);
            Marshal.WriteInt32(clr, 0, (int)F_D32); Marshal.WriteInt32(clr, 4, 0x3F800000); // depth 1.0
            _depth = Tex(UW, UH, 1, F_R32T, 2, NPSR, clr, "SceneDepth");
            _shadow = Tex(ShadowSize, ShadowSize, 1, F_R32T, 2, NPSR, clr, "ShadowMap");
            Marshal.FreeHGlobal(clr);
            _hdr = Tex(UW, UH, 1, F_RGBA16F, 5, NPSR, IntPtr.Zero, "SceneColor");
            _hist[0] = Tex(UW, UH, 1, F_RGBA16F, 4, NPSR, IntPtr.Zero, "History0");
            _hist[1] = Tex(UW, UH, 1, F_RGBA16F, 4, NPSR, IntPtr.Zero, "History1");
            _bloom = Tex(UW / 2, UH / 2, BloomMips, F_RGBA16F, 4, NPSR, IntPtr.Zero, "Bloom");
            for (int i = 0; i < TexCount; i++) _tex[i] = Tex(TexSize, TexSize, TexMips, F_BC7, 0, D3D12_RESOURCE_STATE_COMMON, IntPtr.Zero, "Stream" + i);
            for (int i = 0; i < FramesInFlight; i++) _gi[i] = CreateBuffer(960UL * 540 * 16, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, "GI" + i);
            _args = CreateBuffer(256 + MaxClusters * 20UL, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, "IndirectArgs");
            _vis = CreateBuffer((ulong)UW * UH * 8, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, "VisBuffer64");

            CreateUeViews();
            CreateUeCommandSignature();

            _pReset = UeCs(UeReset, "cs_6_5"); _pCull = UeCs(UeCull, "cs_6_5");
            _pVisClear = UeCs(UeVisClear, "cs_6_6"); _pSwRaster = UeCs(UeSwRaster, "cs_6_6");
            _pGi = UeCs(UeGi, "cs_6_5"); _pLight = UeCs(UeLight, "cs_6_6");
            _pBloom = UeCs(UeBloom, "cs_6_5"); _pTaa = UeCs(UeTaa, "cs_6_5");
            _pShadow = UeGfx(UeGeometry, "VSShadow", null, new uint[0], F_D32);
            _pGbuf = UeGfx(UeGeometry, "VSMain", "PSMain", gf, F_D32);
            _pTone = UeGfx(UeTone, "VSMain", "PSMain", new[] { DXGI_FORMAT_R8G8B8A8_UNORM }, 0);
            _pBoom = UeGfx(UeBoom, "VSMain", "PSMain", new[] { F_RGBA16F }, 0, true);

            // Fill every texture before first use.
            for (int i = 0; i < TexCount; i += 4)
            {
                Begin(_allocCopy[0], _listCopy[0], "Texture fill");
                for (int k = i; k < i + 4; k++) RecordTextureUpload(_listCopy[0], k, (uint)k);
                Execute(_qCopy, _listCopy[0], _fenceCopy, ref _fvCopy, "Texture fill");
                Drain();
            }
            ThrowIfFailed(_fail, "UE setup: " + _failWhere);
        }

        private IntPtr Tex(uint w, uint h, int mips, uint fmt, int flags, int state, IntPtr clear, string name)
        {
            var hp = new D3D12_HEAP_PROPERTIES { Type = D3D12_HEAP_TYPE_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC { Dimension = 3, Width = w, Height = h, DepthOrArraySize = 1, MipLevels = (ushort)mips, Format = fmt, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Layout = 0, Flags = flags };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            ThrowIfFailed(Vtbl<CreateCommittedResourceDel>(_device, 27)(_device, ref hp, 0, ref rd, state, clear, ref iid, out res), "CreateTexture " + name);
            Name(res, name);
            return res;
        }

        private static void Ints(IntPtr p, int off, params int[] v) { for (int i = 0; i < v.Length; i++) Marshal.WriteInt32(p, off + i * 4, v[i]); }
        private static void Zero(IntPtr p, int bytes) { for (int i = 0; i < bytes; i += 4) Marshal.WriteInt32(p, i, 0); }

        // b0 = 16 constants, t0..t95 space1 textures, u0..u15 space1 textures, t0/t1/t2 root buffers, u0 root buffer
        private void CreateUeRootSignature()
        {
            IntPtr m = Marshal.AllocHGlobal(1024); Zero(m, 1024);
            IntPtr sig = IntPtr.Zero, err = IntPtr.Zero;
            try
            {
                IntPtr ranges = IntPtr.Add(m, 512), samplers = IntPtr.Add(m, 640);
                Ints(ranges, 0, 0, 96, 0, 1, 0); Ints(ranges, 20, 1, 16, 0, 1, 0);
                Ints(m, 0, 1); Ints(m, 8, 0, 0, 16);                                             // p0 constants
                Ints(m, 32, 0); Ints(m, 40, 1); Marshal.WriteIntPtr(m, 48, ranges);              // p1 SRV table
                Ints(m, 64, 0); Ints(m, 72, 1); Marshal.WriteIntPtr(m, 80, IntPtr.Add(ranges, 20)); // p2 UAV table
                Ints(m, 96, 3); Ints(m, 104, 0, 0);                                              // p3 root SRV t0
                Ints(m, 128, 3); Ints(m, 136, 1, 0);                                             // p4 root SRV t1
                Ints(m, 160, 4); Ints(m, 168, 0, 0);                                             // p5 root UAV u0
                const int maxLod = 0x7F7FFFFF;
                Ints(samplers, 0, 0x55, 1, 1, 1, 0, 16, 1, 0, 0, maxLod, 0, 0, 0);               // s0 aniso x16 wrap
                Ints(samplers, 52, 0x15, 3, 3, 3, 0, 1, 1, 0, 0, maxLod, 1, 0, 0);               // s1 linear clamp
                var rs = new D3D12_ROOT_SIGNATURE_DESC { NumParameters = 6, pParameters = m, NumStaticSamplers = 2, pStaticSamplers = samplers };
                int hr = D3D12SerializeRootSignature(ref rs, 1, out sig, out err);
                if (hr < 0) throw new Exception("UE root signature: " + (err != IntPtr.Zero ? Marshal.PtrToStringAnsi(Vtbl<BlobPtrDel>(err, 3)(err)) : hr.ToString("X8")));
                Guid iid = IID_ID3D12RootSignature;
                ThrowIfFailed(Vtbl<CreateRootSignatureDel>(_device, 16)(_device, 0, Vtbl<BlobPtrDel>(sig, 3)(sig), Vtbl<BlobSizeDel>(sig, 4)(sig), ref iid, out _uRoot), "CreateUeRS");
            }
            finally { Marshal.FreeHGlobal(m); SafeRelease(ref sig); SafeRelease(ref err); }
        }

        private IntPtr Heap(int type, uint n, int flags, out D3D12_CPU_DESCRIPTOR_HANDLE cpu)
        {
            Guid iid = IID_ID3D12DescriptorHeap; IntPtr h;
            var d = new D3D12_DESCRIPTOR_HEAP_DESC { Type = type, NumDescriptors = n, Flags = flags };
            ThrowIfFailed(Vtbl<CreateDescHeapDel>(_device, 14)(_device, ref d, ref iid, out h), "CreateHeap");
            Vtbl<GetCpuHandleDel>(h, 9)(h, out cpu);
            return h;
        }
        private static D3D12_CPU_DESCRIPTOR_HANDLE At(D3D12_CPU_DESCRIPTOR_HANDLE h, uint inc, int i) { return new D3D12_CPU_DESCRIPTOR_HANDLE { ptr = new UIntPtr(h.ptr.ToUInt64() + (ulong)i * inc) }; }

        private void CreateUeViews()
        {
            D3D12_CPU_DESCRIPTOR_HANDLE c, r, z; ulong gpu;
            _uHeap = Heap(0, 256, 1, out c); _uInc = Vtbl<GetDescIncSizeDel>(_device, 15)(_device, 0);
            Vtbl<GetGpuHandleDel>(_uHeap, 10)(_uHeap, out gpu);
            _uSrvTable = gpu; _uUavTable = gpu + (ulong)UavBase * _uInc;
            _uRtvHeap = Heap(2, 5, 0, out r); uint ri = Vtbl<GetDescIncSizeDel>(_device, 15)(_device, 2);
            _uDsvHeap = Heap(3, 2, 0, out z); uint zi = Vtbl<GetDescIncSizeDel>(_device, 15)(_device, 3);
            for (int i = 0; i < 4; i++) { _uRtv[i] = At(r, ri, i); Vtbl<ViewDel>(_device, 20)(_device, _gb[i], IntPtr.Zero, _uRtv[i]); }
            _uRtvHdr = At(r, ri, 4); Vtbl<ViewDel>(_device, 20)(_device, _hdr, IntPtr.Zero, _uRtvHdr);
            IntPtr d = Marshal.AllocHGlobal(64);
            try
            {
                Zero(d, 64); Ints(d, 0, (int)F_D32, 3, 0, 0);
                _uDsvDepth = At(z, zi, 0); _uDsvShadow = At(z, zi, 1);
                Vtbl<ViewDel>(_device, 21)(_device, _depth, d, _uDsvDepth); Vtbl<ViewDel>(_device, 21)(_device, _shadow, d, _uDsvShadow);

                IntPtr[] plain = { _gb[0], _gb[1], _gb[2], _gb[3], null0, _hdr, _hist[0], _hist[1] };
                for (int i = 0; i < plain.Length; i++) if (plain[i] != IntPtr.Zero) Vtbl<ViewDel>(_device, 18)(_device, plain[i], IntPtr.Zero, At(c, _uInc, i));
                Zero(d, 64); Ints(d, 0, (int)F_R32F, 4, 0x1688); Ints(d, 16, 0, 1);
                Vtbl<ViewDel>(_device, 18)(_device, _depth, d, At(c, _uInc, 4)); Vtbl<ViewDel>(_device, 18)(_device, _shadow, d, At(c, _uInc, 8));
                for (int i = 0; i < BloomMips; i++) { Zero(d, 64); Ints(d, 0, (int)F_RGBA16F, 4, 0x1688); Ints(d, 16, i, 1); Vtbl<ViewDel>(_device, 18)(_device, _bloom, d, At(c, _uInc, 10 + i)); }
                for (int i = 0; i < TexCount; i++) Vtbl<ViewDel>(_device, 18)(_device, _tex[i], IntPtr.Zero, At(c, _uInc, SrvTex + i));

                IntPtr[] uavs = { _hdr, _hist[0], _hist[1] };
                for (int i = 0; i < 3; i++) Vtbl<UavViewDel>(_device, 19)(_device, uavs[i], IntPtr.Zero, IntPtr.Zero, At(c, _uInc, UavBase + i));
                for (int i = 0; i < BloomMips; i++) { Zero(d, 64); Ints(d, 0, (int)F_RGBA16F, 4, i, 0); Vtbl<UavViewDel>(_device, 19)(_device, _bloom, IntPtr.Zero, d, At(c, _uInc, UavBase + 4 + i)); }
            }
            finally { Marshal.FreeHGlobal(d); }
        }
        private static readonly IntPtr null0 = IntPtr.Zero;

        private void CreateUeCommandSignature()
        {
            // One root constant (cluster id) + Draw = 20 bytes per command
            IntPtr m = Marshal.AllocHGlobal(64); Zero(m, 64);
            try
            {
                Ints(m, 0, 20, 2); Marshal.WriteIntPtr(m, 8, IntPtr.Add(m, 32));
                Ints(m, 32, 5, 0, 0, 1); Ints(m, 48, 0);
                Guid iid = new Guid("c36a797c-ec80-4f0a-8985-a7b2475082d1");
                ThrowIfFailed(Vtbl<CreateCommandSignatureDel>(_device, 41)(_device, m, _uRoot, ref iid, out _uSig), "CreateCommandSignature");
            }
            finally { Marshal.FreeHGlobal(m); }
        }

        private IntPtr UeCs(string hlsl, string target)
        {
            byte[] dxil = DxcHelper.Compile65(UeCommon + hlsl, "CSMain", target);
            GCHandle h = GCHandle.Alloc(dxil, GCHandleType.Pinned);
            try
            {
                var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = _uRoot, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = h.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)dxil.Length } };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                ThrowIfFailed(Vtbl<CreateComputePsoDel>(_device, 11)(_device, ref desc, ref iid, out pso), "Create UE compute pipeline");
                return pso;
            }
            finally { h.Free(); }
        }
        private IntPtr UeGfx(string hlsl, string vsn, string psn, uint[] formats, uint dsv, bool additive = false)
        {
            byte[] vs = DxcHelper.Compile65(UeCommon + hlsl, vsn, "vs_6_5"), ps = psn == null ? new byte[1] : DxcHelper.Compile65(UeCommon + hlsl, psn, "ps_6_5");
            GCHandle hv = GCHandle.Alloc(vs, GCHandleType.Pinned), hp = GCHandle.Alloc(ps, GCHandleType.Pinned);
            try
            {
                var blend = new D3D12_BLEND_DESC { RenderTarget = new D3D12_RENDER_TARGET_BLEND_DESC[8] };
                blend.RenderTarget[0].RenderTargetWriteMask = 0xF;
                if (additive) blend.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC { BlendEnable = 1, SrcBlend = 5, DestBlend = 2, BlendOp = 1, SrcBlendAlpha = 2, DestBlendAlpha = 2, BlendOpAlpha = 1, RenderTargetWriteMask = 0xF };
                var f = new uint[8]; Array.Copy(formats, f, formats.Length);
                var desc = new D3D12_GRAPHICS_PIPELINE_STATE_DESC
                {
                    pRootSignature = _uRoot, VS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hv.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)vs.Length },
                    BlendState = blend, SampleMask = 0xFFFFFFFF, RasterizerState = new D3D12_RASTERIZER_DESC { FillMode = 3, CullMode = 1, DepthClipEnable = 1 },
                    DepthStencilState = new D3D12_DEPTH_STENCIL_DESC { DepthEnable = dsv != 0 ? 1 : 0, DepthWriteMask = 1, DepthFunc = 2 },
                    PrimitiveTopologyType = 3, NumRenderTargets = (uint)formats.Length, RTVFormats = f, DSVFormat = dsv, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }
                };
                if (psn != null) desc.PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hp.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)ps.Length };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                ThrowIfFailed(Vtbl<CreateGraphicsPsoDel>(_device, 10)(_device, ref desc, ref iid, out pso), "Create UE graphics pipeline " + vsn);
                return pso;
            }
            finally { hv.Free(); hp.Free(); }
        }

        // ---- recording helpers ----------------------------------------------------------------------
        private void RecordTextureUpload(IntPtr l, int tex, uint variant)
        {
            IntPtr m = Marshal.AllocHGlobal(96); Zero(m, 96);
            try
            {
                IntPtr dst = m, src = IntPtr.Add(m, 48);
                Marshal.WriteIntPtr(dst, 0, _tex[tex]); Marshal.WriteIntPtr(src, 0, _bufCopySrc); Marshal.WriteInt32(src, 8, 1);
                ulong off = (variant % 8) * 24UL * 1024 * 1024; // random bits are valid BC7 blocks
                for (int mip = 0; mip < TexMips; mip++)
                {
                    uint size = TexSize >> mip, pitch = (size / 4 * 16 + 255) & ~255u;
                    Marshal.WriteInt32(dst, 16, mip);
                    Marshal.WriteInt64(src, 16, (long)off);
                    Ints(src, 24, (int)F_BC7, (int)size, (int)size, 1, (int)pitch);
                    Vtbl<CopyTextureRegionDel>(l, 16)(l, dst, 0, 0, 0, src, IntPtr.Zero);
                    off = (off + (ulong)pitch * (size / 4) + 511) & ~511UL;
                }
            }
            finally { Marshal.FreeHGlobal(m); }
        }

        private uint[] _uc = new uint[16];
        private void UeBind(IntPtr l, bool gfx)
        {
            Vtbl<SetDescHeapsDel>(l, 28)(l, 1, new[] { _uHeap });
            Vtbl<SetRootSigDel>(l, gfx ? 30 : 29)(l, _uRoot);
            Vtbl<SetTableDel>(l, gfx ? 32 : 31)(l, 1, _uSrvTable);
            if (!gfx) Vtbl<SetTableDel>(l, 31)(l, 2, _uUavTable);
        }
        private void UeConsts(IntPtr l, bool gfx)
        {
            GCHandle h = GCHandle.Alloc(_uc, GCHandleType.Pinned);
            try { Vtbl<SetRoot32BitConstsDel>(l, gfx ? 36 : 35)(l, 0, 16, h.AddrOfPinnedObject(), 0); } finally { h.Free(); }
        }
        private void UeDispatch(IntPtr l, IntPtr pso, uint x, uint y)
        {
            Vtbl<SetPsoDel>(l, 25)(l, pso); UeConsts(l, false); Vtbl<DispatchDel>(l, 14)(l, x, y, 1);
        }
        private static void MipBarrier(IntPtr l, IntPtr res, uint mip, int before, int after)
        {
            var b = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = res, Subresource = mip, StateBefore = before, StateAfter = after } };
            Vtbl<ResourceBarrierDel>(l, 26)(l, 1, ref b);
        }
        private void Viewport(IntPtr l, uint w, uint h)
        {
            Vtbl<RSSetViewportsDel>(l, 21)(l, 1, new[] { new D3D12_VIEWPORT { Width = w, Height = h, MaxDepth = 1 } });
            Vtbl<RSSetScissorDel>(l, 22)(l, 1, new[] { new D3D12_RECT { right = (int)w, bottom = (int)h } });
            Vtbl<IASetTopologyDel>(l, 20)(l, D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        }
        private void DrawClusters(IntPtr l, uint max) { Vtbl<ExecuteIndirectDel>(l, 59)(l, _uSig, max, _args, 256, _args, 0); }
        private bool UeSubmit(IntPtr q, IntPtr l, IntPtr fence, ref ulong fv, string n) { UeSubmissions++; return Execute(q, l, fence, ref fv, n); }
        private bool GpuWait(IntPtr q, IntPtr fence, ulong v, string n) { if (v == 0) return true; UeQueueWaits++; return Ok(Vtbl<QueueWaitDel>(q, 15)(q, fence, v), n); }

        // ---- one frame ------------------------------------------------------------------------------
        public bool SubmitUeFrame(double load, double rtLoad, bool verify)
        {
            int s = _slot; _slot = (_slot + 1) % FramesInFlight;
            if (!(Wait(_fenceDirect, _evDirect, _slotDirectFv[s], "Direct") && Wait(_fenceAsync, _evAsync, _slotAsyncFv[s], "AsyncCompute") && Wait(_fenceCopy, _evCopy, _slotCopyFv[s], "Copy"))) return false;
            uint f = _uFrame++; int cur = (int)(f & 1), set = (int)(f % TexSets);
            double k = UeScale * load;
            uint rw = Math.Max(256u, Math.Min(UW, (uint)(UW * UeRes)) & ~127u), rh = Math.Max(128u, UeRes >= 1 ? UH : (uint)(UH * UeRes) & ~63u);
            uint clusters = (uint)Math.Max(256, Math.Min(MaxClusters, 16384 * k)) & ~63u;
            Array.Clear(_uc, 0, 16);
            _uc[1] = f; _uc[2] = (uint)(SrvTex + set * PerSet); _uc[3] = clusters; _uc[4] = rw; _uc[5] = rh;
            _uc[12] = (uint)(6 + (cur ^ 1)); _uc[13] = (uint)(1 + cur);

            // COPY: stream two textures into the set used by the NEXT frame. That set was last read three frames ago,
            // and this slot's fence wait above already proved those frames finished.
            IntPtr c = _listCopy[s]; int upSet = (int)((f + 1) % TexSets), upTex = upSet * PerSet + (int)((f / TexSets * 2) % PerSet);
            if (!Begin(_allocCopy[s], c, "Stream")) return false;
            RecordTextureUpload(c, upTex, f); RecordTextureUpload(c, upTex + 1, f + 3);
            if (!UeSubmit(_qCopy, c, _fenceCopy, ref _fvCopy, "Stream")) return false;
            _slotCopyFv[s] = _fvCopy;

            // DIRECT 1: TLAS, GPU culling, 64-bit software raster
            int i = s * 5; IntPtr l = _ulD[i];
            WriteInstances(s, f * 0.016f);
            if (!Begin(_uaD[i], l, "Cull")) return false;
            Vtbl<BuildAsDel>(l, 72)(l, ref _tlasDesc[s], 0, IntPtr.Zero); UavBarrier(l, _tlas[s]);
            UeBind(l, false);
            Vtbl<SetRootUavDel>(l, 41)(l, 5, Va(_args));
            UeDispatch(l, _pReset, 1, 1); UavBarrier(l, _args);
            UeDispatch(l, _pCull, clusters / 64, 1);
            Vtbl<SetRootUavDel>(l, 41)(l, 5, Va(_vis));
            UeDispatch(l, _pVisClear, rw * rh / 256, 1); UavBarrier(l, _vis);
            UeDispatch(l, _pSwRaster, clusters / 8, 1);
            if (!UeSubmit(_qDirect, l, _fenceDirect, ref _fvDirect, "Cull")) return false;
            ulong afterCull = _fvDirect;

            // COMPUTE 1: ray-traced GI, overlapping shadow + G-buffer raster
            IntPtr a = _ulA[s * 2];
            if (!Begin(_uaA[s * 2], a, "GI")) return false;
            UeBind(a, false);
            _uc[6] = (uint)Math.Max(1, Math.Min(12, Math.Round(4 * rtLoad)));
            Vtbl<SetRootSrvDel>(a, 39)(a, 3, _vaTlas[s]); Vtbl<SetRootUavDel>(a, 41)(a, 5, Va(_gi[s]));
            UeDispatch(a, _pGi, Math.Max(1u, (120 * rw + UW - 1) / UW), Math.Max(1u, (68 * rh + UH - 1) / UH));
            if (verify) { RecordPoisonedChecks(a, 1 + s); RecordCompare(a, 1 + s); ChecksRun++; }
            if (!GpuWait(_qAsync, _fenceDirect, afterCull, "GI waits for TLAS") || !UeSubmit(_qAsync, a, _fenceAsync, ref _fvAsync, "GI")) return false;
            ulong afterGi = _fvAsync;

            // DIRECT 2: shadow map
            l = _ulD[++i];
            if (!Begin(_uaD[i], l, "Shadow")) return false;
            Transition(l, _shadow, NPSR, DEPTH_WRITE);
            Vtbl<ClearDsvDel>(l, 47)(l, _uDsvShadow, 1, 1f, 0, 0, IntPtr.Zero);
            UeBind(l, true); UeConsts(l, true); Vtbl<SetPsoDel>(l, 25)(l, _pShadow); Viewport(l, ShadowSize, ShadowSize);
            Vtbl<OMSetTargetsDel>(l, 46)(l, 0, null, 0, new[] { _uDsvShadow });
            DrawClusters(l, clusters);
            Transition(l, _shadow, DEPTH_WRITE, NPSR);
            if (!UeSubmit(_qDirect, l, _fenceDirect, ref _fvDirect, "Shadow")) return false;

            // DIRECT 3: tone map and present the PREVIOUS frame. Waiting here instead of at the end of the frame lets this
            // frame's culling, GI and shadows overlap the previous frame's post-processing, as real UE5 frames do.
            l = _ulD[++i]; uint bi = Vtbl<SwapGetBackBufIdxDel>(_swapChain, 36)(_swapChain); IntPtr bb = _backBuffers[bi]; int prev = cur ^ 1;
            if (!Begin(_uaD[i], l, "Present")) return false;
            Transition(l, _hist[prev], NPSR, PSR); Transition(l, bb, D3D12_RESOURCE_STATE_PRESENT, RT);
            UeBind(l, true); _uc[8] = (uint)(6 + prev); UeConsts(l, true); Vtbl<SetPsoDel>(l, 25)(l, _pTone); Viewport(l, WinW, WinH);
            Vtbl<OMSetTargetsDel>(l, 46)(l, 1, new[] { At(_rtvBase, _rtvInc, (int)bi) }, 0, null);
            Vtbl<DrawInstancedDel>(l, 12)(l, 3, 1, 0, 0);
            Transition(l, _hist[prev], PSR, NPSR); Transition(l, bb, RT, D3D12_RESOURCE_STATE_PRESENT);
            if (!GpuWait(_qDirect, _fenceAsync, _uPrevAsync, "Present waits for previous post") || !UeSubmit(_qDirect, l, _fenceDirect, ref _fvDirect, "Present")) return false;
            if (!Ok(Vtbl<SwapPresentDel>(_swapChain, 8)(_swapChain, 0, DXGI_PRESENT_ALLOW_TEARING), "Present")) return false;
            PresentCount++;

            // DIRECT 4: G-buffer. The previous post pass read depth/velocity; the wait just above already covers it.
            l = _ulD[++i];
            if (!Begin(_uaD[i], l, "GBuffer")) return false;
            for (int g = 0; g < 4; g++) Transition(l, _gb[g], NPSR, RT);
            Transition(l, _depth, NPSR, DEPTH_WRITE);
            Vtbl<ClearDsvDel>(l, 47)(l, _uDsvDepth, 1, 1f, 0, 0, IntPtr.Zero);
            UeBind(l, true); UeConsts(l, true); Vtbl<SetPsoDel>(l, 25)(l, _pGbuf); Viewport(l, rw, rh);
            Vtbl<OMSetTargetsDel>(l, 46)(l, 4, _uRtv, 0, new[] { _uDsvDepth });
            DrawClusters(l, clusters);
            for (int g = 0; g < 4; g++) Transition(l, _gb[g], RT, NPSR);
            Transition(l, _depth, DEPTH_WRITE, NPSR);
            if (!GpuWait(_qDirect, _fenceCopy, _uPrevCopy, "GBuffer waits for streaming")) return false;
            if (!UeSubmit(_qDirect, l, _fenceDirect, ref _fvDirect, "GBuffer")) return false;

            // DIRECT 5: compute lighting, needs this frame's GI
            l = _ulD[++i];
            if (!Begin(_uaD[i], l, "Lighting")) return false;
            Transition(l, _hdr, NPSR, UAVS);
            UeBind(l, false); _uc[6] = (uint)Math.Max(1, Math.Min(32, Math.Round(8 * k)));
            Vtbl<SetRootSrvDel>(l, 39)(l, 3, Va(_gi[s])); Vtbl<SetRootSrvDel>(l, 39)(l, 4, Va(_vis));
            UeDispatch(l, _pLight, rw / 8, rh / 8);
            if (UeParticles > 0)
            {
                Transition(l, _hdr, UAVS, RT); Transition(l, _depth, NPSR, PSR);
                UeBind(l, true); UeConsts(l, true); Vtbl<SetPsoDel>(l, 25)(l, _pBoom); Viewport(l, rw, rh);
                Vtbl<OMSetTargetsDel>(l, 46)(l, 1, new[] { _uRtvHdr }, 0, null);
                Vtbl<DrawInstancedDel>(l, 12)(l, Math.Min(UeParticles, 4000u) * 6u, 1, 0, 0);
                Transition(l, _depth, PSR, NPSR); Transition(l, _hdr, RT, NPSR);
            }
            else Transition(l, _hdr, UAVS, NPSR);
            if (!GpuWait(_qDirect, _fenceAsync, afterGi, "Lighting waits for GI") || !UeSubmit(_qDirect, l, _fenceDirect, ref _fvDirect, "Lighting")) return false;
            ulong afterLight = _fvDirect; _slotDirectFv[s] = _fvDirect;

            // COMPUTE 2: bloom chain with per-mip barriers, then temporal accumulation
            a = _ulA[s * 2 + 1];
            if (!Begin(_uaA[s * 2 + 1], a, "Post")) return false;
            UeBind(a, false);
            for (uint m = 0; m < BloomMips; m++)
            {
                _uc[8] = m == 0 ? 5u : 10 + m - 1; _uc[9] = 4 + m; _uc[10] = (rw / 2) >> (int)m; _uc[11] = (rh / 2) >> (int)m;
                MipBarrier(a, _bloom, m, NPSR, UAVS);
                UeDispatch(a, _pBloom, (_uc[10] + 7) / 8, (_uc[11] + 7) / 8);
                MipBarrier(a, _bloom, m, UAVS, NPSR);
            }
            Transition(a, _hist[cur], NPSR, UAVS);
            UeDispatch(a, _pTaa, rw / 8, rh / 8);
            Transition(a, _hist[cur], UAVS, NPSR);
            if (UeFiller > 0) Dispatch(a, _psoScalar, _vaTlas[s], _vaLoad + (ulong)(s * 4 + 3) * LoadRegion, 2, UeFiller, f, 1048575u, 0);
            if (!GpuWait(_qAsync, _fenceDirect, afterLight, "Post waits for lighting") || !UeSubmit(_qAsync, a, _fenceAsync, ref _fvAsync, "Post")) return false;
            _slotAsyncFv[s] = _uPrevAsync = _fvAsync; _uPrevCopy = _slotCopyFv[s];

            HeavyFrames++;
            return _fail == 0;
        }

        public double CalibrateUe(double targetMs)
        {
            double ms = 0;
            for (int pass = 0; pass < 8 && _fail == 0; pass++)
            {
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 24; i++) if (!SubmitUeFrame(1, 1, false)) return 0;
                if (!Drain()) return 0;
                ms = sw.Elapsed.TotalMilliseconds / 24;
                if (Math.Abs(ms - targetMs) < targetMs * 0.1 || pass == 7) break;
                UeScale = Math.Max(0.02, Math.Min(4.0, UeScale * Math.Max(0.4, Math.Min(2.5, targetMs / ms))));
                PumpMessages();
            }
            return ms;
        }

        // ---- shaders --------------------------------------------------------------------------------
        private const string UeCommon = @"
cbuffer C : register(b0) { uint cluster; uint frame; uint texBase; uint clusters; uint W; uint H; uint iters; uint flags; uint srcIdx; uint dstIdx; uint dw; uint dh; uint histIdx; uint histOut; uint pad0; uint pad1; };
Texture2D<float4> tex[96] : register(t0, space1);
RWTexture2D<float4> rw[16] : register(u0, space1);
SamplerState aniso : register(s0);
SamplerState linearClamp : register(s1);
uint Hash(uint x) { x = x * 747796405u + 2891336453u; x = ((x >> ((x >> 28u) + 4u)) ^ x) * 277803737u; return (x >> 22u) ^ x; }
";
        private const string UeReset = @"
RWStructuredBuffer<uint> args : register(u0);
[numthreads(1,1,1)] void CSMain() { args[0] = 0; }";
        private const string UeCull = @"
RWStructuredBuffer<uint> args : register(u0);
[numthreads(64,1,1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = Hash(id.x + (frame / 7u) * 131u);
    if ((h & 7u) == 0u) return;               // about 1 in 8 clusters culled, changing over time
    uint slot; InterlockedAdd(args[0], 1u, slot);
    uint b = 64u + slot * 5u;
    args[b] = id.x; args[b + 1] = 384u; args[b + 2] = 1u; args[b + 3] = 0u; args[b + 4] = 0u;
}";
        private const string UeVisClear = @"
RWStructuredBuffer<uint64_t> vis : register(u0);
[numthreads(64,1,1)] void CSMain(uint3 id : SV_DispatchThreadID) { [unroll] for (uint k = 0; k < 4u; k++) vis[id.x * 4u + k] = 0; }";
        private const string UeSwRaster = @"
RWStructuredBuffer<uint64_t> vis : register(u0);
[numthreads(64,1,1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = Hash(id.x ^ (frame * 7919u)), h2 = Hash(h);
    int2 o = int2(h % (W - 16u), h2 % (H - 16u));
    float2 a = float2(h2 >> 28u, (h2 >> 24u) & 15u), b = float2((h2 >> 20u) & 15u, (h2 >> 16u) & 15u), c = float2((h >> 28u), (h >> 24u) & 15u);
    float area = (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
    if (abs(area) < 1.0f) return;
    [loop] for (int y = 0; y < 16; y++)
    [loop] for (int x = 0; x < 16; x++)
    {
        float2 p = float2(x, y) + 0.5f;
        float u = ((b.x - p.x) * (c.y - p.y) - (b.y - p.y) * (c.x - p.x)) / area, v = ((c.x - p.x) * (a.y - p.y) - (c.y - p.y) * (a.x - p.x)) / area;
        if (u < 0 || v < 0 || u + v > 1) continue;
        uint z = (uint)((0.1f + 0.8f * u + 0.05f * v) * 4000000000.0f);
        InterlockedMax(vis[(uint)(o.y + y) * W + (uint)(o.x + x)], ((uint64_t)z << 32) | (uint64_t)id.x);
    }
}";
        private const string UeGeometry = @"
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float3 n : TEXCOORD1; nointerpolation uint mat : TEXCOORD2; };
VSOut Vert(uint vid, uint cl, float shadow)
{
    uint q = vid / 6u, c = vid % 6u;
    float2 corner = (c==0u) ? float2(0,0) : (c==1u||c==3u) ? float2(1,0) : (c==2u||c==5u) ? float2(0,1) : float2(1,1);
    float2 g = (float2(q % 8u, q / 8u) + corner) / 8.0f;
    uint h = Hash(cl), h2 = Hash(h);
    float2 ctr = float2((h & 4095u) / 2047.5f - 1.0f, ((h >> 12u) & 4095u) / 2047.5f - 1.0f);
    float z = 0.05f + 0.9f * ((h2 & 65535u) / 65535.0f), size = lerp(0.16f, 0.03f, z), t = frame * 0.016f;
    ctr.x += sin(t * 0.5f) * 0.3f * (1.0f - z) * (1.0f - shadow);
    float wave = sin(g.x * 9.0f + t + (h & 63u)) * cos(g.y * 7.0f - t);
    VSOut o;
    o.pos = float4(ctr + (g - 0.5f) * size * float2(0.75f, 1.2f) + wave * size * 0.05f, saturate(z + wave * 0.004f), 1.0f);
    o.uv = g * 2.0f + float2(h2 >> 24u, (h2 >> 16u) & 255u) / 64.0f; o.n = normalize(float3(cos(g.x * 9.0f), -sin(g.y * 7.0f), 2.0f)); o.mat = h2;
    return o;
}
VSOut VSMain(uint vid : SV_VertexID) { return Vert(vid, cluster, 0.0f); }
float4 VSShadow(uint vid : SV_VertexID) : SV_Position { return Vert(vid, cluster, 1.0f).pos; }
struct PSOut { float4 a : SV_Target0; float4 b : SV_Target1; float4 c : SV_Target2; float2 v : SV_Target3; };
PSOut PSMain(VSOut i)
{
    uint m = texBase + (i.mat & 15u), m2 = texBase + ((i.mat >> 4u) & 15u);
    float4 al = tex[NonUniformResourceIndex(m)].Sample(aniso, i.uv);
    if ((i.mat & 256u) != 0u && al.r < 0.35f) discard;       // foliage-style alpha test
    float4 nm = tex[NonUniformResourceIndex(m2)].Sample(aniso, i.uv * 1.7f), rg = tex[NonUniformResourceIndex(m)].Sample(aniso, i.uv * 4.0f + nm.xy * 0.02f);
    PSOut o; float3 n = normalize(i.n + (nm.xyz - 0.5f));
    o.a = float4(n * 0.5f + 0.5f, 1); o.b = float4(al.rgb, rg.g); o.c = float4(rg.rgb * 2.0f, al.a); o.v = float2(ddx(i.uv.x), ddy(i.uv.y));
    return o;
}";
        private const string UeGi = @"
RaytracingAccelerationStructure tlas : register(t0);
RWStructuredBuffer<float4> gi : register(u0);
[numthreads(8,8,1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 960u || id.y >= 540u) return;
    uint h = Hash(id.x + id.y * 960u + frame * 7919u);
    float3 o = float3((id.x / 960.0f - 0.5f) * 60.0f, (id.y / 540.0f - 0.5f) * 50.0f, -35.0f), d = normalize(float3((h & 255u) / 512.0f - 0.25f, ((h >> 8u) & 255u) / 512.0f - 0.25f, 1.0f));
    float3 acc = 0; float w = 1.0f;
    [loop] for (uint b = 0; b < iters; b++)
    {
        RayQuery<RAY_FLAG_NONE> q; RayDesc r; r.Origin = o; r.Direction = d; r.TMin = 0.01f; r.TMax = 200.0f;
        q.TraceRayInline(tlas, 0, 0xFF, r); while (q.Proceed()) { }
        if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT) { acc += w * float3(0.3f, 0.5f, 0.9f); break; }
        o += d * (q.CommittedRayT() - 0.01f); h = Hash(h + b); w *= 0.6f;
        acc += w * float3(q.CommittedTriangleBarycentrics(), 0.3f);
        d = normalize(float3((h & 255u) / 127.5f - 1.0f, ((h >> 8u) & 255u) / 127.5f - 1.0f, ((h >> 16u) & 255u) / 127.5f - 1.01f));
    }
    gi[id.y * 960u + id.x] = float4(acc, 1);
}";
        private const string UeLight = @"
StructuredBuffer<float4> gi : register(t0);
StructuredBuffer<uint64_t> vis : register(t1);
[numthreads(8,8,1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    float2 uv = (id.xy + 0.5f) / float2(W, H);
    float3 n = tex[0][id.xy].xyz * 2.0f - 1.0f, al = tex[1][id.xy].rgb, em = tex[2][id.xy].rgb; float z = tex[4][id.xy].r;
    float sh = 0;
    [unroll] for (int k = 0; k < 12; k++) sh += tex[8].SampleLevel(linearClamp, uv + float2((k % 4) - 1.5f, (k / 4) - 1.0f) / 2048.0f, 0).r + 0.002f > z ? 1.0f : 0.0f;
    float3 g = gi[min(id.y / 4u, 539u) * 960u + min(id.x / 4u, 959u)].rgb;
    uint sw = (uint)(vis[id.y * W + id.x] >> 32);
    float3 c = al * g + em * 0.05f + (sw >> 24) / 2550.0f;
    [loop] for (uint i = 0; i < iters; i++)
    {
        uint h = Hash(i + frame / 16u); float3 lp = float3((h & 255u) / 255.0f, ((h >> 8u) & 255u) / 255.0f, ((h >> 16u) & 255u) / 255.0f) - float3(uv, z);
        float d2 = dot(lp, lp) + 0.01f; float3 ld = lp * rsqrt(d2);
        c += al * saturate(dot(n, ld)) * pow(saturate(1.0f - d2), 3.0f) * (sh / 12.0f) * 0.4f;
    }
    rw[0][id.xy] = float4(c, 1);
}";
        private const string UeBloom = @"
[numthreads(8,8,1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= dw || id.y >= dh) return;
    float2 px = 1.0f / float2(dw, dh), uv = (id.xy + 0.5f) * px; float4 c = 0;
    [unroll] for (int y = -1; y <= 1; y++) [unroll] for (int x = -1; x <= 1; x++) c += tex[srcIdx].SampleLevel(linearClamp, uv + float2(x, y) * px * 0.75f, 0);
    rw[dstIdx][id.xy] = min(c / 9.0f, 64.0f);
}";
        private const string UeTaa = @"
[numthreads(8,8,1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    float2 px = 1.0f / float2(W, H), uv = (id.xy + 0.5f) * px;
    float4 c = tex[5][id.xy], lo = c, hi = c;
    [unroll] for (int y = -1; y <= 1; y++) [unroll] for (int x = -1; x <= 1; x++) { float4 t = tex[5][clamp(int2(id.xy) + int2(x, y), int2(0, 0), int2(W - 1u, H - 1u))]; lo = min(lo, t); hi = max(hi, t); }
    float2 v = clamp(tex[3][id.xy].rg, -0.01f, 0.01f); float z = tex[4][id.xy].r;
    float4 hist = clamp(tex[histIdx].SampleLevel(linearClamp, uv - v * z, 0), lo, hi);
    float4 bl = tex[12].SampleLevel(linearClamp, uv, 0) * 0.05f + tex[15].SampleLevel(linearClamp, uv, 0) * 0.05f;
    rw[histOut][id.xy] = lerp(hist, c + bl, 0.1f);
}";
        // Explosion: overlapping additive soft particles with animated noise, lit from the streamed textures.
        private const string UeBoom = @"
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; nointerpolation uint h : TEXCOORD1; };
VSOut VSMain(uint vid : SV_VertexID)
{
    uint q = vid / 6u, c = vid % 6u, h = Hash(q + 7u), g = Hash(frame / 24u);
    float2 corner = (c==0u) ? float2(-1,-1) : (c==1u||c==3u) ? float2(1,-1) : (c==2u||c==5u) ? float2(-1,1) : float2(1,1);
    float t = frac((frame % 24u) / 24.0f + (h & 255u) / 255.0f), a = (h >> 8u & 1023u) * 0.00614f;
    float2 ctr = float2((g & 255u) / 255.0f - 0.5f, (g >> 8u & 255u) / 255.0f - 0.5f) + float2(cos(a), sin(a)) * t * 0.5f;
    float r = a + t * 3.0f, sz = 0.05f + t * 0.35f; float2 p = float2(corner.x * cos(r) - corner.y * sin(r), corner.x * sin(r) + corner.y * cos(r));
    VSOut o; o.pos = float4(ctr + p * sz * float2(0.5625f, 1.0f), 0.1f + t * 0.5f, 1); o.uv = corner * 0.5f + 0.5f; o.h = h; return o;
}
float4 PSMain(VSOut i) : SV_Target
{
    float2 d = i.uv * 2.0f - 1.0f; float r2 = dot(d, d); if (r2 > 1.0f) discard;
    float4 f = tex[NonUniformResourceIndex(texBase + (i.h & 15u))].Sample(aniso, i.uv * 0.25f + (i.h >> 8u & 3u) * 0.25f), g = tex[NonUniformResourceIndex(texBase + (i.h >> 4u & 15u))].Sample(aniso, i.uv * 0.5f + f.xy * 0.05f);
    float n = 0; [loop] for (uint k = 1; k <= 6u; k++) { float s, c; sincos(i.uv.x * k * 5.0f + f.x * 3.0f + frame * 0.1f, s, c); n += abs(s * c * g.y) * exp2(-(float)k * 0.5f); }
    float soft = saturate(abs(tex[4][uint2(i.pos.xy)].r - i.pos.z) * 20.0f), a = saturate(1.0f - r2) * soft;
    return float4(float3(2.5f, 1.1f, 0.3f) * (n + g.rgb * 0.5f), a * 0.12f);
}";
        private const string UeTone = @"
float4 VSMain(uint v : SV_VertexID) : SV_Position { return float4(v == 1u ? 3.0f : -1.0f, v == 2u ? 3.0f : -1.0f, 0, 1); }
float4 PSMain(float4 p : SV_Position) : SV_Target { float3 c = tex[srcIdx][uint2(p.xy)].rgb; return float4(sqrt(c / (1.0f + c)), 1); }";
    }
}
