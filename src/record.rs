//! A small file for each run in the folder of the logs. It is written before the GPU gets any load, gets a line when a test
//! starts and ends, and is closed with the result. So it shows if a run was cut off, for example by a crash or a restart, and
//! during which test. The GUI reads these files. All times are seconds since the start of the run.
//!
//! ```text
//! format 2
//! start 2026-12-31 03:17:03
//! type cycle
//! seconds 60
//! test 1 0.0 1 ue,peak              number, time, round, tests
//! log ue vk_ue_20261231_031703      start of the names of its log files
//! done 1 0 66.2                     number, exit code, time
//! end 7 66.4                        exit code, time
//! ```
use crate::launcher::Options;
use crate::platform;
use std::fs::{File, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::Instant;

/// How many runs are kept, with all their files, whatever the number of tests in them.
const KEEP_RUNS: usize = 50;
/// A run can take hours, so their size is limited too.
const KEEP_BYTES: u64 = 2 << 30;

pub struct Record {
    /// Stays locked as long as this process lives, which tells a run that is still going from one that was cut off.
    file: File,
    start: Instant,
}

impl Record {
    pub fn create(logs: &Path, o: &Options, seconds: f64) -> Result<Record, String> {
        let now = platform::local_time();
        let path = logs.join(format!("run_{}.txt", now.file_stamp()));
        let cannot = |e: &dyn std::fmt::Display| format!("cannot write {}: {e}", path.display());
        let file = OpenOptions::new().write(true).create_new(true).open(&path).map_err(|e| cannot(&e))?;
        file.try_lock().map_err(|e| cannot(&e))?;
        let mut r = Record { file, start: Instant::now() };
        let mut t = format!("format 2\nstart {now}\ntype {}\nseconds {seconds}\n", o.plan.name());
        if o.validate {
            t += "debug-layer on\n";
        }
        if let Some(b) = platform::boot_id() {
            t += &format!("boot {b}\n");
        }
        r.add(&t).map_err(|e| cannot(&e))?;
        platform::sync_folder(logs);
        prune(logs, KEEP_RUNS, KEEP_BYTES);
        println!("RECORD {}", path.display()); // read by the GUI
        Ok(r)
    }
    /// Returns when the disk has stored it.
    fn add(&mut self, text: &str) -> std::io::Result<()> {
        self.file.write_all(text.as_bytes())?;
        self.file.sync_all()
    }
    fn time(&self) -> f64 {
        self.start.elapsed().as_secs_f64()
    }
    pub fn test(&mut self, number: usize, round: usize, tests: &[String]) {
        let _ = self.add(&format!("test {number} {:.1} {round} {}\n", self.time(), tests.join(",")));
    }
    /// `stem`: start of the names of the log files.
    pub fn log(&mut self, test: &str, stem: &str) {
        let _ = self.add(&format!("log {test} {stem}\n"));
    }
    pub fn done(&mut self, number: usize, code: i32) {
        let _ = self.add(&format!("done {number} {code} {:.1}\n", self.time()));
    }
    pub fn end(mut self, code: i32) {
        let _ = self.add(&format!("end {code} {:.1}\n", self.time()));
    }
}

/// run_<date>_<time>.txt
fn is_record(name: &str) -> bool {
    let time = name.strip_prefix("run_").and_then(|n| n.strip_suffix(".txt"));
    time.is_some_and(|t| t.len() == 15 && t.bytes().enumerate().all(|(i, b)| if i == 8 { b == b'_' } else { b.is_ascii_digit() }))
}
/// The log files of a run. Only names this program makes, and only in this folder.
fn files_of(record: &str, logs: &Path) -> Vec<PathBuf> {
    let stems = record.lines().filter_map(|l| Some(l.strip_prefix("log ")?.split_once(' ')?.1));
    let ours = |s: &&str| s.starts_with("vk_") && s.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_');
    let ends = ["_telemetry.csv", "_frames.csv", "_report.txt"];
    stems.filter(ours).flat_map(|s| ends.map(|e| logs.join(format!("{s}{e}")))).collect()
}
/// Deletes the oldest runs with all their logs, until at most `keep` runs and about `bytes` are left. Only looks at runs that have
/// a record, so logs of older versions and any other files stay. Never deletes the newest run, one that is still going, or the
/// last one that was cut off.
fn prune(logs: &Path, keep: usize, bytes: u64) {
    let name = |p: &PathBuf| p.file_name().unwrap_or_default().to_string_lossy().into_owned();
    let files = std::fs::read_dir(logs).into_iter().flatten().flatten().map(|e| e.path());
    let mut records: Vec<PathBuf> = files.filter(|p| is_record(&name(p))).collect();
    records.sort_by_key(|p| std::cmp::Reverse(name(p))); // the names contain the time
    let (mut cut_off_kept, mut size) = (false, 0);
    for (i, path) in records.iter().enumerate() {
        let Ok(file) = File::open(path) else { continue };
        if file.try_lock_shared().is_err() {
            continue; // still going
        }
        let text = std::fs::read(path).map(|t| String::from_utf8_lossy(&t).into_owned()).unwrap_or_default();
        let files = files_of(&text, logs);
        size += files.iter().filter_map(|f| f.metadata().ok()).map(|m| m.len()).sum::<u64>();
        let cut_off = !text.lines().any(|l| l.starts_with("end "));
        let last_cut_off = cut_off && !cut_off_kept;
        cut_off_kept |= cut_off;
        let fits = i == 0 || (i < keep && size <= bytes);
        if fits || last_cut_off || !text.lines().any(|l| l.starts_with("start ")) {
            continue;
        }
        drop(file);
        // The record last, so that nothing is left without one if this is interrupted.
        files.iter().chain([path]).for_each(|f| drop(std::fs::remove_file(f)));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::launcher::Extras;
    use crate::plan::Plan;

    fn folder(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("clockmaxxer-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn written_at_once_and_locked_while_running() {
        let dir = folder("record");
        let o = Options {
            plan: Plan::Cycle,
            seconds: 60.0,
            logs: None,
            validate: false,
            inject_fault: false,
            force: false,
            stop_on_stdin: false,
            extras: Extras::default(),
        };
        let mut r = Record::create(&dir, &o, 60.0).unwrap();
        r.test(1, 1, &["ue".into(), "peak".into()]);
        r.log("ue", "vk_ue_1");
        let path = std::fs::read_dir(&dir).unwrap().next().unwrap().unwrap().path();
        assert!(File::open(&path).unwrap().try_lock_shared().is_err(), "still running");
        if cfg!(unix) {
            // On Windows a locked file cannot be read.
            let t = std::fs::read_to_string(&path).unwrap();
            assert!(t.starts_with("format 2\nstart ") && t.contains("\ntype cycle\nseconds 60\n"), "{t}");
            assert!(t.ends_with("\ntest 1 0.0 1 ue,peak\nlog ue vk_ue_1\n"), "{t}");
        }
        r.done(1, 0);
        r.end(7);
        // Another test may be starting a process, which shares the open files of this one for a moment.
        let free = (0..100).any(|_| {
            std::thread::sleep(std::time::Duration::from_millis(10));
            File::open(&path).unwrap().try_lock_shared().is_ok()
        });
        assert!(free, "the lock is gone with the end");
        assert!(std::fs::read_to_string(&path).unwrap().ends_with("\ndone 1 0 0.0\nend 7 0.0\n"));
        std::fs::remove_dir_all(&dir).unwrap();
    }
    #[test]
    fn a_run_counts_as_one_and_size_counts_too() {
        let dir = folder("prune-size");
        for i in 0..6 {
            let mut t = String::from("format 2\nstart x\n");
            for test in 0..20 {
                t += &format!("test {test} 0.0 1 ue\nlog ue vk_ue_{i}{test:02}\ndone {test} 0 1.0\n");
                std::fs::write(dir.join(format!("vk_ue_{i}{test:02}_telemetry.csv")), [0; 100]).unwrap();
            }
            std::fs::write(dir.join(format!("run_2026010{i}_000000.txt")), t + "end 0 9.0\n").unwrap();
        }
        let left = || {
            let names = std::fs::read_dir(&dir).unwrap().map(|e| e.unwrap().file_name().to_string_lossy().into_owned());
            let (runs, logs): (Vec<_>, Vec<_>) = names.partition(|n| n.starts_with("run_"));
            (runs.len(), logs.len())
        };
        prune(&dir, 5, u64::MAX);
        assert_eq!(left(), (5, 100));
        prune(&dir, 5, 6500); // 2000 bytes each
        assert_eq!(left(), (3, 60));
        prune(&dir, 5, 0);
        assert_eq!(left(), (1, 20), "the newest stays");
        std::fs::remove_dir_all(&dir).unwrap();
    }
    #[test]
    fn only_old_recorded_runs_are_deleted() {
        let dir = std::env::temp_dir().join(format!("clockmaxxer-prune-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("logs")).unwrap();
        let logs = dir.join("logs");
        let write = |name: &str, text: &str| std::fs::write(logs.join(name), text).unwrap();
        // Runs 0 to 9, from old to new. 1 and 3 were cut off, 2 is still going.
        for i in 0..10 {
            let end = if [1, 2, 3].contains(&i) { "" } else { "end 0 x\n" };
            write(&format!("run_2026010{i}_000000.txt"), &format!("start x\nlog ue vk_ue_{i}\nlog peak vk_peak_{i}\n{end}"));
            for end in ["ue_N_telemetry.csv", "ue_N_frames.csv", "ue_N_report.txt", "peak_N_telemetry.csv"] {
                write(&format!("vk_{}", end.replace('N', &i.to_string())), "");
            }
        }
        // Not ours to delete: logs without a record, other files, and a record that points elsewhere.
        write("vk_ue_20251231_000000_telemetry.csv", "");
        write("run_notes.txt", "my notes");
        write("vk_notes.csv", "");
        std::fs::write(dir.join("vk_x_report.txt"), "").unwrap();
        write("run_20250101_000000.txt", "start x\nlog ue ../vk_x\nlog ue vk_/../../vk_x\nend 0 x\n");
        let going = File::open(logs.join("run_20260102_000000.txt")).unwrap();
        going.lock().unwrap();

        prune(&logs, 5, u64::MAX);
        let left = |i: usize| {
            let logs = ["ue", "peak"].map(|t| logs.join(format!("vk_{t}_{i}_telemetry.csv")).exists());
            assert_eq!(logs[0], logs[1], "a run is deleted as a whole");
            assert_eq!(logs[0], dir.join(format!("logs/run_2026010{i}_000000.txt")).exists());
            logs[0]
        };
        let kept: Vec<usize> = (0..10).filter(|i| left(*i)).collect();
        assert_eq!(kept, [2, 3, 5, 6, 7, 8, 9]);
        for f in ["vk_ue_20251231_000000_telemetry.csv", "run_notes.txt", "vk_notes.csv", "../vk_x_report.txt"] {
            assert!(logs.join(f).exists(), "{f}");
        }
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
