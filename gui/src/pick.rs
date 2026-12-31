//! Which single tests go together: one main test, and others that run next to it.
use crate::run::Test;

/// One of these is picked. Each is a full load of its own kind.
const MAIN: [&str; 10] =
    ["peak", "clockmax", "game", "siegeclock", "siege", "raster", "framegen", "ue", "edge", "vram"];
/// Any of these can also run next to another main test.
const EXTRA: [&str; 3] = ["ue", "edge", "vram"];

#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Group {
    Main,
    /// Measures or needs an otherwise idle GPU, so it runs alone. Also for tests this window does not know.
    Alone,
}
pub fn group(test: &str) -> Group {
    match () {
        _ if MAIN.contains(&test) => Group::Main,
        _ => Group::Alone,
    }
}

pub struct Pick {
    /// In the order they are shown
    tests: Vec<Test>,
    test: usize,
    extras: Vec<usize>,
}
impl Pick {
    pub fn new(mut tests: Vec<Test>) -> Pick {
        tests.sort_by_key(|t| MAIN.iter().position(|m| *m == t.name).unwrap_or(MAIN.len()));
        Pick { tests, test: 0, extras: Vec::new() }
    }
    pub fn is_empty(&self) -> bool {
        self.tests.is_empty()
    }
    pub fn tests(&self, of: Group) -> impl Iterator<Item = (usize, &Test)> {
        self.tests.iter().enumerate().filter(move |(_, t)| group(&t.name) == of)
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
        let extra = self.tests.get(i).is_some_and(|t| EXTRA.contains(&t.name.as_str()));
        extra && i != self.test && self.tests.get(self.test).is_some_and(|t| group(&t.name) == Group::Main)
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
    /// The test to run and those next to it.
    pub fn result(&self) -> Option<(String, Vec<String>)> {
        let name = |i: &usize| self.tests[*i].name.clone();
        let extras = self.extras.iter().filter(|i| self.ticked(**i)).map(name).collect();
        self.tests.get(self.test).map(|t| (t.name.clone(), extras))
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
    fn every_test_is_in_one_group() {
        let p = pick(&ALL);
        let names = |g| p.tests(g).map(|t| t.1.name.as_str()).collect::<Vec<_>>();
        assert_eq!(names(Group::Main), MAIN);
        assert_eq!(p.extras().map(|t| t.1.name.as_str()).collect::<Vec<_>>(), EXTRA);
        assert_eq!(names(Group::Alone), ["quick", "peakclock", "clockhunt", "coldpeak", "dutyhunt"]);
        assert_eq!(p.result(), Some(("peak".into(), vec![])));
    }
    #[test]
    fn one_main_test_and_any_extras() {
        let mut p = pick(&ALL);
        for name in ["vram", "ue", "game"] {
            p.toggle(at(&p, name)); // game is no extra
        }
        p.choose(at(&p, "raster"));
        assert_eq!(p.result(), Some(("raster".into(), vec!["ue".into(), "vram".into()])));
        p.toggle(at(&p, "ue"));
        assert_eq!(p.result(), Some(("raster".into(), vec!["vram".into()])));
    }
    #[test]
    fn an_extra_can_be_the_main_test_but_not_next_to_itself() {
        let mut p = pick(&ALL);
        p.toggle(at(&p, "ue"));
        p.toggle(at(&p, "edge"));
        p.choose(at(&p, "ue"));
        assert_eq!(p.result(), Some(("ue".into(), vec!["edge".into()])));
        p.toggle(at(&p, "edge"));
        assert_eq!(p.result(), Some(("ue".into(), vec![])));
        for name in EXTRA {
            p.choose(at(&p, name));
            assert!(!p.allowed(at(&p, name)));
        }
    }
    #[test]
    fn special_tests_run_alone() {
        let mut p = pick(&ALL);
        p.toggle(at(&p, "vram"));
        p.choose(at(&p, "clockhunt"));
        p.toggle(at(&p, "ue"));
        assert!(EXTRA.iter().all(|e| !p.allowed(at(&p, e))) && !p.ticked(at(&p, "vram")));
        assert_eq!(p.result(), Some(("clockhunt".into(), vec![])));
        p.choose(at(&p, "peak"));
        assert_eq!(p.result(), Some(("peak".into(), vec!["vram".into()])), "the tick is still there");
    }
    #[test]
    fn unknown_tests_and_an_empty_list() {
        assert_eq!(pick(&["new"]).result(), Some(("new".into(), vec![])));
        assert!(!pick(&["new", "vram"]).tests.is_empty() && pick(&["new"]).extras().count() == 0);
        assert_eq!(pick(&[]).result(), None);
    }
}
