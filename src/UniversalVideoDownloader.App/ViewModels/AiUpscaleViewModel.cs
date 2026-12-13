using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.AI;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class AiUpscaleViewModel : ObservableObject
{
    private readonly ILocalImageUpscaleService _upscaleService;
    private readonly ILocalImageProcessingService _imageService;
    private readonly IOptionalComponentManager _components;
    private readonly ISettingsService _settings;
    private readonly ShellService _shell;
    private CancellationTokenSource? _cts;
    private int _sourceWidth;
    private int _sourceHeight;

    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;
    public event EventHandler<(IReadOnlyList<string> Paths, int StartIndex)>? OpenMediaViewerRequested;

    public IReadOnlyList<ImageUpscaleScale> Scales { get; } = Enum.GetValues<ImageUpscaleScale>();
    public IReadOnlyList<ImageUpscaleModel> Models { get; } = Enum.GetValues<ImageUpscaleModel>();
    public IReadOnlyList<ImageFormat> OutputFormats { get; } = [ImageFormat.Png, ImageFormat.Jpg, ImageFormat.WebP];

    [ObservableProperty] private string _inputImagePath = string.Empty;
    [ObservableProperty] private string _inputImageName = string.Empty;
    [ObservableProperty] private ImageUpscaleScale _selectedScale = ImageUpscaleScale.X2;
    [ObservableProperty] private ImageUpscaleModel _selectedModel = ImageUpscaleModel.General;
    [ObservableProperty] private ImageFormat _selectedOutputFormat = ImageFormat.Png;
    [ObservableProperty] private string _outputDirectory = string.Empty;

    [ObservableProperty] private string _projectedDimensionsText = string.Empty;
    [ObservableProperty] private bool _isProjectedTooLarge;
    [ObservableProperty] private bool _isVulkanDetected;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isInstallingComponent;
    [ObservableProperty] private double _installProgressPercent;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isRequiredComponentInstalled;
    [ObservableProperty] private string _missingComponentLabel = string.Empty;
    [ObservableProperty] private string? _outputImagePath;

    public bool HasInputImage => !string.IsNullOrWhiteSpace(InputImagePath) && File.Exists(InputImagePath);
    public bool CanRun => !IsRunning && !IsInstallingComponent && HasInputImage && !IsProjectedTooLarge;
    public bool NeedsComponentInstall => !IsRequiredComponentInstalled;
    public bool HasOutputImage => !string.IsNullOrWhiteSpace(OutputImagePath) && File.Exists(OutputImagePath);

    public AiUpscaleViewModel(
        ILocalImageUpscaleService upscaleService,
        ILocalImageProcessingService imageService,
        IOptionalComponentManager components,
        ISettingsService settings,
        ShellService shell)
    {
        _upscaleService = upscaleService;
        _imageService = imageService;
        _components = components;
        _settings = settings;
        _shell = shell;

        IsVulkanDetected = LocalImageUpscaleService.IsVulkanRuntimeAvailable();
        RefreshComponentReadiness();

        _components.ComponentsChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(RefreshComponentReadiness);
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RefreshComponentReadiness();
            UpdateProjectedDimensions();
        };
    }

    public void RefreshComponentReadiness()
    {
        IsRequiredComponentInstalled = _components.IsComponentReady(OptionalComponentIds.RealEsrganVulkan);
        if (!IsRequiredComponentInstalled)
        {
            var desc = _components.GetDescriptor(OptionalComponentIds.RealEsrganVulkan);
            MissingComponentLabel = LocalizationService.Instance.Format(
                "AiTool_InstallRequiredHint",
                desc?.DisplayName ?? "Real-ESRGAN",
                ByteFormatter.FormatBytes(desc?.EstimatedSizeBytes ?? 0));
        }
        else
        {
            MissingComponentLabel = string.Empty;
        }

        OnPropertyChanged(nameof(NeedsComponentInstall));
        OnPropertyChanged(nameof(CanRun));
    }

    partial void OnInputImagePathChanged(string value)
    {
        OnPropertyChanged(nameof(HasInputImage));
        OnPropertyChanged(nameof(CanRun));
    }

    partial void OnSelectedScaleChanged(ImageUpscaleScale value) => UpdateProjectedDimensions();
    partial void OnIsProjectedTooLargeChanged(bool value) => OnPropertyChanged(nameof(CanRun));
    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(CanRun));
    partial void OnIsInstallingComponentChanged(bool value) => OnPropertyChanged(nameof(CanRun));
    partial void OnOutputImagePathChanged(string? value) => OnPropertyChanged(nameof(HasOutputImage));

    private void UpdateProjectedDimensions()
    {
        if (_sourceWidth <= 0 || _sourceHeight <= 0)
        {
            ProjectedDimensionsText = string.Empty;
            IsProjectedTooLarge = false;
            return;
        }

        var (ok, tw, th) = LocalImageUpscaleService.ValidateOutputDimensions(_sourceWidth, _sourceHeight, SelectedScale);
        IsProjectedTooLarge = !ok;
        ProjectedDimensionsText = ok
            ? $"{_sourceWidth} × {_sourceHeight}  →  {tw} × {th}"
            : $"{_sourceWidth} × {_sourceHeight}  →  {tw} × {th} ({LocalizationService.Instance["AiUpscale_OutputTooLarge"]})";
    }

    [RelayCommand]
    private async Task PickImageAsync()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["AiUpscale_PickImage"], MediaCategory.Image);
        if (files.Length > 0)
            await LoadImageAsync(files[0]);
    }

    public async Task LoadImageAsync(string path)
    {
        if (!LocalMediaConverterService.IsSupportedImageFile(path) || !File.Exists(path))
            return;

        InputImagePath = Path.GetFullPath(path);
        InputImageName = Path.GetFileName(InputImagePath);
        OutputImagePath = null;
        StatusText = string.Empty;

        var probe = await _imageService.ProbeImageAsync(InputImagePath);
        _sourceWidth = probe?.Width ?? 0;
        _sourceHeight = probe?.Height ?? 0;
        UpdateProjectedDimensions();
    }

    [RelayCommand]
    private void PickOutputDirectory()
    {
        var picked = _shell.PickFolder(OutputDirectory, LocalizationService.Instance["Settings_OutputDir"]);
        if (!string.IsNullOrWhiteSpace(picked))
            OutputDirectory = picked;
    }

    [RelayCommand]
    private async Task InstallRequiredComponentAsync()
    {
        if (IsInstallingComponent || IsRunning)
            return;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        IsInstallingComponent = true;
        InstallProgressPercent = 0;
        var loc = LocalizationService.Instance;

        try
        {
            var prog = new Progress<(double Percent, string Message)>(p =>
            {
                InstallProgressPercent = p.Percent;
                StatusText = p.Message;
            });

            var res = await _components.InstallAsync(OptionalComponentIds.RealEsrganVulkan, prog, forceReinstall: false, _cts.Token);
            RefreshComponentReadiness();
            if (res.Success)
            {
                StatusText = loc["AiComp_InstallSuccess"];
                TransientNoticeRequested?.Invoke(this, (loc["AiComp_InstallSuccess"], false));
            }
            else
            {
                var err = loc[res.ErrorResourceKey ?? "AiComp_InstallFailed"];
                StatusText = err;
                TransientNoticeRequested?.Invoke(this, (err, true));
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = loc["Status_Cancelled"];
        }
        finally
        {
            IsInstallingComponent = false;
        }
    }

    [RelayCommand]
    private async Task RunUpscaleAsync()
    {
        if (!CanRun)
            return;

        if (!IsRequiredComponentInstalled)
        {
            await InstallRequiredComponentAsync();
            if (!IsRequiredComponentInstalled)
                return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        IsRunning = true;
        ProgressPercent = 0;
        OutputImagePath = null;
        var loc = LocalizationService.Instance;

        try
        {
            var prog = new Progress<(double Percent, string Status)>(p =>
            {
                ProgressPercent = p.Percent;
                StatusText = p.Status;
            });

            var res = await _upscaleService.UpscaleAsync(new ImageUpscaleRequest
            {
                InputFilePath = InputImagePath,
                OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory,
                Scale = SelectedScale,
                Model = SelectedModel,
                OutputFormat = SelectedOutputFormat,
                DuplicatePolicy = _settings.Current.DuplicatePolicy
            }, prog, _cts.Token);

            if (res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath))
            {
                OutputImagePath = res.OutputFilePath;
                StatusText = $"{res.OutputWidth} × {res.OutputHeight} · {ByteFormatter.FormatBytes(res.OutputSizeBytes)}";
                TransientNoticeRequested?.Invoke(this, (loc.Format("AiUpscale_DoneNotice", Path.GetFileName(res.OutputFilePath)), false));
            }
            else
            {
                var err = loc[res.ErrorResourceKey ?? "AiUpscale_Failed"];
                StatusText = err;
                TransientNoticeRequested?.Invoke(this, (err, true));
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = loc["Status_Cancelled"];
        }
        finally
        {
            IsRunning = false;
        }
    }

    [RelayCommand]
    private void CancelWork()
    {
        try { _cts?.Cancel(); } catch { }
    }

    [RelayCommand]
    private void PreviewComparison()
    {
        if (HasOutputImage && HasInputImage)
            OpenMediaViewerRequested?.Invoke(this, ([InputImagePath, OutputImagePath!], 1));
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        if (HasOutputImage)
            _shell.OpenInExplorer(OutputImagePath);
    }

    public void CancelForShutdown()
    {
        try { _cts?.Cancel(); } catch { }
    }
}
