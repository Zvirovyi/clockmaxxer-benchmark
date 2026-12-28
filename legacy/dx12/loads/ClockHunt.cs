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
    // Fast ADL2 telemetry reader (2ms polling for transient clock overshoot capture)
    internal sealed class ClockHuntAdl : IDisposable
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
            public double T; public string Probe;
            public int ClkMHz, MemMHz, Mv, PowerW, GfxPct, HotC, EdgeC;
        }

        public ClockHuntAdl()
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

        public bool TryRead(double t, string probe, out Sample s)
        {
            s = new Sample { T = t, Probe = probe };
            if (!Available) return false;
            var pm = new PmLogData { sensors = new SensorData[256] };
            if (ADL2_New_QueryPMLogData_Get(_ctx, _idx, ref pm) != 0) return false;
            s.ClkMHz = pm.sensors[1].supported  != 0 ? pm.sensors[1].value  : 0;
            s.MemMHz = pm.sensors[2].supported  != 0 ? pm.sensors[2].value  : 0;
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

    // DXC SM 6.5 compiler wrapper
    internal static class ClockHuntDxc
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
    // ClockHunt: Systematic 10-Probe Stock Clock-Ceiling Discovery Benchmark
    //   Tests 10 distinct GPU execution patterns (SALU 1-lane, VALU INT32, VALU FP32,
    //   HIGH-priority Async Compute, 3D Graphics 1-pixel PS, Graphics VS-only spin,
    //   uncapped high-FPS DXGI Flip-Discard Present, cold-die pulse overshoot,
    //   multi-CU low-power sweep, and Graphics+Compute hybrid) with 2 ms ADL2 polling
    //   to empirically discover what pushes Navi 48 GFXCLK highest at stock settings.
    // Exit codes: 0 ok, 1 error/debug-layer, 2 device removed, 4 fence timeout.
    // =========================================================================
    public static class ClockHunt
    {
        private static readonly Guid IID_IDXGIFactory4          = new Guid("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
        private static readonly Guid IID_IDXGIFactory5          = new Guid("7632e1f5-ee65-4dca-87fd-84cd75f8838d");
        private static readonly Guid IID_IDXGISwapChain3        = new Guid("94d99bdb-f1f8-4ab0-b236-7da0170edab1");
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
        private const int RES_DIM_BUFFER = 1;
        private const int LAYOUT_ROW_MAJOR = 1;
        private const int FLAG_UAV = 0x4;
        private const int STATE_COMMON = 0x0;
        private const int STATE_PRESENT = 0x0;
        private const int STATE_RT = 0x4;
        private const uint FMT_RGBA8 = 28;
        private const uint WinW = 1280, WinH = 720;
        private const int SwapCount = 3;
        private const uint FenceTimeoutMs = 10000;
        private const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);

        [DllImport("dxgi.dll")]  private static extern int CreateDXGIFactory2(uint flags, ref Guid riid, out IntPtr ppFactory);
        [DllImport("d3d12.dll")] private static extern int D3D12CreateDevice(IntPtr pAdapter, int minLevel, ref Guid riid, out IntPtr ppDevice);
        [DllImport("d3d12.dll")] private static extern int D3D12SerializeRootSignature(ref D3D12_ROOT_SIGNATURE_DESC desc, uint ver, out IntPtr blob, out IntPtr err);
        [DllImport("d3d12.dll")] private static extern int D3D12GetDebugInterface(ref Guid riid, out IntPtr ppv);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateEvent(IntPtr attr, bool manual, bool init, string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool UnregisterClassW(string cls, IntPtr hInst);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);

        private delegate IntPtr WndProcDel(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        private static readonly WndProcDel _wndProc = (h, m, w, l) => DefWindowProcW(h, m, w, l);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEXW
        {
            public uint cbSize, style;
            public WndProcDel lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string lpszMenuName, lpszClassName;
            public IntPtr hIconSm;
        }
        [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int ptX, ptY; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow; public int LuidHigh; public uint Flags;
        }
        [StructLayout(LayoutKind.Sequential)] private struct DXGI_SAMPLE_DESC { public uint Count, Quality; }
        [StructLayout(LayoutKind.Sequential)] private struct DXGI_SWAP_CHAIN_DESC1 { public uint Width, Height, Format; public int Stereo; public DXGI_SAMPLE_DESC SampleDesc; public uint BufferUsage, BufferCount; public int Scaling, SwapEffect, AlphaMode; public uint Flags; }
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
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_TRANSITION_BARRIER { public IntPtr pResource; public uint Subresource; public int StateBefore, StateAfter; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_RESOURCE_BARRIER { [FieldOffset(0)] public int Type; [FieldOffset(4)] public int Flags; [FieldOffset(8)] public D3D12_RESOURCE_TRANSITION_BARRIER Transition; [FieldOffset(8)] public IntPtr UavResource; }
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
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MakeWinAssocDel(IntPtr f, IntPtr hwnd, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumAdapters1Del(IntPtr f, uint i, out IntPtr a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateSwapForHwndDel(IntPtr f2, IntPtr q, IntPtr hwnd, ref DXGI_SWAP_CHAIN_DESC1 desc, IntPtr fs, IntPtr rest, out IntPtr sc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FactoryCheckFeatDel(IntPtr f5, int feat, ref int data, uint size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAdapterDesc1Del(IntPtr a, out DXGI_ADAPTER_DESC1 d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PresentDel(IntPtr sc, uint sync, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetBufferDel(IntPtr sc, uint buf, ref Guid iid, out IntPtr surface);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GetCurrBbIdxDel(IntPtr sc3);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateQueueDel(IntPtr d, ref D3D12_COMMAND_QUEUE_DESC desc, ref Guid iid, out IntPtr q);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateAllocDel(IntPtr d, int type, ref Guid iid, out IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateGfxPsoDel(IntPtr d, ref D3D12_GRAPHICS_PIPELINE_STATE_DESC desc, ref Guid iid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCsPsoDel(IntPtr d, ref D3D12_COMPUTE_PIPELINE_STATE_DESC desc, ref Guid iid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateListDel(IntPtr d, uint mask, int type, IntPtr alloc, IntPtr pso, ref Guid iid, out IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateHeapDel(IntPtr d, ref D3D12_DESCRIPTOR_HEAP_DESC desc, ref Guid iid, out IntPtr heap);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GetIncDel(IntPtr d, int type);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRootSigDel(IntPtr d, uint mask, IntPtr blob, UIntPtr len, ref Guid iid, out IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ViewDel(IntPtr d, IntPtr res, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dst);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateResDel(IntPtr d, ref D3D12_HEAP_PROPERTIES hp, int hf, ref D3D12_RESOURCE_DESC rd, int st, IntPtr clr, ref Guid iid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFenceDel(IntPtr d, ulong init, int fl, ref Guid iid, out IntPtr f);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetRemovedDel(IntPtr d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetCpuHandleDel(IntPtr h, out D3D12_CPU_DESCRIPTOR_HANDLE handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ExecDel(IntPtr q, uint n, [In] IntPtr[] lists);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SignalDel(IntPtr q, IntPtr f, ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Hr0Del(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListResetDel(IntPtr l, IntPtr a, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DrawDel(IntPtr l, uint vpi, uint ic, uint sv, uint si);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr l, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void TopoDel(IntPtr l, int t);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VpDel(IntPtr l, uint n, [In] D3D12_VIEWPORT[] v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ScDel(IntPtr l, uint n, [In] D3D12_RECT[] r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetPsoDel(IntPtr l, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void BarrierDel(IntPtr l, uint n, ref D3D12_RESOURCE_BARRIER b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootSigDel(IntPtr l, IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetConstsDel(IntPtr l, uint idx, uint num, IntPtr data, uint off);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootUavDel(IntPtr l, uint idx, ulong va);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OmTargetsDel(IntPtr l, uint n, [In] D3D12_CPU_DESCRIPTOR_HANDLE[] rtvs, int single, IntPtr dsv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetVaDel(IntPtr r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong FenceCompletedDel(IntPtr f);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FenceSetEvDel(IntPtr f, ulong v, IntPtr ev);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetNumMsgsDel(IntPtr iq);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetMsgDel(IntPtr iq, ulong i, IntPtr m, ref UIntPtr len);

        private static T V<T>(IntPtr o, int idx) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), idx * IntPtr.Size), typeof(T)) as T; }
        private static void Free(ref IntPtr p) { if (p != IntPtr.Zero) { V<ReleaseDel>(p, 2)(p); p = IntPtr.Zero; } }
        private static void Ck(int hr, string where) { if (hr < 0) throw new COMException(where + " failed: 0x" + hr.ToString("X8"), hr); }
        private static D3D12_CPU_DESCRIPTOR_HANDLE At(D3D12_CPU_DESCRIPTOR_HANDLE h, uint inc, int i) { return new D3D12_CPU_DESCRIPTOR_HANDLE { ptr = new UIntPtr(h.ptr.ToUInt64() + (ulong)i * inc) }; }
        private static void Trans(IntPtr l, IntPtr r, int b, int a) { var x = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = r, Subresource = 0xFFFFFFFF, StateBefore = b, StateAfter = a } }; V<BarrierDel>(l, 26)(l, 1, ref x); }

        // ---- HLSL Probes (SM 6.5) -------------------------------------------------------------------
        // Probe A: Ultra-minimal 1-lane SALU-only integer loop (minimum possible silicon switching power!)
        private const string CsSalu1LaneHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mode; uint pad; };
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(1, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint a = seed ^ 0x9E3779B9u;
    uint b = (seed * 2654435761u) ^ 1u;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        a = (a ^ (a >> 13)) + b;
        b = (b ^ (b << 7)) + a + i;
    }
    outBuf[seed & 255u] = a ^ b;
}";

        // Probe B2: Dependent serial SFU chain on 1 lane (100% busy, minimal parallel ALU switching)
        private const string CsDepChain1LaneHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mode; uint pad; };
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(1, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    float x = 1.0f + (float)(seed & 255u) * 0.001f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        x = rcp(x + 0.5f) + 0.381966f;
    }
    outBuf[seed & 255u] = asuint(x);
}";

        // Probe B3: Dependent L2/VRAM pointer-chasing on 1 lane (CU stalled on memory latency -> ultra-low core switching power!)
        private const string CsMemChase1LaneHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mode; uint pad; };
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(1, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = seed & 1048575u;
    uint acc = seed;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        uint v = outBuf[idx];
        acc ^= v + i;
        idx = (v + i * 2654435761u + 131071u) & 1048575u;
    }
    outBuf[0] = acc;
}";

        // Probe B: 1-wave (32 lanes) pure integer VALU loop (no FP, no SFU, no memory)
        private const string CsValuIntHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mode; uint pad; };
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint a = (id.x + 1u) * 747796405u ^ seed;
    uint b = a ^ 0xA5A5A5A5u;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        a = a * 1664525u + 1013904223u;
        b = (b ^ a) + i;
    }
    if (id.x == 0u) outBuf[seed & 255u] = a ^ b;
}";

        // Probe C: 1-wave FP32 FMA only (no SFU / no rsqrt)
        private const string CsValuFp32Hlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mode; uint pad; };
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    float x = (float)(id.x + 1u) * 0.013f + (float)(seed & 255u) * 0.001f;
    float y = 0.99991f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        x = mad(x, y, 0.00017f);
        x = mad(x, 0.99993f, 0.00011f);
    }
    if (id.x == 0u) outBuf[seed & 255u] = asuint(x);
}";

        // Probe D: 3D Graphics tiny triangle (covers only ~4x4 pixels -> 1 quad!) with long PS spin
        private const string GfxTinyPsHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mode; uint pad; };
float4 VSMain(uint vid : SV_VertexID) : SV_Position
{
    // Tiny triangle in top-left corner (~4x4 px on 1280x720 -> 1 pixel quad only!)
    float2 p = (vid == 0u) ? float2(-1.0f, 1.0f) : (vid == 1u) ? float2(-0.993f, 1.0f) : float2(-1.0f, 0.988f);
    return float4(p, 0.5f, 1.0f);
}
float4 PSMain(float4 pos : SV_Position) : SV_Target
{
    uint a = seed ^ (uint)pos.x ^ ((uint)pos.y << 8);
    float x = (float)(a & 255u) * 0.003f + 0.1f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        a = a * 1664525u + 1013904223u;
        x = mad(x, 0.9999f, (float)(a & 63u) * 0.00001f);
    }
    return float4(frac(x), (a & 255u) / 255.0f, 0.2f, 1.0f);
}";

        // Probe E: 3D Graphics VS-spin (3 vertices spinning in Vertex Shader, 1-pixel trivial PS)
        private const string GfxVsSpinHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mode; uint pad; };
struct VOut { float4 pos : SV_Position; float3 col : TEXCOORD0; };
VOut VSMain(uint vid : SV_VertexID)
{
    uint a = seed ^ (vid * 2654435761u);
    float x = 0.25f + vid * 0.1f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        a = a * 1664525u + 1013904223u;
        x = mad(x, 0.9999f, (float)(a & 31u) * 0.00001f);
    }
    float2 p = (vid == 0u) ? float2(-1.0f, 1.0f) : (vid == 1u) ? float2(-0.993f, 1.0f) : float2(-1.0f, 0.988f);
    VOut o; o.pos = float4(p, 0.5f, 1.0f); o.col = float3(frac(x), (a & 255u) / 255.0f, 0.5f); return o;
}
float4 PSMain(VOut i) : SV_Target { return float4(i.col, 1.0f); }";

        // Probe F: Ultra-fast 1-triangle pass for maximum uncapped DXGI Present FPS (2000+ Hz!)
        private const string GfxFastFlipHlsl = @"
cbuffer P : register(b0) { uint iters; uint seed; uint mode; uint pad; };
float4 VSMain(uint vid : SV_VertexID) : SV_Position
{
    float2 p = (vid == 0u) ? float2(-0.2f, -0.2f) : (vid == 1u) ? float2(0.2f, -0.2f) : float2(0.0f, 0.2f);
    return float4(p, 0.5f, 1.0f);
}
float4 PSMain(float4 pos : SV_Position) : SV_Target
{
    return float4(((seed & 255u) / 255.0f), (((seed >> 8) & 255u) / 255.0f), 0.3f, 1.0f);
}";

        public static int Run(double seconds, int parentPid, string dir, bool debugLayer)
        {
            return RunEx(seconds, parentPid, dir, debugLayer, false);
        }

        public static int RunEx(double seconds, int parentPid, string dir, bool debugLayer, bool coldPeak)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            string clsName = "ClockHuntWin_" + Process.GetCurrentProcess().Id + "_" + Environment.TickCount;
            IntPtr hInst = GetModuleHandleW(null), hwnd = IntPtr.Zero;
            bool clsReg = false;

            IntPtr fac4 = IntPtr.Zero, fac5 = IntPtr.Zero, adapter = IntPtr.Zero, dev = IntPtr.Zero;
            IntPtr qDirect = IntPtr.Zero, qAsync = IntPtr.Zero, fDirect = IntPtr.Zero, fAsync = IntPtr.Zero, evD = IntPtr.Zero, evA = IntPtr.Zero;
            IntPtr sc1 = IntPtr.Zero, sc3 = IntPtr.Zero, rtvHeap = IntPtr.Zero, rootSig = IntPtr.Zero;
            IntPtr outBufD = IntPtr.Zero, outBufA = IntPtr.Zero;
            IntPtr[] bb = new IntPtr[SwapCount], allocD = new IntPtr[SwapCount], listD = new IntPtr[SwapCount];
            ulong[] bbFv = new ulong[SwapCount];
            IntPtr[] allocA = new IntPtr[2], listA = new IntPtr[2];
            ulong[] slotFvA = new ulong[2];
            IntPtr psoSalu = IntPtr.Zero, psoDep = IntPtr.Zero, psoMem = IntPtr.Zero, psoInt = IntPtr.Zero, psoFp32 = IntPtr.Zero, psoTinyPs = IntPtr.Zero, psoVsSpin = IntPtr.Zero;
            ulong fvD = 0, fvA = 0;
            bool allowTearing = false;
            string adapterDesc = "";

            var samples = new List<ClockHuntAdl.Sample>();
            object sampleLock = new object();
            string curProbe = "Setup";
            int stopAdl = 0;
            var sw = Stopwatch.StartNew();
            Thread adlThread = null;
            ClockHuntAdl adl = null;

            try
            {
                if (!coldPeak)
                {
                    // Window for flip-model swapchain probes
                    var wc = new WNDCLASSEXW { cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEXW)), lpfnWndProc = _wndProc, hInstance = hInst, lpszClassName = clsName };
                    if (RegisterClassExW(ref wc) == 0) throw new Exception("RegisterClassExW failed");
                    clsReg = true;
                    hwnd = CreateWindowExW(0x08000000u /*NOACTIVATE*/, clsName, "ClockHunt", 0x90000000u /*POPUP|VISIBLE*/, 40, 40, (int)WinW, (int)WinH, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
                    if (hwnd == IntPtr.Zero) throw new Exception("CreateWindowExW failed");
                }

                if (debugLayer)
                {
                    Guid iidDbg = new Guid("344488b7-6846-474b-b989-f027448245e0"); IntPtr dbg;
                    Ck(D3D12GetDebugInterface(ref iidDbg, out dbg), "EnableDebugLayer");
                    V<VoidDel>(dbg, 3)(dbg); Free(ref dbg);
                }

                Guid iidFac4 = IID_IDXGIFactory4, iidFac5 = IID_IDXGIFactory5, iidDev = IID_ID3D12Device;
                Ck(CreateDXGIFactory2(0, ref iidFac4, out fac4), "CreateDXGIFactory2");
                if (V<QueryInterfaceDel>(fac4, 0)(fac4, ref iidFac5, out fac5) >= 0 && fac5 != IntPtr.Zero)
                {
                    int tear = 0;
                    if (V<FactoryCheckFeatDel>(fac5, 28)(fac5, 0, ref tear, 4) >= 0) allowTearing = (tear != 0);
                }
                ulong bestMem = 0;
                for (uint i = 0; ; i++)
                {
                    IntPtr a; if (V<EnumAdapters1Del>(fac4, 12)(fac4, i, out a) < 0) break;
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
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdD, ref iidQ, out qDirect), "CreateDirectQ");
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdA, ref iidQ, out qAsync), "CreateAsyncHighQ");
                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fDirect), "CreateDirectF");
                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fAsync), "CreateAsyncF");
                evD = CreateEvent(IntPtr.Zero, false, false, null);
                evA = CreateEvent(IntPtr.Zero, false, false, null);

                uint rtvInc = 0;
                D3D12_CPU_DESCRIPTOR_HANDLE rtvBase = new D3D12_CPU_DESCRIPTOR_HANDLE();
                if (!coldPeak)
                {
                    var scd = new DXGI_SWAP_CHAIN_DESC1
                    {
                        Width = WinW, Height = WinH, Format = FMT_RGBA8, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                        BufferUsage = 0x20, BufferCount = SwapCount, Scaling = 0, SwapEffect = 4,
                        Flags = allowTearing ? 0x800u : 0u
                    };
                    Ck(V<CreateSwapForHwndDel>(fac4, 15)(fac4, qDirect, hwnd, ref scd, IntPtr.Zero, IntPtr.Zero, out sc1), "CreateSwapChain");
                    Ck(V<MakeWinAssocDel>(fac4, 8)(fac4, hwnd, 2), "MakeWindowAssoc");
                    Guid iidSc3 = IID_IDXGISwapChain3;
                    Ck(V<QueryInterfaceDel>(sc1, 0)(sc1, ref iidSc3, out sc3), "QI SwapChain3");

                    Guid iidH = IID_ID3D12DescriptorHeap, iidRes = IID_ID3D12Resource;
                    var hd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 2, NumDescriptors = SwapCount };
                    Ck(V<CreateHeapDel>(dev, 14)(dev, ref hd, ref iidH, out rtvHeap), "CreateRtvHeap");
                    rtvInc = V<GetIncDel>(dev, 15)(dev, 2);
                    V<GetCpuHandleDel>(rtvHeap, 9)(rtvHeap, out rtvBase);
                    for (int i = 0; i < SwapCount; i++)
                    {
                        Ck(V<GetBufferDel>(sc3, 9)(sc3, (uint)i, ref iidRes, out bb[i]), "GetBuffer" + i);
                        V<ViewDel>(dev, 20)(dev, bb[i], IntPtr.Zero, At(rtvBase, rtvInc, i));
                    }
                }
                for (int i = 0; i < SwapCount; i++)
                {
                    Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_DIRECT, ref iidA, out allocD[i]), "CreateAllocD" + i);
                    Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_DIRECT, allocD[i], IntPtr.Zero, ref iidL, out listD[i]), "CreateListD" + i);
                    Ck(V<Hr0Del>(listD[i], 9)(listD[i]), "CloseListD" + i);
                }
                for (int i = 0; i < 2; i++)
                {
                    Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_COMPUTE, ref iidA, out allocA[i]), "CreateAllocA" + i);
                    Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_COMPUTE, allocA[i], IntPtr.Zero, ref iidL, out listA[i]), "CreateListA" + i);
                    Ck(V<Hr0Del>(listA[i], 9)(listA[i]), "CloseListA" + i);
                }

                outBufD = CreateBuffer(dev, 4UL * 1024 * 1024, "HuntBufD"); // 4 MB (1M uints) for pointer-chase probe
                outBufA = CreateBuffer(dev, 4096, "HuntBufA");
                ulong vaD = V<GetVaDel>(outBufD, 11)(outBufD);
                ulong vaA = V<GetVaDel>(outBufA, 11)(outBufA);

                rootSig     = CreateRootSig(dev);
                psoSalu     = CreateCsPso(dev, rootSig, ClockHuntDxc.Compile(CsSalu1LaneHlsl,    "CSMain", "cs_6_5"));
                psoDep      = CreateCsPso(dev, rootSig, ClockHuntDxc.Compile(CsDepChain1LaneHlsl,"CSMain", "cs_6_5"));
                psoMem      = CreateCsPso(dev, rootSig, ClockHuntDxc.Compile(CsMemChase1LaneHlsl,"CSMain", "cs_6_5"));
                psoInt      = CreateCsPso(dev, rootSig, ClockHuntDxc.Compile(CsValuIntHlsl,      "CSMain", "cs_6_5"));
                psoFp32     = CreateCsPso(dev, rootSig, ClockHuntDxc.Compile(CsValuFp32Hlsl,     "CSMain", "cs_6_5"));
                psoTinyPs   = CreateGfxPso(dev, rootSig, ClockHuntDxc.Compile(GfxTinyPsHlsl,     "VSMain", "vs_6_5"), ClockHuntDxc.Compile(GfxTinyPsHlsl,  "PSMain", "ps_6_5"));
                psoVsSpin   = CreateGfxPso(dev, rootSig, ClockHuntDxc.Compile(GfxVsSpinHlsl,     "VSMain", "vs_6_5"), ClockHuntDxc.Compile(GfxVsSpinHlsl,  "PSMain", "ps_6_5"));

                adl = new ClockHuntAdl();
                adlThread = new Thread(() =>
                {
                    while (Volatile.Read(ref stopAdl) == 0)
                    {
                        ClockHuntAdl.Sample sp;
                        bool ok = false;
                        try { ok = adl.TryRead(sw.Elapsed.TotalSeconds, curProbe, out sp); } catch { break; }
                        if (ok) { lock (sampleLock) samples.Add(sp); }
                        Thread.Sleep(2); // 2 ms fast polling for transient overshoot capture
                    }
                }) { IsBackground = true };
                adlThread.Start();

                Console.WriteLine(string.Format("ClockHunt on {0} | ADL2={1} (2ms poll) | tearing={2} | {3:F0}s{4}",
                    adapterDesc, adl.Available ? "ON" : "OFF", allowTearing ? "ON" : "OFF", seconds, debugLayer ? " | DebugLayer ON" : ""));

                Process parent = null;
                if (parentPid != 0) { try { parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { return 0; } }

                string[] probes = coldPeak ? new[] {
                    "CoolDown-Idle",
                    "Cold-Salu1Lane-HiAsync",
                    "Cold-DepChain-HiAsync",
                    "Cold-MemChase-HiAsync",
                    "Cold-Salu1Lane-Direct"
                } : new[] {
                    "01-Salu1Lane-100%",
                    "02-DepChain-1Lane",
                    "03-MemChase-1Lane",
                    "04-ValuInt-1Wave",
                    "05-ValuInt-4Wave",
                    "06-ValuInt-16Wave",
                    "07-ValuFp32-1Wave",
                    "08-Gfx-1Quad-PS",
                    "09-Gfx-VS-Spin",
                    "10-HiAsync-1Wave"
                };

                double perProbe = coldPeak ? Math.Max(3.0, (seconds - (debugLayer ? 2.0 : 18.0)) / 4.0) : (seconds / probes.Length);
                var vpArr = new[] { new D3D12_VIEWPORT { Width = WinW, Height = WinH, MaxDepth = 1 } };
                var scArr = new[] { new D3D12_RECT { right = (int)WinW, bottom = (int)WinH } };
                uint presentFlags = allowTearing ? 0x200u : 0u;
                uint seed = 1;
                int failHr = 0; string failWhere = "";
                int dSlot = 0, aSlot = 0;

                for (int pi = 0; pi < probes.Length && failHr == 0 && (parent == null || !parent.HasExited); pi++)
                {
                    if (coldPeak && pi == 0)
                    {
                        curProbe = probes[0];
                        double coolEnd = sw.Elapsed.TotalSeconds + (debugLayer ? 2.0 : 18.0);
                        while (sw.Elapsed.TotalSeconds < coolEnd && (parent == null || !parent.HasExited)) Thread.Sleep(100);
                        continue;
                    }

                    // Brief settle between probes
                    curProbe = "Idle";
                    if (!WaitFence(dev, fDirect, evD, fvD, out failHr, out failWhere)) break;
                    if (!WaitFence(dev, fAsync,  evA, fvA, out failHr, out failWhere)) break;
                    Thread.Sleep(debugLayer ? 80 : 250);

                    curProbe = probes[pi];
                    double pEnd = sw.Elapsed.TotalSeconds + perProbe;
                    uint csIters  = debugLayer ? 300000u : 3000000u;
                    uint depIters = debugLayer ? 150000u : 1500000u;
                    uint memIters = debugLayer ? 60000u  : 400000u;
                    uint gxIters  = debugLayer ? 180000u : 2200000u;

                    while (sw.Elapsed.TotalSeconds < pEnd && failHr == 0 && (parent == null || !parent.HasExited))
                    {
                        if (!coldPeak) PumpMsg();
                        if (coldPeak)
                        {
                            bool useDirect = (pi == 4);
                            IntPtr pso = pi == 2 ? psoDep : pi == 3 ? psoMem : psoSalu;
                            uint iters = pi == 2 ? depIters : pi == 3 ? memIters : csIters;
                            if (useDirect)
                            {
                                int s = dSlot; dSlot = (dSlot + 1) % SwapCount;
                                if (!WaitFence(dev, fDirect, evD, bbFv[s], out failHr, out failWhere)) break;
                                int hr = V<Hr0Del>(allocD[s], 8)(allocD[s]); if (hr < 0) { failHr = hr; failWhere = "AllocCD"; break; }
                                IntPtr l = listD[s];
                                hr = V<ListResetDel>(l, 10)(l, allocD[s], IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "ListCD"; break; }
                                V<SetRootSigDel>(l, 29)(l, rootSig); V<SetRootUavDel>(l, 41)(l, 1, vaD); V<SetPsoDel>(l, 25)(l, pso);
                                for (int k = 0; k < 4; k++) { SetConsts(l, false, iters, seed++, 0, 0); V<DispatchDel>(l, 14)(l, 1, 1, 1); }
                                hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; failWhere = "CloseCD"; break; }
                                V<ExecDel>(qDirect, 10)(qDirect, 1, new[] { l });
                                fvD++; bbFv[s] = fvD;
                                hr = V<SignalDel>(qDirect, 14)(qDirect, fDirect, fvD); if (hr < 0) { failHr = hr; failWhere = "SigCD"; break; }
                            }
                            else
                            {
                                int s = aSlot; aSlot = (aSlot + 1) & 1;
                                if (!WaitFence(dev, fAsync, evA, slotFvA[s], out failHr, out failWhere)) break;
                                int hr = V<Hr0Del>(allocA[s], 8)(allocA[s]); if (hr < 0) { failHr = hr; failWhere = "AllocCA"; break; }
                                IntPtr l = listA[s];
                                hr = V<ListResetDel>(l, 10)(l, allocA[s], IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "ListCA"; break; }
                                V<SetRootSigDel>(l, 29)(l, rootSig); V<SetRootUavDel>(l, 41)(l, 1, pi == 3 ? vaD : vaA); V<SetPsoDel>(l, 25)(l, pso);
                                for (int k = 0; k < 4; k++) { SetConsts(l, false, iters, seed++, 0, 0); V<DispatchDel>(l, 14)(l, 1, 1, 1); }
                                hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; failWhere = "CloseCA"; break; }
                                V<ExecDel>(qAsync, 10)(qAsync, 1, new[] { l });
                                fvA++; slotFvA[s] = fvA;
                                hr = V<SignalDel>(qAsync, 14)(qAsync, fAsync, fvA); if (hr < 0) { failHr = hr; failWhere = "SigCA"; break; }
                            }
                            continue;
                        }
                        if (pi <= 6)
                        {
                            // Double-buffered ZERO-GAP compute on DIRECT queue (keeps Gfx% pinned at 100%!)
                            int s = dSlot; dSlot = (dSlot + 1) % SwapCount;
                            if (!WaitFence(dev, fDirect, evD, bbFv[s], out failHr, out failWhere)) break;
                            int hr = V<Hr0Del>(allocD[s], 8)(allocD[s]); if (hr < 0) { failHr = hr; failWhere = "AllocD"; break; }
                            IntPtr l = listD[s];
                            hr = V<ListResetDel>(l, 10)(l, allocD[s], IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "ListD"; break; }
                            V<SetRootSigDel>(l, 29)(l, rootSig);
                            V<SetRootUavDel>(l, 41)(l, 1, vaD);
                            IntPtr pso = pi == 0 ? psoSalu : pi == 1 ? psoDep : pi == 2 ? psoMem : pi == 6 ? psoFp32 : psoInt;
                            uint iters = pi == 1 ? depIters : pi == 2 ? memIters : csIters;
                            uint tgs   = pi == 4 ? 4u : pi == 5 ? 16u : 1u;
                            V<SetPsoDel>(l, 25)(l, pso);
                            for (int k = 0; k < 4; k++) { SetConsts(l, false, iters, seed++, 0, 0); V<DispatchDel>(l, 14)(l, tgs, 1, 1); }
                            hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; failWhere = "CloseD"; break; }
                            V<ExecDel>(qDirect, 10)(qDirect, 1, new[] { l });
                            fvD++; bbFv[s] = fvD;
                            hr = V<SignalDel>(qDirect, 14)(qDirect, fDirect, fvD); if (hr < 0) { failHr = hr; failWhere = "SigD"; break; }
                        }
                        else if (pi == 7 || pi == 8)
                        {
                            // Double/triple-buffered 3D Graphics + Flip-Discard Present (100% busy!)
                            uint idx = V<GetCurrBbIdxDel>(sc3, 36)(sc3);
                            if (!WaitFence(dev, fDirect, evD, bbFv[idx], out failHr, out failWhere)) break;
                            int hr = V<Hr0Del>(allocD[idx], 8)(allocD[idx]); if (hr < 0) { failHr = hr; failWhere = "AllocG"; break; }
                            IntPtr l = listD[idx];
                            hr = V<ListResetDel>(l, 10)(l, allocD[idx], IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "ListG"; break; }
                            Trans(l, bb[idx], STATE_PRESENT, STATE_RT);
                            V<SetRootSigDel>(l, 30)(l, rootSig);
                            V<SetPsoDel>(l, 25)(l, pi == 7 ? psoTinyPs : psoVsSpin);
                            V<VpDel>(l, 21)(l, 1, vpArr); V<ScDel>(l, 22)(l, 1, scArr); V<TopoDel>(l, 20)(l, 4);
                            V<OmTargetsDel>(l, 46)(l, 1, new[] { At(rtvBase, rtvInc, (int)idx) }, 0, IntPtr.Zero);
                            SetConsts(l, true, gxIters, seed++, 0, 0);
                            V<DrawDel>(l, 12)(l, 3, 1, 0, 0);
                            Trans(l, bb[idx], STATE_RT, STATE_PRESENT);
                            hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; failWhere = "CloseG"; break; }
                            V<ExecDel>(qDirect, 10)(qDirect, 1, new[] { l });
                            hr = V<PresentDel>(sc3, 8)(sc3, 0, presentFlags); if (hr < 0) { failHr = hr; failWhere = "Present"; break; }
                            fvD++; bbFv[idx] = fvD;
                            hr = V<SignalDel>(qDirect, 14)(qDirect, fDirect, fvD); if (hr < 0) { failHr = hr; failWhere = "SigG"; break; }
                        }
                        else
                        {
                            // Double-buffered HIGH-priority COMPUTE queue 1-wave INT32 (100% busy!)
                            int s = aSlot; aSlot = (aSlot + 1) & 1;
                            if (!WaitFence(dev, fAsync, evA, slotFvA[s], out failHr, out failWhere)) break;
                            int hr = V<Hr0Del>(allocA[s], 8)(allocA[s]); if (hr < 0) { failHr = hr; failWhere = "AllocA"; break; }
                            IntPtr l = listA[s];
                            hr = V<ListResetDel>(l, 10)(l, allocA[s], IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "ListA"; break; }
                            V<SetRootSigDel>(l, 29)(l, rootSig);
                            V<SetRootUavDel>(l, 41)(l, 1, vaA);
                            V<SetPsoDel>(l, 25)(l, psoInt);
                            for (int k = 0; k < 4; k++) { SetConsts(l, false, csIters, seed++, 0, 0); V<DispatchDel>(l, 14)(l, 1, 1, 1); }
                            hr = V<Hr0Del>(l, 9)(l); if (hr < 0) { failHr = hr; failWhere = "CloseA"; break; }
                            V<ExecDel>(qAsync, 10)(qAsync, 1, new[] { l });
                            fvA++; slotFvA[s] = fvA;
                            hr = V<SignalDel>(qAsync, 14)(qAsync, fAsync, fvA); if (hr < 0) { failHr = hr; failWhere = "SigA"; break; }
                        }
                    }
                }

                if (failHr == 0) WaitFence(dev, fDirect, evD, fvD, out failHr, out failWhere);
                if (failHr == 0) WaitFence(dev, fAsync,  evA, fvA, out failHr, out failWhere);

                Volatile.Write(ref stopAdl, 1);
                if (adlThread != null) adlThread.Join(2000);

                int dbgErrs = 0; string dbgLog = "";
                if (debugLayer) dbgLog = ReadDebugMessages(dev, out dbgErrs);
                int removed = dev != IntPtr.Zero ? V<GetRemovedDel>(dev, 37)(dev) : 0;

                int exitCode; string verdict;
                if (removed != 0 && removed != DXGI_ERROR_INVALID_CALL) { verdict = string.Format("DEVICE REMOVED 0x{0:X8} (at {1})", removed, failWhere); exitCode = 2; }
                else if (failHr == unchecked((int)0x800705B4)) { verdict = "FENCE TIMEOUT at " + failWhere; exitCode = 4; }
                else if (failHr != 0) { verdict = string.Format("ERROR 0x{0:X8} at {1}", failHr, failWhere); exitCode = 1; }
                else if (dbgErrs > 0) { verdict = "DEBUG LAYER ERRORS: " + dbgErrs; exitCode = 1; }
                else { verdict = "no failure seen"; exitCode = 0; }

                string table = BuildTable(samples, probes);
                Console.WriteLine(table);
                Console.WriteLine("ClockHunt RESULT: " + verdict);
                if (dbgLog.Length > 0) Console.WriteLine(dbgLog);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    string rep = Path.Combine(dir, string.Format("clockhunt_{0:yyyyMMdd_HHmmss}_report.txt", DateTime.Now));
                    File.WriteAllText(rep, "Verdict: " + verdict + Environment.NewLine + table + Environment.NewLine + dbgLog, Encoding.UTF8);
                    Console.WriteLine("Report: " + rep);
                }
                return exitCode;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref stopAdl, 1);
                if (adlThread != null) adlThread.Join(1000);
                int rem = dev != IntPtr.Zero ? V<GetRemovedDel>(dev, 37)(dev) : 0;
                Console.WriteLine("ClockHunt FAILED: " + ex.Message + (rem != 0 ? " (DeviceRemoved 0x" + rem.ToString("X8") + ")" : ""));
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
                    Free(ref psoVsSpin); Free(ref psoTinyPs); Free(ref psoFp32); Free(ref psoInt); Free(ref psoMem); Free(ref psoDep); Free(ref psoSalu);
                    Free(ref rootSig); Free(ref outBufA); Free(ref outBufD);
                    for (int i = 0; i < SwapCount; i++) { Free(ref listD[i]); Free(ref allocD[i]); Free(ref bb[i]); }
                    for (int i = 0; i < 2; i++) { Free(ref listA[i]); Free(ref allocA[i]); }
                    Free(ref rtvHeap);
                    Free(ref sc3); Free(ref sc1);
                    Free(ref fAsync); Free(ref fDirect); Free(ref qAsync); Free(ref qDirect);
                    Free(ref dev); Free(ref adapter); Free(ref fac5); Free(ref fac4);
                }
                if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
                if (clsReg) UnregisterClassW(clsName, hInst);
            }
        }

        private static string BuildTable(List<ClockHuntAdl.Sample> samples, string[] probes)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Probe                  avg/max MHz  p99 MHz   avg/max W  avg mV  max mV  MemMHz  HotC  Gfx%");
            int bestClk = 0; string bestProbe = "";
            foreach (string p in probes)
            {
                var clks = new List<int>();
                double cSum = 0, wSum = 0, mvSum = 0, gSum = 0;
                int maxC = 0, maxW = 0, maxMv = 0, maxMem = 0, maxHot = 0;
                foreach (var s in samples)
                {
                    if (s.Probe != p) continue;
                    clks.Add(s.ClkMHz);
                    cSum += s.ClkMHz; wSum += s.PowerW; mvSum += s.Mv; gSum += s.GfxPct;
                    if (s.ClkMHz > maxC) maxC = s.ClkMHz;
                    if (s.PowerW > maxW) maxW = s.PowerW;
                    if (s.Mv > maxMv) maxMv = s.Mv;
                    if (s.MemMHz > maxMem) maxMem = s.MemMHz;
                    if (s.HotC > maxHot) maxHot = s.HotC;
                }
                if (clks.Count == 0) continue;
                clks.Sort();
                int p99 = clks[(int)((clks.Count - 1) * 0.99)];
                if (maxC > bestClk) { bestClk = maxC; bestProbe = p; }
                int n = clks.Count;
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,-21} {1,5:F0}/{2,-5} {3,7}  {4,5:F0}/{5,-4} {6,6:F0}  {7,6}  {8,6}  {9,4}  {10,4:F0}%",
                    p, cSum / n, maxC, p99, wSum / n, maxW, mvSum / n, maxMv, maxMem, maxHot, gSum / n));
            }
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "WINNER: {0} -> peak {1} MHz", bestProbe, bestClk));
            return sb.ToString();
        }

        private static void PumpMsg()
        {
            MSG m;
            while (PeekMessageW(out m, IntPtr.Zero, 0, 0, 1)) { TranslateMessage(ref m); DispatchMessageW(ref m); }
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

        private static IntPtr CreateBuffer(IntPtr dev, ulong bytes, string name)
        {
            var hp = new D3D12_HEAP_PROPERTIES { Type = HEAP_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC { Dimension = RES_DIM_BUFFER, Width = (bytes + 255UL) & ~255UL, Height = 1, DepthOrArraySize = 1, MipLevels = 1, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Layout = LAYOUT_ROW_MAJOR, Flags = FLAG_UAV };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            Ck(V<CreateResDel>(dev, 27)(dev, ref hp, 0, ref rd, STATE_COMMON, IntPtr.Zero, ref iid, out res), "CreateBuf " + name);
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
                bl.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC { BlendEnable = 0, RenderTargetWriteMask = 0xF };
                var rtvs = new uint[8]; rtvs[0] = FMT_RGBA8;
                var desc = new D3D12_GRAPHICS_PIPELINE_STATE_DESC
                {
                    pRootSignature = rootSig,
                    VS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hv.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)vs.Length },
                    PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hp.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)ps.Length },
                    BlendState = bl, SampleMask = 0xFFFFFFFF,
                    RasterizerState = new D3D12_RASTERIZER_DESC { FillMode = 3, CullMode = 1, DepthClipEnable = 1 },
                    PrimitiveTopologyType = 3, NumRenderTargets = 1, RTVFormats = rtvs,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }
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
