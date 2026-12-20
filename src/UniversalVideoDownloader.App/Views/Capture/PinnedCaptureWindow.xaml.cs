using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using UniversalVideoDownloader.App.Services;

namespace UniversalVideoDownloader.App.Views.Capture;

public partial class PinnedCaptureWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private readonly BitmapSource _bitmap;
    private readonly double _baseWidth;
    private readonly double _baseHeight;
    private double _zoomScale = 1.0;
    private bool _borderlessMode;
    private bool _isClickThrough;
    private Window? _restoreChipWindow;
    private string? _backingFilePath;
    private bool _ownsTempFile;

    public event EventHandler<BitmapSource>? CopyRequested;
    public event EventHandler<BitmapSource>? SaveRequested;
    public event EventHandler<BitmapSource>? OcrRequested;
    public event EventHandler<BitmapSource>? EditRequested;

    public PinnedCaptureWindow(BitmapSource bitmap, string? existingFilePath = null)
    {
        InitializeComponent();
        _bitmap = bitmap;
        _backingFilePath = existingFilePath;
        PinnedImage.Source = bitmap;

        var wa = SystemParameters.WorkArea;
        var maxW = wa.Width * 0.65;
        var maxH = wa.Height * 0.65;
        var fit = Math.Min(1.0, Math.Min(maxW / Math.Max(1, bitmap.PixelWidth), maxH / Math.Max(1, bitmap.PixelHeight)));

        _baseWidth = Math.Max(140, bitmap.PixelWidth * fit);
        _baseHeight = Math.Max(100, bitmap.PixelHeight * fit);

        Width = _baseWidth + 16;
        Height = _baseHeight + 16;
        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Top + (wa.Height - Height) / 2;

        FileDragOutHelper.AttachDragOut(DragOutChip, EnsureDragFilePath);

        LocationChanged += (_, _) => RepositionRestoreChip();
        SizeChanged += (_, _) => RepositionRestoreChip();
        Closed += (_, _) =>
        {
            CloseRestoreChip();
            if (_ownsTempFile && !string.IsNullOrWhiteSpace(_backingFilePath))
            {
                try { if (File.Exists(_backingFilePath)) File.Delete(_backingFilePath); } catch { }
            }
        };

        UpdateStatusLabel();
    }

    private string? EnsureDragFilePath()
    {
        if (!string.IsNullOrWhiteSpace(_backingFilePath) && File.Exists(_backingFilePath))
            return _backingFilePath;

        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "down2u_pin_drag");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"pinned_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(_bitmap));
            using (var fs = File.Create(path))
                encoder.Save(fs);
            _backingFilePath = path;
            _ownsTempFile = true;
            return path;
        }
        catch
        {
            return null;
        }
    }

    private void UpdateStatusLabel()
    {
        if (ScaleOpacityLabel is null)
            return;
        ScaleOpacityLabel.Text = $"{(int)Math.Round(_zoomScale * 100)}% · {(int)Math.Round(Opacity * 100)}%";
    }

    private void DragArea_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isClickThrough)
            return;
        if (e.OriginalSource is DependencyObject d && IsDescendantOf(d, DragOutChip))
            return;
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private static bool IsDescendantOf(DependencyObject child, DependencyObject target)
    {
        var current = child;
        while (current is not null)
        {
            if (ReferenceEquals(current, target))
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void Window_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isClickThrough)
            return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            var nextOpacity = Math.Clamp(Opacity + (e.Delta > 0 ? 0.08 : -0.08), 0.2, 1.0);
            Opacity = nextOpacity;
            OpacitySlider.Value = nextOpacity;
            UpdateStatusLabel();
            e.Handled = true;
            return;
        }

        _zoomScale = Math.Clamp(_zoomScale + (e.Delta > 0 ? 0.1 : -0.1), 0.25, 3.0);
        var pad = _borderlessMode ? 0 : 16;
        Width = Math.Max(MinWidth, _baseWidth * _zoomScale + pad);
        Height = Math.Max(MinHeight, _baseHeight * _zoomScale + pad);
        UpdateStatusLabel();
        e.Handled = true;
    }

    private void OpacitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        Opacity = Math.Clamp(e.NewValue, 0.2, 1.0);
        UpdateStatusLabel();
    }

    private void Window_OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (!_isClickThrough)
            HoverToolbar.Visibility = Visibility.Visible;
    }

    private void Window_OnMouseLeave(object sender, MouseEventArgs e)
    {
        HoverToolbar.Visibility = Visibility.Collapsed;
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            TriggerCopy();
            e.Handled = true;
        }
        else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SaveRequested?.Invoke(this, _bitmap);
            e.Handled = true;
        }
    }

    private void TriggerCopy()
    {
        if (CopyRequested is not null)
            CopyRequested.Invoke(this, _bitmap);
        else
            CaptureBitmapHelper.CopyBitmapToClipboard(_bitmap);
    }

    private void ToggleBorder_OnClick(object sender, RoutedEventArgs e)
    {
        _borderlessMode = !_borderlessMode;
        if (_borderlessMode)
        {
            OuterFrame.Margin = new Thickness(0);
            OuterFrame.CornerRadius = new CornerRadius(0);
            OuterFrame.BorderThickness = new Thickness(0);
            OuterFrame.Effect = null;
        }
        else
        {
            OuterFrame.Margin = new Thickness(8);
            OuterFrame.CornerRadius = new CornerRadius(10);
            OuterFrame.BorderThickness = new Thickness(1.5);
            OuterFrame.Effect = new DropShadowEffect
            {
                BlurRadius = 20,
                ShadowDepth = 5,
                Opacity = 0.45,
                Color = Colors.Black
            };
        }
    }

    private void ToggleClickThrough_OnClick(object sender, RoutedEventArgs e)
    {
        SetClickThrough(!_isClickThrough);
    }

    public void SetClickThrough(bool enable)
    {
        _isClickThrough = enable;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, enable ? (ex | WS_EX_TRANSPARENT) : (ex & ~WS_EX_TRANSPARENT));
        }

        if (enable)
        {
            HoverToolbar.Visibility = Visibility.Collapsed;
            if (Opacity > 0.75)
            {
                Opacity = 0.65;
                OpacitySlider.Value = 0.65;
            }
            ShowRestoreChip();
        }
        else
        {
            CloseRestoreChip();
            if (Opacity < 0.9)
            {
                Opacity = 1.0;
                OpacitySlider.Value = 1.0;
            }
        }
    }

    private void ShowRestoreChip()
    {
        CloseRestoreChip();

        var restoreBtn = new Button
        {
            Content = LocalizationService.Instance["Capture_PinUnlockClickThrough"],
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
            Background = new SolidColorBrush(Color.FromArgb(230, 20, 22, 29)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(140, 167, 204, 247)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        restoreBtn.Click += (_, _) => SetClickThrough(false);

        var chip = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            Content = restoreBtn
        };
        _restoreChipWindow = chip;
        RepositionRestoreChip();
        chip.Show();
    }

    private void RepositionRestoreChip()
    {
        if (_restoreChipWindow is null)
            return;
        _restoreChipWindow.Left = Left + Math.Max(0, Width - 150);
        _restoreChipWindow.Top = Math.Max(0, Top - 28);
    }

    private void CloseRestoreChip()
    {
        if (_restoreChipWindow is not null)
        {
            try { _restoreChipWindow.Close(); } catch { }
            _restoreChipWindow = null;
        }
    }

    private void Ocr_OnClick(object sender, RoutedEventArgs e) => OcrRequested?.Invoke(this, _bitmap);
    private void Edit_OnClick(object sender, RoutedEventArgs e) => EditRequested?.Invoke(this, _bitmap);
    private void Copy_OnClick(object sender, RoutedEventArgs e) => TriggerCopy();
    private void Save_OnClick(object sender, RoutedEventArgs e) => SaveRequested?.Invoke(this, _bitmap);
    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
}
