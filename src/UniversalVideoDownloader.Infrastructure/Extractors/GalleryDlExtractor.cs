using System.Globalization;
using System.Text.Json;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

/// <summary>
/// Priority 15 extractor powered by optional external gallery-dl.exe (--dump-json).
/// Prioritized ahead of yt-dlp when user intent is MediaCategory.Image or on image-gallery platforms
/// (Pixiv, Flickr, DeviantArt, Pinterest, Instagram, X, Reddit, Tumblr, Bluesky, Threads).
/// Runs strictly isolated via ProcessRunner (--ignore-config + SSRF DNS pre-validation + WindowsJobObject).
/// </summary>
public sealed class GalleryDlExtractor : IMediaExtractor
{
    public const int DefaultMaxItems = 40;
    public const int HardMaxItemsCap = 300;
    private static readonly TimeSpan AnalysisTimeout = TimeSpan.FromSeconds(60);

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "webm", "mov", "m4v", "mkv", "avi", "ts", "flv"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "m4a", "aac", "wav", "flac", "ogg", "opus"
    };

    private readonly DependencyManager _dependencies;
    private readonly ProcessRunner _runner;
    private readonly IDiagnosticsLogger _logger;

    public string Name => "gallery-dl";
    public int Priority => 15;

    public GalleryDlExtractor(DependencyManager dependencies, ProcessRunner runner, IDiagnosticsLogger logger)
    {
        _dependencies = dependencies;
        _runner = runner;
        _logger = logger;
    }

    public bool CanHandle(Uri uri, PlatformDescriptor platform) =>
        platform.SupportsImageGalleries || platform.Id == "generic";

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
        if (!_dependencies.TryResolveVerifiedTool("gallery-dl.exe", out var galleryDlPath))
        {
            return null;
        }

        var effectiveLimit = Math.Clamp(maxItems ?? DefaultMaxItems, 1, HardMaxItemsCap);
        var args = new List<string>
        {
            "--ignore-config",
            "--no-download",
            "--dump-json",
            "--range", $"1-{effectiveLimit + 1}",
            "--",
            uri.AbsoluteUri
        };

        var result = await _runner.RunBufferedAsync(
            galleryDlPath,
            args,
            timeout: AnalysisTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0 && string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            _logger.Warn("GalleryDlExtractor", $"Extraction failed ({result.ExitCode}) for {uri.Host}: {result.StandardError}");
            var classified = ErrorClassifier.Classify(result.StandardError);
            throw new MediaExtractionException(classified);
        }

        if (string.IsNullOrWhiteSpace(result.StandardOutput))
            return null;

        try
        {
            return ParseDumpJson(result.StandardOutput, uri, platform, effectiveLimit);
        }
        catch (Exception ex)
        {
            _logger.Error("GalleryDlExtractor", "JSON parse failure", ex);
            throw new MediaExtractionException(ErrorClassifier.Classify(ex.Message, ex));
        }
    }

    /// <summary>
    /// Parses `gallery-dl --dump-json` output (supports both JSON array of [code, ...] tuples
    /// and line-delimited JSON tuples). Pure and fully testable offline.
    /// </summary>
    public static MediaAnalysisResult? ParseDumpJson(
        string rawOutput,
        Uri sourceUri,
        PlatformDescriptor platform,
        int requestedLimit = DefaultMaxItems)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
            return null;

        var tuples = ParseTuples(rawOutput);
        if (tuples.Count == 0)
            return null;

        string? collectionTitle = null;
        string? collectionAuthor = null;
        string? collectionAlbum = null;

        var extractedItems = new List<MediaItemInfo>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tuple in tuples)
        {
            if (tuple.Code == 2 && tuple.Metadata.HasValue)
            {
                var meta = tuple.Metadata.Value;
                collectionAuthor ??= ExtractAuthor(meta);
                collectionAlbum ??= ExtractAlbum(meta);
                collectionTitle ??= ExtractTitle(meta);
                continue;
            }

            if (tuple.Code is not (3 or 6) || string.IsNullOrWhiteSpace(tuple.Url))
                continue;

            var urlCheck = UrlValidator.Validate(tuple.Url);
            if (!urlCheck.IsValid || urlCheck.NormalizedUri is null)
                continue;

            var directUrl = urlCheck.NormalizedUri.AbsoluteUri;
            if (!seenUrls.Add(directUrl))
                continue;

            var metaObj = tuple.Metadata;
            var author = (metaObj.HasValue ? ExtractAuthor(metaObj.Value) : null) ?? collectionAuthor ?? platform.DisplayName;
            var album = (metaObj.HasValue ? ExtractAlbum(metaObj.Value) : null) ?? collectionAlbum;
            var rawTitle = metaObj.HasValue ? ExtractTitle(metaObj.Value) : null;
            var ext = ResolveItemExtension(metaObj, urlCheck.NormalizedUri);
            var mediaKind = ClassifyMediaKind(ext);
            var rawWidth = metaObj.HasValue ? ExtractInt(metaObj.Value, "width", "w", "image_width") : null;
            var rawHeight = metaObj.HasValue ? ExtractInt(metaObj.Value, "height", "h", "image_height") : null;
            var (width, height) = ResolveEffectiveGalleryDimensions(metaObj, urlCheck.NormalizedUri, platform.Id, rawWidth, rawHeight);
            var fileSize = metaObj.HasValue ? ExtractLong(metaObj.Value, "filesize", "file_size", "size", "bytes") : null;
            var uploadDate = metaObj.HasValue ? ExtractDate(metaObj.Value) : null;
            var itemId = (metaObj.HasValue ? ExtractId(metaObj.Value) : null)
                         ?? MediaIdentityHelper.ComputeDeterministicId(platform.Id, directUrl);
            var thumbUrl = (metaObj.HasValue ? ExtractThumbnailUrl(metaObj.Value) : null)
                           ?? (mediaKind is MediaKind.Image or MediaKind.Gif ? directUrl : null);

            var index = extractedItems.Count + 1;
            var itemTitle = !string.IsNullOrWhiteSpace(rawTitle)
                ? rawTitle
                : !string.IsNullOrWhiteSpace(album)
                    ? $"{album} ({index})"
                    : $"{author} #{index}";

            collectionAuthor ??= author;
            collectionAlbum ??= album;
            collectionTitle ??= rawTitle ?? album;

            extractedItems.Add(new MediaItemInfo
            {
                Id = itemId,
                SourceUrl = sourceUri.AbsoluteUri,
                Title = itemTitle,
                Author = author,
                PlatformId = platform.Id,
                PlatformName = platform.DisplayName,
                ThumbnailUrl = thumbUrl,
                MediaKind = mediaKind,
                DirectMediaUrl = directUrl,
                DirectMediaExtension = ext,
                OriginalExtension = ext,
                MimeType = InferMimeType(ext),
                Width = width,
                Height = height,
                Album = album,
                FileSizeBytes = fileSize,
                EstimatedSizeBytes = fileSize,
                UploadDate = uploadDate,
                IsSelected = true
            });
        }

        if (extractedItems.Count == 0)
            return null;

        var hasMore = extractedItems.Count > requestedLimit;
        if (hasMore)
            extractedItems = extractedItems.Take(requestedLimit).ToList();

        // Disambiguate duplicate titles inside collections
        if (extractedItems.Count > 1)
        {
            var titleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in extractedItems)
            {
                titleCounts[it.Title] = titleCounts.GetValueOrDefault(it.Title) + 1;
            }

            if (titleCounts.Values.Any(c => c > 1))
            {
                var running = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < extractedItems.Count; i++)
                {
                    var it = extractedItems[i];
                    if (titleCounts[it.Title] > 1)
                    {
                        var seq = running.GetValueOrDefault(it.Title) + 1;
                        running[it.Title] = seq;
                        extractedItems[i] = new MediaItemInfo
                        {
                            Id = $"{it.Id}_{seq}",
                            SourceUrl = it.SourceUrl,
                            Title = $"{it.Title} ({seq})",
                            Author = it.Author,
                            PlatformId = it.PlatformId,
                            PlatformName = it.PlatformName,
                            ThumbnailUrl = it.ThumbnailUrl,
                            MediaKind = it.MediaKind,
                            DirectMediaUrl = it.DirectMediaUrl,
                            DirectMediaExtension = it.DirectMediaExtension,
                            OriginalExtension = it.OriginalExtension,
                            MimeType = it.MimeType,
                            Width = it.Width,
                            Height = it.Height,
                            Album = it.Album,
                            FileSizeBytes = it.FileSizeBytes,
                            EstimatedSizeBytes = it.EstimatedSizeBytes,
                            UploadDate = it.UploadDate,
                            IsSelected = true
                        };
                    }
                }
            }
        }

        var first = extractedItems[0];
        var finalTitle = !string.IsNullOrWhiteSpace(collectionTitle)
            ? collectionTitle
            : !string.IsNullOrWhiteSpace(collectionAlbum)
                ? collectionAlbum
                : first.Title;

        var finalAuthor = !string.IsNullOrWhiteSpace(collectionAuthor)
            ? collectionAuthor
            : first.Author;

        var availableResolutions = new List<string>();
        var maxDimItem = extractedItems
            .Where(i => i.Width is > 0 && i.Height is > 0)
            .OrderByDescending(i => (long)i.Width!.Value * i.Height!.Value)
            .FirstOrDefault();
        if (maxDimItem is not null)
        {
            availableResolutions.Add($"{maxDimItem.Width}×{maxDimItem.Height}");
        }

        return new MediaAnalysisResult
        {
            SourceUrl = sourceUri.AbsoluteUri,
            Platform = platform,
            IsCollection = extractedItems.Count > 1,
            CollectionKind = extractedItems.Count > 1 ? MediaKind.Carousel : first.MediaKind,
            Title = finalTitle,
            Author = finalAuthor,
            ThumbnailUrl = first.ThumbnailUrl,
            Items = extractedItems,
            ExtractorUsed = "gallery-dl",
            AvailableResolutions = availableResolutions,
            HasMoreItems = hasMore,
            LoadedItemLimit = requestedLimit
        };
    }

    /// <summary>
    /// Reconciles declared gallery metadata dimensions against derivative URL constraints (such as Flickr
    /// non-original size suffixes <c>_b</c>, <c>_c</c>, <c>_z</c>, <c>_h</c>, <c>_k</c>) so analysis never
    /// advertises an unavailable original resolution for a smaller derivative asset (BUG-017).
    /// </summary>
    internal static (int? Width, int? Height) ResolveEffectiveGalleryDimensions(
        JsonElement? metaObj,
        Uri directUri,
        string platformId,
        int? declaredWidth,
        int? declaredHeight)
    {
        var w = declaredWidth;
        var h = declaredHeight;

        if (metaObj.HasValue)
        {
            // Prefer explicit derivative/variant dimensions if gallery-dl exposed them
            var variantW = ExtractInt(metaObj.Value, "size_width", "media_width");
            var variantH = ExtractInt(metaObj.Value, "size_height", "media_height");
            if (variantW is > 0 && variantH is > 0)
            {
                w = variantW;
                h = variantH;
            }
        }

        if (w is > 0 && h is > 0 &&
            (platformId.Equals("flickr", StringComparison.OrdinalIgnoreCase) ||
             directUri.Host.EndsWith("staticflickr.com", StringComparison.OrdinalIgnoreCase)))
        {
            var maxEdgeCap = TryResolveFlickrDerivativeMaxEdge(directUri, metaObj);
            if (maxEdgeCap is > 0)
            {
                var longest = Math.Max(w.Value, h.Value);
                if (longest > maxEdgeCap.Value)
                {
                    var scale = maxEdgeCap.Value / (double)longest;
                    w = Math.Max(1, (int)Math.Round(w.Value * scale));
                    h = Math.Max(1, (int)Math.Round(h.Value * scale));
                }
            }
        }

        return (w, h);
    }

    private static int? TryResolveFlickrDerivativeMaxEdge(Uri directUri, JsonElement? metaObj)
    {
        var fileName = Path.GetFileNameWithoutExtension(directUri.AbsolutePath);
        var suffix = string.Empty;
        var underscoreIdx = fileName.LastIndexOf('_');
        if (underscoreIdx > 0 && underscoreIdx + 1 < fileName.Length)
        {
            suffix = fileName[(underscoreIdx + 1)..].ToLowerInvariant();
        }

        if (string.IsNullOrEmpty(suffix) && metaObj.HasValue)
        {
            var label = GetFirstString(metaObj.Value, "label", "size");
            if (!string.IsNullOrWhiteSpace(label))
            {
                suffix = label.Trim().ToLowerInvariant() switch
                {
                    "large" or "large 1024" => "b",
                    "medium 800" => "c",
                    "medium 640" => "z",
                    "large 1600" => "h",
                    "large 2048" => "k",
                    "original" => "o",
                    _ => string.Empty
                };
            }
        }

        return suffix switch
        {
            "s" => 75,
            "t" => 100,
            "q" => 150,
            "m" => 240,
            "n" => 320,
            "w" => 400,
            "z" => 640,
            "c" => 800,
            "b" => 1024,
            "h" => 1600,
            "k" => 2048,
            "3k" => 3072,
            "4k" => 4096,
            "5k" => 5120,
            "6k" => 6144,
            "o" => null, // Original size
            _ => null
        };
    }

    private sealed record DumpTuple(int Code, string? Url, JsonElement? Metadata);

    private static List<DumpTuple> ParseTuples(string rawOutput)
    {
        var results = new List<DumpTuple>();
        var trimmed = rawOutput.Trim();

        // Case 1: Standard gallery-dl --dump-json emits a single JSON array of tuples
        if (trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    // Could be array of tuples [[2, {...}], [3, "url", {...}]] OR a single tuple [3, "url", {...}]
                    if (doc.RootElement.GetArrayLength() > 0 && doc.RootElement[0].ValueKind == JsonValueKind.Number)
                    {
                        TryAddTuple(doc.RootElement, results);
                    }
                    else
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            if (el.ValueKind == JsonValueKind.Array)
                                TryAddTuple(el, results);
                        }
                    }

                    if (results.Count > 0)
                        return results;
                }
            }
            catch (JsonException)
            {
                // Fall through to NDJSON parser
            }
        }

        // Case 2: Line-delimited JSON tuples (e.g. --dump-json streamed line by line)
        foreach (var rawLine in rawOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!rawLine.StartsWith('[') && !rawLine.StartsWith('{'))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(rawLine);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    TryAddTuple(doc.RootElement, results);
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON warning lines
            }
        }

        return results;
    }

    private static void TryAddTuple(JsonElement arr, List<DumpTuple> output)
    {
        if (arr.GetArrayLength() < 2 || !arr[0].TryGetInt32(out var code))
            return;

        if (code == 2 && arr[1].ValueKind == JsonValueKind.Object)
        {
            output.Add(new DumpTuple(2, null, arr[1].Clone()));
        }
        else if (code is 3 or 6 && arr.GetArrayLength() >= 2 && arr[1].ValueKind == JsonValueKind.String)
        {
            var url = arr[1].GetString();
            JsonElement? meta = arr.GetArrayLength() >= 3 && arr[2].ValueKind == JsonValueKind.Object
                ? arr[2].Clone()
                : null;
            output.Add(new DumpTuple(code, url, meta));
        }
    }

    private static string? ExtractAuthor(JsonElement meta)
    {
        var direct = GetFirstString(meta, "author", "username", "uploader", "artist", "nick", "blog_name", "screen_name", "creator");
        if (!string.IsNullOrWhiteSpace(direct))
            return direct;

        foreach (var nestedKey in new[] { "user", "author", "account", "owner", "artist" })
        {
            if (meta.TryGetProperty(nestedKey, out var obj) && obj.ValueKind == JsonValueKind.Object)
            {
                var nested = GetFirstString(obj, "name", "nick", "username", "display_name", "handle", "account");
                if (!string.IsNullOrWhiteSpace(nested))
                    return nested;
            }
        }

        return null;
    }

    private static string? ExtractAlbum(JsonElement meta)
    {
        var direct = GetFirstString(meta, "album", "gallery", "board_name", "set_title", "collection", "folder", "series", "subreddit");
        if (!string.IsNullOrWhiteSpace(direct))
            return direct;

        if (meta.TryGetProperty("board", out var board) && board.ValueKind == JsonValueKind.Object)
        {
            var bName = GetFirstString(board, "name", "title");
            if (!string.IsNullOrWhiteSpace(bName))
                return bName;
        }

        if (meta.TryGetProperty("album", out var albumObj) && albumObj.ValueKind == JsonValueKind.Object)
        {
            var aName = GetFirstString(albumObj, "title", "name");
            if (!string.IsNullOrWhiteSpace(aName))
                return aName;
        }

        return null;
    }

    private static string? ExtractTitle(JsonElement meta)
    {
        var title = GetFirstString(meta, "title", "caption", "description", "content", "filename");
        if (string.IsNullOrWhiteSpace(title))
            return null;

        var singleLine = title.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length > 120 ? singleLine[..120].TrimEnd() + "..." : singleLine;
    }

    private static string? ExtractId(JsonElement meta)
    {
        foreach (var key in new[] { "id", "illust_id", "post_id", "tweet_id", "media_id", "deviationid", "photo_id", "pin_id", "num" })
        {
            if (!meta.TryGetProperty(key, out var el))
                continue;

            var s = el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.GetRawText(),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(s))
                return s.Trim();
        }
        return null;
    }

    private static string? ExtractDate(JsonElement meta)
    {
        foreach (var key in new[] { "date", "created_at", "published", "upload_date", "datetaken" })
        {
            if (!meta.TryGetProperty(key, out var el))
                continue;

            if (el.ValueKind == JsonValueKind.String)
            {
                var raw = el.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(raw)) continue;

                if (raw.StartsWith("dt:", StringComparison.OrdinalIgnoreCase))
                    raw = raw[3..].Trim();

                if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
                    return dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                if (raw.Length >= 10 && raw[4] == '-' && raw[7] == '-')
                    return raw[..10];
            }
            else if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var unix) && unix > 0)
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                catch
                {
                    // Ignore out-of-range timestamps
                }
            }
        }
        return null;
    }

    private static string? ExtractThumbnailUrl(JsonElement meta)
    {
        var raw = GetFirstString(meta, "preview", "thumbnail", "thumb", "sample_url", "preview_url", "thumbnail_url", "small_url");
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var check = UrlValidator.Validate(raw);
        return check.IsValid ? check.NormalizedUri?.AbsoluteUri : null;
    }

    private static string ResolveItemExtension(JsonElement? meta, Uri directUri)
    {
        if (meta.HasValue)
        {
            var ext = GetFirstString(meta.Value, "extension", "ext");
            if (!string.IsNullOrWhiteSpace(ext))
                return NormalizeExt(ext);
        }

        var pathExt = Path.GetExtension(directUri.AbsolutePath);
        if (!string.IsNullOrWhiteSpace(pathExt))
            return NormalizeExt(pathExt);

        var fromQuery = DirectImageExtractor.TryExtractExtensionFromUri(directUri);
        if (!string.IsNullOrWhiteSpace(fromQuery))
            return fromQuery;

        return "jpg";
    }

    private static string NormalizeExt(string raw)
    {
        var clean = FilenameSanitizer.SanitizeExtension(raw, "jpg");
        return clean switch
        {
            "jpeg" => "jpg",
            "tif" => "tiff",
            "heif" => "heic",
            _ => clean
        };
    }

    private static MediaKind ClassifyMediaKind(string ext)
    {
        if (VideoExtensions.Contains(ext)) return MediaKind.Video;
        if (AudioExtensions.Contains(ext)) return MediaKind.Audio;
        if (string.Equals(ext, "gif", StringComparison.OrdinalIgnoreCase)) return MediaKind.Gif;
        return MediaKind.Image;
    }

    private static string InferMimeType(string ext) => ext.ToLowerInvariant() switch
    {
        "jpg" => "image/jpeg",
        "png" => "image/png",
        "webp" => "image/webp",
        "avif" => "image/avif",
        "heic" => "image/heic",
        "gif" => "image/gif",
        "bmp" => "image/bmp",
        "tiff" => "image/tiff",
        "ico" => "image/x-icon",
        "mp4" => "video/mp4",
        "webm" => "video/webm",
        "mov" => "video/quicktime",
        _ => "application/octet-stream"
    };

    private static string? GetFirstString(JsonElement obj, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (obj.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var val = el.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val))
                    return val;
            }
        }
        return null;
    }

    private static int? ExtractInt(JsonElement obj, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (!obj.TryGetProperty(k, out var el)) continue;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n) && n > 0)
                return n;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                return parsed;
        }
        return null;
    }

    private static long? ExtractLong(JsonElement obj, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (!obj.TryGetProperty(k, out var el)) continue;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var n) && n > 0)
                return n;
            if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                return parsed;
        }
        return null;
    }
}
