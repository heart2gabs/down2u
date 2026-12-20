using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace UniversalVideoDownloader.App.Services;

public interface IDraggableFileItem
{
    string? DraggableFilePath { get; }
}

/// <summary>
/// Attached behavior enabling native Windows Explorer / NLE drag-out (Premiere Pro, DaVinci Resolve,
/// After Effects, CapCut, WhatsApp, File Explorer) via DragDrop.DoDragDrop with DataFormats.FileDrop.
/// Supports both single-item and multi-selected ListBox drag-out.
/// </summary>
public static class FileDragOutHelper
{
    private static Point? _dragStartPoint;
    private static FrameworkElement? _dragSource;

    /// <summary>
    /// Guard flag read by MainWindow DragEnter/Drop so dragging a completed file OUT of down2u
    /// never triggers the app's own incoming DropOverlay.
    /// </summary>
    public static bool IsInternalDragActive { get; private set; }

    public static readonly DependencyProperty FilePathProperty =
        DependencyProperty.RegisterAttached(
            "FilePath",
            typeof(string),
            typeof(FileDragOutHelper),
            new PropertyMetadata(null, OnFilePathChanged));

    public static string? GetFilePath(DependencyObject obj) => (string?)obj.GetValue(FilePathProperty);
    public static void SetFilePath(DependencyObject obj, string? value) => obj.SetValue(FilePathProperty, value);

    public static void AttachDragOut(FrameworkElement element, Func<string?> filePathProvider)
    {
        Point? startPt = null;
        element.PreviewMouseLeftButtonDown += (_, e) => startPt = e.GetPosition(null);
        element.PreviewMouseLeftButtonUp += (_, _) => startPt = null;
        element.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || startPt is null)
                return;
            var diff = e.GetPosition(null) - startPt.Value;
            if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            startPt = null;
            var path = filePathProvider();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return;

            try
            {
                IsInternalDragActive = true;
                DragDrop.DoDragDrop(element, new DataObject(DataFormats.FileDrop, new[] { Path.GetFullPath(path) }), DragDropEffects.Copy);
            }
            catch { }
            finally
            {
                IsInternalDragActive = false;
            }
        };
    }

    private static void OnFilePathChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;

        element.PreviewMouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
        element.PreviewMouseMove -= OnPreviewMouseMove;
        element.PreviewMouseLeftButtonUp -= OnPreviewMouseLeftButtonUp;

        if (!string.IsNullOrWhiteSpace(e.NewValue as string))
        {
            element.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
            element.PreviewMouseMove += OnPreviewMouseMove;
            element.PreviewMouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
        }
    }

    private static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element)
            return;

        if (IsInteractiveDescendant(e.OriginalSource as DependencyObject, element))
        {
            _dragStartPoint = null;
            _dragSource = null;
            return;
        }

        _dragStartPoint = e.GetPosition(null);
        _dragSource = element;
    }

    private static void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = null;
        _dragSource = null;
    }

    private static void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragStartPoint is null || !ReferenceEquals(_dragSource, sender))
            return;

        if (sender is not FrameworkElement element)
            return;

        var current = e.GetPosition(null);
        var diff = current - _dragStartPoint.Value;
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var path = GetFilePath(element);
        _dragStartPoint = null;
        _dragSource = null;

        var filePaths = ResolveDraggedFilePaths(element, path);
        if (filePaths.Length == 0)
            return;

        var data = new DataObject(DataFormats.FileDrop, filePaths);

        try
        {
            IsInternalDragActive = true;
            DragDrop.DoDragDrop(element, data, DragDropEffects.Copy);
        }
        catch
        {
            // Ignore shell drag cancellation/COM glitches
        }
        finally
        {
            IsInternalDragActive = false;
        }
    }

    private static string[] ResolveDraggedFilePaths(FrameworkElement element, string? primaryPath)
    {
        // If dragging an item inside a multi-select ListBox and that item is selected among >= 2 items,
        // drag all existing selected files at once (e.g. History multi-selection to Premiere/Resolve/Explorer).
        var listBox = FindAncestor<ListBox>(element);
        if (listBox is not null &&
            listBox.SelectionMode != SelectionMode.Single &&
            listBox.SelectedItems.Count > 1 &&
            element.DataContext is not null &&
            listBox.SelectedItems.Contains(element.DataContext))
        {
            var multi = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var selected in listBox.SelectedItems)
            {
                if (selected is IDraggableFileItem draggable &&
                    !string.IsNullOrWhiteSpace(draggable.DraggableFilePath) &&
                    File.Exists(draggable.DraggableFilePath))
                {
                    var full = Path.GetFullPath(draggable.DraggableFilePath);
                    if (seen.Add(full))
                        multi.Add(full);
                }
            }

            if (multi.Count > 0)
                return [.. multi];
        }

        if (string.IsNullOrWhiteSpace(primaryPath) || !File.Exists(primaryPath))
            return [];

        return [Path.GetFullPath(primaryPath)];
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private static bool IsInteractiveDescendant(DependencyObject? origin, DependencyObject boundary)
    {
        var current = origin;
        while (current is not null && !ReferenceEquals(current, boundary))
        {
            if (current is ButtonBase or TextBoxBase or ComboBox or MenuItem or ScrollBar)
                return true;

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }
}
