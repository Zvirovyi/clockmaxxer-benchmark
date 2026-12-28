$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $dir "Program.cs"
$out = Join-Path $dir "GpuBoostSpikeBench.exe"

& $csc /nologo /platform:x64 /optimize+ /out:$out $src
if ($LASTEXITCODE -ne 0) {
    Write-Error "Build failed with exit code $LASTEXITCODE"
    exit $LASTEXITCODE
}
Write-Host "Built $out successfully."
