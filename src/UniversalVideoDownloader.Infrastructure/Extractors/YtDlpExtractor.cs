using System.Globalization;
using System.Text.Json;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

public sealed class YtDlpExtractor : IMediaExtractor
{
    public const int DefaultMaxPlaylistItems = 100;
    public const int HardMaxPlaylistItemsCap = 1000;

    private readonly DependencyManager _dependencies;
    private readonly ProcessRunner _runner;
    private readonly IDiagnosticsLogger _logger;

    public string Name => "yt-dlp";
    public int Priority => 10;

    public YtDlpExtractor(DependencyManager dependencies, ProcessRunner runner, IDiagnosticsLogger logger)
    {
        _dependencies = dependencies;
        _runner = runner;
        _logger = logger;
    }

    public bool CanHandle(Uri uri, PlatformDescriptor platform)
    {
        // Threads/Kwai have dedicated public extractors; Pixiv/Flickr/DeviantArt are image gallery platforms handled by gallery-dl
        return platform.Id is not ("threads" or "kwai" or "pixiv" or "flickr" or "deviantart");
    }

    public Task<MediaAnalysisResult?> ExtractAsync(
        Uri uri,
        PlatformDescriptor platform,
        CancellationToken cancellationToken = default) =>
        ExtractAsync(uri, platform, MediaCategory.Auto, maxItems: null, requestContext: null, cancellationToken);

    public Task<MediaAnalysisResult?> ExtractAsync(
        Uri uri,
        PlatformDescriptor platform,
        MediaCategory hint,
        int? maxItems,
        string? refererUrl,
        CancellationToken cancellationToken = default) =>
        ExtractAsync(
            uri,
            platform,
            hint,
            maxItems,
            string.IsNullOrWhiteSpace(refererUrl) ? null : new MediaRequestContext { Referer = refererUrl },
            cancellationToken);

    public async Task<MediaAnalysisResult?> ExtractAsync(
        Uri uri,
        PlatformDescriptor platform,
        MediaCategory hint,
        int? maxItems,
        MediaRequestContext? requestContext,
        CancellationToken cancellationToken = default)
    {
        if (!_dependencies.TryResolveVerifiedTool("yt-dlp.exe", out var ytDlpPath))
        {
            throw new MediaExtractionException(
                DownloadErrorKind.OutdatedDependencies,
                "Error_MissingYtDlp",
                "Verified yt-dlp executable was not found in tools directory.");
        }

        MediaRequestContext? sanitizedContext = null;
        if (requestContext is not null)
        {
            var ctxCheck = MediaRequestContextValidator.Validate(requestContext);
            if (!ctxCheck.IsValid)
            {
                throw new MediaExtractionException(
                    DownloadErrorKind.InvalidUrl,
                    "Error_InvalidReferer",
                    $"Request context validation failed: {ctxCheck.ErrorReason}");
            }
            sanitizedContext = ctxCheck.SanitizedContext;
        }

        var validatedReferer = sanitizedContext?.Referer;
        var effectiveMaxItems = NormalizePlaylistMaxItems(maxItems);
        var result = await RunDumpJsonAsync(ytDlpPath, uri.AbsoluteUri, sanitizedContext, effectiveMaxItems, cancellationToken).ConfigureAwait(false);

        // Public Vimeo pages often prompt for web-client cookies in yt-dlp while the official
        // public player endpoint (player.vimeo.com/video/<id>) serves public embeddable videos directly.
        if ((result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput)) &&
            platform.Id == "vimeo" &&
            TryBuildVimeoPlayerUrl(uri, out var vimeoPlayerUrl))
        {
            _logger.Info("YtDlpExtractor", $"Retrying public Vimeo video via official player endpoint: {vimeoPlayerUrl}");
            var playerResult = await RunDumpJsonAsync(ytDlpPath, vimeoPlayerUrl, sanitizedContext, effectiveMaxItems, cancellationToken).ConfigureAwait(false);
            if (playerResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(playerResult.StandardOutput))
            {
                result = playerResult;
            }
        }

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            _logger.Warn("YtDlpExtractor", $"Extraction failed ({result.ExitCode}) for {uri.Host}: {result.StandardError}");
            if (HlsStreamHelper.ContainsDrmMarker(result.StandardError))
            {
                throw new MediaExtractionException(
                    DownloadErrorKind.PrivateOrProtected,
                    "Error_DrmProtected",
                    ErrorClassifier.SanitizeTechnicalDetails(result.StandardError));
            }
            var classified = ErrorClassifier.Classify(result.StandardError);
            throw new MediaExtractionException(classified);
        }

        try
        {
            var jsonLine = result.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault(l => l.StartsWith("{", StringComparison.Ordinal));

            if (string.IsNullOrWhiteSpace(jsonLine))
                return null;

            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            return ParseRootElement(root, uri, platform, validatedReferer, effectiveMaxItems, sanitizedContext);
        }
        catch (MediaExtractionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("YtDlpExtractor", "JSON parse failure", ex);
            throw new MediaExtractionException(ErrorClassifier.Classify(ex.Message, ex));
        }
    }

    public static int NormalizePlaylistMaxItems(int? maxItems) =>
        Math.Clamp(maxItems ?? DefaultMaxPlaylistItems, 1, HardMaxPlaylistItemsCap);

    public static IReadOnlyList<string> BuildDumpJsonArguments(
        string targetUrl,
        string? validatedReferer = null,
        int? maxItems = null,
        MediaRequestContext? requestContext = null)
    {
        var effectiveLimit = NormalizePlaylistMaxItems(maxItems);
        // Request one lookahead item (limit + 1) so truncated playlists without playlist_count are still detected (BUG-025)
        var playlistEnd = effectiveLimit + 1;

        var args = new List<string>
        {
            "--dump-single-json",
            "--no-warnings",
            "--flat-playlist",
            "--playlist-end", playlistEnd.ToString(CultureInfo.InvariantCulture),
            "--no-check-formats",
            "--socket-timeout", "20"
        };

        Downloads.YtDlpArgumentBuilder.AppendValidatedRequestContextArguments(args, requestContext, validatedReferer);

        args.Add("--");
        args.Add(targetUrl);
        return args;
    }

    private Task<ProcessExecutionResult> RunDumpJsonAsync(
        string ytDlpPath,
        string targetUrl,
        MediaRequestContext? requestContext,
        int effectiveMaxItems,
        CancellationToken cancellationToken)
    {
        var args = BuildDumpJsonArguments(targetUrl, requestContext?.Referer, effectiveMaxItems, requestContext);
        return _runner.RunBufferedAsync(
            ytDlpPath,
            args,
            timeout: TimeSpan.FromSeconds(60),
            cancellationToken: cancellationToken);
    }

    private static bool TryBuildVimeoPlayerUrl(Uri uri, out string playerUrl)
    {
        playerUrl = string.Empty;
        if (uri.Host.Equals("player.vimeo.com", StringComparison.OrdinalIgnoreCase))
            return false;

        var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var numericId = segs.FirstOrDefault(s => s.Length >= 5 && s.All(char.IsDigit));
        if (string.IsNullOrWhiteSpace(numericId))
            return false;

        playerUrl = $"https://player.vimeo.com/video/{numericId}";
        return true;
    }

    internal static MediaAnalysisResult ParseRootElement(
        JsonElement root,
        Uri originalUri,
        PlatformDescriptor platform,
        string? validatedReferer = null,
        int? maxItems = null,
        MediaRequestContext? requestContext = null)
    {
        var effectiveLimit = NormalizePlaylistMaxItems(maxItems);
        var type = GetString(root, "_type") ?? "video";
        var extractorName = GetString(root, "extractor_key") ?? GetString(root, "extractor") ?? "yt-dlp";
        var isHls = DetectHlsFromJsonOrUri(root, originalUri);

        if ((type.Equals("playlist", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("multi_video", StringComparison.OrdinalIgnoreCase)) &&
            root.TryGetProperty("entries", out var entriesEl) &&
            entriesEl.ValueKind == JsonValueKind.Array)
        {
            var colTitle = GetString(root, "title") ?? GetString(root, "album");
            var colAuthor = GetString(root, "uploader") ?? GetString(root, "channel") ?? GetString(root, "artist");
            var colAlbum = GetString(root, "album") ?? colTitle;
            var colThumb = PickThumbnail(root);
            var isAudioHost = IsAudioPlatformOrMusicHost(originalUri, platform);
            var declaredTotal = GetInt(root, "playlist_count");

            var rawItems = new List<MediaItemInfo>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var hasMoreItems = false;
            var index = 1;
            foreach (var entry in entriesEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var item = ParseSingleItem(entry, originalUri, platform, index++, isAudioHost, colAlbum, colAuthor, colThumb);
                if (item is null)
                    continue;

                var dedupeKey = !string.IsNullOrWhiteSpace(item.Id)
                    ? $"id:{item.Id}"
                    : $"url:{UrlValidator.CanonicalizeUrlKey(item.SourceUrl)}";
                if (!seenKeys.Add(dedupeKey))
                    continue;

                if (rawItems.Count >= effectiveLimit)
                {
                    hasMoreItems = true;
                    break;
                }

                rawItems.Add(item);
            }

            if (!hasMoreItems && declaredTotal is > 0 && declaredTotal.Value > rawItems.Count)
            {
                hasMoreItems = true;
            }

            if (rawItems.Count == 1 && !hasMoreItems && rawItems[0].Formats.Count > 0)
            {
                var single = rawItems[0];
                return BuildResult(originalUri, platform, extractorName, false, single.MediaKind, single.Title, single.Author, single.ThumbnailUrl, rawItems, isAlbum: false, isHlsStream: isHls || single.IsHlsStream, refererUrl: validatedReferer);
            }

            if (rawItems.Count > 0)
            {
                var finalColTitle = colTitle ?? rawItems[0].Title;
                var finalColAuthor = colAuthor ?? rawItems[0].Author;
                var finalColThumb = colThumb ?? rawItems[0].ThumbnailUrl;
                var isAlbum = DetectAlbumCollection(originalUri, platform, root, rawItems);
                var items = isAlbum
                    ? rawItems.Select((item, idx) => ApplyAlbumTrackMetadata(item, finalColTitle, idx + 1, rawItems.Count)).ToList()
                    : rawItems;

                var colKind = type.Equals("multi_video", StringComparison.OrdinalIgnoreCase)
                    ? MediaKind.Carousel
                    : MediaKind.Playlist;

                return BuildResult(
                    originalUri,
                    platform,
                    extractorName,
                    true,
                    colKind,
                    finalColTitle,
                    finalColAuthor,
                    finalColThumb,
                    items,
                    isAlbum: isAlbum,
                    isHlsStream: isHls,
                    refererUrl: validatedReferer,
                    hasMoreItems: hasMoreItems,
                    loadedItemLimit: effectiveLimit);
            }
        }

        var singleItem = ParseSingleItem(root, originalUri, platform, 1, IsAudioPlatformOrMusicHost(originalUri, platform), fallbackPageTitle: requestContext?.PageTitle);
        if (singleItem is null)
        {
            throw new MediaExtractionException(DownloadErrorKind.MediaUnavailable, "Error_MediaUnavailable", "No playable items returned by extractor.");
        }

        return BuildResult(
            originalUri,
            platform,
            extractorName,
            false,
            singleItem.MediaKind,
            singleItem.Title,
            singleItem.Author,
            singleItem.ThumbnailUrl,
            [singleItem],
            isAlbum: false,
            isHlsStream: isHls || singleItem.IsHlsStream,
            refererUrl: validatedReferer,
            requestContext: requestContext?.WithoutCookie());
    }

    private static bool DetectHlsFromJsonOrUri(JsonElement root, Uri originalUri)
    {
        if (HlsStreamHelper.IsHlsUrl(originalUri))
            return true;

        var protocol = GetString(root, "protocol") ?? string.Empty;
        if (protocol.Contains("m3u8", StringComparison.OrdinalIgnoreCase))
            return true;

        var manifestUrl = GetString(root, "manifest_url") ?? GetString(root, "url") ?? string.Empty;
        if (manifestUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            return true;

        if (root.TryGetProperty("formats", out var fmts) && fmts.ValueKind == JsonValueKind.Array)
        {
            var hasAny = false;
            var allHls = true;
            foreach (var f in fmts.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object) continue;
                var p = GetString(f, "protocol") ?? string.Empty;
                var u = GetString(f, "manifest_url") ?? GetString(f, "url") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(p) && string.IsNullOrWhiteSpace(u)) continue;
                hasAny = true;
                if (!p.Contains("m3u8", StringComparison.OrdinalIgnoreCase) &&
                    !u.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    allHls = false;
                    break;
                }
            }
            if (hasAny && allHls)
                return true;
        }

        return false;
    }

    private static bool IsAudioPlatformOrMusicHost(Uri uri, PlatformDescriptor platform) =>
        platform.Id is "soundcloud" or "bandcamp" or "mixcloud" ||
        uri.Host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase);

    private static bool DetectAlbumCollection(Uri uri, PlatformDescriptor platform, JsonElement root, List<MediaItemInfo> items)
    {
        if (items.Count < 2)
            return false;

        var path = uri.AbsolutePath.ToLowerInvariant();
        if (platform.Id == "bandcamp" && (path.Contains("/album/", StringComparison.Ordinal) || items.All(i => i.MediaKind == MediaKind.Audio)))
            return true;

        if (platform.Id == "soundcloud" && path.Contains("/sets/", StringComparison.Ordinal))
            return true;

        if (uri.Host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase) &&
            (path.Contains("/browse/", StringComparison.Ordinal) || items.All(i => i.MediaKind == MediaKind.Audio)))
            return true;

        if (!string.IsNullOrWhiteSpace(GetString(root, "album")))
            return true;

        return items.All(i => i.MediaKind == MediaKind.Audio) &&
               items.Any(i => !string.IsNullOrWhiteSpace(i.Album));
    }

    private static MediaItemInfo ApplyAlbumTrackMetadata(MediaItemInfo item, string albumTitle, int trackNum, int trackCount) => new()
    {
        Id = item.Id,
        SourceUrl = item.SourceUrl,
        Title = item.Title,
        Author = item.Author,
        PlatformId = item.PlatformId,
        PlatformName = item.PlatformName,
        Duration = item.Duration,
        ThumbnailUrl = item.ThumbnailUrl,
        MediaKind = MediaKind.Audio,
        Formats = item.Formats,
        AudioTracks = item.AudioTracks,
        Subtitles = item.Subtitles,
        Chapters = item.Chapters,
        DirectMediaUrl = item.DirectMediaUrl,
        DirectMediaExtension = item.DirectMediaExtension,
        EstimatedSizeBytes = item.EstimatedSizeBytes,
        FileSizeBytes = item.FileSizeBytes,
        Width = item.Width,
        Height = item.Height,
        Album = string.IsNullOrWhiteSpace(item.Album) ? albumTitle : item.Album,
        TrackNumber = item.TrackNumber ?? trackNum,
        TrackCount = item.TrackCount ?? trackCount,
        ReleaseYear = item.ReleaseYear,
        Genre = item.Genre,
        Description = item.Description,
        PreviewAudioUrl = item.PreviewAudioUrl,
        LyricsText = item.LyricsText,
        LyricsExtension = item.LyricsExtension,
        MimeType = item.MimeType,
        OriginalExtension = item.OriginalExtension,
        IsWatermarkFreeAvailable = item.IsWatermarkFreeAvailable,
        UploadDate = item.UploadDate,
        IsSelected = item.IsSelected
    };

    private static MediaAnalysisResult BuildResult(
        Uri sourceUrl,
        PlatformDescriptor platform,
        string extractorName,
        bool isCollection,
        MediaKind kind,
        string title,
        string author,
        string? thumbnail,
        List<MediaItemInfo> items,
        bool isAlbum = false,
        bool isHlsStream = false,
        string? refererUrl = null,
        bool hasMoreItems = false,
        int loadedItemLimit = 0,
        MediaRequestContext? requestContext = null)
    {
        var allFormats = items.SelectMany(i => i.Formats).ToList();
        var resolutions = allFormats
            .Where(f => f.HasVideo && f.Height.HasValue && f.Height.Value > 0)
            .Select(f => f.Height!.Value)
            .Distinct()
            .OrderByDescending(h => h)
            .Select(h => $"{h}p")
            .ToList();

        return new MediaAnalysisResult
        {
            SourceUrl = sourceUrl.AbsoluteUri,
            Platform = platform,
            IsCollection = isCollection,
            CollectionKind = kind,
            Title = string.IsNullOrWhiteSpace(title) ? platform.DisplayName : title,
            Author = author,
            ThumbnailUrl = thumbnail,
            Items = items,
            ExtractorUsed = $"yt-dlp ({extractorName})",
            SupportsWatermarkFreeStream = items.Any(i => i.IsWatermarkFreeAvailable),
            AvailableResolutions = resolutions,
            HasMoreItems = hasMoreItems,
            LoadedItemLimit = loadedItemLimit,
            IsAlbum = isAlbum,
            IsHlsStream = isHlsStream,
            RefererUrl = refererUrl ?? requestContext?.Referer,
            RequestContext = requestContext?.WithoutCookie()
        };
    }

    private static MediaItemInfo? ParseSingleItem(
        JsonElement el,
        Uri fallbackUri,
        PlatformDescriptor platform,
        int fallbackIndex,
        bool preferAudioKind = false,
        string? fallbackAlbum = null,
        string? fallbackAuthor = null,
        string? fallbackThumb = null,
        string? fallbackPageTitle = null)
    {
        var itemUrl = GetString(el, "webpage_url") ?? GetString(el, "url") ?? fallbackUri.AbsoluteUri;
        // Flat playlist entries on YouTube sometimes return bare video IDs as url
        if (!itemUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !itemUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (platform.Id == "youtube" && !string.IsNullOrWhiteSpace(itemUrl))
                itemUrl = $"https://www.youtube.com/watch?v={itemUrl}";
            else
                itemUrl = fallbackUri.AbsoluteUri;
        }

        var rawTitle = GetString(el, "track") ?? GetString(el, "title") ?? GetString(el, "fulltitle");
        var title = !string.IsNullOrWhiteSpace(fallbackPageTitle)
            ? MediaRequestContextValidator.ResolveReadableTitle(rawTitle, fallbackPageTitle, itemUrl)
            : (string.IsNullOrWhiteSpace(rawTitle) ? $"Media #{fallbackIndex}" : rawTitle);
        var author = GetString(el, "artist")
                     ?? GetString(el, "album_artist")
                     ?? GetString(el, "uploader")
                     ?? GetString(el, "channel")
                     ?? GetString(el, "creator")
                     ?? GetString(el, "uploader_id")
                     ?? fallbackAuthor
                     ?? string.Empty;

        var id = GetString(el, "id") ?? fallbackIndex.ToString(CultureInfo.InvariantCulture);
        var durationSec = GetDouble(el, "duration");
        TimeSpan? duration = durationSec is > 0 ? TimeSpan.FromSeconds(durationSec.Value) : null;
        var uploadDate = FormatUploadDate(GetString(el, "release_date") ?? GetString(el, "upload_date"));
        var releaseYear = GetInt(el, "release_year") ?? ParseYearFromDate(uploadDate);
        var album = GetString(el, "album") ?? fallbackAlbum;
        var trackNumber = GetInt(el, "track_number") ?? GetInt(el, "playlist_index");
        var genre = GetString(el, "genre") ?? GetFirstArrayString(el, "categories");
        var description = GetString(el, "description");
        var lyrics = GetString(el, "lyrics");
        var thumb = PickThumbnail(el) ?? fallbackThumb;

        var formats = ParseFormats(el, platform.Id);
        var audioTracks = FormatSelectionEngine.ExtractAudioTracks(formats);
        var subtitles = ParseSubtitles(el);
        var chapters = ParseChapters(el);

        var hasVideo = formats.Any(f => f.HasVideo);
        var hasAudio = formats.Any(f => f.HasAudio);
        var ext = GetString(el, "ext")?.ToLowerInvariant();
        var mediaKind = ext is "jpg" or "jpeg" or "png" or "webp" ? MediaKind.Image
            : ext == "gif" ? MediaKind.Gif
            : (!hasVideo && hasAudio) || (!hasVideo && preferAudioKind) ? MediaKind.Audio
            : MediaKind.Video;

        var previewAudioUrl = PickPlayablePreviewAudioUrl(formats, el);

        var estSize = GetLong(el, "filesize") ?? GetLong(el, "filesize_approx");
        if (!estSize.HasValue && formats.Count > 0)
        {
            var topVideo = formats.Where(f => f.HasVideo).OrderByDescending(f => f.Height ?? 0).FirstOrDefault();
            var topAudio = formats.Where(f => f.IsAudioOnly).OrderByDescending(f => f.AudioBitrateKbps ?? 0).FirstOrDefault();
            if (topVideo?.FileSizeBytes.HasValue == true)
                estSize = topVideo.FileSizeBytes.Value + (topVideo.HasAudio ? 0 : topAudio?.FileSizeBytes ?? 0);
            else if (topAudio?.FileSizeBytes.HasValue == true)
                estSize = topAudio.FileSizeBytes.Value;
        }

        var hasWatermarkFree = formats.Any(f => f.IsWatermarkFree);

        return new MediaItemInfo
        {
            Id = id,
            SourceUrl = itemUrl,
            Title = title,
            Author = author,
            PlatformId = platform.Id,
            PlatformName = platform.DisplayName,
            Duration = duration,
            ThumbnailUrl = thumb,
            MediaKind = mediaKind,
            Formats = formats,
            AudioTracks = audioTracks,
            Subtitles = subtitles,
            Chapters = chapters,
            EstimatedSizeBytes = estSize,
            Album = album,
            TrackNumber = trackNumber,
            ReleaseYear = releaseYear,
            Genre = genre,
            Description = description,
            PreviewAudioUrl = previewAudioUrl,
            LyricsText = string.IsNullOrWhiteSpace(lyrics) ? null : lyrics.Trim(),
            LyricsExtension = !string.IsNullOrWhiteSpace(lyrics)
                ? (lyrics.Contains("[00:", StringComparison.Ordinal) ? "lrc" : "txt")
                : null,
            IsWatermarkFreeAvailable = hasWatermarkFree,
            UploadDate = uploadDate,
            IsHlsStream = DetectHlsFromJsonOrUri(el, fallbackUri),
            IsSelected = true
        };
    }

    private static string? PickPlayablePreviewAudioUrl(List<MediaFormatOption> formats, JsonElement root)
    {
        // Prefer direct progressive HTTP(S) MP3 / M4A / AAC / WAV audio formats playable natively by WPF MediaPlayer
        var directAudio = formats
            .Where(f => f.IsAudioOnly &&
                        !string.IsNullOrWhiteSpace(f.DirectUrl) &&
                        IsDirectProgressiveAudioUrl(f.DirectUrl!, f.Extension))
            .OrderByDescending(f => f.Extension is "mp3" or "m4a" or "aac" or "wav")
            .ThenByDescending(f => f.AudioBitrateKbps ?? 0)
            .FirstOrDefault();

        if (directAudio?.DirectUrl is not null)
            return directAudio.DirectUrl;

        var rootUrl = GetString(root, "url");
        var rootExt = GetString(root, "ext");
        if (!string.IsNullOrWhiteSpace(rootUrl) && IsDirectProgressiveAudioUrl(rootUrl, rootExt))
            return rootUrl;

        return null;
    }

    private static bool IsDirectProgressiveAudioUrl(string url, string? ext)
    {
        var validation = UrlValidator.Validate(url);
        if (!validation.IsValid || validation.NormalizedUri is null)
            return false;

        var lower = url.ToLowerInvariant();
        if (lower.Contains(".m3u8", StringComparison.Ordinal) ||
            lower.Contains(".mpd", StringComparison.Ordinal) ||
            lower.Contains("/manifest", StringComparison.Ordinal))
        {
            return false;
        }

        var normalizedExt = ext?.Trim().TrimStart('.').ToLowerInvariant() ?? string.Empty;
        return normalizedExt is "mp3" or "m4a" or "aac" or "wav" or "wma" or "mp4";
    }

    private static int? ParseYearFromDate(string? formattedDate) =>
        formattedDate is { Length: >= 4 } && int.TryParse(formattedDate[..4], out var y) && y is >= 1900 and <= 2199
            ? y
            : null;

    private static string? GetFirstArrayString(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
        {
            var first = arr[0];
            if (first.ValueKind == JsonValueKind.String)
                return first.GetString();
        }
        return null;
    }

    private static List<MediaFormatOption> ParseFormats(JsonElement el, string platformId)
    {
        var list = new List<MediaFormatOption>();
        if (!el.TryGetProperty("formats", out var formatsEl) || formatsEl.ValueKind != JsonValueKind.Array)
            return list;

        var durationSec = GetDouble(el, "duration");
        var hasAnyWatermarked = false;
        var parsedRaw = new List<MediaFormatOption>();

        foreach (var f in formatsEl.EnumerateArray())
        {
            if (f.ValueKind != JsonValueKind.Object) continue;
            var formatId = GetString(f, "format_id") ?? string.Empty;
            var ext = GetString(f, "ext") ?? string.Empty;
            var vcodec = GetString(f, "vcodec") ?? string.Empty;
            var acodec = GetString(f, "acodec") ?? string.Empty;
            var audioExt = GetString(f, "audio_ext") ?? string.Empty;
            var note = GetString(f, "format_note") ?? string.Empty;
            var audioLang = FormatSelectionEngine.SanitizeLanguageCode(GetString(f, "language"));
            var langPref = GetInt(f, "language_preference");

            // Skip storyboard/mhtml preview sheets
            if (ext.Equals("mhtml", StringComparison.OrdinalIgnoreCase) ||
                note.Contains("storyboard", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(acodec) &&
                !string.IsNullOrWhiteSpace(audioExt) &&
                !audioExt.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                acodec = audioExt;
            }

            if (string.IsNullOrWhiteSpace(vcodec) && string.IsNullOrWhiteSpace(acodec))
            {
                // Some extractors leave codec empty for combined mp4 streams
                if (ext is "mp4" or "webm" or "mkv" or "mov")
                {
                    vcodec = "unknown";
                    acodec = "unknown";
                }
            }

            var isDubbed = note.Contains("dub", StringComparison.OrdinalIgnoreCase);
            var isOriginalAudio = !isDubbed && (
                note.Contains("original", StringComparison.OrdinalIgnoreCase) ||
                langPref is > 0);

            var filesize = GetLong(f, "filesize") ?? GetLong(f, "filesize_approx");
            var tbr = GetDouble(f, "tbr");
            var fmtHasVideo = !string.IsNullOrWhiteSpace(vcodec) && !vcodec.Equals("none", StringComparison.OrdinalIgnoreCase);
            var fmtHasAudio = !string.IsNullOrWhiteSpace(acodec) && !acodec.Equals("none", StringComparison.OrdinalIgnoreCase);
            var vbr = GetDouble(f, "vbr") ?? (fmtHasVideo ? tbr : null);
            var abr = GetDouble(f, "abr") ?? (!fmtHasVideo && fmtHasAudio ? tbr : null);

            if (!filesize.HasValue && durationSec is > 0 && tbr is > 0)
            {
                filesize = (long)(tbr.Value * 1000.0 / 8.0 * durationSec.Value);
            }

            var isWatermarked = note.Contains("watermark", StringComparison.OrdinalIgnoreCase) &&
                                !note.Contains("no watermark", StringComparison.OrdinalIgnoreCase) &&
                                !note.Contains("without watermark", StringComparison.OrdinalIgnoreCase);

            if (isWatermarked)
                hasAnyWatermarked = true;

            var explicitNoWm = note.Contains("no watermark", StringComparison.OrdinalIgnoreCase) ||
                               note.Contains("without watermark", StringComparison.OrdinalIgnoreCase) ||
                               (platformId == "tiktok" && !isWatermarked && formatId.Contains("play", StringComparison.OrdinalIgnoreCase));

            var fmtProtocol = GetString(f, "protocol") ?? string.Empty;
            var rawFmtUrl = GetString(f, "url");
            var safeDirectUrl = !string.IsNullOrWhiteSpace(rawFmtUrl) &&
                                !fmtProtocol.Contains("m3u8", StringComparison.OrdinalIgnoreCase) &&
                                !fmtProtocol.Contains("dash", StringComparison.OrdinalIgnoreCase) &&
                                UrlValidator.Validate(rawFmtUrl).IsValid
                ? rawFmtUrl
                : null;

            parsedRaw.Add(new MediaFormatOption
            {
                FormatId = formatId,
                Extension = ext,
                Width = GetInt(f, "width"),
                Height = GetInt(f, "height"),
                Fps = GetDouble(f, "fps"),
                VideoCodec = vcodec,
                AudioCodec = acodec,
                FileSizeBytes = filesize,
                VideoBitrateKbps = vbr,
                AudioBitrateKbps = abr,
                FormatNote = note,
                AudioLanguage = string.IsNullOrEmpty(audioLang) ? null : audioLang,
                IsOriginalAudio = isOriginalAudio,
                IsWatermarkFree = explicitNoWm,
                DirectUrl = safeDirectUrl
            });
        }

        // If platform offers both watermarked and non-watermarked public formats (e.g. TikTok), tag non-watermarked ones
        if (hasAnyWatermarked)
        {
            foreach (var fmt in parsedRaw)
            {
                var isWm = fmt.FormatNote.Contains("watermark", StringComparison.OrdinalIgnoreCase) &&
                           !fmt.FormatNote.Contains("no watermark", StringComparison.OrdinalIgnoreCase) &&
                           !fmt.FormatNote.Contains("without watermark", StringComparison.OrdinalIgnoreCase);
                list.Add(fmt with { IsWatermarkFree = !isWm && fmt.HasVideo });
            }
        }
        else
        {
            list.AddRange(parsedRaw);
        }

        return list;
    }

    private static List<SubtitleTrack> ParseSubtitles(JsonElement el)
    {
        var tracks = new List<SubtitleTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Collect(string propertyName, bool isAuto)
        {
            if (!el.TryGetProperty(propertyName, out var subObj) || subObj.ValueKind != JsonValueKind.Object)
                return;

            foreach (var prop in subObj.EnumerateObject())
            {
                var lang = prop.Name;
                if (lang.Equals("live_chat", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!seen.Add($"{lang}:{isAuto}"))
                    continue;

                var label = lang;
                if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
                {
                    var first = prop.Value[0];
                    label = GetString(first, "name") ?? lang;
                }

                tracks.Add(new SubtitleTrack(lang, label, isAuto));
            }
        }

        Collect("subtitles", isAuto: false);
        Collect("automatic_captions", isAuto: true);
        return tracks.Take(40).ToList();
    }

    private static List<MediaChapter> ParseChapters(JsonElement el)
    {
        var chapters = new List<MediaChapter>();
        if (!el.TryGetProperty("chapters", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return chapters;

        var index = 1;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var start = GetDouble(item, "start_time");
            var end = GetDouble(item, "end_time");
            if (!start.HasValue || !end.HasValue || start.Value < 0 || end.Value <= start.Value)
                continue;

            var title = GetString(item, "title")?.Trim();
            if (string.IsNullOrWhiteSpace(title))
                title = $"Chapter {index}";

            chapters.Add(new MediaChapter(title, start.Value, end.Value));
            index++;
        }

        return chapters.OrderBy(c => c.StartSeconds).Take(200).ToList();
    }

    private static string? PickThumbnail(JsonElement el)
    {
        var direct = GetString(el, "thumbnail");
        if (!string.IsNullOrWhiteSpace(direct))
            return direct;

        if (el.TryGetProperty("thumbnails", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            string? best = null;
            var bestScore = -1;
            foreach (var item in arr.EnumerateArray())
            {
                var url = GetString(item, "url");
                if (string.IsNullOrWhiteSpace(url)) continue;
                var w = GetInt(item, "width") ?? 0;
                var h = GetInt(item, "height") ?? 0;
                var score = w > 0 && h > 0 ? w * h : Math.Max(w, h);
                if (score >= bestScore)
                {
                    bestScore = score;
                    best = url;
                }
            }
            return best;
        }

        return null;
    }

    private static string? FormatUploadDate(string? raw)
    {
        if (raw is { Length: 8 } &&
            int.TryParse(raw[..4], out var y) &&
            int.TryParse(raw[4..6], out var m) &&
            int.TryParse(raw[6..8], out var d))
        {
            return $"{y:D4}-{m:D2}-{d:D2}";
        }
        return null;
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return (int)Math.Round(d);
        return null;
    }

    private static long? GetLong(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return (long)Math.Round(d);
        return null;
    }

    private static double? GetDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        return null;
    }
}
