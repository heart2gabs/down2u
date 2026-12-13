using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.Infrastructure.Updates;

/// <summary>
/// Checks official GitHub Releases (heart2gabs/down2u), verifies SHA-256 via CHECKSUMS.txt,
/// and applies updates cleanly for both Installed (Inno Setup) and Portable distributions.
/// </summary>
public sealed class AppUpdateService : IAppUpdateService
{
    public const string GitHubRepo = "heart2gabs/down2u";
    public const string PortableTransactionDirPrefix = ".d2u_update_tx_";
    private const string PortableJournalFileName = "tx.json";
    private const long MaxPortableExtractedBytes = 1024L * 1024 * 1024; // 1 GB safety ceiling
    private const string LatestReleaseApi = $"https://api.github.com/repos/{GitHubRepo}/releases/latest";
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ChunkReadTimeout = TimeSpan.FromSeconds(45);

    private readonly AppPaths _paths;
    private readonly HttpClient _http;
    private readonly IDiagnosticsLogger _logger;

    public string CurrentVersion { get; }
    public string RepositoryUrl => $"https://github.com/{GitHubRepo}";

    public AppUpdateService(AppPaths paths, HttpClient http, IDiagnosticsLogger logger, string? currentVersionOverride = null)
    {
        _paths = paths;
        _http = http;
        _logger = logger;
        CurrentVersion = !string.IsNullOrWhiteSpace(currentVersionOverride)
            ? NormalizeVersionString(currentVersionOverride)
            : DetectCurrentVersion();
    }

    public async Task<AppUpdateInfo> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ApiTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            req.Headers.UserAgent.ParseAdd($"down2u/{CurrentVersion}");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);

            var result = ParseReleaseJson(doc.RootElement, CurrentVersion, _paths.IsPortableMode, RuntimeInformation.OSArchitecture);
            _logger.Info("AppUpdate", $"Checked GitHub release: current=v{result.CurrentVersion}, latest=v{result.LatestVersion}, updateAvailable={result.IsUpdateAvailable}");
            return result;
        }
        catch (Exception ex)
        {
            _logger.Warn("AppUpdate", $"Failed checking GitHub release: {ex.Message}");
            return new AppUpdateInfo(
                CurrentVersion,
                CurrentVersion,
                IsUpdateAvailable: false,
                ReleaseNotes: null,
                ReleaseHtmlUrl: $"{RepositoryUrl}/releases",
                AssetName: null,
                AssetDownloadUrl: null,
                ChecksumsDownloadUrl: null,
                IsPortableInstall: _paths.IsPortableMode);
        }
    }

    public static AppUpdateInfo ParseReleaseJson(
        JsonElement root,
        string currentVersion,
        bool isPortable,
        Architecture arch)
    {
        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
        var latestVersion = NormalizeVersionString(tag ?? currentVersion);
        var htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString() : $"https://github.com/{GitHubRepo}/releases";
        var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() : null;

        string? setupExactName = null, setupExactUrl = null;
        string? setupX64Name = null, setupX64Url = null;
        string? setupGenericName = null, setupGenericUrl = null;
        string? portableName = null, portableUrl = null;
        string? checksumsUrl = null;

        var ridToken = arch == Architecture.Arm64 ? "win-arm64" : "win-x64";

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                var url = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                    continue;

                if (name.Equals("CHECKSUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl = url;
                }
                else if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                         name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                {
                    if (name.Contains(ridToken, StringComparison.OrdinalIgnoreCase))
                    {
                        setupExactName = name;
                        setupExactUrl = url;
                    }
                    else if (name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
                    {
                        setupX64Name = name;
                        setupX64Url = url;
                    }
                    else if (!name.Contains("win-arm64", StringComparison.OrdinalIgnoreCase) &&
                             !name.Contains("win-x86", StringComparison.OrdinalIgnoreCase))
                    {
                        setupGenericName = name;
                        setupGenericUrl = url;
                    }
                }
                else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                         name.Contains(ridToken, StringComparison.OrdinalIgnoreCase) &&
                         name.Contains("portable", StringComparison.OrdinalIgnoreCase))
                {
                    portableName = name;
                    portableUrl = url;
                }
            }
        }

        // Decide distribution channel FIRST, then select a compatible architecture asset within that channel (BUG-029).
        // Installed copies MUST NEVER implicitly switch to the portable ZIP channel.
        string? chosenName;
        string? chosenUrl;
        if (isPortable)
        {
            chosenName = portableName;
            chosenUrl = portableUrl;
        }
        else if (arch == Architecture.Arm64)
        {
            // Installed copy on Windows ARM64: prefer native win-arm64 Setup if published; otherwise keep the
            // x64compatible Inno Setup installer (never a portable ZIP).
            chosenName = setupExactName ?? setupX64Name ?? setupGenericName;
            chosenUrl = setupExactUrl ?? setupX64Url ?? setupGenericUrl;
        }
        else
        {
            // Installed copy on x64: only accept matching win-x64 or generic Setup installer (never arm64 or portable ZIP).
            chosenName = setupExactName ?? setupGenericName;
            chosenUrl = setupExactUrl ?? setupGenericUrl;
        }

        var versionIsNewer = IsNewerVersion(currentVersion, latestVersion);
        var hasVerifiedAsset = !string.IsNullOrWhiteSpace(chosenUrl) &&
                               !string.IsNullOrWhiteSpace(checksumsUrl);
        var isNewer = versionIsNewer && hasVerifiedAsset;
        var manualUpdateRequired = versionIsNewer && !hasVerifiedAsset;

        return new AppUpdateInfo(
            CurrentVersion: NormalizeVersionString(currentVersion),
            LatestVersion: latestVersion,
            IsUpdateAvailable: isNewer,
            ReleaseNotes: FormatBriefReleaseNotes(body),
            ReleaseHtmlUrl: htmlUrl,
            AssetName: chosenName,
            AssetDownloadUrl: chosenUrl,
            ChecksumsDownloadUrl: checksumsUrl,
            IsPortableInstall: isPortable,
            ManualUpdateRequired: manualUpdateRequired);
    }

    public async Task<bool> DownloadAndApplyUpdateAsync(
        AppUpdateInfo update,
        IProgress<(double Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!update.IsUpdateAvailable ||
            string.IsNullOrWhiteSpace(update.AssetDownloadUrl) ||
            string.IsNullOrWhiteSpace(update.AssetName))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(update.ChecksumsDownloadUrl))
        {
            _logger.Error("AppUpdate", "Official release CHECKSUMS.txt is missing; update refused.");
            return false;
        }

        if (update.IsPortableInstall != _paths.IsPortableMode)
        {
            _logger.Error("AppUpdate", $"Refusing implicit distribution channel switch (runtimePortable={_paths.IsPortableMode}, updatePortable={update.IsPortableInstall}).");
            return false;
        }

        if (!_paths.IsPortableMode && update.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            _logger.Error("AppUpdate", "Refusing portable ZIP updater script for an installed copy.");
            return false;
        }

        if (_paths.IsPortableMode && !update.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            _logger.Error("AppUpdate", "Refusing installer executable for a portable copy.");
            return false;
        }

        try
        {
            // Enforce official GitHub release origin for both payload and checksum manifest
            DependencyManager.ValidateReleaseAssetUrl(update.AssetDownloadUrl, GitHubRepo);
            DependencyManager.ValidateReleaseAssetUrl(update.ChecksumsDownloadUrl, GitHubRepo);

            var workDir = Path.Combine(Path.GetTempPath(), "down2u-update", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            var payloadPath = Path.Combine(workDir, Path.GetFileName(update.AssetName));

            progress?.Report((5, $"Downloading down2u v{update.LatestVersion}..."));
            await DownloadFileAsync(update.AssetDownloadUrl, payloadPath, pct =>
            {
                progress?.Report((5 + pct * 0.78, $"Downloading down2u v{update.LatestVersion} ({pct:F0}%)..."));
            }, cancellationToken).ConfigureAwait(false);

            progress?.Report((86, "Verifying SHA-256 signature..."));
            var checksumsText = await FetchTextAsync(update.ChecksumsDownloadUrl, cancellationToken).ConfigureAwait(false);
            DependencyManager.VerifySha256OrThrow(payloadPath, update.AssetName, checksumsText);

            if (!update.IsPortableInstall && payloadPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report((95, "Launching verified installer..."));
                var psi = new ProcessStartInfo
                {
                    FileName = payloadPath,
                    Arguments = "/SILENT /CLOSEAPPLICATIONS /NORESTART /NORESTARTAPPLICATIONS",
                    UseShellExecute = true
                };
                Process.Start(psi);
                _logger.Info("AppUpdate", $"Launched verified installer for v{update.LatestVersion}.");
                progress?.Report((100, "Applying update..."));
                return true;
            }
            else if (update.IsPortableInstall && _paths.IsPortableMode && payloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report((92, "Extracting verified portable package..."));
                var extractDir = Path.Combine(workDir, "extracted");
                var sourceRoot = ExtractAndValidatePortableArchive(payloadPath, extractDir);

                var scriptPath = Path.Combine(workDir, "apply-portable-update.ps1");
                var targetDir = _paths.AppBaseDirectory.TrimEnd('\\', '/');
                var currentPid = Environment.ProcessId;

                File.WriteAllText(scriptPath, BuildPortableUpdateScript(), Encoding.UTF8);

                var psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                var psi = new ProcessStartInfo
                {
                    FileName = psExe,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                // Isolate Windows PowerShell 5.1 from any inherited PowerShell 7 PSModulePath
                psi.Environment.Remove("PSModulePath");
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-ExecutionPolicy");
                psi.ArgumentList.Add("Bypass");
                psi.ArgumentList.Add("-File");
                psi.ArgumentList.Add(scriptPath);
                psi.ArgumentList.Add("-OldPid");
                psi.ArgumentList.Add(currentPid.ToString());
                psi.ArgumentList.Add("-Src");
                psi.ArgumentList.Add(sourceRoot);
                psi.ArgumentList.Add("-Dst");
                psi.ArgumentList.Add(targetDir);
                psi.ArgumentList.Add("-Work");
                psi.ArgumentList.Add(workDir);

                var proc = Process.Start(psi);
                if (proc is null)
                    throw new InvalidOperationException("Failed to launch portable updater helper.");

                _logger.Info("AppUpdate", $"Scheduled reversible portable update to v{update.LatestVersion} (staging validated).");
                progress?.Report((100, "Restarting down2u..."));
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.Error("AppUpdate", $"Failed updating down2u to v{update.LatestVersion}", ex);
            return false;
        }
    }

    public static bool IsNewerVersion(string? currentRaw, string? latestRaw)
    {
        if (!TryParseSemanticVersion(currentRaw, out var current) ||
            !TryParseSemanticVersion(latestRaw, out var latest))
        {
            return false;
        }

        return latest > current;
    }

    public static string NormalizeVersionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "1.0.0";

        var s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];

        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0) s = s[..plusIdx];
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0) s = s[..dashIdx];

        if (Version.TryParse(s, out var v))
        {
            var build = v.Build >= 0 ? v.Build : 0;
            return $"{v.Major}.{v.Minor}.{build}";
        }

        return s;
    }

    private static bool TryParseSemanticVersion(string? raw, out Version version)
    {
        var norm = NormalizeVersionString(raw);
        return Version.TryParse(norm, out version!);
    }

    private static string DetectCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
            return NormalizeVersionString(infoVer);

        var ver = asm.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "1.0.0";
    }

    private static string? FormatBriefReleaseNotes(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return null;

        var lines = rawBody
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(8)
            .ToList();

        var joined = string.Join(Environment.NewLine, lines);
        return joined.Length > 480 ? joined[..477] + "..." : joined;
    }

    /// <summary>
    /// Safely extracts a verified portable update archive into <paramref name="extractDir"/> with zip-slip
    /// path containment and total size checks, returning the resolved payload root containing <c>down2u.exe</c>.
    /// </summary>
    public static string ExtractAndValidatePortableArchive(string zipPath, string extractDir)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            throw new FileNotFoundException("Portable update archive not found.", zipPath);

        Directory.CreateDirectory(extractDir);
        var extractRootFull = Path.GetFullPath(extractDir);
        var extractRootPrefix = extractRootFull.EndsWith(Path.DirectorySeparatorChar)
            ? extractRootFull
            : extractRootFull + Path.DirectorySeparatorChar;

        long totalExtracted = 0;
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            if (archive.Entries.Count == 0)
                throw new InvalidOperationException("Portable update archive is empty.");

            foreach (var entry in archive.Entries)
            {
                var destinationPath = Path.GetFullPath(Path.Combine(extractRootFull, entry.FullName));
                if (!destinationPath.StartsWith(extractRootPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Unsafe archive path blocked: {entry.FullName}");

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                var parent = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrWhiteSpace(parent))
                    Directory.CreateDirectory(parent);

                using var src = entry.Open();
                using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
                var buffer = new byte[81920];
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    totalExtracted += read;
                    if (totalExtracted > MaxPortableExtractedBytes)
                        throw new InvalidOperationException("Portable update archive exceeded maximum allowed size.");
                    dst.Write(buffer, 0, read);
                }
            }
        }

        // Handle either flat zip root or single nested root directory
        var sourceRoot = extractRootFull;
        if (!File.Exists(Path.Combine(sourceRoot, "down2u.exe")))
        {
            var subDirs = Directory.GetDirectories(extractRootFull);
            if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "down2u.exe")))
                sourceRoot = subDirs[0];
        }

        var exePath = Path.Combine(sourceRoot, "down2u.exe");
        if (!File.Exists(exePath) || new FileInfo(exePath).Length == 0)
            throw new InvalidOperationException("Portable update archive does not contain a valid down2u.exe.");

        return sourceRoot;
    }

    /// <summary>
    /// Builds a Windows PowerShell 5.1-safe transactional portable update script that:
    /// 1) waits for the active process to exit,
    /// 2) stages and verifies the entire new version on the destination volume BEFORE touching active files,
    /// 3) records a recovery journal and backups of replaced files while preserving <c>data\</c> and <c>portable.marker</c>,
    /// 4) swaps files reversibly and rolls back completely to the previous coherent version on any lock/IO/launch error.
    /// </summary>
    public static string BuildPortableUpdateScript()
    {
        var psScript = new StringBuilder();
        psScript.AppendLine("param([int]$OldPid, [string]$Src, [string]$Dst, [string]$Work, [switch]$SkipLaunch)");
        psScript.AppendLine("$ErrorActionPreference = 'Stop'");
        psScript.AppendLine("$exited = $false");
        psScript.AppendLine("for ($i = 0; $i -lt 120; $i++) {");
        psScript.AppendLine("    if (-not (Get-Process -Id $OldPid -ErrorAction SilentlyContinue)) { $exited = $true; break }");
        psScript.AppendLine("    Start-Sleep -Milliseconds 250");
        psScript.AppendLine("}");
        psScript.AppendLine("if (-not $exited) { exit 1 }");
        psScript.AppendLine("if (-not (Test-Path -LiteralPath $Src) -or -not (Test-Path -LiteralPath $Dst)) { exit 2 }");
        psScript.AppendLine("$srcRoot = (Resolve-Path -LiteralPath $Src).Path.TrimEnd('\\', '/')");
        psScript.AppendLine("$dstRoot = (Resolve-Path -LiteralPath $Dst).Path.TrimEnd('\\', '/')");
        psScript.AppendLine("$utf8NoBom = New-Object System.Text.UTF8Encoding($false)");
        psScript.AppendLine("function Get-Sha256Hex([string]$filePath) {");
        psScript.AppendLine("    $sha = [System.Security.Cryptography.SHA256]::Create()");
        psScript.AppendLine("    $fs = [System.IO.File]::OpenRead($filePath)");
        psScript.AppendLine("    try {");
        psScript.AppendLine("        $bytes = $sha.ComputeHash($fs)");
        psScript.AppendLine("        return ([System.BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()");
        psScript.AppendLine("    } finally {");
        psScript.AppendLine("        $fs.Dispose()");
        psScript.AppendLine("        $sha.Dispose()");
        psScript.AppendLine("    }");
        psScript.AppendLine("}");
        psScript.AppendLine("function Write-JournalFile([string]$path, $obj) {");
        psScript.AppendLine("    $tmp = $path + '.tmp'");
        psScript.AppendLine("    $json = $obj | ConvertTo-Json -Depth 6");
        psScript.AppendLine("    [System.IO.File]::WriteAllText($tmp, $json, $utf8NoBom)");
        psScript.AppendLine("    Move-Item -LiteralPath $tmp -Destination $path -Force");
        psScript.AppendLine("}");
        psScript.AppendLine("function Ensure-ParentDir([string]$filePath, [System.Collections.Generic.List[string]]$createdDirs) {");
        psScript.AppendLine("    $parent = Split-Path -Path $filePath -Parent");
        psScript.AppendLine("    if ([string]::IsNullOrWhiteSpace($parent) -or (Test-Path -LiteralPath $parent)) { return }");
        psScript.AppendLine("    $stack = New-Object System.Collections.Generic.List[string]");
        psScript.AppendLine("    $cur = $parent");
        psScript.AppendLine("    while (-not [string]::IsNullOrWhiteSpace($cur) -and -not (Test-Path -LiteralPath $cur)) {");
        psScript.AppendLine("        $stack.Add($cur)");
        psScript.AppendLine("        $next = Split-Path -Path $cur -Parent");
        psScript.AppendLine("        if ($next -eq $cur) { break }");
        psScript.AppendLine("        $cur = $next");
        psScript.AppendLine("    }");
        psScript.AppendLine("    for ($k = $stack.Count - 1; $k -ge 0; $k--) {");
        psScript.AppendLine("        New-Item -ItemType Directory -Path $stack[$k] -Force | Out-Null");
        psScript.AppendLine("        if ($null -ne $createdDirs) { $createdDirs.Add($stack[$k]) }");
        psScript.AppendLine("    }");
        psScript.AppendLine("}");
        psScript.AppendLine("$entries = New-Object System.Collections.Generic.List[object]");
        psScript.AppendLine("$srcFiles = @(Get-ChildItem -LiteralPath $srcRoot -Recurse -File -Force)");
        psScript.AppendLine("foreach ($f in $srcFiles) {");
        psScript.AppendLine("    $rel = $f.FullName.Substring($srcRoot.Length).TrimStart('\\', '/')");
        psScript.AppendLine("    $topSegment = ($rel -split '[\\\\/]')[0]");
        psScript.AppendLine("    if ($topSegment -ieq 'data' -or $topSegment -ieq 'portable.marker' -or $topSegment.StartsWith('.d2u_update_tx_', [System.StringComparison]::OrdinalIgnoreCase)) { continue }");
        psScript.AppendLine("    $hash = Get-Sha256Hex $f.FullName");
        psScript.AppendLine("    $entries.Add([pscustomobject]@{ rel = $rel; src = $f.FullName; expectedLength = [long]$f.Length; expectedSha256 = $hash; hadExisting = $false })");
        psScript.AppendLine("}");
        psScript.AppendLine("if ($entries.Count -eq 0) { exit 2 }");
        psScript.AppendLine("$txDir = Join-Path $dstRoot ('.d2u_update_tx_' + [Guid]::NewGuid().ToString('N'))");
        psScript.AppendLine("$stageDir = Join-Path $txDir 'stage'");
        psScript.AppendLine("$backupDir = Join-Path $txDir 'backup'");
        psScript.AppendLine("$evictedDir = Join-Path $txDir 'evicted'");
        psScript.AppendLine("$journalPath = Join-Path $txDir 'tx.json'");
        psScript.AppendLine("$evictedList = New-Object System.Collections.Generic.List[string]");
        psScript.AppendLine("$placedList = New-Object System.Collections.Generic.List[string]");
        psScript.AppendLine("$createdDirs = New-Object System.Collections.Generic.List[string]");
        psScript.AppendLine("$journalEntries = New-Object System.Collections.Generic.List[object]");
        psScript.AppendLine("$swapped = $false");
        psScript.AppendLine("try {");
        psScript.AppendLine("    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null");
        psScript.AppendLine("    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null");
        psScript.AppendLine("    New-Item -ItemType Directory -Path $evictedDir -Force | Out-Null");
        psScript.AppendLine("    # Stage and verify the full new version on destination volume BEFORE touching any active file");
        psScript.AppendLine("    foreach ($e in $entries) {");
        psScript.AppendLine("        $stagedPath = Join-Path $stageDir $e.rel");
        psScript.AppendLine("        Ensure-ParentDir $stagedPath $null");
        psScript.AppendLine("        Copy-Item -LiteralPath $e.src -Destination $stagedPath -Force");
        psScript.AppendLine("        $stagedItem = Get-Item -LiteralPath $stagedPath");
        psScript.AppendLine("        $stagedHash = Get-Sha256Hex $stagedPath");
        psScript.AppendLine("        if ($stagedItem.Length -ne $e.expectedLength -or $stagedHash -ne $e.expectedSha256) {");
        psScript.AppendLine("            throw ('Staged payload verification failed for ' + $e.rel)");
        psScript.AppendLine("        }");
        psScript.AppendLine("        $targetFile = Join-Path $dstRoot $e.rel");
        psScript.AppendLine("        $exists = Test-Path -LiteralPath $targetFile");
        psScript.AppendLine("        $e.hadExisting = $exists");
        psScript.AppendLine("        if ($exists) {");
        psScript.AppendLine("            $backupPath = Join-Path $backupDir $e.rel");
        psScript.AppendLine("            Ensure-ParentDir $backupPath $null");
        psScript.AppendLine("            Copy-Item -LiteralPath $targetFile -Destination $backupPath -Force");
        psScript.AppendLine("        }");
        psScript.AppendLine("        $journalEntries.Add([pscustomobject]@{ rel = $e.rel; hadExisting = $exists; expectedLength = $e.expectedLength; expectedSha256 = $e.expectedSha256 })");
        psScript.AppendLine("    }");
        psScript.AppendLine("    Write-JournalFile $journalPath ([pscustomobject]@{ state = 'committing'; entries = $journalEntries })");
        psScript.AppendLine("    # Phase 1: Move existing active files into evictedDir; any locked DLL/EXE aborts cleanly before new files enter");
        psScript.AppendLine("    foreach ($e in $entries) {");
        psScript.AppendLine("        if (-not $e.hadExisting) { continue }");
        psScript.AppendLine("        $targetFile = Join-Path $dstRoot $e.rel");
        psScript.AppendLine("        $evictedPath = Join-Path $evictedDir $e.rel");
        psScript.AppendLine("        Ensure-ParentDir $evictedPath $null");
        psScript.AppendLine("        Move-Item -LiteralPath $targetFile -Destination $evictedPath -Force");
        psScript.AppendLine("        $evictedList.Add($e.rel)");
        psScript.AppendLine("    }");
        psScript.AppendLine("    # Phase 2: Move all verified staged files into active destination");
        psScript.AppendLine("    foreach ($e in $entries) {");
        psScript.AppendLine("        $stagedPath = Join-Path $stageDir $e.rel");
        psScript.AppendLine("        $targetFile = Join-Path $dstRoot $e.rel");
        psScript.AppendLine("        Ensure-ParentDir $targetFile $createdDirs");
        psScript.AppendLine("        Move-Item -LiteralPath $stagedPath -Destination $targetFile -Force");
        psScript.AppendLine("        $placedList.Add($e.rel)");
        psScript.AppendLine("    }");
        psScript.AppendLine("    # Phase 3: Verify complete coherent active set");
        psScript.AppendLine("    foreach ($e in $entries) {");
        psScript.AppendLine("        $targetFile = Join-Path $dstRoot $e.rel");
        psScript.AppendLine("        if (-not (Test-Path -LiteralPath $targetFile)) { throw ('Missing updated file: ' + $e.rel) }");
        psScript.AppendLine("        $item = Get-Item -LiteralPath $targetFile");
        psScript.AppendLine("        $actualHash = Get-Sha256Hex $targetFile");
        psScript.AppendLine("        if ($item.Length -ne $e.expectedLength -or $actualHash -ne $e.expectedSha256) {");
        psScript.AppendLine("            throw ('Post-swap verification failed for ' + $e.rel)");
        psScript.AppendLine("        }");
        psScript.AppendLine("    }");
        psScript.AppendLine("    Write-JournalFile $journalPath ([pscustomobject]@{ state = 'committed'; entries = $journalEntries })");
        psScript.AppendLine("    $swapped = $true");
        psScript.AppendLine("    $exe = Join-Path $dstRoot 'down2u.exe'");
        psScript.AppendLine("    if (-not $SkipLaunch -and (Test-Path -LiteralPath $exe)) {");
        psScript.AppendLine("        $launched = Start-Process -FilePath $exe -WindowStyle Normal -PassThru");
        psScript.AppendLine("        Start-Sleep -Seconds 2");
        psScript.AppendLine("        if ($null -eq $launched) { throw 'Failed to relaunch updated down2u.exe' }");
        psScript.AppendLine("    }");
        psScript.AppendLine("    Remove-Item -LiteralPath $txDir -Recurse -Force -ErrorAction SilentlyContinue");
        psScript.AppendLine("    if (-not [string]::IsNullOrWhiteSpace($Work) -and (Test-Path -LiteralPath $Work)) {");
        psScript.AppendLine("        Remove-Item -LiteralPath $Work -Recurse -Force -ErrorAction SilentlyContinue");
        psScript.AppendLine("    }");
        psScript.AppendLine("    exit 0");
        psScript.AppendLine("} catch {");
        psScript.AppendLine("    $rollbackComplete = $true");
        psScript.AppendLine("    for ($i = $placedList.Count - 1; $i -ge 0; $i--) {");
        psScript.AppendLine("        $rel = $placedList[$i]");
        psScript.AppendLine("        $targetFile = Join-Path $dstRoot $rel");
        psScript.AppendLine("        try { if (Test-Path -LiteralPath $targetFile) { Remove-Item -LiteralPath $targetFile -Force } } catch { $rollbackComplete = $false }");
        psScript.AppendLine("    }");
        psScript.AppendLine("    for ($i = $evictedList.Count - 1; $i -ge 0; $i--) {");
        psScript.AppendLine("        $rel = $evictedList[$i]");
        psScript.AppendLine("        $targetFile = Join-Path $dstRoot $rel");
        psScript.AppendLine("        $evictedPath = Join-Path $evictedDir $rel");
        psScript.AppendLine("        $backupPath = Join-Path $backupDir $rel");
        psScript.AppendLine("        try {");
        psScript.AppendLine("            Ensure-ParentDir $targetFile $null");
        psScript.AppendLine("            if (Test-Path -LiteralPath $evictedPath) { Move-Item -LiteralPath $evictedPath -Destination $targetFile -Force }");
        psScript.AppendLine("            elseif (Test-Path -LiteralPath $backupPath) { Copy-Item -LiteralPath $backupPath -Destination $targetFile -Force }");
        psScript.AppendLine("            else { $rollbackComplete = $false }");
        psScript.AppendLine("        } catch { $rollbackComplete = $false }");
        psScript.AppendLine("    }");
        psScript.AppendLine("    for ($i = $createdDirs.Count - 1; $i -ge 0; $i--) {");
        psScript.AppendLine("        try {");
        psScript.AppendLine("            $d = $createdDirs[$i]");
        psScript.AppendLine("            if ((Test-Path -LiteralPath $d) -and @(Get-ChildItem -LiteralPath $d -Force).Count -eq 0) { Remove-Item -LiteralPath $d -Force }");
        psScript.AppendLine("        } catch { }");
        psScript.AppendLine("    }");
        psScript.AppendLine("    if ($rollbackComplete -and (Test-Path -LiteralPath $txDir)) {");
        psScript.AppendLine("        Remove-Item -LiteralPath $txDir -Recurse -Force -ErrorAction SilentlyContinue");
        psScript.AppendLine("    }");
        psScript.AppendLine("    if (-not [string]::IsNullOrWhiteSpace($Work) -and (Test-Path -LiteralPath $Work)) {");
        psScript.AppendLine("        Remove-Item -LiteralPath $Work -Recurse -Force -ErrorAction SilentlyContinue");
        psScript.AppendLine("    }");
        psScript.AppendLine("    exit 1");
        psScript.AppendLine("}");
        return psScript.ToString();
    }

    /// <summary>
    /// Reconciles any interrupted portable update transactions left in <paramref name="appBaseDirectory"/>
    /// after a crash or power interruption, guaranteeing a coherent complete version while preserving
    /// <c>data\</c> and <c>portable.marker</c>.
    /// </summary>
    public static void ReconcilePendingPortableUpdates(string? appBaseDirectory)
    {
        if (string.IsNullOrWhiteSpace(appBaseDirectory) || !Directory.Exists(appBaseDirectory))
            return;

        string[] txDirs;
        try
        {
            txDirs = Directory.GetDirectories(appBaseDirectory, $"{PortableTransactionDirPrefix}*");
        }
        catch
        {
            return;
        }

        var rootFull = Path.GetFullPath(appBaseDirectory);
        var rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        foreach (var txDir in txDirs)
        {
            try
            {
                var journalPath = Path.Combine(txDir, PortableJournalFileName);
                if (!File.Exists(journalPath))
                {
                    TryDeleteDirectorySafe(txDir);
                    continue;
                }

                using var doc = JsonDocument.Parse(File.ReadAllText(journalPath, Encoding.UTF8));
                var state = doc.RootElement.TryGetProperty("state", out var stateEl)
                    ? stateEl.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(state) ||
                    state.Equals("staging", StringComparison.OrdinalIgnoreCase) ||
                    state.Equals("committed", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectorySafe(txDir);
                    continue;
                }

                if (!state.Equals("committing", StringComparison.OrdinalIgnoreCase))
                    continue;

                var entries = ParsePortableJournalEntries(doc.RootElement);
                if (entries.Count == 0)
                {
                    TryDeleteDirectorySafe(txDir);
                    continue;
                }

                // Check whether all new files are already complete & verified on disk
                var allNewVerified = entries.All(e =>
                {
                    if (!TryResolveContainedPath(rootFull, rootPrefix, e.Rel, out var targetPath))
                        return false;
                    if (!File.Exists(targetPath))
                        return false;
                    var info = new FileInfo(targetPath);
                    if (info.Length != e.ExpectedLength)
                        return false;
                    return string.Equals(
                        DependencyManager.ComputeSha256Hex(targetPath),
                        e.ExpectedSha256,
                        StringComparison.OrdinalIgnoreCase);
                });

                if (allNewVerified)
                {
                    TryDeleteDirectorySafe(txDir);
                    continue;
                }

                // Interrupted mid-swap: roll back every non-user-data file from evicted/backup
                var evictedDir = Path.Combine(txDir, "evicted");
                var backupDir = Path.Combine(txDir, "backup");
                var restoredAll = true;

                foreach (var e in entries)
                {
                    if (IsPreservedPortableUserEntry(e.Rel))
                        continue;

                    if (!TryResolveContainedPath(rootFull, rootPrefix, e.Rel, out var targetPath))
                        continue;

                    try
                    {
                        if (e.HadExisting)
                        {
                            var evictedPath = Path.Combine(evictedDir, e.Rel);
                            var backupPath = Path.Combine(backupDir, e.Rel);
                            var parent = Path.GetDirectoryName(targetPath);
                            if (!string.IsNullOrWhiteSpace(parent))
                                Directory.CreateDirectory(parent);

                            if (File.Exists(evictedPath))
                                File.Move(evictedPath, targetPath, overwrite: true);
                            else if (File.Exists(backupPath))
                                File.Copy(backupPath, targetPath, overwrite: true);
                            else
                                restoredAll = false;
                        }
                        else if (File.Exists(targetPath))
                        {
                            File.Delete(targetPath);
                        }
                    }
                    catch
                    {
                        restoredAll = false;
                    }
                }

                if (restoredAll)
                    TryDeleteDirectorySafe(txDir);
            }
            catch
            {
                // Best-effort startup recovery
            }
        }
    }

    private sealed record PortableJournalEntry(string Rel, bool HadExisting, long ExpectedLength, string ExpectedSha256);

    private static List<PortableJournalEntry> ParsePortableJournalEntries(JsonElement root)
    {
        var list = new List<PortableJournalEntry>();
        if (!root.TryGetProperty("entries", out var entriesEl))
            return list;

        if (entriesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in entriesEl.EnumerateArray())
            {
                if (TryParsePortableEntry(item, out var entry))
                    list.Add(entry);
            }
        }
        else if (entriesEl.ValueKind == JsonValueKind.Object)
        {
            if (TryParsePortableEntry(entriesEl, out var entry))
                list.Add(entry);
        }

        return list;
    }

    private static bool TryParsePortableEntry(JsonElement el, out PortableJournalEntry entry)
    {
        var rel = el.TryGetProperty("rel", out var relEl) ? relEl.GetString() : null;
        var hadExisting = el.TryGetProperty("hadExisting", out var hadEl) && hadEl.ValueKind == JsonValueKind.True;
        var expectedLength = el.TryGetProperty("expectedLength", out var lenEl) && lenEl.TryGetInt64(out var len) ? len : -1;
        var expectedSha256 = el.TryGetProperty("expectedSha256", out var shaEl) ? shaEl.GetString() ?? string.Empty : string.Empty;

        if (string.IsNullOrWhiteSpace(rel) || expectedLength < 0)
        {
            entry = default!;
            return false;
        }

        entry = new PortableJournalEntry(rel, hadExisting, expectedLength, expectedSha256);
        return true;
    }

    private static bool TryResolveContainedPath(string rootFull, string rootPrefix, string relativePath, out string fullPath)
    {
        fullPath = Path.GetFullPath(Path.Combine(rootFull, relativePath));
        return fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPreservedPortableUserEntry(string relativePath)
    {
        var trimmed = relativePath.TrimStart('\\', '/');
        var sepIdx = trimmed.IndexOfAny(['\\', '/']);
        var top = sepIdx >= 0 ? trimmed[..sepIdx] : trimmed;
        return top.Equals("data", StringComparison.OrdinalIgnoreCase) ||
               top.Equals("portable.marker", StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteDirectorySafe(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    public static void CleanupStaleUpdateDirectories()
    {
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "down2u-update");
            if (!Directory.Exists(root))
                return;

            var cutoff = DateTime.UtcNow.AddHours(-12);
            foreach (var dir in Directory.GetDirectories(root))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // Ignore in-use update folder
                }
            }
        }
        catch
        {
            // Non-fatal startup cleanup
        }
    }

    private async Task<string> FetchTextAsync(string url, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ApiTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd($"down2u/{CurrentVersion}");
        using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
    }

    private async Task DownloadFileAsync(string url, string destinationPath, Action<double> onPercent, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd($"down2u/{CurrentVersion}");
        using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headersCts.CancelAfter(ApiTimeout);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headersCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? -1;
        await using var input = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long readTotal = 0;
        while (true)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readCts.CancelAfter(ChunkReadTimeout);
            int read;
            try
            {
                read = await input.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("App update download timed out due to network inactivity.");
            }

            if (read <= 0)
                break;

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            readTotal += read;
            if (total > 0)
                onPercent(Math.Min(100, readTotal * 100.0 / total));
        }
    }
}
