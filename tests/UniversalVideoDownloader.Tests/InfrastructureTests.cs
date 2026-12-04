using System.Security.Cryptography;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using Xunit;

namespace UniversalVideoDownloader.Tests;

public sealed class InfrastructureTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;

    public InfrastructureTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "uvd-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task SqliteHistoryRepository_PersistsSearchesFiltersAndDeletes()
    {
        var factory = new SqliteConnectionFactory(_paths);
        var repo = new SqliteHistoryRepository(factory);
        await repo.InitializeAsync();

        var e1 = new HistoryEntry
        {
            Url = "https://youtu.be/aaa",
            Title = "Blender Open Movie",
            Author = "Blender",
            PlatformId = "youtube",
            PlatformName = "YouTube",
            FilePath = @"C:\Videos\blender.mp4",
            FileSizeBytes = 50_000_000,
            Format = "MP4",
            Resolution = "1080p",
            DownloadedAtUtc = DateTime.UtcNow.AddMinutes(-5)
        };
        var e2 = new HistoryEntry
        {
            Url = "https://vimeo.com/123",
            Title = "Audio Track",
            Author = "Artist",
            PlatformId = "vimeo",
            PlatformName = "Vimeo",
            FilePath = @"C:\Videos\track.mp3",
            FileSizeBytes = 5_000_000,
            Format = "MP3",
            Resolution = "320 kbps",
            DownloadedAtUtc = DateTime.UtcNow
        };

        await repo.AddAsync(e1);
        await repo.AddAsync(e2);

        var all = await repo.QueryAsync();
        Assert.Equal(2, all.Count);
        Assert.Equal("Audio Track", all[0].Title); // newest first

        var search = await repo.QueryAsync(search: "Blender");
        Assert.Single(search);

        var byPlatform = await repo.QueryAsync(platformId: "vimeo");
        Assert.Single(byPlatform);

        var bySize = await repo.QueryAsync(sortBy: "size_desc");
        Assert.Equal("Blender Open Movie", bySize[0].Title);

        await repo.DeleteAsync(e1.Id);
        Assert.Single(await repo.QueryAsync());

        await repo.ClearAsync();
        Assert.Empty(await repo.QueryAsync());
    }

    [Fact]
    public async Task SqliteDownloadQueueRepository_RecoversJobsAcrossRestarts()
    {
        var factory = new SqliteConnectionFactory(_paths);
        var repo = new SqliteDownloadQueueRepository(factory);
        await repo.InitializeAsync();

        var job = new DownloadJob
        {
            Url = "https://archive.org/details/sample",
            Title = "Sample Archive",
            PlatformId = "archive",
            PlatformName = "Internet Archive",
            FileName = "Sample Archive.mp4",
            QualityLabel = "720p",
            FormatLabel = "MP4",
            Status = DownloadStatus.Downloading,
            ProgressPercent = 47.5,
            DownloadedBytes = 10_000_000,
            TotalBytes = 21_000_000,
            RequestJson = "{}"
        };

        await repo.UpsertAsync(job);
        var loaded = await repo.LoadAllAsync();
        Assert.Single(loaded);
        Assert.Equal(47.5, loaded[0].ProgressPercent);
        Assert.Equal(DownloadStatus.Downloading, loaded[0].Status);

        job.Status = DownloadStatus.Paused;
        await repo.UpsertAsync(job);
        loaded = await repo.LoadAllAsync();
        Assert.Equal(DownloadStatus.Paused, loaded[0].Status);
    }

    [Fact]
    public async Task SettingsService_SavesLoadsAndResetsCleanly()
    {
        var service = new SettingsService(_paths);
        var loaded = await service.LoadAsync();
        Assert.Equal("pt-BR", loaded.Language);
        Assert.False(loaded.EnableClipboardMonitor); // Must be disabled by default for privacy

        loaded.Language = "en-US";
        loaded.MaxConcurrentDownloads = 5;
        await service.SaveAsync(loaded);

        var reloaded = await new SettingsService(_paths).LoadAsync();
        Assert.Equal("en-US", reloaded.Language);
        Assert.Equal(5, reloaded.MaxConcurrentDownloads);

        var reset = await service.ResetToDefaultsAsync();
        Assert.Equal("pt-BR", reset.Language);
        Assert.Equal(3, reset.MaxConcurrentDownloads);
    }

    [Fact]
    public void YtDlpArgumentBuilder_EnforcesSeparatorAndHardwareEncoders()
    {
        var req = new DownloadRequest
        {
            Url = "https://www.youtube.com/watch?v=test",
            Mode = DownloadMode.QuickMp4,
            RequiresConversion = true,
            HardwareAcceleration = HardwareAccelerationMode.Auto,
            SpeedLimitKbps = 2500,
            DownloadSubtitles = true,
            EmbedSubtitles = true,
            PreserveMetadata = true
        };

        var caps = new HardwareEncoderCapabilities(true, false, false, ["RTX 3060"], HardwareAccelerationMode.NvidiaNvenc);
        var args = YtDlpArgumentBuilder.BuildArguments(req, @"C:\Downloads\test", null, caps, "medium", true);

        Assert.Equal("--", args[^2]);
        Assert.Equal(req.Url, args[^1]);
        Assert.Contains("--limit-rate", args);
        Assert.Contains("2500K", args);
        Assert.Contains("--embed-metadata", args);
        Assert.Contains("--embed-subs", args);
        Assert.Contains(args, a => a.Contains("h264_nvenc", StringComparison.Ordinal));
    }

    [Fact]
    public void DependencyManager_VerifiesSha256IntegrityAndRejectsInvalidManifests()
    {
        var sampleFile = Path.Combine(_tempDir, "yt-dlp.exe");
        var bytes = "official-binary-content"u8.ToArray();
        File.WriteAllBytes(sampleFile, bytes);
        var validHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        // Valid manifest (including optional './' prefix)
        var verified = DependencyManager.VerifySha256OrThrow(sampleFile, "yt-dlp.exe", $"{validHash}  ./yt-dlp.exe");
        Assert.Equal(validHash, verified);

        // Wrong hash rejected
        Assert.Throws<InvalidOperationException>(() =>
            DependencyManager.VerifySha256OrThrow(sampleFile, "yt-dlp.exe", "0000000000000000000000000000000000000000000000000000000000000000  yt-dlp.exe"));

        // Missing entry rejected
        Assert.Throws<InvalidOperationException>(() =>
            DependencyManager.VerifySha256OrThrow(sampleFile, "yt-dlp.exe", $"{validHash}  other.exe"));

        // Ambiguous duplicate entry rejected
        Assert.Throws<InvalidOperationException>(() =>
            DependencyManager.VerifySha256OrThrow(sampleFile, "yt-dlp.exe", $"{validHash}  yt-dlp.exe\n{validHash}  yt-dlp.exe"));

        // Malformed hash rejected
        Assert.Throws<InvalidOperationException>(() =>
            DependencyManager.VerifySha256OrThrow(sampleFile, "yt-dlp.exe", "not-a-valid-sha256  yt-dlp.exe"));
    }

    [Fact]
    public void DependencyManager_ValidatesOfficialReleaseAssetOrigins()
    {
        DependencyManager.ValidateReleaseAssetUrl(
            "https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.23/yt-dlp.exe",
            "yt-dlp/yt-dlp");

        Assert.Throws<InvalidOperationException>(() =>
            DependencyManager.ValidateReleaseAssetUrl("http://github.com/yt-dlp/yt-dlp/releases/download/1/yt-dlp.exe", "yt-dlp/yt-dlp"));

        Assert.Throws<InvalidOperationException>(() =>
            DependencyManager.ValidateReleaseAssetUrl("https://evil.example/yt-dlp/yt-dlp/releases/download/1/yt-dlp.exe", "yt-dlp/yt-dlp"));

        Assert.Throws<InvalidOperationException>(() =>
            DependencyManager.ValidateReleaseAssetUrl("https://github.com/other/repo/releases/download/1/yt-dlp.exe", "yt-dlp/yt-dlp"));
    }

    [Fact]
    public void DependencyManager_RequiresRecordedIntegrityAndCoLocatedFfmpegPair()
    {
        using var runner = new ProcessRunner();
        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        using var http = new HttpClient();
        var depMgr = new DependencyManager(_paths, settings, runner, http, logger);

        // Reject arbitrary executable names
        Assert.Throws<ArgumentException>(() => depMgr.ResolveToolPath("cmd.exe"));

        // Unverified binary without .sha256 sidecar must not be treated as ready
        var customDir = Path.Combine(_tempDir, "custom-bin");
        Directory.CreateDirectory(customDir);
        settings.Current.CustomDependenciesDirectory = customDir;

        var ffmpegPath = Path.Combine(customDir, "ffmpeg.exe");
        var ffprobePath = Path.Combine(customDir, "ffprobe.exe");
        File.WriteAllText(ffmpegPath, "fake-ffmpeg");
        Assert.False(DependencyManager.HasRecordedIntegrity(ffmpegPath));

        // Even with ffmpeg sidecar, missing co-located ffprobe must prevent resolving customDir
        File.WriteAllText(ffmpegPath + ".sha256", DependencyManager.ComputeSha256Hex(ffmpegPath));
        Assert.True(DependencyManager.HasRecordedIntegrity(ffmpegPath));
        Assert.NotEqual(ffmpegPath, depMgr.ResolveToolPath("ffmpeg.exe"));

        // Once both ffmpeg + ffprobe have valid sidecars in the same directory, pair resolves cleanly
        File.WriteAllText(ffprobePath, "fake-ffprobe");
        File.WriteAllText(ffprobePath + ".sha256", DependencyManager.ComputeSha256Hex(ffprobePath));
        Assert.Equal(ffmpegPath, depMgr.ResolveToolPath("ffmpeg.exe"));
        Assert.Equal(ffprobePath, depMgr.ResolveToolPath("ffprobe.exe"));
    }

    [Fact]
    public async Task ProcessRunner_RejectsRelativeOrMissingExecutablePaths()
    {
        using var runner = new ProcessRunner();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunBufferedAsync("cmd.exe", ["/c", "echo hi"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunBufferedAsync(Path.Combine(_tempDir, "nonexistent.exe"), []));
    }

    [Fact]
    public async Task DiagnosticsLogger_RedactsUrlsAndSensitiveHeaders()
    {
        var logger = new DiagnosticsLogger(_paths);
        logger.Warn("SecurityTest", "Fetching https://example.com/private?token=xyz\nAuthorization: Bearer topsecret\nCookie: sid=12345");

        var content = await logger.ReadRecentLogsAsync();
        Assert.Contains("[url redacted]", content);
        Assert.Contains("Authorization: [redacted]", content);
        Assert.Contains("Cookie: [redacted]", content);
        Assert.DoesNotContain("example.com", content);
        Assert.DoesNotContain("topsecret", content);
        Assert.DoesNotContain("sid=12345", content);
    }

    [Fact]
    public async Task HardwareAccelerationDetector_ProbesLocalFfmpeg()
    {
        using var runner = new ProcessRunner();
        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        using var http = new HttpClient();
        var depMgr = new DependencyManager(_paths, settings, runner, http, logger);
        var status = await depMgr.GetStatusAsync();

        if (!status.IsFfmpegReady)
            return;

        var detector = new HardwareAccelerationDetector(runner, logger);
        var caps = await detector.DetectAsync(status.FfmpegPath);
        Assert.NotNull(caps);
        Assert.NotNull(caps.DetectedGpus);
    }
}
