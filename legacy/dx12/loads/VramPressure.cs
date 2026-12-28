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
    internal static class VramDxc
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

        public static byte[] CompileCs(string hlsl)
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
            string[] argStrs = { "-T", "cs_6_5", "-E", "CSMain", "-O3" };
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
                    throw new Exception("DXC Error: " + (blob != IntPtr.Zero ? Marshal.PtrToStringAnsi(V<GetBufPtrDel>(blob, 3)(blob)) : "unknown"));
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
    // Task 5 Side-Load: VRAM Residency & Placed-Resource Streaming Pressure
    //   - Queries local & non-local budgets via IDXGIAdapter3::QueryVideoMemoryInfo
    //   - Queries physical RAM via GlobalMemoryStatusEx (never exceeds system RAM limits)
    //   - Always leaves >= 1 GB of local VRAM budget free (dynamically evicts if tight)
    //   - Allocates 256 MB D3D12 heaps + 64 MB placed resources (CreateHeap/CreatePlacedResource)
    //   - Rotates Evict / MakeResident across heaps, recreates aliased placed resources,
    //     streams 64 MB chunks on COPY queue, and verifies page contents on COMPUTE queue.
    // Exit codes: 0 ok, 1 error/debug-layer, 2 device removed, 3 corruption, 4 fence timeout.
    // =========================================================================
    public static class VramPressure
    {
        private static readonly Guid IID_IDXGIFactory4          = new Guid("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
        private static readonly Guid IID_IDXGIAdapter3          = new Guid("645967a4-1392-4310-a798-8053ce3e93fd");
        private static readonly Guid IID_ID3D12Device           = new Guid("189819f1-1db6-4b57-be54-1821339b85f7");
        private static readonly Guid IID_ID3D12CommandQueue     = new Guid("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        private static readonly Guid IID_ID3D12CommandAllocator = new Guid("6102dee4-af59-4b09-b999-b44d73f09b24");
        private static readonly Guid IID_ID3D12GraphicsCmdList  = new Guid("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
        private static readonly Guid IID_ID3D12RootSignature    = new Guid("c54a6b66-72df-4ee8-8be5-a946a1429214");
        private static readonly Guid IID_ID3D12PipelineState    = new Guid("765a30f3-f624-4c6f-a828-ace948622445");
        private static readonly Guid IID_ID3D12Heap             = new Guid("6b3b2502-6e51-45b3-90ee-9884265e8df3");
        private static readonly Guid IID_ID3D12Resource         = new Guid("696442be-a72e-4059-bc79-5b5c98040fad");
        private static readonly Guid IID_ID3D12Fence            = new Guid("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");

        private const int D3D_FEATURE_LEVEL_12_1 = 0xc100;
        private const int QUEUE_COMPUTE = 2;
        private const int QUEUE_COPY    = 3;
        private const int HEAP_DEFAULT  = 1;
        private const int HEAP_UPLOAD   = 2;
        private const int HEAP_READBACK = 3;
        private const int HEAP_FLAG_ALLOW_ONLY_BUFFERS = 0xC0;
        private const int RES_DIM_BUFFER = 1;
        private const int LAYOUT_ROW_MAJOR = 1;
        private const int FLAG_UAV = 0x4;
        private const int STATE_COMMON = 0;
        private const int STATE_COPY_DEST = 0x400;
        private const int STATE_GENERIC_READ = 0xAC3;

        private const ulong OneMB = 1024UL * 1024UL;
        private const ulong OneGB = 1024UL * OneMB;
        private const ulong HeapSizeBytes  = 256UL * OneMB;
        private const ulong ChunkSizeBytes = 64UL * OneMB;
        private const int ChunksPerHeap = 4;
        private const uint FenceTimeoutMs = 10000;
        private const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);

        [DllImport("dxgi.dll")]  private static extern int CreateDXGIFactory2(uint flags, ref Guid riid, out IntPtr ppFactory);
        [DllImport("d3d12.dll")] private static extern int D3D12CreateDevice(IntPtr pAdapter, int minLevel, ref Guid riid, out IntPtr ppDevice);
        [DllImport("d3d12.dll")] private static extern int D3D12SerializeRootSignature(ref D3D12_ROOT_SIGNATURE_DESC desc, uint ver, out IntPtr blob, out IntPtr err);
        [DllImport("d3d12.dll")] private static extern int D3D12GetDebugInterface(ref Guid riid, out IntPtr ppv);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateEvent(IntPtr attr, bool manual, bool init, string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow; public int LuidHigh; public uint Flags;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_QUERY_VIDEO_MEMORY_INFO
        {
            public ulong Budget, CurrentUsage, AvailableForReservation, CurrentReservation;
        }
        [StructLayout(LayoutKind.Sequential)] private struct DXGI_SAMPLE_DESC { public uint Count, Quality; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_COMMAND_QUEUE_DESC { public int Type, Priority, Flags; public uint NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_CONSTANTS { public uint ShaderRegister, RegisterSpace, Num32BitValues; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_DESCRIPTOR { public uint ShaderRegister, RegisterSpace; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_ROOT_PARAMETER { [FieldOffset(0)] public int ParameterType; [FieldOffset(8)] public D3D12_ROOT_CONSTANTS Constants; [FieldOffset(8)] public D3D12_ROOT_DESCRIPTOR Descriptor; [FieldOffset(24)] public int ShaderVisibility; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_SIGNATURE_DESC { public uint NumParameters; public IntPtr pParameters; public uint NumStaticSamplers; public IntPtr pStaticSamplers; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_SHADER_BYTECODE { public IntPtr pShaderBytecode; public UIntPtr BytecodeLength; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_CACHED_PIPELINE_STATE { public IntPtr pCachedBlob; public UIntPtr CachedBlobSizeInBytes; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_COMPUTE_PIPELINE_STATE_DESC { public IntPtr pRootSignature; public D3D12_SHADER_BYTECODE CS; public uint NodeMask; public D3D12_CACHED_PIPELINE_STATE CachedPSO; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_HEAP_PROPERTIES { public int Type, CPUPageProperty, MemoryPoolPreference; public uint CreationNodeMask, VisibleNodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_HEAP_DESC { public ulong SizeInBytes; public D3D12_HEAP_PROPERTIES Properties; public ulong Alignment; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_DESC { public int Dimension; public ulong Alignment, Width; public uint Height; public ushort DepthOrArraySize, MipLevels; public uint Format; public DXGI_SAMPLE_DESC SampleDesc; public int Layout, Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_ALIASING_BARRIER { public IntPtr pResourceBefore, pResourceAfter; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_RESOURCE_BARRIER { [FieldOffset(0)] public int Type; [FieldOffset(4)] public int Flags; [FieldOffset(8)] public D3D12_RESOURCE_ALIASING_BARRIER Aliasing; }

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
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryVmemDel(IntPtr a3, uint node, int segGroup, out DXGI_QUERY_VIDEO_MEMORY_INFO info);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateQueueDel(IntPtr d, ref D3D12_COMMAND_QUEUE_DESC desc, ref Guid iid, out IntPtr q);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateAllocDel(IntPtr d, int type, ref Guid iid, out IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCsPsoDel(IntPtr d, ref D3D12_COMPUTE_PIPELINE_STATE_DESC desc, ref Guid iid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateListDel(IntPtr d, uint mask, int type, IntPtr alloc, IntPtr pso, ref Guid iid, out IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRootSigDel(IntPtr d, uint mask, IntPtr blob, UIntPtr len, ref Guid iid, out IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCommittedDel(IntPtr d, ref D3D12_HEAP_PROPERTIES hp, int hf, ref D3D12_RESOURCE_DESC rd, int st, IntPtr clr, ref Guid iid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateHeapDel(IntPtr d, ref D3D12_HEAP_DESC hd, ref Guid iid, out IntPtr heap);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreatePlacedDel(IntPtr d, IntPtr heap, ulong off, ref D3D12_RESOURCE_DESC rd, int st, IntPtr clr, ref Guid iid, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ResidencyDel(IntPtr d, uint numObjs, [In] IntPtr[] objs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFenceDel(IntPtr d, ulong init, int fl, ref Guid iid, out IntPtr f);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetRemovedDel(IntPtr d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ExecDel(IntPtr q, uint n, [In] IntPtr[] lists);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SignalDel(IntPtr q, IntPtr f, ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueueWaitDel(IntPtr q, IntPtr f, ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Hr0Del(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ListResetDel(IntPtr l, IntPtr a, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr l, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyBufRegDel(IntPtr l, IntPtr dst, ulong dOff, IntPtr src, ulong sOff, ulong bytes);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void BarrierDel(IntPtr l, uint n, ref D3D12_RESOURCE_BARRIER b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetPsoDel(IntPtr l, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootSigDel(IntPtr l, IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetConstsDel(IntPtr l, uint idx, uint num, IntPtr data, uint off);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootUavDel(IntPtr l, uint idx, ulong va);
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

        private sealed class HeapSlot
        {
            public IntPtr Heap;
            public IntPtr[] Placed = new IntPtr[ChunksPerHeap];
            public ulong[] Va = new ulong[ChunksPerHeap];
            public bool Resident;
        }

        // Touches every 64 KB page of a 64 MB placed buffer (16M uints) and verifies deterministic copy pattern.
        // Reports any mismatch to counters[0] via atomic add, and writes back XOR-transformed values to dirty pages.
        private const string VerifyAndTouchHlsl = @"
cbuffer C : register(b0) { uint seed; uint uintCount; uint pad0; uint pad1; };
RWStructuredBuffer<uint> dataBuf : register(u0);
RWStructuredBuffer<uint> counters : register(u1);

uint Pattern(uint idx, uint s)
{
    uint h = (idx * 747796405u + 2891336453u) ^ s;
    h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
    return (h >> 22u) ^ h;
}

[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    // 65536 threads = 4096 blocks (16 KB stride across full 64 MB) * 16 lanes * 16 words = 1M words across all 1024 64-KB pages.
    uint block = id.x >> 4u;
    uint lane  = id.x & 15u;
    uint baseIdx = block * 4096u + lane * 16u;
    uint bad = 0u;
    [loop]
    for (uint k = 0u; k < 16u; k++)
    {
        uint idx = baseIdx + k;
        if (idx >= uintCount) break;
        uint got = dataBuf[idx];
        uint expv = Pattern(idx, seed);
        if (got != expv) bad++;
        dataBuf[idx] = got ^ 0x5A5A5A5Au;
    }
    if (bad != 0u) InterlockedAdd(counters[0], bad);
}";

        public static int Run(double seconds, int parentPid, string dir, int targetPct, bool debugLayer)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            targetPct = Math.Max(10, Math.Min(92, targetPct));

            IntPtr fac = IntPtr.Zero, adapter1 = IntPtr.Zero, adapter3 = IntPtr.Zero, dev = IntPtr.Zero;
            IntPtr qCopy = IntPtr.Zero, qComp = IntPtr.Zero, fCopy = IntPtr.Zero, fComp = IntPtr.Zero, evCopy = IntPtr.Zero, evComp = IntPtr.Zero;
            IntPtr aCopy = IntPtr.Zero, lCopy = IntPtr.Zero, aComp = IntPtr.Zero, lComp = IntPtr.Zero, aAlias = IntPtr.Zero, lAlias = IntPtr.Zero;
            IntPtr rootSig = IntPtr.Zero, psoVerify = IntPtr.Zero;
            IntPtr uploadBuf = IntPtr.Zero, counterBuf = IntPtr.Zero, readbackBuf = IntPtr.Zero;
            IntPtr uploadPtr = IntPtr.Zero;
            var heaps = new List<HeapSlot>();
            ulong fvCopy = 0, fvComp = 0;
            string adapterDesc = "";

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

                Guid iidFac = IID_IDXGIFactory4, iidA3 = IID_IDXGIAdapter3, iidDev = IID_ID3D12Device;
                Ck(CreateDXGIFactory2(0, ref iidFac, out fac), "CreateDXGIFactory2");
                ulong bestMem = 0;
                for (uint i = 0; ; i++)
                {
                    IntPtr a; if (V<EnumAdapters1Del>(fac, 12)(fac, i, out a) < 0) break;
                    DXGI_ADAPTER_DESC1 ad;
                    if (V<GetAdapterDesc1Del>(a, 10)(a, out ad) >= 0 && (ad.Flags & 2) == 0 && ad.DedicatedVideoMemory.ToUInt64() > bestMem)
                    { Free(ref adapter1); adapter1 = a; bestMem = ad.DedicatedVideoMemory.ToUInt64(); adapterDesc = ad.Description; }
                    else Free(ref a);
                }
                if (adapter1 == IntPtr.Zero) throw new Exception("No hardware GPU adapter found");
                Ck(V<QueryInterfaceDel>(adapter1, 0)(adapter1, ref iidA3, out adapter3), "QI IDXGIAdapter3");
                Ck(D3D12CreateDevice(adapter1, D3D_FEATURE_LEVEL_12_1, ref iidDev, out dev), "D3D12CreateDevice");

                // Query initial budgets + system RAM and compute safe heap count (ALWAYS >= 1 GB local free, never exceeding safe SysRAM!)
                DXGI_QUERY_VIDEO_MEMORY_INFO localInfo, nonLocalInfo;
                Ck(V<QueryVmemDel>(adapter3, 14)(adapter3, 0, 0, out localInfo), "QueryVideoMemoryInfo(LOCAL)");
                Ck(V<QueryVmemDel>(adapter3, 14)(adapter3, 0, 1, out nonLocalInfo), "QueryVideoMemoryInfo(NON_LOCAL)");
                ulong availPhys = GetAvailSysRamBytes();

                ulong pctTargetBytes = (ulong)(localInfo.Budget * (targetPct / 100.0));
                ulong hardLocalCap   = localInfo.Budget > OneGB ? localInfo.Budget - OneGB : 0;
                ulong safeLocalGoal  = Math.Min(pctTargetBytes, hardLocalCap);
                ulong localRoom      = safeLocalGoal > localInfo.CurrentUsage ? safeLocalGoal - localInfo.CurrentUsage : 0;

                // System RAM cap: never allocate more than 50% of currently free physical RAM or (non-local budget - 1 GB)
                ulong nonLocalCap = nonLocalInfo.Budget > OneGB ? nonLocalInfo.Budget - OneGB : 0;
                ulong sysRamCap   = Math.Min(availPhys / 2, nonLocalCap);
                // Leave room for our 64 MB upload staging buffer + overhead
                ulong usableBytes = Math.Min(localRoom, sysRamCap);
                if (usableBytes > 128UL * OneMB) usableBytes -= 128UL * OneMB; else usableBytes = 0;

                int heapCount = (int)Math.Min(48UL, usableBytes / HeapSizeBytes);
                if (heapCount < 2)
                {
                    Console.WriteLine(string.Format("VramPressure: insufficient safe headroom (local {0}/{1} MB, avail SysRAM {2} MB) — exiting cleanly.",
                        localInfo.CurrentUsage / OneMB, localInfo.Budget / OneMB, availPhys / OneMB));
                    return 0;
                }

                // Queues, allocators, lists, fences
                Guid iidQ = IID_ID3D12CommandQueue, iidF = IID_ID3D12Fence, iidA = IID_ID3D12CommandAllocator, iidL = IID_ID3D12GraphicsCmdList;
                var qdCopy = new D3D12_COMMAND_QUEUE_DESC { Type = QUEUE_COPY };
                var qdComp = new D3D12_COMMAND_QUEUE_DESC { Type = QUEUE_COMPUTE };
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdCopy, ref iidQ, out qCopy), "CreateCopyQueue");
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdComp, ref iidQ, out qComp), "CreateComputeQueue");
                V<SetNameDel>(qCopy, 6)(qCopy, "VramCopy"); V<SetNameDel>(qComp, 6)(qComp, "VramCompute");
                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fCopy), "CreateCopyFence");
                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fComp), "CreateCompFence");
                evCopy = CreateEvent(IntPtr.Zero, false, false, null); evComp = CreateEvent(IntPtr.Zero, false, false, null);

                Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_COPY, ref iidA, out aCopy), "CreateCopyAlloc");
                Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_COPY, aCopy, IntPtr.Zero, ref iidL, out lCopy), "CreateCopyList");
                Ck(V<Hr0Del>(lCopy, 9)(lCopy), "CloseCopyList");
                Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_COMPUTE, ref iidA, out aComp), "CreateCompAlloc");
                Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_COMPUTE, aComp, IntPtr.Zero, ref iidL, out lComp), "CreateCompList");
                Ck(V<Hr0Del>(lComp, 9)(lComp), "CloseCompList");
                Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_COMPUTE, ref iidA, out aAlias), "CreateAliasAlloc");
                Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_COMPUTE, aAlias, IntPtr.Zero, ref iidL, out lAlias), "CreateAliasList");
                Ck(V<Hr0Del>(lAlias, 9)(lAlias), "CloseAliasList");

                // Root signature: p0 = 4 root constants (b0), p1 = Root UAV u0 (placed buffer), p2 = Root UAV u1 (counter buffer)
                rootSig = CreateRootSignature(dev);
                byte[] csCode = VramDxc.CompileCs(VerifyAndTouchHlsl);
                psoVerify = CreateCsPso(dev, rootSig, csCode);

                // Staging upload buffer (64 MB) + counter buffer (256 B) + readback buffer (256 B)
                uploadBuf   = CreateCommittedBuffer(dev, ChunkSizeBytes, HEAP_UPLOAD, 0, STATE_GENERIC_READ, "VramUpload64MB");
                counterBuf  = CreateCommittedBuffer(dev, 256, HEAP_DEFAULT, FLAG_UAV, STATE_COMMON, "VramCounters");
                readbackBuf = CreateCommittedBuffer(dev, 256, HEAP_READBACK, 0, STATE_COPY_DEST, "VramReadback");
                Ck(V<ResMapDel>(uploadBuf, 8)(uploadBuf, 0, IntPtr.Zero, out uploadPtr), "MapUpload");
                ulong vaCounter = V<GetVaDel>(counterBuf, 11)(counterBuf);

                // Explicitly zero counterBuf via COPY queue so mismatch counter always starts at 0
                for (int i = 0; i < 4; i++) Marshal.WriteInt32(uploadPtr, i * 4, 0);
                Ck(V<Hr0Del>(aCopy, 8)(aCopy), "ZeroCounterAllocReset");
                Ck(V<ListResetDel>(lCopy, 10)(lCopy, aCopy, IntPtr.Zero), "ZeroCounterListReset");
                V<CopyBufRegDel>(lCopy, 15)(lCopy, counterBuf, 0, uploadBuf, 0, 16);
                Ck(V<Hr0Del>(lCopy, 9)(lCopy), "ZeroCounterListClose");
                V<ExecDel>(qCopy, 10)(qCopy, 1, new[] { lCopy });
                fvCopy++;
                Ck(V<SignalDel>(qCopy, 14)(qCopy, fCopy, fvCopy), "ZeroCounterSignal");
                int zHr; string zWhere;
                if (!WaitFence(dev, fCopy, evCopy, fvCopy, out zHr, out zWhere))
                    throw new COMException(zWhere + " failed: 0x" + zHr.ToString("X8"), zHr);

                // Allocate 256 MB heaps + 4x 64 MB placed buffers each, checking budget before every single heap!
                for (int h = 0; h < heapCount; h++)
                {
                    Ck(V<QueryVmemDel>(adapter3, 14)(adapter3, 0, 0, out localInfo), "QueryBudgetLoop");
                    if (localInfo.Budget <= OneGB + HeapSizeBytes || localInfo.CurrentUsage + HeapSizeBytes > localInfo.Budget - OneGB)
                        break;
                    if (GetAvailSysRamBytes() < 2UL * OneGB) break;

                    var hs = AllocateHeapSlot(dev, h);
                    heaps.Add(hs);
                }
                if (heaps.Count < 2)
                {
                    Console.WriteLine("VramPressure: stopped allocation early to protect >= 1 GB free VRAM (heaps=" + heaps.Count + ").");
                    return 0;
                }

                // Initially evict the upper ~25% of heaps so we have an active resident/evicted rotation pool
                int evictCount = Math.Max(1, Math.Min(4, heaps.Count / 4));
                for (int i = heaps.Count - evictCount; i < heaps.Count; i++)
                {
                    Ck(V<ResidencyDel>(dev, 35)(dev, 1, new[] { heaps[i].Heap }), "InitialEvict");
                    heaps[i].Resident = false;
                }

                Console.WriteLine(string.Format("VramPressure running on {0} | {1} x 256 MB heaps ({2} MB total, target {3}%, >=1024 MB free guard) | local budget {4} MB{5}",
                    adapterDesc, heaps.Count, (ulong)heaps.Count * 256UL, targetPct, localInfo.Budget / OneMB, debugLayer ? " | DebugLayer ON" : ""));

                Process parent = null;
                if (parentPid != 0) { try { parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { return 0; } }

                var sw = Stopwatch.StartNew();
                int rot = 0;
                uint cycle = 0;
                long evictOps = 0, makeResOps = 0, placedRecreates = 0, bytesStreamed = 0;
                double lastLog = 0;
                int failHr = 0; string failWhere = "";
                uint mismatches = 0;
                int[] fillTmp = new int[256];

                while (sw.Elapsed.TotalSeconds < seconds && (parent == null || !parent.HasExited))
                {
                    // 1) Dynamic safety check: keep >= 1 GB local VRAM free AND >= 1.5 GB physical SysRAM free
                    Ck(V<QueryVmemDel>(adapter3, 14)(adapter3, 0, 0, out localInfo), "QueryBudgetCycle");
                    ulong freeLocal = localInfo.Budget > localInfo.CurrentUsage ? localInfo.Budget - localInfo.CurrentUsage : 0;
                    if (freeLocal < OneGB)
                    {
                        // Evict an extra resident heap to maintain >= 1 GB free headroom
                        for (int i = 0; i < heaps.Count && freeLocal < OneGB; i++)
                        {
                            if (!heaps[i].Resident) continue;
                            int ehr = V<ResidencyDel>(dev, 35)(dev, 1, new[] { heaps[i].Heap });
                            if (ehr < 0) { failHr = ehr; failWhere = "GuardEvict"; break; }
                            heaps[i].Resident = false; evictOps++;
                            Ck(V<QueryVmemDel>(adapter3, 14)(adapter3, 0, 0, out localInfo), "QueryBudgetAfterGuard");
                            freeLocal = localInfo.Budget > localInfo.CurrentUsage ? localInfo.Budget - localInfo.CurrentUsage : 0;
                        }
                        if (failHr != 0) break;
                    }

                    // 2) Rotate residency: Evict 1-2 resident heaps, MakeResident 1-2 evicted heaps (all prior GPU work is drained!)
                    int batch = Math.Min(2, Math.Max(1, heaps.Count / 6));
                    var toEvict = new List<HeapSlot>();
                    var toMake  = new List<HeapSlot>();
                    for (int k = 0; k < heaps.Count && (toEvict.Count < batch || toMake.Count < batch); k++)
                    {
                        var h = heaps[(rot + k) % heaps.Count];
                        if (h.Resident && toEvict.Count < batch) toEvict.Add(h);
                        else if (!h.Resident && toMake.Count < batch) toMake.Add(h);
                    }
                    rot = (rot + 1) % heaps.Count;

                    if (toEvict.Count > 0)
                    {
                        IntPtr[] arr = new IntPtr[toEvict.Count];
                        for (int i = 0; i < toEvict.Count; i++) arr[i] = toEvict[i].Heap;
                        int ehr = V<ResidencyDel>(dev, 35)(dev, (uint)arr.Length, arr);
                        if (ehr < 0) { failHr = ehr; failWhere = "Evict"; break; }
                        foreach (var h in toEvict) { h.Resident = false; evictOps++; }
                    }

                    // Only MakeResident if we still have >= 1 GB + heap margin free in local VRAM and >= 1.5 GB free physical SysRAM
                    Ck(V<QueryVmemDel>(adapter3, 14)(adapter3, 0, 0, out localInfo), "QueryBudgetBeforeMakeRes");
                    freeLocal = localInfo.Budget > localInfo.CurrentUsage ? localInfo.Budget - localInfo.CurrentUsage : 0;
                    HeapSlot activeHeap = null;
                    foreach (var h in toMake)
                    {
                        if (freeLocal < OneGB + HeapSizeBytes || GetAvailSysRamBytes() < 1536UL * OneMB) break;
                        int mhr = V<ResidencyDel>(dev, 34)(dev, 1, new[] { h.Heap });
                        if (mhr == unchecked((int)0x8007000E)) break; // E_OUTOFMEMORY: skip gracefully
                        if (mhr < 0) { failHr = mhr; failWhere = "MakeResident"; break; }
                        h.Resident = true; makeResOps++;
                        freeLocal = freeLocal > HeapSizeBytes ? freeLocal - HeapSizeBytes : 0;
                        activeHeap = h;
                    }
                    if (failHr != 0) break;
                    if (activeHeap == null)
                    {
                        foreach (var h in heaps) if (h.Resident) { activeHeap = h; break; }
                        if (activeHeap == null) { Thread.Sleep(25); continue; }
                    }

                    // 3) Every 4th cycle, destroy & recreate a placed buffer at the same heap offset (transient aliasing!)
                    int chunkIdx = (int)(cycle % ChunksPerHeap);
                    bool recreated = false;
                    if ((cycle & 3u) == 0u)
                    {
                        Free(ref activeHeap.Placed[chunkIdx]);
                        activeHeap.Placed[chunkIdx] = CreatePlacedBuffer(dev, activeHeap.Heap, (ulong)chunkIdx * ChunkSizeBytes, ChunkSizeBytes, "PlacedRe_" + cycle);
                        activeHeap.Va[chunkIdx] = V<GetVaDel>(activeHeap.Placed[chunkIdx], 11)(activeHeap.Placed[chunkIdx]);
                        placedRecreates++;
                        recreated = true;
                    }

                    // 4) Fill first 1M strided pattern words in Upload buffer (fast CPU fill matching GPU verify pattern)
                    uint seed = 0x70000000u + cycle * 977u;
                    FillUploadPattern(uploadPtr, seed, fillTmp);

                    // 5) If placed resource was recreated, issue D3D12_RESOURCE_BARRIER_TYPE_ALIASING on COMPUTE queue BEFORE COPY initializes it
                    int hr;
                    if (recreated)
                    {
                        hr = V<Hr0Del>(aAlias, 8)(aAlias); if (hr < 0) { failHr = hr; failWhere = "AliasAllocReset"; break; }
                        hr = V<ListResetDel>(lAlias, 10)(lAlias, aAlias, IntPtr.Zero); if (hr < 0) { failHr = hr; failWhere = "AliasListReset"; break; }
                        var ab = new D3D12_RESOURCE_BARRIER { Type = 1 /*ALIASING*/, Aliasing = new D3D12_RESOURCE_ALIASING_BARRIER { pResourceBefore = IntPtr.Zero, pResourceAfter = activeHeap.Placed[chunkIdx] } };
                        V<BarrierDel>(lAlias, 26)(lAlias, 1, ref ab);
                        hr = V<Hr0Del>(lAlias, 9)(lAlias); if (hr < 0) { failHr = hr; failWhere = "AliasListClose"; break; }
                        V<ExecDel>(qComp, 10)(qComp, 1, new[] { lAlias });
                        fvComp++;
                        hr = V<SignalDel>(qComp, 14)(qComp, fComp, fvComp); if (hr < 0) { failHr = hr; failWhere = "AliasSignal"; break; }
                        hr = V<QueueWaitDel>(qCopy, 15)(qCopy, fComp, fvComp); if (hr < 0) { failHr = hr; failWhere = "CopyWaitAlias"; break; }
                    }

                    // 6) COPY queue: stream 64 MB from Upload -> resident placed buffer (COMMON implicitly promotes to COPY_DEST and decays back to COMMON)
                    hr = V<Hr0Del>(aCopy, 8)(aCopy);
                    if (hr < 0) { failHr = hr; failWhere = "CopyAllocReset"; break; }
                    hr = V<ListResetDel>(lCopy, 10)(lCopy, aCopy, IntPtr.Zero);
                    if (hr < 0) { failHr = hr; failWhere = "CopyListReset"; break; }
                    V<CopyBufRegDel>(lCopy, 15)(lCopy, activeHeap.Placed[chunkIdx], 0, uploadBuf, 0, ChunkSizeBytes);
                    hr = V<Hr0Del>(lCopy, 9)(lCopy);
                    if (hr < 0) { failHr = hr; failWhere = "CopyListClose"; break; }
                    V<ExecDel>(qCopy, 10)(qCopy, 1, new[] { lCopy });
                    fvCopy++;
                    hr = V<SignalDel>(qCopy, 14)(qCopy, fCopy, fvCopy);
                    if (hr < 0) { failHr = hr; failWhere = "CopySignal"; break; }

                    // 7) COMPUTE queue: GPU-wait on COPY fence, then verify & touch all 1024 64-KB pages
                    hr = V<QueueWaitDel>(qComp, 15)(qComp, fCopy, fvCopy);
                    if (hr < 0) { failHr = hr; failWhere = "CompWaitCopy"; break; }
                    hr = V<Hr0Del>(aComp, 8)(aComp);
                    if (hr < 0) { failHr = hr; failWhere = "CompAllocReset"; break; }
                    hr = V<ListResetDel>(lComp, 10)(lComp, aComp, IntPtr.Zero);
                    if (hr < 0) { failHr = hr; failWhere = "CompListReset"; break; }
                    V<SetRootSigDel>(lComp, 29)(lComp, rootSig);
                    V<SetPsoDel>(lComp, 25)(lComp, psoVerify);
                    uint[] c = { seed, (uint)(ChunkSizeBytes / 4UL), 0, 0 };
                    GCHandle hc = GCHandle.Alloc(c, GCHandleType.Pinned);
                    try { V<SetConstsDel>(lComp, 35)(lComp, 0, 4, hc.AddrOfPinnedObject(), 0); } finally { hc.Free(); }
                    V<SetRootUavDel>(lComp, 41)(lComp, 1, activeHeap.Va[chunkIdx]);
                    V<SetRootUavDel>(lComp, 41)(lComp, 2, vaCounter);
                    V<DispatchDel>(lComp, 14)(lComp, 1024, 1, 1); // 65536 threads * 16 words = 1M checked words across all 64 MB pages
                    hr = V<Hr0Del>(lComp, 9)(lComp);
                    if (hr < 0) { failHr = hr; failWhere = "CompListClose"; break; }
                    V<ExecDel>(qComp, 10)(qComp, 1, new[] { lComp });
                    fvComp++;
                    hr = V<SignalDel>(qComp, 14)(qComp, fComp, fvComp);
                    if (hr < 0) { failHr = hr; failWhere = "CompSignal"; break; }

                    // Drain both queues before next Evict() so no heap is ever evicted while referenced by in-flight GPU work
                    if (!WaitFence(dev, fCopy, evCopy, fvCopy, out failHr, out failWhere)) break;
                    if (!WaitFence(dev, fComp, evComp, fvComp, out failHr, out failWhere)) break;

                    bytesStreamed += (long)ChunkSizeBytes;
                    cycle++;

                    if (sw.Elapsed.TotalSeconds - lastLog >= 10.0)
                    {
                        lastLog = sw.Elapsed.TotalSeconds;
                        int resCnt = 0; foreach (var x in heaps) if (x.Resident) resCnt++;
                        V<QueryVmemDel>(adapter3, 14)(adapter3, 0, 0, out localInfo);
                        Console.WriteLine(string.Format("VramPressure [{0,4:F0}s] VRAM {1}/{2} MB | SysAvail {3} MB | res {4}/{5} | evict {6}, makeRes {7}, placed {8}, streamed {9:F1} GB",
                            lastLog, localInfo.CurrentUsage / OneMB, localInfo.Budget / OneMB, GetAvailSysRamBytes() / OneMB,
                            resCnt, heaps.Count, evictOps, makeResOps, placedRecreates, bytesStreamed / (double)OneGB));
                    }
                }

                // Read back mismatch counter if device is still healthy
                if (failHr == 0)
                {
                    if (ReadMismatchCounter(dev, qCopy, aCopy, lCopy, fCopy, evCopy, ref fvCopy, counterBuf, readbackBuf, out mismatches, out failHr, out failWhere)) { }
                }

                int dbgErrs = 0; string dbgLog = "";
                if (debugLayer) dbgLog = ReadDebugMessages(dev, out dbgErrs);
                int removed = dev != IntPtr.Zero ? V<GetRemovedDel>(dev, 37)(dev) : 0;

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
                else if (mismatches > 0)
                {
                    verdict = string.Format("CORRUPTION: {0} uint mismatches after Evict/MakeResident streaming", mismatches);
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

                Console.WriteLine(string.Format("VramPressure RESULT: {0} ({1} cycles, {2} evict, {3} makeRes, {4} placed, {5:F2} GB streamed, {6} mismatches)",
                    verdict, cycle, evictOps, makeResOps, placedRecreates, bytesStreamed / (double)OneGB, mismatches));
                if (dbgLog.Length > 0) Console.WriteLine(dbgLog);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && (exitCode != 0 || debugLayer))
                {
                    string rep = Path.Combine(dir, string.Format("vram_{0:yyyyMMdd_HHmmss}_report.txt", DateTime.Now));
                    File.WriteAllText(rep, "Verdict: " + verdict + Environment.NewLine + "Cycles: " + cycle + Environment.NewLine + "Mismatches: " + mismatches + Environment.NewLine + dbgLog, Encoding.UTF8);
                }
                return exitCode;
            }
            catch (Exception ex)
            {
                int rem = dev != IntPtr.Zero ? V<GetRemovedDel>(dev, 37)(dev) : 0;
                Console.WriteLine("VramPressure FAILED: " + ex.Message + (rem != 0 ? " (DeviceRemoved 0x" + rem.ToString("X8") + ")" : ""));
                return (rem != 0 && rem != DXGI_ERROR_INVALID_CALL) ? 2 : 1;
            }
            finally
            {
                if (evCopy != IntPtr.Zero) CloseHandle(evCopy);
                if (evComp != IntPtr.Zero) CloseHandle(evComp);
                if (dev != IntPtr.Zero && V<GetRemovedDel>(dev, 37)(dev) == 0)
                {
                    if (uploadPtr != IntPtr.Zero && uploadBuf != IntPtr.Zero) V<ResUnmapDel>(uploadBuf, 9)(uploadBuf, 0, IntPtr.Zero);
                    foreach (var hs in heaps)
                    {
                        for (int i = 0; i < ChunksPerHeap; i++) Free(ref hs.Placed[i]);
                        Free(ref hs.Heap);
                    }
                    Free(ref readbackBuf); Free(ref counterBuf); Free(ref uploadBuf);
                    Free(ref psoVerify); Free(ref rootSig);
                    Free(ref lAlias); Free(ref aAlias);
                    Free(ref lComp); Free(ref aComp); Free(ref lCopy); Free(ref aCopy);
                    Free(ref fComp); Free(ref fCopy); Free(ref qComp); Free(ref qCopy);
                    Free(ref dev); Free(ref adapter3); Free(ref adapter1); Free(ref fac);
                }
            }
        }

        private static ulong GetAvailSysRamBytes()
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
            return GlobalMemoryStatusEx(ref ms) ? ms.ullAvailPhys : 4UL * OneGB;
        }

        private static HeapSlot AllocateHeapSlot(IntPtr dev, int index)
        {
            var hd = new D3D12_HEAP_DESC
            {
                SizeInBytes = HeapSizeBytes,
                Properties = new D3D12_HEAP_PROPERTIES { Type = HEAP_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 },
                Alignment = 65536,
                Flags = HEAP_FLAG_ALLOW_ONLY_BUFFERS
            };
            Guid iidH = IID_ID3D12Heap; IntPtr heap;
            Ck(V<CreateHeapDel>(dev, 28)(dev, ref hd, ref iidH, out heap), "CreateHeap #" + index);
            V<SetNameDel>(heap, 6)(heap, "VramHeap" + index);

            var hs = new HeapSlot { Heap = heap, Resident = true };
            for (int c = 0; c < ChunksPerHeap; c++)
            {
                hs.Placed[c] = CreatePlacedBuffer(dev, heap, (ulong)c * ChunkSizeBytes, ChunkSizeBytes, "Placed_" + index + "_" + c);
                hs.Va[c] = V<GetVaDel>(hs.Placed[c], 11)(hs.Placed[c]);
            }
            return hs;
        }

        private static IntPtr CreatePlacedBuffer(IntPtr dev, IntPtr heap, ulong offset, ulong bytes, string name)
        {
            var rd = new D3D12_RESOURCE_DESC
            {
                Dimension = RES_DIM_BUFFER, Width = bytes, Height = 1, DepthOrArraySize = 1, MipLevels = 1,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Layout = LAYOUT_ROW_MAJOR, Flags = FLAG_UAV
            };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            Ck(V<CreatePlacedDel>(dev, 29)(dev, heap, offset, ref rd, STATE_COMMON, IntPtr.Zero, ref iid, out res), "CreatePlacedResource " + name);
            V<SetNameDel>(res, 6)(res, name);
            return res;
        }

        private static IntPtr CreateCommittedBuffer(IntPtr dev, ulong bytes, int heapType, int flags, int state, string name)
        {
            var hp = new D3D12_HEAP_PROPERTIES { Type = heapType, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC
            {
                Dimension = RES_DIM_BUFFER, Width = (bytes + 255UL) & ~255UL, Height = 1, DepthOrArraySize = 1, MipLevels = 1,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Layout = LAYOUT_ROW_MAJOR, Flags = flags
            };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            Ck(V<CreateCommittedDel>(dev, 27)(dev, ref hp, 0, ref rd, state, IntPtr.Zero, ref iid, out res), "CreateCommitted " + name);
            V<SetNameDel>(res, 6)(res, name);
            return res;
        }

        private static void FillUploadPattern(IntPtr dst, uint seed, int[] tmp256)
        {
            // Fill 4096 blocks * 256 uints (1 KB per 16 KB across the entire 64 MB chunk = all 1024 64-KB pages)
            for (int b = 0; b < 4096; b++)
            {
                uint baseIdx = (uint)(b * 4096);
                for (int i = 0; i < 256; i++)
                {
                    uint idx = baseIdx + (uint)i;
                    uint h = unchecked((idx * 747796405u + 2891336453u) ^ seed);
                    h = unchecked(((h >> (int)((h >> 28) + 4u)) ^ h) * 277803737u);
                    tmp256[i] = unchecked((int)((h >> 22) ^ h));
                }
                Marshal.Copy(tmp256, 0, IntPtr.Add(dst, b * 16384), 256);
            }
        }

        private static bool ReadMismatchCounter(IntPtr dev, IntPtr qCopy, IntPtr aCopy, IntPtr lCopy, IntPtr fCopy, IntPtr evCopy, ref ulong fvCopy,
            IntPtr counterBuf, IntPtr readbackBuf, out uint mismatches, out int failHr, out string where)
        {
            mismatches = 0; failHr = 0; where = "";
            int hr = V<Hr0Del>(aCopy, 8)(aCopy); if (hr < 0) { failHr = hr; where = "RbAllocReset"; return false; }
            hr = V<ListResetDel>(lCopy, 10)(lCopy, aCopy, IntPtr.Zero); if (hr < 0) { failHr = hr; where = "RbListReset"; return false; }
            V<CopyBufRegDel>(lCopy, 15)(lCopy, readbackBuf, 0, counterBuf, 0, 16);
            hr = V<Hr0Del>(lCopy, 9)(lCopy); if (hr < 0) { failHr = hr; where = "RbListClose"; return false; }
            V<ExecDel>(qCopy, 10)(qCopy, 1, new[] { lCopy });
            fvCopy++;
            hr = V<SignalDel>(qCopy, 14)(qCopy, fCopy, fvCopy); if (hr < 0) { failHr = hr; where = "RbSignal"; return false; }
            if (!WaitFence(dev, fCopy, evCopy, fvCopy, out failHr, out where)) return false;
            IntPtr p;
            hr = V<ResMapDel>(readbackBuf, 8)(readbackBuf, 0, IntPtr.Zero, out p);
            if (hr < 0) { failHr = hr; where = "RbMap"; return false; }
            mismatches = unchecked((uint)Marshal.ReadInt32(p, 0));
            V<ResUnmapDel>(readbackBuf, 9)(readbackBuf, 0, IntPtr.Zero);
            return true;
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
            var rp = new D3D12_ROOT_PARAMETER[3];
            rp[0] = new D3D12_ROOT_PARAMETER { ParameterType = 1, Constants  = new D3D12_ROOT_CONSTANTS  { ShaderRegister = 0, Num32BitValues = 4 } };
            rp[1] = new D3D12_ROOT_PARAMETER { ParameterType = 4, Descriptor = new D3D12_ROOT_DESCRIPTOR { ShaderRegister = 0 } };
            rp[2] = new D3D12_ROOT_PARAMETER { ParameterType = 4, Descriptor = new D3D12_ROOT_DESCRIPTOR { ShaderRegister = 1 } };
            GCHandle h = GCHandle.Alloc(rp, GCHandleType.Pinned);
            IntPtr sig = IntPtr.Zero, err = IntPtr.Zero;
            try
            {
                var rs = new D3D12_ROOT_SIGNATURE_DESC { NumParameters = 3, pParameters = h.AddrOfPinnedObject() };
                int hr = D3D12SerializeRootSignature(ref rs, 1, out sig, out err);
                if (hr < 0) throw new Exception("SerializeRS: " + (err != IntPtr.Zero ? Marshal.PtrToStringAnsi(V<BlobPtrDel>(err, 3)(err)) : hr.ToString("X8")));
                Guid iid = IID_ID3D12RootSignature; IntPtr rootSig;
                Ck(V<CreateRootSigDel>(dev, 16)(dev, 0, V<BlobPtrDel>(sig, 3)(sig), V<BlobSizeDel>(sig, 4)(sig), ref iid, out rootSig), "CreateRS");
                return rootSig;
            }
            finally { h.Free(); Free(ref sig); Free(ref err); }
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
