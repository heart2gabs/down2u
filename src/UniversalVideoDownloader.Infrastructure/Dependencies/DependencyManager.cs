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
    private const string TransactionDirPrefix = ".d2u_dep_tx_";
    private const string TransactionJournalFileName = "tx.json";
    private static readonly TimeSpan MetadataRequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ChunkReadTimeout = TimeSpan.FromSeconds(45);

    private static readonly Regex Sha256HexRegex = new(@"\A[0-9a-fA-F]{64}\z", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, IntegrityCacheEntry> IntegrityCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> ActiveTransactionDirectories = new(StringComparer.OrdinalIgnoreCase);

    private sealed record IntegrityCacheEntry(
        long BinaryLength,
        long BinaryLastWriteTicks,
        long SidecarLength,
        long SidecarLastWriteTicks,
        bool IsValid);

    private sealed class DependencyTransactionJournal
    {
        public string State { get; set; } = "preparing";
        public List<DependencyTransactionEntry> Entries { get; set; } = new();
    }

    private sealed class DependencyTransactionEntry
    {
        public string FileName { get; set; } = string.Empty;
        public string FinalBinaryPath { get; set; } = string.Empty;
        public string FinalSidecarPath { get; set; } = string.Empty;
        public string BackupBinaryPath { get; set; } = string.Empty;
        public string BackupSidecarPath { get; set; } = string.Empty;
        public string EvictedBinaryPath { get; set; } = string.Empty;
        public string EvictedSidecarPath { get; set; } = string.Empty;
        public bool HadExistingBinary { get; set; }
        public bool HadExistingSidecar { get; set; }
        public string ExpectedNewSha256 { get; set; } = string.Empty;
    }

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

    /// <summary>
    /// Returns the target installation path for a managed tool binary without implying execution readiness.
    /// Consumers that intend to execute a binary MUST call <see cref="TryResolveVerifiedTool"/> or
    /// <see cref="TryResolveVerifiedFfmpegPair"/>.
    /// </summary>
    public string ResolveInstallPath(string exeName)
    {
        ValidateAllowedToolName(exeName);
        return Path.Combine(ResolveWritableToolsDirectory(), exeName);
    }

    /// <summary>
    /// Resolves a tool path ONLY if it passes recorded SHA-256 integrity verification (and for
    /// <c>ffmpeg.exe</c>/<c>ffprobe.exe</c>, ONLY if both binaries in the pair are co-located and verified).
    /// Returns <see langword="false"/> and an empty path when no verified installation exists.
    /// </summary>
    public bool TryResolveVerifiedTool(string exeName, out string verifiedPath)
    {
        ValidateAllowedToolName(exeName);
        verifiedPath = string.Empty;

        if (exeName.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (TryResolveVerifiedFfmpegPair(out var ffmpegPath, out var ffprobePath, out _))
            {
                verifiedPath = exeName.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase)
                    ? ffmpegPath
                    : ffprobePath;
                return true;
            }
            return false;
        }

        foreach (var dir in EnumerateCandidateToolDirectories())
        {
            var candidate = Path.Combine(dir, exeName);
            if (HasRecordedIntegrity(candidate))
            {
                verifiedPath = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves co-located <c>ffmpeg.exe</c> and <c>ffprobe.exe</c> ONLY when BOTH files exist
    /// in the same directory and pass recorded SHA-256 integrity verification.
    /// </summary>
    public bool TryResolveVerifiedFfmpegPair(
        out string ffmpegPath,
        out string ffprobePath,
        out string ffmpegDirectory)
    {
        var pairDir = ResolveFfmpegPairDirectory();
        if (!string.IsNullOrWhiteSpace(pairDir))
        {
            ffmpegDirectory = pairDir;
            ffmpegPath = Path.Combine(pairDir, "ffmpeg.exe");
            ffprobePath = Path.Combine(pairDir, "ffprobe.exe");
            return true;
        }

        ffmpegDirectory = string.Empty;
        ffmpegPath = string.Empty;
        ffprobePath = string.Empty;
        return false;
    }

    /// <summary>
    /// Execution-safe resolver that returns ONLY a verified executable path, or <see cref="string.Empty"/>
    /// when no verified binary exists (never returning an unverified file path on disk).
    /// </summary>
    public string ResolveToolPath(string exeName) =>
        TryResolveVerifiedTool(exeName, out var verifiedPath) ? verifiedPath : string.Empty;

    private static void ValidateAllowedToolName(string exeName)
    {
        if (!exeName.Equals("yt-dlp.exe", StringComparison.OrdinalIgnoreCase) &&
            !exeName.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) &&
            !exeName.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase) &&
            !exeName.Equals("gallery-dl.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Unexpected dependency name.", nameof(exeName));
        }
    }

    private IEnumerable<string> EnumerateCandidateToolDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var custom = _settings.Current.CustomDependenciesDirectory;
        if (!string.IsNullOrWhiteSpace(custom) && Path.IsPathFullyQualified(custom) && seen.Add(custom))
        {
            ReconcileInterruptedTransactions(custom);
            yield return custom;
        }

        if (seen.Add(_paths.ManagedToolsDirectory))
        {
            ReconcileInterruptedTransactions(_paths.ManagedToolsDirectory);
            yield return _paths.ManagedToolsDirectory;
        }

        if (seen.Add(_paths.BundledToolsDirectory))
        {
            ReconcileInterruptedTransactions(_paths.BundledToolsDirectory);
            yield return _paths.BundledToolsDirectory;
        }
    }

    public async Task<DependencyStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var ytIntegrity = TryResolveVerifiedTool("yt-dlp.exe", out var ytDlpPath);
        var ffIntegrity = TryResolveVerifiedFfmpegPair(out var ffmpegPath, out var ffprobePath, out _);
        var gdlIntegrity = TryResolveVerifiedTool("gallery-dl.exe", out var galleryDlPath);

        var ytVersionTask = ytIntegrity ? QueryYtDlpVersionAsync(ytDlpPath, cancellationToken) : Task.FromResult<string?>(null);
        var ffVersionTask = ffIntegrity ? QueryFfmpegVersionAsync(ffmpegPath, cancellationToken) : Task.FromResult<string?>(null);
        var fpVersionTask = ffIntegrity ? QueryFfmpegVersionAsync(ffprobePath, cancellationToken) : Task.FromResult<string?>(null);
        var gdlVersionTask = gdlIntegrity ? QueryGalleryDlVersionAsync(galleryDlPath, cancellationToken) : Task.FromResult<string?>(null);

        await Task.WhenAll(ytVersionTask, ffVersionTask, fpVersionTask, gdlVersionTask).ConfigureAwait(false);

        return new DependencyStatus(
            YtDlpPath: ytIntegrity ? ytDlpPath : string.Empty,
            YtDlpVersion: ytVersionTask.Result,
            FfmpegPath: ffIntegrity ? ffmpegPath : string.Empty,
            FfmpegVersion: ffVersionTask.Result,
            FfprobePath: ffIntegrity ? ffprobePath : string.Empty,
            FfprobeVersion: fpVersionTask.Result,
            IsYtDlpReady: ytIntegrity && !string.IsNullOrWhiteSpace(ytVersionTask.Result),
            IsFfmpegReady: ffIntegrity &&
                           !string.IsNullOrWhiteSpace(ffVersionTask.Result) &&
                           !string.IsNullOrWhiteSpace(fpVersionTask.Result),
            GalleryDlPath: gdlIntegrity ? galleryDlPath : string.Empty,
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
            if (!forceUpdate && TryResolveVerifiedTool("yt-dlp.exe", out _))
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
            if (!forceUpdate && TryResolveVerifiedFfmpegPair(out _, out _, out _))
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
                var stagedTempFiles = new List<string>(2);
                var stagedInstallItems = new List<(string TempBinaryPath, string FinalBinaryPath, string VerifiedSha256Hex)>(2);
                try
                {
                    foreach (var binary in new[] { "ffmpeg.exe", "ffprobe.exe" })
                    {
                        var matches = archive.Entries
                            .Where(e => e.Name.Equals(binary, StringComparison.OrdinalIgnoreCase) &&
                                        e.FullName.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        if (matches.Count != 1 || matches[0].Length <= 0 || matches[0].Length > MaxExtractedBinaryBytes)
                            throw new InvalidOperationException($"Missing, ambiguous or oversized archive entry: {binary}");

                        var destTmp = Path.Combine(targetDir, $"{binary}.{Guid.NewGuid():N}.tmp");
                        stagedTempFiles.Add(destTmp);
                        ExtractEntryWithLimit(matches[0], destTmp, MaxExtractedBinaryBytes);
                        var binHash = ComputeSha256Hex(destTmp);
                        stagedInstallItems.Add((destTmp, Path.Combine(targetDir, binary), binHash));
                    }

                    progress?.Report((94, "Installing verified FFmpeg & FFprobe..."));
                    InstallVerifiedBinarySet(stagedInstallItems);
                }
                finally
                {
                    foreach (var destTmp in stagedTempFiles)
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
            if (!forceUpdate && TryResolveVerifiedTool("gallery-dl.exe", out _))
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
        foreach (var dir in EnumerateCandidateToolDirectories())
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

    public static void InstallVerifiedBinary(string tempBinaryPath, string finalBinaryPath, string verifiedSha256Hex) =>
        InstallVerifiedBinarySet([(tempBinaryPath, finalBinaryPath, verifiedSha256Hex)]);

    /// <summary>
    /// Atomically installs one or more verified binaries and their <c>.sha256</c> manifests as a
    /// single reversible transaction. If any file in the set is locked or fails during replacement,
    /// all previously active binaries and manifests are rolled back intact.
    /// </summary>
    public static void InstallVerifiedBinarySet(
        IReadOnlyList<(string TempBinaryPath, string FinalBinaryPath, string VerifiedSha256Hex)> items) =>
        InstallVerifiedBinarySetInternal(items, onPhaseHook: null);

    internal static void InstallVerifiedBinarySetInternal(
        IReadOnlyList<(string TempBinaryPath, string FinalBinaryPath, string VerifiedSha256Hex)> items,
        Action<string>? onPhaseHook)
    {
        if (items is null || items.Count == 0)
            throw new ArgumentException("At least one binary must be supplied.", nameof(items));

        var normalized = new List<(string TempBinaryPath, string FinalBinaryPath, string FinalSidecarPath, string NormalizedHash, string FileName)>(items.Count);
        string? targetDir = null;
        var seenFinalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (tempBinaryPath, finalBinaryPath, verifiedSha256Hex) in items)
        {
            if (string.IsNullOrWhiteSpace(tempBinaryPath) || !File.Exists(tempBinaryPath))
                throw new FileNotFoundException("Staged binary not found.", tempBinaryPath);
            if (string.IsNullOrWhiteSpace(finalBinaryPath))
                throw new ArgumentException("Final binary path is required.", nameof(items));
            if (string.IsNullOrWhiteSpace(verifiedSha256Hex) || !Sha256HexRegex.IsMatch(verifiedSha256Hex))
                throw new InvalidOperationException($"Invalid SHA-256 hash recorded for {Path.GetFileName(finalBinaryPath)}.");

            var fullTemp = Path.GetFullPath(tempBinaryPath);
            var fullFinal = Path.GetFullPath(finalBinaryPath);
            var dir = Path.GetDirectoryName(fullFinal)
                ?? throw new InvalidOperationException("Target binary directory could not be resolved.");

            if (targetDir is null)
                targetDir = dir;
            else if (!string.Equals(targetDir, dir, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("All binaries in a transaction must target the same directory.");

            if (!seenFinalPaths.Add(fullFinal))
                throw new InvalidOperationException($"Duplicate target binary in transaction: {Path.GetFileName(fullFinal)}.");

            var expectedHash = verifiedSha256Hex.ToLowerInvariant();
            var actualHash = ComputeSha256Hex(fullTemp);
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(actualHash),
                    Encoding.ASCII.GetBytes(expectedHash)))
            {
                throw new InvalidOperationException($"Staged binary checksum mismatch for {Path.GetFileName(fullFinal)}.");
            }

            normalized.Add((fullTemp, fullFinal, fullFinal + ".sha256", expectedHash, Path.GetFileName(fullFinal)));
        }

        Directory.CreateDirectory(targetDir!);
        ReconcileInterruptedTransactions(targetDir!);

        var txDir = Path.Combine(targetDir!, $"{TransactionDirPrefix}{Guid.NewGuid():N}");
        var backupDir = Path.Combine(txDir, "backup");
        var evictedDir = Path.Combine(txDir, "evicted");
        var stageDir = Path.Combine(txDir, "stage");
        var journalPath = Path.Combine(txDir, TransactionJournalFileName);

        ActiveTransactionDirectories[txDir] = 0;

        var evictedMappings = new List<(string ActivePath, string EvictedPath)>();
        var placedBinaries = new List<(string FinalBinaryPath, string SourceTempPath)>();
        var placedSidecars = new List<string>();
        var committed = false;

        try
        {
            Directory.CreateDirectory(backupDir);
            Directory.CreateDirectory(evictedDir);
            Directory.CreateDirectory(stageDir);

            var journal = new DependencyTransactionJournal { State = "preparing" };
            var stagedSidecars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < normalized.Count; i++)
            {
                var item = normalized[i];
                var prefix = $"{i:D2}_{item.FileName}";
                var backupBin = Path.Combine(backupDir, prefix);
                var backupSidecar = Path.Combine(backupDir, prefix + ".sha256");
                var evictedBin = Path.Combine(evictedDir, prefix);
                var evictedSidecar = Path.Combine(evictedDir, prefix + ".sha256");
                var stagedSidecar = Path.Combine(stageDir, prefix + ".sha256");

                File.WriteAllText(stagedSidecar, item.NormalizedHash + Environment.NewLine, Encoding.UTF8);
                stagedSidecars[item.FinalBinaryPath] = stagedSidecar;

                var hadExistingBin = File.Exists(item.FinalBinaryPath);
                var hadExistingSidecar = File.Exists(item.FinalSidecarPath);

                if (hadExistingBin)
                    File.Copy(item.FinalBinaryPath, backupBin, overwrite: true);
                if (hadExistingSidecar)
                    File.Copy(item.FinalSidecarPath, backupSidecar, overwrite: true);

                journal.Entries.Add(new DependencyTransactionEntry
                {
                    FileName = item.FileName,
                    FinalBinaryPath = item.FinalBinaryPath,
                    FinalSidecarPath = item.FinalSidecarPath,
                    BackupBinaryPath = backupBin,
                    BackupSidecarPath = backupSidecar,
                    EvictedBinaryPath = evictedBin,
                    EvictedSidecarPath = evictedSidecar,
                    HadExistingBinary = hadExistingBin,
                    HadExistingSidecar = hadExistingSidecar,
                    ExpectedNewSha256 = item.NormalizedHash
                });
            }

            WriteTransactionJournal(journalPath, journal);
            journal.State = "committing";
            WriteTransactionJournal(journalPath, journal);
            onPhaseHook?.Invoke("after_journal_committing");

            // Phase 1: Evict ALL existing active sidecars and binaries before moving any new files in.
            // Any lock on either a binary or its .sha256 manifest fails here cleanly and rolls back
            // everything already moved out without leaving mixed binaries/manifests.
            foreach (var entry in journal.Entries)
            {
                if (File.Exists(entry.FinalSidecarPath))
                {
                    File.Move(entry.FinalSidecarPath, entry.EvictedSidecarPath, overwrite: true);
                    evictedMappings.Add((entry.FinalSidecarPath, entry.EvictedSidecarPath));
                }

                if (File.Exists(entry.FinalBinaryPath))
                {
                    File.Move(entry.FinalBinaryPath, entry.EvictedBinaryPath, overwrite: true);
                    evictedMappings.Add((entry.FinalBinaryPath, entry.EvictedBinaryPath));
                }
            }

            onPhaseHook?.Invoke("after_evict");

            // Phase 2: Move all new binaries and their matching manifests into place.
            for (var i = 0; i < normalized.Count; i++)
            {
                var item = normalized[i];
                File.Move(item.TempBinaryPath, item.FinalBinaryPath, overwrite: true);
                placedBinaries.Add((item.FinalBinaryPath, item.TempBinaryPath));
                onPhaseHook?.Invoke($"after_place_binary:{item.FileName}");

                File.Move(stagedSidecars[item.FinalBinaryPath], item.FinalSidecarPath, overwrite: true);
                placedSidecars.Add(item.FinalSidecarPath);
                IntegrityCache.TryRemove(item.FinalBinaryPath, out _);
                onPhaseHook?.Invoke($"after_place_sidecar:{item.FileName}");
            }

            // Phase 3: Confirm every installed binary passes recorded integrity verification.
            foreach (var item in normalized)
            {
                IntegrityCache.TryRemove(item.FinalBinaryPath, out _);
                if (!HasRecordedIntegrity(item.FinalBinaryPath))
                    throw new InvalidOperationException($"Post-install integrity verification failed for {item.FileName}.");
            }

            journal.State = "committed";
            WriteTransactionJournal(journalPath, journal);
            committed = true;
        }
        catch
        {
            // Reverse every placed file first so active paths are free for restoration.
            for (var i = placedSidecars.Count - 1; i >= 0; i--)
            {
                var sidecar = placedSidecars[i];
                try
                {
                    if (File.Exists(sidecar))
                        File.Delete(sidecar);
                }
                catch { }
            }

            for (var i = placedBinaries.Count - 1; i >= 0; i--)
            {
                var (finalBin, origTemp) = placedBinaries[i];
                try
                {
                    if (File.Exists(finalBin))
                    {
                        if (!File.Exists(origTemp))
                            File.Move(finalBin, origTemp, overwrite: true);
                        else
                            File.Delete(finalBin);
                    }
                }
                catch { }
            }

            // Restore every evicted active file back to its exact original location.
            for (var i = evictedMappings.Count - 1; i >= 0; i--)
            {
                var (activePath, evictedPath) = evictedMappings[i];
                try
                {
                    if (File.Exists(evictedPath))
                        File.Move(evictedPath, activePath, overwrite: true);
                }
                catch { }
            }

            foreach (var item in normalized)
                IntegrityCache.TryRemove(item.FinalBinaryPath, out _);

            throw;
        }
        finally
        {
            ActiveTransactionDirectories.TryRemove(txDir, out _);
            // Delete transaction directory on commit OR clean rollback (if rollback restored active state).
            // Leave it only if an active file still needs crash recovery on next startup.
            if (committed || evictedMappings.All(m => !File.Exists(m.EvictedPath)))
            {
                TryDeleteDirectoryQuietly(txDir);
            }
        }
    }

    /// <summary>
    /// Recovers any interrupted dependency install transactions left in <paramref name="toolsDirectory"/>
    /// after an unexpected process termination, restoring a complete verified version.
    /// </summary>
    public static void ReconcileInterruptedTransactions(string? toolsDirectory)
    {
        if (string.IsNullOrWhiteSpace(toolsDirectory) || !Directory.Exists(toolsDirectory))
            return;

        string[] txDirs;
        try
        {
            txDirs = Directory.GetDirectories(toolsDirectory, $"{TransactionDirPrefix}*");
        }
        catch
        {
            return;
        }

        foreach (var txDir in txDirs)
        {
            if (ActiveTransactionDirectories.ContainsKey(txDir))
                continue;

            try
            {
                var journalPath = Path.Combine(txDir, TransactionJournalFileName);
                if (!File.Exists(journalPath))
                {
                    TryDeleteDirectoryQuietly(txDir);
                    continue;
                }

                var journal = JsonSerializer.Deserialize<DependencyTransactionJournal>(
                    File.ReadAllText(journalPath, Encoding.UTF8));
                if (journal is null ||
                    string.Equals(journal.State, "preparing", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(journal.State, "committed", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectoryQuietly(txDir);
                    continue;
                }

                if (string.Equals(journal.State, "committing", StringComparison.OrdinalIgnoreCase))
                {
                    // If all new binaries and manifests are already completely in place and match expected hashes,
                    // the transaction effectively completed before the crash.
                    var allNewVerified = journal.Entries.Count > 0 && journal.Entries.All(e =>
                        !string.IsNullOrWhiteSpace(e.FinalBinaryPath) &&
                        HasRecordedIntegrityWithExpectedHash(e.FinalBinaryPath, e.ExpectedNewSha256));

                    if (allNewVerified)
                    {
                        TryDeleteDirectoryQuietly(txDir);
                        continue;
                    }

                    // Otherwise roll back every entry in the transaction to its recorded prior state.
                    var restoredAll = true;
                    foreach (var entry in journal.Entries)
                    {
                        if (!RestoreTransactionFile(entry.FinalBinaryPath, entry.EvictedBinaryPath, entry.BackupBinaryPath, entry.HadExistingBinary))
                            restoredAll = false;
                        if (!RestoreTransactionFile(entry.FinalSidecarPath, entry.EvictedSidecarPath, entry.BackupSidecarPath, entry.HadExistingSidecar))
                            restoredAll = false;

                        if (!string.IsNullOrWhiteSpace(entry.FinalBinaryPath))
                            IntegrityCache.TryRemove(Path.GetFullPath(entry.FinalBinaryPath), out _);
                    }

                    if (restoredAll)
                        TryDeleteDirectoryQuietly(txDir);
                }
            }
            catch
            {
                // Best-effort recovery; retry on next startup/check
            }
        }
    }

    private static bool HasRecordedIntegrityWithExpectedHash(string binaryPath, string expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256) || !HasRecordedIntegrity(binaryPath))
            return false;

        try
        {
            var recorded = File.ReadAllText(binaryPath + ".sha256", Encoding.UTF8).Trim().ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(recorded),
                Encoding.ASCII.GetBytes(expectedSha256.ToLowerInvariant()));
        }
        catch
        {
            return false;
        }
    }

    private static bool RestoreTransactionFile(string activePath, string evictedPath, string backupPath, bool hadExisting)
    {
        if (string.IsNullOrWhiteSpace(activePath))
            return true;

        try
        {
            if (hadExisting)
            {
                if (!string.IsNullOrWhiteSpace(evictedPath) && File.Exists(evictedPath))
                {
                    File.Move(evictedPath, activePath, overwrite: true);
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(backupPath) && File.Exists(backupPath))
                {
                    File.Copy(backupPath, activePath, overwrite: true);
                    return true;
                }

                return false;
            }

            if (File.Exists(activePath))
                File.Delete(activePath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteTransactionJournal(string journalPath, DependencyTransactionJournal journal)
    {
        var tmp = journalPath + ".tmp";
        var json = JsonSerializer.Serialize(journal);
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, journalPath, overwrite: true);
    }

    private static void TryDeleteDirectoryQuietly(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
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
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var res = await _runner.RunBufferedAsync(path, ["-version"], timeout: TimeSpan.FromSeconds(20), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (res.ExitCode == 0)
                {
                    var firstLine = res.StandardOutput.Split('\n').FirstOrDefault()?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(firstLine))
                    {
                        var tokens = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        return tokens.Length >= 3 ? tokens[2] : firstLine;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch
            {
                // Transient cold-start timeout (e.g. antivirus first-launch scan on newly written binaries); retry once
            }
        }
        return null;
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
