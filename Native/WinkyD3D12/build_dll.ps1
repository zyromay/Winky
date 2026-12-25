# Builds WinkyD3D12.dll with MinGW-w64 g++ (WinLibs). Run build_shaders.ps1 first if the shaders changed.
param([string]$Output = (Join-Path $PSScriptRoot "WinkyD3D12.dll"))
$ErrorActionPreference = "Stop"
& g++ -std=c++17 -O3 -shared -static -s -o $Output (Join-Path $PSScriptRoot "winky_d3d12.cpp") -ld3d12 -ldxgi -ldxguid -luuid
if ($LASTEXITCODE -ne 0) { throw "g++ failed" }
