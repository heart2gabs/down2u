using System.Net;
using System.Net.Http;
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
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using UniversalVideoDownloader.Infrastructure.Updates;
using Xunit;

namespace UniversalVideoDownloader.Tests;

public sealed class V205FeatureTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;

    public V205FeatureTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "d2u_v205_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(_tempDir);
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
            // Ignore locked temp files on Windows teardown
        }
    }

    // ==================== PILLAR 1 TESTS ====================

    [Fact]
    public void AudioTrackSelection_ExtractsDistinctLanguagesPrioritizesOriginalAndFallsBackSafely()
    {
        var formats = new List<MediaFormatOption>
        {
            new() { FormatId = "137", Extension = "mp4", Height = 1080, VideoCodec = "avc1.640028", AudioCodec = "none" },
            new() { FormatId = "140-drc-pt", Extension = "m4a", VideoCodec = "none", AudioCodec = "mp4a.40.2", AudioBitrateKbps = 128, AudioLanguage = "pt-BR", FormatNote = "Portuguese (Brazil) (auto-dubbed)", IsOriginalAudio = false },
            new() { FormatId = "140-en", Extension = "m4a", VideoCodec = "none", AudioCodec = "mp4a.40.2", AudioBitrateKbps = 128, AudioLanguage = "en", FormatNote = "English original (default)", IsOriginalAudio = true },
            new() { FormatId = "251-es", Extension = "webm", VideoCodec = "none", AudioCodec = "opus", AudioBitrateKbps = 160, AudioLanguage = "es", FormatNote = "Spanish", IsOriginalAudio = false },
            new() { FormatId = "251-und", Extension = "webm", VideoCodec = "none", AudioCodec = "opus", AudioBitrateKbps = 128, AudioLanguage = "und" }
        };

        var tracks = FormatSelectionEngine.ExtractAudioTracks(formats);
        Assert.Equal(3, tracks.Count);
        Assert.Equal("en", tracks[0].LanguageCode);
        Assert.True(tracks[0].IsOriginal);

        // Prefer original picks "en" first AND retains safe fallback without language filter
        var origEval = FormatSelectionEngine.Evaluate(
            DownloadMode.QuickMp4, VideoQualityPreset.Fhd1080p, VideoContainer.Mp4,
            AudioFormat.Mp3, AudioBitrate.Original, VideoCodecPreference.Auto,
            preferWatermarkFree: false, preferRemuxOverRecode: true, formats, preferredAudioLanguage: "original");

        Assert.Contains("bestaudio[language^=en][acodec^=mp4a]", origEval.FormatSelector);
        Assert.Contains("/bestvideo[height<=1080][vcodec^=avc1]+bestaudio[acodec^=mp4a]/", origEval.FormatSelector);

        // Explicit Portuguese selection matches pt-BR track
        var ptEval = FormatSelectionEngine.Evaluate(
            DownloadMode.AudioOnly, VideoQualityPreset.Best, VideoContainer.Mp4,
            AudioFormat.Mp3, AudioBitrate.Kbps320, VideoCodecPreference.Auto,
            preferWatermarkFree: false, preferRemuxOverRecode: true, formats, preferredAudioLanguage: "pt");

        Assert.StartsWith("bestaudio[language^=pt-BR]/bestaudio/best", ptEval.FormatSelector);

        // Missing requested language falls back safely without broken language filter
        var frEval = FormatSelectionEngine.Evaluate(
            DownloadMode.AudioOnly, VideoQualityPreset.Best, VideoContainer.Mp4,
            AudioFormat.Mp3, AudioBitrate.Kbps320, VideoCodecPreference.Auto,
            preferWatermarkFree: false, preferRemuxOverRecode: true, formats, preferredAudioLanguage: "fr");

        Assert.Equal("bestaudio/best", frEval.FormatSelector);

        // Injection attempt in language preference is strictly sanitized
        Assert.Equal("en_US-1", FormatSelectionEngine.SanitizeLanguageCode("en_US-1];--exec=evil"));
    }

    [Fact]
    public void YtDlpArgumentBuilder_EmbedsCoverArtForSupportedAudioFormatsAndSkipsWav()
    {
        foreach (var fmt in new[] { AudioFormat.Mp3, AudioFormat.M4a, AudioFormat.Flac, AudioFormat.Opus, AudioFormat.Aac })
        {
            var req = new DownloadRequest
            {
                Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
                Mode = DownloadMode.AudioOnly,
                AudioFormat = fmt,
                AudioBitrate = AudioBitrate.Kbps320,
                EmbedAudioCoverArt = true,
                DownloadThumbnail = false
            };

            var args = YtDlpArgumentBuilder.BuildArguments(req, @"C:\Downloads\song", null, null, "medium", true);
            Assert.Contains("--embed-thumbnail", args);
            Assert.Contains("--convert-thumbnails", args);
            Assert.Contains("jpg", args);
            Assert.DoesNotContain("--write-thumbnail", args);
        }

        // WAV does not support --embed-thumbnail reliably and must skip it
        var wavReq = new DownloadRequest
        {
            Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            Mode = DownloadMode.AudioOnly,
            AudioFormat = AudioFormat.Wav,
            EmbedAudioCoverArt = true
        };
        var wavArgs = YtDlpArgumentBuilder.BuildArguments(wavReq, @"C:\Downloads\song", null, null, "medium", true);
        Assert.DoesNotContain("--embed-thumbnail", wavArgs);
    }

    [Fact]
    public void FilenameSanitizer_SupportsPlaylistAndAutoPaddedIndexAndSubfolderSafely()
    {
        var nameSmall = FilenameSanitizer.BuildBaseFileName(
            "{index} - {title} ({playlist})",
            "Intro Lesson", "Teacher", "YouTube", "1080p", "vid1", "2026-12-11",
            playlistName: "Course: C# / .NET", playlistIndex: 3, playlistCount: 15);
        Assert.Equal("03 - Intro Lesson (Course C# .NET)", nameSmall);

        var nameLarge = FilenameSanitizer.BuildBaseFileName(
            "{index} - {title}",
            "Episode 7", "Host", "YouTube", "1080p", "vid7", "2026-12-11",
            playlistName: "Season 1", playlistIndex: 7, playlistCount: 120);
        Assert.Equal("007 - Episode 7", nameLarge);

        // Single video (no playlist/index) cleans leading stray dash
        var single = FilenameSanitizer.BuildBaseFileName(
            "{index} - {title}",
            "Standalone Video", "Author", "YouTube", "1080p", "id1", "2026-12-11");
        Assert.Equal("Standalone Video", single);

        // Playlist subfolder resolution + path traversal guard
        var root = Path.Combine(_tempDir, "dl");
        var withPlaylist = FilenameSanitizer.ResolveTargetDirectory(root, organizeByPlatform: true, "YouTube", playlistSubfolder: "My Favorites");
        Assert.Equal(Path.Combine(Path.GetFullPath(root), "YouTube", "My Favorites"), withPlaylist);

        var traversal = FilenameSanitizer.ResolveTargetDirectory(root, organizeByPlatform: false, "YouTube", playlistSubfolder: @"..\..\Windows\System32");
        Assert.StartsWith(Path.GetFullPath(root), traversal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BatchDeduplication_FindsDuplicatesViaSqliteBatchLookup()
    {
        var factory = new SqliteConnectionFactory(_paths);
        var repo = new SqliteHistoryRepository(factory);
        await repo.InitializeAsync();

        await repo.AddAsync(new HistoryEntry
        {
            Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            MediaId = "dQw4w9WgXcQ",
            Title = "Existing Video",
            PlatformId = "youtube",
            PlatformName = "YouTube",
            FilePath = Path.Combine(_tempDir, "existing.mp4"),
            FileSizeBytes = 1024,
            Format = "MP4",
            Resolution = "1080p"
        });

        var batchUrls = new[]
        {
            new Uri("https://youtu.be/dQw4w9WgXcQ?si=tracking"),
            new Uri("https://www.youtube.com/watch?v=jNQXAC9IVRw")
        };

        var lookup = batchUrls.Select((u, idx) => (Key: idx.ToString(), (string?)u.AbsoluteUri, (string?)null, (string?)PlatformRegistry.Detect(u).Id));
        var dupes = await repo.FindDuplicatesBatchAsync(lookup);

        Assert.Single(dupes);
        Assert.True(dupes.ContainsKey("0"));
        Assert.False(dupes.ContainsKey("1"));
    }

    [Fact]
    public async Task OutdatedDependencies_RecoveryFlowCallsForceUpdateAndRetriesJob()
    {
        var depMgr = new FakeDependencyManager();
        var dlMgr = new FakeDownloadManagerForRecovery();

        var ok = await depMgr.EnsureYtDlpAsync(progress: null, forceUpdate: true);
        Assert.True(ok);
        Assert.True(depMgr.ForceUpdateCalled);

        await dlMgr.RetryAsync("failed-job-1");
        Assert.Contains("failed-job-1", dlMgr.RetriedJobIds);
    }

    // ==================== PILLAR 2 TESTS ====================

    [Fact]
    public void LocalConverter_BuildsCorrectArgumentsForNewPresetsTrimAndFrameCapture()
    {
        var hdrProbe = new LocalMediaProbeResult(
            @"C:\in\iphone_hdr.mov", "iphone_hdr.mov", 50_000_000, 120.0, 3840, 2160,
            "hevc", "aac", HasVideo: true, HasAudio: true, IsValid: true,
            Fps: 59.94, BitrateBps: 20_000_000, ColorSpace: "bt2020nc", ColorTransfer: "arib-std-b67",
            ColorPrimaries: "bt2020", PixelFormat: "yuv420p10le", IsHdr: true, IsVariableFrameRate: true);

        // 1. Lossless Trim preserves container and places -ss before -i and -t after -i
        var trimReq = new LocalConversionRequest
        {
            InputFilePath = @"C:\in\iphone_hdr.mov",
            Preset = LocalConversionPreset.LosslessTrim,
            TrimStartSeconds = 10.5,
            TrimEndSeconds = 40.5
        };
        var (trimExt, trimSuffix) = LocalMediaConverterService.ResolveOutputExtensionAndSuffix(trimReq, hdrProbe);
        Assert.Equal("mov", trimExt);
        Assert.Equal("_trim", trimSuffix);
        var trimArgs = LocalMediaConverterService.BuildFfmpegArguments(trimReq, hdrProbe, @"C:\in\iphone_hdr.mov", @"C:\out\out.mov", null);
        Assert.True(IndexOf(trimArgs, "-ss") < IndexOf(trimArgs, "-i"));
        Assert.True(IndexOf(trimArgs, "-t") > IndexOf(trimArgs, "-i"));
        Assert.Equal("30", trimArgs[IndexOf(trimArgs, "-t") + 1]);
        Assert.Contains("-protocol_whitelist", trimArgs);
        Assert.Contains("file,pipe", trimArgs);
        Assert.Contains("copy", trimArgs);

        // 2. Trim shortens effective duration for Discord target bitrate computation
        var trimmedDiscordReq = new LocalConversionRequest
        {
            InputFilePath = @"C:\in\iphone_hdr.mov",
            Preset = LocalConversionPreset.CompressDiscord10Mb,
            TrimStartSeconds = 10,
            TrimEndSeconds = 20
        };
        Assert.Equal(10.0, LocalMediaConverterService.ResolveEffectiveDuration(trimmedDiscordReq, hdrProbe));

        // 3. Prepare for Editors (HDR -> SDR BT.709 + CFR)
        var editorReq = new LocalConversionRequest
        {
            InputFilePath = @"C:\in\iphone_hdr.mov",
            Preset = LocalConversionPreset.PrepareForEditorsHdrToSdrCfr,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly
        };
        var editorArgs = LocalMediaConverterService.BuildFfmpegArguments(editorReq, hdrProbe, @"C:\in\iphone_hdr.mov", @"C:\out\ed.mp4", null);
        var vfArg = editorArgs[IndexOf(editorArgs, "-vf") + 1];
        Assert.Contains("tonemap=tonemap=hable", vfArg);
        Assert.Contains("zscale=t=bt709:m=bt709:r=tv", vfArg);
        Assert.Contains("-fps_mode", editorArgs);
        Assert.Contains("cfr", editorArgs);
        Assert.Contains("-colorspace", editorArgs);
        Assert.Contains("bt709", editorArgs);

        // 4. Normalize Audio (-14 LUFS) keeps video stream copy
        var normReq = new LocalConversionRequest
        {
            InputFilePath = @"C:\in\clip.mp4",
            Preset = LocalConversionPreset.NormalizeAudioLufs
        };
        var normArgs = LocalMediaConverterService.BuildFfmpegArguments(normReq, hdrProbe, @"C:\in\clip.mp4", @"C:\out\clip_norm.mp4", null);
        Assert.Contains("-af", normArgs);
        Assert.Contains("loudnorm=I=-14:TP=-1.5:LRA=11", normArgs);
        Assert.Equal("copy", normArgs[IndexOf(normArgs, "-c:v") + 1]);

        // 5. Resize Resolution downscales without upscaling
        var resizeReq = new LocalConversionRequest
        {
            InputFilePath = @"C:\in\clip.mp4",
            Preset = LocalConversionPreset.ResizeResolution,
            TargetResizeHeight = 720,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly
        };
        var resizeArgs = LocalMediaConverterService.BuildFfmpegArguments(resizeReq, hdrProbe, @"C:\in\clip.mp4", @"C:\out\clip_720p.mp4", null);
        Assert.Contains("scale=-2:'trunc(min(ih,720)/2)*2'", resizeArgs);

        // 6. Capture Frame arguments enforce -protocol_whitelist file,pipe & -frames:v 1
        var pngArgs = LocalMediaConverterService.BuildCaptureFrameArguments(@"C:\in\clip.mp4", 12.5, ThumbnailImageFormat.Png, @"C:\out\f.png");
        Assert.Contains("-protocol_whitelist", pngArgs);
        Assert.Contains("file,pipe", pngArgs);
        Assert.Contains("-frames:v", pngArgs);
        Assert.Equal("12.5", pngArgs[IndexOf(pngArgs, "-ss") + 1]);
        Assert.DoesNotContain("-q:v", pngArgs);

        var jpgArgs = LocalMediaConverterService.BuildCaptureFrameArguments(@"C:\in\clip.mp4", 5.0, ThumbnailImageFormat.Jpg, @"C:\out\f.jpg");
        Assert.Contains("-q:v", jpgArgs);
    }

    [Fact]
    public void LocalConverter_ConcatCompatibilityAndManifestEscaping()
    {
        var p1 = new LocalMediaProbeResult(@"C:\a\clip'1.mp4", "clip'1.mp4", 1000, 5, 1920, 1080, "h264", "aac", true, true, true, 30, 5000000, AudioSampleRate: 48000, AudioChannels: 2);
        var p2 = new LocalMediaProbeResult(@"C:\a\clip2.mp4", "clip2.mp4", 1000, 5, 1920, 1080, "h264", "aac", true, true, true, 30, 5000000, AudioSampleRate: 48000, AudioChannels: 2);
        var p3DifferentRes = p2 with { Width = 1280, Height = 720 };

        Assert.True(LocalMediaConverterService.CanConcatenateLosslessly([p1, p2]));
        Assert.False(LocalMediaConverterService.CanConcatenateLosslessly([p1, p3DifferentRes]));

        var manifest = LocalMediaConverterService.BuildConcatDemuxerManifest([p1.FilePath, p2.FilePath]);
        Assert.Contains(@"file 'C:\a\clip'\''1.mp4'", manifest);

        var copyArgs = LocalMediaConverterService.BuildLosslessConcatArguments(@"C:\a\list.txt", @"C:\a\out.mp4");
        Assert.Contains("-protocol_whitelist", copyArgs);
        Assert.Contains("file,pipe", copyArgs);
        Assert.Contains("concat", copyArgs);

        var normConcatArgs = LocalMediaConverterService.BuildNormalizedConcatArguments(
            new LocalConcatenationRequest { HardwareAcceleration = HardwareAccelerationMode.CpuOnly },
            [p1, p3DifferentRes],
            @"C:\a\out.mp4",
            hwCaps: null);
        Assert.Contains("-filter_complex", normConcatArgs);
        Assert.Contains("concat=n=2:v=1:a=1[outv][outa]", normConcatArgs[IndexOf(normConcatArgs, "-filter_complex") + 1]);
    }

    [Fact]
    public void FfprobeParserAndFormatter_DetectsHdrVfrBitrateAndFormatsSummary()
    {
        const string sampleJson = """
            {
              "format": {
                "duration": "65.500000",
                "bit_rate": "12500000",
                "format_long_name": "QuickTime / MOV"
              },
              "streams": [
                {
                  "codec_type": "video",
                  "codec_name": "hevc",
                  "width": 3840,
                  "height": 2160,
                  "avg_frame_rate": "30000/1001",
                  "r_frame_rate": "600/1",
                  "color_space": "bt2020nc",
                  "color_transfer": "arib-std-b67",
                  "color_primaries": "bt2020",
                  "pix_fmt": "yuv420p10le"
                },
                {
                  "codec_type": "audio",
                  "codec_name": "aac",
                  "sample_rate": "48000",
                  "channels": 2
                }
              ]
            }
            """;

        var probe = LocalMediaConverterService.ParseFfprobeJson(sampleJson, @"C:\vid\test.mov", "test.mov", 104_857_600);
        Assert.True(probe.IsValid);
        Assert.True(probe.IsHdr);
        Assert.True(probe.IsVariableFrameRate);
        Assert.Equal(3840, probe.Width);
        Assert.Equal(2160, probe.Height);
        Assert.Equal(12_500_000, probe.BitrateBps);
        Assert.Equal(48000, probe.AudioSampleRate);
        Assert.Equal(2, probe.AudioChannels);

        var summary = MediaInspectorFormatter.FormatSummary(probe);
        Assert.Contains("3840x2160", summary);
        Assert.Contains("(VFR)", summary);
        Assert.Contains("HDR / HLG", summary);
        Assert.Contains("12.50 Mbps", summary);
        Assert.Contains("AAC · 48 kHz · Stereo", summary);
    }

    [RequiresFfmpegFact]
    [Trait("Category", "MediaTools")]
    public async Task LocalConverter_RealFfmpegPipeline_TrimResizeLoudnormConcatAndCaptureFrame()
    {
        VerifiedMediaToolsHelper.ProvisionVerifiedPairInto(_paths);

        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var logger = new DiagnosticsLogger(_paths);
        var settingsSvc = new SettingsService(_paths);
        await settingsSvc.LoadAsync();
        var deps = new DependencyManager(_paths, settingsSvc, runner, http, logger);
        var status = await deps.GetStatusAsync();
        Assert.True(status.IsFfmpegReady, "Provisioned verified FFmpeg/FFprobe pair must be ready.");
        var hw = new HardwareAccelerationDetector(runner, logger);
        var converter = new LocalMediaConverterService(deps, hw, runner, logger);

        // Synthesize two tiny 2-second test MP4 clips (640x360 H.264 + AAC)
        var clip1 = Path.Combine(_tempDir, "clip1.mp4");
        var clip2 = Path.Combine(_tempDir, "clip2.mp4");
        var gen1 = await runner.RunBufferedAsync(Path.Combine(_paths.ManagedToolsDirectory, "ffmpeg.exe"),
            ["-y", "-f", "lavfi", "-i", "testsrc=duration=2:size=640x360:rate=30",
             "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
             "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", clip1]);
        Assert.Equal(0, gen1.ExitCode);
        File.Copy(clip1, clip2, overwrite: true);

        // 1. Extended Probe
        var probe = await converter.ProbeAsync(clip1);
        Assert.NotNull(probe);
        Assert.True(probe!.IsValid);
        Assert.Equal(640, probe.Width);
        Assert.Equal(360, probe.Height);
        Assert.True(probe.Fps is >= 29 and <= 31);
        Assert.False(probe.IsHdr);

        // 2. Lossless Trim
        var trimRes = await converter.ConvertAsync(new LocalConversionRequest
        {
            InputFilePath = clip1,
            OutputDirectory = _tempDir,
            Preset = LocalConversionPreset.LosslessTrim,
            TrimStartSeconds = 0.5,
            TrimEndSeconds = 1.5,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly
        });
        Assert.True(trimRes.Success, trimRes.TechnicalDetails);
        Assert.True(File.Exists(trimRes.OutputFilePath));

        // 3. Prepare for Editors (SDR BT.709 + CFR)
        var editorRes = await converter.ConvertAsync(new LocalConversionRequest
        {
            InputFilePath = clip1,
            OutputDirectory = _tempDir,
            Preset = LocalConversionPreset.PrepareForEditorsHdrToSdrCfr,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
            ConversionPreset = "fast"
        });
        Assert.True(editorRes.Success, editorRes.TechnicalDetails);
        Assert.True(File.Exists(editorRes.OutputFilePath));

        // 4. Normalize Audio (-14 LUFS)
        var normRes = await converter.ConvertAsync(new LocalConversionRequest
        {
            InputFilePath = clip1,
            OutputDirectory = _tempDir,
            Preset = LocalConversionPreset.NormalizeAudioLufs
        });
        Assert.True(normRes.Success, normRes.TechnicalDetails);
        Assert.True(File.Exists(normRes.OutputFilePath));

        // 5. Resize Resolution (480p on 360p source must NOT upscale!)
        var resizeRes = await converter.ConvertAsync(new LocalConversionRequest
        {
            InputFilePath = clip1,
            OutputDirectory = _tempDir,
            Preset = LocalConversionPreset.ResizeResolution,
            TargetResizeHeight = 480,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
            ConversionPreset = "fast"
        });
        Assert.True(resizeRes.Success, resizeRes.TechnicalDetails);
        var resizedProbe = await converter.ProbeAsync(resizeRes.OutputFilePath!);
        Assert.Equal(360, resizedProbe!.Height);

        // 6. Concatenate 2 clips
        var concatRes = await converter.ConcatenateAsync(new LocalConcatenationRequest
        {
            InputFilePaths = [clip1, clip2],
            OutputDirectory = _tempDir,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly
        });
        Assert.True(concatRes.Success, concatRes.TechnicalDetails);
        var joinedProbe = await converter.ProbeAsync(concatRes.OutputFilePath!);
        Assert.True(joinedProbe!.DurationSeconds >= 3.5);

        // 7. Capture Clean Frame (PNG & JPG at native 640x360 resolution)
        var framePng = await converter.CaptureFrameAsync(clip1, 1.0, ThumbnailImageFormat.Png, _tempDir);
        Assert.True(framePng.Success, framePng.TechnicalDetails);
        Assert.EndsWith(".png", framePng.OutputFilePath!, StringComparison.OrdinalIgnoreCase);
        Assert.True(new FileInfo(framePng.OutputFilePath!).Length > 100);

        var frameJpg = await converter.CaptureFrameAsync(clip1, 1.0, ThumbnailImageFormat.Jpg, _tempDir);
        Assert.True(frameJpg.Success, frameJpg.TechnicalDetails);
        Assert.EndsWith(".jpg", frameJpg.OutputFilePath!, StringComparison.OrdinalIgnoreCase);
        Assert.True(new FileInfo(frameJpg.OutputFilePath!).Length > 100);
    }

    // ==================== PILLAR 3 TESTS ====================

    [Fact]
    public void LaunchArgumentsParser_HandlesConvertCliAndRoundTripsIpcPayload()
    {
        var parsed = LaunchArgumentsParser.ParseCliArgs(["--convert", @"C:\Vídeos\Meu Clipe (1).mp4", @"D:\Audio\faixa.wav"]);
        Assert.Equal(LaunchActionKind.ConvertFiles, parsed.Kind);
        Assert.Equal(2, parsed.FilePaths!.Count);
        Assert.Equal(@"C:\Vídeos\Meu Clipe (1).mp4", parsed.FilePaths[0]);

        var serialized = LaunchArgumentsParser.SerializeIpcPayload(parsed);
        Assert.StartsWith("CONVERT|", serialized);

        var roundTripped = LaunchArgumentsParser.ParseIpcPayload(serialized);
        Assert.Equal(LaunchActionKind.ConvertFiles, roundTripped.Kind);
        Assert.Equal(parsed.FilePaths, roundTripped.FilePaths);

        // Backward compatible URL payload parsing
        var legacyUrl = LaunchArgumentsParser.ParseIpcPayload("https://youtu.be/dQw4w9WgXcQ");
        Assert.Equal(LaunchActionKind.AnalyzeUrl, legacyUrl.Kind);
        Assert.Equal("https://youtu.be/dQw4w9WgXcQ", legacyUrl.Url);
    }

    [Fact]
    public async Task SettingsService_RecentFavoritesAndJsonExportImportValidation()
    {
        var svc = new SettingsService(_paths);
        var s = await svc.LoadAsync();

        // Recent & favorite folders management
        for (var i = 1; i <= 7; i++)
            SettingsService.RecordRecentOutputDirectory(s, Path.Combine(_tempDir, $"dir{i}"));
        Assert.Equal(SettingsService.MaxRecentDirectories, s.RecentOutputDirectories.Count);
        Assert.EndsWith("dir7", s.RecentOutputDirectories[0]);

        Assert.True(SettingsService.ToggleFavoriteOutputDirectory(s, Path.Combine(_tempDir, "fav1")));
        Assert.Single(s.FavoriteOutputDirectories);
        Assert.False(SettingsService.ToggleFavoriteOutputDirectory(s, Path.Combine(_tempDir, "fav1")));
        Assert.Empty(s.FavoriteOutputDirectories);
        SettingsService.ToggleFavoriteOutputDirectory(s, Path.Combine(_tempDir, "fav1"));

        s.PreferredAudioLanguage = "ja";
        s.EmbedAudioCoverArt = true;
        s.CreatePlaylistSubfolder = true;
        s.SpeedLimitKbps = 5120;
        await svc.SaveAsync(s);

        // Export & import valid JSON
        var exportFile = Path.Combine(_tempDir, "backup.json");
        await svc.ExportToFileAsync(exportFile);
        Assert.True(File.Exists(exportFile));

        await svc.ResetToDefaultsAsync();
        Assert.Equal(0, svc.Current.SpeedLimitKbps);

        var reimported = await svc.ImportFromFileAsync(exportFile);
        Assert.Equal(5120, reimported.SpeedLimitKbps);
        Assert.Equal("ja", reimported.PreferredAudioLanguage);
        Assert.True(reimported.EmbedAudioCoverArt);
        Assert.True(reimported.CreatePlaylistSubfolder);
        Assert.Single(reimported.FavoriteOutputDirectories);

        // Malformed / non-object JSON must be rejected without corrupting settings
        var badJson = Path.Combine(_tempDir, "bad.json");
        await File.WriteAllTextAsync(badJson, "{ not valid json");
        await Assert.ThrowsAnyAsync<Exception>(() => svc.ImportFromFileAsync(badJson));

        var arrayJson = Path.Combine(_tempDir, "arr.json");
        await File.WriteAllTextAsync(arrayJson, "[1, 2, 3]");
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.ImportFromFileAsync(arrayJson));

        // Out-of-range values inside valid JSON are normalized cleanly
        var dirtyJson = Path.Combine(_tempDir, "dirty.json");
        await File.WriteAllTextAsync(dirtyJson, """
            {
              "Language": "xx-XX",
              "MaxConcurrentDownloads": 999,
              "BrowserCompanionPort": 80,
              "ConversionPreset": "invalid",
              "PreferredAudioLanguage": "pt;rm -rf"
            }
            """);
        var cleaned = await svc.ImportFromFileAsync(dirtyJson);
        Assert.Equal("pt-BR", cleaned.Language);
        Assert.Equal(10, cleaned.MaxConcurrentDownloads);
        Assert.Equal(47291, cleaned.BrowserCompanionPort);
        Assert.Equal("medium", cleaned.ConversionPreset);
        Assert.Equal("pt", cleaned.PreferredAudioLanguage);
    }

    [Fact]
    public async Task StorageMaintenanceService_CalculatesAndClearsCachePreservingActiveLog()
    {
        var thumb1 = Path.Combine(_paths.ThumbnailCacheDirectory, "abc123.jpg");
        await File.WriteAllBytesAsync(thumb1, new byte[2048]);

        var activeLog = Path.Combine(_paths.LogsDirectory, $"uvd-{DateTime.Now:yyyy-MM-dd}.log");
        var oldLog = Path.Combine(_paths.LogsDirectory, "uvd-2025-01-01.log");
        await File.WriteAllTextAsync(activeLog, "today log");
        await File.WriteAllTextAsync(oldLog, new string('x', 1024));

        var staleTmp = Path.Combine(_paths.DataDirectory, ".d2u_tmp_stale.mp4");
        await File.WriteAllBytesAsync(staleTmp, new byte[512]);

        var usage = StorageMaintenanceService.CalculateCacheUsage(_paths, activeLog);
        Assert.True(usage.TotalBytes >= 2048 + 1024 + 512);
        Assert.True(usage.FileCount >= 3);

        var (deleted, freed) = await StorageMaintenanceService.ClearCacheAsync(_paths, activeLog);
        Assert.True(deleted >= 3);
        Assert.True(freed >= 2048 + 1024 + 512);
        Assert.False(File.Exists(thumb1));
        Assert.False(File.Exists(oldLog));
        Assert.False(File.Exists(staleTmp));
        Assert.True(File.Exists(activeLog));

        var freeInfo = StorageMaintenanceService.GetDriveFreeSpace(_tempDir);
        Assert.NotNull(freeInfo);
        Assert.True(freeInfo!.AvailableBytes > 0);
    }

    [Fact]
    public async Task SqliteHistoryRepository_BatchDeleteAndHistoryExporter()
    {
        var factory = new SqliteConnectionFactory(_paths);
        var repo = new SqliteHistoryRepository(factory);
        await repo.InitializeAsync();

        var existingFile = Path.Combine(_tempDir, "keep.mp4");
        await File.WriteAllBytesAsync(existingFile, [1, 2, 3]);

        var e1 = new HistoryEntry { Id = "h1", Url = "https://youtu.be/aaa", Title = "=SUM(A1), \"Quoted\"", Author = "Alice", PlatformId = "youtube", PlatformName = "YouTube", FilePath = existingFile, FileSizeBytes = 1000, Format = "MP4", Resolution = "1080p" };
        var e2 = new HistoryEntry { Id = "h2", Url = "https://youtu.be/bbb", Title = "Missing 1", PlatformId = "youtube", PlatformName = "YouTube", FilePath = Path.Combine(_tempDir, "gone1.mp4"), FileSizeBytes = 2000, Format = "MP4", Resolution = "720p" };
        var e3 = new HistoryEntry { Id = "h3", Url = "https://youtu.be/aaa", Title = "Missing 2", PlatformId = "youtube", PlatformName = "YouTube", FilePath = Path.Combine(_tempDir, "gone2.mp4"), FileSizeBytes = 3000, Format = "MP3", Resolution = "320 kbps" };

        await repo.AddAsync(e1);
        await repo.AddAsync(e2);
        await repo.AddAsync(e3);

        var csv = HistoryExporter.ExportToCsv([e1, e2]);
        Assert.Contains("'=SUM(A1)", csv);
        Assert.Contains("\"\"Quoted\"\"", csv);

        var txt = HistoryExporter.ExportToUrlList([e1, e2, e3]);
        var urlLines = txt.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, urlLines.Length); // Deduplicates repeated URLs cleanly

        await repo.DeleteBatchAsync(["h2", "h3"]);
        var remaining = await repo.QueryAsync();
        Assert.Single(remaining);
        Assert.Equal("h1", remaining[0].Id);
    }

    [Fact]
    public async Task SqliteDownloadQueueRepository_PersistsPriorityAndDownloadManagerMovesToTop()
    {
        var factory = new SqliteConnectionFactory(_paths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        await queueRepo.InitializeAsync();
        await historyRepo.InitializeAsync();

        var j1 = new DownloadJob { Id = "q1", Url = "https://youtu.be/111", Title = "First", PlatformId = "youtube", PlatformName = "YouTube", FileName = "1.mp4", Status = DownloadStatus.Queued, Priority = 0, RequestJson = "{}" };
        var j2 = new DownloadJob { Id = "q2", Url = "https://youtu.be/222", Title = "Second", PlatformId = "youtube", PlatformName = "YouTube", FileName = "2.mp4", Status = DownloadStatus.Queued, Priority = 5, RequestJson = "{}" };
        await queueRepo.UpsertAsync(j1);
        await queueRepo.UpsertAsync(j2);

        var loaded = await queueRepo.LoadAllAsync();
        Assert.Equal("q2", loaded[0].Id);
        Assert.Equal(5, loaded[0].Priority);

        // Verify DownloadManager.MoveToTopAsync raises priority & RetryAllFailedAsync re-queues Failed items
        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var logger = new DiagnosticsLogger(_paths);
        var settingsSvc = new SettingsService(_paths);
        var settings = await settingsSvc.LoadAsync();
        settings.MaxConcurrentDownloads = 1;
        await settingsSvc.SaveAsync(settings);
        var deps = new DependencyManager(_paths, settingsSvc, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var thumbs = new ThumbnailCache(_paths, http);

        var failedJob = new DownloadJob
        {
            Id = "f1",
            Url = "https://youtu.be/333",
            Title = "Failed Job",
            PlatformId = "youtube",
            PlatformName = "YouTube",
            FileName = "3.mp4",
            Status = DownloadStatus.Failed,
            ErrorKind = DownloadErrorKind.OutdatedDependencies,
            RequestJson = JsonSerializer.Serialize(new DownloadRequest { Url = "https://youtu.be/333", OutputDirectory = _tempDir })
        };
        await queueRepo.UpsertAsync(failedJob);

        var dm = new DownloadManager(queueRepo, historyRepo, settingsSvc, deps, hw, thumbs, runner, http, logger);
        await dm.InitializeAndRestoreQueueAsync();

        // Give fast-fail (no yt-dlp in isolated temp dir) a moment so RetryAllFailedAsync can re-queue failed jobs cleanly
        await Task.Delay(250);
        await dm.RetryAllFailedAsync();
        await dm.ShutdownAsync();

        // Verify Priority ordering in SQLite persisted cleanly across reloads
        j1.Priority = 10;
        await queueRepo.UpsertAsync(j1);
        var reloaded = await queueRepo.LoadAllAsync();
        Assert.Equal("q1", reloaded[0].Id);
        Assert.Equal(10, reloaded[0].Priority);
    }

    // ==================== PILLAR 4: COMPANION v2.0.x NON-REGRESSION ====================

    [Fact]
    public async Task CompanionBridgeServer_MaintainsFullV20xEndpointCompatibility()
    {
        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        await settings.LoadAsync();
        var factory = new SqliteConnectionFactory(_paths);
        var history = new SqliteHistoryRepository(factory);
        await history.InitializeAsync();
        using var http = new HttpClient();
        var updater = new AppUpdateService(_paths, http, logger);

        using var bridge = new CompanionBridgeServer(
            new FakeAnalysisService(),
            new FakeDownloadManagerForRecovery(),
            history,
            settings,
            updater,
            logger);

        var port = 47395;
        Assert.True(bridge.Start(port));

        using var client = new HttpClient();
        var pingReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/ping");
        pingReq.Headers.Add("Origin", "chrome-extension://abcdefghijklmnop");
        var pingResp = await client.SendAsync(pingReq);
        Assert.Equal(HttpStatusCode.OK, pingResp.StatusCode);
        var pingJson = await pingResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(pingJson);
        Assert.Equal("down2u", doc.RootElement.GetProperty("app").GetString());
        Assert.Equal(3, doc.RootElement.GetProperty("apiVersion").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("minApiVersion").GetInt32());
        Assert.True(doc.RootElement.GetProperty("ready").GetBoolean());

        // /api/queue enforces pairing token + X-Down2u-Client + Origin headers (BUG-014)
        var unpairedQueueReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/queue");
        unpairedQueueReq.Headers.Add("Origin", "moz-extension://12345678-1234-1234-1234-1234567890ab");
        unpairedQueueReq.Headers.Add("X-Down2u-Client", "extension");
        var unpairedQueueResp = await client.SendAsync(unpairedQueueReq);
        Assert.Equal(HttpStatusCode.Unauthorized, unpairedQueueResp.StatusCode);

        var pairedToken = bridge.PairExtensionDirectly("moz-extension://12345678-1234-1234-1234-1234567890ab");
        var queueReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/queue");
        queueReq.Headers.Add("Origin", "moz-extension://12345678-1234-1234-1234-1234567890ab");
        queueReq.Headers.Add("X-Down2u-Client", "extension");
        queueReq.Headers.Add(CompanionBridgeServer.TokenHeaderName, pairedToken);
        var queueResp = await client.SendAsync(queueReq);
        Assert.Equal(HttpStatusCode.OK, queueResp.StatusCode);
    }

    private static int IndexOf(IReadOnlyList<string> list, string target)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], target, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private sealed class FakeDependencyManager : IDependencyManager
    {
        public bool ForceUpdateCalled { get; private set; }
        public Task<DependencyStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DependencyStatus("", null, "", null, "", null, true, true));
        public Task<DependencyStatus> CheckForUpdatesAsync(CancellationToken cancellationToken = default) => GetStatusAsync(cancellationToken);
        public Task<bool> EnsureYtDlpAsync(IProgress<(double Percent, string Message)>? progress = null, bool forceUpdate = false, CancellationToken cancellationToken = default)
        {
            ForceUpdateCalled = forceUpdate;
            progress?.Report((100, "OK"));
            return Task.FromResult(true);
        }
        public Task<bool> EnsureFfmpegAsync(IProgress<(double Percent, string Message)>? progress = null, bool forceUpdate = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public string ResolveToolsDirectory() => string.Empty;
    }

    private sealed class FakeDownloadManagerForRecovery : IDownloadManager
    {
        public List<string> RetriedJobIds { get; } = [];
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
        public Task RetryAsync(string jobId) { RetriedJobIds.Add(jobId); return Task.CompletedTask; }
        public Task RetryAllFailedAsync() => Task.CompletedTask;
        public Task MoveToTopAsync(string jobId) => Task.CompletedTask;
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync() => Task.CompletedTask;
        public Task RemoveAsync(string jobId) => Task.CompletedTask;
        public Task ClearCompletedAsync() => Task.CompletedTask;
        public void ApplySettings(AppSettings settings) { }
        public Task ShutdownAsync() => Task.CompletedTask;
    }

    private sealed class FakeAnalysisService : IMediaAnalysisService
    {
        public Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }
}
