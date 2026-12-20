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
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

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
    public bool IsImage => FileExists && LocalMediaConverterService.IsSupportedImageFile(FilePath);
    public bool IsVideo => FileExists && !IsImage && !Format.Equals("GIF", StringComparison.OrdinalIgnoreCase);
    public bool IsGif => FileExists && Format.Equals("GIF", StringComparison.OrdinalIgnoreCase);
    public bool HasOcrText => !string.IsNullOrWhiteSpace(Model.OcrText);
    public string? ThumbnailPath => !string.IsNullOrWhiteSpace(Model.ThumbnailPath) && File.Exists(Model.ThumbnailPath)
        ? Model.ThumbnailPath
        : (IsImage ? FilePath : null);
    public string? DraggableFilePath => FileExists ? FilePath : null;

    [ObservableProperty] private bool _isFavorite;
    public string FavoriteGlyph => IsFavorite ? "\uE735" : "\uE734";

    partial void OnIsFavoriteChanged(bool value)
    {
        Model.IsFavorite = value;
        OnPropertyChanged(nameof(FavoriteGlyph));
    }

    public CaptureGalleryItemViewModel(HistoryEntry model, bool fileExists)
    {
        Model = model;
        FileExists = fileExists;
        _isFavorite = model.IsFavorite;
    }
}

public sealed partial class CaptureHubViewModel : ObservableObject
{
    private readonly CaptureCoordinatorService _coordinator;
    private readonly IHistoryRepository _historyRepo;
    private readonly IRecycleBinService _recycleBin;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private CancellationTokenSource? _refreshCts;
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

    partial void OnSearchQueryChanged(string value) => _ = RefreshAsync(160);

    partial void OnSelectedFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterScreenshots));
        OnPropertyChanged(nameof(IsFilterRecordings));
        OnPropertyChanged(nameof(IsFilterGifs));
        OnPropertyChanged(nameof(IsFilterFavorites));
        _ = RefreshAsync();
    }

    [RelayCommand]
    private void SelectFilter(string filter)
    {
        if (!string.IsNullOrWhiteSpace(filter))
            SelectedFilter = filter.Trim().ToLowerInvariant();
    }

    [RelayCommand]
    public async Task RefreshAsync(int debounceMs = 0)
    {
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        var token = cts.Token;

        try
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, token).ConfigureAwait(false);

            CaptureKind? captureKind = SelectedFilter switch
            {
                "screenshots" => CaptureKind.Screenshot,
                "recordings" => CaptureKind.ScreenRecording,
                "gifs" => CaptureKind.ScreenGif,
                _ => null
            };
            var favOnly = SelectedFilter == "favorites";

            var entries = await _historyRepo.QueryCapturesFilteredAsync(
                search: SearchQuery,
                platformId: null,
                format: null,
                mediaKind: null,
                operationType: HistoryOperationType.Capture,
                captureKind: captureKind,
                favoritesOnly: favOnly,
                sortBy: "date_desc",
                limit: 120,
                cancellationToken: token).ConfigureAwait(false);

            // Include scrolling screenshots under "screenshots" filter as well
            if (SelectedFilter == "screenshots")
            {
                var scrollEntries = await _historyRepo.QueryCapturesFilteredAsync(
                    search: SearchQuery,
                    platformId: null,
                    format: null,
                    mediaKind: null,
                    operationType: HistoryOperationType.Capture,
                    captureKind: CaptureKind.ScrollingScreenshot,
                    favoritesOnly: false,
                    sortBy: "date_desc",
                    limit: 60,
                    cancellationToken: token).ConfigureAwait(false);

                entries = entries.Concat(scrollEntries)
                    .OrderByDescending(e => e.DownloadedAtUtc)
                    .Take(120)
                    .ToList();
            }

            var vms = entries.Select(e => new CaptureGalleryItemViewModel(
                e,
                !string.IsNullOrWhiteSpace(e.FilePath) && File.Exists(e.FilePath))).ToList();

            if (token.IsCancellationRequested)
                return;

            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested)
                    return;

                Captures.Clear();
                foreach (var vm in vms)
                    Captures.Add(vm);
                IsEmpty = Captures.Count == 0;
                _hasLoadedOnce = true;
                _isDirty = false;
                UpdateSummary();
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

    private void UpdateSummary()
    {
        if (Captures.Count == 0)
        {
            SummaryText = string.Empty;
            return;
        }

        var totalBytes = Captures.Sum(c => Math.Max(0, c.Model.FileSizeBytes));
        SummaryText = LocalizationService.Instance.Format(
            "History_SummaryFormat",
            Captures.Count,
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
    [RelayCommand] private void OpenCapturesFolder() => _shell.OpenDirectory(_settingsService.Current.Capture?.CaptureOutputDirectory);
    [RelayCommand] private void OpenCaptureSettings() => OpenCaptureSettingsRequested?.Invoke(this, EventArgs.Empty);

    // ==================== GALLERY ITEM ACTIONS ====================

    [RelayCommand]
    private void OpenItemExternal(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.FileExists) return;
        _shell.OpenFile(item.FilePath);
    }

    [RelayCommand]
    private async Task EditItemAsync(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.IsImage) return;
        await _coordinator.EditImageFileAsync(item.FilePath);
    }

    [RelayCommand]
    private void CopyItem(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.FileExists) return;
        if (item.IsImage)
        {
            var bmp = CaptureBitmapHelper.FileToFrozenBitmapSource(item.FilePath);
            if (bmp is not null)
                CaptureBitmapHelper.CopyBitmapToClipboard(bmp, item.FilePath);
            else
                _shell.CopyFileToClipboard(item.FilePath);
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Capture_CopiedNotice"], false));
        }
        else
        {
            _shell.CopyFileToClipboard(item.FilePath);
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Notice_FileCopied"], false));
        }
    }

    [RelayCommand]
    private void PinItem(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.IsImage) return;
        _coordinator.PinImageFile(item.FilePath);
    }

    [RelayCommand]
    private async Task OcrItemAsync(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.IsImage) return;
        await _coordinator.RunOcrOnImageFileAsync(item.FilePath);
    }

    [RelayCommand]
    private void SendToBeautiful(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.IsImage) return;
        SendToBeautifulRequested?.Invoke(this, item.FilePath);
    }

    [RelayCommand]
    private void SendToConverter(CaptureGalleryItemViewModel? item)
    {
        if (item is null || !item.FileExists) return;
        SendToConverterRequested?.Invoke(this, item.FilePath);
    }

    [RelayCommand]
    private void OpenItemFolder(CaptureGalleryItemViewModel? item)
    {
        if (item is null) return;
        _shell.OpenInExplorer(item.FilePath);
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync(CaptureGalleryItemViewModel? item)
    {
        if (item is null) return;
        item.IsFavorite = !item.IsFavorite;
        await _historyRepo.SetFavoriteAsync(item.Id, item.IsFavorite);
        if (SelectedFilter == "favorites" && !item.IsFavorite)
            await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteItemToRecycleBinAsync(CaptureGalleryItemViewModel? item)
    {
        if (item is null) return;
        var loc = LocalizationService.Instance;
        if (item.FileExists)
            _recycleBin.MoveToRecycleBin(item.FilePath);
        await _historyRepo.DeleteAsync(item.Id);
        Captures.Remove(item);
        IsEmpty = Captures.Count == 0;
        UpdateSummary();
        TransientNoticeRequested?.Invoke(this, (loc["History_DeletedToRecycleBin"], false));
    }
}
