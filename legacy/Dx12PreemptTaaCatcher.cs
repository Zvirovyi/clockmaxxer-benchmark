using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuBoostSpikeBenchDx12Preempt
{
    // =========================================================================
    // AMD ADL2 Telemetry (atiadlxx.dll)
    // =========================================================================
    internal sealed class AdlTelemetry : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ADL_MAIN_MALLOC_CALLBACK(int size);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int ADL2_Main_Control_Create(ADL_MAIN_MALLOC_CALLBACK cb, int en, out IntPtr ctx);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int ADL2_Main_Control_Destroy(IntPtr ctx);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr ctx, out int n);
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
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr ctx, IntPtr info, int sz);
        [StructLayout(LayoutKind.Sequential)] private struct ADLSingleSensorData { public int supported, value; }
        [StructLayout(LayoutKind.Sequential)] private struct ADLPMLogDataOutput { public int size; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public ADLSingleSensorData[] sensors; }
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int ADL2_New_QueryPMLogData_Get(IntPtr ctx, int idx, ref ADLPMLogDataOutput data);

        private static readonly ADL_MAIN_MALLOC_CALLBACK MallocCb = sz => Marshal.AllocHGlobal(sz);
        private IntPtr _ctx = IntPtr.Zero;
        private int _adapterIndex = 0;
        public string AdapterName { get; private set; }
        public bool Available { get; private set; }

        public AdlTelemetry()
        {
            AdapterName = "Unknown AMD GPU";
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
                                if (info.Present != 0 && !string.IsNullOrEmpty(info.AdapterName)) { _adapterIndex = info.AdapterIndex; AdapterName = info.AdapterName; break; }
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                Available = true;
            }
            catch { Available = false; }
        }

        public struct Sample
        {
            public double TimeSec; public string Phase;
            public int GfxClkMHz, MemClkMHz, GfxActivityPct, MemActivityPct, VoltageMv, BoardPowerW, EdgeTempC, HotspotTempC, MemTempC, FanRpm;
        }

        public bool TryRead(double timeSec, string phase, out Sample s)
        {
            s = new Sample { TimeSec = timeSec, Phase = phase };
            if (!Available) return false;
            var pm = new ADLPMLogDataOutput { sensors = new ADLSingleSensorData[256] };
            if (ADL2_New_QueryPMLogData_Get(_ctx, _adapterIndex, ref pm) != 0) return false;
            s.GfxClkMHz      = pm.sensors[1].supported  != 0 ? pm.sensors[1].value  : 0;
            s.MemClkMHz      = pm.sensors[2].supported  != 0 ? pm.sensors[2].value  : 0;
            s.EdgeTempC      = pm.sensors[8].supported  != 0 ? pm.sensors[8].value  : 0;
            s.MemTempC       = pm.sensors[9].supported  != 0 ? pm.sensors[9].value  : 0;
            s.FanRpm         = pm.sensors[14].supported != 0 ? pm.sensors[14].value : 0;
            s.GfxActivityPct = pm.sensors[19].supported != 0 ? pm.sensors[19].value : 0;
            s.MemActivityPct = pm.sensors[20].supported != 0 ? pm.sensors[20].value : 0;
            s.VoltageMv      = pm.sensors[21].supported != 0 ? pm.sensors[21].value : 0;
            s.HotspotTempC   = pm.sensors[27].supported != 0 ? pm.sensors[27].value : 0;
            if (pm.sensors[73].supported != 0 && pm.sensors[73].value > 0) s.BoardPowerW = pm.sensors[73].value;
            else if (pm.sensors[23].supported != 0) s.BoardPowerW = pm.sensors[23].value;
            return true;
        }
        public void Dispose() { if (_ctx != IntPtr.Zero) { try { ADL2_Main_Control_Destroy(_ctx); } catch { } _ctx = IntPtr.Zero; } }
    }

    // =========================================================================
    // DXC SM 6.5 Compiler Wrapper
    // =========================================================================
    internal static class DxcHelper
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

        private static readonly object DxcLock = new object();
        private static IntPtr _compiler = IntPtr.Zero;
        private static T Vtbl<T>(IntPtr o, int idx) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), idx * IntPtr.Size), typeof(T)) as T; }

        public static byte[] Compile65(string hlsl, string entry, string target)
        {
            lock (DxcLock)
            {
                if (_compiler == IntPtr.Zero)
                {
                    string dir = Environment.GetEnvironmentVariable("CLOCKMAXXER_DXC_DIR") ?? @"C:\Program Files (x86)\Steam\bin\cef\cef.win64";
                    SetDllDirectoryW(dir);
                    IntPtr mod = LoadLibraryW(Path.Combine(dir, "dxcompiler.dll"));
                    if (mod == IntPtr.Zero) throw new Exception("Failed to load dxcompiler.dll");
                    var create = (DxcCreateInstanceDel)Marshal.GetDelegateForFunctionPointer(GetProcAddress(mod, "DxcCreateInstance"), typeof(DxcCreateInstanceDel));
                    Guid clsid = new Guid("73e22d93-e6ce-47f3-b5bf-f0664f39c1b0");
                    Guid iid   = new Guid("228b4687-5a6a-4730-900c-9702b2203f54");
                    int hr0 = create(ref clsid, ref iid, out _compiler);
                    if (hr0 < 0) throw new Exception("DxcCreateInstance failed: 0x" + hr0.ToString("X8"));
                }
                Guid IID_IDxcResult = new Guid("58346cda-dde7-4497-9461-6f87af5e0659");
                Guid IID_IDxcBlob   = new Guid("8ba5fb08-5195-40e2-ac58-0d989c3a0102");
                byte[] bytes = Encoding.UTF8.GetBytes(hlsl);
                GCHandle hb = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                string[] argStrs = { "-T", target, "-E", entry, "-enable-16bit-types", "-O3" };
                IntPtr[] argPtrs = new IntPtr[argStrs.Length];
                for (int i = 0; i < argStrs.Length; i++) argPtrs[i] = Marshal.StringToHGlobalUni(argStrs[i]);
                IntPtr res = IntPtr.Zero, blob = IntPtr.Zero, name = IntPtr.Zero;
                try
                {
                    var buf = new DxcBuffer { Ptr = hb.AddrOfPinnedObject(), Size = (UIntPtr)bytes.Length, Encoding = 65001 };
                    int hr = Vtbl<CompileDel>(_compiler, 3)(_compiler, ref buf, argPtrs, (uint)argPtrs.Length, IntPtr.Zero, ref IID_IDxcResult, out res);
                    if (hr < 0) throw new Exception("DXC Compile failed: 0x" + hr.ToString("X8"));
                    int st; Vtbl<GetStatusDel>(res, 3)(res, out st);
                    Vtbl<GetOutputDel>(res, 7)(res, st == 0 ? 1 : 2, ref IID_IDxcBlob, out blob, out name);
                    if (st != 0) throw new Exception("DXC Error (" + entry + "): " + (blob != IntPtr.Zero ? Marshal.PtrToStringAnsi(Vtbl<GetBufPtrDel>(blob, 3)(blob)) : "unknown"));
                    int len = (int)Vtbl<GetBufSizeDel>(blob, 4)(blob).ToUInt64();
                    byte[] outBytes = new byte[len];
                    Marshal.Copy(Vtbl<GetBufPtrDel>(blob, 3)(blob), outBytes, 0, len);
                    return outBytes;
                }
                finally
                {
                    hb.Free();
                    foreach (var p in argPtrs) Marshal.FreeHGlobal(p);
                    if (name != IntPtr.Zero) Vtbl<ReleaseDel>(name, 2)(name);
                    if (blob != IntPtr.Zero) Vtbl<ReleaseDel>(blob, 2)(blob);
                    if (res != IntPtr.Zero)  Vtbl<ReleaseDel>(res, 2)(res);
                }
            }
        }
    }

    // =========================================================================
    // DX12 Preemption + 4K TAA/Aniso16x/Depth-HiZ/WaveIntrinsics/DXR Engine
    //   Runs TWO SEPARATE ID3D12Devices concurrently to force Windows dxgkrnl
    //   mid-frame GPU preemption (60 Hz) while hammering 4K TAA + TMUs + HiZ + RT!
    // =========================================================================
    internal sealed class Dx12TaaPreemptEngine : IDisposable
    {
        private static readonly Guid IID_ID3D12Device5          = new Guid("8b4f173b-2fea-4b80-8f58-4307191ab95d");
        private static readonly Guid IID_ID3D12CommandQueue     = new Guid("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        private static readonly Guid IID_ID3D12CommandAllocator = new Guid("6102dee4-af59-4b09-b999-b44d73f09b24");
        private static readonly Guid IID_ID3D12GraphicsCmdList4 = new Guid("8754318e-d3a9-4541-98cf-645b50dc4874");
        private static readonly Guid IID_ID3D12RootSignature    = new Guid("c54a6b66-72df-4ee8-8be5-a946a1429214");
        private static readonly Guid IID_ID3D12PipelineState    = new Guid("765a30f3-f624-4c6f-a828-ace948622445");
        private static readonly Guid IID_ID3D12Resource         = new Guid("696442be-a72e-4059-bc79-5b5c98040fad");
        private static readonly Guid IID_ID3D12Fence            = new Guid("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
        private static readonly Guid IID_ID3D12DescriptorHeap   = new Guid("8efb471d-616c-4f49-90f7-127bb763fa51");

        private const int D3D_FEATURE_LEVEL_12_1 = 0xc100;
        private const int D3D12_COMMAND_LIST_TYPE_DIRECT  = 0;
        private const int D3D12_COMMAND_LIST_TYPE_COMPUTE = 2;
        private const int D3D12_HEAP_TYPE_DEFAULT  = 1;
        private const int D3D12_HEAP_TYPE_UPLOAD   = 2;
        private const int D3D12_HEAP_TYPE_READBACK = 3;
        private const int D3D12_RESOURCE_DIMENSION_BUFFER = 1;
        private const int D3D12_RESOURCE_DIMENSION_TEX2D  = 3;
        private const int D3D12_TEXTURE_LAYOUT_UNKNOWN    = 0;
        private const int D3D12_TEXTURE_LAYOUT_ROW_MAJOR  = 1;
        private const int D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET    = 0x1;
        private const int D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL    = 0x2;
        private const int D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS = 0x4;
        private const int D3D12_RESOURCE_STATE_RENDER_TARGET         = 0x4;
        private const int D3D12_RESOURCE_STATE_UNORDERED_ACCESS      = 0x8;
        private const int D3D12_RESOURCE_STATE_DEPTH_WRITE           = 0x10;
        private const int D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE = 0x80;
        private const int D3D12_RESOURCE_STATE_COPY_DEST             = 0x400;
        private const int D3D12_RESOURCE_STATE_COPY_SOURCE           = 0x800;
        private const int D3D12_RESOURCE_STATE_GENERIC_READ          = 0xAC3;
        private const int D3D12_RESOURCE_STATE_RAYTRACING_AS         = 0x400000;
        private const uint DXGI_FORMAT_R32G32B32_FLOAT = 6;
        private const uint DXGI_FORMAT_R16G16B16A16_FLOAT = 10;
        private const uint DXGI_FORMAT_D32_FLOAT = 40;
        private const int D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;

        public const int DXGI_ERROR_DEVICE_HUNG = unchecked((int)0x887A0006);

        [DllImport("d3d12.dll")] private static extern int D3D12CreateDevice(IntPtr pAdapter, int minLevel, ref Guid riid, out IntPtr ppDevice);
        [DllImport("d3d12.dll")] private static extern int D3D12SerializeRootSignature(ref D3D12_ROOT_SIGNATURE_DESC desc, uint ver, out IntPtr blob, out IntPtr err);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateEvent(IntPtr attr, bool manual, bool init, string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);

        [StructLayout(LayoutKind.Sequential)] private struct D3D12_COMMAND_QUEUE_DESC { public int Type, Priority, Flags; public uint NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_DESCRIPTOR_HEAP_DESC { public int Type; public uint NumDescriptors; public int Flags; public uint NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_CPU_DESCRIPTOR_HANDLE { public UIntPtr ptr; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_GPU_DESCRIPTOR_HANDLE { public ulong ptr; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_DESCRIPTOR_RANGE { public int RangeType; public uint NumDescriptors, BaseShaderRegister, RegisterSpace, OffsetInDescriptorsFromTableStart; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_DESCRIPTOR_TABLE { public uint NumDescriptorRanges; public IntPtr pDescriptorRanges; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_CONSTANTS { public uint ShaderRegister, RegisterSpace, Num32BitValues; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_DESCRIPTOR { public uint ShaderRegister, RegisterSpace; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_ROOT_PARAMETER
        {
            [FieldOffset(0)]  public int ParameterType; // 0=TABLE, 1=CONSTS, 3=SRV, 4=UAV
            [FieldOffset(8)]  public D3D12_ROOT_DESCRIPTOR_TABLE Table;
            [FieldOffset(8)]  public D3D12_ROOT_CONSTANTS Constants;
            [FieldOffset(8)]  public D3D12_ROOT_DESCRIPTOR Descriptor;
            [FieldOffset(24)] public int ShaderVisibility;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_STATIC_SAMPLER_DESC
        {
            public int Filter, AddressU, AddressV, AddressW;
            public float MipLODBias; public uint MaxAnisotropy; public int ComparisonFunc, BorderColor;
            public float MinLOD, MaxLOD; public uint ShaderRegister, RegisterSpace; public int ShaderVisibility;
        }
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
        [StructLayout(LayoutKind.Sequential)] private struct DXGI_SAMPLE_DESC { public uint Count, Quality; }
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
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_UAV_BARRIER { public IntPtr pResource; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_RESOURCE_BARRIER { [FieldOffset(0)] public int Type; [FieldOffset(4)] public int Flags; [FieldOffset(8)] public D3D12_RESOURCE_TRANSITION_BARRIER Transition; [FieldOffset(8)] public D3D12_RESOURCE_UAV_BARRIER UAV; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_VIEWPORT { public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_DEPTH_STENCIL_VALUE { public float Depth; public byte Stencil; }
        [StructLayout(LayoutKind.Explicit, Size = 20)]
        private struct D3D12_CLEAR_VALUE { [FieldOffset(0)] public uint Format; [FieldOffset(4)] public D3D12_DEPTH_STENCIL_VALUE DepthStencil; }

        // Delegates
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr BlobPtrDel(IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate UIntPtr BlobSizeDel(IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandQueueDel(IntPtr dev, ref D3D12_COMMAND_QUEUE_DESC desc, ref Guid riid, out IntPtr q);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandAllocatorDel(IntPtr dev, int type, ref Guid riid, out IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateGraphicsPsoDel(IntPtr dev, ref D3D12_GRAPHICS_PIPELINE_STATE_DESC desc, ref Guid riid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateComputePsoDel(IntPtr dev, ref D3D12_COMPUTE_PIPELINE_STATE_DESC desc, ref Guid riid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandListDel(IntPtr dev, uint mask, int type, IntPtr alloc, IntPtr pso, ref Guid riid, out IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateDescHeapDel(IntPtr dev, ref D3D12_DESCRIPTOR_HEAP_DESC desc, ref Guid riid, out IntPtr heap);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GetDescIncSizeDel(IntPtr dev, int heapType);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRootSignatureDel(IntPtr dev, uint mask, IntPtr blob, UIntPtr len, ref Guid riid, out IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CreateSrvDel(IntPtr dev, IntPtr res, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dest);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CreateRtvDel(IntPtr dev, IntPtr res, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dest);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CreateDsvDel(IntPtr dev, IntPtr res, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dest);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommittedResourceDel(IntPtr dev, ref D3D12_HEAP_PROPERTIES hp, int hf, ref D3D12_RESOURCE_DESC rd, int st, IntPtr clr, ref Guid riid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFenceDel(IntPtr dev, ulong init, int flags, ref Guid riid, out IntPtr fence);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDeviceRemovedReasonDel(IntPtr dev);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetCpuHandleDel(IntPtr heap, out D3D12_CPU_DESCRIPTOR_HANDLE handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetGpuHandleDel(IntPtr heap, out D3D12_GPU_DESCRIPTOR_HANDLE handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ExecuteCommandListsDel(IntPtr q, uint num, [In] IntPtr[] lists);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueueSignalDel(IntPtr q, IntPtr fence, ulong val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AllocResetDel(IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListCloseDel(IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListResetDel(IntPtr list, IntPtr alloc, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DrawInstancedDel(IntPtr list, uint vpi, uint ic, uint sv, uint si);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr list, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void IASetTopologyDel(IntPtr list, int topo);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void RSSetViewportsDel(IntPtr list, uint num, [In] D3D12_VIEWPORT[] vps);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void RSSetScissorDel(IntPtr list, uint num, [In] D3D12_RECT[] rects);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetPsoDel(IntPtr list, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResourceBarrierDel(IntPtr list, uint num, ref D3D12_RESOURCE_BARRIER barrier);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetDescHeapsDel(IntPtr list, uint num, [In] IntPtr[] heaps);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootSigDel(IntPtr list, IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootDescTableDel(IntPtr list, uint idx, D3D12_GPU_DESCRIPTOR_HANDLE baseH);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRoot32BitConstsDel(IntPtr list, uint idx, uint num, IntPtr src, uint off);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootUavDel(IntPtr list, uint idx, ulong gpuVa);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OMSetRtvsDel(IntPtr list, uint num, [In] D3D12_CPU_DESCRIPTOR_HANDLE[] rtvs, int single, ref D3D12_CPU_DESCRIPTOR_HANDLE dsv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ClearDsvDel(IntPtr list, D3D12_CPU_DESCRIPTOR_HANDLE dsv, int flags, float depth, byte stencil, uint numRects, IntPtr rects);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetGpuVaDel(IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong FenceGetCompletedDel(IntPtr fence);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FenceSetEventDel(IntPtr fence, ulong val, IntPtr ev);

        private const uint W = 3840, H = 2160; // Full 4K TAA + Depth/HiZ!
        private IntPtr _dev;
        private IntPtr _qDirect, _allocDirect, _listDirect, _fenceDirect, _evDirect;
        private IntPtr _qAsync,  _allocAsync,  _listAsync,  _fenceAsync,  _evAsync;
        private ulong _fvDirect = 0, _fvAsync = 0;

        private IntPtr _rootSig, _rtvHeap, _dsvHeap, _srvHeap;
        private uint _rtvInc, _srvInc;
        private D3D12_CPU_DESCRIPTOR_HANDLE _rtv0, _rtv1, _dsvHandle;
        private D3D12_GPU_DESCRIPTOR_HANDLE _srvGpu0, _srvGpu1;
        private IntPtr _rt0, _rt1, _depthTex, _bufAsync;
        private ulong _vaAsync;

        private IntPtr _pso1WaveUltra, _psoWaveIntrinsics, _psoTaa4K;
        private int _ping = 0;

        private static T Vtbl<T>(IntPtr o, int idx) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), idx * IntPtr.Size), typeof(T)) as T; }
        private static void SafeRelease(ref IntPtr p) { if (p != IntPtr.Zero) { Vtbl<ReleaseDel>(p, 2)(p); p = IntPtr.Zero; } }
        private static void ThrowIfFailed(int hr, string name) { if (hr < 0) throw new Exception(string.Format("{0} failed: 0x{1:X8}", name, hr)); }

        public Dx12TaaPreemptEngine()
        {
            Guid iidDev5 = IID_ID3D12Device5;
            ThrowIfFailed(D3D12CreateDevice(IntPtr.Zero, D3D_FEATURE_LEVEL_12_1, ref iidDev5, out _dev), "CreateDevice5");
            CreateQueue(D3D12_COMMAND_LIST_TYPE_DIRECT,  out _qDirect, out _allocDirect, out _listDirect, out _fenceDirect, out _evDirect);
            CreateQueue(D3D12_COMMAND_LIST_TYPE_COMPUTE, out _qAsync,  out _allocAsync,  out _listAsync,  out _fenceAsync,  out _evAsync);

            // Root Signature: Param 0 = 4x 32-bit constants (b0), Param 1 = SRV table (t0 = 4K TAA history tex), Param 2 = Root UAV (u0)
            // Static Sampler s0 = 16x Anisotropic Wrap!
            var range = new D3D12_DESCRIPTOR_RANGE { RangeType = 0 /*SRV*/, NumDescriptors = 1, BaseShaderRegister = 0, OffsetInDescriptorsFromTableStart = 0 };
            GCHandle hRange = GCHandle.Alloc(range, GCHandleType.Pinned);
            var rparams = new D3D12_ROOT_PARAMETER[3];
            rparams[0] = new D3D12_ROOT_PARAMETER { ParameterType = 1, Constants  = new D3D12_ROOT_CONSTANTS  { ShaderRegister = 0, Num32BitValues = 4 }, ShaderVisibility = 0 };
            rparams[1] = new D3D12_ROOT_PARAMETER { ParameterType = 0, Table      = new D3D12_ROOT_DESCRIPTOR_TABLE { NumDescriptorRanges = 1, pDescriptorRanges = hRange.AddrOfPinnedObject() }, ShaderVisibility = 0 };
            rparams[2] = new D3D12_ROOT_PARAMETER { ParameterType = 4, Descriptor = new D3D12_ROOT_DESCRIPTOR { ShaderRegister = 0 }, ShaderVisibility = 0 };
            var samp = new D3D12_STATIC_SAMPLER_DESC { Filter = 0x55 /*ANISOTROPIC*/, AddressU = 1, AddressV = 1, AddressW = 1, MaxAnisotropy = 16, ComparisonFunc = 1, MaxLOD = float.MaxValue, ShaderRegister = 0, ShaderVisibility = 0 };
            GCHandle hParams = GCHandle.Alloc(rparams, GCHandleType.Pinned);
            GCHandle hSamp   = GCHandle.Alloc(samp, GCHandleType.Pinned);
            IntPtr sigBlob = IntPtr.Zero, errBlob = IntPtr.Zero;
            try
            {
                var rsDesc = new D3D12_ROOT_SIGNATURE_DESC { NumParameters = 3, pParameters = hParams.AddrOfPinnedObject(), NumStaticSamplers = 1, pStaticSamplers = hSamp.AddrOfPinnedObject() };
                ThrowIfFailed(D3D12SerializeRootSignature(ref rsDesc, 1, out sigBlob, out errBlob), "SerializeRS");
                Guid iidRs = IID_ID3D12RootSignature;
                ThrowIfFailed(Vtbl<CreateRootSignatureDel>(_dev, 16)(_dev, 0, Vtbl<BlobPtrDel>(sigBlob, 3)(sigBlob), Vtbl<BlobSizeDel>(sigBlob, 4)(sigBlob), ref iidRs, out _rootSig), "CreateRS");
            }
            finally { hRange.Free(); hParams.Free(); hSamp.Free(); SafeRelease(ref sigBlob); SafeRelease(ref errBlob); }

            // 4K FP16 Ping-Pong Render Targets (64 MB each!) + 4K D32 Depth Buffer (32 MB, HiZ enabled!)
            _rt0 = CreateTex2D(W, H, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET, D3D12_RESOURCE_STATE_RENDER_TARGET, IntPtr.Zero);
            _rt1 = CreateTex2D(W, H, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET, D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE, IntPtr.Zero);
            var clr = new D3D12_CLEAR_VALUE { Format = DXGI_FORMAT_D32_FLOAT, DepthStencil = new D3D12_DEPTH_STENCIL_VALUE { Depth = 1.0f } };
            GCHandle hClr = GCHandle.Alloc(clr, GCHandleType.Pinned);
            try { _depthTex = CreateTex2D(W, H, DXGI_FORMAT_D32_FLOAT, D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL, D3D12_RESOURCE_STATE_DEPTH_WRITE, hClr.AddrOfPinnedObject()); }
            finally { hClr.Free(); }

            Guid iidHeap = IID_ID3D12DescriptorHeap;
            var rtvHd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 2 /*RTV*/, NumDescriptors = 2 };
            ThrowIfFailed(Vtbl<CreateDescHeapDel>(_dev, 14)(_dev, ref rtvHd, ref iidHeap, out _rtvHeap), "CreateRtvHeap");
            _rtvInc = Vtbl<GetDescIncSizeDel>(_dev, 15)(_dev, 2);
            Vtbl<GetCpuHandleDel>(_rtvHeap, 9)(_rtvHeap, out _rtv0);
            _rtv1 = new D3D12_CPU_DESCRIPTOR_HANDLE { ptr = new UIntPtr(_rtv0.ptr.ToUInt64() + _rtvInc) };
            Vtbl<CreateRtvDel>(_dev, 20)(_dev, _rt0, IntPtr.Zero, _rtv0);
            Vtbl<CreateRtvDel>(_dev, 20)(_dev, _rt1, IntPtr.Zero, _rtv1);

            var dsvHd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 3 /*DSV*/, NumDescriptors = 1 };
            ThrowIfFailed(Vtbl<CreateDescHeapDel>(_dev, 14)(_dev, ref dsvHd, ref iidHeap, out _dsvHeap), "CreateDsvHeap");
            Vtbl<GetCpuHandleDel>(_dsvHeap, 9)(_dsvHeap, out _dsvHandle);
            Vtbl<CreateDsvDel>(_dev, 21)(_dev, _depthTex, IntPtr.Zero, _dsvHandle);

            var srvHd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 0 /*CBV_SRV_UAV*/, NumDescriptors = 2, Flags = 1 /*SHADER_VISIBLE*/ };
            ThrowIfFailed(Vtbl<CreateDescHeapDel>(_dev, 14)(_dev, ref srvHd, ref iidHeap, out _srvHeap), "CreateSrvHeap");
            _srvInc = Vtbl<GetDescIncSizeDel>(_dev, 15)(_dev, 0);
            D3D12_CPU_DESCRIPTOR_HANDLE srvCpu0; Vtbl<GetCpuHandleDel>(_srvHeap, 9)(_srvHeap, out srvCpu0);
            var srvCpu1 = new D3D12_CPU_DESCRIPTOR_HANDLE { ptr = new UIntPtr(srvCpu0.ptr.ToUInt64() + _srvInc) };
            Vtbl<CreateSrvDel>(_dev, 18)(_dev, _rt0, IntPtr.Zero, srvCpu0);
            Vtbl<CreateSrvDel>(_dev, 18)(_dev, _rt1, IntPtr.Zero, srvCpu1);
            Vtbl<GetGpuHandleDel>(_srvHeap, 10)(_srvHeap, out _srvGpu0);
            _srvGpu1 = new D3D12_GPU_DESCRIPTOR_HANDLE { ptr = _srvGpu0.ptr + _srvInc };

            // 64 MB Async Compute UAV buffer
            var hp = new D3D12_HEAP_PROPERTIES { Type = D3D12_HEAP_TYPE_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC { Dimension = D3D12_RESOURCE_DIMENSION_BUFFER, Width = 64UL * 1024 * 1024, Height = 1, DepthOrArraySize = 1, MipLevels = 1, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR, Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS };
            Guid iidRes = IID_ID3D12Resource;
            ThrowIfFailed(Vtbl<CreateCommittedResourceDel>(_dev, 27)(_dev, ref hp, 0, ref rd, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, IntPtr.Zero, ref iidRes, out _bufAsync), "CreateAsyncBuf");
            _vaAsync = Vtbl<GetGpuVaDel>(_bufAsync, 11)(_bufAsync);

            _pso1WaveUltra     = CreateCS65(Shader1WaveUltra);
            _psoWaveIntrinsics = CreateCS65(ShaderWaveIntrinsics);
            _psoTaa4K          = CreateGfx65(ShaderTaa4K);
        }

        private void CreateQueue(int type, out IntPtr q, out IntPtr alloc, out IntPtr list, out IntPtr fence, out IntPtr ev)
        {
            Guid iidQ = IID_ID3D12CommandQueue, iidA = IID_ID3D12CommandAllocator, iidL = IID_ID3D12GraphicsCmdList4, iidF = IID_ID3D12Fence;
            var qd = new D3D12_COMMAND_QUEUE_DESC { Type = type };
            ThrowIfFailed(Vtbl<CreateCommandQueueDel>(_dev, 8)(_dev, ref qd, ref iidQ, out q), "CreateQueue");
            ThrowIfFailed(Vtbl<CreateCommandAllocatorDel>(_dev, 9)(_dev, type, ref iidA, out alloc), "CreateAlloc");
            ThrowIfFailed(Vtbl<CreateCommandListDel>(_dev, 12)(_dev, 0, type, alloc, IntPtr.Zero, ref iidL, out list), "CreateList");
            ThrowIfFailed(Vtbl<ListCloseDel>(list, 9)(list), "CloseList");
            ThrowIfFailed(Vtbl<CreateFenceDel>(_dev, 36)(_dev, 0, 0, ref iidF, out fence), "CreateFence");
            ev = CreateEvent(IntPtr.Zero, false, false, null);
        }

        private IntPtr CreateTex2D(uint w, uint h, uint fmt, int flags, int state, IntPtr clr)
        {
            var hp = new D3D12_HEAP_PROPERTIES { Type = D3D12_HEAP_TYPE_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC { Dimension = D3D12_RESOURCE_DIMENSION_TEX2D, Width = w, Height = h, DepthOrArraySize = 1, MipLevels = 1, Format = fmt, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN, Flags = flags };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            ThrowIfFailed(Vtbl<CreateCommittedResourceDel>(_dev, 27)(_dev, ref hp, 0, ref rd, state, clr, ref iid, out res), "CreateTex2D");
            return res;
        }

        private IntPtr CreateCS65(string hlsl)
        {
            byte[] dxil = DxcHelper.Compile65(hlsl, "CSMain", "cs_6_5");
            GCHandle h = GCHandle.Alloc(dxil, GCHandleType.Pinned);
            try
            {
                var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = _rootSig, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = h.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)dxil.Length } };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                ThrowIfFailed(Vtbl<CreateComputePsoDel>(_dev, 11)(_dev, ref desc, ref iid, out pso), "CreateCS65");
                return pso;
            }
            finally { h.Free(); }
        }

        private IntPtr CreateGfx65(string hlsl)
        {
            byte[] vs = DxcHelper.Compile65(hlsl, "VSMain", "vs_6_5"), ps = DxcHelper.Compile65(hlsl, "PSMain", "ps_6_5");
            GCHandle hvs = GCHandle.Alloc(vs, GCHandleType.Pinned), hps = GCHandle.Alloc(ps, GCHandleType.Pinned);
            try
            {
                var blend = new D3D12_BLEND_DESC { RenderTarget = new D3D12_RENDER_TARGET_BLEND_DESC[8] };
                blend.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC { BlendEnable = 0, RenderTargetWriteMask = 0xF };
                var rast = new D3D12_RASTERIZER_DESC { FillMode = 3, CullMode = 1, DepthClipEnable = 1 };
                var ds = new D3D12_DEPTH_STENCIL_DESC { DepthEnable = 1, DepthWriteMask = 1, DepthFunc = 4 /*LESS_EQUAL*/ };
                var rtvFormats = new uint[8]; rtvFormats[0] = DXGI_FORMAT_R16G16B16A16_FLOAT;
                var desc = new D3D12_GRAPHICS_PIPELINE_STATE_DESC
                {
                    pRootSignature = _rootSig,
                    VS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hvs.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)vs.Length },
                    PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hps.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)ps.Length },
                    BlendState = blend, SampleMask = 0xFFFFFFFF, RasterizerState = rast, DepthStencilState = ds,
                    PrimitiveTopologyType = 3, NumRenderTargets = 1, RTVFormats = rtvFormats, DSVFormat = DXGI_FORMAT_D32_FLOAT,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }
                };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                ThrowIfFailed(Vtbl<CreateGraphicsPsoDel>(_dev, 10)(_dev, ref desc, ref iid, out pso), "CreateGfx65");
                return pso;
            }
            finally { hvs.Free(); hps.Free(); }
        }

        // 1) Ultra-minimal 1-Wave32 pure-ADD shader (~55-85W -> tests absolute fused Fmax ceiling!)
        private const string Shader1WaveUltra = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> outBuf : register(u0);
[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    float x = (float)(id.x + (seed & 255u)) * 0.001f;
    [loop]
    for (uint i = 0; i < iters; i++) { x = x * 0.9999f + 0.0001f; }
    if (id.x == 0u) outBuf[seed & 1023u] = float4(x, x, x, 1);
}";

        // 2) SM 6.5 Wave Intrinsics (WaveActiveSum, WaveReadLaneAt, WavePrefixSum) + FP16 Dual-Issue
        private const string ShaderWaveIntrinsics = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> outBuf : register(u0);
[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint lane = WaveGetLaneIndex();
    float16_t4 v = float16_t4((float16_t)(lane * 0.03f), (float16_t)((seed & 63u) * 0.01f), 0.5h, 1.0h);
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        float s = WaveActiveSum((float)v.x);
        float nb = WaveReadLaneAt((float)v.y, (lane + i) & 31u);
        uint ballot = WaveActiveBallot(nb > 0.25f).x;
        v.x = frac(abs(v.x + (float16_t)(s * 0.01f)));
        v.y = frac(abs(v.y + (float16_t)(nb * 0.5f) + (float16_t)((ballot & 15u) * 0.01f)));
        v.z = rsqrt(abs(v.x * v.x + v.y * v.y) + 0.25h);
    }
    outBuf[id.x & 1048575u] = float4((float)v.x, (float)v.y, (float)v.z, (float)v.w);
}";

        // 3) 4K FP16 TAA-Style History Ping-Pong + 16x Anisotropic Filtering + Depth/HiZ + QuadReadAcross!
        private const string ShaderTaa4K = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
Texture2D<float4> historyTex : register(t0);
SamplerState aniso16 : register(s0);
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VSOut VSMain(uint vid : SV_VertexID)
{
    uint qid = vid / 6u, cid = vid % 6u;
    uint h = qid * 1664525u + seed * 1013904223u;
    float z = 0.05f + ((float)(h & 1023u) / 1023.0f) * 0.9f;
    float2 corner = (cid==0u) ? float2(-1,-1) : (cid==1u||cid==3u) ? float2(1,-1) : (cid==2u||cid==5u) ? float2(-1,1) : float2(1,1);
    VSOut o; o.pos = float4(corner.x, corner.y, z, 1.0f); o.uv = corner * 0.5f + 0.5f; return o;
}
float4 PSMain(VSOut i) : SV_Target
{
    float2 uv = i.uv;
    float2 jitter = float2(((float)(seed & 15u) - 7.5f) * 0.00026f, ((float)((seed >> 4) & 15u) - 7.5f) * 0.00046f);
    float4 c = historyTex.Sample(aniso16, uv + jitter);
    float4 cMin = c, cMax = c;
    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            float4 tap = historyTex.Sample(aniso16, uv + float2(dx * 0.00026f, dy * 0.00046f));
            cMin = min(cMin, tap); cMax = max(cMax, tap);
        }
    }
    float4 qx = QuadReadAcrossX(c), qy = QuadReadAcrossY(c);
    float4 cur = float4(sin(uv.x * 30.0f + (float)(seed & 255u) * 0.05f) * 0.5f + 0.5f, cos(uv.y * 30.0f) * 0.5f + 0.5f, (qx.x + qy.y) * 0.5f, 1.0f);
    float4 clamped = clamp(c, cMin, cMax);
    return lerp(clamped, cur, 0.1f);
}";

        public int CheckDeviceRemoved() { return Vtbl<GetDeviceRemovedReasonDel>(_dev, 37)(_dev); }

        private int WaitFence(IntPtr q, IntPtr fence, IntPtr ev, ref ulong val)
        {
            val++;
            int hr = Vtbl<QueueSignalDel>(q, 14)(q, fence, val);
            if (hr < 0) { int r = CheckDeviceRemoved(); return r != 0 ? r : hr; }
            if (Vtbl<FenceGetCompletedDel>(fence, 8)(fence) < val)
            {
                Vtbl<FenceSetEventDel>(fence, 9)(fence, val, ev);
                if (WaitForSingleObject(ev, 5000) != 0) { int rem = CheckDeviceRemoved(); return rem != 0 ? rem : DXGI_ERROR_DEVICE_HUNG; }
            }
            return CheckDeviceRemoved();
        }

        public void Run1WaveUltra(uint iters, uint seed, out int tdrHr)
        {
            Vtbl<AllocResetDel>(_allocAsync, 8)(_allocAsync);
            Vtbl<ListResetDel>(_listAsync, 10)(_listAsync, _allocAsync, IntPtr.Zero);
            Vtbl<SetRootSigDel>(_listAsync, 29)(_listAsync, _rootSig);
            Vtbl<SetPsoDel>(_listAsync, 25)(_listAsync, _pso1WaveUltra);
            uint[] c = { iters, seed, 0, 0 };
            GCHandle h = GCHandle.Alloc(c, GCHandleType.Pinned);
            try { Vtbl<SetRoot32BitConstsDel>(_listAsync, 35)(_listAsync, 0, 4, h.AddrOfPinnedObject(), 0); } finally { h.Free(); }
            Vtbl<SetRootUavDel>(_listAsync, 41)(_listAsync, 2, _vaAsync);
            Vtbl<DispatchDel>(_listAsync, 14)(_listAsync, 1, 1, 1);
            Vtbl<ListCloseDel>(_listAsync, 9)(_listAsync);
            Vtbl<ExecuteCommandListsDel>(_qAsync, 10)(_qAsync, 1, new[] { _listAsync });
            tdrHr = WaitFence(_qAsync, _fenceAsync, _evAsync, ref _fvAsync);
        }

        // Full 4K TAA History Ping-Pong + 16x Aniso + Depth/HiZ + Concurrent Wave Intrinsics Compute!
        public void Run4KTaaAndWaveIntrinsics(uint overdrawLayers, uint asyncGroups, uint asyncIters, uint seed, out int tdrHr)
        {
            IntPtr dstRt = (_ping == 0) ? _rt0 : _rt1;
            IntPtr srcRt = (_ping == 0) ? _rt1 : _rt0;
            var dstRtv   = (_ping == 0) ? _rtv0 : _rtv1;
            var srcSrv   = (_ping == 0) ? _srvGpu1 : _srvGpu0;
            _ping ^= 1;

            Vtbl<AllocResetDel>(_allocDirect, 8)(_allocDirect);
            Vtbl<ListResetDel>(_listDirect, 10)(_listDirect, _allocDirect, IntPtr.Zero);
            Vtbl<ClearDsvDel>(_listDirect, 47)(_listDirect, _dsvHandle, 1 /*DEPTH*/, 1.0f, 0, 0, IntPtr.Zero);
            Vtbl<SetDescHeapsDel>(_listDirect, 28)(_listDirect, 1, new[] { _srvHeap });
            Vtbl<SetRootSigDel>(_listDirect, 30)(_listDirect, _rootSig);
            Vtbl<SetPsoDel>(_listDirect, 25)(_listDirect, _psoTaa4K);
            Vtbl<RSSetViewportsDel>(_listDirect, 21)(_listDirect, 1, new[] { new D3D12_VIEWPORT { Width = W, Height = H, MinDepth = 0, MaxDepth = 1 } });
            Vtbl<RSSetScissorDel>(_listDirect, 22)(_listDirect, 1, new[] { new D3D12_RECT { right = (int)W, bottom = (int)H } });
            Vtbl<OMSetRtvsDel>(_listDirect, 46)(_listDirect, 1, new[] { dstRtv }, 0, ref _dsvHandle);
            Vtbl<IASetTopologyDel>(_listDirect, 20)(_listDirect, D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            uint[] c = { 1, seed, 0, 0 };
            GCHandle h = GCHandle.Alloc(c, GCHandleType.Pinned);
            try { Vtbl<SetRoot32BitConstsDel>(_listDirect, 36)(_listDirect, 0, 4, h.AddrOfPinnedObject(), 0); } finally { h.Free(); }
            Vtbl<SetRootDescTableDel>(_listDirect, 32 /*SetGraphicsRootDescTable*/)(_listDirect, 1, srcSrv);
            Vtbl<DrawInstancedDel>(_listDirect, 12)(_listDirect, overdrawLayers * 6u, 1, 0, 0);

            // Swap states for next ping-pong frame
            var bDst = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = dstRt, Subresource = 0xFFFFFFFF, StateBefore = D3D12_RESOURCE_STATE_RENDER_TARGET, StateAfter = D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE } };
            var bSrc = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = srcRt, Subresource = 0xFFFFFFFF, StateBefore = D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE, StateAfter = D3D12_RESOURCE_STATE_RENDER_TARGET } };
            Vtbl<ResourceBarrierDel>(_listDirect, 26)(_listDirect, 1, ref bDst);
            Vtbl<ResourceBarrierDel>(_listDirect, 26)(_listDirect, 1, ref bSrc);
            Vtbl<ListCloseDel>(_listDirect, 9)(_listDirect);

            // Async Compute: Wave Intrinsics + FP16
            Vtbl<AllocResetDel>(_allocAsync, 8)(_allocAsync);
            Vtbl<ListResetDel>(_listAsync, 10)(_listAsync, _allocAsync, IntPtr.Zero);
            Vtbl<SetRootSigDel>(_listAsync, 29)(_listAsync, _rootSig);
            Vtbl<SetPsoDel>(_listAsync, 25)(_listAsync, _psoWaveIntrinsics);
            uint[] ac = { asyncIters, seed + 99u, 0, 0 };
            GCHandle ha = GCHandle.Alloc(ac, GCHandleType.Pinned);
            try { Vtbl<SetRoot32BitConstsDel>(_listAsync, 35)(_listAsync, 0, 4, ha.AddrOfPinnedObject(), 0); } finally { ha.Free(); }
            Vtbl<SetRootUavDel>(_listAsync, 41)(_listAsync, 2, _vaAsync);
            Vtbl<DispatchDel>(_listAsync, 14)(_listAsync, asyncGroups, 1, 1);
            Vtbl<ListCloseDel>(_listAsync, 9)(_listAsync);

            Vtbl<ExecuteCommandListsDel>(_qDirect, 10)(_qDirect, 1, new[] { _listDirect });
            Vtbl<ExecuteCommandListsDel>(_qAsync,  10)(_qAsync,  1, new[] { _listAsync });

            int h1 = WaitFence(_qDirect, _fenceDirect, _evDirect, ref _fvDirect);
            int h2 = WaitFence(_qAsync,  _fenceAsync,  _evAsync,  ref _fvAsync);
            tdrHr = h1 != 0 ? h1 : h2;
        }

        public void Dispose()
        {
            if (_evDirect != IntPtr.Zero) CloseHandle(_evDirect);
            if (_evAsync  != IntPtr.Zero) CloseHandle(_evAsync);
            SafeRelease(ref _psoTaa4K); SafeRelease(ref _psoWaveIntrinsics); SafeRelease(ref _pso1WaveUltra);
            SafeRelease(ref _bufAsync); SafeRelease(ref _depthTex); SafeRelease(ref _rt1); SafeRelease(ref _rt0);
            SafeRelease(ref _srvHeap); SafeRelease(ref _dsvHeap); SafeRelease(ref _rtvHeap); SafeRelease(ref _rootSig);
            SafeRelease(ref _fenceAsync);  SafeRelease(ref _listAsync);  SafeRelease(ref _allocAsync);  SafeRelease(ref _qAsync);
            SafeRelease(ref _fenceDirect); SafeRelease(ref _listDirect); SafeRelease(ref _allocDirect); SafeRelease(ref _qDirect);
            SafeRelease(ref _dev);
        }
    }

    public static class Program
    {
        private class PhaseStats
        {
            public string Name;
            public int SampleCount, PeakGfxClk, Peak250msGfxClk, PeakPowerW, PeakVoltageMv, PeakHotspotC, PeakMemTempC;
            public int MinVoltageUnderLoadMv = 9999;
            public double SumGfxClk, SumPowerW, SumGpuUtil;
            public int SamplesOver3200, SamplesOver3300, SamplesOver3400;
        }

        private static readonly object SampleLock = new object();
        private static readonly List<AdlTelemetry.Sample> AllSamples = new List<AdlTelemetry.Sample>();
        private static volatile string CurrentPhase = "Idle";
        private static volatile bool StopTelemetry = false;
        private static volatile bool StopPreemptor = false;
        private static volatile int PreemptorTdrHr = 0;
        private static long PreemptBursts = 0;

        public static int Run(string[] args) { return Main(args); }

        static int Main(string[] args)
        {
            int durationSec = 90;
            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--duration" || args[i] == "-d") && i + 1 < args.Length) int.TryParse(args[++i], out durationSec);
                else if (args[i] == "--quick") durationSec = 40;
            }
            string csvPath = Path.Combine(Environment.CurrentDirectory, string.Format("dx12_preempt_taa_log_{0:yyyyMMdd_HHmmss}.csv", DateTime.Now));

            Console.WriteLine("=====================================================================================================");
            Console.WriteLine("  AMD RDNA4 DUAL-DEVICE PREEMPTION + 4K TAA/ANISO-16x/DEPTH-HiZ + 1-WAVE32 ULTRA-CEILING CATCHER");
            Console.WriteLine("  2 Independent ID3D12Devices fighting for GPU preemption (60Hz) + 4K FP16 TAA + Wave Intrinsics");
            Console.WriteLine("=====================================================================================================");

            using (var adl = new AdlTelemetry())
            using (var devA = new Dx12TaaPreemptEngine())
            using (var devB = new Dx12TaaPreemptEngine()) // INDEPENDENT 2nd DX12 DEVICE (forces dxgkrnl preemption!)
            using (var csvWriter = new StreamWriter(csvPath, false, Encoding.UTF8))
            {
                csvWriter.WriteLine("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,MemActivityPct,VoltageMv,BoardPowerW,EdgeTempC,HotspotTempC,MemTempC,FanRpm");
                csvWriter.Flush();
                Console.WriteLine("GPU (ADL2)     : " + (adl.Available ? adl.AdapterName : "ADL2 unavailable"));
                Console.WriteLine("CSV log (live) : " + csvPath);
                Console.WriteLine();

                var globalSw = Stopwatch.StartNew();
                int flushCtr = 0;
                var telemetryThread = new Thread(() =>
                {
                    while (!StopTelemetry)
                    {
                        AdlTelemetry.Sample s;
                        if (adl.TryRead(globalSw.Elapsed.TotalSeconds, CurrentPhase, out s))
                        {
                            lock (SampleLock)
                            {
                                AllSamples.Add(s);
                                csvWriter.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                    "{0:F3},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11}",
                                    s.TimeSec, s.Phase, s.GfxClkMHz, s.MemClkMHz, s.GfxActivityPct, s.MemActivityPct,
                                    s.VoltageMv, s.BoardPowerW, s.EdgeTempC, s.HotspotTempC, s.MemTempC, s.FanRpm));
                                if (++flushCtr >= 10) { csvWriter.Flush(); flushCtr = 0; }
                            }
                        }
                        Thread.Sleep(50);
                    }
                    lock (SampleLock) { csvWriter.Flush(); }
                }) { IsBackground = true };
                telemetryThread.Start();

                var phaseOrder = new List<string>();
                int tdrHr = 0;

                try
                {
                    // Phase 1: 1-Wave32 Ultra-Ceiling Probe (pure ADD, 32 threads -> can we break 3343 -> 3450 MHz?)
                    RunPhase(phaseOrder, "1Wave32-Ultra", 10, (ref int hr) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 1;
                        while (sw.Elapsed.TotalSeconds < 10 && hr == 0)
                            devA.Run1WaveUltra(65536, seed++, out hr);
                    }, ref tdrHr);

                    // Launch Device B on a background thread: fires 60Hz (every 16ms) independent DX12 Graphics+Compute preemptions!
                    var preemptThread = new Thread(() =>
                    {
                        uint seedB = 70000;
                        while (!StopPreemptor && PreemptorTdrHr == 0)
                        {
                            int hrB;
                            devB.Run4KTaaAndWaveIntrinsics(2, 1024, 24, seedB++, out hrB);
                            Interlocked.Increment(ref PreemptBursts);
                            if (hrB != 0) { PreemptorTdrHr = hrB; break; }
                            Thread.Sleep(15); // ~60 Hz preemption cadence (simulates 2nd-monitor video/browser/Discord!)
                        }
                    }) { IsBackground = true };
                    preemptThread.Start();

                    // Phase 2: Dual-Device Preemption + 4K TAA/Aniso16x/HiZ + 1-Wave32 Boost <-> Shock Chaos!
                    RunPhase(phaseOrder, "DualDev-TAA-Chaos", durationSec, (ref int hr) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 1000;
                        var rng = new Random(9070);
                        while (sw.Elapsed.TotalSeconds < durationSec && hr == 0 && PreemptorTdrHr == 0)
                        {
                            // 500-900ms high-boost climb (1-Wave32) while Device B preempts at 60 Hz!
                            int climbMs = rng.Next(450, 850);
                            var csw = Stopwatch.StartNew();
                            while (csw.ElapsedMilliseconds < climbMs && sw.Elapsed.TotalSeconds < durationSec && hr == 0 && PreemptorTdrHr == 0)
                                devA.Run1WaveUltra(32768, seed++, out hr);
                            if (sw.Elapsed.TotalSeconds >= durationSec || hr != 0 || PreemptorTdrHr != 0) break;

                            // 80-200ms 4K FP16 TAA + 16x Aniso + Depth/HiZ + Wave Intrinsics Heavy Slam while Device B preempts!
                            int shockMs = rng.Next(80, 200);
                            var ssw = Stopwatch.StartNew();
                            while (ssw.ElapsedMilliseconds < shockMs && sw.Elapsed.TotalSeconds < durationSec && hr == 0 && PreemptorTdrHr != 0 == false)
                                devA.Run4KTaaAndWaveIntrinsics(12, 8192, 64, seed++, out hr);
                        }
                        if (hr == 0 && PreemptorTdrHr != 0) hr = PreemptorTdrHr;
                    }, ref tdrHr);

                    StopPreemptor = true;
                    preemptThread.Join(3000);
                }
                finally
                {
                    StopPreemptor = true;
                    StopTelemetry = true;
                    telemetryThread.Join(1000);
                }

                Console.WriteLine("Device B 60Hz Preemption Bursts: " + PreemptBursts);
                PrintSummary(phaseOrder, tdrHr);
                return tdrHr != 0 ? 2 : 0;
            }
        }

        private delegate void PhaseBody(ref int hr);
        private static void RunPhase(List<string> order, string name, int sec, PhaseBody body, ref int tdrHr)
        {
            if (tdrHr != 0) return;
            order.Add(name); CurrentPhase = name;
            Console.Write(string.Format("Running {0,-19} ({1}s)... ", name, sec));
            body(ref tdrHr);
            Console.WriteLine(tdrHr != 0 ? string.Format("TDR CAUGHT! 0x{0:X8}", tdrHr) : "OK");
        }

        private static void PrintSummary(List<string> phaseOrder, int tdrHr)
        {
            List<AdlTelemetry.Sample> snap;
            lock (SampleLock) { snap = new List<AdlTelemetry.Sample>(AllSamples); }
            Console.WriteLine();
            Console.WriteLine("=====================================================================================================================");
            Console.WriteLine(string.Format("{0,-18} | {1,6} | {2,7} | {3,6} | {4,5} | {5,6} | {6,6} | {7,9} | {8,9} | {9,13}",
                "Phase", "Peak", "250msPk", "AvgClk", "Util%", "AvgPwr", "PkPwr", "Min-Pk mV", "Hot/MemC", ">=3200/3300"));
            Console.WriteLine("---------------------------------------------------------------------------------------------------------------------");
            int globalPeak = 0, globalPeak250 = 0, total3200 = 0, total3300 = 0, total3400 = 0;
            foreach (string p in phaseOrder)
            {
                var ps = snap.FindAll(x => x.Phase == p);
                if (ps.Count == 0) continue;
                var st = new PhaseStats { Name = p, SampleCount = ps.Count };
                for (int i = 0; i < ps.Count; i++)
                {
                    var s = ps[i];
                    if (s.GfxClkMHz > st.PeakGfxClk) st.PeakGfxClk = s.GfxClkMHz;
                    if (s.BoardPowerW > st.PeakPowerW) st.PeakPowerW = s.BoardPowerW;
                    if (s.VoltageMv > st.PeakVoltageMv) st.PeakVoltageMv = s.VoltageMv;
                    if (s.VoltageMv > 0 && s.VoltageMv < st.MinVoltageUnderLoadMv) st.MinVoltageUnderLoadMv = s.VoltageMv;
                    if (s.HotspotTempC > st.PeakHotspotC) st.PeakHotspotC = s.HotspotTempC;
                    if (s.MemTempC > st.PeakMemTempC) st.PeakMemTempC = s.MemTempC;
                    st.SumGfxClk += s.GfxClkMHz; st.SumPowerW += s.BoardPowerW; st.SumGpuUtil += s.GfxActivityPct;
                    if (s.GfxClkMHz >= 3200) st.SamplesOver3200++;
                    if (s.GfxClkMHz >= 3300) st.SamplesOver3300++;
                    if (s.GfxClkMHz >= 3400) st.SamplesOver3400++;
                    if (i >= 4) { int avg250 = (ps[i].GfxClkMHz + ps[i - 1].GfxClkMHz + ps[i - 2].GfxClkMHz + ps[i - 3].GfxClkMHz + ps[i - 4].GfxClkMHz) / 5; if (avg250 > st.Peak250msGfxClk) st.Peak250msGfxClk = avg250; }
                }
                if (st.Peak250msGfxClk == 0) st.Peak250msGfxClk = st.PeakGfxClk;
                if (st.MinVoltageUnderLoadMv == 9999) st.MinVoltageUnderLoadMv = st.PeakVoltageMv;
                if (st.PeakGfxClk > globalPeak) globalPeak = st.PeakGfxClk;
                if (st.Peak250msGfxClk > globalPeak250) globalPeak250 = st.Peak250msGfxClk;
                total3200 += st.SamplesOver3200; total3300 += st.SamplesOver3300; total3400 += st.SamplesOver3400;
                string vRange = string.Format("{0,4}-{1,-4}", st.MinVoltageUnderLoadMv, st.PeakVoltageMv);
                string temps = string.Format("{0,2}C/{1,2}C", st.PeakHotspotC, st.PeakMemTempC);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-18} | {1,6} | {2,7} | {3,6:F0} | {4,4:F0}% | {5,5:F0}W | {6,5}W | {7,9} | {8,9} | {9,3}/{10,-3} ({11}ms)",
                    st.Name, st.PeakGfxClk, st.Peak250msGfxClk, st.SumGfxClk / st.SampleCount, st.SumGpuUtil / st.SampleCount,
                    st.SumPowerW / st.SampleCount, st.PeakPowerW, vRange, temps, st.SamplesOver3200, st.SamplesOver3300, st.SamplesOver3300 * 50));
            }
            Console.WriteLine("=====================================================================================================================");
            Console.WriteLine(string.Format("Overall Instant Peak GFXCLK    : {0} MHz", globalPeak));
            Console.WriteLine(string.Format("Overall 250ms Sustained Peak   : {0} MHz", globalPeak250));
            Console.WriteLine(string.Format("Samples >= 3200 / 3300 / 3400  : {0} / {1} / {2} (50ms each)", total3200, total3300, total3400));
            if (tdrHr != 0) Console.WriteLine(string.Format("RESULT: DUAL-DEVICE PREEMPTION / TAA TDR CAUGHT! HRESULT=0x{0:X8}", tdrHr));
            else Console.WriteLine("RESULT: STABLE in this run (no TDR).");
        }
    }
}
