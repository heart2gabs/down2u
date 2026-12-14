using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed record SpeedLimitOption(int Kbps, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class DownloadItemViewModel : ObservableObject, IDraggableFileItem
{
    private readonly IDownloadManager _manager;
    private readonly IDependencyManager _dependencyManager;
    private readonly ShellService _shell;
    private readonly Action<string>? _onSendToConverter;
    private readonly Action<string>? _onInspectMedia;
    private readonly Action<string>? _onPreviewInViewer;
    private readonly Action<string, bool>? _onNotice;
    private string? _errorResourceKey;

    public string Id { get; }
    public string Url { get; }

    [ObservableProperty] private string _fileName = string.Empty;
    [ObservableProperty] private string _platformName = string.Empty;
    [ObservableProperty] private string _qualityLabel = string.Empty;
    [ObservableProperty] private string _formatLabel = string.Empty;
    [ObservableProperty] private string _codecLabel = string.Empty;
    [ObservableProperty] private string? _thumbnailPath;
    [ObservableProperty] private string? _outputFilePath;
    [ObservableProperty] private DownloadStatus _status;
    [ObservableProperty] private int _priority;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _percentageText = "0%";
    [ObservableProperty] private string _speedText = "—";
    [ObservableProperty] private string _etaText = "—";
    [ObservableProperty] private string _sizeText = "—";
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private DownloadErrorKind _errorKind = DownloadErrorKind.None;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _errorTechnicalDetails;
    [ObservableProperty] private bool _showTechnicalDetails;
    [ObservableProperty] private bool _isTransitioning;
    [ObservableProperty] private bool _isRecoveringYtDlp;
    [ObservableProperty] private string _recoveryStatusText = string.Empty;

    public bool CanPause => !IsTransitioning && Status is DownloadStatus.Downloading or DownloadStatus.Queued or DownloadStatus.Analyzing;
    public bool CanResume => !IsTransitioning && Status is DownloadStatus.Paused;
    public bool CanCancel => !IsTransitioning && Status is DownloadStatus.Queued or DownloadStatus.Analyzing or DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Converting or DownloadStatus.Paused;
    public bool CanRemove => !IsTransitioning && Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled;
    public bool CanRetry => !IsTransitioning && Status is DownloadStatus.Failed or DownloadStatus.Cancelled;
    public bool CanMoveToTop => !IsTransitioning && Status == DownloadStatus.Queued;
    public bool CanRecoverYtDlp => !IsTransitioning && !IsRecoveringYtDlp && Status == DownloadStatus.Failed && ErrorKind == DownloadErrorKind.OutdatedDependencies;
    public bool CanOpenFile => Status == DownloadStatus.Completed && !string.IsNullOrWhiteSpace(OutputFilePath) && File.Exists(OutputFilePath);
    public bool CanSendToConverter => CanOpenFile && LocalMediaConverterService.IsSupportedMediaFile(OutputFilePath);
    public bool CanDragOut => CanOpenFile;
    public string? DraggableFilePath => CanOpenFile ? OutputFilePath : null;
    public bool IsIndeterminate => Status is DownloadStatus.Analyzing or DownloadStatus.Merging or DownloadStatus.Converting ||
                                   (Status == DownloadStatus.Downloading && ProgressPercent < 0);
    public bool HasError => Status == DownloadStatus.Failed && !string.IsNullOrWhiteSpace(ErrorMessage);

    public DownloadItemViewModel(
        DownloadJob job,
        IDownloadManager manager,
        IDependencyManager dependencyManager,
        ShellService shell,
        Action<string>? onSendToConverter = null,
        Action<string>? onInspectMedia = null,
        Action<string>? onPreviewInViewer = null,
        Action<string, bool>? onNotice = null)
    {
        Id = job.Id;
        Url = job.Url;
        _manager = manager;
        _dependencyManager = dependencyManager;
        _shell = shell;
        _onSendToConverter = onSendToConverter;
        _onInspectMedia = onInspectMedia;
        _onPreviewInViewer = onPreviewInViewer;
        _onNotice = onNotice;
        UpdateFromModel(job);
    }

    public void UpdateFromModel(DownloadJob job)
    {
        FileName = string.IsNullOrWhiteSpace(job.FileName) ? job.Title : job.FileName;
        PlatformName = job.PlatformName;
        QualityLabel = job.QualityLabel;
        FormatLabel = job.FormatLabel;
        CodecLabel = job.CodecLabel;
        ThumbnailPath = job.LocalThumbnailPath;
        OutputFilePath = job.OutputFilePath;
        Status = job.Status;
        Priority = job.Priority;
        ErrorKind = job.ErrorKind;
        IsTransitioning = false;
        ProgressPercent = job.ProgressPercent;
        PercentageText = job.ProgressPercent < 0 ? "—" : $"{job.ProgressPercent:F0}%";
        SpeedText = job.SpeedBytesPerSecond > 0 ? ByteFormatter.FormatSpeed(job.SpeedBytesPerSecond) : "—";
        EtaText = job.EtaSeconds.HasValue && job.Status == DownloadStatus.Downloading
            ? ByteFormatter.FormatEta(job.EtaSeconds)
            : "—";

        SizeText = job.TotalBytes is > 0
            ? $"{ByteFormatter.FormatBytes(job.DownloadedBytes)} / {ByteFormatter.FormatBytes(job.TotalBytes)}"
            : job.DownloadedBytes > 0 ? ByteFormatter.FormatBytes(job.DownloadedBytes) : "—";

        _errorResourceKey = job.ErrorMessage;
        RefreshLocalizedStatus(job.ErrorMessage);
        ErrorTechnicalDetails = job.ErrorTechnicalDetails;

        NotifyCapabilitiesChanged();
    }

    private void NotifyCapabilitiesChanged()
    {
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanMoveToTop));
        OnPropertyChanged(nameof(CanRecoverYtDlp));
        OnPropertyChanged(nameof(CanOpenFile));
        OnPropertyChanged(nameof(CanSendToConverter));
        OnPropertyChanged(nameof(CanDragOut));
        OnPropertyChanged(nameof(IsIndeterminate));
        OnPropertyChanged(nameof(HasError));
    }

    partial void OnIsTransitioningChanged(bool value) => NotifyCapabilitiesChanged();
    partial void OnIsRecoveringYtDlpChanged(bool value) => OnPropertyChanged(nameof(CanRecoverYtDlp));

    public void RefreshLocalizedStatus(string? errorKey = null)
    {
        var loc = LocalizationService.Instance;
        StatusText = loc[$"Status_{Status}"];
        var effectiveKey = errorKey ?? _errorResourceKey;
        if (Status == DownloadStatus.Failed && !string.IsNullOrWhiteSpace(effectiveKey))
        {
            ErrorMessage = loc[effectiveKey];
        }
        else if (Status != DownloadStatus.Failed)
        {
            _errorResourceKey = null;
            ErrorMessage = null;
            RecoveryStatusText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task PauseAsync()
    {
        if (!CanPause) return;
        IsTransitioning = true;
        StatusText = LocalizationService.Instance["Action_Pausing"];
        await _manager.PauseAsync(Id);
        _ = EnsureTransitionResolvedAsync();
    }

    [RelayCommand]
    private async Task ResumeAsync()
    {
        if (!CanResume) return;
        IsTransitioning = true;
        await _manager.ResumeAsync(Id);
        _ = EnsureTransitionResolvedAsync();
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (!CanCancel) return;
        IsTransitioning = true;
        StatusText = LocalizationService.Instance["Action_Cancelling"];
        await _manager.CancelAsync(Id);
        _ = EnsureTransitionResolvedAsync();
    }

    private async Task EnsureTransitionResolvedAsync()
    {
        // Safety guard: never allow IsTransitioning to lock row buttons permanently if state changed concurrently (P1-13)
        await Task.Delay(1500);
        if (!IsTransitioning)
            return;

        var latest = _manager.GetSnapshot().FirstOrDefault(j => j.Id == Id);
        if (latest is not null)
        {
            UpdateFromModel(latest);
        }
        else
        {
            IsTransitioning = false;
            RefreshLocalizedStatus();
        }
    }

    [RelayCommand] private Task RetryAsync() => _manager.RetryAsync(Id);
    [RelayCommand] private Task MoveToTopAsync() => CanMoveToTop ? _manager.MoveToTopAsync(Id) : Task.CompletedTask;

    [RelayCommand]
    private async Task UpdateYtDlpAndRetryAsync()
    {
        if (!CanRecoverYtDlp)
            return;

        var loc = LocalizationService.Instance;
        IsRecoveringYtDlp = true;
        RecoveryStatusText = loc["Recovery_UpdatingYtDlp"];

        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            var pct = Math.Clamp((int)Math.Round(p.Percent), 0, 100);
            RecoveryStatusText = loc.Format("Deps_DownloadingYtDlp", pct);
        });

        try
        {
            var ok = await _dependencyManager.EnsureYtDlpAsync(progress, forceUpdate: true);
            if (ok)
            {
                RecoveryStatusText = string.Empty;
                await _manager.RetryAsync(Id);
            }
            else
            {
                RecoveryStatusText = loc["Settings_YtDlpUpdatedFail"];
            }
        }
        catch
        {
            RecoveryStatusText = loc["Settings_YtDlpUpdatedFail"];
        }
        finally
        {
            IsRecoveringYtDlp = false;
        }
    }

    [RelayCommand] private void OpenFile() => _shell.OpenFile(OutputFilePath);
    [RelayCommand] private void OpenFolder() => _shell.OpenInExplorer(OutputFilePath);
    [RelayCommand] private void CopyLink() => _shell.CopyTextSafely(Url);
    [RelayCommand]
    private void CopyFile()
    {
        if (!CanOpenFile || string.IsNullOrWhiteSpace(OutputFilePath))
            return;
        if (_shell.CopyFileToClipboard(OutputFilePath) > 0)
            _onNotice?.Invoke(LocalizationService.Instance["Notice_FileCopied"], false);
    }
    [RelayCommand]
    private void SendToConverter()
    {
        if (CanSendToConverter && !string.IsNullOrWhiteSpace(OutputFilePath))
            _onSendToConverter?.Invoke(OutputFilePath);
    }
    [RelayCommand]
    private void InspectMedia()
    {
        if (CanOpenFile && !string.IsNullOrWhiteSpace(OutputFilePath))
            _onInspectMedia?.Invoke(OutputFilePath);
    }
    [RelayCommand]
    private void ViewInViewer()
    {
        if (CanOpenFile && !string.IsNullOrWhiteSpace(OutputFilePath))
            _onPreviewInViewer?.Invoke(OutputFilePath);
    }
    [RelayCommand] private Task RemoveAsync() => _manager.RemoveAsync(Id);
    [RelayCommand] private void ToggleTechnicalDetails() => ShowTechnicalDetails = !ShowTechnicalDetails;
    [RelayCommand] private void CloseTechnicalDetails() => ShowTechnicalDetails = false;
}

public sealed partial class DownloadsViewModel : ObservableObject
{
    private readonly IDownloadManager _manager;
    private readonly IDependencyManager _dependencyManager;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private readonly IAutomationEngine? _automationEngine;
    private readonly Dictionary<string, DownloadItemViewModel> _index = new();
    private bool _sawActiveSincePostActionArmed;
    private bool _completedAnyInCurrentRun;
    private string? _lastCompletedOutputPath;
    private bool _suppressSpeedLimitSave;

    public event EventHandler<(PostQueueAction Action, string? LastOutputPath)>? PostQueueActionTriggered;
    public event EventHandler<string>? SendToConverterRequested;
    public event EventHandler<string>? InspectMediaRequested;
    public event EventHandler<(IReadOnlyList<string> Paths, int StartIndex)>? OpenMediaViewerRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<DownloadItemViewModel> AllItems { get; } = [];
    public ObservableCollection<DownloadItemViewModel> FilteredItems { get; } = [];
    public ObservableCollection<AutomationRunItemViewModel> AutomationRuns { get; } = [];
    public ObservableCollection<SpeedLimitOption> SpeedLimitOptions { get; } = [];
    public IReadOnlyList<PostQueueAction> PostQueueActions { get; } = Enum.GetValues<PostQueueAction>();

    [ObservableProperty] private int _activeAutomationCount;
    public bool HasAutomationRuns => AutomationRuns.Count > 0;

    [ObservableProperty] private SpeedLimitOption? _selectedSpeedLimit;
    [ObservableProperty] private PostQueueAction _selectedPostQueueAction = PostQueueAction.None;
    [ObservableProperty] private string _activeFilter = "all";
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _activeCount;
    [ObservableProperty] private int _completedCount;
    [ObservableProperty] private int _pausedCount;
    [ObservableProperty] private int _failedCount;
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private bool _hasPausableItems;
    [ObservableProperty] private bool _hasResumableItems;
    [ObservableProperty] private bool _hasClearableItems;
    [ObservableProperty] private bool _hasFailedItems;

    [ObservableProperty] private TaskbarItemProgressState _taskbarProgressState = TaskbarItemProgressState.None;
    [ObservableProperty] private double _taskbarProgressValue;

    public DownloadsViewModel(
        IDownloadManager manager,
        IDependencyManager dependencyManager,
        ISettingsService settingsService,
        ShellService shell,
        IAutomationEngine? automationEngine = null)
    {
        _manager = manager;
        _dependencyManager = dependencyManager;
        _settingsService = settingsService;
        _shell = shell;
        _automationEngine = automationEngine;

        RebuildSpeedLimitOptions(settingsService.Current.SpeedLimitKbps);

        _settingsService.SettingsChanged += (_, s) => RunOnUi(() => RebuildSpeedLimitOptions(s.SpeedLimitKbps));
        _manager.JobAdded += (_, job) => RunOnUi(() => UpsertItem(job));
        _manager.JobUpdated += (_, job) => RunOnUi(() => UpsertItem(job));
        _manager.JobRemoved += (_, job) => RunOnUi(() => RemoveItem(job.Id));
        _manager.JobCompleted += (_, job) => RunOnUi(() =>
        {
            _completedAnyInCurrentRun = true;
            _lastCompletedOutputPath = job.OutputFilePath;
            CheckPostQueueCompletion();
        });
        if (_automationEngine is not null)
        {
            _automationEngine.RunAdded += (_, run) => RunOnUi(() => UpsertAutomationRun(run));
            _automationEngine.RunUpdated += (_, run) => RunOnUi(() => UpsertAutomationRun(run));
            _automationEngine.RunCompleted += (_, run) => RunOnUi(() => UpsertAutomationRun(run));
            _automationEngine.RunFailed += (_, run) => RunOnUi(() => UpsertAutomationRun(run));
        }
        LocalizationService.Instance.LanguageChanged += (_, _) => RunOnUi(() =>
        {
            foreach (var item in AllItems)
                item.RefreshLocalizedStatus();
            LoadAutomationRunsSnapshot();
            RebuildSpeedLimitOptions(_settingsService.Current.SpeedLimitKbps);
            OnPropertyChanged(nameof(PostQueueActions));
        });
    }

    private void RebuildSpeedLimitOptions(int currentKbps)
    {
        _suppressSpeedLimitSave = true;
        try
        {
            var loc = LocalizationService.Instance;
            SpeedLimitOptions.Clear();
            SpeedLimitOptions.Add(new(0, loc["Downloads_SpeedUnlimited"]));
            SpeedLimitOptions.Add(new(1024, "1 MB/s"));
            SpeedLimitOptions.Add(new(2048, "2 MB/s"));
            SpeedLimitOptions.Add(new(5120, "5 MB/s"));
            SpeedLimitOptions.Add(new(10240, "10 MB/s"));

            var match = SpeedLimitOptions.FirstOrDefault(o => o.Kbps == currentKbps);
            if (match is null && currentKbps > 0)
            {
                var customLabel = currentKbps >= 1024
                    ? $"{currentKbps / 1024.0:0.#} MB/s"
                    : $"{currentKbps} KB/s";
                match = new SpeedLimitOption(currentKbps, customLabel);
                SpeedLimitOptions.Add(match);
            }

            SelectedSpeedLimit = match ?? SpeedLimitOptions[0];
        }
        finally
        {
            _suppressSpeedLimitSave = false;
        }
    }

    partial void OnSelectedSpeedLimitChanged(SpeedLimitOption? value)
    {
        if (_suppressSpeedLimitSave || value is null)
            return;

        var s = _settingsService.Current;
        if (s.SpeedLimitKbps == value.Kbps)
            return;

        s.SpeedLimitKbps = value.Kbps;
        _manager.ApplySettings(s);
        _ = _settingsService.SaveAsync(s);
    }

    public void LoadInitialSnapshot()
    {
        RunOnUi(() =>
        {
            AllItems.Clear();
            _index.Clear();
            foreach (var job in _manager.GetSnapshot())
            {
                var vm = CreateItemVm(job);
                _index[job.Id] = vm;
                AllItems.Add(vm);
            }
            RebuildFilterAndMetrics();
        });
        LoadAutomationRunsSnapshot();
    }

    public void LoadAutomationRunsSnapshot()
    {
        if (_automationEngine is null) return;
        var snap = _automationEngine.GetRunsSnapshot().Take(6).ToList();
        RunOnUi(() =>
        {
            AutomationRuns.Clear();
            foreach (var r in snap)
                AutomationRuns.Add(new AutomationRunItemViewModel(r));
            RefreshAutomationQueueMetrics();
        });
    }

    private void UpsertAutomationRun(AutomationRun run)
    {
        var existing = AutomationRuns.FirstOrDefault(r => r.Id == run.Id);
        if (existing is not null)
        {
            existing.UpdateFromModel(run);
        }
        else
        {
            AutomationRuns.Insert(0, new AutomationRunItemViewModel(run));
            while (AutomationRuns.Count > 6)
                AutomationRuns.RemoveAt(AutomationRuns.Count - 1);
        }
        RefreshAutomationQueueMetrics();
    }

    private void RefreshAutomationQueueMetrics()
    {
        ActiveAutomationCount = AutomationRuns.Count(r => r.IsRunning);
        OnPropertyChanged(nameof(HasAutomationRuns));
        IsEmpty = FilteredItems.Count == 0 && AutomationRuns.Count == 0;
    }

    [RelayCommand]
    private async Task RetryAutomationStepAsync(AutomationRunItemViewModel? run)
    {
        if (_automationEngine is null || run is null) return;
        await _automationEngine.RetryFailedStepAsync(run.Id);
    }

    [RelayCommand]
    private async Task CancelAutomationRunAsync(AutomationRunItemViewModel? run)
    {
        if (_automationEngine is null || run is null) return;
        await _automationEngine.CancelRunAsync(run.Id);
    }

    [RelayCommand]
    private void OpenAutomationOutput(AutomationRunItemViewModel? run)
    {
        if (run is null || string.IsNullOrWhiteSpace(run.FinalOutputPath)) return;
        _shell.OpenInExplorer(run.FinalOutputPath);
    }

    private DownloadItemViewModel CreateItemVm(DownloadJob job) =>
        new(
            job,
            _manager,
            _dependencyManager,
            _shell,
            onSendToConverter: path => SendToConverterRequested?.Invoke(this, path),
            onInspectMedia: path => InspectMediaRequested?.Invoke(this, path),
            onPreviewInViewer: path =>
            {
                var paths = FilteredItems
                    .Where(i => i.CanOpenFile && !string.IsNullOrWhiteSpace(i.OutputFilePath))
                    .Select(i => i.OutputFilePath!)
                    .ToList();
                var idx = paths.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) { paths = [path]; idx = 0; }
                OpenMediaViewerRequested?.Invoke(this, (paths, idx));
            },
            onNotice: (msg, err) => TransientNoticeRequested?.Invoke(this, (msg, err)));

    partial void OnActiveFilterChanged(string value) => RebuildFilterAndMetrics();
    partial void OnSearchQueryChanged(string value) => RebuildFilterAndMetrics();

    partial void OnSelectedPostQueueActionChanged(PostQueueAction value)
    {
        if (value == PostQueueAction.None)
        {
            _sawActiveSincePostActionArmed = false;
            _completedAnyInCurrentRun = false;
        }
        else
        {
            _sawActiveSincePostActionArmed = ActiveCount > 0;
            _completedAnyInCurrentRun = false;
        }
    }

    private void CheckPostQueueCompletion()
    {
        if (SelectedPostQueueAction == PostQueueAction.None)
            return;

        if (ActiveCount > 0 || PausedCount > 0)
        {
            if (ActiveCount > 0)
                _sawActiveSincePostActionArmed = true;
            return;
        }

        if (_sawActiveSincePostActionArmed && _completedAnyInCurrentRun)
        {
            var action = SelectedPostQueueAction;
            var lastPath = _lastCompletedOutputPath;
            SelectedPostQueueAction = PostQueueAction.None;
            _sawActiveSincePostActionArmed = false;
            _completedAnyInCurrentRun = false;
            PostQueueActionTriggered?.Invoke(this, (action, lastPath));
        }
    }

    [RelayCommand] private void SetFilter(string filter) => ActiveFilter = filter;
    [RelayCommand] private Task PauseAllAsync() => _manager.PauseAllAsync();
    [RelayCommand] private Task ResumeAllAsync() => _manager.ResumeAllAsync();
    [RelayCommand] private Task RetryAllFailedAsync() => _manager.RetryAllFailedAsync();
    [RelayCommand] private Task ClearCompletedAsync() => _manager.ClearCompletedAsync();
    [RelayCommand] private void OpenDownloadsFolder() => _shell.OpenDirectory(_settingsService.Current.OutputDirectory);

    private void UpsertItem(DownloadJob job)
    {
        if (_index.TryGetValue(job.Id, out var existing))
        {
            var statusChanged = existing.Status != job.Status;
            var priorityChanged = existing.Priority != job.Priority;
            existing.UpdateFromModel(job);
            if (!statusChanged && !priorityChanged)
            {
                // Fast path for high-frequency progress ticks: update taskbar without O(N) filter rebuild (P2-11)
                UpdateTaskbarProgress();
                return;
            }

            if (priorityChanged && job.Status == DownloadStatus.Queued)
            {
                // Reflect MoveToTop visually in the list right away
                var currentIdx = AllItems.IndexOf(existing);
                if (currentIdx > 0)
                    AllItems.Move(currentIdx, 0);
            }
        }
        else
        {
            var vm = CreateItemVm(job);
            _index[job.Id] = vm;
            AllItems.Insert(0, vm);
        }

        RebuildFilterAndMetrics();
    }

    private void RemoveItem(string id)
    {
        if (_index.Remove(id, out var vm))
        {
            AllItems.Remove(vm);
            RebuildFilterAndMetrics();
        }
    }

    private void RebuildFilterAndMetrics()
    {
        int activeCount = 0, completedCount = 0, pausedCount = 0, failedCount = 0;
        bool hasPausable = false, hasClearable = false;
        var query = SearchQuery.Trim();
        var matching = new List<DownloadItemViewModel>(AllItems.Count);
        var matchingSet = new HashSet<DownloadItemViewModel>();

        foreach (var item in AllItems)
        {
            var st = item.Status;
            if (st is DownloadStatus.Queued or DownloadStatus.Analyzing or DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Converting)
                activeCount++;
            else if (st == DownloadStatus.Completed)
                completedCount++;
            else if (st == DownloadStatus.Paused)
                pausedCount++;
            else if (st == DownloadStatus.Failed)
                failedCount++;

            if (item.CanPause) hasPausable = true;
            if (st is DownloadStatus.Completed or DownloadStatus.Cancelled) hasClearable = true;

            var matchesFilter = ActiveFilter switch
            {
                "active" => st is DownloadStatus.Queued or DownloadStatus.Analyzing or DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Converting,
                "completed" => st == DownloadStatus.Completed,
                "paused" => st == DownloadStatus.Paused,
                "failed" => st == DownloadStatus.Failed,
                _ => true
            };

            if (matchesFilter &&
                (string.IsNullOrEmpty(query) ||
                 item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 item.PlatformName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 item.Url.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                matching.Add(item);
                matchingSet.Add(item);
            }
        }

        TotalCount = AllItems.Count;
        ActiveCount = activeCount;
        CompletedCount = completedCount;
        PausedCount = pausedCount;
        FailedCount = failedCount;
        HasPausableItems = hasPausable;
        HasResumableItems = pausedCount > 0;
        HasClearableItems = hasClearable;
        HasFailedItems = failedCount > 0;

        // Sync FilteredItems cleanly in O(N) without jarring scroll jumps
        for (var i = FilteredItems.Count - 1; i >= 0; i--)
        {
            if (!matchingSet.Contains(FilteredItems[i]))
                FilteredItems.RemoveAt(i);
        }

        for (var i = 0; i < matching.Count; i++)
        {
            var item = matching[i];
            var currentIdx = FilteredItems.IndexOf(item);
            if (currentIdx < 0)
                FilteredItems.Insert(i, item);
            else if (currentIdx != i)
                FilteredItems.Move(currentIdx, i);
        }

        IsEmpty = FilteredItems.Count == 0 && AutomationRuns.Count == 0;
        if (ActiveCount > 0 && SelectedPostQueueAction != PostQueueAction.None)
            _sawActiveSincePostActionArmed = true;
        UpdateTaskbarProgress();
        CheckPostQueueCompletion();
    }

    private void UpdateTaskbarProgress()
    {
        var active = AllItems.Where(i => i.Status is DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Converting or DownloadStatus.Analyzing).ToList();
        if (active.Count > 0)
        {
            var determinate = active.Where(i => !i.IsIndeterminate && i.ProgressPercent >= 0).ToList();
            if (determinate.Count == 0)
            {
                TaskbarProgressState = TaskbarItemProgressState.Indeterminate;
                TaskbarProgressValue = 0;
            }
            else
            {
                TaskbarProgressState = TaskbarItemProgressState.Normal;
                TaskbarProgressValue = Math.Clamp(determinate.Average(i => i.ProgressPercent) / 100.0, 0.01, 1.0);
            }
            return;
        }

        if (PausedCount > 0)
        {
            TaskbarProgressState = TaskbarItemProgressState.Paused;
            var pausedAvg = AllItems.Where(i => i.Status == DownloadStatus.Paused).Average(i => Math.Max(0, i.ProgressPercent)) / 100.0;
            TaskbarProgressValue = Math.Clamp(pausedAvg, 0.05, 1.0);
            return;
        }

        if (FailedCount > 0 && TotalCount > 0 && CompletedCount == 0)
        {
            TaskbarProgressState = TaskbarItemProgressState.Error;
            TaskbarProgressValue = 1.0;
            return;
        }

        TaskbarProgressState = TaskbarItemProgressState.None;
        TaskbarProgressValue = 0;
    }

    private static void RunOnUi(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess())
            action();
        else
            disp.BeginInvoke(action);
    }
}
