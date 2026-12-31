//! One sensor over time. All charts share the time axis and the position of the pointer.
use crate::Gui;
use crate::color::*;
use crate::run::{Sample, nearest, thin};
use gpui::{
    Bounds, Context, FontWeight, IntoElement, MouseMoveEvent, PathBuilder, Pixels, Window, canvas, div, fill, point,
    prelude::*, px, rgb, size,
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
}
impl Metric {
    fn top(&self, samples: &[Sample], i: usize) -> f32 {
        let most = samples.iter().map(|s| s.values[i]).fold(self.high, f32::max);
        (most / self.step).ceil() * self.step
    }
}

const GRID: usize = 4;
const POINTS: usize = 240;

fn paint(bounds: Bounds<Pixels>, line: &[(f32, f32)], mark: Option<(f32, f32)>, window: &mut Window) {
    let at = |x: f32, y: f32| point(bounds.left() + bounds.size.width * x, bounds.bottom() - bounds.size.height * y);
    for i in 0..=GRID {
        let color = if i == 0 { AXIS } else { LINE };
        let origin = at(0.0, i as f32 / GRID as f32);
        window.paint_quad(fill(Bounds { origin, size: size(bounds.size.width, px(1.)) }, rgb(color)));
    }
    if let Some((x, _)) = mark {
        window.paint_quad(fill(Bounds { origin: at(x, 1.0), size: size(px(1.), bounds.size.height) }, rgb(MUTED)));
    }
    if line.len() > 1 {
        let mut path = PathBuilder::stroke(px(2.));
        path.move_to(at(line[0].0, line[0].1));
        line[1..].iter().for_each(|p| path.line_to(at(p.0, p.1)));
        if let Ok(path) = path.build() {
            window.paint_path(path, rgb(SERIES));
        }
    }
    if let Some((x, y)) = mark {
        for (d, color) in [(12.0, SURFACE), (8.0, SERIES)] {
            let origin = at(x, y) - point(px(d / 2.0), px(d / 2.0));
            window.paint_quad(fill(Bounds { origin, size: size(px(d), px(d)) }, rgb(color)).corner_radii(px(d / 2.0)));
        }
    }
}

/// `value`: which of the values of a sample.
pub fn panel(m: &Metric, value: usize, samples: &[Sample], span: f32, hover: Option<f32>, cx: &mut Context<Gui>) -> impl IntoElement + use<> {
    let (low, top) = (m.low, m.top(samples, value));
    let height = move |v: f32| ((v - low) / (top - low)).clamp(0.0, 1.0);
    let pointed = hover.and_then(|t| nearest(samples, t));
    let shown = pointed.or(samples.last());
    let mark = pointed.map(|s| (s.time / span, height(s.values[value])));
    let line: Vec<_> = thin(samples, value, span, POINTS).into_iter().map(|(t, v)| (t / span, height(v))).collect();
    let most = samples.iter().map(|s| s.values[value]).fold(f32::NEG_INFINITY, f32::max);
    let note = match pointed {
        Some(s) => format!("at {:.1} s", s.time),
        None if samples.is_empty() => String::new(),
        None => format!("max {most:.0}"),
    };

    let area = Rc::new(Cell::new(Bounds::<Pixels>::default()));
    let measured = area.clone();
    let plot = div()
        .id(("plot", value))
        .flex_1()
        .h_full()
        .on_mouse_move(cx.listener(move |g, e: &MouseMoveEvent, _, cx| {
            let b = area.get();
            if b.size.width > px(0.) {
                g.hover = Some(((e.position.x - b.left()) / b.size.width).clamp(0.0, 1.0) * span);
                cx.notify();
            }
        }))
        .on_hover(cx.listener(|g, inside: &bool, _, cx| {
            if !inside {
                g.hover = None;
                cx.notify();
            }
        }))
        .child(canvas(move |b, _, _| measured.set(b), move |b, _, window, _| paint(b, &line, mark, window)).size_full());
    let scale = (0..=GRID).rev().map(|i| format!("{:.0}", low + (top - low) * i as f32 / GRID as f32));
    div()
        .flex()
        .flex_col()
        .flex_1()
        .min_w_0()
        .gap_2()
        .p_3()
        .rounded_lg()
        .bg(rgb(SURFACE))
        .child(
            div()
                .flex()
                .items_baseline()
                .gap_2()
                .child(div().flex_1().text_color(rgb(MUTED)).child(m.name))
                .child(div().text_xs().text_color(rgb(MUTED)).child(note))
                .child(div().text_lg().font_weight(FontWeight::SEMIBOLD).child(match shown {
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
                        .text_color(rgb(MUTED))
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
                .text_color(rgb(MUTED))
                .child("0 s")
                .child(format!("{span:.0} s")),
        )
}
