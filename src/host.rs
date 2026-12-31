//! Everything a test needs besides its own GPU work: time, sensors, notes, result checks and the report.
use crate::error::{Error, Result};
use crate::gpu::{Gpu, vk};
use crate::platform::{self, Input, Process, Reading, Sensors, Window};
use std::collections::HashMap;
use std::fmt::Write as _;
use std::fs::File;
use std::io::Write as _;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
use std::thread;
use std::time::{Duration, Instant};

/// Exit codes of a test and of the launcher.
pub mod code {
    pub const OK: i32 = 0;
    pub const ERROR: i32 = 1;
    /// A real hang.
    pub const DEVICE_LOST: i32 = 2;
    pub const WRONG_RESULTS: i32 = 3;
    pub const STALL: i32 = 4;
    pub const INVALID: i32 = 5;
    /// Launcher only.
    pub const HANG_RECORDED: i32 = 6;
    /// The user ended it early, and nothing had failed until then.
    pub const STOPPED: i32 = 7;
}

/// The files through which tests that run together and the launcher find each other.
pub mod meet {
    use std::path::{Path, PathBuf};
    /// Written by a test when it is set up.
    pub fn ready(dir: &Path, pid: u32) -> PathBuf {
        dir.join(format!("{pid}.ready"))
    }
    /// Written by the launcher when all are.
    pub fn go(dir: &Path) -> PathBuf {
        dir.join("go")
    }
}

#[derive(Clone, Copy, PartialEq)]
pub enum View {
    None,
    Small,
    Full,
}
/// Never returns to the caller while a thread is stuck in the driver, so everything it uses lives as long as the process.
pub type TestFn = fn(&'static Host) -> Result;

pub struct Options {
    pub name: String,
    pub seconds: f64,
    pub parent: Option<u32>,
    pub logs: PathBuf,
    /// Start of the names of the log files [default: made from the test and the time]
    pub stem: Option<String>,
    pub validate: bool,
    /// Ends the test early when standard input closes.
    pub stop_on_stdin: bool,
    /// Where tests that run together wait for each other.
    pub meet: Option<PathBuf>,
}

struct Sample {
    time: f64,
    phase: Arc<str>,
    r: Reading,
}
#[derive(Default, Clone, Copy)]
struct Frames {
    n: u64,
    seconds: f64,
}
struct State {
    phase: Arc<str>,
    samples: Vec<Sample>,
    notes: Vec<String>,
    frames: HashMap<Arc<str>, Frames>,
    last_frame: f64,
    parent_checked: f64,
    telemetry: String, // lines not yet in the file, see `save`
    frame_log: String,
    mismatches: u64,
    checks: u64,
    not_run: Option<String>,
    display_lost: bool,
}
struct Logs {
    telemetry: File,
    frames: File,
}

pub struct Host {
    pub gpu: Gpu,
    window: Option<Window>,
    pub seconds: f64,
    power_limit: Option<i32>, // see `Sensors::power_limit`
    start: Instant,
    end: AtomicU64,  // seconds as f64 bits, 0 = no limit yet
    beat: AtomicU64, // the same: when the test last reported progress
    stop: AtomicBool,
    parent: Option<Process>,
    parent_gone: AtomicBool,
    closed: AtomicBool, // by the user
    stem: PathBuf,
    meet: Mutex<Option<PathBuf>>, // None once everyone is ready
    state: Mutex<State>,
    logs: Mutex<Logs>,
}

impl Host {
    fn new(o: &Options, view: View) -> Result<(Host, Option<Sensors>)> {
        platform::precise_sleep();
        let window = match view {
            View::None => None,
            v => Some(Window::open(&format!("clockmaxxer {}", o.name), (v == View::Small).then_some((1280, 720)))?),
        };
        let gpu = Gpu::new(window.as_ref(), o.validate)?;
        let stem = o.logs.join(o.stem.clone().unwrap_or_else(|| log_stem(&o.name)));
        let create = |end: &str, head: &str| -> Result<File> {
            let path = with_end(&stem, end);
            let file = File::create(&path).and_then(|mut f| writeln!(f, "{head}").and_then(|_| f.sync_all()).map(|_| f));
            Ok(file.map_err(|e| format!("Cannot write {}: {e}", path.display()))?)
        };
        let logs = Logs {
            telemetry: create(
                "_telemetry.csv",
                "TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,VoltageMv,BoardPowerW,HotspotTempC",
            )?,
            frames: create("_frames.csv", "TimeSec,Phase,FrameMs,Tag")?,
        };
        platform::sync_folder(&o.logs);
        let state = State {
            phase: "Setup".into(),
            samples: Vec::new(),
            notes: Vec::new(),
            frames: HashMap::new(),
            last_frame: 0.0,
            parent_checked: 0.0,
            telemetry: String::new(),
            frame_log: String::new(),
            mismatches: 0,
            checks: 0,
            not_run: None,
            display_lost: false,
        };
        let sensors = Sensors::open(gpu.vendor, gpu.pci.as_deref()).filter(|s| s.read().is_some());
        let host = Host {
            power_limit: sensors.as_ref().and_then(|s| s.power_limit()),
            gpu,
            window,
            seconds: o.seconds.clamp(5.0, 180.0),
            start: Instant::now(),
            end: AtomicU64::new(0),
            beat: AtomicU64::new(0),
            stop: AtomicBool::new(false),
            parent: o.parent.and_then(Process::find),
            parent_gone: AtomicBool::new(false),
            closed: AtomicBool::new(false),
            stem,
            meet: Mutex::new(o.meet.clone()),
            state: Mutex::new(state),
            logs: Mutex::new(logs),
        };
        Ok((host, sensors))
    }
    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// Reads the sensors about 300 times a second.
    fn sample(&self, sensors: &Sensors) {
        while !self.stop.load(Ordering::Acquire) {
            if let Some(r) = sensors.read() {
                let mut s = self.state();
                let (time, phase) = (self.now(), s.phase.clone());
                let _ = writeln!(
                    s.telemetry,
                    "{time:.3},{phase},{},{},{},{},{},{}",
                    r.clock, r.mem_clock, r.busy, r.millivolt, r.watt, r.hot
                );
                s.samples.push(Sample { time, phase, r });
            }
            thread::sleep(Duration::from_millis(3));
        }
    }
    /// Writes the new lines to the files. Apart from the threads that make them, so that a slow disk does not disturb the test.
    /// `sync`: also makes the disk store them, so that they survive if the whole system goes down.
    fn save(&self, sync: bool) {
        let mut logs = self.logs.lock().unwrap_or_else(|e| e.into_inner());
        let (telemetry, frames) = {
            let mut s = self.state();
            (std::mem::take(&mut s.telemetry), std::mem::take(&mut s.frame_log))
        };
        let _ = logs.telemetry.write_all(telemetry.as_bytes());
        let _ = logs.frames.write_all(frames.as_bytes());
        if sync {
            let _ = logs.telemetry.sync_data();
            let _ = logs.frames.sync_data();
        }
    }
    /// Twice a second to the files, which the GUI reads, and once a second to the disk.
    fn saver(&self) {
        let mut sync = false;
        while !self.stop.load(Ordering::Acquire) {
            self.save(sync);
            sync = !sync;
            thread::sleep(Duration::from_millis(500));
        }
    }
    /// If a driver call never returns, no GPU wait can time out: writes a short report and ends the process as a stall.
    /// Runs apart from the sensors, because reading those can block too while the driver recovers.
    fn watchdog(&self) {
        while !self.stop.load(Ordering::Acquire) {
            let beat = f64::from_bits(self.beat.load(Ordering::Relaxed));
            if beat > 0.0 && self.now() - beat > 45.0 {
                let phase = self.state().phase.clone();
                let v = format!("STALL: no progress for 45 s in phase {phase}");
                let _ = write_synced(&with_end(&self.stem, "_report.txt"), &format!("Verdict      : {v}\n"));
                println!("VULKAN RESULT: {v}");
                self.save(true);
                std::process::exit(code::STALL);
            }
            thread::sleep(Duration::from_millis(250));
        }
    }

    // ---- time and phases ------------------------------------------------------------------------

    /// Seconds since the start.
    pub fn now(&self) -> f64 {
        self.start.elapsed().as_secs_f64()
    }
    pub fn end(&self) -> f64 {
        f64::from_bits(self.end.load(Ordering::Relaxed))
    }
    /// When tests run together: says that this one is ready, then waits until all are. Each test is started only when the one
    /// before it waits here, so it sets itself up and sizes its load on a GPU that is otherwise idle. The test must have no GPU
    /// work left. `start_clock` does this too; call it earlier only if the setup would get in the way of the others.
    pub fn wait_for_others(&self) {
        let Some(meet) = self.meet.lock().unwrap().take() else { return };
        self.set_phase("Waiting");
        if let Err(e) = std::fs::write(meet::ready(&meet, std::process::id()), "") {
            self.note(format!("Cannot tell the launcher that this test is ready: {e}"));
        }
        while !meet::go(&meet).exists() && self.alive() {
            thread::sleep(Duration::from_millis(5));
        }
    }
    /// Starts the time limit. Call after setup and calibration, with no GPU work left.
    pub fn start_clock(&self) {
        self.wait_for_others();
        self.end.store((self.now() + self.seconds).to_bits(), Ordering::Relaxed);
        println!("CLOCK STARTED"); // read by the GUI
    }
    pub fn set_phase(&self, phase: &str) {
        let mut s = self.state();
        s.phase = phase.into();
        s.last_frame = self.now();
    }
    pub fn phase(&self) -> Arc<str> {
        self.state().phase.clone()
    }
    /// Call once per frame or job, on the main thread. False = stop now: time is up, failure, the window was
    /// closed, or the parent process ended.
    pub fn alive(&self) -> bool {
        let t = self.now();
        self.beat.store(t.to_bits(), Ordering::Relaxed);
        match self.window.as_ref().map_or(Input::Nothing, |w| w.pump()) {
            Input::Nothing => {}
            Input::Escape => self.stop_early("Esc was pressed"),
            Input::Closed => self.stop_early("the window was closed"),
            // Not the user: the desktop itself may have crashed, as after a GPU reset.
            Input::Lost => self.state().display_lost = true,
        }
        if let Some(p) = &self.parent {
            let mut s = self.state();
            if t > s.parent_checked + 0.25 {
                s.parent_checked = t;
                drop(s);
                if p.exited() {
                    self.parent_gone.store(true, Ordering::Relaxed);
                }
            }
        }
        !self.broken() && (self.end() == 0.0 || t < self.end())
    }
    fn stop_early(&self, why: &str) {
        if !self.closed.swap(true, Ordering::Relaxed) {
            self.note(format!("Stopped early: {why}"));
        }
    }
    /// The run cannot go on, whatever the time.
    pub fn broken(&self) -> bool {
        self.gpu.failed()
            || self.parent_gone.load(Ordering::Relaxed)
            || self.closed.load(Ordering::Relaxed)
            || self.state().display_lost
    }
    /// `alive`, as an error.
    pub fn check_alive(&self) -> Result {
        if self.alive() { Ok(()) } else { Err(Error::Stopped) }
    }
    /// Counts a frame. Long and tagged ones go to the frame log.
    pub fn frame(&self, tag: &str) {
        let t = self.now();
        let mut s = self.state();
        let seconds = t - s.last_frame;
        s.last_frame = t;
        let phase = s.phase.clone();
        let f = s.frames.entry(phase.clone()).or_default();
        f.n += 1;
        f.seconds += seconds;
        if seconds > 0.003 || !tag.is_empty() {
            let _ = writeln!(s.frame_log, "{t:.4},{phase},{:.2},{tag}", seconds * 1000.0);
        }
    }

    // ---- sensors --------------------------------------------------------------------------------

    /// Newest clock reading in MHz, 0 = unknown.
    pub fn last_clock(&self) -> i32 {
        self.state().samples.last().map_or(0, |s| s.r.clock)
    }
    /// Average power over the last `seconds`, 0 = unknown.
    pub fn recent_power(&self, seconds: f64) -> f64 {
        let from = self.now() - seconds;
        let s = self.state();
        let (n, sum) =
            s.samples.iter().rev().take_while(|x| x.time > from).fold((0, 0), |a, x| (a.0 + 1, a.1 + x.r.watt));
        if n == 0 { 0.0 } else { sum as f64 / n as f64 }
    }

    /// Power levels for this card, from ones made for the RX 9070 XT.
    pub fn power_levels<const N: usize>(&self, made_for: [i32; N]) -> [i32; N] {
        if let Some(limit) = self.power_limit {
            self.note(format!("Power levels : adapted to the power limit of {limit} W"));
        }
        if self.recent_power(5.0) == 0.0 {
            self.note("Power levels : not held, because there are no power readings");
        }
        made_for.map(|w| scaled(w, self.power_limit))
    }

    // ---- results --------------------------------------------------------------------------------

    /// Prints a line and adds it to the report.
    pub fn note(&self, t: impl Into<String>) {
        let t = t.into();
        println!("{t}");
        self.state().notes.push(t);
    }
    /// Counts one result check with this many wrong values.
    pub fn result(&self, wrong: u64, what: &str) {
        let phase = {
            let mut s = self.state();
            s.checks += 1;
            s.mismatches += wrong;
            s.phase.clone()
        };
        if wrong != 0 {
            self.note(format!("WRONG RESULTS: {wrong} in {what}, phase {phase}"));
        }
    }
    pub fn mismatches(&self) -> u64 {
        self.state().mismatches
    }
    /// Fails if the results made so far, on an idle GPU, are not all right.
    pub fn trust_checks(&self) -> Result {
        if self.mismatches() == 0 {
            return Ok(());
        }
        Err("results differ while idle, so checks would not be reliable".into())
    }
    /// The test could not do its work.
    pub fn not_run(&self, why: String) {
        self.state().not_run = Some(why);
    }

    fn finish(&self, error: Option<String>) -> i32 {
        self.beat.store(0, Ordering::Relaxed);
        let (validation_errors, warnings, messages) = self.gpu.validation_log();
        let failure = self.gpu.failure();
        let s = self.state();
        let (code, verdict) = match &*failure {
            Some(f) if f.result == vk::Result::ERROR_DEVICE_LOST => (code::DEVICE_LOST, format!("DEVICE LOST at {}", f.at)),
            Some(f) if f.result == vk::Result::TIMEOUT => (code::STALL, format!("STALL at {}", f.at)),
            Some(f) => (code::ERROR, format!("ERROR: {:?} ({}) at {}", f.result, f.result.as_raw(), f.at)),
            None => match (error, &s.not_run) {
                (Some(e), _) => (code::ERROR, format!("TEST ERROR: {e}")),
                (_, Some(why)) => (code::ERROR, format!("NOT RUN: {why}")),
                _ if s.display_lost => {
                    (code::ERROR, "TEST ERROR: the connection to the desktop was lost. It may have crashed".to_string())
                }
                _ if s.mismatches != 0 => (code::WRONG_RESULTS, format!("WRONG RESULTS: {}", s.mismatches)),
                _ if validation_errors != 0 => {
                    (code::INVALID, format!("INVALID TEST: {validation_errors} validation errors"))
                }
                _ if self.closed.load(Ordering::Relaxed) => {
                    (code::STOPPED, "Stopped early by the user, no failure seen until then".to_string())
                }
                _ => (code::OK, "No failure seen in this run".to_string()),
            },
        };
        let mut t = String::new();
        let _ = writeln!(t, "Verdict      : {verdict}");
        let _ = writeln!(t, "GPU          : {} | {}", self.gpu.name, self.gpu.driver);
        let now = self.now();
        let _ = writeln!(t, "Finished     : {}, {now:.1} s after start, phase {}", platform::local_time(), s.phase);
        let _ = writeln!(t, "Results      : {} checks, {} wrong values", s.checks, s.mismatches);
        s.notes.iter().for_each(|n| t.extend([n, "\n"]));
        let peak = phase_table(&mut t, &s.samples, &s.frames);
        let _ = writeln!(t, "Highest clock: {peak} MHz");
        if self.gpu.validating() {
            let _ = writeln!(t, "Validation   : {validation_errors} errors, {warnings} warnings");
            for m in &messages {
                let _ = writeln!(t, "  {}", m.chars().take(1200).collect::<String>());
            }
        }
        if code == code::DEVICE_LOST || code == code::STALL {
            let _ = writeln!(t, "\nLast sensor readings:");
            for x in &s.samples[s.samples.len().saturating_sub(60)..] {
                let r = &x.r;
                let _ = writeln!(
                    t,
                    "  {:>8.2}s {:<14} {:>5} MHz {:>5} mV {:>4} W {:>3}% {:>3}C",
                    x.time, x.phase, r.clock, r.millivolt, r.watt, r.busy, r.hot
                );
            }
        }
        let path = with_end(&self.stem, "_report.txt");
        drop(s);
        if let Err(e) = write_synced(&path, &t) {
            println!("Cannot write {}: {e}", path.display());
        }
        self.save(true);
        println!("{t}\nVULKAN RESULT: {verdict}");
        code
    }
}

/// Power limit of the card the levels were made for: AMD's figure for the RX 9070 XT, in watts.
const REFERENCE_LIMIT: i32 = 304;
/// The same share of another card's power limit.
fn scaled(watt: i32, limit: Option<i32>) -> i32 {
    limit.map_or(watt, |l| (watt as f64 * l as f64 / REFERENCE_LIMIT as f64).round() as i32)
}

/// Start of the names of the log files of a test that starts now.
pub fn log_stem(test: &str) -> String {
    format!("vk_{test}_{}", platform::local_time().file_stamp())
}
/// Returns when the disk has stored it.
fn write_synced(path: &Path, text: &str) -> std::io::Result<()> {
    let mut f = File::create(path)?;
    f.write_all(text.as_bytes())?;
    f.sync_all()
}
fn with_end(stem: &Path, end: &str) -> PathBuf {
    let mut p = stem.as_os_str().to_owned();
    p.push(end);
    p.into()
}

/// One line per phase, in the order they ran. Returns the highest clock.
fn phase_table(t: &mut String, samples: &[Sample], frames: &HashMap<Arc<str>, Frames>) -> i32 {
    #[derive(Default)]
    struct Row {
        n: u32,
        clock: i64,
        watt: i64,
        clock_max: i32,
        watt_max: i32,
        hot: i32,
        over: f64,
    }
    let mut rows: Vec<(Arc<str>, Row)> = Vec::new();
    let mut index: HashMap<Arc<str>, usize> = HashMap::new();
    let mut last = None;
    for x in samples {
        let i = *index.entry(x.phase.clone()).or_insert_with(|| {
            rows.push((x.phase.clone(), Row::default()));
            rows.len() - 1
        });
        let r = &mut rows[i].1;
        r.n += 1;
        r.clock += x.r.clock as i64;
        r.watt += x.r.watt as i64;
        r.clock_max = r.clock_max.max(x.r.clock);
        r.watt_max = r.watt_max.max(x.r.watt);
        r.hot = r.hot.max(x.r.hot);
        if let Some(last) = last
            && x.r.clock >= 3300
        {
            r.over += f64::min(0.1, x.time - last);
        }
        last = Some(x.time);
    }
    let _ = writeln!(t, "\nPhase              frames     fps   avg/max MHz   avg/max W   hot C  s>=3300");
    for (phase, r) in &rows {
        let f = frames.get(phase).copied().unwrap_or_default();
        let fps = if f.seconds > 0.0 { format!("{:.0}", f.n as f64 / f.seconds) } else { "-".into() };
        let avg = |sum: i64| sum as f64 / r.n as f64;
        let _ = writeln!(
            t,
            "{phase:<16} {:>8} {fps:>7} {:>7.0}/{:<5} {:>6.0}/{:<4} {:>6} {:>8.1}",
            f.n,
            avg(r.clock),
            r.clock_max,
            avg(r.watt),
            r.watt_max,
            r.hot,
            r.over
        );
    }
    rows.iter().map(|r| r.1.clock_max).max().unwrap_or(0)
}

/// Returns when whoever holds the other end closes it, or ends for any reason.
pub fn wait_for_stdin_to_close() {
    let _ = std::io::copy(&mut std::io::stdin().lock(), &mut std::io::sink());
}

/// Waits for a thread, but not forever: it may be stuck in the driver. False = still running.
pub fn join_for<T>(t: &thread::JoinHandle<T>, seconds: f64) -> bool {
    let end = Instant::now() + Duration::from_secs_f64(seconds);
    while !t.is_finished() && Instant::now() < end {
        thread::sleep(Duration::from_millis(5));
    }
    t.is_finished()
}

/// Runs one test in this process and returns its exit code.
pub fn run(o: &Options, view: View, test: TestFn) -> i32 {
    if o.parent.is_some_and(|p| Process::find(p).is_none()) {
        println!("Parent process is not running");
        return code::OK;
    }
    let (h, sensors) = match Host::new(o, view) {
        Ok(h) => h,
        Err(e) => {
            println!("VULKAN SETUP FAILED: {e}");
            let lost = matches!(e, Error::Vk(vk::Result::ERROR_DEVICE_LOST, _));
            return if lost { code::DEVICE_LOST } else { code::ERROR };
        }
    };
    let h: &'static Host = Box::leak(Box::new(h));
    println!(
        "VULKAN {}: {} | {} | sensors {}{}{}",
        o.name,
        h.gpu.name,
        h.gpu.driver,
        sensors.as_ref().map_or("unavailable", |s| s.name()),
        if h.gpu.validating() { " | validation on" } else { "" },
        if h.gpu.has_swapchain() {
            let s = h.gpu.swap();
            let system = h.window.as_ref().map_or("", |w| w.system());
            format!(" | {system} {}x{}, {}", s.w, s.h, s.mode)
        } else {
            String::new()
        }
    );
    println!("LOG {}", h.stem.display()); // read by the GUI
    thread::spawn(|| h.watchdog());
    let saver = thread::spawn(|| h.saver());
    if o.stop_on_stdin {
        thread::spawn(|| {
            wait_for_stdin_to_close();
            h.stop_early("on request");
        });
    }
    let sampler = sensors.map(|s| thread::spawn(move || h.sample(&s)));
    let mut error = None;
    match test(h) {
        Ok(()) | Err(Error::Stopped) => {}
        Err(Error::Vk(r, at)) => h.gpu.fail(r, &at),
        Err(e) => error = Some(e.to_string()),
    }
    if !h.gpu.failed() {
        let _ = h.gpu.drain(); // a failure is recorded and reported below
    }
    h.stop.store(true, Ordering::Release);
    if let Some(t) = sampler {
        join_for(&t, 2.0);
    }
    join_for(&saver, 2.0);
    h.finish(error)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn power_levels_follow_the_limit() {
        assert_eq!(scaled(290, None), 290);
        assert_eq!([290, 200, 110].map(|w| scaled(w, Some(304))), [290, 200, 110]);
        assert_eq!([290, 200, 110].map(|w| scaled(w, Some(152))), [145, 100, 55]);
    }
    #[test]
    fn table_groups_by_phase() {
        let s = |time, phase: &str, clock, watt| Sample {
            time,
            phase: phase.into(),
            r: Reading { clock, watt, hot: 60, ..Default::default() },
        };
        let samples = [s(0.0, "A", 3000, 100), s(0.05, "B", 3310, 300), s(0.1, "A", 3400, 200)];
        let frames = HashMap::from([("A".into(), Frames { n: 50, seconds: 0.5 })]);
        let mut t = String::new();
        assert_eq!(phase_table(&mut t, &samples, &frames), 3400);
        let rows: Vec<Vec<&str>> = t.lines().skip(2).map(|l| l.split_whitespace().collect()).collect();
        assert_eq!(rows[0], ["A", "50", "100", "3200/3400", "150/200", "60", "0.1"]);
        assert_eq!(rows[1], ["B", "0", "-", "3310/3310", "300/300", "60", "0.1"]);
    }
}
