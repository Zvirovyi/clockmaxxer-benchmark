# Hardware video encode + decode load. Started by clockmaxxer run --video.
param([double]$Seconds = 20, [int]$ParentPid = 0, [string]$Dir = $PSScriptRoot)
try { Add-Type -Path "$PSScriptRoot\VideoLoad.cs" -IgnoreWarnings; $code = [GpuTdrBenchVideo.VideoLoad]::Run($Seconds, $ParentPid, $Dir) } catch { Write-Host "VIDEO HOST ERROR: $_"; $code = 1 }
exit $code
