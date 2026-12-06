using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Infrastructure.Companion;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using UniversalVideoDownloader.Infrastructure.Updates;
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
    public void YtDlpArgumentBuilder_BuildsClipSectionsThumbnailOnlyAndSubtitlesOnlyArguments()
    {
        var clipReq = new DownloadRequest
        {
            Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            Mode = DownloadMode.QuickMp4,
            ClipStartSeconds = 75,
            ClipEndSeconds = 150
        };
        var clipArgs = YtDlpArgumentBuilder.BuildArguments(clipReq, @"C:\Downloads\clip", null, null, "medium", true);
        Assert.Contains("--download-sections", clipArgs);
        Assert.Contains("*00:01:15-00:02:30", clipArgs);
        Assert.Contains("--force-keyframes-at-cuts", clipArgs);
        Assert.Equal("--", clipArgs[^2]);

        var thumbReq = new DownloadRequest
        {
            Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            Mode = DownloadMode.ThumbnailOnly,
            ThumbnailFormat = ThumbnailImageFormat.Png
        };
        var thumbArgs = YtDlpArgumentBuilder.BuildArguments(thumbReq, @"C:\Downloads\thumb", null, null, "medium", true);
        Assert.Contains("--skip-download", thumbArgs);
        Assert.Contains("--write-thumbnail", thumbArgs);
        Assert.Contains("--convert-thumbnails", thumbArgs);
        Assert.Contains("png", thumbArgs);
        Assert.DoesNotContain("-f", thumbArgs);
        Assert.Equal("--", thumbArgs[^2]);

        var subReq = new DownloadRequest
        {
            Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            Mode = DownloadMode.SubtitlesOnly,
            SubtitleFormat = SubtitleExportFormat.Txt,
            SubtitleLanguages = "pt,en"
        };
        var subArgs = YtDlpArgumentBuilder.BuildArguments(subReq, @"C:\Downloads\sub", null, null, "medium", true);
        Assert.Contains("--skip-download", subArgs);
        Assert.Contains("--write-subs", subArgs);
        Assert.Contains("--convert-subs", subArgs);
        Assert.Contains("vtt", subArgs);
        Assert.Contains("pt,en", subArgs);
        Assert.Equal("--", subArgs[^2]);
    }

    [Fact]
    public async Task SqliteHistoryRepository_DetectsDuplicatesAcrossUrlVariantsAndIgnoresExtras()
    {
        var factory = new SqliteConnectionFactory(_paths);
        var repo = new SqliteHistoryRepository(factory);
        await repo.InitializeAsync();

        // Thumbnail-only / Subtitle-only entries must NOT trigger video duplicate warnings
        await repo.AddAsync(new HistoryEntry
        {
            Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            MediaId = "dQw4w9WgXcQ",
            Title = "Cover Art",
            PlatformId = "youtube",
            PlatformName = "YouTube",
            FilePath = @"C:\Videos\cover.jpg",
            Format = "JPG",
            Resolution = "Thumbnail"
        });
        Assert.Null(await repo.FindDuplicateAsync("https://youtu.be/dQw4w9WgXcQ?si=abc"));

        // Actual video entry must match across youtu.be, shorts, tracking params, and batch lookup
        await repo.AddAsync(new HistoryEntry
        {
            Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=12",
            MediaId = "dQw4w9WgXcQ",
            Title = "Sample Video",
            PlatformId = "youtube",
            PlatformName = "YouTube",
            FilePath = @"C:\Videos\sample.mp4",
            Format = "MP4",
            Resolution = "1080p"
        });

        var dup = await repo.FindDuplicateAsync("https://youtu.be/dQw4w9WgXcQ?si=share123");
        Assert.NotNull(dup);
        Assert.Equal("Sample Video", dup!.Title);

        var batch = await repo.FindDuplicatesBatchAsync([
            ("0", "https://www.youtube.com/shorts/dQw4w9WgXcQ", "dQw4w9WgXcQ", "youtube"),
            ("1", "https://www.youtube.com/watch?v=otherVideo99", "otherVideo99", "youtube")
        ]);
        Assert.Single(batch);
        Assert.True(batch.ContainsKey("0"));
    }

    [Fact]
    public void LocalMediaConverterService_ComputesTargetBitratesAndEnforcesProtocolWhitelist()
    {
        var (vKbps, aKbps, maxH) = LocalMediaConverterService.ComputeTargetBitrates(9.8, 180, hasAudio: true);
        Assert.True(vKbps > 0 && aKbps > 0);
        Assert.Equal(480, maxH); // 9.8 MB over 3 minutes (~420 kbps total -> video ~324 kbps -> 480p cap)

        var probe = new LocalMediaProbeResult(@"C:\in.mkv", "in.mkv", 100_000_000, 120, 1920, 1080, "h264", "opus", true, true);
        foreach (var preset in Enum.GetValues<LocalConversionPreset>())
        {
            var req = new LocalConversionRequest
            {
                InputFilePath = @"C:\in.mkv",
                Preset = preset,
                CustomTargetSizeMb = 15,
                AudioFormat = AudioFormat.Mp3,
                AudioBitrate = AudioBitrate.Kbps192
            };
            var args = LocalMediaConverterService.BuildFfmpegArguments(req, probe, @"C:\in.mkv", @"C:\out.mp4", hwCaps: null);
            var wlIdx = args.ToList().IndexOf("-protocol_whitelist");
            var inIdx = args.ToList().IndexOf("-i");
            Assert.True(wlIdx >= 0 && inIdx > wlIdx, $"Preset {preset} must enforce -protocol_whitelist before -i");
            Assert.Equal("file,pipe", args[wlIdx + 1]);
        }

        // Lossless mute must copy video and strip audio
        var muteArgs = LocalMediaConverterService.BuildFfmpegArguments(
            new LocalConversionRequest { InputFilePath = @"C:\in.mp4", Preset = LocalConversionPreset.RemoveAudioMute },
            probe, @"C:\in.mp4", @"C:\out.mp4", hwCaps: null);
        Assert.Contains("-an", muteArgs);
        Assert.Contains("copy", muteArgs);
    }

    [Fact]
    public void LocalMediaConverterService_ExpandsMediaFoldersRejectsUnsupportedAndCleansPartialOutput()
    {
        var mediaDir = Path.Combine(_tempDir, "drop-folder");
        Directory.CreateDirectory(mediaDir);

        var mp4 = Path.Combine(mediaDir, "clip.mp4");
        var mp3 = Path.Combine(mediaDir, "track.mp3");
        var pdf = Path.Combine(mediaDir, "manual.pdf");
        var png = Path.Combine(mediaDir, "image.png");
        File.WriteAllText(mp4, "fake-video");
        File.WriteAllText(mp3, "fake-audio");
        File.WriteAllText(pdf, "fake-pdf");
        File.WriteAllText(png, "fake-png");

        // Unsupported files alone yield empty
        Assert.Empty(LocalMediaConverterService.ExpandSupportedMediaPaths([pdf, png]));

        // Dropping folder + duplicate file deduplicates and includes only supported media
        var expanded = LocalMediaConverterService.ExpandSupportedMediaPaths([mediaDir, mp4, pdf]);
        Assert.Equal(2, expanded.Count);
        Assert.Contains(Path.GetFullPath(mp4), expanded, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Path.GetFullPath(mp3), expanded, StringComparer.OrdinalIgnoreCase);

        // Partial output cleanup removes cancelled/corrupted output file cleanly
        var partialOut = Path.Combine(_tempDir, "partial_out.mp4");
        File.WriteAllText(partialOut, "half-written");
        Assert.True(File.Exists(partialOut));
        LocalMediaConverterService.CleanupPartialOutput(partialOut);
        Assert.False(File.Exists(partialOut));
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

    [Fact]
    public void AppUpdateService_ParsesReleaseAndComparesVersionsCorrectly()
    {
        Assert.Equal("1.1.0", AppUpdateService.NormalizeVersionString("v1.1.0+sha123"));
        Assert.True(AppUpdateService.IsNewerVersion("1.0.1", "v1.1.0"));
        Assert.False(AppUpdateService.IsNewerVersion("1.1.0", "v1.1.0"));
        Assert.False(AppUpdateService.IsNewerVersion("1.2.0", "v1.1.0"));

        const string releaseJson = """
        {
          "tag_name": "v1.2.0",
          "html_url": "https://github.com/heart2gabs/down2u/releases/tag/v1.2.0",
          "body": "Security improvements\nNew browser companion",
          "assets": [
            { "name": "down2u-Setup-1.2.0-win-x64.exe", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v1.2.0/down2u-Setup-1.2.0-win-x64.exe" },
            { "name": "down2u-1.2.0-win-x64-portable.zip", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v1.2.0/down2u-1.2.0-win-x64-portable.zip" },
            { "name": "down2u-1.2.0-win-arm64-portable.zip", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v1.2.0/down2u-1.2.0-win-arm64-portable.zip" },
            { "name": "CHECKSUMS.txt", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v1.2.0/CHECKSUMS.txt" }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(releaseJson);
        var installed = AppUpdateService.ParseReleaseJson(doc.RootElement, "1.1.0", isPortable: false, Architecture.X64);
        Assert.True(installed.IsUpdateAvailable);
        Assert.False(installed.IsPortableInstall);
        Assert.Equal("down2u-Setup-1.2.0-win-x64.exe", installed.AssetName);

        var portableX64 = AppUpdateService.ParseReleaseJson(doc.RootElement, "1.1.0", isPortable: true, Architecture.X64);
        Assert.True(portableX64.IsUpdateAvailable);
        Assert.True(portableX64.IsPortableInstall);
        Assert.Equal("down2u-1.2.0-win-x64-portable.zip", portableX64.AssetName);

        var portableArm = AppUpdateService.ParseReleaseJson(doc.RootElement, "1.1.0", isPortable: false, Architecture.Arm64);
        Assert.True(portableArm.IsUpdateAvailable);
        Assert.Equal("down2u-1.2.0-win-arm64-portable.zip", portableArm.AssetName);

        // Refuses update if CHECKSUMS.txt is absent
        const string noChecksumsJson = """
        {
          "tag_name": "v1.2.0",
          "assets": [
            { "name": "down2u-Setup-1.2.0-win-x64.exe", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v1.2.0/down2u-Setup-1.2.0-win-x64.exe" }
          ]
        }
        """;
        using var noSumDoc = JsonDocument.Parse(noChecksumsJson);
        var refused = AppUpdateService.ParseReleaseJson(noSumDoc.RootElement, "1.1.0", isPortable: false, Architecture.X64);
        Assert.False(refused.IsUpdateAvailable);
    }

    [Fact]
    public async Task CompanionBridgeServer_EnforcesExtensionOriginCsrfHeaderAndSsrfChecks()
    {
        Assert.True(CompanionBridgeServer.IsAllowedOrigin("chrome-extension://abcdefghijklmnop"));
        Assert.True(CompanionBridgeServer.IsAllowedOrigin("edge-extension://abcdefghijklmnop"));
        Assert.True(CompanionBridgeServer.IsAllowedOrigin("moz-extension://12345678-1234-1234-1234-123456789abc"));
        Assert.False(CompanionBridgeServer.IsAllowedOrigin("https://evil.example"));
        Assert.False(CompanionBridgeServer.IsAllowedOrigin("http://localhost:3000"));
        Assert.False(CompanionBridgeServer.IsAllowedOrigin(null));

        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        var factory = new SqliteConnectionFactory(_paths);
        var historyRepo = new SqliteHistoryRepository(factory);
        await historyRepo.InitializeAsync();
        await historyRepo.AddAsync(new HistoryEntry
        {
            Url = "https://www.youtube.com/watch?v=jNQXAC9IVRw",
            MediaId = "jNQXAC9IVRw",
            Title = "Me at the zoo",
            PlatformId = "youtube",
            PlatformName = "YouTube",
            FilePath = @"C:\Videos\zoo.mp4",
            Format = "MP4",
            Resolution = "240p"
        });

        using var http = new HttpClient();
        var updater = new AppUpdateService(_paths, http, logger, currentVersionOverride: "2.0.0");
        var dummyDm = new DummyDownloadManager();
        using var bridge = new CompanionBridgeServer(
            new DummyAnalysisService(),
            dummyDm,
            historyRepo,
            settings,
            updater,
            logger);

        string? openedAnalyzeUrl = null;
        bridge.OpenAnalyzeRequested += (_, u) => openedAnalyzeUrl = u;

        const int testPort = 47399;
        Assert.True(bridge.Start(testPort));

        using var client = new HttpClient();
        var baseUrl = $"http://127.0.0.1:{testPort}";

        // 1. Valid Chromium & Firefox extension pings succeed with exact CORS echo & apiVersion 2
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/ping"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("chrome-extension://testext123", resp.Headers.GetValues("Access-Control-Allow-Origin").Single());
            var json = await resp.Content.ReadAsStringAsync();
            Assert.Contains("\"version\":\"2.0.0\"", json);
            Assert.Contains("\"apiVersion\":2", json);
        }

        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/ping"))
        {
            req.Headers.Add("Origin", "moz-extension://firefox-test-uuid");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("moz-extension://firefox-test-uuid", resp.Headers.GetValues("Access-Control-Allow-Origin").Single());
            var json = await resp.Content.ReadAsStringAsync();
            Assert.Contains("\"ready\":true", json);
        }

        // 2. Arbitrary website origin is rejected with 403
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/ping"))
        {
            req.Headers.Add("Origin", "https://evil.example");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 3. POST without X-Down2u-Client header is rejected with 403 (CSRF protection)
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/analyze"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            req.Content = new StringContent("""{"url":"https://youtube.com/watch?v=jNQXAC9IVRw"}""", Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 4. POST with SSRF local address is rejected with 400
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/analyze"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            req.Headers.Add("X-Down2u-Client", "extension");
            req.Content = new StringContent("""{"url":"http://127.0.0.1:8080/internal"}""", Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        // 5. v2.0 GET /api/queue requires CSRF header and returns live queue payload
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/queue"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            req.Headers.Add("X-Down2u-Client", "extension");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = await resp.Content.ReadAsStringAsync();
            Assert.Contains("\"activeCount\":1", json);
            Assert.Contains("\"job-1\"", json);
        }

        // 6. v2.0 POST /api/history/check detects saved video across youtu.be alias
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/history/check"))
        {
            req.Headers.Add("Origin", "moz-extension://firefox-test-uuid");
            req.Headers.Add("X-Down2u-Client", "extension");
            req.Content = new StringContent("""{"url":"https://youtu.be/jNQXAC9IVRw?si=test"}""", Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = await resp.Content.ReadAsStringAsync();
            Assert.Contains("\"downloaded\":true", json);
        }

        // 7. v2.0 POST /api/open-analyze triggers desktop event and blocks private URLs
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/open-analyze"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            req.Headers.Add("X-Down2u-Client", "extension");
            req.Content = new StringContent("""{"url":"https://www.youtube.com/playlist?list=PL12345"}""", Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("https://www.youtube.com/playlist?list=PL12345", openedAnalyzeUrl);
        }

        // 8. v2.0 POST /api/job/open-folder rejects nonexistent jobId with 404 (no arbitrary path traversal)
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/job/open-folder"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            req.Headers.Add("X-Down2u-Client", "extension");
            req.Content = new StringContent("""{"jobId":"nonexistent-job"}""", Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
    }

    private sealed class DummyAnalysisService : IMediaAnalysisService
    {
        public Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private sealed class DummyDownloadManager : IDownloadManager
    {
        public event EventHandler<DownloadJob>? JobAdded { add { } remove { } }
        public event EventHandler<DownloadJob>? JobUpdated { add { } remove { } }
        public event EventHandler<DownloadJob>? JobRemoved { add { } remove { } }
        public event EventHandler<DownloadJob>? JobCompleted { add { } remove { } }
        public event EventHandler<DownloadJob>? JobFailed { add { } remove { } }
        public IReadOnlyList<DownloadJob> GetSnapshot() =>
        [
            new DownloadJob
            {
                Id = "job-1",
                Title = "Sample Active Download",
                FileName = "sample.mp4",
                PlatformName = "YouTube",
                FormatLabel = "MP4",
                QualityLabel = "1080p",
                Status = DownloadStatus.Downloading,
                ProgressPercent = 42.5,
                SpeedBytesPerSecond = 2_500_000,
                EtaSeconds = 18
            }
        ];
        public Task InitializeAndRestoreQueueAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DownloadJob> EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DownloadJob>> EnqueueBatchAsync(IEnumerable<DownloadRequest> requests, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task PauseAsync(string jobId) => Task.CompletedTask;
        public Task ResumeAsync(string jobId) => Task.CompletedTask;
        public Task CancelAsync(string jobId) => Task.CompletedTask;
        public Task RetryAsync(string jobId) => Task.CompletedTask;
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync() => Task.CompletedTask;
        public Task RemoveAsync(string jobId) => Task.CompletedTask;
        public Task ClearCompletedAsync() => Task.CompletedTask;
        public void ApplySettings(AppSettings settings) { }
        public Task ShutdownAsync() => Task.CompletedTask;
    }
}
