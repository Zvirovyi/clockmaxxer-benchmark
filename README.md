# clockmaxxer-benchmark

DirectX 12 stress tests for AMD Radeon cards on Windows. They push the GPU core clock as high as it will go, hit it with sudden real workloads at that clock, and report driver hangs, stalls and silent calculation errors.

Built and tested on one Radeon RX 9070 XT. It started as a hunt for a driver timeout (`0x141`) seen in games.

> **This can hang the graphics driver or restart the PC.** Close games and save your work first. Clean runs do not prove that an overclock is stable in games.

## Quick start

```powershell
powershell -ExecutionPolicy Bypass -File .\run.ps1 -Mode peak -Seconds 60
powershell -ExecutionPolicy Bypass -File .\run.ps1 -Main clockmax -Seconds 60
```

There is nothing to build. The C# source is compiled in memory by Windows PowerShell each time, and no `.exe` is created. Reports, frame times and sensor logs go to `logs\`.

### Requirements

- Windows 11 with Windows PowerShell 5.1
- An AMD Radeon card with ray tracing. Clock, voltage and power readings use AMD's `atiadlxx.dll`, which comes with the driver
- `dxcompiler.dll` and `dxil.dll`. By default they are loaded from Steam (`C:\Program Files (x86)\Steam\bin\cef\cef.win64`). To use another copy, set `CLOCKMAXXER_DXC_DIR` to its folder
- For `-DebugLayer`: the Windows optional feature "Graphics Tools"

## Tests

Main modes, used as `-Mode <name>`:

| Mode | What it does |
|---|---|
| `peak` | Holds the highest clock at low power, then hits it with full 4K frames and explosions |
| `ue` | A UE5-style 4K frame: indirect draws, 64-bit atomics, ray-traced GI, async post-processing, texture streaming |
| `edge` | The same frame held at set power levels from 290 W down to 200 W |
| `quick`, `game` | Boost and idle slams; `game` adds shader-compile and video memory bursts |
| `video` | 4K hardware video encode and decode only |

Loads in `loads\`. Run one alone with `-Main <name>`, or several next to a mode with `-SideLoad "a,b"`:

| Load | What it does |
|---|---|
| `clockmax` | Rapid load bursts at maximum clock, with result checks |
| `clockhunt`, `coldpeak` | Compare tiny workloads to find the highest clock |
| `dutyhunt` | Compares job length and idle gaps. Also times fixed jobs, which shows whether a higher clock is real |
| `siege` | A 4K, 240 fps load with many small draws. Its AltTab phase pauses on purpose |
| `siegeclock` | The same at maximum clock |
| `raster` | 4x MSAA, stencil, 64 pipelines per frame, mesh shaders |
| `vram` | Video memory eviction and streaming. Keeps at least 1 GB free |
| `framegen` | Optical flow, interpolated frames and a separate present thread |
| `capture` | Records the main screen with the hardware encoder |

**Privacy:** `capture` records whatever is on your main screen to a temporary file in `logs\`. The file is deleted when it closes and is never sent anywhere.

### Options

| Option | Effect |
|---|---|
| `-Seconds <n>` | Length, 180 at most |
| `-Video` | Adds video encode and decode |
| `-SecondScreen` | Plays a video in Microsoft Edge on the second monitor, using a temporary profile |
| `-Companion` | Adds a second process that competes for the GPU |
| `-DebugLayer` | Checks that the test itself is valid D3D12. Not a stress result |
| `-InjectFault` | Self-test: must end with exit code 3 (`quick`, `game`, `ue`, `edge`, `peak`) |
| `-CheckOnly` | Lists GPU hangs Windows recorded in the last 24 hours |

### Exit codes

| Code | Meaning |
|---|---|
| 0 | No failure seen |
| 1 | Error in the test |
| 2 | Device removed: a real hang |
| 3 | Calculation errors |
| 4 | Stall without device removal |
| 5 | Invalid test (debug layer errors) |
| 6 | Windows recorded a hang |

## Safety rules built in

- One GPU test at a time, enforced with a lock file.
- No test runs longer than 3 minutes.
- It will not start while Rainbow Six Siege, Stalker 2 or Stellar Blade is running. Other games are not detected.
- It never changes driver, clock or Windows settings. Set offsets yourself in AMD Software.

## Known limits

- The `ue`, `edge` and `peak` modes check fixed test calculations, not the rendered image.
- Sensor readings cannot show true voltage droop.
- GPU-based validation has not been used.
- Only the launcher options listed above are supported. Starting scripts in `src\` or `loads\` directly skips the safety checks.

## Layout

| Folder | Contents |
|---|---|
| `run.ps1` | Launcher |
| `src\` | Engine, main modes and video load |
| `loads\` | Loads that run alone or next to a mode |
| `docs\` | [Results](docs/RESULTS.md) |
| `legacy\` | First-generation tests, kept for reference. Not maintained and without the safety rules |

This project is not affiliated with AMD, Ubisoft, GSC Game World or Epic Games.
