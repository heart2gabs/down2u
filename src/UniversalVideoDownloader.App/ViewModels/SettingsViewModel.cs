using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Converters;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Companion;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Storage;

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
    private readonly AppPaths _paths;
    private bool _suppressSave;
    private DependencyStatus? _lastDepStatus;
    private HardwareEncoderCapabilities? _lastHwCaps;
    private CacheUsageInfo? _lastCacheUsage;

    public event EventHandler<AppUpdateInfo>? AppUpdateAvailable;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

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
    [ObservableProperty] private bool _enableExplorerContextMenu;
    [ObservableProperty] private string _companionStatusText = string.Empty;
    [ObservableProperty] private bool _isCheckingAppUpdate;
    [ObservableProperty] private string _appUpdateCheckMessage = string.Empty;

    // Downloads
    [ObservableProperty] private string _outputDirectory = string.Empty;
    [ObservableProperty] private string _outputDriveFreeSpaceText = string.Empty;
    [ObservableProperty] private DownloadMode _defaultDownloadMode = DownloadMode.QuickMp4;
    [ObservableProperty] private VideoQualityPreset _defaultVideoQuality = VideoQualityPreset.Best;
    [ObservableProperty] private VideoContainer _defaultVideoContainer = VideoContainer.Mp4;
    [ObservableProperty] private AudioFormat _defaultAudioFormat = AudioFormat.Mp3;
    [ObservableProperty] private string _preferredAudioLanguage = "original";
    [ObservableProperty] private bool _embedAudioCoverArt;
    [ObservableProperty] private bool _createPlaylistSubfolder;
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

    // Images & Galleries Defaults (v2.1)
    [ObservableProperty] private ImageFormat _defaultImageFormat = ImageFormat.Original;
    [ObservableProperty] private int _defaultImageQuality = 90;
    [ObservableProperty] private bool _preserveImageMetadata = true;
    [ObservableProperty] private bool _organizeByAuthor;
    [ObservableProperty] private bool _organizeByAlbum;
    [ObservableProperty] private bool _organizeByDate;
    [ObservableProperty] private bool _exportGalleryAsZip;
    [ObservableProperty] private bool _keepFilesAfterZip = true;

    // Audio & Podcasts Defaults (v2.2)
    [ObservableProperty] private bool _audioPreserveOriginalQuality = true;
    [ObservableProperty] private string _defaultAudioSampleRateKey = "0";
    [ObservableProperty] private string _defaultAudioChannelsKey = "0";
    [ObservableProperty] private string _defaultLoudnessTargetKey = "-14";
    [ObservableProperty] private bool _normalizeDownloadedAudio;
    [ObservableProperty] private bool _saveLyricsWhenAvailable;
    [ObservableProperty] private string _rssAutoCheckIntervalKey = "0";

    // Advanced
    [ObservableProperty] private string _customDependenciesDirectory = string.Empty;
    [ObservableProperty] private bool _autoCheckDependencyUpdates;
    [ObservableProperty] private string _conversionPreset = "medium";
    [ObservableProperty] private HardwareAccelerationMode _hardwareAcceleration = HardwareAccelerationMode.Auto;
    [ObservableProperty] private bool _preferRemuxOverRecode = true;

    // Dependency & Hardware status
    [ObservableProperty] private string _ytDlpVersionText = "—";
    [ObservableProperty] private string _ffmpegVersionText = "—";
    [ObservableProperty] private string _galleryDlVersionText = "—";
    [ObservableProperty] private bool _isGalleryDlInstalled;
    [ObservableProperty] private string _toolsLocationDisplay = string.Empty;
    [ObservableProperty] private string _hardwareInfoText = "—";
    [ObservableProperty] private bool _isUpdatingDependency;
    [ObservableProperty] private double _dependencyUpdatePercent;
    [ObservableProperty] private string _dependencyUpdateMessage = string.Empty;
    [ObservableProperty] private string _recentLogsText = string.Empty;
    [ObservableProperty] private string _cacheUsageText = "—";
    [ObservableProperty] private bool _isCleaningCache;
    [ObservableProperty] private string _cacheStatusMessage = string.Empty;
    [ObservableProperty] private string _settingsBackupMessage = string.Empty;
    [ObservableProperty] private bool _includeProfilesInBackup = true;

    public ObservableCollection<FilterOption> PreferredAudioLanguageOptions { get; } = [];
    public ObservableCollection<FilterOption> AudioSampleRateOptions { get; } = [];
    public ObservableCollection<FilterOption> AudioChannelOptions { get; } = [];
    public ObservableCollection<FilterOption> LoudnessTargetOptions { get; } = [];
    public ObservableCollection<FilterOption> RssAutoCheckIntervalOptions { get; } = [];
    public IReadOnlyList<AudioFormat> AudioFormats { get; } = Enum.GetValues<AudioFormat>();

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
    public IReadOnlyList<ImageFormat> DefaultImageFormats { get; } =
        [ImageFormat.Original, ImageFormat.Jpg, ImageFormat.Png, ImageFormat.WebP, ImageFormat.Avif];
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
        IDiagnosticsLogger logger,
        AppPaths paths)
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
        _paths = paths;

        RebuildPreferredAudioLanguageOptions();
        RebuildAudioDefaultsOptions();
        LoadFromModel(settingsService.Current);
        RefreshCompanionStatus();
        UpdateOutputDriveFreeSpace();

        _settingsService.SettingsChanged += (_, s) =>
        {
            var disp = Application.Current?.Dispatcher;
            void SyncExternal()
            {
                if (_suppressSave) return;
                if (SpeedLimitKbps != s.SpeedLimitKbps)
                {
                    _suppressSave = true;
                    try
                    {
                        SpeedLimitKbps = s.SpeedLimitKbps;
                        SpeedLimitKbpsText = s.SpeedLimitKbps.ToString();
                    }
                    finally
                    {
                        _suppressSave = false;
                    }
                }
            }

            if (disp is null || disp.CheckAccess()) SyncExternal();
            else disp.BeginInvoke(SyncExternal);
        };

        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RebuildPreferredAudioLanguageOptions();
            RebuildAudioDefaultsOptions();
            RefreshCompanionStatus();
            RefreshLocalizedDiagnosticsDisplay();
            UpdateOutputDriveFreeSpace();
            RefreshCacheUsageDisplay();
            if (EnableExplorerContextMenu)
                _startupService.SetExplorerContextMenuEnabled(true);
        };
    }

    private void RebuildPreferredAudioLanguageOptions()
    {
        var current = PreferredAudioLanguage;
        var prevSuppress = _suppressSave;
        _suppressSave = true;
        try
        {
            var loc = LocalizationService.Instance;
            PreferredAudioLanguageOptions.Clear();
            PreferredAudioLanguageOptions.Add(new("original", loc["Settings_AudioLangOriginal"]));
            PreferredAudioLanguageOptions.Add(new("auto", loc["Settings_AudioLangAuto"]));
            PreferredAudioLanguageOptions.Add(new("pt", "Português (pt)"));
            PreferredAudioLanguageOptions.Add(new("en", "English (en)"));
            PreferredAudioLanguageOptions.Add(new("es", "Español (es)"));
            PreferredAudioLanguageOptions.Add(new("ja", "日本語 (ja)"));
            PreferredAudioLanguageOptions.Add(new("fr", "Français (fr)"));
            PreferredAudioLanguageOptions.Add(new("de", "Deutsch (de)"));
            PreferredAudioLanguageOptions.Add(new("it", "Italiano (it)"));

            if (!string.IsNullOrWhiteSpace(current) &&
                !PreferredAudioLanguageOptions.Any(o => o.Value.Equals(current, StringComparison.OrdinalIgnoreCase)))
            {
                PreferredAudioLanguageOptions.Add(new(current, $"{FormatSelectionEngine.GetLanguageDisplayName(current)} ({current})"));
            }

            PreferredAudioLanguage = string.IsNullOrWhiteSpace(current) ? "original" : current;
        }
        finally
        {
            _suppressSave = prevSuppress;
        }
    }

    private void RebuildAudioDefaultsOptions()
    {
        var curSr = DefaultAudioSampleRateKey;
        var curCh = DefaultAudioChannelsKey;
        var curLufs = DefaultLoudnessTargetKey;
        var curRss = RssAutoCheckIntervalKey;
        var prevSuppress = _suppressSave;
        _suppressSave = true;
        try
        {
            var loc = LocalizationService.Instance;
            AudioSampleRateOptions.Clear();
            AudioSampleRateOptions.Add(new("0", loc["Audio_SampleRateOriginal"]));
            AudioSampleRateOptions.Add(new("44100", "44.1 kHz"));
            AudioSampleRateOptions.Add(new("48000", "48 kHz"));

            AudioChannelOptions.Clear();
            AudioChannelOptions.Add(new("0", loc["Audio_ChannelsOriginal"]));
            AudioChannelOptions.Add(new("2", loc["Audio_ChannelsStereo"]));
            AudioChannelOptions.Add(new("1", loc["Audio_ChannelsMono"]));

            LoudnessTargetOptions.Clear();
            LoudnessTargetOptions.Add(new("-14", loc["Audio_Lufs14"]));
            LoudnessTargetOptions.Add(new("-16", loc["Audio_Lufs16"]));
            LoudnessTargetOptions.Add(new("-23", loc["Audio_Lufs23"]));

            RssAutoCheckIntervalOptions.Clear();
            RssAutoCheckIntervalOptions.Add(new("0", loc["Settings_RssIntervalManual"]));
            RssAutoCheckIntervalOptions.Add(new("30", loc["Settings_RssInterval30m"]));
            RssAutoCheckIntervalOptions.Add(new("60", loc["Settings_RssInterval1h"]));
            RssAutoCheckIntervalOptions.Add(new("180", loc["Settings_RssInterval3h"]));
            RssAutoCheckIntervalOptions.Add(new("360", loc["Settings_RssInterval6h"]));
            RssAutoCheckIntervalOptions.Add(new("720", loc["Settings_RssInterval12h"]));
            RssAutoCheckIntervalOptions.Add(new("1440", loc["Settings_RssInterval24h"]));

            DefaultAudioSampleRateKey = string.IsNullOrWhiteSpace(curSr) ? "0" : curSr;
            DefaultAudioChannelsKey = string.IsNullOrWhiteSpace(curCh) ? "0" : curCh;
            DefaultLoudnessTargetKey = string.IsNullOrWhiteSpace(curLufs) ? "-14" : curLufs;
            RssAutoCheckIntervalKey = string.IsNullOrWhiteSpace(curRss) ? "0" : curRss;
        }
        finally
        {
            _suppressSave = prevSuppress;
        }
    }

    public async Task InitializeDiagnosticsAsync()
    {
        var status = await _dependencyManager.GetStatusAsync();
        _lastDepStatus = status;
        _lastHwCaps = await _hwDetector.DetectAsync(status.FfmpegPath);
        _lastCacheUsage = await Task.Run(() => StorageMaintenanceService.CalculateCacheUsage(_paths, _logger.CurrentLogFilePath));
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            RefreshLocalizedDiagnosticsDisplay();
            RefreshCacheUsageDisplay();
            UpdateOutputDriveFreeSpace();
        });
        await RefreshLogsAsync();
    }

    private void RefreshCacheUsageDisplay()
    {
        if (_lastCacheUsage is not { } usage)
            return;

        CacheUsageText = LocalizationService.Instance.Format(
            "Settings_CacheUsageFormat",
            ByteFormatter.FormatBytes(usage.TotalBytes),
            usage.FileCount);
    }

    private void UpdateOutputDriveFreeSpace()
    {
        var dir = string.IsNullOrWhiteSpace(OutputDirectory)
            ? AppSettings.GetDefaultDownloadsFolder()
            : OutputDirectory;
        var info = StorageMaintenanceService.GetDriveFreeSpace(dir);
        OutputDriveFreeSpaceText = info is not null
            ? LocalizationService.Instance.Format("Storage_FreeSpaceShort", ByteFormatter.FormatBytes(info.AvailableBytes), info.DriveName)
            : string.Empty;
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
            IsGalleryDlInstalled = status.IsGalleryDlReady;
            GalleryDlVersionText = status.IsGalleryDlReady
                ? status.GalleryDlVersion!
                : loc["Settings_OptionalNotInstalled"];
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
            EnableExplorerContextMenu = s.EnableExplorerContextMenu || _startupService.IsExplorerContextMenuEnabled();

            OutputDirectory = s.OutputDirectory;
            DefaultDownloadMode = s.DefaultDownloadMode;
            DefaultVideoQuality = s.DefaultVideoQuality;
            DefaultVideoContainer = s.DefaultVideoContainer;
            DefaultAudioFormat = s.DefaultAudioFormat;
            PreferredAudioLanguage = string.IsNullOrWhiteSpace(s.PreferredAudioLanguage) ? "original" : s.PreferredAudioLanguage;
            EmbedAudioCoverArt = s.EmbedAudioCoverArt;
            CreatePlaylistSubfolder = s.CreatePlaylistSubfolder;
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
            DefaultImageFormat = s.DefaultImageFormat;
            DefaultImageQuality = Math.Clamp(s.DefaultImageQuality, 1, 100);
            PreserveImageMetadata = s.PreserveImageMetadata;
            OrganizeByAuthor = s.OrganizeByAuthor;
            OrganizeByAlbum = s.OrganizeByAlbum;
            OrganizeByDate = s.OrganizeByDate;
            ExportGalleryAsZip = s.ExportGalleryAsZip;
            KeepFilesAfterZip = s.KeepFilesAfterZip;
            AudioPreserveOriginalQuality = s.AudioPreserveOriginalQuality;
            DefaultAudioSampleRateKey = s.DefaultAudioSampleRate.ToString(CultureInfo.InvariantCulture);
            DefaultAudioChannelsKey = s.DefaultAudioChannels.ToString(CultureInfo.InvariantCulture);
            DefaultLoudnessTargetKey = ((int)Math.Round(SettingsService.NormalizeLoudnessTargetLufs(s.DefaultLoudnessTargetLufs))).ToString(CultureInfo.InvariantCulture);
            NormalizeDownloadedAudio = s.NormalizeDownloadedAudio;
            SaveLyricsWhenAvailable = s.SaveLyricsWhenAvailable;
            RssAutoCheckIntervalKey = s.RssAutoCheckIntervalMinutes.ToString(CultureInfo.InvariantCulture);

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
        {
            _ = RefreshLogsAsync();
            _ = RefreshCacheUsageAsync();
        }
        else if (value == "downloads")
        {
            UpdateOutputDriveFreeSpace();
        }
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

    partial void OnEnableExplorerContextMenuChanged(bool value)
    {
        if (!_suppressSave)
            _startupService.SetExplorerContextMenuEnabled(value);
        PersistSettings();
    }

    private void RefreshCompanionStatus()
    {
        CompanionStatusText = _companionBridge.IsRunning
            ? $"127.0.0.1:{_companionBridge.Port}"
            : LocalizationService.Instance["Settings_CompanionOffline"];
    }
    partial void OnOutputDirectoryChanged(string value)
    {
        UpdateOutputDriveFreeSpace();
        PersistSettings();
    }
    partial void OnDefaultDownloadModeChanged(DownloadMode value) => PersistSettings();
    partial void OnDefaultVideoQualityChanged(VideoQualityPreset value) => PersistSettings();
    partial void OnDefaultVideoContainerChanged(VideoContainer value) => PersistSettings();
    partial void OnDefaultAudioFormatChanged(AudioFormat value) => PersistSettings();
    partial void OnPreferredAudioLanguageChanged(string value) => PersistSettings();
    partial void OnEmbedAudioCoverArtChanged(bool value) => PersistSettings();
    partial void OnCreatePlaylistSubfolderChanged(bool value) => PersistSettings();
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
    partial void OnDefaultImageFormatChanged(ImageFormat value) => PersistSettings();
    partial void OnDefaultImageQualityChanged(int value) => PersistSettings();
    partial void OnPreserveImageMetadataChanged(bool value) => PersistSettings();
    partial void OnOrganizeByAuthorChanged(bool value) => PersistSettings();
    partial void OnOrganizeByAlbumChanged(bool value) => PersistSettings();
    partial void OnOrganizeByDateChanged(bool value) => PersistSettings();
    partial void OnExportGalleryAsZipChanged(bool value) => PersistSettings();
    partial void OnKeepFilesAfterZipChanged(bool value) => PersistSettings();
    partial void OnAudioPreserveOriginalQualityChanged(bool value) => PersistSettings();
    partial void OnDefaultAudioSampleRateKeyChanged(string value) => PersistSettings();
    partial void OnDefaultAudioChannelsKeyChanged(string value) => PersistSettings();
    partial void OnDefaultLoudnessTargetKeyChanged(string value) => PersistSettings();
    partial void OnNormalizeDownloadedAudioChanged(bool value) => PersistSettings();
    partial void OnSaveLyricsWhenAvailableChanged(bool value) => PersistSettings();
    partial void OnRssAutoCheckIntervalKeyChanged(string value) => PersistSettings();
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
            "2026-12-11",
            playlistName: "My Playlist",
            playlistIndex: 1,
            playlistCount: 12,
            album: "My Album");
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
        s.EnableExplorerContextMenu = EnableExplorerContextMenu;

        s.OutputDirectory = OutputDirectory;
        s.DefaultDownloadMode = DefaultDownloadMode;
        s.DefaultVideoQuality = DefaultVideoQuality;
        s.DefaultVideoContainer = DefaultVideoContainer;
        s.DefaultAudioFormat = DefaultAudioFormat;
        s.PreferredAudioLanguage = PreferredAudioLanguage;
        s.EmbedAudioCoverArt = EmbedAudioCoverArt;
        s.CreatePlaylistSubfolder = CreatePlaylistSubfolder;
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
        s.DefaultImageFormat = DefaultImageFormat;
        s.DefaultImageQuality = Math.Clamp(DefaultImageQuality, 1, 100);
        s.PreserveImageMetadata = PreserveImageMetadata;
        s.OrganizeByAuthor = OrganizeByAuthor;
        s.OrganizeByAlbum = OrganizeByAlbum;
        s.OrganizeByDate = OrganizeByDate;
        s.ExportGalleryAsZip = ExportGalleryAsZip;
        s.KeepFilesAfterZip = KeepFilesAfterZip;
        s.AudioPreserveOriginalQuality = AudioPreserveOriginalQuality;
        s.DefaultAudioSampleRate = int.TryParse(DefaultAudioSampleRateKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sr) && sr is 44100 or 48000 ? sr : 0;
        s.DefaultAudioChannels = int.TryParse(DefaultAudioChannelsKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ch) && ch is 1 or 2 ? ch : 0;
        s.DefaultLoudnessTargetLufs = double.TryParse(DefaultLoudnessTargetKey, NumberStyles.Float, CultureInfo.InvariantCulture, out var lufs)
            ? SettingsService.NormalizeLoudnessTargetLufs(lufs)
            : -14.0;
        s.NormalizeDownloadedAudio = NormalizeDownloadedAudio;
        s.SaveLyricsWhenAvailable = SaveLyricsWhenAvailable;
        s.RssAutoCheckIntervalMinutes = int.TryParse(RssAutoCheckIntervalKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rssMin) && rssMin is 30 or 60 or 180 or 360 or 720 or 1440
            ? rssMin
            : 0;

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
        {
            SettingsService.RecordRecentOutputDirectory(_settingsService.Current, picked);
            OutputDirectory = picked;
        }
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
    private async Task UpdateGalleryDlAsync()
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
            var ok = await _dependencyManager.EnsureGalleryDlAsync(progress, forceUpdate: true);
            await InitializeDiagnosticsAsync();
            DependencyUpdateMessage = loc[ok ? "Settings_GalleryDlUpdatedOk" : "Settings_GalleryDlUpdatedFail"];
        }
        finally
        {
            IsUpdatingDependency = false;
        }
    }

    [RelayCommand]
    private async Task RemoveGalleryDlAsync()
    {
        if (IsUpdatingDependency || !IsGalleryDlInstalled) return;
        var loc = LocalizationService.Instance;
        IsUpdatingDependency = true;
        try
        {
            var ok = await _dependencyManager.RemoveGalleryDlAsync();
            await InitializeDiagnosticsAsync();
            DependencyUpdateMessage = loc[ok ? "Settings_GalleryDlRemovedOk" : "Settings_GalleryDlUpdatedFail"];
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

    private async Task RefreshCacheUsageAsync()
    {
        _lastCacheUsage = await Task.Run(() => StorageMaintenanceService.CalculateCacheUsage(_paths, _logger.CurrentLogFilePath));
        await Application.Current.Dispatcher.InvokeAsync(RefreshCacheUsageDisplay);
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        if (IsCleaningCache) return;
        IsCleaningCache = true;
        CacheStatusMessage = string.Empty;
        try
        {
            FilePathToImageConverter.ClearCache();
            var (deleted, freed) = await StorageMaintenanceService.ClearCacheAsync(_paths, _logger.CurrentLogFilePath);
            await RefreshCacheUsageAsync();
            var loc = LocalizationService.Instance;
            CacheStatusMessage = deleted > 0
                ? loc.Format("Settings_CacheClearedResult", ByteFormatter.FormatBytes(freed), deleted)
                : loc["Settings_CacheAlreadyClean"];
        }
        finally
        {
            IsCleaningCache = false;
        }
    }

    [RelayCommand]
    private async Task ExportSettingsAsync()
    {
        var loc = LocalizationService.Instance;
        var dest = _shell.PickSaveFile(
            loc["Settings_ExportJson"],
            $"down2u-settings-{DateTime.Now:yyyy-MM-dd}.json",
            "JSON (*.json)|*.json");
        if (string.IsNullOrWhiteSpace(dest))
            return;

        try
        {
            await _settingsService.ExportToFileAsync(dest, IncludeProfilesInBackup);
            SettingsBackupMessage = loc.Format("Settings_ExportSuccess", Path.GetFileName(dest));
            TransientNoticeRequested?.Invoke(this, (SettingsBackupMessage, false));
        }
        catch (Exception ex)
        {
            _logger.Warn("Settings", $"Settings export failed: {ex.Message}");
            SettingsBackupMessage = loc["Settings_ExportFailed"];
            TransientNoticeRequested?.Invoke(this, (SettingsBackupMessage, true));
        }
    }

    [RelayCommand]
    private async Task ImportSettingsAsync()
    {
        var loc = LocalizationService.Instance;
        var src = _shell.PickOpenFile(loc["Settings_ImportJson"], "JSON (*.json)|*.json");
        if (string.IsNullOrWhiteSpace(src))
            return;

        try
        {
            var imported = await _settingsService.ImportFromFileAsync(src);
            ApplyFullSettingsLive(imported);
            SettingsBackupMessage = loc.Format("Settings_ImportSuccess", Path.GetFileName(src));
            TransientNoticeRequested?.Invoke(this, (SettingsBackupMessage, false));
        }
        catch (Exception ex)
        {
            _logger.Warn("Settings", $"Settings import failed: {ex.Message}");
            SettingsBackupMessage = loc["Settings_ImportInvalid"];
            TransientNoticeRequested?.Invoke(this, (SettingsBackupMessage, true));
        }
    }

    private void ApplyFullSettingsLive(AppSettings s)
    {
        RebuildPreferredAudioLanguageOptions();
        LoadFromModel(s);
        LocalizationService.Instance.SetLanguage(s.Language);
        _themeManager.ApplyTheme(s.Theme, s.AccentColorHex, Application.Current.MainWindow);
        _startupService.SetEnabled(s.StartWithWindows);
        _startupService.SetExplorerContextMenuEnabled(s.EnableExplorerContextMenu);
        _clipboardMonitor.SetEnabled(s.EnableClipboardMonitor);
        if (s.EnableBrowserCompanion)
            _companionBridge.Start(s.BrowserCompanionPort);
        else
            _companionBridge.Stop();
        RefreshCompanionStatus();
        UpdateOutputDriveFreeSpace();
        _downloadManager.ApplySettings(s);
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
        ApplyFullSettingsLive(defaults);
    }
}
