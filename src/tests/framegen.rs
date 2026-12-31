//! Frame generation: 1440p scene and 4K upscale on the graphics queue, optical flow and a 4K interpolated frame on the
//! high-priority compute queue, and a separate thread that presents interpolated and real frames in turn with even pacing.
//!  - There is one graphics queue, so rendering and presenting share it.
//!  - The 4K images stay in GENERAL: one image is sampled on two queues while it is being presented.
//!  - Threads: main = window messages and time limit; render = submits to both queues, counts frames, checks results;
//!    present = acquire, copy, present.
use crate::error::{Error, Result};
use crate::gpu::*;
use crate::host::{Host, join_for};
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering::*};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, sleep};
use std::time::Duration;

const RENDER: (u32, u32) = (2560, 1440);
const OUT: (u32, u32) = (3840, 2160);
const FLOW: (u32, u32) = (480, 270);
const RING: usize = 4;
/// Presents in flight
const LATENCY: usize = 2;
const WARMUP: i64 = 8;
const TARGET_MS: f64 = 1000.0 / 100.0;
const READ: L = L::SHADER_READ_ONLY_OPTIMAL;
/// Compute output that later submissions on the same queue sample or copy.
fn sampled_or_copied() -> Use {
    (S::COMPUTE_SHADER | S::ALL_TRANSFER, A::SHADER_READ | A::TRANSFER_READ)
}

/// Wakes one waiting thread, and remembers it if nobody waits yet.
#[derive(Default)]
struct Signal(Mutex<bool>, Condvar);
impl Signal {
    fn set(&self) {
        *self.0.lock().unwrap() = true;
        self.1.notify_one();
    }
    fn wait(&self) {
        let guard = self.0.lock().unwrap();
        *self.1.wait_timeout_while(guard, Duration::from_millis(20), |set| !*set).unwrap().0 = false;
    }
}

struct Images {
    low: Img,
    real: Img,
    flow: Img,
    interpolated: Img,
}
struct Pipes {
    render: Pipe,
    upscale: Pipe,
    flow: Pipe,
    interpolate: Pipe,
    compare: Pipe,
}

/// What the threads share. A slot's values are written before its frame number is published.
struct Shared {
    h: &'static Host,
    g: &'static Gpu,
    p: Pipes,
    smp: vk::Sampler,
    /// The last one belongs to the result check.
    images: Vec<Images>,
    /// Last present of each ring slot, optical flow value and frame interval (f64 bits).
    presented: [AtomicU64; RING],
    optical: [AtomicU64; RING],
    interval: [AtomicU64; RING],
    /// Newest frame made and shown
    produced: AtomicI64,
    consumed: AtomicI64,
    made: Signal,
    shown: Signal,
    stop: AtomicBool,
    error: Mutex<Option<String>>,
    /// The system timer is too coarse for pacing.
    coarse: AtomicBool,
    rendered: AtomicU64,
    shown_interpolated: AtomicU64,
    shown_real: AtomicU64,
}

/// Sampled image that stays in GENERAL
fn tex(w: Writes, slot: u32, i: &Img) -> Writes {
    w.tex_in(slot, 0, i.view, L::GENERAL)
}
fn poison(c: &Cmd, i: &Img) {
    c.full_barrier();
    c.clear(i, [1.0, 0.0, 1.0, 0.0]);
    c.full_barrier();
}

impl Shared {
    fn new(h: &'static Host) -> Result<Shared> {
        let g = &h.gpu;
        let binds = [
            Bind(T0, D::SAMPLED_IMAGE, 1),
            Bind(T0 + 1, D::SAMPLED_IMAGE, 1),
            Bind(T0 + 2, D::SAMPLED_IMAGE, 1),
            Bind(U0, D::STORAGE_IMAGE, 1),
            Bind(U0 + 1, D::STORAGE_BUFFER, 1),
            Bind(S0, D::SAMPLER, 1),
        ];
        let lay = g.layout(32, SH::COMPUTE, &[g.set_layout(true, &binds)?])?;
        let pipe = |n: &str| g.compute_pipe(&format!("framegen.{n}"), lay, SH::COMPUTE);
        let usage = IU::STORAGE | IU::SAMPLED | IU::TRANSFER_DST;
        let image = |size: (u32, u32), format, extra| g.image(size.0, size.1, 1, format, usage | extra, 1);
        let images = || -> Result<Images> {
            Ok(Images {
                low: image(RENDER, F::R8G8B8A8_UNORM, IU::empty())?,
                real: image(OUT, F::R8G8B8A8_UNORM, IU::TRANSFER_SRC)?,
                flow: image(FLOW, F::R16G16_SFLOAT, IU::empty())?,
                interpolated: image(OUT, F::R8G8B8A8_UNORM, IU::TRANSFER_SRC)?,
            })
        };
        Ok(Shared {
            h,
            g,
            p: Pipes {
                render: pipe("CSRender1440")?,
                upscale: pipe("CSUpscale4K")?,
                flow: pipe("CSOpticalFlow")?,
                interpolate: pipe("CSInterpolate4K")?,
                compare: pipe("CSCompare")?,
            },
            smp: g.sampler(true, false, 0.0)?,
            images: (0..=RING).map(|_| images()).collect::<Result<_>>()?,
            presented: Default::default(),
            optical: Default::default(),
            interval: Default::default(),
            produced: AtomicI64::new(-1),
            consumed: AtomicI64::new(-1),
            made: Signal::default(),
            shown: Signal::default(),
            stop: AtomicBool::new(false),
            error: Mutex::new(None),
            coarse: AtomicBool::new(false),
            rendered: AtomicU64::new(0),
            shown_interpolated: AtomicU64::new(0),
            shown_real: AtomicU64::new(0),
        })
    }

    fn pass(&self, c: &Cmd, p: &Pipe, w: Writes, frame: u32, size: (u32, u32), from: (u32, u32), slot: u32) {
        let constants = [frame, size.0, size.1, from.0, from.1, slot, 0, 0];
        c.run(p, &w, &constants, size.0.div_ceil(8), size.1.div_ceil(8));
    }
    /// Passes 1 and 2: 1440p scene, then the 4K upscale with the previous 4K frame as history. `low` is in GENERAL before and
    /// after.
    fn record_render(&self, c: &Cmd, frame: u32, to: &Images, previous: &Img) {
        let low = &to.low;
        self.pass(c, &self.p.render, Writes::new().storage(U0, low.view), frame, RENDER, RENDER, 0);
        c.image_barrier(low, (L::GENERAL, READ), CS_WRITE, CS_READ);
        let w = tex(Writes::new().tex(T0, low.view), T0 + 1, previous).storage(U0, to.real.view).smp(S0, self.smp);
        self.pass(c, &self.p.upscale, w, frame, OUT, RENDER, 0);
        c.image_barrier(low, (READ, L::GENERAL), CS_DONE, CS_WRITE);
        c.barrier(CS_WRITE, sampled_or_copied());
    }
    /// Passes 3 and 4: 1/8-resolution optical flow, then the 4K motion-compensated frame. `flow` is in GENERAL before and after.
    fn record_flow(&self, c: &Cmd, frame: u32, to: &Images, previous: &Img) {
        let (flow, both) = (&to.flow, || tex(tex(Writes::new(), T0, previous), T0 + 1, &to.real).smp(S0, self.smp));
        self.pass(c, &self.p.flow, both().storage(U0, flow.view), frame, FLOW, OUT, 0);
        c.image_barrier(flow, (L::GENERAL, READ), CS_WRITE, CS_READ);
        let w = both().tex(T0 + 2, flow.view).storage(U0, to.interpolated.view);
        self.pass(c, &self.p.interpolate, w, frame, OUT, FLOW, 0);
        c.image_barrier(flow, (READ, L::GENERAL), CS_DONE, CS_WRITE);
        c.barrier(CS_WRITE, sampled_or_copied());
    }

    fn stopped(&self) -> bool {
        self.stop.load(Acquire) || self.g.failed()
    }
    fn halt(&self) {
        self.stop.store(true, Release);
        self.made.set();
        self.shown.set();
    }
    /// Sleeps only if the system timer is fine enough, otherwise spins: a 15 ms timer would halve the frame rate.
    fn pace_until(&self, ms: f64) {
        loop {
            let left = ms - self.h.now() * 1000.0;
            if left <= 0.0 || self.stop.load(Relaxed) {
                return;
            }
            if left > 2.5 && !self.coarse.load(Relaxed) {
                sleep(Duration::from_millis(1));
            } else {
                (0..64).for_each(|_| std::hint::spin_loop());
            }
        }
    }
    /// Runs the body of a thread and stops the others when it ends.
    fn guard(&self, name: &str, r: Result) {
        match r {
            Ok(()) | Err(Error::Stopped) => {}
            Err(Error::Vk(r, at)) => self.g.fail(r, &at),
            Err(e) => *self.error.lock().unwrap() = Some(format!("{name} thread: {e}")),
        }
        self.halt();
    }
    fn rates(&self, head: &str, seconds: f64) -> String {
        let [r, a, b] = [&self.rendered, &self.shown_interpolated, &self.shown_real].map(|n| n.load(Relaxed));
        let s = seconds.max(0.001);
        format!(
            "{head}{r} rendered ({:.1} fps), {a} interpolated + {b} real presented ({:.1} per second)",
            r as f64 / s,
            (a + b) as f64 / s
        )
    }
    fn progress(&self) -> u64 {
        [&self.rendered, &self.shown_interpolated, &self.shown_real].iter().map(|n| n.load(Relaxed)).sum()
    }
}

struct Renderer {
    s: Arc<Shared>,
    render_cmd: [Cmd; RING],
    flow_cmd: [Cmd; RING],
    check_cmd: Cmd,
    count: Buf,
    back: Buf,
    // Last use of each ring slot on the two queues
    used_gfx: [u64; RING],
    used_flow: [u64; RING],
    /// Submission of the check that is running, 0 = none
    checking: u64,
    checks: u32,
}
impl Renderer {
    /// The slot must be idle on all queues before it is written again.
    fn wait_slot(&self, s: usize) -> Result {
        let g = self.s.g;
        g.wait(g.graphics, self.used_gfx[s], "render slot")?;
        g.wait(g.compute_high, self.used_flow[s], "optical flow slot")?;
        g.wait(g.graphics, self.s.presented[s].load(Acquire), "present slot")
    }
    fn generate(&mut self, n: i64, check: bool) -> Result {
        let (sh, g) = (self.s.clone(), self.s.g);
        let s = n as usize % RING;
        let prev = (s + RING - 1) % RING;
        let (f, to, previous) = (n as u32, &sh.images[s], &sh.images[prev].real);
        // One barrier covers earlier rendering, checks and presents on this queue. The optical flow queue read this slot's
        // real frame last three frames ago: wait for it.
        let c = self.render_cmd[s];
        let written = (S::COMPUTE_SHADER | S::ALL_TRANSFER, A::SHADER_WRITE | A::TRANSFER_WRITE);
        c.begin()?;
        c.barrier(written, CS_RW);
        if check {
            poison(&c, &to.real);
        }
        sh.record_render(&c, f, to, previous);
        let rendered = c.submit("render", &[(g.compute_high, self.used_flow[s])])?;
        (self.used_gfx[s], self.used_gfx[prev]) = (rendered, rendered);
        // Waiting for this also waits for everything submitted to the graphics queue before it, including the last present that
        // read this slot's interpolated frame.
        let c = self.flow_cmd[s];
        c.begin()?;
        c.barrier(CS_WRITE, CS_RW);
        if check {
            poison(&c, &to.interpolated);
        }
        sh.record_flow(&c, f, to, previous);
        let flowed = c.submit("optical flow", &[(g.graphics, rendered)])?;
        (self.used_flow[s], self.used_flow[prev]) = (flowed, flowed);
        sh.optical[s].store(flowed, Relaxed);
        if check { self.verify(f, s, prev, flowed) } else { Ok(()) }
    }
    /// Repeats all four passes for this frame on the graphics queue and compares both 4K images on the GPU.
    fn verify(&mut self, f: u32, s: usize, prev: usize, flowed: u64) -> Result {
        let (sh, g, c) = (&self.s, self.s.g, self.check_cmd);
        let (made, again, previous) = (&sh.images[s], &sh.images[RING], &sh.images[prev].real);
        c.begin()?;
        poison(&c, &again.real);
        poison(&c, &again.interpolated);
        c.fill(&self.count, 0, 16, 0);
        c.full_barrier();
        sh.record_render(&c, f, again, previous);
        sh.record_flow(&c, f, again, previous);
        for (i, (a, b)) in
            (0..).zip([(&made.real, &again.real), (&made.interpolated, &again.interpolated)])
        {
            let w = tex(tex(Writes::new(), T0, a), T0 + 1, b).buf(U0 + 1, &self.count);
            sh.pass(&c, &sh.p.compare, w, f, OUT, (0, 0), i);
            c.barrier(CS_RW, CS_RW);
        }
        c.full_barrier();
        c.copy(&self.count, 0, &self.back, 0, 16);
        c.host_barrier();
        let v = c.submit("result check", &[(g.compute_high, flowed)])?;
        (self.used_gfx[s], self.used_gfx[prev]) = (v, v);
        self.checking = v;
        Ok(())
    }
    fn collect(&mut self, wait: bool) -> Result {
        let g = self.s.g;
        if self.checking == 0 || (!wait && g.completed(g.graphics)? < self.checking) {
            return Ok(());
        }
        g.wait(g.graphics, self.checking, "result check")?;
        self.checking = 0;
        self.checks += 1;
        const PIXELS: u32 = OUT.0 * OUT.1;
        for (i, what) in ["upscaled 4K frame", "interpolated 4K frame"].into_iter().enumerate() {
            let (wrong, compared) = (self.back.u32(i * 2), self.back.u32(i * 2 + 1));
            self.s.h.result(if compared != PIXELS { PIXELS } else { wrong } as u64, what);
        }
        Ok(())
    }

    fn run(&mut self) -> Result {
        let (sh, h) = (self.s.clone(), self.s.h);
        let mut last = h.now() * 1000.0;
        let mut next_check = h.now() + 0.5;
        for n in WARMUP.. {
            // Stay at most 2 frames ahead of the present thread, so a slot that is still shown or used as history is never
            // overwritten.
            while n - sh.consumed.load(Acquire) > RING as i64 - 2 {
                if sh.stopped() {
                    return Ok(());
                }
                sh.shown.wait();
            }
            if sh.stopped() {
                return Ok(());
            }
            let s = n as usize % RING;
            self.wait_slot(s)?;
            self.collect(false)?;
            let now = h.now() * 1000.0;
            let interval = if n == WARMUP { TARGET_MS } else { (now - last).clamp(4.0, 25.0) };
            last = now;
            let check = self.checking == 0 && h.now() >= next_check;
            if check {
                next_check = h.now() + 1.0;
            }
            self.generate(n, check)?;
            sh.interval[s].store(interval.to_bits(), Relaxed);
            sh.produced.store(n, Release);
            sh.made.set();
            sh.rendered.fetch_add(1, Relaxed);
            h.frame("");
            sh.pace_until(last + TARGET_MS);
        }
        Ok(())
    }
}

struct Presenter {
    s: Arc<Shared>,
    cmd: [Cmd; LATENCY],
    acquired: Vec<vk::Semaphore>,
    done: Vec<vk::Semaphore>,
    value: [u64; LATENCY],
    n: usize,
}
impl Presenter {
    /// `optical` = value to wait for, 0 = the image comes from this queue, whose rendering ends with the barrier.
    fn show(&mut self, image: &Img, optical: u64) -> Result<u64> {
        let (g, sw) = (self.s.g, self.s.g.swap());
        let i = self.n % LATENCY;
        self.n += 1;
        g.wait(g.graphics, self.value[i], "present")?;
        let k = g.acquire(self.acquired[i])?;
        let (c, to) = (self.cmd[i], sw.images[k]);
        c.begin()?;
        c.swap_barrier(to, (L::UNDEFINED, L::TRANSFER_DST_OPTIMAL), COLOR_DONE, COPY_WRITE);
        c.blit(image, L::GENERAL, to, sw.w, sw.h, (sw.w, sw.h) != OUT);
        c.swap_barrier(to, (L::TRANSFER_DST_OPTIMAL, L::PRESENT_SRC_KHR), COPY_WRITE, NONE);
        let v = c.submit_frame("present copy", &[(g.compute_high, optical)], self.acquired[i], self.done[k])?;
        self.value[i] = v;
        g.present(self.done[k], k)?;
        Ok(v)
    }
    fn run(&mut self) -> Result {
        let sh = self.s.clone();
        for n in WARMUP.. {
            while n > sh.produced.load(Acquire) {
                if sh.stopped() {
                    return Ok(());
                }
                sh.made.wait();
            }
            if sh.stopped() {
                return Ok(());
            }
            let s = n as usize % RING;
            let half = (f64::from_bits(sh.interval[s].load(Relaxed)) * 0.5).clamp(2.5, 7.5);
            let start = sh.h.now() * 1000.0;
            self.show(&sh.images[s].interpolated, sh.optical[s].load(Relaxed))?;
            sh.shown_interpolated.fetch_add(1, Relaxed);
            sh.pace_until(start + half); // even gap between the interpolated and the real frame
            if sh.stopped() {
                return Ok(());
            }
            let v = self.show(&sh.images[s].real, 0)?;
            sh.shown_real.fetch_add(1, Relaxed);
            sh.presented[s].store(v, Release);
            sh.consumed.store(n, Release);
            sh.shown.set();
        }
        Ok(())
    }
}

pub fn run(h: &'static Host) -> Result {
    let g = &h.gpu;
    let sh = Arc::new(Shared::new(h)?);
    let count_use = BU::STORAGE_BUFFER | BU::TRANSFER_SRC | BU::TRANSFER_DST;
    let mut r = Renderer {
        s: sh.clone(),
        render_cmd: g.cmds(g.graphics)?,
        flow_cmd: g.cmds(g.compute_high)?,
        check_cmd: g.cmd(g.graphics)?,
        count: g.buffer(64, count_use, Mem::Gpu)?,
        back: g.buffer(64, BU::TRANSFER_DST, Mem::Readback)?,
        used_gfx: [0; RING],
        used_flow: [0; RING],
        checking: 0,
        checks: 0,
    };
    let mut p = Presenter {
        s: sh.clone(),
        cmd: g.cmds(g.graphics)?,
        acquired: g.semaphores(LATENCY)?,
        done: g.semaphores(g.swap().images.len())?,
        value: [0; LATENCY],
        n: 0,
    };

    // All images start at zero: the first frames read history that no pass has written.
    let c = r.check_cmd;
    c.begin()?;
    for i in sh.images.iter().flat_map(|i| [&i.low, &i.real, &i.flow, &i.interpolated]) {
        c.image_barrier(i, (L::UNDEFINED, L::GENERAL), NONE, COPY_WRITE);
        c.clear(i, [0.0; 4]);
    }
    c.full_barrier();
    c.submit_and_wait("clear", &[])?;

    h.set_phase("Warmup"); // the same frames without presenting; the results must repeat while the GPU is idle
    for n in 0..WARMUP {
        h.check_alive()?;
        r.wait_slot(n as usize % RING)?;
        r.generate(n, n % 4 == 3)?;
        r.collect(true)?;
        h.frame("");
    }
    h.trust_checks()?;
    g.drain()?;
    sh.produced.store(WARMUP - 1, Release);
    sh.consumed.store(WARMUP - 1, Release);
    r.checks = 0;
    let shortest_sleep = (0..5)
        .map(|_| {
            let t = h.now();
            sleep(Duration::from_millis(1));
            h.now() - t
        })
        .fold(f64::MAX, f64::min);
    let coarse = shortest_sleep > 0.003;
    sh.coarse.store(coarse, Relaxed);

    h.start_clock();
    h.set_phase("FrameGen");
    let begin = h.now();
    let (s1, s2) = (sh.clone(), sh.clone());
    let render = thread::spawn(move || {
        let result = r.run();
        s1.guard("render", result);
        r
    });
    let present = thread::spawn(move || {
        let result = p.run();
        s2.guard("present", result);
    });
    let (mut log, mut moved_at, mut seen) = (begin, begin, 0);
    while h.alive() && !sh.stop.load(Acquire) {
        // This thread keeps the host's watchdog fed, so it has to notice a driver call that never returns in the other two.
        let progress = sh.progress();
        if progress != seen {
            (seen, moved_at) = (progress, h.now());
        } else if h.now() - moved_at > 15.0 {
            g.fail(vk::Result::TIMEOUT, "frame loop (no frame for 15 s)");
            break;
        }
        if h.now() - log >= 10.0 {
            log = h.now();
            println!("{}", sh.rates("  ", log - begin));
        }
        sleep(Duration::from_millis(10));
    }
    let ran = h.now() - begin;
    sh.halt();
    // Never wait forever for a stuck thread. 15 s is longer than one 10 s GPU wait, so a real stall is reported by the thread
    // itself. `alive` keeps the window served.
    let until = h.now() + if g.failed() { 3.0 } else { 15.0 };
    while !(join_for(&render, 0.01) && join_for(&present, 0.01)) {
        h.alive();
        if h.now() >= until {
            g.fail(vk::Result::TIMEOUT, "a render or present thread did not stop");
            return Err(Error::Stopped);
        }
    }
    let mut r = render.join().map_err(|_| "the render thread panicked")?;
    present.join().map_err(|_| "the present thread panicked")?;
    let last = r.collect(true);
    h.note(sh.rates("Frames       : ", ran));
    let timer = if coarse { "; system timer is coarse, pacing by spinning" } else { "" };
    h.note(format!("Checks       : {} frames recomputed and compared{timer}", r.checks));
    last?;
    if let Some(e) = sh.error.lock().unwrap().take() {
        return Err(Error::Msg(e));
    }
    let idle = [&sh.shown_real, &sh.shown_interpolated].iter().any(|n| n.load(Relaxed) == 0);
    if ran > 3.0 && (r.checks == 0 || idle) {
        return Err("not every part of the test ran".into());
    }
    Ok(())
}
