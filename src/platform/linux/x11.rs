use crate::error::{At, Result};
use crate::platform::Input;
use ash::{khr, vk};
use x11rb::connection::Connection;
use x11rb::protocol::Event;
use x11rb::protocol::randr::ConnectionExt as _;
use x11rb::protocol::xproto::{
    AtomEnum, ConnectionExt as _, CreateWindowAux, EventMask, PropMode, WindowClass,
};
use x11rb::wrapper::ConnectionExt as _;
use x11rb::xcb_ffi::XCBConnection;

/// Borderless X11 window on the primary monitor. Works under Wayland through XWayland.
/// The window manager looks after it, because only then does it get the keyboard, which Esc needs.
pub struct Window {
    conn: XCBConnection,
    id: u32,
    escape: u8, // key code
    delete: u32,
    pub size: (u32, u32),
}
impl Window {
    /// `size` = None covers the whole primary monitor.
    pub fn open(title: &str, size: Option<(u32, u32)>) -> Result<Window> {
        x11rb::xcb_ffi::load_libxcb().map_err(|e| format!("libxcb was not found: {e}"))?;
        let (conn, screen) =
            XCBConnection::connect(None).map_err(|e| format!("No X11 display (is DISPLAY set?): {e}"))?;
        Self::create(&conn, screen, title, size)
            .map(|(id, delete, w, h)| Window { escape: escape_key(&conn), conn, id, delete, size: (w, h) })
            .map_err(|e| format!("Cannot open a window: {e}").into())
    }
    fn create(
        conn: &XCBConnection,
        screen: usize,
        title: &str,
        size: Option<(u32, u32)>,
    ) -> std::result::Result<(u32, u32, u32, u32), Box<dyn std::error::Error>> {
        let screen = &conn.setup().roots[screen];
        // The root window spans all monitors, so ask for the primary one.
        let monitor = conn.randr_get_monitors(screen.root, true)?.reply().ok().and_then(|r| {
            let m = r.monitors.iter().find(|m| m.primary).or(r.monitors.first())?;
            Some((m.x, m.y, m.width, m.height))
        });
        let (x, y, mw, mh) = monitor.unwrap_or((0, 0, screen.width_in_pixels, screen.height_in_pixels));
        let (w, h) = size.map_or((mw, mh), |(w, h)| (mw.min(w as u16), mh.min(h as u16)));
        let id = conn.generate_id()?;
        let aux = CreateWindowAux::new().background_pixel(screen.black_pixel).event_mask(EventMask::KEY_PRESS);
        let class = WindowClass::INPUT_OUTPUT;
        conn.create_window(x11rb::COPY_DEPTH_FROM_PARENT, id, screen.root, x, y, w, h, 0, class, 0, &aux)?.check()?;
        conn.change_property8(PropMode::REPLACE, id, AtomEnum::WM_NAME, AtomEnum::STRING, title.as_bytes())?;
        let atom = |name: &str| -> std::result::Result<u32, Box<dyn std::error::Error>> {
            Ok(conn.intern_atom(false, name.as_bytes())?.reply()?.atom)
        };
        let delete = atom("WM_DELETE_WINDOW")?;
        conn.change_property32(PropMode::REPLACE, id, atom("WM_PROTOCOLS")?, AtomEnum::ATOM, &[delete])?;
        // No title bar: "decorations" is given, and is 0.
        let motif = atom("_MOTIF_WM_HINTS")?;
        conn.change_property32(PropMode::REPLACE, id, motif, motif, &[2, 0, 0, 0, 0])?;
        // Keeps the chosen position, and with it the monitor. Flags: position and size set by the program.
        let hints = [1 << 2 | 1 << 3, x as u32, y as u32, w.into(), h.into(), 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        conn.change_property32(PropMode::REPLACE, id, AtomEnum::WM_NORMAL_HINTS, AtomEnum::WM_SIZE_HINTS, &hints)?;
        if size.is_none() {
            let states = [atom("_NET_WM_STATE_FULLSCREEN")?, atom("_NET_WM_STATE_ABOVE")?];
            conn.change_property32(PropMode::REPLACE, id, atom("_NET_WM_STATE")?, AtomEnum::ATOM, &states)?;
        }
        conn.map_window(id)?.check()?;
        conn.flush()?;
        Ok((id, delete, w.into(), h.into()))
    }
    pub fn create_surface(&self, entry: &ash::Entry, instance: &ash::Instance) -> Result<vk::SurfaceKHR> {
        let info = vk::XcbSurfaceCreateInfoKHR::default()
            .connection(self.conn.get_raw_xcb_connection().cast())
            .window(self.id);
        unsafe { khr::xcb_surface::Instance::new(entry, instance).create_xcb_surface(&info, None) }
            .at("vkCreateXcbSurfaceKHR")
    }
    /// Call regularly.
    pub fn pump(&self) -> Input {
        let mut input = Input::Nothing;
        loop {
            match self.conn.poll_for_event() {
                Ok(Some(Event::KeyPress(k))) if k.detail == self.escape => input = Input::Escape,
                Ok(Some(Event::ClientMessage(m))) if m.data.as_data32()[0] == self.delete => input = Input::Closed,
                Ok(Some(_)) => {}
                Ok(None) => return input,
                Err(_) => return Input::Lost,
            }
        }
    }
}
/// The key code of Esc depends on the keyboard.
fn escape_key(conn: &XCBConnection) -> u8 {
    const ESCAPE: u32 = 0xff1b;
    const USUAL: u8 = 9;
    let (first, last) = (conn.setup().min_keycode, conn.setup().max_keycode);
    let map = conn.get_keyboard_mapping(first, last - first + 1).ok().and_then(|c| c.reply().ok());
    let place = map.and_then(|m| {
        let per_key = m.keysyms_per_keycode.max(1) as usize;
        m.keysyms.chunks(per_key).position(|k| k.contains(&ESCAPE))
    });
    place.map_or(USUAL, |i| first + i as u8)
}
