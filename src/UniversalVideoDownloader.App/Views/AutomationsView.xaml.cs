using System.Windows.Controls;

namespace UniversalVideoDownloader.App.Views;

public partial class AutomationsView : UserControl
{
    public AutomationsView()
    {
        InitializeComponent();
    }

    public void FocusSearch()
    {
        if (SearchBox is not null && SearchBox.IsVisible)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
    }
}
