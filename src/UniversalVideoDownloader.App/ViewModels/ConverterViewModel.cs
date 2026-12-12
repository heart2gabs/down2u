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
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class ConverterItemViewModel : ObservableObject, IDraggableFileItem
{
    public string InputFilePath { get; }
    public string FileName { get; }
    public long InputSizeBytes { get; }
    public LocalMediaProbeResult? ProbeResult { get; private set; }

    [ObservableProperty] private string _inputMetadataLine = string.Empty;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isProcessing;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _hasFailed;
    [ObservableProperty] private string? _outputFilePath;
    [ObservableProperty] private string _outputSummaryText = string.Empty;
    [ObservableProperty] private string? _errorMessage;

    public bool IsImage => LocalMediaConverterService.IsSupportedImageFile(InputFilePath);
    public string? ThumbnailPath => IsImage ? InputFilePath : null;
    public bool HasVideo => !IsImage && (ProbeResult?.HasVideo ?? true);
    public double DurationSeconds => ProbeResult?.DurationSeconds ?? 0;
    public bool CanOpenOutput => IsCompleted && !string.IsNullOrWhiteSpace(OutputFilePath) && File.Exists(OutputFilePath);
    public bool CanDragOut => CanOpenOutput;
    public string? DraggableFilePath => CanOpenOutput ? OutputFilePath : null;
    public string InspectTargetPath => CanOpenOutput && !string.IsNullOrWhiteSpace(OutputFilePath) ? OutputFilePath : InputFilePath;

    public ConverterItemViewModel(string inputFilePath)
    {
        InputFilePath = inputFilePath;
        FileName = Path.GetFileName(inputFilePath);
        InputSizeBytes = File.Exists(inputFilePath) ? new FileInfo(inputFilePath).Length : 0;
        InputMetadataLine = ByteFormatter.FormatBytes(InputSizeBytes);
        StatusText = LocalizationService.Instance["Converter_Ready"];
    }

    public void ApplyProbe(LocalMediaProbeResult probe)
    {
        ProbeResult = probe;
        var parts = new List<string> { ByteFormatter.FormatBytes(probe.FileSizeBytes) };
        if (probe.IsImage)
        {
            if (probe.Width is > 0 && probe.Height is > 0)
                parts.Add($"{probe.Width}×{probe.Height}");
            if (!string.IsNullOrWhiteSpace(probe.ImageFormatName))
                parts.Add(probe.ImageFormatName);
            if (probe.ColorDepth is > 0)
                parts.Add($"{probe.ColorDepth}-bit");
            if (probe.HasAlpha == true)
                parts.Add("Alpha");
            if (probe.FrameCount is > 1)
                parts.Add($"{probe.FrameCount}f");
            if (probe.HasExif == true)
                parts.Add("EXIF");
        }
        else
        {
            if (probe.DurationSeconds > 0)
                parts.Add(ByteFormatter.FormatDuration(TimeSpan.FromSeconds(probe.DurationSeconds)));
            if (probe.Width is > 0 && probe.Height is > 0)
                parts.Add($"{probe.Width}×{probe.Height}");
            if (!string.IsNullOrWhiteSpace(probe.VideoCodec))
                parts.Add(FormatSelectionEngine.NormalizeCodecDisplay(probe.VideoCodec));
            else if (!string.IsNullOrWhiteSpace(probe.AudioCodec))
                parts.Add(probe.AudioCodec.ToUpperInvariant());
            if (probe.IsHdr)
                parts.Add("HDR");
            if (probe.IsVariableFrameRate)
                parts.Add("VFR");
        }

        InputMetadataLine = string.Join(" · ", parts);
        OnPropertyChanged(nameof(HasVideo));
        OnPropertyChanged(nameof(DurationSeconds));
    }

    partial void OnIsCompletedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOpenOutput));
        OnPropertyChanged(nameof(CanDragOut));
        OnPropertyChanged(nameof(InspectTargetPath));
    }

    partial void OnOutputFilePathChanged(string? value)
    {
        OnPropertyChanged(nameof(CanOpenOutput));
        OnPropertyChanged(nameof(CanDragOut));
        OnPropertyChanged(nameof(InspectTargetPath));
    }
}

public sealed partial class ConverterViewModel : ObservableObject
{
    private readonly ILocalMediaConverterService _converterService;
    private readonly ILocalImageProcessingService _imageService;
    private readonly IAudioWaveformService _waveformService;
    private readonly IHistoryRepository _historyRepo;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private readonly NotificationService _notifications;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _waveformCts;
    private Task? _activeBatchTask;

    private static readonly IReadOnlyList<LocalConversionPreset> VideoPresets =
    [
        LocalConversionPreset.CompressDiscord10Mb,
        LocalConversionPreset.CompressWhatsApp25Mb,
        LocalConversionPreset.CompressCustomTargetMb,
        LocalConversionPreset.LosslessTrim,
        LocalConversionPreset.PrepareForEditorsHdrToSdrCfr,
        LocalConversionPreset.ResizeResolution,
        LocalConversionPreset.ConcatenateClips,
        LocalConversionPreset.RemuxToMp4,
        LocalConversionPreset.RemoveAudioMute,
        LocalConversionPreset.ConvertToGif,
        LocalConversionPreset.ConvertToWebP,
        LocalConversionPreset.ExtractAudio,
        LocalConversionPreset.NormalizeAudioLufs
    ];

    private static readonly IReadOnlyList<LocalConversionPreset> AudioPresets =
    [
        LocalConversionPreset.ExtractAudio,
        LocalConversionPreset.NormalizeAudioLufs,
        LocalConversionPreset.LosslessTrim,
        LocalConversionPreset.ConcatenateClips
    ];

    public event EventHandler? ConversionProgressChanged;
    public event EventHandler<string>? InspectMediaRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;
    public event EventHandler<string?>? PreviewSourceChanged;
    public event EventHandler? ReleasePreviewMediaRequested;
    public event EventHandler? ConversionHistoryRecorded;

    public ObservableCollection<ConverterItemViewModel> Items { get; } = [];
    public ObservableCollection<string> RecentOutputDirectories { get; } = [];
    public ObservableCollection<string> FavoriteOutputDirectories { get; } = [];
    public ObservableCollection<FilterOption> AudioSampleRateOptions { get; } = [];
    public ObservableCollection<FilterOption> AudioChannelOptions { get; } = [];
    public ObservableCollection<FilterOption> AudioVbrOptions { get; } = [];
    public ObservableCollection<FilterOption> LoudnessTargetOptions { get; } = [];

    public IReadOnlyList<LocalConversionPreset> Presets => SelectedConverterCategory == MediaCategory.Audio ? AudioPresets : VideoPresets;
    public IReadOnlyList<AudioFormat> AudioFormats { get; } = Enum.GetValues<AudioFormat>();
    public IReadOnlyList<AudioBitrate> AudioBitrates { get; } = Enum.GetValues<AudioBitrate>();
    public IReadOnlyList<int> ResizeHeights { get; } = [1080, 720, 480];

    // v2.1 Image Converter Options
    public IReadOnlyList<ImageFormat> ImageConvertFormats { get; } =
        [ImageFormat.Jpg, ImageFormat.Png, ImageFormat.WebP, ImageFormat.Avif, ImageFormat.Heic, ImageFormat.Bmp, ImageFormat.Tiff, ImageFormat.Ico, ImageFormat.Gif];
    public IReadOnlyList<ImageFormat> ImageOptionalFormats { get; } = Enum.GetValues<ImageFormat>();
    public IReadOnlyList<ImageResizeMode> ImageResizeModes { get; } = Enum.GetValues<ImageResizeMode>();

    [ObservableProperty] private MediaCategory _selectedConverterCategory = MediaCategory.Video;
    [ObservableProperty] private ImageConversionOperation _selectedImageOperation = ImageConversionOperation.Convert;
    [ObservableProperty] private ImageFormat _selectedImageConvertFormat = ImageFormat.WebP;
    [ObservableProperty] private ImageFormat _selectedImageCompressFormat = ImageFormat.Original;
    [ObservableProperty] private ImageFormat _selectedImageResizeFormat = ImageFormat.Original;
    [ObservableProperty] private int _imageQuality = 90;
    [ObservableProperty] private int _imageCompressQuality = 80;
    [ObservableProperty] private bool _useImageTargetSizeKb;
    [ObservableProperty] private string _imageTargetSizeKbText = "500";
    [ObservableProperty] private bool _stripImageMetadata;
    [ObservableProperty] private ImageResizeMode _selectedImageResizeMode = ImageResizeMode.FitWithin;
    [ObservableProperty] private string _imageResizeWidthText = "1920";
    [ObservableProperty] private string _imageResizeHeightText = "1080";
    [ObservableProperty] private string _imageResizePercentText = "50";
    [ObservableProperty] private bool _imageResizeDoNotUpscale = true;

    [ObservableProperty] private LocalConversionPreset _selectedPreset = LocalConversionPreset.CompressDiscord10Mb;
    [ObservableProperty] private string _customTargetMbText = "10";
    [ObservableProperty] private AudioFormat _selectedAudioFormat = AudioFormat.Mp3;
    [ObservableProperty] private AudioBitrate _selectedAudioBitrate = AudioBitrate.Kbps320;
    [ObservableProperty] private bool _preserveOriginalAudioQuality;
    [ObservableProperty] private string _selectedAudioSampleRateKey = "0";
    [ObservableProperty] private string _selectedAudioChannelsKey = "0";
    [ObservableProperty] private string _selectedAudioVbrKey = "off";
    [ObservableProperty] private string _selectedLoudnessTargetKey = "-14";
    [ObservableProperty] private bool _showAudioLosslessFromLossyWarning;
    [ObservableProperty] private string _audioLosslessFromLossyWarningText = string.Empty;
    [ObservableProperty] private int _selectedResizeHeight = 1080;
    [ObservableProperty] private int _animatedFps = 15;
    [ObservableProperty] private int _animatedMaxWidth = 480;
    [ObservableProperty] private string _animatedFpsText = "15";
    [ObservableProperty] private string _animatedMaxWidthText = "480";
    [ObservableProperty] private bool _saveInSourceFolder = true;
    [ObservableProperty] private string _customOutputDirectory = string.Empty;
    [ObservableProperty] private bool _isConverting;
    [ObservableProperty] private bool _hasItems;
    [ObservableProperty] private int _activeProcessingCount;
    [ObservableProperty] private double _overallProgressPercent;
    [ObservableProperty] private bool _isOverallIndeterminate;
    [ObservableProperty] private string _batchStatusText = string.Empty;

    // v2.0.5 Trim In/Out + Native Mini-Preview + Frame Capture
    [ObservableProperty] private ConverterItemViewModel? _selectedItem;
    [ObservableProperty] private bool _isTrimPreviewOpen;
    [ObservableProperty] private string _trimStartText = string.Empty;
    [ObservableProperty] private string _trimEndText = string.Empty;
    [ObservableProperty] private string _trimValidationError = string.Empty;
    [ObservableProperty] private string _trimRangeBadgeText = string.Empty;
    [ObservableProperty] private double _previewPositionSeconds;
    [ObservableProperty] private double _previewDurationSeconds;
    [ObservableProperty] private bool _isPreviewPlaying;
    [ObservableProperty] private bool _isCapturingFrame;

    // v2.2 Interactive Audio Waveform
    [ObservableProperty] private IReadOnlyList<float>? _waveformPeaks;
    [ObservableProperty] private bool _isLoadingWaveform;
    [ObservableProperty] private double? _trimStartSeconds;
    [ObservableProperty] private double? _trimEndSeconds;

    // v2.0.5 Concatenation Output Banner
    [ObservableProperty] private string? _lastConcatOutputPath;
    [ObservableProperty] private string _lastConcatSummaryText = string.Empty;
    [ObservableProperty] private string? _lastConcatErrorMessage;

    public bool IsVideoCategory => SelectedConverterCategory == MediaCategory.Video;
    public bool IsAudioCategory => SelectedConverterCategory == MediaCategory.Audio;
    public bool IsImageCategory => SelectedConverterCategory == MediaCategory.Image;
    public bool IsVideoOrAudioCategory => !IsImageCategory;
    public bool IsImageConvertOp => SelectedImageOperation == ImageConversionOperation.Convert;
    public bool IsImageCompressOp => SelectedImageOperation == ImageConversionOperation.Compress;
    public bool IsImageResizeOp => SelectedImageOperation == ImageConversionOperation.Resize;
    public bool ShowImageResizeWidth => IsImageResizeOp && SelectedImageResizeMode is ImageResizeMode.FitWithin or ImageResizeMode.ExactWidth;
    public bool ShowImageResizeHeight => IsImageResizeOp && SelectedImageResizeMode is ImageResizeMode.FitWithin or ImageResizeMode.ExactHeight;
    public bool ShowImageResizePercent => IsImageResizeOp && SelectedImageResizeMode == ImageResizeMode.Percentage;

    public bool IsCustomSizeSelected => IsVideoOrAudioCategory && SelectedPreset == LocalConversionPreset.CompressCustomTargetMb;
    public bool IsExtractAudioSelected => IsVideoOrAudioCategory && SelectedPreset == LocalConversionPreset.ExtractAudio;
    public bool IsNormalizeLufsSelected => IsVideoOrAudioCategory && SelectedPreset == LocalConversionPreset.NormalizeAudioLufs;
    public bool ShowExtractAudioFormatControls => IsExtractAudioSelected && !PreserveOriginalAudioQuality;
    public bool ShowExtractAudioVbr => ShowExtractAudioFormatControls && FormatSelectionEngine.SupportsAudioVbr(SelectedAudioFormat);
    public bool ShowExtractAudioBitrate => ShowExtractAudioFormatControls && !FormatSelectionEngine.IsLosslessAudioFormat(SelectedAudioFormat) && SelectedAudioVbrKey == "off";
    public bool IsAnimatedSelected => IsVideoOrAudioCategory && SelectedPreset is LocalConversionPreset.ConvertToGif or LocalConversionPreset.ConvertToWebP;
    public bool IsResizeSelected => IsVideoOrAudioCategory && SelectedPreset == LocalConversionPreset.ResizeResolution;
    public bool IsConcatSelected => IsVideoOrAudioCategory && SelectedPreset == LocalConversionPreset.ConcatenateClips;
    public bool ShowTrimToggle => IsVideoOrAudioCategory && !IsConcatSelected && HasItems;
    public bool HasPreviewItem => !IsImageCategory && SelectedItem is not null && !SelectedItem.IsImage && File.Exists(SelectedItem.InputFilePath);
    public bool ShowWaveform => HasPreviewItem && (SelectedItem?.ProbeResult?.HasAudio ?? true);
    public bool PreviewItemHasVideo => HasPreviewItem && SelectedItem!.HasVideo;
    public bool CanCaptureFrame => PreviewItemHasVideo && !IsCapturingFrame && !IsConverting;
    public string PreviewPositionText => ByteFormatter.FormatTimestamp(PreviewPositionSeconds);
    public string PreviewDurationText => ByteFormatter.FormatTimestamp(PreviewDurationSeconds);
    public bool HasConcatOutput => !string.IsNullOrWhiteSpace(LastConcatOutputPath) && File.Exists(LastConcatOutputPath);
    public bool IsCurrentCustomFolderFavorite => FavoriteOutputDirectories.Any(d =>
        string.Equals(d, NormalizeDir(CustomOutputDirectory), StringComparison.OrdinalIgnoreCase));

    public int PendingCount => Items.Count(i => !i.IsCompleted);
    public bool CanStartConvert => !IsConverting && (IsConcatSelected ? Items.Count >= 2 : PendingCount > 0);
    public string ConvertButtonText
    {
        get
        {
            var loc = LocalizationService.Instance;
            if (IsConcatSelected)
                return loc.Format("Converter_JoinClips", Items.Count);
            return PendingCount > 0
                ? loc.Format("Converter_StartAll", PendingCount)
                : loc["Converter_AllDone"];
        }
    }

    public ConverterViewModel(
        ILocalMediaConverterService converterService,
        ILocalImageProcessingService imageService,
        IAudioWaveformService waveformService,
        IHistoryRepository historyRepo,
        ISettingsService settingsService,
        ShellService shell,
        NotificationService notifications)
    {
        _converterService = converterService;
        _imageService = imageService;
        _waveformService = waveformService;
        _historyRepo = historyRepo;
        _settingsService = settingsService;
        _shell = shell;
        _notifications = notifications;
        CustomOutputDirectory = settingsService.Current.OutputDirectory;
        ImageQuality = Math.Clamp(settingsService.Current.DefaultImageQuality, 1, 100);
        StripImageMetadata = !settingsService.Current.PreserveImageMetadata;
        SelectedAudioFormat = settingsService.Current.DefaultAudioFormat;
        SelectedAudioSampleRateKey = settingsService.Current.DefaultAudioSampleRate.ToString(CultureInfo.InvariantCulture);
        SelectedAudioChannelsKey = settingsService.Current.DefaultAudioChannels.ToString(CultureInfo.InvariantCulture);
        SelectedAudioVbrKey = settingsService.Current.DefaultAudioVbrQuality.HasValue
            ? settingsService.Current.DefaultAudioVbrQuality.Value.ToString(CultureInfo.InvariantCulture)
            : "off";
        SelectedLoudnessTargetKey = ((int)Math.Round(LocalMediaConverterService.NormalizeLoudnessTargetLufs(settingsService.Current.DefaultLoudnessTargetLufs))).ToString(CultureInfo.InvariantCulture);
        RebuildAudioOptionLabels();
        SyncFolderShortcuts(settingsService.Current);

        settingsService.SettingsChanged += (_, s) =>
        {
            var disp = Application.Current?.Dispatcher;
            if (disp is null || disp.CheckAccess())
                SyncFolderShortcuts(s);
            else
                disp.BeginInvoke(() => SyncFolderShortcuts(s));
        };

        Items.CollectionChanged += (_, _) => NotifyQueueMetricsChanged();
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RebuildAudioOptionLabels();
            NotifyQueueMetricsChanged();
            ValidateTrimInputs();
            UpdateAudioLosslessWarning();
            OnPropertyChanged(nameof(Presets));
        };
    }

    private void RebuildAudioOptionLabels()
    {
        var loc = LocalizationService.Instance;
        var curSr = SelectedAudioSampleRateKey;
        var curCh = SelectedAudioChannelsKey;
        var curVbr = SelectedAudioVbrKey;
        var curLufs = SelectedLoudnessTargetKey;

        AudioSampleRateOptions.Clear();
        AudioSampleRateOptions.Add(new("0", loc["Audio_SampleRateOriginal"]));
        AudioSampleRateOptions.Add(new("44100", "44.1 kHz"));
        AudioSampleRateOptions.Add(new("48000", "48 kHz"));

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

        SelectedAudioSampleRateKey = string.IsNullOrWhiteSpace(curSr) ? "0" : curSr;
        SelectedAudioChannelsKey = string.IsNullOrWhiteSpace(curCh) ? "0" : curCh;
        SelectedAudioVbrKey = string.IsNullOrWhiteSpace(curVbr) ? "off" : curVbr;
        SelectedLoudnessTargetKey = string.IsNullOrWhiteSpace(curLufs) ? "-14" : curLufs;
    }

    private void SyncFolderShortcuts(AppSettings s)
    {
        RecentOutputDirectories.Clear();
        foreach (var d in s.RecentOutputDirectories ?? [])
            RecentOutputDirectories.Add(d);

        FavoriteOutputDirectories.Clear();
        foreach (var d in s.FavoriteOutputDirectories ?? [])
            FavoriteOutputDirectories.Add(d);

        OnPropertyChanged(nameof(IsCurrentCustomFolderFavorite));
    }

    private void NotifyQueueMetricsChanged()
    {
        HasItems = Items.Count > 0;
        if (!HasItems)
        {
            SelectedItem = null;
            IsTrimPreviewOpen = false;
        }
        else if (SelectedItem is null || !Items.Contains(SelectedItem))
        {
            SelectedItem = Items[0];
        }

        OnPropertyChanged(nameof(ShowTrimToggle));
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(CanStartConvert));
        OnPropertyChanged(nameof(ConvertButtonText));
    }

    partial void OnIsConvertingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartConvert));
        OnPropertyChanged(nameof(CanCaptureFrame));
        ConversionProgressChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsCapturingFrameChanged(bool value) => OnPropertyChanged(nameof(CanCaptureFrame));

    partial void OnCustomOutputDirectoryChanged(string value) => OnPropertyChanged(nameof(IsCurrentCustomFolderFavorite));

    partial void OnLastConcatOutputPathChanged(string? value) => OnPropertyChanged(nameof(HasConcatOutput));

    partial void OnSelectedItemChanged(ConverterItemViewModel? value)
    {
        PreviewPositionSeconds = 0;
        PreviewDurationSeconds = value?.DurationSeconds ?? 0;
        IsPreviewPlaying = false;
        OnPropertyChanged(nameof(HasPreviewItem));
        OnPropertyChanged(nameof(ShowWaveform));
        OnPropertyChanged(nameof(PreviewItemHasVideo));
        OnPropertyChanged(nameof(CanCaptureFrame));
        OnPropertyChanged(nameof(PreviewPositionText));
        OnPropertyChanged(nameof(PreviewDurationText));
        UpdateAudioLosslessWarning();

        if (IsTrimPreviewOpen)
        {
            PreviewSourceChanged?.Invoke(this, value?.InputFilePath);
            _ = LoadWaveformForSelectedItemAsync();
        }
        else
        {
            CancelAndClearWaveform();
        }
    }

    partial void OnIsTrimPreviewOpenChanged(bool value)
    {
        if (value && SelectedItem is null && Items.Count > 0)
        {
            SelectedItem = Items[0];
        }

        PreviewSourceChanged?.Invoke(this, value ? SelectedItem?.InputFilePath : null);
        if (value)
            _ = LoadWaveformForSelectedItemAsync();
        else
            CancelAndClearWaveform();
    }

    private void CancelAndClearWaveform()
    {
        try { _waveformCts?.Cancel(); } catch { }
        try { _waveformCts?.Dispose(); } catch { }
        _waveformCts = null;
        IsLoadingWaveform = false;
        WaveformPeaks = null;
    }

    private async Task LoadWaveformForSelectedItemAsync()
    {
        CancelAndClearWaveform();
        var item = SelectedItem;
        if (!IsTrimPreviewOpen || item is null || item.IsImage || !File.Exists(item.InputFilePath))
            return;

        if (item.ProbeResult is not null && !item.ProbeResult.HasAudio)
            return;

        var cts = new CancellationTokenSource();
        _waveformCts = cts;
        IsLoadingWaveform = true;

        try
        {
            var data = await _waveformService.GenerateWaveformAsync(
                item.InputFilePath,
                targetPeaks: 240,
                knownDurationSeconds: item.DurationSeconds > 0 ? item.DurationSeconds : null,
                cancellationToken: cts.Token);

            if (!ReferenceEquals(_waveformCts, cts) || cts.IsCancellationRequested)
                return;

            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_waveformCts, cts))
                    return;
                WaveformPeaks = data?.Peaks;
                if (data is { DurationSeconds: > 0 } && PreviewDurationSeconds <= 0)
                    PreviewDurationSeconds = data.DurationSeconds;
            });
        }
        catch (OperationCanceledException)
        {
            // Expected on fast file switch or close
        }
        finally
        {
            if (ReferenceEquals(_waveformCts, cts))
            {
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (ReferenceEquals(_waveformCts, cts))
                        IsLoadingWaveform = false;
                });
            }
        }
    }

    partial void OnPreviewPositionSecondsChanged(double value) => OnPropertyChanged(nameof(PreviewPositionText));
    partial void OnPreviewDurationSecondsChanged(double value) => OnPropertyChanged(nameof(PreviewDurationText));

    partial void OnTrimStartTextChanged(string value)
    {
        ValidateTrimInputs();
        ResetCompletedItemsForReconversion();
    }

    partial void OnTrimEndTextChanged(string value)
    {
        ValidateTrimInputs();
        ResetCompletedItemsForReconversion();
    }

    partial void OnSelectedPresetChanged(LocalConversionPreset value)
    {
        OnPropertyChanged(nameof(IsCustomSizeSelected));
        OnPropertyChanged(nameof(IsExtractAudioSelected));
        OnPropertyChanged(nameof(IsNormalizeLufsSelected));
        OnPropertyChanged(nameof(ShowExtractAudioFormatControls));
        OnPropertyChanged(nameof(ShowExtractAudioVbr));
        OnPropertyChanged(nameof(ShowExtractAudioBitrate));
        OnPropertyChanged(nameof(IsAnimatedSelected));
        OnPropertyChanged(nameof(IsResizeSelected));
        OnPropertyChanged(nameof(IsConcatSelected));
        OnPropertyChanged(nameof(ShowTrimToggle));
        OnPropertyChanged(nameof(CanStartConvert));
        OnPropertyChanged(nameof(ConvertButtonText));

        if (value == LocalConversionPreset.LosslessTrim && HasItems)
            IsTrimPreviewOpen = true;
        else if (value == LocalConversionPreset.ConcatenateClips)
            IsTrimPreviewOpen = false;

        LastConcatOutputPath = null;
        LastConcatSummaryText = string.Empty;
        LastConcatErrorMessage = null;
        UpdateAudioLosslessWarning();
        ResetCompletedItemsForReconversion();
    }

    partial void OnSelectedAudioFormatChanged(AudioFormat value)
    {
        OnPropertyChanged(nameof(ShowExtractAudioVbr));
        OnPropertyChanged(nameof(ShowExtractAudioBitrate));
        UpdateAudioLosslessWarning();
        ResetCompletedItemsForReconversion();
    }

    partial void OnPreserveOriginalAudioQualityChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowExtractAudioFormatControls));
        OnPropertyChanged(nameof(ShowExtractAudioVbr));
        OnPropertyChanged(nameof(ShowExtractAudioBitrate));
        UpdateAudioLosslessWarning();
        ResetCompletedItemsForReconversion();
    }

    partial void OnSelectedAudioSampleRateKeyChanged(string value) => ResetCompletedItemsForReconversion();
    partial void OnSelectedAudioChannelsKeyChanged(string value) => ResetCompletedItemsForReconversion();
    partial void OnSelectedAudioVbrKeyChanged(string value)
    {
        OnPropertyChanged(nameof(ShowExtractAudioBitrate));
        ResetCompletedItemsForReconversion();
    }
    partial void OnSelectedLoudnessTargetKeyChanged(string value) => ResetCompletedItemsForReconversion();

    private void UpdateAudioLosslessWarning()
    {
        if (!IsExtractAudioSelected || PreserveOriginalAudioQuality || !FormatSelectionEngine.IsLosslessAudioFormat(SelectedAudioFormat))
        {
            ShowAudioLosslessFromLossyWarning = false;
            AudioLosslessFromLossyWarningText = string.Empty;
            return;
        }

        var probe = SelectedItem?.ProbeResult ?? Items.FirstOrDefault(i => i.ProbeResult is not null)?.ProbeResult;
        if (probe is not null && FormatSelectionEngine.IsLossyAudioCodec(probe.AudioCodec))
        {
            var srcLabel = FormatSelectionEngine.NormalizeAudioCodecDisplay(probe.AudioCodec);
            ShowAudioLosslessFromLossyWarning = true;
            AudioLosslessFromLossyWarningText = LocalizationService.Instance.Format(
                "Audio_LosslessFromLossyWarning",
                srcLabel,
                SelectedAudioFormat.ToString().ToUpperInvariant());
        }
        else
        {
            ShowAudioLosslessFromLossyWarning = false;
            AudioLosslessFromLossyWarningText = string.Empty;
        }
    }
    partial void OnSelectedAudioBitrateChanged(AudioBitrate value) => ResetCompletedItemsForReconversion();
    partial void OnSelectedResizeHeightChanged(int value) => ResetCompletedItemsForReconversion();
    partial void OnCustomTargetMbTextChanged(string value) => ResetCompletedItemsForReconversion();

    partial void OnAnimatedFpsTextChanged(string value)
    {
        if (int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            AnimatedFps = Math.Clamp(parsed, 5, 30);
    }

    partial void OnAnimatedMaxWidthTextChanged(string value)
    {
        if (int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            AnimatedMaxWidth = Math.Clamp(parsed, 160, 1280);
    }

    private void ResetCompletedItemsForReconversion()
    {
        if (IsConverting) return;
        var changed = false;
        foreach (var item in Items)
        {
            if (item.IsCompleted)
            {
                item.IsCompleted = false;
                item.ProgressPercent = 0;
                item.StatusText = LocalizationService.Instance["Converter_Ready"];
                changed = true;
            }
        }
        if (changed)
            NotifyQueueMetricsChanged();
    }

    partial void OnSelectedConverterCategoryChanged(MediaCategory value)
    {
        OnPropertyChanged(nameof(IsVideoCategory));
        OnPropertyChanged(nameof(IsAudioCategory));
        OnPropertyChanged(nameof(IsImageCategory));
        OnPropertyChanged(nameof(IsVideoOrAudioCategory));
        OnPropertyChanged(nameof(Presets));
        OnPropertyChanged(nameof(IsCustomSizeSelected));
        OnPropertyChanged(nameof(IsExtractAudioSelected));
        OnPropertyChanged(nameof(IsNormalizeLufsSelected));
        OnPropertyChanged(nameof(ShowExtractAudioFormatControls));
        OnPropertyChanged(nameof(ShowExtractAudioVbr));
        OnPropertyChanged(nameof(ShowExtractAudioBitrate));
        OnPropertyChanged(nameof(IsAnimatedSelected));
        OnPropertyChanged(nameof(IsResizeSelected));
        OnPropertyChanged(nameof(IsConcatSelected));
        OnPropertyChanged(nameof(ShowTrimToggle));
        OnPropertyChanged(nameof(HasPreviewItem));
        OnPropertyChanged(nameof(ShowWaveform));
        OnPropertyChanged(nameof(PreviewItemHasVideo));
        OnPropertyChanged(nameof(CanCaptureFrame));
        OnPropertyChanged(nameof(CanStartConvert));
        OnPropertyChanged(nameof(ConvertButtonText));
        UpdateAudioLosslessWarning();

        if (value == MediaCategory.Image)
        {
            IsTrimPreviewOpen = false;
        }
        else if (value == MediaCategory.Audio && !AudioPresets.Contains(SelectedPreset))
        {
            SelectedPreset = LocalConversionPreset.ExtractAudio;
        }

        ResetCompletedItemsForReconversion();
    }

    partial void OnSelectedImageOperationChanged(ImageConversionOperation value)
    {
        OnPropertyChanged(nameof(IsImageConvertOp));
        OnPropertyChanged(nameof(IsImageCompressOp));
        OnPropertyChanged(nameof(IsImageResizeOp));
        OnPropertyChanged(nameof(ShowImageResizeWidth));
        OnPropertyChanged(nameof(ShowImageResizeHeight));
        OnPropertyChanged(nameof(ShowImageResizePercent));
        ResetCompletedItemsForReconversion();
    }

    partial void OnSelectedImageResizeModeChanged(ImageResizeMode value)
    {
        OnPropertyChanged(nameof(ShowImageResizeWidth));
        OnPropertyChanged(nameof(ShowImageResizeHeight));
        OnPropertyChanged(nameof(ShowImageResizePercent));
        ResetCompletedItemsForReconversion();
    }

    partial void OnSelectedImageConvertFormatChanged(ImageFormat value) => ResetCompletedItemsForReconversion();
    partial void OnSelectedImageCompressFormatChanged(ImageFormat value) => ResetCompletedItemsForReconversion();
    partial void OnSelectedImageResizeFormatChanged(ImageFormat value) => ResetCompletedItemsForReconversion();
    partial void OnImageQualityChanged(int value) => ResetCompletedItemsForReconversion();
    partial void OnImageCompressQualityChanged(int value) => ResetCompletedItemsForReconversion();
    partial void OnUseImageTargetSizeKbChanged(bool value) => ResetCompletedItemsForReconversion();
    partial void OnImageTargetSizeKbTextChanged(string value) => ResetCompletedItemsForReconversion();
    partial void OnStripImageMetadataChanged(bool value) => ResetCompletedItemsForReconversion();
    partial void OnImageResizeWidthTextChanged(string value) => ResetCompletedItemsForReconversion();
    partial void OnImageResizeHeightTextChanged(string value) => ResetCompletedItemsForReconversion();
    partial void OnImageResizePercentTextChanged(string value) => ResetCompletedItemsForReconversion();
    partial void OnImageResizeDoNotUpscaleChanged(bool value) => ResetCompletedItemsForReconversion();

    [RelayCommand]
    private void SelectConverterCategory(string categoryName)
    {
        if (Enum.TryParse<MediaCategory>(categoryName, ignoreCase: true, out var cat) && cat != MediaCategory.Auto)
            SelectedConverterCategory = cat;
    }

    [RelayCommand]
    private void SelectImageOperation(string operationName)
    {
        if (Enum.TryParse<ImageConversionOperation>(operationName, ignoreCase: true, out var op))
            SelectedImageOperation = op;
    }

    public void OpenImageOperation(ImageConversionOperation operation)
    {
        SelectedConverterCategory = MediaCategory.Image;
        SelectedImageOperation = operation;
    }

    [RelayCommand]
    private void SelectPreset(string presetName)
    {
        if (Enum.TryParse<LocalConversionPreset>(presetName, out var p))
            SelectedPreset = p;
    }

    [RelayCommand]
    private void ToggleTrimPreview()
    {
        if (!HasItems) return;
        IsTrimPreviewOpen = !IsTrimPreviewOpen;
    }

    [RelayCommand]
    private void OpenItemPreview(ConverterItemViewModel? item)
    {
        if (item is null) return;
        SelectedItem = item;
        IsTrimPreviewOpen = true;
        PreviewSourceChanged?.Invoke(this, item.InputFilePath);
    }

    [RelayCommand]
    private void MarkTrimIn()
    {
        TrimStartText = ByteFormatter.FormatTimestamp(PreviewPositionSeconds, alwaysIncludeHours: PreviewDurationSeconds >= 3600);
    }

    [RelayCommand]
    private void MarkTrimOut()
    {
        TrimEndText = ByteFormatter.FormatTimestamp(PreviewPositionSeconds, alwaysIncludeHours: PreviewDurationSeconds >= 3600);
    }

    [RelayCommand]
    private void ClearTrim()
    {
        TrimStartText = string.Empty;
        TrimEndText = string.Empty;
        TrimValidationError = string.Empty;
        TrimRangeBadgeText = string.Empty;
    }

    [RelayCommand]
    private async Task CaptureFrameAsync(string? formatName)
    {
        if (!CanCaptureFrame || SelectedItem is null)
            return;

        IsCapturingFrame = true;
        try
        {
            var fmt = Enum.TryParse<ThumbnailImageFormat>(formatName, ignoreCase: true, out var parsed)
                ? parsed
                : ThumbnailImageFormat.Png;

            var settings = _settingsService.Current;
            var outDir = SaveInSourceFolder ? null : CustomOutputDirectory;
            var result = await _converterService.CaptureFrameAsync(
                SelectedItem.InputFilePath,
                PreviewPositionSeconds,
                fmt,
                outDir,
                settings.DuplicatePolicy);

            var loc = LocalizationService.Instance;
            if (result.Success && !string.IsNullOrWhiteSpace(result.OutputFilePath))
            {
                await RecordConversionHistoryAsync(result.OutputFilePath, MediaKind.Image, "Frame Capture", result.OutputSizeBytes);
                TransientNoticeRequested?.Invoke(this, (loc.Format("Converter_FrameSaved", Path.GetFileName(result.OutputFilePath)), false));
            }
            else
            {
                var err = string.IsNullOrWhiteSpace(result.ErrorResourceKey)
                    ? loc["Error_ConversionFailure"]
                    : loc[result.ErrorResourceKey];
                TransientNoticeRequested?.Invoke(this, (err, true));
            }
        }
        finally
        {
            IsCapturingFrame = false;
        }
    }

    [RelayCommand]
    private async Task BrowseFilesAsync()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["Converter_AddFiles"], SelectedConverterCategory);
        if (files.Length > 0)
            await AddFilesAsync(files);
    }

    [RelayCommand]
    private void BrowseOutputDirectory()
    {
        var picked = _shell.PickFolder(CustomOutputDirectory, LocalizationService.Instance["Settings_OutputDir"]);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            SelectCustomOutputDirectory(picked);
        }
    }

    [RelayCommand]
    private void SelectCustomOutputDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        CustomOutputDirectory = path;
        SaveInSourceFolder = false;
        var s = _settingsService.Current;
        SettingsService.RecordRecentOutputDirectory(s, path);
        SyncFolderShortcuts(s);
        _ = _settingsService.SaveSilentAsync(s);
    }

    [RelayCommand]
    private void ToggleCurrentCustomFolderFavorite()
    {
        if (string.IsNullOrWhiteSpace(CustomOutputDirectory))
            return;

        var s = _settingsService.Current;
        SettingsService.ToggleFavoriteOutputDirectory(s, CustomOutputDirectory);
        SyncFolderShortcuts(s);
        _ = _settingsService.SaveSilentAsync(s);
    }

    public async Task AddFilesAsync(IEnumerable<string> paths)
    {
        var expanded = LocalMediaConverterService.ExpandSupportedMediaPaths(paths);
        if (expanded.Count == 0)
            return;

        // Auto-detect Converter category from dropped/added files when queue was empty or batch is homogeneous
        var imgCount = expanded.Count(LocalMediaConverterService.IsSupportedImageFile);
        var audioCount = expanded.Count(LocalMediaConverterService.IsSupportedAudioFile);
        var videoCount = expanded.Count(LocalMediaConverterService.IsSupportedVideoFile);

        if (Items.Count == 0 || (imgCount == expanded.Count && !IsImageCategory))
        {
            if (imgCount >= videoCount && imgCount >= audioCount && imgCount > 0)
                SelectedConverterCategory = MediaCategory.Image;
            else if (audioCount > videoCount && audioCount > 0)
                SelectedConverterCategory = MediaCategory.Audio;
            else if (videoCount > 0)
                SelectedConverterCategory = MediaCategory.Video;
        }

        var added = new List<ConverterItemViewModel>();
        foreach (var full in expanded)
        {
            if (Items.Any(i => string.Equals(i.InputFilePath, full, StringComparison.OrdinalIgnoreCase)))
                continue;

            var item = new ConverterItemViewModel(full);
            Items.Add(item);
            added.Add(item);
        }

        NotifyQueueMetricsChanged();

        foreach (var item in added)
        {
            var probe = item.IsImage
                ? await _imageService.ProbeImageAsync(item.InputFilePath)
                : await _converterService.ProbeAsync(item.InputFilePath);
            if (probe is not null)
            {
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    item.ApplyProbe(probe);
                    if (ReferenceEquals(SelectedItem, item))
                    {
                        PreviewDurationSeconds = item.DurationSeconds;
                        OnPropertyChanged(nameof(HasPreviewItem));
                        OnPropertyChanged(nameof(ShowWaveform));
                        OnPropertyChanged(nameof(PreviewItemHasVideo));
                        OnPropertyChanged(nameof(CanCaptureFrame));
                        UpdateAudioLosslessWarning();
                        if (IsTrimPreviewOpen && WaveformPeaks is null && !IsLoadingWaveform)
                            _ = LoadWaveformForSelectedItemAsync();
                    }
                });
            }
        }
    }

    [RelayCommand]
    private void MoveItemUp(ConverterItemViewModel? item)
    {
        if (item is null || IsConverting) return;
        var idx = Items.IndexOf(item);
        if (idx > 0)
            Items.Move(idx, idx - 1);
    }

    [RelayCommand]
    private void MoveItemDown(ConverterItemViewModel? item)
    {
        if (item is null || IsConverting) return;
        var idx = Items.IndexOf(item);
        if (idx >= 0 && idx < Items.Count - 1)
            Items.Move(idx, idx + 1);
    }

    [RelayCommand]
    private void RemoveItem(ConverterItemViewModel? item)
    {
        if (item is null || IsConverting) return;
        if (ReferenceEquals(SelectedItem, item))
            ReleasePreviewMediaRequested?.Invoke(this, EventArgs.Empty);
        Items.Remove(item);
    }

    [RelayCommand]
    private void ClearList()
    {
        if (IsConverting) return;
        ReleasePreviewMediaRequested?.Invoke(this, EventArgs.Empty);
        Items.Clear();
        LastConcatOutputPath = null;
        LastConcatSummaryText = string.Empty;
        LastConcatErrorMessage = null;
    }

    [RelayCommand]
    private Task ConvertAllAsync()
    {
        if (IsConverting)
            return Task.CompletedTask;

        if (IsImageCategory)
        {
            var pendingImages = Items.Where(i => !i.IsCompleted).ToList();
            if (pendingImages.Count == 0)
                return Task.CompletedTask;

            ReleasePreviewMediaRequested?.Invoke(this, EventArgs.Empty);
            _activeBatchTask = RunBatchImageProcessingAsync(pendingImages);
            return _activeBatchTask;
        }

        if (IsConcatSelected)
        {
            if (Items.Count < 2)
                return Task.CompletedTask;

            ReleasePreviewMediaRequested?.Invoke(this, EventArgs.Empty);
            _activeBatchTask = RunConcatenationAsync(Items.ToList());
            return _activeBatchTask;
        }

        var (trimStart, trimEnd, trimValid) = ParseTrimRange();
        if (!trimValid)
        {
            IsTrimPreviewOpen = true;
            ValidateTrimInputs();
            return Task.CompletedTask;
        }

        var pending = Items.Where(i => !i.IsCompleted).ToList();
        if (pending.Count == 0)
            return Task.CompletedTask;

        ReleasePreviewMediaRequested?.Invoke(this, EventArgs.Empty);
        _activeBatchTask = RunBatchConversionAsync(pending, trimStart, trimEnd);
        return _activeBatchTask;
    }

    private async Task RunConcatenationAsync(List<ConverterItemViewModel> clips)
    {
        IsConverting = true;
        ActiveProcessingCount = clips.Count;
        OverallProgressPercent = 0;
        IsOverallIndeterminate = true;
        LastConcatOutputPath = null;
        LastConcatSummaryText = string.Empty;
        LastConcatErrorMessage = null;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var loc = LocalizationService.Instance;
        var settings = _settingsService.Current;

        BatchStatusText = loc.Format("Converter_JoiningStatus", clips.Count);
        foreach (var item in clips)
        {
            item.IsProcessing = true;
            item.IsIndeterminate = true;
            item.HasFailed = false;
            item.ErrorMessage = null;
            item.StatusText = loc["Converter_Processing"];
        }
        ConversionProgressChanged?.Invoke(this, EventArgs.Empty);

        try
        {
            var req = new LocalConcatenationRequest
            {
                InputFilePaths = clips.Select(c => c.InputFilePath).ToList(),
                OutputDirectory = SaveInSourceFolder ? null : CustomOutputDirectory,
                HardwareAcceleration = settings.HardwareAcceleration,
                ConversionPreset = settings.ConversionPreset,
                DuplicatePolicy = settings.DuplicatePolicy
            };

            var progress = new Progress<(double Percent, string Status)>(p =>
            {
                if (p.Percent < 0)
                {
                    IsOverallIndeterminate = true;
                }
                else
                {
                    IsOverallIndeterminate = false;
                    OverallProgressPercent = Math.Clamp(p.Percent, 1, 99);
                }

                var stText = p.Status is "Status_Analyzing" or "Status_Converting" or "Converter_Done"
                    ? loc[p.Status]
                    : p.Status;
                foreach (var c in clips)
                {
                    c.IsIndeterminate = p.Percent < 0;
                    if (p.Percent >= 0) c.ProgressPercent = p.Percent;
                    c.StatusText = stText;
                }
                ConversionProgressChanged?.Invoke(this, EventArgs.Empty);
            });

            var result = await _converterService.ConcatenateAsync(req, progress, ct);
            foreach (var c in clips)
            {
                c.IsProcessing = false;
                c.IsIndeterminate = false;
            }

            if (result.Success && !string.IsNullOrWhiteSpace(result.OutputFilePath))
            {
                LastConcatOutputPath = result.OutputFilePath;
                LastConcatSummaryText = $"{Path.GetFileName(result.OutputFilePath)} · {ByteFormatter.FormatBytes(result.OutputSizeBytes)}";
                foreach (var c in clips)
                {
                    c.IsCompleted = true;
                    c.ProgressPercent = 100;
                    c.OutputFilePath = result.OutputFilePath;
                    c.StatusText = loc["Converter_Done"];
                }
                await RecordConversionHistoryAsync(result.OutputFilePath, MediaKind.Video, "Concat", result.OutputSizeBytes);
                _notifications.ShowConversionCompleted(1, result.OutputFilePath);
            }
            else
            {
                var errMsg = string.IsNullOrWhiteSpace(result.ErrorResourceKey)
                    ? loc["Error_ConversionFailure"]
                    : loc[result.ErrorResourceKey];
                LastConcatErrorMessage = errMsg;
                foreach (var c in clips)
                {
                    c.HasFailed = true;
                    c.StatusText = loc["Status_Failed"];
                }
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var c in clips)
            {
                c.IsProcessing = false;
                c.IsIndeterminate = false;
                c.StatusText = loc["Status_Cancelled"];
            }
        }
        catch (Exception ex)
        {
            var classified = ErrorClassifier.Classify(ex.Message, ex);
            LastConcatErrorMessage = classified.Kind != DownloadErrorKind.Unknown
                ? loc[classified.ResourceKey]
                : loc["Error_ConversionFailure"];
            foreach (var c in clips)
            {
                c.IsProcessing = false;
                c.IsIndeterminate = false;
                c.HasFailed = true;
                c.StatusText = loc["Status_Failed"];
            }
        }
        finally
        {
            IsConverting = false;
            ActiveProcessingCount = 0;
            OverallProgressPercent = 0;
            IsOverallIndeterminate = false;
            BatchStatusText = string.Empty;
            NotifyQueueMetricsChanged();
            ConversionProgressChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task RunBatchConversionAsync(List<ConverterItemViewModel> pending, double? trimStart, double? trimEnd)
    {
        IsConverting = true;
        ActiveProcessingCount = pending.Count;
        OverallProgressPercent = 0;
        IsOverallIndeterminate = true;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var loc = LocalizationService.Instance;
        var settings = _settingsService.Current;

        if (!double.TryParse(CustomTargetMbText.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var customMb) || customMb <= 0)
            customMb = 10.0;
        var effectiveFps = int.TryParse(AnimatedFpsText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedFps) && parsedFps > 0
            ? Math.Clamp(parsedFps, 5, 30)
            : Math.Clamp(AnimatedFps, 5, 30);
        var effectiveWidth = int.TryParse(AnimatedMaxWidthText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedW) && parsedW > 0
            ? Math.Clamp(parsedW, 160, 1280)
            : Math.Clamp(AnimatedMaxWidth, 160, 1280);
        AnimatedFps = effectiveFps;
        AnimatedMaxWidth = effectiveWidth;
        AnimatedFpsText = effectiveFps.ToString(CultureInfo.InvariantCulture);
        AnimatedMaxWidthText = effectiveWidth.ToString(CultureInfo.InvariantCulture);

        int completedCount = 0;
        string? firstOutputPath = null;
        int total = pending.Count;

        try
        {
            for (var index = 0; index < pending.Count; index++)
            {
                if (ct.IsCancellationRequested)
                    break;

                var item = pending[index];
                ActiveProcessingCount = total - index;
                BatchStatusText = loc.Format("Converter_BatchProgress", index + 1, total);

                item.IsProcessing = true;
                item.IsCompleted = false;
                item.HasFailed = false;
                item.ErrorMessage = null;
                item.OutputSummaryText = string.Empty;
                item.IsIndeterminate = true;
                item.ProgressPercent = 0;
                item.StatusText = loc["Converter_Processing"];
                IsOverallIndeterminate = true;
                ConversionProgressChanged?.Invoke(this, EventArgs.Empty);

                var parsedSampleRate = int.TryParse(SelectedAudioSampleRateKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sr) ? sr : 0;
                var parsedChannels = int.TryParse(SelectedAudioChannelsKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ch) ? ch : 0;
                int? parsedVbr = SelectedAudioVbrKey != "off" && int.TryParse(SelectedAudioVbrKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var vbr)
                    ? Math.Clamp(vbr, 0, 9)
                    : null;
                var parsedLufs = double.TryParse(SelectedLoudnessTargetKey, NumberStyles.Float, CultureInfo.InvariantCulture, out var lufs)
                    ? LocalMediaConverterService.NormalizeLoudnessTargetLufs(lufs)
                    : -14.0;

                var request = new LocalConversionRequest
                {
                    InputFilePath = item.InputFilePath,
                    OutputDirectory = SaveInSourceFolder ? null : CustomOutputDirectory,
                    Preset = SelectedPreset,
                    CustomTargetSizeMb = customMb,
                    AudioFormat = SelectedAudioFormat,
                    AudioBitrate = SelectedAudioBitrate,
                    PreserveOriginalAudioQuality = PreserveOriginalAudioQuality,
                    AudioSampleRate = parsedSampleRate,
                    AudioChannels = parsedChannels,
                    AudioVbrQuality = parsedVbr,
                    LoudnessTargetLufs = parsedLufs,
                    TargetResizeHeight = SelectedResizeHeight,
                    TrimStartSeconds = trimStart,
                    TrimEndSeconds = trimEnd,
                    AnimatedFps = Math.Clamp(AnimatedFps, 5, 30),
                    AnimatedMaxWidth = Math.Clamp(AnimatedMaxWidth, 160, 1280),
                    HardwareAcceleration = settings.HardwareAcceleration,
                    ConversionPreset = settings.ConversionPreset,
                    DuplicatePolicy = settings.DuplicatePolicy
                };

                var itemIndex = index;
                var progress = new Progress<(double Percent, string Status)>(p =>
                {
                    if (p.Percent < 0)
                    {
                        item.IsIndeterminate = true;
                        IsOverallIndeterminate = true;
                    }
                    else
                    {
                        item.IsIndeterminate = false;
                        item.ProgressPercent = p.Percent;
                        IsOverallIndeterminate = false;
                        OverallProgressPercent = Math.Clamp(((itemIndex + p.Percent / 100.0) / total) * 100.0, 1, 99);
                    }

                    item.StatusText = p.Status is "Status_Analyzing" or "Status_Converting" or "Converter_Done"
                        ? loc[p.Status]
                        : p.Status;
                    ConversionProgressChanged?.Invoke(this, EventArgs.Empty);
                });

                try
                {
                    var result = await _converterService.ConvertAsync(request, progress, ct);
                    item.IsProcessing = false;
                    item.IsIndeterminate = false;
                    if (result.Success && !string.IsNullOrWhiteSpace(result.OutputFilePath))
                    {
                        item.IsCompleted = true;
                        item.ProgressPercent = 100;
                        item.OutputFilePath = result.OutputFilePath;
                        item.StatusText = loc["Converter_Done"];
                        completedCount++;
                        firstOutputPath ??= result.OutputFilePath;

                        var deltaText = string.Empty;
                        if (result.InputSizeBytes > 0 && result.OutputSizeBytes > 0)
                        {
                            var pctDiff = (result.OutputSizeBytes - result.InputSizeBytes) * 100.0 / result.InputSizeBytes;
                            deltaText = pctDiff < 0 ? $" ({pctDiff:F0}%)" : string.Empty;
                        }
                        item.OutputSummaryText = $"{Path.GetFileName(result.OutputFilePath)} · {ByteFormatter.FormatBytes(result.OutputSizeBytes)}{deltaText}";
                        var convertedKind = SelectedPreset switch
                        {
                            LocalConversionPreset.ExtractAudio or LocalConversionPreset.NormalizeAudioLufs when IsAudioCategory || !item.HasVideo => MediaKind.Audio,
                            LocalConversionPreset.ExtractAudio => MediaKind.Audio,
                            LocalConversionPreset.ConvertToGif => MediaKind.Gif,
                            LocalConversionPreset.ConvertToWebP => MediaKind.Image,
                            _ => MediaKind.Video
                        };
                        var resolutionLbl = item.ProbeResult is { Width: > 0, Height: > 0 }
                            ? $"{item.ProbeResult.Width}×{item.ProbeResult.Height}"
                            : SelectedPreset.ToString();
                        await RecordConversionHistoryAsync(result.OutputFilePath, convertedKind, resolutionLbl, result.OutputSizeBytes);
                    }
                    else
                    {
                        item.HasFailed = true;
                        item.StatusText = loc["Status_Failed"];
                        item.ErrorMessage = string.IsNullOrWhiteSpace(result.ErrorResourceKey)
                            ? loc["Error_ConversionFailure"]
                            : loc[result.ErrorResourceKey];
                    }
                    NotifyQueueMetricsChanged();
                }
                catch (OperationCanceledException)
                {
                    item.IsProcessing = false;
                    item.IsIndeterminate = false;
                    item.StatusText = loc["Status_Cancelled"];
                    break;
                }
                catch (Exception ex)
                {
                    item.IsProcessing = false;
                    item.IsIndeterminate = false;
                    item.HasFailed = true;
                    item.StatusText = loc["Status_Failed"];
                    var classified = ErrorClassifier.Classify(ex.Message, ex);
                    item.ErrorMessage = classified.Kind != DownloadErrorKind.Unknown
                        ? loc[classified.ResourceKey]
                        : loc["Error_ConversionFailure"];
                    NotifyQueueMetricsChanged();
                }
            }

            if (!ct.IsCancellationRequested && completedCount > 0)
            {
                _notifications.ShowConversionCompleted(completedCount, firstOutputPath);
            }
        }
        finally
        {
            IsConverting = false;
            ActiveProcessingCount = 0;
            OverallProgressPercent = 0;
            IsOverallIndeterminate = false;
            BatchStatusText = string.Empty;
            NotifyQueueMetricsChanged();
            ConversionProgressChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task RunBatchImageProcessingAsync(List<ConverterItemViewModel> pending)
    {
        IsConverting = true;
        ActiveProcessingCount = pending.Count;
        OverallProgressPercent = 0;
        IsOverallIndeterminate = false;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var loc = LocalizationService.Instance;
        var settings = _settingsService.Current;

        int completedCount = 0;
        string? firstOutputPath = null;
        int total = pending.Count;

        int.TryParse(ImageResizeWidthText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedW);
        int.TryParse(ImageResizeHeightText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedH);
        double.TryParse((ImageResizePercentText ?? "50").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedPct);
        long.TryParse(ImageTargetSizeKbText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTargetKb);

        try
        {
            for (var index = 0; index < pending.Count; index++)
            {
                if (ct.IsCancellationRequested)
                    break;

                var item = pending[index];
                ActiveProcessingCount = total - index;
                BatchStatusText = loc.Format("Converter_BatchProgress", index + 1, total);

                item.IsProcessing = true;
                item.IsCompleted = false;
                item.HasFailed = false;
                item.ErrorMessage = null;
                item.OutputSummaryText = string.Empty;
                item.IsIndeterminate = false;
                item.ProgressPercent = 10;
                item.StatusText = loc["Converter_Processing"];
                ConversionProgressChanged?.Invoke(this, EventArgs.Empty);

                if (!item.IsImage)
                {
                    item.IsProcessing = false;
                    item.HasFailed = true;
                    item.StatusText = loc["Status_Failed"];
                    item.ErrorMessage = loc["Image_NotAnImageError"];
                    NotifyQueueMetricsChanged();
                    continue;
                }

                var itemIndex = index;
                var progress = new Progress<(double Percent, string Status)>(p =>
                {
                    item.ProgressPercent = Math.Clamp(p.Percent, 0, 100);
                    OverallProgressPercent = Math.Clamp(((itemIndex + item.ProgressPercent / 100.0) / total) * 100.0, 1, 99);
                    item.StatusText = p.Status is "Status_Analyzing" or "Status_Converting" or "Converter_Done"
                        ? loc[p.Status]
                        : p.Status;
                    ConversionProgressChanged?.Invoke(this, EventArgs.Empty);
                });

                var outDir = SaveInSourceFolder ? null : CustomOutputDirectory;

                try
                {
                    LocalConversionResult result = SelectedImageOperation switch
                    {
                        ImageConversionOperation.Compress => await _imageService.CompressImageAsync(new LocalImageCompressRequest
                        {
                            InputFilePath = item.InputFilePath,
                            OutputDirectory = outDir,
                            TargetFormat = SelectedImageCompressFormat,
                            Quality = Math.Clamp(ImageCompressQuality, 1, 100),
                            TargetSizeKb = UseImageTargetSizeKb && parsedTargetKb > 0 ? parsedTargetKb : null,
                            StripMetadata = StripImageMetadata,
                            DuplicatePolicy = settings.DuplicatePolicy
                        }, progress, ct),

                        ImageConversionOperation.Resize => await _imageService.ResizeImageAsync(new LocalImageResizeRequest
                        {
                            InputFilePath = item.InputFilePath,
                            OutputDirectory = outDir,
                            Mode = SelectedImageResizeMode,
                            Width = parsedW > 0 ? parsedW : null,
                            Height = parsedH > 0 ? parsedH : null,
                            Percentage = parsedPct > 0 ? parsedPct : 50,
                            DoNotUpscale = ImageResizeDoNotUpscale,
                            TargetFormat = SelectedImageResizeFormat,
                            Quality = Math.Clamp(ImageQuality, 1, 100),
                            StripMetadata = StripImageMetadata,
                            DuplicatePolicy = settings.DuplicatePolicy
                        }, progress, ct),

                        _ => await _imageService.ConvertImageAsync(new LocalImageConvertRequest
                        {
                            InputFilePath = item.InputFilePath,
                            OutputDirectory = outDir,
                            TargetFormat = SelectedImageConvertFormat,
                            Quality = Math.Clamp(ImageQuality, 1, 100),
                            StripMetadata = StripImageMetadata,
                            DuplicatePolicy = settings.DuplicatePolicy
                        }, progress, ct)
                    };

                    item.IsProcessing = false;
                    if (result.Success && !string.IsNullOrWhiteSpace(result.OutputFilePath))
                    {
                        item.IsCompleted = true;
                        item.ProgressPercent = 100;
                        item.OutputFilePath = result.OutputFilePath;
                        item.StatusText = loc["Converter_Done"];
                        completedCount++;
                        firstOutputPath ??= result.OutputFilePath;

                        var deltaText = string.Empty;
                        if (result.InputSizeBytes > 0 && result.OutputSizeBytes > 0)
                        {
                            var pctDiff = (result.OutputSizeBytes - result.InputSizeBytes) * 100.0 / result.InputSizeBytes;
                            deltaText = pctDiff < 0 ? $" ({pctDiff:F0}%)" : string.Empty;
                        }
                        item.OutputSummaryText = $"{Path.GetFileName(result.OutputFilePath)} · {ByteFormatter.FormatBytes(result.OutputSizeBytes)}{deltaText}";

                        var outExt = Path.GetExtension(result.OutputFilePath).TrimStart('.').ToLowerInvariant();
                        var outProbe = await _imageService.ProbeImageAsync(result.OutputFilePath, ct);
                        var resLabel = outProbe is { Width: > 0, Height: > 0 }
                            ? $"{outProbe.Width}×{outProbe.Height}"
                            : SelectedImageOperation.ToString();
                        var outKind = outExt == "gif" ? MediaKind.Gif : MediaKind.Image;
                        await RecordConversionHistoryAsync(result.OutputFilePath, outKind, resLabel, result.OutputSizeBytes);
                    }
                    else
                    {
                        item.HasFailed = true;
                        item.StatusText = loc["Status_Failed"];
                        item.ErrorMessage = string.IsNullOrWhiteSpace(result.ErrorResourceKey)
                            ? loc["Error_ConversionFailure"]
                            : loc[result.ErrorResourceKey];
                    }
                    NotifyQueueMetricsChanged();
                }
                catch (OperationCanceledException)
                {
                    item.IsProcessing = false;
                    item.StatusText = loc["Status_Cancelled"];
                    break;
                }
                catch (Exception ex)
                {
                    item.IsProcessing = false;
                    item.HasFailed = true;
                    item.StatusText = loc["Status_Failed"];
                    var classified = ErrorClassifier.Classify(ex.Message, ex);
                    item.ErrorMessage = classified.Kind != DownloadErrorKind.Unknown
                        ? loc[classified.ResourceKey]
                        : loc["Error_ConversionFailure"];
                    NotifyQueueMetricsChanged();
                }
            }

            if (!ct.IsCancellationRequested && completedCount > 0)
            {
                _notifications.ShowConversionCompleted(completedCount, firstOutputPath);
            }
        }
        finally
        {
            IsConverting = false;
            ActiveProcessingCount = 0;
            OverallProgressPercent = 0;
            IsOverallIndeterminate = false;
            BatchStatusText = string.Empty;
            NotifyQueueMetricsChanged();
            ConversionProgressChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task RecordConversionHistoryAsync(string outputFilePath, MediaKind mediaKind, string resolutionLabel, long outputBytes)
    {
        try
        {
            var ext = Path.GetExtension(outputFilePath).TrimStart('.').ToUpperInvariant();
            await _historyRepo.AddAsync(new HistoryEntry
            {
                Url = string.Empty,
                Title = Path.GetFileNameWithoutExtension(outputFilePath),
                Author = LocalizationService.Instance["Nav_Converter"],
                PlatformId = "local",
                PlatformName = LocalizationService.Instance["Nav_Converter"],
                ThumbnailPath = mediaKind is MediaKind.Image or MediaKind.Gif ? outputFilePath : null,
                FilePath = outputFilePath,
                FileSizeBytes = outputBytes > 0 ? outputBytes : (File.Exists(outputFilePath) ? new FileInfo(outputFilePath).Length : 0),
                Format = ext,
                Resolution = resolutionLabel,
                DownloadedAtUtc = DateTime.UtcNow,
                MediaKind = mediaKind,
                OperationType = HistoryOperationType.Conversion
            });
            ConversionHistoryRecorded?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // History recording for local conversions is best-effort and must never fail conversion UX
        }
    }

    private (double? StartSec, double? EndSec, bool IsValid) ParseTrimRange()
    {
        var hasStart = !string.IsNullOrWhiteSpace(TrimStartText);
        var hasEnd = !string.IsNullOrWhiteSpace(TrimEndText);
        if (!hasStart && !hasEnd)
            return (null, null, true);

        double? start = null;
        double? end = null;

        if (hasStart)
        {
            if (!ByteFormatter.TryParseTimestamp(TrimStartText, out var s))
                return (null, null, false);
            start = s;
        }

        if (hasEnd)
        {
            if (!ByteFormatter.TryParseTimestamp(TrimEndText, out var e))
                return (null, null, false);
            end = e;
        }

        var effectiveStart = start ?? 0;
        if (end.HasValue && end.Value <= effectiveStart)
            return (start, end, false);

        return (start, end, true);
    }

    private void ValidateTrimInputs()
    {
        var (start, end, isValid) = ParseTrimRange();
        if (!isValid)
        {
            TrimValidationError = LocalizationService.Instance["Preview_ClipInvalid"];
            TrimRangeBadgeText = string.Empty;
            TrimStartSeconds = null;
            TrimEndSeconds = null;
            return;
        }

        TrimValidationError = string.Empty;
        TrimStartSeconds = start;
        TrimEndSeconds = end;
        if (start.HasValue || end.HasValue)
        {
            var from = ByteFormatter.FormatTimestamp(start ?? 0);
            var to = end.HasValue ? ByteFormatter.FormatTimestamp(end.Value) : LocalizationService.Instance["Preview_ClipEndWord"];
            TrimRangeBadgeText = $"{from} – {to}";
        }
        else
        {
            TrimRangeBadgeText = string.Empty;
        }
    }

    [RelayCommand]
    private void CancelConversion()
    {
        try { _cts?.Cancel(); } catch { }
    }

    public void CancelForShutdown()
    {
        CancelAndClearWaveform();
        ReleasePreviewMediaRequested?.Invoke(this, EventArgs.Empty);
        try { _cts?.Cancel(); } catch { }
    }

    public async Task ShutdownAndCleanupAsync()
    {
        ReleasePreviewMediaRequested?.Invoke(this, EventArgs.Empty);
        try { _cts?.Cancel(); } catch { }
        var task = _activeBatchTask;
        if (task is not null && !task.IsCompleted)
        {
            try
            {
                await Task.WhenAny(task, Task.Delay(1500)).ConfigureAwait(false);
            }
            catch
            {
                // Ensure clean exit
            }
        }
    }

    [RelayCommand] private void OpenOutputFile(ConverterItemViewModel? item) => _shell.OpenFile(item?.OutputFilePath);
    [RelayCommand] private void OpenOutputFolder(ConverterItemViewModel? item) => _shell.OpenInExplorer(item?.OutputFilePath ?? item?.InputFilePath);
    [RelayCommand]
    private void CopyOutputFile(ConverterItemViewModel? item)
    {
        var path = item?.CanOpenOutput == true ? item.OutputFilePath : item?.InputFilePath;
        if (string.IsNullOrWhiteSpace(path)) return;
        if (_shell.CopyFileToClipboard(path) > 0)
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Notice_FileCopied"], false));
    }
    [RelayCommand]
    private void InspectItemMedia(ConverterItemViewModel? item)
    {
        if (item is null) return;
        InspectMediaRequested?.Invoke(this, item.InspectTargetPath);
    }

    [RelayCommand] private void OpenConcatOutputFile() => _shell.OpenFile(LastConcatOutputPath);
    [RelayCommand] private void OpenConcatOutputFolder() => _shell.OpenInExplorer(LastConcatOutputPath);
    [RelayCommand]
    private void CopyConcatOutputFile()
    {
        if (HasConcatOutput && _shell.CopyFileToClipboard(LastConcatOutputPath) > 0)
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Notice_FileCopied"], false));
    }

    private static string NormalizeDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try { return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return path.Trim(); }
    }
}
