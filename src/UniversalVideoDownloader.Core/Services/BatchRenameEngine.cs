using System.Globalization;
using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Pure deterministic rule engine for batch renaming with tokens, prefix/suffix,
/// timeout-protected regex find/replace, case transformations, Windows filename sanitization,
/// and internal/external collision detection.
/// </summary>
public static class BatchRenameEngine
{
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    public static (bool IsValid, string? ErrorMessage) ValidateRegex(string? pattern, bool caseSensitive)
    {
        if (string.IsNullOrEmpty(pattern))
            return (true, null);

        try
        {
            var opts = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
            _ = new Regex(pattern, opts, RegexTimeout);
            return (true, null);
        }
        catch (ArgumentException ex)
        {
            return (false, ex.Message);
        }
    }

    public static IReadOnlyList<BatchRenamePreviewItem> ComputePreview(
        IReadOnlyList<BatchRenameFileMetadata> items,
        BatchRenameOptions options,
        Func<string, bool>? fileExistsPredicate = null)
    {
        if (items is null || items.Count == 0)
            return [];

        var exists = fileExistsPredicate ?? File.Exists;
        Regex? compiledRegex = null;
        string? regexError = null;

        if (options.UseRegex && !string.IsNullOrEmpty(options.FindText))
        {
            try
            {
                var opts = RegexOptions.CultureInvariant | (options.CaseSensitiveFind ? RegexOptions.None : RegexOptions.IgnoreCase);
                compiledRegex = new Regex(options.FindText, opts, RegexTimeout);
            }
            catch (ArgumentException)
            {
                regexError = "InvalidRegex";
            }
        }

        var pattern = string.IsNullOrWhiteSpace(options.Pattern) ? "{name}" : options.Pattern;
        var padWidth = Math.Clamp(options.IndexPadding, 1, 6);
        var startIndex = Math.Max(0, options.StartIndex);

        var sourcePathSet = new HashSet<string>(
            items.Select(i => Path.GetFullPath(i.FullPath)),
            StringComparer.OrdinalIgnoreCase);

        var rawResults = new List<(string OrigPath, string OrigFileName, string ProposedPath, string ProposedFileName, bool Changed, string? ErrorCode)>(items.Count);

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var origFull = Path.GetFullPath(item.FullPath);
            var dir = Path.GetDirectoryName(origFull) ?? string.Empty;
            var origFileName = Path.GetFileName(origFull);
            var origStem = Path.GetFileNameWithoutExtension(origFull);
            var rawExt = Path.GetExtension(origFull).TrimStart('.');
            var safeExt = string.IsNullOrEmpty(rawExt)
                ? string.Empty
                : FilenameSanitizer.SanitizeExtension(rawExt, rawExt.ToLowerInvariant());

            if (regexError is not null)
            {
                rawResults.Add((origFull, origFileName, origFull, origFileName, false, regexError));
                continue;
            }

            var indexStr = (startIndex + i).ToString($"D{padWidth}", CultureInfo.InvariantCulture);
            var dateStr = item.LastWriteTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var dimsStr = item.Width is > 0 && item.Height is > 0
                ? $"{item.Width.Value}x{item.Height.Value}"
                : string.Empty;
            var safeArtist = string.IsNullOrWhiteSpace(item.Artist)
                ? string.Empty
                : FilenameSanitizer.SanitizeSegment(item.Artist, string.Empty, 60);
            var safeAlbum = string.IsNullOrWhiteSpace(item.Album)
                ? string.Empty
                : FilenameSanitizer.SanitizeSegment(item.Album, string.Empty, 60);

            var hasExtToken = pattern.Contains("{ext}", StringComparison.OrdinalIgnoreCase);

            var stem = pattern
                .Replace("{name}", origStem, StringComparison.OrdinalIgnoreCase)
                .Replace("{index}", indexStr, StringComparison.OrdinalIgnoreCase)
                .Replace("{date}", dateStr, StringComparison.OrdinalIgnoreCase)
                .Replace("{width}x{height}", dimsStr, StringComparison.OrdinalIgnoreCase)
                .Replace("{width}", item.Width is > 0 ? item.Width.Value.ToString(CultureInfo.InvariantCulture) : string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("{height}", item.Height is > 0 ? item.Height.Value.ToString(CultureInfo.InvariantCulture) : string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("{artist}", safeArtist, StringComparison.OrdinalIgnoreCase)
                .Replace("{album}", safeAlbum, StringComparison.OrdinalIgnoreCase)
                .Replace("{ext}", safeExt, StringComparison.OrdinalIgnoreCase);

            stem = $"{options.Prefix ?? string.Empty}{stem}{options.Suffix ?? string.Empty}";

            string? itemError = null;
            if (!string.IsNullOrEmpty(options.FindText))
            {
                if (options.UseRegex && compiledRegex is not null)
                {
                    try
                    {
                        stem = compiledRegex.Replace(stem, options.ReplaceText ?? string.Empty);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        itemError = "RegexTimeout";
                    }
                }
                else
                {
                    var comparison = options.CaseSensitiveFind ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                    stem = stem.Replace(options.FindText, options.ReplaceText ?? string.Empty, comparison);
                }
            }

            if (itemError is not null)
            {
                rawResults.Add((origFull, origFileName, origFull, origFileName, false, itemError));
                continue;
            }

            stem = ApplyCase(stem, options.CaseMode);

            string proposedFileName;
            if (hasExtToken)
            {
                var safeWhole = FilenameSanitizer.SanitizeSegment(stem, origFileName, 180);
                proposedFileName = safeWhole;
            }
            else
            {
                var available = Math.Max(8, 248 - dir.Length - safeExt.Length - 2);
                var safeStem = FilenameSanitizer.SanitizeSegment(stem, origStem, Math.Min(available, 160));
                proposedFileName = string.IsNullOrEmpty(safeExt)
                    ? safeStem
                    : $"{safeStem}.{safeExt}";
            }

            var proposedFull = Path.Combine(dir, proposedFileName);
            var changed = !string.Equals(origFileName, proposedFileName, StringComparison.Ordinal);
            rawResults.Add((origFull, origFileName, proposedFull, proposedFileName, changed, null));
        }

        // Count case-insensitive proposed path collisions across batch
        var targetCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rawResults)
        {
            if (r.ErrorCode is not null)
                continue;
            targetCounts[r.ProposedPath] = targetCounts.TryGetValue(r.ProposedPath, out var c) ? c + 1 : 1;
        }

        var output = new List<BatchRenamePreviewItem>(rawResults.Count);
        foreach (var r in rawResults)
        {
            var hasBatchCollision = r.ErrorCode is null &&
                                    targetCounts.TryGetValue(r.ProposedPath, out var cnt) &&
                                    cnt > 1;

            // External disk collision: target path already exists on disk AND is NOT one of the batch files being moved
            var hasDiskCollision = r.ErrorCode is null &&
                                   r.Changed &&
                                   !string.Equals(r.OrigPath, r.ProposedPath, StringComparison.OrdinalIgnoreCase) &&
                                   !sourcePathSet.Contains(r.ProposedPath) &&
                                   exists(r.ProposedPath);

            var hasConflict = hasBatchCollision || hasDiskCollision;
            var errorCode = r.ErrorCode ?? (hasConflict ? "NameConflict" : null);

            output.Add(new BatchRenamePreviewItem(
                r.OrigPath,
                r.OrigFileName,
                r.ProposedPath,
                r.ProposedFileName,
                r.Changed,
                hasConflict,
                errorCode));
        }

        return output;
    }

    private static string ApplyCase(string value, BatchRenameCaseMode mode) => mode switch
    {
        BatchRenameCaseMode.Lowercase => value.ToLower(CultureInfo.CurrentCulture),
        BatchRenameCaseMode.Uppercase => value.ToUpper(CultureInfo.CurrentCulture),
        BatchRenameCaseMode.TitleCase => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(value.ToLower(CultureInfo.CurrentCulture)),
        _ => value
    };
}
