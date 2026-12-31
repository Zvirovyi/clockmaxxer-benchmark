//! Ray tracing, math, group-shared atomics, blended quads and copies overlap on three queues, in bursts between light high-clock
//! frames. Every heavy frame outside the heat soak also repeats fixed work and checks it. `game` adds a second thread that
//! compiles shaders and allocates, fills and frees video memory, like a match being loaded.
use crate::error::{Error, Result};
use crate::gpu::*;
use crate::host::{Host, join_for};
use crate::rng::Random;
use crate::scene::Scene;
use crate::shaders;
use std::collections::VecDeque;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering::Relaxed};
use std::sync::{Arc, Mutex};
use std::thread::{self, sleep};
use std::time::{Duration, Instant};

const SLOTS: usize = 3;
/// The scene has one top-level structure per frame slot, plus a fixed one that is used only for the checks.
const STATIC: usize = SLOTS;
const DRAW_W: u32 = 1280;
const DRAW_H: u32 = 720;
const HASH_N: u32 = 8192;
const HASH_ITERATIONS: u32 = 48;
const COPY_BYTES: u64 = 256 * MB;
const CHUNK: u64 = 4 * MB;
const REGION: u64 = 16 * MB;
const BURST_BYTES: u64 = 64 * MB;
// Check buffer, in uints: [reference][slot 0][slot 1][slot 2][counters].
// Each block = RT + FP16 + LDS, 64K uints each; LDS fills only 16K.
const SECTION: u32 = 65536;
const BLOCK: u32 = SECTION * 3;
const WRITTEN: u32 = SECTION * 2 + 16384;
const COUNTERS: u32 = BLOCK * (1 + SLOTS as u32);
const COPY_COUNTER: u32 = 3;
// Readback buffer, in uints
const BACK_HASH: u32 = 64;
const BACK_REF: u32 = BACK_HASH + HASH_N;

/// What the checks counted: wrong RT, FP16, LDS and copied values; values compared in the checks and in the copy.
struct Counters {
    wrong: [u32; 4],
    compared: u32,
    copied: u32,
}

#[derive(Default)]
struct Burst {
    on: AtomicBool,
    stop: AtomicBool,
    error: Mutex<Option<String>>,
    shaders: AtomicU64,
    buffers: AtomicU64,
    refused: AtomicU64,
}

/// One dispatch of the shared shader interface.
struct Pass<'a> {
    pipe: &'a Pipe,
    tlas: Option<&'a Accel>,
    src: Option<&'a Buf>,
    dst: &'a Buf,
    part: (u64, u64),
    groups: u32,
    /// iterations, seed, mask, mode
    constants: [u32; 4],
}
impl Pass<'_> {
    fn run(self, c: &Cmd) {
        let mut w = Writes::new().part(U0, self.dst, self.part.0, self.part.1);
        if let Some(t) = self.tlas {
            w = w.accel(T0, t);
        }
        if let Some(s) = self.src {
            w = w.buf(T0 + 1, s);
        }
        c.run(self.pipe, &w, &self.constants, self.groups, 1);
    }
}

struct Pipes {
    rays: Pipe,
    fp16: Pipe,
    lds: Pipe,
    scalar: Pipe,
    hash: Pipe,
    poison: Pipe,
    compare: Pipe,
    fill: Pipe,
    copy_check: Pipe,
    quads: Pipe,
}
#[derive(Clone, Copy)]
struct Slot {
    build: Cmd,
    draw: Cmd,
    async_cmd: Cmd,
    copy: Cmd,
    acquired: vk::Semaphore,
    // newest submissions
    v_gfx: u64,
    v_async: u64,
    v_copy: u64,
}

struct Engine {
    h: &'static Host,
    g: &'static Gpu,
    p: Pipes,
    scene: Scene,
    load: Buf,
    src: Buf,
    dst: Buf,
    hash_buf: Buf,
    check: Buf,
    back: Buf,
    slots: [Slot; SLOTS],
    misc: Cmd,
    presented: Vec<vk::Semaphore>,
    seen: Vec<bool>,
    // Newest submission of the main thread on each queue
    last_gfx: u64,
    last_async: u64,
    last_copy: u64,
    /// Compute submission that wrote the copy source
    filled: u64,
    /// Compute submission that last read the copy target
    dst_read: u64,
    slot: usize,
    scale: f64,
    seed: u32,
    hash_seed: u32,
    verified: u32,
    hash_seeds: Vec<u32>,
    frames: u64,
    heavy: u64,
    checks: u64,
    inject: bool,
    injected: bool,
    burst: Arc<Burst>,
}

/// What `CSHash` computes for value `i`.
fn expected_hash(i: u32, seeds: &[u32]) -> u32 {
    seeds.iter().fold(0, |sum, &seed| {
        let mut a = i.wrapping_mul(747796405).wrapping_add(2891336453) ^ seed;
        let mut b = i.wrapping_mul(2654435761) ^ seed.wrapping_mul(374761393);
        for _ in 0..HASH_ITERATIONS {
            a = ((a >> ((a >> 28) + 4)) ^ a).wrapping_mul(277803737);
            a ^= a >> 22;
            b ^= b << 13;
            b ^= b >> 17;
            b = (b << 5) ^ b ^ a;
        }
        sum ^ a ^ b
    })
}

impl Engine {
    fn new(h: &'static Host) -> Result<Engine> {
        let g = &h.gpu;
        if !g.ray_tracing() {
            return Err("This test needs a GPU with ray tracing (VK_KHR_ray_query)".into());
        }
        let binds = [
            Bind(U0, D::STORAGE_BUFFER, 1),
            Bind(T0, D::ACCELERATION_STRUCTURE_KHR, 1),
            Bind(T0 + 1, D::STORAGE_BUFFER, 1),
        ];
        let lay = g.layout(16, SH::ALL, &[g.set_layout(true, &binds)?])?;
        let cs = |n: &str| g.compute_pipe(&format!("quickgame.{n}"), lay, SH::ALL);
        let quads = Gfx {
            vertex: "quickgame.VSMain",
            fragment: "quickgame.PSMain",
            colors: &[g.swap().format],
            blend: Blend::Additive,
            ..Default::default()
        };
        let p = Pipes {
            rays: cs("CSRays")?,
            fp16: cs("CSFp16")?,
            lds: cs("CSLds")?,
            scalar: cs("CSScalar")?,
            hash: cs("CSHash")?,
            poison: cs("CSPoison")?,
            compare: cs("CSCompare")?,
            fill: cs("CSFill")?,
            copy_check: cs("CSCopyCheck")?,
            quads: g.graphics_pipe(&quads, lay, SH::ALL)?,
        };
        let (st, src, dst) = (BU::STORAGE_BUFFER, BU::TRANSFER_SRC, BU::TRANSFER_DST);
        let slot = || -> Result<Slot> {
            Ok(Slot {
                build: g.cmd(g.graphics)?,
                draw: g.cmd(g.graphics)?,
                async_cmd: g.cmd(g.compute)?,
                copy: g.cmd(g.transfer)?,
                acquired: g.semaphore()?,
                v_gfx: 0,
                v_async: 0,
                v_copy: 0,
            })
        };
        let images = g.swap().images.len();
        Ok(Engine {
            h,
            g,
            p,
            scene: Scene::new(g, SLOTS + 1)?,
            load: g.buffer(REGION * 4 * SLOTS as u64, st, Mem::Gpu)?,
            src: g.buffer(COPY_BYTES, st | src, Mem::Gpu)?,
            dst: g.buffer(COPY_BYTES, st | dst, Mem::Gpu)?,
            hash_buf: g.buffer(HASH_N as u64 * 4, st | src, Mem::Gpu)?,
            check: g.buffer((COUNTERS + 65536) as u64 * 4, st | src | dst, Mem::Gpu)?,
            back: g.buffer((BACK_REF + SECTION) as u64 * 4, dst, Mem::Readback)?,
            slots: [slot()?, slot()?, slot()?],
            misc: g.cmd(g.compute)?,
            presented: g.semaphores(images)?,
            seen: vec![false; images],
            last_gfx: 0,
            last_async: 0,
            last_copy: 0,
            filled: 0,
            dst_read: 0,
            slot: 0,
            scale: 0.1,
            seed: 1,
            hash_seed: 0x0AA09070,
            verified: 0,
            hash_seeds: Vec::new(),
            frames: 0,
            heavy: 0,
            checks: 0,
            inject: std::env::var("CLOCKMAXXER_INJECT_FAULT").is_ok_and(|v| v == "1"),
            injected: false,
            burst: Arc::default(),
        })
    }

    // ---- recording helpers ----------------------------------------------------------------------

    /// Fixed-input work whose output must be bit-identical every time. Block 0 = reference.
    fn record_checks(&self, c: &Cmd, block: u32) {
        let (at, sec) = ((block * BLOCK) as u64 * 4, SECTION as u64 * 4);
        let pass = |pipe, tlas, part, groups, iterations, seed| {
            let constants = [iterations, seed, 16383, 0];
            Pass { pipe, tlas, src: None, dst: &self.check, part: (at + part * sec, sec), groups, constants }.run(c)
        };
        pass(&self.p.rays, Some(&self.scene.tops[STATIC].accel), 0, 512, 4, 777);
        pass(&self.p.fp16, None, 1, 512, 96, 778);
        pass(&self.p.lds, None, 2, 256, 32, 779);
    }
    /// Overwrites the old (correct) results first, so work that silently did not run is caught too.
    fn record_verified_checks(&mut self, c: &Cmd, block: u32, skip: bool) {
        let whole = |pipe, constants| {
            let (tlas, src, part) = (None, None, (0, 0));
            Pass { pipe, tlas, src, dst: &self.check, part, groups: WRITTEN / 64, constants }.run(c)
        };
        whole(&self.p.poison, [block * BLOCK, 0, 0, 0]);
        c.compute_barrier();
        if !skip {
            self.record_checks(c, block);
        }
        c.compute_barrier();
        whole(&self.p.compare, [block * BLOCK, 0, COUNTERS, 0]);
        c.compute_barrier();
        self.verified += 1;
    }
    fn drain(&self) -> Result {
        let g = self.g;
        g.wait(g.graphics, self.last_gfx, "graphics")?;
        g.wait(g.compute, self.last_async, "async compute")?;
        g.wait(g.transfer, self.last_copy, "copy")
    }

    // ---- setup ----------------------------------------------------------------------------------

    fn build_scene(&mut self) -> Result {
        let c = self.slots[0].build;
        c.begin()?;
        self.scene.build_bottom(&c);
        let readers = S::ACCELERATION_STRUCTURE_BUILD_KHR | S::FRAGMENT_SHADER | S::COMPUTE_SHADER;
        c.barrier(AS_WRITE, (S::ACCELERATION_STRUCTURE_BUILD_KHR, A::ACCELERATION_STRUCTURE_READ_KHR));
        (0..=SLOTS).for_each(|t| self.scene.build_top(&c, t));
        c.barrier(AS_WRITE, (readers, A::ACCELERATION_STRUCTURE_READ_KHR));
        self.last_gfx = c.submit("scene build", &[])?;
        self.drain()
    }
    /// Reference results are produced twice with the GPU otherwise idle and must agree before any stress starts.
    fn build_references(&mut self) -> Result {
        let (g, c) = (self.g, self.misc);
        c.begin()?;
        c.fill(&self.check, 0, self.check.size, 0);
        c.full_barrier();
        let (pipe, dst) = (&self.p.fill, &self.src);
        Pass { pipe, tlas: None, src: None, dst, part: (0, 0), groups: 32768, constants: [0; 4] }.run(&c);
        self.record_checks(&c, 0);
        self.last_async = c.submit("reference", &[(g.graphics, self.last_gfx)])?;
        self.filled = self.last_async;
        self.dst_read = self.last_async;
        self.drain()?;
        let t = self.slots[0].copy;
        t.begin()?;
        t.copy(&self.src, 0, &self.dst, 0, COPY_BYTES);
        self.last_copy = t.submit("initial copy", &[(g.compute, self.filled)])?;
        self.drain()?;
        let r = self.read_counters(true)?;
        if r.wrong != [0; 4] || r.compared != WRITTEN || r.copied as u64 != COPY_BYTES / 4 {
            let [rt, fp16, lds, copy] = r.wrong;
            crate::bail!(
                "Reference results differ while idle (RT {rt}, FP16 {fp16}, LDS {lds}, copy {copy}; compared {} and {}), \
                 so checks would not be reliable",
                r.compared,
                r.copied
            );
        }
        // Two equal results are worthless if no ray ever hits the scene: the fourth value of each result is its number of hits.
        let hits = (3..SECTION).step_by(4).filter(|i| self.back.f32((BACK_REF + i) as usize) >= 1.0).count();
        if hits < 16384 / 10 {
            crate::bail!("Only {hits} of 16384 reference rays hit the scene");
        }
        Ok(())
    }

    // ---- result checks --------------------------------------------------------------------------

    /// Checks the copied data, then reads and clears the counters.
    fn read_counters(&mut self, reference: bool) -> Result<Counters> {
        self.drain()?;
        (0..BACK_REF).for_each(|i| self.back.set_u32(i as usize, u32::MAX)); // stale data must never look right
        let (g, c) = (self.g, self.misc);
        c.begin()?;
        c.full_barrier();
        if reference {
            self.record_verified_checks(&c, 1, false);
        }
        let (pipe, src, constants) = (&self.p.copy_check, Some(&self.dst), [0, 0, COUNTERS + COPY_COUNTER, 0]);
        Pass { pipe, tlas: None, src, dst: &self.check, part: (0, 0), groups: 32768, constants }.run(&c);
        c.full_barrier();
        c.copy(&self.check, COUNTERS as u64 * 4, &self.back, 0, 64);
        if !self.hash_seeds.is_empty() {
            c.copy(&self.hash_buf, 0, &self.back, BACK_HASH as u64 * 4, HASH_N as u64 * 4);
        }
        if reference {
            c.copy(&self.check, 0, &self.back, BACK_REF as u64 * 4, SECTION as u64 * 4);
        }
        c.full_barrier();
        c.fill(&self.check, COUNTERS as u64 * 4, 64, 0);
        c.host_barrier();
        self.last_async = c.submit("check readback", &[(g.transfer, self.last_copy)])?;
        self.dst_read = self.last_async;
        self.drain()?;
        if reference {
            self.verified = 0;
        }
        let r = |i| self.back.u32(i);
        Ok(Counters { wrong: [r(0), r(1), r(2), r(3)], compared: r(4), copied: r(5) })
    }
    fn check(&mut self) -> Result {
        let h = self.h;
        let r = self.read_counters(false)?;
        let [rt, fp16, lds, copy] = r.wrong;
        let mut hash = 0u64;
        if self.verified > 0 {
            h.result(rt.into(), "ray tracing");
            h.result(fp16.into(), "half-precision math");
            h.result(lds.into(), "group-shared memory");
            let want = self.verified as u64 * WRITTEN as u64;
            h.result(want.abs_diff(r.compared.into()), "number of compared values");
            for i in 0..HASH_N {
                if i % 1024 == 0 {
                    h.alive(); // keeps the window and the watchdog served
                }
                hash += (self.back.u32((BACK_HASH + i) as usize) != expected_hash(i, &self.hash_seeds)) as u64;
            }
            h.result(hash, "integer hash");
        }
        h.result(copy.into(), "copied data");
        h.result((COPY_BYTES / 4).abs_diff(r.copied.into()), "number of compared copy values");
        println!(
            "[{:>6.0}s] {:<10} wrong: RT {rt}, FP16 {fp16}, LDS {lds}, copy {copy}, hash {hash} | {} checked frames",
            h.now(),
            h.phase(),
            self.verified
        );
        self.hash_seeds.clear();
        self.verified = 0;
        Ok(())
    }

    // ---- frame submission -----------------------------------------------------------------------

    /// Heavy frames: the scene build is its own submission, so async compute waits only for the build and then really overlaps
    /// graphics and copy.
    fn submit_frame(&mut self, heavy: bool, seed: u32, verify: Option<(u32, bool)>) -> Result {
        let (g, sw) = (self.g, self.g.swap());
        let s = self.slot;
        self.slot = (s + 1) % SLOTS;
        let slot = self.slots[s];
        let work = |full: u32, max: u32| ((full as f64 * self.scale).min(max as f64) as u32).max(1);
        // Everything that ever traced against, built or read this slot's structure, instances and outputs is done after this.
        g.wait(g.graphics, slot.v_gfx, "graphics")?;
        g.wait(g.compute, slot.v_async, "async compute")?;
        g.wait(g.transfer, slot.v_copy, "copy")?;
        let tlas = self.scene.tops[s].accel;
        let mut built = 0;
        if heavy {
            // Rebuild only this slot's structure. The GPU is told about the last readers too: async compute by the semaphore
            // wait, pixel shaders by the barrier.
            self.scene.animate(s, seed as f32 * 0.016);
            let b = slot.build;
            b.begin()?;
            b.barrier((S::ACCELERATION_STRUCTURE_BUILD_KHR | S::FRAGMENT_SHADER, AS_RW.1), AS_RW);
            self.scene.build_top(&b, s);
            b.barrier(AS_WRITE, (S::FRAGMENT_SHADER, A::ACCELERATION_STRUCTURE_READ_KHR));
            built = b.submit("TLAS build", &[(g.compute, slot.v_async)])?;
            self.last_gfx = built;
            self.slots[s].v_gfx = built;
            self.heavy += 1;
        }

        let k = g.acquire(slot.acquired)?;
        let (d, image, view) = (slot.draw, sw.images[k], [sw.views[k]]);
        d.begin()?;
        let old = if self.seen[k] { L::PRESENT_SRC_KHR } else { L::UNDEFINED };
        d.swap_barrier(image, (old, L::COLOR_ATTACHMENT_OPTIMAL), COLOR_DONE, COLOR_RW);
        if !self.seen[k] {
            self.seen[k] = true;
            d.begin_render(sw.w, sw.h, &view, Some([0.0, 0.0, 0.0, 1.0]), None);
            d.end_render();
            d.barrier(COLOR_WRITE, COLOR_RW);
        }
        if heavy {
            // Always 1280x720, in the corner of a larger window, and never cleared.
            d.begin_render(DRAW_W.min(sw.w), DRAW_H.min(sw.h), &view, None, None);
            d.bind(&self.p.quads);
            d.push(&self.p.quads, &Writes::new().accel(T0, &tlas));
            d.constants(&self.p.quads, &[8, seed, 0, 0]);
            d.draw(work(1200, 65535) * 6);
            d.end_render();
        }
        d.swap_barrier(image, (L::COLOR_ATTACHMENT_OPTIMAL, L::PRESENT_SRC_KHR), COLOR_WRITE, NONE);

        let a = slot.async_cmd;
        a.begin()?;
        a.full_barrier();
        // Each dispatch writes its own region.
        let pass = |pipe, tlas, region: u64, groups, constants| {
            let part = ((s as u64 * 4 + region) * REGION, REGION);
            Pass { pipe, tlas, src: None, dst: &self.load, part, groups, constants }.run(&a)
        };
        if heavy {
            pass(&self.p.rays, Some(&tlas), 0, work(8192, 32768), [4, seed + 111, 1048575, 0]);
            pass(&self.p.fp16, None, 1, work(16384, 32768), [96, seed + 222, 1048575, 0]);
            pass(&self.p.lds, None, 2, work(4096, 65535), [32, seed + 333, 4194303, 0]);
        } else {
            pass(&self.p.scalar, None, 3, 2, [16384, seed, 1048575, 0]);
        }
        if let Some((hash_seed, add)) = verify {
            let skip = self.inject && !self.injected && self.checks >= 2;
            if skip {
                self.injected = true;
                self.h.note("Self-test    : one check skipped on purpose; this run must report wrong results");
            }
            self.record_verified_checks(&a, 1 + s as u32, skip);
            let constants = [HASH_ITERATIONS, hash_seed, 0, add as u32];
            let (pipe, dst) = (&self.p.hash, &self.hash_buf);
            Pass { pipe, tlas: None, src: None, dst, part: (0, 0), groups: HASH_N / 64, constants }.run(&a);
            self.checks += 1;
        }

        self.last_gfx = d.submit_frame("graphics", &[], slot.acquired, self.presented[k])?;
        self.slots[s].v_gfx = self.last_gfx;
        self.last_async = a.submit("async compute", &[(g.graphics, built)])?;
        self.slots[s].v_async = self.last_async;
        if heavy {
            let c = slot.copy;
            c.begin()?;
            c.barrier(COPY_WRITE, COPY_RW); // frames may copy to the same place
            let all = COPY_BYTES / CHUNK;
            let n = ((64.0 * self.scale) as u64).clamp(1, all);
            for i in 0..n {
                let offset = (self.heavy * n + i) % all * CHUNK;
                c.copy(&self.src, offset, &self.dst, offset, CHUNK);
            }
            self.last_copy = c.submit("copy", &[(g.compute, self.dst_read)])?;
            self.slots[s].v_copy = self.last_copy;
        }
        self.frames += 1;
        g.present(self.presented[k], k)
    }
    /// False = the time is up; nothing was submitted.
    fn frame(&mut self, heavy: bool, verify: bool) -> Result<bool> {
        if !self.h.alive() {
            return Ok(false);
        }
        let verify = verify.then(|| {
            let v = (self.hash_seed, !self.hash_seeds.is_empty());
            self.hash_seeds.push(v.0);
            self.hash_seed += 1;
            v
        });
        let seed = self.seed;
        self.seed += 1;
        self.submit_frame(heavy, seed, verify)?;
        self.h.frame(match (heavy, self.burst.on.load(Relaxed)) {
            (true, true) => "heavy+burst",
            (true, false) => "heavy",
            _ => "",
        });
        Ok(true)
    }
    fn frames(&mut self, ms: i32, heavy: bool) -> Result {
        let start = Instant::now();
        while start.elapsed().as_millis() < ms as u128 && self.frame(heavy, heavy)? {}
        Ok(())
    }
    /// Sizes heavy frames to a game-like GPU time, so 40-140 ms shocks stay short and clocks can recover.
    fn calibrate(&mut self, target: f64) -> Result<f64> {
        const N: u32 = 12;
        let mut pass = 0;
        loop {
            let start = Instant::now();
            for _ in 0..N {
                if !self.frame(true, false)? {
                    return Err(Error::Stopped);
                }
            }
            self.drain()?;
            let ms = start.elapsed().as_secs_f64() * 1000.0 / N as f64;
            pass += 1;
            if (ms - target).abs() < target * 0.1 || pass == 6 {
                return Ok(ms); // never rescale after the last measurement
            }
            self.scale = (self.scale * (target / ms).clamp(0.2, 5.0)).clamp(0.002, 4.0);
        }
    }

    // ---- schedule -------------------------------------------------------------------------------

    fn schedule(&mut self, game: bool) -> Result {
        // 30 s heat soak, then one-minute blocks. Shorter runs shrink these so that both kinds of block still happen.
        let h = self.h;
        h.start_clock();
        let (start, end) = (h.now(), h.end());
        let soak = f64::min(30.0, h.seconds / 6.0);
        let block = f64::min(60.0, (h.seconds - soak) / 2.0);
        let k = f64::min(1.0, h.seconds / 60.0);
        h.set_phase("HeatSoak");
        while h.now() < start + soak && self.frame(true, false)? {}
        self.check()?;
        let mut rng = Random::new(9070);
        let mut slam = false;
        while h.now() < end - 0.3 && h.alive() {
            // Alternate blocks, checking after each, so an error is located to a block.
            h.set_phase(if slam { "DeepSlam" } else { "BoostChaos" });
            let block_end = end.min(h.now() + block);
            while h.now() < block_end && h.alive() {
                let t = h.now() - start;
                self.burst.on.store(game && (t < 45.0 * k || t % (60.0 * k) < 25.0 * k), Relaxed);
                if slam {
                    self.drain()?;
                    sleep(Duration::from_millis(rng.range(60, 130) as u64));
                } else {
                    self.frames(rng.range(400, 900), false)?;
                }
                self.frames(rng.range(40, 140), true)?;
                if slam {
                    self.frames(rng.range(250, 550), false)?;
                }
            }
            self.check()?;
            slam = !slam;
        }
        Ok(())
    }
    fn run(mut self, game: bool) -> Result {
        let h = self.h;
        self.build_scene()?;
        self.build_references()?;
        h.set_phase("Calibrate");
        let ms = self.calibrate(10.0)?;
        let mode = self.g.swap().mode;
        h.note(format!("Calibrated   : {ms:.1} ms per heavy frame at scale {:.3}, presentation {mode}", self.scale));
        let thread = match game {
            true => Some(self.start_burst()?),
            false => None,
        };
        let result = self.schedule(game);
        let b = self.burst.clone();
        b.on.store(false, Relaxed);
        b.stop.store(true, Relaxed);
        if thread.is_some_and(|t| !join_for(&t, 15.0)) && !self.g.failed() {
            h.note("Burst thread did not stop in time");
        }
        let (frames, heavy, checks) = (self.frames, self.heavy, self.checks);
        h.note(format!("Frames       : {frames}, {heavy} heavy, each with its own TLAS rebuild, {checks} checked"));
        if game {
            h.note(format!(
                "Loading burst: {} shaders compiled, {} buffers of 64 MB filled, {} refused because memory was full",
                b.shaders.load(Relaxed),
                b.buffers.load(Relaxed),
                b.refused.load(Relaxed)
            ));
        }
        if self.inject && !self.injected && !self.g.failed() {
            h.note("Self-test    : NOT DONE, too few checked frames in this run");
        }
        result?;
        if let Some(e) = b.error.lock().unwrap().take().filter(|_| !self.g.failed()) {
            if h.mismatches() == 0 {
                crate::bail!("burst thread: {e}");
            }
            h.note(format!("Burst thread error: {e}"));
        }
        Ok(())
    }

    // ---- match-load style burst: unique shader compiles + video memory allocate / fill / free --------

    fn start_burst(&self) -> Result<thread::JoinHandle<()>> {
        let code = shaders::get("quickgame.CSFp16")?.to_vec();
        let at = find_constant(&code, 0.17)?;
        let (g, src, filled, layout, b) = (self.g, self.src, self.filled, self.p.fp16.layout, self.burst.clone());
        let c = g.cmd(g.transfer)?;
        Ok(thread::spawn(move || match burst_loop(g, &b, code, at, c, &src, filled, layout) {
            Ok(()) | Err(Error::Stopped) => {}
            Err(Error::Vk(r @ vk::Result::ERROR_DEVICE_LOST, what)) => g.fail(r, &format!("burst thread: {what}")),
            Err(e) => *b.error.lock().unwrap() = Some(e.to_string()),
        }))
    }
}

/// Byte offset of the only 32-bit float constant with this value in a SPIR-V module.
fn find_constant(code: &[u8], value: f32) -> Result<usize> {
    let word = |i: usize| u32::from_le_bytes(code[i..i + 4].try_into().unwrap());
    let (mut found, mut i) = (None, 20);
    while i < code.len() {
        let (n, op) = ((word(i) >> 16) as usize * 4, word(i) & 0xFFFF);
        if n == 0 {
            break;
        }
        // OpConstant with one value word
        if op == 43 && n == 16 && word(i + 12) == value.to_bits() && found.replace(i + 12).is_some() {
            return Err("Burst constant found twice".into());
        }
        i += n;
    }
    found.ok_or_else(|| "Burst constant not found in the shader".into())
}

/// One constant of the compiled shader is changed each time, so the driver has to compile it anew.
#[allow(clippy::too_many_arguments)]
fn burst_loop(
    g: &'static Gpu,
    b: &Burst,
    mut code: Vec<u8>,
    at: usize,
    c: Cmd,
    src: &Buf,
    filled: u64,
    layout: vk::PipelineLayout,
) -> Result {
    let mut live = VecDeque::new();
    let mut variant = 0u32;
    while !b.stop.load(Relaxed) && !g.failed() {
        if !b.on.load(Relaxed) {
            live.drain(..).for_each(|x| g.free_buffer(x));
            sleep(Duration::from_millis(50));
            continue;
        }
        variant += 1;
        let value = 0.17 + variant as f32 * 0.0001;
        code[at..at + 4].copy_from_slice(&value.to_le_bytes());
        let m = g.shader_from(&code)?;
        let p = g.compute_pipe_from(m, "CSFp16", layout, SH::ALL)?;
        g.free_pipe(&p);
        g.free_shader(m);
        b.shaders.fetch_add(1, Relaxed);
        let buffer = match g.buffer(BURST_BYTES, BU::TRANSFER_DST, Mem::Gpu) {
            Ok(x) => x,
            // Memory is full, for example next to the vram test.
            Err(Error::Vk(vk::Result::ERROR_OUT_OF_DEVICE_MEMORY | vk::Result::ERROR_OUT_OF_HOST_MEMORY, _)) => {
                b.refused.fetch_add(1, Relaxed);
                match live.pop_front() {
                    Some(x) => g.free_buffer(x),
                    None => sleep(Duration::from_millis(20)),
                }
                continue;
            }
            Err(e) => return Err(e),
        };
        live.push_back(buffer);
        c.begin()?;
        c.copy(src, (variant % 4) as u64 * BURST_BYTES, &buffer, 0, BURST_BYTES);
        c.submit_and_wait("burst copy", &[(g.compute, filled)])?;
        b.buffers.fetch_add(1, Relaxed);
        if live.len() > 32 {
            live.drain(..1).for_each(|x| g.free_buffer(x)); // about 2 GB churn; every copy has finished by now
        }
    }
    live.drain(..).for_each(|x| g.free_buffer(x));
    Ok(())
}

pub fn quick(h: &'static Host) -> Result {
    Engine::new(h)?.run(false)
}
pub fn game(h: &'static Host) -> Result {
    Engine::new(h)?.run(true)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn burst_constant_exists_once() {
        let code = shaders::get("quickgame.CSFp16").unwrap();
        let at = find_constant(code, 0.17).unwrap();
        assert_eq!(code[at..at + 4], 0.17f32.to_le_bytes());
    }
}
