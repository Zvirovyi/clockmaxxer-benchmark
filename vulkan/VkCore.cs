using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Clockmaxxer
{
    // Shared Vulkan 1.3 layer for all tests. Written for C# 5 and compiled in memory, on Windows PowerShell 5.1 and PowerShell 7.
    // Rules it relies on:
    //  - Queues are joined with timeline semaphores (one per queue, value = submission number), like D3D12 fences.
    //  - A resource last used on another queue needs a VkWait on that queue in Submit. Waiting on the CPU alone is not enough.
    //  - Unlike D3D12, separate submissions on the SAME queue are not ordered in memory. If a submission touches something an earlier one wrote
    //    or read, begin it with FullBarrier (or a precise Barrier).
    //  - Resources are created CONCURRENT across the queue families in use, so no ownership transfers are needed. Images that are only render
    //    targets (not sampled, storage or copy destination) are the exception: use them on the graphics queue only.
    //  - Structs are written by hand into unmanaged memory at their x64 offsets.
    public sealed class VkArena : IDisposable
    {
        private readonly List<IntPtr> _p = new List<IntPtr>();
        public IntPtr Mem(int bytes) { bytes = (bytes + 7) & ~7; IntPtr p = Marshal.AllocHGlobal(bytes); for (int i = 0; i < bytes; i += 8) Marshal.WriteInt64(p, i, 0); _p.Add(p); return p; }
        public IntPtr Struct(int bytes, uint sType) { IntPtr p = Mem(bytes); Marshal.WriteInt32(p, 0, unchecked((int)sType)); return p; }
        public IntPtr Str(string s) { IntPtr p = Marshal.StringToHGlobalAnsi(s); _p.Add(p); return p; }
        public IntPtr Strs(IList<string> s) { IntPtr p = Mem(Math.Max(1, s.Count) * 8); for (int i = 0; i < s.Count; i++) Marshal.WriteIntPtr(p, i * 8, Str(s[i])); return p; }
        public IntPtr U32s(params uint[] v) { IntPtr p = Mem(Math.Max(1, v.Length) * 4); for (int i = 0; i < v.Length; i++) Marshal.WriteInt32(p, i * 4, unchecked((int)v[i])); return p; }
        public IntPtr U64s(params ulong[] v) { IntPtr p = Mem(Math.Max(1, v.Length) * 8); for (int i = 0; i < v.Length; i++) Marshal.WriteInt64(p, i * 8, unchecked((long)v[i])); return p; }
        public void Dispose() { foreach (IntPtr p in _p) Marshal.FreeHGlobal(p); _p.Clear(); }
        public static void I(IntPtr p, int off, params uint[] v) { for (int i = 0; i < v.Length; i++) Marshal.WriteInt32(p, off + i * 4, unchecked((int)v[i])); }
        public static void F(IntPtr p, int off, params float[] v) { Marshal.Copy(v, 0, IntPtr.Add(p, off), v.Length); }
        public static void L(IntPtr p, int off, ulong v) { Marshal.WriteInt64(p, off, unchecked((long)v)); }
        public static void P(IntPtr p, int off, IntPtr v) { Marshal.WriteIntPtr(p, off, v); }
    }

    public sealed class VkException : Exception { public readonly int Result; public VkException(string where, int r) : base(where + " failed: VkResult " + r) { Result = r; } }

    // Stage, access, layout, usage and format values used by the tests.
    public static class Vk
    {
        public const ulong S_NONE = 0, S_INDIRECT = 0x2, S_VERTEX = 0x8, S_FRAGMENT = 0x80, S_EARLY = 0x100, S_LATE = 0x200, S_DEPTH = 0x300, S_COLOR = 0x400, S_COMPUTE = 0x800, S_TRANSFER = 0x1000, S_HOST = 0x4000, S_ALL = 0x10000, S_AS_BUILD = 0x2000000, S_MESH = 0x100000;
        public const ulong A_NONE = 0, A_INDIRECT = 0x1, A_SHADER_READ = 0x20, A_SHADER_WRITE = 0x40, A_COLOR_READ = 0x80, A_COLOR_WRITE = 0x100, A_DEPTH_READ = 0x200, A_DEPTH_WRITE = 0x400, A_COPY_READ = 0x800, A_COPY_WRITE = 0x1000, A_HOST_READ = 0x2000, A_HOST_WRITE = 0x4000, A_MEM_READ = 0x8000, A_MEM_WRITE = 0x10000, A_AS_READ = 0x200000, A_AS_WRITE = 0x400000;
        public const uint L_UNDEFINED = 0, L_GENERAL = 1, L_COLOR = 2, L_DEPTH = 3, L_READ = 5, L_COPY_SRC = 6, L_COPY_DST = 7, L_PRESENT = 1000001002;
        public const uint B_COPY_SRC = 1, B_COPY_DST = 2, B_UNIFORM = 0x10, B_STORAGE = 0x20, B_INDEX = 0x40, B_VERTEX = 0x80, B_INDIRECT = 0x100, B_ADDRESS = 0x20000, B_AS_INPUT = 0x80000, B_AS = 0x100000;
        public const uint U_COPY_SRC = 1, U_COPY_DST = 2, U_SAMPLED = 4, U_STORAGE = 8, U_COLOR = 0x10, U_DEPTH = 0x20;
        public const uint F_RGBA8 = 37, F_BGRA8 = 44, F_RGB10A2 = 64, F_R16F = 76, F_RG16F = 83, F_RGBA16F = 97, F_R32F = 100, F_RG32F = 103, F_RGB32F = 106, F_D32 = 126, F_D24S8 = 129, F_D32S8 = 130, F_BC7 = 145;
        public const uint D_SAMPLER = 0, D_SAMPLED = 2, D_STORAGE_IMAGE = 3, D_UNIFORM = 6, D_STORAGE_BUFFER = 7, D_AS = 1000150000;
        public const uint SH_VERTEX = 1, SH_FRAGMENT = 0x10, SH_COMPUTE = 0x20, SH_MESH = 0x80, SH_ALL = 0x7FFFFFFF;
        public const uint ASPECT_COLOR = 1, ASPECT_DEPTH = 2, ASPECT_STENCIL = 4;
        public const int DEVICE_LOST = -4, TIMEOUT = 2;
        // Register shifts used when the shaders are compiled: t0 -> binding 100, u0 -> 200, s0 -> 300, b0 -> 400
        public const uint T = 100, U = 200, S = 300, B = 400;
    }

    public sealed class VkQ { public IntPtr Handle; public uint Family; public ulong Timeline, Value; public string Name; internal readonly SortedDictionary<ulong, ulong> Marks = new SortedDictionary<ulong, ulong>(); }
    public sealed class VkBuf { public ulong Handle, Memory, Size, Address; public IntPtr Map; }
    public sealed class VkImg { public ulong Handle, Memory, View; public ulong[] MipViews; public uint W, H, Mips, Format, Samples, Aspect; }
    public sealed class VkAs { public ulong Handle, Address; public VkBuf Storage; }
    public sealed class VkCmd { public IntPtr Handle; public ulong Pool; }
    public sealed class VkPipe { public ulong Handle, Layout; public uint Point, PushStages; }
    public struct VkWait { public VkQ Queue; public ulong Value, Stage; public VkWait(VkQ q, ulong v, ulong stage) { Queue = q; Value = v; Stage = stage; } }
    public sealed class VkBind { public uint Slot, Type, Count = 1, Stages = Vk.SH_ALL; public VkBind(uint slot, uint type, uint count = 1) { Slot = slot; Type = type; Count = count; } }
    public sealed class VkGfx
    {
        public ulong Vertex, Fragment, Mesh; public string VertexEntry = "VSMain", FragmentEntry = "PSMain", MeshEntry = "MSMain";
        public uint[] Colors = new uint[0]; public uint Depth, Stencil, Samples = 1, Cull; public bool DepthTest, DepthWrite, StencilTest; public uint DepthCompare = 1; // LESS
        public uint StencilCompare = 7, StencilPass; public int Blend; // 0 off, 1 alpha, 2 additive, 3 reverse subtract
        public float DepthBias, SlopeBias;
    }

    public sealed partial class VkGpu : IDisposable // partial: a test file may add rarely used Vulkan calls
    {
        [DllImport("vulkan-1", EntryPoint = "vkGetInstanceProcAddr")] private static extern IntPtr GipaWin(IntPtr inst, [MarshalAs(UnmanagedType.LPStr)] string name);
        [DllImport("libvulkan.so.1", EntryPoint = "vkGetInstanceProcAddr")] private static extern IntPtr GipaLinux(IntPtr inst, [MarshalAs(UnmanagedType.LPStr)] string name);
        public static readonly bool Windows = Environment.OSVersion.Platform == PlatformID.Win32NT;

        private delegate int D_iPPo(IntPtr a, IntPtr b, out IntPtr o);                          // vkCreateInstance
        private delegate int D_enumPd(IntPtr i, ref uint n, IntPtr[] d);
        private delegate void D_vPP(IntPtr a, IntPtr b);
        private delegate void D_qfp(IntPtr a, ref uint n, IntPtr p);
        private delegate int D_enumExt(IntPtr pd, IntPtr layer, ref uint n, IntPtr p);
        private delegate int D_iPPPo(IntPtr a, IntPtr b, IntPtr c, out IntPtr o);               // vkCreateDevice
        private delegate void D_getQ(IntPtr d, uint f, uint i, out IntPtr q);
        private delegate int D_make(IntPtr d, IntPtr ci, IntPtr al, out ulong o);
        private delegate int D_makeN(IntPtr d, ulong cache, uint n, IntPtr ci, IntPtr al, out ulong o);
        private delegate void D_kill(IntPtr d, ulong h, IntPtr al);
        private delegate void D_req(IntPtr d, ulong h, IntPtr r);
        private delegate int D_bind(IntPtr d, ulong h, ulong m, ulong off);
        private delegate int D_map(IntPtr d, ulong m, ulong off, ulong size, uint fl, out IntPtr p);
        private delegate ulong D_addr(IntPtr d, IntPtr info);
        private delegate int D_allocO(IntPtr d, IntPtr ai, out ulong o);
        private delegate int D_allocP(IntPtr d, IntPtr ai, out IntPtr o);
        private delegate void D_upd(IntPtr d, uint n, IntPtr w, uint nc, IntPtr c);
        private delegate int D_iPUu(IntPtr d, ulong pool, uint flags);
        private delegate int D_iPP(IntPtr a, IntPtr b);
        private delegate int D_iP(IntPtr a);
        private delegate int D_submit(IntPtr q, uint n, IntPtr s, ulong fence);
        private delegate int D_waitSem(IntPtr d, IntPtr info, ulong ns);
        private delegate int D_semVal(IntPtr d, ulong s, out ulong v);
        private delegate void D_bindPipe(IntPtr c, uint point, ulong p);
        private delegate void D_bindSet(IntPtr c, uint point, ulong layout, uint first, uint n, ref ulong set, uint nd, IntPtr dyn);
        private delegate void D_push(IntPtr c, ulong layout, uint st, uint off, uint size, uint[] data);
        private delegate void D_pushDesc(IntPtr c, uint point, ulong layout, uint set, uint n, IntPtr w);
        private delegate void D_3u(IntPtr c, uint x, uint y, uint z);
        private delegate void D_draw(IntPtr c, uint v, uint i, uint fv, uint fi);
        private delegate void D_drawInd(IntPtr c, ulong b, ulong off, uint n, uint stride);
        private delegate void D_drawCnt(IntPtr c, ulong b, ulong off, ulong cb, ulong coff, uint max, uint stride);
        private delegate void D_vp(IntPtr c, uint first, uint n, IntPtr p);
        private delegate void D_u(IntPtr c, uint a, uint b);
        private delegate void D_v(IntPtr c);
        private delegate void D_copy(IntPtr c, ulong s, ulong d, uint n, IntPtr r);
        private delegate void D_copyBI(IntPtr c, ulong s, ulong d, uint layout, uint n, IntPtr r);
        private delegate void D_blit(IntPtr c, ulong s, uint sl, ulong d, uint dl, uint n, IntPtr r, uint filter);
        private delegate void D_resolve(IntPtr c, ulong s, uint sl, ulong d, uint dl, uint n, IntPtr r);
        private delegate void D_fill(IntPtr c, ulong b, ulong off, ulong size, uint v);
        private delegate void D_asSize(IntPtr d, uint type, IntPtr info, uint[] counts, IntPtr sizes);
        private delegate void D_asBuild(IntPtr c, uint n, IntPtr infos, IntPtr ranges);
        private delegate int D_surfSup(IntPtr pd, uint fam, ulong surf, out uint ok);
        private delegate int D_surfList(IntPtr pd, ulong surf, ref uint n, IntPtr p);
        private delegate int D_iPUP(IntPtr pd, ulong surf, IntPtr caps);
        private delegate int D_scImg(IntPtr d, ulong sc, ref uint n, ulong[] img);
        private delegate int D_acq(IntPtr d, ulong sc, ulong ns, ulong sem, ulong fence, out uint idx);
        private delegate uint D_dbg(uint sev, uint type, IntPtr data, IntPtr user);

        private IntPtr _inst, _pd, _dev; private readonly VkArena _keep = new VkArena(); private uint[] _families; private D_dbg _dbg;
        private readonly Dictionary<string, Delegate> _fn = new Dictionary<string, Delegate>();
        public string Name = "", Driver = ""; public bool RayTracing, MeshShaders, PushDescriptors, Validation;
        public VkQ Graphics, Compute, ComputeHigh, Transfer;
        public int Fail; public string FailWhere = ""; private readonly object _failLock = new object();
        [ThreadStatic] private static string _whatT; private static string _what { get { return _whatT ?? ""; } } // the submission being checked, for messages
        private readonly Dictionary<string, int> _seen = new Dictionary<string, int>(); public int ValidationErrors, ValidationWarnings; public readonly List<string> ValidationText = new List<string>();
        public ulong DeviceMemoryAllocated;

        private static IntPtr Gipa(IntPtr inst, string n) { return Windows ? GipaWin(inst, n) : GipaLinux(inst, n); }
        private T Fn<T>(string name) where T : class
        {
            Delegate d; lock (_fn) { if (_fn.TryGetValue(name, out d)) return (T)(object)d; }
            IntPtr p = Gipa(_inst, name); if (p == IntPtr.Zero) throw new Exception("Vulkan function not available: " + name);
            d = Marshal.GetDelegateForFunctionPointer(p, typeof(T)); lock (_fn) _fn[name] = d; return (T)(object)d;
        }
        private static void Ck(int r, string w) { if (r < 0) throw new VkException(w, r); }
        // Records the first run-time failure. DEVICE_LOST is a real hang; TIMEOUT is a stall.
        public bool Ok(int r, string where) { if (r != 0) lock (_failLock) if (Fail == 0) { Fail = r; FailWhere = where; } return Fail == 0; }

        // ---- device ---------------------------------------------------------------------------------
        // layerDir: folder with VkLayer_khronos_validation (.dll/.so). null = no validation.
        public VkGpu(bool window, string layerDir)
        {
            var ext = new List<string>(); var layers = new List<string>();
            if (window) { ext.Add("VK_KHR_surface"); ext.Add(Windows ? "VK_KHR_win32_surface" : "VK_KHR_xcb_surface"); }
            if (!string.IsNullOrEmpty(layerDir)) // PowerShell passes $null as ""
            {
                // Linux: the distribution's validation package registers itself. .NET cannot set variables for native code there, so run.ps1 sets them.
                if (Windows) { string lib = Path.Combine(layerDir, Windows ? "VkLayer_khronos_validation.dll" : "libVkLayer_khronos_validation.so"); if (!File.Exists(lib)) throw new Exception("Validation layer not found: " + lib);
                string dir = Path.Combine(Path.GetTempPath(), "clockmaxxer-vklayer"); Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "VkLayer_khronos_validation.json"), "{\"file_format_version\":\"1.2.0\",\"layer\":{\"name\":\"VK_LAYER_KHRONOS_validation\",\"type\":\"GLOBAL\",\"library_path\":\"" + lib.Replace("\\", "\\\\") + "\",\"api_version\":\"1.3.0\",\"implementation_version\":\"1\",\"description\":\"Khronos Validation Layer\"}}");
                Environment.SetEnvironmentVariable("VK_LAYER_PATH", dir); Environment.SetEnvironmentVariable("VK_LAYER_ENABLES", "VK_VALIDATION_FEATURE_ENABLE_SYNCHRONIZATION_VALIDATION_EXT"); }
                layers.Add("VK_LAYER_KHRONOS_validation"); ext.Add("VK_EXT_debug_utils"); Validation = true;
            }
            using (var a = new VkArena())
            {
                IntPtr app = a.Struct(48, 0), ci = a.Struct(64, 1); VkArena.P(app, 16, a.Str("clockmaxxer")); VkArena.I(app, 44, (1u << 22) | (3u << 12));
                VkArena.P(ci, 24, app); VkArena.I(ci, 32, (uint)layers.Count); VkArena.P(ci, 40, a.Strs(layers)); VkArena.I(ci, 48, (uint)ext.Count); VkArena.P(ci, 56, a.Strs(ext));
                var create = (D_iPPo)Marshal.GetDelegateForFunctionPointer(Gipa(IntPtr.Zero, "vkCreateInstance"), typeof(D_iPPo)); Ck(create(ci, IntPtr.Zero, out _inst), "vkCreateInstance");
                if (Validation)
                {
                    _dbg = OnMessage; IntPtr m = a.Struct(48, 1000128004); VkArena.I(m, 20, 0x1100, 7); VkArena.P(m, 32, Marshal.GetFunctionPointerForDelegate(_dbg)); ulong h; Ck(Fn<D_make>("vkCreateDebugUtilsMessengerEXT")(_inst, m, IntPtr.Zero, out h), "vkCreateDebugUtilsMessengerEXT");
                }
                PickGpu(a); CreateDevice(a, window);
            }
        }

        private uint OnMessage(uint sev, uint type, IntPtr data, IntPtr user)
        {
            string id = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(data, 24)) ?? "", msg = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(data, 40)) ?? "";
            lock (ValidationText) { if ((sev & 0x1000) != 0) ValidationErrors++; else ValidationWarnings++; msg = System.Text.RegularExpressions.Regex.Replace(msg, "(SYNC_\\w+\\|){3,}SYNC_\\w+", "..."); int m = msg.IndexOf("): "); if (m > 0 && msg.StartsWith("Validation")) msg = msg.Substring(m + 3);
                string key = ((sev & 0x1000) != 0 ? "ERROR " : "warning ") + id + (_what != "" ? " in \"" + _what + "\"" : ""); int n; _seen.TryGetValue(key, out n); _seen[key] = n + 1; if (n == 0 && ValidationText.Count < 40) ValidationText.Add(key + ": " + msg); }
            return 0;
        }

        private void PickGpu(VkArena a)
        {
            uint n = 0; Ck(Fn<D_enumPd>("vkEnumeratePhysicalDevices")(_inst, ref n, null), "vkEnumeratePhysicalDevices"); var ds = new IntPtr[n]; Ck(Fn<D_enumPd>("vkEnumeratePhysicalDevices")(_inst, ref n, ds), "vkEnumeratePhysicalDevices");
            IntPtr p = a.Mem(1024); ulong best = 0;
            foreach (IntPtr d in ds)
            {
                Fn<D_vPP>("vkGetPhysicalDeviceProperties")(d, p); int type = Marshal.ReadInt32(p, 16); uint api = unchecked((uint)Marshal.ReadInt32(p, 0)); if (type == 4 || api < ((1u << 22) | (3u << 12))) continue; // no software devices
                IntPtr mp = a.Mem(1024); Fn<D_vPP>("vkGetPhysicalDeviceMemoryProperties")(d, mp); ulong local = 0; for (int i = 0; i < Marshal.ReadInt32(mp, 260); i++) if ((Marshal.ReadInt32(mp, 264 + i * 16 + 8) & 1) != 0) local = Math.Max(local, unchecked((ulong)Marshal.ReadInt64(mp, 264 + i * 16)));
                ulong score = local + (type == 2 ? 1UL << 50 : 0); if (score <= best) continue; best = score; _pd = d; Name = Marshal.PtrToStringAnsi(IntPtr.Add(p, 20)); Driver = "0x" + Marshal.ReadInt32(p, 4).ToString("X8");
            }
            if (_pd == IntPtr.Zero) throw new Exception("No Vulkan 1.3 GPU found");
        }

        private void CreateDevice(VkArena a, bool window)
        {
            uint ne = 0; Ck(Fn<D_enumExt>("vkEnumerateDeviceExtensionProperties")(_pd, IntPtr.Zero, ref ne, IntPtr.Zero), "extensions"); IntPtr ep = a.Mem((int)ne * 260); Fn<D_enumExt>("vkEnumerateDeviceExtensionProperties")(_pd, IntPtr.Zero, ref ne, ep);
            var have = new HashSet<string>(); for (int i = 0; i < ne; i++) have.Add(Marshal.PtrToStringAnsi(IntPtr.Add(ep, i * 260)));
            var use = new List<string>(); RayTracing = have.Contains("VK_KHR_acceleration_structure") && have.Contains("VK_KHR_ray_query") && have.Contains("VK_KHR_deferred_host_operations"); MeshShaders = have.Contains("VK_EXT_mesh_shader"); PushDescriptors = have.Contains("VK_KHR_push_descriptor");
            if (!PushDescriptors) throw new Exception("VK_KHR_push_descriptor is required"); use.Add("VK_KHR_push_descriptor"); if (window) use.Add("VK_KHR_swapchain");
            if (RayTracing) { use.Add("VK_KHR_acceleration_structure"); use.Add("VK_KHR_ray_query"); use.Add("VK_KHR_deferred_host_operations"); } if (MeshShaders) use.Add("VK_EXT_mesh_shader"); if (have.Contains("VK_EXT_memory_budget")) use.Add("VK_EXT_memory_budget");

            // Ask what the GPU supports, then enable all of it except robust access, which would slow shaders down.
            IntPtr f2 = a.Struct(240, 1000059000), f11 = a.Struct(64, 49), f12 = a.Struct(208, 51), f13 = a.Struct(80, 53), fas = a.Struct(40, 1000150013), frq = a.Struct(24, 1000348013), fms = a.Struct(40, 1000328000);
            VkArena.P(f2, 8, f11); VkArena.P(f11, 8, f12); VkArena.P(f12, 8, f13); IntPtr last = f13; if (RayTracing) { VkArena.P(last, 8, fas); VkArena.P(fas, 8, frq); last = frq; } if (MeshShaders) VkArena.P(last, 8, fms);
            Fn<D_vPP>("vkGetPhysicalDeviceFeatures2")(_pd, f2); VkArena.I(f2, 16, 0); VkArena.I(f13, 16, 0); if (MeshShaders) VkArena.I(fms, 24, 0, 0, 0);
            if (RayTracing) RayTracing = Marshal.ReadInt32(fas, 16) != 0 && Marshal.ReadInt32(frq, 16) != 0; if (MeshShaders) MeshShaders = Marshal.ReadInt32(fms, 20) != 0;

            uint nf = 0; Fn<D_qfp>("vkGetPhysicalDeviceQueueFamilyProperties")(_pd, ref nf, IntPtr.Zero); IntPtr fp = a.Mem((int)nf * 24); Fn<D_qfp>("vkGetPhysicalDeviceQueueFamilyProperties")(_pd, ref nf, fp);
            uint gf = uint.MaxValue, cf = uint.MaxValue, tf = uint.MaxValue; for (uint i = 0; i < nf; i++) { uint fl = unchecked((uint)Marshal.ReadInt32(fp, (int)i * 24)) & 7; if ((fl & 3) == 3 && gf == uint.MaxValue) gf = i; if ((fl & 3) == 2 && cf == uint.MaxValue) cf = i; if (fl == 4 && tf == uint.MaxValue) tf = i; }
            if (gf == uint.MaxValue) throw new Exception("No graphics queue"); if (cf == uint.MaxValue) cf = gf; if (tf == uint.MaxValue) tf = cf;
            var want = new SortedDictionary<uint, uint>(); want[gf] = 1; uint cAvail = unchecked((uint)Marshal.ReadInt32(fp, (int)cf * 24 + 4)); if (cf != gf) want[cf] = Math.Min(2, cAvail); if (!want.ContainsKey(tf)) want[tf] = 1;
            IntPtr q = a.Mem(want.Count * 40), pr = a.Mem(8); VkArena.F(pr, 0, 0.5f, 1.0f); int k = 0; _families = new uint[want.Count];
            foreach (var w in want) { VkArena.I(q, k * 40, 2); VkArena.I(q, k * 40 + 20, w.Key, w.Value); VkArena.P(q, k * 40 + 32, pr); _families[k++] = w.Key; }
            IntPtr ci = a.Struct(72, 3); VkArena.P(ci, 8, f2); VkArena.I(ci, 20, (uint)want.Count); VkArena.P(ci, 24, q); VkArena.I(ci, 48, (uint)use.Count); VkArena.P(ci, 56, a.Strs(use)); Ck(Fn<D_iPPPo>("vkCreateDevice")(_pd, ci, IntPtr.Zero, out _dev), "vkCreateDevice");
            Graphics = Queue(a, gf, 0, "graphics"); Compute = cf == gf ? Graphics : Queue(a, cf, 0, "compute"); ComputeHigh = want.ContainsKey(cf) && want[cf] > 1 ? Queue(a, cf, 1, "compute (high priority)") : Compute; Transfer = tf == cf ? Compute : tf == gf ? Graphics : Queue(a, tf, 0, "transfer");
        }
        private VkQ Queue(VkArena a, uint fam, uint idx, string name)
        {
            var q = new VkQ { Family = fam, Name = name }; Fn<D_getQ>("vkGetDeviceQueue")(_dev, fam, idx, out q.Handle);
            IntPtr t = a.Struct(32, 1000207002), s = a.Struct(24, 9); VkArena.I(t, 16, 1); VkArena.P(s, 8, t); Ck(Fn<D_make>("vkCreateSemaphore")(_dev, s, IntPtr.Zero, out q.Timeline), "vkCreateSemaphore"); return q;
        }

        // ---- memory ---------------------------------------------------------------------------------
        private ulong Allocate(VkArena a, IntPtr req, uint need, uint prefer, bool address)
        {
            IntPtr mp = a.Mem(1024); Fn<D_vPP>("vkGetPhysicalDeviceMemoryProperties")(_pd, mp); uint bits = unchecked((uint)Marshal.ReadInt32(req, 16)), n = unchecked((uint)Marshal.ReadInt32(mp, 0)), type = uint.MaxValue;
            for (int pass = 0; pass < 2 && type == uint.MaxValue; pass++) for (uint t = 0; t < n; t++) { uint fl = unchecked((uint)Marshal.ReadInt32(mp, 4 + (int)t * 8)), w = pass == 0 ? need | prefer : need; if ((bits >> (int)t & 1) != 0 && (fl & w) == w && (fl & 0xC0) == 0) { type = t; break; } } // skip AMD device-coherent types
            if (type == uint.MaxValue) throw new Exception("No suitable memory type");
            IntPtr ai = a.Struct(32, 5), fi = a.Struct(24, 1000060000); VkArena.I(fi, 16, 2); if (address) VkArena.P(ai, 8, fi); ulong size = unchecked((ulong)Marshal.ReadInt64(req, 0)); VkArena.L(ai, 16, size); VkArena.I(ai, 24, type);
            ulong mem; Ck(Fn<D_make>("vkAllocateMemory")(_dev, ai, IntPtr.Zero, out mem), "vkAllocateMemory"); DeviceMemoryAllocated += size; return mem;
        }
        // host: 0 = GPU only, 1 = CPU writes (upload), 2 = CPU reads (readback)
        public VkBuf Buffer(ulong size, uint usage, int host = 0)
        {
            using (var a = new VkArena())
            {
                var b = new VkBuf { Size = size }; IntPtr ci = a.Struct(56, 12), rq = a.Mem(24); VkArena.L(ci, 24, size); VkArena.I(ci, 32, usage); Share(a, ci, 36, 40, 48);
                Ck(Fn<D_make>("vkCreateBuffer")(_dev, ci, IntPtr.Zero, out b.Handle), "vkCreateBuffer"); Fn<D_req>("vkGetBufferMemoryRequirements")(_dev, b.Handle, rq); bool ad = (usage & Vk.B_ADDRESS) != 0;
                try { b.Memory = Allocate(a, rq, host == 0 ? 1u : 6u, host == 2 ? 8u : 0u, ad); } catch (VkException) { Fn<D_kill>("vkDestroyBuffer")(_dev, b.Handle, IntPtr.Zero); throw; } Ck(Fn<D_bind>("vkBindBufferMemory")(_dev, b.Handle, b.Memory, 0), "vkBindBufferMemory");
                if (host != 0) Ck(Fn<D_map>("vkMapMemory")(_dev, b.Memory, 0, ulong.MaxValue, 0, out b.Map), "vkMapMemory"); if (ad) { IntPtr i = a.Struct(24, 1000244001); VkArena.L(i, 16, b.Handle); b.Address = Fn<D_addr>("vkGetBufferDeviceAddress")(_dev, i); } return b;
            }
        }
        private void Share(VkArena a, IntPtr ci, int mode, int count, int ptr) { if (_families.Length > 1) { VkArena.I(ci, mode, 1); VkArena.I(ci, count, (uint)_families.Length); VkArena.P(ci, ptr, a.U32s(_families)); } }
        public void Free(VkBuf b) { if (b == null || Fail != 0) return; Fn<D_kill>("vkDestroyBuffer")(_dev, b.Handle, IntPtr.Zero); Fn<D_kill>("vkFreeMemory")(_dev, b.Memory, IntPtr.Zero); b.Handle = 0; }

        public VkImg Image(uint w, uint h, uint mips, uint format, uint usage, uint samples = 1)
        {
            using (var a = new VkArena())
            {
                var im = new VkImg { W = w, H = h, Mips = mips, Format = format, Samples = samples, Aspect = format == Vk.F_D32 ? Vk.ASPECT_DEPTH : format == Vk.F_D24S8 || format == Vk.F_D32S8 ? 6u : 1u }; IntPtr ci = a.Struct(88, 14), rq = a.Mem(24);
                VkArena.I(ci, 20, 1, format, w, h, 1, mips, 1, samples, 0, usage); if ((usage & (Vk.U_SAMPLED | Vk.U_STORAGE | Vk.U_COPY_DST)) != 0) Share(a, ci, 60, 64, 72); /* pure render targets stay on the graphics queue, which keeps them compressed */ Ck(Fn<D_make>("vkCreateImage")(_dev, ci, IntPtr.Zero, out im.Handle), "vkCreateImage");
                Fn<D_req>("vkGetImageMemoryRequirements")(_dev, im.Handle, rq); im.Memory = Allocate(a, rq, 1, 0, false); Ck(Fn<D_bind>("vkBindImageMemory")(_dev, im.Handle, im.Memory, 0), "vkBindImageMemory");
                if ((usage & ~3u) != 0) { im.View = View(im.Handle, format, (im.Aspect & 2) != 0 && (usage & Vk.U_SAMPLED) != 0 ? 2u : im.Aspect, 0, mips); im.MipViews = new ulong[mips]; for (uint i = 0; i < mips; i++) im.MipViews[i] = mips == 1 ? im.View : View(im.Handle, format, im.Aspect, i, 1); } return im;
            }
        }
        public ulong View(ulong image, uint format, uint aspect, uint mip, uint count) { using (var a = new VkArena()) { IntPtr v = a.Struct(80, 15); VkArena.L(v, 24, image); VkArena.I(v, 32, 1, format); VkArena.I(v, 56, aspect, mip, count, 0, 1); ulong o; Ck(Fn<D_make>("vkCreateImageView")(_dev, v, IntPtr.Zero, out o), "vkCreateImageView"); return o; } }
        public void Free(VkImg i) { if (i == null || Fail != 0) return; if (i.MipViews != null && i.Mips > 1) foreach (ulong v in i.MipViews) Fn<D_kill>("vkDestroyImageView")(_dev, v, IntPtr.Zero); if (i.View != 0) Fn<D_kill>("vkDestroyImageView")(_dev, i.View, IntPtr.Zero); Fn<D_kill>("vkDestroyImage")(_dev, i.Handle, IntPtr.Zero); Fn<D_kill>("vkFreeMemory")(_dev, i.Memory, IntPtr.Zero); i.Handle = 0; }
        public ulong Sampler(bool linear, bool wrap, float aniso) { using (var a = new VkArena()) { IntPtr s = a.Struct(80, 31); uint f = linear ? 1u : 0u, w = wrap ? 0u : 2u; VkArena.I(s, 20, f, f, f, w, w, w); if (aniso > 1) { VkArena.I(s, 48, 1); VkArena.F(s, 52, aniso); } VkArena.F(s, 68, 1000f); ulong o; Ck(Fn<D_make>("vkCreateSampler")(_dev, s, IntPtr.Zero, out o), "vkCreateSampler"); return o; } }
        // Bytes used and available for this process in GPU memory (needs VK_EXT_memory_budget).
        public void Budget(out ulong used, out ulong budget)
        {
            using (var a = new VkArena()) { IntPtr p = a.Struct(536, 1000059006), b = a.Struct(272, 1000237000); VkArena.P(p, 8, b); Fn<D_vPP>("vkGetPhysicalDeviceMemoryProperties2")(_pd, p); used = budget = 0; for (int i = 0; i < Marshal.ReadInt32(p, 16 + 260); i++) if ((Marshal.ReadInt32(p, 16 + 264 + i * 16 + 8) & 1) != 0) { ulong g = unchecked((ulong)Marshal.ReadInt64(b, 16 + i * 8)); if (g > budget) { budget = g; used = unchecked((ulong)Marshal.ReadInt64(b, 144 + i * 8)); } } }
        }

        // ---- shaders, layouts, pipelines ------------------------------------------------------------
        public ulong Shader(string file)
        {
            byte[] code = File.ReadAllBytes(file); if (code.Length < 20 || BitConverter.ToUInt32(code, 0) != 0x07230203) throw new Exception("Not a compiled Vulkan shader: " + file);
            using (var a = new VkArena()) { IntPtr c = a.Mem(code.Length), s = a.Struct(40, 16); Marshal.Copy(code, 0, c, code.Length); VkArena.L(s, 24, (ulong)code.Length); VkArena.P(s, 32, c); ulong o; Ck(Fn<D_make>("vkCreateShaderModule")(_dev, s, IntPtr.Zero, out o), "vkCreateShaderModule " + Path.GetFileName(file)); return o; }
        }
        // push = true: bound with Push() while recording. push = false: allocate sets with Set(); suits large texture arrays.
        public ulong SetLayout(bool push, params VkBind[] b)
        {
            using (var a = new VkArena()) { IntPtr p = a.Mem(b.Length * 24), c = a.Struct(32, 32); for (int i = 0; i < b.Length; i++) VkArena.I(p, i * 24, b[i].Slot, b[i].Type, b[i].Count, b[i].Stages); VkArena.I(c, 16, push ? 1u : 0u, (uint)b.Length); VkArena.P(c, 24, p); ulong o; Ck(Fn<D_make>("vkCreateDescriptorSetLayout")(_dev, c, IntPtr.Zero, out o), "vkCreateDescriptorSetLayout"); return o; }
        }
        public ulong Layout(uint pushBytes, uint stages, params ulong[] sets) { using (var a = new VkArena()) { IntPtr l = a.Struct(48, 30); VkArena.I(l, 20, (uint)sets.Length); VkArena.P(l, 24, a.U64s(sets)); if (pushBytes > 0) { VkArena.I(l, 32, 1); VkArena.P(l, 40, a.U32s(stages, 0, pushBytes)); } ulong o; Ck(Fn<D_make>("vkCreatePipelineLayout")(_dev, l, IntPtr.Zero, out o), "vkCreatePipelineLayout"); return o; } }
        public VkPipe ComputePipe(ulong shader, string entry, ulong layout, uint pushStages = Vk.SH_COMPUTE)
        {
            using (var a = new VkArena()) { IntPtr c = a.Struct(96, 29); VkArena.I(c, 24, 18); VkArena.I(c, 44, 0x20); VkArena.L(c, 48, shader); VkArena.P(c, 56, a.Str(entry)); VkArena.L(c, 72, layout); Marshal.WriteInt32(c, 88, -1); ulong o; Ck(Fn<D_makeN>("vkCreateComputePipelines")(_dev, 0, 1, c, IntPtr.Zero, out o), "vkCreateComputePipelines " + entry); return new VkPipe { Handle = o, Layout = layout, Point = 1, PushStages = pushStages }; }
        }
        // Validation runs only: the layer in Steam (2026) wrongly reports a missing multisample state for every pipeline without a fragment shader,
        // so depth-only pipelines get an empty one there. Returns 0 in normal runs.
        private ulong _emptyFs;
        public ulong EmptyFragment()
        {
            if (!Validation || _emptyFs != 0) return _emptyFs; uint[] code = { 0x07230203, 0x00010000, 0, 5, 0, 0x00020011, 1, 0x0003000E, 0, 1, 0x0005000F, 4, 4, 0x6E69616D, 0, 0x00030010, 4, 7, 0x00020013, 2, 0x00030021, 3, 2, 0x00050036, 2, 4, 0, 3, 0x000200F8, 1, 0x000100FD, 0x00010038 };
            using (var a = new VkArena()) { IntPtr s = a.Struct(40, 16); VkArena.L(s, 24, (ulong)code.Length * 4); VkArena.P(s, 32, a.U32s(code)); Ck(Fn<D_make>("vkCreateShaderModule")(_dev, s, IntPtr.Zero, out _emptyFs), "vkCreateShaderModule"); return _emptyFs; }
        }
        public VkPipe GraphicsPipe(VkGfx g, ulong layout, uint pushStages)
        {
            if (g.Fragment == 0 && Validation) { g.Fragment = EmptyFragment(); g.FragmentEntry = "main"; }
            using (var a = new VkArena())
            {
                bool mesh = g.Mesh != 0; int ns = g.Fragment != 0 ? 2 : 1; IntPtr st = a.Mem(ns * 48); VkArena.I(st, 0, 18); VkArena.I(st, 20, mesh ? Vk.SH_MESH : Vk.SH_VERTEX); VkArena.L(st, 24, mesh ? g.Mesh : g.Vertex); VkArena.P(st, 32, a.Str(mesh ? g.MeshEntry : g.VertexEntry));
                if (ns == 2) { VkArena.I(st, 48, 18); VkArena.I(st, 68, Vk.SH_FRAGMENT); VkArena.L(st, 72, g.Fragment); VkArena.P(st, 80, a.Str(g.FragmentEntry)); }
                IntPtr vi = a.Struct(48, 19), ia = a.Struct(32, 20), vp = a.Struct(48, 22), rs = a.Struct(64, 23), ms = a.Struct(48, 24), ds = a.Struct(104, 25), cb = a.Struct(56, 26), dy = a.Struct(32, 27), rc = a.Struct(40, 1000044002), c = a.Struct(144, 28);
                VkArena.I(ia, 20, 3); VkArena.I(vp, 20, 1); VkArena.I(vp, 32, 1); VkArena.I(rs, 32, g.Cull, 1); /* clockwise = front, as in Direct3D */ if (g.DepthBias != 0 || g.SlopeBias != 0) { VkArena.I(rs, 40, 1); VkArena.F(rs, 44, g.DepthBias, 0, g.SlopeBias); } VkArena.F(rs, 56, 1f); VkArena.I(ms, 20, g.Samples);
                VkArena.I(ds, 20, g.DepthTest ? 1u : 0u, g.DepthWrite ? 1u : 0u, g.DepthCompare, 0, g.StencilTest ? 1u : 0u); for (int i = 0; i < 2; i++) VkArena.I(ds, 40 + i * 28, 0, g.StencilPass, 0, g.StencilCompare, 0xFF, 0xFF, 0); VkArena.F(ds, 100, 1f);
                IntPtr at = a.Mem(Math.Max(1, g.Colors.Length) * 32); for (int i = 0; i < g.Colors.Length; i++) { if (g.Blend == 1) VkArena.I(at, i * 32, 1, 6, 7, 0, 1, 7, 0); else if (g.Blend == 2) VkArena.I(at, i * 32, 1, 6, 1, 0, 1, 1, 0); else if (g.Blend == 3) VkArena.I(at, i * 32, 1, 6, 1, 2, 1, 1, 0); VkArena.I(at, i * 32 + 28, 0xF); }
                VkArena.I(cb, 28, (uint)g.Colors.Length); VkArena.P(cb, 32, at); uint[] dyn = g.StencilTest ? new uint[] { 0, 1, 8 } : new uint[] { 0, 1 }; VkArena.I(dy, 20, (uint)dyn.Length); VkArena.P(dy, 24, a.U32s(dyn));
                VkArena.I(rc, 20, (uint)g.Colors.Length); VkArena.P(rc, 24, a.U32s(g.Colors)); VkArena.I(rc, 32, g.Depth, g.Stencil);
                VkArena.P(c, 8, rc); VkArena.I(c, 20, (uint)ns); VkArena.P(c, 24, st); if (!mesh) { VkArena.P(c, 32, vi); VkArena.P(c, 40, ia); } VkArena.P(c, 56, vp); VkArena.P(c, 64, rs); VkArena.P(c, 72, ms); VkArena.P(c, 80, ds); VkArena.P(c, 88, cb); VkArena.P(c, 96, dy); VkArena.L(c, 104, layout); Marshal.WriteInt32(c, 136, -1);
                ulong o; Ck(Fn<D_makeN>("vkCreateGraphicsPipelines")(_dev, 0, 1, c, IntPtr.Zero, out o), "vkCreateGraphicsPipelines"); return new VkPipe { Handle = o, Layout = layout, Point = 0, PushStages = pushStages };
            }
        }
        public void Free(VkPipe p) { if (p != null && Fail == 0) Fn<D_kill>("vkDestroyPipeline")(_dev, p.Handle, IntPtr.Zero); }
        public void FreeShader(ulong m) { if (Fail == 0) Fn<D_kill>("vkDestroyShaderModule")(_dev, m, IntPtr.Zero); }

        // ---- descriptors ----------------------------------------------------------------------------
        // Collects writes; use with Push(...) or Update(set, ...). Offsets/sizes in bytes; size 0 = rest of the buffer.
        public sealed class Writes : IDisposable
        {
            internal readonly VkArena A = new VkArena(); internal readonly List<IntPtr> W = new List<IntPtr>(); internal readonly List<uint[]> H = new List<uint[]>();
            private Writes Add(uint slot, uint type, uint n, int infoOff, IntPtr info, uint first) { H.Add(new[] { slot, first, n, type, (uint)infoOff }); W.Add(info); return this; }
            public Writes Buf(uint slot, VkBuf b, ulong off = 0, ulong size = 0, bool uniform = false) { IntPtr i = A.Mem(24); VkArena.L(i, 0, b.Handle); VkArena.L(i, 8, off); VkArena.L(i, 16, size == 0 ? ulong.MaxValue : size); return Add(slot, uniform ? Vk.D_UNIFORM : Vk.D_STORAGE_BUFFER, 1, 48, i, 0); }
            public Writes Img(uint slot, ulong view, uint layout, uint index = 0) { IntPtr i = A.Mem(24); VkArena.L(i, 8, view); VkArena.I(i, 16, layout); return Add(slot, layout == Vk.L_GENERAL ? Vk.D_STORAGE_IMAGE : Vk.D_SAMPLED, 1, 40, i, index); }
            public Writes Smp(uint slot, ulong sampler) { IntPtr i = A.Mem(24); VkArena.L(i, 0, sampler); return Add(slot, Vk.D_SAMPLER, 1, 40, i, 0); }
            public Writes As(uint slot, VkAs s) { IntPtr i = A.Struct(32, 1000150007); VkArena.I(i, 16, 1); VkArena.P(i, 24, A.U64s(s.Handle)); return Add(slot, Vk.D_AS, 1, 8, i, 0); }
            internal IntPtr Build(ulong set) { IntPtr p = A.Mem(W.Count * 64); for (int i = 0; i < W.Count; i++) { int o = i * 64; VkArena.I(p, o, 35); VkArena.L(p, o + 16, set); VkArena.I(p, o + 24, H[i][0], H[i][1], H[i][2], H[i][3]); VkArena.P(p, o + (int)H[i][4], W[i]); } return p; }
            public void Dispose() { A.Dispose(); }
        }
        public ulong Set(ulong layout, params VkBind[] b) { using (var a = new VkArena()) { IntPtr s = a.Mem(b.Length * 8), p = a.Struct(40, 33), i = a.Struct(40, 34); for (int k = 0; k < b.Length; k++) VkArena.I(s, k * 8, b[k].Type, b[k].Count); VkArena.I(p, 20, 1, (uint)b.Length); VkArena.P(p, 32, s); ulong pool, o; Ck(Fn<D_make>("vkCreateDescriptorPool")(_dev, p, IntPtr.Zero, out pool), "vkCreateDescriptorPool"); VkArena.L(i, 16, pool); VkArena.I(i, 24, 1); VkArena.P(i, 32, a.U64s(layout)); Ck(Fn<D_allocO>("vkAllocateDescriptorSets")(_dev, i, out o), "vkAllocateDescriptorSets"); return o; } }
        public void Update(ulong set, Writes w) { using (w) { IntPtr p = w.Build(set); Fn<D_upd>("vkUpdateDescriptorSets")(_dev, (uint)w.W.Count, p, 0, IntPtr.Zero); } }

        // ---- recording ------------------------------------------------------------------------------
        public VkCmd Cmd(VkQ q) { using (var a = new VkArena()) { var c = new VkCmd(); IntPtr p = a.Struct(24, 39), i = a.Struct(32, 40); VkArena.I(p, 20, q.Family); Ck(Fn<D_make>("vkCreateCommandPool")(_dev, p, IntPtr.Zero, out c.Pool), "vkCreateCommandPool"); VkArena.L(i, 16, c.Pool); VkArena.I(i, 24, 0, 1); Ck(Fn<D_allocP>("vkAllocateCommandBuffers")(_dev, i, out c.Handle), "vkAllocateCommandBuffers"); return c; } }
        // Only call Begin when the previous use of this command buffer has finished (see Wait).
        public bool Begin(VkCmd c) { if (Fail != 0) return false; if (!Ok(Fn<D_iPUu>("vkResetCommandPool")(_dev, c.Pool, 0), "vkResetCommandPool")) return false; using (var a = new VkArena()) { IntPtr b = a.Struct(32, 42); VkArena.I(b, 16, 1); return Ok(Fn<D_iPP>("vkBeginCommandBuffer")(c.Handle, b), "vkBeginCommandBuffer"); } }
        // Validation runs only. The layer in Steam (2026) reports a false race when a wait skips over earlier values of a timeline semaphore, so each
        // submission also signals a semaphore of its own and waits use that one. Missing waits are still reported.
        private ulong Mark(VkQ q, ulong value)
        {
            using (var a = new VkArena()) { IntPtr t = a.Struct(32, 1000207002), s = a.Struct(24, 9); VkArena.I(t, 16, 1); VkArena.P(s, 8, t); ulong m, done; Ck(Fn<D_make>("vkCreateSemaphore")(_dev, s, IntPtr.Zero, out m), "vkCreateSemaphore"); done = Completed(q);
                lock (q.Marks) { q.Marks[value] = m; while (q.Marks.Count > 16384) { ulong first = 0; foreach (ulong k in q.Marks.Keys) { first = k; break; } if (first + 1 >= done) break; Fn<D_kill>("vkDestroySemaphore")(_dev, q.Marks[first], IntPtr.Zero); q.Marks.Remove(first); } } return m; }
        }
        private static void UseMark(VkQ q, ref ulong sem, ulong value, out ulong wait) { wait = value; lock (q.Marks) { ulong m; if (q.Marks.TryGetValue(value, out m)) { sem = m; wait = 1; } else foreach (KeyValuePair<ulong, ulong> k in q.Marks) { if (k.Key > value) { sem = k.Value; wait = 1; } break; } } } // dropped long ago: use the oldest one kept
        // Ends and submits. Returns the timeline value to wait for, or 0 on failure. binaryWait/binarySignal are for the swapchain only.
        public ulong Submit(VkQ q, VkCmd c, string what, VkWait[] waits = null, ulong binaryWait = 0, ulong binarySignal = 0)
        {
            if (!Ok(Fn<D_iP>("vkEndCommandBuffer")(c.Handle), what + " vkEndCommandBuffer")) return 0;
            using (var a = new VkArena())
            {
                int nw = (waits == null ? 0 : waits.Length), w2 = 0; IntPtr w = a.Mem((nw + 1) * 48), s = a.Mem(3 * 48), cb = a.Struct(32, 1000314006), si = a.Struct(64, 1000314004); VkArena.P(cb, 16, c.Handle);
                for (int i = 0; i < nw; i++) if (waits[i].Value != 0) { int o = w2++ * 48; VkArena.I(w, o, 1000314005); ulong sem = waits[i].Queue.Timeline, val = waits[i].Value; if (Validation) UseMark(waits[i].Queue, ref sem, val, out val); VkArena.L(w, o + 16, sem); VkArena.L(w, o + 24, val); VkArena.L(w, o + 32, waits[i].Stage); }
                if (binaryWait != 0) { int o = w2++ * 48; VkArena.I(w, o, 1000314005); VkArena.L(w, o + 16, binaryWait); VkArena.L(w, o + 32, Vk.S_COLOR); }
                lock (q)
                {
                    VkArena.I(s, 0, 1000314005); VkArena.L(s, 16, q.Timeline); VkArena.L(s, 24, q.Value + 1); VkArena.L(s, 32, Vk.S_ALL); if (binarySignal != 0) { VkArena.I(s, 48, 1000314005); VkArena.L(s, 64, binarySignal); VkArena.L(s, 80, Vk.S_ALL); }
                    VkArena.I(si, 20, (uint)w2); VkArena.P(si, 24, w); VkArena.I(si, 32, 1); VkArena.P(si, 40, cb); uint ns = binarySignal != 0 ? 2u : 1u; if (Validation) { int o = (int)ns++ * 48; VkArena.I(s, o, 1000314005); VkArena.L(s, o + 16, Mark(q, q.Value + 1)); VkArena.L(s, o + 24, 1); VkArena.L(s, o + 32, Vk.S_ALL); }
                    VkArena.I(si, 48, ns); VkArena.P(si, 56, s);
                    _whatT = what; bool ok = Ok(Fn<D_submit>("vkQueueSubmit2")(q.Handle, 1, si, 0), what + " vkQueueSubmit2"); _whatT = null; if (!ok) return 0; return ++q.Value;
                }
            }
        }
        public bool Wait(VkQ q, ulong value, string what) { if (Fail != 0) return false; if (value == 0) return true; using (var a = new VkArena()) { IntPtr i = a.Struct(40, 1000207004); VkArena.I(i, 20, 1); VkArena.P(i, 24, a.U64s(q.Timeline)); VkArena.P(i, 32, a.U64s(value)); return Ok(Fn<D_waitSem>("vkWaitSemaphores")(_dev, i, 10000000000UL), what + " wait"); } }
        public ulong Completed(VkQ q) { ulong v; Ok(Fn<D_semVal>("vkGetSemaphoreCounterValue")(_dev, q.Timeline, out v), "vkGetSemaphoreCounterValue"); return v; }
        public bool Drain() { bool ok = true; foreach (VkQ q in new[] { Graphics, Compute, ComputeHigh, Transfer }) ok = ok && Wait(q, q.Value, q.Name); return ok; }

        public void Barrier(VkCmd c, ulong ss, ulong sa, ulong ds, ulong da) { using (var a = new VkArena()) { IntPtr m = a.Struct(48, 1000314000), d = a.Struct(64, 1000314003); VkArena.L(m, 16, ss); VkArena.L(m, 24, sa); VkArena.L(m, 32, ds); VkArena.L(m, 40, da); VkArena.I(d, 20, 1); VkArena.P(d, 24, m); Fn<D_vPP>("vkCmdPipelineBarrier2")(c.Handle, d); } }
        public void Barrier(VkCmd c, VkImg im, uint from, uint to, ulong ss, ulong sa, ulong ds, ulong da, uint mip = 0, uint mips = 0) { ImageBarrier(c, im.Handle, im.Aspect, from, to, ss, sa, ds, da, mip, mips == 0 ? im.Mips - mip : mips); }
        public void ImageBarrier(VkCmd c, ulong image, uint aspect, uint from, uint to, ulong ss, ulong sa, ulong ds, ulong da, uint mip, uint mips)
        {
            using (var a = new VkArena()) { IntPtr m = a.Struct(96, 1000314002), d = a.Struct(64, 1000314003); VkArena.L(m, 16, ss); VkArena.L(m, 24, sa); VkArena.L(m, 32, ds); VkArena.L(m, 40, da); VkArena.I(m, 48, from, to, uint.MaxValue, uint.MaxValue); VkArena.L(m, 64, image); VkArena.I(m, 72, aspect, mip, mips, 0, 1); VkArena.I(d, 48, 1); VkArena.P(d, 56, m); Fn<D_vPP>("vkCmdPipelineBarrier2")(c.Handle, d); }
        }
        public void FullBarrier(VkCmd c) { Barrier(c, Vk.S_ALL, Vk.A_MEM_WRITE, Vk.S_ALL, Vk.A_MEM_READ | Vk.A_MEM_WRITE); }
        public void Bind(VkCmd c, VkPipe p) { Fn<D_bindPipe>("vkCmdBindPipeline")(c.Handle, p.Point, p.Handle); }
        public void BindSet(VkCmd c, VkPipe p, uint index, ulong set) { Fn<D_bindSet>("vkCmdBindDescriptorSets")(c.Handle, p.Point, p.Layout, index, 1, ref set, 0, IntPtr.Zero); }
        public void Push(VkCmd c, VkPipe p, uint set, Writes w) { using (w) { IntPtr b = w.Build(0); Fn<D_pushDesc>("vkCmdPushDescriptorSetKHR")(c.Handle, p.Point, p.Layout, set, (uint)w.W.Count, b); } }
        public void Constants(VkCmd c, VkPipe p, params uint[] v) { Fn<D_push>("vkCmdPushConstants")(c.Handle, p.Layout, p.PushStages, 0, (uint)v.Length * 4, v); }
        public void Dispatch(VkCmd c, uint x, uint y = 1, uint z = 1) { Fn<D_3u>("vkCmdDispatch")(c.Handle, x, y, z); }
        public void Draw(VkCmd c, uint vertices, uint instances = 1) { Fn<D_draw>("vkCmdDraw")(c.Handle, vertices, instances, 0, 0); }
        public void DrawMesh(VkCmd c, uint x, uint y = 1, uint z = 1) { Fn<D_3u>("vkCmdDrawMeshTasksEXT")(c.Handle, x, y, z); }
        // Commands are VkDrawIndirectCommand (4 uints): vertexCount, instanceCount, firstVertex, firstInstance.
        public void DrawIndirectCount(VkCmd c, VkBuf args, ulong off, VkBuf count, ulong countOff, uint max, uint stride = 16) { Fn<D_drawCnt>("vkCmdDrawIndirectCount")(c.Handle, args.Handle, off, count.Handle, countOff, max, stride); }
        public void StencilRef(VkCmd c, uint r) { Fn<D_u>("vkCmdSetStencilReference")(c.Handle, 3, r); }
        public void Fill(VkCmd c, VkBuf b, ulong off, ulong size, uint v) { Fn<D_fill>("vkCmdFillBuffer")(c.Handle, b.Handle, off, size, v); }
        public void Copy(VkCmd c, VkBuf s, ulong so, VkBuf d, ulong o, ulong size) { using (var a = new VkArena()) Fn<D_copy>("vkCmdCopyBuffer")(c.Handle, s.Handle, d.Handle, 1, a.U64s(so, o, size)); }
        // Image must be in L_COPY_DST. Row length and height come from the mip size.
        public void Copy(VkCmd c, VkBuf s, ulong so, VkImg d, uint mip) { using (var a = new VkArena()) { IntPtr r = a.Mem(56); VkArena.L(r, 0, so); VkArena.I(r, 16, d.Aspect, mip, 0, 1); VkArena.I(r, 44, Math.Max(1, d.W >> (int)mip), Math.Max(1, d.H >> (int)mip), 1); Fn<D_copyBI>("vkCmdCopyBufferToImage")(c.Handle, s.Handle, d.Handle, Vk.L_COPY_DST, 1, r); } }
        public void Blit(VkCmd c, VkImg s, ulong dst, uint dw, uint dh, bool linear) { using (var a = new VkArena()) { IntPtr r = a.Mem(80); VkArena.I(r, 0, 1, 0, 0, 1); VkArena.I(r, 28, s.W, s.H, 1); VkArena.I(r, 40, 1, 0, 0, 1); VkArena.I(r, 68, dw, dh, 1); Fn<D_blit>("vkCmdBlitImage")(c.Handle, s.Handle, Vk.L_COPY_SRC, dst, Vk.L_COPY_DST, 1, r, linear ? 1u : 0u); } }
        public void Resolve(VkCmd c, VkImg s, VkImg d) { using (var a = new VkArena()) { IntPtr r = a.Mem(68); VkArena.I(r, 0, 1, 0, 0, 1); VkArena.I(r, 28, 1, 0, 0, 1); VkArena.I(r, 56, d.W, d.H, 1); Fn<D_resolve>("vkCmdResolveImage")(c.Handle, s.Handle, Vk.L_COPY_SRC, d.Handle, Vk.L_COPY_DST, 1, r); } }

        // clear = null keeps the contents; depthClear < 0 keeps depth. Sets viewport and scissor to w x h.
        public void BeginRender(VkCmd c, uint w, uint h, ulong[] colors, float[] clear, VkImg depth = null, float depthClear = -1, uint depthLayout = Vk.L_DEPTH, uint stencilClear = 0)
        {
            using (var a = new VkArena())
            {
                int n = colors == null ? 0 : colors.Length; IntPtr at = a.Mem(Math.Max(1, n) * 72), r = a.Struct(72, 1000044000), d = a.Struct(72, 1000044001);
                for (int i = 0; i < n; i++) { int o = i * 72; VkArena.I(at, o, 1000044001); VkArena.L(at, o + 16, colors[i]); VkArena.I(at, o + 24, Vk.L_COLOR); VkArena.I(at, o + 44, clear != null ? 1u : 0u, 0); if (clear != null) VkArena.F(at, o + 52, clear); }
                VkArena.I(r, 28, w, h, 1); VkArena.I(r, 44, (uint)n); VkArena.P(r, 48, at);
                if (depth != null) { VkArena.L(d, 16, depth.MipViews[0]); VkArena.I(d, 24, depthLayout); VkArena.I(d, 44, depthClear >= 0 ? 1u : 0u, 0); if (depthClear >= 0) { VkArena.F(d, 52, depthClear); VkArena.I(d, 56, stencilClear); } VkArena.P(r, 56, d); if ((depth.Aspect & 4) != 0) VkArena.P(r, 64, d); }
                Fn<D_vPP>("vkCmdBeginRendering")(c.Handle, r); IntPtr v = a.Mem(24); VkArena.F(v, 0, 0, h, w, -(float)h, 0, 1); /* negative height = same up direction as Direct3D */ Fn<D_vp>("vkCmdSetViewport")(c.Handle, 0, 1, v); Fn<D_vp>("vkCmdSetScissor")(c.Handle, 0, 1, a.U32s(0, 0, w, h));
            }
        }
        public void EndRender(VkCmd c) { Fn<D_v>("vkCmdEndRendering")(c.Handle); }

        // ---- ray tracing ----------------------------------------------------------------------------
        private IntPtr Geometry(VkArena a, bool top, ulong data, uint maxVertex)
        {
            IntPtr g = a.Struct(96, 1000150006); VkArena.I(g, 16, top ? 2u : 0u); VkArena.I(g, 88, 1);
            if (top) { VkArena.I(g, 24, 1000150004); VkArena.L(g, 24 + 24, data); } else { VkArena.I(g, 24, 1000150005); VkArena.I(g, 24 + 16, Vk.F_RGB32F); VkArena.L(g, 24 + 24, data); VkArena.L(g, 24 + 32, 12); VkArena.I(g, 24 + 40, maxVertex, 1000165000); } return g;
        }
        private IntPtr BuildInfo(VkArena a, bool top, IntPtr geom, ulong dst, ulong scratch) { IntPtr b = a.Struct(80, 1000150000); VkArena.I(b, 16, top ? 0u : 1u, top ? 8u : 4u); VkArena.L(b, 40, dst); VkArena.I(b, 48, 1); VkArena.P(b, 56, geom); VkArena.L(b, 72, scratch); return b; }
        // data: buffer address of float3 vertices (bottom) or 64-byte instances (top). count: triangles or instances. scratch must be aligned to 256.
        public VkAs CreateAs(bool top, ulong data, uint count, out ulong scratchSize)
        {
            using (var a = new VkArena())
            {
                IntPtr g = Geometry(a, top, data, count * 3 - 1), b = BuildInfo(a, top, g, 0, 0), z = a.Struct(40, 1000150020); Fn<D_asSize>("vkGetAccelerationStructureBuildSizesKHR")(_dev, 1, b, new[] { count }, z); ulong size = unchecked((ulong)Marshal.ReadInt64(z, 16)); scratchSize = unchecked((ulong)Marshal.ReadInt64(z, 32)) + 256;
                var s = new VkAs { Storage = Buffer(size, Vk.B_AS | Vk.B_ADDRESS) }; IntPtr ci = a.Struct(64, 1000150017), di = a.Struct(24, 1000150002); VkArena.L(ci, 24, s.Storage.Handle); VkArena.L(ci, 40, size); VkArena.I(ci, 48, top ? 0u : 1u);
                Ck(Fn<D_make>("vkCreateAccelerationStructureKHR")(_dev, ci, IntPtr.Zero, out s.Handle), "vkCreateAccelerationStructureKHR"); VkArena.L(di, 16, s.Handle); s.Address = Fn<D_addr>("vkGetAccelerationStructureDeviceAddressKHR")(_dev, di); return s;
            }
        }
        public void BuildAs(VkCmd c, bool top, VkAs dst, ulong data, uint count, VkBuf scratch)
        {
            using (var a = new VkArena()) { IntPtr g = Geometry(a, top, data, count * 3 - 1), b = BuildInfo(a, top, g, dst.Handle, (scratch.Address + 255) & ~255UL), r = a.U32s(count, 0, 0, 0), pr = a.Mem(8); VkArena.P(pr, 0, r); Fn<D_asBuild>("vkCmdBuildAccelerationStructuresKHR")(c.Handle, 1, b, pr); }
        }
        // Writes one 64-byte instance: 3x4 row-major transform, id, mask 0xFF, bottom-level address.
        public static void Instance(IntPtr map, int index, float[] m34, uint id, ulong blas) { IntPtr p = IntPtr.Add(map, index * 64); Marshal.Copy(m34, 0, p, 12); VkArena.I(p, 48, id | 0xFF000000u, 0); VkArena.L(p, 56, blas); }

        // ---- window ---------------------------------------------------------------------------------
        public ulong Surface, Swapchain; public ulong[] SwapImages, SwapViews; public uint SwapW, SwapH, SwapFormat; public string PresentModeName = "";
        // Windows: module and window handle. Linux: xcb connection and window ID.
        public void CreateSwapchain(IntPtr hinst, IntPtr hwnd, uint w, uint h)
        {
            using (var a = new VkArena())
            {
                string make = Windows ? "vkCreateWin32SurfaceKHR" : "vkCreateXcbSurfaceKHR"; IntPtr s = a.Struct(40, Windows ? 1000009000u : 1000005000u); VkArena.P(s, 24, hinst); VkArena.P(s, 32, hwnd); Ck(Fn<D_make>(make)(_inst, s, IntPtr.Zero, out Surface), make); uint ok; Ck(Fn<D_surfSup>("vkGetPhysicalDeviceSurfaceSupportKHR")(_pd, Graphics.Family, Surface, out ok), "surface support"); if (ok == 0) throw new Exception("The graphics queue cannot present");
                IntPtr cap = a.Mem(56); Ck(Fn<D_iPUP>("vkGetPhysicalDeviceSurfaceCapabilitiesKHR")(_pd, Surface, cap), "surface capabilities"); uint min = unchecked((uint)Marshal.ReadInt32(cap, 0)), max = unchecked((uint)Marshal.ReadInt32(cap, 4)), cw = unchecked((uint)Marshal.ReadInt32(cap, 8)); SwapW = cw != uint.MaxValue ? cw : w; SwapH = cw != uint.MaxValue ? unchecked((uint)Marshal.ReadInt32(cap, 12)) : h;
                uint n = 0; Fn<D_surfList>("vkGetPhysicalDeviceSurfaceFormatsKHR")(_pd, Surface, ref n, IntPtr.Zero); IntPtr fm = a.Mem((int)n * 8); Fn<D_surfList>("vkGetPhysicalDeviceSurfaceFormatsKHR")(_pd, Surface, ref n, fm); uint cs = 0; SwapFormat = 0; for (int i = 0; i < n; i++) { uint f = unchecked((uint)Marshal.ReadInt32(fm, i * 8)); if ((f == Vk.F_RGBA8 || f == Vk.F_BGRA8) && SwapFormat == 0) { SwapFormat = f; cs = unchecked((uint)Marshal.ReadInt32(fm, i * 8 + 4)); } } if (SwapFormat == 0) throw new Exception("No 8-bit swapchain format");
                n = 0; Fn<D_surfList>("vkGetPhysicalDeviceSurfacePresentModesKHR")(_pd, Surface, ref n, IntPtr.Zero); IntPtr pm = a.Mem((int)n * 4); Fn<D_surfList>("vkGetPhysicalDeviceSurfacePresentModesKHR")(_pd, Surface, ref n, pm); uint mode = 2; for (int i = 0; i < n; i++) if (Marshal.ReadInt32(pm, i * 4) == 0) mode = 0; PresentModeName = mode == 0 ? "immediate (uncapped)" : "fifo (display rate)";
                uint count = Math.Max(3, min); if (max != 0) count = Math.Min(count, max); IntPtr c = a.Struct(104, 1000001000); VkArena.L(c, 24, Surface); VkArena.I(c, 32, count, SwapFormat, cs, SwapW, SwapH, 1, Vk.U_COLOR | Vk.U_COPY_DST); VkArena.I(c, 80, 1, 1, mode, 1); Ck(Fn<D_make>("vkCreateSwapchainKHR")(_dev, c, IntPtr.Zero, out Swapchain), "vkCreateSwapchainKHR");
                n = 0; Fn<D_scImg>("vkGetSwapchainImagesKHR")(_dev, Swapchain, ref n, null); SwapImages = new ulong[n]; Fn<D_scImg>("vkGetSwapchainImagesKHR")(_dev, Swapchain, ref n, SwapImages); SwapViews = new ulong[n]; for (int i = 0; i < n; i++) SwapViews[i] = View(SwapImages[i], SwapFormat, 1, 0, 1);
            }
        }
        public ulong Semaphore() { using (var a = new VkArena()) { ulong o; Ck(Fn<D_make>("vkCreateSemaphore")(_dev, a.Struct(24, 9), IntPtr.Zero, out o), "vkCreateSemaphore"); return o; } }
        // SUBOPTIMAL (positive result) is accepted.
        public bool Acquire(ulong semaphore, out uint index) { index = 0; if (Fail != 0) return false; int r = Fn<D_acq>("vkAcquireNextImageKHR")(_dev, Swapchain, 10000000000UL, semaphore, 0, out index); return Ok(r == 1000001003 ? 0 : r, "vkAcquireNextImageKHR"); }
        public bool Present(ulong waitSemaphore, uint index) { if (Fail != 0) return false; using (var a = new VkArena()) { IntPtr p = a.Struct(64, 1000001001); VkArena.I(p, 16, 1); VkArena.P(p, 24, a.U64s(waitSemaphore)); VkArena.I(p, 32, 1); VkArena.P(p, 40, a.U64s(Swapchain)); VkArena.P(p, 48, a.U32s(index)); int r; lock (Graphics) r = Fn<D_iPP>("vkQueuePresentKHR")(Graphics.Handle, p); return Ok(r == 1000001003 ? 0 : r, "vkQueuePresentKHR"); } }

        // GPU objects are left to process exit: after a hang, destroying them can block.
        public void Dispose() { if (Fail == 0 && _dev != IntPtr.Zero) Ok(Fn<D_iP>("vkDeviceWaitIdle")(_dev), "vkDeviceWaitIdle"); }
    }
}
