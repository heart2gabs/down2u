using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly ISettingsService _settingsService;
    private readonly IDownloadManager _downloadManager;
    private readonly IDependencyManager _dependencyManager;
    private readonly NotificationService _notifications;
    private readonly ShellService _shell;

    public HomeViewModel Home { get; }
    public DownloadsViewModel Downloads { get; }
    public HistoryViewModel History { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _isCompactSidebar;
    [ObservableProperty] private string _dependencyBannerMessage = string.Empty;

    public bool IsHomeSelected => SelectedTabIndex == 0;
    public bool IsDownloadsSelected => SelectedTabIndex == 1;
    public bool IsHistorySelected => SelectedTabIndex == 2;
    public bool IsSettingsSelected => SelectedTabIndex == 3;

    public MainViewModel(
        HomeViewModel home,
        DownloadsViewModel downloads,
        HistoryViewModel history,
        SettingsViewModel settings,
        ISettingsService settingsService,
        IDownloadManager downloadManager,
        IDependencyManager dependencyManager,
        NotificationService notifications,
        ShellService shell)
    {
        Home = home;
        Downloads = downloads;
        History = history;
        Settings = settings;
        _settingsService = settingsService;
        _downloadManager = downloadManager;
        _dependencyManager = dependencyManager;
        _notifications = notifications;
        _shell = shell;

        Home.NavigateToDownloadsRequested += (_, _) => SelectedTabIndex = 1;
        History.RedownloadRequested += async (_, url) =>
        {
            SelectedTabIndex = 0;
            await Home.AnalyzeUrlExternalAsync(url);
        };

        _downloadManager.JobCompleted += (_, job) =>
        {
            _notifications.ShowDownloadCompleted(job.FileName, job.OutputFilePath);
            _ = History.RefreshAsync();
        };

        _downloadManager.JobFailed += (_, job) =>
        {
            var reason = string.IsNullOrWhiteSpace(job.ErrorMessage)
                ? LocalizationService.Instance["Error_Unknown"]
                : LocalizationService.Instance[job.ErrorMessage];
            _notifications.ShowDownloadFailed(job.Title, reason);
        };
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsHomeSelected));
        OnPropertyChanged(nameof(IsDownloadsSelected));
        OnPropertyChanged(nameof(IsHistorySelected));
        OnPropertyChanged(nameof(IsSettingsSelected));

        if (value == 2)
            _ = History.RefreshAsync();
        else if (value == 3)
            _ = Settings.InitializeDiagnosticsAsync();
    }

    public async Task InitializeAsync()
    {
        await _downloadManager.InitializeAndRestoreQueueAsync();
        Downloads.LoadInitialSnapshot();
        await History.RefreshAsync();
        await Home.RefreshRecentDownloadsAsync();

        // Check dependencies asynchronously in background so startup stays instantaneous
        _ = Task.Run(async () =>
        {
            var status = await _dependencyManager.GetStatusAsync();
            if (!status.IsYtDlpReady)
            {
                SetBanner("Downloading official yt-dlp extractor...");
                await _dependencyManager.EnsureYtDlpAsync();
            }

            if (!status.IsFfmpegReady)
            {
                SetBanner("Downloading official FFmpeg & FFprobe...");
                await _dependencyManager.EnsureFfmpegAsync();
            }

            if (_settingsService.Current.AutoCheckDependencyUpdates)
            {
                var updated = await _dependencyManager.CheckForUpdatesAsync();
                if (updated.IsUpdateAvailable)
                {
                    SetBanner($"Updating yt-dlp to {updated.LatestYtDlpVersion}...");
                    await _dependencyManager.EnsureYtDlpAsync(forceUpdate: true);
                }
            }

            SetBanner(string.Empty);
            await Settings.InitializeDiagnosticsAsync();
        });
    }

    public async Task HandleClipboardDetectedAsync(Uri uri, PlatformDescriptor platform)
    {
        if (_settingsService.Current.ClipboardAutoDownload)
        {
            await Home.QuickDownloadExternalAsync(uri.AbsoluteUri);
            _notifications.ShowClipboardLinkDetected(platform.DisplayName, uri.AbsoluteUri);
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

    private void SetBanner(string message)
    {
        Application.Current?.Dispatcher.BeginInvoke(() => DependencyBannerMessage = message);
    }

    [RelayCommand] private void NavigateHome() => SelectedTabIndex = 0;
    [RelayCommand] private void NavigateDownloads() => SelectedTabIndex = 1;
    [RelayCommand] private void NavigateHistory() => SelectedTabIndex = 2;
    [RelayCommand] private void NavigateSettings() => SelectedTabIndex = 3;
}
