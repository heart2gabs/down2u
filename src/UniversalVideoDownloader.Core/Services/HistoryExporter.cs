using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

public static class HistoryExporter
{
    private const string CsvHeader =
        "Title,Author,Platform,MediaKind,OperationType,Format,Resolution,SizeBytes,DurationSeconds,DownloadedAtLocal,Url,FilePath";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string ExportToCsv(IEnumerable<HistoryEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CsvHeader);

        foreach (var e in entries)
        {
            AppendCsvRow(sb, e);
        }

        return sb.ToString();
    }

    public static async Task<int> WriteCsvAsync(
        Stream outputStream,
        IAsyncEnumerable<IReadOnlyList<HistoryEntry>> pages,
        CancellationToken cancellationToken = default)
    {
        await using var writer = new StreamWriter(
            outputStream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            bufferSize: 16384,
            leaveOpen: true);

        await writer.WriteLineAsync(CsvHeader.AsMemory(), cancellationToken).ConfigureAwait(false);
        var count = 0;
        var rowBuilder = new StringBuilder(512);
        await foreach (var page in pages.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            foreach (var entry in page)
            {
                rowBuilder.Clear();
                AppendCsvRow(rowBuilder, entry);
                await writer.WriteAsync(rowBuilder.ToString().AsMemory(), cancellationToken).ConfigureAwait(false);
                count++;
            }
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        return count;
    }

    public static string ExportToJson(IEnumerable<HistoryEntry> entries)
    {
        var payload = entries.Select(CreateJsonRecord).ToList();
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    public static async Task<int> WriteJsonAsync(
        Stream outputStream,
        IAsyncEnumerable<IReadOnlyList<HistoryEntry>> pages,
        CancellationToken cancellationToken = default)
    {
        await using var writer = new Utf8JsonWriter(outputStream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

        writer.WriteStartArray();
        var count = 0;
        await foreach (var page in pages.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            foreach (var entry in page)
            {
                JsonSerializer.Serialize(writer, CreateJsonRecord(entry), JsonOptions);
                count++;
            }

            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        writer.WriteEndArray();
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        return count;
    }

    public static string ExportToUrlList(IEnumerable<HistoryEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            var url = e.Url?.Trim();
            if (!string.IsNullOrWhiteSpace(url) && seen.Add(UrlValidator.CanonicalizeUrlKey(url)))
            {
                sb.AppendLine(url);
            }
        }

        return sb.ToString();
    }

    public static async Task<int> WriteUrlListAsync(
        Stream outputStream,
        IAsyncEnumerable<IReadOnlyList<HistoryEntry>> pages,
        CancellationToken cancellationToken = default)
    {
        await using var writer = new StreamWriter(
            outputStream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: 16384,
            leaveOpen: true);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        await foreach (var page in pages.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            foreach (var entry in page)
            {
                var url = entry.Url?.Trim();
                if (!string.IsNullOrWhiteSpace(url) && seen.Add(UrlValidator.CanonicalizeUrlKey(url)))
                {
                    await writer.WriteLineAsync(url.AsMemory(), cancellationToken).ConfigureAwait(false);
                    count++;
                }
            }
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        return count;
    }

    /// <summary>
    /// Streams all persisted history rows page by page and collects every entry whose file path is empty
    /// or missing on disk, ensuring no row beyond any page limit is skipped (BUG-022).
    /// </summary>
    public static async Task<IReadOnlyList<string>> FindMissingFileIdsAsync(
        IHistoryRepository repository,
        Func<string, bool>? fileExists = null,
        int pageSize = 500,
        CancellationToken cancellationToken = default)
    {
        var existsCheck = fileExists ?? File.Exists;
        var missingIds = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        await foreach (var page in repository.StreamAllFilteredPagesAsync(
            sortBy: "date_desc",
            pageSize: pageSize,
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            var pageMissing = await Task.Run(() =>
            {
                var ids = new List<string>();
                foreach (var entry in page)
                {
                    if (!seenIds.Add(entry.Id))
                        continue;

                    if (string.IsNullOrWhiteSpace(entry.FilePath) || !existsCheck(entry.FilePath))
                    {
                        ids.Add(entry.Id);
                    }
                }

                return ids;
            }, cancellationToken).ConfigureAwait(false);

            missingIds.AddRange(pageMissing);
        }

        return missingIds;
    }

    private static object CreateJsonRecord(HistoryEntry e) => new
    {
        id = e.Id,
        title = e.Title,
        author = e.Author,
        platformId = e.PlatformId,
        platformName = e.PlatformName,
        mediaKind = e.MediaKind,
        operationType = e.OperationType,
        collectionGroupId = e.CollectionGroupId,
        format = e.Format,
        resolution = e.Resolution,
        fileSizeBytes = e.FileSizeBytes,
        durationSeconds = e.DurationSeconds,
        downloadedAtUtc = e.DownloadedAtUtc,
        url = e.Url,
        filePath = e.FilePath
    };

    private static void AppendCsvRow(StringBuilder sb, HistoryEntry e)
    {
        sb.Append(EscapeCsv(e.Title)).Append(',')
          .Append(EscapeCsv(e.Author)).Append(',')
          .Append(EscapeCsv(e.PlatformName)).Append(',')
          .Append(EscapeCsv(e.MediaKind.ToString())).Append(',')
          .Append(EscapeCsv(e.OperationType.ToString())).Append(',')
          .Append(EscapeCsv(e.Format)).Append(',')
          .Append(EscapeCsv(e.Resolution)).Append(',')
          .Append(e.FileSizeBytes.ToString(CultureInfo.InvariantCulture)).Append(',')
          .Append(e.DurationSeconds?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
          .Append(EscapeCsv(e.DownloadedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',')
          .Append(EscapeCsv(e.Url)).Append(',')
          .Append(EscapeCsv(e.FilePath))
          .AppendLine();
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var safe = value;
        // Neutralize spreadsheet formula injection when CSV is opened in Excel/LibreOffice
        if (safe.Length > 0 && safe[0] is '=' or '+' or '-' or '@')
        {
            safe = "'" + safe;
        }

        var needsQuotes = safe.Contains(',') || safe.Contains('"') || safe.Contains('\r') || safe.Contains('\n');
        if (!needsQuotes)
            return safe;

        return "\"" + safe.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
