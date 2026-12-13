using System.Globalization;
using UniversalVideoDownloader.Core.Enums;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Safe filename generation for screenshots, scrolling captures, screen recordings, and GIFs
/// backed by <see cref="FilenameSanitizer"/>.
/// </summary>
public static class CaptureFilenameHelper
{
    public static string BuildCaptureBaseName(
        string? template,
        CaptureKind kind,
        int width,
        int height,
        string? windowTitle = null,
        DateTime? localTimestamp = null)
    {
        var ts = localTimestamp ?? DateTime.Now;
        var effectiveTemplate = string.IsNullOrWhiteSpace(template) ? "{type}_{date}_{time}" : template.Trim();

        var typeLabel = kind switch
        {
            CaptureKind.ScrollingScreenshot => "ScrollCapture",
            CaptureKind.ScreenRecording => "Recording",
            CaptureKind.ScreenGif => "ScreenGif",
            _ => "Screenshot"
        };

        var safeWindow = string.IsNullOrWhiteSpace(windowTitle)
            ? string.Empty
            : FilenameSanitizer.SanitizeSegment(windowTitle, string.Empty, 48);

        var dateStr = ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var timeStr = ts.ToString("HH-mm-ss", CultureInfo.InvariantCulture);
        var idStr = ts.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);

        var hadEmptyWindow = effectiveTemplate.Contains("{window}", StringComparison.OrdinalIgnoreCase) &&
                             string.IsNullOrEmpty(safeWindow);

        var built = effectiveTemplate
            .Replace("{type}", typeLabel, StringComparison.OrdinalIgnoreCase)
            .Replace("{date}", dateStr, StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", timeStr, StringComparison.OrdinalIgnoreCase)
            .Replace("{width}", Math.Max(0, width).ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{height}", Math.Max(0, height).ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{window}", safeWindow, StringComparison.OrdinalIgnoreCase)
            .Replace("{id}", idStr, StringComparison.OrdinalIgnoreCase);

        if (hadEmptyWindow)
        {
            built = built.Replace("__", "_", StringComparison.Ordinal)
                         .Replace("--", "-", StringComparison.Ordinal)
                         .Trim(' ', '_', '-', '.');
        }

        return FilenameSanitizer.SanitizeSegment(built, $"{typeLabel}_{dateStr}_{timeStr}", 140);
    }

    public static string GetImageExtension(CaptureOutputFormat format) => format switch
    {
        CaptureOutputFormat.Jpg => "jpg",
        CaptureOutputFormat.WebP => "webp",
        _ => "png"
    };

    public static CaptureOutputFormat ResolveImageFormatFromFilePath(string? filePath, CaptureOutputFormat fallbackFormat)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return fallbackFormat;

        var ext = Path.GetExtension(filePath).Trim().TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "png" => CaptureOutputFormat.Png,
            "jpg" or "jpeg" => CaptureOutputFormat.Jpg,
            "webp" => CaptureOutputFormat.WebP,
            _ => fallbackFormat
        };
    }

    public static string BuildImageSaveFilter(CaptureOutputFormat preferredFormat, out int filterIndex)
    {
        filterIndex = preferredFormat switch
        {
            CaptureOutputFormat.Jpg => 2,
            CaptureOutputFormat.WebP => 3,
            _ => 1
        };

        return "PNG (*.png)|*.png|JPEG (*.jpg;*.jpeg)|*.jpg;*.jpeg|WebP (*.webp)|*.webp";
    }

    public static string GetRecordingExtension(RecordingOutputFormat format) => format switch
    {
        RecordingOutputFormat.WebM => "webm",
        RecordingOutputFormat.Gif => "gif",
        _ => "mp4"
    };
}
