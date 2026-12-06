using System.Windows;

namespace UniversalVideoDownloader.App.Services;

/// <summary>
/// Attached state flags synchronizing Win32 non-client HTMAXBUTTON hover & press states
/// (required for Windows 11 Snap Layouts) with our custom rounded pill CaptionButton template.
/// </summary>
public static class CaptionButtonState
{
    public static readonly DependencyProperty IsNcHoverProperty =
        DependencyProperty.RegisterAttached(
            "IsNcHover",
            typeof(bool),
            typeof(CaptionButtonState),
            new PropertyMetadata(false));

    public static bool GetIsNcHover(DependencyObject obj) => (bool)obj.GetValue(IsNcHoverProperty);
    public static void SetIsNcHover(DependencyObject obj, bool value) => obj.SetValue(IsNcHoverProperty, value);

    public static readonly DependencyProperty IsNcPressedProperty =
        DependencyProperty.RegisterAttached(
            "IsNcPressed",
            typeof(bool),
            typeof(CaptionButtonState),
            new PropertyMetadata(false));

    public static bool GetIsNcPressed(DependencyObject obj) => (bool)obj.GetValue(IsNcPressedProperty);
    public static void SetIsNcPressed(DependencyObject obj, bool value) => obj.SetValue(IsNcPressedProperty, value);
}
