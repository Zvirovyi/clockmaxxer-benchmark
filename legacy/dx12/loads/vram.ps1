# Task 5 side-load: VRAM residency pressure (QueryVideoMemoryInfo + Evict/MakeResident + CreateHeap/CreatePlacedResource streaming).
# Hard safety guards: always leaves >= 1 GB local VRAM free and never exceeds safe physical SysRAM headroom.
# Contract: vram.ps1 -Seconds <n> -ParentPid <pid> -Dir <log folder> [-TargetPct 80] [-DebugLayer]
# Exit codes: 0 ok, 1 error/corruption, 2 device removed.
param(
    [double]$Seconds = 20,
    [int]$ParentPid = 0,
    [string]$Dir = $PSScriptRoot,
    [int]$TargetPct = 80,
    [switch]$DebugLayer
)
try {
    Add-Type -Path "$PSScriptRoot\VramPressure.cs" -ReferencedAssemblies System.Core -IgnoreWarnings
    $code = [GpuTdrSideLoads.VramPressure]::Run($Seconds, $ParentPid, $Dir, $TargetPct, [bool]$DebugLayer)
} catch {
    Write-Host "VRAM HOST ERROR: $_"
    $code = 1
}
exit $code
