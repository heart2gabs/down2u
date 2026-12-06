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
}
