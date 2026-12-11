using System.Text;

namespace UniversalVideoDownloader.Core.Services;

public enum LaunchActionKind
{
    Show,
    AnalyzeUrl,
    ConvertFiles
}

public sealed record LaunchAction(
    LaunchActionKind Kind,
    string? Url = null,
    IReadOnlyList<string>? FilePaths = null);

public static class LaunchArgumentsParser
{
    private const string UrlPrefix = "URL|";
    private const string ConvertPrefix = "CONVERT|";

    public static LaunchAction ParseCliArgs(string[]? args)
    {
        if (args is null || args.Length == 0)
            return new LaunchAction(LaunchActionKind.Show);

        var convertFiles = new List<string>();
        var collectConvert = false;

        for (var i = 0; i < args.Length; i++)
        {
            var raw = args[i]?.Trim();
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            if (raw.Equals("--convert", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("-c", StringComparison.OrdinalIgnoreCase))
            {
                collectConvert = true;
                continue;
            }

            if (raw.StartsWith("--convert=", StringComparison.OrdinalIgnoreCase))
            {
                var path = raw["--convert=".Length..].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(path))
                    convertFiles.Add(path);
                continue;
            }

            if (collectConvert)
            {
                if (raw.StartsWith("--", StringComparison.Ordinal))
                {
                    collectConvert = false;
                }
                else
                {
                    var cleaned = raw.Trim('"');
                    if (!string.IsNullOrWhiteSpace(cleaned))
                        convertFiles.Add(cleaned);
                    continue;
                }
            }
        }

        if (convertFiles.Count > 0)
        {
            return new LaunchAction(
                LaunchActionKind.ConvertFiles,
                FilePaths: convertFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }

        var url = ExtractLaunchUrl(args);
        if (!string.IsNullOrWhiteSpace(url))
        {
            return new LaunchAction(LaunchActionKind.AnalyzeUrl, Url: url);
        }

        return new LaunchAction(LaunchActionKind.Show);
    }

    public static string? ExtractLaunchUrl(string[]? args)
    {
        if (args is null) return null;

        foreach (var raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return raw;
            }

            if (raw.StartsWith("down2u://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(raw, UriKind.Absolute, out var customUri))
            {
                var query = customUri.Query.TrimStart('?');
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq > 0 && pair[..eq].Equals("url", StringComparison.OrdinalIgnoreCase))
                    {
                        var decoded = Uri.UnescapeDataString(pair[(eq + 1)..]);
                        if (decoded.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            decoded.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            return decoded;
                        }
                    }
                }
            }
        }

        return null;
    }

    public static string SerializeIpcPayload(LaunchAction action)
    {
        if (action.Kind == LaunchActionKind.ConvertFiles && action.FilePaths is { Count: > 0 })
        {
            var encoded = action.FilePaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => Convert.ToBase64String(Encoding.UTF8.GetBytes(p)));
            return ConvertPrefix + string.Join("|", encoded);
        }

        if (action.Kind == LaunchActionKind.AnalyzeUrl && !string.IsNullOrWhiteSpace(action.Url))
        {
            return UrlPrefix + action.Url.Trim();
        }

        return "SHOW";
    }

    public static LaunchAction ParseIpcPayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload) ||
            payload.Equals("SHOW", StringComparison.OrdinalIgnoreCase))
        {
            return new LaunchAction(LaunchActionKind.Show);
        }

        var trimmed = payload.Trim();
        if (trimmed.StartsWith(ConvertPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = trimmed[ConvertPrefix.Length..];
            var paths = new List<string>();
            foreach (var token in rest.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(token));
                    if (!string.IsNullOrWhiteSpace(decoded))
                        paths.Add(decoded);
                }
                catch
                {
                    // Ignore malformed base64 segments
                }
            }

            return paths.Count > 0
                ? new LaunchAction(LaunchActionKind.ConvertFiles, FilePaths: paths)
                : new LaunchAction(LaunchActionKind.Show);
        }

        if (trimmed.StartsWith(UrlPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var url = trimmed[UrlPrefix.Length..].Trim();
            return UrlValidator.Validate(url).IsValid
                ? new LaunchAction(LaunchActionKind.AnalyzeUrl, Url: url)
                : new LaunchAction(LaunchActionKind.Show);
        }

        // Backward compatibility with v2.0.3/v2.0.4 raw URL payloads
        if (UrlValidator.Validate(trimmed).IsValid)
        {
            return new LaunchAction(LaunchActionKind.AnalyzeUrl, Url: trimmed);
        }

        return new LaunchAction(LaunchActionKind.Show);
    }
}
