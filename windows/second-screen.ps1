# Plays a video in Microsoft Edge on the second monitor, with its own temporary profile. Started by clockmaxxer --second-screen.
# -Action start: returns once the video should be playing. usage: prints the browser's GPU use. stop: closes that browser only.
param([Parameter(Mandatory = $true)][ValidateSet('start', 'usage', 'stop')][string]$Action, [string]$Dir = "$PSScriptRoot\..\logs")
$ErrorActionPreference = 'Stop'
function Get-BenchEdge { Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" | Where-Object { $_.CommandLine -like '*clockmaxxer-edge*' } }
if ($Action -eq 'start') {
    Add-Type -AssemblyName System.Windows.Forms
    $mon = [System.Windows.Forms.Screen]::AllScreens | Where-Object { -not $_.Primary } | Select-Object -First 1
    $edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
    if (-not $mon -or -not (Test-Path $edge)) { Write-Host 'Second-screen video needs a second monitor and Microsoft Edge.'; exit 1 }
    $clip = Join-Path $Dir 'clip_h264_4k60.mp4'
    if (-not (Test-Path $clip)) { Add-Type -Path "$PSScriptRoot\VideoLoad.cs" -IgnoreWarnings; if ([GpuTdrBenchVideo.VideoLoad]::MakeClip($clip) -ne 0) { exit 1 } }
    $page = 'file:///' + ("$PSScriptRoot\player.html" -replace '\\', '/')
    Start-Process $edge -ArgumentList "--user-data-dir=`"$(Join-Path $env:TEMP 'clockmaxxer-edge')`"", '--no-first-run', '--no-default-browser-check', '--autoplay-policy=no-user-gesture-required', "--window-position=$($mon.Bounds.X),$($mon.Bounds.Y)", "--window-size=$($mon.Bounds.Width),$([Math]::Min(900, $mon.Bounds.Height))", "--app=$page"
    Start-Sleep 4
} elseif ($Action -eq 'usage') {
    $ids = @(Get-BenchEdge | ForEach-Object { $_.ProcessId })
    $u = @{}; (Get-Counter '\GPU Engine(*)\Utilization Percentage' -ErrorAction SilentlyContinue).CounterSamples | ForEach-Object { if ($_.InstanceName -match 'pid_(\d+)_.*engtype_(.+)$' -and $ids -contains [int]$matches[1]) { $u[$matches[2]] += $_.CookedValue } }
    Write-Host ("Second-screen browser GPU use: " + $(if ($u.Count) { ($u.GetEnumerator() | Where-Object Value -gt 0.1 | ForEach-Object { '{0} {1:F0}%' -f $_.Key, $_.Value }) -join ', ' } else { 'NONE SEEN - video may not be playing' }))
} else { Get-BenchEdge | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -Confirm:$false -ErrorAction SilentlyContinue } }
exit 0
