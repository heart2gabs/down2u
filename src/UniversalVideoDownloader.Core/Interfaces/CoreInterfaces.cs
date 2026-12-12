using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Interfaces;

public interface IMediaExtractor
{
    string Name { get; }
    int Priority { get; }
    bool CanHandle(Uri uri, PlatformDescriptor platform);
    Task<MediaAnalysisResult?> ExtractAsync(Uri uri, PlatformDescriptor platform, CancellationToken cancellationToken = default);
    Task<MediaAnalysisResult?> ExtractAsync(Uri uri, PlatformDescriptor platform, MediaCategory hint, int? maxItems = null, CancellationToken cancellationToken = default) =>
        ExtractAsync(uri, platform, cancellationToken);
}

public interface IMediaAnalysisService
{
    Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, CancellationToken cancellationToken = default);
    Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, MediaCategory hint, int? maxItems = null, CancellationToken cancellationToken = default) =>
        AnalyzeAsync(rawUrl, cancellationToken);
}

public interface IDownloadManager
{
    event EventHandler<DownloadJob>? JobAdded;
    event EventHandler<DownloadJob>? JobUpdated;
    event EventHandler<DownloadJob>? JobRemoved;
    event EventHandler<DownloadJob>? JobCompleted;
    event EventHandler<DownloadJob>? JobFailed;

    IReadOnlyList<DownloadJob> GetSnapshot();
    Task InitializeAndRestoreQueueAsync(CancellationToken cancellationToken = default);
    Task<DownloadJob> EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DownloadJob>> EnqueueBatchAsync(IEnumerable<DownloadRequest> requests, CancellationToken cancellationToken = default);
    Task PauseAsync(string jobId);
    Task ResumeAsync(string jobId);
    Task CancelAsync(string jobId);
    Task RetryAsync(string jobId);
    Task RetryAllFailedAsync();
    Task MoveToTopAsync(string jobId);
    Task PauseAllAsync();
    Task ResumeAllAsync();
    Task RemoveAsync(string jobId);
    Task ClearCompletedAsync();
    void ApplySettings(AppSettings settings);
    Task ShutdownAsync();
}

public interface IHistoryRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task AddAsync(HistoryEntry entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<HistoryEntry>> QueryAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        string sortBy = "date_desc",
        int limit = 500,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<HistoryEntry>> QueryFilteredAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        MediaKind? mediaKind = null,
        HistoryOperationType? operationType = null,
        string sortBy = "date_desc",
        int limit = 500,
        CancellationToken cancellationToken = default) =>
        QueryAsync(search, platformId, format, sortBy, limit, cancellationToken);
    Task<HistoryEntry?> FindDuplicateAsync(
        string? url,
        string? mediaId = null,
        string? platformId = null,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, HistoryEntry>> FindDuplicatesBatchAsync(
        IEnumerable<(string Key, string? Url, string? MediaId, string? PlatformId)> items,
        CancellationToken cancellationToken = default);
    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
    Task DeleteBatchAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

public interface IDownloadQueueRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task UpsertAsync(DownloadJob job, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DownloadJob>> LoadAllAsync(CancellationToken cancellationToken = default);
    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
    Task DeleteByStatusAsync(DownloadStatus status, CancellationToken cancellationToken = default);
}

public interface ISettingsService
{
    AppSettings Current { get; }
    event EventHandler<AppSettings>? SettingsChanged;
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
    Task SaveSilentAsync(AppSettings settings, CancellationToken cancellationToken = default) => SaveAsync(settings, cancellationToken);
    Task<AppSettings> ResetToDefaultsAsync(CancellationToken cancellationToken = default);
    Task ExportToFileAsync(string destinationPath, CancellationToken cancellationToken = default);
    Task<AppSettings> ImportFromFileAsync(string sourcePath, CancellationToken cancellationToken = default);
}

public interface IDependencyManager
{
    Task<DependencyStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<DependencyStatus> CheckForUpdatesAsync(CancellationToken cancellationToken = default);
    Task<bool> EnsureYtDlpAsync(IProgress<(double Percent, string Message)>? progress = null, bool forceUpdate = false, CancellationToken cancellationToken = default);
    Task<bool> EnsureFfmpegAsync(IProgress<(double Percent, string Message)>? progress = null, bool forceUpdate = false, CancellationToken cancellationToken = default);
    Task<bool> EnsureGalleryDlAsync(IProgress<(double Percent, string Message)>? progress = null, bool forceUpdate = false, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    Task<bool> RemoveGalleryDlAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    string ResolveToolsDirectory();
}

public interface IHardwareAccelerationDetector
{
    Task<HardwareEncoderCapabilities> DetectAsync(string ffmpegPath, CancellationToken cancellationToken = default);
}

public interface IThumbnailCache
{
    Task<string?> GetOrDownloadAsync(string? thumbnailUrl, CancellationToken cancellationToken = default);
    void PruneOldEntries(int maxEntries = 400);
}

public interface IDiagnosticsLogger
{
    string LogDirectory { get; }
    string CurrentLogFilePath { get; }
    void Info(string category, string message);
    void Warn(string category, string message);
    void Error(string category, string message, Exception? exception = null);
    Task<string> ReadRecentLogsAsync(int maxLines = 250, CancellationToken cancellationToken = default);
}

public interface IAppUpdateService
{
    string CurrentVersion { get; }
    string RepositoryUrl { get; }
    Task<AppUpdateInfo> CheckForUpdateAsync(CancellationToken cancellationToken = default);
    Task<bool> DownloadAndApplyUpdateAsync(
        AppUpdateInfo update,
        IProgress<(double Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface ILocalMediaConverterService
{
    Task<LocalMediaProbeResult?> ProbeAsync(string filePath, CancellationToken cancellationToken = default);
    Task<LocalConversionResult> ConvertAsync(
        LocalConversionRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
    Task<LocalConversionResult> ConcatenateAsync(
        LocalConcatenationRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
    Task<LocalConversionResult> CaptureFrameAsync(
        string inputFilePath,
        double timestampSeconds,
        ThumbnailImageFormat imageFormat,
        string? outputDirectory = null,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
        CancellationToken cancellationToken = default);
}

public interface ILocalImageProcessingService
{
    Task<LocalMediaProbeResult?> ProbeImageAsync(string filePath, CancellationToken cancellationToken = default);
    Task<LocalConversionResult> ConvertImageAsync(
        LocalImageConvertRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
    Task<LocalConversionResult> CompressImageAsync(
        LocalImageCompressRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
    Task<LocalConversionResult> ResizeImageAsync(
        LocalImageResizeRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IRssSubscriptionRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task UpsertFeedAsync(RssFeedSubscription feed, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RssFeedSubscription>> GetAllFeedsAsync(CancellationToken cancellationToken = default);
    Task<RssFeedSubscription?> GetFeedByUrlAsync(string feedUrl, CancellationToken cancellationToken = default);
    Task<RssFeedSubscription?> GetFeedByIdAsync(string feedId, CancellationToken cancellationToken = default);
    Task DeleteFeedAsync(string feedId, CancellationToken cancellationToken = default);
    Task<int> UpsertEpisodesAsync(string feedId, IEnumerable<RssEpisodeRecord> episodes, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RssEpisodeRecord>> GetEpisodesByFeedAsync(string feedId, CancellationToken cancellationToken = default);
    Task MarkEpisodeDownloadedAsync(string feedId, string episodeGuid, string? historyEntryId, CancellationToken cancellationToken = default);
}

public interface IRssSubscriptionService
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RssFeedSubscription>> GetSubscriptionsAsync(CancellationToken cancellationToken = default);
    Task<RssFeedSubscription?> GetByUrlAsync(string feedUrl, CancellationToken cancellationToken = default);
    Task<RssFeedCheckResult> SubscribeAsync(string feedUrl, string? outputDirectory = null, bool autoCheckEnabled = false, CancellationToken cancellationToken = default);
    Task<RssFeedCheckResult> SubscribeFromAnalysisAsync(MediaAnalysisResult analysis, string? outputDirectory = null, bool autoCheckEnabled = false, CancellationToken cancellationToken = default);
    Task UnsubscribeAsync(string feedId, CancellationToken cancellationToken = default);
    Task SetAutoCheckAsync(string feedId, bool enabled, CancellationToken cancellationToken = default);
    Task<RssFeedCheckResult?> CheckFeedAsync(string feedId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RssFeedCheckResult>> CheckAllAutoFeedsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RssEpisodeRecord>> GetEpisodesAsync(string feedId, CancellationToken cancellationToken = default);
    Task MarkEpisodeDownloadedAsync(string feedId, string episodeGuid, string? historyEntryId, CancellationToken cancellationToken = default);
}

public interface IAudioMetadataService
{
    bool SupportsTagging(string filePath);
    bool SupportsCoverArt(string filePath);
    AudioTagMetadata? ReadTags(string filePath);
    bool WriteTags(string filePath, AudioTagMetadata metadata, bool preserveExisting = true);
}

public interface IAudioWaveformService
{
    Task<AudioWaveformData?> GenerateWaveformAsync(
        string filePath,
        int targetPeaks = 240,
        double? knownDurationSeconds = null,
        CancellationToken cancellationToken = default);
    void ClearCache();
}
