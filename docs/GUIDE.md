# Guide

Start with the [README](../README.md). This page has the details.

The commands here are written as `clockmaxxer`. From a downloaded archive that is `./clockmaxxer` in its folder, and `clockmaxxer.exe` on Windows. After building it yourself it is `target/release/clockmaxxer`.

## The window

`clockmaxxer-gui` shows clock, voltage, power and temperature. It starts the command line program next to it, so the same safety rules apply.

- **Cycle** and **Custom** select what to run and open its settings. **Start** is there, and so is the time for each test, which is the same for both.
- The cycle is the recommended way to check a card and is selected at first. It runs seven tests, one after another, and repeats them until you stop it or one fails: `clockmax`, `peak`, `game`, `siegeclock`, `raster`, then `ue` with `peak` and `edge`, then `game` with `vram`. Each takes 60 seconds unless you choose another time, with 5 seconds of rest in between. The window shows which test is running and which is next. If one fails, it names it and says what to do.
- A custom run is one test from the list of all tests. Pick one, and tick `ue`, `edge` or `vram` to run them at the same time. Some tests (`quick`, `peakclock`, `clockhunt`, `coldpeak`, `dutyhunt`) need an otherwise idle GPU or measure the clock, so they run alone here. On the command line every test can run alone or next to any other.
- **Previous runs** lists earlier runs with their length and result. A run is a whole cycle or one custom run. Open it to see each of its tests with its length, graphs and report. A test that failed or was interrupted is on top. The trash button removes a run with all its files, and **Undo** brings it back for five seconds. The files go to the trash of the desktop (with `gio`; without it they are deleted) or the recycle bin of Windows. If the last run was cut off, for example by a crash or a restart, the start menu says so.
- When a run ends, in whatever way, its page in the previous runs opens. It shows the result, what to do now, and the test that failed or ran last. The way back leads to the list and then to the start menu.
- **Charts:** drag across a chart to zoom all four to that time. The scales then fit what is shown, and short spikes stay visible. Below about 1.5 seconds, every saved reading is drawn. Drag again to zoom in further. A double click or **Reset zoom** shows the whole test again. During a run, a zoomed part stays in place until then or until the next test.
- **Esc** or **Stop** ends the whole run, not just the current test, and still gives a verdict. In the previous runs, Esc goes back one level. Closing the window stops the test too.
- It looks like a GTK 4 program with libadwaita, but uses neither. On GNOME it follows the light or dark style, the accent color and the buttons of the title bar. `CLOCKMAXXER_THEME=light` or `dark` in the environment decides the style by hand. Where the desktop draws the title bar, as on X11, that one is used.
- The window is drawn by the GPU under test. It is redrawn only twice a second during a run. With `clockmax` this made [no measurable difference](RESULTS.md#with-and-without-the-window); other tests were not compared.
- Most tests cover a whole monitor, so put the window on another one to watch.

## Stopping a test

Press **Esc** while the test or the window of the benchmark has the keyboard. With several tests, this ends all of them. Tests without a window of their own can be stopped with Esc in the benchmark's window, or with Ctrl+C in a terminal. Ctrl+C gives no verdict, and the run is then listed as cut off.

## After a crash or restart

Sensor readings, frame times and the current phase are written to `logs` during the test, and the disk is told to store them about once a second. So after a driver timeout or a forced restart, all but about the last second should still be there. Each run also has a file `run_<date>_<time>.txt`. It is written before the GPU gets any load, and gets a line when a test starts, when it ends, and at the end of the run. So it shows whether a run was cut off, and whether that was during a test or in the rest between two. `src/record.rs` describes the format.

When a new run starts, the oldest are deleted so that at most 50 stay, or fewer if their files take more than 2 GB. A run counts as one, however many tests it has, and is deleted with all its files. The newest run and the last one that was cut off are always kept. Logs without a `run_` file, from older versions, are never deleted.

`logs` is created in the folder the program is started from. If it was built in the repository, it is always the one there.

## What each test needs

A graphics card and driver with Vulkan 1.3. `quick`, `game`, `ue`, `edge` and `peak` also need ray tracing, and `raster` needs mesh shaders. The cycle uses all of these. Sensor readings need an AMD card, or an NVIDIA card with NVIDIA's own driver.

## Tests

Pick one with `clockmaxxer run <test>`. Add others next to it with `--side-load a,b`. `clockmaxxer cycle` runs the cycle described under [The window](#the-window); `--seconds` sets the length of each test.

| Test | What it does |
|---|---|
| `peak` | Holds the highest clock at low power, then hits it with full 4K frames and explosions |
| `ue` | A UE5-style 4K frame: indirect draws, 64-bit atomics, ray-traced GI, async post-processing, texture streaming |
| `edge` | The same frame held at set power levels from 290 W down to 200 W. On NVIDIA cards they [follow the power limit](#nvidia-cards) |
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

With `--side-load` (or **Also run** in the window), each test sets itself up and sizes its load alone, one after another. Then all start at the same moment. The main test sets the length, and every test counts for the verdict.

This changes the load, not just its size. In one 8 second run each, `ue` with `peak` and `edge` swung the core voltage about nine times as often as `peak` alone and drew far more power on average, but the clock stayed about 100 MHz lower. So use it for sudden load changes, and run tests alone to reach the highest clock. The numbers are in [Results](RESULTS.md#tests-alone-and-together).

### Options of `run`

| Option | Effect |
|---|---|
| `--seconds <n>` | Length, 5 to 180. The default is 180 |
| `--side-load <a,b>` | More tests to run alongside |
| `--debug-layer` | Checks that the test itself is valid Vulkan. Not a stress result |
| `--inject-fault` | Self-test: must end with exit code 3 (`quick`, `game`) |
| `--logs <folder>` | Another place for the reports |
| `--force` | Starts even if a game is running |

Other commands: `list` shows the tests, `hangs` lists GPU hangs the system recorded in the last 24 hours, and `selftest` checks the Vulkan layer, window and sensors in under a second of GPU time.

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
| 7 | Stopped by the user, no failure seen until then |

## Safety rules built in

- One GPU test at a time, enforced with a lock file.
- No test runs longer than 3 minutes. A cycle repeats its tests, so in total it runs until you stop it.
- It will not start while Rainbow Six Siege, Stalker 2 or Stellar Blade is running. Other games are not detected.
- It never changes driver, clock or system settings. Set offsets yourself.

## NVIDIA cards

None of this has been run on an NVIDIA card yet. To check the basics first, run `clockmaxxer selftest`: it shows the sensor readings and puts almost no load on the card.

- **Sensors** come from NVML, a library of NVIDIA's driver, on Linux and Windows. With the open Nouveau and NVK drivers there are no readings, but the tests can still run.
- **Voltage** comes from a call that NVIDIA does not document. If a driver does not answer it, the voltage is shown as 0 and everything else still works.
- **Temperature** is that of the GPU as a whole. On AMD cards it is the hotspot, which is higher, so the two cannot be compared. The column in the log files is called `HotspotTempC` for both.
- **Power levels:** `peak` and `edge` hold levels made for the RX 9070 XT and its 304 W limit. On NVIDIA cards they are the same share of the power limit in force. With a 200 W limit, for example, `edge` goes from 191 W down to 132 W. On AMD cards the levels are fixed.
- **Hang check on Linux:** it looks for the errors ("Xid") that NVIDIA's driver writes to the kernel log when the GPU stops, faults or drops off the bus. Error 45 is left out, because it is also logged when a program is ended by force. Another program can cause some of the same errors, so look at the lines it prints.
- **Hang check on Windows:** it uses the records of Windows itself, which do not depend on the make of the card.
- **Clock counts:** the reports count readings and hits at 3300 MHz or more, a mark chosen for the RX 9070 XT. Few NVIDIA cards get there, so expect 0.
- **`raster`** compares images bit by bit. Whether NVIDIA's driver draws identical frames identically is not known. If it reports wrong results at stock settings, suspect the test, not the card.
- **Shader cache:** on Linux it is turned off with `__GL_SHADER_DISK_CACHE=0`. NVIDIA describes that setting for OpenGL only, so with Vulkan the shader-compile bursts may only work on the first run.

## Linux notes

- Wayland needs `libwayland-client.so.0`, X11 needs `libxcb.so.1`, and both need `libvulkan.so.1`.
- Under Wayland the window is a native one, otherwise X11 is used. `CLOCKMAXXER_WINDOW=x11` or `wayland` in the environment decides it by hand.
- Wayland: full-screen tests cover the monitor with the most pixels, in its real resolution whatever the display scale. Esc, or closing the window, for example with Alt+F4, ends the test early.
- X11: they cover the primary monitor, above other windows. Esc or closing the window ends the test early. With display scaling, XWayland may report a size other than the monitor's own; tests then draw at 4K as usual and scale the image.
- Wayland usually offers `mailbox` presentation and X11 `immediate`. Both leave the frame rate uncapped.
- The hang check reads the kernel log. Without the right to read it (group `systemd-journal`, `wheel` or `adm`), the program says that hangs were not checked.
- Mesa's RADV driver has no transfer queue by default, so copies run on a compute queue of their own.
- `raster` runs with RADV's primitive binning off (`RADV_DEBUG=nobinning`). With it, a few edge pixels differ in about 1 of 500 identical frames, which the bit-exact image check would report as wrong results.
- Mesa's shader cache is off during tests. Otherwise the shader-compile bursts would only work on the first run.

## Known limits

- **The Rust version has not been run on Windows yet.** The code of both programs passes the compiler checks for Windows, and the tests are the same code as on Linux. The window, sensors and hang check are the parts to check first.
- **No NVIDIA card has been tested yet.** See [NVIDIA cards](#nvidia-cards).
- **No undervolted card has been tested yet**, so it is not known which test finds an unstable undervolt first, or how reliably.
- No test uses the AI hardware of the card, as FSR 4 does.
- `ue`, `edge` and `peak` check fixed test calculations, not the rendered image.
- On Windows, a run that was cut off is found too, but the window cannot tell whether the PC was restarted.
- Sensor readings cannot show true voltage droop.
- GPU-assisted validation has not been used.
