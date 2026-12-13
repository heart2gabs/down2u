using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using UniversalVideoDownloader.App.Services;

namespace UniversalVideoDownloader.App.Views.Capture;

public partial class PinnedCaptureWindow : Window
{
    private readonly BitmapSource _bitmap;
    private readonly double _baseWidth;
    private readonly double _baseHeight;
    private double _zoomScale = 1.0;

    public event EventHandler<BitmapSource>? CopyRequested;
    public event EventHandler<BitmapSource>? SaveRequested;

    public PinnedCaptureWindow(BitmapSource bitmap)
    {
        InitializeComponent();
        _bitmap = bitmap;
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

        UpdateStatusLabel();
    }

    private void UpdateStatusLabel()
    {
        if (ScaleOpacityLabel is null)
            return;
        ScaleOpacityLabel.Text = $"{(int)Math.Round(_zoomScale * 100)}% · {(int)Math.Round(Opacity * 100)}%";
    }

    private void DragArea_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void Window_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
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
        Width = Math.Max(MinWidth, _baseWidth * _zoomScale + 16);
        Height = Math.Max(MinHeight, _baseHeight * _zoomScale + 16);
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

    private void Copy_OnClick(object sender, RoutedEventArgs e)
    {
        TriggerCopy();
    }

    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        SaveRequested?.Invoke(this, _bitmap);
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
}
