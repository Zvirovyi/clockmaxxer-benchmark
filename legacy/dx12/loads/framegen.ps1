# Task 9 side-load: Frame Generation (4K borderless flip-model + 1440p->4K upscale + HIGH-priority async optical flow + paced present thread).
# Contract: framegen.ps1 -Seconds <n> -ParentPid <pid> -Dir <log folder> [-TargetFps 100] [-DebugLayer]
# Exit codes: 0 ok, 1 error/debug-layer, 2 device removed, 4 fence timeout.
param(
    [double]$Seconds = 20,
    [int]$ParentPid = 0,
    [string]$Dir = $PSScriptRoot,
    [double]$TargetFps = 100,
    [switch]$DebugLayer
)
try {
    Add-Type -Path "$PSScriptRoot\FrameGen.cs" -ReferencedAssemblies System.Core -IgnoreWarnings
    $code = [GpuTdrSideLoads.FrameGen]::Run($Seconds, $ParentPid, $Dir, $TargetFps, [bool]$DebugLayer)
} catch {
    Write-Host "FRAMEGEN HOST ERROR: $_"
    $code = 1
}
exit $code
