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
    private ColorFormatMode _activeFormat;
    private ColorSample _currentSample = ColorConverterHelper.FromRgb(0, 0, 0);

    public ColorSample? PickedSample { get; private set; }
    public string? PickedFormattedText { get; private set; }
    public ColorFormatMode SelectedFormatMode => _activeFormat;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    public ColorPickerOverlay(
        CaptureImageBuffer desktopBuffer,
        ColorFormatMode initialFormat,
        List<ColorSample> sessionHistory)
    {
        InitializeComponent();
        _desktopBuffer = desktopBuffer;
        _desktopBitmap = CaptureBitmapHelper.ToFrozenBitmapSource(desktopBuffer);
        _activeFormat = initialFormat;
        _sessionHistory = sessionHistory;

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
        var color = CaptureBitmapHelper.SampleBufferPixel(_desktopBuffer, bufX, bufY);
        _currentSample = ColorConverterHelper.FromRgb(color.R, color.G, color.B);

        ColorSwatch.Background = new SolidColorBrush(color);
        PrimaryColorText.Text = ColorConverterHelper.Format(_currentSample, _activeFormat);
        SecondaryColorText.Text = _activeFormat switch
        {
            ColorFormatMode.Rgb => $"{_currentSample.Hex} · {_currentSample.Hsl}",
            ColorFormatMode.Hsl => $"{_currentSample.Hex} · {_currentSample.Rgb}",
            _ => $"{_currentSample.Rgb} · {_currentSample.Hsl}"
        };
        CoordsHintText.Text = $"X: {_desktopBuffer.ScreenRegion.X + bufX}  Y: {_desktopBuffer.ScreenRegion.Y + bufY}";

        // Render 15x11 pixel zoom crop around cursor
        const int halfW = 7;
        const int halfH = 5;
        var cw = Math.Min(15, _desktopBuffer.Width);
        var ch = Math.Min(11, _desktopBuffer.Height);
        var cx = Math.Clamp(bufX - halfW, 0, Math.Max(0, _desktopBuffer.Width - cw));
        var cy = Math.Clamp(bufY - halfH, 0, Math.Max(0, _desktopBuffer.Height - ch));

        try
        {
            var cropped = new CroppedBitmap(_desktopBitmap, new Int32Rect(cx, cy, cw, ch));
            cropped.Freeze();
            LoupeImage.Source = cropped;
        }
        catch { }

        var pt = dipPos ?? new Point(
            bufX * ActualWidth / Math.Max(1, _desktopBuffer.Width),
            bufY * ActualHeight / Math.Max(1, _desktopBuffer.Height));

        var left = pt.X + 24;
        var top = pt.Y + 24;
        if (left + 190 > ActualWidth) left = pt.X - 202;
        if (top + 200 > ActualHeight) top = pt.Y - 208;
        Canvas.SetLeft(LoupeCard, Math.Max(8, left));
        Canvas.SetTop(LoupeCard, Math.Max(8, top));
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
    }

    private void CycleColorFormat()
    {
        _activeFormat = _activeFormat switch
        {
            ColorFormatMode.Hex => ColorFormatMode.Rgb,
            ColorFormatMode.Rgb => ColorFormatMode.Hsl,
            _ => ColorFormatMode.Hex
        };
        RebuildHintAndHistory();
        PrimaryColorText.Text = ColorConverterHelper.Format(_currentSample, _activeFormat);
    }
}
