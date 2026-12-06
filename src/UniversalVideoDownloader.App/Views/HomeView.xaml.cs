using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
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
        if (e.ClickCount == 2 &&
            sender is FrameworkElement { DataContext: RecentDownloadItemViewModel item } &&
            item.CanOpenFile &&
            DataContext is HomeViewModel vm)
        {
            vm.OpenRecentFileCommand.Execute(item);
            e.Handled = true;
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
                b.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                b.ContextMenu.DataContext = b.DataContext;
                b.ContextMenu.IsOpen = true;
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }
    }
}
