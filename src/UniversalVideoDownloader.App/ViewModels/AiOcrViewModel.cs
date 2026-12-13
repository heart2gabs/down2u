using System.Collections.ObjectModel;
using System.IO;
using System.Text;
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

public sealed partial class OcrLanguageOptionViewModel : ObservableObject
{
    public string Code { get; }
    public string ComponentId { get; }
    public string Label { get; }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isInstalled;

    public OcrLanguageOptionViewModel(string code, string componentId, string label, bool isSelected = false)
    {
        Code = code;
        ComponentId = componentId;
        Label = label;
        _isSelected = isSelected;
    }
}

public sealed partial class AiOcrViewModel : ObservableObject
{
    private readonly ILocalOcrService _ocrService;
    private readonly IOptionalComponentManager _components;
    private readonly ShellService _shell;
    private CancellationTokenSource? _cts;

    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<OcrLanguageOptionViewModel> Languages { get; } = [];
    public ObservableCollection<string> SelectedImagePaths { get; } = [];

    [ObservableProperty] private string _selectedFileSummary = string.Empty;
    [ObservableProperty] private string _previewImagePath = string.Empty;
    [ObservableProperty] private string _extractedText = string.Empty;
    [ObservableProperty] private string _metricsText = string.Empty;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isInstallingComponent;
    [ObservableProperty] private double _installProgressPercent;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isRequiredReady;
    [ObservableProperty] private string _missingComponentLabel = string.Empty;

    public bool HasImages => SelectedImagePaths.Count > 0;
    public bool CanRun => !IsRunning && !IsInstallingComponent && HasImages && Languages.Any(l => l.IsSelected);
    public bool NeedsInstall => !IsRequiredReady;
    public bool HasExtractedText => !string.IsNullOrWhiteSpace(ExtractedText);
    public bool HasPreviewImage => !string.IsNullOrWhiteSpace(PreviewImagePath) && File.Exists(PreviewImagePath);

    public AiOcrViewModel(
        ILocalOcrService ocrService,
        IOptionalComponentManager components,
        ShellService shell)
    {
        _ocrService = ocrService;
        _components = components;
        _shell = shell;

        Languages.Add(new("por", OptionalComponentIds.OcrPor, "Português (por)", isSelected: true));
        Languages.Add(new("eng", OptionalComponentIds.OcrEng, "English (eng)", isSelected: true));
        Languages.Add(new("spa", OptionalComponentIds.OcrSpa, "Español (spa)"));
        Languages.Add(new("fra", OptionalComponentIds.OcrFra, "Français (fra)"));
        Languages.Add(new("deu", OptionalComponentIds.OcrDeu, "Deutsch (deu)"));
        Languages.Add(new("ita", OptionalComponentIds.OcrIta, "Italiano (ita)"));

        foreach (var lang in Languages)
        {
            lang.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(OcrLanguageOptionViewModel.IsSelected))
                    RefreshComponentReadiness();
            };
        }

        SelectedImagePaths.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasImages));
            OnPropertyChanged(nameof(CanRun));
            UpdateFileSummary();
        };

        RefreshComponentReadiness();

        _components.ComponentsChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(RefreshComponentReadiness);
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RefreshComponentReadiness();
            UpdateFileSummary();
        };
    }

    public void RefreshComponentReadiness()
    {
        var cliOk = _components.IsComponentReady(OptionalComponentIds.TesseractCli);
        long missingBytes = cliOk ? 0 : (_components.GetDescriptor(OptionalComponentIds.TesseractCli)?.EstimatedSizeBytes ?? 0);
        var missingNames = new List<string>();
        if (!cliOk) missingNames.Add("Tesseract 5.5");

        foreach (var lang in Languages)
        {
            lang.IsInstalled = _components.IsComponentReady(lang.ComponentId);
            if (lang.IsSelected && !lang.IsInstalled)
            {
                missingBytes += _components.GetDescriptor(lang.ComponentId)?.EstimatedSizeBytes ?? 0;
                missingNames.Add(lang.Code);
            }
        }

        IsRequiredReady = missingNames.Count == 0 && Languages.Any(l => l.IsSelected);
        MissingComponentLabel = missingNames.Count > 0
            ? LocalizationService.Instance.Format("AiTool_InstallRequiredHint", string.Join(" + ", missingNames), ByteFormatter.FormatBytes(missingBytes))
            : string.Empty;

        OnPropertyChanged(nameof(NeedsInstall));
        OnPropertyChanged(nameof(CanRun));
    }

    private void UpdateFileSummary()
    {
        if (SelectedImagePaths.Count == 0)
        {
            SelectedFileSummary = string.Empty;
            PreviewImagePath = string.Empty;
        }
        else if (SelectedImagePaths.Count == 1)
        {
            SelectedFileSummary = Path.GetFileName(SelectedImagePaths[0]);
            PreviewImagePath = SelectedImagePaths[0];
        }
        else
        {
            SelectedFileSummary = LocalizationService.Instance.Format("AiOcr_FilesSelected", SelectedImagePaths.Count);
            PreviewImagePath = SelectedImagePaths[0];
        }
    }

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(CanRun));
    partial void OnIsInstallingComponentChanged(bool value) => OnPropertyChanged(nameof(CanRun));
    partial void OnExtractedTextChanged(string value) => OnPropertyChanged(nameof(HasExtractedText));
    partial void OnPreviewImagePathChanged(string value) => OnPropertyChanged(nameof(HasPreviewImage));

    [RelayCommand]
    private void PickImages()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["AiOcr_PickImages"], MediaCategory.Image);
        SetImagePaths(files);
    }

    public void SetImagePaths(IEnumerable<string> paths)
    {
        var valid = paths
            .Where(p => LocalMediaConverterService.IsSupportedImageFile(p) && File.Exists(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (valid.Count == 0)
            return;

        SelectedImagePaths.Clear();
        foreach (var p in valid)
            SelectedImagePaths.Add(p);

        ExtractedText = string.Empty;
        MetricsText = string.Empty;
        StatusText = string.Empty;
    }

    [RelayCommand]
    private async Task InstallRequiredComponentsAsync()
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
            var needed = new List<string>();
            if (!_components.IsComponentReady(OptionalComponentIds.TesseractCli))
                needed.Add(OptionalComponentIds.TesseractCli);
            foreach (var lang in Languages.Where(l => l.IsSelected && !l.IsInstalled))
                needed.Add(lang.ComponentId);

            for (var i = 0; i < needed.Count; i++)
            {
                var idx = i;
                var total = Math.Max(1, needed.Count);
                var prog = new Progress<(double Percent, string Message)>(p =>
                {
                    InstallProgressPercent = ((idx + p.Percent / 100.0) / total) * 100.0;
                    StatusText = p.Message;
                });

                var res = await _components.InstallAsync(needed[i], prog, forceReinstall: false, _cts.Token);
                if (!res.Success)
                {
                    var err = loc[res.ErrorResourceKey ?? "AiComp_InstallFailed"];
                    StatusText = err;
                    TransientNoticeRequested?.Invoke(this, (err, true));
                    RefreshComponentReadiness();
                    return;
                }
            }

            RefreshComponentReadiness();
            StatusText = loc["AiComp_InstallSuccess"];
            TransientNoticeRequested?.Invoke(this, (loc["AiComp_InstallSuccess"], false));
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
    private async Task RunOcrAsync()
    {
        if (!CanRun)
            return;

        if (!IsRequiredReady)
        {
            await InstallRequiredComponentsAsync();
            if (!IsRequiredReady)
                return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        IsRunning = true;
        ExtractedText = string.Empty;
        MetricsText = string.Empty;
        var loc = LocalizationService.Instance;

        try
        {
            var langs = Languages.Where(l => l.IsSelected).Select(l => l.Code).ToList();
            var sb = new StringBuilder();
            var totalWords = 0;
            var totalChars = 0;

            for (var i = 0; i < SelectedImagePaths.Count; i++)
            {
                _cts.Token.ThrowIfCancellationRequested();
                var path = SelectedImagePaths[i];
                StatusText = $"{Path.GetFileName(path)} ({i + 1}/{SelectedImagePaths.Count})";

                var res = await _ocrService.ExtractTextAsync(new OcrRequest
                {
                    InputFilePath = path,
                    Languages = langs
                }, cancellationToken: _cts.Token);

                if (!res.Success)
                {
                    var err = loc[res.ErrorResourceKey ?? "AiOcr_Failed"];
                    StatusText = err;
                    TransientNoticeRequested?.Invoke(this, (err, true));
                    return;
                }

                if (SelectedImagePaths.Count > 1)
                {
                    if (sb.Length > 0) sb.AppendLine().AppendLine();
                    sb.AppendLine($"=== {Path.GetFileName(path)} ===");
                }

                sb.Append(res.ExtractedText);
                totalWords += res.WordCount;
                totalChars += res.CharacterCount;
            }

            ExtractedText = sb.ToString().Trim();
            MetricsText = loc.Format("AiOcr_MetricsFormat", totalWords, totalChars);
            StatusText = string.IsNullOrWhiteSpace(ExtractedText)
                ? loc["AiOcr_NoTextDetected"]
                : loc["Status_Completed"];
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
    private void CopyText()
    {
        if (HasExtractedText)
        {
            _shell.CopyTextSafely(ExtractedText);
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["AiTool_TextCopied"], false));
        }
    }

    [RelayCommand]
    private async Task ExportTxtAsync()
    {
        if (!HasExtractedText)
            return;

        var loc = LocalizationService.Instance;
        var defaultName = SelectedImagePaths.Count > 0
            ? $"{Path.GetFileNameWithoutExtension(SelectedImagePaths[0])}_ocr.txt"
            : "ocr-text.txt";

        var dest = _shell.PickSaveFile(loc["AiOcr_ExportTxt"], defaultName, "Text (*.txt)|*.txt");
        if (string.IsNullOrWhiteSpace(dest))
            return;

        await File.WriteAllTextAsync(dest, ExtractedText, new UTF8Encoding(false));
        TransientNoticeRequested?.Invoke(this, (loc.Format("AiOcr_ExportedNotice", Path.GetFileName(dest)), false));
    }

    [RelayCommand]
    private void CancelWork()
    {
        try { _cts?.Cancel(); } catch { }
    }

    public void CancelForShutdown()
    {
        try { _cts?.Cancel(); } catch { }
    }
}
