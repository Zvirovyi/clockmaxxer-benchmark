//! Embeds every compiled shader in `shaders/bin`, so the program is a single file.
use std::{env, fmt::Write, fs, path::Path};

fn main() {
    let bin = Path::new(&env::var("CARGO_MANIFEST_DIR").unwrap()).join("shaders/bin");
    println!("cargo:rerun-if-changed={}", bin.display());
    let mut files: Vec<_> = fs::read_dir(&bin)
        .expect("shaders/bin is missing")
        .map(|e| e.unwrap().path())
        .filter(|p| p.extension().is_some_and(|e| e == "spv"))
        .collect();
    files.sort();
    let mut out = String::from("pub static SHADERS: &[(&str, &[u8])] = &[\n");
    for f in &files {
        let name = f.file_stem().unwrap().to_str().unwrap();
        writeln!(out, "    ({name:?}, include_bytes!({:?})),", f.display().to_string()).unwrap();
    }
    out.push_str("];\n");
    fs::write(Path::new(&env::var("OUT_DIR").unwrap()).join("shaders.rs"), out).unwrap();
}
