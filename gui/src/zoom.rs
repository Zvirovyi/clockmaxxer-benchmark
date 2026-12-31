//! Which part of the time axis the charts show, chosen by dragging the mouse across one of them. The same for all charts.

/// Dragging over less than this part of the axis is a click with an unsteady hand.
const LEAST_DRAG: f32 = 0.015;
/// Seconds. The sensors are read about 300 times a second, so this is still a few readings.
const LEAST_SPAN: f32 = 0.05;

/// From and to, in seconds.
#[derive(Clone, Copy, PartialEq, Debug)]
pub struct Range {
    pub from: f32,
    pub to: f32,
}
impl Range {
    pub fn span(&self) -> f32 {
        self.to - self.from
    }
    /// Place on the axis, from 0 to 1 inside the range.
    pub fn place(&self, time: f32) -> f32 {
        (time - self.from) / self.span()
    }
    pub fn time(&self, place: f32) -> f32 {
        self.from + place.clamp(0.0, 1.0) * self.span()
    }
    /// With as many digits as it takes to tell the ends apart.
    pub fn label(&self, time: f32) -> String {
        match self.span() {
            s if s >= 20.0 => format!("{time:.0} s"),
            s if s >= 2.0 && self.from == 0.0 => format!("{time:.0} s"),
            s if s >= 2.0 => format!("{time:.1} s"),
            _ => format!("{time:.2} s"),
        }
    }
}

#[derive(Default)]
pub struct Zoom {
    /// None = all of it, and it grows with a running test
    range: Option<Range>,
    /// Where the mouse button went down, and where the mouse is now. Seconds
    drag: Option<(f32, f32)>,
}
impl Zoom {
    pub fn zoomed(&self) -> bool {
        self.range.is_some()
    }
    /// `end`: of the whole axis
    pub fn shown(&self, end: f32) -> Range {
        self.range.unwrap_or(Range { from: 0.0, to: end })
    }
    pub fn dragging(&self) -> bool {
        self.drag.is_some()
    }
    pub fn press(&mut self, time: f32) {
        self.drag = Some((time, time));
    }
    /// True = something changed.
    pub fn drag_to(&mut self, time: f32) -> bool {
        self.drag.as_mut().is_some_and(|d| std::mem::replace(&mut d.1, time) != time)
    }
    /// What is marked while the mouse moves, from left to right.
    pub fn selection(&self) -> Option<Range> {
        self.drag.filter(|d| d.0 != d.1).map(|(a, b)| Range { from: a.min(b), to: a.max(b) })
    }
    /// `has_readings`: whether there are any in a range. Without them there would be nothing to see.
    pub fn release(&mut self, end: f32, has_readings: impl Fn(Range) -> bool) {
        let (shown, chosen) = (self.shown(end), self.selection());
        self.drag = None;
        let Some(mut r) = chosen.filter(|r| r.span() >= LEAST_DRAG * shown.span()) else { return };
        if r.span() < LEAST_SPAN {
            let middle = (r.from + r.to) / 2.0;
            let from = (middle - LEAST_SPAN / 2.0).max(0.0);
            r = Range { from, to: from + LEAST_SPAN };
        }
        if has_readings(r) {
            self.range = Some(r);
        }
    }
    pub fn reset(&mut self) {
        *self = Zoom::default();
    }
}

/// The scale for readings between `least` and `most`: bottom, and the step between `lines` lines. At least `span` high, so that
/// noise does not look like a change.
pub fn scale(least: f32, most: f32, span: f32, lines: usize) -> (f32, f32) {
    let missing = (span - (most - least)).max(0.0) / 2.0;
    let room = (most - least).max(span) * 0.05;
    let (least, most) = ((least - missing - room).max(0.0), most + missing + room);
    // Round steps: 1, 2, 5, 10, 20, 50 ...
    let mut size = 1.0;
    loop {
        for step in [1.0, 2.0, 5.0].map(|s| s * size) {
            let low = (least / step).floor() * step;
            if low + step * lines as f32 >= most {
                return (low, step);
            }
        }
        size *= 10.0;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn drag(z: &mut Zoom, from: f32, to: f32) {
        z.press(from);
        z.drag_to(to);
        z.release(60.0, |r| r.from < 30.0); // half of the test has run
    }
    fn r(from: f32, to: f32) -> Range {
        Range { from, to }
    }

    #[test]
    fn dragging_zooms_in_both_directions_and_again() {
        let mut z = Zoom::default();
        assert_eq!(z.shown(60.0), r(0.0, 60.0));
        drag(&mut z, 10.0, 20.0);
        assert_eq!(z.shown(60.0), r(10.0, 20.0));
        drag(&mut z, 14.0, 12.0); // right to left, inside the zoom
        assert_eq!(z.shown(60.0), r(12.0, 14.0));
        assert_eq!(z.shown(90.0), r(12.0, 14.0), "stays while more data arrives");
        z.reset();
        assert!(!z.zoomed() && z.shown(90.0) == r(0.0, 90.0), "follows again");
    }
    #[test]
    fn a_click_does_not_zoom() {
        let mut z = Zoom::default();
        drag(&mut z, 10.0, 10.0);
        drag(&mut z, 10.0, 10.5);
        assert!(!z.zoomed() && !z.dragging());
        drag(&mut z, 10.0, 11.0);
        // Half a second is a lot here.
        drag(&mut z, 10.2, 10.7);
        assert_eq!(z.shown(60.0), r(10.2, 10.7));
        z.release(60.0, |_| true);
        assert_eq!(z.shown(60.0), r(10.2, 10.7), "a release without a press");
    }
    #[test]
    fn nothing_to_see_or_too_little() {
        let mut z = Zoom::default();
        drag(&mut z, 40.0, 50.0);
        assert!(!z.zoomed(), "no readings there yet");
        drag(&mut z, 10.0, 11.0);
        drag(&mut z, 10.50, 10.52);
        let s = z.shown(60.0);
        assert!((s.span() - LEAST_SPAN).abs() < 1e-4 && s.from < 10.51 && s.to > 10.51, "{s:?}");
    }
    #[test]
    fn marked_while_dragging() {
        let mut z = Zoom::default();
        assert!(!z.drag_to(5.0) && z.selection().is_none(), "no button is down");
        z.press(8.0);
        assert!(z.selection().is_none());
        assert!(z.drag_to(5.0) && !z.drag_to(5.0));
        assert_eq!(z.selection(), Some(r(5.0, 8.0)));
        assert_eq!(z.shown(60.0), r(0.0, 60.0), "not before the release");
    }
    #[test]
    fn places_and_labels() {
        let z = r(10.0, 20.0);
        assert_eq!((z.place(15.0), z.time(0.5), z.time(7.0)), (0.5, 15.0, 20.0));
        assert_eq!([r(0.0, 60.0).label(60.0), z.label(10.0), r(1.0, 1.5).label(1.25)], ["60 s", "10.0 s", "1.25 s"]);
        assert_eq!(r(0.0, 13.2).label(13.2), "13 s");
    }
    #[test]
    fn scales_fit_the_readings() {
        for (least, most, span) in [(3200.0, 3330.0, 40.0), (1100.0, 1100.0, 40.0), (0.0, 540.0, 40.0), (61.0, 62.0, 8.0)] {
            let (low, step) = scale(least, most, span, 4);
            let top = low + 4.0 * step;
            assert!(low <= least && top >= most && low >= 0.0, "{least} {most}: {low} {top}");
            assert!(top - low >= span && top - low <= 4.0 * (most - least).max(span), "{least} {most}: {low} {top}");
            assert_eq!(step.fract(), 0.0);
        }
        assert_eq!(scale(3200.0, 3330.0, 40.0, 4), (3150.0, 50.0));
    }
}
