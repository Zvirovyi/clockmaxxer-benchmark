# ClockHunt: 10-probe stock clock-ceiling discovery sweep (2 ms ADL2 telemetry).
# Contract: clockhunt.ps1 -Seconds <n> -ParentPid <pid> -Dir <log folder> [-DebugLayer] [-ColdPeak]
# Exit codes: 0 ok, 1 error/debug-layer, 2 device removed, 4 fence timeout.
param(
    [double]$Seconds = 50,
    [int]$ParentPid = 0,
    [string]$Dir = $PSScriptRoot,
    [switch]$DebugLayer,
    [switch]$ColdPeak
)
try {
    Add-Type -Path "$PSScriptRoot\ClockHunt.cs" -ReferencedAssemblies System.Core -IgnoreWarnings
    $code = [GpuTdrSideLoads.ClockHunt]::RunEx($Seconds, $ParentPid, $Dir, [bool]$DebugLayer, [bool]$ColdPeak)
} catch {
    Write-Host "CLOCKHUNT HOST ERROR: $_"
    $code = 1
}
exit $code
