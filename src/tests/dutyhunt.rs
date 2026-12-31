//! Finds the job length and idle gap that give the highest core clock. `clockhunt` covers work without gaps; this covers short gaps.
use crate::error::Result;
use crate::gpu::*;
use crate::host::Host;
use crate::meter::Meter;
use crate::rng::Random;
use std::fmt::Write as _;
use std::time::{Duration, Instant};

const SLOT: u64 = 65536;
const MASK: u32 = 1023;
const CHECK_SEED: u32 = 777;

struct Setting {
    name: String, // job size + idle gap after it
    scalar: bool,
    iterations: u32,
    gap: Duration,
    /// Leaves a natural gap before the next job. Otherwise jobs queue up.
    wait: bool,
    want: Vec<u32>,
    jobs: u32,
    seconds: f64,
}

struct Job {
    g: &'static Gpu,
    q: Q,
    pipes: [Pipe; 2],
    cmd: [Cmd; 3],
    done: [u64; 3],
    slot: usize,
    seed: u32,
    result: Buf,
    check_cmd: Cmd,
    check: Buf,
    back: Buf,
}
impl Job {
    fn record(&self, c: &Cmd, scalar: bool, iterations: u32, b: &Buf, offset: u64, seed: u32) {
        let i = scalar as usize;
        let w = Writes::new().part(U0 + i as u32, b, offset, SLOT);
        c.run(&self.pipes[i], &w, &[iterations, seed, MASK, 0], if scalar { 1 } else { 2 }, 1);
    }
    fn job(&mut self, scalar: bool, iterations: u32, wait: bool) -> Result {
        let s = self.slot;
        self.slot = (s + 1) % 3;
        self.g.wait(self.q, self.done[s], "job")?;
        let c = self.cmd[s];
        c.begin()?;
        c.full_barrier(); // keeps queued jobs from overlapping
        self.record(&c, scalar, iterations, &self.result, s as u64 * SLOT, self.seed);
        self.seed += 1;
        self.done[s] = c.submit("job", &[])?;
        if wait { self.g.wait(self.q, self.done[s], "job") } else { Ok(()) }
    }
    /// One job with fixed input on a pre-filled buffer; returns what it wrote (mixed 4 values, scalar 1).
    fn sample(&self, s: &Setting, fill: u32) -> Result<Vec<u32>> {
        self.g.wait(self.q, self.g.value(self.q), "check")?;
        let (c, size) = (self.check_cmd, if s.scalar { 4 } else { 16 });
        c.begin()?;
        c.full_barrier();
        c.fill(&self.check, 0, SLOT, fill);
        c.barrier(COPY_WRITE, CS_RW);
        self.record(&c, s.scalar, s.iterations, &self.check, 0, CHECK_SEED);
        c.barrier(CS_WRITE, COPY_READ);
        c.copy(&self.check, (CHECK_SEED & MASK) as u64 * size, &self.back, 0, size);
        c.host_barrier();
        c.submit_and_wait("check", &[])?;
        Ok((0..size as usize / 4).map(|i| self.back.u32(i)).collect())
    }
}

/// Number of values that differ.
pub(super) fn differ(a: &[u32], b: &[u32]) -> u64 {
    a.iter().zip(b).filter(|(a, b)| a != b).count() as u64
}

fn settings() -> Vec<Setting> {
    let new = |name, scalar, iterations, gap, wait| Setting {
        name,
        scalar,
        iterations,
        gap: Duration::from_micros(gap),
        wait,
        want: Vec::new(),
        jobs: 0,
        seconds: 0.0,
    };
    let mut v = Vec::new();
    for n in [8192, 32768, 131072, 524288] {
        for gap in [0, 50, 200, 1000] {
            v.push(new(format!("mix {}k +{gap}us", n / 1024), false, n, gap, true));
        }
    }
    v.extend([0, 50, 200].map(|gap| new(format!("salu 128k +{gap}us"), true, 131072, gap, true)));
    v.extend((1..=3).map(|i| new(format!("NO GAP mix {i}"), false, 131072, 0, false)));
    v.push(new("NO GAP salu".into(), true, 131072, 0, false));
    v
}

pub fn run(h: &'static Host) -> Result {
    let g = &h.gpu;
    let q = g.compute; // normal priority
    let storage = |s| Bind(s, D::STORAGE_BUFFER, 1);
    let lay = g.layout(16, SH::COMPUTE, &[g.set_layout(true, &[storage(U0), storage(U0 + 1)])?])?;
    let (st, src, dst) = (BU::STORAGE_BUFFER, BU::TRANSFER_SRC, BU::TRANSFER_DST);
    let mut j = Job {
        g,
        q,
        pipes: [
            g.compute_pipe("dutyhunt.CSMixed", lay, SH::COMPUTE)?,
            g.compute_pipe("dutyhunt.CSSalu", lay, SH::COMPUTE)?,
        ],
        cmd: g.cmds(q)?,
        done: [0; 3],
        slot: 0,
        seed: 1,
        result: g.buffer(SLOT * 3, st, Mem::Gpu)?,
        check_cmd: g.cmd(q)?,
        check: g.buffer(SLOT, st | src | dst, Mem::Gpu)?,
        back: g.buffer(256, dst, Mem::Readback)?,
    };
    let mut settings = settings();
    // References while idle. The two runs use different fill values, so results that were never written cannot match.
    for s in &mut settings {
        s.want = j.sample(s, 0x5EED5EED)?;
        if differ(&s.want, &j.sample(s, 0xBAD0BEEF)?) != 0 {
            crate::bail!("results of {} differ while idle, so checks would not be reliable", s.name);
        }
    }

    h.start_clock();
    h.set_phase("Warm up"); // the same warm start for everyone
    let warm = h.now() + f64::min(3.0, h.seconds * 0.2);
    while h.now() < warm && h.alive() {
        j.job(false, 131072, false)?;
        h.frame("");
    }
    let meter = Meter::new(h, settings.len());
    let result = measure(h, &mut j, &mut settings, &meter);
    let readings = meter.finish();

    let mut order: Vec<_> = settings.iter().zip(&readings).filter(|x| !x.1.clocks.is_empty()).collect();
    order.sort_by(|a, b| b.1.top().total_cmp(&a.1.top()));
    let mut t = String::from("Setting (job + gap)  top10% avg   max   average  avg W   job us");
    for (s, r) in order {
        let us = s.seconds * 1e6 / s.jobs.max(1) as f64;
        let _ = write!(
            t,
            "\n{:<20} {:>10.1} {:>5} {:>9.0} {:>6.0} {us:>8.0}",
            s.name,
            r.top(),
            r.max(),
            r.average(),
            r.watt()
        );
    }
    h.note(t);
    result
}

/// Every setting twice, in random order.
fn measure(h: &'static Host, j: &mut Job, settings: &mut [Setting], meter: &Meter) -> Result {
    let mut rng = Random::new(9070);
    let mut at = h.now();
    let each = (h.end() - at) / (settings.len() * 2) as f64;
    for _ in 0..2 {
        let mut order: Vec<usize> = (0..settings.len()).collect();
        for i in (1..order.len()).rev() {
            order.swap(i, rng.range(0, i as i32 + 1) as usize);
        }
        for i in order {
            // When only the time is up, every setting still runs once.
            if !h.alive() && h.broken() {
                return Ok(());
            }
            let s = &mut settings[i];
            h.set_phase(&s.name);
            at += each;
            let start = h.now();
            meter.start(i, start + f64::min(0.35, each * 0.35));
            loop {
                j.job(s.scalar, s.iterations, s.wait)?;
                let until = Instant::now() + s.gap;
                s.jobs += 1;
                h.frame("");
                while Instant::now() < until {
                    std::hint::spin_loop(); // bookkeeping is part of the gap
                }
                if !h.alive() || h.now() >= at {
                    break;
                }
            }
            s.seconds += h.now() - start;
            meter.pause();
            h.result(differ(&s.want, &j.sample(s, 0xBAD0BEEF)?), &format!("{} results", s.name));
        }
    }
    Ok(())
}
