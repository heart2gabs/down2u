using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed class AutomationStepStateViewModel
{
    public string Name { get; init; } = string.Empty;
    public AutomationStepStatus Status { get; init; }
    public string StatusGlyph => Status switch
    {
        AutomationStepStatus.Completed => "✓",
        AutomationStepStatus.Running => "▶",
        AutomationStepStatus.Failed => "✕",
        AutomationStepStatus.Skipped => "–",
        _ => "○"
    };
    public string? ErrorMessage { get; init; }
}

public sealed partial class AutomationRunItemViewModel : ObservableObject
{
    public string Id { get; }
    public string PipelineId { get; }
    public string PipelineName { get; }
    public string InputSource { get; }

    [ObservableProperty] private AutomationRunStatus _status;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _currentStepName = string.Empty;
    [ObservableProperty] private string? _finalOutputPath;
    [ObservableProperty] private string? _errorSummary;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _startedText = string.Empty;

    public ObservableCollection<AutomationStepStateViewModel> Steps { get; } = [];

    public bool IsRunning => Status is AutomationRunStatus.Pending or AutomationRunStatus.Running;
    public bool CanRetryFailedStep => Status == AutomationRunStatus.Failed;
    public bool CanCancel => IsRunning;
    public bool CanOpenOutput => Status == AutomationRunStatus.Completed && !string.IsNullOrWhiteSpace(FinalOutputPath) && (File.Exists(FinalOutputPath) || Directory.Exists(Path.GetDirectoryName(FinalOutputPath) ?? string.Empty));
    public bool HasError => Status == AutomationRunStatus.Failed && !string.IsNullOrWhiteSpace(ErrorSummary);

    public AutomationRunItemViewModel(AutomationRun run)
    {
        Id = run.Id;
        PipelineId = run.PipelineId;
        PipelineName = run.PipelineName;
        InputSource = run.InputSource;
        UpdateFromModel(run);
    }

    public void UpdateFromModel(AutomationRun run)
    {
        Status = run.Status;
        ProgressPercent = run.ProgressPercent;
        CurrentStepName = run.CurrentStepName;
        FinalOutputPath = run.FinalOutputPath;
        ErrorSummary = run.ErrorSummary;
        StartedText = run.StartedAtUtc.ToLocalTime().ToString("dd/MM HH:mm:ss");
        StatusText = LocalizationService.Instance[$"Automation_RunStatus_{run.Status}"];

        Steps.Clear();
        foreach (var s in run.GetStepStates())
        {
            Steps.Add(new AutomationStepStateViewModel
            {
                Name = s.Name,
                Status = s.Status,
                ErrorMessage = s.ErrorMessage
            });
        }

        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanRetryFailedStep));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanOpenOutput));
        OnPropertyChanged(nameof(HasError));
    }
}

public sealed class AutomationPipelineCardViewModel
{
    public AutomationPipeline Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string Description => Model.Description;
    public AutomationTriggerType TriggerType => Model.TriggerType;
    public bool IsEnabled => Model.IsEnabled;
    public bool IsBuiltIn => Model.IsBuiltIn;
    public bool CanDelete => !Model.IsBuiltIn;
    public string OutputDirectoryDisplay => string.IsNullOrWhiteSpace(Model.OutputDirectory)
        ? LocalizationService.Instance["Automation_DefaultOutputDir"]
        : Model.OutputDirectory;
    public string StepsChainDisplay { get; }
    public bool AcceptsUrlInput { get; }
    public string MissingComponentsWarning { get; }
    public bool HasMissingComponents => !string.IsNullOrWhiteSpace(MissingComponentsWarning);

    public AutomationPipelineCardViewModel(AutomationPipeline model, IReadOnlyList<string> missingComponents)
    {
        Model = model;
        var steps = model.GetSteps().Where(s => s.IsEnabled).ToList();
        StepsChainDisplay = string.Join("  →  ", steps.Select(s => string.IsNullOrWhiteSpace(s.Name) ? s.Kind.ToString() : s.Name));
        AcceptsUrlInput = steps.FirstOrDefault()?.Kind == AutomationStepKind.DownloadUrl;
        MissingComponentsWarning = missingComponents.Count > 0
            ? LocalizationService.Instance.Format("Automation_MissingComponentsHint", string.Join(", ", missingComponents))
            : string.Empty;
    }
}

public sealed partial class WatchFolderItemViewModel : ObservableObject
{
    public WatchFolderRule Model { get; }
    public string Id => Model.Id;
    public string FolderPath => Model.FolderPath;
    public string PipelineName { get; }
    public string FilePattern => Model.FilePattern;
    public bool IncludeSubfolders => Model.IncludeSubfolders;
    public string LastProcessedText => Model.LastProcessedUtc.HasValue
        ? Model.LastProcessedUtc.Value.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
        : LocalizationService.Instance["Automation_WatchNever"];

    [ObservableProperty] private bool _isEnabled;

    public WatchFolderItemViewModel(WatchFolderRule model, string pipelineName)
    {
        Model = model;
        PipelineName = pipelineName;
        _isEnabled = model.IsEnabled;
    }
}

public sealed class ScheduledDownloadItemViewModel
{
    public ScheduledDownloadItem Model { get; }
    public string Id => Model.Id;
    public string Title => string.IsNullOrWhiteSpace(Model.Title) ? Model.Url : Model.Title;
    public string Url => Model.Url;
    public string ScheduledForText => Model.ScheduledForUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    public ScheduleRecurrence Recurrence => Model.Recurrence;
    public PostQueueAction PostQueueAction => Model.PostQueueAction;
    public ScheduledDownloadStatus Status => Model.Status;
    public string StatusText => LocalizationService.Instance[$"Schedule_Status_{Model.Status}"];
    public string SpeedText => Model.SpeedLimitKbps > 0 ? $"{Model.SpeedLimitKbps} KB/s" : LocalizationService.Instance["Speed_Unlimited"];
    public bool CanRunNow => Status is ScheduledDownloadStatus.Pending or ScheduledDownloadStatus.Failed;
    public bool CanCancel => Status == ScheduledDownloadStatus.Pending;

    public ScheduledDownloadItemViewModel(ScheduledDownloadItem model)
    {
        Model = model;
    }
}

public sealed partial class AutomationsViewModel : ObservableObject
{
    private readonly IAutomationEngine _engine;
    private readonly IWatchFolderService _watchFolderService;
    private readonly IDownloadSchedulerService _schedulerService;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private int _refreshPending;
    private bool _hasLoadedOnce;
    private bool _isDirty = true;

    public BookmarksViewModel Bookmarks { get; }

    public event EventHandler<string>? OpenUrlInHomeRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    // 4 clean subsections: 0 = Fluxos, 1 = Watch Folders, 2 = Agendamentos, 3 = Favoritos
    [ObservableProperty] private int _selectedSectionIndex;
    public bool IsPipelinesSection => SelectedSectionIndex == 0;
    public bool IsWatchFoldersSection => SelectedSectionIndex == 1;
    public bool IsSchedulesSection => SelectedSectionIndex == 2;
    public bool IsBookmarksSection => SelectedSectionIndex == 3;

    // Pipelines & Runs
    public ObservableCollection<AutomationPipelineCardViewModel> Pipelines { get; } = [];
    public ObservableCollection<AutomationRunItemViewModel> Runs { get; } = [];
    [ObservableProperty] private AutomationPipelineCardViewModel? _selectedPipelineToRun;
    [ObservableProperty] private string _quickRunInput = string.Empty;
    [ObservableProperty] private bool _isCreatePipelineOpen;
    [ObservableProperty] private string _newPipelineName = string.Empty;
    [ObservableProperty] private string _newPipelineDescription = string.Empty;
    [ObservableProperty] private string _newPipelineOutputDir = string.Empty;
    [ObservableProperty] private AutomationStepKind _newPipelineSourceKind = AutomationStepKind.DownloadUrl;
    [ObservableProperty] private AutomationStepKind _newPipelineTransformKind = AutomationStepKind.ConvertVideo;
    [ObservableProperty] private bool _newPipelineIncludeWhisper;
    [ObservableProperty] private bool _newPipelineCompressZip;
    [ObservableProperty] private int _activeRunsCount;

    public bool HasRuns => Runs.Count > 0;
    public bool HasNoRuns => Runs.Count == 0;

    // Watch Folders
    public ObservableCollection<WatchFolderItemViewModel> WatchFolders { get; } = [];
    [ObservableProperty] private string _newWatchFolderPath = string.Empty;
    [ObservableProperty] private AutomationPipelineCardViewModel? _newWatchPipeline;
    [ObservableProperty] private string _newWatchPattern = "*.mp4;*.mov;*.mkv;*.png;*.jpg;*.webp";
    [ObservableProperty] private bool _newWatchIncludeSubfolders;
    public bool HasNoWatchFolders => WatchFolders.Count == 0;

    // Schedules
    public ObservableCollection<ScheduledDownloadItemViewModel> Schedules { get; } = [];
    [ObservableProperty] private string _newScheduleUrl = string.Empty;
    [ObservableProperty] private string _newScheduleTitle = string.Empty;
    [ObservableProperty] private string _newScheduleDateText = DateTime.Now.ToString("yyyy-MM-dd");
    [ObservableProperty] private string _newScheduleTimeText = DateTime.Now.AddHours(1).ToString("HH:mm");
    [ObservableProperty] private ScheduleRecurrence _newScheduleRecurrence = ScheduleRecurrence.Once;
    [ObservableProperty] private DownloadMode _newScheduleMode = DownloadMode.QuickMp4;
    [ObservableProperty] private PostQueueAction _newSchedulePostAction = PostQueueAction.None;
    [ObservableProperty] private int _newScheduleSpeedLimitKbps;
    public bool HasNoSchedules => Schedules.Count == 0;

    public IReadOnlyList<AutomationStepKind> AvailableSourceKinds { get; } =
    [
        AutomationStepKind.DownloadUrl,
        AutomationStepKind.LocalFile
    ];

    public IReadOnlyList<AutomationStepKind> AvailableTransformKinds { get; } =
    [
        AutomationStepKind.ConvertVideo,
        AutomationStepKind.ConvertAudio,
        AutomationStepKind.NormalizeAudioLufs,
        AutomationStepKind.ConvertImage,
        AutomationStepKind.CompressImage,
        AutomationStepKind.StripImageMetadata
    ];

    public IReadOnlyList<ScheduleRecurrence> RecurrenceOptions { get; } = Enum.GetValues<ScheduleRecurrence>();
    public IReadOnlyList<DownloadMode> ScheduleDownloadModes { get; } = [DownloadMode.QuickMp4, DownloadMode.Video, DownloadMode.AudioOnly, DownloadMode.ImageOrCarousel];
    public IReadOnlyList<PostQueueAction> PostQueueActionOptions { get; } = Enum.GetValues<PostQueueAction>();

    public AutomationsViewModel(
        IAutomationEngine engine,
        IWatchFolderService watchFolderService,
        IDownloadSchedulerService schedulerService,
        BookmarksViewModel bookmarks,
        ISettingsService settingsService,
        ShellService shell)
    {
        _engine = engine;
        _watchFolderService = watchFolderService;
        _schedulerService = schedulerService;
        Bookmarks = bookmarks;
        _settingsService = settingsService;
        _shell = shell;

        _engine.RunAdded += (_, run) => UpsertRunOnUi(run);
        _engine.RunUpdated += (_, run) => UpsertRunOnUi(run);
        _engine.RunCompleted += (_, run) => UpsertRunOnUi(run);
        _engine.RunFailed += (_, run) => UpsertRunOnUi(run);
        _engine.PipelinesChanged += (_, _) => _ = RefreshPipelinesAsync();

        _watchFolderService.RulesChanged += (_, _) => _ = RefreshWatchFoldersAsync();
        _watchFolderService.FileTriggered += (_, args) =>
        {
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Automation_WatchTriggered", Path.GetFileName(args.FilePath)), false));
            _ = RefreshWatchFoldersAsync();
        };

        _schedulerService.SchedulesChanged += (_, _) => _ = RefreshSchedulesAsync();
        _schedulerService.ScheduleTriggered += (_, args) =>
        {
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Schedule_TriggeredNotice", args.Item.Title), false));
        };

        Bookmarks.OpenInHomeRequested += (_, url) => OpenUrlInHomeRequested?.Invoke(this, url);
        Bookmarks.TransientNoticeRequested += (_, n) => TransientNoticeRequested?.Invoke(this, n);
        Bookmarks.ScheduleBookmarkRequested += (_, args) =>
        {
            NewScheduleUrl = args.Url;
            NewScheduleTitle = args.Title;
            SelectedSectionIndex = 2;
        };
    }

    partial void OnSelectedSectionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsPipelinesSection));
        OnPropertyChanged(nameof(IsWatchFoldersSection));
        OnPropertyChanged(nameof(IsSchedulesSection));
        OnPropertyChanged(nameof(IsBookmarksSection));
    }

    [RelayCommand]
    private void SelectSection(string? indexStr)
    {
        if (int.TryParse(indexStr, out var idx))
            SelectedSectionIndex = Math.Clamp(idx, 0, 3);
    }

    public void MarkDirty() => _isDirty = true;

    public Task RefreshIfNeededAsync()
    {
        if (_hasLoadedOnce && !_isDirty)
            return Task.CompletedTask;
        return RefreshAllAsync();
    }

    public async Task RefreshAllAsync()
    {
        Interlocked.Exchange(ref _refreshPending, 1);
        while (true)
        {
            if (!await _refreshGate.WaitAsync(0).ConfigureAwait(false))
                return;

            try
            {
                while (Interlocked.Exchange(ref _refreshPending, 0) != 0)
                {
                    await RefreshPipelinesAsync().ConfigureAwait(false);
                    LoadRunsSnapshot();
                    await RefreshWatchFoldersAsync().ConfigureAwait(false);
                    await RefreshSchedulesAsync().ConfigureAwait(false);
                    await Bookmarks.RefreshAsync().ConfigureAwait(false);
                    _hasLoadedOnce = true;
                    _isDirty = false;
                }
            }
            catch
            {
                // Non-fatal refresh failure
            }
            finally
            {
                _refreshGate.Release();
            }

            if (Volatile.Read(ref _refreshPending) == 0)
                return;
        }
    }

    public async Task RefreshPipelinesAsync()
    {
        try
        {
            var list = await _engine.GetPipelinesAsync().ConfigureAwait(false);
            var cards = list.Select(p => new AutomationPipelineCardViewModel(p, _engine.GetMissingOptionalComponents(p))).ToList();
            await RunOnUiAsync(() =>
            {
                var prevSelectedId = SelectedPipelineToRun?.Id;
                var prevWatchId = NewWatchPipeline?.Id;
                Pipelines.Clear();
                foreach (var c in cards)
                    Pipelines.Add(c);
                SelectedPipelineToRun = Pipelines.FirstOrDefault(p => p.Id == prevSelectedId) ?? Pipelines.FirstOrDefault();
                NewWatchPipeline = Pipelines.FirstOrDefault(p => p.Id == prevWatchId)
                                   ?? Pipelines.FirstOrDefault(p => !p.AcceptsUrlInput)
                                   ?? Pipelines.FirstOrDefault();
            }).ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal pipelines load failure
        }
    }

    public void LoadRunsSnapshot()
    {
        var snap = _engine.GetRunsSnapshot();
        var disp = Application.Current?.Dispatcher;
        void Apply()
        {
            Runs.Clear();
            foreach (var r in snap)
                Runs.Add(new AutomationRunItemViewModel(r));
            UpdateRunMetrics();
        }
        if (disp is null || disp.CheckAccess()) Apply();
        else disp.BeginInvoke(Apply);
    }

    private static Task RunOnUiAsync(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return disp.InvokeAsync(action).Task;
    }

    private void UpsertRunOnUi(AutomationRun run)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var existing = Runs.FirstOrDefault(r => r.Id == run.Id);
            if (existing is not null)
                existing.UpdateFromModel(run);
            else
                Runs.Insert(0, new AutomationRunItemViewModel(run));
            UpdateRunMetrics();
        });
    }

    private void UpdateRunMetrics()
    {
        ActiveRunsCount = Runs.Count(r => r.IsRunning);
        OnPropertyChanged(nameof(HasRuns));
        OnPropertyChanged(nameof(HasNoRuns));
    }

    [RelayCommand]
    private void PickQuickRunFile()
    {
        var file = _shell.PickOpenFile(LocalizationService.Instance["Automation_PickInputFile"], "Media Files|*.*");
        if (!string.IsNullOrWhiteSpace(file))
            QuickRunInput = file;
    }

    [RelayCommand]
    private async Task RunSelectedPipelineAsync()
    {
        var loc = LocalizationService.Instance;
        if (SelectedPipelineToRun is null)
            return;

        if (string.IsNullOrWhiteSpace(QuickRunInput))
        {
            TransientNoticeRequested?.Invoke(this, (loc["Automation_InputRequired"], true));
            return;
        }

        try
        {
            await _engine.StartRunAsync(SelectedPipelineToRun.Id, QuickRunInput.Trim());
            QuickRunInput = string.Empty;
            TransientNoticeRequested?.Invoke(this, (loc.Format("Automation_RunStarted", SelectedPipelineToRun.Name), false));
        }
        catch (Exception ex)
        {
            TransientNoticeRequested?.Invoke(this, (ex.Message, true));
        }
    }

    [RelayCommand]
    private void ToggleCreatePipeline() => IsCreatePipelineOpen = !IsCreatePipelineOpen;

    [RelayCommand]
    private void CloseCreatePipeline() => IsCreatePipelineOpen = false;

    [RelayCommand]
    private void PickNewPipelineOutputDir()
    {
        var dir = _shell.PickFolder(NewPipelineOutputDir, LocalizationService.Instance["Preview_OutputFolder"]);
        if (!string.IsNullOrWhiteSpace(dir))
            NewPipelineOutputDir = dir;
    }

    [RelayCommand]
    private async Task CreateCustomPipelineAsync()
    {
        var loc = LocalizationService.Instance;
        if (string.IsNullOrWhiteSpace(NewPipelineName))
        {
            TransientNoticeRequested?.Invoke(this, (loc["Automation_NameRequired"], true));
            return;
        }

        var steps = new List<AutomationStepDefinition>
        {
            new() { Order = 0, Kind = NewPipelineSourceKind, Name = NewPipelineSourceKind == AutomationStepKind.DownloadUrl ? "Download" : "Local file" },
            new() { Order = 1, Kind = NewPipelineTransformKind, Name = NewPipelineTransformKind.ToString() }
        };

        if (NewPipelineIncludeWhisper)
        {
            var wStep = new AutomationStepDefinition { Order = steps.Count, Kind = AutomationStepKind.GenerateSubtitlesWhisper, Name = "Whisper SRT" };
            wStep.SetConfig(new AutomationStepConfig { WhisperExportSrt = true });
            steps.Add(wStep);
        }

        if (NewPipelineCompressZip)
        {
            steps.Add(new AutomationStepDefinition { Order = steps.Count, Kind = AutomationStepKind.CompressToZip, Name = "ZIP" });
        }

        steps.Add(new AutomationStepDefinition { Order = steps.Count, Kind = AutomationStepKind.SaveToFolder, Name = "Save to folder" });

        var pipeline = new AutomationPipeline
        {
            Name = NewPipelineName.Trim(),
            Description = (NewPipelineDescription ?? string.Empty).Trim(),
            TriggerType = NewPipelineSourceKind == AutomationStepKind.LocalFile ? AutomationTriggerType.WatchFolder : AutomationTriggerType.Manual,
            OutputDirectory = (NewPipelineOutputDir ?? string.Empty).Trim(),
            IsEnabled = true,
            IsBuiltIn = false
        };
        pipeline.SetSteps(steps);

        await _engine.SavePipelineAsync(pipeline);
        NewPipelineName = string.Empty;
        NewPipelineDescription = string.Empty;
        NewPipelineOutputDir = string.Empty;
        NewPipelineIncludeWhisper = false;
        NewPipelineCompressZip = false;
        IsCreatePipelineOpen = false;
        await RefreshPipelinesAsync();
        TransientNoticeRequested?.Invoke(this, (loc["Automation_PipelineSaved"], false));
    }

    [RelayCommand]
    private async Task DeletePipelineAsync(AutomationPipelineCardViewModel? card)
    {
        if (card is null || card.IsBuiltIn) return;
        await _engine.DeletePipelineAsync(card.Id);
        await RefreshPipelinesAsync();
    }

    [RelayCommand]
    private async Task RetryFailedStepAsync(AutomationRunItemViewModel? run)
    {
        if (run is null) return;
        await _engine.RetryFailedStepAsync(run.Id);
    }

    [RelayCommand]
    private async Task CancelRunAsync(AutomationRunItemViewModel? run)
    {
        if (run is null) return;
        await _engine.CancelRunAsync(run.Id);
    }

    [RelayCommand]
    private void OpenRunOutputFolder(AutomationRunItemViewModel? run)
    {
        if (run is null || string.IsNullOrWhiteSpace(run.FinalOutputPath)) return;
        _shell.OpenInExplorer(run.FinalOutputPath);
    }

    [RelayCommand]
    private async Task ClearCompletedRunsAsync()
    {
        await _engine.ClearCompletedRunsAsync();
        LoadRunsSnapshot();
    }

    // ==================== WATCH FOLDERS ====================

    public async Task RefreshWatchFoldersAsync()
    {
        try
        {
            var rules = await _watchFolderService.GetRulesAsync().ConfigureAwait(false);
            var pipelines = await _engine.GetPipelinesAsync().ConfigureAwait(false);
            var nameMap = pipelines.ToDictionary(p => p.Id, p => p.Name, StringComparer.OrdinalIgnoreCase);

            await RunOnUiAsync(() =>
            {
                WatchFolders.Clear();
                foreach (var r in rules)
                {
                    var pName = nameMap.TryGetValue(r.PipelineId, out var n) ? n : r.PipelineId;
                    WatchFolders.Add(new WatchFolderItemViewModel(r, pName));
                }
                OnPropertyChanged(nameof(HasNoWatchFolders));
            }).ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal watch folders load failure
        }
    }

    [RelayCommand]
    private void PickWatchFolder()
    {
        var dir = _shell.PickFolder(NewWatchFolderPath, LocalizationService.Instance["WatchFolder_FolderLabel"]);
        if (!string.IsNullOrWhiteSpace(dir))
            NewWatchFolderPath = dir;
    }

    [RelayCommand]
    private async Task AddWatchFolderAsync()
    {
        var loc = LocalizationService.Instance;
        if (string.IsNullOrWhiteSpace(NewWatchFolderPath) || NewWatchPipeline is null)
        {
            TransientNoticeRequested?.Invoke(this, (loc["WatchFolder_ErrorInvalidFolder"], true));
            return;
        }

        var rule = new WatchFolderRule
        {
            FolderPath = NewWatchFolderPath.Trim(),
            PipelineId = NewWatchPipeline.Id,
            FilePattern = string.IsNullOrWhiteSpace(NewWatchPattern) ? "*.*" : NewWatchPattern.Trim(),
            IncludeSubfolders = NewWatchIncludeSubfolders,
            IsEnabled = true
        };

        var (isValid, errKey) = _watchFolderService.ValidateRule(rule, NewWatchPipeline.Model);
        if (!isValid)
        {
            TransientNoticeRequested?.Invoke(this, (loc[errKey ?? "WatchFolder_ErrorInvalidFolder"], true));
            return;
        }

        await _watchFolderService.SaveRuleAsync(rule);
        NewWatchFolderPath = string.Empty;
        await RefreshWatchFoldersAsync();
        TransientNoticeRequested?.Invoke(this, (loc["WatchFolder_AddedNotice"], false));
    }

    [RelayCommand]
    private async Task ToggleWatchFolderAsync(WatchFolderItemViewModel? item)
    {
        if (item is null) return;
        await _watchFolderService.SetRuleEnabledAsync(item.Id, item.IsEnabled);
    }

    [RelayCommand]
    private async Task DeleteWatchFolderAsync(WatchFolderItemViewModel? item)
    {
        if (item is null) return;
        await _watchFolderService.DeleteRuleAsync(item.Id);
        await RefreshWatchFoldersAsync();
    }

    // ==================== SCHEDULES ====================

    public async Task RefreshSchedulesAsync()
    {
        try
        {
            var items = await _schedulerService.GetAllAsync().ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                Schedules.Clear();
                foreach (var it in items)
                    Schedules.Add(new ScheduledDownloadItemViewModel(it));
                OnPropertyChanged(nameof(HasNoSchedules));
            }).ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal schedules load failure
        }
    }

    [RelayCommand]
    private async Task AddScheduleAsync()
    {
        var loc = LocalizationService.Instance;
        var check = UrlValidator.Validate(NewScheduleUrl);
        if (!check.IsValid || check.NormalizedUri is null)
        {
            TransientNoticeRequested?.Invoke(this, (loc["Error_InvalidUrl"], true));
            return;
        }

        if (!DateTime.TryParseExact(
                $"{NewScheduleDateText?.Trim()} {NewScheduleTimeText?.Trim()}",
                "yyyy-MM-dd HH:mm",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var localTarget))
        {
            TransientNoticeRequested?.Invoke(this, (loc["Schedule_InvalidDateTime"], true));
            return;
        }

        var s = _settingsService.Current;
        var uri = check.NormalizedUri;
        var platform = PlatformRegistry.Detect(uri);
        var req = new DownloadRequest
        {
            Url = uri.AbsoluteUri,
            Title = string.IsNullOrWhiteSpace(NewScheduleTitle) ? uri.Host : NewScheduleTitle.Trim(),
            PlatformId = platform.Id,
            PlatformName = platform.DisplayName,
            Mode = NewScheduleMode,
            VideoQuality = s.DefaultVideoQuality,
            VideoContainer = s.DefaultVideoContainer,
            AudioFormat = s.DefaultAudioFormat,
            AudioBitrate = s.DefaultAudioBitrate,
            OutputDirectory = s.OutputDirectory,
            OrganizeByPlatform = s.OrganizeByPlatform,
            FilenameTemplate = s.FilenameTemplate,
            DuplicatePolicy = s.DuplicatePolicy,
            SpeedLimitKbps = NewScheduleSpeedLimitKbps > 0 ? NewScheduleSpeedLimitKbps : s.SpeedLimitKbps,
            HardwareAcceleration = s.HardwareAcceleration,
            NeedsPreAnalysis = true
        };

        await _schedulerService.ScheduleAsync(
            req,
            localTarget.ToUniversalTime(),
            NewScheduleRecurrence,
            NewSchedulePostAction,
            NewScheduleSpeedLimitKbps);

        NewScheduleUrl = string.Empty;
        NewScheduleTitle = string.Empty;
        await RefreshSchedulesAsync();
        TransientNoticeRequested?.Invoke(this, (loc["Schedule_SavedNotice"], false));
    }

    [RelayCommand]
    private async Task RunScheduleNowAsync(ScheduledDownloadItemViewModel? item)
    {
        if (item is null) return;
        await _schedulerService.RunNowAsync(item.Id);
        await RefreshSchedulesAsync();
    }

    [RelayCommand]
    private async Task CancelScheduleAsync(ScheduledDownloadItemViewModel? item)
    {
        if (item is null) return;
        await _schedulerService.CancelAsync(item.Id);
        await RefreshSchedulesAsync();
    }

    [RelayCommand]
    private async Task DeleteScheduleAsync(ScheduledDownloadItemViewModel? item)
    {
        if (item is null) return;
        await _schedulerService.DeleteAsync(item.Id);
        await RefreshSchedulesAsync();
    }
}
