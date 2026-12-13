using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class ToolsView : UserControl
{
    private ToolsViewModel? _boundVm;

    public ToolsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => ResetAllScrolls();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;

        _boundVm = e.NewValue as ToolsViewModel;
        if (_boundVm is not null)
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ToolsViewModel.SelectedCategoryFilter) or nameof(ToolsViewModel.ActiveToolId))
            ResetAllScrolls();
    }

    public void ResetAllScrolls()
    {
        ScrollResetHelper.ResetScrollViewer(CatalogScrollViewer);
        ScrollResetHelper.ResetScrollViewer(ActiveToolScrollViewer);
        ScrollResetHelper.ResetAllScrollViewers(this);
    }

    public void FocusSearch()
    {
        SearchBox?.Focus();
        SearchBox?.SelectAll();
    }
}
