using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class AutomationsView : UserControl
{
    private AutomationsViewModel? _boundVm;

    public AutomationsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => ResetAllScrolls();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;

        _boundVm = e.NewValue as AutomationsViewModel;
        if (_boundVm is not null)
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AutomationsViewModel.SelectedSectionIndex))
            ResetAllScrolls();
    }

    public void ResetAllScrolls()
    {
        ScrollResetHelper.ResetScrollViewer(PipelinesScrollViewer);
        ScrollResetHelper.ResetScrollViewer(WatchFoldersScrollViewer);
        ScrollResetHelper.ResetScrollViewer(SchedulesScrollViewer);
        ScrollResetHelper.ResetScrollViewer(BookmarksScrollViewer);
        ScrollResetHelper.ResetAllScrollViewers(this);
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
