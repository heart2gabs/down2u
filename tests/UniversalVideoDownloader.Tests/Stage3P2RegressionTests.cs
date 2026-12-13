using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ImageMagick;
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

/// <summary>
/// Regression tests for Stage 3 (P2) audit findings (16 items in exact FIX_PLAN.md order).
/// </summary>
public sealed class Stage3P2RegressionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;

    public Stage3P2RegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "uvd-stage3-p2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(Path.Combine(_tempDir, "appdata"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static byte[] CreateValidPngBytes(int width, int height, MagickColor color)
    {
        using var img = new MagickImage(color, (uint)width, (uint)height);
        img.Format = MagickFormat.Png;
        return img.ToByteArray();
    }

    // ==================== BUG-018: Direct HTTP monotonic speed throttling ====================

    [Fact]
    public async Task Bug018_DirectHttpSpeedLimit_EnforcesBudgetAcrossRatesSizesAndCancellation()
    {
        // Chunk-size sizing contract across low and high rates
        Assert.Equal(65536, DownloadManager.ComputeDirectReadChunkSize(0));
        Assert.Equal(1024, DownloadManager.ComputeDirectReadChunkSize(2 * 1024));
        Assert.Equal(2048, DownloadManager.ComputeDirectReadChunkSize(16 * 1024));
        Assert.Equal(16384, DownloadManager.ComputeDirectReadChunkSize(128 * 1024));

        var smallPayload = new byte[4 * 1024];     // 4 KiB (< 64 KiB) -> at 2 KiB/s must take ~2.0 s (not < 1s!)
        var medPayload = new byte[32 * 1024];      // 32 KiB (< 64 KiB) -> at 16 KiB/s must take ~2.0 s
        var largePayload = new byte[128 * 1024];   // 128 KiB (> 64 KiB) -> at 128 KiB/s must take ~1.0 s
        new Random(42).NextBytes(smallPayload);
        new Random(43).NextBytes(medPayload);
        new Random(44).NextBytes(largePayload);

        var outDir = Path.Combine(_tempDir, "bug018_out");
        Directory.CreateDirectory(outDir);

        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        var cfg = await settings.LoadAsync();
        cfg.AutoRetryAttempts = 0;
        cfg.MaxConcurrentDownloads = 2;

        using var runner = new ProcessRunner();
        using var http = new HttpClient(new Bug018SpeedMockHandler(smallPayload, medPayload, largePayload));
        var deps = new DependencyManager(_paths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var factory = new SqliteConnectionFactory(_paths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        await queueRepo.InitializeAsync();
        await historyRepo.InitializeAsync();

        var dm = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, new ThumbnailCache(_paths, http), runner, http, logger);
        await dm.InitializeAndRestoreQueueAsync();

        async Task<(DownloadJob Job, double ElapsedSeconds)> RunCaseAsync(string path, int limitKbps, string title)
        {
            var sw = Stopwatch.StartNew();
            var job = await dm.EnqueueAsync(new DownloadRequest
            {
                Url = $"https://example.org/{path}",
                DirectMediaUrl = $"https://example.org/{path}",
                DirectMediaExtension = "mp4",
                Mode = DownloadMode.QuickMp4,
                MediaKind = MediaKind.Video,
                Title = title,
                OutputDirectory = outDir,
                SpeedLimitKbps = limitKbps,
                DuplicatePolicy = DuplicateFilePolicy.AutoRename
            });

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var cur = dm.GetSnapshot().First(j => j.Id == job.Id);
                if (cur.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled)
                {
                    sw.Stop();
                    return (cur, sw.Elapsed.TotalSeconds);
                }
                await Task.Delay(30);
            }
            throw new TimeoutException($"Job {title} did not finish in time.");
        }

        // 1. 4 KiB at 2 KiB/s -> expected ~2.0 s (must settle full debt including final read, never < 1.7s)
        var (job2k, elapsed2k) = await RunCaseAsync("small", 2, "speed_2k");
        Assert.Equal(DownloadStatus.Completed, job2k.Status);
        Assert.InRange(elapsed2k, 1.70, 4.50);
        Assert.Equal(smallPayload, File.ReadAllBytes(job2k.OutputFilePath!));

        // 2. 32 KiB at 16 KiB/s -> expected ~2.0 s
        var (job16k, elapsed16k) = await RunCaseAsync("med", 16, "speed_16k");
        Assert.Equal(DownloadStatus.Completed, job16k.Status);
        Assert.InRange(elapsed16k, 1.70, 4.50);
        Assert.Equal(medPayload, File.ReadAllBytes(job16k.OutputFilePath!));

        // 3. 128 KiB (> 64 KiB) at 128 KiB/s -> expected ~1.0 s
        var (job128k, elapsed128k) = await RunCaseAsync("large", 128, "speed_128k");
        Assert.Equal(DownloadStatus.Completed, job128k.Status);
        Assert.InRange(elapsed128k, 0.80, 3.00);
        Assert.Equal(largePayload, File.ReadAllBytes(job128k.OutputFilePath!));

        // 4. Cancellation while waiting in bandwidth throttle MUST return promptly (not wait 16s for 32 KiB @ 2 KiB/s!)
        var cancelSw = Stopwatch.StartNew();
        var slowJob = await dm.EnqueueAsync(new DownloadRequest
        {
            Url = "https://example.org/med",
            DirectMediaUrl = "https://example.org/med",
            DirectMediaExtension = "mp4",
            Mode = DownloadMode.QuickMp4,
            MediaKind = MediaKind.Video,
            Title = "speed_cancel_mid_wait",
            OutputDirectory = outDir,
            SpeedLimitKbps = 2,
            DuplicatePolicy = DuplicateFilePolicy.AutoRename
        });

        await Task.Delay(350);
        await dm.CancelAsync(slowJob.Id);
        var cancelDeadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < cancelDeadline)
        {
            var cur = dm.GetSnapshot().First(j => j.Id == slowJob.Id);
            if (cur.Status == DownloadStatus.Cancelled)
                break;
            await Task.Delay(25);
        }
        cancelSw.Stop();
        Assert.Equal(DownloadStatus.Cancelled, dm.GetSnapshot().First(j => j.Id == slowJob.Id).Status);
        Assert.True(cancelSw.Elapsed.TotalSeconds < 3.0, $"Cancellation during throttle wait took too long: {cancelSw.Elapsed.TotalSeconds:F2}s");

        await dm.ShutdownAsync();
    }

    private sealed class Bug018SpeedMockHandler(byte[] small, byte[] med, byte[] large) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var data = request.RequestUri!.AbsolutePath.TrimStart('/') switch
            {
                "small" => small,
                "med" => med,
                "large" => large,
                _ => null
            };
            if (data is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(data)
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            resp.Content.Headers.ContentLength = data.Length;
            return Task.FromResult(resp);
        }
    }

    // ==================== BUG-021: Case-sensitive URL deduplication & cache keys ====================

    [Fact]
    public void Bug021_UrlDeduplicationAndExport_NormalizesHostCaseAndPreservesPathAndQueryCase()
    {
        // Exact audit reproducer + host case variant + query ID case variant + literal duplicate
        var input = string.Join(Environment.NewLine, [
            "https://example.org/Test",
            "https://example.org/test",
            "HTTPS://EXAMPLE.ORG/Test",
            "https://example.org/watch?v=AbCdEf12345",
            "https://example.org/watch?v=abcdef12345",
            "https://example.org/watch?v=AbCdEf12345"
        ]);

        var extracted = UrlValidator.ExtractValidUrls(input);
        Assert.Equal(4, extracted.Count);
        Assert.Contains(extracted, u => u.AbsoluteUri == "https://example.org/Test");
        Assert.Contains(extracted, u => u.AbsoluteUri == "https://example.org/test");
        Assert.Contains(extracted, u => u.AbsoluteUri == "https://example.org/watch?v=AbCdEf12345");
        Assert.Contains(extracted, u => u.AbsoluteUri == "https://example.org/watch?v=abcdef12345");

        // HistoryExporter.ExportToUrlList must also preserve distinct paths/queries while unifying host-only case diffs
        var entries = new[]
        {
            new HistoryEntry { Url = "https://example.org/Test" },
            new HistoryEntry { Url = "https://example.org/test" },
            new HistoryEntry { Url = "https://EXAMPLE.ORG/Test" },
            new HistoryEntry { Url = "https://youtu.be/AbCdEf" },
            new HistoryEntry { Url = "https://youtu.be/abcdef" }
        };
        var exportedLines = HistoryExporter.ExportToUrlList(entries)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, exportedLines.Length);
        Assert.Contains("https://example.org/Test", exportedLines);
        Assert.Contains("https://example.org/test", exportedLines);
        Assert.Contains("https://youtu.be/AbCdEf", exportedLines);
        Assert.Contains("https://youtu.be/abcdef", exportedLines);
    }

    // ==================== BUG-025: Playlist truncation detection & maxItems respect ====================

    [Fact]
    public void Bug025_YtDlpPlaylistParser_RespectsMaxItemsAndFlagsTruncatedCollections()
    {
        // 1. Arguments request limit + 1 for lookahead detection
        var defaultArgs = YtDlpExtractor.BuildDumpJsonArguments("https://www.youtube.com/playlist?list=PLtest");
        var endIdxDefault = defaultArgs.ToList().IndexOf("--playlist-end");
        Assert.True(endIdxDefault >= 0);
        Assert.Equal("101", defaultArgs[endIdxDefault + 1]);

        var customArgs = YtDlpExtractor.BuildDumpJsonArguments("https://www.youtube.com/playlist?list=PLtest", maxItems: 250);
        var endIdxCustom = customArgs.ToList().IndexOf("--playlist-end");
        Assert.Equal("251", customArgs[endIdxCustom + 1]);

        static System.Text.Json.JsonDocument BuildPlaylistJson(int returnedEntries, int? declaredCount = null)
        {
            var entries = Enumerable.Range(1, returnedEntries).Select(i => new
            {
                id = $"vid_{i:D4}",
                title = $"Video {i}",
                url = $"https://www.youtube.com/watch?v=vid_{i:D4}"
            }).ToArray();

            var payload = declaredCount.HasValue
                ? (object)new { _type = "playlist", title = "Synthetic Playlist", uploader = "Tester", playlist_count = declaredCount.Value, entries }
                : new { _type = "playlist", title = "Synthetic Playlist", uploader = "Tester", entries };

            return System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(payload));
        }

        var playlistUri = new Uri("https://www.youtube.com/playlist?list=PLsynthetic");

        // 2. 99 items without playlist_count -> NOT truncated
        using (var doc99 = BuildPlaylistJson(99))
        {
            var res = YtDlpExtractor.ParseRootElement(doc99.RootElement, playlistUri, PlatformRegistry.GenericYtDlpPlatform, maxItems: 100);
            Assert.Equal(99, res.Items.Count);
            Assert.False(res.HasMoreItems);
            Assert.Equal(100, res.LoadedItemLimit);
        }

        // 3. Exactly 100 items without playlist_count (lookahead requested 101 and got 100) -> NOT truncated
        using (var doc100 = BuildPlaylistJson(100))
        {
            var res = YtDlpExtractor.ParseRootElement(doc100.RootElement, playlistUri, PlatformRegistry.GenericYtDlpPlatform, maxItems: 100);
            Assert.Equal(100, res.Items.Count);
            Assert.False(res.HasMoreItems);
        }

        // 4. 101 returned entries without playlist_count -> truncated to 100 AND HasMoreItems == true!
        using (var doc101 = BuildPlaylistJson(101))
        {
            var res = YtDlpExtractor.ParseRootElement(doc101.RootElement, playlistUri, PlatformRegistry.GenericYtDlpPlatform, maxItems: 100);
            Assert.Equal(100, res.Items.Count);
            Assert.True(res.HasMoreItems);
            Assert.Equal("vid_0001", res.Items[0].Id);
            Assert.Equal("vid_0100", res.Items[99].Id);
            Assert.Equal(100, res.Items.Select(i => i.Id).Distinct(StringComparer.Ordinal).Count());
        }

        // 5. Audit reproducer: 100 entries returned + playlist_count = 140 -> HasMoreItems == true!
        using (var doc140 = BuildPlaylistJson(100, declaredCount: 140))
        {
            var res = YtDlpExtractor.ParseRootElement(doc140.RootElement, playlistUri, PlatformRegistry.GenericYtDlpPlatform, maxItems: 100);
            Assert.Equal(100, res.Items.Count);
            Assert.True(res.HasMoreItems);
        }
    }

    // ==================== BUG-017: Delivered image dimensions vs declared metadata & EXIF orientation ====================

    [Fact]
    public async Task Bug017_GalleryAndDirectDownload_ReportActualDeliveredDimensionsIncludingExifOrientation()
    {
        // 1. Flickr fixture: declared original 3447x4613 with derivative _b.jpg URL -> must report 765x1024, not 3447x4613
        const string flickrDerivativeJson = """
        [
          [3, "https://live.staticflickr.com/65535/53000000001_abcdef1234_b.jpg", {
            "id": "53000000001",
            "title": "Synthetic Flickr Sample",
            "width": 3447,
            "height": 4613,
            "extension": "jpg"
          }]
        ]
        """;
        var flickrUri = new Uri("https://www.flickr.com/photos/synthetic/53000000001/");
        var flickrPlatform = PlatformRegistry.Detect(flickrUri);
        var parsedDeriv = GalleryDlExtractor.ParseDumpJson(flickrDerivativeJson, flickrUri, flickrPlatform, 40);
        Assert.NotNull(parsedDeriv);
        Assert.Single(parsedDeriv!.Items);
        Assert.Equal(765, parsedDeriv.Items[0].Width);
        Assert.Equal(1024, parsedDeriv.Items[0].Height);
        Assert.Contains("765×1024", parsedDeriv.AvailableResolutions);

        // Original _o.jpg preserves declared full dimensions
        const string flickrOrigJson = """
        [
          [3, "https://live.staticflickr.com/65535/53000000001_abcdef1234_o.jpg", {
            "id": "53000000001",
            "title": "Synthetic Flickr Original",
            "width": 3447,
            "height": 4613,
            "extension": "jpg"
          }]
        ]
        """;
        var parsedOrig = GalleryDlExtractor.ParseDumpJson(flickrOrigJson, flickrUri, flickrPlatform, 40);
        Assert.NotNull(parsedOrig);
        Assert.Equal(3447, parsedOrig!.Items[0].Width);
        Assert.Equal(4613, parsedOrig.Items[0].Height);

        // 2. Direct download: declared 3447x4613 vs delivered 765x1024 JPEG, PLUS EXIF-rotated 1024x765 (RightTop -> 765x1024)
        byte[] deliveredJpeg;
        using (var img = new MagickImage(MagickColors.SteelBlue, 765, 1024))
        {
            img.Format = MagickFormat.Jpeg;
            deliveredJpeg = img.ToByteArray();
        }

        byte[] exifRotatedJpeg;
        using (var img = new MagickImage(MagickColors.ForestGreen, 1024, 765))
        {
            img.Format = MagickFormat.Jpeg;
            img.Orientation = Orientation.RightTop; // 90 deg CW -> displayed as 765x1024
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            img.SetProfile(exif);
            exifRotatedJpeg = img.ToByteArray();
        }

        var bug17Paths = new AppPaths(Path.Combine(_tempDir, "appdata_bug017"));
        var outDir = Path.Combine(_tempDir, "bug017_out");
        Directory.CreateDirectory(outDir);
        var logger = new DiagnosticsLogger(bug17Paths);
        var settings = new SettingsService(bug17Paths);
        var cfg = await settings.LoadAsync();
        cfg.AutoRetryAttempts = 0;

        using var runner = new ProcessRunner();
        using var http = new HttpClient(new Bug017ImageMockHandler(deliveredJpeg, exifRotatedJpeg));
        var deps = new DependencyManager(bug17Paths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var factory = new SqliteConnectionFactory(bug17Paths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        await queueRepo.InitializeAsync();
        await historyRepo.InitializeAsync();

        var dm = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, new ThumbnailCache(bug17Paths, http), runner, http, logger);
        await dm.InitializeAndRestoreQueueAsync();

        async Task<DownloadJob> DownloadImageAsync(string route, string title, string declaredQuality)
        {
            var job = await dm.EnqueueAsync(new DownloadRequest
            {
                Url = $"https://example.org/{route}",
                DirectMediaUrl = $"https://example.org/{route}",
                DirectMediaExtension = "jpg",
                Mode = DownloadMode.ImageOrCarousel,
                MediaKind = MediaKind.Image,
                Title = title,
                QualityLabel = declaredQuality,
                OutputDirectory = outDir,
                DuplicatePolicy = DuplicateFilePolicy.AutoRename
            });

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var cur = dm.GetSnapshot().First(j => j.Id == job.Id);
                if (cur.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                    return cur;
                await Task.Delay(25);
            }
            throw new TimeoutException($"Image job {title} did not complete.");
        }

        var jobDeriv = await DownloadImageAsync("deriv.jpg", "flickr_deriv", "3447×4613");
        Assert.Equal(DownloadStatus.Completed, jobDeriv.Status);
        Assert.Equal("765×1024", jobDeriv.QualityLabel);

        var jobExif = await DownloadImageAsync("exif.jpg", "flickr_exif", "1024×765");
        Assert.Equal(DownloadStatus.Completed, jobExif.Status);
        Assert.Equal("765×1024", jobExif.QualityLabel);

        var hist = await historyRepo.QueryAsync(limit: 10);
        Assert.Equal(2, hist.Count);
        Assert.All(hist, entry => Assert.Equal("765×1024", entry.Resolution));

        await dm.ShutdownAsync();
    }

    private sealed class Bug017ImageMockHandler(byte[] derivJpeg, byte[] exifJpeg) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var data = request.RequestUri!.AbsolutePath.TrimStart('/') switch
            {
                "deriv.jpg" => derivJpeg,
                "exif.jpg" => exifJpeg,
                _ => null
            };
            if (data is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            resp.Content.Headers.ContentLength = data.Length;
            return Task.FromResult(resp);
        }
    }

    // ==================== BUG-015: Opus sample rate compatibility across UI matrix, yt-dlp, and FFmpeg ====================

    [Fact]
    public async Task Bug015_OpusSampleRate_Blocks44100AcrossMatrixYtDlpAndRealFfmpegEncode()
    {
        // 1. Shared sample rate matrix
        var opusRates = FormatSelectionEngine.GetSupportedAudioSampleRates(AudioFormat.Opus);
        Assert.DoesNotContain(44100, opusRates);
        Assert.Contains(0, opusRates);
        Assert.Contains(48000, opusRates);

        var mp3Rates = FormatSelectionEngine.GetSupportedAudioSampleRates(AudioFormat.Mp3);
        Assert.Contains(44100, mp3Rates);
        Assert.Contains(48000, mp3Rates);

        Assert.Equal(48000, FormatSelectionEngine.NormalizeAudioSampleRateForFormat(AudioFormat.Opus, 44100));
        Assert.Equal(44100, FormatSelectionEngine.NormalizeAudioSampleRateForFormat(AudioFormat.Mp3, 44100));
        Assert.Equal(0, FormatSelectionEngine.NormalizeAudioSampleRateForFormat(AudioFormat.Opus, 0));

        // 2. yt-dlp postprocessor arguments never pass -ar 44100 to Opus
        var ytArgs = YtDlpArgumentBuilder.BuildArguments(new DownloadRequest
        {
            Url = "https://example.org/audio",
            Mode = DownloadMode.AudioOnly,
            AudioFormat = AudioFormat.Opus,
            AudioBitrate = AudioBitrate.Kbps192,
            AudioSampleRate = 44100,
            AudioChannels = 1
        }, Path.Combine(_tempDir, "out.opus"), ffmpegDirectory: null, hwCaps: null, conversionPreset: "medium", preferRemuxOverRecode: true);
        var ppIdx = ytArgs.ToList().IndexOf("--postprocessor-args");
        Assert.True(ppIdx >= 0);
        Assert.Contains("-ar 48000", ytArgs[ppIdx + 1]);
        Assert.DoesNotContain("-ar 44100", ytArgs[ppIdx + 1]);

        // 3. Real FFmpeg ConvertAsync with legacy/invalid Opus + 44100 Hz succeeds and delivers 48000 Hz mono Opus
        var binDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "down2u", "bin");
        Assert.True(File.Exists(Path.Combine(binDir, "ffmpeg.exe")) && File.Exists(Path.Combine(binDir, "ffprobe.exe")));

        var convPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug015"));
        var logger = new DiagnosticsLogger(convPaths);
        var settings = new SettingsService(convPaths);
        await settings.LoadAsync();
        settings.Current.CustomDependenciesDirectory = binDir;

        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var deps = new DependencyManager(convPaths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var converter = new LocalMediaConverterService(deps, hw, runner, logger);

        var srcMp4 = Path.Combine(_tempDir, "bug015_src.mp4");
        var gen = await runner.RunBufferedAsync(Path.Combine(binDir, "ffmpeg.exe"), [
            "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=black:s=160x120:r=10:d=2",
            "-f", "lavfi", "-i", "sine=f=440:r=44100:d=2",
            "-c:v", "libx264", "-preset", "ultrafast",
            "-c:a", "aac", "-b:a", "128k", srcMp4
        ], timeout: TimeSpan.FromSeconds(30));
        Assert.Equal(0, gen.ExitCode);

        var outDir = Path.Combine(_tempDir, "bug015_out");
        Directory.CreateDirectory(outDir);
        var convRes = await converter.ConvertAsync(new LocalConversionRequest
        {
            Preset = LocalConversionPreset.ExtractAudio,
            InputFilePath = srcMp4,
            OutputDirectory = outDir,
            AudioFormat = AudioFormat.Opus,
            AudioBitrate = AudioBitrate.Kbps192,
            AudioChannels = 1,
            AudioSampleRate = 44100 // Would fail libopus without BUG-015 normalization
        });
        Assert.True(convRes.Success, convRes.TechnicalDetails);
        Assert.True(!string.IsNullOrWhiteSpace(convRes.OutputFilePath) && File.Exists(convRes.OutputFilePath));

        var probe = await converter.ProbeAsync(convRes.OutputFilePath!);
        Assert.NotNull(probe);
        Assert.True(probe!.IsValid && probe.HasAudio);
        Assert.Equal("opus", probe.AudioCodec);
        Assert.Equal(48000, probe.AudioSampleRate);
        Assert.Equal(1, probe.AudioChannels);
    }

    // ==================== BUG-016: Normalization preserves sample rate, channels, and bitrate ====================

    [Fact]
    public async Task Bug016_AudioNormalization_PreservesBitrateSampleRateChannelsAndAvoids192kHzWavInflation()
    {
        var binDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "down2u", "bin");
        var ffmpegPath = Path.Combine(binDir, "ffmpeg.exe");
        var ffprobePath = Path.Combine(binDir, "ffprobe.exe");
        Assert.True(File.Exists(ffmpegPath) && File.Exists(ffprobePath));

        var bug16Paths = new AppPaths(Path.Combine(_tempDir, "appdata_bug016"));
        var logger = new DiagnosticsLogger(bug16Paths);
        var settings = new SettingsService(bug16Paths);
        var cfg = await settings.LoadAsync();
        cfg.CustomDependenciesDirectory = binDir;
        cfg.AutoRetryAttempts = 0;

        using var runner = new ProcessRunner();

        // Generate 3s 48 kHz stereo WAV fixture
        var wavPath = Path.Combine(_tempDir, "bug016_tone_48k.wav");
        var gen = await runner.RunBufferedAsync(ffmpegPath, [
            "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "sine=f=513:r=48000:d=3",
            "-ac", "2", "-c:a", "pcm_s16le", wavPath
        ], timeout: TimeSpan.FromSeconds(30));
        Assert.Equal(0, gen.ExitCode);
        var origWavBytes = File.ReadAllBytes(wavPath);

        using var http = new HttpClient(new Bug016WavMockHandler(origWavBytes));
        var deps = new DependencyManager(bug16Paths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var converter = new LocalMediaConverterService(deps, hw, runner, logger);

        // 1. Local NormalizeAudioLufs across all 3 LUFS presets (-14, -16, -23) must keep WAV at 48 kHz (NOT 192 kHz!)
        var normDir = Path.Combine(_tempDir, "bug016_norm_wav");
        Directory.CreateDirectory(normDir);
        foreach (var lufs in new[] { -14.0, -16.0, -23.0 })
        {
            var res = await converter.ConvertAsync(new LocalConversionRequest
            {
                Preset = LocalConversionPreset.NormalizeAudioLufs,
                LoudnessTargetLufs = lufs,
                InputFilePath = wavPath,
                OutputDirectory = normDir,
                DuplicatePolicy = DuplicateFilePolicy.AutoRename
            });
            Assert.True(res.Success, $"WAV normalize {lufs} LUFS failed: {res.TechnicalDetails}");
            var probe = await converter.ProbeAsync(res.OutputFilePath!);
            Assert.NotNull(probe);
            Assert.Equal(48000, probe!.AudioSampleRate);
            Assert.Equal(2, probe.AudioChannels);
            // File size must remain ~1x original (~576 KB), NOT 4x inflated (~2.3 MB from 192 kHz loudnorm default)
            Assert.True(res.OutputSizeBytes < origWavBytes.Length * 1.25,
                $"Normalized WAV inflated to {res.OutputSizeBytes} bytes vs original {origWavBytes.Length} bytes");
        }

        // 2. Direct download: MP3 mono 128 kbps 44.1 kHz with NormalizeAudio=false vs true MUST preserve 128k / 44.1kHz / mono
        var dlOutDir = Path.Combine(_tempDir, "bug016_dl_mp3");
        Directory.CreateDirectory(dlOutDir);
        var factory = new SqliteConnectionFactory(bug16Paths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        await queueRepo.InitializeAsync();
        await historyRepo.InitializeAsync();

        var dm = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, new ThumbnailCache(bug16Paths, http), runner, http, logger);
        await dm.InitializeAndRestoreQueueAsync();

        var outputs = new Dictionary<bool, string>();
        foreach (var norm in new[] { false, true })
        {
            var job = await dm.EnqueueAsync(new DownloadRequest
            {
                Url = "https://example.org/tone.wav",
                DirectMediaUrl = "https://example.org/tone.wav",
                DirectMediaExtension = "wav",
                Mode = DownloadMode.AudioOnly,
                MediaKind = MediaKind.Audio,
                AudioFormat = AudioFormat.Mp3,
                AudioBitrate = AudioBitrate.Kbps128,
                AudioChannels = 1,
                AudioSampleRate = 44100,
                NormalizeAudio = norm,
                LoudnessTargetLufs = -14.0,
                Title = $"mp3_norm_{norm}",
                OutputDirectory = dlOutDir,
                DuplicatePolicy = DuplicateFilePolicy.AutoRename
            });

            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                var cur = dm.GetSnapshot().First(j => j.Id == job.Id);
                if (cur.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                {
                    Assert.Equal(DownloadStatus.Completed, cur.Status);
                    outputs[norm] = cur.OutputFilePath!;
                    break;
                }
                await Task.Delay(40);
            }
        }
        await dm.ShutdownAsync();

        var probeOff = await converter.ProbeAsync(outputs[false]);
        var probeOn = await converter.ProbeAsync(outputs[true]);
        Assert.NotNull(probeOff);
        Assert.NotNull(probeOn);
        Assert.Equal(44100, probeOff!.AudioSampleRate);
        Assert.Equal(44100, probeOn!.AudioSampleRate);
        Assert.Equal(1, probeOff.AudioChannels);
        Assert.Equal(1, probeOn.AudioChannels);
        Assert.InRange(probeOn.BitrateBps ?? 0, 110_000, 145_000); // ~128 kbps, NOT 320 kbps!
    }

    private sealed class Bug016WavMockHandler(byte[] wavBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(wavBytes) };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            resp.Content.Headers.ContentLength = wavBytes.Length;
            return Task.FromResult(resp);
        }
    }

    // ==================== BUG-019: Image KB target cap validation ====================

    [Fact]
    public async Task Bug019_ImageCompressToTargetKb_FlagsMissedTargetsAndPreservesInput()
    {
        var logger = new DiagnosticsLogger(_paths);
        var processor = new LocalImageProcessingService(logger);
        var workDir = Path.Combine(_tempDir, "bug019_img");
        var outDir = Path.Combine(workDir, "out");
        Directory.CreateDirectory(outDir);

        // High-entropy 640x360 PNG & JPEG fixtures
        var rng = new Random(19019);
        var noisyPixels = new byte[640 * 360 * 3];
        rng.NextBytes(noisyPixels);
        var pngPath = Path.Combine(workDir, "noisy.png");
        var jpgPath = Path.Combine(workDir, "noisy.jpg");
        using (var img = new MagickImage())
        {
            img.ReadPixels(noisyPixels, new PixelReadSettings(640, 360, StorageType.Char, PixelMapping.RGB));
            img.Format = MagickFormat.Png;
            img.Write(pngPath);
            img.Format = MagickFormat.Jpeg;
            img.Quality = 90;
            img.Write(jpgPath);
        }

        var pngOriginalBytes = File.ReadAllBytes(pngPath);
        var jpgOriginalBytes = File.ReadAllBytes(jpgPath);

        // 1. Impossible 1 KiB target on noisy 640x360 PNG -> MUST NOT report false compliance, MUST report smallest achievable size
        var missedPng = await processor.CompressImageAsync(new LocalImageCompressRequest
        {
            InputFilePath = pngPath,
            OutputDirectory = outDir,
            TargetFormat = ImageFormat.Original,
            TargetSizeKb = 1,
            StripMetadata = true
        });
        Assert.False(missedPng.Success);
        Assert.True(missedPng.TargetConstraintMissed);
        Assert.Equal("Error_ImageTargetSizeMissed", missedPng.ErrorResourceKey);
        Assert.Null(missedPng.OutputFilePath);
        Assert.True(missedPng.OutputSizeBytes > 1024);
        Assert.False(string.IsNullOrWhiteSpace(missedPng.TechnicalDetails));
        Assert.Equal(pngOriginalBytes, File.ReadAllBytes(pngPath));

        // 2. Impossible 1 KiB target on noisy 640x360 JPEG -> MUST NOT report false compliance
        var missedJpg = await processor.CompressImageAsync(new LocalImageCompressRequest
        {
            InputFilePath = jpgPath,
            OutputDirectory = outDir,
            TargetFormat = ImageFormat.Jpg,
            TargetSizeKb = 1,
            StripMetadata = true
        });
        Assert.False(missedJpg.Success);
        Assert.True(missedJpg.TargetConstraintMissed);
        Assert.Equal("Error_ImageTargetSizeMissed", missedJpg.ErrorResourceKey);
        Assert.Null(missedJpg.OutputFilePath);
        Assert.Equal(jpgOriginalBytes, File.ReadAllBytes(jpgPath));
        Assert.Empty(Directory.GetFiles(outDir));

        // 3. Feasible target (40 KiB JPEG) -> succeeds cleanly with actual file size <= 40 KiB
        var okJpg = await processor.CompressImageAsync(new LocalImageCompressRequest
        {
            InputFilePath = jpgPath,
            OutputDirectory = outDir,
            TargetFormat = ImageFormat.Jpg,
            TargetSizeKb = 40,
            StripMetadata = true
        });
        Assert.True(okJpg.Success, okJpg.TechnicalDetails);
        Assert.False(okJpg.TargetConstraintMissed);
        Assert.True(!string.IsNullOrWhiteSpace(okJpg.OutputFilePath) && File.Exists(okJpg.OutputFilePath));
        Assert.True(okJpg.OutputSizeBytes <= 40 * 1024);
    }

    // ==================== BUG-020: LosslessTrim keyframe variance notice & measured duration ====================

    [Fact]
    public async Task Bug020_LosslessTrim_ReportsMeasuredDurationAndKeyframeVarianceNotice()
    {
        var binDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "down2u", "bin");
        var ffmpegPath = Path.Combine(binDir, "ffmpeg.exe");
        Assert.True(File.Exists(ffmpegPath) && File.Exists(Path.Combine(binDir, "ffprobe.exe")));

        var convPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug020"));
        var logger = new DiagnosticsLogger(convPaths);
        var settings = new SettingsService(convPaths);
        await settings.LoadAsync();
        settings.Current.CustomDependenciesDirectory = binDir;

        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var deps = new DependencyManager(convPaths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var converter = new LocalMediaConverterService(deps, hw, runner, logger);

        // Generate 6s video with fixed 90-frame (3s) GOP at 30fps so keyframes are strictly at t=0s and t=3s
        var srcMp4 = Path.Combine(_tempDir, "bug020_gop90.mp4");
        var gen = await runner.RunBufferedAsync(ffmpegPath, [
            "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc2=s=160x120:r=30:d=6",
            "-c:v", "libx264", "-preset", "ultrafast",
            "-g", "90", "-keyint_min", "90", "-sc_threshold", "0",
            srcMp4
        ], timeout: TimeSpan.FromSeconds(30));
        Assert.Equal(0, gen.ExitCode);

        var outDir = Path.Combine(_tempDir, "bug020_out");
        Directory.CreateDirectory(outDir);

        // 1. Cut starting BETWEEN keyframes (1.2s .. 3.2s -> requested 2.0s, snaps back to t=0s -> ~3.2s measured)
        var nonKeyframe = await converter.ConvertAsync(new LocalConversionRequest
        {
            Preset = LocalConversionPreset.LosslessTrim,
            InputFilePath = srcMp4,
            OutputDirectory = outDir,
            TrimStartSeconds = 1.2,
            TrimEndSeconds = 3.2,
            DuplicatePolicy = DuplicateFilePolicy.AutoRename
        });
        Assert.True(nonKeyframe.Success, nonKeyframe.TechnicalDetails);
        Assert.True(nonKeyframe.MeasuredDurationSeconds is > 2.5,
            $"Expected keyframe-snapped duration > 2.5s, got {nonKeyframe.MeasuredDurationSeconds}");
        Assert.Equal("Converter_LosslessTrimKeyframeNotice", nonKeyframe.WarningResourceKey);
        Assert.False(string.IsNullOrWhiteSpace(nonKeyframe.TechnicalDetails));

        // 2. Cut starting ON a keyframe (3.0s .. 5.0s -> requested 2.0s, measured ~2.0s -> no variance warning)
        var onKeyframe = await converter.ConvertAsync(new LocalConversionRequest
        {
            Preset = LocalConversionPreset.LosslessTrim,
            InputFilePath = srcMp4,
            OutputDirectory = outDir,
            TrimStartSeconds = 3.0,
            TrimEndSeconds = 5.0,
            DuplicatePolicy = DuplicateFilePolicy.AutoRename
        });
        Assert.True(onKeyframe.Success, onKeyframe.TechnicalDetails);
        Assert.True(onKeyframe.MeasuredDurationSeconds is >= 1.75 and <= 2.25,
            $"Expected keyframe-aligned ~2.0s duration, got {onKeyframe.MeasuredDurationSeconds}");
        Assert.Null(onKeyframe.WarningResourceKey);
    }

    // ==================== BUG-023: Settings JSON import schema & field validation ====================

    [Fact]
    public async Task Bug023_SettingsImport_RejectsEmptyForeignFutureAndMalformedWithoutMutatingState()
    {
        var sPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug023"));
        var logger = new DiagnosticsLogger(sPaths);
        var factory = new SqliteConnectionFactory(sPaths);
        var profileRepo = new SqliteMediaProfileRepository(factory);
        var profileSvc = new ProfileService(profileRepo, logger);
        var svc = new SettingsService(sPaths, profileSvc);

        var initial = await svc.LoadAsync();
        initial.MaxConcurrentDownloads = 4;
        initial.SpeedLimitKbps = 2048;
        await svc.SaveAsync(initial);
        var savedProfile = await profileSvc.SaveProfileAsync(new MediaProfile { Name = "Keep Existing Profile", Scope = MediaProfileScope.Download });
        var beforeFileText = await File.ReadAllTextAsync(sPaths.SettingsFilePath);

        async Task AssertRejectedAsync(string name, string jsonContent)
        {
            var path = Path.Combine(_tempDir, $"bug023_{name}.json");
            await File.WriteAllTextAsync(path, jsonContent, Encoding.UTF8);
            await Assert.ThrowsAsync<InvalidDataException>(() => svc.ImportFromFileAsync(path));
            Assert.Equal(4, svc.Current.MaxConcurrentDownloads);
            Assert.Equal(2048, svc.Current.SpeedLimitKbps);
            Assert.Equal(beforeFileText, await File.ReadAllTextAsync(sPaths.SettingsFilePath));
            var profiles = await profileSvc.GetProfilesAsync(MediaProfileScope.Download);
            Assert.Contains(profiles, p => p.Id == savedProfile.Id);
        }

        // 1. Empty JSON object
        await AssertRejectedAsync("empty", "{}");

        // 2. Foreign JSON object with unrecognized key (exact audit reproducer)
        await AssertRejectedAsync("foreign", """{"unknown": 123}""");

        // 3. Future SchemaVersion 999 (exact audit reproducer)
        await AssertRejectedAsync("future_schema", """{"SchemaVersion": 999, "Settings": {"MaxConcurrentDownloads": 1}}""");

        // 4. Malformed profile inside valid-looking envelope must fail BEFORE writing settings
        await AssertRejectedAsync("bad_profile", """
        {
          "SchemaVersion": 2,
          "Settings": { "MaxConcurrentDownloads": 2 },
          "Profiles": [ { "Name": "" } ]
        }
        """);

        // 5. Legitimate partial legacy backup succeeds cleanly
        var legacyPartial = Path.Combine(_tempDir, "bug023_legacy_partial.json");
        await File.WriteAllTextAsync(legacyPartial, """{"MaxConcurrentDownloads": 6, "Language": "en-US"}""", Encoding.UTF8);
        var imported = await svc.ImportFromFileAsync(legacyPartial);
        Assert.Equal(6, imported.MaxConcurrentDownloads);
        Assert.Equal("en-US", imported.Language);
    }

    // ==================== BUG-024: Non-blocking SQLite writes under lock contention ====================

    [Fact]
    public async Task Bug024_SqliteHistoryWrite_DoesNotBlockCallingThreadUnderLockContention()
    {
        var dbPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug024"));
        var factory = new SqliteConnectionFactory(dbPaths);
        var repo = new SqliteHistoryRepository(factory);
        await repo.InitializeAsync();

        // Hold an active SQLite write transaction for ~600 ms on a separate connection
        var lockAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holderTask = Task.Run(async () =>
        {
            var connStr = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = dbPaths.DatabaseFilePath,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate
            }.ToString();
            await using var conn = new Microsoft.Data.Sqlite.SqliteConnection(connStr);
            await conn.OpenAsync();
            await using var tx = conn.BeginTransaction();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO DownloadHistory
                    (Id, Url, Title, Author, PlatformId, PlatformName, FilePath, FileSizeBytes, Format, Resolution, DownloadedAtUtc)
                    VALUES ('holder-1', 'https://example.org/h1', 'Holder', 'Auth', 'generic', 'Web', 'C:\tmp\h1.mp4', 100, 'MP4', '1080p', '2026-01-01T00:00:00.0000000Z');
                    """;
                cmd.ExecuteNonQuery();
            }
            lockAcquired.SetResult();
            await Task.Delay(600);
            tx.Commit();
        });

        await lockAcquired.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Measure synchronous time until AddAsync returns its Task (BEFORE awaiting!)
        var callSw = Stopwatch.StartNew();
        var addTask = repo.AddAsync(new HistoryEntry
        {
            Id = "contended-2",
            Url = "https://example.org/c2",
            Title = "Contended Write",
            Author = "Auth",
            PlatformId = "generic",
            PlatformName = "Web",
            FilePath = @"C:\tmp\c2.mp4",
            FileSizeBytes = 200,
            Format = "MP4",
            Resolution = "1080p",
            DownloadedAtUtc = DateTime.UtcNow
        });
        callSw.Stop();

        Assert.True(callSw.ElapsedMilliseconds < 150,
            $"AddAsync synchronously blocked the calling thread for {callSw.ElapsedMilliseconds} ms under SQLite lock!");

        // Simulate caller responsiveness heartbeat while SQLite lock clears
        var heartbeats = 0;
        while (!addTask.IsCompleted)
        {
            heartbeats++;
            await Task.Delay(50);
        }

        await addTask;
        await holderTask;
        Assert.True(heartbeats >= 3, $"Expected responsive caller ticks during 600ms SQLite lock, observed {heartbeats}.");

        var rows = await repo.QueryAsync(limit: 10);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Id == "holder-1");
        Assert.Contains(rows, r => r.Id == "contended-2");
    }

    // ==================== BUG-022: Keyset-paginated history export & missing-file sweep ====================

    [Fact]
    public async Task Bug022_HistoryPaginationExportAndMissingCleanup_CoversAll3000RowsWithTimestampTies()
    {
        var dbPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug022"));
        var factory = new SqliteConnectionFactory(dbPaths);
        var repo = new SqliteHistoryRepository(factory);
        await repo.InitializeAsync();

        var existingSentinel = Path.Combine(_tempDir, "bug022_present.mp4");
        await File.WriteAllBytesAsync(existingSentinel, [0x00, 0x01, 0x02, 0x03]);

        // Bulk insert 3,000 rows including 25-row timestamp ties, 600 youtube rows, and 4 missing-file rows (#1, #501, #2001, #3000)
        const int totalRows = 3000;
        var missingIndices = new HashSet<int> { 0, 500, 2000, 2999 };
        var baseUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        await using (var conn = await factory.OpenAsync())
        await using (var tx = conn.BeginTransaction())
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO DownloadHistory
                (Id, Url, Title, Author, PlatformId, PlatformName, FilePath, FileSizeBytes, Format, Resolution, DownloadedAtUtc, MediaKind, OperationType, IsFavorite)
                VALUES
                ($id, $url, $title, $author, $platId, $platName, $filePath, $size, $fmt, '1080p', $date, 'Video', 'Download', 0);
                """;
            var pId = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
            var pUrl = cmd.Parameters.Add("$url", Microsoft.Data.Sqlite.SqliteType.Text);
            var pTitle = cmd.Parameters.Add("$title", Microsoft.Data.Sqlite.SqliteType.Text);
            var pAuthor = cmd.Parameters.Add("$author", Microsoft.Data.Sqlite.SqliteType.Text);
            var pPlatId = cmd.Parameters.Add("$platId", Microsoft.Data.Sqlite.SqliteType.Text);
            var pPlatName = cmd.Parameters.Add("$platName", Microsoft.Data.Sqlite.SqliteType.Text);
            var pFile = cmd.Parameters.Add("$filePath", Microsoft.Data.Sqlite.SqliteType.Text);
            var pSize = cmd.Parameters.Add("$size", Microsoft.Data.Sqlite.SqliteType.Integer);
            var pFmt = cmd.Parameters.Add("$fmt", Microsoft.Data.Sqlite.SqliteType.Text);
            var pDate = cmd.Parameters.Add("$date", Microsoft.Data.Sqlite.SqliteType.Text);

            for (var i = 0; i < totalRows; i++)
            {
                // Groups of 25 share the exact same timestamp to stress keyset tie-breaking
                var ts = baseUtc.AddMinutes(-(i / 25));
                var isYouTube = i % 5 == 0; // exactly 600 rows
                pId.Value = $"row-{i:D4}";
                pUrl.Value = $"https://example.org/watch/{i}";
                pTitle.Value = $"Clip {(i % 30):D2}"; // ties in title too
                pAuthor.Value = "Author";
                pPlatId.Value = isYouTube ? "youtube" : "vimeo";
                pPlatName.Value = isYouTube ? "YouTube" : "Vimeo";
                pFile.Value = missingIndices.Contains(i)
                    ? Path.Combine(_tempDir, $"missing_{i:D4}.mp4")
                    : existingSentinel;
                pSize.Value = (i % 40) * 1024L; // ties in size too
                pFmt.Value = "MP4";
                pDate.Value = ts.ToString("O", CultureInfo.InvariantCulture);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        // 1. Verify SQL count and keyset pagination completeness across ALL 4 sort orders (0 omissions, 0 duplicates)
        Assert.Equal(totalRows, await repo.CountAllFilteredAsync());
        foreach (var sortBy in new[] { "date_desc", "date_asc", "title_asc", "size_desc" })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pageCount = 0;
            await foreach (var page in repo.StreamAllFilteredPagesAsync(sortBy: sortBy, pageSize: 500))
            {
                pageCount++;
                foreach (var entry in page)
                    Assert.True(seen.Add(entry.Id), $"Duplicate row '{entry.Id}' returned under sortBy='{sortBy}'!");
            }

            Assert.Equal(6, pageCount);
            Assert.Equal(totalRows, seen.Count);
        }

        // 2. Streaming full JSON export produces exact 3,000 entries matching SQL
        using (var jsonStream = new MemoryStream())
        {
            var exportedCount = await HistoryExporter.WriteJsonAsync(
                jsonStream,
                repo.StreamAllFilteredPagesAsync(sortBy: "date_desc", pageSize: 500));
            Assert.Equal(totalRows, exportedCount);

            jsonStream.Position = 0;
            using var doc = await JsonDocument.ParseAsync(jsonStream);
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
            Assert.Equal(totalRows, doc.RootElement.GetArrayLength());
        }

        // 3. Filtered streaming CSV & URL-list exports exceed the 500 UI page limit (all 600 youtube rows)
        using (var csvStream = new MemoryStream())
        {
            var csvCount = await HistoryExporter.WriteCsvAsync(
                csvStream,
                repo.StreamAllFilteredPagesAsync(platformId: "youtube", sortBy: "date_desc", pageSize: 500));
            Assert.Equal(600, csvCount);
        }
        using (var txtStream = new MemoryStream())
        {
            var txtCount = await HistoryExporter.WriteUrlListAsync(
                txtStream,
                repo.StreamAllFilteredPagesAsync(platformId: "youtube", sortBy: "date_desc", pageSize: 500));
            Assert.Equal(600, txtCount);
        }

        // 4. Missing-file sweep scans past both 500 and 2,000 boundaries to find row-2999 on the last page
        var missingIds = await HistoryExporter.FindMissingFileIdsAsync(repo, pageSize: 500);
        Assert.Equal(4, missingIds.Count);
        Assert.Contains("row-0000", missingIds);
        Assert.Contains("row-0500", missingIds);
        Assert.Contains("row-2000", missingIds);
        Assert.Contains("row-2999", missingIds);

        await repo.DeleteBatchAsync(missingIds);
        Assert.Equal(totalRows - 4, await repo.CountAllFilteredAsync());
        Assert.Empty(await HistoryExporter.FindMissingFileIdsAsync(repo, pageSize: 500));
    }

    // ==================== BUG-026: Complete log & error path/secret redaction ====================

    [Fact]
    public async Task Bug026_DiagnosticsLoggerAndErrorClassifier_RedactSpacesUnicodeDrivesUncAndTrailingQueryParams()
    {
        var logPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug026"));
        var logger = new DiagnosticsLogger(logPaths);

        // Exact audit cases: spaces in username, Unicode, alternate drive, UNC path, quoted path, URL with params after token
        logger.Warn("QA", @"D:\Users\Pessoa Teste\Vídeos\Aula.mp4 E:\Cursos\Turma\Aula.mp4");
        logger.Warn("QA", @"Quoted ""C:\Users\José Ávila\Área de Trabalho\segredo privado.mkv"" and '\\ServidorInterno\Pasta Privada\documento.pdf'");
        logger.Warn("QA", @"Bare profile C:\Users\Maria Silva | UNC \\StorageBox\CofreSecreto\dados.zip");
        logger.Warn("QA", "URL https://example.org/watch?token=SUPERSECRET123&next=AFTER_TOKEN_SECRET Authorization: Bearer TOPSECRET999");

        // Also inject a raw unsanitized line directly into the log file to confirm ReadRecentLogsAsync re-sanitizes
        await File.AppendAllTextAsync(
            logger.CurrentLogFilePath,
            "[2026-12-12 22:49:08.308] [WARN] [Legacy] F:\\Clientes Confidenciais\\ProjetoX\\clip.mp4 https://legacy.invalid/x?sig=OLDTOK&tail=OLDTAIL" + Environment.NewLine,
            Encoding.UTF8);

        var diskContent = await File.ReadAllTextAsync(logger.CurrentLogFilePath, Encoding.UTF8);
        var exportedContent = await logger.ReadRecentLogsAsync(maxLines: 250);

        var forbiddenSentinels = new[]
        {
            "Pessoa", "Teste", "Vídeos", "Cursos", "Turma", "Aula.mp4",
            "José", "Ávila", "Área", "segredo", "ServidorInterno", "Pasta Privada", "documento.pdf",
            "Maria", "Silva", "StorageBox", "CofreSecreto", "dados.zip",
            "SUPERSECRET123", "AFTER_TOKEN_SECRET", "TOPSECRET999", "example.org"
        };

        foreach (var sentinel in forbiddenSentinels)
        {
            Assert.DoesNotContain(sentinel, diskContent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(sentinel, exportedContent, StringComparison.OrdinalIgnoreCase);
        }

        // Exported log must also scrub pre-existing unsanitized lines
        foreach (var legacySentinel in new[] { "Clientes", "Confidenciais", "ProjetoX", "OLDTOK", "OLDTAIL", "legacy.invalid" })
        {
            Assert.DoesNotContain(legacySentinel, exportedContent, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("[url redacted]", exportedContent);
        Assert.Contains("[local-path]", exportedContent);
        Assert.Contains("[unc-path]", exportedContent);
        Assert.Contains("Authorization: [redacted]", exportedContent);

        // Direct ErrorClassifier.SanitizeTechnicalDetails check
        var direct = ErrorClassifier.SanitizeTechnicalDetails(
            @"Failed opening C:\Users\Pessoa Teste\Downloads\video.mp4 and D:\Privado\nota.txt and \\HostPrivado\Share\a.mp4?sig=abc123&signature=def456");
        Assert.DoesNotContain("Pessoa", direct, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Teste", direct, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Privado", direct, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HostPrivado", direct, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abc123", direct, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("def456", direct, StringComparison.OrdinalIgnoreCase);
    }

    // ==================== BUG-029: Updater decides channel before architecture ====================

    [Fact]
    public async Task Bug029_AppUpdater_DecidesChannelBeforeArchitectureAndBlocksImplicitZipSwitch()
    {
        const string standardReleaseJson = """
        {
          "tag_name": "v2.6.0",
          "html_url": "https://github.com/heart2gabs/down2u/releases/tag/v2.6.0",
          "body": "Release notes",
          "assets": [
            { "name": "down2u-Setup-2.6.0-win-x64.exe", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/down2u-Setup-2.6.0-win-x64.exe" },
            { "name": "down2u-2.6.0-win-x64-portable.zip", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/down2u-2.6.0-win-x64-portable.zip" },
            { "name": "down2u-2.6.0-win-arm64-portable.zip", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/down2u-2.6.0-win-arm64-portable.zip" },
            { "name": "CHECKSUMS.txt", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/CHECKSUMS.txt" }
          ]
        }
        """;

        using (var doc = JsonDocument.Parse(standardReleaseJson))
        {
            var instX64 = AppUpdateService.ParseReleaseJson(doc.RootElement, "2.5.0", isPortable: false, Architecture.X64);
            Assert.True(instX64.IsUpdateAvailable);
            Assert.False(instX64.IsPortableInstall);
            Assert.False(instX64.ManualUpdateRequired);
            Assert.Equal("down2u-Setup-2.6.0-win-x64.exe", instX64.AssetName);

            // Exact audit scenario: installed copy on ARM64 MUST stay in installed channel (never portable ZIP!)
            var instArm64 = AppUpdateService.ParseReleaseJson(doc.RootElement, "2.5.0", isPortable: false, Architecture.Arm64);
            Assert.True(instArm64.IsUpdateAvailable);
            Assert.False(instArm64.IsPortableInstall);
            Assert.False(instArm64.ManualUpdateRequired);
            Assert.Equal("down2u-Setup-2.6.0-win-x64.exe", instArm64.AssetName);

            var portX64 = AppUpdateService.ParseReleaseJson(doc.RootElement, "2.5.0", isPortable: true, Architecture.X64);
            Assert.True(portX64.IsUpdateAvailable);
            Assert.True(portX64.IsPortableInstall);
            Assert.Equal("down2u-2.6.0-win-x64-portable.zip", portX64.AssetName);

            var portArm64 = AppUpdateService.ParseReleaseJson(doc.RootElement, "2.5.0", isPortable: true, Architecture.Arm64);
            Assert.True(portArm64.IsUpdateAvailable);
            Assert.True(portArm64.IsPortableInstall);
            Assert.Equal("down2u-2.6.0-win-arm64-portable.zip", portArm64.AssetName);
        }

        // Release with native ARM64 installer too: ARM64 prefers native ARM64 Setup, X64 strictly picks X64 Setup
        const string dualSetupReleaseJson = """
        {
          "tag_name": "v2.6.0",
          "html_url": "https://github.com/heart2gabs/down2u/releases/tag/v2.6.0",
          "assets": [
            { "name": "down2u-Setup-2.6.0-win-x64.exe", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/down2u-Setup-2.6.0-win-x64.exe" },
            { "name": "down2u-Setup-2.6.0-win-arm64.exe", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/down2u-Setup-2.6.0-win-arm64.exe" },
            { "name": "CHECKSUMS.txt", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/CHECKSUMS.txt" }
          ]
        }
        """;
        using (var doc = JsonDocument.Parse(dualSetupReleaseJson))
        {
            var instArmNative = AppUpdateService.ParseReleaseJson(doc.RootElement, "2.5.0", isPortable: false, Architecture.Arm64);
            Assert.True(instArmNative.IsUpdateAvailable);
            Assert.False(instArmNative.IsPortableInstall);
            Assert.Equal("down2u-Setup-2.6.0-win-arm64.exe", instArmNative.AssetName);

            var instX64Only = AppUpdateService.ParseReleaseJson(doc.RootElement, "2.5.0", isPortable: false, Architecture.X64);
            Assert.True(instX64Only.IsUpdateAvailable);
            Assert.Equal("down2u-Setup-2.6.0-win-x64.exe", instX64Only.AssetName);
        }

        // Missing Setup installer: installed channel MUST NOT fall back to portable ZIP; flags ManualUpdateRequired
        const string portableOnlyReleaseJson = """
        {
          "tag_name": "v2.6.0",
          "html_url": "https://github.com/heart2gabs/down2u/releases/tag/v2.6.0",
          "assets": [
            { "name": "down2u-2.6.0-win-x64-portable.zip", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/down2u-2.6.0-win-x64-portable.zip" },
            { "name": "down2u-2.6.0-win-arm64-portable.zip", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/down2u-2.6.0-win-arm64-portable.zip" },
            { "name": "CHECKSUMS.txt", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/CHECKSUMS.txt" }
          ]
        }
        """;
        using (var doc = JsonDocument.Parse(portableOnlyReleaseJson))
        {
            foreach (var arch in new[] { Architecture.X64, Architecture.Arm64 })
            {
                var missingSetup = AppUpdateService.ParseReleaseJson(doc.RootElement, "2.5.0", isPortable: false, arch);
                Assert.False(missingSetup.IsUpdateAvailable);
                Assert.False(missingSetup.IsPortableInstall);
                Assert.Null(missingSetup.AssetName);
                Assert.True(missingSetup.ManualUpdateRequired);
            }
        }

        // Missing ARM64 portable ZIP: portable ARM64 MUST NOT fall back to x64 ZIP or Setup.exe
        const string missingArmZipJson = """
        {
          "tag_name": "v2.6.0",
          "html_url": "https://github.com/heart2gabs/down2u/releases/tag/v2.6.0",
          "assets": [
            { "name": "down2u-Setup-2.6.0-win-x64.exe", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/down2u-Setup-2.6.0-win-x64.exe" },
            { "name": "down2u-2.6.0-win-x64-portable.zip", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/down2u-2.6.0-win-x64-portable.zip" },
            { "name": "CHECKSUMS.txt", "browser_download_url": "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/CHECKSUMS.txt" }
          ]
        }
        """;
        using (var doc = JsonDocument.Parse(missingArmZipJson))
        {
            var missingArmZip = AppUpdateService.ParseReleaseJson(doc.RootElement, "2.5.0", isPortable: true, Architecture.Arm64);
            Assert.False(missingArmZip.IsUpdateAvailable);
            Assert.True(missingArmZip.IsPortableInstall);
            Assert.Null(missingArmZip.AssetName);
            Assert.True(missingArmZip.ManualUpdateRequired);
        }

        // Defense-in-depth execution guard: installed AppUpdateService refuses any ZIP / portable channel switch
        var installedPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug029"));
        Assert.False(installedPaths.IsPortableMode);
        using var http = new HttpClient();
        var svc = new AppUpdateService(installedPaths, http, new DiagnosticsLogger(installedPaths), "2.5.0");

        var forgedZipUpdate = new AppUpdateInfo(
            CurrentVersion: "2.5.0",
            LatestVersion: "2.6.0",
            IsUpdateAvailable: true,
            ReleaseNotes: null,
            ReleaseHtmlUrl: "https://github.com/heart2gabs/down2u/releases/tag/v2.6.0",
            AssetName: "down2u-2.6.0-win-arm64-portable.zip",
            AssetDownloadUrl: "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/down2u-2.6.0-win-arm64-portable.zip",
            ChecksumsDownloadUrl: "https://github.com/heart2gabs/down2u/releases/download/v2.6.0/CHECKSUMS.txt",
            IsPortableInstall: false);
        Assert.False(await svc.DownloadAndApplyUpdateAsync(forgedZipUpdate));

        var forgedChannelSwitch = forgedZipUpdate with { IsPortableInstall = true };
        Assert.False(await svc.DownloadAndApplyUpdateAsync(forgedChannelSwitch));
    }

    // ==================== BUG-033: Portable mode must not hijack installed URI protocol ====================

    [Fact]
    public void Bug033_UriProtocolPolicy_PreservesInstalledOwnerAcrossPortableLaunchMoveAndRemoval()
    {
        var installedExe = @"C:\Users\Alice\AppData\Local\Programs\down2u\down2u.exe";
        var portableExeA = @"D:\USB\down2u-portable\down2u.exe";
        var portableExeB = @"D:\Moved\down2u-portable\down2u.exe";
        var installedCmd = $"\"{installedExe}\" \"%1\"";
        var portableCmdA = $"\"{portableExeA}\" \"%1\"";

        Assert.Equal(installedExe, UriProtocolRegistrationPolicy.TryExtractExecutablePath(installedCmd));
        Assert.Equal(portableExeA, UriProtocolRegistrationPolicy.TryExtractExecutablePath($"{portableExeA} \"%1\""));

        // Order 1: Installed registers first -> Portable starts -> Portable MUST NOT overwrite HKCU
        var existingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { installedExe, portableExeA };
        Assert.True(UriProtocolRegistrationPolicy.ShouldWritePerUserRegistration(
            isPortableMode: false, installedExe, existingHkcuCommand: null, existingHklmCommand: null, existingFiles.Contains));
        Assert.False(UriProtocolRegistrationPolicy.ShouldWritePerUserRegistration(
            isPortableMode: true, portableExeA, existingHkcuCommand: installedCmd, existingHklmCommand: null, existingFiles.Contains));

        // Move and remove portable: portable cannot remove installed copy's registration; installed remains intact
        existingFiles.Remove(portableExeA);
        existingFiles.Add(portableExeB);
        Assert.False(UriProtocolRegistrationPolicy.ShouldRemovePerUserRegistration(portableExeA, installedCmd));
        Assert.False(UriProtocolRegistrationPolicy.ShouldWritePerUserRegistration(
            isPortableMode: true, portableExeB, existingHkcuCommand: installedCmd, existingHklmCommand: null, existingFiles.Contains));
        Assert.True(UriProtocolRegistrationPolicy.ShouldRemovePerUserRegistration(installedExe, installedCmd));

        // Per-machine HKLM installed app (HKCU empty): Portable MUST NOT create a shadowing HKCU override
        Assert.False(UriProtocolRegistrationPolicy.ShouldWritePerUserRegistration(
            isPortableMode: true, portableExeB, existingHkcuCommand: null, existingHklmCommand: installedCmd, existingFiles.Contains));

        // Order 2: Reverse order (Portable first on clean machine -> Installed claims -> Portable preserves Installed)
        var reverseFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { portableExeA };
        Assert.True(UriProtocolRegistrationPolicy.ShouldWritePerUserRegistration(
            isPortableMode: true, portableExeA, existingHkcuCommand: null, existingHklmCommand: null, reverseFiles.Contains));
        reverseFiles.Add(installedExe);
        Assert.True(UriProtocolRegistrationPolicy.ShouldWritePerUserRegistration(
            isPortableMode: false, installedExe, existingHkcuCommand: portableCmdA, existingHklmCommand: null, reverseFiles.Contains));
        Assert.False(UriProtocolRegistrationPolicy.ShouldWritePerUserRegistration(
            isPortableMode: true, portableExeA, existingHkcuCommand: installedCmd, existingHklmCommand: null, reverseFiles.Contains));

        // Portable-only machine where portable folder moved (old path gone): new portable location repairs stale entry
        var movedPortableOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { portableExeB };
        Assert.True(UriProtocolRegistrationPolicy.ShouldWritePerUserRegistration(
            isPortableMode: true, portableExeB, existingHkcuCommand: portableCmdA, existingHklmCommand: null, movedPortableOnly.Contains));

        // Explicit user opt-in in portable mode is respected
        Assert.True(UriProtocolRegistrationPolicy.ShouldWritePerUserRegistration(
            isPortableMode: true, portableExeB, existingHkcuCommand: installedCmd, existingHklmCommand: null, existingFiles.Contains, explicitUserOptIn: true));
    }

    // ==================== BUG-031: Strict companion JSON/payload contract & API version compatibility ====================

    [Fact]
    public async Task Bug031_CompanionProtocol_RejectsEmptyMalformedAndFlagsLegacyApiVersion()
    {
        // 1. Desktop bridge /api/ping advertises apiVersion=2 and minApiVersion=2
        var bridgePaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug031"));
        var logger = new DiagnosticsLogger(bridgePaths);
        var settings = new SettingsService(bridgePaths);
        var factory = new SqliteConnectionFactory(bridgePaths);
        var historyRepo = new SqliteHistoryRepository(factory);
        await historyRepo.InitializeAsync();
        using var http = new HttpClient();
        var updateSvc = new AppUpdateService(bridgePaths, http, logger, "2.5.0");
        var analyzer = new MockMediaAnalysisService();
        var downloadMgr = new StubDownloadManager();
        using var bridge = new CompanionBridgeServer(analyzer, downloadMgr, historyRepo, settings, updateSvc, logger);

        var port = GetFreeLoopbackPort();
        Assert.True(bridge.Start(port));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/ping");
            req.Headers.Add("Origin", "moz-extension://12345678-1234-1234-1234-123456789abc");
            using var resp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var pingDoc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("down2u", pingDoc.RootElement.GetProperty("app").GetString());
            Assert.Equal(2, pingDoc.RootElement.GetProperty("apiVersion").GetInt32());
            Assert.Equal(2, pingDoc.RootElement.GetProperty("minApiVersion").GetInt32());
            Assert.True(pingDoc.RootElement.GetProperty("ready").GetBoolean());
        }
        finally
        {
            bridge.Stop();
        }

        // 2. Verify BOTH Chromium and Firefox background.js + popup.js against truncated JSON, 204, 403, offline, v1 and v2
        var repoRoot = FindRepositoryRoot();
        var scriptPath = Path.Combine(_tempDir, "verify_bug031.cjs");
        const string harness = """
            const fs = require('fs');
            const path = require('path');
            const vm = require('vm');
            const assert = require('assert');

            const repoRoot = process.argv[2];

            function makeResponse(status, rawBody, failJson = false) {
              return {
                ok: status >= 200 && status < 300,
                status,
                async text() { return rawBody; },
                async json() {
                  if (failJson) throw new SyntaxError('Unexpected end of JSON input');
                  return JSON.parse(rawBody);
                }
              };
            }

            async function runWorkerSuite(scriptRelPath, isFirefox) {
              const code = fs.readFileSync(path.join(repoRoot, scriptRelPath), 'utf8');
              let messageListener = null;
              let fetchImpl = null;
              const storage = {};
              const extApi = {
                storage: {
                  local: {
                    async get(defaults) { return { ...defaults, ...storage }; },
                    async set(obj) { Object.assign(storage, obj); },
                    async remove(k) { delete storage[k]; }
                  }
                },
                action: { setBadgeBackgroundColor() {}, setBadgeTextColor() {}, setBadgeText() {} },
                alarms: { create() {}, clear() {}, onAlarm: { addListener() {} } },
                runtime: {
                  onMessage: { addListener(fn) { messageListener = fn; } },
                  onInstalled: { addListener() {} },
                  onStartup: { addListener() {} }
                },
                contextMenus: {
                  removeAll(cb) { if (isFirefox && cb) throw new TypeError('No callback'); if (cb) cb(); return Promise.resolve(); },
                  create(item, cb) { if (isFirefox && cb) throw new TypeError('No callback'); if (cb) cb(); return item.id; },
                  onClicked: { addListener() {} }
                }
              };

              const sandbox = {
                console, setTimeout, clearTimeout, AbortController, URL, Promise, Set, Number, Object, Array, JSON, Error, TypeError,
                fetch: (...args) => fetchImpl(...args)
              };
              sandbox.globalThis = sandbox;
              if (isFirefox) sandbox.browser = extApi;
              else sandbox.chrome = extApi;

              vm.runInNewContext(code, sandbox, { filename: scriptRelPath });
              assert.ok(messageListener, 'onMessage listener not registered');

              const sendMsg = (msg) => {
                if (isFirefox) return messageListener(msg, {});
                return new Promise((resolve) => {
                  const keepOpen = messageListener(msg, {}, resolve);
                  if (keepOpen !== true) resolve(undefined);
                });
              };

              // 200 truncated JSON on ANALYZE -> must NOT be ok
              fetchImpl = async () => makeResponse(200, '{"title":', true);
              const badAnalyze = await sendMsg({ type: 'DOWN2U_ANALYZE', url: 'https://example.org/v' });
              assert.strictEqual(badAnalyze.ok, false);
              assert.strictEqual(badAnalyze.protocolError, true);

              // 200 empty object on ANALYZE -> must NOT be ok
              fetchImpl = async () => makeResponse(200, '{}');
              const emptyAnalyze = await sendMsg({ type: 'DOWN2U_ANALYZE', url: 'https://example.org/v' });
              assert.strictEqual(emptyAnalyze.ok, false);
              assert.strictEqual(emptyAnalyze.protocolError, true);

              // 204 No Content on DOWNLOAD -> must NOT be ok
              fetchImpl = async () => makeResponse(204, '');
              const noContentDl = await sendMsg({ type: 'DOWN2U_DOWNLOAD', payload: { url: 'https://example.org/v' } });
              assert.strictEqual(noContentDl.ok, false);
              assert.strictEqual(noContentDl.protocolError, true);

              // 403 Forbidden -> ok=false, offline=false
              fetchImpl = async () => makeResponse(403, JSON.stringify({ error: 'Origin not allowed.' }));
              const forbidden = await sendMsg({ type: 'DOWN2U_ANALYZE', url: 'https://example.org/v' });
              assert.strictEqual(forbidden.ok, false);
              assert.strictEqual(forbidden.offline, false);

              // Network offline -> ok=false, offline=true
              fetchImpl = async () => { throw new Error('ECONNREFUSED'); };
              const offline = await sendMsg({ type: 'DOWN2U_ANALYZE', url: 'https://example.org/v' });
              assert.strictEqual(offline.ok, false);
              assert.strictEqual(offline.offline, true);

              // PING apiVersion 1 -> online=true, compatible=false, unsupportedVersion=true
              fetchImpl = async () => makeResponse(200, JSON.stringify({ version: '1.0', apiVersion: 1, activeCount: 2 }));
              const pingV1 = await sendMsg({ type: 'DOWN2U_PING' });
              assert.strictEqual(pingV1.online, true);
              assert.strictEqual(pingV1.compatible, false);
              assert.strictEqual(pingV1.unsupportedVersion, true);
              assert.strictEqual(pingV1.minApiVersion, 2);

              // PING 200 empty body -> online=false, protocolError=true
              fetchImpl = async () => makeResponse(200, '');
              const pingEmpty = await sendMsg({ type: 'DOWN2U_PING' });
              assert.strictEqual(pingEmpty.online, false);
              assert.strictEqual(pingEmpty.protocolError, true);

              // PING apiVersion 2 valid -> online=true, compatible=true
              fetchImpl = async () => makeResponse(200, JSON.stringify({ app: 'down2u', version: '2.5.0', apiVersion: 2, minApiVersion: 2, ready: true, authRequired: true, paired: true }));
              const pingV2 = await sendMsg({ type: 'DOWN2U_PING' });
              assert.strictEqual(pingV2.online, true);
              assert.strictEqual(pingV2.compatible, true);
              assert.strictEqual(pingV2.unsupportedVersion, false);

              // QUEUE missing items array -> protocolError=true
              fetchImpl = async () => makeResponse(200, JSON.stringify({ activeCount: 1 }));
              const badQueue = await sendMsg({ type: 'DOWN2U_QUEUE' });
              assert.strictEqual(badQueue.ok, false);
              assert.strictEqual(badQueue.protocolError, true);

              // QUEUE valid v2 -> ok=true
              fetchImpl = async () => makeResponse(200, JSON.stringify({ activeCount: 0, items: [] }));
              const goodQueue = await sendMsg({ type: 'DOWN2U_QUEUE' });
              assert.strictEqual(goodQueue.ok, true);

              // ANALYZE valid v2 -> ok=true
              fetchImpl = async () => makeResponse(200, JSON.stringify({ url: 'https://example.org/v', title: 'Clip' }));
              const goodAnalyze = await sendMsg({ type: 'DOWN2U_ANALYZE', url: 'https://example.org/v' });
              assert.strictEqual(goodAnalyze.ok, true);
              assert.strictEqual(goodAnalyze.data.title, 'Clip');

              // DOWNLOAD valid v2 -> ok=true
              fetchImpl = async () => makeResponse(200, JSON.stringify({ ok: true, jobId: 'job-123' }));
              const goodDl = await sendMsg({ type: 'DOWN2U_DOWNLOAD', payload: { url: 'https://example.org/v' } });
              assert.strictEqual(goodDl.ok, true);
              assert.strictEqual(goodDl.data.jobId, 'job-123');
            }

            (async () => {
              await runWorkerSuite('extension/down2u-companion/background.js', false);
              await runWorkerSuite('extension/down2u-companion-firefox/background.js', true);
              console.log('BUG031_OK');
            })().catch((err) => { console.error(err); process.exit(1); });
            """;

        await File.WriteAllTextAsync(scriptPath, harness, new UTF8Encoding(false));
        var nodeResult = await RunNodeScriptAsync(scriptPath, repoRoot);
        Assert.True(nodeResult.ExitCode == 0, $"BUG-031 Node verification failed:\nSTDOUT: {nodeResult.StdOut}\nSTDERR: {nodeResult.StdErr}");
        Assert.Contains("BUG031_OK", nodeResult.StdOut);
    }

    // ==================== BUG-030: Firefox Promise API compatibility (contextMenus & tabs.create) ====================

    [Fact]
    public async Task Bug030_CompanionFirefoxAndChromium_RegisterFourMenusAndLaunchProtocolCleanly()
    {
        var repoRoot = FindRepositoryRoot();
        var scriptPath = Path.Combine(_tempDir, "verify_bug030.cjs");
        const string harness = """
            const fs = require('fs');
            const path = require('path');
            const vm = require('vm');
            const assert = require('assert');

            const repoRoot = process.argv[2];

            async function verifyBackgroundMenus(scriptRelPath, isFirefox) {
              const code = fs.readFileSync(path.join(repoRoot, scriptRelPath), 'utf8');
              const installedListeners = [];
              const startupListeners = [];
              let createdMenus = [];
              let callbackViolation = false;

              const extApi = {
                storage: { local: { async get(d) { return d; }, async set() {}, async remove() {} } },
                action: { setBadgeBackgroundColor() {}, setBadgeTextColor() {}, setBadgeText() {} },
                alarms: { create() {}, clear() {}, onAlarm: { addListener() {} } },
                runtime: {
                  lastError: null,
                  onMessage: { addListener() {} },
                  onInstalled: { addListener(fn) { installedListeners.push(fn); } },
                  onStartup: { addListener(fn) { startupListeners.push(fn); } }
                },
                contextMenus: {
                  removeAll(cb) {
                    if (isFirefox && arguments.length > 0) {
                      callbackViolation = true;
                      throw new TypeError('browser.contextMenus.removeAll does not accept callbacks');
                    }
                    createdMenus = [];
                    if (cb) {
                      setTimeout(() => cb(), 5);
                      return undefined;
                    }
                    return new Promise((resolve) => setTimeout(resolve, 5));
                  },
                  create(item, cb) {
                    if (isFirefox && arguments.length > 1) {
                      callbackViolation = true;
                      throw new TypeError('browser.contextMenus.create does not accept callbacks');
                    }
                    createdMenus.push(item.id);
                    if (cb) cb();
                    return item.id;
                  },
                  onClicked: { addListener() {} }
                }
              };

              const sandbox = {
                console, setTimeout, clearTimeout, AbortController, URL, Promise, Set, Number, Object, Array, JSON, Error, TypeError,
                fetch: async () => ({ ok: false, status: 503, async text() { return ''; } })
              };
              sandbox.globalThis = sandbox;
              if (isFirefox) sandbox.browser = extApi;
              else sandbox.chrome = extApi;

              vm.runInNewContext(code, sandbox, { filename: scriptRelPath });

              // Trigger BOTH onInstalled and onStartup back-to-back to verify serialized registration without duplicates
              installedListeners.forEach((fn) => fn());
              startupListeners.forEach((fn) => fn());
              await new Promise((resolve) => setTimeout(resolve, 60));

              assert.strictEqual(callbackViolation, false, `Callback passed under strict Firefox Promise API in ${scriptRelPath}`);
              assert.deepStrictEqual(createdMenus, [
                'down2u-quick-mp4',
                'down2u-audio-mp3',
                'down2u-thumb-jpg',
                'down2u-sub-txt'
              ]);
            }

            function makeMockEl(tag = 'div') {
              const listeners = {};
              const classes = new Set();
              const el = {
                tagName: tag.toUpperCase(),
                children: [],
                dataset: {},
                textContent: '',
                value: '',
                checked: false,
                disabled: false,
                className: '',
                classList: {
                  add(...c) { c.forEach((x) => classes.add(x)); el.className = [...classes].join(' '); },
                  remove(...c) { c.forEach((x) => classes.delete(x)); el.className = [...classes].join(' '); },
                  contains(x) { return classes.has(x); }
                },
                addEventListener(ev, fn) { (listeners[ev] ||= []).push(fn); },
                click() { (listeners.click || []).forEach((fn) => fn()); },
                appendChild(c) { el.children.push(c); return c; },
                append(...cs) { el.children.push(...cs); },
                focus() {}
              };
              return el;
            }

            async function verifyPopupLaunchAndCompat(scriptRelPath, isFirefox, failTabCreate, pingResponse) {
              const code = fs.readFileSync(path.join(repoRoot, scriptRelPath), 'utf8');
              const byId = {};
              for (const id of [
                'status-pill', 'content', 'toast', 'toggle-floating', 'site-toggle-row',
                'toggle-disable-site', 'toggle-disable-site-label', 'queue-section',
                'queue-count', 'queue-list', 'toggle-shortcuts', 'sc-in', 'sc-out', 'sc-dl', 'sc-reset'
              ]) {
                byId[id] = makeMockEl('div');
              }

              let callbackViolation = false;
              let tabsCreateCalls = [];
              let tabsRemoveCalls = [];

              const extApi = {
                storage: { local: { async get(d) { return d; }, async set() {} } },
                runtime: {
                  lastError: null,
                  async sendMessage(msg) {
                    if (msg.type === 'DOWN2U_PING') return pingResponse;
                    return { ok: false, offline: true };
                  }
                },
                tabs: {
                  async query() { return [{ url: 'https://www.youtube.com/watch?v=test' }]; },
                  create(props, cb) {
                    if (isFirefox && arguments.length > 1) {
                      callbackViolation = true;
                      throw new TypeError('browser.tabs.create does not accept callbacks');
                    }
                    tabsCreateCalls.push(props);
                    if (failTabCreate) {
                      if (isFirefox) return Promise.reject(new Error('Protocol blocked by Firefox'));
                      extApi.runtime.lastError = { message: 'Protocol blocked by Chrome' };
                      if (cb) cb(undefined);
                      extApi.runtime.lastError = null;
                      return undefined;
                    }
                    const tab = { id: 77 };
                    if (cb) { cb(tab); return undefined; }
                    return Promise.resolve(tab);
                  },
                  remove(id, cb) {
                    if (isFirefox && arguments.length > 1) {
                      callbackViolation = true;
                      throw new TypeError('browser.tabs.remove does not accept callbacks');
                    }
                    tabsRemoveCalls.push(id);
                    if (cb) { cb(); return undefined; }
                    return Promise.resolve();
                  }
                }
              };

              const pendingTimers = [];
              const sandbox = {
                console, URL, Promise, Set, Number, Object, Array, JSON, Error, TypeError,
                setTimeout(fn, ms) { const h = { fn, ms }; pendingTimers.push(h); return h; },
                clearTimeout() {},
                setInterval() { return 1; },
                clearInterval() {},
                document: {
                  getElementById(id) { return byId[id] || makeMockEl(); },
                  createElement(tag) { return makeMockEl(tag); }
                },
                window: { addEventListener() {} }
              };
              sandbox.globalThis = sandbox;
              if (isFirefox) sandbox.browser = extApi;
              else sandbox.chrome = extApi;

              vm.runInNewContext(code, sandbox, { filename: scriptRelPath });
              await new Promise((r) => setTimeout(r, 20));

              return { byId, callbackViolation, tabsCreateCalls, tabsRemoveCalls, pendingTimers };
            }

            function findButtonByText(root, label) {
              if (!root) return null;
              if (root.tagName === 'BUTTON' && root.textContent === label) return root;
              for (const child of root.children || []) {
                const hit = findButtonByText(child, label);
                if (hit) return hit;
              }
              return null;
            }

            (async () => {
              // 1. Background context menus under BOTH Chromium and strict Firefox Promise API
              await verifyBackgroundMenus('extension/down2u-companion/background.js', false);
              await verifyBackgroundMenus('extension/down2u-companion-firefox/background.js', true);

              // 2. Popup "Abrir down2u" success under strict Firefox Promise API (zero callbacks!)
              const ffOk = await verifyPopupLaunchAndCompat('extension/down2u-companion-firefox/popup.js', true, false, { online: false });
              const openBtnOk = findButtonByText(ffOk.byId['content'], 'Abrir down2u');
              assert.ok(openBtnOk, 'Abrir down2u button missing');
              openBtnOk.click();
              await new Promise((r) => setTimeout(r, 20));
              assert.strictEqual(ffOk.callbackViolation, false);
              assert.strictEqual(ffOk.tabsCreateCalls.length, 1);
              assert.strictEqual(ffOk.tabsCreateCalls[0].url, 'down2u://open');
              // Trigger 1500ms cleanup timer to verify tabs.remove also passes zero callbacks
              const removeTimer = ffOk.pendingTimers.find((t) => t.ms === 1500);
              assert.ok(removeTimer, 'Expected 1500ms tab cleanup timer');
              removeTimer.fn();
              await new Promise((r) => setTimeout(r, 10));
              assert.strictEqual(ffOk.callbackViolation, false);
              assert.deepStrictEqual(ffOk.tabsRemoveCalls, [77]);

              // 3. Popup "Abrir down2u" failure shows explicit error toast in BOTH Firefox & Chromium
              for (const [p, isFf] of [
                ['extension/down2u-companion-firefox/popup.js', true],
                ['extension/down2u-companion/popup.js', false]
              ]) {
                const failRun = await verifyPopupLaunchAndCompat(p, isFf, true, { online: false });
                const btn = findButtonByText(failRun.byId['content'], 'Abrir down2u');
                assert.ok(btn);
                btn.click();
                await new Promise((r) => setTimeout(r, 20));
                assert.strictEqual(failRun.callbackViolation, false);
                assert.ok(failRun.byId['toast'].className.includes('error'), `Expected error toast on launch failure in ${p}`);
                assert.ok(failRun.byId['toast'].textContent.includes('Não foi possível abrir o down2u'), `Unexpected toast text: ${failRun.byId['toast'].textContent}`);
              }

              // 4. Popup incompatible v1 ping shows "Atualizar" instead of active state
              const v1Run = await verifyPopupLaunchAndCompat('extension/down2u-companion-firefox/popup.js', true, false, {
                online: true, compatible: false, unsupportedVersion: true, apiVersion: 1, minApiVersion: 2
              });
              assert.strictEqual(v1Run.byId['status-pill'].textContent, 'Atualizar');

              console.log('BUG030_OK');
            })().catch((err) => { console.error(err); process.exit(1); });
            """;

        await File.WriteAllTextAsync(scriptPath, harness, new UTF8Encoding(false));
        var nodeResult = await RunNodeScriptAsync(scriptPath, repoRoot);
        Assert.True(nodeResult.ExitCode == 0, $"BUG-030 Node verification failed:\nSTDOUT: {nodeResult.StdOut}\nSTDERR: {nodeResult.StdErr}");
        Assert.Contains("BUG030_OK", nodeResult.StdOut);
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "UniversalVideoDownloader.slnx")) &&
                File.Exists(Path.Combine(dir.FullName, "extension", "down2u-companion", "background.js")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root from test output directory.");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunNodeScriptAsync(string scriptPath, string repoRoot)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "node",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add(repoRoot);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start node process.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class MockMediaAnalysisService : IMediaAnalysisService
    {
        public Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MediaAnalysisResult
            {
                SourceUrl = rawUrl,
                Title = "Mock Media",
                Platform = PlatformRegistry.Detect(new Uri(rawUrl)),
                Items =
                [
                    new MediaItemInfo
                    {
                        Id = "mock-1",
                        SourceUrl = rawUrl,
                        Title = "Mock Media",
                        MediaKind = MediaKind.Video
                    }
                ]
            });
    }

    private sealed class StubDownloadManager : IDownloadManager
    {
        public event EventHandler<DownloadJob>? JobAdded { add { } remove { } }
        public event EventHandler<DownloadJob>? JobUpdated { add { } remove { } }
        public event EventHandler<DownloadJob>? JobRemoved { add { } remove { } }
        public event EventHandler<DownloadJob>? JobCompleted { add { } remove { } }
        public event EventHandler<DownloadJob>? JobFailed { add { } remove { } }
        public IReadOnlyList<DownloadJob> GetSnapshot() => [];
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
