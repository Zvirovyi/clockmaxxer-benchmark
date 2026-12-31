# Older versions

- `dx12/`: the DirectX 12 version of the current tests, replaced by Vulkan. Same safety rules, and it shares the lock file with the main launcher. Example: `dx12\run.ps1 -Mode peak -Seconds 60`. Needs `dxcompiler.dll` and `dxil.dll`, by default taken from Steam.
- Everything else here is the first generation, described below.

## First-generation tests

The original benchmark suite, kept for reference. **Use the program in the main folder instead.** These have no lock, no game check and no time limit.

Known problems:
- `Dx12OmegaCatcher.cs`: its fix for a ray tracing race also stops the queues from overlapping during load bursts.
- `Dx12PreemptTaaCatcher.cs`: its two "independent" devices are probably the same D3D12 device.
- Low voltage readings such as 39 mV were taken at idle and are not voltage droop.
