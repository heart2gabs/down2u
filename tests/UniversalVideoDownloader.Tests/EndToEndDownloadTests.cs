using System.Diagnostics;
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
using Xunit.Abstractions;

namespace UniversalVideoDownloader.Tests;

/// <summary>
/// Live end-to-end tests that execute real analysis, real video/audio downloads, and FFprobe verification
/// using public Creative Commons / open-source content (never simulated).
/// </summary>
public sealed class EndToEndDownloadTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;
    private readonly AppPaths _paths;

    public EndToEndDownloadTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "uvd-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    [Trait("Category", "LiveE2E")]
    public async Task EndToEnd_AnalyzeAndDownloadPublicVideoAndAudio_VerifiedWithFfprobe()
    {
        using var runner = new ProcessRunner();
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        await settings.LoadAsync();
        var deps = new DependencyManager(_paths, settings, runner, http, logger);

        // Reuse locally verified down2u tools if present; otherwise download official SHA-256 verified binaries
        var localDown2uBin = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "down2u", "bin");
        if (DependencyManager.HasRecordedIntegrity(Path.Combine(localDown2uBin, "yt-dlp.exe")) &&
            DependencyManager.HasRecordedIntegrity(Path.Combine(localDown2uBin, "ffmpeg.exe")) &&
            DependencyManager.HasRecordedIntegrity(Path.Combine(localDown2uBin, "ffprobe.exe")))
        {
            settings.Current.CustomDependenciesDirectory = localDown2uBin;
        }
        else
        {
            Assert.True(await deps.EnsureYtDlpAsync(), "Official verified yt-dlp download failed");
            Assert.True(await deps.EnsureFfmpegAsync(), "Official verified FFmpeg download failed");
        }

        var status = await deps.GetStatusAsync();
        Assert.True(status.IsYtDlpReady, "verified yt-dlp must be available for E2E test");
        Assert.True(status.IsFfmpegReady, "verified ffmpeg + ffprobe must be available for E2E test");

        var thumbs = new ThumbnailCache(_paths, http);
        var analysis = new MediaAnalysisService(
            [
                new ThreadsExtractor(http, logger),
                new KwaiExtractor(http, logger),
                new YtDlpExtractor(deps, runner, logger),
                new PublicMediaFallbackExtractor(http, logger)
            ],
            thumbs,
            logger);

        // 1. Analyze a short real public YouTube Creative Commons / iconic public short video ("Me at the zoo", 19s)
        var result = await analysis.AnalyzeAsync("https://www.youtube.com/watch?v=jNQXAC9IVRw");
        Assert.Equal("youtube", result.Platform.Id);
        Assert.NotEmpty(result.Items);
        Assert.NotEmpty(result.Items[0].Title);
        Assert.NotEmpty(result.Items[0].Formats);
        _output.WriteLine($"Analyzed YouTube: {result.Title} | Formats={result.Items[0].Formats.Count} | Res={string.Join(",", result.AvailableResolutions)}");

        // 2. Real download via DownloadManager (QuickMp4 + Metadata)
        var factory = new SqliteConnectionFactory(_paths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var dm = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, thumbs, runner, http, logger);
        await dm.InitializeAndRestoreQueueAsync();

        var downloadDir = Path.Combine(_tempDir, "downloads");
        var completedTcs = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progressUpdates = new List<double>();
        dm.JobUpdated += (_, j) =>
        {
            if (j.Status == DownloadStatus.Downloading && j.ProgressPercent > 0)
                lock (progressUpdates) progressUpdates.Add(j.ProgressPercent);
        };
        dm.JobCompleted += (_, job) => completedTcs.TrySetResult(job);
        dm.JobFailed += (_, job) => completedTcs.TrySetException(new Exception($"Download failed: {job.ErrorKind} {job.ErrorTechnicalDetails}"));

        var item = result.Items[0];
        var eval = FormatSelectionEngine.Evaluate(
            DownloadMode.QuickMp4, VideoQualityPreset.Sd480p, VideoContainer.Mp4,
            AudioFormat.Mp3, AudioBitrate.Kbps192, VideoCodecPreference.Auto,
            false, true, item.Formats);

        var job = await dm.EnqueueAsync(new DownloadRequest
        {
            Url = item.SourceUrl,
            Title = item.Title,
            Author = item.Author,
            PlatformId = item.PlatformId,
            PlatformName = item.PlatformName,
            ThumbnailUrl = item.ThumbnailUrl,
            Duration = item.Duration,
            Mode = DownloadMode.QuickMp4,
            VideoQuality = VideoQualityPreset.Sd480p,
            VideoContainer = VideoContainer.Mp4,
            PreserveMetadata = true,
            OutputDirectory = downloadDir,
            OrganizeByPlatform = true,
            FilenameTemplate = "{platform} - {title}",
            FormatSelectorOverride = eval.FormatSelector,
            RequiresConversion = eval.RequiresReencode,
            QualityLabel = eval.EffectiveQualityLabel,
            FormatLabel = "MP4",
            CodecLabel = eval.EffectiveCodecLabel
        });

        var doneJob = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(DownloadStatus.Completed, doneJob.Status);
        Assert.True(progressUpdates.Count > 0, "Expected real-time progress updates from yt-dlp during download");
        _output.WriteLine($"Captured {progressUpdates.Count} real-time progress ticks: {string.Join(", ", progressUpdates.Take(8).Select(p => $"{p:F1}%"))}");
        Assert.NotNull(doneJob.OutputFilePath);
        Assert.True(File.Exists(doneJob.OutputFilePath), $"Expected file on disk: {doneJob.OutputFilePath}");
        Assert.True(new FileInfo(doneJob.OutputFilePath!).Length > 100_000, "Downloaded MP4 should be non-trivial size");

        // Verify valid playable MP4 streams with ffprobe!
        var probe = await runner.RunBufferedAsync(status.FfprobePath, [
            "-v", "error", "-show_entries", "stream=codec_type,codec_name", "-of", "default=noprint_wrappers=1", doneJob.OutputFilePath!
        ]);
        Assert.Equal(0, probe.ExitCode);
        Assert.Contains("codec_type=video", probe.StandardOutput);
        Assert.Contains("codec_type=audio", probe.StandardOutput);
        _output.WriteLine($"Verified MP4 via FFprobe: {doneJob.OutputFilePath} ({ByteFormatter.FormatBytes(doneJob.TotalBytes)})");

        // Verify History persistence in SQLite
        var history = await historyRepo.QueryAsync();
        Assert.Single(history);
        Assert.Equal("youtube", history[0].PlatformId);

        // 3. Real Audio Extraction test (MP3 192 kbps)
        var audioTcs = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        dm.JobCompleted += (_, j) => { if (j.FormatLabel == "MP3") audioTcs.TrySetResult(j); };
        dm.JobFailed += (_, j) => { if (j.FormatLabel == "MP3") audioTcs.TrySetException(new Exception($"Audio failed: {j.ErrorKind} {j.ErrorTechnicalDetails}")); };

        await dm.EnqueueAsync(new DownloadRequest
        {
            Url = item.SourceUrl,
            Title = item.Title + " Audio",
            Author = item.Author,
            PlatformId = item.PlatformId,
            PlatformName = item.PlatformName,
            Mode = DownloadMode.AudioOnly,
            AudioFormat = AudioFormat.Mp3,
            AudioBitrate = AudioBitrate.Kbps192,
            PreserveMetadata = true,
            OutputDirectory = downloadDir,
            FilenameTemplate = "{title}",
            FormatSelectorOverride = "bestaudio/best",
            QualityLabel = "192 kbps",
            FormatLabel = "MP3",
            CodecLabel = "MP3"
        });

        var audioJob = await audioTcs.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(DownloadStatus.Completed, audioJob.Status);
        Assert.True(File.Exists(audioJob.OutputFilePath));
        var audioProbe = await runner.RunBufferedAsync(status.FfprobePath, [
            "-v", "error", "-show_entries", "stream=codec_type,codec_name", "-of", "default=noprint_wrappers=1", audioJob.OutputFilePath!
        ]);
        Assert.Equal(0, audioProbe.ExitCode);
        Assert.Contains("codec_name=mp3", audioProbe.StandardOutput);
        _output.WriteLine($"Verified MP3 via FFprobe: {audioJob.OutputFilePath} ({ByteFormatter.FormatBytes(audioJob.TotalBytes)})");

        await dm.ShutdownAsync();
    }
}
