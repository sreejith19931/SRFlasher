# Build the release files and print their name, size and SHA-256.
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-release.ps1
# It builds, runs the merged exe's self-test, and prints the two files in
# SRFlasher\bin\Release\Dist. It creates no tag and publishes nothing.
param(
    [string]$Version,
    [string]$MsBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

if (-not $Version) {
    $info = Get-Content (Join-Path $root 'SRFlasher/Properties/AssemblyInfo.cs') -Raw
    $Version = [regex]::Match($info, 'AssemblyFileVersion\("([^"]+)"\)').Groups[1].Value
}

if (-not $MsBuild) {
    $candidates = @(
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
    ) | Where-Object { Test-Path $_ }
    if (-not $candidates) {
        $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
        if (Test-Path $vswhere) {
            $found = & $vswhere -latest -find 'MSBuild\**\Bin\MSBuild.exe'
            if ($found) { $candidates = @($found) }
        }
    }
    if (-not $candidates) { throw "MSBuild was not found. Pass -MsBuild <path>." }
    $MsBuild = $candidates[0]
}

Write-Host "Building v$Version with $MsBuild"
& $MsBuild (Join-Path $root 'SRFlasher/SRFlasher.csproj') `
    -p:Configuration=Release -p:AssetVersion=$Version -nologo -v:m
if ($LASTEXITCODE -ne 0) { throw "The Release build failed." }

$exe = Join-Path $root 'SRFlasher/bin/Release/SRFlasher.exe'
Write-Host "Running --selftest on the merged exe"
& $exe --selftest
if ($LASTEXITCODE -ne 0) { throw "The merged exe failed its self-test." }

$dist = Join-Path $root 'SRFlasher/bin/Release/Dist'
foreach ($file in Get-ChildItem $dist -File | Sort-Object Name) {
    $hash = (Get-FileHash $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host ("{0}`n  {1:N0} bytes`n  {2}" -f $file.Name, $file.Length, $hash)
}
