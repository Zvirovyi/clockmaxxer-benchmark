//! A scrollbar that can be dragged. gpui scrolls with the wheel, but draws no bar.
use crate::Gui;
use crate::color::*;
use gpui::{Bounds, Context, MouseButton, MouseDownEvent, Pixels, ScrollHandle, Window, canvas, div, fill, point, prelude::*, px, rgb, size};

/// Start and length of the thumb, for a track as long as the visible part. None = everything is visible.
fn thumb(visible: f32, hidden: f32, scrolled: f32) -> Option<(f32, f32)> {
    if visible <= 0.0 || hidden < 1.0 {
        return None;
    }
    let length = (visible * visible / (visible + hidden)).clamp(24f32.min(visible), visible);
    Some(((visible - length) * (scrolled / hidden).clamp(0.0, 1.0), length))
}
/// How far to scroll for a thumb that starts at `start`.
fn scrolled(visible: f32, hidden: f32, start: f32) -> f32 {
    let free = thumb(visible, hidden, 0.0).map_or(0.0, |t| visible - t.1);
    if free <= 0.0 { 0.0 } else { (start / free).clamp(0.0, 1.0) * hidden }
}
fn state(h: &ScrollHandle) -> (f32, f32, f32) {
    (h.bounds().size.height.into(), h.max_offset().y.into(), (-h.offset().y).into())
}

pub struct Drag {
    handle: ScrollHandle,
    /// Where in the thumb it was grabbed
    grip: f32,
}
impl Drag {
    pub fn to(&self, y: Pixels) {
        let (visible, hidden, _) = state(&self.handle);
        let start = f32::from(y - self.handle.bounds().top()) - self.grip;
        self.handle.set_offset(point(self.handle.offset().x, px(-scrolled(visible, hidden, start))));
    }
}

/// Goes over the right edge of the scrolled area, inside a parent with `relative`.
pub fn bar(handle: &ScrollHandle, cx: &mut Context<Gui>) -> impl IntoElement + use<> {
    let (shown, grabbed) = (handle.clone(), handle.clone());
    div()
        .absolute()
        .top_0()
        .right_0()
        .h_full()
        .w(px(10.))
        .on_mouse_down(
            MouseButton::Left,
            cx.listener(move |g, e: &MouseDownEvent, _, cx| {
                let (visible, hidden, at) = state(&grabbed);
                let Some((start, length)) = thumb(visible, hidden, at) else { return };
                let y = f32::from(e.position.y - grabbed.bounds().top());
                // Beside the thumb: it jumps to the pointer.
                let grip = if (start..start + length).contains(&y) { y - start } else { length / 2.0 };
                let drag = Drag { handle: grabbed.clone(), grip };
                drag.to(e.position.y);
                g.drag = Some(drag);
                cx.stop_propagation();
                cx.notify();
            }),
        )
        .child(
            canvas(
                |_, _, _| (),
                move |b: Bounds<Pixels>, _, window: &mut Window, _| {
                    let (visible, hidden, at) = state(&shown);
                    if let Some((start, length)) = thumb(visible, hidden, at) {
                        let origin = point(b.left() + px(2.), b.top() + px(start));
                        let thumb = Bounds { origin, size: size(px(6.), px(length)) };
                        window.paint_quad(fill(thumb, rgb(AXIS)).corner_radii(px(3.)));
                    }
                },
            )
            .size_full(),
        )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn thumb_shows_place_and_share() {
        assert_eq!(thumb(100.0, 0.0, 0.0), None);
        assert_eq!(thumb(100.0, 100.0, 0.0), Some((0.0, 50.0)));
        assert_eq!(thumb(100.0, 100.0, 100.0), Some((50.0, 50.0)));
        assert_eq!(thumb(100.0, 99900.0, 0.0).unwrap().1, 24.0, "never too small to grab");
    }
    #[test]
    fn dragging_reaches_both_ends() {
        for hidden in [50.0, 900.0, 50000.0] {
            let length = thumb(300.0, hidden, 0.0).unwrap().1;
            assert_eq!(scrolled(300.0, hidden, -20.0), 0.0);
            assert_eq!(scrolled(300.0, hidden, 300.0 - length), hidden);
            let half = scrolled(300.0, hidden, (300.0 - length) / 2.0);
            assert!((thumb(300.0, hidden, half).unwrap().0 - (300.0 - length) / 2.0).abs() < 0.01);
        }
    }
}
