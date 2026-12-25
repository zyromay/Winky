# Rebuild from the shipped model. Only the DLL and the small CPU probe resource are deployed.
param(
    [string]$Python = "python",
    [string]$Build = (Join-Path $PSScriptRoot "obj"),
    [string]$Dxc,
    [switch]$Diagnostics
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Build | Out-Null
$Build = (Resolve-Path -LiteralPath $Build).Path
if ($Build -eq $PSScriptRoot) { throw 'Use a separate build directory for diagnostics.' }
$model = Join-Path $PSScriptRoot "..\..\Models\BiRefNet-lite.onnx"
& $Python -B "$PSScriptRoot\fold.py" $model "$Build\folded.onnx"
if ($LASTEXITCODE) { throw 'Folding failed' }
& $Python -B "$PSScriptRoot\plan.py" $model "$Build\folded.onnx" "$Build\plan.h"
if ($LASTEXITCODE) { throw 'Planning failed' }
& "$PSScriptRoot\shaders.ps1" -Build $Build -Dxc $Dxc
& $Python -B "$PSScriptRoot\reference.py" $model "$PSScriptRoot\probe.bin"
if ($LASTEXITCODE) { throw 'CPU probe failed' }
$flags = @('-std=c++17', '-O3', '-s', '-static', "-I$Build", '-Wl,--no-insert-timestamp')
$libs = @('-ld3d12', '-ldxgi', '-ldxguid', '-luuid')
# GNU ld derives the PE image base from the output name. Keep the name stable
# across checkouts so a rebuild alone does not invalidate the benchmark cache.
Push-Location (Resolve-Path "$PSScriptRoot\..\..")
try {
    & g++ @flags -shared -o Native/WinkyCutout/WinkyCutout.dll "$PSScriptRoot\engine.cpp" @libs
    if ($LASTEXITCODE) { throw 'Native build failed' }
} finally {
    Pop-Location
}
if ($Diagnostics) {
    & g++ @flags -o "$Build\check.exe" "$PSScriptRoot\check.cpp" @libs
    if ($LASTEXITCODE) { throw 'Diagnostic build failed' }
    & g++ @flags -shared -DWINKY_WARP_ONLY -o "$Build\WinkyCutout.dll" "$PSScriptRoot\engine.cpp" @libs
    if ($LASTEXITCODE) { throw 'WARP build failed' }
}
