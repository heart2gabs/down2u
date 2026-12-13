using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.Downloads;

public sealed class DownloadManager : IDownloadManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly TimeSpan HttpHeadersTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HttpChunkReadTimeout = TimeSpan.FromSeconds(45);
    private const long MaxThumbnailDownloadBytes = 25L * 1024 * 1024;

    private readonly IDownloadQueueRepository _queueRepo;
    private readonly IHistoryRepository _historyRepo;
    private readonly ISettingsService _settingsService;
    private readonly DependencyManager _dependencies;
    private readonly IHardwareAccelerationDetector _hwDetector;
    private readonly IThumbnailCache _thumbnailCache;
    private readonly ProcessRunner _runner;
    private readonly HttpClient _http;
    private readonly IDiagnosticsLogger _logger;
    private readonly IMediaAnalysisService? _analysisService;
    private readonly ILocalImageProcessingService? _imageProcessor;
    private readonly IAudioMetadataService? _audioMetadataService;
    private readonly IRssSubscriptionService? _rssSubscriptionService;

    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new();
    private readonly ConcurrentDictionary<string, JobControl> _activeControls = new();
    private readonly ConcurrentDictionary<string, byte> _reservedOutputPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _packagedCollectionGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, JobTempArtifacts> _jobArtifacts = new(StringComparer.Ordinal);
    // Ephemeral in-memory cookie storage (NEVER persisted to SQLite RequestJson or logs; cleared on completion/cancel/shutdown)
    private readonly ConcurrentDictionary<string, string> _ephemeralCookies = new(StringComparer.Ordinal);
    private readonly object _schedulerLock = new();
    private readonly object _pathReservationLock = new();
    private readonly object _jobStateLock = new();

    private int _activeCount;
    private int _maxConcurrent = 3;
    private int _autoRetries = 2;
    private volatile bool _shuttingDown;

    public event EventHandler<DownloadJob>? JobAdded;
    public event EventHandler<DownloadJob>? JobUpdated;
    public event EventHandler<DownloadJob>? JobRemoved;
    public event EventHandler<DownloadJob>? JobCompleted;
    public event EventHandler<DownloadJob>? JobFailed;
    public event EventHandler<(string CollectionGroupId, string ZipPath, int FileCount)>? GalleryZipCompleted;

    public DownloadManager(
        IDownloadQueueRepository queueRepo,
        IHistoryRepository historyRepo,
        ISettingsService settingsService,
        DependencyManager dependencies,
        IHardwareAccelerationDetector hwDetector,
        IThumbnailCache thumbnailCache,
        ProcessRunner runner,
        HttpClient httpClient,
        IDiagnosticsLogger logger,
        IMediaAnalysisService? analysisService = null,
        ILocalImageProcessingService? imageProcessor = null,
        IAudioMetadataService? audioMetadataService = null,
        IRssSubscriptionService? rssSubscriptionService = null)
    {
        _queueRepo = queueRepo;
        _historyRepo = historyRepo;
        _settingsService = settingsService;
        _dependencies = dependencies;
        _hwDetector = hwDetector;
        _thumbnailCache = thumbnailCache;
        _runner = runner;
        _http = httpClient;
        _logger = logger;
        _analysisService = analysisService;
        _imageProcessor = imageProcessor;
        _audioMetadataService = audioMetadataService;
        _rssSubscriptionService = rssSubscriptionService;

        ApplySettings(settingsService.Current);
    }

    public void ApplySettings(AppSettings settings)
    {
        _maxConcurrent = Math.Clamp(settings.MaxConcurrentDownloads, 1, 10);
        _autoRetries = Math.Clamp(settings.AutoRetryAttempts, 0, 5);
        SchedulePendingJobs();
    }

    public IReadOnlyList<DownloadJob> GetSnapshot()
    {
        lock (_jobStateLock)
        {
            return _jobs.Values
                .OrderByDescending(j => j.Status == DownloadStatus.Queued ? j.Priority : 0)
                .ThenByDescending(j => j.CreatedAtUtc)
                .Select(j => j.CloneSnapshot())
                .ToList();
        }
    }

    public async Task InitializeAndRestoreQueueAsync(CancellationToken cancellationToken = default)
    {
        await _queueRepo.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _historyRepo.InitializeAsync(cancellationToken).ConfigureAwait(false);

        var savedJobs = await _queueRepo.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in savedJobs)
        {
            // Recover jobs that were mid-flight when app exited into Paused state so user can resume safely
            if (job.Status is DownloadStatus.Downloading or DownloadStatus.Analyzing or DownloadStatus.Merging or DownloadStatus.Converting)
            {
                job.Status = DownloadStatus.Paused;
                job.SpeedBytesPerSecond = 0;
                job.EtaSeconds = null;
                job.UpdatedAtUtc = DateTime.UtcNow;
                await _queueRepo.UpsertAsync(job, cancellationToken).ConfigureAwait(false);
            }

            if (job.Status is DownloadStatus.Paused or DownloadStatus.Failed)
            {
                RegisterExistingStagingDirectoryIfPresent(job);
            }

            _jobs[job.Id] = job;
        }

        _logger.Info("DownloadManager", $"Restored {savedJobs.Count} persisted download job(s).");
        SchedulePendingJobs();
    }

    public async Task<DownloadJob> EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        var ext = ResolveExpectedExtension(request);
        var effectiveTemplate = ResolveEffectiveFilenameTemplate(request);
        var baseName = FilenameSanitizer.BuildBaseFileName(
            effectiveTemplate,
            request.Title,
            request.Author,
            request.PlatformName,
            request.QualityLabel,
            request.MediaId,
            request.UploadDate,
            request.PlaylistTitle,
            request.TrackNumber ?? request.PlaylistIndex,
            request.TrackCount ?? request.PlaylistCount,
            request.Album);

        if (request.HasClipRange && request.Mode is DownloadMode.QuickMp4 or DownloadMode.Video or DownloadMode.AudioOnly)
        {
            var clipTag = ByteFormatter.FormatClipFilenameTag(request.ClipStartSeconds, request.ClipEndSeconds);
            baseName = FilenameSanitizer.SanitizeSegment($"{baseName} [{clipTag}]", baseName, 150);
        }

        var targetDir = FilenameSanitizer.ResolveTargetDirectory(
            request.OutputDirectory,
            request.OrganizeByPlatform,
            request.PlatformName,
            request.CreatePlaylistSubfolder ? request.PlaylistTitle : null,
            request.OrganizeByAuthor,
            request.Author,
            request.OrganizeByAlbum,
            request.Album ?? request.PlaylistTitle,
            request.OrganizeByDate,
            request.UploadDate);

        var thumbTask = _thumbnailCache.GetOrDownloadAsync(request.ThumbnailUrl, cancellationToken);
        var localThumb = thumbTask.IsCompletedSuccessfully ? thumbTask.Result : null;

        var qualityLabel = request.Mode switch
        {
            DownloadMode.ThumbnailOnly => "Thumbnail",
            DownloadMode.SubtitlesOnly => "Subtitles",
            _ => string.IsNullOrWhiteSpace(request.QualityLabel) ? "Best" : request.QualityLabel
        };

        if (request.HasClipRange && request.Mode is DownloadMode.QuickMp4 or DownloadMode.Video or DownloadMode.AudioOnly)
        {
            var fromLbl = ByteFormatter.FormatTimestamp(request.ClipStartSeconds ?? 0);
            var toLbl = request.ClipEndSeconds.HasValue ? ByteFormatter.FormatTimestamp(request.ClipEndSeconds.Value) : "end";
            qualityLabel = $"{qualityLabel} · {fromLbl}–{toLbl}";
        }

        var job = new DownloadJob
        {
            Url = request.Url,
            Title = string.IsNullOrWhiteSpace(request.Title) ? request.Url : request.Title,
            Author = request.Author,
            PlatformId = request.PlatformId,
            PlatformName = request.PlatformName,
            ThumbnailUrl = request.ThumbnailUrl,
            LocalThumbnailPath = localThumb,
            FileName = $"{baseName}.{ext}",
            OutputFilePath = Path.Combine(targetDir, $"{baseName}.{ext}"),
            QualityLabel = qualityLabel,
            FormatLabel = string.IsNullOrWhiteSpace(request.FormatLabel) ? ext.ToUpperInvariant() : request.FormatLabel,
            CodecLabel = request.CodecLabel,
            MediaKind = ResolveEffectiveMediaKind(request),
            CollectionGroupId = request.CollectionGroupId,
            Status = DownloadStatus.Queued,
            TotalBytes = request.EstimatedBytes,
            RequiresConversion = request.RequiresConversion,
            RequestJson = SerializeRequestWithoutCredentials(request)
        };

        if (!string.IsNullOrWhiteSpace(request.RequestContext?.Cookie))
        {
            var check = MediaRequestContextValidator.Validate(request.RequestContext);
            if (check.IsValid && !string.IsNullOrWhiteSpace(check.SanitizedContext?.Cookie))
            {
                _ephemeralCookies[job.Id] = check.SanitizedContext.Cookie;
            }
        }

        _jobs[job.Id] = job;
        await _queueRepo.UpsertAsync(job, cancellationToken).ConfigureAwait(false);
        JobAdded?.Invoke(this, SnapshotJob(job));

        if (!thumbTask.IsCompleted && !string.IsNullOrWhiteSpace(request.ThumbnailUrl))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var fetched = await thumbTask.ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(fetched) && _jobs.ContainsKey(job.Id))
                    {
                        lock (_jobStateLock) { job.LocalThumbnailPath = fetched; }
                        await PersistAndNotifyAsync(job).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Non-fatal thumbnail prefetch
                }
            });
        }

        SchedulePendingJobs();
        return SnapshotJob(job);
    }

    public async Task<IReadOnlyList<DownloadJob>> EnqueueBatchAsync(
        IEnumerable<DownloadRequest> requests,
        CancellationToken cancellationToken = default)
    {
        var added = new List<DownloadJob>();
        foreach (var req in requests)
        {
            added.Add(await EnqueueAsync(req, cancellationToken).ConfigureAwait(false));
        }
        return added;
    }

    public async Task PauseAsync(string jobId)
    {
        DownloadJob? jobToPersist = null;
        lock (_schedulerLock)
        {
            if (!_jobs.TryGetValue(jobId, out var job))
                return;

            if (_activeControls.TryGetValue(jobId, out var ctrl))
            {
                ctrl.PauseRequested = true;
                ctrl.SafeCancel();
                return;
            }

            lock (_jobStateLock)
            {
                if (job.Status == DownloadStatus.Queued)
                {
                    job.Status = DownloadStatus.Paused;
                    job.SpeedBytesPerSecond = 0;
                    job.EtaSeconds = null;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                    jobToPersist = job;
                }
            }
        }

        if (jobToPersist is not null)
        {
            await PersistAndNotifyAsync(jobToPersist).ConfigureAwait(false);
        }
    }

    public async Task ResumeAsync(string jobId)
    {
        DownloadJob? jobToPersist = null;
        lock (_schedulerLock)
        {
            if (!_jobs.TryGetValue(jobId, out var job))
                return;

            if (_activeControls.ContainsKey(jobId))
                return;

            lock (_jobStateLock)
            {
                if (job.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Cancelled)
                {
                    job.Status = DownloadStatus.Queued;
                    job.ErrorKind = DownloadErrorKind.None;
                    job.ErrorMessage = null;
                    job.ErrorTechnicalDetails = null;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                    jobToPersist = job;
                }
            }
        }

        if (jobToPersist is not null)
        {
            await PersistAndNotifyAsync(jobToPersist).ConfigureAwait(false);
            SchedulePendingJobs();
        }
    }

    public async Task CancelAsync(string jobId)
    {
        DownloadJob? jobToPersist = null;
        lock (_schedulerLock)
        {
            if (!_jobs.TryGetValue(jobId, out var job))
                return;

            if (_activeControls.TryGetValue(jobId, out var ctrl))
            {
                ctrl.CancelRequested = true;
                ctrl.SafeCancel();
                return;
            }

            lock (_jobStateLock)
            {
                if (job.Status is DownloadStatus.Queued or DownloadStatus.Paused)
                {
                    job.Status = DownloadStatus.Cancelled;
                    job.SpeedBytesPerSecond = 0;
                    job.EtaSeconds = null;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                    jobToPersist = job;
                }
            }
        }

        if (jobToPersist is not null)
        {
            // Clean ONLY temp artifacts owned by this job (a Queued job has none; never scan targetDir by prefix)
            _ephemeralCookies.TryRemove(jobId, out _);
            CleanupJobArtifacts(jobId);
            await PersistAndNotifyAsync(jobToPersist).ConfigureAwait(false);
            var cancelledReq = DeserializeRequest(jobToPersist);
            if (cancelledReq.ExportGalleryAsZip && !string.IsNullOrWhiteSpace(cancelledReq.CollectionGroupId))
                await TryFinalizeCollectionZipAsync(cancelledReq).ConfigureAwait(false);
        }
    }

    public async Task RetryAsync(string jobId)
    {
        DownloadJob? jobToPersist = null;
        lock (_schedulerLock)
        {
            if (!_jobs.TryGetValue(jobId, out var job))
                return;

            if (_activeControls.ContainsKey(jobId))
                return;

            lock (_jobStateLock)
            {
                job.Status = DownloadStatus.Queued;
                job.ProgressPercent = 0;
                job.DownloadedBytes = 0;
                job.SpeedBytesPerSecond = 0;
                job.EtaSeconds = null;
                job.RetryCount = 0;
                job.ErrorKind = DownloadErrorKind.None;
                job.ErrorMessage = null;
                job.ErrorTechnicalDetails = null;
                job.UpdatedAtUtc = DateTime.UtcNow;
                jobToPersist = job;
            }
        }

        if (jobToPersist is not null)
        {
            await PersistAndNotifyAsync(jobToPersist).ConfigureAwait(false);
            SchedulePendingJobs();
        }
    }

    public async Task RetryAllFailedAsync()
    {
        List<string> failedIds;
        lock (_jobStateLock)
        {
            failedIds = _jobs.Values
                .Where(j => j.Status == DownloadStatus.Failed)
                .OrderBy(j => j.CreatedAtUtc)
                .Select(j => j.Id)
                .ToList();
        }

        foreach (var id in failedIds)
            await RetryAsync(id).ConfigureAwait(false);
    }

    public async Task MoveToTopAsync(string jobId)
    {
        DownloadJob? jobToPersist = null;
        lock (_schedulerLock)
        {
            if (!_jobs.TryGetValue(jobId, out var job))
                return;

            if (_activeControls.ContainsKey(jobId))
                return;

            lock (_jobStateLock)
            {
                if (job.Status != DownloadStatus.Queued)
                    return;

                var maxPriority = _jobs.Values
                    .Where(j => j.Status == DownloadStatus.Queued)
                    .Select(j => j.Priority)
                    .DefaultIfEmpty(0)
                    .Max();

                if (job.Priority <= maxPriority)
                {
                    job.Priority = maxPriority + 1;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                    jobToPersist = job;
                }
            }
        }

        if (jobToPersist is not null)
        {
            await PersistAndNotifyAsync(jobToPersist).ConfigureAwait(false);
        }
    }

    public async Task PauseAllAsync()
    {
        List<string> targets;
        lock (_jobStateLock)
        {
            targets = _jobs.Values
                .Where(j => j.Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Analyzing)
                .Select(j => j.Id)
                .ToList();
        }

        foreach (var id in targets)
            await PauseAsync(id).ConfigureAwait(false);
    }

    public async Task ResumeAllAsync()
    {
        List<string> targets;
        lock (_jobStateLock)
        {
            targets = _jobs.Values
                .Where(j => j.Status == DownloadStatus.Paused)
                .Select(j => j.Id)
                .ToList();
        }

        foreach (var id in targets)
            await ResumeAsync(id).ConfigureAwait(false);
    }

    public async Task RemoveAsync(string jobId)
    {
        DownloadJob? removedJob;
        var wasActive = false;
        lock (_schedulerLock)
        {
            _jobs.TryRemove(jobId, out removedJob);
            if (_activeControls.TryGetValue(jobId, out var ctrl))
            {
                wasActive = true;
                ctrl.RemoveRequested = true;
                ctrl.CancelRequested = true;
                ctrl.SafeCancel();
            }
        }

        if (removedJob is not null)
        {
            _ephemeralCookies.TryRemove(jobId, out _);
            if (!wasActive && removedJob.Status != DownloadStatus.Completed)
            {
                CleanupJobArtifacts(jobId);
            }

            await _queueRepo.DeleteAsync(jobId).ConfigureAwait(false);
            JobRemoved?.Invoke(this, SnapshotJob(removedJob));
        }
    }

    public async Task ClearCompletedAsync()
    {
        List<DownloadJob> completed;
        lock (_jobStateLock)
        {
            completed = _jobs.Values.Where(j => j.Status is DownloadStatus.Completed or DownloadStatus.Cancelled).ToList();
        }

        foreach (var job in completed)
        {
            if (_jobs.TryRemove(job.Id, out _))
            {
                await _queueRepo.DeleteAsync(job.Id).ConfigureAwait(false);
                JobRemoved?.Invoke(this, SnapshotJob(job));
            }
        }
    }

    public async Task ShutdownAsync()
    {
        _shuttingDown = true;
        _ephemeralCookies.Clear();
        lock (_schedulerLock)
        {
            foreach (var kv in _activeControls)
            {
                kv.Value.PauseRequested = true;
                kv.Value.SafeCancel();
            }
        }

        // Wait briefly for processes to terminate & persist Paused state
        var sw = Stopwatch.StartNew();
        while (!_activeControls.IsEmpty && sw.ElapsedMilliseconds < 2500)
        {
            await Task.Delay(50).ConfigureAwait(false);
        }

        foreach (var job in _jobs.Values)
        {
            try { await _queueRepo.UpsertAsync(SnapshotJob(job)).ConfigureAwait(false); } catch { }
        }
    }

    private void SchedulePendingJobs()
    {
        if (_shuttingDown) return;

        List<(DownloadJob Job, JobControl Control)> toStart = [];
        lock (_schedulerLock)
        {
            while (_activeCount < _maxConcurrent)
            {
                DownloadJob? next;
                lock (_jobStateLock)
                {
                    next = _jobs.Values
                        .Where(j => j.Status == DownloadStatus.Queued && !_activeControls.ContainsKey(j.Id))
                        .OrderByDescending(j => j.Priority)
                        .ThenBy(j => j.CreatedAtUtc)
                        .FirstOrDefault();
                }

                if (next is null)
                    break;

                var control = new JobControl();
                if (!_activeControls.TryAdd(next.Id, control))
                    break;

                _activeCount++;
                lock (_jobStateLock)
                {
                    next.Status = DownloadStatus.Downloading;
                    next.UpdatedAtUtc = DateTime.UtcNow;
                }
                toStart.Add((next, control));
            }
        }

        foreach (var (job, control) in toStart)
        {
            _ = Task.Run(() => ExecuteJobAsync(job, control));
        }
    }

    private async Task ExecuteJobAsync(DownloadJob job, JobControl control)
    {
        string? reservedPath = null;
        try
        {
            var request = DeserializeRequest(job);

            // Resolve real metadata, formats, and custom extractors for batch-enqueued URLs (P1-09)
            if (request.NeedsPreAnalysis && _analysisService is not null)
            {
                request = await PreAnalyzeBatchJobAsync(job, request, control.Token).ConfigureAwait(false);
            }

            var targetDir = FilenameSanitizer.ResolveTargetDirectory(
                request.OutputDirectory,
                request.OrganizeByPlatform,
                request.PlatformName,
                request.CreatePlaylistSubfolder ? request.PlaylistTitle : null,
                request.OrganizeByAuthor,
                request.Author,
                request.OrganizeByAlbum,
                request.Album ?? request.PlaylistTitle,
                request.OrganizeByDate,
                request.UploadDate);
            Directory.CreateDirectory(targetDir);

            // Pre-flight disk space check (accounting for merge/conversion 2x factor + concurrent active jobs)
            CheckDiskSpaceOrThrow(targetDir, request, job.Id);

            var expectedExt = ResolveExpectedExtension(request);
            var baseName = Path.GetFileNameWithoutExtension(job.FileName);
            if (string.IsNullOrWhiteSpace(baseName) || request.NeedsPreAnalysis)
            {
                baseName = FilenameSanitizer.BuildBaseFileName(
                    ResolveEffectiveFilenameTemplate(request),
                    request.Title,
                    request.Author,
                    request.PlatformName,
                    request.QualityLabel,
                    request.MediaId,
                    request.UploadDate,
                    request.PlaylistTitle,
                    request.TrackNumber ?? request.PlaylistIndex,
                    request.TrackCount ?? request.PlaylistCount,
                    request.Album);
                if (request.HasClipRange && request.Mode is DownloadMode.QuickMp4 or DownloadMode.Video or DownloadMode.AudioOnly)
                {
                    var clipTag = ByteFormatter.FormatClipFilenameTag(request.ClipStartSeconds, request.ClipEndSeconds);
                    baseName = FilenameSanitizer.SanitizeSegment($"{baseName} [{clipTag}]", baseName, 150);
                }
            }

            string resolvedPath;
            bool skipped;
            lock (_pathReservationLock)
            {
                (resolvedPath, skipped) = FilenameSanitizer.ResolveUniqueFilePath(
                    targetDir,
                    baseName,
                    expectedExt,
                    request.DuplicatePolicy,
                    path => File.Exists(path) || _reservedOutputPaths.ContainsKey(path));

                if (!skipped)
                {
                    reservedPath = resolvedPath;
                    _reservedOutputPaths[reservedPath] = 0;
                }
            }

            if (skipped)
            {
                lock (_jobStateLock)
                {
                    job.Status = DownloadStatus.Failed;
                    job.ErrorKind = DownloadErrorKind.DuplicateFile;
                    job.ErrorMessage = "Error_DuplicateFile";
                    job.ErrorTechnicalDetails = $"Skipped because file already exists: {Path.GetFileName(resolvedPath)}";
                    job.UpdatedAtUtc = DateTime.UtcNow;
                }
                await PersistAndNotifyAsync(job).ConfigureAwait(false);
                if (_jobs.ContainsKey(job.Id))
                    JobFailed?.Invoke(this, SnapshotJob(job));
                return;
            }

            lock (_jobStateLock)
            {
                job.OutputFilePath = resolvedPath;
                job.FileName = Path.GetFileName(resolvedPath);
                job.UpdatedAtUtc = DateTime.UtcNow;
            }
            await PersistAndNotifyAsync(job).ConfigureAwait(false);

            var workDir = EnsureJobStagingDirectory(targetDir, job.Id);

            StagedJobOutput stagedOutput;
            if (request.Mode == DownloadMode.ThumbnailOnly)
            {
                stagedOutput = await ExecuteThumbnailOnlyDownloadAsync(job, request, resolvedPath, workDir, control.Token).ConfigureAwait(false);
            }
            else if (request.Mode == DownloadMode.SubtitlesOnly)
            {
                stagedOutput = await ExecuteSubtitlesOnlyDownloadAsync(job, request, resolvedPath, workDir, control.Token).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(request.DirectMediaUrl))
            {
                stagedOutput = await ExecuteDirectHttpDownloadAsync(job, request, resolvedPath, workDir, control.Token).ConfigureAwait(false);
            }
            else
            {
                stagedOutput = await ExecuteYtDlpDownloadAsync(job, request, resolvedPath, workDir, control.Token).ConfigureAwait(false);
            }

            var stagedMediaPath = stagedOutput.StagedMediaPath;
            if (request.Mode == DownloadMode.AudioOnly && File.Exists(stagedMediaPath))
            {
                stagedMediaPath = await PostProcessStagedAudioAsync(
                    job,
                    request,
                    stagedMediaPath,
                    workDir,
                    stagedOutput.AudioAlreadyNormalized,
                    control.Token).ConfigureAwait(false);
            }

            var finalFilePath = PromotePrimaryOutput(stagedMediaPath, targetDir, resolvedPath, request.DuplicatePolicy);
            var finalBaseName = Path.GetFileNameWithoutExtension(finalFilePath);

            if (request.Mode == DownloadMode.AudioOnly && request.SaveLyrics)
            {
                await SaveLyricsSidecarAsync(
                    request,
                    workDir,
                    stagedOutput.StagedSubtitles,
                    targetDir,
                    finalBaseName,
                    control.Token).ConfigureAwait(false);
            }

            if (request.DownloadSubtitles && stagedOutput.StagedSubtitles.Count > 0)
            {
                PromoteStagedSubtitles(stagedOutput.StagedSubtitles, workDir, targetDir, finalBaseName, request.DuplicatePolicy);
            }

            if (request.DownloadThumbnail && stagedOutput.StagedThumbnails.Count > 0)
            {
                PromoteStagedThumbnails(stagedOutput.StagedThumbnails, workDir, targetDir, finalBaseName, request.DuplicatePolicy);
            }

            CleanupJobArtifacts(job.Id);

            long finalSize = File.Exists(finalFilePath) ? new FileInfo(finalFilePath).Length : job.DownloadedBytes;
            var effectiveKind = ResolveEffectiveMediaKind(request);
            string? measuredDeliveredResolution = null;
            if ((effectiveKind == MediaKind.Image || request.Mode is DownloadMode.ImageOrCarousel or DownloadMode.ThumbnailOnly) &&
                LocalImageProcessingService.TryMeasureDeliveredImageDimensions(finalFilePath, out var actualImgW, out var actualImgH))
            {
                measuredDeliveredResolution = $"{actualImgW}×{actualImgH}";
            }

            DownloadJob completedSnapshot;
            string? declaredQualityBeforeMeasure;
            lock (_jobStateLock)
            {
                declaredQualityBeforeMeasure = job.QualityLabel;
                job.OutputFilePath = finalFilePath;
                job.FileName = Path.GetFileName(finalFilePath);
                if (!string.IsNullOrWhiteSpace(measuredDeliveredResolution))
                    job.QualityLabel = measuredDeliveredResolution;
                job.ProgressPercent = 100;
                job.DownloadedBytes = finalSize;
                job.TotalBytes = finalSize;
                job.SpeedBytesPerSecond = 0;
                job.EtaSeconds = 0;
                job.Status = DownloadStatus.Completed;
                job.CompletedAtUtc = DateTime.UtcNow;
                job.UpdatedAtUtc = DateTime.UtcNow;
                job.ErrorKind = DownloadErrorKind.None;
                job.ErrorMessage = null;
                job.ErrorTechnicalDetails = null;
                completedSnapshot = job.CloneSnapshot();
            }

            if (!string.IsNullOrWhiteSpace(measuredDeliveredResolution) &&
                !string.IsNullOrWhiteSpace(declaredQualityBeforeMeasure) &&
                !string.Equals(declaredQualityBeforeMeasure, measuredDeliveredResolution, StringComparison.OrdinalIgnoreCase) &&
                declaredQualityBeforeMeasure.Contains('×'))
            {
                _logger.Warn("DownloadManager", $"Delivered image dimensions ({measuredDeliveredResolution}) differ from declared metadata ({declaredQualityBeforeMeasure}) for job {job.Id}.");
            }

            if (!_jobs.ContainsKey(job.Id))
                return;

            await PersistAndNotifyAsync(job).ConfigureAwait(false);

            var historyEntry = new HistoryEntry
            {
                Url = completedSnapshot.Url,
                MediaId = request.MediaId,
                Title = completedSnapshot.Title,
                Author = completedSnapshot.Author,
                PlatformId = completedSnapshot.PlatformId,
                PlatformName = completedSnapshot.PlatformName,
                ThumbnailPath = completedSnapshot.LocalThumbnailPath,
                FilePath = finalFilePath,
                FileSizeBytes = finalSize,
                Format = Path.GetExtension(finalFilePath).TrimStart('.').ToUpperInvariant(),
                Resolution = completedSnapshot.QualityLabel,
                DurationSeconds = request.Duration.HasValue ? (int)Math.Round(request.Duration.Value.TotalSeconds) : null,
                DownloadedAtUtc = DateTime.UtcNow,
                MediaKind = ResolveEffectiveMediaKind(request),
                OperationType = HistoryOperationType.Download,
                CollectionGroupId = request.CollectionGroupId
            };
            await _historyRepo.AddAsync(historyEntry).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(request.RssFeedId) &&
                !string.IsNullOrWhiteSpace(request.RssEpisodeGuid) &&
                _rssSubscriptionService is not null)
            {
                try
                {
                    await _rssSubscriptionService.MarkEpisodeDownloadedAsync(
                        request.RssFeedId,
                        request.RssEpisodeGuid,
                        historyEntry.Id).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Warn("DownloadManager", $"Failed marking RSS episode downloaded: {ex.Message}");
                }
            }

            _logger.Info("DownloadManager", $"Completed download job {completedSnapshot.Id} ({completedSnapshot.FormatLabel}, {ByteFormatter.FormatBytes(finalSize)})");
            JobCompleted?.Invoke(this, completedSnapshot);

            if (request.ExportGalleryAsZip && !string.IsNullOrWhiteSpace(request.CollectionGroupId))
            {
                await TryFinalizeCollectionZipAsync(request).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (control.IsCancellationRequested)
        {
            if (control.RemoveRequested || !_jobs.ContainsKey(job.Id))
            {
                // Job was deleted by the user; clean ONLY temp artifacts owned by this job and NEVER re-insert into SQLite (P1-11)
                CleanupJobArtifacts(job.Id);
                return;
            }

            if (control.CancelRequested)
            {
                CleanupJobArtifacts(job.Id);
                lock (_jobStateLock)
                {
                    job.Status = DownloadStatus.Cancelled;
                    job.SpeedBytesPerSecond = 0;
                    job.EtaSeconds = null;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                }
                await PersistAndNotifyAsync(job).ConfigureAwait(false);
                var cancelledReq = DeserializeRequest(job);
                if (cancelledReq.ExportGalleryAsZip && !string.IsNullOrWhiteSpace(cancelledReq.CollectionGroupId))
                    await TryFinalizeCollectionZipAsync(cancelledReq).ConfigureAwait(false);
            }
            else
            {
                // Pause requested (or app shutting down): keep private staging .part files intact for resume
                lock (_jobStateLock)
                {
                    job.Status = DownloadStatus.Paused;
                    job.SpeedBytesPerSecond = 0;
                    job.EtaSeconds = null;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                }
                await PersistAndNotifyAsync(job).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (control.RemoveRequested || !_jobs.ContainsKey(job.Id))
            {
                CleanupJobArtifacts(job.Id);
                return;
            }

            var classified = ex is DownloadFailureException dfe
                ? dfe.ClassifiedError
                : ErrorClassifier.Classify(ex.Message, ex);

            // Auto-retry transient network failures up to configured limit
            if (!_shuttingDown &&
                !control.IsCancellationRequested &&
                classified.Kind is DownloadErrorKind.NetworkFailure or DownloadErrorKind.Interrupted &&
                job.RetryCount < _autoRetries)
            {
                int retryAttempt;
                lock (_jobStateLock)
                {
                    job.RetryCount++;
                    retryAttempt = job.RetryCount;
                    job.Status = DownloadStatus.Queued;
                    job.SpeedBytesPerSecond = 0;
                    job.EtaSeconds = null;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                }
                _logger.Warn("DownloadManager", $"Auto-retrying job {job.Id} (attempt {retryAttempt}/{_autoRetries})");
                await PersistAndNotifyAsync(job).ConfigureAwait(false);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2 * retryAttempt), control.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (control.RemoveRequested || !_jobs.ContainsKey(job.Id))
                    {
                        CleanupJobArtifacts(job.Id);
                        return;
                    }

                    lock (_jobStateLock)
                    {
                        job.Status = control.CancelRequested ? DownloadStatus.Cancelled : DownloadStatus.Paused;
                        job.SpeedBytesPerSecond = 0;
                        job.EtaSeconds = null;
                        job.UpdatedAtUtc = DateTime.UtcNow;
                    }
                    if (control.CancelRequested)
                        CleanupJobArtifacts(job.Id);
                    await PersistAndNotifyAsync(job).ConfigureAwait(false);
                }
            }
            else
            {
                if (classified.Kind == DownloadErrorKind.DuplicateFile)
                    CleanupJobArtifacts(job.Id);
                else
                    CleanupEmptyJobDirectory(job.Id);
                DownloadJob failedSnapshot;
                lock (_jobStateLock)
                {
                    job.Status = DownloadStatus.Failed;
                    job.SpeedBytesPerSecond = 0;
                    job.EtaSeconds = null;
                    job.ErrorKind = classified.Kind;
                    job.ErrorMessage = classified.ResourceKey;
                    job.ErrorTechnicalDetails = classified.SanitizedTechnicalDetails;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                    failedSnapshot = job.CloneSnapshot();
                }
                _logger.Error("DownloadManager", $"Job failed ({classified.Kind}): job {failedSnapshot.Id} | {classified.SanitizedTechnicalDetails}");
                await PersistAndNotifyAsync(job).ConfigureAwait(false);
                if (_jobs.ContainsKey(job.Id))
                    JobFailed?.Invoke(this, failedSnapshot);

                var failedReq = DeserializeRequest(job);
                if (failedReq.ExportGalleryAsZip && !string.IsNullOrWhiteSpace(failedReq.CollectionGroupId))
                {
                    await TryFinalizeCollectionZipAsync(failedReq).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(reservedPath))
                _reservedOutputPaths.TryRemove(reservedPath, out _);

            if (job.Status is DownloadStatus.Completed or DownloadStatus.Cancelled or DownloadStatus.Failed)
                _ephemeralCookies.TryRemove(job.Id, out _);

            lock (_schedulerLock)
            {
                _activeControls.TryRemove(job.Id, out _);
                _activeCount = Math.Max(0, _activeCount - 1);
            }

            control.SafeDispose();

            if (!_shuttingDown)
                SchedulePendingJobs();
        }
    }

    private async Task<DownloadRequest> PreAnalyzeBatchJobAsync(
        DownloadJob job,
        DownloadRequest request,
        CancellationToken cancellationToken)
    {
        lock (_jobStateLock)
        {
            job.Status = DownloadStatus.Analyzing;
            job.UpdatedAtUtc = DateTime.UtcNow;
        }
        await PersistAndNotifyAsync(job).ConfigureAwait(false);

        var analysis = await _analysisService!.AnalyzeAsync(
            request.Url,
            MediaCategory.Auto,
            maxItems: null,
            requestContext: request.RequestContext ?? (string.IsNullOrWhiteSpace(request.RefererUrl) ? null : new MediaRequestContext { Referer = request.RefererUrl }),
            cancellationToken).ConfigureAwait(false);
        var item = analysis.Items.FirstOrDefault();
        if (item is null)
            return request;

        var effectiveMode = item.MediaKind is MediaKind.Image or MediaKind.Gif &&
                            request.Mode is not (DownloadMode.ThumbnailOnly or DownloadMode.SubtitlesOnly)
            ? DownloadMode.ImageOrCarousel
            : request.Mode;

        var effectiveContainer = effectiveMode == DownloadMode.QuickMp4
            ? VideoContainer.Mp4
            : request.VideoContainer;

        var eval = FormatSelectionEngine.Evaluate(
            effectiveMode,
            request.VideoQuality,
            effectiveContainer,
            request.AudioFormat,
            request.AudioBitrate,
            request.CodecPreference,
            request.PreferWatermarkFree,
            _settingsService.Current.PreferRemuxOverRecode,
            item.Formats,
            request.AudioLanguage ?? _settingsService.Current.PreferredAudioLanguage,
            request.PreserveOriginalAudioQuality,
            request.AudioSampleRate,
            request.AudioChannels,
            request.AudioVbrQuality);

        var useDirect = effectiveMode is not (DownloadMode.ThumbnailOnly or DownloadMode.SubtitlesOnly) &&
                        !string.IsNullOrWhiteSpace(item.DirectMediaUrl);

        var enriched = new DownloadRequest
        {
            Url = item.SourceUrl,
            Title = string.IsNullOrWhiteSpace(item.Title) ? request.Title : item.Title,
            Author = string.IsNullOrWhiteSpace(item.Author) ? request.Author : item.Author,
            PlatformId = string.IsNullOrWhiteSpace(item.PlatformId) ? request.PlatformId : item.PlatformId,
            PlatformName = string.IsNullOrWhiteSpace(item.PlatformName) ? request.PlatformName : item.PlatformName,
            ThumbnailUrl = item.ThumbnailUrl ?? request.ThumbnailUrl,
            MediaId = item.Id,
            UploadDate = item.UploadDate,
            Duration = item.Duration,
            MediaKind = item.MediaKind,
            DirectMediaUrl = useDirect ? item.DirectMediaUrl : null,
            DirectMediaExtension = useDirect ? item.DirectMediaExtension : null,
            Mode = effectiveMode,
            VideoQuality = request.VideoQuality,
            VideoContainer = effectiveContainer,
            AudioFormat = request.AudioFormat,
            AudioBitrate = request.AudioBitrate,
            PreserveOriginalAudioQuality = request.PreserveOriginalAudioQuality,
            AudioSampleRate = request.AudioSampleRate,
            AudioChannels = request.AudioChannels,
            AudioVbrQuality = request.AudioVbrQuality,
            NormalizeAudio = request.NormalizeAudio,
            LoudnessTargetLufs = request.LoudnessTargetLufs,
            SaveLyrics = request.SaveLyrics,
            LyricsText = item.LyricsText ?? request.LyricsText,
            LyricsExtension = item.LyricsExtension ?? request.LyricsExtension,
            TrackNumber = item.TrackNumber ?? request.TrackNumber,
            TrackCount = item.TrackCount ?? request.TrackCount,
            ReleaseYear = item.ReleaseYear ?? request.ReleaseYear,
            Genre = item.Genre ?? request.Genre,
            RssFeedId = item.RssFeedId ?? request.RssFeedId,
            RssEpisodeGuid = item.EpisodeGuid ?? request.RssEpisodeGuid,
            CodecPreference = request.CodecPreference,
            AudioLanguage = request.AudioLanguage ?? _settingsService.Current.PreferredAudioLanguage,
            EmbedAudioCoverArt = request.EmbedAudioCoverArt,
            PreferWatermarkFree = request.PreferWatermarkFree,
            DownloadSubtitles = request.DownloadSubtitles,
            SubtitleLanguages = request.SubtitleLanguages,
            EmbedSubtitles = request.EmbedSubtitles,
            SubtitleFormat = request.SubtitleFormat,
            DownloadThumbnail = request.DownloadThumbnail,
            ThumbnailFormat = request.ThumbnailFormat,
            PreserveMetadata = request.PreserveMetadata,
            ClipStartSeconds = request.ClipStartSeconds,
            ClipEndSeconds = request.ClipEndSeconds,
            OutputDirectory = request.OutputDirectory,
            OrganizeByPlatform = request.OrganizeByPlatform,
            OrganizeByAuthor = request.OrganizeByAuthor,
            OrganizeByAlbum = request.OrganizeByAlbum,
            OrganizeByDate = request.OrganizeByDate,
            CreatePlaylistSubfolder = request.CreatePlaylistSubfolder,
            PlaylistTitle = request.PlaylistTitle,
            Album = item.Album ?? request.Album,
            PlaylistIndex = request.PlaylistIndex,
            PlaylistCount = request.PlaylistCount,
            FilenameTemplate = request.FilenameTemplate,
            DuplicatePolicy = request.DuplicatePolicy,
            SpeedLimitKbps = _settingsService.Current.SpeedLimitKbps,
            HardwareAcceleration = request.HardwareAcceleration,
            FormatSelectorOverride = eval.FormatSelector,
            RequiresConversion = eval.RequiresReencode,
            QualityLabel = eval.EffectiveQualityLabel,
            FormatLabel = effectiveMode == DownloadMode.ImageOrCarousel
                ? ResolveExpectedExtension(request).ToUpperInvariant()
                : request.FormatLabel,
            CodecLabel = eval.EffectiveCodecLabel,
            EstimatedBytes = eval.EstimatedBytes ?? item.EstimatedSizeBytes,
            ExtractorHint = analysis.ExtractorUsed,
            NeedsPreAnalysis = false,
            TargetImageFormat = request.TargetImageFormat,
            ImageQuality = request.ImageQuality,
            PreserveImageMetadata = request.PreserveImageMetadata,
            ExportGalleryAsZip = request.ExportGalleryAsZip,
            KeepFilesAfterZip = request.KeepFilesAfterZip,
            CollectionGroupId = request.CollectionGroupId,
            IsHlsStream = analysis.IsHlsStream || item.IsHlsStream || request.IsHlsStream,
            RefererUrl = analysis.RefererUrl ?? request.RefererUrl,
            RequestContext = request.RequestContext ?? analysis.RequestContext
        };

        var ext = ResolveExpectedExtension(enriched);
        var baseName = FilenameSanitizer.BuildBaseFileName(
            enriched.FilenameTemplate,
            enriched.Title,
            enriched.Author,
            enriched.PlatformName,
            enriched.QualityLabel,
            enriched.MediaId,
            enriched.UploadDate,
            enriched.PlaylistTitle,
            enriched.PlaylistIndex,
            enriched.PlaylistCount,
            enriched.Album);
        if (enriched.HasClipRange && enriched.Mode is DownloadMode.QuickMp4 or DownloadMode.Video or DownloadMode.AudioOnly)
        {
            var clipTag = ByteFormatter.FormatClipFilenameTag(enriched.ClipStartSeconds, enriched.ClipEndSeconds);
            baseName = FilenameSanitizer.SanitizeSegment($"{baseName} [{clipTag}]", baseName, 150);
        }

        string? localThumb = item.LocalThumbnailPath;
        if (string.IsNullOrWhiteSpace(localThumb) && !string.IsNullOrWhiteSpace(enriched.ThumbnailUrl))
        {
            try
            {
                localThumb = await _thumbnailCache.GetOrDownloadAsync(enriched.ThumbnailUrl, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Non-fatal thumbnail prefetch
            }
        }

        lock (_jobStateLock)
        {
            job.Url = enriched.Url;
            job.Title = enriched.Title;
            job.Author = enriched.Author;
            job.PlatformId = enriched.PlatformId;
            job.PlatformName = enriched.PlatformName;
            job.ThumbnailUrl = enriched.ThumbnailUrl;
            if (!string.IsNullOrWhiteSpace(localThumb))
                job.LocalThumbnailPath = localThumb;
            job.FileName = $"{baseName}.{ext}";
            job.QualityLabel = string.IsNullOrWhiteSpace(enriched.QualityLabel) ? job.QualityLabel : enriched.QualityLabel;
            job.CodecLabel = enriched.CodecLabel;
            job.TotalBytes = enriched.EstimatedBytes;
            job.RequiresConversion = enriched.RequiresConversion;
            job.Status = DownloadStatus.Downloading;
            job.RequestJson = SerializeRequestWithoutCredentials(enriched);
            job.UpdatedAtUtc = DateTime.UtcNow;
        }
        await PersistAndNotifyAsync(job).ConfigureAwait(false);

        return enriched;
    }

    private async Task<StagedJobOutput> ExecuteYtDlpDownloadAsync(
        DownloadJob job,
        DownloadRequest request,
        string plannedOutputPath,
        string workDir,
        CancellationToken cancellationToken)
    {
        if (!_dependencies.TryResolveVerifiedTool("yt-dlp.exe", out var ytDlpPath))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.OutdatedDependencies,
                "Error_MissingYtDlp",
                "Verified yt-dlp executable was not found."));
        }

        var hasVerifiedFfmpeg = _dependencies.TryResolveVerifiedFfmpegPair(out var ffmpegPath, out var ffprobePath, out var verifiedFfmpegDir);
        string? ffmpegDir = hasVerifiedFfmpeg ? verifiedFfmpegDir : null;

        if (ffmpegDir is null &&
            (request.RequiresConversion ||
             request.Mode is DownloadMode.AudioOnly or DownloadMode.QuickMp4 or DownloadMode.Video))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.OutdatedDependencies,
                "Error_MissingFfmpeg",
                "Verified FFmpeg and FFprobe must be in the same directory; install them in Settings."));
        }

        var hwCaps = request.RequiresConversion && ffmpegDir is not null
            ? await _hwDetector.DetectAsync(ffmpegPath, cancellationToken).ConfigureAwait(false)
            : null;

        // Isolate all yt-dlp fragments, .part/.ytdl files, intermediate containers, and sidecars
        // inside this job's private staging directory so neighboring files in targetDir are never touched.
        var outputBase = Path.Combine(workDir, "media");

        var settings = _settingsService.Current;
        var effectiveRequest = settings.SpeedLimitKbps != request.SpeedLimitKbps
            ? new DownloadRequest
            {
                Url = request.Url,
                Title = request.Title,
                Author = request.Author,
                PlatformId = request.PlatformId,
                PlatformName = request.PlatformName,
                ThumbnailUrl = request.ThumbnailUrl,
                MediaId = request.MediaId,
                UploadDate = request.UploadDate,
                Duration = request.Duration,
                MediaKind = request.MediaKind,
                DirectMediaUrl = request.DirectMediaUrl,
                DirectMediaExtension = request.DirectMediaExtension,
                Mode = request.Mode,
                VideoQuality = request.VideoQuality,
                VideoContainer = request.VideoContainer,
                AudioFormat = request.AudioFormat,
                AudioBitrate = request.AudioBitrate,
                PreserveOriginalAudioQuality = request.PreserveOriginalAudioQuality,
                AudioSampleRate = request.AudioSampleRate,
                AudioChannels = request.AudioChannels,
                AudioVbrQuality = request.AudioVbrQuality,
                NormalizeAudio = request.NormalizeAudio,
                LoudnessTargetLufs = request.LoudnessTargetLufs,
                SaveLyrics = request.SaveLyrics,
                LyricsText = request.LyricsText,
                LyricsExtension = request.LyricsExtension,
                TrackNumber = request.TrackNumber,
                TrackCount = request.TrackCount,
                ReleaseYear = request.ReleaseYear,
                Genre = request.Genre,
                RssFeedId = request.RssFeedId,
                RssEpisodeGuid = request.RssEpisodeGuid,
                CodecPreference = request.CodecPreference,
                AudioLanguage = request.AudioLanguage,
                EmbedAudioCoverArt = request.EmbedAudioCoverArt,
                PreferWatermarkFree = request.PreferWatermarkFree,
                DownloadSubtitles = request.DownloadSubtitles,
                SubtitleLanguages = request.SubtitleLanguages,
                EmbedSubtitles = request.EmbedSubtitles,
                SubtitleFormat = request.SubtitleFormat,
                DownloadThumbnail = request.DownloadThumbnail,
                ThumbnailFormat = request.ThumbnailFormat,
                PreserveMetadata = request.PreserveMetadata,
                ClipStartSeconds = request.ClipStartSeconds,
                ClipEndSeconds = request.ClipEndSeconds,
                OutputDirectory = request.OutputDirectory,
                OrganizeByPlatform = request.OrganizeByPlatform,
                OrganizeByAuthor = request.OrganizeByAuthor,
                OrganizeByAlbum = request.OrganizeByAlbum,
                OrganizeByDate = request.OrganizeByDate,
                CreatePlaylistSubfolder = request.CreatePlaylistSubfolder,
                PlaylistTitle = request.PlaylistTitle,
                Album = request.Album,
                PlaylistIndex = request.PlaylistIndex,
                PlaylistCount = request.PlaylistCount,
                FilenameTemplate = request.FilenameTemplate,
                DuplicatePolicy = request.DuplicatePolicy,
                SpeedLimitKbps = settings.SpeedLimitKbps,
                HardwareAcceleration = request.HardwareAcceleration,
                FormatSelectorOverride = request.FormatSelectorOverride,
                RequiresConversion = request.RequiresConversion,
                QualityLabel = request.QualityLabel,
                FormatLabel = request.FormatLabel,
                CodecLabel = request.CodecLabel,
                EstimatedBytes = request.EstimatedBytes,
                ExtractorHint = request.ExtractorHint,
                NeedsPreAnalysis = request.NeedsPreAnalysis,
                TargetImageFormat = request.TargetImageFormat,
                ImageQuality = request.ImageQuality,
                PreserveImageMetadata = request.PreserveImageMetadata,
                ExportGalleryAsZip = request.ExportGalleryAsZip,
                KeepFilesAfterZip = request.KeepFilesAfterZip,
                CollectionGroupId = request.CollectionGroupId,
                IsHlsStream = request.IsHlsStream,
                RefererUrl = request.RefererUrl,
                RequestContext = request.RequestContext
            }
            : request;

        var args = YtDlpArgumentBuilder.BuildArguments(
            effectiveRequest,
            outputBase,
            ffmpegDir,
            hwCaps,
            settings.ConversionPreset,
            settings.PreferRemuxOverRecode);

        var stderr = new StringBuilder();
        var tracker = new YtDlpProgressTracker();

        if (request.HasClipRange)
        {
            // --download-sections delegates to FFmpeg and emits sparse progress; show indeterminate activity until data arrives
            lock (_jobStateLock)
            {
                job.ProgressPercent = -1;
                job.UpdatedAtUtc = DateTime.UtcNow;
            }
            JobUpdated?.Invoke(this, SnapshotJob(job));
        }

        void HandleLine(string line) => HandleYtDlpOutputLine(job, line, tracker);

        var exitCode = await _runner.RunStreamingAsync(
            ytDlpPath,
            args,
            onStdoutLine: HandleLine,
            onStderrLine: line =>
            {
                // yt-dlp writes progress lines to stderr when --print is active, so parse both streams!
                if (line.StartsWith(YtDlpArgumentBuilder.ProgressPrefix, StringComparison.Ordinal) ||
                    line.StartsWith(YtDlpArgumentBuilder.PostProcessPrefix, StringComparison.Ordinal))
                {
                    HandleLine(line);
                    return;
                }

                lock (stderr)
                {
                    if (stderr.Length < 8000)
                        stderr.AppendLine(line);
                }
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (exitCode != 0)
        {
            // If hardware encoder failed during conversion, gracefully fall back to CPU encoding once
            var stderrText = stderr.ToString();
            if (request.RequiresConversion &&
                request.HardwareAcceleration != HardwareAccelerationMode.CpuOnly &&
                (stderrText.Contains("nvenc", StringComparison.OrdinalIgnoreCase) ||
                 stderrText.Contains("amf", StringComparison.OrdinalIgnoreCase) ||
                 stderrText.Contains("qsv", StringComparison.OrdinalIgnoreCase)))
            {
                _logger.Warn("DownloadManager", "Hardware encoder failed; retrying with CPU software encoder.");
                var cpuArgs = YtDlpArgumentBuilder.BuildArguments(
                    effectiveRequest,
                    outputBase,
                    ffmpegDir,
                    hwCaps: null,
                    settings.ConversionPreset,
                    settings.PreferRemuxOverRecode);

                stderr.Clear();
                tracker = new YtDlpProgressTracker();
                lock (_jobStateLock)
                {
                    job.ProgressPercent = request.HasClipRange ? -1 : 0;
                    job.SpeedBytesPerSecond = 0;
                    job.EtaSeconds = null;
                    job.Status = DownloadStatus.Downloading;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                }
                JobUpdated?.Invoke(this, SnapshotJob(job));

                exitCode = await _runner.RunStreamingAsync(
                    ytDlpPath,
                    cpuArgs,
                    onStdoutLine: line => HandleYtDlpOutputLine(job, line, tracker),
                    onStderrLine: line =>
                    {
                        if (line.StartsWith(YtDlpArgumentBuilder.ProgressPrefix, StringComparison.Ordinal) ||
                            line.StartsWith(YtDlpArgumentBuilder.PostProcessPrefix, StringComparison.Ordinal))
                        {
                            HandleYtDlpOutputLine(job, line, tracker);
                            return;
                        }

                        lock (stderr)
                        {
                            if (stderr.Length < 8000)
                                stderr.AppendLine(line);
                        }
                    },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (exitCode != 0)
            {
                throw new DownloadFailureException(ErrorClassifier.Classify(stderr.ToString()));
            }
        }

        string resolvedOutput;
        if (!string.IsNullOrWhiteSpace(tracker.DetectedFinalPath) &&
            File.Exists(tracker.DetectedFinalPath) &&
            FilenameSanitizer.IsSubPathOf(tracker.DetectedFinalPath, workDir))
        {
            resolvedOutput = Path.GetFullPath(tracker.DetectedFinalPath);
        }
        else
        {
            var allowImagePrimary = request.Mode == DownloadMode.ImageOrCarousel ||
                                    request.MediaKind is MediaKind.Image or MediaKind.Gif;
            var matched = Directory.GetFiles(workDir, "media.*")
                .Where(f =>
                {
                    var name = Path.GetFileName(f);
                    if (!name.StartsWith("media.", StringComparison.OrdinalIgnoreCase))
                        return false;
                    if (IsPartialFileName(name))
                        return false;
                    if (IsSubtitleExtension(Path.GetExtension(name)))
                        return false;
                    if (!allowImagePrimary && IsThumbnailExtension(Path.GetExtension(name)))
                        return false;
                    return true;
                })
                .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc)
                .FirstOrDefault();

            resolvedOutput = matched is not null
                ? Path.GetFullPath(matched)
                : Path.Combine(workDir, "media" + Path.GetExtension(plannedOutputPath));
        }

        // Verify actual output codecs when RequiresConversion == true (covers single-stream same-container sources
        // like progressive MP4 or MKV->MKV where yt-dlp's FFmpegVideoConvertorPP skips recoding - P1-02),
        // or when an HLS stream (.m3u8) targeting MP4 produced a non-MP4 container (e.g. .ts) needing safe remux/transcode.
        var hlsNeedsMp4Verification =
            (request.IsHlsStream || HlsStreamHelper.IsHlsUrl(request.Url)) &&
            (request.Mode == DownloadMode.QuickMp4 || (request.Mode == DownloadMode.Video && request.VideoContainer == VideoContainer.Mp4)) &&
            !Path.GetExtension(resolvedOutput).Equals(".mp4", StringComparison.OrdinalIgnoreCase);

        if ((request.RequiresConversion || hlsNeedsMp4Verification) &&
            request.Mode is DownloadMode.QuickMp4 or DownloadMode.Video &&
            File.Exists(resolvedOutput) &&
            ffmpegDir is not null)
        {
            resolvedOutput = await EnsureRequestedCodecsAsync(
                job,
                request,
                resolvedOutput,
                ffmpegPath,
                ffprobePath,
                hwCaps,
                settings.ConversionPreset,
                cancellationToken).ConfigureAwait(false);
        }
        else if (request.Mode == DownloadMode.AudioOnly &&
                 !request.PreserveOriginalAudioQuality &&
                 request.AudioFormat is AudioFormat.Aiff or AudioFormat.Wma &&
                 File.Exists(resolvedOutput) &&
                 ffmpegDir is not null)
        {
            resolvedOutput = await TranscodeAudioFormatAsync(
                job,
                request,
                resolvedOutput,
                ffmpegPath,
                cancellationToken).ConfigureAwait(false);
        }

        // Collect ONLY auxiliary sidecars produced inside this job's private staging directory
        var stagedSubtitles = Directory.GetFiles(workDir, "media.*")
            .Select(Path.GetFullPath)
            .Where(f => !string.Equals(f, resolvedOutput, StringComparison.OrdinalIgnoreCase) &&
                        !IsPartialFileName(Path.GetFileName(f)) &&
                        IsSubtitleExtension(Path.GetExtension(f)))
            .ToList();

        var stagedThumbnails = request.DownloadThumbnail
            ? Directory.GetFiles(workDir, "media.*")
                .Select(Path.GetFullPath)
                .Where(f => !string.Equals(f, resolvedOutput, StringComparison.OrdinalIgnoreCase) &&
                            !IsPartialFileName(Path.GetFileName(f)) &&
                            IsThumbnailExtension(Path.GetExtension(f)))
                .ToList()
            : [];

        return new StagedJobOutput(resolvedOutput, stagedSubtitles, stagedThumbnails);
    }

    private async Task<string> EnsureRequestedCodecsAsync(
        DownloadJob job,
        DownloadRequest request,
        string filePath,
        string ffmpegPath,
        string ffprobePath,
        HardwareEncoderCapabilities? hwCaps,
        string conversionPreset,
        CancellationToken cancellationToken)
    {
        var (vcodec, acodec, hasAudio, durationSec) = await ProbeCodecsAsync(ffprobePath, filePath, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(vcodec))
            return filePath;

        var targetContainer = request.Mode == DownloadMode.QuickMp4 ? VideoContainer.Mp4 : request.VideoContainer;
        var desiredVideoCodec = request.Mode == DownloadMode.QuickMp4
            ? VideoCodecPreference.H264
            : request.CodecPreference != VideoCodecPreference.Auto
                ? request.CodecPreference
                : targetContainer == VideoContainer.WebM ? VideoCodecPreference.Vp9 : VideoCodecPreference.H264;

        var videoMatches = FormatSelectionEngine.MatchesCodec(vcodec, desiredVideoCodec);
        var audioMatches = !hasAudio || targetContainer switch
        {
            VideoContainer.WebM => acodec.Contains("opus", StringComparison.OrdinalIgnoreCase) || acodec.Contains("vorbis", StringComparison.OrdinalIgnoreCase),
            _ => acodec.Contains("aac", StringComparison.OrdinalIgnoreCase) || acodec.Contains("mp4a", StringComparison.OrdinalIgnoreCase) || acodec.Contains("mp3", StringComparison.OrdinalIgnoreCase)
        };

        var currentExt = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();
        var targetExt = targetContainer.ToString().ToLowerInvariant();
        var containerMatches = string.Equals(currentExt, targetExt, StringComparison.OrdinalIgnoreCase);

        if (videoMatches && audioMatches && containerMatches)
            return filePath;

        _logger.Info("DownloadManager", $"Post-download FFmpeg transcode required ({vcodec}/{acodec}.{currentExt} -> {desiredVideoCodec}/{targetContainer}).");
        lock (_jobStateLock)
        {
            job.Status = DownloadStatus.Converting;
            job.SpeedBytesPerSecond = 0;
            job.EtaSeconds = null;
            job.ProgressPercent = durationSec > 0 ? 1 : -1;
            job.UpdatedAtUtc = DateTime.UtcNow;
        }
        JobUpdated?.Invoke(this, SnapshotJob(job));

        var dir = Path.GetDirectoryName(filePath)!;
        var tempOut = Path.Combine(dir, $".d2u_recode_{Guid.NewGuid():N}.{targetExt}");

        List<string> BuildPostArgs(HardwareEncoderCapabilities? caps)
        {
            var ffArgs = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-progress", "pipe:1", "-nostats",
                "-protocol_whitelist", "file,pipe",
                "-i", filePath,
                "-map", "0:v:0",
                "-map", "0:a?"
            };

            if (targetContainer is VideoContainer.Mp4 or VideoContainer.Mkv or VideoContainer.WebM)
            {
                ffArgs.AddRange(["-map", "0:s?", "-c:s", "copy"]);
            }

            if (videoMatches)
            {
                ffArgs.AddRange(["-c:v", "copy"]);
            }
            else
            {
                if (desiredVideoCodec is VideoCodecPreference.H264 or VideoCodecPreference.H265)
                {
                    ffArgs.AddRange(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"]);
                }
                var encTokens = YtDlpArgumentBuilder.BuildFfmpegVideoEncoderArgs(
                    desiredVideoCodec,
                    request.HardwareAcceleration,
                    caps,
                    conversionPreset,
                    targetContainer).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                ffArgs.AddRange(encTokens);
            }

            if (hasAudio)
            {
                if (audioMatches)
                {
                    ffArgs.AddRange(["-c:a", "copy"]);
                }
                else if (targetContainer == VideoContainer.WebM)
                {
                    ffArgs.AddRange(["-c:a", "libopus", "-b:a", "160k"]);
                }
                else
                {
                    ffArgs.AddRange(["-c:a", "aac", "-b:a", "192k"]);
                }
            }

            if (targetContainer is VideoContainer.Mp4 or VideoContainer.Mov)
            {
                ffArgs.AddRange(["-movflags", "+faststart"]);
            }

            ffArgs.Add(tempOut);
            return ffArgs;
        }

        var stderr = new StringBuilder();
        var uiTimer = Stopwatch.StartNew();

        Task<int> RunRecodeAsync(HardwareEncoderCapabilities? caps) =>
            _runner.RunStreamingAsync(
                ffmpegPath,
                BuildPostArgs(caps),
                onStdoutLine: line =>
                {
                    if (durationSec > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal))
                    {
                        var raw = line["out_time_us=".Length..].Trim();
                        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
                        {
                            var pct = Math.Clamp((us / 1_000_000.0) / durationSec * 100.0, 1, 99);
                            if (uiTimer.ElapsedMilliseconds >= 150)
                            {
                                uiTimer.Restart();
                                lock (_jobStateLock)
                                {
                                    job.ProgressPercent = pct;
                                    job.UpdatedAtUtc = DateTime.UtcNow;
                                }
                                JobUpdated?.Invoke(this, SnapshotJob(job));
                            }
                        }
                    }
                },
                onStderrLine: line => { if (stderr.Length < 6000) stderr.AppendLine(line); },
                cancellationToken: cancellationToken);

        try
        {
            var rc = await RunRecodeAsync(hwCaps).ConfigureAwait(false);
            if (rc != 0 && hwCaps is not null &&
                (stderr.ToString().Contains("nvenc", StringComparison.OrdinalIgnoreCase) ||
                 stderr.ToString().Contains("amf", StringComparison.OrdinalIgnoreCase) ||
                 stderr.ToString().Contains("qsv", StringComparison.OrdinalIgnoreCase)))
            {
                _logger.Warn("DownloadManager", "Post-download hardware transcode failed; retrying on CPU.");
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                stderr.Clear();
                rc = await RunRecodeAsync(null).ConfigureAwait(false);
            }

            if (rc != 0 || !File.Exists(tempOut) || new FileInfo(tempOut).Length <= 0)
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                throw new DownloadFailureException(ErrorClassifier.Classify(stderr.ToString()));
            }

            var finalPath = Path.ChangeExtension(filePath, "." + targetExt);
            if (!string.Equals(filePath, finalPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(finalPath) &&
                request.DuplicatePolicy != DuplicateFilePolicy.Overwrite)
            {
                (finalPath, _) = FilenameSanitizer.ResolveUniqueFilePath(
                    dir,
                    Path.GetFileNameWithoutExtension(filePath),
                    targetExt,
                    DuplicateFilePolicy.AutoRename);
            }
            File.Move(tempOut, finalPath, overwrite: true);
            if (!string.Equals(filePath, finalPath, StringComparison.OrdinalIgnoreCase) && File.Exists(filePath))
            {
                try { File.Delete(filePath); } catch { }
            }
            return finalPath;
        }
        catch
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            throw;
        }
    }

    private async Task<(string VideoCodec, string AudioCodec, bool HasAudio, double DurationSeconds)> ProbeCodecsAsync(
        string ffprobePath,
        string filePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var res = await _runner.RunBufferedAsync(
                ffprobePath,
                [
                    "-v", "quiet",
                    "-protocol_whitelist", "file,pipe",
                    "-print_format", "json",
                    "-show_format",
                    "-show_streams",
                    filePath
                ],
                timeout: TimeSpan.FromSeconds(15),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StandardOutput))
                return (string.Empty, string.Empty, false, 0);

            using var doc = JsonDocument.Parse(res.StandardOutput);
            var root = doc.RootElement;
            double duration = 0;
            if (root.TryGetProperty("format", out var fmt) &&
                fmt.TryGetProperty("duration", out var durEl) &&
                double.TryParse(durEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedDur) &&
                parsedDur > 0)
            {
                duration = parsedDur;
            }

            var vcodec = string.Empty;
            var acodec = string.Empty;
            var hasAudio = false;
            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in streams.EnumerateArray())
                {
                    var type = s.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
                    var name = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? string.Empty : string.Empty;
                    if (type == "video" && string.IsNullOrEmpty(vcodec))
                    {
                        var isAttachedPic = s.TryGetProperty("disposition", out var disp) &&
                                            disp.TryGetProperty("attached_pic", out var ap) &&
                                            ap.ValueKind == JsonValueKind.Number &&
                                            ap.GetInt32() == 1;
                        if (!isAttachedPic)
                            vcodec = name;
                    }
                    else if (type == "audio" && !hasAudio)
                    {
                        hasAudio = true;
                        acodec = name;
                    }
                }
            }
            return (vcodec, acodec, hasAudio, duration);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (string.Empty, string.Empty, false, 0);
        }
    }

    internal static int ComputeDirectReadChunkSize(double speedLimitBps)
    {
        if (speedLimitBps <= 0)
            return 65536;

        // Target ~125 ms per read at the configured limit so low bandwidth caps do not burst 64 KiB at once
        return Math.Clamp((int)Math.Floor(speedLimitBps / 8.0), 1024, 65536);
    }

    private async Task<StagedJobOutput> ExecuteDirectHttpDownloadAsync(
        DownloadJob job,
        DownloadRequest request,
        string plannedOutputPath,
        string workDir,
        CancellationToken cancellationToken)
    {
        var isImageJob = request.Mode == DownloadMode.ImageOrCarousel ||
                         request.MediaKind is MediaKind.Image or MediaKind.Gif;
        var plannedExt = FilenameSanitizer.SanitizeExtension(Path.GetExtension(plannedOutputPath), "bin");
        var partPath = Path.Combine(workDir, $"download.{plannedExt}.part");
        var metaPath = partPath + ".meta.json";
        long existingBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        long? expectedFinalBytes = null;

        DirectResumeMetadata? resumeMeta = null;
        if (existingBytes > 0)
        {
            resumeMeta = TryLoadResumeMetadata(metaPath);
            if (resumeMeta is not null &&
                (!string.Equals(resumeMeta.Url, request.DirectMediaUrl, StringComparison.Ordinal) ||
                 resumeMeta.HadWeakETag ||
                 !resumeMeta.HasStrongValidator ||
                 (resumeMeta.TotalLength is > 0 && existingBytes >= resumeMeta.TotalLength.Value)))
            {
                _logger.Warn("DownloadManager", "Discarding partial download without safe resume validator or mismatched metadata; restarting from byte 0.");
                TryDeleteFileWithRetry(partPath);
                TryDeleteFileWithRetry(metaPath);
                existingBytes = 0;
                resumeMeta = null;
            }
        }

        async Task<HttpResponseMessage> SendDirectRequestAsync(long rangeStart, DirectResumeMetadata? meta)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, request.DirectMediaUrl);
            var ctxCheck = MediaRequestContextValidator.Validate(
                !string.IsNullOrWhiteSpace(request.RequestContext?.Referer) ? request.RequestContext.Referer : request.RefererUrl,
                request.RequestContext?.Origin,
                request.RequestContext?.UserAgent,
                request.RequestContext?.Cookie,
                request.RequestContext?.PageTitle);
            var ctx = ctxCheck.IsValid ? ctxCheck.SanitizedContext : null;

            if (!string.IsNullOrWhiteSpace(ctx?.UserAgent))
                req.Headers.TryAddWithoutValidation("User-Agent", ctx.UserAgent);
            else
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36");

            if (!string.IsNullOrWhiteSpace(ctx?.Referer) && Uri.TryCreate(ctx.Referer, UriKind.Absolute, out var refUri))
                req.Headers.Referrer = refUri;
            if (!string.IsNullOrWhiteSpace(ctx?.Origin))
                req.Headers.TryAddWithoutValidation("Origin", ctx.Origin);
            if (!string.IsNullOrWhiteSpace(ctx?.Cookie))
                req.Headers.TryAddWithoutValidation("Cookie", ctx.Cookie);

            if (rangeStart > 0)
            {
                req.Headers.Range = new RangeHeaderValue(rangeStart, null);
                if (!string.IsNullOrWhiteSpace(meta?.StrongETag) &&
                    EntityTagHeaderValue.TryParse(meta.StrongETag, out var parsedEtag) &&
                    !parsedEtag.IsWeak)
                {
                    req.Headers.IfRange = new RangeConditionHeaderValue(parsedEtag);
                }
                else if (meta?.LastModified.HasValue == true)
                {
                    req.Headers.IfRange = new RangeConditionHeaderValue(meta.LastModified.Value);
                }
            }

            using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headersCts.CancelAfter(HttpHeadersTimeout);
            try
            {
                return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headersCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for direct media response headers.");
            }
        }

        var resp = await SendDirectRequestAsync(existingBytes, resumeMeta).ConfigureAwait(false);
        try
        {
            var needsCleanRestart = false;
            long? validatedRangeTotalBytes = null;

            if (existingBytes > 0)
            {
                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    needsCleanRestart = true;
                }
                else if (resp.StatusCode == HttpStatusCode.PartialContent)
                {
                    if (!ValidatePartialResumeResponse(resp, existingBytes, resumeMeta, out validatedRangeTotalBytes, out var resumeMismatchReason))
                    {
                        _logger.Warn("DownloadManager", $"Rejected inconsistent HTTP 206 resume ({resumeMismatchReason}); restarting cleanly from byte 0.");
                        needsCleanRestart = true;
                    }
                }
            }

            if (needsCleanRestart && existingBytes > 0)
            {
                resp.Dispose();
                TryDeleteFileWithRetry(partPath);
                TryDeleteFileWithRetry(metaPath);
                existingBytes = 0;
                resumeMeta = null;
                validatedRangeTotalBytes = null;
                resp = await SendDirectRequestAsync(0, null).ConfigureAwait(false);
            }

            var resumed = resp.StatusCode == HttpStatusCode.PartialContent && existingBytes > 0;
            if (!resumed)
            {
                existingBytes = 0;
                if (!resp.IsSuccessStatusCode)
                    resp.EnsureSuccessStatusCode();

                if (resp.StatusCode != HttpStatusCode.OK)
                {
                    throw new DownloadFailureException(new ClassifiedError(
                        DownloadErrorKind.MediaUnavailable,
                        "Error_MediaUnavailable",
                        $"Direct media endpoint returned HTTP {(int)resp.StatusCode} ({resp.StatusCode}) without a full media payload."));
                }
            }

            ValidateDirectHttpResponseHeaders(resp, isImageJob);

            var contentLength = resp.Content.Headers.ContentLength;
            long? totalBytes = resumed
                ? (validatedRangeTotalBytes ?? (contentLength.HasValue ? existingBytes + contentLength.Value : null))
                : contentLength;
            expectedFinalBytes = totalBytes;

            // Persist representation validator metadata so subsequent pause/resume checks strong identity (RFC 9110)
            var responseEtag = resp.Headers.ETag;
            var currentMeta = new DirectResumeMetadata(
                Url: request.DirectMediaUrl!,
                StrongETag: responseEtag is { IsWeak: false } ? responseEtag.Tag : resumeMeta?.StrongETag,
                LastModified: resp.Content.Headers.LastModified ?? resumeMeta?.LastModified,
                TotalLength: totalBytes ?? resumeMeta?.TotalLength,
                HadWeakETag: responseEtag is { IsWeak: true });
            TrySaveResumeMetadata(metaPath, currentMeta);

            lock (_jobStateLock)
            {
                job.TotalBytes = totalBytes;
                job.DownloadedBytes = existingBytes;
            }

            await using var input = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var output = new FileStream(
                partPath,
                resumed ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                81920,
                useAsync: true);

            var effectiveSpeedLimitKbps = request.SpeedLimitKbps > 0
                ? request.SpeedLimitKbps
                : _settingsService.Current.SpeedLimitKbps;
            var speedLimitBps = effectiveSpeedLimitKbps > 0 ? effectiveSpeedLimitKbps * 1024.0 : 0;
            var readChunkSize = ComputeDirectReadChunkSize(speedLimitBps);
            var buffer = new byte[readChunkSize];
            var sw = Stopwatch.StartNew();
            var uiTimer = Stopwatch.StartNew();
            long sessionBytes = 0;

            void PublishDirectProgress(long currentDownloaded)
            {
                uiTimer.Restart();
                var elapsed = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                var speed = sessionBytes / elapsed;
                DownloadJob snapshot;
                lock (_jobStateLock)
                {
                    job.DownloadedBytes = currentDownloaded;
                    job.SpeedBytesPerSecond = speed;
                    if (totalBytes is > 0)
                    {
                        job.ProgressPercent = Math.Clamp(currentDownloaded * 100.0 / totalBytes.Value, 0, 99.9);
                        var remaining = Math.Max(0, totalBytes.Value - currentDownloaded);
                        job.EtaSeconds = speed > 0 ? (int)(remaining / speed) : null;
                    }
                    job.UpdatedAtUtc = DateTime.UtcNow;
                    snapshot = job.CloneSnapshot();
                }
                JobUpdated?.Invoke(this, snapshot);
            }

            while (true)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCts.CancelAfter(HttpChunkReadTimeout);
                int read;
                try
                {
                    read = await input.ReadAsync(buffer.AsMemory(0, readChunkSize), readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("Direct download timed out due to network inactivity.");
                }

                if (read <= 0)
                    break;

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                sessionBytes += read;
                var currentDownloaded = existingBytes + sessionBytes;

                // Monotonic bandwidth rate limiting: settle full byte-time debt on every read including the final chunk (BUG-018)
                if (speedLimitBps > 0)
                {
                    while (true)
                    {
                        var expectedSeconds = sessionBytes / speedLimitBps;
                        var remainingMs = (expectedSeconds - sw.Elapsed.TotalSeconds) * 1000.0;
                        if (remainingMs <= 5.0)
                            break;

                        var sliceMs = (int)Math.Ceiling(Math.Min(200.0, remainingMs));
                        await Task.Delay(sliceMs, cancellationToken).ConfigureAwait(false);

                        if (uiTimer.ElapsedMilliseconds >= 150)
                            PublishDirectProgress(currentDownloaded);
                    }
                }

                if (uiTimer.ElapsedMilliseconds >= 150)
                {
                    PublishDirectProgress(currentDownloaded);
                }
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            output.Close();
        }
        finally
        {
            resp.Dispose();
        }

        // Validate downloaded payload integrity (non-empty, complete length, non-HTML, valid media signature/decodability)
        // BEFORE promoting or running any post-processing.
        await ValidateDirectDownloadedContentAsync(
            partPath,
            metaPath,
            request,
            plannedExt,
            expectedFinalBytes,
            isImageJob,
            cancellationToken).ConfigureAwait(false);
        TryDeleteFileWithRetry(metaPath);

        // Atomic post-download image format conversion / EXIF stripping via offline Magick.NET processor (v2.1)
        var needsImagePostProcess = isImageJob &&
                                    _imageProcessor is not null &&
                                    (request.TargetImageFormat != ImageFormat.Original || !request.PreserveImageMetadata);

        if (needsImagePostProcess)
        {
            lock (_jobStateLock)
            {
                job.Status = DownloadStatus.Converting;
                job.SpeedBytesPerSecond = 0;
                job.EtaSeconds = null;
                job.ProgressPercent = 90;
                job.UpdatedAtUtc = DateTime.UtcNow;
            }
            JobUpdated?.Invoke(this, SnapshotJob(job));

            var rawExt = FilenameSanitizer.SanitizeExtension(request.DirectMediaExtension, "jpg");
            var stagedRawPath = Path.Combine(workDir, $"raw_{Guid.NewGuid():N}.{rawExt}");
            var stagedConvertedPath = Path.Combine(workDir, $"img_{Guid.NewGuid():N}.{plannedExt}");

            try
            {
                File.Move(partPath, stagedRawPath, overwrite: true);
                var convRes = await _imageProcessor!.ConvertImageAsync(new LocalImageConvertRequest
                {
                    InputFilePath = stagedRawPath,
                    ExplicitOutputPath = stagedConvertedPath,
                    TargetFormat = request.TargetImageFormat,
                    Quality = Math.Clamp(request.ImageQuality, 1, 100),
                    StripMetadata = !request.PreserveImageMetadata,
                    DuplicatePolicy = DuplicateFilePolicy.Overwrite
                }, cancellationToken: cancellationToken).ConfigureAwait(false);

                if (!convRes.Success || string.IsNullOrWhiteSpace(convRes.OutputFilePath) || !File.Exists(convRes.OutputFilePath))
                {
                    throw new DownloadFailureException(new ClassifiedError(
                        DownloadErrorKind.ConversionFailure,
                        convRes.ErrorResourceKey ?? "Error_ConversionFailure",
                        convRes.TechnicalDetails ?? "Post-download image conversion failed."));
                }

                return new StagedJobOutput(convRes.OutputFilePath, [], []);
            }
            finally
            {
                try { if (File.Exists(stagedRawPath)) File.Delete(stagedRawPath); } catch { }
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            }
        }

        // If user requested Audio extraction, format/codec conversion, or clip trim on a direct media file, run FFmpeg locally
        var sourceExt = (request.DirectMediaExtension ?? "mp4").TrimStart('.').ToLowerInvariant();
        var targetExt = Path.GetExtension(plannedOutputPath).TrimStart('.').ToLowerInvariant();
        var isDirectAudioFile = request.MediaKind == MediaKind.Audio ||
                                sourceExt is "mp3" or "m4a" or "aac" or "ogg" or "opus" or "wav" or "flac" or "aiff" or "aif" or "wma";
        var hasCustomAudioParams = request.AudioSampleRate is 44100 or 48000 ||
                                   request.AudioChannels is 1 or 2 ||
                                   request.AudioVbrQuality.HasValue;
        var keepOriginalDirectAudio = request.Mode == DownloadMode.AudioOnly &&
                                      isDirectAudioFile &&
                                      request.PreserveOriginalAudioQuality &&
                                      !request.HasClipRange &&
                                      !hasCustomAudioParams;

        var needsFfmpegPostProcess = !isImageJob && !keepOriginalDirectAudio && (
            request.Mode == DownloadMode.AudioOnly ||
            request.HasClipRange ||
            (request.RequiresConversion && request.Mode is DownloadMode.QuickMp4 or DownloadMode.Video) ||
            (request.Mode == DownloadMode.Video && !string.Equals(sourceExt, targetExt, StringComparison.OrdinalIgnoreCase)) ||
            (request.Mode == DownloadMode.QuickMp4 && !string.Equals(sourceExt, "mp4", StringComparison.OrdinalIgnoreCase)));

        if (needsFfmpegPostProcess)
        {
            if (!_dependencies.TryResolveVerifiedFfmpegPair(out var ffmpegPath, out _, out _))
            {
                try { File.Delete(partPath); } catch { }
                throw new DownloadFailureException(new ClassifiedError(
                    DownloadErrorKind.OutdatedDependencies,
                    "Error_MissingFfmpeg",
                    "Verified FFmpeg and FFprobe binaries are required for audio extraction, trimming, or container conversion."));
            }

            lock (_jobStateLock)
            {
                job.Status = DownloadStatus.Converting;
                job.SpeedBytesPerSecond = 0;
                job.EtaSeconds = null;
                job.UpdatedAtUtc = DateTime.UtcNow;
            }
            JobUpdated?.Invoke(this, SnapshotJob(job));

            var tempOut = Path.Combine(workDir, $"dir_{Guid.NewGuid():N}.{targetExt}");

            var ffArgs = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-protocol_whitelist", "file,pipe"
            };

            if (request.ClipStartSeconds is > 0)
            {
                ffArgs.Add("-ss");
                ffArgs.Add(ByteFormatter.FormatYtDlpSectionTime(request.ClipStartSeconds.Value));
            }

            ffArgs.Add("-i");
            ffArgs.Add(partPath);

            if (request.ClipEndSeconds.HasValue)
            {
                var dur = request.ClipEndSeconds.Value - Math.Max(0, request.ClipStartSeconds ?? 0);
                if (dur > 0)
                {
                    ffArgs.Add("-t");
                    ffArgs.Add(dur.ToString("0.###", CultureInfo.InvariantCulture));
                }
            }

            var normalizedInDirectPass = false;
            if (request.Mode == DownloadMode.AudioOnly)
            {
                ffArgs.Add("-vn");
                if (request.PreserveOriginalAudioQuality && !hasCustomAudioParams && !request.NormalizeAudio)
                {
                    ffArgs.AddRange(["-c:a", "copy"]);
                }
                else
                {
                    var sampleRateForPass = request.AudioSampleRate;
                    var channelsForPass = request.AudioChannels;
                    if (request.NormalizeAudio)
                    {
                        ffArgs.AddRange(["-af", LocalMediaConverterService.BuildLoudnormFilter(request.LoudnessTargetLufs)]);
                        var (_, probedSr, probedCh, probedCodec, _) = await ProbeAudioStreamPropertiesAsync(partPath, cancellationToken).ConfigureAwait(false);
                        sampleRateForPass = LocalMediaConverterService.ResolveLoudnormOutputSampleRate(
                            "." + targetExt,
                            request.AudioFormat == AudioFormat.Alac ? "alac" : probedCodec,
                            request.AudioSampleRate,
                            probedSr);
                        if (channelsForPass is not (1 or 2) && probedCh is 1 or 2)
                            channelsForPass = probedCh.Value;
                        normalizedInDirectPass = true;
                    }

                    LocalMediaConverterService.AppendAudioEncodeArguments(
                        ffArgs,
                        request.AudioFormat,
                        request.AudioBitrate,
                        sampleRateForPass,
                        channelsForPass,
                        request.AudioVbrQuality);
                }
            }
            else if (request.HasClipRange || request.RequiresConversion || targetExt is "webm" or "avi")
            {
                var targetContainer = request.Mode == DownloadMode.QuickMp4 ? VideoContainer.Mp4 : request.VideoContainer;
                var codecForEncode = request.Mode == DownloadMode.QuickMp4
                    ? VideoCodecPreference.H264
                    : request.CodecPreference != VideoCodecPreference.Auto
                        ? request.CodecPreference
                        : targetExt == "webm" ? VideoCodecPreference.Vp9 : VideoCodecPreference.H264;

                var hwCaps = request.HardwareAcceleration != HardwareAccelerationMode.CpuOnly
                    ? await _hwDetector.DetectAsync(ffmpegPath, cancellationToken).ConfigureAwait(false)
                    : null;

                if (codecForEncode is VideoCodecPreference.H264 or VideoCodecPreference.H265)
                    ffArgs.AddRange(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"]);

                var encArgs = YtDlpArgumentBuilder.BuildFfmpegVideoEncoderArgs(
                    codecForEncode,
                    request.HardwareAcceleration,
                    hwCaps,
                    _settingsService.Current.ConversionPreset,
                    targetContainer).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                ffArgs.AddRange(encArgs);

                if (targetExt == "webm")
                    ffArgs.AddRange(["-c:a", "libopus", "-b:a", "160k"]);
                else
                    ffArgs.AddRange(["-c:a", "aac", "-b:a", "192k"]);

                if (targetExt is "mp4" or "mov")
                    ffArgs.AddRange(["-movflags", "+faststart"]);
            }
            else
            {
                ffArgs.AddRange(["-c:v", "copy", "-c:a", "copy"]);
                if (targetExt is "mp4" or "mov")
                    ffArgs.AddRange(["-movflags", "+faststart"]);
            }
            ffArgs.Add(tempOut);

            try
            {
                var res = await _runner.RunBufferedAsync(ffmpegPath, ffArgs, timeout: TimeSpan.FromMinutes(30), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (res.ExitCode != 0 || !File.Exists(tempOut) || new FileInfo(tempOut).Length <= 0)
                {
                    try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                    try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                    throw new DownloadFailureException(ErrorClassifier.Classify(res.StandardError));
                }

                try { File.Delete(partPath); } catch { }
                return new StagedJobOutput(tempOut, [], [], AudioAlreadyNormalized: normalizedInDirectPass);
            }
            catch
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                throw;
            }
        }

        var stagedMedia = Path.Combine(workDir, $"media.{plannedExt}");
        File.Move(partPath, stagedMedia, overwrite: true);
        return new StagedJobOutput(stagedMedia, [], []);
    }

    private static void ValidateDirectHttpResponseHeaders(HttpResponseMessage resp, bool isImageJob)
    {
        if (resp.Content.Headers.ContentLength is <= 0)
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.MediaUnavailable,
                "Error_MediaUnavailable",
                "Remote server returned an empty (0-byte) Content-Length for direct media."));
        }

        var mediaType = resp.Content.Headers.ContentType?.MediaType?.Trim();
        if (string.IsNullOrWhiteSpace(mediaType))
            return;

        if (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/problem+json", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/problem+xml", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/javascript", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/ecmascript", StringComparison.OrdinalIgnoreCase))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.MediaUnavailable,
                "Error_MediaUnavailable",
                $"Remote server returned incompatible textual response ({mediaType}) instead of media."));
        }

        if (isImageJob &&
            (mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
             mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.MediaUnavailable,
                "Error_MediaUnavailable",
                $"Remote server returned non-image media type ({mediaType}) for an image download."));
        }

        if (!isImageJob && mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.MediaUnavailable,
                "Error_MediaUnavailable",
                $"Remote server returned an image ({mediaType}) instead of video/audio media."));
        }
    }

    private static bool ValidatePartialResumeResponse(
        HttpResponseMessage resp,
        long expectedRangeStart,
        DirectResumeMetadata? previousMeta,
        out long? totalLength,
        out string? failureReason)
    {
        totalLength = null;
        failureReason = null;

        var cr = resp.Content.Headers.ContentRange;
        if (cr is null ||
            !string.Equals(cr.Unit, "bytes", StringComparison.OrdinalIgnoreCase) ||
            !cr.From.HasValue ||
            !cr.To.HasValue)
        {
            failureReason = "Missing or non-byte Content-Range header on HTTP 206.";
            return false;
        }

        if (cr.From.Value != expectedRangeStart)
        {
            failureReason = $"Content-Range start ({cr.From.Value}) does not match local partial offset ({expectedRangeStart}).";
            return false;
        }

        if (cr.To.Value < cr.From.Value)
        {
            failureReason = $"Content-Range end ({cr.To.Value}) precedes start ({cr.From.Value}).";
            return false;
        }

        if (cr.HasLength)
        {
            if (cr.Length!.Value <= 0 || cr.To.Value >= cr.Length.Value)
            {
                failureReason = $"Content-Range bounds ({cr.From.Value}-{cr.To.Value}/{cr.Length.Value}) are invalid.";
                return false;
            }

            if (previousMeta?.TotalLength is > 0 && cr.Length.Value != previousMeta.TotalLength.Value)
            {
                failureReason = $"Content-Range total length ({cr.Length.Value}) changed from previous ({previousMeta.TotalLength.Value}).";
                return false;
            }

            totalLength = cr.Length.Value;
        }
        else if (previousMeta?.TotalLength is > 0)
        {
            totalLength = previousMeta.TotalLength.Value;
        }

        var expectedSpan = cr.To.Value - cr.From.Value + 1;
        if (resp.Content.Headers.ContentLength.HasValue && resp.Content.Headers.ContentLength.Value != expectedSpan)
        {
            failureReason = $"Content-Length ({resp.Content.Headers.ContentLength.Value}) disagrees with Content-Range span ({expectedSpan}).";
            return false;
        }

        // RFC 9110 §15.3.7.3: Never combine partial responses with a weak ETag or mismatched representation validator
        var currentEtag = resp.Headers.ETag;
        if (currentEtag is { IsWeak: true })
        {
            failureReason = "Weak ETag cannot validate byte-range combination.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(previousMeta?.StrongETag))
        {
            if (currentEtag is null || !string.Equals(currentEtag.Tag, previousMeta.StrongETag, StringComparison.Ordinal))
            {
                failureReason = "Strong ETag changed or was omitted on HTTP 206 response.";
                return false;
            }
        }
        else if (previousMeta?.LastModified.HasValue == true)
        {
            var currentLm = resp.Content.Headers.LastModified;
            if (!currentLm.HasValue || currentLm.Value != previousMeta.LastModified.Value)
            {
                failureReason = "Last-Modified validator changed or was omitted on HTTP 206 response.";
                return false;
            }
        }

        return true;
    }

    private static DirectResumeMetadata? TryLoadResumeMetadata(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath))
                return null;
            var json = File.ReadAllText(metaPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<DirectResumeMetadata>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void TrySaveResumeMetadata(string metaPath, DirectResumeMetadata metadata)
    {
        try
        {
            var json = JsonSerializer.Serialize(metadata, JsonOptions);
            File.WriteAllText(metaPath, json, new UTF8Encoding(false));
        }
        catch
        {
            // Best-effort resume validator sidecar
        }
    }

    private async Task ValidateDirectDownloadedContentAsync(
        string partPath,
        string metaPath,
        DownloadRequest request,
        string plannedExt,
        long? expectedFinalBytes,
        bool isImageJob,
        CancellationToken cancellationToken)
    {
        void DiscardInvalidPart()
        {
            TryDeleteFileWithRetry(partPath);
            TryDeleteFileWithRetry(metaPath);
        }

        if (!File.Exists(partPath))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.MediaUnavailable,
                "Error_MediaUnavailable",
                "Direct download did not produce a staged media file."));
        }

        var actualLength = new FileInfo(partPath).Length;
        if (actualLength <= 0)
        {
            DiscardInvalidPart();
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.MediaUnavailable,
                "Error_MediaUnavailable",
                "Downloaded media file was empty (0 bytes)."));
        }

        if (expectedFinalBytes.HasValue && actualLength != expectedFinalBytes.Value)
        {
            DiscardInvalidPart();
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.Interrupted,
                "Error_Interrupted",
                $"Downloaded file was truncated ({actualLength} of {expectedFinalBytes.Value} expected bytes)."));
        }

        if (LooksLikeTextDocumentPayload(partPath))
        {
            DiscardInvalidPart();
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.MediaUnavailable,
                "Error_MediaUnavailable",
                "Downloaded payload appears to be HTML/XML/JSON text rather than binary media."));
        }

        if (isImageJob)
        {
            var expectedFormatForCheck = request.TargetImageFormat == ImageFormat.Original &&
                                         !string.IsNullOrWhiteSpace(request.DirectMediaExtension)
                ? plannedExt
                : null;

            if (!LocalImageProcessingService.TryValidateImageFile(partPath, expectedFormatForCheck, out _, out var imgErr))
            {
                DiscardInvalidPart();
                throw new DownloadFailureException(new ClassifiedError(
                    DownloadErrorKind.MediaUnavailable,
                    "Error_MediaUnavailable",
                    imgErr ?? "Downloaded image failed signature or decode validation."));
            }
            return;
        }

        // For non-image direct media, validate playable streams with FFprobe whenever a verified FFmpeg/FFprobe pair is present
        if (_dependencies.TryResolveVerifiedFfmpegPair(out _, out var ffprobePath, out _))
        {
            var (vcodec, _, hasAudio, _) = await ProbeCodecsAsync(ffprobePath, partPath, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(vcodec) && !hasAudio)
            {
                DiscardInvalidPart();
                throw new DownloadFailureException(new ClassifiedError(
                    DownloadErrorKind.MediaUnavailable,
                    "Error_MediaUnavailable",
                    "Downloaded media file could not be decoded by FFprobe (no playable streams)."));
            }
        }
    }

    private static bool LooksLikeTextDocumentPayload(string filePath)
    {
        try
        {
            var probe = new byte[512];
            int read;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                read = fs.Read(probe, 0, probe.Length);
            }

            if (read <= 0)
                return false;

            // Skip optional UTF-8 BOM and leading ASCII whitespace
            var idx = 0;
            if (read >= 3 && probe[0] == 0xEF && probe[1] == 0xBB && probe[2] == 0xBF)
                idx = 3;
            while (idx < read && probe[idx] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                idx++;

            if (idx >= read)
                return true; // Whitespace-only payload

            var sample = Encoding.ASCII.GetString(probe, idx, Math.Min(read - idx, 128));
            return sample.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("<head", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("<body", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("<script", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("{\"error", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("{\"message", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private async Task<StagedJobOutput> ExecuteThumbnailOnlyDownloadAsync(
        DownloadJob job,
        DownloadRequest request,
        string plannedOutputPath,
        string workDir,
        CancellationToken cancellationToken)
    {
        var partPath = Path.Combine(workDir, "thumb_raw.part");
        var wantPng = request.ThumbnailFormat == ThumbnailImageFormat.Png;
        var stagedThumbExt = wantPng ? "png" : "jpg";
        var stagedThumbPath = Path.Combine(workDir, $"thumb.{stagedThumbExt}");

        // 1. Fast path: fetch direct thumbnail URL via hardened PublicNetworkAddress HttpClient
        if (!string.IsNullOrWhiteSpace(request.ThumbnailUrl) && UrlValidator.Validate(request.ThumbnailUrl).IsValid)
        {
            try
            {
                using var thumbCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                thumbCts.CancelAfter(HttpHeadersTimeout);
                using var req = new HttpRequestMessage(HttpMethod.Get, request.ThumbnailUrl);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36");
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, thumbCts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode && (resp.Content.Headers.ContentLength is null || resp.Content.Headers.ContentLength <= MaxThumbnailDownloadBytes))
                {
                    await using var rawStream = await resp.Content.ReadAsStreamAsync(thumbCts.Token).ConfigureAwait(false);
                    using var ms = new MemoryStream();
                    var buf = new byte[16384];
                    int r;
                    long total = 0;
                    while ((r = await rawStream.ReadAsync(buf, thumbCts.Token).ConfigureAwait(false)) > 0)
                    {
                        total += r;
                        if (total > MaxThumbnailDownloadBytes)
                            throw new InvalidOperationException("Thumbnail exceeded maximum allowed size.");
                        ms.Write(buf, 0, r);
                    }
                    var bytes = ms.ToArray();
                    if (bytes.Length >= 32)
                    {
                        await File.WriteAllBytesAsync(partPath, bytes, cancellationToken).ConfigureAwait(false);
                        lock (_jobStateLock)
                        {
                            job.DownloadedBytes = bytes.Length;
                            job.TotalBytes = bytes.Length;
                            job.ProgressPercent = 70;
                            job.UpdatedAtUtc = DateTime.UtcNow;
                        }
                        JobUpdated?.Invoke(this, SnapshotJob(job));

                        var isPng = bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
                        var isJpg = bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

                        if ((wantPng && isPng) || (!wantPng && isJpg))
                        {
                            File.Move(partPath, stagedThumbPath, overwrite: true);
                            return new StagedJobOutput(stagedThumbPath, [], []);
                        }

                        if (_dependencies.TryResolveVerifiedFfmpegPair(out var ffmpegPath, out _, out _))
                        {
                            lock (_jobStateLock)
                            {
                                job.Status = DownloadStatus.Converting;
                                job.UpdatedAtUtc = DateTime.UtcNow;
                            }
                            JobUpdated?.Invoke(this, SnapshotJob(job));

                            var ffArgs = new List<string>
                            {
                                "-y", "-hide_banner", "-loglevel", "error",
                                "-protocol_whitelist", "file,pipe",
                                "-i", partPath,
                                "-frames:v", "1"
                            };
                            if (!wantPng)
                            {
                                ffArgs.AddRange(["-q:v", "2"]);
                            }
                            ffArgs.Add(stagedThumbPath);

                            var conv = await _runner.RunBufferedAsync(ffmpegPath, ffArgs, cancellationToken: cancellationToken).ConfigureAwait(false);
                            if (conv.ExitCode == 0 && File.Exists(stagedThumbPath))
                            {
                                try { File.Delete(partPath); } catch { }
                                return new StagedJobOutput(stagedThumbPath, [], []);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn("DownloadManager", $"Direct thumbnail fetch fallback to yt-dlp: {ex.Message}");
            }
            finally
            {
                if (File.Exists(partPath))
                    try { File.Delete(partPath); } catch { }
            }
        }

        // 2. Fallback: yt-dlp --skip-download --write-thumbnail --convert-thumbnails
        if (!_dependencies.TryResolveVerifiedTool("yt-dlp.exe", out var ytDlpPath))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.OutdatedDependencies,
                "Error_MissingYtDlp",
                "Verified yt-dlp executable was not found."));
        }

        string? ffmpegDir = _dependencies.TryResolveVerifiedFfmpegPair(out _, out _, out var verifiedThumbFfDir)
            ? verifiedThumbFfDir
            : null;

        var thumbWorkDir = Path.Combine(workDir, "ytdl_thumb");
        Directory.CreateDirectory(thumbWorkDir);
        var args = YtDlpArgumentBuilder.BuildArguments(
            request,
            Path.Combine(thumbWorkDir, "thumb"),
            ffmpegDir,
            hwCaps: null,
            _settingsService.Current.ConversionPreset,
            preferRemuxOverRecode: true);

        var res = await _runner.RunBufferedAsync(ytDlpPath, args, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (res.ExitCode != 0)
            throw new DownloadFailureException(ErrorClassifier.Classify(res.StandardError));

        var targetExt = wantPng ? ".png" : ".jpg";
        var produced = Directory.GetFiles(thumbWorkDir, "thumb.*")
            .OrderByDescending(f => f.EndsWith(targetExt, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => new FileInfo(f).Length)
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(produced) || !File.Exists(produced))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.MediaUnavailable,
                "Error_MediaUnavailable",
                "No thumbnail file was produced by extractor."));
        }

        return new StagedJobOutput(produced, [], []);
    }

    private async Task<StagedJobOutput> ExecuteSubtitlesOnlyDownloadAsync(
        DownloadJob job,
        DownloadRequest request,
        string plannedOutputPath,
        string workDir,
        CancellationToken cancellationToken)
    {
        if (!_dependencies.TryResolveVerifiedTool("yt-dlp.exe", out var ytDlpPath))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.OutdatedDependencies,
                "Error_MissingYtDlp",
                "Verified yt-dlp executable was not found."));
        }

        string? ffmpegDir = _dependencies.TryResolveVerifiedFfmpegPair(out _, out _, out var verifiedSubFfDir)
            ? verifiedSubFfDir
            : null;

        var subWorkDir = Path.Combine(workDir, "ytdl_sub");
        Directory.CreateDirectory(subWorkDir);
        lock (_jobStateLock)
        {
            job.Status = DownloadStatus.Downloading;
            job.ProgressPercent = 25;
            job.UpdatedAtUtc = DateTime.UtcNow;
        }
        JobUpdated?.Invoke(this, SnapshotJob(job));

        var args = YtDlpArgumentBuilder.BuildArguments(
            request,
            Path.Combine(subWorkDir, "subtitle"),
            ffmpegDir,
            hwCaps: null,
            _settingsService.Current.ConversionPreset,
            preferRemuxOverRecode: true);

        var res = await _runner.RunBufferedAsync(ytDlpPath, args, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (res.ExitCode != 0)
            throw new DownloadFailureException(ErrorClassifier.Classify(res.StandardError));

        var subFiles = Directory.GetFiles(subWorkDir, "subtitle.*")
            .Where(f => f.EndsWith(".srt", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (subFiles.Count == 0)
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.NoSubtitlesAvailable,
                "Error_NoSubtitlesAvailable",
                "No subtitles or automatic captions were available for the requested languages."));
        }

        // Pick best matching file following user's preferred language order (e.g., pt,en,es)
        var chosen = SelectPreferredSubtitleFile(subFiles, request.SubtitleLanguages);

        if (request.SubtitleFormat == SubtitleExportFormat.Txt)
        {
            lock (_jobStateLock)
            {
                job.Status = DownloadStatus.Converting;
                job.ProgressPercent = 85;
                job.UpdatedAtUtc = DateTime.UtcNow;
            }
            JobUpdated?.Invoke(this, SnapshotJob(job));

            var rawSub = await File.ReadAllTextAsync(chosen, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            var cleanText = SubtitleCleaner.ConvertToPlainText(rawSub);
            var stagedTxt = Path.Combine(workDir, "subtitle.txt");
            await File.WriteAllTextAsync(stagedTxt, cleanText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
            return new StagedJobOutput(stagedTxt, [], []);
        }

        return new StagedJobOutput(chosen, [], []);
    }

    private void HandleYtDlpOutputLine(DownloadJob job, string line, YtDlpProgressTracker tracker)
    {
        if (line.StartsWith(YtDlpArgumentBuilder.ProgressPrefix, StringComparison.Ordinal))
        {
            DownloadJob? snapshotToEmit = null;
            lock (tracker.SyncRoot)
            {
                lock (_jobStateLock)
                {
                    ParseYtDlpProgress(job, line[YtDlpArgumentBuilder.ProgressPrefix.Length..], tracker);
                    if (tracker.LastUiNotify.ElapsedMilliseconds >= 120)
                    {
                        tracker.LastUiNotify.Restart();
                        job.UpdatedAtUtc = DateTime.UtcNow;
                        snapshotToEmit = job.CloneSnapshot();
                    }
                }
            }

            if (snapshotToEmit is not null)
                JobUpdated?.Invoke(this, snapshotToEmit);
        }
        else if (line.StartsWith(YtDlpArgumentBuilder.PostProcessPrefix, StringComparison.Ordinal))
        {
            var ppInfo = line[YtDlpArgumentBuilder.PostProcessPrefix.Length..];
            DownloadJob snapshot;
            lock (tracker.SyncRoot)
            {
                lock (_jobStateLock)
                {
                    job.Status = ppInfo.Contains("Merger", StringComparison.OrdinalIgnoreCase)
                        ? DownloadStatus.Merging
                        : DownloadStatus.Converting;
                    job.SpeedBytesPerSecond = 0;
                    job.EtaSeconds = null;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                    snapshot = job.CloneSnapshot();
                }
            }
            JobUpdated?.Invoke(this, snapshot);
        }
        else if (line.StartsWith(YtDlpArgumentBuilder.FinalFilePrefix, StringComparison.Ordinal))
        {
            var candidate = line[YtDlpArgumentBuilder.FinalFilePrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                lock (tracker.SyncRoot)
                {
                    tracker.DetectedFinalPath = candidate;
                }
            }
        }
    }

    private static void ParseYtDlpProgress(DownloadJob job, string payload, YtDlpProgressTracker tracker)
    {
        var parts = payload.Split('|');
        if (parts.Length < 6) return;

        var hasDl = long.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var dl) && dl >= 0;
        long parsedTot = 0;
        if (long.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var tot) && tot > 0)
            parsedTot = tot;
        else if (long.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var est) && est > 0)
            parsedTot = est;

        // Detect transition from stream 1 (video) to stream 2 (audio) so progress stays monotonic instead of jumping 100% -> 0% (P2-06)
        if (hasDl && tracker.CurrentStreamDownloaded > 16_384 && dl < tracker.CurrentStreamDownloaded * 0.5)
        {
            tracker.PreviousStreamsTotalBytes += Math.Max(tracker.CurrentStreamTotal, tracker.CurrentStreamDownloaded);
            tracker.CurrentStreamDownloaded = 0;
            tracker.CurrentStreamTotal = 0;
        }

        if (hasDl)
            tracker.CurrentStreamDownloaded = dl;
        if (parsedTot > 0)
            tracker.CurrentStreamTotal = parsedTot;
        else if (hasDl && tracker.CurrentStreamTotal > 0 && dl < tracker.CurrentStreamTotal * 0.25 && tracker.PreviousStreamsTotalBytes > 0)
            tracker.CurrentStreamTotal = 0;

        job.DownloadedBytes = tracker.PreviousStreamsTotalBytes + tracker.CurrentStreamDownloaded;
        job.TotalBytes = tracker.CurrentStreamTotal > 0
            ? tracker.PreviousStreamsTotalBytes + tracker.CurrentStreamTotal
            : null;

        // Clear stale speed / ETA whenever yt-dlp reports NA (P2-06)
        if (double.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var spd) && spd >= 0)
            job.SpeedBytesPerSecond = spd;
        else
            job.SpeedBytesPerSecond = 0;

        if (double.TryParse(parts[4], NumberStyles.Any, CultureInfo.InvariantCulture, out var eta) && eta >= 0)
            job.EtaSeconds = (int)Math.Round(eta);
        else
            job.EtaSeconds = null;

        double? computedPct = null;
        if (job.TotalBytes is > 0 && job.DownloadedBytes >= 0)
        {
            computedPct = Math.Clamp(job.DownloadedBytes * 100.0 / job.TotalBytes.Value, 0, 99.5);
        }
        else
        {
            var pctRaw = parts[5].Replace("%", string.Empty, StringComparison.Ordinal).Trim();
            if (double.TryParse(pctRaw, NumberStyles.Any, CultureInfo.InvariantCulture, out var pct))
            {
                computedPct = Math.Clamp(pct, 0, 99.5);
            }
        }

        if (computedPct.HasValue)
        {
            // Never regress progress within the same download run across split streams
            job.ProgressPercent = job.ProgressPercent < 0
                ? computedPct.Value
                : Math.Max(job.ProgressPercent, computedPct.Value);
        }

        job.Status = DownloadStatus.Downloading;
    }

    private void CheckDiskSpaceOrThrow(string targetDir, DownloadRequest request, string currentJobId)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(targetDir));
            if (string.IsNullOrWhiteSpace(root)) return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;

            var baseEstimate = request.EstimatedBytes ?? 25L * 1024 * 1024;
            // Merging separate video+audio or re-encoding requires roughly 2x file size temporarily (P2-16)
            var multiplier = request.RequiresConversion || request.Mode is DownloadMode.QuickMp4 or DownloadMode.Video ? 2L : 1L;
            var required = (baseEstimate * multiplier) + (50L * 1024 * 1024);

            // Account for remaining bytes of other active downloads targeting the same volume
            lock (_jobStateLock)
            {
                foreach (var activeId in _activeControls.Keys)
                {
                    if (activeId == currentJobId || !_jobs.TryGetValue(activeId, out var other))
                        continue;
                    if (string.IsNullOrWhiteSpace(other.OutputFilePath))
                        continue;
                    var otherRoot = Path.GetPathRoot(other.OutputFilePath);
                    if (string.Equals(otherRoot, root, StringComparison.OrdinalIgnoreCase) && other.TotalBytes is > 0)
                    {
                        var remaining = Math.Max(0, other.TotalBytes.Value - other.DownloadedBytes);
                        required += remaining;
                    }
                }
            }

            if (drive.AvailableFreeSpace < required)
            {
                throw new DownloadFailureException(new ClassifiedError(
                    DownloadErrorKind.InsufficientDiskSpace,
                    "Error_InsufficientDiskSpace",
                    $"Available free space ({ByteFormatter.FormatBytes(drive.AvailableFreeSpace)}) is lower than required ({ByteFormatter.FormatBytes(required)})."));
            }
        }
        catch (DownloadFailureException)
        {
            throw;
        }
        catch
        {
            // Ignore UNC/network share DriveInfo exceptions
        }
    }

    /// <summary>
    /// Legacy/migration helper that removes ONLY exact, unambiguous partial sidecar names
    /// directly corresponding to <paramref name="plannedOutputPath"/> (never inferring ownership
    /// from shared filename stems/prefixes or directory path segments).
    /// </summary>
    public static void CleanupPartialFiles(string? plannedOutputPath)
    {
        if (string.IsNullOrWhiteSpace(plannedOutputPath)) return;
        try
        {
            var fullPlannedPath = Path.GetFullPath(plannedOutputPath);
            var dir = Path.GetDirectoryName(fullPlannedPath);
            var exactFileName = Path.GetFileName(fullPlannedPath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || string.IsNullOrWhiteSpace(exactFileName))
                return;

            var exactCandidates = new[]
            {
                Path.Combine(dir, exactFileName + ".part"),
                Path.Combine(dir, exactFileName + ".ytdl")
            };

            foreach (var candidate in exactCandidates)
            {
                try
                {
                    if (File.Exists(candidate))
                        File.Delete(candidate);
                }
                catch { }
            }

            // Strictly match "<exactFileName>.part-Frag<digits>[.part]" on the filename itself
            // so directory names containing ".part-Frag" or unrelated user files are never deleted.
            var fragPrefix = exactFileName + ".part-Frag";
            foreach (var file in Directory.GetFiles(dir, fragPrefix + "*"))
            {
                var fileName = Path.GetFileName(file);
                if (!IsExactFragmentFileName(fileName, fragPrefix))
                    continue;

                try { File.Delete(file); } catch { }
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    public static string GetJobStagingDirectory(string targetDirectory, string jobId)
    {
        var rawId = string.IsNullOrWhiteSpace(jobId) ? Guid.NewGuid().ToString("N") : jobId.Trim();
        var shortId = rawId.Length > 12 ? rawId[..12] : rawId;
        var safeId = FilenameSanitizer.SanitizeSegment(shortId, "job", 16);
        return Path.Combine(Path.GetFullPath(targetDirectory), $".d2u_job_{safeId}");
    }

    private string EnsureJobStagingDirectory(string targetDirectory, string jobId)
    {
        var workDir = GetJobStagingDirectory(targetDirectory, jobId);
        Directory.CreateDirectory(workDir);
        var artifacts = _jobArtifacts.GetOrAdd(jobId, _ => new JobTempArtifacts());
        artifacts.RegisterDirectory(workDir);
        return workDir;
    }

    private void RegisterExistingStagingDirectoryIfPresent(DownloadJob job)
    {
        try
        {
            string? targetDir = null;
            if (!string.IsNullOrWhiteSpace(job.OutputFilePath))
            {
                targetDir = Path.GetDirectoryName(job.OutputFilePath);
            }
            else if (!string.IsNullOrWhiteSpace(job.RequestJson))
            {
                var req = DeserializeRequest(job);
                targetDir = FilenameSanitizer.ResolveTargetDirectory(
                    req.OutputDirectory,
                    req.OrganizeByPlatform,
                    req.PlatformName,
                    req.CreatePlaylistSubfolder ? req.PlaylistTitle : null,
                    req.OrganizeByAuthor,
                    req.Author,
                    req.OrganizeByAlbum,
                    req.Album ?? req.PlaylistTitle,
                    req.OrganizeByDate,
                    req.UploadDate);
            }

            if (string.IsNullOrWhiteSpace(targetDir))
                return;

            var workDir = GetJobStagingDirectory(targetDir, job.Id);
            if (Directory.Exists(workDir))
            {
                var artifacts = _jobArtifacts.GetOrAdd(job.Id, _ => new JobTempArtifacts());
                artifacts.RegisterDirectory(workDir);
            }
        }
        catch
        {
            // Best-effort staging registration on queue restore
        }
    }

    private void CleanupJobArtifacts(string jobId)
    {
        if (!_jobArtifacts.TryRemove(jobId, out var artifacts))
            return;

        var (files, directories) = artifacts.Snapshot();
        foreach (var file in files)
        {
            TryDeleteFileWithRetry(file);
        }

        foreach (var dir in directories)
        {
            TryDeleteOwnedDirectoryWithRetry(dir);
        }
    }

    private void CleanupEmptyJobDirectory(string jobId)
    {
        if (!_jobArtifacts.TryGetValue(jobId, out var artifacts))
            return;

        var (_, directories) = artifacts.Snapshot();
        var allRemoved = true;
        foreach (var dir in directories)
        {
            try
            {
                if (!Directory.Exists(dir))
                    continue;

                var hasNonEmptyFiles = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                    .Any(f =>
                    {
                        try { return new FileInfo(f).Length > 0; }
                        catch { return true; }
                    });

                if (!hasNonEmptyFiles)
                    TryDeleteOwnedDirectoryWithRetry(dir);
                else
                    allRemoved = false;
            }
            catch
            {
                allRemoved = false;
            }
        }

        if (allRemoved)
            _jobArtifacts.TryRemove(jobId, out _);
    }

    private static void TryDeleteFileWithRetry(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            catch
            {
                if (attempt < 4)
                    Thread.Sleep(50);
            }
        }
    }

    private static void TryDeleteOwnedDirectoryWithRetry(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            return;

        var dirName = Path.GetFileName(dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!dirName.StartsWith(".d2u_job_", StringComparison.OrdinalIgnoreCase))
            return;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(dirPath))
                    Directory.Delete(dirPath, recursive: true);
                return;
            }
            catch
            {
                if (attempt < 4)
                    Thread.Sleep(60);
            }
        }
    }

    private static bool IsExactFragmentFileName(string fileName, string fragPrefix)
    {
        if (!fileName.StartsWith(fragPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var suffix = fileName[fragPrefix.Length..];
        if (suffix.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            suffix = suffix[..^5];

        if (suffix.Length == 0)
            return false;

        foreach (var ch in suffix)
        {
            if (!char.IsAsciiDigit(ch))
                return false;
        }

        return true;
    }

    private static bool IsPartialFileName(string fileName) =>
        fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) ||
        fileName.Contains(".part-Frag", StringComparison.OrdinalIgnoreCase);

    private static bool IsSubtitleExtension(string? ext) =>
        ext?.ToLowerInvariant() is ".vtt" or ".srt" or ".ass" or ".ssa" or ".ttml" or ".srv1" or ".srv2" or ".srv3" or ".json3";

    private static bool IsThumbnailExtension(string? ext) =>
        ext?.ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp";

    private static string SelectPreferredSubtitleFile(IReadOnlyList<string> subFiles, string? subtitleLanguages)
    {
        var preferredLangs = (subtitleLanguages ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.Equals("all", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        foreach (var lang in preferredLangs)
        {
            var match = subFiles.FirstOrDefault(f =>
            {
                var name = Path.GetFileNameWithoutExtension(f);
                return name.EndsWith($".{lang}", StringComparison.OrdinalIgnoreCase) ||
                       name.Contains($".{lang}-", StringComparison.OrdinalIgnoreCase) ||
                       name.Contains($".{lang}.", StringComparison.OrdinalIgnoreCase);
            });
            if (match is not null)
                return match;
        }

        return subFiles.OrderByDescending(f => new FileInfo(f).Length).First();
    }

    private string PromotePrimaryOutput(
        string stagedPath,
        string targetDir,
        string plannedOutputPath,
        DuplicateFilePolicy policy)
    {
        var plannedExt = Path.GetExtension(plannedOutputPath);
        var actualExt = Path.GetExtension(stagedPath);
        var sameExt = string.Equals(plannedExt, actualExt, StringComparison.OrdinalIgnoreCase);

        string destination;
        string? extraReservation = null;

        if (sameExt)
        {
            destination = plannedOutputPath;
        }
        else
        {
            var cleanExt = FilenameSanitizer.SanitizeExtension(actualExt);
            var baseName = Path.GetFileNameWithoutExtension(plannedOutputPath);
            lock (_pathReservationLock)
            {
                var (candidate, skipped) = FilenameSanitizer.ResolveUniqueFilePath(
                    targetDir,
                    baseName,
                    cleanExt,
                    policy,
                    path => File.Exists(path) || _reservedOutputPaths.ContainsKey(path));

                if (skipped)
                {
                    throw new DownloadFailureException(new ClassifiedError(
                        DownloadErrorKind.DuplicateFile,
                        "Error_DuplicateFile",
                        $"Skipped because file already exists: {Path.GetFileName(candidate)}"));
                }

                destination = candidate;
                extraReservation = candidate;
                _reservedOutputPaths[candidate] = 0;
            }
        }

        try
        {
            if (policy == DuplicateFilePolicy.Overwrite)
            {
                File.Move(stagedPath, destination, overwrite: true);
                return destination;
            }

            if (policy == DuplicateFilePolicy.Skip)
            {
                if (File.Exists(destination))
                {
                    throw new DownloadFailureException(new ClassifiedError(
                        DownloadErrorKind.DuplicateFile,
                        "Error_DuplicateFile",
                        $"Skipped because file already exists: {Path.GetFileName(destination)}"));
                }

                try
                {
                    File.Move(stagedPath, destination, overwrite: false);
                    return destination;
                }
                catch (IOException) when (File.Exists(destination))
                {
                    throw new DownloadFailureException(new ClassifiedError(
                        DownloadErrorKind.DuplicateFile,
                        "Error_DuplicateFile",
                        $"Skipped because file already exists: {Path.GetFileName(destination)}"));
                }
            }

            // AutoRename: never overwrite an existing file even under external file-system races
            try
            {
                File.Move(stagedPath, destination, overwrite: false);
                return destination;
            }
            catch (IOException) when (File.Exists(destination))
            {
                var cleanExt = FilenameSanitizer.SanitizeExtension(Path.GetExtension(destination));
                var baseName = Path.GetFileNameWithoutExtension(destination);
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    string freshPath;
                    lock (_pathReservationLock)
                    {
                        (freshPath, _) = FilenameSanitizer.ResolveUniqueFilePath(
                            targetDir,
                            baseName,
                            cleanExt,
                            DuplicateFilePolicy.AutoRename,
                            path => File.Exists(path) || _reservedOutputPaths.ContainsKey(path));
                        _reservedOutputPaths[freshPath] = 0;
                    }

                    try
                    {
                        File.Move(stagedPath, freshPath, overwrite: false);
                        return freshPath;
                    }
                    catch (IOException) when (File.Exists(freshPath) && attempt < 4)
                    {
                        // Retry with next unique suffix
                    }
                    finally
                    {
                        _reservedOutputPaths.TryRemove(freshPath, out _);
                    }
                }

                throw;
            }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(extraReservation))
                _reservedOutputPaths.TryRemove(extraReservation, out _);
        }
    }

    private string? PromoteSidecarFile(
        string stagedSidecarPath,
        string targetDir,
        string baseName,
        string extension,
        DuplicateFilePolicy policy)
    {
        if (string.IsNullOrWhiteSpace(stagedSidecarPath) || !File.Exists(stagedSidecarPath))
            return null;

        var cleanExt = FilenameSanitizer.SanitizeExtension(extension);
        string destination;
        lock (_pathReservationLock)
        {
            var (candidate, skipped) = FilenameSanitizer.ResolveUniqueFilePath(
                targetDir,
                baseName,
                cleanExt,
                policy,
                path => File.Exists(path) || _reservedOutputPaths.ContainsKey(path));

            if (skipped)
                return null;

            destination = candidate;
            _reservedOutputPaths[destination] = 0;
        }

        try
        {
            if (policy == DuplicateFilePolicy.Overwrite)
            {
                File.Move(stagedSidecarPath, destination, overwrite: true);
                return destination;
            }

            if (policy == DuplicateFilePolicy.Skip)
            {
                if (File.Exists(destination))
                    return null;

                try
                {
                    File.Move(stagedSidecarPath, destination, overwrite: false);
                    return destination;
                }
                catch (IOException) when (File.Exists(destination))
                {
                    return null;
                }
            }

            try
            {
                File.Move(stagedSidecarPath, destination, overwrite: false);
                return destination;
            }
            catch (IOException) when (File.Exists(destination))
            {
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    string freshPath;
                    lock (_pathReservationLock)
                    {
                        (freshPath, _) = FilenameSanitizer.ResolveUniqueFilePath(
                            targetDir,
                            baseName,
                            cleanExt,
                            DuplicateFilePolicy.AutoRename,
                            path => File.Exists(path) || _reservedOutputPaths.ContainsKey(path));
                        _reservedOutputPaths[freshPath] = 0;
                    }

                    try
                    {
                        File.Move(stagedSidecarPath, freshPath, overwrite: false);
                        return freshPath;
                    }
                    catch (IOException) when (File.Exists(freshPath) && attempt < 4)
                    {
                        // Retry with next unique suffix
                    }
                    finally
                    {
                        _reservedOutputPaths.TryRemove(freshPath, out _);
                    }
                }

                return null;
            }
        }
        finally
        {
            _reservedOutputPaths.TryRemove(destination, out _);
        }
    }

    internal void PromoteStagedSubtitles(
        IReadOnlyList<string> stagedSubtitles,
        string workDir,
        string targetDir,
        string finalBaseName,
        DuplicateFilePolicy policy)
    {
        foreach (var subPath in stagedSubtitles)
        {
            if (string.IsNullOrWhiteSpace(subPath) ||
                !File.Exists(subPath) ||
                !FilenameSanitizer.IsSubPathOf(subPath, workDir))
            {
                continue;
            }

            var fileName = Path.GetFileName(subPath);
            var ext = Path.GetExtension(fileName).TrimStart('.');
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var langSuffix = stem.StartsWith("media.", StringComparison.OrdinalIgnoreCase)
                ? stem["media.".Length..]
                : string.Empty;
            var sidecarBase = string.IsNullOrWhiteSpace(langSuffix)
                ? finalBaseName
                : $"{finalBaseName}.{langSuffix}";

            try
            {
                PromoteSidecarFile(subPath, targetDir, sidecarBase, ext, policy);
            }
            catch (Exception ex)
            {
                _logger.Warn("DownloadManager", $"Failed promoting subtitle sidecar (.{ext}): {ex.Message}");
            }
        }
    }

    private void PromoteStagedThumbnails(
        IReadOnlyList<string> stagedThumbnails,
        string workDir,
        string targetDir,
        string finalBaseName,
        DuplicateFilePolicy policy)
    {
        foreach (var thumbPath in stagedThumbnails)
        {
            if (string.IsNullOrWhiteSpace(thumbPath) ||
                !File.Exists(thumbPath) ||
                !FilenameSanitizer.IsSubPathOf(thumbPath, workDir))
            {
                continue;
            }

            var ext = Path.GetExtension(thumbPath).TrimStart('.');
            try
            {
                PromoteSidecarFile(thumbPath, targetDir, finalBaseName, ext, policy);
            }
            catch (Exception ex)
            {
                _logger.Warn("DownloadManager", $"Failed promoting thumbnail sidecar (.{ext}): {ex.Message}");
            }
        }
    }

    private async Task<string> TranscodeAudioFormatAsync(
        DownloadJob job,
        DownloadRequest request,
        string sourceFilePath,
        string ffmpegPath,
        CancellationToken cancellationToken)
    {
        var targetExt = FormatSelectionEngine.GetExtensionForAudioFormat(request.AudioFormat);
        var dir = Path.GetDirectoryName(sourceFilePath)!;
        var tempOut = Path.Combine(dir, $".d2u_aud_{Guid.NewGuid():N}.{targetExt}");

        lock (_jobStateLock)
        {
            job.Status = DownloadStatus.Converting;
            job.SpeedBytesPerSecond = 0;
            job.EtaSeconds = null;
            job.UpdatedAtUtc = DateTime.UtcNow;
        }
        JobUpdated?.Invoke(this, SnapshotJob(job));

        var ffArgs = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-protocol_whitelist", "file,pipe",
            "-i", sourceFilePath,
            "-vn"
        };
        LocalMediaConverterService.AppendAudioEncodeArguments(
            ffArgs,
            request.AudioFormat,
            request.AudioBitrate,
            request.AudioSampleRate,
            request.AudioChannels,
            request.AudioVbrQuality);
        ffArgs.Add(tempOut);

        try
        {
            var res = await _runner.RunBufferedAsync(ffmpegPath, ffArgs, timeout: TimeSpan.FromMinutes(30), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (res.ExitCode != 0 || !File.Exists(tempOut) || new FileInfo(tempOut).Length <= 0)
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                throw new DownloadFailureException(ErrorClassifier.Classify(res.StandardError));
            }

            var finalPath = Path.ChangeExtension(sourceFilePath, "." + targetExt);
            if (!string.Equals(sourceFilePath, finalPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(finalPath) &&
                request.DuplicatePolicy != DuplicateFilePolicy.Overwrite)
            {
                (finalPath, _) = FilenameSanitizer.ResolveUniqueFilePath(
                    dir,
                    Path.GetFileNameWithoutExtension(sourceFilePath),
                    targetExt,
                    DuplicateFilePolicy.AutoRename);
            }

            File.Move(tempOut, finalPath, overwrite: true);
            if (!string.Equals(sourceFilePath, finalPath, StringComparison.OrdinalIgnoreCase) && File.Exists(sourceFilePath))
            {
                try { File.Delete(sourceFilePath); } catch { }
            }
            return finalPath;
        }
        catch
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            throw;
        }
    }

    private async Task<string> PostProcessStagedAudioAsync(
        DownloadJob job,
        DownloadRequest request,
        string stagedFilePath,
        string workDir,
        bool audioAlreadyNormalized,
        CancellationToken cancellationToken)
    {
        var currentPath = stagedFilePath;

        // 1. Optional post-download loudness normalization (-14 / -16 / -23 LUFS) inside private staging area.
        // Skip if already applied in a single pass during direct audio transcode (avoids double lossy encode; BUG-016).
        if (request.NormalizeAudio && !audioAlreadyNormalized)
        {
            currentPath = await NormalizeAudioFileAsync(job, request, currentPath, workDir, cancellationToken).ConfigureAwait(false);
        }

        // 2. Structured audio tags & cover art (including ALAC, AIFF, WMA & direct RSS podcast episodes)
        if (_audioMetadataService is not null &&
            (request.PreserveMetadata || request.EmbedAudioCoverArt) &&
            _audioMetadataService.SupportsTagging(currentPath))
        {
            await ApplyAudioTagsAsync(job, request, currentPath, cancellationToken).ConfigureAwait(false);
        }

        return currentPath;
    }

    private async Task<string> NormalizeAudioFileAsync(
        DownloadJob job,
        DownloadRequest request,
        string filePath,
        string workDir,
        CancellationToken cancellationToken)
    {
        if (!_dependencies.TryResolveVerifiedFfmpegPair(out var ffmpegPath, out _, out _))
            return filePath;

        lock (_jobStateLock)
        {
            job.Status = DownloadStatus.Converting;
            job.SpeedBytesPerSecond = 0;
            job.EtaSeconds = null;
            job.UpdatedAtUtc = DateTime.UtcNow;
        }
        JobUpdated?.Invoke(this, SnapshotJob(job));

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ext)) ext = ".m4a";
        var tempOut = Path.Combine(workDir, $"norm_{Guid.NewGuid():N}{ext}");

        var (_, probedSr, probedCh, probedCodec, probedBitrateBps) = await ProbeAudioStreamPropertiesAsync(filePath, cancellationToken).ConfigureAwait(false);
        var sourceCodec = request.AudioFormat == AudioFormat.Alac ? "alac" : probedCodec;
        var effectiveSr = LocalMediaConverterService.ResolveLoudnormOutputSampleRate(
            ext,
            sourceCodec,
            request.AudioSampleRate,
            probedSr);
        var effectiveCh = request.AudioChannels is 1 or 2
            ? request.AudioChannels
            : (probedCh is > 0 ? probedCh.Value : 0);

        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-protocol_whitelist", "file,pipe",
            "-i", filePath,
            "-vn",
            "-af", LocalMediaConverterService.BuildLoudnormFilter(request.LoudnessTargetLufs)
        };

        var requestedExt = "." + FormatSelectionEngine.GetExtensionForAudioFormat(request.AudioFormat);
        if (!request.PreserveOriginalAudioQuality &&
            string.Equals(ext, requestedExt, StringComparison.OrdinalIgnoreCase))
        {
            LocalMediaConverterService.AppendAudioEncodeArguments(
                args,
                request.AudioFormat,
                request.AudioBitrate,
                effectiveSr,
                effectiveCh,
                request.AudioVbrQuality);
        }
        else
        {
            LocalMediaConverterService.AppendAudioCodecByExtension(
                args,
                ext,
                sourceCodec,
                request.PreserveOriginalAudioQuality ? AudioBitrate.Original : request.AudioBitrate,
                request.PreserveOriginalAudioQuality ? null : request.AudioVbrQuality,
                probedBitrateBps);
            args.AddRange(["-ar", effectiveSr.ToString(CultureInfo.InvariantCulture)]);
            if (effectiveCh > 0)
                args.AddRange(["-ac", effectiveCh.ToString(CultureInfo.InvariantCulture)]);
        }

        args.Add(tempOut);

        try
        {
            var res = await _runner.RunBufferedAsync(ffmpegPath, args, timeout: TimeSpan.FromMinutes(30), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (res.ExitCode == 0 && File.Exists(tempOut) && new FileInfo(tempOut).Length > 0)
            {
                File.Move(tempOut, filePath, overwrite: true);
                _logger.Info("DownloadManager", $"Normalized audio loudness ({request.LoudnessTargetLufs:F0} LUFS, {ext}).");
            }
            else
            {
                _logger.Warn("DownloadManager", $"Audio normalization skipped/failed ({ext}): {res.StandardError}");
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("DownloadManager", $"Audio normalization error: {ex.Message}");
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
        }

        return filePath;
    }

    private async Task ApplyAudioTagsAsync(
        DownloadJob job,
        DownloadRequest request,
        string filePath,
        CancellationToken cancellationToken)
    {
        try
        {
            byte[]? coverBytes = null;
            if (request.EmbedAudioCoverArt && _audioMetadataService!.SupportsCoverArt(filePath))
            {
                var thumbPath = job.LocalThumbnailPath;
                if ((string.IsNullOrWhiteSpace(thumbPath) || !File.Exists(thumbPath)) &&
                    !string.IsNullOrWhiteSpace(request.ThumbnailUrl))
                {
                    try
                    {
                        thumbPath = await _thumbnailCache.GetOrDownloadAsync(request.ThumbnailUrl, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort cover art fetch
                    }
                }

                if (!string.IsNullOrWhiteSpace(thumbPath) && File.Exists(thumbPath))
                {
                    var len = new FileInfo(thumbPath).Length;
                    if (len is >= 32 and <= MaxThumbnailDownloadBytes)
                    {
                        coverBytes = await File.ReadAllBytesAsync(thumbPath, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            int? year = request.ReleaseYear;
            if (!year.HasValue && request.UploadDate is { Length: >= 4 } && int.TryParse(request.UploadDate[..4], out var parsedYear))
                year = parsedYear;

            var metadata = new AudioTagMetadata
            {
                Title = request.PreserveMetadata ? request.Title : null,
                Artist = request.PreserveMetadata ? request.Author : null,
                Album = request.PreserveMetadata ? (request.Album ?? request.PlaylistTitle) : null,
                Year = request.PreserveMetadata ? year : null,
                TrackNumber = request.PreserveMetadata ? (request.TrackNumber ?? request.PlaylistIndex) : null,
                TrackCount = request.PreserveMetadata ? (request.TrackCount ?? request.PlaylistCount) : null,
                Genre = request.PreserveMetadata ? request.Genre : null,
                CoverArtBytes = coverBytes
            };

            _audioMetadataService!.WriteTags(filePath, metadata, preserveExisting: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never fail a completed download due to optional metadata tagging
            _logger.Warn("DownloadManager", $"Audio tag embedding warning for job {job.Id}: {ex.Message}");
        }
    }

    internal async Task<string?> SaveLyricsSidecarAsync(
        DownloadRequest request,
        string workDir,
        IReadOnlyList<string> ownedStagedSubtitles,
        string targetDir,
        string finalBaseName,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(request.LyricsText))
            {
                var ext = string.Equals(request.LyricsExtension, "lrc", StringComparison.OrdinalIgnoreCase) ? "lrc" : "txt";
                var stagedLyricsPath = Path.Combine(workDir, $"lyrics_{Guid.NewGuid():N}.{ext}");
                await File.WriteAllTextAsync(stagedLyricsPath, request.LyricsText.Trim(), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

                var promoted = PromoteSidecarFile(stagedLyricsPath, targetDir, finalBaseName, ext, request.DuplicatePolicy);
                if (!string.IsNullOrWhiteSpace(promoted))
                {
                    _logger.Info("DownloadManager", $"Saved public lyrics sidecar (.{ext}).");
                }
                else
                {
                    _logger.Info("DownloadManager", $"Skipped public lyrics sidecar (.{ext}) due to duplicate policy ({request.DuplicatePolicy}).");
                }
                return promoted;
            }

            // Accept ONLY raw subtitle files (.vtt/.srt) produced inside THIS job's private staging directory.
            // Never scan targetDir by filename stem and never delete pre-existing neighbor subtitles.
            var ownedSubtitles = ownedStagedSubtitles
                .Where(f => !string.IsNullOrWhiteSpace(f) &&
                            File.Exists(f) &&
                            FilenameSanitizer.IsSubPathOf(f, workDir) &&
                            (f.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase) ||
                             f.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (ownedSubtitles.Count == 0)
                return null;

            var chosen = SelectPreferredSubtitleFile(ownedSubtitles, request.SubtitleLanguages);
            var rawSub = await File.ReadAllTextAsync(chosen, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            var lrc = SubtitleCleaner.ConvertToLrc(rawSub, request.Title, request.Author, request.Album ?? request.PlaylistTitle);
            if (!string.IsNullOrWhiteSpace(lrc))
            {
                var stagedLrcPath = Path.Combine(workDir, $"lyrics_{Guid.NewGuid():N}.lrc");
                await File.WriteAllTextAsync(stagedLrcPath, lrc, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

                var promoted = PromoteSidecarFile(stagedLrcPath, targetDir, finalBaseName, "lrc", request.DuplicatePolicy);
                if (!string.IsNullOrWhiteSpace(promoted))
                {
                    _logger.Info("DownloadManager", "Saved synchronized lyrics sidecar (.lrc).");
                }
                else
                {
                    _logger.Info("DownloadManager", $"Skipped synchronized lyrics sidecar (.lrc) due to duplicate policy ({request.DuplicatePolicy}).");
                }
                return promoted;
            }

            // Intermediate raw subtitles live strictly inside workDir and are promoted ONLY when
            // request.DownloadSubtitles is true; otherwise workDir cleanup removes only this job's copies.
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("DownloadManager", $"Lyrics sidecar write warning: {ex.Message}");
            return null;
        }
    }

    private static string ResolveEffectiveFilenameTemplate(DownloadRequest request)
    {
        var template = string.IsNullOrWhiteSpace(request.FilenameTemplate) ? "{title}" : request.FilenameTemplate.Trim();
        // For albums downloaded with default "{title}" template, prefix track number ("01 - Title") so tracks stay ordered
        if (request.Mode == DownloadMode.AudioOnly &&
            !string.IsNullOrWhiteSpace(request.Album) &&
            (request.TrackNumber ?? request.PlaylistIndex) is > 0 &&
            template.Equals("{title}", StringComparison.OrdinalIgnoreCase))
        {
            return "{index} - {title}";
        }

        return template;
    }

    private static string ResolveExpectedExtension(DownloadRequest request)
    {
        if (request.Mode == DownloadMode.ThumbnailOnly)
            return request.ThumbnailFormat == ThumbnailImageFormat.Png ? "png" : "jpg";
        if (request.Mode == DownloadMode.SubtitlesOnly)
            return request.SubtitleFormat.ToString().ToLowerInvariant();
        if (request.Mode == DownloadMode.AudioOnly)
        {
            if (request.PreserveOriginalAudioQuality &&
                request.AudioSampleRate is not (44100 or 48000) &&
                request.AudioChannels is not (1 or 2) &&
                !request.AudioVbrQuality.HasValue)
            {
                if (!string.IsNullOrWhiteSpace(request.DirectMediaExtension))
                    return FilenameSanitizer.SanitizeExtension(request.DirectMediaExtension, "m4a");
                if (!string.IsNullOrWhiteSpace(request.FormatLabel) &&
                    !request.FormatLabel.Equals("ORIGINAL", StringComparison.OrdinalIgnoreCase))
                    return FilenameSanitizer.SanitizeExtension(request.FormatLabel, "m4a");
                return "m4a";
            }

            return FormatSelectionEngine.GetExtensionForAudioFormat(request.AudioFormat);
        }
        if (request.Mode == DownloadMode.ImageOrCarousel)
        {
            if (request.TargetImageFormat != ImageFormat.Original)
                return LocalImageProcessingService.GetExtensionForFormat(request.TargetImageFormat);
            return string.IsNullOrWhiteSpace(request.DirectMediaExtension)
                ? "jpg"
                : FilenameSanitizer.SanitizeExtension(request.DirectMediaExtension, "jpg");
        }
        if (request.Mode == DownloadMode.QuickMp4)
            return "mp4";
        return request.VideoContainer.ToString().ToLowerInvariant();
    }

    private static MediaKind ResolveEffectiveMediaKind(DownloadRequest request) => request.Mode switch
    {
        DownloadMode.AudioOnly => MediaKind.Audio,
        DownloadMode.ThumbnailOnly => MediaKind.Image,
        DownloadMode.ImageOrCarousel => request.MediaKind == MediaKind.Gif ? MediaKind.Gif : MediaKind.Image,
        _ => request.MediaKind is MediaKind.Image or MediaKind.Gif or MediaKind.Audio ? request.MediaKind : MediaKind.Video
    };

    private async Task TryFinalizeCollectionZipAsync(DownloadRequest triggerRequest)
    {
        var groupId = triggerRequest.CollectionGroupId;
        if (string.IsNullOrWhiteSpace(groupId))
            return;

        List<string> completedFiles;
        lock (_jobStateLock)
        {
            var groupJobs = _jobs.Values
                .Where(j => string.Equals(j.CollectionGroupId, groupId, StringComparison.Ordinal))
                .ToList();

            if (groupJobs.Count == 0)
                return;

            // Wait until EVERY job in this collection group has finished (none still active, queued, or paused)
            if (groupJobs.Any(j => j.Status is DownloadStatus.Queued
                or DownloadStatus.Analyzing
                or DownloadStatus.Downloading
                or DownloadStatus.Merging
                or DownloadStatus.Converting
                or DownloadStatus.Paused))
            {
                return;
            }

            completedFiles = groupJobs
                .Where(j => j.Status == DownloadStatus.Completed && !string.IsNullOrWhiteSpace(j.OutputFilePath))
                .Select(j => j.OutputFilePath!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (completedFiles.Count == 0)
            return;

        if (!_packagedCollectionGroups.TryAdd(groupId, 0))
            return;

        try
        {
            var existingFiles = completedFiles.Where(File.Exists).ToList();
            if (existingFiles.Count == 0)
                return;

            var firstDir = Path.GetDirectoryName(existingFiles[0])!;
            var zipTargetDir = !string.IsNullOrWhiteSpace(triggerRequest.OutputDirectory)
                ? Path.GetFullPath(triggerRequest.OutputDirectory)
                : firstDir;
            var collectionTitle = triggerRequest.Album ?? triggerRequest.PlaylistTitle ?? triggerRequest.Title;

            var zipPath = await PackageGalleryToZipAsync(
                collectionTitle,
                existingFiles,
                zipTargetDir,
                triggerRequest.DuplicatePolicy,
                triggerRequest.KeepFilesAfterZip).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(zipPath))
            {
                _logger.Info("DownloadManager", $"Packaged gallery ({existingFiles.Count} file(s)) for group {groupId}.");
                GalleryZipCompleted?.Invoke(this, (groupId, zipPath, existingFiles.Count));
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("DownloadManager", $"Failed packaging gallery ZIP ({groupId}): {ex.Message}");
        }
    }

    public static async Task<string?> PackageGalleryToZipAsync(
        string? collectionTitle,
        IReadOnlyList<string> filePaths,
        string targetDirectory,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
        bool keepOriginalFiles = true,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var existing = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (existing.Count == 0)
            return null;

        var fullTargetDir = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(fullTargetDir);

        var safeTitle = FilenameSanitizer.SanitizeSegment(collectionTitle, "gallery", 100);
        var (finalZipPath, skipped) = FilenameSanitizer.ResolveUniqueFilePath(
            fullTargetDir,
            safeTitle,
            "zip",
            duplicatePolicy);

        if (skipped)
            return null;

        var tempZipPath = Path.Combine(fullTargetDir, $".d2u_zip_{Guid.NewGuid():N}.zip");
        try
        {
            await Task.Run(() =>
            {
                var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using var archive = ZipFile.Open(tempZipPath, ZipArchiveMode.Create);
                for (var i = 0; i < existing.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var file = existing[i];
                    var entryName = MakeUniqueZipEntryName(Path.GetFileName(file), usedEntryNames);
                    archive.CreateEntryFromFile(file, entryName, CompressionLevel.Optimal);
                    progress?.Report((i + 1) * 100.0 / existing.Count);
                }
            }, cancellationToken).ConfigureAwait(false);

            File.Move(tempZipPath, finalZipPath, overwrite: true);

            if (!keepOriginalFiles && File.Exists(finalZipPath) && new FileInfo(finalZipPath).Length > 0)
            {
                foreach (var src in existing)
                {
                    try { File.Delete(src); } catch { }
                }
            }

            return finalZipPath;
        }
        finally
        {
            if (File.Exists(tempZipPath))
            {
                try { File.Delete(tempZipPath); } catch { }
            }
        }
    }

    private static string MakeUniqueZipEntryName(string fileName, HashSet<string> usedNames)
    {
        var safe = FilenameSanitizer.SanitizeSegment(Path.GetFileNameWithoutExtension(fileName), "item", 120);
        var ext = FilenameSanitizer.SanitizeExtension(Path.GetExtension(fileName), "bin");
        var candidate = $"{safe}.{ext}";
        if (usedNames.Add(candidate))
            return candidate;

        for (var i = 1; i <= 9999; i++)
        {
            candidate = $"{safe} ({i}).{ext}";
            if (usedNames.Add(candidate))
                return candidate;
        }

        candidate = $"{safe}_{Guid.NewGuid():N}.{ext}";
        usedNames.Add(candidate);
        return candidate;
    }

    private static string SerializeRequestWithoutCredentials(DownloadRequest request)
    {
        // MediaRequestContext.Cookie is [JsonIgnore], and we also construct a cookie-free view defensively
        if (request.RequestContext?.Cookie is null)
            return JsonSerializer.Serialize(request, JsonOptions);

        var safeCtx = request.RequestContext.WithoutCookie();
        var cleanReq = new DownloadRequest
        {
            Url = request.Url,
            Title = request.Title,
            Author = request.Author,
            PlatformId = request.PlatformId,
            PlatformName = request.PlatformName,
            ThumbnailUrl = request.ThumbnailUrl,
            MediaId = request.MediaId,
            UploadDate = request.UploadDate,
            Duration = request.Duration,
            MediaKind = request.MediaKind,
            DirectMediaUrl = request.DirectMediaUrl,
            DirectMediaExtension = request.DirectMediaExtension,
            Mode = request.Mode,
            VideoQuality = request.VideoQuality,
            VideoContainer = request.VideoContainer,
            AudioFormat = request.AudioFormat,
            AudioBitrate = request.AudioBitrate,
            PreserveOriginalAudioQuality = request.PreserveOriginalAudioQuality,
            AudioSampleRate = request.AudioSampleRate,
            AudioChannels = request.AudioChannels,
            AudioVbrQuality = request.AudioVbrQuality,
            NormalizeAudio = request.NormalizeAudio,
            LoudnessTargetLufs = request.LoudnessTargetLufs,
            SaveLyrics = request.SaveLyrics,
            LyricsText = request.LyricsText,
            LyricsExtension = request.LyricsExtension,
            TrackNumber = request.TrackNumber,
            TrackCount = request.TrackCount,
            ReleaseYear = request.ReleaseYear,
            Genre = request.Genre,
            RssFeedId = request.RssFeedId,
            RssEpisodeGuid = request.RssEpisodeGuid,
            CodecPreference = request.CodecPreference,
            AudioLanguage = request.AudioLanguage,
            EmbedAudioCoverArt = request.EmbedAudioCoverArt,
            PreferWatermarkFree = request.PreferWatermarkFree,
            DownloadSubtitles = request.DownloadSubtitles,
            SubtitleLanguages = request.SubtitleLanguages,
            EmbedSubtitles = request.EmbedSubtitles,
            SubtitleFormat = request.SubtitleFormat,
            DownloadThumbnail = request.DownloadThumbnail,
            ThumbnailFormat = request.ThumbnailFormat,
            PreserveMetadata = request.PreserveMetadata,
            ClipStartSeconds = request.ClipStartSeconds,
            ClipEndSeconds = request.ClipEndSeconds,
            OutputDirectory = request.OutputDirectory,
            OrganizeByPlatform = request.OrganizeByPlatform,
            OrganizeByAuthor = request.OrganizeByAuthor,
            OrganizeByAlbum = request.OrganizeByAlbum,
            OrganizeByDate = request.OrganizeByDate,
            CreatePlaylistSubfolder = request.CreatePlaylistSubfolder,
            PlaylistTitle = request.PlaylistTitle,
            Album = request.Album,
            PlaylistIndex = request.PlaylistIndex,
            PlaylistCount = request.PlaylistCount,
            FilenameTemplate = request.FilenameTemplate,
            DuplicatePolicy = request.DuplicatePolicy,
            SpeedLimitKbps = request.SpeedLimitKbps,
            HardwareAcceleration = request.HardwareAcceleration,
            FormatSelectorOverride = request.FormatSelectorOverride,
            RequiresConversion = request.RequiresConversion,
            QualityLabel = request.QualityLabel,
            FormatLabel = request.FormatLabel,
            CodecLabel = request.CodecLabel,
            EstimatedBytes = request.EstimatedBytes,
            ExtractorHint = request.ExtractorHint,
            NeedsPreAnalysis = request.NeedsPreAnalysis,
            TargetImageFormat = request.TargetImageFormat,
            ImageQuality = request.ImageQuality,
            PreserveImageMetadata = request.PreserveImageMetadata,
            ExportGalleryAsZip = request.ExportGalleryAsZip,
            KeepFilesAfterZip = request.KeepFilesAfterZip,
            CollectionGroupId = request.CollectionGroupId,
            IsHlsStream = request.IsHlsStream,
            RefererUrl = request.RefererUrl,
            RequestContext = safeCtx
        };
        return JsonSerializer.Serialize(cleanReq, JsonOptions);
    }

    private DownloadRequest DeserializeRequest(DownloadJob job)
    {
        DownloadRequest? parsed = null;
        if (!string.IsNullOrWhiteSpace(job.RequestJson))
        {
            parsed = JsonSerializer.Deserialize<DownloadRequest>(job.RequestJson, JsonOptions);
        }

        parsed ??= new DownloadRequest
        {
            Url = job.Url,
            Title = job.Title,
            Author = job.Author,
            PlatformId = job.PlatformId,
            PlatformName = job.PlatformName,
            OutputDirectory = AppSettings.GetDefaultDownloadsFolder()
        };

        if (_ephemeralCookies.TryGetValue(job.Id, out var ephemeralCookie) && !string.IsNullOrWhiteSpace(ephemeralCookie))
        {
            var baseCtx = parsed.RequestContext ?? new MediaRequestContext { Referer = parsed.RefererUrl };
            return new DownloadRequest
            {
                Url = parsed.Url,
                Title = parsed.Title,
                Author = parsed.Author,
                PlatformId = parsed.PlatformId,
                PlatformName = parsed.PlatformName,
                ThumbnailUrl = parsed.ThumbnailUrl,
                MediaId = parsed.MediaId,
                UploadDate = parsed.UploadDate,
                Duration = parsed.Duration,
                MediaKind = parsed.MediaKind,
                DirectMediaUrl = parsed.DirectMediaUrl,
                DirectMediaExtension = parsed.DirectMediaExtension,
                Mode = parsed.Mode,
                VideoQuality = parsed.VideoQuality,
                VideoContainer = parsed.VideoContainer,
                AudioFormat = parsed.AudioFormat,
                AudioBitrate = parsed.AudioBitrate,
                PreserveOriginalAudioQuality = parsed.PreserveOriginalAudioQuality,
                AudioSampleRate = parsed.AudioSampleRate,
                AudioChannels = parsed.AudioChannels,
                AudioVbrQuality = parsed.AudioVbrQuality,
                NormalizeAudio = parsed.NormalizeAudio,
                LoudnessTargetLufs = parsed.LoudnessTargetLufs,
                SaveLyrics = parsed.SaveLyrics,
                LyricsText = parsed.LyricsText,
                LyricsExtension = parsed.LyricsExtension,
                TrackNumber = parsed.TrackNumber,
                TrackCount = parsed.TrackCount,
                ReleaseYear = parsed.ReleaseYear,
                Genre = parsed.Genre,
                RssFeedId = parsed.RssFeedId,
                RssEpisodeGuid = parsed.RssEpisodeGuid,
                CodecPreference = parsed.CodecPreference,
                AudioLanguage = parsed.AudioLanguage,
                EmbedAudioCoverArt = parsed.EmbedAudioCoverArt,
                PreferWatermarkFree = parsed.PreferWatermarkFree,
                DownloadSubtitles = parsed.DownloadSubtitles,
                SubtitleLanguages = parsed.SubtitleLanguages,
                EmbedSubtitles = parsed.EmbedSubtitles,
                SubtitleFormat = parsed.SubtitleFormat,
                DownloadThumbnail = parsed.DownloadThumbnail,
                ThumbnailFormat = parsed.ThumbnailFormat,
                PreserveMetadata = parsed.PreserveMetadata,
                ClipStartSeconds = parsed.ClipStartSeconds,
                ClipEndSeconds = parsed.ClipEndSeconds,
                OutputDirectory = parsed.OutputDirectory,
                OrganizeByPlatform = parsed.OrganizeByPlatform,
                OrganizeByAuthor = parsed.OrganizeByAuthor,
                OrganizeByAlbum = parsed.OrganizeByAlbum,
                OrganizeByDate = parsed.OrganizeByDate,
                CreatePlaylistSubfolder = parsed.CreatePlaylistSubfolder,
                PlaylistTitle = parsed.PlaylistTitle,
                Album = parsed.Album,
                PlaylistIndex = parsed.PlaylistIndex,
                PlaylistCount = parsed.PlaylistCount,
                FilenameTemplate = parsed.FilenameTemplate,
                DuplicatePolicy = parsed.DuplicatePolicy,
                SpeedLimitKbps = parsed.SpeedLimitKbps,
                HardwareAcceleration = parsed.HardwareAcceleration,
                FormatSelectorOverride = parsed.FormatSelectorOverride,
                RequiresConversion = parsed.RequiresConversion,
                QualityLabel = parsed.QualityLabel,
                FormatLabel = parsed.FormatLabel,
                CodecLabel = parsed.CodecLabel,
                EstimatedBytes = parsed.EstimatedBytes,
                ExtractorHint = parsed.ExtractorHint,
                NeedsPreAnalysis = parsed.NeedsPreAnalysis,
                TargetImageFormat = parsed.TargetImageFormat,
                ImageQuality = parsed.ImageQuality,
                PreserveImageMetadata = parsed.PreserveImageMetadata,
                ExportGalleryAsZip = parsed.ExportGalleryAsZip,
                KeepFilesAfterZip = parsed.KeepFilesAfterZip,
                CollectionGroupId = parsed.CollectionGroupId,
                IsHlsStream = parsed.IsHlsStream,
                RefererUrl = parsed.RefererUrl,
                RequestContext = baseCtx with { Cookie = ephemeralCookie }
            };
        }

        return parsed;
    }

    private DownloadJob SnapshotJob(DownloadJob job)
    {
        lock (_jobStateLock)
        {
            return job.CloneSnapshot();
        }
    }

    private async Task PersistAndNotifyAsync(DownloadJob job)
    {
        if (!_jobs.ContainsKey(job.Id))
            return;

        var snapshot = SnapshotJob(job);
        try
        {
            await _queueRepo.UpsertAsync(snapshot).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warn("DownloadManager", $"Failed persisting job state: {ex.Message}");
        }

        if (_jobs.ContainsKey(job.Id))
            JobUpdated?.Invoke(this, snapshot);
    }

    private sealed class YtDlpProgressTracker
    {
        public object SyncRoot { get; } = new();
        public Stopwatch LastUiNotify { get; } = Stopwatch.StartNew();
        public string? DetectedFinalPath { get; set; }
        public long PreviousStreamsTotalBytes { get; set; }
        public long CurrentStreamDownloaded { get; set; }
        public long CurrentStreamTotal { get; set; }
    }

    private sealed class JobControl
    {
        private readonly object _lock = new();
        private readonly CancellationTokenSource _cts = new();
        private bool _disposed;

        public CancellationToken Token => _cts.Token;
        public bool IsCancellationRequested => _cts.IsCancellationRequested;
        public bool PauseRequested { get; set; }
        public bool CancelRequested { get; set; }
        public bool RemoveRequested { get; set; }

        public void SafeCancel()
        {
            lock (_lock)
            {
                if (_disposed) return;
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void SafeDispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                try { _cts.Dispose(); } catch { }
            }
        }
    }

    private sealed record DirectResumeMetadata(
        string Url,
        string? StrongETag,
        DateTimeOffset? LastModified,
        long? TotalLength,
        bool HadWeakETag)
    {
        public bool HasStrongValidator => !string.IsNullOrWhiteSpace(StrongETag) || LastModified.HasValue;
    }

    private async Task<(bool Ok, int? SampleRate, int? Channels, string? AudioCodec, long? BitrateBps)> ProbeAudioStreamPropertiesAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        if (!_dependencies.TryResolveVerifiedFfmpegPair(out _, out var ffprobePath, out _))
            return (false, null, null, null, null);

        try
        {
            var probe = await _runner.RunBufferedAsync(
                ffprobePath,
                ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=codec_name,sample_rate,channels,bit_rate", "-of", "json", filePath],
                timeout: TimeSpan.FromSeconds(15),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (probe.ExitCode != 0 || string.IsNullOrWhiteSpace(probe.StandardOutput))
                return (false, null, null, null, null);

            using var doc = JsonDocument.Parse(probe.StandardOutput);
            if (!doc.RootElement.TryGetProperty("streams", out var streams) ||
                streams.ValueKind != JsonValueKind.Array ||
                streams.GetArrayLength() == 0)
            {
                return (false, null, null, null, null);
            }

            var s = streams[0];
            string? codec = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() : null;
            int? sr = s.TryGetProperty("sample_rate", out var srEl) && int.TryParse(srEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSr) && parsedSr > 0
                ? parsedSr
                : null;
            int? ch = s.TryGetProperty("channels", out var chEl) && chEl.TryGetInt32(out var parsedCh) && parsedCh > 0
                ? parsedCh
                : null;
            long? br = s.TryGetProperty("bit_rate", out var brEl) && long.TryParse(brEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBr) && parsedBr > 0
                ? parsedBr
                : null;

            return (true, sr, ch, codec, br);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (false, null, null, null, null);
        }
    }

    private sealed record StagedJobOutput(
        string StagedMediaPath,
        IReadOnlyList<string> StagedSubtitles,
        IReadOnlyList<string> StagedThumbnails,
        bool AudioAlreadyNormalized = false);

    private sealed class JobTempArtifacts
    {
        private readonly object _lock = new();
        private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);

        public void RegisterDirectory(string? dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath)) return;
            lock (_lock) _directories.Add(Path.GetFullPath(dirPath));
        }

        public void RegisterFile(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            lock (_lock) _files.Add(Path.GetFullPath(filePath));
        }

        public (List<string> Files, List<string> Directories) Snapshot()
        {
            lock (_lock)
            {
                return ([.. _files], [.. _directories]);
            }
        }
    }

    private sealed class DownloadFailureException(ClassifiedError error) : Exception(error.ResourceKey)
    {
        public ClassifiedError ClassifiedError { get; } = error;
    }
}
