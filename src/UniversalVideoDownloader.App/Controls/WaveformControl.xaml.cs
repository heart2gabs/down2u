using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.App.Controls;

/// <summary>
/// Lightweight native WPF audio waveform viewer and interactive scrubber.
/// Renders amplitude peaks directly via DrawingContext with In/Out trim selection shading,
/// click/drag scrubbing, and hover timestamp preview.
/// </summary>
public partial class WaveformControl : UserControl
{
    private readonly WaveformDrawingVisualHost _canvas;
    private bool _isScrubbing;
    private double? _hoverX;

    public event EventHandler<double>? SeekRequested;

    public static readonly DependencyProperty PeaksProperty = DependencyProperty.Register(
        nameof(Peaks),
        typeof(IReadOnlyList<float>),
        typeof(WaveformControl),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty DurationSecondsProperty = DependencyProperty.Register(
        nameof(DurationSeconds),
        typeof(double),
        typeof(WaveformControl),
        new PropertyMetadata(0.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty PositionSecondsProperty = DependencyProperty.Register(
        nameof(PositionSeconds),
        typeof(double),
        typeof(WaveformControl),
        new PropertyMetadata(0.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty TrimStartSecondsProperty = DependencyProperty.Register(
        nameof(TrimStartSeconds),
        typeof(double?),
        typeof(WaveformControl),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty TrimEndSecondsProperty = DependencyProperty.Register(
        nameof(TrimEndSeconds),
        typeof(double?),
        typeof(WaveformControl),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsLoadingProperty = DependencyProperty.Register(
        nameof(IsLoading),
        typeof(bool),
        typeof(WaveformControl),
        new PropertyMetadata(false, OnIsLoadingChanged));

    public IReadOnlyList<float>? Peaks
    {
        get => (IReadOnlyList<float>?)GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    public double DurationSeconds
    {
        get => (double)GetValue(DurationSecondsProperty);
        set => SetValue(DurationSecondsProperty, value);
    }

    public double PositionSeconds
    {
        get => (double)GetValue(PositionSecondsProperty);
        set => SetValue(PositionSecondsProperty, value);
    }

    public double? TrimStartSeconds
    {
        get => (double?)GetValue(TrimStartSecondsProperty);
        set => SetValue(TrimStartSecondsProperty, value);
    }

    public double? TrimEndSeconds
    {
        get => (double?)GetValue(TrimEndSecondsProperty);
        set => SetValue(TrimEndSecondsProperty, value);
    }

    public bool IsLoading
    {
        get => (bool)GetValue(IsLoadingProperty);
        set => SetValue(IsLoadingProperty, value);
    }

    public WaveformControl()
    {
        InitializeComponent();
        _canvas = new WaveformDrawingVisualHost(this);
        CanvasSurface.Child = _canvas;
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WaveformControl ctrl)
            ctrl._canvas.InvalidateVisual();
    }

    private static void OnIsLoadingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WaveformControl ctrl)
        {
            ctrl.LoadingOverlay.Visibility = ctrl.IsLoading ? Visibility.Visible : Visibility.Collapsed;
            ctrl._canvas.InvalidateVisual();
        }
    }

    private void WaveformHost_OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        _canvas.InvalidateVisual();

    private void WaveformHost_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DurationSeconds <= 0)
            return;

        _isScrubbing = true;
        WaveformHost.CaptureMouse();
        EmitSeekAtPosition(e.GetPosition(WaveformHost).X);
        e.Handled = true;
    }

    private void WaveformHost_OnMouseMove(object sender, MouseEventArgs e)
    {
        var width = WaveformHost.ActualWidth;
        if (width <= 2 || DurationSeconds <= 0)
        {
            HoverTimeBadge.Visibility = Visibility.Collapsed;
            return;
        }

        var x = Math.Clamp(e.GetPosition(WaveformHost).X, 0, width);
        _hoverX = x;
        var hoverSec = (x / width) * DurationSeconds;

        HoverTimeText.Text = ByteFormatter.FormatTimestamp(hoverSec, alwaysIncludeHours: DurationSeconds >= 3600);
        var badgeX = Math.Clamp(x - 24, 4, Math.Max(4, width - 64));
        HoverTimeBadge.Margin = new Thickness(badgeX, 4, 0, 0);
        HoverTimeBadge.Visibility = Visibility.Visible;

        if (_isScrubbing && e.LeftButton == MouseButtonState.Pressed)
        {
            EmitSeekAtPosition(x);
        }

        _canvas.InvalidateVisual();
    }

    private void WaveformHost_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isScrubbing)
            return;

        _isScrubbing = false;
        if (WaveformHost.IsMouseCaptured)
            WaveformHost.ReleaseMouseCapture();
        EmitSeekAtPosition(e.GetPosition(WaveformHost).X);
        e.Handled = true;
    }

    private void WaveformHost_OnMouseLeave(object sender, MouseEventArgs e)
    {
        _hoverX = null;
        HoverTimeBadge.Visibility = Visibility.Collapsed;
        _canvas.InvalidateVisual();
    }

    private void EmitSeekAtPosition(double x)
    {
        var width = WaveformHost.ActualWidth;
        if (width <= 2 || DurationSeconds <= 0)
            return;

        var ratio = Math.Clamp(x / width, 0.0, 1.0);
        SeekRequested?.Invoke(this, ratio * DurationSeconds);
    }

    private void RenderWaveform(DrawingContext dc, double width, double height)
    {
        if (width <= 4 || height <= 4)
            return;

        var accentBrush = TryFindResource("AccentBrush") as Brush ?? Brushes.DeepSkyBlue;
        var waveUnplayedBrush = TryFindResource("TextTertiaryBrush") as Brush ?? Brushes.Gray;
        var subtleOverlayBrush = TryFindResource("AccentSubtleBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(40, 167, 204, 247));
        var playheadBrush = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.White;
        var hairlineBrush = TryFindResource("HairlineBorderBrush") as Brush ?? Brushes.DarkGray;

        var centerY = height / 2.0;
        var duration = DurationSeconds;
        var hasDuration = duration > 0.01;

        // Draw subtle center axis line
        var centerPen = new Pen(hairlineBrush, 1.0);
        dc.DrawLine(centerPen, new Point(0, centerY), new Point(width, centerY));

        // Compute In/Out trim selection overlay coordinates
        double? trimStartX = null;
        double? trimEndX = null;
        var hasTrim = hasDuration && (TrimStartSeconds.HasValue || TrimEndSeconds.HasValue);
        if (hasTrim)
        {
            var s = Math.Clamp(TrimStartSeconds ?? 0, 0, duration);
            var e = Math.Clamp(TrimEndSeconds ?? duration, s, duration);
            trimStartX = (s / duration) * width;
            trimEndX = (e / duration) * width;

            var selWidth = Math.Max(0, trimEndX.Value - trimStartX.Value);
            if (selWidth > 0.5)
            {
                dc.DrawRectangle(subtleOverlayBrush, null, new Rect(trimStartX.Value, 0, selWidth, height));
            }
        }

        var peaks = Peaks;
        if (peaks is not null && peaks.Count > 0)
        {
            var count = peaks.Count;
            var slotWidth = width / count;
            var barWidth = Math.Max(1.2, Math.Min(4.0, slotWidth * 0.68));
            var maxBarHalfHeight = Math.Max(4.0, (height - 14.0) / 2.0);
            var playheadX = hasDuration ? Math.Clamp(PositionSeconds / duration, 0.0, 1.0) * width : -1.0;

            var dimmedBrush = waveUnplayedBrush.CloneCurrentValue();
            dimmedBrush.Opacity = 0.28;
            if (dimmedBrush.CanFreeze) dimmedBrush.Freeze();

            var unplayedCloned = waveUnplayedBrush.CloneCurrentValue();
            unplayedCloned.Opacity = 0.62;
            if (unplayedCloned.CanFreeze) unplayedCloned.Freeze();

            for (var i = 0; i < count; i++)
            {
                var xCenter = (i + 0.5) * slotWidth;
                var amp = Math.Clamp(peaks[i], 0.03f, 1.0f);
                var halfH = Math.Max(1.5, amp * maxBarHalfHeight);
                var rect = new Rect(xCenter - (barWidth / 2.0), centerY - halfH, barWidth, halfH * 2.0);

                var outsideTrim = hasTrim && (xCenter < trimStartX!.Value || xCenter > trimEndX!.Value);
                Brush barBrush;
                if (outsideTrim)
                {
                    barBrush = dimmedBrush;
                }
                else if (xCenter <= playheadX)
                {
                    barBrush = accentBrush;
                }
                else
                {
                    barBrush = unplayedCloned;
                }

                dc.DrawRoundedRectangle(barBrush, null, rect, 1.0, 1.0);
            }
        }

        // Draw In / Out boundary edge markers
        if (hasTrim)
        {
            var trimEdgePen = new Pen(accentBrush, 1.8);
            if (TrimStartSeconds.HasValue && trimStartX.HasValue)
            {
                dc.DrawLine(trimEdgePen, new Point(trimStartX.Value, 0), new Point(trimStartX.Value, height));
                dc.DrawRoundedRectangle(accentBrush, null, new Rect(trimStartX.Value - 3, 0, 6, 8), 2, 2);
            }

            if (TrimEndSeconds.HasValue && trimEndX.HasValue)
            {
                dc.DrawLine(trimEdgePen, new Point(trimEndX.Value, 0), new Point(trimEndX.Value, height));
                dc.DrawRoundedRectangle(accentBrush, null, new Rect(trimEndX.Value - 3, 0, 6, 8), 2, 2);
            }
        }

        // Hover vertical hairline
        if (_hoverX.HasValue && hasDuration)
        {
            var hoverBrush = playheadBrush.CloneCurrentValue();
            hoverBrush.Opacity = 0.35;
            if (hoverBrush.CanFreeze) hoverBrush.Freeze();
            dc.DrawLine(new Pen(hoverBrush, 1.0), new Point(_hoverX.Value, 0), new Point(_hoverX.Value, height));
        }

        // Live playhead cursor
        if (hasDuration && PositionSeconds >= 0)
        {
            var px = Math.Clamp(PositionSeconds / duration, 0.0, 1.0) * width;
            dc.DrawLine(new Pen(playheadBrush, 1.8), new Point(px, 0), new Point(px, height));
        }
    }

    private sealed class WaveformDrawingVisualHost : FrameworkElement
    {
        private readonly WaveformControl _owner;

        public WaveformDrawingVisualHost(WaveformControl owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            _owner.RenderWaveform(drawingContext, ActualWidth, ActualHeight);
        }
    }
}
