//! Window for clockmaxxer: run all tests in cycle mode or single ones, watch the sensors, read the verdict, look at past runs.
//!
//! The tests run as separate processes through the normal `clockmaxxer run`, so its lock, game check and hang check apply.
//! This window is drawn by the same GPU that is being tested, so it is redrawn only twice a second during a run.
#![cfg_attr(windows, windows_subsystem = "windows")]
mod chart;
mod check;
mod history;
mod pick;
mod run;
mod scrollbar;

use chart::Metric;
use check::{After, Check, STEPS};
use history::Past;
use pick::{Group, Pick};
use gpui::{
    App, Bounds, ClickEvent, Context, Decorations, FontWeight, MouseButton, MouseMoveEvent, Rgba, ScrollHandle, SharedString,
    Subscription, TitlebarOptions, Window, WindowBounds, WindowDecorations, WindowOptions, div, prelude::*, px, rgb, size,
};
use run::{Level, Run, Sample, Settings};
use std::path::PathBuf;
use std::time::{Duration, Instant};

pub mod color {
    pub const PAGE: u32 = 0x101010;
    pub const SURFACE: u32 = 0x191919;
    pub const RAISED: u32 = 0x262626;
    pub const LINE: u32 = 0x303030;
    pub const AXIS: u32 = 0x474747;
    pub const TEXT: u32 = 0xefefef;
    pub const MUTED: u32 = 0x9c9c9c;
    pub const SERIES: u32 = 0x338ced;
    pub const ACTION: u32 = 0x1b64be;
    pub const GOOD: u32 = 0x0aac23;
    pub const WARNING: u32 = 0xfbb315;
    pub const CRITICAL: u32 = 0xdc3c3d;
}
use color::*;

const LENGTHS: [u32; 5] = [10, 30, 60, 120, 180];
const METRICS: [Metric; 4] = [
    Metric { name: "Core clock", unit: "MHz", low: 0.0, high: 4000.0, step: 1000.0 },
    Metric { name: "Core voltage", unit: "mV", low: 0.0, high: 1200.0, step: 400.0 },
    Metric { name: "Board power", unit: "W", low: 0.0, high: 400.0, step: 200.0 },
    Metric { name: "Hotspot", unit: "°C", low: 20.0, high: 100.0, step: 20.0 },
];
const LOG_LINES: usize = 400;
const REDRAW: Duration = Duration::from_millis(500);
/// Looks between two steps of cycle mode: 5 seconds for the card to come to rest.
const GAP: u32 = 10;
/// Rows in the list, older logs included. How many runs are kept is up to the benchmark.
const PAST_ROWS: usize = 100;

#[derive(Clone, Copy, PartialEq)]
enum Tab {
    Check,
    Single,
    Past,
}

struct Gui {
    program: Option<PathBuf>,
    pick: Pick,
    seconds: u32,
    validate: bool,
    tab: Tab,
    run: Option<Run>,
    /// Cycle mode, while it runs
    check: Option<Check>,
    check_seconds: u32,
    check_started: Instant,
    /// Looks left until the next step
    gap: u32,
    /// The step cycle mode ended at, if that one failed
    failed_step: Option<usize>,
    /// What the result means or what to do now
    advice: SharedString,
    details: bool,
    logs: Option<PathBuf>,
    past: Vec<Past>,
    shown_past: Option<usize>,
    /// The newest run was cut off, and the user does not know yet.
    announce: bool,
    started: Instant,
    /// When the time of the test began, after its setup
    measuring: Option<Instant>,
    running_test: SharedString,
    phase: SharedString,
    samples: Vec<Sample>,
    log: Vec<SharedString>,
    log_scroll: ScrollHandle,
    /// One for each page
    page_scroll: [ScrollHandle; 3],
    drag: Option<scrollbar::Drag>,
    status: (Option<Level>, SharedString),
    /// Time under the mouse pointer, the same in all charts
    hover: Option<f32>,
    fixed_width: SharedString,
    _keys: Subscription,
}

impl Gui {
    fn new(program: Option<PathBuf>, cx: &mut Context<Self>) -> Gui {
        let found = match &program {
            Some(p) => run::list_tests(p),
            None => Err("clockmaxxer was not found. Build it with: cargo build --release".into()),
        };
        let (tests, status) = match found {
            Ok(t) => (t, (None, "Ready".into())),
            Err(e) => (Vec::new(), (Some(Level::Warning), e.into())),
        };
        cx.spawn(async move |this, cx| {
            loop {
                cx.background_executor().timer(REDRAW).await;
                if this.update(cx, |gui, cx| gui.look(cx)).is_err() {
                    break;
                }
            }
        })
        .detach();
        let this = cx.weak_entity();
        let keys = cx.intercept_keystrokes(move |e, _, cx| {
            if e.keystroke.key == "escape" {
                let _ = this.update(cx, |gui, cx| gui.stop(cx));
            }
        });
        let logs = program.as_deref().and_then(run::logs_folder);
        let mut gui = Gui {
            program,
            pick: Pick::new(tests),
            seconds: 60,
            validate: false,
            tab: Tab::Check,
            run: None,
            check: None,
            check_seconds: 60,
            check_started: Instant::now(),
            gap: 0,
            failed_step: None,
            advice: "".into(),
            details: false,
            logs,
            past: Vec::new(),
            shown_past: None,
            announce: false,
            started: Instant::now(),
            measuring: None,
            running_test: "".into(),
            phase: "".into(),
            samples: Vec::new(),
            log: Vec::new(),
            log_scroll: ScrollHandle::new(),
            page_scroll: Default::default(),
            drag: None,
            status,
            hover: None,
            fixed_width: fixed_width_font(&cx.text_system().all_font_names()),
            _keys: keys,
        };
        gui.read_past();
        if gui.past.first().is_some_and(|p| !p.seen && p.explain().is_some()) {
            gui.announce = true;
            gui.show_past(0, cx);
        }
        gui
    }
    fn read_past(&mut self) {
        self.past = self.logs.as_deref().map(history::list).unwrap_or_default();
        self.past.truncate(PAST_ROWS);
        self.shown_past = None;
    }
    fn busy(&self) -> bool {
        self.run.is_some() || self.check.is_some()
    }
    /// Puts the saved graphs and reports of a past run in place of the live ones.
    fn show_past(&mut self, i: usize, cx: &mut Context<Self>) {
        let Some(p) = self.past.get(i).filter(|_| !self.busy()) else { return };
        let (samples, phase) = p.samples();
        let (level, text) = p.result();
        self.log = p.reports().into_iter().map(SharedString::from).collect();
        self.samples = samples;
        self.status = (Some(level), text.into());
        let mut names = p.tests.clone();
        if let Some(part) = &p.part_of {
            names = format!("{names} · {part}");
        }
        if let (Some(_), Some(ph)) = (p.explain(), phase) {
            names = format!("{names} · last phase {ph}");
        }
        self.running_test = format!("{names} · {}", p.when).into();
        self.advice = p.explain().unwrap_or_default().into();
        self.failed_step = None;
        self.shown_past = Some(i);
        self.hover = None;
        self.tab = Tab::Past;
        cx.notify();
    }
    fn dismiss(&mut self, cx: &mut Context<Self>) {
        if std::mem::take(&mut self.announce)
            && let Some(p) = self.past.first_mut()
        {
            p.mark_seen();
        }
        cx.notify();
    }
    /// Takes in what the benchmark did since the last look. Does not redraw while nothing runs.
    fn look(&mut self, cx: &mut Context<Self>) {
        if self.run.is_none() && self.check.is_some() {
            self.gap = self.gap.saturating_sub(1);
            if self.gap == 0 {
                self.start_step(cx);
            }
            cx.notify();
        }
        let Some(run) = &mut self.run else { return };
        let news = run.news();
        if !news.lines.is_empty() {
            self.log.extend(news.lines.into_iter().map(SharedString::from));
            let extra = self.log.len().saturating_sub(LOG_LINES);
            self.log.drain(..extra);
            self.log_scroll.scroll_to_bottom();
        }
        self.samples.extend(news.samples);
        if let Some(p) = news.phase {
            self.phase = p.into();
        }
        if news.measuring && self.measuring.is_none() {
            self.measuring = Some(Instant::now());
        }
        if let Some(code) = news.exit {
            self.run = None;
            self.read_past();
            match self.check.as_mut().map(|c| (c.step, c.finished(code))) {
                None => {
                    let (level, text) = run::verdict(code);
                    self.status = (Some(level), text.into());
                    self.advice = if level == Level::Bad { check::ADVICE.into() } else { "".into() };
                }
                Some((_, After::Next)) => {
                    self.gap = GAP;
                    self.status = (None, "Short pause before the next step".into());
                }
                Some((step, over)) => {
                    let failed = matches!(over, After::Over(Level::Bad | Level::Warning, ..));
                    self.end_check(over, failed.then_some(step), cx);
                }
            }
        }
        cx.notify();
    }
    fn end_check(&mut self, over: After, failed: Option<usize>, cx: &mut Context<Self>) {
        let After::Over(level, text, advice) = over else { return };
        self.check = None;
        self.failed_step = failed;
        self.status = (Some(level), text.into());
        self.advice = advice.into();
        cx.notify();
    }
    fn start_check(&mut self, cx: &mut Context<Self>) {
        if self.pick.is_empty() || self.busy() {
            return;
        }
        self.check = Some(Check::new(self.check_seconds));
        self.check_started = Instant::now();
        self.start_step(cx);
    }
    /// Each step is a normal run of its own, with the lock, the game check and the hang check.
    fn start_step(&mut self, cx: &mut Context<Self>) {
        let Some(c) = &self.check else { return };
        let (settings, title) = (c.settings(), c.current().title);
        self.launch(settings, title.into(), cx);
        if self.run.is_none() {
            self.check = None; // could not start; the status says why
        }
    }
    fn start(&mut self, cx: &mut Context<Self>) {
        let Some((test, side_load)) = self.pick.result() else { return };
        let settings = Settings {
            test,
            side_load,
            seconds: self.seconds,
            validate: self.validate,
            part_of: None,
        };
        self.launch(settings, "Running".into(), cx);
    }
    fn launch(&mut self, settings: Settings, title: SharedString, cx: &mut Context<Self>) {
        self.dismiss(cx);
        let Some(program) = &self.program else { return };
        let all: Vec<&str> = [&settings.test].into_iter().chain(&settings.side_load).map(String::as_str).collect();
        self.running_test = all.join(" + ").into();
        self.phase = "".into();
        self.samples.clear();
        self.advice = "".into();
        self.failed_step = None;
        self.shown_past = None;
        self.measuring = None;
        self.log.clear();
        self.hover = None;
        self.started = Instant::now();
        match Run::start(program, &settings) {
            Ok(r) => {
                self.status = (None, title);
                self.run = Some(r);
            }
            Err(e) => self.status = (Some(Level::Warning), e.into()),
        }
        cx.notify();
    }
    /// Ends everything, also the rest of the check. Does nothing if nothing runs.
    fn stop(&mut self, cx: &mut Context<Self>) {
        if let Some(c) = &mut self.check {
            c.stopping = true;
            if self.run.is_none() {
                let over = c.stopped(); // in the pause between two steps
                return self.end_check(over, None, cx);
            }
        }
        if let Some(r) = &mut self.run {
            r.stop();
            self.status = (None, "Stopping, then checking for driver hangs".into());
        }
        cx.notify();
    }
    // ---- parts of the window --------------------------------------------------------------------

    /// Only where the desktop draws no title bar, as GNOME on Wayland.
    fn title_bar(&self) -> impl IntoElement {
        div()
            .flex()
            .items_center()
            .justify_between()
            .h(px(36.))
            .px_4()
            .bg(rgb(SURFACE))
            .border_b_1()
            .border_color(rgb(LINE))
            .child(
                div()
                    .id("drag")
                    .flex_1()
                    .on_mouse_down(MouseButton::Left, |_, window, _| window.start_window_move())
                    .child("clockmaxxer"),
            )
            .child(
                div()
                    .id("close")
                    .px_2()
                    .rounded_md()
                    .cursor_pointer()
                    .hover(|s| s.bg(rgb(RAISED)))
                    .on_click(|_, window, _| window.remove_window())
                    .child("✕"),
            )
    }
    /// One of all is chosen.
    fn test_row(&self, i: usize, t: &run::Test, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let (on, idle) = (self.pick.chosen(i), !self.busy());
        let name = t.name.clone();
        div()
            .id(("test", i))
            .debug_selector(move || format!("test-{name}"))
            .flex()
            .items_start()
            .gap_3()
            .px_3()
            .py_1p5()
            .rounded_md()
            .when(idle, |s| {
                s.cursor_pointer().hover(|s| s.bg(rgb(RAISED))).on_click(cx.listener(move |g, _: &ClickEvent, _, cx| {
                    g.pick.choose(i);
                    cx.notify()
                }))
            })
            .child(mark(on).rounded_full().when(on, |m| m.child(div().size(px(8.)).rounded_full().bg(rgb(SERIES)))))
            .child(
                div()
                    .flex_1()
                    .min_w_0()
                    .child(div().font_weight(FontWeight::SEMIBOLD).child(t.name.clone()))
                    .child(div().text_xs().text_color(rgb(MUTED)).child(t.about.clone())),
            )
    }
    /// Ticks for the tests that run next to the chosen one.
    fn extras(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let idle = !self.busy();
        div().flex().gap_4().child(div().text_color(rgb(MUTED)).child("Also run")).children(self.pick.extras().map(|(i, t)| {
            let (on, allowed, name) = (self.pick.ticked(i), self.pick.allowed(i), t.name.clone());
            div()
                .id(("extra", i))
                .debug_selector(move || format!("extra-{name}"))
                .flex()
                .items_start()
                .gap_2()
                .when(!allowed, |s| s.opacity(0.4))
                .when(idle && allowed, |s| {
                    s.cursor_pointer().on_click(cx.listener(move |g, _: &ClickEvent, _, cx| {
                        g.pick.toggle(i);
                        cx.notify()
                    }))
                })
                .child(mark(on).rounded_sm().when(on, |m| m.bg(rgb(ACTION)).child("✓")))
                .child(t.name.clone())
        }))
    }
    /// Buttons for the length of a test or step.
    fn lengths(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let (idle, check) = (!self.busy(), self.tab == Tab::Check);
        let now = if check { self.check_seconds } else { self.seconds };
        div().flex().gap_1().children(LENGTHS.into_iter().filter(|n| !check || *n >= 30).map(|n| {
            chip(("length", n as usize), format!("{n} s"), n == now, idle).when(idle, |c| {
                c.on_click(cx.listener(move |g, _: &ClickEvent, _, cx| {
                    *(if check { &mut g.check_seconds } else { &mut g.seconds }) = n;
                    cx.notify()
                }))
            })
        }))
    }
    fn tabs(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let all = [(Tab::Check, "Cycle mode"), (Tab::Single, "Single test"), (Tab::Past, "Past runs")];
        div().flex().border_b_1().border_color(rgb(LINE)).children(all.into_iter().enumerate().map(|(i, (tab, name))| {
            let on = tab == self.tab;
            div()
                .id(("tab", i))
                .debug_selector(move || format!("tab-{i}"))
                .flex()
                .flex_1()
                .justify_center()
                .py_2()
                .border_b_2()
                .border_color(rgb(if on { SERIES } else { SURFACE }))
                .text_color(rgb(if on { TEXT } else { MUTED }))
                .cursor_pointer()
                .hover(|s| s.bg(rgb(RAISED)))
                .on_click(cx.listener(move |g, _: &ClickEvent, _, cx| {
                    g.tab = tab;
                    cx.notify()
                }))
                .child(name)
        }))
    }
    fn step_row(&self, i: usize) -> impl IntoElement + use<> {
        let s = &STEPS[i];
        let (mark, tone) = match &self.check {
            _ if self.failed_step == Some(i) => ("✕".to_string(), CRITICAL),
            Some(c) if c.step == i => ("▶".into(), SERIES),
            Some(c) if i < c.step || c.round > 0 => ("✓".into(), GOOD),
            _ => (format!("{}", i + 1), MUTED),
        };
        let now = self.check.as_ref().is_some_and(|c| c.step == i);
        div()
            .flex()
            .items_center()
            .gap_3()
            .px_3()
            .py_1()
            .rounded_md()
            .when(now, |d| d.bg(rgb(RAISED)))
            .child(div().w(px(16.)).flex_none().text_color(rgb(tone)).child(mark))
            .child(
                div()
                    .flex_1()
                    .min_w_0()
                    .child(s.title)
                    .child(div().text_xs().text_color(rgb(MUTED)).child(s.tests())),
            )
    }
    fn check_page(&self) -> impl IntoElement + use<> {
        div().flex().flex_col().gap_2().children((0..STEPS.len()).map(|i| self.step_row(i)))
    }
    fn single_page(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let groups = [(Group::Main, "Main test"), (Group::Alone, "Special, run alone")];
        div().flex().flex_col().children(groups.map(|(group, name)| {
            div()
                .flex()
                .flex_col()
                .pb_3()
                .child(div().px_3().py_1().text_xs().text_color(rgb(MUTED)).child(name))
                .children(self.pick.tests(group).map(|(i, t)| self.test_row(i, t, cx)))
        }))
    }
    fn past_page(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let idle = !self.busy();
        div()
            .flex()
            .flex_col()
            .when(self.past.is_empty(), |s| s.child(div().px_3().text_color(rgb(MUTED)).child("No runs yet")))
            .children(self.past.iter().enumerate().map(|(i, p)| {
                let (level, text) = p.result();
                let (mark, tone) = sign(level);
                let detail = p.part_of.as_ref().map_or(p.when.clone(), |s| format!("{} · {s}", p.when));
                div()
                    .id(("past", i))
                    .debug_selector(move || format!("past-{i}"))
                    .flex()
                    .items_start()
                    .gap_2()
                    .px_3()
                    .py_1p5()
                    .rounded_md()
                    .when(self.shown_past == Some(i), |s| s.bg(rgb(RAISED)))
                    .when(idle, |s| {
                        s.cursor_pointer()
                            .hover(|s| s.bg(rgb(RAISED)))
                            .on_click(cx.listener(move |g, _: &ClickEvent, _, cx| g.show_past(i, cx)))
                    })
                    .child(div().w(px(16.)).flex_none().text_color(rgb(tone)).child(mark))
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .child(div().font_weight(FontWeight::SEMIBOLD).child(p.tests.clone()))
                            .child(div().text_xs().child(text))
                            .child(div().text_xs().text_color(rgb(MUTED)).child(detail)),
                    )
            }))
    }
    fn sidebar(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let idle = !self.busy();
        let validate = chip("validate", if self.validate { "✓ Validation layer" } else { "Validation layer" }, self.validate, idle)
            .when(idle, |c| {
                c.on_click(cx.listener(|g, _: &ClickEvent, _, cx| {
                    g.validate = !g.validate;
                    cx.notify()
                }))
            });
        let stopping = self.run.as_ref().is_some_and(Run::stopping);
        let (label, fill, active) = match (idle, stopping) {
            (true, _) => ("Start", ACTION, !self.pick.is_empty()),
            (_, true) => ("Stopping…", RAISED, false),
            _ => ("Stop (Esc)", CRITICAL, true),
        };
        let button = div()
            .id("start-stop")
            .debug_selector(|| "start-stop".into())
            .flex()
            .justify_center()
            .py_2()
            .rounded_md()
            .bg(rgb(fill))
            .font_weight(FontWeight::SEMIBOLD)
            .child(label)
            .when(!active, |s| s.text_color(rgb(MUTED)))
            .when(active, |s| {
                s.cursor_pointer().hover(|s| s.opacity(0.85)).on_click(cx.listener(|g, _: &ClickEvent, _, cx| {
                    match g.tab {
                        _ if g.busy() => g.stop(cx),
                        Tab::Check => g.start_check(cx),
                        _ => g.start(cx),
                    }
                }))
            });
        div()
            .flex()
            .flex_col()
            .flex_none()
            .w(px(340.))
            .bg(rgb(SURFACE))
            .border_r_1()
            .border_color(rgb(LINE))
            .child(self.tabs(cx))
            .child(
                div().relative().flex().flex_col().flex_1().min_h_0().child(
                    div()
                    .id(("page", self.tab as usize))
                    .flex_1()
                    .min_h_0()
                    .overflow_y_scroll()
                    .track_scroll(&self.page_scroll[self.tab as usize])
                    .p_2()
                    .pr_3()
                    .child(match self.tab {
                        Tab::Check => self.check_page().into_any_element(),
                        Tab::Single => self.single_page(cx).into_any_element(),
                        Tab::Past => self.past_page(cx).into_any_element(),
                    }),
                )
                .child(scrollbar::bar(&self.page_scroll[self.tab as usize], cx)),
            )
            // Past runs have nothing to start, but a running test can be stopped from every page.
            .children((self.tab != Tab::Past || !idle).then(|| {
                div()
                    .flex()
                    .flex_col()
                    .gap_3()
                    .p_3()
                    .border_t_1()
                    .border_color(rgb(LINE))
                    .when(self.tab == Tab::Single, |s| s.child(self.extras(cx)))
                    .when(self.tab == Tab::Check, |s| s.child(div().text_xs().text_color(rgb(MUTED)).child("Time for each step")))
                    .when(self.tab != Tab::Past, |s| s.child(self.lengths(cx)))
                    .when(self.tab == Tab::Single, |s| s.child(div().flex().child(validate)))
                    .child(button)
            }))
    }
    fn status_line(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let (level, text) = &self.status;
        let (mark, tone) = match level {
            None => ("●", if self.busy() { SERIES } else { MUTED }),
            Some(l) => sign(*l),
        };
        let mut detail = Vec::new();
        if !self.running_test.is_empty() {
            detail.push(self.running_test.to_string());
        }
        if let Some(c) = &self.check {
            detail.insert(0, c.place());
            let left = match self.measuring {
                None => "getting ready".into(),
                Some(t) => match (c.seconds as u64).saturating_sub(t.elapsed().as_secs()) {
                    0 => "finishing".into(),
                    n => format!("{n} s left"),
                },
            };
            if self.run.is_some() {
                detail.push(left);
            }
            detail.push(format!("{} in total", clock(self.check_started.elapsed().as_secs())));
        } else if self.run.is_some() {
            detail.push(self.phase.to_string());
            detail.push(format!("{} s", self.started.elapsed().as_secs()));
        }
        if self.busy() {
            detail.push("Press Esc to stop".into());
        }
        detail.retain(|d| !d.is_empty());
        div()
            .flex()
            .items_center()
            .gap_3()
            .child(div().text_xl().text_color(rgb(tone)).child(mark))
            .child(div().text_xl().font_weight(FontWeight::SEMIBOLD).child(text.clone()))
            .child(div().flex_1().min_w_0().text_color(rgb(MUTED)).child(detail.join(" · ")))
            .child(
                chip("details", if self.details { "Hide details" } else { "Details" }, self.details, true)
                    .when(self.tab != Tab::Check, |c| c.invisible())
                    .on_click(cx.listener(|g, _: &ClickEvent, _, cx| {
                        g.details = !g.details;
                        cx.notify()
                    })),
            )
    }
    /// What the result means. For a run that was cut off, until the user has read it, also the headline.
    fn advice(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        div()
            .flex()
            .items_center()
            .gap_3()
            .p_3()
            .rounded_lg()
            .bg(rgb(RAISED))
            .child(
                div()
                    .flex_1()
                    .min_w_0()
                    .when(self.announce, |s| {
                        let text = self.past.first().map(|p| format!("Your last test was interrupted while “{}” was running", p.tests));
                        s.child(div().font_weight(FontWeight::SEMIBOLD).children(text))
                    })
                    .child(self.advice.clone()),
            )
            .when(self.announce, |s| {
                s.child(
                    div()
                        .debug_selector(|| "understood".into())
                        .child(chip("understood", "OK", true, true).on_click(cx.listener(|g, _: &ClickEvent, _, cx| g.dismiss(cx)))),
                )
            })
    }
    fn output(&self, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let text = div()
            .id("log")
            .size_full()
            .p_3()
            .rounded_lg()
            .bg(rgb(SURFACE))
            .overflow_scroll()
            .track_scroll(&self.log_scroll)
            .font_family(self.fixed_width.clone())
            .text_xs()
            .text_color(rgb(MUTED))
            .children(self.log.iter().map(|l| {
                // Empty lines keep their height.
                let line = if l.is_empty() { " ".into() } else { l.clone() };
                div().whitespace_nowrap().child(line)
            }));
        div().relative().h(px(230.)).flex_none().child(text).child(scrollbar::bar(&self.log_scroll, cx))
    }
}

/// The empty box or circle of a choice.
fn mark(on: bool) -> gpui::Div {
    div()
        .flex()
        .flex_none()
        .items_center()
        .justify_center()
        .mt_0p5()
        .size(px(16.))
        .border_1()
        .border_color(rgb(if on { SERIES } else { AXIS }))
        .text_xs()
}
fn sign(level: Level) -> (&'static str, u32) {
    match level {
        Level::Good => ("✓", GOOD),
        Level::Warning => ("⚠", WARNING),
        Level::Bad => ("✕", CRITICAL),
    }
}
/// As 1:02:03 or 2:03.
fn clock(seconds: u64) -> String {
    let (h, m, s) = (seconds / 3600, seconds / 60 % 60, seconds % 60);
    if h > 0 { format!("{h}:{m:02}:{s:02}") } else { format!("{m}:{s:02}") }
}

/// The tables in the output only line up in a fixed-width font.
fn fixed_width_font(installed: &[String]) -> SharedString {
    let known = [
        "Consolas",
        "Adwaita Mono",
        "JetBrains Mono",
        "DejaVu Sans Mono",
        "Noto Sans Mono",
        "Liberation Mono",
        "Ubuntu Mono",
        "Hack",
        "Source Code Pro",
        "Courier New",
    ];
    let any = || installed.iter().find(|f| f.ends_with(" Mono")).cloned();
    let found = known.iter().find(|k| installed.iter().any(|f| f == *k)).map(|k| k.to_string());
    found.or_else(any).unwrap_or_else(|| "monospace".into()).into()
}

/// A small button that can be on or off.
fn chip(id: impl Into<gpui::ElementId>, label: impl Into<SharedString>, on: bool, active: bool) -> gpui::Stateful<gpui::Div> {
    let edge: Rgba = rgb(if on { SERIES } else { AXIS });
    div()
        .id(id)
        .flex_none()
        .px_2()
        .py_0p5()
        .rounded_md()
        .border_1()
        .border_color(edge)
        .text_xs()
        .text_color(rgb(if on { TEXT } else { MUTED }))
        .child(label.into())
        .when(active, |s| s.cursor_pointer().hover(|s| s.bg(rgb(AXIS))))
}

impl Render for Gui {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let own_title = matches!(window.window_decorations(), Decorations::Client { .. });
        // The end of the time axis: as long as the run was meant to be, or longer if it takes longer.
        let last = self.samples.last().map_or(0.0, |s| s.time);
        let span = last.max(if self.run.is_some() { self.seconds as f32 } else { 1.0 });
        let row = |a: usize, b: usize, cx: &mut Context<Self>| {
            let charts = [a, b].map(|i| chart::panel(&METRICS[i], i, &self.samples, span, self.hover, cx));
            div().flex().flex_1().min_h_0().gap_3().children(charts)
        };
        let (top, bottom) = (row(0, 1, cx), row(2, 3, cx));
        div()
            .flex()
            .flex_col()
            .size_full()
            .bg(rgb(PAGE))
            .text_color(rgb(TEXT))
            .text_sm()
            // Here and not on the bar, because the pointer may leave the bar while it is dragged.
            .on_mouse_move(cx.listener(|g, e: &MouseMoveEvent, _, cx| {
                if e.pressed_button != Some(MouseButton::Left) {
                    g.drag = None; // released outside the window
                }
                if let Some(d) = &g.drag {
                    d.to(e.position.y);
                    cx.notify();
                }
            }))
            .on_mouse_up(MouseButton::Left, cx.listener(|g, _, _, _| g.drag = None))
            .when(own_title, |s| s.child(self.title_bar()))
            .child(
                div().flex().flex_1().min_h_0().child(self.sidebar(cx)).child(
                    div()
                        .flex()
                        .flex_col()
                        .flex_1()
                        .min_w_0()
                        .gap_3()
                        .p_4()
                        .child(self.status_line(cx))
                        .children((!self.advice.is_empty()).then(|| self.advice(cx)))
                        .child(top)
                        .child(bottom)
                        .when(!self.log.is_empty() && (self.tab != Tab::Check || self.details), |s| s.child(self.output(cx))),
                ),
            )
    }
}

fn main() {
    gpui_platform::application().run(|cx: &mut App| {
        // Closing the window also closes the input of a running benchmark, which ends its test.
        cx.on_window_closed(|cx, _| {
            if cx.windows().is_empty() {
                cx.quit();
            }
        })
        .detach();
        let options = WindowOptions {
            window_bounds: Some(WindowBounds::Windowed(Bounds::centered(None, size(px(1180.), px(860.)), cx))),
            window_min_size: Some(size(px(900.), px(640.))),
            titlebar: Some(TitlebarOptions { title: Some("clockmaxxer".into()), ..Default::default() }),
            window_decorations: Some(WindowDecorations::Server),
            app_id: Some("clockmaxxer-gui".into()),
            ..Default::default()
        };
        let window = cx.open_window(options, |_, cx| cx.new(|cx| Gui::new(run::find_program(), cx)));
        cx.spawn(async move |cx| {
            let opened = window.await;
            cx.update(|cx| match opened {
                Ok(_) => cx.activate(true),
                Err(e) => {
                    eprintln!("Cannot open the window: {e}");
                    cx.quit();
                }
            })
        })
        .detach();
    });
}

#[cfg(all(test, unix))]
mod tests {
    use super::*;
    use gpui::{Entity, Modifiers, TestAppContext, VisualTestContext};
    use std::os::unix::fs::PermissionsExt;

    /// Stands in for the benchmark: prints its arguments and a log, runs until it is told to stop, then ends with `code`.
    fn stand_in(name: &str, code: i32) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("clockmaxxer-gui-{name}-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let (program, d) = (dir.join("clockmaxxer"), dir.display());
        let script = format!(
            "#!/bin/sh\n\
             if [ \"$1\" = logs ]; then echo '{d}'; exit; fi\n\
             if [ \"$1\" = list ]; then printf 'ue   A frame\\nvram Memory\\npeak Clock\\n'; exit; fi\n\
             printf '1.0,Calm,3331,1258,99,1180,112,71\\n' > '{d}/vk_'$2'_1_telemetry.csv'\n\
             echo \"$@\"; echo 'LOG {d}/vk_'$2'_1'\n\
             cat > /dev/null; echo 'Stopped early'; exit {code}\n"
        );
        std::fs::write(&program, script).unwrap();
        std::fs::set_permissions(&program, std::fs::Permissions::from_mode(0o755)).unwrap();
        program
    }
    fn click(cx: &mut VisualTestContext, what: &'static str) {
        cx.run_until_parked();
        let at = cx.debug_bounds(what).unwrap_or_else(|| panic!("{what} is not shown")).center();
        cx.simulate_click(at, Modifiers::none());
    }
    /// The window looks for news on its own clock, the stand-in works on the real one.
    fn wait(cx: &mut VisualTestContext, gui: &Entity<Gui>, done: impl Fn(&Gui) -> bool) {
        for _ in 0..200 {
            cx.executor().advance_clock(REDRAW);
            cx.run_until_parked();
            if gui.read_with(cx, |g, _| done(g)) {
                return;
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        panic!("waited too long");
    }

    #[gpui::test]
    fn pick_start_stop(cx: &mut TestAppContext) {
        let program = stand_in("run", 3);
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        click(cx, "tab-1");
        click(cx, "extra-vram");
        click(cx, "start-stop");
        wait(cx, &gui, |g| !g.samples.is_empty());
        gui.read_with(cx, |g, _| {
            assert_eq!(g.log[0], "run peak --seconds 60 --stop-on-stdin --side-load vram");
            assert_eq!((g.running_test.as_ref(), g.phase.as_ref()), ("peak + vram", "Calm"));
        });
        click(cx, "extra-vram"); // no effect during a run
        gui.read_with(cx, |g, _| assert!(g.pick.result().unwrap().1.len() == 1 && g.run.is_some()));
        click(cx, "start-stop");
        wait(cx, &gui, |g| g.run.is_none());
        gui.read_with(cx, |g, _| {
            assert_eq!(g.status.0, Some(Level::Bad));
            assert_eq!(g.log.last().unwrap(), "Stopped early");
        });
        std::fs::remove_dir_all(program.parent().unwrap()).unwrap();
    }
    #[gpui::test]
    fn without_the_benchmark(cx: &mut TestAppContext) {
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(None, cx));
        click(cx, "start-stop");
        gui.read_with(cx, |g, _| assert!(!g.busy() && g.status.1.contains("not found")));
    }
    /// The first page, with one click. Esc ends the whole check, not just the step.
    #[gpui::test]
    fn escape_ends_the_whole_check(cx: &mut TestAppContext) {
        let program = stand_in("escape", run::STOPPED);
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        cx.simulate_keystrokes("escape"); // nothing to stop yet
        click(cx, "start-stop");
        wait(cx, &gui, |g| !g.log.is_empty());
        gui.read_with(cx, |g, _| {
            assert_eq!(g.log[0], "run clockmax --seconds 60 --stop-on-stdin --part-of Round 1, step 1 of 7");
            assert!(g.check.is_some());
        });
        cx.simulate_keystrokes("escape");
        wait(cx, &gui, |g| !g.busy());
        for _ in 0..3 * GAP {
            cx.executor().advance_clock(REDRAW);
            cx.run_until_parked();
        }
        gui.read_with(cx, |g, _| {
            assert!(!g.busy(), "no other step starts");
            assert_eq!(g.status.0, Some(Level::Good));
            assert!(g.status.1.contains("Stopped") && g.failed_step.is_none());
        });
        std::fs::remove_dir_all(program.parent().unwrap()).unwrap();
    }
    #[gpui::test]
    fn the_check_goes_on_and_ends_at_a_failure(cx: &mut TestAppContext) {
        let program = stand_in("loop", 0);
        // Ends by itself: well for the first test, with wrong results for the second.
        let script = std::fs::read_to_string(&program).unwrap();
        let script = script.replace("cat > /dev/null; echo 'Stopped early'; exit 0", "[ $2 = peak ] && exit 3; exit 0");
        std::fs::write(&program, script).unwrap();
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        click(cx, "start-stop");
        wait(cx, &gui, |g| g.run.is_none());
        gui.read_with(cx, |g, _| assert_eq!((g.check.as_ref().unwrap().step, g.gap > 0), (1, true), "a pause"));
        wait(cx, &gui, |g| !g.busy());
        gui.read_with(cx, |g, _| {
            assert_eq!((g.status.0, g.failed_step), (Some(Level::Bad), Some(1)));
            assert!(g.status.1.contains("peak") && g.advice.contains("voltage"));
        });
        // Esc in the pause ends it too.
        click(cx, "start-stop");
        wait(cx, &gui, |g| g.run.is_none());
        cx.simulate_keystrokes("escape");
        gui.read_with(cx, |g, _| assert!(!g.busy() && g.status.0 == Some(Level::Good)));
        std::fs::remove_dir_all(program.parent().unwrap()).unwrap();
    }
    #[gpui::test]
    fn an_interrupted_run_is_shown_once(cx: &mut TestAppContext) {
        let program = stand_in("interrupted", 0);
        let dir = program.parent().unwrap().to_path_buf();
        let record = "start 2026-12-31 03:17:03\ntest ue\nseconds 60\nwith peak\nboot earlier\nlog ue vk_ue_1\n";
        std::fs::write(dir.join("run_20261231_031703.txt"), record).unwrap();
        std::fs::write(dir.join("vk_ue_1_telemetry.csv"), "head\n1.0,Spike,3331,1258,99,1180,112,71\n1.1,Sp").unwrap();
        let (gui, vcx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        gui.read_with(vcx, |g, _| {
            assert!(g.announce && g.tab == Tab::Past && g.samples.len() == 1);
            assert!(g.running_test.contains("ue + peak") && g.running_test.contains("Spike"));
        });
        click(vcx, "understood");
        gui.read_with(vcx, |g, _| assert!(!g.announce && !g.advice.is_empty()));
        let (again, vcx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        again.read_with(vcx, |g, _| assert!(!g.announce && g.tab == Tab::Check && g.past.len() == 1));
        std::fs::remove_dir_all(dir).unwrap();
    }
    #[test]
    fn total_time() {
        assert_eq!([clock(5), clock(125), clock(3723)], ["0:05", "2:05", "1:02:03"]);
    }
}
