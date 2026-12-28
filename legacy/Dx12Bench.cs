using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuBoostSpikeBenchDx12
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
    // Native DirectX 12 Dual-Queue Engine (DIRECT + ASYNC COMPUTE)
    // =========================================================================
    internal sealed class Dx12DualQueueEngine : IDisposable
    {
        private static readonly Guid IID_ID3D12Device            = new Guid("189819f1-1db6-4b57-be54-1821339b85f7");
        private static readonly Guid IID_ID3D12CommandQueue      = new Guid("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        private static readonly Guid IID_ID3D12CommandAllocator  = new Guid("6102dee4-af59-4b09-b999-b44d73f09b24");
        private static readonly Guid IID_ID3D12GraphicsCmdList   = new Guid("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
        private static readonly Guid IID_ID3D12RootSignature     = new Guid("c54a6b66-72df-4ee8-8be5-a946a1429214");
        private static readonly Guid IID_ID3D12PipelineState     = new Guid("765a30f3-f624-4c6f-a828-ace948622445");
        private static readonly Guid IID_ID3D12Resource          = new Guid("696442be-a72e-4059-bc79-5b5c98040fad");
        private static readonly Guid IID_ID3D12Fence             = new Guid("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");

        private const int D3D_FEATURE_LEVEL_12_0 = 0xc000;
        private const int D3D12_COMMAND_LIST_TYPE_DIRECT  = 0;
        private const int D3D12_COMMAND_LIST_TYPE_COMPUTE = 2;
        private const int D3D12_HEAP_TYPE_DEFAULT  = 1;
        private const int D3D12_HEAP_TYPE_READBACK = 3;
        private const int D3D12_RESOURCE_DIMENSION_BUFFER = 1;
        private const int D3D12_TEXTURE_LAYOUT_ROW_MAJOR  = 1;
        private const int D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS = 0x4;
        private const int D3D12_RESOURCE_STATE_COMMON = 0;
        private const int D3D12_RESOURCE_STATE_UNORDERED_ACCESS = 0x8;
        private const int D3D12_RESOURCE_STATE_COPY_DEST = 0x400;
        private const int D3D12_RESOURCE_STATE_COPY_SOURCE = 0x800;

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

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_COMMAND_QUEUE_DESC { public int Type, Priority, Flags; public uint NodeMask; }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_ROOT_CONSTANTS { public uint ShaderRegister, RegisterSpace, Num32BitValues; }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_ROOT_DESCRIPTOR { public uint ShaderRegister, RegisterSpace; }

        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_ROOT_PARAMETER
        {
            [FieldOffset(0)]  public int ParameterType; // 1=32BIT_CONSTANTS, 4=UAV
            [FieldOffset(8)]  public D3D12_ROOT_CONSTANTS Constants;
            [FieldOffset(8)]  public D3D12_ROOT_DESCRIPTOR Descriptor;
            [FieldOffset(24)] public int ShaderVisibility; // 0=ALL
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_ROOT_SIGNATURE_DESC
        {
            public uint NumParameters;
            public IntPtr pParameters;
            public uint NumStaticSamplers;
            public IntPtr pStaticSamplers;
            public int Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_SHADER_BYTECODE { public IntPtr pShaderBytecode; public UIntPtr BytecodeLength; }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_CACHED_PIPELINE_STATE { public IntPtr pCachedBlob; public UIntPtr CachedBlobSizeInBytes; }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_COMPUTE_PIPELINE_STATE_DESC
        {
            public IntPtr pRootSignature;
            public D3D12_SHADER_BYTECODE CS;
            public uint NodeMask;
            public D3D12_CACHED_PIPELINE_STATE CachedPSO;
            public int Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_HEAP_PROPERTIES
        {
            public int Type, CPUPageProperty, MemoryPoolPreference;
            public uint CreationNodeMask, VisibleNodeMask;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_SAMPLE_DESC { public uint Count, Quality; }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_RESOURCE_DESC
        {
            public int Dimension;
            public ulong Alignment, Width;
            public uint Height;
            public ushort DepthOrArraySize, MipLevels;
            public uint Format;
            public DXGI_SAMPLE_DESC SampleDesc;
            public int Layout, Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_RESOURCE_TRANSITION_BARRIER
        {
            public IntPtr pResource;
            public uint Subresource;
            public int StateBefore, StateAfter;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_RESOURCE_BARRIER
        {
            public int Type, Flags;
            public D3D12_RESOURCE_TRANSITION_BARRIER Transition;
        }

        // COM delegates
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr BlobGetPtrDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate UIntPtr BlobGetSizeDel(IntPtr self);

        // ID3D12Device
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandQueueDel(IntPtr dev, ref D3D12_COMMAND_QUEUE_DESC desc, ref Guid riid, out IntPtr q);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandAllocatorDel(IntPtr dev, int type, ref Guid riid, out IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateComputePsoDel(IntPtr dev, ref D3D12_COMPUTE_PIPELINE_STATE_DESC desc, ref Guid riid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandListDel(IntPtr dev, uint nodeMask, int type, IntPtr alloc, IntPtr pso, ref Guid riid, out IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRootSignatureDel(IntPtr dev, uint nodeMask, IntPtr blob, UIntPtr len, ref Guid riid, out IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommittedResourceDel(IntPtr dev, ref D3D12_HEAP_PROPERTIES hp, int heapFlags, ref D3D12_RESOURCE_DESC rd, int initState, IntPtr clearVal, ref Guid riid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFenceDel(IntPtr dev, ulong initVal, int flags, ref Guid riid, out IntPtr fence);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDeviceRemovedReasonDel(IntPtr dev);

        // ID3D12CommandQueue
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ExecuteCommandListsDel(IntPtr q, uint num, [In] IntPtr[] lists);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueueSignalDel(IntPtr q, IntPtr fence, ulong val);

        // ID3D12CommandAllocator
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AllocResetDel(IntPtr alloc);

        // ID3D12GraphicsCommandList
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListCloseDel(IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListResetDel(IntPtr list, IntPtr alloc, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr list, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceDel(IntPtr list, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetPsoDel(IntPtr list, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResourceBarrierDel(IntPtr list, uint num, ref D3D12_RESOURCE_BARRIER barrier);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetComputeRootSigDel(IntPtr list, IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetComputeRoot32BitConstantsDel(IntPtr list, uint idx, uint num, IntPtr srcData, uint destOff);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetComputeRootUavDel(IntPtr list, uint idx, ulong gpuVa);

        // ID3D12Resource
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ResMapDel(IntPtr res, uint sub, IntPtr readRange, out IntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResUnmapDel(IntPtr res, uint sub, IntPtr writtenRange);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetGpuVaDel(IntPtr res);

        // ID3D12Fence
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong FenceGetCompletedDel(IntPtr fence);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FenceSetEventDel(IntPtr fence, ulong val, IntPtr hEvent);

        public const int BufferElements = 1024 * 1024; // 16 MB per queue
        public const int VerifyElements = 8192;        // 32 KB deterministic hash buffer

        private IntPtr _device;
        private IntPtr _qDirect, _allocDirect, _listDirect, _fenceDirect, _evDirect;
        private IntPtr _qAsync,  _allocAsync,  _listAsync,  _fenceAsync,  _evAsync;
        private ulong _fenceValDirect = 0, _fenceValAsync = 0;

        private IntPtr _rootSig;
        private IntPtr _psoScalar, _psoNarrow, _psoLight, _psoShockSfu, _psoHeavy, _psoVerify;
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

        public Dx12DualQueueEngine()
        {
            Guid iidDev = IID_ID3D12Device;
            ThrowIfFailed(D3D12CreateDevice(IntPtr.Zero, D3D_FEATURE_LEVEL_12_0, ref iidDev, out _device), "D3D12CreateDevice");

            CreateQueuePair(D3D12_COMMAND_LIST_TYPE_DIRECT,  out _qDirect, out _allocDirect, out _listDirect, out _fenceDirect, out _evDirect);
            CreateQueuePair(D3D12_COMMAND_LIST_TYPE_COMPUTE, out _qAsync,  out _allocAsync,  out _listAsync,  out _fenceAsync,  out _evAsync);

            // Root Signature: Param 0 = 4x 32-bit Root Constants (b0), Param 1 = Root UAV (u0)
            var rparams = new D3D12_ROOT_PARAMETER[2];
            rparams[0] = new D3D12_ROOT_PARAMETER { ParameterType = 1, Constants = new D3D12_ROOT_CONSTANTS { ShaderRegister = 0, RegisterSpace = 0, Num32BitValues = 4 }, ShaderVisibility = 0 };
            rparams[1] = new D3D12_ROOT_PARAMETER { ParameterType = 4, Descriptor = new D3D12_ROOT_DESCRIPTOR { ShaderRegister = 0, RegisterSpace = 0 }, ShaderVisibility = 0 };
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
                IntPtr ptr = GetVtbl<BlobGetPtrDel>(sigBlob, 3)(sigBlob);
                UIntPtr len = GetVtbl<BlobGetSizeDel>(sigBlob, 4)(sigBlob);
                ThrowIfFailed(GetVtbl<CreateRootSignatureDel>(_device, 16)(_device, 0, ptr, len, ref iidRs, out _rootSig), "CreateRootSignature");
            }
            finally
            {
                hParams.Free();
                SafeRelease(ref sigBlob);
                SafeRelease(ref errBlob);
            }

            // Create buffers (each queue gets its own 16 MB UAV buffer so they execute 100% concurrently!)
            _bufDirect   = CreateBuffer((ulong)(BufferElements * 16), D3D12_HEAP_TYPE_DEFAULT,  D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufAsync    = CreateBuffer((ulong)(BufferElements * 16), D3D12_HEAP_TYPE_DEFAULT,  D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufVerify   = CreateBuffer((ulong)(VerifyElements * 4),  D3D12_HEAP_TYPE_DEFAULT,  D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufReadback = CreateBuffer((ulong)(VerifyElements * 4),  D3D12_HEAP_TYPE_READBACK, 0, D3D12_RESOURCE_STATE_COPY_DEST);

            var getVa = GetVtbl<GetGpuVaDel>(_bufDirect, 11);
            _vaDirect = getVa(_bufDirect);
            _vaAsync  = getVa(_bufAsync);
            _vaVerify = getVa(_bufVerify);

            // Compile SM 5.1 DX12 Compute PSOs
            _psoScalar   = CreateComputePso(ShaderScalar);
            _psoNarrow   = CreateComputePso(ShaderNarrow);
            _psoLight    = CreateComputePso(ShaderLight);
            _psoShockSfu = CreateComputePso(ShaderShockSfu);
            _psoHeavy    = CreateComputePso(ShaderHeavy);
            _psoVerify   = CreateComputePso(ShaderVerify);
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
                DepthOrArraySize = 1, MipLevels = 1, Format = 0,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR, Flags = flags
            };
            Guid iid = IID_ID3D12Resource;
            IntPtr res;
            ThrowIfFailed(GetVtbl<CreateCommittedResourceDel>(_device, 27)(_device, ref hp, 0, ref rd, initState, IntPtr.Zero, ref iid, out res), "CreateCommittedResource");
            return res;
        }

        private IntPtr CreateComputePso(string hlsl)
        {
            byte[] src = Encoding.ASCII.GetBytes(hlsl);
            IntPtr code, err;
            int hr = D3DCompile(src, (UIntPtr)src.Length, "dx12bench.hlsl", IntPtr.Zero, IntPtr.Zero, "CSMain", "cs_5_1", 1 << 15, 0, out code, out err);
            if (hr < 0)
            {
                string msg = err != IntPtr.Zero ? Marshal.PtrToStringAnsi(GetVtbl<BlobGetPtrDel>(err, 3)(err)) : "";
                SafeRelease(ref err);
                throw new Exception("D3DCompile failed: " + msg);
            }
            SafeRelease(ref err);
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

        // Pure-register low-power integer/float mix (minimal VRAM traffic -> ~70-115W @ 90%+ util)
        // Designed to push SMU boost frequency to the absolute VBIOS/driver ceiling!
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

        // Shaders (Root UAVs use RWByteAddressBuffer / RWStructuredBuffer at u0, Root Constants at b0)
        private const string ShaderNarrow = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = (id.x * 131u + seed) & mask;
    float acc = 0.0f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        float4 v = buf[idx];
        acc += v.x;
        idx = ((uint)(abs(v.y) * 1048575.0f) + idx * 1664525u + 1013904223u) & mask;
    }
    buf[idx] = float4(acc * 0.001f, (float)(idx & 255u) * 0.0039f, 0.5f, 1.0f);
}";

        private const string ShaderLight = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = (id.x + seed) & mask;
    float4 v = buf[idx];
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        uint nextIdx = ((idx * 1664525u + 1013904223u) ^ (i * 2654435761u)) & mask;
        float4 n = buf[nextIdx];
        v.x = v.x * 0.9991f + n.y * 0.0009f + 0.0001f;
        v.y = v.y * 0.9987f + n.z * 0.0013f;
        if (v.x > 10.0f) v.x *= 0.1f;
        idx = nextIdx;
    }
    buf[(id.x ^ seed) & mask] = v;
}";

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
    float4 r4 = r0 * r1 + r2;
    float4 r5 = r2 * r3 - r0;
    float4 r6 = r4 + r5;
    float4 r7 = r4 - r5;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        float s, c;
        sincos(r0.x + (float)i * 0.13f, s, c);
        r0 = mad(r0, r1, float4(s, c, -s, -c) * 0.01f);
        r2 = rsqrt(abs(r0 * r0 + r3 * r3) + 0.001f);
        r4 = mad(r4, r2, exp2(frac(r5) * 0.5f));
        r5 = mad(r5, r6, log2(abs(r4) + 1.0f));
        if (((id.x + i) & 1u) != 0u) r6 = mad(r6, r7, r0 * 0.001f);
        else r7 = mad(r7, r6, -r2 * 0.001f);
        r3 = mad(r3, r1, (r6 - r7) * 0.0001f);
        r0 = frac(abs(r0)) + 0.1f;
        r4 = frac(abs(r4)) + 0.1f;
        r5 = frac(abs(r5)) + 0.1f;
    }
    buf[idx] = r0 + r2 + r3 + r4 + r5 + r6 + r7;
}";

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
        h2 = ((h2 << 13u) ^ h2);
        h2 = ((h2 >> 17u) ^ h2);
        h2 = ((h2 << 5u) ^ h2) ^ h;
    }
    uint res = h ^ h2;
    if (mode == 0u) outBuf[id.x] = res;
    else outBuf[id.x] ^= res;
}";

        public enum Kernel { Scalar, Narrow, Light, ShockSfu, Heavy }

        private IntPtr GetPso(Kernel k)
        {
            return k == Kernel.Scalar ? _psoScalar
                 : k == Kernel.Narrow ? _psoNarrow
                 : k == Kernel.Light ? _psoLight
                 : k == Kernel.ShockSfu ? _psoShockSfu : _psoHeavy;
        }

        public int CheckDeviceRemoved() { return GetVtbl<GetDeviceRemovedReasonDel>(_device, 37)(_device); }

        private void RecordDispatch(IntPtr list, IntPtr pso, ulong va, uint groups, uint iters, uint seed, uint mode)
        {
            GetVtbl<SetComputeRootSigDel>(list, 29)(list, _rootSig);
            GetVtbl<SetPsoDel>(list, 25)(list, pso);
            uint[] consts = { iters, seed, (uint)(BufferElements - 1), mode };
            GCHandle h = GCHandle.Alloc(consts, GCHandleType.Pinned);
            try { GetVtbl<SetComputeRoot32BitConstantsDel>(list, 35)(list, 0, 4, h.AddrOfPinnedObject(), 0); }
            finally { h.Free(); }
            GetVtbl<SetComputeRootUavDel>(list, 41)(list, 1, va);
            GetVtbl<DispatchDel>(list, 14)(list, groups, 1, 1);
        }

        private int WaitFence(IntPtr q, IntPtr fence, IntPtr ev, ref ulong val)
        {
            val++;
            int hr = GetVtbl<QueueSignalDel>(q, 14)(q, fence, val);
            if (hr < 0) return CheckDeviceRemoved() != 0 ? CheckDeviceRemoved() : hr;

            if (GetVtbl<FenceGetCompletedDel>(fence, 8)(fence) < val)
            {
                GetVtbl<FenceSetEventDel>(fence, 9)(fence, val, ev);
                uint w = WaitForSingleObject(ev, 5000);
                if (w != 0)
                {
                    int rem = CheckDeviceRemoved();
                    return rem != 0 ? rem : DXGI_ERROR_DEVICE_HUNG;
                }
            }
            return CheckDeviceRemoved();
        }

        // Single-queue dispatch (on either DIRECT or ASYNC COMPUTE queue)
        public double RunSingleQueueMs(bool useAsyncQueue, Kernel k, uint groups, uint iters, uint seed, out int tdrHr)
        {
            IntPtr q     = useAsyncQueue ? _qAsync     : _qDirect;
            IntPtr alloc = useAsyncQueue ? _allocAsync : _allocDirect;
            IntPtr list  = useAsyncQueue ? _listAsync  : _listDirect;
            IntPtr fence = useAsyncQueue ? _fenceAsync : _fenceDirect;
            IntPtr ev    = useAsyncQueue ? _evAsync    : _evDirect;
            ulong va     = useAsyncQueue ? _vaAsync    : _vaDirect;

            var sw = Stopwatch.StartNew();
            GetVtbl<AllocResetDel>(alloc, 8)(alloc);
            GetVtbl<ListResetDel>(list, 10)(list, alloc, IntPtr.Zero);
            RecordDispatch(list, GetPso(k), va, groups, iters, seed, 0);
            GetVtbl<ListCloseDel>(list, 9)(list);
            GetVtbl<ExecuteCommandListsDel>(q, 10)(q, 1, new[] { list });

            tdrHr = useAsyncQueue
                ? WaitFence(q, fence, ev, ref _fenceValAsync)
                : WaitFence(q, fence, ev, ref _fenceValDirect);
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }

        // TRUE CONCURRENT DUAL-QUEUE EXECUTION:
        // Submits Direct Queue AND Async Compute Queue simultaneously to hardware ACEs + Graphics Engine!
        // Optionally also queues a deterministic verification hash on the Async Compute Queue with zero CPU stall.
        public double RunDualQueueConcurrentMs(
            Kernel directKernel, uint directGroups, uint directIters,
            Kernel asyncKernel,  uint asyncGroups,  uint asyncIters,
            uint seed, bool queueVerify, uint verifySeed, bool verifyAccum, out int tdrHr)
        {
            var sw = Stopwatch.StartNew();

            // Record Direct Queue command list
            GetVtbl<AllocResetDel>(_allocDirect, 8)(_allocDirect);
            GetVtbl<ListResetDel>(_listDirect, 10)(_listDirect, _allocDirect, IntPtr.Zero);
            RecordDispatch(_listDirect, GetPso(directKernel), _vaDirect, directGroups, directIters, seed, 0);
            GetVtbl<ListCloseDel>(_listDirect, 9)(_listDirect);

            // Record Async Compute Queue command list
            GetVtbl<AllocResetDel>(_allocAsync, 8)(_allocAsync);
            GetVtbl<ListResetDel>(_listAsync, 10)(_listAsync, _allocAsync, IntPtr.Zero);
            RecordDispatch(_listAsync, GetPso(asyncKernel), _vaAsync, asyncGroups, asyncIters, seed + 777u, 0);
            if (queueVerify)
                RecordDispatch(_listAsync, _psoVerify, _vaVerify, VerifyElements / 64, 48, verifySeed, verifyAccum ? 1u : 0u);
            GetVtbl<ListCloseDel>(_listAsync, 9)(_listAsync);

            // Submit BOTH queues back-to-back so the GPU executes them CONCURRENTLY!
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
            // Transition _bufVerify UAV -> COPY_SOURCE, copy to _bufReadback, transition back COPY_SOURCE -> UAV
            GetVtbl<AllocResetDel>(_allocDirect, 8)(_allocDirect);
            GetVtbl<ListResetDel>(_listDirect, 10)(_listDirect, _allocDirect, IntPtr.Zero);

            var b1 = new D3D12_RESOURCE_BARRIER
            {
                Type = 0, Flags = 0,
                Transition = new D3D12_RESOURCE_TRANSITION_BARRIER
                {
                    pResource = _bufVerify, Subresource = 0xFFFFFFFF,
                    StateBefore = D3D12_RESOURCE_STATE_UNORDERED_ACCESS, StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE
                }
            };
            GetVtbl<ResourceBarrierDel>(_listDirect, 26)(_listDirect, 1, ref b1);
            GetVtbl<CopyResourceDel>(_listDirect, 17)(_listDirect, _bufReadback, _bufVerify);
            var b2 = new D3D12_RESOURCE_BARRIER
            {
                Type = 0, Flags = 0,
                Transition = new D3D12_RESOURCE_TRANSITION_BARRIER
                {
                    pResource = _bufVerify, Subresource = 0xFFFFFFFF,
                    StateBefore = D3D12_RESOURCE_STATE_COPY_SOURCE, StateAfter = D3D12_RESOURCE_STATE_UNORDERED_ACCESS
                }
            };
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
                            h2 = (h2 << 13) ^ h2;
                            h2 = (h2 >> 17) ^ h2;
                            h2 = ((h2 << 5) ^ h2) ^ h;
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
            SafeRelease(ref _psoVerify); SafeRelease(ref _psoHeavy); SafeRelease(ref _psoShockSfu);
            SafeRelease(ref _psoLight);  SafeRelease(ref _psoNarrow); SafeRelease(ref _psoScalar);
            SafeRelease(ref _bufReadback); SafeRelease(ref _bufVerify);
            SafeRelease(ref _bufAsync);  SafeRelease(ref _bufDirect);
            SafeRelease(ref _rootSig);
            SafeRelease(ref _fenceAsync);  SafeRelease(ref _listAsync);  SafeRelease(ref _allocAsync);  SafeRelease(ref _qAsync);
            SafeRelease(ref _fenceDirect); SafeRelease(ref _listDirect); SafeRelease(ref _allocDirect); SafeRelease(ref _qDirect);
            SafeRelease(ref _device);
        }
    }

    // =========================================================================
    // DX12 Benchmark Orchestrator
    // =========================================================================
    public static class Program
    {
        private class PhaseStats
        {
            public string Name;
            public int SampleCount, PeakGfxClk, Peak250msGfxClk, PeakPowerW, PeakVoltageMv, PeakHotspotC;
            public int MinVoltageUnderLoadMv = 9999;
            public double SumGfxClk, SumPowerW, SumGpuUtil;
            public int SamplesOver3200, SamplesOver3300, SamplesOver3400;
            public int IntegrityErrors;
        }

        private static readonly object SampleLock = new object();
        private static readonly List<AdlTelemetry.Sample> AllSamples = new List<AdlTelemetry.Sample>();
        private static volatile string CurrentPhase = "Idle";
        private static volatile bool StopTelemetry = false;
        private static volatile bool SafeStopTriggered = false;
        private static int SafeStopMHz = 0;

        public static int Run(string[] args) { return Main(args); }

        static int Main(string[] args)
        {
            int phaseDurationSec = 8;
            string csvPath = null;
            string mode = "all";

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if ((a == "--duration" || a == "-d") && i + 1 < args.Length) int.TryParse(args[++i], out phaseDurationSec);
                else if (a == "--quick") phaseDurationSec = 5;
                else if (a == "--soak") phaseDurationSec = 30;
                else if (a == "--safe-stop" && i + 1 < args.Length) int.TryParse(args[++i], out SafeStopMHz);
                else if (a == "--csv" && i + 1 < args.Length) csvPath = args[++i];
                else if (a == "--mode" && i + 1 < args.Length) mode = args[++i].ToLowerInvariant();
            }

            if (string.IsNullOrEmpty(csvPath))
                csvPath = Path.Combine(Environment.CurrentDirectory,
                    string.Format("dx12_boost_spike_log_{0:yyyyMMdd_HHmmss}.csv", DateTime.Now));

            Console.WriteLine("==========================================================================================");
            Console.WriteLine("  AMD RDNA Native DX12 Dual-Queue (Direct + Async Compute) Instability Catcher");
            Console.WriteLine("  Pre-heats die -> slams 3310+ MHz Narrow Boost into concurrent 300W+ Dual-Queue Shocks");
            Console.WriteLine("==========================================================================================");

            using (var adl = new AdlTelemetry())
            using (var dx12 = new Dx12DualQueueEngine())
            using (var csvWriter = new StreamWriter(csvPath, false, Encoding.UTF8))
            {
                csvWriter.WriteLine("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,MemActivityPct,VoltageMv,BoardPowerW,EdgeTempC,HotspotTempC,MemTempC,FanRpm");
                csvWriter.Flush();

                Console.WriteLine("GPU (ADL2)     : " + (adl.Available ? adl.AdapterName : "ADL2 unavailable"));
                Console.WriteLine("API            : Native DirectX 12 (DIRECT + ASYNC COMPUTE concurrent queues)");
                Console.WriteLine("Phase duration : " + phaseDurationSec + "s per phase (mode=" + mode + ")");
                Console.WriteLine("CSV log (live) : " + csvPath);
                Console.WriteLine();

                var globalSw = Stopwatch.StartNew();
                int flushCounter = 0;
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
                                if (++flushCounter >= 10) { csvWriter.Flush(); flushCounter = 0; }
                            }
                            if (SafeStopMHz > 0 && s.GfxClkMHz >= SafeStopMHz) SafeStopTriggered = true;
                        }
                        Thread.Sleep(50);
                    }
                    lock (SampleLock) { csvWriter.Flush(); }
                }) { IsBackground = true };
                telemetryThread.Start();

                var phaseOrder = new List<string>();
                var phaseErrors = new Dictionary<string, int>();
                int tdrHr = 0;
                uint verifySeed = 0xCAFEBABEu;

                try
                {
                    // 0) Ceiling Sweep: test ultra-low-power Scalar kernel across workgroup widths (1..16)
                    if (mode == "all" || mode == "ceiling")
                    {
                        RunPhase(phaseOrder, phaseErrors, "DX12-Scalar-1g", phaseDurationSec, (ref int hr, ref uint vs, ref int errs) =>
                        {
                            var sw = Stopwatch.StartNew(); uint seed = 1;
                            while (sw.Elapsed.TotalSeconds < phaseDurationSec && hr == 0 && !SafeStopTriggered)
                                dx12.RunSingleQueueMs(true, Dx12DualQueueEngine.Kernel.Scalar, 1, 32768, seed++, out hr);
                        }, ref tdrHr, ref verifySeed);

                        RunPhase(phaseOrder, phaseErrors, "DX12-Scalar-2g", phaseDurationSec, (ref int hr, ref uint vs, ref int errs) =>
                        {
                            var sw = Stopwatch.StartNew(); uint seed = 5;
                            while (sw.Elapsed.TotalSeconds < phaseDurationSec && hr == 0 && !SafeStopTriggered)
                                dx12.RunSingleQueueMs(true, Dx12DualQueueEngine.Kernel.Scalar, 2, 32768, seed++, out hr);
                        }, ref tdrHr, ref verifySeed);

                        RunPhase(phaseOrder, phaseErrors, "DX12-Scalar-4g", phaseDurationSec, (ref int hr, ref uint vs, ref int errs) =>
                        {
                            var sw = Stopwatch.StartNew(); uint seed = 10;
                            while (sw.Elapsed.TotalSeconds < phaseDurationSec && hr == 0 && !SafeStopTriggered)
                                dx12.RunSingleQueueMs(true, Dx12DualQueueEngine.Kernel.Scalar, 4, 16384, seed++, out hr);
                        }, ref tdrHr, ref verifySeed);
                    }

                    // 1) Hot-Die Pre-Heat (Dual-Queue Heavy FMA + SFU -> heats Hotspot to ~90-95C!)
                    if (mode == "all" || mode == "preheat" || mode == "shock")
                    {
                        RunPhase(phaseOrder, phaseErrors, "DX12-HotPreheat", phaseDurationSec, (ref int hr, ref uint vs, ref int errs) =>
                        {
                            var sw = Stopwatch.StartNew(); uint seed = 1;
                            while (sw.Elapsed.TotalSeconds < phaseDurationSec && hr == 0 && !SafeStopTriggered)
                                dx12.RunDualQueueConcurrentMs(Dx12DualQueueEngine.Kernel.Heavy, 16384, 64,
                                                              Dx12DualQueueEngine.Kernel.ShockSfu, 8192, 48,
                                                              seed++, false, 0, false, out hr);
                        }, ref tdrHr, ref verifySeed);
                    }

                    // 2) IMMEDIATELY AFTER PREHEAT (~94C Hotspot!):
                    //    DX12-HotVdroop: 220ms Peak-Boost (Scalar/Narrow -> 3314+ MHz @ ~110-140W)
                    //    -> ZERO-GAP 90ms Dual-Queue 305W+ Shock (Direct Heavy FMA + Async SFU+Verify)!
                    if (mode == "all" || mode == "shock")
                    {
                        RunPhase(phaseOrder, phaseErrors, "DX12-HotVdroop", phaseDurationSec * 2, (ref int hr, ref uint vs, ref int errs) =>
                        {
                            var sw = Stopwatch.StartNew();
                            uint seed = 5000;
                            var seeds = new List<uint>();
                            int cycle = 0;

                            while (sw.Elapsed.TotalSeconds < phaseDurationSec * 2 && hr == 0 && !SafeStopTriggered)
                            {
                                // Climb to absolute max boost (~240ms @ ~110-140W while die is HOT!)
                                var climb = Stopwatch.StartNew();
                                bool useScalar = (cycle & 1) == 0;
                                while (climb.ElapsedMilliseconds < 240 && sw.Elapsed.TotalSeconds < phaseDurationSec * 2 && hr == 0 && !SafeStopTriggered)
                                {
                                    if (useScalar)
                                        dx12.RunSingleQueueMs(true, Dx12DualQueueEngine.Kernel.Scalar, 64, 2048, seed++, out hr);
                                    else
                                        dx12.RunSingleQueueMs(true, Dx12DualQueueEngine.Kernel.Narrow, 256, 64, seed++, out hr);
                                }
                                if (sw.Elapsed.TotalSeconds >= phaseDurationSec * 2 || hr != 0 || SafeStopTriggered) break;

                                // ZERO-GAP 90ms Dual-Queue 305W+ Current Shock!
                                var shock = Stopwatch.StartNew();
                                while (shock.ElapsedMilliseconds < 90 && sw.Elapsed.TotalSeconds < phaseDurationSec * 2 && hr == 0 && !SafeStopTriggered)
                                {
                                    uint s = vs++;
                                    dx12.RunDualQueueConcurrentMs(
                                        Dx12DualQueueEngine.Kernel.Heavy, 16384, 64,
                                        Dx12DualQueueEngine.Kernel.ShockSfu, 16384, 48,
                                        seed++, true, s, seeds.Count > 0, out hr);
                                    seeds.Add(s);
                                }
                                cycle++;
                            }
                            if (hr == 0 && seeds.Count > 0)
                            {
                                int e = dx12.ReadbackVerify(seeds, 48, out hr);
                                if (e > 0) errs += e;
                            }
                        }, ref tdrHr, ref verifySeed);
                    }
                }
                finally
                {
                    StopTelemetry = true;
                    telemetryThread.Join(1000);
                }

                PrintSummary(phaseOrder, phaseErrors, tdrHr);
                int totalErr = 0;
                foreach (var kv in phaseErrors) totalErr += kv.Value;
                return tdrHr != 0 ? 2 : (totalErr > 0 ? 3 : 0);
            }
        }

        private delegate void PhaseBody(ref int hr, ref uint verifySeed, ref int errs);

        private static void RunPhase(
            List<string> order, Dictionary<string, int> phaseErrors, string name, int sec,
            PhaseBody body, ref int tdrHr, ref uint verifySeed)
        {
            if (tdrHr != 0 || SafeStopTriggered) return;
            order.Add(name);
            CurrentPhase = name;
            Console.Write(string.Format("Running {0,-19} ({1}s)... ", name, sec));
            int errs = 0;
            body(ref tdrHr, ref verifySeed, ref errs);
            phaseErrors[name] = errs;
            Console.WriteLine(tdrHr != 0 ? string.Format("TDR! 0x{0:X8}", tdrHr)
                            : (errs > 0 ? string.Format("CORRUPTION! ({0} errs)", errs)
                            : (SafeStopTriggered ? "SAFE-STOP" : "OK")));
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
            Console.WriteLine("=================================================================================================================");
            Console.WriteLine(string.Format("{0,-18} | {1,6} | {2,7} | {3,6} | {4,5} | {5,6} | {6,6} | {7,9} | {8,5} | {9,13}",
                "Phase", "Peak", "250msPk", "AvgClk", "Util%", "AvgPwr", "PkPwr", "Min-Pk mV", "HotC", ">=3200/3300"));
            Console.WriteLine("-----------------------------------------------------------------------------------------------------------------");

            int globalPeak = 0, globalPeak250 = 0;
            int totalOver3200 = 0, totalOver3300 = 0, totalOver3400 = 0, totalErrs = 0;

            foreach (string p in phaseOrder)
            {
                var ps = snap.FindAll(x => x.Phase == p);
                if (ps.Count == 0) continue;

                var st = new PhaseStats { Name = p, SampleCount = ps.Count };
                phaseErrors.TryGetValue(p, out st.IntegrityErrors);
                totalErrs += st.IntegrityErrors;

                for (int i = 0; i < ps.Count; i++)
                {
                    var s = ps[i];
                    if (s.GfxClkMHz > st.PeakGfxClk) st.PeakGfxClk = s.GfxClkMHz;
                    if (s.BoardPowerW > st.PeakPowerW) st.PeakPowerW = s.BoardPowerW;
                    if (s.VoltageMv > st.PeakVoltageMv) st.PeakVoltageMv = s.VoltageMv;
                    if (s.GfxActivityPct >= 50 && s.VoltageMv > 0 && s.VoltageMv < st.MinVoltageUnderLoadMv)
                        st.MinVoltageUnderLoadMv = s.VoltageMv;
                    if (s.HotspotTempC > st.PeakHotspotC) st.PeakHotspotC = s.HotspotTempC;
                    st.SumGfxClk += s.GfxClkMHz;
                    st.SumPowerW += s.BoardPowerW;
                    st.SumGpuUtil += s.GfxActivityPct;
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
                totalOver3200 += st.SamplesOver3200;
                totalOver3300 += st.SamplesOver3300;
                totalOver3400 += st.SamplesOver3400;

                string vRange = string.Format("{0,4}-{1,-4}", st.MinVoltageUnderLoadMv, st.PeakVoltageMv);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-18} | {1,6} | {2,7} | {3,6:F0} | {4,4:F0}% | {5,5:F0}W | {6,5}W | {7,9} | {8,4}C | {9,3}/{10,-3} ({11}ms)",
                    st.Name, st.PeakGfxClk, st.Peak250msGfxClk, st.SumGfxClk / st.SampleCount,
                    st.SumGpuUtil / st.SampleCount, st.SumPowerW / st.SampleCount, st.PeakPowerW,
                    vRange, st.PeakHotspotC, st.SamplesOver3200, st.SamplesOver3300, st.SamplesOver3300 * 50));
            }

            Console.WriteLine("=================================================================================================================");
            Console.WriteLine(string.Format("Overall Instant Peak GFXCLK    : {0} MHz", globalPeak));
            Console.WriteLine(string.Format("Overall 250ms Sustained Peak   : {0} MHz", globalPeak250));
            Console.WriteLine(string.Format("Samples >= 3200 / 3300 / 3400  : {0} / {1} / {2} (50ms each)", totalOver3200, totalOver3300, totalOver3400));
            Console.WriteLine(string.Format("DX12 GPU Math Integrity Errors : {0}", totalErrs));

            if (tdrHr != 0)
                Console.WriteLine(string.Format("RESULT: DX12 DRIVER TIMEOUT / DEVICE REMOVED CAUGHT! HRESULT=0x{0:X8}", tdrHr));
            else if (totalErrs > 0)
                Console.WriteLine("RESULT: DX12 SILENT GPU CORRUPTION CAUGHT! (Bitflip under DX12 boost/Vdroop)");
            else if (globalPeak >= 3300)
                Console.WriteLine("RESULT: DX12 STABLE in this run (no TDR, 0 bitflips), peak boost reached >= 3300 MHz.");
            else
                Console.WriteLine("RESULT: DX12 STABLE in this run (no TDR, 0 bitflips).");
        }
    }
}
