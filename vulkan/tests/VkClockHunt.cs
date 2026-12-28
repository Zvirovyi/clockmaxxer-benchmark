using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Clockmaxxer
{
    // Tries different kinds of very light work, one after another without gaps between jobs, and lists the clock each one reaches.
    // ColdPeak: the same on a cooled-down GPU, mostly on the high-priority compute queue, without a window.
    public static class VkClockHunt
    {
        private const uint Range = 1024, ChaseBytes = 4u << 20, CheckSeed = 1000; // Range: bytes written per dispatch
        private enum On { Idle, Graphics, High, Draw }
        private sealed class Probe
        {
            public string Name; public On Where; public VkPipe Pipe; public uint Iters, Groups = 1; public uint[] Want; public int Jobs;
            public readonly List<int> Clk = new List<int>(); public double Watt, MaxWatt;
        }
        // A queue with its command buffers. Every dispatch in flight writes its own range of Out.
        private sealed class Lane { public VkQ Q; public VkCmd[] C; public ulong[] V; public int Next; public VkCmd CheckC; public VkBuf Out, CheckOut, Back; }
        // Assigns the host's sensor readings to the current probe, also while the test thread is waiting for the GPU.
        private sealed class Meter : IDisposable
        {
            public volatile Probe Cur; private volatile bool _stop; private readonly Thread _t; private readonly VkHost _h;
            public Meter(VkHost h) { _h = h; _t = new Thread(Loop) { IsBackground = true }; _t.Start(); }
            private void Loop() { while (!_stop) { Probe p = Cur; int c = _h.LastClock; if (p != null && c > 0) { double w = _h.RecentPower(0.05); p.Clk.Add(c); p.Watt += w; p.MaxWatt = Math.Max(p.MaxWatt, w); } Thread.Sleep(2); } }
            public void Dispose() { _stop = true; _t.Join(2000); }
        }

        public static void Test(VkHost h) { Run(h, false); }
        public static void ColdPeak(VkHost h) { Run(h, true); }

        private static Lane NewLane(VkGpu g, VkQ q, int slots)
        {
            var l = new Lane { Q = q, C = new VkCmd[slots], V = new ulong[slots], CheckC = g.Cmd(q), Out = g.Buffer((ulong)slots * 4 * Range, Vk.B_STORAGE), CheckOut = g.Buffer(4 * Range, Vk.B_STORAGE | Vk.B_COPY_DST | Vk.B_COPY_SRC), Back = g.Buffer(4 * Range, Vk.B_COPY_DST, 2) };
            for (int i = 0; i < slots; i++) l.C[i] = g.Cmd(q); return l;
        }

        private static void Run(VkHost h, bool cold)
        {
            VkGpu g = h.Gpu; bool lite = g.Validation; uint gs = Vk.SH_VERTEX | Vk.SH_FRAGMENT, csIt = lite ? 300000u : 3000000u, depIt = lite ? 150000u : 1500000u, memIt = lite ? 60000u : 400000u, gxIt = lite ? 180000u : 2200000u;
            ulong lay = g.Layout(16, Vk.SH_COMPUTE, g.SetLayout(true, new VkBind(Vk.U, Vk.D_STORAGE_BUFFER), new VkBind(Vk.T, Vk.D_STORAGE_BUFFER))); Func<string, VkPipe> pipe = e => g.ComputePipe(h.Module("clockhunt." + e), e, lay);
            VkPipe salu = pipe("CSSalu"), dep = pipe("CSDep"), mem = pipe("CSMem"), vint = null, fp32 = null, tiny = null, spin = null; Lane dl = NewLane(g, g.Graphics, 3), al = NewLane(g, g.ComputeHigh, 2); ulong[] acq = null, done = null;
            if (!cold)
            {
                vint = pipe("CSInt"); fp32 = pipe("CSFp32"); ulong glay = g.Layout(16, gs); Func<string, string, VkPipe> gfx = (v, f) => g.GraphicsPipe(new VkGfx { Vertex = h.Module("clockhunt." + v), VertexEntry = v, Fragment = h.Module("clockhunt." + f), FragmentEntry = f, Colors = new[] { g.SwapFormat } }, glay, gs);
                tiny = gfx("VSTiny", "PSTiny"); spin = gfx("VSSpin", "PSSpin"); acq = new ulong[dl.C.Length]; for (int i = 0; i < acq.Length; i++) acq[i] = g.Semaphore(); done = new ulong[g.SwapImages.Length]; for (int i = 0; i < done.Length; i++) done[i] = g.Semaphore();
            }
            // The original reads and writes one buffer here. Vulkan does not allow that overlap, so the 4 MB being read (all zero, as in the original) are separate.
            VkBuf chase = g.Buffer(ChaseBytes, Vk.B_STORAGE | Vk.B_COPY_DST); VkQ mq = cold ? g.ComputeHigh : g.Graphics; VkCmd fc = g.Cmd(mq); if (!g.Begin(fc)) return; g.Fill(fc, chase, 0, ChaseBytes, 0); if (!g.Wait(mq, g.Submit(mq, fc, "fill"), "fill") || g.Fail != 0) return;

            var probes = new List<Probe>(); Action<string, On, VkPipe, uint, uint> add = (n, w, p, it, gr) => probes.Add(new Probe { Name = n, Where = w, Pipe = p, Iters = it, Groups = gr });
            if (cold)
            {
                add("CoolDown-Idle", On.Idle, null, 0, 0); add("Cold-Salu-High", On.High, salu, csIt, 1); add("Cold-Dep-High", On.High, dep, depIt, 1); add("Cold-Mem-High", On.High, mem, memIt, 1); add("Cold-Salu-Gfx", On.Graphics, salu, csIt, 1);
            }
            else
            {
                add("01-Salu-1Lane", On.Graphics, salu, csIt, 1); add("02-Dep-1Lane", On.Graphics, dep, depIt, 1); add("03-Mem-1Lane", On.Graphics, mem, memIt, 1); add("04-Int-1Wave", On.Graphics, vint, csIt, 1); add("05-Int-4Wave", On.Graphics, vint, csIt, 4);
                add("06-Int-16Wave", On.Graphics, vint, csIt, 16); add("07-Fp32-1Wave", On.Graphics, fp32, csIt, 1); add("08-Draw-Pixel", On.Draw, tiny, gxIt, 0); add("09-Draw-Vertex", On.Draw, spin, gxIt, 0); add("10-Int-High", On.High, vint, csIt, 1);
            }

            uint seed = 1;
            // One job = 4 dispatches that may run side by side, as in the original.
            Action<VkCmd, Probe, VkBuf, uint, uint> record = (c, p, o, slot, sd) =>
            {
                g.Bind(c, p.Pipe); for (uint k = 0; k < 4; k++) { var w = new VkGpu.Writes().Buf(Vk.U, o, (slot * 4 + k) * Range, Range); if (p.Pipe == mem) w.Buf(Vk.T, chase); g.Push(c, p.Pipe, 0, w); g.Constants(c, p.Pipe, p.Iters, sd + k, 0, 0); g.Dispatch(c, p.Groups); }
            };
            // Jobs queue up behind each other, so there is no gap. FullBarrier keeps them from overlapping, which would add waves and power.
            Func<Probe, Lane, bool> job = (p, l) =>
            {
                int s = l.Next; l.Next = (s + 1) % l.C.Length; if (!g.Wait(l.Q, l.V[s], p.Name) || !g.Begin(l.C[s])) return false;
                g.FullBarrier(l.C[s]); record(l.C[s], p, l.Out, (uint)s, seed); seed += 4; return (l.V[s] = g.Submit(l.Q, l.C[s], p.Name)) != 0;
            };
            Func<Probe, bool> frame = p =>
            {
                int s = dl.Next; dl.Next = (s + 1) % dl.C.Length; VkCmd c = dl.C[s]; uint k; if (!g.Wait(dl.Q, dl.V[s], p.Name) || !g.Acquire(acq[s], out k) || !g.Begin(c)) return false; g.FullBarrier(c);
                g.ImageBarrier(c, g.SwapImages[k], 1, Vk.L_UNDEFINED, Vk.L_COLOR, Vk.S_COLOR, 0, Vk.S_COLOR, Vk.A_COLOR_READ | Vk.A_COLOR_WRITE, 0, 1); g.BeginRender(c, g.SwapW, g.SwapH, new[] { g.SwapViews[k] }, null); // not cleared, as in the original
                g.Bind(c, p.Pipe); g.Constants(c, p.Pipe, p.Iters, seed++, 0, 0); g.Draw(c, 3); g.EndRender(c); g.ImageBarrier(c, g.SwapImages[k], 1, Vk.L_COLOR, Vk.L_PRESENT, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_NONE, 0, 0, 1);
                dl.V[s] = g.Submit(dl.Q, c, p.Name, null, acq[s], done[k]); return dl.V[s] != 0 && g.Present(done[k], k);
            };
            // Runs one job with fixed input on a pre-filled buffer and returns its 4 results; null = the GPU failed.
            Func<Probe, uint, uint[]> sample = (p, fill) =>
            {
                Lane l = p.Where == On.High ? al : dl; VkCmd c = l.CheckC; if (!g.Wait(l.Q, l.Q.Value, "check") || !g.Begin(c)) return null; g.FullBarrier(c); g.Fill(c, l.CheckOut, 0, 4 * Range, fill); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE);
                record(c, p, l.CheckOut, 0, CheckSeed); g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(c, l.CheckOut, 0, l.Back, 0, 4 * Range); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ);
                ulong v = g.Submit(l.Q, c, "check"); if (v == 0 || !g.Wait(l.Q, v, "check")) return null; var r = new uint[4]; for (uint k = 0; k < 4; k++) r[k] = unchecked((uint)Marshal.ReadInt32(l.Back.Map, (int)(k * Range + ((CheckSeed + k) & 255) * 4))); return r;
            };
            Func<uint[], uint[], int> differ = (a, b) => { int n = 0; for (int i = 0; i < 4; i++) if (a[i] != b[i]) n++; return n; };

            // References while idle. The two runs use different fill values, so results that were never written cannot match.
            foreach (Probe p in probes) if (p.Where == On.Graphics || p.Where == On.High) { h.Alive(); p.Want = sample(p, 0x5EED5EED); uint[] again = p.Want == null ? null : sample(p, 0xBAD0BEEF); if (again == null) return; if (differ(p.Want, again) != 0) throw new Exception("results of " + p.Name + " differ while idle, so checks would not be reliable"); }

            h.StartClock(); double at = h.Now, cool = !cold ? 0 : lite ? 2 : h.Seconds >= 30 ? 18 : h.Seconds * 0.25, per = cold ? (h.Seconds - cool) / (probes.Count - 1) : h.Seconds / probes.Count, settle = Math.Min(lite ? 0.08 : 0.25, per * 0.2);
            using (var meter = new Meter(h)) foreach (Probe p in probes)
            {
                if (!h.Alive() && h.Now < h.End) break; // failure or parent gone; when only the time is up, every probe still runs once
                if (p.Where == On.Idle) { h.Phase = p.Name; meter.Cur = p; at += cool; while (h.Alive() && h.Now < at) Thread.Sleep(100); meter.Cur = null; continue; }
                h.Phase = "Idle"; if (!g.Drain()) break; Thread.Sleep((int)(settle * 1000)); at += per; h.Phase = p.Name; meter.Cur = p; bool ok;
                do { ok = p.Where == On.Draw ? frame(p) : job(p, p.Where == On.High ? al : dl); if (ok) { p.Jobs++; h.Frame(); } } while (ok && h.Alive() && h.Now < at);
                if (ok) ok = g.Drain(); meter.Cur = null; if (!ok) break;
                if (p.Want != null) { uint[] r = sample(p, 0xBAD0BEEF); if (r == null) break; h.Result(differ(p.Want, r), p.Name + " results"); }
            }

            var sb = new StringBuilder(); sb.AppendLine("Probe              avg/max MHz  p99 MHz   avg/max W    jobs"); int best = 0; string who = "none";
            foreach (Probe p in probes)
            {
                if (p.Clk.Count == 0) continue; p.Clk.Sort(); int n = p.Clk.Count, top = p.Clk[n - 1]; double sum = 0; foreach (int c in p.Clk) sum += c; if (top > best) { best = top; who = p.Name; }
                sb.AppendLine(string.Format("{0,-17} {1,6:F0}/{2,-5} {3,7}  {4,5:F0}/{5,-4:F0} {6,7}", p.Name, sum / n, top, p.Clk[(int)((n - 1) * 0.99)], p.Watt / n, p.MaxWatt, p.Jobs));
            }
            sb.Append("Winner       : " + who + ", peak " + best + " MHz"); h.Note(sb.ToString());
        }
    }
}
