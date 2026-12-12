using System.Globalization;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

/// <summary>
/// Manages local SQLite podcast RSS subscriptions, on-demand or optional interval episode checks,
/// and downloaded episode status tracking. Auto-check is disabled by default (zero background calls).
/// </summary>
public sealed class RssSubscriptionService : IRssSubscriptionService
{
    private readonly IRssSubscriptionRepository _repo;
    private readonly RssPodcastExtractor _extractor;
    private readonly IDiagnosticsLogger _logger;
    private volatile bool _initialized;

    public RssSubscriptionService(
        IRssSubscriptionRepository repo,
        RssPodcastExtractor extractor,
        IDiagnosticsLogger logger)
    {
        _repo = repo;
        _extractor = extractor;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
            return;

        await _repo.InitializeAsync(cancellationToken).ConfigureAwait(false);
        _initialized = true;
    }

    public async Task<IReadOnlyList<RssFeedSubscription>> GetSubscriptionsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return await _repo.GetAllFeedsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<RssFeedSubscription?> GetByUrlAsync(string feedUrl, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return await _repo.GetFeedByUrlAsync(feedUrl, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RssFeedCheckResult> SubscribeAsync(
        string feedUrl,
        string? outputDirectory = null,
        bool autoCheckEnabled = false,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var validation = UrlValidator.Validate(feedUrl);
        if (!validation.IsValid || validation.NormalizedUri is null)
        {
            throw new MediaExtractionException(
                Core.Enums.DownloadErrorKind.InvalidUrl,
                "Error_InvalidUrl",
                $"Invalid RSS feed URL: {validation.ErrorReason}");
        }

        var analysis = await _extractor.ExtractAsync(
            validation.NormalizedUri,
            RssPodcastExtractor.RssPlatformDescriptor,
            Core.Enums.MediaCategory.Audio,
            maxItems: null,
            cancellationToken).ConfigureAwait(false);

        if (analysis is null || analysis.Items.Count == 0)
        {
            throw new MediaExtractionException(
                Core.Enums.DownloadErrorKind.MediaUnavailable,
                "Error_RssNoEpisodes",
                "Could not extract podcast episodes from the provided RSS feed URL.");
        }

        return await SubscribeFromAnalysisAsync(analysis, outputDirectory, autoCheckEnabled, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RssFeedCheckResult> SubscribeFromAnalysisAsync(
        MediaAnalysisResult analysis,
        string? outputDirectory = null,
        bool autoCheckEnabled = false,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var feedUrl = !string.IsNullOrWhiteSpace(analysis.RssFeedUrl) ? analysis.RssFeedUrl : analysis.SourceUrl;
        var existing = await _repo.GetFeedByUrlAsync(feedUrl, cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;

        var feed = existing ?? new RssFeedSubscription
        {
            Id = Guid.NewGuid().ToString("N"),
            FeedUrl = feedUrl,
            CreatedAtUtc = now
        };

        feed.FeedUrl = feedUrl;
        feed.Title = string.IsNullOrWhiteSpace(analysis.Title) ? feedUrl : analysis.Title;
        feed.Author = analysis.Author ?? string.Empty;
        feed.ArtworkUrl = analysis.ThumbnailUrl ?? feed.ArtworkUrl;
        feed.LastCheckedUtc = now;
        if (existing is null)
        {
            feed.AutoCheckEnabled = autoCheckEnabled;
            feed.OutputDirectory = outputDirectory;
        }
        else if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            feed.OutputDirectory = outputDirectory;
        }

        await _repo.UpsertFeedAsync(feed, cancellationToken).ConfigureAwait(false);

        var beforeEpisodes = await _repo.GetEpisodesByFeedAsync(feed.Id, cancellationToken).ConfigureAwait(false);
        var beforeGuids = new HashSet<string>(beforeEpisodes.Select(e => e.Guid), StringComparer.Ordinal);

        var records = MapAnalysisItemsToEpisodes(feed.Id, analysis.Items);
        await _repo.UpsertEpisodesAsync(feed.Id, records, cancellationToken).ConfigureAwait(false);

        var allAfter = await _repo.GetEpisodesByFeedAsync(feed.Id, cancellationToken).ConfigureAwait(false);
        var newEpisodes = allAfter.Where(e => !beforeGuids.Contains(e.Guid)).ToList();

        _logger.Info("RssSubscription", $"Subscribed/updated feed '{feed.Title}': {allAfter.Count} episode(s), {newEpisodes.Count} new.");
        return new RssFeedCheckResult(feed, allAfter, newEpisodes, analysis);
    }

    public async Task UnsubscribeAsync(string feedId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _repo.DeleteFeedAsync(feedId, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetAutoCheckAsync(string feedId, bool enabled, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var feed = await _repo.GetFeedByIdAsync(feedId, cancellationToken).ConfigureAwait(false);
        if (feed is null)
            return;

        feed.AutoCheckEnabled = enabled;
        await _repo.UpsertFeedAsync(feed, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RssFeedCheckResult?> CheckFeedAsync(string feedId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var feed = await _repo.GetFeedByIdAsync(feedId, cancellationToken).ConfigureAwait(false);
        if (feed is null)
            return null;

        var validation = UrlValidator.Validate(feed.FeedUrl);
        if (!validation.IsValid || validation.NormalizedUri is null)
            return null;

        var analysis = await _extractor.ExtractAsync(
            validation.NormalizedUri,
            RssPodcastExtractor.RssPlatformDescriptor,
            Core.Enums.MediaCategory.Audio,
            maxItems: null,
            cancellationToken).ConfigureAwait(false);

        if (analysis is null)
            return null;

        return await SubscribeFromAnalysisAsync(analysis, feed.OutputDirectory, feed.AutoCheckEnabled, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RssFeedCheckResult>> CheckAllAutoFeedsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var feeds = await _repo.GetAllFeedsAsync(cancellationToken).ConfigureAwait(false);
        var autoFeeds = feeds.Where(f => f.AutoCheckEnabled).ToList();
        var results = new List<RssFeedCheckResult>(autoFeeds.Count);

        foreach (var feed in autoFeeds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var check = await CheckFeedAsync(feed.Id, cancellationToken).ConfigureAwait(false);
                if (check is not null)
                    results.Add(check);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn("RssSubscription", $"Auto-check failed for feed '{feed.Title}': {ex.Message}");
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<RssEpisodeRecord>> GetEpisodesAsync(string feedId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return await _repo.GetEpisodesByFeedAsync(feedId, cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkEpisodeDownloadedAsync(
        string feedId,
        string episodeGuid,
        string? historyEntryId,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _repo.MarkEpisodeDownloadedAsync(feedId, episodeGuid, historyEntryId, cancellationToken).ConfigureAwait(false);
    }

    private static List<RssEpisodeRecord> MapAnalysisItemsToEpisodes(string feedId, IReadOnlyList<MediaItemInfo> items)
    {
        var list = new List<RssEpisodeRecord>(items.Count);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.DirectMediaUrl))
                continue;

            var guid = !string.IsNullOrWhiteSpace(item.EpisodeGuid)
                ? item.EpisodeGuid
                : item.DirectMediaUrl;

            DateTime? published = null;
            if (!string.IsNullOrWhiteSpace(item.UploadDate) &&
                DateTime.TryParseExact(item.UploadDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDate))
            {
                published = parsedDate;
            }

            list.Add(new RssEpisodeRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                FeedId = feedId,
                Guid = guid,
                Title = item.Title,
                AudioUrl = item.DirectMediaUrl,
                PublishedAtUtc = published,
                DurationSeconds = item.Duration.HasValue ? (int)Math.Round(item.Duration.Value.TotalSeconds) : null,
                IsDownloaded = false
            });
        }
        return list;
    }
}
