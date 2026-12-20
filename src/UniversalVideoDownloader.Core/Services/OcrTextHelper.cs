using System.Text.RegularExpressions;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Post-processes OCR extracted text: extracts clickable URLs and joins hard-wrapped lines into clean paragraphs.
/// </summary>
public static partial class OcrTextHelper
{
    [GeneratedRegex(@"(?:https?://|www\.)[^\s<>""'\)\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    public static IReadOnlyList<string> ExtractUrls(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();

        foreach (Match match in UrlRegex().Matches(text))
        {
            var raw = match.Value.TrimEnd('.', ',', ';', ':', '!', '?');
            if (raw.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                raw = "https://" + raw;

            var check = UrlValidator.Validate(raw);
            if (check.IsValid && check.NormalizedUri is not null && seen.Add(check.NormalizedUri.AbsoluteUri))
            {
                results.Add(check.NormalizedUri.AbsoluteUri);
            }
        }

        return results;
    }

    /// <summary>
    /// Collapses single hard line breaks within paragraphs into spaces while preserving blank-line paragraph breaks.
    /// </summary>
    public static string JoinLinesIntoParagraphs(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var blocks = normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var cleaned = blocks
            .Select(b => string.Join(" ", b.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())))
            .Where(b => !string.IsNullOrWhiteSpace(b));

        return string.Join(Environment.NewLine + Environment.NewLine, cleaned);
    }
}
