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

        string? setupName = null, setupUrl = null;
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
                    setupName = name;
                    setupUrl = url;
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

        // Select installer for installed mode (x64), or portable zip ONLY for portable mode / ARM64 (P2-19)
        var usePortable = isPortable || arch == Architecture.Arm64;
        var chosenName = usePortable ? portableName : setupName;
        var chosenUrl = usePortable ? portableUrl : setupUrl;

        var isNewer = IsNewerVersion(currentVersion, latestVersion) &&
                      !string.IsNullOrWhiteSpace(chosenUrl) &&
                      !string.IsNullOrWhiteSpace(checksumsUrl);

        return new AppUpdateInfo(
            CurrentVersion: NormalizeVersionString(currentVersion),
            LatestVersion: latestVersion,
            IsUpdateAvailable: isNewer,
            ReleaseNotes: FormatBriefReleaseNotes(body),
            ReleaseHtmlUrl: htmlUrl,
            AssetName: chosenName,
            AssetDownloadUrl: chosenUrl,
            ChecksumsDownloadUrl: checksumsUrl,
            IsPortableInstall: usePortable);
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
            else if (payloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report((92, "Extracting verified portable package..."));
                var extractDir = Path.Combine(workDir, "extracted");
                ZipFile.ExtractToDirectory(payloadPath, extractDir, overwriteFiles: true);

                // Handle either flat zip root or single nested root directory
                var sourceRoot = extractDir;
                if (!File.Exists(Path.Combine(sourceRoot, "down2u.exe")))
                {
                    var subDirs = Directory.GetDirectories(extractDir);
                    if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "down2u.exe")))
                        sourceRoot = subDirs[0];
                }

                if (!File.Exists(Path.Combine(sourceRoot, "down2u.exe")))
                    throw new InvalidOperationException("Portable update archive does not contain down2u.exe.");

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

                Process.Start(psi);
                _logger.Info("AppUpdate", $"Scheduled verified portable update to v{update.LatestVersion}.");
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
    /// Builds a Windows PowerShell 5.1-safe portable update script that copies files by relative path
    /// (avoiding Copy-Item directory nesting like bin\bin and extension\extension) and verifies process exit (P1-04).
    /// </summary>
    public static string BuildPortableUpdateScript()
    {
        var psScript = new StringBuilder();
        psScript.AppendLine("param([int]$OldPid, [string]$Src, [string]$Dst, [string]$Work)");
        psScript.AppendLine("$ErrorActionPreference = 'Stop'");
        psScript.AppendLine("$exited = $false");
        psScript.AppendLine("for ($i = 0; $i -lt 120; $i++) {");
        psScript.AppendLine("    if (-not (Get-Process -Id $OldPid -ErrorAction SilentlyContinue)) { $exited = $true; break }");
        psScript.AppendLine("    Start-Sleep -Milliseconds 250");
        psScript.AppendLine("}");
        psScript.AppendLine("if (-not $exited) { exit 1 }");
        psScript.AppendLine("$srcRoot = (Resolve-Path -LiteralPath $Src).Path.TrimEnd('\\', '/')");
        psScript.AppendLine("$dstRoot = (Resolve-Path -LiteralPath $Dst).Path.TrimEnd('\\', '/')");
        psScript.AppendLine("Get-ChildItem -LiteralPath $srcRoot -Recurse -File -Force | ForEach-Object {");
        psScript.AppendLine("    $rel = $_.FullName.Substring($srcRoot.Length).TrimStart('\\', '/')");
        psScript.AppendLine("    $topSegment = ($rel -split '[\\\\/]')[0]");
        psScript.AppendLine("    if ($topSegment -ieq 'data' -or $topSegment -ieq 'portable.marker') { return }");
        psScript.AppendLine("    $targetFile = Join-Path $dstRoot $rel");
        psScript.AppendLine("    $targetParent = Split-Path -Path $targetFile -Parent");
        psScript.AppendLine("    if (-not (Test-Path -LiteralPath $targetParent)) { New-Item -ItemType Directory -Path $targetParent -Force | Out-Null }");
        psScript.AppendLine("    Copy-Item -LiteralPath $_.FullName -Destination $targetFile -Force");
        psScript.AppendLine("}");
        psScript.AppendLine("$exe = Join-Path $dstRoot 'down2u.exe'");
        psScript.AppendLine("if (Test-Path -LiteralPath $exe) { Start-Process -FilePath $exe -WindowStyle Normal }");
        psScript.AppendLine("Start-Sleep -Seconds 2");
        psScript.AppendLine("Remove-Item -LiteralPath $Work -Recurse -Force -ErrorAction SilentlyContinue");
        return psScript.ToString();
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
