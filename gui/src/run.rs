//! Runs `clockmaxxer` and reads what it prints and the sensor log it writes. Knows nothing about the window.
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

#[derive(Clone, Copy, PartialEq, Debug)]
pub struct Sample {
    pub time: f32,
    /// Clock in MHz, voltage in mV, power in W, hotspot in degrees C
    pub values: [f32; 4],
}
/// One line of the telemetry file: time, phase, clock, memory clock, activity, voltage, power, hotspot.
fn parse_sample(line: &str) -> Option<(Sample, &str)> {
    let f: Vec<&str> = line.trim_end().split(',').collect();
    let [time, phase, clock, _, _, volt, watt, hot] = f[..] else { return None };
    let n = |s: &str| s.parse::<f32>().ok();
    Some((Sample { time: n(time)?, values: [n(clock)?, n(volt)?, n(watt)?, n(hot)?] }, phase))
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

pub struct Settings {
    pub test: String,
    pub side_load: Vec<String>,
    pub seconds: u32,
    pub validate: bool,
}
impl Settings {
    fn arguments(&self) -> Vec<String> {
        let mut a = vec!["run".into(), self.test.clone(), "--seconds".into(), self.seconds.to_string()];
        a.push("--stop-on-stdin".into());
        if !self.side_load.is_empty() {
            a.extend(["--side-load".into(), self.side_load.join(",")]);
        }
        if self.validate {
            a.push("--debug-layer".into());
        }
        a
    }
}

enum Event {
    Line(String),
    /// None = no exit code
    Exit(Option<i32>),
}
/// A running benchmark. Dropping it asks the benchmark to stop.
pub struct Run {
    test: String,
    stop: Option<ChildStdin>,
    events: Receiver<Event>,
    tail: Option<Tail>,
}
/// What happened since the last look.
#[derive(Default)]
pub struct News {
    pub lines: Vec<String>,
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
    pub fn start(program: &Path, s: &Settings) -> Result<Run, String> {
        let mut child: Child = command(program)
            .args(s.arguments())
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
        Ok(Run { test: s.test.clone(), stop, events, tail: None })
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
        for e in self.events.try_iter() {
            match e {
                Event::Exit(code) => n.exit = Some(code),
                Event::Line(l) => match l.strip_prefix("LOG ") {
                    None => n.lines.push(l),
                    // Tests that run alongside have logs of their own.
                    Some(stem) if self.tail.is_none() && is_log_of(stem, &self.test) => {
                        self.tail = Tail::open(Path::new(&format!("{stem}_telemetry.csv")));
                    }
                    Some(_) => {}
                },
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
/// The meaning of an exit code of `clockmaxxer run`.
pub fn verdict(code: Option<i32>) -> (Level, &'static str) {
    match code {
        Some(0) => (Level::Good, "No failure seen"),
        Some(2) => (Level::Bad, "Device lost: a real hang"),
        Some(3) => (Level::Bad, "Wrong results: calculation errors"),
        Some(4) => (Level::Bad, "Stall without device loss"),
        Some(6) => (Level::Bad, "The system recorded a GPU hang"),
        Some(5) => (Level::Warning, "Invalid test: validation errors"),
        Some(_) => (Level::Warning, "Not a result: the test had an error or could not run"),
        None => (Level::Warning, "Not a result: the benchmark was ended from outside"),
    }
}

/// At most two points for each of `columns` slices of time: the lowest and the highest, so that short peaks stay visible.
pub fn thin(samples: &[Sample], value: usize, span: f32, columns: usize) -> Vec<(f32, f32)> {
    let column = |s: &Sample| ((s.time / span * columns as f32) as usize).min(columns - 1);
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
        let s = Settings { test: "ue".into(), side_load: vec!["vram".into(), "raster".into()], seconds: 60, validate: true };
        assert_eq!(s.arguments().join(" "), "run ue --seconds 60 --stop-on-stdin --side-load vram,raster --debug-layer");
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
    fn thinning_keeps_peaks_in_order() {
        let mut s: Vec<Sample> = (0..1000).map(|i| sample(i as f32 / 100.0, 1000.0)).collect();
        s[505].values[0] = 3335.0;
        let t = thin(&s, 0, 10.0, 50);
        assert!(t.len() <= 100);
        assert!(t.contains(&(5.05, 3335.0)));
        assert!(t.windows(2).all(|w| w[0].0 <= w[1].0));
        assert!(thin(&[], 0, 10.0, 50).is_empty());
    }
    #[test]
    fn nearest_reading() {
        let s = [sample(0.0, 1.0), sample(1.0, 2.0), sample(2.0, 3.0)];
        assert_eq!(nearest(&s, 1.4).unwrap().values[0], 2.0);
        assert_eq!(nearest(&s, 9.0).unwrap().values[0], 3.0);
        assert!(nearest(&[], 1.0).is_none());
    }
}
