using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Extractors;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class RecentDownloadItemViewModel : ObservableObject, IDraggableFileItem
{
    public string Id { get; init; } = string.Empty;

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _metadataLine = string.Empty;
    [ObservableProperty] private string? _thumbnailPath;
    [ObservableProperty] private DownloadStatus _status = DownloadStatus.Completed;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string? _filePath;
    [ObservableProperty] private string _url = string.Empty;
    [ObservableProperty] private bool _fileExists;

    public bool CanOpenFile => Status == DownloadStatus.Completed && FileExists;
    public bool CanDragOut => CanOpenFile;
    public bool CanSendToConverter => CanOpenFile && LocalMediaConverterService.IsSupportedMediaFile(FilePath);
    public string? DraggableFilePath => CanOpenFile ? FilePath : null;

    partial void OnStatusChanged(DownloadStatus value)
    {
        OnPropertyChanged(nameof(CanOpenFile));
        OnPropertyChanged(nameof(CanDragOut));
        OnPropertyChanged(nameof(CanSendToConverter));
    }

    partial void OnFileExistsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOpenFile));
        OnPropertyChanged(nameof(CanDragOut));
        OnPropertyChanged(nameof(CanSendToConverter));
    }

    partial void OnFilePathChanged(string? value)
    {
        OnPropertyChanged(nameof(CanSendToConverter));
    }
}

public sealed class ChapterChipViewModel
{
    public MediaChapter Model { get; }
    public string Title => Model.Title;
    public string StartLabel { get; }
    public string RangeLabel { get; }

    public ChapterChipViewModel(MediaChapter model)
    {
        Model = model;
        StartLabel = ByteFormatter.FormatTimestamp(model.StartSeconds);
        RangeLabel = $"{StartLabel} – {ByteFormatter.FormatTimestamp(model.EndSeconds)}";
    }
}

public sealed partial class SelectableMediaItemViewModel : ObservableObject
{
    public MediaItemInfo Model { get; }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isAlreadyDownloaded;

    [ObservableProperty]
    private string _alreadyDownloadedText = string.Empty;

    public string Title => Model.Title;
    public string Author => Model.Author;
    public string DurationText => Model.MediaKind is MediaKind.Image or MediaKind.Gif
        ? ResolutionText
        : ByteFormatter.FormatDuration(Model.Duration);
    public string ResolutionText => Model.Width is > 0 && Model.Height is > 0
        ? $"{Model.Width}×{Model.Height}"
        : Model.MaxHeight > 0 ? $"{Model.MaxHeight}p" : string.Empty;
    public string FormatBadge
    {
        get
        {
            var ext = Model.OriginalExtension ?? Model.DirectMediaExtension;
            if (!string.IsNullOrWhiteSpace(ext))
                return ext.TrimStart('.').ToUpperInvariant();
            return Model.MediaKind switch
            {
                MediaKind.Image => "JPG",
                MediaKind.Gif => "GIF",
                MediaKind.Audio => "AUDIO",
                _ => "MP4"
            };
        }
    }
    public string KindBadge => Model.MediaKind switch
    {
        MediaKind.Image => FormatBadge,
        MediaKind.Gif => "GIF",
        MediaKind.Audio => "AUDIO",
        _ => Model.MaxHeight > 0 ? $"{Model.MaxHeight}p" : FormatBadge
    };
    public string? ThumbnailPath => Model.LocalThumbnailPath;
    public bool HasPreviewAudio => !string.IsNullOrWhiteSpace(Model.PreviewAudioUrl);
    public string TrackPrefix => Model.TrackNumber is > 0 ? $"{Model.TrackNumber.Value:D2} · " : string.Empty;
    public string DisplayTitle => Model.TrackNumber is > 0 && Model.MediaKind == MediaKind.Audio
        ? $"{Model.TrackNumber.Value:D2} — {Model.Title}"
        : Model.Title;

    public SelectableMediaItemViewModel(MediaItemInfo model)
    {
        Model = model;
        _isSelected = model.IsSelected;
        Model.ThumbnailPathUpdated += (_, _) =>
        {
            var disp = Application.Current?.Dispatcher;
            if (disp is null || disp.CheckAccess())
                OnPropertyChanged(nameof(ThumbnailPath));
            else
                disp.BeginInvoke(() => OnPropertyChanged(nameof(ThumbnailPath)));
        };
    }

    partial void OnIsSelectedChanged(bool value)
    {
        Model.IsSelected = value;
    }

    [RelayCommand]
    private void ToggleSelect() => IsSelected = !IsSelected;
}

public sealed partial class RssFeedSubscriptionViewModel : ObservableObject
{
    public RssFeedSubscription Model { get; }
    public string Id => Model.Id;
    public string FeedUrl => Model.FeedUrl;
    public string Title => Model.Title;
    public string Author => Model.Author;
    public string? ArtworkUrl => Model.ArtworkUrl;

    [ObservableProperty] private bool _autoCheckEnabled;
    [ObservableProperty] private string _lastCheckedText = string.Empty;
    [ObservableProperty] private int _episodeCount;
    [ObservableProperty] private int _downloadedCount;
    [ObservableProperty] private bool _isChecking;

    public string MetaLine => $"{Author} · {LastCheckedText}";

    public RssFeedSubscriptionViewModel(RssFeedSubscription model)
    {
        Model = model;
        _autoCheckEnabled = model.AutoCheckEnabled;
        RefreshLabels();
    }

    public void RefreshLabels()
    {
        var loc = LocalizationService.Instance;
        LastCheckedText = Model.LastCheckedUtc.HasValue
            ? loc.Format("Rss_LastChecked", Model.LastCheckedUtc.Value.ToLocalTime().ToString("dd/MM HH:mm"))
            : loc["Rss_NeverChecked"];
        OnPropertyChanged(nameof(MetaLine));
    }
}

public sealed partial class HomeViewModel : ObservableObject
{
    private readonly IMediaAnalysisService _analysisService;
    private readonly IDownloadManager _downloadManager;
    private readonly IHistoryRepository _historyRepo;
    private readonly IDependencyManager _dependencyManager;
    private readonly IRssSubscriptionService _rssService;
    private readonly IProfileService _profileService;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private readonly IDiagnosticsLogger _logger;
    private readonly IAutomationEngine? _automationEngine;
    private readonly IBookmarksRepository? _bookmarksRepo;
    private CancellationTokenSource? _analysisCts;
    private MediaPlayer? _audioPreviewPlayer;
    private DispatcherTimer? _audioPreviewTimer;
    private string? _loadedPreviewUrl;
    private DateTime _lastRecentRefreshUtc = DateTime.MinValue;
    private DateTime _lastPlatformsToggleUtc = DateTime.MinValue;
    private string _lastAnalyzedUrl = string.Empty;
    private bool _suppressDownloadProfileApply;

    public event EventHandler? NavigateToDownloadsRequested;
    public event EventHandler<string>? SendToConverterRequested;
    public event EventHandler<string>? InspectMediaRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;
    public event EventHandler<ImageConversionOperation>? QuickToolRequested;
    public event EventHandler<string>? OpenToolRequested;
    public event EventHandler? BookmarksChanged;

    public ObservableCollection<AutomationPipelineCardViewModel> QuickUrlPipelines { get; } = [];
    [ObservableProperty] private AutomationPipelineCardViewModel? _selectedQuickPipeline;
    [ObservableProperty] private bool _isQuickToolsDrawerOpen;
    public bool HasQuickUrlPipelines => QuickUrlPipelines.Count > 0;
    public bool ShowQuickToolsToggle => !HasAnalysisResult || HasQuickUrlPipelines;
    public bool ShowQuickToolsDivider => !HasAnalysisResult && HasQuickUrlPipelines;
    public bool CanRunQuickAutomation => !IsEnqueuing && SelectedQuickPipeline is not null && !string.IsNullOrWhiteSpace(UrlInput);
    public bool CanSaveBookmark => !string.IsNullOrWhiteSpace(UrlInput) || AnalysisResult is not null;

    public ObservableCollection<RecentDownloadItemViewModel> RecentDownloads { get; } = [];
    [ObservableProperty] private bool _hasRecentDownloads;

    [ObservableProperty] private string _urlInput = string.Empty;
    [ObservableProperty] private MediaCategory _selectedCategoryHint = MediaCategory.Auto;
    [ObservableProperty] private string _detectedPlatformLabel = string.Empty;
    [ObservableProperty] private bool _isAnalyzing;
    [ObservableProperty] private bool _isEnqueuing;
    [ObservableProperty] private bool _isBatchPanelOpen;
    [ObservableProperty] private string _batchUrlsText = string.Empty;
    [ObservableProperty] private string _batchDetectedSummary = string.Empty;
    [ObservableProperty] private int _batchValidCount;
    [ObservableProperty] private DownloadMode _batchMode = DownloadMode.QuickMp4;
    [ObservableProperty] private VideoQualityPreset _batchVideoQuality = VideoQualityPreset.Best;
    [ObservableProperty] private AudioFormat _batchAudioFormat = AudioFormat.Mp3;
    [ObservableProperty] private string _batchOutputDirectory = string.Empty;
    [ObservableProperty] private bool _batchSkipDuplicates;
    [ObservableProperty] private bool _isPlatformsDialogOpen;

    // Analysis Result state
    [ObservableProperty] private MediaAnalysisResult? _analysisResult;
    [ObservableProperty] private bool _hasAnalysisResult;
    [ObservableProperty] private bool _isCollectionResult;
    [ObservableProperty] private string _previewTitle = string.Empty;
    [ObservableProperty] private string _previewAuthor = string.Empty;
    [ObservableProperty] private string _previewPlatform = string.Empty;
    [ObservableProperty] private string _previewDuration = "—";
    [ObservableProperty] private string _previewMaxResolution = "—";
    [ObservableProperty] private string? _previewThumbnailPath;
    [ObservableProperty] private string _previewExtractor = string.Empty;
    [ObservableProperty] private bool _showWatermarkFreeOption;

    // Output configuration
    [ObservableProperty] private DownloadMode _selectedMode = DownloadMode.QuickMp4;
    [ObservableProperty] private VideoQualityPreset _selectedQuality = VideoQualityPreset.Best;
    [ObservableProperty] private VideoContainer _selectedVideoContainer = VideoContainer.Mp4;
    [ObservableProperty] private AudioFormat _selectedAudioFormat = AudioFormat.Mp3;
    [ObservableProperty] private AudioBitrate _selectedAudioBitrate = AudioBitrate.Kbps320;
    [ObservableProperty] private VideoCodecPreference _selectedCodec = VideoCodecPreference.Auto;
    [ObservableProperty] private bool _preferWatermarkFree = true;
    [ObservableProperty] private bool _downloadSubtitles;
    [ObservableProperty] private string _subtitleLanguages = "pt,en,es";
    [ObservableProperty] private bool _embedSubtitles;
    [ObservableProperty] private bool _downloadThumbnail;
    [ObservableProperty] private bool _embedAudioCoverArt;
    [ObservableProperty] private bool _preserveMetadata = true;
    [ObservableProperty] private string _outputDirectory = string.Empty;
    [ObservableProperty] private string _outputDriveFreeSpaceText = string.Empty;

    // v2.0.5 Audio Track / Language Selection (anti auto-dub)
    public ObservableCollection<AudioTrackOption> AvailableAudioTracks { get; } = [];
    [ObservableProperty] private AudioTrackOption? _selectedAudioTrack;
    [ObservableProperty] private bool _hasMultipleAudioTracks;

    // v2.0.5 Playlist Search & Subfolder
    [ObservableProperty] private string _collectionSearchQuery = string.Empty;
    [ObservableProperty] private bool _createPlaylistSubfolder;

    // v2.1 Image & Gallery Controls
    [ObservableProperty] private bool _isCollectionGridView;
    [ObservableProperty] private bool _hasMoreGalleryItems;
    [ObservableProperty] private int _currentGalleryLimit = GalleryDlExtractor.DefaultMaxItems;
    [ObservableProperty] private ImageFormat _selectedImageFormat = ImageFormat.Original;
    [ObservableProperty] private int _selectedImageQuality = 90;
    [ObservableProperty] private bool _preserveImageMetadata = true;
    [ObservableProperty] private bool _organizeByAuthor;
    [ObservableProperty] private bool _organizeByAlbum;
    [ObservableProperty] private bool _organizeByDate;
    [ObservableProperty] private bool _exportGalleryAsZip;
    [ObservableProperty] private bool _keepFilesAfterZip = true;
    [ObservableProperty] private bool _showGalleryDlBanner;
    [ObservableProperty] private bool _isInstallingGalleryDl;
    [ObservableProperty] private string _galleryDlInstallStatusText = string.Empty;
    private string _errorResourceKey = string.Empty;

    // v2.2 Audio, Albums, Lyrics, Audio Preview & RSS Podcasts
    [ObservableProperty] private bool _preserveOriginalAudioQuality = true;
    [ObservableProperty] private bool _showAdvancedAudioParams;
    [ObservableProperty] private string _selectedAudioSampleRateKey = "0";
    [ObservableProperty] private string _selectedAudioChannelsKey = "0";
    [ObservableProperty] private string _selectedAudioVbrKey = "off";
    [ObservableProperty] private bool _normalizeDownloadedAudio;
    [ObservableProperty] private string _selectedLoudnessTargetKey = "-14";
    [ObservableProperty] private bool _saveLyricsWhenAvailable;
    [ObservableProperty] private bool _showLosslessFromLossyWarning;
    [ObservableProperty] private string _losslessFromLossyWarningText = string.Empty;
    [ObservableProperty] private bool _isAlbumResult;
    [ObservableProperty] private string _albumBadgeText = string.Empty;

    // Pre-download Audio Preview state
    [ObservableProperty] private string? _previewAudioUrl;
    [ObservableProperty] private string _previewAudioTitle = string.Empty;
    [ObservableProperty] private bool _isAudioPreviewPlaying;
    [ObservableProperty] private double _audioPreviewPositionSeconds;
    [ObservableProperty] private double _audioPreviewDurationSeconds;
    [ObservableProperty] private string _audioPreviewError = string.Empty;

    // RSS Podcast Subscriptions state
    [ObservableProperty] private bool _isPodcastsPanelOpen;
    [ObservableProperty] private bool _isCheckingPodcasts;
    [ObservableProperty] private bool _isRssFeedResult;
    [ObservableProperty] private bool _isCurrentRssSubscribed;
    [ObservableProperty] private string? _currentRssFeedId;
    public ObservableCollection<RssFeedSubscriptionViewModel> SubscribedPodcasts { get; } = [];
    public ObservableCollection<FilterOption> AudioSampleRateOptions { get; } = [];
    public ObservableCollection<FilterOption> AudioChannelOptions { get; } = [];
    public ObservableCollection<FilterOption> AudioVbrOptions { get; } = [];
    public ObservableCollection<FilterOption> LoudnessTargetOptions { get; } = [];

    // v2.3 HLS (.m3u8) Stream & Optional Referer + Saved Download Profiles
    [ObservableProperty] private bool _isHlsStreamResult;
    [ObservableProperty] private bool _isRefererPanelOpen;
    [ObservableProperty] private string _refererUrlInput = string.Empty;
    [ObservableProperty] private string _refererValidationError = string.Empty;
    [ObservableProperty] private MediaProfile? _selectedDownloadProfile;
    [ObservableProperty] private bool _isDownloadProfileEditorOpen;
    [ObservableProperty] private string _downloadProfileNameInput = string.Empty;
    public ObservableCollection<MediaProfile> SavedDownloadProfiles { get; } = [];

    // v2.0.5 Recent & Favorite Folders
    public ObservableCollection<string> RecentOutputDirectories { get; } = [];
    public ObservableCollection<string> FavoriteOutputDirectories { get; } = [];

    // Live Conversion Assessment
    [ObservableProperty] private bool _requiresConversion;
    [ObservableProperty] private string _estimatedSizeText = "—";
    [ObservableProperty] private string _effectiveQualityLabel = string.Empty;
    [ObservableProperty] private string _effectiveOutputExt = "MP4";
    [ObservableProperty] private string _conversionNotice = string.Empty;

    // Error Banner & yt-dlp Auto-Recovery
    [ObservableProperty] private DownloadErrorKind _errorKind = DownloadErrorKind.None;
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private string _errorTechnicalDetails = string.Empty;
    [ObservableProperty] private bool _showTechnicalDetails;
    [ObservableProperty] private bool _isRecoveringYtDlp;
    [ObservableProperty] private string _recoveryStatusText = string.Empty;

    // v2.0 Clip / Trim & Chapters
    [ObservableProperty] private bool _isClipPanelOpen;
    [ObservableProperty] private string _clipStartText = string.Empty;
    [ObservableProperty] private string _clipEndText = string.Empty;
    [ObservableProperty] private string _clipValidationError = string.Empty;
    [ObservableProperty] private string _clipRangeBadgeText = string.Empty;
    [ObservableProperty] private bool _hasChapters;
    [ObservableProperty] private string _chaptersHeaderText = string.Empty;

    // v2.0 Quick Thumbnail / Subtitle-only Extras
    [ObservableProperty] private bool _hasPreviewThumbnail;
    [ObservableProperty] private bool _hasSubtitlesOption;

    // v2.0 Duplicate Detection (SQLite History)
    [ObservableProperty] private HistoryEntry? _duplicateHistoryEntry;
    [ObservableProperty] private bool _hasDuplicateWarning;
    [ObservableProperty] private string _duplicateWarningText = string.Empty;
    [ObservableProperty] private bool _duplicateFileExists;
    [ObservableProperty] private int _collectionDuplicateCount;
    [ObservableProperty] private string _skipDuplicatesText = string.Empty;

    public ObservableCollection<SelectableMediaItemViewModel> CollectionItems { get; } = [];
    public ObservableCollection<SelectableMediaItemViewModel> FilteredCollectionItems { get; } = [];
    public ObservableCollection<ChapterChipViewModel> Chapters { get; } = [];
    public ObservableCollection<VideoQualityPreset> AvailableQualities { get; } = [];
    public IReadOnlyList<VideoQualityPreset> AllVideoQualities { get; } = Enum.GetValues<VideoQualityPreset>();
    public IReadOnlyList<PlatformDescriptor> PriorityPlatforms => PlatformRegistry.PriorityPlatforms;

    public IReadOnlyList<VideoContainer> VideoContainers { get; } = Enum.GetValues<VideoContainer>();
    public IReadOnlyList<AudioFormat> AudioFormats { get; } = Enum.GetValues<AudioFormat>();
    public IReadOnlyList<AudioBitrate> AudioBitrates { get; } = Enum.GetValues<AudioBitrate>();
    public IReadOnlyList<VideoCodecPreference> VideoCodecs { get; } = Enum.GetValues<VideoCodecPreference>();
    public IReadOnlyList<ImageFormat> ImageDownloadFormats { get; } =
        [ImageFormat.Original, ImageFormat.Jpg, ImageFormat.Png, ImageFormat.WebP, ImageFormat.Avif];

    public bool IsHintAuto => SelectedCategoryHint == MediaCategory.Auto;
    public bool IsHintVideo => SelectedCategoryHint == MediaCategory.Video;
    public bool IsHintAudio => SelectedCategoryHint == MediaCategory.Audio;
    public bool IsHintImage => SelectedCategoryHint == MediaCategory.Image;

    public bool IsQuickMode => SelectedMode == DownloadMode.QuickMp4;
    public bool IsVideoMode => SelectedMode == DownloadMode.Video;
    public bool IsAudioMode => SelectedMode == DownloadMode.AudioOnly;
    public bool IsImageMode => SelectedMode == DownloadMode.ImageOrCarousel;
    public bool HasImageItemsInResult => AnalysisResult?.Items.Any(i => i.MediaKind is MediaKind.Image or MediaKind.Gif) == true;
    public bool ShowImageControls => IsImageMode || (IsCollectionResult && HasImageItemsInResult);
    public bool ShowImageQualitySlider => ShowImageControls && SelectedImageFormat is ImageFormat.Jpg or ImageFormat.WebP or ImageFormat.Avif;
    public bool ShowGalleryZipOption => IsCollectionResult && ShowImageControls;
    public bool ShowKeepFilesAfterZipOption => ShowGalleryZipOption && ExportGalleryAsZip;
    public bool IsCollectionListView => !IsCollectionGridView;
    public bool IsBatchVideoMode => BatchMode is DownloadMode.QuickMp4 or DownloadMode.Video;
    public bool IsBatchAudioMode => BatchMode == DownloadMode.AudioOnly;
    public bool ShowVideoQualitySelector => SelectedMode is DownloadMode.QuickMp4 or DownloadMode.Video;
    public bool ShowAudioTrackSelector => HasMultipleAudioTracks && !IsImageMode;
    public bool ShowSubtitlesCheckbox => !IsImageMode && !IsAudioMode;
    public bool ShowEmbedSubtitlesCheckbox => ShowSubtitlesCheckbox && DownloadSubtitles;
    public bool ShowEmbedAudioCoverArtCheckbox => IsAudioMode && (PreserveOriginalAudioQuality || YtDlpArgumentBuilder.SupportsEmbeddedCoverArt(SelectedAudioFormat) || SelectedAudioFormat is AudioFormat.Aiff or AudioFormat.Wma);
    public bool ShowAudioTargetFormatPickers => IsAudioMode && !PreserveOriginalAudioQuality;
    public bool ShowAudioBitratePicker => ShowAudioTargetFormatPickers && !FormatSelectionEngine.IsLosslessAudioFormat(SelectedAudioFormat) && SelectedAudioVbrKey == "off";
    public bool ShowAudioVbrPicker => ShowAudioTargetFormatPickers && FormatSelectionEngine.SupportsAudioVbr(SelectedAudioFormat);
    public bool ShowAudioLoudnessTarget => IsAudioMode && NormalizeDownloadedAudio;
    public bool CanPlayAudioPreview => !string.IsNullOrWhiteSpace(PreviewAudioUrl);
    public string AudioPreviewTimeText => AudioPreviewDurationSeconds > 0
        ? $"{ByteFormatter.FormatTimestamp(AudioPreviewPositionSeconds)} / {ByteFormatter.FormatTimestamp(AudioPreviewDurationSeconds)}"
        : ByteFormatter.FormatTimestamp(AudioPreviewPositionSeconds);
    public bool HasSubscribedPodcasts => SubscribedPodcasts.Count > 0;
    public bool ShowRefererSection => HlsStreamHelper.IsHlsUrl(UrlInput) || IsHlsStreamResult || ErrorKind == DownloadErrorKind.AccessRestricted;
    public bool HasSavedDownloadProfiles => SavedDownloadProfiles.Count > 0;
    public bool HasSelectedDownloadProfile => SelectedDownloadProfile is not null && !SelectedDownloadProfile.IsBuiltIn;
    public string FollowPodcastButtonText => LocalizationService.Instance[IsCurrentRssSubscribed ? "Rss_FollowingPodcast" : "Rss_FollowPodcast"];
    public bool CanRecoverYtDlp => ErrorKind == DownloadErrorKind.OutdatedDependencies &&
                                   !string.Equals(_errorResourceKey, "Error_MissingGalleryDl", StringComparison.Ordinal) &&
                                   !IsRecoveringYtDlp;
    public bool CanInstallGalleryDl => ShowGalleryDlBanner && !IsInstallingGalleryDl;
    public bool IsCurrentFolderFavorite => FavoriteOutputDirectories.Any(d =>
        string.Equals(d, NormalizeDirectoryPath(OutputDirectory), StringComparison.OrdinalIgnoreCase));
    public bool CanUseClip => HasAnalysisResult && !IsCollectionResult && !IsImageMode;
    public bool HasCollectionDuplicates => CollectionDuplicateCount > 0;
    public int SelectedCollectionCount => CollectionItems.Count(i => i.IsSelected);
    public bool CanAnalyze => !IsAnalyzing && !IsEnqueuing && !string.IsNullOrWhiteSpace(UrlInput);
    public bool CanStartDownload => HasAnalysisResult && !IsEnqueuing && (!IsCollectionResult || SelectedCollectionCount > 0);
    public bool CanEnqueueBatch => !IsEnqueuing && BatchValidCount > 0;
    public bool IsCurrentUrlAnalyzed => HasAnalysisResult && !IsAnalyzing &&
        !string.IsNullOrWhiteSpace(_lastAnalyzedUrl) &&
        string.Equals(
            UrlValidator.CanonicalizeUrlKey(UrlInput.Trim()),
            UrlValidator.CanonicalizeUrlKey(_lastAnalyzedUrl),
            StringComparison.Ordinal);

    public string DownloadButtonText
    {
        get
        {
            var loc = LocalizationService.Instance;
            if (IsEnqueuing)
                return loc["Home_Enqueuing"];
            if (IsCollectionResult)
                return loc.Format("Preview_DownloadSelected", SelectedCollectionCount);
            return loc["Preview_DownloadNow"];
        }
    }

    public HomeViewModel(
        IMediaAnalysisService analysisService,
        IDownloadManager downloadManager,
        IHistoryRepository historyRepo,
        IDependencyManager dependencyManager,
        IRssSubscriptionService rssService,
        IProfileService profileService,
        ISettingsService settingsService,
        ShellService shell,
        IDiagnosticsLogger logger,
        IAutomationEngine? automationEngine = null,
        IBookmarksRepository? bookmarksRepo = null)
    {
        _analysisService = analysisService;
        _downloadManager = downloadManager;
        _historyRepo = historyRepo;
        _dependencyManager = dependencyManager;
        _rssService = rssService;
        _profileService = profileService;
        _settingsService = settingsService;
        _shell = shell;
        _logger = logger;
        _automationEngine = automationEngine;
        _bookmarksRepo = bookmarksRepo;

        if (_automationEngine is not null)
            _automationEngine.PipelinesChanged += (_, _) => _ = RefreshAutomationsAsync();

        _profileService.ProfilesChanged += (_, _) => _ = RefreshProfilesAsync();
        RebuildAudioOptionLabels();
        SyncDefaultsFromSettings(settingsService.Current);
        settingsService.SettingsChanged += (_, s) =>
        {
            var disp = Application.Current?.Dispatcher;
            if (disp is null || disp.CheckAccess())
                SyncDefaultsFromSettingsIfIdle(s);
            else
                disp.BeginInvoke(() => SyncDefaultsFromSettingsIfIdle(s));
        };
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RebuildAudioOptionLabels();
            RecalculateAssessment();
            ValidateClipInputs();
            UpdateOutputDriveFreeSpace();
            if (AnalysisResult is not null && AnalysisResult.IsCollection)
                PreviewDuration = LocalizationService.Instance.Format("Preview_ItemsCount", AnalysisResult.Items.Count);
            if (IsAlbumResult && AnalysisResult is not null)
                AlbumBadgeText = LocalizationService.Instance.Format("Audio_AlbumBadge", AnalysisResult.Items.Count);
            foreach (var pod in SubscribedPodcasts)
                pod.RefreshLabels();
            OnPropertyChanged(nameof(FollowPodcastButtonText));
            OnPropertyChanged(nameof(DownloadButtonText));
            _ = RefreshRecentDownloadsAsync();
        };

        SubscribedPodcasts.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasSubscribedPodcasts));

        _downloadManager.JobAdded += (_, _) => _ = RefreshRecentDownloadsAsync();
        _downloadManager.JobCompleted += (_, _) =>
        {
            _ = RefreshRecentDownloadsAsync();
            Application.Current?.Dispatcher.BeginInvoke(UpdateOutputDriveFreeSpace);
        };
        _downloadManager.JobFailed += (_, _) => _ = RefreshRecentDownloadsAsync();
        _downloadManager.JobRemoved += (_, _) => _ = RefreshRecentDownloadsAsync();
        _downloadManager.JobUpdated += (_, _) =>
        {
            if ((DateTime.UtcNow - _lastRecentRefreshUtc).TotalMilliseconds > 500)
                _ = RefreshRecentDownloadsAsync();
        };
    }

    public Task RefreshRecentDownloadsAsync()
    {
        _lastRecentRefreshUtc = DateTime.UtcNow;
        try
        {
            var loc = LocalizationService.Instance;
            var recentData = _downloadManager.GetSnapshot()
                .Take(4)
                .Select(job =>
                {
                    var metaParts = new[]
                    {
                        job.FormatLabel,
                        job.QualityLabel,
                        job.TotalBytes is > 0 ? ByteFormatter.FormatBytes(job.TotalBytes) : null
                    }.Where(s => !string.IsNullOrWhiteSpace(s) && s != "—");

                    var statusText = job.Status == DownloadStatus.Downloading
                        ? (job.ProgressPercent >= 0 ? $"{loc["Status_Downloading"]} {job.ProgressPercent:F0}%" : loc["Status_Downloading"])
                        : loc[$"Status_{job.Status}"];

                    var exists = !string.IsNullOrWhiteSpace(job.OutputFilePath) && File.Exists(job.OutputFilePath);

                    return (
                        job.Id,
                        Title: string.IsNullOrWhiteSpace(job.Title) ? job.FileName : job.Title,
                        MetadataLine: string.Join(" · ", metaParts),
                        ThumbnailPath: job.LocalThumbnailPath,
                        job.Status,
                        StatusText: statusText,
                        FilePath: job.OutputFilePath,
                        job.Url,
                        FileExists: exists);
                })
                .ToList();

            void ApplyInPlace()
            {
                // Update RecentDownloads in-place by Id so UI controls, decoded thumbnails, and open ContextMenus stay intact (P2-02)
                var validIds = new HashSet<string>(recentData.Select(r => r.Id), StringComparer.Ordinal);
                for (var i = RecentDownloads.Count - 1; i >= 0; i--)
                {
                    if (!validIds.Contains(RecentDownloads[i].Id))
                        RecentDownloads.RemoveAt(i);
                }

                for (var i = 0; i < recentData.Count; i++)
                {
                    var d = recentData[i];
                    var existingIdx = -1;
                    for (var j = 0; j < RecentDownloads.Count; j++)
                    {
                        if (RecentDownloads[j].Id == d.Id)
                        {
                            existingIdx = j;
                            break;
                        }
                    }

                    RecentDownloadItemViewModel vm;
                    if (existingIdx >= 0)
                    {
                        vm = RecentDownloads[existingIdx];
                        if (existingIdx != i)
                            RecentDownloads.Move(existingIdx, i);
                    }
                    else
                    {
                        vm = new RecentDownloadItemViewModel { Id = d.Id };
                        RecentDownloads.Insert(i, vm);
                    }

                    vm.Title = d.Title;
                    vm.MetadataLine = d.MetadataLine;
                    vm.ThumbnailPath = d.ThumbnailPath;
                    vm.Status = d.Status;
                    vm.StatusText = d.StatusText;
                    vm.FilePath = d.FilePath;
                    vm.Url = d.Url;
                    vm.FileExists = d.FileExists;
                }

                HasRecentDownloads = RecentDownloads.Count > 0;
            }

            var disp = Application.Current?.Dispatcher;
            if (disp is null || disp.CheckAccess())
                ApplyInPlace();
            else
                disp.BeginInvoke(ApplyInPlace);
        }
        catch
        {
            // Non-fatal UI refresh
        }

        return Task.CompletedTask;
    }

    [RelayCommand] private void ViewAllDownloads() => NavigateToDownloadsRequested?.Invoke(this, EventArgs.Empty);
    [RelayCommand] private void OpenRecentFile(RecentDownloadItemViewModel? item) => _shell.OpenFile(item?.FilePath);
    [RelayCommand] private void OpenRecentFolder(RecentDownloadItemViewModel? item) => _shell.OpenInExplorer(item?.FilePath);
    [RelayCommand] private void CopyRecentLink(RecentDownloadItemViewModel? item) => _shell.CopyTextSafely(item?.Url);
    [RelayCommand]
    private void CopyRecentFile(RecentDownloadItemViewModel? item)
    {
        if (item?.CanOpenFile != true || string.IsNullOrWhiteSpace(item.FilePath))
            return;
        if (_shell.CopyFileToClipboard(item.FilePath) > 0)
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Notice_FileCopied"], false));
    }
    [RelayCommand]
    private void SendRecentToConverter(RecentDownloadItemViewModel? item)
    {
        if (item?.CanSendToConverter == true && !string.IsNullOrWhiteSpace(item.FilePath))
            SendToConverterRequested?.Invoke(this, item.FilePath);
    }
    [RelayCommand]
    private void InspectRecentMedia(RecentDownloadItemViewModel? item)
    {
        if (item?.CanOpenFile == true && !string.IsNullOrWhiteSpace(item.FilePath))
            InspectMediaRequested?.Invoke(this, item.FilePath);
    }
    [RelayCommand] private Task RedownloadRecentAsync(RecentDownloadItemViewModel? item) =>
        item is null ? Task.CompletedTask : AnalyzeUrlExternalAsync(item.Url);
    [RelayCommand] private Task RemoveRecentAsync(RecentDownloadItemViewModel? item) =>
        string.IsNullOrWhiteSpace(item?.Id) ? Task.CompletedTask : _downloadManager.RemoveAsync(item.Id);

    [RelayCommand]
    private async Task ClearRecentAsync()
    {
        var removableIds = _downloadManager.GetSnapshot()
            .Where(j => j.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled)
            .Select(j => j.Id)
            .ToList();

        if (removableIds.Count == 0)
            return;

        var loc = LocalizationService.Instance;
        var confirm = MessageBox.Show(
            loc["Home_ClearRecentConfirm"],
            loc["Home_ClearRecent"],
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        foreach (var id in removableIds)
        {
            await _downloadManager.RemoveAsync(id);
        }
    }

    [RelayCommand]
    private void OpenOutputDirectory()
    {
        var dir = string.IsNullOrWhiteSpace(OutputDirectory)
            ? _settingsService.Current.OutputDirectory
            : OutputDirectory;
        _shell.OpenDirectory(dir);
    }

    private void SyncDefaultsFromSettingsIfIdle(AppSettings s)
    {
        SyncFolderShortcuts(s);
        // Never wipe active analysis selections when settings are saved (P2-04)
        if (!HasAnalysisResult)
        {
            SyncDefaultsFromSettings(s);
        }
        else
        {
            BatchMode = s.DefaultDownloadMode;
            RecalculateAssessment();
        }
    }

    private void SyncDefaultsFromSettings(AppSettings s)
    {
        OutputDirectory = s.OutputDirectory;
        BatchOutputDirectory = s.OutputDirectory;
        SelectedMode = s.DefaultDownloadMode;
        BatchMode = s.DefaultDownloadMode;
        BatchVideoQuality = s.DefaultVideoQuality;
        BatchAudioFormat = s.DefaultAudioFormat;
        SelectedQuality = s.DefaultVideoQuality;
        SelectedVideoContainer = s.DefaultVideoContainer;
        SelectedAudioFormat = s.DefaultAudioFormat;
        SelectedAudioBitrate = s.DefaultAudioBitrate;
        SelectedCodec = s.DefaultVideoCodec;
        DownloadSubtitles = s.AutoDownloadSubtitles;
        SubtitleLanguages = s.SubtitleLanguages;
        EmbedSubtitles = s.EmbedSubtitles;
        DownloadThumbnail = s.DownloadThumbnail;
        EmbedAudioCoverArt = s.EmbedAudioCoverArt;
        CreatePlaylistSubfolder = s.CreatePlaylistSubfolder;
        PreserveMetadata = s.PreserveMetadata;
        SelectedImageFormat = s.DefaultImageFormat;
        SelectedImageQuality = Math.Clamp(s.DefaultImageQuality, 1, 100);
        PreserveImageMetadata = s.PreserveImageMetadata;
        OrganizeByAuthor = s.OrganizeByAuthor;
        OrganizeByAlbum = s.OrganizeByAlbum;
        OrganizeByDate = s.OrganizeByDate;
        ExportGalleryAsZip = s.ExportGalleryAsZip;
        KeepFilesAfterZip = s.KeepFilesAfterZip;
        PreserveOriginalAudioQuality = s.AudioPreserveOriginalQuality;
        SelectedAudioSampleRateKey = FormatSelectionEngine.NormalizeAudioSampleRateForFormat(SelectedAudioFormat, s.DefaultAudioSampleRate)
            .ToString(CultureInfo.InvariantCulture);
        SelectedAudioChannelsKey = s.DefaultAudioChannels.ToString(CultureInfo.InvariantCulture);
        SelectedAudioVbrKey = s.DefaultAudioVbrQuality.HasValue
            ? s.DefaultAudioVbrQuality.Value.ToString(CultureInfo.InvariantCulture)
            : "off";
        NormalizeDownloadedAudio = s.NormalizeDownloadedAudio;
        SelectedLoudnessTargetKey = ((int)Math.Round(LocalMediaConverterService.NormalizeLoudnessTargetLufs(s.DefaultLoudnessTargetLufs))).ToString(CultureInfo.InvariantCulture);
        SaveLyricsWhenAvailable = s.SaveLyricsWhenAvailable;
        SyncFolderShortcuts(s);
        UpdateOutputDriveFreeSpace();
    }

    private void RebuildAudioOptionLabels()
    {
        var loc = LocalizationService.Instance;
        var curCh = SelectedAudioChannelsKey;
        var curVbr = SelectedAudioVbrKey;
        var curLufs = SelectedLoudnessTargetKey;

        RebuildAudioSampleRateOptionsForFormat();

        AudioChannelOptions.Clear();
        AudioChannelOptions.Add(new("0", loc["Audio_ChannelsOriginal"]));
        AudioChannelOptions.Add(new("2", loc["Audio_ChannelsStereo"]));
        AudioChannelOptions.Add(new("1", loc["Audio_ChannelsMono"]));

        AudioVbrOptions.Clear();
        AudioVbrOptions.Add(new("off", loc["Audio_VbrOff"]));
        AudioVbrOptions.Add(new("0", loc["Audio_VbrBest"]));
        AudioVbrOptions.Add(new("2", loc["Audio_VbrHigh"]));
        AudioVbrOptions.Add(new("4", loc["Audio_VbrBalanced"]));
        AudioVbrOptions.Add(new("6", loc["Audio_VbrCompact"]));

        LoudnessTargetOptions.Clear();
        LoudnessTargetOptions.Add(new("-14", loc["Audio_Lufs14"]));
        LoudnessTargetOptions.Add(new("-16", loc["Audio_Lufs16"]));
        LoudnessTargetOptions.Add(new("-23", loc["Audio_Lufs23"]));

        SelectedAudioChannelsKey = string.IsNullOrWhiteSpace(curCh) ? "0" : curCh;
        SelectedAudioVbrKey = string.IsNullOrWhiteSpace(curVbr) ? "off" : curVbr;
        SelectedLoudnessTargetKey = string.IsNullOrWhiteSpace(curLufs) ? "-14" : curLufs;
    }

    private void RebuildAudioSampleRateOptionsForFormat()
    {
        var loc = LocalizationService.Instance;
        var curRaw = int.TryParse(SelectedAudioSampleRateKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        var normalized = FormatSelectionEngine.NormalizeAudioSampleRateForFormat(SelectedAudioFormat, curRaw);

        AudioSampleRateOptions.Clear();
        foreach (var sr in FormatSelectionEngine.GetSupportedAudioSampleRates(SelectedAudioFormat))
        {
            var label = sr switch
            {
                0 => loc["Audio_SampleRateOriginal"],
                44100 => "44.1 kHz",
                48000 => "48 kHz",
                _ => $"{sr / 1000.0:0.#} kHz"
            };
            AudioSampleRateOptions.Add(new(sr.ToString(CultureInfo.InvariantCulture), label));
        }

        SelectedAudioSampleRateKey = normalized.ToString(CultureInfo.InvariantCulture);
    }

    private void SyncFolderShortcuts(AppSettings s)
    {
        RecentOutputDirectories.Clear();
        foreach (var d in s.RecentOutputDirectories ?? [])
            RecentOutputDirectories.Add(d);

        FavoriteOutputDirectories.Clear();
        foreach (var d in s.FavoriteOutputDirectories ?? [])
            FavoriteOutputDirectories.Add(d);

        OnPropertyChanged(nameof(IsCurrentFolderFavorite));
    }

    private void UpdateOutputDriveFreeSpace()
    {
        var dir = string.IsNullOrWhiteSpace(OutputDirectory)
            ? _settingsService.Current.OutputDirectory
            : OutputDirectory;
        var info = StorageMaintenanceService.GetDriveFreeSpace(dir);
        OutputDriveFreeSpaceText = info is not null
            ? LocalizationService.Instance.Format("Storage_FreeSpaceShort", ByteFormatter.FormatBytes(info.AvailableBytes), info.DriveName)
            : string.Empty;
    }

    private static string NormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try { return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return path.Trim(); }
    }

    partial void OnUrlInputChanged(string value)
    {
        var validation = UrlValidator.Validate(value);
        DetectedPlatformLabel = validation.IsValid && validation.NormalizedUri is not null
            ? (HlsStreamHelper.IsHlsUrl(validation.NormalizedUri) ? "HLS (.m3u8)" : PlatformRegistry.Detect(validation.NormalizedUri).DisplayName)
            : string.Empty;
        OnPropertyChanged(nameof(CanAnalyze));
        OnPropertyChanged(nameof(IsCurrentUrlAnalyzed));
        OnPropertyChanged(nameof(ShowRefererSection));
        OnPropertyChanged(nameof(CanRunQuickAutomation));
        OnPropertyChanged(nameof(CanSaveBookmark));
    }

    partial void OnSelectedQuickPipelineChanged(AutomationPipelineCardViewModel? value) =>
        OnPropertyChanged(nameof(CanRunQuickAutomation));

    public async Task RefreshAutomationsAsync()
    {
        if (_automationEngine is null) return;
        try
        {
            var pipelines = await _automationEngine.GetPipelinesAsync();
            var urlCards = pipelines
                .Where(p => p.IsEnabled)
                .Select(p => new AutomationPipelineCardViewModel(p, _automationEngine.GetMissingOptionalComponents(p)))
                .Where(c => c.AcceptsUrlInput)
                .ToList();

            var disp = Application.Current?.Dispatcher;
            void Apply()
            {
                var prevId = SelectedQuickPipeline?.Id;
                QuickUrlPipelines.Clear();
                foreach (var c in urlCards)
                    QuickUrlPipelines.Add(c);
                SelectedQuickPipeline = QuickUrlPipelines.FirstOrDefault(c => c.Id == prevId) ?? QuickUrlPipelines.FirstOrDefault();
                OnPropertyChanged(nameof(HasQuickUrlPipelines));
                OnPropertyChanged(nameof(ShowQuickToolsToggle));
                OnPropertyChanged(nameof(ShowQuickToolsDivider));
                OnPropertyChanged(nameof(CanRunQuickAutomation));
            }
            if (disp is null || disp.CheckAccess()) Apply();
            else await disp.InvokeAsync(Apply);
        }
        catch
        {
            // Non-fatal automation load error
        }
    }

    [RelayCommand]
    private async Task RunQuickAutomationAsync(AutomationPipelineCardViewModel? card)
    {
        if (_automationEngine is null) return;
        var loc = LocalizationService.Instance;
        var target = card ?? SelectedQuickPipeline;
        if (target is null) return;

        var rawUrl = !string.IsNullOrWhiteSpace(UrlInput)
            ? UrlInput.Trim()
            : AnalysisResult?.SourceUrl ?? string.Empty;
        var check = UrlValidator.Validate(rawUrl);
        if (!check.IsValid || check.NormalizedUri is null)
        {
            TransientNoticeRequested?.Invoke(this, (loc["Error_InvalidUrl"], true));
            return;
        }

        try
        {
            await _automationEngine.StartRunAsync(target.Id, check.NormalizedUri.AbsoluteUri);
            IsQuickToolsDrawerOpen = false;
            TransientNoticeRequested?.Invoke(this, (loc.Format("Automation_RunStarted", target.Name), false));
            NavigateToDownloadsRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            TransientNoticeRequested?.Invoke(this, (ex.Message, true));
        }
    }

    [RelayCommand]
    private async Task SaveUrlBookmarkAsync()
    {
        if (_bookmarksRepo is null) return;
        var loc = LocalizationService.Instance;
        var rawUrl = !string.IsNullOrWhiteSpace(UrlInput)
            ? UrlInput.Trim()
            : AnalysisResult?.SourceUrl ?? string.Empty;
        var check = UrlValidator.Validate(rawUrl);
        if (!check.IsValid || check.NormalizedUri is null)
        {
            TransientNoticeRequested?.Invoke(this, (loc["Error_InvalidUrl"], true));
            return;
        }

        var uri = check.NormalizedUri;
        var platform = PlatformRegistry.Detect(uri);
        var title = !string.IsNullOrWhiteSpace(PreviewTitle) && IsCurrentUrlAnalyzed
            ? PreviewTitle
            : uri.Host + uri.AbsolutePath;

        var existing = await _bookmarksRepo.FindByUrlAsync(uri.AbsoluteUri);
        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(PreviewTitle) && IsCurrentUrlAnalyzed)
                existing.Title = PreviewTitle;
            await _bookmarksRepo.UpsertAsync(existing);
        }
        else
        {
            await _bookmarksRepo.UpsertAsync(new BookmarkItem
            {
                Url = uri.AbsoluteUri,
                NormalizedUrl = UrlValidator.CanonicalizeUrlKey(uri),
                Title = title,
                PlatformId = platform.Id,
                PlatformName = platform.DisplayName,
                FolderTag = string.Empty
            });
        }

        BookmarksChanged?.Invoke(this, EventArgs.Empty);
        TransientNoticeRequested?.Invoke(this, (loc["Bookmarks_SavedNotice"], false));
    }

    partial void OnErrorKindChanged(DownloadErrorKind value)
    {
        OnPropertyChanged(nameof(CanRecoverYtDlp));
        OnPropertyChanged(nameof(ShowRefererSection));
        if (value == DownloadErrorKind.AccessRestricted)
            IsRefererPanelOpen = true;
    }

    partial void OnIsHlsStreamResultChanged(bool value) => OnPropertyChanged(nameof(ShowRefererSection));

    partial void OnRefererUrlInputChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            RefererValidationError = string.Empty;
            return;
        }

        var check = UrlValidator.ValidateReferer(value);
        RefererValidationError = check.IsValid ? string.Empty : LocalizationService.Instance["Error_InvalidReferer"];
    }

    [RelayCommand]
    private void ToggleRefererPanel() => IsRefererPanelOpen = !IsRefererPanelOpen;

    [RelayCommand]
    private void CloseRefererPanel() => IsRefererPanelOpen = false;

    public async Task RefreshProfilesAsync()
    {
        try
        {
            var profiles = await _profileService.GetProfilesAsync(MediaProfileScope.Download);
            var disp = Application.Current?.Dispatcher;
            void Apply()
            {
                var prevId = SelectedDownloadProfile?.Id;
                _suppressDownloadProfileApply = true;
                try
                {
                    SavedDownloadProfiles.Clear();
                    foreach (var p in profiles)
                        SavedDownloadProfiles.Add(p);
                    SelectedDownloadProfile = prevId is not null ? SavedDownloadProfiles.FirstOrDefault(p => p.Id == prevId) : null;
                    OnPropertyChanged(nameof(HasSavedDownloadProfiles));
                    OnPropertyChanged(nameof(HasSelectedDownloadProfile));
                }
                finally
                {
                    _suppressDownloadProfileApply = false;
                }
            }
            if (disp is null || disp.CheckAccess()) Apply();
            else await disp.InvokeAsync(Apply);
        }
        catch
        {
            // Non-fatal profile load error
        }
    }

    partial void OnSelectedDownloadProfileChanged(MediaProfile? value)
    {
        OnPropertyChanged(nameof(HasSelectedDownloadProfile));
        if (_suppressDownloadProfileApply || value is null)
            return;

        var cfg = ProfileService.DeserializeConfig<DownloadProfileConfig>(value.ConfigJson);
        if (cfg is null)
            return;

        SelectedMode = cfg.Mode;
        SelectedQuality = cfg.VideoQuality;
        SelectedVideoContainer = cfg.VideoContainer;
        SelectedCodec = cfg.CodecPreference;
        SelectedAudioFormat = cfg.AudioFormat;
        SelectedAudioBitrate = cfg.AudioBitrate;
        PreserveOriginalAudioQuality = cfg.PreserveOriginalAudioQuality;
        SelectedAudioSampleRateKey = FormatSelectionEngine.NormalizeAudioSampleRateForFormat(SelectedAudioFormat, cfg.AudioSampleRate)
            .ToString(CultureInfo.InvariantCulture);
        SelectedAudioChannelsKey = cfg.AudioChannels.ToString(CultureInfo.InvariantCulture);
        SelectedAudioVbrKey = string.IsNullOrWhiteSpace(cfg.AudioVbrKey) ? "off" : cfg.AudioVbrKey;
        NormalizeDownloadedAudio = cfg.NormalizeAudio;
        SelectedLoudnessTargetKey = ((int)Math.Round(LocalMediaConverterService.NormalizeLoudnessTargetLufs(cfg.LoudnessTargetLufs))).ToString(CultureInfo.InvariantCulture);
        EmbedAudioCoverArt = cfg.EmbedAudioCoverArt;
        SaveLyricsWhenAvailable = cfg.SaveLyrics;
        DownloadSubtitles = cfg.DownloadSubtitles;
        EmbedSubtitles = cfg.EmbedSubtitles;
        DownloadThumbnail = cfg.DownloadThumbnail;
        PreserveMetadata = cfg.PreserveMetadata;
        SelectedImageFormat = cfg.ImageFormat;
        SelectedImageQuality = Math.Clamp(cfg.ImageQuality, 1, 100);
        PreserveImageMetadata = cfg.PreserveImageMetadata;
        ExportGalleryAsZip = cfg.ExportGalleryAsZip;
        if (!string.IsNullOrWhiteSpace(cfg.OutputDirectory))
            OutputDirectory = cfg.OutputDirectory;

        DownloadProfileNameInput = value.Name;
        RecalculateAssessment();
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Profile_AppliedNotice", value.Name), false));
    }

    private DownloadProfileConfig CaptureCurrentDownloadProfileConfig() => new()
    {
        Mode = SelectedMode,
        VideoQuality = SelectedQuality,
        VideoContainer = SelectedVideoContainer,
        CodecPreference = SelectedCodec,
        AudioFormat = SelectedAudioFormat,
        AudioBitrate = SelectedAudioBitrate,
        PreserveOriginalAudioQuality = PreserveOriginalAudioQuality,
        AudioSampleRate = ParseSampleRateKey(),
        AudioChannels = ParseChannelsKey(),
        AudioVbrKey = SelectedAudioVbrKey,
        NormalizeAudio = NormalizeDownloadedAudio,
        LoudnessTargetLufs = ParseLoudnessTargetKey(),
        EmbedAudioCoverArt = EmbedAudioCoverArt,
        SaveLyrics = SaveLyricsWhenAvailable,
        DownloadSubtitles = DownloadSubtitles,
        EmbedSubtitles = EmbedSubtitles,
        DownloadThumbnail = DownloadThumbnail,
        PreserveMetadata = PreserveMetadata,
        ImageFormat = SelectedImageFormat,
        ImageQuality = SelectedImageQuality,
        PreserveImageMetadata = PreserveImageMetadata,
        ExportGalleryAsZip = ExportGalleryAsZip,
        OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory
    };

    [RelayCommand]
    private void ToggleDownloadProfileEditor()
    {
        IsDownloadProfileEditorOpen = !IsDownloadProfileEditorOpen;
        if (IsDownloadProfileEditorOpen && string.IsNullOrWhiteSpace(DownloadProfileNameInput) && SelectedDownloadProfile is not null)
            DownloadProfileNameInput = SelectedDownloadProfile.Name;
    }

    [RelayCommand]
    private async Task SaveNewDownloadProfileAsync()
    {
        var name = DownloadProfileNameInput?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
            return;

        var cat = SelectedMode switch
        {
            DownloadMode.AudioOnly => MediaCategory.Audio,
            DownloadMode.ImageOrCarousel => MediaCategory.Image,
            _ => MediaCategory.Video
        };

        var saved = await _profileService.SaveProfileAsync(new MediaProfile
        {
            Name = name,
            Scope = MediaProfileScope.Download,
            MediaCategory = cat,
            ConfigJson = ProfileService.SerializeConfig(CaptureCurrentDownloadProfileConfig()),
            IsBuiltIn = false
        });

        await RefreshProfilesAsync();
        _suppressDownloadProfileApply = true;
        try { SelectedDownloadProfile = SavedDownloadProfiles.FirstOrDefault(p => p.Id == saved.Id); }
        finally { _suppressDownloadProfileApply = false; }
        IsDownloadProfileEditorOpen = false;
        DownloadProfileNameInput = string.Empty;
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Profile_SavedNotice", saved.Name), false));
    }

    [RelayCommand]
    private async Task UpdateSelectedDownloadProfileAsync()
    {
        if (SelectedDownloadProfile is null || SelectedDownloadProfile.IsBuiltIn)
            return;

        var name = string.IsNullOrWhiteSpace(DownloadProfileNameInput) ? SelectedDownloadProfile.Name : DownloadProfileNameInput.Trim();
        var cat = SelectedMode switch
        {
            DownloadMode.AudioOnly => MediaCategory.Audio,
            DownloadMode.ImageOrCarousel => MediaCategory.Image,
            _ => MediaCategory.Video
        };

        var saved = await _profileService.SaveProfileAsync(new MediaProfile
        {
            Id = SelectedDownloadProfile.Id,
            Name = name,
            Scope = MediaProfileScope.Download,
            MediaCategory = cat,
            ConfigJson = ProfileService.SerializeConfig(CaptureCurrentDownloadProfileConfig()),
            IsBuiltIn = false,
            CreatedAtUtc = SelectedDownloadProfile.CreatedAtUtc
        });

        await RefreshProfilesAsync();
        _suppressDownloadProfileApply = true;
        try { SelectedDownloadProfile = SavedDownloadProfiles.FirstOrDefault(p => p.Id == saved.Id); }
        finally { _suppressDownloadProfileApply = false; }
        IsDownloadProfileEditorOpen = false;
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Profile_SavedNotice", saved.Name), false));
    }

    [RelayCommand]
    private async Task DeleteSelectedDownloadProfileAsync()
    {
        if (SelectedDownloadProfile is null || SelectedDownloadProfile.IsBuiltIn)
            return;

        var name = SelectedDownloadProfile.Name;
        if (await _profileService.DeleteProfileAsync(SelectedDownloadProfile.Id))
        {
            SelectedDownloadProfile = null;
            DownloadProfileNameInput = string.Empty;
            IsDownloadProfileEditorOpen = false;
            await RefreshProfilesAsync();
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Profile_DeletedNotice", name), false));
        }
    }

    partial void OnIsAnalyzingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAnalyze));
        OnPropertyChanged(nameof(IsCurrentUrlAnalyzed));
    }

    partial void OnIsEnqueuingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAnalyze));
        OnPropertyChanged(nameof(CanStartDownload));
        OnPropertyChanged(nameof(CanEnqueueBatch));
        OnPropertyChanged(nameof(CanRunQuickAutomation));
        OnPropertyChanged(nameof(DownloadButtonText));
    }

    partial void OnBatchUrlsTextChanged(string value)
    {
        var urls = UrlValidator.ExtractValidUrls(value);
        BatchValidCount = urls.Count;
        BatchDetectedSummary = urls.Count > 0
            ? LocalizationService.Instance.Format("Home_BatchDetected", urls.Count)
            : string.Empty;
        OnPropertyChanged(nameof(CanEnqueueBatch));
    }

    partial void OnBatchModeChanged(DownloadMode value)
    {
        OnPropertyChanged(nameof(IsBatchVideoMode));
        OnPropertyChanged(nameof(IsBatchAudioMode));
    }

    partial void OnOutputDirectoryChanged(string value)
    {
        OnPropertyChanged(nameof(IsCurrentFolderFavorite));
        UpdateOutputDriveFreeSpace();
    }

    partial void OnHasMultipleAudioTracksChanged(bool value) =>
        OnPropertyChanged(nameof(ShowAudioTrackSelector));

    partial void OnSelectedAudioTrackChanged(AudioTrackOption? value) => RecalculateAssessment();

    partial void OnCollectionSearchQueryChanged(string value) => RebuildFilteredCollectionItems();

    partial void OnIsRecoveringYtDlpChanged(bool value) => OnPropertyChanged(nameof(CanRecoverYtDlp));
    partial void OnShowGalleryDlBannerChanged(bool value) => OnPropertyChanged(nameof(CanInstallGalleryDl));
    partial void OnIsInstallingGalleryDlChanged(bool value) => OnPropertyChanged(nameof(CanInstallGalleryDl));
    partial void OnIsCollectionGridViewChanged(bool value) => OnPropertyChanged(nameof(IsCollectionListView));
    partial void OnSelectedImageFormatChanged(ImageFormat value) => OnPropertyChanged(nameof(ShowImageQualitySlider));
    partial void OnExportGalleryAsZipChanged(bool value) => OnPropertyChanged(nameof(ShowKeepFilesAfterZipOption));

    partial void OnSelectedCategoryHintChanged(MediaCategory value)
    {
        OnPropertyChanged(nameof(IsHintAuto));
        OnPropertyChanged(nameof(IsHintVideo));
        OnPropertyChanged(nameof(IsHintAudio));
        OnPropertyChanged(nameof(IsHintImage));
    }

    partial void OnSelectedModeChanged(DownloadMode value)
    {
        OnPropertyChanged(nameof(IsQuickMode));
        OnPropertyChanged(nameof(IsVideoMode));
        OnPropertyChanged(nameof(IsAudioMode));
        OnPropertyChanged(nameof(IsImageMode));
        OnPropertyChanged(nameof(ShowImageControls));
        OnPropertyChanged(nameof(ShowImageQualitySlider));
        OnPropertyChanged(nameof(ShowGalleryZipOption));
        OnPropertyChanged(nameof(ShowKeepFilesAfterZipOption));
        OnPropertyChanged(nameof(ShowVideoQualitySelector));
        OnPropertyChanged(nameof(ShowAudioTrackSelector));
        OnPropertyChanged(nameof(ShowSubtitlesCheckbox));
        OnPropertyChanged(nameof(ShowEmbedSubtitlesCheckbox));
        OnPropertyChanged(nameof(ShowEmbedAudioCoverArtCheckbox));
        OnPropertyChanged(nameof(ShowAudioTargetFormatPickers));
        OnPropertyChanged(nameof(ShowAudioBitratePicker));
        OnPropertyChanged(nameof(ShowAudioVbrPicker));
        OnPropertyChanged(nameof(ShowAudioLoudnessTarget));
        OnPropertyChanged(nameof(CanUseClip));
        RecalculateAssessment();
    }

    partial void OnDownloadSubtitlesChanged(bool value) =>
        OnPropertyChanged(nameof(ShowEmbedSubtitlesCheckbox));

    partial void OnHasAnalysisResultChanged(bool value)
    {
        OnPropertyChanged(nameof(CanUseClip));
        OnPropertyChanged(nameof(CanStartDownload));
        OnPropertyChanged(nameof(CanSaveBookmark));
        OnPropertyChanged(nameof(DownloadButtonText));
        OnPropertyChanged(nameof(IsCurrentUrlAnalyzed));
        OnPropertyChanged(nameof(ShowQuickToolsToggle));
        OnPropertyChanged(nameof(ShowQuickToolsDivider));
    }

    partial void OnIsCollectionResultChanged(bool value)
    {
        OnPropertyChanged(nameof(CanUseClip));
        OnPropertyChanged(nameof(CanStartDownload));
        OnPropertyChanged(nameof(DownloadButtonText));
        OnPropertyChanged(nameof(ShowImageControls));
        OnPropertyChanged(nameof(ShowImageQualitySlider));
        OnPropertyChanged(nameof(ShowGalleryZipOption));
        OnPropertyChanged(nameof(ShowKeepFilesAfterZipOption));
    }
    partial void OnCollectionDuplicateCountChanged(int value) => OnPropertyChanged(nameof(HasCollectionDuplicates));
    partial void OnClipStartTextChanged(string value) => ValidateClipInputs();
    partial void OnClipEndTextChanged(string value) => ValidateClipInputs();

    partial void OnSelectedQualityChanged(VideoQualityPreset value) => RecalculateAssessment();
    partial void OnSelectedVideoContainerChanged(VideoContainer value) => RecalculateAssessment();
    partial void OnSelectedAudioFormatChanged(AudioFormat value)
    {
        RebuildAudioSampleRateOptionsForFormat();
        OnPropertyChanged(nameof(ShowEmbedAudioCoverArtCheckbox));
        OnPropertyChanged(nameof(ShowAudioBitratePicker));
        OnPropertyChanged(nameof(ShowAudioVbrPicker));
        RecalculateAssessment();
    }
    partial void OnSelectedAudioBitrateChanged(AudioBitrate value) => RecalculateAssessment();
    partial void OnPreserveOriginalAudioQualityChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmbedAudioCoverArtCheckbox));
        OnPropertyChanged(nameof(ShowAudioTargetFormatPickers));
        OnPropertyChanged(nameof(ShowAudioBitratePicker));
        OnPropertyChanged(nameof(ShowAudioVbrPicker));
        RecalculateAssessment();
    }
    partial void OnSelectedAudioSampleRateKeyChanged(string value) => RecalculateAssessment();
    partial void OnSelectedAudioChannelsKeyChanged(string value) => RecalculateAssessment();
    partial void OnSelectedAudioVbrKeyChanged(string value)
    {
        OnPropertyChanged(nameof(ShowAudioBitratePicker));
        RecalculateAssessment();
    }
    partial void OnNormalizeDownloadedAudioChanged(bool value) => OnPropertyChanged(nameof(ShowAudioLoudnessTarget));
    partial void OnPreviewAudioUrlChanged(string? value) => OnPropertyChanged(nameof(CanPlayAudioPreview));
    partial void OnAudioPreviewPositionSecondsChanged(double value) => OnPropertyChanged(nameof(AudioPreviewTimeText));
    partial void OnAudioPreviewDurationSecondsChanged(double value) => OnPropertyChanged(nameof(AudioPreviewTimeText));
    partial void OnIsCurrentRssSubscribedChanged(bool value) => OnPropertyChanged(nameof(FollowPodcastButtonText));
    partial void OnSelectedCodecChanged(VideoCodecPreference value) => RecalculateAssessment();
    partial void OnPreferWatermarkFreeChanged(bool value) => RecalculateAssessment();

    [RelayCommand]
    private void CloseDownloadProfileEditor() => IsDownloadProfileEditorOpen = false;

    [RelayCommand]
    private void ToggleAdvancedAudioParams() => ShowAdvancedAudioParams = !ShowAdvancedAudioParams;

    [RelayCommand]
    private void CloseAdvancedAudioParams() => ShowAdvancedAudioParams = false;

    [RelayCommand]
    private void ClosePodcastsPanel() => IsPodcastsPanelOpen = false;

    [RelayCommand]
    private async Task TogglePodcastsPanelAsync()
    {
        IsPodcastsPanelOpen = !IsPodcastsPanelOpen;
        if (IsPodcastsPanelOpen)
            await RefreshPodcastsAsync();
    }

    public async Task RefreshPodcastsAsync()
    {
        try
        {
            var feeds = await _rssService.GetSubscriptionsAsync();
            var vms = new List<RssFeedSubscriptionViewModel>(feeds.Count);
            foreach (var feed in feeds)
            {
                var eps = await _rssService.GetEpisodesAsync(feed.Id);
                var vm = new RssFeedSubscriptionViewModel(feed)
                {
                    EpisodeCount = eps.Count,
                    DownloadedCount = eps.Count(e => e.IsDownloaded)
                };
                vms.Add(vm);
            }

            void Apply()
            {
                SubscribedPodcasts.Clear();
                foreach (var vm in vms)
                    SubscribedPodcasts.Add(vm);
                OnPropertyChanged(nameof(HasSubscribedPodcasts));
            }

            var disp = Application.Current?.Dispatcher;
            if (disp is null || disp.CheckAccess()) Apply();
            else await disp.InvokeAsync(Apply);
        }
        catch
        {
            // Non-fatal RSS list refresh
        }
    }

    [RelayCommand]
    private async Task ToggleFollowCurrentPodcastAsync()
    {
        if (AnalysisResult is null || !AnalysisResult.IsRssFeed)
            return;

        var loc = LocalizationService.Instance;
        try
        {
            if (IsCurrentRssSubscribed && !string.IsNullOrWhiteSpace(CurrentRssFeedId))
            {
                var title = AnalysisResult.Title;
                await _rssService.UnsubscribeAsync(CurrentRssFeedId);
                IsCurrentRssSubscribed = false;
                CurrentRssFeedId = null;
                await RefreshPodcastsAsync();
                TransientNoticeRequested?.Invoke(this, (loc.Format("Rss_UnsubscribedNotice", title), false));
            }
            else
            {
                var check = await _rssService.SubscribeFromAnalysisAsync(AnalysisResult, OutputDirectory, autoCheckEnabled: false);
                IsCurrentRssSubscribed = true;
                CurrentRssFeedId = check.Feed.Id;
                await RefreshPodcastsAsync();
                TransientNoticeRequested?.Invoke(this, (loc.Format("Rss_SubscribedNotice", check.Feed.Title), false));
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Home", $"RSS follow/unfollow failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task OpenSubscribedPodcastAsync(RssFeedSubscriptionViewModel? sub)
    {
        if (sub is null)
            return;

        IsPodcastsPanelOpen = false;
        SelectedCategoryHint = MediaCategory.Audio;
        UrlInput = sub.FeedUrl;
        await AnalyzeAsync();
    }

    [RelayCommand]
    private async Task CheckSubscribedPodcastAsync(RssFeedSubscriptionViewModel? sub)
    {
        if (sub is null || sub.IsChecking)
            return;

        sub.IsChecking = true;
        var loc = LocalizationService.Instance;
        try
        {
            var result = await _rssService.CheckFeedAsync(sub.Id);
            await RefreshPodcastsAsync();
            if (result is not null)
            {
                var msg = result.NewEpisodes.Count > 0
                    ? loc.Format("Rss_NewEpisodesNotice", result.NewEpisodes.Count, result.Feed.Title)
                    : loc.Format("Rss_NoNewEpisodesNotice", result.Feed.Title);
                TransientNoticeRequested?.Invoke(this, (msg, false));
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Home", $"Check podcast failed: {ex.Message}");
            TransientNoticeRequested?.Invoke(this, (loc["Error_NetworkFailure"], true));
        }
        finally
        {
            sub.IsChecking = false;
        }
    }

    [RelayCommand]
    private async Task CheckAllPodcastsAsync()
    {
        if (IsCheckingPodcasts || SubscribedPodcasts.Count == 0)
            return;

        IsCheckingPodcasts = true;
        var loc = LocalizationService.Instance;
        try
        {
            var totalNew = 0;
            string? firstNewTitle = null;
            foreach (var sub in SubscribedPodcasts.ToList())
            {
                try
                {
                    var res = await _rssService.CheckFeedAsync(sub.Id);
                    if (res is { NewEpisodes.Count: > 0 })
                    {
                        totalNew += res.NewEpisodes.Count;
                        firstNewTitle ??= res.Feed.Title;
                    }
                }
                catch
                {
                    // Continue checking remaining feeds
                }
            }

            await RefreshPodcastsAsync();
            var msg = totalNew > 0
                ? loc.Format("Rss_NewEpisodesNotice", totalNew, firstNewTitle ?? "Podcasts")
                : loc.Format("Rss_NoNewEpisodesNotice", "Podcasts");
            TransientNoticeRequested?.Invoke(this, (msg, false));
        }
        finally
        {
            IsCheckingPodcasts = false;
        }
    }

    [RelayCommand]
    private async Task TogglePodcastAutoCheckAsync(RssFeedSubscriptionViewModel? sub)
    {
        if (sub is null)
            return;

        try
        {
            await _rssService.SetAutoCheckAsync(sub.Id, sub.AutoCheckEnabled);
        }
        catch (Exception ex)
        {
            _logger.Warn("Home", $"Toggle podcast auto-check failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task UnsubscribePodcastAsync(RssFeedSubscriptionViewModel? sub)
    {
        if (sub is null)
            return;

        try
        {
            var title = sub.Title;
            await _rssService.UnsubscribeAsync(sub.Id);
            if (string.Equals(CurrentRssFeedId, sub.Id, StringComparison.Ordinal))
            {
                CurrentRssFeedId = null;
                IsCurrentRssSubscribed = false;
            }
            await RefreshPodcastsAsync();
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Rss_UnsubscribedNotice", title), false));
        }
        catch (Exception ex)
        {
            _logger.Warn("Home", $"Unsubscribe podcast failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ToggleAudioPreview()
    {
        if (string.IsNullOrWhiteSpace(PreviewAudioUrl))
            return;

        if (IsAudioPreviewPlaying && _audioPreviewPlayer is not null && string.Equals(_loadedPreviewUrl, PreviewAudioUrl, StringComparison.Ordinal))
        {
            _audioPreviewPlayer.Pause();
            _audioPreviewTimer?.Stop();
            IsAudioPreviewPlaying = false;
            return;
        }

        if (_audioPreviewPlayer is not null && string.Equals(_loadedPreviewUrl, PreviewAudioUrl, StringComparison.Ordinal))
        {
            _audioPreviewPlayer.Play();
            _audioPreviewTimer?.Start();
            IsAudioPreviewPlaying = true;
            return;
        }

        StartAudioPreviewUrl(PreviewAudioUrl, string.IsNullOrWhiteSpace(PreviewAudioTitle) ? PreviewTitle : PreviewAudioTitle);
    }

    [RelayCommand]
    private void PlayCollectionItemPreview(SelectableMediaItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Model.PreviewAudioUrl))
            return;

        if (IsAudioPreviewPlaying && string.Equals(_loadedPreviewUrl, item.Model.PreviewAudioUrl, StringComparison.Ordinal))
        {
            _audioPreviewPlayer?.Pause();
            _audioPreviewTimer?.Stop();
            IsAudioPreviewPlaying = false;
            return;
        }

        PreviewAudioUrl = item.Model.PreviewAudioUrl;
        PreviewAudioTitle = item.Title;
        StartAudioPreviewUrl(item.Model.PreviewAudioUrl, item.Title);
    }

    [RelayCommand]
    public void StopAudioPreview()
    {
        try { _audioPreviewTimer?.Stop(); } catch { }
        _audioPreviewTimer = null;

        if (_audioPreviewPlayer is not null)
        {
            try
            {
                _audioPreviewPlayer.Stop();
                _audioPreviewPlayer.Close();
            }
            catch
            {
                // Best-effort native MediaPlayer cleanup
            }
            _audioPreviewPlayer = null;
        }

        _loadedPreviewUrl = null;
        IsAudioPreviewPlaying = false;
        AudioPreviewPositionSeconds = 0;
        AudioPreviewDurationSeconds = 0;
        AudioPreviewError = string.Empty;
    }

    public void SeekAudioPreview(double seconds)
    {
        if (_audioPreviewPlayer is null)
            return;

        try
        {
            var clamped = Math.Max(0, seconds);
            _audioPreviewPlayer.Position = TimeSpan.FromSeconds(clamped);
            AudioPreviewPositionSeconds = clamped;
        }
        catch
        {
            // Ignore seek failure while buffering
        }
    }

    private void StartAudioPreviewUrl(string url, string title)
    {
        StopAudioPreview();
        AudioPreviewError = string.Empty;

        var validation = UrlValidator.Validate(url);
        if (!validation.IsValid || validation.NormalizedUri is null)
        {
            AudioPreviewError = LocalizationService.Instance["Audio_PreviewUnavailable"];
            return;
        }

        try
        {
            var player = new MediaPlayer();
            player.MediaOpened += (_, _) =>
            {
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(_audioPreviewPlayer, player))
                        return;
                    if (player.NaturalDuration.HasTimeSpan)
                        AudioPreviewDurationSeconds = player.NaturalDuration.TimeSpan.TotalSeconds;
                });
            };
            player.MediaEnded += (_, _) =>
            {
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(_audioPreviewPlayer, player))
                        return;
                    _audioPreviewTimer?.Stop();
                    IsAudioPreviewPlaying = false;
                    AudioPreviewPositionSeconds = 0;
                    try { player.Stop(); } catch { }
                });
            };
            player.MediaFailed += (_, _) =>
            {
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(_audioPreviewPlayer, player))
                        return;
                    StopAudioPreview();
                    AudioPreviewError = LocalizationService.Instance["Audio_PreviewUnavailable"];
                });
            };

            _audioPreviewPlayer = player;
            _loadedPreviewUrl = validation.NormalizedUri.AbsoluteUri;
            PreviewAudioTitle = title;
            player.Open(validation.NormalizedUri);
            player.Play();
            IsAudioPreviewPlaying = true;

            _audioPreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _audioPreviewTimer.Tick += (_, _) =>
            {
                if (_audioPreviewPlayer is null)
                    return;
                try
                {
                    AudioPreviewPositionSeconds = _audioPreviewPlayer.Position.TotalSeconds;
                    if (AudioPreviewDurationSeconds <= 0 && _audioPreviewPlayer.NaturalDuration.HasTimeSpan)
                        AudioPreviewDurationSeconds = _audioPreviewPlayer.NaturalDuration.TimeSpan.TotalSeconds;
                }
                catch
                {
                    // Ignore transient position read
                }
            };
            _audioPreviewTimer.Start();
        }
        catch
        {
            StopAudioPreview();
            AudioPreviewError = LocalizationService.Instance["Audio_PreviewUnavailable"];
        }
    }

    [RelayCommand]
    private void SetMode(string modeName)
    {
        if (Enum.TryParse<DownloadMode>(modeName, out var mode))
            SelectedMode = mode;
    }

    [RelayCommand]
    private void SetCategoryHint(string categoryName)
    {
        if (Enum.TryParse<MediaCategory>(categoryName, ignoreCase: true, out var cat))
            SelectedCategoryHint = cat;
    }

    [RelayCommand]
    private void SetCollectionViewMode(string viewMode)
    {
        IsCollectionGridView = string.Equals(viewMode, "grid", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private void ToggleQuickToolsDrawer() => IsQuickToolsDrawerOpen = !IsQuickToolsDrawerOpen;

    [RelayCommand]
    private void CloseQuickToolsDrawer() => IsQuickToolsDrawerOpen = false;

    [RelayCommand]
    private void OpenQuickTool(string operationName)
    {
        IsQuickToolsDrawerOpen = false;

        if (string.Equals(operationName, "Subtitles", StringComparison.OrdinalIgnoreCase))
        {
            OpenToolRequested?.Invoke(this, "ai_subtitles");
            return;
        }

        if (Enum.TryParse<ImageConversionOperation>(operationName, ignoreCase: true, out var op))
            QuickToolRequested?.Invoke(this, op);
    }

    [RelayCommand]
    private async Task LoadMoreGalleryItemsAsync()
    {
        if (IsAnalyzing || !HasMoreGalleryItems)
            return;

        var isYtDlpPlaylist = AnalysisResult?.ExtractorUsed?.StartsWith("yt-dlp", StringComparison.OrdinalIgnoreCase) == true;
        var step = isYtDlpPlaylist ? YtDlpExtractor.DefaultMaxPlaylistItems : GalleryDlExtractor.DefaultMaxItems;
        var hardCap = isYtDlpPlaylist ? YtDlpExtractor.HardMaxPlaylistItemsCap : GalleryDlExtractor.HardMaxItemsCap;
        var baseLimit = AnalysisResult?.LoadedItemLimit is > 0 ? AnalysisResult.LoadedItemLimit : CurrentGalleryLimit;
        var nextLimit = Math.Min(hardCap, baseLimit + step);
        if (nextLimit <= baseLimit)
            return;

        CurrentGalleryLimit = nextLimit;
        await AnalyzeCoreAsync(preserveLimit: true);
    }

    [RelayCommand]
    private async Task InstallGalleryDlAndReanalyzeAsync()
    {
        if (IsInstallingGalleryDl)
            return;

        var loc = LocalizationService.Instance;
        IsInstallingGalleryDl = true;
        GalleryDlInstallStatusText = loc["Deps_PreparingGalleryDl"];

        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            var pct = Math.Clamp((int)Math.Round(p.Percent), 0, 100);
            GalleryDlInstallStatusText = loc.Format("Deps_DownloadingGalleryDl", pct);
        });

        try
        {
            var ok = await _dependencyManager.EnsureGalleryDlAsync(progress, forceUpdate: false);
            if (ok)
            {
                ShowGalleryDlBanner = false;
                GalleryDlInstallStatusText = string.Empty;
                ErrorKind = DownloadErrorKind.None;
                ErrorMessage = string.Empty;
                ErrorTechnicalDetails = string.Empty;
                _errorResourceKey = string.Empty;
                await AnalyzeCoreAsync(preserveLimit: false);
            }
            else
            {
                GalleryDlInstallStatusText = loc["Settings_GalleryDlUpdatedFail"];
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Home", $"gallery-dl 1-click install failed: {ex.Message}");
            GalleryDlInstallStatusText = loc["Settings_GalleryDlUpdatedFail"];
        }
        finally
        {
            IsInstallingGalleryDl = false;
        }
    }

    [RelayCommand]
    private async Task PasteAndOptionallyAnalyzeAsync()
    {
        var text = _shell.GetClipboardText();
        if (string.IsNullOrWhiteSpace(text))
            return;

        var urls = UrlValidator.ExtractValidUrls(text);
        if (urls.Count > 1)
        {
            IsBatchPanelOpen = true;
            BatchUrlsText = string.Join(Environment.NewLine, urls.Select(u => u.AbsoluteUri));
            return;
        }

        UrlInput = urls.Count == 1 ? urls[0].AbsoluteUri : text.Trim();
        if (urls.Count == 1)
        {
            await AnalyzeAsync();
        }
    }

    [RelayCommand]
    private void ToggleBatchPanel() => IsBatchPanelOpen = !IsBatchPanelOpen;

    [RelayCommand]
    private void CloseBatchPanel() => IsBatchPanelOpen = false;

    [RelayCommand]
    private void TogglePlatformsDialog()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastPlatformsToggleUtc).TotalMilliseconds < 250)
            return;
        _lastPlatformsToggleUtc = now;
        IsPlatformsDialogOpen = !IsPlatformsDialogOpen;
    }

    [RelayCommand]
    private void ClosePlatformsDialog() => IsPlatformsDialogOpen = false;

    [RelayCommand]
    private void CancelAnalysis()
    {
        try { _analysisCts?.Cancel(); } catch { }
        IsAnalyzing = false;
    }

    [RelayCommand]
    private void ToggleTechnicalDetails() => ShowTechnicalDetails = !ShowTechnicalDetails;

    [RelayCommand]
    private void CloseTechnicalDetails() => ShowTechnicalDetails = false;

    [RelayCommand]
    private void BrowseOutputDirectory()
    {
        var picked = _shell.PickFolder(OutputDirectory, LocalizationService.Instance["Settings_OutputDir"]);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            SelectOutputDirectory(picked);
        }
    }

    [RelayCommand]
    private void SelectOutputDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        OutputDirectory = path;
        var s = _settingsService.Current;
        SettingsService.RecordRecentOutputDirectory(s, path);
        SyncFolderShortcuts(s);
        _ = _settingsService.SaveSilentAsync(s);
    }

    [RelayCommand]
    private void ToggleCurrentFolderFavorite()
    {
        var current = string.IsNullOrWhiteSpace(OutputDirectory)
            ? _settingsService.Current.OutputDirectory
            : OutputDirectory;
        if (string.IsNullOrWhiteSpace(current))
            return;

        var s = _settingsService.Current;
        SettingsService.ToggleFavoriteOutputDirectory(s, current);
        SyncFolderShortcuts(s);
        _ = _settingsService.SaveSilentAsync(s);
    }

    [RelayCommand]
    private void BrowseBatchOutputDirectory()
    {
        var startDir = string.IsNullOrWhiteSpace(BatchOutputDirectory) ? OutputDirectory : BatchOutputDirectory;
        var picked = _shell.PickFolder(startDir, LocalizationService.Instance["Settings_OutputDir"]);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            BatchOutputDirectory = picked;
            var s = _settingsService.Current;
            SettingsService.RecordRecentOutputDirectory(s, picked);
            SyncFolderShortcuts(s);
            _ = _settingsService.SaveSilentAsync(s);
        }
    }

    [RelayCommand]
    private async Task UpdateYtDlpAndRetryAnalysisAsync()
    {
        if (IsRecoveringYtDlp)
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
                ErrorKind = DownloadErrorKind.None;
                ErrorMessage = string.Empty;
                ErrorTechnicalDetails = string.Empty;
                await AnalyzeAsync();
            }
            else
            {
                RecoveryStatusText = loc["Settings_YtDlpUpdatedFail"];
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Home", $"yt-dlp auto-recovery failed: {ex.Message}");
            RecoveryStatusText = loc["Settings_YtDlpUpdatedFail"];
        }
        finally
        {
            IsRecoveringYtDlp = false;
        }
    }

    [RelayCommand]
    private async Task ImportBatchFileAsync()
    {
        var file = _shell.PickTextFile(LocalizationService.Instance["Home_BatchImportFile"]);
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            return;

        try
        {
            var text = await File.ReadAllTextAsync(file);
            var urls = UrlValidator.ExtractValidUrls(text);
            if (urls.Count > 0)
            {
                BatchUrlsText = string.Join(Environment.NewLine, urls.Select(u => u.AbsoluteUri));
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Home", $"Failed importing batch text file: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task EnqueueBatchAsync()
    {
        var urls = UrlValidator.ExtractValidUrls(BatchUrlsText);
        if (urls.Count == 0)
            return;

        IsEnqueuing = true;
        try
        {
            var skippedDupes = 0;
            IReadOnlyList<Uri> urlsToEnqueue = urls;

            if (BatchSkipDuplicates)
            {
                var lookup = urls.Select((u, idx) => (Key: idx.ToString(), (string?)u.AbsoluteUri, (string?)null, (string?)PlatformRegistry.Detect(u).Id));
                var dupes = await _historyRepo.FindDuplicatesBatchAsync(lookup);
                var filtered = new List<Uri>(urls.Count);
                for (var i = 0; i < urls.Count; i++)
                {
                    if (dupes.ContainsKey(i.ToString()))
                        skippedDupes++;
                    else
                        filtered.Add(urls[i]);
                }

                urlsToEnqueue = filtered;
                if (urlsToEnqueue.Count == 0)
                {
                    TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Home_BatchAllDuplicates", skippedDupes), false));
                    return;
                }
            }

            var settings = _settingsService.Current;
            var batchContainer = BatchMode == DownloadMode.QuickMp4 ? VideoContainer.Mp4 : settings.DefaultVideoContainer;
            var effectiveDir = !string.IsNullOrWhiteSpace(BatchOutputDirectory)
                ? BatchOutputDirectory
                : (string.IsNullOrWhiteSpace(OutputDirectory) ? settings.OutputDirectory : OutputDirectory);

            var requests = urlsToEnqueue.Select(u =>
            {
                var platform = PlatformRegistry.Detect(u);
                var eval = FormatSelectionEngine.Evaluate(
                    BatchMode,
                    BatchVideoQuality,
                    batchContainer,
                    BatchAudioFormat,
                    settings.DefaultAudioBitrate,
                    settings.DefaultVideoCodec,
                    preferWatermarkFree: true,
                    preferRemuxOverRecode: settings.PreferRemuxOverRecode,
                    availableFormats: null,
                    preferredAudioLanguage: settings.PreferredAudioLanguage);

                return new DownloadRequest
                {
                    Url = u.AbsoluteUri,
                    Title = $"{platform.DisplayName} — {u.Host}",
                    Author = platform.DisplayName,
                    PlatformId = platform.Id,
                    PlatformName = platform.DisplayName,
                    Mode = BatchMode,
                    VideoQuality = BatchVideoQuality,
                    VideoContainer = batchContainer,
                    AudioFormat = BatchAudioFormat,
                    AudioBitrate = settings.DefaultAudioBitrate,
                    CodecPreference = settings.DefaultVideoCodec,
                    AudioLanguage = settings.PreferredAudioLanguage,
                    EmbedAudioCoverArt = settings.EmbedAudioCoverArt,
                    PreferWatermarkFree = true,
                    DownloadSubtitles = settings.AutoDownloadSubtitles,
                    SubtitleLanguages = settings.SubtitleLanguages,
                    EmbedSubtitles = settings.EmbedSubtitles,
                    DownloadThumbnail = settings.DownloadThumbnail,
                    PreserveMetadata = settings.PreserveMetadata,
                    OutputDirectory = effectiveDir,
                    OrganizeByPlatform = settings.OrganizeByPlatform,
                    FilenameTemplate = settings.FilenameTemplate,
                    DuplicatePolicy = settings.DuplicatePolicy,
                    SpeedLimitKbps = settings.SpeedLimitKbps,
                    HardwareAcceleration = settings.HardwareAcceleration,
                    FormatSelectorOverride = eval.FormatSelector,
                    RequiresConversion = eval.RequiresReencode,
                    QualityLabel = eval.EffectiveQualityLabel,
                    FormatLabel = eval.OutputExtension.ToUpperInvariant(),
                    CodecLabel = eval.EffectiveCodecLabel,
                    NeedsPreAnalysis = true
                };
            }).ToList();

            await _downloadManager.EnqueueBatchAsync(requests);
            BatchUrlsText = string.Empty;
            IsBatchPanelOpen = false;
            if (skippedDupes > 0)
            {
                TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Home_BatchSkippedDuplicates", requests.Count, skippedDupes), false));
            }
            NavigateToDownloadsRequested?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsEnqueuing = false;
        }
    }

    [RelayCommand]
    public async Task AnalyzeUrlExternalAsync(string url)
    {
        UrlInput = url;
        await AnalyzeAsync();
    }

    public async Task QuickDownloadExternalAsync(string url)
    {
        var validation = UrlValidator.Validate(url);
        if (!validation.IsValid || validation.NormalizedUri is null)
            return;

        var settings = _settingsService.Current;
        var platform = PlatformRegistry.Detect(validation.NormalizedUri);
        var mode = settings.ClipboardAutoDownloadMode;

        try
        {
            var result = await _analysisService.AnalyzeAsync(validation.NormalizedUri.AbsoluteUri);
            var requests = result.Items.Select(item => BuildRequestForItem(item, mode, settings)).ToList();
            await _downloadManager.EnqueueBatchAsync(requests);
        }
        catch
        {
            // Fall back to direct queue if quick analysis fails transiently
            var fallbackContainer = mode == DownloadMode.QuickMp4 ? VideoContainer.Mp4 : settings.DefaultVideoContainer;
            var eval = FormatSelectionEngine.Evaluate(
                mode, settings.DefaultVideoQuality, fallbackContainer,
                settings.DefaultAudioFormat, settings.DefaultAudioBitrate, settings.DefaultVideoCodec,
                true, settings.PreferRemuxOverRecode, null);

            await _downloadManager.EnqueueAsync(new DownloadRequest
            {
                Url = validation.NormalizedUri.AbsoluteUri,
                Title = platform.DisplayName,
                PlatformId = platform.Id,
                PlatformName = platform.DisplayName,
                Mode = mode,
                VideoQuality = settings.DefaultVideoQuality,
                VideoContainer = fallbackContainer,
                AudioFormat = settings.DefaultAudioFormat,
                AudioBitrate = settings.DefaultAudioBitrate,
                CodecPreference = settings.DefaultVideoCodec,
                OutputDirectory = settings.OutputDirectory,
                OrganizeByPlatform = settings.OrganizeByPlatform,
                FilenameTemplate = settings.FilenameTemplate,
                DuplicatePolicy = settings.DuplicatePolicy,
                SpeedLimitKbps = settings.SpeedLimitKbps,
                HardwareAcceleration = settings.HardwareAcceleration,
                FormatSelectorOverride = eval.FormatSelector,
                RequiresConversion = eval.RequiresReencode,
                QualityLabel = eval.EffectiveQualityLabel,
                FormatLabel = eval.OutputExtension.ToUpperInvariant(),
                CodecLabel = eval.EffectiveCodecLabel,
                NeedsPreAnalysis = true
            });
        }
    }

    [RelayCommand]
    private Task AnalyzeAsync() => AnalyzeCoreAsync(preserveLimit: false);

    private async Task AnalyzeCoreAsync(bool preserveLimit)
    {
        var raw = UrlInput.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        StopAudioPreview();
        if (!preserveLimit)
            CurrentGalleryLimit = GalleryDlExtractor.DefaultMaxItems;

        var previousCts = _analysisCts;
        var localCts = new CancellationTokenSource();
        _analysisCts = localCts;
        try { previousCts?.Cancel(); } catch { }
        try { previousCts?.Dispose(); } catch { }

        ErrorKind = DownloadErrorKind.None;
        _errorResourceKey = string.Empty;
        ErrorMessage = string.Empty;
        ErrorTechnicalDetails = string.Empty;
        RecoveryStatusText = string.Empty;
        ShowGalleryDlBanner = false;
        GalleryDlInstallStatusText = string.Empty;
        ShowTechnicalDetails = false;
        IsAnalyzing = true;

        try
        {
            string? refererToPass = null;
            if (!string.IsNullOrWhiteSpace(RefererUrlInput))
            {
                var refCheck = UrlValidator.ValidateReferer(RefererUrlInput);
                if (!refCheck.IsValid || refCheck.NormalizedUri is null)
                {
                    RefererValidationError = LocalizationService.Instance["Error_InvalidReferer"];
                    IsRefererPanelOpen = true;
                    return;
                }
                RefererValidationError = string.Empty;
                refererToPass = refCheck.NormalizedUri.AbsoluteUri;
            }

            var requestedLimit = preserveLimit ? CurrentGalleryLimit : (int?)null;
            var result = await _analysisService.AnalyzeAsync(raw, SelectedCategoryHint, requestedLimit, refererToPass, localCts.Token);
            if (!ReferenceEquals(_analysisCts, localCts))
                return;
            if (result.LoadedItemLimit > 0)
                CurrentGalleryLimit = result.LoadedItemLimit;
            _lastAnalyzedUrl = raw;
            ApplyAnalysisResult(result);
            await CheckDuplicatesAsync(result, localCts.Token);
        }
        catch (OperationCanceledException) when (localCts.IsCancellationRequested)
        {
            // Cancelled by user or replaced by a newer analysis request
        }
        catch (MediaExtractionException ex)
        {
            if (!ReferenceEquals(_analysisCts, localCts))
                return;
            ClearAnalysis();
            _errorResourceKey = ex.ResourceKey;
            ErrorKind = ex.ErrorKind;
            OnPropertyChanged(nameof(CanRecoverYtDlp));
            if (string.Equals(ex.ResourceKey, "Error_MissingGalleryDl", StringComparison.Ordinal))
            {
                ShowGalleryDlBanner = true;
            }
            else
            {
                ErrorMessage = LocalizationService.Instance[ex.ResourceKey];
                ErrorTechnicalDetails = ex.TechnicalDetails;
            }
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_analysisCts, localCts))
                return;
            ClearAnalysis();
            var classified = ErrorClassifier.Classify(ex.Message, ex);
            _errorResourceKey = classified.ResourceKey;
            ErrorKind = classified.Kind;
            ErrorMessage = LocalizationService.Instance[classified.ResourceKey];
            ErrorTechnicalDetails = classified.SanitizedTechnicalDetails;
        }
        finally
        {
            if (ReferenceEquals(_analysisCts, localCts))
                IsAnalyzing = false;
        }
    }

    private void ApplyAnalysisResult(MediaAnalysisResult result)
    {
        AnalysisResult = result;
        IsCollectionResult = result.IsCollection && result.Items.Count > 1;
        PreviewTitle = result.Title;
        PreviewAuthor = string.IsNullOrWhiteSpace(result.Author) ? result.Platform.DisplayName : result.Author;
        PreviewPlatform = result.Platform.DisplayName;
        PreviewExtractor = result.ExtractorUsed;
        ShowWatermarkFreeOption = result.SupportsWatermarkFreeStream;

        var first = result.Items[0];
        PreviewThumbnailPath = first.LocalThumbnailPath;
        first.ThumbnailPathUpdated += (_, _) =>
        {
            var disp = Application.Current?.Dispatcher;
            void UpdateThumb()
            {
                if (ReferenceEquals(AnalysisResult, result))
                    PreviewThumbnailPath = first.LocalThumbnailPath;
            }
            if (disp is null || disp.CheckAccess()) UpdateThumb();
            else disp.BeginInvoke(UpdateThumb);
        };
        HasPreviewThumbnail = !string.IsNullOrWhiteSpace(result.ThumbnailUrl) || !string.IsNullOrWhiteSpace(first.ThumbnailUrl);
        HasSubtitlesOption = !result.Items.All(i => i.MediaKind is MediaKind.Image or MediaKind.Gif) &&
                             (first.Subtitles.Count > 0 || result.Platform.SupportsSubtitles);
        HasMoreGalleryItems = result.HasMoreItems;
        ShowGalleryDlBanner = result.GalleryDlRecommended;
        IsCollectionGridView = IsCollectionResult && result.Items.Any(i => i.MediaKind is MediaKind.Image or MediaKind.Gif);
        IsAlbumResult = result.IsAlbum;
        AlbumBadgeText = result.IsAlbum
            ? LocalizationService.Instance.Format("Audio_AlbumBadge", result.Items.Count)
            : string.Empty;
        IsRssFeedResult = result.IsRssFeed;
        IsHlsStreamResult = result.IsHlsStream || first.IsHlsStream;
        if (!string.IsNullOrWhiteSpace(result.RefererUrl))
            RefererUrlInput = result.RefererUrl;
        IsCurrentRssSubscribed = false;
        CurrentRssFeedId = null;

        PreviewAudioUrl = first.PreviewAudioUrl;
        PreviewAudioTitle = first.Title;
        AudioPreviewError = string.Empty;

        // Reset Clip / Trim state & populate chapters if present
        IsClipPanelOpen = false;
        ClipStartText = string.Empty;
        ClipEndText = string.Empty;
        ClipValidationError = string.Empty;
        ClipRangeBadgeText = string.Empty;
        Chapters.Clear();
        if (!IsCollectionResult && first.Chapters.Count > 0)
        {
            foreach (var ch in first.Chapters)
                Chapters.Add(new ChapterChipViewModel(ch));
        }
        HasChapters = Chapters.Count > 0;
        ChaptersHeaderText = HasChapters
            ? LocalizationService.Instance.Format("Preview_ChaptersTitle", Chapters.Count)
            : string.Empty;

        // Reset Duplicate detection state until async lookup completes
        DuplicateHistoryEntry = null;
        HasDuplicateWarning = false;
        DuplicateWarningText = string.Empty;
        DuplicateFileExists = false;
        CollectionDuplicateCount = 0;
        SkipDuplicatesText = string.Empty;

        PreviewDuration = result.IsCollection
            ? LocalizationService.Instance.Format("Preview_ItemsCount", result.Items.Count)
            : ByteFormatter.FormatDuration(first.Duration);

        if (result.AvailableResolutions.Count > 0)
        {
            var fpsNote = first.MaxFps >= 48 ? $" · {(int)Math.Round(first.MaxFps)} FPS" : string.Empty;
            PreviewMaxResolution = $"{result.AvailableResolutions[0]}{fpsNote}";
        }
        else if (first.MediaKind is MediaKind.Image or MediaKind.Gif)
        {
            PreviewMaxResolution = first.Width is > 0 && first.Height is > 0
                ? $"{first.Width}×{first.Height}"
                : (first.OriginalExtension ?? first.DirectMediaExtension ?? first.MediaKind.ToString()).ToUpperInvariant();
        }
        else
        {
            PreviewMaxResolution = "Original";
        }

        CollectionSearchQuery = string.Empty;
        CollectionItems.Clear();
        foreach (var item in result.Items)
        {
            var vm = new SelectableMediaItemViewModel(item);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SelectableMediaItemViewModel.IsSelected))
                {
                    OnPropertyChanged(nameof(SelectedCollectionCount));
                    OnPropertyChanged(nameof(CanStartDownload));
                    OnPropertyChanged(nameof(DownloadButtonText));
                }
            };
            CollectionItems.Add(vm);
        }
        RebuildFilteredCollectionItems();
        OnPropertyChanged(nameof(SelectedCollectionCount));
        OnPropertyChanged(nameof(CanStartDownload));
        OnPropertyChanged(nameof(DownloadButtonText));

        // Populate discreet Audio Track / Language selector ONLY when multiple languages exist
        AvailableAudioTracks.Clear();
        var tracks = first.AudioTracks.Count > 0
            ? first.AudioTracks
            : FormatSelectionEngine.ExtractAudioTracks(first.Formats);
        var loc = LocalizationService.Instance;
        foreach (var track in tracks)
        {
            var label = track.IsOriginal
                ? $"{track.DisplayName} ({loc["AudioTrack_OriginalTag"]})"
                : track.DisplayName;
            AvailableAudioTracks.Add(track with { DisplayName = label });
        }
        HasMultipleAudioTracks = AvailableAudioTracks.Count > 1;
        SelectedAudioTrack = SelectDefaultAudioTrack(AvailableAudioTracks, _settingsService.Current.PreferredAudioLanguage);

        // Populate ONLY qualities genuinely available for this media (never upscale artificially!)
        AvailableQualities.Clear();
        foreach (var q in FormatSelectionEngine.GetAvailableQualityPresets(first.Formats))
            AvailableQualities.Add(q);

        if (!AvailableQualities.Contains(SelectedQuality))
            SelectedQuality = VideoQualityPreset.Best;

        // Auto-select output mode based on detected media + user intention hint
        if (result.Items.All(i => i.MediaKind is MediaKind.Image or MediaKind.Gif))
        {
            SelectedMode = DownloadMode.ImageOrCarousel;
        }
        else if (result.IsRssFeed || result.IsAlbum || result.Items.All(i => i.MediaKind == MediaKind.Audio) || SelectedCategoryHint == MediaCategory.Audio)
        {
            SelectedMode = DownloadMode.AudioOnly;
            if (result.IsAlbum)
                OrganizeByAlbum = true;
        }
        else if (SelectedCategoryHint == MediaCategory.Image && HasImageItemsInResult)
        {
            SelectedMode = DownloadMode.ImageOrCarousel;
        }
        else if (SelectedMode == DownloadMode.ImageOrCarousel)
        {
            SelectedMode = _settingsService.Current.DefaultDownloadMode;
        }

        OnPropertyChanged(nameof(HasImageItemsInResult));
        OnPropertyChanged(nameof(ShowImageControls));
        OnPropertyChanged(nameof(ShowImageQualitySlider));
        OnPropertyChanged(nameof(ShowGalleryZipOption));
        OnPropertyChanged(nameof(ShowKeepFilesAfterZipOption));

        RecalculateAssessment();
        HasAnalysisResult = true;
    }

    private static AudioTrackOption? SelectDefaultAudioTrack(IReadOnlyList<AudioTrackOption> tracks, string? preferredLang)
    {
        if (tracks.Count == 0)
            return null;

        var pref = FormatSelectionEngine.SanitizeLanguageCode(preferredLang);
        if (string.IsNullOrEmpty(pref) || pref.Equals("original", StringComparison.OrdinalIgnoreCase))
        {
            return tracks.FirstOrDefault(t => t.IsOriginal) ?? tracks[0];
        }

        if (pref.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return tracks[0];

        var exact = tracks.FirstOrDefault(t => t.LanguageCode.Equals(pref, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        var baseCode = pref.Split(['-', '_'])[0];
        return tracks.FirstOrDefault(t => t.LanguageCode.StartsWith(baseCode, StringComparison.OrdinalIgnoreCase))
               ?? tracks.FirstOrDefault(t => t.IsOriginal)
               ?? tracks[0];
    }

    private void RebuildFilteredCollectionItems()
    {
        FilteredCollectionItems.Clear();
        var q = CollectionSearchQuery?.Trim() ?? string.Empty;
        foreach (var item in CollectionItems)
        {
            if (string.IsNullOrEmpty(q) ||
                item.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.Author.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredCollectionItems.Add(item);
            }
        }
    }

    private void RecalculateAssessment()
    {
        var formats = AnalysisResult?.Items.FirstOrDefault()?.Formats;
        var audioLang = HasMultipleAudioTracks && SelectedAudioTrack is not null
            ? SelectedAudioTrack.LanguageCode
            : _settingsService.Current.PreferredAudioLanguage;

        var parsedSampleRate = ParseSampleRateKey();
        var parsedChannels = ParseChannelsKey();
        var parsedVbr = ParseVbrKey();

        var assessment = FormatSelectionEngine.Evaluate(
            SelectedMode,
            SelectedQuality,
            SelectedVideoContainer,
            SelectedAudioFormat,
            SelectedAudioBitrate,
            SelectedCodec,
            PreferWatermarkFree && ShowWatermarkFreeOption,
            _settingsService.Current.PreferRemuxOverRecode,
            formats,
            audioLang,
            preserveOriginalAudioQuality: PreserveOriginalAudioQuality,
            audioSampleRate: parsedSampleRate,
            audioChannels: parsedChannels,
            audioVbrQuality: parsedVbr);

        RequiresConversion = assessment.RequiresReencode;
        EffectiveQualityLabel = assessment.EffectiveQualityLabel;
        EffectiveOutputExt = assessment.OutputExtension.ToUpperInvariant();
        EstimatedSizeText = assessment.EstimatedBytes.HasValue
            ? ByteFormatter.FormatBytes(assessment.EstimatedBytes)
            : (AnalysisResult?.Items.FirstOrDefault()?.EstimatedSizeBytes is { } s ? ByteFormatter.FormatBytes(s) : "—");

        var loc = LocalizationService.Instance;
        ShowLosslessFromLossyWarning = SelectedMode == DownloadMode.AudioOnly && assessment.IsLosslessFromLossySource;
        LosslessFromLossyWarningText = ShowLosslessFromLossyWarning
            ? loc.Format(
                "Audio_LosslessFromLossyWarning",
                FormatSelectionEngine.NormalizeAudioCodecDisplay(assessment.SourceAudioCodec),
                SelectedAudioFormat.ToString().ToUpperInvariant())
            : string.Empty;

        ConversionNotice = assessment.IsOriginalPreserved
            ? loc["Audio_OriginalPreservedNotice"]
            : assessment.RequiresReencode
                ? loc["Preview_RecodeWarning"]
                : SelectedMode == DownloadMode.QuickMp4
                    ? loc["Preview_QuickNote"]
                    : loc["Preview_NoRecodeInfo"];
    }

    private int ParseSampleRateKey() =>
        FormatSelectionEngine.NormalizeAudioSampleRateForFormat(
            SelectedAudioFormat,
            int.TryParse(SelectedAudioSampleRateKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sr) ? sr : 0);

    private int ParseChannelsKey() =>
        int.TryParse(SelectedAudioChannelsKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ch) && ch is 1 or 2 ? ch : 0;

    private int? ParseVbrKey() =>
        SelectedAudioVbrKey != "off" && int.TryParse(SelectedAudioVbrKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var vbr)
            ? Math.Clamp(vbr, 0, 9)
            : null;

    private double ParseLoudnessTargetKey() =>
        double.TryParse(SelectedLoudnessTargetKey, NumberStyles.Float, CultureInfo.InvariantCulture, out var lufs)
            ? LocalMediaConverterService.NormalizeLoudnessTargetLufs(lufs)
            : -14.0;

    [RelayCommand]
    private void SelectAllItems()
    {
        var target = string.IsNullOrWhiteSpace(CollectionSearchQuery) ? CollectionItems : FilteredCollectionItems;
        foreach (var item in target) item.IsSelected = true;
    }

    [RelayCommand]
    private void DeselectAllItems()
    {
        var target = string.IsNullOrWhiteSpace(CollectionSearchQuery) ? CollectionItems : FilteredCollectionItems;
        foreach (var item in target) item.IsSelected = false;
    }

    [RelayCommand]
    private void SkipDuplicateItems()
    {
        foreach (var item in CollectionItems)
        {
            if (item.IsAlreadyDownloaded)
                item.IsSelected = false;
        }
    }

    [RelayCommand]
    private void ToggleClipPanel() => IsClipPanelOpen = !IsClipPanelOpen;

    [RelayCommand]
    private void CloseClipPanel() => IsClipPanelOpen = false;

    [RelayCommand]
    private void SelectChapter(ChapterChipViewModel? chapter)
    {
        if (chapter is null) return;
        IsClipPanelOpen = true;
        ClipStartText = ByteFormatter.FormatTimestamp(chapter.Model.StartSeconds, alwaysIncludeHours: chapter.Model.EndSeconds >= 3600);
        ClipEndText = ByteFormatter.FormatTimestamp(chapter.Model.EndSeconds, alwaysIncludeHours: chapter.Model.EndSeconds >= 3600);
    }

    [RelayCommand]
    private void ClearClip()
    {
        ClipStartText = string.Empty;
        ClipEndText = string.Empty;
        ClipValidationError = string.Empty;
        ClipRangeBadgeText = string.Empty;
    }

    [RelayCommand]
    private void OpenDuplicateFile() => _shell.OpenFile(DuplicateHistoryEntry?.FilePath);

    [RelayCommand]
    private void OpenDuplicateFolder() => _shell.OpenInExplorer(DuplicateHistoryEntry?.FilePath);

    [RelayCommand]
    private async Task DownloadThumbnailOnlyAsync(string? formatName)
    {
        if (AnalysisResult is null || AnalysisResult.Items.Count == 0 || IsEnqueuing) return;
        IsEnqueuing = true;
        try
        {
            var item = AnalysisResult.Items[0];
            var fmt = Enum.TryParse<ThumbnailImageFormat>(formatName, ignoreCase: true, out var parsed)
                ? parsed
                : ThumbnailImageFormat.Jpg;

            var settings = _settingsService.Current;
            var req = new DownloadRequest
            {
                Url = item.SourceUrl,
                Title = item.Title,
                Author = item.Author,
                PlatformId = item.PlatformId,
                PlatformName = item.PlatformName,
                ThumbnailUrl = item.ThumbnailUrl ?? AnalysisResult.ThumbnailUrl,
                MediaId = item.Id,
                UploadDate = item.UploadDate,
                Duration = item.Duration,
                MediaKind = MediaKind.Image,
                Mode = DownloadMode.ThumbnailOnly,
                ThumbnailFormat = fmt,
                OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory) ? settings.OutputDirectory : OutputDirectory,
                OrganizeByPlatform = settings.OrganizeByPlatform,
                FilenameTemplate = settings.FilenameTemplate,
                DuplicatePolicy = settings.DuplicatePolicy,
                QualityLabel = "Thumbnail",
                FormatLabel = fmt.ToString().ToUpperInvariant(),
                CodecLabel = "IMG"
            };

            await _downloadManager.EnqueueAsync(req);
            NavigateToDownloadsRequested?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsEnqueuing = false;
        }
    }

    [RelayCommand]
    private async Task DownloadSubtitlesOnlyAsync(string? formatName)
    {
        if (AnalysisResult is null || AnalysisResult.Items.Count == 0 || IsEnqueuing) return;
        IsEnqueuing = true;
        try
        {
            var item = AnalysisResult.Items[0];
            var fmt = Enum.TryParse<SubtitleExportFormat>(formatName, ignoreCase: true, out var parsed)
                ? parsed
                : SubtitleExportFormat.Srt;

            var settings = _settingsService.Current;
            var req = new DownloadRequest
            {
                Url = item.SourceUrl,
                Title = item.Title,
                Author = item.Author,
                PlatformId = item.PlatformId,
                PlatformName = item.PlatformName,
                ThumbnailUrl = item.ThumbnailUrl ?? AnalysisResult.ThumbnailUrl,
                MediaId = item.Id,
                UploadDate = item.UploadDate,
                Duration = item.Duration,
                MediaKind = item.MediaKind,
                Mode = DownloadMode.SubtitlesOnly,
                SubtitleFormat = fmt,
                SubtitleLanguages = string.IsNullOrWhiteSpace(SubtitleLanguages) ? settings.SubtitleLanguages : SubtitleLanguages,
                OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory) ? settings.OutputDirectory : OutputDirectory,
                OrganizeByPlatform = settings.OrganizeByPlatform,
                FilenameTemplate = settings.FilenameTemplate,
                DuplicatePolicy = settings.DuplicatePolicy,
                QualityLabel = "Subtitles",
                FormatLabel = fmt.ToString().ToUpperInvariant(),
                CodecLabel = "SUB"
            };

            await _downloadManager.EnqueueAsync(req);
            NavigateToDownloadsRequested?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsEnqueuing = false;
        }
    }

    private async Task CheckDuplicatesAsync(MediaAnalysisResult result, CancellationToken ct)
    {
        try
        {
            var loc = LocalizationService.Instance;
            if (!result.IsCollection || result.Items.Count == 1)
            {
                var item = result.Items[0];
                var match = await _historyRepo.FindDuplicateAsync(item.SourceUrl, item.Id, item.PlatformId, ct);
                if (ct.IsCancellationRequested || !ReferenceEquals(AnalysisResult, result))
                    return;

                if (match is not null)
                {
                    DuplicateHistoryEntry = match;
                    HasDuplicateWarning = true;
                    DuplicateFileExists = !string.IsNullOrWhiteSpace(match.FilePath) && File.Exists(match.FilePath);
                    var dateStr = match.DownloadedAtUtc.ToLocalTime().ToString("dd/MM/yyyy");
                    DuplicateWarningText = loc.Format("Preview_DuplicateBanner", dateStr);
                }
            }
            else
            {
                var lookup = result.Items.Select((item, idx) => (Key: idx.ToString(), (string?)item.SourceUrl, (string?)item.Id, (string?)item.PlatformId));
                var matches = await _historyRepo.FindDuplicatesBatchAsync(lookup, ct);
                if (ct.IsCancellationRequested || !ReferenceEquals(AnalysisResult, result))
                    return;

                var dupCount = 0;
                for (var i = 0; i < CollectionItems.Count; i++)
                {
                    if (matches.TryGetValue(i.ToString(), out var hit))
                    {
                        CollectionItems[i].IsAlreadyDownloaded = true;
                        CollectionItems[i].AlreadyDownloadedText = $"✓ {hit.DownloadedAtUtc.ToLocalTime():dd/MM}";
                        dupCount++;
                    }
                }

                CollectionDuplicateCount = dupCount;
                SkipDuplicatesText = dupCount > 0 ? loc.Format("Preview_SkipDuplicates", dupCount) : string.Empty;
            }

            if (result.IsRssFeed)
            {
                var feedUrl = !string.IsNullOrWhiteSpace(result.RssFeedUrl) ? result.RssFeedUrl : result.SourceUrl;
                var existingFeed = await _rssService.GetByUrlAsync(feedUrl, ct);
                if (!ct.IsCancellationRequested && ReferenceEquals(AnalysisResult, result) && existingFeed is not null)
                {
                    IsCurrentRssSubscribed = true;
                    CurrentRssFeedId = existingFeed.Id;
                    var savedEpisodes = await _rssService.GetEpisodesAsync(existingFeed.Id, ct);
                    var downloadedGuids = new HashSet<string>(
                        savedEpisodes.Where(e => e.IsDownloaded).Select(e => e.Guid),
                        StringComparer.Ordinal);
                    if (downloadedGuids.Count > 0 && CollectionItems.Count > 0)
                    {
                        var extraDupes = 0;
                        foreach (var vm in CollectionItems)
                        {
                            var guid = vm.Model.EpisodeGuid ?? vm.Model.DirectMediaUrl;
                            if (!vm.IsAlreadyDownloaded && !string.IsNullOrWhiteSpace(guid) && downloadedGuids.Contains(guid))
                            {
                                vm.IsAlreadyDownloaded = true;
                                vm.AlreadyDownloadedText = "✓ RSS";
                                extraDupes++;
                            }
                        }
                        if (extraDupes > 0)
                        {
                            CollectionDuplicateCount += extraDupes;
                            SkipDuplicatesText = loc.Format("Preview_SkipDuplicates", CollectionDuplicateCount);
                        }
                    }
                }
            }
        }
        catch
        {
            // Non-fatal history check
        }
    }

    private (double? StartSec, double? EndSec, bool IsValid) ParseClipRange()
    {
        var hasStart = !string.IsNullOrWhiteSpace(ClipStartText);
        var hasEnd = !string.IsNullOrWhiteSpace(ClipEndText);
        if (!hasStart && !hasEnd)
            return (null, null, true);

        double? start = null;
        double? end = null;

        if (hasStart)
        {
            if (!ByteFormatter.TryParseTimestamp(ClipStartText, out var s))
                return (null, null, false);
            start = s;
        }

        if (hasEnd)
        {
            if (!ByteFormatter.TryParseTimestamp(ClipEndText, out var e))
                return (null, null, false);
            end = e;
        }

        var effectiveStart = start ?? 0;
        if (end.HasValue && end.Value <= effectiveStart)
            return (start, end, false);

        return (start, end, true);
    }

    private void ValidateClipInputs()
    {
        var (start, end, isValid) = ParseClipRange();
        if (!isValid)
        {
            ClipValidationError = LocalizationService.Instance["Preview_ClipInvalid"];
            ClipRangeBadgeText = string.Empty;
            return;
        }

        ClipValidationError = string.Empty;
        if (start.HasValue || end.HasValue)
        {
            var from = ByteFormatter.FormatTimestamp(start ?? 0);
            var to = end.HasValue ? ByteFormatter.FormatTimestamp(end.Value) : LocalizationService.Instance["Preview_ClipEndWord"];
            ClipRangeBadgeText = $"{from} – {to}";
        }
        else
        {
            ClipRangeBadgeText = string.Empty;
        }
    }

    [RelayCommand]
    private void ClearAnalysis()
    {
        StopAudioPreview();
        _lastAnalyzedUrl = string.Empty;
        AnalysisResult = null;
        HasAnalysisResult = false;
        IsCollectionResult = false;
        IsAlbumResult = false;
        AlbumBadgeText = string.Empty;
        IsRssFeedResult = false;
        IsHlsStreamResult = false;
        IsCurrentRssSubscribed = false;
        CurrentRssFeedId = null;
        PreviewAudioUrl = null;
        PreviewAudioTitle = string.Empty;
        ShowLosslessFromLossyWarning = false;
        LosslessFromLossyWarningText = string.Empty;
        CollectionItems.Clear();
        FilteredCollectionItems.Clear();
        CollectionSearchQuery = string.Empty;
        AvailableAudioTracks.Clear();
        SelectedAudioTrack = null;
        HasMultipleAudioTracks = false;
        Chapters.Clear();
        HasChapters = false;
        IsClipPanelOpen = false;
        ClipStartText = string.Empty;
        ClipEndText = string.Empty;
        ClipValidationError = string.Empty;
        ClipRangeBadgeText = string.Empty;
        DuplicateHistoryEntry = null;
        HasDuplicateWarning = false;
        DuplicateWarningText = string.Empty;
        DuplicateFileExists = false;
        CollectionDuplicateCount = 0;
        SkipDuplicatesText = string.Empty;
        ShowWatermarkFreeOption = false;
        HasMoreGalleryItems = false;
        IsCollectionGridView = false;
        ShowGalleryDlBanner = false;
        GalleryDlInstallStatusText = string.Empty;
        _errorResourceKey = string.Empty;
        ErrorKind = DownloadErrorKind.None;
        ErrorMessage = string.Empty;
        ErrorTechnicalDetails = string.Empty;
        RecoveryStatusText = string.Empty;
        OnPropertyChanged(nameof(HasImageItemsInResult));
        OnPropertyChanged(nameof(ShowImageControls));
        OnPropertyChanged(nameof(ShowImageQualitySlider));
        OnPropertyChanged(nameof(ShowGalleryZipOption));
        OnPropertyChanged(nameof(ShowKeepFilesAfterZipOption));
    }

    [RelayCommand]
    private async Task StartDownloadAsync()
    {
        if (AnalysisResult is null || IsEnqueuing) return;

        var (clipStart, clipEnd, clipValid) = CanUseClip ? ParseClipRange() : (null, null, true);
        if (!clipValid)
        {
            IsClipPanelOpen = true;
            ValidateClipInputs();
            return;
        }

        List<(MediaItemInfo Item, int Index)> selectedEntries;
        if (IsCollectionResult)
        {
            selectedEntries = CollectionItems
                .Select((vm, idx) => (vm, Index: idx + 1))
                .Where(x => x.vm.IsSelected)
                .Select(x => (x.vm.Model, x.Index))
                .ToList();
        }
        else
        {
            selectedEntries = AnalysisResult.Items.Take(1).Select(m => (m, 1)).ToList();
        }

        if (selectedEntries.Count == 0) return;

        IsEnqueuing = true;
        try
        {
            var settings = _settingsService.Current;
            var playlistTitle = IsCollectionResult ? AnalysisResult.Title : null;
            var playlistCount = IsCollectionResult ? CollectionItems.Count : (int?)null;
            var usePlaylistSubfolder = IsCollectionResult && CreatePlaylistSubfolder;
            var collectionGroupId = IsCollectionResult ? Guid.NewGuid().ToString("N") : null;

            var requests = selectedEntries
                .Select(entry => BuildRequestForItem(
                    entry.Item,
                    SelectedMode,
                    settings,
                    clipStart,
                    clipEnd,
                    playlistTitle,
                    IsCollectionResult ? entry.Index : null,
                    playlistCount,
                    usePlaylistSubfolder,
                    collectionGroupId))
                .ToList();
            await _downloadManager.EnqueueBatchAsync(requests);

            ClearAnalysis();
            UrlInput = string.Empty;
            NavigateToDownloadsRequested?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsEnqueuing = false;
        }
    }

    private DownloadRequest BuildRequestForItem(
        MediaItemInfo item,
        DownloadMode mode,
        AppSettings settings,
        double? clipStartSec = null,
        double? clipEndSec = null,
        string? playlistTitle = null,
        int? playlistIndex = null,
        int? playlistCount = null,
        bool createPlaylistSubfolder = false,
        string? collectionGroupId = null)
    {
        var effectiveMode = item.MediaKind is MediaKind.Image or MediaKind.Gif
            ? DownloadMode.ImageOrCarousel
            : (mode == DownloadMode.ImageOrCarousel ? settings.DefaultDownloadMode : mode);

        var effectiveContainer = effectiveMode == DownloadMode.QuickMp4
            ? VideoContainer.Mp4
            : SelectedVideoContainer;

        var audioLang = HasMultipleAudioTracks && SelectedAudioTrack is not null
            ? SelectedAudioTrack.LanguageCode
            : settings.PreferredAudioLanguage;

        var parsedSampleRate = ParseSampleRateKey();
        var parsedChannels = ParseChannelsKey();
        var parsedVbr = ParseVbrKey();
        var parsedLufs = ParseLoudnessTargetKey();

        var eval = FormatSelectionEngine.Evaluate(
            effectiveMode,
            SelectedQuality,
            effectiveContainer,
            SelectedAudioFormat,
            SelectedAudioBitrate,
            SelectedCodec,
            PreferWatermarkFree && item.IsWatermarkFreeAvailable,
            settings.PreferRemuxOverRecode,
            item.Formats,
            audioLang,
            preserveOriginalAudioQuality: PreserveOriginalAudioQuality,
            audioSampleRate: parsedSampleRate,
            audioChannels: parsedChannels,
            audioVbrQuality: parsedVbr);

        string? directUrl = item.DirectMediaUrl;
        if (PreferWatermarkFree && item.IsWatermarkFreeAvailable)
        {
            var noWmDirect = item.Formats.FirstOrDefault(f => f.IsWatermarkFree && !string.IsNullOrWhiteSpace(f.DirectUrl))?.DirectUrl;
            if (!string.IsNullOrWhiteSpace(noWmDirect))
                directUrl = noWmDirect;
        }

        var imageTargetFormat = effectiveMode == DownloadMode.ImageOrCarousel ? SelectedImageFormat : ImageFormat.Original;
        var imageFormatLabel = imageTargetFormat != ImageFormat.Original
            ? LocalImageProcessingService.GetExtensionForFormat(imageTargetFormat).ToUpperInvariant()
            : (item.OriginalExtension ?? item.DirectMediaExtension ?? "JPG").ToUpperInvariant();
        var imageQualityLabel = item.Width is > 0 && item.Height is > 0
            ? $"{item.Width}×{item.Height}"
            : eval.EffectiveQualityLabel;

        return new DownloadRequest
        {
            Url = item.SourceUrl,
            Title = item.Title,
            Author = item.Author,
            PlatformId = item.PlatformId,
            PlatformName = item.PlatformName,
            ThumbnailUrl = item.ThumbnailUrl,
            MediaId = item.Id,
            UploadDate = item.UploadDate,
            Duration = item.Duration,
            MediaKind = item.MediaKind,
            DirectMediaUrl = directUrl,
            DirectMediaExtension = item.DirectMediaExtension ?? item.OriginalExtension,
            Mode = effectiveMode,
            VideoQuality = SelectedQuality,
            VideoContainer = effectiveContainer,
            AudioFormat = SelectedAudioFormat,
            AudioBitrate = SelectedAudioBitrate,
            PreserveOriginalAudioQuality = effectiveMode == DownloadMode.AudioOnly && PreserveOriginalAudioQuality,
            AudioSampleRate = effectiveMode == DownloadMode.AudioOnly ? parsedSampleRate : 0,
            AudioChannels = effectiveMode == DownloadMode.AudioOnly ? parsedChannels : 0,
            AudioVbrQuality = effectiveMode == DownloadMode.AudioOnly ? parsedVbr : null,
            NormalizeAudio = effectiveMode == DownloadMode.AudioOnly && NormalizeDownloadedAudio,
            LoudnessTargetLufs = parsedLufs,
            SaveLyrics = effectiveMode == DownloadMode.AudioOnly && SaveLyricsWhenAvailable,
            LyricsText = item.LyricsText,
            LyricsExtension = item.LyricsExtension,
            TrackNumber = item.TrackNumber ?? playlistIndex,
            TrackCount = item.TrackCount ?? playlistCount,
            ReleaseYear = item.ReleaseYear,
            Genre = item.Genre,
            RssFeedId = item.RssFeedId ?? CurrentRssFeedId,
            RssEpisodeGuid = item.EpisodeGuid,
            CodecPreference = SelectedCodec,
            AudioLanguage = audioLang,
            EmbedAudioCoverArt = effectiveMode == DownloadMode.AudioOnly && EmbedAudioCoverArt,
            PreferWatermarkFree = PreferWatermarkFree && item.IsWatermarkFreeAvailable,
            DownloadSubtitles = DownloadSubtitles,
            SubtitleLanguages = SubtitleLanguages,
            EmbedSubtitles = EmbedSubtitles,
            DownloadThumbnail = DownloadThumbnail,
            PreserveMetadata = PreserveMetadata,
            ClipStartSeconds = effectiveMode is DownloadMode.QuickMp4 or DownloadMode.Video or DownloadMode.AudioOnly ? clipStartSec : null,
            ClipEndSeconds = effectiveMode is DownloadMode.QuickMp4 or DownloadMode.Video or DownloadMode.AudioOnly ? clipEndSec : null,
            OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory) ? settings.OutputDirectory : OutputDirectory,
            OrganizeByPlatform = settings.OrganizeByPlatform,
            OrganizeByAuthor = OrganizeByAuthor,
            OrganizeByAlbum = OrganizeByAlbum,
            OrganizeByDate = OrganizeByDate,
            CreatePlaylistSubfolder = createPlaylistSubfolder,
            PlaylistTitle = playlistTitle,
            Album = item.Album ?? playlistTitle,
            PlaylistIndex = playlistIndex,
            PlaylistCount = playlistCount,
            FilenameTemplate = settings.FilenameTemplate,
            DuplicatePolicy = settings.DuplicatePolicy,
            SpeedLimitKbps = settings.SpeedLimitKbps,
            HardwareAcceleration = settings.HardwareAcceleration,
            FormatSelectorOverride = eval.FormatSelector,
            RequiresConversion = eval.RequiresReencode || (effectiveMode == DownloadMode.ImageOrCarousel && (imageTargetFormat != ImageFormat.Original || !PreserveImageMetadata)),
            QualityLabel = effectiveMode == DownloadMode.ImageOrCarousel ? imageQualityLabel : eval.EffectiveQualityLabel,
            FormatLabel = effectiveMode == DownloadMode.ImageOrCarousel ? imageFormatLabel : eval.OutputExtension.ToUpperInvariant(),
            CodecLabel = effectiveMode == DownloadMode.ImageOrCarousel ? "IMG" : eval.EffectiveCodecLabel,
            EstimatedBytes = eval.EstimatedBytes ?? item.FileSizeBytes ?? item.EstimatedSizeBytes,
            TargetImageFormat = imageTargetFormat,
            ImageQuality = Math.Clamp(SelectedImageQuality, 1, 100),
            PreserveImageMetadata = PreserveImageMetadata,
            ExportGalleryAsZip = IsCollectionResult && ExportGalleryAsZip,
            KeepFilesAfterZip = KeepFilesAfterZip,
            CollectionGroupId = collectionGroupId,
            IsHlsStream = IsHlsStreamResult || item.IsHlsStream || HlsStreamHelper.IsHlsUrl(item.SourceUrl),
            RefererUrl = ResolveValidatedRefererOrNull()
        };
    }

    private string? ResolveValidatedRefererOrNull()
    {
        var candidate = !string.IsNullOrWhiteSpace(RefererUrlInput)
            ? RefererUrlInput
            : AnalysisResult?.RefererUrl;
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        var check = UrlValidator.ValidateReferer(candidate);
        return check.IsValid && check.NormalizedUri is not null ? check.NormalizedUri.AbsoluteUri : null;
    }
}
