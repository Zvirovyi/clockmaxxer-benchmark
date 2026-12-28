# clockmaxxer-benchmark

Vulkan stress tests for AMD Radeon cards. They push the GPU core clock as high as it will go, hit it with sudden real workloads at that clock, and report driver hangs, stalls and silent calculation errors.

Built and tested on one Radeon RX 9070 XT under Windows 11. It started as a hunt for a driver timeout (`0x141`) seen in games.

> **This can hang the graphics driver or restart the PC.** Close games and save your work first. Clean runs do not prove that an overclock is stable in games.

## Quick start

Windows:

```powershell
powershell -ExecutionPolicy Bypass -File .\run.ps1 -Test peak -Seconds 60
```

Linux (**not tried yet**, see [below](#linux)):

```sh
pwsh ./run.ps1 -Test peak -Seconds 60
```

There is nothing to build. PowerShell compiles the C# source in memory each time, and no `.exe` is created. The compiled shaders are in the repository. Reports, frame times and sensor logs go to `logs`.

### Requirements

- A graphics card and driver with Vulkan 1.3. `quick`, `game`, `ue`, `edge` and `peak` also need ray tracing, and `raster` needs mesh shaders
- Windows 11 with Windows PowerShell 5.1, or Linux with PowerShell 7
- An AMD card for clock, voltage and power readings

## Tests

Pick one with `-Test <name>`. Add others next to it with `-SideLoad "a,b"`.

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

### Options

| Option | Effect |
|---|---|
| `-Seconds <n>` | Length, 180 at most |
| `-DebugLayer` | Checks that the test itself is valid Vulkan. Not a stress result |
| `-InjectFault` | Self-test: must end with exit code 3 (`quick`, `game`) |
| `-CheckOnly` | Lists GPU hangs the system recorded in the last 24 hours |
| `-List` | Lists the tests |
| `-Video` | Windows: adds hardware video encode and decode |
| `-Capture` | Windows: records the main screen with the hardware encoder |
| `-SecondScreen` | Windows: plays a video in Microsoft Edge on the second monitor, using a temporary profile |

**Privacy:** `-Capture` records whatever is on your main screen to a temporary file in `logs`. The file is deleted when it closes and is never sent anywhere.

`-DebugLayer` needs the Khronos validation layer. On Windows it uses the copy that comes with Steam. On Linux, install your distribution's validation layer package.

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

## Linux

The Linux parts are written but **have never been run**: the X11 window (xcb), the `amdgpu` sensor readings and the hang check in the kernel log. Expect to fix something on the first try. Start with `pwsh vulkan/selftest.ps1`. It needs `libvulkan.so.1` and `libxcb.so.1`. Reading the kernel log may need extra rights.

## Known limits

- `ue`, `edge` and `peak` check fixed test calculations, not the rendered image.
- Sensor readings cannot show true voltage droop.
- GPU-assisted validation has not been used.
- `raster` runs about a third fewer frames than its DirectX version, mostly because the driver takes longer over mesh shaders in Vulkan.
- Starting scripts in `vulkan` or `windows` directly skips the safety checks.

## Layout

| Path | Contents |
|---|---|
| `run.ps1` | Launcher |
| `vulkan/` | Engine (`VkCore.cs`), test host and sensors (`VkHost.cs`), test list (`tests.ps1`) |
| `vulkan/tests/` | One file per test |
| `vulkan/shaders/` | Shader source, with the compiled files in `bin`. After changing one, run `vulkan/build-shaders.ps1`, which needs [Microsoft's DXC](https://github.com/microsoft/DirectXShaderCompiler/releases) |
| `windows/` | Video, screen capture and second-monitor extras |
| `docs/` | [Results](docs/RESULTS.md) |
| `legacy/dx12/` | The DirectX 12 version that produced the first results. It still runs: `legacy\dx12\run.ps1` |
| `legacy/` | First-generation tests, kept for reference |

This project is not affiliated with AMD, Ubisoft, GSC Game World or Epic Games.
