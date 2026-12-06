using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class ConverterView : UserControl
{
    public ConverterView()
    {
        InitializeComponent();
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
}
