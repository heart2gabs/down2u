using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class ConverterView : UserControl
{
    private ConverterViewModel? _boundVm;
    private readonly DispatcherTimer _positionTimer;
    private bool _isDraggingSlider;
    private bool _suppressSliderSeek;

    public ConverterView()
    {
        InitializeComponent();
        _positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _positionTimer.Tick += PositionTimer_OnTick;
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => ResetAllScrolls();
        Unloaded += (_, _) => ReleaseMediaElement();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.PreviewSourceChanged -= OnPreviewSourceChanged;
            _boundVm.ReleasePreviewMediaRequested -= OnReleasePreviewMediaRequested;
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _boundVm = e.NewValue as ConverterViewModel;
        if (_boundVm is not null)
        {
            _boundVm.PreviewSourceChanged += OnPreviewSourceChanged;
            _boundVm.ReleasePreviewMediaRequested += OnReleasePreviewMediaRequested;
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConverterViewModel.SelectedConverterCategory))
            ResetAllScrolls();
    }

    public void ResetAllScrolls()
    {
        ScrollResetHelper.ResetScrollViewer(MainScrollViewer);
        ScrollResetHelper.ResetAllScrollViewers(this);
    }

    private void OnPreviewSourceChanged(object? sender, string? filePath)
    {
        Dispatcher.BeginInvoke(() => LoadPreviewSource(filePath));
    }

    private void OnReleasePreviewMediaRequested(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(ReleaseMediaElement);
    }

    private void LoadPreviewSource(string? filePath)
    {
        ReleaseMediaElement();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || _boundVm is null)
            return;

        try
        {
            PreviewPlayer.Source = new Uri(Path.GetFullPath(filePath), UriKind.Absolute);
            PreviewPlayer.Position = TimeSpan.Zero;
            PreviewPlayer.Play();
            PreviewPlayer.Pause();
            _boundVm.IsPreviewPlaying = false;
            PlayPauseGlyph.Text = "\uE768";
        }
        catch
        {
            ReleaseMediaElement();
        }
    }

    private void ReleaseMediaElement()
    {
        _positionTimer.Stop();
        try
        {
            PreviewPlayer.Stop();
            PreviewPlayer.Close();
            PreviewPlayer.Source = null;
        }
        catch
        {
            // Best-effort native MediaElement cleanup
        }

        if (_boundVm is not null)
            _boundVm.IsPreviewPlaying = false;
        if (PlayPauseGlyph is not null)
            PlayPauseGlyph.Text = "\uE768";
    }

    private void PreviewPlayer_OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (_boundVm is null) return;
        if (PreviewPlayer.NaturalDuration.HasTimeSpan)
        {
            _boundVm.PreviewDurationSeconds = PreviewPlayer.NaturalDuration.TimeSpan.TotalSeconds;
        }
    }

    private void PreviewPlayer_OnMediaEnded(object sender, RoutedEventArgs e)
    {
        _positionTimer.Stop();
        try { PreviewPlayer.Pause(); } catch { }
        if (_boundVm is not null)
            _boundVm.IsPreviewPlaying = false;
        PlayPauseGlyph.Text = "\uE768";
    }

    private void AudioWaveformControl_OnSeekRequested(object? sender, double targetSeconds)
    {
        SeekToSeconds(targetSeconds);
    }

    private void PositionTimer_OnTick(object? sender, EventArgs e)
    {
        if (_isDraggingSlider || _boundVm is null || PreviewPlayer.Source is null)
            return;

        _suppressSliderSeek = true;
        try
        {
            _boundVm.PreviewPositionSeconds = PreviewPlayer.Position.TotalSeconds;
        }
        finally
        {
            _suppressSliderSeek = false;
        }
    }

    private void PlayPauseButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_boundVm is null || PreviewPlayer.Source is null)
            return;

        if (_boundVm.IsPreviewPlaying)
        {
            PreviewPlayer.Pause();
            _positionTimer.Stop();
            _boundVm.IsPreviewPlaying = false;
            PlayPauseGlyph.Text = "\uE768";
        }
        else
        {
            PreviewPlayer.Play();
            _positionTimer.Start();
            _boundVm.IsPreviewPlaying = true;
            PlayPauseGlyph.Text = "\uE769";
        }
    }

    private void StepBackButton_OnClick(object sender, RoutedEventArgs e) => SeekRelative(-1.0);
    private void StepForwardButton_OnClick(object sender, RoutedEventArgs e) => SeekRelative(1.0);

    private void SeekRelative(double deltaSeconds)
    {
        if (_boundVm is null || PreviewPlayer.Source is null)
            return;

        var max = Math.Max(0, _boundVm.PreviewDurationSeconds);
        var next = Math.Clamp(_boundVm.PreviewPositionSeconds + deltaSeconds, 0, max);
        SeekToSeconds(next);
    }

    private void SeekToSeconds(double seconds)
    {
        if (_boundVm is null || PreviewPlayer.Source is null)
            return;

        _suppressSliderSeek = true;
        try
        {
            PreviewPlayer.Position = TimeSpan.FromSeconds(Math.Max(0, seconds));
            _boundVm.PreviewPositionSeconds = Math.Max(0, seconds);
        }
        finally
        {
            _suppressSliderSeek = false;
        }
    }

    private void PreviewScrubSlider_OnDragStarted(object sender, DragStartedEventArgs e)
    {
        _isDraggingSlider = true;
    }

    private void PreviewScrubSlider_OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isDraggingSlider = false;
        if (PreviewPlayer.Source is not null)
        {
            PreviewPlayer.Position = TimeSpan.FromSeconds(Math.Max(0, PreviewScrubSlider.Value));
        }
    }

    private void PreviewScrubSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderSeek || PreviewPlayer.Source is null)
            return;

        if (_isDraggingSlider || Mouse.LeftButton == MouseButtonState.Pressed)
        {
            PreviewPlayer.Position = TimeSpan.FromSeconds(Math.Max(0, e.NewValue));
        }
    }

    private void DropZone_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ConverterViewModel vm && vm.BrowseFilesCommand.CanExecute(null) && !vm.IsConverting)
        {
            vm.BrowseFilesCommand.Execute(null);
        }
    }

    private void ConverterInput_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter &&
            DataContext is ConverterViewModel vm &&
            vm.CanStartConvert &&
            vm.ConvertAllCommand.CanExecute(null))
        {
            vm.ConvertAllCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ConverterItem_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 &&
            sender is FrameworkElement { DataContext: ConverterItemViewModel item } &&
            item.CanOpenOutput &&
            DataContext is ConverterViewModel vm)
        {
            vm.OpenOutputFileCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void ConverterListBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase)
            return;

        if (e.Key == Key.Space &&
            DataContext is ConverterViewModel vmSpace &&
            vmSpace.SelectedItem is not null)
        {
            vmSpace.ViewItemInViewerCommand.Execute(vmSpace.SelectedItem);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.C &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            DataContext is ConverterViewModel vm &&
            vm.SelectedItem is not null)
        {
            vm.CopyOutputFileCommand.Execute(vm.SelectedItem);
            e.Handled = true;
        }
    }

    private void FolderShortcutsButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || DataContext is not ConverterViewModel vm)
            return;

        var loc = LocalizationService.Instance;
        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = PlacementMode.Bottom
        };

        var pinItem = new MenuItem
        {
            Header = vm.IsCurrentCustomFolderFavorite
                ? loc["Folder_UnpinFavorite"]
                : loc["Folder_PinFavorite"]
        };
        pinItem.Click += (_, _) => vm.ToggleCurrentCustomFolderFavoriteCommand.Execute(null);
        menu.Items.Add(pinItem);

        if (vm.FavoriteOutputDirectories.Count > 0)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = loc["Folder_FavoritesHeader"], IsEnabled = false });
            foreach (var dir in vm.FavoriteOutputDirectories)
            {
                var path = dir;
                var item = new MenuItem { Header = $"★  {ShortenFolderLabel(path)}", ToolTip = path };
                item.Click += (_, _) => vm.SelectCustomOutputDirectoryCommand.Execute(path);
                menu.Items.Add(item);
            }
        }

        if (vm.RecentOutputDirectories.Count > 0)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = loc["Folder_RecentHeader"], IsEnabled = false });
            foreach (var dir in vm.RecentOutputDirectories)
            {
                var path = dir;
                var item = new MenuItem { Header = ShortenFolderLabel(path), ToolTip = path };
                item.Click += (_, _) => vm.SelectCustomOutputDirectoryCommand.Execute(path);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator());
        var browseItem = new MenuItem { Header = loc["Folder_BrowseOther"] };
        browseItem.Click += (_, _) => vm.BrowseOutputDirectoryCommand.Execute(null);
        menu.Items.Add(browseItem);

        menu.IsOpen = true;
    }

    private static string ShortenFolderLabel(string path) =>
        path.Length <= 46 ? path : "..." + path[^43..];
}
