# Compiles shaders\*.hlsl to shaders\bin\*.spv. Only needed after changing a shader.
# Needs Microsoft's DXC with Vulkan support: https://github.com/microsoft/DirectXShaderCompiler/releases
# Each .hlsl lists its entry points in the first line, for example:  // entries: cs_6_6 CSMain, vs_6_5 VSMain
param([string]$Dxc = $env:CLOCKMAXXER_DXC, [string]$Only = '*')
if (-not $Dxc) { $Dxc = 'C:\Users\Public\dxc\bin\x64\dxc.exe'; $c = Get-ChildItem "$env:USERPROFILE\tools" -Recurse -Filter dxc.exe -ErrorAction SilentlyContinue | Where-Object FullName -match 'x64' | Select-Object -First 1; if ($c) { $Dxc = $c.FullName } }
if (-not (Test-Path $Dxc)) { Write-Host "dxc not found. Set CLOCKMAXXER_DXC to its full path."; exit 1 }
$dir = Join-Path $PSScriptRoot 'shaders'; $bin = Join-Path $dir 'bin'; New-Item -ItemType Directory -Force $bin | Out-Null; $bad = 0; $n = 0
foreach ($f in Get-ChildItem $dir -Filter "$Only.hlsl") {
    $first = Get-Content $f.FullName -TotalCount 1
    if ($first -notmatch '^// entries:\s*(.+)$') { continue }   # include files have no entry list
    foreach ($e in $matches[1] -split ',') {
        $target, $entry = $e.Trim() -split '\s+'
        # register t0 -> binding 100, u0 -> 200, s0 -> 300, b0 -> 400, in descriptor set = register space
        $a = @('-spirv', '-fspv-target-env=vulkan1.3', '-T', $target, '-E', $entry, '-O3', '-enable-16bit-types', '-fvk-use-dx-layout', '-fspv-use-unknown-image-format', '-I', $dir, '-fvk-t-shift', '100', 'all', '-fvk-u-shift', '200', 'all', '-fvk-s-shift', '300', 'all', '-fvk-b-shift', '400', 'all', '-Fo', (Join-Path $bin "$($f.BaseName).$entry.spv"), $f.FullName)
        $o = & $Dxc $a 2>&1; if ($LASTEXITCODE -ne 0) { $bad++; Write-Host "FAILED $($f.Name) $entry"; $o | Select-Object -First 8 | ForEach-Object { Write-Host "  $_" } } else { $n++ }
    }
}
Write-Host "compiled $n, failed $bad"; exit $(if ($bad) { 1 } else { 0 })
