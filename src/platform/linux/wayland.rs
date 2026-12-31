//! Native Wayland window. Presenting is up to the Vulkan driver; this only creates the surface and answers the compositor.
use crate::error::{At, Result};
use crate::platform::Input;
use ash::{khr, vk};
use std::os::fd::AsRawFd;
use std::sync::Mutex;
use wayland_client::backend::WaylandError;
use wayland_client::globals::{GlobalListContents, registry_queue_init};
use wayland_client::protocol::{
    wl_compositor::WlCompositor, wl_keyboard, wl_output, wl_registry::WlRegistry, wl_seat, wl_surface::WlSurface,
};
use wayland_client::{Connection, Dispatch, EventQueue, Proxy, QueueHandle, WEnum, delegate_noop};
use wayland_protocols::wp::viewporter::client::{wp_viewport::WpViewport, wp_viewporter::WpViewporter};
use wayland_protocols::xdg::shell::client::{xdg_surface, xdg_toplevel, xdg_wm_base};

#[derive(Default)]
struct State {
    outputs: Vec<Output>,
    /// Logical size the compositor asked for; 0 = up to us.
    logical: (i32, i32),
    configured: bool,
    closed: bool,
    escape: bool,
    keyboard: Option<wl_keyboard::WlKeyboard>,
}
#[derive(Clone, Default)]
struct Output {
    /// Pixels, as the monitor is mounted
    mode: (i32, i32),
    turned: bool,
}
impl Output {
    fn size(&self) -> (u32, u32) {
        let (w, h) = (self.mode.0.max(0) as u32, self.mode.1.max(0) as u32);
        if self.turned { (h, w) } else { (w, h) }
    }
}
/// The one with the most pixels, because Wayland has no primary monitor.
fn largest(outputs: &[Output]) -> Option<usize> {
    let pixels = |i: &usize| outputs[*i].size().0 as u64 * outputs[*i].size().1 as u64;
    (0..outputs.len()).filter(|i| pixels(i) > 0).max_by_key(|i| (pixels(i), std::cmp::Reverse(*i)))
}

pub struct Window {
    conn: Connection,
    surface: WlSurface,
    events: Mutex<(EventQueue<State>, State)>,
    pub size: (u32, u32),
}

impl Window {
    /// `size` = None covers the monitor with the most pixels.
    pub fn open(title: &str, size: Option<(u32, u32)>) -> Result<Window> {
        Self::create(title, size).map_err(|e| format!("Wayland: {e}").into())
    }
    fn create(title: &str, size: Option<(u32, u32)>) -> std::result::Result<Window, Box<dyn std::error::Error>> {
        let conn = Connection::connect_to_env()?;
        let (globals, mut queue) = registry_queue_init::<State>(&conn)?;
        let (qh, mut state) = (queue.handle(), State::default());
        let compositor: WlCompositor = globals.bind(&qh, 1..=4, ())?;
        let shell: xdg_wm_base::XdgWmBase = globals.bind(&qh, 1..=1, ())?;
        let viewporter: Option<WpViewporter> = globals.bind(&qh, 1..=1, ()).ok();
        let _seat: Option<wl_seat::WlSeat> = globals.bind(&qh, 1..=1, ()).ok(); // for Esc
        let mut outputs = Vec::new();
        for g in globals.contents().clone_list().iter().filter(|g| g.interface == wl_output::WlOutput::interface().name) {
            outputs.push(globals.registry().bind::<wl_output::WlOutput, _, _>(g.name, 1, &qh, outputs.len()));
            state.outputs.push(Output::default());
        }
        queue.roundtrip(&mut state)?; // modes of the monitors

        let surface = compositor.create_surface(&qh, ());
        let xdg = shell.get_xdg_surface(&surface, &qh, ());
        let top = xdg.get_toplevel(&qh, ());
        top.set_title(title.into());
        top.set_app_id("clockmaxxer".into());
        let monitor = match size {
            Some(_) => None,
            None => Some(largest(&state.outputs).ok_or("no monitor found")?),
        };
        if let Some(m) = monitor {
            top.set_fullscreen(Some(&outputs[m]));
        }
        surface.commit();
        while !state.configured {
            queue.blocking_dispatch(&mut state)?;
        }
        let size = match (size, monitor, state.logical) {
            (Some(s), ..) => s,
            // Draw every pixel of the monitor, whatever its scale. The compositor is told the size in its own units.
            (_, Some(m), (w, h)) if w > 0 && h > 0 => match &viewporter {
                Some(v) => {
                    v.get_viewport(&surface, &qh, ()).set_destination(w, h);
                    state.outputs[m].size()
                }
                None => (w as u32, h as u32),
            },
            _ => return Err("the compositor gave no full-screen size".into()),
        };
        conn.flush()?;
        Ok(Window { conn, surface, events: Mutex::new((queue, state)), size })
    }
    pub fn create_surface(&self, entry: &ash::Entry, instance: &ash::Instance) -> Result<vk::SurfaceKHR> {
        let info = vk::WaylandSurfaceCreateInfoKHR::default()
            .display(self.conn.backend().display_ptr().cast())
            .surface(self.surface.id().as_ptr().cast());
        unsafe { khr::wayland_surface::Instance::new(entry, instance).create_wayland_surface(&info, None) }
            .at("vkCreateWaylandSurfaceKHR")
    }
    /// Never blocks.
    pub fn pump(&self) -> Input {
        let mut events = self.events.lock().unwrap();
        let (queue, state) = &mut *events;
        let ok = queue.dispatch_pending(state).is_ok() && self.receive(queue) && queue.dispatch_pending(state).is_ok();
        // A full socket is not an error; the rest is sent next time.
        let sent = !matches!(queue.flush(), Err(WaylandError::Protocol(_)));
        match (ok && sent, state.closed, state.escape) {
            (false, ..) => Input::Lost,
            (_, true, _) => Input::Closed,
            (.., true) => Input::Escape,
            _ => Input::Nothing,
        }
    }
    fn receive(&self, queue: &EventQueue<State>) -> bool {
        // None = events are already waiting.
        let Some(guard) = queue.prepare_read() else { return true };
        // The driver reads from the same connection on other threads. Reading without data would wait for them.
        let mut p = libc::pollfd { fd: guard.connection_fd().as_raw_fd(), events: libc::POLLIN, revents: 0 };
        if unsafe { libc::poll(&mut p, 1, 0) } <= 0 {
            return true;
        }
        match guard.read() {
            Ok(_) => true,
            Err(WaylandError::Io(e)) => e.kind() == std::io::ErrorKind::WouldBlock,
            Err(_) => false,
        }
    }
}

// ---- events -------------------------------------------------------------------------------------

delegate_noop!(State: ignore WlCompositor);
delegate_noop!(State: ignore WlSurface);
delegate_noop!(State: ignore WpViewporter);
delegate_noop!(State: ignore WpViewport);

impl Dispatch<WlRegistry, GlobalListContents> for State {
    fn event(
        _: &mut Self,
        _: &WlRegistry,
        _: <WlRegistry as Proxy>::Event,
        _: &GlobalListContents,
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
    }
}
impl Dispatch<wl_output::WlOutput, usize> for State {
    fn event(
        s: &mut Self,
        _: &wl_output::WlOutput,
        event: wl_output::Event,
        i: &usize,
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        use wl_output::Transform as T;
        let o = &mut s.outputs[*i];
        match event {
            wl_output::Event::Mode { flags: WEnum::Value(f), width, height, .. } if f.contains(wl_output::Mode::Current) => {
                o.mode = (width, height);
            }
            wl_output::Event::Geometry { transform: WEnum::Value(t), .. } => {
                o.turned = matches!(t, T::_90 | T::_270 | T::Flipped90 | T::Flipped270);
            }
            _ => {}
        }
    }
}
impl Dispatch<wl_seat::WlSeat, ()> for State {
    fn event(s: &mut Self, seat: &wl_seat::WlSeat, event: wl_seat::Event, _: &(), _: &Connection, qh: &QueueHandle<Self>) {
        if let wl_seat::Event::Capabilities { capabilities: WEnum::Value(c) } = event
            && c.contains(wl_seat::Capability::Keyboard)
            && s.keyboard.is_none()
        {
            s.keyboard = Some(seat.get_keyboard(qh, ()));
        }
    }
}
/// The compositor only sends keys while this window has the keyboard.
impl Dispatch<wl_keyboard::WlKeyboard, ()> for State {
    fn event(
        s: &mut Self,
        _: &wl_keyboard::WlKeyboard,
        event: wl_keyboard::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        const ESCAPE: u32 = 1; // KEY_ESC of Linux, whatever the layout
        if let wl_keyboard::Event::Key { key: ESCAPE, state: WEnum::Value(wl_keyboard::KeyState::Pressed), .. } = event {
            s.escape = true;
        }
    }
}
impl Dispatch<xdg_wm_base::XdgWmBase, ()> for State {
    fn event(
        _: &mut Self,
        shell: &xdg_wm_base::XdgWmBase,
        event: xdg_wm_base::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        if let xdg_wm_base::Event::Ping { serial } = event {
            shell.pong(serial);
        }
    }
}
impl Dispatch<xdg_surface::XdgSurface, ()> for State {
    fn event(
        s: &mut Self,
        xdg: &xdg_surface::XdgSurface,
        event: xdg_surface::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        // Later size changes are accepted but not followed: the load must stay the same.
        if let xdg_surface::Event::Configure { serial } = event {
            xdg.ack_configure(serial);
            s.configured = true;
        }
    }
}
impl Dispatch<xdg_toplevel::XdgToplevel, ()> for State {
    fn event(
        s: &mut Self,
        _: &xdg_toplevel::XdgToplevel,
        event: xdg_toplevel::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        match event {
            xdg_toplevel::Event::Configure { width, height, .. } => s.logical = (width, height),
            xdg_toplevel::Event::Close => s.closed = true,
            _ => {}
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn picks_the_monitor_with_the_most_pixels() {
        let o = |w, h, turned| Output { mode: (w, h), turned };
        assert_eq!(largest(&[o(1920, 1080, true), o(3840, 2160, false)]), Some(1));
        assert_eq!(largest(&[o(1920, 1080, false), o(1920, 1080, false)]), Some(0));
        assert_eq!(largest(&[o(0, 0, false)]), None);
        assert_eq!(o(1920, 1080, true).size(), (1080, 1920));
    }
}
