using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;

// Siege-like side load: 240 fps, 4K output reconstructed from 1920x1080 with 2x MSAA (checkerboard), 1000-3000 small draws a frame,
// temporal anti-aliasing in a pixel shader or on async compute, match-load streaming, flashes and idle gaps.
// Compiled together with Dx12Omega2.cs and Dx12Ue5Mode.cs. No game code, files or processes are used.
namespace GpuTdrBenchOmega2
{
    internal sealed partial class Dx12OmegaEngine
    {
        // ---- interop not present in the other files ---------------------------------------------------
        [SuppressUnmanagedCodeSecurity, UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgPsoDel(IntPtr l, IntPtr pso);
        [SuppressUnmanagedCodeSecurity, UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgU64Del(IntPtr l, uint idx, ulong v);
        [SuppressUnmanagedCodeSecurity, UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgConstDel(IntPtr l, uint idx, uint v, uint off);
        [SuppressUnmanagedCodeSecurity, UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgDrawDel(IntPtr l, uint verts, uint inst, uint startV, uint startI);
        [SuppressUnmanagedCodeSecurity, UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgDrawIdxDel(IntPtr l, uint idxCount, uint inst, uint startIdx, int baseV, uint startI);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgBarriersDel(IntPtr l, uint n, [In] D3D12_RESOURCE_BARRIER[] b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgClearRtvDel(IntPtr l, D3D12_CPU_DESCRIPTOR_HANDLE rtv, [In] float[] color, uint n, IntPtr rects);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgIbDel(IntPtr l, [In] ref SgView v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgVbDel(IntPtr l, uint slot, uint n, [In] ref SgView v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SgCreateQueryHeapDel(IntPtr dev, ref SgQueryHeapDesc d, ref Guid iid, out IntPtr heap);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgEndQueryDel(IntPtr l, IntPtr heap, int type, uint idx);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SgResolveQueryDel(IntPtr l, IntPtr heap, int type, uint start, uint n, IntPtr dst, ulong off);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SgFreqDel(IntPtr q, out ulong hz);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SgFeatureDel(IntPtr dev, int feature, ref SgMsaaLevels data, uint size);
        // Index view: VA, bytes, format. Vertex view: VA, bytes, stride. Both are 16 bytes.
        [StructLayout(LayoutKind.Sequential)] private struct SgView { public ulong Va; public uint Bytes, FormatOrStride; }
        [StructLayout(LayoutKind.Sequential)] private struct SgQueryHeapDesc { public int Type; public uint Count, NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct SgMsaaLevels { public uint Format, SampleCount; public int Flags; public uint NumQualityLevels; }

        // ---- constants ------------------------------------------------------------------------------
        private const uint SgHW = 1920, SgHH = 1080, SgShadowSize = 2048, SgTexSize = 2048;
        private const int SgTexMips = 10, SgSets = 6, SgSetTex = 8, SgVariants = 48, SgMeshes = 32;
        private const int SgMaxObj = 1300, SgFrameCb = 256, SgObjCb = 256, SgMaxAssets = 24, SgAssetSlots = 32, SgLoaders = 3, SgPasses = 5;
        private const uint SgAssetBufBytes = 4u * 1024 * 1024;
        private const int ALLSRV = NPSR | PSR, DEPTH_READ_SRV = 0x20 | NPSR | PSR;
        private const uint F_R11 = 26, F_R16F = 54, F_R16U = 57;
        private const int SgScreenBase = 0, SgUavBase = 32, SgMatBase = 64, SgAssetBase = 128, SgHeapSize = SgAssetBase + SgAssetSlots * SgSetTex;
        private static readonly uint[] SgGbufFormats = { DXGI_FORMAT_R8G8B8A8_UNORM, F_RGB10A2, F_RG16F };

        public sealed class SiegeOptions { public bool DebugLayer, Foreground; }
        public sealed class SiegeCfg { public int Objects = 850, Shadow = 300, Ui = 100, Big, Small; public double K = 1; public float Flash; public bool TaaCs, Verify, Loading; }

        // ---- state ----------------------------------------------------------------------------------
        private IntPtr _sRoot, _sHeap, _sQuery, _sQueryBuf, _sQueryPtr, _sUpload, _sUploadPtr, _sNoise, _sVb, _sIb, _sLayout, _sPsoCheck;
        private IntPtr _sDepth, _sLit, _sAo, _sShadow, _sRes;
        private IntPtr[] _sGb = new IntPtr[3], _sHist = new IntPtr[2], _sBloom = new IntPtr[2], _sTex = new IntPtr[SgSets * SgSetTex], _sLights = new IntPtr[FramesInFlight];
        private D3D12_CPU_DESCRIPTOR_HANDLE _sCpu, _sDsv, _sDsvRead, _sDsvShadow, _sRtLit, _sRtRes;
        private D3D12_CPU_DESCRIPTOR_HANDLE[] _sRtGb = new D3D12_CPU_DESCRIPTOR_HANDLE[3], _sRtHist = new D3D12_CPU_DESCRIPTOR_HANDLE[2], _sRtBloom = new D3D12_CPU_DESCRIPTOR_HANDLE[2];
        private ulong _sGpu, _sUploadVa, _sHz; private uint _sInc; private ulong _sSlotBytes;
        private SgView _sVbv, _sIbv;
        private IntPtr[] _sGeo = new IntPtr[SgVariants], _sPre = new IntPtr[8], _sShadowPso = new IntPtr[4];
        private IntPtr _sPLight, _sPBoom, _sPResolve, _sPTaa, _sPBloomDown, _sPBloomBlur, _sPTone, _sPUi, _sCAo, _sCLights, _sCTaa;
        private IntPtr[] _saD = new IntPtr[FramesInFlight * SgPasses], _slD = new IntPtr[FramesInFlight * SgPasses];
        private IntPtr[] _saA = new IntPtr[FramesInFlight * 2], _slA = new IntPtr[FramesInFlight * 2];
        private uint[] _sIdxCount = new uint[SgMeshes], _sIdxStart = new uint[SgMeshes]; private int[] _sBaseV = new int[SgMeshes];
        private int[] _oMesh = new int[SgMaxObj], _oVar = new int[SgMaxObj], _oTab = new int[SgMaxObj];
        private float[] _oX = new float[SgMaxObj], _oY = new float[SgMaxObj], _oZ = new float[SgMaxObj], _oS = new float[SgMaxObj], _oR = new float[SgMaxObj];
        private float[] _sObjData = new float[SgMaxObj * SgObjCb / 4], _sFrameData = new float[SgFrameCb / 4], _sPrevVp = new float[16];
        private bool[] _sTimed = new bool[FramesInFlight], _sSlotFlash = new bool[FramesInFlight];
        private float _sPrevTime; private uint _sFrame; private bool _sHasPrev;
        private readonly SgRec _sRec = new SgRec();
        private readonly D3D12_RESOURCE_BARRIER[] _sBars = new D3D12_RESOURCE_BARRIER[8]; private int _sBarN;
        public double SiegeGpuMs, SiegeFlashMs, SiegeCpuMs, SiegeK = 1; public int SiegeDraws; public bool SiegeQuit;
        public long SiegeAssetsMade, SiegeAssetsFreed; public string SiegeLoadError = "";

        // One streamed "map chunk": two textures, one buffer and one pipeline, created on the loader thread.
        private sealed class SgAsset { public IntPtr[] Tex = new IntPtr[2]; public IntPtr Buf, Pso; public ulong BufVa, CopyFv, LastDirect; public int Slot; }
        private readonly Queue<SgAsset> _sReady = new Queue<SgAsset>(), _sGrave = new Queue<SgAsset>();
        private readonly List<SgAsset> _sActive = new List<SgAsset>();
        private readonly Stack<int> _sFree = new Stack<int>();
        private int _sLive; private volatile bool _sLoadOn, _sLoadStop; private Thread _sLoader;
        private IntPtr[] _saL = new IntPtr[SgLoaders], _slL = new IntPtr[SgLoaders], _sLoadBuf = new IntPtr[SgLoaders], _sLoadPtr = new IntPtr[SgLoaders];
        private ulong[] _sLoadFv = new ulong[SgLoaders]; private byte[] _sRand; private ulong _sTexBytes;

        // Hot-path recorder. Function pointers are taken from the list's own vtable and re-read if the runtime swaps that vtable.
        private sealed class SgRec
        {
            private IntPtr _l, _vt, _lastPso; private ulong _lastTable; public int Draws;
            private SgPsoDel _pso; private SgU64Del _cbv, _table, _srv; private SgConstDel _const; private SgDrawDel _draw; private SgDrawIdxDel _drawIdx;
            public void Attach(IntPtr l) { _l = l; _lastPso = IntPtr.Zero; _lastTable = 0; Load(); }
            private void Load()
            {
                _vt = Marshal.ReadIntPtr(_l);
                _pso = Vtbl<SgPsoDel>(_l, 25); _table = Vtbl<SgU64Del>(_l, 32); _const = Vtbl<SgConstDel>(_l, 34); _cbv = Vtbl<SgU64Del>(_l, 38); _srv = Vtbl<SgU64Del>(_l, 40);
                _draw = Vtbl<SgDrawDel>(_l, 12); _drawIdx = Vtbl<SgDrawIdxDel>(_l, 13);
            }
            private void Chk() { if (Marshal.ReadIntPtr(_l) != _vt) Load(); }
            public void Pso(IntPtr p) { if (p == _lastPso) return; _lastPso = p; Chk(); _pso(_l, p); }
            public void Material(ulong h) { if (h == _lastTable) return; _lastTable = h; Chk(); _table(_l, 3, h); }
            public void Table(uint i, ulong h) { Chk(); _table(_l, i, h); }
            public void Cbv(uint i, ulong va) { Chk(); _cbv(_l, i, va); }
            public void Srv(uint i, ulong va) { Chk(); _srv(_l, i, va); }
            public void Const(uint off, uint v) { Chk(); _const(_l, 2, v, off); }
            public void Draw(uint n) { Chk(); _draw(_l, n, 1, 0, 0); Draws++; }
            public void DrawIdx(uint n, uint start, int baseV) { Chk(); _drawIdx(_l, n, 1, start, baseV, 0); Draws++; }
        }

        // ---- setup ----------------------------------------------------------------------------------
        internal Dx12OmegaEngine(SiegeOptions so)
        {
            _debugLayer = so.DebugLayer;
            if (so.DebugLayer)
            {
                Guid iidDbg = new Guid("344488b7-6846-474b-b989-f027448245e0"); IntPtr dbg;
                ThrowIfFailed(D3D12GetDebugInterface(ref iidDbg, out dbg), "Debug layer (install the Windows 'Graphics Tools' optional feature)");
                Vtbl<VoidDel>(dbg, 3)(dbg); SafeRelease(ref dbg);
            }
            Guid iidDred = new Guid("82BC481C-6B9B-4030-AEDB-7EE3D1DF1E63"); IntPtr dred;
            ThrowIfFailed(D3D12GetDebugInterface(ref iidDred, out dred), "DRED settings");
            Vtbl<SetEnablementDel>(dred, 3)(dred, 2); Vtbl<SetEnablementDel>(dred, 4)(dred, 2); SafeRelease(ref dred);

            SetProcessDPIAware(); WinW = UW; WinH = UH;
            _hwnd = CreateWindowExW(0, "STATIC", "DX12 Siege-like load", 0x90000000u, 0, 0, (int)WinW, (int)WinH, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) throw new Exception("CreateWindowEx failed");
            ShowWindow(_hwnd, so.Foreground ? 5 : 4);

            Guid iidFac = IID_IDXGIFactory4, iidDev5 = IID_ID3D12Device5;
            ThrowIfFailed(CreateDXGIFactory2(0, ref iidFac, out _factory), "CreateDXGIFactory2");
            IntPtr adapter = PickAdapter();
            ThrowIfFailed(D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_12_1, ref iidDev5, out _device), "D3D12CreateDevice");
            SafeRelease(ref adapter);
            foreach (uint f in new[] { DXGI_FORMAT_R8G8B8A8_UNORM, F_RGB10A2, F_RG16F, F_R11, F_D32 })
            {
                var q = new SgMsaaLevels { Format = f, SampleCount = 2 };
                ThrowIfFailed(Vtbl<SgFeatureDel>(_device, 13)(_device, 4, ref q, 16), "CheckFeatureSupport MSAA");
                if (q.NumQualityLevels == 0) throw new Exception("This GPU does not support 2x MSAA for format " + f);
            }

            CreateQueue(D3D12_COMMAND_LIST_TYPE_DIRECT, "Direct", out _qDirect, out _fenceDirect, out _evDirect);
            CreateQueue(D3D12_COMMAND_LIST_TYPE_COMPUTE, "AsyncCompute", out _qAsync, out _fenceAsync, out _evAsync);
            CreateQueue(D3D12_COMMAND_LIST_TYPE_COPY, "Copy", out _qCopy, out _fenceCopy, out _evCopy);
            CreateQueue(D3D12_COMMAND_LIST_TYPE_COPY, "LoaderCopy", out _qBurst, out _fenceBurst, out _evBurst);
            CreateLists(D3D12_COMMAND_LIST_TYPE_DIRECT, "Readback", _allocDirect, _listDirect);
            CreateLists(D3D12_COMMAND_LIST_TYPE_COMPUTE, "Reference", _allocAsync, _listAsync);
            CreateLists(D3D12_COMMAND_LIST_TYPE_COPY, "SetupCopy", _allocCopy, _listCopy);
            CreateLists(D3D12_COMMAND_LIST_TYPE_DIRECT, "SgDirect", _saD, _slD);
            CreateLists(D3D12_COMMAND_LIST_TYPE_COMPUTE, "SgAsync", _saA, _slA);
            CreateLists(D3D12_COMMAND_LIST_TYPE_COPY, "SgLoader", _saL, _slL);
            string[] pn = { "Geometry", "Shadow", "LightResolve", "Bloom", "TonePresent" };
            for (int i = 0; i < _slD.Length; i++) Name(_slD[i], "Siege " + pn[i % SgPasses] + " slot" + i / SgPasses);
            for (int i = 0; i < _slA.Length; i++) Name(_slA[i], "Siege " + (i % 2 == 0 ? "AsyncAO" : "AsyncTAA") + " slot" + i / 2);

            var sc = new DXGI_SWAP_CHAIN_DESC1 { Width = WinW, Height = WinH, Format = DXGI_FORMAT_R8G8B8A8_UNORM, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, BufferUsage = 0x20, BufferCount = FramesInFlight, SwapEffect = 4, Flags = DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING };
            IntPtr sc1; ThrowIfFailed(Vtbl<CreateSwapChainForHwndDel>(_factory, 15)(_factory, _qDirect, _hwnd, ref sc, IntPtr.Zero, IntPtr.Zero, out sc1), "CreateSwapChain");
            Guid iidSc3 = IID_IDXGISwapChain3; ThrowIfFailed(Vtbl<QueryInterfaceDel>(sc1, 0)(sc1, ref iidSc3, out _swapChain), "QI SwapChain3"); SafeRelease(ref sc1);
            _rtvHeap = Heap(2, FramesInFlight, 0, out _rtvBase); _rtvInc = Vtbl<GetDescIncSizeDel>(_device, 15)(_device, 2);
            Guid iidRes = IID_ID3D12Resource;
            for (uint i = 0; i < FramesInFlight; i++)
            {
                ThrowIfFailed(Vtbl<SwapGetBufferDel>(_swapChain, 9)(_swapChain, i, ref iidRes, out _backBuffers[i]), "GetBuffer");
                Vtbl<CreateRtvDel>(_device, 20)(_device, _backBuffers[i], IntPtr.Zero, At(_rtvBase, _rtvInc, (int)i));
            }

            CreateRootSignature();   // the engine's small root signature, used by the result checks
            IntPtr blob = SiegeRootBlob();
            Guid iidRs = IID_ID3D12RootSignature;
            try { ThrowIfFailed(Vtbl<CreateRootSignatureDel>(_device, 16)(_device, 0, Vtbl<BlobPtrDel>(blob, 3)(blob), Vtbl<BlobSizeDel>(blob, 4)(blob), ref iidRs, out _sRoot), "Create Siege root signature"); }
            finally { SafeRelease(ref blob); }

            CreateSiegeTargets();
            CreateSiegeBuffers();
            CreateSiegeViews();
            CreateSiegePipelines();
            BuildSiegeReferences();
            for (int i = SgAssetSlots - 1; i >= 0; i--) _sFree.Push(i);
            _sLoader = new Thread(SiegeLoaderLoop) { IsBackground = true }; _sLoader.Start();
        }

        // p0 CBV b0 | p1 CBV b1 | p2 4 constants b2 | p3 8 material SRVs (space1) | p4 12 screen SRVs (space2) | p5 2 UAVs (space1) | p6 root SRV t0 | p7 root UAV u0
        internal static IntPtr SiegeRootBlob()
        {
            IntPtr m = Marshal.AllocHGlobal(1024), sig = IntPtr.Zero, err = IntPtr.Zero; Zero(m, 1024);
            try
            {
                IntPtr r = IntPtr.Add(m, 512), smp = IntPtr.Add(m, 640);
                Ints(r, 0, 0, 8, 0, 1, 0); Ints(r, 20, 0, 12, 0, 2, 0); Ints(r, 40, 1, 2, 0, 1, 0);
                Ints(m, 0, 2); Ints(m, 8, 0, 0);
                Ints(m, 32, 2); Ints(m, 40, 1, 0);
                Ints(m, 64, 1); Ints(m, 72, 2, 0, 4);
                for (int i = 0; i < 3; i++) { int p = 96 + i * 32; Ints(m, p, 0); Ints(m, p + 8, 1); Marshal.WriteIntPtr(m, p + 16, IntPtr.Add(r, i * 20)); }
                Ints(m, 192, 3); Ints(m, 200, 0, 0);
                Ints(m, 224, 4); Ints(m, 232, 0, 0);
                const int maxLod = 0x7F7FFFFF;
                Ints(smp, 0, 0x55, 1, 1, 1, 0, 8, 1, 0, 0, maxLod, 0, 0, 0);   // s0 anisotropic x8 wrap
                Ints(smp, 52, 0x15, 3, 3, 3, 0, 1, 1, 0, 0, maxLod, 1, 0, 0);  // s1 linear clamp
                var rs = new D3D12_ROOT_SIGNATURE_DESC { NumParameters = 8, pParameters = m, NumStaticSamplers = 2, pStaticSamplers = smp, Flags = 1 }; // input layout allowed
                int hr = D3D12SerializeRootSignature(ref rs, 1, out sig, out err);
                if (hr < 0) throw new Exception("Siege root signature: " + (err != IntPtr.Zero ? Marshal.PtrToStringAnsi(Vtbl<BlobPtrDel>(err, 3)(err)) : hr.ToString("X8")));
                return sig;
            }
            finally { Marshal.FreeHGlobal(m); SafeRelease(ref err); }
        }
        internal static byte[] SiegeRootBytes()
        {
            IntPtr b = SiegeRootBlob();
            try { byte[] o = new byte[(int)Vtbl<BlobSizeDel>(b, 4)(b).ToUInt64()]; Marshal.Copy(Vtbl<BlobPtrDel>(b, 3)(b), o, 0, o.Length); return o; }
            finally { SafeRelease(ref b); }
        }

        // clearFmt 0 = no clear value; depth formats clear to 1.0, colours to 0.
        private IntPtr STex(uint w, uint h, int mips, uint fmt, uint samples, int flags, int state, uint clearFmt, string name)
        {
            IntPtr clr = IntPtr.Zero;
            try
            {
                if (clearFmt != 0) { clr = Marshal.AllocHGlobal(20); Ints(clr, 0, (int)clearFmt, clearFmt == F_D32 ? 0x3F800000 : 0, 0, 0, 0); }
                var hp = new D3D12_HEAP_PROPERTIES { Type = D3D12_HEAP_TYPE_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
                var rd = new D3D12_RESOURCE_DESC { Dimension = 3, Width = w, Height = h, DepthOrArraySize = 1, MipLevels = (ushort)mips, Format = fmt, SampleDesc = new DXGI_SAMPLE_DESC { Count = samples }, Layout = 0, Flags = flags };
                Guid iid = IID_ID3D12Resource; IntPtr res;
                ThrowIfFailed(Vtbl<CreateCommittedResourceDel>(_device, 27)(_device, ref hp, 0, ref rd, state, clr, ref iid, out res), "CreateTexture " + name);
                Name(res, name);
                return res;
            }
            finally { if (clr != IntPtr.Zero) Marshal.FreeHGlobal(clr); }
        }

        private void CreateSiegeTargets()
        {
            const int RTF = 1, DSF = 2, UAF = 4; string[] gn = { "SgAlbedoMs", "SgNormalMs", "SgVelocityMs" };
            for (int i = 0; i < 3; i++) _sGb[i] = STex(SgHW, SgHH, 1, SgGbufFormats[i], 2, RTF, ALLSRV, SgGbufFormats[i], gn[i]);
            _sDepth = STex(SgHW, SgHH, 1, F_R32T, 2, DSF, ALLSRV, F_D32, "SgDepthMs");
            _sLit = STex(SgHW, SgHH, 1, F_R11, 2, RTF, ALLSRV, F_R11, "SgLitMs");
            _sAo = STex(SgHW / 2, SgHH / 2, 1, F_R16F, 1, UAF, ALLSRV, 0, "SgAO");
            _sShadow = STex(SgShadowSize, SgShadowSize, 1, F_R32T, 1, DSF, ALLSRV, F_D32, "SgShadow");
            _sRes = STex(UW, UH, 1, F_RGBA16F, 1, RTF, ALLSRV, F_RGBA16F, "SgResolved");
            for (int i = 0; i < 2; i++)
            {
                _sHist[i] = STex(UW, UH, 1, F_RGBA16F, 1, RTF | UAF, ALLSRV, F_RGBA16F, "SgHistory" + i);
                _sBloom[i] = STex(UW / 4, UH / 4, 1, F_R11, 1, RTF, ALLSRV, F_R11, "SgBloom" + i);
            }
        }

        private IntPtr MapBuffer(IntPtr res, string name) { IntPtr p; ThrowIfFailed(Vtbl<ResMapDel>(res, 8)(res, 0, IntPtr.Zero, out p), "Map " + name); return p; }

        // Copies all mips of a square BC7 texture out of an upload buffer; returns the first byte after the data. Null list = size only.
        private static ulong SiegeCopyTexture(IntPtr l, IntPtr tex, IntPtr src, ulong off)
        {
            IntPtr m = Marshal.AllocHGlobal(96); Zero(m, 96);
            try
            {
                IntPtr dst = m, s = IntPtr.Add(m, 48);
                Marshal.WriteIntPtr(dst, 0, tex); Marshal.WriteIntPtr(s, 0, src); Marshal.WriteInt32(s, 8, 1);
                for (int mip = 0; mip < SgTexMips; mip++)
                {
                    uint size = SgTexSize >> mip, pitch = (size / 4 * 16 + 255) & ~255u;
                    off = (off + 511) & ~511UL;
                    if (l != IntPtr.Zero)
                    {
                        Marshal.WriteInt32(dst, 16, mip); Marshal.WriteInt64(s, 16, (long)off);
                        Ints(s, 24, (int)F_BC7, (int)size, (int)size, 1, (int)pitch);
                        Vtbl<CopyTextureRegionDel>(l, 16)(l, dst, 0, 0, 0, s, IntPtr.Zero);
                    }
                    off += (ulong)pitch * (size / 4);
                }
                return off;
            }
            finally { Marshal.FreeHGlobal(m); }
        }

        private void CreateSiegeBuffers()
        {
            const int UAV = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
            _sSlotBytes = SgFrameCb + (ulong)SgMaxObj * SgObjCb;
            _sUpload = CreateBuffer(_sSlotBytes * FramesInFlight, D3D12_HEAP_TYPE_UPLOAD, 0, D3D12_RESOURCE_STATE_GENERIC_READ, "SgConstantRing");
            _sUploadPtr = MapBuffer(_sUpload, "constant ring"); _sUploadVa = Va(_sUpload);
            for (int i = 0; i < FramesInFlight; i++) _sLights[i] = CreateBuffer(256 * 16, D3D12_HEAP_TYPE_DEFAULT, UAV, D3D12_RESOURCE_STATE_COMMON, "SgLights" + i);
            _bufCheck = CreateBuffer(CheckBufUints * 4UL, D3D12_HEAP_TYPE_DEFAULT, UAV, D3D12_RESOURCE_STATE_COMMON, "Check"); _vaCheck = Va(_bufCheck);
            _bufReadback = CreateBuffer(CheckBufUints * 4UL, D3D12_HEAP_TYPE_READBACK, 0, D3D12_RESOURCE_STATE_COPY_DEST, "Readback");

            Guid iidQh = new Guid("0d9658ae-ed45-469e-a61d-970ec583cab4");
            var qh = new SgQueryHeapDesc { Type = 1, Count = 2 * FramesInFlight };
            ThrowIfFailed(Vtbl<SgCreateQueryHeapDel>(_device, 39)(_device, ref qh, ref iidQh, out _sQuery), "CreateQueryHeap");
            _sQueryBuf = CreateBuffer(256, D3D12_HEAP_TYPE_READBACK, 0, D3D12_RESOURCE_STATE_COPY_DEST, "SgTimestamps"); _sQueryPtr = MapBuffer(_sQueryBuf, "timestamps");
            ThrowIfFailed(Vtbl<SgFreqDel>(_qDirect, 16)(_qDirect, out _sHz), "GetTimestampFrequency");

            // Random bits are valid BC7 blocks. Written once by the CPU before any GPU use.
            _sTexBytes = SiegeCopyTexture(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0);
            _sRand = new byte[16 * 1024 * 1024]; new Random(77).NextBytes(_sRand);
            _sNoise = CreateBuffer((ulong)_sRand.Length, D3D12_HEAP_TYPE_UPLOAD, 0, D3D12_RESOURCE_STATE_GENERIC_READ, "SgNoise");
            Marshal.Copy(_sRand, 0, MapBuffer(_sNoise, "noise"), _sRand.Length); Vtbl<ResUnmapDel>(_sNoise, 9)(_sNoise, 0, IntPtr.Zero);
            for (int i = 0; i < SgLoaders; i++)
            {
                _sLoadBuf[i] = CreateBuffer(2 * SgAlign(_sTexBytes) + SgAssetBufBytes, D3D12_HEAP_TYPE_UPLOAD, 0, D3D12_RESOURCE_STATE_GENERIC_READ, "SgLoaderUpload" + i);
                _sLoadPtr[i] = MapBuffer(_sLoadBuf[i], "loader upload");
            }

            // 32 small lumpy meshes (96-504 triangles), 32-byte vertices, 16-bit indices
            var v = new List<float>(); var ix = new List<short>(); var rng = new Random(9070);
            for (int m = 0; m < SgMeshes; m++)
            {
                int rings = 6 + (m % 5) * 2, segs = 8 + (m % 7) * 2; _sBaseV[m] = v.Count / 8; _sIdxStart[m] = (uint)ix.Count;
                for (int r = 0; r <= rings; r++) for (int g = 0; g <= segs; g++)
                {
                    double th = Math.PI * r / rings, ph = 2 * Math.PI * g / segs, rad = 1 + 0.18 * Math.Sin(ph * (2 + m % 4)) * Math.Sin(th * (1 + m % 3));
                    float nx = (float)(Math.Sin(th) * Math.Cos(ph)), ny = (float)Math.Cos(th), nz = (float)(Math.Sin(th) * Math.Sin(ph));
                    v.AddRange(new[] { nx * (float)rad, ny * (float)rad, nz * (float)rad, nx, ny, nz, 2f * g / segs, (float)r / rings });
                }
                for (int r = 0; r < rings; r++) for (int g = 0; g < segs; g++)
                {
                    int a = r * (segs + 1) + g, b = a + segs + 1;
                    ix.Add((short)a); ix.Add((short)(a + 1)); ix.Add((short)b); ix.Add((short)b); ix.Add((short)(a + 1)); ix.Add((short)(b + 1));
                }
                _sIdxCount[m] = (uint)ix.Count - _sIdxStart[m];
            }
            uint vbBytes = (uint)v.Count * 4, ibBytes = (uint)ix.Count * 2;
            if (vbBytes < 16384 * 4) throw new Exception("Vertex data is smaller than the result check expects");
            _sVb = CreateBuffer(vbBytes, D3D12_HEAP_TYPE_DEFAULT, 0, D3D12_RESOURCE_STATE_COMMON, "SgVertices");
            _sIb = CreateBuffer(ibBytes, D3D12_HEAP_TYPE_DEFAULT, 0, D3D12_RESOURCE_STATE_COMMON, "SgIndices");
            _sVbv = new SgView { Va = Va(_sVb), Bytes = vbBytes, FormatOrStride = 32 }; _sIbv = new SgView { Va = Va(_sIb), Bytes = ibBytes, FormatOrStride = F_R16U };
            _vaTlas[StaticTlas] = _sVbv.Va; // RecordCompare binds this as an unused root SRV; there is no ray tracing here
            IntPtr up = CreateBuffer((ulong)vbBytes + ibBytes, D3D12_HEAP_TYPE_UPLOAD, 0, D3D12_RESOURCE_STATE_GENERIC_READ, "SgMeshUpload"), p = MapBuffer(up, "mesh upload");
            Marshal.Copy(v.ToArray(), 0, p, v.Count); Marshal.Copy(ix.ToArray(), 0, IntPtr.Add(p, (int)vbBytes), ix.Count);
            Vtbl<ResUnmapDel>(up, 9)(up, 0, IntPtr.Zero);

            for (int i = 0; i < _sTex.Length; i++) _sTex[i] = STex(SgTexSize, SgTexSize, SgTexMips, F_BC7, 1, 0, D3D12_RESOURCE_STATE_COMMON, 0, "SgMaterial" + i);
            IntPtr c = _listCopy[0];
            if (Begin(_allocCopy[0], c, "Setup copy"))
            {
                Vtbl<CopyBufferRegionDel>(c, 15)(c, _sVb, 0, up, 0, vbBytes); Vtbl<CopyBufferRegionDel>(c, 15)(c, _sIb, 0, up, vbBytes, ibBytes);
                for (int i = 0; i < _sTex.Length; i++) SiegeCopyTexture(c, _sTex[i], _sNoise, (ulong)(i % 16) * 512 * 1024);
                if (Execute(_qCopy, c, _fenceCopy, ref _fvCopy, "Setup copy")) Drain();
            }
            ThrowIfFailed(_fail, "Siege upload: " + _failWhere);
            SafeRelease(ref up); // Drain above proved the copy has finished

            for (int i = 0; i < SgMaxObj; i++)
            {
                bool wall = i < 24; double a = (rng.NextDouble() * 2 - 1) * 1.4, d = wall ? 40 + rng.NextDouble() * 30 : 4 + Math.Pow(rng.NextDouble(), 0.7) * 55;
                _oX[i] = (float)(Math.Sin(a) * d); _oZ[i] = (float)(Math.Cos(a) * d); _oY[i] = (float)((rng.NextDouble() * 2 - 1) * (wall ? 14 : 2 + d * 0.35));
                _oS[i] = wall ? 9f + (float)rng.NextDouble() * 9f : 0.25f + (float)rng.NextDouble() * 1.3f; _oR[i] = (float)rng.NextDouble() * 6.28f;
                _oMesh[i] = rng.Next(SgMeshes); _oVar[i] = (i / 4 * 29 + 7) % SgVariants; _oTab[i] = (i / 3) % SgSets;
                int o = i * (SgObjCb / 4) + 24;
                for (int k = 0; k < 4; k++) _sObjData[o + k] = 0.3f + 0.7f * (float)rng.NextDouble();
                _sObjData[o + 4] = _oR[i];
            }
        }
        private static ulong SgAlign(ulong v) { return (v + 65535UL) & ~65535UL; }

        private void SiegeSrv(IntPtr res, uint fmt, int dim, int slot)
        {
            var at = At(_sCpu, _sInc, slot);
            if (fmt == 0) { Vtbl<ViewDel>(_device, 18)(_device, res, IntPtr.Zero, at); return; }
            IntPtr d = Marshal.AllocHGlobal(64);
            try { Zero(d, 64); Ints(d, 0, (int)fmt, dim, 0x1688); if (dim == 4) Ints(d, 16, 0, 1); Vtbl<ViewDel>(_device, 18)(_device, res, d, at); }
            finally { Marshal.FreeHGlobal(d); }
        }

        private void CreateSiegeViews()
        {
            _sHeap = Heap(0, SgHeapSize, 1, out _sCpu); _sInc = Vtbl<GetDescIncSizeDel>(_device, 15)(_device, 0); Vtbl<GetGpuHandleDel>(_sHeap, 10)(_sHeap, out _sGpu);
            D3D12_CPU_DESCRIPTOR_HANDLE r, z; Heap(2, 9, 0, out r); Heap(3, 3, 0, out z);
            uint ri = _rtvInc, zi = Vtbl<GetDescIncSizeDel>(_device, 15)(_device, 3);
            IntPtr[] rts = { _sGb[0], _sGb[1], _sGb[2], _sLit, _sRes, _sHist[0], _sHist[1], _sBloom[0], _sBloom[1] };
            for (int i = 0; i < rts.Length; i++) Vtbl<ViewDel>(_device, 20)(_device, rts[i], IntPtr.Zero, At(r, ri, i));
            for (int i = 0; i < 3; i++) _sRtGb[i] = At(r, ri, i);
            _sRtLit = At(r, ri, 3); _sRtRes = At(r, ri, 4);
            for (int i = 0; i < 2; i++) { _sRtHist[i] = At(r, ri, 5 + i); _sRtBloom[i] = At(r, ri, 7 + i); }
            _sDsv = At(z, zi, 0); _sDsvRead = At(z, zi, 1); _sDsvShadow = At(z, zi, 2);
            IntPtr d = Marshal.AllocHGlobal(32);
            try
            {
                Zero(d, 32); Ints(d, 0, (int)F_D32, 5, 0); Vtbl<ViewDel>(_device, 21)(_device, _sDepth, d, _sDsv);     // TEXTURE2DMS
                Ints(d, 8, 1); Vtbl<ViewDel>(_device, 21)(_device, _sDepth, d, _sDsvRead);                             // read-only depth
                Zero(d, 32); Ints(d, 0, (int)F_D32, 3, 0); Vtbl<ViewDel>(_device, 21)(_device, _sShadow, d, _sDsvShadow); // TEXTURE2D
            }
            finally { Marshal.FreeHGlobal(d); }
            // One screen table per history parity: slot 8 is always the previous history and slot 9 the current one, so no shader names a texture that is being written.
            for (int cur = 0; cur < 2; cur++)
            {
                int b = SgScreenBase + cur * 16;
                SiegeSrv(_sGb[0], 0, 0, b); SiegeSrv(_sGb[1], 0, 0, b + 1); SiegeSrv(_sGb[2], 0, 0, b + 2); SiegeSrv(_sDepth, F_R32F, 6, b + 3);
                SiegeSrv(_sLit, 0, 0, b + 4); SiegeSrv(_sAo, 0, 0, b + 5); SiegeSrv(_sShadow, F_R32F, 4, b + 6); SiegeSrv(_sRes, 0, 0, b + 7);
                SiegeSrv(_sHist[cur ^ 1], 0, 0, b + 8); SiegeSrv(_sHist[cur], 0, 0, b + 9); SiegeSrv(_sBloom[0], 0, 0, b + 10); SiegeSrv(_sBloom[1], 0, 0, b + 11);
                Vtbl<UavViewDel>(_device, 19)(_device, _sAo, IntPtr.Zero, IntPtr.Zero, At(_sCpu, _sInc, SgUavBase + cur * 8));
                Vtbl<UavViewDel>(_device, 19)(_device, _sHist[cur], IntPtr.Zero, IntPtr.Zero, At(_sCpu, _sInc, SgUavBase + cur * 8 + 1));
            }
            for (int i = 0; i < _sTex.Length; i++) SiegeSrv(_sTex[i], 0, 0, SgMatBase + i);
        }
        private ulong SgTable(int first) { return _sGpu + (ulong)first * _sInc; }

        // ---- pipelines ------------------------------------------------------------------------------
        internal static string SgGeoDefs(int v) { return "#define VAR " + v + "\n#define VSV " + (v & 3) + "\n#define ALPHA " + ((v >> 2) & 1) + "\n#define FEAT " + (v >> 3) + "\n"; }
        internal static string SgAssetDefs(int v) { return SgGeoDefs((v % 6) * 8) + "#define ASSET 1\n#define UNIQ " + (0.17 + (v % 5000) * 0.0001).ToString("F5", CultureInfo.InvariantCulture) + "f\n"; }
        private static byte[] SgCompile(string defs, string entry, string target) { return DxcHelper.Compile65(defs + SiegeHlsl, entry, target); }

        // depth: 0 none, 1 test and write, 2 test only. blend: 0 off, 1 additive, 2 alpha.
        private IntPtr SgPso(byte[] vs, byte[] ps, uint[] formats, uint dsv, uint samples, int depth, int blend, int cull, bool mesh, int bias, string name)
        {
            GCHandle hv = GCHandle.Alloc(vs, GCHandleType.Pinned), hp = GCHandle.Alloc(ps ?? new byte[1], GCHandleType.Pinned);
            try
            {
                var bl = new D3D12_BLEND_DESC { RenderTarget = new D3D12_RENDER_TARGET_BLEND_DESC[8] };
                bl.RenderTarget[0].RenderTargetWriteMask = 0xF;
                if (blend != 0) bl.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC { BlendEnable = 1, SrcBlend = 5, DestBlend = blend == 1 ? 2 : 6, BlendOp = 1, SrcBlendAlpha = 2, DestBlendAlpha = 2, BlendOpAlpha = 1, RenderTargetWriteMask = 0xF };
                var f = new uint[8]; Array.Copy(formats, f, formats.Length);
                var d = new D3D12_GRAPHICS_PIPELINE_STATE_DESC
                {
                    pRootSignature = _sRoot, VS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hv.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)vs.Length },
                    BlendState = bl, SampleMask = 0xFFFFFFFF, RasterizerState = new D3D12_RASTERIZER_DESC { FillMode = 3, CullMode = cull, DepthBias = bias, SlopeScaledDepthBias = bias != 0 ? 2f : 0f, DepthClipEnable = 1 },
                    DepthStencilState = new D3D12_DEPTH_STENCIL_DESC { DepthEnable = depth != 0 ? 1 : 0, DepthWriteMask = depth == 1 ? 1 : 0, DepthFunc = 4 },
                    PrimitiveTopologyType = 3, NumRenderTargets = (uint)formats.Length, RTVFormats = f, DSVFormat = dsv, SampleDesc = new DXGI_SAMPLE_DESC { Count = samples }
                };
                if (ps != null) d.PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hp.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)ps.Length };
                if (mesh) d.InputLayout = new D3D12_INPUT_LAYOUT_DESC { pInputElementDescs = _sLayout, NumElements = 3 };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                ThrowIfFailed(Vtbl<CreateGraphicsPsoDel>(_device, 10)(_device, ref d, ref iid, out pso), "Create pipeline " + name);
                Name(pso, name);
                return pso;
            }
            finally { hv.Free(); hp.Free(); }
        }
        private IntPtr SgCs(string entry)
        {
            byte[] cs = SgCompile("", entry, "cs_6_5"); GCHandle h = GCHandle.Alloc(cs, GCHandleType.Pinned);
            try
            {
                var d = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = _sRoot, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = h.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)cs.Length } };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                ThrowIfFailed(Vtbl<CreateComputePsoDel>(_device, 11)(_device, ref d, ref iid, out pso), "Create pipeline " + entry);
                Name(pso, entry);
                return pso;
            }
            finally { h.Free(); }
        }

        private byte[] _sVs0; // plain mesh vertex shader, shared with the loader thread
        private void CreateSiegePipelines()
        {
            // D3D12_INPUT_ELEMENT_DESC is 32 bytes. Kept allocated: the loader thread keeps creating pipelines with it.
            _sLayout = Marshal.AllocHGlobal(96); string[] sem = { "POSITION", "NORMAL", "TEXCOORD" }; int[] fmt = { 6, 6, 16 }, off = { 0, 12, 24 };
            for (int i = 0; i < 3; i++) { Marshal.WriteIntPtr(_sLayout, i * 32, Marshal.StringToHGlobalAnsi(sem[i])); Ints(_sLayout, i * 32 + 8, 0, fmt[i], 0, off[i], 0, 0); }
            byte[][] vs = new byte[4][]; uint[] none = new uint[0]; byte[] alpha = SgCompile("", "PSAlpha", "ps_6_5"), full = SgCompile("", "VSFull", "vs_6_5");
            for (int i = 0; i < 4; i++)
            {
                vs[i] = SgCompile(SgGeoDefs(i), "VSMain", "vs_6_5");
                _sPre[i] = SgPso(vs[i], null, none, F_D32, 2, 1, 0, 1, true, 0, "SgPre" + i);
                _sPre[i + 4] = SgPso(vs[i], alpha, none, F_D32, 2, 1, 0, 1, true, 0, "SgPreAlpha" + i);
                _sShadowPso[i] = SgPso(vs[i], null, none, F_D32, 1, 1, 0, 1, true, 1000, "SgShadow" + i);
            }
            _sVs0 = vs[0];
            for (int v = 0; v < SgVariants; v++)
                _sGeo[v] = SgPso(vs[v & 3], SgCompile(SgGeoDefs(v), "PSGeo", "ps_6_5"), SgGbufFormats, F_D32, 2, v % 6 == 0 ? 1 : 2, 0, v % 5 == 0 ? 3 : 1, true, 0, "SgGeo" + v);
            _sPLight = SgPso(full, SgCompile("", "PSLight", "ps_6_5"), new[] { F_R11 }, 0, 2, 0, 0, 1, false, 0, "SgLight");
            _sPBoom = SgPso(SgCompile("", "VSBoom", "vs_6_5"), SgCompile("", "PSBoom", "ps_6_5"), new[] { F_R11 }, F_D32, 2, 2, 1, 1, false, 0, "SgParticles");
            _sPResolve = SgPso(full, SgCompile("", "PSResolve", "ps_6_5"), new[] { F_RGBA16F }, 0, 1, 0, 0, 1, false, 0, "SgResolve");
            _sPTaa = SgPso(full, SgCompile("", "PSTaa", "ps_6_5"), new[] { F_RGBA16F }, 0, 1, 0, 0, 1, false, 0, "SgTaaPixel");
            _sPBloomDown = SgPso(full, SgCompile("", "PSBloomDown", "ps_6_5"), new[] { F_R11 }, 0, 1, 0, 0, 1, false, 0, "SgBloomDown");
            _sPBloomBlur = SgPso(full, SgCompile("", "PSBloomBlur", "ps_6_5"), new[] { F_R11 }, 0, 1, 0, 0, 1, false, 0, "SgBloomBlur");
            _sPTone = SgPso(full, SgCompile("", "PSTone", "ps_6_5"), new[] { DXGI_FORMAT_R8G8B8A8_UNORM }, 0, 1, 0, 0, 1, false, 0, "SgTone");
            _sPUi = SgPso(SgCompile("", "VSUi", "vs_6_5"), SgCompile("", "PSUi", "ps_6_5"), new[] { DXGI_FORMAT_R8G8B8A8_UNORM }, 0, 1, 0, 2, 1, false, 0, "SgUi");
            _sCAo = SgCs("CSAo"); _sCLights = SgCs("CSLights"); _sCTaa = SgCs("CSTaa");
            _sPsoCheck = CreateComputePso65(SiegeCheckHlsl); _psoFp16 = CreateComputePso65(ShaderFp16Wave32); _psoLds = CreateComputePso65(ShaderLds);
            _psoPoison = CreateComputePso65(ShaderPoison); _psoCompare = CreateComputePso65(ShaderCompare);
        }

        // ---- result checks: fixed-input work whose output must be bit-identical every time ------------
        private void SiegeRecordChecks(IntPtr l, int block)
        {
            ulong va = _vaCheck + (ulong)block * BlockUints * 4UL, sec = SectionUints * 4UL;
            Dispatch(l, _sPsoCheck, _sVbv.Va, va, SectionUints / 64, 48, 4321u, 16383u, 0);
            Dispatch(l, _psoFp16, _sVbv.Va, va + sec, 512, 32, 778u, 16383u, 0);
            Dispatch(l, _psoLds, _sVbv.Va, va + 2 * sec, 256, 16, 779u, 16383u, 0);
        }
        private void BuildSiegeReferences()
        {
            IntPtr l = _listAsync[0];
            if (Begin(_allocAsync[0], l, "Reference"))
            {
                SiegeRecordChecks(l, 0); UavBarrier(l, _bufCheck); SiegeRecordChecks(l, 1); RecordCompare(l, 1);
                if (Execute(_qAsync, l, _fenceAsync, ref _fvAsync, "Reference")) Drain();
            }
            ThrowIfFailed(_fail, "Reference pass: " + _failWhere);
            uint[] m = SiegeVerify();
            ThrowIfFailed(_fail, "Reference readback: " + _failWhere);
            if (m[0] + m[1] + m[2] != 0) throw new Exception("Reference results differ while idle; verification would not be reliable");
        }
        public uint[] SiegeVerify() { return ReadCounters(); } // cumulative mismatches: hash, FP16, LDS, (unused)

        // ---- recording helpers ----------------------------------------------------------------------
        private void SBar(IntPtr res, int before, int after)
        {
            _sBars[_sBarN++] = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = res, Subresource = 0xFFFFFFFF, StateBefore = before, StateAfter = after } };
        }
        private void SFlush(IntPtr l) { Vtbl<SgBarriersDel>(l, 26)(l, (uint)_sBarN, _sBars); _sBarN = 0; }
        private void SBindGfx(IntPtr l, int cur, ulong cb)
        {
            Vtbl<SetDescHeapsDel>(l, 28)(l, 1, new[] { _sHeap });
            Vtbl<SetRootSigDel>(l, 30)(l, _sRoot);
            _sRec.Attach(l);
            _sRec.Cbv(0, cb); _sRec.Cbv(1, cb + SgFrameCb);
            _sRec.Table(4, SgTable(SgScreenBase + cur * 16)); _sRec.Material(SgTable(SgMatBase));
            for (uint i = 0; i < 4; i++) _sRec.Const(i, 0);
        }
        private void SBindCs(IntPtr l, int cur, ulong cb)
        {
            Vtbl<SetDescHeapsDel>(l, 28)(l, 1, new[] { _sHeap });
            Vtbl<SetRootSigDel>(l, 29)(l, _sRoot);
            Vtbl<SgU64Del>(l, 37)(l, 0, cb);
            Vtbl<SetTableDel>(l, 31)(l, 4, SgTable(SgScreenBase + cur * 16)); Vtbl<SetTableDel>(l, 31)(l, 5, SgTable(SgUavBase + cur * 8));
        }
        private void STargets(IntPtr l, D3D12_CPU_DESCRIPTOR_HANDLE rt) { Vtbl<OMSetTargetsDel>(l, 46)(l, 1, new[] { rt }, 0, null); }
        private void SMeshInput(IntPtr l) { Vtbl<SgVbDel>(l, 44)(l, 0, 1, ref _sVbv); Vtbl<SgIbDel>(l, 43)(l, ref _sIbv); }
        private SgAsset AssetFor(int i) { int k = (i - 24) >> 3; return i >= 24 && k < _sActive.Count ? _sActive[k] : null; }

        // ---- streamed assets: created on the loader thread, adopted, retired and destroyed on the render thread ----------------
        private void SiegeLoaderLoop()
        {
            int v = 0; ulong tex = SgAlign(_sTexBytes);
            try
            {
                while (!_sLoadStop && _fail == 0)
                {
                    if (!_sLoadOn || Thread.VolatileRead(ref _sLive) >= SgMaxAssets) { Thread.Sleep(2); continue; }
                    int u = v % SgLoaders;
                    if (!Wait(_fenceBurst, _evBurst, _sLoadFv[u], "Loader")) break; // the GPU must have finished reading this upload buffer
                    var a = new SgAsset();
                    for (int k = 0; k < 2; k++) Marshal.Copy(_sRand, ((v * 2 + k) % 64) * 65536, IntPtr.Add(_sLoadPtr[u], (int)(tex * (ulong)k)), (int)_sTexBytes);
                    Marshal.Copy(_sRand, (v % 128) * 65536, IntPtr.Add(_sLoadPtr[u], (int)(2 * tex)), (int)SgAssetBufBytes);
                    for (int k = 0; k < 2; k++) a.Tex[k] = STex(SgTexSize, SgTexSize, SgTexMips, F_BC7, 1, 0, D3D12_RESOURCE_STATE_COMMON, 0, "SgStreamTex" + v + "_" + k);
                    a.Buf = CreateBuffer(SgAssetBufBytes, D3D12_HEAP_TYPE_DEFAULT, 0, D3D12_RESOURCE_STATE_COMMON, "SgStreamBuf" + v); a.BufVa = Va(a.Buf);
                    IntPtr l = _slL[u];
                    if (!Begin(_saL[u], l, "Loader")) break;
                    for (int k = 0; k < 2; k++) SiegeCopyTexture(l, a.Tex[k], _sLoadBuf[u], tex * (ulong)k);
                    Vtbl<CopyBufferRegionDel>(l, 15)(l, a.Buf, 0, _sLoadBuf[u], 2 * tex, SgAssetBufBytes);
                    if (!Execute(_qBurst, l, _fenceBurst, ref _fvBurst, "Loader")) break;
                    a.CopyFv = _sLoadFv[u] = _fvBurst;
                    // Unique shader text each time, so the driver really compiles it. The copy above runs meanwhile.
                    a.Pso = SgPso(_sVs0, SgCompile(SgAssetDefs(v), "PSGeo", "ps_6_5"), SgGbufFormats, F_D32, 2, 2, 0, 1, true, 0, "SgStreamPso" + v);
                    Interlocked.Increment(ref _sLive); SiegeAssetsMade++; v++;
                    lock (_sReady) _sReady.Enqueue(a);
                }
            }
            catch (Exception ex) { SiegeLoadError = ex.Message; Ok(CheckDeviceRemoved(), "Loader thread: " + ex.Message); }
        }

        // Runs at the start of a frame. Returns the loader-queue fence value the direct queue has to wait for (0 = none).
        private ulong SiegeAssets(bool loading)
        {
            _sLoadOn = loading;
            // Retire: anything here was last used by a frame that is already submitted, so _fvDirect covers it.
            for (int n = 0; _sActive.Count > (loading ? 14 : 0) && n < 2; n++) { var a = _sActive[0]; _sActive.RemoveAt(0); a.LastDirect = _fvDirect; _sGrave.Enqueue(a); }
            // Destroy: only after both queues that touched it have passed its fence values.
            if (_sGrave.Count > 0)
            {
                ulong d = Vtbl<FenceGetCompletedDel>(_fenceDirect, 8)(_fenceDirect), b = Vtbl<FenceGetCompletedDel>(_fenceBurst, 8)(_fenceBurst);
                if (d != ulong.MaxValue && b != ulong.MaxValue)
                    while (_sGrave.Count > 0 && _sGrave.Peek().LastDirect <= d && _sGrave.Peek().CopyFv <= b) { var a = _sGrave.Dequeue(); _sFree.Push(a.Slot); DestroyAsset(a); }
            }
            ulong wait = 0;
            while (_sFree.Count > 0)
            {
                SgAsset a; lock (_sReady) { if (_sReady.Count == 0) break; a = _sReady.Dequeue(); }
                a.Slot = _sFree.Pop(); // free slots are never referenced by unfinished frames
                for (int k = 0; k < SgSetTex; k++) SiegeSrv(a.Tex[k & 1], 0, 0, SgAssetBase + a.Slot * SgSetTex + k);
                _sActive.Add(a); wait = Math.Max(wait, a.CopyFv);
            }
            return wait;
        }
        private void DestroyAsset(SgAsset a)
        {
            for (int k = 0; k < 2; k++) SafeRelease(ref a.Tex[k]);
            SafeRelease(ref a.Buf); SafeRelease(ref a.Pso); Interlocked.Decrement(ref _sLive); SiegeAssetsFreed++;
        }
        public bool SiegeStop()
        {
            _sLoadOn = false; _sLoadStop = true;
            bool joined = _sLoader == null || _sLoader.Join(15000);
            if (_fail != 0 || !joined || !Drain() || !Wait(_fenceBurst, _evBurst, _fvBurst, "Loader")) return joined;
            foreach (var a in _sActive) DestroyAsset(a); _sActive.Clear();
            while (_sGrave.Count > 0) DestroyAsset(_sGrave.Dequeue());
            while (_sReady.Count > 0) DestroyAsset(_sReady.Dequeue());
            return joined;
        }

        // ---- per-frame CPU data ---------------------------------------------------------------------
        private static float Halton(uint i, uint b) { float f = 1, r = 0; while (i > 0) { f /= b; r += f * (i % b); i /= b; } return r; }

        private void WriteSiegeConstants(int s, SiegeCfg c, float time)
        {
            // This slot's fences were waited on just before, so the GPU no longer reads this part of the ring.
            float[] f = _sFrameData; float yaw = (float)(Math.Sin(time * 0.7) * 0.6 + Math.Sin(time * 2.9) * 0.08), cs = (float)Math.Cos(yaw), sn = (float)Math.Sin(yaw);
            float cx = (float)Math.Sin(time * 0.4) * 1.5f, cz = (float)Math.Cos(time * 0.3) * 1.5f, cy = 0.5f;
            const float A = 1.0005003f, B = -0.10005003f, sy = 16f / 9f; // near 0.1, far 200
            float fd = -(sn * cx + cs * cz);
            float[] vp = { cs, 0, -sn, -(cs * cx - sn * cz), 0, sy, 0, -sy * cy, A * sn, 0, A * cs, A * fd + B, sn, 0, cs, fd };
            Array.Copy(vp, 0, f, 0, 16); Array.Copy(_sHasPrev ? _sPrevVp : vp, 0, f, 16, 16); Array.Copy(vp, _sPrevVp, 16);
            float[] lvp = { 1f / 70, 0, 0, 0, 0, 0, 1f / 70, -0.4f, 0, -1f / 80, 0, 0.5f, 0, 0, 0, 1 }; Array.Copy(lvp, 0, f, 32, 16);
            f[48] = (Halton(_sFrame % 16 + 1, 2) - 0.5f) / SgHW; f[49] = (Halton(_sFrame % 16 + 1, 3) - 0.5f) / SgHH; f[50] = cx; f[51] = cz;
            f[52] = time; f[53] = _sHasPrev ? _sPrevTime : time; f[54] = c.Flash; f[55] = cy;
            f[56] = f[57] = f[58] = f[59] = 0; f[60] = SgHW; f[61] = SgHH; f[62] = UW; f[63] = UH;
            IntPtr p = IntPtr.Add(_sUploadPtr, (int)((ulong)s * _sSlotBytes)); Marshal.Copy(f, 0, p, 64);
            uint lights = (uint)Math.Max(1, Math.Min(160, Math.Round(24 * SiegeK * c.K)));
            Ints(p, 224, unchecked((int)_sFrame), (int)lights, (int)(_sFrame & 1), unchecked((int)(_sFrame / 12)));

            float[] o = _sObjData; int n = Math.Min(c.Objects, SgMaxObj);
            for (int i = 0; i < n; i++)
            {
                int k = i * (SgObjCb / 4); bool had = o[k + 29] != 0;
                if (had) Array.Copy(o, k, o, k + 12, 12);
                float a = _oR[i] + (i < 24 ? 0 : time * (0.2f + (i % 5) * 0.25f)), sc = _oS[i], ca = (float)Math.Cos(a) * sc, sa = (float)Math.Sin(a) * sc;
                o[k] = ca; o[k + 1] = 0; o[k + 2] = sa; o[k + 3] = _oX[i]; o[k + 4] = 0; o[k + 5] = sc; o[k + 6] = 0; o[k + 7] = _oY[i] + (i < 24 ? 0 : sa * 0.2f);
                o[k + 8] = -sa; o[k + 9] = 0; o[k + 10] = ca; o[k + 11] = _oZ[i]; o[k + 29] = 1;
                if (!had) Array.Copy(o, k, o, k + 12, 12);
            }
            Marshal.Copy(o, 0, IntPtr.Add(p, SgFrameCb), n * (SgObjCb / 4));
            _sPrevTime = time; _sHasPrev = true;
        }

        // ---- one frame: 5 direct submissions + 1 or 2 async ones ------------------------------------------
        // Clock option: a tiny, bounded shader fills the gap after each frame, so the GPU never idles and the clock stays near its ceiling.
        public bool SiegeFillOn; public uint SiegeFill = 900000; private ulong _sFillFv; private IntPtr _sFillBuf;
        private IntPtr[] _saF = new IntPtr[FramesInFlight], _slF = new IntPtr[FramesInFlight];
        public void SiegeEnableFill()
        {
            CreateLists(D3D12_COMMAND_LIST_TYPE_COMPUTE, "SgFill", _saF, _slF); _psoScalar = CreateComputePso65(ShaderScalar);
            _sFillBuf = CreateBuffer(65536UL * FramesInFlight, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, "SiegeFill"); SiegeFillOn = true;
        }

        public bool SiegeFrame(SiegeCfg c, float time)
        {
            int s = _slot; _slot = (_slot + 1) % FramesInFlight;
            if (!(Wait(_fenceDirect, _evDirect, _slotDirectFv[s], "Direct") && Wait(_fenceAsync, _evAsync, _slotAsyncFv[s], "AsyncCompute"))) return false;
            if (SiegeFillOn)
            {
                bool idle = Vtbl<FenceGetCompletedDel>(_fenceAsync, 8)(_fenceAsync) >= _sFillFv && Vtbl<FenceGetCompletedDel>(_fenceDirect, 8)(_fenceDirect) >= _fvDirect;
                SiegeFill = (uint)Math.Max(5000, Math.Min(1500000, SiegeFill * (idle ? 1.10 : 0.99))); // grow when the GPU ran dry, shrink slowly when it was still busy
            }
            if (_sTimed[s])
            {
                long t0 = Marshal.ReadInt64(_sQueryPtr, s * 16), t1 = Marshal.ReadInt64(_sQueryPtr, s * 16 + 8);
                if (t1 > t0 && _sHz > 0) { SiegeGpuMs = (t1 - t0) * 1000.0 / _sHz; if (_sSlotFlash[s]) SiegeFlashMs = SiegeGpuMs; }
            }
            long cpu0 = Stopwatch.GetTimestamp();
            int cur = (int)(_sFrame & 1), objs = Math.Min(c.Objects, SgMaxObj); ulong cb = _sUploadVa + (ulong)s * _sSlotBytes, obj = cb + SgFrameCb, lights = Va(_sLights[s]);
            ulong streamed = SiegeAssets(c.Loading);
            WriteSiegeConstants(s, c, time);
            _sRec.Draws = 0;

            // DIRECT 1: depth pre-pass + G-buffer with velocity, both 1920x1080 2x MSAA
            int di = s * SgPasses; IntPtr l = _slD[di];
            if (!Begin(_saD[di], l, "Geometry")) return false;
            Vtbl<SgEndQueryDel>(l, 53)(l, _sQuery, 2, (uint)(s * 2)); // 2 = timestamp
            SBar(_sDepth, ALLSRV, DEPTH_WRITE); for (int g = 0; g < 3; g++) SBar(_sGb[g], ALLSRV, RT); SBar(_sAo, ALLSRV, UAVS); SFlush(l);
            Vtbl<ClearDsvDel>(l, 47)(l, _sDsv, 1, 1f, 0, 0, IntPtr.Zero);
            var clear = Vtbl<SgClearRtvDel>(l, 48); for (int g = 0; g < 3; g++) clear(l, _sRtGb[g], new float[4], 0, IntPtr.Zero);
            SBindGfx(l, cur, cb); Viewport(l, SgHW, SgHH); SMeshInput(l);
            Vtbl<OMSetTargetsDel>(l, 46)(l, 0, null, 0, new[] { _sDsv });
            for (int i = 0; i < objs; i++)
            {
                SgAsset a = AssetFor(i); int v = a != null ? 0 : _oVar[i], m = _oMesh[i];
                _sRec.Pso(_sPre[v & 7]);
                if ((v & 4) != 0) _sRec.Material(SgTable(SgMatBase + _oTab[i] * SgSetTex));
                _sRec.Cbv(1, obj + (ulong)(i * SgObjCb)); _sRec.DrawIdx(_sIdxCount[m], _sIdxStart[m], _sBaseV[m]);
            }
            Vtbl<OMSetTargetsDel>(l, 46)(l, 3, _sRtGb, 0, new[] { _sDsv });
            for (int i = 0; i < objs; i++)
            {
                SgAsset a = AssetFor(i); int m = _oMesh[i];
                if (a != null) { _sRec.Pso(a.Pso); _sRec.Material(SgTable(SgAssetBase + a.Slot * SgSetTex)); _sRec.Srv(6, a.BufVa); }
                else { _sRec.Pso(_sGeo[_oVar[i]]); _sRec.Material(SgTable(SgMatBase + _oTab[i] * SgSetTex)); }
                _sRec.Cbv(1, obj + (ulong)(i * SgObjCb)); _sRec.DrawIdx(_sIdxCount[m], _sIdxStart[m], _sBaseV[m]);
            }
            SBar(_sDepth, DEPTH_WRITE, ALLSRV); for (int g = 0; g < 3; g++) SBar(_sGb[g], RT, ALLSRV); SFlush(l);
            if (streamed != 0 && !GpuWait(_qDirect, _fenceBurst, streamed, "Geometry waits for streaming")) return false;
            if (!UeSubmit(_qDirect, l, _fenceDirect, ref _fvDirect, "Geometry")) return false;
            ulong afterGeo = _fvDirect;

            // COMPUTE 1: light list + ambient occlusion, overlapping the shadow pass
            IntPtr q = _slA[s * 2];
            if (!Begin(_saA[s * 2], q, "AsyncAO")) return false;
            SBindCs(q, cur, cb); Vtbl<SetRootUavDel>(q, 41)(q, 7, lights);
            Vtbl<SetPsoDel>(q, 25)(q, _sCLights); Vtbl<DispatchDel>(q, 14)(q, 2, 1, 1);
            Vtbl<SetPsoDel>(q, 25)(q, _sCAo); Vtbl<DispatchDel>(q, 14)(q, SgHW / 2 / 8, (SgHH / 2 + 7) / 8, 1);
            if (c.Verify)
            {
                Dispatch(q, _psoPoison, _sVbv.Va, _vaCheck, (SectionUints * 2 + 16384) / 64, (uint)(1 + s) * BlockUints, 0, 0, 0); UavBarrier(q, _bufCheck);
                SiegeRecordChecks(q, 1 + s); RecordCompare(q, 1 + s); ChecksRun++;
            }
            if (!GpuWait(_qAsync, _fenceDirect, afterGeo, "AO waits for depth") || !UeSubmit(_qAsync, q, _fenceAsync, ref _fvAsync, "AsyncAO")) return false;
            _slotAsyncFv[s] = _fvAsync; ulong afterAo = _fvAsync;

            // DIRECT 2: shadow map
            l = _slD[++di];
            if (!Begin(_saD[di], l, "Shadow")) return false;
            SBar(_sShadow, ALLSRV, DEPTH_WRITE); SFlush(l);
            Vtbl<ClearDsvDel>(l, 47)(l, _sDsvShadow, 1, 1f, 0, 0, IntPtr.Zero);
            SBindGfx(l, cur, cb); Viewport(l, SgShadowSize, SgShadowSize); SMeshInput(l); _sRec.Const(0, 1);
            Vtbl<OMSetTargetsDel>(l, 46)(l, 0, null, 0, new[] { _sDsvShadow });
            for (int i = 24; i < Math.Min(objs, 24 + c.Shadow); i++)
            {
                int m = _oMesh[i]; _sRec.Pso(_sShadowPso[AssetFor(i) != null ? 0 : _oVar[i] & 3]);
                _sRec.Cbv(1, obj + (ulong)(i * SgObjCb)); _sRec.DrawIdx(_sIdxCount[m], _sIdxStart[m], _sBaseV[m]);
            }
            SBar(_sShadow, DEPTH_WRITE, ALLSRV); SFlush(l);
            if (!UeSubmit(_qDirect, l, _fenceDirect, ref _fvDirect, "Shadow")) return false;

            // DIRECT 3: per-sample lighting, particles, checkerboard resolve to 4K, and temporal anti-aliasing when it is a pixel shader
            l = _slD[++di]; int big = Math.Min(c.Big, 64), small = Math.Min(c.Small, 200);
            if (!Begin(_saD[di], l, "LightResolve")) return false;
            SBar(_sAo, UAVS, ALLSRV); SBar(_sLit, ALLSRV, RT); SFlush(l);
            SBindGfx(l, cur, cb); _sRec.Srv(6, lights); Viewport(l, SgHW, SgHH);
            STargets(l, _sRtLit); _sRec.Pso(_sPLight); _sRec.Draw(3);
            if (big + small > 0)
            {
                SBar(_sDepth, ALLSRV, DEPTH_READ_SRV); SFlush(l);
                Vtbl<OMSetTargetsDel>(l, 46)(l, 1, new[] { _sRtLit }, 0, new[] { _sDsvRead }); _sRec.Pso(_sPBoom);
                for (int i = 0; i < big + small; i++)
                {
                    _sRec.Material(SgTable(SgMatBase + i % SgSets * SgSetTex)); _sRec.Const(1, (uint)i); _sRec.Const(2, i < big ? 1u : 0u); _sRec.Draw(i < big ? 6u : 24u);
                }
                SBar(_sDepth, DEPTH_READ_SRV, ALLSRV); SFlush(l);
            }
            SBar(_sLit, RT, ALLSRV); SBar(_sRes, ALLSRV, RT); SFlush(l);
            Viewport(l, UW, UH); STargets(l, _sRtRes); _sRec.Pso(_sPResolve); _sRec.Draw(3);
            SBar(_sRes, RT, ALLSRV); SBar(_sHist[cur], ALLSRV, c.TaaCs ? UAVS : RT); SFlush(l);
            if (!c.TaaCs) { STargets(l, _sRtHist[cur]); _sRec.Pso(_sPTaa); _sRec.Draw(3); SBar(_sHist[cur], RT, ALLSRV); SFlush(l); }
            if (!GpuWait(_qDirect, _fenceAsync, afterAo, "Lighting waits for AO") || !UeSubmit(_qDirect, l, _fenceDirect, ref _fvDirect, "LightResolve")) return false;

            // COMPUTE 2: the same temporal anti-aliasing on the async queue, overlapping bloom
            ulong afterTaa = 0;
            if (c.TaaCs)
            {
                q = _slA[s * 2 + 1];
                if (!Begin(_saA[s * 2 + 1], q, "AsyncTAA")) return false;
                SBindCs(q, cur, cb); Vtbl<SetPsoDel>(q, 25)(q, _sCTaa); Vtbl<DispatchDel>(q, 14)(q, UW / 8, UH / 8, 1);
                if (!GpuWait(_qAsync, _fenceDirect, _fvDirect, "TAA waits for resolve") || !UeSubmit(_qAsync, q, _fenceAsync, ref _fvAsync, "AsyncTAA")) return false;
                _slotAsyncFv[s] = afterTaa = _fvAsync;
            }

            // DIRECT 4: bloom, reads only the resolved image
            l = _slD[++di];
            if (!Begin(_saD[di], l, "Bloom")) return false;
            SBindGfx(l, cur, cb); Viewport(l, UW / 4, UH / 4);
            SBar(_sBloom[0], ALLSRV, RT); SFlush(l); STargets(l, _sRtBloom[0]); _sRec.Pso(_sPBloomDown); _sRec.Draw(3);
            SBar(_sBloom[0], RT, ALLSRV); SBar(_sBloom[1], ALLSRV, RT); SFlush(l); STargets(l, _sRtBloom[1]); _sRec.Pso(_sPBloomBlur); _sRec.Draw(3);
            SBar(_sBloom[1], RT, ALLSRV); SFlush(l);
            if (!UeSubmit(_qDirect, l, _fenceDirect, ref _fvDirect, "Bloom")) return false;

            // DIRECT 5: tone map, HUD, present
            l = _slD[++di]; uint bi = Vtbl<SwapGetBackBufIdxDel>(_swapChain, 36)(_swapChain); IntPtr bb = _backBuffers[bi];
            if (!Begin(_saD[di], l, "TonePresent")) return false;
            if (c.TaaCs) SBar(_sHist[cur], UAVS, ALLSRV);
            SBar(bb, D3D12_RESOURCE_STATE_PRESENT, RT); SFlush(l);
            SBindGfx(l, cur, cb); Viewport(l, UW, UH); STargets(l, At(_rtvBase, _rtvInc, (int)bi)); _sRec.Pso(_sPTone); _sRec.Draw(3);
            _sRec.Pso(_sPUi);
            for (int i = 0; i < Math.Min(c.Ui, 200); i++) { _sRec.Material(SgTable(SgMatBase + i / 8 % SgSets * SgSetTex)); _sRec.Const(1, (uint)i); _sRec.Draw(6); }
            SBar(bb, RT, D3D12_RESOURCE_STATE_PRESENT); SFlush(l);
            Vtbl<SgEndQueryDel>(l, 53)(l, _sQuery, 2, (uint)(s * 2 + 1));
            Vtbl<SgResolveQueryDel>(l, 54)(l, _sQuery, 2, (uint)(s * 2), 2, _sQueryBuf, (ulong)(s * 16));
            if (!GpuWait(_qDirect, _fenceAsync, afterTaa, "Tone map waits for TAA") || !UeSubmit(_qDirect, l, _fenceDirect, ref _fvDirect, "TonePresent")) return false;
            if (SiegeFillOn && c.Big == 0)
            {
                if (!Begin(_saF[s], _slF[s], "SgFill")) return false;
                Dispatch(_slF[s], _psoScalar, _vaCheck, Va(_sFillBuf) + (ulong)s * 65536UL, 2, SiegeFill, (uint)_sFrame, 1023u, 0);
                if (!UeSubmit(_qAsync, _slF[s], _fenceAsync, ref _fvAsync, "SgFill")) return false;
                _slotAsyncFv[s] = _sFillFv = _fvAsync;
            }
            _slotDirectFv[s] = _fvDirect; _sTimed[s] = true; _sSlotFlash[s] = big > 0; _sFrame++;
            SiegeDraws = _sRec.Draws; SiegeCpuMs = (Stopwatch.GetTimestamp() - cpu0) * 1000.0 / Stopwatch.Frequency;
            PresentCount++; HeavyFrames++;
            return Ok(Vtbl<SwapPresentDel>(_swapChain, 8)(_swapChain, 0, DXGI_PRESENT_ALLOW_TEARING), "Present");
        }

        // GPU time from timestamps on the direct queue (first draw to last), so slow CPU recording does not distort it.
        public double SiegeCalibrate(double targetMs, SiegeCfg c, Func<float> time)
        {
            double ms = 0;
            for (int pass = 0; pass < 8 && _fail == 0; pass++)
            {
                double sum = 0; int n = 0;
                for (int i = 0; i < 50; i++) { SiegePump(); if (SiegeQuit || !SiegeFrame(c, time())) return ms; if (i >= 10) { sum += SiegeGpuMs; n++; } }
                ms = sum / n;
                if (pass == 7 || Math.Abs(ms - targetMs) < targetMs * 0.07) break; // never rescale after the last measurement
                double k = Math.Max(0.05, Math.Min(6.0, SiegeK * Math.Max(0.4, Math.Min(2.5, targetMs / Math.Max(0.1, ms)))));
                if (Math.Abs(k - SiegeK) < 0.01) break;
                SiegeK = k;
            }
            return ms;
        }

        public void SiegePump()
        {
            MSG m; while (PeekMessageW(out m, _hwnd, 0, 0, 1)) { if (m.message == 0x100 && m.wParam.ToUInt64() == 0x1B) SiegeQuit = true; TranslateMessage(ref m); DispatchMessageW(ref m); }
        }

        // ---- shaders --------------------------------------------------------------------------------
        internal const string SiegeRootText = "\"RootFlags(ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT), CBV(b0), CBV(b1), RootConstants(num32BitConstants=4, b2), DescriptorTable(SRV(t0, numDescriptors=8, space=1, offset=0)), DescriptorTable(SRV(t0, numDescriptors=12, space=2, offset=0)), DescriptorTable(UAV(u0, numDescriptors=2, space=1, offset=0)), SRV(t0), UAV(u0), StaticSampler(s0, filter=FILTER_ANISOTROPIC, maxAnisotropy=8, comparisonFunc=COMPARISON_NEVER, borderColor=STATIC_BORDER_COLOR_TRANSPARENT_BLACK), StaticSampler(s1, filter=FILTER_MIN_MAG_MIP_LINEAR, addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP, addressW=TEXTURE_ADDRESS_CLAMP, maxAnisotropy=1, comparisonFunc=COMPARISON_NEVER, borderColor=STATIC_BORDER_COLOR_TRANSPARENT_BLACK)\"";

        private const string SiegeCheckHlsl = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
StructuredBuffer<uint> src : register(t0);
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = id.x * 747796405u ^ seed;
    [loop] for (uint i = 0; i < min(iters, 256u); i++) { h ^= src[(id.x * 7u + i * 13u) & mask]; h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u; h = (h >> 22u) ^ h; }
    outBuf[id.x] = h;
}";

        internal const string SiegeHlsl = @"
#ifndef SGRS
#define SGRS
#endif
#ifndef VAR
#define VAR 0
#define VSV 0
#define ALPHA 0
#define FEAT 0
#endif
cbuffer Frame : register(b0) { float4 vp[4]; float4 pvp[4]; float4 lvp[4]; float4 jit; float4 misc; uint4 ui; float4 res; };
// jit: jitter xy, camera xz | misc: time, previous time, flash, camera y | ui: frame, lights, parity, burst seed | res: half w h, full w h
cbuffer Obj : register(b1) { float4 w[3]; float4 pw[3]; float4 col; float4 prm; };
cbuffer Pass : register(b2) { uint4 pc; };   // pass, index, big, -
Texture2D<float4> mat[8] : register(t0, space1);
Texture2DMS<float4> tAlb : register(t0, space2);
Texture2DMS<float4> tNrm : register(t1, space2);
Texture2DMS<float4> tVel : register(t2, space2);
Texture2DMS<float> tDepth : register(t3, space2);
Texture2DMS<float4> tLit : register(t4, space2);
Texture2D<float> tAo : register(t5, space2);
Texture2D<float> tShadow : register(t6, space2);
Texture2D<float4> tRes : register(t7, space2);
Texture2D<float4> tPrev : register(t8, space2);
Texture2D<float4> tCur : register(t9, space2);
Texture2D<float4> tBloom0 : register(t10, space2);
Texture2D<float4> tBloom1 : register(t11, space2);
RWTexture2D<float> uAo : register(u0, space1);
RWTexture2D<float4> uHist : register(u1, space1);
StructuredBuffer<float4> sb : register(t0);
RWStructuredBuffer<float4> ub : register(u0);
SamplerState aniso : register(s0);
SamplerState lin : register(s1);
uint Hash(uint x) { x = x * 747796405u + 2891336453u; x = ((x >> ((x >> 28u) + 4u)) ^ x) * 277803737u; return (x >> 22u) ^ x; }
float U(uint h, uint s) { return ((h >> s) & 255u) / 255.0f; }
float ViewZ(float z) { return -0.10005003f / min(z - 1.0005003f, -0.0004f); }

struct VIn { float3 p : POSITION; float3 n : NORMAL; float2 uv : TEXCOORD0; };
struct V2P { float4 pos : SV_Position; float4 cur : TEXCOORD0; float4 prv : TEXCOORD1; float3 n : TEXCOORD2; float2 uv : TEXCOORD3; };
float3 Deform(VIn v, float t)
{
    float3 p = v.p;
#if VSV == 1
    p.xz += float2(sin(t * 2.0f + p.y * 3.0f + prm.x), cos(t * 1.7f + p.y * 2.0f)) * 0.08f;
#elif VSV == 2
    [unroll] for (int b = 0; b < 4; b++) { float s, c; sincos(t * (0.6f + b * 0.3f) + prm.x + b, s, c); float k = saturate(1.0f - abs(p.y - (b * 0.5f - 0.75f)) * 2.0f) * 0.15f; p.xy = lerp(p.xy, float2(p.x * c - p.y * s, p.x * s + p.y * c), k); }
#elif VSV == 3
    p += v.n * sin(t * 3.0f + prm.x) * 0.05f;
#endif
    return p;
}
SGRS V2P VSMain(VIn v)
{
    float4 p = float4(Deform(v, misc.x), 1), q = float4(Deform(v, misc.y), 1);
    float4 a = float4(dot(w[0], p), dot(w[1], p), dot(w[2], p), 1), b = float4(dot(pw[0], q), dot(pw[1], q), dot(pw[2], q), 1);
    V2P o; o.cur = float4(dot(vp[0], a), dot(vp[1], a), dot(vp[2], a), dot(vp[3], a)); o.prv = float4(dot(pvp[0], b), dot(pvp[1], b), dot(pvp[2], b), dot(pvp[3], b));
    o.pos = o.cur; o.pos.xy += jit.xy * o.pos.w;
    if (pc.x == 1u) o.pos = float4(dot(lvp[0], a), dot(lvp[1], a), dot(lvp[2], a), 1);
    o.n = float3(dot(w[0].xyz, v.n), dot(w[1].xyz, v.n), dot(w[2].xyz, v.n)); o.uv = v.uv; return o;
}
SGRS void PSAlpha(V2P i) { if (mat[0].Sample(aniso, i.uv * 2.0f).g < 0.3f) discard; }
struct GOut { float4 a : SV_Target0; float4 n : SV_Target1; float2 v : SV_Target2; };
SGRS GOut PSGeo(V2P i)
{
#if ALPHA
    if (mat[0].Sample(aniso, i.uv * 2.0f).g < 0.3f) discard;
#endif
    float2 uv = i.uv * (1.0f + VAR * 0.13f);
#if FEAT == 4
    [loop] for (int k = 0; k < 8; k++) uv += (mat[3].SampleLevel(lin, uv, 2).rg - 0.5f) * 0.004f;
#endif
    float4 a = mat[VAR & 7].Sample(aniso, uv), b = mat[(VAR + 3) & 7].Sample(aniso, uv * 1.7f); float3 n = normalize(i.n + 0.0001f), al = a.rgb * col.rgb;
#if FEAT >= 1
    n = normalize(n + (b.xyz - 0.5f) * 0.8f);
#endif
#if FEAT == 2
    al *= 0.5f + mat[(VAR + 5) & 7].Sample(aniso, uv * 6.0f).rgb;
#elif FEAT == 3
    float3 t = abs(n); t /= t.x + t.y + t.z; al = al * 0.5f + mat[5].Sample(aniso, i.cur.yw * 0.1f).rgb * t.x + mat[5].Sample(aniso, i.cur.xw * 0.1f).rgb * t.y + mat[6].Sample(aniso, i.cur.xy * 0.1f).rgb * t.z;
#elif FEAT == 5
    [loop] for (int e = 1; e <= 6; e++) al += abs(sin(uv.x * e * 4.0f + misc.x) * cos(uv.y * e * 3.0f)) * 0.06f;
#endif
#ifdef ASSET
    uint4 r = asuint(sb[((uint)i.pos.x + (uint)i.pos.y * 512u) & 262143u]); al = lerp(al, float3(r.xyz & 255u) / 255.0f, 0.25f) + abs(sin(uv.y * UNIQ * 20.0f)) * 0.1f;
#endif
    GOut o; o.a = float4(saturate(al), b.a); o.n = float4(n * 0.5f + 0.5f, 1);
    float2 c = i.cur.xy / max(i.cur.w, 0.05f), p = i.prv.xy / max(i.prv.w, 0.05f); o.v = clamp((c - p) * float2(0.5f, -0.5f), -0.25f, 0.25f); return o;
}

SGRS float4 VSFull(uint v : SV_VertexID) : SV_Position { return float4(v == 1u ? 3.0f : -1.0f, v == 2u ? 3.0f : -1.0f, 0, 1); }
SGRS float4 PSLight(float4 p : SV_Position, uint s : SV_SampleIndex) : SV_Target
{
    int2 q = int2(p.xy); float z = tDepth.Load(q, s), vz = ViewZ(z); float4 g = tAlb.Load(q, s); float3 n = normalize(tNrm.Load(q, s).xyz * 2.0f - 1.0f + 0.0001f);
    float2 ndc = p.xy / res.xy * float2(2, -2) + float2(-1, 1); float3 v = float3(ndc.x * vz, ndc.y * vz * 0.5625f, vz), e = -normalize(v);
    float4 wp = float4(vp[0].xyz * v.x + float3(0, 1, 0) * v.y + vp[3].xyz * v.z + float3(jit.z, misc.w, jit.w), 1);
    float3 sp = float3(dot(lvp[0], wp), dot(lvp[1], wp), dot(lvp[2], wp)); float2 su = sp.xy * float2(0.5f, -0.5f) + 0.5f; float sh = 0;
    [unroll] for (int k = 0; k < 4; k++) sh += tShadow.SampleLevel(lin, su + float2(k & 1, k >> 1) / 2048.0f, 0) + 0.003f > sp.z ? 0.25f : 0.0f;
    float ao = tAo.SampleLevel(lin, p.xy / res.xy, 0); float3 c = g.rgb * (0.15f + 0.6f * sh * saturate(n.y * 0.5f + 0.5f)) * ao;
    [loop] for (uint i = 0; i < min(ui.y, 160u); i++)
    {
        float4 L = sb[(i * 2u) & 255u], C = sb[(i * 2u + 1u) & 255u]; float3 d = L.xyz - v; float d2 = dot(d, d) + 0.05f, at = saturate(1.0f - d2 * L.w); d *= rsqrt(d2);
        c += (g.rgb * saturate(dot(n, d)) + g.a * pow(saturate(dot(n, normalize(d + e))), C.w)) * C.rgb * (at * at);
    }
    return float4(min(c, 200.0f), 1);
}

struct Boom { float4 pos : SV_Position; float2 uv : TEXCOORD0; nointerpolation uint h : TEXCOORD1; };
SGRS Boom VSBoom(uint vid : SV_VertexID)
{
    uint c = vid % 6u, h = Hash(pc.y * 16u + vid / 6u + ui.w * 977u); float2 k = (c == 0u) ? float2(-1, -1) : (c == 1u || c == 3u) ? float2(1, -1) : (c == 2u || c == 5u) ? float2(-1, 1) : float2(1, 1);
    float big = pc.z, sz = lerp(0.04f + U(h, 0) * 0.16f, 0.7f + U(h, 0) * 0.8f, big), s, r; sincos(U(h, 8) * 6.28f + misc.x, s, r);
    Boom o; o.pos = float4((float2(U(h, 16), U(h, 24)) - 0.5f) * lerp(1.8f, 0.6f, big) + float2(k.x * r - k.y * s, k.x * s + k.y * r) * sz * float2(0.5625f, 1), 0.93f + U(h, 4) * 0.06f, 1); o.uv = k; o.h = h; return o;
}
SGRS float4 PSBoom(Boom i) : SV_Target
{
    float r = dot(i.uv, i.uv); if (r > 1.0f) discard;
    float4 t = mat[1].Sample(aniso, i.uv * 0.5f + misc.x * 0.05f), u = mat[2].Sample(aniso, i.uv * 0.9f + t.xy * 0.1f); float n = 0;
    [loop] for (int k = 1; k <= 5; k++) { float s, c; sincos(i.uv.x * k * 4.0f + t.x * 3.0f + misc.x * 6.0f, s, c); n += abs(s * c + u.y * 0.3f) / k; }
    float soft = saturate((ViewZ(tDepth.Load(int2(i.pos.xy), 0)) - ViewZ(i.pos.z)) * 2.0f); return float4(float3(6.0f, 5.0f, 3.5f) * (0.3f + n), saturate(1.0f - r) * soft * 0.15f);
}

// Each 1920x1080 pixel holds two samples on a diagonal, which fill half of its 2x2 block of 4K pixels. The rest comes from neighbours and history.
float4 Lit(int2 h, int s) { return tLit.Load(clamp(h, int2(0, 0), int2(1919, 1079)), s); }
SGRS float4 PSResolve(float4 p : SV_Position) : SV_Target
{
    int2 f = int2(p.xy), h = f >> 1, o = f & 1; o.x ^= (int)ui.z;
    if (o.x == o.y) return Lit(h, 1 - o.x);
    float4 a = Lit(h, 0), b = Lit(h, 1), c = Lit(h + int2(o.x == 1 ? 1 : -1, 0), o.y), d = Lit(h + int2(0, o.y == 1 ? 1 : -1), 1 - o.y);
    float4 lo = min(min(a, b), min(c, d)), hi = max(max(a, b), max(c, d)); float2 v = tVel.Load(h, 0).xy, uv = p.xy / res.zw - v;
    float4 m = (a + b + c + d) * 0.25f; if (any(uv != saturate(uv))) return m;
    return lerp(m, clamp(tPrev.SampleLevel(lin, uv, 0), lo, hi), 0.6f);
}
float4 Taa(int2 p)
{
    float4 c = tRes[p], lo = c, hi = c, m = 0;
    [unroll] for (int y = -1; y <= 1; y++) [unroll] for (int x = -1; x <= 1; x++) { float4 t = tRes[clamp(p + int2(x, y), int2(0, 0), int2(3839, 2159))]; lo = min(lo, t); hi = max(hi, t); m += t / 9.0f; }
    int2 h = p >> 1, best = h; float bz = 2.0f;
    [unroll] for (int k = 0; k < 5; k++) { int2 q = clamp(h + int2(k == 1 ? -1 : k == 2 ? 1 : 0, k == 3 ? -1 : k == 4 ? 1 : 0), int2(0, 0), int2(1919, 1079)); float z = tDepth.Load(q, 0); if (z < bz) { bz = z; best = q; } }
    float2 px = 1.0f / res.zw, v = tVel.Load(best, 0).xy, uv = (p + 0.5f) * px - v; if (any(uv != saturate(uv))) return c;
    // sharpened history: centre plus four neighbours
    float4 s = tPrev.SampleLevel(lin, uv, 0) * 1.6f - (tPrev.SampleLevel(lin, uv + float2(px.x, 0), 0) + tPrev.SampleLevel(lin, uv - float2(px.x, 0), 0) + tPrev.SampleLevel(lin, uv + float2(0, px.y), 0) + tPrev.SampleLevel(lin, uv - float2(0, px.y), 0)) * 0.15f;
    s = clamp(s, lerp(lo, m, 0.1f), lerp(hi, m, 0.1f)); return max(lerp(s, c, saturate(0.08f + length(v * res.zw) * 0.01f)), 0.0f);
}
SGRS float4 PSTaa(float4 p : SV_Position) : SV_Target { return Taa(int2(p.xy)); }
SGRS [numthreads(8, 8, 1)] void CSTaa(uint3 id : SV_DispatchThreadID) { if (id.x < 3840u && id.y < 2160u) uHist[id.xy] = Taa(int2(id.xy)); }

SGRS [numthreads(64, 1, 1)] void CSLights(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 128u) return;
    uint h = Hash(id.x + 17u), g = Hash(h); float t = misc.x * (0.3f + U(h, 0)); float r = 4.0f + U(g, 0) * 14.0f;
    ub[id.x * 2u] = float4((U(h, 8) - 0.5f) * 40.0f + sin(t) * 3.0f, (U(h, 16) - 0.5f) * 16.0f + cos(t) * 2.0f, 4.0f + U(h, 24) * 45.0f, 1.0f / (r * r));
    ub[id.x * 2u + 1u] = float4(float3(U(g, 8), U(g, 16), U(g, 24)) * 1.5f + 0.2f, 8.0f + U(g, 4) * 56.0f);
}
SGRS [numthreads(8, 8, 1)] void CSAo(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 960u || id.y >= 540u) return;
    int2 p = int2(id.xy) * 2; float z = ViewZ(tDepth.Load(p, 0)), o = 0; uint h = Hash(id.x + id.y * 960u + ui.x * 7919u); float a = U(h, 0) * 6.28f, rad = clamp(200.0f / z, 3.0f, 48.0f);
    [loop] for (int k = 0; k < 16; k++) { float s, c; sincos(a + k * 2.4f, s, c); float d = z - ViewZ(tDepth.Load(clamp(p + int2(float2(c, s) * rad * (k + 1) / 16.0f), int2(0, 0), int2(1919, 1079)), k & 1)); o += (d > 0.03f && d < 1.5f) ? 1.0f : 0.0f; }
    uAo[id.xy] = 1.0f - o / 20.0f;
}

SGRS float4 PSBloomDown(float4 p : SV_Position) : SV_Target
{
    float2 uv = p.xy * 4.0f / res.zw, px = 1.0f / res.zw; float4 c = 0;
    [unroll] for (int k = 0; k < 4; k++) c += tRes.SampleLevel(lin, uv + (float2(k & 1, k >> 1) * 2.0f - 1.0f) * px, 0) * 0.25f;
    return max(c - 0.8f, 0.0f);
}
SGRS float4 PSBloomBlur(float4 p : SV_Position) : SV_Target
{
    float2 px = 4.0f / res.zw; float4 c = 0;
    [unroll] for (int y = -2; y <= 2; y++) [unroll] for (int x = -2; x <= 2; x++) c += tBloom0.SampleLevel(lin, (p.xy + float2(x, y) * 1.5f) * px, 0) / 25.0f;
    return c;
}
SGRS float4 PSTone(float4 p : SV_Position) : SV_Target { float3 c = tCur[int2(p.xy)].rgb + tBloom1.SampleLevel(lin, p.xy / res.zw, 0).rgb * 0.3f + misc.z * 4.0f; return float4(sqrt(c / (1.0f + c)), 1); }

struct Ui { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
SGRS Ui VSUi(uint vid : SV_VertexID)
{
    float2 k = (vid == 0u) ? float2(0, 0) : (vid == 1u || vid == 3u) ? float2(1, 0) : (vid == 2u || vid == 5u) ? float2(0, 1) : float2(1, 1); uint i = pc.y;
    float2 o = float2((i % 20u) * 0.095f - 0.95f, (i / 20u & 1u) != 0u ? -0.95f + (i / 40u) * 0.05f : 0.9f - (i / 40u) * 0.05f);
    Ui r; r.pos = float4(o + k * float2(0.08f, 0.035f), 0, 1); r.uv = k; return r;
}
SGRS float4 PSUi(Ui i) : SV_Target { float4 t = mat[4].Sample(aniso, i.uv * 0.25f + pc.y * 0.13f); return float4(t.rgb * 0.5f + 0.4f, 0.35f + 0.4f * t.a); }
";
    }

    // =========================================================================
    // Entry point used by siege.ps1
    // =========================================================================
    public static class SiegeProgram
    {
        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);

        private sealed class Stat { public string Phase; public long Frames, Draws; public double Sec, Gpu, GpuMax, Cpu; }
        private static readonly object Lock = new object();
        private static readonly List<AdlTelemetry.Sample> Samples = new List<AdlTelemetry.Sample>();
        private static readonly List<Stat> Stats = new List<Stat>();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static volatile string Phase = "Setup"; private static volatile bool StopTelemetry;
        private static double _beat, _next, _lastFrame, _lastFlush, _parentAt; private static long _n;
        private static Dx12OmegaEngine _eng; private static StreamWriter _frames; private static Process _parent; private static Stat _stat; private static bool _parentGone;
        private static double Now { get { return Clock.Elapsed.TotalSeconds; } }
        private const double TargetMs = 3.5; private static double Limit = 240.0; private static bool Clocked; private static double ClkSum; private static int Hits, HitsHigh;

        public static int Run(double seconds, int parentPid, string dir, bool debugLayer, bool clocked = false)
        {
            Clocked = clocked; if (clocked) Limit = 120.0;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture; CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            seconds = Math.Max(5, Math.Min(180, seconds)); // user limit: no test longer than 3 minutes
            if (parentPid != 0) { try { _parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { Console.WriteLine("SIEGE: parent process is not running"); return 0; } }
            string stem = Path.Combine(dir, string.Format("siege_" + (clocked ? "clock_" : "") + "{0:yyyyMMdd_HHmmss}", DateTime.Now));
            try { _eng = new Dx12OmegaEngine(new Dx12OmegaEngine.SiegeOptions { DebugLayer = debugLayer, Foreground = parentPid == 0 }); }
            catch (Exception ex) { Console.WriteLine("SIEGE SETUP FAILED: " + ex.Message); foreach (string r in new[] { "0x887A0005", "0x887A0006", "0x887A0007", "0x887A0020" }) if (ex.Message.Contains(r)) return 2; return 1; }

            timeBeginPeriod(1); // timer resolution for this process only, needed for the 240 fps limiter
            using (var adl = new AdlTelemetry()) using (_eng)
            using (_frames = new StreamWriter(stem + "_frames.csv", false, Encoding.UTF8)) using (var tele = new StreamWriter(stem + "_telemetry.csv", false, Encoding.UTF8))
            {
                _frames.WriteLine("TimeSec,Phase,FrameMs,GpuMs,CpuRecordMs,Draws,BigParticles");
                tele.WriteLine("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,VoltageMv,BoardPowerW,HotspotTempC");
                Console.WriteLine("SIEGE: " + _eng.AdapterDescription + " | " + seconds + " s | sensors " + (adl.Available ? "on" : "unavailable") + " | debug layer " + (debugLayer ? "on" : "off") + " | Esc in the window stops it");
                var tt = new Thread(() => Telemetry(adl, tele, stem)) { IsBackground = true }; tt.Start();
                string error = null; uint[] errs = new uint[4];
                try { if (clocked) _eng.SiegeEnableFill(); RunPhases(seconds, ref errs); }
                catch (Exception ex) { error = "TEST ERROR: " + ex.Message; Console.WriteLine("SIEGE " + ex); }
                Beat(0);
                int code = Finish(stem, tt, errs, error);
                timeEndPeriod(1);
                return code;
            }
        }

        private static void Beat(double t) { Interlocked.Exchange(ref _beat, t); }

        private static void Telemetry(AdlTelemetry adl, StreamWriter tele, string stem)
        {
            while (!StopTelemetry)
            {
                AdlTelemetry.Sample s;
                if (adl.TryRead(Now, Phase, out s))
                {
                    lock (Lock) Samples.Add(s);
                    tele.WriteLine(string.Format("{0:F3},{1},{2},{3},{4},{5},{6},{7}", s.TimeSec, s.Phase, s.GfxClkMHz, s.MemClkMHz, s.GfxActivityPct, s.VoltageMv, s.BoardPowerW, s.HotspotTempC)); tele.Flush();
                }
                // Safety net: if a driver call never returns, the fence timeout cannot fire. Report the stall and end this process.
                double b = Interlocked.CompareExchange(ref _beat, 0, 0);
                if (b > 0 && Now - b > 30)
                {
                    int removed = 0; string where = Phase; try { removed = _eng.CheckDeviceRemoved(); } catch { }
                    string v = removed != 0 ? "DEVICE REMOVED: 0x" + removed.ToString("X8") : "STALL: a driver call did not return for 30 s";
                    try { File.WriteAllText(stem + "_report.txt", "Verdict      : " + v + Environment.NewLine + "Phase        : " + where + Environment.NewLine, Encoding.UTF8); Console.WriteLine("SIEGE RESULT: " + v + " in " + where); } catch { }
                    TerminateProcess(GetCurrentProcess(), removed != 0 ? 2u : 4u);
                }
                Thread.Sleep(20);
            }
        }

        private static bool Alive()
        {
            if (_parent != null && Now >= _parentAt) { _parentAt = Now + 0.25; _parentGone = _parent.HasExited; }
            return _eng.Fail == 0 && !_parentGone && !_eng.SiegeQuit;
        }

        private static bool Frame(Dx12OmegaEngine.SiegeCfg c, bool capped)
        {
            if (!Alive()) return false;
            _eng.SiegePump();
            if (capped)
            {
                // A late frame does not cause a catch-up burst.
                _next = Math.Max(_next + 1 / Limit, Now - 1 / Limit);
                for (double left = _next - Now; left > 0; left = _next - Now) { if (left > 0.0025) Thread.Sleep(1); else Thread.SpinWait(40); }
            }
            else _next = Now;
            c.Verify = _n++ % 16 == 0;
            double k = c.K; if (Clocked && c.Big == 0) c.K = Math.Min(c.K, 0.15);
            bool done = _eng.SiegeFrame(c, (float)Now); c.K = k; if (!done) return false;
            double t = Now, ms = (t - _lastFrame) * 1000; _lastFrame = t; Beat(t);
            _stat.Frames++; _stat.Draws += _eng.SiegeDraws; _stat.Gpu += _eng.SiegeGpuMs; _stat.GpuMax = Math.Max(_stat.GpuMax, _eng.SiegeGpuMs); _stat.Cpu += _eng.SiegeCpuMs;
            _frames.WriteLine(string.Format("{0:F4},{1},{2:F2},{3:F2},{4:F2},{5},{6}", t, Phase, ms, _eng.SiegeGpuMs, _eng.SiegeCpuMs, _eng.SiegeDraws, c.Big));
            if (t - _lastFlush > 0.5) { _frames.Flush(); _lastFlush = t; }
            return true;
        }

        private static void Begin(string phase) { Phase = phase; _stat = new Stat { Phase = phase }; Stats.Add(_stat); Beat(Now); }

        private static void RunPhases(double seconds, ref uint[] errs)
        {
            double end = Now + seconds; Begin("Calibrate");
            double cal = _eng.SiegeCalibrate(TargetMs, new Dx12OmegaEngine.SiegeCfg(), () => { Beat(Now); return (float)Now; });
            Console.WriteLine(string.Format("SIEGE calibrated: {0:F2} ms GPU per 4K frame (target {1:F1}), scale {2:F2}, {3} draws, {4:F2} ms CPU recording", cal, TargetMs, _eng.SiegeK, _eng.SiegeDraws, _eng.SiegeCpuMs));
            // A cycle takes at most 25 s, so 60 s covers every phase with both kinds of temporal anti-aliasing.
            double cycle = Math.Max(4, Math.Min(25, end - Now - 0.5)); double[] share = { 0.12, 0.26, 0.26, 0.18, 0.18 };
            string[] names = { "Menu", "MatchLoad", "Round", "Flash", "AltTab" }; var rng = new Random(9070); int layers = 24;
            for (int k = 0; Alive() && end - Now > 0.3; k++)
            {
                int p = k % 5; bool cs = (k & 1) == 1, odd = (k / 5) % 2 == 1; // five phases per cycle, so each phase swaps its TAA path every cycle
                Begin(names[p] + (cs ? "-CS" : "-PS")); double start = Now, stop = Math.Min(end, start + cycle * share[p]);
                var c = new Dx12OmegaEngine.SiegeCfg { TaaCs = cs };
                if (p == 0) { c.Objects = 400; c.Shadow = 150; c.Ui = 160; c.K = 0.15; while (Now < stop && Frame(c, odd || Clocked)) { } }
                else if (p == 1)
                {
                    c.Loading = true; c.Ui = 60;
                    // Scene cost jumps about while the map streams in.
                    while (Now < stop && Alive()) { c.Objects = rng.Next(500, 1280); c.Shadow = rng.Next(100, 340); c.K = 0.3 + rng.NextDouble(); double seg = Math.Min(stop, Now + rng.Next(60, 400) / 1000.0); while (Now < seg && Frame(c, Clocked)) { } }
                }
                else if (p == 2) { while (Now < stop && Frame(c, true)) { } }
                else if (p == 3)
                {
                    while (Now < stop && Alive())
                    {
                        c.Big = c.Small = 0; c.Flash = 0; double calm = Math.Min(stop, Now + rng.Next(200, 800) / 1000.0); while (Now < calm && Frame(c, true)) { }
                        double t0 = Now, len = rng.Next(60, 350) / 1000.0; c.Small = 160;
                        lock (Lock) if (Samples.Count > 0) { int mhz = Samples[Samples.Count - 1].GfxClkMHz; Hits++; ClkSum += mhz; if (mhz >= 3300) HitsHigh++; }
                        while (Now < Math.Min(stop, t0 + len))
                        {
                            c.Big = layers; c.Flash = (float)Math.Max(0, 1 - (Now - t0) / len); if (!Frame(c, false)) break;
                            // Keep a flash frame near 6-12 ms: a hard step, but never a long-running job.
                            if (_eng.SiegeFlashMs > 12) layers = Math.Max(4, layers - 2); else if (_eng.SiegeFlashMs > 0 && _eng.SiegeFlashMs < 6) layers = Math.Min(64, layers + 1);
                        }
                    }
                }
                else
                {
                    c.Objects = 1200; c.K = 1.4;
                    while (Now < stop && Alive())
                    {
                        if (!_eng.Drain()) break;
                        double wake = Now + rng.Next(100, 500) / 1000.0; while (Now < wake) { _eng.SiegePump(); Thread.Sleep(5); }
                        double busy = Now + rng.Next(250, 900) / 1000.0; while (Now < busy && Frame(c, false)) { }
                    }
                }
                _stat.Sec = Now - start;
                if (_eng.Fail != 0) break;
                uint[] r = _eng.SiegeVerify(); if (_eng.Fail != 0) break;
                bool isNew = r[0] != errs[0] || r[1] != errs[1] || r[2] != errs[2]; errs = r; double n = Math.Max(1, _stat.Frames);
                Console.WriteLine(string.Format("SIEGE [{0,4:F0}s] {1,-12} {2,6:F0} fps | GPU {3:F1} ms (max {4:F1}) | CPU {5:F1} ms | {6:F0} draws | mismatches {7}{8}", Now, Phase, _stat.Frames / Math.Max(0.001, _stat.Sec), _stat.Gpu / n, _stat.GpuMax, _stat.Cpu / n, _stat.Draws / n, r[0] + r[1] + r[2], isNew ? "   <-- NEW CORRUPTION" : ""));
            }
        }

        private static int Finish(string stem, Thread tele, uint[] errs, string error)
        {
            double at = Now; bool failed = _eng.Fail != 0;
            bool joined = _eng.SiegeStop(); failed |= _eng.Fail != 0; // stopping also drains the queues, which can reveal a hang
            StopTelemetry = true; tele.Join(2000);
            int dbg; string dbgText = _eng.DebugMessages(out dbg); int removed = _eng.CheckDeviceRemoved(), code; string verdict;
            if (removed != 0 && removed != unchecked((int)0x887A0001)) { verdict = "DEVICE REMOVED: 0x" + removed.ToString("X8"); code = 2; }
            else if (failed && _eng.Fail == Dx12OmegaEngine.STALL_NOT_REMOVED) { verdict = "STALL: GPU work did not finish in time, but the device was not removed"; code = 4; }
            else if (failed) { verdict = "API ERROR (likely a test bug, not a GPU hang): 0x" + _eng.Fail.ToString("X8") + " from " + _eng.FailWhere; code = 1; }
            else if (error != null) { verdict = error; code = 1; }
            else if (errs[0] + errs[1] + errs[2] != 0) { verdict = "CORRUPTION: GPU results changed under load"; code = 3; }
            else if (dbg > 0) { verdict = "INVALID TEST: the debug layer reported errors"; code = 5; }
            else if (_eng.SiegeLoadError != "") { verdict = "LOADER ERROR: " + _eng.SiegeLoadError; code = 1; }
            else if (!joined) { verdict = "LOADER ERROR: the loader thread did not stop in 15 s"; code = 1; }
            else { verdict = "No failure seen in this run"; code = 0; }

            var sb = new StringBuilder();
            sb.AppendLine("Verdict      : " + verdict);
            sb.AppendLine(string.Format("Finished     : {0:yyyy-MM-dd HH:mm:ss}, {1:F1} s after start, phase {2}{3}", DateTime.Now, at, Phase, _parentGone ? ", parent process ended" : _eng.SiegeQuit ? ", stopped with Esc" : ""));
            sb.AppendLine(string.Format("Mismatches   : hash {0}, FP16 {1}, LDS {2} ({3} verified frames)", errs[0], errs[1], errs[2], _eng.ChecksRun));
            sb.AppendLine("HwSchMode    : " + (Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", null) ?? "not set") + " (2 = HAGS on, 1 = off; applies after a reboot)");
            sb.AppendLine(string.Format("Work         : {0} frames, {1} GPU submissions, {2} cross-queue waits, streamed assets made {3} / freed {4}, scale {5:F2}", _eng.PresentCount, _eng.UeSubmissions, _eng.UeQueueWaits, _eng.SiegeAssetsMade, _eng.SiegeAssetsFreed, _eng.SiegeK));
            sb.AppendLine(); sb.AppendLine("Phase         avg fps  GPU ms avg/max  draws   avg/max MHz   avg/max W  hot C");
            var seen = new HashSet<string>();
            foreach (var first in Stats)
            {
                if (!seen.Add(first.Phase)) continue;
                double fr = 0, sec = 0, gpu = 0, gmax = 0, draws = 0, clk = 0, w = 0; int n = 0, cm = 0, wm = 0, hot = 0;
                foreach (var s in Stats) if (s.Phase == first.Phase) { fr += s.Frames; sec += s.Sec; gpu += s.Gpu; gmax = Math.Max(gmax, s.GpuMax); draws += s.Draws; }
                lock (Lock) foreach (var s in Samples) if (s.Phase == first.Phase) { n++; clk += s.GfxClkMHz; w += s.BoardPowerW; cm = Math.Max(cm, s.GfxClkMHz); wm = Math.Max(wm, s.BoardPowerW); hot = Math.Max(hot, s.HotspotTempC); }
                double d = Math.Max(1, fr), m = Math.Max(1, n);
                sb.AppendLine(string.Format("{0,-13} {1,7} {2,8:F2}/{3,-6:F2} {4,6:F0} {5,7:F0}/{6,-5} {7,6:F0}/{8,-4} {9,5}", first.Phase, sec > 0 ? (fr / sec).ToString("F0") : "-", gpu / d, gmax, draws / d, clk / m, cm, w / m, wm, hot));
            }
            sb.AppendLine(); sb.AppendLine("Last sensor readings:");
            lock (Lock) for (int i = Math.Max(0, Samples.Count - 40); i < Samples.Count; i++) { var s = Samples[i]; sb.AppendLine(string.Format("  {0,8:F2}s {1,-13} {2,5} MHz {3,5} mV {4,4} W {5,3}% {6,3}C", s.TimeSec, s.Phase, s.GfxClkMHz, s.VoltageMv, s.BoardPowerW, s.GfxActivityPct, s.HotspotTempC)); }
            sb.AppendLine(); sb.AppendLine(code == 2 || code == 4 || failed ? _eng.Describe() : dbgText);
            File.WriteAllText(stem + "_report.txt", sb.ToString(), Encoding.UTF8); _frames.Flush();
            if (Hits > 0) Console.WriteLine(string.Format("SIEGE flashes: {0}, clock just before impact avg {1:F0} MHz, {2} at 3300+", Hits, ClkSum / Hits, HitsHigh));
            Console.WriteLine("SIEGE RESULT: " + verdict); Console.WriteLine("SIEGE report: " + stem + "_report.txt");
            return code;
        }

        // CPU-only self-check: compiles every shader and serialises the root signature. Creates no device and does no GPU work.
        // With validateRoot, each shader is also checked against the text form of the root signature.
        public static string[] CompileCheck(bool validateRoot)
        {
            var o = new List<string>(); string rs = validateRoot ? "#define SGRS [RootSignature(" + Dx12OmegaEngine.SiegeRootText + ")]\n" : "";
            Action<string, string, string, string> one = (label, defs, entry, target) =>
            {
                try { o.Add("OK   " + label + " " + target + " " + DxcHelper.Compile65(rs + defs + Dx12OmegaEngine.SiegeHlsl, entry, target).Length + " bytes"); }
                catch (Exception ex) { o.Add("FAIL " + label + " " + target + ": " + ex.Message); }
            };
            for (int i = 0; i < 4; i++) one("VSMain/" + i, Dx12OmegaEngine.SgGeoDefs(i), "VSMain", "vs_6_5");
            for (int v = 0; v < 48; v++) one("PSGeo/" + v, Dx12OmegaEngine.SgGeoDefs(v), "PSGeo", "ps_6_5");
            for (int v = 0; v < 6; v++) one("PSGeo/asset" + v, Dx12OmegaEngine.SgAssetDefs(v), "PSGeo", "ps_6_5");
            foreach (string e in new[] { "VSFull", "VSBoom", "VSUi" }) one(e, "", e, "vs_6_5");
            foreach (string e in new[] { "PSAlpha", "PSLight", "PSBoom", "PSResolve", "PSTaa", "PSBloomDown", "PSBloomBlur", "PSTone", "PSUi" }) one(e, "", e, "ps_6_5");
            foreach (string e in new[] { "CSLights", "CSAo", "CSTaa" }) one(e, "", e, "cs_6_5");
            return o.ToArray();
        }
        public static byte[] RootBytes() { return Dx12OmegaEngine.SiegeRootBytes(); }
    }
}
