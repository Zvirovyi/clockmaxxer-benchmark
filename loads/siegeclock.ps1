# Siege-like load with maximum clocks: 120 fps, light scene, idle gaps filled, full-weight flashes on top.
param([double]$Seconds = 60, [int]$ParentPid = 0, [string]$Dir = '', [switch]$DebugLayer)
& "$PSScriptRoot\siege.ps1" -Seconds $Seconds -ParentPid $ParentPid -Dir $Dir -DebugLayer:$DebugLayer -Clock
exit $LASTEXITCODE
