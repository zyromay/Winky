param([Parameter(Mandatory)][string]$Build, [string]$Dxc)
$ErrorActionPreference = 'Stop'
if (!$Dxc) {
    $Dxc = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\dxc.exe" |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
$header = [Text.StringBuilder]::new()
$entries = Get-Content "$Build\plan.entries"
foreach ($entry in $entries) {
    $file = "$Build\$entry.dxil"
    & $Dxc -T cs_6_0 -E $entry -O3 -WX -Qstrip_debug -Qstrip_reflect -Fo $file "$PSScriptRoot\cutout.hlsl"
    if ($LASTEXITCODE) { throw "DXC failed for $entry" }
    $bytes = [IO.File]::ReadAllBytes($file)
    [void]$header.AppendLine("constexpr unsigned char dxil$entry[] = {")
    for ($i = 0; $i -lt $bytes.Length; $i += 32) {
        $last = [Math]::Min($i + 31, $bytes.Length - 1)
        [void]$header.AppendLine(($bytes[$i..$last] -join ',') + ',')
    }
    [void]$header.AppendLine('};')
}
[void]$header.AppendLine('constexpr D3D12_SHADER_BYTECODE shaders[] = {')
foreach ($entry in $entries) { [void]$header.AppendLine("{dxil$entry, sizeof(dxil$entry)},") }
[void]$header.AppendLine('};')
[IO.File]::WriteAllText("$Build\shaders.h", $header.ToString())
