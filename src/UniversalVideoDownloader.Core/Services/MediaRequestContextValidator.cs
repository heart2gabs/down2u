using System.Text;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

public sealed record MediaRequestContextValidationResult(
    bool IsValid,
    MediaRequestContext? SanitizedContext,
    string? ErrorReason);

/// <summary>
/// Strictly validates and sanitizes HTTP request context supplied by the local down2u Companion v3 extension.
/// Blocks SSRF/private Referer &amp; Origin URLs, rejects CRLF/control-character header injection, enforces bounded
/// lengths, and resolves readable titles for raw adaptive stream manifests (.m3u8 / .mpd).
/// </summary>
public static class MediaRequestContextValidator
{
    public const int MaxRefererLength = 2048;
    public const int MaxOriginLength = 512;
    public const int MaxUserAgentLength = 512;
    public const int MaxCookieLength = 8192;
    public const int MaxPageTitleLength = 240;

    private static readonly HashSet<string> GenericManifestTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "master",
        "index",
        "playlist",
        "manifest",
        "chunklist",
        "stream",
        "video",
        "audio",
        "media",
        "hls",
        "dash",
        "prog_index",
        "variant",
        "live",
        "play",
        "player",
        "clip",
        "track",
        "default",
        "output"
    };

    public static MediaRequestContextValidationResult Validate(
        string? referer,
        string? origin,
        string? userAgent,
        string? cookie,
        string? pageTitle)
    {
        string? cleanReferer = null;
        if (!string.IsNullOrWhiteSpace(referer))
        {
            if (referer.Length > MaxRefererLength)
                return new MediaRequestContextValidationResult(false, null, "RefererTooLong");

            var check = UrlValidator.ValidateReferer(referer);
            if (!check.IsValid || check.NormalizedUri is null)
                return new MediaRequestContextValidationResult(false, null, $"InvalidReferer:{check.ErrorReason}");

            cleanReferer = check.NormalizedUri.AbsoluteUri;
        }

        string? cleanOrigin = null;
        if (!string.IsNullOrWhiteSpace(origin))
        {
            if (origin.Length > MaxOriginLength)
                return new MediaRequestContextValidationResult(false, null, "OriginTooLong");

            var check = UrlValidator.ValidateReferer(origin);
            if (!check.IsValid || check.NormalizedUri is null)
                return new MediaRequestContextValidationResult(false, null, $"InvalidOrigin:{check.ErrorReason}");

            // Enforce canonical scheme://host[:port] origin without path/query smuggling
            cleanOrigin = check.NormalizedUri.GetLeftPart(UriPartial.Authority);
        }

        string? cleanUserAgent = null;
        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            if (userAgent.Length > MaxUserAgentLength)
                return new MediaRequestContextValidationResult(false, null, "UserAgentTooLong");
            if (ContainsControlOrLineBreak(userAgent))
                return new MediaRequestContextValidationResult(false, null, "UserAgentControlChars");
            cleanUserAgent = userAgent.Trim();
        }

        string? cleanCookie = null;
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            if (cookie.Length > MaxCookieLength)
                return new MediaRequestContextValidationResult(false, null, "CookieTooLong");
            if (ContainsControlOrLineBreak(cookie))
                return new MediaRequestContextValidationResult(false, null, "CookieControlChars");
            cleanCookie = cookie.Trim();
        }

        string? cleanPageTitle = null;
        if (!string.IsNullOrWhiteSpace(pageTitle))
        {
            if (ContainsControlOrLineBreak(pageTitle))
                return new MediaRequestContextValidationResult(false, null, "PageTitleControlChars");

            var trimmedTitle = CollapseWhitespace(pageTitle.Trim());
            if (trimmedTitle.Length > MaxPageTitleLength)
                trimmedTitle = trimmedTitle[..MaxPageTitleLength].Trim();

            if (!string.IsNullOrWhiteSpace(trimmedTitle))
                cleanPageTitle = trimmedTitle;
        }

        if (cleanReferer is null && cleanOrigin is null && cleanUserAgent is null && cleanCookie is null && cleanPageTitle is null)
        {
            return new MediaRequestContextValidationResult(true, null, null);
        }

        return new MediaRequestContextValidationResult(
            true,
            new MediaRequestContext
            {
                Referer = cleanReferer,
                Origin = cleanOrigin,
                UserAgent = cleanUserAgent,
                Cookie = cleanCookie,
                PageTitle = cleanPageTitle
            },
            null);
    }

    public static MediaRequestContextValidationResult Validate(MediaRequestContext? context)
    {
        if (context is null)
            return new MediaRequestContextValidationResult(true, null, null);

        return Validate(context.Referer, context.Origin, context.UserAgent, context.Cookie, context.PageTitle);
    }

    public static bool ContainsControlOrLineBreak(string value)
    {
        foreach (var ch in value)
        {
            if (ch is '\r' or '\n' or '\0' || char.IsControl(ch))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true when the extracted title is blank or looks like a generic manifest filename
    /// (e.g. "master", "index", "playlist", "chunklist_b1200000") where a page title is far more readable.
    /// </summary>
    public static bool IsGenericManifestTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return true;

        var trimmed = title.Trim();
        var withoutExt = Path.GetFileNameWithoutExtension(trimmed);
        var candidate = string.IsNullOrWhiteSpace(withoutExt) ? trimmed : withoutExt;

        if (GenericManifestTitles.Contains(candidate))
            return true;

        var lower = candidate.ToLowerInvariant();
        if (lower.StartsWith("chunklist", StringComparison.Ordinal) ||
            lower.StartsWith("playlist_", StringComparison.Ordinal) ||
            lower.StartsWith("master_", StringComparison.Ordinal) ||
            lower.StartsWith("index_", StringComparison.Ordinal) ||
            lower.StartsWith("manifest_", StringComparison.Ordinal) ||
            lower.StartsWith("prog_index", StringComparison.Ordinal) ||
            lower.StartsWith("variant_", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Prefers a sanitized <paramref name="pageTitle"/> when the extractor returned a generic manifest
    /// name (such as "master" or "index") for a raw HLS/DASH/direct stream.
    /// </summary>
    public static string ResolveReadableTitle(string? extractedTitle, string? pageTitle, string? fallbackUrl = null)
    {
        var safePageTitle = !string.IsNullOrWhiteSpace(pageTitle) && !ContainsControlOrLineBreak(pageTitle)
            ? CollapseWhitespace(pageTitle.Trim())
            : null;
        if (safePageTitle is not null && safePageTitle.Length > MaxPageTitleLength)
            safePageTitle = safePageTitle[..MaxPageTitleLength].Trim();

        if (!string.IsNullOrWhiteSpace(safePageTitle) && IsGenericManifestTitle(extractedTitle))
        {
            return safePageTitle;
        }

        if (!string.IsNullOrWhiteSpace(extractedTitle))
            return extractedTitle.Trim();

        if (!string.IsNullOrWhiteSpace(safePageTitle))
            return safePageTitle;

        if (!string.IsNullOrWhiteSpace(fallbackUrl) && Uri.TryCreate(fallbackUrl, UriKind.Absolute, out var uri))
        {
            var seg = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(seg))
                return seg;
            return uri.Host;
        }

        return "media";
    }

    private static string CollapseWhitespace(string input)
    {
        var sb = new StringBuilder(input.Length);
        var lastWasSpace = false;
        foreach (var ch in input)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
        }
        return sb.ToString();
    }
}
