//! Which tests go together in a custom run: one that is chosen, and others that run next to it.
use crate::run::Test;

/// These can have others next to them. The rest measure or need an otherwise idle GPU, so they run alone, as do tests that
/// this window does not know.
const WITH_OTHERS: [&str; 10] =
    ["peak", "clockmax", "game", "siegeclock", "siege", "raster", "framegen", "ue", "edge", "vram"];
/// Any of these can also run next to another of them.
const EXTRA: [&str; 3] = ["ue", "edge", "vram"];

pub struct Pick {
    /// In the order they are shown
    tests: Vec<Test>,
    test: usize,
    extras: Vec<usize>,
}
impl Pick {
    pub fn new(mut tests: Vec<Test>) -> Pick {
        tests.sort_by_key(|t| WITH_OTHERS.iter().position(|m| *m == t.name).unwrap_or(WITH_OTHERS.len()));
        Pick { tests, test: 0, extras: Vec::new() }
    }
    pub fn is_empty(&self) -> bool {
        self.tests.is_empty()
    }
    pub fn tests(&self) -> &[Test] {
        &self.tests
    }
    /// The tests that can run next to another one.
    pub fn extras(&self) -> impl Iterator<Item = (usize, &Test)> {
        EXTRA.iter().filter_map(|e| self.tests.iter().enumerate().find(|(_, t)| t.name == *e))
    }
    /// Only one at a time.
    pub fn choose(&mut self, i: usize) {
        self.test = i;
    }
    pub fn chosen(&self, i: usize) -> bool {
        i == self.test
    }
    /// Whether this one can run next to the chosen test: not next to itself, or to one that runs alone.
    pub fn allowed(&self, i: usize) -> bool {
        let is = |i: usize, of: &[&str]| self.tests.get(i).is_some_and(|t| of.contains(&t.name.as_str()));
        i != self.test && is(i, &EXTRA) && is(self.test, &WITH_OTHERS)
    }
    pub fn toggle(&mut self, i: usize) {
        if !self.allowed(i) {
            return;
        }
        match self.extras.iter().position(|e| *e == i) {
            Some(at) => drop(self.extras.remove(at)),
            None => self.extras.push(i),
        }
        self.extras.sort();
    }
    /// Ticks are kept, but do not count, while they are not allowed.
    pub fn ticked(&self, i: usize) -> bool {
        self.allowed(i) && self.extras.contains(&i)
    }
    /// The test to run, then those next to it. Empty if there are no tests.
    pub fn result(&self) -> Vec<String> {
        let extras = self.extras.iter().copied().filter(|i| self.ticked(*i));
        [self.test].into_iter().chain(extras).filter_map(|i| Some(self.tests.get(i)?.name.clone())).collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn pick(names: &[&str]) -> Pick {
        Pick::new(names.iter().map(|n| Test { name: n.to_string(), about: String::new() }).collect())
    }
    fn at(p: &Pick, name: &str) -> usize {
        p.tests.iter().position(|t| t.name == name).unwrap()
    }
    const ALL: [&str; 15] = [
        "peak", "ue", "edge", "quick", "game", "peakclock", "clockmax", "clockhunt", "coldpeak", "dutyhunt", "siege",
        "siegeclock", "raster", "vram", "framegen",
    ];

    #[test]
    fn one_list_of_all_tests() {
        let p = pick(&ALL);
        let names: Vec<_> = p.tests().iter().map(|t| t.name.as_str()).collect();
        assert_eq!(names[..10], WITH_OTHERS);
        assert_eq!(names[10..], ["quick", "peakclock", "clockhunt", "coldpeak", "dutyhunt"]);
        assert_eq!(p.extras().map(|t| t.1.name.as_str()).collect::<Vec<_>>(), EXTRA);
        assert_eq!(p.result(), ["peak"]);
    }
    #[test]
    fn one_test_and_any_extras() {
        let mut p = pick(&ALL);
        for name in ["vram", "ue", "game"] {
            p.toggle(at(&p, name)); // game is no extra
        }
        p.choose(at(&p, "raster"));
        assert_eq!(p.result(), ["raster", "ue", "vram"]);
        p.toggle(at(&p, "ue"));
        assert_eq!(p.result(), ["raster", "vram"]);
    }
    #[test]
    fn not_next_to_itself() {
        let mut p = pick(&ALL);
        p.toggle(at(&p, "ue"));
        p.toggle(at(&p, "edge"));
        p.choose(at(&p, "ue"));
        assert_eq!(p.result(), ["ue", "edge"]);
        for name in EXTRA {
            p.choose(at(&p, name));
            assert!(!p.allowed(at(&p, name)));
        }
    }
    #[test]
    fn some_tests_run_alone() {
        let mut p = pick(&ALL);
        p.toggle(at(&p, "vram"));
        for name in ["quick", "peakclock", "clockhunt", "coldpeak", "dutyhunt"] {
            p.choose(at(&p, name));
            p.toggle(at(&p, "ue"));
            assert!(EXTRA.iter().all(|e| !p.allowed(at(&p, e))));
            assert_eq!(p.result(), [name]);
        }
        p.choose(at(&p, "peak"));
        assert_eq!(p.result(), ["peak", "vram"], "the tick is still there");
    }
    #[test]
    fn unknown_tests_and_an_empty_list() {
        let mut p = pick(&["new", "vram"]);
        p.choose(at(&p, "new"));
        p.toggle(at(&p, "vram"));
        assert_eq!(p.result(), ["new"]);
        assert!(pick(&[]).result().is_empty());
    }
}
