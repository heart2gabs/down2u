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
using UniversalVideoDownloader.Infrastructure.AI;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class AiImageBatchItemViewModel : ObservableObject
{
    public string FilePath { get; }
    public string FileName { get; }

    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private string? _outputFilePath;

    public AiImageBatchItemViewModel(string filePath)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
    }
}

public sealed partial class AiBackgroundRemovalViewModel : ObservableObject
{
    private readonly ILocalBackgroundRemovalService _bgService;
    private readonly IOptionalComponentManager _components;
    private readonly ISettingsService _settings;
    private readonly ShellService _shell;
    private CancellationTokenSource? _cts;

    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;
    public event EventHandler<(IReadOnlyList<string> Paths, int StartIndex)>? OpenMediaViewerRequested;

    public ObservableCollection<AiImageBatchItemViewModel> Items { get; } = [];
    public IReadOnlyList<BackgroundRemovalModel> Models { get; } = Enum.GetValues<BackgroundRemovalModel>();
    public IReadOnlyList<ImageFormat> OutputFormats { get; } = [ImageFormat.Png, ImageFormat.WebP];

    [ObservableProperty] private BackgroundRemovalModel _selectedModel = BackgroundRemovalModel.U2NetP;
    [ObservableProperty] private ImageFormat _selectedOutputFormat = ImageFormat.Png;
    [ObservableProperty] private int _webpQuality = 92;
    [ObservableProperty] private string _outputDirectory = string.Empty;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isInstallingComponent;
    [ObservableProperty] private double _installProgressPercent;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isRequiredComponentInstalled;
    [ObservableProperty] private string _missingComponentLabel = string.Empty;

    [ObservableProperty] private string? _beforeImagePath;
    [ObservableProperty] private string? _afterImagePath;

    public bool HasItems => Items.Count > 0;
    public bool CanRun => !IsRunning && !IsInstallingComponent && Items.Count > 0;
    public bool NeedsComponentInstall => !IsRequiredComponentInstalled;
    public bool IsWebpSelected => SelectedOutputFormat == ImageFormat.WebP;
    public bool HasBeforeAfter => !string.IsNullOrWhiteSpace(BeforeImagePath) && !string.IsNullOrWhiteSpace(AfterImagePath) && File.Exists(AfterImagePath);

    public AiBackgroundRemovalViewModel(
        ILocalBackgroundRemovalService bgService,
        IOptionalComponentManager components,
        ISettingsService settings,
        ShellService shell)
    {
        _bgService = bgService;
        _components = components;
        _settings = settings;
        _shell = shell;

        SelectedModel = string.Equals(_settings.Current.DefaultBgRemovalModel, "birefnet", StringComparison.OrdinalIgnoreCase)
            ? BackgroundRemovalModel.BiRefNetLite
            : BackgroundRemovalModel.U2NetP;

        RefreshComponentReadiness();

        Items.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(CanRun));
        };

        _components.ComponentsChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(RefreshComponentReadiness);
        LocalizationService.Instance.LanguageChanged += (_, _) => RefreshComponentReadiness();
    }

    public void RefreshComponentReadiness()
    {
        var modelId = OptionalComponentIds.ForBackgroundRemovalModel(SelectedModel);
        var rtOk = _components.IsComponentReady(OptionalComponentIds.OnnxRuntimeDml);
        var modelOk = _components.IsComponentReady(modelId);
        IsRequiredComponentInstalled = rtOk && modelOk;

        if (!IsRequiredComponentInstalled)
        {
            var rtDesc = _components.GetDescriptor(OptionalComponentIds.OnnxRuntimeDml);
            var mDesc = _components.GetDescriptor(modelId);
            var bytes = (!rtOk ? (rtDesc?.EstimatedSizeBytes ?? 0) : 0) + (!modelOk ? (mDesc?.EstimatedSizeBytes ?? 0) : 0);
            MissingComponentLabel = LocalizationService.Instance.Format(
                "AiTool_InstallRequiredHint",
                mDesc?.DisplayName ?? modelId,
                ByteFormatter.FormatBytes(bytes));
        }
        else
        {
            MissingComponentLabel = string.Empty;
        }

        OnPropertyChanged(nameof(NeedsComponentInstall));
        OnPropertyChanged(nameof(CanRun));
    }

    partial void OnSelectedModelChanged(BackgroundRemovalModel value) => RefreshComponentReadiness();
    partial void OnSelectedOutputFormatChanged(ImageFormat value) => OnPropertyChanged(nameof(IsWebpSelected));
    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(CanRun));
    partial void OnIsInstallingComponentChanged(bool value) => OnPropertyChanged(nameof(CanRun));
    partial void OnBeforeImagePathChanged(string? value) => OnPropertyChanged(nameof(HasBeforeAfter));
    partial void OnAfterImagePathChanged(string? value) => OnPropertyChanged(nameof(HasBeforeAfter));

    [RelayCommand]
    private void PickImages()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["AiBg_PickImages"], MediaCategory.Image);
        AddImagePaths(files);
    }

    public void AddImagePaths(IEnumerable<string> paths)
    {
        foreach (var raw in paths)
        {
            if (LocalMediaConverterService.IsSupportedImageFile(raw) && File.Exists(raw))
            {
                var full = Path.GetFullPath(raw);
                if (!Items.Any(i => i.FilePath.Equals(full, StringComparison.OrdinalIgnoreCase)))
                    Items.Add(new AiImageBatchItemViewModel(full));
            }
        }

        if (string.IsNullOrWhiteSpace(BeforeImagePath) && Items.Count > 0)
            BeforeImagePath = Items[0].FilePath;
    }

    [RelayCommand]
    private void RemoveItem(AiImageBatchItemViewModel? item)
    {
        if (item is not null && !IsRunning)
            Items.Remove(item);
    }

    [RelayCommand]
    private void ClearItems()
    {
        if (IsRunning) return;
        Items.Clear();
        BeforeImagePath = null;
        AfterImagePath = null;
        StatusText = string.Empty;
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
        var modelId = OptionalComponentIds.ForBackgroundRemovalModel(SelectedModel);
        var loc = LocalizationService.Instance;

        try
        {
            var prog = new Progress<(double Percent, string Message)>(p =>
            {
                InstallProgressPercent = p.Percent;
                StatusText = p.Message;
            });

            var res = await _components.InstallAsync(modelId, prog, forceReinstall: false, _cts.Token);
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
    private async Task RunBackgroundRemovalAsync()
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
        var loc = LocalizationService.Instance;
        var done = 0;
        var total = Items.Count;

        try
        {
            for (var i = 0; i < total; i++)
            {
                _cts.Token.ThrowIfCancellationRequested();
                var item = Items[i];
                item.IsCompleted = false;
                item.IsFailed = false;
                item.StatusText = loc["AiTool_Processing"];
                StatusText = $"{item.FileName} ({i + 1}/{total})";

                var idx = i;
                var prog = new Progress<(double Percent, string Status)>(p =>
                {
                    ProgressPercent = ((idx + p.Percent / 100.0) / total) * 100.0;
                });

                var req = new BackgroundRemovalRequest
                {
                    InputFilePath = item.FilePath,
                    OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory,
                    Model = SelectedModel,
                    OutputFormat = SelectedOutputFormat,
                    Quality = WebpQuality,
                    ExecutionPreference = _settings.Current.AiExecutionPreference,
                    DuplicatePolicy = _settings.Current.DuplicatePolicy
                };

                var res = await _bgService.RemoveBackgroundAsync(req, prog, _cts.Token);
                if (res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath))
                {
                    done++;
                    item.IsCompleted = true;
                    item.OutputFilePath = res.OutputFilePath;
                    item.StatusText = res.UsedCpuFallback
                        ? loc["AiTool_DoneCpuFallback"]
                        : (res.UsedGpuDirectMl ? "DirectML GPU · OK" : loc["Status_Completed"]);
                    BeforeImagePath = item.FilePath;
                    AfterImagePath = res.OutputFilePath;
                }
                else
                {
                    item.IsFailed = true;
                    item.StatusText = loc[res.ErrorResourceKey ?? "AiBg_InferenceFailed"];
                }
            }

            ProgressPercent = 100;
            var summary = loc.Format("AiBg_BatchDone", done, total);
            StatusText = summary;
            TransientNoticeRequested?.Invoke(this, (summary, done == 0));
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
    private void PreviewResult()
    {
        if (HasBeforeAfter && !string.IsNullOrWhiteSpace(AfterImagePath))
            OpenMediaViewerRequested?.Invoke(this, ([BeforeImagePath!, AfterImagePath], 1));
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        if (HasBeforeAfter)
            _shell.OpenInExplorer(AfterImagePath);
    }

    [RelayCommand]
    private void CopyOutputFile()
    {
        if (HasBeforeAfter && !string.IsNullOrWhiteSpace(AfterImagePath))
        {
            _shell.CopyFilesToClipboard([AfterImagePath]);
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Action_FileCopied"], false));
        }
    }

    public void CancelForShutdown()
    {
        try { _cts?.Cancel(); } catch { }
    }
}
