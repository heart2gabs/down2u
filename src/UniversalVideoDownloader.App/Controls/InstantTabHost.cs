using System.Windows;
using System.Windows.Controls;

namespace UniversalVideoDownloader.App.Controls;

/// <summary>
/// High-performance tab panel that avoids full WPF Measure/Arrange cascades on repeated tab switches.
/// Unvisited tabs stay Collapsed (zero template instantiation cost until first visit).
/// Previously visited inactive tabs switch to Hidden and are skipped during Measure/Arrange,
/// so returning to a visited tab at the same viewport size is a zero-layout compositor swap.
/// </summary>
public sealed class InstantTabHost : Panel
{
    public static readonly DependencyProperty ActiveTabKeyProperty =
        DependencyProperty.Register(
            nameof(ActiveTabKey),
            typeof(object),
            typeof(InstantTabHost),
            new PropertyMetadata(null, OnActiveTabKeyChanged));

    public static readonly DependencyProperty TabKeyProperty =
        DependencyProperty.RegisterAttached(
            "TabKey",
            typeof(object),
            typeof(InstantTabHost),
            new PropertyMetadata(null, OnChildTabKeyChanged));

    private readonly HashSet<UIElement> _activatedOnce = [];
    private readonly Dictionary<UIElement, Size> _lastArrangedSizes = [];
    private bool _isSyncing;

    public object? ActiveTabKey
    {
        get => GetValue(ActiveTabKeyProperty);
        set => SetValue(ActiveTabKeyProperty, value);
    }

    public static object? GetTabKey(DependencyObject element) => element.GetValue(TabKeyProperty);

    public static void SetTabKey(DependencyObject element, object? value) => element.SetValue(TabKeyProperty, value);

    public InstantTabHost()
    {
        Loaded += (_, _) => SyncChildrenVisibility();
    }

    private static void OnActiveTabKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is InstantTabHost host)
            host.SyncChildrenVisibility();
    }

    private static void OnChildTabKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement { Parent: InstantTabHost host })
            host.SyncChildrenVisibility();
    }

    protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
    {
        base.OnVisualChildrenChanged(visualAdded, visualRemoved);

        if (visualRemoved is UIElement removed)
        {
            _activatedOnce.Remove(removed);
            _lastArrangedSizes.Remove(removed);
        }

        SyncChildrenVisibility();
    }

    public void SyncChildrenVisibility()
    {
        if (_isSyncing)
            return;

        _isSyncing = true;
        try
        {
            var activeKey = ActiveTabKey;
            var needsLayout = false;

            foreach (UIElement child in InternalChildren)
            {
                var childKey = GetTabKey(child);
                var isActive = KeysMatch(activeKey, childKey);

                if (isActive)
                {
                    var wasAlreadyActivated = _activatedOnce.Contains(child);
                    if (!wasAlreadyActivated)
                    {
                        _activatedOnce.Add(child);
                        needsLayout = true;
                    }

                    if (child.Visibility != Visibility.Visible)
                        child.Visibility = Visibility.Visible;

                    if (!wasAlreadyActivated ||
                        !child.IsMeasureValid ||
                        !child.IsArrangeValid ||
                        !_lastArrangedSizes.TryGetValue(child, out var lastSize) ||
                        !AreSizesClose(lastSize, RenderSize))
                    {
                        needsLayout = true;
                    }
                }
                else
                {
                    var targetVis = _activatedOnce.Contains(child) ? Visibility.Hidden : Visibility.Collapsed;
                    if (child.Visibility != targetVis)
                        child.Visibility = targetVis;
                }
            }

            if (needsLayout)
                InvalidateMeasure();
        }
        finally
        {
            _isSyncing = false;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = 0.0;
        var maxHeight = 0.0;

        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility != Visibility.Visible)
                continue;

            child.Measure(availableSize);
            maxWidth = Math.Max(maxWidth, child.DesiredSize.Width);
            maxHeight = Math.Max(maxHeight, child.DesiredSize.Height);
        }

        return new Size(maxWidth, maxHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var rect = new Rect(finalSize);

        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility != Visibility.Visible)
                continue;

            child.Arrange(rect);
            _lastArrangedSizes[child] = finalSize;
        }

        return finalSize;
    }

    private static bool KeysMatch(object? active, object? candidate)
    {
        if (active is null || candidate is null)
            return false;

        if (Equals(active, candidate))
            return true;

        return string.Equals(active.ToString(), candidate.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool AreSizesClose(Size a, Size b) =>
        Math.Abs(a.Width - b.Width) < 0.5 && Math.Abs(a.Height - b.Height) < 0.5;
}
