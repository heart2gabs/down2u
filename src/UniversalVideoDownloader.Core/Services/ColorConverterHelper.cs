using System.Globalization;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Exact lossless conversions between RGB, HEX, HSL, CSS rgba(), nearest Tailwind palette token,
/// and WCAG 2.1 contrast ratios for the Color Picker tool.
/// </summary>
public static class ColorConverterHelper
{
    private static readonly (string Name, byte R, byte G, byte B)[] TailwindPalette =
    [
        ("slate-50", 248, 250, 252), ("slate-200", 226, 232, 240), ("slate-400", 148, 163, 184), ("slate-600", 71, 85, 105), ("slate-800", 30, 41, 59), ("slate-950", 2, 6, 23),
        ("zinc-100", 244, 244, 245), ("zinc-300", 212, 212, 216), ("zinc-500", 113, 113, 122), ("zinc-700", 63, 63, 70), ("zinc-900", 24, 24, 27),
        ("white", 255, 255, 255), ("black", 0, 0, 0),
        ("red-300", 252, 165, 165), ("red-500", 239, 68, 68), ("red-700", 185, 28, 28),
        ("orange-400", 251, 146, 60), ("orange-500", 249, 115, 22), ("orange-600", 234, 88, 12),
        ("amber-300", 252, 211, 77), ("amber-500", 245, 158, 11), ("amber-600", 217, 119, 6),
        ("yellow-300", 253, 224, 71), ("yellow-400", 250, 204, 21), ("yellow-500", 234, 179, 8),
        ("lime-400", 163, 230, 53), ("lime-500", 132, 204, 22),
        ("green-400", 74, 222, 128), ("green-500", 34, 197, 94), ("green-700", 21, 128, 61),
        ("emerald-400", 52, 211, 153), ("emerald-500", 16, 185, 129), ("emerald-700", 4, 120, 87),
        ("teal-400", 45, 212, 191), ("teal-500", 20, 184, 166),
        ("cyan-400", 34, 211, 238), ("cyan-500", 6, 182, 212),
        ("sky-300", 125, 211, 252), ("sky-500", 14, 165, 233), ("sky-700", 3, 105, 161),
        ("blue-300", 147, 197, 253), ("blue-500", 59, 130, 246), ("blue-700", 29, 78, 216),
        ("indigo-400", 129, 140, 248), ("indigo-500", 99, 102, 241), ("indigo-800", 55, 48, 163),
        ("violet-400", 167, 139, 250), ("violet-500", 139, 92, 246), ("violet-700", 109, 40, 217),
        ("purple-400", 192, 132, 252), ("purple-500", 168, 85, 247),
        ("fuchsia-400", 232, 121, 249), ("fuchsia-500", 217, 70, 239),
        ("pink-400", 244, 114, 182), ("pink-500", 236, 72, 153),
        ("rose-400", 251, 113, 133), ("rose-500", 244, 63, 94), ("rose-700", 190, 18, 60)
    ];

    public static ColorSample FromRgb(byte r, byte g, byte b)
    {
        var hex = ToHex(r, g, b);
        var rgb = $"rgb({r}, {g}, {b})";
        var (h, s, l) = RgbToHsl(r, g, b);
        var hsl = string.Format(CultureInfo.InvariantCulture, "hsl({0}, {1}%, {2}%)",
            (int)Math.Round(h),
            (int)Math.Round(s * 100.0),
            (int)Math.Round(l * 100.0));
        return new ColorSample(r, g, b, hex, rgb, hsl);
    }

    public static string ToHex(byte r, byte g, byte b) =>
        $"#{r:X2}{g:X2}{b:X2}";

    public static string ToCssRgba(byte r, byte g, byte b, double alpha = 1.0) =>
        string.Format(CultureInfo.InvariantCulture, "rgba({0}, {1}, {2}, {3:0.##})", r, g, b, Math.Clamp(alpha, 0.0, 1.0));

    public static string FindNearestTailwindToken(byte r, byte g, byte b)
    {
        var bestName = "slate-500";
        var bestDist = long.MaxValue;
        foreach (var (name, tr, tg, tb) in TailwindPalette)
        {
            long dr = r - tr;
            long dg = g - tg;
            long db = b - tb;
            // Perceptual redmean-weighted squared distance
            var rMean = (r + tr) / 2.0;
            var dist = (long)(((2.0 + rMean / 256.0) * dr * dr) + (4.0 * dg * dg) + ((2.0 + (255.0 - rMean) / 256.0) * db * db));
            if (dist < bestDist)
            {
                bestDist = dist;
                bestName = name;
            }
        }
        return bestName;
    }

    public static string Format(ColorSample sample, ColorFormatMode mode) => mode switch
    {
        ColorFormatMode.Rgb => sample.Rgb,
        ColorFormatMode.Hsl => sample.Hsl,
        ColorFormatMode.CssRgba => ToCssRgba(sample.R, sample.G, sample.B, 1.0),
        ColorFormatMode.Tailwind => FindNearestTailwindToken(sample.R, sample.G, sample.B),
        _ => sample.Hex
    };

    /// <summary>
    /// Exact WCAG 2.1 relative luminance (0.0 for black .. 1.0 for white).
    /// </summary>
    public static double ComputeRelativeLuminance(byte r, byte g, byte b)
    {
        static double Linearize(byte c)
        {
            var s = c / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);
    }

    /// <summary>
    /// Exact WCAG 2.1 contrast ratio between two colors (1.0 .. 21.0).
    /// </summary>
    public static double ComputeWcagContrastRatio(ColorSample a, ColorSample b)
    {
        var l1 = ComputeRelativeLuminance(a.R, a.G, a.B);
        var l2 = ComputeRelativeLuminance(b.R, b.G, b.B);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    public static string FormatWcagGrade(double ratio) => ratio switch
    {
        >= 7.0 => "AAA",
        >= 4.5 => "AA",
        >= 3.0 => "AA Large",
        _ => "Fail"
    };

    public static bool TryParseHex(string? hex, out byte r, out byte g, out byte b, out byte a)
    {
        r = g = b = 0;
        a = 255;
        if (string.IsNullOrWhiteSpace(hex))
            return false;

        var s = hex.Trim().TrimStart('#');
        if (s.Length == 3)
        {
            s = $"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}";
        }
        else if (s.Length == 4)
        {
            s = $"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}{s[3]}{s[3]}";
        }

        if (s.Length == 6 &&
            byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
        {
            a = 255;
            return true;
        }

        if (s.Length == 8 &&
            byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a) &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
            byte.TryParse(s[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
        {
            return true;
        }

        return false;
    }

    public static (double H, double S, double L) RgbToHsl(byte r, byte g, byte b)
    {
        var rf = r / 255.0;
        var gf = g / 255.0;
        var bf = b / 255.0;

        var max = Math.Max(rf, Math.Max(gf, bf));
        var min = Math.Min(rf, Math.Min(gf, bf));
        var delta = max - min;
        var l = (max + min) / 2.0;

        if (delta < 1e-9)
            return (0.0, 0.0, l);

        var s = l > 0.5 ? delta / (2.0 - max - min) : delta / (max + min);

        double h;
        if (Math.Abs(max - rf) < 1e-9)
            h = ((gf - bf) / delta) + (gf < bf ? 6.0 : 0.0);
        else if (Math.Abs(max - gf) < 1e-9)
            h = ((bf - rf) / delta) + 2.0;
        else
            h = ((rf - gf) / delta) + 4.0;

        h *= 60.0;
        if (h < 0) h += 360.0;
        if (h >= 360.0) h -= 360.0;

        return (h, Math.Clamp(s, 0.0, 1.0), Math.Clamp(l, 0.0, 1.0));
    }

    public static (byte R, byte G, byte B) HslToRgb(double h, double s, double l)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        s = Math.Clamp(s, 0.0, 1.0);
        l = Math.Clamp(l, 0.0, 1.0);

        if (s < 1e-9)
        {
            var gray = (byte)Math.Clamp((int)Math.Round(l * 255.0), 0, 255);
            return (gray, gray, gray);
        }

        var c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        var x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        var m = l - c / 2.0;

        var (r1, g1, b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return (
            (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255));
    }

    public static bool IsLightColor(byte r, byte g, byte b)
    {
        // Relative luminance approximation (ITU-R BT.709)
        var lum = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
        return lum > 0.58;
    }
}
