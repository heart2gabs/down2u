using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Companion;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Extractors;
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
        var txt = Path.Combine(mediaDir, "notes.txt");
        var png = Path.Combine(mediaDir, "image.png");
        File.WriteAllText(mp4, "fake-video");
        File.WriteAllText(mp3, "fake-audio");
        File.WriteAllText(pdf, "fake-pdf");
        File.WriteAllText(txt, "fake-txt");
        File.WriteAllText(png, "fake-png");

        // Unsupported files alone yield empty
        Assert.Empty(LocalMediaConverterService.ExpandSupportedMediaPaths([pdf, txt]));

        // Dropping folder + duplicate file deduplicates and includes supported video, audio, and image media (v2.1+)
        var expanded = LocalMediaConverterService.ExpandSupportedMediaPaths([mediaDir, mp4, pdf]);
        Assert.Equal(3, expanded.Count);
        Assert.Contains(Path.GetFullPath(mp4), expanded, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Path.GetFullPath(mp3), expanded, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Path.GetFullPath(png), expanded, StringComparer.OrdinalIgnoreCase);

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

    [RequiresFfmpegFact]
    [Trait("Category", "MediaTools")]
    public async Task HardwareAccelerationDetector_ProbesLocalFfmpeg()
    {
        VerifiedMediaToolsHelper.ProvisionVerifiedPairInto(_paths);

        using var runner = new ProcessRunner();
        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        using var http = new HttpClient();
        var depMgr = new DependencyManager(_paths, settings, runner, http, logger);
        var status = await depMgr.GetStatusAsync();

        Assert.True(status.IsFfmpegReady, "Provisioned verified FFmpeg/FFprobe pair must be reported ready.");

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

        var portableArm = AppUpdateService.ParseReleaseJson(doc.RootElement, "1.1.0", isPortable: true, Architecture.Arm64);
        Assert.True(portableArm.IsUpdateAvailable);
        Assert.True(portableArm.IsPortableInstall);
        Assert.Equal("down2u-1.2.0-win-arm64-portable.zip", portableArm.AssetName);

        var installedArm = AppUpdateService.ParseReleaseJson(doc.RootElement, "1.1.0", isPortable: false, Architecture.Arm64);
        Assert.True(installedArm.IsUpdateAvailable);
        Assert.False(installedArm.IsPortableInstall);
        Assert.Equal("down2u-Setup-1.2.0-win-x64.exe", installedArm.AssetName);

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

        // 1. Valid Chromium & Firefox extension pings succeed with exact CORS echo & apiVersion 3 (backward-compat minApiVersion 2)
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/ping"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("chrome-extension://testext123", resp.Headers.GetValues("Access-Control-Allow-Origin").Single());
            var json = await resp.Content.ReadAsStringAsync();
            Assert.Contains("\"version\":\"2.0.0\"", json);
            Assert.Contains("\"apiVersion\":3", json);
            Assert.Contains("\"minApiVersion\":2", json);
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

        // 3b. Unpaired extension (even with valid Origin + CSRF header) is rejected with 401 on protected endpoints (BUG-014)
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/queue"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            req.Headers.Add("X-Down2u-Client", "extension");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Pair Chromium & Firefox test origins via revocable local pairing tokens
        var chromiumToken = bridge.PairExtensionDirectly("chrome-extension://testext123", "Test Chromium");
        var firefoxToken = bridge.PairExtensionDirectly("moz-extension://firefox-test-uuid", "Test Firefox");

        // 4. POST with SSRF local address is rejected with 400
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/analyze"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            req.Headers.Add("X-Down2u-Client", "extension");
            req.Headers.Add(CompanionBridgeServer.TokenHeaderName, chromiumToken);
            req.Content = new StringContent("""{"url":"http://127.0.0.1:8080/internal"}""", Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        // 5. v2.0 GET /api/queue requires CSRF header + valid paired session and returns live queue payload
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/queue"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            req.Headers.Add("X-Down2u-Client", "extension");
            req.Headers.Add(CompanionBridgeServer.TokenHeaderName, chromiumToken);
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
            req.Headers.Add(CompanionBridgeServer.TokenHeaderName, firefoxToken);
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
            req.Headers.Add(CompanionBridgeServer.TokenHeaderName, chromiumToken);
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
            req.Headers.Add(CompanionBridgeServer.TokenHeaderName, chromiumToken);
            req.Content = new StringContent("""{"jobId":"nonexistent-job"}""", Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // 9. P0-02: DNS Rebinding with attacker Host header is rejected with 403 on both /api/queue and /api/ping
        static async Task<string> SendRawTcpAsync(int port, string rawHttp)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            await using var stream = tcp.GetStream();
            var payload = Encoding.ASCII.GetBytes(rawHttp);
            await stream.WriteAsync(payload);
            await stream.FlushAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync();
        }

        var rebindQueue = await SendRawTcpAsync(testPort,
            $"GET /api/queue HTTP/1.1\r\nHost: evil.attacker:{testPort}\r\nX-Down2u-Client: extension\r\nX-Down2u-Token: {chromiumToken}\r\nConnection: close\r\n\r\n");
        Assert.Contains("403", rebindQueue);
        Assert.DoesNotContain("Sample Active Download", rebindQueue);

        var rebindPing = await SendRawTcpAsync(testPort,
            $"GET /api/ping HTTP/1.1\r\nHost: evil.attacker:{testPort}\r\nConnection: close\r\n\r\n");
        Assert.Contains("403", rebindPing);

        // 10. P0-02: GET /api/queue without Origin is rejected with 403
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/queue"))
        {
            req.Headers.Add("X-Down2u-Client", "extension");
            req.Headers.Add(CompanionBridgeServer.TokenHeaderName, chromiumToken);
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 11. P3-09: Malformed JSON returns 400 Bad Request instead of 500
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/analyze"))
        {
            req.Headers.Add("Origin", "chrome-extension://testext123");
            req.Headers.Add("X-Down2u-Client", "extension");
            req.Headers.Add(CompanionBridgeServer.TokenHeaderName, chromiumToken);
            req.Content = new StringContent("{not-valid-json", Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }
    }

    [Fact]
    public void DependencyManager_HasRecordedIntegrity_RejectsTamperedExecutableAndAllZeroHash()
    {
        var binPath = Path.Combine(_tempDir, "yt-dlp.exe");
        File.WriteAllText(binPath, "legitimate-binary-payload-v1");
        File.WriteAllText(binPath + ".sha256", DependencyManager.ComputeSha256Hex(binPath));
        Assert.True(DependencyManager.HasRecordedIntegrity(binPath));

        // Overwrite with tampered payload of the exact same length -> MUST return false (P0-01)
        File.WriteAllText(binPath, "TAMPERED!!-binary-payload-v1");
        Assert.False(DependencyManager.HasRecordedIntegrity(binPath));

        // Sidecar with synthetic 64-zero hash -> MUST return false
        File.WriteAllText(binPath + ".sha256", new string('0', 64));
        Assert.False(DependencyManager.HasRecordedIntegrity(binPath));
    }

    [Fact]
    public void DownloadManager_CleanupPartialFiles_PreservesSiblingPrefixDownloads()
    {
        var dir = Path.Combine(_tempDir, "partials");
        Directory.CreateDirectory(dir);
        var targetPart = Path.Combine(dir, "Video.mp4.part");
        var targetYtdl = Path.Combine(dir, "Video.mp4.ytdl");
        var targetFrag = Path.Combine(dir, "Video.mp4.part-Frag1");
        var foreignPrefixFrag = Path.Combine(dir, "Video.f137.mp4.part");
        var sibling1 = Path.Combine(dir, "Video (1).mp4.part");
        var sibling2 = Path.Combine(dir, "Video Tutorial.mp4.part");
        File.WriteAllText(targetPart, "a");
        File.WriteAllText(targetYtdl, "y");
        File.WriteAllText(targetFrag, "f");
        File.WriteAllText(foreignPrefixFrag, "b");
        File.WriteAllText(sibling1, "c");
        File.WriteAllText(sibling2, "d");

        DownloadManager.CleanupPartialFiles(Path.Combine(dir, "Video.mp4"));

        Assert.False(File.Exists(targetPart));
        Assert.False(File.Exists(targetYtdl));
        Assert.False(File.Exists(targetFrag));
        Assert.True(File.Exists(foreignPrefixFrag));
        Assert.True(File.Exists(sibling1));
        Assert.True(File.Exists(sibling2));
    }

    [Fact]
    public void YtDlpArgumentBuilder_EscapesPercentUsesMkvIntermediateAndGuardsHvc1AndHevcGpu()
    {
        var req = new DownloadRequest
        {
            Url = "https://www.youtube.com/watch?v=jNQXAC9IVRw",
            Mode = DownloadMode.QuickMp4,
            RequiresConversion = true
        };
        var args = YtDlpArgumentBuilder.BuildArguments(req, @"C:\Downloads\100% Real %(id)s Test", null, null, "medium", true);

        // P0-05: Literal '%' escaped to '%%' while trailing .%(ext)s stays intact
        var outIdx = args.ToList().IndexOf("-o");
        Assert.Equal(@"C:\Downloads\100%% Real %%(id)s Test.%(ext)s", args[outIdx + 1]);

        // P1-02: QuickMp4 recode merges into intermediate mkv so --recode-video mp4 actually runs
        var mergeIdx = args.ToList().IndexOf("--merge-output-format");
        Assert.Equal("mkv", args[mergeIdx + 1]);

        // P2-05: H.265 into MKV must NOT emit -tag:v hvc1, and must NOT use hevc_nvenc when HasHevcNvidiaNvenc == false
        var h264OnlyCaps = new HardwareEncoderCapabilities(true, false, false, ["Old GPU"], HardwareAccelerationMode.NvidiaNvenc, HasHevcNvidiaNvenc: false);
        var mkvHevcArgs = YtDlpArgumentBuilder.BuildFfmpegVideoEncoderArgs(
            VideoCodecPreference.H265, HardwareAccelerationMode.Auto, h264OnlyCaps, "medium", VideoContainer.Mkv);
        Assert.Contains("libx265", mkvHevcArgs);
        Assert.DoesNotContain("hvc1", mkvHevcArgs);
    }

    [Fact]
    public async Task LocalMediaConverterService_HandlesOddDimsVp8OriginalAudioLongTargetsAndInvalidDir()
    {
        // P1-05: Odd dimensions must include even-dimension scale filter
        var oddProbe = new LocalMediaProbeResult(@"C:\odd.mp4", "odd.mp4", 1_000_000, 10, 321, 241, "h264", "aac", true, true);
        var oddArgs = LocalMediaConverterService.BuildFfmpegArguments(
            new LocalConversionRequest { InputFilePath = @"C:\odd.mp4", Preset = LocalConversionPreset.CompressDiscord10Mb },
            oddProbe, @"C:\odd.mp4", @"C:\out.mp4", hwCaps: null);
        Assert.Contains(oddArgs, a => a.Contains("trunc(iw/2)*2", StringComparison.Ordinal));

        // P1-06: VP8 WebM RemuxToMp4 must recode video (not -c:v copy); RemoveAudioMute must preserve .webm without +faststart
        var vp8Probe = new LocalMediaProbeResult(@"C:\clip.webm", "clip.webm", 1_000_000, 10, 640, 360, "vp8", "opus", true, true);
        var remuxVp8 = LocalMediaConverterService.BuildFfmpegArguments(
            new LocalConversionRequest { InputFilePath = @"C:\clip.webm", Preset = LocalConversionPreset.RemuxToMp4 },
            vp8Probe, @"C:\clip.webm", @"C:\out.mp4", hwCaps: null);
        Assert.Contains("libx264", remuxVp8);

        var muteReq = new LocalConversionRequest { InputFilePath = @"C:\clip.webm", Preset = LocalConversionPreset.RemoveAudioMute };
        Assert.Equal("webm", LocalMediaConverterService.ResolveOutputExtensionAndSuffix(muteReq).Extension);
        var muteVp8 = LocalMediaConverterService.BuildFfmpegArguments(muteReq, vp8Probe, @"C:\clip.webm", @"C:\clip_muted.webm", hwCaps: null);
        Assert.DoesNotContain("+faststart", muteVp8);

        // P2-08: ExtractAudio Original on MP3 copies stream; 20-min Discord target fits within 10 MB
        var mp3Probe = new LocalMediaProbeResult(@"C:\song.mp3", "song.mp3", 5_000_000, 120, null, null, "", "mp3", false, true);
        var origAudioArgs = LocalMediaConverterService.BuildFfmpegArguments(
            new LocalConversionRequest { InputFilePath = @"C:\song.mp3", Preset = LocalConversionPreset.ExtractAudio, AudioFormat = AudioFormat.Mp3, AudioBitrate = AudioBitrate.Original },
            mp3Probe, @"C:\song.mp3", @"C:\out.mp3", hwCaps: null);
        Assert.Contains("copy", origAudioArgs);

        var (vKbps, aKbps, _) = LocalMediaConverterService.ComputeTargetBitrates(9.8, 1200, hasAudio: true);
        Assert.True(vKbps + aKbps <= 75, $"Expected <= 75 kbps total for 20-min <10MB target, got {vKbps + aKbps}");

        // P1-14: Invalid/nonexistent output drive must return clean failure result instead of throwing
        using var runner = new ProcessRunner();
        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        using var http = new HttpClient();
        var deps = new DependencyManager(_paths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var converter = new LocalMediaConverterService(deps, hw, runner, logger);

        var fakeInput = Path.Combine(_tempDir, "in.mp4");
        File.WriteAllText(fakeInput, "not-even-used");
        var res = await converter.ConvertAsync(new LocalConversionRequest
        {
            InputFilePath = fakeInput,
            OutputDirectory = @"Q:\NonExistentDrive_999\Out"
        });
        Assert.False(res.Success);
    }

    [Fact]
    public async Task AppUpdateService_PortableScriptMergesWithoutNestingAndRejectsPortableOnInstalledX64()
    {
        // P2-19: Installed x64 must NOT fall back to portable zip when Setup .exe is missing
        const string noSetupJson = """
        {
          "tag_name": "v2.5.0",
          "assets": [
            { "name": "down2u-2.5.0-win-x64-portable.zip", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.5.0/down2u-2.5.0-win-x64-portable.zip" },
            { "name": "CHECKSUMS.txt", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.5.0/CHECKSUMS.txt" }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(noSetupJson);
        var parsed = AppUpdateService.ParseReleaseJson(doc.RootElement, "2.0.2", isPortable: false, Architecture.X64);
        Assert.False(parsed.IsUpdateAvailable);

        // P1-04: Run actual PowerShell 5.1 portable update script on temp folders and confirm zero nesting
        var src = Path.Combine(_tempDir, "upd_src");
        var dst = Path.Combine(_tempDir, "upd_dst");
        var work = Path.Combine(_tempDir, "upd_work");
        Directory.CreateDirectory(Path.Combine(src, "bin"));
        Directory.CreateDirectory(Path.Combine(src, "extension"));
        Directory.CreateDirectory(Path.Combine(dst, "bin"));
        Directory.CreateDirectory(Path.Combine(dst, "extension"));
        Directory.CreateDirectory(Path.Combine(dst, "data"));
        Directory.CreateDirectory(work);

        File.WriteAllText(Path.Combine(dst, "bin", "yt-dlp.exe"), "old-ytdlp");
        File.WriteAllText(Path.Combine(dst, "extension", "manifest.json"), "old-ext");
        File.WriteAllText(Path.Combine(dst, "data", "settings.json"), "keep-user-settings");
        File.WriteAllText(Path.Combine(dst, "portable.marker"), "keep-marker");

        File.WriteAllText(Path.Combine(src, "bin", "yt-dlp.exe"), "new-ytdlp");
        File.WriteAllText(Path.Combine(src, "extension", "manifest.json"), "new-ext");

        var scriptPath = Path.Combine(work, "apply.ps1");
        File.WriteAllText(scriptPath, AppUpdateService.BuildPortableUpdateScript(), Encoding.UTF8);

        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment.Remove("PSModulePath");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("-OldPid");
        psi.ArgumentList.Add("999999");
        psi.ArgumentList.Add("-Src");
        psi.ArgumentList.Add(src);
        psi.ArgumentList.Add("-Dst");
        psi.ArgumentList.Add(dst);
        psi.ArgumentList.Add("-Work");
        psi.ArgumentList.Add(work);

        using var proc = Process.Start(psi)!;
        await proc.WaitForExitAsync();

        Assert.Equal(0, proc.ExitCode);
        Assert.Equal("new-ytdlp", File.ReadAllText(Path.Combine(dst, "bin", "yt-dlp.exe")));
        Assert.Equal("new-ext", File.ReadAllText(Path.Combine(dst, "extension", "manifest.json")));
        Assert.Equal("keep-user-settings", File.ReadAllText(Path.Combine(dst, "data", "settings.json")));
        Assert.False(Directory.Exists(Path.Combine(dst, "bin", "bin")));
        Assert.False(Directory.Exists(Path.Combine(dst, "extension", "extension")));
    }

    [Fact]
    public async Task SettingsService_Supports740MinWidthSilentSave_And_SqliteEscapesLikeWildcards()
    {
        // P2-13 & P2-04
        var settingsSvc = new SettingsService(_paths);
        var loaded = await settingsSvc.LoadAsync();
        loaded.WindowWidth = 740;
        var eventFired = false;
        settingsSvc.SettingsChanged += (_, _) => eventFired = true;
        await settingsSvc.SaveSilentAsync(loaded);

        Assert.False(eventFired);
        Assert.Equal(740, settingsSvc.Current.WindowWidth);

        // P2-10: LIKE escaping for % and _
        var factory = new SqliteConnectionFactory(_paths);
        var repo = new SqliteHistoryRepository(factory);
        await repo.InitializeAsync();
        await repo.AddAsync(new HistoryEntry
        {
            Url = "https://example.com/1",
            Title = "100% Real a_b",
            PlatformId = "generic",
            PlatformName = "Web",
            FilePath = @"C:\v1.mp4"
        });
        await repo.AddAsync(new HistoryEntry
        {
            Url = "https://example.com/2",
            Title = "1000 Real axb",
            PlatformId = "generic",
            PlatformName = "Web",
            FilePath = @"C:\v2.mp4"
        });

        var pctResults = await repo.QueryAsync(search: "100%");
        Assert.Single(pctResults);
        Assert.Equal("100% Real a_b", pctResults[0].Title);

        var underscoreResults = await repo.QueryAsync(search: "a_b");
        Assert.Single(underscoreResults);
        Assert.Equal("100% Real a_b", underscoreResults[0].Title);
    }

    [Fact]
    public async Task DownloadManager_Handles416RestartRefusesMissingFfmpegAudioAndNeverResurrectsRemovedJob()
    {
        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        var factory = new SqliteConnectionFactory(_paths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        await queueRepo.InitializeAsync();
        await historyRepo.InitializeAsync();

        using var runner = new ProcessRunner();
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var deps = new DependencyManager(_paths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var thumbs = new ThumbnailCache(_paths, http);
        var dm = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, thumbs, runner, http, logger);

        // Pick a free loopback port
        int port;
        using (var probeSock = new TcpListener(IPAddress.Loopback, 0))
        {
            probeSock.Start();
            port = ((IPEndPoint)probeSock.LocalEndpoint).Port;
        }

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var bodyBytes = new byte[4096];
        Array.Fill(bodyBytes, (byte)'X');
        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var path = ctx.Request.Url?.AbsolutePath ?? "/";
                        if (path == "/416.mp4")
                        {
                            if (!string.IsNullOrEmpty(ctx.Request.Headers["Range"]))
                            {
                                ctx.Response.StatusCode = 416;
                                ctx.Response.Close();
                                return;
                            }
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentLength64 = bodyBytes.Length;
                            await ctx.Response.OutputStream.WriteAsync(bodyBytes);
                            ctx.Response.Close();
                        }
                        else if (path == "/slow.mp4")
                        {
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentLength64 = 10_000_000;
                            var chunk = new byte[1024];
                            for (var i = 0; i < 60 && !serverCts.IsCancellationRequested; i++)
                            {
                                await ctx.Response.OutputStream.WriteAsync(chunk);
                                await ctx.Response.OutputStream.FlushAsync();
                                await Task.Delay(100);
                            }
                            ctx.Response.Close();
                        }
                        else
                        {
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentLength64 = bodyBytes.Length;
                            await ctx.Response.OutputStream.WriteAsync(bodyBytes);
                            ctx.Response.Close();
                        }
                    }
                    catch { }
                });
            }
        });

        try
        {
            var outDir = Path.Combine(_tempDir, "dl_out");
            Directory.CreateDirectory(outDir);

            // 1. P1-15: Stale oversized .part hitting HTTP 416 recovers from byte 0 and completes cleanly
            File.WriteAllBytes(Path.Combine(outDir, "Resume416.mp4.part"), new byte[99999]);
            var job416 = await dm.EnqueueAsync(new DownloadRequest
            {
                Url = "https://example.com/v1",
                DirectMediaUrl = $"http://127.0.0.1:{port}/416.mp4",
                DirectMediaExtension = "mp4",
                Title = "Resume416",
                Mode = DownloadMode.QuickMp4,
                OutputDirectory = outDir
            });

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline &&
                   dm.GetSnapshot().FirstOrDefault(j => j.Id == job416.Id)?.Status is DownloadStatus.Queued or DownloadStatus.Downloading)
            {
                await Task.Delay(50);
            }
            Assert.Equal(DownloadStatus.Completed, dm.GetSnapshot().First(j => j.Id == job416.Id).Status);

            // 2. P1-03: Direct HTTP AudioOnly (MP3) without FFmpeg MUST fail cleanly (never rename .mp4 -> .mp3)
            var jobNoFfmpeg = await dm.EnqueueAsync(new DownloadRequest
            {
                Url = "https://example.com/v2",
                DirectMediaUrl = $"http://127.0.0.1:{port}/raw.mp4",
                DirectMediaExtension = "mp4",
                Title = "NoFfmpegAudio",
                Mode = DownloadMode.AudioOnly,
                AudioFormat = AudioFormat.Mp3,
                OutputDirectory = outDir
            });
            deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline &&
                   dm.GetSnapshot().FirstOrDefault(j => j.Id == jobNoFfmpeg.Id)?.Status is DownloadStatus.Queued or DownloadStatus.Downloading)
            {
                await Task.Delay(50);
            }
            var failedJob = dm.GetSnapshot().First(j => j.Id == jobNoFfmpeg.Id);
            Assert.Equal(DownloadStatus.Failed, failedJob.Status);
            Assert.Equal("Error_MissingFfmpeg", failedJob.ErrorMessage);
            Assert.False(File.Exists(Path.Combine(outDir, "NoFfmpegAudio.mp3")));

            // 3. P1-11: RemoveAsync on active job must NEVER resurrect it in SQLite
            var slowJob = await dm.EnqueueAsync(new DownloadRequest
            {
                Url = "https://example.com/v3",
                DirectMediaUrl = $"http://127.0.0.1:{port}/slow.mp4",
                DirectMediaExtension = "mp4",
                Title = "SlowRemove",
                Mode = DownloadMode.QuickMp4,
                OutputDirectory = outDir
            });
            await Task.Delay(250);
            await dm.RemoveAsync(slowJob.Id);
            await Task.Delay(400);

            var persisted = await queueRepo.LoadAllAsync();
            Assert.DoesNotContain(persisted, j => j.Id == slowJob.Id);
        }
        finally
        {
            serverCts.Cancel();
            try { listener.Stop(); } catch { }
            await dm.ShutdownAsync();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task ThumbnailCache_CleansInFlightDictionaryForUrlsWithSpacesOrBareOrigin()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        var cache = new ThumbnailCache(_paths, http);

        _ = await cache.GetOrDownloadAsync("https://invalid.example.invalid");
        _ = await cache.GetOrDownloadAsync("https://invalid.example.invalid/my thumb.jpg");

        var field = typeof(ThumbnailCache).GetField("_inFlight", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var dict = (System.Collections.IDictionary)field.GetValue(cache)!;
        Assert.Empty(dict);
    }

    [Fact]
    public async Task RegressionFixes_VerifyQuickMp4EmbedSubsQueueUpsertSettingsNormalizeAndFallbackChain()
    {
        // 1. QuickMp4 must emit --embed-subs even if VideoContainer was left as Avi/Mov
        var quickSubReq = new DownloadRequest
        {
            Url = "https://www.youtube.com/watch?v=jNQXAC9IVRw",
            Mode = DownloadMode.QuickMp4,
            VideoContainer = VideoContainer.Avi,
            DownloadSubtitles = true,
            EmbedSubtitles = true
        };
        var quickArgs = YtDlpArgumentBuilder.BuildArguments(quickSubReq, @"C:\Downloads\vid", null, null, "medium", true);
        Assert.Contains("--embed-subs", quickArgs);

        // 2. SqliteDownloadQueueRepository UpsertAsync updates Url, PlatformId, PlatformName, ThumbnailUrl on conflict
        var factory = new SqliteConnectionFactory(_paths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        await queueRepo.InitializeAsync();
        var job = new DownloadJob
        {
            Url = "https://youtu.be/old",
            Title = "Initial",
            PlatformId = "generic",
            PlatformName = "Web",
            ThumbnailUrl = null,
            FileName = "init.mp4",
            RequestJson = "{}"
        };
        await queueRepo.UpsertAsync(job);

        job.Url = "https://www.youtube.com/watch?v=jNQXAC9IVRw";
        job.PlatformId = "youtube";
        job.PlatformName = "YouTube";
        job.ThumbnailUrl = "https://i.ytimg.com/vi/jNQXAC9IVRw/hqdefault.jpg";
        await queueRepo.UpsertAsync(job);

        var reloaded = Assert.Single(await queueRepo.LoadAllAsync());
        Assert.Equal("https://www.youtube.com/watch?v=jNQXAC9IVRw", reloaded.Url);
        Assert.Equal("youtube", reloaded.PlatformId);
        Assert.Equal("YouTube", reloaded.PlatformName);
        Assert.Equal("https://i.ytimg.com/vi/jNQXAC9IVRw/hqdefault.jpg", reloaded.ThumbnailUrl);

        // 3. SettingsService.Normalize sanitizes invalid port, preset, and accent hex while keeping valid values
        var settingsSvc = new SettingsService(_paths);
        var badSettings = AppSettings.CreateDefault();
        badSettings.BrowserCompanionPort = 80;
        badSettings.ConversionPreset = "invalid_preset";
        badSettings.AccentColorHex = "not-a-color";
        await settingsSvc.SaveAsync(badSettings);
        Assert.Equal(47291, settingsSvc.Current.BrowserCompanionPort);
        Assert.Equal("medium", settingsSvc.Current.ConversionPreset);
        Assert.Equal("#A7CCF7", settingsSvc.Current.AccentColorHex);

        badSettings.AccentColorHex = "System";
        badSettings.BrowserCompanionPort = 48000;
        badSettings.ConversionPreset = "fast";
        await settingsSvc.SaveAsync(badSettings);
        Assert.Equal("System", settingsSvc.Current.AccentColorHex);
        Assert.Equal(48000, settingsSvc.Current.BrowserCompanionPort);
        Assert.Equal("fast", settingsSvc.Current.ConversionPreset);

        // 4. MediaAnalysisService allows public fallback on non-DRM auth/empty errors, but blocks fallback on DRM
        var logger = new DiagnosticsLogger(_paths);
        using var http = new HttpClient();
        var thumbs = new ThumbnailCache(_paths, http);

        var fallbackCalled = false;
        var publicFallback = new FakeMediaExtractor("Fallback", 20, _ =>
        {
            fallbackCalled = true;
            return new MediaAnalysisResult
            {
                SourceUrl = "https://www.instagram.com/p/abc123/",
                Platform = PlatformRegistry.GetById("instagram")!,
                Title = "Public Photo",
                Items = [new MediaItemInfo { Id = "abc123", SourceUrl = "https://www.instagram.com/p/abc123/", Title = "Public Photo", MediaKind = MediaKind.Image }]
            };
        });

        var nonDrmPrimary = new FakeMediaExtractor("Primary", 10, _ =>
            throw new MediaExtractionException(DownloadErrorKind.PrivateOrProtected, "Error_PrivateOrProtected", "sent an empty media response"));
        var svcAllowFallback = new MediaAnalysisService([nonDrmPrimary, publicFallback], thumbs, logger);
        var fallbackRes = await svcAllowFallback.AnalyzeAsync("https://www.instagram.com/p/abc123/");
        Assert.True(fallbackCalled);
        Assert.Equal("Public Photo", fallbackRes.Title);

        fallbackCalled = false;
        var drmPrimary = new FakeMediaExtractor("Primary", 10, _ =>
            throw new MediaExtractionException(DownloadErrorKind.PrivateOrProtected, "Error_DrmProtected", "protected by Widevine DRM"));
        var svcBlockDrm = new MediaAnalysisService([drmPrimary, publicFallback], thumbs, logger);
        var drmEx = await Assert.ThrowsAsync<MediaExtractionException>(() => svcBlockDrm.AnalyzeAsync("https://www.instagram.com/p/abc123/"));
        Assert.Equal("Error_DrmProtected", drmEx.ResourceKey);
        Assert.False(fallbackCalled);
    }

    [Fact]
    public async Task ThreadsExtractor_DoesNotAppendIndexToSingleVideoWhenThumbnailImagesExist()
    {
        var html = """
            <html><head>
            <meta property="og:title" content="Single Video Post" />
            <meta property="og:image" content="https://cdn.example.com/poster.jpg" />
            </head><body>
            <script>
            {"video_versions":[{"url":"https:\/\/cdn.example.com\/video1.mp4"}],
             "image_versions2":{"candidates":[{"url":"https:\/\/cdn.example.com\/thumb1.jpg"}]}}
            </script>
            </body></html>
            """;

        using var http = new HttpClient(new StubHttpMessageHandler(html));
        var logger = new DiagnosticsLogger(_paths);
        var extractor = new ThreadsExtractor(http, logger);
        var uri = new Uri("https://www.threads.net/@alice/post/XYZ123");
        var platform = PlatformRegistry.Detect(uri);

        var res = await extractor.ExtractAsync(uri, platform);
        Assert.NotNull(res);
        Assert.Single(res!.Items);
        Assert.Equal("Single Video Post", res.Items[0].Title);
        Assert.DoesNotContain("(1)", res.Items[0].Title);
    }

    private sealed class FakeMediaExtractor(string name, int priority, Func<Uri, MediaAnalysisResult?> handler) : IMediaExtractor
    {
        public string Name => name;
        public int Priority => priority;
        public bool CanHandle(Uri uri, PlatformDescriptor platform) => true;
        public Task<MediaAnalysisResult?> ExtractAsync(Uri uri, PlatformDescriptor platform, CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(uri));
    }

    private sealed class StubHttpMessageHandler(string htmlBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(htmlBody, Encoding.UTF8, "text/html")
            };
            return Task.FromResult(resp);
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
        public Task RetryAllFailedAsync() => Task.CompletedTask;
        public Task MoveToTopAsync(string jobId) => Task.CompletedTask;
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync() => Task.CompletedTask;
        public Task RemoveAsync(string jobId) => Task.CompletedTask;
        public Task ClearCompletedAsync() => Task.CompletedTask;
        public void ApplySettings(AppSettings settings) { }
        public Task ShutdownAsync() => Task.CompletedTask;
    }
}
