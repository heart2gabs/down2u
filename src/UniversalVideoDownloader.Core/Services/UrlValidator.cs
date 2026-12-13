using System.Text.RegularExpressions;

namespace UniversalVideoDownloader.Core.Services;

public sealed record UrlValidationResult(bool IsValid, Uri? NormalizedUri, string? ErrorReason);

public static partial class UrlValidator
{
    private const int MaxUrlLength = 4096;

    private static readonly HashSet<string> NonUrlFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "log", "md", "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "csv", "json", "xml", "yaml", "yml", "ini", "cfg",
        "mp4", "mkv", "mov", "webm", "avi", "flv", "wmv", "m4v", "ts", "mts", "3gp", "ogv",
        "mp3", "m4a", "aac", "wav", "flac", "ogg", "opus", "wma",
        "jpg", "jpeg", "png", "gif", "webp", "bmp", "svg", "ico",
        "zip", "rar", "7z", "tar", "gz", "exe", "dll", "msi", "bat", "ps1", "sh", "srt", "vtt"
    };

    [GeneratedRegex(@"https?://[^\s<>""'\)\]]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HttpUrlRegex();

    [GeneratedRegex(@"^(?:[a-z]{2,24}|xn--[a-z0-9-]{2,})$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ValidTldRegex();

    public static UrlValidationResult Validate(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return new UrlValidationResult(false, null, "EmptyUrl");
        }

        var trimmed = rawInput.Trim().Trim('"', '\'', '<', '>');
        if (trimmed.Length > MaxUrlLength)
        {
            return new UrlValidationResult(false, null, "UrlTooLong");
        }

        // Reject control characters or line breaks that could smuggle arguments
        if (trimmed.Any(c => char.IsControl(c)))
        {
            return new UrlValidationResult(false, null, "ControlCharactersNotAllowed");
        }

        // Reject CLI option smuggling (e.g. starting with '-')
        if (trimmed.StartsWith("-", StringComparison.Ordinal))
        {
            return new UrlValidationResult(false, null, "InvalidScheme");
        }

        // If user pasted a URL without scheme like "youtube.com/watch?v=...", normalize to https://
        var addedScheme = false;
        if (!trimmed.Contains("://", StringComparison.Ordinal) &&
            trimmed.Contains('.', StringComparison.Ordinal) &&
            !trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains(' ', StringComparison.Ordinal))
        {
            trimmed = "https://" + trimmed;
            addedScheme = true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return new UrlValidationResult(false, null, "MalformedUrl");
        }

        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new UrlValidationResult(false, null, "UnsupportedScheme");
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return new UrlValidationResult(false, null, "InvalidHost");
        }

        // Reject embedded credentials (https://user:pass@host/...) (P2-12)
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return new UrlValidationResult(false, null, "CredentialsNotAllowed");
        }

        // For schemeless candidates, prevent local filenames/versions (e.g. readme.txt, video.mp4, v2.0.2)
        // from being treated as valid URLs (P2-12).
        if (addedScheme && !System.Net.IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out _))
        {
            var lastDot = uri.IdnHost.LastIndexOf('.');
            var tld = lastDot >= 0 ? uri.IdnHost[(lastDot + 1)..] : string.Empty;
            if (!ValidTldRegex().IsMatch(tld))
            {
                return new UrlValidationResult(false, null, "InvalidHost");
            }

            if (NonUrlFileExtensions.Contains(tld) &&
                (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/") &&
                string.IsNullOrEmpty(uri.Query))
            {
                return new UrlValidationResult(false, null, "InvalidHost");
            }
        }

        // Disallow loopback, link-local, RFC 1918 private, CGNAT, and internal SSRF targets
        if (uri.IsLoopback || !PublicNetworkAddress.IsAllowedHost(uri.IdnHost))
        {
            return new UrlValidationResult(false, null, "LocalAddressBlocked");
        }

        return new UrlValidationResult(true, uri, null);
    }

    /// <summary>
    /// Strictly validates an optional HTTP(S) Referer URL for hotlink-protected public streams (e.g. HLS .m3u8).
    /// Rejects control characters / CRLF injection, embedded credentials, non-HTTP(S) schemes, and private/local hosts.
    /// </summary>
    public static UrlValidationResult ValidateReferer(string? rawReferer)
    {
        if (string.IsNullOrWhiteSpace(rawReferer))
            return new UrlValidationResult(false, null, "EmptyReferer");

        // Reject any CR/LF or control character before trimming to prevent header/argument smuggling
        if (rawReferer.Any(char.IsControl))
            return new UrlValidationResult(false, null, "ControlCharactersNotAllowed");

        var trimmed = rawReferer.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return new UrlValidationResult(false, null, "UnsupportedScheme");
        }

        return Validate(trimmed);
    }

    /// <summary>
    /// Builds a canonical comparison key for URL deduplication and caching:
    /// scheme and host are normalized to lowercase (default ports stripped), while
    /// case-sensitive components (path, query string, fragment) preserve exact casing (BUG-021).
    /// </summary>
    public static string CanonicalizeUrlKey(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.IsAbsoluteUri ? uri.IdnHost.ToLowerInvariant() : string.Empty;
        if (uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('['))
            host = $"[{host}]";

        var portPart = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        var pathAndQuery = uri.PathAndQuery;
        var fragment = uri.Fragment;
        return $"{scheme}://{host}{portPart}{pathAndQuery}{fragment}";
    }

    public static string CanonicalizeUrlKey(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return string.Empty;

        var trimmed = rawUrl.Trim();
        var validation = Validate(trimmed);
        if (validation.IsValid && validation.NormalizedUri is not null)
            return CanonicalizeUrlKey(validation.NormalizedUri);

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return CanonicalizeUrlKey(parsed);
        }

        return trimmed;
    }

    public static IReadOnlyList<Uri> ExtractValidUrls(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var results = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // First try matching explicit http(s) links inside arbitrary text
        foreach (Match match in HttpUrlRegex().Matches(text))
        {
            var candidate = match.Value.TrimEnd('.', ',', ';', '!', '?');
            var validation = Validate(candidate);
            if (validation.IsValid && validation.NormalizedUri is not null)
            {
                var key = CanonicalizeUrlKey(validation.NormalizedUri);
                if (seen.Add(key))
                    results.Add(validation.NormalizedUri);
            }
        }

        // Also inspect individual lines for schemeless URLs (e.g. "youtu.be/xxxx")
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Support Windows .url shortcut content: URL=https://...
            var cleanLine = line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase) ? line[4..].Trim() : line;
            var validation = Validate(cleanLine);
            if (validation.IsValid && validation.NormalizedUri is not null)
            {
                var key = CanonicalizeUrlKey(validation.NormalizedUri);
                if (seen.Add(key))
                    results.Add(validation.NormalizedUri);
            }
        }

        return results;
    }
}
