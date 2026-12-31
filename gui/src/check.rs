//! Cycle mode: a fixed list of tests, one after another, again and again until the user stops it or one fails.
//! Knows nothing about the window or about processes.
use crate::run::{Level, STOPPED, Settings, verdict};

pub struct Step {
    pub title: &'static str,
    pub test: &'static str,
    pub side_load: &'static [&'static str],
}
/// From light to heavy: high clocks first, then sudden load changes, then everything at once.
#[rustfmt::skip]
pub const STEPS: [Step; 7] = [
    Step { title: "Short bursts at top speed", test: "clockmax", side_load: &[] },
    Step { title: "Top speed, then sudden heavy scenes", test: "peak", side_load: &[] },
    Step { title: "Game with loading screens", test: "game", side_load: &[] },
    Step { title: "Fast shooter at high frame rate", test: "siegeclock", side_load: &[] },
    Step { title: "Fine edges and many small objects", test: "raster", side_load: &[] },
    Step { title: "Three heavy scenes at once", test: "ue", side_load: &["peak", "edge"] },
    Step { title: "Game while video memory fills up", test: "game", side_load: &["vram"] },
];
impl Step {
    /// The names of its tests, as in the list of single tests.
    pub fn tests(&self) -> String {
        [self.test].iter().chain(self.side_load).copied().collect::<Vec<_>>().join(" + ")
    }
}

#[derive(Clone, PartialEq, Debug)]
pub enum After {
    /// The next step may start.
    Next,
    /// The check is over: how it went, in a few words, and what to do now.
    Over(Level, String, String),
}

pub struct Check {
    pub seconds: u32,
    /// Both count from 0.
    pub round: u32,
    pub step: usize,
    pub stopping: bool,
}
impl Check {
    pub fn new(seconds: u32) -> Check {
        Check { seconds, round: 0, step: 0, stopping: false }
    }
    pub fn current(&self) -> &'static Step {
        &STEPS[self.step]
    }
    pub fn place(&self) -> String {
        format!("Round {}, step {} of {}", self.round + 1, self.step + 1, STEPS.len())
    }
    pub fn settings(&self) -> Settings {
        let s = self.current();
        Settings {
            test: s.test.into(),
            side_load: s.side_load.iter().map(|t| t.to_string()).collect(),
            seconds: self.seconds,
            validate: false,
            part_of: Some(self.place()),
        }
    }
    /// Takes the exit code of the current step. A failure counts even if the user has just stopped the check.
    pub fn finished(&mut self, code: Option<i32>) -> After {
        let (level, what) = verdict(code);
        let step = self.current();
        let name = format!("“{}” ({})", step.title, step.tests());
        match level {
            Level::Bad => After::Over(Level::Bad, format!("Problem found in {name}"), format!("{what}. {ADVICE}")),
            Level::Warning => After::Over(
                Level::Warning,
                format!("Could not run {name}"),
                format!("{what}. This says nothing about the card. Details shows why."),
            ),
            Level::Good if self.stopping || code == Some(STOPPED) => self.stopped(),
            Level::Good => {
                self.step += 1;
                if self.step == STEPS.len() {
                    (self.step, self.round) = (0, self.round + 1);
                }
                After::Next
            }
        }
    }
    /// The user ended it, and nothing had failed.
    pub fn stopped(&self) -> After {
        let done = match self.round {
            0 => format!("{} of {} steps finished", self.step, STEPS.len()),
            1 => "1 full round finished".into(),
            n => format!("{n} full rounds finished"),
        };
        After::Over(Level::Good, "Stopped. No problem found so far".into(), format!("{done}. This is no proof of stability."))
    }
}

pub const ADVICE: &str = "Raise the voltage or lower the clock a step, restart the PC and test again.";

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn goes_through_all_steps_again_and_again() {
        let mut c = Check::new(60);
        let mut seen = Vec::new();
        for _ in 0..STEPS.len() + 1 {
            seen.push(format!("{}: {}", c.place(), c.current().tests()));
            assert_eq!(c.finished(Some(0)), After::Next);
        }
        assert_eq!(
            seen,
            [
                "Round 1, step 1 of 7: clockmax",
                "Round 1, step 2 of 7: peak",
                "Round 1, step 3 of 7: game",
                "Round 1, step 4 of 7: siegeclock",
                "Round 1, step 5 of 7: raster",
                "Round 1, step 6 of 7: ue + peak + edge",
                "Round 1, step 7 of 7: game + vram",
                "Round 2, step 1 of 7: clockmax",
            ]
        );
    }
    #[test]
    fn a_failure_ends_it_and_names_the_test() {
        for code in [2, 3, 4, 6] {
            let mut c = Check::new(60);
            c.finished(Some(0));
            let After::Over(Level::Bad, text, advice) = c.finished(Some(code)) else { panic!("{code} is a failure") };
            assert!(text.contains("(peak)") && advice.contains("voltage"), "{text} {advice}");
        }
    }
    #[test]
    fn an_error_is_not_a_failure_of_the_card() {
        for code in [Some(1), Some(5), None] {
            let After::Over(level, _, advice) = Check::new(60).finished(code) else { panic!("{code:?} ends it") };
            assert!(level == Level::Warning && !advice.contains("voltage"));
        }
    }
    #[test]
    fn a_stop_by_the_user_ends_the_whole_check() {
        // Esc in the window of the test
        assert!(matches!(Check::new(60).finished(Some(STOPPED)), After::Over(Level::Good, ..)));
        // The step ended by itself just as the user stopped
        let mut c = Check::new(60);
        c.stopping = true;
        assert!(matches!(c.finished(Some(0)), After::Over(Level::Good, ..)));
        // But a failure stays one
        assert!(matches!(c.finished(Some(3)), After::Over(Level::Bad, ..)));
    }
    #[test]
    fn never_promises_stability() {
        for round in 0..4 {
            let After::Over(_, _, advice) = (Check { round, ..Check::new(60) }).stopped() else { panic!() };
            assert!(advice.contains("no proof"));
        }
    }
}
