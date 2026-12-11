using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

public static class HistoryExporter
{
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
        sb.AppendLine("Title,Author,Platform,MediaKind,OperationType,Format,Resolution,SizeBytes,DurationSeconds,DownloadedAtLocal,Url,FilePath");

        foreach (var e in entries)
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

        return sb.ToString();
    }

    public static string ExportToJson(IEnumerable<HistoryEntry> entries)
    {
        var payload = entries.Select(e => new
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
        }).ToList();

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    public static string ExportToUrlList(IEnumerable<HistoryEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            var url = e.Url?.Trim();
            if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
            {
                sb.AppendLine(url);
            }
        }

        return sb.ToString();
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
