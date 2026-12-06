using System.Globalization;

namespace UniversalVideoDownloader.Core.Services;

public static class ByteFormatter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string FormatBytes(long? bytes)
    {
        if (!bytes.HasValue || bytes.Value < 0)
            return "—";

        double value = bytes.Value;
        var unitIndex = 0;
        while (value >= 1024.0 && unitIndex < Units.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{(long)value} {Units[unitIndex]}"
            : $"{value.ToString(value >= 100 ? "F0" : "F1", CultureInfo.CurrentCulture)} {Units[unitIndex]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
            return "—";

        return $"{FormatBytes((long)bytesPerSecond)}/s";
    }

    public static string FormatDuration(TimeSpan? duration)
    {
        if (!duration.HasValue || duration.Value < TimeSpan.Zero)
            return "—";

        var d = duration.Value;
        return d.TotalHours >= 1
            ? $"{(int)d.TotalHours}:{d.Minutes:D2}:{d.Seconds:D2}"
            : $"{d.Minutes:D2}:{d.Seconds:D2}";
    }

    public static string FormatEta(int? etaSeconds)
    {
        if (!etaSeconds.HasValue || etaSeconds.Value < 0)
            return "—";

        return FormatDuration(TimeSpan.FromSeconds(etaSeconds.Value));
    }

    public static string FormatTimestamp(double seconds, bool alwaysIncludeHours = false)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;

        var totalSeconds = (int)Math.Floor(seconds);
        var h = totalSeconds / 3600;
        var m = (totalSeconds % 3600) / 60;
        var s = totalSeconds % 60;

        return alwaysIncludeHours || h > 0
            ? $"{h:D2}:{m:D2}:{s:D2}"
            : $"{m:D2}:{s:D2}";
    }

    public static string FormatYtDlpSectionTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;

        var rounded = Math.Round(seconds, 2);
        var whole = (int)Math.Floor(rounded);
        var frac = rounded - whole;
        var h = whole / 3600;
        var m = (whole % 3600) / 60;
        var s = whole % 60;

        if (frac >= 0.01)
        {
            var centis = (int)Math.Round(frac * 100);
            if (centis >= 100)
            {
                whole++;
                h = whole / 3600;
                m = (whole % 3600) / 60;
                s = whole % 60;
                return $"{h:D2}:{m:D2}:{s:D2}";
            }
            return $"{h:D2}:{m:D2}:{s:D2}.{centis:D2}";
        }

        return $"{h:D2}:{m:D2}:{s:D2}";
    }

    public static bool TryParseTimestamp(string? raw, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var text = raw.Trim();
        var parts = text.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 3)
            return false;

        try
        {
            if (parts.Length == 1)
            {
                var secPart = parts[0].Replace(',', '.');
                if (!double.TryParse(secPart, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var s) ||
                    !double.IsFinite(s) || s < 0)
                    return false;
                seconds = s;
                return true;
            }

            if (parts.Length == 2)
            {
                var secPart = parts[1].Replace(',', '.');
                if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var m) ||
                    !double.TryParse(secPart, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var s) ||
                    !double.IsFinite(s) || m < 0 || s < 0 || s >= 60)
                    return false;
                seconds = m * 60.0 + s;
                return true;
            }

            var hSecPart = parts[2].Replace(',', '.');
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var min) ||
                !double.TryParse(hSecPart, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var sec) ||
                !double.IsFinite(sec) || h < 0 || min < 0 || min >= 60 || sec < 0 || sec >= 60)
                return false;

            seconds = h * 3600.0 + min * 60.0 + sec;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string FormatClipFilenameTag(double? startSec, double? endSec)
    {
        static string Part(double s)
        {
            var whole = Math.Max(0, (int)Math.Floor(s));
            var h = whole / 3600;
            var m = (whole % 3600) / 60;
            var sec = whole % 60;
            return h > 0 ? $"{h}h{m:D2}m{sec:D2}s" : $"{m:D2}m{sec:D2}s";
        }

        var from = Part(startSec ?? 0);
        var to = endSec.HasValue ? Part(endSec.Value) : "end";
        return $"{from}-{to}";
    }
}
