//! One sensor over time. All charts share the time axis and the position of the pointer.
use crate::Gui;
use crate::run::{Sample, nearest, thin, with_neighbours, within};
use crate::theme::Theme;
use crate::widgets::card;
use crate::zoom::scale;
use gpui::{
    Bounds, ContentMask, Context, CursorStyle, FontWeight, IntoElement, MouseButton, MouseDownEvent, MouseMoveEvent,
    PathBuilder, Pixels, Rgba, Window, canvas, div, fill, point, prelude::*, px, size,
};
use std::cell::Cell;
use std::rc::Rc;

pub struct Metric {
    pub name: &'static str,
    pub unit: &'static str,
    /// The scale, and by how much it grows if a reading goes beyond it
    pub low: f32,
    pub high: f32,
    pub step: f32,
    /// The scale of a part covers at least this much.
    pub least: f32,
}
impl Metric {
    fn top(&self, samples: &[Sample], i: usize) -> f32 {
        let most = samples.iter().map(|s| s.values[i]).fold(self.high, f32::max);
        (most / self.step).ceil() * self.step
    }
}

const GRID: usize = 4;
const POINTS: usize = 240;

/// The time axis of a chart on the screen, for a mouse that has left it.
#[derive(Clone, Copy)]
pub struct Axis {
    pub left: Pixels,
    pub width: Pixels,
    /// Seconds
    pub end: f32,
}

fn paint(bounds: Bounds<Pixels>, line: &[(f32, f32)], mark: Option<(f32, f32)>, selection: Option<(f32, f32)>, t: &Theme, window: &mut Window) {
    let at = |x: f32, y: f32| point(bounds.left() + bounds.size.width * x, bounds.bottom() - bounds.size.height * y);
    for i in 0..=GRID {
        let color = t.tint(if i == 0 { 0.25 } else { 0.1 });
        let origin = at(0.0, i as f32 / GRID as f32);
        window.paint_quad(fill(Bounds { origin, size: size(bounds.size.width, px(1.)) }, color));
    }
    if let Some((x, _)) = mark {
        window.paint_quad(fill(Bounds { origin: at(x, 1.0), size: size(px(1.), bounds.size.height) }, t.dim()));
    }
    if line.len() > 1 {
        let mut path = PathBuilder::stroke(px(2.));
        path.move_to(at(line[0].0, line[0].1));
        line[1..].iter().for_each(|p| path.line_to(at(p.0, p.1)));
        if let Ok(path) = path.build() {
            // The ends of the line may be outside.
            window.with_content_mask(Some(ContentMask { bounds }), |window| window.paint_path(path, t.accent));
        }
    }
    if let Some((from, to)) = selection {
        let origin = at(from, 1.0);
        let size = size(bounds.size.width * (to - from), bounds.size.height);
        window.paint_quad(fill(Bounds { origin, size }, Rgba { a: 0.25, ..t.accent_bg }));
        for x in [from, to] {
            window.paint_quad(fill(Bounds { origin: at(x, 1.0), size: gpui::size(px(1.), bounds.size.height) }, t.accent));
        }
    }
    if let Some((x, y)) = mark {
        for (d, color) in [(12.0, t.window), (8.0, t.accent)] {
            let origin = at(x, y) - point(px(d / 2.0), px(d / 2.0));
            window.paint_quad(fill(Bounds { origin, size: size(px(d), px(d)) }, color).corner_radii(px(d / 2.0)));
        }
    }
}

/// `value`: which of the values of a sample. `end`: of the whole time axis.
pub fn panel(m: &Metric, value: usize, g: &Gui, end: f32, cx: &mut Context<Gui>) -> impl IntoElement + use<> {
    let (t, shown) = (g.theme, g.zoom.shown(end));
    let inside = within(&g.samples, shown);
    let readings = || inside.iter().map(|s| s.values[value]);
    let most = readings().fold(f32::NEG_INFINITY, f32::max);
    let (low, top) = match g.zoom.zoomed() && !inside.is_empty() {
        true => {
            let (low, step) = scale(readings().fold(f32::INFINITY, f32::min), most, m.least, GRID);
            (low, low + step * GRID as f32)
        }
        false => (m.low, m.top(inside, value)),
    };
    let height = move |v: f32| ((v - low) / (top - low)).clamp(0.0, 1.0);
    let pointed = g.hover.filter(|_| !g.zoom.dragging()).and_then(|t| nearest(inside, t));
    let current = pointed.or(inside.last());
    let mark = pointed.map(|s| (shown.place(s.time), height(s.values[value])));
    // One more reading on each side, so that the line goes on to the edge.
    let line = thin(with_neighbours(&g.samples, shown), value, shown, POINTS);
    let line: Vec<_> = line.into_iter().map(|(t, v)| (shown.place(t), height(v))).collect();
    let selection = g.zoom.selection().map(|s| (shown.place(s.from), shown.place(s.to)));
    let note = match pointed {
        Some(s) if shown.span() < 2.0 => format!("at {:.3} s", s.time),
        Some(s) => format!("at {:.1} s", s.time),
        None if inside.is_empty() => String::new(),
        None => format!("max {most:.0}"),
    };

    let area = Rc::new(Cell::new(Bounds::<Pixels>::default()));
    let (measured, pressed) = (area.clone(), area.clone());
    let plot = div()
        .id(("plot", value))
        .debug_selector(move || format!("plot-{value}"))
        .flex_1()
        .h_full()
        .cursor(CursorStyle::Crosshair)
        .on_mouse_down(
            MouseButton::Left,
            cx.listener(move |g, e: &MouseDownEvent, _, cx| {
                g.press_chart(Axis { left: pressed.get().left(), width: pressed.get().size.width, end }, e, cx)
            }),
        )
        .on_mouse_move(cx.listener(move |g, e: &MouseMoveEvent, _, cx| {
            let b = area.get();
            if b.size.width > px(0.) {
                g.hover = Some(shown.time((e.position.x - b.left()) / b.size.width));
                g.redraw_for_mouse(cx);
            }
        }))
        .on_hover(cx.listener(|g, inside: &bool, _, cx| {
            if !inside {
                g.hover = None;
                cx.notify();
            }
        }))
        .child(
            canvas(move |b, _, _| measured.set(b), move |b, _, window, _| paint(b, &line, mark, selection, &t, window)).size_full(),
        );
    let scale = (0..=GRID).rev().map(|i| format!("{:.0}", low + (top - low) * i as f32 / GRID as f32));
    card(&t)
        .flex()
        .flex_col()
        .flex_1()
        .min_w_0()
        .gap_2()
        .p_3()
        .child(
            div()
                .flex()
                .items_baseline()
                .gap_2()
                .child(div().flex_1().text_color(t.dim()).child(m.name))
                .child(div().text_xs().text_color(t.dim()).child(note))
                .child(div().text_lg().font_weight(FontWeight::BOLD).child(match current {
                    Some(s) => format!("{:.0} {}", s.values[value], m.unit),
                    None => format!("– {}", m.unit),
                })),
        )
        .child(
            div()
                .flex()
                .flex_1()
                .min_h_0()
                .gap_2()
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .justify_between()
                        .items_end()
                        .w(px(34.))
                        .text_xs()
                        .line_height(px(1.)) // centred on the grid lines
                        .text_color(t.dim())
                        .children(scale.map(|s| div().child(s))),
                )
                .child(plot),
        )
        .child(
            div()
                .flex()
                .justify_between()
                .pl(px(42.))
                .text_xs()
                .text_color(t.dim())
                .child(shown.label(shown.from))
                .child(shown.label(shown.to)),
        )
}
