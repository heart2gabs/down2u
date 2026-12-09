using System.Net;
using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

/// <summary>
/// Dedicated modular public extractor for Kwai (kwai.com, k.kwai.com, s.kw.ai, m.kwai.com).
/// Resolves public share links and extracts publicly exposed video streams and OpenGraph metadata.
/// </summary>
public sealed partial class KwaiExtractor : IMediaExtractor
{
    private readonly HttpClient _http;
    private readonly IDiagnosticsLogger _logger;

    public string Name => "KwaiExtractor";
    public int Priority => 5;

    public KwaiExtractor(HttpClient httpClient, IDiagnosticsLogger logger)
    {
        _http = httpClient;
        _logger = logger;
    }

    public bool CanHandle(Uri uri, PlatformDescriptor platform) => platform.Id == "kwai";

    [GeneratedRegex("""<meta\s+(?:property|name)=["'](?<key>og:[^"']+|twitter:[^"']+)["']\s+content=["'](?<val>[^"']+)["']""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex("""<meta\s+content=["'](?<val>[^"']+)["']\s+(?:property|name)=["'](?<key>og:[^"']+|twitter:[^"']+)["']""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MetaTagReversedRegex();

    [GeneratedRegex(@"\\?""(?:photoUrl|mp4Url|srcNoMark|playUrl|contentUrl)\\?""\s*:\s*\\?""(?<url>https?:[^""]+?\.mp4[^""]*?)\\?""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VideoFieldRegex();

    [GeneratedRegex("""<video[^>]+src=["'](?<url>https?:[^"']+)["']""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VideoTagRegex();

    [GeneratedRegex(@"\\?""(?:userName|authorName|nickname)\\?""\s*:\s*\\?""(?<name>[^""]{1,60})\\?""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AuthorRegex();

    [GeneratedRegex(@"\\?""caption\\?""\s*:\s*\\?""(?<caption>[^""]{1,240})\\?""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex CaptionRegex();

    public async Task<MediaAnalysisResult?> ExtractAsync(
        Uri uri,
        PlatformDescriptor platform,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Mobile Safari/537.36");
            req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            req.Headers.AcceptLanguage.ParseAdd("pt-BR,pt;q=0.9,en-US;q=0.8");

            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new MediaExtractionException(
                    resp.StatusCode == HttpStatusCode.NotFound ? DownloadErrorKind.MediaUnavailable : DownloadErrorKind.AccessRestricted,
                    resp.StatusCode == HttpStatusCode.NotFound ? "Error_MediaUnavailable" : "Error_AccessRestricted",
                    $"Kwai returned HTTP {(int)resp.StatusCode}");
            }

            var html = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var finalUri = resp.RequestMessage?.RequestUri ?? uri;

            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in MetaTagRegex().Matches(html))
                meta.TryAdd(m.Groups["key"].Value, WebUtility.HtmlDecode(m.Groups["val"].Value));
            foreach (Match m in MetaTagReversedRegex().Matches(html))
                meta.TryAdd(m.Groups["key"].Value, WebUtility.HtmlDecode(m.Groups["val"].Value));

            var videoCandidates = new List<(string Url, bool IsNoMark)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match m in VideoFieldRegex().Matches(html))
            {
                var url = UnescapeUrl(m.Groups["url"].Value);
                if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
                {
                    var isNoMark = m.Value.Contains("srcNoMark", StringComparison.OrdinalIgnoreCase);
                    videoCandidates.Add((url, isNoMark));
                }
            }

            foreach (Match m in VideoTagRegex().Matches(html))
            {
                var url = UnescapeUrl(m.Groups["url"].Value);
                if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
                    videoCandidates.Add((url, false));
            }

            if (meta.TryGetValue("og:video", out var ogVideo) || meta.TryGetValue("og:video:url", out ogVideo))
            {
                var url = UnescapeUrl(ogVideo);
                if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
                    videoCandidates.Add((url, false));
            }

            if (videoCandidates.Count == 0)
            {
                throw new MediaExtractionException(
                    DownloadErrorKind.MediaUnavailable,
                    "Error_MediaUnavailable",
                    "No public video stream could be extracted from this Kwai page.");
            }

            var preferred = videoCandidates.FirstOrDefault(v => v.IsNoMark);
            var primaryUrl = string.IsNullOrWhiteSpace(preferred.Url) ? videoCandidates[0].Url : preferred.Url;

            var captionMatch = CaptionRegex().Match(html);
            var title = captionMatch.Success
                ? UnescapeJsonString(captionMatch.Groups["caption"].Value)
                : meta.GetValueOrDefault("og:title") ?? meta.GetValueOrDefault("og:description") ?? "Kwai Video";

            var authorMatch = AuthorRegex().Match(html);
            var author = authorMatch.Success ? UnescapeJsonString(authorMatch.Groups["name"].Value) : "Kwai";
            var thumb = UnescapeUrl(meta.GetValueOrDefault("og:image"));

            var formats = videoCandidates.Select((c, i) => new MediaFormatOption
            {
                FormatId = c.IsNoMark ? "kwai-nomark" : $"kwai-{i}",
                Extension = "mp4",
                VideoCodec = "avc1",
                AudioCodec = "mp4a",
                FormatNote = c.IsNoMark ? "No Watermark" : "Public MP4",
                IsWatermarkFree = c.IsNoMark,
                DirectUrl = c.Url
            }).ToList();

            var kwaiId = MediaIdentityHelper.TryExtractMediaIdFromUri(finalUri, "kwai")
                         ?? MediaIdentityHelper.ComputeDeterministicId("kwai", finalUri.AbsoluteUri);

            var item = new MediaItemInfo
            {
                Id = kwaiId,
                SourceUrl = finalUri.AbsoluteUri,
                Title = string.IsNullOrWhiteSpace(title) ? "Kwai Video" : title.Trim(),
                Author = author,
                PlatformId = platform.Id,
                PlatformName = platform.DisplayName,
                ThumbnailUrl = thumb,
                MediaKind = MediaKind.Video,
                DirectMediaUrl = primaryUrl,
                DirectMediaExtension = "mp4",
                Formats = formats,
                IsWatermarkFreeAvailable = videoCandidates.Any(v => v.IsNoMark),
                IsSelected = true
            };

            return new MediaAnalysisResult
            {
                SourceUrl = finalUri.AbsoluteUri,
                Platform = platform,
                IsCollection = false,
                CollectionKind = MediaKind.Video,
                Title = item.Title,
                Author = item.Author,
                ThumbnailUrl = item.ThumbnailUrl,
                Items = [item],
                ExtractorUsed = Name,
                SupportsWatermarkFreeStream = item.IsWatermarkFreeAvailable,
                AvailableResolutions = ["Original"]
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new MediaExtractionException(ErrorClassifier.Classify("Request timed out", new TimeoutException("Kwai request timed out.")));
        }
        catch (MediaExtractionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("KwaiExtractor", $"Extraction error: {ex.Message}");
            throw new MediaExtractionException(Core.Services.ErrorClassifier.Classify(ex.Message, ex));
        }
    }

    private static string? UnescapeUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var decoded = WebUtility.HtmlDecode(raw)
            .Replace("\\/", "/", StringComparison.Ordinal)
            .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase);
        return Uri.TryCreate(decoded, UriKind.Absolute, out var u) && (u.Scheme is "http" or "https")
            ? u.AbsoluteUri
            : null;
    }

    private static string UnescapeJsonString(string raw) =>
        raw.Replace("\\n", " ", StringComparison.Ordinal)
           .Replace("\\\"", "\"", StringComparison.Ordinal)
           .Trim();
}
