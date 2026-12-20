using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Capture;

namespace UniversalVideoDownloader.App.Views.Capture;

public partial class ColorPickerOverlay : Window
{
    private readonly CaptureImageBuffer _desktopBuffer;
    private readonly BitmapSource _desktopBitmap;
    private readonly List<ColorSample> _sessionHistory;
    private readonly IReadOnlyList<MonitorInfo> _monitors;
    private ColorFormatMode _activeFormat;
    private ColorSample _currentSample = ColorConverterHelper.FromRgb(0, 0, 0);
    private int _currentBufX;
    private int _currentBufY;

    public ColorSample? PickedSample { get; private set; }
    public string? PickedFormattedText { get; private set; }
    public ColorFormatMode SelectedFormatMode => _activeFormat;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    public ColorPickerOverlay(
        CaptureImageBuffer desktopBuffer,
        ColorFormatMode initialFormat,
        List<ColorSample> sessionHistory,
        IReadOnlyList<MonitorInfo>? monitors = null)
    {
        InitializeComponent();
        _desktopBuffer = desktopBuffer;
        _desktopBitmap = CaptureBitmapHelper.ToFrozenBitmapSource(desktopBuffer);
        _activeFormat = initialFormat;
        _sessionHistory = sessionHistory;
        _monitors = monitors ?? [];

        DesktopImage.Source = _desktopBitmap;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeCaptureInterop.TrySetExcludeFromCapture(hwnd, true);
            var vb = _desktopBuffer.ScreenRegion;
            SetWindowPos(hwnd, new IntPtr(-1), vb.X, vb.Y, vb.Width, vb.Height, 0x0040);
        };

        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            RebuildHintAndHistory();
            if (NativeCaptureInterop.GetCursorPos(out var pt))
            {
                UpdateCursorSample(pt.X - _desktopBuffer.ScreenRegion.X, pt.Y - _desktopBuffer.ScreenRegion.Y);
            }
            else
            {
                PositionHintBar(GetActiveMonitorDipRect(0, 0));
            }
        };
    }

    private void RebuildHintAndHistory()
    {
        var loc = LocalizationService.Instance;
        FormatHintText.Text = $"{loc["Capture_ColorPickerHint"]} ({_activeFormat.ToString().ToUpperInvariant()})";

        HistorySwatchesPanel.Children.Clear();
        foreach (var sample in _sessionHistory.Take(8))
        {
            var btn = new Button
            {
                Width = 22,
                Height = 22,
                Margin = new Thickness(4, 0, 0, 0),
                Cursor = Cursors.Hand,
                ToolTip = $"{sample.Hex} · {sample.Rgb} · {sample.Hsl}",
                Background = new SolidColorBrush(Color.FromRgb(sample.R, sample.G, sample.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
                BorderThickness = new Thickness(1)
            };
            btn.Click += (_, _) =>
            {
                PickedSample = sample;
                PickedFormattedText = ColorConverterHelper.Format(sample, _activeFormat);
                DialogResult = true;
                Close();
            };
            HistorySwatchesPanel.Children.Add(btn);
        }
    }

    private void Window_OnMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        var px = (int)Math.Clamp(Math.Round(pos.X / Math.Max(1, ActualWidth) * _desktopBuffer.Width), 0, _desktopBuffer.Width - 1);
        var py = (int)Math.Clamp(Math.Round(pos.Y / Math.Max(1, ActualHeight) * _desktopBuffer.Height), 0, _desktopBuffer.Height - 1);
        UpdateCursorSample(px, py, pos);
    }

    private void UpdateCursorSample(int bufX, int bufY, Point? dipPos = null)
    {
        _currentBufX = Math.Clamp(bufX, 0, Math.Max(0, _desktopBuffer.Width - 1));
        _currentBufY = Math.Clamp(bufY, 0, Math.Max(0, _desktopBuffer.Height - 1));
        var color = CaptureBitmapHelper.SampleBufferPixel(_desktopBuffer, _currentBufX, _currentBufY);
        _currentSample = ColorConverterHelper.FromRgb(color.R, color.G, color.B);

        ColorSwatch.Background = new SolidColorBrush(color);
        PrimaryColorText.Text = ColorConverterHelper.Format(_currentSample, _activeFormat);
        var twToken = ColorConverterHelper.Format(_currentSample, ColorFormatMode.Tailwind);
        SecondaryColorText.Text = _activeFormat switch
        {
            ColorFormatMode.Rgb => $"{_currentSample.Hex} · {twToken}",
            ColorFormatMode.Hsl => $"{_currentSample.Hex} · {_currentSample.Rgb}",
            ColorFormatMode.CssRgba => $"{_currentSample.Hex} · {twToken}",
            ColorFormatMode.Tailwind => $"{_currentSample.Hex} · {_currentSample.Rgb}",
            _ => $"{_currentSample.Rgb} · {twToken}"
        };

        // Live WCAG 2.1 contrast checker against the most recently picked color
        if (_sessionHistory.Count > 0)
        {
            var refColor = _sessionHistory[0];
            var ratio = ColorConverterHelper.ComputeWcagContrastRatio(_currentSample, refColor);
            var grade = ColorConverterHelper.FormatWcagGrade(ratio);
            ContrastBadge.Visibility = Visibility.Visible;
            ContrastBadgeText.Text = $"WCAG vs {refColor.Hex}: {ratio:0.0}:1 ({grade})";
            ContrastBadgeText.Foreground = ratio >= 7.0
                ? new SolidColorBrush(Color.FromRgb(110, 231, 183))
                : (ratio >= 4.5
                    ? new SolidColorBrush(Color.FromRgb(253, 224, 71))
                    : new SolidColorBrush(Color.FromRgb(252, 165, 165)));
        }
        else
        {
            ContrastBadge.Visibility = Visibility.Collapsed;
        }

        CoordsHintText.Text = $"X: {_desktopBuffer.ScreenRegion.X + _currentBufX}  Y: {_desktopBuffer.ScreenRegion.Y + _currentBufY}  (↑↓←→ 1px)";

        // Render 15x11 pixel zoom crop around cursor
        const int halfW = 7;
        const int halfH = 5;
        var cw = Math.Min(15, _desktopBuffer.Width);
        var ch = Math.Min(11, _desktopBuffer.Height);
        var cx = Math.Clamp(_currentBufX - halfW, 0, Math.Max(0, _desktopBuffer.Width - cw));
        var cy = Math.Clamp(_currentBufY - halfH, 0, Math.Max(0, _desktopBuffer.Height - ch));

        try
        {
            var cropped = new CroppedBitmap(_desktopBitmap, new Int32Rect(cx, cy, cw, ch));
            cropped.Freeze();
            LoupeImage.Source = cropped;
        }
        catch { }

        var pt = dipPos ?? new Point(
            _currentBufX * ActualWidth / Math.Max(1, _desktopBuffer.Width),
            _currentBufY * ActualHeight / Math.Max(1, _desktopBuffer.Height));

        var monRect = GetActiveMonitorDipRect(_desktopBuffer.ScreenRegion.X + _currentBufX, _desktopBuffer.ScreenRegion.Y + _currentBufY);
        var left = pt.X + 24;
        var top = pt.Y + 24;
        if (left + 216 > monRect.Right - 8) left = pt.X - 228;
        if (top + 230 > monRect.Bottom - 8) top = pt.Y - 238;
        var minLeft = monRect.Left + 8;
        var maxLeft = Math.Max(minLeft, monRect.Right - 214);
        var minTop = monRect.Top + 8;
        var maxTop = Math.Max(minTop, monRect.Bottom - 230);
        Canvas.SetLeft(LoupeCard, Math.Round(Math.Clamp(left, minLeft, maxLeft)));
        Canvas.SetTop(LoupeCard, Math.Round(Math.Clamp(top, minTop, maxTop)));

        PositionHintBar(monRect);
    }

    private Rect GetActiveMonitorDipRect(int physX, int physY)
    {
        var full = new Rect(0, 0, Math.Max(1.0, ActualWidth), Math.Max(1.0, ActualHeight));
        if (_monitors.Count == 0 || ActualWidth <= 0 || ActualHeight <= 0)
            return full;

        var mon = CaptureCoordinateHelper.FindMonitorAtPhysicalPoint(_monitors, physX, physY)
                  ?? _monitors.FirstOrDefault(m => m.IsPrimary)
                  ?? _monitors[0];
        var scaleX = ActualWidth / Math.Max(1.0, _desktopBuffer.Width);
        var scaleY = ActualHeight / Math.Max(1.0, _desktopBuffer.Height);
        var r = new Rect(
            (mon.PhysicalBounds.X - _desktopBuffer.ScreenRegion.X) * scaleX,
            (mon.PhysicalBounds.Y - _desktopBuffer.ScreenRegion.Y) * scaleY,
            mon.PhysicalBounds.Width * scaleX,
            mon.PhysicalBounds.Height * scaleY);
        r.Intersect(full);
        return r.IsEmpty || r.Width < 1 || r.Height < 1 ? full : r;
    }

    private void PositionHintBar(Rect monRect)
    {
        HintHistoryBar.MaxWidth = Math.Max(220, monRect.Width - 24);
        HintHistoryBar.Measure(new Size(HintHistoryBar.MaxWidth, 80));
        var bw = HintHistoryBar.DesiredSize.Width > 0 ? HintHistoryBar.DesiredSize.Width : 300;
        var bh = HintHistoryBar.DesiredSize.Height > 0 ? HintHistoryBar.DesiredSize.Height : 38;
        var minLeft = monRect.Left + 12;
        var maxLeft = Math.Max(minLeft, monRect.Right - bw - 12);
        var minTop = monRect.Top + 12;
        var maxTop = Math.Max(minTop, monRect.Bottom - bh - 28);
        Canvas.SetLeft(HintHistoryBar, Math.Round(Math.Clamp(monRect.Left + (monRect.Width - bw) / 2.0, minLeft, maxLeft)));
        Canvas.SetTop(HintHistoryBar, Math.Round(maxTop));
    }

    private void Window_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        PickedSample = _currentSample;
        PickedFormattedText = ColorConverterHelper.Format(_currentSample, _activeFormat);

        _sessionHistory.RemoveAll(s => s.Hex.Equals(_currentSample.Hex, StringComparison.OrdinalIgnoreCase));
        _sessionHistory.Insert(0, _currentSample);
        if (_sessionHistory.Count > 12)
            _sessionHistory.RemoveRange(12, _sessionHistory.Count - 12);

        if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            // Shift+Click: copy color and keep picker open for rapid multi-sampling
            try { Clipboard.SetText(PickedFormattedText); } catch { }
            RebuildHintAndHistory();
            return;
        }

        DialogResult = true;
        Close();
    }

    private void Window_OnMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        CycleColorFormat();
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Tab)
        {
            CycleColorFormat();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            PickedSample = _currentSample;
            PickedFormattedText = ColorConverterHelper.Format(_currentSample, _activeFormat);
            _sessionHistory.RemoveAll(s => s.Hex.Equals(_currentSample.Hex, StringComparison.OrdinalIgnoreCase));
            _sessionHistory.Insert(0, _currentSample);
            if (_sessionHistory.Count > 12)
                _sessionHistory.RemoveRange(12, _sessionHistory.Count - 12);
            DialogResult = true;
            Close();
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            var step = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? 10 : 1;
            var dx = e.Key == Key.Left ? -step : (e.Key == Key.Right ? step : 0);
            var dy = e.Key == Key.Up ? -step : (e.Key == Key.Down ? step : 0);
            var nextBufX = Math.Clamp(_currentBufX + dx, 0, Math.Max(0, _desktopBuffer.Width - 1));
            var nextBufY = Math.Clamp(_currentBufY + dy, 0, Math.Max(0, _desktopBuffer.Height - 1));
            NativeCaptureInterop.SetCursorPos(
                _desktopBuffer.ScreenRegion.X + nextBufX,
                _desktopBuffer.ScreenRegion.Y + nextBufY);
            UpdateCursorSample(nextBufX, nextBufY);
            e.Handled = true;
        }
    }

    private void CycleColorFormat()
    {
        _activeFormat = _activeFormat switch
        {
            ColorFormatMode.Hex => ColorFormatMode.Rgb,
            ColorFormatMode.Rgb => ColorFormatMode.Hsl,
            ColorFormatMode.Hsl => ColorFormatMode.CssRgba,
            ColorFormatMode.CssRgba => ColorFormatMode.Tailwind,
            _ => ColorFormatMode.Hex
        };
        RebuildHintAndHistory();
        UpdateCursorSample(_currentBufX, _currentBufY);
    }
}
