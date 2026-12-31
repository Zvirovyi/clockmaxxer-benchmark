mod wayland;
mod x11;

use super::{GAMES, Hangs, Input, LocalTime, Reading, nvidia};
use crate::error::Result;
use ash::{khr, vk};
use std::ffi::CStr;
use std::fs;
use std::os::unix::process::ExitStatusExt;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitStatus};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

// ---- window -------------------------------------------------------------------------------------

/// Native Wayland if there is such a desktop, otherwise X11. CLOCKMAXXER_WINDOW=wayland or x11 decides it by hand.
pub enum Window {
    Wayland(wayland::Window),
    X11(x11::Window),
}
impl Window {
    /// `size` = None covers a whole monitor.
    pub fn open(title: &str, size: Option<(u32, u32)>) -> Result<Window> {
        let set = |name| std::env::var(name).ok().filter(|v| !v.is_empty());
        let wayland = || wayland::Window::open(title, size).map(Window::Wayland);
        let x11 = || x11::Window::open(title, size).map(Window::X11);
        match set("CLOCKMAXXER_WINDOW").as_deref() {
            Some("wayland") => wayland(),
            Some("x11") => x11(),
            Some(other) => Err(format!("CLOCKMAXXER_WINDOW is {other:?}; use wayland or x11").into()),
            None if set("WAYLAND_DISPLAY").is_some() || set("WAYLAND_SOCKET").is_some() => wayland().or_else(|e| {
                println!("No native Wayland window ({e}); trying X11");
                x11()
            }),
            None => x11(),
        }
    }
    pub fn surface_extension(&self) -> &'static CStr {
        match self {
            Window::Wayland(_) => khr::wayland_surface::NAME,
            Window::X11(_) => khr::xcb_surface::NAME,
        }
    }
    pub fn system(&self) -> &'static str {
        match self {
            Window::Wayland(_) => "Wayland",
            Window::X11(_) => "X11",
        }
    }
    /// In pixels.
    pub fn size(&self) -> (u32, u32) {
        match self {
            Window::Wayland(w) => w.size,
            Window::X11(w) => w.size,
        }
    }
    pub fn create_surface(&self, entry: &ash::Entry, instance: &ash::Instance) -> Result<vk::SurfaceKHR> {
        match self {
            Window::Wayland(w) => w.create_surface(entry, instance),
            Window::X11(w) => w.create_surface(entry, instance),
        }
    }
    /// Call regularly.
    pub fn pump(&self) -> Input {
        match self {
            Window::Wayland(w) => w.pump(),
            Window::X11(w) => w.pump(),
        }
    }
}

// ---- sensors ------------------------------------------------------------------------------------

/// AMD: files of the amdgpu driver under /sys.
pub struct AmdSensors {
    pub name: String,
    clock: Option<PathBuf>,
    mem_clock: Option<PathBuf>,
    millivolt: Option<PathBuf>,
    watt: Option<PathBuf>,
    hot: Option<PathBuf>,
    busy: PathBuf,
}
fn text(p: &Path) -> Option<String> {
    Some(fs::read_to_string(p).ok()?.trim().to_string())
}
impl AmdSensors {
    /// `pci`: address of the GPU under test. Without it, the card with the most video memory is used.
    pub fn open(pci: Option<&str>) -> Option<AmdSensors> {
        let dev = match pci {
            Some(p) => Path::new("/sys/bus/pci/devices").join(p),
            None => fs::read_dir("/sys/class/drm")
                .ok()?
                .flatten()
                .map(|e| e.path().join("device"))
                .filter_map(|d| Some((text(&d.join("mem_info_vram_total"))?.parse::<u64>().ok()?, d)))
                .max()?
                .1,
        };
        Self::at(&dev)
    }
    fn at(dev: &Path) -> Option<AmdSensors> {
        let hw = fs::read_dir(dev.join("hwmon")).ok()?.flatten().map(|e| e.path()).next()?;
        if text(&hw.join("name"))? != "amdgpu" {
            return None;
        }
        // The numbering is not fixed, the labels are.
        let input = |kind: &str, label: &str, suffixes: &[&str]| {
            (0..10)
                .filter(|i| text(&hw.join(format!("{kind}{i}_label"))).as_deref() == Some(label))
                .flat_map(|i| suffixes.iter().map(move |s| format!("{kind}{i}_{s}")))
                .map(|f| hw.join(f))
                .find(|p| text(p).is_some())
        };
        Some(AmdSensors {
            name: format!("amdgpu {}", dev.display()),
            clock: input("freq", "sclk", &["input"]),
            mem_clock: input("freq", "mclk", &["input"]),
            millivolt: input("in", "vddgfx", &["input"]),
            watt: input("power", "PPT", &["average", "input"]),
            hot: input("temp", "junction", &["input"]).or_else(|| input("temp", "edge", &["input"])),
            busy: dev.join("gpu_busy_percent"),
        })
    }
    pub fn read(&self) -> Option<Reading> {
        let number = |p: &Option<PathBuf>, div: i64| {
            p.as_deref().and_then(text).and_then(|t| t.parse::<i64>().ok()).map_or(0, |v| (v / div) as i32)
        };
        let r = Reading {
            clock: number(&self.clock, 1_000_000),
            mem_clock: number(&self.mem_clock, 1_000_000),
            busy: text(&self.busy).and_then(|t| t.parse().ok()).unwrap_or(0),
            millivolt: number(&self.millivolt, 1),
            watt: number(&self.watt, 1_000_000),
            hot: number(&self.hot, 1000),
        };
        (r.clock > 0).then_some(r)
    }
}

// ---- processes ----------------------------------------------------------------------------------

/// State and start time of a process, from /proc/<pid>/stat.
fn stat(pid: u32) -> Option<(char, u64)> {
    parse_stat(&fs::read_to_string(format!("/proc/{pid}/stat")).ok()?)
}
fn parse_stat(s: &str) -> Option<(char, u64)> {
    // The program name is in brackets and may itself contain spaces and brackets.
    let mut f = s[s.rfind(')')? + 1..].split_whitespace();
    Some((f.next()?.chars().next()?, f.nth(18)?.parse().ok()?))
}

/// Identifies a process even if its ID is used again.
#[derive(Clone, Copy, PartialEq, Debug)]
pub struct Process {
    pub pid: u32,
    pub start: u64,
}
impl Process {
    pub fn find(pid: u32) -> Option<Process> {
        stat(pid).filter(|s| s.0 != 'Z').map(|s| Process { pid, start: s.1 })
    }
    pub fn exited(&self) -> bool {
        Process::find(self.pid) != Some(*self)
    }
}

/// Running games, by name. Under Proton the program name is a Windows path.
pub fn running_games() -> Vec<String> {
    let mut found: Vec<String> = fs::read_dir("/proc")
        .into_iter()
        .flatten()
        .flatten()
        .filter(|e| e.file_name().to_string_lossy().bytes().all(|b| b.is_ascii_digit()))
        .filter_map(|e| fs::read(e.path().join("cmdline")).ok())
        .filter_map(|c| {
            let program = String::from_utf8_lossy(c.split(|b| *b == 0).next()?).into_owned();
            let name = program.rsplit(['/', '\\']).next()?.to_string();
            GAMES.iter().any(|g| name.to_lowercase().starts_with(&g.to_lowercase())).then_some(name)
        })
        .collect();
    found.sort();
    found.dedup();
    found
}

pub fn exit_reason(s: ExitStatus) -> String {
    match s.signal() {
        Some(n) => format!("killed by signal {n}"),
        None => "ended without an exit code".into(),
    }
}

// ---- system -------------------------------------------------------------------------------------

/// AMD
fn is_hang(line: &str) -> bool {
    let l = line.to_lowercase();
    let ring_timeout = l.find("ring ").is_some_and(|i| l[i..].contains(" timeout"));
    l.contains("amdgpu") && (ring_timeout || ["gpu reset", "ring reset", "device lost", "wedged"].iter().any(|w| l.contains(w)))
}

/// From the kernel log. Reading it may need membership in the systemd-journal, wheel or adm group.
pub fn hangs_since(since: SystemTime) -> Hangs {
    let at = since.duration_since(UNIX_EPOCH).unwrap_or(Duration::ZERO).as_secs();
    let journal = |args: &[&str]| {
        let o = Command::new("journalctl").args(["-k", "-q", "--no-pager", "-o", "short-iso"]).args(args).output();
        o.map(|o| String::from_utf8_lossy(&o.stdout).into_owned())
    };
    match journal(&["-n", "1"]) {
        Err(e) => return Hangs::Unknown(format!("journalctl did not start: {e}")),
        // Without the right to read it, journalctl shows an empty log.
        Ok(o) if o.trim().is_empty() => {
            return Hangs::Unknown("no access to the kernel log; join the systemd-journal group or check it as root".into());
        }
        Ok(_) => {}
    }
    match journal(&["--since", &format!("@{at}")]) {
        Ok(o) => Hangs::Known(o.lines().filter(|l| is_hang(l) || nvidia::is_hang(l)).map(String::from).collect()),
        Err(e) => Hangs::Unknown(e.to_string()),
    }
}

pub fn system_info() -> String {
    format!("Linux {}", text(Path::new("/proc/sys/kernel/osrelease")).unwrap_or_default())
}

pub fn local_time() -> LocalTime {
    let mut t: libc::tm = unsafe { std::mem::zeroed() };
    unsafe { libc::localtime_r(&libc::time(std::ptr::null_mut()), &mut t) };
    LocalTime {
        year: t.tm_year + 1900,
        month: t.tm_mon + 1,
        day: t.tm_mday,
        hour: t.tm_hour,
        minute: t.tm_min,
        second: t.tm_sec,
    }
}

/// Different after every start of the system.
pub fn boot_id() -> Option<String> {
    text(Path::new("/proc/sys/kernel/random/boot_id"))
}

/// Makes the disk store the names of new files.
pub fn sync_folder(folder: &Path) {
    let _ = fs::File::open(folder).and_then(|f| f.sync_all());
}

/// System memory that programs can still use.
pub fn free_ram() -> Option<u64> {
    let info = fs::read_to_string("/proc/meminfo").ok()?;
    let line = info.lines().find_map(|l| l.strip_prefix("MemAvailable:"))?;
    Some(line.trim().strip_suffix("kB")?.trim().parse::<u64>().ok()? * 1024)
}

/// Linux sleeps precisely by default.
pub fn precise_sleep() {}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hang_lines() {
        for l in [
            "kernel: amdgpu 0000:03:00.0: amdgpu: ring gfx_0.0.0 timeout, signaled seq=1, emitted seq=3",
            "kernel: amdgpu 0000:03:00.0: amdgpu: GPU reset begin!",
            "kernel: amdgpu 0000:03:00.0: [drm] device wedged, but recovered through reset",
            "kernel: amdgpu 0000:03:00.0: amdgpu: Starting comp_1.0.0 ring reset",
        ] {
            assert!(is_hang(l), "{l}");
        }
        for l in [
            "kernel: amdgpu 0000:03:00.0: program CP_MES_CNTL : 0x4000000",
            "kernel: amdgpu 0000:03:00.0: amdgpu: ring gfx_0.0.0 uses VM inv eng 0 on hub 0",
            "kernel: usb 1-2: device descriptor read timeout, GPU reset",
        ] {
            assert!(!is_hang(l), "{l}");
        }
    }
    #[test]
    fn process_stat_with_brackets_in_the_name() {
        let s = "42 (a) b (c)) S 1 42 42 0 -1 4194304 1 0 0 0 0 0 0 0 20 0 1 0 98765 0 0";
        assert_eq!(parse_stat(s), Some(('S', 98765)));
    }
    #[test]
    fn this_process_is_alive() {
        let p = Process::find(std::process::id()).unwrap();
        assert!(!p.exited());
        assert!(Process { start: p.start + 1, ..p }.exited(), "a reused ID is another process");
    }
    #[test]
    fn memory_is_known() {
        assert!(free_ram().unwrap() > 1 << 20);
    }
    #[test]
    fn sensors_by_label() {
        let dev = std::env::temp_dir().join(format!("clockmaxxer-sensors-{}", std::process::id()));
        let hw = dev.join("hwmon/hwmon7");
        fs::create_dir_all(&hw).unwrap();
        for (f, v) in [
            ("name", "amdgpu"),
            ("freq1_label", "mclk"),
            ("freq1_input", "772000000"),
            ("freq2_label", "sclk"),
            ("freq2_input", "3331000000"),
            ("in0_label", "vddgfx"),
            ("in0_input", "1180"),
            ("power1_label", "PPT"),
            ("power1_input", "317000000"),
            ("temp2_label", "junction"),
            ("temp2_input", "88000"),
        ] {
            fs::write(hw.join(f), format!("{v}\n")).unwrap();
        }
        fs::write(dev.join("gpu_busy_percent"), "99\n").unwrap();
        let r = AmdSensors::at(&dev).unwrap().read().unwrap();
        fs::remove_dir_all(&dev).unwrap();
        assert_eq!((r.clock, r.mem_clock, r.millivolt, r.watt, r.hot, r.busy), (3331, 772, 1180, 317, 88, 99));
    }
}
