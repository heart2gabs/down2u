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
    public void PlatformRegistry_DetectsAll26PriorityPlatforms(string url, string expectedId)
    {
        var validation = UrlValidator.Validate(url);
        Assert.True(validation.IsValid);
        var platform = PlatformRegistry.Detect(validation.NormalizedUri!);
        Assert.Equal(expectedId, platform.Id);
    }

    [Fact]
    public void PlatformRegistry_HasExactly26PriorityPlatforms()
    {
        Assert.Equal(26, PlatformRegistry.PriorityPlatforms.Count);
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
}
