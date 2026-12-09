using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

/// <summary>
/// Modular fallback extractor for public images, GIFs, and multi-image carousels when yt-dlp
/// reports no video formats (e.g. Bluesky image posts via official public AppView API,
/// Reddit image/gallery posts via public JSON, and Pinterest/Tumblr/OpenGraph public media).
/// </summary>
public sealed partial class PublicMediaFallbackExtractor : IMediaExtractor
{
    private readonly HttpClient _http;
    private readonly IDiagnosticsLogger _logger;

    public string Name => "PublicMediaFallback";
    public int Priority => 20;

    public PublicMediaFallbackExtractor(HttpClient httpClient, IDiagnosticsLogger logger)
    {
        _http = httpClient;
        _logger = logger;
    }

    public bool CanHandle(Uri uri, PlatformDescriptor platform) =>
        platform.Id is "bluesky" or "reddit" or "pinterest" or "tumblr" or "twitter" or "instagram";

    [GeneratedRegex("""<meta\s+(?:property|name)=["'](?<key>og:[^"']+|twitter:[^"']+)["']\s+content=["'](?<val>[^"']+)["']""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex("""<meta\s+content=["'](?<val>[^"']+)["']\s+(?:property|name)=["'](?<key>og:[^"']+|twitter:[^"']+)["']""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MetaTagReversedRegex();

    [GeneratedRegex(@"^/profile/(?<actor>[^/]+)/post/(?<rkey>[^/?#]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BlueskyPostPathRegex();

    public async Task<MediaAnalysisResult?> ExtractAsync(
        Uri uri,
        PlatformDescriptor platform,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (platform.Id == "bluesky")
                return await TryExtractBlueskyAsync(uri, platform, cancellationToken).ConfigureAwait(false);

            if (platform.Id == "reddit")
                return await TryExtractRedditAsync(uri, platform, cancellationToken).ConfigureAwait(false);

            return await TryExtractOpenGraphMediaAsync(uri, platform, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or TimeoutException)
        {
            _logger.Warn("PublicMediaFallback", $"Network failure for {platform.Id}: {ex.Message}");
            throw new MediaExtractionException(ErrorClassifier.Classify(ex.Message, ex));
        }
        catch (Exception ex)
        {
            _logger.Warn("PublicMediaFallback", $"Fallback failed for {platform.Id}: {ex.Message}");
            return null;
        }
    }

    private async Task<MediaAnalysisResult?> TryExtractBlueskyAsync(Uri uri, PlatformDescriptor platform, CancellationToken cancellationToken)
    {
        var match = BlueskyPostPathRegex().Match(uri.AbsolutePath);
        if (!match.Success) return null;

        var actor = match.Groups["actor"].Value;
        var rkey = match.Groups["rkey"].Value;

        // Resolve handle -> DID if needed via official public Bluesky API
        var did = actor;
        if (!actor.StartsWith("did:", StringComparison.OrdinalIgnoreCase))
        {
            var resolveUrl = $"https://public.api.bsky.app/xrpc/com.atproto.identity.resolveHandle?handle={Uri.EscapeDataString(actor)}";
            using var resDoc = await FetchJsonAsync(resolveUrl, cancellationToken).ConfigureAwait(false);
            did = resDoc?.RootElement.TryGetProperty("did", out var didEl) == true ? didEl.GetString() ?? actor : actor;
        }

        var atUri = $"at://{did}/app.bsky.feed.post/{rkey}";
        var threadUrl = $"https://public.api.bsky.app/xrpc/app.bsky.feed.getPostThread?uri={Uri.EscapeDataString(atUri)}&depth=0";
        using var doc = await FetchJsonAsync(threadUrl, cancellationToken).ConfigureAwait(false);
        if (doc is null || !doc.RootElement.TryGetProperty("thread", out var thread) || !thread.TryGetProperty("post", out var post))
            return null;

        var author = post.TryGetProperty("author", out var a) && a.TryGetProperty("handle", out var h)
            ? "@" + h.GetString()
            : actor;

        var text = post.TryGetProperty("record", out var rec) && rec.TryGetProperty("text", out var t)
            ? t.GetString() ?? "Bluesky Post"
            : "Bluesky Post";

        var title = text.Length > 100 ? text[..100].Trim() + "..." : (string.IsNullOrWhiteSpace(text) ? $"Bluesky - {author}" : text);
        var items = new List<MediaItemInfo>();

        var postKey = MediaIdentityHelper.ComputeDeterministicId("bsky", $"{did}/{rkey}");

        if (post.TryGetProperty("embed", out var embed))
        {
            CollectBlueskyEmbedImages(embed, uri, platform, postKey, title, author, items);
        }

        if (items.Count == 0)
            return null;

        return new MediaAnalysisResult
        {
            SourceUrl = uri.AbsoluteUri,
            Platform = platform,
            IsCollection = items.Count > 1,
            CollectionKind = items.Count > 1 ? MediaKind.Carousel : items[0].MediaKind,
            Title = title,
            Author = author,
            ThumbnailUrl = items[0].ThumbnailUrl,
            Items = items,
            ExtractorUsed = "Bluesky Public API"
        };
    }

    private static void CollectBlueskyEmbedImages(
        JsonElement embed,
        Uri uri,
        PlatformDescriptor platform,
        string postKey,
        string title,
        string author,
        List<MediaItemInfo> items)
    {
        // Support public Bluesky HLS video embeds returned directly by public.api.bsky.app
        if (embed.TryGetProperty("playlist", out var playlistEl) && playlistEl.ValueKind == JsonValueKind.String)
        {
            var playlistUrl = playlistEl.GetString();
            var thumb = embed.TryGetProperty("thumbnail", out var th) ? th.GetString() : null;
            if (!string.IsNullOrWhiteSpace(playlistUrl))
            {
                items.Add(new MediaItemInfo
                {
                    Id = $"{postKey}_v{items.Count + 1}",
                    SourceUrl = playlistUrl,
                    Title = title,
                    Author = author,
                    PlatformId = platform.Id,
                    PlatformName = platform.DisplayName,
                    ThumbnailUrl = thumb,
                    MediaKind = MediaKind.Video,
                    Formats =
                    [
                        new MediaFormatOption
                        {
                            FormatId = "bsky-hls",
                            Extension = "mp4",
                            VideoCodec = "avc1",
                            AudioCodec = "mp4a",
                            FormatNote = "Bluesky Public HLS"
                        }
                    ],
                    IsSelected = true
                });
            }
        }

        if (embed.TryGetProperty("images", out var imagesEl) && imagesEl.ValueKind == JsonValueKind.Array)
        {
            var i = 1;
            var imgCount = imagesEl.GetArrayLength();
            foreach (var img in imagesEl.EnumerateArray())
            {
                var full = img.TryGetProperty("fullsize", out var f) ? f.GetString() : null;
                var thumb = img.TryGetProperty("thumb", out var th) ? th.GetString() : full;
                if (string.IsNullOrWhiteSpace(full)) continue;

                items.Add(new MediaItemInfo
                {
                    Id = imgCount > 1 ? $"{postKey}_i{i}" : postKey,
                    SourceUrl = uri.AbsoluteUri,
                    Title = imgCount > 1 ? $"{title} ({i})" : title,
                    Author = author,
                    PlatformId = platform.Id,
                    PlatformName = platform.DisplayName,
                    ThumbnailUrl = thumb,
                    MediaKind = MediaKind.Image,
                    DirectMediaUrl = full,
                    DirectMediaExtension = "jpg",
                    IsSelected = true
                });
                i++;
            }
        }

        if (embed.TryGetProperty("media", out var nested))
        {
            CollectBlueskyEmbedImages(nested, uri, platform, postKey, title, author, items);
        }
    }

    private async Task<MediaAnalysisResult?> TryExtractRedditAsync(Uri uri, PlatformDescriptor platform, CancellationToken cancellationToken)
    {
        // Direct i.redd.it image/gif links
        if (uri.Host.Equals("i.redd.it", StringComparison.OrdinalIgnoreCase))
        {
            var ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(ext)) ext = "jpg";
            var kind = ext == "gif" ? MediaKind.Gif : MediaKind.Image;
            var item = new MediaItemInfo
            {
                Id = Path.GetFileNameWithoutExtension(uri.AbsolutePath),
                SourceUrl = uri.AbsoluteUri,
                Title = Path.GetFileNameWithoutExtension(uri.AbsolutePath),
                Author = "Reddit",
                PlatformId = platform.Id,
                PlatformName = platform.DisplayName,
                ThumbnailUrl = uri.AbsoluteUri,
                MediaKind = kind,
                DirectMediaUrl = uri.AbsoluteUri,
                DirectMediaExtension = ext,
                IsSelected = true
            };
            return new MediaAnalysisResult
            {
                SourceUrl = uri.AbsoluteUri,
                Platform = platform,
                IsCollection = false,
                CollectionKind = kind,
                Title = item.Title,
                Author = "Reddit",
                ThumbnailUrl = item.ThumbnailUrl,
                Items = [item],
                ExtractorUsed = "Reddit Direct"
            };
        }

        var jsonUrl = uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + ".json?raw_json=1";
        using var doc = await FetchJsonAsync(jsonUrl, cancellationToken).ConfigureAwait(false);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return null;

        if (!doc.RootElement[0].TryGetProperty("data", out var listingData) ||
            !listingData.TryGetProperty("children", out var childrenEl) ||
            childrenEl.ValueKind != JsonValueKind.Array ||
            childrenEl.GetArrayLength() == 0 ||
            !childrenEl[0].TryGetProperty("data", out var postData))
        {
            return null;
        }

        var redditPostId = (postData.TryGetProperty("id", out var idEl) ? idEl.GetString() : null)
                           ?? MediaIdentityHelper.TryExtractMediaIdFromUri(uri, "reddit")
                           ?? MediaIdentityHelper.ComputeDeterministicId("reddit", uri.AbsoluteUri);
        var title = postData.TryGetProperty("title", out var t) ? t.GetString() ?? "Reddit Post" : "Reddit Post";
        var author = postData.TryGetProperty("author", out var a) ? "u/" + a.GetString() : "Reddit";
        var items = new List<MediaItemInfo>();

        // Gallery carousel
        if (postData.TryGetProperty("media_metadata", out var metaObj) && metaObj.ValueKind == JsonValueKind.Object)
        {
            var idx = 1;
            foreach (var prop in metaObj.EnumerateObject())
            {
                if (!prop.Value.TryGetProperty("s", out var s)) continue;
                var mediaUrl = s.TryGetProperty("u", out var u) ? u.GetString()
                    : s.TryGetProperty("gif", out var g) ? g.GetString()
                    : s.TryGetProperty("mp4", out var mp4) ? mp4.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(mediaUrl)) continue;

                var ext = mediaUrl.Contains(".gif", StringComparison.OrdinalIgnoreCase) ? "gif"
                    : mediaUrl.Contains(".png", StringComparison.OrdinalIgnoreCase) ? "png"
                    : mediaUrl.Contains(".mp4", StringComparison.OrdinalIgnoreCase) ? "mp4"
                    : "jpg";
                var kind = ext == "gif" ? MediaKind.Gif : ext == "mp4" ? MediaKind.Video : MediaKind.Image;

                items.Add(new MediaItemInfo
                {
                    Id = $"reddit_{redditPostId}_{idx}",
                    SourceUrl = uri.AbsoluteUri,
                    Title = $"{title} ({idx})",
                    Author = author,
                    PlatformId = platform.Id,
                    PlatformName = platform.DisplayName,
                    ThumbnailUrl = mediaUrl,
                    MediaKind = kind,
                    DirectMediaUrl = mediaUrl,
                    DirectMediaExtension = ext,
                    IsSelected = true
                });
                idx++;
            }
        }
        else if (postData.TryGetProperty("url_overridden_by_dest", out var destEl))
        {
            var dest = destEl.GetString();
            if (!string.IsNullOrWhiteSpace(dest) &&
                (dest.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                 dest.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                 dest.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                 dest.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ||
                 dest.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)))
            {
                var ext = Path.GetExtension(new Uri(dest).AbsolutePath).TrimStart('.').ToLowerInvariant();
                var kind = ext == "gif" ? MediaKind.Gif : MediaKind.Image;
                items.Add(new MediaItemInfo
                {
                    Id = $"reddit_{redditPostId}",
                    SourceUrl = uri.AbsoluteUri,
                    Title = title,
                    Author = author,
                    PlatformId = platform.Id,
                    PlatformName = platform.DisplayName,
                    ThumbnailUrl = dest,
                    MediaKind = kind,
                    DirectMediaUrl = dest,
                    DirectMediaExtension = ext,
                    IsSelected = true
                });
            }
        }

        if (items.Count == 0)
            return null;

        return new MediaAnalysisResult
        {
            SourceUrl = uri.AbsoluteUri,
            Platform = platform,
            IsCollection = items.Count > 1,
            CollectionKind = items.Count > 1 ? MediaKind.Carousel : items[0].MediaKind,
            Title = title,
            Author = author,
            ThumbnailUrl = items[0].ThumbnailUrl,
            Items = items,
            ExtractorUsed = "Reddit Public JSON"
        };
    }

    private async Task<MediaAnalysisResult?> TryExtractOpenGraphMediaAsync(Uri uri, PlatformDescriptor platform, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36");
        using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        // Guard against login-wall redirects (e.g. private Instagram/X posts redirecting to /accounts/login)
        var finalPath = resp.RequestMessage?.RequestUri?.AbsolutePath ?? string.Empty;
        if (finalPath.Contains("/accounts/login", StringComparison.OrdinalIgnoreCase) ||
            finalPath.Equals("/login", StringComparison.OrdinalIgnoreCase) ||
            finalPath.StartsWith("/i/flow/login", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var html = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in MetaTagRegex().Matches(html))
            meta.TryAdd(m.Groups["key"].Value, WebUtility.HtmlDecode(m.Groups["val"].Value));
        foreach (Match m in MetaTagReversedRegex().Matches(html))
            meta.TryAdd(m.Groups["key"].Value, WebUtility.HtmlDecode(m.Groups["val"].Value));

        var videoUrl = meta.GetValueOrDefault("og:video:secure_url") ?? meta.GetValueOrDefault("og:video");
        var imageUrl = meta.GetValueOrDefault("og:image:secure_url") ?? meta.GetValueOrDefault("og:image") ?? meta.GetValueOrDefault("twitter:image");
        var title = meta.GetValueOrDefault("og:title") ?? meta.GetValueOrDefault("twitter:title") ?? platform.DisplayName;

        // Reject generic login wall pages that expose only a site logo as og:image
        if (string.IsNullOrWhiteSpace(videoUrl) &&
            (title.StartsWith("Login", StringComparison.OrdinalIgnoreCase) ||
             title.StartsWith("Log in", StringComparison.OrdinalIgnoreCase) ||
             title.StartsWith("Entrar", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var directUrl = !string.IsNullOrWhiteSpace(videoUrl) ? videoUrl : imageUrl;
        if (string.IsNullOrWhiteSpace(directUrl) || !Uri.TryCreate(directUrl, UriKind.Absolute, out var mediaUri))
            return null;

        var isVideo = !string.IsNullOrWhiteSpace(videoUrl);
        var ext = isVideo ? "mp4" : Path.GetExtension(mediaUri.AbsolutePath).TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ext) || ext.Length > 5) ext = isVideo ? "mp4" : "jpg";
        var kind = isVideo ? MediaKind.Video : ext == "gif" ? MediaKind.Gif : MediaKind.Image;

        var item = new MediaItemInfo
        {
            Id = MediaIdentityHelper.ComputeDeterministicId("og", uri.AbsoluteUri),
            SourceUrl = uri.AbsoluteUri,
            Title = title.Trim(),
            Author = platform.DisplayName,
            PlatformId = platform.Id,
            PlatformName = platform.DisplayName,
            ThumbnailUrl = imageUrl ?? directUrl,
            MediaKind = kind,
            DirectMediaUrl = directUrl,
            DirectMediaExtension = ext,
            IsSelected = true
        };

        return new MediaAnalysisResult
        {
            SourceUrl = uri.AbsoluteUri,
            Platform = platform,
            IsCollection = false,
            CollectionKind = kind,
            Title = item.Title,
            Author = item.Author,
            ThumbnailUrl = item.ThumbnailUrl,
            Items = [item],
            ExtractorUsed = "Public OpenGraph"
        };
    }

    private async Task<JsonDocument?> FetchJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("down2u/2.0 (+https://github.com/heart2gabs/down2u)");
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
    }
}
