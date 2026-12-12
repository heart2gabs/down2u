using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class MediaViewerViewModel : ObservableObject
{
    private readonly IAudioMetadataService _audioMetadata;
    private readonly ShellService _shell;
    private List<string> _playlist = [];
    private CancellationTokenSource? _loadCts;

    public event EventHandler<string?>? MediaSourceChanged;
    public event EventHandler? ReleaseMediaRequested;
    public event EventHandler? TogglePlaybackRequested;
    public event EventHandler<string>? SendToConverterRequested;
    public event EventHandler<string>? InspectMediaRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private int _currentIndex = -1;
    [ObservableProperty] private string _currentFilePath = string.Empty;
    [ObservableProperty] private string _currentFileName = string.Empty;
    [ObservableProperty] private string _metadataLine = string.Empty;
    [ObservableProperty] private string _counterText = string.Empty;
    [ObservableProperty] private MediaCategory _currentCategory = MediaCategory.Auto;

    // Image state
    [ObservableProperty] private BitmapImage? _loadedImage;
    [ObservableProperty] private double _zoomScale = 1.0;
    [ObservableProperty] private bool _isFitToScreen = true;

    // Video / Audio playback state
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private double _positionSeconds;
    [ObservableProperty] private double _durationSeconds;
    [ObservableProperty] private double _volume = 0.85;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private BitmapImage? _audioCoverImage;

    public bool IsImage => CurrentCategory == MediaCategory.Image;
    public bool IsVideo => CurrentCategory == MediaCategory.Video;
    public bool IsAudio => CurrentCategory == MediaCategory.Audio;
    public bool IsPlayableMedia => IsVideo || IsAudio;
    public bool HasMultipleItems => _playlist.Count > 1;
    public bool CanGoPrevious => _playlist.Count > 1 && CurrentIndex > 0;
    public bool CanGoNext => _playlist.Count > 1 && CurrentIndex >= 0 && CurrentIndex < _playlist.Count - 1;
    public bool CanSendToConverter => !string.IsNullOrWhiteSpace(CurrentFilePath) && LocalMediaConverterService.IsSupportedMediaFile(CurrentFilePath);
    public string ZoomPercentText => IsFitToScreen ? LocalizationService.Instance["Viewer_Fit"] : $"{ZoomScale * 100:F0}%";
    public string PositionText => ByteFormatter.FormatTimestamp(PositionSeconds);
    public string DurationText => ByteFormatter.FormatTimestamp(DurationSeconds);
    public double EffectiveVolume => IsMuted ? 0.0 : Volume;

    public MediaViewerViewModel(IAudioMetadataService audioMetadata, ShellService shell)
    {
        _audioMetadata = audioMetadata;
        _shell = shell;
        LocalizationService.Instance.LanguageChanged += (_, _) => OnPropertyChanged(nameof(ZoomPercentText));
    }

    partial void OnCurrentCategoryChanged(MediaCategory value)
    {
        OnPropertyChanged(nameof(IsImage));
        OnPropertyChanged(nameof(IsVideo));
        OnPropertyChanged(nameof(IsAudio));
        OnPropertyChanged(nameof(IsPlayableMedia));
    }

    partial void OnCurrentFilePathChanged(string value) => OnPropertyChanged(nameof(CanSendToConverter));
    partial void OnZoomScaleChanged(double value) => OnPropertyChanged(nameof(ZoomPercentText));
    partial void OnIsFitToScreenChanged(bool value) => OnPropertyChanged(nameof(ZoomPercentText));
    partial void OnPositionSecondsChanged(double value) => OnPropertyChanged(nameof(PositionText));
    partial void OnDurationSecondsChanged(double value) => OnPropertyChanged(nameof(DurationText));
    partial void OnVolumeChanged(double value) => OnPropertyChanged(nameof(EffectiveVolume));
    partial void OnIsMutedChanged(bool value) => OnPropertyChanged(nameof(EffectiveVolume));

    public void Open(IReadOnlyList<string> filePaths, int startIndex = 0)
    {
        var valid = (filePaths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && LocalMediaConverterService.IsSupportedMediaFile(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (valid.Count == 0)
            return;

        _playlist = valid;
        IsVisible = true;
        var safeIdx = Math.Clamp(startIndex, 0, _playlist.Count - 1);
        _ = LoadIndexAsync(safeIdx);
    }

    public void OpenSingle(string filePath) => Open([filePath], 0);

    private async Task LoadIndexAsync(int index)
    {
        if (index < 0 || index >= _playlist.Count)
            return;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        ReleaseMediaRequested?.Invoke(this, EventArgs.Empty);

        CurrentIndex = index;
        var path = _playlist[index];
        CurrentFilePath = path;
        CurrentFileName = Path.GetFileName(path);
        CounterText = _playlist.Count > 1 ? $"{index + 1} / {_playlist.Count}" : string.Empty;
        CurrentCategory = LocalMediaConverterService.DetectMediaCategory(path);

        LoadedImage = null;
        AudioCoverImage = null;
        IsFitToScreen = true;
        ZoomScale = 1.0;
        IsPlaying = false;
        PositionSeconds = 0;
        DurationSeconds = 0;

        OnPropertyChanged(nameof(HasMultipleItems));
        OnPropertyChanged(nameof(CanGoPrevious));
        OnPropertyChanged(nameof(CanGoNext));

        var ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        var fileSize = File.Exists(path) ? new FileInfo(path).Length : 0;
        MetadataLine = $"{ext} · {ByteFormatter.FormatBytes(fileSize)}";

        if (CurrentCategory == MediaCategory.Image)
        {
            var img = await Task.Run(() => LoadFrozenBitmap(path), cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
                return;

            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (cts.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
                    return;
                LoadedImage = img;
                if (img is not null)
                    MetadataLine = $"{img.PixelWidth} × {img.PixelHeight} · {ext} · {ByteFormatter.FormatBytes(fileSize)}";
            });
        }
        else if (CurrentCategory is MediaCategory.Video or MediaCategory.Audio)
        {
            if (CurrentCategory == MediaCategory.Audio && _audioMetadata.SupportsTagging(path))
            {
                var cover = await Task.Run(() =>
                {
                    var tags = _audioMetadata.ReadTags(path);
                    return tags?.CoverArtBytes is { Length: >= 32 } bytes ? LoadFrozenBitmapFromBytes(bytes) : null;
                }, cts.Token);

                if (!cts.IsCancellationRequested && ReferenceEquals(_loadCts, cts))
                {
                    await Application.Current.Dispatcher.InvokeAsync(() => AudioCoverImage = cover);
                }
            }

            if (!cts.IsCancellationRequested && ReferenceEquals(_loadCts, cts))
                MediaSourceChanged?.Invoke(this, path);
        }
    }

    [RelayCommand]
    private void Close()
    {
        _loadCts?.Cancel();
        ReleaseMediaRequested?.Invoke(this, EventArgs.Empty);
        IsVisible = false;
        LoadedImage = null;
        AudioCoverImage = null;
        IsPlaying = false;
    }

    [RelayCommand]
    private void Previous()
    {
        if (CanGoPrevious)
            _ = LoadIndexAsync(CurrentIndex - 1);
    }

    [RelayCommand]
    private void Next()
    {
        if (CanGoNext)
            _ = LoadIndexAsync(CurrentIndex + 1);
    }

    [RelayCommand]
    private void ZoomIn()
    {
        IsFitToScreen = false;
        ZoomScale = Math.Min(4.0, Math.Round(ZoomScale * 1.25, 2));
    }

    [RelayCommand]
    private void ZoomOut()
    {
        IsFitToScreen = false;
        ZoomScale = Math.Max(0.25, Math.Round(ZoomScale / 1.25, 2));
    }

    [RelayCommand]
    private void ResetZoom100()
    {
        IsFitToScreen = false;
        ZoomScale = 1.0;
    }

    [RelayCommand]
    private void FitToScreen()
    {
        IsFitToScreen = true;
        ZoomScale = 1.0;
    }

    [RelayCommand]
    private void ToggleMute() => IsMuted = !IsMuted;

    public void RequestTogglePlayback()
    {
        if (IsVisible && IsPlayableMedia)
            TogglePlaybackRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenInExplorer()
    {
        if (!string.IsNullOrWhiteSpace(CurrentFilePath))
            _shell.OpenInExplorer(CurrentFilePath);
    }

    [RelayCommand]
    private void CopyFile()
    {
        if (!string.IsNullOrWhiteSpace(CurrentFilePath) && _shell.CopyFileToClipboard(CurrentFilePath) > 0)
            TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance["Notice_FileCopied"], false));
    }

    [RelayCommand]
    private void SendToConverter()
    {
        if (!CanSendToConverter) return;
        var path = CurrentFilePath;
        Close();
        SendToConverterRequested?.Invoke(this, path);
    }

    [RelayCommand]
    private void InspectMedia()
    {
        if (string.IsNullOrWhiteSpace(CurrentFilePath)) return;
        var path = CurrentFilePath;
        Close();
        InspectMediaRequested?.Invoke(this, path);
    }

    private static BitmapImage? LoadFrozenBitmap(string fullPath)
    {
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? LoadFrozenBitmapFromBytes(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 360;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
