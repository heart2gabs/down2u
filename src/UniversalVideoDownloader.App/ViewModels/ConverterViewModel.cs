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

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class ConverterItemViewModel : ObservableObject
{
    public string InputFilePath { get; }
    public string FileName { get; }
    public long InputSizeBytes { get; }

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

    public bool CanOpenOutput => IsCompleted && !string.IsNullOrWhiteSpace(OutputFilePath) && File.Exists(OutputFilePath);
    public bool CanDragOut => CanOpenOutput;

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
        var parts = new List<string> { ByteFormatter.FormatBytes(probe.FileSizeBytes) };
        if (probe.DurationSeconds > 0)
            parts.Add(ByteFormatter.FormatDuration(TimeSpan.FromSeconds(probe.DurationSeconds)));
        if (probe.Width is > 0 && probe.Height is > 0)
            parts.Add($"{probe.Width}×{probe.Height}");
        if (!string.IsNullOrWhiteSpace(probe.VideoCodec))
            parts.Add(FormatSelectionEngine.NormalizeCodecDisplay(probe.VideoCodec));
        else if (!string.IsNullOrWhiteSpace(probe.AudioCodec))
            parts.Add(probe.AudioCodec.ToUpperInvariant());

        InputMetadataLine = string.Join(" · ", parts);
    }

    partial void OnIsCompletedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOpenOutput));
        OnPropertyChanged(nameof(CanDragOut));
    }

    partial void OnOutputFilePathChanged(string? value)
    {
        OnPropertyChanged(nameof(CanOpenOutput));
        OnPropertyChanged(nameof(CanDragOut));
    }
}

public sealed partial class ConverterViewModel : ObservableObject
{
    private readonly ILocalMediaConverterService _converterService;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private readonly NotificationService _notifications;
    private CancellationTokenSource? _cts;
    private Task? _activeBatchTask;

    public event EventHandler? ConversionProgressChanged;

    public ObservableCollection<ConverterItemViewModel> Items { get; } = [];

    public IReadOnlyList<LocalConversionPreset> Presets { get; } = Enum.GetValues<LocalConversionPreset>();
    public IReadOnlyList<AudioFormat> AudioFormats { get; } = Enum.GetValues<AudioFormat>();
    public IReadOnlyList<AudioBitrate> AudioBitrates { get; } = Enum.GetValues<AudioBitrate>();

    [ObservableProperty] private LocalConversionPreset _selectedPreset = LocalConversionPreset.CompressDiscord10Mb;
    [ObservableProperty] private string _customTargetMbText = "10";
    [ObservableProperty] private AudioFormat _selectedAudioFormat = AudioFormat.Mp3;
    [ObservableProperty] private AudioBitrate _selectedAudioBitrate = AudioBitrate.Kbps320;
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

    public bool IsCustomSizeSelected => SelectedPreset == LocalConversionPreset.CompressCustomTargetMb;
    public bool IsExtractAudioSelected => SelectedPreset == LocalConversionPreset.ExtractAudio;
    public bool IsAnimatedSelected => SelectedPreset is LocalConversionPreset.ConvertToGif or LocalConversionPreset.ConvertToWebP;
    public int PendingCount => Items.Count(i => !i.IsCompleted);
    public bool CanStartConvert => !IsConverting && PendingCount > 0;
    public string ConvertButtonText => PendingCount > 0
        ? LocalizationService.Instance.Format("Converter_StartAll", PendingCount)
        : LocalizationService.Instance["Converter_AllDone"];

    public ConverterViewModel(
        ILocalMediaConverterService converterService,
        ISettingsService settingsService,
        ShellService shell,
        NotificationService notifications)
    {
        _converterService = converterService;
        _settingsService = settingsService;
        _shell = shell;
        _notifications = notifications;
        CustomOutputDirectory = settingsService.Current.OutputDirectory;

        Items.CollectionChanged += (_, _) => NotifyQueueMetricsChanged();
        LocalizationService.Instance.LanguageChanged += (_, _) => NotifyQueueMetricsChanged();
    }

    private void NotifyQueueMetricsChanged()
    {
        HasItems = Items.Count > 0;
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(CanStartConvert));
        OnPropertyChanged(nameof(ConvertButtonText));
    }

    partial void OnIsConvertingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartConvert));
        ConversionProgressChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedPresetChanged(LocalConversionPreset value)
    {
        OnPropertyChanged(nameof(IsCustomSizeSelected));
        OnPropertyChanged(nameof(IsExtractAudioSelected));
        OnPropertyChanged(nameof(IsAnimatedSelected));
        ResetCompletedItemsForReconversion();
    }

    partial void OnSelectedAudioFormatChanged(AudioFormat value) => ResetCompletedItemsForReconversion();
    partial void OnSelectedAudioBitrateChanged(AudioBitrate value) => ResetCompletedItemsForReconversion();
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

    [RelayCommand]
    private void SelectPreset(string presetName)
    {
        if (Enum.TryParse<LocalConversionPreset>(presetName, out var p))
            SelectedPreset = p;
    }

    [RelayCommand]
    private async Task BrowseFilesAsync()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["Converter_AddFiles"]);
        if (files.Length > 0)
            await AddFilesAsync(files);
    }

    [RelayCommand]
    private void BrowseOutputDirectory()
    {
        var picked = _shell.PickFolder(CustomOutputDirectory, LocalizationService.Instance["Settings_OutputDir"]);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            CustomOutputDirectory = picked;
            SaveInSourceFolder = false;
        }
    }

    public async Task AddFilesAsync(IEnumerable<string> paths)
    {
        var expanded = LocalMediaConverterService.ExpandSupportedMediaPaths(paths);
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
            var probe = await _converterService.ProbeAsync(item.InputFilePath);
            if (probe is not null)
            {
                await Application.Current.Dispatcher.InvokeAsync(() => item.ApplyProbe(probe));
            }
        }
    }

    [RelayCommand]
    private void RemoveItem(ConverterItemViewModel? item)
    {
        if (item is null || IsConverting) return;
        Items.Remove(item);
    }

    [RelayCommand]
    private void ClearList()
    {
        if (IsConverting) return;
        Items.Clear();
    }

    [RelayCommand]
    private Task ConvertAllAsync()
    {
        if (IsConverting)
            return Task.CompletedTask;

        var pending = Items.Where(i => !i.IsCompleted).ToList();
        if (pending.Count == 0)
            return Task.CompletedTask;

        _activeBatchTask = RunBatchConversionAsync(pending);
        return _activeBatchTask;
    }

    private async Task RunBatchConversionAsync(List<ConverterItemViewModel> pending)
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

                var request = new LocalConversionRequest
                {
                    InputFilePath = item.InputFilePath,
                    OutputDirectory = SaveInSourceFolder ? null : CustomOutputDirectory,
                    Preset = SelectedPreset,
                    CustomTargetSizeMb = customMb,
                    AudioFormat = SelectedAudioFormat,
                    AudioBitrate = SelectedAudioBitrate,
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

    [RelayCommand]
    private void CancelConversion()
    {
        try { _cts?.Cancel(); } catch { }
    }

    /// <summary>
    /// Non-blocking cancellation for App.OnExit so UI thread never deadlocks awaiting a UI continuation (P1-14).
    /// </summary>
    public void CancelForShutdown()
    {
        try { _cts?.Cancel(); } catch { }
    }

    public async Task ShutdownAndCleanupAsync()
    {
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
}
