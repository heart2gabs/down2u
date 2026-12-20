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
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class HistoryItemViewModel : ObservableObject, IDraggableFileItem
{
    public HistoryEntry Model { get; }
    public string Id => Model.Id;
    public string Title => Model.Title;
    public string Author => Model.Author;
    public string PlatformName => Model.PlatformName;
    public string Url => Model.Url;
    public string FilePath => Model.FilePath;
    public string? ThumbnailPath => !string.IsNullOrWhiteSpace(Model.ThumbnailPath)
        ? Model.ThumbnailPath
        : (FileExists && LocalMediaConverterService.IsSupportedImageFile(Model.FilePath) ? Model.FilePath : null);
    public string Format => string.IsNullOrWhiteSpace(Model.Format) ? "—" : Model.Format;
    public string Resolution => string.IsNullOrWhiteSpace(Model.Resolution) ? "—" : Model.Resolution;
    public string SizeText => ByteFormatter.FormatBytes(Model.FileSizeBytes);
    public string DateText => Model.DownloadedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    public bool IsConversion => Model.OperationType == HistoryOperationType.Conversion;
    public bool IsCapture => Model.OperationType == HistoryOperationType.Capture;
    public bool HasOcrText => !string.IsNullOrWhiteSpace(Model.OcrText);
    public bool CanPinImage => FileExists && LocalMediaConverterService.IsSupportedImageFile(FilePath);
    public bool HasRedownloadUrl => !string.IsNullOrWhiteSpace(Model.Url);
    public bool FileExists { get; }
    public bool CanDragOut => FileExists;
    public bool CanSendToConverter => FileExists && LocalMediaConverterService.IsSupportedMediaFile(FilePath);
    public string? DraggableFilePath => FileExists ? FilePath : null;

    [ObservableProperty] private bool _isFavorite;
    public string FavoriteGlyph => IsFavorite ? "\uE735" : "\uE734";

    partial void OnIsFavoriteChanged(bool value)
    {
        Model.IsFavorite = value;
        OnPropertyChanged(nameof(FavoriteGlyph));
    }

    public HistoryItemViewModel(HistoryEntry model, bool fileExists)
    {
        Model = model;
        FileExists = fileExists;
        _isFavorite = model.IsFavorite;
    }
}

public sealed record FilterOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class HistoryViewModel : ObservableObject
{
    private readonly IHistoryRepository _historyRepo;
    private readonly IRecycleBinService _recycleBin;
    private readonly ShellService _shell;
    private DateTime _lastRedownloadUtc = DateTime.MinValue;
    private string? _lastRedownloadUrl;
    private CancellationTokenSource? _refreshCts;
    private bool _suppressFilterRefresh;
    private bool _hasLoadedOnce;
    private bool _isDirty = true;
    private List<HistoryItemViewModel> _selectedItems = [];

    public event EventHandler<string>? RedownloadRequested;
    public event EventHandler<IReadOnlyList<string>>? SendToConverterRequested;
    public event EventHandler<string>? InspectMediaRequested;
    public event EventHandler<string>? PinCaptureRequested;
    public event EventHandler<string>? EditCaptureRequested;
    public event EventHandler<(IReadOnlyList<string> Paths, int StartIndex)>? OpenMediaViewerRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<HistoryItemViewModel> Entries { get; } = [];
    public ObservableCollection<FilterOption> PlatformOptions { get; } = [];
    public ObservableCollection<FilterOption> FormatOptions { get; } = [];
    public ObservableCollection<FilterOption> SortOptions { get; } = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedCategoryFilter = "all";
    [ObservableProperty] private FilterOption? _selectedPlatform;
    [ObservableProperty] private FilterOption? _selectedFormat;
    [ObservableProperty] private FilterOption? _selectedSort;
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private string _summaryText = string.Empty;
    [ObservableProperty] private string _selectionBadgeText = string.Empty;

    public bool IsFilterAll => SelectedCategoryFilter == "all";
    public bool IsFilterVideo => SelectedCategoryFilter == "video";
    public bool IsFilterAudio => SelectedCategoryFilter == "audio";
    public bool IsFilterImage => SelectedCategoryFilter == "image";
    public bool IsFilterConversions => SelectedCategoryFilter == "conversions";
    public bool IsFilterScreenshots => SelectedCategoryFilter == "screenshots";
    public bool IsFilterRecordings => SelectedCategoryFilter == "recordings";
    public bool IsFilterGifs => SelectedCategoryFilter == "gifs";
    public bool IsFilterFavorites => SelectedCategoryFilter == "favorites";

    public bool HasEntries => !IsEmpty;
    public bool HasSelection => SelectedCount > 0;
    public bool HasMultiSelection => SelectedCount > 1;

    partial void OnIsEmptyChanged(bool value) => OnPropertyChanged(nameof(HasEntries));

    partial void OnSelectedCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasMultiSelection));
        SelectionBadgeText = value > 0
            ? LocalizationService.Instance.Format("History_SelectedCount", value)
            : string.Empty;
    }

    public HistoryViewModel(IHistoryRepository historyRepo, IRecycleBinService recycleBin, ShellService shell)
    {
        _historyRepo = historyRepo;
        _recycleBin = recycleBin;
        _shell = shell;
        BuildFilterOptions();
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            BuildFilterOptions();
            UpdateSummary();
            OnSelectedCountChanged(SelectedCount);
        };
    }

    public void UpdateSelectedItems(IEnumerable<HistoryItemViewModel> selected)
    {
        _selectedItems = selected.ToList();
        SelectedCount = _selectedItems.Count;
    }

    private void UpdateSummary()
    {
        if (Entries.Count == 0)
        {
            SummaryText = string.Empty;
            return;
        }

        var totalBytes = Entries.Sum(e => Math.Max(0, e.Model.FileSizeBytes));
        SummaryText = LocalizationService.Instance.Format(
            "History_SummaryFormat",
            Entries.Count,
            ByteFormatter.FormatBytes(totalBytes));
    }

    private void BuildFilterOptions()
    {
        _suppressFilterRefresh = true;
        try
        {
            var loc = LocalizationService.Instance;
            var prevPlat = SelectedPlatform?.Value ?? "all";
            var prevFmt = SelectedFormat?.Value ?? "all";
            var prevSort = SelectedSort?.Value ?? "date_desc";

            PlatformOptions.Clear();
            PlatformOptions.Add(new("all", loc["History_AllPlatforms"]));
            foreach (var p in PlatformRegistry.PriorityPlatforms)
                PlatformOptions.Add(new(p.Id, p.DisplayName));

            FormatOptions.Clear();
            FormatOptions.Add(new("all", loc["History_AllFormats"]));
            foreach (var fmt in new[] { "MP4", "MKV", "WEBM", "MOV", "AVI", "MP3", "M4A", "FLAC", "WAV", "OPUS", "JPG", "PNG", "WEBP", "AVIF", "HEIC", "GIF", "BMP", "TIFF", "ICO" })
                FormatOptions.Add(new(fmt, fmt));

            SortOptions.Clear();
            SortOptions.Add(new("date_desc", loc["History_SortNewest"]));
            SortOptions.Add(new("date_asc", loc["History_SortOldest"]));
            SortOptions.Add(new("title_asc", loc["History_SortTitle"]));
            SortOptions.Add(new("size_desc", loc["History_SortSize"]));

            SelectedPlatform = PlatformOptions.FirstOrDefault(o => o.Value == prevPlat) ?? PlatformOptions[0];
            SelectedFormat = FormatOptions.FirstOrDefault(o => o.Value == prevFmt) ?? FormatOptions[0];
            SelectedSort = SortOptions.FirstOrDefault(o => o.Value == prevSort) ?? SortOptions[0];
        }
        finally
        {
            _suppressFilterRefresh = false;
        }
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (!_suppressFilterRefresh)
            _ = RefreshDebouncedAsync(180);
    }

    partial void OnSelectedPlatformChanged(FilterOption? value)
    {
        if (!_suppressFilterRefresh)
            _ = RefreshAsync();
    }

    partial void OnSelectedFormatChanged(FilterOption? value)
    {
        if (!_suppressFilterRefresh)
            _ = RefreshAsync();
    }

    partial void OnSelectedCategoryFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterVideo));
        OnPropertyChanged(nameof(IsFilterAudio));
        OnPropertyChanged(nameof(IsFilterImage));
        OnPropertyChanged(nameof(IsFilterConversions));
        OnPropertyChanged(nameof(IsFilterScreenshots));
        OnPropertyChanged(nameof(IsFilterRecordings));
        OnPropertyChanged(nameof(IsFilterGifs));
        OnPropertyChanged(nameof(IsFilterFavorites));
        if (!_suppressFilterRefresh)
            _ = RefreshAsync();
    }

    [RelayCommand]
    private void SelectCategoryFilter(string filter)
    {
        if (!string.IsNullOrWhiteSpace(filter))
            SelectedCategoryFilter = filter.Trim().ToLowerInvariant();
    }

    partial void OnSelectedSortChanged(FilterOption? value)
    {
        if (!_suppressFilterRefresh)
            _ = RefreshAsync();
    }

    public void MarkDirty() => _isDirty = true;

    public Task RefreshIfNeededAsync()
    {
        if (_hasLoadedOnce && !_isDirty)
            return Task.CompletedTask;
        return RefreshAsync();
    }

    private Task RefreshDebouncedAsync(int delayMs) => RefreshInternalAsync(delayMs);

    [RelayCommand]
    public Task RefreshAsync() => RefreshInternalAsync(0);

    private (
        string? Search,
        string? PlatformId,
        string? Format,
        MediaKind? MediaKind,
        HistoryOperationType? OperationType,
        CaptureKind? CaptureKind,
        bool FavoritesOnly,
        string SortBy) CaptureCurrentFilterState()
    {
        var search = SearchQuery;
        var plat = SelectedPlatform?.Value;
        var fmt = SelectedFormat?.Value;
        var sort = SelectedSort?.Value ?? "date_desc";

        MediaKind? filterKind = SelectedCategoryFilter switch
        {
            "video" => MediaKind.Video,
            "audio" => MediaKind.Audio,
            "image" => MediaKind.Image,
            _ => null
        };
        HistoryOperationType? filterOp = SelectedCategoryFilter switch
        {
            "conversions" => HistoryOperationType.Conversion,
            "screenshots" or "recordings" or "gifs" => HistoryOperationType.Capture,
            _ => null
        };
        CaptureKind? filterCapture = SelectedCategoryFilter switch
        {
            "screenshots" => CaptureKind.Screenshot,
            "recordings" => CaptureKind.ScreenRecording,
            "gifs" => CaptureKind.ScreenGif,
            _ => null
        };
        var favoritesOnly = SelectedCategoryFilter == "favorites";
        return (search, plat, fmt, filterKind, filterOp, filterCapture, favoritesOnly, sort);
    }

    private async Task RefreshInternalAsync(int delayMs)
    {
        var previous = _refreshCts;
        var localCts = new CancellationTokenSource();
        _refreshCts = localCts;
        try { previous?.Cancel(); } catch { }
        try { previous?.Dispose(); } catch { }

        var ct = localCts.Token;
        try
        {
            if (delayMs > 0)
                await Task.Delay(delayMs, ct).ConfigureAwait(false);

            var filter = CaptureCurrentFilterState();

            var rows = await _historyRepo.QueryCapturesFilteredAsync(
                search: filter.Search,
                platformId: filter.PlatformId,
                format: filter.Format,
                mediaKind: filter.MediaKind,
                operationType: filter.OperationType,
                captureKind: filter.CaptureKind,
                favoritesOnly: filter.FavoritesOnly,
                sortBy: filter.SortBy,
                cancellationToken: ct).ConfigureAwait(false);

            // Check File.Exists off the UI thread so offline network paths never freeze scrolling (P2-11)
            var viewModels = await Task.Run(() =>
                rows.Select(row => new HistoryItemViewModel(
                    row,
                    !string.IsNullOrWhiteSpace(row.FilePath) && File.Exists(row.FilePath))).ToList(), ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested || !ReferenceEquals(_refreshCts, localCts))
                return;

            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(_refreshCts, localCts))
                    return;

                _hasLoadedOnce = true;
                _isDirty = false;

                var isUnchanged = Entries.Count == viewModels.Count;
                if (isUnchanged)
                {
                    for (var i = 0; i < viewModels.Count; i++)
                    {
                        var cur = Entries[i];
                        var next = viewModels[i];
                        if (!string.Equals(cur.Id, next.Id, StringComparison.Ordinal) ||
                            cur.IsFavorite != next.IsFavorite ||
                            cur.FileExists != next.FileExists ||
                            !string.Equals(cur.Title, next.Title, StringComparison.Ordinal))
                        {
                            isUnchanged = false;
                            break;
                        }
                    }
                }

                if (isUnchanged)
                    return;

                Entries.Clear();
                foreach (var vm in viewModels)
                    Entries.Add(vm);
                _selectedItems.Clear();
                SelectedCount = 0;
                IsEmpty = Entries.Count == 0;
                UpdateSummary();
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer filter/search query
        }
    }

    [RelayCommand] private void OpenFile(HistoryItemViewModel? item) => _shell.OpenFile(item?.FilePath);
    [RelayCommand] private void OpenFolder(HistoryItemViewModel? item) => _shell.OpenInExplorer(item?.FilePath);
    [RelayCommand] private void CopyUrl(HistoryItemViewModel? item) => _shell.CopyTextSafely(item?.Url);

    [RelayCommand]
    private void CopyFile(HistoryItemViewModel? item)
    {
        var targets = ResolveTargetItems(item)
            .Where(i => i.FileExists)
            .Select(i => i.FilePath)
            .ToList();

        var copied = _shell.CopyFilesToClipboard(targets);
        if (copied > 0)
        {
            var loc = LocalizationService.Instance;
            var msg = copied == 1
                ? loc["Notice_FileCopied"]
                : loc.Format("Notice_FilesCopied", copied);
            TransientNoticeRequested?.Invoke(this, (msg, false));
        }
    }

    [RelayCommand]
    private void SendToConverter(HistoryItemViewModel? item)
    {
        var paths = ResolveTargetItems(item)
            .Where(i => i.CanSendToConverter)
            .Select(i => i.FilePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (paths.Count > 0)
        {
            SendToConverterRequested?.Invoke(this, paths);
        }
    }

    [RelayCommand]
    private void InspectMedia(HistoryItemViewModel? item)
    {
        var target = item ?? _selectedItems.FirstOrDefault();
        if (target?.FileExists == true)
        {
            InspectMediaRequested?.Invoke(this, target.FilePath);
        }
    }

    [RelayCommand]
    private void ViewInViewer(HistoryItemViewModel? item)
    {
        var target = item ?? _selectedItems.FirstOrDefault();
        if (target?.FileExists != true)
            return;

        var paths = Entries.Where(e => e.FileExists).Select(e => e.FilePath).ToList();
        var idx = paths.FindIndex(p => string.Equals(p, target.FilePath, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) { paths = [target.FilePath]; idx = 0; }
        OpenMediaViewerRequested?.Invoke(this, (paths, idx));
    }

    [RelayCommand]
    private void Redownload(HistoryItemViewModel? item)
    {
        if (item is null) return;
        var now = DateTime.UtcNow;
        if (string.Equals(_lastRedownloadUrl, item.Url, StringComparison.OrdinalIgnoreCase) &&
            (now - _lastRedownloadUtc).TotalMilliseconds < 450)
        {
            return;
        }
        _lastRedownloadUrl = item.Url;
        _lastRedownloadUtc = now;
        RedownloadRequested?.Invoke(this, item.Url);
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync(HistoryItemViewModel? item)
    {
        if (item is null) return;
        var next = !item.IsFavorite;
        await _historyRepo.SetFavoriteAsync(item.Id, next);
        item.IsFavorite = next;
        if (SelectedCategoryFilter == "favorites" && !next)
        {
            Entries.Remove(item);
            IsEmpty = Entries.Count == 0;
            UpdateSummary();
        }
    }

    [RelayCommand]
    private void PinCapture(HistoryItemViewModel? item)
    {
        if (item?.CanPinImage == true)
            PinCaptureRequested?.Invoke(this, item.FilePath);
    }

    [RelayCommand]
    private void EditCapture(HistoryItemViewModel? item)
    {
        if (item?.CanPinImage == true)
            EditCaptureRequested?.Invoke(this, item.FilePath);
    }

    [RelayCommand]
    private async Task DeleteEntryAsync(HistoryItemViewModel? item)
    {
        if (item is null) return;
        await _historyRepo.DeleteAsync(item.Id);
        Entries.Remove(item);
        _selectedItems.Remove(item);
        SelectedCount = _selectedItems.Count;
        IsEmpty = Entries.Count == 0;
        UpdateSummary();
    }

    [RelayCommand]
    private async Task DeleteFileToRecycleBinAsync(HistoryItemViewModel? item)
    {
        if (item is null) return;
        var loc = LocalizationService.Instance;
        var confirm = MessageBox.Show(
            loc.Format("History_DeletePhysicalConfirm", Path.GetFileName(item.FilePath)),
            loc["History_DeletePhysicalTitle"],
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        var recycled = !item.FileExists || _recycleBin.MoveToRecycleBin(item.FilePath);
        if (!recycled)
        {
            TransientNoticeRequested?.Invoke(this, (loc["Error_PermissionDenied"], true));
            return;
        }

        await _historyRepo.DeleteAsync(item.Id);
        Entries.Remove(item);
        _selectedItems.Remove(item);
        SelectedCount = _selectedItems.Count;
        IsEmpty = Entries.Count == 0;
        UpdateSummary();
        TransientNoticeRequested?.Invoke(this, (loc["History_DeletedToRecycleBin"], false));
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (_selectedItems.Count == 0)
            return;

        var toDelete = _selectedItems.ToList();
        var loc = LocalizationService.Instance;
        if (toDelete.Count > 1)
        {
            var confirm = MessageBox.Show(
                loc.Format("History_DeleteSelectedConfirm", toDelete.Count),
                loc["History_DeleteSelected"],
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        await _historyRepo.DeleteBatchAsync(toDelete.Select(i => i.Id));
        foreach (var item in toDelete)
            Entries.Remove(item);

        _selectedItems.Clear();
        SelectedCount = 0;
        IsEmpty = Entries.Count == 0;
        UpdateSummary();
    }

    [RelayCommand]
    private async Task CleanMissingFilesAsync()
    {
        var loc = LocalizationService.Instance;
        // Stream every persisted page across the full history (no 2,000-row ceiling - BUG-022)
        var missingIds = await HistoryExporter.FindMissingFileIdsAsync(_historyRepo, pageSize: 500);

        if (missingIds.Count == 0)
        {
            TransientNoticeRequested?.Invoke(this, (loc["History_NoMissingFiles"], false));
            return;
        }

        var confirm = MessageBox.Show(
            loc.Format("History_CleanMissingConfirm", missingIds.Count),
            loc["History_CleanMissing"],
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        await _historyRepo.DeleteBatchAsync(missingIds);
        await RefreshAsync();
        TransientNoticeRequested?.Invoke(this, (loc.Format("History_CleanMissingDone", missingIds.Count), false));
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        if (Entries.Count == 0)
            return;

        var loc = LocalizationService.Instance;
        var dest = _shell.PickSaveFile(
            loc["History_ExportCsv"],
            $"down2u-history-{DateTime.Now:yyyy-MM-dd}.csv",
            "CSV (*.csv)|*.csv");
        if (string.IsNullOrWhiteSpace(dest))
            return;

        var filter = CaptureCurrentFilterState();
        var pages = _historyRepo.StreamAllFilteredPagesAsync(
            search: filter.Search,
            platformId: filter.PlatformId,
            format: filter.Format,
            mediaKind: filter.MediaKind,
            operationType: filter.OperationType,
            captureKind: filter.CaptureKind,
            favoritesOnly: filter.FavoritesOnly,
            sortBy: filter.SortBy,
            pageSize: 500);

        await ExportAtomicallyAsync(dest, stream => HistoryExporter.WriteCsvAsync(stream, pages));
    }

    [RelayCommand]
    private async Task ExportUrlsTxtAsync()
    {
        if (Entries.Count == 0)
            return;

        var loc = LocalizationService.Instance;
        var dest = _shell.PickSaveFile(
            loc["History_ExportTxt"],
            $"down2u-urls-{DateTime.Now:yyyy-MM-dd}.txt",
            "Text file (*.txt)|*.txt");
        if (string.IsNullOrWhiteSpace(dest))
            return;

        var filter = CaptureCurrentFilterState();
        var pages = _historyRepo.StreamAllFilteredPagesAsync(
            search: filter.Search,
            platformId: filter.PlatformId,
            format: filter.Format,
            mediaKind: filter.MediaKind,
            operationType: filter.OperationType,
            captureKind: filter.CaptureKind,
            favoritesOnly: filter.FavoritesOnly,
            sortBy: filter.SortBy,
            pageSize: 500);

        await ExportAtomicallyAsync(dest, stream => HistoryExporter.WriteUrlListAsync(stream, pages));
    }

    [RelayCommand]
    private async Task ExportJsonAsync()
    {
        // Full history export honors its label ("Export full history (.json)") across all rows regardless of page/filter caps (BUG-022)
        if (Entries.Count == 0 && await _historyRepo.CountAllFilteredAsync() == 0)
            return;

        var loc = LocalizationService.Instance;
        var dest = _shell.PickSaveFile(
            loc["History_ExportJson"],
            $"down2u-history-{DateTime.Now:yyyy-MM-dd}.json",
            "JSON (*.json)|*.json");
        if (string.IsNullOrWhiteSpace(dest))
            return;

        var pages = _historyRepo.StreamAllFilteredPagesAsync(sortBy: "date_desc", pageSize: 500);
        await ExportAtomicallyAsync(dest, stream => HistoryExporter.WriteJsonAsync(stream, pages));
    }

    private async Task ExportAtomicallyAsync(string destinationPath, Func<Stream, Task<int>> writeAction)
    {
        var loc = LocalizationService.Instance;
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tempPath = Path.Combine(
            string.IsNullOrWhiteSpace(dir) ? Path.GetTempPath() : dir,
            $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 16384, useAsync: true))
            {
                await writeAction(fs).ConfigureAwait(false);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            TransientNoticeRequested?.Invoke(this, (loc.Format("History_ExportSuccess", Path.GetFileName(destinationPath)), false));
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            TransientNoticeRequested?.Invoke(this, (loc["Error_PermissionDenied"], true));
        }
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        if (Entries.Count == 0) return;

        var loc = LocalizationService.Instance;
        var confirm = MessageBox.Show(
            loc["History_ClearConfirm"],
            loc["History_ClearAll"],
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        await _historyRepo.ClearAsync();
        Entries.Clear();
        _selectedItems.Clear();
        SelectedCount = 0;
        IsEmpty = true;
        UpdateSummary();
    }

    private List<HistoryItemViewModel> ResolveTargetItems(HistoryItemViewModel? item)
    {
        if (item is null)
            return _selectedItems.ToList();

        if (_selectedItems.Count > 1 && _selectedItems.Contains(item))
            return _selectedItems.ToList();

        return [item];
    }
}
