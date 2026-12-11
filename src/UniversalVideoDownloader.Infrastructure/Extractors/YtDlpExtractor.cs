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

    public async Task<MediaAnalysisResult?> ExtractAsync(
        Uri uri,
        PlatformDescriptor platform,
        CancellationToken cancellationToken = default)
    {
        var ytDlpPath = _dependencies.ResolveToolPath("yt-dlp.exe");
        if (!File.Exists(ytDlpPath))
        {
            throw new MediaExtractionException(
                DownloadErrorKind.OutdatedDependencies,
                "Error_MissingYtDlp",
                "yt-dlp executable was not found in tools directory.");
        }

        var result = await RunDumpJsonAsync(ytDlpPath, uri.AbsoluteUri, cancellationToken).ConfigureAwait(false);

        // Public Vimeo pages often prompt for web-client cookies in yt-dlp while the official
        // public player endpoint (player.vimeo.com/video/<id>) serves public embeddable videos directly.
        if ((result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput)) &&
            platform.Id == "vimeo" &&
            TryBuildVimeoPlayerUrl(uri, out var vimeoPlayerUrl))
        {
            _logger.Info("YtDlpExtractor", $"Retrying public Vimeo video via official player endpoint: {vimeoPlayerUrl}");
            var playerResult = await RunDumpJsonAsync(ytDlpPath, vimeoPlayerUrl, cancellationToken).ConfigureAwait(false);
            if (playerResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(playerResult.StandardOutput))
            {
                result = playerResult;
            }
        }

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            _logger.Warn("YtDlpExtractor", $"Extraction failed ({result.ExitCode}) for {uri.Host}: {result.StandardError}");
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
            return ParseRootElement(root, uri, platform);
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

    private Task<ProcessExecutionResult> RunDumpJsonAsync(string ytDlpPath, string targetUrl, CancellationToken cancellationToken)
    {
        var args = new List<string>
        {
            "--dump-single-json",
            "--no-warnings",
            "--flat-playlist",
            "--playlist-end", "100",
            "--no-check-formats",
            "--socket-timeout", "20",
            "--",
            targetUrl
        };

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

    private static MediaAnalysisResult ParseRootElement(JsonElement root, Uri originalUri, PlatformDescriptor platform)
    {
        var type = GetString(root, "_type") ?? "video";
        var extractorName = GetString(root, "extractor_key") ?? GetString(root, "extractor") ?? "yt-dlp";

        if ((type.Equals("playlist", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("multi_video", StringComparison.OrdinalIgnoreCase)) &&
            root.TryGetProperty("entries", out var entriesEl) &&
            entriesEl.ValueKind == JsonValueKind.Array)
        {
            var items = new List<MediaItemInfo>();
            var index = 1;
            foreach (var entry in entriesEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var item = ParseSingleItem(entry, originalUri, platform, index++);
                if (item is not null)
                    items.Add(item);
            }

            if (items.Count == 1 && items[0].Formats.Count > 0)
            {
                var single = items[0];
                return BuildResult(originalUri, platform, extractorName, false, single.MediaKind, single.Title, single.Author, single.ThumbnailUrl, items);
            }

            if (items.Count > 0)
            {
                var colTitle = GetString(root, "title") ?? items[0].Title;
                var colAuthor = GetString(root, "uploader") ?? GetString(root, "channel") ?? items[0].Author;
                var colThumb = PickThumbnail(root) ?? items[0].ThumbnailUrl;
                var colKind = type.Equals("multi_video", StringComparison.OrdinalIgnoreCase)
                    ? MediaKind.Carousel
                    : MediaKind.Playlist;

                return BuildResult(originalUri, platform, extractorName, true, colKind, colTitle, colAuthor, colThumb, items);
            }
        }

        var singleItem = ParseSingleItem(root, originalUri, platform, 1);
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
            [singleItem]);
    }

    private static MediaAnalysisResult BuildResult(
        Uri sourceUrl,
        PlatformDescriptor platform,
        string extractorName,
        bool isCollection,
        MediaKind kind,
        string title,
        string author,
        string? thumbnail,
        List<MediaItemInfo> items)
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
            AvailableResolutions = resolutions
        };
    }

    private static MediaItemInfo? ParseSingleItem(JsonElement el, Uri fallbackUri, PlatformDescriptor platform, int fallbackIndex)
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

        var title = GetString(el, "title") ?? GetString(el, "fulltitle") ?? $"Media #{fallbackIndex}";
        var author = GetString(el, "uploader")
                     ?? GetString(el, "channel")
                     ?? GetString(el, "creator")
                     ?? GetString(el, "artist")
                     ?? GetString(el, "uploader_id")
                     ?? string.Empty;

        var id = GetString(el, "id") ?? fallbackIndex.ToString(CultureInfo.InvariantCulture);
        var durationSec = GetDouble(el, "duration");
        TimeSpan? duration = durationSec is > 0 ? TimeSpan.FromSeconds(durationSec.Value) : null;
        var uploadDate = FormatUploadDate(GetString(el, "upload_date"));
        var thumb = PickThumbnail(el);

        var formats = ParseFormats(el, platform.Id);
        var audioTracks = FormatSelectionEngine.ExtractAudioTracks(formats);
        var subtitles = ParseSubtitles(el);
        var chapters = ParseChapters(el);

        var hasVideo = formats.Any(f => f.HasVideo);
        var hasAudio = formats.Any(f => f.HasAudio);
        var ext = GetString(el, "ext")?.ToLowerInvariant();
        var mediaKind = ext is "jpg" or "jpeg" or "png" or "webp" ? MediaKind.Image
            : ext == "gif" ? MediaKind.Gif
            : !hasVideo && hasAudio ? MediaKind.Audio
            : MediaKind.Video;

        var estSize = GetLong(el, "filesize") ?? GetLong(el, "filesize_approx");
        if (!estSize.HasValue && formats.Count > 0)
        {
            var topVideo = formats.Where(f => f.HasVideo).OrderByDescending(f => f.Height ?? 0).FirstOrDefault();
            var topAudio = formats.Where(f => f.IsAudioOnly).OrderByDescending(f => f.AudioBitrateKbps ?? 0).FirstOrDefault();
            if (topVideo?.FileSizeBytes.HasValue == true)
                estSize = topVideo.FileSizeBytes.Value + (topVideo.HasAudio ? 0 : topAudio?.FileSizeBytes ?? 0);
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
            IsWatermarkFreeAvailable = hasWatermarkFree,
            UploadDate = uploadDate,
            IsSelected = true
        };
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
                IsWatermarkFree = explicitNoWm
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
