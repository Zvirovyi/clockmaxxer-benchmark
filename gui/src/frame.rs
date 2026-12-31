//! The header bar, and the edge of the window where a program draws it itself, as on GNOME with Wayland: rounded corners, a
//! shadow, the buttons of the window and edges to resize it. Elsewhere the desktop draws the frame.
//!
//! gpui only cuts off content along straight lines. So nothing may be drawn in the corners: the header bar is round itself, and
//! the screens keep `WINDOW_RADIUS` free at the bottom.
use crate::Gui;
use crate::theme::*;
use crate::widgets::{icon, icon as draw, icon_button};
use gpui::{
    AnyElement, App, ClickEvent, Context, CursorStyle, Decorations, Div, FontWeight, MouseButton, MouseDownEvent,
    MouseMoveEvent, ResizeEdge, SharedString, Tiling, Window, WindowButton, WindowButtonLayout, div, prelude::*, px, rgba,
};

/// Room for the shadow around the window, which is also where the mouse can resize it
const SHADOW: f32 = 18.0;
/// Of the resize edges, along each side of a corner
const CORNER: f32 = 32.0;

/// What a screen shows in the header bar.
pub struct Header {
    pub title: SharedString,
    /// Empty = none
    pub subtitle: SharedString,
    pub back: bool,
    /// Number of the run that can be removed
    pub remove: Option<usize>,
}

/// A side at the edge of the monitor or beside another window has no shadow, and its corners are square. That is so on all sides
/// of a window that is maximized or full screen.
fn round(t: Tiling) -> [bool; 4] {
    [!(t.top || t.left), !(t.top || t.right), !(t.bottom || t.right), !(t.bottom || t.left)]
}
fn rounded(d: Div, t: Tiling, radius: f32) -> Div {
    let [top_left, top_right, bottom_right, bottom_left] = round(t);
    d.when(top_left, |d| d.rounded_tl(px(radius)))
        .when(top_right, |d| d.rounded_tr(px(radius)))
        .when(bottom_right, |d| d.rounded_br(px(radius)))
        .when(bottom_left, |d| d.rounded_bl(px(radius)))
}

/// Puts the content of the window into its frame.
pub fn frame(header: Header, content: Div, theme: &Theme, window: &mut Window, cx: &mut Context<Gui>) -> AnyElement {
    let Decorations::Client { tiling: t } = window.window_decorations() else {
        // The desktop shows the title of the program, so the start menu needs no bar.
        let bar = header.back.then(|| header_bar(header, None, theme, window, cx));
        let all = div().flex().flex_col().size_full().bg(theme.window);
        return all.children(bar).child(content.flex_1().min_h_0()).into_any_element();
    };
    window.set_client_inset(px(SHADOW));
    let inside = rounded(div(), t, WINDOW_RADIUS)
        .flex()
        .flex_col()
        .size_full()
        .bg(theme.window)
        .when(!t.is_tiled(), |d| d.border_1().border_color(rgba(0xffffff12)).shadow(window_shadow()))
        .overflow_hidden()
        .child(header_bar(header, Some(t), theme, window, cx))
        .child(content.flex_1().min_h_0());
    div()
        .relative()
        .size_full()
        .when(!t.top, |d| d.pt(px(SHADOW)))
        .when(!t.bottom, |d| d.pb(px(SHADOW)))
        .when(!t.left, |d| d.pl(px(SHADOW)))
        .when(!t.right, |d| d.pr(px(SHADOW)))
        .child(inside)
        .children(edges(t))
        .into_any_element()
}

/// Strips in the shadow to resize the window. Each has its own mouse pointer, so moving over them does not redraw anything.
fn edges(t: Tiling) -> Vec<Div> {
    use ResizeEdge as E;
    let strip = |edge: ResizeEdge, cursor: CursorStyle| {
        div().absolute().cursor(cursor).on_mouse_down(MouseButton::Left, move |_, window, cx| {
            window.start_window_resize(edge);
            cx.stop_propagation();
        })
    };
    let (thin, corner) = (px(SHADOW), px(CORNER));
    let (up, side) = (CursorStyle::ResizeUpDown, CursorStyle::ResizeLeftRight);
    let (falling, rising) = (CursorStyle::ResizeUpLeftDownRight, CursorStyle::ResizeUpRightDownLeft);
    let mut all = Vec::new();
    if !t.top {
        all.push(strip(E::Top, up).top_0().left_0().w_full().h(thin));
    }
    if !t.bottom {
        all.push(strip(E::Bottom, up).bottom_0().left_0().w_full().h(thin));
    }
    if !t.left {
        all.push(strip(E::Left, side).left_0().top_0().h_full().w(thin));
    }
    if !t.right {
        all.push(strip(E::Right, side).right_0().top_0().h_full().w(thin));
    }
    // Over the ends of the strips. Two for each corner, so that they stay in the shadow and off the header bar.
    let [top_left, top_right, bottom_right, bottom_left] = round(t);
    let both = |d: fn(Div) -> Div, edge, cursor| {
        [d(strip(edge, cursor)).w(corner).h(thin), d(strip(edge, cursor)).w(thin).h(corner)]
    };
    if top_left {
        all.extend(both(|d| d.top_0().left_0(), E::TopLeft, falling));
    }
    if top_right {
        all.extend(both(|d| d.top_0().right_0(), E::TopRight, rising));
    }
    if bottom_right {
        all.extend(both(|d| d.bottom_0().right_0(), E::BottomRight, falling));
    }
    if bottom_left {
        all.extend(both(|d| d.bottom_0().left_0(), E::BottomLeft, rising));
    }
    all
}

/// The buttons at the left and right end, as the desktop is set up. All of them at the right if that is not known.
fn buttons(layout: Option<WindowButtonLayout>) -> [Vec<WindowButton>; 2] {
    let layout = layout.map(|l| [l.left, l.right].map(|side| side.into_iter().flatten().collect::<Vec<_>>()));
    let all = || [vec![], vec![WindowButton::Minimize, WindowButton::Maximize, WindowButton::Close]];
    // Without a way to close it, the bar would be of little use.
    layout.filter(|l| l.iter().flatten().any(|b| *b == WindowButton::Close)).unwrap_or_else(all)
}

/// `edge`: None = the desktop draws the title bar with the buttons, and this is just the way back.
fn header_bar(h: Header, edge: Option<Tiling>, t: &Theme, window: &Window, cx: &mut Context<Gui>) -> impl IntoElement + use<> {
    let [left, right] = if edge.is_some() { buttons(cx.button_layout()) } else { [vec![], vec![]] };
    let (maximized, can, theme) = (window.is_maximized(), window.window_controls(), *t);
    let group = |side: Vec<WindowButton>| {
        div().flex().flex_1().items_center().gap(px(6.)).children(side.into_iter().filter_map(move |b| match b {
            WindowButton::Minimize if !can.minimize => None,
            WindowButton::Maximize if !can.maximize => None,
            b => Some(button(b, maximized, &theme)),
        }))
    };
    let hover = t.tint(0.07);
    let back = h.back.then(|| {
        div()
            .id("back")
            .debug_selector(|| "back".into())
            .flex()
            .items_center()
            .justify_center()
            .size(px(34.))
            .rounded(px(ROW_RADIUS))
            .cursor_pointer()
            .hover(move |s| s.bg(hover))
            .on_mouse_down(MouseButton::Left, |_, _, cx| cx.stop_propagation())
            .on_click(cx.listener(|g, _: &ClickEvent, _, cx| g.back(cx)))
            .child(draw(icon::BACK, 16., t.fg()))
    });
    let remove = h.remove.map(|i| {
        icon_button("remove", icon::TRASH, t)
            .debug_selector(|| "remove".into())
            .on_mouse_down(MouseButton::Left, |_, _, cx| cx.stop_propagation())
            .on_click(cx.listener(move |g, _: &ClickEvent, _, cx| {
                g.back(cx);
                g.remove_run(i, cx)
            }))
    });
    let square = Tiling::tiled();
    // One less than the window, whose border is outside of it.
    rounded(div(), edge.map_or(square, |t| Tiling { bottom: true, ..t }), WINDOW_RADIUS - 1.0)
        .id("header")
        .flex()
        .flex_none()
        .items_center()
        .h(px(HEADERBAR))
        .px(px(7.))
        .bg(t.headerbar)
        .border_b_1()
        .border_color(t.headerbar_shade)
        .child(group(left).children(back))
        .child(
            div()
                .flex()
                .flex_col()
                .flex_none()
                .items_center()
                .px_3()
                .child(div().font_weight(FontWeight::BOLD).child(h.title))
                .when(!h.subtitle.is_empty(), |d| d.child(div().text_xs().text_color(t.dim()).child(h.subtitle.clone()))),
        )
        .child(div().flex().flex_1().items_center().justify_end().children(remove).child(group(right).flex_none()))
        .when(edge.is_some(), |d| {
            // The desktop takes over the mouse once the window moves, so only then, or a double click would not arrive.
            d.on_mouse_down(MouseButton::Left, cx.listener(|g, _: &MouseDownEvent, _, _| g.grabbed = true))
                .on_mouse_up(MouseButton::Left, cx.listener(|g, _, _, _| g.grabbed = false))
                .on_mouse_move(cx.listener(|g, e: &MouseMoveEvent, window, _| {
                    if std::mem::take(&mut g.grabbed) && e.pressed_button == Some(MouseButton::Left) {
                        window.start_window_move();
                    }
                }))
                .on_click(|e: &ClickEvent, window, _| {
                    if e.click_count() == 2 {
                        window.zoom_window();
                    }
                })
                .on_mouse_down(MouseButton::Right, |e, window, _| window.show_window_menu(e.position))
        })
}
fn button(b: WindowButton, maximized: bool, t: &Theme) -> impl IntoElement + use<> {
    let (id, sign, act): (_, _, fn(&mut Window, &mut App)) = match b {
        WindowButton::Minimize => ("minimize", icon::MINIMIZE, |w, _| w.minimize_window()),
        WindowButton::Maximize => {
            ("maximize", if maximized { icon::RESTORE } else { icon::MAXIMIZE }, |w, _| w.zoom_window())
        }
        // Drops a running benchmark's input, as any other way to close the window, and so ends its test.
        WindowButton::Close => ("close", icon::CROSS, |w, _| w.remove_window()),
    };
    let (rest, hover) = (t.tint(0.1), t.tint(0.15));
    div()
        .id(id)
        .debug_selector(move || id.into())
        .flex()
        .flex_none()
        .items_center()
        .justify_center()
        .size(px(24.))
        .mx(px(5.))
        .rounded_full()
        .bg(rest)
        .cursor_pointer()
        .hover(move |s| s.bg(hover))
        .on_mouse_down(MouseButton::Left, |_, _, cx| cx.stop_propagation())
        .on_click(move |_, window, cx| {
            cx.stop_propagation(); // two quick clicks are no double click on the bar
            act(window, cx)
        })
        .child(draw(sign, 12., t.fg()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn corners_are_square_where_the_window_touches_something() {
        let t = |top, left, right, bottom| Tiling { top, left, right, bottom };
        assert_eq!(round(t(false, false, false, false)), [true; 4]);
        assert_eq!(round(Tiling::tiled()), [false; 4], "maximized");
        // The left half of the monitor
        assert_eq!(round(t(true, true, false, true)), [false; 4]);
        assert_eq!(round(t(false, true, false, false)), [false, true, true, false]);
        assert!(edges(Tiling::tiled()).is_empty());
        assert_eq!(edges(t(false, false, false, false)).len(), 12);
        assert_eq!(edges(t(true, true, false, true)).len(), 1, "only the free side can be moved");
    }
    #[test]
    fn buttons_follow_the_desktop() {
        use WindowButton::*;
        let layout = |left, right| Some(WindowButtonLayout { left, right });
        assert_eq!(buttons(None), [vec![], vec![Minimize, Maximize, Close]]);
        assert_eq!(buttons(layout([None; 3], [Some(Close), None, None])), [vec![], vec![Close]]);
        assert_eq!(buttons(layout([Some(Close), Some(Minimize), None], [None; 3])), [vec![Close, Minimize], vec![]]);
        assert_eq!(buttons(layout([None; 3], [None; 3]))[1].len(), 3, "there is always a way to close it");
    }
}
