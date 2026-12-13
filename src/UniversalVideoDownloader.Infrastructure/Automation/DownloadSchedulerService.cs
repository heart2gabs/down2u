using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Automation;

/// <summary>
/// Local persistent download scheduler (v3.0).
/// Schedules individual or batch/bookmark downloads for a future time, honors speed limits and post-queue actions
/// (OpenFolder / SleepPc / ShutdownPc), recovers safely across app restarts, and never persists cookies.
/// </summary>
public sealed class DownloadSchedulerService : IDownloadSchedulerService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IScheduledDownloadsRepository _repo;
    private readonly IDownloadManager _downloadManager;
    private readonly ISettingsService _settingsService;
    private readonly IDiagnosticsLogger _logger;
    private readonly TimeSpan _pollInterval;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly ConcurrentDictionary<string, PostQueueAction> _trackedJobPostActions = new(StringComparer.Ordinal);
    private Timer? _timer;
    private bool _disposed;

    public event EventHandler? SchedulesChanged;
    public event EventHandler<(ScheduledDownloadItem Item, DownloadJob Job)>? ScheduleTriggered;
    public event EventHandler<PostQueueAction>? PostScheduleActionRequested;

    public DownloadSchedulerService(
        IScheduledDownloadsRepository repo,
        IDownloadManager downloadManager,
        ISettingsService settingsService,
        IDiagnosticsLogger logger,
        TimeSpan? pollInterval = null)
    {
        _repo = repo;
        _downloadManager = downloadManager;
        _settingsService = settingsService;
        _logger = logger;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(15);

        _downloadManager.JobCompleted += OnDownloadManagerJobTerminal;
        _downloadManager.JobFailed += OnDownloadManagerJobTerminal;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _repo.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await ProcessDueSchedulesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!_disposed && _pollInterval > TimeSpan.Zero)
        {
            _timer = new Timer(_ => _ = ProcessDueSchedulesAsync(), null, _pollInterval, _pollInterval);
        }
    }

    public Task<IReadOnlyList<ScheduledDownloadItem>> GetAllAsync(CancellationToken cancellationToken = default) =>
        _repo.GetAllAsync(cancellationToken);

    public async Task<ScheduledDownloadItem> ScheduleAsync(
        DownloadRequest request,
        DateTime scheduledForUtc,
        ScheduleRecurrence recurrence = ScheduleRecurrence.Once,
        PostQueueAction postQueueAction = PostQueueAction.None,
        int speedLimitKbps = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var urlCheck = UrlValidator.Validate(request.Url);
        if (!urlCheck.IsValid || urlCheck.NormalizedUri is null)
            throw new ArgumentException($"Invalid URL for scheduled download: {urlCheck.ErrorReason}", nameof(request));

        // Security invariant: strip any ephemeral cookie before serializing to SQLite
        var sanitizedRequest = CloneWithoutCredentials(request, urlCheck.NormalizedUri.AbsoluteUri, speedLimitKbps);
        var item = new ScheduledDownloadItem
        {
            Title = string.IsNullOrWhiteSpace(sanitizedRequest.Title) ? urlCheck.NormalizedUri.Host : sanitizedRequest.Title,
            Url = urlCheck.NormalizedUri.AbsoluteUri,
            RequestJson = JsonSerializer.Serialize(sanitizedRequest, JsonOptions),
            ScheduledForUtc = scheduledForUtc.ToUniversalTime(),
            Recurrence = recurrence,
            PostQueueAction = postQueueAction,
            SpeedLimitKbps = Math.Max(0, speedLimitKbps),
            Status = ScheduledDownloadStatus.Pending,
            CreatedAtUtc = DateTime.UtcNow
        };

        await _repo.UpsertAsync(item, cancellationToken).ConfigureAwait(false);
        SchedulesChanged?.Invoke(this, EventArgs.Empty);
        return item;
    }

    public async Task<bool> RunNowAsync(string scheduleId, CancellationToken cancellationToken = default)
    {
        var item = await _repo.GetByIdAsync(scheduleId, cancellationToken).ConfigureAwait(false);
        if (item is null)
            return false;

        await TriggerItemAsync(item, DateTime.UtcNow, cancellationToken).ConfigureAwait(false);
        SchedulesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task CancelAsync(string scheduleId, CancellationToken cancellationToken = default)
    {
        var item = await _repo.GetByIdAsync(scheduleId, cancellationToken).ConfigureAwait(false);
        if (item is null)
            return;

        item.Status = ScheduledDownloadStatus.Cancelled;
        await _repo.UpsertAsync(item, cancellationToken).ConfigureAwait(false);
        SchedulesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task DeleteAsync(string scheduleId, CancellationToken cancellationToken = default)
    {
        await _repo.DeleteAsync(scheduleId, cancellationToken).ConfigureAwait(false);
        SchedulesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<int> ProcessDueSchedulesAsync(DateTime? utcNowOverride = null, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return 0;

        if (!await _tickGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return 0;

        try
        {
            var nowUtc = (utcNowOverride ?? DateTime.UtcNow).ToUniversalTime();
            var due = await _repo.GetDuePendingAsync(nowUtc, cancellationToken).ConfigureAwait(false);
            if (due.Count == 0)
                return 0;

            var triggeredCount = 0;
            foreach (var item in due)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await TriggerItemAsync(item, nowUtc, cancellationToken).ConfigureAwait(false);
                triggeredCount++;
            }

            if (triggeredCount > 0)
                SchedulesChanged?.Invoke(this, EventArgs.Empty);

            return triggeredCount;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warn("Scheduler", $"Failed processing due schedules: {ex.Message}");
            return 0;
        }
        finally
        {
            _tickGate.Release();
        }
    }

    private async Task TriggerItemAsync(ScheduledDownloadItem item, DateTime nowUtc, CancellationToken ct)
    {
        try
        {
            var request = JsonSerializer.Deserialize<DownloadRequest>(item.RequestJson, JsonOptions);
            if (request is null || string.IsNullOrWhiteSpace(request.Url))
                throw new InvalidDataException("Scheduled download request payload is invalid.");

            var effectiveSpeed = item.SpeedLimitKbps > 0
                ? item.SpeedLimitKbps
                : request.SpeedLimitKbps > 0 ? request.SpeedLimitKbps : _settingsService.Current.SpeedLimitKbps;

            var effectiveRequest = CloneWithoutCredentials(request, request.Url, effectiveSpeed);
            var job = await _downloadManager.EnqueueAsync(effectiveRequest, ct).ConfigureAwait(false);

            if (item.PostQueueAction != PostQueueAction.None)
            {
                _trackedJobPostActions[job.Id] = item.PostQueueAction;
            }

            item.LastRunUtc = nowUtc;
            item.ErrorMessage = null;

            if (item.Recurrence == ScheduleRecurrence.Once)
            {
                item.Status = ScheduledDownloadStatus.Triggered;
            }
            else
            {
                var next = item.ScheduledForUtc.ToUniversalTime();
                var step = item.Recurrence == ScheduleRecurrence.Weekly ? TimeSpan.FromDays(7) : TimeSpan.FromDays(1);
                while (next <= nowUtc)
                    next = next.Add(step);
                item.ScheduledForUtc = next;
                item.Status = ScheduledDownloadStatus.Pending;
            }

            await _repo.UpsertAsync(item, ct).ConfigureAwait(false);
            ScheduleTriggered?.Invoke(this, (item, job));
        }
        catch (Exception ex)
        {
            _logger.Warn("Scheduler", $"Scheduled download {item.Id} failed to trigger: {ex.Message}");
            item.Status = ScheduledDownloadStatus.Failed;
            item.ErrorMessage = ex.Message;
            item.LastRunUtc = nowUtc;
            await _repo.UpsertAsync(item, ct).ConfigureAwait(false);
        }
    }

    private void OnDownloadManagerJobTerminal(object? sender, DownloadJob job)
    {
        if (!_trackedJobPostActions.TryRemove(job.Id, out var postAction) || postAction == PostQueueAction.None)
            return;

        // Fire post-queue action only when no other downloads remain active in the queue
        var snapshot = _downloadManager.GetSnapshot();
        var anyActive = snapshot.Any(j =>
            !string.Equals(j.Id, job.Id, StringComparison.Ordinal) &&
            j.Status is DownloadStatus.Queued or DownloadStatus.Analyzing or DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Converting);

        if (!anyActive)
        {
            PostScheduleActionRequested?.Invoke(this, postAction);
        }
    }

    private static DownloadRequest CloneWithoutCredentials(DownloadRequest src, string normalizedUrl, int speedLimitKbps) => new()
    {
        Url = normalizedUrl,
        Title = src.Title,
        Author = src.Author,
        PlatformId = src.PlatformId,
        PlatformName = src.PlatformName,
        ThumbnailUrl = src.ThumbnailUrl,
        MediaId = src.MediaId,
        UploadDate = src.UploadDate,
        Duration = src.Duration,
        MediaKind = src.MediaKind,
        DirectMediaUrl = src.DirectMediaUrl,
        DirectMediaExtension = src.DirectMediaExtension,
        Mode = src.Mode,
        VideoQuality = src.VideoQuality,
        VideoContainer = src.VideoContainer,
        AudioFormat = src.AudioFormat,
        AudioBitrate = src.AudioBitrate,
        PreserveOriginalAudioQuality = src.PreserveOriginalAudioQuality,
        AudioSampleRate = src.AudioSampleRate,
        AudioChannels = src.AudioChannels,
        AudioVbrQuality = src.AudioVbrQuality,
        NormalizeAudio = src.NormalizeAudio,
        LoudnessTargetLufs = src.LoudnessTargetLufs,
        SaveLyrics = src.SaveLyrics,
        CodecPreference = src.CodecPreference,
        AudioLanguage = src.AudioLanguage,
        EmbedAudioCoverArt = src.EmbedAudioCoverArt,
        PreferWatermarkFree = src.PreferWatermarkFree,
        DownloadSubtitles = src.DownloadSubtitles,
        SubtitleLanguages = src.SubtitleLanguages,
        EmbedSubtitles = src.EmbedSubtitles,
        SubtitleFormat = src.SubtitleFormat,
        DownloadThumbnail = src.DownloadThumbnail,
        ThumbnailFormat = src.ThumbnailFormat,
        PreserveMetadata = src.PreserveMetadata,
        ClipStartSeconds = src.ClipStartSeconds,
        ClipEndSeconds = src.ClipEndSeconds,
        OutputDirectory = string.IsNullOrWhiteSpace(src.OutputDirectory) ? AppSettings.GetDefaultDownloadsFolder() : src.OutputDirectory,
        OrganizeByPlatform = src.OrganizeByPlatform,
        OrganizeByAuthor = src.OrganizeByAuthor,
        OrganizeByAlbum = src.OrganizeByAlbum,
        OrganizeByDate = src.OrganizeByDate,
        CreatePlaylistSubfolder = src.CreatePlaylistSubfolder,
        PlaylistTitle = src.PlaylistTitle,
        Album = src.Album,
        FilenameTemplate = src.FilenameTemplate,
        DuplicatePolicy = src.DuplicatePolicy,
        SpeedLimitKbps = Math.Max(0, speedLimitKbps),
        HardwareAcceleration = src.HardwareAcceleration,
        FormatSelectorOverride = src.FormatSelectorOverride,
        RequiresConversion = src.RequiresConversion,
        QualityLabel = src.QualityLabel,
        FormatLabel = src.FormatLabel,
        CodecLabel = src.CodecLabel,
        EstimatedBytes = src.EstimatedBytes,
        ExtractorHint = src.ExtractorHint,
        NeedsPreAnalysis = src.NeedsPreAnalysis,
        TargetImageFormat = src.TargetImageFormat,
        ImageQuality = src.ImageQuality,
        PreserveImageMetadata = src.PreserveImageMetadata,
        ExportGalleryAsZip = src.ExportGalleryAsZip,
        KeepFilesAfterZip = src.KeepFilesAfterZip,
        IsHlsStream = src.IsHlsStream,
        RefererUrl = src.RefererUrl,
        RequestContext = src.RequestContext?.WithoutCookie()
    };

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _downloadManager.JobCompleted -= OnDownloadManagerJobTerminal;
        _downloadManager.JobFailed -= OnDownloadManagerJobTerminal;
        try { _timer?.Dispose(); } catch { }
        _timer = null;
        _tickGate.Dispose();
    }
}
