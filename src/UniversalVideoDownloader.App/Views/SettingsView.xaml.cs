using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class SettingsView : UserControl
{
    private SettingsViewModel? _boundVm;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => ResetAllScrolls();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;

        _boundVm = e.NewValue as SettingsViewModel;
        if (_boundVm is not null)
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedCategory))
            ResetAllScrolls();
    }

    public void ResetAllScrolls()
    {
        ScrollResetHelper.ResetScrollViewer(GeneralScrollViewer);
        ScrollResetHelper.ResetScrollViewer(DownloadsScrollViewer);
        ScrollResetHelper.ResetScrollViewer(ComponentsScrollViewer);
        ScrollResetHelper.ResetScrollViewer(AdvancedScrollViewer);
        ScrollResetHelper.ResetScrollViewer(CaptureScrollViewer);
        ScrollResetHelper.ResetAllScrollViewers(this);
    }

    private void NumericInput_OnLostFocus(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.NormalizeNumericInputs();
        }
    }
}
