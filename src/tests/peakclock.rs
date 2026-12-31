//! A tiny job on the compute queue holds the clock at its ceiling; full-GPU bursts land on the graphics queue.
use crate::error::Result;
use crate::gpu::*;
use crate::host::Host;
use crate::rng::Random;
use std::time::Instant;

const N: u32 = 1 << 20;
const BYTES: u64 = N as u64 * 4;

enum Mode {
    /// Just run.
    Load,
    /// Store as the reference.
    Store,
    /// Overwrite first, then compare with the reference on the GPU.
    Check,
}

struct Job {
    h: &'static Host,
    g: &'static Gpu,
    light: Pipe,
    heavy: Pipe,
    compare: Pipe,
    fill: Buf,
    result: Buf,
    want: Buf,
    count: Buf,
    back: Buf,
    light_cmd: [Cmd; 3],
    light_done: [u64; 3],
    burst_cmd: Cmd,
    burst_done: u64,
    seed: u32,
}

impl Job {
    fn new(h: &'static Host) -> Result<Job> {
        let g = &h.gpu;
        let storage = |s| Bind(s, D::STORAGE_BUFFER, 1);
        let lay = g.layout(16, SH::COMPUTE, &[g.set_layout(true, &[storage(U0), storage(U0 + 1), storage(T0)])?])?;
        let pipe = |n: &str| g.compute_pipe(n, lay, SH::COMPUTE);
        let (st, src, dst) = (BU::STORAGE_BUFFER, BU::TRANSFER_SRC, BU::TRANSFER_DST);
        Ok(Job {
            h,
            g,
            light: pipe("peakclock.CSLight")?,
            heavy: pipe("peakclock.CSHeavy")?,
            compare: pipe("peakclock.CSCompare")?,
            fill: g.buffer(4096, st, Mem::Gpu)?,
            result: g.buffer(BYTES, st | src | dst, Mem::Gpu)?,
            want: g.buffer(BYTES, st | dst, Mem::Gpu)?,
            count: g.buffer(256, st | src | dst, Mem::Gpu)?,
            back: g.buffer(256, dst, Mem::Readback)?,
            light_cmd: g.cmds(g.compute)?,
            light_done: [0; 3],
            burst_cmd: g.cmd(g.graphics)?,
            burst_done: 0,
            seed: 0,
        })
    }
    fn light(&mut self, iterations: u32) -> Result {
        let s = self.seed as usize % 3;
        self.seed += 1;
        self.g.wait(self.g.compute, self.light_done[s], "light")?;
        let c = self.light_cmd[s];
        c.begin()?;
        c.full_barrier();
        c.run(&self.light, &Writes::new().buf(U0, &self.fill), &[iterations, self.seed, 0, 0], 2, 1);
        self.light_done[s] = c.submit("light", &[])?;
        Ok(())
    }
    /// `passes` over the whole GPU.
    fn burst(&mut self, iterations: u32, passes: i32, mode: Mode) -> Result {
        self.wait_burst()?;
        let c = self.burst_cmd;
        c.begin()?;
        c.full_barrier();
        if matches!(mode, Mode::Check) {
            c.fill(&self.result, 0, BYTES, 0xBAD0BEEF);
            c.fill(&self.count, 0, 8, 0);
            c.full_barrier();
        }
        c.bind(&self.heavy);
        c.push(&self.heavy, &Writes::new().buf(U0, &self.result));
        c.constants(&self.heavy, &[iterations, 7, 0, 0]);
        for _ in 0..passes {
            c.dispatch(N / 32, 1);
            c.compute_barrier();
        }
        match mode {
            Mode::Load => {}
            Mode::Store => {
                c.full_barrier();
                c.copy(&self.result, 0, &self.want, 0, BYTES);
            }
            Mode::Check => {
                let w = Writes::new().buf(U0, &self.result).buf(U0 + 1, &self.count).buf(T0, &self.want);
                c.run(&self.compare, &w, &[0, 0, N, 0], N / 64, 1);
                c.full_barrier();
                c.copy(&self.count, 0, &self.back, 0, 8);
                c.host_barrier();
            }
        }
        self.burst_done = c.submit("burst", &[])?;
        Ok(())
    }
    fn wait_burst(&self) -> Result {
        self.g.wait(self.g.graphics, self.burst_done, "burst")
    }
    fn check(&self) -> Result {
        self.wait_burst()?;
        let compared = self.back.u32(1);
        self.h.result(if compared != N { N } else { self.back.u32(0) } as u64, "burst results");
        Ok(())
    }
}

/// Finds the iteration count for which `job` takes about `target` ms.
fn calibrate(mut n: u32, target: f64, limits: (f64, f64), mut job: impl FnMut(u32) -> Result) -> Result<u32> {
    for _ in 0..8 {
        let t = Instant::now();
        job(n)?;
        let ms = t.elapsed().as_secs_f64() * 1000.0;
        if (ms - target).abs() < target * 0.1 {
            break;
        }
        n = (n as f64 * (target / ms).clamp(0.25, 4.0)).clamp(limits.0, limits.1) as u32;
    }
    Ok(n)
}

#[derive(Default)]
struct Hits {
    n: u32,
    high: u32,
    sum: f64,
    max: i32,
}

pub fn run(h: &'static Host) -> Result {
    let g = &h.gpu;
    let mut j = Job::new(h)?;
    h.set_phase("Calibrate");
    let heavy = calibrate(100, 6.0, (20.0, 20000.0), |n| {
        j.burst(n, 1, Mode::Load)?;
        j.wait_burst()
    })?;
    let light = calibrate(20000, 2.0, (1000.0, 4e6), |n| {
        j.light(n)?;
        g.wait(g.compute, g.value(g.compute), "calibrate")
    })?;
    j.burst(heavy, 1, Mode::Store)?;
    j.burst(heavy, 1, Mode::Check)?;
    j.check()?;
    h.trust_checks()?;

    h.start_clock();
    h.set_phase("Hold");
    let mut hits = Hits::default();
    let result = hold(&mut j, heavy, light, &mut hits);
    if hits.n > 0 {
        let avg = hits.sum / hits.n as f64;
        h.note(format!(
            "Bursts       : {}, clock just before impact avg {avg:.0} / max {} MHz, {} at 3300+",
            hits.n, hits.max, hits.high
        ));
    }
    result
}

fn hold(j: &mut Job, heavy: u32, light: u32, hits: &mut Hits) -> Result {
    let h = j.h;
    let mut rng = Random::new(9070);
    let mut hit_at = h.now() + 2.0;
    while h.alive() {
        if h.now() >= hit_at {
            let clock = h.last_clock();
            hits.n += 1;
            hits.sum += clock as f64;
            hits.max = hits.max.max(clock);
            hits.high += (clock >= 3300) as u32;
            h.set_phase("Burst");
            j.burst(heavy, rng.range(2, 12), Mode::Check)?;
            for _ in 0..3 {
                j.light(light)?;
            }
            j.check()?;
            h.set_phase("Hold");
            hit_at = h.now() + rng.seconds(300, 1100);
        }
        j.light(light)?;
        h.frame("");
    }
    Ok(())
}
