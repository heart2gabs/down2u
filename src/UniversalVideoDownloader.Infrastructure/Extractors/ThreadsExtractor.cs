using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

/// <summary>
/// Dedicated modular public extractor for Threads (threads.net / threads.com).
/// Reads only public HTML/embed metadata and embedded public media JSON; never bypasses authentication or DRM.
/// </summary>
public sealed partial class ThreadsExtractor : IMediaExtractor
{
    private readonly HttpClient _http;
    private readonly IDiagnosticsLogger _logger;

    public string Name => "ThreadsExtractor";
    public int Priority => 5;

    public ThreadsExtractor(HttpClient httpClient, IDiagnosticsLogger logger)
    {
        _http = httpClient;
        _logger = logger;
    }

    public bool CanHandle(Uri uri, PlatformDescriptor platform) => platform.Id == "threads";

    [GeneratedRegex("""<meta\s+(?:property|name)=["'](?<key>og:[^"']+|twitter:[^"']+)["']\s+content=["'](?<val>[^"']+)["']""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex("""<meta\s+content=["'](?<val>[^"']+)["']\s+(?:property|name)=["'](?<key>og:[^"']+|twitter:[^"']+)["']""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MetaTagReversedRegex();

    [GeneratedRegex(@"\\?""video_versions\\?""\s*:\s*\[\s*\{[^\]]*?\\?""url\\?""\s*:\s*\\?""(?<url>https?:[^""\\]+(?:\\.[^""\\]*)*)\\?""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VideoVersionsRegex();

    [GeneratedRegex(@"\\?""image_versions2\\?""\s*:\s*\{\s*\\?""candidates\\?""\s*:\s*\[\s*\{[^\]]*?\\?""url\\?""\s*:\s*\\?""(?<url>https?:[^""\\]+(?:\\.[^""\\]*)*)\\?""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ImageVersionsRegex();

    [GeneratedRegex(@"\\?""username\\?""\s*:\s*\\?""(?<user>[a-zA-Z0-9._]{1,40})\\?""", RegexOptions.Compiled)]
    private static partial Regex UsernameRegex();

    public async Task<MediaAnalysisResult?> ExtractAsync(
        Uri uri,
        PlatformDescriptor platform,
        CancellationToken cancellationToken = default)
    {
        var html = await FetchPublicHtmlAsync(uri, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(html))
        {
            // Also attempt public embed endpoint (/embed) which often renders cleanly for public posts
            var embedUrl = BuildEmbedUri(uri);
            if (embedUrl is not null)
                html = await FetchPublicHtmlAsync(embedUrl, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(html))
        {
            throw new MediaExtractionException(
                DownloadErrorKind.MediaUnavailable,
                "Error_MediaUnavailable",
                "Threads returned an empty or inaccessible response for this URL.");
        }

        if (html.Contains("login_required", StringComparison.OrdinalIgnoreCase) &&
            !html.Contains("og:image", StringComparison.OrdinalIgnoreCase) &&
            !html.Contains("video_versions", StringComparison.OrdinalIgnoreCase))
        {
            throw new MediaExtractionException(
                DownloadErrorKind.PrivateOrProtected,
                "Error_PrivateOrProtected",
                "This Threads post requires sign-in or is private.");
        }

        var meta = ParseMetaTags(html);
        var title = WebUtility.HtmlDecode(meta.GetValueOrDefault("og:description")
                    ?? meta.GetValueOrDefault("og:title")
                    ?? "Threads Post").Trim();
        if (title.Length > 140) title = title[..140].Trim() + "...";

        var author = ExtractAuthorFromUrlOrHtml(uri, html, meta);
        var thumb = UnescapeJsonUrl(meta.GetValueOrDefault("og:image"));

        var videoUrls = new List<string>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (meta.TryGetValue("og:video", out var ogVideo) || meta.TryGetValue("og:video:secure_url", out ogVideo))
        {
            var clean = UnescapeJsonUrl(ogVideo);
            if (!string.IsNullOrWhiteSpace(clean) && seenUrls.Add(clean))
                videoUrls.Add(clean);
        }

        foreach (Match m in VideoVersionsRegex().Matches(html))
        {
            var clean = UnescapeJsonUrl(m.Groups["url"].Value);
            if (!string.IsNullOrWhiteSpace(clean) && seenUrls.Add(clean))
                videoUrls.Add(clean);
        }

        var imageUrls = new List<string>();
        foreach (Match m in ImageVersionsRegex().Matches(html))
        {
            var clean = UnescapeJsonUrl(m.Groups["url"].Value);
            if (!string.IsNullOrWhiteSpace(clean) &&
                !clean.Contains("profile_pic", StringComparison.OrdinalIgnoreCase) &&
                !clean.Contains("s150x150", StringComparison.OrdinalIgnoreCase) &&
                seenUrls.Add(clean))
            {
                imageUrls.Add(clean);
            }
        }

        if (videoUrls.Count == 0 && imageUrls.Count == 0 && !string.IsNullOrWhiteSpace(thumb))
        {
            imageUrls.Add(thumb);
        }

        var postId = MediaIdentityHelper.TryExtractMediaIdFromUri(uri, "threads")
                     ?? MediaIdentityHelper.ComputeDeterministicId("threads", uri.AbsoluteUri);
        var totalMediaCount = videoUrls.Count + (videoUrls.Count == 0 ? imageUrls.Count : 0);

        var items = new List<MediaItemInfo>();
        var idx = 1;
        foreach (var vUrl in videoUrls.Take(15))
        {
            items.Add(new MediaItemInfo
            {
                Id = totalMediaCount > 1 ? $"threads_{postId}_v{idx}" : $"threads_{postId}",
                SourceUrl = uri.AbsoluteUri,
                Title = videoUrls.Count + imageUrls.Count > 1 ? $"{title} ({idx})" : title,
                Author = author,
                PlatformId = platform.Id,
                PlatformName = platform.DisplayName,
                ThumbnailUrl = thumb,
                MediaKind = MediaKind.Video,
                DirectMediaUrl = vUrl,
                DirectMediaExtension = "mp4",
                Formats =
                [
                    new MediaFormatOption
                    {
                        FormatId = "threads-mp4",
                        Extension = "mp4",
                        VideoCodec = "avc1",
                        AudioCodec = "mp4a",
                        FormatNote = "Public MP4",
                        DirectUrl = vUrl
                    }
                ],
                IsSelected = true
            });
            idx++;
        }

        // Only attach images if there are no videos (single photo/carousel) or carousel has mixed images
        if (videoUrls.Count == 0)
        {
            foreach (var imgUrl in imageUrls.Take(15))
            {
                items.Add(new MediaItemInfo
                {
                    Id = totalMediaCount > 1 ? $"threads_{postId}_i{idx}" : $"threads_{postId}",
                    SourceUrl = uri.AbsoluteUri,
                    Title = imageUrls.Count > 1 ? $"{title} ({idx})" : title,
                    Author = author,
                    PlatformId = platform.Id,
                    PlatformName = platform.DisplayName,
                    ThumbnailUrl = imgUrl,
                    MediaKind = MediaKind.Image,
                    DirectMediaUrl = imgUrl,
                    DirectMediaExtension = "jpg",
                    IsSelected = true
                });
                idx++;
            }
        }

        if (items.Count == 0)
        {
            _logger.Warn("ThreadsExtractor", $"No public media streams detected for {uri.AbsoluteUri}");
            throw new MediaExtractionException(
                DownloadErrorKind.MediaUnavailable,
                "Error_MediaUnavailable",
                "No downloadable public video or image was found in this Threads post.");
        }

        return new MediaAnalysisResult
        {
            SourceUrl = uri.AbsoluteUri,
            Platform = platform,
            IsCollection = items.Count > 1,
            CollectionKind = items.Count > 1 ? MediaKind.Carousel : items[0].MediaKind,
            Title = title,
            Author = author,
            ThumbnailUrl = thumb ?? items[0].ThumbnailUrl,
            Items = items,
            ExtractorUsed = Name,
            AvailableResolutions = videoUrls.Count > 0 ? ["Original"] : []
        };
    }

    private async Task<string?> FetchPublicHtmlAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36");
            req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            req.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9,pt-BR;q=0.8");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");

            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            return await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new MediaExtractionException(ErrorClassifier.Classify("Request timed out", new TimeoutException("Threads request timed out.")));
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or TimeoutException)
        {
            _logger.Warn("ThreadsExtractor", $"HTTP fetch failed: {ex.Message}");
            throw new MediaExtractionException(ErrorClassifier.Classify(ex.Message, ex));
        }
        catch (Exception ex)
        {
            _logger.Warn("ThreadsExtractor", $"HTTP fetch failed: {ex.Message}");
            return null;
        }
    }

    private static Uri? BuildEmbedUri(Uri uri)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/embed", StringComparison.OrdinalIgnoreCase))
            return null;

        return Uri.TryCreate($"{uri.Scheme}://{uri.Host}{path}/embed", UriKind.Absolute, out var embed) ? embed : null;
    }

    private static Dictionary<string, string> ParseMetaTags(string html)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in MetaTagRegex().Matches(html))
            dict.TryAdd(m.Groups["key"].Value, m.Groups["val"].Value);
        foreach (Match m in MetaTagReversedRegex().Matches(html))
            dict.TryAdd(m.Groups["key"].Value, m.Groups["val"].Value);
        return dict;
    }

    private static string ExtractAuthorFromUrlOrHtml(Uri uri, string html, Dictionary<string, string> meta)
    {
        var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var handle = segs.FirstOrDefault(s => s.StartsWith('@'));
        if (!string.IsNullOrWhiteSpace(handle))
            return handle;

        var m = UsernameRegex().Match(html);
        if (m.Success)
            return "@" + m.Groups["user"].Value;

        if (meta.TryGetValue("og:title", out var ogTitle))
        {
            var decoded = WebUtility.HtmlDecode(ogTitle);
            var idx = decoded.IndexOf("(@", StringComparison.Ordinal);
            if (idx >= 0)
            {
                var end = decoded.IndexOf(')', idx);
                if (end > idx)
                    return decoded[(idx + 1)..end];
            }
        }

        return "Threads";
    }

    private static string? UnescapeJsonUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var decoded = WebUtility.HtmlDecode(raw)
            .Replace("\\/", "/", StringComparison.Ordinal)
            .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase)
            .Replace("\\u0025", "%", StringComparison.OrdinalIgnoreCase);
        return Uri.TryCreate(decoded, UriKind.Absolute, out var u) && (u.Scheme is "http" or "https")
            ? u.AbsoluteUri
            : null;
    }
}
