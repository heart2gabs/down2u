using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageMagick;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Capture;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class BeautifulScreenshotViewModel : ObservableObject
{
    private readonly IBeautifulScreenshotService _beautifulService;
    private readonly ICapturePresetRepository _presetRepo;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private CaptureImageBuffer? _sourceBuffer;
    private CancellationTokenSource? _previewCts;
    private bool _suppressPreview;

    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<BeautifulScreenshotPreset> Presets { get; } = [];
    public IReadOnlyList<BeautifulAspectRatio> AspectRatios { get; } = Enum.GetValues<BeautifulAspectRatio>();
    public IReadOnlyList<CaptureOutputFormat> OutputFormats { get; } = Enum.GetValues<CaptureOutputFormat>();
    public IReadOnlyList<BeautifulWindowFrameStyle> WindowFrameStyles { get; } = Enum.GetValues<BeautifulWindowFrameStyle>();

    [ObservableProperty] private string _inputImagePath = string.Empty;
    [ObservableProperty] private string _inputImageName = string.Empty;
    [ObservableProperty] private BeautifulScreenshotPreset? _selectedPreset;
    [ObservableProperty] private string _startColorHex = "#1E293B";
    [ObservableProperty] private string _endColorHex = "#312E81";
    [ObservableProperty] private bool _useGradient = true;
    [ObservableProperty] private double _gradientAngleDegrees = 135;
    [ObservableProperty] private string _backgroundImagePath = string.Empty;
    [ObservableProperty] private BeautifulWindowFrameStyle _windowFrameStyle = BeautifulWindowFrameStyle.None;
    [ObservableProperty] private string _windowTitle = string.Empty;
    [ObservableProperty] private string _watermarkText = string.Empty;
    [ObservableProperty] private int _paddingX = 64;
    [ObservableProperty] private int _paddingY = 56;
    [ObservableProperty] private int _cornerRadius = 16;
    [ObservableProperty] private int _shadowBlur = 28;
    [ObservableProperty] private BeautifulAspectRatio _aspectRatio = BeautifulAspectRatio.Auto;
    [ObservableProperty] private CaptureOutputFormat _outputFormat = CaptureOutputFormat.Png;
    [ObservableProperty] private string _newPresetName = string.Empty;
    [ObservableProperty] private BitmapSource? _previewBitmap;
    [ObservableProperty] private string _lastOutputPath = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _isBusy;

    public bool HasImage => _sourceBuffer is not null;
    public bool HasOutput => !string.IsNullOrWhiteSpace(LastOutputPath) && File.Exists(LastOutputPath);
    public bool HasBackgroundImage => !string.IsNullOrWhiteSpace(BackgroundImagePath) && File.Exists(BackgroundImagePath);
    public string BackgroundImageFileName => HasBackgroundImage ? Path.GetFileName(BackgroundImagePath) : string.Empty;
    public bool CanDeleteSelectedPreset => SelectedPreset is { IsBuiltIn: false };

    public BeautifulScreenshotViewModel(
        IBeautifulScreenshotService beautifulService,
        ICapturePresetRepository presetRepo,
        ISettingsService settingsService,
        ShellService shell)
    {
        _beautifulService = beautifulService;
        _presetRepo = presetRepo;
        _settingsService = settingsService;
        _shell = shell;

        foreach (var p in _beautifulService.GetBuiltInPresets())
            Presets.Add(p);
        SelectedPreset = Presets.FirstOrDefault();
    }

    public async Task RefreshCustomPresetsAsync()
    {
        try
        {
            await _presetRepo.InitializeAsync();
            var custom = await _presetRepo.GetAllAsync(CapturePresetType.BeautifulScreenshot);
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                var prevId = SelectedPreset?.Id;
                Presets.Clear();
                foreach (var b in _beautifulService.GetBuiltInPresets())
                    Presets.Add(b);
                foreach (var p in custom)
                {
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<BeautifulScreenshotPreset>(p.ConfigJson);
                        if (parsed is not null)
                            Presets.Add(parsed with { Id = p.Id, Name = p.Name, IsBuiltIn = false });
                    }
                    catch { }
                }
                SelectedPreset = Presets.FirstOrDefault(p => p.Id == prevId) ?? Presets.FirstOrDefault();
            });
        }
        catch { }
    }

    partial void OnSelectedPresetChanged(BeautifulScreenshotPreset? value)
    {
        OnPropertyChanged(nameof(CanDeleteSelectedPreset));
        if (value is null)
            return;

        _suppressPreview = true;
        try
        {
            StartColorHex = value.StartColorHex;
            EndColorHex = value.EndColorHex;
            UseGradient = value.BackgroundType == BeautifulBackgroundType.Gradient;
            GradientAngleDegrees = value.GradientAngleDegrees;
            BackgroundImagePath = value.BackgroundImagePath ?? string.Empty;
            WindowFrameStyle = value.WindowFrameStyle;
            WindowTitle = value.WindowTitle ?? string.Empty;
            WatermarkText = value.WatermarkText ?? string.Empty;
            PaddingX = value.PaddingX;
            PaddingY = value.PaddingY;
            CornerRadius = value.CornerRadius;
            ShadowBlur = value.ShadowBlur;
            AspectRatio = value.AspectRatio;
        }
        finally
        {
            _suppressPreview = false;
        }

        ScheduleDebouncedPreview(immediate: true);
    }

    partial void OnStartColorHexChanged(string value) => TriggerPreview();
    partial void OnEndColorHexChanged(string value) => TriggerPreview();
    partial void OnUseGradientChanged(bool value) => TriggerPreview();
    partial void OnGradientAngleDegreesChanged(double value) => TriggerPreview();
    partial void OnBackgroundImagePathChanged(string value)
    {
        OnPropertyChanged(nameof(HasBackgroundImage));
        OnPropertyChanged(nameof(BackgroundImageFileName));
        TriggerPreview();
    }
    partial void OnWindowFrameStyleChanged(BeautifulWindowFrameStyle value) => TriggerPreview();
    partial void OnWindowTitleChanged(string value) => TriggerPreview();
    partial void OnWatermarkTextChanged(string value) => TriggerPreview();
    partial void OnPaddingXChanged(int value)
    {
        PaddingY = Math.Max(0, (int)Math.Round(value * 0.88));
        TriggerPreview();
    }
    partial void OnPaddingYChanged(int value) => TriggerPreview();
    partial void OnCornerRadiusChanged(int value) => TriggerPreview();
    partial void OnShadowBlurChanged(int value) => TriggerPreview();
    partial void OnAspectRatioChanged(BeautifulAspectRatio value) => TriggerPreview();
    partial void OnLastOutputPathChanged(string value) => OnPropertyChanged(nameof(HasOutput));

    private void TriggerPreview()
    {
        if (!_suppressPreview && _sourceBuffer is not null)
            ScheduleDebouncedPreview(immediate: false);
    }

    private void ScheduleDebouncedPreview(bool immediate)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        _ = RenderPreviewDebouncedAsync(immediate ? 0 : 110, cts.Token);
    }

    private async Task RenderPreviewDebouncedAsync(int delayMs, CancellationToken token)
    {
        if (_sourceBuffer is null)
            return;

        try
        {
            if (delayMs > 0)
                await Task.Delay(delayMs, token);
            if (token.IsCancellationRequested || _sourceBuffer is null)
                return;

            var src = _sourceBuffer;
            var preset = BuildCurrentPreset();
            var framed = await Task.Run(() => _beautifulService.ApplyPreset(src, preset), token);
            if (token.IsCancellationRequested)
                return;

            PreviewBitmap = CaptureBitmapHelper.ToFrozenBitmapSource(framed);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    [RelayCommand]
    private async Task PickImageAsync()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["Capture_BeautifulPickImage"], MediaCategory.Image);
        if (files.Length > 0)
            await LoadImageAsync(files[0]);
    }

    [RelayCommand]
    private async Task PasteFromClipboardAsync()
    {
        var (buf, sourcePath) = CaptureBitmapHelper.TryGetClipboardImageBuffer();
        if (buf is null)
        {
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Capture_NoClipboardImageNotice"], true));
            return;
        }

        _sourceBuffer = buf;
        InputImagePath = sourcePath ?? string.Empty;
        InputImageName = !string.IsNullOrWhiteSpace(sourcePath)
            ? $"{Path.GetFileName(sourcePath)} ({buf.Width} × {buf.Height})"
            : $"{LocalizationService.Instance["Capture_ClipboardImageLabel"]} ({buf.Width} × {buf.Height})";
        LastOutputPath = string.Empty;
        StatusMessage = string.Empty;
        OnPropertyChanged(nameof(HasImage));
        await RenderPreviewDebouncedAsync(0, CancellationToken.None);
    }

    [RelayCommand]
    private void PickBackgroundImage()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["Capture_BeautifulBgImagePick"], MediaCategory.Image);
        if (files.Length > 0)
            BackgroundImagePath = files[0];
    }

    [RelayCommand]
    private void ClearBackgroundImage()
    {
        BackgroundImagePath = string.Empty;
    }

    public async Task LoadImageAsync(string filePath)
    {
        if (!LocalImageProcessingService.IsAllowedLocalImagePath(filePath))
            return;

        IsBusy = true;
        try
        {
            var full = Path.GetFullPath(filePath);
            var buf = await Task.Run(() =>
            {
                using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var img = new MagickImage();
                img.Read(fs);
                img.AutoOrient();
                img.Alpha(AlphaAction.Set);
                return AnnotationRenderer.ExtractBgraBuffer(img, new CaptureRegion(0, 0, (int)img.Width, (int)img.Height), "File");
            });

            _sourceBuffer = buf;
            InputImagePath = full;
            InputImageName = $"{Path.GetFileName(full)} ({buf.Width} × {buf.Height})";
            LastOutputPath = string.Empty;
            StatusMessage = string.Empty;
            OnPropertyChanged(nameof(HasImage));
            await RenderPreviewDebouncedAsync(0, CancellationToken.None);
        }
        catch
        {
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Error_ConversionFailure"], true));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private BeautifulScreenshotPreset BuildCurrentPreset() => new()
    {
        Id = SelectedPreset?.Id ?? "custom",
        Name = string.IsNullOrWhiteSpace(NewPresetName) ? (SelectedPreset?.Name ?? "Custom") : NewPresetName.Trim(),
        BackgroundType = HasBackgroundImage
            ? BeautifulBackgroundType.Image
            : (UseGradient ? BeautifulBackgroundType.Gradient : BeautifulBackgroundType.Solid),
        StartColorHex = StartColorHex,
        EndColorHex = EndColorHex,
        GradientAngleDegrees = GradientAngleDegrees,
        BackgroundImagePath = HasBackgroundImage ? BackgroundImagePath : string.Empty,
        WindowFrameStyle = WindowFrameStyle,
        WindowTitle = string.IsNullOrWhiteSpace(WindowTitle) ? string.Empty : WindowTitle.Trim(),
        WatermarkText = string.IsNullOrWhiteSpace(WatermarkText) ? string.Empty : WatermarkText.Trim(),
        PaddingX = PaddingX,
        PaddingY = PaddingY,
        CornerRadius = CornerRadius,
        ShadowBlur = ShadowBlur,
        ShadowOffsetY = Math.Max(4, ShadowBlur / 2),
        ShadowOpacity = 0.42,
        AspectRatio = AspectRatio,
        AddSubtleBorder = true,
        BorderColorHex = "#40FFFFFF",
        IsBuiltIn = false
    };

    [RelayCommand]
    private async Task CopyBeautifiedAsync()
    {
        if (_sourceBuffer is null)
            return;

        IsBusy = true;
        try
        {
            var framed = await Task.Run(() => _beautifulService.ApplyPreset(_sourceBuffer, BuildCurrentPreset()));
            var bmp = CaptureBitmapHelper.ToFrozenBitmapSource(framed);
            CaptureBitmapHelper.CopyBitmapToClipboard(bmp);
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Capture_CopiedNotice"], false));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveBeautifiedAsync()
    {
        if (_sourceBuffer is null)
            return;

        IsBusy = true;
        try
        {
            var cap = _settingsService.Current.Capture;
            var preset = BuildCurrentPreset();

            if (!string.IsNullOrWhiteSpace(InputImagePath) && File.Exists(InputImagePath))
            {
                var res = await _beautifulService.ApplyPresetToFileAsync(
                    InputImagePath,
                    preset,
                    OutputFormat,
                    cap.CaptureImageQuality,
                    cap.StripCaptureMetadata,
                    cap.CaptureOutputDirectory,
                    _settingsService.Current.DuplicatePolicy);

                if (res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath))
                {
                    LastOutputPath = res.OutputFilePath;
                    StatusMessage = $"{Path.GetFileName(res.OutputFilePath)} · {res.OutputWidth} × {res.OutputHeight} · {ByteFormatter.FormatBytes(res.EncodedBytes.Length)}";
                    TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Capture_SavedAndCopiedNotice", Path.GetFileName(res.OutputFilePath)), false));
                    return;
                }
            }
            else
            {
                // Pasted directly from clipboard: render and export directly to captures directory
                var buf = _sourceBuffer;
                var format = OutputFormat;
                var res = await Task.Run(() =>
                {
                    var framed = _beautifulService.ApplyPreset(buf, preset);
                    using var outImg = new MagickImage();
                    outImg.ReadPixels(
                        framed.BgraPixels,
                        new PixelReadSettings((uint)framed.Width, (uint)framed.Height, StorageType.Char, PixelMapping.BGRA));
                    if (format == CaptureOutputFormat.Jpg)
                    {
                        outImg.BackgroundColor = MagickColors.White;
                        outImg.Alpha(AlphaAction.Remove);
                    }
                    if (cap.StripCaptureMetadata)
                        outImg.Strip();

                    var ext = CaptureFilenameHelper.GetImageExtension(format);
                    outImg.Quality = (uint)Math.Clamp(cap.CaptureImageQuality, 10, 100);
                    outImg.Format = format switch
                    {
                        CaptureOutputFormat.Jpg => MagickFormat.Jpg,
                        CaptureOutputFormat.WebP => MagickFormat.WebP,
                        _ => MagickFormat.Png
                    };

                    var bytes = outImg.ToByteArray();
                    var dir = string.IsNullOrWhiteSpace(cap.CaptureOutputDirectory)
                        ? AppSettings.GetDefaultCapturesFolder()
                        : Path.GetFullPath(cap.CaptureOutputDirectory);
                    Directory.CreateDirectory(dir);
                    var stem = $"beautiful_{DateTime.Now:yyyyMMdd_HHmmss}";
                    var (finalPath, _) = FilenameSanitizer.ResolveUniqueFilePath(dir, stem, ext, _settingsService.Current.DuplicatePolicy);
                    File.WriteAllBytes(finalPath, bytes);
                    return new CaptureExportResult(true, bytes, (int)outImg.Width, (int)outImg.Height, ext, finalPath);
                });

                if (res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath))
                {
                    LastOutputPath = res.OutputFilePath;
                    StatusMessage = $"{Path.GetFileName(res.OutputFilePath)} · {res.OutputWidth} × {res.OutputHeight} · {ByteFormatter.FormatBytes(res.EncodedBytes.Length)}";
                    TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Capture_SavedAndCopiedNotice", Path.GetFileName(res.OutputFilePath)), false));
                    return;
                }
            }

            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Error_ConversionFailure"], true));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveCustomPresetAsync()
    {
        if (string.IsNullOrWhiteSpace(NewPresetName))
            return;

        var preset = BuildCurrentPreset() with { Id = Guid.NewGuid().ToString("N"), Name = NewPresetName.Trim(), IsBuiltIn = false };
        var dbPreset = new CapturePreset
        {
            Id = preset.Id,
            Name = preset.Name,
            PresetType = CapturePresetType.BeautifulScreenshot,
            ConfigJson = JsonSerializer.Serialize(preset),
            IsBuiltIn = false
        };
        await _presetRepo.InitializeAsync();
        await _presetRepo.UpsertAsync(dbPreset);
        NewPresetName = string.Empty;
        await RefreshCustomPresetsAsync();
        SelectedPreset = Presets.FirstOrDefault(p => p.Id == preset.Id);
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Capture_PresetSavedNotice"], false));
    }

    [RelayCommand]
    private async Task DeleteCustomPresetAsync()
    {
        if (SelectedPreset is null || SelectedPreset.IsBuiltIn)
            return;
        await _presetRepo.DeleteAsync(SelectedPreset.Id);
        await RefreshCustomPresetsAsync();
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        if (HasOutput)
            _shell.OpenInExplorer(LastOutputPath);
    }
}
