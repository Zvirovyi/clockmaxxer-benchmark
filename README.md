# clockmaxxer-benchmark

Vulkan stress tests for AMD Radeon cards, for Linux and Windows. They push the GPU core clock as high as it will go, hit it with sudden real workloads at that clock, and report driver hangs, stalls and silent calculation errors.

Tested on one Radeon RX 9070 XT. It started as a hunt for a driver timeout (`0x141`) seen in games under Windows.

> **This can hang the graphics driver or restart the PC.** Close games and save your work first. Clean runs do not prove that an overclock is stable in games.

## Quick start

You need [Rust](https://rustup.rs) 1.89 or later. Then, in this folder:

```sh
cargo build --release
```

```sh
target/release/clockmaxxer selftest
```

```sh
target/release/clockmaxxer run peak --seconds 60
```

On Windows the program is `target\release\clockmaxxer.exe`. It is a single file with the compiled shaders inside. Reports, frame times and sensor logs go to `logs`.

### Window

There is also a window to pick a test, start and stop it, and watch clock, voltage, power and temperature. Build the benchmark first, then:

```sh
cargo gui
```

It is a separate program (`target/release/clockmaxxer-gui`) that starts the command above, so the same safety rules apply. It needs Rust 1.95 or later, and on Linux the development files of `xkbcommon`, `xkbcommon-x11`, `xcb`, `wayland`, `fontconfig` and `freetype`. The first build takes a few minutes.

- **Stop** ends the test early and still gives a verdict. Closing the window stops the test too.
- The window is drawn by the GPU under test. It is redrawn only twice a second during a run, but use the command line for the cleanest numbers.
- Most tests cover a whole monitor, so put the window on another one to watch.

### Requirements

- A graphics card and driver with Vulkan 1.3. `quick`, `game`, `ue`, `edge` and `peak` also need ray tracing, and `raster` needs mesh shaders
- Linux with Wayland (`libwayland-client.so.0`) or X11 (`libxcb.so.1`), and `libvulkan.so.1`; or Windows 11
- An AMD card for clock, voltage and power readings

## Tests

Pick one with `clockmaxxer run <test>`. Add others next to it with `--side-load a,b`.

| Test | What it does |
|---|---|
| `peak` | Holds the highest clock at low power, then hits it with full 4K frames and explosions |
| `ue` | A UE5-style 4K frame: indirect draws, 64-bit atomics, ray-traced GI, async post-processing, texture streaming |
| `edge` | The same frame held at set power levels from 290 W down to 200 W |
| `quick`, `game` | Boost and idle slams; `game` adds shader-compile and video memory bursts |
| `peakclock` | The smallest one: a tiny job holds the clock, full-GPU bursts land on it |
| `clockmax` | Rapid load bursts at maximum clock, with result checks |
| `clockhunt`, `coldpeak` | Compare tiny workloads to find the highest clock |
| `dutyhunt` | Compares job length and idle gaps |
| `siege` | A 4K, 240 fps load with many small draws. Its AltTab phase pauses on purpose |
| `siegeclock` | The same at maximum clock |
| `raster` | 4x MSAA, stencil, 64 pipelines per frame, mesh shaders |
| `vram` | Fills, frees and streams video memory. Keeps at least 1 GB free |
| `framegen` | Optical flow, interpolated frames and a separate present thread |

### Running tests together

With `--side-load` (or **alongside** in the window), each test sets itself up and sizes its load alone, one after another. Then all start at the same moment. The main test sets the length, and every test counts for the verdict.

This changes the load, not just its size. In one 8 second run each, `ue` with `peak` and `edge` swung the core voltage about nine times as often as `peak` alone and drew far more power on average, but the clock stayed about 100 MHz lower. So use it for sudden load changes, and run tests alone to reach the highest clock.

### Options of `run`

| Option | Effect |
|---|---|
| `--seconds <n>` | Length, 5 to 180. The default is 180 |
| `--side-load <a,b>` | More tests to run alongside |
| `--debug-layer` | Checks that the test itself is valid Vulkan. Not a stress result |
| `--inject-fault` | Self-test: must end with exit code 3 (`quick`, `game`) |
| `--logs <folder>` | Another place for the reports |
| `--force` | Starts even if a game is running |
| `--video` | Windows: adds hardware video encode and decode |
| `--capture` | Windows: records the main screen with the hardware encoder |
| `--second-screen` | Windows: plays a video in Microsoft Edge on the second monitor, using a temporary profile |

Other commands: `list` shows the tests, `hangs` lists GPU hangs the system recorded in the last 24 hours, and `selftest` checks the Vulkan layer, window and sensors in under a second of GPU time.

**Privacy:** `--capture` records whatever is on your main screen to a temporary file in `logs`. The file is deleted when it closes and is never sent anywhere.

`--debug-layer` needs the Khronos validation layer. A layer installed by your distribution is used first, otherwise the copy that comes with Steam. Set `CLOCKMAXXER_LAYER_DIR` to use another one.

### Exit codes

| Code | Meaning |
|---|---|
| 0 | No failure seen |
| 1 | Error in the test, or it could not run |
| 2 | Device lost: a real hang |
| 3 | Calculation errors |
| 4 | Stall without device loss |
| 5 | Invalid test (validation errors) |
| 6 | The system recorded a hang |

## Safety rules built in

- One GPU test at a time, enforced with a lock file.
- No test runs longer than 3 minutes.
- It will not start while Rainbow Six Siege, Stalker 2 or Stellar Blade is running. Other games are not detected.
- It never changes driver, clock or system settings. Set offsets yourself.

## Linux notes

- Under Wayland the window is a native one, otherwise X11 is used. `CLOCKMAXXER_WINDOW=x11` or `wayland` in the environment decides it by hand.
- Wayland: full-screen tests cover the monitor with the most pixels, in its real resolution whatever the display scale. Closing the window, for example with Alt+F4, ends the test early.
- X11: they cover the primary monitor, above all other windows, and cannot be closed. With display scaling, XWayland may report a size other than the monitor's own; tests then draw at 4K as usual and scale the image.
- Ctrl+C in the terminal stops a test in both cases.
- Wayland usually offers `mailbox` presentation and X11 `immediate`. Both leave the frame rate uncapped.
- The hang check reads the kernel log. Without the right to read it (group `systemd-journal`, `wheel` or `adm`), the program says that hangs were not checked.
- Mesa's RADV driver has no transfer queue by default, so copies run on a compute queue of their own.
- `raster` runs with RADV's primitive binning off (`RADV_DEBUG=nobinning`). With it, a few edge pixels differ in about 1 of 500 identical frames, which the bit-exact image check would report as wrong results.
- Mesa's shader cache is off during tests. Otherwise the shader-compile bursts would only work on the first run.

## Known limits

- **The Rust version has not been run on Windows yet.** Its Windows code passes the compiler checks, and the tests are the same code as on Linux. The window, sensors, hang check and the three Windows-only options are the parts to check first.
- The window (`cargo gui`) has only been built and used on Linux.
- `ue`, `edge` and `peak` check fixed test calculations, not the rendered image.
- Sensor readings cannot show true voltage droop.
- GPU-assisted validation has not been used.
- `clockmaxxer host` runs a test without the safety checks. It is only meant for the launcher.

## Layout

| Path | Contents |
|---|---|
| `src/main.rs`, `src/launcher.rs` | Command line; lock, processes and verdict |
| `src/gpu/` | The Vulkan layer |
| `src/host.rs` | What a test runs in: time, sensors, checks, report |
| `src/platform/` | Window, sensors, processes and hang records, for each system |
| `src/tests/` | One file per test or family of tests |
| `gui/` | The window, a separate crate built with [gpui](https://www.gpui.rs) |
| `shaders/` | Shader source, with the compiled files in `bin`. After changing one, run `clockmaxxer build-shaders --dxc <path>`, which needs [Microsoft's DXC](https://github.com/microsoft/DirectXShaderCompiler/releases), and build again |
| `windows/` | Video, screen capture and second-monitor extras |
| `docs/` | [Results](docs/RESULTS.md) |
| `legacy/dx12/` | The DirectX 12 version that produced the first results. It still runs: `legacy\dx12\run.ps1` |
| `legacy/` | First-generation tests, kept for reference |

This project is not affiliated with AMD, Ubisoft, GSC Game World or Epic Games.
