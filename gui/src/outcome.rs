//! What to tell the user when a run ends. Most runs then show up on their own page; `outcome` is for those without a record, as
//! when the benchmark refuses to start.
use crate::run::{Level, Now, STOPPED, verdict};

pub const ADVICE: &str = "Raise the voltage or lower the clock a step, restart the PC and test again.";
pub const NO_PROOF: &str = "This is no proof of stability.";

/// How it went, in a few words, and what to do now. `finished`: tests that ended well.
pub fn outcome(code: Option<i32>, now: Option<&Now>, finished: usize) -> (Level, String, String) {
    let (level, what) = verdict(code);
    let test = now.map_or("the first test".into(), |n| n.tests.clone());
    match level {
        Level::Bad => (level, format!("Problem found in {test}"), format!("{what}. {ADVICE}")),
        Level::Warning => (level, format!("Could not run {test}"), format!("{what}. Details shows why.")),
        Level::Good => {
            let head = if code == Some(STOPPED) { "Stopped. No problem found so far" } else { "No problem found" };
            (level, head.into(), format!("{}. {NO_PROOF}", count(finished)))
        }
    }
}
fn count(finished: usize) -> String {
    match finished {
        1 => "1 test finished".into(),
        n => format!("{n} tests finished"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn now() -> Now {
        Now::parse("9 | peak | Top speed | Round 2, step 2 of 7").unwrap()
    }
    #[test]
    fn a_failure_names_the_test_and_says_what_to_do() {
        for code in [2, 3, 4, 6] {
            let (level, text, advice) = outcome(Some(code), Some(&now()), 8);
            assert!(level == Level::Bad && text.contains("peak") && advice.contains("voltage"));
        }
    }
    #[test]
    fn an_error_is_not_a_failure_of_the_card() {
        for code in [Some(1), Some(5), None] {
            let (level, _, advice) = outcome(code, None, 0);
            assert!(level == Level::Warning && !advice.contains("voltage"));
        }
    }
    #[test]
    fn a_stop_by_the_user_is_neither() {
        let (level, text, advice) = outcome(Some(STOPPED), Some(&now()), 8);
        assert!(level == Level::Good && text.contains("Stopped") && advice.contains("8 tests") && advice.contains("no proof"));
    }
}
