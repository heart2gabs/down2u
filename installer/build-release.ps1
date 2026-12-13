param(
    [switch]$SkipArm64,
    [switch]$SkipInstaller,
    [switch]$ForceRefreshTools,
    [switch]$CiStrict,
    [string]$ExpectedTag = ""
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$Root = Split-Path -Parent $PSScriptRoot
$Dist = Join-Path $Root "dist"
$ToolsCache = Join-Path $Dist "_tools_cache"
$VerifyScript = Join-Path $PSScriptRoot "verify-release.ps1"

if ($CiStrict -and ($SkipArm64 -or $SkipInstaller)) {
    throw "-CiStrict requires the complete release set and cannot be combined with -SkipArm64 or -SkipInstaller."
}

# Read single source of truth version from Directory.Build.props and verify parity with down2u.iss & optional Git tag (BUG-034)
[xml]$PropsXml = Get-Content -Path (Join-Path $Root "Directory.Build.props") -Encoding UTF8
$Version = ($PropsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
& $VerifyScript -RepoRoot $Root -CheckVersionsOnly -ExpectedTag $ExpectedTag
if ($LASTEXITCODE -ne 0) {
    throw "Release version/license pre-check failed (exit $LASTEXITCODE)."
}

New-Item -ItemType Directory -Force -Path $Dist, $ToolsCache | Out-Null

function Get-FileSha256([string]$Path) {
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

function Fetch-Utf8Text([string]$Url) {
    $resp = Invoke-WebRequest -Uri $Url -UseBasicParsing
    if ($resp.Content -is [byte[]]) {
        return [System.Text.Encoding]::UTF8.GetString($resp.Content)
    }
    return [string]$resp.Content
}

function Verify-Checksum([string]$FilePath, [string]$AssetName, [string]$SumsText) {
    $foundHashes = @()
    foreach ($line in ($SumsText -split "`r?`n")) {
        $trimmed = $line.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
        $parts = $trimmed -split "\s+"
        if ($parts.Length -ge 2) {
            $name = $parts[-1].TrimStart('*')
            if ($name.StartsWith("./")) { $name = $name.Substring(2) }
            if ($name -ieq $AssetName -or $name -ilike "*/$AssetName") {
                $foundHashes += $parts[0].Trim().ToLowerInvariant()
            }
        }
    }
    if ($foundHashes.Count -ne 1 -or $foundHashes[0] -notmatch '^[0-9a-f]{64}$') {
        throw "Missing, ambiguous or invalid SHA-256 entry for $AssetName in official checksum manifest (matches=$($foundHashes.Count))!"
    }
    $expected = $foundHashes[0]
    $actual = Get-FileSha256 $FilePath
    if ($actual -ne $expected) {
        throw "SHA-256 mismatch for $AssetName! Expected $expected, got $actual"
    }
    Write-Host "  [SHA-256 OK] $AssetName ($actual)" -ForegroundColor Green
    return $actual
}

function Write-BinaryWithIntegrity([string]$SourcePath, [string]$DestPath) {
    Copy-Item $SourcePath $DestPath -Force
    $hash = Get-FileSha256 $DestPath
    Set-Content -Path "$DestPath.sha256" -Value $hash -Encoding ASCII
}

function Ensure-BundledTools([string]$Rid, [string]$TargetBinDir) {
    New-Item -ItemType Directory -Force -Path $TargetBinDir | Out-Null
    $ytAsset = if ($Rid -eq "win-arm64") { "yt-dlp_arm64.exe" } else { "yt-dlp.exe" }
    $ffAsset = if ($Rid -eq "win-arm64") { "ffmpeg-master-latest-winarm64-gpl.zip" } else { "ffmpeg-master-latest-win64-gpl.zip" }

    $cachedYt = Join-Path $ToolsCache "$Rid-yt-dlp.exe"
    $cachedFfmpeg = Join-Path $ToolsCache "$Rid-ffmpeg.exe"
    $cachedFfprobe = Join-Path $ToolsCache "$Rid-ffprobe.exe"

    # 1. Official yt-dlp with mandatory SHA-256 verification (invalidate local cache older than 7 days or on -ForceRefreshTools)
    $ytCacheStale = $ForceRefreshTools -or !(Test-Path $cachedYt) -or ((Get-Item $cachedYt).LastWriteTimeUtc -lt (Get-Date).ToUniversalTime().AddDays(-7))
    if ($ytCacheStale) {
        Write-Host "Fetching official yt-dlp ($ytAsset)..."
        $ytRel = Invoke-RestMethod "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest" -Headers @{"User-Agent"="down2u-ReleaseBuilder"}
        $binUrl = ($ytRel.assets | Where-Object { $_.name -eq $ytAsset }).browser_download_url
        $sumsUrl = ($ytRel.assets | Where-Object { $_.name -eq "SHA2-256SUMS" }).browser_download_url
        if ([string]::IsNullOrWhiteSpace($binUrl) -or [string]::IsNullOrWhiteSpace($sumsUrl)) {
            throw "Official yt-dlp binary or SHA2-256SUMS missing from release!"
        }
        Invoke-WebRequest -Uri $binUrl -OutFile $cachedYt -UseBasicParsing
        $sums = Fetch-Utf8Text $sumsUrl
        Verify-Checksum -FilePath $cachedYt -AssetName $ytAsset -SumsText $sums | Out-Null
    }
    Write-BinaryWithIntegrity -SourcePath $cachedYt -DestPath (Join-Path $TargetBinDir "yt-dlp.exe")

    # 2. Official FFmpeg & FFprobe with mandatory SHA-256 verification
    $ffCacheStale = $ForceRefreshTools -or !(Test-Path $cachedFfmpeg) -or !(Test-Path $cachedFfprobe) -or ((Get-Item $cachedFfmpeg).LastWriteTimeUtc -lt (Get-Date).ToUniversalTime().AddDays(-14))
    if ($ffCacheStale) {
        Write-Host "Fetching official FFmpeg ($ffAsset)..."
        $ffRel = Invoke-RestMethod "https://api.github.com/repos/yt-dlp/FFmpeg-Builds/releases/latest" -Headers @{"User-Agent"="down2u-ReleaseBuilder"}
        $zipUrl = ($ffRel.assets | Where-Object { $_.name -eq $ffAsset }).browser_download_url
        $sumsUrl = ($ffRel.assets | Where-Object { $_.name -eq "checksums.sha256" }).browser_download_url
        if ([string]::IsNullOrWhiteSpace($zipUrl) -or [string]::IsNullOrWhiteSpace($sumsUrl)) {
            throw "Official FFmpeg archive or checksums.sha256 missing from release!"
        }
        $tmpZip = Join-Path $ToolsCache $ffAsset
        & curl.exe -fsSL -L $zipUrl -o $tmpZip
        if ($LASTEXITCODE -ne 0) { throw "Failed downloading $ffAsset" }
        $sums = Fetch-Utf8Text $sumsUrl
        Verify-Checksum -FilePath $tmpZip -AssetName $ffAsset -SumsText $sums | Out-Null

        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [System.IO.Compression.ZipFile]::OpenRead($tmpZip)
        try {
            foreach ($binName in @("ffmpeg.exe", "ffprobe.exe")) {
                $binEntries = @($zip.Entries | Where-Object { $_.Name -ieq $binName -and $_.FullName -like "*/bin/*" })
                if ($binEntries.Count -ne 1) { throw "Missing or ambiguous $binName in $ffAsset" }
                $dest = if ($binName -eq "ffmpeg.exe") { $cachedFfmpeg } else { $cachedFfprobe }
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($binEntries[0], $dest, $true)
            }
        } finally {
            $zip.Dispose()
            Remove-Item $tmpZip -Force -ErrorAction SilentlyContinue
        }
    }
    Write-BinaryWithIntegrity -SourcePath $cachedFfmpeg -DestPath (Join-Path $TargetBinDir "ffmpeg.exe")
    Write-BinaryWithIntegrity -SourcePath $cachedFfprobe -DestPath (Join-Path $TargetBinDir "ffprobe.exe")
}

function Build-Target([string]$Rid) {
    Write-Host "`n=== Publishing self-contained $Rid ===" -ForegroundColor Cyan
    $staging = Join-Path $Dist "staging-$Rid"
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }

    dotnet publish (Join-Path $Root "src\UniversalVideoDownloader.App\UniversalVideoDownloader.App.csproj") `
        -c Release `
        -r $Rid `
        --self-contained true `
        -p:PublishSingleFile=false `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $staging

    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $Rid" }

    Ensure-BundledTools -Rid $Rid -TargetBinDir (Join-Path $staging "bin")

    # Copy mandatory documentation, licenses & Chromium + Firefox companion extensions into distribution (BUG-034)
    $licenseSrc = Join-Path $Root "LICENSE"
    $thirdPartySrc = Join-Path $Root "docs\THIRD_PARTY_LICENSES.md"
    if (!(Test-Path $licenseSrc) -or !(Test-Path $thirdPartySrc)) {
        throw "Mandatory LICENSE or docs\THIRD_PARTY_LICENSES.md missing!"
    }
    Copy-Item $licenseSrc $staging -Force
    Copy-Item $thirdPartySrc $staging -Force
    $extRootSrc = Join-Path $Root "extension"
    if (!(Test-Path $extRootSrc)) {
        throw "Mandatory companion extension directory missing: $extRootSrc"
    }
    Copy-Item $extRootSrc (Join-Path $staging "extension") -Recurse -Force

    # Build Portable ZIP (with portable.marker so settings/DB/logs remain self-contained in ./data)
    $portableStaging = Join-Path $Dist "portable-$Rid"
    if (Test-Path $portableStaging) { Remove-Item $portableStaging -Recurse -Force }
    Copy-Item $staging $portableStaging -Recurse -Force
    Set-Content -Path (Join-Path $portableStaging "portable.marker") -Value "Portable mode enabled. Application data is stored in ./data."

    $zipPath = Join-Path $Dist "down2u-$Version-$Rid-portable.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($portableStaging, $zipPath, [System.IO.Compression.CompressionLevel]::Fastest, $false)
    Remove-Item $portableStaging -Recurse -Force
    Write-Host "  [PORTABLE OK] $zipPath ($([Math]::Round((Get-Item $zipPath).Length / 1MB, 1)) MB)" -ForegroundColor Green
}

Build-Target -Rid "win-x64"

if (-not $SkipArm64) {
    Build-Target -Rid "win-arm64"
}

if (-not $SkipInstaller) {
    Write-Host "`n=== Building Windows x64 Installer (.exe) ===" -ForegroundColor Cyan
    $isccPaths = @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    )
    $iscc = $isccPaths | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) {
        $cmd = Get-Command iscc -ErrorAction SilentlyContinue
        if ($cmd) { $iscc = $cmd.Source }
    }

    if ($iscc) {
        & $iscc (Join-Path $PSScriptRoot "down2u.iss")
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed (exit $LASTEXITCODE)" }
        $expectedSetup = Join-Path $Dist "down2u-Setup-$Version-win-x64.exe"
        if (!(Test-Path $expectedSetup) -or (Get-Item $expectedSetup).Length -le 0) {
            throw "Expected installer output was not produced: $expectedSetup"
        }
        Write-Host "  [INSTALLER OK] Built Windows x64 Setup executable: $expectedSetup" -ForegroundColor Green
    } else {
        throw "Inno Setup (ISCC.exe) not found. Install Inno Setup 6 or pass -SkipInstaller explicitly for manual portable-only builds."
    }
}

# Generate CHECKSUMS.txt over exact release packages and run final integrity verification (BUG-034)
$pkgFiles = @(Get-ChildItem -Path $Dist -File | Where-Object { $_.Extension -in @(".exe", ".zip") } | Sort-Object Name)
$checksumLines = foreach ($f in $pkgFiles) {
    $hash = Get-FileSha256 $f.FullName
    "$hash  $($f.Name)"
}
Set-Content -Path (Join-Path $Dist "CHECKSUMS.txt") -Value $checksumLines -Encoding UTF8

$verifyArgs = @{
    RepoRoot = $Root
    DistDir = $Dist
    ExpectedTag = $ExpectedTag
}
if ($CiStrict) {
    $verifyArgs["RequireCompleteSet"] = $true
} else {
    if ($SkipInstaller) { $verifyArgs["AllowSkipInstaller"] = $true }
    if ($SkipArm64) { $verifyArgs["AllowSkipArm64"] = $true }
}
& $VerifyScript @verifyArgs
if ($LASTEXITCODE -ne 0) {
    throw "Release verification failed (exit $LASTEXITCODE)."
}

Write-Host "`n=== Release artifacts in $Dist ===" -ForegroundColor Cyan
Get-ChildItem $Dist -File | Select-Object Name, @{N="SizeMB";E={[Math]::Round($_.Length/1MB,1)}} | Format-Table -AutoSize
