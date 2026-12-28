# Searches job length x idle gap for the highest core clock. Start with: run.ps1 -Main dutyhunt -Seconds 60
param([double]$Seconds = 60, [int]$ParentPid = 0, [string]$Dir = $PSScriptRoot, [switch]$DebugLayer)
if ($ParentPid -eq 0) { Write-Host 'Start this through run.ps1 -Main dutyhunt'; exit 1 }
$src = Join-Path (Split-Path $PSScriptRoot) 'src'
try { Add-Type -Path "$src\Dx12Omega2.cs", "$src\Dx12Ue5Mode.cs", "$PSScriptRoot\DutyHunt.cs" -ReferencedAssemblies System.Core -IgnoreWarnings; $code = [GpuTdrBenchOmega2.DutyProgram]::Run($Seconds, $ParentPid, $Dir, [bool]$DebugLayer) } catch { Write-Host "DUTY HOST ERROR: $_"; $code = 1 }
exit $code
