//! The compiled shaders, embedded by build.rs. Names are `<file>.<entry point>`.
use crate::error::Result;

include!(concat!(env!("OUT_DIR"), "/shaders.rs"));

pub fn get(name: &str) -> Result<&'static [u8]> {
    match SHADERS.binary_search_by_key(&name, |s| s.0) {
        Ok(i) => Ok(SHADERS[i].1),
        Err(_) => Err(format!("Shader not found: {name}").into()),
    }
}
/// The entry point part of a shader name.
pub fn entry(name: &str) -> &str {
    name.rsplit('.').next().unwrap_or(name)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn all_shaders_are_spirv_and_findable() {
        assert!(!SHADERS.is_empty());
        for (name, code) in SHADERS {
            assert_eq!(code[..4], [0x03, 0x02, 0x23, 0x07], "{name}");
            assert_eq!(get(name).unwrap().len(), code.len());
        }
    }
}
