//! Previous runs, read from the folder of the logs. A run is one session and holds the tests that ran in it, one after another.
//! Finds runs that were cut off, for example by a crash or a restart. `src/record.rs` of the benchmark describes the format.
use crate::outcome::{ADVICE, NO_PROOF};
use crate::trash::Remover;
use crate::run::{Level, STOPPED, Sample, last_time, read_samples, verdict};
use std::fs::{self, File, OpenOptions, TryLockError};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};

#[derive(Clone, PartialEq, Debug)]
pub enum End {
    /// The exit code
    Code(i32),
    CutOff,
    /// From a version that kept no record: what the report says
    Report(String),
}
/// One test of a run, with those that ran next to it.
#[derive(Clone, PartialEq, Debug)]
pub struct Test {
    pub number: usize,
    /// 0 = not known
    pub round: usize,
    pub tests: String,
    /// Seconds since the start of the run
    start: f32,
    pub length: Length,
    pub end: End,
    /// Folder and start of the names of the log files, main test first
    logs: Vec<PathBuf>,
}
/// How long something ran, in seconds.
#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Length {
    Exact(f32),
    /// Until the last thing that was saved
    About(f32),
    Unknown,
}
#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Kind {
    Cycle,
    Custom,
    /// From a version that recorded each test alone
    Single,
}
#[derive(Clone, PartialEq, Debug)]
pub struct Run {
    /// The record; None for the oldest versions
    file: Option<PathBuf>,
    pub when: String,
    pub kind: Kind,
    pub tests: Vec<Test>,
    pub end: End,
    /// The PC has started again since; None = not known
    restarted: Option<bool>,
    /// With the rests between the tests
    pub length: Length,
    /// The user was already told that it was cut off.
    pub seen: bool,
}

impl std::fmt::Display for Length {
    fn fmt(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
        let (about, seconds) = match self {
            Length::Exact(s) => ("", *s),
            Length::About(s) => ("about ", *s),
            Length::Unknown => return write!(f, "unknown length"),
        };
        let s = seconds.round() as u64;
        match s {
            0..60 => write!(f, "{about}{s} s"),
            60..3600 => write!(f, "{about}{} min {} s", s / 60, s % 60),
            _ => write!(f, "{about}{} h {} min", s / 3600, s / 60 % 60),
        }
    }
}

/// Seconds since some fixed day of a time as 2026-12-31 03:17:03.
fn seconds_of(time: &str) -> Option<i64> {
    let n: Vec<i64> = time.split(['-', ' ', ':']).map(|p| p.parse().ok()).collect::<Option<_>>()?;
    let [y, m, d, hour, minute, second] = n[..] else { return None };
    // Years that begin in March, so that the leap day is the last one.
    let (y, m) = if m > 2 { (y, m - 3) } else { (y - 1, m + 9) };
    let days = y * 365 + y / 4 - y / 100 + y / 400 + (m * 153 + 2) / 5 + d;
    Some(((days * 24 + hour) * 60 + minute) * 60 + second)
}

/// Lines of "key value". The last line may be cut off, and unknown keys are skipped.
/// `last`: time of the last reading in the logs of a test.
fn parse(text: &str, dir: &Path, boot: Option<&str>, last: impl Fn(&[PathBuf]) -> Option<f32>) -> Option<Run> {
    let whole = &text[..text.rfind('\n')? + 1];
    let value = |key: &str| whole.lines().find_map(|l| l.strip_prefix(key)?.strip_prefix(' '));
    let when = value("start")?.to_string();
    let restarted = value("boot").zip(boot).map(|(then, now)| then != now);
    let seen = whole.lines().any(|l| l == "seen");
    // Only names this program makes, and only in this folder: the files can be removed.
    let ours = |s: &&str| s.starts_with("vk_") && s.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_');
    let log = |l: &str| Some(dir.join(l.split_once(' ').map(|l| l.1).filter(ours)?));
    let run = |kind, tests, end, length| Run { file: None, when: when.clone(), kind, tests, end, restarted, length, seen };
    if value("format") != Some("2") {
        return single(whole, &when, log, last).map(|t| run(Kind::Single, vec![t.clone()], t.end, t.length));
    }

    let (mut tests, mut end): (Vec<Test>, Option<(i32, f32)>) = (Vec::new(), None);
    for (key, rest) in whole.lines().filter_map(|l| l.split_once(' ')) {
        let f: Vec<&str> = rest.split(' ').collect();
        match (key, &f[..]) {
            ("test", [number, start, round, names]) => {
                let (Ok(number), Ok(start), Ok(round)) = (number.parse(), start.parse(), round.parse()) else { continue };
                let tests_ = names.replace(',', " + ");
                let (length, end) = (Length::Unknown, End::CutOff);
                tests.push(Test { number, round, tests: tests_, start, length, end, logs: Vec::new() });
            }
            ("log", _) => {
                if let Some((t, l)) = tests.last_mut().zip(log(rest)) {
                    t.logs.push(l);
                }
            }
            ("done", [number, code, time]) => {
                let (Ok(number), Ok(code), Ok(time)) = (number.parse::<usize>(), code.parse(), time.parse::<f32>()) else {
                    continue;
                };
                if let Some(t) = tests.last_mut().filter(|t| t.number == number) {
                    (t.end, t.length) = (End::Code(code), Length::Exact(time - t.start));
                }
            }
            ("end", [code, time]) => end = code.parse().ok().zip(time.parse().ok()),
            _ => {}
        }
    }
    if let Some(t) = tests.last_mut().filter(|t| t.end == End::CutOff) {
        t.length = last(&t.logs).map_or(Length::Unknown, Length::About);
    }
    let kind = if value("type") == Some("cycle") { Kind::Cycle } else { Kind::Custom };
    let length = match (end, tests.last()) {
        (Some((_, time)), _) => Length::Exact(time),
        (_, Some(Test { start, length: Length::Exact(l) | Length::About(l), .. })) => Length::About(start + l),
        (_, Some(t)) if t.start > 0.0 => Length::About(t.start),
        _ => Length::Unknown,
    };
    Some(run(kind, tests, end.map_or(End::CutOff, |e| End::Code(e.0)), length))
}
/// The record of a version that made one for each test.
fn single(
    text: &str,
    when: &str,
    log: impl Fn(&str) -> Option<PathBuf>,
    last: impl Fn(&[PathBuf]) -> Option<f32>,
) -> Option<Test> {
    let value = |key: &str| text.lines().find_map(|l| l.strip_prefix(key)?.strip_prefix(' '));
    let with = value("with").map(|w| format!(" + {}", w.replace(',', " + "))).unwrap_or_default();
    let logs: Vec<PathBuf> = text.lines().filter_map(|l| log(l.strip_prefix("log ")?).filter(|_| l.starts_with("log "))).collect();
    let end = value("end").and_then(|e| e.split_once(' ')).and_then(|(code, at)| Some((code.parse().ok()?, at)));
    let (end, length) = match end {
        Some((code, at)) => {
            let took = seconds_of(at).zip(seconds_of(when)).map(|(b, a)| (b - a) as f32).filter(|s| *s >= 0.0);
            (End::Code(code), took.map_or(Length::Unknown, Length::Exact))
        }
        None => (End::CutOff, last(&logs).map_or(Length::Unknown, Length::About)),
    };
    Some(Test { number: 1, round: 0, tests: format!("{}{with}", value("test")?), start: 0.0, length, end, logs })
}
struct Running;
/// None = this is no record.
fn read(path: &Path, boot: Option<&str>) -> Result<Option<Run>, Running> {
    let Ok(mut file) = File::open(path) else { return Ok(None) };
    // Its launcher holds the lock until it ends, in whatever way.
    if let Err(TryLockError::WouldBlock) = file.try_lock_shared() {
        return Err(Running);
    }
    let mut text = Vec::new();
    let _ = file.read_to_end(&mut text);
    let run = parse(&String::from_utf8_lossy(&text), path.parent().unwrap_or(path), boot, last_reading);
    Ok(run.map(|r| Run { file: Some(path.into()), ..r }))
}
fn last_reading(logs: &[PathBuf]) -> Option<f32> {
    logs.iter().find_map(|l| last_time(&with_end(l, "_telemetry.csv")))
}
/// A test of a version without records, from the name of its report: vk_<test>_<date>_<time>_report.txt
fn from_report(path: &Path) -> Option<Run> {
    let name = path.file_name()?.to_str()?.strip_suffix("_report.txt")?;
    let mut parts = name.strip_prefix("vk_")?.rsplitn(3, '_');
    let (t, d, test) = (parts.next()?, parts.next()?, parts.next()?);
    let digits = |s: &str, n: usize| s.len() == n && s.bytes().all(|b| b.is_ascii_digit());
    if !digits(t, 6) || !digits(d, 8) {
        return None;
    }
    let report = fs::read_to_string(path).ok()?;
    let line = |key: &str| report.lines().find_map(|l| Some(l.strip_prefix(key)?.split_once(": ")?.1));
    let logs = vec![path.with_file_name(name)];
    // "Finished     : 2026-12-31 03:17:16, 13.2 s after start, phase X"
    let took = line("Finished").and_then(|l| l.split(", ").nth(1)?.strip_suffix(" s after start")?.parse().ok());
    let length = match took {
        Some(s) => Length::Exact(s),
        None => last_reading(&logs).map_or(Length::Unknown, Length::About),
    };
    let end = End::Report(line("Verdict").unwrap_or("No result").into());
    Some(Run {
        file: None,
        when: format!("{}-{}-{} {}:{}:{}", &d[..4], &d[4..6], &d[6..], &t[..2], &t[2..4], &t[4..]),
        kind: Kind::Single,
        tests: vec![Test { number: 1, round: 0, tests: test.into(), start: 0.0, length, end: end.clone(), logs }],
        end,
        restarted: None,
        length,
        seen: true,
    })
}
/// Changes with every start of the PC. Not known on Windows.
fn boot_id() -> Option<String> {
    Some(fs::read_to_string("/proc/sys/kernel/random/boot_id").ok()?.trim().into())
}
/// At most `most` runs, newest first, without one that is still going.
pub fn list(dir: &Path, most: usize) -> Vec<Run> {
    let boot = boot_id();
    let files: Vec<PathBuf> = fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.path()).collect();
    let is = |p: &&PathBuf, start: &str, end: &str| {
        p.file_name().is_some_and(|n| n.to_string_lossy().starts_with(start) && n.to_string_lossy().ends_with(end))
    };
    let records: Vec<_> = files.iter().filter(|p| is(p, "run_", ".txt")).map(|p| read(p, boot.as_deref())).collect();
    let running = records.iter().any(Result::is_err);
    let mut runs: Vec<Run> = records.into_iter().flatten().flatten().collect();
    let known: std::collections::HashSet<PathBuf> =
        runs.iter().flat_map(|r| &r.tests).flat_map(|t| t.logs.clone()).map(|l| with_end(&l, "_report.txt")).collect();
    // The tests of a run that is still going cannot be told from those without a record, so the latter then wait.
    let old = files.iter().filter(|p| !running && is(p, "vk_", "_report.txt") && !known.contains(*p));
    runs.extend(old.filter_map(|p| from_report(p)));
    runs.sort_by(|a, b| b.when.cmp(&a.when));
    runs.truncate(most);
    runs
}

impl Test {
    pub fn result(&self) -> (Level, String) {
        match &self.end {
            End::Code(STOPPED) => (Level::Good, "Stopped by you".into()),
            End::Code(c) => {
                let (level, text) = verdict(Some(*c));
                (level, text.into())
            }
            End::CutOff => (Level::Bad, "Interrupted".into()),
            End::Report(v) => {
                let bad = ["DEVICE LOST", "STALL", "WRONG"].iter().any(|w| v.starts_with(w));
                let level = match v.starts_with("No failure") {
                    true => Level::Good,
                    false if bad => Level::Bad,
                    false => Level::Warning,
                };
                (level, v.clone())
            }
        }
    }
    /// The readings of the main test, or of another one if it has none.
    pub fn samples(&self) -> Vec<Sample> {
        self.logs.iter().map(|l| read_samples(&with_end(l, "_telemetry.csv"))).find(|s| !s.is_empty()).unwrap_or_default()
    }
    /// The reports of all that ran together.
    pub fn reports(&self) -> Vec<String> {
        let read = |l: &PathBuf| match fs::read_to_string(with_end(l, "_report.txt")) {
            Ok(t) => t.lines().map(String::from).collect(),
            Err(_) => vec!["No report was written.".to_string()],
        };
        let name = |l: &PathBuf| l.file_name().unwrap_or_default().to_string_lossy().into_owned();
        self.logs.iter().flat_map(|l| [vec![name(l)], read(l), vec![String::new()]].concat()).collect()
    }
}
impl Run {
    pub fn cut_off(&self) -> bool {
        self.end == End::CutOff
    }
    /// The test that failed or was interrupted. A run ends with it, so it is the last one, if any.
    pub fn culprit(&self) -> Option<usize> {
        self.tests.iter().rposition(|t| t.result().0 != Level::Good)
    }
    pub fn name(&self) -> String {
        match (self.kind, &self.tests[..]) {
            (Kind::Cycle, [_]) => "Cycle, 1 test".into(),
            (Kind::Cycle, t) => format!("Cycle, {} tests", t.len()),
            (_, [t, ..]) => t.tests.clone(),
            (_, []) => "Custom".into(),
        }
    }
    pub fn result(&self) -> (Level, String) {
        let culprit = self.culprit().map(|i| &self.tests[i]);
        let of = |t: &Test| if self.kind == Kind::Cycle { format!("test {}, {}", t.number, t.tests) } else { t.tests.clone() };
        match (&self.end, culprit) {
            (End::CutOff, Some(t)) if t.end == End::CutOff => (Level::Bad, format!("Interrupted during {}", of(t))),
            (End::CutOff, None) if self.tests.is_empty() => (Level::Warning, "Interrupted before the first test".into()),
            (End::CutOff, None) => (Level::Warning, format!("Interrupted between tests, after test {}", self.tests.len())),
            (_, Some(t)) if self.kind == Kind::Cycle => (t.result().0, format!("{} in {}", t.result().1, of(t))),
            (_, Some(t)) => t.result(),
            // As when a game was started during the rest
            (End::Code(c), None) => match verdict(Some(*c)) {
                (Level::Good, _) if *c == STOPPED => (Level::Good, "Stopped by you, no failure seen".into()),
                (level, text) => (level, text.into()),
            },
            (End::Report(_), None) => (Level::Good, "No failure seen".into()),
        }
    }
    /// For a run that was cut off: what is known about it, and no more.
    pub fn explain(&self) -> Option<&'static str> {
        let during = self.culprit().is_some();
        self.cut_off().then_some(match (self.restarted, during) {
            (Some(true), true) => "The PC has been restarted since. The test may have crashed it.",
            (Some(true), false) => "The PC has been restarted since. No test was running at that moment.",
            (Some(false), _) => "The PC was not restarted since. The benchmark was closed or crashed.",
            (None, _) => "The PC may have crashed or restarted, or the benchmark was closed.",
        })
    }
    /// What the result means, or what to do now.
    pub fn advice(&self) -> String {
        match (self.explain(), self.result().0) {
            (Some(why), _) if self.culprit().is_some() => format!("{why} {ADVICE}"),
            (Some(why), _) => why.into(),
            (_, Level::Bad) => ADVICE.into(),
            (_, Level::Warning) => "This says nothing about the card. Details shows why.".into(),
            (_, Level::Good) => NO_PROOF.into(),
        }
    }
    /// Tells runs apart, also after the list was read again.
    pub fn key(&self) -> PathBuf {
        let log = || self.tests.first().and_then(|t| t.logs.first()).cloned();
        self.file.clone().or_else(log).unwrap_or_default()
    }
    /// Removes the record and the logs and reports of all tests, and nothing else. Can be repeated: files that are already gone
    /// do not matter. `Err`: why some of them are still there.
    pub fn remove(&self, remover: Remover) -> Result<(), String> {
        let there = |files: Vec<PathBuf>| files.into_iter().filter(|f| f.exists()).collect::<Vec<_>>();
        // Held until the logs are gone, so that a benchmark that starts now does not clean up the same run.
        let mut lock = None;
        if let Some(Ok(f)) = self.file.as_ref().map(File::open) {
            if let Err(TryLockError::WouldBlock) = f.try_lock() {
                return Err("it is still going on".into());
            }
            lock = Some(f);
        }
        let ends = ["_telemetry.csv", "_frames.csv", "_report.txt"];
        let logs = self.tests.iter().flat_map(|t| &t.logs).flat_map(|l| ends.map(|e| with_end(l, e))).collect();
        // The record last. Without it, logs that are left would look like runs of an older version.
        for (files, unlock) in [(logs, false), (self.file.iter().cloned().collect(), true)] {
            if unlock {
                lock = None;
            }
            let files = there(files);
            let result = if files.is_empty() { Ok(()) } else { remover(&files) };
            if !there(files).is_empty() {
                return Err(result.err().map_or("some files are still there".into(), |e| e.to_string()));
            }
        }
        drop(lock);
        Ok(())
    }
    /// Remembers that the user was told.
    pub fn mark_seen(&mut self) {
        self.seen = true;
        if let Some(f) = &self.file {
            // On a line of its own, even if the last one was cut off.
            let _ = OpenOptions::new().append(true).open(f).and_then(|mut f| f.write_all(b"\nseen\n"));
        }
    }
}
fn with_end(stem: &Path, end: &str) -> PathBuf {
    let mut p = stem.as_os_str().to_owned();
    p.push(end);
    p.into()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A folder of its own for each test.
    fn folder(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("clockmaxxer-gui-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }
    /// Another test may be starting a process, which shares the open files of this one, and so the lock, for a moment.
    fn list_when_free(dir: &Path) -> Vec<Run> {
        let look = |_| {
            std::thread::sleep(std::time::Duration::from_millis(10));
            Some(list(dir, 100)).filter(|l| !l.is_empty())
        };
        (0..100).find_map(look).unwrap_or_default()
    }
    const HEAD: &str = "format 2\nstart 2026-12-31 03:17:03\ntype cycle\nseconds 60\nboot abc\n";
    /// Tests from 1, a minute each with 5 seconds of rest.
    fn cycle(tests: usize) -> String {
        let one = |n: usize| {
            let at = (n - 1) as f32 * 65.0;
            format!("test {n} {at:.1} {} ue,peak\nlog ue vk_ue_{n}\nlog peak vk_peak_{n}\ndone {n} 0 {:.1}\n", n / 7 + 1, at + 60.0)
        };
        HEAD.to_string() + &(1..=tests).map(one).collect::<String>()
    }
    fn read(text: &str) -> Run {
        parse(text, Path::new("/x"), Some("abc"), |_| Some(12.4)).unwrap()
    }

    #[test]
    fn a_run_holds_its_tests() {
        let r = read(&(cycle(3) + "end 7 191.5\n"));
        assert_eq!((r.kind, r.tests.len(), r.name().as_str()), (Kind::Cycle, 3, "Cycle, 3 tests"));
        assert_eq!((r.tests[1].number, r.tests[1].tests.as_str()), (2, "ue + peak"));
        assert_eq!(r.tests[1].logs, [Path::new("/x/vk_ue_2"), Path::new("/x/vk_peak_2")]);
        assert_eq!((r.end.clone(), r.culprit()), (End::Code(7), None));
        assert_eq!(r.result(), (Level::Good, "Stopped by you, no failure seen".into()));
        let custom = read("format 2\nstart x\ntype custom\ntest 1 0.0 1 peak\ndone 1 0 10.0\nend 0 10.1\n");
        assert_eq!((custom.kind, custom.name().as_str()), (Kind::Custom, "peak"));
    }
    #[test]
    fn one_of_a_hundred_took_the_pc_down() {
        let r = read(&(cycle(99) + "test 100 6435.0 15 peak\nlog peak vk_peak_100\n"));
        assert_eq!((r.tests.len(), r.culprit()), (100, Some(99)));
        assert_eq!(r.result(), (Level::Bad, "Interrupted during test 100, peak".into()));
        assert!(r.tests[..99].iter().all(|t| t.result().0 == Level::Good));
        let r = read(&(cycle(99) + "test 100 6435.0 15 peak\ndone 100 2 6450.0\nend 2 6450.1\n"));
        assert_eq!(r.result(), (Level::Bad, "Device lost: a real hang in test 100, peak".into()));
    }
    #[test]
    fn cut_off_in_the_rest_blames_no_test() {
        let r = read(&cycle(4));
        assert!(r.cut_off() && r.culprit().is_none());
        assert_eq!(r.result(), (Level::Warning, "Interrupted between tests, after test 4".into()));
        let r = parse(&cycle(4), Path::new("/x"), Some("other"), |_| None).unwrap();
        assert!(r.explain().unwrap().contains("No test was running"));
        assert!(read(HEAD).result().1.contains("before the first test"));
    }
    #[test]
    fn advice_fits_the_ending() {
        let last = "test 3 130.0 1 raster\ndone 3 CODE 190.0\nend CODE 190.1\n";
        let advice = |code: &str| read(&(cycle(2) + &last.replace("CODE", code))).advice();
        assert!(advice("3").contains("voltage") && advice("2").contains("voltage"));
        assert!(advice("1").contains("nothing about the card") && !advice("1").contains("voltage"));
        assert!(advice("7").contains("no proof") && advice("0").contains("no proof"));
        assert!(read(&(cycle(2) + "test 3 130.0 1 raster\n")).advice().contains("voltage"), "interrupted during a test");
        assert!(!read(&cycle(2)).advice().contains("voltage"), "interrupted between tests");
    }
    #[test]
    fn half_a_line_at_the_end_is_not_trusted() {
        for cut in ["done 3 0 190", "do", "\0\0\0\0", "end 0 19"] {
            let r = read(&(cycle(2) + "test 3 130.0 1 raster\nlog raster vk_raster_3\n" + cut));
            assert!(r.cut_off() && r.culprit() == Some(2), "{cut:?}");
        }
        assert_eq!(read(&(cycle(2) + "test 3 130.0 1 ras")).tests.len(), 2, "it had not started");
        assert_eq!(read(&(cycle(1) + "test x y z\ndone 9 9 9\ntest\n")).tests.len(), 1);
        assert_eq!(parse("", Path::new("/x"), None, |_| None), None);
        assert_eq!(parse("format 2\nsta", Path::new("/x"), None, |_| None), None);
    }
    #[test]
    fn how_long_it_ran() {
        let text = |r: &Run| (r.length.to_string(), r.tests.last().unwrap().length.to_string());
        let both = |a: &str, b: &str| (a.to_string(), b.to_string());
        // Stopped: with the rests
        assert_eq!(text(&read(&(cycle(3) + "end 7 191.5\n"))), both("3 min 12 s", "1 min 0 s"));
        assert_eq!(text(&read(&(cycle(100) + "end 0 6495.0\n"))).0, "1 h 48 min");
        // Interrupted: until the last reading
        let cut = cycle(2) + "test 3 130.0 1 peak\nlog peak vk_peak_3\n";
        assert_eq!(text(&read(&cut)), both("about 2 min 22 s", "about 12 s"));
        let nothing_saved = parse(&cut, Path::new("/x"), None, |_| None).unwrap();
        assert_eq!(text(&nothing_saved), both("about 2 min 10 s", "unknown length"));
        // Interrupted in the rest: until the end of the last test
        assert_eq!(text(&read(&cycle(2))), both("about 2 min 5 s", "1 min 0 s"));
        // One record for each test
        let old = "start 2026-12-31 23:59:30\ntest ue\nlog ue vk_ue_1\n";
        assert_eq!(text(&read(&format!("{old}end 0 2027-01-01 00:00:32\n"))), both("1 min 2 s", "1 min 2 s"));
        assert_eq!(text(&read(old)), both("about 12 s", "about 12 s"));
    }
    #[test]
    fn records_of_the_version_before() {
        let old = "start 2026-12-31 03:17:03\ntest ue\nseconds 60\nwith peak,edge\npart-of Round 2, step 6 of 7\nboot abc\n\
                   log ue vk_ue_1\nlog peak vk_peak_1\n";
        let r = read(old);
        assert_eq!((r.kind, r.name().as_str(), r.tests.len()), (Kind::Single, "ue + peak + edge", 1));
        assert_eq!((r.tests[0].logs.len(), r.cut_off(), r.culprit()), (2, true, Some(0)));
        let r = read(&format!("{old}end 3 2026-12-31 03:18:03\n"));
        assert_eq!(r.result(), (Level::Bad, "Wrong results: calculation errors".into()));
    }
    #[test]
    fn a_running_test_is_not_cut_off() {
        let dir = folder("active");
        let path = dir.join("run_20261231_031703.txt");
        fs::write(&path, cycle(1)).unwrap();
        fs::write(dir.join("vk_ue_20261231_031703_report.txt"), "Verdict      : No failure seen in this run\n").unwrap();
        let launcher = File::open(&path).unwrap();
        launcher.lock().unwrap();
        assert_eq!(list(&dir, 100), [], "still running");
        drop(launcher);
        assert!(list_when_free(&dir).iter().any(Run::cut_off));
        fs::remove_dir_all(&dir).unwrap();
    }
    /// With a real process that is killed, as in a crash.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_killed_launcher_leaves_a_cut_off_run() {
        let dir = folder("killed");
        let path = dir.join("run_20261231_031703.txt");
        fs::write(&path, cycle(2) + "test 3 130.0 1 peak\nlog peak vk_peak_3\n").unwrap();
        fs::write(dir.join("vk_peak_3_telemetry.csv"), "head\n1.0,A,1,2,3,4,5,6\n7.5,B,2,2,3,4,5,6\n8.0,B,2").unwrap();
        // The child gets the locked file as its input, so the lock is released only when it dies.
        let held = File::open(&path).unwrap();
        held.lock().unwrap();
        let mut child = std::process::Command::new("sleep").arg("30").stdin(held).spawn().unwrap();
        assert_eq!(list(&dir, 100), []);
        child.kill().unwrap();
        child.wait().unwrap();
        let mut runs = list_when_free(&dir);
        assert!(runs[0].cut_off() && !runs[0].seen && runs[0].explain().is_some());
        assert_eq!((runs[0].culprit(), runs[0].length), (Some(2), Length::About(137.5)));
        runs[0].mark_seen();
        assert_eq!(list_when_free(&dir)[0], runs[0], "stays cut off, but is not announced again");
        fs::remove_dir_all(&dir).unwrap();
    }
    fn names(dir: &Path) -> Vec<String> {
        let mut all: Vec<_> = fs::read_dir(dir).unwrap().map(|e| e.unwrap().file_name().to_string_lossy().into_owned()).collect();
        all.sort();
        all
    }
    #[test]
    fn removing_takes_the_whole_run_and_nothing_else() {
        let dir = folder("files-of-a-run");
        let write = |name: &str, text: &str| fs::write(dir.join(name), text).unwrap();
        // One log is already gone, and one line leads out of the folder.
        write("run_20261231_031703.txt", &(cycle(2) + "test 3 9.0 1 ue\nlog ue ../vk_other\nlog ue notes\nend 0 130.0\n"));
        for f in ["vk_ue_1_telemetry.csv", "vk_ue_1_frames.csv", "vk_ue_1_report.txt", "vk_peak_2_report.txt"] {
            write(f, "");
        }
        write("vk_edge_20261230_010101_report.txt", "Verdict      : No failure seen in this run\n");
        write("vk_edge_20261230_010101_telemetry.csv", "head\n");
        for f in ["notes_report.txt", "vk_ue_3_report.txt", "vk_ue_10_report.txt"] {
            write(f, "");
        }
        let runs = list_when_free(&dir);
        assert_eq!(runs.len(), 2);
        assert_eq!(runs[0].remove(crate::trash::delete), Ok(()));
        let old = ["vk_edge_20261230_010101_report.txt", "vk_edge_20261230_010101_telemetry.csv"];
        let other = ["notes_report.txt", "vk_ue_10_report.txt", "vk_ue_3_report.txt"];
        assert_eq!(names(&dir), [&other[..1], &old[..], &other[1..]].concat());
        assert_eq!(runs[0].remove(crate::trash::delete), Ok(()), "again");
        assert_eq!(runs[1].remove(crate::trash::delete), Ok(()), "from a version without records");
        assert_eq!(names(&dir), other);
        fs::remove_dir_all(&dir).unwrap();
    }
    #[test]
    fn a_failed_removal_leaves_the_run_in_the_list() {
        let dir = folder("files-that-stay");
        fs::write(dir.join("run_20261231_031703.txt"), cycle(1) + "end 0 60.0\n").unwrap();
        fs::write(dir.join("vk_ue_1_report.txt"), "").unwrap();
        let run = list_when_free(&dir).remove(0);
        assert_eq!(run.remove(|_| Err(std::io::Error::other("no room"))), Err("no room".into()));
        assert!(run.remove(|_| Ok(())).is_err(), "it says so, but they are still there");
        assert_eq!((names(&dir).len(), list_when_free(&dir).len()), (2, 1));
        // The same for a run that has begun to use this record again.
        let launcher = File::open(dir.join("run_20261231_031703.txt")).unwrap();
        launcher.lock().unwrap();
        assert!(run.remove(crate::trash::delete).unwrap_err().contains("going on"));
        assert_eq!(names(&dir).len(), 2);
        fs::remove_dir_all(&dir).unwrap();
    }
    #[test]
    fn older_logs_without_a_record_are_listed() {
        let dir = folder("older");
        let report = "Verdict      : DEVICE LOST at x\nFinished     : 2026-12-31 03:17:16, 13.2 s after start, phase X\n";
        fs::write(dir.join("vk_siegeclock_20261231_031703_report.txt"), report).unwrap();
        fs::write(dir.join("vk_siegeclock_20261231_031703_telemetry.csv"), "head\n1.0,A,1,2,3,4,5,6\n1.1,B,2,2,3").unwrap();
        // A stall leaves a report without the time.
        fs::write(dir.join("vk_ue_20261230_031703_report.txt"), "Verdict      : STALL: no progress\n").unwrap();
        fs::write(dir.join("vk_ue_20261230_031703_telemetry.csv"), "head\n44.0,A,1,2,3,4,5,6\n").unwrap();
        fs::write(dir.join("notes_report.txt"), "").unwrap();
        let runs = list(&dir, 100);
        assert_eq!(runs.len(), 2);
        assert_eq!((runs[0].when.as_str(), runs[0].name().as_str()), ("2026-12-31 03:17:03", "siegeclock"));
        assert_eq!((runs[0].result().0, runs[0].length), (Level::Bad, Length::Exact(13.2)));
        assert_eq!(runs[0].tests[0].samples().len(), 1, "the line that was cut off is skipped");
        assert_eq!(runs[1].length, Length::About(44.0));
        assert_eq!(list(&dir, 1).len(), 1);
        fs::remove_dir_all(&dir).unwrap();
    }
}
