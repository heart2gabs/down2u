using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class DownloadsView : UserControl
{
    private DownloadsViewModel? _boundVm;
    private ScrollViewer? _listScrollViewer;

    public DownloadsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) ResetAllScrolls(); };
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;

        _boundVm = e.NewValue as DownloadsViewModel;
        if (_boundVm is not null)
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadsViewModel.ActiveFilter))
            ResetAllScrolls();
    }

    public void ResetAllScrolls()
    {
        _listScrollViewer ??= ScrollResetHelper.FindDescendantScrollViewer(DownloadsListBox);
        ScrollResetHelper.ResetScrollViewer(_listScrollViewer);
    }

    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void DownloadItem_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 &&
            sender is FrameworkElement { DataContext: DownloadItemViewModel item } &&
            item.CanOpenFile)
        {
            item.OpenFileCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void DownloadsListBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase ||
            DownloadsListBox.SelectedItem is not DownloadItemViewModel item)
            return;

        if (e.Key == Key.Space && item.CanOpenFile)
        {
            item.ViewInViewerCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.C &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            item.CanOpenFile)
        {
            item.CopyFileCommand.Execute(null);
            e.Handled = true;
        }
    }
}
