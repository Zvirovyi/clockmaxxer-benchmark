//! One wave of light work lifts the clock to its ceiling, then the whole GPU is hit without a gap: compute + 4K MSAA drawing on
//! the graphics queue and more compute on the high-priority compute queue. Small known calculations run inside the hit and are
//! checked.
use crate::error::Result;
use crate::gpu::*;
use crate::host::Host;
use crate::rng::Random;
use std::thread::sleep;
use std::time::Duration;

const WIDE: u32 = 3840;
const HIGH: u32 = 2160;
/// Values per known calculation: FP16, LDS and hash.
const SEC: u32 = 65536;
const SEC_BYTES: u64 = SEC as u64 * 4;
const BLOCK: u32 = SEC * 3;
const NAMES: [&str; 3] = ["FP16", "LDS", "Hash"];

struct Job {
    h: &'static Host,
    fp16: Pipe,
    lds: Pipe,
    hash: Pipe,
    poison: Pipe,
    compare: Pipe,
    work: Buf,
    want: Buf,
    count: Buf,
    back: Buf,
    wrong: [u64; 3],
    checks: u32,
}

/// Runs a pass on part of a buffer; size 0 = all of it.
fn pass(c: &Cmd, p: &Pipe, b: &Buf, part: (u64, u64), groups: u32, constants: [u32; 3]) {
    let [iterations, seed, mask] = constants;
    c.run(p, &Writes::new().part(U0, b, part.0, part.1), &[iterations, seed, mask, 0], groups, 1);
}

impl Job {
    /// The three known calculations may overlap each other: every one has its own range.
    fn canaries(&self, c: &Cmd, b: &Buf) {
        pass(c, &self.fp16, b, (0, SEC_BYTES), SEC / 32, [32, 778, SEC - 1]);
        pass(c, &self.lds, b, (SEC_BYTES, SEC_BYTES), SEC / 64, [16, 779, SEC - 1]);
        pass(c, &self.hash, b, (SEC_BYTES * 2, SEC_BYTES), SEC / 64, [32, 780, SEC - 1]);
    }
    fn prepare(&self, c: &Cmd) {
        c.fill(&self.count, 0, 64, 0);
        pass(c, &self.poison, &self.work, (0, 0), BLOCK / 64, [0; 3]);
        c.barrier((S::COMPUTE_SHADER | S::ALL_TRANSFER, A::SHADER_WRITE | A::TRANSFER_WRITE), CS_RW);
    }
    fn compare(&self, c: &Cmd) {
        c.compute_barrier();
        let w = Writes::new().buf(U0, &self.work).buf(U0 + 1, &self.count).buf(T0, &self.want);
        c.run(&self.compare, &w, &[], BLOCK / 64, 1);
        c.barrier(CS_WRITE, COPY_READ);
        c.copy(&self.count, 0, &self.back, 0, 24);
        c.host_barrier();
    }
    fn verify(&mut self) {
        self.checks += 1;
        for (i, name) in NAMES.iter().enumerate() {
            let compared = self.back.u32(3 + i);
            let bad = if compared != SEC { SEC } else { self.back.u32(i) } as u64;
            self.wrong[i] += bad;
            self.h.result(bad, &format!("{name} results"));
        }
    }
}

pub fn run(h: &'static Host) -> Result {
    let g = &h.gpu;
    let lite = g.validating();
    let (qd, qa) = (g.graphics, g.compute_high);
    let gfx_stages = SH::VERTEX | SH::FRAGMENT;
    let storage = |s| Bind(s, D::STORAGE_BUFFER, 1);
    let lay = g.layout(16, SH::COMPUTE, &[g.set_layout(true, &[storage(U0), storage(U0 + 1), storage(T0)])?])?;
    let pipe = |n: &str| g.compute_pipe(n, lay, SH::COMPUTE);
    let boost = pipe("clockmax.CSBoost")?;
    let color = F::R8G8B8A8_UNORM;
    let quads = Gfx {
        vertex: "clockmax.VSMain",
        fragment: "clockmax.PSMain",
        colors: &[color],
        samples: 4,
        blend: Blend::Additive,
        ..Default::default()
    };
    let quads = g.graphics_pipe(&quads, g.layout(16, gfx_stages, &[])?, gfx_stages)?;
    let (st, src, dst) = (BU::STORAGE_BUFFER, BU::TRANSFER_SRC, BU::TRANSFER_DST);
    // One per queue
    let slam_gfx = g.buffer(32 * MB, st, Mem::Gpu)?;
    let slam_async = g.buffer(32 * MB, st, Mem::Gpu)?;
    let mut j = Job {
        h,
        fp16: pipe("clockmax.CSFp16")?,
        lds: pipe("clockmax.CSLds")?,
        hash: pipe("clockmax.CSHash")?,
        poison: pipe("clockmax.CSPoison")?,
        compare: pipe("clockmax.CSCompare")?,
        work: g.buffer(BLOCK as u64 * 4, st, Mem::Gpu)?,
        want: g.buffer(BLOCK as u64 * 4, st | dst, Mem::Gpu)?,
        count: g.buffer(256, st | src | dst, Mem::Gpu)?,
        back: g.buffer(256, dst, Mem::Readback)?,
        wrong: [0; 3],
        checks: 0,
    };
    let rt = g.image(WIDE, HIGH, 1, color, IU::COLOR_ATTACHMENT, 4)?;
    let (c_boost, c_slam, c_async) = (g.cmd(qd)?, g.cmd(qd)?, g.cmd(qa)?);

    // Reference while idle, then a second run compared with it. Different fill values, so unwritten data can never match.
    c_boost.begin()?;
    c_boost.fill(&j.want, 0, BLOCK as u64 * 4, 0x5EED5EED);
    c_boost.barrier(COPY_WRITE, CS_RW);
    j.canaries(&c_boost, &j.want);
    c_boost.compute_barrier();
    j.prepare(&c_boost);
    j.canaries(&c_boost, &j.work);
    j.compare(&c_boost);
    c_boost.image_barrier(&rt, (L::UNDEFINED, L::COLOR_ATTACHMENT_OPTIMAL), NONE, COLOR_RW);
    c_boost.begin_render(WIDE, HIGH, &[rt.view], Some([0.0; 4]), None);
    c_boost.end_render();
    c_boost.submit_and_wait("reference", &[])?;
    j.verify();
    h.trust_checks()?;
    j.checks = 0;

    let phases = ["Ceiling-1CU", "Micro-Hammer", "Idle-Boost-Slam", "Sustained-Fmax"];
    let mut rng = Random::new(9070);
    let (mut seed, mut slams) = (0u32, 0);
    let mut seed = move || {
        seed += 1;
        seed
    };
    let size = |full: u32, light: u32| if lite { light } else { full };
    h.start_clock();
    let (t0, each) = (h.now(), h.seconds / phases.len() as f64);
    for (pi, phase) in phases.iter().enumerate() {
        // When only the time is up, every phase still runs once.
        if !h.alive() && h.broken() {
            return Ok(());
        }
        h.set_phase(phase);
        let end = t0 + (pi + 1) as f64 * each;
        let (mut n, mut sum, mut max, mut n3300, mut n3350) = (0, 0.0, 0, 0, 0);
        loop {
            if pi == 2 {
                sleep(Duration::from_millis(rng.range(45, 95) as u64)); // let clock and voltage drop first
            }
            let ramp = match pi {
                0 => rng.range(4, 9),
                1 => rng.range(1, 3),
                2 => rng.range(5, 9),
                _ => rng.range(6, 12),
            };
            let groups = if pi == 3 { 1 << rng.range(0, 2) } else { 1 };
            c_boost.begin()?;
            c_boost.full_barrier();
            for _ in 0..ramp {
                // about 15-20 ms each
                pass(&c_boost, &boost, &slam_gfx, (0, 4096), groups, [size(2_200_000, 600_000), seed(), 1023]);
                c_boost.compute_barrier();
            }
            if pi == 3 {
                j.prepare(&c_boost);
                j.canaries(&c_boost, &j.work);
                j.compare(&c_boost);
                c_boost.submit_and_wait("sustained", &[])?;
                j.verify();
            } else {
                // Both hits are recorded before the light work is submitted, so they start the moment it ends.
                let c = c_slam;
                c.begin()?;
                c.full_barrier();
                j.prepare(&c);
                let iterations = size(if pi == 1 { 160 } else { 384 }, 64);
                pass(&c, &j.fp16, &slam_gfx, (0, 0), size(8192, 2048), [iterations, seed(), 262143]);
                c.begin_render(WIDE, HIGH, &[rt.view], None, None);
                c.bind(&quads);
                c.constants(&quads, &[size(48, 12), seed(), 0, 0]);
                c.draw(6 * 16);
                c.end_render();
                j.canaries(&c, &j.work); // no barrier before this on purpose: runs together with the two loads above
                j.compare(&c);
                let c = c_async;
                c.begin()?;
                c.full_barrier();
                pass(&c, &j.lds, &slam_async, (0, 0), size(4096, 1024), [size(160, 32), seed(), 262143]);
                c.compute_barrier();
                pass(&c, &j.fp16, &slam_async, (0, 0), size(4096, 1024), [size(256, 48), seed(), 262143]);

                let boosted = c_boost.submit("boost", &[])?;
                let slam = c_slam.submit("slam", &[])?;
                let slam2 = c_async.submit("async slam", &[(qd, boosted)])?;
                g.wait(qd, boosted, "boost")?;
                let clock = h.last_clock();
                sum += clock as f64;
                max = max.max(clock);
                n3300 += (clock >= 3300) as u32;
                n3350 += (clock >= 3350) as u32;
                n += 1;
                slams += 1;
                g.wait(qd, slam, "slam")?;
                g.wait(qa, slam2, "async slam")?;
                j.verify();
            }
            h.frame("");
            if !h.alive() || h.now() >= end {
                break;
            }
        }
        if n > 0 {
            let avg = sum / n as f64;
            h.note(format!(
                "{phase:<16}: {n} hits, clock at impact avg {avg:.0} / max {max} MHz, {n3300} at 3300+, {n3350} at 3350+"
            ));
        }
    }
    let w = j.wrong;
    h.note(format!(
        "Total        : {slams} hits, {} checks, wrong values FP16 {}, LDS {}, hash {}",
        j.checks, w[0], w[1], w[2]
    ));
    Ok(())
}
