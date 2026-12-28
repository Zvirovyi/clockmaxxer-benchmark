param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$BenchArgs
)
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Get-Content (Join-Path $dir "Dx12PreemptTaaCatcher.cs") -Raw
Add-Type -TypeDefinition $src -Language CSharp
$exitCode = [GpuBoostSpikeBenchDx12Preempt.Program]::Run($BenchArgs)
exit $exitCode
