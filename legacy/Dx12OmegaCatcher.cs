using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuBoostSpikeBenchDx12Omega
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

    // =========================================================================
    // DX12 OMEGA ENGINE:
    //   - 3 Frames In-Flight (Ring-Buffered Allocators -> ZERO CPU bubbles!)
    //   - DIRECT Queue: Flip-Model Tearing Swapchain + Graphics Explosion + Dynamic TLAS Rebuild
    //   - ASYNC COMPUTE Queue: SM6.5 DXR RayQuery + Wave32 FP16 + LDS/Atomics + Scalar-3333 + Verify
    //   - SDMA COPY Queue: 256MB GPU-to-GPU VRAM DMA thrashing concurrently
    // =========================================================================
    internal sealed class Dx12OmegaEngine : IDisposable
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

        public const int VramElements = 16 * 1024 * 1024; // 256 MB
        public const int VerifyElements = 8192;
        private const uint WinW = 1280, WinH = 720;

        private IntPtr _hwnd, _factory, _swapChain, _device;
        private IntPtr _qDirect, _qAsync, _qCopy;
        private IntPtr _fenceDirect, _fenceAsync, _fenceCopy, _evDirect, _evAsync, _evCopy;
        private ulong _fvDirect = 0, _fvAsync = 0, _fvCopy = 0;

        // 3-frame ring buffers (ZERO CPU wait bubbles!)
        private IntPtr[] _allocDirect = new IntPtr[FramesInFlight], _listDirect = new IntPtr[FramesInFlight];
        private IntPtr[] _allocAsync  = new IntPtr[FramesInFlight], _listAsync  = new IntPtr[FramesInFlight];
        private IntPtr[] _allocCopy   = new IntPtr[FramesInFlight], _listCopy   = new IntPtr[FramesInFlight];
        private ulong[]  _slotDirectFv = new ulong[FramesInFlight], _slotAsyncFv = new ulong[FramesInFlight], _slotCopyFv = new ulong[FramesInFlight];
        private int _slot = 0;

        private IntPtr _rootSig, _rtvHeap;
        private uint _rtvInc;
        private D3D12_CPU_DESCRIPTOR_HANDLE _rtvBase;
        private IntPtr[] _backBuffers = new IntPtr[FramesInFlight];

        private IntPtr _vbUpload, _instUpload, _blasBuf, _tlasBuf, _scratchBuf;
        private D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC _tlasBuildDesc;
        private IntPtr _bufDirect, _bufAsync, _bufCopySrc, _bufCopyDst, _bufVerify, _bufReadback;
        private ulong _vaTlas, _vaDirect, _vaAsync, _vaVerify;

        private IntPtr _psoRayQuery, _psoFp16Wave32, _psoLdsAtomics, _psoScalar, _psoVerify, _psoGfxExplosion;
        public long PresentCount { get; private set; }
        public long TlasRebuildCount { get; private set; }

        private static T Vtbl<T>(IntPtr o, int idx) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), idx * IntPtr.Size), typeof(T)) as T; }
        private static void SafeRelease(ref IntPtr p) { if (p != IntPtr.Zero) { Vtbl<ReleaseDel>(p, 2)(p); p = IntPtr.Zero; } }
        private static void ThrowIfFailed(int hr, string name) { if (hr < 0) throw new Exception(string.Format("{0} failed: 0x{1:X8}", name, hr)); }

        public Dx12OmegaEngine()
        {
            _hwnd = CreateWindowExW(0, "STATIC", "DX12 Omega 3-Queue DXR+LDS Catcher", 0x90000000u, 40, 40, (int)WinW, (int)WinH, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            ShowWindow(_hwnd, 4);

            Guid iidFac = IID_IDXGIFactory4, iidDev5 = IID_ID3D12Device5;
            ThrowIfFailed(CreateDXGIFactory2(0, ref iidFac, out _factory), "CreateDXGIFactory2");
            ThrowIfFailed(D3D12CreateDevice(IntPtr.Zero, D3D_FEATURE_LEVEL_12_1, ref iidDev5, out _device), "D3D12CreateDevice5");

            CreateQueueRing(D3D12_COMMAND_LIST_TYPE_DIRECT,  out _qDirect, _allocDirect, _listDirect, out _fenceDirect, out _evDirect);
            CreateQueueRing(D3D12_COMMAND_LIST_TYPE_COMPUTE, out _qAsync,  _allocAsync,  _listAsync,  out _fenceAsync,  out _evAsync);
            CreateQueueRing(D3D12_COMMAND_LIST_TYPE_COPY,    out _qCopy,   _allocCopy,   _listCopy,   out _fenceCopy,   out _evCopy);

            // Flip-Model Tearing Swapchain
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

            // Root Signature: Param 0 = 4x 32-bit constants (b0), Param 1 = Root SRV (t0 = TLAS), Param 2 = Root UAV (u0)
            var rparams = new D3D12_ROOT_PARAMETER[3];
            rparams[0] = new D3D12_ROOT_PARAMETER { ParameterType = 1, Constants  = new D3D12_ROOT_CONSTANTS  { ShaderRegister = 0, Num32BitValues = 4 }, ShaderVisibility = 0 };
            rparams[1] = new D3D12_ROOT_PARAMETER { ParameterType = 3, Descriptor = new D3D12_ROOT_DESCRIPTOR { ShaderRegister = 0 }, ShaderVisibility = 0 };
            rparams[2] = new D3D12_ROOT_PARAMETER { ParameterType = 4, Descriptor = new D3D12_ROOT_DESCRIPTOR { ShaderRegister = 0 }, ShaderVisibility = 0 };
            GCHandle hParams = GCHandle.Alloc(rparams, GCHandleType.Pinned);
            IntPtr sigBlob = IntPtr.Zero, errBlob = IntPtr.Zero;
            try
            {
                var rsDesc = new D3D12_ROOT_SIGNATURE_DESC { NumParameters = 3, pParameters = hParams.AddrOfPinnedObject() };
                ThrowIfFailed(D3D12SerializeRootSignature(ref rsDesc, 1, out sigBlob, out errBlob), "SerializeRS");
                Guid iidRs = IID_ID3D12RootSignature;
                IntPtr bPtr = Vtbl<BlobPtrDel>(sigBlob, 3)(sigBlob); UIntPtr bLen = Vtbl<BlobSizeDel>(sigBlob, 4)(sigBlob);
                ThrowIfFailed(Vtbl<CreateRootSignatureDel>(_device, 16)(_device, 0, bPtr, bLen, ref iidRs, out _rootSig), "CreateRS");
            }
            finally { hParams.Free(); SafeRelease(ref sigBlob); SafeRelease(ref errBlob); }

            // 1 GB VRAM buffers
            _bufDirect   = CreateBuffer((ulong)VramElements * 16UL, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufAsync    = CreateBuffer((ulong)VramElements * 16UL, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufCopySrc  = CreateBuffer((ulong)VramElements * 16UL, D3D12_HEAP_TYPE_DEFAULT, 0, D3D12_RESOURCE_STATE_COMMON);
            _bufCopyDst  = CreateBuffer((ulong)VramElements * 16UL, D3D12_HEAP_TYPE_DEFAULT, 0, D3D12_RESOURCE_STATE_COMMON);
            _bufVerify   = CreateBuffer((ulong)VerifyElements * 4UL, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufReadback = CreateBuffer((ulong)VerifyElements * 4UL, D3D12_HEAP_TYPE_READBACK, 0, D3D12_RESOURCE_STATE_COPY_DEST);

            var getVa = Vtbl<GetGpuVaDel>(_bufDirect, 11);
            _vaDirect = getVa(_bufDirect); _vaAsync = getVa(_bufAsync); _vaVerify = getVa(_bufVerify);

            BuildBvhScene();

            _psoRayQuery     = CreateComputePso65(ShaderRayQuery);
            _psoFp16Wave32   = CreateComputePso65(ShaderFp16Wave32);
            _psoLdsAtomics   = CreateComputePso65(ShaderLdsAtomics);
            _psoScalar       = CreateComputePso65(ShaderScalar);
            _psoVerify       = CreateComputePso65(ShaderVerify);
            _psoGfxExplosion = CreateGraphicsPso65(ShaderGfxExplosion);
        }

        private void CreateQueueRing(int type, out IntPtr q, IntPtr[] allocs, IntPtr[] lists, out IntPtr fence, out IntPtr ev)
        {
            Guid iidQ = IID_ID3D12CommandQueue, iidA = IID_ID3D12CommandAllocator, iidL = IID_ID3D12GraphicsCmdList4, iidF = IID_ID3D12Fence;
            var qd = new D3D12_COMMAND_QUEUE_DESC { Type = type };
            ThrowIfFailed(Vtbl<CreateCommandQueueDel>(_device, 8)(_device, ref qd, ref iidQ, out q), "CreateQueue");
            for (int i = 0; i < FramesInFlight; i++)
            {
                ThrowIfFailed(Vtbl<CreateCommandAllocatorDel>(_device, 9)(_device, type, ref iidA, out allocs[i]), "CreateAlloc");
                ThrowIfFailed(Vtbl<CreateCommandListDel>(_device, 12)(_device, 0, type, allocs[i], IntPtr.Zero, ref iidL, out lists[i]), "CreateList");
                ThrowIfFailed(Vtbl<ListCloseDel>(lists[i], 9)(lists[i]), "CloseList");
            }
            ThrowIfFailed(Vtbl<CreateFenceDel>(_device, 36)(_device, 0, 0, ref iidF, out fence), "CreateFence");
            ev = CreateEvent(IntPtr.Zero, false, false, null);
        }

        private IntPtr CreateBuffer(ulong byteSize, int heapType, int flags, int initState)
        {
            ulong aligned = (byteSize + 255UL) & ~255UL;
            var hp = new D3D12_HEAP_PROPERTIES { Type = heapType, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC { Dimension = D3D12_RESOURCE_DIMENSION_BUFFER, Width = aligned, Height = 1, DepthOrArraySize = 1, MipLevels = 1, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR, Flags = flags };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            ThrowIfFailed(Vtbl<CreateCommittedResourceDel>(_device, 27)(_device, ref hp, 0, ref rd, initState, IntPtr.Zero, ref iid, out res), "CreateBuffer");
            return res;
        }

        private void BuildBvhScene()
        {
            const int numTris = 16384, numVerts = numTris * 3;
            float[] verts = new float[numVerts * 3];
            var rng = new Random(42);
            for (int t = 0; t < numTris; t++)
            {
                float cx = (float)(rng.NextDouble() * 40.0 - 20.0), cy = (float)(rng.NextDouble() * 40.0 - 20.0), cz = (float)(rng.NextDouble() * 40.0 - 20.0);
                for (int v = 0; v < 3; v++) { int b = (t * 3 + v) * 3; verts[b] = cx + (float)(rng.NextDouble() * 2.5 - 1.25); verts[b + 1] = cy + (float)(rng.NextDouble() * 2.5 - 1.25); verts[b + 2] = cz + (float)(rng.NextDouble() * 2.5 - 1.25); }
            }
            _vbUpload = CreateBuffer((ulong)(verts.Length * 4), D3D12_HEAP_TYPE_UPLOAD, 0, D3D12_RESOURCE_STATE_GENERIC_READ);
            IntPtr pVb; ThrowIfFailed(Vtbl<ResMapDel>(_vbUpload, 8)(_vbUpload, 0, IntPtr.Zero, out pVb), "MapVB");
            Marshal.Copy(verts, 0, pVb, verts.Length); Vtbl<ResUnmapDel>(_vbUpload, 9)(_vbUpload, 0, IntPtr.Zero);
            ulong vbVa = Vtbl<GetGpuVaDel>(_vbUpload, 11)(_vbUpload);

            var geom = new D3D12_RAYTRACING_GEOMETRY_DESC { Type = 0, Flags = 1, Triangles = new D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC { VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT, VertexCount = numVerts, VertexBuffer = new D3D12_GPU_VIRTUAL_ADDRESS_AND_STRIDE { StartAddress = vbVa, StrideInBytes = 12 } } };
            GCHandle hGeom = GCHandle.Alloc(geom, GCHandleType.Pinned);
            try
            {
                var blasInputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS { Type = 1, Flags = 4, NumDescs = 1, pGeometryDescs = hGeom.AddrOfPinnedObject() };
                D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO blasInfo, tlasInfo;
                Vtbl<GetPrebuildInfoDel>(_device, 63)(_device, ref blasInputs, out blasInfo);
                const int numInst = 64;
                var tlasInputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS { Type = 0, Flags = 4, NumDescs = numInst };
                Vtbl<GetPrebuildInfoDel>(_device, 63)(_device, ref tlasInputs, out tlasInfo);

                _blasBuf    = CreateBuffer(blasInfo.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_AS);
                _tlasBuf    = CreateBuffer(tlasInfo.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_AS);
                _scratchBuf = CreateBuffer(Math.Max(blasInfo.ScratchDataSizeInBytes, tlasInfo.ScratchDataSizeInBytes), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);

                ulong blasVa = Vtbl<GetGpuVaDel>(_blasBuf, 11)(_blasBuf), scrVa = Vtbl<GetGpuVaDel>(_scratchBuf, 11)(_scratchBuf);
                _vaTlas = Vtbl<GetGpuVaDel>(_tlasBuf, 11)(_tlasBuf);

                int instSz = Marshal.SizeOf(typeof(D3D12_RAYTRACING_INSTANCE_DESC));
                _instUpload = CreateBuffer((ulong)(instSz * numInst), D3D12_HEAP_TYPE_UPLOAD, 0, D3D12_RESOURCE_STATE_GENERIC_READ);
                IntPtr pInst; ThrowIfFailed(Vtbl<ResMapDel>(_instUpload, 8)(_instUpload, 0, IntPtr.Zero, out pInst), "MapInst");
                for (int i = 0; i < numInst; i++)
                {
                    float ox = ((i % 4) - 1.5f) * 14f, oy = (((i / 4) % 4) - 1.5f) * 14f, oz = ((i / 16) - 1.5f) * 14f;
                    Marshal.StructureToPtr(new D3D12_RAYTRACING_INSTANCE_DESC { Transform = new float[] { 1,0,0,ox, 0,1,0,oy, 0,0,1,oz }, InstanceIDAndMask = (0xFFu << 24) | (uint)i, AccelerationStructure = blasVa }, IntPtr.Add(pInst, i * instSz), false);
                }
                Vtbl<ResUnmapDel>(_instUpload, 9)(_instUpload, 0, IntPtr.Zero);
                tlasInputs.InstanceDescs = Vtbl<GetGpuVaDel>(_instUpload, 11)(_instUpload);
                _tlasBuildDesc = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC { DestAccelerationStructureData = _vaTlas, Inputs = tlasInputs, ScratchAccelerationStructureData = scrVa };

                Vtbl<AllocResetDel>(_allocDirect[0], 8)(_allocDirect[0]);
                Vtbl<ListResetDel>(_listDirect[0], 10)(_listDirect[0], _allocDirect[0], IntPtr.Zero);
                var blasBuild = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC { DestAccelerationStructureData = blasVa, Inputs = blasInputs, ScratchAccelerationStructureData = scrVa };
                Vtbl<BuildAsDel>(_listDirect[0], 72)(_listDirect[0], ref blasBuild, 0, IntPtr.Zero);
                var u1 = new D3D12_RESOURCE_BARRIER { Type = 2, UAV = new D3D12_RESOURCE_UAV_BARRIER { pResource = _blasBuf } };
                Vtbl<ResourceBarrierDel>(_listDirect[0], 26)(_listDirect[0], 1, ref u1);
                Vtbl<BuildAsDel>(_listDirect[0], 72)(_listDirect[0], ref _tlasBuildDesc, 0, IntPtr.Zero);
                var u2 = new D3D12_RESOURCE_BARRIER { Type = 2, UAV = new D3D12_RESOURCE_UAV_BARRIER { pResource = _tlasBuf } };
                Vtbl<ResourceBarrierDel>(_listDirect[0], 26)(_listDirect[0], 1, ref u2);
                Vtbl<ListCloseDel>(_listDirect[0], 9)(_listDirect[0]);
                Vtbl<ExecuteCommandListsDel>(_qDirect, 10)(_qDirect, 1, new[] { _listDirect[0] });
                Vtbl<QueueSignalDel>(_qDirect, 14)(_qDirect, _fenceDirect, ++_fvDirect);
                ThrowIfFailed(WaitFence(_qDirect, _fenceDirect, _evDirect, _fvDirect), "BuildBVH");
            }
            finally { hGeom.Free(); }
        }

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

        // 3) UE5 Nanite-style LDS (groupshared SRAM) + Global InterlockedAdd Atomics Stress!
        private const string ShaderLdsAtomics = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RaytracingAccelerationStructure tlas : register(t0);
RWStructuredBuffer<uint> outBuf : register(u0);
groupshared uint lds[256];
[numthreads(64, 1, 1)]
void CSMain(uint3 tid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID)
{
    uint lid = gtid.x;
    lds[lid] = tid.x ^ seed;
    lds[lid + 64] = (tid.x * 1664525u) ^ seed;
    lds[lid + 128] = (tid.x * 2654435761u) ^ seed;
    lds[lid + 192] = ~tid.x;
    GroupMemoryBarrierWithGroupSync();
    uint acc = 0;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        uint a = (lid * 3u + i) & 255u;
        uint b = (lid * 7u + i * 5u) & 255u;
        uint prev;
        InterlockedAdd(lds[a], lds[b] ^ i, prev);
        acc ^= prev;
        GroupMemoryBarrierWithGroupSync();
    }
    uint gidx = (tid.x ^ seed) & 65535u;
    InterlockedAdd(outBuf[gidx], acc);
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

        public int CheckDeviceRemoved() { return Vtbl<GetDeviceRemovedReasonDel>(_device, 37)(_device); }
        public void PumpMessages() { MSG m; while (PeekMessageW(out m, _hwnd, 0, 0, 1)) { TranslateMessage(ref m); DispatchMessageW(ref m); } }

        private int WaitFence(IntPtr q, IntPtr fence, IntPtr ev, ulong targetVal)
        {
            if (targetVal == 0) return CheckDeviceRemoved();
            if (Vtbl<FenceGetCompletedDel>(fence, 8)(fence) < targetVal)
            {
                Vtbl<FenceSetEventDel>(fence, 9)(fence, targetVal, ev);
                if (WaitForSingleObject(ev, 5000) != 0) { int rem = CheckDeviceRemoved(); return rem != 0 ? rem : DXGI_ERROR_DEVICE_HUNG; }
            }
            return CheckDeviceRemoved();
        }

        private void RecordCS(IntPtr list, IntPtr pso, ulong uavVa, uint groups, uint iters, uint seed, uint mode)
        {
            Vtbl<SetRootSigDel>(list, 29)(list, _rootSig);
            Vtbl<SetPsoDel>(list, 25)(list, pso);
            uint[] consts = { iters, seed, (uint)(VramElements - 1), mode };
            GCHandle h = GCHandle.Alloc(consts, GCHandleType.Pinned);
            try { Vtbl<SetRoot32BitConstsDel>(list, 35)(list, 0, 4, h.AddrOfPinnedObject(), 0); }
            finally { h.Free(); }
            Vtbl<SetRootSrvDel>(list, 39)(list, 1, _vaTlas);
            Vtbl<SetRootUavDel>(list, 41)(list, 2, uavVa);
            Vtbl<DispatchDel>(list, 14)(list, groups, 1, 1);
        }

        // 3-FRAME PIPELINED SUBMISSION (ZERO CPU BUBBLES!):
        // Only waits for slot (N - 3), keeping 3 frames continuously in-flight across DIRECT + ASYNC + SDMA!
        public void SubmitPipelinedFrame(bool heavyMode, bool rebuildTlas, uint seed, bool queueVerify, uint verifySeed, bool verifyAccum, out int tdrHr)
        {
            int s = _slot;
            _slot = (_slot + 1) % FramesInFlight;

            // Wait only for THIS ring slot's previous work (2-3 frames ago) -> GPU never stalls!
            int h1 = WaitFence(_qDirect, _fenceDirect, _evDirect, _slotDirectFv[s]);
            int h2 = WaitFence(_qAsync,  _fenceAsync,  _evAsync,  _slotAsyncFv[s]);
            int h3 = WaitFence(_qCopy,   _fenceCopy,   _evCopy,   _slotCopyFv[s]);
            tdrHr = h1 != 0 ? h1 : (h2 != 0 ? h2 : h3);
            if (tdrHr != 0) return;

            uint bbIdx = Vtbl<SwapGetBackBufIdxDel>(_swapChain, 36)(_swapChain);
            IntPtr bb = _backBuffers[bbIdx];
            var rtv = new D3D12_CPU_DESCRIPTOR_HANDLE { ptr = new UIntPtr(_rtvBase.ptr.ToUInt64() + bbIdx * _rtvInc) };

            // 1) DIRECT Queue: optional Dynamic TLAS Rebuild + Pixel-Shader Inline RayQuery Explosion + Present!
            Vtbl<AllocResetDel>(_allocDirect[s], 8)(_allocDirect[s]);
            Vtbl<ListResetDel>(_listDirect[s], 10)(_listDirect[s], _allocDirect[s], IntPtr.Zero);
            if (rebuildTlas)
            {
                Vtbl<BuildAsDel>(_listDirect[s], 72)(_listDirect[s], ref _tlasBuildDesc, 0, IntPtr.Zero);
                var ub = new D3D12_RESOURCE_BARRIER { Type = 2, UAV = new D3D12_RESOURCE_UAV_BARRIER { pResource = _tlasBuf } };
                Vtbl<ResourceBarrierDel>(_listDirect[s], 26)(_listDirect[s], 1, ref ub);
                TlasRebuildCount++;
            }
            var b1 = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = bb, Subresource = 0xFFFFFFFF, StateBefore = D3D12_RESOURCE_STATE_PRESENT, StateAfter = D3D12_RESOURCE_STATE_RENDER_TARGET } };
            Vtbl<ResourceBarrierDel>(_listDirect[s], 26)(_listDirect[s], 1, ref b1);
            var vp = new D3D12_VIEWPORT { Width = WinW, Height = WinH, MinDepth = 0, MaxDepth = 1 };
            var sc = new D3D12_RECT { right = (int)WinW, bottom = (int)WinH };
            // During light boost climb, skip heavy PS-RayQuery quads so board power drops to ~110W -> 3330+ MHz!
            if (heavyMode)
            {
                Vtbl<SetRootSigDel>(_listDirect[s], 30)(_listDirect[s], _rootSig);
                Vtbl<SetPsoDel>(_listDirect[s], 25)(_listDirect[s], _psoGfxExplosion);
                Vtbl<RSSetViewportsDel>(_listDirect[s], 21)(_listDirect[s], 1, new[] { vp });
                Vtbl<RSSetScissorDel>(_listDirect[s], 22)(_listDirect[s], 1, new[] { sc });
                Vtbl<OMSetRtvsDel>(_listDirect[s], 46)(_listDirect[s], 1, new[] { rtv }, 0, IntPtr.Zero);
                Vtbl<IASetTopologyDel>(_listDirect[s], 20)(_listDirect[s], D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                uint[] gConsts = { 8u, seed, 0, 0 };
                GCHandle hg = GCHandle.Alloc(gConsts, GCHandleType.Pinned);
                try { Vtbl<SetRoot32BitConstsDel>(_listDirect[s], 36)(_listDirect[s], 0, 4, hg.AddrOfPinnedObject(), 0); }
                finally { hg.Free(); }
                Vtbl<SetRootSrvDel>(_listDirect[s], 40 /*SetGraphicsRootSRV*/)(_listDirect[s], 1, _vaTlas);
                Vtbl<DrawInstancedDel>(_listDirect[s], 12)(_listDirect[s], 1200u * 6u, 1, 0, 0);
            }
            var b2 = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = bb, Subresource = 0xFFFFFFFF, StateBefore = D3D12_RESOURCE_STATE_RENDER_TARGET, StateAfter = D3D12_RESOURCE_STATE_PRESENT } };
            Vtbl<ResourceBarrierDel>(_listDirect[s], 26)(_listDirect[s], 1, ref b2);
            Vtbl<ListCloseDel>(_listDirect[s], 9)(_listDirect[s]);

            // 2) ASYNC COMPUTE Queue: either Scalar-3333 boost OR Heavy DXR + Wave32 FP16 + LDS/Atomics + Verify!
            Vtbl<AllocResetDel>(_allocAsync[s], 8)(_allocAsync[s]);
            Vtbl<ListResetDel>(_listAsync[s], 10)(_listAsync[s], _allocAsync[s], IntPtr.Zero);
            if (heavyMode)
            {
                RecordCS(_listAsync[s], _psoRayQuery,   _vaAsync,  8192,  4, seed + 111u, 0);
                RecordCS(_listAsync[s], _psoFp16Wave32, _vaAsync, 16384, 96, seed + 222u, 0);
                RecordCS(_listAsync[s], _psoLdsAtomics, _vaDirect, 4096, 32, seed + 333u, 0);
            }
            else
            {
                RecordCS(_listAsync[s], _psoScalar, _vaAsync, 2, 16384, seed, 0);
            }
            if (queueVerify) RecordCS(_listAsync[s], _psoVerify, _vaVerify, VerifyElements / 64, 48, verifySeed, verifyAccum ? 1u : 0u);
            Vtbl<ListCloseDel>(_listAsync[s], 9)(_listAsync[s]);

            // 3) SDMA COPY Queue (during heavy mode): 256MB VRAM-to-VRAM DMA!
            if (heavyMode)
            {
                Vtbl<AllocResetDel>(_allocCopy[s], 8)(_allocCopy[s]);
                Vtbl<ListResetDel>(_listCopy[s], 10)(_listCopy[s], _allocCopy[s], IntPtr.Zero);
                Vtbl<CopyResourceDel>(_listCopy[s], 17)(_listCopy[s], _bufCopyDst, _bufCopySrc);
                Vtbl<ListCloseDel>(_listCopy[s], 9)(_listCopy[s]);
            }

            // Proper cross-queue sync when rebuilding TLAS:
            // 1) DIRECT waits for all prior ASYNC RayQuery work to finish before overwriting _tlasBuf!
            // 2) ASYNC waits for DIRECT's TLAS rebuild to finish before reading _tlasBuf!
            if (rebuildTlas && _fvAsync > 0) Vtbl<QueueWaitDel>(_qDirect, 15)(_qDirect, _fenceAsync, _fvAsync);
            Vtbl<ExecuteCommandListsDel>(_qDirect, 10)(_qDirect, 1, new[] { _listDirect[s] });
            _slotDirectFv[s] = ++_fvDirect;
            Vtbl<QueueSignalDel>(_qDirect, 14)(_qDirect, _fenceDirect, _fvDirect);

            if (rebuildTlas) Vtbl<QueueWaitDel>(_qAsync, 15)(_qAsync, _fenceDirect, _fvDirect);
            Vtbl<ExecuteCommandListsDel>(_qAsync, 10)(_qAsync, 1, new[] { _listAsync[s] });
            _slotAsyncFv[s] = ++_fvAsync;
            Vtbl<QueueSignalDel>(_qAsync, 14)(_qAsync, _fenceAsync, _fvAsync);

            if (heavyMode)
            {
                Vtbl<ExecuteCommandListsDel>(_qCopy, 10)(_qCopy, 1, new[] { _listCopy[s] });
                _slotCopyFv[s] = ++_fvCopy;
                Vtbl<QueueSignalDel>(_qCopy, 14)(_qCopy, _fenceCopy, _fvCopy);
            }
            else _slotCopyFv[s] = 0;

            int phr = Vtbl<SwapPresentDel>(_swapChain, 8)(_swapChain, 0, DXGI_PRESENT_ALLOW_TEARING);
            PresentCount++;
            if (phr < 0) { int r = CheckDeviceRemoved(); tdrHr = r != 0 ? r : phr; }
        }

        public int DrainAll()
        {
            int h1 = WaitFence(_qDirect, _fenceDirect, _evDirect, _fvDirect);
            int h2 = WaitFence(_qAsync,  _fenceAsync,  _evAsync,  _fvAsync);
            int h3 = WaitFence(_qCopy,   _fenceCopy,   _evCopy,   _fvCopy);
            return h1 != 0 ? h1 : (h2 != 0 ? h2 : h3);
        }

        public int ReadbackVerify(List<uint> seeds, uint iters, out int tdrHr)
        {
            tdrHr = DrainAll();
            if (tdrHr != 0) return -1;
            Vtbl<AllocResetDel>(_allocDirect[0], 8)(_allocDirect[0]);
            Vtbl<ListResetDel>(_listDirect[0], 10)(_listDirect[0], _allocDirect[0], IntPtr.Zero);
            var b1 = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = _bufVerify, Subresource = 0xFFFFFFFF, StateBefore = D3D12_RESOURCE_STATE_UNORDERED_ACCESS, StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE } };
            Vtbl<ResourceBarrierDel>(_listDirect[0], 26)(_listDirect[0], 1, ref b1);
            Vtbl<CopyResourceDel>(_listDirect[0], 17)(_listDirect[0], _bufReadback, _bufVerify);
            var b2 = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = _bufVerify, Subresource = 0xFFFFFFFF, StateBefore = D3D12_RESOURCE_STATE_COPY_SOURCE, StateAfter = D3D12_RESOURCE_STATE_UNORDERED_ACCESS } };
            Vtbl<ResourceBarrierDel>(_listDirect[0], 26)(_listDirect[0], 1, ref b2);
            Vtbl<ListCloseDel>(_listDirect[0], 9)(_listDirect[0]);
            Vtbl<ExecuteCommandListsDel>(_qDirect, 10)(_qDirect, 1, new[] { _listDirect[0] });
            Vtbl<QueueSignalDel>(_qDirect, 14)(_qDirect, _fenceDirect, ++_fvDirect);
            tdrHr = WaitFence(_qDirect, _fenceDirect, _evDirect, _fvDirect);
            if (tdrHr != 0) return -1;

            IntPtr ptr;
            if (Vtbl<ResMapDel>(_bufReadback, 8)(_bufReadback, 0, IntPtr.Zero, out ptr) < 0) return -1;
            int mismatches = 0;
            try
            {
                for (uint i = 0; i < VerifyElements; i++)
                {
                    uint gpuVal = (uint)Marshal.ReadInt32(ptr, (int)(i * 4));
                    uint expected = 0;
                    for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                    {
                        uint seed = seeds[sIdx];
                        uint h = unchecked((i * 747796405u + 2891336453u) ^ seed);
                        uint h2 = unchecked((i * 2654435761u) ^ (seed * 374761393u));
                        for (uint k = 0; k < iters; k++) { h = unchecked(((h >> (int)((h >> 28) + 4u)) ^ h) * 277803737u); h = (h >> 22) ^ h; h2 = (h2 << 13) ^ h2; h2 = (h2 >> 17) ^ h2; h2 = ((h2 << 5) ^ h2) ^ h; }
                        expected ^= (h ^ h2);
                    }
                    if (gpuVal != expected) mismatches++;
                }
            }
            finally { Vtbl<ResUnmapDel>(_bufReadback, 9)(_bufReadback, 0, IntPtr.Zero); }
            return mismatches;
        }

        public void Dispose()
        {
            DrainAll();
            if (_evDirect != IntPtr.Zero) CloseHandle(_evDirect);
            if (_evAsync  != IntPtr.Zero) CloseHandle(_evAsync);
            if (_evCopy   != IntPtr.Zero) CloseHandle(_evCopy);
            SafeRelease(ref _psoGfxExplosion); SafeRelease(ref _psoVerify); SafeRelease(ref _psoScalar);
            SafeRelease(ref _psoLdsAtomics); SafeRelease(ref _psoFp16Wave32); SafeRelease(ref _psoRayQuery);
            for (int i = 0; i < FramesInFlight; i++)
            {
                SafeRelease(ref _backBuffers[i]);
                SafeRelease(ref _listDirect[i]); SafeRelease(ref _allocDirect[i]);
                SafeRelease(ref _listAsync[i]);  SafeRelease(ref _allocAsync[i]);
                SafeRelease(ref _listCopy[i]);   SafeRelease(ref _allocCopy[i]);
            }
            SafeRelease(ref _swapChain); SafeRelease(ref _rtvHeap);
            SafeRelease(ref _scratchBuf); SafeRelease(ref _tlasBuf); SafeRelease(ref _blasBuf); SafeRelease(ref _instUpload); SafeRelease(ref _vbUpload);
            SafeRelease(ref _bufReadback); SafeRelease(ref _bufVerify); SafeRelease(ref _bufCopyDst); SafeRelease(ref _bufCopySrc);
            SafeRelease(ref _bufAsync); SafeRelease(ref _bufDirect); SafeRelease(ref _rootSig);
            SafeRelease(ref _fenceCopy); SafeRelease(ref _qCopy);
            SafeRelease(ref _fenceAsync); SafeRelease(ref _qAsync);
            SafeRelease(ref _fenceDirect); SafeRelease(ref _qDirect);
            SafeRelease(ref _device); SafeRelease(ref _factory);
            if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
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
            public int SamplesOver3200, SamplesOver3300, SamplesOver3400, IntegrityErrors;
        }

        private static readonly object SampleLock = new object();
        private static readonly List<AdlTelemetry.Sample> AllSamples = new List<AdlTelemetry.Sample>();
        private static volatile string CurrentPhase = "Idle";
        private static volatile bool StopTelemetry = false;

        public static int Run(string[] args) { return Main(args); }

        static int Main(string[] args)
        {
            int totalSec = 180; // 3-minute full soak by default!
            string csvPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if ((a == "--duration" || a == "-d") && i + 1 < args.Length) int.TryParse(args[++i], out totalSec);
                else if (a == "--quick") totalSec = 60;
                else if (a == "--csv" && i + 1 < args.Length) csvPath = args[++i];
            }
            if (string.IsNullOrEmpty(csvPath))
                csvPath = Path.Combine(Environment.CurrentDirectory, string.Format("dx12_omega_log_{0:yyyyMMdd_HHmmss}.csv", DateTime.Now));

            Console.WriteLine("=====================================================================================================");
            Console.WriteLine("  AMD RDNA4 DX12 OMEGA CATCHER (3-Frame Pipelined: Swapchain+PS-RayQuery+DynTLAS+AsyncFP16+LDS+SDMA)");
            Console.WriteLine("  Zero-bubble 3-queue concurrency + Dynamic BVH rebuilds + 3333MHz->430W chaos + thermal soak");
            Console.WriteLine("=====================================================================================================");

            using (var adl = new AdlTelemetry())
            using (var eng = new Dx12OmegaEngine())
            using (var csvWriter = new StreamWriter(csvPath, false, Encoding.UTF8))
            {
                csvWriter.WriteLine("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,MemActivityPct,VoltageMv,BoardPowerW,EdgeTempC,HotspotTempC,MemTempC,FanRpm");
                csvWriter.Flush();

                Console.WriteLine("GPU (ADL2)     : " + (adl.Available ? adl.AdapterName : "ADL2 unavailable"));
                Console.WriteLine("Total duration : " + totalSec + "s");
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
                var phaseErrors = new Dictionary<string, int>();
                int tdrHr = 0;
                uint verifySeed = 0x0AA09070u;
                var rng = new Random(9070);

                int preSec   = Math.Max(15, totalSec / 6);
                int chaosSec = Math.Max(30, totalSec / 2);
                int deepSec  = Math.Max(15, totalSec - preSec - chaosSec);

                try
                {
                    // 1) Full 3-Queue Pipelined Thermal Soak (Dynamic TLAS + PS RayQuery + Async RT/FP16/LDS + 256MB SDMA)
                    RunPhase(phaseOrder, phaseErrors, "Omega-HeatSoak", preSec, (ref int hr, ref uint vs, ref int errs) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 1;
                        while (sw.Elapsed.TotalSeconds < preSec && hr == 0)
                        {
                            eng.PumpMessages();
                            eng.SubmitPipelinedFrame(true, (seed % 4) == 0, seed++, false, 0, false, out hr);
                        }
                        if (hr == 0) hr = eng.DrainAll();
                    }, ref tdrHr, ref verifySeed);

                    // 2) Omega-3333-Chaos: 3-Frame Pipelined Uncapped Present (3330+ MHz) <-> Zero-Gap Dynamic-TLAS + DXR + LDS + SDMA Shock!
                    RunPhase(phaseOrder, phaseErrors, "Omega-3333-Chaos", chaosSec, (ref int hr, ref uint vs, ref int errs) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 1000;
                        var seeds = new List<uint>();
                        while (sw.Elapsed.TotalSeconds < chaosSec && hr == 0)
                        {
                            int climbMs = rng.Next(400, 900);
                            var climb = Stopwatch.StartNew();
                            while (climb.ElapsedMilliseconds < climbMs && sw.Elapsed.TotalSeconds < chaosSec && hr == 0)
                            {
                                eng.PumpMessages();
                                eng.SubmitPipelinedFrame(false, false, seed++, false, 0, false, out hr);
                            }
                            if (sw.Elapsed.TotalSeconds >= chaosSec || hr != 0) break;

                            int shockMs = rng.Next(40, 140);
                            var shock = Stopwatch.StartNew();
                            while (shock.ElapsedMilliseconds < shockMs && sw.Elapsed.TotalSeconds < chaosSec && hr == 0)
                            {
                                uint s = vs++;
                                eng.SubmitPipelinedFrame(true, true /*rebuild TLAS every shock frame!*/, seed++, true, s, seeds.Count > 0, out hr);
                                seeds.Add(s);
                            }
                        }
                        if (hr == 0 && seeds.Count > 0) { int e = eng.ReadbackVerify(seeds, 48, out hr); if (e > 0) errs += e; }
                    }, ref tdrHr, ref verifySeed);

                    // 3) Omega-DeepSlam: Deep Idle (70-120ms -> ~100-700mV) -> Instant 3-Queue DXR+TLAS+LDS+SDMA -> 3333MHz Release!
                    RunPhase(phaseOrder, phaseErrors, "Omega-DeepSlam", deepSec, (ref int hr, ref uint vs, ref int errs) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 50000;
                        var seeds = new List<uint>();
                        while (sw.Elapsed.TotalSeconds < deepSec && hr == 0)
                        {
                            hr = eng.DrainAll();
                            if (hr != 0) break;
                            Thread.Sleep(rng.Next(60, 130));
                            eng.PumpMessages();
                            if (sw.Elapsed.TotalSeconds >= deepSec) break;

                            int shockMs = rng.Next(40, 100);
                            var shock = Stopwatch.StartNew();
                            while (shock.ElapsedMilliseconds < shockMs && sw.Elapsed.TotalSeconds < deepSec && hr == 0)
                            {
                                uint s = vs++;
                                eng.SubmitPipelinedFrame(true, true, seed++, true, s, seeds.Count > 0, out hr);
                                seeds.Add(s);
                            }
                            if (sw.Elapsed.TotalSeconds >= deepSec || hr != 0) break;

                            int relMs = rng.Next(250, 550);
                            var rel = Stopwatch.StartNew();
                            while (rel.ElapsedMilliseconds < relMs && sw.Elapsed.TotalSeconds < deepSec && hr == 0)
                                eng.SubmitPipelinedFrame(false, false, seed++, false, 0, false, out hr);
                        }
                        if (hr == 0 && seeds.Count > 0) { int e = eng.ReadbackVerify(seeds, 48, out hr); if (e > 0) errs += e; }
                    }, ref tdrHr, ref verifySeed);
                }
                finally
                {
                    StopTelemetry = true;
                    telemetryThread.Join(1000);
                }

                Console.WriteLine(string.Format("Total Flip-Model Presents: {0} | Dynamic TLAS Rebuilds: {1}", eng.PresentCount, eng.TlasRebuildCount));
                PrintSummary(phaseOrder, phaseErrors, tdrHr);
                int totalErr = 0; foreach (var kv in phaseErrors) totalErr += kv.Value;
                return tdrHr != 0 ? 2 : (totalErr > 0 ? 3 : 0);
            }
        }

        private delegate void PhaseBody(ref int hr, ref uint verifySeed, ref int errs);
        private static void RunPhase(List<string> order, Dictionary<string, int> phaseErrors, string name, int sec, PhaseBody body, ref int tdrHr, ref uint verifySeed)
        {
            if (tdrHr != 0) return;
            order.Add(name); CurrentPhase = name;
            Console.Write(string.Format("Running {0,-18} ({1}s)... ", name, sec));
            int errs = 0; body(ref tdrHr, ref verifySeed, ref errs);
            phaseErrors[name] = errs;
            Console.WriteLine(tdrHr != 0 ? string.Format("TDR CAUGHT! 0x{0:X8}", tdrHr) : (errs > 0 ? string.Format("CORRUPTION CAUGHT! ({0})", errs) : "OK"));
        }

        private static void PrintSummary(List<string> phaseOrder, Dictionary<string, int> phaseErrors, int tdrHr)
        {
            List<AdlTelemetry.Sample> snap;
            lock (SampleLock) { snap = new List<AdlTelemetry.Sample>(AllSamples); }
            Console.WriteLine();
            Console.WriteLine("=====================================================================================================================");
            Console.WriteLine(string.Format("{0,-16} | {1,6} | {2,7} | {3,6} | {4,5} | {5,6} | {6,6} | {7,9} | {8,9} | {9,13}",
                "Phase", "Peak", "250msPk", "AvgClk", "Util%", "AvgPwr", "PkPwr", "Min-Pk mV", "Hot/MemC", ">=3200/3300"));
            Console.WriteLine("---------------------------------------------------------------------------------------------------------------------");
            int globalPeak = 0, globalPeak250 = 0, total3200 = 0, total3300 = 0, total3400 = 0, totalErrs = 0;
            foreach (string p in phaseOrder)
            {
                var ps = snap.FindAll(x => x.Phase == p);
                if (ps.Count == 0) continue;
                var st = new PhaseStats { Name = p, SampleCount = ps.Count };
                phaseErrors.TryGetValue(p, out st.IntegrityErrors); totalErrs += st.IntegrityErrors;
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
                    "{0,-16} | {1,6} | {2,7} | {3,6:F0} | {4,4:F0}% | {5,5:F0}W | {6,5}W | {7,9} | {8,9} | {9,3}/{10,-3} ({11}ms)",
                    st.Name, st.PeakGfxClk, st.Peak250msGfxClk, st.SumGfxClk / st.SampleCount, st.SumGpuUtil / st.SampleCount,
                    st.SumPowerW / st.SampleCount, st.PeakPowerW, vRange, temps, st.SamplesOver3200, st.SamplesOver3300, st.SamplesOver3300 * 50));
            }
            Console.WriteLine("=====================================================================================================================");
            Console.WriteLine(string.Format("Overall Instant Peak GFXCLK    : {0} MHz", globalPeak));
            Console.WriteLine(string.Format("Overall 250ms Sustained Peak   : {0} MHz", globalPeak250));
            Console.WriteLine(string.Format("Samples >= 3200 / 3300 / 3400  : {0} / {1} / {2} (50ms each)", total3200, total3300, total3400));
            Console.WriteLine(string.Format("Omega GPU Math Integrity Errs  : {0}", totalErrs));
            if (tdrHr != 0) Console.WriteLine(string.Format("RESULT: DX12 OMEGA TDR / DEVICE HUNG CAUGHT! HRESULT=0x{0:X8}", tdrHr));
            else if (totalErrs > 0) Console.WriteLine("RESULT: DX12 OMEGA SILENT GPU CORRUPTION CAUGHT!");
            else Console.WriteLine("RESULT: STABLE in this 3-minute Omega soak (no TDR, 0 bitflips).");
        }
    }
}
