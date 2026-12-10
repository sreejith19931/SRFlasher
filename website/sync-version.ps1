# Sync the website's version chip and changelog with the real build.
# Run before publishing the site:  powershell -File website/sync-version.ps1
# The site must not advertise a version the exe does not have.
# The generated entry lives between the BEGIN/END markers, so running this
# twice gives the same page.

param(
    [string]$Root = (Join-Path $PSScriptRoot "..")
)

$ErrorActionPreference = "Stop"

$assembly = Join-Path $Root "SRFlasher/Properties/AssemblyInfo.cs"
$changelog = Join-Path $Root "CHANGELOG.md"
$index = Join-Path $PSScriptRoot "index.html"

$asmText = Get-Content $assembly -Raw
if ($asmText -notmatch 'AssemblyVersion\("(\d+\.\d+\.\d+)') {
    throw "No AssemblyVersion in $assembly"
}
$version = $Matches[1]
Write-Host "Version: $version"

# Newest changelog section: "## [1.3.1] - date" followed by bullets.
$logText = Get-Content $changelog -Raw -Encoding UTF8
$sectionPattern = "(?ms)^##\s*\[?$([regex]::Escape($version))\]?[^\r\n]*\r?\n(.*?)(?=^##\s|\z)"
$section = [regex]::Match($logText, $sectionPattern)
if (-not $section.Success) {
    throw "No CHANGELOG section for $version"
}

$items = @()
foreach ($line in ($section.Groups[1].Value -split "`r?`n")) {
    if ($line -match '^\s*[-*]\s+(.+)$') {
        $text = [System.Net.WebUtility]::HtmlEncode($Matches[1].Trim())
        # Markdown bold becomes HTML bold; the site does not parse Markdown.
        $text = [regex]::Replace($text, '\*\*(.+?)\*\*', '<b>$1</b>')
        $items += "            <li>$text</li>"
    }
}
if ($items.Count -eq 0) { throw "The changelog section for $version has no bullet items" }

$generated = @"
      <!-- BEGIN GENERATED CHANGELOG: written by sync-version.ps1 -->
      <div class="rel rv" data-version="$version"><span class="v">v$version</span><span class="date">Generated from CHANGELOG.md</span>
        <ul>
$($items -join "`n")
        </ul>
      </div>
      <!-- END GENERATED CHANGELOG -->
"@

$html = Get-Content $index -Raw -Encoding UTF8

# Version chip.
$html = [regex]::Replace($html, 'Latest release: <b>v[\d.]+</b>', "Latest release: <b>v$version</b>")

# Replace the previous generated block, or insert one before the first entry.
if ($html -match '(?s)<!-- BEGIN GENERATED CHANGELOG.*?END GENERATED CHANGELOG -->') {
    $html = [regex]::Replace($html,
        '(?s)      <!-- BEGIN GENERATED CHANGELOG.*?END GENERATED CHANGELOG -->',
        $generated.TrimEnd())
} else {
    $anchor = '      <div class="rel rv"><span class="v">'
    $at = $html.IndexOf($anchor)
    if ($at -lt 0) { throw "No changelog entry found in $index" }
    $html = $html.Substring(0, $at) + $generated + "`n" + $html.Substring($at)
}

Set-Content -Path $index -Value $html -Encoding UTF8
Write-Host "Updated $index to v$version with $($items.Count) changelog items."
