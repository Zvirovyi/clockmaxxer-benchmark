# Runs one Vulkan test. Started by ../run.ps1. Tests are listed in tests.ps1; each has a method: public static void <Method>(VkHost h)
param([Parameter(Mandatory = $true)][string]$Test, [double]$Seconds = 60, [int]$ParentPid = 0, [string]$Dir = '', [switch]$DebugLayer, [switch]$CompileOnly, [string]$LayerDir = 'C:\Program Files (x86)\Steam\bin\cef\cef.win64')
$ErrorActionPreference = 'Stop'
$tests = & "$PSScriptRoot/tests.ps1"
if (-not $tests.ContainsKey($Test)) { Write-Host "Unknown test: $Test. Available: $(($tests.Keys | Sort-Object) -join ', ')"; exit 1 }
$t = $tests[$Test]; if (-not $Dir) { $Dir = Join-Path (Split-Path $PSScriptRoot) 'logs' }
try {
    $src = @('VkCore.cs', 'VkWindow.cs', 'VkHost.cs') + @($t.Files | ForEach-Object { "tests/$_" }) | ForEach-Object { "$PSScriptRoot/$_" }
    $ref = if ($PSVersionTable.PSEdition -eq 'Core') { @{} } else { @{ ReferencedAssemblies = 'System.Core' } }   # PowerShell 7 adds its own references
    Add-Type -Path $src @ref -IgnoreWarnings
    $m = "Clockmaxxer.$($t.Class)" -as [type]; if ($m) { $m = $m.GetMethod($(if ($t.Method) { $t.Method } else { 'Test' })) }
    if (-not $m) { throw "class or method missing: $($t.Class)" }
    if ($CompileOnly) { Write-Host "$Test compiles"; exit 0 }
    $action = [Delegate]::CreateDelegate([Action[Clockmaxxer.VkHost]], $m)
    $code = [Clockmaxxer.VkHost]::Run($Test, $action, $Seconds, $ParentPid, $PSScriptRoot, (Resolve-Path $Dir).ProviderPath, $(if ($DebugLayer) { $LayerDir } else { '' }), $t.Window -ne 'none', $t.Window -eq 'full')
} catch { Write-Host "VULKAN HOST ERROR: $_"; $code = 1 }
exit $code
