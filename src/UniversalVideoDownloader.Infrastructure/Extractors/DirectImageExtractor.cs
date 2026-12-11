using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

/// <summary>
/// Priority 8 extractor for direct image and GIF links (.jpg, .png, .webp, .avif, .gif, .bmp, .tiff, .heic, etc.).
/// Validates Content-Type and Content-Length via a safe HTTP HEAD check without invoking yt-dlp.
/// </summary>
public sealed class DirectImageExtractor : IMediaExtractor
{
    private static readonly TimeSpan HeadTimeout = TimeSpan.FromSeconds(10);

    private static readonly HashSet<string> DirectImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".avif", ".gif", ".bmp", ".tiff", ".tif", ".heic", ".heif", ".ico"
    };

    private static readonly Dictionary<string, string> MimeToExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/jpeg"] = "jpg",
        ["image/jpg"] = "jpg",
        ["image/png"] = "png",
        ["image/webp"] = "webp",
        ["image/avif"] = "avif",
        ["image/gif"] = "gif",
        ["image/bmp"] = "bmp",
        ["image/x-ms-bmp"] = "bmp",
        ["image/tiff"] = "tiff",
        ["image/heic"] = "heic",
        ["image/heif"] = "heic",
        ["image/x-icon"] = "ico",
        ["image/vnd.microsoft.icon"] = "ico"
    };

    private static readonly HashSet<string> KnownDirectImageCdnHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "i.redd.it",
        "preview.redd.it",
        "pbs.twimg.com",
        "i.imgur.com",
        "i.pinimg.com",
        "cdn.bsky.app",
        "live.staticflickr.com",
        "i.pximg.net",
        "images.unsplash.com",
        "upload.wikimedia.org"
    };

    private readonly HttpClient _http;
    private readonly IDiagnosticsLogger _logger;

    public string Name => "DirectImage";
    public int Priority => 8;

    public DirectImageExtractor(HttpClient httpClient, IDiagnosticsLogger logger)
    {
        _http = httpClient;
        _logger = logger;
    }

    public bool CanHandle(Uri uri, PlatformDescriptor platform) =>
        HasDirectImageExtension(uri) || HasImageFormatQuery(uri) || IsKnownImageCdnHost(uri);

    public Task<MediaAnalysisResult?> ExtractAsync(
        Uri uri,
        PlatformDescriptor platform,
        CancellationToken cancellationToken = default) =>
        ExtractAsync(uri, platform, MediaCategory.Auto, maxItems: null, cancellationToken);

    public async Task<MediaAnalysisResult?> ExtractAsync(
        Uri uri,
        PlatformDescriptor platform,
        MediaCategory hint,
        int? maxItems = null,
        CancellationToken cancellationToken = default)
    {
        var extFromUrl = TryExtractExtensionFromUri(uri);
        var looksDirect = !string.IsNullOrEmpty(extFromUrl) || IsKnownImageCdnHost(uri);

        // Avoid extra HEAD calls on normal HTML video pages unless URL looks like a direct image or user explicitly asked for Image
        if (!looksDirect && hint != MediaCategory.Image)
            return null;

        string? contentType = null;
        long? contentLength = null;
        var headConfirmedImage = false;

        try
        {
            using var headCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headCts.CancelAfter(HeadTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Head, uri);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headCts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                contentType = resp.Content.Headers.ContentType?.MediaType;
                contentLength = resp.Content.Headers.ContentLength;

                if (!string.IsNullOrWhiteSpace(contentType))
                {
                    if (contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                        !contentType.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase))
                    {
                        headConfirmedImage = true;
                    }
                    else if (contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                             contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) ||
                             contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                             contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                    {
                        // Server explicitly returned an HTML page or non-image media; hand off to other extractors
                        return null;
                    }
                }
            }
            else if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone && looksDirect)
            {
                throw new MediaExtractionException(ErrorClassifier.Classify($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}"));
            }
            else if (resp.StatusCode is HttpStatusCode.Unauthorized && looksDirect)
            {
                throw new MediaExtractionException(ErrorClassifier.Classify("HTTP Error 401 Unauthorized"));
            }
            else if (!looksDirect)
            {
                return null;
            }
        }
        catch (MediaExtractionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or TimeoutException)
        {
            if (!looksDirect)
                return null;

            _logger.Warn("DirectImage", $"HEAD probe failed for {uri.Host}: {ex.Message}");
            if (string.IsNullOrEmpty(extFromUrl))
                return null;
        }
        catch (Exception ex)
        {
            _logger.Warn("DirectImage", $"Unexpected HEAD error for {uri.Host}: {ex.Message}");
            if (string.IsNullOrEmpty(extFromUrl))
                return null;
        }

        if (!headConfirmedImage && string.IsNullOrEmpty(extFromUrl))
            return null;

        var resolvedExt = ResolveExtension(contentType, extFromUrl);
        var mediaKind = string.Equals(resolvedExt, "gif", StringComparison.OrdinalIgnoreCase)
            ? MediaKind.Gif
            : MediaKind.Image;

        var title = ExtractTitleFromUri(uri, platform.DisplayName);
        var itemId = MediaIdentityHelper.ComputeDeterministicId("img", uri.AbsoluteUri);

        var item = new MediaItemInfo
        {
            Id = itemId,
            SourceUrl = uri.AbsoluteUri,
            Title = title,
            Author = platform.DisplayName,
            PlatformId = platform.Id,
            PlatformName = platform.DisplayName,
            ThumbnailUrl = uri.AbsoluteUri,
            MediaKind = mediaKind,
            DirectMediaUrl = uri.AbsoluteUri,
            DirectMediaExtension = resolvedExt,
            OriginalExtension = resolvedExt,
            MimeType = contentType ?? $"image/{(resolvedExt == "jpg" ? "jpeg" : resolvedExt)}",
            FileSizeBytes = contentLength,
            EstimatedSizeBytes = contentLength,
            IsSelected = true
        };

        return new MediaAnalysisResult
        {
            SourceUrl = uri.AbsoluteUri,
            Platform = platform,
            IsCollection = false,
            CollectionKind = mediaKind,
            Title = title,
            Author = platform.DisplayName,
            ThumbnailUrl = uri.AbsoluteUri,
            Items = [item],
            ExtractorUsed = "Direct Image"
        };
    }

    public static bool HasDirectImageExtension(Uri uri) =>
        !string.IsNullOrEmpty(TryExtractExtensionFromUri(uri));

    public static bool HasImageFormatQuery(Uri uri)
    {
        if (string.IsNullOrWhiteSpace(uri.Query))
            return false;

        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 &&
                kv[0].Equals("format", StringComparison.OrdinalIgnoreCase) &&
                DirectImageExtensions.Contains("." + kv[1].Trim().TrimStart('.')))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsKnownImageCdnHost(Uri uri) =>
        KnownDirectImageCdnHosts.Contains(uri.Host);

    public static string? TryExtractExtensionFromUri(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext) && DirectImageExtensions.Contains(ext))
                return NormalizeExt(ext);
        }

        if (!string.IsNullOrWhiteSpace(uri.Query))
        {
            var query = uri.Query.TrimStart('?');
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                if (kv.Length == 2 &&
                    kv[0].Equals("format", StringComparison.OrdinalIgnoreCase))
                {
                    var candidate = "." + kv[1].Trim().TrimStart('.');
                    if (DirectImageExtensions.Contains(candidate))
                        return NormalizeExt(candidate);
                }
            }
        }

        return null;
    }

    private static string ResolveExtension(string? contentType, string? urlExt)
    {
        if (!string.IsNullOrWhiteSpace(contentType) && MimeToExtension.TryGetValue(contentType.Trim(), out var mapped))
            return mapped;

        if (!string.IsNullOrWhiteSpace(urlExt))
            return urlExt;

        return "jpg";
    }

    private static string NormalizeExt(string ext)
    {
        var clean = ext.Trim().TrimStart('.').ToLowerInvariant();
        return clean switch
        {
            "jpeg" => "jpg",
            "tif" => "tiff",
            "heif" => "heic",
            _ => clean
        };
    }

    private static string ExtractTitleFromUri(Uri uri, string fallback)
    {
        var fileName = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length < 2)
            return $"{fallback} Image";

        return FilenameSanitizer.SanitizeSegment(fileName, $"{fallback} Image", 120);
    }
}
