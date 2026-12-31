//! Sensors of NVIDIA cards, from two libraries that come with NVIDIA's driver on Linux and Windows.
//!
//! NVML is documented and gives everything but the voltage. The voltage comes from a call of NVAPI that NVIDIA does not document,
//! though monitoring tools use it, such as LACT, where its layout was looked up. If it is missing or fails, only the voltage is unknown.
use super::Reading;
use libloading::Library;
use std::cell::Cell;
use std::ffi::{CString, c_char, c_int, c_uint, c_void};
use std::time::{Duration, Instant};

#[cfg(windows)]
const NVML: &str = "nvml.dll";
#[cfg(not(windows))]
const NVML: &str = "libnvidia-ml.so.1";
#[cfg(windows)]
const NVAPI: &str = "nvapi64.dll";
#[cfg(not(windows))]
const NVAPI: &str = "libnvidia-api.so.1";

/// How often the values that change slowly are read. Clock, power and voltage are read every time.
const SLOW: Duration = Duration::from_millis(100);

type Device = *mut c_void;
type GetTwo = unsafe extern "C" fn(Device, c_uint, *mut c_uint) -> c_int;
type GetOne = unsafe extern "C" fn(Device, *mut c_uint) -> c_int;
type GetUse = unsafe extern "C" fn(Device, *mut Utilization) -> c_int;
type GetFields = unsafe extern "C" fn(Device, c_int, *mut Field) -> c_int;

const CLOCK_GRAPHICS: c_uint = 0;
const CLOCK_MEMORY: c_uint = 2;
const TEMPERATURE_GPU: c_uint = 0;
const POWER_INSTANT: c_uint = 186;

#[repr(C)]
#[derive(Default)]
struct Utilization {
    gpu: c_uint,
    memory: c_uint,
}
/// nvmlFieldValue_t
#[repr(C)]
#[derive(Default)]
struct Field {
    id: c_uint,
    scope: c_uint,
    timestamp: i64,
    latency: i64,
    kind: c_uint,
    status: c_int,
    value: u64, // a union; which part counts depends on `kind`
}
const KIND_UINT: c_uint = 1;

/// Copies the function out of a library that is never unloaded.
fn function<T: Copy>(lib: &'static Library, name: &str) -> Option<T> {
    unsafe { lib.get::<T>(name.as_bytes()) }.ok().map(|f| *f)
}
/// The driver's libraries stay loaded until the process ends, because unloading them can block after a hang.
fn load(name: &str) -> Option<&'static Library> {
    unsafe { Library::new(name) }.ok().map(|l| &*Box::leak(Box::new(l)))
}

#[derive(Clone, Copy)]
struct Slow {
    read: Instant,
    mem_clock: i32,
    busy: i32,
    hot: i32,
}

pub struct Sensors {
    pub name: String,
    device: Device,
    clock: GetTwo,
    temperature: Option<GetTwo>,
    usage: Option<GetUse>,
    power: Option<GetOne>,
    fields: Option<GetFields>,
    limit: Option<GetOne>,
    voltage: Option<Voltage>,
    slow: Cell<Option<Slow>>,
}
unsafe impl Send for Sensors {} // used by one thread at a time
impl Sensors {
    /// `pci`: address of the GPU under test, as "0000:01:00.0".
    pub fn open(pci: &str) -> Option<Sensors> {
        let lib = load(NVML)?;
        let init: unsafe extern "C" fn() -> c_int = function(lib, "nvmlInit_v2")?;
        let find: unsafe extern "C" fn(*const c_char, *mut Device) -> c_int =
            function(lib, "nvmlDeviceGetHandleByPciBusId_v2")?;
        let address = CString::new(pci).ok()?;
        let mut device = std::ptr::null_mut();
        if unsafe { init() != 0 || find(address.as_ptr(), &mut device) != 0 } {
            return None;
        }
        let voltage = Voltage::open(pci).filter(|v| v.read() > 0);
        Some(Sensors {
            name: format!("NVML {pci}, voltage {}", if voltage.is_some() { "from NVAPI" } else { "unavailable" }),
            device,
            clock: function(lib, "nvmlDeviceGetClockInfo")?,
            temperature: function(lib, "nvmlDeviceGetTemperature"),
            usage: function(lib, "nvmlDeviceGetUtilizationRates"),
            power: function(lib, "nvmlDeviceGetPowerUsage"),
            fields: function(lib, "nvmlDeviceGetFieldValues"),
            limit: function(lib, "nvmlDeviceGetEnforcedPowerLimit"),
            voltage,
            slow: Cell::new(None),
        })
    }
    /// 0 = unknown
    fn two(&self, f: Option<GetTwo>, what: c_uint) -> i32 {
        let mut v = 0;
        f.filter(|f| unsafe { f(self.device, what, &mut v) } == 0).map_or(0, |_| v as i32)
    }
    /// In watts. 0 = unknown
    fn one(&self, f: Option<GetOne>) -> i32 {
        let mut v = 0;
        f.filter(|f| unsafe { f(self.device, &mut v) } == 0).map_or(0, |_| watts(v))
    }
    /// The present power. Older drivers only have the other call, which is an average over a second on many cards.
    fn watt(&self) -> i32 {
        let mut v = Field { id: POWER_INSTANT, ..Default::default() };
        let ok = self.fields.is_some_and(|f| unsafe { f(self.device, 1, &mut v) } == 0);
        if ok && v.status == 0 && v.kind == KIND_UINT && v.value as u32 > 0 {
            return watts(v.value as u32);
        }
        self.one(self.power)
    }
    fn slow(&self) -> Slow {
        if let Some(s) = self.slow.get().filter(|s| s.read.elapsed() < SLOW) {
            return s;
        }
        let mut u = Utilization::default();
        let known = self.usage.is_some_and(|f| unsafe { f(self.device, &mut u) } == 0);
        let s = Slow {
            read: Instant::now(),
            mem_clock: self.two(Some(self.clock), CLOCK_MEMORY),
            busy: if known { u.gpu as i32 } else { 0 },
            hot: self.two(self.temperature, TEMPERATURE_GPU),
        };
        self.slow.set(Some(s));
        s
    }
    /// `hot` is the temperature of the GPU, not its hotspot, which NVML does not have.
    pub fn read(&self) -> Option<Reading> {
        let clock = self.two(Some(self.clock), CLOCK_GRAPHICS);
        if clock <= 0 {
            return None;
        }
        let s = self.slow();
        Some(Reading {
            clock,
            mem_clock: s.mem_clock,
            busy: s.busy,
            millivolt: self.voltage.as_ref().map_or(0, |v| v.read()),
            watt: self.watt(),
            hot: s.hot,
        })
    }
    /// The power limit in force, in watts.
    pub fn power_limit(&self) -> Option<i32> {
        Some(self.one(self.limit)).filter(|w| *w > 0)
    }
}
fn watts(milliwatt: u32) -> i32 {
    (milliwatt / 1000) as i32
}

// ---- voltage ------------------------------------------------------------------------------------

type QueryInterface = unsafe extern "C" fn(u32) -> *const c_void;
type GetRails = unsafe extern "C" fn(Device, *mut Rails) -> c_int;

const INITIALIZE: u32 = 0x0150_e828;
const ENUM_PHYSICAL_GPUS: u32 = 0xe5ac_921f;
const GET_BUS_ID: u32 = 0x1be0_b8e5;
const CLIENT_VOLT_RAILS_GET_STATUS: u32 = 0x465f_9bcf; // not documented
const MOST_GPUS: usize = 64;

#[repr(C)]
struct Rails {
    version: u32,
    reserved: [u32; 8],
    rail: u32,
    microvolt: u32,
    reserved_too: [u32; 8],
}
impl Rails {
    /// The size and the version of the structure
    const VERSION: u32 = size_of::<Rails>() as u32 | 1 << 16;
}

struct Voltage {
    gpu: Device,
    get: GetRails,
}
impl Voltage {
    fn open(pci: &str) -> Option<Voltage> {
        let bus = bus(pci)?;
        let query: QueryInterface = function(load(NVAPI)?, "nvapi_QueryInterface")?;
        let find = |id| Some(unsafe { query(id) }).filter(|p| !p.is_null());
        unsafe {
            let init: unsafe extern "C" fn() -> c_int = std::mem::transmute(find(INITIALIZE)?);
            let list: unsafe extern "C" fn(*mut Device, *mut u32) -> c_int =
                std::mem::transmute(find(ENUM_PHYSICAL_GPUS)?);
            let bus_of: GetOne = std::mem::transmute(find(GET_BUS_ID)?);
            let get: GetRails = std::mem::transmute(find(CLIENT_VOLT_RAILS_GET_STATUS)?);
            let (mut gpus, mut n) = ([std::ptr::null_mut(); MOST_GPUS], 0);
            if init() != 0 || list(gpus.as_mut_ptr(), &mut n) != 0 {
                return None;
            }
            let on_bus = |g: &Device| {
                let mut b = 0;
                bus_of(*g, &mut b) == 0 && b == bus
            };
            let gpu = gpus.into_iter().take(n as usize).find(on_bus)?;
            Some(Voltage { gpu, get })
        }
    }
    /// In mV. 0 = unknown
    fn read(&self) -> i32 {
        let mut r = Rails { version: Rails::VERSION, reserved: [0; 8], rail: 0, microvolt: 0, reserved_too: [0; 8] };
        let ok = unsafe { (self.get)(self.gpu, &mut r) } == 0;
        // Anything else would mean that the structure has changed.
        if ok && (100_000..2_000_000).contains(&r.microvolt) { (r.microvolt / 1000) as i32 } else { 0 }
    }
}
/// The bus in "0000:01:00.0"
fn bus(pci: &str) -> Option<u32> {
    u32::from_str_radix(pci.split(':').nth(1)?, 16).ok()
}

// ---- errors in the kernel log -------------------------------------------------------------------

/// Whether a line of the Linux kernel log is an error of NVIDIA's driver that a failing GPU causes. The driver numbers its errors
/// ("Xid"). Left out are those that also come up in normal use, such as 45, which it logs when a program is ended by force.
#[cfg_attr(windows, allow(dead_code))]
pub fn is_hang(line: &str) -> bool {
    if !line.contains("NVRM:") {
        return false;
    }
    line.contains("fallen off the bus") || xid(line).is_some_and(|n| FAILURES.contains(&n))
}
/// From "NVRM: Xid (PCI:0000:01:00): 109, pid=..."
fn xid(line: &str) -> Option<u32> {
    let rest = line.split_once("Xid (")?.1.split_once("): ")?.1;
    rest[..rest.find(|c: char| !c.is_ascii_digit()).unwrap_or(rest.len())].parse().ok()
}
#[rustfmt::skip]
const FAILURES: [u32; 34] = [
    8, 43, 46, 109, 158,        // the GPU stopped, or did not switch to other work in time
    13, 44, 69,                 // graphics engine
    31, 32,                     // memory access, damaged commands
    38, 59, 61, 62, 119, 120,   // the controllers inside the GPU
    39, 40, 41, 70, 71, 72, 75, 76, 77, 85, // copy engines
    48, 58, 94, 95, 140, 171, 172, // memory errors that could not be corrected
    79,                         // gone from the bus
];

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hang_lines() {
        for l in [
            "kernel: NVRM: Xid (PCI:0000:01:00): 109, pid=4242, name=clockmaxxer, Ch 00000016, errorString CTX SWITCH TIMEOUT",
            "kernel: NVRM: Xid (PCI:0000:01:00): 79, pid='<unknown>', name=<unknown>, GPU has fallen off the bus.",
            "kernel: NVRM: GPU 0000:01:00.0: GPU has fallen off the bus.",
            "kernel: NVRM: Xid (PCI:0000:01:00): 8",
        ] {
            assert!(is_hang(l), "{l}");
        }
        for l in [
            "kernel: NVRM: Xid (PCI:0000:01:00): 45, pid=4242, name=clockmaxxer, Ch 00000016",
            "kernel: NVRM: loading NVIDIA UNIX Open Kernel Module for x86_64  580.95.05",
            "kernel: usb 1-2: Xid (PCI:0000:01:00): 79",
        ] {
            assert!(!is_hang(l), "{l}");
        }
    }
    #[test]
    fn structures_have_the_size_the_driver_expects() {
        assert_eq!(size_of::<Field>(), 40);
        assert_eq!(Rails::VERSION, 0x1004c);
        assert_eq!(std::mem::offset_of!(Rails, microvolt), 40);
    }
    #[test]
    fn bus_of_an_address() {
        assert_eq!(bus("0000:0a:00.0"), Some(10));
        assert_eq!(bus("card"), None);
    }
}
