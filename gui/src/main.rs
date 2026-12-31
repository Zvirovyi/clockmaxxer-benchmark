//! Window for clockmaxxer: pick a test, start and stop it, watch the sensors, read the verdict.
//!
//! The tests run as separate processes through the normal `clockmaxxer run`, so its lock, game check and hang check apply.
//! This window is drawn by the same GPU that is being tested, so it is redrawn only twice a second during a run.
#![cfg_attr(windows, windows_subsystem = "windows")]
mod chart;
mod run;

use chart::Metric;
use gpui::{
    App, Bounds, ClickEvent, Context, Decorations, FontWeight, MouseButton, Rgba, ScrollHandle, SharedString,
    TitlebarOptions, Window, WindowBounds, WindowDecorations, WindowOptions, div, prelude::*, px, rgb, size,
};
use run::{Level, Run, Sample, Settings, Test};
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

struct Gui {
    program: Option<PathBuf>,
    tests: Vec<Test>,
    test: usize,
    side_load: Vec<usize>,
    seconds: u32,
    validate: bool,
    run: Option<Run>,
    started: Instant,
    running_test: SharedString,
    phase: SharedString,
    samples: Vec<Sample>,
    log: Vec<SharedString>,
    log_scroll: ScrollHandle,
    status: (Option<Level>, SharedString),
    /// Time under the mouse pointer, the same in all charts
    hover: Option<f32>,
    fixed_width: SharedString,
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
        Gui {
            program,
            tests,
            test: 0,
            side_load: Vec::new(),
            seconds: 60,
            validate: false,
            run: None,
            started: Instant::now(),
            running_test: "".into(),
            phase: "".into(),
            samples: Vec::new(),
            log: Vec::new(),
            log_scroll: ScrollHandle::new(),
            status,
            hover: None,
            fixed_width: fixed_width_font(&cx.text_system().all_font_names()),
        }
    }
    /// Takes in what the benchmark did since the last look. Does not redraw while nothing runs.
    fn look(&mut self, cx: &mut Context<Self>) {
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
        if let Some(code) = news.exit {
            let (level, text) = run::verdict(code);
            self.status = (Some(level), text.into());
            self.run = None;
        }
        cx.notify();
    }
    fn start(&mut self, cx: &mut Context<Self>) {
        let (Some(program), Some(test)) = (&self.program, self.tests.get(self.test)) else { return };
        let settings = Settings {
            test: test.name.clone(),
            side_load: self.side_load.iter().map(|i| self.tests[*i].name.clone()).collect(),
            seconds: self.seconds,
            validate: self.validate,
        };
        let all: Vec<&str> = [&settings.test].into_iter().chain(&settings.side_load).map(String::as_str).collect();
        self.running_test = all.join(" + ").into();
        self.phase = "".into();
        self.samples.clear();
        self.log.clear();
        self.hover = None;
        self.started = Instant::now();
        match Run::start(program, &settings) {
            Ok(r) => {
                self.status = (None, "Running".into());
                self.run = Some(r);
            }
            Err(e) => self.status = (Some(Level::Warning), e.into()),
        }
        cx.notify();
    }
    fn stop(&mut self, cx: &mut Context<Self>) {
        if let Some(r) = &mut self.run {
            r.stop();
            self.status = (None, "Stopping, then checking for hangs".into());
        }
        cx.notify();
    }
    fn pick(&mut self, i: usize, cx: &mut Context<Self>) {
        self.test = i;
        self.side_load.retain(|s| *s != i);
        cx.notify();
    }
    fn toggle_side_load(&mut self, i: usize, cx: &mut Context<Self>) {
        match self.side_load.iter().position(|s| *s == i) {
            Some(at) => drop(self.side_load.remove(at)),
            None => self.side_load.push(i),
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
    fn test_row(&self, i: usize, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let (t, idle) = (&self.tests[i], self.run.is_none());
        let (picked, beside) = (i == self.test, self.side_load.contains(&i));
        let row = div()
            .id(("test", i))
            .debug_selector(move || format!("test-{i}"))
            .flex()
            .items_start()
            .gap_2()
            .px_3()
            .py_1p5()
            .rounded_md()
            .border_1()
            .border_color(rgb(if picked { SERIES } else { SURFACE }))
            .when(picked, |s| s.bg(rgb(RAISED)))
            .child(
                div()
                    .flex_1()
                    .min_w_0()
                    .child(div().font_weight(FontWeight::SEMIBOLD).child(t.name.clone()))
                    .child(div().text_xs().text_color(rgb(MUTED)).child(t.about.clone())),
            );
        row.when(idle, |s| {
            s.cursor_pointer().hover(|s| s.bg(rgb(RAISED))).on_click(cx.listener(move |g, _: &ClickEvent, _, cx| g.pick(i, cx)))
        })
        .when(!picked && (idle || beside), |s| {
            s.child(div().debug_selector(move || format!("beside-{i}")).child(chip(("beside", i), if beside { "✓ alongside" } else { "+ alongside" }, beside, idle).when(idle, |c| {
                c.on_click(cx.listener(move |g, _: &ClickEvent, _, cx| {
                    cx.stop_propagation(); // not a click on the row
                    g.toggle_side_load(i, cx)
                }))
            })))
        })
    }
    fn sidebar(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let idle = self.run.is_none();
        let lengths = LENGTHS.map(|n| {
            chip(("length", n as usize), format!("{n} s"), n == self.seconds, idle).when(idle, |c| {
                c.on_click(cx.listener(move |g, _: &ClickEvent, _, cx| {
                    g.seconds = n;
                    cx.notify()
                }))
            })
        });
        let validate = chip("validate", if self.validate { "✓ Validation layer" } else { "Validation layer" }, self.validate, idle)
            .when(idle, |c| {
                c.on_click(cx.listener(|g, _: &ClickEvent, _, cx| {
                    g.validate = !g.validate;
                    cx.notify()
                }))
            });
        let stopping = self.run.as_ref().is_some_and(Run::stopping);
        let (label, fill, active) = match (idle, stopping) {
            (true, _) => ("Start", ACTION, !self.tests.is_empty()),
            (_, true) => ("Stopping…", RAISED, false),
            _ => ("Stop", CRITICAL, true),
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
                    if g.run.is_some() { g.stop(cx) } else { g.start(cx) }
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
            .child(
                div()
                    .id("tests")
                    .flex_1()
                    .min_h_0()
                    .overflow_y_scroll()
                    .p_2()
                    .children((0..self.tests.len()).map(|i| self.test_row(i, cx))),
            )
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap_3()
                    .p_3()
                    .border_t_1()
                    .border_color(rgb(LINE))
                    .child(div().flex().gap_1().children(lengths))
                    .child(div().flex().child(validate))
                    .child(div().text_xs().text_color(rgb(WARNING)).child(
                        "⚠ A test can hang the graphics driver or restart the PC. Close games and save your work first. \
                         Most tests cover a whole monitor.",
                    ))
                    .child(button),
            )
    }
    fn status_line(&self) -> impl IntoElement {
        let (level, text) = &self.status;
        let (mark, tone) = match level {
            None => ("●", if self.run.is_some() { SERIES } else { MUTED }),
            Some(Level::Good) => ("✓", GOOD),
            Some(Level::Warning) => ("⚠", WARNING),
            Some(Level::Bad) => ("✕", CRITICAL),
        };
        let mut detail = Vec::new();
        if !self.running_test.is_empty() {
            detail.push(self.running_test.to_string());
        }
        if self.run.is_some() {
            detail.push(self.phase.to_string());
            detail.push(format!("{} s", self.started.elapsed().as_secs()));
        }
        detail.retain(|d| !d.is_empty());
        div()
            .flex()
            .items_center()
            .gap_3()
            .child(div().text_xl().text_color(rgb(tone)).child(mark))
            .child(div().text_xl().font_weight(FontWeight::SEMIBOLD).child(text.clone()))
            .child(div().text_color(rgb(MUTED)).child(detail.join(" · ")))
    }
    fn output(&self) -> impl IntoElement {
        div()
            .id("log")
            .h(px(230.))
            .flex_none()
            .p_3()
            .rounded_lg()
            .bg(rgb(SURFACE))
            .overflow_scroll()
            .track_scroll(&self.log_scroll)
            .font_family(self.fixed_width.clone())
            .text_xs()
            .text_color(rgb(MUTED))
            .when(self.log.is_empty(), |s| s.child("The output of the test appears here. Reports are saved in the logs folder."))
            .children(self.log.iter().map(|l| {
                // Empty lines keep their height.
                let line = if l.is_empty() { " ".into() } else { l.clone() };
                div().whitespace_nowrap().child(line)
            }))
    }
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
                        .child(self.status_line())
                        .child(top)
                        .child(bottom)
                        .child(self.output()),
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
        click(cx, "test-2");
        click(cx, "beside-1");
        gui.read_with(cx, |g, _| assert_eq!((g.test, &g.side_load[..]), (2, &[1][..]), "alongside does not pick the row"));
        click(cx, "start-stop");
        wait(cx, &gui, |g| !g.samples.is_empty());
        gui.read_with(cx, |g, _| {
            assert_eq!(g.log[0], "run peak --seconds 60 --stop-on-stdin --side-load vram");
            assert_eq!((g.running_test.as_ref(), g.phase.as_ref()), ("peak + vram", "Calm"));
        });
        click(cx, "test-0"); // no effect during a run
        gui.read_with(cx, |g, _| assert!(g.test == 2 && g.run.is_some()));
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
        gui.read_with(cx, |g, _| assert!(g.run.is_none() && g.status.1.contains("not found")));
    }
}
