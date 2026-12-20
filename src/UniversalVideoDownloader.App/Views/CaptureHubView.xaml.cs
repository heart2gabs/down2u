using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class CaptureHubView : UserControl
{
    private UniformGrid? _galleryGrid;

    public CaptureHubView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
                ResetAllScrolls();
        };
    }

    public void ResetAllScrolls() => ScrollResetHelper.ResetScrollViewer(CaptureHubScrollViewer);

    public void FocusSearch()
    {
        SearchBox?.Focus();
        SearchBox?.SelectAll();
    }

    private void GalleryUniformGrid_OnLoaded(object sender, RoutedEventArgs e)
    {
        _galleryGrid = sender as UniformGrid;
        UpdateResponsiveColumns();
    }

    private void CaptureHubView_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveColumns();
    }

    private void UpdateResponsiveColumns()
    {
        var w = ActualWidth;
        if (w <= 0)
            return;

        if (QuickActionsGrid is not null)
        {
            QuickActionsGrid.Columns = w < 780 ? 2 : 4;
        }

        if (_galleryGrid is not null)
        {
            _galleryGrid.Columns = w < 640 ? 1 : (w < 920 ? 2 : 3);
        }
    }

    private void CaptureHubScrollViewer_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange <= 0 || DataContext is not CaptureHubViewModel vm || !vm.HasMoreCaptures)
            return;

        var remaining = CaptureHubScrollViewer.ScrollableHeight - CaptureHubScrollViewer.VerticalOffset;
        if (remaining <= 260)
        {
            vm.LoadMoreCommand.Execute(null);
        }
    }

    private void GalleryThumbnail_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (FileDragOutHelper.IsInternalDragActive)
            return;

        if (sender is FrameworkElement fe &&
            fe.DataContext is CaptureGalleryItemViewModel item &&
            DataContext is CaptureHubViewModel vm)
        {
            vm.OpenItemExternalCommand.Execute(item);
        }
    }
}
