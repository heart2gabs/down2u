using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace UniversalVideoDownloader.App.Services;

/// <summary>
/// Resets <see cref="ScrollViewer"/> containers back to the top-left without
/// redundant visual-tree traversals or layout invalidation when already at (0, 0).
/// </summary>
public static class ScrollResetHelper
{
    public static void ResetAllScrollViewers(DependencyObject? root)
    {
        if (root is null)
            return;

        ResetVisualTreeScrollViewers(root);

        // Only defer a Loaded-priority reset if the element has not finished its first load yet.
        if (root is FrameworkElement { IsLoaded: false } fe)
        {
            fe.Dispatcher.BeginInvoke(() => ResetVisualTreeScrollViewers(fe), DispatcherPriority.Loaded);
        }
    }

    public static void ResetScrollViewer(ScrollViewer? scrollViewer)
    {
        if (scrollViewer is null)
            return;

        if (scrollViewer.VerticalOffset > 0)
            scrollViewer.ScrollToVerticalOffset(0);
        if (scrollViewer.HorizontalOffset > 0)
            scrollViewer.ScrollToHorizontalOffset(0);
    }

    /// <summary>
    /// Finds the first owned <see cref="ScrollViewer"/> inside a templated control (e.g. <see cref="ListBox"/>)
    /// so callers can cache it and perform O(1) resets without traversing the entire view visual tree.
    /// </summary>
    public static ScrollViewer? FindDescendantScrollViewer(DependencyObject? root)
    {
        if (root is null)
            return null;

        if (root is ScrollViewer sv)
            return sv;

        if (root is not Visual && root is not Visual3D)
            return null;

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is null or TextBoxBase or ComboBox or ButtonBase)
                continue;

            var found = FindDescendantScrollViewer(child);
            if (found is not null)
                return found;
        }

        return null;
    }

    private static void ResetVisualTreeScrollViewers(DependencyObject current)
    {
        if (current is UIElement { Visibility: not Visibility.Visible })
            return;

        if (current is ScrollViewer sv)
        {
            ResetScrollViewer(sv);
        }

        // Skip leaf/input controls whose internal PART_ContentHost ScrollViewers never need tab-resetting
        if (current is TextBoxBase or ComboBox or ButtonBase)
            return;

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
