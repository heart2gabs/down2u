using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed class HistoryItemViewModel
{
    public HistoryEntry Model { get; }
    public string Id => Model.Id;
    public string Title => Model.Title;
    public string Author => Model.Author;
    public string PlatformName => Model.PlatformName;
    public string Url => Model.Url;
    public string FilePath => Model.FilePath;
    public string? ThumbnailPath => Model.ThumbnailPath;
    public string Format => string.IsNullOrWhiteSpace(Model.Format) ? "—" : Model.Format;
    public string Resolution => string.IsNullOrWhiteSpace(Model.Resolution) ? "—" : Model.Resolution;
    public string SizeText => ByteFormatter.FormatBytes(Model.FileSizeBytes);
    public string DateText => Model.DownloadedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    public bool FileExists => !string.IsNullOrWhiteSpace(Model.FilePath) && File.Exists(Model.FilePath);
    public bool CanDragOut => FileExists;

    public HistoryItemViewModel(HistoryEntry model) => Model = model;
}

public sealed record FilterOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class HistoryViewModel : ObservableObject
{
    private readonly IHistoryRepository _historyRepo;
    private readonly ShellService _shell;
    private DateTime _lastRedownloadUtc = DateTime.MinValue;
    private string? _lastRedownloadUrl;

    public event EventHandler<string>? RedownloadRequested;

    public ObservableCollection<HistoryItemViewModel> Entries { get; } = [];
    public ObservableCollection<FilterOption> PlatformOptions { get; } = [];
    public ObservableCollection<FilterOption> FormatOptions { get; } = [];
    public ObservableCollection<FilterOption> SortOptions { get; } = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private FilterOption? _selectedPlatform;
    [ObservableProperty] private FilterOption? _selectedFormat;
    [ObservableProperty] private FilterOption? _selectedSort;
    [ObservableProperty] private bool _isEmpty = true;
    public bool HasEntries => !IsEmpty;

    partial void OnIsEmptyChanged(bool value) => OnPropertyChanged(nameof(HasEntries));

    public HistoryViewModel(IHistoryRepository historyRepo, ShellService shell)
    {
        _historyRepo = historyRepo;
        _shell = shell;
        BuildFilterOptions();
        LocalizationService.Instance.LanguageChanged += (_, _) => BuildFilterOptions();
    }

    private void BuildFilterOptions()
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
        foreach (var fmt in new[] { "MP4", "MKV", "WEBM", "MOV", "AVI", "MP3", "M4A", "FLAC", "WAV", "OPUS", "JPG", "PNG", "GIF" })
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

    partial void OnSearchQueryChanged(string value) => _ = RefreshAsync();
    partial void OnSelectedPlatformChanged(FilterOption? value) => _ = RefreshAsync();
    partial void OnSelectedFormatChanged(FilterOption? value) => _ = RefreshAsync();
    partial void OnSelectedSortChanged(FilterOption? value) => _ = RefreshAsync();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var rows = await _historyRepo.QueryAsync(
            search: SearchQuery,
            platformId: SelectedPlatform?.Value,
            format: SelectedFormat?.Value,
            sortBy: SelectedSort?.Value ?? "date_desc");

        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            Entries.Clear();
            foreach (var row in rows)
                Entries.Add(new HistoryItemViewModel(row));
            IsEmpty = Entries.Count == 0;
        });
    }

    [RelayCommand] private void OpenFile(HistoryItemViewModel? item) => _shell.OpenFile(item?.FilePath);
    [RelayCommand] private void OpenFolder(HistoryItemViewModel? item) => _shell.OpenInExplorer(item?.FilePath);
    [RelayCommand] private void CopyUrl(HistoryItemViewModel? item) => _shell.CopyTextSafely(item?.Url);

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
    private async Task DeleteEntryAsync(HistoryItemViewModel? item)
    {
        if (item is null) return;
        await _historyRepo.DeleteAsync(item.Id);
        Entries.Remove(item);
        IsEmpty = Entries.Count == 0;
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
        IsEmpty = true;
    }
}
