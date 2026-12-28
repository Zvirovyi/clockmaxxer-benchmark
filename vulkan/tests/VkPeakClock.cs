using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clockmaxxer
{
    // A tiny job on the compute queue holds the clock at its ceiling; full-GPU bursts land on the graphics queue.
    public static class VkPeakClock
    {
        private const uint N = 1u << 20;
        public static void Test(VkHost h)
        {
            VkGpu g = h.Gpu; ulong sl = g.SetLayout(true, new VkBind(Vk.U, Vk.D_STORAGE_BUFFER), new VkBind(Vk.U + 1, Vk.D_STORAGE_BUFFER), new VkBind(Vk.T, Vk.D_STORAGE_BUFFER)), lay = g.Layout(16, Vk.SH_COMPUTE, sl);
            VkPipe light = g.ComputePipe(h.Module("peakclock.CSLight"), "CSLight", lay), heavy = g.ComputePipe(h.Module("peakclock.CSHeavy"), "CSHeavy", lay), cmp = g.ComputePipe(h.Module("peakclock.CSCompare"), "CSCompare", lay);
            VkBuf fill = g.Buffer(4096, Vk.B_STORAGE), res = g.Buffer(N * 4, Vk.B_STORAGE | Vk.B_COPY_DST | Vk.B_COPY_SRC), want = g.Buffer(N * 4, Vk.B_STORAGE | Vk.B_COPY_DST), cnt = g.Buffer(256, Vk.B_STORAGE | Vk.B_COPY_DST | Vk.B_COPY_SRC), back = g.Buffer(256, Vk.B_COPY_DST, 2);
            var lc = new VkCmd[3]; var lv = new ulong[3]; for (int i = 0; i < 3; i++) lc[i] = g.Cmd(g.Compute); VkCmd hc = g.Cmd(g.Graphics); ulong hv = 0; uint seed = 1; int ls = 0;

            Func<uint, bool> doLight = it => { int s = ls++ % 3; if (!g.Wait(g.Compute, lv[s], "light")) return false; g.Begin(lc[s]); g.FullBarrier(lc[s]); g.Bind(lc[s], light); g.Push(lc[s], light, 0, new VkGpu.Writes().Buf(Vk.U, fill)); g.Constants(lc[s], light, it, seed++, 0, 0); g.Dispatch(lc[s], 2); return (lv[s] = g.Submit(g.Compute, lc[s], "light")) != 0; };
            // reps full-GPU passes. mode 0 = just run, 1 = store as the reference, 2 = poison first, then compare with the reference on the GPU
            Func<uint, int, int, bool> burst = (it, reps, mode) =>
            {
                if (!g.Wait(g.Graphics, hv, "burst")) return false; g.Begin(hc); g.FullBarrier(hc); if (mode == 2) { g.Fill(hc, res, 0, N * 4, 0xBAD0BEEF); g.Fill(hc, cnt, 0, 8, 0); g.FullBarrier(hc); }
                g.Bind(hc, heavy); g.Push(hc, heavy, 0, new VkGpu.Writes().Buf(Vk.U, res)); g.Constants(hc, heavy, it, 7, 0, 0); for (int i = 0; i < reps; i++) { g.Dispatch(hc, N / 32); g.Barrier(hc, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE); }
                if (mode == 1) { g.FullBarrier(hc); g.Copy(hc, res, 0, want, 0, N * 4); }
                if (mode == 2) { g.Bind(hc, cmp); g.Push(hc, cmp, 0, new VkGpu.Writes().Buf(Vk.U, res).Buf(Vk.U + 1, cnt).Buf(Vk.T, want)); g.Constants(hc, cmp, 0, 0, N, 0); g.Dispatch(hc, N / 64); g.FullBarrier(hc); g.Copy(hc, cnt, 0, back, 0, 8); g.Barrier(hc, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ); }
                return (hv = g.Submit(g.Graphics, hc, "burst")) != 0;
            };
            Action check = () => { if (g.Wait(g.Graphics, hv, "burst")) { uint compared = unchecked((uint)Marshal.ReadInt32(back.Map, 4)); h.Result(compared != N ? N : unchecked((uint)Marshal.ReadInt32(back.Map, 0)), "burst results"); } };

            h.Phase = "Calibrate"; uint hi = 100, li = 20000; var sw = new Stopwatch();
            for (int k = 0; k < 8 && g.Fail == 0; k++) { sw.Restart(); if (!burst(hi, 1, 0) || !g.Wait(g.Graphics, hv, "calibrate")) return; double ms = sw.Elapsed.TotalMilliseconds; if (Math.Abs(ms - 6) < 0.6) break; hi = (uint)Math.Max(20, Math.Min(20000, hi * Math.Max(0.25, Math.Min(4, 6 / ms)))); }
            for (int k = 0; k < 8 && g.Fail == 0; k++) { sw.Restart(); if (!doLight(li) || !g.Wait(g.Compute, g.Compute.Value, "calibrate")) return; double ms = sw.Elapsed.TotalMilliseconds; if (Math.Abs(ms - 2) < 0.2) break; li = (uint)Math.Max(1000, Math.Min(4000000, li * Math.Max(0.25, Math.Min(4, 2 / ms)))); }
            if (!burst(hi, 1, 1) || !burst(hi, 1, 2)) return; check(); if (h.Mismatches != 0) throw new Exception("results differ while idle, so checks would not be reliable");

            h.StartClock(); h.Phase = "Hold"; var rng = new Random(9070); double hitAt = h.Now + 2; int hits = 0, high = 0; double sum = 0; int max = 0;
            while (h.Alive())
            {
                if (h.Now >= hitAt) { int c = h.LastClock; hits++; sum += c; max = Math.Max(max, c); if (c >= 3300) high++; h.Phase = "Burst"; if (!burst(hi, rng.Next(2, 12), 2)) break; for (int i = 0; i < 3; i++) if (!doLight(li)) break; check(); h.Phase = "Hold"; hitAt = h.Now + rng.Next(300, 1100) / 1000.0; }
                if (!doLight(li)) break; h.Frame();
            }
            if (hits > 0) h.Note(string.Format("Bursts       : {0}, clock just before impact avg {1:F0} / max {2} MHz, {3} at 3300+", hits, sum / hits, max, high));
        }
    }
}
