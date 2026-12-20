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

public sealed partial class OptionalComponentItemViewModel : ObservableObject
{
    public string Id { get; }
    public string DisplayName { get; }
    public string DescriptionKey { get; }
    public string RequirementsKey { get; }
    public string License { get; }
    public string LicenseUrl { get; }
    public OptionalComponentCategory Category { get; }
    public long EstimatedSizeBytes { get; }

    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _updateAvailable;
    [ObservableProperty] private string _versionText = string.Empty;
    [ObservableProperty] private long _installedSizeBytes;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _progressMessage = string.Empty;

    public string Description => LocalizationService.Instance[DescriptionKey];
    public string Requirements => LocalizationService.Instance[RequirementsKey];
    public string CategoryBadge => Category switch
    {
        OptionalComponentCategory.Download => LocalizationService.Instance["AiComp_CatDownload"],
        OptionalComponentCategory.Transcription => LocalizationService.Instance["AiComp_CatTranscription"],
        OptionalComponentCategory.Vision => LocalizationService.Instance["AiComp_CatVision"],
        _ => LocalizationService.Instance["AiComp_CatAudio"]
    };
    public string StatusBadgeText => IsInstalled
        ? (UpdateAvailable ? LocalizationService.Instance["AiComp_StatusUpdate"] : LocalizationService.Instance["AiComp_StatusInstalled"])
        : LocalizationService.Instance["AiComp_StatusNotInstalled"];
    public string SizeDisplayText => IsInstalled && InstalledSizeBytes > 0
        ? LocalizationService.Instance.Format("AiComp_DiskUsed", ByteFormatter.FormatBytes(InstalledSizeBytes))
        : LocalizationService.Instance.Format("AiComp_EstDownload", ByteFormatter.FormatBytes(EstimatedSizeBytes));
    public string PrimaryActionText => !IsInstalled
        ? LocalizationService.Instance["AiComp_ActionInstall"]
        : (UpdateAvailable ? LocalizationService.Instance["AiComp_ActionUpdate"] : LocalizationService.Instance["AiComp_ActionReinstall"]);
    public bool CanInstall => !IsBusy;
    public bool CanRemove => !IsBusy && IsInstalled;

    public OptionalComponentItemViewModel(OptionalComponentStatus status)
    {
        Id = status.Descriptor.Id;
        DisplayName = status.Descriptor.DisplayName;
        DescriptionKey = status.Descriptor.DescriptionKey;
        RequirementsKey = status.Descriptor.RequirementsKey;
        License = status.Descriptor.License;
        LicenseUrl = status.Descriptor.LicenseUrl;
        Category = status.Descriptor.Category;
        EstimatedSizeBytes = status.Descriptor.EstimatedSizeBytes;
        ApplyStatus(status);
    }

    public void ApplyStatus(OptionalComponentStatus status)
    {
        IsInstalled = status.IsInstalled;
        UpdateAvailable = status.UpdateAvailable;
        InstalledSizeBytes = status.InstalledSizeBytes;
        var rawVer = status.IsInstalled && !string.IsNullOrWhiteSpace(status.InstalledVersion)
            ? status.InstalledVersion.Trim()
            : status.Descriptor.Version.Trim();
        VersionText = rawVer.Length > 0 && char.IsDigit(rawVer[0]) ? $"v{rawVer}" : rawVer;
        RefreshLabels();
    }

    public void RefreshLabels()
    {
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(Requirements));
        OnPropertyChanged(nameof(CategoryBadge));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(SizeDisplayText));
        OnPropertyChanged(nameof(PrimaryActionText));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanRemove));
    }

    partial void OnIsInstalledChanged(bool value) => RefreshLabels();
    partial void OnUpdateAvailableChanged(bool value) => RefreshLabels();
    partial void OnInstalledSizeBytesChanged(long value) => RefreshLabels();
    partial void OnIsBusyChanged(bool value) => RefreshLabels();
}

public sealed partial class HotkeyItemViewModel : ObservableObject
{
    public HotkeyAction Action { get; }
    public string TitleKey => Action switch
    {
        HotkeyAction.CaptureFullscreen => "Capture_HotkeyFullscreen",
        HotkeyAction.CaptureActiveWindow => "Capture_HotkeyWindow",
        HotkeyAction.RepeatLastRegion => "Capture_HotkeyRepeat",
        HotkeyAction.CaptureOcr => "Capture_HotkeyOcr",
        HotkeyAction.ColorPicker => "Capture_HotkeyColorPicker",
        HotkeyAction.RecordScreen => "Capture_HotkeyRecord",
        HotkeyAction.PauseResumeRecording => "Capture_HotkeyPauseRecord",
        HotkeyAction.PinClipboard => "Capture_HotkeyPinClipboard",
        _ => "Capture_HotkeyRegion"
    };

    public string Title => LocalizationService.Instance[TitleKey];

    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private string _shortcutText = string.Empty;
    [ObservableProperty] private bool _isRegistered;
    [ObservableProperty] private bool _isConflict;
    [ObservableProperty] private bool _isPrintScreenWindowsConflict;
    [ObservableProperty] private string _statusText = string.Empty;

    public HotkeyBinding Binding { get; set; }

    public HotkeyItemViewModel(HotkeyBinding binding)
    {
        Action = binding.Action;
        Binding = binding.Clone();
        _enabled = binding.Enabled;
        _shortcutText = HotkeyParser.FormatBinding(binding);
    }

    public void ApplyStatus(HotkeyRegistrationStatus status)
    {
        IsRegistered = status.IsRegistered;
        IsConflict = status.IsConflict;
        IsPrintScreenWindowsConflict = status.IsPrintScreenWindowsConflict;
        var loc = LocalizationService.Instance;
        if (!Enabled)
            StatusText = loc["Capture_HotkeyStatusOff"];
        else if (status.IsConflict)
            StatusText = loc[status.ConflictMessageKey ?? "Capture_HotkeyInUseConflict"];
        else if (status.IsRegistered)
            StatusText = loc["Capture_HotkeyStatusActive"];
        else
            StatusText = loc["Capture_HotkeyStatusInactive"];
        OnPropertyChanged(nameof(Title));
    }
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settingsService;
    private readonly IDependencyManager _dependencyManager;
    private readonly IOptionalComponentManager _componentManager;
    private readonly IHardwareAccelerationDetector _hwDetector;
    private readonly IDownloadManager _downloadManager;
    private readonly IAppUpdateService _appUpdateService;
    private readonly CompanionBridgeServer _companionBridge;
    private readonly ThemeManager _themeManager;
    private readonly WindowsStartupService _startupService;
    private readonly ClipboardMonitorService _clipboardMonitor;
    private readonly CaptureCoordinatorService _captureCoordinator;
    private readonly IWasapiAudioCaptureService _wasapiAudio;
    private readonly IScreenRecorderService _recorderService;
    private readonly ShellService _shell;
    private readonly IDiagnosticsLogger _logger;
    private readonly AppPaths _paths;
    private readonly IBackupService? _backupService;
    private bool _suppressSave;
    private DependencyStatus? _lastDepStatus;
    private HardwareEncoderCapabilities? _lastHwCaps;
    private CacheUsageInfo? _lastCacheUsage;
    private CancellationTokenSource? _componentInstallCts;
    private readonly SemaphoreSlim _diagnosticsGate = new(1, 1);
    private bool _diagnosticsInitialized;
    private bool _optionalComponentsLoaded;
    private bool _optionalComponentsDirty = true;
    private DateTime _lastAudioDevicesRefreshUtc = DateTime.MinValue;
    private DateTime _lastLogsRefreshUtc = DateTime.MinValue;
    private DateTime _lastCacheRefreshUtc = DateTime.MinValue;
    private DateTime _lastDriveSpaceRefreshUtc = DateTime.MinValue;

    public event EventHandler<AppUpdateInfo>? AppUpdateAvailable;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;
    public event EventHandler<BackupRestoreSummary>? BackupRestored;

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
    [ObservableProperty] private string _companionPairingCode = string.Empty;
    [ObservableProperty] private bool _hasPairedCompanionSessions;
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

    // Local AI & Optional Components (v2.4)
    [ObservableProperty] private AiExecutionPreference _aiExecutionPreference = AiExecutionPreference.Auto;
    [ObservableProperty] private string _defaultWhisperModel = "base";
    [ObservableProperty] private string _defaultWhisperLanguage = "auto";
    [ObservableProperty] private string _defaultBgRemovalModel = "u2netp";
    [ObservableProperty] private string _aiTotalDiskUsageText = "0 B";
    [ObservableProperty] private string _modelsFolderDisplay = string.Empty;
    [ObservableProperty] private bool _isComponentOperationRunning;
    public ObservableCollection<OptionalComponentItemViewModel> OptionalComponents { get; } = [];
    public IReadOnlyList<AiExecutionPreference> AiExecutionPreferences { get; } = Enum.GetValues<AiExecutionPreference>();
    public ObservableCollection<FilterOption> WhisperModelOptions { get; } = [];
    public ObservableCollection<FilterOption> WhisperLanguageOptions { get; } = [];
    public ObservableCollection<FilterOption> BgRemovalModelOptions { get; } = [];

    // Screen Capture & Recording Module (v2.5)
    [ObservableProperty] private bool _captureModuleEnabled = true;
    [ObservableProperty] private string _captureOutputDirectory = string.Empty;
    [ObservableProperty] private string _captureFileNameTemplate = "{type}_{date}_{time}";
    [ObservableProperty] private string _captureFileNamePreview = string.Empty;
    [ObservableProperty] private CaptureOutputFormat _captureImageFormat = CaptureOutputFormat.Png;
    [ObservableProperty] private int _captureImageQuality = 92;
    [ObservableProperty] private bool _stripCaptureMetadata = true;
    [ObservableProperty] private CapturePostAction _capturePostAction = CapturePostAction.OpenEditor;
    [ObservableProperty] private bool _autoCopyCaptureToClipboard = true;
    [ObservableProperty] private bool _autoSaveCapture;
    [ObservableProperty] private bool _showFloatingPreview = true;
    [ObservableProperty] private int _floatingPreviewDurationSeconds = 8;
    [ObservableProperty] private bool _recordCapturesInHistory = true;
    [ObservableProperty] private bool _excludeRedactedCapturesFromHistory = true;
    [ObservableProperty] private bool _autoIndexCaptureOcr;
    [ObservableProperty] private string _captureRetentionDaysKey = "0";
    [ObservableProperty] private RecordingOutputFormat _recordingFormat = RecordingOutputFormat.Mp4;
    [ObservableProperty] private RecordingQualityPreset _recordingQuality = RecordingQualityPreset.Balanced;
    [ObservableProperty] private string _recordingFpsKey = "30";
    [ObservableProperty] private string _recordingCountdownKey = "3";
    [ObservableProperty] private bool _recordingIncludeCursor = true;
    [ObservableProperty] private bool _recordingHighlightClicks;
    [ObservableProperty] private bool _recordingShowKeystrokes;
    [ObservableProperty] private bool _recordingSystemAudioEnabled;
    [ObservableProperty] private bool _recordingMicrophoneEnabled;
    [ObservableProperty] private string _selectedSystemAudioDeviceId = string.Empty;
    [ObservableProperty] private string _selectedMicrophoneDeviceId = string.Empty;
    [ObservableProperty] private CaptureOcrEngineMode _ocrEngineMode = CaptureOcrEngineMode.Auto;
    [ObservableProperty] private bool _ocrLangPor = true;
    [ObservableProperty] private bool _ocrLangEng = true;
    [ObservableProperty] private bool _ocrLangSpa;
    [ObservableProperty] private bool _showOcrReviewPopup = true;
    [ObservableProperty] private ScrollingCaptureMode _defaultScrollingMode = ScrollingCaptureMode.AutoScroll;
    [ObservableProperty] private int _scrollingMaxFrames = 36;
    [ObservableProperty] private bool _hasPrintScreenConflict;
    [ObservableProperty] private bool _is120FpsHardwareSupported;

    public ObservableCollection<HotkeyItemViewModel> CaptureHotkeys { get; } = [];
    public ObservableCollection<FilterOption> CaptureRetentionOptions { get; } = [];
    public ObservableCollection<FilterOption> RecordingFpsOptions { get; } = [];
    public ObservableCollection<FilterOption> RecordingCountdownOptions { get; } = [];
    public ObservableCollection<FilterOption> SystemAudioDeviceOptions { get; } = [];
    public ObservableCollection<FilterOption> MicrophoneDeviceOptions { get; } = [];
    public IReadOnlyList<CaptureOutputFormat> CaptureOutputFormats { get; } = Enum.GetValues<CaptureOutputFormat>();
    public IReadOnlyList<CapturePostAction> CapturePostActions { get; } = Enum.GetValues<CapturePostAction>();
    public IReadOnlyList<RecordingOutputFormat> RecordingOutputFormats { get; } = Enum.GetValues<RecordingOutputFormat>();
    public IReadOnlyList<RecordingQualityPreset> RecordingQualityPresets { get; } = Enum.GetValues<RecordingQualityPreset>();
    public IReadOnlyList<CaptureOcrEngineMode> CaptureOcrEngineModes { get; } = Enum.GetValues<CaptureOcrEngineMode>();
    public IReadOnlyList<ScrollingCaptureMode> ScrollingCaptureModes { get; } = Enum.GetValues<ScrollingCaptureMode>();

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
    [ObservableProperty] private bool _backupIncludeSettings = true;
    [ObservableProperty] private bool _backupIncludeCapturePresets = true;
    [ObservableProperty] private bool _backupIncludeRssFeeds = true;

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
    public bool IsCaptureTab => SelectedCategory == "capture";
    public bool IsComponentsTab => SelectedCategory == "components";
    public bool IsAdvancedTab => SelectedCategory == "advanced";

    public SettingsViewModel(
        ISettingsService settingsService,
        IDependencyManager dependencyManager,
        IOptionalComponentManager componentManager,
        IHardwareAccelerationDetector hwDetector,
        IDownloadManager downloadManager,
        IAppUpdateService appUpdateService,
        CompanionBridgeServer companionBridge,
        ThemeManager themeManager,
        WindowsStartupService startupService,
        ClipboardMonitorService clipboardMonitor,
        CaptureCoordinatorService captureCoordinator,
        IWasapiAudioCaptureService wasapiAudio,
        IScreenRecorderService recorderService,
        ShellService shell,
        IDiagnosticsLogger logger,
        AppPaths paths,
        IBackupService? backupService = null)
    {
        _settingsService = settingsService;
        _dependencyManager = dependencyManager;
        _componentManager = componentManager;
        _hwDetector = hwDetector;
        _downloadManager = downloadManager;
        _appUpdateService = appUpdateService;
        _companionBridge = companionBridge;
        _themeManager = themeManager;
        _startupService = startupService;
        _clipboardMonitor = clipboardMonitor;
        _captureCoordinator = captureCoordinator;
        _wasapiAudio = wasapiAudio;
        _recorderService = recorderService;
        _shell = shell;
        _logger = logger;
        _paths = paths;
        _backupService = backupService;
        ModelsFolderDisplay = _componentManager.ModelsDirectory;

        RebuildPreferredAudioLanguageOptions();
        RebuildAudioDefaultsOptions();
        RebuildAiOptions();
        RebuildCaptureOptions();
        SystemAudioDeviceOptions.Add(new("", LocalizationService.Instance["Capture_AudioDeviceDefault"]));
        MicrophoneDeviceOptions.Add(new("", LocalizationService.Instance["Capture_AudioDeviceDefault"]));
        foreach (var desc in _componentManager.GetCatalog())
        {
            OptionalComponents.Add(new OptionalComponentItemViewModel(new OptionalComponentStatus
            {
                Descriptor = desc,
                IsInstalled = false
            }));
        }
        LoadFromModel(settingsService.Current);
        RefreshCompanionStatus();
        _ = UpdateOutputDriveFreeSpaceAsync();

        _componentManager.ComponentsChanged += (_, _) =>
        {
            _optionalComponentsDirty = true;
            _ = RefreshOptionalComponentsAsync();
        };
        _companionBridge.PairedSessionsChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                CompanionPairingCode = string.Empty;
                RefreshCompanionStatus();
            });
        _captureCoordinator.HotkeyStatusesChanged += (_, statuses) =>
            Application.Current?.Dispatcher.BeginInvoke(() => ApplyHotkeyStatuses(statuses));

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
            RebuildAiOptions();
            RebuildCaptureOptions();
            ApplyHotkeyStatuses(_captureCoordinator.GetHotkeyStatuses());
            foreach (var comp in OptionalComponents)
                comp.RefreshLabels();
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

    public async Task InitializeDiagnosticsAsync(bool force = false)
    {
        if (force)
            await _diagnosticsGate.WaitAsync().ConfigureAwait(false);
        else if (!await _diagnosticsGate.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            var status = await _dependencyManager.GetStatusAsync().ConfigureAwait(false);
            _lastDepStatus = status;
            _lastHwCaps = await _hwDetector.DetectAsync(status.FfmpegPath).ConfigureAwait(false);
            _lastCacheUsage = await Task.Run(() => StorageMaintenanceService.CalculateCacheUsage(_paths, _logger.CurrentLogFilePath)).ConfigureAwait(false);
            _lastCacheRefreshUtc = DateTime.UtcNow;
            var freeSpaceText = await ComputeOutputDriveFreeSpaceTextAsync().ConfigureAwait(false);
            _lastDriveSpaceRefreshUtc = DateTime.UtcNow;
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                RefreshLocalizedDiagnosticsDisplay();
                RefreshCacheUsageDisplay();
                OutputDriveFreeSpaceText = freeSpaceText;
            });
            await RefreshOptionalComponentsAsync().ConfigureAwait(false);
            await RefreshLogsAsync().ConfigureAwait(false);
            _diagnosticsInitialized = true;
        }
        finally
        {
            _diagnosticsGate.Release();
        }
    }

    public Task RefreshForTabEnterAsync()
    {
        if (!_diagnosticsInitialized)
            return InitializeDiagnosticsAsync();

        return RefreshActiveSubTabIfStaleAsync(SelectedCategory);
    }

    private Task RefreshActiveSubTabIfStaleAsync(string category)
    {
        var now = DateTime.UtcNow;
        if (category == "advanced")
        {
            if ((now - _lastLogsRefreshUtc).TotalSeconds > 15)
                _ = RefreshLogsAsync();
            if ((now - _lastCacheRefreshUtc).TotalSeconds > 30)
                _ = RefreshCacheUsageAsync();
        }
        else if (category == "components")
        {
            if (!_optionalComponentsLoaded || _optionalComponentsDirty)
                _ = RefreshOptionalComponentsAsync();
        }
        else if (category == "capture")
        {
            if ((now - _lastAudioDevicesRefreshUtc).TotalSeconds > 15)
                _ = RefreshAudioDevicesAsync();
            _ = RefreshCaptureHardwareCapabilitiesAsync();
            ApplyHotkeyStatuses(_captureCoordinator.GetHotkeyStatuses());
        }
        else if (category == "downloads")
        {
            if ((now - _lastDriveSpaceRefreshUtc).TotalSeconds > 20)
                _ = UpdateOutputDriveFreeSpaceAsync();
        }

        return Task.CompletedTask;
    }

    private void RebuildAiOptions()
    {
        var curWModel = DefaultWhisperModel;
        var curWLang = DefaultWhisperLanguage;
        var curBg = DefaultBgRemovalModel;
        var prevSuppress = _suppressSave;
        _suppressSave = true;
        try
        {
            var loc = LocalizationService.Instance;
            WhisperModelOptions.Clear();
            WhisperModelOptions.Add(new("tiny", loc["AiWhisper_ModelTiny"]));
            WhisperModelOptions.Add(new("base", loc["AiWhisper_ModelBase"]));
            WhisperModelOptions.Add(new("small", loc["AiWhisper_ModelSmall"]));
            WhisperModelOptions.Add(new("medium", loc["AiWhisper_ModelMedium"]));

            WhisperLanguageOptions.Clear();
            WhisperLanguageOptions.Add(new("auto", loc["AiWhisper_LangAuto"]));
            WhisperLanguageOptions.Add(new("pt", "Português (pt)"));
            WhisperLanguageOptions.Add(new("en", "English (en)"));
            WhisperLanguageOptions.Add(new("es", "Español (es)"));
            WhisperLanguageOptions.Add(new("fr", "Français (fr)"));
            WhisperLanguageOptions.Add(new("de", "Deutsch (de)"));
            WhisperLanguageOptions.Add(new("it", "Italiano (it)"));
            WhisperLanguageOptions.Add(new("ja", "日本語 (ja)"));

            BgRemovalModelOptions.Clear();
            BgRemovalModelOptions.Add(new("u2netp", loc["AiBg_ModelU2NetP"]));
            BgRemovalModelOptions.Add(new("birefnet", loc["AiBg_ModelBiRefNet"]));

            DefaultWhisperModel = string.IsNullOrWhiteSpace(curWModel) ? "base" : curWModel;
            DefaultWhisperLanguage = string.IsNullOrWhiteSpace(curWLang) ? "auto" : curWLang;
            DefaultBgRemovalModel = string.IsNullOrWhiteSpace(curBg) ? "u2netp" : curBg;
        }
        finally
        {
            _suppressSave = prevSuppress;
        }
    }

    [RelayCommand]
    public async Task RefreshOptionalComponentsAsync()
    {
        try
        {
            var statuses = await _componentManager.GetStatusesAsync().ConfigureAwait(false);
            var totalBytes = await Task.Run(() => _componentManager.CalculateTotalInstalledBytes()).ConfigureAwait(false);
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                _optionalComponentsLoaded = true;
                _optionalComponentsDirty = false;
                AiTotalDiskUsageText = ByteFormatter.FormatBytes(totalBytes);
                if (OptionalComponents.Count == 0)
                {
                    foreach (var st in statuses)
                        OptionalComponents.Add(new OptionalComponentItemViewModel(st));
                }
                else
                {
                    var map = statuses.ToDictionary(s => s.Descriptor.Id, StringComparer.OrdinalIgnoreCase);
                    foreach (var vm in OptionalComponents)
                    {
                        if (map.TryGetValue(vm.Id, out var st))
                            vm.ApplyStatus(st);
                    }
                }
            });
        }
        catch (Exception ex)
        {
            _logger.Warn("Settings", $"Failed refreshing optional components: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task InstallOrUpdateComponentAsync(OptionalComponentItemViewModel? item)
    {
        if (item is null || item.IsBusy || IsComponentOperationRunning)
            return;

        _componentInstallCts?.Cancel();
        _componentInstallCts?.Dispose();
        _componentInstallCts = new CancellationTokenSource();

        IsComponentOperationRunning = true;
        item.IsBusy = true;
        item.ProgressPercent = 0;
        var loc = LocalizationService.Instance;
        item.ProgressMessage = loc["AiComp_Downloading"];

        try
        {
            var prog = new Progress<(double Percent, string Message)>(p =>
            {
                item.ProgressPercent = p.Percent;
                item.ProgressMessage = p.Message;
            });

            var result = await _componentManager.InstallAsync(
                item.Id,
                prog,
                forceReinstall: item.IsInstalled,
                _componentInstallCts.Token);

            await RefreshOptionalComponentsAsync();
            if (result.Success)
            {
                item.ProgressMessage = string.Empty;
                TransientNoticeRequested?.Invoke(this, (loc.Format("AiComp_InstalledItemNotice", item.DisplayName), false));
            }
            else
            {
                var err = loc[result.ErrorResourceKey ?? "AiComp_InstallFailed"];
                item.ProgressMessage = err;
                TransientNoticeRequested?.Invoke(this, (err, true));
            }
        }
        catch (OperationCanceledException)
        {
            item.ProgressMessage = loc["Status_Cancelled"];
        }
        finally
        {
            item.IsBusy = false;
            IsComponentOperationRunning = false;
        }
    }

    [RelayCommand]
    private void CancelComponentInstall()
    {
        try { _componentInstallCts?.Cancel(); } catch { }
    }

    [RelayCommand]
    private async Task RemoveOptionalComponentAsync(OptionalComponentItemViewModel? item)
    {
        if (item is null || item.IsBusy || !item.IsInstalled || IsComponentOperationRunning)
            return;

        var loc = LocalizationService.Instance;
        var confirm = MessageBox.Show(
            loc.Format("AiComp_RemoveConfirm", item.DisplayName),
            loc["AiComp_RemoveTitle"],
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        IsComponentOperationRunning = true;
        item.IsBusy = true;
        try
        {
            var ok = await _componentManager.RemoveAsync(item.Id);
            await RefreshOptionalComponentsAsync();
            TransientNoticeRequested?.Invoke(this, ok
                ? (loc.Format("AiComp_RemovedItemNotice", item.DisplayName), false)
                : (loc["AiComp_RemoveFailed"], true));
        }
        finally
        {
            item.IsBusy = false;
            IsComponentOperationRunning = false;
        }
    }

    [RelayCommand]
    private void OpenModelsFolder()
    {
        Directory.CreateDirectory(_componentManager.ModelsDirectory);
        _shell.OpenDirectory(_componentManager.ModelsDirectory);
    }

    [RelayCommand]
    private void OpenComponentLicense(OptionalComponentItemViewModel? item)
    {
        if (item is not null && !string.IsNullOrWhiteSpace(item.LicenseUrl))
            _shell.OpenUrl(item.LicenseUrl);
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
        _ = UpdateOutputDriveFreeSpaceAsync();
    }

    private async Task UpdateOutputDriveFreeSpaceAsync()
    {
        try
        {
            var text = await ComputeOutputDriveFreeSpaceTextAsync().ConfigureAwait(false);
            _lastDriveSpaceRefreshUtc = DateTime.UtcNow;
            var disp = Application.Current?.Dispatcher;
            if (disp is null || disp.CheckAccess())
                OutputDriveFreeSpaceText = text;
            else
                await disp.InvokeAsync(() => OutputDriveFreeSpaceText = text);
        }
        catch
        {
            // Non-fatal drive space probe failure
        }
    }

    private Task<string> ComputeOutputDriveFreeSpaceTextAsync()
    {
        var dir = string.IsNullOrWhiteSpace(OutputDirectory)
            ? AppSettings.GetDefaultDownloadsFolder()
            : OutputDirectory;
        return Task.Run(() =>
        {
            var info = StorageMaintenanceService.GetDriveFreeSpace(dir);
            return info is not null
                ? LocalizationService.Instance.Format("Storage_FreeSpaceShort", ByteFormatter.FormatBytes(info.AvailableBytes), info.DriveName)
                : string.Empty;
        });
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

            AiExecutionPreference = s.AiExecutionPreference;
            DefaultWhisperModel = string.IsNullOrWhiteSpace(s.DefaultWhisperModel) ? "base" : s.DefaultWhisperModel;
            DefaultWhisperLanguage = string.IsNullOrWhiteSpace(s.DefaultWhisperLanguage) ? "auto" : s.DefaultWhisperLanguage;
            DefaultBgRemovalModel = string.IsNullOrWhiteSpace(s.DefaultBgRemovalModel) ? "u2netp" : s.DefaultBgRemovalModel;

            var cap = s.Capture ?? CaptureSettings.CreateDefault();
            CaptureModuleEnabled = cap.CaptureModuleEnabled;
            CaptureOutputDirectory = string.IsNullOrWhiteSpace(cap.CaptureOutputDirectory) ? AppSettings.GetDefaultCapturesFolder() : cap.CaptureOutputDirectory;
            CaptureFileNameTemplate = string.IsNullOrWhiteSpace(cap.CaptureFileNameTemplate) ? "{type}_{date}_{time}" : cap.CaptureFileNameTemplate;
            CaptureImageFormat = cap.CaptureImageFormat;
            CaptureImageQuality = Math.Clamp(cap.CaptureImageQuality, 10, 100);
            StripCaptureMetadata = cap.StripCaptureMetadata;
            CapturePostAction = cap.CapturePostAction;
            AutoCopyCaptureToClipboard = cap.AutoCopyCaptureToClipboard;
            AutoSaveCapture = cap.AutoSaveCapture;
            ShowFloatingPreview = cap.ShowFloatingPreview;
            FloatingPreviewDurationSeconds = Math.Clamp(cap.FloatingPreviewDurationSeconds, 2, 30);
            RecordCapturesInHistory = cap.RecordCapturesInHistory;
            ExcludeRedactedCapturesFromHistory = cap.ExcludeRedactedCapturesFromHistory;
            AutoIndexCaptureOcr = cap.AutoIndexCaptureOcr;
            CaptureRetentionDaysKey = cap.CaptureHistoryRetentionDays.ToString(CultureInfo.InvariantCulture);
            RecordingFormat = cap.RecordingFormat;
            RecordingQuality = cap.RecordingQuality;
            RecordingFpsKey = cap.RecordingFps.ToString(CultureInfo.InvariantCulture);
            RecordingCountdownKey = cap.RecordingCountdownSeconds.ToString(CultureInfo.InvariantCulture);
            RecordingIncludeCursor = cap.RecordingIncludeCursor;
            RecordingHighlightClicks = cap.RecordingHighlightClicks;
            RecordingShowKeystrokes = cap.RecordingShowKeystrokes;
            RecordingSystemAudioEnabled = cap.RecordingSystemAudioEnabled;
            RecordingMicrophoneEnabled = cap.RecordingMicrophoneEnabled;
            SelectedSystemAudioDeviceId = cap.RecordingSystemAudioDeviceId ?? string.Empty;
            SelectedMicrophoneDeviceId = cap.RecordingMicrophoneDeviceId ?? string.Empty;
            OcrEngineMode = cap.OcrEngineMode;
            var ocrLangs = cap.OcrLanguages ?? ["por", "eng"];
            OcrLangPor = ocrLangs.Any(l => l.Equals("por", StringComparison.OrdinalIgnoreCase));
            OcrLangEng = ocrLangs.Any(l => l.Equals("eng", StringComparison.OrdinalIgnoreCase));
            OcrLangSpa = ocrLangs.Any(l => l.Equals("spa", StringComparison.OrdinalIgnoreCase));
            if (!OcrLangPor && !OcrLangEng && !OcrLangSpa) OcrLangPor = true;
            ShowOcrReviewPopup = cap.ShowOcrReviewPopup;
            DefaultScrollingMode = cap.DefaultScrollingMode;
            ScrollingMaxFrames = Math.Clamp(cap.ScrollingMaxFrames, 5, 60);

            CaptureHotkeys.Clear();
            foreach (var hk in HotkeyParser.NormalizeBindings(cap.CaptureHotkeys))
                CaptureHotkeys.Add(new HotkeyItemViewModel(hk));
            ApplyHotkeyStatuses(_captureCoordinator.GetHotkeyStatuses());
            UpdateCaptureFilenamePreview();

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
        OnPropertyChanged(nameof(IsCaptureTab));
        OnPropertyChanged(nameof(IsComponentsTab));
        OnPropertyChanged(nameof(IsAdvancedTab));
        _ = RefreshActiveSubTabIfStaleAsync(value);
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
        var pairedCount = _companionBridge.ActiveSessionCount;
        HasPairedCompanionSessions = pairedCount > 0;
        if (!_companionBridge.IsRunning)
        {
            CompanionStatusText = LocalizationService.Instance["Settings_CompanionOffline"];
            return;
        }

        var loc = LocalizationService.Instance;
        CompanionStatusText = pairedCount > 0
            ? $"127.0.0.1:{_companionBridge.Port} · {loc.Format("Settings_CompanionPairedCount", pairedCount)}"
            : $"127.0.0.1:{_companionBridge.Port} · {loc["Settings_CompanionUnpaired"]}";
    }

    [RelayCommand]
    private void GenerateCompanionPairingCode()
    {
        if (!_companionBridge.IsRunning && EnableBrowserCompanion)
            _companionBridge.Start(_settingsService.Current.BrowserCompanionPort);

        var code = _companionBridge.CreatePairingCode();
        CompanionPairingCode = code;
        RefreshCompanionStatus();
        try { Clipboard.SetText(code); } catch { }
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Settings_CompanionPairingCodeCopied"], false));
    }

    [RelayCommand]
    private void CopyCompanionPairingCode()
    {
        if (string.IsNullOrWhiteSpace(CompanionPairingCode))
            return;
        try { Clipboard.SetText(CompanionPairingCode); } catch { }
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Settings_CompanionPairingCodeCopied"], false));
    }

    [RelayCommand]
    private void RevokeCompanionSessions()
    {
        _companionBridge.RevokeAllSessions();
        CompanionPairingCode = string.Empty;
        RefreshCompanionStatus();
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Settings_CompanionSessionsRevoked"], false));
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
    partial void OnAiExecutionPreferenceChanged(AiExecutionPreference value) => PersistSettings();
    partial void OnDefaultWhisperModelChanged(string value) => PersistSettings();
    partial void OnDefaultWhisperLanguageChanged(string value) => PersistSettings();
    partial void OnDefaultBgRemovalModelChanged(string value) => PersistSettings();
    partial void OnCaptureModuleEnabledChanged(bool value) => PersistSettings();
    partial void OnCaptureOutputDirectoryChanged(string value) => PersistSettings();
    partial void OnCaptureFileNameTemplateChanged(string value) { UpdateCaptureFilenamePreview(); PersistSettings(); }
    partial void OnCaptureImageFormatChanged(CaptureOutputFormat value) { UpdateCaptureFilenamePreview(); PersistSettings(); }
    partial void OnCaptureImageQualityChanged(int value) => PersistSettings();
    partial void OnStripCaptureMetadataChanged(bool value) => PersistSettings();
    partial void OnCapturePostActionChanged(CapturePostAction value) => PersistSettings();
    partial void OnAutoCopyCaptureToClipboardChanged(bool value) => PersistSettings();
    partial void OnAutoSaveCaptureChanged(bool value) => PersistSettings();
    partial void OnShowFloatingPreviewChanged(bool value) => PersistSettings();
    partial void OnFloatingPreviewDurationSecondsChanged(int value) => PersistSettings();
    partial void OnRecordCapturesInHistoryChanged(bool value) => PersistSettings();
    partial void OnExcludeRedactedCapturesFromHistoryChanged(bool value) => PersistSettings();
    partial void OnAutoIndexCaptureOcrChanged(bool value) => PersistSettings();
    partial void OnCaptureRetentionDaysKeyChanged(string value) => PersistSettings();
    partial void OnRecordingFormatChanged(RecordingOutputFormat value) => PersistSettings();
    partial void OnRecordingQualityChanged(RecordingQualityPreset value) => PersistSettings();
    partial void OnRecordingFpsKeyChanged(string value) => PersistSettings();
    partial void OnRecordingCountdownKeyChanged(string value) => PersistSettings();
    partial void OnRecordingIncludeCursorChanged(bool value) => PersistSettings();
    partial void OnRecordingHighlightClicksChanged(bool value) => PersistSettings();
    partial void OnRecordingShowKeystrokesChanged(bool value) => PersistSettings();
    partial void OnRecordingSystemAudioEnabledChanged(bool value) => PersistSettings();
    partial void OnRecordingMicrophoneEnabledChanged(bool value) => PersistSettings();
    partial void OnSelectedSystemAudioDeviceIdChanged(string value) => PersistSettings();
    partial void OnSelectedMicrophoneDeviceIdChanged(string value) => PersistSettings();
    partial void OnOcrEngineModeChanged(CaptureOcrEngineMode value) => PersistSettings();
    partial void OnOcrLangPorChanged(bool value) => PersistSettings();
    partial void OnOcrLangEngChanged(bool value) => PersistSettings();
    partial void OnOcrLangSpaChanged(bool value) => PersistSettings();
    partial void OnShowOcrReviewPopupChanged(bool value) => PersistSettings();
    partial void OnDefaultScrollingModeChanged(ScrollingCaptureMode value) => PersistSettings();
    partial void OnScrollingMaxFramesChanged(int value) => PersistSettings();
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

        s.AiExecutionPreference = AiExecutionPreference;
        s.DefaultWhisperModel = DefaultWhisperModel;
        s.DefaultWhisperLanguage = DefaultWhisperLanguage;
        s.DefaultBgRemovalModel = DefaultBgRemovalModel;

        s.Capture ??= CaptureSettings.CreateDefault();
        s.Capture.CaptureModuleEnabled = CaptureModuleEnabled;
        s.Capture.CaptureOutputDirectory = string.IsNullOrWhiteSpace(CaptureOutputDirectory) ? AppSettings.GetDefaultCapturesFolder() : CaptureOutputDirectory;
        s.Capture.CaptureFileNameTemplate = string.IsNullOrWhiteSpace(CaptureFileNameTemplate) ? "{type}_{date}_{time}" : CaptureFileNameTemplate;
        s.Capture.CaptureImageFormat = CaptureImageFormat;
        s.Capture.CaptureImageQuality = Math.Clamp(CaptureImageQuality, 10, 100);
        s.Capture.StripCaptureMetadata = StripCaptureMetadata;
        s.Capture.CapturePostAction = CapturePostAction;
        s.Capture.AutoCopyCaptureToClipboard = AutoCopyCaptureToClipboard;
        s.Capture.AutoSaveCapture = AutoSaveCapture;
        s.Capture.ShowFloatingPreview = ShowFloatingPreview;
        s.Capture.FloatingPreviewDurationSeconds = Math.Clamp(FloatingPreviewDurationSeconds, 2, 30);
        s.Capture.RecordCapturesInHistory = RecordCapturesInHistory;
        s.Capture.ExcludeRedactedCapturesFromHistory = ExcludeRedactedCapturesFromHistory;
        s.Capture.AutoIndexCaptureOcr = AutoIndexCaptureOcr;
        s.Capture.CaptureHistoryRetentionDays = int.TryParse(CaptureRetentionDaysKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var retDays) ? Math.Max(0, retDays) : 0;
        s.Capture.RecordingFormat = RecordingFormat;
        s.Capture.RecordingQuality = RecordingQuality;
        s.Capture.RecordingFps = int.TryParse(RecordingFpsKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var recFps) && recFps is 15 or 30 or 60 or 120 ? recFps : 30;
        s.Capture.RecordingCountdownSeconds = int.TryParse(RecordingCountdownKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var recCd) && recCd is 0 or 3 or 5 ? recCd : 3;
        s.Capture.RecordingIncludeCursor = RecordingIncludeCursor;
        s.Capture.RecordingHighlightClicks = RecordingHighlightClicks;
        s.Capture.RecordingShowKeystrokes = RecordingShowKeystrokes;
        s.Capture.RecordingSystemAudioEnabled = RecordingSystemAudioEnabled;
        s.Capture.RecordingMicrophoneEnabled = RecordingMicrophoneEnabled;
        s.Capture.RecordingSystemAudioDeviceId = string.IsNullOrWhiteSpace(SelectedSystemAudioDeviceId) ? null : SelectedSystemAudioDeviceId;
        s.Capture.RecordingMicrophoneDeviceId = string.IsNullOrWhiteSpace(SelectedMicrophoneDeviceId) ? null : SelectedMicrophoneDeviceId;
        s.Capture.OcrEngineMode = OcrEngineMode;
        var selectedOcrLangs = new List<string>();
        if (OcrLangPor) selectedOcrLangs.Add("por");
        if (OcrLangEng) selectedOcrLangs.Add("eng");
        if (OcrLangSpa) selectedOcrLangs.Add("spa");
        if (selectedOcrLangs.Count == 0) selectedOcrLangs.Add("por");
        s.Capture.OcrLanguages = selectedOcrLangs;
        s.Capture.ShowOcrReviewPopup = ShowOcrReviewPopup;
        s.Capture.DefaultScrollingMode = DefaultScrollingMode;
        s.Capture.ScrollingMaxFrames = Math.Clamp(ScrollingMaxFrames, 5, 60);
        if (CaptureHotkeys.Count > 0)
        {
            s.Capture.CaptureHotkeys = CaptureHotkeys.Select(h =>
            {
                var copy = h.Binding.Clone();
                copy.Enabled = h.Enabled;
                return copy;
            }).ToList();
        }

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
            _ = InitializeDiagnosticsAsync(force: true);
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
            await InitializeDiagnosticsAsync(force: true);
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
            await InitializeDiagnosticsAsync(force: true);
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
            await InitializeDiagnosticsAsync(force: true);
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
            await InitializeDiagnosticsAsync(force: true);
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
            else if (info.ManualUpdateRequired)
            {
                AppUpdateCheckMessage = loc.Format("Settings_AppUpdateManualRequired", info.LatestVersion);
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
        var text = await _logger.ReadRecentLogsAsync(180).ConfigureAwait(false);
        _lastLogsRefreshUtc = DateTime.UtcNow;
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (!string.Equals(RecentLogsText, text, StringComparison.Ordinal))
                RecentLogsText = text;
        });
    }

    private async Task RefreshCacheUsageAsync()
    {
        _lastCacheUsage = await Task.Run(() => StorageMaintenanceService.CalculateCacheUsage(_paths, _logger.CurrentLogFilePath)).ConfigureAwait(false);
        _lastCacheRefreshUtc = DateTime.UtcNow;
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

    private BackupSelectionOptions BuildBackupSelection() => new()
    {
        IncludeSettings = BackupIncludeSettings,
        IncludeProfiles = IncludeProfilesInBackup,
        IncludeCapturePresets = BackupIncludeCapturePresets,
        IncludeRssFeeds = BackupIncludeRssFeeds
    };

    [RelayCommand]
    private async Task ExportSettingsAsync()
    {
        var loc = LocalizationService.Instance;
        var dest = _shell.PickSaveFile(
            loc["Settings_ExportJson"],
            $"down2u-backup-{DateTime.Now:yyyy-MM-dd}.json",
            "JSON (*.json)|*.json");
        if (string.IsNullOrWhiteSpace(dest))
            return;

        try
        {
            if (_backupService is not null)
                await _backupService.ExportBackupAsync(dest, BuildBackupSelection());
            else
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
            if (_backupService is not null)
            {
                var summary = await _backupService.ImportBackupAsync(src, BuildBackupSelection());
                if (summary.SettingsRestored)
                    ApplyFullSettingsLive(_settingsService.Current);
                BackupRestored?.Invoke(this, summary);
                SettingsBackupMessage = loc.Format("Settings_ImportSuccess", Path.GetFileName(src));
                TransientNoticeRequested?.Invoke(this, (SettingsBackupMessage, false));
            }
            else
            {
                var imported = await _settingsService.ImportFromFileAsync(src);
                ApplyFullSettingsLive(imported);
                SettingsBackupMessage = loc.Format("Settings_ImportSuccess", Path.GetFileName(src));
                TransientNoticeRequested?.Invoke(this, (SettingsBackupMessage, false));
            }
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

    // ==================== v2.5 CAPTURE SETTINGS HELPERS & COMMANDS ====================

    private void RebuildCaptureOptions()
    {
        var curRet = CaptureRetentionDaysKey;
        var curFps = RecordingFpsKey;
        var curCd = RecordingCountdownKey;
        var prevSuppress = _suppressSave;
        _suppressSave = true;
        try
        {
            var loc = LocalizationService.Instance;
            CaptureRetentionOptions.Clear();
            CaptureRetentionOptions.Add(new("0", loc["Capture_RetentionUnlimited"]));
            CaptureRetentionOptions.Add(new("7", loc.Format("Capture_RetentionDays", 7)));
            CaptureRetentionOptions.Add(new("14", loc.Format("Capture_RetentionDays", 14)));
            CaptureRetentionOptions.Add(new("30", loc.Format("Capture_RetentionDays", 30)));
            CaptureRetentionOptions.Add(new("90", loc.Format("Capture_RetentionDays", 90)));

            RecordingFpsOptions.Clear();
            RecordingFpsOptions.Add(new("15", "15 FPS"));
            RecordingFpsOptions.Add(new("30", "30 FPS"));
            RecordingFpsOptions.Add(new("60", "60 FPS"));
            if (Is120FpsHardwareSupported)
                RecordingFpsOptions.Add(new("120", "120 FPS (GPU)"));

            RecordingCountdownOptions.Clear();
            RecordingCountdownOptions.Add(new("0", loc["Capture_CountdownNone"]));
            RecordingCountdownOptions.Add(new("3", "3s"));
            RecordingCountdownOptions.Add(new("5", "5s"));

            CaptureRetentionDaysKey = string.IsNullOrWhiteSpace(curRet) ? "0" : curRet;
            RecordingFpsKey = string.IsNullOrWhiteSpace(curFps) ? "30" : curFps;
            RecordingCountdownKey = string.IsNullOrWhiteSpace(curCd) ? "3" : curCd;
        }
        finally
        {
            _suppressSave = prevSuppress;
        }
    }

    private async Task RefreshAudioDevicesAsync()
    {
        try
        {
            var (outputs, inputs) = await Task.Run(() =>
                (_wasapiAudio.EnumerateOutputDevices().ToList(), _wasapiAudio.EnumerateInputDevices().ToList()))
                .ConfigureAwait(false);
            _lastAudioDevicesRefreshUtc = DateTime.UtcNow;

            var disp = Application.Current?.Dispatcher;
            void Apply()
            {
                var curSys = SelectedSystemAudioDeviceId;
                var curMic = SelectedMicrophoneDeviceId;
                var prevSuppress = _suppressSave;
                _suppressSave = true;
                try
                {
                    var loc = LocalizationService.Instance;
                    var desiredOutputs = new List<FilterOption>(outputs.Count + 1) { new("", loc["Capture_AudioDeviceDefault"]) };
                    foreach (var d in outputs)
                        desiredOutputs.Add(new(d.Id, d.Name));

                    var desiredInputs = new List<FilterOption>(inputs.Count + 1) { new("", loc["Capture_AudioDeviceDefault"]) };
                    foreach (var d in inputs)
                        desiredInputs.Add(new(d.Id, d.Name));

                    if (!SystemAudioDeviceOptions.SequenceEqual(desiredOutputs))
                    {
                        SystemAudioDeviceOptions.Clear();
                        foreach (var item in desiredOutputs)
                            SystemAudioDeviceOptions.Add(item);
                    }

                    if (!MicrophoneDeviceOptions.SequenceEqual(desiredInputs))
                    {
                        MicrophoneDeviceOptions.Clear();
                        foreach (var item in desiredInputs)
                            MicrophoneDeviceOptions.Add(item);
                    }

                    SelectedSystemAudioDeviceId = curSys ?? string.Empty;
                    SelectedMicrophoneDeviceId = curMic ?? string.Empty;
                }
                finally
                {
                    _suppressSave = prevSuppress;
                }
            }

            if (disp is null || disp.CheckAccess()) Apply();
            else await disp.InvokeAsync(Apply);
        }
        catch
        {
            // Non-fatal WASAPI enumeration error
        }
    }

    private async Task RefreshCaptureHardwareCapabilitiesAsync()
    {
        try
        {
            var can120 = await _recorderService.Is120FpsSupportedAsync(null);
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (Is120FpsHardwareSupported != can120)
                {
                    Is120FpsHardwareSupported = can120;
                    RebuildCaptureOptions();
                }
            });
        }
        catch { }
    }

    private void ApplyHotkeyStatuses(IReadOnlyList<HotkeyRegistrationStatus> statuses)
    {
        var map = statuses.ToDictionary(s => s.Action);
        var printConflict = false;
        foreach (var vm in CaptureHotkeys)
        {
            if (map.TryGetValue(vm.Action, out var st))
            {
                vm.ApplyStatus(st);
                if (st.IsPrintScreenWindowsConflict)
                    printConflict = true;
            }
        }
        HasPrintScreenConflict = printConflict;
    }

    private void UpdateCaptureFilenamePreview()
    {
        var sample = CaptureFilenameHelper.BuildCaptureBaseName(
            CaptureFileNameTemplate,
            CaptureKind.Screenshot,
            1920,
            1080,
            "Browser");
        CaptureFileNamePreview = $"{sample}.{CaptureFilenameHelper.GetImageExtension(CaptureImageFormat)}";
    }

    [RelayCommand]
    private void BrowseCaptureOutputDirectory()
    {
        var picked = _shell.PickFolder(CaptureOutputDirectory, LocalizationService.Instance["Capture_SettingsOutputDir"]);
        if (!string.IsNullOrWhiteSpace(picked))
            CaptureOutputDirectory = picked;
    }

    [RelayCommand]
    private void OpenCaptureOutputDirectory()
    {
        var dir = string.IsNullOrWhiteSpace(CaptureOutputDirectory)
            ? AppSettings.GetDefaultCapturesFolder()
            : CaptureOutputDirectory;
        _shell.OpenDirectory(dir);
    }

    [RelayCommand]
    private void ApplyHotkeys()
    {
        var loc = LocalizationService.Instance;
        foreach (var vm in CaptureHotkeys)
        {
            if (!vm.Enabled)
            {
                vm.Binding.Enabled = false;
                continue;
            }

            if (HotkeyParser.TryParse(vm.ShortcutText, vm.Action, out var parsed))
            {
                vm.Binding = parsed;
                vm.ShortcutText = HotkeyParser.FormatBinding(parsed);
            }
            else
            {
                TransientNoticeRequested?.Invoke(this, (loc.Format("Capture_HotkeyInvalidFormat", vm.Title), true));
                vm.ShortcutText = HotkeyParser.FormatBinding(vm.Binding);
            }
        }

        PersistSettings();
        var statuses = _captureCoordinator.RefreshHotkeys();
        ApplyHotkeyStatuses(statuses);
    }

    [RelayCommand]
    private void ResetCaptureHotkeys()
    {
        CaptureHotkeys.Clear();
        foreach (var def in CaptureSettings.CreateDefaultHotkeys())
            CaptureHotkeys.Add(new HotkeyItemViewModel(def));
        PersistSettings();
        ApplyHotkeyStatuses(_captureCoordinator.RefreshHotkeys());
    }

    [RelayCommand]
    private void OpenWindowsKeyboardSettings()
    {
        // Opens Windows Accessibility Keyboard settings safely so user can decide about Print Screen — never modifies registry!
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ms-settings:easeofaccess-keyboard",
                UseShellExecute = true
            });
        }
        catch { }
    }

    [RelayCommand]
    private async Task CleanOldCapturesNowAsync()
    {
        var deleted = await _captureCoordinator.RunRetentionCleanupAsync();
        var loc = LocalizationService.Instance;
        var msg = deleted > 0
            ? loc.Format("Capture_RetentionCleanedNotice", deleted)
            : loc["Capture_RetentionNothingToClean"];
        TransientNoticeRequested?.Invoke(this, (msg, false));
    }
}
