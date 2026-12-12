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

namespace UniversalVideoDownloader.App.ViewModels;

public sealed class BatchRenameRowViewModel
{
    public BatchRenamePreviewItem Model { get; }
    public string OriginalFileName => Model.OriginalFileName;
    public string ProposedFileName => Model.ProposedFileName;
    public bool HasChanged => Model.HasChanged;
    public bool HasConflict => Model.HasConflict || !string.IsNullOrWhiteSpace(Model.ErrorCode);
    public string StatusLabel
    {
        get
        {
            var loc = LocalizationService.Instance;
            if (!string.IsNullOrWhiteSpace(Model.ErrorCode))
            {
                return Model.ErrorCode switch
                {
                    "InvalidRegex" => loc["Tools_RenameErrRegex"],
                    "RegexTimeout" => loc["Tools_RenameErrTimeout"],
                    _ => loc["Tools_RenameErrConflict"]
                };
            }
            return Model.HasChanged ? loc["Tools_RenameStatusReady"] : loc["Tools_RenameStatusUnchanged"];
        }
    }

    public BatchRenameRowViewModel(BatchRenamePreviewItem model)
    {
        Model = model;
    }
}

public sealed partial class BatchRenameViewModel : ObservableObject
{
    private readonly IBatchRenameService _renameService;
    private readonly ShellService _shell;
    private readonly List<string> _filePaths = [];
    private CancellationTokenSource? _previewCts;
    private IReadOnlyList<BatchRenamePreviewItem> _lastPreview = [];

    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<BatchRenameRowViewModel> PreviewRows { get; } = [];
    public IReadOnlyList<BatchRenameCaseMode> CaseModes { get; } = Enum.GetValues<BatchRenameCaseMode>();
    public IReadOnlyList<string> AvailableTokens { get; } =
        ["{name}", "{index}", "{date}", "{width}x{height}", "{artist}", "{album}", "{ext}"];

    [ObservableProperty] private string _pattern = "{name}";
    [ObservableProperty] private string _prefix = string.Empty;
    [ObservableProperty] private string _suffix = string.Empty;
    [ObservableProperty] private string _findText = string.Empty;
    [ObservableProperty] private string _replaceText = string.Empty;
    [ObservableProperty] private bool _useRegex;
    [ObservableProperty] private bool _caseSensitiveFind;
    [ObservableProperty] private BatchRenameCaseMode _selectedCaseMode = BatchRenameCaseMode.KeepOriginal;
    [ObservableProperty] private int _startIndex = 1;
    [ObservableProperty] private int _indexPadding = 2;
    [ObservableProperty] private string _regexValidationError = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private int _changedCount;
    [ObservableProperty] private int _conflictCount;
    [ObservableProperty] private string _summaryText = string.Empty;

    public bool HasFiles => _filePaths.Count > 0;
    public bool CanApplyRename => !IsBusy && HasFiles && ChangedCount > 0 && ConflictCount == 0 && string.IsNullOrEmpty(RegexValidationError);
    public bool CanUndo => !IsBusy && _renameService.CanUndo;

    public BatchRenameViewModel(IBatchRenameService renameService, ShellService shell)
    {
        _renameService = renameService;
        _shell = shell;
        LocalizationService.Instance.LanguageChanged += (_, _) => _ = RefreshPreviewAsync();
    }

    partial void OnPatternChanged(string value) => _ = RefreshPreviewAsync();
    partial void OnPrefixChanged(string value) => _ = RefreshPreviewAsync();
    partial void OnSuffixChanged(string value) => _ = RefreshPreviewAsync();
    partial void OnFindTextChanged(string value) => _ = RefreshPreviewAsync();
    partial void OnReplaceTextChanged(string value) => _ = RefreshPreviewAsync();
    partial void OnUseRegexChanged(bool value) => _ = RefreshPreviewAsync();
    partial void OnCaseSensitiveFindChanged(bool value) => _ = RefreshPreviewAsync();
    partial void OnSelectedCaseModeChanged(BatchRenameCaseMode value) => _ = RefreshPreviewAsync();
    partial void OnStartIndexChanged(int value) => _ = RefreshPreviewAsync();
    partial void OnIndexPaddingChanged(int value) => _ = RefreshPreviewAsync();
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanApplyRename));
        OnPropertyChanged(nameof(CanUndo));
    }

    [RelayCommand]
    private async Task AddFilesAsync()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["Tools_RenameAddFiles"], MediaCategory.Auto);
        if (files.Length > 0)
            await AddPathsAsync(files);
    }

    [RelayCommand]
    private async Task AddFolderAsync()
    {
        var folder = _shell.PickFolder(null, LocalizationService.Instance["Tools_RenameAddFolder"]);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return;

        var files = Directory.GetFiles(folder).Take(500).ToList();
        if (files.Count > 0)
            await AddPathsAsync(files);
    }

    public async Task AddPathsAsync(IEnumerable<string> paths)
    {
        var addedAny = false;
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (File.Exists(raw))
            {
                var full = Path.GetFullPath(raw);
                if (!_filePaths.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    _filePaths.Add(full);
                    addedAny = true;
                }
            }
            else if (Directory.Exists(raw))
            {
                foreach (var f in Directory.GetFiles(raw).Take(500))
                {
                    var full = Path.GetFullPath(f);
                    if (!_filePaths.Contains(full, StringComparer.OrdinalIgnoreCase))
                    {
                        _filePaths.Add(full);
                        addedAny = true;
                    }
                }
            }
        }

        if (addedAny)
        {
            OnPropertyChanged(nameof(HasFiles));
            await RefreshPreviewAsync();
        }
    }

    [RelayCommand]
    private void ClearFiles()
    {
        _filePaths.Clear();
        PreviewRows.Clear();
        _lastPreview = [];
        ChangedCount = 0;
        ConflictCount = 0;
        SummaryText = string.Empty;
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(CanApplyRename));
    }

    [RelayCommand]
    private void InsertToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return;
        Pattern = string.IsNullOrWhiteSpace(Pattern) ? token : $"{Pattern}_{token}";
    }

    private async Task RefreshPreviewAsync()
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _previewCts = cts;

        if (UseRegex && !string.IsNullOrEmpty(FindText))
        {
            var (valid, err) = BatchRenameEngine.ValidateRegex(FindText, CaseSensitiveFind);
            RegexValidationError = valid ? string.Empty : (err ?? LocalizationService.Instance["Tools_RenameErrRegex"]);
        }
        else
        {
            RegexValidationError = string.Empty;
        }

        if (_filePaths.Count == 0)
        {
            PreviewRows.Clear();
            _lastPreview = [];
            ChangedCount = 0;
            ConflictCount = 0;
            SummaryText = string.Empty;
            OnPropertyChanged(nameof(CanApplyRename));
            return;
        }

        var opts = new BatchRenameOptions
        {
            Pattern = Pattern,
            Prefix = Prefix,
            Suffix = Suffix,
            FindText = FindText,
            ReplaceText = ReplaceText,
            UseRegex = UseRegex,
            CaseSensitiveFind = CaseSensitiveFind,
            CaseMode = SelectedCaseMode,
            StartIndex = Math.Max(0, StartIndex),
            IndexPadding = Math.Clamp(IndexPadding, 1, 6)
        };

        try
        {
            var preview = await _renameService.BuildPreviewAsync(_filePaths.ToList(), opts, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_previewCts, cts))
                return;

            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                _lastPreview = preview;
                PreviewRows.Clear();
                foreach (var item in preview)
                    PreviewRows.Add(new BatchRenameRowViewModel(item));

                ChangedCount = preview.Count(p => p.HasChanged);
                ConflictCount = preview.Count(p => p.HasConflict || !string.IsNullOrWhiteSpace(p.ErrorCode));
                var loc = LocalizationService.Instance;
                SummaryText = ConflictCount > 0
                    ? loc.Format("Tools_RenameSummaryConflict", preview.Count, ChangedCount, ConflictCount)
                    : loc.Format("Tools_RenameSummary", preview.Count, ChangedCount);
                OnPropertyChanged(nameof(CanApplyRename));
                OnPropertyChanged(nameof(CanUndo));
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer rule keystroke
        }
    }

    [RelayCommand]
    private async Task ApplyRenameAsync()
    {
        if (!CanApplyRename)
            return;

        IsBusy = true;
        try
        {
            var result = await _renameService.ExecuteAsync(_lastPreview);
            var loc = LocalizationService.Instance;
            if (result.Success)
            {
                // Update tracked paths to the newly renamed files
                var map = result.AppliedMoves.ToDictionary(m => m.OldPath, m => m.NewPath, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < _filePaths.Count; i++)
                {
                    if (map.TryGetValue(_filePaths[i], out var updated))
                        _filePaths[i] = updated;
                }

                TransientNoticeRequested?.Invoke(this, (loc.Format("Tools_RenameDone", result.RenamedCount), false));
                await RefreshPreviewAsync();
            }
            else
            {
                TransientNoticeRequested?.Invoke(this, (result.ErrorMessage ?? loc["Error_Unknown"], true));
            }
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanUndo));
        }
    }

    [RelayCommand]
    private async Task UndoLastBatchAsync()
    {
        if (!CanUndo)
            return;

        IsBusy = true;
        try
        {
            var result = await _renameService.UndoLastBatchAsync();
            var loc = LocalizationService.Instance;
            if (result.Success)
            {
                var map = result.AppliedMoves.ToDictionary(m => m.OldPath, m => m.NewPath, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < _filePaths.Count; i++)
                {
                    if (map.TryGetValue(_filePaths[i], out var restored))
                        _filePaths[i] = restored;
                }

                TransientNoticeRequested?.Invoke(this, (loc.Format("Tools_RenameUndoDone", result.RenamedCount), false));
                await RefreshPreviewAsync();
            }
            else
            {
                TransientNoticeRequested?.Invoke(this, (result.ErrorMessage ?? loc["Error_Unknown"], true));
            }
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanUndo));
        }
    }
}
