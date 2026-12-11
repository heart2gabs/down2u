using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Companion;

/// <summary>
/// Hardened loopback-only HTTP bridge (127.0.0.1) for the down2u Chromium companion extension.
/// Strictly restricts CORS and mutating endpoints to browser extension origins + custom CSRF header.
/// </summary>
public sealed class CompanionBridgeServer : IDisposable
{
    public const int DefaultPort = 47291;
    private const int MaxBodyBytes = 16 * 1024;
    private static readonly TimeSpan AnalysisCacheTtl = TimeSpan.FromMinutes(3);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IMediaAnalysisService _analysisService;
    private readonly IDownloadManager _downloadManager;
    private readonly IHistoryRepository _historyRepo;
    private readonly ISettingsService _settingsService;
    private readonly IAppUpdateService _updateService;
    private readonly IDiagnosticsLogger _logger;
    private readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, MediaAnalysisResult Result)> _analysisCache = new(StringComparer.OrdinalIgnoreCase);

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private bool _disposed;

    public int Port { get; private set; } = DefaultPort;
    public bool IsRunning => _listener?.IsListening == true;

    public event EventHandler<DownloadJob>? DownloadEnqueuedFromBrowser;
    public event EventHandler<string>? OpenAnalyzeRequested;
    public event EventHandler<string>? OpenJobFolderRequested;

    public CompanionBridgeServer(
        IMediaAnalysisService analysisService,
        IDownloadManager downloadManager,
        IHistoryRepository historyRepo,
        ISettingsService settingsService,
        IAppUpdateService updateService,
        IDiagnosticsLogger logger)
    {
        _analysisService = analysisService;
        _downloadManager = downloadManager;
        _historyRepo = historyRepo;
        _settingsService = settingsService;
        _updateService = updateService;
        _logger = logger;
    }

    public bool Start(int port = DefaultPort)
    {
        if (_disposed) return false;
        Stop();

        var effectivePort = port is >= 1024 and <= 65535 ? port : DefaultPort;
        try
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{effectivePort}/");
            listener.Start();

            Port = effectivePort;
            _listener = listener;
            _cts = new CancellationTokenSource();
            _listenTask = Task.Run(() => ListenLoopAsync(listener, _cts.Token));

            _logger.Info("Companion", $"Browser companion bridge listening on 127.0.0.1:{Port}");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn("Companion", $"Unable to start companion bridge on port {effectivePort}: {ex.Message}");
            return false;
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
        _listenTask = null;
    }

    public static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
            return false;

        return origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
               origin.StartsWith("edge-extension://", StringComparison.OrdinalIgnoreCase) ||
               origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase) ||
               origin.StartsWith("extension://", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowedHost(string? hostHeader, int port)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
            return false;

        var trimmed = hostHeader.Trim();
        return string.Equals(trimmed, $"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ListenLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch
            {
                continue;
            }

            _ = Task.Run(() => HandleRequestAsync(ctx, ct), ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            // Enforce strict loopback remote endpoint
            if (req.RemoteEndPoint?.Address is { } remoteIp && !IPAddress.IsLoopback(remoteIp))
            {
                await WriteJsonAsync(resp, 403, new { error = "Loopback only." }).ConfigureAwait(false);
                return;
            }

            // Defeat DNS Rebinding: Host header MUST match exact loopback listener address + port
            if (!IsAllowedHost(req.Headers["Host"], Port))
            {
                await WriteJsonAsync(resp, 403, new { error = "Host not allowed." }).ConfigureAwait(false);
                return;
            }

            // Block browser tab navigations, no-cors probes, and same-origin/same-site web requests
            var fetchMode = req.Headers["Sec-Fetch-Mode"];
            if (!string.IsNullOrWhiteSpace(fetchMode) &&
                !fetchMode.Equals("cors", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(resp, 403, new { error = "Fetch mode not allowed." }).ConfigureAwait(false);
                return;
            }

            var fetchSite = req.Headers["Sec-Fetch-Site"];
            if (!string.IsNullOrWhiteSpace(fetchSite) &&
                (fetchSite.Equals("same-origin", StringComparison.OrdinalIgnoreCase) ||
                 fetchSite.Equals("same-site", StringComparison.OrdinalIgnoreCase)))
            {
                await WriteJsonAsync(resp, 403, new { error = "Fetch site not allowed." }).ConfigureAwait(false);
                return;
            }

            var referer = req.Headers["Referer"];
            if (!string.IsNullOrWhiteSpace(referer) && !IsAllowedOrigin(referer))
            {
                await WriteJsonAsync(resp, 403, new { error = "Referer not allowed." }).ConfigureAwait(false);
                return;
            }

            var origin = req.Headers["Origin"];
            var hasOrigin = !string.IsNullOrWhiteSpace(origin);
            if (hasOrigin && !IsAllowedOrigin(origin))
            {
                await WriteJsonAsync(resp, 403, new { error = "Origin not allowed." }).ConfigureAwait(false);
                return;
            }

            // Require an allowed extension Origin on OPTIONS, POST, and /api/queue
            var isGet = req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase);
            if (!isGet && !hasOrigin)
            {
                await WriteJsonAsync(resp, 403, new { error = "Extension origin required." }).ConfigureAwait(false);
                return;
            }

            if (hasOrigin)
            {
                resp.Headers["Access-Control-Allow-Origin"] = origin!;
                resp.Headers["Vary"] = "Origin";
                resp.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                resp.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-Down2u-Client";
            }

            if (req.HttpMethod.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                resp.StatusCode = hasOrigin ? 204 : 403;
                resp.Close();
                return;
            }

            var path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();

            if (isGet && path == "/api/ping")
            {
                await WriteJsonAsync(resp, 200, new
                {
                    app = "down2u",
                    version = _updateService.CurrentVersion,
                    apiVersion = 2,
                    ready = true
                }).ConfigureAwait(false);
                return;
            }

            // All mutating / heavy / queue endpoints require explicit extension custom header + allowed origin
            var clientHeader = req.Headers["X-Down2u-Client"];
            if (!string.Equals(clientHeader, "extension", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(resp, 403, new { error = "Missing companion client header." }).ConfigureAwait(false);
                return;
            }

            if (isGet && path == "/api/queue")
            {
                if (!hasOrigin)
                {
                    await WriteJsonAsync(resp, 403, new { error = "Extension origin required." }).ConfigureAwait(false);
                    return;
                }
                var snapshot = _downloadManager.GetSnapshot();
                var activeCount = snapshot.Count(j => j.Status is DownloadStatus.Queued
                    or DownloadStatus.Analyzing
                    or DownloadStatus.Downloading
                    or DownloadStatus.Merging
                    or DownloadStatus.Converting);

                var items = snapshot.Take(12).Select(j => new
                {
                    id = j.Id,
                    title = string.IsNullOrWhiteSpace(j.Title) ? j.FileName : j.Title,
                    fileName = j.FileName,
                    platform = j.PlatformName,
                    format = j.FormatLabel,
                    quality = j.QualityLabel,
                    status = j.Status.ToString(),
                    progressPercent = Math.Round(j.ProgressPercent, 1),
                    speedText = j.SpeedBytesPerSecond > 0 ? ByteFormatter.FormatSpeed(j.SpeedBytesPerSecond) : null,
                    etaText = j.EtaSeconds.HasValue && j.Status == DownloadStatus.Downloading ? ByteFormatter.FormatEta(j.EtaSeconds) : null,
                    canPause = j.Status is DownloadStatus.Downloading or DownloadStatus.Queued or DownloadStatus.Analyzing,
                    canResume = j.Status == DownloadStatus.Paused,
                    canCancel = j.Status is DownloadStatus.Queued or DownloadStatus.Analyzing or DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Converting or DownloadStatus.Paused,
                    canOpenFolder = !string.IsNullOrWhiteSpace(j.OutputFilePath) && (File.Exists(j.OutputFilePath) || Directory.Exists(Path.GetDirectoryName(j.OutputFilePath) ?? string.Empty))
                }).ToList();

                await WriteJsonAsync(resp, 200, new { activeCount, items }).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && path.StartsWith("/api/job/", StringComparison.Ordinal))
            {
                var body = await ReadBodyJsonAsync<CompanionJobActionRequest>(req, ct).ConfigureAwait(false);
                if (body is null || string.IsNullOrWhiteSpace(body.JobId))
                {
                    await WriteJsonAsync(resp, 400, new { error = "Missing jobId." }).ConfigureAwait(false);
                    return;
                }

                var action = path["/api/job/".Length..];
                switch (action)
                {
                    case "pause":
                        await _downloadManager.PauseAsync(body.JobId).ConfigureAwait(false);
                        await WriteJsonAsync(resp, 200, new { ok = true }).ConfigureAwait(false);
                        return;
                    case "resume":
                        await _downloadManager.ResumeAsync(body.JobId).ConfigureAwait(false);
                        await WriteJsonAsync(resp, 200, new { ok = true }).ConfigureAwait(false);
                        return;
                    case "cancel":
                        await _downloadManager.CancelAsync(body.JobId).ConfigureAwait(false);
                        await WriteJsonAsync(resp, 200, new { ok = true }).ConfigureAwait(false);
                        return;
                    case "open-folder":
                        {
                            var match = _downloadManager.GetSnapshot().FirstOrDefault(j => j.Id == body.JobId);
                            if (match is null || string.IsNullOrWhiteSpace(match.OutputFilePath))
                            {
                                await WriteJsonAsync(resp, 404, new { error = "Job not found." }).ConfigureAwait(false);
                                return;
                            }
                            OpenJobFolderRequested?.Invoke(this, match.OutputFilePath);
                            await WriteJsonAsync(resp, 200, new { ok = true }).ConfigureAwait(false);
                            return;
                        }
                    default:
                        await WriteJsonAsync(resp, 404, new { error = "Unknown job action." }).ConfigureAwait(false);
                        return;
                }
            }

            if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/api/history/check")
            {
                var body = await ReadBodyJsonAsync<CompanionAnalyzeRequest>(req, ct).ConfigureAwait(false);
                if (body is null || string.IsNullOrWhiteSpace(body.Url))
                {
                    await WriteJsonAsync(resp, 400, new { error = "Missing url." }).ConfigureAwait(false);
                    return;
                }

                var validation = UrlValidator.Validate(body.Url);
                if (!validation.IsValid || validation.NormalizedUri is null)
                {
                    await WriteJsonAsync(resp, 400, new { error = "Invalid or blocked URL." }).ConfigureAwait(false);
                    return;
                }

                var existing = await _historyRepo.FindDuplicateAsync(validation.NormalizedUri.AbsoluteUri, cancellationToken: ct).ConfigureAwait(false);
                if (existing is null)
                {
                    await WriteJsonAsync(resp, 200, new { downloaded = false }).ConfigureAwait(false);
                    return;
                }

                await WriteJsonAsync(resp, 200, new
                {
                    downloaded = true,
                    downloadedAtUtc = existing.DownloadedAtUtc,
                    formattedDate = existing.DownloadedAtUtc.ToLocalTime().ToString("dd/MM/yyyy"),
                    format = existing.Format,
                    resolution = existing.Resolution,
                    fileExists = !string.IsNullOrWhiteSpace(existing.FilePath) && File.Exists(existing.FilePath)
                }).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/api/open-analyze")
            {
                var body = await ReadBodyJsonAsync<CompanionAnalyzeRequest>(req, ct).ConfigureAwait(false);
                if (body is null || string.IsNullOrWhiteSpace(body.Url))
                {
                    await WriteJsonAsync(resp, 400, new { error = "Missing url." }).ConfigureAwait(false);
                    return;
                }

                var validation = UrlValidator.Validate(body.Url);
                if (!validation.IsValid || validation.NormalizedUri is null)
                {
                    await WriteJsonAsync(resp, 400, new { error = "Invalid or blocked URL." }).ConfigureAwait(false);
                    return;
                }

                OpenAnalyzeRequested?.Invoke(this, validation.NormalizedUri.AbsoluteUri);
                await WriteJsonAsync(resp, 200, new { ok = true }).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/api/analyze")
            {
                var body = await ReadBodyJsonAsync<CompanionAnalyzeRequest>(req, ct).ConfigureAwait(false);
                if (body is null || string.IsNullOrWhiteSpace(body.Url))
                {
                    await WriteJsonAsync(resp, 400, new { error = "Missing url." }).ConfigureAwait(false);
                    return;
                }

                var validation = UrlValidator.Validate(body.Url);
                if (!validation.IsValid || validation.NormalizedUri is null)
                {
                    await WriteJsonAsync(resp, 400, new { error = "Invalid or blocked URL." }).ConfigureAwait(false);
                    return;
                }

                var normalizedUrl = validation.NormalizedUri.AbsoluteUri;
                var result = await GetOrAnalyzeAsync(normalizedUrl, ct).ConfigureAwait(false);
                var firstItem = result.Items.FirstOrDefault();
                var duplicate = await _historyRepo.FindDuplicateAsync(
                    firstItem?.SourceUrl ?? normalizedUrl,
                    firstItem?.Id,
                    result.Platform.Id,
                    ct).ConfigureAwait(false);

                var payload = BuildAnalyzeResponse(result, normalizedUrl, duplicate);
                await WriteJsonAsync(resp, 200, payload).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/api/download")
            {
                var body = await ReadBodyJsonAsync<CompanionDownloadRequest>(req, ct).ConfigureAwait(false);
                if (body is null || string.IsNullOrWhiteSpace(body.Url))
                {
                    await WriteJsonAsync(resp, 400, new { error = "Missing url." }).ConfigureAwait(false);
                    return;
                }

                var validation = UrlValidator.Validate(body.Url);
                if (!validation.IsValid || validation.NormalizedUri is null)
                {
                    await WriteJsonAsync(resp, 400, new { error = "Invalid or blocked URL." }).ConfigureAwait(false);
                    return;
                }

                var effectiveUrl = validation.NormalizedUri.AbsoluteUri;
                if (body.SingleItemOnly == true)
                {
                    var singleUrl = MediaIdentityHelper.BuildSingleVideoUrlIfPlaylist(effectiveUrl);
                    if (!string.IsNullOrWhiteSpace(singleUrl))
                        effectiveUrl = singleUrl;
                }

                var analysis = await GetOrAnalyzeAsync(effectiveUrl, ct).ConfigureAwait(false);
                var item = analysis.Items.FirstOrDefault()
                    ?? throw new InvalidOperationException("No downloadable media found for this URL.");

                var downloadRequest = BuildDownloadRequest(item, body, _settingsService.Current);
                var job = await _downloadManager.EnqueueAsync(downloadRequest, ct).ConfigureAwait(false);
                DownloadEnqueuedFromBrowser?.Invoke(this, job);

                await WriteJsonAsync(resp, 200, new
                {
                    ok = true,
                    jobId = job.Id,
                    title = job.Title,
                    format = job.FormatLabel,
                    quality = job.QualityLabel
                }).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(resp, 404, new { error = "Not found." }).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            try
            {
                await WriteJsonAsync(resp, 400, new { error = "Malformed JSON payload." }).ConfigureAwait(false);
            }
            catch
            {
                // Client may have disconnected
            }
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("payload too large", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await WriteJsonAsync(resp, 413, new { error = "Request payload too large." }).ConfigureAwait(false);
            }
            catch
            {
                // Client may have disconnected
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Companion", $"Bridge request failed: {ex.Message}");
            try
            {
                var safeMsg = ErrorClassifier.Classify(ex.Message, ex).ResourceKey;
                await WriteJsonAsync(resp, 500, new { error = safeMsg }).ConfigureAwait(false);
            }
            catch
            {
                // Client may have disconnected
            }
        }
    }

    private async Task<MediaAnalysisResult> GetOrAnalyzeAsync(string normalizedUrl, CancellationToken ct)
    {
        PruneExpiredCache();
        if (_analysisCache.TryGetValue(normalizedUrl, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
            return cached.Result;

        var result = await _analysisService.AnalyzeAsync(normalizedUrl, ct).ConfigureAwait(false);
        _analysisCache[normalizedUrl] = (DateTime.UtcNow.Add(AnalysisCacheTtl), result);
        return result;
    }

    private void PruneExpiredCache()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _analysisCache)
        {
            if (kv.Value.ExpiresUtc <= now)
                _analysisCache.TryRemove(kv.Key, out _);
        }
    }

    private static object BuildAnalyzeResponse(MediaAnalysisResult result, string originalUrl, HistoryEntry? duplicate)
    {
        var item = result.Items.FirstOrDefault();
        var formats = item?.Formats ?? [];
        var hasVideoFormats = formats.Any(f => f.HasVideo) || item?.MediaKind is MediaKind.Video or MediaKind.Gif;
        var hasAudioFormats = formats.Any(f => f.HasAudio) || hasVideoFormats || item?.MediaKind == MediaKind.Audio;

        var resolutions = new List<object>();
        if (hasVideoFormats)
        {
            var presets = FormatSelectionEngine.GetAvailableQualityPresets(formats);
            foreach (var preset in presets)
            {
                var eval = FormatSelectionEngine.Evaluate(
                    DownloadMode.Video,
                    preset,
                    VideoContainer.Mp4,
                    AudioFormat.Mp3,
                    AudioBitrate.Kbps320,
                    VideoCodecPreference.Auto,
                    preferWatermarkFree: false,
                    preferRemuxOverRecode: true,
                    formats);

                resolutions.Add(new
                {
                    preset = preset.ToString(),
                    label = FormatPresetLabel(preset, eval.EffectiveQualityLabel),
                    qualityLabel = eval.EffectiveQualityLabel,
                    estimatedSize = eval.EstimatedBytes.HasValue ? ByteFormatter.FormatBytes(eval.EstimatedBytes.Value) : null
                });
            }
        }

        var audioOptions = hasAudioFormats
            ? new object[]
            {
                new { format = "Mp3", bitrate = "Kbps320", label = "MP3 · 320 kbps" },
                new { format = "Mp3", bitrate = "Kbps192", label = "MP3 · 192 kbps" },
                new { format = "M4a", bitrate = "Original", label = "M4A · Original" },
                new { format = "Flac", bitrate = "Original", label = "FLAC · Lossless" },
                new { format = "Wav", bitrate = "Original", label = "WAV · Lossless" },
                new { format = "Opus", bitrate = "Kbps192", label = "Opus · 192 kbps" }
            }
            : Array.Empty<object>();

        var chapters = (item?.Chapters ?? [])
            .Take(60)
            .Select(c => new
            {
                title = c.Title,
                startSec = c.StartSeconds,
                endSec = c.EndSeconds,
                startLabel = ByteFormatter.FormatTimestamp(c.StartSeconds)
            })
            .ToList();

        var isLikelyPlaylist = result.IsCollection || MediaIdentityHelper.IsLikelyPlaylistUrl(originalUrl);
        var singleVideoUrl = MediaIdentityHelper.BuildSingleVideoUrlIfPlaylist(originalUrl);

        object? alreadyDownloaded = duplicate is not null
            ? new
            {
                downloadedAtUtc = duplicate.DownloadedAtUtc,
                formattedDate = duplicate.DownloadedAtUtc.ToLocalTime().ToString("dd/MM/yyyy"),
                format = duplicate.Format,
                resolution = duplicate.Resolution,
                fileExists = !string.IsNullOrWhiteSpace(duplicate.FilePath) && File.Exists(duplicate.FilePath)
            }
            : null;

        return new
        {
            url = result.SourceUrl,
            originalUrl,
            singleVideoUrl,
            title = result.Title,
            author = result.Author,
            platform = result.Platform.DisplayName,
            duration = item?.Duration.HasValue == true ? ByteFormatter.FormatDuration(item.Duration) : null,
            durationSeconds = item?.Duration?.TotalSeconds,
            thumbnailUrl = result.ThumbnailUrl,
            hasThumbnail = !string.IsNullOrWhiteSpace(result.ThumbnailUrl) || !string.IsNullOrWhiteSpace(item?.ThumbnailUrl),
            hasSubtitles = (item?.Subtitles.Count ?? 0) > 0 || result.Platform.SupportsSubtitles,
            subtitleCount = item?.Subtitles.Count ?? 0,
            isCollection = result.IsCollection,
            isLikelyPlaylist,
            collectionKind = result.CollectionKind.ToString(),
            itemCount = result.Items.Count,
            supportsVideo = hasVideoFormats,
            supportsAudio = hasAudioFormats,
            videoResolutions = resolutions,
            audioFormats = audioOptions,
            chapters,
            alreadyDownloaded
        };
    }

    private static string FormatPresetLabel(VideoQualityPreset preset, string effectiveLabel) => preset switch
    {
        VideoQualityPreset.Best => string.IsNullOrWhiteSpace(effectiveLabel) ? "Melhor qualidade" : $"Melhor ({effectiveLabel})",
        VideoQualityPreset.Uhd8K => "8K (4320p)",
        VideoQualityPreset.Uhd4K => "4K (2160p)",
        VideoQualityPreset.Qhd1440p => "1440p (2K)",
        VideoQualityPreset.Fhd1080p => string.IsNullOrWhiteSpace(effectiveLabel) ? "1080p" : effectiveLabel,
        VideoQualityPreset.Hd720p => string.IsNullOrWhiteSpace(effectiveLabel) ? "720p" : effectiveLabel,
        VideoQualityPreset.Sd480p => "480p",
        VideoQualityPreset.Low360p => "360p",
        VideoQualityPreset.Low240p => "240p",
        _ => effectiveLabel
    };

    private static DownloadRequest BuildDownloadRequest(
        MediaItemInfo item,
        CompanionDownloadRequest body,
        AppSettings settings)
    {
        var mode = Enum.TryParse<DownloadMode>(body.Mode, ignoreCase: true, out var parsedMode)
            ? parsedMode
            : DownloadMode.QuickMp4;
        var quality = Enum.TryParse<VideoQualityPreset>(body.VideoQuality, ignoreCase: true, out var parsedQ)
            ? parsedQ
            : VideoQualityPreset.Best;
        var container = Enum.TryParse<VideoContainer>(body.VideoContainer, ignoreCase: true, out var parsedC)
            ? parsedC
            : VideoContainer.Mp4;
        var audioFmt = Enum.TryParse<AudioFormat>(body.AudioFormat, ignoreCase: true, out var parsedAf)
            ? parsedAf
            : AudioFormat.Mp3;
        var audioBitrate = Enum.TryParse<AudioBitrate>(body.AudioBitrate, ignoreCase: true, out var parsedAb)
            ? parsedAb
            : AudioBitrate.Kbps320;
        var thumbFormat = Enum.TryParse<ThumbnailImageFormat>(body.ThumbnailFormat, ignoreCase: true, out var parsedTf)
            ? parsedTf
            : ThumbnailImageFormat.Jpg;
        var subFormat = Enum.TryParse<SubtitleExportFormat>(body.SubtitleFormat, ignoreCase: true, out var parsedSf)
            ? parsedSf
            : SubtitleExportFormat.Srt;

        double? clipStart = body.StartSec is >= 0 && !double.IsNaN(body.StartSec.Value) && !double.IsInfinity(body.StartSec.Value)
            ? Math.Round(body.StartSec.Value, 2)
            : null;
        double? clipEnd = body.EndSec is > 0 && !double.IsNaN(body.EndSec.Value) && !double.IsInfinity(body.EndSec.Value)
            ? Math.Round(body.EndSec.Value, 2)
            : null;
        if (clipStart.HasValue && clipEnd.HasValue && clipEnd.Value <= clipStart.Value)
        {
            clipStart = null;
            clipEnd = null;
        }

        if (mode == DownloadMode.QuickMp4)
        {
            container = VideoContainer.Mp4;
        }

        var eval = FormatSelectionEngine.Evaluate(
            mode,
            quality,
            container,
            audioFmt,
            audioBitrate,
            VideoCodecPreference.Auto,
            preferWatermarkFree: false,
            preferRemuxOverRecode: settings.PreferRemuxOverRecode,
            item.Formats,
            settings.PreferredAudioLanguage);

        var useDirect = mode is not (DownloadMode.ThumbnailOnly or DownloadMode.SubtitlesOnly) &&
                        !string.IsNullOrWhiteSpace(item.DirectMediaUrl);

        var formatLabel = mode switch
        {
            DownloadMode.ThumbnailOnly => thumbFormat.ToString().ToUpperInvariant(),
            DownloadMode.SubtitlesOnly => subFormat.ToString().ToUpperInvariant(),
            DownloadMode.AudioOnly => audioFmt.ToString().ToUpperInvariant(),
            _ => container.ToString().ToUpperInvariant()
        };

        return new DownloadRequest
        {
            Url = item.SourceUrl,
            DirectMediaUrl = useDirect ? item.DirectMediaUrl : null,
            DirectMediaExtension = useDirect ? item.DirectMediaExtension : null,
            Title = item.Title,
            Author = item.Author,
            PlatformId = item.PlatformId,
            PlatformName = item.PlatformName,
            MediaId = item.Id,
            UploadDate = item.UploadDate,
            ThumbnailUrl = item.ThumbnailUrl,
            Duration = item.Duration,
            MediaKind = item.MediaKind,
            Mode = mode,
            VideoQuality = quality,
            VideoContainer = container,
            AudioFormat = audioFmt,
            AudioBitrate = audioBitrate,
            CodecPreference = VideoCodecPreference.Auto,
            AudioLanguage = settings.PreferredAudioLanguage,
            EmbedAudioCoverArt = settings.EmbedAudioCoverArt,
            DownloadSubtitles = settings.AutoDownloadSubtitles,
            SubtitleLanguages = string.IsNullOrWhiteSpace(body.SubtitleLanguages) ? settings.SubtitleLanguages : body.SubtitleLanguages.Trim(),
            EmbedSubtitles = settings.EmbedSubtitles,
            SubtitleFormat = subFormat,
            DownloadThumbnail = settings.DownloadThumbnail,
            ThumbnailFormat = thumbFormat,
            PreserveMetadata = settings.PreserveMetadata,
            ClipStartSeconds = clipStart,
            ClipEndSeconds = clipEnd,
            OutputDirectory = settings.OutputDirectory,
            OrganizeByPlatform = settings.OrganizeByPlatform,
            FilenameTemplate = settings.FilenameTemplate,
            DuplicatePolicy = settings.DuplicatePolicy,
            SpeedLimitKbps = settings.SpeedLimitKbps,
            HardwareAcceleration = settings.HardwareAcceleration,
            FormatSelectorOverride = eval.FormatSelector,
            RequiresConversion = eval.RequiresReencode,
            EstimatedBytes = eval.EstimatedBytes,
            QualityLabel = eval.EffectiveQualityLabel,
            FormatLabel = formatLabel,
            CodecLabel = eval.EffectiveCodecLabel
        };
    }

    private static async Task<T?> ReadBodyJsonAsync<T>(HttpListenerRequest req, CancellationToken ct)
    {
        if (req.ContentLength64 > MaxBodyBytes)
            throw new InvalidOperationException("Request payload too large.");

        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        int total = 0;
        int read;
        while ((read = await req.InputStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxBodyBytes)
                throw new InvalidOperationException("Request payload too large.");
            ms.Write(buffer, 0, read);
        }

        if (total == 0) return default;
        var json = Encoding.UTF8.GetString(ms.ToArray());
        return JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        resp.Close();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private sealed record CompanionAnalyzeRequest(string? Url);

    private sealed record CompanionJobActionRequest(string? JobId);

    private sealed record CompanionDownloadRequest(
        string? Url,
        string? Mode,
        string? VideoQuality,
        string? VideoContainer,
        string? AudioFormat,
        string? AudioBitrate,
        double? StartSec,
        double? EndSec,
        string? ThumbnailFormat,
        string? SubtitleFormat,
        string? SubtitleLanguages,
        bool? SingleItemOnly);
}
