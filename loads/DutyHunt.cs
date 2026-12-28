using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace GpuTdrBenchOmega2
{
    // Finds the job length and idle gap that give the highest core clock. ClockHunt covered gap-free work; this covers short gaps.
    internal sealed partial class Dx12OmegaEngine
    {
        private IntPtr _dPsoSalu; private int _dSlot;
        public void DutyInit() { _dPsoSalu = CreateComputePso65(DutySaluHlsl); }
        // One bounded job on the async queue. wait = true leaves a natural gap before the next one.
        public bool DutyJob(int shader, uint iters, uint seed, bool wait)
        {
            int s = _dSlot; _dSlot = (_dSlot + 1) % FramesInFlight;
            if (!Wait(_fenceAsync, _evAsync, _slotAsyncFv[s], "Duty") || !Begin(_allocAsync[s], _listAsync[s], "Duty")) return false;
            Dispatch(_listAsync[s], shader == 0 ? _psoScalar : _dPsoSalu, _vaTlas[StaticTlas], _vaLoad + (ulong)s * 65536UL, shader == 0 ? 2u : 1u, iters, seed, 1023u, 0);
            if (!Execute(_qAsync, _listAsync[s], _fenceAsync, ref _fvAsync, "Duty")) return false;
            _slotAsyncFv[s] = _fvAsync;
            return !wait || Wait(_fenceAsync, _evAsync, _fvAsync, "Duty");
        }
        private const string DutySaluHlsl = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(1, 1, 1)]
void CSMain() { uint h = seed; [loop] for (uint i = 0; i < iters; i++) { h = h * 1664525u + 1013904223u; h ^= h >> 7; } outBuf[seed & mask] = h; }";
    }

    public static class DutyProgram
    {
        private sealed class Cfg { public string Name; public int Shader; public uint Iters; public int GapUs; public bool Wait; public List<int> Clk = new List<int>(); public double Mv, W, Act, Hot, Jobs, Sec; }
        private static readonly object Lock = new object(); private static volatile bool _stop; private static Cfg _cur; private static double _from;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static double Now { get { return Clock.Elapsed.TotalSeconds; } }

        public static int Run(double seconds, int parentPid, string dir, bool debugLayer)
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture; CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            seconds = Math.Max(10, Math.Min(180, seconds)); Dx12OmegaEngine eng;
            Process parent = null; if (parentPid != 0) { try { parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { return 0; } }
            try { eng = new Dx12OmegaEngine(new Dx12OmegaEngine.Options { DebugLayer = debugLayer }); eng.DutyInit(); }
            catch (Exception ex) { Console.WriteLine("DUTY SETUP FAILED: " + ex.Message); return ex.Message.Contains("887A000") ? 2 : 1; }

            var cfgs = new List<Cfg>();
            foreach (uint it in new uint[] { 8192, 32768, 131072, 524288 }) foreach (int gap in new[] { 0, 50, 200, 1000 })
                cfgs.Add(new Cfg { Name = string.Format("mixed {0,4}k gap {1,4}us", it / 1024, gap), Shader = 0, Iters = it, GapUs = gap, Wait = true });
            foreach (int gap in new[] { 0, 50, 200 }) cfgs.Add(new Cfg { Name = string.Format("salu   128k gap {0,4}us", gap), Shader = 1, Iters = 131072, GapUs = gap, Wait = true });
            for (int i = 0; i < 3; i++) cfgs.Add(new Cfg { Name = "NO GAP control " + (i + 1), Shader = 0, Iters = 131072, Wait = false });
            cfgs.Add(new Cfg { Name = "NO GAP salu", Shader = 1, Iters = 131072, Wait = false });

            using (var adl = new AdlTelemetry()) using (eng)
            using (var csv = new StreamWriter(Path.Combine(dir, string.Format("dutyhunt_{0:yyyyMMdd_HHmmss}_telemetry.csv", DateTime.Now)), false, Encoding.UTF8))
            {
                csv.WriteLine("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,VoltageMv,BoardPowerW,HotspotTempC");
                var tt = new Thread(() =>
                {
                    while (!_stop)
                    {
                        AdlTelemetry.Sample s; Cfg c; double from; lock (Lock) { c = _cur; from = _from; }
                        if (c != null && adl.TryRead(Now, c.Name, out s) && s.TimeSec > from)
                        {
                            lock (Lock) { c.Clk.Add(s.GfxClkMHz); c.Mv += s.VoltageMv; c.W += s.BoardPowerW; c.Act += s.GfxActivityPct; c.Hot += s.HotspotTempC; }
                            csv.WriteLine(string.Format("{0:F4},{1},{2},{3},{4},{5},{6},{7}", s.TimeSec, c.Name, s.GfxClkMHz, s.MemClkMHz, s.GfxActivityPct, s.VoltageMv, s.BoardPowerW, s.HotspotTempC));
                        }
                        Thread.Sleep(3);
                    }
                }) { IsBackground = true }; tt.Start();

                uint seed = 1; double warm = Now + 3; while (Now < warm && eng.DutyJob(0, 131072, seed++, false)) { } // same warm start for everyone
                var rng = new Random(9070); double each = (seconds - 3) / (cfgs.Count * 2); bool alive = true;
                for (int pass = 0; pass < 2 && alive; pass++)
                {
                    var order = new List<Cfg>(cfgs); for (int i = order.Count - 1; i > 0; i--) { int j = rng.Next(i + 1); var t = order[i]; order[i] = order[j]; order[j] = t; }
                    foreach (var c in order)
                    {
                        double start = Now, end = start + each; lock (Lock) { _cur = c; _from = start + Math.Min(0.35, each * 0.35); }
                        while (Now < end && (alive = eng.DutyJob(c.Shader, c.Iters, seed++, c.Wait)))
                        {
                            c.Jobs++;
                            if (c.GapUs > 0) { long until = Stopwatch.GetTimestamp() + c.GapUs * Stopwatch.Frequency / 1000000; while (Stopwatch.GetTimestamp() < until) Thread.SpinWait(8); }
                        }
                        c.Sec += Now - start; eng.PumpMessages();
                        if (!alive || (parent != null && parent.HasExited)) { alive = false; break; }
                    }
                }
                lock (Lock) _cur = null; eng.Drain(); _stop = true; tt.Join(2000);

                int removed = eng.CheckDeviceRemoved(), dbg; string dbgText = eng.DebugMessages(out dbg);
                foreach (var c in cfgs) c.Clk.Sort();
                cfgs.Sort((a, b) => Top(b).CompareTo(Top(a)));
                var sb = new StringBuilder(); sb.AppendLine("Setting                 top10% avg   max   average   avg mV  avg W  busy%  hot C  job us");
                foreach (var c in cfgs) if (c.Clk.Count > 0) { double n = c.Clk.Count, sum = 0; foreach (int x in c.Clk) sum += x; sb.AppendLine(string.Format("{0,-23} {1,8:F1} {2,7} {3,8:F0} {4,8:F0} {5,6:F0} {6,6:F0} {7,6:F0} {8,8:F0}", c.Name, Top(c), c.Clk[c.Clk.Count - 1], sum / n, c.Mv / n, c.W / n, c.Act / n, c.Hot / n, c.Sec * 1e6 / Math.Max(1, c.Jobs))); }
                Console.WriteLine(sb); if (debugLayer) Console.WriteLine(dbgText);
                int code = removed != 0 && removed != unchecked((int)0x887A0001) ? 2 : eng.Fail == Dx12OmegaEngine.STALL_NOT_REMOVED ? 4 : eng.Fail != 0 ? 1 : dbg > 0 ? 5 : 0;
                Console.WriteLine("DUTY RESULT: " + (code == 0 ? "no failure seen" : "code " + code + " " + eng.FailWhere)); return code;
            }
        }
        private static double Top(Cfg c) { int n = Math.Max(1, c.Clk.Count / 10); if (c.Clk.Count == 0) return 0; double s = 0; for (int i = c.Clk.Count - n; i < c.Clk.Count; i++) s += c.Clk[i]; return s / n; }
    }
}
