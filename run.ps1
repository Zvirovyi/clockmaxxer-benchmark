# WARNING: this deliberately stresses the GPU and may hang the driver. Close games and save work first.
# Windows: powershell 5.1 or 7. Linux: PowerShell 7 (pwsh), written but not yet tried there.
param(
    [Alias('Mode', 'Main')][string]$Test = 'quick',   # see vulkan/tests.ps1, or run with -List
    [double]$Seconds = 0,        # up to 180, the default
    [string[]]$SideLoad = @(),   # more tests to run alongside, e.g. raster,vram
    [switch]$Video,              # Windows: hardware video encode + decode in its own process
    [switch]$Capture,            # Windows: live desktop capture + encode, like OBS or Discord; recordings are deleted
    [switch]$SecondScreen,       # Windows: real browser video (Edge, own temporary profile) on the second monitor
    [switch]$DebugLayer,         # validity check with the Khronos validation layer, not a stress result
    [switch]$InjectFault,        # self-test for quick and game: skips one check on purpose; must report WRONG RESULTS
    [switch]$CheckOnly,          # only list GPU hangs the system recorded in the last 24 h
    [switch]$List,               # only list the tests
    [switch]$Force               # skip the "game is running" guard
)
$ErrorActionPreference = 'Stop'
$onWindows = [Environment]::OSVersion.Platform -eq 'Win32NT'
$shell = (Get-Process -Id $PID).Path; $tests = & "$PSScriptRoot/vulkan/tests.ps1"

function Get-Hang([datetime]$Since) {
    if (-not $onWindows) {   # kernel log; may need membership in the systemd-journal or adm group
        $o = & journalctl -k --no-pager -o short-iso --since $Since.ToString('yyyy-MM-dd HH:mm:ss') 2>$null | Where-Object { $_ -match 'amdgpu.*(ring .* timeout|GPU reset|device lost)' }
        return @($o | ForEach-Object { [pscustomobject]@{ Record = $_ } })
    }
    # Windows re-logs old reports, so use the time in the dump name, not the event time.
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Windows Error Reporting'; StartTime = $Since } -ErrorAction SilentlyContinue |
        ForEach-Object { $m = [regex]::Match($_.Message, 'WATCHDOG-(\d{8}-\d{4})[^\\\s]*\.dmp'); if ($m.Success) {
            $hc = [regex]::Match($_.Message, 'P1:\s*(\S+)').Groups[1].Value
            $at = [datetime]::ParseExact($m.Groups[1].Value, 'yyyyMMdd-HHmm', [Globalization.CultureInfo]::InvariantCulture)
            if ($at -ge $Since.AddMinutes(-1)) { [pscustomobject]@{ Time = $at; Code = $hc; Dump = $m.Value } } } } |
        Sort-Object Dump, Code -Unique
}

if ($List) { ($tests.Keys | Sort-Object) -join ', '; exit 0 }
if ($CheckOnly) { Get-Hang (Get-Date).AddHours(-24) | Format-Table -AutoSize; exit 0 }
if (-not $onWindows -and ($Video -or $Capture -or $SecondScreen)) { Write-Host '-Video, -Capture and -SecondScreen only work on Windows.'; exit 1 }

$games = Get-Process -Name 'RainbowSix*', 'Stalker2*', 'SB-Win64*' -ErrorAction SilentlyContinue
if ($games -and -not $Force) { Write-Host "Not starting: $(($games.Name | Sort-Object -Unique) -join ', ') is running."; exit 1 }

$logs = Join-Path $PSScriptRoot 'logs'; New-Item -ItemType Directory -Force $logs | Out-Null
$Seconds = if ($Seconds -gt 0) { [Math]::Min(180, $Seconds) } else { 180 }   # never longer than 3 minutes
$SideLoad = @($SideLoad -split ',' | Where-Object { $_ })
foreach ($n in @($Test) + $SideLoad) { if (-not $tests.ContainsKey($n)) { Write-Host "Unknown test: $n. Available: $(($tests.Keys | Sort-Object) -join ', ')"; exit 1 } }
function Get-BenchEdge { Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" | Where-Object { $_.CommandLine -like '*clockmaxxer-edge*' } }

# One GPU test at a time. The open handle is the lock; the process IDs inside also catch tests left over from a killed launcher.
$lockPath = Join-Path $PSScriptRoot 'GPU.LOCK'
try { $lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', $(if ($onWindows) { 'Read' } else { 'None' })) } catch [IO.IOException] { Write-Host 'Not starting: another GPU test is running.'; exit 1 }
$procs = @(); $code = 1; $timedOut = $false
function Write-Lock([string[]]$Lines) { $b = [Text.Encoding]::ASCII.GetBytes(($Lines -join "`n") + "`n"); $lock.SetLength(0); $lock.Write($b, 0, $b.Length); $lock.Flush() }
function Start-Bench([string]$Label, [string]$Script, [object[]]$Arguments) {
    $a = @('-NoProfile') + $(if ($onWindows) { '-ExecutionPolicy', 'Bypass' }) + @('-File', "`"$Script`"") + $Arguments
    $p = Start-Process $shell -ArgumentList $a -NoNewWindow -PassThru
    $null = $p.Handle   # keeps ExitCode available
    $script:procs += [pscustomobject]@{ Label = $Label; Process = $p }
    Write-Lock (@("$PID|$((Get-Process -Id $PID).StartTime.Ticks)") + @($script:procs | ForEach-Object { try { "$($_.Process.Id)|$($_.Process.StartTime.Ticks)" } catch { } }))
    $p
}
function Start-Test([string]$Name, [double]$Time, [int]$Parent) {
    $a = @('-Test', $Name, '-Seconds', $Time.ToString([Globalization.CultureInfo]::InvariantCulture), '-ParentPid', $Parent, '-Dir', "`"$logs`""); if ($DebugLayer) { $a += '-DebugLayer' }
    Start-Bench $Name "$PSScriptRoot/vulkan/host.ps1" $a
}
try {
    $old = (New-Object IO.StreamReader $lock).ReadToEnd() -split "`r?`n" | ForEach-Object { $x = $_ -split '\|'; if ($x.Count -eq 2) { $q = Get-Process -Id ([int]$x[0]) -ErrorAction SilentlyContinue; if ($q -and $q.StartTime.Ticks -eq [long]$x[1]) { $q } } }
    if ($old) { Write-Host "Not starting: a test process from an earlier run is still alive (ID $(@($old.Id) -join ', '))."; exit 1 }
    Write-Lock "$PID|$((Get-Process -Id $PID).StartTime.Ticks)"

    if ($onWindows) {
        $hags = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\GraphicsDrivers').HwSchMode
        $driver = (Get-CimInstance Win32_VideoController | Where-Object Name -match 'Radeon RX').DriverVersion
        Write-Host "Driver $driver | HwSchMode $hags (2 = HAGS on; registry value, applies after a reboot)"
    } else { Write-Host "Linux $(& uname -r)" }
    $env:CLOCKMAXXER_INJECT_FAULT = $(if ($InjectFault) { '1' } else { '' })
    if ($DebugLayer -and -not $onWindows) { $env:VK_LAYER_ENABLES = 'VK_VALIDATION_FEATURE_ENABLE_SYNCHRONIZATION_VALIDATION_EXT' }
    $start = Get-Date

    if ($SecondScreen) {
        Add-Type -AssemblyName System.Windows.Forms
        $mon = [System.Windows.Forms.Screen]::AllScreens | Where-Object { -not $_.Primary } | Select-Object -First 1
        $edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
        if (-not $mon -or -not (Test-Path $edge)) { Write-Host 'Second-screen video needs a second monitor and Microsoft Edge.'; exit 1 }
        $clip = Join-Path $logs 'clip_h264_4k60.mp4'
        if (-not (Test-Path $clip)) { & $shell -NoProfile -ExecutionPolicy Bypass -Command "Add-Type -Path '$PSScriptRoot\windows\VideoLoad.cs' -IgnoreWarnings; exit [GpuTdrBenchVideo.VideoLoad]::MakeClip('$clip')"; if ($LASTEXITCODE -ne 0) { exit 1 } }
        $page = 'file:///' + ("$PSScriptRoot\windows\player.html" -replace '\\', '/')
        Start-Process $edge -ArgumentList "--user-data-dir=`"$(Join-Path $env:TEMP 'clockmaxxer-edge')`"", '--no-first-run', '--no-default-browser-check', '--autoplay-policy=no-user-gesture-required', "--window-position=$($mon.Bounds.X),$($mon.Bounds.Y)", "--window-size=$($mon.Bounds.Width),$([Math]::Min(900, $mon.Bounds.Height))", "--app=$page"
        Start-Sleep 4
    }

    $mainP = Start-Test $Test $Seconds $PID
    $side = @('-Seconds', 200, '-ParentPid', $mainP.Id, '-Dir', "`"$logs`"")
    if ($Video) { $null = Start-Bench 'video' "$PSScriptRoot/windows/video.ps1" $side }
    if ($Capture) { $null = Start-Bench 'capture' "$PSScriptRoot/windows/capture.ps1" $side }
    foreach ($n in $SideLoad) { $null = Start-Test $n 180 $mainP.Id }

    if ($SecondScreen -and -not $mainP.WaitForExit(12000)) {
        $ids = @(Get-BenchEdge | ForEach-Object { $_.ProcessId })
        $u = @{}; (Get-Counter '\GPU Engine(*)\Utilization Percentage' -ErrorAction SilentlyContinue).CounterSamples | ForEach-Object { if ($_.InstanceName -match 'pid_(\d+)_.*engtype_(.+)$' -and $ids -contains [int]$matches[1]) { $u[$matches[2]] += $_.CookedValue } }
        Write-Host ("Second-screen browser GPU use: " + $(if ($u.Count) { ($u.GetEnumerator() | Where-Object Value -gt 0.1 | ForEach-Object { '{0} {1:F0}%' -f $_.Key, $_.Value }) -join ', ' } else { 'NONE SEEN - video may not be playing' }))
    }

    # Every process counts. Worst result wins: 2 device lost > 6 hang recorded by the system > 4 stall > 3 wrong results > 5 invalid > 1 error > 0.
    $codes = @()
    foreach ($e in $procs) {
        $limit = if ($e.Process.Id -eq $mainP.Id) { [int](($Seconds + 120) * 1000) } else { 40000 }
        if ($e.Process.WaitForExit($limit)) { $codes += $e.Process.ExitCode; Write-Host "$($e.Label): exit code $($e.Process.ExitCode)" }
        else { $codes += 4; $timedOut = $true; Write-Host "$($e.Label): DID NOT EXIT in time, counted as a stall" }
    }
    $rank = 0, 1, 5, 3, 4, 6, 2
    Start-Sleep -Seconds $(if (@($codes | Where-Object { $_ -ne 0 }).Count) { 15 } else { 2 })   # give the system time to record a hang after a failure
    $hangs = @(Get-Hang $start)
    if ($hangs) { $codes += 6; Write-Host 'The system recorded a GPU hang during this run:'; $hangs | Format-Table -AutoSize | Out-Host }
    else { Write-Host 'No hang record from the system yet. It can be logged late; check again with: run.ps1 -CheckOnly' }
    $code = $codes | Sort-Object { $i = [array]::IndexOf($rank, [int]$_); if ($i -lt 0) { 1 } else { $i } } | Select-Object -Last 1
} finally {
    if ($SecondScreen) { Get-BenchEdge | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -Confirm:$false -ErrorAction SilentlyContinue } }
    # Stop our own leftovers, except after a stall: killing a process stuck in the driver hides evidence, and the lock then stays as a warning.
    if (-not $timedOut) { $procs | Where-Object { -not $_.Process.HasExited } | ForEach-Object { Stop-Process -Id $_.Process.Id -Force -Confirm:$false -ErrorAction SilentlyContinue } }
    $lock.Dispose()
    if (-not $timedOut) { Remove-Item $lockPath -Force -ErrorAction SilentlyContinue }
}
Write-Host "Exit code $code (0 none seen, 1 test error, 2 device lost, 3 wrong results, 4 stall, 5 invalid test, 6 hang recorded by the system)"
exit $code
