using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Clockmaxxer
{
    // One wave of light work lifts the clock to its ceiling, then the whole GPU is hit without a gap: compute + 4K MSAA drawing on the
    // graphics queue and more compute on the high-priority compute queue. Small known calculations run inside the hit and are checked.
    public static class VkClockMax
    {
        private const uint Wide = 3840, High = 2160, Sec = 65536, Block = Sec * 3; // sections: FP16, LDS, hash
        private static readonly string[] SecName = { "FP16", "LDS", "Hash" };
        public static void Test(VkHost h)
        {
            VkGpu g = h.Gpu; bool lite = g.Validation; VkQ qd = g.Graphics, qa = g.ComputeHigh; const uint gs = Vk.SH_VERTEX | Vk.SH_FRAGMENT;
            ulong lay = g.Layout(16, Vk.SH_COMPUTE, g.SetLayout(true, new VkBind(Vk.U, Vk.D_STORAGE_BUFFER), new VkBind(Vk.U + 1, Vk.D_STORAGE_BUFFER), new VkBind(Vk.T, Vk.D_STORAGE_BUFFER))), glay = g.Layout(16, gs);
            Func<string, VkPipe> pipe = e => g.ComputePipe(h.Module("clockmax." + e), e, lay);
            VkPipe boost = pipe("CSBoost"), fp16 = pipe("CSFp16"), lds = pipe("CSLds"), hash = pipe("CSHash"), poison = pipe("CSPoison"), cmp = pipe("CSCompare");
            // Additive blending. The original replaces destination alpha instead of adding to it; the work is the same.
            VkPipe quads = g.GraphicsPipe(new VkGfx { Vertex = h.Module("clockmax.VSMain"), Fragment = h.Module("clockmax.PSMain"), Colors = new[] { Vk.F_RGBA8 }, Samples = 4, Blend = 2 }, glay, gs);
            VkBuf slamD = g.Buffer(32UL << 20, Vk.B_STORAGE), slamA = g.Buffer(32UL << 20, Vk.B_STORAGE); // one per queue
            VkBuf work = g.Buffer(Block * 4, Vk.B_STORAGE), want = g.Buffer(Block * 4, Vk.B_STORAGE | Vk.B_COPY_DST), cnt = g.Buffer(256, Vk.B_STORAGE | Vk.B_COPY_DST | Vk.B_COPY_SRC), back = g.Buffer(256, Vk.B_COPY_DST, 2);
            VkImg rt = g.Image(Wide, High, 1, Vk.F_RGBA8, Vk.U_COLOR, 4); VkCmd cBoost = g.Cmd(qd), cSlam = g.Cmd(qd), cAsync = g.Cmd(qa);

            Action<VkCmd, VkPipe, VkBuf, ulong, ulong, uint, uint, uint, uint> run = (c, p, b, off, size, groups, iters, sd, mask) => { g.Bind(c, p); g.Push(c, p, 0, new VkGpu.Writes().Buf(Vk.U, b, off, size)); g.Constants(c, p, iters, sd, mask, 0); g.Dispatch(c, groups); };
            Action<VkCmd> bar = c => g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE);
            // The three known calculations may overlap each other: every one has its own range.
            Action<VkCmd, VkBuf> canaries = (c, b) => { run(c, fp16, b, 0, Sec * 4, Sec / 32, 32, 778, Sec - 1); run(c, lds, b, Sec * 4, Sec * 4, Sec / 64, 16, 779, Sec - 1); run(c, hash, b, Sec * 8, Sec * 4, Sec / 64, 32, 780, Sec - 1); };
            Action<VkCmd> prepare = c => { g.Fill(c, cnt, 0, 64, 0); run(c, poison, work, 0, Block * 4, Block / 64, 0, 0, 0); g.Barrier(c, Vk.S_COMPUTE | Vk.S_TRANSFER, Vk.A_SHADER_WRITE | Vk.A_COPY_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE); };
            Action<VkCmd> compare = c =>
            {
                bar(c); g.Bind(c, cmp); g.Push(c, cmp, 0, new VkGpu.Writes().Buf(Vk.U, work).Buf(Vk.U + 1, cnt).Buf(Vk.T, want)); g.Dispatch(c, Block / 64);
                g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(c, cnt, 0, back, 0, 24); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ);
            };
            var wrong = new long[3]; int checks = 0;
            Action verify = () => { checks++; for (int s = 0; s < 3; s++) { uint bad = unchecked((uint)Marshal.ReadInt32(back.Map, s * 4)), n = unchecked((uint)Marshal.ReadInt32(back.Map, 12 + s * 4)); if (n != Sec) bad = Sec; wrong[s] += bad; h.Result(bad, SecName[s] + " results"); } };

            // Reference while idle, then a second run compared with it. Different fill values, so unwritten data can never match.
            if (!g.Begin(cBoost)) return; g.Fill(cBoost, want, 0, Block * 4, 0x5EED5EED); g.Barrier(cBoost, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE); canaries(cBoost, want); bar(cBoost); prepare(cBoost); canaries(cBoost, work); compare(cBoost);
            g.Barrier(cBoost, rt, Vk.L_UNDEFINED, Vk.L_COLOR, 0, 0, Vk.S_COLOR, Vk.A_COLOR_READ | Vk.A_COLOR_WRITE); g.BeginRender(cBoost, Wide, High, new[] { rt.View }, new float[] { 0, 0, 0, 0 }); g.EndRender(cBoost);
            ulong vd = g.Submit(qd, cBoost, "reference"), va = 0; if (vd == 0 || !g.Wait(qd, vd, "reference")) return; verify(); if (h.Mismatches != 0) throw new Exception("results differ while idle, so checks would not be reliable"); checks = 0;

            string[] phases = { "Ceiling-1CU", "Micro-Hammer", "Idle-Boost-Slam", "Sustained-Fmax" }; var rng = new Random(9070); uint seed = 1; int slams = 0;
            h.StartClock(); double t0 = h.Now, dur = h.Seconds / phases.Length;
            for (int pi = 0; pi < phases.Length; pi++)
            {
                if (!h.Alive() && h.Now < h.End) return; // failure or parent gone; when only the time is up, every phase still runs once
                h.Phase = phases[pi]; double pEnd = t0 + (pi + 1) * dur, sum = 0; int n = 0, max = 0, n3300 = 0, n3350 = 0;
                do
                {
                    if (pi == 2) Thread.Sleep(rng.Next(45, 95)); // let clock and voltage drop first
                    int ramp = pi == 0 ? rng.Next(4, 9) : pi == 1 ? rng.Next(1, 3) : pi == 2 ? rng.Next(5, 9) : rng.Next(6, 12); uint tg = pi == 3 ? 1u << rng.Next(0, 2) : 1u, iters = lite ? 600000u : 2200000u; // about 15-20 ms per dispatch
                    if (!g.Begin(cBoost)) return; g.FullBarrier(cBoost); for (int i = 0; i < ramp; i++) { run(cBoost, boost, slamD, 0, 4096, tg, iters, seed++, 1023); bar(cBoost); }
                    if (pi == 3)
                    {
                        prepare(cBoost); canaries(cBoost, work); compare(cBoost); vd = g.Submit(qd, cBoost, "sustained"); if (vd == 0 || !g.Wait(qd, vd, "sustained")) return; verify();
                    }
                    else
                    {
                        // Both hits are recorded before the light work is submitted, so they start the moment it ends.
                        if (!g.Begin(cSlam)) return; g.FullBarrier(cSlam); prepare(cSlam);
                        run(cSlam, fp16, slamD, 0, 0, lite ? 2048u : 8192u, lite ? 64u : pi == 1 ? 160u : 384u, seed++, 262143);
                        g.BeginRender(cSlam, Wide, High, new[] { rt.View }, null); g.Bind(cSlam, quads); g.Constants(cSlam, quads, lite ? 12u : 48u, seed++, 0, 0); g.Draw(cSlam, 6 * 16); g.EndRender(cSlam);
                        canaries(cSlam, work); compare(cSlam); // no barrier before this on purpose: runs together with the two loads above
                        if (!g.Begin(cAsync)) return; g.FullBarrier(cAsync); run(cAsync, lds, slamA, 0, 0, lite ? 1024u : 4096u, lite ? 32u : 160u, seed++, 262143); bar(cAsync); run(cAsync, fp16, slamA, 0, 0, lite ? 1024u : 4096u, lite ? 48u : 256u, seed++, 262143);

                        ulong vb = g.Submit(qd, cBoost, "boost"); if (vb == 0) return; vd = g.Submit(qd, cSlam, "slam"); if (vd == 0) return;
                        va = g.Submit(qa, cAsync, "async slam", new[] { new VkWait(qd, vb, Vk.S_ALL) }); if (va == 0) return;
                        if (!g.Wait(qd, vb, "boost")) return; int clk = h.LastClock; sum += clk; max = Math.Max(max, clk); if (clk >= 3300) n3300++; if (clk >= 3350) n3350++; n++; slams++;
                        if (!g.Wait(qd, vd, "slam") || !g.Wait(qa, va, "async slam")) return; verify();
                    }
                    h.Frame();
                } while (h.Alive() && h.Now < pEnd);
                if (n > 0) h.Note(string.Format("{0,-16}: {1} hits, clock at impact avg {2:F0} / max {3} MHz, {4} at 3300+, {5} at 3350+", phases[pi], n, sum / n, max, n3300, n3350));
            }
            h.Note(string.Format("Total        : {0} hits, {1} checks, wrong values FP16 {2}, LDS {3}, hash {4}", slams, checks, wrong[0], wrong[1], wrong[2]));
        }
    }
}
