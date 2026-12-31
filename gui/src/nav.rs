//! The screens on top of each other. The start menu is always at the bottom.
#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Screen {
    Menu,
    /// The run that is going on, or the one that has just ended
    Charts,
    Previous,
    /// One previous run, and which of its tests is shown
    PreviousRun(usize, usize),
}
/// The side from which a screen comes in.
#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Side {
    Left,
    Right,
}

#[derive(Default)]
pub struct Stack {
    above: Vec<Screen>,
    /// Counts the changes, so that each one gets a transition of its own
    pub changes: usize,
    pub from: Option<Side>,
}
impl Stack {
    pub fn top(&self) -> Screen {
        self.above.last().copied().unwrap_or(Screen::Menu)
    }
    /// Comes in from the right, as in other GNOME programs.
    pub fn push(&mut self, s: Screen) {
        self.above.push(s);
        self.changed(Side::Right);
    }
    /// What was below comes back from the left. False = this was the menu.
    pub fn pop(&mut self) -> bool {
        let popped = self.above.pop().is_some();
        if popped {
            self.changed(Side::Left);
        }
        popped
    }
    /// The run that was on the charts has its own page now, on top of the list. The charts are gone.
    pub fn finish(&mut self, run: usize, test: usize) {
        self.above = vec![Screen::Previous, Screen::PreviousRun(run, test)];
        self.changed(Side::Right);
    }
    /// The same screen shows something else. No transition.
    pub fn replace(&mut self, s: Screen) {
        if let Some(top) = self.above.last_mut() {
            *top = s;
        }
    }
    fn changed(&mut self, from: Side) {
        self.changes += 1;
        self.from = Some(from);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_run_that_ended_is_on_top_of_the_list() {
        let mut s = Stack::default();
        s.push(Screen::Charts);
        s.finish(0, 4);
        assert_eq!((s.top(), s.from), (Screen::PreviousRun(0, 4), Some(Side::Right)));
        assert!(s.pop() && s.top() == Screen::Previous);
        assert!(s.pop() && s.top() == Screen::Menu);
    }
    #[test]
    fn one_level_at_a_time() {
        let mut s = Stack::default();
        assert!(s.top() == Screen::Menu && s.from.is_none(), "no transition at the start");
        s.push(Screen::Previous);
        assert_eq!(s.from, Some(Side::Right));
        s.push(Screen::PreviousRun(3, 0));
        assert_eq!(s.from, Some(Side::Right));
        s.replace(Screen::PreviousRun(3, 7));
        assert_eq!((s.top(), s.changes), (Screen::PreviousRun(3, 7), 2));
        assert!(s.pop());
        assert_eq!((s.top(), s.from), (Screen::Previous, Some(Side::Left)));
        assert!(s.pop());
        assert_eq!((s.top(), s.from), (Screen::Menu, Some(Side::Left)));
        assert!(!s.pop() && s.changes == 4, "the menu stays");
        s.replace(Screen::Charts);
        assert_eq!(s.top(), Screen::Menu);
    }
}
