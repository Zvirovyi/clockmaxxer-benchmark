using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Clockmaxxer
{
    // Finds the job length and idle gap that give the highest core clock. ClockHunt covers work without gaps; this covers short gaps.
    public static class VkDutyHunt
    {
        private const uint Slot = 65536, Mask = 1023, CheckSeed = 777;
        private sealed class Cfg { public string Name; public int Shader; public uint Iters; public int GapUs; public bool Wait; public uint[] Want; public readonly List<int> Clk = new List<int>(); public double Watt, Jobs, Sec; }
        // Assigns the host's sensor readings to the current setting, after a short settling time.
        private sealed class Meter : IDisposable
        {
            private readonly object _lock = new object(); private Cfg _cur; private double _from; private volatile bool _stop; private readonly Thread _t; private readonly VkHost _h;
            public Meter(VkHost h) { _h = h; _t = new Thread(Loop) { IsBackground = true }; _t.Start(); }
            public void Set(Cfg c, double from) { lock (_lock) { _cur = c; _from = from; } }
            private void Loop() { while (!_stop) { int clk = _h.LastClock; double w = _h.RecentPower(0.05), t = _h.Now; lock (_lock) if (_cur != null && t > _from && clk > 0) { _cur.Clk.Add(clk); _cur.Watt += w; } Thread.Sleep(3); } }
            public void Dispose() { _stop = true; _t.Join(2000); }
        }
        // Average of the highest 10% of readings (list must be sorted)
        private static double Top(Cfg c) { if (c.Clk.Count == 0) return 0; int n = Math.Max(1, c.Clk.Count / 10); double s = 0; for (int i = c.Clk.Count - n; i < c.Clk.Count; i++) s += c.Clk[i]; return s / n; }

        public static void Test(VkHost h)
        {
            VkGpu g = h.Gpu; VkQ q = g.Compute; // normal priority, as in the original
            ulong lay = g.Layout(16, Vk.SH_COMPUTE, g.SetLayout(true, new VkBind(Vk.U, Vk.D_STORAGE_BUFFER), new VkBind(Vk.U + 1, Vk.D_STORAGE_BUFFER)));
            var pipes = new[] { g.ComputePipe(h.Module("dutyhunt.CSMixed"), "CSMixed", lay), g.ComputePipe(h.Module("dutyhunt.CSSalu"), "CSSalu", lay) }; const int F = 3; var cmd = new VkCmd[F]; var val = new ulong[F]; for (int i = 0; i < F; i++) cmd[i] = g.Cmd(q); VkCmd cc = g.Cmd(q);
            VkBuf res = g.Buffer(Slot * F, Vk.B_STORAGE), chk = g.Buffer(Slot, Vk.B_STORAGE | Vk.B_COPY_DST | Vk.B_COPY_SRC), back = g.Buffer(256, Vk.B_COPY_DST, 2); int slot = 0; uint seed = 1;

            Action<VkCmd, int, uint, VkBuf, ulong, uint> record = (c, sh, it, b, off, sd) => { g.Bind(c, pipes[sh]); g.Push(c, pipes[sh], 0, new VkGpu.Writes().Buf(Vk.U + (uint)sh, b, off, Slot)); g.Constants(c, pipes[sh], it, sd, Mask, 0); g.Dispatch(c, sh == 0 ? 2u : 1u); };
            // wait = true leaves a natural gap before the next job. Otherwise jobs queue up; FullBarrier keeps them from overlapping.
            Func<int, uint, bool, bool> job = (sh, it, wait) =>
            {
                int s = slot; slot = (s + 1) % F; if (!g.Wait(q, val[s], "job") || !g.Begin(cmd[s])) return false; g.FullBarrier(cmd[s]); record(cmd[s], sh, it, res, (ulong)s * Slot, seed++);
                val[s] = g.Submit(q, cmd[s], "job"); return val[s] != 0 && (!wait || g.Wait(q, val[s], "job"));
            };
            // One job with fixed input on a pre-filled buffer; returns what it wrote (mixed 4 values, scalar 1). null = the GPU failed.
            Func<Cfg, uint, uint[]> sample = (c, fill) =>
            {
                if (!g.Wait(q, q.Value, "check") || !g.Begin(cc)) return null; int size = c.Shader == 0 ? 16 : 4; g.FullBarrier(cc); g.Fill(cc, chk, 0, Slot, fill); g.Barrier(cc, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE); record(cc, c.Shader, c.Iters, chk, 0, CheckSeed);
                g.Barrier(cc, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(cc, chk, (ulong)((CheckSeed & Mask) * size), back, 0, (ulong)size); g.Barrier(cc, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ);
                ulong v = g.Submit(q, cc, "check"); if (v == 0 || !g.Wait(q, v, "check")) return null; var r = new uint[size / 4]; for (int i = 0; i < r.Length; i++) r[i] = unchecked((uint)Marshal.ReadInt32(back.Map, i * 4)); return r;
            };
            Func<uint[], uint[], int> differ = (a, b) => { int n = 0; for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) n++; return n; };

            // Name = job size + idle gap after it
            var cfgs = new List<Cfg>(); foreach (uint it in new uint[] { 8192, 32768, 131072, 524288 }) foreach (int gap in new[] { 0, 50, 200, 1000 }) cfgs.Add(new Cfg { Name = string.Format("mix {0}k +{1}us", it / 1024, gap), Iters = it, GapUs = gap, Wait = true });
            foreach (int gap in new[] { 0, 50, 200 }) cfgs.Add(new Cfg { Name = string.Format("salu 128k +{0}us", gap), Shader = 1, Iters = 131072, GapUs = gap, Wait = true });
            for (int i = 0; i < 3; i++) cfgs.Add(new Cfg { Name = "NO GAP mix " + (i + 1), Iters = 131072 }); cfgs.Add(new Cfg { Name = "NO GAP salu", Shader = 1, Iters = 131072 });
            // References while idle. The two runs use different fill values, so results that were never written cannot match.
            foreach (Cfg c in cfgs) { c.Want = sample(c, 0x5EED5EED); uint[] again = c.Want == null ? null : sample(c, 0xBAD0BEEF); if (again == null) return; if (differ(c.Want, again) != 0) throw new Exception("results of " + c.Name + " differ while idle, so checks would not be reliable"); }

            h.StartClock(); h.Phase = "Warm up"; double warm = h.Now + Math.Min(3, h.Seconds * 0.2); while (h.Now < warm && h.Alive()) { if (!job(0, 131072, false)) return; h.Frame(); } // same warm start for everyone
            var rng = new Random(9070); double at = h.Now, each = (h.End - at) / (cfgs.Count * 2); bool ok = true;
            using (var meter = new Meter(h)) for (int pass = 0; pass < 2 && ok; pass++)
            {
                var order = new List<Cfg>(cfgs); for (int i = order.Count - 1; i > 0; i--) { int j = rng.Next(i + 1); var t = order[i]; order[i] = order[j]; order[j] = t; }
                foreach (Cfg c in order)
                {
                    if (!h.Alive() && h.Now < h.End) { ok = false; break; } // failure or parent gone; when only the time is up, every setting still runs once
                    h.Phase = c.Name; at += each; double start = h.Now; meter.Set(c, start + Math.Min(0.35, each * 0.35));
                    do
                    {
                        if (!(ok = job(c.Shader, c.Iters, c.Wait))) break; long until = c.GapUs > 0 ? Stopwatch.GetTimestamp() + c.GapUs * Stopwatch.Frequency / 1000000 : 0;
                        c.Jobs++; h.Frame(); while (Stopwatch.GetTimestamp() < until) Thread.SpinWait(8); // bookkeeping is part of the gap
                    } while (h.Alive() && h.Now < at);
                    c.Sec += h.Now - start; meter.Set(null, 0); if (!ok) break;
                    uint[] r = sample(c, 0xBAD0BEEF); if (r == null) { ok = false; break; } h.Result(differ(c.Want, r), c.Name + " results");
                }
            }

            foreach (Cfg c in cfgs) c.Clk.Sort(); cfgs.Sort((a, b) => Top(b).CompareTo(Top(a)));
            var sb = new StringBuilder("Setting (job + gap)  top10% avg   max   average  avg W   job us");
            foreach (Cfg c in cfgs) if (c.Clk.Count > 0) { double sum = 0; foreach (int x in c.Clk) sum += x; sb.AppendLine(); sb.Append(string.Format("{0,-20} {1,10:F1} {2,5} {3,9:F0} {4,6:F0} {5,8:F0}", c.Name, Top(c), c.Clk[c.Clk.Count - 1], sum / c.Clk.Count, c.Watt / c.Clk.Count, c.Sec * 1e6 / Math.Max(1, c.Jobs))); }
            h.Note(sb.ToString());
        }
    }
}
