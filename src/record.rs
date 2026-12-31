//! A small file for each run in the folder of the logs. It is written before the GPU gets any load and closed with the result.
//! So a run without an end was cut off, for example by a crash or a restart. The GUI reads these files.
use crate::launcher::Options;
use crate::platform;
use std::fs::{File, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};

/// How many runs are kept, with all their files.
const KEEP_RUNS: usize = 50;

/// The file stays locked as long as this process lives, which tells a run that is still going from one that was cut off.
pub struct Record(File);

impl Record {
    pub fn create(logs: &Path, o: &Options, seconds: f64) -> Result<Record, String> {
        let now = platform::local_time();
        let path = logs.join(format!("run_{}.txt", now.file_stamp()));
        let cannot = |e: &dyn std::fmt::Display| format!("cannot write {}: {e}", path.display());
        let file = OpenOptions::new().write(true).create_new(true).open(&path).map_err(|e| cannot(&e))?;
        file.try_lock().map_err(|e| cannot(&e))?;
        let mut r = Record(file);
        let mut t = format!("start {now}\ntest {}\nseconds {seconds}\n", o.test);
        let more = [
            ("with", (!o.side_load.is_empty()).then(|| o.side_load.join(","))),
            ("part-of", o.part_of.clone()),
            ("debug-layer", o.validate.then(|| "on".into())),
            ("boot", platform::boot_id()),
        ];
        for (key, value) in more {
            if let Some(v) = value {
                t += &format!("{key} {}\n", v.replace(['\r', '\n'], " "));
            }
        }
        r.add(&t).map_err(|e| cannot(&e))?;
        platform::sync_folder(logs);
        prune(logs, KEEP_RUNS);
        Ok(r)
    }
    /// Returns when the disk has stored it.
    fn add(&mut self, text: &str) -> std::io::Result<()> {
        self.0.write_all(text.as_bytes())?;
        self.0.sync_all()
    }
    /// `stem`: start of the names of the log files.
    pub fn log(&mut self, test: &str, stem: &str) {
        let _ = self.add(&format!("log {test} {stem}\n"));
    }
    pub fn end(mut self, code: i32) {
        let _ = self.add(&format!("end {code} {}\n", platform::local_time()));
    }
}

/// run_<date>_<time>.txt
fn is_record(name: &str) -> bool {
    let time = name.strip_prefix("run_").and_then(|n| n.strip_suffix(".txt"));
    time.is_some_and(|t| t.len() == 15 && t.bytes().enumerate().all(|(i, b)| if i == 8 { b == b'_' } else { b.is_ascii_digit() }))
}
/// Deletes the oldest runs and their logs, so that `keep` stay. Only looks at runs that have a record, so logs of older versions
/// and any other files stay. Never deletes a run that is still going, or the last one that was cut off.
fn prune(logs: &Path, keep: usize) {
    let name = |p: &PathBuf| p.file_name().unwrap_or_default().to_string_lossy().into_owned();
    let files = std::fs::read_dir(logs).into_iter().flatten().flatten().map(|e| e.path());
    let mut records: Vec<PathBuf> = files.filter(|p| is_record(&name(p))).collect();
    records.sort_by_key(|p| std::cmp::Reverse(name(p))); // the names contain the time
    let mut cut_off_kept = false;
    for (i, path) in records.iter().enumerate() {
        let Ok(file) = File::open(path) else { continue };
        if file.try_lock_shared().is_err() {
            continue; // still going
        }
        let text = std::fs::read(path).map(|t| String::from_utf8_lossy(&t).into_owned()).unwrap_or_default();
        let cut_off = !text.lines().any(|l| l.starts_with("end "));
        let last_cut_off = cut_off && !cut_off_kept;
        cut_off_kept |= cut_off;
        if i < keep || last_cut_off || !text.starts_with("start ") {
            continue;
        }
        drop(file);
        for stem in text.lines().filter_map(|l| l.strip_prefix("log ")?.split_once(' ')).map(|l| l.1) {
            // Only names this program makes, and only in this folder.
            if stem.starts_with("vk_") && stem.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_') {
                for end in ["_telemetry.csv", "_frames.csv", "_report.txt"] {
                    let _ = std::fs::remove_file(logs.join(format!("{stem}{end}")));
                }
            }
        }
        // Last, so that nothing is left without a record if this is interrupted.
        let _ = std::fs::remove_file(path);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::launcher::Extras;

    #[test]
    fn written_at_once_and_locked_while_running() {
        let dir = std::env::temp_dir().join(format!("clockmaxxer-record-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let o = Options {
            test: "ue".into(),
            seconds: 60.0,
            side_load: vec!["peak".into(), "edge".into()],
            logs: None,
            validate: false,
            inject_fault: false,
            force: false,
            stop_on_stdin: false,
            part_of: Some("round 2\nstep 6".into()),
            extras: Extras::default(),
        };
        let mut r = Record::create(&dir, &o, 60.0).unwrap();
        r.log("ue", "vk_ue_1");
        let path = std::fs::read_dir(&dir).unwrap().next().unwrap().unwrap().path();
        assert!(File::open(&path).unwrap().try_lock_shared().is_err(), "still running");
        if cfg!(unix) {
            // On Windows a locked file cannot be read.
            let t = std::fs::read_to_string(&path).unwrap();
            assert!(t.contains("\ntest ue\nseconds 60\nwith peak,edge\npart-of round 2 step 6\n"), "{t}");
            assert!(t.ends_with("\nlog ue vk_ue_1\n") && !t.contains("\nend "), "{t}");
        }
        r.end(7);
        // Another test may be starting a process, which shares the open files of this one for a moment.
        let free = (0..100).any(|_| {
            std::thread::sleep(std::time::Duration::from_millis(10));
            File::open(&path).unwrap().try_lock_shared().is_ok()
        });
        assert!(free, "the lock is gone with the end");
        assert!(std::fs::read_to_string(&path).unwrap().contains("\nend 7 "));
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

        prune(&logs, 5);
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
