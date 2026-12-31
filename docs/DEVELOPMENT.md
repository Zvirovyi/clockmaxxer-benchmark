# Development

## Build

You need [Rust](https://rustup.rs) 1.89 or later for the benchmark, and 1.95 or later for the window. In the folder of the repository:

```sh
cargo build --release
target/release/clockmaxxer selftest
```

The program is a single file with the compiled shaders inside. `selftest` checks the Vulkan layer, window and sensors in under a second of GPU time.

Then build and open the window:

```sh
cargo gui
```

It is a separate program, `target/release/clockmaxxer-gui`. On Linux it needs the development files of `xkbcommon`, `xkbcommon-x11`, `xcb`, `wayland`, `fontconfig` and `freetype`. The first build takes a few minutes.

## Unit tests

They put no load on the GPU:

```sh
cargo test --workspace -- --test-threads=1
```

One at a time, because tests that start programs sometimes fail when they run in parallel.

## Releases

GitHub builds the benchmark and the window for Linux and Windows when a version tag is pushed, and attaches both archives to a release of that name:

```sh
git tag v0.1.0
git push origin v0.1.0
```

A tag with a hyphen, such as `v0.1.1-test`, makes a pre-release for testing. The last normal release stays the latest one.

The unit tests run first, and nothing is published if they or a build fail on either system. To try the builds without a release, start **Release** by hand on the repository's Actions page. The archives are then at the bottom of that run's page.

The Linux programs need the glibc of the system they are built on or a later one, which is 2.39 for now. `clockmaxxer host` runs a test without the safety checks. It is only meant for the launcher.

## Layout

| Path | Contents |
|---|---|
| `src/main.rs`, `src/launcher.rs` | Command line; lock, processes and verdict |
| `src/gpu/` | The Vulkan layer |
| `src/host.rs` | What a test runs in: time, sensors, checks, report |
| `src/plan.rs` | The tests of a cycle |
| `src/record.rs` | The file of a run: its tests, and whether it was cut off |
| `src/platform/` | Window, sensors, processes and hang records, for each system. `nvidia.rs` is for NVIDIA cards on both |
| `src/tests/` | One file per test or family of tests |
| `.github/` | The release build, and the script that collects the license notices of the libraries |
| `gui/` | The window, a separate crate built with [gpui](https://www.gpui.rs) |
| `shaders/` | Shader source, with the compiled files in `bin`. After changing one, run `clockmaxxer build-shaders --dxc <path>`, which needs [Microsoft's DXC](https://github.com/microsoft/DirectXShaderCompiler/releases), and build again |
| `docs/` | [Guide](GUIDE.md), [Results](RESULTS.md) and this page |
