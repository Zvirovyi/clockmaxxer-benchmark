using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace Clockmaxxer
{
    // Memory blocks shared by several buffers, for the video memory test.
    public sealed partial class VkGpu
    {
        private const uint VramUsage = Vk.B_STORAGE | Vk.B_COPY_SRC | Vk.B_COPY_DST;
        private ulong VramCreate(VkArena a, ulong size) { IntPtr ci = a.Struct(56, 12); VkArena.L(ci, 24, size); VkArena.I(ci, 32, VramUsage); Share(a, ci, 36, 40, 48); ulong o; Ck(Fn<D_make>("vkCreateBuffer")(_dev, ci, IntPtr.Zero, out o), "vkCreateBuffer"); return o; }
        // One block of video memory with room for buffers of chunk bytes, back to back.
        public ulong VramBlock(ulong size, ulong chunk)
        {
            using (var a = new VkArena())
            {
                IntPtr rq = a.Mem(24); ulong b = VramCreate(a, chunk); Fn<D_req>("vkGetBufferMemoryRequirements")(_dev, b, rq); Fn<D_kill>("vkDestroyBuffer")(_dev, b, IntPtr.Zero);
                if (Marshal.ReadInt64(rq, 0) != (long)chunk || (long)chunk % Marshal.ReadInt64(rq, 8) != 0) throw new Exception("buffers cannot be packed into a memory block on this driver"); VkArena.L(rq, 0, size); return Allocate(a, rq, 1, 0, false);
            }
        }
        // A buffer inside a block. Free(VkBuf) destroys the buffer only, because Memory stays 0.
        public VkBuf VramBuffer(ulong block, ulong off, ulong size) { using (var a = new VkArena()) { var b = new VkBuf { Size = size, Handle = VramCreate(a, size) }; Ck(Fn<D_bind>("vkBindBufferMemory")(_dev, b.Handle, block, off), "vkBindBufferMemory"); return b; } }
        public void VramFree(ulong block, ulong size) { if (Fail != 0) return; Fn<D_kill>("vkFreeMemory")(_dev, block, IntPtr.Zero); DeviceMemoryAllocated -= size; }
        // Budget of the largest heap in system memory (the "non-local" budget in D3D12). 0 = none.
        public ulong VramSystemBudget()
        {
            using (var a = new VkArena()) { IntPtr p = a.Struct(536, 1000059006), b = a.Struct(272, 1000237000); VkArena.P(p, 8, b); Fn<D_vPP>("vkGetPhysicalDeviceMemoryProperties2")(_pd, p); ulong best = 0; for (int i = 0; i < Marshal.ReadInt32(p, 16 + 260); i++) if ((Marshal.ReadInt32(p, 16 + 264 + i * 16 + 8) & 1) == 0) best = Math.Max(best, unchecked((ulong)Marshal.ReadInt64(b, 16 + i * 8))); return best; }
        }
    }

    // Video memory pressure: fills up to 80% of the budget with 256 MB blocks (4 buffers of 64 MB each), keeps moving blocks out and back in,
    // streams up to 1 GB per cycle over the transfer queue and checks it on the compute queue.
    // Vulkan has no Evict/MakeResident. The closest real behaviour is used instead:
    //  - evict = copy the block's known 64 MB to system memory over the transfer queue, then really free the 256 MB block;
    //  - make resident = allocate a new block, poison it, copy the 64 MB back and verify them. The other 192 MB have no defined contents.
    //  - an aliasing barrier becomes a full memory barrier in its own compute submission after the buffer was recreated at the same offset.
    // Safety: at least 1 GB of the video memory budget and enough system memory always stay free. Memory is only freed when both queues are idle.
    public static class VkVram
    {
        private const ulong MB = 1UL << 20, GB = 1UL << 30, BlockSize = 256 * MB, ChunkSize = 64 * MB; private const int Chunks = 4, StreamBlocks = 16; private const double Target = 0.80; private const uint Touch = 0x5A5A5A5A, Words = 1u << 20;
        private sealed class Block { public ulong Mem; public VkBuf[] Buf = new VkBuf[Chunks]; public int Keep = -1; public uint Seed, Mask; public VkBuf Swap; } // Keep: the chunk with known contents, -1 = none

        // Free system memory. Windows: the "Available Bytes" counter, found by reflection because its assembly differs between .NET versions. Linux: /proc/meminfo.
        private static object _counter; private static MethodInfo _next; private static bool _tried; private static double _ramAt; private static ulong _ram;
        private static ulong FreeRam(VkHost h, bool now)
        {
            if (!now && h.Now < _ramAt) return _ram; ulong v = 0;
            try
            {
                if (File.Exists("/proc/meminfo")) { foreach (string l in File.ReadAllLines("/proc/meminfo")) if (l.StartsWith("MemAvailable:")) v = ulong.Parse(l.Substring(13).Replace("kB", "").Trim(), CultureInfo.InvariantCulture) * 1024; }
                else
                {
                    if (!_tried) { _tried = true; Type t = typeof(Process).Assembly.GetType("System.Diagnostics.PerformanceCounter", false) ?? Type.GetType("System.Diagnostics.PerformanceCounter, System.Diagnostics.PerformanceCounter", false); if (t != null) { _counter = Activator.CreateInstance(t, new object[] { "Memory", "Available Bytes" }); _next = t.GetMethod("NextValue"); } }
                    if (_next != null) v = (ulong)(float)_next.Invoke(_counter, null);
                }
            }
            catch (Exception) { _next = null; }
            if (v == 0) v = _ram != 0 ? _ram : 4 * GB; _ram = v; _ramAt = h.Now + 0.2; return v; // 4 GB when unknown, as in the original
        }

        private static void FillPattern(IntPtr dst, uint seed, int[] tmp) // 256 words at the start of every 16 KB: all 64 KB pages
        {
            for (int b = 0; b < 4096; b++)
            {
                uint first = (uint)(b * 4096); for (int i = 0; i < 256; i++) unchecked { uint x = ((first + (uint)i) * 747796405u + 2891336453u) ^ seed; x = ((x >> (int)((x >> 28) + 4u)) ^ x) * 277803737u; tmp[i] = (int)((x >> 22) ^ x); }
                Marshal.Copy(tmp, 0, IntPtr.Add(dst, b * 16384), 256);
            }
        }

        public static void Test(VkHost h)
        {
            VkGpu g = h.Gpu; ulong used, budget; g.Budget(out used, out budget); if (budget == 0) throw new Exception("VK_EXT_memory_budget is needed to keep 1 GB of video memory free");
            ulong ram = FreeRam(h, true), sys = g.VramSystemBudget(), goal = Math.Min((ulong)(budget * Target), budget > GB ? budget - GB : 0), room = goal > used ? goal - used : 0, ramCap = Math.Min(ram / 2, sys > GB ? sys - GB : 0);
            room = room > 128 * MB ? room - 128 * MB : 0; ramCap = ramCap > 512 * MB ? ramCap - 512 * MB : 0; // system side: upload buffer and up to 6 swap buffers of 64 MB
            int count = (int)Math.Min(48UL, Math.Min(room, ramCap) / BlockSize); string state = string.Format("video memory {0} of {1} MB used, {2} MB system memory free", used / MB, budget / MB, ram / MB);
            if (count < 2) { h.NotRun = "not enough safe headroom: " + state; return; }

            ulong sl = g.SetLayout(true, new VkBind(Vk.U, Vk.D_STORAGE_BUFFER), new VkBind(Vk.U + 1, Vk.D_STORAGE_BUFFER)), lay = g.Layout(16, Vk.SH_COMPUTE, sl); VkPipe verify = g.ComputePipe(h.Module("vram.CSVerify"), "CSVerify", lay);
            VkBuf up = g.Buffer(ChunkSize, Vk.B_COPY_SRC, 1), cnt = g.Buffer(256, Vk.B_STORAGE | Vk.B_COPY_SRC | Vk.B_COPY_DST), back = g.Buffer(256, Vk.B_COPY_DST, 2); VkCmd save = g.Cmd(g.Transfer), load = g.Cmd(g.Transfer), copy = g.Cmd(g.Transfer), alias = g.Cmd(g.Compute), look = g.Cmd(g.Compute);
            var blocks = new List<Block>(); var swaps = new Stack<VkBuf>(); var tmp = new int[256]; int live = 0; long evicts = 0, allocs = 0, remade = 0, streamed = 0, paged = 0, cycles = 0; ulong budgetNow; g.Budget(out used, out budgetNow); ulong baseUsed = used;

            Func<VkQ, VkWait[]> after = q => new[] { new VkWait(q, q.Value, Vk.S_ALL) };
            Func<string, bool> idle = what => g.Wait(g.Transfer, g.Transfer.Value, what) && g.Wait(g.Compute, g.Compute.Value, what);
            // The larger of the reported use and our own count, in case the report lags behind.
            Func<ulong> freeLocal = () => { ulong u, b; g.Budget(out u, out b); u = Math.Max(u, baseUsed + (ulong)live * BlockSize); return b > u ? b - u : 0; };
            Func<Block, bool> make = b => // false = out of memory, not an error
            {
                try { b.Mem = g.VramBlock(BlockSize, ChunkSize); } catch (VkException e) { if (e.Result == -1 || e.Result == -2) return false; throw; }
                live++; for (int i = 0; i < Chunks; i++) b.Buf[i] = g.VramBuffer(b.Mem, (ulong)i * ChunkSize, ChunkSize); return true;
            };
            Func<List<Block>, bool> evict = l =>
            {
                var keep = new List<Block>(); foreach (Block b in l) if (b.Keep >= 0 && swaps.Count > 0) { b.Swap = swaps.Pop(); keep.Add(b); } else b.Keep = -1;
                if (keep.Count > 0) { if (!g.Begin(save)) return false; g.FullBarrier(save); foreach (Block b in keep) g.Copy(save, b.Buf[b.Keep], 0, b.Swap, 0, ChunkSize); if (g.Submit(g.Transfer, save, "copy to system memory", after(g.Compute)) == 0) return false; paged += keep.Count; }
                if (!idle("evict")) return false; // nothing may use the blocks any more
                foreach (Block b in l) { for (int i = 0; i < Chunks; i++) { g.Free(b.Buf[i]); b.Buf[i] = null; } g.VramFree(b.Mem, BlockSize); b.Mem = 0; live--; evicts++; } return true;
            };
            // Checks and touches the known chunk of each block, then waits and reads the counters.
            Func<List<Block>, string, bool> prove = (l, what) =>
            {
                Marshal.WriteInt64(back.Map, 0, 0); if (!g.Begin(look)) return false; g.FullBarrier(look); g.Fill(look, cnt, 0, 16, 0); g.Barrier(look, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE); g.Bind(look, verify);
                foreach (Block b in l) { g.Push(look, verify, 0, new VkGpu.Writes().Buf(Vk.U, b.Buf[b.Keep]).Buf(Vk.U + 1, cnt)); g.Constants(look, verify, b.Seed, (uint)(ChunkSize / 4), b.Mask, 0); g.Dispatch(look, 1024); g.Barrier(look, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_COMPUTE, Vk.A_SHADER_READ | Vk.A_SHADER_WRITE); b.Mask ^= Touch; }
                g.Barrier(look, Vk.S_COMPUTE, Vk.A_SHADER_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ); g.Copy(look, cnt, 0, back, 0, 16); g.Barrier(look, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_HOST, Vk.A_HOST_READ);
                if (g.Submit(g.Compute, look, what, after(g.Transfer)) == 0 || !idle(what)) return false;
                uint wrong = unchecked((uint)Marshal.ReadInt32(back.Map, 0)), seen = unchecked((uint)Marshal.ReadInt32(back.Map, 4)), expect = (uint)l.Count * Words; if (seen != expect) wrong = expect; h.Result(wrong, what); if (wrong != 0) foreach (Block b in l) b.Keep = -1; return true; // count bad data once
            };

            h.Phase = "Allocate";
            for (int i = 0; i < count && h.Alive(); i++) { if (freeLocal() < GB + BlockSize || FreeRam(h, true) < 2 * GB) break; var b = new Block(); if (!make(b)) break; blocks.Add(b); }
            if (g.Fail != 0) return; if (blocks.Count < 2) { h.NotRun = "allocation stopped early to keep 1 GB free: " + state; return; }
            int away = Math.Max(1, Math.Min(4, blocks.Count / 4)), batch = Math.Min(2, Math.Max(1, blocks.Count / 6)); for (int i = 0; i < away + batch; i++) swaps.Push(g.Buffer(ChunkSize, Vk.B_COPY_SRC | Vk.B_COPY_DST, 2));
            // Give every block known contents, so the first ones moved out can be checked too.
            FillPattern(up.Map, 0x60000000, tmp); for (int i = 0; i < blocks.Count; i += 4) { if (!h.Alive() || !g.Begin(copy)) return; g.FullBarrier(copy); for (int k = i; k < Math.Min(blocks.Count, i + 4); k++) { g.Copy(copy, up, 0, blocks[k].Buf[0], 0, ChunkSize); blocks[k].Keep = 0; blocks[k].Seed = 0x60000000; } if (g.Submit(g.Transfer, copy, "first fill") == 0 || !idle("first fill")) return; }
            if (!evict(blocks.GetRange(blocks.Count - away, away))) return; int planned = blocks.Count;
            h.Note(string.Format("Video memory : {0} blocks of 256 MB, {1} of them moved out at a time; at the start {2}", planned, away, state));

            h.StartClock(); h.Phase = "Stream"; int rot = 0, most = live;
            while (h.Alive())
            {
                // 1) Safety: move blocks out until 1 GB of video memory (and 1 GB of system memory) is free again.
                for (int i = 0; i < blocks.Count && (freeLocal() < GB || FreeRam(h, i > 0) < GB); i++) if (blocks[i].Mem != 0 && !evict(new List<Block> { blocks[i] })) return;

                // 2) Move 1-2 blocks out and 1-2 back in. After step 1 had to act, only move in until the planned number is back.
                var goOut = new List<Block>(); var goIn = new List<Block>(); bool behind = blocks.Count - live > away;
                for (int k = 0; k < blocks.Count; k++) { Block b = blocks[(rot + k) % blocks.Count]; if (b.Mem != 0) { if (!behind && goOut.Count < batch) goOut.Add(b); } else if (goIn.Count < batch) goIn.Add(b); }
                rot = (rot + 1) % blocks.Count; if (goOut.Count > 0 && !evict(goOut)) return;
                Block active = null; var got = new List<Block>(); foreach (Block b in goIn) { if (freeLocal() < GB + BlockSize || FreeRam(h, false) < 1536 * MB || !make(b)) break; allocs++; active = b; if (b.Swap != null) got.Add(b); } most = Math.Max(most, live);
                if (got.Count > 0)
                {
                    if (!g.Begin(load)) return; g.FullBarrier(load); foreach (Block b in got) g.Fill(load, b.Buf[b.Keep], 0, ChunkSize, 0xBAD0BEEF); g.Barrier(load, Vk.S_TRANSFER, Vk.A_COPY_WRITE, Vk.S_TRANSFER, Vk.A_COPY_READ | Vk.A_COPY_WRITE); // the driver may hand back the same memory with the old data in it
                    foreach (Block b in got) g.Copy(load, b.Swap, 0, b.Buf[b.Keep], 0, ChunkSize); if (g.Submit(g.Transfer, load, "copy from system memory", after(g.Compute)) == 0 || !prove(got, "data moved out and back")) return; foreach (Block b in got) { swaps.Push(b.Swap); b.Swap = null; }
                }
                if (active == null) foreach (Block b in blocks) if (b.Mem != 0) { active = b; break; }
                if (active == null) { Thread.Sleep(25); continue; }

                // 3) Every 4th cycle: destroy a buffer and create a new one at the same place in the block.
                int chunk = (int)(cycles % Chunks);
                if ((cycles & 3) == 0)
                {
                    if (!idle("recreate buffer")) return; g.Free(active.Buf[chunk]); active.Buf[chunk] = g.VramBuffer(active.Mem, (ulong)chunk * ChunkSize, ChunkSize); remade++;
                    if (!g.Begin(alias)) return; g.FullBarrier(alias); if (g.Submit(g.Compute, alias, "aliasing barrier", after(g.Transfer)) == 0) return;
                }

                // 4) Stream 64 MB to each of up to 16 blocks on the transfer queue, then check and touch every 64 KB page on the compute queue.
                uint seed = unchecked(0x70000000u + (uint)cycles * 977u); FillPattern(up.Map, seed, tmp); if (!g.Begin(copy)) return; g.FullBarrier(copy);
                // Freeing and allocating blocks costs far more here than Evict in D3D12, so each cycle streams to several blocks to keep the bus busy.
                var into = new List<Block> { active }; for (int k = 0; k < blocks.Count && into.Count < StreamBlocks; k++) { Block b = blocks[(rot + batch + k) % blocks.Count]; if (b.Mem != 0 && b != active) into.Add(b); }
                foreach (Block b in into) { g.Copy(copy, up, 0, b.Buf[chunk], 0, ChunkSize); b.Keep = chunk; b.Seed = seed; b.Mask = 0; }
                if (g.Submit(g.Transfer, copy, "stream", after(g.Compute)) == 0 || !prove(into, "streamed data")) return;
                streamed += into.Count; cycles++; h.Frame();
            }
            if (g.Fail != 0 || !idle("end")) return; foreach (Block b in blocks) if (b.Mem != 0) { for (int i = 0; i < Chunks; i++) g.Free(b.Buf[i]); g.VramFree(b.Mem, BlockSize); b.Mem = 0; }
            h.Note(string.Format("Streaming    : {0} cycles{1}, {2:F1} GB streamed, {3} blocks freed, {4} allocated again, {5} chunks saved to system memory, {6} buffers recreated, at most {7} MB held", cycles, cycles == 0 ? " (NOTHING WAS TESTED)" : "", streamed * 64 / 1024.0, evicts, allocs, paged, remade, (ulong)most * 256));
        }
    }
}
