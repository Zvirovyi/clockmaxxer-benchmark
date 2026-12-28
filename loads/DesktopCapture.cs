using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.RegularExpressions;
using System.Threading;

namespace GpuTdrBenchCapture
{
    // Side load that behaves like OBS/Discord screen sharing: duplicates the live primary monitor, converts BGRA to NV12 with the
    // GPU video processor and encodes it at 60 fps with the hardware encoder. Exit codes: 0 ok, 1 error, 2 GPU device removed.
    // PRIVACY: the recording shows the user's screen. Every file is opened delete-on-close, so Windows removes it when the handle
    // closes, also if this process crashes or is killed. Nothing is sent anywhere.
    public static class DesktopCapture
    {
        [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IntPtr t);
        [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IntPtr s);
        [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out IntPtr a, int n);
        [DllImport("mfplat.dll")] private static extern int MFCreateDXGIDeviceManager(out uint token, out IntPtr mgr);
        [DllImport("mfplat.dll")] private static extern int MFCreateDXGISurfaceBuffer(ref Guid iid, IntPtr surface, uint subresource, int bottomUp, out IntPtr buffer);
        [DllImport("mfplat.dll")] private static extern int MFCreateMFByteStreamOnStream([MarshalAs(UnmanagedType.Interface)] IStream stream, out IntPtr byteStream);
        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] private static extern int MFCreateSinkWriterFromURL(string url, IntPtr stream, IntPtr attr, out IntPtr w);
        [DllImport("d3d11.dll")] private static extern int D3D11CreateDevice(IntPtr adapter, int type, IntPtr sw, uint flags, IntPtr levels, uint n, uint sdk, out IntPtr dev, out int level, out IntPtr ctx);
        [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr f);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWaitableTimerExW(IntPtr sec, string name, uint flags, uint access);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetWaitableTimer(IntPtr h, ref long due, int period, IntPtr cb, IntPtr arg, bool resume);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);

        [StructLayout(LayoutKind.Sequential)] private struct TexDesc { public uint Width, Height, Mips, Array; public int Format; public uint Samples, Quality; public int Usage; public uint Bind, Cpu, Misc; }
        [StructLayout(LayoutKind.Sequential)] private struct FrameInfo { public long LastPresent, LastMouse; public uint Accumulated; public int Coalesced, Masked, PointerX, PointerY, PointerVisible; public uint MetadataSize, PointerShapeSize; }
        [StructLayout(LayoutKind.Sequential)] private struct ContentDesc { public int FrameFormat; public uint InNum, InDen, InW, InH, OutNum, OutDen, OutW, OutH; public int Usage; }
        [StructLayout(LayoutKind.Sequential)] private struct InViewDesc { public uint FourCC; public int Dimension; public uint Mip, Slice; }
        [StructLayout(LayoutKind.Sequential)] private struct OutViewDesc { public int Dimension; public uint Mip, FirstSlice, SliceCount; }
        [StructLayout(LayoutKind.Sequential)] private struct VpStream { public int Enable; public uint OutputIndex, InputFrame, Past, Future; public IntPtr PastSurfaces, Input, FutureSurfaces, PastRight, InputRight, FutureRight; }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Qi(IntPtr o, ref Guid iid, out IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint Rel(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Hr0(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void Void0(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetU32(IntPtr o, ref Guid k, out int v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetStr(IntPtr o, ref Guid k, out IntPtr s, out int len);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetU32(IntPtr o, ref Guid k, int v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetU64(IntPtr o, ref Guid k, long v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetG(IntPtr o, ref Guid k, ref Guid v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetUnk(IntPtr o, ref Guid k, IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int I32(IntPtr o, int v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int I64(IntPtr o, long v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutI32(IntPtr o, out int v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutPtr(IntPtr o, out IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Ptr1(IntPtr o, IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PtrInt(IntPtr o, IntPtr v, uint t);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PtrOut(IntPtr o, IntPtr v, out IntPtr r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumD(IntPtr o, uint i, out IntPtr r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AddStream(IntPtr o, IntPtr type, out int idx);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetIn(IntPtr o, int idx, IntPtr type, IntPtr enc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int IdxPtr(IntPtr o, int idx, IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetSvc(IntPtr o, int idx, ref Guid service, ref Guid iid, out IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MakeTex(IntPtr o, ref TexDesc d, IntPtr init, out IntPtr t);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void TexGetDesc(IntPtr o, out TexDesc d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void Copy2(IntPtr o, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Acquire(IntPtr o, uint ms, out FrameInfo info, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MakeEnum(IntPtr o, ref ContentDesc d, out IntPtr e);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MakeVp(IntPtr o, IntPtr e, uint rate, out IntPtr vp);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MakeInView(IntPtr o, IntPtr tex, IntPtr e, ref InViewDesc d, out IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MakeOutView(IntPtr o, IntPtr tex, IntPtr e, ref OutViewDesc d, out IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CheckFmt(IntPtr o, int format, out uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OutColor(IntPtr o, IntPtr vp, ref uint space);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void InColor(IntPtr o, IntPtr vp, uint stream, ref uint space);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void AutoMode(IntPtr o, IntPtr vp, uint stream, int on);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Blt(IntPtr o, IntPtr vp, IntPtr outView, uint frame, uint streams, ref VpStream s);

        private static T V<T>(IntPtr o, int i) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), i * IntPtr.Size), typeof(T)) as T; }
        private static void Free(ref IntPtr p) { if (p != IntPtr.Zero) { V<Rel>(p, 2)(p); p = IntPtr.Zero; } }
        private static void Ck(int hr, string n) { if (hr < 0) throw new COMException(n + " failed: 0x" + hr.ToString("X8"), hr); }
        private static uint Refs(IntPtr p) { V<Rel>(p, 1)(p); return V<Rel>(p, 2)(p); }

        private static Guid MAJOR = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), SUB = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"), BITRATE = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e"),
            INTERLACE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd"), SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d"), RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0"), PAR = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6"),
            VIDEO = new Guid("73646976-0000-0010-8000-00AA00389B71"), HEVC = new Guid("43564548-0000-0010-8000-00AA00389B71"), H264 = new Guid("34363248-0000-0010-8000-00AA00389B71"), NV12 = new Guid("3231564E-0000-0010-8000-00AA00389B71"),
            HWX = new Guid("a634a91c-822b-41b9-a494-4de4643612b0"), NOTHROTTLE = new Guid("08b845d8-2b74-4afe-9d53-be16d2d5ae4f"), D3DMGR = new Guid("ec822da2-e1e9-4b29-a0d8-563c719f5269"),
            CONTAINER = new Guid("150ff23f-4abc-478b-ac4f-e1916fba1cca"), MP4 = new Guid("dc6cd05d-b9d0-40ef-bd35-fa622c1ab28a"),
            MFT_HWURL = new Guid("2fb866ac-b078-4942-ab6c-003d05cda674"), MFT_NAME = new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3"), MFT_ASYNC = new Guid("f81a699a-649a-497d-8c73-29f8fed6ad7a");
        private static Guid IID_Factory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"), IID_Output1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc"), IID_Multithread = new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0"),
            IID_Tex2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"), IID_VideoDevice = new Guid("10EC4D5B-975A-4689-B9E4-D0AAC30FE333"), IID_VideoContext = new Guid("61F21C45-3C0E-4a74-9CEA-67100D9AD5E4"),
            IID_Transform = new Guid("bf94c121-5b05-4e6f-8000-ba598961414d");

        private const int WAIT_TIMEOUT = unchecked((int)0x887A0027), ACCESS_LOST = unchecked((int)0x887A0026), INVALID_CALL = unchecked((int)0x887A0001), UNSUPPORTED = unchecked((int)0x887A0004),
            NOT_AVAILABLE = unchecked((int)0x887A0022), MODE_CHANGE = unchecked((int)0x887A0025), SESSION_GONE = unchecked((int)0x887A0028), ACCESS_DENIED = unchecked((int)0x80070005);
        private const int Fps = 60, MaxW = 3840, MaxH = 2160, FileFrames = Fps * 10, FmtNv12 = 103, FmtBgra8 = 87;
        private const int MaxFailures = 120, RetryMs = 250, MaxReopens = 300; // about 30 s of failed attempts in a row, or 300 losses in total
        private const double StallSeconds = 20;

        private static IntPtr _dev, _ctx, _vdev, _vctx, _mgr, _timer;
        private static long _luid; private static string _adapterName = "";
        private static IntPtr _dup; private static int _failures, _reopens; private static bool _everOpen; private static double _nextTry;
        // Desktop copies are only used by our own immediate context, which runs copy and conversion in order, so 4 are enough.
        // NV12 textures are shared with the encoder. A slot is reused only when the texture's COM reference count is back at the value
        // measured before its first use: we drop our sample and buffer right after WriteSample, and sample -> buffer -> texture hold
        // references, so a higher count means that Media Foundation or the encoder still has it. The oldest slot is tried first.
        private static IntPtr[] _bgra = new IntPtr[4], _inViews = new IntPtr[4], _nv12 = new IntPtr[16], _outViews = new IntPtr[16];
        private static uint[] _baseRefs = new uint[16];
        private static IntPtr _vpEnum, _vp; private static TexDesc _src; private static int _w, _h, _lastBgra, _nextNv12; private static bool _haveFrame;
        private static IntPtr _writer, _byteStream; private static TempStream _file; private static int _stream, _fileNo; private static long _fileStart, _inFile; private static string _dir;
        private static Guid _codec = HEVC; private static string _codecName = "HEVC", _described = ""; private static bool _hardware;
        private static long _captured, _sent, _doneBefore, _encoded, _repeated, _skipped; private static volatile bool _stop, _statsOk;
        private static volatile string _phase = "setup"; private static string _error = ""; private static int _hr;
        private static readonly object _errLock = new object(); private static readonly Stopwatch _clock = Stopwatch.StartNew();

        private static bool IsRemoved(int hr) { uint u = unchecked((uint)hr); return u == 0x887A0005 || u == 0x887A0006 || u == 0x887A0007 || u == 0x887A0020; }
        private static bool IsLost(int hr) { return hr == ACCESS_LOST || hr == MODE_CHANGE || hr == SESSION_GONE || hr == NOT_AVAILABLE || hr == ACCESS_DENIED; }

        private static void Wait(double ms)
        {
            if (ms <= 0) return;
            long due = -(long)(ms * 10000);
            if (_timer != IntPtr.Zero && due < 0 && SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) WaitForSingleObject(_timer, 1000); else Thread.Sleep(Math.Max(1, (int)ms));
        }

        // The output at desktop position 0,0 is the primary one. Returns false when there is none (for example during a mode change).
        private static bool FindPrimary(out IntPtr adapter, out IntPtr output, out long luid, out string name, out bool largest)
        {
            adapter = IntPtr.Zero; output = IntPtr.Zero; luid = 0; name = ""; largest = false; long mem = 0, max = 0;
            IntPtr f, d = IntPtr.Zero; Ck(CreateDXGIFactory1(ref IID_Factory1, out f), "CreateDXGIFactory1");
            try
            {
                d = Marshal.AllocHGlobal(320);
                for (uint i = 0; ; i++)
                {
                    IntPtr a; if (V<EnumD>(f, 12)(f, i, out a) < 0) break;               // IDXGIFactory1::EnumAdapters1
                    try
                    {
                        Ck(V<Ptr1>(a, 10)(a, d), "IDXGIAdapter1::GetDesc1");
                        long m = Marshal.ReadInt64(d, 272), id = Marshal.ReadInt64(d, 296); string n = Marshal.PtrToStringUni(d); if (m > max) max = m;
                        for (uint k = 0; output == IntPtr.Zero; k++)
                        {
                            IntPtr o; if (V<EnumD>(a, 7)(a, k, out o) < 0) break;          // IDXGIAdapter::EnumOutputs
                            Ck(V<Ptr1>(o, 7)(o, d), "IDXGIOutput::GetDesc");
                            if (Marshal.ReadInt32(d, 80) != 0 && Marshal.ReadInt32(d, 64) == 0 && Marshal.ReadInt32(d, 68) == 0)
                            { output = o; adapter = a; V<Rel>(a, 1)(a); luid = id; name = n; mem = m; }
                            else Free(ref o);
                        }
                    }
                    finally { Free(ref a); }
                }
            }
            finally { if (d != IntPtr.Zero) Marshal.FreeHGlobal(d); Free(ref f); }
            largest = mem == max; return output != IntPtr.Zero;
        }

        private static void Setup()
        {
            Ck(MFStartup(0x20070, 0), "MFStartup");
            _timer = CreateWaitableTimerExW(IntPtr.Zero, null, 2, 0x1F0003); // high resolution; Thread.Sleep is the fallback
            IntPtr adapter, output, mt; bool largest; int level;
            if (!FindPrimary(out adapter, out output, out _luid, out _adapterName, out largest)) throw new InvalidOperationException("No primary monitor found");
            Free(ref output);
            try { Ck(D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0x800 | 0x20, IntPtr.Zero, 0, 7, out _dev, out level, out _ctx), "D3D11CreateDevice (capture)"); }
            finally { Free(ref adapter); }
            Ck(V<Qi>(_ctx, 0)(_ctx, ref IID_Multithread, out mt), "ID3D10Multithread"); V<I32>(mt, 5)(mt, 1); Free(ref mt);
            Ck(V<Qi>(_dev, 0)(_dev, ref IID_VideoDevice, out _vdev), "ID3D11VideoDevice"); Ck(V<Qi>(_ctx, 0)(_ctx, ref IID_VideoContext, out _vctx), "ID3D11VideoContext");
            uint token; Ck(MFCreateDXGIDeviceManager(out token, out _mgr), "Device manager"); Ck(V<PtrInt>(_mgr, 7)(_mgr, _dev, token), "ResetDevice");
            if (!largest) Console.WriteLine("Capture WARNING: the primary monitor is on " + _adapterName + ", which is not the GPU with the most video memory");
        }

        // ---- Desktop duplication ----
        private static void DuplicationFailed(string why)
        {
            Free(ref _dup); _nextTry = _clock.Elapsed.TotalMilliseconds + RetryMs;
            if (++_failures > MaxFailures) throw new InvalidOperationException("Desktop duplication stayed unavailable after " + MaxFailures + " attempts in a row, last: " + why);
        }

        private static bool OpenDuplication()
        {
            if (_clock.Elapsed.TotalMilliseconds < _nextTry) return false;
            _phase = "DuplicateOutput"; IntPtr adapter, output, o1 = IntPtr.Zero; long luid; string name; bool largest;
            if (!FindPrimary(out adapter, out output, out luid, out name, out largest)) { DuplicationFailed("no primary monitor"); return false; }
            try
            {
                if (luid != _luid) throw new InvalidOperationException("The primary monitor moved to another GPU (" + name + ")");
                Ck(V<Qi>(output, 0)(output, ref IID_Output1, out o1), "IDXGIOutput1");
                int hr = V<PtrOut>(o1, 22)(o1, _dev, out _dup);                            // IDXGIOutput1::DuplicateOutput
                if (IsLost(hr) || hr == UNSUPPORTED) { _dup = IntPtr.Zero; DuplicationFailed("DuplicateOutput 0x" + hr.ToString("X8")); return false; }
                Ck(hr, "DuplicateOutput");
            }
            finally { Free(ref o1); Free(ref output); Free(ref adapter); }
            if (_everOpen && ++_reopens > MaxReopens) throw new InvalidOperationException("Desktop duplication was lost more than " + MaxReopens + " times");
            _everOpen = true; return true;
        }

        // Takes the newest desktop image if there is one. False = nothing new; the caller then repeats the last image.
        private static bool Capture(uint timeoutMs)
        {
            if (_dup == IntPtr.Zero && !OpenDuplication()) return false;
            FrameInfo info; IntPtr res, tex = IntPtr.Zero; bool fresh = false;
            _phase = "AcquireNextFrame"; int hr = V<Acquire>(_dup, 8)(_dup, timeoutMs, out info, out res);
            if (hr == WAIT_TIMEOUT) { _failures = 0; return false; }
            if (IsLost(hr)) { DuplicationFailed("AcquireNextFrame 0x" + hr.ToString("X8")); return false; }
            Ck(hr, "AcquireNextFrame"); _failures = 0; int released = 0;
            try
            {
                Ck(V<Qi>(res, 0)(res, ref IID_Tex2D, out tex), "Desktop texture"); TexDesc d; V<TexGetDesc>(tex, 10)(tex, out d);
                if (_vp == IntPtr.Zero || d.Width != _src.Width || d.Height != _src.Height || d.Format != _src.Format) Configure(d);
                if (info.LastPresent != 0 || !_haveFrame) // 0 = only the mouse pointer moved
                {
                    _phase = "CopyResource"; int slot = (_lastBgra + 1) % _bgra.Length;
                    V<Copy2>(_ctx, 47)(_ctx, _bgra[slot], tex); _lastBgra = slot; _haveFrame = true; fresh = true; // ID3D11DeviceContext::CopyResource(dst, src)
                }
            }
            finally { Free(ref tex); Free(ref res); _phase = "ReleaseFrame"; released = V<Hr0>(_dup, 14)(_dup); }
            if (IsLost(released)) DuplicationFailed("ReleaseFrame 0x" + released.ToString("X8")); else Ck(released, "ReleaseFrame");
            if (fresh) Interlocked.Increment(ref _captured);
            return fresh;
        }

        // ---- GPU conversion ----
        private static IntPtr Tex(int w, int h, int format, uint bind, out int hr)
        {
            var d = new TexDesc { Width = (uint)w, Height = (uint)h, Mips = 1, Array = 1, Format = format, Samples = 1, Bind = bind }; IntPtr t;
            hr = V<MakeTex>(_dev, 5)(_dev, ref d, IntPtr.Zero, out t); return hr < 0 ? IntPtr.Zero : t;
        }

        private static void FreeSurfaces()
        {
            for (int i = 0; i < _inViews.Length; i++) { Free(ref _inViews[i]); Free(ref _bgra[i]); }
            for (int i = 0; i < _outViews.Length; i++) { Free(ref _outViews[i]); Free(ref _nv12[i]); }
            Free(ref _vp); Free(ref _vpEnum); _haveFrame = false;
        }

        // Builds everything that depends on the desktop size and format; runs again after a mode change.
        private static void Configure(TexDesc d)
        {
            CloseWriter(true); FreeSurfaces(); _phase = "video processor setup"; _src = d;
            double scale = Math.Min(1.0, Math.Min((double)MaxW / d.Width, (double)MaxH / d.Height));
            _w = Math.Max(2, (int)(d.Width * scale + 0.001)) & ~1; _h = Math.Max(2, (int)(d.Height * scale + 0.001)) & ~1;
            var c = new ContentDesc { InNum = Fps, InDen = 1, InW = d.Width, InH = d.Height, OutNum = Fps, OutDen = 1, OutW = (uint)_w, OutH = (uint)_h, Usage = 1 }; // progressive, optimal speed
            Ck(V<MakeEnum>(_vdev, 10)(_vdev, ref c, out _vpEnum), "CreateVideoProcessorEnumerator"); uint flags; int hr;
            // DuplicateOutput converts to BGRA8 even for an HDR desktop. Any other format is used only if the video processor accepts it.
            Ck(V<CheckFmt>(_vpEnum, 8)(_vpEnum, d.Format, out flags), "CheckVideoProcessorFormat (desktop)"); if ((flags & 1) == 0) throw new NotSupportedException("The GPU video processor cannot read desktop format " + d.Format + " (DXGI_FORMAT)");
            Ck(V<CheckFmt>(_vpEnum, 8)(_vpEnum, FmtNv12, out flags), "CheckVideoProcessorFormat (NV12)"); if ((flags & 2) == 0) throw new NotSupportedException("The GPU video processor cannot write NV12");
            Ck(V<MakeVp>(_vdev, 4)(_vdev, _vpEnum, 0, out _vp), "CreateVideoProcessor");
            uint rgbFull = 0x20, bt709Studio = 0x14; // bit fields: matrix bit 2 (1 = BT.709), nominal range bits 4-5 (1 = 16-235, 2 = 0-255)
            V<OutColor>(_vctx, 15)(_vctx, _vp, ref bt709Studio); V<InColor>(_vctx, 28)(_vctx, _vp, 0, ref rgbFull); V<AutoMode>(_vctx, 37)(_vctx, _vp, 0, 0);

            for (int i = 0; i < _bgra.Length; i++)
            {
                _bgra[i] = Tex((int)d.Width, (int)d.Height, d.Format, 0x20 | 0x8, out hr); Ck(hr, "Create desktop copy texture"); // render target + shader resource
                var iv = new InViewDesc { Dimension = 1 }; Ck(V<MakeInView>(_vdev, 8)(_vdev, _bgra[i], _vpEnum, ref iv, out _inViews[i]), "CreateVideoProcessorInputView");
            }
            uint bind = 0x20 | 0x400; // render target (needed by the video processor) + video encoder
            for (int i = 0; i < _nv12.Length; i++)
            {
                _nv12[i] = Tex(_w, _h, FmtNv12, bind, out hr);
                if (hr < 0 && i == 0 && !IsRemoved(hr)) { bind = 0x20; _nv12[i] = Tex(_w, _h, FmtNv12, bind, out hr); }
                Ck(hr, "Create NV12 texture");
                var ov = new OutViewDesc { Dimension = 1 }; Ck(V<MakeOutView>(_vdev, 9)(_vdev, _nv12[i], _vpEnum, ref ov, out _outViews[i]), "CreateVideoProcessorOutputView");
                _baseRefs[i] = Refs(_nv12[i]);
            }
            _nextNv12 = 0;
            Console.WriteLine(string.Format("Capture: desktop {0}x{1} {2} on {3} -> NV12 {4}x{5} at {6} fps", d.Width, d.Height, d.Format == FmtBgra8 ? "BGRA8" : "DXGI_FORMAT " + d.Format + " (colours may be wrong)", _adapterName, _w, _h, Fps));
        }

        private static int FreeNv12Slot()
        {
            _phase = "waiting for the encoder to give back an NV12 texture";
            while (!_stop) // bounded by the 20 s progress check in Run
            {
                for (int k = 0; k < _nv12.Length; k++) { int i = (_nextNv12 + k) % _nv12.Length; if (Refs(_nv12[i]) <= _baseRefs[i]) { _nextNv12 = (i + 1) % _nv12.Length; return i; } }
                Wait(1);
            }
            return -1;
        }

        // ---- Encoder ----
        private static IntPtr MType(Guid sub, bool compressed)
        {
            IntPtr t; Ck(MFCreateMediaType(out t), "MFCreateMediaType");
            try
            {
                Ck(V<SetG>(t, 24)(t, ref MAJOR, ref VIDEO), "Major type"); Ck(V<SetG>(t, 24)(t, ref SUB, ref sub), "Subtype"); Ck(V<SetU32>(t, 21)(t, ref INTERLACE, 2), "Interlace mode");
                Ck(V<SetU64>(t, 22)(t, ref SIZE, ((long)_w << 32) | (uint)_h), "Frame size"); Ck(V<SetU64>(t, 22)(t, ref RATE, ((long)Fps << 32) | 1), "Frame rate"); Ck(V<SetU64>(t, 22)(t, ref PAR, (1L << 32) | 1), "Pixel aspect");
                if (compressed) Ck(V<SetU32>(t, 21)(t, ref BITRATE, Math.Max(4000000, (int)((long)_w * _h * Fps * 12 / 100))), "Bitrate"); // about 60 Mbit/s at 4K60
                return t;
            }
            catch { Free(ref t); throw; }
        }

        private static void OpenWriter(long slot)
        {
            _phase = "opening the encoder"; IntPtr a = IntPtr.Zero, o = IntPtr.Zero, i = IntPtr.Zero;
            string path = Path.Combine(_dir, "tdrcapture_" + Process.GetCurrentProcess().Id + "_" + (++_fileNo) + ".mp4");
            try
            {
                _file = new TempStream(path); Ck(MFCreateMFByteStreamOnStream(_file, out _byteStream), "MFCreateMFByteStreamOnStream");
                Ck(MFCreateAttributes(out a, 5), "MFCreateAttributes");
                Ck(V<SetU32>(a, 21)(a, ref HWX, 1), "hardware flag"); Ck(V<SetU32>(a, 21)(a, ref NOTHROTTLE, 1), "throttle flag"); Ck(V<SetUnk>(a, 27)(a, ref D3DMGR, _mgr), "D3D manager"); Ck(V<SetG>(a, 24)(a, ref CONTAINER, ref MP4), "container type");
                Ck(MFCreateSinkWriterFromURL(path, _byteStream, a, out _writer), "Create encoder");
                o = MType(_codec, true); i = MType(NV12, false);
                Ck(V<AddStream>(_writer, 3)(_writer, o, out _stream), "Add encoder stream"); Ck(V<SetIn>(_writer, 4)(_writer, _stream, i, IntPtr.Zero), "Set encoder input"); Ck(V<Hr0>(_writer, 5)(_writer), "Start encoder");
                _fileStart = slot; _inFile = 0;
                if (_described != _codecName) { DescribeEncoder(); _described = _codecName; }
            }
            finally { Free(ref o); Free(ref i); Free(ref a); }
        }

        private static void DescribeEncoder()
        {
            IntPtr mft = IntPtr.Zero, at = IntPtr.Zero; string name = "unknown encoder"; Guid none = Guid.Empty; _hardware = false;
            try
            {
                if (V<GetSvc>(_writer, 12)(_writer, _stream, ref none, ref IID_Transform, out mft) >= 0 && V<OutPtr>(mft, 8)(mft, out at) >= 0) // GetServiceForStream, IMFTransform::GetAttributes
                {
                    int async, len; IntPtr s;
                    if (V<GetU32>(at, 7)(at, ref MFT_ASYNC, out async) >= 0 && async != 0) _hardware = true;                                   // hardware encoders are asynchronous MFTs
                    if (V<GetStr>(at, 13)(at, ref MFT_HWURL, out s, out len) >= 0) { _hardware = true; Marshal.FreeCoTaskMem(s); }
                    if (V<GetStr>(at, 13)(at, ref MFT_NAME, out s, out len) >= 0) { name = Marshal.PtrToStringUni(s, len); Marshal.FreeCoTaskMem(s); }
                }
            }
            finally { Free(ref at); Free(ref mft); }
            Console.WriteLine("Capture encoder: " + _codecName + ", " + name + (_hardware ? " (hardware)" : " (WARNING: could not confirm that this is a hardware encoder)"));
        }

        // finish = false abandons the file after an error. Closing the file always deletes it.
        private static void CloseWriter(bool finish)
        {
            try
            {
                if (finish && _writer != IntPtr.Zero && _inFile > 0) { _phase = "finishing a file (encoder drain)"; Ck(V<Hr0>(_writer, 11)(_writer), "Finish encoding"); _doneBefore += _inFile; Interlocked.Exchange(ref _encoded, _doneBefore); }
            }
            finally { _inFile = 0; Free(ref _writer); Free(ref _byteStream); if (_file != null) { _file.Dispose(); _file = null; } }
        }

        private static void EncodeFrame(long slot)
        {
            if (_writer == IntPtr.Zero) OpenWriter(slot);
            int n = FreeNv12Slot(); if (n < 0) return;
            _phase = "VideoProcessorBlt"; var st = new VpStream { Enable = 1, Input = _inViews[_lastBgra] };
            Ck(V<Blt>(_vctx, 53)(_vctx, _vp, _outViews[n], 0, 1, ref st), "VideoProcessorBlt"); V<Void0>(_ctx, 111)(_ctx); // ID3D11DeviceContext::Flush
            IntPtr buf = IntPtr.Zero, s = IntPtr.Zero;
            try
            {
                int len; Ck(MFCreateDXGISurfaceBuffer(ref IID_Tex2D, _nv12[n], 0, 0, out buf), "MFCreateDXGISurfaceBuffer");
                Ck(V<OutI32>(buf, 7)(buf, out len), "GetMaxLength"); Ck(V<I32>(buf, 6)(buf, len), "SetCurrentLength"); // the length starts at 0 and encoders may reject that
                long t0 = (slot - _fileStart) * 10000000L / Fps, t1 = (slot - _fileStart + 1) * 10000000L / Fps;
                Ck(MFCreateSample(out s), "MFCreateSample"); Ck(V<Ptr1>(s, 42)(s, buf), "AddBuffer"); Ck(V<I64>(s, 36)(s, t0), "SetSampleTime"); Ck(V<I64>(s, 38)(s, t1 - t0), "SetSampleDuration");
                _phase = "WriteSample"; Ck(V<IdxPtr>(_writer, 6)(_writer, _stream, s), "Encode frame");
            }
            finally { Free(ref s); Free(ref buf); }
            _inFile++; Interlocked.Increment(ref _sent);
            if (_inFile % 30 == 0) ReadStatistics();
        }

        private static void ReadStatistics()
        {
            const int size = 112; IntPtr p = Marshal.AllocHGlobal(size); // MF_SINK_WRITER_STATISTICS; qwNumSamplesEncoded is at offset 56
            try
            {
                for (int k = 0; k < size; k += 8) Marshal.WriteInt64(p, k, 0); Marshal.WriteInt32(p, 0, size);
                if (V<IdxPtr>(_writer, 13)(_writer, _stream, p) >= 0) { _statsOk = true; Interlocked.Exchange(ref _encoded, _doneBefore + Marshal.ReadInt64(p, 56)); }
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        private static void Work()
        {
            try
            {
                double started = _clock.Elapsed.TotalSeconds;
                while (!_stop && !_haveFrame) { if (!Capture(100)) Wait(5); if (!_haveFrame && _clock.Elapsed.TotalSeconds - started > 35) throw new TimeoutException("No desktop image received"); }
                var sw = Stopwatch.StartNew(); long slot = 0; bool fresh = true;
                while (!_stop)
                {
                    if (slot > 0) { _phase = "waiting for the next frame time"; Wait(slot * 1000.0 / Fps - sw.Elapsed.TotalMilliseconds); fresh = Capture(0); }
                    if (_haveFrame)
                    {
                        try { EncodeFrame(slot); if (!fresh) _repeated++; }
                        catch (COMException ex)
                        {
                            if (_codec != HEVC || Interlocked.Read(ref _sent) >= Fps || IsRemoved(ex.ErrorCode) || V<Hr0>(_dev, 39)(_dev) != 0) throw;
                            Console.WriteLine("Capture: HEVC unavailable (" + ex.Message + "), using H.264"); CloseWriter(false); _codec = H264; _codecName = "H.264"; continue;
                        }
                    }
                    slot++; long now = (long)(sw.Elapsed.TotalSeconds * Fps); if (now > slot) { _skipped += now - slot; slot = now; } // late: drop frames like a real recorder
                    if (_writer != IntPtr.Zero && slot - _fileStart >= FileFrames) CloseWriter(true); // rotate; this deletes the finished file
                }
                CloseWriter(true);
            }
            catch (Exception ex) { lock (_errLock) if (_error == "") { _error = ex.Message + " [step: " + _phase + "]"; _hr = ex.HResult; } _stop = true; }
            finally
            {
                try { CloseWriter(false); Free(ref _dup); FreeSurfaces(); }
                catch (Exception ex) { lock (_errLock) if (_error == "") _error = "Cleanup: " + ex.Message; }
            }
        }

        // Deletes only files that match this program's own name pattern. Returns how many are left.
        private static int Sweep(string dir, string pid)
        {
            int left = 0; var own = new Regex("^tdrcapture_" + pid + @"_\d+\.mp4$");
            foreach (string f in Directory.GetFiles(dir, "tdrcapture_*.mp4"))
            {
                if (!own.IsMatch(Path.GetFileName(f))) continue;
                try { File.Delete(f); } catch (IOException) { left++; } catch (UnauthorizedAccessException) { left++; }
            }
            return left;
        }

        public static int Run(double seconds, int parentPid, string dir)
        {
            Process parent = null; string pid = Process.GetCurrentProcess().Id.ToString();
            if (parentPid != 0) { try { parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { Console.WriteLine("Capture RESULT: parent process already ended, nothing done"); return 0; } }
            try
            {
                if (IntPtr.Size != 8) throw new NotSupportedException("64-bit PowerShell is required");
                _dir = Path.GetFullPath(dir); if (!Directory.Exists(_dir)) throw new DirectoryNotFoundException("Log folder not found: " + _dir);
                int old = Sweep(_dir, @"\d+"); if (old > 0) Console.WriteLine("Capture WARNING: " + old + " older tdrcapture_*.mp4 file(s) could not be deleted (another capture may be running)");
                Setup();
            }
            catch (Exception ex) { bool gone = IsRemoved(ex.HResult); Console.WriteLine("Capture RESULT: " + (gone ? "DEVICE REMOVED during setup: " : "SETUP FAILED: ") + ex.Message); return gone ? 2 : 1; }

            var worker = new Thread(Work) { IsBackground = true, Name = "capture" }; worker.SetApartmentState(ApartmentState.MTA);
            var sw = Stopwatch.StartNew(); worker.Start();
            long lc = 0, ls = 0, le = 0, seen = 0; double lt = 0, moved = 0; int removed = 0;
            while (sw.Elapsed.TotalSeconds < seconds && !_stop && (parent == null || !parent.HasExited))
            {
                Thread.Sleep(250); double t = sw.Elapsed.TotalSeconds;
                removed = V<Hr0>(_dev, 39)(_dev); if (removed != 0) break; // ID3D11Device::GetDeviceRemovedReason (38 is GetCreationFlags)
                long s = Interlocked.Read(ref _sent); if (s != seen) { seen = s; moved = t; }
                // Repeated frames count as progress, so a static desktop is fine. Before the first frame the worker has its own 35 s limit.
                if (t - moved > (s == 0 ? StallSeconds + 20 : StallSeconds)) { lock (_errLock) if (_error == "") _error = string.Format("No frame reached the encoder for {0:F0} s [step: {1}]", t - moved, _phase); break; }
                if (t - lt < 10) continue;
                long c = Interlocked.Read(ref _captured), e = Interlocked.Read(ref _encoded);
                Console.WriteLine(string.Format("Capture [{0,4:F0}s] captured {1:F0} fps, sent to encoder {2:F0} fps, encoded {3}", t, (c - lc) / (t - lt), (s - ls) / (t - lt), _statsOk ? ((e - le) / (t - lt)).ToString("F0") + " fps" : "n/a"));
                lc = c; ls = s; le = e; lt = t;
            }
            double ran = sw.Elapsed.TotalSeconds; _stop = true; bool ended = worker.Join(8000);
            if (removed == 0) removed = V<Hr0>(_dev, 39)(_dev);
            string error; int hr; lock (_errLock) { error = _error; hr = _hr; }
            bool gpuLost = removed != 0 || IsRemoved(hr);
            if (error == "" && !ended) error = "capture thread did not stop within 8 s [step: " + _phase + "]";
            if (error == "" && _sent == 0 && ran > 5) error = "no frame was encoded";
            int left = ended ? Sweep(_dir, pid) : 0; // when the thread is stuck, Windows deletes its file as the process ends
            if (left > 0 && error == "") error = left + " recording file(s) could not be deleted from " + _dir;
            string r = gpuLost ? "DEVICE REMOVED 0x" + (removed != 0 ? removed : hr).ToString("X8") + " " + error : error != "" ? "ERROR " + error : "no failure seen";
            Console.WriteLine(string.Format("Capture RESULT: {0} ({1} desktop images captured, {2} frames sent to {3}{4}, {5} repeated, {6} skipped, {7} duplication restarts)",
                r, Interlocked.Read(ref _captured), Interlocked.Read(ref _sent), _codecName, _hardware ? "" : " [hardware encoder NOT confirmed]", _repeated, _skipped, _reopens));
            return gpuLost ? 2 : error == "" ? 0 : 1;
        }
    }

    // Stream over a delete-on-close file: Windows deletes the file as soon as the handle closes, even after a crash or a kill.
    // It must be public so that Media Foundation can call it through COM.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class TempStream : IStream, IDisposable
    {
        private readonly FileStream _fs; private readonly object _lock = new object();
        public TempStream(string path) { _fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose); }
        public void Dispose() { lock (_lock) _fs.Dispose(); }
        public void Read(byte[] pv, int cb, IntPtr pcbRead)
        {
            int total = 0; lock (_lock) while (total < cb) { int n = _fs.Read(pv, total, cb - total); if (n == 0) break; total += n; }
            if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, total);
        }
        public void Write(byte[] pv, int cb, IntPtr pcbWritten) { lock (_lock) _fs.Write(pv, 0, cb); if (pcbWritten != IntPtr.Zero) Marshal.WriteInt32(pcbWritten, cb); }
        public void Seek(long move, int origin, IntPtr newPosition) { long p; lock (_lock) p = _fs.Seek(move, (SeekOrigin)origin); if (newPosition != IntPtr.Zero) Marshal.WriteInt64(newPosition, p); }
        public void SetSize(long size) { lock (_lock) _fs.SetLength(size); }
        public void Commit(int flags) { lock (_lock) _fs.Flush(); }
        public void Stat(out System.Runtime.InteropServices.ComTypes.STATSTG s, int flags) { s = new System.Runtime.InteropServices.ComTypes.STATSTG(); s.type = 2; s.grfMode = 2; lock (_lock) s.cbSize = _fs.Length; } // stream, read + write
        public void CopyTo(IStream to, long cb, IntPtr read, IntPtr written) { throw new NotImplementedException(); }
        public void Clone(out IStream s) { throw new NotImplementedException(); }
        public void Revert() { throw new NotImplementedException(); }
        public void LockRegion(long offset, long cb, int type) { throw new NotImplementedException(); }
        public void UnlockRegion(long offset, long cb, int type) { throw new NotImplementedException(); }
    }
}
