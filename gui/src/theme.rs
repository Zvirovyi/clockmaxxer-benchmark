//! The look of GTK 4 with libadwaita. All values come from the stylesheet of libadwaita 1.10 (gtk.css); the names are its own.
//! Text colors of the accent, success, warning and error are its formula: the same color with the lightness of oklab at most
//! 0.5, or at least 0.85 if dark.
use gpui::{BoxShadow, Rgba, WindowAppearance, hsla, px, rgb};

#[derive(Clone, Copy, PartialEq, Debug)]
pub struct Theme {
    pub window: Rgba,
    /// Text. Most lines and fills are this color with less opacity.
    fg: Rgba,
    pub headerbar: Rgba,
    pub headerbar_shade: Rgba,
    pub card: Rgba,
    /// Between the rows of a list
    pub card_shade: Rgba,
    pub active_toggle: Rgba,
    pub accent_bg: Rgba,
    pub accent: Rgba,
    pub success: Rgba,
    pub warning: Rgba,
    pub error: Rgba,
    pub destructive_bg: Rgba,
}
/// Corner radii
pub const WINDOW_RADIUS: f32 = 15.0;
pub const CARD_RADIUS: f32 = 12.0;
pub const ROW_RADIUS: f32 = 9.0;
pub const HEADERBAR: f32 = 47.0;
/// On filled buttons
pub const ON_ACCENT: u32 = 0xffffff;

/// Name in the settings of GNOME, background, text if light, text if dark
const ACCENTS: [(&str, u32, u32, u32); 9] = [
    ("blue", 0x3584e4, 0x0461be, 0x81d0ff),
    ("teal", 0x2190a4, 0x007184, 0x7bdff4),
    ("green", 0x3a944a, 0x15772e, 0x8de698),
    ("yellow", 0xc88800, 0x905300, 0xffc057),
    ("orange", 0xed5b00, 0xb62200, 0xff9c5b),
    ("red", 0xe62d42, 0xc00023, 0xff888c),
    ("pink", 0xd56199, 0xa2326c, 0xffa0d8),
    ("purple", 0x9141ac, 0x8939a4, 0xfba7ff),
    ("slate", 0x6f8396, 0x526678, 0xbbd1e5),
];

fn with(color: u32, opacity: f32) -> Rgba {
    Rgba { a: opacity, ..rgb(color) }
}
impl Theme {
    pub fn new(dark: bool, accent: &str) -> Theme {
        let (_, bg, light_text, dark_text) = *ACCENTS.iter().find(|a| a.0 == accent).unwrap_or(&ACCENTS[0]);
        if dark {
            Theme {
                window: rgb(0x222226),
                fg: rgb(0xffffff),
                headerbar: rgb(0x2e2e32),
                headerbar_shade: with(0x000006, 0.36),
                card: with(0xffffff, 0.08),
                card_shade: with(0x000006, 0.36),
                active_toggle: with(0xffffff, 0.2),
                accent_bg: rgb(bg),
                accent: rgb(dark_text),
                success: rgb(0x78e9ab),
                warning: rgb(0xffc252),
                error: rgb(0xff938c),
                destructive_bg: rgb(0xc01c28),
            }
        } else {
            Theme {
                window: rgb(0xfafafb),
                fg: with(0x000006, 0.8),
                headerbar: rgb(0xffffff),
                headerbar_shade: with(0x000006, 0.12),
                card: rgb(0xffffff),
                card_shade: with(0x000006, 0.07),
                active_toggle: rgb(0xffffff),
                accent_bg: rgb(bg),
                accent: rgb(light_text),
                success: rgb(0x007c3d),
                warning: rgb(0x905400),
                error: rgb(0xc30000),
                destructive_bg: rgb(0xe01b24),
            }
        }
    }
    pub fn fg(&self) -> Rgba {
        self.fg
    }
    /// The text color with this much of its opacity.
    pub fn tint(&self, part: f32) -> Rgba {
        Rgba { a: self.fg.a * part, ..self.fg }
    }
    /// Text of less importance
    pub fn dim(&self) -> Rgba {
        self.tint(0.55)
    }
    pub fn border(&self) -> Rgba {
        self.tint(0.15)
    }
}
pub fn card_shadow() -> Vec<BoxShadow> {
    [(0., 0., 1., 0.03), (1., 3., 1., 0.07), (2., 6., 2., 0.03)].map(shadow).to_vec()
}
pub fn window_shadow() -> Vec<BoxShadow> {
    [(0., 14., 5., 0.15), (0., 5., 2., 0.10), (0., 0., 1., 0.05)].map(shadow).to_vec()
}
/// Distance down, blur, spread, opacity
fn shadow((down, blur, spread, opacity): (f32, f32, f32, f32)) -> BoxShadow {
    BoxShadow::new(px(0.), px(down), hsla(0., 0., 0., opacity)).blur_radius(px(blur)).spread_radius(px(spread))
}

/// As the desktop is set up. CLOCKMAXXER_THEME=light or dark decides it by hand.
pub fn is_dark(desktop: WindowAppearance) -> bool {
    match std::env::var("CLOCKMAXXER_THEME").as_deref() {
        Ok("dark") => true,
        Ok("light") => false,
        _ => matches!(desktop, WindowAppearance::Dark | WindowAppearance::VibrantDark),
    }
}
/// The accent color chosen in GNOME, by name. Empty elsewhere.
pub fn accent() -> String {
    if cfg!(any(test, windows)) {
        return String::new();
    }
    let o = std::process::Command::new("gsettings").args(["get", "org.gnome.desktop.interface", "accent-color"]).output();
    o.map(|o| String::from_utf8_lossy(&o.stdout).trim().trim_matches('\'').to_string()).unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Contrast of WCAG between a color, laid over a background, and that background.
    fn contrast(color: Rgba, on: Rgba) -> f32 {
        let over = |c: f32, b: f32| c * color.a + b * (1.0 - color.a);
        let light = |r: f32, g: f32, b: f32| {
            let l = |c: f32| if c <= 0.04045 { c / 12.92 } else { ((c + 0.055) / 1.055).powf(2.4) };
            0.2126 * l(r) + 0.7152 * l(g) + 0.0722 * l(b)
        };
        let (a, b) = (light(over(color.r, on.r), over(color.g, on.g), over(color.b, on.b)), light(on.r, on.g, on.b));
        (a.max(b) + 0.05) / (a.min(b) + 0.05)
    }
    #[test]
    fn text_and_curves_can_be_read_in_light_and_dark() {
        for (accent, ..) in ACCENTS {
            for dark in [false, true] {
                let t = Theme::new(dark, accent);
                for color in [t.fg(), t.accent, t.success, t.warning, t.error] {
                    assert!(contrast(color, t.window) >= 4.5, "{accent} {dark} {color:?}");
                }
                assert!(contrast(t.dim(), t.window) >= 3.0);
            }
        }
    }
    #[test]
    fn an_unknown_accent_is_blue() {
        assert_eq!(Theme::new(true, ""), Theme::new(true, "blue"));
        assert_ne!(Theme::new(true, "green"), Theme::new(true, "blue"));
    }
}
