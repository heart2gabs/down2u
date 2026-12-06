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

        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();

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

            // Skip SRT cue indices & timestamp ranges
            if (CueIndexRegex().IsMatch(trimmed) || TimestampLineRegex().IsMatch(trimmed))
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
}
