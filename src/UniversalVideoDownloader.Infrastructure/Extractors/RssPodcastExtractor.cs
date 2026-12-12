using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

/// <summary>
/// Priority 8 extractor for RSS 2.0 and Atom 1.0 podcast feeds.
/// Uses a hardened XML reader (DtdProcessing.Prohibit, XmlResolver=null, strict document size limits)
/// over the SSRF-protected HttpClient, validating every enclosure and artwork URL before exposure.
/// </summary>
public sealed partial class RssPodcastExtractor : IMediaExtractor
{
    private const long MaxFeedBytes = 10L * 1024 * 1024; // 10 MB hard cap
    private const int MaxEpisodesParsed = 250;
    private static readonly TimeSpan HeadTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(25);

    private static readonly XNamespace ItunesNs = "http://www.itunes.com/dtds/podcast-1.0.dtd";
    private static readonly XNamespace MediaNs = "http://search.yahoo.com/mrss/";
    private static readonly XNamespace AtomNs = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace DublinCoreNs = "http://purl.org/dc/elements/1.1/";

    private static readonly HashSet<string> FeedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".rss", ".xml", ".atom"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".wav", ".flac", ".aiff", ".aif", ".wma"
    };

    private static readonly Dictionary<string, string> AudioMimeToExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio/mpeg"] = "mp3",
        ["audio/mp3"] = "mp3",
        ["audio/mp4"] = "m4a",
        ["audio/x-m4a"] = "m4a",
        ["audio/m4a"] = "m4a",
        ["audio/aac"] = "aac",
        ["audio/aacp"] = "aac",
        ["audio/ogg"] = "ogg",
        ["audio/vorbis"] = "ogg",
        ["audio/opus"] = "opus",
        ["audio/wav"] = "wav",
        ["audio/x-wav"] = "wav",
        ["audio/wave"] = "wav",
        ["audio/flac"] = "flac",
        ["audio/x-flac"] = "flac",
        ["audio/aiff"] = "aiff",
        ["audio/x-aiff"] = "aiff",
        ["audio/x-ms-wma"] = "wma"
    };

    private static readonly string[] KnownPodcastFeedHostPrefixes =
    [
        "feeds.",
        "rss.",
        "feed."
    ];

    private static readonly HashSet<string> KnownPodcastHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "anchor.fm",
        "feeds.simplecast.com",
        "feeds.megaphone.fm",
        "feeds.npr.org",
        "feeds.transistor.fm",
        "feeds.buzzsprout.com",
        "feeds.libsyn.com",
        "feeds.acast.com",
        "feeds.fireside.fm",
        "feeds.captivate.fm",
        "feeds.soundcloud.com",
        "feeds.redcircle.com",
        "feeds.podbean.com",
        "omnycontent.com"
    };

    public static readonly PlatformDescriptor RssPlatformDescriptor = new(
        "rss",
        "Podcast RSS",
        [],
        PlatformSupportLevel.PublicExtractor,
        "RssPodcastExtractor",
        SupportsPlaylists: true,
        CompatibilityNote: "Direct RSS 2.0 & Atom 1.0 podcast feeds with enclosure metadata, episode selection, and local subscription tracking.");

    private readonly HttpClient _http;
    private readonly IDiagnosticsLogger _logger;

    public string Name => "RssPodcast";
    public int Priority => 8;

    public RssPodcastExtractor(HttpClient httpClient, IDiagnosticsLogger logger)
    {
        _http = httpClient;
        _logger = logger;
    }

    public bool CanHandle(Uri uri, PlatformDescriptor platform)
    {
        if (LooksLikeFeedUrl(uri))
            return true;

        // Allow probing generic (unknown) hosts via HEAD Content-Type without slowing down known video/image platforms
        return string.Equals(platform.Id, "generic", StringComparison.OrdinalIgnoreCase);
    }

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
        var looksLikeFeed = LooksLikeFeedUrl(uri);

        // If the URL doesn't obviously look like a feed, check Content-Type via lightweight HEAD first
        if (!looksLikeFeed)
        {
            var confirmedFeed = await ProbeFeedContentTypeAsync(uri, cancellationToken).ConfigureAwait(false);
            if (!confirmedFeed)
                return null;
        }

        string xmlText;
        try
        {
            xmlText = await FetchFeedXmlAsync(uri, cancellationToken).ConfigureAwait(false);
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
            if (!looksLikeFeed)
                return null;

            _logger.Warn("RssPodcast", $"Failed fetching RSS feed {uri.Host}: {ex.Message}");
            throw new MediaExtractionException(ErrorClassifier.Classify(ex.Message, ex));
        }
        catch (Exception ex)
        {
            _logger.Warn("RssPodcast", $"Unexpected error fetching RSS feed {uri.Host}: {ex.Message}");
            if (!looksLikeFeed)
                return null;
            throw new MediaExtractionException(ErrorClassifier.Classify(ex.Message, ex));
        }

        if (string.IsNullOrWhiteSpace(xmlText))
            return null;

        // Fast reject HTML pages returned from generic URLs
        var trimmedStart = xmlText.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmedStart.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
            trimmedStart.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var limit = maxItems is > 0 ? Math.Min(maxItems.Value, MaxEpisodesParsed) : MaxEpisodesParsed;
            var parsed = ParseFeedXml(xmlText, uri, limit);
            if (parsed is null || parsed.Items.Count == 0)
            {
                if (looksLikeFeed)
                {
                    throw new MediaExtractionException(
                        DownloadErrorKind.MediaUnavailable,
                        "Error_RssNoEpisodes",
                        "Feed was parsed successfully but contained no valid public audio enclosures.");
                }
                return null;
            }

            return parsed;
        }
        catch (MediaExtractionException)
        {
            throw;
        }
        catch (XmlException ex)
        {
            _logger.Warn("RssPodcast", $"Malformed or unsafe XML in feed {uri.Host}: {ex.Message}");
            if (!looksLikeFeed)
                return null;
            throw new MediaExtractionException(
                DownloadErrorKind.MediaUnavailable,
                "Error_RssInvalidXml",
                $"Invalid or prohibited XML feed structure: {ex.Message}");
        }
    }

    public static bool LooksLikeFeedUrl(Uri uri)
    {
        if (uri is null)
            return false;

        var path = uri.AbsolutePath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext) && FeedExtensions.Contains(ext))
                return true;

            var lowerPath = path.ToLowerInvariant();
            if (lowerPath.EndsWith("/feed", StringComparison.Ordinal) ||
                lowerPath.EndsWith("/feed/", StringComparison.Ordinal) ||
                lowerPath.EndsWith("/rss", StringComparison.Ordinal) ||
                lowerPath.EndsWith("/rss/", StringComparison.Ordinal) ||
                lowerPath.Contains("/feed/", StringComparison.Ordinal) ||
                lowerPath.Contains("/rss/", StringComparison.Ordinal) ||
                lowerPath.Contains("/podcast/rss", StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(uri.Query))
        {
            var q = uri.Query.ToLowerInvariant();
            if (q.Contains("format=rss", StringComparison.Ordinal) ||
                q.Contains("format=atom", StringComparison.Ordinal) ||
                q.Contains("feed=rss", StringComparison.Ordinal) ||
                q.Contains("feed=podcast", StringComparison.Ordinal))
            {
                return true;
            }
        }

        var host = uri.Host.ToLowerInvariant();
        if (KnownPodcastHosts.Contains(host))
        {
            if (host.Equals("anchor.fm", StringComparison.OrdinalIgnoreCase))
                return path.Contains("/podcast/rss", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        foreach (var prefix in KnownPodcastFeedHostPrefixes)
        {
            if (host.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static bool IsFeedContentType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
            return false;

        var mt = mediaType.Trim().ToLowerInvariant();
        return mt is "application/rss+xml"
            or "application/atom+xml"
            or "application/xml"
            or "text/xml"
            or "application/rdf+xml";
    }

    /// <summary>
    /// Parses RSS 2.0 or Atom 1.0 XML with strict XXE/DTD hardening and SSRF validation on enclosures.
    /// Publicly exposed for deterministic unit tests.
    /// </summary>
    public static MediaAnalysisResult? ParseFeedXml(string xmlContent, Uri feedUri, int maxEpisodes = MaxEpisodesParsed)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
            return null;

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = 10_000_000,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CheckCharacters = true
        };

        XDocument doc;
        using (var sr = new StringReader(xmlContent))
        using (var reader = XmlReader.Create(sr, settings))
        {
            doc = XDocument.Load(reader, LoadOptions.None);
        }

        var root = doc.Root;
        if (root is null)
            return null;

        var rootName = root.Name.LocalName;
        if (rootName.Equals("rss", StringComparison.OrdinalIgnoreCase))
        {
            return ParseRss20(root, feedUri, maxEpisodes);
        }

        if (rootName.Equals("feed", StringComparison.OrdinalIgnoreCase))
        {
            return ParseAtom10(root, feedUri, maxEpisodes);
        }

        return null;
    }

    private static MediaAnalysisResult? ParseRss20(XElement rssRoot, Uri feedUri, int maxEpisodes)
    {
        var channel = rssRoot.Element("channel") ?? rssRoot.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("channel", StringComparison.OrdinalIgnoreCase));
        if (channel is null)
            return null;

        var podcastTitle = CleanText(channel.Element("title")?.Value) ?? feedUri.Host;
        var podcastAuthor = CleanText(channel.Element(ItunesNs + "author")?.Value)
                            ?? CleanText(channel.Element(DublinCoreNs + "creator")?.Value)
                            ?? CleanText(channel.Element("managingEditor")?.Value)
                            ?? feedUri.Host;

        var podcastArtwork = ValidatePublicUrl(
            channel.Element(ItunesNs + "image")?.Attribute("href")?.Value
            ?? channel.Element("image")?.Element("url")?.Value
            ?? channel.Element(MediaNs + "thumbnail")?.Attribute("url")?.Value);

        var podcastGenre = CleanText(channel.Element(ItunesNs + "category")?.Attribute("text")?.Value)
                           ?? CleanText(channel.Element("category")?.Value)
                           ?? "Podcast";

        var rawItems = channel.Elements("item").Take(Math.Clamp(maxEpisodes, 1, MaxEpisodesParsed)).ToList();
        var items = new List<MediaItemInfo>(rawItems.Count);
        var trackIndex = 1;

        foreach (var itemEl in rawItems)
        {
            var enclosure = FindAudioEnclosureRss(itemEl);
            if (enclosure is null)
                continue;

            var (audioUrl, mimeType, lengthBytes) = enclosure.Value;
            if (!TryValidatePublicMediaUrl(audioUrl, out var validatedAudioUri))
                continue;

            var epTitle = CleanText(itemEl.Element("title")?.Value) ?? $"{podcastTitle} #{trackIndex}";
            var epAuthor = CleanText(itemEl.Element(ItunesNs + "author")?.Value)
                           ?? CleanText(itemEl.Element(DublinCoreNs + "creator")?.Value)
                           ?? podcastAuthor;
            var epGuid = CleanText(itemEl.Element("guid")?.Value)
                         ?? validatedAudioUri.AbsoluteUri;
            var epLink = ValidatePublicUrl(itemEl.Element("link")?.Value) ?? validatedAudioUri.AbsoluteUri;
            var epArt = ValidatePublicUrl(
                            itemEl.Element(ItunesNs + "image")?.Attribute("href")?.Value
                            ?? itemEl.Element(MediaNs + "thumbnail")?.Attribute("url")?.Value)
                        ?? podcastArtwork;
            var epDuration = ParseItunesDuration(itemEl.Element(ItunesNs + "duration")?.Value);
            var pubDate = ParseFeedDate(itemEl.Element("pubDate")?.Value);
            var epDesc = StripHtml(itemEl.Element(ItunesNs + "summary")?.Value ?? itemEl.Element("description")?.Value);

            var ext = ResolveAudioExtension(mimeType, validatedAudioUri);
            var deterministicId = MediaIdentityHelper.ComputeDeterministicId("rss", $"{feedUri.AbsoluteUri}|{epGuid}");

            items.Add(new MediaItemInfo
            {
                Id = deterministicId,
                SourceUrl = epLink,
                Title = epTitle,
                Author = epAuthor,
                PlatformId = RssPlatformDescriptor.Id,
                PlatformName = RssPlatformDescriptor.DisplayName,
                Duration = epDuration,
                ThumbnailUrl = epArt,
                MediaKind = MediaKind.Audio,
                DirectMediaUrl = validatedAudioUri.AbsoluteUri,
                DirectMediaExtension = ext,
                OriginalExtension = ext,
                PreviewAudioUrl = validatedAudioUri.AbsoluteUri,
                MimeType = mimeType ?? $"audio/{ext}",
                FileSizeBytes = lengthBytes,
                EstimatedSizeBytes = lengthBytes,
                Album = podcastTitle,
                TrackNumber = trackIndex,
                ReleaseYear = pubDate?.Year,
                Genre = podcastGenre,
                Description = epDesc,
                UploadDate = pubDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                EpisodeGuid = epGuid,
                IsSelected = true
            });

            trackIndex++;
        }

        if (items.Count == 0)
            return null;

        // Stamp TrackCount on each episode item
        var total = items.Count;
        var finalized = items.Select(i => CloneWithTrackCount(i, total)).ToList();

        return new MediaAnalysisResult
        {
            SourceUrl = feedUri.AbsoluteUri,
            Platform = RssPlatformDescriptor,
            IsCollection = finalized.Count > 1,
            CollectionKind = MediaKind.Playlist,
            Title = podcastTitle,
            Author = podcastAuthor,
            ThumbnailUrl = podcastArtwork ?? finalized[0].ThumbnailUrl,
            Items = finalized,
            ExtractorUsed = "Podcast RSS",
            IsRssFeed = true,
            RssFeedUrl = feedUri.AbsoluteUri
        };
    }

    private static MediaAnalysisResult? ParseAtom10(XElement feedRoot, Uri feedUri, int maxEpisodes)
    {
        var ns = feedRoot.Name.Namespace;
        var podcastTitle = CleanText(feedRoot.Element(ns + "title")?.Value) ?? feedUri.Host;
        var podcastAuthor = CleanText(feedRoot.Element(ns + "author")?.Element(ns + "name")?.Value)
                            ?? CleanText(feedRoot.Element(ItunesNs + "author")?.Value)
                            ?? feedUri.Host;
        var podcastArtwork = ValidatePublicUrl(
            feedRoot.Element(ns + "logo")?.Value
            ?? feedRoot.Element(ns + "icon")?.Value
            ?? feedRoot.Element(ItunesNs + "image")?.Attribute("href")?.Value);

        var entries = feedRoot.Elements(ns + "entry").Take(Math.Clamp(maxEpisodes, 1, MaxEpisodesParsed)).ToList();
        var items = new List<MediaItemInfo>(entries.Count);
        var trackIndex = 1;

        foreach (var entry in entries)
        {
            var enclosure = FindAudioEnclosureAtom(entry, ns);
            if (enclosure is null)
                continue;

            var (audioUrl, mimeType, lengthBytes) = enclosure.Value;
            if (!TryValidatePublicMediaUrl(audioUrl, out var validatedAudioUri))
                continue;

            var epTitle = CleanText(entry.Element(ns + "title")?.Value) ?? $"{podcastTitle} #{trackIndex}";
            var epAuthor = CleanText(entry.Element(ns + "author")?.Element(ns + "name")?.Value) ?? podcastAuthor;
            var epGuid = CleanText(entry.Element(ns + "id")?.Value) ?? validatedAudioUri.AbsoluteUri;
            var altLink = entry.Elements(ns + "link")
                .FirstOrDefault(l => string.Equals(l.Attribute("rel")?.Value ?? "alternate", "alternate", StringComparison.OrdinalIgnoreCase))
                ?.Attribute("href")?.Value;
            var epLink = ValidatePublicUrl(altLink) ?? validatedAudioUri.AbsoluteUri;
            var epArt = ValidatePublicUrl(
                            entry.Element(ItunesNs + "image")?.Attribute("href")?.Value
                            ?? entry.Element(MediaNs + "thumbnail")?.Attribute("url")?.Value)
                        ?? podcastArtwork;
            var epDuration = ParseItunesDuration(entry.Element(ItunesNs + "duration")?.Value);
            var pubDate = ParseFeedDate(entry.Element(ns + "published")?.Value ?? entry.Element(ns + "updated")?.Value);
            var epDesc = StripHtml(entry.Element(ns + "summary")?.Value ?? entry.Element(ns + "content")?.Value);
            var ext = ResolveAudioExtension(mimeType, validatedAudioUri);
            var deterministicId = MediaIdentityHelper.ComputeDeterministicId("rss", $"{feedUri.AbsoluteUri}|{epGuid}");

            items.Add(new MediaItemInfo
            {
                Id = deterministicId,
                SourceUrl = epLink,
                Title = epTitle,
                Author = epAuthor,
                PlatformId = RssPlatformDescriptor.Id,
                PlatformName = RssPlatformDescriptor.DisplayName,
                Duration = epDuration,
                ThumbnailUrl = epArt,
                MediaKind = MediaKind.Audio,
                DirectMediaUrl = validatedAudioUri.AbsoluteUri,
                DirectMediaExtension = ext,
                OriginalExtension = ext,
                PreviewAudioUrl = validatedAudioUri.AbsoluteUri,
                MimeType = mimeType ?? $"audio/{ext}",
                FileSizeBytes = lengthBytes,
                EstimatedSizeBytes = lengthBytes,
                Album = podcastTitle,
                TrackNumber = trackIndex,
                ReleaseYear = pubDate?.Year,
                Genre = "Podcast",
                Description = epDesc,
                UploadDate = pubDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                EpisodeGuid = epGuid,
                IsSelected = true
            });

            trackIndex++;
        }

        if (items.Count == 0)
            return null;

        var total = items.Count;
        var finalized = items.Select(i => CloneWithTrackCount(i, total)).ToList();

        return new MediaAnalysisResult
        {
            SourceUrl = feedUri.AbsoluteUri,
            Platform = RssPlatformDescriptor,
            IsCollection = finalized.Count > 1,
            CollectionKind = MediaKind.Playlist,
            Title = podcastTitle,
            Author = podcastAuthor,
            ThumbnailUrl = podcastArtwork ?? finalized[0].ThumbnailUrl,
            Items = finalized,
            ExtractorUsed = "Podcast RSS (Atom)",
            IsRssFeed = true,
            RssFeedUrl = feedUri.AbsoluteUri
        };
    }

    private async Task<bool> ProbeFeedContentTypeAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(HeadTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Head, uri);
            req.Headers.UserAgent.ParseAdd("down2u/2.2 (+https://github.com/heart2gabs/down2u)");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/rss+xml"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/atom+xml"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return false;

            return IsFeedContentType(resp.Content.Headers.ContentType?.MediaType);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> FetchFeedXmlAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(FetchTimeout);

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd("down2u/2.2 (+https://github.com/heart2gabs/down2u)");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/rss+xml"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/atom+xml"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/xml"));

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new MediaExtractionException(ErrorClassifier.Classify($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}"));
            }
            return string.Empty;
        }

        if (resp.Content.Headers.ContentLength is > MaxFeedBytes)
        {
            throw new MediaExtractionException(
                DownloadErrorKind.MediaUnavailable,
                "Error_RssTooLarge",
                $"RSS feed exceeds the {MaxFeedBytes / (1024 * 1024)} MB safety limit.");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxFeedBytes)
            {
                throw new MediaExtractionException(
                    DownloadErrorKind.MediaUnavailable,
                    "Error_RssTooLarge",
                    $"RSS feed exceeded the {MaxFeedBytes / (1024 * 1024)} MB safety limit during download.");
            }
            ms.Write(buffer, 0, read);
        }

        var charset = resp.Content.Headers.ContentType?.CharSet;
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try { encoding = Encoding.GetEncoding(charset.Trim('"')); } catch { }
        }

        return encoding.GetString(ms.ToArray());
    }

    private static (string Url, string? MimeType, long? Length)? FindAudioEnclosureRss(XElement itemEl)
    {
        foreach (var enc in itemEl.Elements("enclosure"))
        {
            var url = enc.Attribute("url")?.Value?.Trim();
            var type = enc.Attribute("type")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(url))
                continue;

            if (IsAudioCandidate(url, type))
            {
                long? len = long.TryParse(enc.Attribute("length")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                    ? parsed
                    : null;
                return (url, type, len);
            }
        }

        foreach (var mc in itemEl.Elements(MediaNs + "content"))
        {
            var url = mc.Attribute("url")?.Value?.Trim();
            var type = mc.Attribute("type")?.Value?.Trim();
            var medium = mc.Attribute("medium")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(url))
                continue;

            if (string.Equals(medium, "audio", StringComparison.OrdinalIgnoreCase) || IsAudioCandidate(url, type))
            {
                long? len = long.TryParse(mc.Attribute("fileSize")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                    ? parsed
                    : null;
                return (url, type, len);
            }
        }

        return null;
    }

    private static (string Url, string? MimeType, long? Length)? FindAudioEnclosureAtom(XElement entryEl, XNamespace atomNs)
    {
        foreach (var link in entryEl.Elements(atomNs + "link"))
        {
            var rel = link.Attribute("rel")?.Value?.Trim();
            if (!string.Equals(rel, "enclosure", StringComparison.OrdinalIgnoreCase))
                continue;

            var url = link.Attribute("href")?.Value?.Trim();
            var type = link.Attribute("type")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(url) || !IsAudioCandidate(url, type))
                continue;

            long? len = long.TryParse(link.Attribute("length")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : null;
            return (url, type, len);
        }

        return null;
    }

    private static bool IsAudioCandidate(string url, string? mimeType)
    {
        if (!string.IsNullOrWhiteSpace(mimeType))
        {
            if (mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                return true;
            if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var u))
        {
            var ext = Path.GetExtension(u.AbsolutePath);
            if (!string.IsNullOrEmpty(ext) && AudioExtensions.Contains(ext))
                return true;
        }

        return false;
    }

    private static bool TryValidatePublicMediaUrl(string? rawUrl, out Uri validUri)
    {
        validUri = null!;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        var validation = UrlValidator.Validate(rawUrl);
        if (!validation.IsValid || validation.NormalizedUri is null)
            return false;

        validUri = validation.NormalizedUri;
        return true;
    }

    private static string? ValidatePublicUrl(string? rawUrl) =>
        TryValidatePublicMediaUrl(rawUrl, out var uri) ? uri.AbsoluteUri : null;

    public static TimeSpan? ParseItunesDuration(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            return TimeSpan.FromSeconds(seconds);

        var parts = trimmed.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s) &&
            m >= 0 && s >= 0)
        {
            return TimeSpan.FromSeconds(m * 60 + s);
        }

        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mm) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ss) &&
            h >= 0 && mm >= 0 && ss >= 0)
        {
            return TimeSpan.FromSeconds(h * 3600 + mm * 60 + ss);
        }

        return null;
    }

    private static DateTime? ParseFeedDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto.UtcDateTime;

        return null;
    }

    private static string ResolveAudioExtension(string? mimeType, Uri audioUri)
    {
        if (!string.IsNullOrWhiteSpace(mimeType))
        {
            var semi = mimeType.IndexOf(';');
            var cleanMime = (semi >= 0 ? mimeType[..semi] : mimeType).Trim();
            if (AudioMimeToExtension.TryGetValue(cleanMime, out var mapped))
                return mapped;
        }

        var ext = Path.GetExtension(audioUri.AbsolutePath);
        if (!string.IsNullOrEmpty(ext) && AudioExtensions.Contains(ext))
            return ext.TrimStart('.').ToLowerInvariant();

        return "mp3";
    }

    private static string? CleanText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var decoded = WebUtility.HtmlDecode(value).Trim();
        return string.IsNullOrWhiteSpace(decoded) ? null : MultiWhitespaceRegex().Replace(decoded, " ");
    }

    private static string? StripHtml(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var noTags = HtmlTagRegex().Replace(raw, " ");
        var cleaned = CleanText(noTags);
        if (cleaned is null)
            return null;
        return cleaned.Length > 400 ? cleaned[..400].TrimEnd() + "…" : cleaned;
    }

    private static MediaItemInfo CloneWithTrackCount(MediaItemInfo item, int trackCount) => new()
    {
        Id = item.Id,
        SourceUrl = item.SourceUrl,
        Title = item.Title,
        Author = item.Author,
        PlatformId = item.PlatformId,
        PlatformName = item.PlatformName,
        Duration = item.Duration,
        ThumbnailUrl = item.ThumbnailUrl,
        MediaKind = item.MediaKind,
        DirectMediaUrl = item.DirectMediaUrl,
        DirectMediaExtension = item.DirectMediaExtension,
        OriginalExtension = item.OriginalExtension,
        PreviewAudioUrl = item.PreviewAudioUrl,
        MimeType = item.MimeType,
        FileSizeBytes = item.FileSizeBytes,
        EstimatedSizeBytes = item.EstimatedSizeBytes,
        Album = item.Album,
        TrackNumber = item.TrackNumber,
        TrackCount = trackCount,
        ReleaseYear = item.ReleaseYear,
        Genre = item.Genre,
        Description = item.Description,
        UploadDate = item.UploadDate,
        EpisodeGuid = item.EpisodeGuid,
        RssFeedId = item.RssFeedId,
        IsSelected = item.IsSelected
    };

    [GeneratedRegex("<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiWhitespaceRegex();
}
