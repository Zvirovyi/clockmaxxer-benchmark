using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace GpuTdrBenchVideo
{
    // Hardware video load through Windows Media Foundation: 4K60 encode (like OBS/Discord) + uncapped decode (like a browser video).
    // Runs as its own process next to the 3D test. Exit codes: 0 ok, 1 setup/test error, 2 GPU device removed.
    public static class VideoLoad
    {
        [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IntPtr t);
        [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IntPtr s);
        [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(int size, out IntPtr b);
        [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out IntPtr a, int n);
        [DllImport("mfplat.dll")] private static extern int MFCreateDXGIDeviceManager(out uint token, out IntPtr mgr);
        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] private static extern int MFCreateSinkWriterFromURL(string url, IntPtr stream, IntPtr attr, out IntPtr w);
        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] private static extern int MFCreateSourceReaderFromURL(string url, IntPtr attr, out IntPtr r);
        [DllImport("d3d11.dll")] private static extern int D3D11CreateDevice(IntPtr adapter, int type, IntPtr sw, uint flags, IntPtr levels, uint n, uint sdk, out IntPtr dev, out int level, out IntPtr ctx);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Qi(IntPtr o, ref Guid iid, out IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint Rel(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Hr0(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetU32(IntPtr o, ref Guid k, int v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetU64(IntPtr o, ref Guid k, long v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetG(IntPtr o, ref Guid k, ref Guid v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetUnk(IntPtr o, ref Guid k, IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int I32(IntPtr o, int v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int I64(IntPtr o, long v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Ptr1(IntPtr o, IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PtrInt(IntPtr o, IntPtr v, uint t);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AddStream(IntPtr o, IntPtr type, out int idx);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetIn(IntPtr o, int idx, IntPtr type, IntPtr enc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int IdxPtr(IntPtr o, int idx, IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int LockD(IntPtr o, out IntPtr p, out int max, out int cur);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumA(IntPtr o, uint i, out IntPtr a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDesc(IntPtr o, IntPtr desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetType(IntPtr o, int stream, IntPtr reserved, IntPtr type);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetPos(IntPtr o, ref Guid fmt, IntPtr propvariant);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Read(IntPtr o, int stream, int ctl, out int actual, out int flags, out long time, out IntPtr sample);
        [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr f);

        private static T V<T>(IntPtr o, int i) where T : class { return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), i * IntPtr.Size), typeof(T)) as T; }
        private static void Free(ref IntPtr p) { if (p != IntPtr.Zero) { V<Rel>(p, 2)(p); p = IntPtr.Zero; } }
        private static void Ck(int hr, string n) { if (hr < 0) throw new COMException(n + " failed: 0x" + hr.ToString("X8"), hr); }

        private static Guid MAJOR = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), SUB = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"), BITRATE = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e"),
            INTERLACE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd"), SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d"), RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0"), PAR = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6"),
            VIDEO = new Guid("73646976-0000-0010-8000-00AA00389B71"), HEVC = new Guid("43564548-0000-0010-8000-00AA00389B71"), H264 = new Guid("34363248-0000-0010-8000-00AA00389B71"), NV12 = new Guid("3231564E-0000-0010-8000-00AA00389B71"),
            HWX = new Guid("a634a91c-822b-41b9-a494-4de4643612b0"), NOTHROTTLE = new Guid("08b845d8-2b74-4afe-9d53-be16d2d5ae4f"), D3DMGR = new Guid("ec822da2-e1e9-4b29-a0d8-563c719f5269");
        private const int W = 3840, H = 2160, Fps = 60;

        private static IntPtr _dev, _mgr;
        private static IntPtr[] _frames = new IntPtr[8];
        private static long _enc, _dec; private static volatile bool _stop; private static string _error = ""; private static int _hr;

        private static IntPtr Device()
        {
            Guid iidF = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); IntPtr f, best = IntPtr.Zero; long mem = 0;
            Ck(CreateDXGIFactory1(ref iidF, out f), "CreateDXGIFactory1");
            IntPtr d = Marshal.AllocHGlobal(320);
            for (uint i = 0; ; i++)
            {
                IntPtr a; if (V<EnumA>(f, 12)(f, i, out a) < 0) break;
                V<GetDesc>(a, 10)(a, d); long m = Marshal.ReadInt64(d, 272);
                if (m > mem) { Free(ref best); best = a; mem = m; } else Free(ref a);
            }
            Marshal.FreeHGlobal(d); Free(ref f);
            IntPtr dev, ctx; int lvl;
            Ck(D3D11CreateDevice(best, 0, IntPtr.Zero, 0x800 | 0x20, IntPtr.Zero, 0, 7, out dev, out lvl, out ctx), "D3D11CreateDevice (video)");
            Guid iidM = new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0"); IntPtr mt;
            Ck(V<Qi>(ctx, 0)(ctx, ref iidM, out mt), "ID3D10Multithread"); V<I32>(mt, 5)(mt, 1); Free(ref mt); Free(ref ctx); Free(ref best);
            return dev;
        }

        private static IntPtr Attr()
        {
            IntPtr a; Ck(MFCreateAttributes(out a, 4), "MFCreateAttributes");
            Ck(V<SetU32>(a, 21)(a, ref HWX, 1), "hardware flag"); Ck(V<SetU32>(a, 21)(a, ref NOTHROTTLE, 1), "throttle flag"); Ck(V<SetUnk>(a, 27)(a, ref D3DMGR, _mgr), "D3D manager");
            return a;
        }
        private static IntPtr MType(Guid sub, bool compressed)
        {
            IntPtr t; Ck(MFCreateMediaType(out t), "MFCreateMediaType");
            V<SetG>(t, 24)(t, ref MAJOR, ref VIDEO); V<SetG>(t, 24)(t, ref SUB, ref sub); V<SetU32>(t, 21)(t, ref INTERLACE, 2);
            V<SetU64>(t, 22)(t, ref SIZE, ((long)W << 32) | H); V<SetU64>(t, 22)(t, ref RATE, ((long)Fps << 32) | 1); V<SetU64>(t, 22)(t, ref PAR, (1L << 32) | 1);
            if (compressed) V<SetU32>(t, 21)(t, ref BITRATE, 60000000);
            return t;
        }

        private static void Encode(string path, Guid codec, int frames, bool paced)
        {
            IntPtr a = Attr(), w = IntPtr.Zero, o = IntPtr.Zero, i = IntPtr.Zero;
            try
            {
                Ck(MFCreateSinkWriterFromURL(path, IntPtr.Zero, a, out w), "Create encoder");
                o = MType(codec, true); i = MType(NV12, false); int idx;
                Ck(V<AddStream>(w, 3)(w, o, out idx), "Add encoder stream"); Ck(V<SetIn>(w, 4)(w, idx, i, IntPtr.Zero), "Set encoder input"); Ck(V<Hr0>(w, 5)(w), "Start encoder");
                var sw = Stopwatch.StartNew();
                for (int n = 0; n < frames && !_stop; n++)
                {
                    IntPtr s; Ck(MFCreateSample(out s), "MFCreateSample");
                    IntPtr buf = _frames[n % _frames.Length];
                    Ck(V<Ptr1>(s, 42)(s, buf), "AddBuffer"); V<I64>(s, 36)(s, n * 10000000L / Fps); V<I64>(s, 38)(s, 10000000L / Fps);
                    int hr = V<IdxPtr>(w, 6)(w, idx, s); Free(ref s); Ck(hr, "Encode frame"); Interlocked.Increment(ref _enc);
                    if (paced) { double ahead = (n + 1) * 1000.0 / Fps - sw.Elapsed.TotalMilliseconds; if (ahead > 1) Thread.Sleep((int)ahead); }
                }
                Ck(V<Hr0>(w, 11)(w), "Finish encoding");
            }
            finally { Free(ref o); Free(ref i); Free(ref w); Free(ref a); }
        }

        private static void Decode(string path)
        {
            IntPtr a = Attr(), r = IntPtr.Zero, t = IntPtr.Zero, zero = Marshal.AllocHGlobal(24);
            for (int k = 0; k < 24; k += 4) Marshal.WriteInt32(zero, k, 0); Marshal.WriteInt16(zero, 0, 20); // PROPVARIANT VT_I8 = 0
            try
            {
                Ck(MFCreateSourceReaderFromURL(path, a, out r), "Create decoder");
                Ck(MFCreateMediaType(out t), "MFCreateMediaType"); V<SetG>(t, 24)(t, ref MAJOR, ref VIDEO); V<SetG>(t, 24)(t, ref SUB, ref NV12);
                const int First = unchecked((int)0xFFFFFFFC);
                Ck(V<SetType>(r, 7)(r, First, IntPtr.Zero, t), "Set decoder output"); Guid none = Guid.Empty;
                while (!_stop)
                {
                    int act, fl; long time; IntPtr s;
                    Ck(V<Read>(r, 9)(r, First, 0, out act, out fl, out time, out s), "Decode frame");
                    if (s != IntPtr.Zero) { Free(ref s); Interlocked.Increment(ref _dec); }
                    if ((fl & 2) != 0) Ck(V<SetPos>(r, 8)(r, ref none, zero), "Rewind video");
                }
            }
            finally { Free(ref t); Free(ref r); Free(ref a); Marshal.FreeHGlobal(zero); }
        }

        private static void Guard(string name, Action a)
        {
            try { a(); }
            catch (Exception ex) { lock (_frames) if (_error == "") { _error = name + ": " + ex.Message; _hr = Marshal.GetHRForException(ex); } _stop = true; }
        }

        // Writes a 10 s 4K60 H.264 clip for the browser player on the second monitor.
        public static int MakeClip(string path)
        {
            try { Setup(); Encode(path, H264, 600, false); Console.WriteLine("Video clip written: " + path); return 0; }
            catch (Exception ex) { Console.WriteLine("Clip FAILED: " + ex.Message); return 1; }
        }

        private static void Setup()
        {
            Ck(MFStartup(0x20070, 0), "MFStartup"); _dev = Device(); uint token;
            Ck(MFCreateDXGIDeviceManager(out token, out _mgr), "Device manager"); Ck(V<PtrInt>(_mgr, 7)(_mgr, _dev, token), "ResetDevice");
            var rng = new Random(1); byte[] row = new byte[W];
            for (int f = 0; f < _frames.Length; f++)
            {
                // Moving gradient with fine noise, so the encoder has real motion search work.
                Ck(MFCreateMemoryBuffer(W * H * 3 / 2, out _frames[f]), "Frame buffer"); IntPtr p; int max, cur; Ck(V<LockD>(_frames[f], 3)(_frames[f], out p, out max, out cur), "Lock");
                for (int y = 0; y < H * 3 / 2; y++) { rng.NextBytes(row); for (int x = 0; x < W; x++) row[x] = (byte)(((x + f * 24 + y) >> 2) % 190 + 20 + (row[x] & 15)); Marshal.Copy(row, 0, IntPtr.Add(p, y * W), W); }
                V<Hr0>(_frames[f], 4)(_frames[f]); V<I32>(_frames[f], 6)(_frames[f], W * H * 3 / 2);
            }
        }

        public static int Run(double seconds, int parentPid, string dir)
        {
            string clip = Path.Combine(dir, "video_" + Process.GetCurrentProcess().Id + "_clip.mp4"), tmp = Path.Combine(dir, "video_" + Process.GetCurrentProcess().Id + "_enc.mp4");
            Guid codec = HEVC; string codecName = "HEVC";
            try
            {
                Setup();
                try { Encode(clip, codec, 180, false); }
                catch (COMException ex) { Console.WriteLine("Video: HEVC unavailable (" + ex.Message + "), using H.264"); codec = H264; codecName = "H.264"; Encode(clip, codec, 180, false); }
            }
            catch (Exception ex) { Console.WriteLine("Video SETUP FAILED: " + ex.Message); return 1; }

            _enc = 0; Console.WriteLine("Video load running: 4K60 " + codecName + " encode + uncapped 4K decode");
            Process parent = null; if (parentPid != 0) { try { parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { return 0; } }
            var te = new Thread(() => Guard("Encoder", () => { while (!_stop) Encode(tmp, codec, Fps * 10, true); })) { IsBackground = true };
            var td = new Thread(() => Guard("Decoder", () => Decode(clip))) { IsBackground = true };
            var sw = Stopwatch.StartNew(); te.Start(); td.Start();
            long le = 0, ld = 0; double lt = 0; int stalled = 0;
            while (sw.Elapsed.TotalSeconds < seconds && !_stop && (parent == null || !parent.HasExited))
            {
                Thread.Sleep(1000);
                if ((int)sw.Elapsed.TotalSeconds % 10 != 0 || sw.Elapsed.TotalSeconds - lt < 5) continue;
                double t = sw.Elapsed.TotalSeconds; long e = Interlocked.Read(ref _enc), d = Interlocked.Read(ref _dec);
                Console.WriteLine(string.Format("Video [{0,4:F0}s] encode {1:F0} fps, decode {2:F0} fps", t, (e - le) / (t - lt), (d - ld) / (t - lt)));
                stalled = (e == le || d == ld) ? stalled + 1 : 0; le = e; ld = d; lt = t;
                if (stalled >= 2) { _error = "Video engine made no progress for about 20 s"; break; }
            }
            _stop = true; bool ended = te.Join(8000) & td.Join(8000);
            int removed = V<Hr0>(_dev, 39)(_dev); // ID3D11Device::GetDeviceRemovedReason (38 is GetCreationFlags)
            string r = removed != 0 ? "DEVICE REMOVED 0x" + removed.ToString("X8") + " " + _error : _error != "" ? "ERROR " + _error : ended ? "no failure seen" : "ERROR threads did not stop";
            Console.WriteLine(string.Format("Video RESULT: {0} ({1} frames encoded, {2} decoded)", r, _enc, _dec));
            foreach (string f in new[] { clip, tmp }) { try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            return removed != 0 ? 2 : r == "no failure seen" ? 0 : 1;
        }
    }
}
