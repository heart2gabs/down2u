param(
    [Parameter(Mandatory = $true)]
    [string]$OutputDir
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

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

function Test-VerifiedBinary([string]$Path) {
    $sidecar = "$Path.sha256"
    if (!(Test-Path -LiteralPath $Path) -or !(Test-Path -LiteralPath $sidecar)) { return $false }
    $expected = (Get-Content -LiteralPath $sidecar -Raw -Encoding ASCII).Trim().ToLowerInvariant()
    if ($expected -notmatch '^[0-9a-f]{64}$') { return $false }
    return (Get-FileSha256Hex $Path) -eq $expected
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$ffmpegPath = Join-Path $OutputDir "ffmpeg.exe"
$ffprobePath = Join-Path $OutputDir "ffprobe.exe"

if ((Test-VerifiedBinary $ffmpegPath) -and (Test-VerifiedBinary $ffprobePath)) {
    Write-Host "[MEDIA TOOLS] Using cached verified FFmpeg/FFprobe pair in $OutputDir"
    & $ffmpegPath -version | Select-Object -First 1
    exit 0
}

$assetName = "ffmpeg-master-latest-win64-gpl.zip"
$headers = @{ "User-Agent" = "down2u-ci-provisioner" }
if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) {
    $headers["Authorization"] = "Bearer $($env:GITHUB_TOKEN)"
}

Write-Host "[MEDIA TOOLS] Fetching official yt-dlp/FFmpeg-Builds ($assetName)..."
$rel = Invoke-RestMethod "https://api.github.com/repos/yt-dlp/FFmpeg-Builds/releases/latest" -Headers $headers
$zipUrl = ($rel.assets | Where-Object { $_.name -eq $assetName } | Select-Object -First 1).browser_download_url
$sumsUrl = ($rel.assets | Where-Object { $_.name -eq "checksums.sha256" } | Select-Object -First 1).browser_download_url
if ([string]::IsNullOrWhiteSpace($zipUrl) -or [string]::IsNullOrWhiteSpace($sumsUrl)) {
    throw "Official FFmpeg archive or checksums.sha256 missing from yt-dlp/FFmpeg-Builds latest release."
}

$tmpZip = Join-Path $OutputDir "$assetName.tmp"
& curl.exe -fsSL -L $zipUrl -o $tmpZip
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $tmpZip)) {
    throw "Failed downloading $assetName from $zipUrl (exit=$LASTEXITCODE)"
}

$sumsResp = Invoke-WebRequest -Uri $sumsUrl -Headers @{ "User-Agent" = "down2u-ci-provisioner" } -UseBasicParsing
$sumsText = if ($sumsResp.Content -is [byte[]]) { [System.Text.Encoding]::UTF8.GetString($sumsResp.Content) } else { [string]$sumsResp.Content }

$expectedHashes = @()
foreach ($rawLine in ($sumsText -split "`r?`n")) {
    $line = $rawLine.Trim()
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $parts = $line -split "\s+"
    if ($parts.Length -ge 2) {
        $name = $parts[-1].TrimStart('*')
        if ($name.StartsWith("./")) { $name = $name.Substring(2) }
        if ($name -ieq $assetName -or $name -ilike "*/$assetName") {
            $expectedHashes += $parts[0].Trim().ToLowerInvariant()
        }
    }
}
if ($expectedHashes.Count -ne 1 -or $expectedHashes[0] -notmatch '^[0-9a-f]{64}$') {
    throw "Missing or ambiguous SHA-256 entry for $assetName in checksums.sha256 (matches=$($expectedHashes.Count))."
}

$actualZipHash = Get-FileSha256Hex $tmpZip
if ($actualZipHash -ne $expectedHashes[0]) {
    Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue
    throw "SHA-256 mismatch for $assetName! Expected $($expectedHashes[0]), got $actualZipHash."
}
Write-Host "[MEDIA TOOLS] Verified archive SHA-256: $actualZipHash"

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($tmpZip)
try {
    foreach ($binName in @("ffmpeg.exe", "ffprobe.exe")) {
        $matches = @($zip.Entries | Where-Object { $_.Name -ieq $binName -and $_.FullName -like "*/bin/*" })
        if ($matches.Count -ne 1) {
            throw "Missing or ambiguous $binName in $assetName (matches=$($matches.Count))."
        }
        $dest = Join-Path $OutputDir $binName
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($matches[0], $dest, $true)
        $binHash = Get-FileSha256Hex $dest
        Set-Content -LiteralPath "$dest.sha256" -Value $binHash -Encoding ASCII
        Write-Host "[MEDIA TOOLS] Provisioned $binName ($binHash)"
    }
} finally {
    $zip.Dispose()
    Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue
}

& $ffmpegPath -version | Select-Object -First 1
exit 0
