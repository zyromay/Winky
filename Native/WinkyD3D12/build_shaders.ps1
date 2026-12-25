$ErrorActionPreference = "Stop"
$dxc = "C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\dxc.exe"
$root = $PSScriptRoot
$sdir = Join-Path $root "shaders"
$odir = Join-Path $root "dxil"
New-Item -ItemType Directory -Force $odir | Out-Null

$jobs = @(
  @("head_conv3x3",  "head_conv3x3.hlsl", "main",        ""),
  @("dw7x7",         "dw7x7.hlsl",        "main",        ""),
  @("gatemul",       "gatemul.hlsl",      "main",        ""),
  @("gemm_res",      "gemm.hlsl",         "main",        "-DMODE=0"),
  @("wino_gemm",     "gemm.hlsl",         "main",        "-DMODE=1"),
  @("gemm_bias",     "gemm.hlsl",         "main",        "-DMODE=2"),
  @("wino_gemm_sm",  "gemm.hlsl",         "main",        "-DMODE=3"),
  @("wino_in",       "wino_in.hlsl",      "main",        ""),
  @("wino_out_relu", "wino_out.hlsl",     "main",        "-DOUT_MODE=0"),
  @("wino_out_res",  "wino_out.hlsl",     "main",        "-DOUT_MODE=1"),
  @("wino_out_ps2",  "wino_out.hlsl",     "main",        "-DOUT_MODE=2"),
  @("im2col2x2",     "util_ops.hlsl",     "im2col2x2",   ""),
  @("ps2_add",       "util_ops.hlsl",     "ps2_add",     ""),
  @("add_inplace",   "util_ops.hlsl",     "add_inplace", ""),
  @("crop_sub",      "util_ops.hlsl",     "crop_sub",    ""),
  @("tail_out",      "tail_out.hlsl",     "main",        "")
)

$sb = [System.Text.StringBuilder]::new()
[void]$sb.AppendLine("#pragma once")
[void]$sb.AppendLine("#include <cstddef>")
[void]$sb.AppendLine("// Auto-generated DXIL SM 6.2 shader blobs for WinkyD3D12")
$totalBytes = 0

foreach ($j in $jobs) {
  $name = $j[0]; $file = $j[1]; $entry = $j[2]; $def = $j[3]
  $outPath = Join-Path $odir "$name.dxil"
  $args = @("-T", "cs_6_2", "-E", $entry, "-O3", "-enable-16bit-types")
  if ($def -ne "") { $args += $def }
  $args += @("-Fo", $outPath, (Join-Path $sdir $file))
  & $dxc @args
  if ($LASTEXITCODE -ne 0) { throw "DXC failed on $name" }

  $bytes = [System.IO.File]::ReadAllBytes($outPath)
  $totalBytes += $bytes.Length
  [void]$sb.AppendLine("static const unsigned char kDxil_${name}[] = {")
  for ($i = 0; $i -lt $bytes.Length; $i += 24) {
    $end = [Math]::Min($i + 24, $bytes.Length)
    $slice = $bytes[$i..($end - 1)]
    [void]$sb.AppendLine("  " + (($slice | ForEach-Object { $_.ToString() }) -join ",") + ",")
  }
  [void]$sb.AppendLine("};")
  [void]$sb.AppendLine("static const size_t kDxil_${name}_Size = $($bytes.Length);")
}

[System.IO.File]::WriteAllText((Join-Path $root "shaders_dxil.h"), $sb.ToString())
Write-Host "Compiled $($jobs.Count) SM 6.2 DXIL shaders OK (total embedded = $([math]::Round($totalBytes / 1024.0, 1)) KB)"
