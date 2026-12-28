using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Clockmaxxer
{
    public struct GpuSample { public double Time; public string Phase; public int Clock, MemClock, Busy, Millivolt, Watt, Hot; }
    public interface IGpuSensors : IDisposable { string Name { get; } bool Read(out GpuSample s); }

    // AMD on Linux: files under /sys/class/drm/card*/device
    public sealed class SysfsSensors : IGpuSensors
    {
        private readonly string _dev, _hw; public string Name { get { return "amdgpu " + _dev; } }
        private static int Num(string f, int div) { try { return (int)(long.Parse(File.ReadAllText(f).Trim(), CultureInfo.InvariantCulture) / div); } catch (Exception) { return 0; } }
        public static SysfsSensors Find()
        {
            string best = null; long vram = 0; if (!Directory.Exists("/sys/class/drm")) return null;
            foreach (string c in Directory.GetDirectories("/sys/class/drm", "card*")) { string f = c + "/device/mem_info_vram_total"; long v; if (File.Exists(f) && long.TryParse(File.ReadAllText(f).Trim(), out v) && v > vram) { vram = v; best = c + "/device"; } }
            return best == null ? null : new SysfsSensors(best);
        }
        private SysfsSensors(string dev) { _dev = dev; string h = dev + "/hwmon"; string[] d = Directory.Exists(h) ? Directory.GetDirectories(h) : new string[0]; _hw = d.Length > 0 ? d[0] : dev; }
        public bool Read(out GpuSample s)
        {
            s = new GpuSample { Clock = Num(_hw + "/freq1_input", 1000000), MemClock = Num(_hw + "/freq2_input", 1000000), Millivolt = Num(_hw + "/in0_input", 1), Hot = Num(_hw + "/temp2_input", 1000), Busy = Num(_dev + "/gpu_busy_percent", 1) };
            s.Watt = Num(_hw + "/power1_average", 1000000); if (s.Watt == 0) s.Watt = Num(_hw + "/power1_input", 1000000); return s.Clock > 0;
        }
        public void Dispose() { }
    }

    // AMD on Windows: atiadlxx.dll, installed with the driver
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
    public sealed class AdlSensors : IGpuSensors
    {
        private readonly AdlTelemetry _a = new AdlTelemetry(); public string Name { get { return _a.AdapterName; } } public bool Available { get { return _a.Available; } }
        public bool Read(out GpuSample s) { AdlTelemetry.Sample t; s = new GpuSample(); if (!_a.TryRead(0, "", out t)) return false; s.Clock = t.GfxClkMHz; s.MemClock = t.MemClkMHz; s.Busy = t.GfxActivityPct; s.Millivolt = t.VoltageMv; s.Watt = t.BoardPowerW; s.Hot = t.HotspotTempC; return true; }
        public void Dispose() { _a.Dispose(); }
    }

    // Everything a test needs besides its own GPU work. A test is a static method: void Test(VkHost h).
    // Exit codes: 0 ok, 1 test error, 2 device lost (a real hang), 3 wrong results, 4 stall, 5 validation errors.
    public sealed class VkHost : IDisposable
    {
        public readonly VkGpu Gpu; public readonly VkWindow Window; public readonly string ShaderDir, Dir, Name; public readonly double Seconds;
        private readonly Stopwatch _sw = Stopwatch.StartNew(); private readonly object _lock = new object(); private readonly List<GpuSample> _s = new List<GpuSample>(); private readonly List<string> _notes = new List<string>(); private readonly Dictionary<string, long[]> _frames = new Dictionary<string, long[]>();
        private volatile string _phase = "Setup"; private volatile bool _stop; private Thread _t; private IGpuSensors _sen; private readonly StreamWriter _tele, _frm; private readonly Process _parent; private double _lastFrame, _lastFlush, _parentAt; private bool _parentGone; private double _beat; private readonly string _stem;
        public long Mismatches, Checks; public double End; public string NotRun; // set NotRun if the test could not do its work
        public double Now { get { return _sw.Elapsed.TotalSeconds; } }
        public string Phase { get { return _phase; } set { _phase = value; _lastFrame = Now; } }

        [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms); // 1 ms sleeps on Windows; ends with the process
        private VkHost(string name, double seconds, int parentPid, string root, string dir, string layerDir, bool window, bool fullscreen)
        {
            if (VkGpu.Windows) timeBeginPeriod(1); Name = name; Seconds = Math.Max(5, Math.Min(180, seconds)); Dir = dir; ShaderDir = Path.Combine(root, "shaders", "bin"); if (parentPid != 0) _parent = Process.GetProcessById(parentPid);
            Gpu = new VkGpu(window, layerDir); if (window) { Window = fullscreen ? new VkWindow("clockmaxxer " + name) : new VkWindow("clockmaxxer " + name, 1280, 720); Gpu.CreateSwapchain(Window.Hinst, Window.Hwnd, Window.W, Window.H); }
            _stem = Path.Combine(dir, string.Format("vk_{0}_{1:yyyyMMdd_HHmmss}", name, DateTime.Now)); _tele = new StreamWriter(_stem + "_telemetry.csv", false, Encoding.UTF8); _frm = new StreamWriter(_stem + "_frames.csv", false, Encoding.UTF8);
            _tele.WriteLine("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,VoltageMv,BoardPowerW,HotspotTempC"); _frm.WriteLine("TimeSec,Phase,FrameMs,Tag");
            if (VkGpu.Windows) { var a = new AdlSensors(); if (a.Available) _sen = a; } else _sen = SysfsSensors.Find();
            if (_sen != null) { _t = new Thread(Sample) { IsBackground = true }; _t.Start(); }
        }
        private void Sample()
        {
            while (!_stop)
            {
                GpuSample s; bool ok; try { ok = _sen.Read(out s); } catch (Exception) { break; } if (ok) { s.Time = Now; s.Phase = _phase; lock (_lock) { _s.Add(s); _tele.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:F3},{1},{2},{3},{4},{5},{6},{7}", s.Time, s.Phase, s.Clock, s.MemClock, s.Busy, s.Millivolt, s.Watt, s.Hot)); } }
                // If a driver call never returns, no fence timeout can fire: write a short report and end the process as a stall.
                double b = Interlocked.CompareExchange(ref _beat, 0, 0); if (b > 0 && Now - b > 45) { try { File.WriteAllText(_stem + "_report.txt", "Verdict      : STALL: no progress for 45 s in phase " + _phase + Environment.NewLine); Console.WriteLine("VULKAN RESULT: STALL: no progress for 45 s in " + _phase); } catch (IOException) { } Environment.Exit(4); }
                Thread.Sleep(3);
            }
        }
        public string Shader(string file) { return Path.Combine(ShaderDir, file + ".spv"); }
        public ulong Module(string file) { return Gpu.Shader(Shader(file)); }
        public void Say(string t) { Console.WriteLine(t); }
        public void Note(string t) { Console.WriteLine(t); _notes.Add(t); } // also goes into the report
        // Call once per frame or job. False = stop now (time is up, failure, or the parent process has ended).
        public bool Alive() { double t = Now; Interlocked.Exchange(ref _beat, t); if (Window != null) Window.Pump(); if (_parent != null && t > _parentAt) { _parentAt = t + 0.25; _parentGone = _parent.HasExited; } return Gpu.Fail == 0 && !_parentGone && (End == 0 || t < End); }
        public void StartClock() { End = Now + Seconds; } // call after setup and calibration
        public void Frame(string tag = "") { double t = Now, ms = (t - _lastFrame) * 1000; _lastFrame = t; long[] f; if (!_frames.TryGetValue(_phase, out f)) _frames[_phase] = f = new long[2]; f[0]++; f[1] += (long)(ms * 1000); if (ms > 3 || tag != "") _frm.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:F4},{1},{2:F2},{3}", t, _phase, ms, tag)); if (t - _lastFlush > 0.5) { _frm.Flush(); lock (_lock) _tele.Flush(); _lastFlush = t; } }
        public GpuSample Last { get { lock (_lock) return _s.Count == 0 ? new GpuSample() : _s[_s.Count - 1]; } }
        public int LastClock { get { lock (_lock) return _s.Count == 0 ? 0 : _s[_s.Count - 1].Clock; } }
        public double RecentPower(double sec = 0.4) { lock (_lock) { double w = 0; int n = 0; for (int i = _s.Count - 1; i >= 0 && _s[i].Time > Now - sec; i--) { w += _s[i].Watt; n++; } return n == 0 ? 0 : w / n; } }
        public void Result(long wrong, string what) { Checks++; if (wrong != 0) { Mismatches += wrong; Note("WRONG RESULTS: " + wrong + " in " + what + ", phase " + _phase); } }

        // root: the vulkan folder. test: the method to run.
        public static int Run(string name, Action<VkHost> test, double seconds, int parentPid, string root, string dir, string layerDir, bool window, bool fullscreen)
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture; CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture; VkHost h;
            try { h = new VkHost(name, seconds, parentPid, root, dir, layerDir, window, fullscreen); } catch (ArgumentException) { Console.WriteLine("Parent process is not running"); return 0; } catch (Exception ex) { Console.WriteLine("VULKAN SETUP FAILED: " + ex.Message); var ve = ex as VkException; return ve != null && ve.Result == Vk.DEVICE_LOST ? 2 : 1; }
            using (h)
            {
                h.Say("VULKAN " + name + ": " + h.Gpu.Name + " | driver " + h.Gpu.Driver + " | sensors " + (h._sen != null ? "on" : "unavailable") + (h.Gpu.Validation ? " | validation on" : "") + (window ? " | " + h.Gpu.SwapW + "x" + h.Gpu.SwapH + ", " + h.Gpu.PresentModeName : ""));
                string error = null; try { test(h); } catch (Exception ex) { var ve = ex as VkException; if (ve != null) h.Gpu.Ok(ve.Result, ve.Message); else error = ex.Message + Environment.NewLine + ex.StackTrace; }
                if (h.Gpu.Fail == 0) h.Gpu.Drain(); return h.Finish(error);
            }
        }
        private int Finish(string error)
        {
            Interlocked.Exchange(ref _beat, 0); _stop = true; if (_t != null) _t.Join(2000); int code; string v;
            if (Gpu.Fail == Vk.DEVICE_LOST) { v = "DEVICE LOST at " + Gpu.FailWhere; code = 2; } else if (Gpu.Fail == Vk.TIMEOUT) { v = "STALL at " + Gpu.FailWhere; code = 4; } else if (Gpu.Fail != 0) { v = "ERROR: VkResult " + Gpu.Fail + " at " + Gpu.FailWhere; code = 1; }
            else if (error != null) { v = "TEST ERROR: " + error; code = 1; } else if (NotRun != null) { v = "NOT RUN: " + NotRun; code = 1; } else if (Mismatches != 0) { v = "WRONG RESULTS: " + Mismatches; code = 3; } else if (Gpu.ValidationErrors != 0) { v = "INVALID TEST: " + Gpu.ValidationErrors + " validation errors"; code = 5; } else { v = "No failure seen in this run"; code = 0; }
            var sb = new StringBuilder(); sb.AppendLine("Verdict      : " + v); sb.AppendLine(string.Format("Finished     : {0:yyyy-MM-dd HH:mm:ss}, {1:F1} s after start, phase {2}", DateTime.Now, Now, _phase)); sb.AppendLine("Results      : " + Checks + " checks, " + Mismatches + " wrong values"); foreach (string n in _notes) sb.AppendLine(n);
            sb.AppendLine(); sb.AppendLine("Phase              frames     fps   avg/max MHz   avg/max W   hot C  s>=3300"); var seen = new List<string>(); int peak = 0;
            foreach (var x in _s) if (!seen.Contains(x.Phase)) seen.Add(x.Phase);
            foreach (string p in seen) { double c = 0, w = 0, over = 0, last = -1; int cm = 0, wm = 0, hot = 0, n = 0; foreach (var x in _s) { if (x.Phase == p) { c += x.Clock; w += x.Watt; cm = Math.Max(cm, x.Clock); wm = Math.Max(wm, x.Watt); hot = Math.Max(hot, x.Hot); n++; if (last >= 0 && x.Clock >= 3300) over += Math.Min(0.1, x.Time - last); } last = x.Time; } peak = Math.Max(peak, cm); long[] f; _frames.TryGetValue(p, out f); sb.AppendLine(string.Format("{0,-16} {1,8} {2,7} {3,7:F0}/{4,-5} {5,6:F0}/{6,-4} {7,6} {8,8:F1}", p, f == null ? 0 : f[0], f == null || f[1] == 0 ? "-" : (f[0] * 1e6 / f[1]).ToString("F0"), c / n, cm, w / n, wm, hot, over)); }
            sb.AppendLine("Highest clock: " + peak + " MHz"); if (Gpu.Validation) { sb.AppendLine("Validation   : " + Gpu.ValidationErrors + " errors, " + Gpu.ValidationWarnings + " warnings"); foreach (string t in Gpu.ValidationText) sb.AppendLine("  " + t.Substring(0, Math.Min(1200, t.Length))); }
            if (code == 2 || code == 4) { sb.AppendLine(); sb.AppendLine("Last sensor readings:"); for (int i = Math.Max(0, _s.Count - 60); i < _s.Count; i++) sb.AppendLine(string.Format("  {0,8:F2}s {1,-14} {2,5} MHz {3,5} mV {4,4} W {5,3}% {6,3}C", _s[i].Time, _s[i].Phase, _s[i].Clock, _s[i].Millivolt, _s[i].Watt, _s[i].Busy, _s[i].Hot)); }
            File.WriteAllText(_stem + "_report.txt", sb.ToString(), Encoding.UTF8); Console.WriteLine(sb.ToString()); Console.WriteLine("VULKAN RESULT: " + v); return code;
        }
        public void Dispose() { _stop = true; _tele.Dispose(); _frm.Dispose(); if (_sen != null) _sen.Dispose(); Gpu.Dispose(); if (Window != null) Window.Dispose(); }
    }
}
