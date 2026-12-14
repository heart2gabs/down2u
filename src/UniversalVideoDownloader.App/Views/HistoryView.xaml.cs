using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;

namespace UniversalVideoDownloader.App.Views;

public partial class HistoryView : UserControl
{
    private HistoryViewModel? _boundVm;
    private ScrollViewer? _listScrollViewer;

    public HistoryView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) ResetAllScrolls(); };
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;

        _boundVm = e.NewValue as HistoryViewModel;
        if (_boundVm is not null)
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HistoryViewModel.SelectedCategoryFilter))
            ResetAllScrolls();
    }

    public void ResetAllScrolls()
    {
        _listScrollViewer ??= ScrollResetHelper.FindDescendantScrollViewer(HistoryListBox);
        ScrollResetHelper.ResetScrollViewer(_listScrollViewer);
    }

    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void HistoryItem_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 &&
            sender is FrameworkElement { DataContext: HistoryItemViewModel item } &&
            item.FileExists &&
            DataContext is HistoryViewModel vm)
        {
            vm.OpenFileCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void HistoryListBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is HistoryViewModel vm)
        {
            vm.UpdateSelectedItems(HistoryListBox.SelectedItems.OfType<HistoryItemViewModel>());
        }
    }

    private void HistoryListBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase || DataContext is not HistoryViewModel vm)
            return;

        if (e.Key == Key.Space && vm.HasSelection)
        {
            vm.ViewInViewerCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && vm.HasSelection)
        {
            vm.CopyFileCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && vm.HasSelection)
        {
            vm.DeleteSelectedCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ExportButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || DataContext is not HistoryViewModel vm)
            return;

        var loc = LocalizationService.Instance;
        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = PlacementMode.Bottom
        };

        var csvItem = new MenuItem { Header = loc["History_ExportCsv"] };
        csvItem.Click += (_, _) => vm.ExportCsvCommand.Execute(null);
        menu.Items.Add(csvItem);

        var jsonItem = new MenuItem { Header = loc["History_ExportJson"] };
        jsonItem.Click += (_, _) => vm.ExportJsonCommand.Execute(null);
        menu.Items.Add(jsonItem);

        var txtItem = new MenuItem { Header = loc["History_ExportTxt"] };
        txtItem.Click += (_, _) => vm.ExportUrlsTxtCommand.Execute(null);
        menu.Items.Add(txtItem);

        menu.IsOpen = true;
    }
}
