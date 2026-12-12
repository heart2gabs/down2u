using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class DownloadsView : UserControl
{
    public DownloadsView()
    {
        InitializeComponent();
    }

    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void DownloadItem_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 &&
            sender is FrameworkElement { DataContext: DownloadItemViewModel item } &&
            item.CanOpenFile)
        {
            item.OpenFileCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void DownloadsListBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase ||
            DownloadsListBox.SelectedItem is not DownloadItemViewModel item)
            return;

        if (e.Key == Key.Space && item.CanOpenFile)
        {
            item.ViewInViewerCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.C &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            item.CanOpenFile)
        {
            item.CopyFileCommand.Execute(null);
            e.Handled = true;
        }
    }
}
