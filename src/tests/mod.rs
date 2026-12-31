//! The tests and how each one is shown.
mod clockhunt;
mod clockmax;
mod dutyhunt;
mod framegen;
mod peakclock;
mod quickgame;
mod raster;
mod siege;
mod ue;
mod vram;

use crate::host::{TestFn, View};

pub struct Test {
    pub name: &'static str,
    pub view: View,
    pub run: TestFn,
    pub about: &'static str,
}
const fn test(name: &'static str, view: View, run: TestFn, about: &'static str) -> Test {
    Test { name, view, run, about }
}

#[rustfmt::skip]
pub const TESTS: &[Test] = &[
    test("peak", View::Full, ue::peak, "Holds the highest clock at low power, then hits it with full 4K frames and explosions"),
    test("ue", View::Full, ue::ue, "A UE5-style 4K frame with sudden load changes"),
    test("edge", View::Full, ue::edge, "The same frame held at set power levels from 290 W down to 200 W"),
    test("quick", View::Full, quickgame::quick, "Boost and idle slams"),
    test("game", View::Full, quickgame::game, "The same with shader-compile and video memory bursts"),
    test("peakclock", View::None, peakclock::run, "The smallest one: a tiny job holds the clock, full-GPU bursts land on it"),
    test("clockmax", View::None, clockmax::run, "Rapid load bursts at maximum clock, with result checks"),
    test("clockhunt", View::Small, clockhunt::clockhunt, "Compares tiny workloads to find the highest clock"),
    test("coldpeak", View::None, clockhunt::coldpeak, "The same after a cool-down"),
    test("dutyhunt", View::None, dutyhunt::run, "Compares job length and idle gaps"),
    test("siege", View::Full, siege::siege, "A 4K, 240 fps load with many small draws"),
    test("siegeclock", View::Full, siege::siegeclock, "The same at maximum clock"),
    test("raster", View::Small, raster::run, "4x MSAA, stencil, 64 pipelines per frame, mesh shaders"),
    test("vram", View::None, vram::run, "Fills, frees and streams video memory"),
    test("framegen", View::Full, framegen::run, "Optical flow, interpolated frames and a separate present thread"),
];

pub fn find(name: &str) -> Option<&'static Test> {
    TESTS.iter().find(|t| t.name == name)
}
