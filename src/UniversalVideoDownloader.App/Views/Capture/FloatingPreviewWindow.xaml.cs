using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Capture;

namespace UniversalVideoDownloader.App.Views.Capture;

public partial class FloatingPreviewWindow : Window
{
    private static readonly TimeSpan DragCleanupGraceDelay = TimeSpan.FromSeconds(5);

    private readonly DispatcherTimer _autoDismissTimer;
    private readonly PreviewFileState _fileState;
    private readonly bool _isVideoOrGif;
    private bool _autoDismissSuspended;
    private double _stackBottomOffset;
    private Point? _previewMouseDownScreenPos;

    public event EventHandler? OpenExternalRequested;
    public event EventHandler? CopyRequested;
    public event EventHandler? SaveRequested;
    public event EventHandler? EditRequested;
    public event EventHandler? PinRequested;
    public event EventHandler? OcrRequested;
    public event EventHandler? TrimRequested;
    public event EventHandler? MakeGifRequested;
    public event EventHandler? SendToConverterRequested;
    public event EventHandler? OpenFolderRequested;
    public event EventHandler? DeleteRequested;

    public string? ActiveFilePath => _fileState.ActiveFilePath;
    public bool HasDefinitiveSavedFile => _fileState.HasDefinitiveSavedFile;

    public FloatingPreviewWindow(
        BitmapSource? previewBitmap,
        string title,
        string subtitle,
        string badge,
        string? savedFilePath,
        byte[]? fallbackDragBytes,
        bool isVideoOrGif,
        int durationSeconds,
        string? fallbackDragExtension = null,
        bool isGif = false)
    {
        InitializeComponent();
        _isVideoOrGif = isVideoOrGif;

        SetPreviewBitmap(previewBitmap);
        TitleText.Text = title;
        SubtitleText.Text = subtitle;
        BadgeText.Text = badge;

        if (isVideoOrGif)
        {
            EditBtn.Visibility = Visibility.Collapsed;
            PinBtn.Visibility = Visibility.Collapsed;
            SaveBtn.Visibility = Visibility.Collapsed;
            OcrBtn.Visibility = Visibility.Collapsed;
            TrimBtn.Visibility = isGif ? Visibility.Collapsed : Visibility.Visible;
            GifBtn.Visibility = isGif ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            CopyBtn.SetResourceReference(ToolTipProperty, "Capture_ActionCopyTip");
            TrimBtn.Visibility = Visibility.Collapsed;
            GifBtn.Visibility = Visibility.Collapsed;
        }

        _fileState = PreviewFileState.Create(savedFilePath, fallbackDragBytes, fallbackDragExtension);

        if (_fileState.HasDefinitiveSavedFile && !string.IsNullOrWhiteSpace(_fileState.SavedFilePath))
        {
            FileDragOutHelper.SetFilePath(PreviewContainer, _fileState.SavedFilePath);
            FolderBtn.Visibility = Visibility.Visible;
            DeleteBtn.Visibility = Visibility.Visible;
        }
        else if (_fileState.IsUsingTempDragFile && !string.IsNullOrWhiteSpace(_fileState.OwnedTempFilePath))
        {
            FileDragOutHelper.SetFilePath(PreviewContainer, _fileState.OwnedTempFilePath);
            FolderBtn.Visibility = Visibility.Collapsed;
            DeleteBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            FolderBtn.Visibility = Visibility.Collapsed;
            DeleteBtn.Visibility = Visibility.Collapsed;
        }

        _autoDismissTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Clamp(durationSeconds, 3, 30))
        };
        _autoDismissTimer.Tick += (_, _) =>
        {
            _autoDismissTimer.Stop();
            Close();
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeCaptureInterop.TrySetExcludeFromCapture(hwnd, true);
        };

        Loaded += (_, _) =>
        {
            PositionBottomRight(_stackBottomOffset);
            _autoDismissTimer.Start();
        };

        SizeChanged += (_, _) =>
        {
            if (IsLoaded)
                PositionBottomRight(_stackBottomOffset);
        };

        Closed += (_, _) =>
        {
            _autoDismissTimer.Stop();
            _ = _fileState.CleanupOwnedTempFileAsync(DragCleanupGraceDelay);
        };
    }

    public void SetPreviewBitmap(BitmapSource? bitmap)
    {
        ThumbnailImage.Source = bitmap;
        VideoFallbackGlyph.Visibility = bitmap is null && _isVideoOrGif
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public void SetStackBottomOffset(double bottomOffset)
    {
        _stackBottomOffset = Math.Max(0, bottomOffset);
        if (IsLoaded)
            PositionBottomRight(_stackBottomOffset);
    }

    public void UpdateSavedPath(string savedPath, string? updatedSubtitle = null, string? updatedBadge = null)
    {
        _fileState.SetSavedPath(savedPath);
        FileDragOutHelper.SetFilePath(PreviewContainer, savedPath);
        FolderBtn.Visibility = Visibility.Visible;
        DeleteBtn.Visibility = Visibility.Visible;
        TitleText.Text = Path.GetFileName(savedPath);
        if (!string.IsNullOrWhiteSpace(updatedSubtitle))
            SubtitleText.Text = updatedSubtitle;
        if (!string.IsNullOrWhiteSpace(updatedBadge))
            BadgeText.Text = updatedBadge;
        _ = _fileState.CleanupOwnedTempFileAsync(DragCleanupGraceDelay);
    }

    public void SuspendAutoDismiss()
    {
        _autoDismissSuspended = true;
        _autoDismissTimer.Stop();
    }

    public void ResumeAutoDismiss()
    {
        _autoDismissSuspended = false;
        if (IsLoaded && !IsMouseOver)
            _autoDismissTimer.Start();
    }

    private void PositionBottomRight(double bottomOffset)
    {
        var wa = SystemParameters.WorkArea;
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : 260;
        Left = wa.Right - w - 10;
        Top = Math.Max(wa.Top + 10, wa.Bottom - h - 10 - bottomOffset);
    }

    private void PreviewContainer_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsDescendantOf(e.OriginalSource as DependencyObject, DismissBtn))
        {
            _previewMouseDownScreenPos = null;
            return;
        }

        _previewMouseDownScreenPos = e.GetPosition(this);
    }

    private void PreviewContainer_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_previewMouseDownScreenPos is null)
            return;

        var start = _previewMouseDownScreenPos.Value;
        _previewMouseDownScreenPos = null;

        if (IsDescendantOf(e.OriginalSource as DependencyObject, DismissBtn) || FileDragOutHelper.IsInternalDragActive)
            return;

        var end = e.GetPosition(this);
        var dx = Math.Abs(end.X - start.X);
        var dy = Math.Abs(end.Y - start.Y);
        if (dx < SystemParameters.MinimumHorizontalDragDistance &&
            dy < SystemParameters.MinimumVerticalDragDistance)
        {
            OpenExternalRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        var current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void Window_OnMouseEnter(object sender, MouseEventArgs e)
    {
        _autoDismissTimer.Stop();
        OpenHintPill.Visibility = Visibility.Visible;
    }

    private void Window_OnMouseLeave(object sender, MouseEventArgs e)
    {
        OpenHintPill.Visibility = Visibility.Collapsed;
        if (!_autoDismissSuspended)
            _autoDismissTimer.Start();
    }

    private void Copy_OnClick(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(this, EventArgs.Empty);
    private void Save_OnClick(object sender, RoutedEventArgs e) => SaveRequested?.Invoke(this, EventArgs.Empty);
    private void Edit_OnClick(object sender, RoutedEventArgs e)
    {
        EditRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void Pin_OnClick(object sender, RoutedEventArgs e)
    {
        PinRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void Ocr_OnClick(object sender, RoutedEventArgs e)
    {
        OcrRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void Trim_OnClick(object sender, RoutedEventArgs e)
    {
        TrimRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void MakeGif_OnClick(object sender, RoutedEventArgs e)
    {
        MakeGifRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void SendToConverter_OnClick(object sender, RoutedEventArgs e)
    {
        SendToConverterRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void OpenFolder_OnClick(object sender, RoutedEventArgs e) =>
        OpenFolderRequested?.Invoke(this, EventArgs.Empty);

    private void Delete_OnClick(object sender, RoutedEventArgs e) =>
        DeleteRequested?.Invoke(this, EventArgs.Empty);

    private void Dismiss_OnClick(object sender, RoutedEventArgs e) => Close();
}
