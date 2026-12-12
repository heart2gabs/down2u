using System.Xml;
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

public sealed class V22AudioUpdateTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;
    private readonly DiagnosticsLogger _logger;

    public V22AudioUpdateTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "d2u_v22_tests_" + Guid.NewGuid().ToString("N"));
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

    // ==================== PILLAR 1: RSS PODCASTS, SECURITY & SQLITE ====================

    [Fact]
    public void RssPodcastExtractor_ParseFeedXml_ParsesValidRss20WithItunesMetadata()
    {
        const string rssXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <rss version="2.0" xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd">
              <channel>
                <title>Tech Deep Dive</title>
                <itunes:author>Jane Doe</itunes:author>
                <itunes:image href="https://cdn.example.com/podcast/cover.jpg" />
                <item>
                  <title>Episode 02: Lossless Audio</title>
                  <guid isPermaLink="false">ep-002</guid>
                  <pubDate>Fri, 10 Apr 2026 12:00:00 GMT</pubDate>
                  <itunes:duration>01:02:03</itunes:duration>
                  <description>Exploring FLAC and ALAC compression.</description>
                  <enclosure url="https://cdn.example.com/audio/ep02.mp3" length="52428800" type="audio/mpeg" />
                  <itunes:image href="https://cdn.example.com/podcast/ep02.jpg" />
                </item>
                <item>
                  <title>Episode 01: Pilot</title>
                  <guid>ep-001</guid>
                  <pubDate>Fri, 03 Apr 2026 12:00:00 GMT</pubDate>
                  <itunes:duration>1805</itunes:duration>
                  <enclosure url="https://cdn.example.com/audio/ep01.m4a" length="24000000" type="audio/mp4" />
                </item>
              </channel>
            </rss>
            """;

        var feedUri = new Uri("https://feeds.example.com/tech-deep-dive.rss");
        var result = RssPodcastExtractor.ParseFeedXml(rssXml, feedUri);

        Assert.NotNull(result);
        Assert.True(result!.IsRssFeed);
        Assert.Equal(feedUri.AbsoluteUri, result.RssFeedUrl);
        Assert.Equal("rss", result.Platform.Id);
        Assert.Equal("Tech Deep Dive", result.Title);
        Assert.Equal("Jane Doe", result.Author);
        Assert.Equal("https://cdn.example.com/podcast/cover.jpg", result.ThumbnailUrl);
        Assert.Equal(MediaKind.Playlist, result.CollectionKind);
        Assert.Equal(2, result.Items.Count);

        var ep2 = result.Items[0];
        Assert.Equal("Episode 02: Lossless Audio", ep2.Title);
        Assert.Equal("ep-002", ep2.EpisodeGuid);
        Assert.Equal("https://cdn.example.com/audio/ep02.mp3", ep2.DirectMediaUrl);
        Assert.Equal("https://cdn.example.com/audio/ep02.mp3", ep2.PreviewAudioUrl);
        Assert.Equal("https://cdn.example.com/podcast/ep02.jpg", ep2.ThumbnailUrl);
        Assert.Equal("Tech Deep Dive", ep2.Album);
        Assert.Equal(TimeSpan.FromSeconds(3723), ep2.Duration);
        Assert.Equal(MediaKind.Audio, ep2.MediaKind);

        var ep1 = result.Items[1];
        Assert.Equal("ep-001", ep1.EpisodeGuid);
        Assert.Equal("https://cdn.example.com/podcast/cover.jpg", ep1.ThumbnailUrl);
        Assert.Equal(TimeSpan.FromSeconds(1805), ep1.Duration);
    }

    [Fact]
    public void RssPodcastExtractor_ParseFeedXml_ParsesValidAtom10Feed()
    {
        const string atomXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <title>Atom Audio Journal</title>
              <author><name>Audio Lab</name></author>
              <icon>https://cdn.example.com/atom-icon.png</icon>
              <entry>
                <id>tag:example.com,2026:entry-1</id>
                <title>Field Recording #1</title>
                <updated>2026-05-01T10:30:00Z</updated>
                <summary>Morning forest ambience.</summary>
                <link rel="enclosure" type="audio/ogg" length="9876543" href="https://cdn.example.com/atom/ep1.ogg" />
              </entry>
            </feed>
            """;

        var feedUri = new Uri("https://example.com/podcast/feed.atom");
        var result = RssPodcastExtractor.ParseFeedXml(atomXml, feedUri);

        Assert.NotNull(result);
        Assert.True(result!.IsRssFeed);
        Assert.Equal("Atom Audio Journal", result.Title);
        Assert.Equal("Audio Lab", result.Author);
        Assert.Single(result.Items);
        Assert.Equal("Field Recording #1", result.Items[0].Title);
        Assert.Equal("https://cdn.example.com/atom/ep1.ogg", result.Items[0].DirectMediaUrl);
        Assert.Equal("tag:example.com,2026:entry-1", result.Items[0].EpisodeGuid);
    }

    [Fact]
    public void RssPodcastExtractor_ParseFeedXml_RejectsXxeDtdAndMalformedXml()
    {
        const string xxeXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE rss [
              <!ENTITY secret SYSTEM "file:///C:/Windows/win.ini">
            ]>
            <rss version="2.0">
              <channel>
                <title>&secret;</title>
                <item>
                  <title>Ep</title>
                  <enclosure url="https://cdn.example.com/a.mp3" type="audio/mpeg" />
                </item>
              </channel>
            </rss>
            """;

        var feedUri = new Uri("https://feeds.example.com/evil.xml");
        Assert.Throws<XmlException>(() => RssPodcastExtractor.ParseFeedXml(xxeXml, feedUri));
        Assert.Throws<XmlException>(() => RssPodcastExtractor.ParseFeedXml("<rss><channel><unclosed>", feedUri));
    }

    [Fact]
    public void RssPodcastExtractor_ParseFeedXml_BlocksSsrfPrivateAndFileEnclosureUrls()
    {
        const string ssrfXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <rss version="2.0" xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd">
              <channel>
                <title>Mixed Security Feed</title>
                <itunes:image href="http://127.0.0.1/internal-cover.jpg" />
                <item>
                  <title>Loopback Attack</title>
                  <guid>bad-1</guid>
                  <enclosure url="http://127.0.0.1:8080/secret.mp3" type="audio/mpeg" />
                </item>
                <item>
                  <title>Private LAN Attack</title>
                  <guid>bad-2</guid>
                  <enclosure url="http://192.168.1.50/private.mp3" type="audio/mpeg" />
                </item>
                <item>
                  <title>Metadata Cloud Attack</title>
                  <guid>bad-3</guid>
                  <enclosure url="http://169.254.169.254/latest/meta-data" type="audio/mpeg" />
                </item>
                <item>
                  <title>File Scheme Attack</title>
                  <guid>bad-4</guid>
                  <enclosure url="file:///C:/Windows/Media/chimes.wav" type="audio/wav" />
                </item>
                <item>
                  <title>Legit Public Episode</title>
                  <guid>good-1</guid>
                  <enclosure url="https://cdn.example.com/public/good.mp3" type="audio/mpeg" />
                </item>
              </channel>
            </rss>
            """;

        var feedUri = new Uri("https://feeds.example.com/mixed.rss");
        var result = RssPodcastExtractor.ParseFeedXml(ssrfXml, feedUri);

        Assert.NotNull(result);
        Assert.Null(result!.ThumbnailUrl);
        Assert.Single(result.Items);
        Assert.Equal("good-1", result.Items[0].EpisodeGuid);
        Assert.Equal("https://cdn.example.com/public/good.mp3", result.Items[0].DirectMediaUrl);
    }

    [Fact]
    public async Task SqliteRssRepository_AndService_PersistDeduplicateTrackAndCascadeDelete()
    {
        var dbFactory = new SqliteConnectionFactory(_paths);
        var repo = new SqliteRssRepository(dbFactory);
        using var http = new HttpClient();
        var extractor = new RssPodcastExtractor(http, _logger);
        var service = new RssSubscriptionService(repo, extractor, _logger);

        // Idempotent initialization
        await service.InitializeAsync();
        await service.InitializeAsync();

        const string xmlV1 = """
            <?xml version="1.0" encoding="UTF-8"?>
            <rss version="2.0">
              <channel>
                <title>Dev Cast</title>
                <item>
                  <title>Ep 1</title>
                  <guid>guid-1</guid>
                  <enclosure url="https://cdn.example.com/ep1.mp3" type="audio/mpeg" />
                </item>
                <item>
                  <title>Ep 2</title>
                  <guid>guid-2</guid>
                  <enclosure url="https://cdn.example.com/ep2.mp3" type="audio/mpeg" />
                </item>
              </channel>
            </rss>
            """;

        var analysis1 = RssPodcastExtractor.ParseFeedXml(xmlV1, new Uri("https://feeds.example.com/devcast.rss"))!;
        var sub1 = await service.SubscribeFromAnalysisAsync(analysis1, autoCheckEnabled: false);

        Assert.False(sub1.Feed.AutoCheckEnabled);
        Assert.Equal(2, sub1.AllEpisodes.Count);
        Assert.Equal(2, sub1.NewEpisodes.Count);

        // Mark episode 1 downloaded and verify state survives re-upsert of same feed
        await service.MarkEpisodeDownloadedAsync(sub1.Feed.Id, "guid-1", "hist-123");
        await service.SetAutoCheckAsync(sub1.Feed.Id, true);

        var sub2 = await service.SubscribeFromAnalysisAsync(analysis1);
        Assert.Empty(sub2.NewEpisodes);

        var savedEpisodes = await service.GetEpisodesAsync(sub1.Feed.Id);
        Assert.Equal(2, savedEpisodes.Count);
        var ep1 = savedEpisodes.Single(e => e.Guid == "guid-1");
        Assert.True(ep1.IsDownloaded);
        Assert.Equal("hist-123", ep1.HistoryEntryId);

        var feed = await service.GetByUrlAsync("https://feeds.example.com/devcast.rss");
        Assert.NotNull(feed);
        Assert.True(feed!.AutoCheckEnabled);

        // Unsubscribe must cascade-delete episodes via FK ON DELETE CASCADE
        await service.UnsubscribeAsync(sub1.Feed.Id);
        Assert.Empty(await service.GetSubscriptionsAsync());
        Assert.Empty(await repo.GetEpisodesByFeedAsync(sub1.Feed.Id));
    }

    [Fact]
    public async Task AppSettings_V22Defaults_AreEthicalAndNormalizedSafely()
    {
        var defaults = new AppSettings();
        Assert.True(defaults.AudioPreserveOriginalQuality);
        Assert.Equal(0, defaults.DefaultAudioSampleRate);
        Assert.Equal(0, defaults.DefaultAudioChannels);
        Assert.Null(defaults.DefaultAudioVbrQuality);
        Assert.Equal(-14.0, defaults.DefaultLoudnessTargetLufs);
        Assert.False(defaults.NormalizeDownloadedAudio);
        Assert.False(defaults.SaveLyricsWhenAvailable);
        Assert.Equal(0, defaults.RssAutoCheckIntervalMinutes); // Zero background network calls by default

        var settingsService = new SettingsService(_paths);
        var dirty = new AppSettings
        {
            DefaultAudioSampleRate = 12345,
            DefaultAudioChannels = 7,
            DefaultAudioVbrQuality = 99,
            DefaultLoudnessTargetLufs = -19.5,
            RssAutoCheckIntervalMinutes = -15
        };

        await settingsService.SaveAsync(dirty);
        var loaded = await settingsService.LoadAsync();

        Assert.Equal(0, loaded.DefaultAudioSampleRate);
        Assert.Equal(0, loaded.DefaultAudioChannels);
        Assert.Equal(9, loaded.DefaultAudioVbrQuality);
        Assert.True(loaded.DefaultLoudnessTargetLufs is -14.0 or -16.0 or -23.0);
        Assert.Equal(0, loaded.RssAutoCheckIntervalMinutes);
    }

    // ==================== PILLAR 2: 10 FORMATS, ORIGINAL MODE, FALSE LOSSLESS & LUFS ====================

    [Theory]
    [InlineData(AudioFormat.Mp3, "mp3", false, true)]
    [InlineData(AudioFormat.M4a, "m4a", false, true)]
    [InlineData(AudioFormat.Aac, "m4a", false, true)]
    [InlineData(AudioFormat.Wav, "wav", true, false)]
    [InlineData(AudioFormat.Flac, "flac", true, false)]
    [InlineData(AudioFormat.Ogg, "ogg", false, true)]
    [InlineData(AudioFormat.Opus, "opus", false, true)]
    [InlineData(AudioFormat.Aiff, "aiff", true, false)]
    [InlineData(AudioFormat.Wma, "wma", false, false)]
    [InlineData(AudioFormat.Alac, "m4a", true, false)]
    public void AudioFormat_SupportsAll10FormatsWithAccurateCapabilities(
        AudioFormat format,
        string expectedExt,
        bool expectedLossless,
        bool expectedVbr)
    {
        Assert.Equal(expectedExt, FormatSelectionEngine.GetExtensionForAudioFormat(format));
        Assert.Equal(expectedLossless, FormatSelectionEngine.IsLosslessAudioFormat(format));
        Assert.Equal(expectedVbr, FormatSelectionEngine.SupportsAudioVbr(format));
    }

    [Fact]
    public void FormatSelectionEngine_AudioOriginalAndFalseLosslessDetection_WorkAccurately()
    {
        var lossyFormats = new[]
        {
            new MediaFormatOption
            {
                FormatId = "251",
                Extension = "webm",
                VideoCodec = "none",
                AudioCodec = "opus",
                AudioBitrateKbps = 160,
                FileSizeBytes = 4_000_000
            }
        };

        // 1. Original mode preserves stream with zero re-encode and zero false-lossless warning
        var original = FormatSelectionEngine.Evaluate(
            DownloadMode.AudioOnly,
            VideoQualityPreset.Best,
            VideoContainer.Mp4,
            AudioFormat.Flac,
            AudioBitrate.Kbps320,
            VideoCodecPreference.H264,
            preferWatermarkFree: true,
            preferRemuxOverRecode: true,
            availableFormats: lossyFormats,
            preserveOriginalAudioQuality: true);

        Assert.True(original.IsOriginalPreserved);
        Assert.False(original.RequiresReencode);
        Assert.False(original.IsLosslessFromLossySource);

        // 2. Converting lossy Opus -> FLAC triggers false-lossless warning
        var falseLossless = FormatSelectionEngine.Evaluate(
            DownloadMode.AudioOnly,
            VideoQualityPreset.Best,
            VideoContainer.Mp4,
            AudioFormat.Flac,
            AudioBitrate.Kbps320,
            VideoCodecPreference.H264,
            preferWatermarkFree: true,
            preferRemuxOverRecode: true,
            availableFormats: lossyFormats,
            preserveOriginalAudioQuality: false);

        Assert.False(falseLossless.IsOriginalPreserved);
        Assert.True(falseLossless.RequiresReencode);
        Assert.True(falseLossless.IsLosslessFromLossySource);

        // 3. Converting lossless FLAC -> ALAC does NOT trigger false-lossless warning
        var losslessFormats = new[]
        {
            new MediaFormatOption
            {
                FormatId = "flac-1",
                Extension = "flac",
                VideoCodec = "none",
                AudioCodec = "flac",
                AudioBitrateKbps = 950,
                FileSizeBytes = 28_000_000
            }
        };

        var trueLossless = FormatSelectionEngine.Evaluate(
            DownloadMode.AudioOnly,
            VideoQualityPreset.Best,
            VideoContainer.Mp4,
            AudioFormat.Alac,
            AudioBitrate.Kbps320,
            VideoCodecPreference.H264,
            preferWatermarkFree: true,
            preferRemuxOverRecode: true,
            availableFormats: losslessFormats,
            preserveOriginalAudioQuality: false);

        Assert.False(trueLossless.IsLosslessFromLossySource);
        Assert.True(trueLossless.RequiresReencode);
    }

    [Fact]
    public void YtDlpArgumentBuilder_AudioOnly_HandlesOriginalAiffWmaAlacVbrParamsAndLyrics()
    {
        // Original stream-copy mode
        var reqOriginal = new DownloadRequest
        {
            Url = "https://soundcloud.com/artist/track",
            OutputDirectory = _tempDir,
            Mode = DownloadMode.AudioOnly,
            AudioFormat = AudioFormat.Mp3,
            PreserveOriginalAudioQuality = true
        };
        var argsOriginal = YtDlpArgumentBuilder.BuildArguments(reqOriginal, Path.Combine(_tempDir, "track"), null, null, "medium", true);
        Assert.Contains("--extract-audio", argsOriginal);
        Assert.Equal("best", argsOriginal[argsOriginal.ToList().IndexOf("--audio-format") + 1]);

        // ALAC embeds cover art natively
        var reqAlac = new DownloadRequest
        {
            Url = "https://artist.bandcamp.com/track/sample",
            OutputDirectory = _tempDir,
            Mode = DownloadMode.AudioOnly,
            AudioFormat = AudioFormat.Alac,
            PreserveOriginalAudioQuality = false,
            EmbedAudioCoverArt = true
        };
        var argsAlac = YtDlpArgumentBuilder.BuildArguments(reqAlac, Path.Combine(_tempDir, "alac"), null, null, "medium", true);
        Assert.Equal("alac", argsAlac[argsAlac.ToList().IndexOf("--audio-format") + 1]);
        Assert.Contains("--embed-thumbnail", argsAlac);

        // AIFF & WMA extract best for local FFmpeg transcode (yt-dlp lacks native aiff/wma)
        var reqAiff = new DownloadRequest
        {
            Url = "https://artist.bandcamp.com/track/sample",
            OutputDirectory = _tempDir,
            Mode = DownloadMode.AudioOnly,
            AudioFormat = AudioFormat.Aiff,
            PreserveOriginalAudioQuality = false
        };
        var argsAiff = YtDlpArgumentBuilder.BuildArguments(reqAiff, Path.Combine(_tempDir, "aiff"), null, null, "medium", true);
        Assert.Equal("best", argsAiff[argsAiff.ToList().IndexOf("--audio-format") + 1]);

        // MP3 with VBR + sample rate + channels + ethical public lyrics
        var reqAdvanced = new DownloadRequest
        {
            Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            OutputDirectory = _tempDir,
            Mode = DownloadMode.AudioOnly,
            AudioFormat = AudioFormat.Mp3,
            PreserveOriginalAudioQuality = false,
            AudioVbrQuality = 2,
            AudioSampleRate = 44100,
            AudioChannels = 1,
            SaveLyrics = true
        };
        var argsAdv = YtDlpArgumentBuilder.BuildArguments(reqAdvanced, Path.Combine(_tempDir, "adv"), null, null, "medium", true);
        Assert.Equal("mp3", argsAdv[argsAdv.ToList().IndexOf("--audio-format") + 1]);
        Assert.Equal("2", argsAdv[argsAdv.ToList().IndexOf("--audio-quality") + 1]);
        Assert.Contains("--postprocessor-args", argsAdv);
        Assert.Contains(argsAdv, a => a.Contains("-ar 44100", StringComparison.Ordinal) && a.Contains("-ac 1", StringComparison.Ordinal));
        Assert.Contains("--write-subs", argsAdv);
    }

    [Fact]
    public void LocalMediaConverterService_BuildsOriginalAll10FormatsAndConfigurableLufsArgs()
    {
        var probe = new LocalMediaProbeResult(
            Path.Combine(_tempDir, "in.m4a"), "in.m4a", 5_000_000, 120, null, null, "", "aac", false, true, true);

        // ExtractAudio Original -> stream copy (-c:a copy)
        var reqOrig = new LocalConversionRequest
        {
            InputFilePath = probe.FilePath,
            Preset = LocalConversionPreset.ExtractAudio,
            PreserveOriginalAudioQuality = true
        };
        var argsOrig = LocalMediaConverterService.BuildFfmpegArguments(reqOrig, probe, probe.FilePath, Path.Combine(_tempDir, "out.m4a"), null);
        Assert.Contains("-protocol_whitelist", argsOrig);
        Assert.Contains("-c:a", argsOrig);
        Assert.Equal("copy", argsOrig[argsOrig.ToList().IndexOf("-c:a") + 1]);

        // ExtractAudio AIFF, WMA, ALAC, MP3 VBR + 44100 + mono
        var reqAiff = new LocalConversionRequest
        {
            InputFilePath = probe.FilePath,
            Preset = LocalConversionPreset.ExtractAudio,
            AudioFormat = AudioFormat.Aiff,
            PreserveOriginalAudioQuality = false
        };
        var argsAiff = LocalMediaConverterService.BuildFfmpegArguments(reqAiff, probe, probe.FilePath, Path.Combine(_tempDir, "out.aiff"), null);
        Assert.Equal("pcm_s16be", argsAiff[argsAiff.ToList().IndexOf("-c:a") + 1]);

        var reqWma = new LocalConversionRequest
        {
            InputFilePath = probe.FilePath,
            Preset = LocalConversionPreset.ExtractAudio,
            AudioFormat = AudioFormat.Wma,
            AudioBitrate = AudioBitrate.Kbps192,
            PreserveOriginalAudioQuality = false
        };
        var argsWma = LocalMediaConverterService.BuildFfmpegArguments(reqWma, probe, probe.FilePath, Path.Combine(_tempDir, "out.wma"), null);
        Assert.Equal("wmav2", argsWma[argsWma.ToList().IndexOf("-c:a") + 1]);

        var reqAlac = new LocalConversionRequest
        {
            InputFilePath = probe.FilePath,
            Preset = LocalConversionPreset.ExtractAudio,
            AudioFormat = AudioFormat.Alac,
            PreserveOriginalAudioQuality = false
        };
        var argsAlac = LocalMediaConverterService.BuildFfmpegArguments(reqAlac, probe, probe.FilePath, Path.Combine(_tempDir, "out.m4a"), null);
        Assert.Equal("alac", argsAlac[argsAlac.ToList().IndexOf("-c:a") + 1]);

        var reqMp3Vbr = new LocalConversionRequest
        {
            InputFilePath = probe.FilePath,
            Preset = LocalConversionPreset.ExtractAudio,
            AudioFormat = AudioFormat.Mp3,
            AudioVbrQuality = 2,
            AudioSampleRate = 44100,
            AudioChannels = 1,
            PreserveOriginalAudioQuality = false
        };
        var argsMp3 = LocalMediaConverterService.BuildFfmpegArguments(reqMp3Vbr, probe, probe.FilePath, Path.Combine(_tempDir, "out.mp3"), null);
        Assert.Equal("libmp3lame", argsMp3[argsMp3.ToList().IndexOf("-c:a") + 1]);
        Assert.Equal("2", argsMp3[argsMp3.ToList().IndexOf("-q:a") + 1]);
        Assert.Equal("44100", argsMp3[argsMp3.ToList().IndexOf("-ar") + 1]);
        Assert.Equal("1", argsMp3[argsMp3.ToList().IndexOf("-ac") + 1]);

        // Configurable LUFS (-14, -16, -23)
        foreach (var (target, expectedSuffix, expectedFilter) in new[]
        {
            (-14.0, "_norm14lufs", "loudnorm=I=-14:TP=-1.5:LRA=11"),
            (-16.0, "_norm16lufs", "loudnorm=I=-16:TP=-1.5:LRA=11"),
            (-23.0, "_norm23lufs", "loudnorm=I=-23:TP=-1.5:LRA=11")
        })
        {
            var reqLufs = new LocalConversionRequest
            {
                InputFilePath = probe.FilePath,
                Preset = LocalConversionPreset.NormalizeAudioLufs,
                LoudnessTargetLufs = target
            };
            var argsLufs = LocalMediaConverterService.BuildFfmpegArguments(reqLufs, probe, probe.FilePath, Path.Combine(_tempDir, $"out{expectedSuffix}.m4a"), null);
            Assert.Contains(expectedFilter, argsLufs);
            Assert.Equal(expectedFilter, LocalMediaConverterService.BuildLoudnormFilter(target));
        }
    }

    // ==================== PILLAR 3: LYRICS (.LRC) & TAGLIBSHARP METADATA ====================

    [Fact]
    public void SubtitleCleaner_ConvertToLrc_ProducesSynchronizedLrcWithMetadataHeaders()
    {
        const string vtt = """
            WEBVTT

            00:00:01.250 --> 00:00:04.000
            <i>First line of the song</i>

            00:00:04.500 --> 00:00:08.000
            First line of the song

            00:01:05.789 --> 00:01:09.100
            Second line &amp; chorus
            """;

        var lrc = SubtitleCleaner.ConvertToLrc(vtt, title: "Midnight Echo", artist: "Synth Band", album: "Neon");

        Assert.Contains("[ti:Midnight Echo]", lrc);
        Assert.Contains("[ar:Synth Band]", lrc);
        Assert.Contains("[al:Neon]", lrc);
        Assert.Contains("[00:01.25] First line of the song", lrc);
        Assert.Contains("[01:05.79] Second line & chorus", lrc);
        // Duplicate rolling line must not appear twice
        Assert.Equal(1, lrc.Split("First line of the song", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task AudioMetadataService_RoundTripsTagsAndNormalizedCoverArtAcrossRealFormats()
    {
        var ffmpegPath = TryFindLocalFfmpeg();
        if (ffmpegPath is null)
            return; // Gracefully skip when local FFmpeg binary is not installed on CI machine

        using var runner = new ProcessRunner();
        var metadataService = new AudioMetadataService(_logger);

        // Create a real WebP cover art image to also exercise Magick.NET WebP -> JPEG normalization
        byte[] webpCoverBytes;
        using (var img = new MagickImage(MagickColors.MediumSlateBlue, 256, 256))
        {
            img.Format = MagickFormat.WebP;
            webpCoverBytes = img.ToByteArray();
        }

        var tagsToWrite = new AudioTagMetadata
        {
            Title = "Audio Update Track",
            Artist = "down2u Artists",
            Album = "Version 2.2 Suite",
            Year = 2026,
            TrackNumber = 3,
            TrackCount = 12,
            Genre = "Electronic",
            Comment = "Tagged locally via TagLibSharp",
            CoverArtBytes = webpCoverBytes,
            CoverArtMimeType = "image/webp"
        };

        var testCases = new (string FileName, string[] CodecArgs, bool ExpectCoverArt)[]
        {
            ("sample.mp3",      ["-c:a", "libmp3lame", "-b:a", "128k"], true),
            ("sample.flac",     ["-c:a", "flac"], true),
            ("sample_alac.m4a", ["-c:a", "alac"], true),
            ("sample.ogg",      ["-c:a", "libvorbis", "-q:a", "4"], true),
            ("sample.aiff",     ["-c:a", "pcm_s16be"], true),
            ("sample.wma",      ["-c:a", "wmav2", "-b:a", "128k"], true),
            ("sample.wav",      ["-c:a", "pcm_s16le"], false)
        };

        foreach (var (fileName, codecArgs, expectCoverArt) in testCases)
        {
            var audioPath = Path.Combine(_tempDir, fileName);
            var genArgs = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=0.6"
            };
            genArgs.AddRange(codecArgs);
            genArgs.Add(audioPath);

            var genRes = await runner.RunBufferedAsync(ffmpegPath, genArgs, timeout: TimeSpan.FromSeconds(20));
            Assert.True(genRes.ExitCode == 0 && File.Exists(audioPath),
                $"FFmpeg failed generating {fileName}: {genRes.StandardError}");

            Assert.True(metadataService.SupportsTagging(audioPath));
            Assert.Equal(expectCoverArt, metadataService.SupportsCoverArt(audioPath));

            var written = metadataService.WriteTags(audioPath, tagsToWrite, preserveExisting: false);
            Assert.True(written, $"WriteTags returned false for {fileName}");

            var readBack = metadataService.ReadTags(audioPath);
            Assert.NotNull(readBack);
            Assert.Equal("Audio Update Track", readBack!.Title);
            Assert.Equal("down2u Artists", readBack.Artist);
            Assert.Equal("Version 2.2 Suite", readBack.Album);

            if (expectCoverArt)
            {
                Assert.NotNull(readBack.CoverArtBytes);
                Assert.True(readBack.CoverArtBytes!.Length > 100, $"Cover art missing in {fileName}");
                Assert.Equal("image/jpeg", readBack.CoverArtMimeType);
            }
        }
    }

    // ==================== PILLAR 4: STREAMING WAVEFORM SERVICE ====================

    [Fact]
    public void AudioWaveformService_BuildFfmpegArguments_UsesStrictWhitelistAndMono4kPcmPipe()
    {
        var args = AudioWaveformService.BuildFfmpegArguments(@"C:\media\podcast.mp3");
        Assert.Contains("-protocol_whitelist", args);
        Assert.Equal("file,pipe", args[args.ToList().IndexOf("-protocol_whitelist") + 1]);
        Assert.Contains("-vn", args);
        Assert.Equal("1", args[args.ToList().IndexOf("-ac") + 1]);
        Assert.Equal("4000", args[args.ToList().IndexOf("-ar") + 1]);
        Assert.Equal("s16le", args[args.ToList().IndexOf("-f") + 1]);
        Assert.Equal("pipe:1", args[^1]);
    }

    [Fact]
    public async Task AudioWaveformService_BuildPeaksFromPcmStream_CoalescesBoundedMemoryAndPreservesProfile()
    {
        // 120,000 samples (30s at 4000 Hz) with unknown duration -> triggers multiple pairwise coalescing passes (> 4096 buckets)
        const int totalSamples = 120_000;
        var pcm = new byte[totalSamples * 2];
        for (var i = 0; i < totalSamples; i++)
        {
            short sample = i < totalSamples / 2
                ? (short)(i % 2 == 0 ? 28000 : -28000) // loud first half
                : (short)(i % 2 == 0 ? 2800 : -2800);  // quiet second half (10% amplitude)
            pcm[i * 2] = (byte)(sample & 0xFF);
            pcm[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }

        // Wrap in a stream that returns odd chunk sizes to test carry-byte alignment
        using var stream = new OddChunkStream(pcm, chunkSize: 1023);
        var data = await AudioWaveformService.BuildPeaksFromPcmStreamAsync(
            stream,
            "synthetic.pcm",
            targetPeaks: 100,
            knownDurationSeconds: null);

        Assert.Equal(100, data.Peaks.Length);
        Assert.Equal(totalSamples, data.SampleCount);
        Assert.InRange(data.DurationSeconds, 29.9, 30.1);

        var firstHalfAvg = data.Peaks.Take(45).Average();
        var secondHalfAvg = data.Peaks.Skip(55).Average();
        Assert.True(firstHalfAvg > 0.85f, $"Expected loud first half > 0.85, got {firstHalfAvg}");
        Assert.True(secondHalfAvg < 0.2f, $"Expected quiet second half < 0.20, got {secondHalfAvg}");
    }

    [Fact]
    public async Task AudioWaveformService_GenerateWaveformAsync_ExtractsCachesAndHonorsCancellation()
    {
        var ffmpegPath = TryFindLocalFfmpeg();
        if (ffmpegPath is null)
            return;

        // Point AppPaths to local %LOCALAPPDATA%\down2u so DependencyManager resolves verified ffmpeg.exe
        var localAppPaths = new AppPaths(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "down2u"));
        var settingsService = new SettingsService(_paths);
        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var deps = new DependencyManager(localAppPaths, settingsService, runner, http, _logger);
        var waveformService = new AudioWaveformService(deps, runner, _logger);

        // Generate 2-second WAV: 1s loud 440Hz sine + 1s silence
        var wavPath = Path.Combine(_tempDir, "wave_test.wav");
        var genRes = await runner.RunBufferedAsync(
            ffmpegPath,
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "aevalsrc=0.85*sin(2*PI*440*t):s=44100:d=1",
                "-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono:d=1",
                "-filter_complex", "[0:a][1:a]concat=n=2:v=0:a=1[a]",
                "-map", "[a]", "-c:a", "pcm_s16le", wavPath
            ],
            timeout: TimeSpan.FromSeconds(20));

        Assert.True(genRes.ExitCode == 0 && File.Exists(wavPath), $"Failed creating test wav: {genRes.StandardError}");

        var wave1 = await waveformService.GenerateWaveformAsync(wavPath, targetPeaks: 80, knownDurationSeconds: 2.0);
        Assert.NotNull(wave1);
        Assert.Equal(80, wave1!.Peaks.Length);
        Assert.True(wave1.Peaks.Take(30).Max() > 0.75f);
        Assert.True(wave1.Peaks.Skip(50).Max() < 0.1f);

        // Second call hits LRU cache and returns the exact same instance
        var wave2 = await waveformService.GenerateWaveformAsync(wavPath, targetPeaks: 80, knownDurationSeconds: 2.0);
        Assert.Same(wave1, wave2);

        // Clear cache + pre-canceled token must throw OperationCanceledException
        waveformService.ClearCache();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waveformService.GenerateWaveformAsync(wavPath, targetPeaks: 80, cancellationToken: cts.Token));
    }

    private sealed class OddChunkStream(byte[] data, int chunkSize) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= data.Length)
                return 0;
            var toCopy = Math.Min(Math.Min(count, chunkSize), data.Length - _pos);
            Buffer.BlockCopy(data, _pos, buffer, offset, toCopy);
            _pos += toCopy;
            return toCopy;
        }
    }
}
