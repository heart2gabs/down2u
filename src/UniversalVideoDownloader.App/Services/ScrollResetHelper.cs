using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace UniversalVideoDownloader.App.Services;

/// <summary>
/// Resets every <see cref="ScrollViewer"/> inside a view (including internal ScrollViewers
/// owned by <see cref="ListBox"/> / <see cref="ListView"/> controls) cleanly back to the top-left.
/// </summary>
public static class ScrollResetHelper
{
    public static void ResetAllScrollViewers(DependencyObject? root)
    {
        if (root is null)
            return;

        ResetVisualTreeScrollViewers(root);

        // Also schedule one Loaded-priority pass so newly visible or re-measured tabs
        // always settle at VerticalOffset = 0 after WPF completes its layout pass.
        if (root is FrameworkElement fe)
        {
            fe.Dispatcher.BeginInvoke(() => ResetVisualTreeScrollViewers(fe), DispatcherPriority.Loaded);
        }
    }

    public static void ResetScrollViewer(ScrollViewer? scrollViewer)
    {
        if (scrollViewer is null)
            return;

        scrollViewer.ScrollToVerticalOffset(0);
        scrollViewer.ScrollToHorizontalOffset(0);
        scrollViewer.ScrollToTop();
        scrollViewer.ScrollToLeftEnd();
    }

    private static void ResetVisualTreeScrollViewers(DependencyObject current)
    {
        if (current is ScrollViewer sv)
        {
            ResetScrollViewer(sv);
        }

        if (current is not Visual && current is not Visual3D)
            return;

        var count = VisualTreeHelper.GetChildrenCount(current);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(current, i);
            if (child is not null)
                ResetVisualTreeScrollViewers(child);
        }
    }
}
