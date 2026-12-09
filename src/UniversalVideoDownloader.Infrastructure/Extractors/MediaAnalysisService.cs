using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

public sealed class MediaAnalysisService : IMediaAnalysisService
{
    private readonly IReadOnlyList<IMediaExtractor> _extractors;
    private readonly IThumbnailCache _thumbnailCache;
    private readonly IDiagnosticsLogger _logger;

    public MediaAnalysisService(
        IEnumerable<IMediaExtractor> extractors,
        IThumbnailCache thumbnailCache,
        IDiagnosticsLogger logger)
    {
        _extractors = extractors.OrderBy(e => e.Priority).ToList();
        _thumbnailCache = thumbnailCache;
        _logger = logger;
    }

    public async Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, CancellationToken cancellationToken = default)
    {
        var validation = UrlValidator.Validate(rawUrl);
        if (!validation.IsValid || validation.NormalizedUri is null)
        {
            throw new MediaExtractionException(
                DownloadErrorKind.InvalidUrl,
                "Error_InvalidUrl",
                $"URL validation failed: {validation.ErrorReason}");
        }

        var uri = validation.NormalizedUri;
        var platform = PlatformRegistry.Detect(uri);
        _logger.Info("Analysis", $"Analyzing {platform.DisplayName} URL ({uri.Host})");

        MediaExtractionException? primaryFailure = null;

        foreach (var extractor in _extractors)
        {
            if (!extractor.CanHandle(uri, platform))
                continue;

            try
            {
                var result = await extractor.ExtractAsync(uri, platform, cancellationToken).ConfigureAwait(false);
                if (result is not null && result.Items.Count > 0)
                {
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
                // Stop immediately on DRM, disk space, or network failures; for auth/empty-media errors
                // from yt-dlp on platforms with public photo/carousel APIs, allow fallback extractors to try
                // public endpoints (if nothing public exists, primaryFailure is rethrown).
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

        throw primaryFailure ?? new MediaExtractionException(
            DownloadErrorKind.UnsupportedPlatform,
            "Error_UnsupportedPlatform",
            $"No extractor could extract media from {uri.Host}.");
    }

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

        // Prefetch additional collection thumbnails asynchronously without blocking AnalyzeAsync (P2-15)
        var remaining = result.Items.Skip(1).Take(11).Where(i => !string.IsNullOrWhiteSpace(i.ThumbnailUrl)).ToList();
        if (remaining.Count > 0)
        {
            _ = Task.Run(async () =>
            {
                foreach (var item in remaining)
                {
                    try
                    {
                        item.LocalThumbnailPath = await _thumbnailCache.GetOrDownloadAsync(item.ThumbnailUrl, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Non-fatal background prefetch
                    }
                }
            });
        }
    }
}
