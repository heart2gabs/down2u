using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace UniversalVideoDownloader.App.Controls;

/// <summary>
/// Lightweight UI-virtualizing responsive tile grid panel for WPF ListBox/ItemsControl.
/// Keeps memory and layout cost O(visible tiles) even for galleries with hundreds of images.
/// </summary>
public sealed class VirtualizingTilePanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty =
        DependencyProperty.Register(nameof(ItemWidth), typeof(double), typeof(VirtualizingTilePanel),
            new FrameworkPropertyMetadata(154.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty =
        DependencyProperty.Register(nameof(ItemHeight), typeof(double), typeof(VirtualizingTilePanel),
            new FrameworkPropertyMetadata(162.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    private Size _extent = new(0, 0);
    private Size _viewport = new(0, 0);
    private Point _offset = new(0, 0);
    private int _columns = 1;

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var itemsControl = ItemsControl.GetItemsOwner(this);
        var itemCount = itemsControl?.HasItems == true ? itemsControl.Items.Count : 0;

        var cellW = Math.Max(48, ItemWidth);
        var cellH = Math.Max(48, ItemHeight);
        var availW = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0 ? cellW * 4 : availableSize.Width;
        var availH = double.IsInfinity(availableSize.Height) || availableSize.Height <= 0 ? cellH * 2 : availableSize.Height;

        _columns = Math.Max(1, (int)Math.Floor(availW / cellW));
        var rows = itemCount > 0 ? (int)Math.Ceiling(itemCount / (double)_columns) : 0;

        UpdateScrollInfo(new Size(availW, availH), new Size(availW, rows * cellH));

        if (itemCount == 0)
        {
            CleanUpItems(0, -1);
            return new Size(availW, 0);
        }

        // Compute visible row range + 1-row overscan buffer for smooth scrolling
        var firstVisibleRow = Math.Max(0, (int)Math.Floor(_offset.Y / cellH) - 1);
        var lastVisibleRow = Math.Min(rows - 1, (int)Math.Ceiling((_offset.Y + _viewport.Height) / cellH));

        var firstIndex = Math.Clamp(firstVisibleRow * _columns, 0, itemCount - 1);
        var lastIndex = Math.Clamp(((lastVisibleRow + 1) * _columns) - 1, firstIndex, itemCount - 1);

        // Accessing InternalChildren ensures ItemContainerGenerator is initialized
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is null)
            return new Size(availW, Math.Min(availH, _extent.Height));

        var startPos = generator.GeneratorPositionFromIndex(firstIndex);
        var childIndex = startPos.Offset == 0 ? startPos.Index : startPos.Index + 1;

        var actualCellW = availW / _columns;
        var childConstraint = new Size(actualCellW, cellH);

        using (generator.StartAt(startPos, GeneratorDirection.Forward, true))
        {
            for (var itemIndex = firstIndex; itemIndex <= lastIndex; itemIndex++, childIndex++)
            {
                var child = generator.GenerateNext(out var newlyRealized) as UIElement;
                if (child is null)
                    continue;

                if (newlyRealized)
                {
                    if (childIndex >= children.Count)
                        AddInternalChild(child);
                    else
                        InsertInternalChild(childIndex, child);
                    generator.PrepareItemContainer(child);
                }

                child.Measure(childConstraint);
            }
        }

        CleanUpItems(firstIndex, lastIndex);

        var desiredH = double.IsInfinity(availableSize.Height)
            ? _extent.Height
            : Math.Min(availableSize.Height, _extent.Height);

        return new Size(availW, desiredH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var generator = ItemContainerGenerator;
        if (generator is null)
            return finalSize;

        var cellW = Math.Max(48, ItemWidth);
        var cellH = Math.Max(48, ItemHeight);
        var cols = Math.Max(1, (int)Math.Floor(finalSize.Width / cellW));
        var actualCellW = finalSize.Width / cols;

        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            var itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (itemIndex < 0)
                continue;

            var row = itemIndex / cols;
            var col = itemIndex % cols;
            var rect = new Rect(
                col * actualCellW - _offset.X,
                row * cellH - _offset.Y,
                actualCellW,
                cellH);
            child.Arrange(rect);
        }

        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move)
        {
            RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
        }
        else if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            _offset = new Point(0, 0);
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    private void CleanUpItems(int minDesiredGenerated, int maxDesiredGenerated)
    {
        var generator = ItemContainerGenerator;
        if (generator is null)
            return;

        for (var i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i, 0);
            var itemIndex = generator.IndexFromGeneratorPosition(pos);
            if (itemIndex < minDesiredGenerated || itemIndex > maxDesiredGenerated)
            {
                generator.Remove(pos, 1);
                RemoveInternalChildRange(i, 1);
            }
        }
    }

    private void UpdateScrollInfo(Size viewport, Size extent)
    {
        var changed = viewport != _viewport || extent != _extent;
        _viewport = viewport;
        _extent = extent;

        var maxOffsetY = Math.Max(0, _extent.Height - _viewport.Height);
        if (_offset.Y > maxOffsetY)
        {
            _offset.Y = maxOffsetY;
            changed = true;
        }

        if (changed)
            ScrollOwner?.InvalidateScrollInfo();
    }

    public void LineUp() => SetVerticalOffset(_offset.Y - 36);
    public void LineDown() => SetVerticalOffset(_offset.Y + 36);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageUp() => SetVerticalOffset(_offset.Y - Math.Max(ItemHeight, _viewport.Height));
    public void PageDown() => SetVerticalOffset(_offset.Y + Math.Max(ItemHeight, _viewport.Height));
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - 72);
    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + 72);
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void SetHorizontalOffset(double offset) { }

    public void SetVerticalOffset(double offset)
    {
        var clamped = Math.Clamp(offset, 0, Math.Max(0, _extent.Height - _viewport.Height));
        if (Math.Abs(clamped - _offset.Y) < 0.5)
            return;

        _offset.Y = clamped;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual is UIElement el)
        {
            var idx = InternalChildren.IndexOf(el);
            if (idx >= 0 && ItemContainerGenerator is { } gen)
            {
                var itemIndex = gen.IndexFromGeneratorPosition(new GeneratorPosition(idx, 0));
                if (itemIndex >= 0)
                {
                    var row = itemIndex / Math.Max(1, _columns);
                    var top = row * ItemHeight;
                    var bottom = top + ItemHeight;
                    if (top < _offset.Y)
                        SetVerticalOffset(top);
                    else if (bottom > _offset.Y + _viewport.Height)
                        SetVerticalOffset(bottom - _viewport.Height);
                }
            }
        }
        return rectangle;
    }
}
