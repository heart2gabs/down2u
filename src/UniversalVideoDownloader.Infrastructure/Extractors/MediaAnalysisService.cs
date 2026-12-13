using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

public sealed class MediaAnalysisService : IMediaAnalysisService
{
    private const int MaxConcurrentThumbnailDownloads = 4;
    private const int MaxPrefetchThumbnails = 48;

    private readonly IReadOnlyList<IMediaExtractor> _extractors;
    private readonly IThumbnailCache _thumbnailCache;
    private readonly IDiagnosticsLogger _logger;
    private readonly DependencyManager? _dependencyManager;
    private readonly HttpClient? _httpClient;

    public MediaAnalysisService(
        IEnumerable<IMediaExtractor> extractors,
        IThumbnailCache thumbnailCache,
        IDiagnosticsLogger logger,
        DependencyManager? dependencyManager = null,
        HttpClient? httpClient = null)
    {
        _extractors = extractors.OrderBy(e => e.Priority).ToList();
        _thumbnailCache = thumbnailCache;
        _logger = logger;
        _dependencyManager = dependencyManager;
        _httpClient = httpClient;
    }

    public Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, CancellationToken cancellationToken = default) =>
        AnalyzeAsync(rawUrl, MediaCategory.Auto, maxItems: null, refererUrl: null, cancellationToken);

    public Task<MediaAnalysisResult> AnalyzeAsync(
        string rawUrl,
        MediaCategory hint,
        int? maxItems = null,
        CancellationToken cancellationToken = default) =>
        AnalyzeAsync(rawUrl, hint, maxItems, refererUrl: null, cancellationToken);

    public Task<MediaAnalysisResult> AnalyzeAsync(
        string rawUrl,
        MediaCategory hint,
        int? maxItems,
        string? refererUrl,
        CancellationToken cancellationToken = default) =>
        AnalyzeAsync(
            rawUrl,
            hint,
            maxItems,
            string.IsNullOrWhiteSpace(refererUrl) ? null : new MediaRequestContext { Referer = refererUrl },
            cancellationToken);

    public async Task<MediaAnalysisResult> AnalyzeAsync(
        string rawUrl,
        MediaCategory hint,
        int? maxItems,
        MediaRequestContext? requestContext,
        CancellationToken cancellationToken = default)
    {
        var validation = UrlValidator.Validate(rawUrl);
        if (!validation.IsValid || validation.NormalizedUri is null)
        {
            throw new MediaExtractionException(
                DownloadErrorKind.InvalidUrl,
                "Error_InvalidUrl",
                $"URL validation failed: {validation.ErrorReason}");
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
        var uri = validation.NormalizedUri;
        var platform = PlatformRegistry.Detect(uri);
        var detectedHls = HlsStreamHelper.IsHlsUrl(uri) ||
                          (platform.Id == "generic" && await ProbeIsHlsContentTypeAsync(uri, sanitizedContext, cancellationToken).ConfigureAwait(false));
        _logger.Info("Analysis", $"Analyzing {platform.DisplayName} URL ({uri.Host}) [hint={hint}, hls={detectedHls}]");

        var isGalleryDlAvailable = IsGalleryDlAvailable();
        var orderedExtractors = OrderExtractorsForHint(detectedHls ? MediaCategory.Video : hint);
        MediaExtractionException? primaryFailure = null;

        foreach (var extractor in orderedExtractors)
        {
            var canHandle = extractor.CanHandle(uri, platform) ||
                            (hint == MediaCategory.Image && !detectedHls && extractor is DirectImageExtractor or GalleryDlExtractor);
            if (!canHandle)
                continue;

            try
            {
                var result = await extractor.ExtractAsync(uri, platform, hint, maxItems, sanitizedContext, cancellationToken).ConfigureAwait(false);
                if (result is not null && result.Items.Count > 0)
                {
                    // Recommend optional gallery-dl when a gallery-capable platform fell back to limited metadata
                    var recommendGalleryDl =
                        !isGalleryDlAvailable &&
                        platform.SupportsImageGalleries &&
                        !string.Equals(extractor.Name, "DirectImage", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(extractor.Name, "gallery-dl", StringComparison.OrdinalIgnoreCase) &&
                        (hint == MediaCategory.Image || result.Items.All(i => i.MediaKind is MediaKind.Image or MediaKind.Gif));

                    var resolvedTitle = !string.IsNullOrWhiteSpace(sanitizedContext?.PageTitle)
                        ? MediaRequestContextValidator.ResolveReadableTitle(result.Title, sanitizedContext.PageTitle, result.SourceUrl)
                        : result.Title;

                    if ((recommendGalleryDl && !result.GalleryDlRecommended) ||
                        (detectedHls && !result.IsHlsStream) ||
                        (!string.IsNullOrWhiteSpace(validatedReferer) && string.IsNullOrWhiteSpace(result.RefererUrl)) ||
                        (sanitizedContext is not null && result.RequestContext is null) ||
                        !string.Equals(resolvedTitle, result.Title, StringComparison.Ordinal))
                    {
                        result = CloneWithMetadata(
                            result,
                            recommended: result.GalleryDlRecommended || recommendGalleryDl,
                            isHls: result.IsHlsStream || detectedHls,
                            refererUrl: result.RefererUrl ?? validatedReferer,
                            requestContext: result.RequestContext ?? sanitizedContext?.WithoutCookie(),
                            titleOverride: resolvedTitle);
                    }

                    await PopulateThumbnailsAsync(result, cancellationToken).ConfigureAwait(false);
                    _logger.Info("Analysis", $"Succeeded via {result.ExtractorUsed}: {result.Items.Count} item(s)");
                    return result;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (MediaExtractionException ex)
            {
                primaryFailure ??= ex;
                if (ex.ErrorKind is DownloadErrorKind.InsufficientDiskSpace or DownloadErrorKind.NetworkFailure ||
                    string.Equals(ex.ResourceKey, "Error_DrmProtected", StringComparison.Ordinal))
                {
                    throw;
                }
                _logger.Warn("Analysis", $"Extractor {extractor.Name} failed ({ex.ErrorKind}), trying fallback if available.");
            }
            catch (Exception ex)
            {
                primaryFailure ??= new MediaExtractionException(ErrorClassifier.Classify(ex.Message, ex));
            }
        }

        // If gallery-dl is not installed yet and this URL is a gallery-capable site (Pixiv/Flickr/DeviantArt/etc.)
        // or the user explicitly selected Image mode, surface a clear actionable missing-component error
        if (!isGalleryDlAvailable &&
            (platform.SupportsImageGalleries || hint == MediaCategory.Image) &&
            primaryFailure?.ErrorKind is not (DownloadErrorKind.PrivateOrProtected or DownloadErrorKind.AccessRestricted or DownloadErrorKind.RateLimited))
        {
            throw new MediaExtractionException(
                DownloadErrorKind.OutdatedDependencies,
                "Error_MissingGalleryDl",
                primaryFailure?.TechnicalDetails ?? $"Optional gallery-dl component is not installed for {platform.DisplayName}.");
        }

        throw primaryFailure ?? new MediaExtractionException(
            DownloadErrorKind.UnsupportedPlatform,
            "Error_UnsupportedPlatform",
            $"No extractor could extract media from {uri.Host}.");
    }

    private bool IsGalleryDlAvailable()
    {
        if (_dependencyManager is null)
            return true; // In isolated unit tests without DependencyManager, don't force missing-gallery-dl errors

        return _dependencyManager.TryResolveVerifiedTool("gallery-dl.exe", out _);
    }

    private IEnumerable<IMediaExtractor> OrderExtractorsForHint(MediaCategory hint)
    {
        if (hint == MediaCategory.Image)
        {
            return _extractors.OrderBy(e => e switch
            {
                DirectImageExtractor => 1,
                GalleryDlExtractor => 2,
                ThreadsExtractor => 3,
                PublicMediaFallbackExtractor => 4,
                YtDlpExtractor => 5,
                _ => 10 + e.Priority
            });
        }

        if (hint == MediaCategory.Audio)
        {
            return _extractors
                .Where(e => e is not DirectImageExtractor and not GalleryDlExtractor)
                .OrderBy(e => e is RssPodcastExtractor ? 1 : 10 + e.Priority);
        }

        if (hint == MediaCategory.Video)
        {
            return _extractors
                .Where(e => e is not DirectImageExtractor and not GalleryDlExtractor and not RssPodcastExtractor)
                .OrderBy(e => e.Priority);
        }

        return _extractors;
    }

    private async Task<bool> ProbeIsHlsContentTypeAsync(Uri uri, MediaRequestContext? requestContext, CancellationToken cancellationToken)
    {
        if (_httpClient is null)
            return false;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            using var req = new HttpRequestMessage(HttpMethod.Head, uri);
            if (!string.IsNullOrWhiteSpace(requestContext?.Referer) && Uri.TryCreate(requestContext.Referer, UriKind.Absolute, out var refUri))
                req.Headers.Referrer = refUri;
            if (!string.IsNullOrWhiteSpace(requestContext?.Origin))
                req.Headers.TryAddWithoutValidation("Origin", requestContext.Origin);
            if (!string.IsNullOrWhiteSpace(requestContext?.UserAgent))
                req.Headers.TryAddWithoutValidation("User-Agent", requestContext.UserAgent);
            if (!string.IsNullOrWhiteSpace(requestContext?.Cookie))
                req.Headers.TryAddWithoutValidation("Cookie", requestContext.Cookie);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var ct = resp.Content.Headers.ContentType?.MediaType;
            return HlsStreamHelper.IsHlsContentType(ct);
        }
        catch
        {
            return false;
        }
    }

    private static MediaAnalysisResult CloneWithMetadata(
        MediaAnalysisResult source,
        bool recommended,
        bool isHls,
        string? refererUrl,
        MediaRequestContext? requestContext = null,
        string? titleOverride = null) => new()
    {
        SourceUrl = source.SourceUrl,
        Platform = source.Platform,
        IsCollection = source.IsCollection,
        CollectionKind = source.CollectionKind,
        Title = string.IsNullOrWhiteSpace(titleOverride) ? source.Title : titleOverride,
        Author = source.Author,
        ThumbnailUrl = source.ThumbnailUrl,
        Items = source.Items,
        ExtractorUsed = source.ExtractorUsed,
        SupportsWatermarkFreeStream = source.SupportsWatermarkFreeStream,
        AvailableResolutions = source.AvailableResolutions,
        HasMoreItems = source.HasMoreItems,
        LoadedItemLimit = source.LoadedItemLimit,
        GalleryDlRecommended = recommended,
        IsAlbum = source.IsAlbum,
        IsRssFeed = source.IsRssFeed,
        RssFeedUrl = source.RssFeedUrl,
        IsHlsStream = isHls,
        RefererUrl = refererUrl,
        RequestContext = requestContext?.WithoutCookie()
    };

    private async Task PopulateThumbnailsAsync(MediaAnalysisResult result, CancellationToken cancellationToken)
    {
        var primary = result.Items.FirstOrDefault();
        if (primary is not null && !string.IsNullOrWhiteSpace(primary.ThumbnailUrl))
        {
            try
            {
                using var thumbCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                thumbCts.CancelAfter(TimeSpan.FromSeconds(3));
                primary.LocalThumbnailPath = await _thumbnailCache.GetOrDownloadAsync(primary.ThumbnailUrl, thumbCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Primary thumbnail fetch is best-effort and must not delay analysis
            }
        }

        // Prefetch collection thumbnails asynchronously with bounded concurrency so galleries never flood network/disk
        var remaining = result.Items
            .Skip(1)
            .Take(MaxPrefetchThumbnails)
            .Where(i => !string.IsNullOrWhiteSpace(i.ThumbnailUrl))
            .ToList();

        if (remaining.Count > 0)
        {
            _ = Task.Run(async () =>
            {
                using var gate = new SemaphoreSlim(MaxConcurrentThumbnailDownloads, MaxConcurrentThumbnailDownloads);
                var tasks = remaining.Select(async item =>
                {
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                        var path = await _thumbnailCache.GetOrDownloadAsync(item.ThumbnailUrl, cts.Token).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(path))
                            item.LocalThumbnailPath = path;
                    }
                    catch
                    {
                        // Non-fatal background prefetch
                    }
                    finally
                    {
                        gate.Release();
                    }
                });
                await Task.WhenAll(tasks).ConfigureAwait(false);
            });
        }
    }
}
