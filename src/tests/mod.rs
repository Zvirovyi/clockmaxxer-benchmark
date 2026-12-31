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
    test("peak", View::Full, ue::peak, "Top clock, then sudden full 4K frames"),
    test("ue", View::Full, ue::ue, "UE5-style 4K frame, sudden load changes"),
    test("edge", View::Full, ue::edge, "4K frames held at 290 W down to 200 W"),
    test("quick", View::Full, quickgame::quick, "Switches between boost and idle"),
    test("game", View::Full, quickgame::game, "Boost, idle, shader and memory bursts"),
    test("peakclock", View::None, peakclock::run, "Tiny job at top clock, sudden bursts"),
    test("clockmax", View::None, clockmax::run, "Load bursts at top clock"),
    test("clockhunt", View::Small, clockhunt::clockhunt, "Finds the work with the highest clock"),
    test("coldpeak", View::None, clockhunt::coldpeak, "clockhunt after a cool-down"),
    test("dutyhunt", View::None, dutyhunt::run, "Compares job lengths and idle gaps"),
    test("siege", View::Full, siege::siege, "4K at 240 fps with many small draws"),
    test("siegeclock", View::Full, siege::siegeclock, "siege at the highest clock"),
    test("raster", View::Small, raster::run, "MSAA, stencil, mesh shaders"),
    test("vram", View::None, vram::run, "Fills and streams video memory"),
    test("framegen", View::Full, framegen::run, "Optical flow and generated frames"),
];

pub fn find(name: &str) -> Option<&'static Test> {
    TESTS.iter().find(|t| t.name == name)
}
