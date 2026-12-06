using System.Text;
using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Enums;

namespace UniversalVideoDownloader.Core.Services;

public static partial class FilenameSanitizer
{
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars()
        .Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*'])
        .Distinct()
        .ToArray();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiWhitespaceRegex();

    public static string SanitizeSegment(string? input, string fallback = "media", int maxLength = 140)
    {
        if (string.IsNullOrWhiteSpace(input))
            return fallback;

        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (char.IsControl(ch) || Array.IndexOf(InvalidChars, ch) >= 0)
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = MultiWhitespaceRegex().Replace(sb.ToString(), " ").Trim();
        // Prevent path traversal and trailing dots/spaces illegal on Windows
        cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal).Trim('.', ' ');

        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = fallback;

        // Windows forbids reserved DOS device names even with extensions (e.g. CON.test, NUL.mp4) (P1-17)
        var firstDot = cleaned.IndexOf('.');
        var stemBeforeDot = firstDot >= 0 ? cleaned[..firstDot].TrimEnd(' ') : cleaned;
        if (WindowsReservedNames.Contains(stemBeforeDot))
            cleaned = "_" + cleaned;

        if (cleaned.Length > maxLength)
        {
            var cut = maxLength;
            // Never split a UTF-16 surrogate pair (e.g. emojis) in half (P1-17)
            if (cut > 0 && char.IsHighSurrogate(cleaned[cut - 1]))
                cut--;
            cleaned = cut > 0 ? cleaned[..cut].TrimEnd('.', ' ') : fallback;
        }

        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static string BuildBaseFileName(
        string? template,
        string? title,
        string? author,
        string? platform,
        string? resolution,
        string? id,
        string? uploadDate)
    {
        var effectiveTemplate = string.IsNullOrWhiteSpace(template) ? "{title}" : template.Trim();

        var safeTitle = SanitizeSegment(title, "video", 120);
        var safeAuthor = SanitizeSegment(author, "unknown", 50);
        var safePlatform = SanitizeSegment(platform, "web", 30);
        var safeRes = SanitizeSegment(resolution, "best", 20);
        var safeId = SanitizeSegment(id, DateTime.Now.ToString("yyyyMMddHHmmss"), 32);
        var safeDate = SanitizeSegment(uploadDate, DateTime.Now.ToString("yyyy-MM-dd"), 16);

        var result = effectiveTemplate
            .Replace("{title}", safeTitle, StringComparison.OrdinalIgnoreCase)
            .Replace("{author}", safeAuthor, StringComparison.OrdinalIgnoreCase)
            .Replace("{platform}", safePlatform, StringComparison.OrdinalIgnoreCase)
            .Replace("{resolution}", safeRes, StringComparison.OrdinalIgnoreCase)
            .Replace("{id}", safeId, StringComparison.OrdinalIgnoreCase)
            .Replace("{date}", safeDate, StringComparison.OrdinalIgnoreCase);

        return SanitizeSegment(result, safeTitle, 150);
    }

    public static string ResolveTargetDirectory(string baseOutputDirectory, bool organizeByPlatform, string platformName)
    {
        var root = string.IsNullOrWhiteSpace(baseOutputDirectory)
            ? Models.AppSettings.GetDefaultDownloadsFolder()
            : baseOutputDirectory.Trim();

        var fullRoot = Path.GetFullPath(root);
        if (!organizeByPlatform)
            return fullRoot;

        var safePlatformFolder = SanitizeSegment(platformName, "Other", 40);
        var combined = Path.GetFullPath(Path.Combine(fullRoot, safePlatformFolder));

        // Guard against directory traversal escaping root
        if (!combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            return fullRoot;

        return combined;
    }

    public static (string FinalPath, bool SkippedDueToDuplicate) ResolveUniqueFilePath(
        string directory,
        string baseName,
        string extension,
        DuplicateFilePolicy policy,
        Func<string, bool>? fileExistsPredicate = null)
    {
        var exists = fileExistsPredicate ?? File.Exists;
        var cleanExt = SanitizeExtension(extension);

        // Keep total path within safe Windows MAX_PATH bounds even without long paths enabled in Explorer (P1-17)
        var available = 248 - directory.Length - cleanExt.Length - 10;
        var maxBaseLen = available >= 8 ? Math.Min(available, 150) : 8;
        var safeBase = SanitizeSegment(baseName, "media", maxBaseLen);

        var candidate = Path.Combine(directory, $"{safeBase}.{cleanExt}");
        if (!exists(candidate))
            return (candidate, false);

        if (policy == DuplicateFilePolicy.Skip)
            return (candidate, true);

        if (policy == DuplicateFilePolicy.Overwrite)
            return (candidate, false);

        for (var i = 1; i <= 9999; i++)
        {
            var numbered = Path.Combine(directory, $"{safeBase} ({i}).{cleanExt}");
            if (!exists(numbered))
                return (numbered, false);
        }

        var stamped = Path.Combine(directory, $"{safeBase}_{DateTime.Now:yyyyMMddHHmmssfff}.{cleanExt}");
        return (stamped, false);
    }

    public static string SanitizeExtension(string? extension, string fallback = "mp4")
    {
        if (string.IsNullOrWhiteSpace(extension))
            return fallback;

        var raw = extension.Trim().TrimStart('.');
        var queryIdx = raw.IndexOfAny(['?', '#', '/', '\\']);
        if (queryIdx >= 0)
            raw = raw[..queryIdx];

        var sb = new StringBuilder(Math.Min(raw.Length, 8));
        foreach (var ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                if (sb.Length == 8)
                    break;
            }
        }

        return sb.Length > 0 ? sb.ToString() : fallback;
    }
}
