use super::{GAMES, Hangs, Input, LocalTime, Reading};
use crate::error::{At, Result};
use ash::{khr, vk};
use std::ffi::{CStr, c_char, c_int, c_void};
use std::process::{Command, ExitStatus};
use std::time::{Duration, SystemTime};
use windows_sys::Win32::Foundation::{CloseHandle, FILETIME, HANDLE, INVALID_HANDLE_VALUE, WAIT_TIMEOUT};
use windows_sys::Win32::Media::timeBeginPeriod;
use windows_sys::Win32::Storage::FileSystem::FileTimeToLocalFileTime;
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress, LoadLibraryW};
use windows_sys::Win32::System::SystemInformation::{GetLocalTime, GlobalMemoryStatusEx, MEMORYSTATUSEX};
use windows_sys::Win32::System::Threading::{
    GetProcessTimes, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE, WaitForSingleObject,
};
use windows_sys::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DispatchMessageW, GetSystemMetrics, MSG, PM_REMOVE, PeekMessageW, SM_CXSCREEN, SM_CYSCREEN,
    SC_CLOSE, SW_SHOW, SetForegroundWindow, SetProcessDPIAware, ShowWindow, WM_CLOSE, WM_KEYDOWN, WM_SYSCOMMAND,
    WM_SYSKEYDOWN, WS_POPUP, WS_VISIBLE,
};

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain([0]).collect()
}
fn from_wide(s: &[u16]) -> String {
    String::from_utf16_lossy(&s[..s.iter().position(|c| *c == 0).unwrap_or(s.len())])
}

// ---- window -------------------------------------------------------------------------------------

/// Borderless window on the main monitor.
pub struct Window {
    hwnd: isize, // as numbers, so that the window can be shared with the other threads of a test
    module: isize,
    size: (u32, u32),
}
impl Window {
    pub fn surface_extension(&self) -> &'static CStr {
        khr::win32_surface::NAME
    }
    pub fn system(&self) -> &'static str {
        "Win32"
    }
    /// In pixels.
    pub fn size(&self) -> (u32, u32) {
        self.size
    }
    /// `size` = None covers the whole main monitor.
    pub fn open(title: &str, size: Option<(u32, u32)>) -> Result<Window> {
        unsafe {
            SetProcessDPIAware();
            let (w, h) =
                size.unwrap_or_else(|| (GetSystemMetrics(SM_CXSCREEN) as u32, GetSystemMetrics(SM_CYSCREEN) as u32));
            let module = GetModuleHandleW(std::ptr::null());
            let (class, title) = (wide("STATIC"), wide(title));
            let null = std::ptr::null_mut();
            let hwnd = CreateWindowExW(
                0,
                class.as_ptr(),
                title.as_ptr(),
                WS_POPUP | WS_VISIBLE,
                0,
                0,
                w as i32,
                h as i32,
                null,
                null,
                module,
                null,
            );
            if hwnd.is_null() {
                return Err("CreateWindowEx failed".into());
            }
            // With the keyboard, so that Esc works in it. Windows may refuse that; then Esc works in the GUI.
            ShowWindow(hwnd, SW_SHOW);
            SetForegroundWindow(hwnd);
            Ok(Window { hwnd: hwnd as isize, module: module as isize, size: (w, h) })
        }
    }
    pub fn create_surface(&self, entry: &ash::Entry, instance: &ash::Instance) -> Result<vk::SurfaceKHR> {
        let info = vk::Win32SurfaceCreateInfoKHR::default().hinstance(self.module).hwnd(self.hwnd);
        unsafe { khr::win32_surface::Instance::new(entry, instance).create_win32_surface(&info, None) }
            .at("vkCreateWin32SurfaceKHR")
    }
    /// Call regularly from the thread that created the window.
    pub fn pump(&self) -> Input {
        const ESCAPE: usize = 0x1b;
        const F4: usize = 0x73;
        let mut input = Input::Nothing;
        unsafe {
            let mut m: MSG = std::mem::zeroed();
            while PeekMessageW(&mut m, self.hwnd as _, 0, 0, PM_REMOVE) != 0 {
                match (m.message, m.wParam) {
                    (WM_KEYDOWN, ESCAPE) => input = Input::Escape,
                    // Not passed on: Windows would destroy the window while the GPU still draws to it.
                    (WM_SYSKEYDOWN, F4) | (WM_CLOSE, _) => input = Input::Closed,
                    (WM_SYSCOMMAND, w) if w & 0xfff0 == SC_CLOSE as usize => input = Input::Closed,
                    _ => {
                        DispatchMessageW(&m);
                    }
                }
            }
        }
        input
    }
}

// ---- sensors: AMD's atiadlxx.dll, installed with the driver ---------------------------------------

type AdlContext = *mut c_void;
type AdlMalloc = unsafe extern "C" fn(c_int) -> *mut c_void;
type AdlCreate = unsafe extern "C" fn(AdlMalloc, c_int, *mut AdlContext) -> c_int;
type AdlCount = unsafe extern "C" fn(AdlContext, *mut c_int) -> c_int;
type AdlAdapters = unsafe extern "C" fn(AdlContext, *mut AdapterInfo, c_int) -> c_int;
type AdlQuery = unsafe extern "C" fn(AdlContext, c_int, *mut PmLog) -> c_int;

#[repr(C)]
#[derive(Clone, Copy)]
struct AdapterInfo {
    size: c_int,
    index: c_int,
    udid: [c_char; 256],
    bus: c_int,
    device: c_int,
    function: c_int,
    vendor: c_int,
    name: [c_char; 256],
    display: [c_char; 256],
    present: c_int,
    exist: c_int,
    driver: [c_char; 256],
    driver_ext: [c_char; 256],
    pnp: [c_char; 256],
    os_display: c_int,
}
#[repr(C)]
struct PmLog {
    size: c_int,
    sensors: [[c_int; 2]; 256], // supported, value
}
/// ADL frees nothing it asked for here; the process is short-lived.
unsafe extern "C" fn adl_malloc(n: c_int) -> *mut c_void {
    Box::leak(vec![0u64; (n.max(0) as usize).div_ceil(8)].into_boxed_slice()).as_mut_ptr().cast()
}

pub struct Sensors {
    pub name: String,
    context: AdlContext,
    adapter: c_int,
    query: AdlQuery,
}
unsafe impl Send for Sensors {} // used by one thread at a time
impl Sensors {
    /// `pci`: address of the GPU under test, as "0000:03:00.0".
    pub fn open(pci: Option<&str>) -> Option<Sensors> {
        let bus = pci.and_then(|p| c_int::from_str_radix(p.split(':').nth(1)?, 16).ok());
        unsafe {
            let lib = LoadLibraryW(wide("atiadlxx.dll").as_ptr());
            if lib.is_null() {
                return None;
            }
            let f = |name: &CStr| GetProcAddress(lib, name.as_ptr().cast());
            let create: AdlCreate = std::mem::transmute(f(c"ADL2_Main_Control_Create")?);
            let count: AdlCount = std::mem::transmute(f(c"ADL2_Adapter_NumberOfAdapters_Get")?);
            let adapters: AdlAdapters = std::mem::transmute(f(c"ADL2_Adapter_AdapterInfo_Get")?);
            let query: AdlQuery = std::mem::transmute(f(c"ADL2_New_QueryPMLogData_Get")?);
            let mut context = std::ptr::null_mut();
            if create(adl_malloc, 1, &mut context) != 0 || context.is_null() {
                return None;
            }
            let mut n = 0;
            if count(context, &mut n) != 0 || n <= 0 {
                return None;
            }
            let mut list = vec![std::mem::zeroed::<AdapterInfo>(); n as usize];
            if adapters(context, list.as_mut_ptr(), n * size_of::<AdapterInfo>() as c_int) != 0 {
                return None;
            }
            let present = |a: &&AdapterInfo| a.present != 0 && a.name[0] != 0;
            let a = list
                .iter()
                .filter(present)
                .find(|a| bus == Some(a.bus))
                .or_else(|| list.iter().find(present))?;
            let name = CStr::from_ptr(a.name.as_ptr()).to_string_lossy().into_owned();
            Some(Sensors { name, context, adapter: a.index, query })
        }
    }
    pub fn read(&self) -> Option<Reading> {
        let mut log = PmLog { size: 0, sensors: [[0; 2]; 256] };
        if unsafe { (self.query)(self.context, self.adapter, &mut log) } != 0 {
            return None;
        }
        let v = |i: usize| if log.sensors[i][0] != 0 { log.sensors[i][1] } else { 0 };
        let board = v(73);
        Some(Reading {
            clock: v(1),
            mem_clock: v(2),
            busy: v(19),
            millivolt: v(21),
            watt: if board > 0 { board } else { v(23) },
            hot: v(27),
        })
    }
}

// ---- processes ----------------------------------------------------------------------------------

/// Identifies a process even if its ID is used again.
#[derive(Clone, Copy, PartialEq, Debug)]
pub struct Process {
    pub pid: u32,
    /// As in .NET (100 ns since year 1, local time), because the DirectX 12 launcher shares the lock file.
    pub start: u64,
}
fn with_process<T>(pid: u32, f: impl FnOnce(HANDLE) -> Option<T>) -> Option<T> {
    unsafe {
        let p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE, 0, pid);
        if p.is_null() {
            return None;
        }
        // The handle of a finished process stays valid while someone else holds one.
        let r = if WaitForSingleObject(p, 0) == WAIT_TIMEOUT { f(p) } else { None };
        CloseHandle(p);
        r
    }
}
impl Process {
    pub fn find(pid: u32) -> Option<Process> {
        with_process(pid, |p| unsafe {
            let mut t: [FILETIME; 5] = std::mem::zeroed();
            let [created, exited, kernel, user, local] = &mut t;
            if GetProcessTimes(p, created, exited, kernel, user) == 0 || FileTimeToLocalFileTime(created, local) == 0 {
                return None;
            }
            let ticks = (local.dwHighDateTime as u64) << 32 | local.dwLowDateTime as u64;
            Some(Process { pid, start: ticks + 504_911_232_000_000_000 })
        })
    }
    pub fn exited(&self) -> bool {
        Process::find(self.pid) != Some(*self)
    }
}

/// Running games, by name.
pub fn running_games() -> Vec<String> {
    let mut found = Vec::new();
    unsafe {
        let list = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if list == INVALID_HANDLE_VALUE {
            return found;
        }
        let mut e: PROCESSENTRY32W = std::mem::zeroed();
        e.dwSize = size_of::<PROCESSENTRY32W>() as u32;
        let mut more = Process32FirstW(list, &mut e);
        while more != 0 {
            let name = from_wide(&e.szExeFile);
            if GAMES.iter().any(|g| name.to_lowercase().starts_with(&g.to_lowercase())) {
                found.push(name);
            }
            more = Process32NextW(list, &mut e);
        }
        CloseHandle(list);
    }
    found.sort();
    found.dedup();
    found
}

pub fn exit_reason(s: ExitStatus) -> String {
    format!("ended with {s}")
}

// ---- system -------------------------------------------------------------------------------------

fn powershell(script: &str) -> std::io::Result<String> {
    let o = Command::new("powershell").args(["-NoProfile", "-NonInteractive", "-Command", script]).output()?;
    Ok(String::from_utf8_lossy(&o.stdout).into_owned())
}

/// From Windows Error Reporting. It logs old reports again, so the time in the dump name counts, not the event time.
pub fn hangs_since(since: SystemTime) -> Hangs {
    let ago = since.elapsed().unwrap_or(Duration::ZERO).as_secs();
    let script = format!(
        r#"$since = (Get-Date).AddSeconds(-{ago})
Get-WinEvent -FilterHashtable @{{ LogName = 'Application'; ProviderName = 'Windows Error Reporting'; StartTime = $since }} -ErrorAction SilentlyContinue |
    ForEach-Object {{ $m = [regex]::Match($_.Message, 'WATCHDOG-(\d{{8}}-\d{{4}})[^\\\s]*\.dmp'); if ($m.Success) {{
        $code = [regex]::Match($_.Message, 'P1:\s*(\S+)').Groups[1].Value
        $at = [datetime]::ParseExact($m.Groups[1].Value, 'yyyyMMdd-HHmm', [Globalization.CultureInfo]::InvariantCulture)
        if ($at -ge $since.AddMinutes(-1)) {{ "{{0:yyyy-MM-dd HH:mm}}  code {{1}}  {{2}}" -f $at, $code, $m.Value }} }} }} |
    Sort-Object -Unique"#
    );
    match powershell(&script) {
        Ok(o) => Hangs::Known(o.lines().map(str::trim).filter(|l| !l.is_empty()).map(String::from).collect()),
        Err(e) => Hangs::Unknown(format!("PowerShell did not start: {e}")),
    }
}

pub fn system_info() -> String {
    let script = r#"$h = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\GraphicsDrivers').HwSchMode
$d = (Get-CimInstance Win32_VideoController | Where-Object Name -match 'Radeon RX').DriverVersion
"Driver $d | HwSchMode $h (2 = HAGS on; registry value, applies after a reboot)""#;
    powershell(script).map(|s| s.trim().to_string()).unwrap_or_else(|_| "Windows".into())
}

pub fn local_time() -> LocalTime {
    let t = unsafe {
        let mut t = std::mem::zeroed();
        GetLocalTime(&mut t);
        t
    };
    LocalTime {
        year: t.wYear.into(),
        month: t.wMonth.into(),
        day: t.wDay.into(),
        hour: t.wHour.into(),
        minute: t.wMinute.into(),
        second: t.wSecond.into(),
    }
}

/// Not known here.
pub fn boot_id() -> Option<String> {
    None
}

/// Windows stores the names of new files with the files.
pub fn sync_folder(_: &std::path::Path) {}

/// System memory that programs can still use.
pub fn free_ram() -> Option<u64> {
    unsafe {
        let mut m: MEMORYSTATUSEX = std::mem::zeroed();
        m.dwLength = size_of::<MEMORYSTATUSEX>() as u32;
        (GlobalMemoryStatusEx(&mut m) != 0).then_some(m.ullAvailPhys)
    }
}

/// 1 ms sleeps instead of up to 16 ms. Ends with the process.
pub fn precise_sleep() {
    unsafe { timeBeginPeriod(1) };
}
