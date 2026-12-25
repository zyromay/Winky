# Builds Winky-Setup-<version>.exe in .\release
#   powershell -ExecutionPolicy Bypass -File .\build-release.ps1
# Needs the .NET 9 SDK. The setup itself runs on any Windows 10/11 PC without installing .NET.
param([string]$Version = "1.0.2")

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
$userSdk = Join-Path $env:LOCALAPPDATA "dotnet\dotnet.exe"
# Prefer a dotnet that actually has an SDK (some PCs only have the runtime on PATH).
if (-not $dotnet -or -not (& $dotnet --list-sdks 2>$null)) { if (Test-Path $userSdk) { $dotnet = $userSdk } }
if (-not $dotnet) { throw "The .NET 9 SDK was not found. Install it from https://dotnet.microsoft.com/download" }

$release = Join-Path $root "release"
$stage = Join-Path $release "stage"
$app = Join-Path $stage "app"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $app | Out-Null

function Invoke-Step([string]$label, [scriptblock]$command) {
    Write-Host "==> $label" -ForegroundColor Magenta
    & $command
    if ($LASTEXITCODE -ne 0) { throw "$label failed (exit $LASTEXITCODE)" }
}

Invoke-Step "Publishing Winky (self-contained, win-x64)" {
    & $dotnet publish (Join-Path $root "Winky.csproj") -c Release -r win-x64 --self-contained true `
        -p:SatelliteResourceLanguages=en -p:DebugType=None -p:Version=$Version -o $app -nologo -v q
}
if (!(Test-Path (Join-Path $app "WinkyCutout.dll")) -or
    (Get-FileHash (Join-Path $app "Models\BiRefNet-lite.onnx")).Hash -ne "C5BDE8D7E5C55213B6A09A2764A956239FF41140FC763C6D5E22CB2B319EC609") {
    throw "The cutout engine or its matching ONNX model is missing."
}
Copy-Item (Join-Path $root "THIRD-PARTY-NOTICES.md") $app
Copy-Item (Join-Path $root "LICENSE") (Join-Path $app "LICENSE.txt")

Write-Host "==> Packing the Photoshop plugin" -ForegroundColor Magenta
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$plugin = Join-Path $root "PhotoshopPlugin"
$ccx = [IO.Compression.ZipFile]::Open((Join-Path $app "Winky-Photoshop.ccx"), [IO.Compression.ZipArchiveMode]::Create)
try {
    Get-ChildItem $plugin -Recurse -File | Where-Object Name -ne "README.md" | ForEach-Object {
        $entry = $_.FullName.Substring($plugin.Length + 1).Replace("\", "/")
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($ccx, $_.FullName, $entry)
    }
} finally { $ccx.Dispose() }

$setupProject = Join-Path $root "Setup\Winky.Setup.csproj"
Invoke-Step "Building the uninstaller" {
    & $dotnet build $setupProject -c Release --no-incremental -p:AssemblyName=Winky-Uninstall -p:Version=$Version `
        -o (Join-Path $stage "uninstall") -nologo -v q
}
Copy-Item (Join-Path $stage "uninstall\Winky-Uninstall.exe") $app

Write-Host "==> Packing" -ForegroundColor Magenta
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = Join-Path $stage "app.zip"
Add-Type -Path (Join-Path $root "Setup\PackedLibrary.cs")
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    Get-ChildItem $app -File -Recurse | Where-Object Extension -ne ".pdb" | ForEach-Object {
        $name = $_.FullName.Substring($app.Length + 1).Replace("\", "/")
        if ($_.Extension -eq ".dll" -and $_.Length -gt 128KB -and $_.Length -le 128MB) {
            $stream = $archive.CreateEntry("$name.lzms", [IO.Compression.CompressionLevel]::NoCompression).Open()
            try { [WinkySetup.PackedLibrary]::Pack($_.FullName, $stream) } finally { $stream.Dispose() }
        } else {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $_.FullName, $name)
        }
    }
} finally { $archive.Dispose() }

# Keep only the hashes while building and verifying to limit peak disk usage.
$expected = @{}
Get-ChildItem $app -File -Recurse | Where-Object Extension -ne ".pdb" | ForEach-Object {
    $expected[$_.FullName.Substring($app.Length + 1)] = (Get-FileHash $_.FullName).Hash
}
if ((Resolve-Path -LiteralPath $app).Path -ne (Join-Path $root "release\stage\app")) { throw "Unexpected staging path" }
Remove-Item -LiteralPath $app -Recurse -Force

Invoke-Step "Building the setup" {
    & $dotnet build $setupProject -c Release --no-incremental -p:PayloadZip=$zip -p:Version=$Version `
        -o (Join-Path $stage "setup") -nologo -v q
}
Remove-Item -LiteralPath $zip
$setup = Join-Path $stage "setup\Winky-Setup.exe"

Write-Host "==> Verifying the package" -ForegroundColor Magenta
$verify = Join-Path $stage "verify"
$process = Start-Process $setup -ArgumentList "--verify", "`"$verify`"" -Wait -PassThru -NoNewWindow
if ($process.ExitCode -ne 0) { throw "Package verification failed (exit $($process.ExitCode))" }

foreach ($name in $expected.Keys) {
    $copy = Join-Path $verify $name
    if ($expected[$name] -ne (Get-FileHash $copy).Hash) { throw "Mismatch: $copy" }
}
$destination = Join-Path $release "Winky-Setup-$Version.exe"
Copy-Item -LiteralPath $setup -Destination $destination -Force
$setup = $destination
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLower()
"$hash  $(Split-Path $setup -Leaf)" | Set-Content (Join-Path $release "SHA256SUMS.txt") -Encoding ascii
Remove-Item $stage -Recurse -Force
$size = [math]::Round((Get-Item $setup).Length / 1MB)
Write-Host "Done: $setup ($size MB)" -ForegroundColor Green
Write-Host "SHA-256: $hash"
