using System.IO;
using System.Windows;
using System.Windows.Interop;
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
    private bool _autoDismissSuspended;

    public event EventHandler? CopyRequested;
    public event EventHandler? SaveRequested;
    public event EventHandler? EditRequested;
    public event EventHandler? PinRequested;
    public event EventHandler? SendToConverterRequested;
    public event EventHandler? OpenFolderRequested;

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
        string? fallbackDragExtension = null)
    {
        InitializeComponent();

        ThumbnailImage.Source = previewBitmap;
        TitleText.Text = title;
        SubtitleText.Text = subtitle;
        BadgeText.Text = badge;

        if (isVideoOrGif)
        {
            EditBtn.Visibility = Visibility.Collapsed;
            PinBtn.Visibility = Visibility.Collapsed;
            SaveBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            CopyBtn.SetResourceReference(ToolTipProperty, "Capture_ActionCopyTip");
        }

        _fileState = PreviewFileState.Create(savedFilePath, fallbackDragBytes, fallbackDragExtension);

        if (_fileState.HasDefinitiveSavedFile && !string.IsNullOrWhiteSpace(_fileState.SavedFilePath))
        {
            FileDragOutHelper.SetFilePath(PreviewContainer, _fileState.SavedFilePath);
            FolderBtn.Visibility = Visibility.Visible;
        }
        else if (_fileState.IsUsingTempDragFile && !string.IsNullOrWhiteSpace(_fileState.OwnedTempFilePath))
        {
            FileDragOutHelper.SetFilePath(PreviewContainer, _fileState.OwnedTempFilePath);
            FolderBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            FolderBtn.Visibility = Visibility.Collapsed;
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
            PositionBottomRight();
            _autoDismissTimer.Start();
        };

        Closed += (_, _) =>
        {
            _autoDismissTimer.Stop();
            // Always clean up ONLY the owned temporary drag file (even if saved later) after a brief grace window (BUG-027)
            _ = _fileState.CleanupOwnedTempFileAsync(DragCleanupGraceDelay);
        };
    }

    public void UpdateSavedPath(string savedPath, string? updatedSubtitle = null, string? updatedBadge = null)
    {
        _fileState.SetSavedPath(savedPath);
        FileDragOutHelper.SetFilePath(PreviewContainer, savedPath);
        FolderBtn.Visibility = Visibility.Visible;
        TitleText.Text = Path.GetFileName(savedPath);
        if (!string.IsNullOrWhiteSpace(updatedSubtitle))
            SubtitleText.Text = updatedSubtitle;
        if (!string.IsNullOrWhiteSpace(updatedBadge))
            BadgeText.Text = updatedBadge;
        // Schedule cleanup of the superseded temporary drag copy without touching savedPath (BUG-027)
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

    private void PositionBottomRight()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - ActualWidth - 10;
        Top = wa.Bottom - ActualHeight - 10;
    }

    private void Window_OnMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _autoDismissTimer.Stop();
    }

    private void Window_OnMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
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

    private void SendToConverter_OnClick(object sender, RoutedEventArgs e)
    {
        SendToConverterRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void OpenFolder_OnClick(object sender, RoutedEventArgs e)
    {
        OpenFolderRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Dismiss_OnClick(object sender, RoutedEventArgs e) => Close();
}
