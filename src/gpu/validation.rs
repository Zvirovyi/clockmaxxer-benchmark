//! The Khronos validation layer: finding it and collecting its messages.
use super::*;
use std::cell::RefCell;
use std::collections::HashMap;
use std::ffi::c_void;
use std::path::{Path, PathBuf};

pub const LAYER: &CStr = c"VK_LAYER_KHRONOS_validation";

thread_local! {
    /// The submission this thread is making, for messages.
    static CURRENT: RefCell<String> = const { RefCell::new(String::new()) };
}
pub fn set_current(what: &str) {
    CURRENT.with_borrow_mut(|c| {
        c.clear();
        c.push_str(what);
    });
}

#[derive(Default)]
struct Log {
    errors: u32,
    warnings: u32,
    seen: HashMap<String, u32>,
    text: Vec<String>,
}
pub struct Validation(Mutex<Log>);

impl Validation {
    pub fn install(entry: &ash::Entry, instance: &ash::Instance) -> Result<Box<Validation>> {
        use vk::{DebugUtilsMessageSeverityFlagsEXT as Sev, DebugUtilsMessageTypeFlagsEXT as Ty};
        let v = Box::new(Validation(Mutex::default())); // boxed: the driver keeps its address
        let info = vk::DebugUtilsMessengerCreateInfoEXT::default()
            .message_severity(Sev::WARNING | Sev::ERROR)
            .message_type(Ty::GENERAL | Ty::VALIDATION | Ty::PERFORMANCE)
            .pfn_user_callback(Some(on_message))
            .user_data(std::ptr::from_ref(&*v).cast_mut().cast());
        let f = ext::debug_utils::Instance::new(entry, instance);
        unsafe { f.create_debug_utils_messenger(&info, None) }.at("vkCreateDebugUtilsMessengerEXT")?;
        Ok(v)
    }
    pub fn log(&self) -> (u32, u32, Vec<String>) {
        let l = self.0.lock().unwrap();
        (l.errors, l.warnings, l.text.clone())
    }
}

unsafe extern "system" fn on_message(
    severity: vk::DebugUtilsMessageSeverityFlagsEXT,
    _: vk::DebugUtilsMessageTypeFlagsEXT,
    data: *const vk::DebugUtilsMessengerCallbackDataEXT,
    user: *mut c_void,
) -> vk::Bool32 {
    let (v, data) = unsafe { (&*user.cast::<Validation>(), &*data) };
    let text = |s: Option<&CStr>| s.map(|s| s.to_string_lossy().into_owned()).unwrap_or_default();
    let (id, mut msg) = unsafe { (text(data.message_id_name_as_c_str()), text(data.message_as_c_str())) };
    if msg.starts_with("Validation")
        && let Some(i) = msg.find("): ")
    {
        msg.drain(..i + 3);
    }
    let error = severity.contains(vk::DebugUtilsMessageSeverityFlagsEXT::ERROR);
    let what = CURRENT.with_borrow(|c| if c.is_empty() { String::new() } else { format!(" in \"{c}\"") });
    let key = format!("{} {id}{what}", if error { "ERROR" } else { "warning" });
    let mut l = v.0.lock().unwrap();
    if error {
        l.errors += 1;
    } else {
        l.warnings += 1;
    }
    let n = l.seen.entry(key.clone()).or_default();
    *n += 1;
    if *n == 1 && l.text.len() < 40 {
        l.text.push(format!("{key}: {msg}"));
    }
    vk::FALSE
}

/// Fails with advice when the layer is not installed. See `environment` for the copy that comes with Steam.
pub fn find_layer(entry: &ash::Entry) -> Result {
    let layers = unsafe { entry.enumerate_instance_layer_properties() }.at("vkEnumerateInstanceLayerProperties")?;
    if layers.iter().any(|l| l.layer_name_as_c_str() == Ok(LAYER)) {
        return Ok(());
    }
    Err("The Khronos validation layer was not found. Install your distribution's package \
         (Arch: vulkan-validation-layers) or Steam, or set CLOCKMAXXER_LAYER_DIR to its folder"
        .into())
}

fn steam_folders() -> Vec<PathBuf> {
    if cfg!(windows) {
        vec![r"C:\Program Files (x86)\Steam\bin\cef\cef.win64".into()]
    } else {
        let home = PathBuf::from(std::env::var_os("HOME").unwrap_or_default());
        [".local/share/Steam/steamrt64", ".steam/steam/steamrt64", ".local/share/Steam/ubuntu12_64"]
            .iter()
            .map(|d| home.join(d))
            .collect()
    }
}
/// Environment variables for a process that will use the layer. Steam's copy has no manifest, so one is written for it;
/// a layer installed by the system is still found, and is used unless CLOCKMAXXER_LAYER_DIR is set.
pub fn environment() -> Vec<(&'static str, String)> {
    let mut env = vec![
        ("VK_LAYER_ENABLES", "VK_VALIDATION_FEATURE_ENABLE_SYNCHRONIZATION_VALIDATION_EXT".to_string()),
        ("VK_LAYER_VALIDATE_SYNC", "1".to_string()),
    ];
    let lib = if cfg!(windows) { "VkLayer_khronos_validation.dll" } else { "libVkLayer_khronos_validation.so" };
    let own = std::env::var_os("CLOCKMAXXER_LAYER_DIR").map(PathBuf::from);
    let system = ["/usr/share", "/usr/local/share", "/etc"]
        .iter()
        .any(|d| Path::new(d).join("vulkan/explicit_layer.d/VkLayer_khronos_validation.json").exists());
    let folders = match own {
        Some(d) => vec![d],
        None if system => vec![],
        None => steam_folders(),
    };
    let Some(lib) = folders.iter().map(|d| d.join(lib)).find(|p| p.exists()) else { return env };
    // On Linux not in /tmp if possible: there, another user could put a manifest of their own in its place.
    let private = std::env::var_os("XDG_RUNTIME_DIR").map_or_else(std::env::temp_dir, PathBuf::from);
    let dir = private.join("clockmaxxer-vklayer");
    let manifest = format!(
        r#"{{"file_format_version":"1.2.0","layer":{{"name":"VK_LAYER_KHRONOS_validation","type":"GLOBAL","library_path":{:?},"api_version":"1.3.0","implementation_version":"1","description":"Khronos Validation Layer"}}}}"#,
        lib.display().to_string()
    );
    let written = std::fs::create_dir_all(&dir)
        .and_then(|_| std::fs::write(dir.join("VkLayer_khronos_validation.json"), manifest));
    if written.is_ok() {
        env.push(("VK_ADD_LAYER_PATH", dir.display().to_string()));
    }
    env
}
