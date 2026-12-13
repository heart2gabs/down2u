using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class HomeView : UserControl
{
    private RecentDownloadItemViewModel? _selectedRecentItem;
    private HomeViewModel? _boundVm;

    public HomeView()
    {
        InitializeComponent();
        PreviewKeyDown += HomeView_OnPreviewKeyDown;
        SizeChanged += HomeView_OnSizeChanged;
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => ResetAllScrolls();
        Loaded += (_, _) => UpdateResponsiveHeroSubActionLayout(ActualWidth);
        Unloaded += (_, _) =>
        {
            if (DataContext is HomeViewModel vm)
                vm.StopAudioPreview();
        };
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;

        _boundVm = e.NewValue as HomeViewModel;
        if (_boundVm is not null)
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HomeViewModel.IsPlatformsDialogOpen))
            ScrollResetHelper.ResetScrollViewer(PlatformsDialogScrollViewer);
    }

    public void ResetAllScrolls()
    {
        ScrollResetHelper.ResetScrollViewer(MainScrollViewer);
        ScrollResetHelper.ResetScrollViewer(PlatformsDialogScrollViewer);
        ScrollResetHelper.ResetAllScrollViewers(this);
    }

    private void HomeView_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            UpdateResponsiveHeroSubActionLayout(e.NewSize.Width);
    }

    private void UpdateResponsiveHeroSubActionLayout(double viewWidth)
    {
        if (CategoryHintBorder is null)
            return;

        // On narrow Windows 11 Snap widths (< 740px inner view width), drop the category segmented pill
        // cleanly onto a second row so Portuguese/Spanish/English labels never clip.
        var isNarrow = viewWidth > 0 && viewWidth < 740;
        if (isNarrow)
        {
            Grid.SetRow(CategoryHintBorder, 1);
            Grid.SetColumn(CategoryHintBorder, 0);
            Grid.SetColumnSpan(CategoryHintBorder, 3);
            CategoryHintBorder.HorizontalAlignment = HorizontalAlignment.Left;
            CategoryHintBorder.Margin = new Thickness(0, 10, 0, 0);
        }
        else
        {
            Grid.SetRow(CategoryHintBorder, 0);
            Grid.SetColumn(CategoryHintBorder, 1);
            Grid.SetColumnSpan(CategoryHintBorder, 1);
            CategoryHintBorder.HorizontalAlignment = HorizontalAlignment.Center;
            CategoryHintBorder.Margin = new Thickness(0);
        }
    }

    private void AudioPreviewSlider_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider && DataContext is HomeViewModel vm)
        {
            vm.SeekAudioPreview(slider.Value);
        }
    }

    private void HomeView_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase &&
            _selectedRecentItem is { CanOpenFile: true } item &&
            DataContext is HomeViewModel vm)
        {
            vm.CopyRecentFileCommand.Execute(item);
            e.Handled = true;
        }
    }

    public void FocusUrlInput()
    {
        UrlTextBox.Focus();
        UrlTextBox.SelectAll();
    }

    private void UrlTextBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not HomeViewModel vm)
            return;

        if (vm.IsCurrentUrlAnalyzed && vm.CanStartDownload && vm.StartDownloadCommand.CanExecute(null))
        {
            vm.StartDownloadCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (vm.CanAnalyze && vm.AnalyzeCommand.CanExecute(null))
        {
            vm.AnalyzeCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ClipInput_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is HomeViewModel vm && vm.CanStartDownload && vm.StartDownloadCommand.CanExecute(null))
        {
            vm.StartDownloadCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void BatchUrlsTextBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            DataContext is HomeViewModel vm &&
            vm.CanEnqueueBatch &&
            vm.EnqueueBatchCommand.CanExecute(null))
        {
            vm.EnqueueBatchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void PlatformsBackdrop_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) && DataContext is HomeViewModel vm)
        {
            vm.ClosePlatformsDialogCommand.Execute(null);
        }
    }

    private void RecentItem_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RecentDownloadItemViewModel item })
        {
            _selectedRecentItem = item;
            if (e.ClickCount == 2 && item.CanOpenFile && DataContext is HomeViewModel vm)
            {
                vm.OpenRecentFileCommand.Execute(item);
                e.Handled = true;
            }
        }
    }

    private void RecentOverflowButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;

        // Open the parent row Border's ContextMenu anchored cleanly to the "..." button
        DependencyObject? current = btn;
        while (current is not null)
        {
            if (current is Border b && b.ContextMenu is not null)
            {
                b.ContextMenu.PlacementTarget = b;
                b.ContextMenu.Placement = PlacementMode.MousePoint;
                b.ContextMenu.DataContext = b.DataContext;
                b.ContextMenu.IsOpen = true;
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }
    }

    private void FolderShortcutsButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || DataContext is not HomeViewModel vm)
            return;

        var loc = LocalizationService.Instance;
        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = PlacementMode.Bottom
        };

        var pinItem = new MenuItem
        {
            Header = vm.IsCurrentFolderFavorite
                ? loc["Folder_UnpinFavorite"]
                : loc["Folder_PinFavorite"]
        };
        pinItem.Click += (_, _) => vm.ToggleCurrentFolderFavoriteCommand.Execute(null);
        menu.Items.Add(pinItem);

        if (vm.FavoriteOutputDirectories.Count > 0)
        {
            menu.Items.Add(new Separator());
            var favHeader = new MenuItem { Header = loc["Folder_FavoritesHeader"], IsEnabled = false };
            menu.Items.Add(favHeader);
            foreach (var dir in vm.FavoriteOutputDirectories)
            {
                var path = dir;
                var item = new MenuItem { Header = $"★  {ShortenFolderLabel(path)}", ToolTip = path };
                item.Click += (_, _) => vm.SelectOutputDirectoryCommand.Execute(path);
                menu.Items.Add(item);
            }
        }

        if (vm.RecentOutputDirectories.Count > 0)
        {
            menu.Items.Add(new Separator());
            var recHeader = new MenuItem { Header = loc["Folder_RecentHeader"], IsEnabled = false };
            menu.Items.Add(recHeader);
            foreach (var dir in vm.RecentOutputDirectories)
            {
                var path = dir;
                var item = new MenuItem { Header = ShortenFolderLabel(path), ToolTip = path };
                item.Click += (_, _) => vm.SelectOutputDirectoryCommand.Execute(path);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator());
        var browseItem = new MenuItem { Header = loc["Folder_BrowseOther"] };
        browseItem.Click += (_, _) => vm.BrowseOutputDirectoryCommand.Execute(null);
        menu.Items.Add(browseItem);

        menu.IsOpen = true;
    }

    private static string ShortenFolderLabel(string path)
    {
        if (path.Length <= 46)
            return path;
        return "..." + path[^43..];
    }
}
