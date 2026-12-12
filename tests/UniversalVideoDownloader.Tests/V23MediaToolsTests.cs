using ImageMagick;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Extractors;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using Xunit;

namespace UniversalVideoDownloader.Tests;

public sealed class V23MediaToolsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;
    private readonly DiagnosticsLogger _logger;

    public V23MediaToolsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "d2u_v23_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(_tempDir);
        _logger = new DiagnosticsLogger(_paths);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient Windows file lock on teardown
        }
    }

    private static string? TryFindLocalFfmpeg()
    {
        var candidate = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "down2u",
            "bin",
            "ffmpeg.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    private (DependencyManager Deps, ProcessRunner Runner, HttpClient Http) CreateLocalMediaRuntime()
    {
        var localAppPaths = new AppPaths(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "down2u"));
        var settingsService = new SettingsService(_paths);
        var runner = new ProcessRunner();
        var http = new HttpClient();
        var deps = new DependencyManager(localAppPaths, settingsService, runner, http, _logger);
        return (deps, runner, http);
    }

    private static async Task<string> CreateTestMp4Async(ProcessRunner runner, string ffmpegPath, string destPath, int durationSeconds = 3)
    {
        var res = await runner.RunBufferedAsync(
            ffmpegPath,
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", $"testsrc2=size=320x180:rate=10:duration={durationSeconds}",
                "-f", "lavfi", "-i", $"sine=frequency=440:duration={durationSeconds}",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "ultrafast",
                "-c:a", "aac", "-b:a", "96k",
                destPath
            ],
            timeout: TimeSpan.FromSeconds(30));

        Assert.True(res.ExitCode == 0 && File.Exists(destPath), $"Failed to generate synthetic test MP4: {res.StandardError}");
        return destPath;
    }

    private static string CreatePatternPng(string path, int width, int height, MagickColor baseColor, MagickColor stripeColor, int stripeStep = 16)
    {
        using var img = new MagickImage(baseColor, (uint)width, (uint)height);
        using var pixels = img.GetPixels();
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (((x / stripeStep) + (y / stripeStep)) % 2 == 0)
                {
                    pixels.SetPixel(x, y, stripeColor.ToByteArray());
                }
            }
        }
        img.Format = MagickFormat.Png;
        img.Write(path);
        return path;
    }

    // ==================== PILLAR 1.1: UNIVERSAL VIDEO CONVERTER ====================

    [Theory]
    [InlineData(CustomVideoOutputFormat.Mp4, "mp4")]
    [InlineData(CustomVideoOutputFormat.Mkv, "mkv")]
    [InlineData(CustomVideoOutputFormat.Mov, "mov")]
    [InlineData(CustomVideoOutputFormat.Avi, "avi")]
    [InlineData(CustomVideoOutputFormat.WebM, "webm")]
    [InlineData(CustomVideoOutputFormat.M4v, "m4v")]
    [InlineData(CustomVideoOutputFormat.Ts, "ts")]
    [InlineData(CustomVideoOutputFormat.Wmv, "wmv")]
    [InlineData(CustomVideoOutputFormat.Gif, "gif")]
    public void LocalMediaConverter_CustomVideo_ResolvesExpectedExtension(CustomVideoOutputFormat fmt, string expectedExt)
    {
        Assert.Equal(expectedExt, LocalMediaConverterService.GetCustomVideoExtension(fmt));
        var req = new LocalConversionRequest { Preset = LocalConversionPreset.CustomVideo, CustomVideoFormat = fmt };
        var (ext, _) = LocalMediaConverterService.ResolveOutputExtensionAndSuffix(req, probe: null);
        Assert.Equal(expectedExt, ext);
    }

    [Fact]
    public void LocalMediaConverter_CustomVideo_BuildsWebmVp9OpusAndScalingArgs()
    {
        var req = new LocalConversionRequest
        {
            InputFilePath = @"C:\media\clip.mp4",
            Preset = LocalConversionPreset.CustomVideo,
            CustomVideoFormat = CustomVideoOutputFormat.WebM,
            CustomVideoCodec = VideoCodecPreference.Vp9,
            CustomVideoCrf = 28,
            CustomVideoMaxHeight = 720,
            CustomVideoFps = 30,
            CustomVideoAudioCodec = CustomVideoAudioCodec.Opus,
            CustomVideoAudioBitrateKbps = 128
        };
        var probe = new LocalMediaProbeResult(@"C:\media\clip.mp4", "clip.mp4", 20_000_000, 60, 1920, 1080, "h264", "aac", true, true, true, Fps: 60, BitrateBps: 2_600_000);

        var args = LocalMediaConverterService.BuildFfmpegArguments(req, probe, req.InputFilePath, @"C:\media\clip_custom.webm", hwCaps: null);

        Assert.Contains("-protocol_whitelist", args);
        Assert.Contains("libvpx-vp9", args);
        Assert.Contains("-crf", args);
        Assert.Contains("34", args); // VP9 CRF scale offsets x264-equivalent by +6 (28 + 6 = 34)
        Assert.Contains("-row-mt", args);
        Assert.Contains("libopus", args);
        Assert.Contains("-r", args);
        Assert.Contains("30", args);
        Assert.Contains(args, a => a.Contains("720", StringComparison.Ordinal));
    }

    [Fact]
    public void LocalMediaConverter_CustomVideo_BuildsMkvHevcFlacAndCopyAudioModes()
    {
        var probe = new LocalMediaProbeResult(@"C:\media\clip.mov", "clip.mov", 50_000_000, 30, 1920, 1080, "h264", "aac", true, true, true, Fps: 30, BitrateBps: 12_000_000);

        var reqHevcFlac = new LocalConversionRequest
        {
            InputFilePath = probe.FilePath,
            Preset = LocalConversionPreset.CustomVideo,
            CustomVideoFormat = CustomVideoOutputFormat.Mkv,
            CustomVideoCodec = VideoCodecPreference.H265,
            CustomVideoCrf = 20,
            CustomVideoAudioCodec = CustomVideoAudioCodec.Flac,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly
        };

        var argsHevc = LocalMediaConverterService.BuildFfmpegArguments(reqHevcFlac, probe, probe.FilePath, @"C:\media\out.mkv", hwCaps: null);
        Assert.Contains("libx265", argsHevc);
        Assert.Contains("flac", argsHevc);

        var reqMuteAv1 = new LocalConversionRequest
        {
            InputFilePath = probe.FilePath,
            Preset = LocalConversionPreset.CustomVideo,
            CustomVideoFormat = CustomVideoOutputFormat.Mp4,
            CustomVideoCodec = VideoCodecPreference.Av1,
            CustomVideoCrf = 30,
            CustomVideoAudioCodec = CustomVideoAudioCodec.None
        };
        var argsAv1 = LocalMediaConverterService.BuildFfmpegArguments(reqMuteAv1, probe, probe.FilePath, @"C:\media\out.mp4", hwCaps: null);
        Assert.Contains("libsvtav1", argsAv1);
        Assert.Contains("-an", argsAv1);
        Assert.Contains("+faststart", argsAv1);
    }

    [Fact]
    public void LocalMediaConverter_CustomVideo_UsesNvencWhenAvailableAndFallsBackCleanly()
    {
        var probe = new LocalMediaProbeResult(@"C:\media\clip.mp4", "clip.mp4", 15_000_000, 30, 1920, 1080, "h264", "aac", true, true, true, Fps: 30, BitrateBps: 4_000_000);
        var nvCaps = new HardwareEncoderCapabilities(true, false, false, ["NVIDIA RTX"], HardwareAccelerationMode.NvidiaNvenc, HasHevcNvidiaNvenc: true);

        var req = new LocalConversionRequest
        {
            InputFilePath = probe.FilePath,
            Preset = LocalConversionPreset.CustomVideo,
            CustomVideoFormat = CustomVideoOutputFormat.Mp4,
            CustomVideoCodec = VideoCodecPreference.H264,
            CustomVideoCrf = 21,
            HardwareAcceleration = HardwareAccelerationMode.Auto
        };

        var gpuArgs = LocalMediaConverterService.BuildFfmpegArguments(req, probe, probe.FilePath, @"C:\media\out.mp4", nvCaps);
        Assert.Contains("h264_nvenc", gpuArgs);

        var cpuArgs = LocalMediaConverterService.BuildFfmpegArguments(req, probe, probe.FilePath, @"C:\media\out.mp4", hwCaps: null);
        Assert.Contains("libx264", cpuArgs);
    }

    [Fact]
    public async Task LocalMediaConverter_CustomVideo_RealFfmpegConvertsMp4ToMkvAndGif()
    {
        var ffmpegPath = TryFindLocalFfmpeg();
        if (ffmpegPath is null)
            return;

        var (deps, runner, http) = CreateLocalMediaRuntime();
        using (runner)
        using (http)
        {
            var srcMp4 = await CreateTestMp4Async(runner, ffmpegPath, Path.Combine(_tempDir, "source.mp4"), durationSeconds: 2);
            var hwDetector = new HardwareAccelerationDetector(runner, _logger);
            var converter = new LocalMediaConverterService(deps, hwDetector, runner, _logger);

            var mkvRes = await converter.ConvertAsync(new LocalConversionRequest
            {
                InputFilePath = srcMp4,
                OutputDirectory = _tempDir,
                Preset = LocalConversionPreset.CustomVideo,
                CustomVideoFormat = CustomVideoOutputFormat.Mkv,
                CustomVideoCodec = VideoCodecPreference.H264,
                CustomVideoCrf = 26,
                CustomVideoAudioCodec = CustomVideoAudioCodec.Copy,
                HardwareAcceleration = HardwareAccelerationMode.CpuOnly
            });

            Assert.True(mkvRes.Success, mkvRes.TechnicalDetails);
            Assert.NotNull(mkvRes.OutputFilePath);
            Assert.EndsWith(".mkv", mkvRes.OutputFilePath!, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(mkvRes.OutputFilePath));
            Assert.True(mkvRes.OutputSizeBytes > 0);

            var gifRes = await converter.ConvertAsync(new LocalConversionRequest
            {
                InputFilePath = srcMp4,
                OutputDirectory = _tempDir,
                Preset = LocalConversionPreset.CustomVideo,
                CustomVideoFormat = CustomVideoOutputFormat.Gif,
                CustomVideoMaxHeight = 180,
                CustomVideoFps = 8
            });

            Assert.True(gifRes.Success, gifRes.TechnicalDetails);
            Assert.EndsWith(".gif", gifRes.OutputFilePath!, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(gifRes.OutputFilePath));
        }
    }

    // ==================== PILLAR 1.2: SIZE ESTIMATION & PROFILES ====================

    [Fact]
    public void SizeEstimator_VideoAndImage_ProducesMonotonicRealisticEstimates()
    {
        var videoProbe = new LocalMediaProbeResult(@"C:\v.mp4", "v.mp4", 40_000_000, 60, 1920, 1080, "h264", "aac", true, true, true, Fps: 30, BitrateBps: 5_300_000);

        var estHigh = LocalMediaConverterService.EstimateOutputSize(new LocalConversionRequest
        {
            Preset = LocalConversionPreset.CustomVideo,
            CustomVideoFormat = CustomVideoOutputFormat.Mp4,
            CustomVideoCodec = VideoCodecPreference.H264,
            CustomVideoCrf = 18
        }, videoProbe);

        var estCompact = LocalMediaConverterService.EstimateOutputSize(new LocalConversionRequest
        {
            Preset = LocalConversionPreset.CustomVideo,
            CustomVideoFormat = CustomVideoOutputFormat.Mp4,
            CustomVideoCodec = VideoCodecPreference.H265,
            CustomVideoCrf = 28,
            CustomVideoMaxHeight = 720
        }, videoProbe);

        var estTarget = LocalMediaConverterService.EstimateOutputSize(new LocalConversionRequest
        {
            Preset = LocalConversionPreset.CompressCustomTargetMb,
            CustomTargetSizeMb = 15
        }, videoProbe);

        var estHalfTrim = LocalMediaConverterService.EstimateOutputSize(new LocalConversionRequest
        {
            Preset = LocalConversionPreset.LosslessTrim,
            TrimStartSeconds = 10,
            TrimEndSeconds = 40
        }, videoProbe);

        Assert.NotNull(estHigh);
        Assert.NotNull(estCompact);
        Assert.NotNull(estTarget);
        Assert.NotNull(estHalfTrim);
        Assert.True(estHigh!.EstimatedBytes > estCompact!.EstimatedBytes);
        Assert.InRange(estTarget!.EstimatedBytes, 13 * 1024 * 1024, 16 * 1024 * 1024);
        Assert.InRange(estHalfTrim!.EstimatedBytes, 18_000_000, 22_500_000);

        var imgProbe = new LocalMediaProbeResult(@"C:\photo.png", "photo.png", 4_000_000, 0, 2400, 1600, "png", string.Empty, true, false, true, IsImage: true);
        var estPng = LocalImageProcessingService.EstimateImageOutputSize(imgProbe, ImageConversionOperation.Convert, ImageFormat.Png, 90);
        var estWebpLow = LocalImageProcessingService.EstimateImageOutputSize(imgProbe, ImageConversionOperation.Convert, ImageFormat.WebP, 60);
        var estTargetKb = LocalImageProcessingService.EstimateImageOutputSize(imgProbe, ImageConversionOperation.Compress, ImageFormat.Jpg, 85, targetSizeKb: 250);

        Assert.NotNull(estPng);
        Assert.NotNull(estWebpLow);
        Assert.NotNull(estTargetKb);
        Assert.True(estPng!.EstimatedBytes > estWebpLow!.EstimatedBytes);
        Assert.True(estTargetKb!.EstimatedBytes <= 250 * 1024);
    }

    [Fact]
    public async Task ProfilesAndSettingsBackup_CrudExportImportAndV205BackwardCompat()
    {
        var connFactory = new SqliteConnectionFactory(_paths);
        var repo = new SqliteMediaProfileRepository(connFactory);
        var profileService = new ProfileService(repo, _logger);
        await profileService.InitializeAsync();

        var dlConfig = new DownloadProfileConfig
        {
            Mode = DownloadMode.AudioOnly,
            AudioFormat = AudioFormat.Flac,
            PreserveOriginalAudioQuality = true,
            NormalizeAudio = true,
            LoudnessTargetLufs = -16.0
        };

        var created = await profileService.SaveProfileAsync(new MediaProfile
        {
            Name = "Podcast Master FLAC",
            Scope = MediaProfileScope.Download,
            ConfigJson = ProfileService.SerializeConfig(dlConfig)
        });

        Assert.False(string.IsNullOrWhiteSpace(created.Id));
        var downloadProfiles = await profileService.GetProfilesAsync(MediaProfileScope.Download);
        Assert.Single(downloadProfiles);
        var restoredCfg = ProfileService.DeserializeConfig<DownloadProfileConfig>(downloadProfiles[0].ConfigJson);
        Assert.NotNull(restoredCfg);
        Assert.Equal(AudioFormat.Flac, restoredCfg!.AudioFormat);
        Assert.Equal(-16.0, restoredCfg.LoudnessTargetLufs);

        // Update existing profile
        created.Name = "Podcast Master HQ";
        var updated = await profileService.SaveProfileAsync(created);
        Assert.Equal(created.Id, updated.Id);
        Assert.Equal("Podcast Master HQ", (await profileService.GetProfilesAsync(MediaProfileScope.Download))[0].Name);

        // Export Settings + Profiles (v2.3 envelope)
        var settingsService = new SettingsService(_paths, profileService);
        var s = await settingsService.LoadAsync();
        s.MaxConcurrentDownloads = 4;
        await settingsService.SaveAsync(s);

        var backupPath = Path.Combine(_tempDir, "backup_v23.json");
        await settingsService.ExportToFileAsync(backupPath, includeProfiles: true);
        var backupJson = await File.ReadAllTextAsync(backupPath);
        Assert.Contains("schemaVersion", backupJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Podcast Master HQ", backupJson, StringComparison.Ordinal);

        // Delete profile and import backup -> profile should be restored
        Assert.True(await profileService.DeleteProfileAsync(created.Id));
        Assert.Empty(await profileService.GetProfilesAsync(MediaProfileScope.Download));

        var imported = await settingsService.ImportFromFileAsync(backupPath);
        Assert.Equal(4, imported.MaxConcurrentDownloads);
        var restoredProfiles = await profileService.GetProfilesAsync(MediaProfileScope.Download);
        Assert.Single(restoredProfiles);
        Assert.Equal("Podcast Master HQ", restoredProfiles[0].Name);

        // Backward compatibility with legacy v2.0.5 flat JSON settings backup
        var legacyPath = Path.Combine(_tempDir, "legacy_v205.json");
        await File.WriteAllTextAsync(legacyPath, """{"Language":"en-US","MaxConcurrentDownloads":2,"DefaultAudioFormat":"Mp3"}""");
        var legacyImported = await settingsService.ImportFromFileAsync(legacyPath);
        Assert.Equal("en-US", legacyImported.Language);
        Assert.Equal(2, legacyImported.MaxConcurrentDownloads);
    }

    // ==================== PILLAR 1.3: HLS (.m3u8) & REFERER SECURITY ====================

    [Theory]
    [InlineData("https://cdn.example.com/live/master.m3u8", true)]
    [InlineData("https://cdn.example.com/hls/playlist.m3u8?token=abc123&expires=99999", true)]
    [InlineData("https://cdn.example.com/hls/index.M3U?sig=xyz", true)]
    [InlineData("https://cdn.example.com/video/clip.mp4", false)]
    public void HlsStreamHelper_DetectsHlsUrlsWithQueryStrings(string url, bool expected)
    {
        Assert.Equal(expected, HlsStreamHelper.IsHlsUrl(url));
    }

    [Theory]
    [InlineData("application/vnd.apple.mpegurl", true)]
    [InlineData("application/x-mpegURL; charset=utf-8", true)]
    [InlineData("audio/mpegurl", true)]
    [InlineData("video/mp4", false)]
    public void HlsStreamHelper_DetectsHlsContentType(string contentType, bool expected)
    {
        Assert.Equal(expected, HlsStreamHelper.IsHlsContentType(contentType));
    }

    [Fact]
    public void HlsStreamHelper_DetectsDrmManifestMarkers()
    {
        const string sampleAes = "#EXTM3U\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://fairplay.example.com\"\n";
        const string cleanHls = "#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:6.0,\nseg001.ts\n";

        Assert.True(HlsStreamHelper.ContainsDrmMarker(sampleAes));
        Assert.False(HlsStreamHelper.ContainsDrmMarker(cleanHls));
    }

    [Theory]
    [InlineData("https://example.com/watch/123", true)]
    [InlineData("http://media.example.org/player?id=7", true)]
    [InlineData("", false)] // empty string is not a valid Referer URI (callers guard optional empty input)
    [InlineData("https://user:pass@example.com/page", false)] // embedded credentials blocked
    [InlineData("http://127.0.0.1/internal", false)] // loopback blocked
    [InlineData("http://192.168.1.50/lan", false)] // private IP blocked
    [InlineData("http://localhost:8080/page", false)] // localhost blocked
    [InlineData("file:///C:/Windows/win.ini", false)] // non-HTTP scheme blocked
    [InlineData("https://example.com/page\r\nX-Injected: evil", false)] // CRLF blocked
    public void UrlValidator_ValidateReferer_EnforcesSecurityRules(string referer, bool shouldBeValid)
    {
        var result = UrlValidator.ValidateReferer(referer);
        Assert.Equal(shouldBeValid, result.IsValid);
    }

    [Fact]
    public void YtDlpArguments_HlsAndReferer_AddsConcurrentFragmentsAndValidatesReferer()
    {
        var req = new DownloadRequest
        {
            Url = "https://cdn.example.com/stream/master.m3u8?token=secret_tok_999",
            IsHlsStream = true,
            RefererUrl = "https://portal.example.com/lesson/42",
            Mode = DownloadMode.Video,
            VideoContainer = VideoContainer.Mp4
        };

        var args = YtDlpArgumentBuilder.BuildArguments(req, @"C:\Downloads\lesson", null, null, "fast", true);
        Assert.Contains("--concurrent-fragments", args);
        Assert.Contains("4", args);
        Assert.Equal("8", args[args.ToList().IndexOf("--fragment-retries") + 1]);
        Assert.Contains("--referer", args);
        Assert.Equal("https://portal.example.com/lesson/42", args[args.ToList().IndexOf("--referer") + 1]);

        // Malicious private-IP referer must NOT be injected
        var badReq = new DownloadRequest
        {
            Url = req.Url,
            IsHlsStream = true,
            RefererUrl = "http://127.0.0.1/admin",
            Mode = DownloadMode.Video,
            VideoContainer = VideoContainer.Mp4
        };
        var badArgs = YtDlpArgumentBuilder.BuildArguments(badReq, @"C:\Downloads\lesson", null, null, "fast", true);
        Assert.DoesNotContain("--referer", badArgs);

        // DumpJson helper also passes validated referer
        var dumpArgs = YtDlpExtractor.BuildDumpJsonArguments(req.Url, "https://portal.example.com/lesson/42");
        Assert.Contains("--referer", dumpArgs);
        Assert.Contains("https://portal.example.com/lesson/42", dumpArgs);
    }

    [Fact]
    public async Task ErrorClassifierAndDiagnosticsLogger_HandlesDrmExpiredTokensAndRedactsReferer()
    {
        var drm = ErrorClassifier.Classify("ERROR: FairPlay SAMPLE-AES stream is DRM protected");
        Assert.Equal(DownloadErrorKind.PrivateOrProtected, drm.Kind);
        Assert.Equal("Error_DrmProtected", drm.ResourceKey);

        var expired = ErrorClassifier.Classify("HTTP Error 403: URL signature expired for https://cdn.example.com/a.m3u8?hdnts=exp=123~hmac=deadbeef");
        Assert.Equal(DownloadErrorKind.AccessRestricted, expired.Kind);
        Assert.DoesNotContain("deadbeef", expired.SanitizedTechnicalDetails, StringComparison.OrdinalIgnoreCase);

        _logger.Info("HlsTest", "--referer https://private.example.com/page?token=abc123 Referer: https://other.example.com/secret");
        var redacted = await _logger.ReadRecentLogsAsync();
        Assert.DoesNotContain("private.example.com", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("other.example.com", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[redacted]", redacted, StringComparison.OrdinalIgnoreCase);
    }

    // ==================== PILLAR 2.2: BATCH FRAME EXTRACTION ====================

    [Fact]
    public void LocalMediaConverter_BuildBatchFrameExtractionArguments_CoversModesAndSafetyCap()
    {
        var reqInterval = new BatchFrameExtractionRequest
        {
            InputFilePath = @"C:\v.mp4",
            Mode = FrameExtractionMode.EveryNSeconds,
            IntervalSeconds = 2.5,
            ImageFormat = FrameOutputImageFormat.WebP,
            MaxFramesLimit = 150
        };
        var argsInt = LocalMediaConverterService.BuildBatchFrameExtractionArguments(reqInterval, reqInterval.InputFilePath, @"C:\out\frame_%04d.webp");
        Assert.Contains("-protocol_whitelist", argsInt);
        Assert.Contains(argsInt, a => a.Contains("fps=1/2.5", StringComparison.Ordinal));
        Assert.Equal("150", argsInt[argsInt.ToList().IndexOf("-frames:v") + 1]);

        var reqRange = new BatchFrameExtractionRequest
        {
            InputFilePath = @"C:\v.mp4",
            Mode = FrameExtractionMode.TimeRange,
            StartSeconds = 5,
            EndSeconds = 12,
            IntervalSeconds = 1,
            ImageFormat = FrameOutputImageFormat.Jpg,
            MaxFramesLimit = 5000 // must be clamped to 1000
        };
        var argsRange = LocalMediaConverterService.BuildBatchFrameExtractionArguments(reqRange, reqRange.InputFilePath, @"C:\out\frame_%04d.jpg");
        Assert.Equal("5", argsRange[argsRange.ToList().IndexOf("-ss") + 1]);
        Assert.Equal("7", argsRange[argsRange.ToList().IndexOf("-t") + 1]);
        Assert.Equal("1000", argsRange[argsRange.ToList().IndexOf("-frames:v") + 1]);
    }

    [Fact]
    public async Task LocalMediaConverter_ExtractFramesBatchAsync_ExtractsPngSubfolderAndRespectsCap()
    {
        var ffmpegPath = TryFindLocalFfmpeg();
        if (ffmpegPath is null)
            return;

        var (deps, runner, http) = CreateLocalMediaRuntime();
        using (runner)
        using (http)
        {
            var srcMp4 = await CreateTestMp4Async(runner, ffmpegPath, Path.Combine(_tempDir, "frames_src.mp4"), durationSeconds: 3);
            var hwDetector = new HardwareAccelerationDetector(runner, _logger);
            var converter = new LocalMediaConverterService(deps, hwDetector, runner, _logger);

            var res = await converter.ExtractFramesBatchAsync(new BatchFrameExtractionRequest
            {
                InputFilePath = srcMp4,
                OutputDirectory = _tempDir,
                Mode = FrameExtractionMode.FramesPerSecond,
                FramesPerSecond = 2,
                ImageFormat = FrameOutputImageFormat.Png,
                MaxFramesLimit = 4,
                CreateSubfolder = true
            });

            Assert.True(res.Success, res.TechnicalDetails);
            Assert.NotNull(res.OutputDirectory);
            Assert.True(Directory.Exists(res.OutputDirectory));
            Assert.Equal(4, res.FrameCount);
            Assert.True(res.ReachedSafetyLimit);
            Assert.All(res.ExtractedFiles, f => Assert.True(File.Exists(f) && f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)));
        }
    }

    // ==================== PILLAR 2.3: IMAGE SEQUENCE -> GIF / WEBP ====================

    [Fact]
    public async Task LocalImageProcessing_CreateAnimationFromImagesAsync_GeneratesMultiFrameGifAndWebp()
    {
        var img1 = CreatePatternPng(Path.Combine(_tempDir, "f1.png"), 120, 80, MagickColors.Red, MagickColors.White);
        var img2 = CreatePatternPng(Path.Combine(_tempDir, "f2.png"), 120, 80, MagickColors.Blue, MagickColors.Yellow);
        var img3 = CreatePatternPng(Path.Combine(_tempDir, "f3.png"), 160, 120, MagickColors.Green, MagickColors.Black);

        var imageService = new LocalImageProcessingService(_logger);

        var gifRes = await imageService.CreateAnimationFromImagesAsync(new ImageSequenceAnimationRequest
        {
            InputFilePaths = [img1, img2, img3],
            OutputDirectory = _tempDir,
            OutputFileName = "demo_anim",
            OutputFormat = ImageFormat.Gif,
            Fps = 6,
            MaxWidth = 100,
            LoopCount = 0,
            OptimizePalette = true
        });

        Assert.True(gifRes.Success, gifRes.TechnicalDetails);
        Assert.NotNull(gifRes.OutputFilePath);
        Assert.EndsWith(".gif", gifRes.OutputFilePath!, StringComparison.OrdinalIgnoreCase);
        using (var verifyGif = new MagickImageCollection(gifRes.OutputFilePath!))
        {
            Assert.Equal(3, verifyGif.Count);
            Assert.True(verifyGif[0].Width <= 100);
        }

        var webpRes = await imageService.CreateAnimationFromImagesAsync(new ImageSequenceAnimationRequest
        {
            InputFilePaths = [img1, img2, img3],
            OutputDirectory = _tempDir,
            OutputFileName = "demo_anim_webp",
            OutputFormat = ImageFormat.WebP,
            Fps = 10,
            MaxWidth = 120,
            LoopCount = 2
        });

        Assert.True(webpRes.Success, webpRes.TechnicalDetails);
        Assert.EndsWith(".webp", webpRes.OutputFilePath!, StringComparison.OrdinalIgnoreCase);
        using (var verifyWebp = new MagickImageCollection(webpRes.OutputFilePath!))
        {
            Assert.Equal(3, verifyWebp.Count);
        }
    }

    // ==================== PILLAR 2.4: METADATA EDITOR & PRIVACY STRIP ====================

    [Fact]
    public async Task AudioMetadataService_UpdateTags_UpdatesTextTagsAndRemovesCoverArt()
    {
        var ffmpegPath = TryFindLocalFfmpeg();
        if (ffmpegPath is null)
            return;

        using var runner = new ProcessRunner();
        var mp3Path = Path.Combine(_tempDir, "song.mp3");
        var gen = await runner.RunBufferedAsync(
            ffmpegPath,
            ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-c:a", "libmp3lame", "-b:a", "128k", mp3Path],
            timeout: TimeSpan.FromSeconds(20));
        Assert.True(gen.ExitCode == 0 && File.Exists(mp3Path));

        var coverPath = CreatePatternPng(Path.Combine(_tempDir, "cover.png"), 64, 64, MagickColors.Purple, MagickColors.White);
        var coverBytes = await File.ReadAllBytesAsync(coverPath);
        var audioMeta = new AudioMetadataService(_logger);

        Assert.True(audioMeta.UpdateTags(mp3Path, new AudioTagMetadata
        {
            Title = "Midnight Drive",
            Artist = "Synth Artist",
            Album = "Neon Nights",
            Year = 2026,
            Genre = "Synthwave",
            TrackNumber = 3,
            TrackCount = 10,
            Comment = "Edited locally",
            CoverArtBytes = coverBytes,
            CoverArtMimeType = "image/png"
        }));

        var tags1 = audioMeta.ReadTags(mp3Path);
        Assert.NotNull(tags1);
        Assert.Equal("Midnight Drive", tags1!.Title);
        Assert.Equal("Synth Artist", tags1.Artist);
        Assert.Equal("Neon Nights", tags1.Album);
        Assert.Equal(2026, tags1.Year);
        Assert.Equal("Synthwave", tags1.Genre);
        Assert.Equal(3, tags1.TrackNumber);
        Assert.NotNull(tags1.CoverArtBytes);
        Assert.NotEmpty(tags1.CoverArtBytes!);

        // Remove cover art explicitly
        Assert.True(audioMeta.UpdateTags(mp3Path, new AudioTagMetadata { Title = "Midnight Drive" }, removeCoverArt: true));
        var tags2 = audioMeta.ReadTags(mp3Path);
        Assert.NotNull(tags2);
        Assert.Null(tags2!.CoverArtBytes);
    }

    [Fact]
    public async Task VideoMetadataService_BuildArgsAndLosslessRoundtrip()
    {
        var meta = new VideoTagMetadata
        {
            Title = "Demo Clip\nLine2",
            Artist = "down2u",
            Album = "Tests",
            Year = "2026",
            Genre = "Tutorial",
            Comment = "Lossless copy"
        };

        var args = VideoMetadataService.BuildWriteMetadataArguments(@"C:\in.mp4", @"C:\out.mp4", meta);
        Assert.Contains("-c", args);
        Assert.Contains("copy", args);
        Assert.Contains("+faststart", args);
        Assert.Contains("title=Demo Clip Line2", args);

        var ffmpegPath = TryFindLocalFfmpeg();
        if (ffmpegPath is null)
            return;

        var (deps, runner, http) = CreateLocalMediaRuntime();
        using (runner)
        using (http)
        {
            var srcMp4 = await CreateTestMp4Async(runner, ffmpegPath, Path.Combine(_tempDir, "meta_src.mp4"), durationSeconds: 2);
            var videoMetaService = new VideoMetadataService(deps, runner, _logger);

            // Default overwriteOriginal=false -> preserves original and writes new copy
            var writeRes = await videoMetaService.WriteTagsAsync(srcMp4, meta, overwriteOriginal: false, outputDirectory: _tempDir);
            Assert.True(writeRes.Success, writeRes.TechnicalDetails);
            Assert.NotNull(writeRes.OutputFilePath);
            Assert.NotEqual(Path.GetFullPath(srcMp4), Path.GetFullPath(writeRes.OutputFilePath!));

            var readBack = await videoMetaService.ReadTagsAsync(writeRes.OutputFilePath!);
            Assert.NotNull(readBack);
            Assert.Equal("Demo Clip Line2", readBack!.Title);
            Assert.Equal("down2u", readBack.Artist);
            Assert.Equal("2026", readBack.Year);
        }
    }

    [Fact]
    public async Task LocalImageProcessing_InspectAndStripExifMetadata_RemovesSensitiveCameraAndGpsTags()
    {
        var jpgWithExif = Path.Combine(_tempDir, "exif_photo.jpg");
        using (var img = new MagickImage(MagickColors.SteelBlue, 128, 96))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Make, "TestCameraCorp");
            exif.SetValue(ExifTag.Model, "Cam-X100");
            exif.SetValue(ExifTag.Software, "SecretEditor 1.0");
            exif.SetValue(ExifTag.GPSLatitudeRef, "N");
            img.SetProfile(exif);
            img.Format = MagickFormat.Jpeg;
            img.Write(jpgWithExif);
        }

        var imageService = new LocalImageProcessingService(_logger);
        var before = await imageService.InspectImageMetadataAsync(jpgWithExif);
        Assert.NotNull(before);
        Assert.True(before!.HasExif);
        Assert.True(before.HasSensitiveLocationOrCameraData);
        Assert.Contains(before.Entries, e => e.TagName.Equals("Make", StringComparison.OrdinalIgnoreCase) && e.IsSensitive);

        // Strip preserving original file by default
        var stripRes = await imageService.StripImageMetadataAsync(jpgWithExif, outputDirectory: _tempDir, overwriteOriginal: false);
        Assert.True(stripRes.Success, stripRes.TechnicalDetails);
        Assert.NotNull(stripRes.OutputFilePath);
        Assert.NotEqual(Path.GetFullPath(jpgWithExif), Path.GetFullPath(stripRes.OutputFilePath!));

        var after = await imageService.InspectImageMetadataAsync(stripRes.OutputFilePath!);
        Assert.NotNull(after);
        Assert.False(after!.HasExif);
        Assert.False(after.HasSensitiveLocationOrCameraData);
        Assert.Empty(after.Entries);
    }

    // ==================== PILLAR 2.5: BATCH RENAMER ====================

    [Fact]
    public void BatchRenameEngine_ExpandsTokensAppliesCaseAndDetectsCollisionsAndBadRegex()
    {
        var items = new[]
        {
            new BatchRenameFileMetadata(@"C:\pics\vacation_01.jpg", new DateTime(2026, 4, 10), 1920, 1080, null, null),
            new BatchRenameFileMetadata(@"C:\pics\vacation_02.jpg", new DateTime(2026, 4, 11), 3840, 2160, null, null)
        };

        var opts = new BatchRenameOptions
        {
            Pattern = "{index}_{name}_{width}x{height}_{date}",
            Prefix = "trip_",
            StartIndex = 1,
            IndexPadding = 3,
            FindText = "vacation_",
            ReplaceText = "rio_",
            CaseMode = BatchRenameCaseMode.Lowercase
        };

        var preview = BatchRenameEngine.ComputePreview(items, opts);
        Assert.Equal(2, preview.Count);
        Assert.Equal("trip_001_rio_01_1920x1080_2026-04-10.jpg", preview[0].ProposedFileName);
        Assert.Equal("trip_002_rio_02_3840x2160_2026-04-11.jpg", preview[1].ProposedFileName);
        Assert.All(preview, p => Assert.False(p.HasConflict));

        // Collision detection when two files map to the same name
        var colliding = BatchRenameEngine.ComputePreview(items, new BatchRenameOptions { Pattern = "same_name" });
        Assert.All(colliding, p => Assert.True(p.HasConflict));

        // Invalid regex must be cleanly reported without crashing
        var badRegex = BatchRenameEngine.ComputePreview(items, new BatchRenameOptions
        {
            Pattern = "{name}",
            FindText = "[unclosed(",
            UseRegex = true
        });
        Assert.All(badRegex, p => Assert.Equal("InvalidRegex", p.ErrorCode));

        // ConverterProfileConfig JSON roundtrip check
        var convCfg = new ConverterProfileConfig
        {
            Category = MediaCategory.Video,
            Preset = LocalConversionPreset.CustomVideo,
            CustomVideoFormat = CustomVideoOutputFormat.WebM,
            CustomVideoCodec = VideoCodecPreference.Vp9,
            CustomVideoCrf = 24,
            CustomVideoMaxHeight = 1080,
            CustomVideoFps = 60
        };
        var convRestored = ProfileService.DeserializeConfig<ConverterProfileConfig>(ProfileService.SerializeConfig(convCfg));
        Assert.NotNull(convRestored);
        Assert.Equal(CustomVideoOutputFormat.WebM, convRestored!.CustomVideoFormat);
        Assert.Equal(VideoCodecPreference.Vp9, convRestored.CustomVideoCodec);
        Assert.Equal(60, convRestored.CustomVideoFps);
    }

    [Fact]
    public async Task BatchRenameService_SupportsCyclicSwapAndFullUndo()
    {
        var dir = Path.Combine(_tempDir, "rename_box");
        Directory.CreateDirectory(dir);
        var f1 = Path.Combine(dir, "clip_01.txt");
        var f2 = Path.Combine(dir, "clip_02.txt");
        await File.WriteAllTextAsync(f1, "FIRST");
        await File.WriteAllTextAsync(f2, "SECOND");

        var audioMeta = new AudioMetadataService(_logger);
        var renameService = new BatchRenameService(audioMeta, _logger);

        // Chained shift: clip_01 -> clip_02, clip_02 -> clip_03 (would fail naive single-phase move!)
        var preview = await renameService.BuildPreviewAsync(
            [f1, f2],
            new BatchRenameOptions { Pattern = "clip_{index}", StartIndex = 2, IndexPadding = 2 });

        Assert.Equal(2, preview.Count);
        Assert.All(preview, p => Assert.False(p.HasConflict));
        Assert.Equal("clip_02.txt", preview[0].ProposedFileName);
        Assert.Equal("clip_03.txt", preview[1].ProposedFileName);

        var exec = await renameService.ExecuteAsync(preview);
        Assert.True(exec.Success, exec.ErrorMessage);
        Assert.Equal(2, exec.RenamedCount);
        Assert.True(renameService.CanUndo);
        Assert.Equal("FIRST", await File.ReadAllTextAsync(Path.Combine(dir, "clip_02.txt")));
        Assert.Equal("SECOND", await File.ReadAllTextAsync(Path.Combine(dir, "clip_03.txt")));
        Assert.False(File.Exists(f1));

        // Undo restores exact original names and contents
        var undo = await renameService.UndoLastBatchAsync();
        Assert.True(undo.Success, undo.ErrorMessage);
        Assert.Equal(2, undo.RenamedCount);
        Assert.False(renameService.CanUndo);
        Assert.Equal("FIRST", await File.ReadAllTextAsync(f1));
        Assert.Equal("SECOND", await File.ReadAllTextAsync(f2));
    }

    // ==================== PILLAR 2.6: DUPLICATE FINDER ====================

    [Fact]
    public async Task DuplicateFinderService_ExactMode_FindsSha256MatchesWithZeroFalsePositives()
    {
        var scanDir = Path.Combine(_tempDir, "dup_exact");
        Directory.CreateDirectory(scanDir);

        var payloadA = new byte[150_000]; // > 128 KB so head+tail partial hash & full SHA-256 both exercise
        new Random(42).NextBytes(payloadA);
        var payloadB = (byte[])payloadA.Clone();
        payloadB[75_000] ^= 0xFF; // Same size, identical first 64KB and last 64KB, differs in the middle!

        await File.WriteAllBytesAsync(Path.Combine(scanDir, "a1.bin"), payloadA);
        await File.WriteAllBytesAsync(Path.Combine(scanDir, "a2_copy.bin"), payloadA);
        await File.WriteAllBytesAsync(Path.Combine(scanDir, "b_diff_middle.bin"), payloadB);
        await File.WriteAllBytesAsync(Path.Combine(scanDir, "c_other.bin"), new byte[1234]);

        var finder = new DuplicateFinderService(_logger);
        var res = await finder.ScanAsync([scanDir], DuplicateScanMode.ExactHash, includeSubfolders: true);

        Assert.Equal(4, res.TotalFilesScanned);
        Assert.Single(res.Groups);
        var grp = res.Groups[0];
        Assert.Equal(2, grp.Files.Count);
        Assert.Equal(payloadA.Length, grp.ReclaimableBytes);
        Assert.DoesNotContain(grp.Files, f => f.FileName == "b_diff_middle.bin");
    }

    [Fact]
    public async Task DuplicateFinderService_SimilarImagesMode_GroupsResizedRecompressedCopyAndExcludesDistinct()
    {
        var scanDir = Path.Combine(_tempDir, "dup_similar");
        Directory.CreateDirectory(scanDir);

        // Rich gradient image so dHash has strong non-zero horizontal structure
        var origPath = Path.Combine(scanDir, "scene_orig.png");
        using (var img = new MagickImage(MagickColors.Black, 320, 240))
        {
            using var px = img.GetPixels();
            for (var y = 0; y < 240; y++)
            {
                for (var x = 0; x < 320; x++)
                {
                    var lum = (byte)((Math.Sin(x / 25.0) * 0.5 + 0.5) * 180 + (y / 240.0) * 70);
                    px.SetPixel(x, y, [lum, (byte)(lum / 2), (byte)(255 - lum)]);
                }
            }
            img.Write(origPath);

            // Resized & JPEG-recompressed copy of the same visual scene
            using var resized = img.Clone();
            resized.Resize(160, 120);
            resized.Quality = 75;
            resized.Format = MagickFormat.Jpeg;
            resized.Write(Path.Combine(scanDir, "scene_small.jpg"));
        }

        // Completely inverted horizontal gradient -> very different dHash
        var distinctPath = Path.Combine(scanDir, "distinct.png");
        using (var diff = new MagickImage(MagickColors.White, 320, 240))
        {
            using var px = diff.GetPixels();
            for (var y = 0; y < 240; y++)
            {
                for (var x = 0; x < 320; x++)
                {
                    var lum = (byte)(255 - ((Math.Sin(x / 25.0) * 0.5 + 0.5) * 180 + (y / 240.0) * 70));
                    px.SetPixel(x, y, [lum, lum, lum]);
                }
            }
            diff.Write(distinctPath);
        }

        var finder = new DuplicateFinderService(_logger);
        var res = await finder.ScanAsync([scanDir], DuplicateScanMode.SimilarImages, includeSubfolders: false, similarityThresholdPercent: 85.0);

        Assert.Equal(3, res.TotalFilesScanned);
        Assert.Single(res.Groups);
        Assert.Equal(2, res.Groups[0].Files.Count);
        Assert.Contains(res.Groups[0].Files, f => f.FileName == "scene_orig.png");
        Assert.Contains(res.Groups[0].Files, f => f.FileName == "scene_small.jpg");
        Assert.DoesNotContain(res.Groups[0].Files, f => f.FileName == "distinct.png");
    }

    // ==================== PILLAR 3.2: EXPLORER --compress CLI & IPC ====================

    [Fact]
    public void LaunchArgumentsParser_CompressCliAndIpcRoundtrip()
    {
        var cli = LaunchArgumentsParser.ParseCliArgs(["--compress", @"C:\Videos\clip.mp4"]);
        Assert.Equal(LaunchActionKind.CompressFiles, cli.Kind);
        Assert.NotNull(cli.FilePaths);
        Assert.Single(cli.FilePaths!);
        Assert.Equal(@"C:\Videos\clip.mp4", cli.FilePaths![0]);

        var cliEquals = LaunchArgumentsParser.ParseCliArgs([@"--compress=C:\Videos\big.mkv"]);
        Assert.Equal(LaunchActionKind.CompressFiles, cliEquals.Kind);
        Assert.Equal(@"C:\Videos\big.mkv", cliEquals.FilePaths![0]);

        var serialized = LaunchArgumentsParser.SerializeIpcPayload(cli);
        Assert.StartsWith("COMPRESS|", serialized, StringComparison.Ordinal);

        var parsedBack = LaunchArgumentsParser.ParseIpcPayload(serialized);
        Assert.Equal(LaunchActionKind.CompressFiles, parsedBack.Kind);
        Assert.Equal(@"C:\Videos\clip.mp4", parsedBack.FilePaths![0]);
    }
}
