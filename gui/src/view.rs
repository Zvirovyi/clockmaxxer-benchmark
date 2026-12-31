//! The screens of the window.
use crate::frame::{Header, frame};
use crate::history::{self, Kind};
use crate::nav::{Screen, Side};
use crate::run::{self, Level, Now, Order, Run};
use crate::theme::*;
use crate::widgets::{icon, icon as draw, *};
use crate::{Ended, Gui, LENGTHS, METRICS, SLIDE, chart, clock, scrollbar};
use gpui::{
    Animation, AnimationExt, AnyElement, ClickEvent, Context, Div, FontWeight, MouseButton, MouseMoveEvent, Rgba, Window, div,
    ease_in_out, prelude::*, px, rgb, uniform_list,
};

/// Width of the start menu
const MENU: f32 = 620.0;
/// Height of a test in the list of a custom run
const ROW: f32 = 45.0;
/// Height of a row of settings
const SETTING: f32 = 50.0;
/// Free space at the bottom of a screen that reaches the edge of the window
const BOTTOM: f32 = WINDOW_RADIUS;

fn sign(level: Level, t: &Theme) -> (&'static [u8], Rgba) {
    match level {
        Level::Good => (icon::CHECK, t.success),
        Level::Warning => (icon::WARNING, t.warning),
        Level::Bad => (icon::CROSS, t.error),
    }
}

impl Render for Gui {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        self.theme = Theme::new(is_dark(window.appearance()), &self.accent);
        let t = self.theme;
        let view = match self.screens.top() {
            Screen::Menu => self.menu(cx).into_any_element(),
            Screen::Charts => self.charts_view(cx).into_any_element(),
            Screen::Previous => self.previous_view(cx).into_any_element(),
            Screen::PreviousRun(i, test) => self.previous_run_view(i, test, cx),
        };
        // A new screen comes in from its side.
        let view = div().relative().flex().flex_col().flex_1().min_h_0().child(view);
        let view = match self.screens.from {
            None => view.into_any_element(),
            Some(from) => {
                let far = if from == Side::Left { -120.0 } else { 120.0 };
                let come = move |d: Div, t: f32| d.left(px(far * (1.0 - t))).opacity(t);
                let slide = Animation::new(SLIDE).with_easing(ease_in_out);
                view.with_animation(("screen", self.screens.changes), slide, come).into_any_element()
            }
        };
        let content = div()
            .flex()
            .flex_col()
            .overflow_hidden()
            // Here and not on the bar, because the pointer may leave the bar while it is dragged.
            .on_mouse_move(cx.listener(|g, e: &MouseMoveEvent, _, cx| {
                if e.pressed_button != Some(MouseButton::Left) {
                    g.drag = None; // released outside the window
                }
                if let Some(d) = &g.drag {
                    d.to(e.position.y);
                    cx.notify();
                }
                match e.pressed_button {
                    Some(MouseButton::Left) => g.drag_chart(e.position.x, cx),
                    _ => g.release_chart(cx),
                }
            }))
            .on_mouse_up(MouseButton::Left, cx.listener(|g, _, _, cx| {
                g.drag = None;
                g.release_chart(cx)
            }))
            .on_mouse_up_out(MouseButton::Left, cx.listener(|g, _, _, cx| {
                g.drag = None;
                g.release_chart(cx)
            }))
            .relative()
            .child(view)
            .children(self.toast(cx));
        let whole = div().size_full().text_color(t.fg()).text_size(px(14.5));
        let whole = whole.when_some(self.font.clone(), |d, f| d.font_family(f));
        whole.child(frame(self.header(), content, &t, window, cx))
    }
}

impl Gui {
    fn header(&self) -> Header {
        let bar = |title: String, subtitle: String, back| Header { title: title.into(), subtitle: subtitle.into(), back, remove: None };
        match self.screens.top() {
            Screen::Menu => bar("Clockmaxxer".into(), String::new(), false),
            // No way back while a run is going on: it has to be stopped first.
            Screen::Charts => bar(if self.cycle { "Cycle" } else { "Custom" }.into(), String::new(), self.run.is_none()),
            Screen::Previous => bar("Previous runs".into(), String::new(), true),
            Screen::PreviousRun(i, _) => match self.past.get(i) {
                Some(r) => Header { remove: Some(i), ..bar(r.name(), format!("{}  ·  {}", r.when, r.length), true) },
                None => bar(String::new(), String::new(), true),
            },
        }
    }

    fn toast(&self, cx: &mut Context<Self>) -> Option<impl IntoElement + use<>> {
        let (text, undo) = match (&self.removed, &self.message) {
            (Some(_), _) => ("Run removed".into(), true),
            (_, Some(m)) => (m.clone(), false),
            _ => return None,
        };
        let light = Rgba { a: 0.15, ..rgb(ON_ACCENT) };
        let undo = undo.then(|| {
            div()
                .id("undo")
                .debug_selector(|| "undo".into())
                .px_4()
                .py(px(5.))
                .rounded_full()
                .bg(light)
                .font_weight(FontWeight::BOLD)
                .cursor_pointer()
                .hover(|s| s.opacity(0.85))
                .on_click(cx.listener(|g, _: &ClickEvent, _, cx| g.undo_removal(cx)))
                .child("Undo")
        });
        let t = toast(text).when(undo.is_none(), |d| d.pr_5()).children(undo);
        Some(div().absolute().bottom(px(24.)).left_0().w_full().flex().justify_center().child(t))
    }

    // ---- start menu -----------------------------------------------------------------------------

    fn menu(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let t = self.theme;
        let (open, slides, ready) = (self.custom, self.slides, !self.pick.is_empty());
        // How far the list is open, from 0 to 1. A new number for each direction starts the animation again.
        let way = move |t: f32| if open { t } else { 1.0 - t };
        let slide = || Animation::new(SLIDE).with_easing(ease_in_out);
        let moving = |name: &'static str, d: Div, set: Box<dyn Fn(Div, f32) -> Div>| match slides {
            true => d.with_animation((name, open as usize), slide(), move |d, t| set(d, way(t))).into_any_element(),
            false => set(d, way(1.0)).into_any_element(),
        };
        // Each button only selects its kind of run: it gets the fill, and its panel slides open under it.
        let choice = |id: &'static str, label: &'static str, custom: bool, cx: &mut Context<Self>| {
            pill(id, label, ready, &t)
                .when(ready, |b| b.on_click(cx.listener(move |g, _: &ClickEvent, _, cx| g.choose(custom, cx))))
        };
        let (cycle, custom) = (choice("cycle", "Cycle", false, cx), choice("custom", "Custom", true, cx));
        let previous = pill("previous", "Previous runs", true, &t)
            .h(px(46.))
            .border_1()
            .border_color(t.border())
            .on_click(cx.listener(|g, _: &ClickEvent, _, cx| g.push(Screen::Previous, cx)));
        // The space above the settings, their rows, and the button with the space around it
        let settings = |rows: f32| 12.0 + rows * SETTING + 12.0 + 40.0 + 6.0;
        let list = self.pick.tests().len().div_ceil(2) as f32 * ROW;
        // A panel is not there at all while it is shut, except to slide. Wider than the buttons, for its shadow.
        let panel = |name: &'static str, is_open: bool, inside: Div, height: f32, set: fn(f32) -> f32| {
            (ready && (is_open || slides)).then(|| {
                let d = div().flex_none().w(px(MENU + 16.0)).overflow_hidden().child(inside.h(px(height)));
                moving(name, d, Box::new(move |d, t| d.h(px(height * set(t)))))
            })
        };
        let cycle_panel = panel("cycle-panel", !open, self.cycle_panel(cx), settings(1.0), |t| 1.0 - t);
        let custom_panel = panel("custom-panel", open, self.custom_panel(cx), 12.0 + list + settings(2.0), |t| t);
        div()
            .relative()
            .flex()
            .flex_col()
            .flex_1()
            .min_h_0()
            .pb(px(BOTTOM)) // nothing may reach into the corners
            .child(
                div()
                    .id("menu")
                    .flex()
                    .flex_col()
                    .flex_1()
                    .min_h_0()
                    .items_center()
                    .overflow_y_scroll()
                    .track_scroll(&self.menu_scroll)
                    .child(moving("space", div().flex_none(), Box::new(|d, t| d.h(px(150.0 - 132.0 * t)))))
                    .children(self.problem.clone().map(|p| div().w(px(MENU)).pb_3().text_color(t.warning).child(p)))
                    .children(self.announce.then(|| div().flex_none().w(px(MENU)).pb_3().child(self.announcement(cx))))
                    .child(moving(
                        "cycle-fill",
                        div().flex_none().w(px(MENU)).child(cycle),
                        Box::new(move |d, w| chosen(d, &t, 1.0 - w)),
                    ))
                    .children(cycle_panel)
                    .child(div().flex_none().h_3())
                    .child(moving(
                        "custom-fill",
                        div().flex_none().w(px(MENU)).child(custom),
                        Box::new(move |d, w| chosen(d, &t, w)),
                    ))
                    .children(custom_panel)
                    .child(div().flex_none().w(px(MENU)).pt(px(24.)).pb_1().child(previous)),
            )
            .child(scrollbar::bar("menu-bar", &self.menu_scroll, &t, cx).bottom(px(BOTTOM)))
    }
    /// The last run was cut off.
    fn announcement(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let t = self.theme;
        let text = self.past.first().map(|r| r.result().1).unwrap_or_default();
        card(&t)
            .flex()
            .items_center()
            .gap_3()
            .px_4()
            .py_2()
            .child(draw(icon::WARNING, 16., t.warning))
            .child(titles("The last run did not finish", text, t.dim()))
            .child(small("show", "Show", &t).on_click(cx.listener(|g, _: &ClickEvent, _, cx| {
                g.dismiss();
                g.push(Screen::Previous, cx); // where the way back leads
                g.open_run(0, cx)
            })))
            .child(small("dismiss", "Dismiss", &t).on_click(cx.listener(|g, _: &ClickEvent, _, cx| {
                g.dismiss();
                cx.notify()
            })))
    }
    fn cycle_panel(&self, cx: &mut Context<Self>) -> Div {
        let t = self.theme;
        let start = start("start-cycle", &t)
            .on_click(cx.listener(|g, _: &ClickEvent, _, cx| g.start(Order::Cycle { seconds: g.seconds }, cx)));
        let settings = card(&t).child(self.lengths(1, cx));
        div().flex().flex_col().flex_none().gap_3().pt_3().px_2().child(settings).child(start)
    }
    /// All tests, those that can run next to the chosen one, and the start button.
    fn custom_panel(&self, cx: &mut Context<Self>) -> Div {
        let t = self.theme;
        let count = self.pick.tests().len();
        let column = |first: usize, cx: &mut Context<Self>| {
            let places: Vec<usize> = (first..count).step_by(2).collect();
            let rows: Vec<_> = places.iter().enumerate().map(|(at, i)| self.test_row(*i, at, places.len(), cx)).collect();
            div().flex_1().min_w_0().child(card(&t).children(rows))
        };
        let (left, right) = (column(0, cx), column(1, cx));
        let validate = self.switch_row("validate", "Validation layer".into(), self.validate, true).on_click(cx.listener(
            |g, _: &ClickEvent, _, cx| {
                g.validate = !g.validate;
                cx.notify()
            },
        ));
        let extras: Vec<_> = self
            .pick
            .extras()
            .map(|(i, x)| {
                let allowed = self.pick.allowed(i);
                let d = self.switch_row(("extra", i), x.name.clone(), self.pick.ticked(i), allowed);
                let name = x.name.clone();
                d.debug_selector(move || format!("extra-{name}")).when(allowed, |d| {
                    d.on_click(cx.listener(move |g, _: &ClickEvent, _, cx| {
                        g.pick.toggle(i);
                        cx.notify()
                    }))
                })
            })
            .collect();
        let start = start("start", &t)
            .on_click(cx.listener(|g, _: &ClickEvent, _, cx| g.start_custom(cx)));
        div()
            .flex()
            .flex_col()
            .flex_none()
            .gap_3()
            .pt_3()
            .px_2()
            .child(div().flex().items_start().gap_3().child(left).child(right))
            .child(
                card(&t).child(self.lengths(2, cx)).child(
                    row("also", 1, 2, &t)
                        .h(px(SETTING))
                        .gap_5()
                        .child("Also run")
                        .children(extras)
                        .child(div().flex_1())
                        .child(validate),
                ),
            )
            .child(start)
    }
    fn switch_row(&self, id: impl Into<gpui::ElementId>, name: String, on: bool, active: bool) -> gpui::Stateful<Div> {
        let d = div().id(id).flex().flex_none().items_center().gap_2().child(switch(on, &self.theme)).child(name);
        if active { d.cursor_pointer() } else { d.opacity(0.5) }
    }
    /// One of all is chosen. `at`: place in its column of `count`.
    fn test_row(&self, i: usize, at: usize, count: usize, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let t = self.theme;
        let test: &run::Test = &self.pick.tests()[i];
        let (name, hover) = (test.name.clone(), t.tint(0.03));
        row(("test", i), at, count, &t)
            .debug_selector(move || format!("test-{name}"))
            .h(px(ROW))
            .cursor_pointer()
            .hover(move |s| s.bg(hover))
            .on_click(cx.listener(move |g, _: &ClickEvent, _, cx| {
                g.pick.choose(i);
                cx.notify()
            }))
            .child(radio(self.pick.chosen(i), &t))
            .child(titles(test.name.clone(), test.about.clone(), t.dim()))
    }
    /// The first row of the settings, of which there are `rows`. The same value for both kinds of run.
    fn lengths(&self, rows: usize, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let t = self.theme;
        let all: Vec<_> = LENGTHS
            .into_iter()
            .map(|n| {
                toggle(("length", n as usize), format!("{n} s"), n == self.seconds, &t)
                    .debug_selector(move || format!("length-{n}"))
                    .on_click(cx.listener(move |g, _: &ClickEvent, _, cx| {
                        g.seconds = n;
                        cx.notify()
                    }))
            })
            .collect();
        row("each", 0, rows, &t).h(px(SETTING)).child("Each test").child(div().flex_1()).child(toggles(&t, all))
    }

    // ---- charts of the run that is going on -----------------------------------------------------

    fn charts_view(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let span = self.span(if self.run.is_some() { self.seconds as f32 } else { 1.0 });
        let top = match (&self.run, &self.ended) {
            (Some(r), _) => self.now_and_next(r, cx).into_any_element(),
            (_, Some(e)) => self.result(e, cx).into_any_element(),
            _ => div().into_any_element(),
        };
        div()
            .flex()
            .flex_col()
            .flex_1()
            .min_h_0()
            .gap_3()
            .p_4()
            .child(top)
            .child(self.charts(span, cx))
            .children(self.details.then(|| self.output(cx)))
    }
    /// A test that runs or will run.
    fn test_card(&self, label: &'static str, color: Rgba, name: &str, about: &str) -> Div {
        let t = self.theme;
        card(&t)
            .flex_1()
            .min_w_0()
            .px_4()
            .py_3()
            .child(div().text_xs().font_weight(FontWeight::BOLD).text_color(color).child(label))
            .child(div().truncate().text_size(px(20.)).font_weight(FontWeight::EXTRA_BOLD).child(name.to_string()))
            // An empty line keeps its height.
            .child(div().truncate().text_color(t.dim()).child(if about.is_empty() { " ".to_string() } else { about.to_string() }))
    }
    fn now_and_next(&self, r: &Run, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let t = self.theme;
        let left = match self.measuring {
            None => "getting ready".to_string(),
            Some(t) => match (self.seconds as u64).saturating_sub(t.elapsed().as_secs()) {
                0 => "finishing".into(),
                n => format!("{n} s left"),
            },
        };
        let (name, about) = match &r.now {
            _ if r.stopping() => ("Stopping…".to_string(), "Checking for driver hangs".to_string()),
            None => ("Starting…".into(), String::new()),
            Some(_) if r.resting => ("Rest".into(), "A few seconds between two tests".into()),
            Some(n) => (n.tests.clone(), n.title.clone()),
        };
        let place = r.now.as_ref().map(|n| n.place.clone()).unwrap_or_default();
        let working = r.now.is_some() && !r.resting && !r.stopping();
        let total = format!("{} in total", clock(self.started.elapsed().as_secs()));
        let facts = [place, if working { left } else { String::new() }, total, "Esc to stop".into()];
        let facts: Vec<String> = facts.into_iter().filter(|f| !f.is_empty()).collect();
        let next = r.next.as_ref().filter(|_| !r.stopping());
        let next = next.map(|n: &Now| self.test_card("Next", t.dim(), &n.tests, &n.title));
        let stop = solid("stop", "Stop", t.destructive_bg, !r.stopping())
            .on_click(cx.listener(|g, _: &ClickEvent, _, cx| g.stop(cx)));
        div()
            .flex()
            .flex_col()
            .flex_none()
            .gap_2()
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap_3()
                    .child(self.test_card("Now", t.accent, &name, &about))
                    .children(next)
                    .child(stop),
            )
            .child(self.line(facts.join("  ·  "), cx))
    }
    fn result(&self, e: &Ended, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let t = self.theme;
        let (sign, tone) = sign(e.level, &t);
        let menu = solid("menu", "Done", t.accent_bg, true).on_click(cx.listener(|g, _: &ClickEvent, _, cx| g.back(cx)));
        div()
            .flex()
            .flex_col()
            .flex_none()
            .gap_2()
            .child(
                card(&t)
                    .flex()
                    .items_center()
                    .gap_4()
                    .px_4()
                    .py_3()
                    .child(draw(sign, 24., tone))
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .child(div().text_size(px(20.)).font_weight(FontWeight::EXTRA_BOLD).child(e.text.clone()))
                            .child(div().text_color(t.dim()).child(e.advice.clone())),
                    )
                    .child(menu),
            )
            .child(self.line(format!("Ran {}", clock(e.took)), cx))
    }
    /// Small facts above the charts, and the button for the output.
    fn line(&self, text: String, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let t = self.theme;
        let details = small("details", if self.details { "Hide details" } else { "Details" }, &t);
        div()
            .flex()
            .flex_none()
            .items_center()
            .gap_3()
            .px_1()
            .text_color(t.dim())
            .child(div().flex_1().min_w_0().truncate().child(text))
            .children((!self.phase.is_empty() && self.details).then(|| self.phase.clone()))
            .children(self.zoom.zoomed().then(|| {
                small("reset-zoom", "Reset zoom", &t).text_color(t.fg()).on_click(cx.listener(|g, _: &ClickEvent, _, cx| {
                    g.unzoom();
                    cx.notify()
                }))
            }))
            .child(details.text_color(t.fg()).on_click(cx.listener(|g, _: &ClickEvent, _, cx| {
                g.details = !g.details;
                cx.notify()
            })))
    }
    /// The end of the time axis: as long as the test was meant to be, or longer if it takes longer.
    fn span(&self, least: f32) -> f32 {
        self.samples.last().map_or(0.0, |s| s.time).max(least)
    }
    fn charts(&self, span: f32, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let row = |a: usize, b: usize, cx: &mut Context<Self>| {
            let charts = [a, b].map(|i| chart::panel(&METRICS[i], i, self, span, cx));
            div().flex().flex_1().min_h_0().gap_3().children(charts)
        };
        let (top, bottom) = (row(0, 1, cx), row(2, 3, cx));
        div().flex().flex_col().flex_1().min_h_0().gap_3().child(top).child(bottom)
    }
    fn output(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let t = self.theme;
        let text = div()
            .id("log")
            .size_full()
            .overflow_scroll()
            .track_scroll(&self.log_scroll)
            .font_family(self.fixed_width.clone())
            .text_xs()
            .children(self.log.iter().map(|l| {
                // Empty lines keep their height.
                let line = if l.is_empty() { " ".into() } else { l.clone() };
                div().whitespace_nowrap().child(line)
            }));
        let bar = scrollbar::bar("log-bar", &self.log_scroll, &t, cx);
        let inside = div().relative().size_full().child(text).child(bar);
        card(&t).h(px(200.)).flex_none().p_3().child(inside)
    }

    // ---- previous runs --------------------------------------------------------------------------

    fn previous_view(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let t = self.theme;
        let count = self.past.len();
        let rows: Vec<_> = self
            .past
            .iter()
            .enumerate()
            .map(|(i, r)| {
                let (level, text) = r.result();
                let (sign, tone) = sign(level, &t);
                let hover = t.tint(0.03);
                row(("run", i), i, count, &t)
                    .debug_selector(move || format!("run-{i}"))
                    .h(px(54.))
                    .cursor_pointer()
                    .hover(move |s| s.bg(hover))
                    .on_click(cx.listener(move |g, _: &ClickEvent, _, cx| g.open_run(i, cx)))
                    .child(draw(sign, 16., tone))
                    .child(titles(r.name(), text, if level == Level::Good { t.dim() } else { tone }))
                    .child(div().flex_none().child(r.length.to_string()))
                    .child(div().w(px(160.)).flex_none().text_right().text_color(t.dim()).child(r.when.clone()))
                    .child(
                        icon_button(("remove", i), icon::TRASH, &t).debug_selector(move || format!("remove-{i}")).on_click(
                            cx.listener(move |g, _: &ClickEvent, _, cx| {
                                cx.stop_propagation(); // or it would open the run
                                g.remove_run(i, cx)
                            }),
                        ),
                    )
                    .child(draw(icon::NEXT, 16., t.dim()))
            })
            .collect();
        let empty = div().pt_8().text_center().text_color(t.dim()).child("No runs yet");
        let list = div().id("runs").size_full().overflow_y_scroll().track_scroll(&self.past_scroll).child(
            div().flex().flex_col().items_center().p_4().child(
                div().w_full().max_w(px(900.)).map(|d| if count == 0 { d.child(empty) } else { d.child(card(&t).children(rows)) }),
            ),
        );
        let bar = scrollbar::bar("runs-bar", &self.past_scroll, &t, cx);
        let inside = div().relative().flex_1().min_h_0().child(list).child(bar);
        div().flex().flex_col().flex_1().min_h_0().pb(px(BOTTOM)).child(inside)
    }
    pub fn previous_run_view(&self, i: usize, shown: usize, cx: &mut Context<Self>) -> AnyElement {
        let Some(r) = self.past.get(i) else { return div().into_any_element() };
        let t = self.theme;
        let (level, text) = r.result();
        let (sign, tone) = sign(level, &t);
        let advice = r.advice();
        let result = card(&t)
            .flex()
            .flex_none()
            .items_center()
            .gap_4()
            .px_4()
            .py_3()
            .child(draw(sign, 20., tone))
            .child(
                div()
                    .flex_1()
                    .min_w_0()
                    .child(div().font_weight(FontWeight::BOLD).child(text))
                    .child(div().text_color(t.dim()).child(advice)),
            );
        // Newest first: a run ends with the test that failed, so that one is on top.
        let count = r.tests.len();
        let rows = uniform_list(
            "tests",
            count,
            cx.processor(move |g: &mut Gui, range: std::ops::Range<usize>, _, cx| {
                range.filter_map(|row| g.previous_test(i, count - 1 - row, shown, cx)).collect::<Vec<_>>()
            }),
        )
        .size_full()
        .track_scroll(&self.tests_scroll);
        let list = self.tests_scroll.0.borrow().base_handle.clone();
        let bar = scrollbar::bar("tests-bar", &list, &t, cx);
        let list = (count > 1).then(|| {
            // The space around the rows keeps them out of the corners.
            card(&t).flex_none().w(px(280.)).py(px(6.)).pl(px(6.)).child(div().relative().size_full().child(rows).child(bar))
        });
        let test = r.tests.get(shown).map(|t| {
            let round = if t.round > 0 && r.kind == Kind::Cycle { format!("  ·  Round {}", t.round) } else { String::new() };
            format!("Test {}: {}{round}  ·  {}  ·  {}", t.number, t.tests, t.length, t.result().1)
        });
        div()
            .flex()
            .flex_col()
            .flex_1()
            .min_h_0()
            .gap_3()
            .p_4()
            .child(result)
            .child(
                div().flex().flex_1().min_h_0().gap_3().children(list).child(
                    div()
                        .flex()
                        .flex_col()
                        .flex_1()
                        .min_w_0()
                        .gap_3()
                        .child(self.line(test.unwrap_or_else(|| "No test had started".into()), cx))
                        .child(self.charts(self.span(1.0), cx))
                        .children((self.details && !self.log.is_empty()).then(|| self.output(cx))),
                ),
            )
            .into_any_element()
    }
    fn previous_test(&self, i: usize, test: usize, shown: usize, cx: &mut Context<Self>) -> Option<impl IntoElement + use<>> {
        let t = self.theme;
        let x: &history::Test = self.past.get(i)?.tests.get(test)?;
        let (level, text) = x.result();
        let (sign, tone) = sign(level, &t);
        let bad = level != Level::Good;
        let about = if bad { format!("{text}, {}", x.length) } else { x.length.to_string() };
        let (hover, chosen) = (t.tint(0.07), t.tint(0.1));
        Some(
            div()
                .id(("past-test", test))
                .debug_selector(move || format!("past-test-{test}"))
                .flex()
                .items_center()
                .gap_3()
                .h(px(48.))
                .w(px(262.))
                .px_3()
                .rounded(px(ROW_RADIUS))
                .cursor_pointer()
                .map(|s| if test == shown { s.bg(chosen) } else { s.hover(move |s| s.bg(hover)) })
                .on_click(cx.listener(move |g, _: &ClickEvent, _, cx| g.open_test(i, test, cx)))
                .child(draw(sign, 16., tone))
                .child(titles(format!("{}. {}", x.number, x.tests), about, if bad { tone } else { t.dim() })),
        )
    }
}
