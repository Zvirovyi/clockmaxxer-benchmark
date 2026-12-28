using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuBoostSpikeBenchDx12RT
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
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AdapterName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DisplayName;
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
    // DXC SM 6.5 Compiler Wrapper (uses Steam's modern dxcompiler.dll + dxil.dll)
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

        public static byte[] CompileCs65(string hlsl)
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
            string[] argStrs = { "-T", "cs_6_5", "-E", "CSMain", "-enable-16bit-types", "-O3" };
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
                {
                    string err = blob != IntPtr.Zero ? Marshal.PtrToStringAnsi(Vtbl<GetBufPtrDel>(blob, 3)(blob)) : "Unknown DXC error";
                    throw new Exception("DXC Shader Error: " + err);
                }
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
    // Native DX12 DXR 1.1 (RayQuery BVH) + Wave32 FP16 Dual-Queue Engine
    // =========================================================================
    internal sealed class Dx12RtEngine : IDisposable
    {
        private static readonly Guid IID_ID3D12Device5          = new Guid("8b4f173b-2fea-4b80-8f58-4307191ab95d");
        private static readonly Guid IID_ID3D12CommandQueue     = new Guid("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        private static readonly Guid IID_ID3D12CommandAllocator = new Guid("6102dee4-af59-4b09-b999-b44d73f09b24");
        private static readonly Guid IID_ID3D12GraphicsCmdList4 = new Guid("8754318e-d3a9-4541-98cf-645b50dc4874");
        private static readonly Guid IID_ID3D12RootSignature    = new Guid("c54a6b66-72df-4ee8-8be5-a946a1429214");
        private static readonly Guid IID_ID3D12PipelineState    = new Guid("765a30f3-f624-4c6f-a828-ace948622445");
        private static readonly Guid IID_ID3D12Resource         = new Guid("696442be-a72e-4059-bc79-5b5c98040fad");
        private static readonly Guid IID_ID3D12Fence            = new Guid("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");

        private const int D3D_FEATURE_LEVEL_12_1 = 0xc100;
        private const int D3D12_COMMAND_LIST_TYPE_DIRECT  = 0;
        private const int D3D12_COMMAND_LIST_TYPE_COMPUTE = 2;
        private const int D3D12_HEAP_TYPE_DEFAULT  = 1;
        private const int D3D12_HEAP_TYPE_UPLOAD   = 2;
        private const int D3D12_HEAP_TYPE_READBACK = 3;
        private const int D3D12_RESOURCE_DIMENSION_BUFFER = 1;
        private const int D3D12_TEXTURE_LAYOUT_ROW_MAJOR  = 1;
        private const int D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS = 0x4;
        private const int D3D12_RESOURCE_STATE_GENERIC_READ          = 0xAC3;
        private const int D3D12_RESOURCE_STATE_UNORDERED_ACCESS      = 0x8;
        private const int D3D12_RESOURCE_STATE_COPY_DEST             = 0x400;
        private const int D3D12_RESOURCE_STATE_COPY_SOURCE           = 0x800;
        private const int D3D12_RESOURCE_STATE_RAYTRACING_AS         = 0x400000;
        private const uint DXGI_FORMAT_R32G32B32_FLOAT = 6;

        public const int DXGI_ERROR_DEVICE_HUNG = unchecked((int)0x887A0006);

        [DllImport("d3d12.dll")] private static extern int D3D12CreateDevice(IntPtr pAdapter, int minLevel, ref Guid riid, out IntPtr ppDevice);
        [DllImport("d3d12.dll")] private static extern int D3D12SerializeRootSignature(ref D3D12_ROOT_SIGNATURE_DESC desc, uint ver, out IntPtr blob, out IntPtr err);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateEvent(IntPtr attr, bool manual, bool init, string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);

        [StructLayout(LayoutKind.Sequential)] private struct D3D12_COMMAND_QUEUE_DESC { public int Type, Priority, Flags; public uint NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_CONSTANTS { public uint ShaderRegister, RegisterSpace, Num32BitValues; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_DESCRIPTOR { public uint ShaderRegister, RegisterSpace; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_ROOT_PARAMETER
        {
            [FieldOffset(0)]  public int ParameterType; // 1=32BIT_CONSTANTS, 3=SRV, 4=UAV
            [FieldOffset(8)]  public D3D12_ROOT_CONSTANTS Constants;
            [FieldOffset(8)]  public D3D12_ROOT_DESCRIPTOR Descriptor;
            [FieldOffset(24)] public int ShaderVisibility;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_SIGNATURE_DESC { public uint NumParameters; public IntPtr pParameters; public uint NumStaticSamplers; public IntPtr pStaticSamplers; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_SHADER_BYTECODE { public IntPtr pShaderBytecode; public UIntPtr BytecodeLength; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_CACHED_PIPELINE_STATE { public IntPtr pCachedBlob; public UIntPtr CachedBlobSizeInBytes; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_COMPUTE_PIPELINE_STATE_DESC { public IntPtr pRootSignature; public D3D12_SHADER_BYTECODE CS; public uint NodeMask; public D3D12_CACHED_PIPELINE_STATE CachedPSO; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_HEAP_PROPERTIES { public int Type, CPUPageProperty, MemoryPoolPreference; public uint CreationNodeMask, VisibleNodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct DXGI_SAMPLE_DESC { public uint Count, Quality; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_DESC { public int Dimension; public ulong Alignment, Width; public uint Height; public ushort DepthOrArraySize, MipLevels; public uint Format; public DXGI_SAMPLE_DESC SampleDesc; public int Layout, Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_TRANSITION_BARRIER { public IntPtr pResource; public uint Subresource; public int StateBefore, StateAfter; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_UAV_BARRIER { public IntPtr pResource; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_RESOURCE_BARRIER
        {
            [FieldOffset(0)] public int Type; // 0=TRANSITION, 2=UAV
            [FieldOffset(4)] public int Flags;
            [FieldOffset(8)] public D3D12_RESOURCE_TRANSITION_BARRIER Transition;
            [FieldOffset(8)] public D3D12_RESOURCE_UAV_BARRIER UAV;
        }

        // DXR Acceleration Structure structs
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_GPU_VIRTUAL_ADDRESS_AND_STRIDE { public ulong StartAddress, StrideInBytes; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC
        {
            public ulong Transform3x4;
            public uint IndexFormat, VertexFormat, IndexCount, VertexCount;
            public ulong IndexBuffer;
            public D3D12_GPU_VIRTUAL_ADDRESS_AND_STRIDE VertexBuffer;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_RAYTRACING_GEOMETRY_DESC
        {
            public int Type;  // 0 = TRIANGLES
            public int Flags; // 1 = OPAQUE
            public D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC Triangles;
        }
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS
        {
            [FieldOffset(0)]  public int Type;        // 0=TOP_LEVEL, 1=BOTTOM_LEVEL
            [FieldOffset(4)]  public int Flags;       // 4=PREFER_FAST_TRACE
            [FieldOffset(8)]  public uint NumDescs;
            [FieldOffset(12)] public int DescsLayout; // 0=ELEMENTS
            [FieldOffset(16)] public ulong InstanceDescs;
            [FieldOffset(16)] public IntPtr pGeometryDescs;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC
        {
            public ulong DestAccelerationStructureData;
            public D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS Inputs;
            public ulong SourceAccelerationStructureData;
            public ulong ScratchAccelerationStructureData;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO
        {
            public ulong ResultDataMaxSizeInBytes, ScratchDataSizeInBytes, UpdateScratchDataSizeInBytes;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D12_RAYTRACING_INSTANCE_DESC
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 12)] public float[] Transform;
            public uint InstanceIDAndMask;           // lower 24=ID, upper 8=Mask (0xFF)
            public uint ContributionAndFlags;        // lower 24=HitGroup, upper 8=Flags
            public ulong AccelerationStructure;
        }

        // COM delegates
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandQueueDel(IntPtr dev, ref D3D12_COMMAND_QUEUE_DESC desc, ref Guid riid, out IntPtr q);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandAllocatorDel(IntPtr dev, int type, ref Guid riid, out IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateComputePsoDel(IntPtr dev, ref D3D12_COMPUTE_PIPELINE_STATE_DESC desc, ref Guid riid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommandListDel(IntPtr dev, uint mask, int type, IntPtr alloc, IntPtr pso, ref Guid riid, out IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRootSignatureDel(IntPtr dev, uint mask, IntPtr blob, UIntPtr len, ref Guid riid, out IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommittedResourceDel(IntPtr dev, ref D3D12_HEAP_PROPERTIES hp, int hFlags, ref D3D12_RESOURCE_DESC rd, int state, IntPtr clr, ref Guid riid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFenceDel(IntPtr dev, ulong init, int flags, ref Guid riid, out IntPtr fence);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDeviceRemovedReasonDel(IntPtr dev);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetPrebuildInfoDel(IntPtr dev5, ref D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS inputs, out D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ExecuteCommandListsDel(IntPtr q, uint num, [In] IntPtr[] lists);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueueSignalDel(IntPtr q, IntPtr fence, ulong val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AllocResetDel(IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListCloseDel(IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListResetDel(IntPtr list, IntPtr alloc, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr list, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceDel(IntPtr list, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetPsoDel(IntPtr list, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResourceBarrierDel(IntPtr list, uint num, ref D3D12_RESOURCE_BARRIER barrier);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetComputeRootSigDel(IntPtr list, IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetComputeRoot32BitConstsDel(IntPtr list, uint idx, uint num, IntPtr src, uint off);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetComputeRootSrvDel(IntPtr list, uint idx, ulong gpuVa);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetComputeRootUavDel(IntPtr list, uint idx, ulong gpuVa);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void BuildAsDel(IntPtr list4, ref D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC desc, uint numPost, IntPtr postDescs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ResMapDel(IntPtr res, uint sub, IntPtr range, out IntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ResUnmapDel(IntPtr res, uint sub, IntPtr range);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetGpuVaDel(IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong FenceGetCompletedDel(IntPtr fence);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FenceSetEventDel(IntPtr fence, ulong val, IntPtr ev);

        public const int OutElements = 1024 * 1024;
        public const int VerifyElements = 8192;

        private IntPtr _device;
        private IntPtr _qDirect, _allocDirect, _listDirect, _fenceDirect, _evDirect;
        private IntPtr _qAsync,  _allocAsync,  _listAsync,  _fenceAsync,  _evAsync;
        private ulong _fvDirect = 0, _fvAsync = 0;

        private IntPtr _rootSig;
        private IntPtr _vbUpload, _instUpload, _blasBuf, _tlasBuf, _scratchBuf;
        private IntPtr _bufDirect, _bufAsync, _bufVerify, _bufReadback;
        private ulong _vaTlas, _vaDirect, _vaAsync, _vaVerify;

        private IntPtr _psoRayQuery, _psoFp16Wave32, _psoScalar, _psoVerify;

        private static T Vtbl<T>(IntPtr o, int idx) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), idx * IntPtr.Size), typeof(T)) as T; }
        private static void SafeRelease(ref IntPtr p) { if (p != IntPtr.Zero) { Vtbl<ReleaseDel>(p, 2)(p); p = IntPtr.Zero; } }
        private static void ThrowIfFailed(int hr, string name) { if (hr < 0) throw new Exception(string.Format("{0} failed: 0x{1:X8}", name, hr)); }

        public Dx12RtEngine()
        {
            Guid iidDev5 = IID_ID3D12Device5;
            ThrowIfFailed(D3D12CreateDevice(IntPtr.Zero, D3D_FEATURE_LEVEL_12_1, ref iidDev5, out _device), "D3D12CreateDevice5");

            CreateQueuePair(D3D12_COMMAND_LIST_TYPE_DIRECT,  out _qDirect, out _allocDirect, out _listDirect, out _fenceDirect, out _evDirect);
            CreateQueuePair(D3D12_COMMAND_LIST_TYPE_COMPUTE, out _qAsync,  out _allocAsync,  out _listAsync,  out _fenceAsync,  out _evAsync);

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
                IntPtr bPtr = ((BlobPtrDel)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(sigBlob), 3 * IntPtr.Size), typeof(BlobPtrDel)))(sigBlob);
                UIntPtr bLen = ((BlobSizeDel)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(sigBlob), 4 * IntPtr.Size), typeof(BlobSizeDel)))(sigBlob);
                ThrowIfFailed(Vtbl<CreateRootSignatureDel>(_device, 16)(_device, 0, bPtr, bLen, ref iidRs, out _rootSig), "CreateRS");
            }
            finally { hParams.Free(); SafeRelease(ref sigBlob); SafeRelease(ref errBlob); }

            // Buffers
            _bufDirect   = CreateBuffer((ulong)OutElements * 16UL, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufAsync    = CreateBuffer((ulong)OutElements * 16UL, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufVerify   = CreateBuffer((ulong)VerifyElements * 4UL, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            _bufReadback = CreateBuffer((ulong)VerifyElements * 4UL, D3D12_HEAP_TYPE_READBACK, 0, D3D12_RESOURCE_STATE_COPY_DEST);

            var getVa = Vtbl<GetGpuVaDel>(_bufDirect, 11);
            _vaDirect = getVa(_bufDirect); _vaAsync = getVa(_bufAsync); _vaVerify = getVa(_bufVerify);

            // Build 16,384-triangle BLAS + 64-instance TLAS (1,048,576 virtual triangles in hardware BVH!)
            BuildBvhScene();

            // Compile SM 6.5 DXIL shaders (DXR RayQuery + Wave32 FP16 VOPD + Scalar + Verify)
            _psoRayQuery   = CreatePsoCs65(ShaderRayQuery);
            _psoFp16Wave32 = CreatePsoCs65(ShaderFp16Wave32);
            _psoScalar     = CreatePsoCs65(ShaderScalar);
            _psoVerify     = CreatePsoCs65(ShaderVerify);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr BlobPtrDel(IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate UIntPtr BlobSizeDel(IntPtr b);

        private void CreateQueuePair(int type, out IntPtr q, out IntPtr alloc, out IntPtr list, out IntPtr fence, out IntPtr ev)
        {
            Guid iidQ = IID_ID3D12CommandQueue, iidA = IID_ID3D12CommandAllocator, iidL = IID_ID3D12GraphicsCmdList4, iidF = IID_ID3D12Fence;
            var qd = new D3D12_COMMAND_QUEUE_DESC { Type = type };
            ThrowIfFailed(Vtbl<CreateCommandQueueDel>(_device, 8)(_device, ref qd, ref iidQ, out q), "CreateQueue");
            ThrowIfFailed(Vtbl<CreateCommandAllocatorDel>(_device, 9)(_device, type, ref iidA, out alloc), "CreateAlloc");
            ThrowIfFailed(Vtbl<CreateCommandListDel>(_device, 12)(_device, 0, type, alloc, IntPtr.Zero, ref iidL, out list), "CreateList4");
            ThrowIfFailed(Vtbl<ListCloseDel>(list, 9)(list), "CloseList");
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
            const int numTris = 16384;
            const int numVerts = numTris * 3;
            float[] verts = new float[numVerts * 3];
            var rng = new Random(42);
            for (int t = 0; t < numTris; t++)
            {
                float cx = (float)(rng.NextDouble() * 40.0 - 20.0);
                float cy = (float)(rng.NextDouble() * 40.0 - 20.0);
                float cz = (float)(rng.NextDouble() * 40.0 - 20.0);
                for (int v = 0; v < 3; v++)
                {
                    int b = (t * 3 + v) * 3;
                    verts[b + 0] = cx + (float)(rng.NextDouble() * 2.5 - 1.25);
                    verts[b + 1] = cy + (float)(rng.NextDouble() * 2.5 - 1.25);
                    verts[b + 2] = cz + (float)(rng.NextDouble() * 2.5 - 1.25);
                }
            }
            _vbUpload = CreateBuffer((ulong)(verts.Length * 4), D3D12_HEAP_TYPE_UPLOAD, 0, D3D12_RESOURCE_STATE_GENERIC_READ);
            IntPtr pVb; ThrowIfFailed(Vtbl<ResMapDel>(_vbUpload, 8)(_vbUpload, 0, IntPtr.Zero, out pVb), "MapVB");
            Marshal.Copy(verts, 0, pVb, verts.Length);
            Vtbl<ResUnmapDel>(_vbUpload, 9)(_vbUpload, 0, IntPtr.Zero);
            ulong vbVa = Vtbl<GetGpuVaDel>(_vbUpload, 11)(_vbUpload);

            var geom = new D3D12_RAYTRACING_GEOMETRY_DESC
            {
                Type = 0, Flags = 1,
                Triangles = new D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC
                {
                    VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT, VertexCount = numVerts,
                    VertexBuffer = new D3D12_GPU_VIRTUAL_ADDRESS_AND_STRIDE { StartAddress = vbVa, StrideInBytes = 12 }
                }
            };
            GCHandle hGeom = GCHandle.Alloc(geom, GCHandleType.Pinned);
            try
            {
                var blasInputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS { Type = 1, Flags = 4, NumDescs = 1, DescsLayout = 0, pGeometryDescs = hGeom.AddrOfPinnedObject() };
                D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO blasInfo;
                Vtbl<GetPrebuildInfoDel>(_device, 63)(_device, ref blasInputs, out blasInfo);

                const int numInst = 64;
                var tlasInputs = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS { Type = 0, Flags = 4, NumDescs = numInst, DescsLayout = 0 };
                D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO tlasInfo;
                Vtbl<GetPrebuildInfoDel>(_device, 63)(_device, ref tlasInputs, out tlasInfo);

                _blasBuf    = CreateBuffer(blasInfo.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_AS);
                _tlasBuf    = CreateBuffer(tlasInfo.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_AS);
                ulong scratchSize = Math.Max(blasInfo.ScratchDataSizeInBytes, tlasInfo.ScratchDataSizeInBytes);
                _scratchBuf = CreateBuffer(scratchSize, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);

                ulong blasVa = Vtbl<GetGpuVaDel>(_blasBuf, 11)(_blasBuf);
                _vaTlas      = Vtbl<GetGpuVaDel>(_tlasBuf, 11)(_tlasBuf);
                ulong scrVa  = Vtbl<GetGpuVaDel>(_scratchBuf, 11)(_scratchBuf);

                int instSz = Marshal.SizeOf(typeof(D3D12_RAYTRACING_INSTANCE_DESC));
                _instUpload = CreateBuffer((ulong)(instSz * numInst), D3D12_HEAP_TYPE_UPLOAD, 0, D3D12_RESOURCE_STATE_GENERIC_READ);
                IntPtr pInst; ThrowIfFailed(Vtbl<ResMapDel>(_instUpload, 8)(_instUpload, 0, IntPtr.Zero, out pInst), "MapInst");
                for (int i = 0; i < numInst; i++)
                {
                    float ox = ((i % 4) - 1.5f) * 14.0f, oy = (((i / 4) % 4) - 1.5f) * 14.0f, oz = ((i / 16) - 1.5f) * 14.0f;
                    var idesc = new D3D12_RAYTRACING_INSTANCE_DESC
                    {
                        Transform = new float[] { 1,0,0,ox, 0,1,0,oy, 0,0,1,oz },
                        InstanceIDAndMask = (0xFFu << 24) | (uint)i, ContributionAndFlags = 0, AccelerationStructure = blasVa
                    };
                    Marshal.StructureToPtr(idesc, IntPtr.Add(pInst, i * instSz), false);
                }
                Vtbl<ResUnmapDel>(_instUpload, 9)(_instUpload, 0, IntPtr.Zero);
                tlasInputs.InstanceDescs = Vtbl<GetGpuVaDel>(_instUpload, 11)(_instUpload);

                // Build BLAS -> UAV barrier -> Build TLAS on DIRECT queue
                Vtbl<AllocResetDel>(_allocDirect, 8)(_allocDirect);
                Vtbl<ListResetDel>(_listDirect, 10)(_listDirect, _allocDirect, IntPtr.Zero);
                var blasBuild = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC { DestAccelerationStructureData = blasVa, Inputs = blasInputs, ScratchAccelerationStructureData = scrVa };
                Vtbl<BuildAsDel>(_listDirect, 72)(_listDirect, ref blasBuild, 0, IntPtr.Zero);
                var uavBar = new D3D12_RESOURCE_BARRIER { Type = 2, UAV = new D3D12_RESOURCE_UAV_BARRIER { pResource = _blasBuf } };
                Vtbl<ResourceBarrierDel>(_listDirect, 26)(_listDirect, 1, ref uavBar);
                var tlasBuild = new D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC { DestAccelerationStructureData = _vaTlas, Inputs = tlasInputs, ScratchAccelerationStructureData = scrVa };
                Vtbl<BuildAsDel>(_listDirect, 72)(_listDirect, ref tlasBuild, 0, IntPtr.Zero);
                var uavBar2 = new D3D12_RESOURCE_BARRIER { Type = 2, UAV = new D3D12_RESOURCE_UAV_BARRIER { pResource = _tlasBuf } };
                Vtbl<ResourceBarrierDel>(_listDirect, 26)(_listDirect, 1, ref uavBar2);
                Vtbl<ListCloseDel>(_listDirect, 9)(_listDirect);
                Vtbl<ExecuteCommandListsDel>(_qDirect, 10)(_qDirect, 1, new[] { _listDirect });
                int hr = WaitFence(_qDirect, _fenceDirect, _evDirect, ref _fvDirect);
                ThrowIfFailed(hr, "BuildBVH");
            }
            finally { hGeom.Free(); }
        }

        private IntPtr CreatePsoCs65(string hlsl)
        {
            byte[] dxil = DxcHelper.CompileCs65(hlsl);
            GCHandle h = GCHandle.Alloc(dxil, GCHandleType.Pinned);
            try
            {
                var desc = new D3D12_COMPUTE_PIPELINE_STATE_DESC { pRootSignature = _rootSig, CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = h.AddrOfPinnedObject(), BytecodeLength = (UIntPtr)dxil.Length } };
                Guid iid = IID_ID3D12PipelineState; IntPtr pso;
                ThrowIfFailed(Vtbl<CreateComputePsoDel>(_device, 11)(_device, ref desc, ref iid, out pso), "CreateComputePSO65");
                return pso;
            }
            finally { h.Free(); }
        }

        // 1) SM 6.5 Hardware Ray Tracing (RayQuery) — Multi-bounce incoherent rays across 1M-triangle BVH!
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
    float16_t4 acc = float16_t4(0, 0, 0, 0);

    [loop]
    for (uint b = 0; b < iters; b++)
    {
        RayQuery<RAY_FLAG_NONE> q;
        RayDesc ray; ray.Origin = orig; ray.Direction = dir; ray.TMin = 0.001f; ray.TMax = 150.0f;
        q.TraceRayInline(tlas, 0, 0xFF, ray);
        while (q.Proceed()) { }
        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        {
            float t = q.CommittedRayT();
            float2 bary = q.CommittedTriangleBarycentrics();
            acc += float16_t4((float16_t)bary.x, (float16_t)bary.y, (float16_t)(t * 0.01f), (float16_t)1.0h);
            orig = orig + dir * t;
            h = h * 1664525u + 1013904223u;
            dir = normalize(float3(((float)(h & 255u)/127.5f - 1.0f), ((float)((h>>8)&255u)/127.5f - 1.0f), ((float)((h>>16)&255u)/127.5f - 1.0f) + 0.01f));
        }
        else
        {
            h = h * 1664525u + 1013904223u;
            dir = normalize(-dir + float3(0.1f, ((float)(h & 255u)/255.0f)-0.5f, 0.2f));
        }
    }
    outBuf[id.x & mask] = float4((float)acc.x, (float)acc.y, (float)acc.z, (float)acc.w);
}";

        // 2) SM 6.5 Wave32 Native FP16 (float16_t4) + SFU Dual-Issue VOPD Stress
        private const string ShaderFp16Wave32 = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RaytracingAccelerationStructure tlas : register(t0);
RWStructuredBuffer<float4> outBuf : register(u0);

[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = id.x & mask;
    float16_t4 a = float16_t4(1.01h, 0.99h, 1.02h, 0.98h) + (float16_t)((seed & 15u) * 0.001f);
    float16_t4 b = float16_t4(0.98h, 1.02h, 0.99h, 1.01h);
    float16_t4 c = float16_t4(0.1h, 0.2h, 0.3h, 0.4h);
    float16_t4 d = float16_t4(0.5h, 0.6h, 0.7h, 0.8h);
    float f = (float)(id.x & 255u) * 0.01f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        c = mad(c, a, d * (float16_t)0.01h);
        d = mad(d, b, -c * (float16_t)0.01h);
        float s, cs; sincos(f + (float)i * 0.17f, s, cs);
        c = frac(abs(c)) + float16_t4((float16_t)s, (float16_t)cs, (float16_t)(-s), (float16_t)(-cs)) * (float16_t)0.1h;
        d = rsqrt(abs(d * d) + (float16_t4)0.25h);
    }
    outBuf[idx] = float4((float)c.x, (float)c.y, (float)d.z, (float)d.w);
}";

        // 3) Scalar 3333 MHz Boost Driver
        private const string ShaderScalar = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RaytracingAccelerationStructure tlas : register(t0);
RWStructuredBuffer<float4> outBuf : register(u0);
[numthreads(32, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ seed;
    float f = (float)(h & 1023u) * 0.001f + 0.5f;
    [loop]
    for (uint i = 0; i < iters; i++) { h = (h * 1664525u + 1013904223u); f = f * 0.9993f + (float)(h & 255u) * 0.00001f; if ((h & 7u) == 0u) f = rsqrt(abs(f) + 0.25f); }
    if (id.x == 0u) outBuf[seed & mask] = float4(f, (float)(h & 255u), 0, 1);
}";

        // 4) GPU-Accumulated Deterministic Hash Verifier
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

        public int CheckDeviceRemoved() { return Vtbl<GetDeviceRemovedReasonDel>(_device, 37)(_device); }

        private void Record(IntPtr list, IntPtr pso, ulong uavVa, uint groups, uint iters, uint seed, uint mode)
        {
            Vtbl<SetComputeRootSigDel>(list, 29)(list, _rootSig);
            Vtbl<SetPsoDel>(list, 25)(list, pso);
            uint[] consts = { iters, seed, (uint)(OutElements - 1), mode };
            GCHandle h = GCHandle.Alloc(consts, GCHandleType.Pinned);
            try { Vtbl<SetComputeRoot32BitConstsDel>(list, 35)(list, 0, 4, h.AddrOfPinnedObject(), 0); }
            finally { h.Free(); }
            Vtbl<SetComputeRootSrvDel>(list, 39)(list, 1, _vaTlas);
            Vtbl<SetComputeRootUavDel>(list, 41)(list, 2, uavVa);
            Vtbl<DispatchDel>(list, 14)(list, groups, 1, 1);
        }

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

        public void RunScalarBoost(uint groups, uint iters, uint seed, out int tdrHr)
        {
            Vtbl<AllocResetDel>(_allocAsync, 8)(_allocAsync);
            Vtbl<ListResetDel>(_listAsync, 10)(_listAsync, _allocAsync, IntPtr.Zero);
            Record(_listAsync, _psoScalar, _vaAsync, groups, iters, seed, 0);
            Vtbl<ListCloseDel>(_listAsync, 9)(_listAsync);
            Vtbl<ExecuteCommandListsDel>(_qAsync, 10)(_qAsync, 1, new[] { _listAsync });
            tdrHr = WaitFence(_qAsync, _fenceAsync, _evAsync, ref _fvAsync);
        }

        public void RunRayQueryOnly(uint groups, uint bounces, uint seed, out int tdrHr)
        {
            Vtbl<AllocResetDel>(_allocDirect, 8)(_allocDirect);
            Vtbl<ListResetDel>(_listDirect, 10)(_listDirect, _allocDirect, IntPtr.Zero);
            Record(_listDirect, _psoRayQuery, _vaDirect, groups, bounces, seed, 0);
            Vtbl<ListCloseDel>(_listDirect, 9)(_listDirect);
            Vtbl<ExecuteCommandListsDel>(_qDirect, 10)(_qDirect, 1, new[] { _listDirect });
            tdrHr = WaitFence(_qDirect, _fenceDirect, _evDirect, ref _fvDirect);
        }

        // CONCURRENT: DIRECT Queue runs DXR Hardware Ray Tracing (RayQuery BVH) + ASYNC Queue runs Wave32 FP16 + Verify!
        public void RunRtPlusFp16Shock(uint rtGroups, uint rtBounces, uint fp16Groups, uint fp16Iters, uint seed, bool queueVerify, uint verifySeed, bool verifyAccum, out int tdrHr)
        {
            Vtbl<AllocResetDel>(_allocDirect, 8)(_allocDirect);
            Vtbl<ListResetDel>(_listDirect, 10)(_listDirect, _allocDirect, IntPtr.Zero);
            Record(_listDirect, _psoRayQuery, _vaDirect, rtGroups, rtBounces, seed, 0);
            Vtbl<ListCloseDel>(_listDirect, 9)(_listDirect);

            Vtbl<AllocResetDel>(_allocAsync, 8)(_allocAsync);
            Vtbl<ListResetDel>(_listAsync, 10)(_listAsync, _allocAsync, IntPtr.Zero);
            Record(_listAsync, _psoFp16Wave32, _vaAsync, fp16Groups, fp16Iters, seed + 555u, 0);
            if (queueVerify) Record(_listAsync, _psoVerify, _vaVerify, VerifyElements / 64, 48, verifySeed, verifyAccum ? 1u : 0u);
            Vtbl<ListCloseDel>(_listAsync, 9)(_listAsync);

            Vtbl<ExecuteCommandListsDel>(_qDirect, 10)(_qDirect, 1, new[] { _listDirect });
            Vtbl<ExecuteCommandListsDel>(_qAsync,  10)(_qAsync,  1, new[] { _listAsync });

            int hr1 = WaitFence(_qDirect, _fenceDirect, _evDirect, ref _fvDirect);
            int hr2 = WaitFence(_qAsync,  _fenceAsync,  _evAsync,  ref _fvAsync);
            tdrHr = hr1 != 0 ? hr1 : hr2;
        }

        public int ReadbackVerify(List<uint> seeds, uint iters, out int tdrHr)
        {
            Vtbl<AllocResetDel>(_allocDirect, 8)(_allocDirect);
            Vtbl<ListResetDel>(_listDirect, 10)(_listDirect, _allocDirect, IntPtr.Zero);
            var b1 = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = _bufVerify, Subresource = 0xFFFFFFFF, StateBefore = D3D12_RESOURCE_STATE_UNORDERED_ACCESS, StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE } };
            Vtbl<ResourceBarrierDel>(_listDirect, 26)(_listDirect, 1, ref b1);
            Vtbl<CopyResourceDel>(_listDirect, 17)(_listDirect, _bufReadback, _bufVerify);
            var b2 = new D3D12_RESOURCE_BARRIER { Type = 0, Transition = new D3D12_RESOURCE_TRANSITION_BARRIER { pResource = _bufVerify, Subresource = 0xFFFFFFFF, StateBefore = D3D12_RESOURCE_STATE_COPY_SOURCE, StateAfter = D3D12_RESOURCE_STATE_UNORDERED_ACCESS } };
            Vtbl<ResourceBarrierDel>(_listDirect, 26)(_listDirect, 1, ref b2);
            Vtbl<ListCloseDel>(_listDirect, 9)(_listDirect);
            Vtbl<ExecuteCommandListsDel>(_qDirect, 10)(_qDirect, 1, new[] { _listDirect });
            tdrHr = WaitFence(_qDirect, _fenceDirect, _evDirect, ref _fvDirect);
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
            if (_evDirect != IntPtr.Zero) CloseHandle(_evDirect);
            if (_evAsync  != IntPtr.Zero) CloseHandle(_evAsync);
            SafeRelease(ref _psoVerify); SafeRelease(ref _psoScalar); SafeRelease(ref _psoFp16Wave32); SafeRelease(ref _psoRayQuery);
            SafeRelease(ref _scratchBuf); SafeRelease(ref _tlasBuf); SafeRelease(ref _blasBuf); SafeRelease(ref _instUpload); SafeRelease(ref _vbUpload);
            SafeRelease(ref _bufReadback); SafeRelease(ref _bufVerify); SafeRelease(ref _bufAsync); SafeRelease(ref _bufDirect);
            SafeRelease(ref _rootSig);
            SafeRelease(ref _fenceAsync);  SafeRelease(ref _listAsync);  SafeRelease(ref _allocAsync);  SafeRelease(ref _qAsync);
            SafeRelease(ref _fenceDirect); SafeRelease(ref _listDirect); SafeRelease(ref _allocDirect); SafeRelease(ref _qDirect);
            SafeRelease(ref _device);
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
            int durationSec = 20;
            string csvPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if ((a == "--duration" || a == "-d") && i + 1 < args.Length) int.TryParse(args[++i], out durationSec);
                else if (a == "--quick") durationSec = 10;
                else if (a == "--soak") durationSec = 60;
                else if (a == "--csv" && i + 1 < args.Length) csvPath = args[++i];
            }
            if (string.IsNullOrEmpty(csvPath))
                csvPath = Path.Combine(Environment.CurrentDirectory, string.Format("dx12_rt_log_{0:yyyyMMdd_HHmmss}.csv", DateTime.Now));

            Console.WriteLine("=================================================================================================");
            Console.WriteLine("  AMD RDNA4 DXR 1.1 HARDWARE RAY TRACING (RayQuery 1M-Tri BVH) + WAVE32 FP16 CATCHER (SM 6.5)");
            Console.WriteLine("  Stresses 3rd-Gen RT Units + BVH Cache + Wave32 FP16 VOPD at 3333 MHz Boost & Vdroop Shocks");
            Console.WriteLine("=================================================================================================");

            using (var adl = new AdlTelemetry())
            using (var rt = new Dx12RtEngine())
            using (var csvWriter = new StreamWriter(csvPath, false, Encoding.UTF8))
            {
                csvWriter.WriteLine("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,MemActivityPct,VoltageMv,BoardPowerW,EdgeTempC,HotspotTempC,MemTempC,FanRpm");
                csvWriter.Flush();

                Console.WriteLine("GPU (ADL2)     : " + (adl.Available ? adl.AdapterName : "ADL2 unavailable"));
                Console.WriteLine("BVH Scene      : 16,384-tri BLAS x 64 instances = 1,048,576 virtual triangles");
                Console.WriteLine("Phase duration : " + durationSec + "s per phase");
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
                uint verifySeed = 0x90701234u;
                var rng = new Random(9070);

                try
                {
                    // 1) DXR + Wave32 FP16 Hot Preheat (heats RT units + Hotspot -> ~90C+)
                    RunPhase(phaseOrder, phaseErrors, "DXR-HotPreheat", Math.Max(8, durationSec / 2), (ref int hr, ref uint vs, ref int errs) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 1;
                        while (sw.Elapsed.TotalSeconds < Math.Max(8, durationSec / 2) && hr == 0)
                            rt.RunRtPlusFp16Shock(16384, 6, 16384, 128, seed++, false, 0, false, out hr);
                    }, ref tdrHr, ref verifySeed);

                    // 2) DXR High-Clock Partial-Load Sweep (runs RT units right inside 3250-3330 MHz window!)
                    RunPhase(phaseOrder, phaseErrors, "DXR-BoostSweep", durationSec, (ref int hr, ref uint vs, ref int errs) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 1000;
                        uint[] gTbl = { 64, 128, 256, 512, 1024, 2048 };
                        while (sw.Elapsed.TotalSeconds < durationSec && hr == 0)
                        {
                            int step = (int)((sw.Elapsed.TotalSeconds / durationSec) * gTbl.Length);
                            if (step >= gTbl.Length) step = gTbl.Length - 1;
                            rt.RunRayQueryOnly(gTbl[step], 8, seed++, out hr);
                        }
                    }, ref tdrHr, ref verifySeed);

                    // 3) DXR 3333 MHz -> Heavy 6-Bounce BVH + Wave32 FP16 Vdroop Shock!
                    RunPhase(phaseOrder, phaseErrors, "DXR-3333-Vdroop", durationSec, (ref int hr, ref uint vs, ref int errs) =>
                    {
                        var sw = Stopwatch.StartNew(); uint seed = 5000;
                        var seeds = new List<uint>();
                        while (sw.Elapsed.TotalSeconds < durationSec && hr == 0)
                        {
                            int climbMs = rng.Next(450, 850);
                            var climb = Stopwatch.StartNew();
                            while (climb.ElapsedMilliseconds < climbMs && sw.Elapsed.TotalSeconds < durationSec && hr == 0)
                                rt.RunScalarBoost(2, 32768, seed++, out hr);
                            if (sw.Elapsed.TotalSeconds >= durationSec || hr != 0) break;

                            int shockMs = rng.Next(40, 100);
                            var shock = Stopwatch.StartNew();
                            while (shock.ElapsedMilliseconds < shockMs && sw.Elapsed.TotalSeconds < durationSec && hr == 0)
                            {
                                uint s = vs++;
                                rt.RunRtPlusFp16Shock(16384, 6, 16384, 128, seed++, true, s, seeds.Count > 0, out hr);
                                seeds.Add(s);
                            }
                        }
                        if (hr == 0 && seeds.Count > 0) { int e = rt.ReadbackVerify(seeds, 48, out hr); if (e > 0) errs += e; }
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
            Console.WriteLine(string.Format("DXR GPU Math Integrity Errors  : {0}", totalErrs));
            if (tdrHr != 0) Console.WriteLine(string.Format("RESULT: DXR TDR / DEVICE HUNG CAUGHT! HRESULT=0x{0:X8}", tdrHr));
            else if (totalErrs > 0) Console.WriteLine("RESULT: DXR SILENT GPU CORRUPTION CAUGHT!");
            else Console.WriteLine("RESULT: STABLE in this run (no TDR, 0 bitflips).");
        }
    }
}
