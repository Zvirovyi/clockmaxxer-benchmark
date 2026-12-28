# WARNING: this deliberately stresses the GPU and may hang the driver. Close games and save work first.
param(
    [ValidateSet('quick', 'game', 'ue', 'edge', 'peak', 'video')][string]$Mode = 'quick',  # quick = boost and idle slams, game = load bursts, ue = 4K UE5-style frame, edge = same frame held just below the power limit with explosions, peak = highest clocks with sudden 4K hits
    [double]$Seconds = 0,
    [double]$FrameMs = 0,    # GPU time to aim for per full-load frame
    [switch]$Video,          # adds hardware video encode + decode in its own process
    [switch]$SecondScreen,   # real browser video (Edge, own temporary profile) on the second monitor
    [string[]]$SideLoad = @(),  # names of scripts in loads\ to run alongside, e.g. raster,vram
    [string]$Main = '',       # run this side load alone as the main test, instead of -Mode
    [switch]$Companion,      # adds a second process that competes for the GPU
    [switch]$DebugLayer,     # validity check, not a stress result; needs Windows "Graphics Tools"
    [switch]$NoDred,
    [switch]$InjectFault,    # self-test: skips one check on purpose; must report CORRUPTION
    [switch]$CheckOnly,      # only list 0x141/0x117 dumps Windows recorded in the last 24 h
    [switch]$Force           # skip the "game is running" guard
)
$ErrorActionPreference = 'Stop'

function Get-HangDump([datetime]$Since) {
    # Windows re-logs old reports, so use the time in the dump name, not the event time.
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Windows Error Reporting'; StartTime = $Since } -ErrorAction SilentlyContinue |
        ForEach-Object { $m = [regex]::Match($_.Message, 'WATCHDOG-(\d{8}-\d{4})[^\\\s]*\.dmp'); if ($m.Success) {
            $code = [regex]::Match($_.Message, 'P1:\s*(\S+)').Groups[1].Value
            $at = [datetime]::ParseExact($m.Groups[1].Value, 'yyyyMMdd-HHmm', [Globalization.CultureInfo]::InvariantCulture)
            if ($at -ge $Since.AddMinutes(-1)) { [pscustomobject]@{ Time = $at; Code = $code; Dump = $m.Value } } } } |
        Sort-Object Dump, Code -Unique
}

if ($CheckOnly) { Get-HangDump (Get-Date).AddHours(-24) | Format-Table -AutoSize; exit 0 }

$games = Get-Process -Name 'RainbowSix*', 'Stalker2*', 'SB-Win64*' -ErrorAction SilentlyContinue
if ($games -and -not $Force) { Write-Host "Not starting: $(($games.Name | Sort-Object -Unique) -join ', ') is running."; exit 1 }

$root = Split-Path (Split-Path $PSScriptRoot)   # shares logs and the GPU lock with the main launcher
$logs = Join-Path $root 'logs'
New-Item -ItemType Directory -Force $logs | Out-Null
$Seconds = if ($Seconds -gt 0) { [Math]::Min(180, $Seconds) } else { 180 }   # user limit: 3 minutes per test
function Find-SideLoad([string]$Name) { $f = "$PSScriptRoot\loads\$Name.ps1"; if (Test-Path $f) { $f } }
function Get-BenchEdge { Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" | Where-Object { $_.CommandLine -like '*clockmaxxer-edge*' } }
$SideLoad = @($SideLoad -split ',' | Where-Object { $_ })
foreach ($n in $SideLoad + @($Main | Where-Object { $_ })) { if (-not (Find-SideLoad $n)) { Write-Host "Side load not found: $n"; exit 1 } }

# One GPU test at a time. The open handle is the lock; the process IDs inside also catch tests left over from a killed launcher.
$lockPath = Join-Path $root 'GPU.LOCK'
try { $lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'Read') } catch [IO.IOException] { Write-Host 'Not starting: another GPU test is running.'; exit 1 }
$procs = @(); $code = 1; $timedOut = $false
function Write-Lock([string[]]$Lines) { $b = [Text.Encoding]::ASCII.GetBytes(($Lines -join "`r`n") + "`r`n"); $lock.SetLength(0); $lock.Write($b, 0, $b.Length); $lock.Flush() }
function Start-Bench([string]$Label, [string]$Script, [object[]]$Arguments, [string]$Window = 'Same') {
    $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$Script`"") + $Arguments
    $p = if ($Window -eq 'Hidden') { Start-Process powershell.exe -ArgumentList $a -WindowStyle Hidden -PassThru } else { Start-Process powershell.exe -ArgumentList $a -NoNewWindow -PassThru }
    $null = $p.Handle   # keeps ExitCode available
    $script:procs += [pscustomobject]@{ Label = $Label; Process = $p }
    Write-Lock (@("$PID|$((Get-Process -Id $PID).StartTime.Ticks)") + @($script:procs | ForEach-Object { try { "$($_.Process.Id)|$($_.Process.StartTime.Ticks)" } catch { } }))
    $p
}
try {
    $old = (New-Object IO.StreamReader $lock).ReadToEnd() -split "`r?`n" | ForEach-Object { $x = $_ -split '\|'; if ($x.Count -eq 2) { $q = Get-Process -Id ([int]$x[0]) -ErrorAction SilentlyContinue; if ($q -and $q.StartTime.Ticks -eq [long]$x[1]) { $q } } }
    if ($old) { Write-Host "Not starting: a test process from an earlier run is still alive (ID $(@($old.Id) -join ', '))."; exit 1 }
    Write-Lock "$PID|$((Get-Process -Id $PID).StartTime.Ticks)"

    $hags = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\GraphicsDrivers').HwSchMode
    $driver = (Get-CimInstance Win32_VideoController | Where-Object Name -match 'Radeon RX').DriverVersion
    Write-Host "Driver $driver | HwSchMode $hags (2 = HAGS on; registry value, applies after a reboot)"
    $start = Get-Date; $inv = [Globalization.CultureInfo]::InvariantCulture; $dirArg = @('-Dir', "`"$logs`"")

    if ($SecondScreen) {
        Add-Type -AssemblyName System.Windows.Forms
        $mon = [System.Windows.Forms.Screen]::AllScreens | Where-Object { -not $_.Primary } | Select-Object -First 1
        $edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
        if (-not $mon -or -not (Test-Path $edge)) { Write-Host 'Second-screen video needs a second monitor and Microsoft Edge.'; exit 1 }
        $clip = Join-Path $logs 'clip_h264_4k60.mp4'
        if (-not (Test-Path $clip)) { & powershell -NoProfile -ExecutionPolicy Bypass -Command "Add-Type -Path '$root\windows\VideoLoad.cs' -IgnoreWarnings; exit [GpuTdrBenchVideo.VideoLoad]::MakeClip('$clip')"; if ($LASTEXITCODE -ne 0) { exit 1 } }
        $page = 'file:///' + ("$root\windows\player.html" -replace '\\', '/')
        Start-Process $edge -ArgumentList "--user-data-dir=`"$(Join-Path $env:TEMP 'clockmaxxer-edge')`"", '--no-first-run', '--no-default-browser-check', '--autoplay-policy=no-user-gesture-required', "--window-position=$($mon.Bounds.X),$($mon.Bounds.Y)", "--window-size=$($mon.Bounds.Width),$([Math]::Min(900, $mon.Bounds.Height))", "--app=$page"
        Start-Sleep 4
    }

    if ($Main) {
        $a = @('-Seconds', $Seconds.ToString($inv), '-ParentPid', $PID) + $dirArg; if ($DebugLayer) { $a += '-DebugLayer' }
        $mainP = Start-Bench $Main (Find-SideLoad $Main) $a
    } elseif ($Mode -eq 'video') { $mainP = Start-Bench 'video' "$root\windows\video.ps1" (@('-Seconds', $Seconds.ToString($inv)) + $dirArg); $Video = $false }
    else {
        $a = @('--mode', $Mode, '--out', "`"$logs`"", '--seconds', $Seconds.ToString($inv))
        if ($FrameMs -gt 0) { $a += '--frame-ms', $FrameMs.ToString($inv) }
        if ($DebugLayer) { $a += '--debug-layer' }
        if ($NoDred) { $a += '--no-dred' }
        if ($InjectFault) { $a += '--inject-fault' }
        $mainP = Start-Bench $Mode "$PSScriptRoot\src\host.ps1" $a
    }
    $side = @('-Seconds', 200, '-ParentPid', $mainP.Id) + $dirArg
    if ($Companion) { $null = Start-Bench 'companion' "$PSScriptRoot\src\host.ps1" @('--mode', 'companion', '--seconds', '200', '--parent', $mainP.Id, '--out', "`"$logs`"") 'Hidden' }
    if ($Video) { $null = Start-Bench 'video' "$root\windows\video.ps1" $side }
    foreach ($n in $SideLoad) { $null = Start-Bench $n (Find-SideLoad $n) $side }

    if ($SecondScreen -and -not $mainP.WaitForExit(12000)) {
        $ids = @(Get-BenchEdge | ForEach-Object { $_.ProcessId })
        $u = @{}; (Get-Counter '\GPU Engine(*)\Utilization Percentage' -ErrorAction SilentlyContinue).CounterSamples | ForEach-Object { if ($_.InstanceName -match 'pid_(\d+)_.*engtype_(.+)$' -and $ids -contains [int]$matches[1]) { $u[$matches[2]] += $_.CookedValue } }
        Write-Host ("Second-screen browser GPU use: " + $(if ($u.Count) { ($u.GetEnumerator() | Where-Object Value -gt 0.1 | ForEach-Object { '{0} {1:F0}%' -f $_.Key, $_.Value }) -join ', ' } else { 'NONE SEEN - video may not be playing' }))
    }

    # Every process counts. Worst result wins: 2 removed > 6 Windows hang record > 4 stall > 3 corruption > 5 invalid > 1 error > 0.
    $codes = @()
    foreach ($e in $procs) {
        $limit = if ($e.Process.Id -eq $mainP.Id) { [int](($Seconds + 120) * 1000) } else { 40000 }
        if ($e.Process.WaitForExit($limit)) { $codes += $e.Process.ExitCode; Write-Host "$($e.Label): exit code $($e.Process.ExitCode)" }
        else { $codes += 4; $timedOut = $true; Write-Host "$($e.Label): DID NOT EXIT in time, counted as a stall" }
    }
    $rank = 0, 1, 5, 3, 4, 6, 2
    Start-Sleep -Seconds $(if (@($codes | Where-Object { $_ -ne 0 }).Count) { 15 } else { 2 })   # give Windows time to record a hang after a failure
    $dumps = @(Get-HangDump $start)
    if ($dumps) { $codes += 6; Write-Host 'Windows recorded a GPU hang during this run:'; $dumps | Format-Table -AutoSize | Out-Host }
    else { Write-Host 'No Windows hang record yet. It can be logged late; check again with: .\run.ps1 -CheckOnly' }
    $code = $codes | Sort-Object { $i = [array]::IndexOf($rank, [int]$_); if ($i -lt 0) { 1 } else { $i } } | Select-Object -Last 1
} finally {
    if ($SecondScreen) { Get-BenchEdge | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -Confirm:$false -ErrorAction SilentlyContinue } }
    # Stop our own leftovers, except after a stall: killing a process stuck in the driver hides evidence, and the lock then stays as a warning.
    if (-not $timedOut) { $procs | Where-Object { -not $_.Process.HasExited } | ForEach-Object { Stop-Process -Id $_.Process.Id -Force -Confirm:$false -ErrorAction SilentlyContinue } }
    $lock.Dispose()
    if (-not $timedOut) { Remove-Item $lockPath -Force -ErrorAction SilentlyContinue }
}
Write-Host "Exit code $code (0 none seen, 1 test error, 2 device removed, 3 corruption, 4 stall, 5 invalid test, 6 Windows recorded a hang)"
exit $code
