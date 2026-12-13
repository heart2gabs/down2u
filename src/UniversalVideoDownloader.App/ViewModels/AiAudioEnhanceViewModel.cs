using System.IO;
using System.Windows;
using System.Windows.Media;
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

public sealed partial class AiAudioEnhanceViewModel : ObservableObject
{
    private readonly ILocalAudioEnhanceService _enhanceService;
    private readonly IOptionalComponentManager _components;
    private readonly ISettingsService _settings;
    private readonly ShellService _shell;
    private CancellationTokenSource? _cts;
    private MediaPlayer? _previewPlayer;

    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public IReadOnlyList<AudioFormat> OutputFormats { get; } =
    [
        AudioFormat.Wav, AudioFormat.Flac, AudioFormat.Mp3, AudioFormat.M4a, AudioFormat.Opus
    ];

    [ObservableProperty] private string _inputFilePath = string.Empty;
    [ObservableProperty] private string _inputFileName = string.Empty;
    [ObservableProperty] private double _attenuationLimitDb = 100.0;
    [ObservableProperty] private bool _enablePostFilter = true;
    [ObservableProperty] private AudioFormat _selectedOutputFormat = AudioFormat.Wav;
    [ObservableProperty] private string _outputDirectory = string.Empty;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isInstallingComponent;
    [ObservableProperty] private double _installProgressPercent;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isRequiredComponentInstalled;
    [ObservableProperty] private string _missingComponentLabel = string.Empty;
    [ObservableProperty] private string? _outputFilePath;
    [ObservableProperty] private string _playingPreviewTag = string.Empty;

    public bool HasInputFile => !string.IsNullOrWhiteSpace(InputFilePath) && File.Exists(InputFilePath);
    public bool CanRun => !IsRunning && !IsInstallingComponent && HasInputFile;
    public bool NeedsComponentInstall => !IsRequiredComponentInstalled;
    public bool HasOutputFile => !string.IsNullOrWhiteSpace(OutputFilePath) && File.Exists(OutputFilePath);
    public bool IsPlayingPreview => !string.IsNullOrEmpty(PlayingPreviewTag);
    public string AttenuationDisplay => AttenuationLimitDb >= 99.5 ? "Max (100 dB)" : $"{AttenuationLimitDb:F0} dB";

    public AiAudioEnhanceViewModel(
        ILocalAudioEnhanceService enhanceService,
        IOptionalComponentManager components,
        ISettingsService settings,
        ShellService shell)
    {
        _enhanceService = enhanceService;
        _components = components;
        _settings = settings;
        _shell = shell;

        RefreshComponentReadiness();

        _components.ComponentsChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(RefreshComponentReadiness);
        LocalizationService.Instance.LanguageChanged += (_, _) => RefreshComponentReadiness();
    }

    public void RefreshComponentReadiness()
    {
        IsRequiredComponentInstalled = _components.IsComponentReady(OptionalComponentIds.DeepFilterNetCli);
        if (!IsRequiredComponentInstalled)
        {
            var desc = _components.GetDescriptor(OptionalComponentIds.DeepFilterNetCli);
            MissingComponentLabel = LocalizationService.Instance.Format(
                "AiTool_InstallRequiredHint",
                desc?.DisplayName ?? "DeepFilterNet3",
                ByteFormatter.FormatBytes(desc?.EstimatedSizeBytes ?? 0));
        }
        else
        {
            MissingComponentLabel = string.Empty;
        }

        OnPropertyChanged(nameof(NeedsComponentInstall));
        OnPropertyChanged(nameof(CanRun));
    }

    partial void OnInputFilePathChanged(string value)
    {
        OnPropertyChanged(nameof(HasInputFile));
        OnPropertyChanged(nameof(CanRun));
    }

    partial void OnAttenuationLimitDbChanged(double value) => OnPropertyChanged(nameof(AttenuationDisplay));
    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(CanRun));
    partial void OnIsInstallingComponentChanged(bool value) => OnPropertyChanged(nameof(CanRun));
    partial void OnOutputFilePathChanged(string? value) => OnPropertyChanged(nameof(HasOutputFile));
    partial void OnPlayingPreviewTagChanged(string value) => OnPropertyChanged(nameof(IsPlayingPreview));

    [RelayCommand]
    private void PickFile()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["AiAudio_PickFile"], MediaCategory.Auto);
        if (files.Length > 0)
            SetInputFile(files[0]);
    }

    public void SetInputFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;
        if (!LocalMediaConverterService.IsSupportedAudioFile(path) && !LocalMediaConverterService.IsSupportedVideoFile(path))
            return;

        StopPreview();
        InputFilePath = Path.GetFullPath(path);
        InputFileName = Path.GetFileName(InputFilePath);
        OutputFilePath = null;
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
        var loc = LocalizationService.Instance;

        try
        {
            var prog = new Progress<(double Percent, string Message)>(p =>
            {
                InstallProgressPercent = p.Percent;
                StatusText = p.Message;
            });

            var res = await _components.InstallAsync(OptionalComponentIds.DeepFilterNetCli, prog, forceReinstall: false, _cts.Token);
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
    private async Task RunDenoiseAsync()
    {
        if (!CanRun)
            return;

        if (!IsRequiredComponentInstalled)
        {
            await InstallRequiredComponentAsync();
            if (!IsRequiredComponentInstalled)
                return;
        }

        StopPreview();
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        IsRunning = true;
        ProgressPercent = 0;
        OutputFilePath = null;
        var loc = LocalizationService.Instance;

        try
        {
            var prog = new Progress<(double Percent, string Status)>(p =>
            {
                ProgressPercent = p.Percent;
                StatusText = p.Status;
            });

            var res = await _enhanceService.DenoiseAsync(new AudioEnhanceRequest
            {
                InputFilePath = InputFilePath,
                OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory,
                AttenuationLimitDb = AttenuationLimitDb,
                EnablePostFilter = EnablePostFilter,
                OutputFormat = SelectedOutputFormat,
                DuplicatePolicy = _settings.Current.DuplicatePolicy
            }, prog, _cts.Token);

            if (res.Success && !string.IsNullOrWhiteSpace(res.OutputFilePath))
            {
                OutputFilePath = res.OutputFilePath;
                StatusText = $"{Path.GetFileName(res.OutputFilePath)} · {ByteFormatter.FormatBytes(res.OutputSizeBytes)}";
                TransientNoticeRequested?.Invoke(this, (loc.Format("AiAudio_DoneNotice", Path.GetFileName(res.OutputFilePath)), false));
            }
            else
            {
                var err = loc[res.ErrorResourceKey ?? "AiAudio_Failed"];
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
    private void PlayBefore() => TogglePreview("before", InputFilePath);

    [RelayCommand]
    private void PlayAfter() => TogglePreview("after", OutputFilePath);

    [RelayCommand]
    private void StopPreview()
    {
        try
        {
            _previewPlayer?.Stop();
            _previewPlayer?.Close();
        }
        catch { }
        _previewPlayer = null;
        PlayingPreviewTag = string.Empty;
    }

    private void TogglePreview(string tag, string? path)
    {
        if (string.Equals(PlayingPreviewTag, tag, StringComparison.Ordinal))
        {
            StopPreview();
            return;
        }

        StopPreview();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        try
        {
            var player = new MediaPlayer();
            player.MediaEnded += (_, _) => Application.Current?.Dispatcher.BeginInvoke(StopPreview);
            player.MediaFailed += (_, _) => Application.Current?.Dispatcher.BeginInvoke(StopPreview);
            player.Open(new Uri(path, UriKind.Absolute));
            player.Play();
            _previewPlayer = player;
            PlayingPreviewTag = tag;
        }
        catch
        {
            StopPreview();
        }
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        if (HasOutputFile)
            _shell.OpenInExplorer(OutputFilePath);
    }

    [RelayCommand]
    private void CopyOutputFile()
    {
        if (HasOutputFile && !string.IsNullOrWhiteSpace(OutputFilePath))
        {
            _shell.CopyFilesToClipboard([OutputFilePath]);
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Action_FileCopied"], false));
        }
    }

    [RelayCommand]
    private void CancelWork()
    {
        try { _cts?.Cancel(); } catch { }
    }

    public void CancelForShutdown()
    {
        try { _cts?.Cancel(); } catch { }
        StopPreview();
    }
}
