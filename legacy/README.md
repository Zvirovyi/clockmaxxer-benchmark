# First-generation tests

The original benchmark suite, kept for reference. **Use `run.ps1` in the main folder instead.** These have no lock, no game check and no time limit.

Known problems:
- `Dx12OmegaCatcher.cs`: its fix for a ray tracing race also stops the queues from overlapping during load bursts.
- `Dx12PreemptTaaCatcher.cs`: its two "independent" devices are probably the same D3D12 device.
- Low voltage readings such as 39 mV were taken at idle and are not voltage droop.
