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
        if (e.Key == Key.Enter && DataContext is HomeViewModel vm && vm.AnalyzeCommand.CanExecute(null))
        {
            vm.AnalyzeCommand.Execute(null);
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
