using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.AI;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.Infrastructure.Automation;

/// <summary>
/// Multi-step local media automation engine (v3.0).
/// Orchestrates ordered pipelines reusing existing download, conversion, image, metadata, and optional AI services.
/// Persists independent step states so a failed step N can be retried in isolation without re-executing steps 1..N-1.
/// Never overwrites user originals by default.
/// </summary>
public sealed class AutomationEngine : IAutomationEngine
{
    public const string BuiltInDownloadForEditingId = "builtin_download_for_editing";
    public const string BuiltInPodcastAudioId = "builtin_podcast_audio";
    public const string BuiltInOptimizeImagesWebId = "builtin_optimize_images_web";
    public const string BuiltInDownloadZipId = "builtin_download_zip";

    private readonly IAutomationRepository _repo;
    private readonly ISettingsService _settingsService;
    private readonly IDownloadManager _downloadManager;
    private readonly ILocalMediaConverterService _converterService;
    private readonly ILocalImageProcessingService _imageService;
    private readonly IAudioMetadataService _audioMetadataService;
    private readonly IOptionalComponentManager? _optionalComponentManager;
    private readonly ILocalTranscriptionService? _transcriptionService;
    private readonly ILocalBackgroundRemovalService? _bgRemovalService;
    private readonly ILocalOcrService? _ocrService;
    private readonly ILocalImageUpscaleService? _upscaleService;
    private readonly ILocalAudioEnhanceService? _audioEnhanceService;
    private readonly IDiagnosticsLogger _logger;
    private readonly string _stagingRoot;
    private readonly Action<string>? _onGeneratedOutput;

    private readonly ConcurrentDictionary<string, AutomationRun> _runs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRunCts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _activeRunTasks = new(StringComparer.Ordinal);
    private readonly object _runLock = new();
    private bool _disposed;

    public event EventHandler<AutomationRun>? RunAdded;
    public event EventHandler<AutomationRun>? RunUpdated;
    public event EventHandler<AutomationRun>? RunCompleted;
    public event EventHandler<AutomationRun>? RunFailed;
    public event EventHandler? PipelinesChanged;

    public AutomationEngine(
        IAutomationRepository repo,
        ISettingsService settingsService,
        IDownloadManager downloadManager,
        ILocalMediaConverterService converterService,
        ILocalImageProcessingService imageService,
        IAudioMetadataService audioMetadataService,
        IDiagnosticsLogger logger,
        AppPaths? paths = null,
        IOptionalComponentManager? optionalComponentManager = null,
        ILocalTranscriptionService? transcriptionService = null,
        ILocalBackgroundRemovalService? bgRemovalService = null,
        ILocalOcrService? ocrService = null,
        ILocalImageUpscaleService? upscaleService = null,
        ILocalAudioEnhanceService? audioEnhanceService = null,
        Action<string>? onGeneratedOutput = null)
    {
        _repo = repo;
        _settingsService = settingsService;
        _downloadManager = downloadManager;
        _converterService = converterService;
        _imageService = imageService;
        _audioMetadataService = audioMetadataService;
        _logger = logger;
        _optionalComponentManager = optionalComponentManager;
        _transcriptionService = transcriptionService;
        _bgRemovalService = bgRemovalService;
        _ocrService = ocrService;
        _upscaleService = upscaleService;
        _audioEnhanceService = audioEnhanceService;
        _onGeneratedOutput = onGeneratedOutput;
        _stagingRoot = paths is not null
            ? Path.Combine(paths.DataDirectory, "cache", "automations")
            : Path.Combine(Path.GetTempPath(), "down2u_automations");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _repo.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await EnsureBuiltInPipelinesAsync(cancellationToken).ConfigureAwait(false);

        var savedRuns = await _repo.GetRunsAsync(limit: 100, cancellationToken).ConfigureAwait(false);
        foreach (var run in savedRuns)
        {
            if (run.Status is AutomationRunStatus.Running or AutomationRunStatus.Pending)
            {
                // Recover interrupted runs cleanly so the user can retry the interrupted step
                var steps = run.GetStepStates();
                var runningStep = steps.FirstOrDefault(s => s.Status == AutomationStepStatus.Running)
                                  ?? steps.FirstOrDefault(s => s.Status == AutomationStepStatus.Pending);
                if (runningStep is not null)
                {
                    runningStep.Status = AutomationStepStatus.Failed;
                    runningStep.ErrorResourceKey = "Automation_RunInterrupted";
                    runningStep.ErrorMessage = "Interrupted when application closed.";
                    runningStep.CompletedAtUtc = DateTime.UtcNow;
                }
                run.SetStepStates(steps);
                run.Status = AutomationRunStatus.Failed;
                run.ErrorSummary = "Automation_RunInterrupted";
                run.CompletedAtUtc = DateTime.UtcNow;
                await _repo.UpsertRunAsync(run, cancellationToken).ConfigureAwait(false);
            }

            _runs[run.Id] = run;
        }
    }

    public IReadOnlyList<AutomationRun> GetRunsSnapshot()
    {
        lock (_runLock)
        {
            return _runs.Values
                .OrderByDescending(r => r.StartedAtUtc)
                .Select(r => r.CloneSnapshot())
                .ToList();
        }
    }

    public Task<IReadOnlyList<AutomationPipeline>> GetPipelinesAsync(CancellationToken cancellationToken = default) =>
        _repo.GetPipelinesAsync(cancellationToken);

    public async Task<AutomationPipeline> SavePipelineAsync(AutomationPipeline pipeline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        if (string.IsNullOrWhiteSpace(pipeline.Name))
            throw new ArgumentException("Pipeline name is required.", nameof(pipeline));

        pipeline.UpdatedAtUtc = DateTime.UtcNow;
        await _repo.UpsertPipelineAsync(pipeline, cancellationToken).ConfigureAwait(false);
        PipelinesChanged?.Invoke(this, EventArgs.Empty);
        return pipeline;
    }

    public async Task DeletePipelineAsync(string pipelineId, CancellationToken cancellationToken = default)
    {
        await _repo.DeletePipelineAsync(pipelineId, cancellationToken).ConfigureAwait(false);
        PipelinesChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<string> GetMissingOptionalComponents(AutomationPipeline pipeline)
    {
        if (pipeline is null || _optionalComponentManager is null)
            return [];

        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Require(string componentId)
        {
            if (string.IsNullOrWhiteSpace(componentId))
                return;
            if (!_optionalComponentManager.IsComponentReady(componentId) && seen.Add(componentId))
                missing.Add(componentId);
        }

        foreach (var step in pipeline.GetSteps().Where(s => s.IsEnabled))
        {
            var cfg = step.GetConfig();
            switch (step.Kind)
            {
                case AutomationStepKind.GenerateSubtitlesWhisper:
                    Require(OptionalComponentIds.WhisperCli);
                    Require(OptionalComponentIds.ForWhisperModel(cfg.WhisperModel));
                    break;
                case AutomationStepKind.RemoveBackground:
                    Require(OptionalComponentIds.OnnxRuntimeDml);
                    Require(OptionalComponentIds.ForBackgroundRemovalModel(cfg.BgRemovalModel));
                    break;
                case AutomationStepKind.ExtractTextOcr:
                    Require(OptionalComponentIds.TesseractCli);
                    foreach (var lang in ParseOcrLanguages(cfg.OcrLanguages))
                    {
                        var langComp = OptionalComponentIds.ForOcrLanguage(lang);
                        if (!string.IsNullOrEmpty(langComp))
                            Require(langComp);
                    }
                    break;
                case AutomationStepKind.UpscaleImage:
                    Require(OptionalComponentIds.RealEsrganVulkan);
                    break;
                case AutomationStepKind.EnhanceAudio:
                    Require(OptionalComponentIds.DeepFilterNetCli);
                    break;
            }
        }

        return missing;
    }

    public async Task<AutomationRun> StartRunAsync(
        string pipelineId,
        string inputSource,
        string? outputDirectoryOverride = null,
        CancellationToken cancellationToken = default)
    {
        var pipeline = await _repo.GetPipelineByIdAsync(pipelineId, cancellationToken).ConfigureAwait(false)
                       ?? throw new InvalidOperationException($"Automation pipeline '{pipelineId}' was not found.");

        var enabledSteps = pipeline.GetSteps().Where(s => s.IsEnabled).OrderBy(s => s.Order).ToList();
        if (enabledSteps.Count == 0)
            throw new InvalidOperationException("Automation pipeline has no enabled steps.");

        var runId = Guid.NewGuid().ToString("N");
        var stagingDir = Path.Combine(_stagingRoot, $"run_{runId}");

        var stepStates = enabledSteps.Select((s, idx) => new AutomationStepExecutionState
        {
            StepId = s.Id,
            Order = idx,
            Kind = s.Kind,
            Name = string.IsNullOrWhiteSpace(s.Name) ? s.Kind.ToString() : s.Name,
            Status = AutomationStepStatus.Pending
        }).ToList();

        var run = new AutomationRun
        {
            Id = runId,
            PipelineId = pipeline.Id,
            PipelineName = pipeline.Name,
            InputSource = inputSource?.Trim() ?? string.Empty,
            Status = AutomationRunStatus.Pending,
            StagingDirectory = stagingDir,
            ProgressPercent = 0,
            CurrentStepName = stepStates[0].Name,
            StartedAtUtc = DateTime.UtcNow
        };
        run.SetStepStates(stepStates);

        // Pre-flight validation of optional AI components BEFORE starting expensive download/transform steps
        var missingComponents = GetMissingOptionalComponents(pipeline);
        if (missingComponents.Count > 0)
        {
            var firstAiIdx = stepStates.FindIndex(s => IsAiStep(s.Kind));
            if (firstAiIdx >= 0)
            {
                stepStates[firstAiIdx].Status = AutomationStepStatus.Failed;
                stepStates[firstAiIdx].ErrorResourceKey = "Automation_MissingOptionalComponent";
                stepStates[firstAiIdx].ErrorMessage = $"Missing optional AI component(s): {string.Join(", ", missingComponents)}";
            }

            run.SetStepStates(stepStates);
            run.Status = AutomationRunStatus.Failed;
            run.ErrorSummary = $"Missing optional AI component(s): {string.Join(", ", missingComponents)}";
            run.CompletedAtUtc = DateTime.UtcNow;

            _runs[run.Id] = run;
            await _repo.UpsertRunAsync(run, cancellationToken).ConfigureAwait(false);
            RunAdded?.Invoke(this, run.CloneSnapshot());
            RunFailed?.Invoke(this, run.CloneSnapshot());
            return run.CloneSnapshot();
        }

        Directory.CreateDirectory(stagingDir);
        _runs[run.Id] = run;
        await _repo.UpsertRunAsync(run, cancellationToken).ConfigureAwait(false);
        RunAdded?.Invoke(this, run.CloneSnapshot());

        var targetOutDir = ResolveEffectiveOutputDir(pipeline, outputDirectoryOverride);
        LaunchRunExecution(run, pipeline, enabledSteps, startStepIndex: 0, targetOutDir, cancellationToken);
        return run.CloneSnapshot();
    }

    public async Task<AutomationRun?> RetryFailedStepAsync(string runId, CancellationToken cancellationToken = default)
    {
        if (!_runs.TryGetValue(runId, out var run))
        {
            run = await _repo.GetRunByIdAsync(runId, cancellationToken).ConfigureAwait(false);
            if (run is null)
                return null;
            _runs[run.Id] = run;
        }

        if (_activeRunCts.ContainsKey(run.Id))
            return run.CloneSnapshot();

        var pipeline = await _repo.GetPipelineByIdAsync(run.PipelineId, cancellationToken).ConfigureAwait(false);
        if (pipeline is null)
            return null;

        var enabledSteps = pipeline.GetSteps().Where(s => s.IsEnabled).OrderBy(s => s.Order).ToList();
        var states = run.GetStepStates();
        if (states.Count == 0 || enabledSteps.Count == 0)
            return null;

        var failedIndex = states.FindIndex(s => s.Status is AutomationStepStatus.Failed or AutomationStepStatus.Running or AutomationStepStatus.Pending);
        if (failedIndex < 0)
            return run.CloneSnapshot();

        // Validate optional AI components before retrying
        var missingComponents = GetMissingOptionalComponents(pipeline);
        if (missingComponents.Count > 0)
        {
            lock (_runLock)
            {
                states[failedIndex].Status = AutomationStepStatus.Failed;
                states[failedIndex].ErrorResourceKey = "Automation_MissingOptionalComponent";
                states[failedIndex].ErrorMessage = $"Missing optional AI component(s): {string.Join(", ", missingComponents)}";
                run.SetStepStates(states);
                run.Status = AutomationRunStatus.Failed;
                run.ErrorSummary = states[failedIndex].ErrorMessage;
                run.CompletedAtUtc = DateTime.UtcNow;
            }
            await PersistAndNotifyAsync(run, isFailed: true).ConfigureAwait(false);
            return run.CloneSnapshot();
        }

        // Preserve completed steps 0..(failedIndex-1); reset only failedIndex..end to Pending
        lock (_runLock)
        {
            for (var i = failedIndex; i < states.Count; i++)
            {
                states[i].Status = AutomationStepStatus.Pending;
                states[i].StartedAtUtc = null;
                states[i].CompletedAtUtc = null;
                states[i].ErrorMessage = null;
                states[i].ErrorResourceKey = null;
                states[i].OutputPath = null;
                states[i].ArtifactPaths = [];
            }

            run.SetStepStates(states);
            run.Status = AutomationRunStatus.Running;
            run.ErrorSummary = null;
            run.CompletedAtUtc = null;
            run.CurrentStepName = states[failedIndex].Name;
            if (string.IsNullOrWhiteSpace(run.StagingDirectory))
                run.StagingDirectory = Path.Combine(_stagingRoot, $"run_{run.Id}");
            Directory.CreateDirectory(run.StagingDirectory);
        }

        await PersistAndNotifyAsync(run).ConfigureAwait(false);
        var targetOutDir = ResolveEffectiveOutputDir(pipeline, outputDirectoryOverride: null);
        LaunchRunExecution(run, pipeline, enabledSteps, failedIndex, targetOutDir, cancellationToken);
        return run.CloneSnapshot();
    }

    public async Task CancelRunAsync(string runId)
    {
        if (_activeRunCts.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            if (_activeRunTasks.TryGetValue(runId, out var task))
            {
                try { await task.ConfigureAwait(false); } catch { }
            }
            return;
        }

        if (_runs.TryGetValue(runId, out var run) && run.Status is AutomationRunStatus.Pending or AutomationRunStatus.Running)
        {
            lock (_runLock)
            {
                run.Status = AutomationRunStatus.Cancelled;
                run.CompletedAtUtc = DateTime.UtcNow;
            }
            CleanupStagingDirectory(run.StagingDirectory);
            await PersistAndNotifyAsync(run).ConfigureAwait(false);
        }
    }

    public async Task DeleteRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        await CancelRunAsync(runId).ConfigureAwait(false);
        if (_runs.TryRemove(runId, out var removed))
        {
            CleanupStagingDirectory(removed.StagingDirectory);
        }
        await _repo.DeleteRunAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearCompletedRunsAsync(CancellationToken cancellationToken = default)
    {
        var toRemove = _runs.Values
            .Where(r => r.Status is AutomationRunStatus.Completed or AutomationRunStatus.Failed or AutomationRunStatus.Cancelled)
            .ToList();

        foreach (var run in toRemove)
        {
            _runs.TryRemove(run.Id, out _);
            CleanupStagingDirectory(run.StagingDirectory);
        }

        await _repo.ClearCompletedRunsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ShutdownAsync()
    {
        foreach (var kv in _activeRunCts)
        {
            try { kv.Value.Cancel(); } catch { }
        }

        var tasks = _activeRunTasks.Values.ToArray();
        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort graceful shutdown
            }
        }
    }

    private void LaunchRunExecution(
        AutomationRun run,
        AutomationPipeline pipeline,
        List<AutomationStepDefinition> enabledSteps,
        int startStepIndex,
        string targetOutputDirectory,
        CancellationToken externalCt)
    {
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _activeRunCts[run.Id] = linkedCts;

        var task = Task.Run(async () =>
        {
            try
            {
                await ExecuteRunCoreAsync(run, pipeline, enabledSteps, startStepIndex, targetOutputDirectory, linkedCts.Token).ConfigureAwait(false);
            }
            finally
            {
                _activeRunCts.TryRemove(run.Id, out _);
                _activeRunTasks.TryRemove(run.Id, out _);
                linkedCts.Dispose();
            }
        }, CancellationToken.None);

        _activeRunTasks[run.Id] = task;
    }

    private async Task ExecuteRunCoreAsync(
        AutomationRun run,
        AutomationPipeline pipeline,
        List<AutomationStepDefinition> enabledSteps,
        int startStepIndex,
        string targetOutputDirectory,
        CancellationToken ct)
    {
        var states = run.GetStepStates();
        var stagingDir = run.StagingDirectory ?? Path.Combine(_stagingRoot, $"run_{run.Id}");
        Directory.CreateDirectory(stagingDir);

        // Reconstruct working file & accumulated sidecar artifacts from completed steps 0..(startStepIndex-1)
        string currentPath = run.InputSource;
        var accumulatedArtifacts = new List<string>();
        for (var i = 0; i < startStepIndex && i < states.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(states[i].OutputPath))
                currentPath = states[i].OutputPath!;
            if (states[i].ArtifactPaths is { Count: > 0 })
            {
                foreach (var art in states[i].ArtifactPaths)
                {
                    if (!string.IsNullOrWhiteSpace(art) && File.Exists(art) && !accumulatedArtifacts.Contains(art, StringComparer.OrdinalIgnoreCase))
                        accumulatedArtifacts.Add(art);
                }
            }
        }

        lock (_runLock)
        {
            run.Status = AutomationRunStatus.Running;
            run.ErrorSummary = null;
        }
        await PersistAndNotifyAsync(run).ConfigureAwait(false);

        var totalSteps = Math.Max(1, Math.Min(enabledSteps.Count, states.Count));

        for (var i = startStepIndex; i < totalSteps; i++)
        {
            ct.ThrowIfCancellationRequested();

            var def = enabledSteps[i];
            var state = states[i];
            var stepStagingDir = Path.Combine(stagingDir, $"step_{i:D2}_{def.Kind}");
            Directory.CreateDirectory(stepStagingDir);

            lock (_runLock)
            {
                state.Status = AutomationStepStatus.Running;
                state.StartedAtUtc = DateTime.UtcNow;
                state.InputPath = currentPath;
                state.ErrorMessage = null;
                state.ErrorResourceKey = null;
                run.CurrentStepName = state.Name;
                run.ProgressPercent = Math.Round((double)i / totalSteps * 100.0, 1);
                run.SetStepStates(states);
            }
            await PersistAndNotifyAsync(run).ConfigureAwait(false);

            try
            {
                var stepProgress = new Progress<double>(pct =>
                {
                    var overall = ((i + Math.Clamp(pct, 0, 100) / 100.0) / totalSteps) * 100.0;
                    lock (_runLock)
                    {
                        run.ProgressPercent = Math.Round(Math.Clamp(overall, 0, 99.5), 1);
                    }
                    RunUpdated?.Invoke(this, run.CloneSnapshot());
                });

                var outcome = await ExecuteSingleStepAsync(
                    def,
                    currentPath,
                    accumulatedArtifacts,
                    stepStagingDir,
                    targetOutputDirectory,
                    stepProgress,
                    ct).ConfigureAwait(false);

                if (outcome.Skipped)
                {
                    lock (_runLock)
                    {
                        state.Status = AutomationStepStatus.Skipped;
                        state.OutputPath = currentPath;
                        state.CompletedAtUtc = DateTime.UtcNow;
                        run.SetStepStates(states);
                    }
                    await PersistAndNotifyAsync(run).ConfigureAwait(false);
                    continue;
                }

                if (!outcome.Success)
                {
                    lock (_runLock)
                    {
                        state.Status = AutomationStepStatus.Failed;
                        state.ErrorResourceKey = outcome.ErrorResourceKey;
                        state.ErrorMessage = outcome.ErrorMessage ?? "Step failed.";
                        state.CompletedAtUtc = DateTime.UtcNow;
                        run.Status = AutomationRunStatus.Failed;
                        run.ErrorSummary = state.ErrorMessage;
                        run.CompletedAtUtc = DateTime.UtcNow;
                        run.SetStepStates(states);
                    }
                    // Preserve staging directory on failure so RetryFailedStepAsync can resume from step i without re-running 0..i-1
                    await PersistAndNotifyAsync(run, isFailed: true).ConfigureAwait(false);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(outcome.OutputPath))
                    currentPath = outcome.OutputPath;

                var stepArtifacts = outcome.AddedArtifacts ?? [];
                foreach (var art in stepArtifacts)
                {
                    if (!string.IsNullOrWhiteSpace(art) && File.Exists(art) && !accumulatedArtifacts.Contains(art, StringComparer.OrdinalIgnoreCase))
                        accumulatedArtifacts.Add(art);
                }

                lock (_runLock)
                {
                    state.Status = AutomationStepStatus.Completed;
                    state.OutputPath = currentPath;
                    state.ArtifactPaths = stepArtifacts.ToList();
                    state.CompletedAtUtc = DateTime.UtcNow;
                    run.ProgressPercent = Math.Round((double)(i + 1) / totalSteps * 100.0, 1);
                    run.SetStepStates(states);
                }
                await PersistAndNotifyAsync(run).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_runLock)
                {
                    state.Status = AutomationStepStatus.Failed;
                    state.ErrorResourceKey = "Automation_RunCancelled";
                    state.ErrorMessage = "Cancelled by user.";
                    state.CompletedAtUtc = DateTime.UtcNow;
                    run.Status = AutomationRunStatus.Cancelled;
                    run.ErrorSummary = "Cancelled by user.";
                    run.CompletedAtUtc = DateTime.UtcNow;
                    run.SetStepStates(states);
                }
                CleanupStagingDirectory(stagingDir);
                await PersistAndNotifyAsync(run).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                _logger.Warn("Automation", $"Step {i} ({def.Kind}) failed in run {run.Id}: {ex.Message}");
                lock (_runLock)
                {
                    state.Status = AutomationStepStatus.Failed;
                    state.ErrorMessage = ex.Message;
                    state.CompletedAtUtc = DateTime.UtcNow;
                    run.Status = AutomationRunStatus.Failed;
                    run.ErrorSummary = ex.Message;
                    run.CompletedAtUtc = DateTime.UtcNow;
                    run.SetStepStates(states);
                }
                await PersistAndNotifyAsync(run, isFailed: true).ConfigureAwait(false);
                return;
            }
        }

        // If the pipeline did not end with an explicit SaveToFolder step and the output still sits in staging, promote it safely
        var finalPath = currentPath;
        if (!string.IsNullOrWhiteSpace(finalPath) &&
            File.Exists(finalPath) &&
            IsInsideDirectory(finalPath, stagingDir))
        {
            finalPath = CopyFileSafelyToDestination(finalPath, targetOutputDirectory);
            _onGeneratedOutput?.Invoke(finalPath);
            foreach (var art in accumulatedArtifacts)
            {
                if (File.Exists(art) && !string.Equals(art, currentPath, StringComparison.OrdinalIgnoreCase) && IsInsideDirectory(art, stagingDir))
                {
                    var promotedArt = CopyFileSafelyToDestination(art, targetOutputDirectory);
                    _onGeneratedOutput?.Invoke(promotedArt);
                }
            }
        }

        lock (_runLock)
        {
            run.FinalOutputPath = finalPath;
            run.ProgressPercent = 100;
            run.Status = AutomationRunStatus.Completed;
            run.CompletedAtUtc = DateTime.UtcNow;
            run.ErrorSummary = null;
        }

        CleanupStagingDirectory(stagingDir);
        await PersistAndNotifyAsync(run, isCompleted: true).ConfigureAwait(false);
    }

    private sealed record StepOutcome(
        bool Success,
        string? OutputPath = null,
        IReadOnlyList<string>? AddedArtifacts = null,
        bool Skipped = false,
        string? ErrorResourceKey = null,
        string? ErrorMessage = null);

    private async Task<StepOutcome> ExecuteSingleStepAsync(
        AutomationStepDefinition def,
        string currentInput,
        List<string> accumulatedArtifacts,
        string stepStagingDir,
        string targetOutputDirectory,
        IProgress<double> progress,
        CancellationToken ct)
    {
        var cfg = def.GetConfig();
        var settings = _settingsService.Current;

        switch (def.Kind)
        {
            case AutomationStepKind.DownloadUrl:
            {
                var urlCheck = UrlValidator.Validate(currentInput);
                if (!urlCheck.IsValid || urlCheck.NormalizedUri is null)
                    return new StepOutcome(false, ErrorResourceKey: "Error_InvalidUrl", ErrorMessage: $"Invalid URL: {urlCheck.ErrorReason}");

                var platform = PlatformRegistry.Detect(urlCheck.NormalizedUri);
                var req = new DownloadRequest
                {
                    Url = urlCheck.NormalizedUri.AbsoluteUri,
                    Title = urlCheck.NormalizedUri.Host,
                    PlatformId = platform.Id,
                    PlatformName = platform.DisplayName,
                    Mode = cfg.DownloadMode,
                    VideoQuality = cfg.VideoQuality,
                    VideoContainer = cfg.VideoContainer,
                    AudioFormat = cfg.AudioFormat,
                    AudioBitrate = cfg.AudioBitrate,
                    PreserveOriginalAudioQuality = cfg.PreserveOriginalAudioQuality,
                    OutputDirectory = stepStagingDir,
                    FilenameTemplate = settings.FilenameTemplate,
                    DuplicatePolicy = DuplicateFilePolicy.AutoRename,
                    SpeedLimitKbps = settings.SpeedLimitKbps,
                    HardwareAcceleration = settings.HardwareAcceleration,
                    NeedsPreAnalysis = true
                };

                var completedJob = await EnqueueAndAwaitDownloadAsync(req, progress, ct).ConfigureAwait(false);
                if (completedJob.Status != DownloadStatus.Completed || string.IsNullOrWhiteSpace(completedJob.OutputFilePath) || !File.Exists(completedJob.OutputFilePath))
                {
                    return new StepOutcome(
                        false,
                        ErrorResourceKey: completedJob.ErrorMessage ?? "Error_Unknown",
                        ErrorMessage: completedJob.ErrorMessage ?? $"Download ended with status {completedJob.Status}.");
                }

                return new StepOutcome(true, OutputPath: completedJob.OutputFilePath);
            }

            case AutomationStepKind.LocalFile:
            case AutomationStepKind.CaptureSource:
            {
                if (string.IsNullOrWhiteSpace(currentInput) || !File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input file does not exist.");

                progress.Report(100);
                return new StepOutcome(true, OutputPath: currentInput);
            }

            case AutomationStepKind.ConvertVideo:
            {
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input media file not found.");

                var convReq = new LocalConversionRequest
                {
                    InputFilePath = currentInput,
                    OutputDirectory = stepStagingDir,
                    Preset = cfg.ConversionPreset,
                    CustomVideoFormat = cfg.CustomVideoFormat,
                    CustomVideoCodec = cfg.VideoCodec,
                    CustomVideoCrf = Math.Clamp(cfg.CustomVideoCrf, 14, 40),
                    CustomVideoMaxHeight = Math.Max(0, cfg.MaxHeight),
                    CustomVideoFps = Math.Max(0, cfg.TargetFps),
                    TargetCfrFps = Math.Max(0, cfg.TargetFps),
                    HardwareAcceleration = settings.HardwareAcceleration,
                    ConversionPreset = settings.ConversionPreset,
                    DuplicatePolicy = DuplicateFilePolicy.AutoRename
                };

                var res = await _converterService.ConvertAsync(
                    convReq,
                    new Progress<(double Percent, string Status)>(p => progress.Report(p.Percent)),
                    ct).ConfigureAwait(false);

                return res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath)
                    ? new StepOutcome(true, OutputPath: res.OutputFilePath)
                    : new StepOutcome(false, ErrorResourceKey: res.ErrorResourceKey, ErrorMessage: res.TechnicalDetails ?? res.ErrorResourceKey ?? "Video conversion failed.");
            }

            case AutomationStepKind.ConvertAudio:
            case AutomationStepKind.NormalizeAudioLufs:
            {
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input audio file not found.");

                var preset = def.Kind == AutomationStepKind.NormalizeAudioLufs
                    ? LocalConversionPreset.NormalizeAudioLufs
                    : LocalConversionPreset.ExtractAudio;

                var convReq = new LocalConversionRequest
                {
                    InputFilePath = currentInput,
                    OutputDirectory = stepStagingDir,
                    Preset = preset,
                    AudioFormat = cfg.AudioFormat,
                    AudioBitrate = cfg.AudioBitrate,
                    PreserveOriginalAudioQuality = cfg.PreserveOriginalAudioQuality && def.Kind == AutomationStepKind.ConvertAudio,
                    LoudnessTargetLufs = SettingsService.NormalizeLoudnessTargetLufs(cfg.LoudnessTargetLufs),
                    HardwareAcceleration = settings.HardwareAcceleration,
                    ConversionPreset = settings.ConversionPreset,
                    DuplicatePolicy = DuplicateFilePolicy.AutoRename
                };

                var res = await _converterService.ConvertAsync(
                    convReq,
                    new Progress<(double Percent, string Status)>(p => progress.Report(p.Percent)),
                    ct).ConfigureAwait(false);

                return res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath)
                    ? new StepOutcome(true, OutputPath: res.OutputFilePath)
                    : new StepOutcome(false, ErrorResourceKey: res.ErrorResourceKey, ErrorMessage: res.TechnicalDetails ?? res.ErrorResourceKey ?? "Audio processing failed.");
            }

            case AutomationStepKind.UpdateAudioMetadata:
            {
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input audio file not found.");
                if (!_audioMetadataService.SupportsTagging(currentInput))
                    return new StepOutcome(true, OutputPath: currentInput, Skipped: true);

                // Copy to staging before tagging so original file is never modified in place
                var stagedCopy = CopyFileSafelyToDestination(currentInput, stepStagingDir);
                var existing = _audioMetadataService.ReadTags(stagedCopy);
                var updated = new AudioTagMetadata
                {
                    Title = existing?.Title ?? Path.GetFileNameWithoutExtension(stagedCopy),
                    Artist = !string.IsNullOrWhiteSpace(cfg.AudioTagArtist) ? cfg.AudioTagArtist : existing?.Artist,
                    Album = !string.IsNullOrWhiteSpace(cfg.AudioTagAlbum) ? cfg.AudioTagAlbum : existing?.Album,
                    Genre = !string.IsNullOrWhiteSpace(cfg.AudioTagGenre) ? cfg.AudioTagGenre : existing?.Genre,
                    Year = existing?.Year,
                    TrackNumber = existing?.TrackNumber,
                    TrackCount = existing?.TrackCount,
                    Comment = existing?.Comment,
                    CoverArtBytes = existing?.CoverArtBytes,
                    CoverArtMimeType = existing?.CoverArtMimeType
                };

                var ok = _audioMetadataService.WriteTags(stagedCopy, updated, preserveExisting: true);
                progress.Report(100);
                return ok
                    ? new StepOutcome(true, OutputPath: stagedCopy)
                    : new StepOutcome(false, ErrorResourceKey: "Metadata_SaveFailed", ErrorMessage: "Failed to write audio metadata.");
            }

            case AutomationStepKind.ConvertImage:
            {
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input image file not found.");

                var imgReq = new LocalImageConvertRequest
                {
                    InputFilePath = currentInput,
                    OutputDirectory = stepStagingDir,
                    TargetFormat = cfg.TargetImageFormat == ImageFormat.Original ? ImageFormat.WebP : cfg.TargetImageFormat,
                    Quality = Math.Clamp(cfg.ImageQuality, 10, 100),
                    StripMetadata = cfg.StripMetadata,
                    DuplicatePolicy = DuplicateFilePolicy.AutoRename
                };

                var res = await _imageService.ConvertImageAsync(
                    imgReq,
                    new Progress<(double Percent, string Status)>(p => progress.Report(p.Percent)),
                    ct).ConfigureAwait(false);

                return res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath)
                    ? new StepOutcome(true, OutputPath: res.OutputFilePath)
                    : new StepOutcome(false, ErrorResourceKey: res.ErrorResourceKey, ErrorMessage: res.TechnicalDetails ?? res.ErrorResourceKey ?? "Image conversion failed.");
            }

            case AutomationStepKind.CompressImage:
            {
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input image file not found.");

                var compReq = new LocalImageCompressRequest
                {
                    InputFilePath = currentInput,
                    OutputDirectory = stepStagingDir,
                    TargetFormat = cfg.TargetImageFormat,
                    Quality = Math.Clamp(cfg.ImageQuality, 10, 100),
                    TargetSizeKb = cfg.ImageTargetSizeKb,
                    StripMetadata = cfg.StripMetadata,
                    DuplicatePolicy = DuplicateFilePolicy.AutoRename
                };

                var res = await _imageService.CompressImageAsync(
                    compReq,
                    new Progress<(double Percent, string Status)>(p => progress.Report(p.Percent)),
                    ct).ConfigureAwait(false);

                return res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath)
                    ? new StepOutcome(true, OutputPath: res.OutputFilePath)
                    : new StepOutcome(false, ErrorResourceKey: res.ErrorResourceKey, ErrorMessage: res.TechnicalDetails ?? res.ErrorResourceKey ?? "Image compression failed.");
            }

            case AutomationStepKind.StripImageMetadata:
            {
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input image file not found.");

                var res = await _imageService.StripImageMetadataAsync(
                    currentInput,
                    outputDirectory: stepStagingDir,
                    overwriteOriginal: false,
                    duplicatePolicy: DuplicateFilePolicy.AutoRename,
                    cancellationToken: ct).ConfigureAwait(false);

                progress.Report(100);
                return res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath)
                    ? new StepOutcome(true, OutputPath: res.OutputFilePath)
                    : new StepOutcome(false, ErrorResourceKey: res.ErrorResourceKey, ErrorMessage: res.TechnicalDetails ?? res.ErrorResourceKey ?? "Metadata strip failed.");
            }

            case AutomationStepKind.GenerateSubtitlesWhisper:
            {
                if (_transcriptionService is null)
                    return new StepOutcome(false, ErrorResourceKey: "Automation_MissingOptionalComponent", ErrorMessage: "Transcription service is unavailable.");
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input media file not found.");

                var trReq = new TranscriptionRequest
                {
                    InputFilePath = currentInput,
                    OutputDirectory = stepStagingDir,
                    ModelSize = cfg.WhisperModel,
                    Language = string.IsNullOrWhiteSpace(cfg.WhisperLanguage) ? settings.DefaultWhisperLanguage : cfg.WhisperLanguage,
                    ExportSrt = cfg.WhisperExportSrt || (!cfg.WhisperExportVtt && !cfg.WhisperExportTxt),
                    ExportVtt = cfg.WhisperExportVtt,
                    ExportTxt = cfg.WhisperExportTxt,
                    EmbedSubtitlesInVideo = cfg.WhisperEmbedInVideo,
                    ExecutionPreference = settings.AiExecutionPreference,
                    DuplicatePolicy = DuplicateFilePolicy.AutoRename
                };

                var res = await _transcriptionService.TranscribeAsync(
                    trReq,
                    new Progress<(double Percent, string Status)>(p => progress.Report(p.Percent)),
                    ct).ConfigureAwait(false);

                if (!res.Success)
                {
                    return new StepOutcome(
                        false,
                        ErrorResourceKey: res.ErrorResourceKey ?? "Automation_MissingOptionalComponent",
                        ErrorMessage: res.TechnicalDetails ?? res.MissingComponentId ?? res.ErrorResourceKey ?? "Whisper transcription failed.");
                }

                var artifacts = new List<string>();
                if (!string.IsNullOrWhiteSpace(res.SrtFilePath) && File.Exists(res.SrtFilePath)) artifacts.Add(res.SrtFilePath);
                if (!string.IsNullOrWhiteSpace(res.VttFilePath) && File.Exists(res.VttFilePath)) artifacts.Add(res.VttFilePath);
                if (!string.IsNullOrWhiteSpace(res.TxtFilePath) && File.Exists(res.TxtFilePath)) artifacts.Add(res.TxtFilePath);

                var nextPrimary = !string.IsNullOrWhiteSpace(res.EmbeddedVideoPath) && File.Exists(res.EmbeddedVideoPath)
                    ? res.EmbeddedVideoPath
                    : currentInput;

                return new StepOutcome(true, OutputPath: nextPrimary, AddedArtifacts: artifacts);
            }

            case AutomationStepKind.RemoveBackground:
            {
                if (_bgRemovalService is null)
                    return new StepOutcome(false, ErrorResourceKey: "Automation_MissingOptionalComponent", ErrorMessage: "Background removal service is unavailable.");
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input image file not found.");

                var res = await _bgRemovalService.RemoveBackgroundAsync(
                    new BackgroundRemovalRequest
                    {
                        InputFilePath = currentInput,
                        OutputDirectory = stepStagingDir,
                        Model = cfg.BgRemovalModel,
                        OutputFormat = cfg.TargetImageFormat is ImageFormat.WebP ? ImageFormat.WebP : ImageFormat.Png,
                        Quality = Math.Clamp(cfg.ImageQuality, 10, 100),
                        ExecutionPreference = settings.AiExecutionPreference,
                        DuplicatePolicy = DuplicateFilePolicy.AutoRename
                    },
                    new Progress<(double Percent, string Status)>(p => progress.Report(p.Percent)),
                    ct).ConfigureAwait(false);

                return res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath)
                    ? new StepOutcome(true, OutputPath: res.OutputFilePath)
                    : new StepOutcome(false, ErrorResourceKey: res.ErrorResourceKey, ErrorMessage: res.TechnicalDetails ?? res.MissingComponentId ?? "Background removal failed.");
            }

            case AutomationStepKind.ExtractTextOcr:
            {
                if (_ocrService is null)
                    return new StepOutcome(false, ErrorResourceKey: "Automation_MissingOptionalComponent", ErrorMessage: "OCR service is unavailable.");
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input image file not found.");

                var langs = ParseOcrLanguages(cfg.OcrLanguages);
                var res = await _ocrService.ExtractTextAsync(
                    new OcrRequest { InputFilePath = currentInput, Languages = langs.Count > 0 ? langs : ["por", "eng"] },
                    new Progress<(double Percent, string Status)>(p => progress.Report(p.Percent)),
                    ct).ConfigureAwait(false);

                if (!res.Success)
                    return new StepOutcome(false, ErrorResourceKey: res.ErrorResourceKey, ErrorMessage: res.TechnicalDetails ?? res.MissingComponentId ?? "OCR failed.");

                var txtName = FilenameSanitizer.SanitizeSegment(Path.GetFileNameWithoutExtension(currentInput), "ocr", 120) + "_ocr.txt";
                var txtPath = Path.Combine(stepStagingDir, txtName);
                await File.WriteAllTextAsync(txtPath, res.ExtractedText ?? string.Empty, Encoding.UTF8, ct).ConfigureAwait(false);
                return new StepOutcome(true, OutputPath: currentInput, AddedArtifacts: [txtPath]);
            }

            case AutomationStepKind.UpscaleImage:
            {
                if (_upscaleService is null)
                    return new StepOutcome(false, ErrorResourceKey: "Automation_MissingOptionalComponent", ErrorMessage: "Upscale service is unavailable.");
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input image file not found.");

                var res = await _upscaleService.UpscaleAsync(
                    new ImageUpscaleRequest
                    {
                        InputFilePath = currentInput,
                        OutputDirectory = stepStagingDir,
                        Model = cfg.UpscaleModel,
                        Scale = cfg.UpscaleScale,
                        OutputFormat = ImageFormat.Png,
                        DuplicatePolicy = DuplicateFilePolicy.AutoRename
                    },
                    new Progress<(double Percent, string Status)>(p => progress.Report(p.Percent)),
                    ct).ConfigureAwait(false);

                return res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath)
                    ? new StepOutcome(true, OutputPath: res.OutputFilePath)
                    : new StepOutcome(false, ErrorResourceKey: res.ErrorResourceKey, ErrorMessage: res.TechnicalDetails ?? res.MissingComponentId ?? "Upscale failed.");
            }

            case AutomationStepKind.EnhanceAudio:
            {
                if (_audioEnhanceService is null)
                    return new StepOutcome(false, ErrorResourceKey: "Automation_MissingOptionalComponent", ErrorMessage: "Audio enhance service is unavailable.");
                if (!File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "Input audio file not found.");

                var res = await _audioEnhanceService.DenoiseAsync(
                    new AudioEnhanceRequest
                    {
                        InputFilePath = currentInput,
                        OutputDirectory = stepStagingDir,
                        OutputFormat = cfg.AudioFormat,
                        DuplicatePolicy = DuplicateFilePolicy.AutoRename
                    },
                    new Progress<(double Percent, string Status)>(p => progress.Report(p.Percent)),
                    ct).ConfigureAwait(false);

                return res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath)
                    ? new StepOutcome(true, OutputPath: res.OutputFilePath)
                    : new StepOutcome(false, ErrorResourceKey: res.ErrorResourceKey, ErrorMessage: res.TechnicalDetails ?? res.MissingComponentId ?? "Audio enhance failed.");
            }

            case AutomationStepKind.CompressToZip:
            {
                var filesToPack = new List<string>();
                if (!string.IsNullOrWhiteSpace(currentInput) && File.Exists(currentInput))
                    filesToPack.Add(currentInput);
                foreach (var art in accumulatedArtifacts)
                {
                    if (File.Exists(art) && !filesToPack.Contains(art, StringComparer.OrdinalIgnoreCase))
                        filesToPack.Add(art);
                }

                if (filesToPack.Count == 0)
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "No files available to compress into ZIP.");

                var baseZipName = !string.IsNullOrWhiteSpace(cfg.ZipArchiveName)
                    ? FilenameSanitizer.SanitizeSegment(cfg.ZipArchiveName, "bundle", 100)
                    : FilenameSanitizer.SanitizeSegment(Path.GetFileNameWithoutExtension(filesToPack[0]), "bundle", 100);
                var zipPath = Path.Combine(stepStagingDir, $"{baseZipName}.zip");
                var tempZipPath = zipPath + ".tmp";

                using (var archive = ZipFile.Open(tempZipPath, ZipArchiveMode.Create))
                {
                    var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var file in filesToPack)
                    {
                        ct.ThrowIfCancellationRequested();
                        var entryName = Path.GetFileName(file);
                        var candidate = entryName;
                        var n = 2;
                        while (!usedNames.Add(candidate))
                        {
                            candidate = $"{Path.GetFileNameWithoutExtension(entryName)} ({n++}){Path.GetExtension(entryName)}";
                        }
                        archive.CreateEntryFromFile(file, candidate, CompressionLevel.Optimal);
                    }
                }

                File.Move(tempZipPath, zipPath, overwrite: true);
                progress.Report(100);
                return new StepOutcome(true, OutputPath: zipPath);
            }

            case AutomationStepKind.SaveToFolder:
            {
                var destDir = targetOutputDirectory;
                if (!string.IsNullOrWhiteSpace(cfg.SubfolderTemplate))
                {
                    var sub = cfg.SubfolderTemplate
                        .Replace("{date}", DateTime.Now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase)
                        .Replace("{year}", DateTime.Now.ToString("yyyy"), StringComparison.OrdinalIgnoreCase)
                        .Replace("{month}", DateTime.Now.ToString("MM"), StringComparison.OrdinalIgnoreCase);
                    var safeSub = FilenameSanitizer.SanitizeSegment(sub, string.Empty, 80);
                    if (!string.IsNullOrWhiteSpace(safeSub))
                    {
                        var candidateDir = Path.GetFullPath(Path.Combine(destDir, safeSub));
                        if (FilenameSanitizer.IsSubPathOf(candidateDir, destDir))
                            destDir = candidateDir;
                    }
                }

                Directory.CreateDirectory(destDir);

                if (string.IsNullOrWhiteSpace(currentInput) || !File.Exists(currentInput))
                    return new StepOutcome(false, ErrorResourceKey: "Automation_InputFileMissing", ErrorMessage: "No file produced to save.");

                var finalPrimary = CopyFileSafelyToDestination(currentInput, destDir);
                _onGeneratedOutput?.Invoke(finalPrimary);

                var copiedArtifacts = new List<string>();
                foreach (var art in accumulatedArtifacts)
                {
                    if (File.Exists(art) && !string.Equals(art, currentInput, StringComparison.OrdinalIgnoreCase))
                    {
                        var copiedArt = CopyFileSafelyToDestination(art, destDir);
                        _onGeneratedOutput?.Invoke(copiedArt);
                        copiedArtifacts.Add(copiedArt);
                    }
                }

                progress.Report(100);
                return new StepOutcome(true, OutputPath: finalPrimary, AddedArtifacts: copiedArtifacts);
            }

            default:
                return new StepOutcome(false, ErrorMessage: $"Unsupported automation step kind: {def.Kind}");
        }
    }

    private async Task<DownloadJob> EnqueueAndAwaitDownloadAsync(
        DownloadRequest request,
        IProgress<double> progress,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? trackedJobId = null;

        void OnUpdated(object? _, DownloadJob j)
        {
            if (trackedJobId is null || !string.Equals(j.Id, trackedJobId, StringComparison.Ordinal))
                return;
            if (j.ProgressPercent >= 0)
                progress.Report(j.ProgressPercent);
            if (j.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled)
                tcs.TrySetResult(j);
        }

        void OnTerminal(object? _, DownloadJob j)
        {
            if (trackedJobId is null || !string.Equals(j.Id, trackedJobId, StringComparison.Ordinal))
                return;
            tcs.TrySetResult(j);
        }

        _downloadManager.JobUpdated += OnUpdated;
        _downloadManager.JobCompleted += OnTerminal;
        _downloadManager.JobFailed += OnTerminal;

        try
        {
            var job = await _downloadManager.EnqueueAsync(request, ct).ConfigureAwait(false);
            trackedJobId = job.Id;

            if (job.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled)
                return job;

            // Check snapshot in case a synchronous test stub already completed the job before trackedJobId was assigned
            var latest = _downloadManager.GetSnapshot().FirstOrDefault(j => j.Id == job.Id);
            if (latest is not null && latest.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled)
                return latest;

            using var reg = ct.Register(() =>
            {
                _ = _downloadManager.CancelAsync(job.Id);
                tcs.TrySetCanceled(ct);
            });

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _downloadManager.JobUpdated -= OnUpdated;
            _downloadManager.JobCompleted -= OnTerminal;
            _downloadManager.JobFailed -= OnTerminal;
        }
    }

    private async Task EnsureBuiltInPipelinesAsync(CancellationToken cancellationToken)
    {
        var existing = await _repo.GetPipelinesAsync(cancellationToken).ConfigureAwait(false);
        var existingIds = existing.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var builtIn in CreateBuiltInPipelines())
        {
            if (!existingIds.Contains(builtIn.Id))
            {
                await _repo.UpsertPipelineAsync(builtIn, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static IReadOnlyList<AutomationPipeline> CreateBuiltInPipelines()
    {
        var editPipe = new AutomationPipeline
        {
            Id = BuiltInDownloadForEditingId,
            Name = "Download para Edição",
            Description = "Baixa em até 4K (preservando FPS), converte para MP4 H.264/AAC CFR pronto para editores, gera legenda SRT (Whisper) e salva na pasta do projeto.",
            TriggerType = AutomationTriggerType.Manual,
            IsEnabled = true,
            IsBuiltIn = true
        };
        var s1 = new AutomationStepDefinition { Order = 0, Kind = AutomationStepKind.DownloadUrl, Name = "Baixar vídeo (até 4K)" };
        s1.SetConfig(new AutomationStepConfig { DownloadMode = DownloadMode.Video, VideoQuality = VideoQualityPreset.Uhd4K, VideoContainer = VideoContainer.Mp4 });
        var s2 = new AutomationStepDefinition { Order = 1, Kind = AutomationStepKind.ConvertVideo, Name = "Converter MP4 H.264/AAC (CFR)" };
        s2.SetConfig(new AutomationStepConfig { ConversionPreset = LocalConversionPreset.PrepareForEditorsHdrToSdrCfr });
        var s3 = new AutomationStepDefinition { Order = 2, Kind = AutomationStepKind.GenerateSubtitlesWhisper, Name = "Gerar legenda SRT (Whisper)" };
        s3.SetConfig(new AutomationStepConfig { WhisperModel = WhisperModelSize.Base, WhisperExportSrt = true });
        var s4 = new AutomationStepDefinition { Order = 3, Kind = AutomationStepKind.SaveToFolder, Name = "Salvar na pasta do projeto" };
        s4.SetConfig(new AutomationStepConfig { SubfolderTemplate = "Edit_{date}" });
        editPipe.SetSteps([s1, s2, s3, s4]);

        var podcastPipe = new AutomationPipeline
        {
            Id = BuiltInPodcastAudioId,
            Name = "Áudio Pronto para Podcast",
            Description = "Baixa apenas o áudio, normaliza volume para -16 LUFS e salva pronto para publicação.",
            TriggerType = AutomationTriggerType.Manual,
            IsEnabled = true,
            IsBuiltIn = true
        };
        var p1 = new AutomationStepDefinition { Order = 0, Kind = AutomationStepKind.DownloadUrl, Name = "Extrair áudio (MP3 320 kbps)" };
        p1.SetConfig(new AutomationStepConfig { DownloadMode = DownloadMode.AudioOnly, AudioFormat = AudioFormat.Mp3, AudioBitrate = AudioBitrate.Kbps320 });
        var p2 = new AutomationStepDefinition { Order = 1, Kind = AutomationStepKind.NormalizeAudioLufs, Name = "Normalizar áudio (-16 LUFS)" };
        p2.SetConfig(new AutomationStepConfig { AudioFormat = AudioFormat.Mp3, AudioBitrate = AudioBitrate.Kbps320, LoudnessTargetLufs = -16.0 });
        var p3 = new AutomationStepDefinition { Order = 2, Kind = AutomationStepKind.SaveToFolder, Name = "Salvar na pasta de destino" };
        podcastPipe.SetSteps([p1, p2, p3]);

        var webImgPipe = new AutomationPipeline
        {
            Id = BuiltInOptimizeImagesWebId,
            Name = "Otimizar Imagens para Web",
            Description = "Converte imagens locais para WebP (qualidade 85%), remove metadados EXIF e salva sem alterar os originais.",
            TriggerType = AutomationTriggerType.WatchFolder,
            IsEnabled = true,
            IsBuiltIn = true
        };
        var i1 = new AutomationStepDefinition { Order = 0, Kind = AutomationStepKind.LocalFile, Name = "Receber imagem local" };
        var i2 = new AutomationStepDefinition { Order = 1, Kind = AutomationStepKind.ConvertImage, Name = "Converter WebP Q85 + Limpar EXIF" };
        i2.SetConfig(new AutomationStepConfig { TargetImageFormat = ImageFormat.WebP, ImageQuality = 85, StripMetadata = true });
        var i3 = new AutomationStepDefinition { Order = 2, Kind = AutomationStepKind.SaveToFolder, Name = "Salvar otimizada" };
        webImgPipe.SetSteps([i1, i2, i3]);

        var zipPipe = new AutomationPipeline
        {
            Id = BuiltInDownloadZipId,
            Name = "Download + Compactar ZIP",
            Description = "Baixa em MP4 compatível, empacota o resultado em arquivo .zip e salva na pasta escolhida.",
            TriggerType = AutomationTriggerType.Manual,
            IsEnabled = true,
            IsBuiltIn = true
        };
        var z1 = new AutomationStepDefinition { Order = 0, Kind = AutomationStepKind.DownloadUrl, Name = "Baixar MP4 rápido" };
        z1.SetConfig(new AutomationStepConfig { DownloadMode = DownloadMode.QuickMp4 });
        var z2 = new AutomationStepDefinition { Order = 1, Kind = AutomationStepKind.CompressToZip, Name = "Compactar em .zip" };
        var z3 = new AutomationStepDefinition { Order = 2, Kind = AutomationStepKind.SaveToFolder, Name = "Salvar pacote ZIP" };
        zipPipe.SetSteps([z1, z2, z3]);

        return [editPipe, podcastPipe, webImgPipe, zipPipe];
    }

    private string ResolveEffectiveOutputDir(AutomationPipeline pipeline, string? outputDirectoryOverride)
    {
        if (!string.IsNullOrWhiteSpace(outputDirectoryOverride))
            return Path.GetFullPath(outputDirectoryOverride.Trim());
        if (!string.IsNullOrWhiteSpace(pipeline.OutputDirectory))
            return Path.GetFullPath(pipeline.OutputDirectory.Trim());
        return Path.Combine(_settingsService.Current.OutputDirectory, "Automations");
    }

    private static string CopyFileSafelyToDestination(string sourcePath, string destDir)
    {
        Directory.CreateDirectory(destDir);
        var fileName = Path.GetFileName(sourcePath);
        var ext = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var destPath = Path.Combine(destDir, fileName);

        // Never overwrite originals or existing destination files (AutoRename)
        var counter = 2;
        while (File.Exists(destPath) || string.Equals(Path.GetFullPath(destPath), Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase))
        {
            destPath = Path.Combine(destDir, $"{stem} ({counter++}){ext}");
        }

        var tmpPath = destPath + $".{Guid.NewGuid():N}.tmp";
        File.Copy(sourcePath, tmpPath, overwrite: true);
        File.Move(tmpPath, destPath, overwrite: false);
        return destPath;
    }

    private static bool IsInsideDirectory(string filePath, string directory)
    {
        try
        {
            return FilenameSanitizer.IsSubPathOf(filePath, directory);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAiStep(AutomationStepKind kind) => kind is
        AutomationStepKind.GenerateSubtitlesWhisper or
        AutomationStepKind.RemoveBackground or
        AutomationStepKind.ExtractTextOcr or
        AutomationStepKind.UpscaleImage or
        AutomationStepKind.EnhanceAudio;

    private static IReadOnlyList<string> ParseOcrLanguages(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return ["por", "eng"];
        return raw.Split(['+', ',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void CleanupStagingDirectory(string? stagingDir)
    {
        if (string.IsNullOrWhiteSpace(stagingDir))
            return;
        try
        {
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private async Task PersistAndNotifyAsync(AutomationRun run, bool isCompleted = false, bool isFailed = false)
    {
        var snap = run.CloneSnapshot();
        await _repo.UpsertRunAsync(snap, CancellationToken.None).ConfigureAwait(false);
        RunUpdated?.Invoke(this, snap);
        if (isCompleted)
            RunCompleted?.Invoke(this, snap);
        else if (isFailed)
            RunFailed?.Invoke(this, snap);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var kv in _activeRunCts)
        {
            try { kv.Value.Cancel(); kv.Value.Dispose(); } catch { }
        }
        _activeRunCts.Clear();
    }
}
