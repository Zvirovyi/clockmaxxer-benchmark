//! Assigns the host's sensor readings to the setting being tested, also while the test thread waits for the GPU.
use crate::host::Host;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

#[derive(Default, Clone)]
pub struct Readings {
    pub clocks: Vec<i32>, // sorted by `finish`
    watt: f64,
    pub watt_max: f64,
}
impl Readings {
    pub fn average(&self) -> f64 {
        self.clocks.iter().map(|c| *c as f64).sum::<f64>() / self.clocks.len().max(1) as f64
    }
    pub fn watt(&self) -> f64 {
        self.watt / self.clocks.len().max(1) as f64
    }
    pub fn max(&self) -> i32 {
        self.clocks.last().copied().unwrap_or(0)
    }
    /// Average of the highest 10% of readings.
    pub fn top(&self) -> f64 {
        let n = (self.clocks.len() / 10).max(1);
        let top = &self.clocks[self.clocks.len().saturating_sub(n)..];
        top.iter().map(|c| *c as f64).sum::<f64>() / n as f64
    }
}

struct Shared {
    current: Option<(usize, f64)>, // setting, and when its readings start to count
    readings: Vec<Readings>,
}
pub struct Meter {
    shared: Arc<Mutex<Shared>>,
    stop: Arc<AtomicBool>,
    thread: thread::JoinHandle<()>,
}
impl Meter {
    pub fn new(h: &'static Host, settings: usize) -> Meter {
        let shared = Arc::new(Mutex::new(Shared { current: None, readings: vec![Readings::default(); settings] }));
        let stop = Arc::new(AtomicBool::new(false));
        let (s, st) = (shared.clone(), stop.clone());
        let thread = thread::spawn(move || {
            while !st.load(Ordering::Acquire) {
                let (clock, watt, now) = (h.last_clock(), h.recent_power(0.05), h.now());
                let mut s = s.lock().unwrap();
                if let Some((i, _)) = s.current.filter(|c| now > c.1 && clock > 0) {
                    let r = &mut s.readings[i];
                    r.clocks.push(clock);
                    r.watt += watt;
                    r.watt_max = r.watt_max.max(watt);
                }
                drop(s);
                thread::sleep(Duration::from_millis(3));
            }
        });
        Meter { shared, stop, thread }
    }
    pub fn start(&self, setting: usize, from: f64) {
        self.shared.lock().unwrap().current = Some((setting, from));
    }
    pub fn pause(&self) {
        self.shared.lock().unwrap().current = None;
    }
    pub fn finish(self) -> Vec<Readings> {
        self.stop.store(true, Ordering::Release);
        let _ = self.thread.join();
        let mut r = std::mem::take(&mut self.shared.lock().unwrap().readings);
        r.iter_mut().for_each(|r| r.clocks.sort_unstable());
        r
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn statistics() {
        let r = Readings { clocks: (1..=20).collect(), watt: 200.0, watt_max: 15.0 };
        assert_eq!((r.average(), r.watt(), r.max(), r.top()), (10.5, 10.0, 20, 19.5));
        assert_eq!(Readings::default().top(), 0.0);
    }
}
