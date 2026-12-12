using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed partial class MetadataEditorViewModel : ObservableObject
{
    private readonly IAudioMetadataService _audioMetadata;
    private readonly IVideoMetadataService _videoMetadata;
    private readonly ILocalImageProcessingService _imageService;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private byte[]? _pendingCoverBytes;
    private string? _pendingCoverMime;
    private bool _removeCoverRequested;

    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public ObservableCollection<ImageMetadataEntry> ImageMetadataEntries { get; } = [];
    public ObservableCollection<string> BatchImagePaths { get; } = [];

    [ObservableProperty] private string _loadedFilePath = string.Empty;
    [ObservableProperty] private string _loadedFileName = string.Empty;
    [ObservableProperty] private MediaCategory _loadedFileCategory = MediaCategory.Auto;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = string.Empty;

    // Shared Audio / Video editable tags
    [ObservableProperty] private string _tagTitle = string.Empty;
    [ObservableProperty] private string _tagArtist = string.Empty;
    [ObservableProperty] private string _tagAlbum = string.Empty;
    [ObservableProperty] private string _tagYear = string.Empty;
    [ObservableProperty] private string _tagTrackNumber = string.Empty;
    [ObservableProperty] private string _tagTrackCount = string.Empty;
    [ObservableProperty] private string _tagGenre = string.Empty;
    [ObservableProperty] private string _tagComment = string.Empty;
    [ObservableProperty] private BitmapImage? _coverPreviewImage;
    [ObservableProperty] private bool _supportsCoverArt;
    [ObservableProperty] private bool _overwriteOriginalVideo;

    // Image EXIF/IPTC/XMP inspector + batch privacy strip
    [ObservableProperty] private bool _imageHasSensitiveData;
    [ObservableProperty] private string _imageMetadataSummary = string.Empty;
    [ObservableProperty] private bool _overwriteImagesOnStrip;

    public bool HasLoadedFile => !string.IsNullOrWhiteSpace(LoadedFilePath) && File.Exists(LoadedFilePath);
    public bool IsAudioLoaded => HasLoadedFile && LoadedFileCategory == MediaCategory.Audio;
    public bool IsVideoLoaded => HasLoadedFile && LoadedFileCategory == MediaCategory.Video;
    public bool IsImageLoaded => HasLoadedFile && LoadedFileCategory == MediaCategory.Image;
    public bool IsAudioOrVideoLoaded => IsAudioLoaded || IsVideoLoaded;
    public bool HasImageMetadataEntries => ImageMetadataEntries.Count > 0;
    public bool HasBatchImages => BatchImagePaths.Count > 0;
    public int BatchImageCount => BatchImagePaths.Count;

    public MetadataEditorViewModel(
        IAudioMetadataService audioMetadata,
        IVideoMetadataService videoMetadata,
        ILocalImageProcessingService imageService,
        ISettingsService settingsService,
        ShellService shell)
    {
        _audioMetadata = audioMetadata;
        _videoMetadata = videoMetadata;
        _imageService = imageService;
        _settingsService = settingsService;
        _shell = shell;
        BatchImagePaths.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasBatchImages));
            OnPropertyChanged(nameof(BatchImageCount));
        };
    }

    partial void OnLoadedFilePathChanged(string value) => NotifyLoadedStateChanged();
    partial void OnLoadedFileCategoryChanged(MediaCategory value) => NotifyLoadedStateChanged();

    private void NotifyLoadedStateChanged()
    {
        OnPropertyChanged(nameof(HasLoadedFile));
        OnPropertyChanged(nameof(IsAudioLoaded));
        OnPropertyChanged(nameof(IsVideoLoaded));
        OnPropertyChanged(nameof(IsImageLoaded));
        OnPropertyChanged(nameof(IsAudioOrVideoLoaded));
    }

    [RelayCommand]
    private async Task BrowseMediaFileAsync()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["Tools_MetaPickFile"], MediaCategory.Auto);
        if (files.Length == 0)
            return;

        if (files.Length > 1 && files.All(LocalMediaConverterService.IsSupportedImageFile))
        {
            AddImagesForBatchStrip(files);
            await LoadFileAsync(files[0]);
            return;
        }

        await LoadFileAsync(files[0]);
    }

    [RelayCommand]
    private void AddImagesForBatchStripCommandExecute()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["Tools_MetaAddImages"], MediaCategory.Image);
        if (files.Length > 0)
            AddImagesForBatchStrip(files);
    }

    public void AddImagesForBatchStrip(IEnumerable<string> paths)
    {
        foreach (var raw in paths)
        {
            if (LocalMediaConverterService.IsSupportedImageFile(raw) && File.Exists(raw))
            {
                var full = Path.GetFullPath(raw);
                if (!BatchImagePaths.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase)))
                    BatchImagePaths.Add(full);
            }
        }
    }

    [RelayCommand]
    private void ClearBatchImages() => BatchImagePaths.Clear();

    public async Task LoadFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        var full = Path.GetFullPath(filePath);
        var category = LocalMediaConverterService.DetectMediaCategory(full);
        if (category == MediaCategory.Auto)
            return;

        IsBusy = true;
        StatusMessage = string.Empty;
        _pendingCoverBytes = null;
        _pendingCoverMime = null;
        _removeCoverRequested = false;
        CoverPreviewImage = null;
        ImageMetadataEntries.Clear();
        ImageHasSensitiveData = false;
        ImageMetadataSummary = string.Empty;

        try
        {
            LoadedFilePath = full;
            LoadedFileName = Path.GetFileName(full);
            LoadedFileCategory = category;

            if (category == MediaCategory.Audio)
            {
                SupportsCoverArt = _audioMetadata.SupportsCoverArt(full);
                var tags = await Task.Run(() => _audioMetadata.ReadTags(full));
                TagTitle = tags?.Title ?? string.Empty;
                TagArtist = tags?.Artist ?? string.Empty;
                TagAlbum = tags?.Album ?? string.Empty;
                TagYear = tags?.Year?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                TagTrackNumber = tags?.TrackNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                TagTrackCount = tags?.TrackCount?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                TagGenre = tags?.Genre ?? string.Empty;
                TagComment = tags?.Comment ?? string.Empty;
                if (tags?.CoverArtBytes is { Length: >= 32 })
                {
                    _pendingCoverBytes = tags.CoverArtBytes;
                    _pendingCoverMime = tags.CoverArtMimeType;
                    CoverPreviewImage = CreateBitmapFromBytes(tags.CoverArtBytes);
                }
            }
            else if (category == MediaCategory.Video)
            {
                SupportsCoverArt = false;
                var tags = await _videoMetadata.ReadTagsAsync(full);
                TagTitle = tags?.Title ?? string.Empty;
                TagArtist = tags?.Artist ?? string.Empty;
                TagAlbum = tags?.Album ?? string.Empty;
                TagYear = tags?.Year ?? string.Empty;
                TagTrackNumber = string.Empty;
                TagTrackCount = string.Empty;
                TagGenre = tags?.Genre ?? string.Empty;
                TagComment = tags?.Comment ?? string.Empty;
            }
            else if (category == MediaCategory.Image)
            {
                SupportsCoverArt = false;
                if (!BatchImagePaths.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase)))
                    BatchImagePaths.Add(full);

                var inspection = await _imageService.InspectImageMetadataAsync(full);
                if (inspection is not null)
                {
                    foreach (var entry in inspection.Entries)
                        ImageMetadataEntries.Add(entry);

                    ImageHasSensitiveData = inspection.HasSensitiveLocationOrCameraData;
                    var loc = LocalizationService.Instance;
                    ImageMetadataSummary = inspection.Entries.Count > 0
                        ? loc.Format("Tools_MetaImageFoundTags", inspection.Entries.Count)
                        : loc["Tools_MetaImageClean"];
                }
                OnPropertyChanged(nameof(HasImageMetadataEntries));
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ChooseCoverArt()
    {
        if (!IsAudioLoaded || !SupportsCoverArt)
            return;

        var picked = _shell.PickOpenFile(
            LocalizationService.Instance["Tools_MetaPickCover"],
            "Images (*.jpg;*.jpeg;*.png;*.webp)|*.jpg;*.jpeg;*.png;*.webp");
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
            return;

        try
        {
            var bytes = File.ReadAllBytes(picked);
            if (bytes.Length >= 32)
            {
                _pendingCoverBytes = bytes;
                _pendingCoverMime = picked.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
                _removeCoverRequested = false;
                CoverPreviewImage = CreateBitmapFromBytes(bytes);
            }
        }
        catch
        {
            // Ignore unreadable image
        }
    }

    [RelayCommand]
    private void RemoveCoverArt()
    {
        _pendingCoverBytes = null;
        _pendingCoverMime = null;
        _removeCoverRequested = true;
        CoverPreviewImage = null;
    }

    [RelayCommand]
    private async Task SaveMetadataAsync()
    {
        if (!HasLoadedFile || IsBusy)
            return;

        var loc = LocalizationService.Instance;
        IsBusy = true;
        StatusMessage = string.Empty;
        try
        {
            if (IsAudioLoaded)
            {
                int? year = int.TryParse(TagYear.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? y : null;
                int? track = int.TryParse(TagTrackNumber.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tn) ? tn : null;
                int? trackCount = int.TryParse(TagTrackCount.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tc) ? tc : null;

                var meta = new AudioTagMetadata
                {
                    Title = TagTitle,
                    Artist = TagArtist,
                    Album = TagAlbum,
                    Year = year,
                    TrackNumber = track,
                    TrackCount = trackCount,
                    Genre = TagGenre,
                    Comment = TagComment,
                    CoverArtBytes = _removeCoverRequested ? null : _pendingCoverBytes,
                    CoverArtMimeType = _removeCoverRequested ? null : _pendingCoverMime
                };

                var ok = await Task.Run(() => _audioMetadata.UpdateTags(LoadedFilePath, meta, _removeCoverRequested));
                StatusMessage = ok ? loc["Tools_MetaSavedSuccess"] : loc["Tools_MetaSavedFailed"];
                TransientNoticeRequested?.Invoke(this, (StatusMessage, !ok));
            }
            else if (IsVideoLoaded)
            {
                if (OverwriteOriginalVideo)
                {
                    var confirm = MessageBox.Show(
                        loc.Format("Tools_MetaOverwriteConfirm", LoadedFileName),
                        loc["Tools_MetaTitle"],
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (confirm != MessageBoxResult.Yes)
                        return;
                }

                var meta = new VideoTagMetadata
                {
                    Title = TagTitle,
                    Artist = TagArtist,
                    Album = TagAlbum,
                    Year = TagYear,
                    Genre = TagGenre,
                    Comment = TagComment
                };

                var result = await _videoMetadata.WriteTagsAsync(
                    LoadedFilePath,
                    meta,
                    overwriteOriginal: OverwriteOriginalVideo,
                    duplicatePolicy: _settingsService.Current.DuplicatePolicy);

                if (result.Success && !string.IsNullOrWhiteSpace(result.OutputFilePath))
                {
                    StatusMessage = loc.Format("Tools_MetaVideoSaved", Path.GetFileName(result.OutputFilePath));
                    TransientNoticeRequested?.Invoke(this, (StatusMessage, false));
                }
                else
                {
                    StatusMessage = loc["Tools_MetaSavedFailed"];
                    TransientNoticeRequested?.Invoke(this, (StatusMessage, true));
                }
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task StripImagesMetadataAsync()
    {
        if (IsBusy)
            return;

        var targets = BatchImagePaths.Count > 0
            ? BatchImagePaths.Where(File.Exists).ToList()
            : (IsImageLoaded ? [LoadedFilePath] : []);

        if (targets.Count == 0)
            return;

        var loc = LocalizationService.Instance;
        if (OverwriteImagesOnStrip)
        {
            var confirm = MessageBox.Show(
                loc.Format("Tools_MetaStripOverwriteConfirm", targets.Count),
                loc["Tools_MetaStripPrivacyBtn"],
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        IsBusy = true;
        try
        {
            var cleaned = 0;
            foreach (var img in targets)
            {
                var res = await _imageService.StripImageMetadataAsync(
                    img,
                    outputDirectory: null,
                    overwriteOriginal: OverwriteImagesOnStrip,
                    duplicatePolicy: _settingsService.Current.DuplicatePolicy);
                if (res.Success)
                    cleaned++;
            }

            StatusMessage = loc.Format("Tools_MetaStripDone", cleaned, targets.Count);
            TransientNoticeRequested?.Invoke(this, (StatusMessage, cleaned == 0));

            if (IsImageLoaded && OverwriteImagesOnStrip)
                await LoadFileAsync(LoadedFilePath);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenLoadedFolder()
    {
        if (HasLoadedFile)
            _shell.OpenInExplorer(LoadedFilePath);
    }

    private static BitmapImage? CreateBitmapFromBytes(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 220;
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
