using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Clockmaxxer
{
    public sealed partial class VkGpu
    {
        private delegate void D_ueFormat(IntPtr pd, uint format, IntPtr props);
        // True when images of this format can be sampled with linear filtering.
        public bool UeLinearFilter(uint format) { using (var a = new VkArena()) { IntPtr p = a.Mem(16); Fn<D_ueFormat>("vkGetPhysicalDeviceFormatProperties")(_pd, format, p); return (Marshal.ReadInt32(p, 4) & 0x1000) != 0; } }
        // Smaller viewport inside the current render area (y up, like BeginRender).
        public void UeViewport(VkCmd c, uint w, uint h) { using (var a = new VkArena()) { IntPtr v = a.Mem(24); VkArena.F(v, 0, 0, h, w, -(float)h, 0, 1); Fn<D_vp>("vkCmdSetViewport")(c.Handle, 0, 1, v); Fn<D_vp>("vkCmdSetScissor")(c.Handle, 0, 1, a.U32s(0, 0, w, h)); } }
    }

    // UE5-style 4K frame: GPU culling + indirect draws, 64-bit atomic software raster, shadow map, 4-target G-buffer with 64 streamed
    // 4K BC7 textures, async ray-traced GI, compute lighting, async bloom + temporal pass, present.
    // Eight submissions per frame on the graphics, compute and transfer queues, joined by timeline semaphores.
    // All work is bounded and every shared resource is synchronised, so a hang is not caused by an endless shader or a race.
    public static class VkUe
    {
        private sealed class Engine
        {
            private const uint UW = 3840, UH = 2160, ShadowSize = 4096, TexSize = 4096, MaxClusters = 32768, Sec = 65536, Block = Sec * 3, CheckUints = Sec * 2 + 16384;
            private const int R = 3, TexCount = 64, TexSets = 4, PerSet = TexCount / TexSets, TexMips = 11, BloomMips = 6, NumInst = 64, NumTris = 16384;
            private const ulong CopyBytes = 256UL << 20, LoadRegion = 16UL << 20;
            private const uint CopyUints = (uint)(CopyBytes / 4);

            private readonly VkHost _h; private readonly VkGpu g; private readonly VkQ Q, A, T;
            private readonly ulong _lay, _aniso, _linear, _shadowSmp;
            private readonly VkImg[] _gb = new VkImg[4], _hist = new VkImg[2], _tex = new VkImg[TexCount]; private readonly VkImg _depth, _shadow, _hdr, _bloom;
            private readonly VkBuf[] _gi = new VkBuf[R], _inst = new VkBuf[R + 1], _tlasScratch = new VkBuf[R + 1]; private readonly VkBuf _args, _vis, _src, _dst, _load, _check, _cnt, _back, _verts, _blasScratch;
            private readonly VkAs[] _tlas = new VkAs[R + 1]; private readonly VkAs _blas; // one top level per frame in flight, plus a fixed one for the checks
            private readonly ulong[] _sets = new ulong[TexSets];
            private readonly VkPipe _pReset, _pCull, _pVisClear, _pSw, _pGi, _pLight, _pBloom, _pTaa, _pShadow, _pGeo, _pBoom, _pTone, _pRt, _pFp, _pLds, _pScalar, _pPoison, _pCompare, _pFill, _pCopyCheck;
            private readonly VkCmd[] _cd = new VkCmd[R * 5], _ca = new VkCmd[R * 2], _cc = new VkCmd[R]; private readonly ulong[] _vd = new ulong[R], _va = new ulong[R], _vc = new ulong[R], _acq = new ulong[R]; private readonly ulong[] _done;
            private ulong _prevAsync, _prevCopy; private int _slot; private uint _f, _checksPending, _copyChecksPending; private readonly uint[] _k = new uint[12];

            public double Scale = 0.25, Res = 1.0;  // Res: internal render scale; low values keep power down so clocks can rise
            public uint Particles, Filler;          // explosion quads over the lit scene; narrow-shader iterations after each frame
            public long Frames, Submissions, QueueWaits;

            private const ulong CS = Vk.S_COMPUTE, RD = Vk.A_SHADER_READ, WR = Vk.A_SHADER_WRITE;
            private static VkGpu.Writes W() { return new VkGpu.Writes(); }
            private static VkWait On(VkQ q, ulong v) { return new VkWait(q, v, Vk.S_ALL); }

            // ---- setup ------------------------------------------------------------------------------
            public Engine(VkHost h)
            {
                _h = h; g = h.Gpu; Q = g.Graphics; A = g.Compute; T = g.Transfer; if (!g.RayTracing) throw new Exception("This test needs ray tracing support");
                var b0 = new List<VkBind>(); b0.Add(new VkBind(Vk.T, Vk.D_AS)); for (uint i = 1; i <= 3; i++) b0.Add(new VkBind(Vk.T + i, Vk.D_STORAGE_BUFFER)); for (uint i = 4; i <= 13; i++) b0.Add(new VkBind(Vk.T + i, Vk.D_SAMPLED));
                foreach (uint i in new uint[] { 0, 1, 2, 4 }) b0.Add(new VkBind(Vk.U + i, Vk.D_STORAGE_BUFFER)); b0.Add(new VkBind(Vk.U + 3, Vk.D_STORAGE_IMAGE)); for (uint i = 0; i < 3; i++) b0.Add(new VkBind(Vk.S + i, Vk.D_SAMPLER));
                var texBind = new VkBind(Vk.T, Vk.D_SAMPLED, PerSet); ulong texLay = g.SetLayout(false, texBind); _lay = g.Layout(48, Vk.SH_ALL, g.SetLayout(true, b0.ToArray()), texLay);
                _aniso = g.Sampler(true, true, 16); _linear = g.Sampler(true, false, 0); _shadowSmp = _linear; if (!g.UeLinearFilter(Vk.F_D32)) { _shadowSmp = g.Sampler(false, false, 0); h.Note("Shadow map  : no linear filtering of depth images on this GPU, nearest is used"); }

                uint[] gf = { Vk.F_RGB10A2, Vk.F_RGBA8, Vk.F_RGBA16F, Vk.F_RG16F }; for (int i = 0; i < 4; i++) _gb[i] = g.Image(UW, UH, 1, gf[i], Vk.U_COLOR | Vk.U_SAMPLED);
                _depth = g.Image(UW, UH, 1, Vk.F_D32, Vk.U_DEPTH | Vk.U_SAMPLED); _shadow = g.Image(ShadowSize, ShadowSize, 1, Vk.F_D32, Vk.U_DEPTH | Vk.U_SAMPLED); _hdr = g.Image(UW, UH, 1, Vk.F_RGBA16F, Vk.U_COLOR | Vk.U_SAMPLED | Vk.U_STORAGE);
                for (int i = 0; i < 2; i++) _hist[i] = g.Image(UW, UH, 1, Vk.F_RGBA16F, Vk.U_SAMPLED | Vk.U_STORAGE | Vk.U_COPY_DST); _bloom = g.Image(UW / 2, UH / 2, BloomMips, Vk.F_RGBA16F, Vk.U_SAMPLED | Vk.U_STORAGE | Vk.U_COPY_DST);
                for (int i = 0; i < TexCount; i++) _tex[i] = g.Image(TexSize, TexSize, TexMips, Vk.F_BC7, Vk.U_SAMPLED | Vk.U_COPY_DST);
                // One descriptor set per group of 16 textures. A frame binds only its own group, never the one being uploaded.
                for (int s = 0; s < TexSets; s++) { _sets[s] = g.Set(texLay, texBind); VkGpu.Writes w = W(); for (uint i = 0; i < PerSet; i++) w.Img(Vk.T, _tex[s * PerSet + (int)i].View, Vk.L_READ, i); g.Update(_sets[s], w); }

                for (int i = 0; i < R; i++) _gi[i] = g.Buffer(960UL * 540 * 16, Vk.B_STORAGE); _args = g.Buffer(256 + MaxClusters * 16UL, Vk.B_STORAGE | Vk.B_INDIRECT); _vis = g.Buffer((ulong)UW * UH * 8, Vk.B_STORAGE | Vk.B_COPY_DST | Vk.B_COPY_SRC);
                _src = g.Buffer(CopyBytes, Vk.B_STORAGE | Vk.B_COPY_SRC); _dst = g.Buffer(CopyBytes, Vk.B_STORAGE | Vk.B_COPY_DST); _load = g.Buffer(LoadRegion * R, Vk.B_STORAGE);
                _check = g.Buffer(Block * (1 + R) * 4UL, Vk.B_STORAGE | Vk.B_COPY_DST | Vk.B_COPY_SRC); _cnt = g.Buffer(256, Vk.B_STORAGE | Vk.B_COPY_DST | Vk.B_COPY_SRC); _back = g.Buffer(256 + Sec * 4, Vk.B_COPY_DST, 2);

                _pReset = Cs("CSReset"); _pCull = Cs("CSCull"); _pVisClear = Cs("CSVisClear"); _pSw = Cs("CSSwRaster"); _pGi = Cs("CSGi"); _pLight = Cs("CSLight"); _pBloom = Cs("CSBloom"); _pTaa = Cs("CSTaa");
                _pRt = Cs("CSRt"); _pFp = Cs("CSFp16"); _pLds = Cs("CSLds"); _pScalar = Cs("CSScalar"); _pPoison = Cs("CSPoison"); _pCompare = Cs("CSCompare"); _pFill = Cs("CSFill"); _pCopyCheck = Cs("CSCopyCheck");
                _pShadow = Gfx("VSShadow", null, new uint[0], true, false); _pGeo = Gfx("VSGeo", "PSGeo", gf, true, false); _pBoom = Gfx("VSBoom", "PSBoom", new[] { Vk.F_RGBA16F }, false, true); _pTone = Gfx("VSTone", "PSTone", new[] { g.SwapFormat }, false, false);

                for (int i = 0; i < R * 5; i++) _cd[i] = g.Cmd(Q); for (int i = 0; i < R * 2; i++) _ca[i] = g.Cmd(A); for (int i = 0; i < R; i++) { _cc[i] = g.Cmd(T); _acq[i] = g.Semaphore(); }
                _done = new ulong[g.SwapImages.Length]; for (int i = 0; i < _done.Length; i++) _done[i] = g.Semaphore();

                // ray tracing scene: 64 instances of a 16K triangle cloud
                var v = new float[NumTris * 9]; var rng = new Random(42);
                for (int t = 0; t < NumTris; t++) { float cx = (float)(rng.NextDouble() * 40 - 20), cy = (float)(rng.NextDouble() * 40 - 20), cz = (float)(rng.NextDouble() * 40 - 20); for (int k = 0; k < 3; k++) { int b = (t * 3 + k) * 3; v[b] = cx + (float)(rng.NextDouble() * 2.5 - 1.25); v[b + 1] = cy + (float)(rng.NextDouble() * 2.5 - 1.25); v[b + 2] = cz + (float)(rng.NextDouble() * 2.5 - 1.25); } }
                _verts = g.Buffer((ulong)v.Length * 4, Vk.B_AS_INPUT | Vk.B_ADDRESS, 1); Marshal.Copy(v, 0, _verts.Map, v.Length); ulong ss; _blas = g.CreateAs(false, _verts.Address, NumTris, out ss); _blasScratch = g.Buffer(ss, Vk.B_STORAGE | Vk.B_ADDRESS);
                for (int t = 0; t <= R; t++) { _inst[t] = g.Buffer(NumInst * 64, Vk.B_AS_INPUT | Vk.B_ADDRESS, 1); WriteInstances(t, 0); _tlas[t] = g.CreateAs(true, _inst[t].Address, NumInst, out ss); _tlasScratch[t] = g.Buffer(ss, Vk.B_STORAGE | Vk.B_ADDRESS); }
            }
            private VkPipe Cs(string e) { return g.ComputePipe(_h.Module("ue." + e), e, _lay, Vk.SH_ALL); }
            private VkPipe Gfx(string vs, string ps, uint[] colors, bool depth, bool additive)
            {
                var d = new VkGfx { Vertex = _h.Module("ue." + vs), VertexEntry = vs, Colors = colors, Blend = additive ? 2 : 0, DepthTest = depth, DepthWrite = depth, Depth = depth ? Vk.F_D32 : 0 }; if (ps != null) { d.Fragment = _h.Module("ue." + ps); d.FragmentEntry = ps; } return g.GraphicsPipe(d, _lay, Vk.SH_ALL);
            }
            // Only call when the GPU has finished with this slot's instances.
            private void WriteInstances(int t, float time)
            {
                var f = new float[12];
                for (int i = 0; i < NumInst; i++)
                {
                    float a = time * (0.4f + (i % 7) * 0.13f), c = (float)Math.Cos(a), s = (float)Math.Sin(a);
                    f[0] = c; f[1] = 0; f[2] = s; f[3] = ((i % 4) - 1.5f) * 14f + (float)Math.Sin(a * 0.7f) * 3f; f[4] = 0; f[5] = 1; f[6] = 0; f[7] = (((i / 4) % 4) - 1.5f) * 14f; f[8] = -s; f[9] = 0; f[10] = c; f[11] = ((i / 16) - 1.5f) * 14f;
                    VkGpu.Instance(_inst[t].Map, i, f, (uint)i, _blas.Address);
                }
            }

            // Builds the scene, gives every image defined contents, makes the reference results and checks them. False = GPU failure.
            public bool Prepare()
            {
                VkCmd c = _cd[0]; if (!g.Begin(c)) return false;
                g.BuildAs(c, false, _blas, _verts.Address, NumTris, _blasScratch); g.Barrier(c, Vk.S_AS_BUILD, Vk.A_AS_WRITE, Vk.S_AS_BUILD, Vk.A_AS_READ | Vk.A_AS_WRITE); for (int t = 0; t <= R; t++) g.BuildAs(c, true, _tlas[t], _inst[t].Address, NumInst, _tlasScratch[t]);
                g.Fill(c, _vis, 0, _vis.Size, 0); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); // zeros, copied into the images that are not render targets
                foreach (VkImg im in new[] { _hist[0], _hist[1], _bloom }) { g.Barrier(c, im, Vk.L_UNDEFINED, Vk.L_COPY_DST, 0, 0, Vk.S_TRANSFER, Vk.A_COPY_WRITE); for (uint m = 0; m < im.Mips; m++) g.Copy(c, _vis, 0, im, m); g.Barrier(c, im, Vk.L_COPY_DST, Vk.L_READ, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_ALL, Vk.A_MEM_READ); }
                VkImg[] col = { _gb[0], _gb[1], _gb[2], _gb[3], _hdr }; var views = new ulong[5]; for (int i = 0; i < 5; i++) { views[i] = col[i].View; g.Barrier(c, col[i], Vk.L_UNDEFINED, Vk.L_COLOR, 0, 0, Vk.S_COLOR, Vk.A_COLOR_WRITE); }
                foreach (VkImg im in new[] { _depth, _shadow }) g.Barrier(c, im, Vk.L_UNDEFINED, Vk.L_DEPTH, 0, 0, Vk.S_DEPTH, Vk.A_DEPTH_READ | Vk.A_DEPTH_WRITE);
                g.BeginRender(c, UW, UH, views, new float[4], _depth, 1f); g.EndRender(c); g.BeginRender(c, ShadowSize, ShadowSize, null, null, _shadow, 1f); g.EndRender(c);
                foreach (VkImg im in col) g.Barrier(c, im, Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_ALL, Vk.A_MEM_READ); foreach (VkImg im in new[] { _depth, _shadow }) g.Barrier(c, im, Vk.L_DEPTH, Vk.L_READ, Vk.S_DEPTH, Vk.A_DEPTH_WRITE, Vk.S_ALL, Vk.A_MEM_READ);
                g.FullBarrier(c); ulong v = g.Submit(Q, c, "Scene"); if (v == 0 || !g.Wait(Q, v, "Scene")) return false; _h.Alive();

                // Reference results. Marked first, so results that were never written cannot pass as a reference.
                c = _ca[0]; if (!g.Begin(c)) return false; g.Fill(c, _check, 0, _check.Size, 0x5AFE5AFE); g.Fill(c, _cnt, 0, 256, 0); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, CS, RD | WR);
                g.Bind(c, _pFill); g.Push(c, _pFill, 0, W().Buf(Vk.U, _src)); g.Dispatch(c, CopyUints / 32 / 64); Checks(c, 0); v = g.Submit(A, c, "Reference", new[] { On(Q, v) }); if (v == 0 || !g.Wait(A, v, "Reference")) return false;
                c = _cc[0]; if (!g.Begin(c)) return false; g.Copy(c, _src, 0, _dst, 0, CopyBytes); v = g.Submit(T, c, "Initial copy", new[] { On(A, v) }); if (v == 0 || !g.Wait(T, v, "Initial copy")) return false;
                c = _ca[0]; if (!g.Begin(c)) return false; g.FullBarrier(c); PoisonedChecks(c, 1);
                g.Barrier(c, CS, WR, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(c, _check, 0, _back, 256, Sec * 4); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ);
                v = g.Submit(A, c, "Reference recheck", new[] { On(T, v) }); if (v == 0 || !g.Wait(A, v, "Reference recheck")) return false;
                int hits = 0; for (int i = 0; i < Sec / 4; i++) { float w = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(_back.Map, 256 + i * 16 + 12)), 0); if (w > 0 && w <= 4) hits++; } if (hits < Sec / 16) throw new Exception("The ray tracing reference has only " + hits + " rays that hit something, so it would not test anything");
                if (!Verify()) return false; if (_h.Mismatches != 0) throw new Exception("Results differ while the GPU is idle, so checks would not be reliable");

                for (int i = 0; i < TexCount; i += 4) // fill every texture before first use
                {
                    c = _cc[0]; if (!g.Begin(c)) return false; for (int k = i; k < i + 4; k++) Upload(c, k, (uint)k, Vk.L_UNDEFINED); v = g.Submit(T, c, "Texture fill", new[] { On(A, A.Value) }); if (v == 0 || !g.Wait(T, v, "Texture fill")) return false; _h.Alive();
                }
                for (int i = 0; i < R; i++) { _vd[i] = Q.Value; _va[i] = A.Value; _vc[i] = T.Value; } _prevAsync = A.Value; _prevCopy = T.Value; return true;
            }

            // ---- recording helpers ------------------------------------------------------------------
            private void Upload(VkCmd c, int tex, uint variant, uint from)
            {
                VkImg im = _tex[tex]; ulong off = (variant % 8) * 24UL * 1024 * 1024; // random bits are valid BC7 blocks
                g.Barrier(c, im, from, Vk.L_COPY_DST, Vk.S_TRANSFER, 0, Vk.S_TRANSFER, Vk.A_COPY_WRITE);
                for (uint m = 0; m < TexMips; m++) { ulong n = (TexSize >> (int)m) / 4; g.Copy(c, _src, off, im, m); off = (off + n * n * 16 + 511) & ~511UL; }
                g.Barrier(c, im, Vk.L_COPY_DST, Vk.L_READ, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_ALL, Vk.A_MEM_READ);
            }
            private void Run(VkCmd c, VkPipe p, VkGpu.Writes w, uint x, uint y = 1) { g.Bind(c, p); g.Push(c, p, 0, w); g.Constants(c, p, _k); g.Dispatch(c, x, y); }
            private void Fixed(VkCmd c, VkPipe p, VkGpu.Writes w, uint groups, uint iters, uint seed, uint mask, uint bas) { g.Bind(c, p); g.Push(c, p, 0, w); g.Constants(c, p, 0, 0, 0, 0, iters, 0, 0, seed, mask, bas, 0, 0); g.Dispatch(c, groups); }
            private void Shared(VkCmd c) { g.Barrier(c, CS, WR, CS, RD | WR); }
            // Fixed-input RT / FP16 / LDS work whose output must be bit-identical every time. block 0 = reference.
            private void Checks(VkCmd c, uint block)
            {
                ulong o = block * (ulong)Block * 4, sec = Sec * 4;
                Fixed(c, _pRt, W().As(Vk.T, _tlas[R]).Buf(Vk.U + 2, _check, o, sec), 512, 4, 777, 16383, 0); Fixed(c, _pFp, W().Buf(Vk.U + 2, _check, o + sec, sec), 512, 96, 778, 16383, 0); Fixed(c, _pLds, W().Buf(Vk.U, _check, o + 2 * sec, sec), 256, 32, 779, 16383, 0);
            }
            // Overwrites the old (correct) results first, so a check that silently does nothing is caught too.
            private void PoisonedChecks(VkCmd c, uint block)
            {
                Fixed(c, _pPoison, W().Buf(Vk.U, _check), CheckUints / 64, 0, 0, 0, block * Block); Shared(c); Checks(c, block); Shared(c);
                Fixed(c, _pCompare, W().Buf(Vk.U, _check).Buf(Vk.U + 4, _cnt), CheckUints / 64, 0, 0, 0, block * Block); Shared(c); _checksPending++;
            }
            private ulong Submit(VkQ q, VkCmd c, string what, VkWait[] waits, ulong bw = 0, ulong bs = 0) { Submissions++; foreach (VkWait w in waits) if (w.Queue != q) QueueWaits++; return g.Submit(q, c, what, waits, bw, bs); }

            // Reads the counters filled since the last call, checks the copied data, and resets the counters.
            public bool Verify()
            {
                if (!g.Drain()) return false; VkCmd c = _ca[0]; if (!g.Begin(c)) return false; g.FullBarrier(c);
                Fixed(c, _pCopyCheck, W().Buf(Vk.T + 3, _dst).Buf(Vk.U + 4, _cnt), CopyUints / 32 / 64, 0, 0, 0, 0); _copyChecksPending++;
                g.Barrier(c, CS, WR, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(c, _cnt, 0, _back, 0, 32); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_READ | Vk.A_COPY_WRITE, Vk.S_TRANSFER, Vk.A_COPY_WRITE); g.Fill(c, _cnt, 0, 32, 0); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST | CS, Vk.A_HOST_READ | RD | WR);
                ulong v = g.Submit(A, c, "Result check", new[] { On(Q, Q.Value), On(T, T.Value) }); if (v == 0 || !g.Wait(A, v, "Result check")) return false;
                string[] names = { "ray tracing", "half-precision math", "groupshared atomics", "copied data" }; uint[] per = { Sec, Sec, 16384, CopyUints };
                for (int i = 0; i < 4; i++)
                {
                    uint want = unchecked(per[i] * (i == 3 ? _copyChecksPending : _checksPending)), wrong = unchecked((uint)Marshal.ReadInt32(_back.Map, i * 4)), compared = unchecked((uint)Marshal.ReadInt32(_back.Map, 16 + i * 4));
                    if (want == 0 && compared == 0) continue; // no check was due in this block
                    if (compared != want) _h.Note("Check count  : " + names[i] + " compared " + compared + " values, expected " + want);
                    _h.Result(compared != want ? Math.Max(1L, wrong) : wrong, names[i]);
                }
                _checksPending = _copyChecksPending = 0; return true;
            }

            // ---- one frame --------------------------------------------------------------------------
            public bool Frame(double load, double rtLoad, bool verify)
            {
                int s = _slot; _slot = (_slot + 1) % R; if (!g.Wait(Q, _vd[s], "Graphics") || !g.Wait(A, _va[s], "Compute") || !g.Wait(T, _vc[s], "Copy")) return false;
                uint f = _f++; int cur = (int)(f & 1), prev = cur ^ 1, set = (int)(f % TexSets); double k = Scale * load;
                uint rw = Math.Max(256u, Math.Min(UW, (uint)(UW * Res)) & ~127u), rh = Math.Max(128u, Res >= 1 ? UH : (uint)(UH * Res) & ~63u), clusters = (uint)Math.Max(256, Math.Min(MaxClusters, 16384 * k)) & ~63u;
                Array.Clear(_k, 0, _k.Length); _k[0] = f; _k[1] = clusters; _k[2] = rw; _k[3] = rh;
                VkWait oldQ = On(Q, _vd[s]), oldA = On(A, _va[s]), oldT = On(T, _vc[s]); // this slot's previous frame: already finished, but the GPU needs the memory dependency as well

                // COPY: stream two textures into the set used by the NEXT frame. That set was last read three frames ago.
                VkCmd c = _cc[s]; int upTex = (int)((f + 1) % TexSets) * PerSet + (int)((f / TexSets * 2) % PerSet);
                if (!g.Begin(c)) return false; Upload(c, upTex, f, Vk.L_READ); Upload(c, upTex + 1, f + 3, Vk.L_READ);
                if ((_vc[s] = Submit(T, c, "Stream", new[] { oldQ, oldT })) == 0) return false;

                // GRAPHICS 1: top-level BVH, GPU culling, 64-bit software raster
                int i = s * 5; c = _cd[i]; WriteInstances(s, f * 0.016f); if (!g.Begin(c)) return false;
                g.Barrier(c, Vk.S_INDIRECT | CS | Vk.S_AS_BUILD, WR | Vk.A_AS_WRITE, CS | Vk.S_AS_BUILD, RD | WR | Vk.A_AS_READ | Vk.A_AS_WRITE); // last frame's draws read the arguments, its lighting read the visibility buffer
                g.BuildAs(c, true, _tlas[s], _inst[s].Address, NumInst, _tlasScratch[s]); g.Barrier(c, Vk.S_AS_BUILD, Vk.A_AS_WRITE, CS, Vk.A_AS_READ);
                Run(c, _pReset, W().Buf(Vk.U, _args), 1); Shared(c); Run(c, _pCull, W().Buf(Vk.U, _args), clusters / 64);
                Run(c, _pVisClear, W().Buf(Vk.U + 1, _vis), rw * rh / 256); Shared(c); Run(c, _pSw, W().Buf(Vk.U + 1, _vis), clusters / 8);
                g.Barrier(c, CS, WR, Vk.S_INDIRECT | CS, Vk.A_INDIRECT | RD); // also covers the later submissions on this queue
                ulong afterCull = Submit(Q, c, "Cull", new[] { oldA, oldQ }); if (afterCull == 0) return false;

                // COMPUTE 1: ray-traced GI, overlapping shadow + G-buffer raster
                VkCmd a = _ca[s * 2]; if (!g.Begin(a)) return false; _k[4] = (uint)Math.Max(1, Math.Min(12, Math.Round(4 * rtLoad)));
                Run(a, _pGi, W().As(Vk.T, _tlas[s]).Buf(Vk.U + 2, _gi[s]), Math.Max(1u, (120 * rw + UW - 1) / UW), Math.Max(1u, (68 * rh + UH - 1) / UH)); if (verify) PoisonedChecks(a, 1 + (uint)s);
                ulong afterGi = Submit(A, a, "GI", new[] { On(Q, afterCull), oldA }); if (afterGi == 0) return false;

                // GRAPHICS 2: shadow map. Last frame's lighting was its last reader.
                c = _cd[++i]; if (!g.Begin(c)) return false; g.Barrier(c, _shadow, Vk.L_READ, Vk.L_DEPTH, CS, 0, Vk.S_DEPTH, Vk.A_DEPTH_READ | Vk.A_DEPTH_WRITE);
                g.BeginRender(c, ShadowSize, ShadowSize, null, null, _shadow, 1f); g.Bind(c, _pShadow); g.Constants(c, _pShadow, _k); g.DrawIndirectCount(c, _args, 256, _args, 0, clusters); g.EndRender(c);
                g.Barrier(c, _shadow, Vk.L_DEPTH, Vk.L_READ, Vk.S_DEPTH, Vk.A_DEPTH_WRITE, CS, RD); if (Submit(Q, c, "Shadow", new VkWait[0]) == 0) return false;

                // GRAPHICS 3: tone map and present the PREVIOUS frame. Waiting here instead of at the end of the frame lets this
                // frame's culling, GI and shadows overlap the previous frame's post-processing, as real UE5 frames do.
                uint bi; if (!g.Acquire(_acq[s], out bi)) return false; c = _cd[++i]; if (!g.Begin(c)) return false; ulong bb = g.SwapImages[bi];
                g.ImageBarrier(c, bb, 1, Vk.L_UNDEFINED, Vk.L_COLOR, Vk.S_COLOR, 0, Vk.S_COLOR, Vk.A_COLOR_WRITE, 0, 1); _k[5] = g.SwapW; _k[6] = g.SwapH;
                g.BeginRender(c, g.SwapW, g.SwapH, new[] { g.SwapViews[bi] }, new float[4]); g.Bind(c, _pTone); g.Push(c, _pTone, 0, W().Img(Vk.T + 10, _hist[prev].View, Vk.L_READ)); g.Constants(c, _pTone, _k); g.Draw(c, 3); g.EndRender(c);
                g.ImageBarrier(c, bb, 1, Vk.L_COLOR, Vk.L_PRESENT, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_NONE, 0, 0, 1);
                if (Submit(Q, c, "Present", new[] { On(A, _prevAsync) }, _acq[s], _done[bi]) == 0 || !g.Present(_done[bi], bi)) return false; Frames++;

                // GRAPHICS 4: G-buffer. The previous post pass read depth and velocity, hence the wait for it.
                c = _cd[++i]; if (!g.Begin(c)) return false; var rt = new ulong[4]; for (int n = 0; n < 4; n++) { rt[n] = _gb[n].View; g.Barrier(c, _gb[n], Vk.L_READ, Vk.L_COLOR, CS, 0, Vk.S_COLOR, Vk.A_COLOR_READ | Vk.A_COLOR_WRITE); }
                g.Barrier(c, _depth, Vk.L_READ, Vk.L_DEPTH, CS | Vk.S_FRAGMENT, 0, Vk.S_DEPTH, Vk.A_DEPTH_READ | Vk.A_DEPTH_WRITE);
                g.BeginRender(c, UW, UH, rt, null, _depth, 1f); g.UeViewport(c, rw, rh); g.Bind(c, _pGeo); g.BindSet(c, _pGeo, 1, _sets[set]); g.Push(c, _pGeo, 0, W().Smp(Vk.S, _aniso)); g.Constants(c, _pGeo, _k); g.DrawIndirectCount(c, _args, 256, _args, 0, clusters); g.EndRender(c);
                for (int n = 0; n < 4; n++) g.Barrier(c, _gb[n], Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, CS, RD); g.Barrier(c, _depth, Vk.L_DEPTH, Vk.L_READ, Vk.S_DEPTH, Vk.A_DEPTH_WRITE, CS | Vk.S_FRAGMENT, RD);
                if (Submit(Q, c, "GBuffer", new[] { On(T, _prevCopy), On(A, _prevAsync) }) == 0) return false;

                // GRAPHICS 5: compute lighting, needs this frame's GI
                c = _cd[++i]; if (!g.Begin(c)) return false; g.Barrier(c, _hdr, Vk.L_READ, Vk.L_GENERAL, CS, 0, CS, WR); _k[4] = (uint)Math.Max(1, Math.Min(32, Math.Round(8 * k)));
                Run(c, _pLight, W().Buf(Vk.T + 1, _gi[s]).Buf(Vk.T + 2, _vis).Img(Vk.T + 4, _gb[0].View, Vk.L_READ).Img(Vk.T + 5, _gb[1].View, Vk.L_READ).Img(Vk.T + 6, _gb[2].View, Vk.L_READ).Img(Vk.T + 8, _depth.View, Vk.L_READ).Img(Vk.T + 9, _shadow.View, Vk.L_READ).Img(Vk.U + 3, _hdr.View, Vk.L_GENERAL).Smp(Vk.S + 2, _shadowSmp), rw / 8, rh / 8);
                if (Particles > 0)
                {
                    g.Barrier(c, _hdr, Vk.L_GENERAL, Vk.L_COLOR, CS, WR, Vk.S_COLOR, Vk.A_COLOR_READ | Vk.A_COLOR_WRITE);
                    g.BeginRender(c, rw, rh, new[] { _hdr.View }, null); g.Bind(c, _pBoom); g.BindSet(c, _pBoom, 1, _sets[set]); g.Push(c, _pBoom, 0, W().Img(Vk.T + 8, _depth.View, Vk.L_READ).Smp(Vk.S, _aniso)); g.Constants(c, _pBoom, _k); g.Draw(c, Math.Min(Particles, 4000u) * 6u); g.EndRender(c);
                    g.Barrier(c, _hdr, Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, CS, RD);
                }
                else g.Barrier(c, _hdr, Vk.L_GENERAL, Vk.L_READ, CS, WR, CS, RD);
                ulong afterLight = Submit(Q, c, "Lighting", new[] { On(A, afterGi) }); if (afterLight == 0) return false; _vd[s] = afterLight;

                // COMPUTE 2: bloom chain with per-mip barriers, then temporal accumulation
                a = _ca[s * 2 + 1]; if (!g.Begin(a)) return false;
                for (uint m = 0; m < BloomMips; m++)
                {
                    _k[5] = (rw / 2) >> (int)m; _k[6] = (rh / 2) >> (int)m; g.Barrier(a, _bloom, Vk.L_READ, Vk.L_GENERAL, CS, 0, CS, WR, m, 1);
                    Run(a, _pBloom, W().Img(Vk.T + 10, m == 0 ? _hdr.View : _bloom.MipViews[m - 1], Vk.L_READ).Img(Vk.U + 3, _bloom.MipViews[m], Vk.L_GENERAL).Smp(Vk.S + 1, _linear), (_k[5] + 7) / 8, (_k[6] + 7) / 8);
                    g.Barrier(a, _bloom, Vk.L_GENERAL, Vk.L_READ, CS, WR, CS, RD, m, 1);
                }
                g.Barrier(a, _hist[cur], Vk.L_READ, Vk.L_GENERAL, CS, 0, CS, WR);
                Run(a, _pTaa, W().Img(Vk.T + 7, _gb[3].View, Vk.L_READ).Img(Vk.T + 8, _depth.View, Vk.L_READ).Img(Vk.T + 10, _hdr.View, Vk.L_READ).Img(Vk.T + 11, _hist[prev].View, Vk.L_READ).Img(Vk.T + 12, _bloom.MipViews[2], Vk.L_READ).Img(Vk.T + 13, _bloom.MipViews[5], Vk.L_READ).Img(Vk.U + 3, _hist[cur].View, Vk.L_GENERAL).Smp(Vk.S + 1, _linear), rw / 8, rh / 8);
                g.Barrier(a, _hist[cur], Vk.L_GENERAL, Vk.L_READ, CS, WR, CS, RD); // read next by the compute queue and, after a semaphore, by the present pass
                if (Filler > 0) Fixed(a, _pScalar, W().Buf(Vk.U + 2, _load, (ulong)s * LoadRegion, LoadRegion), 2, Filler, f, 1048575, 0);
                ulong post = Submit(A, a, "Post", new[] { On(Q, afterLight), oldA }); if (post == 0) return false; _va[s] = _prevAsync = post; _prevCopy = _vc[s]; return g.Fail == 0;
            }

            // Sizes the frame to about targetMs of GPU time.
            public bool Calibrate(double targetMs)
            {
                _h.Phase = "Calibrate"; double ms = 0;
                for (int pass = 0; pass < 8; pass++)
                {
                    var sw = Stopwatch.StartNew(); for (int i = 0; i < 24; i++) { _h.Alive(); if (!Frame(1, 1, false)) return false; } if (!g.Drain()) return false; ms = sw.Elapsed.TotalMilliseconds / 24;
                    if (Math.Abs(ms - targetMs) < targetMs * 0.1 || pass == 7 || _h.Now > 13) break; // never rescale after the last measurement
                    Scale = Math.Max(0.02, Math.Min(4.0, Scale * Math.Max(0.4, Math.Min(2.5, targetMs / ms))));
                }
                _h.Note(string.Format("Calibrated   : {0:F1} ms per 4K frame at scale {1:F3}", ms, Scale)); return true;
            }
        }

        private static Engine Start(VkHost h) { h.Phase = "Setup"; var e = new Engine(h); h.Alive(); if (!e.Prepare() || !e.Calibrate(10)) return null; return e; }

        // Camera-cut style load changes: each segment picks a new scene cost, ray-tracing cost and frame-rate cap,
        // so the GPU moves between partial (not power-limited) and full load the way a game does.
        public static void Ue(VkHost h)
        {
            Engine e = Start(h); if (e == null) return; h.StartClock(); var rng = new Random(9070); double blockSec = Math.Min(12, h.Seconds / 5), t0 = h.Now; // all five kinds run even in a short run
            double[] loads = { 0.15, 0.35, 0.6, 1.0, 1.5 }, rts = { 0.25, 1.0, 2.0 }; int[] caps = { 0, 0, 2, 5 }; string[] names = { "UE-Spike", "UE-Boost", "UE-Partial", "UE-Full", "UE-Cuts" }; int block = 0; long n = 0;
            while (h.Alive())
            {
                int kind = block++ % 5 - 2; h.Phase = names[kind + 2]; double blockEnd = t0 + block * blockSec; int light = 8, slam = 0;
                while (h.Alive() && h.Now < blockEnd)
                {
                    double load = kind == -1 ? 0.05 : kind == 0 ? 0.35 : kind == 1 ? 1.0 : loads[rng.Next(loads.Length)], rt = kind == -1 ? 0.25 : kind == 2 ? rts[rng.Next(rts.Length)] : 1.0;
                    int cap = kind == -1 ? rng.Next(3, 10) : kind == 0 ? 2 : kind == 1 ? 0 : caps[rng.Next(caps.Length)]; double segEnd = Math.Min(blockEnd, h.Now + rng.Next(80, 900) / 1000.0);
                    while (h.Now < segEnd && h.Alive())
                    {
                        if (kind == -2)
                        {
                            // Several light frames held at high clock, then 2-3 full-weight frames with no gap.
                            if (light > 0) { light--; load = 0.05; rt = 0.25; cap = 0; e.Filler = (uint)rng.Next(200000, 900000); if (light == 0) slam = rng.Next(2, 4); }
                            else { load = 1.5; rt = 2.0; cap = 0; e.Filler = 0; if (--slam <= 0) light = rng.Next(5, 40); }
                        }
                        else e.Filler = 0;
                        if (!e.Frame(load, rt, n++ % 4 == 0)) return; h.Frame(); if (cap > 0) Thread.Sleep(cap);
                    }
                }
                if (!e.Verify()) return;
            }
            h.Note(string.Format("Frames       : {0}, {1} GPU submissions, {2} cross-queue waits", e.Frames, e.Submissions, e.QueueWaits));
        }

        // "Just below the power limit" test: holds average board power at set levels while the GPU stays busy, by adjusting
        // how much narrow filler work runs between 4K frames, then fires sudden particle explosions on top.
        public static void Edge(VkHost h)
        {
            Engine e = Start(h); if (e == null) return; h.StartClock(); int[] watts = { 290, 270, 250, 230, 200 }; double block = h.Seconds / watts.Length, t0 = h.Now, filler = 200000; var rng = new Random(9070); long n = 0; int bursts = 0;
            for (int i = 0; i < watts.Length && h.Alive(); i++)
            {
                int target = watts[i]; h.Phase = "Edge-" + target + "W"; double end = t0 + (i + 1) * block, nextCtl = 0, boomAt = h.Now + Math.Min(1, block * 0.3), boomEnd = 0; uint boom = 0;
                while (h.Alive() && h.Now < end)
                {
                    double t = h.Now; if (t >= boomAt) { boom = (uint)rng.Next(300, 2500); boomEnd = t + rng.Next(60, 400) / 1000.0; boomAt = boomEnd + rng.Next(200, 1500) / 1000.0; bursts++; }
                    bool on = t < boomEnd; e.Particles = on ? boom : 0;
                    // Steer only on calm frames so an explosion is a real, uncompensated power step.
                    if (!on && t > boomEnd + 0.4 && t >= nextCtl) { nextCtl = t + 0.1; double p = h.RecentPower(); if (p > 0) filler = Math.Max(5000, Math.Min(2500000, filler * Math.Max(0.8, Math.Min(1.25, 1 + (p - target) / target)))); }
                    e.Filler = (uint)filler; if (!e.Frame(0.35, 1.0, n++ % 4 == 0)) return; h.Frame(on ? "boom" : "");
                }
                if (!e.Verify()) return;
            }
            h.Note(string.Format("Frames       : {0}, {1} explosions, {2} GPU submissions", e.Frames, bursts, e.Submissions));
        }

        // High-clock test. Clock follows power on this card (about 3340 MHz below 110 W), so calm frames render at a low internal
        // resolution with power steered to a low target; then full 4K frames and explosions land while the clock is at its peak.
        public static void Peak(VkHost h)
        {
            Engine e = Start(h); if (e == null) return; h.StartClock(); int[] watts = { 110, 125, 145, 170 }; double block = h.Seconds / watts.Length, t0 = h.Now, filler = 600000; var rng = new Random(9070); long n = 0; int all = 0;
            for (int i = 0; i < watts.Length && h.Alive(); i++)
            {
                int target = watts[i]; h.Phase = "Peak-" + target + "W"; double end = t0 + (i + 1) * block, nextCtl = 0, hitAt = h.Now + Math.Min(1.5, block * 0.3), calmFrom = 0, clkSum = 0; int hits = 0, over = 0, clkMax = 0;
                while (h.Alive() && h.Now < end)
                {
                    double t = h.Now;
                    if (t >= hitAt)
                    {
                        int clk = h.LastClock; hits++; clkSum += clk; clkMax = Math.Max(clkMax, clk); if (clk >= 3300) over++;
                        int kind = all < 3 ? all : rng.Next(3); all++; double hitEnd = t + rng.Next(15, 90) / 1000.0; // the first three hits cover all three kinds
                        e.Res = 1; e.Filler = 0; e.Particles = kind == 0 ? 0u : (uint)rng.Next(300, 2500);
                        do { if (!e.Frame(kind == 1 ? 0.1 : 1.5, kind == 1 ? 0.25 : 2.0, n++ % 4 == 0)) return; h.Frame("hit"); } while (h.Now < hitEnd && h.Alive());
                        calmFrom = h.Now; hitAt = calmFrom + rng.Next(250, 1200) / 1000.0;
                    }
                    if (t > calmFrom + 0.6 && t >= nextCtl) { nextCtl = t + 0.1; double p = h.RecentPower(); if (p > 0) filler = Math.Max(5000, Math.Min(2500000, filler * Math.Max(0.8, Math.Min(1.25, 1 + 2 * (p - target) / target)))); }
                    e.Res = 0.3; e.Particles = 0; e.Filler = (uint)filler; if (!e.Frame(0.05, 0.25, n++ % 4 == 0)) return; h.Frame();
                }
                if (hits > 0) h.Note(string.Format("  {0}: {1} sudden hits, clock at impact avg {2:F0} / max {3} MHz, {4} at 3300+ | filler {5:F0}", h.Phase, hits, clkSum / hits, clkMax, over, filler));
                if (!e.Verify()) return;
            }
            h.Note(string.Format("Frames       : {0}, {1} GPU submissions", e.Frames, e.Submissions));
        }
    }
}
