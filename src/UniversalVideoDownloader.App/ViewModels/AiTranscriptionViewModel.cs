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

public sealed partial class TranscriptionQueueItemViewModel : ObservableObject
{
    public string FilePath { get; }
    public string FileName { get; }

    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private string? _primaryOutputPath;

    public TranscriptionQueueItemViewModel(string filePath)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
    }
}

public sealed partial class AiTranscriptionViewModel : ObservableObject
{
    private readonly ILocalTranscriptionService _transcriptionService;
    private readonly IOptionalComponentManager _components;
    private readonly ISettingsService _settings;
    private readonly ShellService _shell;
    private CancellationTokenSource? _cts;

    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<TranscriptionQueueItemViewModel> QueueItems { get; } = [];
    public IReadOnlyList<WhisperModelSize> ModelSizes { get; } = Enum.GetValues<WhisperModelSize>();
    public ObservableCollection<FilterOption> LanguageOptions { get; } = [];

    [ObservableProperty] private WhisperModelSize _selectedModel = WhisperModelSize.Base;
    [ObservableProperty] private string _selectedLanguage = "auto";
    [ObservableProperty] private bool _translateToEnglish;
    [ObservableProperty] private bool _exportSrt = true;
    [ObservableProperty] private bool _exportVtt;
    [ObservableProperty] private bool _exportTxt = true;
    [ObservableProperty] private bool _embedSubtitlesInVideo;
    [ObservableProperty] private string _outputDirectory = string.Empty;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isInstallingComponent;
    [ObservableProperty] private double _installProgressPercent;
    [ObservableProperty] private double _overallProgressPercent;
    [ObservableProperty] private string _statusBannerText = string.Empty;
    [ObservableProperty] private bool _isRequiredComponentInstalled;
    [ObservableProperty] private string _missingComponentLabel = string.Empty;
    [ObservableProperty] private string _transcriptPreview = string.Empty;
    [ObservableProperty] private string? _lastOutputFilePath;

    public bool HasQueueItems => QueueItems.Count > 0;
    public bool CanStart => !IsRunning && !IsInstallingComponent && QueueItems.Count > 0 && (ExportSrt || ExportVtt || ExportTxt || EmbedSubtitlesInVideo);
    public bool NeedsComponentInstall => !IsRequiredComponentInstalled;
    public bool HasTranscriptPreview => !string.IsNullOrWhiteSpace(TranscriptPreview);
    public bool HasOutputFile => !string.IsNullOrWhiteSpace(LastOutputFilePath) && File.Exists(LastOutputFilePath);

    public AiTranscriptionViewModel(
        ILocalTranscriptionService transcriptionService,
        IOptionalComponentManager components,
        ISettingsService settings,
        ShellService shell)
    {
        _transcriptionService = transcriptionService;
        _components = components;
        _settings = settings;
        _shell = shell;

        ApplyDefaultsFromSettings();
        RebuildLanguageOptions();
        RefreshComponentReadiness();

        QueueItems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasQueueItems));
            OnPropertyChanged(nameof(CanStart));
        };

        _components.ComponentsChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(RefreshComponentReadiness);
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RebuildLanguageOptions();
            RefreshComponentReadiness();
        };
    }

    private void ApplyDefaultsFromSettings()
    {
        SelectedModel = _settings.Current.DefaultWhisperModel?.ToLowerInvariant() switch
        {
            "tiny" => WhisperModelSize.Tiny,
            "small" => WhisperModelSize.Small,
            "medium" => WhisperModelSize.Medium,
            _ => WhisperModelSize.Base
        };
        SelectedLanguage = string.IsNullOrWhiteSpace(_settings.Current.DefaultWhisperLanguage)
            ? "auto"
            : _settings.Current.DefaultWhisperLanguage;
    }

    private void RebuildLanguageOptions()
    {
        var current = SelectedLanguage;
        var loc = LocalizationService.Instance;
        LanguageOptions.Clear();
        LanguageOptions.Add(new("auto", loc["AiWhisper_LangAuto"]));
        LanguageOptions.Add(new("pt", "Português (pt)"));
        LanguageOptions.Add(new("en", "English (en)"));
        LanguageOptions.Add(new("es", "Español (es)"));
        LanguageOptions.Add(new("fr", "Français (fr)"));
        LanguageOptions.Add(new("de", "Deutsch (de)"));
        LanguageOptions.Add(new("it", "Italiano (it)"));
        LanguageOptions.Add(new("ja", "日本語 (ja)"));
        SelectedLanguage = string.IsNullOrWhiteSpace(current) ? "auto" : current;
    }

    public void RefreshComponentReadiness()
    {
        var modelId = OptionalComponentIds.ForWhisperModel(SelectedModel);
        var cliOk = _components.IsComponentReady(OptionalComponentIds.WhisperCli);
        var modelOk = _components.IsComponentReady(modelId);
        IsRequiredComponentInstalled = cliOk && modelOk;

        if (!IsRequiredComponentInstalled)
        {
            var desc = _components.GetDescriptor(modelId);
            var cliDesc = _components.GetDescriptor(OptionalComponentIds.WhisperCli);
            var totalBytes = (!cliOk ? (cliDesc?.EstimatedSizeBytes ?? 0) : 0) + (!modelOk ? (desc?.EstimatedSizeBytes ?? 0) : 0);
            MissingComponentLabel = LocalizationService.Instance.Format(
                "AiTool_InstallRequiredHint",
                desc?.DisplayName ?? modelId,
                ByteFormatter.FormatBytes(totalBytes));
        }
        else
        {
            MissingComponentLabel = string.Empty;
        }

        OnPropertyChanged(nameof(NeedsComponentInstall));
        OnPropertyChanged(nameof(CanStart));
    }

    partial void OnSelectedModelChanged(WhisperModelSize value) => RefreshComponentReadiness();
    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(CanStart));
    partial void OnIsInstallingComponentChanged(bool value) => OnPropertyChanged(nameof(CanStart));
    partial void OnExportSrtChanged(bool value) => OnPropertyChanged(nameof(CanStart));
    partial void OnExportVttChanged(bool value) => OnPropertyChanged(nameof(CanStart));
    partial void OnExportTxtChanged(bool value) => OnPropertyChanged(nameof(CanStart));
    partial void OnEmbedSubtitlesInVideoChanged(bool value) => OnPropertyChanged(nameof(CanStart));
    partial void OnTranscriptPreviewChanged(string value) => OnPropertyChanged(nameof(HasTranscriptPreview));
    partial void OnLastOutputFilePathChanged(string? value) => OnPropertyChanged(nameof(HasOutputFile));

    [RelayCommand]
    private void PickMediaFiles()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["AiWhisper_PickFiles"], MediaCategory.Auto);
        AddFilePaths(files);
    }

    public void AddFilePaths(IEnumerable<string> paths)
    {
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw))
                continue;
            if (!LocalMediaConverterService.IsSupportedVideoFile(raw) && !LocalMediaConverterService.IsSupportedAudioFile(raw))
                continue;

            var full = Path.GetFullPath(raw);
            if (!QueueItems.Any(i => i.FilePath.Equals(full, StringComparison.OrdinalIgnoreCase)))
                QueueItems.Add(new TranscriptionQueueItemViewModel(full));
        }
    }

    [RelayCommand]
    private void RemoveItem(TranscriptionQueueItemViewModel? item)
    {
        if (item is not null && !IsRunning)
            QueueItems.Remove(item);
    }

    [RelayCommand]
    private void ClearQueue()
    {
        if (IsRunning) return;
        QueueItems.Clear();
        TranscriptPreview = string.Empty;
        StatusBannerText = string.Empty;
        LastOutputFilePath = null;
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
        var modelId = OptionalComponentIds.ForWhisperModel(SelectedModel);
        var loc = LocalizationService.Instance;

        try
        {
            var progress = new Progress<(double Percent, string Message)>(p =>
            {
                InstallProgressPercent = p.Percent;
                StatusBannerText = p.Message;
            });

            var res = await _components.InstallAsync(modelId, progress, forceReinstall: false, _cts.Token);
            RefreshComponentReadiness();
            if (res.Success)
            {
                StatusBannerText = loc["AiComp_InstallSuccess"];
                TransientNoticeRequested?.Invoke(this, (loc["AiComp_InstallSuccess"], false));
            }
            else
            {
                var err = loc[res.ErrorResourceKey ?? "AiComp_InstallFailed"];
                StatusBannerText = err;
                TransientNoticeRequested?.Invoke(this, (err, true));
            }
        }
        catch (OperationCanceledException)
        {
            StatusBannerText = loc["Status_Cancelled"];
        }
        finally
        {
            IsInstallingComponent = false;
        }
    }

    [RelayCommand]
    private async Task StartTranscriptionAsync()
    {
        if (!CanStart)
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
        OverallProgressPercent = 0;
        TranscriptPreview = string.Empty;
        LastOutputFilePath = null;
        var loc = LocalizationService.Instance;
        var completed = 0;
        var total = QueueItems.Count;

        try
        {
            for (var i = 0; i < total; i++)
            {
                _cts.Token.ThrowIfCancellationRequested();
                var item = QueueItems[i];
                item.IsCompleted = false;
                item.IsFailed = false;
                item.ProgressPercent = 0;
                item.StatusText = loc["AiTool_Processing"];
                StatusBannerText = $"{item.FileName} ({i + 1}/{total})";

                var itemIdx = i;
                var progress = new Progress<(double Percent, string Status)>(p =>
                {
                    item.ProgressPercent = p.Percent;
                    item.StatusText = p.Status;
                    OverallProgressPercent = ((itemIdx + p.Percent / 100.0) / total) * 100.0;
                });

                var req = new TranscriptionRequest
                {
                    InputFilePath = item.FilePath,
                    OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory,
                    ModelSize = SelectedModel,
                    Language = SelectedLanguage,
                    TranslateToEnglish = TranslateToEnglish,
                    ExportSrt = ExportSrt,
                    ExportVtt = ExportVtt,
                    ExportTxt = ExportTxt,
                    EmbedSubtitlesInVideo = EmbedSubtitlesInVideo,
                    ExecutionPreference = _settings.Current.AiExecutionPreference,
                    DuplicatePolicy = _settings.Current.DuplicatePolicy
                };

                var result = await _transcriptionService.TranscribeAsync(req, progress, _cts.Token);
                if (result.Success)
                {
                    completed++;
                    item.IsCompleted = true;
                    item.ProgressPercent = 100;
                    item.PrimaryOutputPath = result.SrtFilePath ?? result.VttFilePath ?? result.TxtFilePath ?? result.EmbeddedVideoPath;
                    item.StatusText = result.UsedCpuFallback ? loc["AiTool_DoneCpuFallback"] : loc["Status_Completed"];
                    LastOutputFilePath = item.PrimaryOutputPath;
                    if (!string.IsNullOrWhiteSpace(result.TranscriptText))
                        TranscriptPreview = result.TranscriptText;
                }
                else
                {
                    item.IsFailed = true;
                    item.StatusText = loc[result.ErrorResourceKey ?? "AiWhisper_Failed"];
                }
            }

            OverallProgressPercent = 100;
            var summary = loc.Format("AiWhisper_BatchDone", completed, total);
            StatusBannerText = summary;
            TransientNoticeRequested?.Invoke(this, (summary, completed == 0));
        }
        catch (OperationCanceledException)
        {
            StatusBannerText = loc["Status_Cancelled"];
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
    private void CopyTranscript()
    {
        if (HasTranscriptPreview)
        {
            _shell.CopyTextSafely(TranscriptPreview);
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["AiTool_TextCopied"], false));
        }
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        if (HasOutputFile)
            _shell.OpenInExplorer(LastOutputFilePath);
    }

    public void CancelForShutdown()
    {
        try { _cts?.Cancel(); } catch { }
    }
}
