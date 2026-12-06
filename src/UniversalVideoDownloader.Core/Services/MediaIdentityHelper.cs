using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Normalizes media URLs (stripping tracking/timestamp params) and extracts canonical
/// platform media identifiers for accurate offline SQLite duplicate detection.
/// </summary>
public static partial class MediaIdentityHelper
{
    private static readonly HashSet<string> TrackingQueryParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "si", "t", "feature", "pp", "index", "start_radio", "rv",
        "utm_source", "utm_medium", "utm_campaign", "utm_term", "utm_content",
        "fbclid", "igshid", "igsh", "s", "ref", "ref_src", "ref_url",
        "is_from_webapp", "sender_device", "web_id", "_r", "_t", "share_id"
    };

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$", RegexOptions.Compiled)]
    private static partial Regex YouTubeIdRegex();

    [GeneratedRegex(@"/(?:reel|reels|p|tv)/([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex InstagramIdRegex();

    [GeneratedRegex(@"/video/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NumericVideoIdRegex();

    [GeneratedRegex(@"/status/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TwitterStatusIdRegex();

    [GeneratedRegex(@"/comments/([a-z0-9]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex RedditPostIdRegex();

    [GeneratedRegex(@"^/(?:video/)?(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VimeoIdRegex();

    [GeneratedRegex(@"/post/([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PostShortcodeRegex();

    public static (string NormalizedUrl, string? CanonicalMediaId, string? PlatformId) ExtractIdentity(
        string? rawUrl,
        string? explicitMediaId = null,
        string? explicitPlatformId = null)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return (string.Empty, NormalizeId(explicitMediaId), explicitPlatformId?.Trim().ToLowerInvariant());

        var validation = UrlValidator.Validate(rawUrl);
        if (!validation.IsValid || validation.NormalizedUri is null)
            return (rawUrl.Trim(), NormalizeId(explicitMediaId), explicitPlatformId?.Trim().ToLowerInvariant());

        var uri = validation.NormalizedUri;
        var platform = string.IsNullOrWhiteSpace(explicitPlatformId)
            ? PlatformRegistry.Detect(uri).Id
            : explicitPlatformId.Trim().ToLowerInvariant();

        var mediaId = NormalizeId(explicitMediaId) ?? TryExtractMediaIdFromUri(uri, platform);
        var normalizedUrl = NormalizeUrl(uri, platform, mediaId);

        return (normalizedUrl, mediaId, platform);
    }

    public static string? TryExtractMediaIdFromUri(Uri uri, string platformId)
    {
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;

        if (platformId == "youtube" || host.Contains("youtube", StringComparison.Ordinal) || host == "youtu.be")
        {
            if (host == "youtu.be")
            {
                var seg = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrEmpty(seg) && YouTubeIdRegex().IsMatch(seg))
                    return seg;
            }

            var vParam = GetQueryParam(uri.Query, "v");
            if (!string.IsNullOrEmpty(vParam) && YouTubeIdRegex().IsMatch(vParam))
                return vParam;

            var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 2 && segs[0] is "shorts" or "embed" or "live" or "v" && YouTubeIdRegex().IsMatch(segs[1]))
                return segs[1];
        }

        if (platformId == "instagram")
        {
            var m = InstagramIdRegex().Match(path);
            if (m.Success) return m.Groups[1].Value;
        }

        if (platformId is "tiktok" or "kwai")
        {
            var m = NumericVideoIdRegex().Match(path);
            if (m.Success) return m.Groups[1].Value;
        }

        if (platformId == "twitter")
        {
            var m = TwitterStatusIdRegex().Match(path);
            if (m.Success) return m.Groups[1].Value;
        }

        if (platformId == "reddit")
        {
            var m = RedditPostIdRegex().Match(path);
            if (m.Success) return m.Groups[1].Value;
        }

        if (platformId == "vimeo")
        {
            var m = VimeoIdRegex().Match(path);
            if (m.Success) return m.Groups[1].Value;
        }

        if (platformId is "threads" or "bluesky")
        {
            var m = PostShortcodeRegex().Match(path);
            if (m.Success) return m.Groups[1].Value;
        }

        return null;
    }

    public static string ComputeDeterministicId(string prefix, string uniqueInput)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(uniqueInput ?? string.Empty));
        var shortHex = Convert.ToHexString(hashBytes.AsSpan(0, 8)).ToLowerInvariant();
        return $"{prefix}_{shortHex}";
    }

    public static string NormalizeUrl(Uri uri, string? platformId = null, string? mediaId = null)
    {
        // Only rewrite to /watch?v=<id> when mediaId is a genuine 11-char YouTube video ID, never a playlist ID (P3-03)
        if (platformId == "youtube" && !string.IsNullOrWhiteSpace(mediaId) && YouTubeIdRegex().IsMatch(mediaId))
            return $"https://www.youtube.com/watch?v={mediaId}";

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
            host = host[4..];
        else if (host.StartsWith("m.", StringComparison.Ordinal))
            host = host[2..];

        var cleanPath = uri.AbsolutePath.TrimEnd('/');
        var keptParams = new List<string>();
        var rawQuery = uri.Query.TrimStart('?');
        if (!string.IsNullOrEmpty(rawQuery))
        {
            foreach (var pair in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var key = eq >= 0 ? pair[..eq] : pair;
                if (!TrackingQueryParams.Contains(key))
                    keptParams.Add(pair);
            }
            keptParams.Sort(StringComparer.OrdinalIgnoreCase);
        }

        var queryPart = keptParams.Count > 0 ? "?" + string.Join('&', keptParams) : string.Empty;
        return $"https://{host}{cleanPath}{queryPart}";
    }

    public static bool IsLikelyPlaylistUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;
        var v = UrlValidator.Validate(rawUrl);
        if (!v.IsValid || v.NormalizedUri is null)
            return false;

        var uri = v.NormalizedUri;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.ToLowerInvariant();
        if (host.Contains("youtube.com", StringComparison.Ordinal) || host == "youtu.be")
        {
            var list = GetQueryParam(uri.Query, "list");
            if (!string.IsNullOrWhiteSpace(list) || path.StartsWith("/playlist", StringComparison.Ordinal))
                return true;
        }

        return path.Contains("/sets/", StringComparison.Ordinal) ||
               path.Contains("/album/", StringComparison.Ordinal) ||
               path.Contains("/playlist/", StringComparison.Ordinal);
    }

    public static string? BuildSingleVideoUrlIfPlaylist(string rawUrl)
    {
        var v = UrlValidator.Validate(rawUrl);
        if (!v.IsValid || v.NormalizedUri is null)
            return null;

        var uri = v.NormalizedUri;
        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("youtube.com", StringComparison.Ordinal) || host == "youtu.be")
        {
            var vid = TryExtractMediaIdFromUri(uri, "youtube");
            if (!string.IsNullOrWhiteSpace(vid))
                return $"https://www.youtube.com/watch?v={vid}";
        }

        return null;
    }

    private static string? GetQueryParam(string query, string key)
    {
        var raw = query.TrimStart('?');
        foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }
        return null;
    }

    private static string? NormalizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var trimmed = id.Trim();
        // Ignore placeholder numeric fallback indices like "1"
        return trimmed.Length >= 3 ? trimmed : null;
    }
}
