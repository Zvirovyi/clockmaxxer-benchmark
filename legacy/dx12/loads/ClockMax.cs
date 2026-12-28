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
    // ADL2 5ms telemetry reader (atiadlxx.dll)
    internal sealed class ClockMaxAdl : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr MallocCbDel(int size);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int ADL2_Main_Control_Create(MallocCbDel cb, int en, out IntPtr ctx);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int ADL2_Main_Control_Destroy(IntPtr ctx);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr ctx, out int n);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr ctx, IntPtr info, int sz);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int ADL2_New_QueryPMLogData_Get(IntPtr ctx, int idx, ref PmLogData data);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        private struct AdapterInfo
        {
            public int Size, AdapterIndex;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string UDID;
            public int BusNumber, DeviceNumber, FunctionNumber, VendorID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AdapterName, DisplayName;
            public int Present, Exist;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DriverPath, DriverPathExt, PNPString;
            public int OSDisplayIndex;
        }
        [StructLayout(LayoutKind.Sequential)] private struct SensorData { public int supported, value; }
        [StructLayout(LayoutKind.Sequential)] private struct PmLogData { public int size; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public SensorData[] sensors; }

        private static readonly MallocCbDel MallocCb = sz => Marshal.AllocHGlobal(sz);
        private IntPtr _ctx = IntPtr.Zero;
        private int _idx = 0;
        public bool Available { get; private set; }
        public string Name { get; private set; }

        public struct Sample
        {
            public double T; public string Phase;
            public int ClkMHz, Mv, PowerW, GfxPct, HotC, EdgeC;
        }

        public ClockMaxAdl()
        {
            Name = "Unknown";
            try
            {
                if (ADL2_Main_Control_Create(MallocCb, 1, out _ctx) != 0 || _ctx == IntPtr.Zero) return;
                int n;
                if (ADL2_Adapter_NumberOfAdapters_Get(_ctx, out n) == 0 && n > 0)
                {
                    int sz = Marshal.SizeOf(typeof(AdapterInfo));
                    IntPtr buf = Marshal.AllocHGlobal(sz * n);
                    try
                    {
                        if (ADL2_Adapter_AdapterInfo_Get(_ctx, buf, sz * n) == 0)
                        {
                            for (int i = 0; i < n; i++)
                            {
                                var info = (AdapterInfo)Marshal.PtrToStructure(IntPtr.Add(buf, i * sz), typeof(AdapterInfo));
                                if (info.Present != 0 && !string.IsNullOrEmpty(info.AdapterName)) { _idx = info.AdapterIndex; Name = info.AdapterName; break; }
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                Available = true;
            }
            catch { Available = false; }
        }

        public bool TryRead(double t, string phase, out Sample s)
        {
            s = new Sample { T = t, Phase = phase };
            if (!Available) return false;
            var pm = new PmLogData { sensors = new SensorData[256] };
            if (ADL2_New_QueryPMLogData_Get(_ctx, _idx, ref pm) != 0) return false;
            s.ClkMHz = pm.sensors[1].supported  != 0 ? pm.sensors[1].value  : 0;
            s.EdgeC  = pm.sensors[8].supported  != 0 ? pm.sensors[8].value  : 0;
            s.GfxPct = pm.sensors[19].supported != 0 ? pm.sensors[19].value : 0;
            s.Mv     = pm.sensors[21].supported != 0 ? pm.sensors[21].value : 0;
            s.HotC   = pm.sensors[27].supported != 0 ? pm.sensors[27].value : 0;
            if (pm.sensors[73].supported != 0 && pm.sensors[73].value > 0) s.PowerW = pm.sensors[73].value;
            else if (pm.sensors[23].supported != 0) s.PowerW = pm.sensors[23].value;
            return true;
        }

        public void Dispose() { if (_ctx != IntPtr.Zero) { try { ADL2_Main_Control_Destroy(_ctx); } catch { } _ctx = IntPtr.Zero; } }
    }

    // DXC SM 6.5 compiler wrapper (loads Steam's dxcompiler.dll + dxil.dll)
    internal static class ClockMaxDxc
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
            string[] argStrs = { "-T", target, "-E", entry, "-enable-16bit-types", "-O3" };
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
                    throw new Exception("DXC Error (" + entry + "): " + (blob != IntPtr.Zero ? Marshal.PtrToStringAnsi(V<GetBufPtrDel>(blob, 3)(blob)) : "unknown"));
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
    // ClockMax: Ultra-Low-Power Fmax Ceiling + Zero-Gap Full-Chip V-Droop Slam
    //   - Drives GFX clocks to the absolute stock V/F ceiling using 1-4 wave narrow
    //     scalar/SFU boost ramps (~55-85 W, 100% GFX activity), then transitions in
    //     the SAME command list (sub-microsecond, zero CPU bubble) to an all-CU
    //     dual-issue FP16 VOPD + LDS atomic + 4K 4x MSAA overdraw slam across
    //     DIRECT + HIGH-priority COMPUTE queues simultaneously.
    //   - Executes deterministic FP16 / LDS / Integer Hash canaries (poisoned before
    //     each check) right inside the V-droop impact window to catch silent bit flips.
    //   - 4 phases: Ceiling-1CU, Micro-Hammer (20-50 Hz), DeepIdle-Boost-Slam, Sustained-Fmax.
    // Exit codes: 0 ok, 1 error/debug-layer, 2 device removed, 3 corruption, 4 fence timeout.
    // =========================================================================
    public static class ClockMax
    {
        private static readonly Guid IID_IDXGIFactory4          = new Guid("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
        private static readonly Guid IID_ID3D12Device           = new Guid("189819f1-1db6-4b57-be54-1821339b85f7");
        private static readonly Guid IID_ID3D12CommandQueue     = new Guid("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        private static readonly Guid IID_ID3D12CommandAllocator = new Guid("6102dee4-af59-4b09-b999-b44d73f09b24");
        private static readonly Guid IID_ID3D12GraphicsCmdList  = new Guid("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
        private static readonly Guid IID_ID3D12RootSignature    = new Guid("c54a6b66-72df-4ee8-8be5-a946a1429214");
        private static readonly Guid IID_ID3D12PipelineState    = new Guid("765a30f3-f624-4c6f-a828-ace948622445");
        private static readonly Guid IID_ID3D12Resource         = new Guid("696442be-a72e-4059-bc79-5b5c98040fad");
        private static readonly Guid IID_ID3D12Fence            = new Guid("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
        private static readonly Guid IID_ID3D12DescriptorHeap   = new Guid("8efb471d-616c-4f49-90f7-127bb763fa51");

        private const int D3D_FEATURE_LEVEL_12_1 = 0xc100;
        private const int QUEUE_DIRECT  = 0;
        private const int QUEUE_COMPUTE = 2;
        private const int PRIORITY_HIGH = 100;
        private const int HEAP_DEFAULT  = 1;
        private const int HEAP_READBACK = 3;
        private const int RES_DIM_BUFFER = 1;
        private const int RES_DIM_TEX2D  = 3;
        private const int LAYOUT_ROW_MAJOR = 1;
        private const int FLAG_RT  = 0x1;
        private const int FLAG_UAV = 0x4;
        private const int STATE_COMMON    = 0x0;
        private const int STATE_RT        = 0x4;
        private const int STATE_COPY_DEST = 0x400;
        private const uint FMT_RGBA8 = 28;
        private const uint W = 3840, H = 2160;
        private const uint SectionUints = 65536;
        private const uint BlockUints   = SectionUints * 3; // FP16, LDS, Hash
        private const uint CounterOff   = BlockUints * 2;   // [0]=golden, [1]=working, [2]=counters
        private const uint CheckBufUints = CounterOff + 1024;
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
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_CONSTANTS { public uint ShaderRegister, RegisterSpace, Num32BitValues; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_DESCRIPTOR { public uint ShaderRegister, RegisterSpace; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_ROOT_PARAMETER { [FieldOffset(0)] public int ParameterType; [FieldOffset(8)] public D3D12_ROOT_CONSTANTS Constants; [FieldOffset(8)] public D3D12_ROOT_DESCRIPTOR Descriptor; [FieldOffset(24)] public int ShaderVisibility; }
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
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_HEAP_PROPERTIES { public int Type, CPUPageProperty, MemoryPoolPreference; public uint CreationNodeMask, VisibleNodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_DESC { public int Dimension; public ulong Alignment, Width; public uint Height; public ushort DepthOrArraySize, MipLevels; public uint Format; public DXGI_SAMPLE_DESC SampleDesc; public int Layout, Flags; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_RESOURCE_BARRIER { [FieldOffset(0)] public int Type; [FieldOffset(4)] public int Flags; [FieldOffset(8)] public IntPtr UavResource; }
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
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateListDel(IntPtr d, uint mask, int type, IntPtr alloc, IntPtr pso, ref Guid iid, out IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateHeapDel(IntPtr d, ref D3D12_DESCRIPTOR_HEAP_DESC desc, ref Guid iid, out IntPtr heap);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRootSigDel(IntPtr d, uint mask, IntPtr blob, UIntPtr len, ref Guid iid, out IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ViewDel(IntPtr d, IntPtr res, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dst);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateResDel(IntPtr d, ref D3D12_HEAP_PROPERTIES hp, int hf, ref D3D12_RESOURCE_DESC rd, int st, IntPtr clr, ref Guid iid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFenceDel(IntPtr d, ulong init, int fl, ref Guid iid, out IntPtr f);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetRemovedDel(IntPtr d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetCpuHandleDel(IntPtr h, out D3D12_CPU_DESCRIPTOR_HANDLE handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ExecDel(IntPtr q, uint n, [In] IntPtr[] lists);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SignalDel(IntPtr q, IntPtr f, ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueueWaitDel(IntPtr q, IntPtr f, ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Hr0Del(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListResetDel(IntPtr l, IntPtr a, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DrawDel(IntPtr l, uint vpi, uint ic, uint sv, uint si);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr l, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyBufRegDel(IntPtr l, IntPtr dst, ulong dOff, IntPtr src, ulong sOff, ulong bytes);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void TopoDel(IntPtr l, int t);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VpDel(IntPtr l, uint n, [In] D3D12_VIEWPORT[] v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ScDel(IntPtr l, uint n, [In] D3D12_RECT[] r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetPsoDel(IntPtr l, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void BarrierDel(IntPtr l, uint n, ref D3D12_RESOURCE_BARRIER b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootSigDel(IntPtr l, IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetConstsDel(IntPtr l, uint idx, uint num, IntPtr data, uint off);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootUavDel(IntPtr l, uint idx, ulong va);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OmTargetsDel(IntPtr l, uint n, [In] D3D12_CPU_DESCRIPTOR_HANDLE[] rtvs, int single, IntPtr dsv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ResMapDel(IntPtr r, uint sub, IntPtr range, out IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResUnmapDel(IntPtr r, uint sub, IntPtr range);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetVaDel(IntPtr r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong FenceCompletedDel(IntPtr f);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FenceSetEvDel(IntPtr f, ulong v, IntPtr ev);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetNumMsgsDel(IntPtr iq);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetMsgDel(IntPtr iq, ulong i, IntPtr m, ref UIntPtr len);

        private static T V<T>(IntPtr o, int idx) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), idx * IntPtr.Size), typeof(T)) as T; }
        private static void Free(ref IntPtr p) { if (p != IntPtr.Zero) { V<ReleaseDel>(p, 2)(p); p = IntPtr.Zero; } }
        private static void Ck(int hr, string where) { if (hr < 0) throw new COMException(where + " failed: 0x" + hr.ToString("X8"), hr); }
        private static void UavBar(IntPtr l, IntPtr res) { var b = new D3D12_RESOURCE_BARRIER { Type = 2, UavResource = res }; V<BarrierDel>(l, 26)(l, 1, ref b); }

        // ---- HLSL shaders (SM 6.5) ------------------------------------------------------------------
        // 1) Ultra-low-power Fmax boost ramp: 1-4 waves active -> ~55-85 W, 100% GFX busy -> SMU hits absolute Fmax ceiling
        private const string BoostRampHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mask; uint dstOff; };
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ seed;
    float f = (float)(h & 1023u) * 0.001f + 0.75f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        h = h * 1664525u + 1013904223u;
        f = f * 0.9997f + (float)(h & 255u) * 0.00001f;
        if ((i & 7u) == 0u) f = rsqrt(abs(f) + 0.25f);
    }
    if (id.x == 0u) outBuf[seed & mask] = asuint(f) ^ h;
}";

        // 2) Full-chip dual-issue FP16 VOPD + SFU + memory switching slam (max dI/dt current step across all CUs)
        private const string SlamFp16Hlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mask; uint dstOff; };
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = id.x & mask;
    float16_t4 a = float16_t4(1.011h, 0.989h, 1.019h, 0.981h) + (float16_t)((seed & 15u) * 0.001f);
    float16_t4 b = float16_t4(0.983h, 1.017h, 0.991h, 1.009h);
    float16_t4 c = float16_t4(0.13h, 0.27h, 0.41h, 0.59h), d = float16_t4(0.61h, 0.73h, 0.83h, 0.97h);
    float f = (float)(id.x & 511u) * 0.013f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        c = mad(c, a, d * 0.015h); d = mad(d, b, -c * 0.015h);
        c = mad(c, b, a * 0.011h); d = mad(d, a, -b * 0.011h);
        float s, cs; sincos(f + (float)i * 0.19f, s, cs);
        c = frac(abs(c)) + float16_t4((float16_t)s, (float16_t)cs, (float16_t)(-s), (float16_t)(-cs)) * 0.12h;
        d = rsqrt(abs(d * d) + (float16_t4)0.25h);
    }
    uint packed = (asuint((float)c.x) ^ asuint((float)c.y)) + (asuint((float)d.z) ^ asuint((float)d.w));
    outBuf[dstOff + idx] = packed;
}";

        // 3) Full-chip LDS atomic + Wave32 barrier slam (deterministic when run with fixed seed/iters)
        private const string SlamLdsHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mask; uint dstOff; };
RWStructuredBuffer<uint> outBuf : register(u0);
groupshared uint lds[256];
[numthreads(64, 1, 1)]
void CSMain(uint3 tid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID)
{
    uint lid = gtid.x;
    lds[lid] = tid.x ^ seed; lds[lid + 64] = (tid.x * 1664525u) ^ seed;
    lds[lid + 128] = 0; lds[lid + 192] = 0;
    GroupMemoryBarrierWithGroupSync();
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        InterlockedAdd(lds[128u + ((lid * 3u + i) & 127u)], lds[(lid * 7u + i * 5u) & 127u] ^ i);
        GroupMemoryBarrierWithGroupSync();
    }
    outBuf[dstOff + (tid.x & mask)] = lds[128u + lid] ^ (lds[192u + lid] * 31u);
}";

        // 4) Deterministic Integer Hash ALU canary
        private const string CheckHashHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mask; uint dstOff; };
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ seed;
    uint h2 = (id.x * 2654435761u) ^ (seed * 374761393u);
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
        h = (h >> 22u) ^ h;
        h2 = ((h2 << 13u) ^ h2); h2 = ((h2 >> 17u) ^ h2); h2 = ((h2 << 5u) ^ h2) ^ h;
    }
    outBuf[dstOff + (id.x & mask)] = h ^ h2;
}";

        // 5) Poison + Compare shaders for corruption check
        private const string PoisonHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mask; uint dstOff; };
RWStructuredBuffer<uint> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID) { buf[dstOff + id.x] = 0xBAD0BEEFu ^ id.x; }";

        private const string CompareHlsl = @"
cbuffer P : register(b0) { uint srcOff; uint refOff; uint cntOff; uint pad; };
RWStructuredBuffer<uint> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (buf[srcOff + id.x] != buf[refOff + id.x]) InterlockedAdd(buf[cntOff + (id.x >> 16)], 1u);
}";

        // 6) Dense 4K 4x MSAA raster overdraw burst (simultaneous ROP + TMU + VALU switching spike)
        private const string SlamGfxHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mask; uint dstOff; };
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VSOut VSMain(uint vid : SV_VertexID)
{
    uint c = vid % 6u;
    float2 p = (c == 0u) ? float2(-1, -1) : (c == 1u || c == 3u) ? float2(1, -1) : (c == 2u || c == 5u) ? float2(-1, 1) : float2(1, 1);
    VSOut o; o.pos = float4(p, 0.5f, 1.0f); o.uv = p * 0.5f + 0.5f; return o;
}
float4 PSMain(VSOut i) : SV_Target
{
    float2 p = i.uv * 11.0f + float2((seed & 255u) * 0.01f, ((seed >> 8u) & 255u) * 0.01f);
    float3 acc = float3(0.1f, 0.2f, 0.3f);
    [loop]
    for (uint k = 0; k < iters; k++)
    {
        float s, c; sincos(p.x + (float)k * 0.37f, s, c);
        acc = frac(abs(acc * 1.13f + float3(s * c, s * s, c * c) * 0.25f));
    }
    return float4(acc, 0.12f);
}";

        public static int Run(double seconds, int parentPid, string dir, bool debugLayer)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            IntPtr fac = IntPtr.Zero, adapter = IntPtr.Zero, dev = IntPtr.Zero;
            IntPtr qDirect = IntPtr.Zero, qAsync = IntPtr.Zero, fDirect = IntPtr.Zero, fAsync = IntPtr.Zero, evD = IntPtr.Zero, evA = IntPtr.Zero;
            IntPtr aD = IntPtr.Zero, lD = IntPtr.Zero, aSlam = IntPtr.Zero, lSlam = IntPtr.Zero, aA = IntPtr.Zero, lA = IntPtr.Zero;
            IntPtr rootSig = IntPtr.Zero, rtvHeap = IntPtr.Zero, msaaRt = IntPtr.Zero;
            IntPtr slamBufD = IntPtr.Zero, slamBufA = IntPtr.Zero, checkBuf = IntPtr.Zero, readbackBuf = IntPtr.Zero;
            IntPtr psoBoost = IntPtr.Zero, psoFp16 = IntPtr.Zero, psoLds = IntPtr.Zero, psoHash = IntPtr.Zero, psoPoison = IntPtr.Zero, psoCompare = IntPtr.Zero, psoGfx = IntPtr.Zero;
            ulong fvD = 0, fvA = 0;
            string adapterDesc = "";

            var samples = new List<ClockMaxAdl.Sample>();
            object sampleLock = new object();
            string currentPhase = "Setup";
            int stopAdl = 0;
            var sw = Stopwatch.StartNew();
            Thread adlThread = null;
            ClockMaxAdl adl = null;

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

                Guid iidFac = IID_IDXGIFactory4, iidDev = IID_ID3D12Device;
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
                Ck(D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_12_1, ref iidDev, out dev), "D3D12CreateDevice");

                Guid iidQ = IID_ID3D12CommandQueue, iidF = IID_ID3D12Fence, iidA = IID_ID3D12CommandAllocator, iidL = IID_ID3D12GraphicsCmdList;
                var qdD = new D3D12_COMMAND_QUEUE_DESC { Type = QUEUE_DIRECT, Priority = 0 };
                var qdA = new D3D12_COMMAND_QUEUE_DESC { Type = QUEUE_COMPUTE, Priority = PRIORITY_HIGH };
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdD, ref iidQ, out qDirect), "CreateDirectQueue");
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdA, ref iidQ, out qAsync), "CreateAsyncHighQueue");
                V<SetNameDel>(qDirect, 6)(qDirect, "ClockMaxDirect");
                V<SetNameDel>(qAsync, 6)(qAsync, "ClockMaxAsyncHigh");
                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fDirect), "CreateDirectFence");
                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fAsync), "CreateAsyncFence");
                evD = CreateEvent(IntPtr.Zero, false, false, null);
                evA = CreateEvent(IntPtr.Zero, false, false, null);

                Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_DIRECT, ref iidA, out aD), "CreateAllocD");
                Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_DIRECT, aD, IntPtr.Zero, ref iidL, out lD), "CreateListD");
                Ck(V<Hr0Del>(lD, 9)(lD), "CloseD");
                Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_DIRECT, ref iidA, out aSlam), "CreateAllocSlam");
                Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_DIRECT, aSlam, IntPtr.Zero, ref iidL, out lSlam), "CreateListSlam");
                Ck(V<Hr0Del>(lSlam, 9)(lSlam), "CloseSlam");
                Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_COMPUTE, ref iidA, out aA), "CreateAllocA");
                Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_COMPUTE, aA, IntPtr.Zero, ref iidL, out lA), "CreateListA");
                Ck(V<Hr0Del>(lA, 9)(lA), "CloseA");

                // Separate slam scratch buffers for DIRECT and ASYNC so there is zero cross-queue write hazard
                slamBufD    = CreateBuffer(dev, 32UL * 1024 * 1024, HEAP_DEFAULT, FLAG_UAV, STATE_COMMON, "ClockMaxSlamBufD");
                slamBufA    = CreateBuffer(dev, 32UL * 1024 * 1024, HEAP_DEFAULT, FLAG_UAV, STATE_COMMON, "ClockMaxSlamBufA");
                checkBuf    = CreateBuffer(dev, CheckBufUints * 4UL, HEAP_DEFAULT, FLAG_UAV, STATE_COMMON, "ClockMaxCheckBuf");
                readbackBuf = CreateBuffer(dev, 1024, HEAP_READBACK, 0, STATE_COPY_DEST, "ClockMaxReadback");
                ulong vaSlamD = V<GetVaDel>(slamBufD, 11)(slamBufD);
                ulong vaSlamA = V<GetVaDel>(slamBufA, 11)(slamBufA);
                ulong vaCheck = V<GetVaDel>(checkBuf, 11)(checkBuf);

                // 4K 4x MSAA RT for dense ROP/TMU/VALU overdraw burst
                msaaRt = CreateMsaaTex(dev, W, H, "ClockMaxMsaa4K");
                Guid iidH = IID_ID3D12DescriptorHeap;
                var hd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 2, NumDescriptors = 1 };
                Ck(V<CreateHeapDel>(dev, 14)(dev, ref hd, ref iidH, out rtvHeap), "CreateRtvHeap");
                D3D12_CPU_DESCRIPTOR_HANDLE rtvHandle; V<GetCpuHandleDel>(rtvHeap, 9)(rtvHeap, out rtvHandle);
                V<ViewDel>(dev, 20)(dev, msaaRt, IntPtr.Zero, rtvHandle);

                // Root sig: p0 = 4 constants b0, p1 = Root UAV u0
                rootSig    = CreateRootSig(dev);
                psoBoost   = CreateCsPso(dev, rootSig, ClockMaxDxc.Compile(BoostRampHlsl, "CSMain", "cs_6_5"));
                psoFp16    = CreateCsPso(dev, rootSig, ClockMaxDxc.Compile(SlamFp16Hlsl,  "CSMain", "cs_6_5"));
                psoLds     = CreateCsPso(dev, rootSig, ClockMaxDxc.Compile(SlamLdsHlsl,   "CSMain", "cs_6_5"));
                psoHash    = CreateCsPso(dev, rootSig, ClockMaxDxc.Compile(CheckHashHlsl, "CSMain", "cs_6_5"));
                psoPoison  = CreateCsPso(dev, rootSig, ClockMaxDxc.Compile(PoisonHlsl,    "CSMain", "cs_6_5"));
                psoCompare = CreateCsPso(dev, rootSig, ClockMaxDxc.Compile(CompareHlsl,   "CSMain", "cs_6_5"));
                psoGfx     = CreateGfxPso(dev, rootSig, ClockMaxDxc.Compile(SlamGfxHlsl, "VSMain", "vs_6_5"), ClockMaxDxc.Compile(SlamGfxHlsl, "PSMain", "ps_6_5"));

                // Build calm idle golden reference in checkBuf[0..BlockUints-1] and verify against working block
                int failHr = 0; string failWhere = "";
                Ck(V<Hr0Del>(aD, 8)(aD), "RefAllocReset");
                Ck(V<ListResetDel>(lD, 10)(lD, aD, IntPtr.Zero), "RefListReset");
                V<SetRootSigDel>(lD, 29)(lD, rootSig);
                V<SetRootUavDel>(lD, 41)(lD, 1, vaCheck);
                RecordCanaries(lD, psoFp16, psoLds, psoHash, 0);
                UavBar(lD, checkBuf);
                RecordCanaries(lD, psoFp16, psoLds, psoHash, BlockUints);
                UavBar(lD, checkBuf);
                SetConsts(lD, false, BlockUints, 0, CounterOff, 0);
                V<SetPsoDel>(lD, 25)(lD, psoCompare);
                V<DispatchDel>(lD, 14)(lD, BlockUints / 64, 1, 1);
                Ck(V<Hr0Del>(lD, 9)(lD), "RefClose");
                V<ExecDel>(qDirect, 10)(qDirect, 1, new[] { lD });
                fvD++;
                Ck(V<SignalDel>(qDirect, 14)(qDirect, fDirect, fvD), "RefSignal");
                if (!WaitFence(dev, fDirect, evD, fvD, out failHr, out failWhere)) throw new COMException(failWhere, failHr);

                uint[] initErr = ReadCounters(dev, qDirect, aD, lD, fDirect, evD, ref fvD, checkBuf, readbackBuf, out failHr, out failWhere);
                if (failHr != 0) throw new COMException(failWhere, failHr);
                if (initErr[0] + initErr[1] + initErr[2] != 0) throw new Exception("Golden reference self-check failed while idle!");

                // Start 5ms ADL2 telemetry sampler
                adl = new ClockMaxAdl();
                adlThread = new Thread(() =>
                {
                    while (Volatile.Read(ref stopAdl) == 0)
                    {
                        ClockMaxAdl.Sample sp;
                        bool ok = false;
                        try { ok = adl.TryRead(sw.Elapsed.TotalSeconds, currentPhase, out sp); } catch { break; }
                        if (ok) { lock (sampleLock) samples.Add(sp); }
                        Thread.Sleep(5);
                    }
                }) { IsBackground = true };
                adlThread.Start();

                Console.WriteLine(string.Format("ClockMax running on {0} | ADL2={1} | 4 ceiling/V-droop phases ({2:F0}s){3}",
                    adapterDesc, adl.Available ? "ON" : "OFF", seconds, debugLayer ? " | DebugLayer ON" : ""));

                Process parent = null;
                if (parentPid != 0) { try { parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { return 0; } }

                var rng = new Random(9070);
                string[] phases = { "Ceiling-1CU", "Micro-Hammer", "Idle-Boost-Slam", "Sustained-Fmax" };
                double phaseDur = seconds / phases.Length;
                var vpArr = new[] { new D3D12_VIEWPORT { Width = W, Height = H, MaxDepth = 1 } };
                var scArr = new[] { new D3D12_RECT { right = (int)W, bottom = (int)H } };
                var rtvArr = new[] { rtvHandle };
                uint seed = 1;
                long slamCount = 0, checksRun = 0;

                for (int pi = 0; pi < phases.Length && failHr == 0 && (parent == null || !parent.HasExited); pi++)
                {
                    currentPhase = phases[pi];
                    double pEnd = Math.Min(seconds, (pi + 1) * phaseDur);
                    int pSlams = 0;
                    int clkAtImpactSum = 0, clkAtImpactMax = 0, hits3300 = 0, hits3350 = 0;

                    while (sw.Elapsed.TotalSeconds < pEnd && failHr == 0 && (parent == null || !parent.HasExited))
                    {
                        // Phase 3: deep idle drop so Vcore collapses before rocket boost + slam
                        if (pi == 2) Thread.Sleep(rng.Next(45, 95));

                        // 1) Continuous zero-bubble Fmax Boost Ramp inside ONE command list (1-4 CUs only, ~90-105 W -> SMU pins at Fmax!)
                        int rampDispatches = pi == 0 ? rng.Next(4, 9) : pi == 1 ? rng.Next(1, 3) : pi == 2 ? rng.Next(5, 9) : rng.Next(6, 12);
                        uint tgBoost = pi == 3 ? (uint)(1 << rng.Next(0, 2)) : 1u; // 1 CU (or 2 CUs in Sustained-Fmax) for lowest power / highest clock
                        uint boostIters = debugLayer ? 600000u : 2200000u; // ~15-20 ms per bounded dispatch at 3.33 GHz (60-180 ms smooth ramp!)

                        int hr = V<Hr0Del>(aD, 8)(aD); if (hr < 0) { failHr = hr; failWhere = "BoostAllocReset"; break; }
                        hr = V<ListResetDel>(lD, 10)(lD, aD, IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "BoostListReset"; break; }
                        V<SetRootSigDel>(lD, 29)(lD, rootSig);
                        V<SetRootUavDel>(lD, 41)(lD, 1, vaSlamD);
                        V<SetPsoDel>(lD, 25)(lD, psoBoost);
                        for (int rc = 0; rc < rampDispatches; rc++)
                        {
                            SetConsts(lD, false, boostIters, seed++, 1023u, 0);
                            V<DispatchDel>(lD, 14)(lD, tgBoost, 1, 1);
                            UavBar(lD, slamBufD);
                        }

                        bool doSlam = (pi != 3);
                        bool doSustainedCheck = (pi == 3);

                        if (doSustainedCheck)
                        {
                            V<SetRootUavDel>(lD, 41)(lD, 1, vaCheck);
                            V<SetPsoDel>(lD, 25)(lD, psoPoison);
                            SetConsts(lD, false, 0, seed, 0, BlockUints);
                            V<DispatchDel>(lD, 14)(lD, BlockUints / 64, 1, 1);
                            UavBar(lD, checkBuf);
                            RecordCanaries(lD, psoFp16, psoLds, psoHash, BlockUints);
                            UavBar(lD, checkBuf);
                            SetConsts(lD, false, BlockUints, 0, CounterOff, 0);
                            V<SetPsoDel>(lD, 25)(lD, psoCompare);
                            V<DispatchDel>(lD, 14)(lD, BlockUints / 64, 1, 1);
                            checksRun++;
                        }

                        hr = V<Hr0Del>(lD, 9)(lD); if (hr < 0) { failHr = hr; failWhere = "DirectClose"; break; }

                        if (doSlam)
                        {
                            // Record full-chip DIRECT slam + HIGH-priority ASYNC slam BEFORE submitting boost ramp
                            // so BOTH fire at the exact microsecond the 1-CU boost ramp finishes (zero CPU bubble!)
                            hr = V<Hr0Del>(aSlam, 8)(aSlam); if (hr < 0) { failHr = hr; failWhere = "SlamAllocReset"; break; }
                            hr = V<ListResetDel>(lSlam, 10)(lSlam, aSlam, IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "SlamListReset"; break; }
                            V<SetRootSigDel>(lSlam, 29)(lSlam, rootSig);
                            V<SetRootUavDel>(lSlam, 41)(lSlam, 1, vaCheck);
                            V<SetPsoDel>(lSlam, 25)(lSlam, psoPoison);
                            SetConsts(lSlam, false, 0, seed, 0, BlockUints);
                            V<DispatchDel>(lSlam, 14)(lSlam, BlockUints / 64, 1, 1);
                            UavBar(lSlam, checkBuf);

                            // A) All-CU FP16 VOPD + SFU slam into slamBufD
                            V<SetRootUavDel>(lSlam, 41)(lSlam, 1, vaSlamD);
                            V<SetPsoDel>(lSlam, 25)(lSlam, psoFp16);
                            uint slamIters = debugLayer ? 64u : (pi == 1 ? 160u : 384u);
                            SetConsts(lSlam, false, slamIters, seed++, 262143u, 0);
                            V<DispatchDel>(lSlam, 14)(lSlam, debugLayer ? 2048u : 8192u, 1, 1);

                            // B) Dense 4K 4x MSAA full-screen overdraw burst (16 overlapping full-screen quads)
                            V<SetRootSigDel>(lSlam, 30)(lSlam, rootSig);
                            V<SetPsoDel>(lSlam, 25)(lSlam, psoGfx);
                            V<VpDel>(lSlam, 21)(lSlam, 1, vpArr);
                            V<ScDel>(lSlam, 22)(lSlam, 1, scArr);
                            V<TopoDel>(lSlam, 20)(lSlam, 4);
                            V<OmTargetsDel>(lSlam, 46)(lSlam, 1, rtvArr, 0, IntPtr.Zero);
                            SetConsts(lSlam, true, debugLayer ? 12u : 48u, seed++, 0, 0);
                            V<DrawDel>(lSlam, 12)(lSlam, 6 * 16, 1, 0, 0);

                            // C) Deterministic FP16 + LDS + Hash canaries executing RIGHT IN THE V-DROOP WINDOW
                            V<SetRootSigDel>(lSlam, 29)(lSlam, rootSig);
                            V<SetRootUavDel>(lSlam, 41)(lSlam, 1, vaCheck);
                            RecordCanaries(lSlam, psoFp16, psoLds, psoHash, BlockUints);
                            UavBar(lSlam, checkBuf);
                            SetConsts(lSlam, false, BlockUints, 0, CounterOff, 0);
                            V<SetPsoDel>(lSlam, 25)(lSlam, psoCompare);
                            V<DispatchDel>(lSlam, 14)(lSlam, BlockUints / 64, 1, 1);
                            checksRun++;
                            hr = V<Hr0Del>(lSlam, 9)(lSlam); if (hr < 0) { failHr = hr; failWhere = "SlamClose"; break; }

                            // Simultaneous HIGH-priority ASYNC COMPUTE LDS + FP16 slam (own slamBufA -> zero cross-queue hazard!)
                            hr = V<Hr0Del>(aA, 8)(aA); if (hr < 0) { failHr = hr; failWhere = "AsyncAllocReset"; break; }
                            hr = V<ListResetDel>(lA, 10)(lA, aA, IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "AsyncListReset"; break; }
                            V<SetRootSigDel>(lA, 29)(lA, rootSig);
                            V<SetRootUavDel>(lA, 41)(lA, 1, vaSlamA);
                            V<SetPsoDel>(lA, 25)(lA, psoLds);
                            SetConsts(lA, false, debugLayer ? 32u : 160u, seed++, 262143u, 0);
                            V<DispatchDel>(lA, 14)(lA, debugLayer ? 1024u : 4096u, 1, 1);
                            UavBar(lA, slamBufA);
                            V<SetPsoDel>(lA, 25)(lA, psoFp16);
                            SetConsts(lA, false, debugLayer ? 48u : 256u, seed++, 262143u, 0);
                            V<DispatchDel>(lA, 14)(lA, debugLayer ? 1024u : 4096u, 1, 1);
                            hr = V<Hr0Del>(lA, 9)(lA); if (hr < 0) { failHr = hr; failWhere = "AsyncClose"; break; }

                            // 1) Submit continuous 1-CU boost ramp & signal fvBoostEnd
                            V<ExecDel>(qDirect, 10)(qDirect, 1, new[] { lD });
                            fvD++;
                            ulong fvBoostEnd = fvD;
                            hr = V<SignalDel>(qDirect, 14)(qDirect, fDirect, fvBoostEnd); if (hr < 0) { failHr = hr; failWhere = "BoostSignal"; break; }

                            // 2) Immediately queue DIRECT slam right behind boost AND release HIGH-priority ASYNC slam on fvBoostEnd!
                            V<ExecDel>(qDirect, 10)(qDirect, 1, new[] { lSlam });
                            fvD++;
                            hr = V<SignalDel>(qDirect, 14)(qDirect, fDirect, fvD); if (hr < 0) { failHr = hr; failWhere = "SlamSignal"; break; }

                            hr = V<QueueWaitDel>(qAsync, 15)(qAsync, fDirect, fvBoostEnd); if (hr < 0) { failHr = hr; failWhere = "AsyncWaitBoost"; break; }
                            V<ExecDel>(qAsync, 10)(qAsync, 1, new[] { lA });
                            fvA++;
                            hr = V<SignalDel>(qAsync, 14)(qAsync, fAsync, fvA); if (hr < 0) { failHr = hr; failWhere = "AsyncSignal"; break; }

                            // Wait for boost to finish so we sample instantaneous clock right at impact!
                            if (!WaitFence(dev, fDirect, evD, fvBoostEnd, out failHr, out failWhere)) break;
                            int curClk = 0;
                            lock (sampleLock) if (samples.Count > 0) curClk = samples[samples.Count - 1].ClkMHz;
                            clkAtImpactSum += curClk; clkAtImpactMax = Math.Max(clkAtImpactMax, curClk);
                            if (curClk >= 3300) hits3300++;
                            if (curClk >= 3350) hits3350++;
                            pSlams++; slamCount++;

                            if (!WaitFence(dev, fDirect, evD, fvD, out failHr, out failWhere)) break;
                            if (!WaitFence(dev, fAsync, evA, fvA, out failHr, out failWhere)) break;
                        }
                        else
                        {
                            V<ExecDel>(qDirect, 10)(qDirect, 1, new[] { lD });
                            fvD++;
                            hr = V<SignalDel>(qDirect, 14)(qDirect, fDirect, fvD); if (hr < 0) { failHr = hr; failWhere = "DirectSignal"; break; }
                            if (!WaitFence(dev, fDirect, evD, fvD, out failHr, out failWhere)) break;
                        }
                    }

                    if (pSlams > 0)
                        Console.WriteLine(string.Format("  {0,-16}: {1} slams | impact clk avg {2:F0} / max {3} MHz | >=3300: {4}, >=3350: {5}",
                            currentPhase, pSlams, clkAtImpactSum / (double)pSlams, clkAtImpactMax, hits3300, hits3350));
                }

                // Read final mismatch counters
                uint[] errs = new uint[3];
                if (failHr == 0)
                    errs = ReadCounters(dev, qDirect, aD, lD, fDirect, evD, ref fvD, checkBuf, readbackBuf, out failHr, out failWhere);

                Volatile.Write(ref stopAdl, 1);
                if (adlThread != null) adlThread.Join(2000);

                int dbgErrs = 0; string dbgLog = "";
                if (debugLayer) dbgLog = ReadDebugMessages(dev, out dbgErrs);
                int removed = dev != IntPtr.Zero ? V<GetRemovedDel>(dev, 37)(dev) : 0;
                uint totalCorrupt = errs[0] + errs[1] + errs[2];

                int exitCode; string verdict;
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
                else if (totalCorrupt > 0)
                {
                    verdict = string.Format("CORRUPTION: FP16={0}, LDS={1}, Hash={2}", errs[0], errs[1], errs[2]);
                    exitCode = 3;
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

                string summary = BuildTelemetrySummary(samples);
                Console.WriteLine(summary);
                Console.WriteLine(string.Format("ClockMax RESULT: {0} ({1} slams, {2} checks, mismatches FP16={3} LDS={4} Hash={5})",
                    verdict, slamCount, checksRun, errs[0], errs[1], errs[2]));
                if (dbgLog.Length > 0) Console.WriteLine(dbgLog);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    string rep = Path.Combine(dir, string.Format("clockmax_{0:yyyyMMdd_HHmmss}_report.txt", DateTime.Now));
                    File.WriteAllText(rep, "Verdict: " + verdict + Environment.NewLine +
                        string.Format("Slams: {0}, Checks: {1}, Mismatches: FP16={2} LDS={3} Hash={4}", slamCount, checksRun, errs[0], errs[1], errs[2]) + Environment.NewLine +
                        summary + Environment.NewLine + dbgLog, Encoding.UTF8);
                    Console.WriteLine("Report: " + rep);
                }
                return exitCode;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref stopAdl, 1);
                if (adlThread != null) adlThread.Join(1000);
                int rem = dev != IntPtr.Zero ? V<GetRemovedDel>(dev, 37)(dev) : 0;
                Console.WriteLine("ClockMax FAILED: " + ex.Message + (rem != 0 ? " (DeviceRemoved 0x" + rem.ToString("X8") + ")" : ""));
                return (rem != 0 && rem != DXGI_ERROR_INVALID_CALL) ? 2 : 1;
            }
            finally
            {
                Volatile.Write(ref stopAdl, 1);
                if (adl != null) adl.Dispose();
                if (evD != IntPtr.Zero) CloseHandle(evD);
                if (evA != IntPtr.Zero) CloseHandle(evA);
                if (dev != IntPtr.Zero && V<GetRemovedDel>(dev, 37)(dev) == 0)
                {
                    Free(ref psoGfx); Free(ref psoCompare); Free(ref psoPoison); Free(ref psoHash); Free(ref psoLds); Free(ref psoFp16); Free(ref psoBoost);
                    Free(ref rootSig); Free(ref rtvHeap); Free(ref msaaRt);
                    Free(ref readbackBuf); Free(ref checkBuf); Free(ref slamBufA); Free(ref slamBufD);
                    Free(ref lA); Free(ref aA); Free(ref lSlam); Free(ref aSlam); Free(ref lD); Free(ref aD);
                    Free(ref fAsync); Free(ref fDirect); Free(ref qAsync); Free(ref qDirect);
                    Free(ref dev); Free(ref adapter); Free(ref fac);
                }
            }
        }

        private static string BuildTelemetrySummary(List<ClockMaxAdl.Sample> samples)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Phase             avg/max MHz   avg/max W   max dW   hot C  s>=3300  s>=3350  min mV (>=90%)");
            var order = new List<string>();
            var by = new Dictionary<string, List<ClockMaxAdl.Sample>>();
            foreach (var s in samples)
            {
                if (!by.ContainsKey(s.Phase)) { by[s.Phase] = new List<ClockMaxAdl.Sample>(); order.Add(s.Phase); }
                by[s.Phase].Add(s);
            }
            int globalMaxClk = 0, globalMaxW = 0;
            foreach (string p in order)
            {
                var list = by[p];
                double cSum = 0, wSum = 0, s3300 = 0, s3350 = 0, lastT = -1;
                int maxC = 0, maxW = 0, maxDw = 0, prevW = -1, hot = 0, minMv = int.MaxValue;
                foreach (var s in list)
                {
                    cSum += s.ClkMHz; wSum += s.PowerW;
                    if (s.ClkMHz > maxC) maxC = s.ClkMHz;
                    if (s.PowerW > maxW) maxW = s.PowerW;
                    if (prevW >= 0 && s.PowerW - prevW > maxDw) maxDw = s.PowerW - prevW;
                    prevW = s.PowerW;
                    if (s.HotC > hot) hot = s.HotC;
                    if (lastT >= 0)
                    {
                        double dt = Math.Min(0.1, s.T - lastT);
                        if (s.ClkMHz >= 3300) s3300 += dt;
                        if (s.ClkMHz >= 3350) s3350 += dt;
                    }
                    lastT = s.T;
                    if (s.GfxPct >= 90 && s.Mv > 0 && s.Mv < minMv) minMv = s.Mv;
                }
                if (maxC > globalMaxClk) globalMaxClk = maxC;
                if (maxW > globalMaxW) globalMaxW = maxW;
                int n = Math.Max(1, list.Count);
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,-16} {1,6:F0}/{2,-5} {3,6:F0}/{4,-4} {5,6} W {6,6} {7,8:F1} {8,8:F1}  {9}",
                    p, cSum / n, maxC, wSum / n, maxW, maxDw, hot, s3300, s3350, minMv == int.MaxValue ? "n/a" : minMv.ToString()));
            }
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Overall peak clock: {0} MHz | peak power: {1} W", globalMaxClk, globalMaxW));
            return sb.ToString();
        }

        private static void RecordCanaries(IntPtr l, IntPtr psoFp16, IntPtr psoLds, IntPtr psoHash, uint blockOff)
        {
            // FP16 section (65536 uints)
            V<SetPsoDel>(l, 25)(l, psoFp16);
            SetConsts(l, false, 32u, 778u, SectionUints - 1, blockOff);
            V<DispatchDel>(l, 14)(l, SectionUints / 32, 1, 1);
            // LDS section (65536 uints)
            V<SetPsoDel>(l, 25)(l, psoLds);
            SetConsts(l, false, 16u, 779u, SectionUints - 1, blockOff + SectionUints);
            V<DispatchDel>(l, 14)(l, SectionUints / 64, 1, 1);
            // Hash section (65536 uints)
            V<SetPsoDel>(l, 25)(l, psoHash);
            SetConsts(l, false, 32u, 780u, SectionUints - 1, blockOff + SectionUints * 2);
            V<DispatchDel>(l, 14)(l, SectionUints / 64, 1, 1);
        }

        private static uint[] ReadCounters(IntPtr dev, IntPtr q, IntPtr a, IntPtr l, IntPtr f, IntPtr ev, ref ulong fv, IntPtr checkBuf, IntPtr rb, out int failHr, out string where)
        {
            var r = new uint[3]; failHr = 0; where = "";
            int hr = V<Hr0Del>(a, 8)(a); if (hr < 0) { failHr = hr; where = "RbAllocReset"; return r; }
            hr = V<ListResetDel>(l, 10)(l, a, IntPtr.Zero); if (hr < 0) { failHr = hr; where = "RbListReset"; return r; }
            V<CopyBufRegDel>(l, 15)(l, rb, 0, checkBuf, CounterOff * 4UL, 16);
            hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; where = "RbClose"; return r; }
            V<ExecDel>(q, 10)(q, 1, new[] { l });
            fv++;
            hr = V<SignalDel>(q, 14)(q, f, fv); if (hr < 0) { failHr = hr; where = "RbSignal"; return r; }
            if (!WaitFence(dev, f, ev, fv, out failHr, out where)) return r;
            IntPtr p; hr = V<ResMapDel>(rb, 8)(rb, 0, IntPtr.Zero, out p);
            if (hr < 0) { failHr = hr; where = "RbMap"; return r; }
            r[0] = unchecked((uint)Marshal.ReadInt32(p, 0));
            r[1] = unchecked((uint)Marshal.ReadInt32(p, 4));
            r[2] = unchecked((uint)Marshal.ReadInt32(p, 8));
            V<ResUnmapDel>(rb, 9)(rb, 0, IntPtr.Zero);
            return r;
        }

        private static void SetConsts(IntPtr l, bool gfx, uint a, uint b, uint c, uint d)
        {
            uint[] v = { a, b, c, d };
            GCHandle h = GCHandle.Alloc(v, GCHandleType.Pinned);
            try { V<SetConstsDel>(l, gfx ? 36 : 35)(l, 0, 4, h.AddrOfPinnedObject(), 0); }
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

        private static IntPtr CreateRootSig(IntPtr dev)
        {
            var rp = new D3D12_ROOT_PARAMETER[2];
            rp[0] = new D3D12_ROOT_PARAMETER { ParameterType = 1, Constants = new D3D12_ROOT_CONSTANTS { ShaderRegister = 0, Num32BitValues = 4 } };
            rp[1] = new D3D12_ROOT_PARAMETER { ParameterType = 4, Descriptor = new D3D12_ROOT_DESCRIPTOR { ShaderRegister = 0 } };
            GCHandle h = GCHandle.Alloc(rp, GCHandleType.Pinned);
            IntPtr sig = IntPtr.Zero, err = IntPtr.Zero;
            try
            {
                var rs = new D3D12_ROOT_SIGNATURE_DESC { NumParameters = 2, pParameters = h.AddrOfPinnedObject() };
                int hr = D3D12SerializeRootSignature(ref rs, 1, out sig, out err);
                if (hr < 0) throw new Exception("SerializeRS: " + (err != IntPtr.Zero ? Marshal.PtrToStringAnsi(V<BlobPtrDel>(err, 3)(err)) : hr.ToString("X8")));
                Guid iid = IID_ID3D12RootSignature; IntPtr rootSig;
                Ck(V<CreateRootSigDel>(dev, 16)(dev, 0, V<BlobPtrDel>(sig, 3)(sig), V<BlobSizeDel>(sig, 4)(sig), ref iid, out rootSig), "CreateRS");
                return rootSig;
            }
            finally { h.Free(); Free(ref sig); Free(ref err); }
        }

        private static IntPtr CreateBuffer(IntPtr dev, ulong bytes, int heapType, int flags, int state, string name)
        {
            var hp = new D3D12_HEAP_PROPERTIES { Type = heapType, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC { Dimension = RES_DIM_BUFFER, Width = (bytes + 255UL) & ~255UL, Height = 1, DepthOrArraySize = 1, MipLevels = 1, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Layout = LAYOUT_ROW_MAJOR, Flags = flags };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            Ck(V<CreateResDel>(dev, 27)(dev, ref hp, 0, ref rd, state, IntPtr.Zero, ref iid, out res), "CreateBuf " + name);
            V<SetNameDel>(res, 6)(res, name);
            return res;
        }

        private static IntPtr CreateMsaaTex(IntPtr dev, uint w, uint h, string name)
        {
            var hp = new D3D12_HEAP_PROPERTIES { Type = HEAP_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC { Dimension = RES_DIM_TEX2D, Width = w, Height = h, DepthOrArraySize = 1, MipLevels = 1, Format = FMT_RGBA8, SampleDesc = new DXGI_SAMPLE_DESC { Count = 4 }, Flags = FLAG_RT };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            Ck(V<CreateResDel>(dev, 27)(dev, ref hp, 0, ref rd, STATE_RT, IntPtr.Zero, ref iid, out res), "CreateMsaaTex " + name);
            V<SetNameDel>(res, 6)(res, name);
            return res;
        }

        private static IntPtr CreateCsPso(IntPtr dev, IntPtr rootSig, byte[] cs)
        {
            GCHandle h = GCHandle.Alloc(cs, GCHandleType.Pinned);
            try
            {
                var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = rootSig, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = h.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)cs.Length } };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                Ck(V<CreateCsPsoDel>(dev, 11)(dev, ref desc, ref iid, out pso), "CreateCsPso");
                return pso;
            }
            finally { h.Free(); }
        }

        private static IntPtr CreateGfxPso(IntPtr dev, IntPtr rootSig, byte[] vs, byte[] ps)
        {
            GCHandle hv = GCHandle.Alloc(vs, GCHandleType.Pinned), hp = GCHandle.Alloc(ps, GCHandleType.Pinned);
            try
            {
                var bl = new D3D12_BLEND_DESC { RenderTarget = new D3D12_RENDER_TARGET_BLEND_DESC[8] };
                bl.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC { BlendEnable = 1, SrcBlend = 5, DestBlend = 2, BlendOp = 1, SrcBlendAlpha = 2, DestBlendAlpha = 1, BlendOpAlpha = 1, RenderTargetWriteMask = 0xF };
                var rtvs = new uint[8]; rtvs[0] = FMT_RGBA8;
                var desc = new D3D12_GRAPHICS_PIPELINE_STATE_DESC
                {
                    pRootSignature = rootSig,
                    VS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hv.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)vs.Length },
                    PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hp.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)ps.Length },
                    BlendState = bl, SampleMask = 0xFFFFFFFF,
                    RasterizerState = new D3D12_RASTERIZER_DESC { FillMode = 3, CullMode = 1, DepthClipEnable = 1, MultisampleEnable = 1 },
                    PrimitiveTopologyType = 3, NumRenderTargets = 1, RTVFormats = rtvs,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 4 }
                };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                Ck(V<CreateGfxPsoDel>(dev, 10)(dev, ref desc, ref iid, out pso), "CreateGfxPso");
                return pso;
            }
            finally { hv.Free(); hp.Free(); }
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
