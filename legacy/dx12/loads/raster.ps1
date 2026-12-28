# Task 4 side-load: 4x MSAA + D24S8 + stencil + fast clears + ResolveSubresource + 64 PSOs + Mesh Shader + quick RT/SRV/UAV cycling.
# Contract: raster.ps1 -Seconds <n> -ParentPid <pid> -Dir <log folder> [-DebugLayer]
# Exit codes: 0 ok, 1 error, 2 device removed.
param(
    [double]$Seconds = 20,
    [int]$ParentPid = 0,
    [string]$Dir = $PSScriptRoot,
    [switch]$DebugLayer
)
try {
    Add-Type -Path "$PSScriptRoot\RasterStress.cs" -ReferencedAssemblies System.Core -IgnoreWarnings
    $code = [GpuTdrSideLoads.RasterStress]::Run($Seconds, $ParentPid, $Dir, [bool]$DebugLayer)
} catch {
    Write-Host "RASTER HOST ERROR: $_"
    $code = 1
}
exit $code
