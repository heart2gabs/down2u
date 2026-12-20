using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Capture;

namespace UniversalVideoDownloader.App.Views.Capture;

public partial class RecordingHudWindow : Window
{
    private bool _isPaused;
    private bool _sysMuted;
    private bool _micMuted;
    private bool _liveAnnotateActive;
    private Window? _regionBorderWindow;

    public event EventHandler? PauseToggleRequested;
    public event EventHandler? StopRequested;
    public event EventHandler? CancelRequested;
    public event EventHandler<bool>? SystemAudioMuteToggled;
    public event EventHandler<bool>? MicrophoneMuteToggled;
    public event EventHandler<bool>? LiveAnnotateToggled;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    public RecordingHudWindow(CaptureRegion recordingRegion, bool hasSystemAudio, bool hasMicrophone)
    {
        InitializeComponent();

        SysAudioPanel.Visibility = hasSystemAudio ? Visibility.Visible : Visibility.Collapsed;
        MicAudioPanel.Visibility = hasMicrophone ? Visibility.Visible : Visibility.Collapsed;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeCaptureInterop.TrySetExcludeFromCapture(hwnd, true);
        };

        Loaded += (_, _) =>
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left + (wa.Width - ActualWidth) / 2;
            Top = wa.Bottom - ActualHeight - 16;
            ShowRecordingRegionFrame(recordingRegion);
        };

        Closed += (_, _) => CloseRegionFrame();
    }

    public void ShowCountdown(int secondsRemaining)
    {
        Dispatcher.BeginInvoke(() =>
        {
            RecDot.Fill = new SolidColorBrush(Color.FromRgb(252, 211, 77));
            StateBadgeText.Text = LocalizationService.Instance["Capture_RecStarting"];
            TimerText.Text = $"{secondsRemaining}s";
            SizeText.Text = string.Empty;
            PauseResumeBtn.IsEnabled = false;
            StopBtn.IsEnabled = false;
        });
    }

    public void UpdateTelemetry(ScreenRecordingTelemetry telemetry)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var loc = LocalizationService.Instance;
            _isPaused = telemetry.State == RecordingState.Paused;

            if (telemetry.State == RecordingState.Finalizing)
            {
                RecDot.Fill = new SolidColorBrush(Color.FromRgb(167, 204, 247));
                StateBadgeText.Text = loc["Capture_RecSaving"];
                PauseResumeBtn.IsEnabled = false;
                StopBtn.IsEnabled = false;
                CancelBtn.IsEnabled = false;
                return;
            }

            PauseResumeBtn.IsEnabled = true;
            StopBtn.IsEnabled = true;
            CancelBtn.IsEnabled = true;

            RecDot.Fill = _isPaused
                ? new SolidColorBrush(Color.FromRgb(252, 211, 77))
                : new SolidColorBrush(Color.FromRgb(239, 68, 68));
            StateBadgeText.Text = _isPaused ? loc["Capture_RecPaused"] : "REC";
            PauseResumeBtn.Content = _isPaused ? loc["Capture_RecResume"] : loc["Capture_RecPause"];

            var d = telemetry.ActiveDuration;
            TimerText.Text = d.TotalHours >= 1
                ? $"{(int)d.TotalHours:D2}:{d.Minutes:D2}:{d.Seconds:D2}"
                : $"{d.Minutes:D2}:{d.Seconds:D2}";
            SizeText.Text = ByteFormatter.FormatBytes(telemetry.EstimatedFileSizeBytes);

            UpdateVuBar(SysVuFill, _sysMuted ? 0.0 : telemetry.SystemAudioLevel, defaultColor: Color.FromRgb(52, 211, 153));
            UpdateVuBar(MicVuFill, _micMuted ? 0.0 : telemetry.MicrophoneLevel, defaultColor: Color.FromRgb(96, 165, 250));

            if (telemetry.IsLowDiskWarning)
            {
                AlertBadge.Visibility = Visibility.Visible;
                AlertText.Text = loc["Capture_RecLowDiskWarn"];
            }
            else if (telemetry.DroppedFrames >= 10)
            {
                AlertBadge.Visibility = Visibility.Visible;
                AlertText.Text = loc.Format("Capture_RecDroppedFrames", telemetry.DroppedFrames);
            }
            else
            {
                AlertBadge.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void ShowRecordingRegionFrame(CaptureRegion region)
    {
        try
        {
            // Click-through visual border excluded from capture so user always sees the exact recorded area
            var borderWin = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                IsHitTestVisible = false,
                Content = new Rectangle
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(215, 239, 68, 68)),
                    StrokeThickness = 2,
                    StrokeDashArray = [6, 4],
                    Fill = Brushes.Transparent
                }
            };

            borderWin.SourceInitialized += (_, _) =>
            {
                var hwnd = new WindowInteropHelper(borderWin).Handle;
                NativeCaptureInterop.TrySetExcludeFromCapture(hwnd, true);
                var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW);
                SetWindowPos(hwnd, new IntPtr(-1), region.X - 2, region.Y - 2, region.Width + 4, region.Height + 4, 0x0010 | 0x0040);
            };

            borderWin.Show();
            _regionBorderWindow = borderWin;
        }
        catch
        {
            // Visual region border is optional
        }
    }

    private void CloseRegionFrame()
    {
        try
        {
            _regionBorderWindow?.Close();
            _regionBorderWindow = null;
        }
        catch { }
    }

    private void DragBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void PauseResume_OnClick(object sender, RoutedEventArgs e) => PauseToggleRequested?.Invoke(this, EventArgs.Empty);
    private void Stop_OnClick(object sender, RoutedEventArgs e) => StopRequested?.Invoke(this, EventArgs.Empty);
    private void Cancel_OnClick(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);

    private void ToggleSysAudioMute_OnClick(object sender, RoutedEventArgs e)
    {
        _sysMuted = !_sysMuted;
        SysAudioGlyph.Text = _sysMuted ? "\uE74F" : "\uE767";
        SysAudioGlyph.Foreground = _sysMuted
            ? new SolidColorBrush(Color.FromRgb(252, 165, 165))
            : new SolidColorBrush(Color.FromRgb(226, 232, 240));
        SystemAudioMuteToggled?.Invoke(this, _sysMuted);
    }

    public void SetLiveAnnotateActive(bool active)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _liveAnnotateActive = active;
            AnnotateToggleBtn.Background = active
                ? new SolidColorBrush(Color.FromArgb(95, 244, 63, 94))
                : Brushes.Transparent;
            AnnotateGlyph.Foreground = active
                ? new SolidColorBrush(Color.FromRgb(253, 164, 175))
                : new SolidColorBrush(Color.FromRgb(226, 232, 240));
        });
    }

    private static void UpdateVuBar(System.Windows.Controls.Border bar, double level, Color defaultColor)
    {
        var clamped = Math.Clamp(level, 0.0, 1.0);
        bar.Height = Math.Round(clamped * 18.0);
        var color = clamped > 0.85
            ? Color.FromRgb(239, 68, 68)
            : (clamped > 0.65 ? Color.FromRgb(250, 204, 21) : defaultColor);
        bar.Background = new SolidColorBrush(color);
    }

    private void ToggleLiveAnnotate_OnClick(object sender, RoutedEventArgs e)
    {
        _liveAnnotateActive = !_liveAnnotateActive;
        SetLiveAnnotateActive(_liveAnnotateActive);
        LiveAnnotateToggled?.Invoke(this, _liveAnnotateActive);
    }

    private void ToggleMicMute_OnClick(object sender, RoutedEventArgs e)
    {
        _micMuted = !_micMuted;
        MicGlyph.Text = _micMuted ? "\uEC54" : "\uE720";
        MicGlyph.Foreground = _micMuted
            ? new SolidColorBrush(Color.FromRgb(252, 165, 165))
            : new SolidColorBrush(Color.FromRgb(226, 232, 240));
        MicrophoneMuteToggled?.Invoke(this, _micMuted);
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }
}
