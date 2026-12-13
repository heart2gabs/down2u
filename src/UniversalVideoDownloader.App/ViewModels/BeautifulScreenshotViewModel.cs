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
    private bool _suppressPreview;

    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<BeautifulScreenshotPreset> Presets { get; } = [];
    public IReadOnlyList<BeautifulAspectRatio> AspectRatios { get; } = Enum.GetValues<BeautifulAspectRatio>();
    public IReadOnlyList<CaptureOutputFormat> OutputFormats { get; } = Enum.GetValues<CaptureOutputFormat>();

    [ObservableProperty] private string _inputImagePath = string.Empty;
    [ObservableProperty] private string _inputImageName = string.Empty;
    [ObservableProperty] private BeautifulScreenshotPreset? _selectedPreset;
    [ObservableProperty] private string _startColorHex = "#1E293B";
    [ObservableProperty] private string _endColorHex = "#312E81";
    [ObservableProperty] private bool _useGradient = true;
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

        _ = RenderPreviewAsync();
    }

    partial void OnStartColorHexChanged(string value) => TriggerPreview();
    partial void OnEndColorHexChanged(string value) => TriggerPreview();
    partial void OnUseGradientChanged(bool value) => TriggerPreview();
    partial void OnPaddingXChanged(int value) => TriggerPreview();
    partial void OnPaddingYChanged(int value) => TriggerPreview();
    partial void OnCornerRadiusChanged(int value) => TriggerPreview();
    partial void OnShadowBlurChanged(int value) => TriggerPreview();
    partial void OnAspectRatioChanged(BeautifulAspectRatio value) => TriggerPreview();
    partial void OnLastOutputPathChanged(string value) => OnPropertyChanged(nameof(HasOutput));

    private void TriggerPreview()
    {
        if (!_suppressPreview && _sourceBuffer is not null)
            _ = RenderPreviewAsync();
    }

    [RelayCommand]
    private async Task PickImageAsync()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["Capture_BeautifulPickImage"], MediaCategory.Image);
        if (files.Length > 0)
            await LoadImageAsync(files[0]);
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
            await RenderPreviewAsync();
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
        BackgroundType = UseGradient ? BeautifulBackgroundType.Gradient : BeautifulBackgroundType.Solid,
        StartColorHex = StartColorHex,
        EndColorHex = EndColorHex,
        GradientAngleDegrees = SelectedPreset?.GradientAngleDegrees ?? 135,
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

    private async Task RenderPreviewAsync()
    {
        if (_sourceBuffer is null)
            return;

        var src = _sourceBuffer;
        var preset = BuildCurrentPreset();
        try
        {
            var framed = await Task.Run(() => _beautifulService.ApplyPreset(src, preset));
            PreviewBitmap = CaptureBitmapHelper.ToFrozenBitmapSource(framed);
        }
        catch { }
    }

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
        if (string.IsNullOrWhiteSpace(InputImagePath) || !File.Exists(InputImagePath))
            return;

        IsBusy = true;
        try
        {
            var cap = _settingsService.Current.Capture;
            var res = await _beautifulService.ApplyPresetToFileAsync(
                InputImagePath,
                BuildCurrentPreset(),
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
            }
            else
            {
                TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance[res.ErrorResourceKey ?? "Error_ConversionFailure"], true));
            }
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
