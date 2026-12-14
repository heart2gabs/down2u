using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.Infrastructure.Companion;

/// <summary>
/// Hardened loopback-only HTTP bridge (127.0.0.1) for the down2u Chromium companion extension.
/// Strictly restricts CORS and mutating endpoints to browser extension origins + custom CSRF header.
/// </summary>
public sealed class CompanionBridgeServer : IDisposable
{
    public const int DefaultPort = 47291;
    public const int CurrentApiVersion = 3;
    public const int MinSupportedApiVersion = 2;
    public const string TokenHeaderName = "X-Down2u-Token";
    private const int MaxBodyBytes = 64 * 1024;
    private const int MaxBatchItems = 100;
    private const int MaxPairingFailedAttempts = 5;
    private static readonly TimeSpan DefaultPairingCodeLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AnalysisCacheTtl = TimeSpan.FromMinutes(3);
    private const string PairingAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // Ambiguity-free Crockford-style alphabet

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
    private readonly IBookmarksRepository? _bookmarksRepo;
    private readonly string? _sessionsFilePath;
    private readonly object _authLock = new();
    private readonly Dictionary<string, PairedSessionRecord> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private PendingPairingCode? _pendingPairingCode;
    private readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, MediaAnalysisResult Result)> _analysisCache = new(StringComparer.Ordinal);

    private sealed class PairedSessionRecord
    {
        public string SessionId { get; set; } = string.Empty;
        public string Origin { get; set; } = string.Empty;
        public string ClientName { get; set; } = string.Empty;
        public string SaltBase64 { get; set; } = string.Empty;
        public string TokenHashBase64 { get; set; } = string.Empty;
        public DateTime CreatedAtUtc { get; set; }
    }

    private sealed class PendingPairingCode
    {
        public required byte[] Salt { get; init; }
        public required byte[] NormalizedCodeHash { get; init; }
        public required DateTime ExpiresAtUtc { get; init; }
        public int FailedAttempts { get; set; }
    }

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private bool _disposed;

    public int Port { get; private set; } = DefaultPort;
    public bool IsRunning => _listener?.IsListening == true;
    public int ActiveSessionCount
    {
        get
        {
            lock (_authLock)
                return _sessions.Count;
        }
    }

    public event EventHandler<DownloadJob>? DownloadEnqueuedFromBrowser;
    public event EventHandler<string>? OpenAnalyzeRequested;
    public event EventHandler<string>? OpenJobFolderRequested;
    public event EventHandler<BookmarkItem>? BookmarkAddedFromBrowser;
    public event EventHandler? PairedSessionsChanged;

    public CompanionBridgeServer(
        IMediaAnalysisService analysisService,
        IDownloadManager downloadManager,
        IHistoryRepository historyRepo,
        ISettingsService settingsService,
        IAppUpdateService updateService,
        IDiagnosticsLogger logger,
        AppPaths? paths = null,
        IBookmarksRepository? bookmarksRepo = null)
    {
        _analysisService = analysisService;
        _downloadManager = downloadManager;
        _historyRepo = historyRepo;
        _settingsService = settingsService;
        _updateService = updateService;
        _logger = logger;
        _bookmarksRepo = bookmarksRepo;
        _sessionsFilePath = paths is not null
            ? Path.Combine(paths.DataDirectory, "companion-sessions.json")
            : null;
        LoadPersistedSessions();
    }

    /// <summary>
    /// Generates a single-use, time-limited local pairing code to link an authorized browser extension
    /// installation to this down2u instance. Never logs the code material.
    /// </summary>
    public string CreatePairingCode(TimeSpan? lifetime = null)
    {
        var effectiveLifetime = lifetime is { TotalSeconds: >= 10 and <= 1800 }
            ? lifetime.Value
            : DefaultPairingCodeLifetime;

        Span<char> raw = stackalloc char[12];
        for (var i = 0; i < raw.Length; i++)
        {
            raw[i] = PairingAlphabet[RandomNumberGenerator.GetInt32(PairingAlphabet.Length)];
        }

        var normalized = new string(raw);
        var formatted = $"{normalized[..4]}-{normalized[4..8]}-{normalized[8..12]}";
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = ComputeSaltedSha256(salt, normalized);

        lock (_authLock)
        {
            _pendingPairingCode = new PendingPairingCode
            {
                Salt = salt,
                NormalizedCodeHash = hash,
                ExpiresAtUtc = DateTime.UtcNow.Add(effectiveLifetime),
                FailedAttempts = 0
            };
        }

        _logger.Info("Companion", $"Generated single-use companion pairing code (valid for {(int)effectiveLifetime.TotalSeconds}s).");
        return formatted;
    }

    /// <summary>
    /// Issues a revocable, origin-bound session token for a specific browser extension origin.
    /// Stores only the salted SHA-256 hash; never logs or persists plaintext tokens.
    /// </summary>
    public string PairExtensionDirectly(string extensionOrigin, string? clientName = null)
    {
        var normalizedOrigin = NormalizeOrigin(extensionOrigin);
        if (!IsAllowedOrigin(normalizedOrigin))
            throw new ArgumentException("Only valid browser extension origins may be paired.", nameof(extensionOrigin));

        var (_, token) = IssueSessionForOrigin(normalizedOrigin, clientName);
        return token;
    }

    /// <summary>
    /// Revokes a single paired extension session by its identifier.
    /// </summary>
    public bool RevokeSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        bool removed;
        lock (_authLock)
        {
            removed = _sessions.Remove(sessionId.Trim());
            if (removed)
                PersistSessionsLocked();
        }

        if (removed)
        {
            _logger.Info("Companion", "Revoked companion extension session.");
            PairedSessionsChanged?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }

    /// <summary>
    /// Revokes all paired extension sessions and invalidates any pending pairing code immediately.
    /// </summary>
    public int RevokeAllSessions()
    {
        int count;
        bool hadPending;
        lock (_authLock)
        {
            count = _sessions.Count;
            hadPending = _pendingPairingCode is not null;
            _sessions.Clear();
            _pendingPairingCode = null;
            PersistSessionsLocked();
        }

        if (count > 0 || hadPending)
        {
            _logger.Info("Companion", $"Revoked all companion sessions (count={count}).");
            PairedSessionsChanged?.Invoke(this, EventArgs.Empty);
        }

        return count;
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

            // Require an allowed extension Origin on OPTIONS, POST, and protected endpoints
            var isGet = req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase);
            var isPost = req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase);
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
                resp.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-Down2u-Client, X-Down2u-Token, Authorization";
            }

            if (req.HttpMethod.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                resp.StatusCode = hasOrigin ? 204 : 403;
                resp.Close();
                return;
            }

            var path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
            var presentedToken = ExtractPresentedToken(req);

            if ((isGet || isPost) && path == "/api/ping")
            {
                // POST /api/ping allows Chromium/Firefox extensions with host_permissions to guarantee
                // a browser-enforced Origin header (browsers omit Origin on privileged GET requests).
                if (isPost)
                {
                    var pingClientHeader = req.Headers["X-Down2u-Client"];
                    if (!string.Equals(pingClientHeader, "extension", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteJsonAsync(resp, 403, new { error = "Missing companion client header." }).ConfigureAwait(false);
                        return;
                    }

                    await DrainOptionalBodyAsync(req, ct).ConfigureAwait(false);
                }

                var isPaired = hasOrigin && TryValidateSession(origin!, presentedToken, out _);
                await WriteJsonAsync(resp, 200, new
                {
                    app = "down2u",
                    version = _updateService.CurrentVersion,
                    apiVersion = CurrentApiVersion,
                    minApiVersion = MinSupportedApiVersion,
                    ready = true,
                    authRequired = true,
                    paired = isPaired
                }).ConfigureAwait(false);
                return;
            }

            // All endpoints beyond /api/ping require explicit extension custom header + allowed extension origin
            var clientHeader = req.Headers["X-Down2u-Client"];
            if (!string.Equals(clientHeader, "extension", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(resp, 403, new { error = "Missing companion client header." }).ConfigureAwait(false);
                return;
            }

            if (!hasOrigin)
            {
                await WriteJsonAsync(resp, 403, new { error = "Extension origin required." }).ConfigureAwait(false);
                return;
            }

            // Pairing exchange endpoint: consumes a user-generated local pairing code and binds a session to this extension Origin
            if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/api/pair")
            {
                var pairBody = await ReadBodyJsonAsync<CompanionPairRequest>(req, ct).ConfigureAwait(false);
                if (pairBody is null || string.IsNullOrWhiteSpace(pairBody.PairingCode))
                {
                    await WriteJsonAsync(resp, 400, new { error = "Missing pairing code." }).ConfigureAwait(false);
                    return;
                }

                if (!TryConsumePairingCode(pairBody.PairingCode))
                {
                    await WriteJsonAsync(resp, 401, new { error = "Invalid or expired pairing code.", pairingRequired = true }).ConfigureAwait(false);
                    return;
                }

                var (sessionId, token) = IssueSessionForOrigin(NormalizeOrigin(origin!), pairBody.ClientName);
                await WriteJsonAsync(resp, 200, new
                {
                    ok = true,
                    sessionId,
                    token,
                    origin = NormalizeOrigin(origin!)
                }).ConfigureAwait(false);
                return;
            }

            // Operation-level authorization: queue, history, analysis, and all mutations require a valid origin-bound paired session
            if (!TryValidateSession(origin!, presentedToken, out _))
            {
                await WriteJsonAsync(resp, 401, new { error = "Companion pairing required.", pairingRequired = true }).ConfigureAwait(false);
                return;
            }

            if ((isGet || isPost) && path == "/api/queue")
            {
                if (isPost)
                    await DrainOptionalBodyAsync(req, ct).ConfigureAwait(false);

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

                if (!TryValidateRequestContext(body.Context, out var requestContext, out var contextError))
                {
                    await WriteJsonAsync(resp, 400, new { error = contextError ?? "Invalid media request context." }).ConfigureAwait(false);
                    return;
                }

                var normalizedUrl = validation.NormalizedUri.AbsoluteUri;
                var result = await GetOrAnalyzeAsync(normalizedUrl, requestContext, ct).ConfigureAwait(false);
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

                if (!TryValidateRequestContext(body.Context, out var requestContext, out var contextError))
                {
                    await WriteJsonAsync(resp, 400, new { error = contextError ?? "Invalid media request context." }).ConfigureAwait(false);
                    return;
                }

                var effectiveUrl = validation.NormalizedUri.AbsoluteUri;
                if (body.SingleItemOnly == true)
                {
                    var singleUrl = MediaIdentityHelper.BuildSingleVideoUrlIfPlaylist(effectiveUrl);
                    if (!string.IsNullOrWhiteSpace(singleUrl))
                        effectiveUrl = singleUrl;
                }

                var analysis = await GetOrAnalyzeAsync(effectiveUrl, requestContext, ct).ConfigureAwait(false);
                var item = analysis.Items.FirstOrDefault()
                    ?? throw new InvalidOperationException("No downloadable media found for this URL.");

                var downloadRequest = BuildDownloadRequest(item, body, _settingsService.Current, requestContext);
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

            if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/api/download-batch")
            {
                var body = await ReadBodyJsonAsync<CompanionBatchDownloadRequest>(req, ct).ConfigureAwait(false);
                if (body?.Items is null || body.Items.Count == 0)
                {
                    await WriteJsonAsync(resp, 400, new { error = "Missing items." }).ConfigureAwait(false);
                    return;
                }

                if (body.Items.Count > MaxBatchItems)
                {
                    await WriteJsonAsync(resp, 400, new { error = $"Batch exceeds maximum of {MaxBatchItems} items." }).ConfigureAwait(false);
                    return;
                }

                if (!TryValidateRequestContext(body.Context, out var sharedContext, out var sharedCtxError))
                {
                    await WriteJsonAsync(resp, 400, new { error = sharedCtxError ?? "Invalid media request context." }).ConfigureAwait(false);
                    return;
                }

                var settings = _settingsService.Current;
                var collectionGroupId = (body.ExportAsZip == true || body.Items.Count > 1)
                    ? $"companion_{Guid.NewGuid():N}"
                    : null;

                var requests = new List<DownloadRequest>(body.Items.Count);
                foreach (var entry in body.Items)
                {
                    if (entry is null || string.IsNullOrWhiteSpace(entry.Url))
                        continue;

                    var validation = UrlValidator.Validate(entry.Url);
                    if (!validation.IsValid || validation.NormalizedUri is null)
                    {
                        await WriteJsonAsync(resp, 400, new { error = "Invalid or blocked URL in batch." }).ConfigureAwait(false);
                        return;
                    }

                    if (!TryValidateRequestContext(entry.Context, out var itemCtx, out var itemCtxErr))
                    {
                        await WriteJsonAsync(resp, 400, new { error = itemCtxErr ?? "Invalid item request context." }).ConfigureAwait(false);
                        return;
                    }

                    var effectiveCtx = MergeContext(itemCtx, sharedContext);
                    var uri = validation.NormalizedUri;
                    var platform = PlatformRegistry.Detect(uri);
                    var mode = Enum.TryParse<DownloadMode>(entry.Mode ?? body.Mode, ignoreCase: true, out var parsedMode)
                        ? parsedMode
                        : InferBatchMode(entry.MediaKind, uri);
                    var mediaKind = Enum.TryParse<MediaKind>(entry.MediaKind, ignoreCase: true, out var parsedKind)
                        ? parsedKind
                        : (mode == DownloadMode.ImageOrCarousel ? MediaKind.Image : mode == DownloadMode.AudioOnly ? MediaKind.Audio : MediaKind.Video);
                    var targetImgFmt = Enum.TryParse<ImageFormat>(entry.TargetImageFormat ?? body.TargetImageFormat, ignoreCase: true, out var parsedImgFmt)
                        ? parsedImgFmt
                        : settings.DefaultImageFormat;

                    var title = MediaRequestContextValidator.ResolveReadableTitle(entry.Title, effectiveCtx?.PageTitle, uri.AbsoluteUri);
                    var isDirectImage = mode == DownloadMode.ImageOrCarousel || mediaKind is MediaKind.Image or MediaKind.Gif;
                    var directExt = isDirectImage ? InferExtensionFromUri(uri, "jpg") : null;

                    requests.Add(new DownloadRequest
                    {
                        Url = uri.AbsoluteUri,
                        DirectMediaUrl = isDirectImage ? uri.AbsoluteUri : null,
                        DirectMediaExtension = directExt,
                        Title = title,
                        PlatformId = platform.Id,
                        PlatformName = platform.DisplayName,
                        MediaKind = mediaKind,
                        Mode = mode,
                        VideoQuality = settings.DefaultVideoQuality,
                        VideoContainer = settings.DefaultVideoContainer,
                        AudioFormat = settings.DefaultAudioFormat,
                        AudioBitrate = settings.DefaultAudioBitrate,
                        TargetImageFormat = targetImgFmt,
                        ImageQuality = settings.DefaultImageQuality,
                        PreserveImageMetadata = settings.PreserveImageMetadata,
                        ExportGalleryAsZip = body.ExportAsZip == true,
                        KeepFilesAfterZip = settings.KeepFilesAfterZip,
                        CollectionGroupId = collectionGroupId,
                        OutputDirectory = settings.OutputDirectory,
                        OrganizeByPlatform = settings.OrganizeByPlatform,
                        FilenameTemplate = settings.FilenameTemplate,
                        DuplicatePolicy = settings.DuplicatePolicy,
                        SpeedLimitKbps = settings.SpeedLimitKbps,
                        HardwareAcceleration = settings.HardwareAcceleration,
                        NeedsPreAnalysis = !isDirectImage,
                        IsHlsStream = HlsStreamHelper.IsHlsUrl(uri),
                        RefererUrl = effectiveCtx?.Referer,
                        RequestContext = effectiveCtx
                    });
                }

                if (requests.Count == 0)
                {
                    await WriteJsonAsync(resp, 400, new { error = "No valid items to enqueue." }).ConfigureAwait(false);
                    return;
                }

                var jobs = await _downloadManager.EnqueueBatchAsync(requests, ct).ConfigureAwait(false);
                foreach (var j in jobs)
                    DownloadEnqueuedFromBrowser?.Invoke(this, j);

                await WriteJsonAsync(resp, 200, new
                {
                    ok = true,
                    count = jobs.Count,
                    jobIds = jobs.Select(j => j.Id).ToList(),
                    jobs = jobs.Select(j => new { jobId = j.Id, title = j.Title, format = j.FormatLabel }).ToList()
                }).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/api/convert-image")
            {
                var body = await ReadBodyJsonAsync<CompanionConvertImageRequest>(req, ct).ConfigureAwait(false);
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

                if (!TryValidateRequestContext(body.Context, out var requestContext, out var ctxErr))
                {
                    await WriteJsonAsync(resp, 400, new { error = ctxErr ?? "Invalid media request context." }).ConfigureAwait(false);
                    return;
                }

                var targetFormat = Enum.TryParse<ImageFormat>(body.TargetFormat, ignoreCase: true, out var parsedFmt) && parsedFmt != ImageFormat.Original
                    ? parsedFmt
                    : ImageFormat.Png;
                var settings = _settingsService.Current;
                var uri = validation.NormalizedUri;
                var platform = PlatformRegistry.Detect(uri);
                var title = MediaRequestContextValidator.ResolveReadableTitle(body.Title, requestContext?.PageTitle, uri.AbsoluteUri);

                var dlReq = new DownloadRequest
                {
                    Url = uri.AbsoluteUri,
                    DirectMediaUrl = uri.AbsoluteUri,
                    DirectMediaExtension = InferExtensionFromUri(uri, "png"),
                    Title = title,
                    PlatformId = platform.Id,
                    PlatformName = platform.DisplayName,
                    MediaKind = MediaKind.Image,
                    Mode = DownloadMode.ImageOrCarousel,
                    TargetImageFormat = targetFormat,
                    ImageQuality = Math.Clamp(body.Quality ?? settings.DefaultImageQuality, 10, 100),
                    PreserveImageMetadata = !(body.StripMetadata ?? false),
                    OutputDirectory = settings.OutputDirectory,
                    OrganizeByPlatform = settings.OrganizeByPlatform,
                    FilenameTemplate = settings.FilenameTemplate,
                    DuplicatePolicy = settings.DuplicatePolicy,
                    SpeedLimitKbps = settings.SpeedLimitKbps,
                    FormatLabel = targetFormat.ToString().ToUpperInvariant(),
                    RefererUrl = requestContext?.Referer,
                    RequestContext = requestContext
                };

                var job = await _downloadManager.EnqueueAsync(dlReq, ct).ConfigureAwait(false);
                DownloadEnqueuedFromBrowser?.Invoke(this, job);

                await WriteJsonAsync(resp, 200, new
                {
                    ok = true,
                    jobId = job.Id,
                    title = job.Title,
                    targetFormat = targetFormat.ToString()
                }).ConfigureAwait(false);
                return;
            }

            if (isGet && path == "/api/bookmarks")
            {
                if (_bookmarksRepo is null)
                {
                    await WriteJsonAsync(resp, 200, new { ok = true, items = Array.Empty<object>() }).ConfigureAwait(false);
                    return;
                }

                var list = await _bookmarksRepo.QueryAsync(limit: 50, cancellationToken: ct).ConfigureAwait(false);
                await WriteJsonAsync(resp, 200, new
                {
                    ok = true,
                    items = list.Select(b => new
                    {
                        id = b.Id,
                        url = b.Url,
                        title = b.Title,
                        platform = b.PlatformName,
                        folderTag = b.FolderTag,
                        createdAtUtc = b.CreatedAtUtc
                    }).ToList()
                }).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/api/bookmarks")
            {
                var body = await ReadBodyJsonAsync<CompanionBookmarkRequest>(req, ct).ConfigureAwait(false);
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

                if (_bookmarksRepo is null)
                {
                    await WriteJsonAsync(resp, 503, new { error = "Bookmarks service unavailable." }).ConfigureAwait(false);
                    return;
                }

                var uri = validation.NormalizedUri;
                var platform = PlatformRegistry.Detect(uri);
                var cleanTitle = MediaRequestContextValidator.ResolveReadableTitle(body.Title, body.Title, uri.AbsoluteUri);
                var existing = await _bookmarksRepo.FindByUrlAsync(uri.AbsoluteUri, ct).ConfigureAwait(false);
                if (existing is not null)
                {
                    if (!string.IsNullOrWhiteSpace(body.FolderTag))
                        existing.FolderTag = body.FolderTag.Trim()[..Math.Min(64, body.FolderTag.Trim().Length)];
                    if (!string.IsNullOrWhiteSpace(body.Notes))
                        existing.Notes = body.Notes.Trim()[..Math.Min(500, body.Notes.Trim().Length)];
                    await _bookmarksRepo.UpsertAsync(existing, ct).ConfigureAwait(false);
                    BookmarkAddedFromBrowser?.Invoke(this, existing);
                    await WriteJsonAsync(resp, 200, new
                    {
                        ok = true,
                        id = existing.Id,
                        alreadyExists = true,
                        title = existing.Title,
                        platform = existing.PlatformName
                    }).ConfigureAwait(false);
                    return;
                }

                var bookmark = new BookmarkItem
                {
                    Url = uri.AbsoluteUri,
                    NormalizedUrl = UrlValidator.CanonicalizeUrlKey(uri),
                    Title = cleanTitle,
                    PlatformId = platform.Id,
                    PlatformName = platform.DisplayName,
                    FolderTag = string.IsNullOrWhiteSpace(body.FolderTag) ? string.Empty : body.FolderTag.Trim()[..Math.Min(64, body.FolderTag.Trim().Length)],
                    Notes = string.IsNullOrWhiteSpace(body.Notes) ? string.Empty : body.Notes.Trim()[..Math.Min(500, body.Notes.Trim().Length)]
                };

                await _bookmarksRepo.UpsertAsync(bookmark, ct).ConfigureAwait(false);
                BookmarkAddedFromBrowser?.Invoke(this, bookmark);

                await WriteJsonAsync(resp, 200, new
                {
                    ok = true,
                    id = bookmark.Id,
                    alreadyExists = false,
                    title = bookmark.Title,
                    platform = bookmark.PlatformName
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

    private async Task<MediaAnalysisResult> GetOrAnalyzeAsync(
        string normalizedUrl,
        MediaRequestContext? requestContext,
        CancellationToken ct)
    {
        PruneExpiredCache();
        // Never cache cookie-authenticated analyses globally; isolate cache key by URL + Referer + Origin
        var hasCookie = !string.IsNullOrWhiteSpace(requestContext?.Cookie);
        var cacheKey = $"{UrlValidator.CanonicalizeUrlKey(normalizedUrl)}|{requestContext?.Referer ?? ""}|{requestContext?.Origin ?? ""}";
        if (!hasCookie && _analysisCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
            return cached.Result;

        var result = requestContext is not null
            ? await _analysisService.AnalyzeAsync(normalizedUrl, MediaCategory.Auto, maxItems: null, requestContext, ct).ConfigureAwait(false)
            : await _analysisService.AnalyzeAsync(normalizedUrl, ct).ConfigureAwait(false);

        if (!hasCookie)
            _analysisCache[cacheKey] = (DateTime.UtcNow.Add(AnalysisCacheTtl), result);

        return result;
    }

    private static bool TryValidateRequestContext(
        CompanionMediaContextDto? dto,
        out MediaRequestContext? sanitized,
        out string? error)
    {
        sanitized = null;
        error = null;
        if (dto is null)
            return true;

        var check = MediaRequestContextValidator.Validate(
            dto.Referer,
            dto.Origin,
            dto.UserAgent,
            dto.Cookie,
            dto.PageTitle);
        if (!check.IsValid)
        {
            error = $"Invalid request context ({check.ErrorReason}).";
            return false;
        }

        sanitized = check.SanitizedContext;
        return true;
    }

    private static MediaRequestContext? MergeContext(MediaRequestContext? primary, MediaRequestContext? fallback)
    {
        if (primary is null) return fallback;
        if (fallback is null) return primary;
        return new MediaRequestContext
        {
            Referer = primary.Referer ?? fallback.Referer,
            Origin = primary.Origin ?? fallback.Origin,
            UserAgent = primary.UserAgent ?? fallback.UserAgent,
            Cookie = primary.Cookie ?? fallback.Cookie,
            PageTitle = primary.PageTitle ?? fallback.PageTitle
        };
    }

    private static DownloadMode InferBatchMode(string? mediaKind, Uri uri)
    {
        if (string.Equals(mediaKind, "Image", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaKind, "Gif", StringComparison.OrdinalIgnoreCase))
            return DownloadMode.ImageOrCarousel;
        if (string.Equals(mediaKind, "Audio", StringComparison.OrdinalIgnoreCase))
            return DownloadMode.AudioOnly;
        var ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
        if (ext is "jpg" or "jpeg" or "png" or "webp" or "avif" or "gif" or "bmp" or "tiff" or "heic" or "ico")
            return DownloadMode.ImageOrCarousel;
        if (ext is "mp3" or "m4a" or "aac" or "wav" or "flac" or "ogg" or "opus" or "weba")
            return DownloadMode.AudioOnly;
        return DownloadMode.QuickMp4;
    }

    private static string InferExtensionFromUri(Uri uri, string fallback)
    {
        var ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.');
        return FilenameSanitizer.SanitizeExtension(ext, fallback);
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
        AppSettings settings,
        MediaRequestContext? requestContext = null)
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
            Title = MediaRequestContextValidator.ResolveReadableTitle(item.Title, requestContext?.PageTitle, item.SourceUrl),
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
            CodecLabel = eval.EffectiveCodecLabel,
            IsHlsStream = item.IsHlsStream || HlsStreamHelper.IsHlsUrl(item.SourceUrl),
            RefererUrl = requestContext?.Referer,
            RequestContext = requestContext
        };
    }

    private static async Task DrainOptionalBodyAsync(HttpListenerRequest req, CancellationToken ct)
    {
        if (!req.HasEntityBody)
            return;

        if (req.ContentLength64 > MaxBodyBytes)
            throw new InvalidOperationException("Request payload too large.");

        var buffer = new byte[1024];
        int total = 0;
        int read;
        while ((read = await req.InputStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxBodyBytes)
                throw new InvalidOperationException("Request payload too large.");
        }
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

    private static string NormalizeOrigin(string origin) =>
        origin.Trim().TrimEnd('/').ToLowerInvariant();

    private static string NormalizePairingCode(string rawCode)
    {
        var sb = new StringBuilder(rawCode.Length);
        foreach (var ch in rawCode)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }

    private static string? ExtractPresentedToken(HttpListenerRequest req)
    {
        var tokenHeader = req.Headers[TokenHeaderName];
        if (!string.IsNullOrWhiteSpace(tokenHeader))
            return tokenHeader.Trim();

        var authHeader = req.Headers["Authorization"];
        if (!string.IsNullOrWhiteSpace(authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var bearer = authHeader["Bearer ".Length..].Trim();
            if (!string.IsNullOrWhiteSpace(bearer))
                return bearer;
        }

        return null;
    }

    private static byte[] ComputeSaltedSha256(byte[] salt, string secret)
    {
        var secretBytes = Encoding.UTF8.GetBytes(secret);
        var combined = new byte[salt.Length + secretBytes.Length];
        Buffer.BlockCopy(salt, 0, combined, 0, salt.Length);
        Buffer.BlockCopy(secretBytes, 0, combined, salt.Length, secretBytes.Length);
        try
        {
            return SHA256.HashData(combined);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(combined);
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    private bool TryConsumePairingCode(string rawCode)
    {
        var normalized = NormalizePairingCode(rawCode);
        if (normalized.Length < 8)
            return false;

        lock (_authLock)
        {
            if (_pendingPairingCode is null)
                return false;

            if (DateTime.UtcNow > _pendingPairingCode.ExpiresAtUtc)
            {
                _pendingPairingCode = null;
                return false;
            }

            var candidateHash = ComputeSaltedSha256(_pendingPairingCode.Salt, normalized);
            var matched = CryptographicOperations.FixedTimeEquals(candidateHash, _pendingPairingCode.NormalizedCodeHash);
            if (matched)
            {
                _pendingPairingCode = null;
                return true;
            }

            _pendingPairingCode.FailedAttempts++;
            if (_pendingPairingCode.FailedAttempts >= MaxPairingFailedAttempts)
            {
                _pendingPairingCode = null;
                _logger.Warn("Companion", "Companion pairing code invalidated after repeated failed attempts.");
            }

            return false;
        }
    }

    private (string SessionId, string Token) IssueSessionForOrigin(string normalizedOrigin, string? clientName)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToBase64String(tokenBytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        CryptographicOperations.ZeroMemory(tokenBytes);

        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = ComputeSaltedSha256(salt, token);

        var record = new PairedSessionRecord
        {
            SessionId = sessionId,
            Origin = normalizedOrigin,
            ClientName = string.IsNullOrWhiteSpace(clientName) ? "Browser Extension" : clientName.Trim()[..Math.Min(64, clientName.Trim().Length)],
            SaltBase64 = Convert.ToBase64String(salt),
            TokenHashBase64 = Convert.ToBase64String(hash),
            CreatedAtUtc = DateTime.UtcNow
        };

        int activeCount;
        lock (_authLock)
        {
            _sessions[sessionId] = record;
            activeCount = _sessions.Count;
            PersistSessionsLocked();
        }

        _logger.Info("Companion", $"Paired companion extension session (activeSessions={activeCount}).");
        PairedSessionsChanged?.Invoke(this, EventArgs.Empty);
        return (sessionId, token);
    }

    private bool TryValidateSession(string requestOrigin, string? presentedToken, out string? sessionId)
    {
        sessionId = null;
        if (string.IsNullOrWhiteSpace(requestOrigin) || string.IsNullOrWhiteSpace(presentedToken))
            return false;

        var normalizedOrigin = NormalizeOrigin(requestOrigin);
        List<PairedSessionRecord> candidates;
        lock (_authLock)
        {
            if (_sessions.Count == 0)
                return false;
            candidates = _sessions.Values
                .Where(s => string.Equals(s.Origin, normalizedOrigin, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        foreach (var rec in candidates)
        {
            try
            {
                var salt = Convert.FromBase64String(rec.SaltBase64);
                var expectedHash = Convert.FromBase64String(rec.TokenHashBase64);
                var actualHash = ComputeSaltedSha256(salt, presentedToken);
                if (CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                {
                    sessionId = rec.SessionId;
                    return true;
                }
            }
            catch
            {
                // Ignore malformed stored record
            }
        }

        return false;
    }

    private void LoadPersistedSessions()
    {
        if (string.IsNullOrWhiteSpace(_sessionsFilePath) || !File.Exists(_sessionsFilePath))
            return;

        try
        {
            var json = File.ReadAllText(_sessionsFilePath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<PairedSessionRecord>>(json, JsonOptions);
            if (list is null)
                return;

            lock (_authLock)
            {
                _sessions.Clear();
                foreach (var rec in list)
                {
                    if (!string.IsNullOrWhiteSpace(rec.SessionId) &&
                        IsAllowedOrigin(rec.Origin) &&
                        !string.IsNullOrWhiteSpace(rec.SaltBase64) &&
                        !string.IsNullOrWhiteSpace(rec.TokenHashBase64))
                    {
                        _sessions[rec.SessionId] = rec;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Companion", $"Failed loading persisted companion sessions: {ex.Message}");
        }
    }

    private void PersistSessionsLocked()
    {
        if (string.IsNullOrWhiteSpace(_sessionsFilePath))
            return;

        try
        {
            var dir = Path.GetDirectoryName(_sessionsFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var tmp = _sessionsFilePath + $".{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(_sessions.Values.ToList(), JsonOptions);
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, _sessionsFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.Warn("Companion", $"Failed persisting companion sessions: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private sealed record CompanionPairRequest(string? PairingCode, string? ClientName);

    private sealed record CompanionMediaContextDto(
        string? Referer,
        string? Origin,
        string? UserAgent,
        string? Cookie,
        string? PageTitle);

    private sealed record CompanionAnalyzeRequest(string? Url, CompanionMediaContextDto? Context = null);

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
        bool? SingleItemOnly,
        CompanionMediaContextDto? Context = null);

    private sealed record CompanionBatchDownloadItemDto(
        string? Url,
        string? Title,
        string? Mode,
        string? MediaKind,
        string? TargetImageFormat,
        CompanionMediaContextDto? Context = null);

    private sealed record CompanionBatchDownloadRequest(
        List<CompanionBatchDownloadItemDto>? Items,
        string? Mode = null,
        string? TargetImageFormat = null,
        bool? ExportAsZip = null,
        CompanionMediaContextDto? Context = null);

    private sealed record CompanionConvertImageRequest(
        string? Url,
        string? TargetFormat = "Png",
        int? Quality = null,
        bool? StripMetadata = null,
        string? Title = null,
        CompanionMediaContextDto? Context = null);

    private sealed record CompanionBookmarkRequest(
        string? Url,
        string? Title = null,
        string? FolderTag = null,
        string? Notes = null);
}
