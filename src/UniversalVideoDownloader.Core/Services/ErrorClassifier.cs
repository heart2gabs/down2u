using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Enums;

namespace UniversalVideoDownloader.Core.Services;

public sealed record ClassifiedError(
    DownloadErrorKind Kind,
    string ResourceKey,
    string SanitizedTechnicalDetails);

public static partial class ErrorClassifier
{
    [GeneratedRegex(@"""\\\\[^\\/:*?""<>|\r\n]+[\\/][^""\r\n]+""", RegexOptions.Compiled)]
    private static partial Regex DoubleQuotedUncPathRegex();

    [GeneratedRegex(@"'\\\\[^\\/:*?""<>|\r\n']+[\\/][^'\r\n]+'", RegexOptions.Compiled)]
    private static partial Regex SingleQuotedUncPathRegex();

    [GeneratedRegex(@"""[A-Za-z]:(?:\\|/(?!/))[^""\r\n]*""", RegexOptions.Compiled)]
    private static partial Regex DoubleQuotedDrivePathRegex();

    [GeneratedRegex(@"'[A-Za-z]:(?:\\|/(?!/))[^'\r\n]*'", RegexOptions.Compiled)]
    private static partial Regex SingleQuotedDrivePathRegex();

    [GeneratedRegex(@"file://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FileUriRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_:\\/])\\\\[^\\/:*?""<>|\r\n\s]+[\\/](?:[^\\/:*?""<>|\r\n]+[\\/])*(?:[^\\/:*?""<>|\r\n|,;)\]]{1,120}?\.[A-Za-z0-9]{1,8}(?=$|[\s""'<>|,;)\]:?])|[^\s""'<>|,;)\]]+)", RegexOptions.Compiled)]
    private static partial Regex UnquotedUncPathRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])[A-Za-z]:(?:\\|/(?!/))Users[\\/][^\\/:*?""<>|\r\n|,;)\]]+(?=$|[\r\n""'<>|,;)\]:])", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BareUserProfilePathRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])[A-Za-z]:(?:\\|/(?!/))(?:[^\\/:*?""<>|\r\n]+[\\/])*(?:[^\\/:*?""<>|\r\n|,;)\]]{1,120}?\.[A-Za-z0-9]{1,8}(?=$|[\s""'<>|,;)\]:?])|[^\s""'<>|,;)\]]*)", RegexOptions.Compiled)]
    private static partial Regex UnquotedDrivePathRegex();

    [GeneratedRegex(@"(token|auth|cookie|key|password|secret|signature|sig|hdnts|policy|key-pair-id|expires|x-amz-signature|x-amz-credential|x-amz-security-token)=[^&\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SecretParamRegex();

    public static ClassifiedError Classify(string? rawError, Exception? exception = null)
    {
        var combined = BuildCombinedDetails(rawError, exception);
        var sanitized = SanitizeTechnicalDetails(combined);
        var lower = combined.ToLowerInvariant();

        var httpEx = FindException<HttpRequestException>(exception);
        if (httpEx?.StatusCode is HttpStatusCode.Unauthorized)
            return new(DownloadErrorKind.PrivateOrProtected, "Error_PrivateOrProtected", sanitized);
        if (httpEx?.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.UnavailableForLegalReasons)
            return new(DownloadErrorKind.AccessRestricted, "Error_AccessRestricted", sanitized);
        if (httpEx?.StatusCode is HttpStatusCode.TooManyRequests)
            return new(DownloadErrorKind.RateLimited, "Error_RateLimited", sanitized);
        if (httpEx?.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return new(DownloadErrorKind.MediaUnavailable, "Error_MediaUnavailable", sanitized);

        if (HasTimeoutOrNetworkException(exception))
            return new(DownloadErrorKind.NetworkFailure, "Error_NetworkFailure", FormatNetworkTechnicalDetails(sanitized, exception));

        if (exception is OperationCanceledException)
            return new(DownloadErrorKind.Interrupted, "Error_Interrupted", sanitized);

        var ioEx = FindException<IOException>(exception);
        if (ioEx is not null &&
            (ioEx.HResult == unchecked((int)0x80070070) ||
             ioEx.HResult == unchecked((int)0x80070027) ||
             lower.Contains("not enough space") ||
             lower.Contains("no space left")))
            return new(DownloadErrorKind.InsufficientDiskSpace, "Error_InsufficientDiskSpace", sanitized);

        if (FindException<UnauthorizedAccessException>(exception) is not null)
            return new(DownloadErrorKind.AccessRestricted, "Error_AccessRestricted", sanitized);

        if (lower.Contains("no space left") || lower.Contains("disk full") || lower.Contains("not enough space"))
            return new(DownloadErrorKind.InsufficientDiskSpace, "Error_InsufficientDiskSpace", sanitized);

        if (lower.Contains("unsupported url") || lower.Contains("no suitable extractor"))
            return new(DownloadErrorKind.UnsupportedPlatform, "Error_UnsupportedPlatform", sanitized);

        if (lower.Contains("is not a valid url") || lower.Contains("invalid url") || lower.Contains("malformed"))
            return new(DownloadErrorKind.InvalidUrl, "Error_InvalidUrl", sanitized);

        if (lower.Contains("drm") ||
            lower.Contains("protected by") ||
            lower.Contains("widevine") ||
            lower.Contains("fairplay") ||
            lower.Contains("playready") ||
            lower.Contains("sample-aes") ||
            lower.Contains("streamingkeydelivery") ||
            lower.Contains("edef8ba9-79d6-4ace-a3c8-27dcd51d21ed"))
            return new(DownloadErrorKind.PrivateOrProtected, "Error_DrmProtected", sanitized);

        if (lower.Contains("private video") ||
            lower.Contains("video is private") ||
            lower.Contains("this post is private") ||
            lower.Contains("sign in to confirm") ||
            lower.Contains("login required") ||
            lower.Contains("authentication is required") ||
            lower.Contains("authentication required") ||
            lower.Contains("only works when logged-in") ||
            lower.Contains("sent an empty media response") ||
            lower.Contains("only available to members") ||
            lower.Contains("members-only") ||
            lower.Contains("members only") ||
            lower.Contains("http error 401") ||
            lower.Contains("registered users only") ||
            lower.Contains("account is private"))
            return new(DownloadErrorKind.PrivateOrProtected, "Error_PrivateOrProtected", sanitized);

        if (lower.Contains("geo-restricted") ||
            lower.Contains("not available in your country") ||
            lower.Contains("http error 403") ||
            lower.Contains("http error 451") ||
            lower.Contains("forbidden") ||
            lower.Contains("cloudflare") ||
            lower.Contains("turnstile") ||
            lower.Contains("captcha") ||
            lower.Contains("anti-bot") ||
            lower.Contains("just a moment") ||
            lower.Contains("attention required") ||
            lower.Contains("token expired") ||
            lower.Contains("signature expired") ||
            lower.Contains("url signature expired") ||
            lower.Contains("link has expired") ||
            lower.Contains("age-restricted") ||
            lower.Contains("blocked it in your country"))
            return new(DownloadErrorKind.AccessRestricted, "Error_AccessRestricted", sanitized);

        if (lower.Contains("http error 429") ||
            lower.Contains("too many requests") ||
            lower.Contains("rate limit") ||
            lower.Contains("temporarily blocked"))
            return new(DownloadErrorKind.RateLimited, "Error_RateLimited", sanitized);

        if (lower.Contains("video unavailable") ||
            lower.Contains("video is unavailable") ||
            lower.Contains("video isn't available") ||
            lower.Contains("this video is not available") ||
            lower.Contains("premiere will begin") ||
            lower.Contains("http error 404") ||
            lower.Contains("http error 410") ||
            lower.Contains("has been removed") ||
            lower.Contains("does not exist") ||
            lower.Contains("no longer available") ||
            lower.Contains("account associated with this video has been terminated"))
            return new(DownloadErrorKind.MediaUnavailable, "Error_MediaUnavailable", sanitized);

        if (lower.Contains("requested format is not available") ||
            lower.Contains("no video formats found") ||
            lower.Contains("no video could be found"))
            return new(DownloadErrorKind.QualityUnavailable, "Error_QualityUnavailable", sanitized);

        if (lower.Contains("ffmpeg") && (lower.Contains("error") || lower.Contains("conversion failed") || lower.Contains("postprocessing")))
            return new(DownloadErrorKind.ConversionFailure, "Error_ConversionFailure", sanitized);

        if (lower.Contains("unable to extract") || lower.Contains("please report this issue") || lower.Contains("extractor error"))
            return new(DownloadErrorKind.OutdatedDependencies, "Error_OutdatedDependencies", sanitized);

        if (IsNetworkErrorMessage(lower))
            return new(DownloadErrorKind.NetworkFailure, "Error_NetworkFailure", sanitized);

        if (lower.Contains("already been downloaded") || lower.Contains("duplicate"))
            return new(DownloadErrorKind.DuplicateFile, "Error_DuplicateFile", sanitized);

        return new(DownloadErrorKind.Unknown, "Error_Unknown", sanitized);
    }

    private static string BuildCombinedDetails(string? rawError, Exception? exception)
    {
        var parts = new List<string>(2);
        var trimmedRaw = rawError?.Trim();
        var trimmedEx = exception?.Message?.Trim();

        if (!string.IsNullOrWhiteSpace(trimmedRaw))
            parts.Add(trimmedRaw);

        if (!string.IsNullOrWhiteSpace(trimmedEx) &&
            !parts.Any(p => string.Equals(p, trimmedEx, StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add(trimmedEx);
        }

        return string.Join("\n", parts);
    }

    private static string FormatNetworkTechnicalDetails(string sanitized, Exception? exception)
    {
        var socketEx = FindException<SocketException>(exception);
        if (socketEx is not null && !sanitized.Contains(socketEx.SocketErrorCode.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(sanitized)
                ? $"Network/DNS ({socketEx.SocketErrorCode})"
                : $"Network/DNS ({socketEx.SocketErrorCode}): {sanitized}";
        }

        return sanitized;
    }

    private static bool HasTimeoutOrNetworkException(Exception? exception)
    {
        if (exception is null)
            return false;

        foreach (var ex in FlattenExceptions(exception))
        {
            if (ex is SocketException or HttpRequestException or WebException or TimeoutException or AuthenticationException)
                return true;
        }

        return false;
    }

    private static T? FindException<T>(Exception? exception) where T : Exception
    {
        if (exception is null)
            return null;

        foreach (var ex in FlattenExceptions(exception))
        {
            if (ex is T match)
                return match;
        }

        return null;
    }

    private static IEnumerable<Exception> FlattenExceptions(Exception root)
    {
        var stack = new Stack<Exception>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;

            if (current is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                    stack.Push(inner);
            }
            else if (current.InnerException is not null)
            {
                stack.Push(current.InnerException);
            }
        }
    }

    private static bool IsNetworkErrorMessage(string lower) =>
        lower.Contains("timed out") ||
        lower.Contains("timeout") ||
        lower.Contains("getaddrinfo") ||
        lower.Contains("failed to resolve") ||
        lower.Contains("name or service not known") ||
        lower.Contains("temporary failure in name resolution") ||
        lower.Contains("no such host") ||
        lower.Contains("este host não é conhecido") ||
        lower.Contains("este host nao e conhecido") ||
        lower.Contains("nenhum host desse tipo") ||
        lower.Contains("host desconocido") ||
        lower.Contains("no se conoce tal host") ||
        lower.Contains("connection reset") ||
        lower.Contains("connection refused") ||
        lower.Contains("connection aborted") ||
        lower.Contains("network is unreachable") ||
        lower.Contains("host is unreachable") ||
        lower.Contains("failed to establish a new connection") ||
        lower.Contains("max retries exceeded") ||
        lower.Contains("unable to download webpage") ||
        lower.Contains("err_internet_disconnected") ||
        lower.Contains("no internet") ||
        lower.Contains("ssl:");

    public static string SanitizeTechnicalDetails(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
            return string.Empty;

        var scrubbed = DoubleQuotedUncPathRegex().Replace(details, "\"[unc-path]\"");
        scrubbed = SingleQuotedUncPathRegex().Replace(scrubbed, "'[unc-path]'");
        scrubbed = DoubleQuotedDrivePathRegex().Replace(scrubbed, "\"[local-path]\"");
        scrubbed = SingleQuotedDrivePathRegex().Replace(scrubbed, "'[local-path]'");
        scrubbed = FileUriRegex().Replace(scrubbed, "[local-path]");
        scrubbed = UnquotedUncPathRegex().Replace(scrubbed, "[unc-path]");
        scrubbed = BareUserProfilePathRegex().Replace(scrubbed, "[local-path]");
        scrubbed = UnquotedDrivePathRegex().Replace(scrubbed, "[local-path]");
        scrubbed = SecretParamRegex().Replace(scrubbed, "$1=[redacted]");
        return scrubbed.Length > 4000 ? scrubbed[..4000] + "\n..." : scrubbed;
    }
}
