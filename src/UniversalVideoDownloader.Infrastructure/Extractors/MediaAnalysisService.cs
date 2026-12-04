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
                // Only continue to fallback extractor if failure indicates no video formats or unsupported post type
                if (ex.ErrorKind is DownloadErrorKind.PrivateOrProtected
                    or DownloadErrorKind.InsufficientDiskSpace
                    or DownloadErrorKind.NetworkFailure)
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
        var tasks = result.Items.Take(12).Select(async item =>
        {
            if (!string.IsNullOrWhiteSpace(item.ThumbnailUrl))
            {
                item.LocalThumbnailPath = await _thumbnailCache.GetOrDownloadAsync(item.ThumbnailUrl, cancellationToken).ConfigureAwait(false);
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}
