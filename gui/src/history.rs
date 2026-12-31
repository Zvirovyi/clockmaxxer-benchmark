//! Past runs, read from the folder of the logs. Finds runs that were cut off, for example by a crash or a restart.
use crate::run::{Level, Sample, read_samples, verdict};
use std::fs::{self, File, OpenOptions, TryLockError};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};

#[derive(Clone, PartialEq, Debug)]
pub enum End {
    /// The exit code
    Code(i32),
    /// `restarted`: the PC has started again since; None = not known
    CutOff { restarted: Option<bool> },
    /// From a version that kept no record of the run: what the report says
    Report(String),
}
#[derive(Clone, PartialEq, Debug)]
pub struct Past {
    /// The record; None for older versions
    file: Option<PathBuf>,
    pub when: String,
    pub tests: String,
    pub part_of: Option<String>,
    /// Folder and start of the names of the log files, main test first
    logs: Vec<PathBuf>,
    pub end: End,
    /// The user was already told that it was cut off.
    pub seen: bool,
}

/// Lines of "key value". The last line may be cut off, and unknown keys are skipped.
fn parse(text: &str, dir: &Path, boot: Option<&str>) -> Option<Past> {
    let whole = &text[..text.rfind('\n')? + 1];
    let value = |key: &str| whole.lines().find_map(|l| l.strip_prefix(key)?.strip_prefix(' '));
    let with = value("with").map(|w| format!(" + {}", w.replace(',', " + "))).unwrap_or_default();
    let end = match value("end").and_then(|e| e.split(' ').next()?.parse().ok()) {
        Some(code) => End::Code(code),
        None => End::CutOff { restarted: value("boot").zip(boot).map(|(then, now)| then != now) },
    };
    Some(Past {
        file: None,
        when: value("start")?.into(),
        tests: format!("{}{with}", value("test")?),
        part_of: value("part-of").map(Into::into),
        logs: whole.lines().filter_map(|l| Some(dir.join(l.strip_prefix("log ")?.split_once(' ')?.1))).collect(),
        end,
        seen: whole.lines().any(|l| l == "seen"),
    })
}
struct Running;
/// None = this is no record.
fn read(path: &Path, boot: Option<&str>) -> Result<Option<Past>, Running> {
    let Ok(mut file) = File::open(path) else { return Ok(None) };
    // Its launcher holds the lock until it ends, in whatever way.
    if let Err(TryLockError::WouldBlock) = file.try_lock_shared() {
        return Err(Running);
    }
    let mut text = Vec::new();
    let _ = file.read_to_end(&mut text);
    let past = parse(&String::from_utf8_lossy(&text), path.parent().unwrap_or(path), boot);
    Ok(past.map(|p| Past { file: Some(path.into()), ..p }))
}
/// A test of a version without records, from the name of its report: vk_<test>_<date>_<time>_report.txt
fn from_report(path: &Path) -> Option<Past> {
    let name = path.file_name()?.to_str()?.strip_suffix("_report.txt")?;
    let mut parts = name.strip_prefix("vk_")?.rsplitn(3, '_');
    let (time, date, test) = (parts.next()?, parts.next()?, parts.next()?);
    let digits = |s: &str, n: usize| s.len() == n && s.bytes().all(|b| b.is_ascii_digit());
    if !digits(time, 6) || !digits(date, 8) {
        return None;
    }
    let report = fs::read_to_string(path).ok()?;
    let verdict = report.lines().find_map(|l| l.strip_prefix("Verdict")?.split_once(": ")).map_or("No result", |v| v.1);
    let (d, t) = (date, time);
    Some(Past {
        file: None,
        when: format!("{}-{}-{} {}:{}:{}", &d[..4], &d[4..6], &d[6..], &t[..2], &t[2..4], &t[4..]),
        tests: test.into(),
        part_of: None,
        logs: vec![path.with_file_name(name)],
        end: End::Report(verdict.into()),
        seen: true,
    })
}
/// Changes with every start of the PC. Not known on Windows.
fn boot_id() -> Option<String> {
    Some(fs::read_to_string("/proc/sys/kernel/random/boot_id").ok()?.trim().into())
}
/// Newest first, without a run that is still going.
pub fn list(dir: &Path) -> Vec<Past> {
    let boot = boot_id();
    let files: Vec<PathBuf> = fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.path()).collect();
    let is = |p: &&PathBuf, start: &str, end: &str| {
        p.file_name().is_some_and(|n| n.to_string_lossy().starts_with(start) && n.to_string_lossy().ends_with(end))
    };
    let records: Vec<_> = files.iter().filter(|p| is(p, "run_", ".txt")).map(|p| read(p, boot.as_deref())).collect();
    let running = records.iter().any(Result::is_err);
    let mut runs: Vec<Past> = records.into_iter().flatten().flatten().collect();
    let known: Vec<PathBuf> = runs.iter().flat_map(|r| r.logs.clone()).collect();
    // The tests of a run that is still going cannot be told from those without a record, so the latter then wait.
    let old = files.iter().filter(|p| !running && is(p, "vk_", "_report.txt")).filter_map(|p| from_report(p));
    let old: Vec<Past> = old.filter(|p| !known.contains(&p.logs[0])).collect();
    runs.extend(old);
    runs.sort_by(|a, b| b.when.cmp(&a.when));
    runs
}

impl Past {
    pub fn result(&self) -> (Level, String) {
        match &self.end {
            End::Code(c) => {
                let (level, text) = verdict(Some(*c));
                (level, text.into())
            }
            End::CutOff { .. } => (Level::Warning, "Cut off before the end".into()),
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
    /// For a run that was cut off: what is known about it, and no more.
    pub fn explain(&self) -> Option<String> {
        let End::CutOff { restarted } = self.end else { return None };
        let why = match restarted {
            Some(true) => "The PC has been restarted since. The test may have crashed it.",
            Some(false) => "The PC was not restarted since. The benchmark was closed or crashed.",
            None => "The PC may have crashed or restarted, or the benchmark was closed.",
        };
        Some(why.into())
    }
    /// Remembers that the user was told.
    pub fn mark_seen(&mut self) {
        self.seen = true;
        if let Some(f) = &self.file {
            // On a line of its own, even if the last one was cut off.
            let _ = OpenOptions::new().append(true).open(f).and_then(|mut f| f.write_all(b"\nseen\n"));
        }
    }
    /// The readings of the main test, or of another one if it has none, and the last phase.
    pub fn samples(&self) -> (Vec<Sample>, Option<String>) {
        let all = self.logs.iter().map(|l| read_samples(&with_end(l, "_telemetry.csv")));
        all.into_iter().find(|s| !s.0.is_empty()).unwrap_or_default()
    }
    /// The reports of all its tests.
    pub fn reports(&self) -> Vec<String> {
        let read = |l: &PathBuf| match fs::read_to_string(with_end(l, "_report.txt")) {
            Ok(t) => t.lines().map(String::from).collect(),
            Err(_) => vec!["No report was written.".to_string()],
        };
        let name = |l: &PathBuf| l.file_name().unwrap_or_default().to_string_lossy().into_owned();
        self.logs.iter().flat_map(|l| [vec![name(l)], read(l), vec![String::new()]].concat()).collect()
    }
}
fn with_end(stem: &Path, end: &str) -> PathBuf {
    let mut p = stem.as_os_str().to_owned();
    p.push(end);
    p.into()
}

#[cfg(test)]
pub mod tests {
    use super::*;

    /// A folder of its own for each test.
    pub fn folder(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("clockmaxxer-gui-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }
    /// Another test may be starting a process, which shares the open files of this one, and so the lock, for a moment.
    fn list_when_free(dir: &Path) -> Vec<Past> {
        let look = |_| {
            std::thread::sleep(std::time::Duration::from_millis(10));
            Some(list(dir)).filter(|l| !l.is_empty())
        };
        (0..100).find_map(look).unwrap_or_default()
    }
    const START: &str = "start 2026-12-31 03:17:03\ntest ue\nseconds 60\nwith peak,edge\npart-of Round 2, step 6 of 7\n\
                         boot abc\nlog ue vk_ue_1\nlog peak vk_peak_1\n";

    #[test]
    fn a_run_without_an_end_was_cut_off() {
        let cut = |text: &str, boot| parse(text, Path::new("/x"), boot).unwrap();
        let p = cut(START, Some("abc"));
        assert_eq!((p.tests.as_str(), p.part_of.as_deref()), ("ue + peak + edge", Some("Round 2, step 6 of 7")));
        assert_eq!(p.logs, [Path::new("/x/vk_ue_1"), Path::new("/x/vk_peak_1")]);
        assert_eq!(p.end, End::CutOff { restarted: Some(false) });
        assert_eq!(cut(START, Some("other")).end, End::CutOff { restarted: Some(true) });
        assert_eq!(cut(START, None).end, End::CutOff { restarted: None });
        for code in [0, 2, 7] {
            assert_eq!(cut(&format!("{START}end {code} 2026-12-31 03:18:03\n"), Some("other")).end, End::Code(code));
        }
    }
    #[test]
    fn half_a_line_at_the_end_is_not_trusted() {
        let p = |more: &str| parse(&format!("{START}{more}"), Path::new("/x"), None).unwrap();
        assert!(matches!(p("end 0 2026-12-3").end, End::CutOff { .. }));
        assert!(matches!(p("\0\0\0\0").end, End::CutOff { .. }));
        assert_eq!(p("log edge vk_ed").logs.len(), 2);
        assert_eq!(parse("", Path::new("/x"), None), None);
        assert_eq!(parse("start 2026", Path::new("/x"), None), None);
    }
    #[test]
    fn a_running_test_is_not_cut_off() {
        let dir = folder("active");
        let path = dir.join("run_20261231_031703.txt");
        fs::write(&path, START).unwrap();
        fs::write(dir.join("vk_ue_20261231_031703_report.txt"), "Verdict      : No failure seen in this run\n").unwrap();
        let launcher = File::open(&path).unwrap();
        launcher.lock().unwrap();
        assert_eq!(list(&dir), [], "still running");
        drop(launcher);
        assert!(list_when_free(&dir).iter().any(|p| matches!(p.end, End::CutOff { .. })));
        fs::remove_dir_all(&dir).unwrap();
    }
    /// With a real process that is killed, as in a crash.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_killed_launcher_leaves_a_cut_off_run() {
        let dir = folder("killed");
        let path = dir.join("run_20261231_031703.txt");
        fs::write(&path, START).unwrap();
        // The child gets the locked file as its input, so the lock is released only when it dies.
        let held = File::open(&path).unwrap();
        held.lock().unwrap();
        let mut child = std::process::Command::new("sleep").arg("30").stdin(held).spawn().unwrap();
        assert_eq!(list(&dir), []);
        child.kill().unwrap();
        child.wait().unwrap();
        let mut runs = list_when_free(&dir);
        assert!(matches!(runs[0].end, End::CutOff { .. }) && !runs[0].seen && runs[0].explain().is_some());
        runs[0].mark_seen();
        assert_eq!(list_when_free(&dir)[0], runs[0], "stays cut off, but is not announced again");
        fs::remove_dir_all(&dir).unwrap();
    }
    #[test]
    fn older_logs_without_a_record_are_listed() {
        let dir = folder("older");
        fs::write(dir.join("vk_siegeclock_20261231_031703_report.txt"), "Verdict      : DEVICE LOST at x\nGPU\n").unwrap();
        fs::write(dir.join("vk_siegeclock_20261231_031703_telemetry.csv"), "head\n1.0,A,1,2,3,4,5,6\n1.1,B,2,2,3").unwrap();
        fs::write(dir.join("notes_report.txt"), "").unwrap();
        let runs = list(&dir);
        assert_eq!(runs.len(), 1);
        assert_eq!((runs[0].when.as_str(), runs[0].tests.as_str()), ("2026-12-31 03:17:03", "siegeclock"));
        assert_eq!(runs[0].result().0, Level::Bad);
        let (samples, phase) = runs[0].samples();
        assert_eq!((samples.len(), phase.as_deref()), (1, Some("A")), "the line that was cut off is skipped");
        fs::remove_dir_all(&dir).unwrap();
    }
}
