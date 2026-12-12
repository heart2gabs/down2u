using System.Windows.Controls;

namespace UniversalVideoDownloader.App.Views;

public partial class ToolsView : UserControl
{
    public ToolsView()
    {
        InitializeComponent();
    }

    public void FocusSearch()
    {
        SearchBox?.Focus();
        SearchBox?.SelectAll();
    }
}
