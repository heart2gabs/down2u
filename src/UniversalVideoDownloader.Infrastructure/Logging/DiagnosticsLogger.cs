using System.Text;
using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.Infrastructure.Logging;

public sealed class DiagnosticsLogger : IDiagnosticsLogger
{
    private const long MaxDailyLogFileBytes = 10L * 1024 * 1024; // 10 MB per daily log ceiling (P3-08)

    private static readonly Regex UrlRegex = new(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SensitiveHeaderRegex = new(
        @"(?im)\b(authorization|proxy-authorization|cookie|set-cookie|referer)\s*:\s*(?:(?!\s+\b(?:authorization|proxy-authorization|cookie|set-cookie|referer)\s*:)[^\r\n])+",
        RegexOptions.Compiled);
    private static readonly Regex RefererArgRegex = new(@"(?i)--referer\s+[^\s]+", RegexOptions.Compiled);
    private static readonly Regex SensitiveAddHeaderArgRegex = new(
        @"(?i)--add-header\s+(?:""(?:authorization|proxy-authorization|cookie|set-cookie|referer)\s*:[^""]*""|'(?:authorization|proxy-authorization|cookie|set-cookie|referer)\s*:[^']*'|(?:\b(?:authorization|proxy-authorization|cookie|set-cookie|referer)\s*:[^\r\n]+))",
        RegexOptions.Compiled);

    private readonly object _gate = new();
    public string LogDirectory { get; }
    public string CurrentLogFilePath => Path.Combine(LogDirectory, $"uvd-{DateTime.Now:yyyy-MM-dd}.log");

    public DiagnosticsLogger(AppPaths paths)
    {
        LogDirectory = paths.LogsDirectory;
        Directory.CreateDirectory(LogDirectory);
        PruneOldLogs();
    }

    public void Info(string category, string message) => Write("INFO", category, message);
    public void Warn(string category, string message) => Write("WARN", category, message);

    public void Error(string category, string message, Exception? exception = null)
    {
        var full = exception is null
            ? message
            : $"{message} | {exception.GetType().Name}: {exception.Message}";
        Write("ERROR", category, full);
    }

    public async Task<string> ReadRecentLogsAsync(int maxLines = 250, CancellationToken cancellationToken = default)
    {
        var path = CurrentLogFilePath;
        if (!File.Exists(path))
            return string.Empty;

        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var lines = new Queue<string>(maxLines);
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (lines.Count >= maxLines)
                    lines.Dequeue();
                lines.Enqueue(SanitizeMessage(line));
            }

            return string.Join(Environment.NewLine, lines);
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Redacts URLs (including trailing query parameters), sensitive headers, user profiles,
    /// Windows drive paths, UNC paths, and secret parameters before writing or exporting logs (BUG-026).
    /// </summary>
    public static string SanitizeMessage(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return string.Empty;

        // Run URL and header redaction BEFORE secret-param/path scrubbing so angle brackets or tokens
        // never split a URL and leak query parameters that appear after ?token=... (BUG-026).
        var clean = SensitiveAddHeaderArgRegex.Replace(message, "--add-header [redacted]");
        clean = RefererArgRegex.Replace(clean, "--referer [redacted]");
        clean = UrlRegex.Replace(clean, "[url redacted]");
        clean = SensitiveHeaderRegex.Replace(clean, "$1: [redacted]");
        clean = ErrorClassifier.SanitizeTechnicalDetails(clean);
        return clean.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
    }

    private void Write(string level, string category, string message)
    {
        var clean = SanitizeMessage(message);
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{category}] {clean}{Environment.NewLine}";
        lock (_gate)
        {
            try
            {
                var path = CurrentLogFilePath;
                if (File.Exists(path) && new FileInfo(path).Length >= MaxDailyLogFileBytes)
                {
                    var rotated = path + ".1";
                    File.Move(path, rotated, overwrite: true);
                }

                File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch
            {
                // Logging should never crash the application
            }
        }
    }

    private void PruneOldLogs()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-14);
            foreach (var file in Directory.GetFiles(LogDirectory, "uvd-*.log*"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // Best-effort log rotation
        }
    }
}
