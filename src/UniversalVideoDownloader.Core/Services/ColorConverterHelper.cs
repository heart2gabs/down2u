using System.Globalization;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Exact lossless conversions between RGB, HEX, and HSL color spaces for the Color Picker tool.
/// </summary>
public static class ColorConverterHelper
{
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

    public static string Format(ColorSample sample, ColorFormatMode mode) => mode switch
    {
        ColorFormatMode.Rgb => sample.Rgb,
        ColorFormatMode.Hsl => sample.Hsl,
        _ => sample.Hex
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
