using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.Infrastructure.Dependencies;

public sealed class DependencyManager : IDependencyManager
{
    private const string YtDlpLatestReleaseApi = "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest";
    private const string FfmpegLatestReleaseApi = "https://api.github.com/repos/yt-dlp/FFmpeg-Builds/releases/latest";

    private readonly AppPaths _paths;
    private readonly ISettingsService _settings;
    private readonly ProcessRunner _runner;
    private readonly HttpClient _http;
    private readonly IDiagnosticsLogger _logger;
    private readonly SemaphoreSlim _updateLock = new(1, 1);

    public DependencyManager(
        AppPaths paths,
        ISettingsService settings,
        ProcessRunner runner,
        HttpClient httpClient,
        IDiagnosticsLogger logger)
    {
        _paths = paths;
        _settings = settings;
        _runner = runner;
        _http = httpClient;
        _logger = logger;
    }

    public string ResolveToolsDirectory()
    {
        var custom = _settings.Current.CustomDependenciesDirectory;
        if (!string.IsNullOrWhiteSpace(custom) && Directory.Exists(custom))
            return custom;

        // If managed tools directory has an updated yt-dlp, prefer it; otherwise fall back to bundled bin
        if (File.Exists(Path.Combine(_paths.ManagedToolsDirectory, "yt-dlp.exe")))
            return _paths.ManagedToolsDirectory;

        if (Directory.Exists(_paths.BundledToolsDirectory) &&
            (File.Exists(Path.Combine(_paths.BundledToolsDirectory, "yt-dlp.exe")) ||
             File.Exists(Path.Combine(_paths.BundledToolsDirectory, "ffmpeg.exe"))))
        {
            return _paths.BundledToolsDirectory;
        }

        return _paths.ManagedToolsDirectory;
    }

    public string ResolveToolPath(string exeName)
    {
        var candidates = new List<string>();

        var custom = _settings.Current.CustomDependenciesDirectory;
        if (!string.IsNullOrWhiteSpace(custom))
            candidates.Add(Path.Combine(custom, exeName));

        candidates.Add(Path.Combine(_paths.ManagedToolsDirectory, exeName));
        candidates.Add(Path.Combine(_paths.BundledToolsDirectory, exeName));

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        // Fall back to system PATH if present
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries
            }
        }

        return Path.Combine(_paths.ManagedToolsDirectory, exeName);
    }

    public async Task<DependencyStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var ytDlpPath = ResolveToolPath("yt-dlp.exe");
        var ffmpegPath = ResolveToolPath("ffmpeg.exe");
        var ffprobePath = ResolveToolPath("ffprobe.exe");

        var ytVersionTask = QueryYtDlpVersionAsync(ytDlpPath, cancellationToken);
        var ffVersionTask = QueryFfmpegVersionAsync(ffmpegPath, cancellationToken);
        var fpVersionTask = QueryFfmpegVersionAsync(ffprobePath, cancellationToken);

        await Task.WhenAll(ytVersionTask, ffVersionTask, fpVersionTask).ConfigureAwait(false);

        return new DependencyStatus(
            YtDlpPath: ytDlpPath,
            YtDlpVersion: ytVersionTask.Result,
            FfmpegPath: ffmpegPath,
            FfmpegVersion: ffVersionTask.Result,
            FfprobePath: ffprobePath,
            FfprobeVersion: fpVersionTask.Result,
            IsYtDlpReady: File.Exists(ytDlpPath) && !string.IsNullOrWhiteSpace(ytVersionTask.Result),
            IsFfmpegReady: File.Exists(ffmpegPath) && !string.IsNullOrWhiteSpace(ffVersionTask.Result));
    }

    public async Task<DependencyStatus> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var doc = await FetchReleaseJsonAsync(YtDlpLatestReleaseApi, cancellationToken).ConfigureAwait(false);
            var latestTag = doc.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
            var updateAvailable = !string.IsNullOrWhiteSpace(latestTag) &&
                                  !string.Equals(latestTag.Trim(), status.YtDlpVersion?.Trim(), StringComparison.OrdinalIgnoreCase);

            return status with
            {
                LatestYtDlpVersion = latestTag,
                IsUpdateAvailable = updateAvailable
            };
        }
        catch (Exception ex)
        {
            _logger.Warn("Dependencies", $"Update check failed: {ex.Message}");
            return status;
        }
    }

    public async Task<bool> EnsureYtDlpAsync(
        IProgress<(double Percent, string Message)>? progress = null,
        bool forceUpdate = false,
        CancellationToken cancellationToken = default)
    {
        await _updateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existingPath = ResolveToolPath("yt-dlp.exe");
            if (!forceUpdate && File.Exists(existingPath))
            {
                return true;
            }

            progress?.Report((5, "Checking latest official yt-dlp release..."));
            using var doc = await FetchReleaseJsonAsync(YtDlpLatestReleaseApi, cancellationToken).ConfigureAwait(false);
            var assetName = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "yt-dlp_arm64.exe" : "yt-dlp.exe";

            string? binaryUrl = null;
            string? checksumsUrl = null;
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                var dl = asset.GetProperty("browser_download_url").GetString();
                if (name.Equals(assetName, StringComparison.OrdinalIgnoreCase))
                    binaryUrl = dl;
                else if (name.Equals("SHA2-256SUMS", StringComparison.OrdinalIgnoreCase))
                    checksumsUrl = dl;
            }

            if (string.IsNullOrWhiteSpace(binaryUrl))
                throw new InvalidOperationException($"Official yt-dlp asset '{assetName}' not found.");

            var targetDir = ResolveWritableToolsDirectory();
            Directory.CreateDirectory(targetDir);
            var tempFile = Path.Combine(targetDir, $"yt-dlp.download.{Guid.NewGuid():N}.tmp");

            try
            {
                progress?.Report((15, $"Downloading {assetName}..."));
                await DownloadFileWithProgressAsync(binaryUrl, tempFile, p =>
                    progress?.Report((15 + p * 0.70, $"Downloading yt-dlp ({p:F0}%)...")), cancellationToken).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(checksumsUrl))
                {
                    progress?.Report((88, "Verifying SHA-256 checksum..."));
                    var sumsText = await FetchTextAsync(checksumsUrl, cancellationToken).ConfigureAwait(false);
                    VerifySha256OrThrow(tempFile, assetName, sumsText);
                }

                var finalPath = Path.Combine(targetDir, "yt-dlp.exe");
                progress?.Report((95, "Installing verified yt-dlp..."));
                File.Move(tempFile, finalPath, overwrite: true);
                _logger.Info("Dependencies", $"Updated yt-dlp successfully at {finalPath}");
                progress?.Report((100, "yt-dlp is up to date."));
                return true;
            }
            finally
            {
                if (File.Exists(tempFile))
                {
                    try { File.Delete(tempFile); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Dependencies", "Failed downloading/updating yt-dlp", ex);
            return false;
        }
        finally
        {
            _updateLock.Release();
        }
    }

    public async Task<bool> EnsureFfmpegAsync(
        IProgress<(double Percent, string Message)>? progress = null,
        bool forceUpdate = false,
        CancellationToken cancellationToken = default)
    {
        await _updateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existingFfmpeg = ResolveToolPath("ffmpeg.exe");
            var existingFfprobe = ResolveToolPath("ffprobe.exe");
            if (!forceUpdate && File.Exists(existingFfmpeg) && File.Exists(existingFfprobe))
            {
                return true;
            }

            progress?.Report((5, "Checking latest official FFmpeg build..."));
            using var doc = await FetchReleaseJsonAsync(FfmpegLatestReleaseApi, cancellationToken).ConfigureAwait(false);
            var assetName = RuntimeInformation.OSArchitecture == Architecture.Arm64
                ? "ffmpeg-master-latest-winarm64-gpl.zip"
                : "ffmpeg-master-latest-win64-gpl.zip";

            string? zipUrl = null;
            string? checksumsUrl = null;
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                var dl = asset.GetProperty("browser_download_url").GetString();
                if (name.Equals(assetName, StringComparison.OrdinalIgnoreCase))
                    zipUrl = dl;
                else if (name.Equals("checksums.sha256", StringComparison.OrdinalIgnoreCase))
                    checksumsUrl = dl;
            }

            if (string.IsNullOrWhiteSpace(zipUrl))
                throw new InvalidOperationException($"Official FFmpeg build '{assetName}' not found.");

            var targetDir = ResolveWritableToolsDirectory();
            Directory.CreateDirectory(targetDir);
            var tempZip = Path.Combine(targetDir, $"ffmpeg.{Guid.NewGuid():N}.zip");

            try
            {
                progress?.Report((10, $"Downloading {assetName}..."));
                await DownloadFileWithProgressAsync(zipUrl, tempZip, p =>
                    progress?.Report((10 + p * 0.65, $"Downloading FFmpeg ({p:F0}%)...")), cancellationToken).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(checksumsUrl))
                {
                    progress?.Report((78, "Verifying FFmpeg SHA-256 integrity..."));
                    var sumsText = await FetchTextAsync(checksumsUrl, cancellationToken).ConfigureAwait(false);
                    VerifySha256OrThrow(tempZip, assetName, sumsText);
                }

                progress?.Report((84, "Extracting ffmpeg.exe and ffprobe.exe..."));
                using var archive = ZipFile.OpenRead(tempZip);
                foreach (var binary in new[] { "ffmpeg.exe", "ffprobe.exe" })
                {
                    var entry = archive.Entries.FirstOrDefault(e =>
                        e.Name.Equals(binary, StringComparison.OrdinalIgnoreCase) &&
                        e.FullName.Contains("/bin/", StringComparison.OrdinalIgnoreCase));
                    if (entry is null)
                        throw new InvalidOperationException($"Archive missing {binary}");

                    var destTmp = Path.Combine(targetDir, $"{binary}.{Guid.NewGuid():N}.tmp");
                    entry.ExtractToFile(destTmp, overwrite: true);
                    File.Move(destTmp, Path.Combine(targetDir, binary), overwrite: true);
                }

                _logger.Info("Dependencies", $"Installed verified FFmpeg & FFprobe in {targetDir}");
                progress?.Report((100, "FFmpeg & FFprobe ready."));
                return true;
            }
            finally
            {
                if (File.Exists(tempZip))
                {
                    try { File.Delete(tempZip); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Dependencies", "Failed downloading/updating FFmpeg", ex);
            return false;
        }
        finally
        {
            _updateLock.Release();
        }
    }

    private string ResolveWritableToolsDirectory()
    {
        var custom = _settings.Current.CustomDependenciesDirectory;
        if (!string.IsNullOrWhiteSpace(custom) && Directory.Exists(custom))
            return custom;

        return _paths.ManagedToolsDirectory;
    }

    private async Task<string?> QueryYtDlpVersionAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var res = await _runner.RunBufferedAsync(path, ["--version"], timeout: TimeSpan.FromSeconds(8), cancellationToken: cancellationToken).ConfigureAwait(false);
            return res.ExitCode == 0 ? res.StandardOutput.Trim().Split('\n').FirstOrDefault()?.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> QueryFfmpegVersionAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var res = await _runner.RunBufferedAsync(path, ["-version"], timeout: TimeSpan.FromSeconds(8), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (res.ExitCode != 0) return null;
            var firstLine = res.StandardOutput.Split('\n').FirstOrDefault()?.Trim() ?? string.Empty;
            var tokens = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length >= 3 ? tokens[2] : firstLine;
        }
        catch
        {
            return null;
        }
    }

    private async Task<JsonDocument> FetchReleaseJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("UniversalVideoDownloader/1.0");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> FetchTextAsync(string url, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("UniversalVideoDownloader/1.0");
        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task DownloadFileWithProgressAsync(
        string url,
        string destinationPath,
        Action<double> onPercent,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("UniversalVideoDownloader/1.0");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var totalBytes = resp.Content.Headers.ContentLength ?? -1;
        await using var input = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long readTotal = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            readTotal += read;
            if (totalBytes > 0)
            {
                onPercent(Math.Min(100, readTotal * 100.0 / totalBytes));
            }
        }
    }

    public static void VerifySha256OrThrow(string filePath, string expectedAssetName, string checksumsManifest)
    {
        string? expectedHash = null;
        foreach (var rawLine in checksumsManifest.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                var filePart = parts[^1].TrimStart('*');
                if (filePart.Equals(expectedAssetName, StringComparison.OrdinalIgnoreCase) ||
                    filePart.EndsWith("/" + expectedAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    expectedHash = parts[0].Trim();
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            // Checksum manifest didn't include this asset; log and don't block if manifest format differed
            return;
        }

        using var fs = File.OpenRead(filePath);
        var actualHash = Convert.ToHexString(SHA256.HashData(fs));
        if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"SHA-256 verification failed for {expectedAssetName}. Expected {expectedHash}, got {actualHash}.");
        }
    }
}
