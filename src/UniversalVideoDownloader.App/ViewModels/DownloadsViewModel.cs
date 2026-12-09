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

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class DownloadItemViewModel : ObservableObject
{
    private readonly IDownloadManager _manager;
    private readonly ShellService _shell;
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
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _percentageText = "0%";
    [ObservableProperty] private string _speedText = "—";
    [ObservableProperty] private string _etaText = "—";
    [ObservableProperty] private string _sizeText = "—";
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _errorTechnicalDetails;
    [ObservableProperty] private bool _showTechnicalDetails;
    [ObservableProperty] private bool _isTransitioning;

    public bool CanPause => !IsTransitioning && Status is DownloadStatus.Downloading or DownloadStatus.Queued or DownloadStatus.Analyzing;
    public bool CanResume => !IsTransitioning && Status is DownloadStatus.Paused;
    public bool CanCancel => !IsTransitioning && Status is DownloadStatus.Queued or DownloadStatus.Analyzing or DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Converting or DownloadStatus.Paused;
    public bool CanRemove => !IsTransitioning && Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled;
    public bool CanRetry => !IsTransitioning && Status is DownloadStatus.Failed or DownloadStatus.Cancelled;
    public bool CanOpenFile => Status == DownloadStatus.Completed && !string.IsNullOrWhiteSpace(OutputFilePath) && File.Exists(OutputFilePath);
    public bool CanDragOut => CanOpenFile;
    public bool IsIndeterminate => Status is DownloadStatus.Analyzing or DownloadStatus.Merging or DownloadStatus.Converting ||
                                   (Status == DownloadStatus.Downloading && ProgressPercent < 0);
    public bool HasError => Status == DownloadStatus.Failed && !string.IsNullOrWhiteSpace(ErrorMessage);

    public DownloadItemViewModel(DownloadJob job, IDownloadManager manager, ShellService shell)
    {
        Id = job.Id;
        Url = job.Url;
        _manager = manager;
        _shell = shell;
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

        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanOpenFile));
        OnPropertyChanged(nameof(CanDragOut));
        OnPropertyChanged(nameof(IsIndeterminate));
        OnPropertyChanged(nameof(HasError));
    }

    partial void OnIsTransitioningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(CanRetry));
    }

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
    [RelayCommand] private void OpenFile() => _shell.OpenFile(OutputFilePath);
    [RelayCommand] private void OpenFolder() => _shell.OpenInExplorer(OutputFilePath);
    [RelayCommand] private void CopyLink() => _shell.CopyTextSafely(Url);
    [RelayCommand] private Task RemoveAsync() => _manager.RemoveAsync(Id);
    [RelayCommand] private void ToggleTechnicalDetails() => ShowTechnicalDetails = !ShowTechnicalDetails;
}

public sealed partial class DownloadsViewModel : ObservableObject
{
    private readonly IDownloadManager _manager;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private readonly Dictionary<string, DownloadItemViewModel> _index = new();
    private bool _sawActiveSincePostActionArmed;
    private bool _completedAnyInCurrentRun;
    private string? _lastCompletedOutputPath;

    public event EventHandler<(PostQueueAction Action, string? LastOutputPath)>? PostQueueActionTriggered;

    public ObservableCollection<DownloadItemViewModel> AllItems { get; } = [];
    public ObservableCollection<DownloadItemViewModel> FilteredItems { get; } = [];
    public IReadOnlyList<PostQueueAction> PostQueueActions { get; } = Enum.GetValues<PostQueueAction>();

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

    [ObservableProperty] private TaskbarItemProgressState _taskbarProgressState = TaskbarItemProgressState.None;
    [ObservableProperty] private double _taskbarProgressValue;

    public DownloadsViewModel(IDownloadManager manager, ISettingsService settingsService, ShellService shell)
    {
        _manager = manager;
        _settingsService = settingsService;
        _shell = shell;

        _manager.JobAdded += (_, job) => RunOnUi(() => UpsertItem(job));
        _manager.JobUpdated += (_, job) => RunOnUi(() => UpsertItem(job));
        _manager.JobRemoved += (_, job) => RunOnUi(() => RemoveItem(job.Id));
        _manager.JobCompleted += (_, job) => RunOnUi(() =>
        {
            _completedAnyInCurrentRun = true;
            _lastCompletedOutputPath = job.OutputFilePath;
            CheckPostQueueCompletion();
        });
        LocalizationService.Instance.LanguageChanged += (_, _) => RunOnUi(() =>
        {
            foreach (var item in AllItems)
                item.RefreshLocalizedStatus();
            OnPropertyChanged(nameof(PostQueueActions));
        });
    }

    public void LoadInitialSnapshot()
    {
        RunOnUi(() =>
        {
            AllItems.Clear();
            _index.Clear();
            foreach (var job in _manager.GetSnapshot())
            {
                var vm = new DownloadItemViewModel(job, _manager, _shell);
                _index[job.Id] = vm;
                AllItems.Add(vm);
            }
            RebuildFilterAndMetrics();
        });
    }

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
    [RelayCommand] private Task ClearCompletedAsync() => _manager.ClearCompletedAsync();
    [RelayCommand] private void OpenDownloadsFolder() => _shell.OpenDirectory(_settingsService.Current.OutputDirectory);

    private void UpsertItem(DownloadJob job)
    {
        if (_index.TryGetValue(job.Id, out var existing))
        {
            var statusChanged = existing.Status != job.Status;
            existing.UpdateFromModel(job);
            if (!statusChanged)
            {
                // Fast path for high-frequency progress ticks: update taskbar without O(N) filter rebuild (P2-11)
                UpdateTaskbarProgress();
                return;
            }
        }
        else
        {
            var vm = new DownloadItemViewModel(job, _manager, _shell);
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

        IsEmpty = FilteredItems.Count == 0;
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
