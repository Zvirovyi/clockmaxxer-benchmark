# Results: one RX 9070 XT, 27-28 December 2026

ASUS Radeon RX 9070 XT, Ryzen 7 9800X3D, Windows 11 26H2, Adrenalin 26.12.1. Every chip is different, so treat these as one example. Most settings were run once. No undervolt has been tested so far.

## Maximum clock

Highest reading from `peak` and `clockmax`, 60 seconds each:

| Max frequency offset | Highest clock | Result |
|---|---|---|
| 0 | about 3330 MHz | Clean |
| +100 MHz | 3426 MHz | Clean (`peak` and `siegeclock`) |
| +150 MHz | 3479 MHz | Clean, heavy loads included |
| +200 MHz | 3532 MHz | Clean, light tests only |
| +250 MHz | 3577 MHz | Clean, light tests only |
| +300 MHz | 3628 MHz | Clean, light tests only |
| +350 MHz | 3678 MHz | Clean, light tests only |
| +400 MHz | 3729 MHz | Clean, light tests only |

- **The limit at stock is voltage**, about 1180 mV. No workload got meaningfully past 3335 MHz in these runs, across 14 probes and 23 combinations of job length and gap. One earlier run read 3343 MHz and was not reproduced.
- **The extra clock is real in light compute work.** At +400 MHz the clock was 12% higher, and fixed jobs finished 12-14% faster. The stock run had hardware-accelerated GPU scheduling (HAGS) off and the +400 run had it on.
- **Heavy loads were not tested above +150 MHz**, so these numbers do not show a stable overclock.

## What moves the clock

| Setting | Effect |
|---|---|
| Clock offset | Raises the peak and medium loads. At +150 MHz, steady `siege` phases gained about 90 MHz |
| +10% power limit | No change to the peak. Full-load 4K went from 2880 to 3042 MHz. No extra frames in `siege` |
| Lower power draw | The peak needs less than about 110 W. Fully loaded 4K at stock ran at about 2600-3000 MHz |
| Temperature | Roughly 1 MHz per degree C |
| HAGS on or off | No visible difference |

## Driver timeouts

**No valid test here has caused a driver timeout.** That includes HAGS on and off, brief power readings up to 582 W, about 1 TB of video memory traffic in a minute, and all loads running together. The one hang came from a first-generation test with a known bug, a ray tracing structure overwritten while in use.

Three real hangs in Rainbow Six Siege were confirmed from Windows kernel dumps on this card with Adrenalin 26.12.1. They came 8 to 9 minutes after launch, and Windows had to reset one GPU engine each time. The dumps do not show which engine or shader was responsible. The hangs have not been seen since a reboot, at about the time HAGS was turned on. That link is not proven.

## Vulkan compared with DirectX 12

All results above came from the DirectX 12 version, which has since been removed. The last commit that contains it, in `legacy/`, is 5ac268a. On 28 December 2026 every test was ported to Vulkan and run once in both, 30 seconds each at stock settings. No run had a hang or a wrong value.

| Test | DirectX 12 | Vulkan |
|---|---|---|
| `clockmax`, highest clock | 3331 MHz | 3331 MHz |
| `clockhunt`, highest clock | 3330 MHz | 3332 MHz |
| `coldpeak`, highest clock | 3333 MHz | 3333 MHz |
| `dutyhunt`, highest clock | 3337 MHz | 3335 MHz |
| `peak`, highest power reading | 478 W | 541 W |
| `ue`, highest power reading | 501 W | 533 W |
| `siege`, Round phase | 240 fps, 2.8 ms GPU | 240 fps, 3.0 ms GPU |
| `siegeclock`, average clock before a flash | 3299 MHz | 3261 MHz |
| `raster` | 1918 fps | 1281 fps |
| `vram`, streamed per second | 16 GB | 14 GB |
| `framegen` | 99.9 fps | 99.8 fps |

- The `raster` and `vram` figures for Vulkan are from later 20 and 15 second runs, after changes to both tests.
- **The peak clock is the same**, which fits a limit set by the card and not by the programming interface.
- In `raster`, the mesh shader pass takes 0.22 ms per frame in Vulkan and 0.12 ms in DirectX 12, even with every pixel rejected.
- `vram` works differently: Vulkan has no call to evict memory, so blocks are really freed and allocated again.

## Rust version on Linux

On 31 December 2026 the tests were ported from C# to Rust and run on the same model of card under Linux 7.3.11 with Mesa 26.3.3 (RADV), GNOME on Wayland, stock settings. Every test ran once for 8 to 10 seconds with the validation layer (0 errors, 0 warnings) and at least once without it. No run had a hang. These are short runs, so they show that the port works, not that the card is stable.

| Test | Windows, C# | Linux, Rust |
|---|---|---|
| `clockmax`, highest clock | 3331 MHz | 3337 MHz |
| `coldpeak`, highest clock | 3333 MHz | 3325 MHz |
| `dutyhunt`, highest clock | 3335 MHz | 3340 MHz |
| `siege`, Round phase | 240 fps, 3.0 ms GPU | 240 fps, 3.1 ms GPU |
| `raster` | 1281 fps | 1438 fps |
| `vram`, streamed per second | 14 GB | 18 GB |
| `framegen` | 99.8 fps | 100.0 fps |

- The table is from the X11 window. The ten tests with a window were then run again in a native Wayland window, once with the validation layer and once without: no errors, no wrong values, and the same clocks within the usual spread. `siege` held 240 fps at 2.8 ms GPU, drawing to the 4K monitor without scaling.
- **`clockhunt` varies between runs.** One run reached 3331 MHz, as on Windows; three others stayed near 3180-3200 MHz. In those the core voltage peaked near 1.09-1.12 V instead of 1.18 V. The reason is not known. These runs gave each workload under a second.
- **`raster` first reported wrong pixels, and the cause was the driver's primitive binning.** In about 1 of 500 identical frames, 4 to 30 edge pixels came out differently. It also happened with nothing else running on the GPU, and the same pixels returned with the same values. With binning off, 10,615 checks in a row were equal. `raster` therefore runs with binning off on Linux.
- Whether this is a fault in Mesa or in the hardware is not known.

## Tests alone and together

On 31 December 2026, same Linux system, stock settings, **one run each**. The figures come from the sensor log of the main test, about 260 readings a second, without setup and waiting.

| Run | Measured time | Average / highest clock | Average / highest power | Voltage swings of 50 mV or more |
|---|---|---|---|---|
| `peak` alone | 8.0 s | 3230 / 3333 MHz | 161 / 532 W | 9 per second |
| `ue` with `peak` and `edge`, first version | 12.3 s | 3187 / 3332 MHz | 181 / 546 W | 34 per second |
| `ue` with `peak` and `edge`, now | 8.1 s | 2866 / 3219 MHz | 301 / 544 W | 86 per second |
| `game` with `vram`, now | 8.3 s | 3263 / 3333 MHz | 159 / 502 W | 14 per second |

No run had a hang or a wrong value. The first-version run was ended early by closing its window.

- **The first version made the load far too small.** Its tests sized themselves while the others were already running, so `ue` chose a scale of 0.04. Now each sizes itself alone, and `ue` chose 2.85, about the same as `peak` alone.
- **Together, the voltage changes about nine times as often as with `peak` alone**, but the highest clock was 114 MHz lower. That fits the higher average power, though the cause was not tested separately.
- So the two kinds of run stress different things, and the cycle uses both.
- A swing is counted when the voltage reading turns back by at least 50 mV. Faster changes than the sensor shows are missed.

## With and without the window

On 31 December 2026, same Linux system, stock settings: `clockmax` for 30 seconds, **5 runs with the window** showing the run live and **5 from the command line**, taking turns, with 20 seconds between them. Mean of the 5 runs, with the lowest and highest run in brackets, from the whole sensor log:

| | With the window | Without |
|---|---|---|
| Average clock | 3182 MHz (3169-3196) | 3174 MHz (3145-3207) |
| Highest clock | 3335 MHz (3335-3337) | 3336 MHz (3335-3337) |
| Average power | 96.1 W (92.0-102.5) | 93.0 W (90.7-97.1) |
| Highest power | 434 W (428-445) | 431 W (429-434) |
| Average voltage | 1130 mV (1128-1133) | 1129 mV (1122-1137) |
| Highest voltage | 1187 mV (1182-1191) | 1187 mV (1181-1192) |
| Highest hotspot | 72 °C (71-73) | 72 °C (71-72) |
| Load bursts | 156.4 (156-157) | 156.4 (156-158) |

No run had a hang or a wrong value.

- **No difference is larger than the spread between runs.** With 5 runs each, a small one, such as a few watts, could still be hidden.
- The window's own drawing used 0.03-0.04% of the GPU's time. The work of the desktop to show it is not in that figure.
- Only `clockmax` was compared. It leaves the GPU idle between bursts, so this says nothing about how smooth the window is during heavy tests.
