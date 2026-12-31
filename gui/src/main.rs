//! Window for clockmaxxer: start a cycle or a run of your own, watch the sensors, read the verdict, look at previous runs.
//!
//! The tests run as separate processes through the normal `clockmaxxer`, so its lock, game check and hang check apply.
//! This window is drawn by the same GPU that is being tested, so it is redrawn only twice a second during a run.
#![cfg_attr(windows, windows_subsystem = "windows")]
mod chart;
mod frame;
mod history;
mod nav;
mod outcome;
mod pick;
mod run;
mod scrollbar;
mod theme;
mod trash;
mod view;
mod widgets;
mod zoom;

use chart::Metric;
use gpui::{
    App, Bounds, Context, MouseDownEvent, Pixels, ScrollHandle, ScrollStrategy, SharedString, Subscription, TitlebarOptions, UniformListScrollHandle,
    WindowBounds, WindowDecorations, WindowOptions, prelude::*, px, size,
};
use nav::{Screen, Stack};
use pick::Pick;
use run::{Level, Order, Run, Sample};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use theme::Theme;
use trash::Remover;
use zoom::Zoom;

const LENGTHS: [u32; 5] = [10, 30, 60, 120, 180];
const METRICS: [Metric; 4] = [
    Metric { name: "Core clock", unit: "MHz", low: 0.0, high: 4000.0, step: 1000.0, least: 40.0 },
    Metric { name: "Core voltage", unit: "mV", low: 0.0, high: 1200.0, step: 400.0, least: 40.0 },
    Metric { name: "Board power", unit: "W", low: 0.0, high: 400.0, step: 200.0, least: 40.0 },
    Metric { name: "Temperature", unit: "°C", low: 20.0, high: 100.0, step: 20.0, least: 8.0 },
];
const LOG_LINES: usize = 400;
const REDRAW: Duration = Duration::from_millis(500);
/// Long enough to see the page before a second, impatient press can close it. Also longer than the pause before a key that is
/// held down repeats, which is half a second on most systems.
const ESCAPE_PAUSE: Duration = Duration::from_millis(1500);
const SLIDE: Duration = Duration::from_millis(220);
/// Rows in the list, logs of older versions included. How many runs are kept is up to the benchmark.
const PAST_ROWS: usize = 100;
/// How long a removed run can be brought back, as other GNOME programs do it.
const TOAST: Duration = Duration::from_secs(5);

/// The Esc that ends a run must not also close the page that opens then.
#[derive(Clone, Copy)]
enum Escape {
    Free,
    /// Since the run ended or Esc was last pressed
    Guarded(Instant),
}
struct Ended {
    level: Level,
    text: SharedString,
    advice: SharedString,
    /// Seconds, with the rests
    took: u64,
}

struct Gui {
    program: Option<PathBuf>,
    /// Why nothing can be started
    problem: Option<SharedString>,
    screens: Stack,
    pick: Pick,
    /// For each test
    seconds: u32,
    validate: bool,
    /// The custom run is selected, not the cycle.
    custom: bool,
    /// It was opened or shut on this screen, so it slides. Not when the user comes back to the menu.
    slides: bool,
    run: Option<Run>,
    /// The run on the charts is a cycle.
    cycle: bool,
    ended: Option<Ended>,
    started: Instant,
    /// When the time of the current test began, after its setup
    measuring: Option<Instant>,
    phase: SharedString,
    samples: Vec<Sample>,
    /// Time under the mouse pointer, the same in all charts
    hover: Option<f32>,
    /// The part of the time that the charts show
    zoom: Zoom,
    /// The chart where the mouse button went down
    axis: Option<chart::Axis>,
    /// When the mouse last caused a redraw
    mouse_drawn: Instant,
    log: Vec<SharedString>,
    details: bool,
    logs: Option<PathBuf>,
    past: Vec<history::Run>,
    /// Taken out of the list, but its files are still there until the user can no longer undo it.
    removed: Option<history::Run>,
    /// Their files are being removed.
    removing: Vec<history::Run>,
    /// Held while files are being removed
    working: Arc<Mutex<()>>,
    remover: Remover,
    /// Shown for a moment
    message: Option<SharedString>,
    /// Counts what is shown, so that an old timer does not end a new one.
    toasts: usize,
    /// The newest run was cut off, and the user does not know yet.
    announce: bool,
    log_scroll: ScrollHandle,
    menu_scroll: ScrollHandle,
    past_scroll: ScrollHandle,
    tests_scroll: UniformListScrollHandle,
    drag: Option<scrollbar::Drag>,
    /// The mouse button is down on the title bar.
    grabbed: bool,
    escape: Escape,
    /// The font of the desktop, if it is known. None = up to gpui
    font: Option<SharedString>,
    fixed_width: SharedString,
    theme: Theme,
    /// Name of the accent color
    accent: String,
    _keys: Subscription,
}

impl Gui {
    fn new(program: Option<PathBuf>, cx: &mut Context<Self>) -> Gui {
        let found = match &program {
            Some(p) => run::list_tests(p),
            None => Err("clockmaxxer was not found. Build it with: cargo build --release".into()),
        };
        let (tests, problem) = match found {
            Ok(t) => (t, None),
            Err(e) => (Vec::new(), Some(e.into())),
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
                let _ = this.update(cx, |gui, cx| gui.escape(cx));
            }
        });
        let logs = program.as_deref().and_then(run::logs_folder);
        let fonts = cx.text_system().all_font_names();
        let mut gui = Gui {
            program,
            problem,
            screens: Stack::default(),
            pick: Pick::new(tests),
            seconds: 60,
            validate: false,
            custom: false,
            slides: false,
            run: None,
            cycle: false,
            ended: None,
            started: Instant::now(),
            measuring: None,
            phase: "".into(),
            samples: Vec::new(),
            hover: None,
            zoom: Zoom::default(),
            axis: None,
            mouse_drawn: Instant::now(),
            log: Vec::new(),
            details: false,
            logs,
            past: Vec::new(),
            removed: None,
            removing: Vec::new(),
            working: Arc::default(),
            remover: trash::to_trash,
            message: None,
            toasts: 0,
            announce: false,
            log_scroll: ScrollHandle::new(),
            menu_scroll: ScrollHandle::new(),
            past_scroll: ScrollHandle::new(),
            tests_scroll: UniformListScrollHandle::new(),
            drag: None,
            grabbed: false,
            escape: Escape::Free,
            font: fonts.iter().find(|f| ["Adwaita Sans", "Cantarell"].contains(&f.as_str())).cloned().map(Into::into),
            fixed_width: fixed_width_font(&fonts),
            theme: Theme::new(false, ""), // set with each frame
            accent: theme::accent(),
            _keys: keys,
        };
        // The window closes while a removal could still be undone, or while files are being removed.
        cx.on_release(|gui: &mut Gui, _| {
            let _wait = gui.working.lock();
            let all = gui.removing.drain(..).chain(gui.removed.take());
            all.for_each(|r| drop(r.remove(gui.remover)));
        })
        .detach();
        gui.read_past();
        gui.announce = gui.past.first().is_some_and(|r| !r.seen && r.cut_off());
        gui
    }
    fn read_past(&mut self) {
        self.past = self.logs.as_deref().map(|l| history::list(l, PAST_ROWS)).unwrap_or_default();
        let gone: Vec<PathBuf> = self.removing.iter().chain(&self.removed).map(|r| r.key()).collect();
        self.past.retain(|r| !gone.contains(&r.key()));
    }
    /// Takes a run out of the list at once. Its files follow when the user can no longer undo it.
    fn remove_run(&mut self, i: usize, cx: &mut Context<Self>) {
        if self.run.is_some() || i >= self.past.len() {
            return;
        }
        self.finish_removal(cx); // of the run before
        if i == 0 {
            self.announce = false;
            // The one before it may have been cut off too, but that is old news.
            if let Some(r) = self.past.get_mut(1).filter(|r| r.cut_off() && !r.seen) {
                r.mark_seen();
            }
        }
        self.removed = Some(self.past.remove(i));
        self.message = None;
        self.time_toast(cx);
    }
    fn undo_removal(&mut self, cx: &mut Context<Self>) {
        if let Some(r) = self.removed.take() {
            self.put_back(r);
        }
        cx.notify();
    }
    fn put_back(&mut self, r: history::Run) {
        let place = self.past.partition_point(|p| p.when > r.when);
        self.past.insert(place, r);
    }
    /// Removes the files of the run that was taken out of the list, without holding up the window.
    fn finish_removal(&mut self, cx: &mut Context<Self>) {
        let Some(r) = self.removed.take() else { return };
        self.removing.push(r.clone());
        let (working, remover, run) = (self.working.clone(), self.remover, r.clone());
        let job = cx.background_executor().spawn(async move {
            let _busy = working.lock();
            run.remove(remover)
        });
        cx.spawn(async move |this, cx| {
            let result = job.await;
            let _ = this.update(cx, |g, cx| {
                g.removing.retain(|x| x.key() != r.key());
                if let Err(why) = result {
                    g.put_back(r);
                    g.message = Some(format!("The run could not be removed: {why}").into());
                    g.time_toast(cx);
                }
                cx.notify();
            });
        })
        .detach();
    }
    fn time_toast(&mut self, cx: &mut Context<Self>) {
        self.toasts += 1;
        let mine = self.toasts;
        cx.spawn(async move |this, cx| {
            cx.background_executor().timer(TOAST).await;
            let _ = this.update(cx, |g, cx| {
                if g.toasts == mine {
                    g.finish_removal(cx);
                    g.message = None;
                    cx.notify();
                }
            });
        })
        .detach();
        cx.notify();
    }
    /// Takes in what the benchmark did since the last look. Does not redraw while nothing runs.
    fn look(&mut self, cx: &mut Context<Self>) {
        let Some(run) = &mut self.run else { return };
        let news = run.news();
        let measuring = run.measuring;
        if news.new_test {
            self.samples.clear();
            self.phase = "".into();
            self.measuring = None;
            self.unzoom();
        }
        if measuring && self.measuring.is_none() {
            self.measuring = Some(Instant::now());
        }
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
        if let Some((code, run)) = news.exit.zip(self.run.take_if(|_| news.exit.is_some())) {
            let clean = code == Some(0) || run.resting;
            let finished = run.now.as_ref().map_or(0, |n| if clean { n.number } else { n.number - 1 });
            let (level, text, advice) = outcome::outcome(code, run.now.as_ref(), finished);
            self.ended = Some(Ended { level, text: text.into(), advice: advice.into(), took: self.started.elapsed().as_secs() });
            self.read_past();
            self.show_ended(run.record.as_deref(), cx);
        }
        cx.notify();
    }
    /// Opens the page of the run that has just ended. The benchmark wrote the result before it ended, so it is there. Without a
    /// record, as when the benchmark refused to start, the result stays on the charts.
    fn show_ended(&mut self, record: Option<&Path>, cx: &mut Context<Self>) {
        self.escape = Escape::Guarded(cx.background_executor().now());
        let Some(i) = record.and_then(|f| self.past.iter().position(|r| r.key() == f)) else { return };
        let output = std::mem::take(&mut self.log);
        self.screens.finish(i, 0);
        self.slides = false;
        self.ended = None;
        self.phase = "".into();
        self.show_important_test(i, cx);
        // The reports do not tell why a test could not run.
        self.log.push("Output of the run".into());
        self.log.extend(output);
    }
    fn start(&mut self, order: Order, cx: &mut Context<Self>) {
        let Some(program) = self.program.as_ref().filter(|_| self.run.is_none() && !self.pick.is_empty()) else { return };
        let program = program.clone();
        self.finish_removal(cx);
        self.message = None;
        let started = Run::start(&program, &order);
        self.cycle = matches!(order, Order::Cycle { .. });
        self.dismiss();
        self.samples.clear();
        self.log.clear();
        self.phase = "".into();
        self.unzoom();
        self.measuring = None;
        self.ended = None;
        self.started = Instant::now();
        match started {
            Ok(r) => {
                self.run = Some(r);
                self.push(Screen::Charts, cx);
            }
            Err(e) => self.problem = Some(e.into()),
        }
        cx.notify();
    }
    /// Selects one of the two kinds of run in the start menu and opens its panel, where it can be started. Nothing happens if it
    /// is selected already.
    fn choose(&mut self, custom: bool, cx: &mut Context<Self>) {
        if self.custom != custom {
            (self.custom, self.slides) = (custom, true);
            cx.notify();
        }
    }
    fn start_custom(&mut self, cx: &mut Context<Self>) {
        let order = Order::Custom { tests: self.pick.result(), seconds: self.seconds, validate: self.validate };
        self.start(order, cx);
    }
    fn unzoom(&mut self) {
        self.zoom.reset();
        self.axis = None;
        self.hover = None;
    }
    /// Redraws because the mouse moved over a chart. During a run at most 30 times a second, because the GPU under test draws
    /// this window. The last position is never lost: the window is redrawn twice a second anyway, and when the button goes up.
    fn redraw_for_mouse(&mut self, cx: &mut Context<Self>) {
        if self.run.is_none() || self.mouse_drawn.elapsed() >= Duration::from_millis(33) {
            self.mouse_drawn = Instant::now();
            cx.notify();
        }
    }
    /// A double click shows all of the time again. Otherwise this may be the start of a selection.
    fn press_chart(&mut self, a: chart::Axis, e: &MouseDownEvent, cx: &mut Context<Self>) {
        if e.click_count == 2 {
            self.unzoom();
            cx.notify();
        } else if a.width > px(0.) {
            self.axis = Some(a);
            self.zoom.press(self.zoom.shown(a.end).time((e.position.x - a.left) / a.width));
        }
    }
    /// Wherever the mouse is, also beside the chart.
    fn drag_chart(&mut self, x: Pixels, cx: &mut Context<Self>) {
        let Some(a) = self.axis else { return };
        if self.zoom.drag_to(self.zoom.shown(a.end).time((x - a.left) / a.width)) {
            self.redraw_for_mouse(cx);
        }
    }
    fn release_chart(&mut self, cx: &mut Context<Self>) {
        if let Some(a) = self.axis.take() {
            let samples = &self.samples;
            self.zoom.release(a.end, |r| !run::within(samples, r).is_empty());
            cx.notify();
        }
    }
    /// Ends the whole run, not just its current test. Does nothing if nothing runs.
    fn stop(&mut self, cx: &mut Context<Self>) {
        if let Some(r) = &mut self.run {
            r.stop();
        }
        cx.notify();
    }
    /// Ends a run, and never does anything else while one is going on. Otherwise one level back from the previous runs. The
    /// result of a run stays, because it may come just as the user wanted to stop.
    fn escape(&mut self, cx: &mut Context<Self>) {
        let now = cx.background_executor().now();
        if let Escape::Guarded(since) = self.escape {
            // Every press starts the wait again, so a key that is held down never gets through.
            if self.run.is_none() && now - since < ESCAPE_PAUSE {
                self.escape = Escape::Guarded(now);
                return;
            }
        }
        self.escape = if self.run.is_some() { Escape::Guarded(now) } else { Escape::Free };
        match self.screens.top() {
            _ if self.run.is_some() => self.stop(cx),
            Screen::Previous | Screen::PreviousRun(..) => self.back(cx),
            Screen::Menu | Screen::Charts => {}
        }
    }
    fn push(&mut self, s: Screen, cx: &mut Context<Self>) {
        if s == Screen::Previous {
            self.dismiss(); // the list shows it
        }
        self.screens.push(s);
        self.slides = false;
        cx.notify();
    }
    fn back(&mut self, cx: &mut Context<Self>) {
        if self.run.is_none() && self.screens.pop() {
            self.ended = None;
            self.unzoom();
            self.slides = false;
        }
        cx.notify();
    }
    /// The user knows about the run that was cut off.
    fn dismiss(&mut self) {
        if std::mem::take(&mut self.announce)
            && let Some(r) = self.past.first_mut()
        {
            r.mark_seen();
        }
    }
    /// Opens a past run at the test that failed or was interrupted, otherwise at the last one.
    fn open_run(&mut self, i: usize, cx: &mut Context<Self>) {
        if self.run.is_none() && i < self.past.len() {
            self.push(Screen::PreviousRun(i, 0), cx);
            self.show_important_test(i, cx);
        }
    }
    fn show_important_test(&mut self, i: usize, cx: &mut Context<Self>) {
        let Some(r) = self.past.get(i) else { return };
        let test = r.culprit().unwrap_or(r.tests.len().saturating_sub(1));
        self.open_test(i, test, cx);
        let row = self.past[i].tests.len().saturating_sub(test + 1); // newest first
        self.tests_scroll.scroll_to_item(row, ScrollStrategy::Center);
    }
    /// Only the logs of the test that is shown are read.
    fn open_test(&mut self, i: usize, test: usize, cx: &mut Context<Self>) {
        let t = self.past.get(i).and_then(|r| r.tests.get(test));
        self.samples = t.map(|t| t.samples()).unwrap_or_default();
        self.log = t.map(|t| t.reports()).unwrap_or_default().into_iter().map(SharedString::from).collect();
        self.unzoom();
        self.log_scroll = ScrollHandle::new();
        self.screens.replace(Screen::PreviousRun(i, test));
        cx.notify();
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
            window_bounds: Some(WindowBounds::Windowed(Bounds::centered(None, size(px(1180.), px(900.)), cx))),
            window_min_size: Some(size(px(900.), px(640.))),
            titlebar: Some(TitlebarOptions { title: Some("clockmaxxer".into()), ..Default::default() }),
            window_decorations: Some(WindowDecorations::Server),
            app_id: Some("clockmaxxer-gui".into()),
            ..Default::default()
        };
        let window = cx.open_window(options, |window, cx| {
            cx.new(|cx| {
                // Light or dark
                cx.observe_window_appearance(window, |_, _, cx| cx.notify()).detach();
                Gui::new(run::find_program(), cx)
            })
        });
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

    /// Stands in for the benchmark: prints its arguments, then does what `script` says. `test N NAME` begins a test.
    fn stand_in(name: &str, script: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("clockmaxxer-gui-{name}-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let (program, d) = (dir.join("clockmaxxer"), dir.display());
        let text = format!(
            "#!/bin/sh\n\
             if [ \"$1\" = logs ]; then echo '{d}'; exit; fi\n\
             if [ \"$1\" = list ]; then printf 'ue   A frame\\nvram Memory\\npeak Clock\\nquick Boost\\n'; exit; fi\n\
             test() {{\n\
             echo \"NOW $1 | $2 | Title | Round 1, step $1 of 7\"; echo \"NEXT 9 | later | Later | Round 1, step 9 of 7\"\n\
             printf \"$1.0,Calm,3331,1258,99,1180,112,71\\n\" > '{d}/vk_'$2'_1_telemetry.csv'\n\
             echo 'LOG {d}/vk_'$2'_1'; echo CLOCK STARTED\n\
             }}\n\
             echo \"$@\"\n{script}\n"
        );
        std::fs::write(&program, text).unwrap();
        std::fs::set_permissions(&program, std::fs::Permissions::from_mode(0o755)).unwrap();
        program
    }
    const UNTIL_STOPPED: &str = "cat > /dev/null; echo 'Stopped early'";
    fn click(cx: &mut VisualTestContext, what: &'static str) {
        cx.run_until_parked();
        // To the end of a transition, and the positions are those of the last frame.
        for _ in 0..2 {
            cx.update(|window, cx| window.draw(cx).clear(cx));
            cx.executor().advance_clock(2 * SLIDE);
        }
        cx.update(|window, cx| window.draw(cx).clear(cx));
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
    fn done(program: PathBuf) {
        std::fs::remove_dir_all(program.parent().unwrap()).unwrap();
    }

    /// One click starts the cycle and shows the charts. Esc ends all of it.
    #[gpui::test]
    fn run_cycle(cx: &mut TestAppContext) {
        let program = stand_in("cycle", &format!("test 1 clockmax\n{UNTIL_STOPPED}; exit 7"));
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        cx.simulate_keystrokes("escape"); // nothing to stop yet
        click(cx, "start-cycle");
        gui.read_with(cx, |g, _| assert_eq!(g.screens.top(), Screen::Charts));
        wait(cx, &gui, |g| !g.samples.is_empty());
        gui.read_with(cx, |g, _| {
            assert_eq!(g.log[0], "cycle --seconds 60 --stop-on-stdin");
            let r = g.run.as_ref().unwrap();
            assert_eq!((&r.now.as_ref().unwrap().tests[..], &r.next.as_ref().unwrap().tests[..]), ("clockmax", "later"));
            assert!(g.measuring.is_some());
        });
        cx.simulate_keystrokes("escape");
        wait(cx, &gui, |g| g.run.is_none());
        gui.read_with(cx, |g, _| {
            let e = g.ended.as_ref().unwrap();
            assert!(e.level == Level::Good && e.text.contains("Stopped") && e.advice.contains("0 tests"));
        });
        click(cx, "menu");
        gui.read_with(cx, |g, _| assert_eq!(g.screens.top(), Screen::Menu));
        done(program);
    }
    /// The charts start again with each test, and a failure names it.
    #[gpui::test]
    fn tests_of_a_cycle(cx: &mut TestAppContext) {
        let script = "test 1 clockmax; read x; echo REST; sleep 0.3; test 2 peak; sleep 0.3; exit 3";
        let program = stand_in("tests", script);
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        click(cx, "start-cycle");
        wait(cx, &gui, |g| !g.samples.is_empty());
        gui.read_with(cx, |g, _| assert_eq!(g.samples[0].time, 1.0));
        gui.update(cx, |g, _| g.run.as_mut().unwrap().stop()); // the stand-in only waits for this
        wait(cx, &gui, |g| g.run.is_none());
        gui.read_with(cx, |g, _| {
            assert_eq!(g.samples.iter().map(|s| s.time).collect::<Vec<_>>(), [2.0], "only the second test");
            let e = g.ended.as_ref().unwrap();
            assert!(e.level == Level::Bad && e.text.contains("peak") && e.advice.contains("voltage"));
        });
        done(program);
    }
    #[gpui::test]
    fn custom_run(cx: &mut TestAppContext) {
        let program = stand_in("custom", &format!("test 1 peak\n{UNTIL_STOPPED}; exit 0"));
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        cx.run_until_parked();
        assert!(cx.debug_bounds("test-peak").is_none(), "the list is shut");
        click(cx, "custom");
        click(cx, "test-quick");
        click(cx, "extra-vram"); // quick runs alone
        gui.read_with(cx, |g, _| assert_eq!(g.pick.result(), ["quick"]));
        click(cx, "test-peak");
        click(cx, "extra-vram");
        click(cx, "start");
        wait(cx, &gui, |g| !g.samples.is_empty());
        gui.read_with(cx, |g, _| {
            assert_eq!(g.log[0], "run peak --seconds 60 --stop-on-stdin --side-load vram");
            assert_eq!(g.screens.top(), Screen::Charts);
        });
        click(cx, "stop");
        wait(cx, &gui, |g| g.run.is_none());
        done(program);
    }
    #[gpui::test]
    fn without_the_benchmark(cx: &mut TestAppContext) {
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(None, cx));
        click(cx, "custom");
        assert!(cx.debug_bounds("start-cycle").is_none() && cx.debug_bounds("start").is_none());
        gui.read_with(cx, |g, _| assert!(g.run.is_none() && g.screens.top() == Screen::Menu && g.problem.is_some()));
    }
    #[gpui::test]
    fn an_interrupted_run_is_announced_once(cx: &mut TestAppContext) {
        let program = stand_in("interrupted", "");
        let dir = program.parent().unwrap().to_path_buf();
        let mut record = "format 2\nstart 2026-12-31 03:17:03\ntype cycle\nseconds 60\nboot earlier\n".to_string();
        for n in 1..100 {
            record += &format!("test {n} {n}.0 1 ue\nlog ue vk_ue_{n}\ndone {n} 0 {n}.5\n");
        }
        record += "test 100 100.0 15 peak\nlog peak vk_peak_100\n";
        std::fs::write(dir.join("run_20261231_031703.txt"), record).unwrap();
        std::fs::write(dir.join("vk_peak_100_telemetry.csv"), "head\n1.0,Spike,3331,1258,99,1180,112,71\n1.1,Sp").unwrap();
        let (gui, vcx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        gui.read_with(vcx, |g, _| assert!(g.announce && g.screens.top() == Screen::Menu));
        click(vcx, "show");
        gui.read_with(vcx, |g, _| {
            assert_eq!(g.screens.top(), Screen::PreviousRun(0, 99), "opens at the test that was interrupted");
            assert!(!g.announce && g.samples.len() == 1);
        });
        click(vcx, "past-test-98");
        gui.read_with(vcx, |g, _| assert!(g.screens.top() == Screen::PreviousRun(0, 98) && g.samples.is_empty()));
        click(vcx, "back");
        click(vcx, "run-0");
        gui.read_with(vcx, |g, _| assert_eq!(g.screens.top(), Screen::PreviousRun(0, 99)));
        let (again, vcx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        again.read_with(vcx, |g, _| assert!(!g.announce && g.past.len() == 1));
        done(program);
    }
    /// Esc goes back one level, but never leaves a run or its result. The choices in the menu are kept.
    #[gpui::test]
    fn screens_and_escape(cx: &mut TestAppContext) {
        let program = stand_in("screens", &format!("test 1 peak\n{UNTIL_STOPPED}; exit 7"));
        let dir = program.parent().unwrap();
        let record = "format 2\nstart 2026-12-31 03:17:03\ntype cycle\ntest 1 0.0 1 ue\ndone 1 0 5.0\nend 7 5.0\n";
        std::fs::write(dir.join("run_20261231_031703.txt"), record).unwrap();
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        let top = |cx: &mut VisualTestContext| gui.read_with(cx, |g, _| g.screens.top());
        click(cx, "custom");
        click(cx, "test-ue");
        click(cx, "extra-vram");
        cx.simulate_keystrokes("escape");
        assert_eq!(top(cx), Screen::Menu);

        click(cx, "previous");
        click(cx, "run-0");
        assert_eq!(top(cx), Screen::PreviousRun(0, 0));
        cx.simulate_keystrokes("escape");
        assert_eq!(top(cx), Screen::Previous);
        click(cx, "run-0");
        click(cx, "back");
        assert_eq!(top(cx), Screen::Previous);
        cx.simulate_keystrokes("escape");
        assert_eq!(top(cx), Screen::Menu);
        gui.read_with(cx, |g, _| assert!(g.custom && g.pick.result() == ["ue", "vram"]));

        click(cx, "start");
        wait(cx, &gui, |g| !g.samples.is_empty());
        cx.simulate_keystrokes("escape");
        gui.read_with(cx, |g, _| assert!(g.run.as_ref().unwrap().stopping() && g.screens.top() == Screen::Charts));
        cx.simulate_keystrokes("escape escape");
        assert_eq!(top(cx), Screen::Charts);
        wait(cx, &gui, |g| g.run.is_none());
        cx.simulate_keystrokes("escape");
        gui.read_with(cx, |g, _| assert!(g.screens.top() == Screen::Charts && g.ended.is_some(), "the result stays"));
        click(cx, "menu");
        assert_eq!(top(cx), Screen::Menu);
        done(program);
    }
    /// The two large buttons only select. What is selected is started from its panel, and both use the same time.
    #[gpui::test]
    fn selecting_the_kind_of_run(cx: &mut TestAppContext) {
        let program = stand_in("list", &format!("test 1 clockmax\n{UNTIL_STOPPED}; exit 7"));
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        let shown = |cx: &mut VisualTestContext, what| {
            for _ in 0..2 {
                cx.update(|window, cx| window.draw(cx).clear(cx));
                cx.executor().advance_clock(2 * SLIDE);
            }
            cx.debug_bounds(what).is_some()
        };
        assert!(shown(cx, "start-cycle") && !shown(cx, "start"), "the cycle is selected at first");
        click(cx, "cycle");
        click(cx, "cycle");
        gui.read_with(cx, |g, _| assert!(!g.custom && g.run.is_none(), "nothing happens"));
        click(cx, "length-10");
        click(cx, "custom");
        click(cx, "custom");
        gui.read_with(cx, |g, _| assert!(g.custom && g.run.is_none() && g.seconds == 10, "it stays selected"));
        assert!(shown(cx, "start"));
        click(cx, "length-30");
        click(cx, "cycle");
        gui.read_with(cx, |g, _| assert!(!g.custom && g.run.is_none(), "only selected"));
        click(cx, "start-cycle");
        wait(cx, &gui, |g| !g.log.is_empty());
        gui.read_with(cx, |g, _| assert_eq!(g.log[0], "cycle --seconds 30 --stop-on-stdin"));
        done(program);
    }
    /// Dragging over one chart zooms all of them, also if it ends beside the chart. Esc still stops the run.
    #[gpui::test]
    fn zooming_with_the_mouse(cx: &mut TestAppContext) {
        let script = "test 1 clockmax; read x; echo REST; test 2 peak; sleep 30";
        let program = stand_in("zoom", script);
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        click(cx, "start-cycle");
        wait(cx, &gui, |g| !g.samples.is_empty());
        cx.update(|window, cx| window.draw(cx).clear(cx));
        let b = cx.debug_bounds("plot-0").unwrap();
        let at = |part: f32| gpui::point(b.left() + b.size.width * part, b.center().y);
        let (left, none) = (gpui::MouseButton::Left, Modifiers::none());
        let shown = |cx: &mut VisualTestContext| gui.read_with(cx, |g, _| g.zoom.shown(60.0));

        cx.simulate_mouse_down(at(0.5), left, none); // no readings there yet
        cx.simulate_mouse_move(at(0.9), left, none);
        cx.simulate_mouse_up(at(0.9), left, none);
        gui.read_with(cx, |g, _| assert!(!g.zoom.zoomed() && g.axis.is_none()));

        cx.simulate_mouse_down(at(0.25), left, none);
        cx.simulate_mouse_move(at(0.1), left, none);
        gui.read_with(cx, |g, _| assert!(g.zoom.selection().is_some() && !g.zoom.zoomed()));
        let outside = gpui::point(px(2.), px(2.));
        cx.simulate_mouse_move(outside, left, none);
        cx.simulate_mouse_up(outside, left, none);
        let zoom = shown(cx);
        assert!(zoom.from == 0.0 && (zoom.to - 15.0).abs() < 0.5, "{zoom:?}");
        for _ in 0..3 {
            cx.executor().advance_clock(REDRAW);
            cx.run_until_parked();
        }
        assert_eq!(shown(cx), zoom, "stays during the run");
        click(cx, "reset-zoom");
        gui.read_with(cx, |g, _| assert!(!g.zoom.zoomed()));

        cx.simulate_mouse_down(at(0.0), left, none);
        cx.simulate_mouse_move(at(0.2), left, none);
        cx.simulate_mouse_up(at(0.2), left, none);
        gui.read_with(cx, |g, _| assert!(g.zoom.zoomed()));
        cx.simulate_keystrokes("escape");
        gui.read_with(cx, |g, _| assert!(g.run.as_ref().unwrap().stopping() && g.zoom.zoomed()));
        wait(cx, &gui, |g| g.run.as_ref().unwrap().now.as_ref().unwrap().number == 2);
        gui.read_with(cx, |g, _| assert!(!g.zoom.zoomed(), "another test"));
        done(program);
    }
    fn record(dir: &Path, hour: usize, end: &str) -> PathBuf {
        let text = format!("format 2\nstart 2026-12-31 0{hour}:00:00\ntype cycle\ntest 1 0.0 1 ue\nlog ue vk_ue_{hour}\n{end}");
        std::fs::write(dir.join(format!("vk_ue_{hour}_report.txt")), "Verdict      : x\n").unwrap();
        let path = dir.join(format!("run_20261231_0{hour}0000.txt"));
        std::fs::write(&path, text).unwrap();
        path
    }
    /// A window with three previous runs, the newest first, that deletes files instead of using the trash.
    fn with_runs(name: &str, cx: &mut TestAppContext, remover: Remover) -> (Entity<Gui>, PathBuf, [PathBuf; 3]) {
        let program = stand_in(name, &format!("test 1 clockmax\n{UNTIL_STOPPED}; exit 7"));
        let dir = program.parent().unwrap();
        let files = [record(dir, 3, ""), record(dir, 2, ""), record(dir, 1, "done 1 0 5.0\nend 0 5.0\n")];
        let p = program.clone();
        let window = cx.add_window(|_, cx| {
            let mut g = Gui::new(Some(p), cx);
            g.remover = remover;
            g
        });
        (window.root(cx).unwrap(), program, files)
    }
    fn hours(g: &Gui) -> Vec<char> {
        g.past.iter().filter_map(|r| r.when.chars().nth(12)).collect()
    }
    #[gpui::test]
    fn removing_a_run_and_undo(cx: &mut TestAppContext) {
        cx.executor().allow_parking();
        let (gui, program, files) = with_runs("remove", cx, trash::delete);
        let mut window = VisualTestContext::from_window(cx.windows()[0], cx);
        let cx = &mut window;
        gui.read_with(cx, |g, _| assert!(g.announce));
        click(cx, "previous");
        click(cx, "remove-1");
        gui.read_with(cx, |g, _| {
            assert_eq!((g.screens.top(), hours(g)), (Screen::Previous, vec!['3', '1']), "the run did not open");
        });
        assert!(files[1].exists());
        click(cx, "undo");
        gui.read_with(cx, |g, _| assert_eq!(hours(g), ['3', '2', '1'], "back in its place"));
        cx.executor().advance_clock(2 * TOAST);
        cx.run_until_parked();
        assert!(files.iter().all(|f| f.exists()), "the old timer does nothing");

        // Another one finishes the first at once.
        click(cx, "remove-2");
        click(cx, "remove-0");
        cx.run_until_parked();
        assert!(!files[2].exists() && files[0].exists());
        gui.update(cx, |g, _| g.read_past());
        gui.read_with(cx, |g, _| assert_eq!(hours(g), ['2'], "also after the list was read again"));
        cx.executor().advance_clock(2 * TOAST);
        cx.run_until_parked();
        let dir = program.parent().unwrap();
        assert!(!files[0].exists() && !dir.join("vk_ue_3_report.txt").exists() && dir.join("vk_ue_2_report.txt").exists());
        gui.read_with(cx, |g, _| assert!(g.removed.is_none() && g.removing.is_empty()));
        // Neither of the two that were cut off is announced again.
        let (again, vcx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        again.read_with(vcx, |g, _| assert!(!g.announce && g.past.len() == 1));
        done(program);
    }
    #[gpui::test]
    fn removing_an_open_run_and_closing_the_window(cx: &mut TestAppContext) {
        cx.executor().allow_parking();
        let (gui, program, files) = with_runs("remove-close", cx, trash::delete);
        let mut window = VisualTestContext::from_window(cx.windows()[0], cx);
        click(&mut window, "previous");
        click(&mut window, "run-0");
        click(&mut window, "remove");
        gui.read_with(&window, |g, _| assert_eq!((g.screens.top(), hours(g)), (Screen::Previous, vec!['2', '1'])));
        assert!(files[0].exists());
        drop(gui);
        window.update(|window, _| window.remove_window());
        window.run_until_parked();
        assert!(!files[0].exists() && files[1].exists(), "closing the window ends the time to undo");
        done(program);
    }
    #[gpui::test]
    fn a_run_that_cannot_be_removed_comes_back(cx: &mut TestAppContext) {
        cx.executor().allow_parking();
        let (gui, program, files) = with_runs("remove-fails", cx, |_| Err(std::io::Error::other("no trash")));
        let mut window = VisualTestContext::from_window(cx.windows()[0], cx);
        let cx = &mut window;
        click(cx, "previous");
        click(cx, "remove-0");
        cx.executor().advance_clock(TOAST);
        cx.run_until_parked();
        gui.read_with(cx, |g, _| {
            assert_eq!(hours(g), ['3', '2', '1']);
            assert!(g.message.as_ref().unwrap().contains("no trash") && g.removed.is_none());
        });
        assert!(files.iter().all(|f| f.exists()));
        cx.executor().advance_clock(2 * TOAST);
        cx.run_until_parked();
        gui.read_with(cx, |g, _| assert!(g.message.is_none()));
        // Not while something runs.
        gui.update(cx, |g, cx| g.start(Order::Cycle { seconds: 60 }, cx));
        gui.update(cx, |g, cx| g.remove_run(0, cx));
        gui.read_with(cx, |g, _| assert!(g.removed.is_none()));
        gui.update(cx, |g, cx| g.stop(cx));
        wait(cx, &gui, |g| g.run.is_none());
        done(program);
    }
    /// Writes a record as the benchmark does, with a cycle whose second test ends with `code`.
    fn recorded(code: i32, then: &str) -> String {
        format!(
            "D=$(\"$0\" logs); R=$D/run_20261231_050000.txt; echo \"RECORD $R\"\n\
             printf 'format 2\\nstart 2026-12-31 05:00:00\\ntype cycle\\ntest 1 0.0 1 clockmax\\nlog clockmax vk_clockmax_1\\n' > $R\n\
             test 1 clockmax; sleep 0.1; printf 'done 1 0 5.0\\n' >> $R; echo REST\n\
             printf 'test 2 9.0 1 peak\\nlog peak vk_peak_1\\n' >> $R; test 2 peak; {then}\n\
             printf 'done 2 {code} 12.0\\nend {code} 12.5\\n' >> $R; echo 'last words'; exit {code}"
        )
    }
    fn pause(cx: &mut VisualTestContext, time: Duration) {
        cx.executor().advance_clock(time);
        cx.run_until_parked();
    }
    #[gpui::test]
    fn every_ending_opens_the_page_of_the_run(cx: &mut TestAppContext) {
        for (code, level, advice) in
            [(7, Level::Good, "no proof"), (0, Level::Good, "no proof"), (3, Level::Bad, "voltage"), (1, Level::Warning, "Details")]
        {
            let program = stand_in(&format!("ending-{code}"), &recorded(code, "read x"));
            record(program.parent().unwrap(), 9, "done 1 0 5.0\nend 0 5.0\n"); // newer, from a terminal
            let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
            click(cx, "start-cycle");
            wait(cx, &gui, |g| g.run.as_ref().is_some_and(|r| r.now.as_ref().is_some_and(|n| n.number == 2)));
            gui.read_with(cx, |g, _| assert_eq!(g.screens.top(), Screen::Charts, "not between two tests"));
            click(cx, "stop"); // the stand-in only waits for this
            wait(cx, &gui, |g| g.run.is_none());
            gui.read_with(cx, |g, _| {
                assert_eq!(g.screens.top(), Screen::PreviousRun(1, 1), "this run, at its last test");
                assert_eq!((g.past[1].when.as_str(), g.past[1].tests.len()), ("2026-12-31 05:00:00", 2));
                assert_eq!((g.past[1].result().0, g.samples[0].time), (level, 2.0));
                assert!(g.past[1].advice().contains(advice) && g.ended.is_none());
                assert_eq!(g.log.last().unwrap(), "last words", "why it ended is not lost");
            });
            click(cx, "back");
            gui.read_with(cx, |g, _| assert_eq!(g.screens.top(), Screen::Previous));
            click(cx, "back");
            gui.read_with(cx, |g, _| assert_eq!(g.screens.top(), Screen::Menu, "the charts are gone"));
            done(program);
        }
    }
    #[gpui::test]
    fn escape_that_stops_does_not_go_back(cx: &mut TestAppContext) {
        let program = stand_in("escape-guard", &recorded(7, "read x"));
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        let top = |cx: &mut VisualTestContext| gui.read_with(cx, |g, _| g.screens.top());
        click(cx, "start-cycle");
        wait(cx, &gui, |g| g.run.as_ref().is_some_and(|r| r.now.as_ref().is_some_and(|n| n.number == 2)));
        cx.simulate_keystrokes("escape escape");
        wait(cx, &gui, |g| g.run.is_none());
        let page = Screen::PreviousRun(0, 1);
        // Held down, or pressed again just as the page opens.
        for _ in 0..60 {
            cx.simulate_keystrokes("escape");
            assert_eq!(top(cx), page);
            pause(cx, Duration::from_millis(33));
        }
        pause(cx, Duration::from_millis(500)); // the longest pause of a key that starts to repeat
        cx.simulate_keystrokes("escape");
        assert_eq!(top(cx), page);
        // Released, then pressed on purpose. From then on there is no wait.
        pause(cx, ESCAPE_PAUSE);
        cx.simulate_keystrokes("escape");
        assert_eq!(top(cx), Screen::Previous);
        cx.simulate_keystrokes("escape");
        assert_eq!(top(cx), Screen::Menu);
        done(program);
    }
    #[gpui::test]
    fn without_a_record_the_result_stays_on_the_charts(cx: &mut TestAppContext) {
        let program = stand_in("no-record", "echo 'Not starting: a game is running.'; exit 1");
        let (gui, cx) = cx.add_window_view(|_, cx| Gui::new(Some(program.clone()), cx));
        click(cx, "start-cycle");
        wait(cx, &gui, |g| g.run.is_none());
        gui.read_with(cx, |g, _| {
            assert_eq!(g.screens.top(), Screen::Charts);
            assert!(g.ended.as_ref().unwrap().level == Level::Warning && g.log.iter().any(|l| l.contains("a game is running")));
        });
        done(program);
    }
    #[test]
    fn total_time() {
        assert_eq!([clock(5), clock(125), clock(3723)], ["0:05", "2:05", "1:02:03"]);
    }
}
