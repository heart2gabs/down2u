param(
    [switch]$SkipArm64,
    [switch]$SkipInstaller
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$Root = Split-Path -Parent $PSScriptRoot
$Dist = Join-Path $Root "dist"
$ToolsCache = Join-Path $Dist "_tools_cache"
$Version = "1.0.0"

New-Item -ItemType Directory -Force -Path $Dist, $ToolsCache | Out-Null

function Get-FileSha256([string]$Path) {
    return (Get-FileHash -Path $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Verify-Checksum([string]$FilePath, [string]$AssetName, [string]$SumsText) {
    $expected = $null
    foreach ($line in ($SumsText -split "`r?`n")) {
        $trimmed = $line.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
        $parts = $trimmed -split "\s+"
        if ($parts.Length -ge 2) {
            $name = $parts[-1].TrimStart('*')
            if ($name -ieq $AssetName -or $name -ilike "*/$AssetName") {
                $expected = $parts[0].Trim().ToLowerInvariant()
                break
            }
        }
    }
    if ($expected) {
        $actual = Get-FileSha256 $FilePath
        if ($actual -ne $expected) {
            throw "SHA-256 mismatch for $AssetName! Expected $expected, got $actual"
        }
        Write-Host "  [SHA-256 OK] $AssetName ($actual)" -ForegroundColor Green
    }
}

function Ensure-BundledTools([string]$Rid, [string]$TargetBinDir) {
    New-Item -ItemType Directory -Force -Path $TargetBinDir | Out-Null
    $ytAsset = if ($Rid -eq "win-arm64") { "yt-dlp_arm64.exe" } else { "yt-dlp.exe" }
    $ffAsset = if ($Rid -eq "win-arm64") { "ffmpeg-master-latest-winarm64-gpl.zip" } else { "ffmpeg-master-latest-win64-gpl.zip" }

    $cachedYt = Join-Path $ToolsCache "$Rid-yt-dlp.exe"
    $cachedFfmpeg = Join-Path $ToolsCache "$Rid-ffmpeg.exe"
    $cachedFfprobe = Join-Path $ToolsCache "$Rid-ffprobe.exe"

    # 1. Official yt-dlp with SHA-256 verification
    if (!(Test-Path $cachedYt)) {
        Write-Host "Fetching official yt-dlp ($ytAsset)..."
        $ytRel = Invoke-RestMethod "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest" -Headers @{"User-Agent"="UVD-ReleaseBuilder"}
        $binUrl = ($ytRel.assets | Where-Object { $_.name -eq $ytAsset }).browser_download_url
        $sumsUrl = ($ytRel.assets | Where-Object { $_.name -eq "SHA2-256SUMS" }).browser_download_url
        Invoke-WebRequest -Uri $binUrl -OutFile $cachedYt -UseBasicParsing
        $sums = (Invoke-WebRequest -Uri $sumsUrl -UseBasicParsing).Content
        Verify-Checksum -FilePath $cachedYt -AssetName $ytAsset -SumsText $sums
    }
    Copy-Item $cachedYt (Join-Path $TargetBinDir "yt-dlp.exe") -Force

    # 2. Official FFmpeg & FFprobe
    if (!(Test-Path $cachedFfmpeg) -or !(Test-Path $cachedFfprobe)) {
        # Reuse verified local winget yt-dlp.FFmpeg binaries for win-x64 if present, else download official release with SHA-256 verification
        $localFfmpeg = (Get-Command ffmpeg -ErrorAction SilentlyContinue).Source
        $localFfprobe = (Get-Command ffprobe -ErrorAction SilentlyContinue).Source
        if ($Rid -eq "win-x64" -and $localFfmpeg -and $localFfprobe -and (Test-Path $localFfmpeg) -and (Test-Path $localFfprobe)) {
            Write-Host "Using local verified WinGet yt-dlp.FFmpeg win64 binaries..."
            Copy-Item $localFfmpeg $cachedFfmpeg -Force
            Copy-Item $localFfprobe $cachedFfprobe -Force
        } else {
            Write-Host "Fetching official FFmpeg ($ffAsset)..."
            $ffRel = Invoke-RestMethod "https://api.github.com/repos/yt-dlp/FFmpeg-Builds/releases/latest" -Headers @{"User-Agent"="UVD-ReleaseBuilder"}
            $zipUrl = ($ffRel.assets | Where-Object { $_.name -eq $ffAsset }).browser_download_url
            $sumsUrl = ($ffRel.assets | Where-Object { $_.name -eq "checksums.sha256" }).browser_download_url
            $tmpZip = Join-Path $ToolsCache $ffAsset
            & curl.exe -fsSL -L $zipUrl -o $tmpZip
            if ($LASTEXITCODE -ne 0) { throw "Failed downloading $ffAsset" }
            if ($sumsUrl) {
                $sums = (Invoke-WebRequest -Uri $sumsUrl -UseBasicParsing).Content
                Verify-Checksum -FilePath $tmpZip -AssetName $ffAsset -SumsText $sums
            }
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [System.IO.Compression.ZipFile]::OpenRead($tmpZip)
            try {
                foreach ($binName in @("ffmpeg.exe", "ffprobe.exe")) {
                    $entry = $zip.Entries | Where-Object { $_.Name -ieq $binName -and $_.FullName -like "*/bin/*" } | Select-Object -First 1
                    $dest = if ($binName -eq "ffmpeg.exe") { $cachedFfmpeg } else { $cachedFfprobe }
                    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
                }
            } finally {
                $zip.Dispose()
                Remove-Item $tmpZip -Force -ErrorAction SilentlyContinue
            }
        }
    }
    Copy-Item $cachedFfmpeg (Join-Path $TargetBinDir "ffmpeg.exe") -Force
    Copy-Item $cachedFfprobe (Join-Path $TargetBinDir "ffprobe.exe") -Force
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

    # Copy documentation & license files into distribution
    Copy-Item (Join-Path $Root "LICENSE") $staging -Force -ErrorAction SilentlyContinue
    Copy-Item (Join-Path $Root "docs\THIRD_PARTY_LICENSES.md") $staging -Force -ErrorAction SilentlyContinue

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
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed" }
        Write-Host "  [INSTALLER OK] Built Windows x64 Setup executable in $Dist" -ForegroundColor Green
    } else {
        Write-Warning "Inno Setup (ISCC.exe) not found. Skipping .exe installer build."
    }
}

Write-Host "`n=== Release artifacts in $Dist ===" -ForegroundColor Cyan
Get-ChildItem $Dist -File | Select-Object Name, @{N="SizeMB";E={[Math]::Round($_.Length/1MB,1)}} | Format-Table -AutoSize
