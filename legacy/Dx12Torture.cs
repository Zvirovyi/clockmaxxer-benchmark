using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuBoostSpikeBenchDx12Torture
{
    // =========================================================================
    // AMD ADL2 Telemetry (atiadlxx.dll)
    // =========================================================================
    internal sealed class AdlTelemetry : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr ADL_MAIN_MALLOC_CALLBACK(int size);

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Main_Control_Create(ADL_MAIN_MALLOC_CALLBACK callback, int enumConnectedAdapters, out IntPtr context);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Main_Control_Destroy(IntPtr context);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int numAdapters);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        private struct AdapterInfo
        {
            public int Size, AdapterIndex;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string UDID;
            public int BusNumber, DeviceNumber, FunctionNumber, VendorID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AdapterName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DisplayName;
            public int Present, Exist;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DriverPath;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DriverPathExt;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string PNPString;
            public int OSDisplayIndex;
        }

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr context, IntPtr info, int inputSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct ADLSingleSensorData { public int supported; public int value; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ADLPMLogDataOutput
        {
            public int size;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public ADLSingleSensorData[] sensors;
        }

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, ref ADLPMLogDataOutput data);

        private static readonly ADL_MAIN_MALLOC_CALLBACK MallocCb = size => Marshal.AllocHGlobal(size);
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
                                if (info.Present != 0 && !string.IsNullOrEmpty(info.AdapterName))
                                {
                                    _adapterIndex = info.AdapterIndex;
                                    AdapterName = info.AdapterName;
                                    break;
                                }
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
            public double TimeSec;
            public string Phase;
            public int GfxClkMHz, MemClkMHz, GfxActivityPct, MemActivityPct;
            public int VoltageMv, BoardPowerW, EdgeTempC, HotspotTempC, MemTempC, FanRpm;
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

        public void Dispose()
        {
            if (_ctx != IntPtr.Zero) { try { ADL2_Main_Control_Destroy(_ctx); } catch { } _ctx = IntPtr.Zero; }
        }
    }

    // =========================================================================
    // Native DX12 Graphics (DIRECT) + Async Compute (COMPUTE) + 256MB VRAM Engine
    // =========================================================================
    internal sealed class Dx12TortureEngine : IDisposable
    {
        private static readonly Guid IID_ID3D12Device            = new Guid("189819f1-1db6-4b57-be54-1821339b85f7");
        private static readonly Guid IID_ID3D12CommandQueue      = new Guid("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        private static readonly Guid IID_ID3D12CommandAllocator  = new Guid("6102dee4-af59-4b09-b999-b44d73f09b24");
        private static readonly Guid IID_ID3D12GraphicsCmdList   = new Guid("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
        private static readonly Guid IID_ID3D12RootSignature     = new Guid("c54a6b66-72df-4ee8-8be5-a946a1429214");
        private static readonly Guid IID_ID3D12PipelineState     = new Guid("765a30f3-f624-4c6f-a828-ace948622445");
        private static readonly Guid IID_ID3D12Resource          = new Guid("696442be-a72e-4059-bc79-5b5c98040fad");
        private static readonly Guid IID_ID3D12Fence             = new Guid("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
        private static readonly Guid IID_ID3D12DescriptorHeap    = new Guid("8efb471d-616c-4f49-90f7-127bb763fa51");

        private const int D3D_FEATURE_LEVEL_12_0 = 0xc000;
        private const int D3D12_COMMAND_LIST_TYPE_DIRECT  = 0;
        private const int D3D12_COMMAND_LIST_TYPE_COMPUTE = 2;
        private const int D3D12_HEAP_TYPE_DEFAULT  = 1;
        private const int D3D12_HEAP_TYPE_READBACK = 3;
        private const int D3D12_RESOURCE_DIMENSION_BUFFER = 1;
        private const int D3D12_RESOURCE_DIMENSION_TEX2D  = 3;
        private const int D3D12_TEXTURE_LAYOUT_UNKNOWN    = 0;
        private const int D3D12_TEXTURE_LAYOUT_ROW_MAJOR  = 1;
        private const int D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET    = 0x1;
        private const int D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS = 0x4;
        private const int D3D12_RESOURCE_STATE_RENDER_TARGET    = 0x4;
        private const int D3D12_RESOURCE_STATE_UNORDERED_ACCESS = 0x8;
        private const int D3D12_RESOURCE_STATE_COPY_DEST        = 0x400;
        private const int D3D12_RESOURCE_STATE_COPY_SOURCE      = 0x800;
        private const uint DXGI_FORMAT_R8G8B8A8_UNORM = 28;
        private const int D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;

        public const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        public const int DXGI_ERROR_DEVICE_HUNG    = unchecked((int)0x887A0006);

        [DllImport("d3d12.dll")]
        private static extern int D3D12CreateDevice(IntPtr pAdapter, int MinimumFeatureLevel, ref Guid riid, out IntPtr ppDevice);
        [DllImport("d3d12.dll")]
        private static extern int D3D12SerializeRootSignature(ref D3D12_ROOT_SIGNATURE_DESC pRootSignature, uint Version, out IntPtr ppBlob, out IntPtr ppErrorBlob);
        [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
        private static extern int D3DCompile(
            byte[] pSrcData, UIntPtr SrcDataSize, string pSourceName,
            IntPtr pDefines, IntPtr pInclude, string pEntrypoint, string pTarget,
            uint Flags1, uint Flags2, out IntPtr ppCode, out IntPtr ppErrorMsgs);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateEvent(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string lpName);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential)] private struct D3D12_COMMAND_QUEUE_DESC { public int Type, Priority, Flags; public uint NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_DESCRIPTOR_HEAP_DESC { public int Type; public uint NumDescriptors; public int Flags; public uint NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_CPU_DESCRIPTOR_HANDLE { public UIntPtr ptr; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_CONSTANTS { public uint ShaderRegister, RegisterSpace, Num32BitValues; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_DESCRIPTOR { public uint ShaderRegister, RegisterSpace; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_ROOT_PARAMETER
        {
            [FieldOffset(0)]  public int ParameterType;
            [FieldOffset(8)]  public D3D12_ROOT_CONSTANTS Constants;
            [FieldOffset(8)]  public D3D12_ROOT_DESCRIPTOR Descriptor;
            [FieldOffset(24)] public int ShaderVisibility;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_ROOT_SIGNATURE_DESC { public uint NumParameters; public IntPtr pParameters; public uint NumStaticSamplers; public IntPtr pStaticSamplers; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_SHADER_BYTECODE { public IntPtr pShaderBytecode; public UIntPtr BytecodeLength; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_CACHED_PIPELINE_STATE { public IntPtr pCachedBlob; public UIntPtr CachedBlobSizeInBytes; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_COMPUTE_PIPELINE_STATE_DESC
        {
            public IntPtr pRootSignature; public D3D12_SHADER_BYTECODE CS; public uint NodeMask;
            public D3D12_CACHED_PIPELINE_STATE CachedPSO; public int Flags;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_STREAM_OUTPUT_DESC { public IntPtr pSODeclaration; public uint NumEntries; public IntPtr pBufferStrides; public uint NumStrides, RasterizedStream; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_RENDER_TARGET_BLEND_DESC
        {
            public int BlendEnable, LogicOpEnable, SrcBlend, DestBlend, BlendOp, SrcBlendAlpha, DestBlendAlpha, BlendOpAlpha, LogicOp;
            public byte RenderTargetWriteMask;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_BLEND_DESC
        {
            public int AlphaToCoverageEnable, IndependentBlendEnable;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public D3D12_RENDER_TARGET_BLEND_DESC[] RenderTarget;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_RASTERIZER_DESC
        {
            public int FillMode, CullMode, FrontCounterClockwise, DepthBias;
            public float DepthBiasClamp, SlopeScaledDepthBias;
            public int DepthClipEnable, MultisampleEnable, AntialiasedLineEnable;
            public uint ForcedSampleCount; public int ConservativeRaster;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_DEPTH_STENCILOP_DESC { public int StencilFailOp, StencilDepthFailOp, StencilPassOp, StencilFunc; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_DEPTH_STENCIL_DESC
        {
            public int DepthEnable, DepthWriteMask, DepthFunc, StencilEnable;
            public byte StencilReadMask, StencilWriteMask;
            public D3D12_DEPTH_STENCILOP_DESC FrontFace, BackFace;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_INPUT_LAYOUT_DESC { public IntPtr pInputElementDescs; public uint NumElements; }
        [StructLayout(LayoutKind.Sequential)] private struct DXGI_SAMPLE_DESC { public uint Count, Quality; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_GRAPHICS_PIPELINE_STATE_DESC
        {
            public IntPtr pRootSignature;
            public D3D12_SHADER_BYTECODE VS, PS, DS, HS, GS;
            public D3D12_STREAM_OUTPUT_DESC StreamOutput;
            public D3D12_BLEND_DESC BlendState;
            public uint SampleMask;
            public D3D12_RASTERIZER_DESC RasterizerState;
            public D3D12_DEPTH_STENCIL_DESC DepthStencilState;
            public D3D12_INPUT_LAYOUT_DESC InputLayout;
            public int IBStripCutValue, PrimitiveTopologyType;
            public uint NumRenderTargets;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] RTVFormats;
            public uint DSVFormat;
            public DXGI_SAMPLE_DESC SampleDesc;
            public uint NodeMask;
            public D3D12_CACHED_PIPELINE_STATE CachedPSO;
            public int Flags;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_HEAP_PROPERTIES { public int Type, CPUPageProperty, MemoryPoolPreference; public uint CreationNodeMask, VisibleNodeMask; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_RESOURCE_DESC
        {
            public int Dimension; public ulong Alignment, Width; public uint Height;
            public ushort DepthOrArraySize, MipLevels; public uint Format;
            public DXGI_SAMPLE_DESC SampleDesc; public int Layout, Flags;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_TRANSITION_BARRIER { public IntPtr pResource; public uint Subresource; public int StateBefore, StateAfter; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_BARRIER { public int Type, Flags; public D3D12_RESOURCE_TRANSITION_BARRIER Transition; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_VIEWPORT { public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RECT { public int left, top, right, bottom; }

        // COM delegates
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr BlobGetPtrDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate UIntPtr BlobGetSizeDel(IntPtr self);

        // ID3D12Device
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandQueueDel(IntPtr dev, ref D3D12_COMMAND_QUEUE_DESC desc, ref Guid riid, out IntPtr q);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandAllocatorDel(IntPtr dev, int type, ref Guid riid, out IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateGraphicsPsoDel(IntPtr dev, ref D3D12_GRAPHICS_PIPELINE_STATE_DESC desc, ref Guid riid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateComputePsoDel(IntPtr dev, ref D3D12_COMPUTE_PIPELINE_STATE_DESC desc, ref Guid riid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandListDel(IntPtr dev, uint nodeMask, int type, IntPtr alloc, IntPtr pso, ref Guid riid, out IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateDescHeapDel(IntPtr dev, ref D3D12_DESCRIPTOR_HEAP_DESC desc, ref Guid riid, out IntPtr heap);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRootSignatureDel(IntPtr dev, uint nodeMask, IntPtr blob, UIntPtr len, ref Guid riid, out IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CreateRtvDel(IntPtr dev, IntPtr res, IntPtr desc, D3D12_CPU_DESCRIPTOR_HANDLE dest);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommittedResourceDel(IntPtr dev, ref D3D12_HEAP_PROPERTIES hp, int heapFlags, ref D3D12_RESOURCE_DESC rd, int initState, IntPtr clearVal, ref Guid riid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFenceDel(IntPtr dev, ulong initVal, int flags, ref Guid riid, out IntPtr fence);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDeviceRemovedReasonDel(IntPtr dev);

        // ID3D12DescriptorHeap: 9 = GetCPUDescriptorHandleForHeapStart (NOTE: returns struct by hidden pointer on x64 MSVC COM!)
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetCpuHandleDel(IntPtr heap, out D3D12_CPU_DESCRIPTOR_HANDLE handle);

        // ID3D12CommandQueue
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ExecuteCommandListsDel(IntPtr q, uint num, [In] IntPtr[] lists);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueueSignalDel(IntPtr q, IntPtr fence, ulong val);

        // ID3D12CommandAllocator
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AllocResetDel(IntPtr alloc);

        // ID3D12GraphicsCommandList
        // 9:Close, 10:Reset, 12:DrawInstanced, 14:Dispatch, 17:CopyResource, 20:IASetPrimitiveTopology,
        // 21:RSSetViewports, 22:RSSetScissorRects, 25:SetPipelineState, 26:ResourceBarrier,
        // 29:SetComputeRootSignature, 30:SetGraphicsRootSignature, 35:SetComputeRoot32BitConstants,
        // 36:SetGraphicsRoot32BitConstants, 41:SetComputeRootUAV, 46:OMSetRenderTargets
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListCloseDel(IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListResetDel(IntPtr list, IntPtr alloc, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DrawInstancedDel(IntPtr list, uint vertPerInst, uint instCount, uint startVert, uint startInst);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr list, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceDel(IntPtr list, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void IASetTopologyDel(IntPtr list, int topo);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void RSSetViewportsDel(IntPtr list, uint num, [In] D3D12_VIEWPORT[] vps);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void RSSetScissorDel(IntPtr list, uint num, [In] D3D12_RECT[] rects);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetPsoDel(IntPtr list, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResourceBarrierDel(IntPtr list, uint num, ref D3D12_RESOURCE_BARRIER barrier);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootSigDel(IntPtr list, IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRoot32BitConstsDel(IntPtr list, uint idx, uint num, IntPtr srcData, uint destOff);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootUavDel(IntPtr list, uint idx, ulong gpuVa);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OMSetRtvsDel(IntPtr list, uint num, [In] D3D12_CPU_DESCRIPTOR_HANDLE[] rtvs, int singleRange, IntPtr dsv);

        // ID3D12Resource & ID3D12Fence
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ResMapDel(IntPtr res, uint sub, IntPtr readRange, out IntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResUnmapDel(IntPtr res, uint sub, IntPtr writtenRange);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetGpuVaDel(IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong FenceGetCompletedDel(IntPtr fence);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FenceSetEventDel(IntPtr fence, ulong val, IntPtr hEvent);

        // 256 MB VRAM buffer (16M float4 = 4x RDNA4's 64MB Infinity Cache -> hammers GDDR6 + IC!)
        public const int VramElements   = 16 * 1024 * 1024;
        public const int VerifyElements = 8192;
        private const uint RenderW = 2560;
        private const uint RenderH = 1440;

        private IntPtr _device;
        private IntPtr _qDirect, _allocDirect, _listDirect, _fenceDirect, _evDirect;
        private IntPtr _qAsync,  _allocAsync,  _listAsync,  _fenceAsync,  _evAsync;
        private ulong _fenceValDirect = 0, _fenceValAsync = 0;

        private IntPtr _rootSig;
        private IntPtr _rtvHeap, _rtTex;
        private D3D12_CPU_DESCRIPTOR_HANDLE _rtvHandle;
        private IntPtr _psoScalar, _psoVramThrash, _psoShockSfu, _psoHeavy, _psoVerify;
        private IntPtr _psoGfxExplosion;
        private IntPtr _bufDirect, _bufAsync, _bufVerify, _bufReadback;
        private ulong _vaDirect, _vaAsync, _vaVerify;

        private static T GetVtbl<T>(IntPtr comObj, int index) where T : class
        {
            IntPtr vtbl = Marshal.ReadIntPtr(comObj);
            IntPtr fn = Marshal.ReadIntPtr(vtbl, index * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fn, typeof(T)) as T;
        }

        private static void SafeRelease(ref IntPtr ptr)
        {
            if (ptr != IntPtr.Zero) { GetVtbl<ReleaseDel>(ptr, 2)(ptr); ptr = IntPtr.Zero; }
        }

        private static void ThrowIfFailed(int hr, string name)
        {
            if (hr < 0) throw new Exception(string.Format("{0} failed: 0x{1:X8}", name, hr));
        }

        public Dx12TortureEngine()
        {
            Guid iidDev = IID_ID3D12Device;
            ThrowIfFailed(D3D12CreateDevice(IntPtr.Zero, D3D_FEATURE_LEVEL_12_0, ref iidDev, out _device), "D3D12CreateDevice");

            CreateQueuePair(D3D12_COMMAND_LIST_TYPE_DIRECT,  out _qDirect, out _allocDirect, out _listDirect, out _fenceDirect, out _evDirect);
            CreateQueuePair(D3D12_COMMAND_LIST_TYPE_COMPUTE, out _qAsync,  out _allocAsync,  out _listAsync,  out _fenceAsync,  out _evAsync);

            // Root Signature shared by Compute & Graphics: Param 0 = 4x 32-bit constants (b0), Param 1 = Root UAV (u0)
            var rparams = new D3D12_ROOT_PARAMETER[2];
            rparams[0] = new D3D12_ROOT_PARAMETER { ParameterType = 1, Constants = new D3D12_ROOT_CONSTANTS { ShaderRegister = 0, Num32BitValues = 4 }, ShaderVisibility = 0 };
            rparams[1] = new D3D12_ROOT_PARAMETER { ParameterType = 4, Descriptor = new D3D12_ROOT_DESCRIPTOR { ShaderRegister = 0 }, ShaderVisibility = 0 };
            GCHandle hParams = GCHandle.Alloc(rparams, GCHandleType.Pinned);
            IntPtr sigBlob = IntPtr.Zero, errBlob = IntPtr.Zero;
            try
            {
                var rsDesc = new D3D12_ROOT_SIGNATURE_DESC { NumParameters = 2, pParameters = hParams.AddrOfPinnedObject() };
                int hr = D3D12SerializeRootSignature(ref rsDesc, 1, out sigBlob, out errBlob);
                if (hr < 0)
                {
                    string msg = errBlob != IntPtr.Zero ? Marshal.PtrToStringAnsi(GetVtbl<BlobGetPtrDel>(errBlob, 3)(errBlob)) : "";
                    throw new Exception("SerializeRootSignature failed: " + msg);
                }
                Guid iidRs = IID_ID3D12RootSignature;
                ThrowIfFailed(GetVtbl<CreateRootSignatureDel>(_device, 16)(_device, 0,
                    GetVtbl<BlobGetPtrDel>(sigBlob, 3)(sigBlob), GetVtbl<BlobGetSizeDel>(sigBlob, 4)(sigBlob), ref iidRs, out _rootSig), "CreateRootSignature");
            }
            finally { hParams.Free(); SafeRelease(ref sigBlob); SafeRelease(ref errBlob); }

            // Create 256MB VRAM buffers (exceeds 64MB Infinity Cache!) + Verify buffer
            _bufDirect   = CreateBuffer((ulong)VramElements * 16UL, D3D12_HEAP_TYPE_DEFAULT,  D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufAsync    = CreateBuffer((ulong)VramElements * 16UL, D3D12_HEAP_TYPE_DEFAULT,  D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufVerify   = CreateBuffer((ulong)VerifyElements * 4UL, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufReadback = CreateBuffer((ulong)VerifyElements * 4UL, D3D12_HEAP_TYPE_READBACK, 0, D3D12_RESOURCE_STATE_COPY_DEST);

            var getVa = GetVtbl<GetGpuVaDel>(_bufDirect, 11);
            _vaDirect = getVa(_bufDirect);
            _vaAsync  = getVa(_bufAsync);
            _vaVerify = getVa(_bufVerify);

            // Create Offscreen 2560x1440 Render Target + RTV Heap for DX12 Graphics Queue
            Guid iidHeap = IID_ID3D12DescriptorHeap;
            var hd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 2 /*RTV*/, NumDescriptors = 1, Flags = 0 };
            ThrowIfFailed(GetVtbl<CreateDescHeapDel>(_device, 14)(_device, ref hd, ref iidHeap, out _rtvHeap), "CreateRtvHeap");
            GetVtbl<GetCpuHandleDel>(_rtvHeap, 9)(_rtvHeap, out _rtvHandle);

            var rtHp = new D3D12_HEAP_PROPERTIES { Type = D3D12_HEAP_TYPE_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rtRd = new D3D12_RESOURCE_DESC
            {
                Dimension = D3D12_RESOURCE_DIMENSION_TEX2D, Width = RenderW, Height = RenderH,
                DepthOrArraySize = 1, MipLevels = 1, Format = DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN,
                Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET
            };
            Guid iidRes = IID_ID3D12Resource;
            ThrowIfFailed(GetVtbl<CreateCommittedResourceDel>(_device, 27)(_device, ref rtHp, 0, ref rtRd, D3D12_RESOURCE_STATE_RENDER_TARGET, IntPtr.Zero, ref iidRes, out _rtTex), "CreateRT");
            GetVtbl<CreateRtvDel>(_device, 20)(_device, _rtTex, IntPtr.Zero, _rtvHandle);

            // Compile Compute PSOs + DX12 Graphics Explosion PSO
            _psoScalar       = CreateComputePso(ShaderScalar);
            _psoVramThrash   = CreateComputePso(ShaderVramThrash);
            _psoShockSfu     = CreateComputePso(ShaderShockSfu);
            _psoHeavy        = CreateComputePso(ShaderHeavy);
            _psoVerify       = CreateComputePso(ShaderVerify);
            _psoGfxExplosion = CreateGraphicsPso(ShaderGfxExplosion);
        }

        private void CreateQueuePair(int type, out IntPtr q, out IntPtr alloc, out IntPtr list, out IntPtr fence, out IntPtr ev)
        {
            Guid iidQ = IID_ID3D12CommandQueue, iidA = IID_ID3D12CommandAllocator, iidL = IID_ID3D12GraphicsCmdList, iidF = IID_ID3D12Fence;
            var qd = new D3D12_COMMAND_QUEUE_DESC { Type = type };
            ThrowIfFailed(GetVtbl<CreateCommandQueueDel>(_device, 8)(_device, ref qd, ref iidQ, out q), "CreateCommandQueue");
            ThrowIfFailed(GetVtbl<CreateCommandAllocatorDel>(_device, 9)(_device, type, ref iidA, out alloc), "CreateCommandAllocator");
            ThrowIfFailed(GetVtbl<CreateCommandListDel>(_device, 12)(_device, 0, type, alloc, IntPtr.Zero, ref iidL, out list), "CreateCommandList");
            ThrowIfFailed(GetVtbl<ListCloseDel>(list, 9)(list), "CloseInitialList");
            ThrowIfFailed(GetVtbl<CreateFenceDel>(_device, 36)(_device, 0, 0, ref iidF, out fence), "CreateFence");
            ev = CreateEvent(IntPtr.Zero, false, false, null);
        }

        private IntPtr CreateBuffer(ulong byteSize, int heapType, int flags, int initState)
        {
            var hp = new D3D12_HEAP_PROPERTIES { Type = heapType, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC
            {
                Dimension = D3D12_RESOURCE_DIMENSION_BUFFER, Width = byteSize, Height = 1,
                DepthOrArraySize = 1, MipLevels = 1, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR, Flags = flags
            };
            Guid iid = IID_ID3D12Resource;
            IntPtr res;
            ThrowIfFailed(GetVtbl<CreateCommittedResourceDel>(_device, 27)(_device, ref hp, 0, ref rd, initState, IntPtr.Zero, ref iid, out res), "CreateBuffer");
            return res;
        }

        private IntPtr CompileBlob(string hlsl, string entry, string target)
        {
            byte[] src = Encoding.ASCII.GetBytes(hlsl);
            IntPtr code, err;
            int hr = D3DCompile(src, (UIntPtr)src.Length, "dx12torture.hlsl", IntPtr.Zero, IntPtr.Zero, entry, target, 1 << 15, 0, out code, out err);
            if (hr < 0)
            {
                string msg = err != IntPtr.Zero ? Marshal.PtrToStringAnsi(GetVtbl<BlobGetPtrDel>(err, 3)(err)) : "";
                SafeRelease(ref err);
                throw new Exception(string.Format("D3DCompile {0} failed: {1}", entry, msg));
            }
            SafeRelease(ref err);
            return code;
        }

        private IntPtr CreateComputePso(string hlsl)
        {
            IntPtr code = CompileBlob(hlsl, "CSMain", "cs_5_1");
            try
            {
                var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
                {
                    pRootSignature = _rootSig,
                    CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = GetVtbl<BlobGetPtrDel>(code, 3)(code), BytecodeLength = GetVtbl<BlobGetSizeDel>(code, 4)(code) }
                };
                Guid iid = IID_ID3D12PipelineState;
                IntPtr pso;
                ThrowIfFailed(GetVtbl<CreateComputePsoDel>(_device, 11)(_device, ref desc, ref iid, out pso), "CreateComputePSO");
                return pso;
            }
            finally { SafeRelease(ref code); }
        }

        private IntPtr CreateGraphicsPso(string hlsl)
        {
            IntPtr vs = CompileBlob(hlsl, "VSMain", "vs_5_1");
            IntPtr ps = CompileBlob(hlsl, "PSMain", "ps_5_1");
            try
            {
                var blend = new D3D12_BLEND_DESC { RenderTarget = new D3D12_RENDER_TARGET_BLEND_DESC[8] };
                blend.RenderTarget[0] = new D3D12_RENDER_TARGET_BLEND_DESC
                {
                    BlendEnable = 1, SrcBlend = 5 /*SRC_ALPHA*/, DestBlend = 2 /*ONE*/, BlendOp = 1 /*ADD*/,
                    SrcBlendAlpha = 2, DestBlendAlpha = 1, BlendOpAlpha = 1, RenderTargetWriteMask = 0xF
                };
                var rast = new D3D12_RASTERIZER_DESC { FillMode = 3 /*SOLID*/, CullMode = 1 /*NONE*/, DepthClipEnable = 1 };
                var ds = new D3D12_DEPTH_STENCIL_DESC { DepthEnable = 0, StencilEnable = 0 };
                var rtvFormats = new uint[8];
                rtvFormats[0] = DXGI_FORMAT_R8G8B8A8_UNORM;

                var desc = new D3D12_GRAPHICS_PIPELINE_STATE_DESC
                {
                    pRootSignature = _rootSig,
                    VS = new D3D12_SHADER_BYTECODE { pShaderBytecode = GetVtbl<BlobGetPtrDel>(vs, 3)(vs), BytecodeLength = GetVtbl<BlobGetSizeDel>(vs, 4)(vs) },
                    PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = GetVtbl<BlobGetPtrDel>(ps, 3)(ps), BytecodeLength = GetVtbl<BlobGetSizeDel>(ps, 4)(ps) },
                    BlendState = blend, SampleMask = 0xFFFFFFFF, RasterizerState = rast, DepthStencilState = ds,
                    PrimitiveTopologyType = 3 /*TRIANGLE*/, NumRenderTargets = 1, RTVFormats = rtvFormats,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }
                };
                Guid iid = IID_ID3D12PipelineState;
                IntPtr pso;
                ThrowIfFailed(GetVtbl<CreateGraphicsPsoDel>(_device, 10)(_device, ref desc, ref iid, out pso), "CreateGraphicsPSO");
                return pso;
            }
            finally { SafeRelease(ref vs); SafeRelease(ref ps); }
        }

        // 1) Scalar peak-boost driver (hits 3333 MHz @ 1180 mV!)
        private const string ShaderScalar = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ seed;
    float f = (float)(h & 1023u) * 0.001f + 0.5f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        h = (h * 1664525u + 1013904223u);
        f = f * 0.9993f + (float)(h & 255u) * 0.00001f;
        if ((h & 7u) == 0u) f = rsqrt(abs(f) + 0.25f);
    }
    if (id.x == 0u) buf[seed & mask] = float4(f, (float)(h & 255u), 0, 1);
}";

        // 2) 256MB VRAM + Infinity Cache Thrash (scattered 16MB-strided RW across 256MB!)
        private const string ShaderVramThrash = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = (id.x * 4099u + seed * 131071u) & mask;
    float4 acc = 0.0f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        uint next = ((idx * 1664525u + 1013904223u) ^ (i * 2654435761u)) & mask;
        float4 v = buf[next];
        acc = mad(acc, 0.999f, v + float4(0.001f, 0.002f, 0.003f, 0.004f));
        buf[idx] = acc;
        idx = next;
    }
}";

        // 3) Heavy SFU + VGPR + Divergent Branch Shock
        private const string ShaderShockSfu = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = id.x & mask;
    float4 r0 = buf[idx] + float4(0.11f, 0.22f, 0.33f, 0.44f);
    float4 r1 = float4(1.01f, 0.99f, 1.02f, 0.98f) + (float)(seed & 31u) * 0.001f;
    float4 r2 = float4(0.5f, 1.5f, 2.5f, 3.5f);
    float4 r3 = float4(0.7f, 0.3f, 0.9f, 0.1f);
    float4 r4 = r0 * r1 + r2, r5 = r2 * r3 - r0, r6 = r4 + r5, r7 = r4 - r5;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        float s, c; sincos(r0.x + (float)i * 0.13f, s, c);
        r0 = mad(r0, r1, float4(s, c, -s, -c) * 0.01f);
        r2 = rsqrt(abs(r0 * r0 + r3 * r3) + 0.001f);
        r4 = mad(r4, r2, exp2(frac(r5) * 0.5f));
        r5 = mad(r5, r6, log2(abs(r4) + 1.0f));
        if (((id.x + i) & 1u) != 0u) r6 = mad(r6, r7, r0 * 0.001f);
        else r7 = mad(r7, r6, -r2 * 0.001f);
        r3 = mad(r3, r1, (r6 - r7) * 0.0001f);
        r0 = frac(abs(r0)) + 0.1f; r4 = frac(abs(r4)) + 0.1f; r5 = frac(abs(r5)) + 0.1f;
    }
    buf[idx] = r0 + r2 + r3 + r4 + r5 + r6 + r7;
}";

        // 4) Dense FMA Heavy Power Shader
        private const string ShaderHeavy = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = id.x & mask;
    float4 a = float4(1.0001f, 0.9999f, 1.0002f, 0.9998f) + (float)(seed & 15u) * 0.0001f;
    float4 b = float4(0.9997f, 1.0003f, 0.9996f, 1.0004f);
    float4 c = float4(0.0001f, -0.0001f, 0.0002f, -0.0002f);
    float4 d = buf[idx];
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        d = mad(d, a, c); a = mad(a, b, d * 0.0001f);
        d = mad(d, b, -c); b = mad(b, a, d * 0.0001f);
        d = mad(d, a, c); d = mad(d, b, -c);
    }
    buf[idx] = d + a + b;
}";

        // 5) GPU-accumulated Deterministic Hash Verifier
        private const string ShaderVerify = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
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
    uint res = h ^ h2;
    if (mode == 0u) outBuf[id.x] = res;
    else outBuf[id.x] ^= res;
}";

        // 6) DX12 Graphics Explosion Shader (alpha-blended overlapping quads + SFU pixel math on 2560x1440 RT!)
        private const string ShaderGfxExplosion = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float phase : TEXCOORD1; };
VSOut VSMain(uint vid : SV_VertexID)
{
    uint qid = vid / 6u, cid = vid % 6u;
    uint h = qid * 1664525u + seed * 1013904223u;
    float cx = ((float)(h & 1023u) / 511.5f) - 1.0f;
    float cy = ((float)((h >> 10) & 1023u) / 511.5f) - 1.0f;
    float sz = 0.25f + ((float)((h >> 20) & 255u) / 255.0f) * 0.55f;
    float2 corner = (cid==0u) ? float2(-1,-1) : (cid==1u||cid==3u) ? float2(1,-1) : (cid==2u||cid==5u) ? float2(-1,1) : float2(1,1);
    VSOut o;
    o.pos = float4(cx + corner.x * sz, cy + corner.y * sz, 0.0f, 1.0f);
    o.uv = corner * 0.5f + 0.5f;
    o.phase = (float)((h >> 8) & 255u) * 0.0245f;
    return o;
}
float4 PSMain(VSOut i) : SV_Target
{
    float2 d = i.uv - 0.5f;
    float r = sqrt(dot(d, d) + 0.0001f);
    float acc = 0.0f;
    [loop]
    for (uint k = 0; k < iters; k++)
    {
        float s, c;
        sincos(r * 16.0f + i.phase + (float)k * 0.7f, s, c);
        acc += exp2(-r * 3.0f) * (s * s + c * 0.5f);
    }
    float a = saturate(1.0f - r * 2.0f);
    return float4(acc * 0.08f, a * 0.2f, r * 0.1f, a * 0.12f);
}";

        public enum Kernel { Scalar, VramThrash, ShockSfu, Heavy }
        private IntPtr GetPso(Kernel k) { return k == Kernel.Scalar ? _psoScalar : k == Kernel.VramThrash ? _psoVramThrash : k == Kernel.ShockSfu ? _psoShockSfu : _psoHeavy; }
        public int CheckDeviceRemoved() { return GetVtbl<GetDeviceRemovedReasonDel>(_device, 37)(_device); }

        private void RecordCompute(IntPtr list, IntPtr pso, ulong va, uint groups, uint iters, uint seed, uint mode)
        {
            GetVtbl<SetRootSigDel>(list, 29)(list, _rootSig);
            GetVtbl<SetPsoDel>(list, 25)(list, pso);
            uint[] consts = { iters, seed, (uint)(VramElements - 1), mode };
            GCHandle h = GCHandle.Alloc(consts, GCHandleType.Pinned);
            try { GetVtbl<SetRoot32BitConstsDel>(list, 35)(list, 0, 4, h.AddrOfPinnedObject(), 0); }
            finally { h.Free(); }
            GetVtbl<SetRootUavDel>(list, 41)(list, 1, va);
            GetVtbl<DispatchDel>(list, 14)(list, groups, 1, 1);
        }

        private void RecordGfxExplosion(IntPtr list, uint quads, uint psIters, uint seed)
        {
            var vp = new D3D12_VIEWPORT { Width = RenderW, Height = RenderH, MinDepth = 0, MaxDepth = 1 };
            var sc = new D3D12_RECT { right = (int)RenderW, bottom = (int)RenderH };
            GetVtbl<SetRootSigDel>(list, 30)(list, _rootSig);
            GetVtbl<SetPsoDel>(list, 25)(list, _psoGfxExplosion);
            GetVtbl<RSSetViewportsDel>(list, 21)(list, 1, new[] { vp });
            GetVtbl<RSSetScissorDel>(list, 22)(list, 1, new[] { sc });
            GetVtbl<OMSetRtvsDel>(list, 46)(list, 1, new[] { _rtvHandle }, 0, IntPtr.Zero);
            GetVtbl<IASetTopologyDel>(list, 20)(list, D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            uint[] consts = { psIters, seed, 0, 0 };
            GCHandle h = GCHandle.Alloc(consts, GCHandleType.Pinned);
            try { GetVtbl<SetRoot32BitConstsDel>(list, 36)(list, 0, 4, h.AddrOfPinnedObject(), 0); }
            finally { h.Free(); }
            GetVtbl<DrawInstancedDel>(list, 12)(list, quads * 6u, 1, 0, 0);
        }

        private int WaitFence(IntPtr q, IntPtr fence, IntPtr ev, ref ulong val)
        {
            val++;
            int hr = GetVtbl<QueueSignalDel>(q, 14)(q, fence, val);
            if (hr < 0) { int r = CheckDeviceRemoved(); return r != 0 ? r : hr; }
            if (GetVtbl<FenceGetCompletedDel>(fence, 8)(fence) < val)
            {
                GetVtbl<FenceSetEventDel>(fence, 9)(fence, val, ev);
                if (WaitForSingleObject(ev, 5000) != 0)
                {
                    int rem = CheckDeviceRemoved();
                    return rem != 0 ? rem : DXGI_ERROR_DEVICE_HUNG;
                }
            }
            return CheckDeviceRemoved();
        }

        public double RunAsyncComputeMs(Kernel k, uint groups, uint iters, uint seed, out int tdrHr)
        {
            var sw = Stopwatch.StartNew();
            GetVtbl<AllocResetDel>(_allocAsync, 8)(_allocAsync);
            GetVtbl<ListResetDel>(_listAsync, 10)(_listAsync, _allocAsync, IntPtr.Zero);
            RecordCompute(_listAsync, GetPso(k), _vaAsync, groups, iters, seed, 0);
            GetVtbl<ListCloseDel>(_listAsync, 9)(_listAsync);
            GetVtbl<ExecuteCommandListsDel>(_qAsync, 10)(_qAsync, 1, new[] { _listAsync });
            tdrHr = WaitFence(_qAsync, _fenceAsync, _evAsync, ref _fenceValAsync);
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }

        // TRUE CONCURRENT DX12 GRAPHICS (DIRECT) + ASYNC COMPUTE (COMPUTE) + 256MB VRAM THRASH!
        public double RunGfxPlusAsyncConcurrentMs(
            uint gfxQuads, uint gfxPsIters, bool directHeavyComputeToo,
            Kernel asyncKernel, uint asyncGroups, uint asyncIters,
            bool asyncVramThrashToo, uint seed, bool queueVerify, uint verifySeed, bool verifyAccum, out int tdrHr)
        {
            var sw = Stopwatch.StartNew();

            // 1) DIRECT Queue: Graphics Explosion (GE + Raster + PS + ROP) [+ optional Heavy FMA]
            GetVtbl<AllocResetDel>(_allocDirect, 8)(_allocDirect);
            GetVtbl<ListResetDel>(_listDirect, 10)(_listDirect, _allocDirect, IntPtr.Zero);
            RecordGfxExplosion(_listDirect, gfxQuads, gfxPsIters, seed);
            if (directHeavyComputeToo)
                RecordCompute(_listDirect, _psoHeavy, _vaDirect, 16384, 48, seed, 0);
            GetVtbl<ListCloseDel>(_listDirect, 9)(_listDirect);

            // 2) ASYNC COMPUTE Queue: SFU/VGPR + optional 256MB VRAM Thrash + Deterministic Hash Verify
            GetVtbl<AllocResetDel>(_allocAsync, 8)(_allocAsync);
            GetVtbl<ListResetDel>(_listAsync, 10)(_listAsync, _allocAsync, IntPtr.Zero);
            RecordCompute(_listAsync, GetPso(asyncKernel), _vaAsync, asyncGroups, asyncIters, seed + 777u, 0);
            if (asyncVramThrashToo)
                RecordCompute(_listAsync, _psoVramThrash, _vaAsync, 16384, 8, seed + 333u, 0);
            if (queueVerify)
                RecordCompute(_listAsync, _psoVerify, _vaVerify, VerifyElements / 64, 48, verifySeed, verifyAccum ? 1u : 0u);
            GetVtbl<ListCloseDel>(_listAsync, 9)(_listAsync);

            // Submit BOTH hardware queues simultaneously!
            GetVtbl<ExecuteCommandListsDel>(_qDirect, 10)(_qDirect, 1, new[] { _listDirect });
            GetVtbl<ExecuteCommandListsDel>(_qAsync,  10)(_qAsync,  1, new[] { _listAsync });

            int hr1 = WaitFence(_qDirect, _fenceDirect, _evDirect, ref _fenceValDirect);
            int hr2 = WaitFence(_qAsync,  _fenceAsync,  _evAsync,  ref _fenceValAsync);
            tdrHr = hr1 != 0 ? hr1 : hr2;
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }

        public int ReadbackVerify(List<uint> seeds, uint iters, out int tdrHr)
        {
            GetVtbl<AllocResetDel>(_allocDirect, 8)(_allocDirect);
            GetVtbl<ListResetDel>(_listDirect, 10)(_listDirect, _allocDirect, IntPtr.Zero);
            var b1 = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = _bufVerify, Subresource = 0xFFFFFFFF, StateBefore = D3D12_RESOURCE_STATE_UNORDERED_ACCESS, StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE } };
            GetVtbl<ResourceBarrierDel>(_listDirect, 26)(_listDirect, 1, ref b1);
            GetVtbl<CopyResourceDel>(_listDirect, 17)(_listDirect, _bufReadback, _bufVerify);
            var b2 = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = _bufVerify, Subresource = 0xFFFFFFFF, StateBefore = D3D12_RESOURCE_STATE_COPY_SOURCE, StateAfter = D3D12_RESOURCE_STATE_UNORDERED_ACCESS } };
            GetVtbl<ResourceBarrierDel>(_listDirect, 26)(_listDirect, 1, ref b2);
            GetVtbl<ListCloseDel>(_listDirect, 9)(_listDirect);
            GetVtbl<ExecuteCommandListsDel>(_qDirect, 10)(_qDirect, 1, new[] { _listDirect });
            tdrHr = WaitFence(_qDirect, _fenceDirect, _evDirect, ref _fenceValDirect);
            if (tdrHr != 0) return -1;

            IntPtr ptr;
            if (GetVtbl<ResMapDel>(_bufReadback, 8)(_bufReadback, 0, IntPtr.Zero, out ptr) < 0) return -1;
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
                        for (uint k = 0; k < iters; k++)
                        {
                            h = unchecked(((h >> (int)((h >> 28) + 4u)) ^ h) * 277803737u);
                            h = (h >> 22) ^ h;
                            h2 = (h2 << 13) ^ h2; h2 = (h2 >> 17) ^ h2; h2 = ((h2 << 5) ^ h2) ^ h;
                        }
                        expected ^= (h ^ h2);
                    }
                    if (gpuVal != expected) mismatches++;
                }
            }
            finally { GetVtbl<ResUnmapDel>(_bufReadback, 9)(_bufReadback, 0, IntPtr.Zero); }
            return mismatches;
        }

        public void Dispose()
        {
            if (_evDirect != IntPtr.Zero) CloseHandle(_evDirect);
            if (_evAsync  != IntPtr.Zero) CloseHandle(_evAsync);
            SafeRelease(ref _psoGfxExplosion); SafeRelease(ref _psoVerify); SafeRelease(ref _psoHeavy);
            SafeRelease(ref _psoShockSfu); SafeRelease(ref _psoVramThrash); SafeRelease(ref _psoScalar);
            SafeRelease(ref _rtTex); SafeRelease(ref _rtvHeap);
            SafeRelease(ref _bufReadback); SafeRelease(ref _bufVerify);
            SafeRelease(ref _bufAsync); SafeRelease(ref _bufDirect);
            SafeRelease(ref _rootSig);
            SafeRelease(ref _fenceAsync);  SafeRelease(ref _listAsync);  SafeRelease(ref _allocAsync);  SafeRelease(ref _qAsync);
            SafeRelease(ref _fenceDirect); SafeRelease(ref _listDirect); SafeRelease(ref _allocDirect); SafeRelease(ref _qDirect);
            SafeRelease(ref _device);
        }
    }

    // =========================================================================
    // Torture Orchestrator
    // =========================================================================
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
            int durationSec = 15;
            string csvPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if ((a == "--duration" || a == "-d") && i + 1 < args.Length) int.TryParse(args[++i], out durationSec);
                else if (a == "--quick") durationSec = 8;
                else if (a == "--soak") durationSec = 45;
                else if (a == "--csv" && i + 1 < args.Length) csvPath = args[++i];
            }

            if (string.IsNullOrEmpty(csvPath))
                csvPath = Path.Combine(Environment.CurrentDirectory,
                    string.Format("dx12_torture_log_{0:yyyyMMdd_HHmmss}.csv", DateTime.Now));

            Console.WriteLine("==============================================================================================");
            Console.WriteLine("  AMD RDNA4 Native DX12 Graphics + Async Compute + 256MB VRAM Torture Catcher");
            Console.WriteLine("  Targets: 94C Hot-Die 3333 MHz Boost -> Zero-Gap 320W+ Graphics+Async+VRAM Vdroop Shocks");
            Console.WriteLine("==============================================================================================");

            using (var adl = new AdlTelemetry())
            using (var eng = new Dx12TortureEngine())
            using (var csvWriter = new StreamWriter(csvPath, false, Encoding.UTF8))
            {
                csvWriter.WriteLine("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,MemActivityPct,VoltageMv,BoardPowerW,EdgeTempC,HotspotTempC,MemTempC,FanRpm");
                csvWriter.Flush();

                Console.WriteLine("GPU (ADL2)     : " + (adl.Available ? adl.AdapterName : "ADL2 unavailable"));
                Console.WriteLine("Phase duration : " + durationSec + "s per main phase");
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
                uint verifySeed = 0xDEADBEEFu;

                try
                {
                    // 1) Hot-Die + VRAM Pre-Heat (heats Hotspot -> ~92-95C & VRAM -> 80C+)
                    RunPhase(phaseOrder, phaseErrors, "Hot-Preheat", Math.Max(6, durationSec / 2), (ref int hr, ref uint vs, ref int errs) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 1;
                        while (sw.Elapsed.TotalSeconds < Math.Max(6, durationSec / 2) && hr == 0)
                            eng.RunGfxPlusAsyncConcurrentMs(4000, 10, true, Dx12TortureEngine.Kernel.ShockSfu, 16384, 48, true, seed++, false, 0, false, out hr);
                    }, ref tdrHr, ref verifySeed);

                    // 2) Hot-3333-Vdroop: 750ms Scalar-2g (lets PPT decay so GFXCLK climbs to 3325-3333 MHz @ 1175mV)
                    //    -> ZERO-GAP 55ms Gfx+Async+256MB-VRAM 420W+ Current Shock!
                    RunPhase(phaseOrder, phaseErrors, "Hot-3333-Vdroop", durationSec, (ref int hr, ref uint vs, ref int errs) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 1000;
                        var seeds = new List<uint>();
                        while (sw.Elapsed.TotalSeconds < durationSec && hr == 0)
                        {
                            var climb = Stopwatch.StartNew();
                            while (climb.ElapsedMilliseconds < 750 && sw.Elapsed.TotalSeconds < durationSec && hr == 0)
                                eng.RunAsyncComputeMs(Dx12TortureEngine.Kernel.Scalar, 2, 32768, seed++, out hr);
                            if (sw.Elapsed.TotalSeconds >= durationSec || hr != 0) break;

                            var shock = Stopwatch.StartNew();
                            while (shock.ElapsedMilliseconds < 55 && sw.Elapsed.TotalSeconds < durationSec && hr == 0)
                            {
                                uint s = vs++;
                                eng.RunGfxPlusAsyncConcurrentMs(4500, 12, true, Dx12TortureEngine.Kernel.ShockSfu, 16384, 48, true, seed++, true, s, seeds.Count > 0, out hr);
                                seeds.Add(s);
                            }
                        }
                        if (hr == 0 && seeds.Count > 0) { int e = eng.ReadbackVerify(seeds, 48, out hr); if (e > 0) errs += e; }
                    }, ref tdrHr, ref verifySeed);

                    // 3) OCCT-Adaptive-Ramp: scales BOTH workload density & duty across the entire 3333 -> 2900 MHz V/F curve!
                    RunPhase(phaseOrder, phaseErrors, "OCCT-Adaptive", durationSec, (ref int hr, ref uint vs, ref int errs) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 5000;
                        var seeds = new List<uint>();
                        uint[] quadsTbl  = { 150, 400, 900, 1600, 2600, 4000, 1800, 600 };
                        uint[] groupsTbl = {  16,  64, 256, 1024, 4096, 8192, 1024, 128 };
                        uint[] psTbl     = {   2,   3,   4,    6,    8,   10,    5,   3 };
                        while (sw.Elapsed.TotalSeconds < durationSec && hr == 0)
                        {
                            int step = (int)((sw.Elapsed.TotalSeconds / durationSec) * quadsTbl.Length);
                            if (step >= quadsTbl.Length) step = quadsTbl.Length - 1;
                            uint s = vs++;
                            eng.RunGfxPlusAsyncConcurrentMs(quadsTbl[step], psTbl[step], false,
                                step < 2 ? Dx12TortureEngine.Kernel.Scalar : Dx12TortureEngine.Kernel.ShockSfu,
                                groupsTbl[step], step < 2 ? 4096u : 20u, step >= 2, seed++, true, s, seeds.Count > 0, out hr);
                            seeds.Add(s);
                        }
                        if (hr == 0 && seeds.Count > 0) { int e = eng.ReadbackVerify(seeds, 48, out hr); if (e > 0) errs += e; }
                    }, ref tdrHr, ref verifySeed);
                }
                finally
                {
                    StopTelemetry = true;
                    telemetryThread.Join(1000);
                }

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

        private static void PreciseWaitMs(double ms)
        {
            if (ms >= 2.0) { Thread.Sleep((int)(ms - 1.0)); ms = 1.0; }
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalMilliseconds < ms) Thread.SpinWait(50);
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
                    if (s.GfxActivityPct >= 50 && s.VoltageMv > 0 && s.VoltageMv < st.MinVoltageUnderLoadMv) st.MinVoltageUnderLoadMv = s.VoltageMv;
                    if (s.HotspotTempC > st.PeakHotspotC) st.PeakHotspotC = s.HotspotTempC;
                    if (s.MemTempC > st.PeakMemTempC) st.PeakMemTempC = s.MemTempC;
                    st.SumGfxClk += s.GfxClkMHz; st.SumPowerW += s.BoardPowerW; st.SumGpuUtil += s.GfxActivityPct;
                    if (s.GfxClkMHz >= 3200) st.SamplesOver3200++;
                    if (s.GfxClkMHz >= 3300) st.SamplesOver3300++;
                    if (s.GfxClkMHz >= 3400) st.SamplesOver3400++;
                    if (i >= 4)
                    {
                        int avg250 = (ps[i].GfxClkMHz + ps[i - 1].GfxClkMHz + ps[i - 2].GfxClkMHz + ps[i - 3].GfxClkMHz + ps[i - 4].GfxClkMHz) / 5;
                        if (avg250 > st.Peak250msGfxClk) st.Peak250msGfxClk = avg250;
                    }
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
                    st.Name, st.PeakGfxClk, st.Peak250msGfxClk, st.SumGfxClk / st.SampleCount,
                    st.SumGpuUtil / st.SampleCount, st.SumPowerW / st.SampleCount, st.PeakPowerW,
                    vRange, temps, st.SamplesOver3200, st.SamplesOver3300, st.SamplesOver3300 * 50));
            }
            Console.WriteLine("=====================================================================================================================");
            Console.WriteLine(string.Format("Overall Instant Peak GFXCLK    : {0} MHz", globalPeak));
            Console.WriteLine(string.Format("Overall 250ms Sustained Peak   : {0} MHz", globalPeak250));
            Console.WriteLine(string.Format("Samples >= 3200 / 3300 / 3400  : {0} / {1} / {2} (50ms each)", total3200, total3300, total3400));
            Console.WriteLine(string.Format("DX12 GPU Math Integrity Errors : {0}", totalErrs));
            if (tdrHr != 0) Console.WriteLine(string.Format("RESULT: DX12 TDR / DEVICE HUNG CAUGHT! HRESULT=0x{0:X8}", tdrHr));
            else if (totalErrs > 0) Console.WriteLine("RESULT: DX12 SILENT GPU CORRUPTION CAUGHT!");
            else Console.WriteLine("RESULT: STABLE in this run (no TDR, 0 bitflips).");
        }
    }
}
