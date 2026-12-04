using System.Text.RegularExpressions;

namespace UniversalVideoDownloader.Core.Services;

public sealed record UrlValidationResult(bool IsValid, Uri? NormalizedUri, string? ErrorReason);

public static partial class UrlValidator
{
    private const int MaxUrlLength = 4096;

    [GeneratedRegex(@"https?://[^\s<>""'\)\]]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HttpUrlRegex();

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
        if (!trimmed.Contains("://", StringComparison.Ordinal) &&
            trimmed.Contains('.', StringComparison.Ordinal) &&
            !trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains(' ', StringComparison.Ordinal))
        {
            trimmed = "https://" + trimmed;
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

        if (string.IsNullOrWhiteSpace(uri.Host) || !uri.Host.Contains('.', StringComparison.Ordinal))
        {
            return new UrlValidationResult(false, null, "InvalidHost");
        }

        // Disallow loopback/link-local/private SSRF targets
        if (uri.IsLoopback ||
            uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.StartsWith("127.", StringComparison.Ordinal) ||
            uri.Host.StartsWith("169.254.", StringComparison.Ordinal))
        {
            return new UrlValidationResult(false, null, "LocalAddressBlocked");
        }

        return new UrlValidationResult(true, uri, null);
    }

    public static IReadOnlyList<Uri> ExtractValidUrls(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var results = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // First try matching explicit http(s) links inside arbitrary text
        foreach (Match match in HttpUrlRegex().Matches(text))
        {
            var candidate = match.Value.TrimEnd('.', ',', ';', '!', '?');
            var validation = Validate(candidate);
            if (validation.IsValid && validation.NormalizedUri is not null)
            {
                var key = validation.NormalizedUri.AbsoluteUri;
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
                var key = validation.NormalizedUri.AbsoluteUri;
                if (seen.Add(key))
                    results.Add(validation.NormalizedUri);
            }
        }

        return results;
    }
}
