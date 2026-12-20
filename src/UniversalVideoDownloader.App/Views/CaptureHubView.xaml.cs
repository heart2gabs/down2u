using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class CaptureHubView : UserControl
{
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
