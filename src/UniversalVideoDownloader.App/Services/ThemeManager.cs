using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using UniversalVideoDownloader.Core.Enums;

namespace UniversalVideoDownloader.App.Services;

public static class WindowBackdropHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWA_MICA_EFFECT = 1029;

    private const int DWMSBT_MAINWINDOW = 2; // Mica
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static bool IsWindows11OrGreater =>
        Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22000;

    public static bool IsWindows1122H2OrGreater =>
        Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22621;

    public static bool ApplyMicaAndTheme(Window window, bool isDark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return false;

        var darkFlag = isDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkFlag, sizeof(int));

        if (!IsWindows11OrGreater)
            return false;

        var cornerPref = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

        var source = HwndSource.FromHwnd(hwnd);
        if (source?.CompositionTarget is not null)
        {
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        }

        if (IsWindows1122H2OrGreater)
        {
            var backdrop = DWMSBT_MAINWINDOW;
            var hr = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            return hr == 0;
        }
        else
        {
            var mica = 1;
            var hr = DwmSetWindowAttribute(hwnd, DWMWA_MICA_EFFECT, ref mica, sizeof(int));
            return hr == 0;
        }
    }

    public static bool IsWindowsDarkThemeActive()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int i)
                return i == 0;
        }
        catch
        {
            // Fallback to dark default if registry unavailable
        }
        return true;
    }

    public static Color GetWindowsAccentColor()
    {
        try
        {
            return SystemParameters.WindowGlassColor;
        }
        catch
        {
            return Color.FromRgb(37, 99, 235);
        }
    }
}

public sealed class ThemeManager
{
    private ResourceDictionary? _currentThemeDict;
    public bool IsDarkActive { get; private set; }
    public event EventHandler<bool>? ThemeApplied;

    public void ApplyTheme(AppThemeMode mode, string accentHex, Window? targetWindow = null)
    {
        var isDark = mode switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            _ => WindowBackdropHelper.IsWindowsDarkThemeActive()
        };

        IsDarkActive = isDark;
        var dictUri = new Uri(isDark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml", UriKind.Relative);
        var newDict = new ResourceDictionary { Source = dictUri };
        FreezeDictionaryResources(newDict);

        var merged = Application.Current.Resources.MergedDictionaries;
        if (_currentThemeDict is not null)
        {
            merged.Remove(_currentThemeDict);
        }
        else
        {
            var existingTheme = merged.FirstOrDefault(d =>
                d.Source is not null &&
                (d.Source.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                 d.Source.OriginalString.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)));
            if (existingTheme is not null)
                merged.Remove(existingTheme);
        }

        merged.Insert(0, newDict);
        _currentThemeDict = newDict;

        ApplyAccentColor(accentHex, isDark);

        if (targetWindow is not null)
        {
            var micaApplied = WindowBackdropHelper.ApplyMicaAndTheme(targetWindow, isDark);
            targetWindow.Background = micaApplied
                ? Brushes.Transparent
                : (Brush)Application.Current.Resources["WindowFallbackBackgroundBrush"];
        }

        ThemeApplied?.Invoke(this, isDark);
    }

    public void ApplyAccentColor(string accentHex, bool isDark)
    {
        Color baseColor;
        if (string.IsNullOrWhiteSpace(accentHex) || accentHex.Equals("System", StringComparison.OrdinalIgnoreCase))
        {
            baseColor = WindowBackdropHelper.GetWindowsAccentColor();
            if (baseColor.A == 0 || (baseColor.R == 0 && baseColor.G == 0 && baseColor.B == 0))
                baseColor = Color.FromRgb(37, 99, 235);
        }
        else
        {
            try
            {
                baseColor = (Color)ColorConverter.ConvertFromString(accentHex);
            }
            catch
            {
                baseColor = Color.FromRgb(37, 99, 235);
            }
        }

        // Keep pastel accents luminous in Dark Mode; gently deepen ultra-light pastels in Light Mode for crisp WCAG legibility
        var baseLuminance = (0.299 * baseColor.R + 0.587 * baseColor.G + 0.114 * baseColor.B) / 255.0;
        var accent = isDark
            ? (baseLuminance < 0.55 ? AdjustBrightness(baseColor, 1.15) : baseColor)
            : (baseLuminance > 0.70 ? AdjustBrightness(baseColor, 0.56) : baseColor);

        var hover = isDark ? AdjustBrightness(accent, 1.08) : AdjustBrightness(accent, 0.88);
        var pressed = isDark ? AdjustBrightness(accent, 0.88) : AdjustBrightness(accent, 0.78);
        var subtle = Color.FromArgb(isDark ? (byte)34 : (byte)24, accent.R, accent.G, accent.B);
        var subtleBorder = Color.FromArgb(isDark ? (byte)96 : (byte)76, accent.R, accent.G, accent.B);

        // Perceived luminance determines clean white vs deep graphite text on accent controls
        var luminance = (0.299 * accent.R + 0.587 * accent.G + 0.114 * accent.B) / 255.0;
        var onAccent = luminance > 0.62 ? Color.FromRgb(18, 19, 24) : Colors.White;

        var res = Application.Current.Resources;
        res["AccentColor"] = accent;
        res["AccentBrush"] = CreateFrozenBrush(accent);
        res["AccentHoverBrush"] = CreateFrozenBrush(hover);
        res["AccentPressedBrush"] = CreateFrozenBrush(pressed);
        res["AccentSubtleBrush"] = CreateFrozenBrush(subtle);
        res["AccentSubtleBorderBrush"] = CreateFrozenBrush(subtleBorder);
        res["OnAccentBrush"] = CreateFrozenBrush(onAccent);
    }

    private static void FreezeDictionaryResources(ResourceDictionary dict)
    {
        foreach (var value in dict.Values)
        {
            if (value is Freezable { CanFreeze: true, IsFrozen: false } freezable)
                freezable.Freeze();
        }
    }

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Color AdjustBrightness(Color c, double factor)
    {
        byte Clamp(double v) => (byte)Math.Clamp((int)Math.Round(v), 0, 255);
        return Color.FromRgb(Clamp(c.R * factor), Clamp(c.G * factor), Clamp(c.B * factor));
    }
}
