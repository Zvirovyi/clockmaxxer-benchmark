//! Which tests a run consists of: one that was chosen, or the cycle, which goes on until it is stopped or a test fails.
pub struct Step {
    pub title: &'static str,
    /// The main test, then those that run next to it
    pub tests: &'static [&'static str],
}
/// From light to heavy: high clocks first, then sudden load changes, then everything at once.
#[rustfmt::skip]
pub const CYCLE: [Step; 7] = [
    Step { title: "Short bursts at top speed", tests: &["clockmax"] },
    Step { title: "Top speed, then sudden heavy scenes", tests: &["peak"] },
    Step { title: "Game with loading screens", tests: &["game"] },
    Step { title: "Fast shooter at high frame rate", tests: &["siegeclock"] },
    Step { title: "Fine edges and many small objects", tests: &["raster"] },
    Step { title: "Three heavy scenes at once", tests: &["ue", "peak", "edge"] },
    Step { title: "Game while video memory fills up", tests: &["game", "vram"] },
];

pub enum Plan {
    Cycle,
    /// The main test, then those that run next to it
    Custom(Vec<String>),
}
#[derive(Clone, PartialEq, Debug)]
pub struct Planned {
    pub tests: Vec<String>,
    pub title: &'static str,
    /// From 1; a custom run has one round
    pub round: usize,
    /// "Round 2, step 3 of 7"; empty for a custom run
    pub place: String,
}
impl Plan {
    pub fn name(&self) -> &'static str {
        match self {
            Plan::Cycle => "cycle",
            Plan::Custom(_) => "custom",
        }
    }
    /// The tests with this number, from 1. None = the run is over.
    pub fn at(&self, number: usize) -> Option<Planned> {
        match self {
            Plan::Cycle => {
                let (round, step) = ((number - 1) / CYCLE.len() + 1, (number - 1) % CYCLE.len());
                let s = &CYCLE[step];
                let tests = s.tests.iter().map(|t| t.to_string()).collect();
                let place = format!("Round {round}, step {} of {}", step + 1, CYCLE.len());
                Some(Planned { tests, title: s.title, round, place })
            }
            Plan::Custom(tests) => {
                (number == 1).then(|| Planned { tests: tests.clone(), title: "", round: 1, place: String::new() })
            }
        }
    }
}
impl Planned {
    /// As the GUI reads it, after the word NOW or NEXT.
    pub fn line(&self, number: usize) -> String {
        format!("{number} | {} | {} | {}", self.tests.join(" + "), self.title, self.place)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_cycle_goes_round() {
        let line = |n| Plan::Cycle.at(n).unwrap().line(n);
        assert_eq!(line(1), "1 | clockmax | Short bursts at top speed | Round 1, step 1 of 7");
        assert_eq!(line(6), "6 | ue + peak + edge | Three heavy scenes at once | Round 1, step 6 of 7");
        assert_eq!(line(7), "7 | game + vram | Game while video memory fills up | Round 1, step 7 of 7");
        assert_eq!(line(8), "8 | clockmax | Short bursts at top speed | Round 2, step 1 of 7");
        assert_eq!(Plan::Cycle.at(100).unwrap().place, "Round 15, step 2 of 7");
    }
    #[test]
    fn a_custom_run_is_one_test() {
        let p = Plan::Custom(vec!["ue".into(), "vram".into()]);
        assert_eq!(p.at(1).unwrap().line(1), "1 | ue + vram |  | ");
        assert_eq!(p.at(2), None);
    }
    #[test]
    fn all_tests_of_the_cycle_exist() {
        assert!(CYCLE.iter().flat_map(|s| s.tests).all(|t| crate::tests::find(t).is_some()));
    }
}
