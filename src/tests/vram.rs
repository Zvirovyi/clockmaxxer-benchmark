//! Video memory pressure: fills up to 80% of the budget with 256 MB blocks (4 buffers of 64 MB each), keeps moving blocks out
//! and back in, streams up to 1 GB per cycle over the transfer queue and checks it on the compute queue.
//!
//! Vulkan has no call to evict memory. The closest real behaviour is used instead:
//!  - evict = copy the block's known 64 MB to system memory over the transfer queue, then really free the 256 MB block;
//!  - bring back = allocate a new block, poison it, copy the 64 MB back and verify them. The other 192 MB have no defined contents.
//!
//! Safety: at least 1 GB of the video memory budget and enough system memory always stay free. Memory is only freed when both
//! queues are idle.
use crate::error::{Error, Result};
use crate::gpu::*;
use crate::host::Host;
use crate::platform::free_ram;
use std::thread::sleep;
use std::time::Duration;

const GB: u64 = 1 << 30;
const BLOCK: u64 = 256 * MB;
const CHUNK: u64 = 64 * MB;
const CHUNKS: usize = 4;
const STREAM_BLOCKS: usize = 16;
const TARGET: f64 = 0.80;
const TOUCH: u32 = 0x5A5A5A5A;
/// Values checked per chunk.
const WORDS: u32 = 1 << 20;

#[derive(Default)]
struct Block {
    /// None = moved out.
    memory: Option<(vk::DeviceMemory, [Buf; CHUNKS])>,
    /// The chunk with known contents.
    keep: Option<usize>,
    seed: u32,
    mask: u32,
    swap: Option<Buf>,
}
impl Block {
    fn chunk(&self, i: usize) -> &Buf {
        &self.memory.as_ref().expect("block is in video memory").1[i]
    }
    fn kept(&self) -> &Buf {
        self.chunk(self.keep.expect("known contents"))
    }
}

#[derive(Default)]
struct Count {
    cycles: u64,
    streamed: u64,
    evicted: u64,
    allocated: u64,
    paged: u64,
    remade: u64,
    most: usize,
}

struct Pressure {
    h: &'static Host,
    g: &'static Gpu,
    verify: Pipe,
    up: Buf,
    count: Buf,
    back: Buf,
    save: Cmd,
    load: Cmd,
    copy: Cmd,
    alias: Cmd,
    look: Cmd,
    blocks: Vec<Block>,
    swaps: Vec<Buf>,
    base_used: u64,
    ram: (f64, u64), // when to read it again, last value
    n: Count,
}

/// 256 words at the start of every 16 KB: reaches all 64 KB pages.
fn fill_pattern(to: &Buf, seed: u32) {
    for b in 0..4096u32 {
        let words: [u32; 256] = std::array::from_fn(|i| {
            let x = (b * 4096 + i as u32).wrapping_mul(747796405).wrapping_add(2891336453) ^ seed;
            let x = ((x >> ((x >> 28) + 4)) ^ x).wrapping_mul(277803737);
            (x >> 22) ^ x
        });
        to.write(b as usize * 16384, &words);
    }
}

impl Pressure {
    fn free_ram(&mut self, now: bool) -> u64 {
        let t = self.h.now();
        if now || t >= self.ram.0 {
            // 4 GB when unknown
            let last = if self.ram.1 != 0 { self.ram.1 } else { 4 * GB };
            self.ram = (t + 0.2, free_ram().unwrap_or(last));
        }
        self.ram.1
    }
    fn live(&self) -> usize {
        self.blocks.iter().filter(|b| b.memory.is_some()).count()
    }
    /// Goes by the larger of the reported use and our own count, in case the report lags behind.
    fn free_local(&self) -> u64 {
        let (used, budget) = self.g.budget();
        budget.saturating_sub(used.max(self.base_used + self.live() as u64 * BLOCK))
    }
    /// Everything submitted to the queue so far.
    fn after(&self, q: Q) -> [(Q, u64); 1] {
        [(q, self.g.value(q))]
    }
    fn idle(&self, what: &str) -> Result {
        let g = self.g;
        g.wait(g.transfer, g.value(g.transfer), what)?;
        g.wait(g.compute, g.value(g.compute), what)
    }

    /// False = out of memory, which is not an error here.
    fn make(&mut self, i: usize) -> Result<bool> {
        let memory = match self.g.vram_block(BLOCK, CHUNK) {
            Ok(m) => m,
            Err(Error::Vk(vk::Result::ERROR_OUT_OF_DEVICE_MEMORY | vk::Result::ERROR_OUT_OF_HOST_MEMORY, _)) => {
                return Ok(false);
            }
            Err(e) => return Err(e),
        };
        let buf = |k: u64| self.g.vram_buffer(memory, k * CHUNK, CHUNK);
        let bufs = [buf(0)?, buf(1)?, buf(2)?, buf(3)?];
        self.blocks[i].memory = Some((memory, bufs));
        Ok(true)
    }
    fn release(&mut self, i: usize) {
        if let Some((memory, bufs)) = self.blocks[i].memory.take() {
            bufs.into_iter().for_each(|b| self.g.free_buffer(b));
            self.g.vram_free(memory);
        }
    }
    fn evict(&mut self, list: &[usize]) -> Result {
        let mut kept = Vec::new();
        for &i in list {
            let b = &mut self.blocks[i];
            if b.keep.is_some() && !self.swaps.is_empty() {
                b.swap = self.swaps.pop();
                kept.push(i);
            } else {
                b.keep = None;
            }
        }
        if !kept.is_empty() {
            let c = self.save;
            c.begin()?;
            c.full_barrier();
            for &i in &kept {
                let b = &self.blocks[i];
                c.copy(b.kept(), 0, &b.swap.expect("swap buffer"), 0, CHUNK);
            }
            c.submit("copy to system memory", &self.after(self.g.compute))?;
            self.n.paged += kept.len() as u64;
        }
        self.idle("evict")?; // nothing may use the blocks any more
        list.iter().for_each(|&i| self.release(i));
        self.n.evicted += list.len() as u64;
        Ok(())
    }
    /// Checks and touches the known chunk of each block, then waits and reads the counters.
    fn prove(&mut self, list: &[usize], what: &str) -> Result {
        self.back.write(0, &[0u32; 2]);
        let c = self.look;
        c.begin()?;
        c.full_barrier();
        c.fill(&self.count, 0, 16, 0);
        c.barrier(COPY_WRITE, CS_RW);
        for &i in list {
            let b = &mut self.blocks[i];
            let w = Writes::new().buf(U0, b.kept()).buf(U0 + 1, &self.count);
            c.run(&self.verify, &w, &[b.seed, (CHUNK / 4) as u32, b.mask, 0], 1024, 1);
            c.compute_barrier();
            b.mask ^= TOUCH;
        }
        c.barrier(CS_WRITE, COPY_READ);
        c.copy(&self.count, 0, &self.back, 0, 16);
        c.host_barrier();
        c.submit(what, &self.after(self.g.transfer))?;
        self.idle(what)?;
        let expect = list.len() as u32 * WORDS;
        let wrong = if self.back.u32(1) != expect { expect } else { self.back.u32(0) };
        self.h.result(wrong.into(), what);
        if wrong != 0 {
            list.iter().for_each(|&i| self.blocks[i].keep = None); // count bad data once
        }
        Ok(())
    }

    /// Fills video memory and gives every block known contents, so the first ones moved out can be checked too.
    /// Returns how many blocks stay out and how many move per cycle, or None if there is too little room.
    fn allocate(&mut self, count: usize) -> Result<Option<(usize, usize)>> {
        while self.blocks.len() < count && self.h.alive() {
            if self.free_local() < GB + BLOCK || self.free_ram(true) < 2 * GB {
                break;
            }
            self.blocks.push(Block::default());
            if !self.make(self.blocks.len() - 1)? {
                self.blocks.pop();
                break;
            }
        }
        let n = self.blocks.len();
        if n < 2 {
            return Ok(None);
        }
        let (away, batch) = ((n / 4).clamp(1, 4), (n / 6).clamp(1, 2));
        for _ in 0..away + batch {
            self.swaps.push(self.g.buffer(CHUNK, BU::TRANSFER_SRC | BU::TRANSFER_DST, Mem::Readback)?);
        }
        const SEED: u32 = 0x60000000;
        fill_pattern(&self.up, SEED);
        for group in self.blocks.chunks_mut(4) {
            self.h.check_alive()?;
            self.copy.begin()?;
            self.copy.full_barrier();
            for b in group {
                self.copy.copy(&self.up, 0, b.chunk(0), 0, CHUNK);
                (b.keep, b.seed) = (Some(0), SEED);
            }
            self.copy.submit_and_wait("first fill", &[])?;
        }
        self.evict(&(n - away..n).collect::<Vec<_>>())?;
        Ok(Some((away, batch)))
    }

    fn cycle(&mut self, rot: usize, away: usize, batch: usize) -> Result {
        let (g, n) = (self.g, self.blocks.len());
        // 1) Safety: move blocks out until 1 GB of video memory (and 1 GB of system memory) is free again.
        for i in 0..n {
            if self.free_local() >= GB && self.free_ram(i > 0) >= GB {
                break;
            }
            if self.blocks[i].memory.is_some() {
                self.evict(&[i])?;
            }
        }

        // 2) Move 1-2 blocks out and 1-2 back in. After step 1 had to act, only move in until the planned number is back.
        let behind = n - self.live() > away;
        let turn: Vec<usize> = (0..n).map(|k| (rot + k) % n).collect();
        let (inside, outside): (Vec<_>, Vec<_>) = turn.iter().partition(|&&i| self.blocks[i].memory.is_some());
        let go_out: Vec<usize> = inside.into_iter().take(if behind { 0 } else { batch }).collect();
        let go_in: Vec<usize> = outside.into_iter().take(batch).collect();
        let rot = (rot + 1) % n;
        if !go_out.is_empty() {
            self.evict(&go_out)?;
        }
        let (mut active, mut got) = (None, Vec::new());
        for i in go_in {
            if self.free_local() < GB + BLOCK || self.free_ram(false) < 1536 * MB || !self.make(i)? {
                break;
            }
            self.n.allocated += 1;
            active = Some(i);
            if self.blocks[i].swap.is_some() {
                got.push(i);
            }
        }
        self.n.most = self.n.most.max(self.live());
        if !got.is_empty() {
            let c = self.load;
            c.begin()?;
            c.full_barrier();
            // The driver may hand back the same memory with the old data in it.
            got.iter().for_each(|&i| c.fill(self.blocks[i].kept(), 0, CHUNK, 0xBAD0BEEF));
            c.barrier(COPY_WRITE, COPY_RW);
            for &i in &got {
                let b = &self.blocks[i];
                c.copy(&b.swap.expect("swap buffer"), 0, b.kept(), 0, CHUNK);
            }
            c.submit("copy from system memory", &self.after(g.compute))?;
            self.prove(&got, "data moved out and back")?;
            for &i in &got {
                self.swaps.extend(self.blocks[i].swap.take());
            }
        }
        let Some(active) = active.or_else(|| self.blocks.iter().position(|b| b.memory.is_some())) else {
            sleep(Duration::from_millis(25));
            return Ok(());
        };

        // 3) Every 4th cycle: destroy a buffer and create a new one at the same place in the block. Instead of an aliasing
        //    barrier, a full memory barrier in a submission of its own.
        let chunk = self.n.cycles as usize % CHUNKS;
        if self.n.cycles.is_multiple_of(4) {
            self.idle("recreate buffer")?;
            let (memory, bufs) = self.blocks[active].memory.as_mut().expect("active block");
            g.free_buffer(bufs[chunk]);
            bufs[chunk] = g.vram_buffer(*memory, chunk as u64 * CHUNK, CHUNK)?;
            self.n.remade += 1;
            self.alias.begin()?;
            self.alias.full_barrier();
            self.alias.submit("aliasing barrier", &self.after(g.transfer))?;
        }

        // 4) Stream 64 MB to each of up to 16 blocks on the transfer queue, then check and touch every 64 KB page on the
        //    compute queue. Several blocks, to keep the bus busy: freeing and allocating them costs a lot here.
        let seed = 0x70000000u32.wrapping_add((self.n.cycles as u32).wrapping_mul(977));
        fill_pattern(&self.up, seed);
        let mut into = vec![active];
        into.extend(
            (0..n)
                .map(|k| (rot + batch + k) % n)
                .filter(|&i| i != active && self.blocks[i].memory.is_some())
                .take(STREAM_BLOCKS - 1),
        );
        let c = self.copy;
        c.begin()?;
        c.full_barrier();
        for &i in &into {
            let b = &mut self.blocks[i];
            c.copy(&self.up, 0, b.chunk(chunk), 0, CHUNK);
            (b.keep, b.seed, b.mask) = (Some(chunk), seed, 0);
        }
        c.submit("stream", &self.after(g.compute))?;
        self.prove(&into, "streamed data")?;
        self.n.streamed += into.len() as u64;
        self.n.cycles += 1;
        self.h.frame("");
        Ok(())
    }
}

pub fn run(h: &'static Host) -> Result {
    let g = &h.gpu;
    h.wait_for_others(); // they need room for their own setup, and the memory they take must be known here
    let (used, budget) = g.budget();
    if budget == 0 {
        return Err("VK_EXT_memory_budget is needed to keep 1 GB of video memory free".into());
    }
    let ram = free_ram().unwrap_or(4 * GB);
    let goal = ((budget as f64 * TARGET) as u64).min(budget.saturating_sub(GB));
    // System side: upload buffer and up to 6 swap buffers of 64 MB
    let room = goal.saturating_sub(used + 128 * MB);
    let ram_room = (ram / 2).min(g.system_budget().saturating_sub(GB)).saturating_sub(512 * MB);
    let count = (room.min(ram_room) / BLOCK).min(48) as usize;
    let state = format!(
        "video memory {} of {} MB used, {} MB system memory free",
        used / MB,
        budget / MB,
        ram / MB
    );
    if count < 2 {
        h.not_run(format!("not enough safe headroom: {state}"));
        return Ok(());
    }

    let binds = [Bind(U0, D::STORAGE_BUFFER, 1), Bind(U0 + 1, D::STORAGE_BUFFER, 1)];
    let lay = g.layout(16, SH::COMPUTE, &[g.set_layout(true, &binds)?])?;
    let (st, src, dst) = (BU::STORAGE_BUFFER, BU::TRANSFER_SRC, BU::TRANSFER_DST);
    let mut p = Pressure {
        h,
        g,
        verify: g.compute_pipe("vram.CSVerify", lay, SH::COMPUTE)?,
        up: g.buffer(CHUNK, src, Mem::Upload)?,
        count: g.buffer(256, st | src | dst, Mem::Gpu)?,
        back: g.buffer(256, dst, Mem::Readback)?,
        save: g.cmd(g.transfer)?,
        load: g.cmd(g.transfer)?,
        copy: g.cmd(g.transfer)?,
        alias: g.cmd(g.compute)?,
        look: g.cmd(g.compute)?,
        blocks: Vec::new(),
        swaps: Vec::new(),
        base_used: g.budget().0,
        ram: (0.0, ram),
        n: Count::default(),
    };
    h.set_phase("Allocate");
    let Some((away, batch)) = p.allocate(count)? else {
        h.not_run(format!("allocation stopped early to keep 1 GB free: {state}"));
        return Ok(());
    };
    h.note(format!(
        "Video memory : {} blocks of 256 MB, {away} of them moved out at a time; at the start {state}",
        p.blocks.len()
    ));

    h.start_clock();
    h.set_phase("Stream");
    p.n.most = p.live();
    let mut rot = 0;
    while h.alive() {
        p.cycle(rot, away, batch)?;
        rot = (rot + 1) % p.blocks.len();
    }
    p.idle("end")?;
    (0..p.blocks.len()).for_each(|i| p.release(i));
    let n = &p.n;
    h.note(format!(
        "Streaming    : {} cycles{}, {:.1} GB streamed, {} blocks freed, {} allocated again, {} chunks saved to system \
         memory, {} buffers recreated, at most {} MB held",
        n.cycles,
        if n.cycles == 0 { " (NOTHING WAS TESTED)" } else { "" },
        n.streamed as f64 * 64.0 / 1024.0,
        n.evicted,
        n.allocated,
        n.paged,
        n.remade,
        n.most * 256
    ));
    Ok(())
}
