using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Clockmaxxer
{
    // Exercises every VkCore feature once and checks the result on the CPU. Needs well under a second of GPU time.
    public static class VkSelfTest
    {
        private static int _bad; private static void Say(string what, bool ok, string detail) { if (!ok) _bad++; Console.WriteLine(string.Format("  {0,-30} {1}  {2}", what, ok ? "OK  " : "FAIL", detail)); }
        public static int Run(string shaderDir, string layerDir, bool window)
        {
            VkGpu g; VkWindow win = null;
            try { g = new VkGpu(window, layerDir); } catch (Exception ex) { Console.WriteLine("VULKAN SETUP FAILED: " + ex.Message); return 1; }
            using (g)
            {
                Console.WriteLine(g.Name + " | driver " + g.Driver + " | ray tracing " + g.RayTracing + ", mesh shaders " + g.MeshShaders + ", validation " + g.Validation); Console.WriteLine("  queues: " + g.Graphics.Name + ", " + g.Compute.Name + ", " + g.ComputeHigh.Name + ", " + g.Transfer.Name);
                try { Body(g, shaderDir); if (window) { win = new VkWindow("clockmaxxer self-test", 640, 360); Window(g, win); } } catch (Exception ex) { Say("exception", false, ex.Message); }
                if (g.Fail != 0) Say("device", false, "VkResult " + g.Fail + " at " + g.FailWhere); else g.Drain();
                Say("validation layer", !g.Validation || g.ValidationErrors == 0, g.Validation ? g.ValidationErrors + " errors, " + g.ValidationWarnings + " warnings" : "off"); foreach (string t in g.ValidationText) Console.WriteLine("    " + t.Substring(0, Math.Min(600, t.Length)));
                if (win != null) win.Dispose();
            }
            Console.WriteLine(_bad == 0 ? "SELF-TEST PASSED" : "SELF-TEST FAILED: " + _bad); return _bad == 0 ? 0 : g.Fail == Vk.DEVICE_LOST ? 2 : 1;
        }
        private static uint U(VkBuf b, int i) { return unchecked((uint)Marshal.ReadInt32(b.Map, i * 4)); }

        private static void Body(VkGpu g, string dir)
        {
            Func<string, ulong> sh = e => g.Shader(Path.Combine(dir, "selftest." + e + ".spv")); const uint N = 65536;
            ulong set = g.SetLayout(true, new VkBind(Vk.U + 0, Vk.D_STORAGE_BUFFER), new VkBind(Vk.U + 1, Vk.D_STORAGE_BUFFER), new VkBind(Vk.T + 1, Vk.D_SAMPLED), new VkBind(Vk.S + 0, Vk.D_SAMPLER)), lay = g.Layout(16, Vk.SH_ALL, set);
            VkBuf dev = g.Buffer(N * 4, Vk.B_STORAGE | Vk.B_COPY_SRC | Vk.B_COPY_DST), back = g.Buffer(N * 4, Vk.B_COPY_DST, 2), up = g.Buffer(N * 4, Vk.B_COPY_SRC, 1);
            VkCmd c = g.Cmd(g.Compute), t = g.Cmd(g.Transfer), gc = g.Cmd(g.Graphics);

            // compute on one queue, copy on another, joined by a semaphore
            VkPipe p = g.ComputePipe(sh("CSPattern"), "CSPattern", lay, Vk.SH_ALL); g.Begin(c); g.Bind(c, p); g.Push(c, p, 0, new VkGpu.Writes().Buf(Vk.U, dev)); g.Constants(c, p, 77, 0, 0, 0); g.Dispatch(c, N / 64); ulong v = g.Submit(g.Compute, c, "pattern");
            g.Begin(t); g.Copy(t, dev, 0, back, 0, N * 4); g.Barrier(t, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ); v = g.Submit(g.Transfer, t, "copy", new[] { new VkWait(g.Compute, v, Vk.S_ALL) }); if (!g.Wait(g.Transfer, v, "copy")) return;
            int bad = 0; for (int i = 0; i < N; i++) if (U(back, i) != unchecked((uint)i * 2654435761u ^ 77u)) bad++; Say("compute + copy queue", bad == 0, bad + " wrong of " + N);

            VkPipe p64 = g.ComputePipe(sh("CSAtomic64"), "CSAtomic64", lay, Vk.SH_ALL); g.Begin(c); g.FullBarrier(c); g.Fill(c, dev, 0, 64, 0); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE); g.Bind(c, p64); g.Push(c, p64, 0, new VkGpu.Writes().Buf(Vk.U + 1, dev)); g.Dispatch(c, 16);
            g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(c, dev, 0, back, 0, 64); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ); if (!g.Wait(g.Compute, g.Submit(g.Compute, c, "atomic64", new[] { new VkWait(g.Transfer, v, Vk.S_ALL) }), "atomic64")) return;
            bad = 0; for (int i = 0; i < 8; i++) if (U(back, i * 2) != 5 || U(back, i * 2 + 1) != 1016 + i) bad++; Say("64-bit atomics", bad == 0, bad + " wrong of 8");

            // left half drawn with a vertex shader (green), right half with a mesh shader (red), then counted by a compute shader
            VkImg im = g.Image(64, 64, 1, Vk.F_RGBA8, Vk.U_COLOR | Vk.U_SAMPLED), ds = g.Image(64, 64, 1, Vk.F_D32S8, Vk.U_DEPTH); ulong ps = sh("PSMain");
            VkPipe gp = g.GraphicsPipe(new VkGfx { Vertex = sh("VSMain"), Fragment = ps, Colors = new[] { Vk.F_RGBA8 }, Depth = Vk.F_D32S8, Stencil = Vk.F_D32S8, DepthTest = true, DepthWrite = true, StencilTest = true, StencilPass = 2 }, lay, Vk.SH_ALL), mp = g.MeshShaders ? g.GraphicsPipe(new VkGfx { Mesh = sh("MSMain"), Fragment = ps, Colors = new[] { Vk.F_RGBA8 }, Depth = Vk.F_D32S8, Stencil = Vk.F_D32S8, DepthTest = true, DepthWrite = true }, lay, Vk.SH_ALL) : null;
            g.Begin(gc); g.Barrier(gc, im, Vk.L_UNDEFINED, Vk.L_COLOR, 0, 0, Vk.S_COLOR, Vk.A_COLOR_WRITE); g.Barrier(gc, ds, Vk.L_UNDEFINED, Vk.L_DEPTH, 0, 0, Vk.S_DEPTH, Vk.A_DEPTH_READ | Vk.A_DEPTH_WRITE);
            g.BeginRender(gc, 64, 64, new[] { im.View }, new float[] { 0, 0, 0, 1 }, ds, 1f); g.Bind(gc, gp); g.Constants(gc, gp, 0, 0, 0, 0); g.StencilRef(gc, 1); g.Draw(gc, 3); if (mp != null) { g.Bind(gc, mp); g.Constants(gc, mp, 1, 0, 0, 0); g.DrawMesh(gc, 1); } g.EndRender(gc);
            g.Barrier(gc, im, Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_ALL, Vk.A_SHADER_READ); v = g.Submit(g.Graphics, gc, "draw");
            VkPipe cp = g.ComputePipe(sh("CSCountPixels"), "CSCountPixels", lay, Vk.SH_ALL); ulong smp = g.Sampler(false, false, 0); g.Begin(c); g.FullBarrier(c); g.Fill(c, dev, 0, 8, 0); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE); g.Bind(c, cp); g.Push(c, cp, 0, new VkGpu.Writes().Buf(Vk.U, dev).Img(Vk.T + 1, im.View, Vk.L_READ).Smp(Vk.S, smp)); g.Constants(c, cp, 0, 0, 64, 64); g.Dispatch(c, 8, 8);
            g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(c, dev, 0, back, 0, 8); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ); if (!g.Wait(g.Compute, g.Submit(g.Compute, c, "count", new[] { new VkWait(g.Graphics, v, Vk.S_ALL) }), "count")) return;
            Say("graphics + depth/stencil", U(back, 0) > 900 && U(back, 0) < 1150, U(back, 0) + " green pixels, about 1024 expected"); if (mp != null) Say("mesh shader", U(back, 1) == 2048, U(back, 1) + " red pixels, 2048 expected");

            if (g.RayTracing)
            {
                float[] tri = { -10, -10, 2, 10, -10, 2, 0, 10, 2 }; Marshal.Copy(tri, 0, up.Map, 9); VkBuf vb = g.Buffer(256, Vk.B_AS_INPUT | Vk.B_ADDRESS, 1), ib = g.Buffer(256, Vk.B_AS_INPUT | Vk.B_ADDRESS, 1); Marshal.Copy(tri, 0, vb.Map, 9); ulong s1, s2; VkAs blas = g.CreateAs(false, vb.Address, 1, out s1); VkGpu.Instance(ib.Map, 0, new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0 }, 0, blas.Address); VkAs tlas = g.CreateAs(true, ib.Address, 1, out s2); VkBuf scr = g.Buffer(Math.Max(s1, s2), Vk.B_STORAGE | Vk.B_ADDRESS);
                ulong rs = g.SetLayout(true, new VkBind(Vk.U + 0, Vk.D_STORAGE_BUFFER), new VkBind(Vk.T + 0, Vk.D_AS)), rl = g.Layout(16, Vk.SH_ALL, rs); VkPipe rp = g.ComputePipe(sh("CSTrace"), "CSTrace", rl, Vk.SH_ALL);
                g.Begin(c); g.FullBarrier(c); g.BuildAs(c, false, blas, vb.Address, 1, scr); g.Barrier(c, Vk.S_AS_BUILD, Vk.A_AS_WRITE, Vk.S_AS_BUILD, Vk.A_AS_READ | Vk.A_AS_WRITE); g.BuildAs(c, true, tlas, ib.Address, 1, scr); g.Barrier(c, Vk.S_AS_BUILD, Vk.A_AS_WRITE, Vk.S_COMPUTE, Vk.A_AS_READ);
                g.Fill(c, dev, 0, 8, 0); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE); g.Bind(c, rp); g.Push(c, rp, 0, new VkGpu.Writes().Buf(Vk.U, dev).As(Vk.T, tlas)); g.Constants(c, rp, 0, 0, 0, 0); g.Dispatch(c, 64);
                g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(c, dev, 0, back, 0, 8); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ); if (!g.Wait(g.Compute, g.Submit(g.Compute, c, "trace"), "trace")) return; Say("ray tracing", U(back, 0) == 4096, U(back, 0) + " hits, 4096 expected");
            }
            ulong used, budget; g.Budget(out used, out budget); Say("memory budget", budget > 0, used / 1048576 + " of " + budget / 1048576 + " MB");
        }

        private static void Window(VkGpu g, VkWindow win)
        {
            g.CreateSwapchain(win.Hinst, win.Hwnd, win.W, win.H); const int R = 3; var cmd = new VkCmd[R]; var val = new ulong[R]; var acq = new ulong[R]; var done = new ulong[g.SwapImages.Length]; for (int i = 0; i < R; i++) { cmd[i] = g.Cmd(g.Graphics); acq[i] = g.Semaphore(); } for (int i = 0; i < done.Length; i++) done[i] = g.Semaphore();
            var sw = Stopwatch.StartNew(); int n = 0;
            for (; n < 120; n++)
            {
                int s = n % R; win.Pump(); if (!g.Wait(g.Graphics, val[s], "frame")) return; uint k; if (!g.Acquire(acq[s], out k)) return; g.Begin(cmd[s]);
                g.ImageBarrier(cmd[s], g.SwapImages[k], 1, Vk.L_UNDEFINED, Vk.L_COLOR, Vk.S_COLOR, 0, Vk.S_COLOR, Vk.A_COLOR_WRITE, 0, 1); g.BeginRender(cmd[s], g.SwapW, g.SwapH, new[] { g.SwapViews[k] }, new float[] { 0.1f, n / 120f, 0.4f, 1 }); g.EndRender(cmd[s]);
                g.ImageBarrier(cmd[s], g.SwapImages[k], 1, Vk.L_COLOR, Vk.L_PRESENT, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_NONE, 0, 0, 1); val[s] = g.Submit(g.Graphics, cmd[s], "frame", null, acq[s], done[k]); if (val[s] == 0 || !g.Present(done[k], k)) return;
            }
            Say("on-screen presentation", true, n + " frames at " + g.SwapW + "x" + g.SwapH + ", " + g.PresentModeName + ", " + (n / sw.Elapsed.TotalSeconds).ToString("F0") + " fps");
        }
    }
}
