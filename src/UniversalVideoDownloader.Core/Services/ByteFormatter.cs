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
}
