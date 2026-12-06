using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.Infrastructure.Media;

public sealed class ThumbnailCache : IThumbnailCache
{
    private const int MaxThumbnailBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(15);

    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Task<string?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public ThumbnailCache(AppPaths paths, HttpClient httpClient)
    {
        _cacheDir = paths.ThumbnailCacheDirectory;
        _http = httpClient;
        Directory.CreateDirectory(_cacheDir);
    }

    public async Task<string?> GetOrDownloadAsync(string? thumbnailUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(thumbnailUrl))
            return null;

        if (File.Exists(thumbnailUrl))
            return thumbnailUrl;

        if (!Uri.TryCreate(thumbnailUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        // Normalize key with uri.AbsoluteUri for both GetOrAdd and TryRemove to eliminate _inFlight leaks (P2-09)
        var canonicalKey = uri.AbsoluteUri;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalKey)))[..24].ToLowerInvariant();
        foreach (var ext in new[] { ".jpg", ".png", ".webp" })
        {
            var existing = Path.Combine(_cacheDir, hash + ext);
            if (File.Exists(existing) && new FileInfo(existing).Length > 0)
                return existing;
        }

        // Decouple shared download task from a single caller's CancellationToken; caller awaits with WaitAsync
        var sharedTask = _inFlight.GetOrAdd(canonicalKey, _ => DownloadInternalAsync(uri, canonicalKey, hash));
        return cancellationToken.CanBeCanceled
            ? await sharedTask.WaitAsync(cancellationToken).ConfigureAwait(false)
            : await sharedTask.ConfigureAwait(false);
    }

    private async Task<string?> DownloadInternalAsync(Uri uri, string canonicalKey, string hash)
    {
        try
        {
            using var timeoutCts = new CancellationTokenSource(DownloadTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var contentType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? string.Empty;
            var ext = contentType switch
            {
                "image/png" => ".png",
                "image/webp" => ".webp",
                _ => ".jpg"
            };

            // Cap thumbnail download at 10 MB even for chunked responses without Content-Length (P2-09)
            if (resp.Content.Headers.ContentLength > MaxThumbnailBytes)
                return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[16384];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxThumbnailBytes)
                    return null;
                ms.Write(buffer, 0, read);
            }

            if (total < 64)
                return null;

            var target = Path.Combine(_cacheDir, hash + ext);
            var temp = $"{target}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, ms.ToArray(), timeoutCts.Token).ConfigureAwait(false);
                File.Move(temp, target, overwrite: true);
                return target;
            }
            finally
            {
                if (File.Exists(temp))
                    try { File.Delete(temp); } catch { }
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            _inFlight.TryRemove(canonicalKey, out _);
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
