# Headless cold-die stock Fmax ceiling probe (no swapchain, 18s cool-down, 1-lane SALU/DepChain/MemChase on HIGH-priority COMPUTE).
param([double]$Seconds = 45, [int]$ParentPid = 0, [string]$Dir = $PSScriptRoot, [switch]$DebugLayer)
& "$PSScriptRoot\clockhunt.ps1" -Seconds $Seconds -ParentPid $ParentPid -Dir $Dir -DebugLayer:$DebugLayer -ColdPeak
exit $LASTEXITCODE
