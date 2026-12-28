# ClockMax: Ultra-low-power Fmax ceiling boost (1-4 CUs) + zero-gap full-chip V-droop slams + deterministic canaries.
# Contract: clockmax.ps1 -Seconds <n> -ParentPid <pid> -Dir <log folder> [-DebugLayer]
# Exit codes: 0 ok, 1 error/debug-layer, 2 device removed, 3 corruption, 4 fence timeout.
param(
    [double]$Seconds = 60,
    [int]$ParentPid = 0,
    [string]$Dir = $PSScriptRoot,
    [switch]$DebugLayer
)
try {
    Add-Type -Path "$PSScriptRoot\ClockMax.cs" -ReferencedAssemblies System.Core -IgnoreWarnings
    $code = [GpuTdrSideLoads.ClockMax]::Run($Seconds, $ParentPid, $Dir, [bool]$DebugLayer)
} catch {
    Write-Host "CLOCKMAX HOST ERROR: $_"
    $code = 1
}
exit $code
