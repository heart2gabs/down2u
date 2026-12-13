using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class BookmarkItemViewModel : ObservableObject
{
    public BookmarkItem Model { get; }
    public string Id => Model.Id;
    public string Url => Model.Url;
    public string Title => string.IsNullOrWhiteSpace(Model.Title) ? Model.Url : Model.Title;
    public string PlatformName => Model.PlatformName;
    public string FolderTag => Model.FolderTag;
    public string Notes => Model.Notes;
    public bool HasFolderTag => !string.IsNullOrWhiteSpace(Model.FolderTag);
    public bool HasNotes => !string.IsNullOrWhiteSpace(Model.Notes);
    public string DateText => Model.CreatedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isAlreadyDownloaded;
    [ObservableProperty] private string _downloadedBadgeText = string.Empty;

    public BookmarkItemViewModel(BookmarkItem model)
    {
        Model = model;
    }
}

public sealed partial class BookmarksViewModel : ObservableObject
{
    private readonly IBookmarksRepository _repo;
    private readonly IHistoryRepository _historyRepo;
    private readonly IDownloadManager _downloadManager;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private bool _suppressFilterRefresh;
    private int _refreshVersion;

    public event EventHandler<string>? OpenInHomeRequested;
    public event EventHandler<(string Url, string Title)>? ScheduleBookmarkRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<BookmarkItemViewModel> Items { get; } = [];
    public ObservableCollection<string> FolderTags { get; } = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string? _selectedFolderTag = "all";
    [ObservableProperty] private string _newUrl = string.Empty;
    [ObservableProperty] private string _newTitle = string.Empty;
    [ObservableProperty] private string _newFolderTag = string.Empty;
    [ObservableProperty] private string _newNotes = string.Empty;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private int _selectedCount;

    public bool IsEmpty => Items.Count == 0;
    public bool HasSelection => SelectedCount > 0;

    public BookmarksViewModel(
        IBookmarksRepository repo,
        IHistoryRepository historyRepo,
        IDownloadManager downloadManager,
        ISettingsService settingsService,
        ShellService shell)
    {
        _repo = repo;
        _historyRepo = historyRepo;
        _downloadManager = downloadManager;
        _settingsService = settingsService;
        _shell = shell;
    }

    public async Task RefreshAsync()
    {
        var version = Interlocked.Increment(ref _refreshVersion);
        await RunOnUiAsync(() => IsLoading = true).ConfigureAwait(false);
        try
        {
            var currentTag = SelectedFolderTag;
            var currentQuery = SearchQuery;
            var tagFilter = string.IsNullOrWhiteSpace(currentTag) ||
                            string.Equals(currentTag, "all", StringComparison.OrdinalIgnoreCase)
                ? null
                : currentTag;

            var rows = await _repo.QueryAsync(currentQuery, tagFilter, limit: 500).ConfigureAwait(false);
            var tags = await _repo.GetFolderTagsAsync().ConfigureAwait(false);

            var dupInputs = rows.Select(r => (r.Id, (string?)r.Url, (string?)null, (string?)r.PlatformId)).ToList();
            var duplicates = dupInputs.Count > 0
                ? await _historyRepo.FindDuplicatesBatchAsync(dupInputs).ConfigureAwait(false)
                : new Dictionary<string, HistoryEntry>();

            if (version != Volatile.Read(ref _refreshVersion))
                return;

            var loc = LocalizationService.Instance;
            var desiredTags = new List<string>(tags.Count + 1) { "all" };
            desiredTags.AddRange(tags);

            await RunOnUiAsync(() =>
            {
                if (version != Volatile.Read(ref _refreshVersion))
                    return;

                _suppressFilterRefresh = true;
                try
                {
                    Items.Clear();
                    foreach (var row in rows)
                    {
                        var vm = new BookmarkItemViewModel(row);
                        if (duplicates.TryGetValue(row.Id, out var hist))
                        {
                            vm.IsAlreadyDownloaded = true;
                            vm.DownloadedBadgeText = loc.Format("Bookmarks_AlreadyDownloaded", hist.DownloadedAtUtc.ToLocalTime().ToString("dd/MM/yyyy"));
                        }
                        vm.PropertyChanged += (_, e) =>
                        {
                            if (e.PropertyName == nameof(BookmarkItemViewModel.IsSelected))
                                UpdateSelectedCount();
                        };
                        Items.Add(vm);
                    }

                    var prevTag = SelectedFolderTag;
                    var tagsChanged = !FolderTags.SequenceEqual(desiredTags, StringComparer.Ordinal);
                    if (tagsChanged)
                    {
                        FolderTags.Clear();
                        foreach (var tag in desiredTags)
                            FolderTags.Add(tag);
                    }

                    var resolvedTag = FolderTags.FirstOrDefault(t => string.Equals(t, prevTag, StringComparison.OrdinalIgnoreCase)) ?? "all";
                    if (!string.Equals(SelectedFolderTag, resolvedTag, StringComparison.Ordinal))
                        SelectedFolderTag = resolvedTag;
                    else if (tagsChanged)
                        OnPropertyChanged(nameof(SelectedFolderTag));

                    UpdateSelectedCount();
                    OnPropertyChanged(nameof(IsEmpty));
                }
                finally
                {
                    _suppressFilterRefresh = false;
                }
            }).ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal bookmarks query error (e.g. during initial DB migration)
        }
        finally
        {
            if (version == Volatile.Read(ref _refreshVersion))
            {
                await RunOnUiAsync(() => IsLoading = false).ConfigureAwait(false);
            }
        }
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (_suppressFilterRefresh) return;
        _ = RefreshAsync();
    }

    partial void OnSelectedFolderTagChanged(string? value)
    {
        if (_suppressFilterRefresh || string.IsNullOrWhiteSpace(value)) return;
        _ = RefreshAsync();
    }

    private static Task RunOnUiAsync(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return disp.InvokeAsync(action).Task;
    }

    private void UpdateSelectedCount()
    {
        SelectedCount = Items.Count(i => i.IsSelected);
        OnPropertyChanged(nameof(HasSelection));
    }

    [RelayCommand]
    private async Task AddBookmarkAsync()
    {
        var loc = LocalizationService.Instance;
        var check = UrlValidator.Validate(NewUrl);
        if (!check.IsValid || check.NormalizedUri is null)
        {
            TransientNoticeRequested?.Invoke(this, (loc["Error_InvalidUrl"], true));
            return;
        }

        var uri = check.NormalizedUri;
        var platform = PlatformRegistry.Detect(uri);
        var existing = await _repo.FindByUrlAsync(uri.AbsoluteUri);
        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(NewTitle)) existing.Title = NewTitle.Trim();
            if (!string.IsNullOrWhiteSpace(NewFolderTag)) existing.FolderTag = NewFolderTag.Trim();
            if (!string.IsNullOrWhiteSpace(NewNotes)) existing.Notes = NewNotes.Trim();
            await _repo.UpsertAsync(existing);
        }
        else
        {
            await _repo.UpsertAsync(new BookmarkItem
            {
                Url = uri.AbsoluteUri,
                NormalizedUrl = UrlValidator.CanonicalizeUrlKey(uri),
                Title = string.IsNullOrWhiteSpace(NewTitle) ? uri.Host + uri.AbsolutePath : NewTitle.Trim(),
                PlatformId = platform.Id,
                PlatformName = platform.DisplayName,
                FolderTag = (NewFolderTag ?? string.Empty).Trim(),
                Notes = (NewNotes ?? string.Empty).Trim()
            });
        }

        NewUrl = string.Empty;
        NewTitle = string.Empty;
        NewNotes = string.Empty;
        await RefreshAsync();
        TransientNoticeRequested?.Invoke(this, (loc["Bookmarks_SavedNotice"], false));
    }

    [RelayCommand]
    private async Task DownloadNowAsync(BookmarkItemViewModel? item)
    {
        if (item is null) return;
        await EnqueueBookmarksAsync([item]);
    }

    [RelayCommand]
    private async Task DownloadSelectedAsync()
    {
        var selected = Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0) return;
        await EnqueueBookmarksAsync(selected);
    }

    private async Task EnqueueBookmarksAsync(IReadOnlyList<BookmarkItemViewModel> targets)
    {
        var s = _settingsService.Current;
        var requests = targets.Select(t => new DownloadRequest
        {
            Url = t.Url,
            Title = t.Title,
            PlatformId = t.Model.PlatformId,
            PlatformName = t.PlatformName,
            Mode = s.DefaultDownloadMode,
            VideoQuality = s.DefaultVideoQuality,
            VideoContainer = s.DefaultVideoContainer,
            AudioFormat = s.DefaultAudioFormat,
            AudioBitrate = s.DefaultAudioBitrate,
            OutputDirectory = s.OutputDirectory,
            OrganizeByPlatform = s.OrganizeByPlatform,
            FilenameTemplate = s.FilenameTemplate,
            DuplicatePolicy = s.DuplicatePolicy,
            SpeedLimitKbps = s.SpeedLimitKbps,
            HardwareAcceleration = s.HardwareAcceleration,
            NeedsPreAnalysis = true
        }).ToList();

        await _downloadManager.EnqueueBatchAsync(requests);
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance.Format("Bookmarks_EnqueuedNotice", requests.Count), false));
    }

    [RelayCommand]
    private void OpenInHome(BookmarkItemViewModel? item)
    {
        if (item is null) return;
        OpenInHomeRequested?.Invoke(this, item.Url);
    }

    [RelayCommand]
    private void ScheduleBookmark(BookmarkItemViewModel? item)
    {
        if (item is null) return;
        ScheduleBookmarkRequested?.Invoke(this, (item.Url, item.Title));
    }

    [RelayCommand]
    private void CopyUrl(BookmarkItemViewModel? item)
    {
        if (item is null) return;
        _shell.CopyTextSafely(item.Url);
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Action_LinkCopied"], false));
    }

    [RelayCommand]
    private async Task DeleteBookmarkAsync(BookmarkItemViewModel? item)
    {
        if (item is null) return;
        await _repo.DeleteAsync(item.Id);
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        var ids = Items.Where(i => i.IsSelected).Select(i => i.Id).ToList();
        if (ids.Count == 0) return;
        await _repo.DeleteBatchAsync(ids);
        await RefreshAsync();
    }

    [RelayCommand]
    private void ToggleSelectAll()
    {
        var selectAll = Items.Any(i => !i.IsSelected);
        foreach (var item in Items)
            item.IsSelected = selectAll;
        UpdateSelectedCount();
    }
}
