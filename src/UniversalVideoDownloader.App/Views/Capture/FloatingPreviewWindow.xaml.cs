using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Infrastructure.Capture;

namespace UniversalVideoDownloader.App.Views.Capture;

public partial class FloatingPreviewWindow : Window
{
    private readonly DispatcherTimer _autoDismissTimer;
    private readonly string? _tempDragFilePath;
    private bool _ownsTempDragFile;

    public event EventHandler? CopyRequested;
    public event EventHandler? SaveRequested;
    public event EventHandler? EditRequested;
    public event EventHandler? PinRequested;
    public event EventHandler? SendToConverterRequested;
    public event EventHandler? OpenFolderRequested;

    public string? ActiveFilePath { get; private set; }

    public FloatingPreviewWindow(
        BitmapSource? previewBitmap,
        string title,
        string subtitle,
        string badge,
        string? savedFilePath,
        byte[]? fallbackDragPngBytes,
        bool isVideoOrGif,
        int durationSeconds)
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

        if (!string.IsNullOrWhiteSpace(savedFilePath) && File.Exists(savedFilePath))
        {
            ActiveFilePath = savedFilePath;
            FileDragOutHelper.SetFilePath(PreviewContainer, savedFilePath);
            FolderBtn.Visibility = Visibility.Visible;
            SaveBtn.Visibility = Visibility.Collapsed;
        }
        else if (fallbackDragPngBytes is { Length: > 0 })
        {
            // Create a lightweight temporary PNG strictly for instant FileDrop drag-out to Discord/WhatsApp/Explorer
            try
            {
                var dragDir = Path.Combine(Path.GetTempPath(), "down2u_drag");
                Directory.CreateDirectory(dragDir);
                _tempDragFilePath = Path.Combine(dragDir, $"capture_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
                File.WriteAllBytes(_tempDragFilePath, fallbackDragPngBytes);
                _ownsTempDragFile = true;
                ActiveFilePath = _tempDragFilePath;
                FileDragOutHelper.SetFilePath(PreviewContainer, _tempDragFilePath);
            }
            catch
            {
                // Non-fatal
            }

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
            if (_ownsTempDragFile && !string.IsNullOrWhiteSpace(_tempDragFilePath))
            {
                var pathToClean = _tempDragFilePath;
                _ = Task.Run(async () =>
                {
                    // Brief delay in case a target app is still reading the dragged file
                    await Task.Delay(5000).ConfigureAwait(false);
                    try { if (File.Exists(pathToClean)) File.Delete(pathToClean); } catch { }
                });
            }
        };
    }

    public void UpdateSavedPath(string savedPath)
    {
        ActiveFilePath = savedPath;
        _ownsTempDragFile = false;
        FileDragOutHelper.SetFilePath(PreviewContainer, savedPath);
        FolderBtn.Visibility = Visibility.Visible;
        SaveBtn.Visibility = Visibility.Collapsed;
        SubtitleText.Text = Path.GetFileName(savedPath);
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
