using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.Infrastructure.Media;

public sealed class ThumbnailCache : IThumbnailCache
{
    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Task<string?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public ThumbnailCache(AppPaths paths, HttpClient httpClient)
    {
        _cacheDir = paths.ThumbnailCacheDirectory;
        _http = httpClient;
        Directory.CreateDirectory(_cacheDir);
    }

    public Task<string?> GetOrDownloadAsync(string? thumbnailUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(thumbnailUrl))
            return Task.FromResult<string?>(null);

        if (File.Exists(thumbnailUrl))
            return Task.FromResult<string?>(thumbnailUrl);

        if (!Uri.TryCreate(thumbnailUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return Task.FromResult<string?>(null);
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(thumbnailUrl)))[..24].ToLowerInvariant();
        foreach (var ext in new[] { ".jpg", ".png", ".webp" })
        {
            var existing = Path.Combine(_cacheDir, hash + ext);
            if (File.Exists(existing) && new FileInfo(existing).Length > 0)
                return Task.FromResult<string?>(existing);
        }

        return _inFlight.GetOrAdd(thumbnailUrl, _ => DownloadInternalAsync(uri, hash, cancellationToken));
    }

    private async Task<string?> DownloadInternalAsync(Uri uri, string hash, CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var contentType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? string.Empty;
            var ext = contentType switch
            {
                "image/png" => ".png",
                "image/webp" => ".webp",
                _ => ".jpg"
            };

            // Cap thumbnail download at 10 MB to protect memory & disk
            if (resp.Content.Headers.ContentLength > 10 * 1024 * 1024)
                return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length < 64)
                return null;

            var target = Path.Combine(_cacheDir, hash + ext);
            var temp = target + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temp, target, overwrite: true);
            return target;
        }
        catch
        {
            return null;
        }
        finally
        {
            _inFlight.TryRemove(uri.AbsoluteUri, out _);
        }
    }

    public void PruneOldEntries(int maxEntries = 400)
    {
        try
        {
            var files = new DirectoryInfo(_cacheDir)
                .GetFiles()
                .OrderByDescending(f => f.LastAccessTimeUtc)
                .Skip(maxEntries);

            foreach (var file in files)
            {
                try { file.Delete(); } catch { }
            }
        }
        catch
        {
            // Non-fatal maintenance
        }
    }
}
