using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;

namespace Clockmaxxer
{
    // Calls only this test needs: vertex input, specialization constants, indexed draws, dynamic uniform offsets, timestamps.
    public sealed partial class VkGpu
    {
        [SuppressUnmanagedCodeSecurity] private delegate void D_sgPipe(IntPtr c, uint point, ulong pipe);
        [SuppressUnmanagedCodeSecurity] private delegate void D_sgSet(IntPtr c, uint point, ulong layout, uint first, uint n, ref ulong set, uint nd, ref uint dyn);
        [SuppressUnmanagedCodeSecurity] private delegate void D_sgConst(IntPtr c, ulong layout, uint stages, uint off, uint size, ref uint v);
        [SuppressUnmanagedCodeSecurity] private delegate void D_sgDraw(IntPtr c, uint v, uint i, uint fv, uint fi);
        [SuppressUnmanagedCodeSecurity] private delegate void D_sgDrawIdx(IntPtr c, uint n, uint inst, uint first, int baseV, uint fi);
        private delegate void D_sgVb(IntPtr c, uint first, uint n, ref ulong buf, ref ulong off);
        private delegate void D_sgIb(IntPtr c, ulong buf, ulong off, uint type);
        private delegate void D_sgQReset(IntPtr c, ulong pool, uint first, uint n);
        private delegate void D_sgQWrite(IntPtr c, ulong stage, ulong pool, uint q);
        private delegate int D_sgQGet(IntPtr d, ulong pool, uint first, uint n, UIntPtr size, IntPtr data, ulong stride, uint flags);
        private delegate int D_sgFormat(IntPtr pd, uint format, uint type, uint tiling, uint usage, uint flags, IntPtr o);

        // Own delegate types for calls the shared code uses too: Fn caches one type per name and must not see a second one.
        private T SgRaw<T>(string name) where T : class { IntPtr p = Gipa(_inst, name); if (p == IntPtr.Zero) throw new Exception("Vulkan function not available: " + name); return (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T)); }

        // Records many small draws with little overhead, plus batched image barriers. Used by one thread only.
        public sealed class SgRec
        {
            private readonly D_sgPipe _pipe; private readonly D_sgSet _set; private readonly D_sgConst _const; private readonly D_sgDraw _draw; private readonly D_sgDrawIdx _idx; private readonly D_vPP _bar;
            private readonly IntPtr _m, _d; private int _n; private IntPtr _c; private ulong _layout, _frame, _lastPipe, _lastMat; public int Draws;
            public SgRec(VkGpu g)
            {
                _pipe = g.SgRaw<D_sgPipe>("vkCmdBindPipeline"); _set = g.SgRaw<D_sgSet>("vkCmdBindDescriptorSets"); _const = g.SgRaw<D_sgConst>("vkCmdPushConstants"); _draw = g.SgRaw<D_sgDraw>("vkCmdDraw"); _idx = g.SgRaw<D_sgDrawIdx>("vkCmdDrawIndexed"); _bar = g.Fn<D_vPP>("vkCmdPipelineBarrier2");
                _m = g._keep.Mem(8 * 96); _d = g._keep.Struct(64, 1000314003); VkArena.P(_d, 56, _m);
            }
            public void Attach(VkCmd c, ulong layout, ulong frame, ulong screen, ulong material)
            {
                _c = c.Handle; _layout = layout; _frame = frame; _lastPipe = _lastMat = 0; uint z = 0; _set(_c, 0, layout, 2, 1, ref screen, 0, ref z); Object(0); Material(material); for (uint i = 0; i < 4; i++) Const(i, 0);
            }
            public void Pipe(VkPipe p) { if (p.Handle == _lastPipe) return; _lastPipe = p.Handle; _pipe(_c, 0, p.Handle); }
            public void Material(ulong set) { if (set == _lastMat) return; _lastMat = set; uint z = 0; _set(_c, 0, _layout, 1, 1, ref set, 0, ref z); }
            public void Object(uint offset) { _set(_c, 0, _layout, 0, 1, ref _frame, 1, ref offset); }
            public void Const(uint index, uint v) { _const(_c, _layout, Vk.SH_VERTEX | Vk.SH_FRAGMENT, index * 4, 4, ref v); }
            public void Draw(uint n) { _draw(_c, n, 1, 0, 0); Draws++; }
            public void DrawIdx(uint n, uint first, int baseV) { _idx(_c, n, 1, first, baseV, 0); Draws++; }
            public void Bar(VkImg im, uint from, uint to, ulong ss, ulong sa, ulong ds, ulong da) { Bar(im.Handle, im.Aspect, from, to, ss, sa, ds, da); }
            public void Bar(ulong image, uint aspect, uint from, uint to, ulong ss, ulong sa, ulong ds, ulong da)
            {
                if (_n == 8) throw new Exception("too many barriers in one batch"); IntPtr m = IntPtr.Add(_m, _n++ * 96);
                VkArena.I(m, 0, 1000314002); VkArena.L(m, 16, ss); VkArena.L(m, 24, sa); VkArena.L(m, 32, ds); VkArena.L(m, 40, da); VkArena.I(m, 48, from, to, uint.MaxValue, uint.MaxValue); VkArena.L(m, 64, image); VkArena.I(m, 72, aspect, 0, 1, 0, 1);
            }
            public void Flush(VkCmd c) { if (_n == 0) return; VkArena.I(_d, 48, (uint)_n); _bar(c.Handle, _d); _n = 0; }
        }

        public void SgMeshInput(VkCmd c, VkBuf vb, VkBuf ib) { ulong b = vb.Handle, z = 0; Fn<D_sgVb>("vkCmdBindVertexBuffers")(c.Handle, 0, 1, ref b, ref z); Fn<D_sgIb>("vkCmdBindIndexBuffer")(c.Handle, ib.Handle, 0, 0); }
        public bool SgSamples2(uint format, uint usage) { using (var a = new VkArena()) { IntPtr p = a.Mem(32); return Fn<D_sgFormat>("vkGetPhysicalDeviceImageFormatProperties")(_pd, format, 1, 0, usage, 0, p) == 0 && (Marshal.ReadInt32(p, 20) & 2) != 0; } }
        // Uniform buffer whose offset is given at bind time (one descriptor for all objects of a frame).
        public void SgDynamicUniform(ulong set, uint slot, VkBuf b, ulong off, ulong range)
        {
            using (var a = new VkArena()) { IntPtr i = a.Mem(24), w = a.Struct(64, 35); VkArena.L(i, 0, b.Handle); VkArena.L(i, 8, off); VkArena.L(i, 16, range); VkArena.L(w, 16, set); VkArena.I(w, 24, slot, 0, 1, 8); VkArena.P(w, 48, i); Fn<D_upd>("vkUpdateDescriptorSets")(_dev, 1, w, 0, IntPtr.Zero); }
        }
        // ---- timestamps
        public double SgTickNs() { using (var a = new VkArena()) { IntPtr p = a.Mem(1024); Fn<D_vPP>("vkGetPhysicalDeviceProperties")(_pd, p); var f = new float[1]; Marshal.Copy(IntPtr.Add(p, 296 + 424), f, 0, 1); return f[0]; } } // limits.timestampPeriod
        public ulong SgQueries(uint n) { using (var a = new VkArena()) { IntPtr c = a.Struct(32, 11); VkArena.I(c, 20, 2, n); ulong o; Ck(Fn<D_make>("vkCreateQueryPool")(_dev, c, IntPtr.Zero, out o), "vkCreateQueryPool"); return o; } }
        public void SgResetQueries(VkCmd c, ulong pool, uint first, uint n) { Fn<D_sgQReset>("vkCmdResetQueryPool")(c.Handle, pool, first, n); }
        public void SgStamp(VkCmd c, ulong pool, uint q) { Fn<D_sgQWrite>("vkCmdWriteTimestamp2")(c.Handle, Vk.S_ALL, pool, q); }
        public bool SgReadStamps(ulong pool, uint first, out long t0, out long t1) { using (var a = new VkArena()) { IntPtr p = a.Mem(16); int r = Fn<D_sgQGet>("vkGetQueryPoolResults")(_dev, pool, first, 2, (UIntPtr)16u, p, 8, 1); if (r < 0) Ok(r, "vkGetQueryPoolResults"); t0 = Marshal.ReadInt64(p, 0); t1 = Marshal.ReadInt64(p, 8); return r == 0; } }

        // Colour is kept, depth is tested but never written (store op NONE), so shaders may read the same depth image.
        public void SgRenderReadDepth(VkCmd c, uint w, uint h, ulong color, VkImg depth, uint layout)
        {
            using (var a = new VkArena())
            {
                IntPtr at = a.Struct(72, 1000044001), r = a.Struct(72, 1000044000), d = a.Struct(72, 1000044001), v = a.Mem(24); VkArena.L(at, 16, color); VkArena.I(at, 24, Vk.L_COLOR); VkArena.L(d, 16, depth.View); VkArena.I(d, 24, layout); VkArena.I(d, 44, 0, 1000301000);
                VkArena.I(r, 28, w, h, 1); VkArena.I(r, 44, 1); VkArena.P(r, 48, at); VkArena.P(r, 56, d); Fn<D_vPP>("vkCmdBeginRendering")(c.Handle, r);
                VkArena.F(v, 0, 0, h, w, -(float)h, 0, 1); Fn<D_vp>("vkCmdSetViewport")(c.Handle, 0, 1, v); Fn<D_vp>("vkCmdSetScissor")(c.Handle, 0, 1, a.U32s(0, 0, w, h));
            }
        }
        // Mesh pipeline: 32-byte vertices (position, normal, uv), LESS_OR_EQUAL depth test, no blending. variant and uniq become specialization constants.
        public VkPipe SgMeshPipe(ulong vs, ulong fs, string fsEntry, uint[] colors, uint samples, bool depthWrite, uint cull, float bias, int variant, float uniq, ulong layout)
        {
            using (var a = new VkArena())
            {
                if (fs == 0 && Validation) { fs = EmptyFragment(); fsEntry = "main"; }
                IntPtr data = a.Mem(32), me = a.Mem(8 * 16), si = a.Mem(32); VkArena.I(data, 0, (uint)variant, (uint)(variant & 3), (uint)(variant >> 2 & 1), (uint)(variant >> 3)); VkArena.F(data, 16, uniq); VkArena.I(data, 20, (uint)(variant & 7), (uint)(variant + 3 & 7), (uint)(variant + 5 & 7));
                for (int i = 0; i < 8; i++) { VkArena.I(me, i * 16, (uint)i, (uint)i * 4); VkArena.L(me, i * 16 + 8, 4); } VkArena.I(si, 0, 8); VkArena.P(si, 8, me); VkArena.L(si, 16, 32); VkArena.P(si, 24, data);
                int ns = fs != 0 ? 2 : 1; IntPtr st = a.Mem(ns * 48); VkArena.I(st, 0, 18); VkArena.I(st, 20, Vk.SH_VERTEX); VkArena.L(st, 24, vs); VkArena.P(st, 32, a.Str("VSMain")); VkArena.P(st, 40, si);
                if (ns == 2) { VkArena.I(st, 48, 18); VkArena.I(st, 68, Vk.SH_FRAGMENT); VkArena.L(st, 72, fs); VkArena.P(st, 80, a.Str(fsEntry)); VkArena.P(st, 88, si); }
                IntPtr vi = a.Struct(48, 19), ia = a.Struct(32, 20), vp = a.Struct(48, 22), rs = a.Struct(64, 23), ms = a.Struct(48, 24), ds = a.Struct(104, 25), cb = a.Struct(56, 26), dy = a.Struct(32, 27), rc = a.Struct(40, 1000044002), c = a.Struct(144, 28);
                VkArena.I(vi, 20, 1); VkArena.P(vi, 24, a.U32s(0, 32, 0)); VkArena.I(vi, 32, 3); VkArena.P(vi, 40, a.U32s(0, 0, Vk.F_RGB32F, 0, 1, 0, Vk.F_RGB32F, 12, 2, 0, Vk.F_RG32F, 24));
                VkArena.I(ia, 20, 3); VkArena.I(vp, 20, 1); VkArena.I(vp, 32, 1); VkArena.I(rs, 32, cull, 1); if (bias != 0) { VkArena.I(rs, 40, 1); VkArena.F(rs, 44, bias, 0, 2f); } VkArena.F(rs, 56, 1f); VkArena.I(ms, 20, samples);
                VkArena.I(ds, 20, 1, depthWrite ? 1u : 0u, 3); for (int i = 0; i < 2; i++) VkArena.I(ds, 40 + i * 28, 0, 0, 0, 7); VkArena.F(ds, 100, 1f);
                IntPtr at = a.Mem(Math.Max(1, colors.Length) * 32); for (int i = 0; i < colors.Length; i++) VkArena.I(at, i * 32 + 28, 0xF); VkArena.I(cb, 28, (uint)colors.Length); VkArena.P(cb, 32, at); VkArena.I(dy, 20, 2); VkArena.P(dy, 24, a.U32s(0, 1));
                VkArena.I(rc, 20, (uint)colors.Length); VkArena.P(rc, 24, a.U32s(colors)); VkArena.I(rc, 32, Vk.F_D32);
                VkArena.P(c, 8, rc); VkArena.I(c, 20, (uint)ns); VkArena.P(c, 24, st); VkArena.P(c, 32, vi); VkArena.P(c, 40, ia); VkArena.P(c, 56, vp); VkArena.P(c, 64, rs); VkArena.P(c, 72, ms); VkArena.P(c, 80, ds); VkArena.P(c, 88, cb); VkArena.P(c, 96, dy); VkArena.L(c, 104, layout); Marshal.WriteInt32(c, 136, -1);
                ulong o; Ck(Fn<D_makeN>("vkCreateGraphicsPipelines")(_dev, 0, 1, c, IntPtr.Zero, out o), "vkCreateGraphicsPipelines (mesh)"); return new VkPipe { Handle = o, Layout = layout, Point = 0, PushStages = Vk.SH_VERTEX | Vk.SH_FRAGMENT };
            }
        }
    }

    // Siege-like load: 240 fps, 4K output reconstructed from 1920x1080 with 2x MSAA (checkerboard), 1000-3000 small draws a frame,
    // temporal anti-aliasing in a pixel shader or on async compute, match-load streaming on the copy queue, flashes and idle gaps.
    // SiegeClock: 120 fps, light scene, a tiny shader fills the gaps, full-weight flashes on top. No game code, files or processes are used.
    public static class VkSiege
    {
        public static void Siege(VkHost h) { Run(h, false); }
        public static void SiegeClock(VkHost h) { Run(h, true); }
        private static void Run(VkHost h, bool clocked)
        {
            var e = new Engine(h, clocked); bool joined = true; try { e.Go(); } finally { joined = e.Stop(); }
            if (h.Gpu.Fail != 0) return; if (e.LoadError != "") throw new Exception("loader thread: " + e.LoadError); if (!joined) throw new Exception("the loader thread did not stop in 15 s");
        }

        private sealed class Cfg { public int Objects = 850, Shadow = 300, Ui = 100, Big, Small; public double K = 1; public float Flash; public bool TaaCs, Verify, Loading; }
        // One streamed "map chunk": two textures, one buffer and one pipeline, created on the loader thread.
        private sealed class Asset { public VkImg[] Tex = new VkImg[2]; public VkBuf Buf; public VkPipe Pipe; public ulong CopyV, LastDirect; public int Slot; }
        private sealed class Stat { public long Frames, Draws; public double Sec, Gpu, GpuMax, Cpu; }

        private sealed class Engine
        {
            private const int R = 3; // frames in flight
            private const uint UW = 3840, UH = 2160, HW = 1920, HH = 1080, ShadowSize = 2048, TexSize = 2048, RO = 4; // RO: read-only depth layout, for sampling and depth test at once
            private const int TexMips = 10, Sets = 6, SetTex = 8, Variants = 48, Meshes = 32, MaxObj = 1300, ObjCb = 256, FrameCb = 256, MaxAssets = 24, AssetSlots = 32, Loaders = 3;
            private const uint AssetBytes = 4u * 1024 * 1024, F_R11 = 122, Section = 65536, Block = Section * 3, Checked = Section * 2 + 16384;
            private const ulong SlotBytes = FrameCb + (ulong)MaxObj * ObjCb, CW = Vk.A_COLOR_READ | Vk.A_COLOR_WRITE, DW = Vk.A_DEPTH_READ | Vk.A_DEPTH_WRITE, FC = Vk.S_FRAGMENT | Vk.S_COMPUTE, RW = Vk.A_SHADER_READ | Vk.A_SHADER_WRITE;
            private const double TargetMs = 3.5;
            private static readonly uint[] GbFormats = { Vk.F_RGBA8, Vk.F_RGB10A2, Vk.F_RG16F };

            private readonly VkHost h; private readonly VkGpu g; private readonly bool _clocked, _direct, _fineSleep; private readonly double _limit; private readonly VkGpu.SgRec _rec;
            private readonly VkImg[] _gb = new VkImg[3], _hist = new VkImg[2], _bloom = new VkImg[2], _tex = new VkImg[Sets * SetTex]; private VkImg _depth, _lit, _ao, _shadow, _res, _out;
            private VkBuf _ring, _vb, _ib, _noise, _check, _cnt, _back, _fill; private readonly VkBuf[] _lights = new VkBuf[R], _loadBuf = new VkBuf[Loaders];
            private ulong _gfx, _cs, _ck, _query, _vsMain, _psAsset; private double _tick;
            private readonly ulong[] _gfxSet = new ulong[R], _csSet = new ulong[R], _screen = new ulong[2], _uav = new ulong[2], _mat = new ulong[Sets], _assetSet = new ulong[AssetSlots];
            private readonly VkPipe[] _geo = new VkPipe[Variants], _pre = new VkPipe[8], _shPipe = new VkPipe[4];
            private VkPipe _light, _boom, _resolve, _taa, _bloomDown, _bloomBlur, _tone, _ui, _cAo, _cLights, _cTaa, _cInspect, _kHash, _kFp16, _kLds, _kPoison, _kCompare, _kFill;
            private readonly VkCmd[] _cd = new VkCmd[R * 5], _ca = new VkCmd[R * 2], _cf = new VkCmd[R], _cl = new VkCmd[Loaders]; private VkCmd _cx;
            private readonly ulong[] _dv = new ulong[R], _av = new ulong[R], _acq = new ulong[R], _loadV = new ulong[Loaders]; private ulong[] _done; private ulong _lastAsync, _fillV;
            private readonly bool[] _timed = new bool[R], _slotFlash = new bool[R], _slotCheck = new bool[R]; private int _slot; private uint _frame, _fillIters = 900000; private bool _hasPrev; private float _prevTime;
            private readonly uint[] _idxCount = new uint[Meshes], _idxStart = new uint[Meshes]; private readonly int[] _baseV = new int[Meshes], _oMesh = new int[MaxObj], _oVar = new int[MaxObj], _oTab = new int[MaxObj];
            private readonly float[] _oX = new float[MaxObj], _oY = new float[MaxObj], _oZ = new float[MaxObj], _oS = new float[MaxObj], _oR = new float[MaxObj], _obj = new float[MaxObj * ObjCb / 4], _fd = new float[FrameCb / 4], _prevVp = new float[16];
            private double _k = 1, _gpuMs, _flashMs, _cpuMs, _next; private int _draws; private long _n, _frames, _checksRun, _made, _freed; private Stat _stat; private readonly Dictionary<string, Stat> _stats = new Dictionary<string, Stat>(); private readonly List<string> _order = new List<string>();

            private readonly Queue<Asset> _ready = new Queue<Asset>(), _grave = new Queue<Asset>(); private readonly List<Asset> _active = new List<Asset>(); private readonly Stack<int> _free = new Stack<int>();
            private int _live; private volatile bool _loadOn, _loadStop; private Thread _loader; private byte[] _rand; private ulong _texBytes; public volatile string LoadError = "";

            // ---- setup ------------------------------------------------------------------------------
            public Engine(VkHost host, bool clocked)
            {
                h = host; g = h.Gpu; _clocked = clocked; _limit = clocked ? 120 : 240; _rec = new VkGpu.SgRec(g); _direct = g.SwapW == UW && g.SwapH == UH;
                var sw = Stopwatch.StartNew(); for (int i = 0; i < 4; i++) Thread.Sleep(1); _fineSleep = sw.Elapsed.TotalMilliseconds < 9; // Windows sleeps up to 16 ms unless a finer timer is active
                foreach (uint f in new[] { Vk.F_RGBA8, Vk.F_RGB10A2, Vk.F_RG16F, F_R11 }) if (!g.SgSamples2(f, Vk.U_COLOR | Vk.U_SAMPLED)) throw new Exception("This GPU does not support 2x MSAA for format " + f);
                if (!g.SgSamples2(Vk.F_D32, Vk.U_DEPTH | Vk.U_SAMPLED)) throw new Exception("This GPU does not support 2x MSAA depth");
                _tick = g.SgTickNs(); if (!(_tick > 0.01 && _tick < 10000)) throw new Exception("Unusable timestamp period: " + _tick); _query = g.SgQueries(2 * R);
                for (int i = 0; i < _cd.Length; i++) _cd[i] = g.Cmd(g.Graphics); for (int i = 0; i < _ca.Length; i++) _ca[i] = g.Cmd(g.Compute); for (int i = 0; i < R; i++) { _cf[i] = g.Cmd(g.Compute); _acq[i] = g.Semaphore(); } for (int i = 0; i < Loaders; i++) _cl[i] = g.Cmd(g.Transfer);
                _cx = g.Cmd(g.Compute); _done = new ulong[g.SwapImages.Length]; for (int i = 0; i < _done.Length; i++) _done[i] = g.Semaphore();
                if (g.PresentModeName.StartsWith("fifo")) h.Note("Presentation waits for the display, so GPU times include waiting and the load is lighter than intended");
                Targets(); if (!Buffers()) return; Descriptors(); Pipelines(); if (!References()) return;
                for (int i = AssetSlots - 1; i >= 0; i--) _free.Push(i); _loader = new Thread(LoaderLoop) { IsBackground = true }; _loader.Start();
            }

            private void Targets()
            {
                const uint CS = Vk.U_COLOR | Vk.U_SAMPLED; for (int i = 0; i < 3; i++) _gb[i] = g.Image(HW, HH, 1, GbFormats[i], CS, 2);
                _depth = g.Image(HW, HH, 1, Vk.F_D32, Vk.U_DEPTH | Vk.U_SAMPLED, 2); _lit = g.Image(HW, HH, 1, F_R11, CS, 2); _ao = g.Image(HW / 2, HH / 2, 1, Vk.F_R16F, Vk.U_STORAGE | Vk.U_SAMPLED); _shadow = g.Image(ShadowSize, ShadowSize, 1, Vk.F_D32, Vk.U_DEPTH | Vk.U_SAMPLED); _res = g.Image(UW, UH, 1, Vk.F_RGBA16F, CS);
                for (int i = 0; i < 2; i++) { _hist[i] = g.Image(UW, UH, 1, Vk.F_RGBA16F, CS | Vk.U_STORAGE); _bloom[i] = g.Image(UW / 4, UH / 4, 1, F_R11, CS); }
                if (!_direct) _out = g.Image(UW, UH, 1, Vk.F_RGBA8, Vk.U_COLOR | Vk.U_COPY_SRC); // desktop is not 4K: draw at 4K all the same, then scale
            }
            // Copies all mips of a BC7 texture out of an upload buffer; returns the first byte after the data. c = null: size only.
            private ulong CopyTexture(VkCmd c, VkImg t, VkBuf src, ulong off)
            {
                for (int m = 0; m < TexMips; m++) { ulong size = TexSize >> m; off = (off + 511) & ~511UL; if (c != null) g.Copy(c, src, off, t, (uint)m); off += size / 4 * (size / 4) * 16; } return off;
            }
            private void UploadTexture(VkCmd c, VkImg t, VkBuf src, ulong off)
            {
                g.Barrier(c, t, Vk.L_UNDEFINED, Vk.L_COPY_DST, 0, 0, Vk.S_TRANSFER, Vk.A_COPY_WRITE); CopyTexture(c, t, src, off); g.Barrier(c, t, Vk.L_COPY_DST, Vk.L_READ, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_ALL, Vk.A_MEM_READ);
            }
            private static ulong Align(ulong v) { return (v + 65535UL) & ~65535UL; }

            private bool Buffers()
            {
                _ring = g.Buffer(SlotBytes * R, Vk.B_UNIFORM, 1); for (int i = 0; i < R; i++) _lights[i] = g.Buffer(256 * 16, Vk.B_STORAGE);
                _check = g.Buffer(Block * 4UL * (1 + R), Vk.B_STORAGE | Vk.B_COPY_DST); _cnt = g.Buffer(256 * (R + 1), Vk.B_STORAGE | Vk.B_COPY_SRC | Vk.B_COPY_DST); _back = g.Buffer(256 * (R + 1), Vk.B_COPY_DST, 2); if (_clocked) _fill = g.Buffer(65536 * R, Vk.B_STORAGE);
                // Random bits are valid BC7 blocks. Written once by the CPU before any GPU use.
                _texBytes = CopyTexture(null, null, null, 0); _rand = new byte[16 * 1024 * 1024]; new Random(77).NextBytes(_rand); _noise = g.Buffer((ulong)_rand.Length, Vk.B_COPY_SRC, 1); Marshal.Copy(_rand, 0, _noise.Map, _rand.Length);
                for (int i = 0; i < Loaders; i++) _loadBuf[i] = g.Buffer(2 * Align(_texBytes) + AssetBytes, Vk.B_COPY_SRC, 1);

                // 32 small lumpy meshes (96-504 triangles), 32-byte vertices, 16-bit indices
                var v = new List<float>(); var ix = new List<short>(); var rng = new Random(9070);
                for (int m = 0; m < Meshes; m++)
                {
                    int rings = 6 + (m % 5) * 2, segs = 8 + (m % 7) * 2; _baseV[m] = v.Count / 8; _idxStart[m] = (uint)ix.Count;
                    for (int r = 0; r <= rings; r++) for (int s = 0; s <= segs; s++)
                    {
                        double th = Math.PI * r / rings, ph = 2 * Math.PI * s / segs, rad = 1 + 0.18 * Math.Sin(ph * (2 + m % 4)) * Math.Sin(th * (1 + m % 3)); float nx = (float)(Math.Sin(th) * Math.Cos(ph)), ny = (float)Math.Cos(th), nz = (float)(Math.Sin(th) * Math.Sin(ph));
                        v.AddRange(new[] { nx * (float)rad, ny * (float)rad, nz * (float)rad, nx, ny, nz, 2f * s / segs, (float)r / rings });
                    }
                    for (int r = 0; r < rings; r++) for (int s = 0; s < segs; s++) { int a = r * (segs + 1) + s, b = a + segs + 1; ix.Add((short)a); ix.Add((short)(a + 1)); ix.Add((short)b); ix.Add((short)b); ix.Add((short)(a + 1)); ix.Add((short)(b + 1)); }
                    _idxCount[m] = (uint)ix.Count - _idxStart[m];
                }
                uint vbBytes = (uint)v.Count * 4, ibBytes = (uint)ix.Count * 2; if (vbBytes < 16384 * 4) throw new Exception("Vertex data is smaller than the result check expects");
                _vb = g.Buffer(vbBytes, Vk.B_VERTEX | Vk.B_STORAGE | Vk.B_COPY_DST); _ib = g.Buffer(ibBytes, Vk.B_INDEX | Vk.B_COPY_DST); VkBuf up = g.Buffer((ulong)vbBytes + ibBytes, Vk.B_COPY_SRC, 1); Marshal.Copy(v.ToArray(), 0, up.Map, v.Count); Marshal.Copy(ix.ToArray(), 0, IntPtr.Add(up.Map, (int)vbBytes), ix.Count);

                for (int i = 0; i < _tex.Length; i++) _tex[i] = g.Image(TexSize, TexSize, TexMips, Vk.F_BC7, Vk.U_COPY_DST | Vk.U_SAMPLED);
                VkCmd t = _cl[0], c = _cd[0]; if (!g.Begin(t)) return false; g.Copy(t, up, 0, _vb, 0, vbBytes); g.Copy(t, up, vbBytes, _ib, 0, ibBytes); for (int i = 0; i < _tex.Length; i++) UploadTexture(t, _tex[i], _noise, (ulong)(i % 16) * 512 * 1024);
                g.Barrier(t, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_ALL, Vk.A_MEM_READ); ulong tv = g.Submit(g.Transfer, t, "setup copy"); if (tv == 0) return false;
                // First layouts. Colour images start at zero (Direct3D does that by itself): the history is read before it is first written.
                if (!g.Begin(c)) return false;
                foreach (VkImg im in new[] { _gb[0], _gb[1], _gb[2], _lit, _res, _hist[0], _hist[1], _bloom[0], _bloom[1] }) { g.Barrier(c, im, Vk.L_UNDEFINED, Vk.L_COLOR, 0, 0, Vk.S_COLOR, CW); g.BeginRender(c, im.W, im.H, new[] { im.View }, new float[4]); g.EndRender(c); g.Barrier(c, im, Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_ALL, Vk.A_MEM_READ); }
                g.Barrier(c, _ao, Vk.L_UNDEFINED, Vk.L_READ, 0, 0, Vk.S_ALL, Vk.A_MEM_READ); g.Barrier(c, _depth, Vk.L_UNDEFINED, RO, 0, 0, Vk.S_ALL, Vk.A_MEM_READ); g.Barrier(c, _shadow, Vk.L_UNDEFINED, RO, 0, 0, Vk.S_ALL, Vk.A_MEM_READ);
                ulong gv = g.Submit(g.Graphics, c, "setup layouts", new[] { new VkWait(g.Transfer, tv, Vk.S_ALL) }); if (gv == 0 || !g.Wait(g.Transfer, tv, "setup copy") || !g.Wait(g.Graphics, gv, "setup layouts")) return false; g.Free(up);

                for (int i = 0; i < MaxObj; i++)
                {
                    bool wall = i < 24; double a = (rng.NextDouble() * 2 - 1) * 1.4, d = wall ? 40 + rng.NextDouble() * 30 : 4 + Math.Pow(rng.NextDouble(), 0.7) * 55;
                    _oX[i] = (float)(Math.Sin(a) * d); _oZ[i] = (float)(Math.Cos(a) * d); _oY[i] = (float)((rng.NextDouble() * 2 - 1) * (wall ? 14 : 2 + d * 0.35)); _oS[i] = wall ? 9f + (float)rng.NextDouble() * 9f : 0.25f + (float)rng.NextDouble() * 1.3f; _oR[i] = (float)rng.NextDouble() * 6.28f;
                    _oMesh[i] = rng.Next(Meshes); _oVar[i] = (i / 4 * 29 + 7) % Variants; _oTab[i] = (i / 3) % Sets; int o = i * (ObjCb / 4) + 24; for (int k = 0; k < 4; k++) _obj[o + k] = 0.3f + 0.7f * (float)rng.NextDouble(); _obj[o + 4] = _oR[i];
                }
                return true;
            }

            private void Descriptors()
            {
                const uint UD = 8, SB = Vk.D_STORAGE_BUFFER; ulong aniso = g.Sampler(true, true, 8), lin = g.Sampler(true, false, 0);
                var f = new[] { new VkBind(Vk.B, Vk.D_UNIFORM), new VkBind(Vk.B + 1, UD), new VkBind(Vk.T, SB), new VkBind(Vk.S, Vk.D_SAMPLER), new VkBind(Vk.S + 1, Vk.D_SAMPLER) }; var m = new[] { new VkBind(Vk.T, Vk.D_SAMPLED, SetTex), new VkBind(Vk.T + 8, SB) };
                var cf = new[] { new VkBind(Vk.B, Vk.D_UNIFORM), new VkBind(Vk.U, SB), new VkBind(Vk.U + 1, SB), new VkBind(Vk.S, Vk.D_SAMPLER), new VkBind(Vk.S + 1, Vk.D_SAMPLER) }; var u = new[] { new VkBind(Vk.U, Vk.D_STORAGE_IMAGE), new VkBind(Vk.U + 1, Vk.D_STORAGE_IMAGE) };
                var s = new VkBind[12]; for (uint i = 0; i < 12; i++) s[i] = new VkBind(Vk.T + i, Vk.D_SAMPLED);
                ulong fl = g.SetLayout(false, f), ml = g.SetLayout(false, m), cl = g.SetLayout(false, cf), ul = g.SetLayout(false, u), sl = g.SetLayout(false, s); _gfx = g.Layout(16, Vk.SH_VERTEX | Vk.SH_FRAGMENT, fl, ml, sl); _cs = g.Layout(0, 0, cl, ul, sl);
                _ck = g.Layout(16, Vk.SH_COMPUTE, g.SetLayout(true, new VkBind(Vk.U, SB), new VkBind(Vk.U + 1, SB), new VkBind(Vk.U + 2, SB), new VkBind(Vk.T, SB)));
                for (int i = 0; i < R; i++)
                {
                    ulong at = (ulong)i * SlotBytes; _gfxSet[i] = g.Set(fl, f); g.Update(_gfxSet[i], new VkGpu.Writes().Buf(Vk.B, _ring, at, FrameCb, true).Buf(Vk.T, _lights[i]).Smp(Vk.S, aniso).Smp(Vk.S + 1, lin)); g.SgDynamicUniform(_gfxSet[i], Vk.B + 1, _ring, at + FrameCb, ObjCb);
                    _csSet[i] = g.Set(cl, cf); g.Update(_csSet[i], new VkGpu.Writes().Buf(Vk.B, _ring, at, FrameCb, true).Buf(Vk.U, _lights[i]).Buf(Vk.U + 1, _cnt, 256 * R, 256).Smp(Vk.S, aniso).Smp(Vk.S + 1, lin));
                }
                // One screen set per history parity: slot 8 is always the previous history and slot 9 the current one, so no shader names an image that is being written.
                for (int cur = 0; cur < 2; cur++)
                {
                    var w = new VkGpu.Writes(); VkImg[] im = { _gb[0], _gb[1], _gb[2], _depth, _lit, _ao, _shadow, _res, _hist[cur ^ 1], _hist[cur], _bloom[0], _bloom[1] }; for (uint i = 0; i < 12; i++) w.Img(Vk.T + i, im[i].View, i == 3 || i == 6 ? RO : Vk.L_READ);
                    _screen[cur] = g.Set(sl, s); g.Update(_screen[cur], w); _uav[cur] = g.Set(ul, u); g.Update(_uav[cur], new VkGpu.Writes().Img(Vk.U, _ao.View, Vk.L_GENERAL).Img(Vk.U + 1, _hist[cur].View, Vk.L_GENERAL));
                }
                for (int i = 0; i < Sets; i++) { var w = new VkGpu.Writes().Buf(Vk.T + 8, _vb); for (uint k = 0; k < SetTex; k++) w.Img(Vk.T, _tex[i * SetTex + (int)k].View, Vk.L_READ, k); _mat[i] = g.Set(ml, m); g.Update(_mat[i], w); }
                for (int i = 0; i < AssetSlots; i++) _assetSet[i] = g.Set(ml, m);
            }

            // blend: 0 off, 1 alpha, 2 additive
            private VkPipe Full(string vs, string ps, uint format, uint samples = 1, int blend = 0, uint depth = 0)
            {
                return g.GraphicsPipe(new VkGfx { Vertex = h.Module("siege." + vs), VertexEntry = vs, Fragment = h.Module("siege." + ps), FragmentEntry = ps, Colors = new[] { format }, Samples = samples, Blend = blend, Depth = depth, DepthTest = depth != 0, DepthCompare = 3 }, _gfx, Vk.SH_VERTEX | Vk.SH_FRAGMENT);
            }
            private void Pipelines()
            {
                _vsMain = h.Module("siege.VSMain"); _psAsset = h.Module("siege.PSGeoAsset"); ulong alpha = h.Module("siege.PSAlpha"), geo = h.Module("siege.PSGeo"); var none = new uint[0];
                for (int i = 0; i < 4; i++) { _pre[i] = g.SgMeshPipe(_vsMain, 0, null, none, 2, true, 0, 0, i, 0, _gfx); _pre[i + 4] = g.SgMeshPipe(_vsMain, alpha, "PSAlpha", none, 2, true, 0, 0, i, 0, _gfx); _shPipe[i] = g.SgMeshPipe(_vsMain, 0, null, none, 1, true, 0, 1000, i, 0, _gfx); }
                for (int v = 0; v < Variants; v++) _geo[v] = g.SgMeshPipe(_vsMain, geo, "PSGeo", GbFormats, 2, v % 6 == 0, v % 5 == 0 ? 2u : 0u, 0, v, 0, _gfx);
                uint outF = _direct ? g.SwapFormat : Vk.F_RGBA8; _light = Full("VSFull", "PSLight", F_R11, 2); _boom = Full("VSBoom", "PSBoom", F_R11, 2, 2, Vk.F_D32); _resolve = Full("VSFull", "PSResolve", Vk.F_RGBA16F); _taa = Full("VSFull", "PSTaa", Vk.F_RGBA16F);
                _bloomDown = Full("VSFull", "PSBloomDown", F_R11); _bloomBlur = Full("VSFull", "PSBloomBlur", F_R11); _tone = Full("VSFull", "PSTone", outF); _ui = Full("VSUi", "PSUi", outF, 1, 1);
                Func<string, ulong, VkPipe> cs = (n, lay) => g.ComputePipe(h.Module(n), n.Substring(n.IndexOf('.') + 1), lay); _cAo = cs("siege.CSAo", _cs); _cLights = cs("siege.CSLights", _cs); _cTaa = cs("siege.CSTaa", _cs); _cInspect = cs("siege.CSInspect", _cs);
                _kHash = cs("siege_check.CSHash", _ck); _kFp16 = cs("siege_check.CSFp16", _ck); _kLds = cs("siege_check.CSLds", _ck); _kPoison = cs("siege_check.CSPoison", _ck); _kCompare = cs("siege_check.CSCompare", _ck); _kFill = cs("siege_check.CSFill", _ck);
            }

            // ---- result checks: fixed-input work whose output must be bit-identical every time --------
            private void Checks(VkCmd c, int block)
            {
                ulong at = (ulong)block * Block * 4, sec = Section * 4;
                g.Bind(c, _kHash); g.Push(c, _kHash, 0, new VkGpu.Writes().Buf(Vk.U, _check, at, sec).Buf(Vk.T, _vb)); g.Constants(c, _kHash, 48, 4321, 16383, 0); g.Dispatch(c, Section / 64);
                g.Bind(c, _kFp16); g.Push(c, _kFp16, 0, new VkGpu.Writes().Buf(Vk.U + 1, _check, at + sec, sec)); g.Constants(c, _kFp16, 32, 778, 16383, 0); g.Dispatch(c, 512);
                g.Bind(c, _kLds); g.Push(c, _kLds, 0, new VkGpu.Writes().Buf(Vk.U, _check, at + 2 * sec, sec)); g.Constants(c, _kLds, 16, 779, 16383, 0); g.Dispatch(c, 256);
            }
            // Poisons block 1 + s, fills it again and compares it with block 0. Counters go to the CPU: wrong hash, FP16, LDS values, (unused), compared values.
            private void VerifiedChecks(VkCmd c, int s)
            {
                ulong at = (ulong)s * 256; uint first = (uint)(1 + s) * Block; g.Fill(c, _cnt, at, 256, 0);
                g.Bind(c, _kPoison); g.Push(c, _kPoison, 0, new VkGpu.Writes().Buf(Vk.U, _check)); g.Constants(c, _kPoison, first, 0, 0, 0); g.Dispatch(c, Checked / 64);
                g.Barrier(c, Vk.S_COMPUTE | Vk.S_TRANSFER, Vk.A_SHADER_WRITE | Vk.A_COPY_WRITE, Vk.S_COMPUTE, RW); Checks(c, 1 + s); g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE, RW);
                g.Bind(c, _kCompare); g.Push(c, _kCompare, 0, new VkGpu.Writes().Buf(Vk.U, _check).Buf(Vk.U + 2, _cnt, at, 256)); g.Constants(c, _kCompare, first, 0, 0, 0); g.Dispatch(c, Checked / 64);
                g.Barrier(c, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(c, _cnt, at, _back, at, 256); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ);
            }
            private uint Count(int s, int i) { return unchecked((uint)Marshal.ReadInt32(_back.Map, s * 256 + i * 4)); }
            // Only after the slot's compute work has finished.
            private void Collect(int s)
            {
                if (!_slotCheck[s]) return; _slotCheck[s] = false; _checksRun++; uint n = Count(s, 4), a = Count(s, 0), b = Count(s, 1), d = Count(s, 2);
                if (n != Checked) h.Result(Checked, "check run: only " + n + " of " + Checked + " values were compared"); else h.Result((long)a + b + d, a + b + d == 0 ? "checks" : "checks (hash " + a + ", FP16 " + b + ", LDS " + d + ")");
            }
            private bool References()
            {
                if (!g.Begin(_cx)) return false; g.Fill(_cx, _check, 0, Block * 4UL, 0x12345678); g.Barrier(_cx, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_COMPUTE, RW); // differs from the poison, so a reference that never ran is noticed
                Checks(_cx, 0); g.Barrier(_cx, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE | Vk.S_TRANSFER, RW | Vk.A_COPY_WRITE); VerifiedChecks(_cx, 0); ulong v = g.Submit(g.Compute, _cx, "reference", new[] { new VkWait(g.Transfer, g.Transfer.Value, Vk.S_ALL), new VkWait(g.Graphics, g.Graphics.Value, Vk.S_ALL) }); if (v == 0 || !g.Wait(g.Compute, v, "reference")) return false;
                _slotCheck[0] = true; Collect(0); if (h.Mismatches != 0) throw new Exception("results differ while idle, so checks would not be reliable"); _lastAsync = v; for (int i = 0; i < R; i++) _av[i] = v; return true;
            }
            // Counts what the last frame left in the images. Queues must be drained. strict: a frame without geometry, shadows or light is a test error.
            private bool Inspect(bool strict)
            {
                int s = (_slot + R - 1) % R, cur = (int)((_frame - 1) & 1); if (!g.Begin(_cx)) return false; g.Fill(_cx, _cnt, 256 * R, 256, 0); g.Barrier(_cx, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_COMPUTE, RW);
                BindCs(_cx, _cInspect, s, cur); g.Dispatch(_cx, HW / 8, HH / 8); g.Barrier(_cx, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(_cx, _cnt, 256 * R, _back, 256 * R, 256); g.Barrier(_cx, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ);
                ulong v = g.Submit(g.Compute, _cx, "inspect", new[] { new VkWait(g.Graphics, g.Graphics.Value, Vk.S_ALL), new VkWait(g.Compute, g.Compute.Value, Vk.S_ALL) }); if (v == 0 || !g.Wait(g.Compute, v, "inspect")) return false; _lastAsync = v;
                double p = 100.0 / (HW * HH); uint seen = Count(R, 0); h.Note(string.Format("Image check  : {0} | geometry {1:F1}%, textured {2:F1}%, shadow map {3:F1}%, lit {4:F1}%, occluded {5:F1}%, not finite {6}", h.Phase, Count(R, 1) * p, Count(R, 2) * p, Count(R, 3) * p, Count(R, 4) * p, Count(R, 6) * p, Count(R, 5)));
                if (strict && (seen != HW * HH || Count(R, 1) == 0 || Count(R, 2) == 0 || Count(R, 3) == 0 || Count(R, 4) == 0)) throw new Exception("the rendered frame is empty or broken, so the load would not be real"); return true;
            }

            // ---- streamed assets: created on the loader thread, adopted, retired and destroyed on the render thread ----
            private void LoaderLoop()
            {
                int v = 0; ulong tex = Align(_texBytes);
                try
                {
                    while (!_loadStop && g.Fail == 0)
                    {
                        if (!_loadOn || Thread.VolatileRead(ref _live) >= MaxAssets) { Thread.Sleep(2); continue; }
                        int u = v % Loaders; if (!g.Wait(g.Transfer, _loadV[u], "loader")) break; // the GPU must have finished reading this upload buffer
                        var a = new Asset(); for (int k = 0; k < 2; k++) Marshal.Copy(_rand, ((v * 2 + k) % 64) * 65536, IntPtr.Add(_loadBuf[u].Map, (int)(tex * (ulong)k)), (int)_texBytes); Marshal.Copy(_rand, (v % 128) * 65536, IntPtr.Add(_loadBuf[u].Map, (int)(2 * tex)), (int)AssetBytes);
                        for (int k = 0; k < 2; k++) a.Tex[k] = g.Image(TexSize, TexSize, TexMips, Vk.F_BC7, Vk.U_COPY_DST | Vk.U_SAMPLED); a.Buf = g.Buffer(AssetBytes, Vk.B_STORAGE | Vk.B_COPY_DST);
                        VkCmd c = _cl[u]; if (!g.Begin(c)) break; for (int k = 0; k < 2; k++) UploadTexture(c, a.Tex[k], _loadBuf[u], tex * (ulong)k); g.Copy(c, _loadBuf[u], 2 * tex, a.Buf, 0, AssetBytes); g.Barrier(c, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_ALL, Vk.A_MEM_READ);
                        ulong cv = g.Submit(g.Transfer, c, "loader"); if (cv == 0) break; a.CopyV = _loadV[u] = cv;
                        // A constant no other pipeline has, so the driver really compiles it. The copy above runs meanwhile. The pause stands for the original's shader compile from text (about 10 ms).
                        Thread.Sleep(10); a.Pipe = g.SgMeshPipe(_vsMain, _psAsset, "PSGeoAsset", GbFormats, 2, false, 0, 0, (v % 6) * 8, (float)(0.17 + (v % 5000) * 0.0001), _gfx);
                        Interlocked.Increment(ref _live); Interlocked.Increment(ref _made); v++; lock (_ready) _ready.Enqueue(a);
                    }
                }
                catch (VkException ex) { g.Ok(ex.Result, "loader: " + ex.Message); }
                catch (Exception ex) { LoadError = ex.Message; }
            }
            // Runs at the start of a frame. Returns the copy-queue value the graphics queue has to wait for (0 = none).
            private ulong Assets(bool loading)
            {
                _loadOn = loading;
                // Retire: last used by a frame that is already submitted, so the current queue value covers it.
                for (int n = 0; _active.Count > (loading ? 14 : 0) && n < 2; n++) { Asset a = _active[0]; _active.RemoveAt(0); a.LastDirect = g.Graphics.Value; _grave.Enqueue(a); }
                if (_grave.Count > 0) { ulong d = g.Completed(g.Graphics), b = g.Completed(g.Transfer); while (g.Fail == 0 && _grave.Count > 0 && _grave.Peek().LastDirect <= d && _grave.Peek().CopyV <= b) { Asset a = _grave.Dequeue(); _free.Push(a.Slot); Destroy(a); } }
                ulong wait = 0;
                while (_free.Count > 0)
                {
                    Asset a; lock (_ready) { if (_ready.Count == 0) break; a = _ready.Dequeue(); } a.Slot = _free.Pop(); // free slots are never referenced by unfinished frames
                    var w = new VkGpu.Writes().Buf(Vk.T + 8, a.Buf); for (uint k = 0; k < SetTex; k++) w.Img(Vk.T, a.Tex[k & 1].View, Vk.L_READ, k); g.Update(_assetSet[a.Slot], w); _active.Add(a); wait = Math.Max(wait, a.CopyV);
                }
                return wait;
            }
            private void Destroy(Asset a) { for (int k = 0; k < 2; k++) g.Free(a.Tex[k]); g.Free(a.Buf); g.Free(a.Pipe); Interlocked.Decrement(ref _live); _freed++; }
            private Asset AssetFor(int i) { int k = (i - 24) >> 3; return i >= 24 && k < _active.Count ? _active[k] : null; }
            public bool Stop()
            {
                _loadOn = false; _loadStop = true; bool joined = _loader == null || _loader.Join(15000); if (g.Fail != 0 || !joined || !g.Drain()) return joined;
                foreach (Asset a in _active) Destroy(a); _active.Clear(); while (_grave.Count > 0) Destroy(_grave.Dequeue()); while (_ready.Count > 0) Destroy(_ready.Dequeue()); return true;
            }

            // ---- per-frame CPU data -----------------------------------------------------------------
            private static float Halton(uint i, uint b) { float f = 1, r = 0; while (i > 0) { f /= b; r += f * (i % b); i /= b; } return r; }
            private void WriteConstants(int s, Cfg c, float time)
            {
                // This slot's last frame was waited for just before, so the GPU no longer reads this part of the ring.
                float[] f = _fd; float yaw = (float)(Math.Sin(time * 0.7) * 0.6 + Math.Sin(time * 2.9) * 0.08), cs = (float)Math.Cos(yaw), sn = (float)Math.Sin(yaw), cx = (float)Math.Sin(time * 0.4) * 1.5f, cz = (float)Math.Cos(time * 0.3) * 1.5f, cy = 0.5f;
                const float A = 1.0005003f, B = -0.10005003f, sy = 16f / 9f; float fd = -(sn * cx + cs * cz); // near 0.1, far 200
                float[] vp = { cs, 0, -sn, -(cs * cx - sn * cz), 0, sy, 0, -sy * cy, A * sn, 0, A * cs, A * fd + B, sn, 0, cs, fd }; Array.Copy(vp, 0, f, 0, 16); Array.Copy(_hasPrev ? _prevVp : vp, 0, f, 16, 16); Array.Copy(vp, _prevVp, 16);
                float[] lvp = { 1f / 70, 0, 0, 0, 0, 0, 1f / 70, -0.4f, 0, -1f / 80, 0, 0.5f, 0, 0, 0, 1 }; Array.Copy(lvp, 0, f, 32, 16);
                f[48] = (Halton(_frame % 16 + 1, 2) - 0.5f) / HW; f[49] = (Halton(_frame % 16 + 1, 3) - 0.5f) / HH; f[50] = cx; f[51] = cz; f[52] = time; f[53] = _hasPrev ? _prevTime : time; f[54] = c.Flash; f[55] = cy; f[56] = f[57] = f[58] = f[59] = 0; f[60] = HW; f[61] = HH; f[62] = UW; f[63] = UH;
                IntPtr p = IntPtr.Add(_ring.Map, (int)((ulong)s * SlotBytes)); Marshal.Copy(f, 0, p, 64); uint lights = (uint)Math.Max(1, Math.Min(160, Math.Round(24 * _k * c.K))); VkArena.I(p, 224, _frame, lights, _frame & 1, _frame / 12);
                float[] o = _obj; int n = Math.Min(c.Objects, MaxObj);
                for (int i = 0; i < n; i++)
                {
                    int k = i * (ObjCb / 4); bool had = o[k + 29] != 0; if (had) Array.Copy(o, k, o, k + 12, 12);
                    float a = _oR[i] + (i < 24 ? 0 : time * (0.2f + (i % 5) * 0.25f)), sc = _oS[i], ca = (float)Math.Cos(a) * sc, sa = (float)Math.Sin(a) * sc;
                    o[k] = ca; o[k + 1] = 0; o[k + 2] = sa; o[k + 3] = _oX[i]; o[k + 4] = 0; o[k + 5] = sc; o[k + 6] = 0; o[k + 7] = _oY[i] + (i < 24 ? 0 : sa * 0.2f); o[k + 8] = -sa; o[k + 9] = 0; o[k + 10] = ca; o[k + 11] = _oZ[i]; o[k + 29] = 1;
                    if (!had) Array.Copy(o, k, o, k + 12, 12);
                }
                Marshal.Copy(o, 0, IntPtr.Add(p, FrameCb), n * (ObjCb / 4)); _prevTime = time; _hasPrev = true;
            }

            // ---- one frame: 5 graphics submissions + 1 or 2 async ones (+ the gap filler) ----------------
            // Barriers are precise instead of FullBarrier, so shadow, AO, TAA and bloom can overlap as in the original.
            private void BindGfx(VkCmd c, int s, int cur) { _rec.Attach(c, _gfx, _gfxSet[s], _screen[cur], _mat[0]); }
            private void BindCs(VkCmd c, VkPipe p, int s, int cur) { g.Bind(c, p); g.BindSet(c, p, 0, _csSet[s]); g.BindSet(c, p, 1, _uav[cur]); g.BindSet(c, p, 2, _screen[cur]); }
            private void Pass(VkCmd c, VkPipe p, ulong view, uint w, uint hh) { g.BeginRender(c, w, hh, new[] { view }, null); _rec.Pipe(p); _rec.Draw(3); g.EndRender(c); }
            private static VkWait[] On(VkQ q, ulong v) { return new[] { new VkWait(q, v, Vk.S_ALL) }; }

            private bool Render(Cfg c, float time)
            {
                int s = _slot; if (!g.Wait(g.Graphics, _dv[s], "frame") || !g.Wait(g.Compute, _av[s], "async work")) return false; _slot = (s + 1) % R; Collect(s);
                if (_clocked) { bool idle = g.Completed(g.Compute) >= _fillV && g.Completed(g.Graphics) >= g.Graphics.Value; _fillIters = (uint)Math.Max(5000, Math.Min(1500000, _fillIters * (idle ? 1.10 : 0.99))); } // grow when the GPU ran dry, shrink slowly when it was still busy
                long t0, t1; if (_timed[s] && g.SgReadStamps(_query, (uint)s * 2, out t0, out t1) && t1 > t0) { _gpuMs = (t1 - t0) * _tick / 1e6; if (_slotFlash[s]) _flashMs = _gpuMs; }
                long cpu0 = Stopwatch.GetTimestamp(); int cur = (int)(_frame & 1), objs = Math.Min(c.Objects, MaxObj); ulong streamed = Assets(c.Loading), oldAsync = _av[s]; if (g.Fail != 0) return false; WriteConstants(s, c, time); _rec.Draws = 0;

                // GRAPHICS 1: depth pre-pass + G-buffer with velocity, both 1920x1080 2x MSAA
                int di = s * 5; VkCmd l = _cd[di]; if (!g.Begin(l)) return false; g.SgResetQueries(l, _query, (uint)s * 2, 2); g.SgStamp(l, _query, (uint)s * 2);
                _rec.Bar(_depth, RO, Vk.L_DEPTH, FC | Vk.S_DEPTH, 0, Vk.S_DEPTH, DW); for (int i = 0; i < 3; i++) _rec.Bar(_gb[i], Vk.L_READ, Vk.L_COLOR, FC, 0, Vk.S_COLOR, CW); _rec.Bar(_ao, Vk.L_READ, Vk.L_GENERAL, FC, 0, Vk.S_COMPUTE, Vk.A_SHADER_WRITE); _rec.Flush(l);
                BindGfx(l, s, cur); g.SgMeshInput(l, _vb, _ib); g.BeginRender(l, HW, HH, null, null, _depth, 1f);
                for (int i = 0; i < objs; i++)
                {
                    int v = AssetFor(i) != null ? 0 : _oVar[i], m = _oMesh[i]; _rec.Pipe(_pre[v & 7]); if ((v & 4) != 0) _rec.Material(_mat[_oTab[i]]); _rec.Object((uint)(i * ObjCb)); _rec.DrawIdx(_idxCount[m], _idxStart[m], _baseV[m]);
                }
                g.EndRender(l); _rec.Bar(_depth, Vk.L_DEPTH, Vk.L_DEPTH, Vk.S_DEPTH, Vk.A_DEPTH_WRITE, Vk.S_DEPTH, DW); _rec.Flush(l); // Vulkan does not order depth between two render passes by itself
                g.BeginRender(l, HW, HH, new[] { _gb[0].View, _gb[1].View, _gb[2].View }, new float[4], _depth);
                for (int i = 0; i < objs; i++)
                {
                    Asset a = AssetFor(i); int m = _oMesh[i]; if (a != null) { _rec.Pipe(a.Pipe); _rec.Material(_assetSet[a.Slot]); } else { _rec.Pipe(_geo[_oVar[i]]); _rec.Material(_mat[_oTab[i]]); }
                    _rec.Object((uint)(i * ObjCb)); _rec.DrawIdx(_idxCount[m], _idxStart[m], _baseV[m]);
                }
                g.EndRender(l); _rec.Bar(_depth, Vk.L_DEPTH, RO, Vk.S_DEPTH, Vk.A_DEPTH_WRITE, FC | Vk.S_DEPTH, Vk.A_SHADER_READ | Vk.A_DEPTH_READ); for (int i = 0; i < 3; i++) _rec.Bar(_gb[i], Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, FC, Vk.A_SHADER_READ); _rec.Flush(l);
                ulong geo = g.Submit(g.Graphics, l, "geometry", new[] { new VkWait(g.Transfer, streamed, Vk.S_ALL), new VkWait(g.Compute, _lastAsync, Vk.S_ALL) }); if (geo == 0) return false; _dv[s] = geo;

                // COMPUTE 1: light list + ambient occlusion, overlapping the shadow pass. The second wait names this slot's last use of the check block; it has long passed.
                VkCmd q = _ca[s * 2]; if (!g.Begin(q)) return false; BindCs(q, _cLights, s, cur); g.Dispatch(q, 2); g.Bind(q, _cAo); g.Dispatch(q, HW / 2 / 8, (HH / 2 + 7) / 8);
                if (c.Verify) VerifiedChecks(q, s);
                ulong ao = g.Submit(g.Compute, q, "AO", new[] { new VkWait(g.Graphics, geo, Vk.S_ALL), new VkWait(g.Compute, oldAsync, Vk.S_ALL) }); if (ao == 0) return false; _av[s] = _lastAsync = ao; _slotCheck[s] = c.Verify;

                // GRAPHICS 2: shadow map
                l = _cd[++di]; if (!g.Begin(l)) return false; _rec.Bar(_shadow, RO, Vk.L_DEPTH, FC, 0, Vk.S_DEPTH, DW); _rec.Flush(l); BindGfx(l, s, cur); g.SgMeshInput(l, _vb, _ib); _rec.Const(0, 1); g.BeginRender(l, ShadowSize, ShadowSize, null, null, _shadow, 1f);
                for (int i = 24; i < Math.Min(objs, 24 + c.Shadow); i++) { int m = _oMesh[i]; _rec.Pipe(_shPipe[AssetFor(i) != null ? 0 : _oVar[i] & 3]); _rec.Object((uint)(i * ObjCb)); _rec.DrawIdx(_idxCount[m], _idxStart[m], _baseV[m]); }
                g.EndRender(l); _rec.Bar(_shadow, Vk.L_DEPTH, RO, Vk.S_DEPTH, Vk.A_DEPTH_WRITE, FC, Vk.A_SHADER_READ); _rec.Flush(l); if ((_dv[s] = g.Submit(g.Graphics, l, "shadow")) == 0) return false;

                // GRAPHICS 3: per-sample lighting, particles, checkerboard resolve to 4K, and temporal anti-aliasing when it is a pixel shader
                l = _cd[++di]; int big = Math.Min(c.Big, 64), small = Math.Min(c.Small, 200); if (!g.Begin(l)) return false;
                _rec.Bar(_ao, Vk.L_GENERAL, Vk.L_READ, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_FRAGMENT, Vk.A_SHADER_READ); _rec.Bar(_lit, Vk.L_READ, Vk.L_COLOR, FC, 0, Vk.S_COLOR, CW); _rec.Flush(l); BindGfx(l, s, cur); Pass(l, _light, _lit.View, HW, HH);
                if (big + small > 0)
                {
                    _rec.Bar(_lit, Vk.L_COLOR, Vk.L_COLOR, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_COLOR, CW); _rec.Flush(l); g.SgRenderReadDepth(l, HW, HH, _lit.View, _depth, RO); _rec.Pipe(_boom);
                    for (int i = 0; i < big + small; i++) { _rec.Material(_mat[i % Sets]); _rec.Const(1, (uint)i); _rec.Const(2, i < big ? 1u : 0u); _rec.Draw(i < big ? 6u : 24u); } g.EndRender(l);
                }
                _rec.Bar(_lit, Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_FRAGMENT, Vk.A_SHADER_READ); _rec.Bar(_res, Vk.L_READ, Vk.L_COLOR, FC, 0, Vk.S_COLOR, CW); _rec.Flush(l); Pass(l, _resolve, _res.View, UW, UH);
                _rec.Bar(_res, Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, FC, Vk.A_SHADER_READ); if (c.TaaCs) _rec.Bar(_hist[cur], Vk.L_READ, Vk.L_GENERAL, FC, 0, Vk.S_COMPUTE, RW); else _rec.Bar(_hist[cur], Vk.L_READ, Vk.L_COLOR, FC, 0, Vk.S_COLOR, CW); _rec.Flush(l);
                if (!c.TaaCs) { Pass(l, _taa, _hist[cur].View, UW, UH); _rec.Bar(_hist[cur], Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, FC, Vk.A_SHADER_READ); _rec.Flush(l); }
                ulong lit = g.Submit(g.Graphics, l, "light + resolve", On(g.Compute, ao)); if (lit == 0) return false; _dv[s] = lit;

                // COMPUTE 2: the same temporal anti-aliasing on the async queue, overlapping bloom
                ulong taa = 0; if (c.TaaCs) { q = _ca[s * 2 + 1]; if (!g.Begin(q)) return false; BindCs(q, _cTaa, s, cur); g.Dispatch(q, UW / 8, UH / 8); if ((taa = g.Submit(g.Compute, q, "async TAA", On(g.Graphics, lit))) == 0) return false; _av[s] = _lastAsync = taa; }

                // GRAPHICS 4: bloom, reads only the resolved image
                l = _cd[++di]; if (!g.Begin(l)) return false; BindGfx(l, s, cur); _rec.Bar(_bloom[0], Vk.L_READ, Vk.L_COLOR, FC, 0, Vk.S_COLOR, CW); _rec.Flush(l); Pass(l, _bloomDown, _bloom[0].View, UW / 4, UH / 4);
                _rec.Bar(_bloom[0], Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, FC, Vk.A_SHADER_READ); _rec.Bar(_bloom[1], Vk.L_READ, Vk.L_COLOR, FC, 0, Vk.S_COLOR, CW); _rec.Flush(l); Pass(l, _bloomBlur, _bloom[1].View, UW / 4, UH / 4);
                _rec.Bar(_bloom[1], Vk.L_COLOR, Vk.L_READ, Vk.S_COLOR, Vk.A_COLOR_WRITE, FC, Vk.A_SHADER_READ); _rec.Flush(l); if ((_dv[s] = g.Submit(g.Graphics, l, "bloom")) == 0) return false;

                // GRAPHICS 5: tone map, HUD, present
                uint bi; if (!g.Acquire(_acq[s], out bi)) return false; l = _cd[++di]; if (!g.Begin(l)) return false; ulong swap = g.SwapImages[bi], target = _direct ? g.SwapViews[bi] : _out.View;
                if (c.TaaCs) _rec.Bar(_hist[cur], Vk.L_GENERAL, Vk.L_READ, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, FC, Vk.A_SHADER_READ);
                if (_direct) _rec.Bar(swap, 1, Vk.L_UNDEFINED, Vk.L_COLOR, Vk.S_COLOR, 0, Vk.S_COLOR, CW); else _rec.Bar(_out, Vk.L_UNDEFINED, Vk.L_COLOR, Vk.S_TRANSFER, 0, Vk.S_COLOR, CW); _rec.Flush(l);
                BindGfx(l, s, cur); g.BeginRender(l, UW, UH, new[] { target }, null); _rec.Pipe(_tone); _rec.Draw(3); _rec.Pipe(_ui); for (int i = 0; i < Math.Min(c.Ui, 200); i++) { _rec.Material(_mat[i / 8 % Sets]); _rec.Const(1, (uint)i); _rec.Draw(6); } g.EndRender(l);
                if (_direct) _rec.Bar(swap, 1, Vk.L_COLOR, Vk.L_PRESENT, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_NONE, 0);
                else
                {
                    _rec.Bar(_out, Vk.L_COLOR, Vk.L_COPY_SRC, Vk.S_COLOR, Vk.A_COLOR_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); _rec.Bar(swap, 1, Vk.L_UNDEFINED, Vk.L_COPY_DST, Vk.S_COLOR, 0, Vk.S_TRANSFER, Vk.A_COPY_WRITE); _rec.Flush(l);
                    g.Blit(l, _out, swap, g.SwapW, g.SwapH, true); _rec.Bar(swap, 1, Vk.L_COPY_DST, Vk.L_PRESENT, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_NONE, 0);
                }
                _rec.Flush(l); g.SgStamp(l, _query, (uint)s * 2 + 1); if ((_dv[s] = g.Submit(g.Graphics, l, "tone map", On(g.Compute, taa), _acq[s], _done[bi])) == 0) return false;
                if (_clocked && c.Big == 0)
                {
                    // Clock option: a tiny, bounded shader fills the gap after each frame, so the GPU never idles and the clock stays near its ceiling. Each slot writes its own part of the buffer.
                    q = _cf[s]; if (!g.Begin(q)) return false; g.Bind(q, _kFill); g.Push(q, _kFill, 0, new VkGpu.Writes().Buf(Vk.U + 1, _fill, (ulong)s * 65536, 65536)); g.Constants(q, _kFill, _fillIters, _frame, 1023, 0); g.Dispatch(q, 2);
                    ulong fv = g.Submit(g.Compute, q, "gap filler", On(g.Compute, oldAsync)); if (fv == 0) return false; _av[s] = _fillV = fv;
                }
                _timed[s] = true; _slotFlash[s] = big > 0; _frame++; _draws = _rec.Draws; _cpuMs = (Stopwatch.GetTimestamp() - cpu0) * 1000.0 / Stopwatch.Frequency; _frames++; return g.Present(_done[bi], bi);
            }

            // ---- phases -----------------------------------------------------------------------------
            private bool Alive() { return LoadError == "" && h.Alive(); }
            private bool Drain() { return g.Wait(g.Graphics, g.Graphics.Value, "drain") && g.Wait(g.Compute, g.Compute.Value, "drain"); }
            private void Begin(string phase) { h.Phase = phase; if (!_stats.TryGetValue(phase, out _stat)) { _stats[phase] = _stat = new Stat(); _order.Add(phase); } }
            private bool Frame(Cfg c, bool capped)
            {
                if (!Alive()) return false;
                if (capped) { _next = Math.Max(_next + 1 / _limit, h.Now - 1 / _limit); for (double left = _next - h.Now; left > 0; left = _next - h.Now) { if (left > 0.0025 && _fineSleep) Thread.Sleep(1); else if (left > 0.0005) Thread.Sleep(0); else Thread.SpinWait(40); } } // a late frame does not cause a catch-up burst
                else _next = h.Now;
                c.Verify = _n++ % 16 == 0; double k = c.K; if (_clocked && c.Big == 0) c.K = Math.Min(c.K, 0.15); bool done = Render(c, (float)h.Now); c.K = k; if (!done) return false;
                h.Frame(c.Big > 0 ? "big" + c.Big : ""); _stat.Frames++; _stat.Draws += _draws; _stat.Gpu += _gpuMs; _stat.GpuMax = Math.Max(_stat.GpuMax, _gpuMs); _stat.Cpu += _cpuMs; return true;
            }
            // GPU time comes from timestamps on the graphics queue (first draw to last), so slow CPU recording does not distort it.
            private double Calibrate(Cfg c)
            {
                double ms = 0;
                for (int pass = 0; pass < 8; pass++)
                {
                    double sum = 0; int n = 0; for (int i = 0; i < 50; i++) { if (!Alive() || !Render(c, (float)h.Now)) return ms; h.Frame(); if (i >= 10) { sum += _gpuMs; n++; } } ms = sum / n;
                    if (pass == 7 || Math.Abs(ms - TargetMs) < TargetMs * 0.07) break; // never rescale after the last measurement
                    double k = Math.Max(0.05, Math.Min(6.0, _k * Math.Max(0.4, Math.Min(2.5, TargetMs / Math.Max(0.1, ms))))); if (Math.Abs(k - _k) < 0.01) break; _k = k;
                }
                return ms;
            }

            public void Go()
            {
                if (g.Fail != 0) return; Begin("Calibrate"); double cal = Calibrate(new Cfg()); if (!Alive()) return; h.Note(string.Format("Calibrated   : {0:F2} ms GPU per 4K frame (target {1:F1}), scale {2:F2}, {3} draws, {4:F2} ms CPU recording{5}", cal, TargetMs, _k, _draws, _cpuMs, _direct ? "" : ", scaled to a " + g.SwapW + "x" + g.SwapH + " desktop"));
                if (!Drain()) return; for (int i = 0; i < R; i++) Collect(i); if (!Inspect(true)) return;

                // A cycle takes at most 25 s, so 60 s covers every phase with both kinds of temporal anti-aliasing.
                h.StartClock(); double end = h.End, cycle = Math.Max(4, Math.Min(25, end - h.Now - 0.5)); double[] share = { 0.12, 0.26, 0.26, 0.18, 0.18 }; string[] names = { "Menu", "MatchLoad", "Round", "Flash", "AltTab" }; var rng = new Random(9070); int layers = 24, hits = 0, high = 0; double clkSum = 0;
                for (int k = 0; Alive() && end - h.Now > 0.3; k++)
                {
                    int p = k % 5; bool cs = (k & 1) == 1, odd = (k / 5) % 2 == 1; // five phases per cycle, so each phase swaps its TAA path every cycle
                    Begin(names[p] + (cs ? "-CS" : "-PS")); double start = h.Now, stop = Math.Min(end, start + cycle * share[p]); var c = new Cfg { TaaCs = cs }; long f0 = _stat.Frames;
                    if (p == 0) { c.Objects = 400; c.Shadow = 150; c.Ui = 160; c.K = 0.15; while (h.Now < stop && Frame(c, odd || _clocked)) { } }
                    else if (p == 1)
                    {
                        c.Loading = true; c.Ui = 60; // scene cost jumps about while the map streams in
                        while (h.Now < stop && Alive()) { c.Objects = rng.Next(500, 1280); c.Shadow = rng.Next(100, 340); c.K = 0.3 + rng.NextDouble(); double seg = Math.Min(stop, h.Now + rng.Next(60, 400) / 1000.0); while (h.Now < seg && Frame(c, _clocked)) { } }
                        _loadOn = false; if (g.Fail == 0 && LoadError == "" && h.Now - start > 1 && Interlocked.Read(ref _made) == 0) throw new Exception("no map chunk was streamed in, so the loading phase was not tested");
                    }
                    else if (p == 2) { while (h.Now < stop && Frame(c, true)) { } }
                    else if (p == 3)
                    {
                        while (h.Now < stop && Alive())
                        {
                            c.Big = c.Small = 0; c.Flash = 0; double calm = Math.Min(stop, h.Now + rng.Next(200, 800) / 1000.0); while (h.Now < calm && Frame(c, true)) { }
                            double t0 = h.Now, len = rng.Next(60, 350) / 1000.0; c.Small = 160; int mhz = h.LastClock; if (mhz > 0 && t0 < stop) { hits++; clkSum += mhz; if (mhz >= 3300) high++; }
                            while (h.Now < Math.Min(stop, t0 + len))
                            {
                                c.Big = layers; c.Flash = (float)Math.Max(0, 1 - (h.Now - t0) / len); if (!Frame(c, false)) break;
                                // Keep a flash frame near 6-12 ms: a hard step, but never a long-running job.
                                if (_flashMs > 12) layers = Math.Max(4, layers - 2); else if (_flashMs > 0 && _flashMs < 6) layers = Math.Min(64, layers + 1);
                            }
                        }
                    }
                    else
                    {
                        c.Objects = 1200; c.K = 1.4;
                        while (h.Now < stop && Alive()) { if (!Drain()) break; double wake = h.Now + rng.Next(100, 500) / 1000.0; while (h.Now < wake && Alive()) Thread.Sleep(5); double busy = h.Now + rng.Next(250, 900) / 1000.0; while (h.Now < busy && Frame(c, false)) { } }
                    }
                    _stat.Sec += h.Now - start; if (g.Fail != 0 || LoadError != "" || !Drain()) return; for (int i = 0; i < R; i++) Collect(i);
                    if (k == 1 && _stat.Frames > f0 && !Inspect(false)) return; // first phase with TAA on the compute queue
                    h.Say(string.Format("[{0,4:F0}s] {1,-12} {2,6} frames | mismatches {3}", h.Now, h.Phase, _stat.Frames - f0, h.Mismatches));
                }
                h.Note(string.Format("Work         : {0} frames, {1} verified, streamed assets made {2} / freed {3}, scale {4:F2}{5}", _frames, _checksRun, Interlocked.Read(ref _made), _freed, _k, _clocked ? ", gap filler " + _fillIters + " loops" : ""));
                foreach (string n in _order) { Stat t = _stats[n]; double d = Math.Max(1, t.Frames); if (n != "Calibrate") h.Note(string.Format("  {0,-13} {1,5:F0} fps | GPU {2,5:F2} ms, max {3,5:F2} | CPU {4:F2} ms | {5:F0} draws", n, t.Frames / Math.Max(0.001, t.Sec), t.Gpu / d, t.GpuMax, t.Cpu / d, t.Draws / d)); }
                if (hits > 0) h.Note(string.Format("Flashes      : {0}, clock just before impact avg {1:F0} MHz, {2} at 3300+", hits, clkSum / hits, high));
            }
        }
    }
}
