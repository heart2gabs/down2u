using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.App.Views.Capture;

/// <summary>
/// Transparent overlay aligned to the recording region (NOT excluded from capture so strokes appear
/// directly in the recorded video). Stays click-through until toggled on from <see cref="RecordingHudWindow"/>.
/// </summary>
public partial class LiveRecordingAnnotationWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private readonly CaptureRegion _region;
    private readonly List<(Polyline Line, DateTime CreatedUtc)> _strokes = [];
    private readonly DispatcherTimer _fadeTimer;
    private Polyline? _activeStroke;
    private Color _strokeColor = Color.FromRgb(244, 63, 94);
    private bool _drawingEnabled;

    public event EventHandler<bool>? DrawingModeChanged;

    public LiveRecordingAnnotationWindow(CaptureRegion recordingRegion)
    {
        InitializeComponent();
        _region = recordingRegion;

        DrawingModeText.Text = LocalizationService.Instance["Capture_RecLiveAnnotateHint"];

        _fadeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _fadeTimer.Tick += FadeTimer_OnTick;
        _fadeTimer.Start();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW);
            SetWindowPos(hwnd, new IntPtr(-1), _region.X, _region.Y, _region.Width, _region.Height, 0x0010 | 0x0040);
        };

        Closed += (_, _) => _fadeTimer.Stop();
    }

    public void SetDrawingEnabled(bool enabled)
    {
        if (_drawingEnabled == enabled)
            return;

        _drawingEnabled = enabled;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            ex = enabled
                ? (ex & ~WS_EX_TRANSPARENT) | WS_EX_TOOLWINDOW
                : ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW;
            SetWindowLong(hwnd, GWL_EXSTYLE, ex);
        }

        // Almost-invisible alpha hit-test surface when drawing is active so WPF receives mouse strokes
        DrawRoot.Background = enabled
            ? new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))
            : Brushes.Transparent;
        DrawingModePill.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        Cursor = enabled ? Cursors.Pen : Cursors.Arrow;

        if (enabled)
            Activate();
        else
            _activeStroke = null;
    }

    public void ClearStrokes()
    {
        InkCanvasSurface.Children.Clear();
        _strokes.Clear();
        _activeStroke = null;
    }

    private void DrawRoot_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_drawingEnabled)
            return;

        var pt = e.GetPosition(InkCanvasSurface);
        var line = new Polyline
        {
            Stroke = new SolidColorBrush(_strokeColor),
            StrokeThickness = 4.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Points = [pt]
        };

        _activeStroke = line;
        InkCanvasSurface.Children.Add(line);
        _strokes.Add((line, DateTime.UtcNow));
        DrawRoot.CaptureMouse();
    }

    private void DrawRoot_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_drawingEnabled || _activeStroke is null || e.LeftButton != MouseButtonState.Pressed)
            return;

        _activeStroke.Points.Add(e.GetPosition(InkCanvasSurface));
    }

    private void DrawRoot_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_activeStroke is null)
            return;

        _activeStroke = null;
        if (DrawRoot.IsMouseCaptured)
            DrawRoot.ReleaseMouseCapture();
    }

    private void FadeTimer_OnTick(object? sender, EventArgs e)
    {
        if (_strokes.Count == 0)
            return;

        var now = DateTime.UtcNow;
        for (var i = _strokes.Count - 1; i >= 0; i--)
        {
            var (line, created) = _strokes[i];
            if (ReferenceEquals(line, _activeStroke))
                continue;

            var age = (now - created).TotalSeconds;
            if (age >= 5.0)
            {
                InkCanvasSurface.Children.Remove(line);
                _strokes.RemoveAt(i);
            }
            else if (age >= 3.5)
            {
                line.Opacity = Math.Clamp(1.0 - (age - 3.5) / 1.5, 0.0, 1.0);
            }
        }
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_drawingEnabled)
            return;

        if (e.Key == Key.Escape)
        {
            SetDrawingEnabled(false);
            DrawingModeChanged?.Invoke(this, false);
            e.Handled = true;
        }
        else if (e.Key == Key.C)
        {
            ClearStrokes();
            e.Handled = true;
        }
        else if (e.Key == Key.D1)
        {
            _strokeColor = Color.FromRgb(244, 63, 94);
            e.Handled = true;
        }
        else if (e.Key == Key.D2)
        {
            _strokeColor = Color.FromRgb(250, 204, 21);
            e.Handled = true;
        }
        else if (e.Key == Key.D3)
        {
            _strokeColor = Color.FromRgb(56, 189, 248);
            e.Handled = true;
        }
    }
}
