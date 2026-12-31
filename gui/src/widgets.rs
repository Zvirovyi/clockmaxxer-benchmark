//! The widgets of the window, in the look of libadwaita. The icons are drawn here, in its style.
use crate::theme::*;
use gpui::{Div, FontWeight, IntoElement, Rgba, SharedString, Stateful, Svg, div, prelude::*, px, rgb, svg};

pub mod icon {
    macro_rules! line {
        ($d:literal) => {
            concat!(
                r#"<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 16 16"><path d=""#,
                $d,
                r#"" fill="none" stroke="black" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>"#
            )
            .as_bytes()
        };
    }
    pub const BACK: &[u8] = line!("M10 3 L5 8 L10 13");
    pub const NEXT: &[u8] = line!("M6 3 L11 8 L6 13");
    pub const CHECK: &[u8] = line!("M3 8.5 L6.5 12 L13 4.5");
    pub const CROSS: &[u8] = line!("M4 4 L12 12 M12 4 L4 12");
    pub const TRASH: &[u8] = line!("M3 4.5 L13 4.5 M6 4.5 L6 2.5 L10 2.5 L10 4.5 M4.5 4.5 L5 13.5 L11 13.5 L11.5 4.5");
    pub const PLAY: &[u8] = br#"<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 16 16"><path d="M4 2.5 L13 8 L4 13.5 Z" fill="black" stroke="black" stroke-width="1.5" stroke-linejoin="round"/></svg>"#;
    pub const WARNING: &[u8] = line!("M8 2.5 L14 13.5 L2 13.5 Z M8 7 L8 9.5 M8 11.4 L8 11.5");
    pub const MINIMIZE: &[u8] = line!("M4 11 L12 11");
    pub const MAXIMIZE: &[u8] = line!("M4 4 L12 4 L12 12 L4 12 Z");
    pub const RESTORE: &[u8] = line!("M3 6 L10 6 L10 13 L3 13 Z M6 3 L13 3 L13 10");
}
pub fn icon(data: &'static [u8], size: f32, color: Rgba) -> Svg {
    svg().data(data).flex_none().size(px(size)).text_color(color)
}

/// A large button with round ends. `filled` gives it its color.
pub fn pill(id: &'static str, label: &'static str, active: bool, t: &Theme) -> Stateful<Div> {
    let hover = t.tint(0.07);
    div()
        .id(id)
        .debug_selector(move || id.into())
        .flex()
        .flex_none()
        .items_center()
        .justify_center()
        .h(px(52.))
        .px_8()
        .rounded_full()
        .text_size(px(16.))
        .font_weight(FontWeight::BOLD)
        .child(label)
        .map(|b| if active { b.cursor_pointer().hover(move |s| s.bg(hover)) } else { b.opacity(0.5) })
}
/// Between an outline (0) and the gray fill of a button that is chosen (1). Not in the accent color, which is for what starts
/// something.
pub fn chosen(d: Div, t: &Theme, way: f32) -> Div {
    d.rounded_full().border_1().border_color(t.tint(0.15 * (1.0 - way))).bg(t.tint(0.3 * way))
}
/// Starts a run: narrow and in the accent color.
pub fn start(id: &'static str, t: &Theme) -> Stateful<Div> {
    div()
        .id(id)
        .debug_selector(move || id.into())
        .flex()
        .items_center()
        .justify_center()
        .gap_2()
        .w(px(200.))
        .h(px(40.))
        .rounded_full()
        .bg(t.accent_bg)
        .text_color(rgb(ON_ACCENT))
        .font_weight(FontWeight::BOLD)
        .cursor_pointer()
        .hover(|s| s.opacity(0.9))
        .child(icon(icon::PLAY, 14., rgb(ON_ACCENT)))
        .child("Start")
        .flex_none()
        .self_center()
}
/// A button that is always filled.
pub fn solid(id: &'static str, label: &'static str, color: Rgba, active: bool) -> Stateful<Div> {
    div()
        .id(id)
        .debug_selector(move || id.into())
        .flex()
        .flex_none()
        .items_center()
        .justify_center()
        .h(px(40.))
        .px_8()
        .rounded_full()
        .bg(color)
        .text_color(rgb(ON_ACCENT))
        .font_weight(FontWeight::BOLD)
        .child(label)
        .map(|b| if active { b.cursor_pointer().hover(|s| s.opacity(0.9)) } else { b.opacity(0.5) })
}
/// A small gray button.
pub fn small(id: &'static str, label: impl Into<SharedString>, t: &Theme) -> Stateful<Div> {
    let (rest, hover) = (t.tint(0.1), t.tint(0.15));
    div()
        .id(id)
        .debug_selector(move || id.into())
        .flex_none()
        .px_3()
        .py_1()
        .rounded(px(ROW_RADIUS))
        .bg(rest)
        .font_weight(FontWeight::BOLD)
        .cursor_pointer()
        .hover(move |s| s.bg(hover))
        .child(label.into())
}

/// A round button with only an icon.
pub fn icon_button(id: impl Into<gpui::ElementId>, data: &'static [u8], t: &Theme) -> Stateful<Div> {
    let hover = t.tint(0.1);
    div()
        .id(id)
        .flex()
        .flex_none()
        .items_center()
        .justify_center()
        .size(px(32.))
        .rounded_full()
        .cursor_pointer()
        .hover(move |s| s.bg(hover))
        .child(icon(data, 16., t.dim()))
}
/// A short message over the bottom of the window. The same in light and dark, as in libadwaita.
pub fn toast(text: SharedString) -> Div {
    div()
        .flex()
        .items_center()
        .gap_3()
        .pl_5()
        .pr_2()
        .h(px(46.))
        .rounded_full()
        .bg(rgb(0x505053))
        .text_color(rgb(ON_ACCENT))
        .shadow(card_shadow())
        .child(text)
}

/// A surface for a chart, a list or a message.
pub fn card(t: &Theme) -> Div {
    div().rounded(px(CARD_RADIUS)).bg(t.card).shadow(card_shadow())
}
/// A row of a boxed list. The first and last one follow its corners.
pub fn row(id: impl Into<gpui::ElementId>, i: usize, count: usize, t: &Theme) -> Stateful<Div> {
    let (first, last, shade) = (i == 0, i + 1 == count, t.card_shade);
    div()
        .id(id)
        .flex()
        .flex_none()
        .items_center()
        .gap_3()
        .px_3()
        .when(first, |d| d.rounded_t(px(CARD_RADIUS)))
        .when(last, |d| d.rounded_b(px(CARD_RADIUS)))
        .when(!last, |d| d.border_b_1().border_color(shade))
}
/// The title of a row, and a smaller line under it.
pub fn titles(title: impl Into<SharedString>, about: impl Into<SharedString>, color: Rgba) -> Div {
    div()
        .flex_1()
        .min_w_0()
        .child(div().truncate().child(title.into()))
        .child(div().truncate().text_xs().text_color(color).child(about.into()))
}

/// One of several is on.
pub fn radio(on: bool, t: &Theme) -> Div {
    let d = div().flex().flex_none().items_center().justify_center().size(px(20.)).rounded_full();
    match on {
        true => d.bg(t.accent_bg).child(div().size(px(8.)).rounded_full().bg(rgb(ON_ACCENT))),
        false => d.border_2().border_color(t.border()),
    }
}
/// A bit smaller than in libadwaita, because three stand side by side.
pub fn switch(on: bool, t: &Theme) -> Div {
    div()
        .flex()
        .flex_none()
        .w(px(38.))
        .h(px(22.))
        .p(px(3.))
        .rounded_full()
        .bg(if on { t.accent_bg } else { t.border() })
        .when(on, |d| d.justify_end())
        .child(div().size(px(16.)).rounded_full().bg(rgb(0xffffff)).shadow(card_shadow()))
}
/// Joined buttons, one of which is on.
pub fn toggles(t: &Theme, children: impl IntoIterator<Item = impl IntoElement>) -> Div {
    div().flex().flex_none().gap(px(2.)).p(px(3.)).rounded(px(ROW_RADIUS)).bg(t.tint(0.1)).children(children)
}
pub fn toggle(id: impl Into<gpui::ElementId>, label: String, on: bool, t: &Theme) -> Stateful<Div> {
    let (active, hover) = (t.active_toggle, t.tint(0.07));
    div()
        .id(id)
        .flex_none()
        .px_3()
        .py(px(3.))
        .rounded(px(ROW_RADIUS - 3.0))
        .cursor_pointer()
        .map(|d| if on { d.bg(active).shadow(card_shadow()) } else { d.hover(move |s| s.bg(hover)) })
        .child(label)
}
