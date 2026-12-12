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

public sealed partial class DuplicateFileEntryViewModel : ObservableObject
{
    public DuplicateFileItem Model { get; }
    public string FilePath => Model.FilePath;
    public string FileName => Model.FileName;
    public string DirectoryPath => Model.DirectoryPath;
    public long FileSizeBytes => Model.FileSizeBytes;
    public string SizeText => ByteFormatter.FormatBytes(Model.FileSizeBytes);
    public string DateText => Model.LastWriteTimeUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    public string ResolutionText => Model.Width is > 0 && Model.Height is > 0 ? $"{Model.Width}×{Model.Height}" : string.Empty;
    public bool IsImage => LocalMediaConverterService.IsSupportedImageFile(FilePath);
    public string? ThumbnailPath => IsImage ? FilePath : null;
    public string SimilarityBadge => Model.SimilarityPercent < 100.0 ? $"{Model.SimilarityPercent:F0}%" : "100%";

    [ObservableProperty] private bool _isSelectedForRemoval;

    public DuplicateFileEntryViewModel(DuplicateFileItem model)
    {
        Model = model;
    }
}

public sealed partial class DuplicateGroupViewModel : ObservableObject
{
    public string GroupKey { get; }
    public DuplicateScanMode Mode { get; }
    public double SimilarityPercent { get; }
    public ObservableCollection<DuplicateFileEntryViewModel> Files { get; } = [];

    public string HeaderText
    {
        get
        {
            var loc = LocalizationService.Instance;
            var reclaim = Files.Count > 1
                ? ByteFormatter.FormatBytes(Files.Sum(f => f.FileSizeBytes) - Files.Max(f => f.FileSizeBytes))
                : "0 B";
            return Mode == DuplicateScanMode.SimilarImages
                ? loc.Format("Tools_DupGroupSimilarHeader", Files.Count, $"{SimilarityPercent:F0}%", reclaim)
                : loc.Format("Tools_DupGroupExactHeader", Files.Count, reclaim);
        }
    }

    public DuplicateGroupViewModel(DuplicateGroup group)
    {
        GroupKey = group.GroupKey;
        Mode = group.Mode;
        SimilarityPercent = group.SimilarityPercent;
        foreach (var f in group.Files)
            Files.Add(new DuplicateFileEntryViewModel(f));
    }

    public void RefreshHeader() => OnPropertyChanged(nameof(HeaderText));
}

public sealed partial class DuplicateFinderViewModel : ObservableObject
{
    private readonly IDuplicateFinderService _finderService;
    private readonly IRecycleBinService _recycleBin;
    private readonly ShellService _shell;
    private CancellationTokenSource? _scanCts;

    public event EventHandler<(IReadOnlyList<string> Paths, int StartIndex)>? OpenMediaViewerRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<string> SelectedFolders { get; } = [];
    public ObservableCollection<DuplicateGroupViewModel> Groups { get; } = [];
    public IReadOnlyList<DuplicateScanMode> ScanModes { get; } = Enum.GetValues<DuplicateScanMode>();

    [ObservableProperty] private DuplicateScanMode _selectedMode = DuplicateScanMode.ExactHash;
    [ObservableProperty] private bool _includeSubfolders = true;
    [ObservableProperty] private double _similarityThreshold = 90.0;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private double _scanProgressPercent;
    [ObservableProperty] private bool _isScanIndeterminate;
    [ObservableProperty] private string _scanStatusText = string.Empty;
    [ObservableProperty] private string _resultSummaryText = string.Empty;
    [ObservableProperty] private int _selectedRemovalCount;
    [ObservableProperty] private long _selectedRemovalBytes;

    public bool IsSimilarImagesMode => SelectedMode == DuplicateScanMode.SimilarImages;
    public bool HasFolders => SelectedFolders.Count > 0;
    public bool HasResults => Groups.Count > 0;
    public bool CanStartScan => !IsScanning && HasFolders;
    public bool CanDeleteSelected => !IsScanning && SelectedRemovalCount > 0;
    public string SimilarityLabel => $"{SimilarityThreshold:F0}%";
    public string DeleteSelectedButtonText => SelectedRemovalCount > 0
        ? LocalizationService.Instance.Format("Tools_DupRecycleSelected", SelectedRemovalCount, ByteFormatter.FormatBytes(SelectedRemovalBytes))
        : LocalizationService.Instance["Tools_DupRecycleEmpty"];

    public DuplicateFinderViewModel(
        IDuplicateFinderService finderService,
        IRecycleBinService recycleBin,
        ShellService shell)
    {
        _finderService = finderService;
        _recycleBin = recycleBin;
        _shell = shell;

        SelectedFolders.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasFolders));
            OnPropertyChanged(nameof(CanStartScan));
        };
        Groups.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasResults));
    }

    partial void OnSelectedModeChanged(DuplicateScanMode value) => OnPropertyChanged(nameof(IsSimilarImagesMode));
    partial void OnSimilarityThresholdChanged(double value) => OnPropertyChanged(nameof(SimilarityLabel));
    partial void OnIsScanningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartScan));
        OnPropertyChanged(nameof(CanDeleteSelected));
    }
    partial void OnSelectedRemovalCountChanged(int value)
    {
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(DeleteSelectedButtonText));
    }
    partial void OnSelectedRemovalBytesChanged(long value) => OnPropertyChanged(nameof(DeleteSelectedButtonText));

    [RelayCommand]
    private void AddFolder()
    {
        var picked = _shell.PickFolder(null, LocalizationService.Instance["Tools_DupAddFolder"]);
        if (!string.IsNullOrWhiteSpace(picked) && Directory.Exists(picked))
        {
            var full = Path.GetFullPath(picked);
            if (!SelectedFolders.Any(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase)))
                SelectedFolders.Add(full);
        }
    }

    [RelayCommand]
    private void RemoveFolder(string? folder)
    {
        if (!string.IsNullOrWhiteSpace(folder))
            SelectedFolders.Remove(folder);
    }

    [RelayCommand]
    private async Task StartScanAsync()
    {
        if (!CanStartScan)
            return;

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;

        IsScanning = true;
        IsScanIndeterminate = true;
        ScanProgressPercent = 0;
        Groups.Clear();
        ResultSummaryText = string.Empty;
        RecalculateSelectionTotals();

        var loc = LocalizationService.Instance;
        ScanStatusText = loc["Tools_DupScanning"];

        var progress = new Progress<DuplicateScanProgress>(p =>
        {
            if (p.TotalFiles > 0)
            {
                IsScanIndeterminate = false;
                ScanProgressPercent = Math.Clamp(p.ProcessedFiles * 100.0 / p.TotalFiles, 0, 100);
                ScanStatusText = loc.Format("Tools_DupProgressFormat", p.ProcessedFiles, p.TotalFiles);
            }
            else
            {
                IsScanIndeterminate = true;
                ScanStatusText = loc["Tools_DupScanning"];
            }
        });

        try
        {
            var result = await _finderService.ScanAsync(
                SelectedFolders.ToList(),
                SelectedMode,
                IncludeSubfolders,
                SimilarityThreshold,
                progress,
                cts.Token);

            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                Groups.Clear();
                foreach (var g in result.Groups)
                {
                    var gvm = new DuplicateGroupViewModel(g);
                    foreach (var f in gvm.Files)
                    {
                        f.PropertyChanged += (_, e) =>
                        {
                            if (e.PropertyName == nameof(DuplicateFileEntryViewModel.IsSelectedForRemoval))
                                RecalculateSelectionTotals();
                        };
                    }
                    Groups.Add(gvm);
                }

                ResultSummaryText = result.Groups.Count > 0
                    ? loc.Format("Tools_DupResultSummary", result.TotalFilesScanned, result.Groups.Count, ByteFormatter.FormatBytes(result.TotalReclaimableBytes))
                    : loc.Format("Tools_DupNoDuplicates", result.TotalFilesScanned);
            });
        }
        catch (OperationCanceledException)
        {
            ScanStatusText = loc["Status_Cancelled"];
        }
        finally
        {
            IsScanning = false;
            IsScanIndeterminate = false;
            ScanProgressPercent = 0;
            ScanStatusText = string.Empty;
            RecalculateSelectionTotals();
        }
    }

    [RelayCommand]
    private void CancelScan()
    {
        try { _scanCts?.Cancel(); } catch { }
    }

    [RelayCommand]
    private void KeepHighestResolution()
    {
        foreach (var group in Groups)
        {
            var keeper = group.Files
                .OrderByDescending(f => (long)(f.Model.Width ?? 0) * (f.Model.Height ?? 0))
                .ThenByDescending(f => f.FileSizeBytes)
                .ThenByDescending(f => f.Model.LastWriteTimeUtc)
                .FirstOrDefault();

            foreach (var f in group.Files)
                f.IsSelectedForRemoval = !ReferenceEquals(f, keeper);
        }
        RecalculateSelectionTotals();
    }

    [RelayCommand]
    private void KeepNewest()
    {
        foreach (var group in Groups)
        {
            var keeper = group.Files
                .OrderByDescending(f => f.Model.LastWriteTimeUtc)
                .ThenByDescending(f => f.FileSizeBytes)
                .FirstOrDefault();

            foreach (var f in group.Files)
                f.IsSelectedForRemoval = !ReferenceEquals(f, keeper);
        }
        RecalculateSelectionTotals();
    }

    [RelayCommand]
    private void ClearSelections()
    {
        foreach (var group in Groups)
        {
            foreach (var f in group.Files)
                f.IsSelectedForRemoval = false;
        }
        RecalculateSelectionTotals();
    }

    [RelayCommand]
    private async Task DeleteSelectedToRecycleBinAsync()
    {
        if (!CanDeleteSelected)
            return;

        var selected = Groups
            .SelectMany(g => g.Files.Select(f => (Group: g, File: f)))
            .Where(x => x.File.IsSelectedForRemoval)
            .ToList();

        if (selected.Count == 0)
            return;

        var totalBytes = selected.Sum(x => x.File.FileSizeBytes);
        var loc = LocalizationService.Instance;

        var confirm = MessageBox.Show(
            loc.Format("Tools_DupRecycleConfirmMsg", selected.Count, ByteFormatter.FormatBytes(totalBytes)),
            loc["Tools_DupRecycleConfirmTitle"],
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
            return;

        var recycledCount = 0;
        var removedEntries = new List<(DuplicateGroupViewModel Group, DuplicateFileEntryViewModel File)>();

        await Task.Run(() =>
        {
            foreach (var entry in selected)
            {
                if (_recycleBin.MoveToRecycleBin(entry.File.FilePath))
                {
                    recycledCount++;
                    removedEntries.Add(entry);
                }
            }
        });

        foreach (var entry in removedEntries)
        {
            entry.Group.Files.Remove(entry.File);
            entry.Group.RefreshHeader();
            if (entry.Group.Files.Count < 2)
                Groups.Remove(entry.Group);
        }

        RecalculateSelectionTotals();
        var msg = loc.Format("Tools_DupRecycledNotice", recycledCount);
        TransientNoticeRequested?.Invoke(this, (msg, recycledCount == 0));
    }

    [RelayCommand]
    private void PreviewDuplicate(DuplicateFileEntryViewModel? item)
    {
        if (item is null || !File.Exists(item.FilePath))
            return;

        var ownerGroup = Groups.FirstOrDefault(g => g.Files.Contains(item));
        var paths = ownerGroup is not null
            ? ownerGroup.Files.Select(f => f.FilePath).Where(File.Exists).ToList()
            : new List<string> { item.FilePath };

        var idx = paths.FindIndex(p => string.Equals(p, item.FilePath, StringComparison.OrdinalIgnoreCase));
        OpenMediaViewerRequested?.Invoke(this, (paths, Math.Max(0, idx)));
    }

    [RelayCommand]
    private void OpenDuplicateFolder(DuplicateFileEntryViewModel? item)
    {
        if (item is not null)
            _shell.OpenInExplorer(item.FilePath);
    }

    private void RecalculateSelectionTotals()
    {
        int count = 0;
        long bytes = 0;
        foreach (var g in Groups)
        {
            foreach (var f in g.Files)
            {
                if (f.IsSelectedForRemoval)
                {
                    count++;
                    bytes += f.FileSizeBytes;
                }
            }
        }
        SelectedRemovalCount = count;
        SelectedRemovalBytes = bytes;
    }
}
