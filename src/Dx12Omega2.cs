using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuTdrBenchOmega2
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
    // DXC SM 6.5 Compiler Wrapper (Steam's dxcompiler.dll + dxil.dll)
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

        private static IntPtr _compiler = IntPtr.Zero;
        private static T Vtbl<T>(IntPtr o, int idx) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), idx * IntPtr.Size), typeof(T)) as T; }

        public static byte[] Compile65(string hlsl, string entry, string target)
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
                if (st != 0)
                    throw new Exception("DXC Error (" + entry + "): " + (blob != IntPtr.Zero ? Marshal.PtrToStringAnsi(Vtbl<GetBufPtrDel>(blob, 3)(blob)) : "unknown"));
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

    // Omega v2: per-frame TLAS ring, real queue overlap, calibrated frame time, DRED, checked HRESULTs, GPU-side verification.
    internal sealed partial class Dx12OmegaEngine : IDisposable
    {
        private static readonly Guid IID_IDXGIFactory4          = new Guid("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
        private static readonly Guid IID_IDXGISwapChain3        = new Guid("94d99bdb-f1f8-4ab0-b236-7da0170edab1");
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
        private const int D3D12_COMMAND_LIST_TYPE_COPY    = 3;
        private const int D3D12_HEAP_TYPE_DEFAULT  = 1;
        private const int D3D12_HEAP_TYPE_UPLOAD   = 2;
        private const int D3D12_HEAP_TYPE_READBACK = 3;
        private const int D3D12_RESOURCE_DIMENSION_BUFFER = 1;
        private const int D3D12_TEXTURE_LAYOUT_ROW_MAJOR  = 1;
        private const int D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS = 0x4;
        private const int D3D12_RESOURCE_STATE_COMMON           = 0;
        private const int D3D12_RESOURCE_STATE_PRESENT          = 0;
        private const int D3D12_RESOURCE_STATE_RENDER_TARGET    = 0x4;
        private const int D3D12_RESOURCE_STATE_UNORDERED_ACCESS = 0x8;
        private const int D3D12_RESOURCE_STATE_COPY_DEST        = 0x400;
        private const int D3D12_RESOURCE_STATE_COPY_SOURCE      = 0x800;
        private const int D3D12_RESOURCE_STATE_GENERIC_READ     = 0xAC3;
        private const int D3D12_RESOURCE_STATE_RAYTRACING_AS    = 0x400000;
        private const uint DXGI_FORMAT_R32G32B32_FLOAT = 6;
        private const uint DXGI_FORMAT_R8G8B8A8_UNORM  = 28;
        private const int D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;
        private const uint DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING = 0x800;
        private const uint DXGI_PRESENT_ALLOW_TEARING = 0x200;
        private const int FramesInFlight = 3;

        public const int DXGI_ERROR_DEVICE_HUNG = unchecked((int)0x887A0006);

        [DllImport("dxgi.dll")]  private static extern int CreateDXGIFactory2(uint Flags, ref Guid riid, out IntPtr ppFactory);
        [DllImport("d3d12.dll")] private static extern int D3D12CreateDevice(IntPtr pAdapter, int minLevel, ref Guid riid, out IntPtr ppDevice);
        [DllImport("d3d12.dll")] private static extern int D3D12SerializeRootSignature(ref D3D12_ROOT_SIGNATURE_DESC desc, uint ver, out IntPtr blob, out IntPtr err);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateEvent(IntPtr attr, bool manual, bool init, string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr p, IntPtr m, IntPtr i, IntPtr lp);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint rem);
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
        [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public UIntPtr wParam; public IntPtr lParam; public uint time; public int ptX, ptY; }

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
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_UAV_BARRIER { public IntPtr pResource; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_RESOURCE_BARRIER { [FieldOffset(0)] public int Type; [FieldOffset(4)] public int Flags; [FieldOffset(8)] public D3D12_RESOURCE_TRANSITION_BARRIER Transition; [FieldOffset(8)] public D3D12_RESOURCE_UAV_BARRIER UAV; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_VIEWPORT { public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_GPU_VIRTUAL_ADDRESS_AND_STRIDE { public ulong StartAddress, StrideInBytes; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC { public ulong Transform3x4; public uint IndexFormat, VertexFormat, IndexCount, VertexCount; public ulong IndexBuffer; public D3D12_GPU_VIRTUAL_ADDRESS_AND_STRIDE VertexBuffer; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RAYTRACING_GEOMETRY_DESC { public int Type, Flags; public D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC Triangles; }
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS { [FieldOffset(0)] public int Type; [FieldOffset(4)] public int Flags; [FieldOffset(8)] public uint NumDescs; [FieldOffset(12)] public int DescsLayout; [FieldOffset(16)] public ulong InstanceDescs; [FieldOffset(16)] public IntPtr pGeometryDescs; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC { public ulong DestAccelerationStructureData; public D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS Inputs; public ulong SourceAccelerationStructureData, ScratchAccelerationStructureData; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO { public ulong ResultDataMaxSizeInBytes, ScratchDataSizeInBytes, UpdateScratchDataSizeInBytes; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RAYTRACING_INSTANCE_DESC { [MarshalAs(UnmanagedType.ByValArray, SizeConst = 12)] public float[] Transform; public uint InstanceIDAndMask, ContributionAndFlags; public ulong AccelerationStructure; }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterfaceDel(IntPtr self, ref Guid riid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr BlobPtrDel(IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate UIntPtr BlobSizeDel(IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateSwapChainForHwndDel(IntPtr fac, IntPtr q, IntPtr hwnd, ref DXGI_SWAP_CHAIN_DESC1 desc, IntPtr fs, IntPtr rest, out IntPtr sc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SwapPresentDel(IntPtr sc, uint sync, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SwapGetBufferDel(IntPtr sc, uint idx, ref Guid riid, out IntPtr buf);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint SwapGetBackBufIdxDel(IntPtr sc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandQueueDel(IntPtr dev, ref D3D12_COMMAND_QUEUE_DESC desc, ref Guid riid, out IntPtr q);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandAllocatorDel(IntPtr dev, int type, ref Guid riid, out IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateGraphicsPsoDel(IntPtr dev, ref D3D12_GRAPHICS_PIPELINE_STATE_DESC desc, ref Guid riid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateComputePsoDel(IntPtr dev, ref D3D12_COMPUTE_PIPELINE_STATE_DESC desc, ref Guid riid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandListDel(IntPtr dev, uint mask, int type, IntPtr alloc, IntPtr pso, ref Guid riid, out IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateDescHeapDel(IntPtr dev, ref D3D12_DESCRIPTOR_HEAP_DESC desc, ref Guid riid, out IntPtr heap);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GetDescIncSizeDel(IntPtr dev, int heapType);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRootSignatureDel(IntPtr dev, uint mask, IntPtr blob, UIntPtr len, ref Guid riid, out IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CreateRtvDel(IntPtr dev, IntPtr res, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dest);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommittedResourceDel(IntPtr dev, ref D3D12_HEAP_PROPERTIES hp, int hf, ref D3D12_RESOURCE_DESC rd, int st, IntPtr clr, ref Guid riid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFenceDel(IntPtr dev, ulong init, int flags, ref Guid riid, out IntPtr fence);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDeviceRemovedReasonDel(IntPtr dev);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetPrebuildInfoDel(IntPtr dev5, ref D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS inp, out D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetCpuHandleDel(IntPtr heap, out D3D12_CPU_DESCRIPTOR_HANDLE handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ExecuteCommandListsDel(IntPtr q, uint num, [In] IntPtr[] lists);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueueSignalDel(IntPtr q, IntPtr fence, ulong val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueueWaitDel(IntPtr q, IntPtr fence, ulong val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AllocResetDel(IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListCloseDel(IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListResetDel(IntPtr list, IntPtr alloc, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DrawInstancedDel(IntPtr list, uint vpi, uint ic, uint sv, uint si);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr list, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceDel(IntPtr list, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void IASetTopologyDel(IntPtr list, int topo);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void RSSetViewportsDel(IntPtr list, uint num, [In] D3D12_VIEWPORT[] vps);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void RSSetScissorDel(IntPtr list, uint num, [In] D3D12_RECT[] rects);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetPsoDel(IntPtr list, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResourceBarrierDel(IntPtr list, uint num, ref D3D12_RESOURCE_BARRIER barrier);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootSigDel(IntPtr list, IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRoot32BitConstsDel(IntPtr list, uint idx, uint num, IntPtr src, uint off);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootSrvDel(IntPtr list, uint idx, ulong gpuVa);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootUavDel(IntPtr list, uint idx, ulong gpuVa);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OMSetRtvsDel(IntPtr list, uint num, [In] D3D12_CPU_DESCRIPTOR_HANDLE[] rtvs, int single, IntPtr dsv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void BuildAsDel(IntPtr list4, ref D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC desc, uint np, IntPtr pd);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ResMapDel(IntPtr res, uint sub, IntPtr range, out IntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResUnmapDel(IntPtr res, uint sub, IntPtr range);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetGpuVaDel(IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong FenceGetCompletedDel(IntPtr fence);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FenceSetEventDel(IntPtr fence, ulong val, IntPtr ev);

        // ---- v2 additions: extra interop ------------------------------------------------------------
        [DllImport("d3d12.dll")] private static extern int D3D12GetDebugInterface(ref Guid riid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VoidDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetEnablementDel(IntPtr self, int enablement);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPtrOutDel(IntPtr self, IntPtr output);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetNameDel(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyBufferRegionDel(IntPtr list, IntPtr dst, ulong dstOff, IntPtr src, ulong srcOff, ulong bytes);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumAdapters1Del(IntPtr fac, uint idx, out IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAdapterDesc1Del(IntPtr adapter, out DXGI_ADAPTER_DESC1 desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetNumMessagesDel(IntPtr iq);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetMessageDel(IntPtr iq, ulong idx, IntPtr msg, ref UIntPtr len);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow; public int LuidHigh; public uint Flags;
        }

        // Not a D3D12 error: a fence did not complete in time, but the device was NOT removed.
        public const int STALL_NOT_REMOVED = unchecked((int)0x800705B4);
        private uint WinW = 1280, WinH = 720;
        private const uint FenceTimeoutMs = 10000;
        private const int NumInst = 64;

        private const ulong CopyBytes = 256UL * 1024 * 1024;
        private const uint HashElements = 8192;
        private const uint HashIters = 48;
        // Check buffer (uint view): [golden][slot0][slot1][slot2][counters]; each block = RT + FP16 + LDS, 64K uints each
        private const uint SectionUints = 65536, BlockUints = SectionUints * 3;
        private const uint CounterOffset = BlockUints * (1 + FramesInFlight);
        private const uint CheckBufUints = CounterOffset + 65536;
        private const uint CopyCounterSlot = 3;
        private const ulong LoadRegion = 16UL * 1024 * 1024; // each load dispatch writes its own region, so no output races

        public sealed class Options { public bool Dred = true, DebugLayer = false, Companion = false, Ue = false; }

        private IntPtr _hwnd, _factory, _swapChain, _device;
        private IntPtr _qDirect, _qAsync, _qCopy, _qBurst;
        private IntPtr _fenceDirect, _fenceAsync, _fenceCopy, _fenceBurst, _evDirect, _evAsync, _evCopy, _evBurst;
        private ulong _fvDirect, _fvAsync, _fvCopy, _fvBurst;
        private IntPtr[] _allocBuild  = new IntPtr[FramesInFlight], _listBuild  = new IntPtr[FramesInFlight];
        private IntPtr[] _allocDirect = new IntPtr[FramesInFlight], _listDirect = new IntPtr[FramesInFlight];
        private IntPtr[] _allocAsync  = new IntPtr[FramesInFlight], _listAsync  = new IntPtr[FramesInFlight];
        private IntPtr[] _allocCopy   = new IntPtr[FramesInFlight], _listCopy   = new IntPtr[FramesInFlight];
        private IntPtr[] _allocBurst  = new IntPtr[1], _listBurst = new IntPtr[1];
        private ulong[] _slotDirectFv = new ulong[FramesInFlight], _slotAsyncFv = new ulong[FramesInFlight], _slotCopyFv = new ulong[FramesInFlight];
        private int _slot;

        private IntPtr _rootSig, _rtvHeap;
        private uint _rtvInc;
        private D3D12_CPU_DESCRIPTOR_HANDLE _rtvBase;
        private IntPtr[] _backBuffers = new IntPtr[FramesInFlight];

        // One TLAS + scratch + instance buffer PER FRAME SLOT, plus a static TLAS used only for verification.
        private const int StaticTlas = FramesInFlight;
        private IntPtr _vbUpload, _blasBuf, _blasScratch;
        private IntPtr[] _tlas = new IntPtr[FramesInFlight + 1], _tlasScratch = new IntPtr[FramesInFlight + 1], _inst = new IntPtr[FramesInFlight + 1];
        private IntPtr[] _instPtr = new IntPtr[FramesInFlight + 1];
        private ulong[] _vaTlas = new ulong[FramesInFlight + 1];
        private D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC[] _tlasDesc = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC[FramesInFlight + 1];
        private ulong _blasVa;

        private IntPtr _bufLoad, _bufCopySrc, _bufCopyDst, _bufHash, _bufCheck, _bufReadback;
        private ulong _vaLoad, _vaCopySrc, _vaCopyDst, _vaHash, _vaCheck;
        private IntPtr _psoRayQuery, _psoFp16, _psoLds, _psoScalar, _psoHash, _psoGfx, _psoPoison, _psoCompare, _psoFill, _psoCopyCheck;
        private bool _debugLayer;

        private volatile int _fail;
        private string _failWhere = "";
        private readonly object _failLock = new object();
        public int Fail { get { return _fail; } }
        public string FailWhere { get { return _failWhere; } }

        public double Scale = 0.1;             // heavy-frame work multiplier, set by Calibrate()
        public string AdapterDescription = "";
        public long PresentCount, HeavyFrames, TlasRebuilds, ChecksRun, BurstPsos, BurstBuffers;
        public string BurstError = "";

        private static T Vtbl<T>(IntPtr o, int idx) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), idx * IntPtr.Size), typeof(T)) as T; }
        private static void SafeRelease(ref IntPtr p) { if (p != IntPtr.Zero) { Vtbl<ReleaseDel>(p, 2)(p); p = IntPtr.Zero; } }
        private static void ThrowIfFailed(int hr, string name) { if (hr < 0) throw new Exception(string.Format("{0} failed: 0x{1:X8}", name, hr)); }
        private static void Name(IntPtr o, string n) { Vtbl<SetNameDel>(o, 6)(o, n); }

        // Records the FIRST failure, with the call that reported it.
        private bool Ok(int hr, string where)
        {
            if (hr < 0)
            {
                lock (_failLock)
                {
                    if (_fail == 0)
                    {
                        int removed = _device != IntPtr.Zero ? CheckDeviceRemoved() : 0;
                        _failWhere = string.Format("{0} (returned 0x{1:X8})", where, hr);
                        _fail = removed != 0 ? removed : hr;
                    }
                }
            }
            return _fail == 0;
        }

        public Dx12OmegaEngine(Options opt)
        {
            _debugLayer = opt.DebugLayer;
            if (opt.DebugLayer)
            {
                Guid iidDbg = new Guid("344488b7-6846-474b-b989-f027448245e0"); IntPtr dbg;
                ThrowIfFailed(D3D12GetDebugInterface(ref iidDbg, out dbg), "Debug layer (install the Windows 'Graphics Tools' optional feature)");
                Vtbl<VoidDel>(dbg, 3)(dbg); SafeRelease(ref dbg);
            }
            if (opt.Dred)
            {
                Guid iidDred = new Guid("82BC481C-6B9B-4030-AEDB-7EE3D1DF1E63"); IntPtr dred;
                ThrowIfFailed(D3D12GetDebugInterface(ref iidDred, out dred), "DRED settings");
                Vtbl<SetEnablementDel>(dred, 3)(dred, 2); // auto-breadcrumbs: forced on
                Vtbl<SetEnablementDel>(dred, 4)(dred, 2); // page faults: forced on
                SafeRelease(ref dred);
            }

            if (opt.Ue) { SetProcessDPIAware(); WinW = UW; WinH = UH; }
            int wx = opt.Companion ? 1360 : 40;
            _hwnd = CreateWindowExW(0, "STATIC", "DX12 Omega v2", 0x90000000u, opt.Ue ? 0 : wx, opt.Ue ? 0 : 40, (int)WinW, (int)WinH, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) throw new Exception("CreateWindowEx failed");
            ShowWindow(_hwnd, 4);

            Guid iidFac = IID_IDXGIFactory4, iidDev5 = IID_ID3D12Device5;
            ThrowIfFailed(CreateDXGIFactory2(0, ref iidFac, out _factory), "CreateDXGIFactory2");
            IntPtr adapter = PickAdapter();
            ThrowIfFailed(D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_12_1, ref iidDev5, out _device), "D3D12CreateDevice");
            SafeRelease(ref adapter);

            CreateQueue(D3D12_COMMAND_LIST_TYPE_DIRECT, "Direct", out _qDirect, out _fenceDirect, out _evDirect);
            CreateQueue(D3D12_COMMAND_LIST_TYPE_COMPUTE, "AsyncCompute", out _qAsync, out _fenceAsync, out _evAsync);
            CreateQueue(D3D12_COMMAND_LIST_TYPE_COPY, "Copy", out _qCopy, out _fenceCopy, out _evCopy);
            CreateQueue(D3D12_COMMAND_LIST_TYPE_COPY, "BurstCopy", out _qBurst, out _fenceBurst, out _evBurst);
            CreateLists(D3D12_COMMAND_LIST_TYPE_DIRECT, "TlasBuild", _allocBuild, _listBuild);
            CreateLists(D3D12_COMMAND_LIST_TYPE_DIRECT, "Graphics", _allocDirect, _listDirect);
            CreateLists(D3D12_COMMAND_LIST_TYPE_COMPUTE, "Compute", _allocAsync, _listAsync);
            CreateLists(D3D12_COMMAND_LIST_TYPE_COPY, "Copy", _allocCopy, _listCopy);
            CreateLists(D3D12_COMMAND_LIST_TYPE_COPY, "BurstCopy", _allocBurst, _listBurst);

            var scDesc = new DXGI_SWAP_CHAIN_DESC1 { Width = WinW, Height = WinH, Format = DXGI_FORMAT_R8G8B8A8_UNORM, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, BufferUsage = 0x20, BufferCount = FramesInFlight, SwapEffect = 4, Flags = DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING };
            IntPtr sc1; ThrowIfFailed(Vtbl<CreateSwapChainForHwndDel>(_factory, 15)(_factory, _qDirect, _hwnd, ref scDesc, IntPtr.Zero, IntPtr.Zero, out sc1), "CreateSwapChain");
            Guid iidSc3 = IID_IDXGISwapChain3; ThrowIfFailed(Vtbl<QueryInterfaceDel>(sc1, 0)(sc1, ref iidSc3, out _swapChain), "QI SwapChain3"); SafeRelease(ref sc1);

            Guid iidHeap = IID_ID3D12DescriptorHeap;
            var hd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 2, NumDescriptors = FramesInFlight };
            ThrowIfFailed(Vtbl<CreateDescHeapDel>(_device, 14)(_device, ref hd, ref iidHeap, out _rtvHeap), "CreateRtvHeap");
            _rtvInc = Vtbl<GetDescIncSizeDel>(_device, 15)(_device, 2);
            Vtbl<GetCpuHandleDel>(_rtvHeap, 9)(_rtvHeap, out _rtvBase);
            Guid iidRes = IID_ID3D12Resource;
            for (uint i = 0; i < FramesInFlight; i++)
            {
                ThrowIfFailed(Vtbl<SwapGetBufferDel>(_swapChain, 9)(_swapChain, i, ref iidRes, out _backBuffers[i]), "GetBuffer");
                Vtbl<CreateRtvDel>(_device, 20)(_device, _backBuffers[i], IntPtr.Zero, new D3D12_CPU_DESCRIPTOR_HANDLE { ptr = new UIntPtr(_rtvBase.ptr.ToUInt64() + i * _rtvInc) });
            }

            CreateRootSignature();

            const int UAV = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
            _bufLoad    = CreateBuffer(LoadRegion * 4 * FramesInFlight, D3D12_HEAP_TYPE_DEFAULT, UAV, D3D12_RESOURCE_STATE_COMMON, "Load");
            _bufCopySrc = CreateBuffer(CopyBytes, D3D12_HEAP_TYPE_DEFAULT, UAV, D3D12_RESOURCE_STATE_COMMON, "CopySrc");
            _bufCopyDst = CreateBuffer(CopyBytes, D3D12_HEAP_TYPE_DEFAULT, UAV, D3D12_RESOURCE_STATE_COMMON, "CopyDst");
            _bufHash    = CreateBuffer(HashElements * 4UL, D3D12_HEAP_TYPE_DEFAULT, UAV, D3D12_RESOURCE_STATE_COMMON, "Hash");
            _bufCheck   = CreateBuffer(CheckBufUints * 4UL, D3D12_HEAP_TYPE_DEFAULT, UAV, D3D12_RESOURCE_STATE_COMMON, "Check");
            _bufReadback = CreateBuffer(CheckBufUints * 4UL, D3D12_HEAP_TYPE_READBACK, 0, D3D12_RESOURCE_STATE_COPY_DEST, "Readback");
            _vaLoad = Va(_bufLoad); _vaCopySrc = Va(_bufCopySrc); _vaCopyDst = Va(_bufCopyDst); _vaHash = Va(_bufHash); _vaCheck = Va(_bufCheck);

            _psoRayQuery  = CreateComputePso65(ShaderRayQuery);
            _psoFp16      = CreateComputePso65(ShaderFp16Wave32);
            _psoLds       = CreateComputePso65(ShaderLds);
            _psoScalar    = CreateComputePso65(ShaderScalar);
            _psoHash      = CreateComputePso65(ShaderVerify);
            _psoCompare   = CreateComputePso65(ShaderCompare);
            _psoPoison    = CreateComputePso65(ShaderPoison);
            _psoFill      = CreateComputePso65(ShaderFill);
            _psoCopyCheck = CreateComputePso65(ShaderCopyCheck);
            _psoGfx       = CreateGraphicsPso65(ShaderGfxExplosion);

            BuildScene();
            BuildReferences();
            if (opt.Ue) InitUe();
        }

        // Largest-VRAM hardware adapter, so the CPU's integrated GPU is never picked by accident.
        private IntPtr PickAdapter()
        {
            IntPtr best = IntPtr.Zero; ulong bestMem = 0;
            for (uint i = 0; ; i++)
            {
                IntPtr a;
                if (Vtbl<EnumAdapters1Del>(_factory, 12)(_factory, i, out a) < 0) break;
                DXGI_ADAPTER_DESC1 d;
                bool take = Vtbl<GetAdapterDesc1Del>(a, 10)(a, out d) >= 0 && (d.Flags & 2) == 0 && d.DedicatedVideoMemory.ToUInt64() > bestMem;
                if (take) { SafeRelease(ref best); best = a; bestMem = d.DedicatedVideoMemory.ToUInt64(); AdapterDescription = d.Description; }
                else SafeRelease(ref a);
            }
            if (best == IntPtr.Zero) throw new Exception("No hardware GPU found");
            return best;
        }

        private static ulong Va(IntPtr res) { return Vtbl<GetGpuVaDel>(res, 11)(res); }

        private void CreateQueue(int type, string name, out IntPtr q, out IntPtr fence, out IntPtr ev)
        {
            Guid iidQ = IID_ID3D12CommandQueue, iidF = IID_ID3D12Fence;
            var qd = new D3D12_COMMAND_QUEUE_DESC { Type = type };
            ThrowIfFailed(Vtbl<CreateCommandQueueDel>(_device, 8)(_device, ref qd, ref iidQ, out q), "CreateQueue " + name);
            Name(q, name);
            ThrowIfFailed(Vtbl<CreateFenceDel>(_device, 36)(_device, 0, 0, ref iidF, out fence), "CreateFence " + name);
            ev = CreateEvent(IntPtr.Zero, false, false, null);
        }

        private void CreateLists(int type, string name, IntPtr[] allocs, IntPtr[] lists)
        {
            Guid iidA = IID_ID3D12CommandAllocator, iidL = IID_ID3D12GraphicsCmdList4;
            for (int i = 0; i < allocs.Length; i++)
            {
                ThrowIfFailed(Vtbl<CreateCommandAllocatorDel>(_device, 9)(_device, type, ref iidA, out allocs[i]), "CreateAlloc");
                ThrowIfFailed(Vtbl<CreateCommandListDel>(_device, 12)(_device, 0, type, allocs[i], IntPtr.Zero, ref iidL, out lists[i]), "CreateList");
                Name(lists[i], name + i);
                ThrowIfFailed(Vtbl<ListCloseDel>(lists[i], 9)(lists[i]), "CloseList");
            }
        }

        private void CreateRootSignature()
        {
            var rp = new D3D12_ROOT_PARAMETER[3];
            rp[0] = new D3D12_ROOT_PARAMETER { ParameterType = 1, Constants = new D3D12_ROOT_CONSTANTS { ShaderRegister = 0, Num32BitValues = 4 } };
            rp[1] = new D3D12_ROOT_PARAMETER { ParameterType = 3, Descriptor = new D3D12_ROOT_DESCRIPTOR { ShaderRegister = 0 } };
            rp[2] = new D3D12_ROOT_PARAMETER { ParameterType = 4, Descriptor = new D3D12_ROOT_DESCRIPTOR { ShaderRegister = 0 } };
            GCHandle h = GCHandle.Alloc(rp, GCHandleType.Pinned);
            IntPtr sig = IntPtr.Zero, err = IntPtr.Zero;
            try
            {
                var rs = new D3D12_ROOT_SIGNATURE_DESC { NumParameters = 3, pParameters = h.AddrOfPinnedObject() };
                ThrowIfFailed(D3D12SerializeRootSignature(ref rs, 1, out sig, out err), "SerializeRS");
                Guid iid = IID_ID3D12RootSignature;
                ThrowIfFailed(Vtbl<CreateRootSignatureDel>(_device, 16)(_device, 0, Vtbl<BlobPtrDel>(sig, 3)(sig), Vtbl<BlobSizeDel>(sig, 4)(sig), ref iid, out _rootSig), "CreateRS");
            }
            finally { h.Free(); SafeRelease(ref sig); SafeRelease(ref err); }
        }

        private IntPtr CreateBuffer(ulong byteSize, int heapType, int flags, int initState, string name)
        {
            var hp = new D3D12_HEAP_PROPERTIES { Type = heapType, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC { Dimension = D3D12_RESOURCE_DIMENSION_BUFFER, Width = (byteSize + 255UL) & ~255UL, Height = 1, DepthOrArraySize = 1, MipLevels = 1, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR, Flags = flags };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            ThrowIfFailed(Vtbl<CreateCommittedResourceDel>(_device, 27)(_device, ref hp, 0, ref rd, initState, IntPtr.Zero, ref iid, out res), "CreateBuffer " + name);
            Name(res, name);
            return res;
        }

        // ---- small recording helpers (every HRESULT is checked) --------------------------------------
        private bool Begin(IntPtr alloc, IntPtr list, string n)
        {
            return Ok(Vtbl<AllocResetDel>(alloc, 8)(alloc), n + " allocator Reset") && Ok(Vtbl<ListResetDel>(list, 10)(list, alloc, IntPtr.Zero), n + " list Reset");
        }
        private bool Execute(IntPtr q, IntPtr list, IntPtr fence, ref ulong fv, string n)
        {
            if (!Ok(Vtbl<ListCloseDel>(list, 9)(list), n + " list Close")) return false; // never execute an invalid list
            Vtbl<ExecuteCommandListsDel>(q, 10)(q, 1, new[] { list });
            fv++;
            return Ok(Vtbl<QueueSignalDel>(q, 14)(q, fence, fv), n + " Signal");
        }
        private static void UavBarrier(IntPtr list, IntPtr res)
        {
            var b = new D3D12_RESOURCE_BARRIER { Type = 2, UAV = new D3D12_RESOURCE_UAV_BARRIER { pResource = res } };
            Vtbl<ResourceBarrierDel>(list, 26)(list, 1, ref b);
        }
        private static void Transition(IntPtr list, IntPtr res, int before, int after)
        {
            var b = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = res, Subresource = 0xFFFFFFFF, StateBefore = before, StateAfter = after } };
            Vtbl<ResourceBarrierDel>(list, 26)(list, 1, ref b);
        }
        private void Dispatch(IntPtr list, IntPtr pso, ulong srvVa, ulong uavVa, uint groups, uint c0, uint c1, uint c2, uint c3)
        {
            Vtbl<SetRootSigDel>(list, 29)(list, _rootSig);
            Vtbl<SetPsoDel>(list, 25)(list, pso);
            uint[] consts = { c0, c1, c2, c3 };
            GCHandle h = GCHandle.Alloc(consts, GCHandleType.Pinned);
            try { Vtbl<SetRoot32BitConstsDel>(list, 35)(list, 0, 4, h.AddrOfPinnedObject(), 0); } finally { h.Free(); }
            Vtbl<SetRootSrvDel>(list, 39)(list, 1, srvVa);
            Vtbl<SetRootUavDel>(list, 41)(list, 2, uavVa);
            Vtbl<DispatchDel>(list, 14)(list, groups, 1, 1);
        }

        public int CheckDeviceRemoved() { return Vtbl<GetDeviceRemovedReasonDel>(_device, 37)(_device); }

        private bool Wait(IntPtr fence, IntPtr ev, ulong target, string n)
        {
            if (_fail != 0) return false;
            if (target != 0 && Vtbl<FenceGetCompletedDel>(fence, 8)(fence) < target)
            {
                if (!Ok(Vtbl<FenceSetEventDel>(fence, 9)(fence, target, ev), n + " SetEventOnCompletion")) return false;
                if (WaitForSingleObject(ev, FenceTimeoutMs) != 0) return Ok(STALL_NOT_REMOVED, n + " fence wait timed out");
            }
            return Ok(CheckDeviceRemoved(), n + " fence wait: device removed");
        }
        public bool Drain()
        {
            return Wait(_fenceDirect, _evDirect, _fvDirect, "Direct") && Wait(_fenceAsync, _evAsync, _fvAsync, "AsyncCompute") && Wait(_fenceCopy, _evCopy, _fvCopy, "Copy");
        }

        // ---- scene ----------------------------------------------------------------------------------
        private void WriteInstances(int t, float time)
        {
            // Writes only happen after the slot's previous GPU work has finished.
            float[] f = new float[12];
            int sz = Marshal.SizeOf(typeof(D3D12_RAYTRACING_INSTANCE_DESC));
            for (int i = 0; i < NumInst; i++)
            {
                float a = time * (0.4f + (i % 7) * 0.13f), c = (float)Math.Cos(a), s = (float)Math.Sin(a);
                f[0] = c; f[1] = 0; f[2] = s;  f[3]  = ((i % 4) - 1.5f) * 14f + (float)Math.Sin(a * 0.7f) * 3f;
                f[4] = 0; f[5] = 1; f[6] = 0;  f[7]  = (((i / 4) % 4) - 1.5f) * 14f;
                f[8] = -s; f[9] = 0; f[10] = c; f[11] = ((i / 16) - 1.5f) * 14f;
                IntPtr p = IntPtr.Add(_instPtr[t], i * sz);
                Marshal.Copy(f, 0, p, 12);
                Marshal.WriteInt32(p, 48, unchecked((int)((0xFFu << 24) | (uint)i)));
                Marshal.WriteInt32(p, 52, 0);
                Marshal.WriteInt64(p, 56, unchecked((long)_blasVa));
            }
        }

        private void BuildScene()
        {
            const int numTris = 16384, numVerts = numTris * 3;
            float[] v = new float[numVerts * 3];
            var rng = new Random(42);
            for (int t = 0; t < numTris; t++)
            {
                float cx = (float)(rng.NextDouble() * 40 - 20), cy = (float)(rng.NextDouble() * 40 - 20), cz = (float)(rng.NextDouble() * 40 - 20);
                for (int k = 0; k < 3; k++) { int b = (t * 3 + k) * 3; v[b] = cx + (float)(rng.NextDouble() * 2.5 - 1.25); v[b + 1] = cy + (float)(rng.NextDouble() * 2.5 - 1.25); v[b + 2] = cz + (float)(rng.NextDouble() * 2.5 - 1.25); }
            }
            _vbUpload = CreateBuffer((ulong)v.Length * 4, D3D12_HEAP_TYPE_UPLOAD, 0, D3D12_RESOURCE_STATE_GENERIC_READ, "Vertices");
            IntPtr pv; ThrowIfFailed(Vtbl<ResMapDel>(_vbUpload, 8)(_vbUpload, 0, IntPtr.Zero, out pv), "Map vertices");
            Marshal.Copy(v, 0, pv, v.Length); Vtbl<ResUnmapDel>(_vbUpload, 9)(_vbUpload, 0, IntPtr.Zero);

            var geom = new D3D12_RAYTRACING_GEOMETRY_DESC { Type = 0, Flags = 1, Triangles = new D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC { VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT, VertexCount = numVerts, VertexBuffer = new D3D12_GPU_VIRTUAL_ADDRESS_AND_STRIDE { StartAddress = Va(_vbUpload), StrideInBytes = 12 } } };
            GCHandle hg = GCHandle.Alloc(geom, GCHandleType.Pinned);
            try
            {
                const int UAV = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, AS = D3D12_RESOURCE_STATE_RAYTRACING_AS;
                var blasIn = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS { Type = 1, Flags = 4, NumDescs = 1, pGeometryDescs = hg.AddrOfPinnedObject() };
                var tlasIn = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS { Type = 0, Flags = 8 /*PREFER_FAST_BUILD*/, NumDescs = NumInst };
                D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO bi, ti;
                Vtbl<GetPrebuildInfoDel>(_device, 63)(_device, ref blasIn, out bi);
                Vtbl<GetPrebuildInfoDel>(_device, 63)(_device, ref tlasIn, out ti);
                _blasBuf = CreateBuffer(bi.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, UAV, AS, "BLAS");
                _blasScratch = CreateBuffer(bi.ScratchDataSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, UAV, D3D12_RESOURCE_STATE_COMMON, "BLAS scratch");
                _blasVa = Va(_blasBuf);

                int instSz = Marshal.SizeOf(typeof(D3D12_RAYTRACING_INSTANCE_DESC));
                if (instSz != 64) throw new Exception("Unexpected instance desc size " + instSz);
                for (int t = 0; t <= FramesInFlight; t++)
                {
                    _tlas[t] = CreateBuffer(ti.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, UAV, AS, "TLAS" + t);
                    _tlasScratch[t] = CreateBuffer(ti.ScratchDataSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, UAV, D3D12_RESOURCE_STATE_COMMON, "TLAS scratch" + t);
                    _inst[t] = CreateBuffer((ulong)(instSz * NumInst), D3D12_HEAP_TYPE_UPLOAD, 0, D3D12_RESOURCE_STATE_GENERIC_READ, "Instances" + t);
                    ThrowIfFailed(Vtbl<ResMapDel>(_inst[t], 8)(_inst[t], 0, IntPtr.Zero, out _instPtr[t]), "Map instances"); // stays mapped
                    WriteInstances(t, 0);
                    _vaTlas[t] = Va(_tlas[t]);
                    var inp = tlasIn; inp.InstanceDescs = Va(_inst[t]);
                    _tlasDesc[t] = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC { DestAccelerationStructureData = _vaTlas[t], Inputs = inp, ScratchAccelerationStructureData = Va(_tlasScratch[t]) };
                }

                IntPtr l = _listBuild[0];
                Begin(_allocBuild[0], l, "Scene");
                Transition(l, _blasScratch, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
                var bd = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC { DestAccelerationStructureData = _blasVa, Inputs = blasIn, ScratchAccelerationStructureData = Va(_blasScratch) };
                Vtbl<BuildAsDel>(l, 72)(l, ref bd, 0, IntPtr.Zero);
                UavBarrier(l, _blasBuf);
                for (int t = 0; t <= FramesInFlight; t++)
                {
                    Transition(l, _tlasScratch[t], D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
                    Vtbl<BuildAsDel>(l, 72)(l, ref _tlasDesc[t], 0, IntPtr.Zero);
                    UavBarrier(l, _tlas[t]);
                }
                Execute(_qDirect, l, _fenceDirect, ref _fvDirect, "Scene");
                Drain();
                ThrowIfFailed(_fail, "Scene build: " + _failWhere);
            }
            finally { hg.Free(); }
        }

        // Reference results are produced twice with the GPU otherwise idle and must agree before any stress starts.
        private void BuildReferences()
        {
            IntPtr l = _listAsync[0];
            Begin(_allocAsync[0], l, "Reference");
            Dispatch(l, _psoFill, _vaTlas[StaticTlas], _vaCopySrc, 32768, 0, 0, 0, 0);
            RecordChecks(l, 0);
            UavBarrier(l, IntPtr.Zero);
            Execute(_qAsync, l, _fenceAsync, ref _fvAsync, "Reference");
            Drain();

            Begin(_allocCopy[0], _listCopy[0], "Initial copy");
            Vtbl<CopyResourceDel>(_listCopy[0], 17)(_listCopy[0], _bufCopyDst, _bufCopySrc);
            Execute(_qCopy, _listCopy[0], _fenceCopy, ref _fvCopy, "Initial copy");
            Drain();

            Begin(_allocAsync[0], l, "Reference recheck");
            RecordChecks(l, 1);
            RecordCompare(l, 1);
            RecordCopyCheck(l);
            Execute(_qAsync, l, _fenceAsync, ref _fvAsync, "Reference recheck");
            Drain();
            ThrowIfFailed(_fail, "Reference pass: " + _failWhere);
            uint[] m = ReadCounters();
            ThrowIfFailed(_fail, "Reference readback: " + _failWhere);
            if (m[0] + m[1] + m[2] + m[3] != 0)
                throw new Exception(string.Format("Reference results differ while idle (RT {0}, FP16 {1}, LDS {2}, copy {3}); verification would not be reliable", m[0], m[1], m[2], m[3]));
        }

        // Fixed-input RT / FP16 / LDS work whose output must be bit-identical every time. block 0 = reference.
        private void RecordChecks(IntPtr l, int block)
        {
            ulong va = _vaCheck + (ulong)block * BlockUints * 4UL; ulong sec = SectionUints * 4UL; ulong st = _vaTlas[StaticTlas];
            Dispatch(l, _psoRayQuery, st, va,           512, 4,  777u, 16383u, 0);
            Dispatch(l, _psoFp16,     st, va + sec,     512, 96, 778u, 16383u, 0);
            Dispatch(l, _psoLds,      st, va + 2 * sec, 256, 32, 779u, 16383u, 0);
        }
        // Overwrites the old (correct) results first, so a check dispatch that silently does nothing is caught too.
        public bool InjectFault;
        private void RecordPoisonedChecks(IntPtr l, int block)
        {
            Dispatch(l, _psoPoison, _vaTlas[StaticTlas], _vaCheck, (SectionUints * 2 + 16384) / 64, (uint)block * BlockUints, 0, 0, 0);
            UavBarrier(l, IntPtr.Zero);
            if (!(InjectFault && ChecksRun == 20)) RecordChecks(l, block);
        }
        private void RecordCompare(IntPtr l, int block)
        {
            UavBarrier(l, IntPtr.Zero);
            Dispatch(l, _psoCompare, _vaTlas[StaticTlas], _vaCheck, BlockUints / 64, (uint)block * BlockUints, 0, CounterOffset, 0);
            UavBarrier(l, IntPtr.Zero);
        }
        private void RecordCopyCheck(IntPtr l)
        {
            Dispatch(l, _psoCopyCheck, _vaCopyDst, _vaCheck, 32768, 0, 0, CounterOffset + CopyCounterSlot, 0);
        }

        // ---- frame submission -----------------------------------------------------------------------
        // Heavy frames: TLAS build is its own submission, so async compute waits only for the build and then
        // genuinely overlaps graphics + copy. Per-slot TLASes mean nothing is overwritten while being read.
        public bool SubmitFrame(bool heavy, uint seed, bool verify, uint hashSeed, bool hashAccum)
        {
            int s = _slot; _slot = (_slot + 1) % FramesInFlight;
            if (!(Wait(_fenceDirect, _evDirect, _slotDirectFv[s], "Direct") && Wait(_fenceAsync, _evAsync, _slotAsyncFv[s], "AsyncCompute") && Wait(_fenceCopy, _evCopy, _slotCopyFv[s], "Copy"))) return false;

            if (heavy)
            {
                WriteInstances(s, seed * 0.016f);
                if (!Begin(_allocBuild[s], _listBuild[s], "TLAS build")) return false;
                Vtbl<BuildAsDel>(_listBuild[s], 72)(_listBuild[s], ref _tlasDesc[s], 0, IntPtr.Zero);
                UavBarrier(_listBuild[s], _tlas[s]);
                if (!Execute(_qDirect, _listBuild[s], _fenceDirect, ref _fvDirect, "TLAS build")) return false;
                if (!Ok(Vtbl<QueueWaitDel>(_qAsync, 15)(_qAsync, _fenceDirect, _fvDirect), "Async Wait for TLAS")) return false;
                TlasRebuilds++; HeavyFrames++;
            }

            // Graphics
            uint bbIdx = Vtbl<SwapGetBackBufIdxDel>(_swapChain, 36)(_swapChain);
            IntPtr bb = _backBuffers[bbIdx], d = _listDirect[s];
            if (!Begin(_allocDirect[s], d, "Graphics")) return false;
            Transition(d, bb, D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_RENDER_TARGET);
            if (heavy)
            {
                var rtv = new D3D12_CPU_DESCRIPTOR_HANDLE { ptr = new UIntPtr(_rtvBase.ptr.ToUInt64() + bbIdx * _rtvInc) };
                Vtbl<SetRootSigDel>(d, 30)(d, _rootSig);
                Vtbl<SetPsoDel>(d, 25)(d, _psoGfx);
                Vtbl<RSSetViewportsDel>(d, 21)(d, 1, new[] { new D3D12_VIEWPORT { Width = WinW, Height = WinH, MaxDepth = 1 } });
                Vtbl<RSSetScissorDel>(d, 22)(d, 1, new[] { new D3D12_RECT { right = (int)WinW, bottom = (int)WinH } });
                Vtbl<OMSetRtvsDel>(d, 46)(d, 1, new[] { rtv }, 0, IntPtr.Zero);
                Vtbl<IASetTopologyDel>(d, 20)(d, D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                uint[] gc = { 8u, seed, 0, 0 };
                GCHandle hg = GCHandle.Alloc(gc, GCHandleType.Pinned);
                try { Vtbl<SetRoot32BitConstsDel>(d, 36)(d, 0, 4, hg.AddrOfPinnedObject(), 0); } finally { hg.Free(); }
                Vtbl<SetRootSrvDel>(d, 40)(d, 1, _vaTlas[s]);
                Vtbl<DrawInstancedDel>(d, 12)(d, Work(1200, 65535) * 6u, 1, 0, 0);
            }
            Transition(d, bb, D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_PRESENT);

            // Async compute
            IntPtr a = _listAsync[s];
            if (!Begin(_allocAsync[s], a, "Compute")) return false;
            ulong load = _vaLoad + (ulong)s * LoadRegion * 4UL;
            if (heavy)
            {
                Dispatch(a, _psoRayQuery, _vaTlas[s], load,                  Work(8192, 32768),  4,  seed + 111u, 1048575u, 0);
                Dispatch(a, _psoFp16,     _vaTlas[s], load + LoadRegion,     Work(16384, 32768), 96, seed + 222u, 1048575u, 0);
                Dispatch(a, _psoLds,      _vaTlas[s], load + 2 * LoadRegion, Work(4096, 65535),  32, seed + 333u, 4194303u, 0);
            }
            else Dispatch(a, _psoScalar, _vaTlas[s], load + 3 * LoadRegion, 2, 16384, seed, 1048575u, 0);
            if (verify)
            {
                RecordPoisonedChecks(a, 1 + s);
                RecordCompare(a, 1 + s);
                Dispatch(a, _psoHash, _vaTlas[s], _vaHash, HashElements / 64, HashIters, hashSeed, 0, hashAccum ? 1u : 0u);
                UavBarrier(a, _bufHash);
                ChecksRun++;
            }

            if (!Execute(_qDirect, d, _fenceDirect, ref _fvDirect, "Graphics")) return false;
            _slotDirectFv[s] = _fvDirect;
            if (!Execute(_qAsync, a, _fenceAsync, ref _fvAsync, "Compute")) return false;
            _slotAsyncFv[s] = _fvAsync;

            if (heavy)
            {
                IntPtr c = _listCopy[s];
                if (!Begin(_allocCopy[s], c, "Copy")) return false;
                const ulong chunk = 4UL * 1024 * 1024;
                ulong n = Math.Max(1UL, Math.Min(CopyBytes / chunk, (ulong)(64 * Scale))), first = (ulong)HeavyFrames * n;
                for (ulong k = 0; k < n; k++)
                {
                    ulong off = ((first + k) % (CopyBytes / chunk)) * chunk;
                    Vtbl<CopyBufferRegionDel>(c, 15)(c, _bufCopyDst, off, _bufCopySrc, off, chunk);
                }
                if (!Execute(_qCopy, c, _fenceCopy, ref _fvCopy, "Copy")) return false;
                _slotCopyFv[s] = _fvCopy;
            }

            PresentCount++;
            return Ok(Vtbl<SwapPresentDel>(_swapChain, 8)(_swapChain, 0, DXGI_PRESENT_ALLOW_TEARING), "Present");
        }
        private uint Work(uint full, uint max) { return (uint)Math.Max(1, Math.Min(max, full * Scale)); }

        // Sizes heavy frames to a game-like GPU time so 40-140 ms shocks stay short and clocks can recover.
        public double Calibrate(double targetMs)
        {
            double ms = 0; uint seed = 1;
            for (int pass = 0; pass < 6 && _fail == 0; pass++)
            {
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 12; i++) if (!SubmitFrame(true, seed++, false, 0, false)) return 0;
                if (!Drain()) return 0;
                ms = sw.Elapsed.TotalMilliseconds / 12;
                if (Math.Abs(ms - targetMs) < targetMs * 0.1 || pass == 5) break; // never rescale after the last measurement
                Scale = Math.Max(0.002, Math.Min(4.0, Scale * Math.Max(0.2, Math.Min(5.0, targetMs / ms))));
                PumpMessages();
            }
            return ms;
        }

        // ---- verification ---------------------------------------------------------------------------
        // Returns cumulative mismatch counts: RT, FP16, LDS, copy.
        private uint[] ReadCounters()
        {
            uint[] r = new uint[4];
            IntPtr p = ReadBack(_bufCheck, CounterOffset * 4UL, 16);
            if (p == IntPtr.Zero) return r;
            for (int i = 0; i < 4; i++) r[i] = unchecked((uint)Marshal.ReadInt32(p, i * 4));
            Vtbl<ResUnmapDel>(_bufReadback, 9)(_bufReadback, 0, IntPtr.Zero);
            return r;
        }
        private IntPtr ReadBack(IntPtr src, ulong off, ulong bytes)
        {
            if (!Drain() || !Begin(_allocDirect[0], _listDirect[0], "Readback")) return IntPtr.Zero;
            Vtbl<CopyBufferRegionDel>(_listDirect[0], 15)(_listDirect[0], _bufReadback, 0, src, off, bytes);
            if (!Execute(_qDirect, _listDirect[0], _fenceDirect, ref _fvDirect, "Readback") || !Drain()) return IntPtr.Zero;
            IntPtr p;
            return Ok(Vtbl<ResMapDel>(_bufReadback, 8)(_bufReadback, 0, IntPtr.Zero, out p), "Map readback") ? p : IntPtr.Zero;
        }
        // Returns cumulative { RT, FP16, LDS, copy, integer hash (this call only) }
        public uint[] Verify(List<uint> hashSeeds)
        {
            uint[] r = new uint[5];
            if (!Drain() || !Begin(_allocAsync[0], _listAsync[0], "Copy check")) return r;
            RecordCopyCheck(_listAsync[0]);
            if (!Execute(_qAsync, _listAsync[0], _fenceAsync, ref _fvAsync, "Copy check") || !Drain()) return r;
            Array.Copy(ReadCounters(), r, 4);
            if (_fail != 0 || hashSeeds.Count == 0) return r;
            IntPtr p = ReadBack(_bufHash, 0, HashElements * 4UL);
            if (p == IntPtr.Zero) return r;
            for (uint i = 0; i < HashElements; i++)
            {
                uint expected = 0;
                foreach (uint seed in hashSeeds)
                {
                    uint h = unchecked((i * 747796405u + 2891336453u) ^ seed), h2 = unchecked((i * 2654435761u) ^ (seed * 374761393u));
                    for (uint k = 0; k < HashIters; k++) { h = unchecked(((h >> (int)((h >> 28) + 4u)) ^ h) * 277803737u); h = (h >> 22) ^ h; h2 = (h2 << 13) ^ h2; h2 = (h2 >> 17) ^ h2; h2 = ((h2 << 5) ^ h2) ^ h; }
                    expected ^= h ^ h2;
                }
                if (unchecked((uint)Marshal.ReadInt32(p, (int)(i * 4))) != expected) r[4]++;
            }
            Vtbl<ResUnmapDel>(_bufReadback, 9)(_bufReadback, 0, IntPtr.Zero);
            return r;
        }

        // ---- match-load style burst: unique shader compiles + VRAM allocate / fill / free --------------
        public void BurstLoop(Func<bool> active, Func<bool> stop)
        {
            var live = new Queue<IntPtr>(); int variant = 0;
            const ulong size = 64UL * 1024 * 1024;
            try
            {
                while (!stop() && _fail == 0)
                {
                    if (!active()) { while (live.Count > 0) { IntPtr old = live.Dequeue(); SafeRelease(ref old); } Thread.Sleep(50); continue; }
                    variant++;
                    IntPtr pso = CreateComputePso65(ShaderFp16Wave32.Replace("0.17f", (0.17 + variant * 0.0001).ToString("F5", CultureInfo.InvariantCulture) + "f"));
                    SafeRelease(ref pso); BurstPsos++;
                    IntPtr buf = CreateBuffer(size, D3D12_HEAP_TYPE_DEFAULT, 0, D3D12_RESOURCE_STATE_COMMON, "Burst" + variant);
                    live.Enqueue(buf);
                    if (!Begin(_allocBurst[0], _listBurst[0], "Burst")) break;
                    Vtbl<CopyBufferRegionDel>(_listBurst[0], 15)(_listBurst[0], buf, 0, _bufCopySrc, (ulong)(variant % 4) * size, size);
                    if (!Execute(_qBurst, _listBurst[0], _fenceBurst, ref _fvBurst, "Burst") || !Wait(_fenceBurst, _evBurst, _fvBurst, "Burst")) break;
                    BurstBuffers++;
                    if (live.Count > 32) { IntPtr old = live.Dequeue(); SafeRelease(ref old); } // about 2 GB churn
                }
            }
            catch (Exception ex) { BurstError = ex.Message; Ok(CheckDeviceRemoved(), "Burst thread: " + ex.Message); }
            if (_fail == 0) while (live.Count > 0) { IntPtr old = live.Dequeue(); SafeRelease(ref old); }
        }

        // ---- diagnostics ----------------------------------------------------------------------------
        public string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Failure code : 0x" + _fail.ToString("X8") + (_fail == STALL_NOT_REMOVED ? "  (fence stalled, device NOT removed)" : ""));
            sb.AppendLine("Reported by  : " + _failWhere);
            sb.AppendLine("Removed code : 0x" + CheckDeviceRemoved().ToString("X8"));
            sb.AppendLine(string.Format("Work scale {0:F3} | presents {1} | heavy frames {2} | burst PSOs {3} | burst buffers {4}", Scale, PresentCount, HeavyFrames, BurstPsos, BurstBuffers));
            FenceLine(sb, "Direct", _fenceDirect, _fvDirect); FenceLine(sb, "AsyncCompute", _fenceAsync, _fvAsync);
            FenceLine(sb, "Copy", _fenceCopy, _fvCopy); FenceLine(sb, "BurstCopy", _fenceBurst, _fvBurst);
            sb.AppendLine(); DescribeDred(sb);
            int errors; sb.AppendLine(); sb.AppendLine(DebugMessages(out errors));
            return sb.ToString();
        }
        private static void FenceLine(StringBuilder sb, string n, IntPtr f, ulong submitted)
        {
            ulong done = Vtbl<FenceGetCompletedDel>(f, 8)(f);
            sb.AppendLine(string.Format("{0,-13}: completed {1} of {2}", n, done == ulong.MaxValue ? "(device removed)" : done.ToString(), submitted));
        }
        private static string Str(IntPtr wide, IntPtr ansi) { return wide != IntPtr.Zero ? Marshal.PtrToStringUni(wide) : ansi != IntPtr.Zero ? Marshal.PtrToStringAnsi(ansi) : "(unnamed)"; }

        private static readonly Dictionary<int, string> OpNames = new Dictionary<int, string> { { 3, "DrawInstanced" }, { 6, "Dispatch" }, { 7, "CopyBufferRegion" }, { 9, "CopyResource" }, { 15, "ResourceBarrier" }, { 17, "Present" }, { 31, "BuildRaytracingAccelerationStructure" } };
        private void DescribeDred(StringBuilder sb)
        {
            Guid iid = new Guid("98931D33-5AE8-4791-AA3C-1A73A2934E71"); IntPtr dred;
            if (Vtbl<QueryInterfaceDel>(_device, 0)(_device, ref iid, out dred) < 0) { sb.AppendLine("DRED: not available"); return; }
            IntPtr buf = Marshal.AllocHGlobal(32);
            try
            {
                int hr = Vtbl<GetPtrOutDel>(dred, 3)(dred, buf);
                if (hr < 0) sb.AppendLine("DRED breadcrumbs: none (0x" + hr.ToString("X8") + ")");
                else
                {
                    sb.AppendLine("DRED breadcrumbs (command lists that started but did not finish):");
                    int shown = 0, guard = 0, idle = 0; string waiting = "";
                    for (IntPtr n = Marshal.ReadIntPtr(buf); n != IntPtr.Zero && guard++ < 4096; n = Marshal.ReadIntPtr(n, 72))
                    {
                        uint count = unchecked((uint)Marshal.ReadInt32(n, 48)); IntPtr last = Marshal.ReadIntPtr(n, 56), hist = Marshal.ReadIntPtr(n, 64);
                        if (last == IntPtr.Zero || hist == IntPtr.Zero) continue;
                        uint done = unchecked((uint)Marshal.ReadInt32(last));
                        if (done == 0 && count > 0) { idle++; if (idle <= 12) waiting += (waiting == "" ? "" : ", ") + Str(Marshal.ReadIntPtr(n, 8), Marshal.ReadIntPtr(n, 0)); }
                        if (done == 0 || done >= count) continue;
                        shown++;
                        sb.AppendLine(string.Format("  queue {0}, list {1}: {2} of {3} operations completed", Str(Marshal.ReadIntPtr(n, 24), Marshal.ReadIntPtr(n, 16)), Str(Marshal.ReadIntPtr(n, 8), Marshal.ReadIntPtr(n, 0)), done, count));
                        for (uint i = done > 3 ? done - 3 : 0; i < Math.Min(count, done + 4); i++)
                        {
                            int op = Marshal.ReadInt32(hist, (int)i * 4); string nm;
                            sb.AppendLine(string.Format("    {0} [{1}] {2}", i < done ? "done   " : i == done ? "SUSPECT" : "pending", i, OpNames.TryGetValue(op, out nm) ? nm : "D3D12_AUTO_BREADCRUMB_OP " + op));
                        }
                    }
                    if (shown == 0) sb.AppendLine("  none caught partway through");
                    if (idle > 0) sb.AppendLine("  " + idle + " lists not started OR stuck on their very first operation (compare with the fence lines above): " + waiting);
                }
                hr = Vtbl<GetPtrOutDel>(dred, 4)(dred, buf);
                if (hr < 0) sb.AppendLine("DRED page fault: none (0x" + hr.ToString("X8") + ")");
                else
                {
                    sb.AppendLine("DRED page fault address: 0x" + Marshal.ReadInt64(buf, 0).ToString("X"));
                    AllocNodes(sb, "existing", Marshal.ReadIntPtr(buf, 8)); AllocNodes(sb, "recently freed", Marshal.ReadIntPtr(buf, 16));
                }
            }
            finally { Marshal.FreeHGlobal(buf); SafeRelease(ref dred); }
        }
        private static void AllocNodes(StringBuilder sb, string kind, IntPtr n)
        {
            for (int i = 0; n != IntPtr.Zero && i < 32; i++, n = Marshal.ReadIntPtr(n, 24))
                sb.AppendLine(string.Format("  {0}: {1} (type {2})", kind, Str(Marshal.ReadIntPtr(n, 8), Marshal.ReadIntPtr(n, 0)), Marshal.ReadInt32(n, 16)));
        }

        public string DebugMessages(out int errors)
        {
            errors = 0;
            if (!_debugLayer) return "Debug layer: off";
            Guid iid = new Guid("0742a90b-c387-483f-b946-30a7e4e61458"); IntPtr iq;
            if (Vtbl<QueryInterfaceDel>(_device, 0)(_device, ref iid, out iq) < 0) return "Debug layer: message queue unavailable";
            var sb = new StringBuilder(); var seen = new HashSet<int>();
            ulong num = Vtbl<GetNumMessagesDel>(iq, 8)(iq); ulong lost = Vtbl<GetNumMessagesDel>(iq, 10)(iq);
            for (ulong i = 0; i < num; i++)
            {
                UIntPtr len = UIntPtr.Zero;
                Vtbl<GetMessageDel>(iq, 5)(iq, i, IntPtr.Zero, ref len);
                if (len == UIntPtr.Zero) continue;
                IntPtr m = Marshal.AllocHGlobal((int)len.ToUInt64());
                try
                {
                    if (Vtbl<GetMessageDel>(iq, 5)(iq, i, m, ref len) < 0) continue;
                    int sev = Marshal.ReadInt32(m, 4), id = Marshal.ReadInt32(m, 8);
                    if (sev > 2) continue;
                    if (sev < 2) errors++;
                    if (seen.Add(id)) sb.AppendLine(string.Format("  {0} #{1}: {2}", sev == 0 ? "CORRUPTION" : sev == 1 ? "ERROR" : "warning", id, Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(m, 16))));
                }
                finally { Marshal.FreeHGlobal(m); }
            }
            SafeRelease(ref iq);
            if (lost > 0) sb.AppendLine("  NOTE: " + lost + " messages were dropped because the queue was full");
            return "Debug layer: " + errors + " error messages stored, " + num + " messages in total" + Environment.NewLine + sb;
        }

        public void PumpMessages() { MSG m; while (PeekMessageW(out m, _hwnd, 0, 0, 1)) { TranslateMessage(ref m); DispatchMessageW(ref m); } }
        // GPU objects are left to process exit: after a hang, releasing them can block or fault.
        public void Dispose() { if (_fail == 0) Drain(); if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; } }

        private IntPtr CreateComputePso65(string hlsl)
        {
            byte[] dxil = DxcHelper.Compile65(hlsl, "CSMain", "cs_6_5");
            GCHandle h = GCHandle.Alloc(dxil, GCHandleType.Pinned);
            try
            {
                var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = _rootSig, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = h.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)dxil.Length } };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                ThrowIfFailed(Vtbl<CreateComputePsoDel>(_device, 11)(_device, ref desc, ref iid, out pso), "CreateCSPSO65");
                return pso;
            }
            finally { h.Free(); }
        }

        private IntPtr CreateGraphicsPso65(string hlsl)
        {
            byte[] vs = DxcHelper.Compile65(hlsl, "VSMain", "vs_6_5"), ps = DxcHelper.Compile65(hlsl, "PSMain", "ps_6_5");
            GCHandle hvs = GCHandle.Alloc(vs, GCHandleType.Pinned), hps = GCHandle.Alloc(ps, GCHandleType.Pinned);
            try
            {
                var blend = new D3D12_BLEND_DESC { RenderTarget = new D3D12_RENDER_TARGET_BLEND_DESC[8] };
                blend.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC { BlendEnable = 1, SrcBlend = 5, DestBlend = 2, BlendOp = 1, SrcBlendAlpha = 2, DestBlendAlpha = 1, BlendOpAlpha = 1, RenderTargetWriteMask = 0xF };
                var rast = new D3D12_RASTERIZER_DESC { FillMode = 3, CullMode = 1, DepthClipEnable = 1 };
                var rtvFormats = new uint[8]; rtvFormats[0] = DXGI_FORMAT_R8G8B8A8_UNORM;
                var desc = new D3D12_GRAPHICS_PIPELINE_STATE_DESC
                {
                    pRootSignature = _rootSig,
                    VS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hvs.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)vs.Length },
                    PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = hps.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)ps.Length },
                    BlendState = blend, SampleMask = 0xFFFFFFFF, RasterizerState = rast,
                    PrimitiveTopologyType = 3, NumRenderTargets = 1, RTVFormats = rtvFormats, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }
                };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                ThrowIfFailed(Vtbl<CreateGraphicsPsoDel>(_device, 10)(_device, ref desc, ref iid, out pso), "CreateGfxPSO65");
                return pso;
            }
            finally { hvs.Free(); hps.Free(); }
        }

        // Groupshared atomics made deterministic: sources (0-127) are read-only while targets (128-255) accumulate.
        private const string ShaderLds = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<uint> outBuf : register(u0);
groupshared uint lds[256];
[numthreads(64, 1, 1)]
void CSMain(uint3 tid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID)
{
    uint lid = gtid.x;
    lds[lid] = tid.x ^ seed; lds[lid + 64] = (tid.x * 1664525u) ^ seed; lds[lid + 128] = 0; lds[lid + 192] = 0;
    GroupMemoryBarrierWithGroupSync();
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        InterlockedAdd(lds[128u + ((lid * 3u + i) & 127u)], lds[(lid * 7u + i * 5u) & 127u] ^ i);
        GroupMemoryBarrierWithGroupSync();
    }
    outBuf[tid.x & mask] = lds[128u + lid] ^ (lds[192u + lid] * 31u);
}";

        // iters = source block offset, seed = reference offset, mask = counter offset
        private const string ShaderCompare = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<uint> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (buf[iters + id.x] != buf[seed + id.x]) InterlockedAdd(buf[mask + (id.x >> 16)], 1u);
}";

        private const string ShaderPoison = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<uint> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID) { buf[iters + id.x] = 0xBAD0BEEFu ^ id.x; }";

        private const string PatternFn = @"
uint Pattern(uint i) { uint h = i * 747796405u + 2891336453u; h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u; return (h >> 22u) ^ h; }
";
        private const string ShaderFill = PatternFn + @"
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID) { [loop] for (uint k = 0; k < 32u; k++) { uint i = id.x * 32u + k; outBuf[i] = Pattern(i); } }";
        private const string ShaderCopyCheck = PatternFn + @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
StructuredBuffer<uint> copied : register(t0);
RWStructuredBuffer<uint> counters : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint bad = 0;
    [loop] for (uint k = 0; k < 32u; k++) { uint i = id.x * 32u + k; if (copied[i] != Pattern(i)) bad++; }
    if (bad != 0) InterlockedAdd(counters[mask], bad);
}";

        // 1) DXR RayQuery 1M-tri BVH
        private const string ShaderRayQuery = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RaytracingAccelerationStructure tlas : register(t0);
RWStructuredBuffer<float4> outBuf : register(u0);
[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ seed;
    float3 orig = float3(((float)(h & 1023u)/511.5f - 1.0f)*30.0f, ((float)((h>>10)&1023u)/511.5f - 1.0f)*30.0f, -35.0f);
    float3 dir  = normalize(float3(((float)((h>>20)&255u)/127.5f - 1.0f), ((float)((h>>8)&255u)/127.5f - 1.0f), 1.0f));
    float16_t4 acc = float16_t4(0,0,0,0);
    [loop]
    for (uint b = 0; b < iters; b++)
    {
        RayQuery<RAY_FLAG_NONE> q; RayDesc ray; ray.Origin = orig; ray.Direction = dir; ray.TMin = 0.001f; ray.TMax = 150.0f;
        q.TraceRayInline(tlas, 0, 0xFF, ray); while (q.Proceed()) { }
        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        {
            float t = q.CommittedRayT(); float2 bary = q.CommittedTriangleBarycentrics();
            acc += float16_t4((float16_t)bary.x, (float16_t)bary.y, (float16_t)(t*0.01f), 1.0h);
            orig = orig + dir * t; h = h * 1664525u + 1013904223u;
            dir = normalize(float3(((float)(h&255u)/127.5f-1.0f), ((float)((h>>8)&255u)/127.5f-1.0f), ((float)((h>>16)&255u)/127.5f-1.0f)+0.01f));
        }
        else { h = h * 1664525u + 1013904223u; dir = normalize(-dir + float3(0.1f, ((float)(h&255u)/255.0f)-0.5f, 0.2f)); }
    }
    outBuf[id.x & mask] = float4((float)acc.x, (float)acc.y, (float)acc.z, (float)acc.w);
}";

        // 2) Wave32 Native FP16 VOPD + SFU
        private const string ShaderFp16Wave32 = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RaytracingAccelerationStructure tlas : register(t0);
RWStructuredBuffer<float4> outBuf : register(u0);
[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = id.x & mask;
    float16_t4 a = float16_t4(1.01h, 0.99h, 1.02h, 0.98h) + (float16_t)((seed & 15u) * 0.001f);
    float16_t4 b = float16_t4(0.98h, 1.02h, 0.99h, 1.01h), c = float16_t4(0.1h, 0.2h, 0.3h, 0.4h), d = float16_t4(0.5h, 0.6h, 0.7h, 0.8h);
    float f = (float)(id.x & 255u) * 0.01f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        c = mad(c, a, d * 0.01h); d = mad(d, b, -c * 0.01h);
        float s, cs; sincos(f + (float)i * 0.17f, s, cs);
        c = frac(abs(c)) + float16_t4((float16_t)s, (float16_t)cs, (float16_t)(-s), (float16_t)(-cs)) * 0.1h;
        d = rsqrt(abs(d * d) + (float16_t4)0.25h);
    }
    outBuf[idx] = float4((float)c.x, (float)c.y, (float)d.z, (float)d.w);
}";

        // 4) Scalar 3333 MHz Boost Driver
        private const string ShaderScalar = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RaytracingAccelerationStructure tlas : register(t0);
RWStructuredBuffer<float4> outBuf : register(u0);
[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ seed; float f = (float)(h & 1023u) * 0.001f + 0.5f;
    [loop]
    for (uint i = 0; i < iters; i++) { h = (h * 1664525u + 1013904223u); f = f * 0.9993f + (float)(h & 255u) * 0.00001f; if ((h & 7u) == 0u) f = rsqrt(abs(f) + 0.25f); }
    if (id.x == 0u) outBuf[seed & mask] = float4(f, (float)(h & 255u), 0, 1);
}";

        // 5) GPU-Accumulated Verifier
        private const string ShaderVerify = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RaytracingAccelerationStructure tlas : register(t0);
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ seed, h2 = (id.x * 2654435761u) ^ (seed * 374761393u);
    [loop]
    for (uint i = 0; i < iters; i++) { h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u; h = (h >> 22u) ^ h; h2 = ((h2 << 13u) ^ h2); h2 = ((h2 >> 17u) ^ h2); h2 = ((h2 << 5u) ^ h2) ^ h; }
    uint res = h ^ h2;
    if (mode == 0u) outBuf[id.x] = res; else outBuf[id.x] ^= res;
}";

        // 6) SM 6.5 Graphics Explosion + Inline RayQuery INSIDE the Pixel Shader!! (Literally UE5 Lumen!)
        private const string ShaderGfxExplosion = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RaytracingAccelerationStructure tlas : register(t0);
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float phase : TEXCOORD1; };
VSOut VSMain(uint vid : SV_VertexID)
{
    uint qid = vid / 6u, cid = vid % 6u, h = qid * 1664525u + seed * 1013904223u;
    float cx = ((float)(h & 1023u)/511.5f) - 1.0f, cy = ((float)((h>>10)&1023u)/511.5f) - 1.0f;
    float sz = 0.25f + ((float)((h>>20)&255u)/255.0f) * 0.55f;
    float2 corner = (cid==0u) ? float2(-1,-1) : (cid==1u||cid==3u) ? float2(1,-1) : (cid==2u||cid==5u) ? float2(-1,1) : float2(1,1);
    VSOut o; o.pos = float4(cx + corner.x * sz, cy + corner.y * sz, 0.0f, 1.0f); o.uv = corner * 0.5f + 0.5f; o.phase = (float)((h>>8)&255u)*0.0245f; return o;
}
float4 PSMain(VSOut i) : SV_Target
{
    float2 d = i.uv - 0.5f; float r = sqrt(dot(d, d) + 0.0001f);
    RayQuery<RAY_FLAG_NONE> q; RayDesc ray;
    ray.Origin = float3(d.x * 20.0f, d.y * 20.0f, -30.0f);
    ray.Direction = normalize(float3(d.x, d.y, 1.0f));
    ray.TMin = 0.001f; ray.TMax = 100.0f;
    q.TraceRayInline(tlas, 0, 0xFF, ray); while (q.Proceed()) { }
    float hitT = (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT) ? q.CommittedRayT() * 0.01f : 0.0f;
    float acc = hitT;
    [loop]
    for (uint k = 0; k < iters; k++) { float s, c; sincos(r * 14.0f + i.phase + (float)k * 0.6f, s, c); acc += exp2(-r * 2.5f) * (s * s + c * 0.5f); }
    float a = saturate(1.0f - r * 2.0f);
    return float4(acc * 0.08f, a * 0.2f, hitT * 0.2f, a * 0.12f);
}";
    }

    public static class Program
    {
        private static readonly object Lock = new object();
        private static readonly List<AdlTelemetry.Sample> Samples = new List<AdlTelemetry.Sample>();
        private static volatile string Phase = "Setup";
        private static volatile bool StopTelemetry, StopBurst, BurstOn;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static StreamWriter _frames;
        private static double _lastFrame, _lastFlush; private static bool CopyChecked;
        private static Dx12OmegaEngine _eng;
        private static uint _seed = 1, _hashSeed = 0x0AA09070u;
        private static readonly List<uint> HashSeeds = new List<uint>();

        private static double Now { get { return Clock.Elapsed.TotalSeconds; } }

        public static int Run(string[] args) { return Main(args); }

        static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture; Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            string mode = "quick", outDir = Environment.CurrentDirectory; double seconds = 0, targetMs = 10; int parent = 0; bool inject = false;
            var opt = new Dx12OmegaEngine.Options();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant(); bool more = i + 1 < args.Length;
                if (a == "--mode" && more) mode = args[++i].ToLowerInvariant();
                else if (a == "--seconds" && more) seconds = double.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--frame-ms" && more) targetMs = double.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--out" && more) outDir = args[++i];
                else if (a == "--parent" && more) parent = int.Parse(args[++i]);
                else if (a == "--no-dred") opt.Dred = false;
                else if (a == "--inject-fault") inject = true;
                else if (a == "--debug-layer") opt.DebugLayer = true;
                else { Console.WriteLine("Unknown option: " + args[i]); return 1; }
            }
            if (mode != "quick" && mode != "game" && mode != "ue" && mode != "edge" && mode != "peak" && mode != "companion") { Console.WriteLine("--mode must be quick, game, ue, edge, peak or companion"); return 1; }
            if (seconds <= 0) seconds = 180;
            if (mode != "companion") seconds = Math.Min(180, seconds); // user limit: no test longer than 3 minutes
            opt.Companion = mode == "companion"; opt.Ue = mode == "ue" || mode == "edge" || mode == "peak";
            string stem = Path.Combine(outDir, string.Format("omega2_{0}_{1:yyyyMMdd_HHmmss}", mode, DateTime.Now));

            try { _eng = new Dx12OmegaEngine(opt); }
            catch (Exception ex)
            {
                Console.WriteLine("SETUP FAILED: " + ex.Message);
                return ex.Message.Contains("887A0005") || ex.Message.Contains("887A0006") || ex.Message.Contains("887A0007") || ex.Message.Contains("887A0020") ? 2 : 1; // a hang can happen during setup too
            }

            _eng.InjectFault = inject; CopyChecked = !opt.Ue;
            using (var adl = new AdlTelemetry())
            using (_eng)
            using (_frames = new StreamWriter(stem + "_frames.csv", false, Encoding.UTF8))
            using (var tele = new StreamWriter(stem + "_telemetry.csv", false, Encoding.UTF8))
            {
                Console.WriteLine("GPU: " + _eng.AdapterDescription + " | sensors: " + (adl.Available ? adl.AdapterName : "unavailable") + " | mode " + mode + ", " + seconds + " s | DRED " + (opt.Dred ? "on" : "off") + ", debug layer " + (opt.DebugLayer ? "on" : "off"));
                _frames.WriteLine("TimeSec,Phase,Heavy,Burst,CpuFrameMs");
                tele.WriteLine("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,MemActivityPct,VoltageMv,BoardPowerW,EdgeTempC,HotspotTempC,MemTempC,FanRpm");
                var tt = new Thread(() =>
                {
                    while (!StopTelemetry)
                    {
                        AdlTelemetry.Sample s;
                        bool read; try { read = adl.TryRead(Now, Phase, out s); } catch (Exception) { break; } // sensors can fail during a driver reset
                        if (read)
                        {
                            lock (Lock) Samples.Add(s);
                            tele.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:F3},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11}", s.TimeSec, s.Phase, s.GfxClkMHz, s.MemClkMHz, s.GfxActivityPct, s.MemActivityPct, s.VoltageMv, s.BoardPowerW, s.EdgeTempC, s.HotspotTempC, s.MemTempC, s.FanRpm));
                            tele.Flush();
                        }
                        Thread.Sleep(10);
                    }
                }) { IsBackground = true };
                tt.Start();
                var bt = new Thread(() => _eng.BurstLoop(() => BurstOn, () => StopBurst)) { IsBackground = true };
                bt.Start();

                uint[] errs = new uint[5]; uint hashErrs = 0;
                try
                {
                    if (mode == "companion") RunCompanion(seconds, parent);
                    else if (mode == "peak") RunPeak(seconds, targetMs, ref errs, ref hashErrs);
                    else if (mode == "edge") RunEdge(seconds, targetMs, ref errs, ref hashErrs);
                    else if (mode == "ue") RunUe(seconds, targetMs, ref errs, ref hashErrs);
                    else
                    {
                        Phase = "Calibrate";
                        double ms = _eng.Calibrate(targetMs);
                        Console.WriteLine(string.Format("Calibrated: {0:F1} ms per heavy frame at scale {1:F3}", ms, _eng.Scale));
                        double start = Now, end = start + seconds, soakEnd = start + Math.Min(30, seconds / 6);
                        Phase = "HeatSoak";
                        while (Now < soakEnd && Frame(true, false)) { }
                        Check(ref errs, ref hashErrs);
                        var rng = new Random(9070); bool slam = false;
                        while (Now < end && _eng.Fail == 0)
                        {
                            // Alternate one-minute blocks, verifying after each, so an error is located to a block.
                            Phase = slam ? "DeepSlam" : "BoostChaos"; double blockEnd = Math.Min(end, Now + 60);
                            while (Now < blockEnd && _eng.Fail == 0)
                            {
                                double t = Now - start;
                                BurstOn = mode == "game" && (t < 45 || t % 60 < 25);
                                if (slam) { if (!_eng.Drain()) break; Thread.Sleep(rng.Next(60, 130)); }
                                else Run(rng.Next(400, 900), false);
                                Run(rng.Next(40, 140), true);
                                if (slam) Run(rng.Next(250, 550), false);
                            }
                            Check(ref errs, ref hashErrs);
                            slam = !slam;
                        }
                    }
                }
                catch (Exception ex) { Console.WriteLine("TEST ERROR: " + ex); return Finish(stem, bt, tt, errs, hashErrs, "TEST ERROR: " + ex.Message, 1); }
                return Finish(stem, bt, tt, errs, hashErrs, null, 0);
            }
        }

        private static void Run(int ms, bool heavy) { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms && Frame(heavy, heavy)) { } }

        private static bool Frame(bool heavy, bool verify)
        {
            _eng.PumpMessages();
            uint hs = 0; bool accum = HashSeeds.Count > 0;
            if (verify) hs = _hashSeed++;
            bool ok = _eng.SubmitFrame(heavy, _seed++, verify, hs, accum);
            if (verify) HashSeeds.Add(hs);
            double t = Now;
            // Light frames run at 1000+ fps: log only heavy or slow ones, and flush every second so a crash keeps them.
            double dtMs = (t - _lastFrame) * 1000;
            if (heavy || dtMs > 5) _frames.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:F4},{1},{2},{3},{4:F2}", t, Phase, heavy ? 1 : 0, BurstOn ? 1 : 0, (t - _lastFrame) * 1000));
            if (t - _lastFlush > 1) { _frames.Flush(); _lastFlush = t; }
            _lastFrame = t;
            return ok;
        }

        private static void Check(ref uint[] errs, ref uint hashErrs)
        {
            if (_eng.Fail != 0) return;
            uint[] r = _eng.Verify(HashSeeds);
            if (_eng.Fail != 0) return;
            HashSeeds.Clear(); hashErrs += r[4];
            bool isNew = r[0] != errs[0] || r[1] != errs[1] || r[2] != errs[2] || r[3] != errs[3] || r[4] != 0;
            errs = r;
            Console.WriteLine(string.Format("[{0,6:F0}s] {1,-10} mismatches: RT {2}, FP16 {3}, LDS {4}, copy {5}, hash {6}{7}", Now, Phase, r[0], r[1], r[2], CopyChecked ? r[3].ToString() : "n/a", CopyChecked ? hashErrs.ToString() : "n/a", isNew ? "   <-- NEW CORRUPTION" : ""));
            _frames.Flush();
        }

        // High-clock test. Clock follows power on this card (about 3340 MHz below 110 W), so calm frames render at a low internal
        // resolution with power steered to a low target; then full 4K frames and explosions land while the clock is at its peak.
        private static void RunPeak(double seconds, double targetMs, ref uint[] errs, ref uint hashErrs)
        {
            Phase = "Calibrate";
            Console.WriteLine(string.Format("Calibrated: {0:F1} ms per 4K frame at scale {1:F3}", _eng.CalibrateUe(targetMs), _eng.UeScale));
            int[] watts = { 110, 125, 145, 170 }; double block = seconds / watts.Length, filler = 600000; var rng = new Random(9070); long n = 0;
            foreach (int target in watts)
            {
                Phase = "Peak-" + target + "W"; double end = Now + block, nextCtl = 0, hitAt = Now + 1.5, calmFrom = 0, clkSum = 0; int hits = 0, over = 0, clkMax = 0;
                while (Now < end && _eng.Fail == 0)
                {
                    double t = Now; _eng.PumpMessages();
                    if (t >= hitAt)
                    {
                        int clk = 0; lock (Lock) if (Samples.Count > 0) clk = Samples[Samples.Count - 1].GfxClkMHz;
                        hits++; clkSum += clk; clkMax = Math.Max(clkMax, clk); if (clk >= 3300) over++;
                        int kind = rng.Next(3); double hitEnd = t + rng.Next(15, 90) / 1000.0; bool ok = true;
                        _eng.UeRes = 1; _eng.UeFiller = 0; _eng.UeParticles = kind == 0 ? 0u : (uint)rng.Next(300, 2500);
                        do { ok = PeakFrame(kind == 1 ? 0.1 : 1.5, kind == 1 ? 0.25 : 2.0, n++, true); } while (ok && Now < hitEnd);
                        if (!ok) break;
                        calmFrom = Now; hitAt = calmFrom + rng.Next(250, 1200) / 1000.0;
                    }
                    if (t > calmFrom + 0.6 && t >= nextCtl) { nextCtl = t + 0.1; double p = RecentPower(); if (p > 0) filler = Math.Max(5000, Math.Min(2500000, filler * Math.Max(0.8, Math.Min(1.25, 1 + 2 * (p - target) / target)))); }
                    _eng.UeRes = 0.3; _eng.UeParticles = 0; _eng.UeFiller = (uint)filler;
                    if (!PeakFrame(0.05, 0.25, n++, false)) break;
                }
                if (hits > 0) Console.WriteLine(string.Format("  {0}: {1} sudden hits, clock at impact avg {2:F0} / max {3} MHz, {4} at 3300+ | filler {5:F0}", Phase, hits, clkSum / hits, clkMax, over, filler));
                Check(ref errs, ref hashErrs);
            }
            Console.WriteLine(string.Format("{0} frames, {1} GPU submissions", _eng.PresentCount, _eng.UeSubmissions));
        }
        private static bool PeakFrame(double load, double rt, long n, bool hit)
        {
            if (!_eng.SubmitUeFrame(load, rt, n % 4 == 0)) return false;
            double u = Now; _frames.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:F4},{1},1,{2},{3:F2}", u, Phase, hit ? 1 : 0, (u - _lastFrame) * 1000)); _lastFrame = u; return true;
        }

        // "Just below the power limit" test: holds average board power at set levels while the GPU stays busy, by adjusting
        // how much narrow filler work runs between 4K frames, then fires sudden particle explosions on top.
        private static double RecentPower() { lock (Lock) { double w = 0; int n = 0; for (int i = Samples.Count - 1; i >= 0 && Samples[i].TimeSec > Now - 0.4; i--) { w += Samples[i].BoardPowerW; n++; } return n == 0 ? 0 : w / n; } }
        private static void RunEdge(double seconds, double targetMs, ref uint[] errs, ref uint hashErrs)
        {
            Phase = "Calibrate";
            Console.WriteLine(string.Format("Calibrated: {0:F1} ms per 4K frame at scale {1:F3}", _eng.CalibrateUe(targetMs), _eng.UeScale));
            int[] watts = { 290, 270, 250, 230, 200 }; double block = seconds / watts.Length; var rng = new Random(9070); long n = 0; int bursts = 0;
            double filler = 200000;
            foreach (int target in watts)
            {
                Phase = "Edge-" + target + "W"; double end = Now + block, nextCtl = 0, boomAt = Now + 1, boomEnd = 0; uint boom = 0;
                while (Now < end && _eng.Fail == 0)
                {
                    double t = Now;
                    if (t >= boomAt) { boom = (uint)rng.Next(300, 2500); boomEnd = t + rng.Next(60, 400) / 1000.0; boomAt = boomEnd + rng.Next(200, 1500) / 1000.0; bursts++; }
                    bool on = t < boomEnd; _eng.UeParticles = on ? boom : 0;
                    // Steer only on calm frames so an explosion is a real, uncompensated power step.
                    if (!on && t > boomEnd + 0.4 && t >= nextCtl) { nextCtl = t + 0.1; double p = RecentPower(); if (p > 0) filler = Math.Max(5000, Math.Min(2500000, filler * Math.Max(0.8, Math.Min(1.25, 1 + (p - target) / target)))); }
                    _eng.UeFiller = (uint)filler;
                    _eng.PumpMessages();
                    if (!_eng.SubmitUeFrame(0.35, 1.0, n++ % 4 == 0)) break;
                    double u = Now; _frames.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:F4},{1},1,{2},{3:F2}", u, Phase, on ? 1 : 0, (u - _lastFrame) * 1000)); _lastFrame = u;
                }
                Check(ref errs, ref hashErrs);
            }
            Console.WriteLine(string.Format("{0} frames, {1} explosions, {2} GPU submissions", _eng.PresentCount, bursts, _eng.UeSubmissions));
        }

        // Camera-cut style load changes: each segment picks a new scene cost, ray-tracing cost and frame-rate cap,
        // so the GPU moves between partial (not power-limited) and full load the way a game does.
        private static void RunUe(double seconds, double targetMs, ref uint[] errs, ref uint hashErrs)
        {
            Phase = "Calibrate";
            double ms = _eng.CalibrateUe(targetMs);
            Console.WriteLine(string.Format("Calibrated: {0:F1} ms per 4K frame at scale {1:F3}", ms, _eng.UeScale));
            double end = Now + seconds; var rng = new Random(9070);
            double[] loads = { 0.15, 0.35, 0.6, 1.0, 1.5 }, rts = { 0.25, 1.0, 2.0 }; int[] caps = { 0, 0, 2, 5 };
            string[] names = { "UE-Spike", "UE-Boost", "UE-Partial", "UE-Full", "UE-Cuts" }; int block = 0; long n = 0;
            while (Now < end && _eng.Fail == 0)
            {
                int kind = block++ % 5 - 2; Phase = names[kind + 2]; double blockEnd = Math.Min(end, Now + 12); int light = 8, slam = 0;
                while (Now < blockEnd && _eng.Fail == 0)
                {
                    double load = kind == -1 ? 0.05 : kind == 0 ? 0.35 : kind == 1 ? 1.0 : loads[rng.Next(loads.Length)], rt = kind == -1 ? 0.25 : kind == 2 ? rts[rng.Next(rts.Length)] : 1.0;
                    int cap = kind == -1 ? rng.Next(3, 10) : kind == 0 ? 2 : kind == 1 ? 0 : caps[rng.Next(caps.Length)]; double segEnd = Math.Min(blockEnd, Now + rng.Next(80, 900) / 1000.0);
                    while (Now < segEnd)
                    {
                        _eng.PumpMessages();
                        if (kind == -2)
                        {
                            // Several light frames held at high clock, then 2-3 full-weight frames with no gap.
                            if (light > 0) { light--; load = 0.05; rt = 0.25; cap = 0; _eng.UeFiller = (uint)rng.Next(200000, 900000); if (light == 0) slam = rng.Next(2, 4); }
                            else { load = 1.5; rt = 2.0; cap = 0; _eng.UeFiller = 0; if (--slam <= 0) light = rng.Next(5, 40); }
                        }
                        else _eng.UeFiller = 0;
                        if (!_eng.SubmitUeFrame(load, rt, n++ % 4 == 0)) break;
                        double t = Now; _frames.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:F4},{1},1,0,{2:F2}", t, Phase, (t - _lastFrame) * 1000)); _lastFrame = t;
                        if (cap > 0) Thread.Sleep(cap);
                    }
                }
                Check(ref errs, ref hashErrs);
            }
            Console.WriteLine(string.Format("{0} frames, {1} GPU submissions, {2} cross-queue waits", _eng.PresentCount, _eng.UeSubmissions, _eng.UeQueueWaits));
        }

        // Separate process: a light 60 Hz client, so Windows really does switch between two processes on the GPU.
        private static void RunCompanion(double seconds, int parentPid)
        {
            Phase = "Companion"; _eng.Scale = 0.02; double end = Now + seconds;
            Process parent = null;
            if (parentPid != 0) { try { parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { return; } }
            while (Now < end && (parent == null || !parent.HasExited) && Frame(true, false)) Thread.Sleep(15);
        }

        private static int Finish(string stem, Thread burst, Thread tele, uint[] errs, uint hashErrs, string error, int code)
        {
            double failTime = Now; bool failed = _eng.Fail != 0;
            StopBurst = true; BurstOn = false;
            if (!burst.Join(15000) && !failed) Console.WriteLine("Burst thread did not stop in time");
            StopTelemetry = true; tele.Join(2000);

            int dbg; string dbgText = _eng.DebugMessages(out dbg);
            bool corrupt = errs[0] + errs[1] + errs[2] + errs[3] + hashErrs != 0;
            string verdict;
            int removed = _eng.CheckDeviceRemoved(); // asked again here: a stall can turn into a removal a moment later
            if (failed && removed != 0 && removed != unchecked((int)0x887A0001)) { verdict = "DEVICE REMOVED: 0x" + removed.ToString("X8"); code = 2; }
            else if (failed && _eng.Fail == Dx12OmegaEngine.STALL_NOT_REMOVED) { verdict = "STALL: GPU work did not finish in time, but the device was not removed"; code = 4; }
            else if (failed) { verdict = "API ERROR (likely a test bug, not a GPU hang): 0x" + _eng.Fail.ToString("X8") + " from " + _eng.FailWhere; code = 1; }
            else if (error != null) verdict = error;
            else if (corrupt) { verdict = "CORRUPTION: GPU results changed under load"; code = 3; }
            else if (dbg > 0) { verdict = "INVALID TEST: the debug layer reported errors"; code = 5; }
            else if (_eng.BurstError != "") { verdict = "BURST ERROR: " + _eng.BurstError; code = 1; }
            else verdict = "No failure seen in this run";

            var sb = new StringBuilder();
            sb.AppendLine("Verdict      : " + verdict);
            sb.AppendLine(string.Format("Finished     : {0:yyyy-MM-dd HH:mm:ss}, {1:F1} s after start, phase {2}", DateTime.Now, failTime, Phase));
            sb.AppendLine(string.Format("Mismatches   : RT {0}, FP16 {1}, LDS {2}, copy {3}, hash {4} ({5} verified frames){6}", errs[0], errs[1], errs[2], CopyChecked ? errs[3].ToString() : "not tested", CopyChecked ? hashErrs.ToString() : "not tested", _eng.ChecksRun, failed ? "  [as of the last check before the failure]" : ""));
            object hags = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", null);
            sb.AppendLine("HwSchMode    : " + (hags ?? "not set") + " (2 = HAGS on, 1 = off; applies after a reboot)");
            Summarise(sb);
            sb.AppendLine(); sb.AppendLine("Last sensor readings:");
            lock (Lock) for (int i = Math.Max(0, Samples.Count - 40); i < Samples.Count; i++) { var s = Samples[i]; sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  {0,8:F2}s {1,-10} {2,5} MHz {3,5} mV {4,4} W {5,3}% {6,3}C", s.TimeSec, s.Phase, s.GfxClkMHz, s.VoltageMv, s.BoardPowerW, s.GfxActivityPct, s.HotspotTempC)); }
            sb.AppendLine(); sb.AppendLine(failed ? _eng.Describe() : dbgText);
            File.WriteAllText(stem + "_report.txt", sb.ToString(), Encoding.UTF8);
            _frames.Flush();
            Console.WriteLine(); Console.WriteLine("RESULT: " + verdict); Console.WriteLine("Report: " + stem + "_report.txt");
            return code;
        }

        private static void Summarise(StringBuilder sb)
        {
            var order = new List<string>(); var by = new Dictionary<string, List<AdlTelemetry.Sample>>();
            lock (Lock) foreach (var s in Samples) { if (!by.ContainsKey(s.Phase)) { by[s.Phase] = new List<AdlTelemetry.Sample>(); order.Add(s.Phase); } by[s.Phase].Add(s); }
            sb.AppendLine(); sb.AppendLine("Phase       avg/max MHz   avg/max W  hot C  s>=3300  min mV at >=90% load (sampled, not true droop)");
            foreach (string p in order)
            {
                double c = 0, w = 0, over = 0, last = -1; int mc = 0, mw = 0, hot = 0, minMv = int.MaxValue;
                foreach (var s in by[p])
                {
                    c += s.GfxClkMHz; w += s.BoardPowerW; mc = Math.Max(mc, s.GfxClkMHz); mw = Math.Max(mw, s.BoardPowerW); hot = Math.Max(hot, s.HotspotTempC);
                    if (s.GfxClkMHz >= 3300 && last >= 0) over += Math.Min(0.2, s.TimeSec - last);
                    last = s.TimeSec;
                    if (s.GfxActivityPct >= 90 && s.VoltageMv > 0) minMv = Math.Min(minMv, s.VoltageMv);
                }
                int n = by[p].Count;
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,-10} {1,6:F0}/{2,-5} {3,6:F0}/{4,-4} {5,5} {6,8:F1}  {7}", p, c / n, mc, w / n, mw, hot, over, minMv == int.MaxValue ? "n/a" : minMv.ToString()));
            }
        }
    }
}
