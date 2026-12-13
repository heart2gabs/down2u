param(
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$DistDir = "",
    [string]$ExpectedTag = "",
    [switch]$CheckVersionsOnly,
    [switch]$RequireCompleteSet,
    [switch]$AllowSkipInstaller,
    [switch]$AllowSkipArm64
)

$ErrorActionPreference = "Stop"

function Get-FileSha256Hex([string]$Path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        $bytes = $sha.ComputeHash($fs)
        return ([System.BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()
    } finally {
        $fs.Dispose()
        $sha.Dispose()
    }
}

if ([string]::IsNullOrWhiteSpace($DistDir)) {
    $DistDir = Join-Path $RepoRoot "dist"
}

if ($RequireCompleteSet -and ($AllowSkipInstaller -or $AllowSkipArm64)) {
    throw "Conflicting flags: -RequireCompleteSet cannot be combined with -AllowSkipInstaller or -AllowSkipArm64."
}

# 1. Verify mandatory repository metadata & license files
$propsPath = Join-Path $RepoRoot "Directory.Build.props"
$issPath = Join-Path $RepoRoot "installer\down2u.iss"
$licensePath = Join-Path $RepoRoot "LICENSE"
$thirdPartyPath = Join-Path $RepoRoot "docs\THIRD_PARTY_LICENSES.md"

foreach ($requiredMeta in @($propsPath, $issPath, $licensePath, $thirdPartyPath)) {
    if (!(Test-Path $requiredMeta) -or (Get-Item $requiredMeta).Length -le 0) {
        throw "Mandatory release metadata/license file missing or empty: $requiredMeta"
    }
}

[xml]$propsXml = Get-Content -Path $propsPath -Encoding UTF8
$propsVersion = ($propsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
$assemblyVersion = ($propsXml.Project.PropertyGroup.AssemblyVersion | Where-Object { $_ } | Select-Object -First 1)
$fileVersion = ($propsXml.Project.PropertyGroup.FileVersion | Where-Object { $_ } | Select-Object -First 1)

if ([string]::IsNullOrWhiteSpace($propsVersion) -or $propsVersion.Trim() -notmatch '^\d+\.\d+\.\d+$') {
    throw "Invalid or missing <Version> in Directory.Build.props: '$propsVersion'"
}
$version = $propsVersion.Trim()
$expectedFourPart = "$version.0"

if ($assemblyVersion -ne $expectedFourPart) {
    throw "Version drift: Directory.Build.props <AssemblyVersion>='$assemblyVersion' does not match <Version>='$version' (expected '$expectedFourPart')."
}
if ($fileVersion -ne $expectedFourPart) {
    throw "Version drift: Directory.Build.props <FileVersion>='$fileVersion' does not match <Version>='$version' (expected '$expectedFourPart')."
}

$issContent = Get-Content -Path $issPath -Raw -Encoding UTF8
$issMatch = [regex]::Match($issContent, '#define\s+MyAppVersion\s+"([^"]+)"')
if (-not $issMatch.Success) {
    throw "Unable to find #define MyAppVersion in installer/down2u.iss."
}
$issVersion = $issMatch.Groups[1].Value.Trim()
if ($issVersion -ne $version) {
    throw "Version drift: installer/down2u.iss MyAppVersion='$issVersion' does not match Directory.Build.props Version='$version'."
}

if (-not [string]::IsNullOrWhiteSpace($ExpectedTag)) {
    $normTag = $ExpectedTag.Trim()
    if ($normTag.StartsWith("refs/tags/", [System.StringComparison]::OrdinalIgnoreCase)) {
        $normTag = $normTag.Substring("refs/tags/".Length)
    }
    if ($normTag.StartsWith("v", [System.StringComparison]::OrdinalIgnoreCase)) {
        $normTag = $normTag.Substring(1)
    }
    if ($normTag -ne $version) {
        throw "Version drift: release tag '$ExpectedTag' resolves to '$normTag', which does not match repository version '$version'."
    }
}

Write-Host "[VERIFY] Version & license parity OK: v$version" -ForegroundColor Green

if ($CheckVersionsOnly) {
    Write-Output "RELEASE_VERSION=$version"
    exit 0
}

# 2. Verify exact release artifact set in DistDir
if (!(Test-Path $DistDir)) {
    throw "Distribution directory not found: $DistDir"
}

$expectedArchives = @("down2u-$version-win-x64-portable.zip")
if ($RequireCompleteSet -or -not $AllowSkipArm64) {
    $expectedArchives += "down2u-$version-win-arm64-portable.zip"
}

$expectedPackages = @() + $expectedArchives
if ($RequireCompleteSet -or -not $AllowSkipInstaller) {
    $expectedPackages += "down2u-Setup-$version-win-x64.exe"
}

foreach ($pkg in $expectedPackages) {
    $full = Join-Path $DistDir $pkg
    if (!(Test-Path $full) -or (Get-Item $full).Length -le 0) {
        throw "Missing or empty mandatory release artifact: $pkg (expected in $DistDir)"
    }
}

# Ensure no stale or version-mismatched .exe/.zip files exist in DistDir
$actualPkgFiles = @(Get-ChildItem -Path $DistDir -File | Where-Object { $_.Extension -in @(".exe", ".zip") } | Select-Object -ExpandProperty Name)
foreach ($actual in $actualPkgFiles) {
    if ($expectedPackages -notcontains $actual) {
        throw "Unexpected or stale release package found in dist directory: '$actual' (expected only: $($expectedPackages -join ', '))"
    }
}

# 3. Verify CHECKSUMS.txt matches exact expected packages and SHA-256 digests
$checksumsPath = Join-Path $DistDir "CHECKSUMS.txt"
if (!(Test-Path $checksumsPath) -or (Get-Item $checksumsPath).Length -le 0) {
    throw "Missing or empty CHECKSUMS.txt in $DistDir"
}

$checksumMap = @{}
foreach ($rawLine in (Get-Content -Path $checksumsPath -Encoding UTF8)) {
    $line = $rawLine.Trim()
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $m = [regex]::Match($line, '^([0-9a-fA-F]{64})\s+\*?(.+)$')
    if (-not $m.Success) {
        throw "Malformed CHECKSUMS.txt line: '$line'"
    }
    $hash = $m.Groups[1].Value.ToLowerInvariant()
    $name = $m.Groups[2].Value.Trim()
    if ($checksumMap.ContainsKey($name)) {
        throw "Duplicate entry in CHECKSUMS.txt for '$name'"
    }
    $checksumMap[$name] = $hash
}

if ($checksumMap.Count -ne $expectedPackages.Count) {
    throw "CHECKSUMS.txt entry count ($($checksumMap.Count)) does not match expected package count ($($expectedPackages.Count))."
}

foreach ($pkg in $expectedPackages) {
    if (-not $checksumMap.ContainsKey($pkg)) {
        throw "CHECKSUMS.txt is missing entry for '$pkg'."
    }
    $actualHash = Get-FileSha256Hex (Join-Path $DistDir $pkg)
    if ($actualHash -ne $checksumMap[$pkg]) {
        throw "SHA-256 mismatch in CHECKSUMS.txt for '$pkg': expected $($checksumMap[$pkg]), got $actualHash"
    }
}

# 4. Inspect portable ZIP internal integrity (executable, marker, licenses, verified bundled tools, extensions)
Add-Type -AssemblyName System.IO.Compression.FileSystem
$requiredZipEntries = @(
    "down2u.exe",
    "portable.marker",
    "LICENSE",
    "THIRD_PARTY_LICENSES.md",
    "bin/yt-dlp.exe",
    "bin/yt-dlp.exe.sha256",
    "bin/ffmpeg.exe",
    "bin/ffmpeg.exe.sha256",
    "bin/ffprobe.exe",
    "bin/ffprobe.exe.sha256",
    "extension/down2u-companion/manifest.json",
    "extension/down2u-companion-firefox/manifest.json"
)

foreach ($zipName in $expectedArchives) {
    $zipPath = Join-Path $DistDir $zipName
    $zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $entrySet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $zip.Entries) {
            $normalized = $entry.FullName.Replace('\', '/')
            if ($entry.Length -gt 0) {
                [void]$entrySet.Add($normalized)
            }
        }
        foreach ($req in $requiredZipEntries) {
            if (-not $entrySet.Contains($req)) {
                throw "Portable archive '$zipName' is missing mandatory non-empty entry '$req'."
            }
        }
    } finally {
        $zip.Dispose()
    }
}

Write-Host "[VERIFY] Release artifacts, SHA-256 CHECKSUMS.txt and archive manifests OK ($($expectedPackages.Count) packages)." -ForegroundColor Green
Write-Output "RELEASE_VERSION=$version"
exit 0
