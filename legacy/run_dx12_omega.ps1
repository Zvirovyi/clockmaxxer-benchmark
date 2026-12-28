param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$BenchArgs
)
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Get-Content (Join-Path $dir "Dx12OmegaCatcher.cs") -Raw
Add-Type -TypeDefinition $src -Language CSharp
$exitCode = [GpuBoostSpikeBenchDx12Omega.Program]::Run($BenchArgs)
exit $exitCode
