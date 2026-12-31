//! Compiles shaders/*.hlsl to shaders/bin/*.spv with Microsoft's DXC. Only needed after changing a shader; rebuild afterwards.
//! Each .hlsl lists its entry points in the first line, for example:  // entries: cs_6_6 CSMain, vs_6_5 VSMain
use std::path::Path;
use std::process::Command;

#[rustfmt::skip]
const OPTIONS: &[&str] = &[
    "-spirv", "-fspv-target-env=vulkan1.3", "-O3", "-enable-16bit-types", "-fvk-use-dx-layout",
    "-fspv-use-unknown-image-format",
    // register t0 -> binding 100, u0 -> 200, s0 -> 300, b0 -> 400, in descriptor set = register space
    "-fvk-t-shift", "100", "all", "-fvk-u-shift", "200", "all", "-fvk-s-shift", "300", "all", "-fvk-b-shift", "400", "all",
];

/// Target and entry point pairs. None for include files, which have no list.
fn entries(source: &str) -> Option<Vec<(&str, &str)>> {
    let list = source.lines().next()?.strip_prefix("// entries:")?;
    list.split(',').map(|e| e.trim().split_once(' ')).collect()
}

pub fn run(dxc: &Path, only: Option<&str>) -> i32 {
    let dir = Path::new("shaders");
    let Ok(files) = std::fs::read_dir(dir) else {
        println!("No shaders folder here. Run this in the repository.");
        return 1;
    };
    let mut files: Vec<_> = files.flatten().map(|f| f.path()).collect();
    files.sort();
    let (mut done, mut failed) = (0, 0);
    for f in files.iter().filter(|f| f.extension().is_some_and(|e| e == "hlsl")) {
        let name = f.file_stem().unwrap_or_default().to_string_lossy();
        if only.is_some_and(|o| o != name) {
            continue;
        }
        let source = std::fs::read_to_string(f).unwrap_or_default();
        for (target, entry) in entries(&source).unwrap_or_default() {
            let out = dir.join("bin").join(format!("{name}.{entry}.spv"));
            let mut c = Command::new(dxc);
            c.args(OPTIONS).args(["-T", target, "-E", entry, "-I"]).arg(dir).arg("-Fo").arg(out).arg(f);
            match c.output() {
                Ok(o) if o.status.success() => done += 1,
                Ok(o) => {
                    failed += 1;
                    println!("FAILED {name} {entry}");
                    String::from_utf8_lossy(&o.stderr).lines().take(8).for_each(|l| println!("  {l}"));
                }
                Err(e) => {
                    println!("Cannot start {}: {e}. Set --dxc to its full path.", dxc.display());
                    return 1;
                }
            }
        }
    }
    println!("compiled {done}, failed {failed}");
    (failed > 0 || done == 0) as i32
}

#[cfg(test)]
mod tests {
    use super::*;
    /// Every compiled shader has a source, and the other way round.
    #[test]
    fn sources_and_binaries_match() {
        let dir = Path::new(env!("CARGO_MANIFEST_DIR")).join("shaders");
        let mut names = Vec::new();
        for f in std::fs::read_dir(dir).unwrap().flatten().map(|f| f.path()) {
            if f.extension().is_some_and(|e| e == "hlsl") {
                let source = std::fs::read_to_string(&f).unwrap();
                let name = f.file_stem().unwrap().to_string_lossy().into_owned();
                names.extend(entries(&source).unwrap_or_default().iter().map(|e| format!("{name}.{}", e.1)));
            }
        }
        names.sort();
        let built: Vec<&str> = crate::shaders::SHADERS.iter().map(|s| s.0).collect();
        assert_eq!(names, built);
    }
}
