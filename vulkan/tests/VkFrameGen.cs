using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Clockmaxxer
{
    public sealed partial class VkGpu // calls only this test needs
    {
        private delegate void D_fgClear(IntPtr c, ulong image, uint layout, IntPtr color, uint n, IntPtr ranges);
        public void FgClear(VkCmd c, VkImg im, float r, float g, float b, float a4) { using (var a = new VkArena()) { IntPtr col = a.Mem(16); VkArena.F(col, 0, r, g, b, a4); Fn<D_fgClear>("vkCmdClearColorImage")(c.Handle, im.Handle, Vk.L_GENERAL, col, 1, a.U32s(im.Aspect, 0, im.Mips, 0, 1)); } }
        // As Blit, but the source stays in L_GENERAL
        public void FgBlit(VkCmd c, VkImg s, ulong dst, uint dw, uint dh) { using (var a = new VkArena()) { IntPtr r = a.Mem(80); VkArena.I(r, 0, 1, 0, 0, 1); VkArena.I(r, 28, s.W, s.H, 1); VkArena.I(r, 40, 1, 0, 0, 1); VkArena.I(r, 68, dw, dh, 1); Fn<D_blit>("vkCmdBlitImage")(c.Handle, s.Handle, Vk.L_GENERAL, dst, Vk.L_COPY_DST, 1, r, dw != s.W || dh != s.H ? 1u : 0u); } }
    }

    // Frame generation: 1440p scene and 4K upscale on the graphics queue, optical flow and a 4K interpolated frame on the high-priority
    // compute queue, and a separate thread that presents interpolated and real frames in turn with even pacing.
    //  - Differs from the D3D12 version: that one presents from a second direct queue. Here there is one graphics queue, so rendering and presenting share it.
    //  - real4K and interp4K stay in L_GENERAL (the D3D12 version uses simultaneous access): one image is sampled on two queues while it is being presented.
    //  - Threads: main = window messages and time limit; render = Submit on both queues, h.Frame, h.Result; present = Acquire, Submit, Present.
    public static class VkFrameGen
    {
        private const uint RenderW = 2560, RenderH = 1440, OutW = 3840, OutH = 2160, FlowW = 480, FlowH = 270;
        private const int Ring = 4, Latency = 2, Warmup = 8; private const double TargetMs = 1000.0 / 100;
        private const ulong RW = Vk.A_SHADER_READ | Vk.A_SHADER_WRITE;
        public static void Test(VkHost h) { new Job(h).Run(); }

        private sealed class Job
        {
            private readonly VkHost h; private readonly VkGpu g; private readonly VkPipe pRender, pUpscale, pFlow, pInterp, pCompare; private readonly ulong smp;
            private readonly VkImg[] low = new VkImg[Ring + 1], real = new VkImg[Ring + 1], flow = new VkImg[Ring + 1], interp = new VkImg[Ring + 1]; // the last one belongs to the result check
            private readonly VkCmd[] rc = new VkCmd[Ring], oc = new VkCmd[Ring], pc = new VkCmd[Latency]; private readonly VkCmd vc; private readonly VkBuf cnt, back;
            private readonly ulong[] pv = new ulong[Latency], acq = new ulong[Latency], done;
            // Last use of each ring slot per queue. usedP is written by the present thread before it publishes consumed; opt and gap by the render thread before it publishes produced.
            private readonly ulong[] usedR = new ulong[Ring], usedO = new ulong[Ring], usedP = new ulong[Ring], opt = new ulong[Ring]; private readonly double[] gap = new double[Ring];
            private long produced = -1, consumed = -1, rendered, shownInterp, shownReal; private volatile bool stop; private volatile string error;
            private readonly AutoResetEvent evProduced = new AutoResetEvent(false), evConsumed = new AutoResetEvent(false);
            private ulong checkVal; private int checks, presents; private bool coarse;

            public Job(VkHost host)
            {
                h = host; g = h.Gpu; ulong sl = g.SetLayout(true, new VkBind(Vk.T, Vk.D_SAMPLED), new VkBind(Vk.T + 1, Vk.D_SAMPLED), new VkBind(Vk.T + 2, Vk.D_SAMPLED), new VkBind(Vk.U, Vk.D_STORAGE_IMAGE), new VkBind(Vk.U + 1, Vk.D_STORAGE_BUFFER), new VkBind(Vk.S, Vk.D_SAMPLER)), lay = g.Layout(32, Vk.SH_COMPUTE, sl);
                Func<string, VkPipe> pipe = e => g.ComputePipe(h.Module("framegen." + e), e, lay); pRender = pipe("CSRender1440"); pUpscale = pipe("CSUpscale4K"); pFlow = pipe("CSOpticalFlow"); pInterp = pipe("CSInterpolate4K"); pCompare = pipe("CSCompare"); smp = g.Sampler(true, false, 0);
                const uint use = Vk.U_STORAGE | Vk.U_SAMPLED | Vk.U_COPY_DST;
                for (int i = 0; i <= Ring; i++) { low[i] = g.Image(RenderW, RenderH, 1, Vk.F_RGBA8, use); real[i] = g.Image(OutW, OutH, 1, Vk.F_RGBA8, use | Vk.U_COPY_SRC); flow[i] = g.Image(FlowW, FlowH, 1, Vk.F_RG16F, use); interp[i] = g.Image(OutW, OutH, 1, Vk.F_RGBA8, use | Vk.U_COPY_SRC); }
                for (int i = 0; i < Ring; i++) { rc[i] = g.Cmd(g.Graphics); oc[i] = g.Cmd(g.ComputeHigh); }
                for (int i = 0; i < Latency; i++) { pc[i] = g.Cmd(g.Graphics); acq[i] = g.Semaphore(); } done = new ulong[g.SwapImages.Length]; for (int i = 0; i < done.Length; i++) done[i] = g.Semaphore();
                vc = g.Cmd(g.Graphics); cnt = g.Buffer(64, Vk.B_STORAGE | Vk.B_COPY_DST | Vk.B_COPY_SRC); back = g.Buffer(64, Vk.B_COPY_DST, 2);
            }

            // Sampled image in L_GENERAL (Writes.Img treats that layout as a storage image)
            private static VkGpu.Writes Tex(VkGpu.Writes w, uint slot, VkImg im) { IntPtr i = w.A.Mem(24); VkArena.L(i, 8, im.View); VkArena.I(i, 16, Vk.L_GENERAL); w.H.Add(new uint[] { slot, 0, 1, Vk.D_SAMPLED, 40 }); w.W.Add(i); return w; }
            private void Pass(VkCmd c, VkPipe p, VkGpu.Writes w, uint frame, uint dw, uint dh, uint sw, uint sh, uint slot = 0) { g.Bind(c, p); g.Push(c, p, 0, w); g.Constants(c, p, frame, dw, dh, sw, sh, slot, 0, 0); g.Dispatch(c, (dw + 7) / 8, (dh + 7) / 8); }

            // Passes 1 and 2: 1440p scene, then the 4K upscale with the previous 4K frame as history. low must be in L_GENERAL and is left there.
            private void RecordRender(VkCmd c, uint frame, VkImg lo, VkImg prev, VkImg dst)
            {
                Pass(c, pRender, new VkGpu.Writes().Img(Vk.U, lo.View, Vk.L_GENERAL), frame, RenderW, RenderH, RenderW, RenderH);
                g.Barrier(c, lo, Vk.L_GENERAL, Vk.L_READ, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ);
                Pass(c, pUpscale, Tex(new VkGpu.Writes().Img(Vk.T, lo.View, Vk.L_READ), Vk.T + 1, prev).Img(Vk.U, dst.View, Vk.L_GENERAL).Smp(Vk.S, smp), frame, OutW, OutH, RenderW, RenderH);
                g.Barrier(c, lo, Vk.L_READ, Vk.L_GENERAL, Vk.S_COMPUTE, 0, Vk.S_COMPUTE, Vk.A_SHADER_WRITE);
                g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE | Vk.S_TRANSFER, Vk.A_SHADER_READ | Vk.A_COPY_READ); // also covers later submissions on this queue (present, next frame)
            }
            // Passes 3 and 4: 1/8-resolution optical flow, then the 4K motion-compensated frame. fl must be in L_GENERAL and is left there.
            private void RecordFlow(VkCmd c, uint frame, VkImg prev, VkImg cur, VkImg fl, VkImg dst)
            {
                Pass(c, pFlow, Tex(Tex(new VkGpu.Writes(), Vk.T, prev), Vk.T + 1, cur).Img(Vk.U, fl.View, Vk.L_GENERAL).Smp(Vk.S, smp), frame, FlowW, FlowH, OutW, OutH);
                g.Barrier(c, fl, Vk.L_GENERAL, Vk.L_READ, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ);
                Pass(c, pInterp, Tex(Tex(new VkGpu.Writes(), Vk.T, prev), Vk.T + 1, cur).Img(Vk.T + 2, fl.View, Vk.L_READ).Img(Vk.U, dst.View, Vk.L_GENERAL).Smp(Vk.S, smp), frame, OutW, OutH, FlowW, FlowH);
                g.Barrier(c, fl, Vk.L_READ, Vk.L_GENERAL, Vk.S_COMPUTE, 0, Vk.S_COMPUTE, Vk.A_SHADER_WRITE); g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE | Vk.S_TRANSFER, Vk.A_SHADER_READ | Vk.A_COPY_READ);
            }
            private void Poison(VkCmd c, VkImg im) { g.FullBarrier(c); g.FgClear(c, im, 1, 0, 1, 0); g.FullBarrier(c); }

            // The slot must be idle on all queues before it is written again.
            private bool WaitSlot(int s) { return g.Wait(g.Graphics, usedR[s], "render slot") && g.Wait(g.ComputeHigh, usedO[s], "optical flow slot") && g.Wait(g.Graphics, Volatile.Read(ref usedP[s]), "present slot"); }
            private bool Generate(long n, bool check)
            {
                int s = (int)(n % Ring), prev = (s + Ring - 1) % Ring; uint f = unchecked((uint)n); VkCmd c = rc[s];
                // One barrier covers earlier rendering, checks and presents on this queue. The optical flow queue read real[s] last in frame n-3: wait for it.
                if (!g.Begin(c)) return false; g.Barrier(c, Vk.S_COMPUTE | Vk.S_TRANSFER, Vk.A_SHADER_WRITE | Vk.A_COPY_WRITE, Vk.S_COMPUTE, RW); if (check) Poison(c, real[s]);
                RecordRender(c, f, low[s], real[prev], real[s]); ulong r = g.Submit(g.Graphics, c, "render", new[] { new VkWait(g.ComputeHigh, usedO[s], Vk.S_ALL) }); if (r == 0) return false; usedR[s] = usedR[prev] = r;
                // Waiting for r also waits for everything submitted to the graphics queue before it, including the last present that read interp[s].
                c = oc[s]; if (!g.Begin(c)) return false; g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE, RW); if (check) Poison(c, interp[s]);
                RecordFlow(c, f, real[prev], real[s], flow[s], interp[s]); ulong o = g.Submit(g.ComputeHigh, c, "optical flow", new[] { new VkWait(g.Graphics, r, Vk.S_ALL) }); if (o == 0) return false; usedO[s] = usedO[prev] = o; opt[s] = o;
                return !check || Verify(f, s, prev, o);
            }

            // Repeats all four passes for this frame on the graphics queue and compares both 4K images on the GPU.
            private bool Verify(uint f, int s, int prev, ulong o)
            {
                VkCmd c = vc; if (!g.Begin(c)) return false; Poison(c, real[Ring]); Poison(c, interp[Ring]); g.Fill(c, cnt, 0, 16, 0); g.FullBarrier(c);
                RecordRender(c, f, low[Ring], real[prev], real[Ring]); RecordFlow(c, f, real[prev], real[Ring], flow[Ring], interp[Ring]);
                Pass(c, pCompare, Tex(Tex(new VkGpu.Writes(), Vk.T, real[s]), Vk.T + 1, real[Ring]).Buf(Vk.U + 1, cnt), f, OutW, OutH, 0, 0, 0); g.Barrier(c, Vk.S_COMPUTE, RW, Vk.S_COMPUTE, RW);
                Pass(c, pCompare, Tex(Tex(new VkGpu.Writes(), Vk.T, interp[s]), Vk.T + 1, interp[Ring]).Buf(Vk.U + 1, cnt), f, OutW, OutH, 0, 0, 1);
                g.FullBarrier(c); g.Copy(c, cnt, 0, back, 0, 16); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ);
                ulong v = g.Submit(g.Graphics, c, "result check", new[] { new VkWait(g.ComputeHigh, o, Vk.S_ALL) }); if (v == 0) return false; usedR[s] = usedR[prev] = v; checkVal = v; return true;
            }
            private bool Collect(bool wait)
            {
                if (checkVal == 0) return true; if (!wait && g.Completed(g.Graphics) < checkVal) return g.Fail == 0; if (!g.Wait(g.Graphics, checkVal, "result check")) return false; checkVal = 0; checks++;
                for (int k = 0; k < 2; k++) { uint wrong = unchecked((uint)Marshal.ReadInt32(back.Map, k * 8)), n = unchecked((uint)Marshal.ReadInt32(back.Map, k * 8 + 4)); h.Result(n != OutW * OutH ? OutW * OutH : wrong, k == 0 ? "upscaled 4K frame" : "interpolated 4K frame"); } return true;
            }

            // Sleep only if the system timer is fine enough, otherwise spin: a 15 ms timer would halve the frame rate.
            private void PaceUntil(double ms) { double rem; while ((rem = ms - h.Now * 1000) > 0 && !stop) if (rem > 2.5 && !coarse) Thread.Sleep(1); else Thread.SpinWait(64); }
            private void Guard(string name, Action body)
            {
                try { body(); } catch (Exception ex) { var ve = ex as VkException; if (ve != null) g.Ok(ve.Result, ve.Message); else error = name + " thread: " + ex.Message + Environment.NewLine + ex.StackTrace; }
                stop = true; evProduced.Set(); evConsumed.Set();
            }

            private void RenderLoop()
            {
                double last = h.Now * 1000, nextCheck = h.Now + 0.5;
                for (long n = Warmup; !stop; n++)
                {
                    // Stay at most 2 frames ahead of the present thread, so a slot that is still shown or used as history is never overwritten.
                    while (n - Volatile.Read(ref consumed) > Ring - 2) { if (stop || g.Fail != 0) return; evConsumed.WaitOne(20); }
                    int s = (int)(n % Ring); if (!WaitSlot(s) || !Collect(false)) return;
                    double now = h.Now * 1000, interval = n == Warmup ? TargetMs : Math.Max(4.0, Math.Min(25.0, now - last)); last = now;
                    bool check = checkVal == 0 && h.Now >= nextCheck; if (check) nextCheck = h.Now + 1; if (!Generate(n, check)) return;
                    gap[s] = interval; Volatile.Write(ref produced, n); evProduced.Set(); Interlocked.Increment(ref rendered); h.Frame(); PaceUntil(last + TargetMs);
                }
            }

            private void PresentLoop()
            {
                for (long n = Warmup; !stop; n++)
                {
                    while (n > Volatile.Read(ref produced)) { if (stop || g.Fail != 0) return; evProduced.WaitOne(20); }
                    int s = (int)(n % Ring); double half = Math.Max(2.5, Math.Min(7.5, gap[s] * 0.5)), start = h.Now * 1000; ulong v;
                    if ((v = Show(interp[s], opt[s])) == 0) return; Interlocked.Increment(ref shownInterp);
                    PaceUntil(start + half); if (stop) return; // even gap between the interpolated and the real frame
                    if ((v = Show(real[s], 0)) == 0) return; Interlocked.Increment(ref shownReal);
                    Volatile.Write(ref usedP[s], v); Volatile.Write(ref consumed, n); evConsumed.Set();
                }
            }
            // At most 2 presents in flight, like the frame latency limit of the D3D12 version. optical = value to wait for, 0 = image comes from this queue (RecordRender ends with the barrier).
            private ulong Show(VkImg src, ulong optical)
            {
                int i = presents++ % Latency; uint k; if (!g.Wait(g.Graphics, pv[i], "present") || !g.Acquire(acq[i], out k)) return 0; VkCmd c = pc[i]; if (!g.Begin(c)) return 0;
                g.ImageBarrier(c, g.SwapImages[k], 1, Vk.L_UNDEFINED, Vk.L_COPY_DST, Vk.S_COLOR, 0, Vk.S_TRANSFER, Vk.A_COPY_WRITE, 0, 1); g.FgBlit(c, src, g.SwapImages[k], g.SwapW, g.SwapH);
                g.ImageBarrier(c, g.SwapImages[k], 1, Vk.L_COPY_DST, Vk.L_PRESENT, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_NONE, 0, 0, 1);
                ulong v = g.Submit(g.Graphics, c, "present copy", new[] { new VkWait(g.ComputeHigh, optical, Vk.S_ALL) }, acq[i], done[k]); if (v == 0) return 0; pv[i] = v; return g.Present(done[k], k) ? v : 0;
            }

            public void Run()
            {
                // All images start at zero, as new D3D12 resources do: the first frames read history that no pass has written.
                VkCmd c = vc; if (!g.Begin(c)) return;
                for (int i = 0; i <= Ring; i++) foreach (VkImg im in new[] { low[i], real[i], flow[i], interp[i] }) { g.Barrier(c, im, Vk.L_UNDEFINED, Vk.L_GENERAL, 0, 0, Vk.S_TRANSFER, Vk.A_COPY_WRITE); g.FgClear(c, im, 0, 0, 0, 0); }
                g.FullBarrier(c); if (!g.Wait(g.Graphics, g.Submit(g.Graphics, c, "clear"), "clear") || g.Fail != 0) return;

                h.Phase = "Warmup"; // same frames without presenting; the results must repeat while the GPU is idle
                for (long n = 0; n < Warmup; n++) { if (!h.Alive() || !WaitSlot((int)(n % Ring)) || !Generate(n, n % 4 == 3) || !Collect(true)) return; h.Frame(); }
                if (h.Mismatches != 0) throw new Exception("results differ while idle, so checks would not be reliable"); if (!g.Drain()) return; produced = consumed = Warmup - 1; checks = 0;
                double best = 100; for (int i = 0; i < 5; i++) { double t = h.Now; Thread.Sleep(1); best = Math.Min(best, (h.Now - t) * 1000); } coarse = best > 3;

                h.StartClock(); h.Phase = "FrameGen"; double begin = h.Now, log = begin, movedAt = begin; long seen = -1;
                var threads = new[] { new Thread(() => Guard("render", RenderLoop)) { IsBackground = true, Name = "FgRender" }, new Thread(() => Guard("present", PresentLoop)) { IsBackground = true, Name = "FgPresent" } }; foreach (Thread t in threads) t.Start();
                while (h.Alive() && !stop)
                {
                    // This thread keeps the host's watchdog fed, so it has to notice a driver call that never returns in the other two.
                    long now = Interlocked.Read(ref rendered) + Interlocked.Read(ref shownInterp) + Interlocked.Read(ref shownReal); if (now != seen) { seen = now; movedAt = h.Now; } else if (h.Now - movedAt > 15) { g.Ok(Vk.TIMEOUT, "frame loop (no frame for 15 s)"); break; }
                    if (h.Now - log >= 10) { log = h.Now; h.Say(Rates("  ", log - begin)); } Thread.Sleep(10);
                }
                double ran = h.Now - begin; stop = true; evProduced.Set(); evConsumed.Set();
                // Never wait forever for a stuck thread. 15 s is longer than one 10 s GPU wait, so a real stall is reported by the thread itself. Alive keeps pumping messages.
                double until = h.Now + (g.Fail != 0 ? 3 : 15); foreach (Thread t in threads) while (!t.Join(20) && h.Now < until) h.Alive();
                foreach (Thread t in threads) if (t.IsAlive) { g.Ok(Vk.TIMEOUT, t.Name + " thread did not stop"); return; }
                Collect(true); h.Note(Rates("Frames       : ", ran)); h.Note("Checks       : " + checks + " frames recomputed and compared" + (coarse ? "; system timer is coarse, pacing by spinning" : ""));
                if (error != null) throw new Exception(error); if (g.Fail == 0 && ran > 3 && (checks == 0 || shownReal == 0 || shownInterp == 0)) throw new Exception("not every part of the test ran");
            }
            private string Rates(string head, double sec) { long r = Interlocked.Read(ref rendered), a = Interlocked.Read(ref shownInterp), b = Interlocked.Read(ref shownReal); sec = Math.Max(0.001, sec); return string.Format("{0}{1} rendered ({2:F1} fps), {3} interpolated + {4} real presented ({5:F1} per second)", head, r, r / sec, a, b, (a + b) / sec); }
        }
    }
}
