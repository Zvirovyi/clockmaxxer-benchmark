use crate::error::{At, Result};
use ash::{khr, vk};
use x11rb::connection::Connection;
use x11rb::protocol::randr::ConnectionExt as _;
use x11rb::protocol::xproto::{AtomEnum, ConnectionExt as _, CreateWindowAux, PropMode, WindowClass};
use x11rb::wrapper::ConnectionExt as _;
use x11rb::xcb_ffi::XCBConnection;

/// Borderless X11 window on the primary monitor. Works under Wayland through XWayland.
pub struct Window {
    conn: XCBConnection,
    id: u32,
    pub size: (u32, u32),
}
impl Window {
    /// `size` = None covers the whole primary monitor.
    pub fn open(title: &str, size: Option<(u32, u32)>) -> Result<Window> {
        x11rb::xcb_ffi::load_libxcb().map_err(|e| format!("libxcb was not found: {e}"))?;
        let (conn, screen) =
            XCBConnection::connect(None).map_err(|e| format!("No X11 display (is DISPLAY set?): {e}"))?;
        Self::create(&conn, screen, title, size)
            .map(|(id, w, h)| Window { conn, id, size: (w, h) })
            .map_err(|e| format!("Cannot open a window: {e}").into())
    }
    fn create(
        conn: &XCBConnection,
        screen: usize,
        title: &str,
        size: Option<(u32, u32)>,
    ) -> std::result::Result<(u32, u32, u32), Box<dyn std::error::Error>> {
        let screen = &conn.setup().roots[screen];
        // The root window spans all monitors, so ask for the primary one.
        let monitor = conn.randr_get_monitors(screen.root, true)?.reply().ok().and_then(|r| {
            let m = r.monitors.iter().find(|m| m.primary).or(r.monitors.first())?;
            Some((m.x, m.y, m.width, m.height))
        });
        let (x, y, mw, mh) = monitor.unwrap_or((0, 0, screen.width_in_pixels, screen.height_in_pixels));
        let (w, h) = size.map_or((mw, mh), |(w, h)| (mw.min(w as u16), mh.min(h as u16)));
        let id = conn.generate_id()?;
        let aux = CreateWindowAux::new().background_pixel(screen.black_pixel).override_redirect(1); // no decorations
        let class = WindowClass::INPUT_OUTPUT;
        conn.create_window(x11rb::COPY_DEPTH_FROM_PARENT, id, screen.root, x, y, w, h, 0, class, 0, &aux)?.check()?;
        conn.change_property8(PropMode::REPLACE, id, AtomEnum::WM_NAME, AtomEnum::STRING, title.as_bytes())?;
        conn.map_window(id)?.check()?;
        conn.flush()?;
        Ok((id, w.into(), h.into()))
    }
    pub fn create_surface(&self, entry: &ash::Entry, instance: &ash::Instance) -> Result<vk::SurfaceKHR> {
        let info = vk::XcbSurfaceCreateInfoKHR::default()
            .connection(self.conn.get_raw_xcb_connection().cast())
            .window(self.id);
        unsafe { khr::xcb_surface::Instance::new(entry, instance).create_xcb_surface(&info, None) }
            .at("vkCreateXcbSurfaceKHR")
    }
    /// Call regularly.
    pub fn pump(&self) {
        while let Ok(Some(_)) = self.conn.poll_for_event() {}
    }
}
