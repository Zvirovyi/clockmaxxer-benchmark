//! Starts tests as processes of their own, one run at a time, and judges them together with the system's record of GPU hangs.
use crate::gpu::validation;
use crate::host::{code, log_stem, meet, wait_for_stdin_to_close};
use crate::plan::Plan;
use crate::platform::{self, Hangs, Process};
use crate::record::Record;
use crate::tests;
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, Command, Stdio};
use std::sync::{Arc, Mutex};
use std::thread::{self, sleep};
use std::time::{Duration, Instant, SystemTime};

/// No test runs longer than this.
pub const MAX_SECONDS: f64 = 180.0;
/// For the setup of one test, when several run together.
const SETUP_LIMIT: Duration = Duration::from_secs(90);
const REST: Duration = Duration::from_secs(5);

pub struct Options {
    pub plan: Plan,
    /// For each test
    pub seconds: f64,
    pub logs: Option<PathBuf>,
    pub validate: bool,
    pub inject_fault: bool,
    pub force: bool,
    /// Ends the run early, with a verdict, when standard input closes.
    pub stop_on_stdin: bool,
    pub extras: Extras,
}
/// Windows only: extra load from the scripts in `windows`.
#[derive(Default, Clone, Copy)]
pub struct Extras {
    pub video: bool,
    pub capture: bool,
    pub second_screen: bool,
}
impl Extras {
    fn any(&self) -> bool {
        self.video || self.capture || self.second_screen
    }
}

/// The repository this program was built in, if it is still there.
fn repository() -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    exe.ancestors().skip(1).find(|d| d.join("Cargo.toml").exists() && d.join("shaders").exists()).map(Path::to_path_buf)
}

/// Where reports and logs go.
pub fn logs_folder(chosen: Option<&Path>) -> PathBuf {
    let logs = chosen.map_or_else(|| repository().unwrap_or_default().join("logs"), Path::to_path_buf);
    std::path::absolute(&logs).unwrap_or(logs)
}

/// One GPU test at a time. The open file is the lock; the process IDs inside also catch tests left over from a killed launcher.
struct Lock {
    file: Option<File>,
    path: PathBuf,
    lines: Vec<Process>,
}
enum Busy {
    Running,
    Leftover(Vec<u32>),
    Error(String),
}
impl std::fmt::Display for Busy {
    fn fmt(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
        match self {
            Busy::Running => write!(f, "another GPU test is running."),
            Busy::Leftover(ids) => write!(f, "a test process from an earlier run is still alive (ID {ids:?})."),
            Busy::Error(e) => write!(f, "{e}"),
        }
    }
}
#[cfg(unix)]
fn open_locked(path: &Path) -> Result<File, Busy> {
    let file = OpenOptions::new().read(true).write(true).create(true).truncate(false).open(path);
    let file = file.map_err(|e| Busy::Error(format!("cannot open {}: {e}", path.display())))?;
    match file.try_lock() {
        Ok(()) => Ok(file),
        Err(fs::TryLockError::WouldBlock) => Err(Busy::Running),
        Err(fs::TryLockError::Error(e)) => Err(Busy::Error(format!("cannot lock {}: {e}", path.display()))),
    }
}
/// The DirectX 12 launcher in `legacy` uses the same file in the same way.
#[cfg(windows)]
fn open_locked(path: &Path) -> Result<File, Busy> {
    use std::os::windows::fs::OpenOptionsExt;
    const SHARE_READ: u32 = 1;
    const SHARING_VIOLATION: i32 = 32;
    OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .share_mode(SHARE_READ)
        .open(path)
        .map_err(|e| match e.raw_os_error() {
            Some(SHARING_VIOLATION) => Busy::Running,
            _ => Busy::Error(format!("cannot open {}: {e}", path.display())),
        })
}
fn parse_lock(text: &str) -> Vec<Process> {
    text.lines()
        .filter_map(|l| {
            let (pid, start) = l.trim().split_once('|')?;
            Some(Process { pid: pid.parse().ok()?, start: start.parse().ok()? })
        })
        .collect()
}
impl Lock {
    fn take(path: PathBuf) -> Result<Lock, Busy> {
        let mut file = open_locked(&path)?;
        let mut text = String::new();
        let _ = file.read_to_string(&mut text);
        let alive: Vec<u32> = parse_lock(&text).iter().filter(|p| !p.exited()).map(|p| p.pid).collect();
        if !alive.is_empty() {
            return Err(Busy::Leftover(alive));
        }
        let mut lock = Lock { file: Some(file), path, lines: Vec::new() };
        lock.add(std::process::id());
        Ok(lock)
    }
    fn add(&mut self, pid: u32) {
        self.lines.extend(Process::find(pid));
        let text: String = self.lines.iter().map(|p| format!("{}|{}\n", p.pid, p.start)).collect();
        self.write(&text);
    }
    fn write(&mut self, text: &str) {
        if let Some(f) = &mut self.file {
            let r = f.set_len(0).and_then(|_| f.seek(SeekFrom::Start(0))).and_then(|_| f.write_all(text.as_bytes()));
            if let Err(e) = r {
                println!("Cannot update {}: {e}", self.path.display());
            }
        }
    }
    /// Only this process is left. A cycle would fill the file otherwise.
    fn tests_ended(&mut self) {
        self.lines.clear();
        self.add(std::process::id());
    }
    /// Not after a stall: the process IDs then stay as a warning for the next run.
    fn release(mut self) {
        self.write("");
        self.file = None;
        // On Linux the empty file stays: removing it would let two launchers lock two files of the same name.
        if cfg!(windows) {
            let _ = fs::remove_file(&self.path);
        }
    }
}

struct Part {
    label: String,
    child: Child,
    limit: Duration,
}
/// None = did not end in time.
fn wait(child: &mut Child, limit: Duration) -> Option<std::process::ExitStatus> {
    let end = Instant::now() + limit;
    loop {
        match child.try_wait() {
            Ok(Some(s)) => return Some(s),
            Ok(None) if Instant::now() < end => sleep(Duration::from_millis(20)),
            _ => return None,
        }
    }
}

/// The worst result wins: 2 device lost > 6 hang recorded by the system > 4 stall > 3 wrong results > 5 invalid > 1 error > 7 stopped
/// by the user > 0.
fn worst(codes: &[i32]) -> i32 {
    let rank = [
        code::OK,
        code::STOPPED,
        code::ERROR,
        code::INVALID,
        code::WRONG_RESULTS,
        code::STALL,
        code::HANG_RECORDED,
        code::DEVICE_LOST,
    ];
    let place = |c: &i32| rank.iter().position(|r| r == c).unwrap_or(2); // unknown = an error
    codes.iter().map(place).max().map_or(code::ERROR, |i| rank[i])
}

/// Lists hangs of the last 24 hours.
pub fn list_hangs() -> i32 {
    match platform::hangs_since(SystemTime::now() - Duration::from_secs(24 * 3600)) {
        Hangs::Known(l) if l.is_empty() => println!("The system recorded no GPU hang in the last 24 hours."),
        Hangs::Known(l) => l.iter().for_each(|l| println!("{l}")),
        Hangs::Unknown(why) => {
            println!("Cannot tell: {why}");
            return code::ERROR;
        }
    }
    code::OK
}

/// Settings of Mesa's drivers for one test.
fn mesa_environment(test: &str, radv_debug: Option<String>) -> Vec<(&'static str, String)> {
    // Mesa keeps compiled shaders on disk. Then the tests that load the shader compiler would only do so on their first run.
    let mut env = vec![("MESA_SHADER_CACHE_DISABLE", "true".to_string())];
    // `raster` compares whole images bit by bit. With primitive binning, RADV (seen with Mesa 26.3.3 on an RX 9070 XT) draws a
    // few edge pixels differently in about 1 of 500 identical frames, even when nothing else runs. That is not a wrong result.
    if test == "raster" {
        let own = radv_debug.filter(|v| !v.is_empty()).map(|v| v + ",").unwrap_or_default();
        env.push(("RADV_DEBUG", own + "nobinning"));
    }
    env
}

/// How the user ends a run.
#[derive(Default)]
struct Stop {
    asked: bool,
    /// Input of the main test, which ends when this closes
    input: Option<ChildStdin>,
}
impl Stop {
    fn ask(&mut self) {
        self.asked = true;
        self.input = None;
    }
}

struct Run {
    /// This program, found once at the start: Linux no longer knows its place when it is built again during a cycle.
    program: PathBuf,
    logs: PathBuf,
    lock: Lock,
    env: Vec<(&'static str, String)>,
    validate: bool,
    stop_on_stdin: bool,
    stop: Arc<Mutex<Stop>>,
    record: Option<Record>,
    /// Only for tests that run together
    meet: Option<PathBuf>,
    parts: Vec<Part>,
}
impl Run {
    fn start(&mut self, label: &str, mut c: Command, limit: Duration) -> std::io::Result<u32> {
        let child = c.spawn()?;
        let pid = child.id();
        self.parts.push(Part { label: label.into(), child, limit });
        self.lock.add(pid);
        Ok(pid)
    }
    fn start_test(&mut self, name: &str, seconds: f64, parent: u32, limit: Duration) -> std::io::Result<u32> {
        let mut c = Command::new(&self.program);
        c.args(["host", name, "--seconds", &seconds.to_string(), "--parent", &parent.to_string(), "--logs"]);
        let stem = log_stem(name);
        c.arg(&self.logs).arg("--stem").arg(&stem).envs(self.env.iter().map(|(k, v)| (k, v)));
        if cfg!(target_os = "linux") {
            c.envs(mesa_environment(name, std::env::var("RADV_DEBUG").ok()));
        }
        // With several tests, Esc in the window of one of them has to end all.
        let stoppable = self.parts.is_empty() && (self.stop_on_stdin || self.meet.is_some());
        if stoppable {
            c.arg("--stop-on-stdin").stdin(Stdio::piped());
        } else {
            c.stdin(Stdio::null());
        }
        if let Some(m) = &self.meet {
            c.arg("--meet").arg(m);
        }
        if self.validate {
            c.arg("--debug-layer");
        }
        if let Some(r) = &mut self.record {
            r.log(name, &stem); // before the test puts any load on the GPU
        }
        let pid = self.start(name, c, limit)?;
        if stoppable {
            let input = self.parts[0].child.stdin.take();
            let mut stop = self.stop.lock().unwrap();
            stop.input = input.filter(|_| !stop.asked); // or it ends at once
        }
        Ok(pid)
    }
    /// The user ended one of the tests.
    fn stopped(&mut self) -> bool {
        let by_user = |p: &mut Part| matches!(p.child.try_wait(), Ok(Some(s)) if s.code() == Some(code::STOPPED));
        self.parts.iter_mut().any(by_user)
    }
    /// Until the main test ends. If the user ends another one, the main test is told to end, and the rest end with it.
    fn wait_for_main(&mut self) {
        let end = Instant::now() + self.parts[0].limit;
        while matches!(self.parts[0].child.try_wait(), Ok(None)) && Instant::now() < end {
            if self.stopped() {
                self.stop.lock().unwrap().ask();
            }
            sleep(Duration::from_millis(20));
        }
    }
    fn script(&self, name: &str) -> std::io::Result<Command> {
        let root = repository().ok_or_else(|| std::io::Error::other("the windows folder of the repository is needed"))?;
        let mut c = Command::new("powershell");
        c.args(["-NoProfile", "-ExecutionPolicy", "Bypass", "-File"]).arg(root.join("windows").join(name));
        Ok(c)
    }
    fn second_screen(&self, action: &str) -> std::io::Result<bool> {
        let mut c = self.script("second-screen.ps1")?;
        Ok(c.args(["-Action", action, "-Dir"]).arg(&self.logs).status()?.success())
    }

    /// Waits for the newest test. Goes on without it if it, or the main test, ends early or takes too long.
    fn wait_until_ready(&mut self) {
        let Some(m) = self.meet.clone() else { return };
        let end = Instant::now() + SETUP_LIMIT;
        let newest = self.parts.len() - 1;
        let ready = meet::ready(&m, self.parts[newest].child.id());
        while !ready.exists() {
            let ended = [0, newest].iter().any(|i| !matches!(self.parts[*i].child.try_wait(), Ok(None)));
            if ended || self.stopped() {
                return;
            }
            if Instant::now() > end {
                println!("{}: not ready in time, starting without waiting for it", self.parts[newest].label);
                return;
            }
            sleep(Duration::from_millis(20));
        }
    }

    /// Runs one test, with those next to it, and checks for hangs. Returns the worst result. True = something did not end in time.
    fn test(&mut self, o: &Options, tests: &[String], seconds: f64) -> (i32, bool) {
        let start = SystemTime::now();
        self.parts.clear();
        self.meet = (tests.len() > 1).then(|| self.logs.join(format!(".meet-{}", std::process::id())));
        if let Some(m) = &self.meet
            && let Err(e) = fs::create_dir_all(m)
        {
            println!("Cannot create {}: {e}", m.display());
            return (code::ERROR, false);
        }
        let (mut codes, stuck) = self.parts(o, tests, seconds).unwrap_or_else(|e| {
            println!("LAUNCHER ERROR: {e}");
            (vec![code::ERROR], false)
        });
        if o.extras.second_screen {
            let _ = self.second_screen("stop");
        }
        if let Some(m) = &self.meet {
            let _ = fs::remove_dir_all(m);
        }

        // Give the system time to record a hang after a failure.
        sleep(Duration::from_secs(if codes.iter().any(|c| ![code::OK, code::STOPPED].contains(c)) { 15 } else { 2 }));
        match platform::hangs_since(start) {
            Hangs::Known(l) if l.is_empty() => {
                println!("No hang record from the system yet. It can be logged late; check again with: clockmaxxer hangs")
            }
            Hangs::Known(l) => {
                codes.push(code::HANG_RECORDED);
                println!("The system recorded a GPU hang during this test:");
                l.iter().for_each(|l| println!("  {l}"));
            }
            Hangs::Unknown(why) => println!("The system's hang record was NOT checked: {why}"),
        }
        // Stop our own leftovers, except after a stall: killing a process stuck in the driver hides evidence.
        if !stuck {
            for p in &mut self.parts {
                if matches!(p.child.try_wait(), Ok(None)) {
                    let _ = p.child.kill();
                    let _ = p.child.wait();
                }
            }
            self.lock.tests_ended();
        }
        (worst(&codes), stuck)
    }

    /// Starts everything and collects one exit code per process. True = something did not end in time.
    fn parts(&mut self, o: &Options, tests: &[String], seconds: f64) -> std::io::Result<(Vec<i32>, bool)> {
        // Side loads end with the main test.
        let side = Duration::from_secs(40);
        if o.extras.second_screen && !self.second_screen("start")? {
            return Ok((vec![code::ERROR], false));
        }
        let main = self.start_test(&tests[0], seconds, std::process::id(), Duration::from_secs_f64(seconds + 120.0))?;
        // One after another, so that each sizes its load alone. Then all start at the same moment.
        if self.meet.is_some() {
            for name in &tests[1..] {
                self.wait_until_ready();
                if self.stopped() || !matches!(self.parts[0].child.try_wait(), Ok(None)) {
                    break; // the main test failed or was stopped
                }
                self.start_test(name, MAX_SECONDS, main, side)?;
            }
            self.wait_until_ready();
        }
        if let Some(m) = &self.meet {
            fs::write(meet::go(m), "")?;
            println!("All tests are ready and start together");
        }
        for (on, name) in [(o.extras.video, "video"), (o.extras.capture, "capture")] {
            if on {
                let mut c = self.script(&format!("{name}.ps1"))?;
                c.args(["-Seconds", "200", "-ParentPid", &main.to_string(), "-Dir"]).arg(&self.logs);
                self.start(name, c, side)?;
            }
        }
        if o.extras.second_screen && wait(&mut self.parts[0].child, Duration::from_secs(12)).is_none() {
            self.second_screen("usage")?;
        }
        self.wait_for_main();
        let (mut codes, mut stuck) = (Vec::new(), false);
        for p in &mut self.parts {
            // The main test had its time in `wait_for_main`.
            let limit = if p.child.id() == main { Duration::ZERO } else { p.limit };
            match wait(&mut p.child, limit) {
                Some(s) => {
                    match s.code() {
                        Some(c) => println!("{}: exit code {c}", p.label),
                        None => println!("{}: {}, counted as an error", p.label, platform::exit_reason(s)),
                    }
                    codes.push(s.code().unwrap_or(code::ERROR));
                }
                None => {
                    println!("{}: DID NOT EXIT in time, counted as a stall", p.label);
                    codes.push(code::STALL);
                    stuck = true;
                }
            }
        }
        Ok((codes, stuck))
    }
}

/// The rest between two tests of a cycle, for the card to calm down. False = the user stopped the run.
fn rest(stop: &Mutex<Stop>, length: Duration) -> bool {
    let end = Instant::now() + length;
    while Instant::now() < end {
        if stop.lock().unwrap().asked {
            return false;
        }
        sleep(Duration::from_millis(50));
    }
    !stop.lock().unwrap().asked
}
/// The run ends at the first test that is not clean, or when the user stops it. None = go on.
fn verdict_so_far(code: i32, asked: bool, last: bool) -> Option<i32> {
    match code {
        code::OK if asked => Some(code::STOPPED),
        code::OK if !last => None,
        c => Some(c),
    }
}

pub fn run(o: &Options) -> i32 {
    if !cfg!(windows) && o.extras.any() {
        println!("--video, --capture and --second-screen only work on Windows.");
        return code::ERROR;
    }
    if let Plan::Custom(names) = &o.plan {
        for name in names {
            if tests::find(name).is_none() {
                let all: Vec<_> = tests::TESTS.iter().map(|t| t.name).collect();
                println!("Unknown test: {name}. Available: {}", all.join(", "));
                return code::ERROR;
            }
        }
    }
    if game_runs(o) {
        return code::ERROR;
    }
    let program = match std::env::current_exe() {
        Ok(p) => p,
        Err(e) => {
            println!("Cannot find this program: {e}");
            return code::ERROR;
        }
    };
    let logs = logs_folder(o.logs.as_deref());
    if let Err(e) = fs::create_dir_all(&logs) {
        println!("Cannot create {}: {e}", logs.display());
        return code::ERROR;
    }
    let lock = match Lock::take(repository().unwrap_or_else(std::env::temp_dir).join("GPU.LOCK")) {
        Ok(l) => l,
        Err(e) => {
            println!("Not starting: {e}");
            return code::ERROR;
        }
    };

    println!("{}", platform::system_info());
    let mut env = vec![("CLOCKMAXXER_INJECT_FAULT", if o.inject_fault { "1" } else { "" }.to_string())];
    if o.validate {
        env.extend(validation::environment());
    }
    let seconds = o.seconds.clamp(5.0, MAX_SECONDS);
    let record = Record::create(&logs, o, seconds).inspect_err(|e| println!("This run will not be in the list: {e}")).ok();
    let stop: Arc<Mutex<Stop>> = Arc::default();
    if o.stop_on_stdin {
        let stop = stop.clone();
        thread::spawn(move || {
            wait_for_stdin_to_close();
            stop.lock().unwrap().ask();
        });
    }
    let (validate, stop_on_stdin) = (o.validate, o.stop_on_stdin);
    let mut run =
        Run { program, logs, lock, env, validate, stop_on_stdin, stop, record, meet: None, parts: Vec::new() };
    let mut number = 1;
    let (code, stuck) = loop {
        let Some(now) = o.plan.at(number) else { break (code::OK, false) };
        let next = o.plan.at(number + 1);
        if number > 1 && game_runs(o) {
            break (code::ERROR, false);
        }
        println!("NOW {}", now.line(number)); // NOW, NEXT and REST are read by the GUI
        if let Some(n) = &next {
            println!("NEXT {}", n.line(number + 1));
        }
        if let Some(r) = &mut run.record {
            r.test(number, now.round, &now.tests);
        }
        let (code, stuck) = run.test(o, &now.tests, seconds);
        if let Some(r) = &mut run.record {
            r.done(number, code);
        }
        let asked = run.stop.lock().unwrap().asked;
        if let Some(code) = verdict_so_far(code, asked, next.is_none()) {
            break (code, stuck);
        }
        println!("REST");
        if !rest(&run.stop, REST) {
            break (code::STOPPED, false);
        }
        number += 1;
    };
    if !stuck {
        run.lock.release();
    }
    if let Some(r) = run.record {
        r.end(code);
    }
    println!(
        "Exit code {code} (0 none seen, 1 test error, 2 device lost, 3 wrong results, 4 stall, 5 invalid test, 6 hang \
         recorded by the system, 7 stopped by the user)"
    );
    code
}
fn game_runs(o: &Options) -> bool {
    let games = platform::running_games();
    if games.is_empty() || o.force {
        return false;
    }
    println!("Not starting: {} is running.", games.join(", "));
    true
}

#[cfg(test)]
mod launcher_tests {
    use super::*;

    /// A process shares the open files of its parent for a moment while it starts, lock included. So tests that start
    /// processes and tests that check the lock take turns.
    static TURN: std::sync::Mutex<()> = std::sync::Mutex::new(());

    #[test]
    fn worst_result_wins() {
        assert_eq!(worst(&[0, 0]), 0);
        assert_eq!(worst(&[7, 0]), 7);
        assert_eq!(worst(&[7, 3]), 3, "a failure counts even if the user stopped the run");
        assert_eq!(worst(&[7, 1]), 1);
        assert_eq!(worst(&[0, 99]), 1);
        assert_eq!(worst(&[0, 1, 5]), 5);
        assert_eq!(worst(&[4, 3]), 4);
        assert_eq!(worst(&[6, 4]), 6);
        assert_eq!(worst(&[2, 6, 0]), 2);
        assert_eq!(worst(&[0, 101]), 1, "an unknown code is an error");
        assert_eq!(worst(&[]), 1);
    }
    #[test]
    fn a_run_goes_on_only_after_a_clean_test() {
        assert_eq!(verdict_so_far(0, false, false), None);
        assert_eq!(verdict_so_far(0, false, true), Some(0), "the last test");
        assert_eq!(verdict_so_far(0, true, false), Some(7), "stopped just as the test ended");
        assert_eq!(verdict_so_far(7, false, false), Some(7), "Esc in the window of the test");
        for failure in [1, 2, 3, 4, 5, 6] {
            assert_eq!(verdict_so_far(failure, true, false), Some(failure));
        }
    }
    #[test]
    fn a_stop_ends_the_rest() {
        let stop: Arc<Mutex<Stop>> = Arc::default();
        assert!(rest(&stop, Duration::from_millis(60)));
        let asker = stop.clone();
        let start = Instant::now();
        thread::spawn(move || {
            sleep(Duration::from_millis(100));
            asker.lock().unwrap().ask();
        });
        assert!(!rest(&stop, Duration::from_secs(10)) && start.elapsed() < Duration::from_secs(5));
    }
    #[test]
    fn only_raster_changes_the_driver() {
        let radv = |test, own: Option<&str>| {
            mesa_environment(test, own.map(String::from)).into_iter().find(|e| e.0 == "RADV_DEBUG").map(|e| e.1)
        };
        assert_eq!(radv("ue", Some("nodcc")), None);
        assert_eq!(radv("raster", None).as_deref(), Some("nobinning"));
        assert_eq!(radv("raster", Some("nodcc")).as_deref(), Some("nodcc,nobinning"));
    }
    #[cfg(unix)]
    fn bare(logs: PathBuf, lock: Lock, meet: Option<PathBuf>) -> Run {
        let (env, parts) = (vec![], vec![]);
        let stop = Arc::default();
        Run { program: PathBuf::new(), logs, lock, env, validate: false, stop_on_stdin: false, stop, record: None, meet, parts }
    }
    /// Esc in the window of a side load ends the main test too.
    #[cfg(unix)]
    #[test]
    fn stopping_one_test_stops_all() {
        let _turn = TURN.lock();
        let dir = std::env::temp_dir().join(format!("clockmaxxer-stop-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let lock = Lock::take(dir.join("lock")).ok().expect("free");
        let mut run = bare(dir.clone(), lock, None);
        let shell = |script: &str| {
            let mut c = Command::new("sh");
            c.args(["-c", script]).stdin(Stdio::piped());
            c
        };
        let limit = Duration::from_secs(10);
        run.start("main", shell("cat; exit 7"), limit).unwrap(); // ends when its input closes
        run.stop.lock().unwrap().input = run.parts[0].child.stdin.take();
        run.start("side", shell("sleep 0.2; exit 0"), limit).unwrap();
        run.parts[1].child.wait().unwrap();
        assert!(!run.stopped(), "a test that ends by itself is not a stop");
        run.start("side", shell("exit 7"), limit).unwrap();
        let start = Instant::now();
        run.wait_for_main();
        assert!(start.elapsed() < Duration::from_secs(5), "the main test was not stopped");
        assert_eq!(run.parts[0].child.wait().unwrap().code(), Some(code::STOPPED));
        fs::remove_dir_all(&dir).unwrap();
    }
    /// With other programs in place of tests.
    #[cfg(unix)]
    #[test]
    fn waits_until_the_newest_test_is_ready() {
        let _turn = TURN.lock();
        let dir = std::env::temp_dir().join(format!("clockmaxxer-meet-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let lock = Lock::take(dir.join("lock")).ok().expect("free");
        let (logs, meet) = (dir.clone(), Some(dir.clone()));
        let mut run = bare(logs, lock, meet);
        let sleeper = |seconds: &str| {
            let mut c = Command::new("sleep");
            c.arg(seconds);
            c
        };
        let limit = Duration::from_secs(1);
        let main = run.start("main", sleeper("20"), limit).unwrap();
        let ready = meet::ready(&dir, main);
        let writer = thread::spawn(move || {
            sleep(Duration::from_millis(200));
            fs::write(ready, "").unwrap();
        });
        let start = Instant::now();
        run.wait_until_ready();
        assert!(start.elapsed() >= Duration::from_millis(150), "did not wait");
        writer.join().unwrap();
        // One that ends without ever being ready does not hold up the others.
        run.start("side", sleeper("0.2"), limit).unwrap();
        run.wait_until_ready();
        // The main test was stopped while a side load is still being set up.
        run.start("side", sleeper("20"), limit).unwrap();
        run.parts[0].child.kill().unwrap();
        run.wait_until_ready();
        assert!(start.elapsed() < Duration::from_secs(10), "waited for a test that cannot get ready");
        run.parts.iter_mut().for_each(|p| {
            let _ = p.child.kill();
            let _ = p.child.wait();
        });
        fs::remove_dir_all(&dir).unwrap();
    }
    #[test]
    fn lock_keeps_others_out_and_finds_leftovers() {
        let _turn = TURN.lock();
        let path = std::env::temp_dir().join(format!("clockmaxxer-lock-{}", std::process::id()));
        let lock = Lock::take(path.clone()).ok().expect("free");
        assert!(matches!(Lock::take(path.clone()), Err(Busy::Running)));
        lock.release();
        // A test process that outlived its launcher: here, this one.
        let me = Process::find(std::process::id()).unwrap();
        fs::write(&path, format!("999999999|1\n{}|{}\n", me.pid, me.start)).unwrap();
        assert!(matches!(Lock::take(path.clone()), Err(Busy::Leftover(ids)) if ids == [me.pid]));
        // The same ID, but another process
        fs::write(&path, format!("{}|{}\n", me.pid, me.start + 1)).unwrap();
        assert!(Lock::take(path.clone()).is_ok());
        let _ = fs::remove_file(&path);
    }
}
