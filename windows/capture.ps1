# Live desktop capture + hardware encode, like OBS or Discord screen sharing. Recordings are temporary and always deleted.
param([double]$Seconds = 20, [int]$ParentPid = 0, [string]$Dir = $PSScriptRoot)
try { Add-Type -Path "$PSScriptRoot\DesktopCapture.cs" -IgnoreWarnings; $code = [GpuTdrBenchCapture.DesktopCapture]::Run($Seconds, $ParentPid, $Dir) } catch { Write-Host "CAPTURE HOST ERROR: $_"; $code = 1 }
exit $code
