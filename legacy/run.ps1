param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$BenchArgs
)
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Get-Content (Join-Path $dir "Program.cs") -Raw
Add-Type -TypeDefinition $src -Language CSharp
$exitCode = [GpuBoostSpikeBench.Program]::Run($BenchArgs)
exit $exitCode
