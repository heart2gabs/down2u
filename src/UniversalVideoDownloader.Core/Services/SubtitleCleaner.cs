using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Converts .srt and .vtt subtitle files into clean readable plain text without timestamps,
/// cue indices, styling tags, or duplicate rolling auto-caption lines.
/// </summary>
public static partial class SubtitleCleaner
{
    [GeneratedRegex(@"^\d{1,2}:\d{2}(?::\d{2})?[.,]\d{3}\s*-->\s*\d{1,2}:\d{2}(?::\d{2})?[.,]\d{3}", RegexOptions.Compiled)]
    private static partial Regex TimestampLineRegex();

    [GeneratedRegex(@"^\d+$", RegexOptions.Compiled)]
    private static partial Regex CueIndexRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlAndVttTagRegex();

    [GeneratedRegex(@"\{\\[^}]+\}", RegexOptions.Compiled)]
    private static partial Regex AssStyleTagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    public static string ConvertToPlainText(string? rawSubtitle)
    {
        if (string.IsNullOrWhiteSpace(rawSubtitle))
            return string.Empty;

        var lines = rawSubtitle
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

        var cleanedLines = new List<string>();
        var inMetadataBlock = false;
        string? lastAdded = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                inMetadataBlock = false;
                continue;
            }

            // Skip WEBVTT header and NOTE / STYLE / REGION blocks
            if (trimmed.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Kind:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Language:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (trimmed.Equals("NOTE", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("NOTE ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("STYLE", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("REGION", StringComparison.OrdinalIgnoreCase))
            {
                inMetadataBlock = true;
                continue;
            }

            if (inMetadataBlock)
                continue;

            // Skip timestamp lines; only skip pure-digit SRT cue indices when immediately followed by a timestamp line (P3-02)
            if (TimestampLineRegex().IsMatch(trimmed))
                continue;

            if (CueIndexRegex().IsMatch(trimmed) && IsFollowedByTimestamp(lines, i))
                continue;

            // Strip inline VTT timestamps (<00:01:02.345>), HTML tags (<c>, <i>, <b>), ASS tags ({\an8})
            var text = HtmlAndVttTagRegex().Replace(trimmed, string.Empty);
            text = AssStyleTagRegex().Replace(text, string.Empty);
            text = WebUtility.HtmlDecode(text);
            text = MultiSpaceRegex().Replace(text, " ").Trim();

            if (string.IsNullOrEmpty(text))
                continue;

            // Deduplicate rolling YouTube auto-captions (exact repeats or progressive line extensions)
            if (string.Equals(text, lastAdded, StringComparison.OrdinalIgnoreCase))
                continue;

            if (lastAdded is not null &&
                cleanedLines.Count > 0 &&
                text.StartsWith(lastAdded, StringComparison.OrdinalIgnoreCase))
            {
                cleanedLines[^1] = text;
                lastAdded = text;
                continue;
            }

            if (lastAdded is not null &&
                lastAdded.EndsWith(text, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            cleanedLines.Add(text);
            lastAdded = text;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < cleanedLines.Count; i++)
        {
            if (i > 0)
                sb.AppendLine();
            sb.Append(cleanedLines[i]);
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Converts public timed .srt or .vtt captions/lyrics into standard synchronized .lrc format ([mm:ss.xx] line).
    /// </summary>
    public static string ConvertToLrc(
        string? rawSubtitle,
        string? title = null,
        string? artist = null,
        string? album = null)
    {
        if (string.IsNullOrWhiteSpace(rawSubtitle))
            return string.Empty;

        var lines = rawSubtitle
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(title))
            sb.AppendLine($"[ti:{title.Trim()}]");
        if (!string.IsNullOrWhiteSpace(artist))
            sb.AppendLine($"[ar:{artist.Trim()}]");
        if (!string.IsNullOrWhiteSpace(album))
            sb.AppendLine($"[al:{album.Trim()}]");

        string? currentTag = null;
        string? lastText = null;
        var cueCount = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                currentTag = null;
                continue;
            }

            if (TimestampLineRegex().IsMatch(trimmed))
            {
                var arrow = trimmed.IndexOf("-->", StringComparison.Ordinal);
                var startRaw = arrow > 0 ? trimmed[..arrow].Trim() : trimmed;
                currentTag = FormatLrcTimestamp(startRaw);
                continue;
            }

            if (currentTag is null)
                continue;

            if (CueIndexRegex().IsMatch(trimmed) && IsFollowedByTimestamp(lines, i))
                continue;

            var text = HtmlAndVttTagRegex().Replace(trimmed, string.Empty);
            text = AssStyleTagRegex().Replace(text, string.Empty);
            text = WebUtility.HtmlDecode(text);
            text = MultiSpaceRegex().Replace(text, " ").Trim();

            if (string.IsNullOrEmpty(text) || string.Equals(text, lastText, StringComparison.OrdinalIgnoreCase))
                continue;

            sb.Append(currentTag).Append(' ').AppendLine(text);
            lastText = text;
            cueCount++;
        }

        return cueCount > 0 ? sb.ToString().Trim() : string.Empty;
    }

    private static string? FormatLrcTimestamp(string raw)
    {
        var normalized = raw.Replace(',', '.').Trim();
        var parts = normalized.Split(':');
        double totalSeconds;
        if (parts.Length == 3 &&
            int.TryParse(parts[0], out var h) &&
            int.TryParse(parts[1], out var m) &&
            double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s))
        {
            totalSeconds = h * 3600 + m * 60 + s;
        }
        else if (parts.Length == 2 &&
                 int.TryParse(parts[0], out var mm) &&
                 double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ss))
        {
            totalSeconds = mm * 60 + ss;
        }
        else
        {
            return null;
        }

        if (totalSeconds < 0)
            totalSeconds = 0;

        var mins = (int)(totalSeconds / 60);
        var secs = totalSeconds - mins * 60;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"[{mins:D2}:{secs:00.00}]");
    }

    private static bool IsFollowedByTimestamp(string[] lines, int currentIndex)
    {
        for (var j = currentIndex + 1; j < lines.Length; j++)
        {
            var next = lines[j].Trim();
            if (string.IsNullOrEmpty(next))
                continue;
            return TimestampLineRegex().IsMatch(next);
        }

        return false;
    }
}
