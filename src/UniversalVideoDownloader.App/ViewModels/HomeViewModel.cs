using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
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

public sealed partial class HomeViewModel : ObservableObject
{
    private readonly IMediaAnalysisService _analysisService;
    private readonly IDownloadManager _downloadManager;
    private readonly IHistoryRepository _historyRepo;
    private readonly IDependencyManager _dependencyManager;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private readonly IDiagnosticsLogger _logger;
    private CancellationTokenSource? _analysisCts;
    private DateTime _lastRecentRefreshUtc = DateTime.MinValue;
    private DateTime _lastPlatformsToggleUtc = DateTime.MinValue;
    private string _lastAnalyzedUrl = string.Empty;

    public event EventHandler? NavigateToDownloadsRequested;
    public event EventHandler<string>? SendToConverterRequested;
    public event EventHandler<string>? InspectMediaRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;
    public event EventHandler<ImageConversionOperation>? QuickToolRequested;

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
    public bool ShowEmbedAudioCoverArtCheckbox => IsAudioMode && YtDlpArgumentBuilder.SupportsEmbeddedCoverArt(SelectedAudioFormat);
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
        string.Equals(UrlInput.Trim(), _lastAnalyzedUrl, StringComparison.OrdinalIgnoreCase);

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
        ISettingsService settingsService,
        ShellService shell,
        IDiagnosticsLogger logger)
    {
        _analysisService = analysisService;
        _downloadManager = downloadManager;
        _historyRepo = historyRepo;
        _dependencyManager = dependencyManager;
        _settingsService = settingsService;
        _shell = shell;
        _logger = logger;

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
            RecalculateAssessment();
            ValidateClipInputs();
            UpdateOutputDriveFreeSpace();
            if (AnalysisResult is not null && AnalysisResult.IsCollection)
                PreviewDuration = LocalizationService.Instance.Format("Preview_ItemsCount", AnalysisResult.Items.Count);
            OnPropertyChanged(nameof(DownloadButtonText));
            _ = RefreshRecentDownloadsAsync();
        };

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
        SyncFolderShortcuts(s);
        UpdateOutputDriveFreeSpace();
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
            ? PlatformRegistry.Detect(validation.NormalizedUri).DisplayName
            : string.Empty;
        OnPropertyChanged(nameof(CanAnalyze));
        OnPropertyChanged(nameof(IsCurrentUrlAnalyzed));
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

    partial void OnErrorKindChanged(DownloadErrorKind value) => OnPropertyChanged(nameof(CanRecoverYtDlp));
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
        OnPropertyChanged(nameof(CanUseClip));
        RecalculateAssessment();
    }

    partial void OnDownloadSubtitlesChanged(bool value) =>
        OnPropertyChanged(nameof(ShowEmbedSubtitlesCheckbox));

    partial void OnHasAnalysisResultChanged(bool value)
    {
        OnPropertyChanged(nameof(CanUseClip));
        OnPropertyChanged(nameof(CanStartDownload));
        OnPropertyChanged(nameof(DownloadButtonText));
        OnPropertyChanged(nameof(IsCurrentUrlAnalyzed));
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
        OnPropertyChanged(nameof(ShowEmbedAudioCoverArtCheckbox));
        RecalculateAssessment();
    }
    partial void OnSelectedAudioBitrateChanged(AudioBitrate value) => RecalculateAssessment();
    partial void OnSelectedCodecChanged(VideoCodecPreference value) => RecalculateAssessment();
    partial void OnPreferWatermarkFreeChanged(bool value) => RecalculateAssessment();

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
    private void OpenQuickTool(string operationName)
    {
        if (Enum.TryParse<ImageConversionOperation>(operationName, ignoreCase: true, out var op))
            QuickToolRequested?.Invoke(this, op);
    }

    [RelayCommand]
    private async Task LoadMoreGalleryItemsAsync()
    {
        if (IsAnalyzing || !HasMoreGalleryItems)
            return;

        CurrentGalleryLimit = Math.Min(GalleryDlExtractor.HardMaxItemsCap, CurrentGalleryLimit + GalleryDlExtractor.DefaultMaxItems);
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
            var result = await _analysisService.AnalyzeAsync(raw, SelectedCategoryHint, CurrentGalleryLimit, localCts.Token);
            if (!ReferenceEquals(_analysisCts, localCts))
                return;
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
        else if (SelectedCategoryHint == MediaCategory.Audio)
        {
            SelectedMode = DownloadMode.AudioOnly;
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
            audioLang);

        RequiresConversion = assessment.RequiresReencode;
        EffectiveQualityLabel = assessment.EffectiveQualityLabel;
        EffectiveOutputExt = assessment.OutputExtension.ToUpperInvariant();
        EstimatedSizeText = assessment.EstimatedBytes.HasValue
            ? ByteFormatter.FormatBytes(assessment.EstimatedBytes)
            : (AnalysisResult?.Items.FirstOrDefault()?.EstimatedSizeBytes is { } s ? ByteFormatter.FormatBytes(s) : "—");

        var loc = LocalizationService.Instance;
        ConversionNotice = assessment.RequiresReencode
            ? loc["Preview_RecodeWarning"]
            : SelectedMode == DownloadMode.QuickMp4
                ? loc["Preview_QuickNote"]
                : loc["Preview_NoRecodeInfo"];
    }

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
        _lastAnalyzedUrl = string.Empty;
        AnalysisResult = null;
        HasAnalysisResult = false;
        IsCollectionResult = false;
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
            audioLang);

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
            CollectionGroupId = collectionGroupId
        };
    }
}
