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
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isProcessing;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _hasFailed;
    [ObservableProperty] private string? _outputFilePath;
    [ObservableProperty] private string _outputSummaryText = string.Empty;
    [ObservableProperty] private string? _errorMessage;

    public bool CanOpenOutput => IsCompleted && !string.IsNullOrWhiteSpace(OutputFilePath) && File.Exists(OutputFilePath);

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

    partial void OnIsCompletedChanged(bool value) => OnPropertyChanged(nameof(CanOpenOutput));
    partial void OnOutputFilePathChanged(string? value) => OnPropertyChanged(nameof(CanOpenOutput));
}

public sealed partial class ConverterViewModel : ObservableObject
{
    private readonly ILocalMediaConverterService _converterService;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private CancellationTokenSource? _cts;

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
    [ObservableProperty] private bool _saveInSourceFolder = true;
    [ObservableProperty] private string _customOutputDirectory = string.Empty;
    [ObservableProperty] private bool _isConverting;
    [ObservableProperty] private bool _hasItems;

    public bool IsCustomSizeSelected => SelectedPreset == LocalConversionPreset.CompressCustomTargetMb;
    public bool IsExtractAudioSelected => SelectedPreset == LocalConversionPreset.ExtractAudio;
    public bool IsAnimatedSelected => SelectedPreset is LocalConversionPreset.ConvertToGif or LocalConversionPreset.ConvertToWebP;
    public string ConvertButtonText => LocalizationService.Instance.Format("Converter_StartAll", Items.Count);

    public ConverterViewModel(
        ILocalMediaConverterService converterService,
        ISettingsService settingsService,
        ShellService shell)
    {
        _converterService = converterService;
        _settingsService = settingsService;
        _shell = shell;
        CustomOutputDirectory = settingsService.Current.OutputDirectory;

        Items.CollectionChanged += (_, _) =>
        {
            HasItems = Items.Count > 0;
            OnPropertyChanged(nameof(ConvertButtonText));
        };

        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ConvertButtonText));
        };
    }

    partial void OnSelectedPresetChanged(LocalConversionPreset value)
    {
        OnPropertyChanged(nameof(IsCustomSizeSelected));
        OnPropertyChanged(nameof(IsExtractAudioSelected));
        OnPropertyChanged(nameof(IsAnimatedSelected));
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
        var added = new List<ConverterItemViewModel>();
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw) || !LocalMediaConverterService.IsSupportedMediaFile(raw))
                continue;

            var full = Path.GetFullPath(raw);
            if (Items.Any(i => string.Equals(i.InputFilePath, full, StringComparison.OrdinalIgnoreCase)))
                continue;

            var item = new ConverterItemViewModel(full);
            Items.Add(item);
            added.Add(item);
        }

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
    private async Task ConvertAllAsync()
    {
        if (IsConverting || Items.Count == 0)
            return;

        IsConverting = true;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var loc = LocalizationService.Instance;
        var settings = _settingsService.Current;

        if (!double.TryParse(CustomTargetMbText.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var customMb) || customMb <= 0)
            customMb = 10.0;

        try
        {
            foreach (var item in Items.ToList())
            {
                if (ct.IsCancellationRequested)
                    break;

                item.IsProcessing = true;
                item.IsCompleted = false;
                item.HasFailed = false;
                item.ErrorMessage = null;
                item.OutputSummaryText = string.Empty;
                item.ProgressPercent = 2;
                item.StatusText = loc["Converter_Processing"];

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

                var progress = new Progress<(double Percent, string Status)>(p =>
                {
                    item.ProgressPercent = p.Percent;
                    item.StatusText = p.Status;
                });

                try
                {
                    var result = await _converterService.ConvertAsync(request, progress, ct);
                    item.IsProcessing = false;
                    if (result.Success && !string.IsNullOrWhiteSpace(result.OutputFilePath))
                    {
                        item.IsCompleted = true;
                        item.ProgressPercent = 100;
                        item.OutputFilePath = result.OutputFilePath;
                        item.StatusText = loc["Converter_Done"];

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
                }
                catch (OperationCanceledException)
                {
                    item.IsProcessing = false;
                    item.StatusText = loc["Status_Cancelled"];
                    break;
                }
            }
        }
        finally
        {
            IsConverting = false;
        }
    }

    [RelayCommand]
    private void CancelConversion()
    {
        try { _cts?.Cancel(); } catch { }
    }

    [RelayCommand] private void OpenOutputFile(ConverterItemViewModel? item) => _shell.OpenFile(item?.OutputFilePath);
    [RelayCommand] private void OpenOutputFolder(ConverterItemViewModel? item) => _shell.OpenInExplorer(item?.OutputFilePath ?? item?.InputFilePath);
}
