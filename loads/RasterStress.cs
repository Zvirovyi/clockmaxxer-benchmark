using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuTdrSideLoads
{
    // DXC SM 6.5 compiler wrapper (loads Steam's dxcompiler.dll + dxil.dll)
    internal static class RasterDxc
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetDllDirectoryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]    private static extern IntPtr GetProcAddress(IntPtr mod, string name);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DxcCreateInstanceDel(ref Guid clsid, ref Guid iid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CompileDel(IntPtr self, ref DxcBuffer src, [In] IntPtr[] args, uint argCount, IntPtr inc, ref Guid riid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetStatusDel(IntPtr res, out int status);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetOutputDel(IntPtr res, int kind, ref Guid iid, out IntPtr obj, out IntPtr name);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr GetBufPtrDel(IntPtr blob);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate UIntPtr GetBufSizeDel(IntPtr blob);
        [StructLayout(LayoutKind.Sequential)] private struct DxcBuffer { public IntPtr Ptr; public UIntPtr Size; public uint Encoding; }

        private static IntPtr _compiler = IntPtr.Zero;
        private static T V<T>(IntPtr o, int idx) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), idx * IntPtr.Size), typeof(T)) as T; }

        public static byte[] Compile(string hlsl, string entry, string target)
        {
            if (_compiler == IntPtr.Zero)
            {
                string dir = Environment.GetEnvironmentVariable("CLOCKMAXXER_DXC_DIR") ?? @"C:\Program Files (x86)\Steam\bin\cef\cef.win64";
                SetDllDirectoryW(dir);
                IntPtr mod = LoadLibraryW(Path.Combine(dir, "dxcompiler.dll"));
                if (mod == IntPtr.Zero) throw new Exception("Failed to load dxcompiler.dll from " + dir);
                var create = (DxcCreateInstanceDel)Marshal.GetDelegateForFunctionPointer(GetProcAddress(mod, "DxcCreateInstance"), typeof(DxcCreateInstanceDel));
                Guid clsid = new Guid("73e22d93-e6ce-47f3-b5bf-f0664f39c1b0");
                Guid iid   = new Guid("228b4687-5a6a-4730-900c-9702b2203f54");
                int hr0 = create(ref clsid, ref iid, out _compiler);
                if (hr0 < 0) throw new Exception("DxcCreateInstance failed: 0x" + hr0.ToString("X8"));
            }

            Guid iidRes  = new Guid("58346cda-dde7-4497-9461-6f87af5e0659");
            Guid iidBlob = new Guid("8ba5fb08-5195-40e2-ac58-0d989c3a0102");
            byte[] bytes = Encoding.UTF8.GetBytes(hlsl);
            GCHandle hb = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            string[] argStrs = { "-T", target, "-E", entry, "-O3" };
            IntPtr[] argPtrs = new IntPtr[argStrs.Length];
            for (int i = 0; i < argStrs.Length; i++) argPtrs[i] = Marshal.StringToHGlobalUni(argStrs[i]);
            IntPtr res = IntPtr.Zero, blob = IntPtr.Zero, name = IntPtr.Zero;
            try
            {
                var buf = new DxcBuffer { Ptr = hb.AddrOfPinnedObject(), Size = (UIntPtr)bytes.Length, Encoding = 65001 };
                int hr = V<CompileDel>(_compiler, 3)(_compiler, ref buf, argPtrs, (uint)argPtrs.Length, IntPtr.Zero, ref iidRes, out res);
                if (hr < 0) throw new Exception("DXC Compile failed: 0x" + hr.ToString("X8"));
                int st; V<GetStatusDel>(res, 3)(res, out st);
                V<GetOutputDel>(res, 7)(res, st == 0 ? 1 : 2, ref iidBlob, out blob, out name);
                if (st != 0)
                    throw new Exception("DXC Error (" + entry + "/" + target + "): " + (blob != IntPtr.Zero ? Marshal.PtrToStringAnsi(V<GetBufPtrDel>(blob, 3)(blob)) : "unknown"));
                int len = (int)V<GetBufSizeDel>(blob, 4)(blob).ToUInt64();
                byte[] outBytes = new byte[len];
                Marshal.Copy(V<GetBufPtrDel>(blob, 3)(blob), outBytes, 0, len);
                return outBytes;
            }
            finally
            {
                hb.Free();
                foreach (var p in argPtrs) Marshal.FreeHGlobal(p);
                if (name != IntPtr.Zero) V<ReleaseDel>(name, 2)(name);
                if (blob != IntPtr.Zero) V<ReleaseDel>(blob, 2)(blob);
                if (res != IntPtr.Zero)  V<ReleaseDel>(res, 2)(res);
            }
        }
    }

    // =========================================================================
    // Task 4 Side-Load: DX12 Raster Stress
    //   - 4x MSAA RGBA8 colour + 4x MSAA D24_UNORM_S8_UINT depth/stencil
    //   - Fast clears (matching optimized D3D12_CLEAR_VALUE for DCC & HTILE)
    //   - Stencil write + stencil-tested passes (OMSetStencilRef)
    //   - 64 distinct graphics PSOs switched every frame
    //   - 1 SM 6.5 Mesh-Shader pass (DispatchMesh into 4x MSAA + D24S8)
    //   - ResolveSubresource (4x MSAA -> 1x resolved texture)
    //   - 5 small submissions/frame across DIRECT & COMPUTE queues joined by fences
    //     (quick ResolveDest -> UAV -> UAV -> RT -> SRV cycling every frame)
    // Exit codes: 0 ok, 1 error/debug-layer error, 2 device removed, 4 fence timeout.
    // =========================================================================
    public static class RasterStress
    {
        private static readonly Guid IID_IDXGIFactory4          = new Guid("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
        private static readonly Guid IID_ID3D12Device2          = new Guid("30baa41e-b15b-475c-a0bb-1af5c5b64328");
        private static readonly Guid IID_ID3D12CommandQueue     = new Guid("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        private static readonly Guid IID_ID3D12CommandAllocator = new Guid("6102dee4-af59-4b09-b999-b44d73f09b24");
        private static readonly Guid IID_ID3D12GraphicsCmdList6 = new Guid("c3827890-e548-4cfa-96cf-5689a9370f80");
        private static readonly Guid IID_ID3D12RootSignature    = new Guid("c54a6b66-72df-4ee8-8be5-a946a1429214");
        private static readonly Guid IID_ID3D12PipelineState    = new Guid("765a30f3-f624-4c6f-a828-ace948622445");
        private static readonly Guid IID_ID3D12Resource         = new Guid("696442be-a72e-4059-bc79-5b5c98040fad");
        private static readonly Guid IID_ID3D12Fence            = new Guid("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
        private static readonly Guid IID_ID3D12DescriptorHeap   = new Guid("8efb471d-616c-4f49-90f7-127bb763fa51");

        private const int D3D_FEATURE_LEVEL_12_1 = 0xc100;
        private const int D3D12_COMMAND_LIST_TYPE_DIRECT  = 0;
        private const int D3D12_COMMAND_LIST_TYPE_COMPUTE = 2;
        private const int D3D12_HEAP_TYPE_DEFAULT = 1;
        private const int D3D12_RESOURCE_DIMENSION_TEX2D = 3;
        private const int D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET    = 0x1;
        private const int D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL    = 0x2;
        private const int D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS = 0x4;

        private const int STATE_COMMON           = 0x0;
        private const int STATE_RENDER_TARGET    = 0x4;
        private const int STATE_UNORDERED_ACCESS = 0x8;
        private const int STATE_DEPTH_WRITE      = 0x10;
        private const int STATE_NPSR             = 0x40;
        private const int STATE_PSR              = 0x80;
        private const int STATE_RESOLVE_DEST     = 0x1000;
        private const int STATE_RESOLVE_SOURCE   = 0x2000;

        private const uint FMT_RGBA8 = 28;
        private const uint FMT_D24S8 = 45;
        private const int TOPO_TRIANGLELIST = 4;
        private const int FramesInFlight = 3;
        private const uint W = 1920, H = 1080;
        private const uint FenceTimeoutMs = 10000;
        private const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);

        [DllImport("dxgi.dll")]  private static extern int CreateDXGIFactory2(uint flags, ref Guid riid, out IntPtr ppFactory);
        [DllImport("d3d12.dll")] private static extern int D3D12CreateDevice(IntPtr pAdapter, int minLevel, ref Guid riid, out IntPtr ppDevice);
        [DllImport("d3d12.dll")] private static extern int D3D12SerializeRootSignature(ref D3D12_ROOT_SIGNATURE_DESC desc, uint ver, out IntPtr blob, out IntPtr err);
        [DllImport("d3d12.dll")] private static extern int D3D12GetDebugInterface(ref Guid riid, out IntPtr ppv);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateEvent(IntPtr attr, bool manual, bool init, string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow; public int LuidHigh; public uint Flags;
        }
        [StructLayout(LayoutKind.Sequential)] private struct DXGI_SAMPLE_DESC { public uint Count, Quality; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_COMMAND_QUEUE_DESC { public int Type, Priority, Flags; public uint NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_DESCRIPTOR_HEAP_DESC { public int Type; public uint NumDescriptors; public int Flags; public uint NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_CPU_DESCRIPTOR_HANDLE { public UIntPtr ptr; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_SIGNATURE_DESC { public uint NumParameters; public IntPtr pParameters; public uint NumStaticSamplers; public IntPtr pStaticSamplers; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_SHADER_BYTECODE { public IntPtr pShaderBytecode; public UIntPtr BytecodeLength; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_CACHED_PIPELINE_STATE { public IntPtr pCachedBlob; public UIntPtr CachedBlobSizeInBytes; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_COMPUTE_PIPELINE_STATE_DESC { public IntPtr pRootSignature; public D3D12_SHADER_BYTECODE CS; public uint NodeMask; public D3D12_CACHED_PIPELINE_STATE CachedPSO; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_STREAM_OUTPUT_DESC { public IntPtr pSODeclaration; public uint NumEntries; public IntPtr pBufferStrides; public uint NumStrides, RasterizedStream; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RENDER_TARGET_BLEND_DESC { public int BlendEnable, LogicOpEnable, SrcBlend, DestBlend, BlendOp, SrcBlendAlpha, DestBlendAlpha, BlendOpAlpha, LogicOp; public byte RenderTargetWriteMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_BLEND_DESC { public int AlphaToCoverageEnable, IndependentBlendEnable; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public D3D12_RENDER_TARGET_BLEND_DESC[] RenderTarget; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RASTERIZER_DESC { public int FillMode, CullMode, FrontCounterClockwise, DepthBias; public float DepthBiasClamp, SlopeScaledDepthBias; public int DepthClipEnable, MultisampleEnable, AntialiasedLineEnable; public uint ForcedSampleCount; public int ConservativeRaster; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_DEPTH_STENCILOP_DESC { public int StencilFailOp, StencilDepthFailOp, StencilPassOp, StencilFunc; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_DEPTH_STENCIL_DESC { public int DepthEnable, DepthWriteMask, DepthFunc, StencilEnable; public byte StencilReadMask, StencilWriteMask; public D3D12_DEPTH_STENCILOP_DESC FrontFace, BackFace; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_INPUT_LAYOUT_DESC { public IntPtr pInputElementDescs; public uint NumElements; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_GRAPHICS_PIPELINE_STATE_DESC
        {
            public IntPtr pRootSignature; public D3D12_SHADER_BYTECODE VS, PS, DS, HS, GS;
            public D3D12_STREAM_OUTPUT_DESC StreamOutput; public D3D12_BLEND_DESC BlendState; public uint SampleMask;
            public D3D12_RASTERIZER_DESC RasterizerState; public D3D12_DEPTH_STENCIL_DESC DepthStencilState;
            public D3D12_INPUT_LAYOUT_DESC InputLayout; public int IBStripCutValue, PrimitiveTopologyType;
            public uint NumRenderTargets; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] RTVFormats;
            public uint DSVFormat; public DXGI_SAMPLE_DESC SampleDesc; public uint NodeMask;
            public D3D12_CACHED_PIPELINE_STATE CachedPSO; public int Flags;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_PIPELINE_STATE_STREAM_DESC { public UIntPtr SizeInBytes; public IntPtr pPipelineStateSubobjectStream; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_HEAP_PROPERTIES { public int Type, CPUPageProperty, MemoryPoolPreference; public uint CreationNodeMask, VisibleNodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_DESC { public int Dimension; public ulong Alignment, Width; public uint Height; public ushort DepthOrArraySize, MipLevels; public uint Format; public DXGI_SAMPLE_DESC SampleDesc; public int Layout, Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_TRANSITION_BARRIER { public IntPtr pResource; public uint Subresource; public int StateBefore, StateAfter; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_RESOURCE_BARRIER
        {
            [FieldOffset(0)] public int Type;
            [FieldOffset(4)] public int Flags;
            [FieldOffset(8)] public D3D12_RESOURCE_TRANSITION_BARRIER Transition;
            [FieldOffset(8)] public IntPtr UavResource;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_VIEWPORT { public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RECT { public int left, top, right, bottom; }

        // COM delegates
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterfaceDel(IntPtr o, ref Guid iid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseDel(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VoidDel(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetEnablementDel(IntPtr o, int val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetNameDel(IntPtr o, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr BlobPtrDel(IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate UIntPtr BlobSizeDel(IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumAdapters1Del(IntPtr f, uint i, out IntPtr a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAdapterDesc1Del(IntPtr a, out DXGI_ADAPTER_DESC1 d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateQueueDel(IntPtr d, ref D3D12_COMMAND_QUEUE_DESC desc, ref Guid iid, out IntPtr q);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateAllocDel(IntPtr d, int type, ref Guid iid, out IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateGfxPsoDel(IntPtr d, ref D3D12_GRAPHICS_PIPELINE_STATE_DESC desc, ref Guid iid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCsPsoDel(IntPtr d, ref D3D12_COMPUTE_PIPELINE_STATE_DESC desc, ref Guid iid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateStreamPsoDel(IntPtr d2, ref D3D12_PIPELINE_STATE_STREAM_DESC desc, ref Guid iid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateListDel(IntPtr d, uint mask, int type, IntPtr alloc, IntPtr pso, ref Guid iid, out IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CheckFeatDel(IntPtr d, int feat, IntPtr data, uint size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateHeapDel(IntPtr d, ref D3D12_DESCRIPTOR_HEAP_DESC desc, ref Guid iid, out IntPtr heap);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GetIncDel(IntPtr d, int type);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRootSigDel(IntPtr d, uint mask, IntPtr blob, UIntPtr len, ref Guid iid, out IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ViewDel(IntPtr d, IntPtr res, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dst);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UavViewDel(IntPtr d, IntPtr res, IntPtr cnt, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dst);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateResDel(IntPtr d, ref D3D12_HEAP_PROPERTIES hp, int hf, ref D3D12_RESOURCE_DESC rd, int st, IntPtr clr, ref Guid iid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFenceDel(IntPtr d, ulong init, int fl, ref Guid iid, out IntPtr f);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetRemovedDel(IntPtr d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetCpuHandleDel(IntPtr h, out D3D12_CPU_DESCRIPTOR_HANDLE handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetGpuHandleDel(IntPtr h, out ulong handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ExecDel(IntPtr q, uint n, [In] IntPtr[] lists);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SignalDel(IntPtr q, IntPtr f, ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueueWaitDel(IntPtr q, IntPtr f, ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Hr0Del(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListResetDel(IntPtr l, IntPtr a, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DrawDel(IntPtr l, uint vpi, uint ic, uint sv, uint si);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr l, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResolveDel(IntPtr l, IntPtr dst, uint dSub, IntPtr src, uint sSub, uint fmt);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void TopoDel(IntPtr l, int t);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VpDel(IntPtr l, uint n, [In] D3D12_VIEWPORT[] v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ScDel(IntPtr l, uint n, [In] D3D12_RECT[] r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void StencilRefDel(IntPtr l, uint r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetPsoDel(IntPtr l, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void BarrierDel(IntPtr l, uint n, ref D3D12_RESOURCE_BARRIER b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetHeapsDel(IntPtr l, uint n, [In] IntPtr[] h);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootSigDel(IntPtr l, IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetTableDel(IntPtr l, uint idx, ulong gpu);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetConstsDel(IntPtr l, uint idx, uint num, IntPtr data, uint off);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OmTargetsDel(IntPtr l, uint n, [In] D3D12_CPU_DESCRIPTOR_HANDLE[] rtvs, int single, [In] D3D12_CPU_DESCRIPTOR_HANDLE[] dsv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ClearDsvDel(IntPtr l, D3D12_CPU_DESCRIPTOR_HANDLE dsv, int fl, float d, byte s, uint nr, IntPtr r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ClearRtvDel(IntPtr l, D3D12_CPU_DESCRIPTOR_HANDLE rtv, [In] float[] rgba, uint nr, IntPtr r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchMeshDel(IntPtr l6, uint gx, uint gy, uint gz);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong FenceCompletedDel(IntPtr f);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FenceSetEvDel(IntPtr f, ulong v, IntPtr ev);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetNumMsgsDel(IntPtr iq);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetMsgDel(IntPtr iq, ulong i, IntPtr m, ref UIntPtr len);

        private static T V<T>(IntPtr o, int idx) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), idx * IntPtr.Size), typeof(T)) as T; }
        private static void Free(ref IntPtr p) { if (p != IntPtr.Zero) { V<ReleaseDel>(p, 2)(p); p = IntPtr.Zero; } }
        private static void Ck(int hr, string where) { if (hr < 0) throw new COMException(where + " failed: 0x" + hr.ToString("X8"), hr); }
        private static void Ints(IntPtr p, int off, params int[] v) { for (int i = 0; i < v.Length; i++) Marshal.WriteInt32(p, off + i * 4, v[i]); }
        private static void Zero(IntPtr p, int bytes) { for (int i = 0; i < bytes; i += 4) Marshal.WriteInt32(p, i, 0); }
        private static D3D12_CPU_DESCRIPTOR_HANDLE At(D3D12_CPU_DESCRIPTOR_HANDLE h, uint inc, int i) { return new D3D12_CPU_DESCRIPTOR_HANDLE { ptr = new UIntPtr(h.ptr.ToUInt64() + (ulong)i * inc) }; }

        private static void Transition(IntPtr l, IntPtr res, int before, int after)
        {
            var b = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = res, Subresource = 0xFFFFFFFF, StateBefore = before, StateAfter = after } };
            V<BarrierDel>(l, 26)(l, 1, ref b);
        }

        private static void UavBarrier(IntPtr l, IntPtr res)
        {
            var b = new D3D12_RESOURCE_BARRIER { Type = 2, UavResource = res };
            V<BarrierDel>(l, 26)(l, 1, ref b);
        }

        // ---- HLSL shaders (SM 6.5) ------------------------------------------------------------------
        private const string CommonHlsl = @"
cbuffer C : register(b0) { uint frame; uint psoIdx; uint srcIdx; uint dstIdx; uint w; uint h; uint pad0; uint pad1; };
Texture2D<float4> srvTex : register(t0);
RWTexture2D<float4> uavTex : register(u0);
SamplerState linClamp : register(s0);
";

        private const string VsQuadHlsl = CommonHlsl + @"
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float z : TEXCOORD1; };
VSOut VSMain(uint vid : SV_VertexID)
{
    uint q = vid / 6u, c = vid % 6u;
    uint seed = (q + psoIdx * 37u + frame * 13u) * 747796405u + 2891336453u;
    seed = ((seed >> ((seed >> 28u) + 4u)) ^ seed) * 277803737u;
    float cx = ((seed & 1023u) / 511.5f) - 1.0f;
    float cy = (((seed >> 10u) & 1023u) / 511.5f) - 1.0f;
    float sz = 0.08f + (((seed >> 20u) & 255u) / 255.0f) * 0.22f;
    float z  = 0.10f + (((seed >> 8u) & 255u) / 255.0f) * 0.80f;
    float2 corner = (c == 0u) ? float2(-1, -1) : (c == 1u || c == 3u) ? float2(1, -1) : (c == 2u || c == 5u) ? float2(-1, 1) : float2(1, 1);
    VSOut o;
    o.pos = float4(cx + corner.x * sz, cy + corner.y * sz, z, 1.0f);
    o.uv = corner * 0.5f + 0.5f;
    o.z = z;
    return o;
}
float4 PSStencil(VSOut i) : SV_Target { return float4(i.uv.x, i.uv.y, i.z, 1.0f); }
";

        private static string MakePsVariantHlsl(int variant)
        {
            return CommonHlsl + @"
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float z : TEXCOORD1; };
float4 PSMain(VSOut i) : SV_Target
{
    float2 uv = frac(i.uv + float2(" + (variant * 0.07f).ToString("F3", CultureInfo.InvariantCulture) + @"f, (frame & 63u) * 0.005f));
    float4 prev = srvTex.Sample(linClamp, uv);
    float s, c; sincos(i.uv.x * " + (6 + variant * 3) + @".0f + i.z * 5.0f + frame * 0.03f, s, c);
    float3 col = saturate(prev.rgb * 0.5f + float3(abs(s), abs(c), frac(i.z + " + (variant * 0.11f).ToString("F3", CultureInfo.InvariantCulture) + @"f)) * 0.5f);
    return float4(col, 0.35f);
}";
        }

        // Mesh shader (ms_6_5 + ps_6_5): emits 32 triangles per threadgroup directly into 4x MSAA + D24S8!
        private const string MeshShaderHlsl = CommonHlsl + @"
struct MSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float3 tint : TEXCOORD1; };

[numthreads(32, 1, 1)]
[outputtopology(""triangle"")]
void MSMain(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID, out vertices MSOut verts[96], out indices uint3 tris[32])
{
    SetMeshOutputCounts(96, 32);
    uint h = (gid * 32u + gtid + frame * 17u) * 747796405u + 2891336453u;
    h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
    float cx = ((h & 1023u) / 511.5f) - 1.0f;
    float cy = (((h >> 10u) & 1023u) / 511.5f) - 1.0f;
    float z  = 0.15f + (((h >> 20u) & 255u) / 255.0f) * 0.70f;
    float r  = 0.03f + (((h >> 8u) & 63u) / 63.0f) * 0.06f;
    float a  = (float)(gtid) * 0.19635f + frame * 0.02f;
    float3 tint = float3((h & 255u) / 255.0f, ((h >> 8u) & 255u) / 255.0f, ((h >> 16u) & 255u) / 255.0f);

    uint vb = gtid * 3u;
    [unroll]
    for (uint k = 0u; k < 3u; k++)
    {
        float ang = a + k * 2.094395f;
        float s, c; sincos(ang, s, c);
        verts[vb + k].pos  = float4(cx + c * r, cy + s * r, z, 1.0f);
        verts[vb + k].uv   = float2(c * 0.5f + 0.5f, s * 0.5f + 0.5f);
        verts[vb + k].tint = tint;
    }
    tris[gtid] = uint3(vb, vb + 1u, vb + 2u);
}

float4 PSMesh(MSOut i) : SV_Target
{
    float4 prev = srvTex.Sample(linClamp, i.uv);
    return float4(saturate(prev.rgb * 0.4f + i.tint * 0.6f), 0.75f);
}";

        // Compute UAV passes on resolved texture + 1x RT overlay pass (forces quick ResolveDest -> UAV -> UAV -> RT -> SRV transitions)
        private const string CsUavPostHlsl = CommonHlsl + @"
[numthreads(8, 8, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= w || id.y >= h) return;
    float4 cur = uavTex[id.xy];
    float4 prv = srvTex[id.xy];
    float4 mixc = lerp(prv, cur, 0.65f);
    uavTex[id.xy] = saturate(mixc + float4(0.002f, 0.001f, 0.003f, 0.0f));
}";

        private const string CsUavSharpenHlsl = CommonHlsl + @"
[numthreads(8, 8, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= w || id.y >= h) return;
    float4 c = uavTex[id.xy];
    uint2 p1 = uint2(min(id.x + 1u, w - 1u), id.y);
    uint2 p2 = uint2(id.x, min(id.y + 1u, h - 1u));
    float4 n = 0.5f * (srvTex[p1] + srvTex[p2]);
    uavTex[id.xy] = saturate(c * 1.15f - n * 0.15f);
}";

        private const string RtOverlayHlsl = CommonHlsl + @"
float4 VSMain(uint vid : SV_VertexID) : SV_Position
{
    return float4(vid == 1u ? 3.0f : -1.0f, vid == 2u ? 3.0f : -1.0f, 0.0f, 1.0f);
}
float4 PSMain(float4 pos : SV_Position) : SV_Target
{
    float2 uv = pos.xy / float2((float)w, (float)h);
    float4 s = srvTex.Sample(linClamp, uv);
    return float4(s.rgb * 0.98f, 0.25f);
}";

        // ---- main entry point -----------------------------------------------------------------------
        public static int Run(double seconds, int parentPid, string dir, bool debugLayer)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            IntPtr fac = IntPtr.Zero, adapter = IntPtr.Zero, dev = IntPtr.Zero;
            IntPtr qDirect = IntPtr.Zero, qCompute = IntPtr.Zero, fDirect = IntPtr.Zero, fCompute = IntPtr.Zero, evD = IntPtr.Zero, evC = IntPtr.Zero;
            IntPtr rootSig = IntPtr.Zero, rtvHeap = IntPtr.Zero, dsvHeap = IntPtr.Zero, srvUavHeap = IntPtr.Zero;
            IntPtr msaaColor = IntPtr.Zero, msaaDs = IntPtr.Zero;
            IntPtr[] resTex = new IntPtr[2];
            IntPtr[] allocD = new IntPtr[FramesInFlight], allocC = new IntPtr[FramesInFlight];
            IntPtr[] listD0 = new IntPtr[FramesInFlight], listD1 = new IntPtr[FramesInFlight], listD2 = new IntPtr[FramesInFlight];
            IntPtr[] listC0 = new IntPtr[FramesInFlight], listC1 = new IntPtr[FramesInFlight];
            ulong[] slotFvD = new ulong[FramesInFlight], slotFvC = new ulong[FramesInFlight];
            IntPtr psoStencil = IntPtr.Zero, psoMesh = IntPtr.Zero, psoUavPost = IntPtr.Zero, psoUavSharp = IntPtr.Zero, psoRtOverlay = IntPtr.Zero;
            IntPtr[] pso64 = new IntPtr[64];
            ulong fvD = 0, fvC = 0;
            string adapterDesc = "";
            int msTier = 0;

            try
            {
                if (debugLayer)
                {
                    Guid iidDbg = new Guid("344488b7-6846-474b-b989-f027448245e0"); IntPtr dbg;
                    Ck(D3D12GetDebugInterface(ref iidDbg, out dbg), "EnableDebugLayer");
                    V<VoidDel>(dbg, 3)(dbg); Free(ref dbg);
                }
                {
                    Guid iidDred = new Guid("82BC481C-6B9B-4030-AEDB-7EE3D1DF1E63"); IntPtr dred;
                    if (D3D12GetDebugInterface(ref iidDred, out dred) >= 0 && dred != IntPtr.Zero)
                    {
                        V<SetEnablementDel>(dred, 3)(dred, 2);
                        V<SetEnablementDel>(dred, 4)(dred, 2);
                        Free(ref dred);
                    }
                }

                Guid iidFac = IID_IDXGIFactory4, iidDev2 = IID_ID3D12Device2;
                Ck(CreateDXGIFactory2(0, ref iidFac, out fac), "CreateDXGIFactory2");
                ulong bestMem = 0;
                for (uint i = 0; ; i++)
                {
                    IntPtr a; if (V<EnumAdapters1Del>(fac, 12)(fac, i, out a) < 0) break;
                    DXGI_ADAPTER_DESC1 ad;
                    if (V<GetAdapterDesc1Del>(a, 10)(a, out ad) >= 0 && (ad.Flags & 2) == 0 && ad.DedicatedVideoMemory.ToUInt64() > bestMem)
                    { Free(ref adapter); adapter = a; bestMem = ad.DedicatedVideoMemory.ToUInt64(); adapterDesc = ad.Description; }
                    else Free(ref a);
                }
                if (adapter == IntPtr.Zero) throw new Exception("No hardware GPU adapter found");
                Ck(D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_12_1, ref iidDev2, out dev), "D3D12CreateDevice2");

                // Verify Mesh Shader Tier >= 1 (D3D12_FEATURE_D3D12_OPTIONS7 = 32)
                IntPtr opt7 = Marshal.AllocHGlobal(16); Zero(opt7, 16);
                try
                {
                    int hrOpt = V<CheckFeatDel>(dev, 13)(dev, 32, opt7, 8);
                    msTier = hrOpt >= 0 ? Marshal.ReadInt32(opt7, 0) : 0;
                    if (msTier < 10) throw new Exception("GPU/driver does not report MeshShaderTier >= 1 (tier=" + msTier + ")");
                }
                finally { Marshal.FreeHGlobal(opt7); }

                Guid iidQ = IID_ID3D12CommandQueue, iidF = IID_ID3D12Fence, iidA = IID_ID3D12CommandAllocator, iidL6 = IID_ID3D12GraphicsCmdList6;
                var qdD = new D3D12_COMMAND_QUEUE_DESC { Type = D3D12_COMMAND_LIST_TYPE_DIRECT };
                var qdC = new D3D12_COMMAND_QUEUE_DESC { Type = D3D12_COMMAND_LIST_TYPE_COMPUTE };
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdD, ref iidQ, out qDirect), "CreateDirectQueue");
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdC, ref iidQ, out qCompute), "CreateComputeQueue");
                V<SetNameDel>(qDirect, 6)(qDirect, "RasterDirect");
                V<SetNameDel>(qCompute, 6)(qCompute, "RasterCompute");
                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fDirect), "CreateDirectFence");
                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fCompute), "CreateComputeFence");
                evD = CreateEvent(IntPtr.Zero, false, false, null);
                evC = CreateEvent(IntPtr.Zero, false, false, null);
                for (int i = 0; i < FramesInFlight; i++)
                {
                    Ck(V<CreateAllocDel>(dev, 9)(dev, D3D12_COMMAND_LIST_TYPE_DIRECT, ref iidA, out allocD[i]), "CreateDirectAlloc");
                    Ck(V<CreateListDel>(dev, 12)(dev, 0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocD[i], IntPtr.Zero, ref iidL6, out listD0[i]), "CreateListD0");
                    Ck(V<Hr0Del>(listD0[i], 9)(listD0[i]), "CloseD0");
                    Ck(V<CreateListDel>(dev, 12)(dev, 0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocD[i], IntPtr.Zero, ref iidL6, out listD1[i]), "CreateListD1");
                    Ck(V<Hr0Del>(listD1[i], 9)(listD1[i]), "CloseD1");
                    Ck(V<CreateListDel>(dev, 12)(dev, 0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocD[i], IntPtr.Zero, ref iidL6, out listD2[i]), "CreateListD2");
                    Ck(V<Hr0Del>(listD2[i], 9)(listD2[i]), "CloseD2");

                    Ck(V<CreateAllocDel>(dev, 9)(dev, D3D12_COMMAND_LIST_TYPE_COMPUTE, ref iidA, out allocC[i]), "CreateComputeAlloc");
                    Ck(V<CreateListDel>(dev, 12)(dev, 0, D3D12_COMMAND_LIST_TYPE_COMPUTE, allocC[i], IntPtr.Zero, ref iidL6, out listC0[i]), "CreateListC0");
                    Ck(V<Hr0Del>(listC0[i], 9)(listC0[i]), "CloseC0");
                    Ck(V<CreateListDel>(dev, 12)(dev, 0, D3D12_COMMAND_LIST_TYPE_COMPUTE, allocC[i], IntPtr.Zero, ref iidL6, out listC1[i]), "CreateListC1");
                    Ck(V<Hr0Del>(listC1[i], 9)(listC1[i]), "CloseC1");
                }

                // Root signature: p0 = 8 root constants (b0), p1 = SRV table (t0), p2 = UAV table (u0), s0 = linear clamp
                rootSig = CreateRootSignature(dev);

                // Resources with matching optimized clear values for hardware DCC/HTILE fast clears
                // resTex[0..1] start & end every frame in STATE_COMMON for clean DIRECT <-> COMPUTE cross-queue handoffs
                float[] clearColor = { 0f, 0f, 0f, 1f };
                IntPtr clrCol = Marshal.AllocHGlobal(20); Zero(clrCol, 20);
                Marshal.WriteInt32(clrCol, 0, (int)FMT_RGBA8);
                Marshal.Copy(clearColor, 0, IntPtr.Add(clrCol, 4), 4);
                IntPtr clrDs = Marshal.AllocHGlobal(20); Zero(clrDs, 20);
                Marshal.WriteInt32(clrDs, 0, (int)FMT_D24S8);
                Marshal.WriteInt32(clrDs, 4, 0x3F800000); // depth 1.0f, stencil 0
                try
                {
                    msaaColor = CreateTex2D(dev, W, H, FMT_RGBA8, 4, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET, STATE_RENDER_TARGET, clrCol, "MsaaColor4x");
                    msaaDs    = CreateTex2D(dev, W, H, FMT_D24S8, 4, D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL, STATE_DEPTH_WRITE, clrDs, "MsaaD24S8");
                    resTex[0] = CreateTex2D(dev, W, H, FMT_RGBA8, 1, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, STATE_COMMON, clrCol, "Resolved0");
                    resTex[1] = CreateTex2D(dev, W, H, FMT_RGBA8, 1, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, STATE_COMMON, clrCol, "Resolved1");
                }
                finally { Marshal.FreeHGlobal(clrCol); Marshal.FreeHGlobal(clrDs); }

                // Descriptor heaps: RTV (3: msaaColor, resTex0, resTex1), DSV (1: msaaDs), SRV/UAV (4: srv0, srv1, uav0, uav1)
                Guid iidH = IID_ID3D12DescriptorHeap;
                var rtvHd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 2, NumDescriptors = 3 };
                Ck(V<CreateHeapDel>(dev, 14)(dev, ref rtvHd, ref iidH, out rtvHeap), "CreateRtvHeap");
                uint rtvInc = V<GetIncDel>(dev, 15)(dev, 2);
                D3D12_CPU_DESCRIPTOR_HANDLE rtvBase; V<GetCpuHandleDel>(rtvHeap, 9)(rtvHeap, out rtvBase);
                D3D12_CPU_DESCRIPTOR_HANDLE rtvMsaa = At(rtvBase, rtvInc, 0);
                D3D12_CPU_DESCRIPTOR_HANDLE rtvRes0 = At(rtvBase, rtvInc, 1);
                D3D12_CPU_DESCRIPTOR_HANDLE rtvRes1 = At(rtvBase, rtvInc, 2);
                V<ViewDel>(dev, 20)(dev, msaaColor, IntPtr.Zero, rtvMsaa);
                V<ViewDel>(dev, 20)(dev, resTex[0], IntPtr.Zero, rtvRes0);
                V<ViewDel>(dev, 20)(dev, resTex[1], IntPtr.Zero, rtvRes1);

                var dsvHd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 3, NumDescriptors = 1 };
                Ck(V<CreateHeapDel>(dev, 14)(dev, ref dsvHd, ref iidH, out dsvHeap), "CreateDsvHeap");
                D3D12_CPU_DESCRIPTOR_HANDLE dsvMsaa; V<GetCpuHandleDel>(dsvHeap, 9)(dsvHeap, out dsvMsaa);
                V<ViewDel>(dev, 21)(dev, msaaDs, IntPtr.Zero, dsvMsaa);

                var suHd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 0, NumDescriptors = 4, Flags = 1 };
                Ck(V<CreateHeapDel>(dev, 14)(dev, ref suHd, ref iidH, out srvUavHeap), "CreateSrvUavHeap");
                uint suInc = V<GetIncDel>(dev, 15)(dev, 0);
                D3D12_CPU_DESCRIPTOR_HANDLE suCpu; V<GetCpuHandleDel>(srvUavHeap, 9)(srvUavHeap, out suCpu);
                ulong suGpu; V<GetGpuHandleDel>(srvUavHeap, 10)(srvUavHeap, out suGpu);
                ulong srvGpu0 = suGpu, srvGpu1 = suGpu + suInc;
                ulong uavGpu0 = suGpu + 2UL * suInc, uavGpu1 = suGpu + 3UL * suInc;
                V<ViewDel>(dev, 18)(dev, resTex[0], IntPtr.Zero, At(suCpu, suInc, 0));
                V<ViewDel>(dev, 18)(dev, resTex[1], IntPtr.Zero, At(suCpu, suInc, 1));
                V<UavViewDel>(dev, 19)(dev, resTex[0], IntPtr.Zero, IntPtr.Zero, At(suCpu, suInc, 2));
                V<UavViewDel>(dev, 19)(dev, resTex[1], IntPtr.Zero, IntPtr.Zero, At(suCpu, suInc, 3));

                // Compile shaders & build 64 distinct MSAA+D24S8 PSOs + stencil mask PSO + Mesh Shader PSO + UAV/RT post PSOs
                byte[] vsQuad = RasterDxc.Compile(VsQuadHlsl, "VSMain", "vs_6_5");
                byte[] psSt   = RasterDxc.Compile(VsQuadHlsl, "PSStencil", "ps_6_5");
                psoStencil = CreateGfxPso(dev, rootSig, vsQuad, psSt, 4, FMT_D24S8, 0, 1 /*stencil write*/, 1 /*cull none*/);

                byte[][] psVariants = new byte[8][];
                for (int v = 0; v < 8; v++) psVariants[v] = RasterDxc.Compile(MakePsVariantHlsl(v), "PSMain", "ps_6_5");
                for (int p = 0; p < 64; p++)
                {
                    int psVar     = p & 7;            // 8 distinct PS shaders
                    int blendMode = (p >> 3) & 3;     // 4 blend modes: opaque, alpha, additive, rev-sub
                    int dsMode    = 2 + ((p >> 5) & 1); // 2 stencil test modes: EQUAL (2) vs NOT_EQUAL (3)
                    int cullMode  = 1 + (p % 3);      // NONE (1), FRONT (2), BACK (3)
                    pso64[p] = CreateGfxPso(dev, rootSig, vsQuad, psVariants[psVar], 4, FMT_D24S8, blendMode, dsMode, cullMode);
                }

                byte[] msCode = RasterDxc.Compile(MeshShaderHlsl, "MSMain", "ms_6_5");
                byte[] psMesh = RasterDxc.Compile(MeshShaderHlsl, "PSMesh", "ps_6_5");
                psoMesh = CreateMeshPso(dev, rootSig, msCode, psMesh);

                byte[] csPost = RasterDxc.Compile(CsUavPostHlsl, "CSMain", "cs_6_5");
                psoUavPost = CreateCsPso(dev, rootSig, csPost);
                byte[] csSharp = RasterDxc.Compile(CsUavSharpenHlsl, "CSMain", "cs_6_5");
                psoUavSharp = CreateCsPso(dev, rootSig, csSharp);

                byte[] vsOv = RasterDxc.Compile(RtOverlayHlsl, "VSMain", "vs_6_5");
                byte[] psOv = RasterDxc.Compile(RtOverlayHlsl, "PSMain", "ps_6_5");
                psoRtOverlay = CreateGfxPso(dev, rootSig, vsOv, psOv, 1, 0, 1 /*alpha*/, 0 /*no depth*/, 1 /*cull none*/);

                Console.WriteLine(string.Format("RasterStress running on {0} | 4x MSAA + D24S8 + 64 PSOs + MeshShader(tier={1}) + 5 subs/frame (DIRECT+COMPUTE){2}",
                    adapterDesc, msTier, debugLayer ? " | DebugLayer ON" : ""));
                Process parent = null;
                if (parentPid != 0) { try { parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { return 0; } }

                var sw = Stopwatch.StartNew();
                int slot = 0;
                uint frame = 0;
                double lastLog = 0;
                uint[] consts = new uint[8];
                int failHr = 0; string failWhere = "";
                var vpArr = new[] { new D3D12_VIEWPORT { Width = W, Height = H, MaxDepth = 1 } };
                var scArr = new[] { new D3D12_RECT { right = (int)W, bottom = (int)H } };
                var heapArr = new[] { srvUavHeap };
                var rtvMsaaArr = new[] { rtvMsaa };
                var dsvMsaaArr = new[] { dsvMsaa };

                while (sw.Elapsed.TotalSeconds < seconds && (parent == null || !parent.HasExited))
                {
                    int s = slot; slot = (slot + 1) % FramesInFlight;
                    if (!WaitFence(dev, fDirect, evD, slotFvD[s], out failHr, out failWhere)) break;
                    if (!WaitFence(dev, fCompute, evC, slotFvC[s], out failHr, out failWhere)) break;

                    int hr = V<Hr0Del>(allocD[s], 8)(allocD[s]); if (hr < 0) { failHr = hr; failWhere = "AllocDReset"; break; }
                    hr = V<Hr0Del>(allocC[s], 8)(allocC[s]);     if (hr < 0) { failHr = hr; failWhere = "AllocCReset"; break; }

                    int cur = (int)(frame & 1), prev = cur ^ 1;
                    D3D12_CPU_DESCRIPTOR_HANDLE rtvCur = cur == 0 ? rtvRes0 : rtvRes1;
                    ulong srvPrevGpu = prev == 0 ? srvGpu0 : srvGpu1;
                    ulong uavCurGpu  = cur == 0 ? uavGpu0 : uavGpu1;
                    consts[0] = frame; consts[1] = 0; consts[2] = (uint)prev; consts[3] = (uint)cur; consts[4] = W; consts[5] = H;

                    // ---- Sub 1 (DIRECT): Fast clears + stencil write + first 32 distinct PSOs ----
                    IntPtr l = listD0[s];
                    hr = V<ListResetDel>(l, 10)(l, allocD[s], IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "D0Reset"; break; }
                    Transition(l, resTex[prev], STATE_COMMON, STATE_PSR);
                    V<ClearRtvDel>(l, 48)(l, rtvMsaa, clearColor, 0, IntPtr.Zero);
                    V<ClearDsvDel>(l, 47)(l, dsvMsaa, 3 /*DEPTH|STENCIL*/, 1.0f, 0, 0, IntPtr.Zero);
                    V<SetHeapsDel>(l, 28)(l, 1, heapArr);
                    V<SetRootSigDel>(l, 30)(l, rootSig);
                    V<SetTableDel>(l, 32)(l, 1, srvPrevGpu);
                    V<VpDel>(l, 21)(l, 1, vpArr);
                    V<ScDel>(l, 22)(l, 1, scArr);
                    V<TopoDel>(l, 20)(l, TOPO_TRIANGLELIST);
                    V<OmTargetsDel>(l, 46)(l, 1, rtvMsaaArr, 0, dsvMsaaArr);

                    V<StencilRefDel>(l, 24)(l, 1);
                    V<SetPsoDel>(l, 25)(l, psoStencil);
                    SetConsts(l, true, consts);
                    V<DrawDel>(l, 12)(l, 32 * 6, 1, 0, 0);

                    for (uint p = 0; p < 32; p++)
                    {
                        V<SetPsoDel>(l, 25)(l, pso64[p]);
                        V<StencilRefDel>(l, 24)(l, 1u);
                        consts[1] = p;
                        SetConsts(l, true, consts);
                        V<DrawDel>(l, 12)(l, 12 * 6, 1, 0, 0);
                    }
                    hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; failWhere = "D0Close"; break; }
                    V<ExecDel>(qDirect, 10)(qDirect, 1, new[] { l });
                    fvD++;
                    hr = V<SignalDel>(qDirect, 14)(qDirect, fDirect, fvD); if (hr < 0) { failHr = hr; failWhere = "D0Signal"; break; }

                    // ---- Sub 2 (DIRECT): Next 32 distinct PSOs + SM 6.5 Mesh Shader + ResolveSubresource -> COMMON ----
                    l = listD1[s];
                    hr = V<ListResetDel>(l, 10)(l, allocD[s], IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "D1Reset"; break; }
                    V<SetHeapsDel>(l, 28)(l, 1, heapArr);
                    V<SetRootSigDel>(l, 30)(l, rootSig);
                    V<SetTableDel>(l, 32)(l, 1, srvPrevGpu);
                    V<VpDel>(l, 21)(l, 1, vpArr);
                    V<ScDel>(l, 22)(l, 1, scArr);
                    V<TopoDel>(l, 20)(l, TOPO_TRIANGLELIST);
                    V<OmTargetsDel>(l, 46)(l, 1, rtvMsaaArr, 0, dsvMsaaArr);

                    for (uint p = 32; p < 64; p++)
                    {
                        V<SetPsoDel>(l, 25)(l, pso64[p]);
                        V<StencilRefDel>(l, 24)(l, 1u);
                        consts[1] = p;
                        SetConsts(l, true, consts);
                        V<DrawDel>(l, 12)(l, 12 * 6, 1, 0, 0);
                    }
                    V<SetPsoDel>(l, 25)(l, psoMesh);
                    V<StencilRefDel>(l, 24)(l, 1u);
                    consts[1] = 64u;
                    SetConsts(l, true, consts);
                    V<DispatchMeshDel>(l, 79)(l, 256, 1, 1); // 256 meshlets * 32 tris = 8192 tris

                    Transition(l, msaaColor, STATE_RENDER_TARGET, STATE_RESOLVE_SOURCE);
                    Transition(l, resTex[cur], STATE_COMMON, STATE_RESOLVE_DEST);
                    V<ResolveDel>(l, 19)(l, resTex[cur], 0, msaaColor, 0, FMT_RGBA8);
                    Transition(l, msaaColor, STATE_RESOLVE_SOURCE, STATE_RENDER_TARGET);
                    Transition(l, resTex[cur], STATE_RESOLVE_DEST, STATE_COMMON);
                    Transition(l, resTex[prev], STATE_PSR, STATE_COMMON);
                    hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; failWhere = "D1Close"; break; }
                    V<ExecDel>(qDirect, 10)(qDirect, 1, new[] { l });
                    fvD++;
                    hr = V<SignalDel>(qDirect, 14)(qDirect, fDirect, fvD); if (hr < 0) { failHr = hr; failWhere = "D1Signal"; break; }

                    // ---- Sub 3 (COMPUTE): Wait DIRECT fence, transition COMMON -> UAV/NPSR, UAV blend pass ----
                    hr = V<QueueWaitDel>(qCompute, 15)(qCompute, fDirect, fvD); if (hr < 0) { failHr = hr; failWhere = "C0WaitD1"; break; }
                    l = listC0[s];
                    hr = V<ListResetDel>(l, 10)(l, allocC[s], IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "C0Reset"; break; }
                    Transition(l, resTex[cur], STATE_COMMON, STATE_UNORDERED_ACCESS);
                    Transition(l, resTex[prev], STATE_COMMON, STATE_NPSR);
                    V<SetHeapsDel>(l, 28)(l, 1, heapArr);
                    V<SetRootSigDel>(l, 29)(l, rootSig);
                    V<SetTableDel>(l, 31)(l, 1, srvPrevGpu);
                    V<SetTableDel>(l, 31)(l, 2, uavCurGpu);
                    V<SetPsoDel>(l, 25)(l, psoUavPost);
                    SetConsts(l, false, consts);
                    V<DispatchDel>(l, 14)(l, (W + 7) / 8, (H + 7) / 8, 1);
                    hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; failWhere = "C0Close"; break; }
                    V<ExecDel>(qCompute, 10)(qCompute, 1, new[] { l });
                    fvC++;
                    hr = V<SignalDel>(qCompute, 14)(qCompute, fCompute, fvC); if (hr < 0) { failHr = hr; failWhere = "C0Signal"; break; }

                    // ---- Sub 4 (COMPUTE): UAV barrier + sharpen pass -> back to COMMON for DIRECT ----
                    l = listC1[s];
                    hr = V<ListResetDel>(l, 10)(l, allocC[s], IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "C1Reset"; break; }
                    UavBarrier(l, resTex[cur]);
                    V<SetHeapsDel>(l, 28)(l, 1, heapArr);
                    V<SetRootSigDel>(l, 29)(l, rootSig);
                    V<SetTableDel>(l, 31)(l, 1, srvPrevGpu);
                    V<SetTableDel>(l, 31)(l, 2, uavCurGpu);
                    V<SetPsoDel>(l, 25)(l, psoUavSharp);
                    SetConsts(l, false, consts);
                    V<DispatchDel>(l, 14)(l, (W + 7) / 8, (H + 7) / 8, 1);
                    Transition(l, resTex[cur], STATE_UNORDERED_ACCESS, STATE_COMMON);
                    Transition(l, resTex[prev], STATE_NPSR, STATE_COMMON);
                    hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; failWhere = "C1Close"; break; }
                    V<ExecDel>(qCompute, 10)(qCompute, 1, new[] { l });
                    fvC++;
                    hr = V<SignalDel>(qCompute, 14)(qCompute, fCompute, fvC); if (hr < 0) { failHr = hr; failWhere = "C1Signal"; break; }
                    slotFvC[s] = fvC;

                    // ---- Sub 5 (DIRECT): Wait COMPUTE fence, 1x RT overlay pass -> back to COMMON ----
                    hr = V<QueueWaitDel>(qDirect, 15)(qDirect, fCompute, fvC); if (hr < 0) { failHr = hr; failWhere = "D2WaitC1"; break; }
                    l = listD2[s];
                    hr = V<ListResetDel>(l, 10)(l, allocD[s], IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "D2Reset"; break; }
                    Transition(l, resTex[cur], STATE_COMMON, STATE_RENDER_TARGET);
                    Transition(l, resTex[prev], STATE_COMMON, STATE_PSR);
                    V<SetHeapsDel>(l, 28)(l, 1, heapArr);
                    V<SetRootSigDel>(l, 30)(l, rootSig);
                    V<SetTableDel>(l, 32)(l, 1, srvPrevGpu);
                    V<VpDel>(l, 21)(l, 1, vpArr);
                    V<ScDel>(l, 22)(l, 1, scArr);
                    V<TopoDel>(l, 20)(l, TOPO_TRIANGLELIST);
                    V<SetPsoDel>(l, 25)(l, psoRtOverlay);
                    V<OmTargetsDel>(l, 46)(l, 1, new[] { rtvCur }, 0, null);
                    SetConsts(l, true, consts);
                    V<DrawDel>(l, 12)(l, 3, 1, 0, 0);
                    Transition(l, resTex[cur], STATE_RENDER_TARGET, STATE_COMMON);
                    Transition(l, resTex[prev], STATE_PSR, STATE_COMMON);
                    hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; failWhere = "D2Close"; break; }
                    V<ExecDel>(qDirect, 10)(qDirect, 1, new[] { l });
                    fvD++;
                    hr = V<SignalDel>(qDirect, 14)(qDirect, fDirect, fvD); if (hr < 0) { failHr = hr; failWhere = "D2Signal"; break; }
                    slotFvD[s] = fvD;
                    frame++;

                    if (sw.Elapsed.TotalSeconds - lastLog >= 10.0)
                    {
                        lastLog = sw.Elapsed.TotalSeconds;
                        Console.WriteLine(string.Format("RasterStress [{0,4:F0}s] {1} frames ({2:F1} fps, {3:F2} ms/frame, {4} subs, {5} PSO switches)",
                            lastLog, frame, frame / lastLog, (lastLog * 1000.0) / Math.Max(1u, frame), (long)frame * 5L, (long)frame * 66L));
                    }
                }

                if (failHr == 0) WaitFence(dev, fDirect, evD, fvD, out failHr, out failWhere);
                if (failHr == 0) WaitFence(dev, fCompute, evC, fvC, out failHr, out failWhere);

                int dbgErrs = 0; string dbgLog = "";
                if (debugLayer) dbgLog = ReadDebugMessages(dev, out dbgErrs);
                int removed = dev != IntPtr.Zero ? V<GetRemovedDel>(dev, 37)(dev) : 0;

                int exitCode;
                string verdict;
                if (removed != 0 && removed != DXGI_ERROR_INVALID_CALL)
                {
                    verdict = string.Format("DEVICE REMOVED 0x{0:X8} (at {1})", removed, failWhere);
                    exitCode = 2;
                }
                else if (failHr == unchecked((int)0x800705B4))
                {
                    verdict = string.Format("FENCE TIMEOUT (no device removal) at {0}", failWhere);
                    exitCode = 4;
                }
                else if (failHr != 0)
                {
                    verdict = string.Format("ERROR 0x{0:X8} at {1}", failHr, failWhere);
                    exitCode = 1;
                }
                else if (dbgErrs > 0)
                {
                    verdict = string.Format("DEBUG LAYER ERRORS: {0}", dbgErrs);
                    exitCode = 1;
                }
                else
                {
                    verdict = "no failure seen";
                    exitCode = 0;
                }

                Console.WriteLine(string.Format("RasterStress RESULT: {0} ({1} frames, {2} PSO switches)", verdict, frame, (long)frame * 66L));
                if (dbgLog.Length > 0) Console.WriteLine(dbgLog);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && (exitCode != 0 || debugLayer))
                {
                    string rep = Path.Combine(dir, string.Format("raster_{0:yyyyMMdd_HHmmss}_report.txt", DateTime.Now));
                    File.WriteAllText(rep, "Verdict: " + verdict + Environment.NewLine + "Frames: " + frame + Environment.NewLine + dbgLog, Encoding.UTF8);
                }
                return exitCode;
            }
            catch (Exception ex)
            {
                int rem = dev != IntPtr.Zero ? V<GetRemovedDel>(dev, 37)(dev) : 0;
                Console.WriteLine("RasterStress FAILED: " + ex.Message + (rem != 0 ? " (DeviceRemoved 0x" + rem.ToString("X8") + ")" : ""));
                return (rem != 0 && rem != DXGI_ERROR_INVALID_CALL) ? 2 : 1;
            }
            finally
            {
                if (evD != IntPtr.Zero) CloseHandle(evD);
                if (evC != IntPtr.Zero) CloseHandle(evC);
                // On clean exit release objects; after device removal let process teardown clean up safely.
                if (dev != IntPtr.Zero && V<GetRemovedDel>(dev, 37)(dev) == 0)
                {
                    Free(ref psoRtOverlay); Free(ref psoUavSharp); Free(ref psoUavPost); Free(ref psoMesh); Free(ref psoStencil);
                    for (int i = 0; i < 64; i++) Free(ref pso64[i]);
                    for (int i = 0; i < FramesInFlight; i++)
                    {
                        Free(ref listD2[i]); Free(ref listD1[i]); Free(ref listD0[i]); Free(ref allocD[i]);
                        Free(ref listC1[i]); Free(ref listC0[i]); Free(ref allocC[i]);
                    }
                    Free(ref resTex[1]); Free(ref resTex[0]); Free(ref msaaDs); Free(ref msaaColor);
                    Free(ref srvUavHeap); Free(ref dsvHeap); Free(ref rtvHeap); Free(ref rootSig);
                    Free(ref fCompute); Free(ref fDirect); Free(ref qCompute); Free(ref qDirect);
                    Free(ref dev); Free(ref adapter); Free(ref fac);
                }
            }
        }

        private static void SetConsts(IntPtr l, bool gfx, uint[] c)
        {
            GCHandle h = GCHandle.Alloc(c, GCHandleType.Pinned);
            try { V<SetConstsDel>(l, gfx ? 36 : 35)(l, 0, (uint)c.Length, h.AddrOfPinnedObject(), 0); }
            finally { h.Free(); }
        }

        private static bool WaitFence(IntPtr dev, IntPtr fence, IntPtr ev, ulong target, out int failHr, out string where)
        {
            failHr = 0; where = "";
            if (target != 0 && V<FenceCompletedDel>(fence, 8)(fence) < target)
            {
                int hr = V<FenceSetEvDel>(fence, 9)(fence, target, ev);
                if (hr < 0) { failHr = hr; where = "SetEventOnCompletion"; return false; }
                if (WaitForSingleObject(ev, FenceTimeoutMs) != 0)
                {
                    int rem = V<GetRemovedDel>(dev, 37)(dev);
                    failHr = rem != 0 ? rem : unchecked((int)0x800705B4);
                    where = rem != 0 ? "FenceWait(DeviceRemoved)" : "FenceWait(TimedOut)";
                    return false;
                }
            }
            int r = V<GetRemovedDel>(dev, 37)(dev);
            if (r != 0) { failHr = r; where = "GetDeviceRemovedReason"; return false; }
            return true;
        }

        private static IntPtr CreateRootSignature(IntPtr dev)
        {
            IntPtr m = Marshal.AllocHGlobal(512); Zero(m, 512);
            IntPtr sig = IntPtr.Zero, err = IntPtr.Zero;
            try
            {
                IntPtr ranges = IntPtr.Add(m, 256), samp = IntPtr.Add(m, 320);
                Ints(ranges, 0, 0 /*SRV*/, 1, 0, 0, 0);
                Ints(ranges, 20, 1 /*UAV*/, 1, 0, 0, 0);
                Ints(m, 0, 1); Ints(m, 8, 0, 0, 8);                                                // p0: 8 constants b0
                Ints(m, 32, 0); Ints(m, 40, 1); Marshal.WriteIntPtr(m, 48, ranges);                // p1: SRV table t0
                Ints(m, 64, 0); Ints(m, 72, 1); Marshal.WriteIntPtr(m, 80, IntPtr.Add(ranges, 20)); // p2: UAV table u0
                const int maxLod = 0x7F7FFFFF;
                Ints(samp, 0, 0x15 /*MIN_MAG_MIP_LINEAR*/, 3, 3, 3, 0, 1, 1, 0, 0, maxLod, 0, 0, 0);
                var rs = new D3D12_ROOT_SIGNATURE_DESC { NumParameters = 3, pParameters = m, NumStaticSamplers = 1, pStaticSamplers = samp };
                int hr = D3D12SerializeRootSignature(ref rs, 1, out sig, out err);
                if (hr < 0) throw new Exception("SerializeRS: " + (err != IntPtr.Zero ? Marshal.PtrToStringAnsi(V<BlobPtrDel>(err, 3)(err)) : hr.ToString("X8")));
                Guid iid = IID_ID3D12RootSignature; IntPtr rootSig;
                Ck(V<CreateRootSigDel>(dev, 16)(dev, 0, V<BlobPtrDel>(sig, 3)(sig), V<BlobSizeDel>(sig, 4)(sig), ref iid, out rootSig), "CreateRootSignature");
                return rootSig;
            }
            finally { Marshal.FreeHGlobal(m); Free(ref sig); Free(ref err); }
        }

        private static IntPtr CreateTex2D(IntPtr dev, uint w, uint h, uint fmt, uint samples, int flags, int state, IntPtr clr, string name)
        {
            var hp = new D3D12_HEAP_PROPERTIES { Type = D3D12_HEAP_TYPE_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC { Dimension = D3D12_RESOURCE_DIMENSION_TEX2D, Width = w, Height = h, DepthOrArraySize = 1, MipLevels = 1, Format = fmt, SampleDesc = new DXGI_SAMPLE_DESC { Count = samples }, Flags = flags };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            Ck(V<CreateResDel>(dev, 27)(dev, ref hp, 0, ref rd, state, clr, ref iid, out res), "CreateTex2D " + name);
            V<SetNameDel>(res, 6)(res, name);
            return res;
        }

        private static D3D12_DEPTH_STENCIL_DESC MakeDsDesc(int dsMode)
        {
            // 0=off, 1=stencil write (ALWAYS->REPLACE), 2=stencil EQUAL (KEEP), 3=stencil NOT_EQUAL (INCR_SAT)
            if (dsMode == 0) return new D3D12_DEPTH_STENCIL_DESC();
            var op = new D3D12_DEPTH_STENCILOP_DESC
            {
                StencilFailOp = 1 /*KEEP*/, StencilDepthFailOp = 1 /*KEEP*/,
                StencilPassOp = dsMode == 1 ? 3 /*REPLACE*/ : dsMode == 2 ? 1 /*KEEP*/ : 4 /*INCR_SAT*/,
                StencilFunc   = dsMode == 1 ? 8 /*ALWAYS*/  : dsMode == 2 ? 3 /*EQUAL*/ : 6 /*NOT_EQUAL*/
            };
            return new D3D12_DEPTH_STENCIL_DESC
            {
                DepthEnable = 1, DepthWriteMask = dsMode == 1 ? 1 : (dsMode == 2 ? 1 : 0),
                DepthFunc = dsMode == 2 ? 4 /*LESS_EQUAL*/ : 2 /*LESS*/,
                StencilEnable = 1, StencilReadMask = 0xFF, StencilWriteMask = 0xFF,
                FrontFace = op, BackFace = op
            };
        }

        private static IntPtr CreateGfxPso(IntPtr dev, IntPtr rootSig, byte[] vs, byte[] ps, uint samples, uint dsvFmt, int blendMode, int dsMode, int cullMode)
        {
            GCHandle hv = GCHandle.Alloc(vs, GCHandleType.Pinned), hp = GCHandle.Alloc(ps, GCHandleType.Pinned);
            try
            {
                var blend = new D3D12_BLEND_DESC { RenderTarget = new D3D12_RENDER_TARGET_BLEND_DESC[8] };
                if (blendMode == 0) blend.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC { BlendEnable = 0, RenderTargetWriteMask = 0xF };
                else if (blendMode == 1) blend.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC { BlendEnable = 1, SrcBlend = 5 /*SRC_ALPHA*/, DestBlend = 6 /*INV_SRC_ALPHA*/, BlendOp = 1, SrcBlendAlpha = 2, DestBlendAlpha = 1, BlendOpAlpha = 1, RenderTargetWriteMask = 0xF };
                else if (blendMode == 2) blend.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC { BlendEnable = 1, SrcBlend = 5, DestBlend = 2 /*ONE*/, BlendOp = 1, SrcBlendAlpha = 2, DestBlendAlpha = 1, BlendOpAlpha = 1, RenderTargetWriteMask = 0xF };
                else blend.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC { BlendEnable = 1, SrcBlend = 5, DestBlend = 2, BlendOp = 3 /*REV_SUB*/, SrcBlendAlpha = 2, DestBlendAlpha = 1, BlendOpAlpha = 1, RenderTargetWriteMask = 0xF };

                var rtvFormats = new uint[8]; rtvFormats[0] = FMT_RGBA8;
                var desc = new D3D12_GRAPHICS_PIPELINE_STATE_DESC
                {
                    pRootSignature = rootSig,
                    VS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hv.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)vs.Length },
                    PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hp.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)ps.Length },
                    BlendState = blend, SampleMask = 0xFFFFFFFF,
                    RasterizerState = new D3D12_RASTERIZER_DESC { FillMode = 3, CullMode = cullMode, DepthClipEnable = 1, MultisampleEnable = samples > 1 ? 1 : 0 },
                    DepthStencilState = MakeDsDesc(dsMode),
                    PrimitiveTopologyType = 3 /*TRIANGLE*/, NumRenderTargets = 1, RTVFormats = rtvFormats, DSVFormat = dsvFmt,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = samples }
                };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                Ck(V<CreateGfxPsoDel>(dev, 10)(dev, ref desc, ref iid, out pso), "CreateGfxPso");
                return pso;
            }
            finally { hv.Free(); hp.Free(); }
        }

        // Builds an SM 6.5 Mesh Shader PSO via ID3D12Device2::CreatePipelineState (vtable index 47) using an 8-byte aligned subobject stream.
        private static IntPtr CreateMeshPso(IntPtr dev, IntPtr rootSig, byte[] ms, byte[] ps)
        {
            GCHandle hm = GCHandle.Alloc(ms, GCHandleType.Pinned), hp = GCHandle.Alloc(ps, GCHandleType.Pinned);
            IntPtr stream = Marshal.AllocHGlobal(512); Zero(stream, 512);
            try
            {
                int off = 0;
                // 0: ROOT_SIGNATURE (align 8 -> 16 bytes)
                Marshal.WriteInt32(stream, off, 0); Marshal.WriteIntPtr(stream, off + 8, rootSig); off += 16;
                // 25: MS (D3D12_SHADER_BYTECODE, align 8 -> 24 bytes)
                Marshal.WriteInt32(stream, off, 25); Marshal.WriteIntPtr(stream, off + 8, hm.AddrOfPinnedObject()); Marshal.WriteInt64(stream, off + 16, ms.Length); off += 24;
                // 2: PS (D3D12_SHADER_BYTECODE, align 8 -> 24 bytes)
                Marshal.WriteInt32(stream, off, 2); Marshal.WriteIntPtr(stream, off + 8, hp.AddrOfPinnedObject()); Marshal.WriteInt64(stream, off + 16, ps.Length); off += 24;
                // 15: RENDER_TARGET_FORMATS (D3D12_RT_FORMAT_ARRAY: RTFormats[8], NumRenderTargets -> 4 + 36 = 40 bytes)
                Marshal.WriteInt32(stream, off, 15); Marshal.WriteInt32(stream, off + 4, (int)FMT_RGBA8); Marshal.WriteInt32(stream, off + 36, 1); off += 40;
                // 16: DEPTH_STENCIL_FORMAT (DXGI_FORMAT -> 4 + 4 = 8 bytes)
                Marshal.WriteInt32(stream, off, 16); Marshal.WriteInt32(stream, off + 4, (int)FMT_D24S8); off += 8;
                // 17: SAMPLE_DESC (Count=4, Quality=0 -> 4 + 8 = 12, pad to 16)
                Marshal.WriteInt32(stream, off, 17); Marshal.WriteInt32(stream, off + 4, 4); Marshal.WriteInt32(stream, off + 8, 0); off += 16;
                // 10: RASTERIZER (4 + 44 = 48 bytes)
                Marshal.WriteInt32(stream, off, 10);
                var rast = new D3D12_RASTERIZER_DESC { FillMode = 3, CullMode = 1, DepthClipEnable = 1, MultisampleEnable = 1 };
                Marshal.StructureToPtr(rast, IntPtr.Add(stream, off + 4), false); off += 48;
                // 11: DEPTH_STENCIL (4 + 52 = 56 bytes)
                Marshal.WriteInt32(stream, off, 11);
                var ds = MakeDsDesc(2); // stencil EQUAL, depth LESS_EQUAL
                Marshal.StructureToPtr(ds, IntPtr.Add(stream, off + 4), false); off += 56;

                var desc = new D3D12_PIPELINE_STATE_STREAM_DESC { SizeInBytes = (UIntPtr)off, pPipelineStateSubobjectStream = stream };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                Ck(V<CreateStreamPsoDel>(dev, 47)(dev, ref desc, ref iid, out pso), "CreateMeshPipelineState");
                return pso;
            }
            finally { Marshal.FreeHGlobal(stream); hm.Free(); hp.Free(); }
        }

        private static IntPtr CreateCsPso(IntPtr dev, IntPtr rootSig, byte[] cs)
        {
            GCHandle hc = GCHandle.Alloc(cs, GCHandleType.Pinned);
            try
            {
                var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = rootSig, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hc.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)cs.Length } };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                Ck(V<CreateCsPsoDel>(dev, 11)(dev, ref desc, ref iid, out pso), "CreateCsPso");
                return pso;
            }
            finally { hc.Free(); }
        }

        private static string ReadDebugMessages(IntPtr dev, out int errors)
        {
            errors = 0;
            Guid iid = new Guid("0742a90b-c387-483f-b946-30a7e4e61458"); IntPtr iq;
            if (V<QueryInterfaceDel>(dev, 0)(dev, ref iid, out iq) < 0) return "Debug layer: InfoQueue unavailable";
            var sb = new StringBuilder(); var seen = new HashSet<int>();
            ulong num = V<GetNumMsgsDel>(iq, 8)(iq);
            for (ulong i = 0; i < num; i++)
            {
                UIntPtr len = UIntPtr.Zero; V<GetMsgDel>(iq, 5)(iq, i, IntPtr.Zero, ref len);
                if (len == UIntPtr.Zero) continue;
                IntPtr m = Marshal.AllocHGlobal((int)len.ToUInt64());
                try
                {
                    if (V<GetMsgDel>(iq, 5)(iq, i, m, ref len) < 0) continue;
                    int sev = Marshal.ReadInt32(m, 4), id = Marshal.ReadInt32(m, 8);
                    if (sev > 2) continue;
                    if (sev < 2) errors++;
                    if (seen.Add(id)) sb.AppendLine(string.Format("  {0} #{1}: {2}", sev == 0 ? "CORRUPTION" : sev == 1 ? "ERROR" : "warning", id, Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(m, 16))));
                }
                finally { Marshal.FreeHGlobal(m); }
            }
            Free(ref iq);
            return "Debug layer: " + errors + " error(s)" + (sb.Length > 0 ? Environment.NewLine + sb : "");
        }
    }
}
