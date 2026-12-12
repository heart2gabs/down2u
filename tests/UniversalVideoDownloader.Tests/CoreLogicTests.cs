using System.Net;
using System.Net.Sockets;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using Xunit;

namespace UniversalVideoDownloader.Tests;

public sealed class CoreLogicTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "youtube")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "youtube")]
    [InlineData("https://www.instagram.com/reel/abc123/", "instagram")]
    [InlineData("https://vm.tiktok.com/ZM123456/", "tiktok")]
    [InlineData("https://fb.watch/abc123/", "facebook")]
    [InlineData("https://x.com/user/status/12345", "twitter")]
    [InlineData("https://bsky.app/profile/bsky.app/post/123", "bluesky")]
    [InlineData("https://pin.it/abc123", "pinterest")]
    [InlineData("https://br.pinterest.com/pin/12345/", "pinterest")]
    [InlineData("https://www.reddit.com/r/videos/comments/abc/title/", "reddit")]
    [InlineData("https://vimeo.com/12345678", "vimeo")]
    [InlineData("https://dai.ly/x8abcde", "dailymotion")]
    [InlineData("https://www.bilibili.com/video/BV1xx411c7mD", "bilibili")]
    [InlineData("https://archive.org/details/BigBuckBunny_124", "archive")]
    [InlineData("https://streamable.com/abcde", "streamable")]
    [InlineData("https://example.tumblr.com/post/12345", "tumblr")]
    [InlineData("https://vkvideo.ru/video-123_456", "vk")]
    [InlineData("https://www.threads.net/@zuck/post/12345", "threads")]
    [InlineData("https://www.threads.com/@zuck/post/12345", "threads")]
    [InlineData("https://rumble.com/v12345-sample.html", "rumble")]
    [InlineData("https://odysee.com/@channel:1/video:2", "odysee")]
    [InlineData("https://s.kw.ai/p/abc123", "kwai")]
    [InlineData("https://clips.twitch.tv/SampleClip", "twitch")]
    [InlineData("https://kick.com/streamer/videos/123", "kick")]
    [InlineData("https://www.snapchat.com/spotlight/W7_12345", "snapchat")]
    [InlineData("https://tilvids.com/w/abc123", "peertube")]
    [InlineData("https://custom.instance.org/videos/watch/1234-5678", "peertube")]
    [InlineData("https://www.bitchute.com/video/abc123/", "bitchute")]
    [InlineData("https://medal.tv/games/valorant/clips/abc123", "medal")]
    [InlineData("https://www.nicovideo.jp/watch/sm9", "niconico")]
    [InlineData("https://nico.ms/sm9", "niconico")]
    [InlineData("https://www.pixiv.net/en/artworks/12345678", "pixiv")]
    [InlineData("https://www.flickr.com/photos/user/1234567890/", "flickr")]
    [InlineData("https://www.deviantart.com/artist/art/Sample-12345", "deviantart")]
    [InlineData("https://soundcloud.com/artist/sample-track", "soundcloud")]
    [InlineData("https://on.soundcloud.com/abc123", "soundcloud")]
    [InlineData("https://artist.bandcamp.com/album/sample-album", "bandcamp")]
    [InlineData("https://bandcamp.com/discover", "bandcamp")]
    [InlineData("https://www.mixcloud.com/dj/sample-mix/", "mixcloud")]
    public void PlatformRegistry_DetectsAll32PriorityPlatforms(string url, string expectedId)
    {
        var validation = UrlValidator.Validate(url);
        Assert.True(validation.IsValid);
        var platform = PlatformRegistry.Detect(validation.NormalizedUri!);
        Assert.Equal(expectedId, platform.Id);
    }

    [Fact]
    public void PlatformRegistry_HasExactly32PriorityPlatforms()
    {
        Assert.Equal(32, PlatformRegistry.PriorityPlatforms.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("--exec calc.exe")]
    [InlineData("https://youtube.com/watch?v=1\n--exec calc")]
    [InlineData("http://127.0.0.1:8080/admin")]
    [InlineData("http://localhost/secret")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    public void UrlValidator_RejectsMaliciousOrInvalidUrls(string input)
    {
        var result = UrlValidator.Validate(input);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void UrlValidator_ExtractsMultipleUrlsFromTextAndShortcut()
    {
        var text = """
            [InternetShortcut]
            URL=https://youtu.be/abc123
            Check out https://vimeo.com/12345 and https://archive.org/details/test!
            """;

        var urls = UrlValidator.ExtractValidUrls(text);
        Assert.Equal(3, urls.Count);
    }

    [Fact]
    public void FilenameSanitizer_PreventsTraversalAndReservedNames()
    {
        Assert.Equal("_CON", FilenameSanitizer.SanitizeSegment("CON"));
        Assert.Equal("_NUL", FilenameSanitizer.SanitizeSegment("NUL"));
        Assert.DoesNotContain("..", FilenameSanitizer.SanitizeSegment("../../evil:file*name?.mp4"));

        var root = Path.Combine(Path.GetTempPath(), "uvd-test-root");
        var sub = FilenameSanitizer.ResolveTargetDirectory(root, organizeByPlatform: true, "../../Windows/System32");
        Assert.StartsWith(Path.GetFullPath(root), sub, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FilenameSanitizer_HandlesDuplicatePolicies()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Downloads\Sample.mp4",
            @"C:\Downloads\Sample (1).mp4"
        };

        var (renamed, skipped1) = FilenameSanitizer.ResolveUniqueFilePath(
            @"C:\Downloads", "Sample", "mp4", DuplicateFilePolicy.AutoRename, existing.Contains);
        Assert.False(skipped1);
        Assert.Equal(@"C:\Downloads\Sample (2).mp4", renamed);

        var (_, skipped2) = FilenameSanitizer.ResolveUniqueFilePath(
            @"C:\Downloads", "Sample", "mp4", DuplicateFilePolicy.Skip, existing.Contains);
        Assert.True(skipped2);

        var (overwritten, skipped3) = FilenameSanitizer.ResolveUniqueFilePath(
            @"C:\Downloads", "Sample", "mp4", DuplicateFilePolicy.Overwrite, existing.Contains);
        Assert.False(skipped3);
        Assert.Equal(@"C:\Downloads\Sample.mp4", overwritten);
    }

    [Fact]
    public void FormatSelectionEngine_NeverOffersArtificialUpscaling()
    {
        var formats = new List<MediaFormatOption>
        {
            new() { FormatId = "1", Extension = "mp4", Height = 720, Fps = 60, VideoCodec = "avc1.64001f", AudioCodec = "none", FileSizeBytes = 20_000_000 },
            new() { FormatId = "2", Extension = "m4a", VideoCodec = "none", AudioCodec = "mp4a.40.2", AudioBitrateKbps = 128, FileSizeBytes = 2_000_000 }
        };

        var available = FormatSelectionEngine.GetAvailableQualityPresets(formats);
        Assert.Contains(VideoQualityPreset.Best, available);
        Assert.Contains(VideoQualityPreset.Hd720p, available);
        Assert.DoesNotContain(VideoQualityPreset.Fhd1080p, available);
        Assert.DoesNotContain(VideoQualityPreset.Uhd4K, available);
        Assert.DoesNotContain(VideoQualityPreset.Uhd8K, available);

        var quick = FormatSelectionEngine.Evaluate(
            DownloadMode.QuickMp4, VideoQualityPreset.Best, VideoContainer.Mp4,
            AudioFormat.Mp3, AudioBitrate.Original, VideoCodecPreference.Auto,
            preferWatermarkFree: false, preferRemuxOverRecode: true, formats);

        Assert.False(quick.RequiresReencode);
        Assert.Contains("60fps", quick.EffectiveQualityLabel);
        Assert.Equal(22_000_000, quick.EstimatedBytes);
    }

    [Fact]
    public void FormatSelectionEngine_HonestConversionReporting()
    {
        var vp9OnlyFormats = new List<MediaFormatOption>
        {
            new() { FormatId = "248", Extension = "webm", Height = 1080, Fps = 30, VideoCodec = "vp9", AudioCodec = "none" },
            new() { FormatId = "251", Extension = "webm", VideoCodec = "none", AudioCodec = "opus", AudioBitrateKbps = 160 }
        };

        var quickMp4 = FormatSelectionEngine.Evaluate(
            DownloadMode.QuickMp4, VideoQualityPreset.Fhd1080p, VideoContainer.Mp4,
            AudioFormat.Mp3, AudioBitrate.Original, VideoCodecPreference.Auto,
            false, true, vp9OnlyFormats);
        Assert.True(quickMp4.RequiresReencode);

        var webmDirect = FormatSelectionEngine.Evaluate(
            DownloadMode.Video, VideoQualityPreset.Fhd1080p, VideoContainer.WebM,
            AudioFormat.Mp3, AudioBitrate.Original, VideoCodecPreference.Vp9,
            false, true, vp9OnlyFormats);
        Assert.False(webmDirect.RequiresReencode);
    }

    [Theory]
    [InlineData("ERROR: Video unavailable", DownloadErrorKind.MediaUnavailable)]
    [InlineData("ERROR: This video is private", DownloadErrorKind.PrivateOrProtected)]
    [InlineData("ERROR: This video is protected by Widevine DRM", DownloadErrorKind.PrivateOrProtected)]
    [InlineData("ERROR: HTTP Error 429: Too Many Requests", DownloadErrorKind.RateLimited)]
    [InlineData("ERROR: Unsupported URL: https://example.com", DownloadErrorKind.UnsupportedPlatform)]
    [InlineData("ERROR: No space left on device", DownloadErrorKind.InsufficientDiskSpace)]
    [InlineData("ERROR: Requested format is not available", DownloadErrorKind.QualityUnavailable)]
    public void ErrorClassifier_ClassifiesKnownErrorsAndSanitizesSecrets(string stderr, DownloadErrorKind expected)
    {
        var classified = ErrorClassifier.Classify(stderr + @" at C:\Users\alice\secret?token=abc123");
        Assert.Equal(expected, classified.Kind);
        Assert.DoesNotContain("alice", classified.SanitizedTechnicalDetails);
        Assert.DoesNotContain("abc123", classified.SanitizedTechnicalDetails);
    }

    [Fact]
    public void ErrorClassifier_ClassifiesOfflineSocketAndDnsFailuresWithoutDuplicateLines()
    {
        var socketEx = new SocketException((int)SocketError.HostNotFound);
        var fromSocket = ErrorClassifier.Classify(socketEx.Message, socketEx);
        Assert.Equal(DownloadErrorKind.NetworkFailure, fromSocket.Kind);
        Assert.Equal("Error_NetworkFailure", fromSocket.ResourceKey);
        Assert.DoesNotContain("\n", fromSocket.SanitizedTechnicalDetails);
        Assert.Contains("HostNotFound", fromSocket.SanitizedTechnicalDetails);

        var wrappedHttp = new HttpRequestException("Connection failed", socketEx);
        var fromWrapped = ErrorClassifier.Classify(wrappedHttp.Message, wrappedHttp);
        Assert.Equal(DownloadErrorKind.NetworkFailure, fromWrapped.Kind);
        Assert.Equal("Error_NetworkFailure", fromWrapped.ResourceKey);

        var timeoutCancel = new TaskCanceledException("The request was canceled due to timeout.", new TimeoutException());
        var fromTimeout = ErrorClassifier.Classify(timeoutCancel.Message, timeoutCancel);
        Assert.Equal(DownloadErrorKind.NetworkFailure, fromTimeout.Kind);

        var fromPtBrText = ErrorClassifier.Classify("Este host não é conhecido.");
        Assert.Equal(DownloadErrorKind.NetworkFailure, fromPtBrText.Kind);
        Assert.Equal("Error_NetworkFailure", fromPtBrText.ResourceKey);

        var from404 = ErrorClassifier.Classify("404", new HttpRequestException("Not found", null, HttpStatusCode.NotFound));
        Assert.Equal(DownloadErrorKind.MediaUnavailable, from404.Kind);
    }

    [Theory]
    [InlineData("localhost", false)]
    [InlineData("sub.localhost", false)]
    [InlineData("printer.local", false)]
    [InlineData("api.internal", false)]
    [InlineData("router.home.arpa", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.5", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:10.0.0.5", false)]
    [InlineData("youtube.com", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void PublicNetworkAddress_BlocksNonPublicAndAllowsPublicEndpoints(string host, bool expectedAllowed)
    {
        Assert.Equal(expectedAllowed, PublicNetworkAddress.IsAllowedHost(host));
    }

    [Theory]
    [InlineData("http://10.0.0.1/video.mp4")]
    [InlineData("http://192.168.1.10/watch")]
    [InlineData("https://172.16.5.2/media")]
    [InlineData("http://nas.local/movie.mp4")]
    [InlineData("https://metadata.internal/latest")]
    [InlineData("http://[::1]/secret")]
    public void UrlValidator_RejectsPrivateAndInternalTargets(string raw)
    {
        var result = UrlValidator.Validate(raw);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void AppSettings_DefaultsToSilentPrivacyFirstStartup()
    {
        var defaults = AppSettings.CreateDefault();
        Assert.False(defaults.AutoCheckDependencyUpdates);
        Assert.False(defaults.EnableClipboardMonitor);
    }

    [Fact]
    public void ByteFormatter_ParsesAndFormatsTimestampsAndClipTags()
    {
        Assert.True(ByteFormatter.TryParseTimestamp("45", out var s1));
        Assert.Equal(45, s1);

        Assert.True(ByteFormatter.TryParseTimestamp("02:15", out var s2));
        Assert.Equal(135, s2);

        Assert.True(ByteFormatter.TryParseTimestamp("01:02:03.5", out var s3));
        Assert.Equal(3723.5, s3);

        Assert.False(ByteFormatter.TryParseTimestamp("", out _));
        Assert.False(ByteFormatter.TryParseTimestamp("01:75", out _));
        Assert.False(ByteFormatter.TryParseTimestamp("-5", out _));
        Assert.False(ByteFormatter.TryParseTimestamp("1:2:3:4", out _));

        Assert.Equal("00:02:15", ByteFormatter.FormatYtDlpSectionTime(135));
        Assert.Equal("01:02:03.50", ByteFormatter.FormatYtDlpSectionTime(3723.5));
        Assert.Equal("01m15s-02m30s", ByteFormatter.FormatClipFilenameTag(75, 150));
        Assert.Equal("00m30s-end", ByteFormatter.FormatClipFilenameTag(30, null));
    }

    [Fact]
    public void SubtitleCleaner_StripsVttAndSrtMetadataTimestampsTagsAndRollingDuplicates()
    {
        const string sampleVtt = """
            WEBVTT
            Kind: captions
            Language: pt

            NOTE Auto generated sample

            00:00:01.000 --> 00:00:03.000 align:start position:0%
            Olá<00:00:01.500><c> mundo</c>

            00:00:03.000 --> 00:00:05.000
            Olá mundo &amp; bem-vindos!

            00:00:05.000 --> 00:00:07.000
            Olá mundo &amp; bem-vindos!
            {\an8}<i>Segunda linha</i>
            """;

        var plain = SubtitleCleaner.ConvertToPlainText(sampleVtt);
        Assert.DoesNotContain("WEBVTT", plain);
        Assert.DoesNotContain("-->", plain);
        Assert.DoesNotContain("<c>", plain);
        Assert.DoesNotContain("NOTE", plain);
        Assert.DoesNotContain(@"{\an8}", plain);
        Assert.Contains("Olá mundo & bem-vindos!", plain);
        Assert.Contains("Segunda linha", plain);
        Assert.Equal(2, plain.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void MediaIdentityHelper_NormalizesUrlsExtractsCanonicalIdsAndDetectsPlaylists()
    {
        var (n1, id1, p1) = MediaIdentityHelper.ExtractIdentity("https://youtu.be/dQw4w9WgXcQ?si=track123&t=42");
        var (n2, id2, p2) = MediaIdentityHelper.ExtractIdentity("https://www.youtube.com/watch?v=dQw4w9WgXcQ&feature=share");
        var (n3, id3, p3) = MediaIdentityHelper.ExtractIdentity("https://www.youtube.com/shorts/dQw4w9WgXcQ");

        Assert.Equal("youtube", p1);
        Assert.Equal("dQw4w9WgXcQ", id1);
        Assert.Equal(id1, id2);
        Assert.Equal(id1, id3);
        Assert.Equal(n1, n2);
        Assert.Equal(n1, n3);
        Assert.Equal(p1, p2);
        Assert.Equal(p1, p3);

        Assert.True(MediaIdentityHelper.IsLikelyPlaylistUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ&list=PL123456"));
        Assert.False(MediaIdentityHelper.IsLikelyPlaylistUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ"));
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            MediaIdentityHelper.BuildSingleVideoUrlIfPlaylist("https://www.youtube.com/watch?v=dQw4w9WgXcQ&list=PL123456"));
    }

    [Fact]
    public void FormatSelectionEngine_EvaluatesThumbnailAndSubtitleModes()
    {
        var thumb = FormatSelectionEngine.Evaluate(
            DownloadMode.ThumbnailOnly, VideoQualityPreset.Best, VideoContainer.Mp4,
            AudioFormat.Mp3, AudioBitrate.Original, VideoCodecPreference.Auto, false, true, null);
        Assert.False(thumb.RequiresReencode);
        Assert.Equal("Thumbnail", thumb.EffectiveQualityLabel);

        var sub = FormatSelectionEngine.Evaluate(
            DownloadMode.SubtitlesOnly, VideoQualityPreset.Best, VideoContainer.Mp4,
            AudioFormat.Mp3, AudioBitrate.Original, VideoCodecPreference.Auto, false, true, null);
        Assert.False(sub.RequiresReencode);
        Assert.Equal("Subtitles", sub.EffectiveQualityLabel);
    }

    [Fact]
    public void FilenameSanitizer_BlocksReservedWithDotPreservesSurrogatesAndSanitizesExtension()
    {
        Assert.Equal("_CON.test", FilenameSanitizer.SanitizeSegment("CON.test"));
        Assert.Equal("_NUL.mp4", FilenameSanitizer.SanitizeSegment("NUL.mp4"));

        // Truncation must never leave a dangling UTF-16 high surrogate
        var emojis = new string('A', 139) + "😀😀😀";
        var truncated = FilenameSanitizer.SanitizeSegment(emojis, maxLength: 140);
        Assert.False(char.IsHighSurrogate(truncated[^1]));

        // Dirty extensions from query strings must be sanitized
        var (path, _) = FilenameSanitizer.ResolveUniqueFilePath(
            @"C:\Downloads", "test", "mp4?foo=1&bar=2", DuplicateFilePolicy.AutoRename, _ => false);
        Assert.EndsWith(".mp4", path, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("?", path);

        // Long base directory must shrink filename budget instead of exceeding MAX_PATH unnecessarily
        var longDir = @"C:\Downloads\" + new string('x', 225);
        var (longPath, _) = FilenameSanitizer.ResolveUniqueFilePath(
            longDir, new string('v', 100), "mp4", DuplicateFilePolicy.AutoRename, _ => false);
        Assert.True(longPath.Length <= 260, $"Expected path <= 260 chars, got {longPath.Length}");
    }

    [Fact]
    public void FormatSelectionEngine_HonorsExplicit4KInQuickMp4PrefersAacAndMapsAacToM4a()
    {
        var formats = new List<MediaFormatOption>
        {
            new() { FormatId = "313", Extension = "webm", Height = 2160, Fps = 30, VideoCodec = "vp9", AudioCodec = "none" },
            new() { FormatId = "137", Extension = "mp4", Height = 1080, Fps = 30, VideoCodec = "avc1.640028", AudioCodec = "none" },
            new() { FormatId = "140", Extension = "m4a", VideoCodec = "none", AudioCodec = "mp4a.40.2", AudioBitrateKbps = 128 }
        };

        var quick4k = FormatSelectionEngine.Evaluate(
            DownloadMode.QuickMp4, VideoQualityPreset.Uhd4K, VideoContainer.Mp4,
            AudioFormat.Mp3, AudioBitrate.Original, VideoCodecPreference.Auto,
            preferWatermarkFree: false, preferRemuxOverRecode: true, formats);

        Assert.Equal("2160p", quick4k.EffectiveQualityLabel);
        Assert.True(quick4k.RequiresReencode);
        Assert.DoesNotContain("vcodec^=avc1", quick4k.FormatSelector);

        var customMp4 = FormatSelectionEngine.Evaluate(
            DownloadMode.Video, VideoQualityPreset.Best, VideoContainer.Mp4,
            AudioFormat.Mp3, AudioBitrate.Original, VideoCodecPreference.Auto,
            preferWatermarkFree: false, preferRemuxOverRecode: true, formats);
        Assert.Contains("bestaudio[acodec^=mp4a]", customMp4.FormatSelector);

        var aacAudio = FormatSelectionEngine.Evaluate(
            DownloadMode.AudioOnly, VideoQualityPreset.Best, VideoContainer.Mp4,
            AudioFormat.Aac, AudioBitrate.Kbps192, VideoCodecPreference.Auto,
            preferWatermarkFree: false, preferRemuxOverRecode: true, formats);
        Assert.Equal("m4a", aacAudio.OutputExtension);
    }

    [Fact]
    public void ErrorClassifier_ClassifiesYouTubeUnavailableHttp401451AndRedactsAllDrives()
    {
        var unavail = ErrorClassifier.Classify("ERROR: [youtube] 00000000000: This video is unavailable");
        Assert.Equal(DownloadErrorKind.MediaUnavailable, unavail.Kind);

        var err401 = ErrorClassifier.Classify("401", new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized));
        Assert.Equal(DownloadErrorKind.PrivateOrProtected, err401.Kind);

        var err451 = ErrorClassifier.Classify("451", new HttpRequestException("Legal", null, HttpStatusCode.UnavailableForLegalReasons));
        Assert.Equal(DownloadErrorKind.AccessRestricted, err451.Kind);

        var scrubbed = ErrorClassifier.SanitizeTechnicalDetails(@"D:\Users\alice\clip.mp4?sig=abc123&signature=def456");
        Assert.DoesNotContain("alice", scrubbed);
        Assert.DoesNotContain("abc123", scrubbed);
        Assert.DoesNotContain("def456", scrubbed);

        var innerDiskFull = new IOException("Disk full", unchecked((int)0x80070027));
        var wrapped = new InvalidOperationException("Write failed", innerDiskFull);
        Assert.Equal(DownloadErrorKind.InsufficientDiskSpace, ErrorClassifier.Classify(wrapped.Message, wrapped).Kind);
    }

    [Fact]
    public void UrlValidator_And_PublicNetworkAddress_RejectFilenamesCredentialsAndTunnelIpv6()
    {
        var extracted = UrlValidator.ExtractValidUrls("readme.txt\nvideo.mp4\nv2.0.2\nerror.log\nhttps://youtu.be/dQw4w9WgXcQ");
        Assert.Single(extracted);
        Assert.Equal("https://youtu.be/dQw4w9WgXcQ", extracted[0].AbsoluteUri);

        Assert.False(UrlValidator.Validate("https://user:pass@youtube.com/watch?v=dQw4w9WgXcQ").IsValid);
        Assert.False(PublicNetworkAddress.IsAllowedHost("2002:7f00:0001::1"));
        Assert.False(PublicNetworkAddress.IsAllowedHost("64:ff9b::127.0.0.1"));
        Assert.False(PublicNetworkAddress.IsAllowedHost("2001:0000:4136:e378:8000:63bf:3fff:fdd2"));
    }

    [Fact]
    public void ByteFormatter_SubtitleCleaner_And_MediaIdentity_HandleEdgeCases()
    {
        Assert.True(ByteFormatter.TryParseTimestamp("01:23,5", out var commaSec));
        Assert.Equal(83.5, commaSec, precision: 3);
        Assert.False(ByteFormatter.TryParseTimestamp(new string('9', 320), out _));

        const string srtWithNumericLine = "1\n00:00:01,000 --> 00:00:03,000\n2026\n\n2\n00:00:04,000 --> 00:00:06,000\nHello\n";
        var cleaned = SubtitleCleaner.ConvertToPlainText(srtWithNumericLine);
        Assert.Contains("2026", cleaned);
        Assert.Contains("Hello", cleaned);
        Assert.DoesNotContain("1\n", cleaned);

        var (normPl, _, _) = MediaIdentityHelper.ExtractIdentity(
            "https://www.youtube.com/playlist?list=PL1234567890123456",
            explicitMediaId: "PL1234567890123456",
            explicitPlatformId: "youtube");
        Assert.DoesNotContain("watch?v=PL", normPl);

        var idA = MediaIdentityHelper.ComputeDeterministicId("kwai", "https://s.kw.ai/p/abc");
        var idB = MediaIdentityHelper.ComputeDeterministicId("kwai", "https://s.kw.ai/p/abc");
        Assert.Equal(idA, idB);
        Assert.StartsWith("kwai_", idA);
    }
}
