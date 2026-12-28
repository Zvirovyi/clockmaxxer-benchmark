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
    internal static class FrameGenDxc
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

        public static byte[] CompileCs(string hlsl, string entry)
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
            string[] argStrs = { "-T", "cs_6_5", "-E", entry, "-O3" };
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
    // Task 9 Side-Load: Frame Generation (FSR-like Upscale + Async Optical Flow + Paced Present)
    //   - Borderless 4K flip-model swapchain on primary monitor (tearing + frame-latency waitable)
    //   - Render thread (~100 fps target, 80-120 fps): 1440p animated scene + 1440p->4K temporal upscale
    //     on DIRECT queue (qRender), then kicks HIGH-priority COMPUTE queue (qOptical) for
    //     1/8-res (480x270) block-matching optical flow + 4K motion-compensated interpolation.
    //   - Separate Present thread: alternates interpolated and real frames with even pacing on
    //     qPresent, uses DXGI frame-latency waitable object, synchronises across queues ONLY via fences.
    // Exit codes: 0 ok, 1 error/debug-layer, 2 device removed, 4 fence timeout.
    // =========================================================================
    public static class FrameGen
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
        private const int PRIORITY_NORMAL = 0;
        private const int PRIORITY_HIGH   = 100;
        private const int HEAP_DEFAULT    = 1;
        private const int RES_DIM_TEX2D   = 3;
        private const int FLAG_UAV        = 0x4;
        private const int FLAG_SIMUL      = 0x20;

        private const int STATE_COMMON      = 0x0;
        private const int STATE_PRESENT     = 0x0;
        private const int STATE_UAV         = 0x8;
        private const int STATE_NPSR        = 0x40;
        private const int STATE_COPY_DEST   = 0x400;
        private const int STATE_COPY_SOURCE = 0x800;
        private const int STATE_READ_SHARED = STATE_NPSR | STATE_COPY_SOURCE;

        private const uint FMT_RGBA8 = 28;
        private const uint FMT_RG16F = 34;

        private const uint RenderW = 2560, RenderH = 1440;
        private const uint OutW    = 3840, OutH    = 2160;
        private const uint FlowW   = 480,  FlowH   = 270;  // 1/8 of 4K
        private const int RingSize = 4;
        private const int SwapCount = 3;
        private const uint FenceTimeoutMs = 10000;
        private const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);

        // Win32 / DXGI P/Invokes
        [DllImport("dxgi.dll")]  private static extern int CreateDXGIFactory2(uint flags, ref Guid riid, out IntPtr ppFactory);
        [DllImport("d3d12.dll")] private static extern int D3D12CreateDevice(IntPtr pAdapter, int minLevel, ref Guid riid, out IntPtr ppDevice);
        [DllImport("d3d12.dll")] private static extern int D3D12SerializeRootSignature(ref D3D12_ROOT_SIGNATURE_DESC desc, uint ver, out IntPtr blob, out IntPtr err);
        [DllImport("d3d12.dll")] private static extern int D3D12GetDebugInterface(ref Guid riid, out IntPtr ppv);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateEvent(IntPtr attr, bool manual, bool init, string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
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
        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_SWAP_CHAIN_DESC1
        {
            public uint Width, Height, Format;
            public int Stereo;
            public DXGI_SAMPLE_DESC SampleDesc;
            public uint BufferUsage, BufferCount;
            public int Scaling, SwapEffect, AlphaMode;
            public uint Flags;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_COMMAND_QUEUE_DESC { public int Type, Priority, Flags; public uint NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_DESCRIPTOR_HEAP_DESC { public int Type; public uint NumDescriptors; public int Flags; public uint NodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_CPU_DESCRIPTOR_HANDLE { public UIntPtr ptr; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_ROOT_SIGNATURE_DESC { public uint NumParameters; public IntPtr pParameters; public uint NumStaticSamplers; public IntPtr pStaticSamplers; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_SHADER_BYTECODE { public IntPtr pShaderBytecode; public UIntPtr BytecodeLength; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_CACHED_PIPELINE_STATE { public IntPtr pCachedBlob; public UIntPtr CachedBlobSizeInBytes; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_COMPUTE_PIPELINE_STATE_DESC { public IntPtr pRootSignature; public D3D12_SHADER_BYTECODE CS; public uint NodeMask; public D3D12_CACHED_PIPELINE_STATE CachedPSO; public int Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_HEAP_PROPERTIES { public int Type, CPUPageProperty, MemoryPoolPreference; public uint CreationNodeMask, VisibleNodeMask; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_DESC { public int Dimension; public ulong Alignment, Width; public uint Height; public ushort DepthOrArraySize, MipLevels; public uint Format; public DXGI_SAMPLE_DESC SampleDesc; public int Layout, Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D12_RESOURCE_TRANSITION_BARRIER { public IntPtr pResource; public uint Subresource; public int StateBefore, StateAfter; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct D3D12_RESOURCE_BARRIER { [FieldOffset(0)] public int Type; [FieldOffset(4)] public int Flags; [FieldOffset(8)] public D3D12_RESOURCE_TRANSITION_BARRIER Transition; }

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
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateSwapForHwndDel(IntPtr f2, IntPtr devOrQ, IntPtr hwnd, ref DXGI_SWAP_CHAIN_DESC1 desc, IntPtr fsDesc, IntPtr restrictOut, out IntPtr sc1);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FactoryCheckFeatDel(IntPtr f5, int feat, ref int data, uint size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAdapterDesc1Del(IntPtr a, out DXGI_ADAPTER_DESC1 d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PresentDel(IntPtr sc, uint syncInterval, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetBufferDel(IntPtr sc, uint buf, ref Guid iid, out IntPtr surface);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetMaxLatencyDel(IntPtr sc2, uint maxLatency);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr GetWaitableDel(IntPtr sc2);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GetCurrBbIdxDel(IntPtr sc3);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateQueueDel(IntPtr d, ref D3D12_COMMAND_QUEUE_DESC desc, ref Guid iid, out IntPtr q);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateAllocDel(IntPtr d, int type, ref Guid iid, out IntPtr alloc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCsPsoDel(IntPtr d, ref D3D12_COMPUTE_PIPELINE_STATE_DESC desc, ref Guid iid, out IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateListDel(IntPtr d, uint mask, int type, IntPtr alloc, IntPtr pso, ref Guid iid, out IntPtr list);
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
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr l, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResDel(IntPtr l, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetPsoDel(IntPtr l, IntPtr pso);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void BarrierDel(IntPtr l, uint n, ref D3D12_RESOURCE_BARRIER b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetHeapsDel(IntPtr l, uint n, [In] IntPtr[] h);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetRootSigDel(IntPtr l, IntPtr rs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetTableDel(IntPtr l, uint idx, ulong gpu);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetConstsDel(IntPtr l, uint idx, uint num, IntPtr data, uint off);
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

        // ---- HLSL Shaders (SM 6.5) ------------------------------------------------------------------
        // 1) Light 1440p animated scene with moving high-contrast blocks/bars for realistic optical flow
        private const string Render1440Hlsl = @"
cbuffer C : register(b0) { uint frame; uint w; uint h; uint srcW; uint srcH; uint pad0; uint pad1; uint pad2; };
RWTexture2D<float4> outTex : register(u0);

[numthreads(8, 8, 1)]
void CSRender1440(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= w || id.y >= h) return;
    float2 uv = (float2(id.xy) + 0.5f) / float2((float)w, (float)h);
    float t = (float)frame * 0.012f;
    float2 p = uv + float2(sin(t) * 0.15f, cos(t * 0.7f) * 0.08f);
    float grid = (frac(p.x * 16.0f) < 0.08f || frac(p.y * 9.0f) < 0.08f) ? 0.85f : 0.15f;
    float2 c1 = float2(0.5f + 0.28f * sin(t * 1.9f), 0.5f + 0.22f * cos(t * 1.3f));
    float d1 = length((uv - c1) * float2(1.777f, 1.0f));
    float orb = smoothstep(0.14f, 0.11f, d1);
    float3 col = float3(grid * 0.35f + orb * 0.65f, 0.20f + 0.55f * frac(p.x * 4.0f + t * 0.2f), 0.30f + 0.50f * orb);
    outTex[id.xy] = float4(saturate(col), 1.0f);
}";

        // 2) Light 1440p -> 4K temporal upscale with neighbourhood clamping against 4K history (FSR-like)
        private const string Upscale4KHlsl = @"
cbuffer C : register(b0) { uint frame; uint w; uint h; uint srcW; uint srcH; uint pad0; uint pad1; uint pad2; };
Texture2D<float4> src1440 : register(t0);
Texture2D<float4> hist4K  : register(t1);
RWTexture2D<float4> out4K : register(u0);
SamplerState linClamp     : register(s0);

[numthreads(8, 8, 1)]
void CSUpscale4K(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= w || id.y >= h) return;
    float2 uv = (float2(id.xy) + 0.5f) / float2((float)w, (float)h);
    float2 texel = 1.0f / float2((float)srcW, (float)srcH);
    float3 c  = src1440.SampleLevel(linClamp, uv, 0).rgb;
    float3 n0 = src1440.SampleLevel(linClamp, uv + float2( texel.x, 0), 0).rgb;
    float3 n1 = src1440.SampleLevel(linClamp, uv + float2(-texel.x, 0), 0).rgb;
    float3 n2 = src1440.SampleLevel(linClamp, uv + float2(0,  texel.y), 0).rgb;
    float3 n3 = src1440.SampleLevel(linClamp, uv + float2(0, -texel.y), 0).rgb;
    float3 lo = min(c, min(min(n0, n1), min(n2, n3)));
    float3 hi = max(c, max(max(n0, n1), max(n2, n3)));
    float3 sharp = saturate(c * 1.4f - 0.1f * (n0 + n1 + n2 + n3));
    float3 hCol = clamp(hist4K.SampleLevel(linClamp, uv, 0).rgb, lo, hi);
    float3 res = lerp(hCol, sharp, 0.25f);
    out4K[id.xy] = float4(res, 1.0f);
}";

        // 3) 1/8-res (480x270) block-matching optical flow on HIGH-priority COMPUTE queue
        private const string OpticalFlowHlsl = @"
cbuffer C : register(b0) { uint frame; uint w; uint h; uint srcW; uint srcH; uint pad0; uint pad1; uint pad2; };
Texture2D<float4> prev4K : register(t0);
Texture2D<float4> curr4K : register(t1);
RWTexture2D<float2> flowOut : register(u0);
SamplerState linClamp : register(s0);

float Luma(float3 c) { return dot(c, float3(0.299f, 0.587f, 0.114f)); }

[numthreads(8, 8, 1)]
void CSOpticalFlow(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= w || id.y >= h) return;
    float2 uv = (float2(id.xy) + 0.5f) / float2((float)w, (float)h);
    float2 stepUv = 1.0f / float2((float)w, (float)h); // 1 block = 8x8 pixels at 4K

    // 4-tap reference signature in curr4K
    float r0 = Luma(curr4K.SampleLevel(linClamp, uv + stepUv * float2(-0.25f, -0.25f), 0).rgb);
    float r1 = Luma(curr4K.SampleLevel(linClamp, uv + stepUv * float2( 0.25f, -0.25f), 0).rgb);
    float r2 = Luma(curr4K.SampleLevel(linClamp, uv + stepUv * float2(-0.25f,  0.25f), 0).rgb);
    float r3 = Luma(curr4K.SampleLevel(linClamp, uv + stepUv * float2( 0.25f,  0.25f), 0).rgb);

    float bestSad = 1e9f;
    float2 bestMv = float2(0.0f, 0.0f);
    // Bounded 5x5 block-matching search window (+/- 2 blocks = +/- 16 px at 4K)
    [loop]
    for (int dy = -2; dy <= 2; dy++)
    {
        [loop]
        for (int dx = -2; dx <= 2; dx++)
        {
            float2 off = float2((float)dx, (float)dy) * stepUv;
            float2 pUv = uv + off;
            float p0 = Luma(prev4K.SampleLevel(linClamp, pUv + stepUv * float2(-0.25f, -0.25f), 0).rgb);
            float p1 = Luma(prev4K.SampleLevel(linClamp, pUv + stepUv * float2( 0.25f, -0.25f), 0).rgb);
            float p2 = Luma(prev4K.SampleLevel(linClamp, pUv + stepUv * float2(-0.25f,  0.25f), 0).rgb);
            float p3 = Luma(prev4K.SampleLevel(linClamp, pUv + stepUv * float2( 0.25f,  0.25f), 0).rgb);
            float sad = abs(r0 - p0) + abs(r1 - p1) + abs(r2 - p2) + abs(r3 - p3) + 0.002f * (dx * dx + dy * dy);
            if (sad < bestSad) { bestSad = sad; bestMv = off; }
        }
    }
    flowOut[id.xy] = bestMv;
}";

        // 4) 4K motion-compensated interpolated frame (t = 0.5 between prev4K and curr4K)
        private const string Interpolate4KHlsl = @"
cbuffer C : register(b0) { uint frame; uint w; uint h; uint srcW; uint srcH; uint pad0; uint pad1; uint pad2; };
Texture2D<float4> prev4K : register(t0);
Texture2D<float4> curr4K : register(t1);
Texture2D<float2> flow18 : register(t2);
RWTexture2D<float4> outInterp : register(u0);
SamplerState linClamp : register(s0);

[numthreads(8, 8, 1)]
void CSInterpolate4K(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= w || id.y >= h) return;
    float2 uv = (float2(id.xy) + 0.5f) / float2((float)w, (float)h);
    float2 mv = flow18.SampleLevel(linClamp, uv, 0);
    float3 a = prev4K.SampleLevel(linClamp, saturate(uv + mv * 0.5f), 0).rgb;
    float3 b = curr4K.SampleLevel(linClamp, saturate(uv - mv * 0.5f), 0).rgb;
    outInterp[id.xy] = float4(0.5f * (a + b), 1.0f);
}";

        public static int Run(double seconds, int parentPid, string dir, double targetRenderFps, bool debugLayer)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            targetRenderFps = Math.Max(30.0, Math.Min(180.0, targetRenderFps));
            double targetRenderMs = 1000.0 / targetRenderFps;

            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { } // PER_MONITOR_AWARE_V2

            string clsName = "FrameGenSideLoad_" + Process.GetCurrentProcess().Id + "_" + Environment.TickCount;
            IntPtr hInst = GetModuleHandleW(null);
            IntPtr hwnd = IntPtr.Zero;
            bool clsReg = false;

            IntPtr fac4 = IntPtr.Zero, fac5 = IntPtr.Zero, adapter = IntPtr.Zero, dev = IntPtr.Zero;
            IntPtr qRender = IntPtr.Zero, qOptical = IntPtr.Zero, qPresent = IntPtr.Zero;
            IntPtr fRender = IntPtr.Zero, fOptical = IntPtr.Zero, fPresent = IntPtr.Zero;
            IntPtr evR = IntPtr.Zero, evO = IntPtr.Zero, evP_R = IntPtr.Zero, evP_P = IntPtr.Zero;
            IntPtr swapChain1 = IntPtr.Zero, swapChain3 = IntPtr.Zero, waitableObj = IntPtr.Zero;
            IntPtr rootSig = IntPtr.Zero, descHeap = IntPtr.Zero;
            IntPtr psoRender = IntPtr.Zero, psoUpscale = IntPtr.Zero, psoFlow = IntPtr.Zero, psoInterp = IntPtr.Zero;

            IntPtr[] render1440 = new IntPtr[RingSize];
            IntPtr[] real4K     = new IntPtr[RingSize];
            IntPtr[] flow18     = new IntPtr[RingSize];
            IntPtr[] interp4K   = new IntPtr[RingSize];
            IntPtr[] allocR     = new IntPtr[RingSize], listR = new IntPtr[RingSize];
            IntPtr[] allocO     = new IntPtr[RingSize], listO = new IntPtr[RingSize];
            IntPtr[] bb         = new IntPtr[SwapCount];
            IntPtr[] allocP     = new IntPtr[SwapCount], listP = new IntPtr[SwapCount];
            ulong[] bbFv        = new ulong[SwapCount];

            // Lock-free ring handoff state (synchronized only via Volatile + GPU fences)
            ulong[] slotRenderFv  = new ulong[RingSize];
            ulong[] slotOpticalFv = new ulong[RingSize];
            ulong[] slotPresentFv = new ulong[RingSize];
            ulong[] slotReuseFvR  = new ulong[RingSize];
            ulong[] slotReuseFvO  = new ulong[RingSize];
            double[] slotIntervalMs = new double[RingSize];
            long producedIdx = -1, consumedIdx = -1;
            int stopFlag = 0;
            int workerFailHr = 0;
            string workerFailWhere = "";
            object errLock = new object();
            long renderedFrames = 0, presentedInterp = 0, presentedReal = 0;
            ulong lastFvR = 0, lastFvO = 0, lastFvP = 0;
            string adapterDesc = "";
            bool allowTearing = false;

            Action<int, string> recordErr = (hr, where) =>
            {
                lock (errLock)
                {
                    if (workerFailHr == 0) { workerFailHr = hr; workerFailWhere = where; }
                }
                Volatile.Write(ref stopFlag, 1);
            };

            try
            {
                // 1) Create borderless window on primary monitor (main thread owns Win32 message pump)
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEXW)),
                    lpfnWndProc = _wndProc,
                    hInstance = hInst,
                    lpszClassName = clsName
                };
                if (RegisterClassExW(ref wc) == 0) throw new Exception("RegisterClassExW failed: " + Marshal.GetLastWin32Error());
                clsReg = true;
                int monW = GetSystemMetrics(0), monH = GetSystemMetrics(1);
                if (monW <= 0 || monH <= 0) { monW = (int)OutW; monH = (int)OutH; }
                const uint WS_POPUP = 0x80000000u, WS_VISIBLE = 0x10000000u, WS_EX_NOACTIVATE = 0x08000000u;
                hwnd = CreateWindowExW(WS_EX_NOACTIVATE, clsName, "FrameGenSideLoad", WS_POPUP | WS_VISIBLE, 0, 0, monW, monH, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
                if (hwnd == IntPtr.Zero) throw new Exception("CreateWindowExW failed: " + Marshal.GetLastWin32Error());

                // 2) Enable debug layer & DRED before device creation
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

                // 3) Factory4/5, hardware adapter, tearing check, D3D12 device
                Guid iidFac4 = IID_IDXGIFactory4, iidFac5 = IID_IDXGIFactory5, iidDev = IID_ID3D12Device;
                Ck(CreateDXGIFactory2(0, ref iidFac4, out fac4), "CreateDXGIFactory2");
                if (V<QueryInterfaceDel>(fac4, 0)(fac4, ref iidFac5, out fac5) >= 0 && fac5 != IntPtr.Zero)
                {
                    int tear = 0;
                    if (V<FactoryCheckFeatDel>(fac5, 28)(fac5, 0 /*DXGI_FEATURE_PRESENT_ALLOW_TEARING*/, ref tear, 4) >= 0)
                        allowTearing = (tear != 0);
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

                // 4) Three separate queues: qRender (DIRECT), qOptical (HIGH priority COMPUTE), qPresent (DIRECT for swapchain)
                Guid iidQ = IID_ID3D12CommandQueue, iidF = IID_ID3D12Fence, iidA = IID_ID3D12CommandAllocator, iidL = IID_ID3D12GraphicsCmdList;
                var qdR = new D3D12_COMMAND_QUEUE_DESC { Type = QUEUE_DIRECT,  Priority = PRIORITY_NORMAL };
                var qdO = new D3D12_COMMAND_QUEUE_DESC { Type = QUEUE_COMPUTE, Priority = PRIORITY_HIGH };
                var qdP = new D3D12_COMMAND_QUEUE_DESC { Type = QUEUE_DIRECT,  Priority = PRIORITY_NORMAL };
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdR, ref iidQ, out qRender), "CreateRenderQueue");
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdO, ref iidQ, out qOptical), "CreateOpticalQueue");
                Ck(V<CreateQueueDel>(dev, 8)(dev, ref qdP, ref iidQ, out qPresent), "CreatePresentQueue");
                V<SetNameDel>(qRender, 6)(qRender, "FgRender");
                V<SetNameDel>(qOptical, 6)(qOptical, "FgOpticalHigh");
                V<SetNameDel>(qPresent, 6)(qPresent, "FgPresent");

                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fRender), "CreateRenderFence");
                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fOptical), "CreateOpticalFence");
                Ck(V<CreateFenceDel>(dev, 36)(dev, 0, 0, ref iidF, out fPresent), "CreatePresentFence");
                evR   = CreateEvent(IntPtr.Zero, false, false, null);
                evO   = CreateEvent(IntPtr.Zero, false, false, null);
                evP_R = CreateEvent(IntPtr.Zero, false, false, null);
                evP_P = CreateEvent(IntPtr.Zero, false, false, null);

                // 5) 4K Flip-Discard SwapChain with Frame Latency Waitable Object + Tearing on qPresent
                var scd = new DXGI_SWAP_CHAIN_DESC1
                {
                    Width = OutW, Height = OutH, Format = FMT_RGBA8, Stereo = 0,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    BufferUsage = 0x20 /*DXGI_USAGE_RENDER_TARGET_OUTPUT*/,
                    BufferCount = SwapCount,
                    Scaling = 0 /*DXGI_SCALING_STRETCH*/,
                    SwapEffect = 4 /*DXGI_SWAP_EFFECT_FLIP_DISCARD*/,
                    AlphaMode = 0,
                    Flags = 0x40u /*FRAME_LATENCY_WAITABLE_OBJECT*/ | (allowTearing ? 0x800u /*ALLOW_TEARING*/ : 0u)
                };
                Ck(V<CreateSwapForHwndDel>(fac4, 15)(fac4, qPresent, hwnd, ref scd, IntPtr.Zero, IntPtr.Zero, out swapChain1), "CreateSwapChainForHwnd");
                Ck(V<MakeWinAssocDel>(fac4, 8)(fac4, hwnd, 2 /*DXGI_MWA_NO_ALT_ENTER*/), "MakeWindowAssociation");
                Guid iidSc3 = IID_IDXGISwapChain3;
                Ck(V<QueryInterfaceDel>(swapChain1, 0)(swapChain1, ref iidSc3, out swapChain3), "QI IDXGISwapChain3");
                Ck(V<SetMaxLatencyDel>(swapChain3, 31)(swapChain3, 2), "SetMaximumFrameLatency");
                waitableObj = V<GetWaitableDel>(swapChain3, 33)(swapChain3);
                if (waitableObj == IntPtr.Zero) throw new Exception("GetFrameLatencyWaitableObject returned null");

                Guid iidRes = IID_ID3D12Resource;
                for (int i = 0; i < SwapCount; i++)
                {
                    Ck(V<GetBufferDel>(swapChain3, 9)(swapChain3, (uint)i, ref iidRes, out bb[i]), "SwapChainGetBuffer" + i);
                    V<SetNameDel>(bb[i], 6)(bb[i], "SwapBB" + i);
                    Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_DIRECT, ref iidA, out allocP[i]), "CreatePresentAlloc" + i);
                    Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_DIRECT, allocP[i], IntPtr.Zero, ref iidL, out listP[i]), "CreatePresentList" + i);
                    Ck(V<Hr0Del>(listP[i], 9)(listP[i]), "ClosePresentList" + i);
                }

                // 6) Ring resources + command lists + immutable SRV/UAV descriptor heap (8 descriptors per ring slot)
                Guid iidHeap = IID_ID3D12DescriptorHeap;
                var hd = new D3D12_DESCRIPTOR_HEAP_DESC { Type = 0, NumDescriptors = (uint)(RingSize * 8), Flags = 1 };
                Ck(V<CreateHeapDel>(dev, 14)(dev, ref hd, ref iidHeap, out descHeap), "CreateDescHeap");
                uint inc = V<GetIncDel>(dev, 15)(dev, 0);
                D3D12_CPU_DESCRIPTOR_HANDLE cpuBase; V<GetCpuHandleDel>(descHeap, 9)(descHeap, out cpuBase);
                ulong gpuBase; V<GetGpuHandleDel>(descHeap, 10)(descHeap, out gpuBase);

                for (int i = 0; i < RingSize; i++)
                {
                    render1440[i] = CreateTex2D(dev, RenderW, RenderH, FMT_RGBA8, FLAG_UAV, STATE_UAV, "Render1440_" + i);
                    real4K[i]     = CreateTex2D(dev, OutW, OutH, FMT_RGBA8, FLAG_UAV | FLAG_SIMUL, STATE_READ_SHARED, "Real4K_" + i);
                    flow18[i]     = CreateTex2D(dev, FlowW, FlowH, FMT_RG16F, FLAG_UAV, STATE_UAV, "Flow18_" + i);
                    interp4K[i]   = CreateTex2D(dev, OutW, OutH, FMT_RGBA8, FLAG_UAV | FLAG_SIMUL, STATE_COPY_SOURCE, "Interp4K_" + i);

                    int b = i * 8;
                    V<ViewDel>(dev, 18)(dev, render1440[i], IntPtr.Zero, At(cpuBase, inc, b + 0));
                    V<UavViewDel>(dev, 19)(dev, render1440[i], IntPtr.Zero, IntPtr.Zero, At(cpuBase, inc, b + 1));
                    V<ViewDel>(dev, 18)(dev, real4K[i], IntPtr.Zero, At(cpuBase, inc, b + 2));
                    V<UavViewDel>(dev, 19)(dev, real4K[i], IntPtr.Zero, IntPtr.Zero, At(cpuBase, inc, b + 3));
                    V<ViewDel>(dev, 18)(dev, flow18[i], IntPtr.Zero, At(cpuBase, inc, b + 4));
                    V<UavViewDel>(dev, 19)(dev, flow18[i], IntPtr.Zero, IntPtr.Zero, At(cpuBase, inc, b + 5));
                    V<ViewDel>(dev, 18)(dev, interp4K[i], IntPtr.Zero, At(cpuBase, inc, b + 6));
                    V<UavViewDel>(dev, 19)(dev, interp4K[i], IntPtr.Zero, IntPtr.Zero, At(cpuBase, inc, b + 7));

                    Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_DIRECT, ref iidA, out allocR[i]), "CreateRenderAlloc" + i);
                    Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_DIRECT, allocR[i], IntPtr.Zero, ref iidL, out listR[i]), "CreateRenderList" + i);
                    Ck(V<Hr0Del>(listR[i], 9)(listR[i]), "CloseRenderList" + i);

                    Ck(V<CreateAllocDel>(dev, 9)(dev, QUEUE_COMPUTE, ref iidA, out allocO[i]), "CreateOpticalAlloc" + i);
                    Ck(V<CreateListDel>(dev, 12)(dev, 0, QUEUE_COMPUTE, allocO[i], IntPtr.Zero, ref iidL, out listO[i]), "CreateOpticalList" + i);
                    Ck(V<Hr0Del>(listO[i], 9)(listO[i]), "CloseOpticalList" + i);
                }

                // 7) Shared compute root signature + 4 CS PSOs
                rootSig    = CreateRootSignature(dev);
                psoRender  = CreateCsPso(dev, rootSig, FrameGenDxc.CompileCs(Render1440Hlsl, "CSRender1440"));
                psoUpscale = CreateCsPso(dev, rootSig, FrameGenDxc.CompileCs(Upscale4KHlsl, "CSUpscale4K"));
                psoFlow    = CreateCsPso(dev, rootSig, FrameGenDxc.CompileCs(OpticalFlowHlsl, "CSOpticalFlow"));
                psoInterp  = CreateCsPso(dev, rootSig, FrameGenDxc.CompileCs(Interpolate4KHlsl, "CSInterpolate4K"));

                Console.WriteLine(string.Format("FrameGen running on {0} | 4K ({1}x{2} win) flip-discard tearing={3} | target ~{4:F0} real fps (~{5:F0} paced out){6}",
                    adapterDesc, monW, monH, allowTearing ? "ON" : "OFF", targetRenderFps, targetRenderFps * 2.0, debugLayer ? " | DebugLayer ON" : ""));

                Process parent = null;
                if (parentPid != 0) { try { parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { return 0; } }

                var sw = Stopwatch.StartNew();
                var heapArr = new[] { descHeap };
                Func<int, int, ulong> gpuAt = (slotIdx, sub) => gpuBase + (ulong)(slotIdx * 8 + sub) * inc;

                // ---- Worker Thread 1: Render (~100 fps 1440p -> 4K upscale) + HIGH-priority COMPUTE Optical Flow + Interp ----
                var renderThread = new Thread(() =>
                {
                    ulong fvR = 0, fvO = 0;
                    long prod = 0;
                    uint[] c = new uint[8];
                    double lastStartMs = sw.Elapsed.TotalMilliseconds;
                    try
                    {
                        while (Volatile.Read(ref stopFlag) == 0)
                        {
                            // Keep at least 2 slots between producer and consumer so real4K[prev] is never overwritten
                            while (prod - Volatile.Read(ref consumedIdx) > RingSize - 2)
                            {
                                if (Volatile.Read(ref stopFlag) != 0) return;
                                Thread.Sleep(1);
                            }

                            int s = (int)(prod % RingSize);
                            int prev = (s + RingSize - 1) % RingSize;

                            // Ensure slot s is idle on ALL 3 queues before writing
                            int fh; string fw;
                            if (!WaitFence(dev, fRender,  evR,   slotReuseFvR[s],  out fh, out fw)) { recordErr(fh, "Render:" + fw); return; }
                            if (!WaitFence(dev, fOptical, evO,   slotReuseFvO[s],  out fh, out fw)) { recordErr(fh, "Optical:" + fw); return; }
                            if (!WaitFence(dev, fPresent, evP_R, slotPresentFv[s], out fh, out fw)) { recordErr(fh, "PresentReuse:" + fw); return; }

                            double nowMs = sw.Elapsed.TotalMilliseconds;
                            double intervalMs = prod == 0 ? targetRenderMs : Math.Max(4.0, Math.Min(25.0, nowMs - lastStartMs));
                            lastStartMs = nowMs;

                            // A) qRender (DIRECT): 1440p scene -> 4K temporal upscale with real4K[prev] history
                            int hr = V<Hr0Del>(allocR[s], 8)(allocR[s]); if (hr < 0) { recordErr(hr, "AllocRReset"); return; }
                            IntPtr lr = listR[s];
                            hr = V<ListResetDel>(lr, 10)(lr, allocR[s], IntPtr.Zero); if (hr < 0) { recordErr(hr, "ListRReset"); return; }
                            V<SetHeapsDel>(lr, 28)(lr, 1, heapArr);
                            V<SetRootSigDel>(lr, 29)(lr, rootSig);

                            // Pass 1: 1440p render
                            V<SetPsoDel>(lr, 25)(lr, psoRender);
                            c[0] = (uint)prod; c[1] = RenderW; c[2] = RenderH; c[3] = RenderW; c[4] = RenderH;
                            SetConsts(lr, c);
                            V<SetTableDel>(lr, 31)(lr, 4, gpuAt(s, 1)); // u0 = render1440[s]
                            V<DispatchDel>(lr, 14)(lr, (RenderW + 7) / 8, (RenderH + 7) / 8, 1);

                            // Pass 2: 1440p -> 4K upscale + history
                            Transition(lr, render1440[s], STATE_UAV, STATE_NPSR);
                            Transition(lr, real4K[s], STATE_READ_SHARED, STATE_UAV);
                            V<SetPsoDel>(lr, 25)(lr, psoUpscale);
                            c[1] = OutW; c[2] = OutH; c[3] = RenderW; c[4] = RenderH;
                            SetConsts(lr, c);
                            V<SetTableDel>(lr, 31)(lr, 1, gpuAt(s, 0));    // t0 = render1440[s]
                            V<SetTableDel>(lr, 31)(lr, 2, gpuAt(prev, 2)); // t1 = real4K[prev]
                            V<SetTableDel>(lr, 31)(lr, 4, gpuAt(s, 3));    // u0 = real4K[s]
                            V<DispatchDel>(lr, 14)(lr, (OutW + 7) / 8, (OutH + 7) / 8, 1);

                            Transition(lr, render1440[s], STATE_NPSR, STATE_UAV);
                            Transition(lr, real4K[s], STATE_UAV, STATE_READ_SHARED);
                            hr = V<Hr0Del>(lr, 9)(lr); if (hr < 0) { recordErr(hr, "ListRClose"); return; }
                            V<ExecDel>(qRender, 10)(qRender, 1, new[] { lr });
                            fvR++;
                            hr = V<SignalDel>(qRender, 14)(qRender, fRender, fvR); if (hr < 0) { recordErr(hr, "RenderSignal"); return; }
                            slotReuseFvR[s] = fvR;
                            slotReuseFvR[prev] = fvR;
                            lastFvR = fvR;

                            // B) qOptical (HIGH priority COMPUTE): wait fRender, 1/8-res optical flow + 4K interpolation
                            hr = V<QueueWaitDel>(qOptical, 15)(qOptical, fRender, fvR); if (hr < 0) { recordErr(hr, "OpticalWaitRender"); return; }
                            hr = V<Hr0Del>(allocO[s], 8)(allocO[s]); if (hr < 0) { recordErr(hr, "AllocOReset"); return; }
                            IntPtr lo = listO[s];
                            hr = V<ListResetDel>(lo, 10)(lo, allocO[s], IntPtr.Zero); if (hr < 0) { recordErr(hr, "ListOReset"); return; }
                            V<SetHeapsDel>(lo, 28)(lo, 1, heapArr);
                            V<SetRootSigDel>(lo, 29)(lo, rootSig);

                            // Pass 3: 1/8-res (480x270) block-matching optical flow
                            V<SetPsoDel>(lo, 25)(lo, psoFlow);
                            c[1] = FlowW; c[2] = FlowH; c[3] = OutW; c[4] = OutH;
                            SetConsts(lo, c);
                            V<SetTableDel>(lo, 31)(lo, 1, gpuAt(prev, 2)); // t0 = real4K[prev]
                            V<SetTableDel>(lo, 31)(lo, 2, gpuAt(s, 2));    // t1 = real4K[s]
                            V<SetTableDel>(lo, 31)(lo, 4, gpuAt(s, 5));    // u0 = flow18[s]
                            V<DispatchDel>(lo, 14)(lo, (FlowW + 7) / 8, (FlowH + 7) / 8, 1);

                            // Pass 4: 4K motion-compensated interpolated frame
                            Transition(lo, flow18[s], STATE_UAV, STATE_NPSR);
                            Transition(lo, interp4K[s], STATE_COPY_SOURCE, STATE_UAV);
                            V<SetPsoDel>(lo, 25)(lo, psoInterp);
                            c[1] = OutW; c[2] = OutH; c[3] = FlowW; c[4] = FlowH;
                            SetConsts(lo, c);
                            V<SetTableDel>(lo, 31)(lo, 1, gpuAt(prev, 2)); // t0 = real4K[prev]
                            V<SetTableDel>(lo, 31)(lo, 2, gpuAt(s, 2));    // t1 = real4K[s]
                            V<SetTableDel>(lo, 31)(lo, 3, gpuAt(s, 4));    // t2 = flow18[s]
                            V<SetTableDel>(lo, 31)(lo, 4, gpuAt(s, 7));    // u0 = interp4K[s]
                            V<DispatchDel>(lo, 14)(lo, (OutW + 7) / 8, (OutH + 7) / 8, 1);

                            Transition(lo, flow18[s], STATE_NPSR, STATE_UAV);
                            Transition(lo, interp4K[s], STATE_UAV, STATE_COPY_SOURCE);
                            hr = V<Hr0Del>(lo, 9)(lo); if (hr < 0) { recordErr(hr, "ListOClose"); return; }
                            V<ExecDel>(qOptical, 10)(qOptical, 1, new[] { lo });
                            fvO++;
                            hr = V<SignalDel>(qOptical, 14)(qOptical, fOptical, fvO); if (hr < 0) { recordErr(hr, "OpticalSignal"); return; }
                            slotReuseFvO[s] = fvO;
                            slotReuseFvO[prev] = fvO;
                            lastFvO = fvO;

                            // Publish slot to Present thread (fences only!)
                            slotRenderFv[s]   = fvR;
                            slotOpticalFv[s]  = fvO;
                            slotIntervalMs[s] = intervalMs;
                            Volatile.Write(ref producedIdx, prod);
                            Interlocked.Increment(ref renderedFrames);
                            prod++;

                            // Pace render thread to ~80-120 fps (~targetRenderMs)
                            double targetEnd = lastStartMs + targetRenderMs;
                            double rem = targetEnd - sw.Elapsed.TotalMilliseconds;
                            if (rem > 2.0) Thread.Sleep((int)(rem - 1.5));
                            while (sw.Elapsed.TotalMilliseconds < targetEnd && Volatile.Read(ref stopFlag) == 0) Thread.SpinWait(64);
                        }
                    }
                    catch (Exception ex) { recordErr(Marshal.GetHRForException(ex), "RenderThread:" + ex.Message); }
                }) { IsBackground = true, Name = "FgRenderThread" };

                // ---- Worker Thread 2: Present thread (alternates interp + real frames with even pacing + waitable object) ----
                var presentThread = new Thread(() =>
                {
                    ulong fvP = 0;
                    long cons = 0;
                    uint presentFlags = allowTearing ? 0x200u /*DXGI_PRESENT_ALLOW_TEARING*/ : 0u;
                    try
                    {
                        while (Volatile.Read(ref stopFlag) == 0)
                        {
                            while (cons > Volatile.Read(ref producedIdx))
                            {
                                if (Volatile.Read(ref stopFlag) != 0) return;
                                Thread.Sleep(1);
                            }

                            int s = (int)(cons % RingSize);
                            ulong rFv = slotRenderFv[s];
                            ulong oFv = slotOpticalFv[s];
                            double halfMs = Math.Max(2.5, Math.Min(7.5, slotIntervalMs[s] * 0.5));

                            // 1) Present INTERPOLATED frame first (GPU-synced via fOptical)
                            int fh; string fw;
                            double tInterpStart = sw.Elapsed.TotalMilliseconds;
                            if (!PresentOne(dev, swapChain3, waitableObj, qPresent, fPresent, evP_P, bb, allocP, listP, bbFv,
                                fOptical, oFv, interp4K[s], presentFlags, ref fvP, out fh, out fw))
                            { recordErr(fh, "PresentInterp:" + fw); return; }
                            Interlocked.Increment(ref presentedInterp);
                            lastFvP = fvP;

                            // Even-pace half-frame gap between interpolated and real present
                            double tRealTarget = tInterpStart + halfMs;
                            double rem = tRealTarget - sw.Elapsed.TotalMilliseconds;
                            if (rem > 2.0) Thread.Sleep((int)(rem - 1.5));
                            while (sw.Elapsed.TotalMilliseconds < tRealTarget && Volatile.Read(ref stopFlag) == 0) Thread.SpinWait(64);
                            if (Volatile.Read(ref stopFlag) != 0) { slotPresentFv[s] = fvP; Volatile.Write(ref consumedIdx, cons); return; }

                            // 2) Present REAL frame second (GPU-synced via fRender)
                            if (!PresentOne(dev, swapChain3, waitableObj, qPresent, fPresent, evP_P, bb, allocP, listP, bbFv,
                                fRender, rFv, real4K[s], presentFlags, ref fvP, out fh, out fw))
                            { recordErr(fh, "PresentReal:" + fw); return; }
                            Interlocked.Increment(ref presentedReal);
                            lastFvP = fvP;

                            slotPresentFv[s] = fvP;
                            Volatile.Write(ref consumedIdx, cons);
                            cons++;
                        }
                    }
                    catch (Exception ex) { recordErr(Marshal.GetHRForException(ex), "PresentThread:" + ex.Message); }
                }) { IsBackground = true, Name = "FgPresentThread" };

                renderThread.Start();
                presentThread.Start();

                // Main thread pumps Win32 window messages & monitors timer / parent / worker errors
                double lastLog = 0;
                while (sw.Elapsed.TotalSeconds < seconds && Volatile.Read(ref stopFlag) == 0 && (parent == null || !parent.HasExited))
                {
                    MSG msg;
                    while (PeekMessageW(out msg, IntPtr.Zero, 0, 0, 1 /*PM_REMOVE*/))
                    {
                        TranslateMessage(ref msg);
                        DispatchMessageW(ref msg);
                    }
                    if (sw.Elapsed.TotalSeconds - lastLog >= 10.0)
                    {
                        lastLog = sw.Elapsed.TotalSeconds;
                        long rf = Interlocked.Read(ref renderedFrames);
                        long pi = Interlocked.Read(ref presentedInterp);
                        long pr = Interlocked.Read(ref presentedReal);
                        Console.WriteLine(string.Format("FrameGen [{0,4:F0}s] real {1} ({2:F1} fps) | presented {3} interp + {4} real ({5:F1} Hz)",
                            lastLog, rf, rf / lastLog, pi, pr, (pi + pr) / lastLog));
                    }
                    Thread.Sleep(10);
                }

                Volatile.Write(ref stopFlag, 1);
                renderThread.Join(5000);
                presentThread.Join(5000);

                // Drain all 3 queues cleanly if no failure yet
                int failHr = workerFailHr; string failWhere = workerFailWhere;
                if (failHr == 0) WaitFence(dev, fRender,  evR,   lastFvR, out failHr, out failWhere);
                if (failHr == 0) WaitFence(dev, fOptical, evO,   lastFvO, out failHr, out failWhere);
                if (failHr == 0) WaitFence(dev, fPresent, evP_P, lastFvP, out failHr, out failWhere);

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

                double tot = Math.Max(0.001, sw.Elapsed.TotalSeconds);
                long rfEnd = Interlocked.Read(ref renderedFrames);
                long piEnd = Interlocked.Read(ref presentedInterp);
                long prEnd = Interlocked.Read(ref presentedReal);
                Console.WriteLine(string.Format("FrameGen RESULT: {0} ({1} real [{2:F1} fps], {3} interp + {4} real presented [{5:F1} Hz])",
                    verdict, rfEnd, rfEnd / tot, piEnd, prEnd, (piEnd + prEnd) / tot));
                if (dbgLog.Length > 0) Console.WriteLine(dbgLog);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && (exitCode != 0 || debugLayer))
                {
                    string rep = Path.Combine(dir, string.Format("framegen_{0:yyyyMMdd_HHmmss}_report.txt", DateTime.Now));
                    File.WriteAllText(rep, "Verdict: " + verdict + Environment.NewLine + "Rendered: " + rfEnd + Environment.NewLine + "Presented: " + (piEnd + prEnd) + Environment.NewLine + dbgLog, Encoding.UTF8);
                }
                return exitCode;
            }
            catch (Exception ex)
            {
                int rem = dev != IntPtr.Zero ? V<GetRemovedDel>(dev, 37)(dev) : 0;
                Console.WriteLine("FrameGen FAILED: " + ex.Message + (rem != 0 ? " (DeviceRemoved 0x" + rem.ToString("X8") + ")" : ""));
                return (rem != 0 && rem != DXGI_ERROR_INVALID_CALL) ? 2 : 1;
            }
            finally
            {
                if (waitableObj != IntPtr.Zero) CloseHandle(waitableObj);
                if (evR != IntPtr.Zero) CloseHandle(evR);
                if (evO != IntPtr.Zero) CloseHandle(evO);
                if (evP_R != IntPtr.Zero) CloseHandle(evP_R);
                if (evP_P != IntPtr.Zero) CloseHandle(evP_P);
                if (dev != IntPtr.Zero && V<GetRemovedDel>(dev, 37)(dev) == 0)
                {
                    Free(ref psoInterp); Free(ref psoFlow); Free(ref psoUpscale); Free(ref psoRender); Free(ref rootSig);
                    for (int i = 0; i < RingSize; i++)
                    {
                        Free(ref listO[i]); Free(ref allocO[i]); Free(ref listR[i]); Free(ref allocR[i]);
                        Free(ref interp4K[i]); Free(ref flow18[i]); Free(ref real4K[i]); Free(ref render1440[i]);
                    }
                    for (int i = 0; i < SwapCount; i++) { Free(ref listP[i]); Free(ref allocP[i]); Free(ref bb[i]); }
                    Free(ref swapChain3); Free(ref swapChain1);
                    Free(ref descHeap);
                    Free(ref fPresent); Free(ref fOptical); Free(ref fRender);
                    Free(ref qPresent); Free(ref qOptical); Free(ref qRender);
                    Free(ref dev); Free(ref adapter); Free(ref fac5); Free(ref fac4);
                }
                if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
                if (clsReg) UnregisterClassW(clsName, hInst);
            }
        }

        private static bool PresentOne(IntPtr dev, IntPtr sc3, IntPtr waitable, IntPtr qPresent, IntPtr fPresent, IntPtr evP,
            IntPtr[] bb, IntPtr[] allocP, IntPtr[] listP, ulong[] bbFv,
            IntPtr waitFence, ulong waitVal, IntPtr srcTex, uint presentFlags, ref ulong fvP, out int failHr, out string where)
        {
            failHr = 0; where = "";
            uint wr = WaitForSingleObject(waitable, 5000);
            if (wr != 0)
            {
                int rem = V<GetRemovedDel>(dev, 37)(dev);
                failHr = rem != 0 ? rem : unchecked((int)0x800705B4);
                where = rem != 0 ? "Waitable(DeviceRemoved)" : "Waitable(TimedOut)";
                return false;
            }
            int hr = V<QueueWaitDel>(qPresent, 15)(qPresent, waitFence, waitVal);
            if (hr < 0) { failHr = hr; where = "QueueWait"; return false; }

            uint idx = V<GetCurrBbIdxDel>(sc3, 36)(sc3);
            if (!WaitFence(dev, fPresent, evP, bbFv[idx], out failHr, out where)) return false;

            hr = V<Hr0Del>(allocP[idx], 8)(allocP[idx]); if (hr < 0) { failHr = hr; where = "AllocPReset"; return false; }
            IntPtr lp = listP[idx];
            hr = V<ListResetDel>(lp, 10)(lp, allocP[idx], IntPtr.Zero); if (hr < 0) { failHr = hr; where = "ListPReset"; return false; }
            Transition(lp, bb[idx], STATE_PRESENT, STATE_COPY_DEST);
            V<CopyResDel>(lp, 17)(lp, bb[idx], srcTex);
            Transition(lp, bb[idx], STATE_COPY_DEST, STATE_PRESENT);
            hr = V<Hr0Del>(lp, 9)(lp); if (hr < 0) { failHr = hr; where = "ListPClose"; return false; }

            V<ExecDel>(qPresent, 10)(qPresent, 1, new[] { lp });
            hr = V<PresentDel>(sc3, 8)(sc3, 0, presentFlags);
            if (hr < 0) { failHr = hr; where = "SwapChainPresent"; return false; }
            fvP++;
            hr = V<SignalDel>(qPresent, 14)(qPresent, fPresent, fvP);
            if (hr < 0) { failHr = hr; where = "PresentSignal"; return false; }
            bbFv[idx] = fvP;
            return true;
        }

        private static void SetConsts(IntPtr l, uint[] c)
        {
            GCHandle h = GCHandle.Alloc(c, GCHandleType.Pinned);
            try { V<SetConstsDel>(l, 35)(l, 0, (uint)c.Length, h.AddrOfPinnedObject(), 0); }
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
                IntPtr ranges = IntPtr.Add(m, 256), samp = IntPtr.Add(m, 360);
                Ints(ranges, 0,  0 /*SRV*/, 1, 0, 0, 0); // t0
                Ints(ranges, 20, 0 /*SRV*/, 1, 1, 0, 0); // t1
                Ints(ranges, 40, 0 /*SRV*/, 1, 2, 0, 0); // t2
                Ints(ranges, 60, 1 /*UAV*/, 1, 0, 0, 0); // u0
                Ints(m, 0,   1); Ints(m, 8,  0, 0, 8);                                                // p0: 8 constants b0
                Ints(m, 32,  0); Ints(m, 40, 1); Marshal.WriteIntPtr(m, 48,  ranges);                 // p1: SRV t0
                Ints(m, 64,  0); Ints(m, 72, 1); Marshal.WriteIntPtr(m, 80,  IntPtr.Add(ranges, 20)); // p2: SRV t1
                Ints(m, 96,  0); Ints(m, 104, 1); Marshal.WriteIntPtr(m, 112, IntPtr.Add(ranges, 40)); // p3: SRV t2
                Ints(m, 128, 0); Ints(m, 136, 1); Marshal.WriteIntPtr(m, 144, IntPtr.Add(ranges, 60)); // p4: UAV u0
                const int maxLod = 0x7F7FFFFF;
                Ints(samp, 0, 0x15 /*MIN_MAG_MIP_LINEAR*/, 3, 3, 3, 0, 1, 1, 0, 0, maxLod, 0, 0, 0);
                var rs = new D3D12_ROOT_SIGNATURE_DESC { NumParameters = 5, pParameters = m, NumStaticSamplers = 1, pStaticSamplers = samp };
                int hr = D3D12SerializeRootSignature(ref rs, 1, out sig, out err);
                if (hr < 0) throw new Exception("SerializeRS: " + (err != IntPtr.Zero ? Marshal.PtrToStringAnsi(V<BlobPtrDel>(err, 3)(err)) : hr.ToString("X8")));
                Guid iid = IID_ID3D12RootSignature; IntPtr rootSig;
                Ck(V<CreateRootSigDel>(dev, 16)(dev, 0, V<BlobPtrDel>(sig, 3)(sig), V<BlobSizeDel>(sig, 4)(sig), ref iid, out rootSig), "CreateRootSignature");
                return rootSig;
            }
            finally { Marshal.FreeHGlobal(m); Free(ref sig); Free(ref err); }
        }

        private static IntPtr CreateTex2D(IntPtr dev, uint w, uint h, uint fmt, int flags, int state, string name)
        {
            var hp = new D3D12_HEAP_PROPERTIES { Type = HEAP_DEFAULT, CreationNodeMask = 1, VisibleNodeMask = 1 };
            var rd = new D3D12_RESOURCE_DESC { Dimension = RES_DIM_TEX2D, Width = w, Height = h, DepthOrArraySize = 1, MipLevels = 1, Format = fmt, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Flags = flags };
            Guid iid = IID_ID3D12Resource; IntPtr res;
            Ck(V<CreateResDel>(dev, 27)(dev, ref hp, 0, ref rd, state, IntPtr.Zero, ref iid, out res), "CreateTex2D " + name);
            V<SetNameDel>(res, 6)(res, name);
            return res;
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
