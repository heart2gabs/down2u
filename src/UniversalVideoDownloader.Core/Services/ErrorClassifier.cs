using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Enums;

namespace UniversalVideoDownloader.Core.Services;

public sealed record ClassifiedError(
    DownloadErrorKind Kind,
    string ResourceKey,
    string SanitizedTechnicalDetails);

public static partial class ErrorClassifier
{
    [GeneratedRegex(@"C:\\Users\\[^\\/\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UserPathRegex();

    [GeneratedRegex(@"(token|auth|cookie|key|password|secret)=[^&\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SecretParamRegex();

    public static ClassifiedError Classify(string? rawError, Exception? exception = null)
    {
        var combined = string.Join("\n", new[] { rawError, exception?.Message }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var sanitized = SanitizeTechnicalDetails(combined);
        var lower = combined.ToLowerInvariant();

        if (exception is OperationCanceledException)
            return new(DownloadErrorKind.Interrupted, "Error_Interrupted", sanitized);

        if (exception is IOException ioEx &&
            (ioEx.HResult == unchecked((int)0x80070070) || lower.Contains("not enough space") || lower.Contains("no space left")))
            return new(DownloadErrorKind.InsufficientDiskSpace, "Error_InsufficientDiskSpace", sanitized);

        if (lower.Contains("no space left") || lower.Contains("disk full") || lower.Contains("not enough space"))
            return new(DownloadErrorKind.InsufficientDiskSpace, "Error_InsufficientDiskSpace", sanitized);

        if (lower.Contains("unsupported url") || lower.Contains("no suitable extractor"))
            return new(DownloadErrorKind.UnsupportedPlatform, "Error_UnsupportedPlatform", sanitized);

        if (lower.Contains("is not a valid url") || lower.Contains("invalid url") || lower.Contains("malformed"))
            return new(DownloadErrorKind.InvalidUrl, "Error_InvalidUrl", sanitized);

        if (lower.Contains("drm") || lower.Contains("protected by") || lower.Contains("widevine"))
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
            lower.Contains("registered users only") ||
            lower.Contains("account is private"))
            return new(DownloadErrorKind.PrivateOrProtected, "Error_PrivateOrProtected", sanitized);

        if (lower.Contains("geo-restricted") ||
            lower.Contains("not available in your country") ||
            lower.Contains("http error 403") ||
            lower.Contains("forbidden") ||
            lower.Contains("age-restricted") ||
            lower.Contains("blocked it in your country"))
            return new(DownloadErrorKind.AccessRestricted, "Error_AccessRestricted", sanitized);

        if (lower.Contains("http error 429") ||
            lower.Contains("too many requests") ||
            lower.Contains("rate limit") ||
            lower.Contains("temporarily blocked"))
            return new(DownloadErrorKind.RateLimited, "Error_RateLimited", sanitized);

        if (lower.Contains("video unavailable") ||
            lower.Contains("http error 404") ||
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

        if (lower.Contains("timed out") ||
            lower.Contains("getaddrinfo") ||
            lower.Contains("connection reset") ||
            lower.Contains("network is unreachable") ||
            lower.Contains("unable to download webpage") ||
            lower.Contains("ssl:") ||
            exception is HttpRequestException)
            return new(DownloadErrorKind.NetworkFailure, "Error_NetworkFailure", sanitized);

        if (lower.Contains("already been downloaded") || lower.Contains("duplicate"))
            return new(DownloadErrorKind.DuplicateFile, "Error_DuplicateFile", sanitized);

        return new(DownloadErrorKind.Unknown, "Error_Unknown", sanitized);
    }

    public static string SanitizeTechnicalDetails(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
            return string.Empty;

        var scrubbed = UserPathRegex().Replace(details, @"C:\Users\<user>");
        scrubbed = SecretParamRegex().Replace(scrubbed, "$1=<redacted>");
        return scrubbed.Length > 4000 ? scrubbed[..4000] + "\n..." : scrubbed;
    }
}
