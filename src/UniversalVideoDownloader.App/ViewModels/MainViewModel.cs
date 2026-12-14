using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Companion;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly ISettingsService _settingsService;
    private readonly IDownloadManager _downloadManager;
    private readonly IDependencyManager _dependencyManager;
    private readonly IAppUpdateService _appUpdateService;
    private readonly ILocalMediaConverterService _converterService;
    private readonly ILocalImageProcessingService _imageService;
    private readonly IAudioMetadataService _audioMetadataService;
    private readonly IRssSubscriptionService _rssService;
    private readonly IProfileService _profileService;
    private readonly IOptionalComponentManager _optionalComponentManager;
    private readonly IAutomationEngine _automationEngine;
    private readonly IWatchFolderService _watchFolderService;
    private readonly IDownloadSchedulerService _schedulerService;
    private readonly IBookmarksRepository _bookmarksRepo;
    private readonly CompanionBridgeServer _companionBridge;
    private readonly CaptureCoordinatorService _captureCoordinator;
    private readonly TrayIconService _trayIcon;
    private readonly NotificationService _notifications;
    private readonly ShellService _shell;
    private DispatcherTimer? _powerTimer;
    private DispatcherTimer? _noticeTimer;
    private DispatcherTimer? _rssAutoCheckTimer;
    private PostQueueAction _pendingPowerAction = PostQueueAction.None;
    private LocalMediaProbeResult? _lastInspectedProbe;

    public HomeViewModel Home { get; }
    public DownloadsViewModel Downloads { get; }
    public HistoryViewModel History { get; }
    public ConverterViewModel Converter { get; }
    public ToolsViewModel Tools { get; }
    public AutomationsViewModel Automations { get; }
    public SettingsViewModel Settings { get; }
    public MediaViewerViewModel MediaViewer { get; }

    public string AppVersionLabel => $"v{_appUpdateService.CurrentVersion}";
    public bool SuppressStartupUpdateCheck { get; set; }

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _isCompactSidebar;
    [ObservableProperty] private string _dependencyBannerMessage = string.Empty;
    [ObservableProperty] private string _transientNoticeMessage = string.Empty;
    [ObservableProperty] private bool _isTransientNoticeError;

    // Combined Taskbar Progress (Downloads + Local Converter)
    [ObservableProperty] private TaskbarItemProgressState _windowTaskbarProgressState = TaskbarItemProgressState.None;
    [ObservableProperty] private double _windowTaskbarProgressValue;

    // App Self-Update Prompt State
    [ObservableProperty] private bool _isAppUpdatePromptVisible;
    [ObservableProperty] private AppUpdateInfo? _availableAppUpdate;
    [ObservableProperty] private string _appUpdateTitleText = string.Empty;
    [ObservableProperty] private string _appUpdateVersionsText = string.Empty;
    [ObservableProperty] private string _appUpdateReleaseNotes = string.Empty;
    [ObservableProperty] private bool _isApplyingAppUpdate;
    [ObservableProperty] private double _appUpdateProgressPercent;
    [ObservableProperty] private string _appUpdateStatusText = string.Empty;

    // v2.0 Post-Queue Power Countdown Modal (30s cancellable)
    [ObservableProperty] private bool _isPowerCountdownVisible;
    [ObservableProperty] private string _powerCountdownTitle = string.Empty;
    [ObservableProperty] private string _powerCountdownMessage = string.Empty;
    [ObservableProperty] private int _powerCountdownSeconds = 30;
    [ObservableProperty] private double _powerCountdownProgress = 100;

    // v2.0.5 Quick FFprobe Media Details Card Modal
    [ObservableProperty] private bool _isMediaInspectorVisible;
    [ObservableProperty] private bool _isMediaInspectorLoading;
    [ObservableProperty] private string _mediaInspectorTitle = string.Empty;
    [ObservableProperty] private string _mediaInspectorPath = string.Empty;
    [ObservableProperty] private string _mediaInspectorContainer = "—";
    [ObservableProperty] private string _mediaInspectorSize = "—";
    [ObservableProperty] private string _mediaInspectorDuration = "—";
    [ObservableProperty] private string _mediaInspectorResolution = "—";
    [ObservableProperty] private string _mediaInspectorFps = "—";
    [ObservableProperty] private string _mediaInspectorVideoCodec = "—";
    [ObservableProperty] private string _mediaInspectorColorSpace = "—";
    [ObservableProperty] private string _mediaInspectorAudio = "—";
    [ObservableProperty] private string _mediaInspectorAudioTags = string.Empty;
    [ObservableProperty] private string _mediaInspectorBitrate = "—";
    [ObservableProperty] private bool _mediaInspectorIsHdr;
    [ObservableProperty] private bool _mediaInspectorIsImage;
    [ObservableProperty] private string _mediaInspectorColorDepth = "—";
    [ObservableProperty] private string _mediaInspectorAlpha = "—";
    [ObservableProperty] private string _mediaInspectorFrames = "—";
    [ObservableProperty] private string _mediaInspectorExif = "—";
    [ObservableProperty] private string _mediaInspectorError = string.Empty;

    public event EventHandler? RequestAppExitForUpdate;
    public event EventHandler? BringToForegroundRequested;

    public bool IsHomeSelected => SelectedTabIndex == 0;
    public bool IsDownloadsSelected => SelectedTabIndex == 1;
    public bool IsHistorySelected => SelectedTabIndex == 2;
    public bool IsConverterSelected => SelectedTabIndex == 3;
    public bool IsToolsSelected => SelectedTabIndex == 4;
    public bool IsAutomationsSelected => SelectedTabIndex == 5;
    public bool IsSettingsSelected => SelectedTabIndex == 6;
    public bool HasAnyModalOpen => IsAppUpdatePromptVisible || IsPowerCountdownVisible || IsMediaInspectorVisible || MediaViewer.IsVisible || Home.IsPlatformsDialogOpen;
    public bool IsBackgroundInteractionEnabled => !HasAnyModalOpen;
    public int ActiveOperationsCount =>
        Downloads.ActiveCount +
        Automations.ActiveRunsCount +
        (Converter.IsConverting ? Math.Max(1, Converter.ActiveProcessingCount) : 0) +
        (_captureCoordinator.IsRecording ? 1 : 0);
    public bool HasActiveOperations => ActiveOperationsCount > 0;

    public MainViewModel(
        HomeViewModel home,
        DownloadsViewModel downloads,
        HistoryViewModel history,
        ConverterViewModel converter,
        ToolsViewModel tools,
        AutomationsViewModel automations,
        SettingsViewModel settings,
        MediaViewerViewModel mediaViewer,
        ISettingsService settingsService,
        IDownloadManager downloadManager,
        IDependencyManager dependencyManager,
        IAppUpdateService appUpdateService,
        ILocalMediaConverterService converterService,
        ILocalImageProcessingService imageService,
        IAudioMetadataService audioMetadataService,
        IRssSubscriptionService rssService,
        IProfileService profileService,
        IOptionalComponentManager optionalComponentManager,
        IAutomationEngine automationEngine,
        IWatchFolderService watchFolderService,
        IDownloadSchedulerService schedulerService,
        IBookmarksRepository bookmarksRepo,
        CompanionBridgeServer companionBridge,
        CaptureCoordinatorService captureCoordinator,
        TrayIconService trayIcon,
        NotificationService notifications,
        ShellService shell)
    {
        Home = home;
        Downloads = downloads;
        History = history;
        Converter = converter;
        Tools = tools;
        Automations = automations;
        Settings = settings;
        MediaViewer = mediaViewer;
        _settingsService = settingsService;
        _downloadManager = downloadManager;
        _dependencyManager = dependencyManager;
        _appUpdateService = appUpdateService;
        _converterService = converterService;
        _imageService = imageService;
        _audioMetadataService = audioMetadataService;
        _rssService = rssService;
        _profileService = profileService;
        _optionalComponentManager = optionalComponentManager;
        _automationEngine = automationEngine;
        _watchFolderService = watchFolderService;
        _schedulerService = schedulerService;
        _bookmarksRepo = bookmarksRepo;
        _companionBridge = companionBridge;
        _captureCoordinator = captureCoordinator;
        _trayIcon = trayIcon;
        _notifications = notifications;
        _shell = shell;

        _settingsService.SettingsChanged += (_, s) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                ConfigureRssAutoCheckTimer(s.RssAutoCheckIntervalMinutes);
                _trayIcon.SetCaptureModuleEnabled(s.Capture?.CaptureModuleEnabled ?? true);
            });
        };

        Home.NavigateToDownloadsRequested += (_, _) => SelectedTabIndex = 1;
        Home.SendToConverterRequested += async (_, path) => await SendFilesToConverterAsync([path]);
        Home.InspectMediaRequested += async (_, path) => await OpenMediaInspectorAsync(path);
        Home.TransientNoticeRequested += (_, n) => ShowTransientNotice(n.Message, n.IsError);
        Home.QuickToolRequested += (_, op) =>
        {
            SelectedTabIndex = 3;
            Converter.OpenImageOperation(op);
        };
        Home.OpenToolRequested += (_, toolId) =>
        {
            SelectedTabIndex = 4;
            Tools.OpenToolById(toolId);
        };
        Home.BookmarksChanged += (_, _) => _ = Automations.Bookmarks.RefreshAsync();

        Automations.OpenUrlInHomeRequested += async (_, url) =>
        {
            SelectedTabIndex = 0;
            await Home.AnalyzeUrlExternalAsync(url);
        };
        Automations.TransientNoticeRequested += (_, n) => ShowTransientNotice(n.Message, n.IsError);
        Automations.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AutomationsViewModel.ActiveRunsCount))
            {
                OnPropertyChanged(nameof(ActiveOperationsCount));
                OnPropertyChanged(nameof(HasActiveOperations));
            }
        };

        _schedulerService.PostScheduleActionRequested += (_, action) => HandlePostQueueAction(action, null);

        Downloads.SendToConverterRequested += async (_, path) => await SendFilesToConverterAsync([path]);
        Downloads.InspectMediaRequested += async (_, path) => await OpenMediaInspectorAsync(path);
        Downloads.OpenMediaViewerRequested += (_, args) => MediaViewer.Open(args.Paths, args.StartIndex);
        Downloads.TransientNoticeRequested += (_, n) => ShowTransientNotice(n.Message, n.IsError);

        History.RedownloadRequested += async (_, url) =>
        {
            SelectedTabIndex = 0;
            await Home.AnalyzeUrlExternalAsync(url);
        };
        History.SendToConverterRequested += async (_, paths) => await SendFilesToConverterAsync(paths);
        History.InspectMediaRequested += async (_, path) => await OpenMediaInspectorAsync(path);
        History.PinCaptureRequested += (_, path) => _captureCoordinator.PinImageFile(path);
        History.OpenMediaViewerRequested += (_, args) => MediaViewer.Open(args.Paths, args.StartIndex);
        History.TransientNoticeRequested += (_, n) => ShowTransientNotice(n.Message, n.IsError);

        Converter.InspectMediaRequested += async (_, path) => await OpenMediaInspectorAsync(path);
        Converter.SendToAiSubtitlesRequested += (_, path) =>
        {
            SelectedTabIndex = 4;
            Tools.OpenToolById("ai_subtitles", path);
        };
        Converter.OpenMediaViewerRequested += (_, args) => MediaViewer.Open(args.Paths, args.StartIndex);
        Converter.TransientNoticeRequested += (_, n) => ShowTransientNotice(n.Message, n.IsError);
        Converter.ConversionHistoryRecorded += (_, _) => NotifyHistoryChanged();

        Tools.RouteToConverterRequested += (_, route) =>
        {
            SelectedTabIndex = 3;
            Converter.OpenPresetShortcut(route.Category, route.Preset, route.ImageOp);
        };
        Tools.CaptureActionRequested += (_, actionId) => _ = HandleToolsCaptureActionAsync(actionId);
        Tools.OpenMediaViewerRequested += (_, args) => MediaViewer.Open(args.Paths, args.StartIndex);
        Tools.TransientNoticeRequested += (_, n) => ShowTransientNotice(n.Message, n.IsError);

        _captureCoordinator.SendToConverterRequested += (_, path) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(async () =>
            {
                BringToForegroundRequested?.Invoke(this, EventArgs.Empty);
                await SendFilesToConverterAsync([path]);
            });
        };
        _captureCoordinator.HistoryRecorded += (_, _) => NotifyHistoryChanged();
        _captureCoordinator.TransientNoticeRequested += (_, n) => ShowTransientNotice(n.Message, n.IsError);
        _captureCoordinator.RecordingStateChanged += (_, state) => _trayIcon.SetRecordingState(state);

        MediaViewer.SendToConverterRequested += async (_, path) => await SendFilesToConverterAsync([path]);
        MediaViewer.InspectMediaRequested += async (_, path) => await OpenMediaInspectorAsync(path);
        MediaViewer.TransientNoticeRequested += (_, n) => ShowTransientNotice(n.Message, n.IsError);
        MediaViewer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MediaViewerViewModel.IsVisible))
            {
                OnPropertyChanged(nameof(HasAnyModalOpen));
                OnPropertyChanged(nameof(IsBackgroundInteractionEnabled));
            }
        };

        Settings.TransientNoticeRequested += (_, n) => ShowTransientNotice(n.Message, n.IsError);
        Settings.BackupRestored += (_, _) => _ = RefreshAllAfterBackupRestoreAsync();

        Downloads.PostQueueActionTriggered += (_, eArgs) => HandlePostQueueAction(eArgs.Action, eArgs.LastOutputPath);
        Downloads.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DownloadsViewModel.TaskbarProgressState) or nameof(DownloadsViewModel.TaskbarProgressValue))
                UpdateCombinedTaskbarProgress();
        };
        Converter.ConversionProgressChanged += (_, _) => UpdateCombinedTaskbarProgress();
        Home.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HomeViewModel.IsPlatformsDialogOpen))
            {
                OnPropertyChanged(nameof(HasAnyModalOpen));
                OnPropertyChanged(nameof(IsBackgroundInteractionEnabled));
            }
        };

        Settings.AppUpdateAvailable += (_, info) => ShowAppUpdatePrompt(info);

        _companionBridge.DownloadEnqueuedFromBrowser += (_, job) =>
        {
            _notifications.ShowBrowserDownloadStarted(job.Title, job.FormatLabel, job.QualityLabel);
            _ = Home.RefreshRecentDownloadsAsync();
        };

        _companionBridge.OpenAnalyzeRequested += (_, url) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(async () =>
            {
                BringToForegroundRequested?.Invoke(this, EventArgs.Empty);
                SelectedTabIndex = 0;
                await Home.AnalyzeUrlExternalAsync(url);
            });
        };

        _companionBridge.OpenJobFolderRequested += (_, path) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() => _shell.OpenInExplorer(path));
        };

        _companionBridge.BookmarkAddedFromBrowser += (_, item) =>
        {
            _ = Automations.Bookmarks.RefreshAsync();
            ShowTransientNotice(LocalizationService.Instance.Format("Bookmarks_BrowserSavedNotice", item.Title));
        };

        _downloadManager.JobCompleted += (_, job) =>
        {
            _notifications.ShowDownloadCompleted(job.FileName, job.OutputFilePath);
            NotifyHistoryChanged();
        };

        if (_downloadManager is DownloadManager concreteDm)
        {
            concreteDm.GalleryZipCompleted += (_, info) =>
            {
                var loc = LocalizationService.Instance;
                ShowTransientNotice(loc.Format("Gallery_ZipReadyNotice", System.IO.Path.GetFileName(info.ZipPath), info.FileCount));
            };
        }

        _downloadManager.JobFailed += (_, job) =>
        {
            var reason = string.IsNullOrWhiteSpace(job.ErrorMessage)
                ? LocalizationService.Instance["Error_Unknown"]
                : LocalizationService.Instance[job.ErrorMessage];
            _notifications.ShowDownloadFailed(job.Title, reason);
        };
    }

    private void NotifyHistoryChanged()
    {
        History.MarkDirty();
        if (SelectedTabIndex == 2)
            _ = History.RefreshAsync();
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsHomeSelected));
        OnPropertyChanged(nameof(IsDownloadsSelected));
        OnPropertyChanged(nameof(IsHistorySelected));
        OnPropertyChanged(nameof(IsConverterSelected));
        OnPropertyChanged(nameof(IsToolsSelected));
        OnPropertyChanged(nameof(IsAutomationsSelected));
        OnPropertyChanged(nameof(IsSettingsSelected));

        if (value != 0)
            Home.StopAudioPreview();
        if (value != 4)
            Tools.AiAudioEnhance.StopPreviewCommand.Execute(null);

        if (value == 2)
            _ = History.RefreshIfNeededAsync();
        else if (value == 5)
            _ = Automations.RefreshIfNeededAsync();
        else if (value == 6)
            _ = Settings.RefreshForTabEnterAsync();
    }

    private async Task RefreshAllAfterBackupRestoreAsync()
    {
        try
        {
            await _watchFolderService.InitializeAsync();
            await Automations.RefreshAllAsync();
            await Home.RefreshProfilesAsync();
            await Home.RefreshPodcastsAsync();
            await Home.RefreshAutomationsAsync();
            await Converter.RefreshProfilesAsync();
        }
        catch
        {
            // Non-fatal post-restore refresh error
        }
    }

    public async Task InitializeAsync()
    {
        await _downloadManager.InitializeAndRestoreQueueAsync();
        await _rssService.InitializeAsync();
        await _profileService.InitializeAsync();
        await _optionalComponentManager.InitializeAsync();
        await _bookmarksRepo.InitializeAsync();
        await _automationEngine.InitializeAsync();
        await _watchFolderService.InitializeAsync();
        await _schedulerService.InitializeAsync();
        await _captureCoordinator.InitializeAsync();
        _trayIcon.SetCaptureModuleEnabled(_settingsService.Current.Capture?.CaptureModuleEnabled ?? true);
        Downloads.LoadInitialSnapshot();
        await History.RefreshAsync();
        await Home.RefreshRecentDownloadsAsync();
        await Home.RefreshPodcastsAsync();
        await Home.RefreshProfilesAsync();
        await Home.RefreshAutomationsAsync();
        await Automations.RefreshAllAsync();
        await Converter.RefreshProfilesAsync();
        ConfigureRssAutoCheckTimer(_settingsService.Current.RssAutoCheckIntervalMinutes);

        // 1. Check GitHub app releases immediately in parallel (never blocked by FFmpeg/GPU diagnostics)
        if (!SuppressStartupUpdateCheck && _settingsService.Current.AutoCheckAppUpdates)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(400).ConfigureAwait(false);
                    var appUpdate = await _appUpdateService.CheckForUpdateAsync().ConfigureAwait(false);
                    if (appUpdate.IsUpdateAvailable)
                    {
                        ShowAppUpdatePrompt(appUpdate);
                    }
                }
                catch
                {
                    // Never crash startup on background update check failures
                }
            });
        }

        // 2. Check dependencies & hardware diagnostics independently so startup stays instantaneous
        _ = Task.Run(async () =>
        {
            var anyDepFailed = false;
            try
            {
                var loc = LocalizationService.Instance;
                var status = await _dependencyManager.GetStatusAsync();
                if (!status.IsYtDlpReady)
                {
                    SetBanner(loc["Deps_PreparingYtDlp"]);
                    var ytProg = new Progress<(double Percent, string Message)>(p =>
                    {
                        var pct = Math.Clamp((int)Math.Round(p.Percent), 0, 100);
                        SetBanner(loc.Format("Deps_DownloadingYtDlp", pct));
                    });
                    if (!await _dependencyManager.EnsureYtDlpAsync(ytProg))
                        anyDepFailed = true;
                }

                if (!status.IsFfmpegReady)
                {
                    SetBanner(loc["Deps_PreparingFfmpeg"]);
                    var ffProg = new Progress<(double Percent, string Message)>(p =>
                    {
                        var pct = Math.Clamp((int)Math.Round(p.Percent), 0, 100);
                        SetBanner(loc.Format("Deps_DownloadingFfmpeg", pct));
                    });
                    if (!await _dependencyManager.EnsureFfmpegAsync(ffProg))
                        anyDepFailed = true;
                }

                if (_settingsService.Current.AutoCheckDependencyUpdates)
                {
                    var updated = await _dependencyManager.CheckForUpdatesAsync();
                    if (updated.IsUpdateAvailable)
                    {
                        SetBanner(loc.Format("Deps_UpdatingYtDlp", updated.LatestYtDlpVersion ?? ""));
                        await _dependencyManager.EnsureYtDlpAsync(forceUpdate: true);
                    }
                }
            }
            catch
            {
                anyDepFailed = true;
            }
            finally
            {
                SetBanner(string.Empty);
                if (anyDepFailed)
                {
                    ShowTransientNotice(LocalizationService.Instance["Deps_DownloadFailedNotice"], isError: true);
                }
            }

            try
            {
                await Settings.InitializeDiagnosticsAsync();
            }
            catch
            {
                // Ignore diagnostics probe failures on startup
            }
        });
    }

    public void ShowAppUpdatePrompt(AppUpdateInfo info)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var loc = LocalizationService.Instance;
            AvailableAppUpdate = info;
            AppUpdateTitleText = loc["Update_PromptTitle"];
            AppUpdateVersionsText = $"v{info.CurrentVersion}  →  v{info.LatestVersion}";
            AppUpdateReleaseNotes = string.IsNullOrWhiteSpace(info.ReleaseNotes)
                ? loc["Update_DefaultNotes"]
                : info.ReleaseNotes;
            AppUpdateStatusText = string.Empty;
            AppUpdateProgressPercent = 0;
            IsApplyingAppUpdate = false;
            IsAppUpdatePromptVisible = true;
        });
    }

    [RelayCommand]
    private async Task AcceptAppUpdateAsync()
    {
        if (AvailableAppUpdate is null || IsApplyingAppUpdate)
            return;

        IsApplyingAppUpdate = true;
        AppUpdateProgressPercent = 5;
        AppUpdateStatusText = LocalizationService.Instance["Update_Downloading"];

        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            AppUpdateProgressPercent = p.Percent;
            AppUpdateStatusText = p.Message;
        });

        var ok = await _appUpdateService.DownloadAndApplyUpdateAsync(AvailableAppUpdate, progress);
        if (ok)
        {
            AppUpdateProgressPercent = 100;
            AppUpdateStatusText = LocalizationService.Instance["Update_Restarting"];
            await Task.Delay(350);
            RequestAppExitForUpdate?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            IsApplyingAppUpdate = false;
            AppUpdateStatusText = LocalizationService.Instance["Update_Failed"];
        }
    }

    [RelayCommand]
    private void DismissAppUpdate()
    {
        if (IsApplyingAppUpdate)
            return;
        IsAppUpdatePromptVisible = false;
    }

    [RelayCommand]
    private void OpenReleaseOnGitHub()
    {
        var url = AvailableAppUpdate?.ReleaseHtmlUrl ?? $"{_appUpdateService.RepositoryUrl}/releases";
        _shell.OpenUrl(url);
    }

    public async Task HandleClipboardDetectedAsync(Uri uri, PlatformDescriptor platform)
    {
        if (_settingsService.Current.ClipboardAutoDownload)
        {
            await Home.QuickDownloadExternalAsync(uri.AbsoluteUri);
            ShowTransientNotice(LocalizationService.Instance.Format("Notif_ClipboardAutoStarted", platform.DisplayName));
        }
        else
        {
            _notifications.ShowClipboardLinkDetected(platform.DisplayName, uri.AbsoluteUri);
        }
    }

    public async Task HandleToastActionAsync(string action, string payload)
    {
        switch (action)
        {
            case "open_file":
                _shell.OpenFile(payload);
                break;
            case "open_folder":
                _shell.OpenInExplorer(payload);
                break;
            case "analyze_url":
                SelectedTabIndex = 0;
                await Home.AnalyzeUrlExternalAsync(payload);
                break;
            case "quick_download_url":
                SelectedTabIndex = 1;
                await Home.QuickDownloadExternalAsync(payload);
                break;
        }
    }

    private void HandlePostQueueAction(PostQueueAction action, string? lastOutputPath)
    {
        if (action == PostQueueAction.OpenFolder)
        {
            var target = !string.IsNullOrWhiteSpace(lastOutputPath)
                ? lastOutputPath
                : _settingsService.Current.OutputDirectory;
            _shell.OpenInExplorer(target);
            return;
        }

        if (action is PostQueueAction.SleepPc or PostQueueAction.ShutdownPc)
        {
            StartPowerCountdown(action);
        }
    }

    public void StartPowerCountdown(PostQueueAction action)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            StopPowerTimer();
            _pendingPowerAction = action;
            PowerCountdownSeconds = 30;
            PowerCountdownProgress = 100;
            UpdatePowerCountdownTexts();
            IsPowerCountdownVisible = true;
            BringToForegroundRequested?.Invoke(this, EventArgs.Empty);

            _powerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _powerTimer.Tick += (_, _) =>
            {
                PowerCountdownSeconds--;
                PowerCountdownProgress = Math.Clamp(PowerCountdownSeconds / 30.0 * 100.0, 0, 100);
                UpdatePowerCountdownTexts();

                if (PowerCountdownSeconds <= 0)
                {
                    ExecutePowerActionNow();
                }
            };
            _powerTimer.Start();
        });
    }

    private void UpdatePowerCountdownTexts()
    {
        var loc = LocalizationService.Instance;
        var isSleep = _pendingPowerAction == PostQueueAction.SleepPc;
        PowerCountdownTitle = loc[isSleep ? "PowerModal_SleepTitle" : "PowerModal_ShutdownTitle"];
        PowerCountdownMessage = loc.Format(isSleep ? "PowerModal_SleepDesc" : "PowerModal_ShutdownDesc", Math.Max(0, PowerCountdownSeconds));
    }

    private void StopPowerTimer()
    {
        if (_powerTimer is not null)
        {
            _powerTimer.Stop();
            _powerTimer = null;
        }
    }

    [RelayCommand]
    private void CancelPowerCountdown()
    {
        StopPowerTimer();
        _pendingPowerAction = PostQueueAction.None;
        IsPowerCountdownVisible = false;
    }

    [RelayCommand]
    private void ExecutePowerActionNow()
    {
        var action = _pendingPowerAction;
        StopPowerTimer();
        _pendingPowerAction = PostQueueAction.None;
        IsPowerCountdownVisible = false;

        if (action == PostQueueAction.SleepPc)
            _shell.SleepComputer();
        else if (action == PostQueueAction.ShutdownPc)
            _shell.ShutdownComputer();
    }

    partial void OnIsAppUpdatePromptVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(HasAnyModalOpen));
        OnPropertyChanged(nameof(IsBackgroundInteractionEnabled));
    }

    partial void OnIsPowerCountdownVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(HasAnyModalOpen));
        OnPropertyChanged(nameof(IsBackgroundInteractionEnabled));
    }

    partial void OnIsMediaInspectorVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(HasAnyModalOpen));
        OnPropertyChanged(nameof(IsBackgroundInteractionEnabled));
    }

    public async Task SendFilesToConverterAsync(IEnumerable<string> paths)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (list.Count == 0)
            return;

        SelectedTabIndex = 3;
        await Converter.AddFilesAsync(list);
    }

    private async Task HandleToolsCaptureActionAsync(string actionId)
    {
        switch (actionId)
        {
            case "cap_region":
                await _captureCoordinator.StartRegionCaptureAsync();
                break;
            case "cap_record":
                await _captureCoordinator.StartScreenRecordingAsync();
                break;
            case "cap_color":
                await _captureCoordinator.StartColorPickerAsync();
                break;
            case "cap_ocr":
                await _captureCoordinator.StartInstantOcrAsync();
                break;
            case "cap_scroll":
                await _captureCoordinator.StartScrollingCaptureAsync();
                break;
            case "cap_delay":
                var delay = _settingsService.Current.Capture?.DefaultDelaySeconds ?? 3;
                await _captureCoordinator.StartDelayedCaptureAsync(delay);
                break;
        }
    }

    public async Task OpenMediaInspectorAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        _lastInspectedProbe = null;
        MediaInspectorTitle = System.IO.Path.GetFileName(filePath);
        MediaInspectorPath = filePath;
        MediaInspectorContainer = "—";
        MediaInspectorSize = "—";
        MediaInspectorDuration = "—";
        MediaInspectorResolution = "—";
        MediaInspectorFps = "—";
        MediaInspectorVideoCodec = "—";
        MediaInspectorColorSpace = "—";
        MediaInspectorAudio = "—";
        MediaInspectorAudioTags = string.Empty;
        MediaInspectorBitrate = "—";
        MediaInspectorIsHdr = false;
        MediaInspectorIsImage = LocalMediaConverterService.IsSupportedImageFile(filePath);
        MediaInspectorColorDepth = "—";
        MediaInspectorAlpha = "—";
        MediaInspectorFrames = "—";
        MediaInspectorExif = "—";
        MediaInspectorError = string.Empty;
        IsMediaInspectorLoading = true;
        IsMediaInspectorVisible = true;

        try
        {
            var probe = MediaInspectorIsImage
                ? await _imageService.ProbeImageAsync(filePath)
                : await _converterService.ProbeAsync(filePath);
            if (!IsMediaInspectorVisible)
                return;

            if (probe is null || !probe.IsValid)
            {
                MediaInspectorError = LocalizationService.Instance["Inspector_ProbeFailed"];
                return;
            }

            _lastInspectedProbe = probe;
            var loc = LocalizationService.Instance;
            MediaInspectorTitle = probe.FileName;
            MediaInspectorPath = probe.FilePath;
            MediaInspectorIsImage = probe.IsImage;
            MediaInspectorSize = ByteFormatter.FormatBytes(probe.FileSizeBytes);

            if (probe.IsImage)
            {
                MediaInspectorContainer = string.IsNullOrWhiteSpace(probe.ImageFormatName)
                    ? System.IO.Path.GetExtension(probe.FilePath).TrimStart('.').ToUpperInvariant()
                    : probe.ImageFormatName;
                MediaInspectorResolution = probe.Width is > 0 && probe.Height is > 0
                    ? $"{probe.Width} × {probe.Height}"
                    : "—";
                MediaInspectorColorDepth = probe.ColorDepth is > 0 ? $"{probe.ColorDepth}-bit" : "—";
                MediaInspectorAlpha = probe.HasAlpha.HasValue ? loc[probe.HasAlpha.Value ? "Common_Yes" : "Common_No"] : "—";
                MediaInspectorFrames = probe.FrameCount is > 0 ? probe.FrameCount.Value.ToString() : "1";
                MediaInspectorExif = probe.HasExif.HasValue ? loc[probe.HasExif.Value ? "Inspector_ExifPresent" : "Inspector_ExifNone"] : "—";
                MediaInspectorColorSpace = string.IsNullOrWhiteSpace(probe.ColorSpace) ? "—" : probe.ColorSpace;
                return;
            }

            MediaInspectorContainer = string.IsNullOrWhiteSpace(probe.ContainerFormat)
                ? System.IO.Path.GetExtension(probe.FilePath).TrimStart('.').ToUpperInvariant()
                : probe.ContainerFormat;
            MediaInspectorDuration = probe.DurationSeconds > 0
                ? ByteFormatter.FormatDuration(TimeSpan.FromSeconds(probe.DurationSeconds))
                : "—";
            MediaInspectorResolution = probe.HasVideo && probe.Width is > 0 && probe.Height is > 0
                ? $"{probe.Width} × {probe.Height}"
                : "—";
            MediaInspectorFps = MediaInspectorFormatter.FormatFpsSummary(probe);
            MediaInspectorVideoCodec = probe.HasVideo
                ? FormatSelectionEngine.NormalizeCodecDisplay(probe.VideoCodec) +
                  (string.IsNullOrWhiteSpace(probe.PixelFormat) ? string.Empty : $" · {probe.PixelFormat}")
                : "—";
            MediaInspectorColorSpace = MediaInspectorFormatter.FormatColorSummary(probe);
            MediaInspectorIsHdr = probe.IsHdr;
            MediaInspectorAudio = MediaInspectorFormatter.FormatAudioSummary(probe);
            MediaInspectorBitrate = MediaInspectorFormatter.FormatBitrateSummary(probe);

            if (probe.HasAudio && _audioMetadataService.SupportsTagging(probe.FilePath))
            {
                var tags = await Task.Run(() => _audioMetadataService.ReadTags(probe.FilePath));
                if (tags is not null && IsMediaInspectorVisible)
                {
                    var tagParts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(tags.Artist)) tagParts.Add(tags.Artist);
                    if (!string.IsNullOrWhiteSpace(tags.Album)) tagParts.Add(tags.Album);
                    if (tags.TrackNumber is > 0)
                        tagParts.Add(tags.TrackCount is > 0 ? $"#{tags.TrackNumber}/{tags.TrackCount}" : $"#{tags.TrackNumber}");
                    if (tags.Year is > 0) tagParts.Add(tags.Year.Value.ToString());
                    if (!string.IsNullOrWhiteSpace(tags.Genre)) tagParts.Add(tags.Genre);
                    MediaInspectorAudioTags = string.Join(" · ", tagParts);
                }
            }
        }
        catch
        {
            MediaInspectorError = LocalizationService.Instance["Inspector_ProbeFailed"];
        }
        finally
        {
            IsMediaInspectorLoading = false;
        }
    }

    [RelayCommand]
    private void CloseMediaInspector()
    {
        IsMediaInspectorVisible = false;
    }

    [RelayCommand]
    private void CopyMediaInspectorSummary()
    {
        if (_lastInspectedProbe is null)
            return;

        _shell.CopyTextSafely(MediaInspectorFormatter.FormatSummary(_lastInspectedProbe));
        ShowTransientNotice(LocalizationService.Instance["Inspector_SummaryCopied"]);
    }

    public void ShowTransientNotice(string message, bool isError = false)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            TransientNoticeMessage = message;
            IsTransientNoticeError = isError;

            _noticeTimer?.Stop();
            _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _noticeTimer.Tick += (_, _) =>
            {
                _noticeTimer.Stop();
                TransientNoticeMessage = string.Empty;
            };
            _noticeTimer.Start();
        });
    }

    public bool CancelPowerCountdownIfActive()
    {
        if (!IsPowerCountdownVisible && _powerTimer is null)
            return false;

        CancelPowerCountdown();
        return true;
    }

    private void UpdateCombinedTaskbarProgress()
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (Downloads.TaskbarProgressState != TaskbarItemProgressState.None)
            {
                WindowTaskbarProgressState = Downloads.TaskbarProgressState;
                WindowTaskbarProgressValue = Downloads.TaskbarProgressValue;
                return;
            }

            if (Converter.IsConverting)
            {
                if (Converter.IsOverallIndeterminate)
                {
                    WindowTaskbarProgressState = TaskbarItemProgressState.Indeterminate;
                    WindowTaskbarProgressValue = 0;
                }
                else
                {
                    WindowTaskbarProgressState = TaskbarItemProgressState.Normal;
                    WindowTaskbarProgressValue = Math.Clamp(Converter.OverallProgressPercent / 100.0, 0.01, 1.0);
                }
                return;
            }

            WindowTaskbarProgressState = TaskbarItemProgressState.None;
            WindowTaskbarProgressValue = 0;
        });
    }

    private void SetBanner(string message)
    {
        Application.Current?.Dispatcher.BeginInvoke(() => DependencyBannerMessage = message);
    }

    private void ConfigureRssAutoCheckTimer(int intervalMinutes)
    {
        _rssAutoCheckTimer?.Stop();
        _rssAutoCheckTimer = null;

        // Disabled by default (0 = manual on-demand checks only, zero background calls)
        if (intervalMinutes <= 0)
            return;

        _rssAutoCheckTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(Math.Clamp(intervalMinutes, 30, 1440))
        };
        _rssAutoCheckTimer.Tick += async (_, _) =>
        {
            try
            {
                var results = await _rssService.CheckAllAutoFeedsAsync();
                var totalNew = results.Sum(r => r.NewEpisodes.Count);
                if (totalNew > 0)
                {
                    await Home.RefreshPodcastsAsync();
                    var firstTitle = results.First(r => r.NewEpisodes.Count > 0).Feed.Title;
                    ShowTransientNotice(LocalizationService.Instance.Format("Rss_NewEpisodesNotice", totalNew, firstTitle));
                }
            }
            catch
            {
                // Non-fatal background check
            }
        };
        _rssAutoCheckTimer.Start();
    }

    [RelayCommand] private void NavigateHome() => SelectedTabIndex = 0;
    [RelayCommand] private void NavigateDownloads() => SelectedTabIndex = 1;
    [RelayCommand] private void NavigateHistory() => SelectedTabIndex = 2;
    [RelayCommand] private void NavigateConverter() => SelectedTabIndex = 3;
    [RelayCommand] private void NavigateTools() => SelectedTabIndex = 4;
    [RelayCommand] private void NavigateAutomations() => SelectedTabIndex = 5;
    [RelayCommand] private void NavigateSettings() => SelectedTabIndex = 6;
}
