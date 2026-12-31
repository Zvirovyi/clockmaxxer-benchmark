//! Everything that differs between operating systems: the window, sensors, processes and the system's record of GPU hangs.
#[cfg(target_os = "linux")]
mod linux;
#[cfg(target_os = "linux")]
pub use linux::*;
#[cfg(windows)]
mod windows;
#[cfg(windows)]
pub use windows::*;

/// What the user did to the window since the last look.
#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Input {
    Nothing,
    Escape,
    Closed,
    /// The connection to the desktop is gone.
    Lost,
}

#[derive(Clone, Copy, Default, Debug)]
pub struct Reading {
    pub clock: i32,     // MHz
    pub mem_clock: i32, // MHz
    pub busy: i32,      // %
    pub millivolt: i32,
    pub watt: i32,
    pub hot: i32, // hotspot, degrees C
}

/// Local wall-clock time.
#[derive(Clone, Copy)]
pub struct LocalTime {
    pub year: i32,
    pub month: i32,
    pub day: i32,
    pub hour: i32,
    pub minute: i32,
    pub second: i32,
}
impl LocalTime {
    pub fn file_stamp(&self) -> String {
        let t = self;
        format!("{:04}{:02}{:02}_{:02}{:02}{:02}", t.year, t.month, t.day, t.hour, t.minute, t.second)
    }
}
impl std::fmt::Display for LocalTime {
    fn fmt(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
        let t = self;
        write!(f, "{:04}-{:02}-{:02} {:02}:{:02}:{:02}", t.year, t.month, t.day, t.hour, t.minute, t.second)
    }
}

/// Hangs the system recorded, or why that cannot be known.
pub enum Hangs {
    Known(Vec<String>),
    Unknown(String),
}

/// Games the launcher does not want to disturb. Compared with the start of the program name.
pub const GAMES: [&str; 3] = ["RainbowSix", "Stalker2", "SB-Win64"];
