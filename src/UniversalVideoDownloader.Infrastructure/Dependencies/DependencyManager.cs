using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.Infrastructure.Dependencies;

public sealed class DependencyManager : IDependencyManager
{
    private const string YtDlpLatestReleaseApi = "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest";
    private const string FfmpegLatestReleaseApi = "https://api.github.com/repos/yt-dlp/FFmpeg-Builds/releases/latest";
    private const string GalleryDlLatestReleaseApi = "https://codeberg.org/api/v1/repos/mikf/gallery-dl/releases/latest";
    private const string GalleryDlGitHubFallbackApi = "https://api.github.com/repos/mikf/gallery-dl/releases/latest";
    private const long MaxExtractedBinaryBytes = 512L * 1024 * 1024; // 512 MB zip-bomb ceiling
    private const long IntegrityCacheMinBytes = 1024L * 1024; // Only cache hashes for binaries >= 1 MB
    private static readonly TimeSpan MetadataRequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ChunkReadTimeout = TimeSpan.FromSeconds(45);

    private static readonly Regex Sha256HexRegex = new(@"\A[0-9a-fA-F]{64}\z", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, IntegrityCacheEntry> IntegrityCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record IntegrityCacheEntry(
        long BinaryLength,
        long BinaryLastWriteTicks,
        long SidecarLength,
        long SidecarLastWriteTicks,
        bool IsValid);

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
        if (!string.IsNullOrWhiteSpace(custom) && Path.IsPathFullyQualified(custom) && Directory.Exists(custom))
            return custom;

        // Prefer verified managed tools directory if an updated yt-dlp is installed there
        if (HasRecordedIntegrity(Path.Combine(_paths.ManagedToolsDirectory, "yt-dlp.exe")))
            return _paths.ManagedToolsDirectory;

        if (Directory.Exists(_paths.BundledToolsDirectory) &&
            (HasRecordedIntegrity(Path.Combine(_paths.BundledToolsDirectory, "yt-dlp.exe")) ||
             HasRecordedIntegrity(Path.Combine(_paths.BundledToolsDirectory, "ffmpeg.exe"))))
        {
            return _paths.BundledToolsDirectory;
        }

        return _paths.ManagedToolsDirectory;
    }

    public string ResolveToolPath(string exeName)
    {
        if (!exeName.Equals("yt-dlp.exe", StringComparison.OrdinalIgnoreCase) &&
            !exeName.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) &&
            !exeName.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase) &&
            !exeName.Equals("gallery-dl.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Unexpected dependency name.", nameof(exeName));
        }

        if (exeName.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase))
        {
            var pairDir = ResolveFfmpegPairDirectory();
            return pairDir is not null
                ? Path.Combine(pairDir, exeName)
                : Path.Combine(_paths.ManagedToolsDirectory, exeName);
        }

        var candidates = new List<string>();
        var custom = _settings.Current.CustomDependenciesDirectory;
        if (!string.IsNullOrWhiteSpace(custom) && Path.IsPathFullyQualified(custom))
            candidates.Add(Path.Combine(custom, exeName));

        candidates.Add(Path.Combine(_paths.ManagedToolsDirectory, exeName));
        candidates.Add(Path.Combine(_paths.BundledToolsDirectory, exeName));

        foreach (var path in candidates)
        {
            if (HasRecordedIntegrity(path))
                return path;
        }

        return Path.Combine(_paths.ManagedToolsDirectory, exeName);
    }

    public async Task<DependencyStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var ytDlpPath = ResolveToolPath("yt-dlp.exe");
        var ffmpegPath = ResolveToolPath("ffmpeg.exe");
        var ffprobePath = ResolveToolPath("ffprobe.exe");
        var galleryDlPath = ResolveToolPath("gallery-dl.exe");

        var ytIntegrity = HasRecordedIntegrity(ytDlpPath);
        var ffIntegrity = HasRecordedIntegrity(ffmpegPath) && HasRecordedIntegrity(ffprobePath);
        var gdlIntegrity = HasRecordedIntegrity(galleryDlPath);

        var ytVersionTask = ytIntegrity ? QueryYtDlpVersionAsync(ytDlpPath, cancellationToken) : Task.FromResult<string?>(null);
        var ffVersionTask = ffIntegrity ? QueryFfmpegVersionAsync(ffmpegPath, cancellationToken) : Task.FromResult<string?>(null);
        var fpVersionTask = ffIntegrity ? QueryFfmpegVersionAsync(ffprobePath, cancellationToken) : Task.FromResult<string?>(null);
        var gdlVersionTask = gdlIntegrity ? QueryGalleryDlVersionAsync(galleryDlPath, cancellationToken) : Task.FromResult<string?>(null);

        await Task.WhenAll(ytVersionTask, ffVersionTask, fpVersionTask, gdlVersionTask).ConfigureAwait(false);

        return new DependencyStatus(
            YtDlpPath: ytDlpPath,
            YtDlpVersion: ytVersionTask.Result,
            FfmpegPath: ffmpegPath,
            FfmpegVersion: ffVersionTask.Result,
            FfprobePath: ffprobePath,
            FfprobeVersion: fpVersionTask.Result,
            IsYtDlpReady: ytIntegrity && !string.IsNullOrWhiteSpace(ytVersionTask.Result),
            IsFfmpegReady: ffIntegrity &&
                           !string.IsNullOrWhiteSpace(ffVersionTask.Result) &&
                           !string.IsNullOrWhiteSpace(fpVersionTask.Result),
            GalleryDlPath: galleryDlPath,
            GalleryDlVersion: gdlVersionTask.Result,
            IsGalleryDlReady: gdlIntegrity && !string.IsNullOrWhiteSpace(gdlVersionTask.Result));
    }

    public async Task<DependencyStatus> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        string? latestYtTag = null;
        var ytUpdateAvailable = false;
        string? latestGdlTag = null;
        var gdlUpdateAvailable = false;

        try
        {
            using var doc = await FetchReleaseJsonAsync(YtDlpLatestReleaseApi, cancellationToken).ConfigureAwait(false);
            latestYtTag = doc.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
            ytUpdateAvailable = !string.IsNullOrWhiteSpace(latestYtTag) &&
                                !string.Equals(latestYtTag.Trim(), status.YtDlpVersion?.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.Warn("Dependencies", $"yt-dlp update check failed: {ex.Message}");
        }

        if (status.IsGalleryDlReady)
        {
            try
            {
                using var gdlDoc = await FetchReleaseJsonAsync(GalleryDlLatestReleaseApi, cancellationToken).ConfigureAwait(false);
                latestGdlTag = gdlDoc.RootElement.TryGetProperty("tag_name", out var gTagEl) ? gTagEl.GetString() : null;
                var normalizedLatest = latestGdlTag?.Trim().TrimStart('v', 'V');
                var normalizedCurrent = status.GalleryDlVersion?.Trim().TrimStart('v', 'V');
                gdlUpdateAvailable = !string.IsNullOrWhiteSpace(normalizedLatest) &&
                                     !string.Equals(normalizedLatest, normalizedCurrent, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                _logger.Warn("Dependencies", $"gallery-dl update check failed: {ex.Message}");
            }
        }

        return status with
        {
            LatestYtDlpVersion = latestYtTag,
            IsUpdateAvailable = ytUpdateAvailable,
            LatestGalleryDlVersion = latestGdlTag,
            IsGalleryDlUpdateAvailable = gdlUpdateAvailable
        };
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
            if (!forceUpdate && HasRecordedIntegrity(existingPath))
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
            if (string.IsNullOrWhiteSpace(checksumsUrl))
                throw new InvalidOperationException("Official yt-dlp SHA-256 manifest is missing; update refused.");

            ValidateReleaseAssetUrl(binaryUrl, "yt-dlp/yt-dlp");
            ValidateReleaseAssetUrl(checksumsUrl, "yt-dlp/yt-dlp");

            var targetDir = ResolveWritableToolsDirectory();
            Directory.CreateDirectory(targetDir);
            var tempFile = Path.Combine(targetDir, $"yt-dlp.download.{Guid.NewGuid():N}.tmp");

            try
            {
                progress?.Report((15, $"Downloading {assetName}..."));
                await DownloadFileWithProgressAsync(binaryUrl, tempFile, p =>
                    progress?.Report((15 + p * 0.70, $"Downloading yt-dlp ({p:F0}%)...")), cancellationToken).ConfigureAwait(false);

                progress?.Report((88, "Verifying SHA-256 checksum..."));
                var sumsText = await FetchTextAsync(checksumsUrl, cancellationToken).ConfigureAwait(false);
                var verifiedHash = VerifySha256OrThrow(tempFile, assetName, sumsText);

                var finalPath = Path.Combine(targetDir, "yt-dlp.exe");
                progress?.Report((95, "Installing verified yt-dlp..."));
                InstallVerifiedBinary(tempFile, finalPath, verifiedHash);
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
            if (!forceUpdate && HasRecordedIntegrity(existingFfmpeg) && HasRecordedIntegrity(existingFfprobe))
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
            if (string.IsNullOrWhiteSpace(checksumsUrl))
                throw new InvalidOperationException("Official FFmpeg SHA-256 manifest is missing; update refused.");

            ValidateReleaseAssetUrl(zipUrl, "yt-dlp/FFmpeg-Builds");
            ValidateReleaseAssetUrl(checksumsUrl, "yt-dlp/FFmpeg-Builds");

            var targetDir = ResolveWritableToolsDirectory();
            Directory.CreateDirectory(targetDir);
            var tempZip = Path.Combine(targetDir, $"ffmpeg.{Guid.NewGuid():N}.zip");

            try
            {
                progress?.Report((10, $"Downloading {assetName}..."));
                await DownloadFileWithProgressAsync(zipUrl, tempZip, p =>
                    progress?.Report((10 + p * 0.65, $"Downloading FFmpeg ({p:F0}%)...")), cancellationToken).ConfigureAwait(false);

                progress?.Report((78, "Verifying FFmpeg SHA-256 integrity..."));
                var sumsText = await FetchTextAsync(checksumsUrl, cancellationToken).ConfigureAwait(false);
                VerifySha256OrThrow(tempZip, assetName, sumsText);

                progress?.Report((84, "Extracting ffmpeg.exe and ffprobe.exe..."));
                using var archive = ZipFile.OpenRead(tempZip);
                foreach (var binary in new[] { "ffmpeg.exe", "ffprobe.exe" })
                {
                    var matches = archive.Entries
                        .Where(e => e.Name.Equals(binary, StringComparison.OrdinalIgnoreCase) &&
                                    e.FullName.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    if (matches.Count != 1 || matches[0].Length <= 0 || matches[0].Length > MaxExtractedBinaryBytes)
                        throw new InvalidOperationException($"Missing, ambiguous or oversized archive entry: {binary}");

                    var destTmp = Path.Combine(targetDir, $"{binary}.{Guid.NewGuid():N}.tmp");
                    try
                    {
                        ExtractEntryWithLimit(matches[0], destTmp, MaxExtractedBinaryBytes);
                        var binHash = ComputeSha256Hex(destTmp);
                        InstallVerifiedBinary(destTmp, Path.Combine(targetDir, binary), binHash);
                    }
                    finally
                    {
                        if (File.Exists(destTmp))
                        {
                            try { File.Delete(destTmp); } catch { }
                        }
                    }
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

    public async Task<bool> EnsureGalleryDlAsync(
        IProgress<(double Percent, string Message)>? progress = null,
        bool forceUpdate = false,
        CancellationToken cancellationToken = default)
    {
        await _updateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existingPath = ResolveToolPath("gallery-dl.exe");
            if (!forceUpdate && HasRecordedIntegrity(existingPath))
            {
                return true;
            }

            progress?.Report((5, "Checking latest official gallery-dl release..."));
            const string assetName = "gallery-dl.exe";
            string? binaryUrl = null;
            string? checksumsUrl = null;

            foreach (var apiUrl in new[] { GalleryDlLatestReleaseApi, GalleryDlGitHubFallbackApi })
            {
                try
                {
                    using var doc = await FetchReleaseJsonAsync(apiUrl, cancellationToken).ConfigureAwait(false);
                    if (!doc.RootElement.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                        continue;

                    string? foundBin = null;
                    string? foundSums = null;
                    foreach (var asset in assetsEl.EnumerateArray())
                    {
                        var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                        var dl = asset.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() : null;
                        if (name.Equals(assetName, StringComparison.OrdinalIgnoreCase))
                            foundBin = dl;
                        else if (name.Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals("SHA2-256SUMS", StringComparison.OrdinalIgnoreCase))
                            foundSums = dl;
                    }

                    if (!string.IsNullOrWhiteSpace(foundBin) && !string.IsNullOrWhiteSpace(foundSums))
                    {
                        binaryUrl = foundBin;
                        checksumsUrl = foundSums;
                        break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.Warn("Dependencies", $"gallery-dl release query failed ({apiUrl}): {ex.Message}");
                }
            }

            if (string.IsNullOrWhiteSpace(binaryUrl))
                throw new InvalidOperationException($"Official gallery-dl asset '{assetName}' not found.");
            if (string.IsNullOrWhiteSpace(checksumsUrl))
                throw new InvalidOperationException("Official gallery-dl SHA-256 manifest is missing; install refused.");

            ValidateGalleryDlAssetUrl(binaryUrl);
            ValidateGalleryDlAssetUrl(checksumsUrl);

            var targetDir = ResolveWritableToolsDirectory();
            Directory.CreateDirectory(targetDir);
            var tempFile = Path.Combine(targetDir, $"gallery-dl.download.{Guid.NewGuid():N}.tmp");

            try
            {
                progress?.Report((15, $"Downloading {assetName}..."));
                await DownloadFileWithProgressAsync(binaryUrl, tempFile, p =>
                    progress?.Report((15 + p * 0.70, $"Downloading gallery-dl ({p:F0}%)...")), cancellationToken).ConfigureAwait(false);

                progress?.Report((88, "Verifying SHA-256 checksum..."));
                var sumsText = await FetchTextAsync(checksumsUrl, cancellationToken).ConfigureAwait(false);
                var verifiedHash = VerifySha256OrThrow(tempFile, assetName, sumsText);

                var finalPath = Path.Combine(targetDir, "gallery-dl.exe");
                progress?.Report((95, "Installing verified gallery-dl..."));
                InstallVerifiedBinary(tempFile, finalPath, verifiedHash);
                _logger.Info("Dependencies", $"Installed verified gallery-dl at {finalPath}");
                progress?.Report((100, "gallery-dl is ready."));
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
            _logger.Error("Dependencies", "Failed downloading/updating gallery-dl", ex);
            return false;
        }
        finally
        {
            _updateLock.Release();
        }
    }

    public async Task<bool> RemoveGalleryDlAsync(CancellationToken cancellationToken = default)
    {
        await _updateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var removedAny = false;
            var dirs = new List<string> { _paths.ManagedToolsDirectory };
            var custom = _settings.Current.CustomDependenciesDirectory;
            if (!string.IsNullOrWhiteSpace(custom) && Path.IsPathFullyQualified(custom))
                dirs.Add(custom);

            foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var binPath = Path.Combine(dir, "gallery-dl.exe");
                var sidecarPath = binPath + ".sha256";
                if (File.Exists(binPath))
                {
                    File.Delete(binPath);
                    IntegrityCache.TryRemove(Path.GetFullPath(binPath), out _);
                    removedAny = true;
                }
                if (File.Exists(sidecarPath))
                {
                    File.Delete(sidecarPath);
                    removedAny = true;
                }
            }

            if (removedAny)
                _logger.Info("Dependencies", "Removed optional gallery-dl binary.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("Dependencies", "Failed removing gallery-dl", ex);
            return false;
        }
        finally
        {
            _updateLock.Release();
        }
    }

    private string? ResolveFfmpegPairDirectory()
    {
        var dirs = new List<string>();
        var custom = _settings.Current.CustomDependenciesDirectory;
        if (!string.IsNullOrWhiteSpace(custom) && Path.IsPathFullyQualified(custom))
            dirs.Add(custom);

        dirs.Add(_paths.ManagedToolsDirectory);
        dirs.Add(_paths.BundledToolsDirectory);

        foreach (var dir in dirs)
        {
            if (HasRecordedIntegrity(Path.Combine(dir, "ffmpeg.exe")) &&
                HasRecordedIntegrity(Path.Combine(dir, "ffprobe.exe")))
            {
                return dir;
            }
        }

        return null;
    }

    private string ResolveWritableToolsDirectory()
    {
        var custom = _settings.Current.CustomDependenciesDirectory;
        if (!string.IsNullOrWhiteSpace(custom) && Path.IsPathFullyQualified(custom) && Directory.Exists(custom))
            return custom;

        return _paths.ManagedToolsDirectory;
    }

    public static bool HasRecordedIntegrity(string binaryPath)
    {
        if (string.IsNullOrWhiteSpace(binaryPath) || !File.Exists(binaryPath))
            return false;

        var sidecarPath = binaryPath + ".sha256";
        if (!File.Exists(sidecarPath))
            return false;

        try
        {
            var fullPath = Path.GetFullPath(binaryPath);
            var binInfo = new FileInfo(fullPath);
            var sidecarInfo = new FileInfo(sidecarPath);
            if (!binInfo.Exists || !sidecarInfo.Exists || binInfo.Length <= 0)
                return false;

            var canUseCache = binInfo.Length >= IntegrityCacheMinBytes &&
                              binInfo.LastWriteTimeUtc < DateTime.UtcNow.AddSeconds(-2) &&
                              sidecarInfo.LastWriteTimeUtc < DateTime.UtcNow.AddSeconds(-2);

            if (canUseCache &&
                IntegrityCache.TryGetValue(fullPath, out var cached) &&
                cached.BinaryLength == binInfo.Length &&
                cached.BinaryLastWriteTicks == binInfo.LastWriteTimeUtc.Ticks &&
                cached.SidecarLength == sidecarInfo.Length &&
                cached.SidecarLastWriteTicks == sidecarInfo.LastWriteTimeUtc.Ticks)
            {
                return cached.IsValid;
            }

            var recorded = File.ReadAllText(sidecarPath, Encoding.UTF8).Trim();
            if (!Sha256HexRegex.IsMatch(recorded))
            {
                if (canUseCache)
                {
                    IntegrityCache[fullPath] = new IntegrityCacheEntry(
                        binInfo.Length, binInfo.LastWriteTimeUtc.Ticks,
                        sidecarInfo.Length, sidecarInfo.LastWriteTimeUtc.Ticks,
                        false);
                }
                return false;
            }

            var actualHash = ComputeSha256Hex(fullPath);
            var isValid = CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actualHash),
                Encoding.ASCII.GetBytes(recorded.ToLowerInvariant()));

            if (canUseCache)
            {
                IntegrityCache[fullPath] = new IntegrityCacheEntry(
                    binInfo.Length, binInfo.LastWriteTimeUtc.Ticks,
                    sidecarInfo.Length, sidecarInfo.LastWriteTimeUtc.Ticks,
                    isValid);
            }

            return isValid;
        }
        catch
        {
            return false;
        }
    }

    public static bool HasUnverifiedBinariesInDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            return false;

        foreach (var exe in new[] { "yt-dlp.exe", "ffmpeg.exe", "ffprobe.exe", "gallery-dl.exe" })
        {
            var path = Path.Combine(directory, exe);
            if (File.Exists(path) && !HasRecordedIntegrity(path))
                return true;
        }

        return false;
    }

    public static void InstallVerifiedBinary(string tempBinaryPath, string finalBinaryPath, string verifiedSha256Hex)
    {
        if (!Sha256HexRegex.IsMatch(verifiedSha256Hex))
            throw new InvalidOperationException($"Invalid SHA-256 hash recorded for {Path.GetFileName(finalBinaryPath)}.");

        var sidecarPath = finalBinaryPath + ".sha256";
        var sidecarTmp = $"{finalBinaryPath}.sha256.{Guid.NewGuid():N}.tmp";

        File.WriteAllText(sidecarTmp, verifiedSha256Hex.ToLowerInvariant() + Environment.NewLine, Encoding.UTF8);
        try
        {
            File.Move(tempBinaryPath, finalBinaryPath, overwrite: true);
            File.Move(sidecarTmp, sidecarPath, overwrite: true);
            IntegrityCache.TryRemove(Path.GetFullPath(finalBinaryPath), out _);
        }
        finally
        {
            if (File.Exists(sidecarTmp))
            {
                try { File.Delete(sidecarTmp); } catch { }
            }
        }
    }

    public static void ValidateReleaseAssetUrl(string? url, string expectedRepo)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.StartsWith($"/{expectedRepo}/releases/download/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Unexpected dependency download origin.");
        }
    }

    public static void ValidateGalleryDlAssetUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            (!uri.Host.Equals("codeberg.org", StringComparison.OrdinalIgnoreCase) &&
             !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) ||
            !uri.AbsolutePath.StartsWith("/mikf/gallery-dl/releases/download/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Unexpected gallery-dl download origin.");
        }
    }

    public static string ComputeSha256Hex(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static void ExtractEntryWithLimit(ZipArchiveEntry entry, string destinationPath, long maxBytes)
    {
        using var src = entry.Open();
        using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException($"Missing, ambiguous or oversized archive entry: {entry.Name}");
            dst.Write(buffer, 0, read);
        }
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

    private async Task<string?> QueryGalleryDlVersionAsync(string path, CancellationToken cancellationToken)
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
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(MetadataRequestTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("down2u/2.0 (+https://github.com/heart2gabs/down2u)");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
    }

    private async Task<string> FetchTextAsync(string url, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(MetadataRequestTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("down2u/2.0 (+https://github.com/heart2gabs/down2u)");
        using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
    }

    private async Task DownloadFileWithProgressAsync(
        string url,
        string destinationPath,
        Action<double> onPercent,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("down2u/2.0 (+https://github.com/heart2gabs/down2u)");

        using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headersCts.CancelAfter(MetadataRequestTimeout);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headersCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var totalBytes = resp.Content.Headers.ContentLength ?? -1;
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
                throw new TimeoutException("Dependency download timed out due to network inactivity.");
            }

            if (read <= 0)
                break;

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            readTotal += read;
            if (totalBytes > 0)
            {
                onPercent(Math.Min(100, readTotal * 100.0 / totalBytes));
            }
        }
    }

    public static string VerifySha256OrThrow(string filePath, string expectedAssetName, string checksumsManifest)
    {
        var matches = new List<string>();
        foreach (var rawLine in checksumsManifest.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                var filePart = parts[^1].TrimStart('*');
                if (filePart.StartsWith("./", StringComparison.Ordinal))
                    filePart = filePart[2..];

                if (filePart.Equals(expectedAssetName, StringComparison.OrdinalIgnoreCase) ||
                    filePart.EndsWith("/" + expectedAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(parts[0].Trim());
                }
            }
        }

        if (matches.Count != 1 || !Sha256HexRegex.IsMatch(matches[0]))
        {
            throw new InvalidOperationException($"Missing, ambiguous or invalid SHA-256 for {expectedAssetName}.");
        }

        var expectedHash = matches[0];
        var actualHash = ComputeSha256Hex(filePath);
        if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"SHA-256 verification failed for {expectedAssetName}. Expected {expectedHash}, got {actualHash}.");
        }

        return actualHash;
    }
}
