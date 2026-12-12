namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Detects HLS (.m3u8) stream URLs, MIME types, and DRM protection markers cleanly without ever bypassing DRM.
/// </summary>
public static class HlsStreamHelper
{
    public static bool IsHlsUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        var validation = UrlValidator.Validate(rawUrl);
        return validation.IsValid && validation.NormalizedUri is not null && IsHlsUrl(validation.NormalizedUri);
    }

    public static bool IsHlsUrl(Uri? uri)
    {
        if (uri is null)
            return false;

        var path = uri.AbsolutePath;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Also match CDN URLs where .m3u8 appears before a path segment or suffix (e.g. /index.m3u8/...)
        if (path.Contains(".m3u8/", StringComparison.OrdinalIgnoreCase))
            return true;

        // Or query strings explicitly specifying an m3u8 manifest
        if (!string.IsNullOrEmpty(uri.Query) &&
            uri.Query.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static bool IsHlsContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;

        var mediaType = contentType.Split(';', 2)[0].Trim();
        return mediaType.Equals("application/vnd.apple.mpegurl", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/x-mpegurl", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("audio/mpegurl", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("audio/x-mpegurl", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ContainsDrmMarker(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var lower = text.ToLowerInvariant();
        return lower.Contains("widevine", StringComparison.Ordinal) ||
               lower.Contains("fairplay", StringComparison.Ordinal) ||
               lower.Contains("playready", StringComparison.Ordinal) ||
               lower.Contains("sample-aes", StringComparison.Ordinal) ||
               lower.Contains("com.apple.streamingkeydelivery", StringComparison.Ordinal) ||
               lower.Contains("edef8ba9-79d6-4ace-a3c8-27dcd51d21ed", StringComparison.Ordinal) ||
               lower.Contains("9a04f079-9840-4286-ab92-e65be0885f95", StringComparison.Ordinal);
    }
}
