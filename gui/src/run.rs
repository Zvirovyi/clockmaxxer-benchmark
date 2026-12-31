//! Runs `clockmaxxer` and reads what it prints and the sensor log it writes. Knows nothing about the window.
use crate::zoom::Range;
use std::fs::File;
use std::io::{BufRead, BufReader, Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, Command, Stdio};
use std::sync::mpsc::{Receiver, Sender, channel};
use std::thread;

const NAME: &str = if cfg!(windows) { "clockmaxxer.exe" } else { "clockmaxxer" };

/// Beside this program, or built in the repository it belongs to.
pub fn find_program() -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    let built = exe.ancestors().skip(1).map(|d| d.join("target/release").join(NAME));
    std::iter::once(exe.with_file_name(NAME)).chain(built).find(|p| p.is_file())
}

/// Without a console window of its own on Windows.
fn command(program: &Path) -> Command {
    #[allow(unused_mut)]
    let mut c = Command::new(program);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        c.creation_flags(CREATE_NO_WINDOW);
    }
    c
}

#[derive(Clone, PartialEq, Debug)]
pub struct Test {
    pub name: String,
    pub about: String,
}
fn parse_tests(list: &str) -> Vec<Test> {
    list.lines()
        .filter_map(|l| l.split_once(' '))
        .map(|(name, about)| Test { name: name.into(), about: about.trim().into() })
        .collect()
}
pub fn list_tests(program: &Path) -> Result<Vec<Test>, String> {
    let o = command(program).arg("list").output().map_err(|e| format!("Cannot start {}: {e}", program.display()))?;
    let tests = parse_tests(&String::from_utf8_lossy(&o.stdout));
    if tests.is_empty() { Err(format!("{} lists no tests", program.display())) } else { Ok(tests) }
}

/// Where the benchmark keeps its reports and logs.
pub fn logs_folder(program: &Path) -> Option<PathBuf> {
    let o = command(program).arg("logs").output().ok().filter(|o| o.status.success())?;
    let folder = PathBuf::from(String::from_utf8(o.stdout).ok()?.trim());
    folder.is_absolute().then_some(folder)
}

#[derive(Clone, Copy, PartialEq, Debug)]
pub struct Sample {
    pub time: f32,
    /// Clock in MHz, voltage in mV, power in W, temperature in degrees C
    pub values: [f32; 4],
}
/// One line of the telemetry file: time, phase, clock, memory clock, activity, voltage, power, hotspot.
fn parse_sample(line: &str) -> Option<(Sample, &str)> {
    let f: Vec<&str> = line.trim_end().split(',').collect();
    let [time, phase, clock, _, _, volt, watt, hot] = f[..] else { return None };
    let n = |s: &str| s.parse::<f32>().ok();
    Some((Sample { time: n(time)?, values: [n(clock)?, n(volt)?, n(watt)?, n(hot)?] }, phase))
}

/// All readings in a telemetry file. Lines that were cut off or damaged are skipped.
pub fn read_samples(path: &Path) -> Vec<Sample> {
    samples_of(&std::fs::read(path).unwrap_or_default())
}
fn samples_of(text: &[u8]) -> Vec<Sample> {
    let whole = text.iter().rposition(|b| *b == b'\n').map_or(0, |i| i + 1);
    String::from_utf8_lossy(&text[..whole]).lines().filter_map(|l| Some(parse_sample(l)?.0)).collect()
}
/// Time of the last reading, without going through the whole file.
pub fn last_time(path: &Path) -> Option<f32> {
    const END: u64 = 8192;
    let mut file = File::open(path).ok()?;
    let length = file.metadata().ok()?.len();
    file.seek(SeekFrom::Start(length.saturating_sub(END))).ok()?;
    let mut text = Vec::new();
    file.read_to_end(&mut text).ok()?;
    // The first line may be a part of one, and part of a number is a number too.
    let from = if length > END { text.iter().position(|b| *b == b'\n')? + 1 } else { 0 };
    samples_of(&text[from..]).last().map(|s| s.time)
}

/// Reads what was added to a file, in whole lines.
struct Tail {
    file: File,
    at: u64,
}
impl Tail {
    fn open(path: &Path) -> Option<Tail> {
        Some(Tail { file: File::open(path).ok()?, at: 0 })
    }
    fn read(&mut self) -> String {
        let mut text = Vec::new();
        if self.file.seek(SeekFrom::Start(self.at)).is_err() || self.file.read_to_end(&mut text).is_err() {
            return String::new();
        }
        text.truncate(text.iter().rposition(|b| *b == b'\n').map_or(0, |i| i + 1));
        self.at += text.len() as u64;
        String::from_utf8_lossy(&text).into_owned()
    }
}

/// What to run.
pub enum Order {
    Cycle { seconds: u32 },
    /// `tests`: the main one, then those next to it
    Custom { tests: Vec<String>, seconds: u32, validate: bool },
}
impl Order {
    fn arguments(&self) -> Vec<String> {
        let start = |what: &[&str], seconds: &u32| {
            let seconds = seconds.to_string();
            let all = [what, &["--seconds", &seconds, "--stop-on-stdin"]].concat();
            all.into_iter().map(String::from).collect::<Vec<_>>()
        };
        match self {
            Order::Cycle { seconds } => start(&["cycle"], seconds),
            Order::Custom { tests, seconds, validate } => {
                let mut a = start(&["run", &tests[0]], seconds);
                if tests.len() > 1 {
                    a.extend(["--side-load".into(), tests[1..].join(",")]);
                }
                if *validate {
                    a.push("--debug-layer".into());
                }
                a
            }
        }
    }
}

/// A test of a run, as the benchmark announces it: number | tests | title | place
#[derive(Clone, PartialEq, Debug)]
pub struct Now {
    pub number: usize,
    pub tests: String,
    /// Empty for a custom run, like the place
    pub title: String,
    pub place: String,
}
impl Now {
    pub fn parse(line: &str) -> Option<Now> {
        let f: Vec<&str> = line.split('|').map(str::trim).collect();
        let [number, tests, title, place] = f[..] else { return None };
        Some(Now { number: number.parse().ok()?, tests: tests.into(), title: title.into(), place: place.into() })
    }
    fn main_test(&self) -> &str {
        self.tests.split(" + ").next().unwrap_or_default()
    }
}

enum Event {
    Line(String),
    /// None = no exit code
    Exit(Option<i32>),
}
/// A running benchmark. Dropping it asks the benchmark to stop.
pub struct Run {
    stop: Option<ChildStdin>,
    events: Receiver<Event>,
    tail: Option<Tail>,
    pub now: Option<Now>,
    pub next: Option<Now>,
    /// The file that will be in the list of runs
    pub record: Option<PathBuf>,
    /// Between two tests
    pub resting: bool,
    /// The setup of the test is over, and its time runs.
    pub measuring: bool,
}
/// What happened since the last look.
#[derive(Default)]
pub struct News {
    pub lines: Vec<String>,
    /// Another test began. The samples are only those of the new one.
    pub new_test: bool,
    pub samples: Vec<Sample>,
    pub phase: Option<String>,
    pub exit: Option<Option<i32>>,
}

fn forward(from: impl Read + Send + 'static, to: Sender<Event>) -> thread::JoinHandle<()> {
    thread::spawn(move || {
        for line in BufReader::new(from).lines().map_while(Result::ok) {
            if to.send(Event::Line(line)).is_err() {
                break;
            }
        }
    })
}

impl Run {
    pub fn start(program: &Path, order: &Order) -> Result<Run, String> {
        let mut child: Child = command(program)
            .args(order.arguments())
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .map_err(|e| format!("Cannot start {}: {e}", program.display()))?;
        let (send, events) = channel();
        let (out, err) = (child.stdout.take().expect("piped"), child.stderr.take().expect("piped"));
        let readers = [forward(out, send.clone()), forward(err, send.clone())];
        let stop = child.stdin.take();
        thread::spawn(move || {
            let code = child.wait().ok().and_then(|s| s.code());
            readers.into_iter().for_each(|r| drop(r.join()));
            let _ = send.send(Event::Exit(code));
        });
        Ok(Run { stop, events, tail: None, now: None, next: None, record: None, resting: false, measuring: false })
    }
    /// The benchmark ends its tests and still gives a verdict.
    pub fn stop(&mut self) {
        self.stop = None;
    }
    pub fn stopping(&self) -> bool {
        self.stop.is_none()
    }
    pub fn news(&mut self) -> News {
        let mut n = News::default();
        while let Ok(e) = self.events.try_recv() {
            match e {
                Event::Exit(code) => n.exit = Some(code),
                Event::Line(l) => self.line(l, &mut n),
            }
        }
        for line in self.tail.as_mut().map(Tail::read).unwrap_or_default().lines() {
            if let Some((sample, phase)) = parse_sample(line) {
                n.samples.push(sample);
                if n.phase.as_deref() != Some(phase) {
                    n.phase = Some(phase.into());
                }
            }
        }
        n
    }
    fn line(&mut self, l: String, n: &mut News) {
        let (word, rest) = l.split_once(' ').unwrap_or((&l, ""));
        match word {
            "NOW" if let Some(now) = Now::parse(rest) => {
                *n = News { lines: std::mem::take(&mut n.lines), new_test: true, ..News::default() };
                (self.now, self.next, self.tail) = (Some(now), None, None);
                (self.resting, self.measuring) = (false, false);
            }
            "NEXT" if let Some(next) = Now::parse(rest) => self.next = Some(next),
            "REST" => self.resting = true,
            "RECORD" => self.record = Some(rest.into()),
            "CLOCK" => self.measuring = true, // CLOCK STARTED
            // Tests that run together have logs of their own; the main one counts.
            "LOG" => {
                if self.tail.is_none() && self.now.as_ref().is_some_and(|now| is_log_of(rest, now.main_test())) {
                    self.tail = Tail::open(Path::new(&format!("{rest}_telemetry.csv")));
                }
            }
            _ => n.lines.push(l),
        }
    }
}
fn is_log_of(stem: &str, test: &str) -> bool {
    Path::new(stem).file_name().is_some_and(|f| f.to_string_lossy().starts_with(&format!("vk_{test}_")))
}

#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Level {
    Good,
    Warning,
    Bad,
}
/// Exit code: the user ended the run, and nothing had failed until then.
pub const STOPPED: i32 = 7;
/// The meaning of an exit code of `clockmaxxer run`.
pub fn verdict(code: Option<i32>) -> (Level, &'static str) {
    match code {
        Some(0) => (Level::Good, "No failure seen"),
        Some(STOPPED) => (Level::Good, "Stopped by you. No failure seen until then"),
        Some(2) => (Level::Bad, "Device lost: a real hang"),
        Some(3) => (Level::Bad, "Wrong results: calculation errors"),
        Some(4) => (Level::Bad, "Stall without device loss"),
        Some(6) => (Level::Bad, "The system recorded a GPU hang"),
        Some(5) => (Level::Warning, "Invalid test: validation errors"),
        Some(_) => (Level::Warning, "Not a result: the test had an error or could not run"),
        None => (Level::Warning, "Not a result: the benchmark was ended from outside"),
    }
}

/// The readings inside a range.
pub fn within(samples: &[Sample], r: Range) -> &[Sample] {
    let from = samples.partition_point(|s| s.time < r.from);
    let to = samples.partition_point(|s| s.time <= r.to);
    &samples[from..to.max(from)]
}
/// The same with the ones just before and after it.
pub fn with_neighbours(samples: &[Sample], r: Range) -> &[Sample] {
    let from = samples.partition_point(|s| s.time < r.from).saturating_sub(1);
    let to = (samples.partition_point(|s| s.time <= r.to) + 1).min(samples.len());
    &samples[from.min(to)..to]
}
/// All readings if they are few. Otherwise at most two points for each of `columns` slices of the range: the lowest and the
/// highest, so that short peaks stay visible.
pub fn thin(samples: &[Sample], value: usize, r: Range, columns: usize) -> Vec<(f32, f32)> {
    if samples.len() <= 2 * columns {
        return samples.iter().map(|s| (s.time, s.values[value])).collect();
    }
    let column = |s: &Sample| (r.place(s.time) * columns as f32).floor() as i32;
    samples
        .chunk_by(|a, b| column(a) == column(b))
        .flat_map(|part| {
            let by = |a: &&Sample, b: &&Sample| a.values[value].total_cmp(&b.values[value]);
            let (low, high) = (part.iter().min_by(by).unwrap(), part.iter().max_by(by).unwrap());
            let mut pair = vec![(low.time, low.values[value]), (high.time, high.values[value])];
            pair.sort_by(|a, b| a.0.total_cmp(&b.0));
            pair.dedup();
            pair
        })
        .collect()
}
/// The reading nearest to a time.
pub fn nearest(samples: &[Sample], time: f32) -> Option<&Sample> {
    let i = samples.partition_point(|s| s.time < time);
    let around = &samples[i.saturating_sub(1)..(i + 1).min(samples.len())];
    around.iter().min_by(|a, b| (a.time - time).abs().total_cmp(&(b.time - time).abs()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    fn sample(time: f32, clock: f32) -> Sample {
        Sample { time, values: [clock, 0.0, 0.0, 0.0] }
    }
    #[test]
    fn telemetry_lines() {
        let (s, phase) = parse_sample("1.250,Peak-110W,3331,1258,99,1180,112,71\r\n").unwrap();
        assert_eq!((s.time, s.values, phase), (1.25, [3331.0, 1180.0, 112.0, 71.0], "Peak-110W"));
        assert!(parse_sample("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,VoltageMv,BoardPowerW,HotspotTempC").is_none());
        assert!(parse_sample("1.2,A,33").is_none());
    }
    #[test]
    fn test_list() {
        let t = parse_tests("peak        Holds the clock\nue          A frame\n");
        assert_eq!(t[1], Test { name: "ue".into(), about: "A frame".into() });
        assert_eq!(t.len(), 2);
    }
    #[test]
    fn arguments() {
        let tests = ["ue", "vram", "edge"].map(String::from).to_vec();
        let custom = Order::Custom { tests, seconds: 60, validate: true };
        assert_eq!(custom.arguments().join(" "), "run ue --seconds 60 --stop-on-stdin --side-load vram,edge --debug-layer");
        assert_eq!(Order::Cycle { seconds: 30 }.arguments().join(" "), "cycle --seconds 30 --stop-on-stdin");
    }
    #[test]
    fn now_and_next() {
        let (_, events) = channel();
        let mut r = Run { stop: None, events, tail: None, now: None, next: None, record: None, resting: false, measuring: false };
        let mut n = News::default();
        let mut say = |r: &mut Run, l: &str| r.line(l.into(), &mut n);
        say(&mut r, "NOW 7 | game + vram | Memory | Round 1, step 7 of 7");
        say(&mut r, "NEXT 8 | clockmax | Bursts | Round 2, step 1 of 7");
        say(&mut r, "CLOCK STARTED");
        assert!(r.measuring && !r.resting);
        assert_eq!(r.now.as_ref().map(|n| (n.number, n.tests.as_str(), n.main_test())), Some((7, "game + vram", "game")));
        say(&mut r, "REST");
        assert!(r.resting);
        assert_eq!(r.next.as_ref().unwrap().tests, "clockmax", "still shown in the rest");
        say(&mut r, "NOW 8 | clockmax | Bursts | Round 2, step 1 of 7");
        assert!(!r.resting && !r.measuring && r.next.is_none());
        say(&mut r, "NOW nonsense");
        say(&mut r, "other text");
        assert_eq!(r.now.unwrap().number, 8);
        assert!(n.new_test && n.lines == ["NOW nonsense", "other text"]);
        let custom = Now::parse("1 | ue |  | ").unwrap();
        assert!(custom.title.is_empty() && custom.place.is_empty());
    }
    #[test]
    fn logs_of_similar_names_are_told_apart() {
        assert!(is_log_of("/x/vk_siege_20261231_022531", "siege"));
        assert!(!is_log_of("/x/vk_siegeclock_20261231_022531", "siege"));
    }
    #[test]
    fn tail_waits_for_whole_lines() {
        let path = std::env::temp_dir().join(format!("clockmaxxer-gui-tail-{}", std::process::id()));
        let mut f = File::create(&path).unwrap();
        let mut t = Tail::open(&path).unwrap();
        write!(f, "a\nb").unwrap();
        assert_eq!(t.read(), "a\n");
        writeln!(f, "c").unwrap();
        assert_eq!(t.read(), "bc\n");
        assert_eq!(t.read(), "");
        std::fs::remove_file(&path).unwrap();
    }
    #[test]
    fn telemetry_that_was_cut_off() {
        let path = std::env::temp_dir().join(format!("clockmaxxer-gui-cut-{}", std::process::id()));
        // As after a power loss: zeros instead of data, then half a line.
        std::fs::write(&path, b"TimeSec,Phase\n1.0,Calm,3331,1258,99,1180,112,71\n\0\0\0\n2.0,Hit,3000,1258,99,1100,300,7").unwrap();
        let samples = read_samples(&path);
        assert_eq!((samples.len(), samples[0].time), (1, 1.0));
        assert_eq!(last_time(&path), Some(1.0));
        let long: String = (0..2000).map(|i| format!("{i}.5,A,1,2,3,4,5,6\n")).collect();
        std::fs::write(&path, long + "2000.5,A,1").unwrap();
        assert_eq!(last_time(&path), Some(1999.5));
        std::fs::remove_file(&path).unwrap();
        assert!(read_samples(&path).is_empty() && last_time(&path).is_none());
    }
    #[test]
    fn a_stop_by_the_user_is_not_a_failure() {
        assert_eq!(verdict(Some(STOPPED)).0, Level::Good);
        assert_ne!(verdict(Some(STOPPED)).1, verdict(Some(0)).1);
    }
    #[test]
    fn thinning_keeps_peaks_in_order() {
        let mut s: Vec<Sample> = (0..1000).map(|i| sample(i as f32 / 100.0, 1000.0)).collect();
        s[505].values[0] = 3335.0;
        let all = Range { from: 0.0, to: 10.0 };
        let t = thin(&s, 0, all, 50);
        assert!(t.len() <= 102);
        assert!(t.contains(&(5.05, 3335.0)));
        assert!(t.windows(2).all(|w| w[0].0 <= w[1].0));
        assert!(thin(&[], 0, all, 50).is_empty());
        // Zoomed in, every reading is there.
        let part = Range { from: 5.0, to: 5.1 };
        assert_eq!(within(&s, part).len(), 11);
        assert_eq!(thin(with_neighbours(&s, part), 0, part, 50).len(), 13);
        let gap = Range { from: 5.001, to: 5.002 };
        assert!(within(&s, gap).is_empty() && with_neighbours(&s, gap).len() == 2);
        assert!(with_neighbours(&[], gap).is_empty());
    }
    #[test]
    fn nearest_reading() {
        let s = [sample(0.0, 1.0), sample(1.0, 2.0), sample(2.0, 3.0)];
        assert_eq!(nearest(&s, 1.4).unwrap().values[0], 2.0);
        assert_eq!(nearest(&s, 9.0).unwrap().values[0], 3.0);
        assert!(nearest(&[], 1.0).is_none());
    }
}
