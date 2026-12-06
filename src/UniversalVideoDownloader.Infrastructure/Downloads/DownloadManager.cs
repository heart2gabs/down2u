using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.Downloads;

public sealed class DownloadManager : IDownloadManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IDownloadQueueRepository _queueRepo;
    private readonly IHistoryRepository _historyRepo;
    private readonly ISettingsService _settingsService;
    private readonly DependencyManager _dependencies;
    private readonly IHardwareAccelerationDetector _hwDetector;
    private readonly IThumbnailCache _thumbnailCache;
    private readonly ProcessRunner _runner;
    private readonly HttpClient _http;
    private readonly IDiagnosticsLogger _logger;

    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new();
    private readonly ConcurrentDictionary<string, JobControl> _activeControls = new();
    private readonly ConcurrentDictionary<string, byte> _reservedOutputPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _schedulerLock = new();

    private int _activeCount;
    private int _maxConcurrent = 3;
    private int _autoRetries = 2;
    private bool _shuttingDown;

    public event EventHandler<DownloadJob>? JobAdded;
    public event EventHandler<DownloadJob>? JobUpdated;
    public event EventHandler<DownloadJob>? JobRemoved;
    public event EventHandler<DownloadJob>? JobCompleted;
    public event EventHandler<DownloadJob>? JobFailed;

    public DownloadManager(
        IDownloadQueueRepository queueRepo,
        IHistoryRepository historyRepo,
        ISettingsService settingsService,
        DependencyManager dependencies,
        IHardwareAccelerationDetector hwDetector,
        IThumbnailCache thumbnailCache,
        ProcessRunner runner,
        HttpClient httpClient,
        IDiagnosticsLogger logger)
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

        ApplySettings(settingsService.Current);
    }

    public void ApplySettings(AppSettings settings)
    {
        _maxConcurrent = Math.Clamp(settings.MaxConcurrentDownloads, 1, 10);
        _autoRetries = Math.Clamp(settings.AutoRetryAttempts, 0, 5);
        SchedulePendingJobs();
    }

    public IReadOnlyList<DownloadJob> GetSnapshot() =>
        _jobs.Values.OrderByDescending(j => j.CreatedAtUtc).ToList();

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

            _jobs[job.Id] = job;
        }

        _logger.Info("DownloadManager", $"Restored {savedJobs.Count} persisted download job(s).");
        SchedulePendingJobs();
    }

    public async Task<DownloadJob> EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        var ext = ResolveExpectedExtension(request);
        var baseName = FilenameSanitizer.BuildBaseFileName(
            request.FilenameTemplate,
            request.Title,
            request.Author,
            request.PlatformName,
            request.QualityLabel,
            request.MediaId,
            request.UploadDate);

        if (request.HasClipRange && request.Mode is DownloadMode.QuickMp4 or DownloadMode.Video or DownloadMode.AudioOnly)
        {
            var clipTag = ByteFormatter.FormatClipFilenameTag(request.ClipStartSeconds, request.ClipEndSeconds);
            baseName = FilenameSanitizer.SanitizeSegment($"{baseName} [{clipTag}]", baseName, 150);
        }

        var targetDir = FilenameSanitizer.ResolveTargetDirectory(
            request.OutputDirectory,
            request.OrganizeByPlatform,
            request.PlatformName);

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
            Status = DownloadStatus.Queued,
            TotalBytes = request.EstimatedBytes,
            RequiresConversion = request.RequiresConversion,
            RequestJson = JsonSerializer.Serialize(request, JsonOptions)
        };

        _jobs[job.Id] = job;
        await _queueRepo.UpsertAsync(job, cancellationToken).ConfigureAwait(false);
        JobAdded?.Invoke(this, job);

        if (!thumbTask.IsCompleted && !string.IsNullOrWhiteSpace(request.ThumbnailUrl))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var fetched = await thumbTask.ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(fetched) && _jobs.ContainsKey(job.Id))
                    {
                        job.LocalThumbnailPath = fetched;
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
        return job;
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
        if (!_jobs.TryGetValue(jobId, out var job))
            return;

        if (_activeControls.TryGetValue(jobId, out var ctrl))
        {
            ctrl.PauseRequested = true;
            ctrl.Cts.Cancel();
            return;
        }

        if (job.Status == DownloadStatus.Queued)
        {
            job.Status = DownloadStatus.Paused;
            job.SpeedBytesPerSecond = 0;
            job.EtaSeconds = null;
            job.UpdatedAtUtc = DateTime.UtcNow;
            await PersistAndNotifyAsync(job).ConfigureAwait(false);
        }
    }

    public async Task ResumeAsync(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job))
            return;

        if (job.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Cancelled)
        {
            job.Status = DownloadStatus.Queued;
            job.ErrorKind = DownloadErrorKind.None;
            job.ErrorMessage = null;
            job.ErrorTechnicalDetails = null;
            job.UpdatedAtUtc = DateTime.UtcNow;
            await PersistAndNotifyAsync(job).ConfigureAwait(false);
            SchedulePendingJobs();
        }
    }

    public async Task CancelAsync(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job))
            return;

        if (_activeControls.TryGetValue(jobId, out var ctrl))
        {
            ctrl.CancelRequested = true;
            ctrl.Cts.Cancel();
            return;
        }

        if (job.Status is DownloadStatus.Queued or DownloadStatus.Paused)
        {
            CleanupPartialFiles(job.OutputFilePath);
            job.Status = DownloadStatus.Cancelled;
            job.SpeedBytesPerSecond = 0;
            job.EtaSeconds = null;
            job.UpdatedAtUtc = DateTime.UtcNow;
            await PersistAndNotifyAsync(job).ConfigureAwait(false);
        }
    }

    public async Task RetryAsync(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job))
            return;

        if (_activeControls.ContainsKey(jobId))
            return;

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
        await PersistAndNotifyAsync(job).ConfigureAwait(false);
        SchedulePendingJobs();
    }

    public async Task PauseAllAsync()
    {
        var targets = _jobs.Values
            .Where(j => j.Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Analyzing)
            .Select(j => j.Id)
            .ToList();

        foreach (var id in targets)
            await PauseAsync(id).ConfigureAwait(false);
    }

    public async Task ResumeAllAsync()
    {
        var targets = _jobs.Values
            .Where(j => j.Status == DownloadStatus.Paused)
            .Select(j => j.Id)
            .ToList();

        foreach (var id in targets)
            await ResumeAsync(id).ConfigureAwait(false);
    }

    public async Task RemoveAsync(string jobId)
    {
        if (_activeControls.TryGetValue(jobId, out var ctrl))
        {
            ctrl.CancelRequested = true;
            ctrl.Cts.Cancel();
        }

        if (_jobs.TryRemove(jobId, out var job))
        {
            await _queueRepo.DeleteAsync(jobId).ConfigureAwait(false);
            JobRemoved?.Invoke(this, job);
        }
    }

    public async Task ClearCompletedAsync()
    {
        var completed = _jobs.Values.Where(j => j.Status is DownloadStatus.Completed or DownloadStatus.Cancelled).ToList();
        foreach (var job in completed)
        {
            if (_jobs.TryRemove(job.Id, out _))
            {
                await _queueRepo.DeleteAsync(job.Id).ConfigureAwait(false);
                JobRemoved?.Invoke(this, job);
            }
        }
    }

    public async Task ShutdownAsync()
    {
        _shuttingDown = true;
        foreach (var kv in _activeControls)
        {
            kv.Value.PauseRequested = true;
            kv.Value.Cts.Cancel();
        }

        // Wait briefly for processes to terminate & persist Paused state
        var sw = Stopwatch.StartNew();
        while (!_activeControls.IsEmpty && sw.ElapsedMilliseconds < 2500)
        {
            await Task.Delay(50).ConfigureAwait(false);
        }

        foreach (var job in _jobs.Values)
        {
            try { await _queueRepo.UpsertAsync(job).ConfigureAwait(false); } catch { }
        }
    }

    private void SchedulePendingJobs()
    {
        if (_shuttingDown) return;

        List<DownloadJob> toStart = [];
        lock (_schedulerLock)
        {
            while (_activeCount < _maxConcurrent)
            {
                var next = _jobs.Values
                    .Where(j => j.Status == DownloadStatus.Queued && !_activeControls.ContainsKey(j.Id))
                    .OrderBy(j => j.CreatedAtUtc)
                    .FirstOrDefault();

                if (next is null)
                    break;

                var control = new JobControl();
                if (!_activeControls.TryAdd(next.Id, control))
                    break;

                _activeCount++;
                next.Status = DownloadStatus.Downloading;
                next.UpdatedAtUtc = DateTime.UtcNow;
                toStart.Add(next);
            }
        }

        foreach (var job in toStart)
        {
            _ = Task.Run(() => ExecuteJobAsync(job, _activeControls[job.Id]));
        }
    }

    private async Task ExecuteJobAsync(DownloadJob job, JobControl control)
    {
        string? reservedPath = null;
        try
        {
            var request = DeserializeRequest(job);
            var targetDir = FilenameSanitizer.ResolveTargetDirectory(
                request.OutputDirectory,
                request.OrganizeByPlatform,
                request.PlatformName);
            Directory.CreateDirectory(targetDir);

            // Pre-flight disk space check
            CheckDiskSpaceOrThrow(targetDir, request.EstimatedBytes);

            var expectedExt = ResolveExpectedExtension(request);
            var baseName = Path.GetFileNameWithoutExtension(job.FileName);
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = FilenameSanitizer.BuildBaseFileName(
                    request.FilenameTemplate,
                    request.Title,
                    request.Author,
                    request.PlatformName,
                    request.QualityLabel,
                    request.MediaId,
                    request.UploadDate);
            }

            var (resolvedPath, skipped) = FilenameSanitizer.ResolveUniqueFilePath(
                targetDir,
                baseName,
                expectedExt,
                request.DuplicatePolicy,
                path => File.Exists(path) || _reservedOutputPaths.ContainsKey(path));

            if (skipped)
            {
                job.Status = DownloadStatus.Failed;
                job.ErrorKind = DownloadErrorKind.DuplicateFile;
                job.ErrorMessage = "Error_DuplicateFile";
                job.ErrorTechnicalDetails = $"Skipped because file already exists: {Path.GetFileName(resolvedPath)}";
                await PersistAndNotifyAsync(job).ConfigureAwait(false);
                JobFailed?.Invoke(this, job);
                return;
            }

            reservedPath = resolvedPath;
            _reservedOutputPaths[reservedPath] = 0;

            job.OutputFilePath = resolvedPath;
            job.FileName = Path.GetFileName(resolvedPath);
            await PersistAndNotifyAsync(job).ConfigureAwait(false);

            string finalFilePath;
            if (request.Mode == DownloadMode.ThumbnailOnly)
            {
                finalFilePath = await ExecuteThumbnailOnlyDownloadAsync(job, request, resolvedPath, control.Cts.Token).ConfigureAwait(false);
            }
            else if (request.Mode == DownloadMode.SubtitlesOnly)
            {
                finalFilePath = await ExecuteSubtitlesOnlyDownloadAsync(job, request, resolvedPath, control.Cts.Token).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(request.DirectMediaUrl))
            {
                finalFilePath = await ExecuteDirectHttpDownloadAsync(job, request, resolvedPath, control.Cts.Token).ConfigureAwait(false);
            }
            else
            {
                finalFilePath = await ExecuteYtDlpDownloadAsync(job, request, resolvedPath, control.Cts.Token).ConfigureAwait(false);
            }

            long finalSize = File.Exists(finalFilePath) ? new FileInfo(finalFilePath).Length : job.DownloadedBytes;
            job.OutputFilePath = finalFilePath;
            job.FileName = Path.GetFileName(finalFilePath);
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

            await PersistAndNotifyAsync(job).ConfigureAwait(false);

            await _historyRepo.AddAsync(new HistoryEntry
            {
                Url = job.Url,
                MediaId = request.MediaId,
                Title = job.Title,
                Author = job.Author,
                PlatformId = job.PlatformId,
                PlatformName = job.PlatformName,
                ThumbnailPath = job.LocalThumbnailPath,
                FilePath = finalFilePath,
                FileSizeBytes = finalSize,
                Format = Path.GetExtension(finalFilePath).TrimStart('.').ToUpperInvariant(),
                Resolution = job.QualityLabel,
                DurationSeconds = request.Duration.HasValue ? (int)Math.Round(request.Duration.Value.TotalSeconds) : null,
                DownloadedAtUtc = DateTime.UtcNow
            }).ConfigureAwait(false);

            _logger.Info("DownloadManager", $"Completed download: {job.FileName} ({ByteFormatter.FormatBytes(finalSize)})");
            JobCompleted?.Invoke(this, job);
        }
        catch (OperationCanceledException)
        {
            if (control.CancelRequested)
            {
                CleanupPartialFiles(job.OutputFilePath);
                job.Status = DownloadStatus.Cancelled;
                job.SpeedBytesPerSecond = 0;
                job.EtaSeconds = null;
                job.UpdatedAtUtc = DateTime.UtcNow;
                await PersistAndNotifyAsync(job).ConfigureAwait(false);
            }
            else
            {
                // Pause requested (or app shutting down): keep .part file intact for resume
                job.Status = DownloadStatus.Paused;
                job.SpeedBytesPerSecond = 0;
                job.EtaSeconds = null;
                job.UpdatedAtUtc = DateTime.UtcNow;
                await PersistAndNotifyAsync(job).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            var classified = ex is DownloadFailureException dfe
                ? dfe.ClassifiedError
                : ErrorClassifier.Classify(ex.Message, ex);

            // Auto-retry transient network failures up to configured limit
            if (!_shuttingDown &&
                classified.Kind is DownloadErrorKind.NetworkFailure or DownloadErrorKind.Interrupted &&
                job.RetryCount < _autoRetries)
            {
                job.RetryCount++;
                job.Status = DownloadStatus.Queued;
                job.SpeedBytesPerSecond = 0;
                job.EtaSeconds = null;
                job.UpdatedAtUtc = DateTime.UtcNow;
                _logger.Warn("DownloadManager", $"Auto-retrying {job.Title} (attempt {job.RetryCount}/{_autoRetries})");
                await PersistAndNotifyAsync(job).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(2 * job.RetryCount)).ConfigureAwait(false);
            }
            else
            {
                job.Status = DownloadStatus.Failed;
                job.SpeedBytesPerSecond = 0;
                job.EtaSeconds = null;
                job.ErrorKind = classified.Kind;
                job.ErrorMessage = classified.ResourceKey;
                job.ErrorTechnicalDetails = classified.SanitizedTechnicalDetails;
                job.UpdatedAtUtc = DateTime.UtcNow;
                _logger.Error("DownloadManager", $"Job failed ({classified.Kind}): {job.Title} | {classified.SanitizedTechnicalDetails}");
                await PersistAndNotifyAsync(job).ConfigureAwait(false);
                JobFailed?.Invoke(this, job);
            }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(reservedPath))
                _reservedOutputPaths.TryRemove(reservedPath, out _);

            _activeControls.TryRemove(job.Id, out _);
            control.Cts.Dispose();

            lock (_schedulerLock)
            {
                _activeCount = Math.Max(0, _activeCount - 1);
            }

            if (!_shuttingDown)
                SchedulePendingJobs();
        }
    }

    private async Task<string> ExecuteYtDlpDownloadAsync(
        DownloadJob job,
        DownloadRequest request,
        string plannedOutputPath,
        CancellationToken cancellationToken)
    {
        var ytDlpPath = _dependencies.ResolveToolPath("yt-dlp.exe");
        if (!File.Exists(ytDlpPath))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.OutdatedDependencies,
                "Error_MissingYtDlp",
                "yt-dlp executable was not found."));
        }

        var ffmpegPath = _dependencies.ResolveToolPath("ffmpeg.exe");
        var ffprobePath = _dependencies.ResolveToolPath("ffprobe.exe");
        string? ffmpegDir = null;
        if (File.Exists(ffmpegPath) && File.Exists(ffprobePath))
        {
            var dir1 = Path.GetDirectoryName(ffmpegPath);
            var dir2 = Path.GetDirectoryName(ffprobePath);
            if (!string.IsNullOrWhiteSpace(dir1) &&
                string.Equals(dir1, dir2, StringComparison.OrdinalIgnoreCase))
            {
                ffmpegDir = dir1;
            }
        }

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

        var outputBase = Path.Combine(
            Path.GetDirectoryName(plannedOutputPath)!,
            Path.GetFileNameWithoutExtension(plannedOutputPath));

        var settings = _settingsService.Current;
        var args = YtDlpArgumentBuilder.BuildArguments(
            request,
            outputBase,
            ffmpegDir,
            hwCaps,
            settings.ConversionPreset,
            settings.PreferRemuxOverRecode);

        var stderr = new StringBuilder();
        string? detectedFinalPath = null;
        var lastUiNotify = Stopwatch.StartNew();

        var exitCode = await _runner.RunStreamingAsync(
            ytDlpPath,
            args,
            onStdoutLine: line =>
            {
                HandleYtDlpOutputLine(job, line, lastUiNotify, ref detectedFinalPath);
            },
            onStderrLine: line =>
            {
                // yt-dlp writes progress lines to stderr when --print is active, so parse both streams!
                if (line.StartsWith(YtDlpArgumentBuilder.ProgressPrefix, StringComparison.Ordinal) ||
                    line.StartsWith(YtDlpArgumentBuilder.PostProcessPrefix, StringComparison.Ordinal))
                {
                    HandleYtDlpOutputLine(job, line, lastUiNotify, ref detectedFinalPath);
                    return;
                }

                if (stderr.Length < 8000)
                    stderr.AppendLine(line);
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (exitCode != 0)
        {
            // If hardware encoder failed during conversion, gracefully fall back to CPU encoding once
            if (request.RequiresConversion &&
                request.HardwareAcceleration != HardwareAccelerationMode.CpuOnly &&
                (stderr.ToString().Contains("nvenc", StringComparison.OrdinalIgnoreCase) ||
                 stderr.ToString().Contains("amf", StringComparison.OrdinalIgnoreCase) ||
                 stderr.ToString().Contains("qsv", StringComparison.OrdinalIgnoreCase)))
            {
                _logger.Warn("DownloadManager", "Hardware encoder failed; retrying with CPU software encoder.");
                var cpuArgs = YtDlpArgumentBuilder.BuildArguments(
                    request,
                    outputBase,
                    ffmpegDir,
                    hwCaps: null,
                    settings.ConversionPreset,
                    settings.PreferRemuxOverRecode);

                stderr.Clear();
                exitCode = await _runner.RunStreamingAsync(
                    ytDlpPath,
                    cpuArgs,
                    onStdoutLine: line =>
                    {
                        if (line.StartsWith(YtDlpArgumentBuilder.FinalFilePrefix, StringComparison.Ordinal))
                            detectedFinalPath = line[YtDlpArgumentBuilder.FinalFilePrefix.Length..].Trim();
                    },
                    onStderrLine: line => { if (stderr.Length < 8000) stderr.AppendLine(line); },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (exitCode != 0)
            {
                throw new DownloadFailureException(ErrorClassifier.Classify(stderr.ToString()));
            }
        }

        if (!string.IsNullOrWhiteSpace(detectedFinalPath) && File.Exists(detectedFinalPath))
            return detectedFinalPath;

        if (File.Exists(plannedOutputPath))
            return plannedOutputPath;

        // Locate output file matching base name if extension changed slightly during remux
        var dir = Path.GetDirectoryName(plannedOutputPath)!;
        var baseOnly = Path.GetFileNameWithoutExtension(plannedOutputPath);
        var matched = Directory.GetFiles(dir, baseOnly + ".*")
            .Where(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith(".srt", StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc)
            .FirstOrDefault();

        return matched ?? plannedOutputPath;
    }

    private async Task<string> ExecuteDirectHttpDownloadAsync(
        DownloadJob job,
        DownloadRequest request,
        string plannedOutputPath,
        CancellationToken cancellationToken)
    {
        var partPath = plannedOutputPath + ".part";
        long existingBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;

        using var req = new HttpRequestMessage(HttpMethod.Get, request.DirectMediaUrl);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36");
        if (existingBytes > 0)
        {
            req.Headers.Range = new RangeHeaderValue(existingBytes, null);
        }

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        var resumed = resp.StatusCode == System.Net.HttpStatusCode.PartialContent && existingBytes > 0;
        if (!resumed)
        {
            existingBytes = 0;
            resp.EnsureSuccessStatusCode();
        }

        var contentLength = resp.Content.Headers.ContentLength;
        long? totalBytes = contentLength.HasValue ? existingBytes + contentLength.Value : null;
        job.TotalBytes = totalBytes;
        job.DownloadedBytes = existingBytes;

        await using var input = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(
            partPath,
            resumed ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true);

        var buffer = new byte[65536];
        var sw = Stopwatch.StartNew();
        var uiTimer = Stopwatch.StartNew();
        long sessionBytes = 0;
        var speedLimitBps = request.SpeedLimitKbps > 0 ? request.SpeedLimitKbps * 1024.0 : 0;

        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            sessionBytes += read;
            job.DownloadedBytes = existingBytes + sessionBytes;

            // Optional rate limiting
            if (speedLimitBps > 0)
            {
                var expectedSeconds = sessionBytes / speedLimitBps;
                var actualSeconds = sw.Elapsed.TotalSeconds;
                if (expectedSeconds > actualSeconds)
                {
                    var delayMs = (int)Math.Min(1000, (expectedSeconds - actualSeconds) * 1000);
                    if (delayMs > 10)
                        await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                }
            }

            if (uiTimer.ElapsedMilliseconds >= 150)
            {
                uiTimer.Restart();
                var elapsed = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                job.SpeedBytesPerSecond = sessionBytes / elapsed;
                if (totalBytes is > 0)
                {
                    job.ProgressPercent = Math.Clamp(job.DownloadedBytes * 100.0 / totalBytes.Value, 0, 99.9);
                    var remaining = Math.Max(0, totalBytes.Value - job.DownloadedBytes);
                    job.EtaSeconds = job.SpeedBytesPerSecond > 0 ? (int)(remaining / job.SpeedBytesPerSecond) : null;
                }
                job.UpdatedAtUtc = DateTime.UtcNow;
                JobUpdated?.Invoke(this, job);
            }
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Close();

        // If user requested Audio extraction, format conversion, or clip trim on a direct video, run FFmpeg locally
        var sourceExt = (request.DirectMediaExtension ?? "mp4").TrimStart('.').ToLowerInvariant();
        var targetExt = Path.GetExtension(plannedOutputPath).TrimStart('.').ToLowerInvariant();

        if (request.Mode == DownloadMode.AudioOnly ||
            request.HasClipRange ||
            (request.Mode == DownloadMode.Video && !string.Equals(sourceExt, targetExt, StringComparison.OrdinalIgnoreCase)))
        {
            var ffmpegPath = _dependencies.ResolveToolPath("ffmpeg.exe");
            if (File.Exists(ffmpegPath))
            {
                job.Status = DownloadStatus.Converting;
                job.SpeedBytesPerSecond = 0;
                job.EtaSeconds = null;
                JobUpdated?.Invoke(this, job);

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

                if (request.Mode == DownloadMode.AudioOnly)
                {
                    ffArgs.Add("-vn");
                    if (request.AudioBitrate != AudioBitrate.Original && request.AudioFormat is not (AudioFormat.Wav or AudioFormat.Flac))
                    {
                        ffArgs.Add("-b:a");
                        ffArgs.Add($"{(int)request.AudioBitrate}k");
                    }
                }
                else if (request.HasClipRange)
                {
                    ffArgs.AddRange(["-c:v", "libx264", "-preset", "fast", "-crf", "20", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart"]);
                }
                else
                {
                    ffArgs.Add("-c:v");
                    ffArgs.Add("copy");
                    ffArgs.Add("-c:a");
                    ffArgs.Add("copy");
                }
                ffArgs.Add(plannedOutputPath);

                var res = await _runner.RunBufferedAsync(ffmpegPath, ffArgs, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (res.ExitCode == 0 && File.Exists(plannedOutputPath))
                {
                    try { File.Delete(partPath); } catch { }
                    return plannedOutputPath;
                }
            }
        }

        File.Move(partPath, plannedOutputPath, overwrite: true);
        return plannedOutputPath;
    }

    private async Task<string> ExecuteThumbnailOnlyDownloadAsync(
        DownloadJob job,
        DownloadRequest request,
        string plannedOutputPath,
        CancellationToken cancellationToken)
    {
        var partPath = plannedOutputPath + ".part";
        var wantPng = request.ThumbnailFormat == ThumbnailImageFormat.Png;

        // 1. Fast path: fetch direct thumbnail URL via hardened PublicNetworkAddress HttpClient
        if (!string.IsNullOrWhiteSpace(request.ThumbnailUrl) && UrlValidator.Validate(request.ThumbnailUrl).IsValid)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, request.ThumbnailUrl);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36");
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    if (bytes.Length >= 32)
                    {
                        await File.WriteAllBytesAsync(partPath, bytes, cancellationToken).ConfigureAwait(false);
                        job.DownloadedBytes = bytes.Length;
                        job.TotalBytes = bytes.Length;
                        job.ProgressPercent = 70;
                        JobUpdated?.Invoke(this, job);

                        var isPng = bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
                        var isJpg = bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

                        if ((wantPng && isPng) || (!wantPng && isJpg))
                        {
                            File.Move(partPath, plannedOutputPath, overwrite: true);
                            return plannedOutputPath;
                        }

                        var ffmpegPath = _dependencies.ResolveToolPath("ffmpeg.exe");
                        if (File.Exists(ffmpegPath))
                        {
                            job.Status = DownloadStatus.Converting;
                            JobUpdated?.Invoke(this, job);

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
                            ffArgs.Add(plannedOutputPath);

                            var conv = await _runner.RunBufferedAsync(ffmpegPath, ffArgs, cancellationToken: cancellationToken).ConfigureAwait(false);
                            if (conv.ExitCode == 0 && File.Exists(plannedOutputPath))
                            {
                                try { File.Delete(partPath); } catch { }
                                return plannedOutputPath;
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
        var ytDlpPath = _dependencies.ResolveToolPath("yt-dlp.exe");
        if (!File.Exists(ytDlpPath))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.OutdatedDependencies,
                "Error_MissingYtDlp",
                "yt-dlp executable was not found."));
        }

        var ffmpegBin = _dependencies.ResolveToolPath("ffmpeg.exe");
        var ffprobeBin = _dependencies.ResolveToolPath("ffprobe.exe");
        var ffmpegDir = (File.Exists(ffmpegBin) && File.Exists(ffprobeBin) &&
                         string.Equals(Path.GetDirectoryName(ffmpegBin), Path.GetDirectoryName(ffprobeBin), StringComparison.OrdinalIgnoreCase))
            ? Path.GetDirectoryName(ffmpegBin)
            : null;

        var workDir = Path.Combine(Path.GetDirectoryName(plannedOutputPath)!, $".d2u_thumb_{job.Id[..8]}");
        Directory.CreateDirectory(workDir);
        try
        {
            var args = YtDlpArgumentBuilder.BuildArguments(
                request,
                Path.Combine(workDir, "thumb"),
                ffmpegDir,
                hwCaps: null,
                _settingsService.Current.ConversionPreset,
                preferRemuxOverRecode: true);

            var res = await _runner.RunBufferedAsync(ytDlpPath, args, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (res.ExitCode != 0)
                throw new DownloadFailureException(ErrorClassifier.Classify(res.StandardError));

            var targetExt = wantPng ? ".png" : ".jpg";
            var produced = Directory.GetFiles(workDir, "thumb.*")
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

            var finalTarget = produced.EndsWith(targetExt, StringComparison.OrdinalIgnoreCase)
                ? plannedOutputPath
                : Path.ChangeExtension(plannedOutputPath, Path.GetExtension(produced));

            File.Move(produced, finalTarget, overwrite: true);
            return finalTarget;
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private async Task<string> ExecuteSubtitlesOnlyDownloadAsync(
        DownloadJob job,
        DownloadRequest request,
        string plannedOutputPath,
        CancellationToken cancellationToken)
    {
        var ytDlpPath = _dependencies.ResolveToolPath("yt-dlp.exe");
        if (!File.Exists(ytDlpPath))
        {
            throw new DownloadFailureException(new ClassifiedError(
                DownloadErrorKind.OutdatedDependencies,
                "Error_MissingYtDlp",
                "yt-dlp executable was not found."));
        }

        var ffmpegBin = _dependencies.ResolveToolPath("ffmpeg.exe");
        var ffprobeBin = _dependencies.ResolveToolPath("ffprobe.exe");
        var ffmpegDir = (File.Exists(ffmpegBin) && File.Exists(ffprobeBin) &&
                         string.Equals(Path.GetDirectoryName(ffmpegBin), Path.GetDirectoryName(ffprobeBin), StringComparison.OrdinalIgnoreCase))
            ? Path.GetDirectoryName(ffmpegBin)
            : null;

        var workDir = Path.Combine(Path.GetDirectoryName(plannedOutputPath)!, $".d2u_sub_{job.Id[..8]}");
        Directory.CreateDirectory(workDir);
        try
        {
            job.Status = DownloadStatus.Downloading;
            job.ProgressPercent = 25;
            JobUpdated?.Invoke(this, job);

            var args = YtDlpArgumentBuilder.BuildArguments(
                request,
                Path.Combine(workDir, "subtitle"),
                ffmpegDir,
                hwCaps: null,
                _settingsService.Current.ConversionPreset,
                preferRemuxOverRecode: true);

            var res = await _runner.RunBufferedAsync(ytDlpPath, args, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (res.ExitCode != 0)
                throw new DownloadFailureException(ErrorClassifier.Classify(res.StandardError));

            var subFiles = Directory.GetFiles(workDir, "subtitle.*")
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
            var preferredLangs = (request.SubtitleLanguages ?? "pt,en,es")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            string? chosen = null;
            foreach (var lang in preferredLangs)
            {
                chosen = subFiles.FirstOrDefault(f =>
                {
                    var name = Path.GetFileNameWithoutExtension(f);
                    return name.EndsWith($".{lang}", StringComparison.OrdinalIgnoreCase) ||
                           name.Contains($".{lang}-", StringComparison.OrdinalIgnoreCase);
                });
                if (chosen is not null) break;
            }
            chosen ??= subFiles.OrderByDescending(f => new FileInfo(f).Length).First();

            if (request.SubtitleFormat == SubtitleExportFormat.Txt)
            {
                job.Status = DownloadStatus.Converting;
                job.ProgressPercent = 85;
                JobUpdated?.Invoke(this, job);

                var rawSub = await File.ReadAllTextAsync(chosen, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                var cleanText = SubtitleCleaner.ConvertToPlainText(rawSub);
                await File.WriteAllTextAsync(plannedOutputPath, cleanText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
                return plannedOutputPath;
            }

            File.Move(chosen, plannedOutputPath, overwrite: true);
            return plannedOutputPath;
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private void HandleYtDlpOutputLine(DownloadJob job, string line, Stopwatch lastUiNotify, ref string? detectedFinalPath)
    {
        if (line.StartsWith(YtDlpArgumentBuilder.ProgressPrefix, StringComparison.Ordinal))
        {
            ParseYtDlpProgress(job, line[YtDlpArgumentBuilder.ProgressPrefix.Length..]);
            if (lastUiNotify.ElapsedMilliseconds >= 120)
            {
                lastUiNotify.Restart();
                job.UpdatedAtUtc = DateTime.UtcNow;
                JobUpdated?.Invoke(this, job);
            }
        }
        else if (line.StartsWith(YtDlpArgumentBuilder.PostProcessPrefix, StringComparison.Ordinal))
        {
            var ppInfo = line[YtDlpArgumentBuilder.PostProcessPrefix.Length..];
            job.Status = ppInfo.Contains("Merger", StringComparison.OrdinalIgnoreCase)
                ? DownloadStatus.Merging
                : DownloadStatus.Converting;
            job.SpeedBytesPerSecond = 0;
            job.EtaSeconds = null;
            job.UpdatedAtUtc = DateTime.UtcNow;
            JobUpdated?.Invoke(this, job);
        }
        else if (line.StartsWith(YtDlpArgumentBuilder.FinalFilePrefix, StringComparison.Ordinal))
        {
            var candidate = line[YtDlpArgumentBuilder.FinalFilePrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(candidate))
                detectedFinalPath = candidate;
        }
    }

    private static void ParseYtDlpProgress(DownloadJob job, string payload)
    {
        var parts = payload.Split('|');
        if (parts.Length < 6) return;

        if (long.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var dl))
            job.DownloadedBytes = dl;

        if (long.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var tot) && tot > 0)
            job.TotalBytes = tot;
        else if (long.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var est) && est > 0)
            job.TotalBytes = est;

        if (double.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var spd) && spd >= 0)
            job.SpeedBytesPerSecond = spd;

        if (double.TryParse(parts[4], NumberStyles.Any, CultureInfo.InvariantCulture, out var eta) && eta >= 0)
            job.EtaSeconds = (int)Math.Round(eta);

        if (job.TotalBytes is > 0 && job.DownloadedBytes >= 0)
        {
            job.ProgressPercent = Math.Clamp(job.DownloadedBytes * 100.0 / job.TotalBytes.Value, 0, 100);
        }
        else
        {
            var pctRaw = parts[5].Replace("%", string.Empty, StringComparison.Ordinal).Trim();
            if (double.TryParse(pctRaw, NumberStyles.Any, CultureInfo.InvariantCulture, out var pct))
            {
                job.ProgressPercent = Math.Clamp(pct, 0, 100);
            }
        }

        job.Status = DownloadStatus.Downloading;
    }

    private static void CheckDiskSpaceOrThrow(string targetDir, long? estimatedBytes)
    {
        try
        {
            var root = Path.GetPathRoot(targetDir);
            if (string.IsNullOrWhiteSpace(root)) return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;

            var required = (estimatedBytes ?? 25L * 1024 * 1024) + (50L * 1024 * 1024);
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

    private static void CleanupPartialFiles(string? plannedOutputPath)
    {
        if (string.IsNullOrWhiteSpace(plannedOutputPath)) return;
        try
        {
            var dir = Path.GetDirectoryName(plannedOutputPath);
            var baseName = Path.GetFileNameWithoutExtension(plannedOutputPath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || string.IsNullOrWhiteSpace(baseName))
                return;

            foreach (var file in Directory.GetFiles(dir, baseName + "*"))
            {
                if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) ||
                    file.Contains(".part-Frag", StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private static string ResolveExpectedExtension(DownloadRequest request)
    {
        if (request.Mode == DownloadMode.ThumbnailOnly)
            return request.ThumbnailFormat == ThumbnailImageFormat.Png ? "png" : "jpg";
        if (request.Mode == DownloadMode.SubtitlesOnly)
            return request.SubtitleFormat.ToString().ToLowerInvariant();
        if (request.Mode == DownloadMode.AudioOnly)
            return request.AudioFormat.ToString().ToLowerInvariant();
        if (request.Mode == DownloadMode.ImageOrCarousel)
            return string.IsNullOrWhiteSpace(request.DirectMediaExtension) ? "jpg" : request.DirectMediaExtension.TrimStart('.').ToLowerInvariant();
        if (request.Mode == DownloadMode.QuickMp4)
            return "mp4";
        return request.VideoContainer.ToString().ToLowerInvariant();
    }

    private static DownloadRequest DeserializeRequest(DownloadJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.RequestJson))
        {
            var parsed = JsonSerializer.Deserialize<DownloadRequest>(job.RequestJson, JsonOptions);
            if (parsed is not null)
                return parsed;
        }

        return new DownloadRequest
        {
            Url = job.Url,
            Title = job.Title,
            Author = job.Author,
            PlatformId = job.PlatformId,
            PlatformName = job.PlatformName,
            OutputDirectory = AppSettings.GetDefaultDownloadsFolder()
        };
    }

    private async Task PersistAndNotifyAsync(DownloadJob job)
    {
        try
        {
            await _queueRepo.UpsertAsync(job).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warn("DownloadManager", $"Failed persisting job state: {ex.Message}");
        }

        JobUpdated?.Invoke(this, job);
    }

    private sealed class JobControl
    {
        public CancellationTokenSource Cts { get; } = new();
        public bool PauseRequested { get; set; }
        public bool CancelRequested { get; set; }
    }

    private sealed class DownloadFailureException(ClassifiedError error) : Exception(error.ResourceKey)
    {
        public ClassifiedError ClassifiedError { get; } = error;
    }
}
