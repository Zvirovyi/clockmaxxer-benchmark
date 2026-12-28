# Compiles Dx12Omega2.cs in this PowerShell process and runs it. Started by run.ps1.
$ErrorActionPreference = 'Stop'
try {
    Add-Type -Path "$PSScriptRoot\Dx12Omega2.cs", "$PSScriptRoot\Dx12Ue5Mode.cs" -ReferencedAssemblies System.Core -IgnoreWarnings
    $code = [GpuTdrBenchOmega2.Program]::Run([string[]]$args)
} catch { Write-Host "HOST ERROR: $_"; $code = 1 }
exit $code
