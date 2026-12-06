using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class HistoryView : UserControl
{
    public HistoryView()
    {
        InitializeComponent();
    }

    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void HistoryItem_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 &&
            sender is FrameworkElement { DataContext: HistoryItemViewModel item } &&
            item.FileExists &&
            DataContext is HistoryViewModel vm)
        {
            vm.OpenFileCommand.Execute(item);
            e.Handled = true;
        }
    }
}
