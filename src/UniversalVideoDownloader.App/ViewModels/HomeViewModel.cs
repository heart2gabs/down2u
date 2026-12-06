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
using UniversalVideoDownloader.Infrastructure.Extractors;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed class RecentDownloadItemViewModel
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string MetadataLine { get; init; } = string.Empty;
    public string? ThumbnailPath { get; init; }
    public DownloadStatus Status { get; init; } = DownloadStatus.Completed;
    public string StatusText { get; init; } = string.Empty;
    public string? FilePath { get; init; }
    public string Url { get; init; } = string.Empty;
    public bool FileExists => !string.IsNullOrWhiteSpace(FilePath) && File.Exists(FilePath);
    public bool CanOpenFile => Status == DownloadStatus.Completed && FileExists;
    public bool CanDragOut => CanOpenFile;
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
    public string DurationText => ByteFormatter.FormatDuration(Model.Duration);
    public string KindBadge => Model.MediaKind switch
    {
        MediaKind.Image => "IMG",
        MediaKind.Gif => "GIF",
        MediaKind.Audio => "AUDIO",
        _ => Model.MaxHeight > 0 ? $"{Model.MaxHeight}p" : "VIDEO"
    };
    public string? ThumbnailPath => Model.LocalThumbnailPath;

    public SelectableMediaItemViewModel(MediaItemInfo model)
    {
        Model = model;
        _isSelected = model.IsSelected;
    }

    partial void OnIsSelectedChanged(bool value)
    {
        Model.IsSelected = value;
    }
}

public sealed partial class HomeViewModel : ObservableObject
{
    private readonly IMediaAnalysisService _analysisService;
    private readonly IDownloadManager _downloadManager;
    private readonly IHistoryRepository _historyRepo;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private readonly IDiagnosticsLogger _logger;
    private CancellationTokenSource? _analysisCts;
    private DateTime _lastRecentRefreshUtc = DateTime.MinValue;
    private DateTime _lastPlatformsToggleUtc = DateTime.MinValue;
    private string _lastAnalyzedUrl = string.Empty;

    public event EventHandler? NavigateToDownloadsRequested;

    public ObservableCollection<RecentDownloadItemViewModel> RecentDownloads { get; } = [];
    [ObservableProperty] private bool _hasRecentDownloads;

    [ObservableProperty] private string _urlInput = string.Empty;
    [ObservableProperty] private string _detectedPlatformLabel = string.Empty;
    [ObservableProperty] private bool _isAnalyzing;
    [ObservableProperty] private bool _isEnqueuing;
    [ObservableProperty] private bool _isBatchPanelOpen;
    [ObservableProperty] private string _batchUrlsText = string.Empty;
    [ObservableProperty] private string _batchDetectedSummary = string.Empty;
    [ObservableProperty] private int _batchValidCount;
    [ObservableProperty] private DownloadMode _batchMode = DownloadMode.QuickMp4;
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
    [ObservableProperty] private bool _preserveMetadata = true;
    [ObservableProperty] private string _outputDirectory = string.Empty;

    // Live Conversion Assessment
    [ObservableProperty] private bool _requiresConversion;
    [ObservableProperty] private string _estimatedSizeText = "—";
    [ObservableProperty] private string _effectiveQualityLabel = string.Empty;
    [ObservableProperty] private string _effectiveOutputExt = "MP4";
    [ObservableProperty] private string _conversionNotice = string.Empty;

    // Error Banner
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private string _errorTechnicalDetails = string.Empty;
    [ObservableProperty] private bool _showTechnicalDetails;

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
    public ObservableCollection<ChapterChipViewModel> Chapters { get; } = [];
    public ObservableCollection<VideoQualityPreset> AvailableQualities { get; } = [];
    public IReadOnlyList<PlatformDescriptor> PriorityPlatforms => PlatformRegistry.PriorityPlatforms;

    public IReadOnlyList<VideoContainer> VideoContainers { get; } = Enum.GetValues<VideoContainer>();
    public IReadOnlyList<AudioFormat> AudioFormats { get; } = Enum.GetValues<AudioFormat>();
    public IReadOnlyList<AudioBitrate> AudioBitrates { get; } = Enum.GetValues<AudioBitrate>();
    public IReadOnlyList<VideoCodecPreference> VideoCodecs { get; } = Enum.GetValues<VideoCodecPreference>();

    public bool IsQuickMode => SelectedMode == DownloadMode.QuickMp4;
    public bool IsVideoMode => SelectedMode == DownloadMode.Video;
    public bool IsAudioMode => SelectedMode == DownloadMode.AudioOnly;
    public bool IsImageMode => SelectedMode == DownloadMode.ImageOrCarousel;
    public bool ShowVideoQualitySelector => SelectedMode is DownloadMode.QuickMp4 or DownloadMode.Video;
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
        ISettingsService settingsService,
        ShellService shell,
        IDiagnosticsLogger logger)
    {
        _analysisService = analysisService;
        _downloadManager = downloadManager;
        _historyRepo = historyRepo;
        _settingsService = settingsService;
        _shell = shell;
        _logger = logger;

        SyncDefaultsFromSettings(settingsService.Current);
        settingsService.SettingsChanged += (_, s) => SyncDefaultsFromSettings(s);
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RecalculateAssessment();
            OnPropertyChanged(nameof(DownloadButtonText));
            _ = RefreshRecentDownloadsAsync();
        };

        _downloadManager.JobAdded += (_, _) => _ = RefreshRecentDownloadsAsync();
        _downloadManager.JobCompleted += (_, _) => _ = RefreshRecentDownloadsAsync();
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
            var recent = _downloadManager.GetSnapshot()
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
                        ? $"{loc["Status_Downloading"]} {job.ProgressPercent:F0}%"
                        : loc[$"Status_{job.Status}"];

                    return new RecentDownloadItemViewModel
                    {
                        Id = job.Id,
                        Title = string.IsNullOrWhiteSpace(job.Title) ? job.FileName : job.Title,
                        MetadataLine = string.Join(" · ", metaParts),
                        ThumbnailPath = job.LocalThumbnailPath,
                        Status = job.Status,
                        StatusText = statusText,
                        FilePath = job.OutputFilePath,
                        Url = job.Url
                    };
                })
                .ToList();

            var disp = Application.Current?.Dispatcher;
            if (disp is null || disp.CheckAccess())
            {
                RecentDownloads.Clear();
                foreach (var item in recent)
                    RecentDownloads.Add(item);
                HasRecentDownloads = RecentDownloads.Count > 0;
            }
            else
            {
                disp.BeginInvoke(() =>
                {
                    RecentDownloads.Clear();
                    foreach (var item in recent)
                        RecentDownloads.Add(item);
                    HasRecentDownloads = RecentDownloads.Count > 0;
                });
            }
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

    private void SyncDefaultsFromSettings(AppSettings s)
    {
        OutputDirectory = s.OutputDirectory;
        SelectedMode = s.DefaultDownloadMode;
        BatchMode = s.DefaultDownloadMode;
        SelectedQuality = s.DefaultVideoQuality;
        SelectedVideoContainer = s.DefaultVideoContainer;
        SelectedAudioFormat = s.DefaultAudioFormat;
        SelectedAudioBitrate = s.DefaultAudioBitrate;
        SelectedCodec = s.DefaultVideoCodec;
        DownloadSubtitles = s.AutoDownloadSubtitles;
        SubtitleLanguages = s.SubtitleLanguages;
        EmbedSubtitles = s.EmbedSubtitles;
        DownloadThumbnail = s.DownloadThumbnail;
        PreserveMetadata = s.PreserveMetadata;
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

    partial void OnSelectedModeChanged(DownloadMode value)
    {
        OnPropertyChanged(nameof(IsQuickMode));
        OnPropertyChanged(nameof(IsVideoMode));
        OnPropertyChanged(nameof(IsAudioMode));
        OnPropertyChanged(nameof(IsImageMode));
        OnPropertyChanged(nameof(ShowVideoQualitySelector));
        OnPropertyChanged(nameof(CanUseClip));
        RecalculateAssessment();
    }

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
    }
    partial void OnCollectionDuplicateCountChanged(int value) => OnPropertyChanged(nameof(HasCollectionDuplicates));
    partial void OnClipStartTextChanged(string value) => ValidateClipInputs();
    partial void OnClipEndTextChanged(string value) => ValidateClipInputs();

    partial void OnSelectedQualityChanged(VideoQualityPreset value) => RecalculateAssessment();
    partial void OnSelectedVideoContainerChanged(VideoContainer value) => RecalculateAssessment();
    partial void OnSelectedAudioFormatChanged(AudioFormat value) => RecalculateAssessment();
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
            OutputDirectory = picked;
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

        var settings = _settingsService.Current;
        var requests = urls.Select(u =>
        {
            var platform = PlatformRegistry.Detect(u);
            var eval = FormatSelectionEngine.Evaluate(
                BatchMode,
                settings.DefaultVideoQuality,
                settings.DefaultVideoContainer,
                settings.DefaultAudioFormat,
                settings.DefaultAudioBitrate,
                settings.DefaultVideoCodec,
                preferWatermarkFree: true,
                preferRemuxOverRecode: settings.PreferRemuxOverRecode,
                availableFormats: null);

            return new DownloadRequest
            {
                Url = u.AbsoluteUri,
                Title = $"{platform.DisplayName} — {u.Segments.LastOrDefault()?.Trim('/') ?? u.Host}",
                Author = platform.DisplayName,
                PlatformId = platform.Id,
                PlatformName = platform.DisplayName,
                Mode = BatchMode,
                VideoQuality = settings.DefaultVideoQuality,
                VideoContainer = settings.DefaultVideoContainer,
                AudioFormat = settings.DefaultAudioFormat,
                AudioBitrate = settings.DefaultAudioBitrate,
                CodecPreference = settings.DefaultVideoCodec,
                PreferWatermarkFree = true,
                DownloadSubtitles = settings.AutoDownloadSubtitles,
                SubtitleLanguages = settings.SubtitleLanguages,
                EmbedSubtitles = settings.EmbedSubtitles,
                DownloadThumbnail = settings.DownloadThumbnail,
                PreserveMetadata = settings.PreserveMetadata,
                OutputDirectory = OutputDirectory,
                OrganizeByPlatform = settings.OrganizeByPlatform,
                FilenameTemplate = settings.FilenameTemplate,
                DuplicatePolicy = settings.DuplicatePolicy,
                SpeedLimitKbps = settings.SpeedLimitKbps,
                HardwareAcceleration = settings.HardwareAcceleration,
                FormatSelectorOverride = eval.FormatSelector,
                RequiresConversion = eval.RequiresReencode,
                QualityLabel = eval.EffectiveQualityLabel,
                FormatLabel = eval.OutputExtension.ToUpperInvariant(),
                CodecLabel = eval.EffectiveCodecLabel
            };
        }).ToList();

        IsEnqueuing = true;
        try
        {
            await _downloadManager.EnqueueBatchAsync(requests);
            BatchUrlsText = string.Empty;
            IsBatchPanelOpen = false;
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
            var eval = FormatSelectionEngine.Evaluate(
                mode, settings.DefaultVideoQuality, settings.DefaultVideoContainer,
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
                VideoContainer = settings.DefaultVideoContainer,
                AudioFormat = settings.DefaultAudioFormat,
                AudioBitrate = settings.DefaultAudioBitrate,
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
                CodecLabel = eval.EffectiveCodecLabel
            });
        }
    }

    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        var raw = UrlInput.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        _analysisCts?.Cancel();
        _analysisCts?.Dispose();
        _analysisCts = new CancellationTokenSource();

        ErrorMessage = string.Empty;
        ErrorTechnicalDetails = string.Empty;
        ShowTechnicalDetails = false;
        IsAnalyzing = true;

        try
        {
            var result = await _analysisService.AnalyzeAsync(raw, _analysisCts.Token);
            _lastAnalyzedUrl = raw;
            ApplyAnalysisResult(result);
            await CheckDuplicatesAsync(result, _analysisCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Replaced by a newer analysis request
        }
        catch (MediaExtractionException ex)
        {
            ClearAnalysis();
            ErrorMessage = LocalizationService.Instance[ex.ResourceKey];
            ErrorTechnicalDetails = ex.TechnicalDetails;
        }
        catch (Exception ex)
        {
            ClearAnalysis();
            var classified = ErrorClassifier.Classify(ex.Message, ex);
            ErrorMessage = LocalizationService.Instance[classified.ResourceKey];
            ErrorTechnicalDetails = classified.SanitizedTechnicalDetails;
        }
        finally
        {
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
        HasPreviewThumbnail = !string.IsNullOrWhiteSpace(result.ThumbnailUrl) || !string.IsNullOrWhiteSpace(first.ThumbnailUrl);
        HasSubtitlesOption = !result.Items.All(i => i.MediaKind is MediaKind.Image or MediaKind.Gif) &&
                             (first.Subtitles.Count > 0 || result.Platform.SupportsSubtitles);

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
            ? $"{result.Items.Count} itens"
            : ByteFormatter.FormatDuration(first.Duration);

        if (result.AvailableResolutions.Count > 0)
        {
            var fpsNote = first.MaxFps >= 48 ? $" · {(int)Math.Round(first.MaxFps)} FPS" : string.Empty;
            PreviewMaxResolution = $"{result.AvailableResolutions[0]}{fpsNote}";
        }
        else if (first.MediaKind is MediaKind.Image or MediaKind.Gif)
        {
            PreviewMaxResolution = first.MediaKind.ToString().ToUpperInvariant();
        }
        else
        {
            PreviewMaxResolution = "Original";
        }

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
        OnPropertyChanged(nameof(SelectedCollectionCount));
        OnPropertyChanged(nameof(CanStartDownload));
        OnPropertyChanged(nameof(DownloadButtonText));

        // Populate ONLY qualities genuinely available for this media (never upscale artificially!)
        AvailableQualities.Clear();
        foreach (var q in FormatSelectionEngine.GetAvailableQualityPresets(first.Formats))
            AvailableQualities.Add(q);

        if (!AvailableQualities.Contains(SelectedQuality))
            SelectedQuality = VideoQualityPreset.Best;

        // Auto-select ImageOrCarousel mode for pure image/GIF posts
        if (result.Items.All(i => i.MediaKind is MediaKind.Image or MediaKind.Gif))
        {
            SelectedMode = DownloadMode.ImageOrCarousel;
        }
        else if (SelectedMode == DownloadMode.ImageOrCarousel)
        {
            SelectedMode = _settingsService.Current.DefaultDownloadMode;
        }

        RecalculateAssessment();
        HasAnalysisResult = true;
    }

    private void RecalculateAssessment()
    {
        var formats = AnalysisResult?.Items.FirstOrDefault()?.Formats;
        var assessment = FormatSelectionEngine.Evaluate(
            SelectedMode,
            SelectedQuality,
            SelectedVideoContainer,
            SelectedAudioFormat,
            SelectedAudioBitrate,
            SelectedCodec,
            PreferWatermarkFree && ShowWatermarkFreeOption,
            _settingsService.Current.PreferRemuxOverRecode,
            formats);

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
        foreach (var item in CollectionItems) item.IsSelected = true;
    }

    [RelayCommand]
    private void DeselectAllItems()
    {
        foreach (var item in CollectionItems) item.IsSelected = false;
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
        if (AnalysisResult is null || AnalysisResult.Items.Count == 0) return;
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

    [RelayCommand]
    private async Task DownloadSubtitlesOnlyAsync(string? formatName)
    {
        if (AnalysisResult is null || AnalysisResult.Items.Count == 0) return;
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
            var to = end.HasValue ? ByteFormatter.FormatTimestamp(end.Value) : "fim";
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
        ErrorMessage = string.Empty;
        ErrorTechnicalDetails = string.Empty;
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

        var selectedItems = IsCollectionResult
            ? CollectionItems.Where(i => i.IsSelected).Select(i => i.Model).ToList()
            : AnalysisResult.Items.Take(1).ToList();

        if (selectedItems.Count == 0) return;

        IsEnqueuing = true;
        try
        {
            var settings = _settingsService.Current;
            var requests = selectedItems.Select(item => BuildRequestForItem(item, SelectedMode, settings, clipStart, clipEnd)).ToList();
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
        double? clipEndSec = null)
    {
        var effectiveMode = item.MediaKind is MediaKind.Image or MediaKind.Gif
            ? DownloadMode.ImageOrCarousel
            : mode;

        var eval = FormatSelectionEngine.Evaluate(
            effectiveMode,
            SelectedQuality,
            SelectedVideoContainer,
            SelectedAudioFormat,
            SelectedAudioBitrate,
            SelectedCodec,
            PreferWatermarkFree && item.IsWatermarkFreeAvailable,
            settings.PreferRemuxOverRecode,
            item.Formats);

        string? directUrl = item.DirectMediaUrl;
        if (PreferWatermarkFree && item.IsWatermarkFreeAvailable)
        {
            var noWmDirect = item.Formats.FirstOrDefault(f => f.IsWatermarkFree && !string.IsNullOrWhiteSpace(f.DirectUrl))?.DirectUrl;
            if (!string.IsNullOrWhiteSpace(noWmDirect))
                directUrl = noWmDirect;
        }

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
            DirectMediaExtension = item.DirectMediaExtension,
            Mode = effectiveMode,
            VideoQuality = SelectedQuality,
            VideoContainer = SelectedVideoContainer,
            AudioFormat = SelectedAudioFormat,
            AudioBitrate = SelectedAudioBitrate,
            CodecPreference = SelectedCodec,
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
            FilenameTemplate = settings.FilenameTemplate,
            DuplicatePolicy = settings.DuplicatePolicy,
            SpeedLimitKbps = settings.SpeedLimitKbps,
            HardwareAcceleration = settings.HardwareAcceleration,
            FormatSelectorOverride = eval.FormatSelector,
            RequiresConversion = eval.RequiresReencode,
            QualityLabel = eval.EffectiveQualityLabel,
            FormatLabel = effectiveMode == DownloadMode.ImageOrCarousel
                ? (item.DirectMediaExtension ?? "JPG").ToUpperInvariant()
                : eval.OutputExtension.ToUpperInvariant(),
            CodecLabel = eval.EffectiveCodecLabel,
            EstimatedBytes = eval.EstimatedBytes ?? item.EstimatedSizeBytes
        };
    }
}
