using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Companion;
using UniversalVideoDownloader.Infrastructure.Dependencies;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed record AccentSwatch(string Name, string Value, string PreviewHex);

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settingsService;
    private readonly IDependencyManager _dependencyManager;
    private readonly IHardwareAccelerationDetector _hwDetector;
    private readonly IDownloadManager _downloadManager;
    private readonly IAppUpdateService _appUpdateService;
    private readonly CompanionBridgeServer _companionBridge;
    private readonly ThemeManager _themeManager;
    private readonly WindowsStartupService _startupService;
    private readonly ClipboardMonitorService _clipboardMonitor;
    private readonly ShellService _shell;
    private readonly IDiagnosticsLogger _logger;
    private bool _suppressSave;
    private DependencyStatus? _lastDepStatus;
    private HardwareEncoderCapabilities? _lastHwCaps;

    public event EventHandler<AppUpdateInfo>? AppUpdateAvailable;

    public string AppVersionDisplay => $"down2u v{_appUpdateService.CurrentVersion}";
    public string AppVersionShort => $"v{_appUpdateService.CurrentVersion}";

    [ObservableProperty] private string _selectedCategory = "general";

    // General
    [ObservableProperty] private string _language = "pt-BR";
    [ObservableProperty] private AppThemeMode _theme = AppThemeMode.System;
    [ObservableProperty] private string _accentColorHex = "System";
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _minimizeToTray = true;
    [ObservableProperty] private bool _enableNotifications = true;
    [ObservableProperty] private bool _enableClipboardMonitor;
    [ObservableProperty] private bool _clipboardAutoDownload;
    [ObservableProperty] private DownloadMode _clipboardAutoDownloadMode = DownloadMode.QuickMp4;
    [ObservableProperty] private bool _autoCheckAppUpdates = true;
    [ObservableProperty] private bool _enableBrowserCompanion = true;
    [ObservableProperty] private string _companionStatusText = string.Empty;
    [ObservableProperty] private bool _isCheckingAppUpdate;
    [ObservableProperty] private string _appUpdateCheckMessage = string.Empty;

    // Downloads
    [ObservableProperty] private string _outputDirectory = string.Empty;
    [ObservableProperty] private DownloadMode _defaultDownloadMode = DownloadMode.QuickMp4;
    [ObservableProperty] private VideoQualityPreset _defaultVideoQuality = VideoQualityPreset.Best;
    [ObservableProperty] private VideoContainer _defaultVideoContainer = VideoContainer.Mp4;
    [ObservableProperty] private AudioFormat _defaultAudioFormat = AudioFormat.Mp3;
    [ObservableProperty] private int _maxConcurrentDownloads = 3;
    [ObservableProperty] private int _speedLimitKbps;
    [ObservableProperty] private int _autoRetryAttempts = 2;
    [ObservableProperty] private string _maxConcurrentDownloadsText = "3";
    [ObservableProperty] private string _speedLimitKbpsText = "0";
    [ObservableProperty] private string _autoRetryAttemptsText = "2";
    [ObservableProperty] private bool _organizeByPlatform;
    [ObservableProperty] private string _filenameTemplate = "{title}";
    [ObservableProperty] private string _filenamePreview = string.Empty;
    [ObservableProperty] private DuplicateFilePolicy _duplicatePolicy = DuplicateFilePolicy.AutoRename;
    [ObservableProperty] private bool _autoDownloadSubtitles;
    [ObservableProperty] private string _subtitleLanguages = "pt,en,es";
    [ObservableProperty] private bool _embedSubtitles;
    [ObservableProperty] private bool _preserveMetadata = true;

    // Advanced
    [ObservableProperty] private string _customDependenciesDirectory = string.Empty;
    [ObservableProperty] private bool _autoCheckDependencyUpdates;
    [ObservableProperty] private string _conversionPreset = "medium";
    [ObservableProperty] private HardwareAccelerationMode _hardwareAcceleration = HardwareAccelerationMode.Auto;
    [ObservableProperty] private bool _preferRemuxOverRecode = true;

    // Dependency & Hardware status
    [ObservableProperty] private string _ytDlpVersionText = "—";
    [ObservableProperty] private string _ffmpegVersionText = "—";
    [ObservableProperty] private string _toolsLocationDisplay = string.Empty;
    [ObservableProperty] private string _hardwareInfoText = "—";
    [ObservableProperty] private bool _isUpdatingDependency;
    [ObservableProperty] private double _dependencyUpdatePercent;
    [ObservableProperty] private string _dependencyUpdateMessage = string.Empty;
    [ObservableProperty] private string _recentLogsText = string.Empty;

    public IReadOnlyList<FilterOption> LanguageOptions { get; } =
    [
        new("pt-BR", "Português (Brasil)"),
        new("en-US", "English"),
        new("es-ES", "Español")
    ];

    public IReadOnlyList<AppThemeMode> ThemeModes { get; } = Enum.GetValues<AppThemeMode>();
    public IReadOnlyList<DownloadMode> DownloadModes { get; } = [DownloadMode.QuickMp4, DownloadMode.Video, DownloadMode.AudioOnly];
    public IReadOnlyList<VideoQualityPreset> VideoQualities { get; } = Enum.GetValues<VideoQualityPreset>();
    public IReadOnlyList<VideoContainer> VideoContainers { get; } = Enum.GetValues<VideoContainer>();
    public IReadOnlyList<DuplicateFilePolicy> DuplicatePolicies { get; } = Enum.GetValues<DuplicateFilePolicy>();
    public IReadOnlyList<HardwareAccelerationMode> HardwareModes { get; } = Enum.GetValues<HardwareAccelerationMode>();
    public IReadOnlyList<string> ConversionPresets { get; } = ["fast", "medium", "slow"];

    public IReadOnlyList<AccentSwatch> AccentSwatches { get; } =
    [
        new("down2u Pastel Blue", "#A7CCF7", "#A7CCF7"),
        new("down2u Soft Lilac", "#D7C8F9", "#D7C8F9"),
        new("Windows", "System", "#0078D4"),
        new("Blue", "#3B82F6", "#3B82F6"),
        new("Teal", "#2DD4BF", "#2DD4BF"),
        new("Amber", "#F59E0B", "#F59E0B"),
        new("Rose", "#F472B6", "#F472B6")
    ];

    public bool IsGeneralTab => SelectedCategory == "general";
    public bool IsDownloadsTab => SelectedCategory == "downloads";
    public bool IsAdvancedTab => SelectedCategory == "advanced";

    public SettingsViewModel(
        ISettingsService settingsService,
        IDependencyManager dependencyManager,
        IHardwareAccelerationDetector hwDetector,
        IDownloadManager downloadManager,
        IAppUpdateService appUpdateService,
        CompanionBridgeServer companionBridge,
        ThemeManager themeManager,
        WindowsStartupService startupService,
        ClipboardMonitorService clipboardMonitor,
        ShellService shell,
        IDiagnosticsLogger logger)
    {
        _settingsService = settingsService;
        _dependencyManager = dependencyManager;
        _hwDetector = hwDetector;
        _downloadManager = downloadManager;
        _appUpdateService = appUpdateService;
        _companionBridge = companionBridge;
        _themeManager = themeManager;
        _startupService = startupService;
        _clipboardMonitor = clipboardMonitor;
        _shell = shell;
        _logger = logger;

        LoadFromModel(settingsService.Current);
        RefreshCompanionStatus();
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RefreshCompanionStatus();
            RefreshLocalizedDiagnosticsDisplay();
        };
    }

    public async Task InitializeDiagnosticsAsync()
    {
        var status = await _dependencyManager.GetStatusAsync();
        _lastDepStatus = status;
        _lastHwCaps = await _hwDetector.DetectAsync(status.FfmpegPath);
        await Application.Current.Dispatcher.InvokeAsync(RefreshLocalizedDiagnosticsDisplay);
        await RefreshLogsAsync();
    }

    private void RefreshLocalizedDiagnosticsDisplay()
    {
        var loc = LocalizationService.Instance;
        if (_lastDepStatus is { } status)
        {
            YtDlpVersionText = status.IsYtDlpReady ? status.YtDlpVersion! : loc["Settings_NotInstalled"];
            FfmpegVersionText = status.IsFfmpegReady
                ? $"FFmpeg {status.FfmpegVersion} / FFprobe {status.FfprobeVersion}"
                : loc["Settings_NotInstalled"];
            var dir = _dependencyManager.ResolveToolsDirectory();
            ToolsLocationDisplay = DependencyManager.HasUnverifiedBinariesInDirectory(CustomDependenciesDirectory)
                ? $"{dir} — {loc["Settings_CustomBinsUnverified"]}"
                : dir;
        }

        if (_lastHwCaps is { } hw)
        {
            var gpuList = hw.DetectedGpus.Count > 0 ? string.Join(", ", hw.DetectedGpus) : "CPU";
            var encoders = new List<string>();
            if (hw.HasNvidiaNvenc) encoders.Add("NVENC");
            if (hw.HasAmdAmf) encoders.Add("AMF");
            if (hw.HasIntelQsv) encoders.Add("QSV");
            var encSummary = encoders.Count > 0 ? string.Join(", ", encoders) : loc["Settings_CpuOnly"];
            HardwareInfoText = $"{gpuList} ({encSummary})";
        }
    }

    private void LoadFromModel(AppSettings s)
    {
        _suppressSave = true;
        try
        {
            Language = s.Language;
            Theme = s.Theme;
            AccentColorHex = s.AccentColorHex;
            StartWithWindows = _startupService.IsEnabled();
            MinimizeToTray = s.MinimizeToTray;
            EnableNotifications = s.EnableNotifications;
            EnableClipboardMonitor = s.EnableClipboardMonitor;
            ClipboardAutoDownload = s.ClipboardAutoDownload;
            ClipboardAutoDownloadMode = s.ClipboardAutoDownloadMode;
            AutoCheckAppUpdates = s.AutoCheckAppUpdates;
            EnableBrowserCompanion = s.EnableBrowserCompanion;

            OutputDirectory = s.OutputDirectory;
            DefaultDownloadMode = s.DefaultDownloadMode;
            DefaultVideoQuality = s.DefaultVideoQuality;
            DefaultVideoContainer = s.DefaultVideoContainer;
            DefaultAudioFormat = s.DefaultAudioFormat;
            MaxConcurrentDownloads = Math.Clamp(s.MaxConcurrentDownloads, 1, 10);
            SpeedLimitKbps = Math.Max(0, s.SpeedLimitKbps);
            AutoRetryAttempts = Math.Clamp(s.AutoRetryAttempts, 0, 5);
            MaxConcurrentDownloadsText = MaxConcurrentDownloads.ToString();
            SpeedLimitKbpsText = SpeedLimitKbps.ToString();
            AutoRetryAttemptsText = AutoRetryAttempts.ToString();
            OrganizeByPlatform = s.OrganizeByPlatform;
            FilenameTemplate = s.FilenameTemplate;
            DuplicatePolicy = s.DuplicatePolicy;
            AutoDownloadSubtitles = s.AutoDownloadSubtitles;
            SubtitleLanguages = s.SubtitleLanguages;
            EmbedSubtitles = s.EmbedSubtitles;
            PreserveMetadata = s.PreserveMetadata;

            CustomDependenciesDirectory = s.CustomDependenciesDirectory;
            AutoCheckDependencyUpdates = s.AutoCheckDependencyUpdates;
            ConversionPreset = s.ConversionPreset;
            HardwareAcceleration = s.HardwareAcceleration;
            PreferRemuxOverRecode = s.PreferRemuxOverRecode;

            UpdateFilenamePreview();
        }
        finally
        {
            _suppressSave = false;
        }
    }

    partial void OnSelectedCategoryChanged(string value)
    {
        OnPropertyChanged(nameof(IsGeneralTab));
        OnPropertyChanged(nameof(IsDownloadsTab));
        OnPropertyChanged(nameof(IsAdvancedTab));
        if (value == "advanced")
            _ = RefreshLogsAsync();
    }

    partial void OnLanguageChanged(string value)
    {
        LocalizationService.Instance.SetLanguage(value);
        PersistSettings();
    }

    partial void OnThemeChanged(AppThemeMode value)
    {
        _themeManager.ApplyTheme(value, AccentColorHex, Application.Current.MainWindow);
        PersistSettings();
    }

    partial void OnAccentColorHexChanged(string value)
    {
        _themeManager.ApplyTheme(Theme, value, Application.Current.MainWindow);
        PersistSettings();
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (!_suppressSave)
            _startupService.SetEnabled(value);
        PersistSettings();
    }

    partial void OnMinimizeToTrayChanged(bool value) => PersistSettings();
    partial void OnEnableNotificationsChanged(bool value) => PersistSettings();

    partial void OnEnableClipboardMonitorChanged(bool value)
    {
        _clipboardMonitor.SetEnabled(value);
        PersistSettings();
    }

    partial void OnClipboardAutoDownloadChanged(bool value) => PersistSettings();
    partial void OnClipboardAutoDownloadModeChanged(DownloadMode value) => PersistSettings();
    partial void OnAutoCheckAppUpdatesChanged(bool value) => PersistSettings();

    partial void OnEnableBrowserCompanionChanged(bool value)
    {
        if (!_suppressSave)
        {
            if (value)
                _companionBridge.Start(_settingsService.Current.BrowserCompanionPort);
            else
                _companionBridge.Stop();
            RefreshCompanionStatus();
        }
        PersistSettings();
    }

    private void RefreshCompanionStatus()
    {
        CompanionStatusText = _companionBridge.IsRunning
            ? $"127.0.0.1:{_companionBridge.Port}"
            : LocalizationService.Instance["Settings_CompanionOffline"];
    }
    partial void OnOutputDirectoryChanged(string value) => PersistSettings();
    partial void OnDefaultDownloadModeChanged(DownloadMode value) => PersistSettings();
    partial void OnDefaultVideoQualityChanged(VideoQualityPreset value) => PersistSettings();
    partial void OnDefaultVideoContainerChanged(VideoContainer value) => PersistSettings();
    partial void OnDefaultAudioFormatChanged(AudioFormat value) => PersistSettings();
    partial void OnMaxConcurrentDownloadsChanged(int value) => PersistSettings();
    partial void OnSpeedLimitKbpsChanged(int value) => PersistSettings();
    partial void OnAutoRetryAttemptsChanged(int value) => PersistSettings();

    partial void OnMaxConcurrentDownloadsTextChanged(string value)
    {
        if (_suppressSave || string.IsNullOrWhiteSpace(value)) return;
        if (int.TryParse(value.Trim(), out var parsed))
        {
            var clamped = Math.Clamp(parsed, 1, 10);
            MaxConcurrentDownloads = clamped;
            if (clamped != parsed)
            {
                _suppressSave = true;
                MaxConcurrentDownloadsText = clamped.ToString();
                _suppressSave = false;
            }
        }
    }

    partial void OnSpeedLimitKbpsTextChanged(string value)
    {
        if (_suppressSave || string.IsNullOrWhiteSpace(value)) return;
        if (int.TryParse(value.Trim(), out var parsed))
        {
            var clamped = Math.Max(0, parsed);
            SpeedLimitKbps = clamped;
            if (clamped != parsed)
            {
                _suppressSave = true;
                SpeedLimitKbpsText = clamped.ToString();
                _suppressSave = false;
            }
        }
    }

    partial void OnAutoRetryAttemptsTextChanged(string value)
    {
        if (_suppressSave || string.IsNullOrWhiteSpace(value)) return;
        if (int.TryParse(value.Trim(), out var parsed))
        {
            var clamped = Math.Clamp(parsed, 0, 5);
            AutoRetryAttempts = clamped;
            if (clamped != parsed)
            {
                _suppressSave = true;
                AutoRetryAttemptsText = clamped.ToString();
                _suppressSave = false;
            }
        }
    }

    public void NormalizeNumericInputs()
    {
        _suppressSave = true;
        try
        {
            MaxConcurrentDownloadsText = MaxConcurrentDownloads.ToString();
            SpeedLimitKbpsText = SpeedLimitKbps.ToString();
            AutoRetryAttemptsText = AutoRetryAttempts.ToString();
        }
        finally
        {
            _suppressSave = false;
        }
    }
    partial void OnOrganizeByPlatformChanged(bool value) => PersistSettings();
    partial void OnDuplicatePolicyChanged(DuplicateFilePolicy value) => PersistSettings();
    partial void OnAutoDownloadSubtitlesChanged(bool value) => PersistSettings();
    partial void OnSubtitleLanguagesChanged(string value) => PersistSettings();
    partial void OnEmbedSubtitlesChanged(bool value) => PersistSettings();
    partial void OnPreserveMetadataChanged(bool value) => PersistSettings();
    partial void OnCustomDependenciesDirectoryChanged(string value) => PersistSettings();
    partial void OnAutoCheckDependencyUpdatesChanged(bool value) => PersistSettings();
    partial void OnConversionPresetChanged(string value) => PersistSettings();
    partial void OnHardwareAccelerationChanged(HardwareAccelerationMode value) => PersistSettings();
    partial void OnPreferRemuxOverRecodeChanged(bool value) => PersistSettings();

    partial void OnFilenameTemplateChanged(string value)
    {
        UpdateFilenamePreview();
        PersistSettings();
    }

    private void UpdateFilenamePreview()
    {
        var sample = FilenameSanitizer.BuildBaseFileName(
            FilenameTemplate,
            "Sample Video Title",
            "Creator",
            "YouTube",
            "1080p",
            "abc123",
            "2026-12-03");
        FilenamePreview = $"{sample}.mp4";
    }

    private void PersistSettings()
    {
        if (_suppressSave) return;

        var s = _settingsService.Current;
        s.Language = Language;
        s.Theme = Theme;
        s.AccentColorHex = AccentColorHex;
        s.StartWithWindows = StartWithWindows;
        s.MinimizeToTray = MinimizeToTray;
        s.EnableNotifications = EnableNotifications;
        s.EnableClipboardMonitor = EnableClipboardMonitor;
        s.ClipboardAutoDownload = ClipboardAutoDownload;
        s.ClipboardAutoDownloadMode = ClipboardAutoDownloadMode;
        s.AutoCheckAppUpdates = AutoCheckAppUpdates;
        s.EnableBrowserCompanion = EnableBrowserCompanion;

        s.OutputDirectory = OutputDirectory;
        s.DefaultDownloadMode = DefaultDownloadMode;
        s.DefaultVideoQuality = DefaultVideoQuality;
        s.DefaultVideoContainer = DefaultVideoContainer;
        s.DefaultAudioFormat = DefaultAudioFormat;
        s.MaxConcurrentDownloads = Math.Clamp(MaxConcurrentDownloads, 1, 10);
        s.SpeedLimitKbps = Math.Max(0, SpeedLimitKbps);
        s.AutoRetryAttempts = Math.Clamp(AutoRetryAttempts, 0, 5);
        s.OrganizeByPlatform = OrganizeByPlatform;
        s.FilenameTemplate = FilenameTemplate;
        s.DuplicatePolicy = DuplicatePolicy;
        s.AutoDownloadSubtitles = AutoDownloadSubtitles;
        s.SubtitleLanguages = SubtitleLanguages;
        s.EmbedSubtitles = EmbedSubtitles;
        s.PreserveMetadata = PreserveMetadata;

        s.CustomDependenciesDirectory = CustomDependenciesDirectory;
        s.AutoCheckDependencyUpdates = AutoCheckDependencyUpdates;
        s.ConversionPreset = ConversionPreset;
        s.HardwareAcceleration = HardwareAcceleration;
        s.PreferRemuxOverRecode = PreferRemuxOverRecode;

        _downloadManager.ApplySettings(s);
        _ = _settingsService.SaveAsync(s);
    }

    [RelayCommand] private void SelectCategory(string category) => SelectedCategory = category;
    [RelayCommand] private void SelectAccent(string value) => AccentColorHex = value;

    [RelayCommand]
    private void BrowseOutputDirectory()
    {
        var picked = _shell.PickFolder(OutputDirectory, LocalizationService.Instance["Settings_OutputDir"]);
        if (!string.IsNullOrWhiteSpace(picked))
            OutputDirectory = picked;
    }

    [RelayCommand]
    private void OpenOutputDirectory()
    {
        var dir = string.IsNullOrWhiteSpace(OutputDirectory)
            ? AppSettings.GetDefaultDownloadsFolder()
            : OutputDirectory;
        _shell.OpenDirectory(dir);
    }

    [RelayCommand]
    private void BrowseCustomDependenciesDirectory()
    {
        var picked = _shell.PickFolder(CustomDependenciesDirectory, LocalizationService.Instance["Settings_DepsLocation"]);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            CustomDependenciesDirectory = picked;
            _ = InitializeDiagnosticsAsync();
        }
    }

    [RelayCommand]
    private async Task CheckDependencyUpdatesAsync()
    {
        if (IsUpdatingDependency) return;
        var loc = LocalizationService.Instance;
        IsUpdatingDependency = true;
        DependencyUpdatePercent = 20;
        DependencyUpdateMessage = loc["Settings_CheckingDeps"];
        try
        {
            var status = await _dependencyManager.CheckForUpdatesAsync();
            _lastDepStatus = status;
            RefreshLocalizedDiagnosticsDisplay();
            DependencyUpdatePercent = 100;
            DependencyUpdateMessage = status.IsUpdateAvailable
                ? loc.Format("Settings_DepAvailable", status.LatestYtDlpVersion ?? "", status.YtDlpVersion ?? loc["Settings_None"])
                : loc.Format("Settings_DepUpToDate", status.YtDlpVersion ?? loc["Settings_Unknown"]);
        }
        finally
        {
            IsUpdatingDependency = false;
        }
    }

    [RelayCommand]
    private async Task UpdateYtDlpAsync()
    {
        if (IsUpdatingDependency) return;
        var loc = LocalizationService.Instance;
        IsUpdatingDependency = true;
        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            DependencyUpdatePercent = p.Percent;
            DependencyUpdateMessage = p.Message;
        });

        try
        {
            var ok = await _dependencyManager.EnsureYtDlpAsync(progress, forceUpdate: true);
            await InitializeDiagnosticsAsync();
            DependencyUpdateMessage = loc[ok ? "Settings_YtDlpUpdatedOk" : "Settings_YtDlpUpdatedFail"];
        }
        finally
        {
            IsUpdatingDependency = false;
        }
    }

    [RelayCommand]
    private async Task UpdateFfmpegAsync()
    {
        if (IsUpdatingDependency) return;
        var loc = LocalizationService.Instance;
        IsUpdatingDependency = true;
        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            DependencyUpdatePercent = p.Percent;
            DependencyUpdateMessage = p.Message;
        });

        try
        {
            var ok = await _dependencyManager.EnsureFfmpegAsync(progress, forceUpdate: true);
            await InitializeDiagnosticsAsync();
            DependencyUpdateMessage = loc[ok ? "Settings_FfmpegUpdatedOk" : "Settings_FfmpegUpdatedFail"];
        }
        finally
        {
            IsUpdatingDependency = false;
        }
    }

    [RelayCommand]
    private async Task CheckAppUpdateAsync()
    {
        if (IsCheckingAppUpdate) return;
        IsCheckingAppUpdate = true;
        var loc = LocalizationService.Instance;
        AppUpdateCheckMessage = loc["Settings_CheckingAppUpdate"];
        try
        {
            var info = await _appUpdateService.CheckForUpdateAsync();
            if (info.IsUpdateAvailable)
            {
                AppUpdateCheckMessage = loc.Format("Settings_AppUpdateFound", info.LatestVersion);
                AppUpdateAvailable?.Invoke(this, info);
            }
            else
            {
                AppUpdateCheckMessage = loc.Format("Settings_AppUpToDate", info.CurrentVersion);
            }
        }
        finally
        {
            IsCheckingAppUpdate = false;
        }
    }

    [RelayCommand]
    private void OpenGitHub() => _shell.OpenUrl(_appUpdateService.RepositoryUrl);

    [RelayCommand]
    private void OpenExtensionFolder()
    {
        var extDir = ResolveExtensionDirectory();
        if (!string.IsNullOrWhiteSpace(extDir))
        {
            _shell.OpenInExplorer(extDir);
        }
        else
        {
            _shell.OpenUrl($"{_appUpdateService.RepositoryUrl}/tree/main/extension");
        }
    }

    private static string? ResolveExtensionDirectory()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "extension");
        if (Directory.Exists(bundled))
            return bundled;

        // Walk up during local development builds
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 7 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "extension");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    [RelayCommand]
    private void OpenLogsFolder() => _shell.OpenInExplorer(_logger.LogDirectory);

    [RelayCommand]
    private async Task RefreshLogsAsync()
    {
        var text = await _logger.ReadRecentLogsAsync(180);
        await Application.Current.Dispatcher.InvokeAsync(() => RecentLogsText = text);
    }

    [RelayCommand]
    private async Task RestoreDefaultsAsync()
    {
        var loc = LocalizationService.Instance;
        var result = MessageBox.Show(
            loc["Settings_RestoreConfirm"],
            loc["Settings_RestoreDefaults"],
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes) return;

        var defaults = await _settingsService.ResetToDefaultsAsync();
        LoadFromModel(defaults);
        LocalizationService.Instance.SetLanguage(defaults.Language);
        _themeManager.ApplyTheme(defaults.Theme, defaults.AccentColorHex, Application.Current.MainWindow);
        _startupService.SetEnabled(defaults.StartWithWindows);
        _clipboardMonitor.SetEnabled(defaults.EnableClipboardMonitor);
        if (defaults.EnableBrowserCompanion)
            _companionBridge.Start(defaults.BrowserCompanionPort);
        else
            _companionBridge.Stop();
        RefreshCompanionStatus();
        _downloadManager.ApplySettings(defaults);
    }
}
