# Release check. Read-only: it changes no file and pushes nothing.
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/check-release.ps1
# Exit 1 when a version string disagrees, or when the documented check count
# does not match itself. Run it before you create a tag.
param(
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$failed = 0

function Fail($text) {
    Write-Host "FAIL  $text"
    $script:failed = 1
}
function Ok($text) {
    Write-Host "OK    $text"
}

# 1. AssemblyInfo: AssemblyVersion and AssemblyFileVersion.
$info = Get-Content (Join-Path $root 'SRFlasher/Properties/AssemblyInfo.cs') -Raw
$assembly = [regex]::Match($info, 'AssemblyVersion\("([^"]+)"\)').Groups[1].Value
$file = [regex]::Match($info, 'AssemblyFileVersion\("([^"]+)"\)').Groups[1].Value
if ($assembly -and $assembly -eq $file) { Ok "assembly version $assembly" }
else { Fail "AssemblyVersion '$assembly' and AssemblyFileVersion '$file' differ" }

# 2. The default AssetVersion in the project file.
$proj = Get-Content (Join-Path $root 'SRFlasher/SRFlasher.csproj') -Raw
$asset = [regex]::Match($proj, '<AssetVersion Condition=" ''\$\(AssetVersion\)'' == '''' ">([^<]+)</AssetVersion>').Groups[1].Value
if ($asset -eq $assembly) { Ok "AssetVersion default $asset" }
else { Fail "AssetVersion default '$asset' does not match the assembly version '$assembly'" }

# 3. A CHANGELOG section for the version.
$changelog = Get-Content (Join-Path $root 'CHANGELOG.md') -Raw
if ($changelog -match ('## \[' + [regex]::Escape($assembly) + '\]')) { Ok "CHANGELOG has $assembly" }
else { Fail "CHANGELOG has no section for $assembly" }

# 4. A tag, when one is given, matches all of the above.
if ($Version) {
    $clean = $Version -replace '^v', ''
    if ($clean -eq $assembly) { Ok "tag $Version matches" }
    else { Fail "tag $Version does not match the assembly version $assembly" }
}

# 5. The documented check count is the same in every file that carries it.
$numbers = @()
foreach ($doc in @('README.md', 'CONTRIBUTING.md')) {
    $text = Get-Content (Join-Path $root $doc) -Raw
    foreach ($m in [regex]::Matches($text, '(\d+)-check|the (\d+) offline checks|stands at (\d+) checks')) {
        $value = ($m.Groups[1].Value, $m.Groups[2].Value, $m.Groups[3].Value) |
            Where-Object { $_ -ne '' } | Select-Object -First 1
        if ($value) { $numbers += $value }
    }
}
# @() matters: one unique result is a scalar, and $unique[0] would then be
# its first CHARACTER.
$unique = @($numbers | Sort-Object -Unique)
if ($unique.Count -eq 1) { Ok "documented check count $($unique[0])" }
else { Fail "the docs name more than one check count: $($unique -join ', ')" }

if ($failed -ne 0) {
    Write-Host "RELEASE CHECK FAILED"
    exit 1
}
Write-Host "RELEASE CHECK PASSED"
exit 0
