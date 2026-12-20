using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

/// <summary>
/// Thread-safe, bounded LRU off-UI-thread thumbnail decoder so rendering dozens or hundreds of
/// screenshots in Capture Hub never blocks the WPF UI thread.
/// </summary>
internal static class CaptureGalleryThumbnailCache
{
    private const int MaxEntries = 180;
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (long LastWriteTicks, BitmapSource Bitmap, LinkedListNode<string> Node)> Cache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> Lru = new();
    private static readonly SemaphoreSlim DecodeGate = new(3, 3);

    public static BitmapSource? TryGetCached(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        lock (CacheLock)
        {
            if (Cache.TryGetValue(path, out var entry))
            {
                Lru.Remove(entry.Node);
                Lru.AddFirst(entry.Node);
                return entry.Bitmap;
            }
        }
        return null;
    }

    public static async Task<BitmapSource?> LoadAsync(string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || ct.IsCancellationRequested)
            return null;

        var cached = TryGetCached(path);
        if (cached is not null)
            return cached;

        await DecodeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            cached = TryGetCached(path);
            if (cached is not null)
                return cached;

            return await Task.Run<BitmapSource?>(() =>
            {
                if (ct.IsCancellationRequested || !File.Exists(path))
                    return null;

                var lastWrite = File.GetLastWriteTimeUtc(path).Ticks;
                lock (CacheLock)
                {
                    if (Cache.TryGetValue(path, out var existing) && existing.LastWriteTicks == lastWrite)
                    {
                        Lru.Remove(existing.Node);
                        Lru.AddFirst(existing.Node);
                        return existing.Bitmap;
                    }
                }

                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 320;
                    bmp.StreamSource = fs;
                    bmp.EndInit();
                    bmp.Freeze();

                    lock (CacheLock)
                    {
                        if (Cache.TryGetValue(path, out var old))
                        {
                            Lru.Remove(old.Node);
                            Cache.Remove(path);
                        }
                        else if (Cache.Count >= MaxEntries && Lru.Last is { } oldest)
                        {
                            Cache.Remove(oldest.Value);
                            Lru.RemoveLast();
                        }

                        var node = Lru.AddFirst(path);
                        Cache[path] = (lastWrite, bmp, node);
                    }

                    return bmp;
                }
                catch
                {
                    return null;
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            DecodeGate.Release();
        }
    }
}

public sealed partial class CaptureGalleryItemViewModel : ObservableObject, IDraggableFileItem
{
    public HistoryEntry Model { get; }
    public string Id => Model.Id;
    public string Title => Model.Title;
    public string FilePath => Model.FilePath;
    public string Format => string.IsNullOrWhiteSpace(Model.Format) ? "—" : Model.Format.ToUpperInvariant();
    public string Resolution => string.IsNullOrWhiteSpace(Model.Resolution) ? "—" : Model.Resolution;
    public string SizeText => ByteFormatter.FormatBytes(Model.FileSizeBytes);
    public string DateText => Model.DownloadedAtUtc.ToLocalTime().ToString("dd/MM HH:mm");
    public bool FileExists { get; }
    public bool IsImage { get; }
    public bool IsVideo { get; }
    public bool IsGif { get; }
    public bool HasOcrText => !string.IsNullOrWhiteSpace(Model.OcrText);
    public string? ThumbnailPath { get; }
    public string? DraggableFilePath => FileExists ? FilePath : null;

    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private BitmapSource? _thumbnailBitmap;
    public string FavoriteGlyph => IsFavorite ? "\uE735" : "\uE734";

    partial void OnIsFavoriteChanged(bool value)
    {
        Model.IsFavorite = value;
        OnPropertyChanged(nameof(FavoriteGlyph));
    }

    public CaptureGalleryItemViewModel(HistoryEntry model, bool fileExists, string? resolvedThumbnailPath)
    {
        Model = model;
        FileExists = fileExists;
        IsImage = fileExists && LocalMediaConverterService.IsSupportedImageFile(model.FilePath);
        IsGif = fileExists && Format.Equals("GIF", StringComparison.OrdinalIgnoreCase);
        IsVideo = fileExists && !IsImage && !IsGif;
        ThumbnailPath = resolvedThumbnailPath;
        _isFavorite = model.IsFavorite;
        _thumbnailBitmap = CaptureGalleryThumbnailCache.TryGetCached(resolvedThumbnailPath);
    }

    public async Task EnsureThumbnailLoadedAsync(CancellationToken ct)
    {
        if (ThumbnailBitmap is not null || string.IsNullOrWhiteSpace(ThumbnailPath))
            return;

        var bmp = await CaptureGalleryThumbnailCache.LoadAsync(ThumbnailPath, ct).ConfigureAwait(false);
        if (bmp is null || ct.IsCancellationRequested)
            return;

        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess())
        {
            ThumbnailBitmap = bmp;
        }
        else
        {
            _ = disp.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (!ct.IsCancellationRequested)
                    ThumbnailBitmap = bmp;
            });
        }
    }
}

public sealed partial class CaptureHubViewModel : ObservableObject
{
    private const int InitialPageSize = 24;
    private const int LoadMoreBatchSize = 24;

    private readonly CaptureCoordinatorService _coordinator;
    private readonly IHistoryRepository _historyRepo;
    private readonly IRecycleBinService _recycleBin;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;

    private CancellationTokenSource? _refreshCts;
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _thumbBatchCts;
    private List<CaptureGalleryItemViewModel> _allCaptures = [];
    private List<CaptureGalleryItemViewModel> _filteredCaptures = [];
    private bool _hasLoadedOnce;
    private bool _isDirty = true;

    public event EventHandler<string>? SendToConverterRequested;
    public event EventHandler<string>? SendToBeautifulRequested;
    public event EventHandler? OpenCaptureSettingsRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<CaptureGalleryItemViewModel> Captures { get; } = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedFilter = "all";
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private bool _isRecordingActive;
    [ObservableProperty] private bool _isRecordingPaused;
    [ObservableProperty] private string _summaryText = string.Empty;
    [ObservableProperty] private bool _hasMoreCaptures;

    public bool IsFilterAll => SelectedFilter == "all";
    public bool IsFilterScreenshots => SelectedFilter == "screenshots";
    public bool IsFilterRecordings => SelectedFilter == "recordings";
    public bool IsFilterGifs => SelectedFilter == "gifs";
    public bool IsFilterFavorites => SelectedFilter == "favorites";
    public bool HasCaptures => !IsEmpty;

    public string RegionShortcutLabel => GetHotkeyLabel(HotkeyAction.CaptureRegion, "PrintScreen");
    public string FullscreenShortcutLabel => GetHotkeyLabel(HotkeyAction.CaptureFullscreen, "Ctrl + PrintScreen");
    public string WindowShortcutLabel => GetHotkeyLabel(HotkeyAction.CaptureActiveWindow, "Alt + PrintScreen");
    public string RepeatShortcutLabel => GetHotkeyLabel(HotkeyAction.RepeatLastRegion, "Shift + PrintScreen");
    public string OcrShortcutLabel => GetHotkeyLabel(HotkeyAction.CaptureOcr, "Ctrl + Shift + X");
    public string ColorShortcutLabel => GetHotkeyLabel(HotkeyAction.ColorPicker, "Ctrl + Shift + C");
    public string RecordShortcutLabel => GetHotkeyLabel(HotkeyAction.RecordScreen, "Ctrl + Shift + R");
    public string PinClipboardShortcutLabel => GetHotkeyLabel(HotkeyAction.PinClipboard, "Ctrl + Alt + V");

    partial void OnIsEmptyChanged(bool value) => OnPropertyChanged(nameof(HasCaptures));

    public CaptureHubViewModel(
        CaptureCoordinatorService coordinator,
        IHistoryRepository historyRepo,
        IRecycleBinService recycleBin,
        ISettingsService settingsService,
        ShellService shell)
    {
        _coordinator = coordinator;
        _historyRepo = historyRepo;
        _recycleBin = recycleBin;
        _settingsService = settingsService;
        _shell = shell;

        _coordinator.RecordingStateChanged += (_, state) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                IsRecordingActive = state is RecordingState.Recording or RecordingState.Paused or RecordingState.Countdown;
                IsRecordingPaused = state == RecordingState.Paused;
            });
        };

        _coordinator.HistoryRecorded += (_, _) =>
        {
            MarkDirty();
            _ = RefreshAsync();
        };

        _settingsService.SettingsChanged += (_, _) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(NotifyShortcutLabelsChanged);
        };

        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                UpdateSummary();
                NotifyShortcutLabelsChanged();
            });
        };
    }

    private string GetHotkeyLabel(HotkeyAction action, string fallback)
    {
        var binding = _settingsService.Current.Capture?.CaptureHotkeys?.FirstOrDefault(h => h.Action == action);
        if (binding is null || !binding.Enabled)
            return fallback;
        var formatted = HotkeyParser.FormatBinding(binding);
        return string.IsNullOrWhiteSpace(formatted) ? fallback : formatted;
    }

    private void NotifyShortcutLabelsChanged()
    {
        OnPropertyChanged(nameof(RegionShortcutLabel));
        OnPropertyChanged(nameof(FullscreenShortcutLabel));
        OnPropertyChanged(nameof(WindowShortcutLabel));
        OnPropertyChanged(nameof(RepeatShortcutLabel));
        OnPropertyChanged(nameof(OcrShortcutLabel));
        OnPropertyChanged(nameof(ColorShortcutLabel));
        OnPropertyChanged(nameof(RecordShortcutLabel));
        OnPropertyChanged(nameof(PinClipboardShortcutLabel));
    }

    public void MarkDirty() => _isDirty = true;

    public Task RefreshIfNeededAsync()
    {
        if (_hasLoadedOnce && !_isDirty)
            return Task.CompletedTask;
        return RefreshAsync();
    }

    partial void OnSearchQueryChanged(string value)
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _ = DebouncedApplyFilterAsync(cts.Token);
    }

    private async Task DebouncedApplyFilterAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(120, ct);
            if (!ct.IsCancellationRequested)
                ApplyFilterInMemory();
        }
        catch (OperationCanceledException) { }
    }

    partial void OnSelectedFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterScreenshots));
        OnPropertyChanged(nameof(IsFilterRecordings));
        OnPropertyChanged(nameof(IsFilterGifs));
        OnPropertyChanged(nameof(IsFilterFavorites));
        if (_hasLoadedOnce)
            ApplyFilterInMemory();
        else
            _ = RefreshAsync();
    }

    [RelayCommand]
    private void SelectFilter(string filter)
    {
        if (!string.IsNullOrWhiteSpace(filter))
            SelectedFilter = filter.Trim().ToLowerInvariant();
    }

    [RelayCommand]
    public void LoadMore()
    {
        if (Captures.Count >= _filteredCaptures.Count)
        {
            HasMoreCaptures = false;
            return;
        }

        var start = Captures.Count;
        var end = Math.Min(_filteredCaptures.Count, start + LoadMoreBatchSize);
        var newlyAdded = new List<CaptureGalleryItemViewModel>(end - start);

        for (var i = start; i < end; i++)
        {
            var vm = _filteredCaptures[i];
            Captures.Add(vm);
            newlyAdded.Add(vm);
        }

        HasMoreCaptures = Captures.Count < _filteredCaptures.Count;
        StartBackgroundThumbnails(newlyAdded, cancelPrevious: false);
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        var token = cts.Token;

        try
        {
            // Fetch all recent captures once in background and reuse existing VM instances (preserving decoded thumbnails)
            var entries = await _historyRepo.QueryCapturesFilteredAsync(
                search: null,
                platformId: null,
                format: null,
                mediaKind: null,
                operationType: HistoryOperationType.Capture,
                captureKind: null,
                favoritesOnly: false,
                sortBy: "date_desc",
                limit: 200,
                cancellationToken: token).ConfigureAwait(false);

            var existingById = _allCaptures.ToDictionary(c => c.Id, StringComparer.Ordinal);
            var built = await Task.Run(() =>
            {
                var list = new List<CaptureGalleryItemViewModel>(entries.Count);
                foreach (var e in entries)
                {
                    if (token.IsCancellationRequested)
                        break;

                    if (existingById.TryGetValue(e.Id, out var prev) &&
                        string.Equals(prev.FilePath, e.FilePath, StringComparison.OrdinalIgnoreCase) &&
                        prev.Model.FileSizeBytes == e.FileSizeBytes &&
                        string.Equals(prev.Model.OcrText, e.OcrText, StringComparison.Ordinal))
                    {
                        prev.IsFavorite = e.IsFavorite;
                        list.Add(prev);
                        continue;
                    }

                    var exists = !string.IsNullOrWhiteSpace(e.FilePath) && File.Exists(e.FilePath);
                    string? thumbPath = null;
                    if (!string.IsNullOrWhiteSpace(e.ThumbnailPath) && File.Exists(e.ThumbnailPath))
                        thumbPath = e.ThumbnailPath;
                    else if (exists && LocalMediaConverterService.IsSupportedImageFile(e.FilePath))
                        thumbPath = e.FilePath;

                    list.Add(new CaptureGalleryItemViewModel(e, exists, thumbPath));
                }
                return list;
            }, token).ConfigureAwait(false);

            if (token.IsCancellationRequested)
                return;

            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested)
                    return;

                _allCaptures = built;
                _hasLoadedOnce = true;
                _isDirty = false;
                ApplyFilterInMemory();
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer refresh
        }
        catch
        {
            // Non-fatal gallery refresh issue
        }
    }

    private void ApplyFilterInMemory()
    {
        var query = SearchQuery?.Trim() ?? string.Empty;
        var hasQuery = !string.IsNullOrEmpty(query);
        var filter = SelectedFilter;

        var filtered = new List<CaptureGalleryItemViewModel>(_allCaptures.Count);
        foreach (var item in _allCaptures)
        {
            var matchesFilter = filter switch
            {
                "screenshots" => item.Model.CaptureKind is CaptureKind.Screenshot or CaptureKind.ScrollingScreenshot || item.IsImage,
                "recordings" => item.Model.CaptureKind == CaptureKind.ScreenRecording || item.IsVideo,
                "gifs" => item.Model.CaptureKind == CaptureKind.ScreenGif || item.IsGif,
                "favorites" => item.IsFavorite,
                _ => true
            };
            if (!matchesFilter)
                continue;

            if (hasQuery)
            {
                var hitTitle = item.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
                var hitOcr = item.Model.OcrText?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
                var hitFormat = item.Format.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!hitTitle && !hitOcr && !hitFormat)
                    continue;
            }

            filtered.Add(item);
        }

        _filteredCaptures = filtered;

        var pageCount = Math.Min(InitialPageSize, _filteredCaptures.Count);
        var pageItems = _filteredCaptures.Take(pageCount).ToList();

        // Short-circuit if the visible page already matches item-for-item (0 visual churn!)
        if (Captures.Count == pageItems.Count &&
            Captures.Zip(pageItems, (a, b) => ReferenceEquals(a, b)).All(same => same))
        {
            IsEmpty = _filteredCaptures.Count == 0;
            HasMoreCaptures = Captures.Count < _filteredCaptures.Count;
            UpdateSummary();
            StartBackgroundThumbnails(pageItems, cancelPrevious: true);
            return;
        }

        Captures.Clear();
        foreach (var vm in pageItems)
            Captures.Add(vm);

        IsEmpty = _filteredCaptures.Count == 0;
        HasMoreCaptures = Captures.Count < _filteredCaptures.Count;
        UpdateSummary();
        StartBackgroundThumbnails(pageItems, cancelPrevious: true);
    }

    private void StartBackgroundThumbnails(IReadOnlyList<CaptureGalleryItemViewModel> items, bool cancelPrevious)
    {
        if (cancelPrevious)
        {
            _thumbBatchCts?.Cancel();
            _thumbBatchCts?.Dispose();
            _thumbBatchCts = new CancellationTokenSource();
        }
        else
        {
            _thumbBatchCts ??= new CancellationTokenSource();
        }

        var token = _thumbBatchCts.Token;
        var pending = items.Where(i => i.ThumbnailBitmap is null && !string.IsNullOrWhiteSpace(i.ThumbnailPath)).ToList();
        if (pending.Count == 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var tasks = pending.Select(i => i.EnsureThumbnailLoadedAsync(token));
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);
    }

    private void UpdateSummary()
    {
        if (_filteredCaptures.Count == 0)
        {
            SummaryText = string.Empty;
            return;
        }

        var totalBytes = _filteredCaptures.Sum(c => Math.Max(0, c.Model.FileSizeBytes));
        SummaryText = LocalizationService.Instance.Format(
            "History_SummaryFormat",
            _filteredCaptures.Count,
            ByteFormatter.FormatBytes(totalBytes));
    }

    // ==================== QUICK CAPTURE ACTIONS ====================

    [RelayCommand] private Task CaptureRegionAsync() => _coordinator.StartRegionCaptureAsync();
    [RelayCommand] private Task CaptureFullscreenAsync() => _coordinator.StartFullscreenCaptureAsync(allMonitors: false);
    [RelayCommand] private Task CaptureActiveWindowAsync() => _coordinator.StartActiveWindowCaptureAsync();
    [RelayCommand] private Task CaptureRepeatLastAsync() => _coordinator.StartRepeatLastRegionCaptureAsync();
    [RelayCommand] private Task CaptureDelayAsync(string secondsText) =>
        _coordinator.StartDelayedCaptureAsync(int.TryParse(secondsText, out var s) ? s : 3);
    [RelayCommand] private Task CaptureScrollingAsync() => _coordinator.StartScrollingCaptureAsync();
    [RelayCommand] private Task RecordScreenAsync() => _coordinator.StartScreenRecordingAsync();
    [RelayCommand] private Task CaptureOcrAsync() => _coordinator.StartInstantOcrAsync();
    [RelayCommand] private Task ColorPickerAsync() => _coordinator.StartColorPickerAsync();
    [RelayCommand] private Task EditFromClipboardAsync() => _coordinator.StartEditClipboardImageAsync();
    [RelayCommand] private void PinFromClipboard() => _coordinator.PinClipboardImage();
    [RelayCommand] private void TogglePauseRecording() => _coordinator.TogglePauseRecording();
    [RelayCommand] private Task StopRecordingAsync() => _coordinator.StopRecordingAsync();

    [RelayCommand]
    private void OpenCapturesFolder()
    {
        var dir = _settingsService.Current.Capture?.CaptureOutputDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            dir = AppSettings.GetDefaultCapturesFolder();
        _shell.OpenDirectory(dir);
    }

    [RelayCommand]
    private void OpenCaptureSettings() => OpenCaptureSettingsRequested?.Invoke(this, EventArgs.Empty);

    // ==================== GALLERY ITEM ACTIONS ====================

    [RelayCommand]
    private void OpenItemExternal(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.FileExists)
            return;
        _shell.OpenFile(item.FilePath);
    }

    [RelayCommand]
    private async Task EditItemAsync(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.IsImage)
            return;
        await _coordinator.EditImageFileAsync(item.FilePath);
    }

    [RelayCommand]
    private void CopyItem(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.FileExists)
            return;

        if (item.IsImage)
        {
            var bmp = CaptureBitmapHelper.FileToFrozenBitmapSource(item.FilePath);
            if (bmp is not null && CaptureBitmapHelper.CopyBitmapToClipboard(bmp, item.FilePath))
            {
                TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Capture_CopiedNotice"], false));
                return;
            }
        }

        if (_shell.CopyFileToClipboard(item.FilePath) > 0)
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Notice_FileCopied"], false));
    }

    [RelayCommand]
    private void PinItem(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.IsImage)
            return;
        _coordinator.PinImageFile(item.FilePath);
    }

    [RelayCommand]
    private async Task OcrItemAsync(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.IsImage)
            return;
        await _coordinator.RunOcrOnImageFileAsync(item.FilePath);
    }

    [RelayCommand]
    private void SendToBeautiful(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.IsImage)
            return;
        SendToBeautifulRequested?.Invoke(this, item.FilePath);
    }

    [RelayCommand]
    private void SendToConverter(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.FileExists)
            return;
        SendToConverterRequested?.Invoke(this, item.FilePath);
    }

    [RelayCommand]
    private void OpenItemFolder(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.FileExists)
            return;
        _shell.OpenInExplorer(item.FilePath);
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync(CaptureGalleryItemViewModel? item)
    {
        if (item is null)
            return;

        item.IsFavorite = !item.IsFavorite;
        await _historyRepo.SetFavoriteAsync(item.Id, item.IsFavorite);
        if (SelectedFilter == "favorites" && !item.IsFavorite)
            ApplyFilterInMemory();
    }

    [RelayCommand]
    private async Task DeleteItemToRecycleBinAsync(CaptureGalleryItemViewModel? item)
    {
        if (item is null)
            return;

        if (item.FileExists)
            _recycleBin.MoveToRecycleBin(item.FilePath);

        await _historyRepo.DeleteAsync(item.Id);
        _allCaptures.Remove(item);
        _filteredCaptures.Remove(item);
        Captures.Remove(item);
        IsEmpty = _filteredCaptures.Count == 0;
        HasMoreCaptures = Captures.Count < _filteredCaptures.Count;
        UpdateSummary();
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Capture_DeletedToRecycleBinNotice"], false));
    }
}
