# Siege-like load: 240 fps at 4K, many small draws, temporal anti-aliasing, match loading, flashes, idle gaps.
# Alone: run.ps1 -Main siege -Seconds 60      Next to the main program: run.ps1 -Mode ue -SideLoad siege
# Exit codes: 0 ok, 1 error, 2 device removed, 3 corruption, 4 stall, 5 debug-layer errors
param([double]$Seconds = 60, [int]$ParentPid = 0, [string]$Dir = '', [switch]$DebugLayer, [switch]$Clock)
$ErrorActionPreference = 'Stop'
$src = Join-Path (Split-Path $PSScriptRoot) 'src'
if (-not $Dir) { $Dir = Join-Path (Split-Path $PSScriptRoot) 'logs' }
$lock = $null
try {
    New-Item -ItemType Directory -Force $Dir | Out-Null
    if ($ParentPid -eq 0) { Write-Host "Start this through the launcher, which checks for games and other GPU tests: run.ps1 -Main siege"; exit 1 }
    Add-Type -Path "$src\Dx12Omega2.cs", "$src\Dx12Ue5Mode.cs", "$PSScriptRoot\SiegeLoad.cs" -ReferencedAssemblies System.Core -IgnoreWarnings
    $code = [GpuTdrBenchOmega2.SiegeProgram]::Run($Seconds, $ParentPid, (Resolve-Path $Dir).ProviderPath, [bool]$DebugLayer, [bool]$Clock)
} catch { Write-Host "SIEGE HOST ERROR: $_"; $code = 1 }
finally { if ($lock) { Remove-Item $lock -Force -ErrorAction SilentlyContinue } }
exit $code
