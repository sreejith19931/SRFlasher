# Sync the website with the published GitHub release (single source of truth).
# Run before publishing:  powershell -NoProfile -ExecutionPolicy Bypass -File website/sync-version.ps1
#
# It reads the latest published GitHub release and its assets, fails when a
# required asset is missing, then updates:
#   - release facts in website/index.html (version, date, size, SHA-256, links)
#   - the generated changelog block (wrapped lines joined, inline Markdown rendered,
#     real release dates, latest highlights + collapsed older releases)
#   - JSON-LD release fields
#   - sitemap.xml lastmod
#
# Releases from v1.3.1 onward must carry SRFlasher_AllInOne.exe, a portable ZIP
# and SHA256SUMS.txt. The legacy v1.3 release only has the portable ZIP, so the
# script verifies that ZIP and reports the missing SHA256SUMS.txt asset plainly.
#
# The generated changelog lives between BEGIN/END markers, so running this
# twice gives the same page.

param(
    [string]$Root = (Join-Path $PSScriptRoot ".."),
    [string]$Tag = ""
)

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$repo = "sreejith19931/SRFlasher"
$api = "https://api.github.com/repos/$repo"
$index = Join-Path $PSScriptRoot "index.html"
$sitemap = Join-Path $PSScriptRoot "sitemap.xml"
$changelog = Join-Path $Root "CHANGELOG.md"
$utf8 = New-Object System.Text.UTF8Encoding($false)
$invariant = [Globalization.CultureInfo]::InvariantCulture
$headers = @{
    "User-Agent" = "SRFlasher-site-sync"
    "Accept" = "application/vnd.github+json"
}

function Fail([string]$message) {
    throw "SYNC FAILED: $message"
}

function Get-GitHubJson([string]$uri) {
    try {
        $result = Invoke-RestMethod -Uri $uri -Headers $headers -Method Get -TimeoutSec 30
        foreach ($item in @($result)) { Write-Output $item }
    } catch {
        Fail "GitHub request failed ($uri): $($_.Exception.Message)"
    }
}

# ---------------------------------------------------------------- release data
$allReleases = @(Get-GitHubJson "$api/releases?per_page=100" |
    Where-Object { -not $_.draft -and -not $_.prerelease -and $_.tag_name -match '^v' } |
    Sort-Object { [datetime]$_.published_at } -Descending)
if ($allReleases.Count -eq 0) { Fail "no published v* release found on GitHub" }

if ($Tag) {
    $release = $allReleases | Where-Object { $_.tag_name -eq $Tag } | Select-Object -First 1
    if (-not $release) { Fail "release $Tag was not found" }
} else {
    $release = $allReleases[0]
}

$tag = $release.tag_name
$clean = $tag -replace '^v', ''
$parsedVersion = $null
if (-not [version]::TryParse($clean, [ref]$parsedVersion)) { Fail "release tag '$tag' is not a semantic version" }

$assetsByName = @{}
foreach ($a in @($release.assets)) { $assetsByName[$a.name] = $a }
$zipAssets = @($release.assets | Where-Object { $_.name -like '*_Portable.zip' })
if ($zipAssets.Count -eq 0) { Fail "release $tag has no *_Portable.zip asset" }
if ($zipAssets.Count -gt 1) { Fail "release $tag has more than one *_Portable.zip asset" }
$zipAsset = $zipAssets[0]

$modern = ($parsedVersion -ge [version]"1.3.1")
if ($modern) {
    $exeAsset = $assetsByName["SRFlasher_AllInOne.exe"]
    if (-not $exeAsset) { Fail "release $tag is missing asset SRFlasher_AllInOne.exe" }
    $sumsAsset = $assetsByName["SHA256SUMS.txt"]
    if (-not $sumsAsset) { Fail "release $tag is missing asset SHA256SUMS.txt" }
    $targetAsset = $exeAsset
    $assetKind = "single-file exe"
    $sumsPresent = $true
} else {
    $targetAsset = $zipAsset
    $assetKind = "portable ZIP"
    $sumsAsset = $assetsByName["SHA256SUMS.txt"]
    $sumsPresent = ($null -ne $sumsAsset)
}

if (-not $targetAsset -or [int64]$targetAsset.size -le 0) { Fail "download asset for $tag is missing or empty" }
if ($targetAsset.state -ne "uploaded") { Fail "download asset $($targetAsset.name) is not uploaded" }
$filename = $targetAsset.name
$downloadUrl = $targetAsset.browser_download_url
$releaseUrl = $release.html_url
$published = [datetime]::Parse($release.published_at, $invariant, [Globalization.DateTimeStyles]::RoundtripKind)
$isoDate = $published.ToUniversalTime().ToString("yyyy-MM-dd", $invariant)
$prettyDate = $published.ToUniversalTime().ToString("d MMM yyyy", $invariant)
$sizeMb = ([math]::Round([double]$targetAsset.size / 1MB, 1)).ToString("0.0", $invariant) + " MB"

# SHA-256: GitHub asset digest, with SHA256SUMS.txt as a fallback.
$sha = $null
if ($targetAsset.digest -and $targetAsset.digest -match '^sha256:([0-9a-fA-F]{64})$') {
    $sha = $Matches[1].ToLowerInvariant()
} elseif ($sumsPresent) {
    $sumsText = (Invoke-WebRequest -Uri $sumsAsset.browser_download_url -Headers $headers -UseBasicParsing -TimeoutSec 30).Content
    foreach ($line in ($sumsText -split "`r?`n")) {
        if ($line -match '^([0-9a-fA-F]{64})\s+\*?(.+)$' -and $Matches[2].Trim() -eq $filename) {
            $sha = $Matches[1].ToLowerInvariant()
            break
        }
    }
}
if (-not $sha) { Fail "no SHA-256 digest for $filename in release $tag" }

# The download link must really answer 200 before the site points at it.
try {
    $head = Invoke-WebRequest -Uri $downloadUrl -Method Head -MaximumRedirection 10 -UseBasicParsing -TimeoutSec 30
    if ($head.StatusCode -ne 200) { Fail "download link for $filename returned HTTP $($head.StatusCode)" }
} catch {
    Fail "download link for $filename is not reachable: $($_.Exception.Message)"
}

$shortSha = $sha.Substring(0, 8) + [char]0x2026 + $sha.Substring($sha.Length - 4)
$certutil = "certutil -hashfile $filename SHA256"
$assetKindHtml = [System.Net.WebUtility]::HtmlEncode($assetKind)
$filenameHtml = [System.Net.WebUtility]::HtmlEncode($filename)
if ($sumsPresent) {
    $sumsUrlHtml = [System.Net.WebUtility]::HtmlEncode($sumsAsset.browser_download_url)
    $checksumNote = "The SHA-256 above matches <a href=`"$sumsUrlHtml`" target=`"_blank`" rel=`"noopener`">SHA256SUMS.txt</a> in the GitHub release. A hash proves the file, not the builder - there is no signature."
} else {
    $checksumNote = "$tag does not include a <code>SHA256SUMS.txt</code> asset. The SHA-256 above is the GitHub release asset digest for <code>$filenameHtml</code>; compare it with the release page. A hash proves the file, not the builder - there is no signature."
}

Write-Host "Release: $tag ($prettyDate), $filename, $sizeMb, $sha"
if (-not $modern) { Write-Host "Legacy release: portable ZIP only (no single-file exe or SHA256SUMS.txt asset)." }

# ------------------------------------------------------------------- changelog
$changelogText = Get-Content $changelog -Raw -Encoding UTF8
$lines = $changelogText -split "`r?`n"
$sections = @{}
$currentVersion = $null
$currentItems = New-Object System.Collections.ArrayList
$currentItem = $null

function Flush-Item {
    if ($script:currentItem) {
        [void]$script:currentItems.Add($script:currentItem)
        $script:currentItem = $null
    }
}
function Flush-Section {
    if ($script:currentVersion) {
        Flush-Item
        $script:sections[$script:currentVersion] = @($script:currentItems)
    }
}

foreach ($line in $lines) {
    if ($line -match '^##\s+\[?([0-9]+\.[0-9]+(?:\.[0-9]+)?)\]?') {
        Flush-Section
        $currentVersion = $Matches[1]
        $currentItems = New-Object System.Collections.ArrayList
        $currentItem = $null
        continue
    }
    if ($line -match '^##\s+Unreleased') {
        Flush-Section
        $currentVersion = $null
        $currentItems = New-Object System.Collections.ArrayList
        $currentItem = $null
        continue
    }
    if (-not $currentVersion) { continue }
    if ($line -match '^\s*[-*]\s+(.+)$') {
        Flush-Item
        $currentItem = $Matches[1].Trim()
    } elseif ($currentItem -and $line -match '^\s+\S') {
        $piece = $line.Trim()
        if ($currentItem -match '[/-]$') { $currentItem = $currentItem + $piece }
        else { $currentItem = $currentItem + ' ' + $piece }
    } elseif ($line -match '^\s*$' -or $line -match '^###') {
        Flush-Item
    }
}
Flush-Section

function Get-SectionKey([string]$version) {
    if ($sections.ContainsKey($version)) { return $version }
    if ($version -match '^\d+\.\d+$' -and $sections.ContainsKey("$version.0")) { return "$version.0" }
    return $null
}

function Convert-InlineMarkdown([string]$text) {
    $html = [System.Net.WebUtility]::HtmlEncode($text)
    $html = [regex]::Replace($html, '\[([^\]]+)\]\((https?://[^)]+)\)', '<a href="$2" target="_blank" rel="noopener">$1</a>')
    $html = [regex]::Replace($html, '\*\*(.+?)\*\*', '<b>$1</b>')
    $html = [regex]::Replace($html, '`([^`]+)`', '<code>$1</code>')
    return $html
}

function Format-Items([string[]]$items) {
    return @($items | ForEach-Object { Convert-InlineMarkdown $_ })
}

$latestKey = Get-SectionKey $clean
if (-not $latestKey) { Fail "CHANGELOG.md has no section for $clean (or $clean.0)" }
$latestRaw = @($sections[$latestKey])
if ($latestRaw.Count -eq 0) { Fail "CHANGELOG section $latestKey has no bullet items" }
$latestItems = @(Format-Items $latestRaw)
foreach ($item in $latestItems) {
    if ($item -match '`') { Fail "raw backtick left in changelog HTML: $item" }
}
$highlightCount = [Math]::Min(5, $latestItems.Count)
$latestHighlights = @($latestItems[0..($highlightCount - 1)])
$latestRest = @()
if ($latestItems.Count -gt $highlightCount) {
    $latestRest = @($latestItems[$highlightCount..($latestItems.Count - 1)])
}

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine("<!-- BEGIN GENERATED CHANGELOG: written by website/sync-version.ps1 -->")
[void]$sb.AppendLine("        <article class=`"rel rel-latest`">")
[void]$sb.AppendLine("          <div class=`"rel-head`"><span class=`"v`">$tag</span><time class=`"date`" datetime=`"$isoDate`">$prettyDate</time><span class=`"rel-latest-tag`">Latest release</span></div>")
[void]$sb.AppendLine("          <ul>")
foreach ($item in $latestHighlights) { [void]$sb.AppendLine("            <li>$item</li>") }
[void]$sb.AppendLine("          </ul>")
if ($latestRest.Count -gt 0) {
    [void]$sb.AppendLine("          <details class=`"rel-more`">")
    [void]$sb.AppendLine("            <summary>Show all $($latestItems.Count) changes in $tag</summary>")
    [void]$sb.AppendLine("            <ul>")
    foreach ($item in $latestRest) { [void]$sb.AppendLine("              <li>$item</li>") }
    [void]$sb.AppendLine("            </ul>")
    [void]$sb.AppendLine("          </details>")
}
[void]$sb.AppendLine("          <p class=`"rel-link`"><a href=`"$([System.Net.WebUtility]::HtmlEncode($releaseUrl))`" target=`"_blank`" rel=`"noopener`">Release notes on GitHub<span class=`"sr-only`"> (opens in a new tab)</span></a></p>")
[void]$sb.AppendLine("        </article>")

$olderCount = 0
foreach ($r in $allReleases) {
    if ($r.tag_name -eq $tag) { continue }
    $rClean = $r.tag_name -replace '^v', ''
    $key = Get-SectionKey $rClean
    if (-not $key) {
        Write-Warning "Skipping $($r.tag_name): no CHANGELOG.md section"
        continue
    }
    $rawItems = @($sections[$key])
    if ($rawItems.Count -eq 0) {
        Write-Warning "Skipping $($r.tag_name): no bullet items in CHANGELOG.md"
        continue
    }
    $items = @(Format-Items $rawItems)
    $rPublished = [datetime]::Parse($r.published_at, $invariant, [Globalization.DateTimeStyles]::RoundtripKind)
    $rIso = $rPublished.ToUniversalTime().ToString("yyyy-MM-dd", $invariant)
    $rPretty = $rPublished.ToUniversalTime().ToString("d MMM yyyy", $invariant)
    $rUrl = [System.Net.WebUtility]::HtmlEncode($r.html_url)
    [void]$sb.AppendLine("        <details class=`"rel-old`">")
    [void]$sb.AppendLine("          <summary><span class=`"v`">$($r.tag_name)</span><time class=`"date`" datetime=`"$rIso`">$rPretty</time></summary>")
    [void]$sb.AppendLine("          <div class=`"rel-body`">")
    [void]$sb.AppendLine("            <ul>")
    foreach ($item in $items) { [void]$sb.AppendLine("              <li>$item</li>") }
    [void]$sb.AppendLine("            </ul>")
    [void]$sb.AppendLine("            <p class=`"rel-link`"><a href=`"$rUrl`" target=`"_blank`" rel=`"noopener`">Release on GitHub<span class=`"sr-only`"> (opens in a new tab)</span></a></p>")
    [void]$sb.AppendLine("          </div>")
    [void]$sb.AppendLine("        </details>")
    $olderCount++
}
[void]$sb.AppendLine("        <!-- END GENERATED CHANGELOG -->")
$generatedBlock = $sb.ToString().TrimEnd()

Write-Host "Changelog: $($latestItems.Count) items for $tag, $olderCount older releases."

# ------------------------------------------------------------- update index.html
$html = [System.IO.File]::ReadAllText($index, [System.Text.Encoding]::UTF8)

function Set-ReleaseText([string]$key, [string]$value) {
    $escapedKey = [regex]::Escape($key)
    $pattern = '(<[a-zA-Z][^>]*\bdata-release="' + $escapedKey + '"[^>]*>)[^<]*(</[a-zA-Z]+>)'
    $found = [regex]::Matches($script:html, $pattern)
    if ($found.Count -eq 0) { Fail "index.html has no data-release=`"$key`" element" }
    $encoded = [System.Net.WebUtility]::HtmlEncode($value)
    $script:html = [regex]::Replace($script:html, $pattern, { param($m) $m.Groups[1].Value + $encoded + $m.Groups[2].Value })
}

function Set-ReleaseHref([string]$key, [string]$url) {
    $escapedKey = [regex]::Escape($key)
    $pattern = '(<a\b[^>]*\bdata-release="' + $escapedKey + '"[^>]*\bhref=")[^"]*(")'
    if ([regex]::Matches($script:html, $pattern).Count -eq 0) { Fail "index.html has no link with data-release=`"$key`" and href" }
    $encoded = [System.Net.WebUtility]::HtmlEncode($url)
    $script:html = [regex]::Replace($script:html, $pattern, { param($m) $m.Groups[1].Value + $encoded + $m.Groups[2].Value })
}

$script:html = $html
Set-ReleaseText "tag" $tag
Set-ReleaseText "date" $prettyDate
$script:html = [regex]::Replace($script:html, '(<time\b[^>]*\bdata-release="date"[^>]*\bdatetime=")[^"]*(")', { param($m) $m.Groups[1].Value + $isoDate + $m.Groups[2].Value })
if ([regex]::Matches($script:html, '<time\b[^>]*\bdata-release="date"[^>]*>').Count -eq 0) { Fail "index.html has no date time element" }
Set-ReleaseText "size" $sizeMb
Set-ReleaseText "asset-kind" $assetKind
Set-ReleaseText "filename" $filename
Set-ReleaseText "sha256" $sha
Set-ReleaseText "sha256-short" $shortSha
Set-ReleaseText "certutil" $certutil
Set-ReleaseHref "download" $downloadUrl
Set-ReleaseHref "release-url" $releaseUrl

$notePattern = '(?s)(<p\b[^>]*data-release="checksum-note"[^>]*>).*?(</p>)'
if ([regex]::Matches($script:html, $notePattern).Count -ne 1) { Fail "index.html must have exactly one data-release=`"checksum-note`" paragraph" }
$script:html = [regex]::Replace($script:html, $notePattern, { param($m) $m.Groups[1].Value + $checksumNote + $m.Groups[2].Value })

# JSON-LD release facts.
foreach ($pair in @(
    @('softwareVersion', $clean),
    @('downloadUrl', $downloadUrl),
    @('releaseNotes', $releaseUrl),
    @('datePublished', $isoDate)
)) {
    $jsonKey = $pair[0]
    $jsonValue = ([System.Net.WebUtility]::HtmlEncode($pair[1])) -replace '"', '\"'
    $jPattern = '("' + [regex]::Escape($jsonKey) + '"\s*:\s*")[^"]*(")'
    if ([regex]::Matches($script:html, $jPattern).Count -eq 0) { Fail "JSON-LD field $jsonKey not found" }
    $script:html = [regex]::Replace($script:html, $jPattern, { param($m) $m.Groups[1].Value + $jsonValue + $m.Groups[2].Value })
}

# Generated changelog block.
$beginMarker = "<!-- BEGIN GENERATED CHANGELOG"
$endMarker = "<!-- END GENERATED CHANGELOG -->"
$beginAt = $script:html.IndexOf($beginMarker)
$endAt = $script:html.IndexOf($endMarker)
if ($beginAt -lt 0 -or $endAt -lt $beginAt) { Fail "index.html has no generated changelog markers" }
$endAt = $endAt + $endMarker.Length
$script:html = $script:html.Substring(0, $beginAt) + $generatedBlock + $script:html.Substring($endAt)

[System.IO.File]::WriteAllText($index, $script:html, $utf8)

# ---------------------------------------------------------------- sitemap.xml
$sitemapText = [System.IO.File]::ReadAllText($sitemap, [System.Text.Encoding]::UTF8)
if ($sitemapText -notmatch '<lastmod>[^<]*</lastmod>') { Fail "sitemap.xml has no <lastmod>" }
$today = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd", $invariant)
$sitemapText = [regex]::Replace($sitemapText, '<lastmod>[^<]*</lastmod>', "<lastmod>$today</lastmod>")
[System.IO.File]::WriteAllText($sitemap, $sitemapText, $utf8)

Write-Host "Updated index.html and sitemap.xml for $tag."
Write-Host "Download: $downloadUrl"
