using System;
using System.Runtime.InteropServices;

namespace Clockmaxxer
{
    // Raster stress: 4x MSAA colour + depth/stencil, fast clears, 64 pipelines plus a mesh shader every frame, resolve, and an image that goes
    // copy target -> storage (compute queue) -> render target -> texture within each frame. 5 small submissions per frame on two queues.
    //  - D24S8 is not available on AMD in Vulkan: D32S8 is used.
    //  - The resting state between submissions (COMMON in D3D12) is the shader-read layout here, so storage and render target use are real transitions.
    public static class VkRaster
    {
        private const uint W = 1920, H = 1080, N = W * H, CheckFrame = 1000; private const int R = 3;

        private static ulong Stage(uint l) { return l == Vk.L_COLOR ? Vk.S_COLOR : l == Vk.L_GENERAL ? Vk.S_COMPUTE : l == Vk.L_COPY_SRC || l == Vk.L_COPY_DST ? Vk.S_TRANSFER : Vk.S_ALL; }
        private static ulong Access(uint l) { return l == Vk.L_COLOR ? Vk.A_COLOR_READ | Vk.A_COLOR_WRITE : l == Vk.L_GENERAL ? Vk.A_SHADER_READ | Vk.A_SHADER_WRITE : l == Vk.L_COPY_SRC ? Vk.A_COPY_READ : l == Vk.L_COPY_DST ? Vk.A_COPY_WRITE : l == Vk.L_READ ? Vk.A_SHADER_READ : Vk.A_MEM_WRITE; }
        private static void Move(VkGpu g, VkCmd c, VkImg im, uint from, uint to) { g.Barrier(c, im, from, to, Stage(from), Access(from), Stage(to), Access(to)); }
        private static uint U(VkBuf b, int i) { return unchecked((uint)Marshal.ReadInt32(b.Map, i * 4)); }

        public static void Test(VkHost h)
        {
            VkGpu g = h.Gpu; if (!g.MeshShaders) throw new Exception("This test needs mesh shaders (VK_EXT_mesh_shader)");
            ulong sl = g.SetLayout(true, new VkBind(Vk.T, Vk.D_SAMPLED), new VkBind(Vk.U, Vk.D_STORAGE_IMAGE), new VkBind(Vk.U + 1, Vk.D_STORAGE_BUFFER), new VkBind(Vk.U + 2, Vk.D_STORAGE_BUFFER), new VkBind(Vk.S, Vk.D_SAMPLER)), lay = g.Layout(32, Vk.SH_ALL, sl), smp = g.Sampler(true, false, 0);
            VkImg msaa = g.Image(W, H, 1, Vk.F_RGBA8, Vk.U_COLOR | Vk.U_COPY_SRC, 4), depth = g.Image(W, H, 1, Vk.F_D32S8, Vk.U_DEPTH, 4); var res = new VkImg[2]; for (int i = 0; i < 2; i++) res[i] = g.Image(W, H, 1, Vk.F_RGBA8, Vk.U_COLOR | Vk.U_STORAGE | Vk.U_SAMPLED | Vk.U_COPY_SRC | Vk.U_COPY_DST);
            VkBuf want = g.Buffer(N * 4, Vk.B_STORAGE), cnt = g.Buffer(256, Vk.B_STORAGE | Vk.B_COPY_SRC | Vk.B_COPY_DST), back = g.Buffer(256, Vk.B_COPY_DST, 2);

            // stencil write, 64 different pipelines (8 pixel shaders, 4 blend modes, 2 stencil tests, 3 cull modes), mesh shader, compute, overlay
            ulong vs = h.Module("raster.VSMain"); var ps = new ulong[8]; for (int i = 0; i < 8; i++) ps[i] = h.Module("raster.PSMain" + i); var col = new[] { Vk.F_RGBA8 };
            Func<ulong, string, int, int, uint, VkGfx> gfx = (frag, entry, blend, ds, cull) => new VkGfx
            {   // ds 1: stencil always/replace, 2: equal/keep, 3: not equal/increment
                Vertex = vs, Fragment = frag, FragmentEntry = entry, Colors = col, Depth = Vk.F_D32S8, Stencil = Vk.F_D32S8, Samples = 4, Blend = blend, Cull = cull, DepthTest = true, DepthWrite = ds != 3, DepthCompare = ds == 2 ? 3u : 1u,
                StencilTest = true, StencilCompare = ds == 1 ? 7u : ds == 2 ? 2u : 5u, StencilPass = ds == 1 ? 2u : ds == 2 ? 0u : 3u
            };
            VkPipe mask = g.GraphicsPipe(gfx(h.Module("raster.PSStencil"), "PSStencil", 0, 1, 0), lay, Vk.SH_ALL); var pipe = new VkPipe[64];
            for (int p = 0; p < 64; p++) { pipe[p] = g.GraphicsPipe(gfx(ps[p & 7], "PSMain" + (p & 7), (p >> 3) & 3, 2 + ((p >> 5) & 1), (uint)(p % 3)), lay, Vk.SH_ALL); if ((p & 7) == 7 && !h.Alive()) return; }
            VkGfx mg = gfx(h.Module("raster.PSMesh"), "PSMesh", 0, 2, 0); mg.Vertex = 0; mg.Mesh = h.Module("raster.MSMain"); VkPipe mesh = g.GraphicsPipe(mg, lay, Vk.SH_ALL);
            VkPipe over = g.GraphicsPipe(new VkGfx { Vertex = h.Module("raster.VSOverlay"), VertexEntry = "VSOverlay", Fragment = h.Module("raster.PSOverlay"), FragmentEntry = "PSOverlay", Colors = col, Blend = 1 }, lay, Vk.SH_ALL);
            VkPipe post = g.ComputePipe(h.Module("raster.CSPost"), "CSPost", lay, Vk.SH_ALL), sharp = g.ComputePipe(h.Module("raster.CSSharpen"), "CSSharpen", lay, Vk.SH_ALL), cmp = g.ComputePipe(h.Module("raster.CSCheck"), "CSCheck", lay, Vk.SH_ALL);

            var d0 = new VkCmd[R]; var d1 = new VkCmd[R]; var d2 = new VkCmd[R]; var c0 = new VkCmd[R]; var c1 = new VkCmd[R]; var show = new VkCmd[R]; var acq = new ulong[R]; var gv = new ulong[R]; var cv = new ulong[R];
            for (int i = 0; i < R; i++) { d0[i] = g.Cmd(g.Graphics); d1[i] = g.Cmd(g.Graphics); d2[i] = g.Cmd(g.Graphics); show[i] = g.Cmd(g.Graphics); c0[i] = g.Cmd(g.Compute); c1[i] = g.Cmd(g.Compute); }
            ulong[] done = null; if (h.Window != null) { done = new ulong[g.SwapImages.Length]; for (int i = 0; i < done.Length; i++) done[i] = g.Semaphore(); for (int i = 0; i < R; i++) acq[i] = g.Semaphore(); }
            VkCmd wipe = g.Cmd(g.Graphics), look = g.Cmd(g.Compute); ulong wipeV = 0, lookV = 0; bool pending = false; float[] black = { 0, 0, 0, 1 }; int slot = 0, s = 0; long frames = 0;
            Func<VkQ, VkWait[]> after = q => new[] { new VkWait(q, q.Value, Vk.S_ALL) }; // everything submitted to the other queue so far

            VkCmd init = g.Cmd(g.Graphics); g.Begin(init); g.Barrier(init, msaa, Vk.L_UNDEFINED, Vk.L_COLOR, 0, 0, Vk.S_COLOR, Vk.A_COLOR_READ | Vk.A_COLOR_WRITE); g.Barrier(init, depth, Vk.L_UNDEFINED, Vk.L_DEPTH, 0, 0, Vk.S_DEPTH, Vk.A_DEPTH_READ | Vk.A_DEPTH_WRITE); if (g.Submit(g.Graphics, init, "init") == 0) return;

            Func<uint, bool> render = f =>
            {
                s = slot++ % R; if (!g.Wait(g.Graphics, gv[s], "frame (graphics)") || !g.Wait(g.Compute, cv[s], "frame (compute)")) return false;
                int cur = (int)(f & 1); VkImg to = res[cur], old = res[cur ^ 1]; var k = new uint[] { f, 0, (uint)(cur ^ 1), (uint)cur, W, H, 0, 0 };

                // 1 (graphics): fast clears, stencil write, pipelines 1-32
                VkCmd c = d0[s]; if (!g.Begin(c)) return false; g.FullBarrier(c); Move(g, c, old, Vk.L_READ, Vk.L_READ); g.BeginRender(c, W, H, new[] { msaa.View }, black, depth, 1f);
                g.Bind(c, mask); g.Push(c, mask, 0, new VkGpu.Writes().Img(Vk.T, old.View, Vk.L_READ).Smp(Vk.S, smp)); g.StencilRef(c, 1); g.Constants(c, mask, k); g.Draw(c, 32 * 6);
                for (uint p = 0; p < 32; p++) { g.Bind(c, pipe[p]); g.StencilRef(c, 1); k[1] = p; g.Constants(c, pipe[p], k); g.Draw(c, 12 * 6); }
                g.EndRender(c); if (g.Submit(g.Graphics, c, "clears and pipelines 1-32", after(g.Compute)) == 0) return false;

                // 2 (graphics): pipelines 33-64, mesh shader, resolve
                c = d1[s]; if (!g.Begin(c)) return false; g.FullBarrier(c); g.BeginRender(c, W, H, new[] { msaa.View }, null, depth);
                for (uint p = 32; p < 64; p++) { g.Bind(c, pipe[p]); if (p == 32) g.Push(c, pipe[p], 0, new VkGpu.Writes().Img(Vk.T, old.View, Vk.L_READ).Smp(Vk.S, smp)); g.StencilRef(c, 1); k[1] = p; g.Constants(c, pipe[p], k); g.Draw(c, 12 * 6); }
                g.Bind(c, mesh); g.StencilRef(c, 1); k[1] = 64; g.Constants(c, mesh, k); g.DrawMesh(c, 256); g.EndRender(c); // 256 groups * 32 triangles
                Move(g, c, msaa, Vk.L_COLOR, Vk.L_COPY_SRC); Move(g, c, to, Vk.L_READ, Vk.L_COPY_DST); g.Resolve(c, msaa, to); Move(g, c, msaa, Vk.L_COPY_SRC, Vk.L_COLOR); Move(g, c, to, Vk.L_COPY_DST, Vk.L_READ);
                if (g.Submit(g.Graphics, c, "pipelines 33-64, mesh shader, resolve") == 0) return false;

                // 3 (compute): blend with the previous image, in place
                c = c0[s]; if (!g.Begin(c)) return false; g.FullBarrier(c); Move(g, c, to, Vk.L_READ, Vk.L_GENERAL); g.Bind(c, post); g.Push(c, post, 0, new VkGpu.Writes().Img(Vk.T, old.View, Vk.L_READ).Img(Vk.U, to.View, Vk.L_GENERAL)); g.Constants(c, post, k); g.Dispatch(c, (W + 7) / 8, (H + 7) / 8);
                if (g.Submit(g.Compute, c, "blend pass", after(g.Graphics)) == 0) return false;

                // 4 (compute): sharpen, in place
                c = c1[s]; if (!g.Begin(c)) return false; g.FullBarrier(c); g.Bind(c, sharp); g.Push(c, sharp, 0, new VkGpu.Writes().Img(Vk.T, old.View, Vk.L_READ).Img(Vk.U, to.View, Vk.L_GENERAL)); g.Constants(c, sharp, k); g.Dispatch(c, (W + 7) / 8, (H + 7) / 8); Move(g, c, to, Vk.L_GENERAL, Vk.L_READ);
                if ((cv[s] = g.Submit(g.Compute, c, "sharpen pass")) == 0) return false;

                // 5 (graphics): the same image as a render target
                c = d2[s]; if (!g.Begin(c)) return false; g.FullBarrier(c); Move(g, c, to, Vk.L_READ, Vk.L_COLOR); g.BeginRender(c, W, H, new[] { to.View }, null); g.Bind(c, over); g.Push(c, over, 0, new VkGpu.Writes().Img(Vk.T, old.View, Vk.L_READ).Smp(Vk.S, smp)); g.Constants(c, over, k); g.Draw(c, 3); g.EndRender(c); Move(g, c, to, Vk.L_COLOR, Vk.L_READ);
                if ((gv[s] = g.Submit(g.Graphics, c, "overlay pass", after(g.Compute))) == 0) return false; frames++; return true;
            };

            // Clears the history, renders two fixed frames through the normal path, then stores (store = 1) or compares the result on the compute queue.
            // Leaves res[1] as the newest image, so the next frame number must be even.
            Func<uint, bool> check = store =>
            {
                if (!g.Wait(g.Graphics, wipeV, "check") || !g.Wait(g.Compute, lookV, "check") || !g.Begin(wipe)) return false; g.FullBarrier(wipe);
                foreach (VkImg im in res) { g.Barrier(wipe, im, Vk.L_UNDEFINED, Vk.L_COLOR, Vk.S_ALL, Vk.A_MEM_WRITE, Vk.S_COLOR, Vk.A_COLOR_READ | Vk.A_COLOR_WRITE); g.BeginRender(wipe, W, H, new[] { im.View }, black); g.EndRender(wipe); Move(g, wipe, im, Vk.L_COLOR, Vk.L_READ); }
                if ((wipeV = g.Submit(g.Graphics, wipe, "check (clear)", after(g.Compute))) == 0 || !render(CheckFrame) || !render(CheckFrame + 1)) return false;
                for (int i = 0; i < 3; i++) Marshal.WriteInt32(back.Map, i * 4, 0); if (!g.Begin(look)) return false; g.FullBarrier(look); g.Fill(look, cnt, 0, 16, 0); g.Barrier(look, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE);
                g.Bind(look, cmp); g.Push(look, cmp, 0, new VkGpu.Writes().Img(Vk.T, res[1].View, Vk.L_READ).Buf(Vk.U + 1, want).Buf(Vk.U + 2, cnt)); g.Constants(look, cmp, 0, 0, 0, 0, W, H, store, 0); g.Dispatch(look, (W + 7) / 8, (H + 7) / 8);
                g.Barrier(look, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(look, cnt, 0, back, 0, 16); g.Barrier(look, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ);
                return pending = (lookV = g.Submit(g.Compute, look, "check (compare)", after(g.Graphics))) != 0;
            };
            Func<bool> collect = () => { if (!pending) return true; if (!g.Wait(g.Compute, lookV, "check")) return false; pending = false; h.Result(U(back, 1) != N ? N : U(back, 0), "image of two fixed frames"); return true; };
            // Not part of the workload: shows the newest image in the window, about 60 times per second.
            Func<VkImg, bool> present = im =>
            {
                uint n; if (!g.Acquire(acq[s], out n) || !g.Begin(show[s])) return false; VkCmd c = show[s]; g.FullBarrier(c); Move(g, c, im, Vk.L_READ, Vk.L_COPY_SRC); g.ImageBarrier(c, g.SwapImages[n], 1, Vk.L_UNDEFINED, Vk.L_COPY_DST, Vk.S_COLOR, 0, Vk.S_TRANSFER, Vk.A_COPY_WRITE, 0, 1); g.Blit(c, im, g.SwapImages[n], g.SwapW, g.SwapH, true);
                g.ImageBarrier(c, g.SwapImages[n], 1, Vk.L_COPY_DST, Vk.L_PRESENT, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_NONE, 0, 0, 1); Move(g, c, im, Vk.L_COPY_SRC, Vk.L_READ); return (gv[s] = g.Submit(g.Graphics, c, "present", null, acq[s], done[n])) != 0 && g.Present(done[n], n);
            };

            h.Phase = "Reference"; bool checks = true; if (!check(1) || !g.Wait(g.Compute, lookV, "reference")) return; pending = false;
            if (U(back, 1) != N || U(back, 2) < N / 10) throw new Exception("reference image is not usable: " + U(back, 1) + " pixels stored, " + U(back, 2) + " lit, of " + N);
            for (int i = 0; i < 4 && checks; i++) { if (!check(0) || !g.Wait(g.Compute, lookV, "reference")) return; pending = false; if (U(back, 1) != N) throw new Exception("compare pass did not cover the image"); if (U(back, 0) != 0) { checks = false; h.Note("Image check  : OFF, the same two frames gave " + U(back, 0) + " different pixels before the load started"); } }

            h.StartClock(); h.Phase = "Raster"; uint frame = 0; double nextCheck = h.Now + 0.5, nextShow = 0, t0 = h.Now; frames = 0;
            while (h.Alive())
            {
                if (checks && h.Now >= nextCheck && (frame & 1) == 0) { nextCheck = h.Now + 2; if (!collect() || !check(0)) break; }
                if (!render(frame)) break; if (done != null && h.Now >= nextShow) { nextShow = h.Now + 1 / 60.0; if (!present(res[frame & 1])) break; }
                frame++; h.Frame();
            }
            collect(); h.Note(string.Format("Raster       : {0} frames ({1:F1} per second), {2} submissions, {3} pipeline switches", frames, frames / Math.Max(0.001, h.Now - t0), frames * 5, frames * 66));
        }
    }
}
