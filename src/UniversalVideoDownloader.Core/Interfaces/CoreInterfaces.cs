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
    Task<MediaAnalysisResult?> ExtractAsync(Uri uri, PlatformDescriptor platform, MediaCategory hint, int? maxItems, string? refererUrl, CancellationToken cancellationToken = default) =>
        ExtractAsync(uri, platform, hint, maxItems, cancellationToken);
    Task<MediaAnalysisResult?> ExtractAsync(Uri uri, PlatformDescriptor platform, MediaCategory hint, int? maxItems, MediaRequestContext? requestContext, CancellationToken cancellationToken = default) =>
        ExtractAsync(uri, platform, hint, maxItems, requestContext?.Referer, cancellationToken);
}

public interface IMediaAnalysisService
{
    Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, CancellationToken cancellationToken = default);
    Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, MediaCategory hint, int? maxItems = null, CancellationToken cancellationToken = default) =>
        AnalyzeAsync(rawUrl, cancellationToken);
    Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, MediaCategory hint, int? maxItems, string? refererUrl, CancellationToken cancellationToken = default) =>
        AnalyzeAsync(rawUrl, hint, maxItems, cancellationToken);
    Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, MediaCategory hint, int? maxItems, MediaRequestContext? requestContext, CancellationToken cancellationToken = default) =>
        AnalyzeAsync(rawUrl, hint, maxItems, requestContext?.Referer, cancellationToken);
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
    Task<IReadOnlyList<HistoryEntry>> QueryCapturesFilteredAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        MediaKind? mediaKind = null,
        HistoryOperationType? operationType = null,
        CaptureKind? captureKind = null,
        bool favoritesOnly = false,
        string sortBy = "date_desc",
        int limit = 500,
        CancellationToken cancellationToken = default) =>
        QueryFilteredAsync(search, platformId, format, mediaKind, operationType, sortBy, limit, cancellationToken);
    IAsyncEnumerable<IReadOnlyList<HistoryEntry>> StreamAllFilteredPagesAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        MediaKind? mediaKind = null,
        HistoryOperationType? operationType = null,
        CaptureKind? captureKind = null,
        bool favoritesOnly = false,
        string sortBy = "date_desc",
        int pageSize = 500,
        CancellationToken cancellationToken = default) =>
        StreamFallbackPagesAsync(search, platformId, format, mediaKind, operationType, captureKind, favoritesOnly, sortBy, pageSize, cancellationToken);
    async Task<IReadOnlyList<HistoryEntry>> QueryAllFilteredAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        MediaKind? mediaKind = null,
        HistoryOperationType? operationType = null,
        CaptureKind? captureKind = null,
        bool favoritesOnly = false,
        string sortBy = "date_desc",
        CancellationToken cancellationToken = default)
    {
        var all = new List<HistoryEntry>();
        await foreach (var page in StreamAllFilteredPagesAsync(
            search, platformId, format, mediaKind, operationType, captureKind, favoritesOnly, sortBy, pageSize: 500, cancellationToken).ConfigureAwait(false))
        {
            all.AddRange(page);
        }
        return all;
    }
    async Task<int> CountAllFilteredAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        MediaKind? mediaKind = null,
        HistoryOperationType? operationType = null,
        CaptureKind? captureKind = null,
        bool favoritesOnly = false,
        CancellationToken cancellationToken = default)
    {
        var total = 0;
        await foreach (var page in StreamAllFilteredPagesAsync(
            search, platformId, format, mediaKind, operationType, captureKind, favoritesOnly, pageSize: 500, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            total += page.Count;
        }
        return total;
    }
    private async IAsyncEnumerable<IReadOnlyList<HistoryEntry>> StreamFallbackPagesAsync(
        string? search,
        string? platformId,
        string? format,
        MediaKind? mediaKind,
        HistoryOperationType? operationType,
        CaptureKind? captureKind,
        bool favoritesOnly,
        string sortBy,
        int pageSize,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var rows = await QueryCapturesFilteredAsync(
            search, platformId, format, mediaKind, operationType, captureKind, favoritesOnly, sortBy, Math.Clamp(pageSize, 1, 2000), cancellationToken).ConfigureAwait(false);
        if (rows.Count > 0)
            yield return rows;
    }
    Task SetFavoriteAsync(string id, bool isFavorite, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task UpdateOcrTextAsync(string id, string? ocrText, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<int> DeleteCapturesOlderThanAsync(DateTime cutoffUtc, bool preserveFavorites = true, CancellationToken cancellationToken = default) =>
        Task.FromResult(0);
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
    Task ExportToFileAsync(string destinationPath, bool includeProfiles, CancellationToken cancellationToken = default) =>
        ExportToFileAsync(destinationPath, cancellationToken);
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
    Task<BatchFrameExtractionResult> ExtractFramesBatchAsync(
        BatchFrameExtractionRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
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
    Task<LocalConversionResult> CreateAnimationFromImagesAsync(
        ImageSequenceAnimationRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
    Task<ImageMetadataInspectionResult?> InspectImageMetadataAsync(
        string filePath,
        CancellationToken cancellationToken = default);
    Task<LocalConversionResult> StripImageMetadataAsync(
        string inputFilePath,
        string? outputDirectory = null,
        bool overwriteOriginal = false,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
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
    bool UpdateTags(string filePath, AudioTagMetadata metadata, bool removeCoverArt = false) =>
        WriteTags(filePath, metadata, preserveExisting: false);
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

public interface IMediaProfileRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaProfile>> GetAllAsync(MediaProfileScope? scope = null, CancellationToken cancellationToken = default);
    Task<MediaProfile?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
    Task UpsertAsync(MediaProfile profile, CancellationToken cancellationToken = default);
    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
}

public interface IProfileService
{
    event EventHandler? ProfilesChanged;
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaProfile>> GetProfilesAsync(MediaProfileScope? scope = null, CancellationToken cancellationToken = default);
    Task<MediaProfile?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
    Task<MediaProfile> SaveProfileAsync(MediaProfile profile, CancellationToken cancellationToken = default);
    Task<bool> RenameProfileAsync(string id, string newName, CancellationToken cancellationToken = default);
    Task<bool> DeleteProfileAsync(string id, CancellationToken cancellationToken = default);
    Task<int> ImportProfilesAsync(IEnumerable<MediaProfile> profiles, CancellationToken cancellationToken = default);
}

public interface IVideoMetadataService
{
    Task<VideoTagMetadata?> ReadTagsAsync(string filePath, CancellationToken cancellationToken = default);
    Task<LocalConversionResult> WriteTagsAsync(
        string filePath,
        VideoTagMetadata metadata,
        bool overwriteOriginal = false,
        string? outputDirectory = null,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
        CancellationToken cancellationToken = default);
}

public interface IBatchRenameService
{
    Task<IReadOnlyList<BatchRenamePreviewItem>> BuildPreviewAsync(
        IReadOnlyList<string> filePaths,
        BatchRenameOptions options,
        CancellationToken cancellationToken = default);
    Task<BatchRenameExecutionResult> ExecuteAsync(
        IReadOnlyList<BatchRenamePreviewItem> previewItems,
        CancellationToken cancellationToken = default);
    Task<BatchRenameExecutionResult> UndoLastBatchAsync(CancellationToken cancellationToken = default);
    bool CanUndo { get; }
}

public interface IRecycleBinService
{
    bool MoveToRecycleBin(string filePath);
}

public interface IDuplicateFinderService
{
    Task<DuplicateScanResult> ScanAsync(
        IReadOnlyList<string> folders,
        DuplicateScanMode mode,
        bool includeSubfolders = true,
        double similarityThresholdPercent = 90.0,
        IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

// ==================== v2.4 LOCAL AI & OPTIONAL COMPONENTS INTERFACES ====================

public interface IOptionalComponentRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<InstalledComponentRecord>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<InstalledComponentRecord?> GetByIdAsync(string componentId, CancellationToken cancellationToken = default);
    Task UpsertAsync(InstalledComponentRecord record, CancellationToken cancellationToken = default);
    Task DeleteAsync(string componentId, CancellationToken cancellationToken = default);
}

public interface IOptionalComponentManager
{
    event EventHandler? ComponentsChanged;
    string ModelsDirectory { get; }
    IReadOnlyList<OptionalComponentDescriptor> GetCatalog();
    OptionalComponentDescriptor? GetDescriptor(string componentId);
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OptionalComponentStatus>> GetStatusesAsync(CancellationToken cancellationToken = default);
    Task<OptionalComponentStatus?> GetStatusAsync(string componentId, CancellationToken cancellationToken = default);
    Task<OptionalComponentInstallResult> InstallAsync(
        string componentId,
        IProgress<(double Percent, string Message)>? progress = null,
        bool forceReinstall = false,
        CancellationToken cancellationToken = default);
    Task<bool> RemoveAsync(string componentId, CancellationToken cancellationToken = default);
    long CalculateTotalInstalledBytes();
    string? ResolveVerifiedPath(string componentId);
    bool IsComponentReady(string componentId);
}

public interface ILocalTranscriptionService
{
    Task<TranscriptionResult> TranscribeAsync(
        TranscriptionRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface ILocalBackgroundRemovalService
{
    Task<BackgroundRemovalResult> RemoveBackgroundAsync(
        BackgroundRemovalRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface ILocalOcrService
{
    Task<OcrResult> ExtractTextAsync(
        OcrRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface ILocalImageUpscaleService
{
    Task<ImageUpscaleResult> UpscaleAsync(
        ImageUpscaleRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface ILocalAudioEnhanceService
{
    Task<AudioEnhanceResult> DenoiseAsync(
        AudioEnhanceRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default);
}

// ==================== v2.5 CAPTURE & SCREEN RECORDING INTERFACES ====================

public interface ICapturePresetRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CapturePreset>> GetAllAsync(CapturePresetType? presetType = null, CancellationToken cancellationToken = default);
    Task<CapturePreset?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
    Task UpsertAsync(CapturePreset preset, CancellationToken cancellationToken = default);
    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
}

public interface IScreenCaptureService
{
    IReadOnlyList<MonitorInfo> GetMonitors();
    CaptureRegion GetVirtualDesktopBounds();
    IReadOnlyList<WindowCaptureTarget> EnumerateVisibleWindows(int? excludeProcessId = null);
    WindowCaptureTarget? GetForegroundWindowTarget(int? excludeProcessId = null);
    Task<CaptureOperationResult> CaptureVirtualDesktopAsync(CancellationToken cancellationToken = default);
    Task<CaptureOperationResult> CaptureMonitorAsync(MonitorInfo monitor, CancellationToken cancellationToken = default);
    Task<CaptureOperationResult> CaptureRegionAsync(CaptureRegion region, CancellationToken cancellationToken = default);
    Task<CaptureOperationResult> CaptureWindowAsync(long windowHandle, CancellationToken cancellationToken = default);
    ColorSample? SamplePixelColor(int physicalX, int physicalY);
}

public interface IGlobalHotkeyService : IDisposable
{
    event EventHandler<HotkeyAction>? HotkeyPressed;
    bool IsActive { get; }
    IReadOnlyList<HotkeyRegistrationStatus> ApplyBindings(bool moduleEnabled, IEnumerable<HotkeyBinding> bindings);
    IReadOnlyList<HotkeyRegistrationStatus> GetCurrentStatuses();
    void UnregisterAll();
}

public interface IAnnotationRenderer
{
    CaptureExportResult RenderAndExport(CaptureImageBuffer source, CaptureExportRequest request);
    CaptureImageBuffer? RenderToBuffer(CaptureImageBuffer source, CaptureExportRequest request, bool includeBeautifulPreset = false);
    Task<CaptureExportResult> RenderAndSaveAsync(
        CaptureImageBuffer source,
        CaptureExportRequest request,
        string outputDirectory,
        string fileNameBase,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
        CancellationToken cancellationToken = default);
    Task<CaptureExportResult> RenderAndSaveToFileAsync(
        CaptureImageBuffer source,
        CaptureExportRequest request,
        string destinationFilePath,
        CancellationToken cancellationToken = default);
}

public interface IBeautifulScreenshotService
{
    IReadOnlyList<BeautifulScreenshotPreset> GetBuiltInPresets();
    CaptureImageBuffer ApplyPreset(CaptureImageBuffer source, BeautifulScreenshotPreset preset);
    Task<CaptureExportResult> ApplyPresetToFileAsync(
        string inputFilePath,
        BeautifulScreenshotPreset preset,
        CaptureOutputFormat format,
        int quality,
        bool stripMetadata,
        string outputDirectory,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
        CancellationToken cancellationToken = default);
}

public interface ICaptureOcrService
{
    Task<OcrResult> ExtractTextFromBufferAsync(
        CaptureImageBuffer buffer,
        IReadOnlyList<string>? languages = null,
        CancellationToken cancellationToken = default);
}

public interface IScrollingCaptureService
{
    Task<ScrollingCaptureResult> CaptureScrollingAsync(
        ScrollingCaptureRequest request,
        IProgress<ScrollingCaptureProgress>? progress = null,
        CancellationToken cancellationToken = default);
    CaptureImageBuffer StitchFrames(IReadOnlyList<CaptureImageBuffer> frames, int maxTotalHeightPx = 16384);
}

public interface IWasapiAudioCaptureService : IDisposable
{
    IReadOnlyList<AudioDeviceInfo> EnumerateOutputDevices();
    IReadOnlyList<AudioDeviceInfo> EnumerateInputDevices();
}

public interface IScreenRecorderService : IDisposable
{
    event EventHandler<ScreenRecordingTelemetry>? TelemetryUpdated;
    RecordingState CurrentState { get; }
    bool IsRecording => CurrentState is RecordingState.Countdown or RecordingState.Recording or RecordingState.Paused or RecordingState.Finalizing;
    Task<bool> Is120FpsSupportedAsync(MonitorInfo? targetMonitor, CancellationToken cancellationToken = default);
    Task<bool> StartAsync(ScreenRecordingRequest request, CancellationToken cancellationToken = default);
    void Pause();
    void Resume();
    Task<ScreenRecordingResult> StopAsync();
    Task<ScreenRecordingResult> CancelAsync();
}

// ==================== v3.0 AUTOMATIONS, WATCH FOLDERS, BOOKMARKS, SCHEDULER & BACKUP INTERFACES ====================

public interface IAutomationRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AutomationPipeline>> GetPipelinesAsync(CancellationToken cancellationToken = default);
    Task<AutomationPipeline?> GetPipelineByIdAsync(string id, CancellationToken cancellationToken = default);
    Task UpsertPipelineAsync(AutomationPipeline pipeline, CancellationToken cancellationToken = default);
    Task DeletePipelineAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AutomationRun>> GetRunsAsync(int limit = 100, CancellationToken cancellationToken = default);
    Task<AutomationRun?> GetRunByIdAsync(string id, CancellationToken cancellationToken = default);
    Task UpsertRunAsync(AutomationRun run, CancellationToken cancellationToken = default);
    Task DeleteRunAsync(string id, CancellationToken cancellationToken = default);
    Task ClearCompletedRunsAsync(CancellationToken cancellationToken = default);
}

public interface IWatchFolderRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WatchFolderRule>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<WatchFolderRule?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
    Task UpsertAsync(WatchFolderRule rule, CancellationToken cancellationToken = default);
    Task UpdateLastProcessedAsync(string id, DateTime processedUtc, CancellationToken cancellationToken = default);
    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
}

public interface IBookmarksRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BookmarkItem>> QueryAsync(
        string? search = null,
        string? folderTag = null,
        int limit = 500,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetFolderTagsAsync(CancellationToken cancellationToken = default);
    Task<BookmarkItem?> FindByUrlAsync(string url, CancellationToken cancellationToken = default);
    Task<BookmarkItem?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
    Task UpsertAsync(BookmarkItem bookmark, CancellationToken cancellationToken = default);
    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
    Task DeleteBatchAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default);
}

public interface IScheduledDownloadsRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ScheduledDownloadItem>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ScheduledDownloadItem>> GetDuePendingAsync(DateTime nowUtc, CancellationToken cancellationToken = default);
    Task<ScheduledDownloadItem?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
    Task UpsertAsync(ScheduledDownloadItem item, CancellationToken cancellationToken = default);
    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
}

public interface IAutomationEngine : IDisposable
{
    event EventHandler<AutomationRun>? RunAdded;
    event EventHandler<AutomationRun>? RunUpdated;
    event EventHandler<AutomationRun>? RunCompleted;
    event EventHandler<AutomationRun>? RunFailed;
    event EventHandler? PipelinesChanged;

    Task InitializeAsync(CancellationToken cancellationToken = default);
    IReadOnlyList<AutomationRun> GetRunsSnapshot();
    Task<IReadOnlyList<AutomationPipeline>> GetPipelinesAsync(CancellationToken cancellationToken = default);
    Task<AutomationPipeline> SavePipelineAsync(AutomationPipeline pipeline, CancellationToken cancellationToken = default);
    Task DeletePipelineAsync(string pipelineId, CancellationToken cancellationToken = default);
    IReadOnlyList<string> GetMissingOptionalComponents(AutomationPipeline pipeline);
    Task<AutomationRun> StartRunAsync(
        string pipelineId,
        string inputSource,
        string? outputDirectoryOverride = null,
        CancellationToken cancellationToken = default);
    Task<AutomationRun?> RetryFailedStepAsync(string runId, CancellationToken cancellationToken = default);
    Task CancelRunAsync(string runId);
    Task DeleteRunAsync(string runId, CancellationToken cancellationToken = default);
    Task ClearCompletedRunsAsync(CancellationToken cancellationToken = default);
    Task ShutdownAsync();
}

public interface IWatchFolderService : IDisposable
{
    event EventHandler? RulesChanged;
    event EventHandler<(WatchFolderRule Rule, string FilePath, AutomationRun Run)>? FileTriggered;

    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WatchFolderRule>> GetRulesAsync(CancellationToken cancellationToken = default);
    (bool IsValid, string? ErrorKey) ValidateRule(WatchFolderRule rule, AutomationPipeline? targetPipeline);
    Task<WatchFolderRule> SaveRuleAsync(WatchFolderRule rule, CancellationToken cancellationToken = default);
    Task SetRuleEnabledAsync(string ruleId, bool enabled, CancellationToken cancellationToken = default);
    Task DeleteRuleAsync(string ruleId, CancellationToken cancellationToken = default);
    void RegisterGeneratedOutputPath(string? filePath);
    bool IsGeneratedOutputPath(string? filePath);
    void StopAll();
}

public interface IDownloadSchedulerService : IDisposable
{
    event EventHandler? SchedulesChanged;
    event EventHandler<(ScheduledDownloadItem Item, DownloadJob Job)>? ScheduleTriggered;
    event EventHandler<PostQueueAction>? PostScheduleActionRequested;

    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ScheduledDownloadItem>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<ScheduledDownloadItem> ScheduleAsync(
        DownloadRequest request,
        DateTime scheduledForUtc,
        ScheduleRecurrence recurrence = ScheduleRecurrence.Once,
        PostQueueAction postQueueAction = PostQueueAction.None,
        int speedLimitKbps = 0,
        CancellationToken cancellationToken = default);
    Task<bool> RunNowAsync(string scheduleId, CancellationToken cancellationToken = default);
    Task CancelAsync(string scheduleId, CancellationToken cancellationToken = default);
    Task DeleteAsync(string scheduleId, CancellationToken cancellationToken = default);
    Task<int> ProcessDueSchedulesAsync(DateTime? utcNowOverride = null, CancellationToken cancellationToken = default);
}

public interface IBackupService
{
    Task ExportBackupAsync(
        string destinationPath,
        BackupSelectionOptions? selection = null,
        CancellationToken cancellationToken = default);
    Task<BackupInspectionResult> InspectBackupAsync(
        string sourcePath,
        CancellationToken cancellationToken = default);
    Task<BackupRestoreSummary> ImportBackupAsync(
        string sourcePath,
        BackupSelectionOptions? selection = null,
        CancellationToken cancellationToken = default);
}
