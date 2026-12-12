using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class MediaViewerOverlay : UserControl
{
    private MediaViewerViewModel? _boundVm;
    private readonly DispatcherTimer _timer;
    private bool _isDragging;
    private bool _suppressSeek;

    public MediaViewerOverlay()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick += Timer_OnTick;
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => ReleasePlayer();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.MediaSourceChanged -= OnMediaSourceChanged;
            _boundVm.ReleaseMediaRequested -= OnReleaseMediaRequested;
            _boundVm.TogglePlaybackRequested -= OnTogglePlaybackRequested;
        }

        _boundVm = e.NewValue as MediaViewerViewModel;
        if (_boundVm is not null)
        {
            _boundVm.MediaSourceChanged += OnMediaSourceChanged;
            _boundVm.ReleaseMediaRequested += OnReleaseMediaRequested;
            _boundVm.TogglePlaybackRequested += OnTogglePlaybackRequested;
        }
    }

    private void OnMediaSourceChanged(object? sender, string? filePath) =>
        Dispatcher.BeginInvoke(() => LoadMedia(filePath));

    private void OnReleaseMediaRequested(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(ReleasePlayer);

    private void OnTogglePlaybackRequested(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(TogglePlayPause);

    private void LoadMedia(string? filePath)
    {
        ReleasePlayer();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || _boundVm is null)
            return;

        try
        {
            ViewerPlayer.Source = new Uri(Path.GetFullPath(filePath), UriKind.Absolute);
            ViewerPlayer.Position = TimeSpan.Zero;
            ViewerPlayer.Play();
            _timer.Start();
            _boundVm.IsPlaying = true;
            ViewerPlayGlyph.Text = "\uE769";
        }
        catch
        {
            ReleasePlayer();
        }
    }

    private void ReleasePlayer()
    {
        _timer.Stop();
        try
        {
            ViewerPlayer.Stop();
            ViewerPlayer.Close();
            ViewerPlayer.Source = null;
        }
        catch
        {
            // Best-effort cleanup so file handles are released cleanly
        }

        if (_boundVm is not null)
            _boundVm.IsPlaying = false;
        if (ViewerPlayGlyph is not null)
            ViewerPlayGlyph.Text = "\uE768";
    }

    private void ViewerPlayer_OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (_boundVm is not null && ViewerPlayer.NaturalDuration.HasTimeSpan)
            _boundVm.DurationSeconds = ViewerPlayer.NaturalDuration.TimeSpan.TotalSeconds;
    }

    private void ViewerPlayer_OnMediaEnded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        try { ViewerPlayer.Pause(); } catch { }
        if (_boundVm is not null)
            _boundVm.IsPlaying = false;
        ViewerPlayGlyph.Text = "\uE768";
    }

    private void Timer_OnTick(object? sender, EventArgs e)
    {
        if (_isDragging || _boundVm is null || ViewerPlayer.Source is null)
            return;

        _suppressSeek = true;
        try
        {
            _boundVm.PositionSeconds = ViewerPlayer.Position.TotalSeconds;
        }
        finally
        {
            _suppressSeek = false;
        }
    }

    private void PlayPauseButton_OnClick(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void TogglePlayPause()
    {
        if (_boundVm is null || ViewerPlayer.Source is null)
            return;

        if (_boundVm.IsPlaying)
        {
            ViewerPlayer.Pause();
            _timer.Stop();
            _boundVm.IsPlaying = false;
            ViewerPlayGlyph.Text = "\uE768";
        }
        else
        {
            if (_boundVm.DurationSeconds > 0 && _boundVm.PositionSeconds >= _boundVm.DurationSeconds - 0.15)
                ViewerPlayer.Position = TimeSpan.Zero;
            ViewerPlayer.Play();
            _timer.Start();
            _boundVm.IsPlaying = true;
            ViewerPlayGlyph.Text = "\uE769";
        }
    }

    private void ViewerSeekSlider_OnDragStarted(object sender, DragStartedEventArgs e) => _isDragging = true;

    private void ViewerSeekSlider_OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isDragging = false;
        if (ViewerPlayer.Source is not null)
            ViewerPlayer.Position = TimeSpan.FromSeconds(Math.Max(0, ViewerSeekSlider.Value));
    }

    private void ViewerSeekSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSeek || ViewerPlayer.Source is null)
            return;
        if (_isDragging || Mouse.LeftButton == MouseButtonState.Pressed)
            ViewerPlayer.Position = TimeSpan.FromSeconds(Math.Max(0, e.NewValue));
    }

    private void ImageStage_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_boundVm is null || !_boundVm.IsImage)
            return;

        if (e.Delta > 0)
            _boundVm.ZoomInCommand.Execute(null);
        else if (e.Delta < 0)
            _boundVm.ZoomOutCommand.Execute(null);
        e.Handled = true;
    }

    private void LightboxBackdrop_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
            _boundVm?.CloseCommand.Execute(null);
    }
}
