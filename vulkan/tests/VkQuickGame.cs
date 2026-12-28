using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Clockmaxxer
{
    public sealed partial class VkGpu
    {
        // Same as Shader(), but from memory: the burst thread changes one constant to get shaders the driver has not seen.
        public ulong ShaderFromMemory(byte[] code)
        {
            using (var a = new VkArena()) { IntPtr c = a.Mem(code.Length), s = a.Struct(40, 16); Marshal.Copy(code, 0, c, code.Length); VkArena.L(s, 24, (ulong)code.Length); VkArena.P(s, 32, c); ulong o; Ck(Fn<D_make>("vkCreateShaderModule")(_dev, s, IntPtr.Zero, out o), "vkCreateShaderModule (burst)"); return o; }
        }
    }

    // Port of src\Dx12Omega2.cs, modes quick and game: ray tracing, math, group-shared atomics, blended quads and copies overlap on three
    // queues, in bursts between light high-clock frames. Every heavy frame outside the heat soak also repeats fixed work and checks it.
    // game adds a second thread that compiles shaders and allocates, fills and frees video memory, like a match being loaded.
    public static class VkQuickGame
    {
        public static void Quick(VkHost h) { new Engine(h).Run(false); }
        public static void Game(VkHost h) { new Engine(h).Run(true); }

        private sealed class Engine
        {
            private const int Slots = 3, StaticTlas = Slots, NumInst = 64, Tris = 16384;
            private const uint DrawW = 1280, DrawH = 720, HashN = 8192, HashIters = 48;
            private const ulong CopyBytes = 256UL << 20, Chunk = 4UL << 20, Region = 16UL << 20, BurstBytes = 64UL << 20;
            // Check buffer, in uints: [reference][slot 0][slot 1][slot 2][counters]. Each block = RT + FP16 + LDS, 64K uints each; LDS fills only 16K.
            private const uint Section = 65536, Block = Section * 3, Written = Section * 2 + 16384, Counters = Block * (1 + Slots), CopyCounter = 3;
            private const int BackHash = 256, BackRef = BackHash + (int)HashN * 4;

            private readonly VkHost h; private readonly VkGpu g;
            private readonly VkPipe _rays, _fp16, _lds, _scalar, _hash, _poison, _compare, _fill, _copyCheck, _gfx;
            private readonly VkBuf _load, _src, _dst, _hashBuf, _check, _back;
            // One top-level structure, scratch and instance buffer PER FRAME SLOT, plus a static one that is built once and used only for the checks.
            private VkAs _blas; private readonly VkAs[] _tlas = new VkAs[Slots + 1]; private readonly VkBuf[] _scratch = new VkBuf[Slots + 1], _inst = new VkBuf[Slots + 1];
            private readonly VkCmd[] _cBuild = new VkCmd[Slots], _cGfx = new VkCmd[Slots], _cAsync = new VkCmd[Slots], _cCopy = new VkCmd[Slots]; private readonly VkCmd _cMisc;
            private readonly ulong[] _vGfx = new ulong[Slots], _vAsync = new ulong[Slots], _vCopy = new ulong[Slots], _acquire = new ulong[Slots]; private readonly ulong[] _done; private readonly bool[] _seen;
            private ulong _lastGfx, _lastAsync, _lastCopy; // newest submission of the main thread on each queue
            private ulong _filled, _dstRead;               // compute submissions that wrote the copy source / last read the copy target
            private int _slot; private double _scale = 0.1; private uint _seed = 1, _hashSeed = 0x0AA09070u, _verified; private readonly List<uint> _hashSeeds = new List<uint>();
            private long _frames, _heavy, _checks; private readonly bool _inject = Environment.GetEnvironmentVariable("CLOCKMAXXER_INJECT_FAULT") == "1"; private bool _injected;
            private volatile bool _burstOn, _burstStop; private volatile string _burstError; private long _burstShaders, _burstBuffers, _burstFull;

            public Engine(VkHost host)
            {
                h = host; g = h.Gpu; if (!g.RayTracing) throw new Exception("This test needs a GPU with ray tracing (VK_KHR_ray_query)"); if (h.Window == null) throw new Exception("This test needs a window");
                ulong set = g.SetLayout(true, new VkBind(Vk.U, Vk.D_STORAGE_BUFFER), new VkBind(Vk.T, Vk.D_AS), new VkBind(Vk.T + 1, Vk.D_STORAGE_BUFFER)), lay = g.Layout(16, Vk.SH_ALL, set);
                Func<string, VkPipe> cs = e => g.ComputePipe(h.Module("quickgame." + e), e, lay, Vk.SH_ALL);
                _rays = cs("CSRays"); _fp16 = cs("CSFp16"); _lds = cs("CSLds"); _scalar = cs("CSScalar"); _hash = cs("CSHash"); _poison = cs("CSPoison"); _compare = cs("CSCompare"); _fill = cs("CSFill"); _copyCheck = cs("CSCopyCheck");
                _gfx = g.GraphicsPipe(new VkGfx { Vertex = h.Module("quickgame.VSMain"), Fragment = h.Module("quickgame.PSMain"), Colors = new[] { g.SwapFormat }, Blend = 2 }, lay, Vk.SH_ALL);
                _load = g.Buffer(Region * 4 * Slots, Vk.B_STORAGE); _src = g.Buffer(CopyBytes, Vk.B_STORAGE | Vk.B_COPY_SRC); _dst = g.Buffer(CopyBytes, Vk.B_STORAGE | Vk.B_COPY_DST); _hashBuf = g.Buffer(HashN * 4, Vk.B_STORAGE | Vk.B_COPY_SRC);
                _check = g.Buffer((Counters + 65536) * 4UL, Vk.B_STORAGE | Vk.B_COPY_SRC | Vk.B_COPY_DST); _back = g.Buffer((ulong)BackRef + Section * 4, Vk.B_COPY_DST, 2);
                for (int i = 0; i < Slots; i++) { _cBuild[i] = g.Cmd(g.Graphics); _cGfx[i] = g.Cmd(g.Graphics); _cAsync[i] = g.Cmd(g.Compute); _cCopy[i] = g.Cmd(g.Transfer); _acquire[i] = g.Semaphore(); } _cMisc = g.Cmd(g.Compute);
                _done = new ulong[g.SwapImages.Length]; _seen = new bool[_done.Length]; for (int i = 0; i < _done.Length; i++) _done[i] = g.Semaphore();
            }

            // ---- recording helpers ----------------------------------------------------------------------
            private void Dispatch(VkCmd c, VkPipe p, VkAs tlas, VkBuf src, VkBuf dst, ulong off, ulong size, uint groups, uint iters, uint seed, uint mask, uint mode)
            {
                var w = new VkGpu.Writes().Buf(Vk.U, dst, off, size); if (tlas != null) w.As(Vk.T, tlas); if (src != null) w.Buf(Vk.T + 1, src);
                g.Bind(c, p); g.Push(c, p, 0, w); g.Constants(c, p, iters, seed, mask, mode); g.Dispatch(c, groups);
            }
            private void Uav(VkCmd c) { g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE); }
            // Fixed-input work whose output must be bit-identical every time. block 0 = reference.
            private void Checks(VkCmd c, uint block)
            {
                ulong o = (ulong)block * Block * 4, sec = Section * 4UL; VkAs st = _tlas[StaticTlas];
                Dispatch(c, _rays, st, null, _check, o, sec, 512, 4, 777, 16383, 0); Dispatch(c, _fp16, null, null, _check, o + sec, sec, 512, 96, 778, 16383, 0); Dispatch(c, _lds, null, null, _check, o + 2 * sec, sec, 256, 32, 779, 16383, 0);
            }
            // Overwrites the old (correct) results first, so work that silently did not run is caught too.
            private void PoisonCheckCompare(VkCmd c, uint block, bool skip)
            {
                Dispatch(c, _poison, null, null, _check, 0, 0, Written / 64, block * Block, 0, 0, 0); Uav(c); if (!skip) Checks(c, block); Uav(c);
                Dispatch(c, _compare, null, null, _check, 0, 0, Written / 64, block * Block, 0, Counters, 0); Uav(c); _verified++;
            }
            private bool Drain() { return g.Wait(g.Graphics, _lastGfx, "graphics") && g.Wait(g.Compute, _lastAsync, "async compute") && g.Wait(g.Transfer, _lastCopy, "copy"); }
            private uint Work(uint full, uint max) { return (uint)Math.Max(1, Math.Min(max, full * _scale)); }

            // ---- scene ----------------------------------------------------------------------------------
            // Only called when all GPU work that used this slot has finished.
            private void WriteInstances(int t, float time)
            {
                var f = new float[12];
                for (int i = 0; i < NumInst; i++)
                {
                    float a = time * (0.4f + (i % 7) * 0.13f), c = (float)Math.Cos(a), s = (float)Math.Sin(a);
                    f[0] = c; f[1] = 0; f[2] = s; f[3] = ((i % 4) - 1.5f) * 14f + (float)Math.Sin(a * 0.7f) * 3f;
                    f[4] = 0; f[5] = 1; f[6] = 0; f[7] = (((i / 4) % 4) - 1.5f) * 14f;
                    f[8] = -s; f[9] = 0; f[10] = c; f[11] = ((i / 16) - 1.5f) * 14f; VkGpu.Instance(_inst[t].Map, i, f, (uint)i, _blas.Address);
                }
            }
            private bool BuildScene()
            {
                var v = new float[Tris * 9]; var rng = new Random(42);
                for (int t = 0; t < Tris; t++)
                {
                    float cx = (float)(rng.NextDouble() * 40 - 20), cy = (float)(rng.NextDouble() * 40 - 20), cz = (float)(rng.NextDouble() * 40 - 20);
                    for (int k = 0; k < 3; k++) { int b = (t * 3 + k) * 3; v[b] = cx + (float)(rng.NextDouble() * 2.5 - 1.25); v[b + 1] = cy + (float)(rng.NextDouble() * 2.5 - 1.25); v[b + 2] = cz + (float)(rng.NextDouble() * 2.5 - 1.25); }
                }
                VkBuf vb = g.Buffer((ulong)v.Length * 4, Vk.B_AS_INPUT | Vk.B_ADDRESS, 1); Marshal.Copy(v, 0, vb.Map, v.Length); ulong size; _blas = g.CreateAs(false, vb.Address, Tris, out size); VkBuf scratch = g.Buffer(size, Vk.B_STORAGE | Vk.B_ADDRESS);
                VkCmd c = _cBuild[0]; if (!g.Begin(c)) return false; g.BuildAs(c, false, _blas, vb.Address, Tris, scratch); g.Barrier(c, Vk.S_AS_BUILD, Vk.A_AS_WRITE, Vk.S_AS_BUILD, Vk.A_AS_READ);
                for (int t = 0; t <= Slots; t++)
                {
                    _inst[t] = g.Buffer(NumInst * 64, Vk.B_AS_INPUT | Vk.B_ADDRESS, 1); WriteInstances(t, 0); _tlas[t] = g.CreateAs(true, _inst[t].Address, NumInst, out size); _scratch[t] = g.Buffer(size, Vk.B_STORAGE | Vk.B_ADDRESS);
                    g.BuildAs(c, true, _tlas[t], _inst[t].Address, NumInst, _scratch[t]);
                }
                g.Barrier(c, Vk.S_AS_BUILD, Vk.A_AS_WRITE, Vk.S_AS_BUILD | Vk.S_FRAGMENT | Vk.S_COMPUTE, Vk.A_AS_READ); return (_lastGfx = g.Submit(g.Graphics, c, "scene build")) != 0 && Drain();
            }

            // Reference results are produced twice with the GPU otherwise idle and must agree before any stress starts.
            private bool BuildReferences()
            {
                VkCmd c = _cMisc; if (!g.Begin(c)) return false; g.Fill(c, _check, 0, _check.Size, 0); g.FullBarrier(c);
                Dispatch(c, _fill, null, null, _src, 0, 0, 32768, 0, 0, 0, 0); Checks(c, 0); if ((_lastAsync = _filled = _dstRead = g.Submit(g.Compute, c, "reference", new[] { new VkWait(g.Graphics, _lastGfx, Vk.S_ALL) })) == 0 || !Drain()) return false;
                VkCmd t = _cCopy[0]; if (!g.Begin(t)) return false; g.Copy(t, _src, 0, _dst, 0, CopyBytes); if ((_lastCopy = g.Submit(g.Transfer, t, "initial copy", new[] { new VkWait(g.Compute, _filled, Vk.S_ALL) })) == 0 || !Drain()) return false;
                uint[] r = ReadCounters(true); if (r == null) return false;
                if (r[0] + r[1] + r[2] + r[3] != 0 || r[4] != Written || r[5] != CopyBytes / 4) throw new Exception(string.Format("Reference results differ while idle (RT {0}, FP16 {1}, LDS {2}, copy {3}; compared {4} and {5}), so checks would not be reliable", r[0], r[1], r[2], r[3], r[4], r[5]));
                // Two equal results are worthless if no ray ever hits the scene: the fourth value of each result is its number of hits.
                var f = new float[Section]; Marshal.Copy(IntPtr.Add(_back.Map, BackRef), f, 0, f.Length); int hit = 0; for (int i = 3; i < f.Length; i += 4) if (f[i] >= 1) hit++;
                if (hit < 16384 / 10) throw new Exception("Only " + hit + " of 16384 reference rays hit the scene"); return true;
            }

            // Checks the copied data, then reads and clears the counters: wrong RT, FP16, LDS, copy; values compared: checks, copy. null = GPU failure.
            private uint[] ReadCounters(bool reference)
            {
                if (!Drain()) return null; for (int i = 0; i < BackRef / 4; i++) Marshal.WriteInt32(_back.Map, i * 4, -1); // stale readback data must never look right
                VkCmd c = _cMisc; if (!g.Begin(c)) return null; g.FullBarrier(c); if (reference) PoisonCheckCompare(c, 1, false);
                Dispatch(c, _copyCheck, null, _dst, _check, 0, 0, 32768, 0, 0, Counters + CopyCounter, 0); g.FullBarrier(c);
                g.Copy(c, _check, Counters * 4UL, _back, 0, 64); if (_hashSeeds.Count > 0) g.Copy(c, _hashBuf, 0, _back, (ulong)BackHash, HashN * 4); if (reference) g.Copy(c, _check, 0, _back, (ulong)BackRef, Section * 4);
                g.FullBarrier(c); g.Fill(c, _check, Counters * 4UL, 64, 0); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ);
                if ((_lastAsync = _dstRead = g.Submit(g.Compute, c, "check readback", new[] { new VkWait(g.Transfer, _lastCopy, Vk.S_ALL) })) == 0 || !Drain()) return null;
                if (reference) _verified = 0; var r = new uint[6]; for (int i = 0; i < 6; i++) r[i] = unchecked((uint)Marshal.ReadInt32(_back.Map, i * 4)); return r;
            }
            private void Check()
            {
                uint[] r = ReadCounters(false); if (r == null) return; uint hash = 0;
                if (_verified > 0)
                {
                    h.Result(r[0], "ray tracing"); h.Result(r[1], "half-precision math"); h.Result(r[2], "group-shared memory"); long want = (long)_verified * Written; h.Result(Math.Abs(want - r[4]), "number of compared values");
                    for (uint i = 0; i < HashN; i++)
                    {
                        uint expected = 0; if (i % 1024 == 0) h.Alive(); // keeps the window and the watchdog served
                        foreach (uint seed in _hashSeeds)
                        {
                            uint a = unchecked((i * 747796405u + 2891336453u) ^ seed), b = unchecked((i * 2654435761u) ^ (seed * 374761393u));
                            for (uint k = 0; k < HashIters; k++) { a = unchecked(((a >> (int)((a >> 28) + 4u)) ^ a) * 277803737u); a = (a >> 22) ^ a; b = (b << 13) ^ b; b = (b >> 17) ^ b; b = ((b << 5) ^ b) ^ a; }
                            expected ^= a ^ b;
                        }
                        if (unchecked((uint)Marshal.ReadInt32(_back.Map, BackHash + (int)i * 4)) != expected) hash++;
                    }
                    h.Result(hash, "integer hash");
                }
                h.Result(r[3], "copied data"); h.Result(Math.Abs((long)(CopyBytes / 4) - r[5]), "number of compared copy values");
                h.Say(string.Format("[{0,6:F0}s] {1,-10} wrong: RT {2}, FP16 {3}, LDS {4}, copy {5}, hash {6} | {7} checked frames", h.Now, h.Phase, r[0], r[1], r[2], r[3], hash, _verified)); _hashSeeds.Clear(); _verified = 0;
            }

            // ---- frame submission -----------------------------------------------------------------------
            // Heavy frames: the TLAS build is its own submission, so async compute waits only for the build and then really overlaps graphics + copy.
            private bool SubmitFrame(bool heavy, uint seed, bool verify, uint hashSeed, bool hashAccum)
            {
                int s = _slot; _slot = (_slot + 1) % Slots;
                // Everything that ever traced against, built or read this slot's structure, instances and outputs has finished after these waits.
                if (!g.Wait(g.Graphics, _vGfx[s], "graphics") || !g.Wait(g.Compute, _vAsync[s], "async compute") || !g.Wait(g.Transfer, _vCopy[s], "copy")) return false;
                ulong built = 0;
                if (heavy)
                {
                    // Rebuild only this slot's structure. The GPU is told about the last readers too: async compute by the semaphore wait, pixel shaders by the barrier.
                    WriteInstances(s, seed * 0.016f); VkCmd b = _cBuild[s]; if (!g.Begin(b)) return false; g.Barrier(b, Vk.S_AS_BUILD | Vk.S_FRAGMENT, Vk.A_AS_READ | Vk.A_AS_WRITE, Vk.S_AS_BUILD, Vk.A_AS_READ | Vk.A_AS_WRITE);
                    g.BuildAs(b, true, _tlas[s], _inst[s].Address, NumInst, _scratch[s]); g.Barrier(b, Vk.S_AS_BUILD, Vk.A_AS_WRITE, Vk.S_FRAGMENT, Vk.A_AS_READ);
                    built = _lastGfx = g.Submit(g.Graphics, b, "TLAS build", new[] { new VkWait(g.Compute, _vAsync[s], Vk.S_ALL) }); if (built == 0) return false; _vGfx[s] = built; _heavy++;
                }

                uint k; if (!g.Acquire(_acquire[s], out k)) return false; VkCmd d = _cGfx[s]; if (!g.Begin(d)) return false; ulong img = g.SwapImages[k];
                g.ImageBarrier(d, img, 1, _seen[k] ? Vk.L_PRESENT : Vk.L_UNDEFINED, Vk.L_COLOR, Vk.S_COLOR, 0, Vk.S_COLOR, Vk.A_COLOR_READ | Vk.A_COLOR_WRITE, 0, 1); var view = new[] { g.SwapViews[k] };
                if (!_seen[k]) { _seen[k] = true; g.BeginRender(d, g.SwapW, g.SwapH, view, new float[] { 0, 0, 0, 1 }); g.EndRender(d); g.Barrier(d, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_COLOR, Vk.A_COLOR_READ | Vk.A_COLOR_WRITE); }
                if (heavy)
                {
                    // Always 1280x720 like the original, in the corner of a larger window. Never cleared, also like the original.
                    g.BeginRender(d, Math.Min(DrawW, g.SwapW), Math.Min(DrawH, g.SwapH), view, null); g.Bind(d, _gfx); g.Push(d, _gfx, 0, new VkGpu.Writes().As(Vk.T, _tlas[s])); g.Constants(d, _gfx, 8, seed, 0, 0); g.Draw(d, Work(1200, 65535) * 6); g.EndRender(d);
                }
                g.ImageBarrier(d, img, 1, Vk.L_COLOR, Vk.L_PRESENT, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_NONE, 0, 0, 1);

                VkCmd a = _cAsync[s]; if (!g.Begin(a)) return false; g.FullBarrier(a); ulong load = (ulong)s * Region * 4; // each dispatch writes its own region
                if (heavy)
                {
                    Dispatch(a, _rays, _tlas[s], null, _load, load, Region, Work(8192, 32768), 4, seed + 111, 1048575, 0);
                    Dispatch(a, _fp16, null, null, _load, load + Region, Region, Work(16384, 32768), 96, seed + 222, 1048575, 0);
                    Dispatch(a, _lds, null, null, _load, load + 2 * Region, Region, Work(4096, 65535), 32, seed + 333, 4194303, 0);
                }
                else Dispatch(a, _scalar, null, null, _load, load + 3 * Region, Region, 2, 16384, seed, 1048575, 0);
                if (verify)
                {
                    bool skip = _inject && !_injected && _checks >= 2; if (skip) { _injected = true; h.Note("Self-test    : one check skipped on purpose; this run must report wrong results"); }
                    PoisonCheckCompare(a, 1 + (uint)s, skip); Dispatch(a, _hash, null, null, _hashBuf, 0, 0, HashN / 64, HashIters, hashSeed, 0, hashAccum ? 1u : 0u); _checks++;
                }

                if ((_lastGfx = g.Submit(g.Graphics, d, "graphics", null, _acquire[s], _done[k])) == 0) return false; _vGfx[s] = _lastGfx;
                if ((_lastAsync = g.Submit(g.Compute, a, "async compute", new[] { new VkWait(g.Graphics, built, Vk.S_ALL) })) == 0) return false; _vAsync[s] = _lastAsync;
                if (heavy)
                {
                    VkCmd c = _cCopy[s]; if (!g.Begin(c)) return false; g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ | Vk.A_COPY_WRITE); // frames may copy to the same place
                    ulong all = CopyBytes / Chunk, n = Math.Max(1UL, Math.Min(all, (ulong)(64 * _scale))), first = (ulong)_heavy * n; for (ulong i = 0; i < n; i++) { ulong off = (first + i) % all * Chunk; g.Copy(c, _src, off, _dst, off, Chunk); }
                    if ((_lastCopy = g.Submit(g.Transfer, c, "copy", new[] { new VkWait(g.Compute, _dstRead, Vk.S_ALL) })) == 0) return false; _vCopy[s] = _lastCopy;
                }
                _frames++; return g.Present(_done[k], k);
            }
            private bool Frame(bool heavy, bool verify)
            {
                if (!h.Alive()) return false; uint hs = 0; bool accum = _hashSeeds.Count > 0; if (verify) { hs = _hashSeed++; _hashSeeds.Add(hs); }
                bool ok = SubmitFrame(heavy, _seed++, verify, hs, accum); h.Frame(heavy ? (_burstOn ? "heavy+burst" : "heavy") : ""); return ok;
            }
            private void Frames(int ms, bool heavy) { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms && Frame(heavy, heavy)) { } }

            // Sizes heavy frames to a game-like GPU time, so 40-140 ms shocks stay short and clocks can recover.
            private double Calibrate(double target)
            {
                double ms = 0;
                for (int pass = 0; pass < 6; pass++)
                {
                    var sw = Stopwatch.StartNew(); for (int i = 0; i < 12; i++) if (!Frame(true, false)) return 0; if (!Drain()) return 0; ms = sw.Elapsed.TotalMilliseconds / 12;
                    if (Math.Abs(ms - target) < target * 0.1 || pass == 5) break; // never rescale after the last measurement
                    _scale = Math.Max(0.002, Math.Min(4.0, _scale * Math.Max(0.2, Math.Min(5.0, target / ms))));
                }
                return ms;
            }

            // ---- match-load style burst: unique shader compiles + VRAM allocate / fill / free --------------
            // The original compiles changed source text; here one constant of the compiled shader is changed, which the driver also has to compile anew.
            private static int FindConstant(byte[] code, float value)
            {
                uint bits = BitConverter.ToUInt32(BitConverter.GetBytes(value), 0); int found = -1;
                for (int i = 20; i < code.Length; ) { uint w = BitConverter.ToUInt32(code, i); int n = (int)(w >> 16) * 4; if (n == 0) break; if ((w & 0xFFFF) == 43 && n == 16 && BitConverter.ToUInt32(code, i + 12) == bits) { if (found >= 0) throw new Exception("Burst constant found twice"); found = i + 12; } i += n; }
                if (found < 0) throw new Exception("Burst constant not found in the shader"); return found;
            }
            private void BurstLoop(byte[] code, int at)
            {
                var live = new Queue<VkBuf>(); int variant = 0;
                try
                {
                    VkCmd c = g.Cmd(g.Transfer);
                    while (!_burstStop && g.Fail == 0)
                    {
                        if (!_burstOn) { while (live.Count > 0) g.Free(live.Dequeue()); Thread.Sleep(50); continue; }
                        variant++; Buffer.BlockCopy(BitConverter.GetBytes((float)Math.Round(0.17 + variant * 0.0001, 5)), 0, code, at, 4);
                        ulong m = g.ShaderFromMemory(code); VkPipe p = g.ComputePipe(m, "CSFp16", _fp16.Layout, Vk.SH_ALL); g.Free(p); g.FreeShader(m); _burstShaders++;
                        VkBuf b; try { b = g.Buffer(BurstBytes, Vk.B_COPY_DST); } catch (VkException e) { if (e.Result != -1 && e.Result != -2) throw; _burstFull++; if (live.Count > 0) g.Free(live.Dequeue()); else Thread.Sleep(20); continue; } // memory is full, for example next to the vram test
                        live.Enqueue(b); if (!g.Begin(c)) break; g.Copy(c, _src, (ulong)(variant % 4) * BurstBytes, b, 0, BurstBytes);
                        ulong v = g.Submit(g.Transfer, c, "burst copy", new[] { new VkWait(g.Compute, _filled, Vk.S_ALL) }); if (v == 0 || !g.Wait(g.Transfer, v, "burst copy")) break; _burstBuffers++;
                        if (live.Count > 32) g.Free(live.Dequeue()); // about 2 GB churn; every buffer's copy has finished by now
                    }
                    while (live.Count > 0) g.Free(live.Dequeue());
                }
                catch (Exception ex) { var ve = ex as VkException; if (ve != null && ve.Result == Vk.DEVICE_LOST) g.Ok(ve.Result, "burst thread: " + ve.Message); else _burstError = ex.Message; }
            }

            // ---- schedule -------------------------------------------------------------------------------
            public void Run(bool game)
            {
                byte[] code = null; int at = 0; if (game) { code = File.ReadAllBytes(h.Shader("quickgame.CSFp16")); at = FindConstant(code, 0.17f); }
                if (!BuildScene() || !BuildReferences()) return;
                h.Phase = "Calibrate"; double ms = Calibrate(10); if (g.Fail != 0) return; h.Note(string.Format("Calibrated   : {0:F1} ms per heavy frame at scale {1:F3}, presentation {2}", ms, _scale, g.PresentModeName));
                Thread bt = null; if (game) { bt = new Thread(() => BurstLoop(code, at)) { IsBackground = true }; bt.Start(); }
                try
                {
                    // 30 s heat soak, then one-minute blocks. Shorter runs shrink these so that both kinds of block still happen.
                    h.StartClock(); double start = h.Now, end = h.End, soak = Math.Min(30, h.Seconds / 6), block = Math.Min(60, (h.Seconds - soak) / 2), k = Math.Min(1, h.Seconds / 60);
                    h.Phase = "HeatSoak"; while (h.Now < start + soak && Frame(true, false)) { } Check();
                    var rng = new Random(9070); bool slam = false;
                    while (h.Now < end - 0.3 && h.Alive())
                    {
                        // Alternate blocks, checking after each, so an error is located to a block.
                        h.Phase = slam ? "DeepSlam" : "BoostChaos"; double blockEnd = Math.Min(end, h.Now + block);
                        while (h.Now < blockEnd && h.Alive())
                        {
                            double t = h.Now - start; _burstOn = game && (t < 45 * k || t % (60 * k) < 25 * k);
                            if (slam) { if (!Drain()) break; Thread.Sleep(rng.Next(60, 130)); } else Frames(rng.Next(400, 900), false);
                            Frames(rng.Next(40, 140), true); if (slam) Frames(rng.Next(250, 550), false);
                        }
                        Check(); slam = !slam;
                    }
                }
                finally { _burstOn = false; _burstStop = true; if (bt != null && !bt.Join(15000) && g.Fail == 0) h.Note("Burst thread did not stop in time"); }
                h.Note(string.Format("Frames       : {0}, {1} heavy, each with its own TLAS rebuild, {2} checked", _frames, _heavy, _checks)); if (game) h.Note(string.Format("Loading burst: {0} shaders compiled, {1} buffers of 64 MB filled, {2} refused because memory was full", _burstShaders, _burstBuffers, _burstFull));
                if (_inject && !_injected && g.Fail == 0) h.Note("Self-test    : NOT DONE, too few checked frames in this run");
                if (_burstError != null && g.Fail == 0) { if (h.Mismatches == 0) throw new Exception("burst thread: " + _burstError); h.Note("Burst thread error: " + _burstError); }
            }
        }
    }
}
