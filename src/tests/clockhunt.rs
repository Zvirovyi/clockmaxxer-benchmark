//! Tries different kinds of very light work, one after another without gaps between jobs, and lists the clock each one reaches.
//! `coldpeak`: the same on a cooled-down GPU, mostly on the high-priority compute queue, without a window.
use super::dutyhunt::differ;
use crate::error::Result;
use crate::gpu::*;
use crate::host::Host;
use crate::meter::Meter;
use std::fmt::Write as _;
use std::thread::sleep;
use std::time::Duration;

const RANGE: u64 = 1024; // bytes written per dispatch
const CHASE_BYTES: u64 = 4 << 20;
const CHECK_SEED: u32 = 1000;

#[derive(Clone, Copy, PartialEq)]
enum On {
    Idle,
    Graphics,
    High,
    Draw,
}
struct Probe {
    name: &'static str,
    on: On,
    pipe: Option<Pipe>,
    reads_memory: bool,
    iterations: u32,
    groups: u32,
    want: Option<Vec<u32>>,
    jobs: u32,
}

/// A queue with its command buffers. Every dispatch in flight writes its own range of `out`.
struct Lane {
    q: Q,
    cmd: Vec<Cmd>,
    done: Vec<u64>,
    next: usize,
    out: Buf,
    check_cmd: Cmd,
    check_out: Buf,
    back: Buf,
}
impl Lane {
    fn new(g: &'static Gpu, q: Q, slots: usize) -> Result<Lane> {
        let (st, src, dst) = (BU::STORAGE_BUFFER, BU::TRANSFER_SRC, BU::TRANSFER_DST);
        Ok(Lane {
            q,
            cmd: (0..slots).map(|_| g.cmd(q)).collect::<Result<_>>()?,
            done: vec![0; slots],
            next: 0,
            out: g.buffer(slots as u64 * 4 * RANGE, st, Mem::Gpu)?,
            check_cmd: g.cmd(q)?,
            check_out: g.buffer(4 * RANGE, st | src | dst, Mem::Gpu)?,
            back: g.buffer(4 * RANGE, dst, Mem::Readback)?,
        })
    }
    fn slot(&mut self) -> usize {
        let s = self.next;
        self.next = (s + 1) % self.cmd.len();
        s
    }
}

struct Hunt {
    h: &'static Host,
    g: &'static Gpu,
    graphics: Lane,
    high: Lane,
    chase: Buf,
    seed: u32,
    acquired: Vec<vk::Semaphore>,
    presented: Vec<vk::Semaphore>,
}
impl Hunt {
    /// One job = 4 dispatches that may run side by side.
    fn record(&self, c: &Cmd, p: &Probe, out: &Buf, slot: u64, seed: u32) {
        let pipe = p.pipe.as_ref().expect("a compute probe");
        for k in 0..4 {
            let mut w = Writes::new().part(U0, out, (slot * 4 + k as u64) * RANGE, RANGE);
            if p.reads_memory {
                w = w.buf(T0, &self.chase);
            }
            c.run(pipe, &w, &[p.iterations, seed + k, 0, 0], p.groups, 1);
        }
    }
    /// Jobs queue up behind each other, so there is no gap. The barrier keeps them from overlapping, which would add waves
    /// and power.
    fn job(&mut self, p: &Probe) -> Result {
        let l = if p.on == On::High { &mut self.high } else { &mut self.graphics };
        let s = l.slot();
        self.g.wait(l.q, l.done[s], p.name)?;
        let (c, out) = (l.cmd[s], l.out);
        c.begin()?;
        c.full_barrier();
        self.record(&c, p, &out, s as u64, self.seed);
        self.seed += 4;
        let v = c.submit(p.name, &[])?;
        let l = if p.on == On::High { &mut self.high } else { &mut self.graphics };
        l.done[s] = v;
        Ok(())
    }
    fn draw(&mut self, p: &Probe) -> Result {
        let (g, sw, l) = (self.g, self.g.swap(), &mut self.graphics);
        let (s, pipe) = (l.slot(), p.pipe.as_ref().expect("a drawing probe"));
        let c = l.cmd[s];
        g.wait(l.q, l.done[s], p.name)?;
        let k = g.acquire(self.acquired[s])?;
        c.begin()?;
        c.full_barrier();
        c.swap_barrier(sw.images[k], (L::UNDEFINED, L::COLOR_ATTACHMENT_OPTIMAL), COLOR_DONE, COLOR_RW);
        c.begin_render(sw.w, sw.h, &[sw.views[k]], None, None);
        c.bind(pipe);
        c.constants(pipe, &[p.iterations, self.seed, 0, 0]);
        self.seed += 1;
        c.draw(3);
        c.end_render();
        c.swap_barrier(sw.images[k], (L::COLOR_ATTACHMENT_OPTIMAL, L::PRESENT_SRC_KHR), COLOR_WRITE, NONE);
        l.done[s] = c.submit_frame(p.name, &[], self.acquired[s], self.presented[k])?;
        g.present(self.presented[k], k)
    }
    /// Runs one job with fixed input on a pre-filled buffer and returns its 4 results.
    fn sample(&self, p: &Probe, fill: u32) -> Result<Vec<u32>> {
        let l = if p.on == On::High { &self.high } else { &self.graphics };
        let c = l.check_cmd;
        self.g.wait(l.q, self.g.value(l.q), "check")?;
        c.begin()?;
        c.full_barrier();
        c.fill(&l.check_out, 0, 4 * RANGE, fill);
        c.barrier(COPY_WRITE, CS_RW);
        self.record(&c, p, &l.check_out, 0, CHECK_SEED);
        c.barrier(CS_WRITE, COPY_READ);
        c.copy(&l.check_out, 0, &l.back, 0, 4 * RANGE);
        c.host_barrier();
        c.submit_and_wait("check", &[])?;
        Ok((0..4).map(|k| l.back.u32(k * RANGE as usize / 4 + (CHECK_SEED as usize + k & 255))).collect())
    }

    fn measure(&mut self, probes: &mut [Probe], meter: &Meter, cold: bool) -> Result {
        let (h, lite) = (self.h, self.g.validating());
        let cool = match cold {
            false => 0.0,
            true if lite => 2.0,
            true if h.seconds >= 30.0 => 18.0,
            true => h.seconds * 0.25,
        };
        let per = (h.seconds - cool) / (probes.len() - cold as usize) as f64;
        let settle = f64::min(if lite { 0.08 } else { 0.25 }, per * 0.2);
        let mut at = h.now();
        for (i, p) in probes.iter_mut().enumerate() {
            // When only the time is up, every probe still runs once.
            if !h.alive() && h.broken() {
                break;
            }
            if p.on == On::Idle {
                h.set_phase(p.name);
                meter.start(i, 0.0);
                at += cool;
                while h.alive() && h.now() < at {
                    sleep(Duration::from_millis(100));
                }
                meter.pause();
                continue;
            }
            h.set_phase("Idle");
            self.g.drain()?;
            sleep(Duration::from_secs_f64(settle));
            at += per;
            h.set_phase(p.name);
            meter.start(i, 0.0);
            loop {
                if p.on == On::Draw { self.draw(p)? } else { self.job(p)? }
                p.jobs += 1;
                h.frame("");
                if !h.alive() || h.now() >= at {
                    break;
                }
            }
            self.g.drain()?;
            meter.pause();
            if let Some(want) = &p.want {
                h.result(differ(want, &self.sample(p, 0xBAD0BEEF)?), &format!("{} results", p.name));
            }
        }
        Ok(())
    }
}

pub fn clockhunt(h: &'static Host) -> Result {
    run(h, false)
}
pub fn coldpeak(h: &'static Host) -> Result {
    run(h, true)
}

fn run(h: &'static Host, cold: bool) -> Result {
    let g = &h.gpu;
    let size = |full: u32, lite: u32| if g.validating() { lite } else { full };
    let (scalar, chain, memory, drawn) =
        (size(3_000_000, 300_000), size(1_500_000, 150_000), size(400_000, 60_000), size(2_200_000, 180_000));
    let storage = |s| Bind(s, D::STORAGE_BUFFER, 1);
    let lay = g.layout(16, SH::COMPUTE, &[g.set_layout(true, &[storage(U0), storage(T0)])?])?;
    let probe = |name, on, pipe, iterations, groups| Probe {
        name,
        on,
        pipe,
        reads_memory: false,
        iterations,
        groups,
        want: None,
        jobs: 0,
    };
    let cs = |name, on, shader: &str, iterations, groups| -> Result<Probe> {
        let pipe = g.compute_pipe(&format!("clockhunt.{shader}"), lay, SH::COMPUTE)?;
        Ok(Probe { reads_memory: shader == "CSMem", ..probe(name, on, Some(pipe), iterations, groups) })
    };
    let mut hunt = Hunt {
        h,
        g,
        graphics: Lane::new(g, g.graphics, 3)?,
        high: Lane::new(g, g.compute_high, 2)?,
        // Only read, and all zero. Separate, because Vulkan does not allow it to overlap what is written.
        chase: g.buffer(CHASE_BYTES, BU::STORAGE_BUFFER | BU::TRANSFER_DST, Mem::Gpu)?,
        seed: 1,
        acquired: Vec::new(),
        presented: Vec::new(),
    };
    let mut probes = if cold {
        vec![
            probe("CoolDown-Idle", On::Idle, None, 0, 0),
            cs("Cold-Salu-High", On::High, "CSSalu", scalar, 1)?,
            cs("Cold-Dep-High", On::High, "CSDep", chain, 1)?,
            cs("Cold-Mem-High", On::High, "CSMem", memory, 1)?,
            cs("Cold-Salu-Gfx", On::Graphics, "CSSalu", scalar, 1)?,
        ]
    } else {
        let stages = SH::VERTEX | SH::FRAGMENT;
        let gfx_lay = g.layout(16, stages, &[])?;
        let gfx = |name, vertex, fragment| -> Result<Probe> {
            let pipe = Gfx { vertex, fragment, colors: &[g.swap().format], ..Default::default() };
            Ok(probe(name, On::Draw, Some(g.graphics_pipe(&pipe, gfx_lay, stages)?), drawn, 0))
        };
        hunt.acquired = g.semaphores(3)?;
        hunt.presented = g.semaphores(g.swap().images.len())?;
        vec![
            cs("01-Salu-1Lane", On::Graphics, "CSSalu", scalar, 1)?,
            cs("02-Dep-1Lane", On::Graphics, "CSDep", chain, 1)?,
            cs("03-Mem-1Lane", On::Graphics, "CSMem", memory, 1)?,
            cs("04-Int-1Wave", On::Graphics, "CSInt", scalar, 1)?,
            cs("05-Int-4Wave", On::Graphics, "CSInt", scalar, 4)?,
            cs("06-Int-16Wave", On::Graphics, "CSInt", scalar, 16)?,
            cs("07-Fp32-1Wave", On::Graphics, "CSFp32", scalar, 1)?,
            gfx("08-Draw-Pixel", "clockhunt.VSTiny", "clockhunt.PSTiny")?,
            gfx("09-Draw-Vertex", "clockhunt.VSSpin", "clockhunt.PSSpin")?,
            cs("10-Int-High", On::High, "CSInt", scalar, 1)?,
        ]
    };
    let first = g.cmd(if cold { g.compute_high } else { g.graphics })?;
    first.begin()?;
    first.fill(&hunt.chase, 0, CHASE_BYTES, 0);
    first.submit_and_wait("fill", &[])?;

    // References while idle. The two runs use different fill values, so results that were never written cannot match.
    for p in probes.iter_mut().filter(|p| matches!(p.on, On::Graphics | On::High)) {
        h.alive();
        let want = hunt.sample(p, 0x5EED5EED)?;
        if differ(&want, &hunt.sample(p, 0xBAD0BEEF)?) != 0 {
            crate::bail!("results of {} differ while idle, so checks would not be reliable", p.name);
        }
        p.want = Some(want);
    }

    h.start_clock();
    let meter = Meter::new(h, probes.len());
    let result = hunt.measure(&mut probes, &meter, cold);
    let readings = meter.finish();

    let mut t = String::from("Probe              avg/max MHz  p99 MHz   avg/max W    jobs\n");
    for (p, r) in probes.iter().zip(&readings).filter(|x| !x.1.clocks.is_empty()) {
        let p99 = r.clocks[((r.clocks.len() - 1) as f64 * 0.99) as usize];
        let _ = writeln!(
            t,
            "{:<17} {:>6.0}/{:<5} {p99:>7}  {:>5.0}/{:<4.0} {:>6}",
            p.name,
            r.average(),
            r.max(),
            r.watt(),
            r.watt_max,
            p.jobs
        );
    }
    let mut best = ("none", 0);
    for (p, r) in probes.iter().zip(&readings) {
        if r.max() > best.1 {
            best = (p.name, r.max());
        }
    }
    let _ = write!(t, "Winner       : {}, peak {} MHz", best.0, best.1);
    h.note(t);
    result
}
