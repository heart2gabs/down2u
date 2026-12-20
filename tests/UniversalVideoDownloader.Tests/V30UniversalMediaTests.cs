using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Companion;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Extractors;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using UniversalVideoDownloader.Infrastructure.Updates;
using Xunit;

namespace UniversalVideoDownloader.Tests;

public sealed class V30UniversalMediaTests : IDisposable
{
    private readonly string _tempDir;

    public V30UniversalMediaTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "down2u_v30_tests_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient file handle cleanup on Windows
        }
    }

    private (AppPaths Paths, DiagnosticsLogger Logger, SqliteConnectionFactory DbFactory, SettingsService Settings) CreateTestInfra(string subName)
    {
        var dir = Path.Combine(_tempDir, subName);
        Directory.CreateDirectory(dir);
        var paths = new AppPaths(dir);
        var logger = new DiagnosticsLogger(paths);
        var dbFactory = new SqliteConnectionFactory(paths);
        var settings = new SettingsService(paths);
        settings.LoadAsync().GetAwaiter().GetResult();
        return (paths, logger, dbFactory, settings);
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "UniversalVideoDownloader.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    // ==================== 1. UNIFIED BACKUP SERVICE (SCHEMA v3 & LEGACY) ====================

    [Fact]
    public async Task BackupService_FullV3RoundTrip_GranularRestore_LegacyCompat_AndValidation()
    {
        var (_, logger1, dbFactory1, settings1) = CreateTestInfra("backup_src");
        var profileRepo1 = new SqliteMediaProfileRepository(dbFactory1);
        var profileSvc1 = new ProfileService(profileRepo1, logger1);
        var capRepo1 = new SqliteCapturePresetRepository(dbFactory1);
        var rssRepo1 = new SqliteRssRepository(dbFactory1);
        await profileSvc1.InitializeAsync();
        await capRepo1.InitializeAsync();
        await rssRepo1.InitializeAsync();

        // Populate every section
        settings1.Current.Language = "en-US";
        settings1.Current.MaxConcurrentDownloads = 5;
        await settings1.SaveAsync(settings1.Current);

        await profileSvc1.SaveProfileAsync(new MediaProfile { Id = "prof_1", Name = "Cinema 4K", Scope = MediaProfileScope.Download, IsBuiltIn = false, ConfigJson = "{}" });
        await capRepo1.UpsertAsync(new CapturePreset { Id = "cap_1", Name = "Docs Clean", PresetType = CapturePresetType.BeautifulScreenshot, ConfigJson = "{}" });
        await rssRepo1.UpsertFeedAsync(new RssFeedSubscription { Id = "rss_1", FeedUrl = "https://example.org/feed.xml", Title = "Tech Pod" });

        var backup1 = new BackupService(settings1, profileSvc1, capRepo1, rssRepo1);
        var backupFile = Path.Combine(_tempDir, "full-v3-backup.json");
        await backup1.ExportBackupAsync(backupFile);

        var inspect = await backup1.InspectBackupAsync(backupFile);
        Assert.Equal(BackupService.CurrentSchemaVersion, inspect.SchemaVersion);
        Assert.True(inspect.HasSettings);
        Assert.Equal(1, inspect.ProfilesCount);
        Assert.Equal(1, inspect.CapturePresetsCount);
        Assert.Equal(1, inspect.RssFeedsCount);

        // Restore into a completely fresh target database (only CapturePresets + RssFeeds first to verify granularity)
        var (_, logger2, dbFactory2, settings2) = CreateTestInfra("backup_dst");
        var profileSvc2 = new ProfileService(new SqliteMediaProfileRepository(dbFactory2), logger2);
        var capRepo2 = new SqliteCapturePresetRepository(dbFactory2);
        var rssRepo2 = new SqliteRssRepository(dbFactory2);
        await profileSvc2.InitializeAsync();
        await capRepo2.InitializeAsync();
        await rssRepo2.InitializeAsync();

        var backup2 = new BackupService(settings2, profileSvc2, capRepo2, rssRepo2);
        var partial = await backup2.ImportBackupAsync(backupFile, new BackupSelectionOptions
        {
            IncludeSettings = false,
            IncludeProfiles = false,
            IncludeCapturePresets = true,
            IncludeRssFeeds = true
        });
        Assert.False(partial.SettingsRestored);
        Assert.Equal(1, partial.CapturePresetsRestored);
        Assert.Equal(1, partial.RssFeedsRestored);
        Assert.Equal(0, partial.ProfilesRestored);
        Assert.Equal("pt-BR", settings2.Current.Language); // Unchanged

        // Now full restore
        var full = await backup2.ImportBackupAsync(backupFile);
        Assert.True(full.SettingsRestored);
        Assert.Equal("en-US", settings2.Current.Language);
        Assert.Equal(5, settings2.Current.MaxConcurrentDownloads);
        Assert.Equal(1, full.ProfilesRestored);
        Assert.Equal(1, full.CapturePresetsRestored);
        Assert.Equal(1, full.RssFeedsRestored);

        // Legacy v3.0 backup containing removed Automations/WatchFolders/Bookmarks sections still restores cleanly
        var legacyV30 = Path.Combine(_tempDir, "legacy-v30-with-automations.json");
        await File.WriteAllTextAsync(legacyV30, """{"SchemaVersion":3,"Settings":{"Language":"pt-BR","MaxConcurrentDownloads":3},"Automations":[{"Name":"Old"}],"Bookmarks":[{"Url":"https://example.com"}]}""");
        var legacyV30Summary = await backup2.ImportBackupAsync(legacyV30);
        Assert.True(legacyV30Summary.SettingsRestored);
        Assert.Equal(3, settings2.Current.MaxConcurrentDownloads);

        // Legacy v2.0.5 flat JSON import compatibility
        var legacyFlat = Path.Combine(_tempDir, "legacy-v205.json");
        await File.WriteAllTextAsync(legacyFlat, """{"Language":"es-ES","MaxConcurrentDownloads":4}""");
        var legacySummary = await backup2.ImportBackupAsync(legacyFlat);
        Assert.True(legacySummary.SettingsRestored);
        Assert.Equal("es-ES", settings2.Current.Language);

        // Unsupported future schema version rejected
        var futureFile = Path.Combine(_tempDir, "future-v99.json");
        await File.WriteAllTextAsync(futureFile, """{"SchemaVersion":99,"Settings":{}}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => backup2.ImportBackupAsync(futureFile));
    }

    // ==================== 2. COMPANION BRIDGE v3 & HTTP CONTEXT HARDENING (PILLAR 3) ====================

    [Fact]
    public async Task CompanionBridgeV3_EndpointsSecurityAndZeroDiskCookiesInvariant()
    {
        var (paths, logger, dbFactory, settings) = CreateTestInfra("bridge_v3");
        var historyRepo = new SqliteHistoryRepository(dbFactory);
        var queueRepo = new SqliteDownloadQueueRepository(dbFactory);
        await historyRepo.InitializeAsync();
        await queueRepo.InitializeAsync();

        using var http = new HttpClient();
        var updateSvc = new AppUpdateService(paths, http, logger, "3.0.0");
        var dlStub = new FakeDownloadManager();
        var analyzerStub = new FakeMediaAnalysisService();

        using var bridge = new CompanionBridgeServer(
            analyzerStub,
            dlStub,
            historyRepo,
            settings,
            updateSvc,
            logger,
            paths);

        var port = GetFreeLoopbackPort();
        Assert.True(bridge.Start(port));
        var origin = "chrome-extension://v3testextensionid";
        var token = bridge.PairExtensionDirectly(origin);
        var baseUrl = $"http://127.0.0.1:{port}";

        HttpRequestMessage BuildReq(HttpMethod method, string path, object? payload = null)
        {
            var req = new HttpRequestMessage(method, baseUrl + path);
            req.Headers.Add("Origin", origin);
            req.Headers.Add("X-Down2u-Client", "extension");
            req.Headers.Add(CompanionBridgeServer.TokenHeaderName, token);
            if (payload is not null)
                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            return req;
        }

        // 1. /api/ping returns apiVersion=3, minApiVersion=2
        using (var pingResp = await http.SendAsync(BuildReq(HttpMethod.Get, "/api/ping")))
        {
            Assert.Equal(HttpStatusCode.OK, pingResp.StatusCode);
            using var doc = JsonDocument.Parse(await pingResp.Content.ReadAsStringAsync());
            Assert.Equal(3, doc.RootElement.GetProperty("apiVersion").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("minApiVersion").GetInt32());
        }

        // 2. /api/download-batch with validated MediaRequestContext ("context")
        using (var batchResp = await http.SendAsync(BuildReq(HttpMethod.Post, "/api/download-batch", new
        {
            items = new object[]
            {
                new
                {
                    url = "https://cdn.example.com/stream/master.m3u8",
                    mode = "QuickMp4",
                    context = new
                    {
                        referer = "https://video.example.com/watch/42",
                        origin = "https://video.example.com",
                        userAgent = "Mozilla/5.0 Down2uTest",
                        cookie = "sid=ephemeral_only_token",
                        pageTitle = "Concert Live 4K"
                    }
                },
                new
                {
                    url = "https://cdn.example.com/gallery/photo1.jpg",
                    mode = "ImageOrCarousel"
                }
            }
        })))
        {
            Assert.Equal(HttpStatusCode.OK, batchResp.StatusCode);
            Assert.Equal(2, dlStub.EnqueuedRequests.Count);
            var firstReq = dlStub.EnqueuedRequests[0];
            Assert.Equal("https://video.example.com/watch/42", firstReq.RequestContext?.Referer);
            Assert.Equal("https://video.example.com", firstReq.RequestContext?.Origin);
            Assert.Equal("sid=ephemeral_only_token", firstReq.RequestContext?.Cookie);
            Assert.Equal("Concert Live 4K", firstReq.RequestContext?.PageTitle);
        }

        // 3. /api/convert-image
        using (var imgResp = await http.SendAsync(BuildReq(HttpMethod.Post, "/api/convert-image", new
        {
            url = "https://cdn.example.com/assets/hero.webp",
            targetFormat = "Png",
            context = new { referer = "https://cdn.example.com/" }
        })))
        {
            Assert.Equal(HttpStatusCode.OK, imgResp.StatusCode);
            var imgReq = dlStub.EnqueuedRequests.Last();
            Assert.Equal(DownloadMode.ImageOrCarousel, imgReq.Mode);
            Assert.Equal(ImageFormat.Png, imgReq.TargetImageFormat);
        }

        // 4. Reject private Referer / Origin / CRLF header injection with 400
        using (var badRef = await http.SendAsync(BuildReq(HttpMethod.Post, "/api/download", new
        {
            url = "https://cdn.example.com/video.mp4",
            context = new { referer = "http://127.0.0.1:8080/internal" }
        })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badRef.StatusCode);
        }

        using (var badOrigin = await http.SendAsync(BuildReq(HttpMethod.Post, "/api/download", new
        {
            url = "https://cdn.example.com/video.mp4",
            context = new { origin = "http://169.254.169.254" }
        })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badOrigin.StatusCode);
        }

        using (var badCrlf = await http.SendAsync(BuildReq(HttpMethod.Post, "/api/download", new
        {
            url = "https://cdn.example.com/video.mp4",
            context = new { cookie = "a=1\r\nX-Injected: evil" }
        })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badCrlf.StatusCode);
        }

        // 6. Backward compatibility: apiVersion 2 payload without requestContext still works
        using (var v2Resp = await http.SendAsync(BuildReq(HttpMethod.Post, "/api/download", new
        {
            url = "https://www.youtube.com/watch?v=legacyV2ok",
            mode = "QuickMp4"
        })))
        {
            Assert.Equal(HttpStatusCode.OK, v2Resp.StatusCode);
        }

        // 7. Zero-disk-cookie invariant: verify DownloadRequest JSON serialization + DiagnosticsLogger redaction
        var sensitiveReq = new DownloadRequest
        {
            Url = "https://cdn.example.com/private/master.m3u8",
            Title = "Sensitive Stream",
            RequestContext = new MediaRequestContext
            {
                Referer = "https://site.example.com/watch",
                Origin = "https://site.example.com",
                UserAgent = "Mozilla/5.0",
                Cookie = "session_secret=NEVER_WRITE_TO_SQLITE_99999",
                PageTitle = "Sensitive Page"
            }
        };
        var serialized = JsonSerializer.Serialize(sensitiveReq);
        Assert.DoesNotContain("NEVER_WRITE_TO_SQLITE_99999", serialized, StringComparison.Ordinal);
        Assert.Contains("https://site.example.com/watch", serialized, StringComparison.Ordinal);

        // Verify DiagnosticsLogger redacts --add-header Cookie & Authorization
        logger.Info("TestRedaction", "cmd: yt-dlp --add-header \"Cookie:sid=TOP_SECRET_LOG_COOKIE\" --add-header \"Authorization:Bearer SECRET_JWT_123\" https://example.com");
        var logText = await logger.ReadRecentLogsAsync(200);
        Assert.DoesNotContain("TOP_SECRET_LOG_COOKIE", logText, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_JWT_123", logText, StringComparison.Ordinal);
        Assert.Contains("[redacted]", logText, StringComparison.Ordinal);
    }

    [Fact]
    public void HttpContextHardening_YtDlpArgs_TitleFallback_And_ErrorClassification()
    {
        var req = new DownloadRequest
        {
            Url = "https://cdn.example.com/hls/master.m3u8",
            Title = "master",
            Mode = DownloadMode.QuickMp4,
            OutputDirectory = _tempDir,
            RequestContext = new MediaRequestContext
            {
                Referer = "https://player.example.com/embed/1",
                Origin = "https://player.example.com",
                UserAgent = "Mozilla/5.0 TestAgent",
                Cookie = "auth=ephemeral_123",
                PageTitle = "Live Session Recording"
            }
        };

        // YtDlpArgumentBuilder emits all validated context headers strictly BEFORE "--"
        var args = YtDlpArgumentBuilder.BuildArguments(req, Path.Combine(_tempDir, "out"), null, null, "medium", true).ToList();
        var separatorIdx = args.IndexOf("--");
        Assert.True(separatorIdx > 0);

        var refIdx = args.IndexOf("--referer");
        var uaIdx = args.IndexOf("--user-agent");
        var originArgIdx = args.FindIndex(a => a.StartsWith("Origin:https://player.example.com", StringComparison.Ordinal));
        var cookieArgIdx = args.FindIndex(a => a.StartsWith("Cookie:auth=ephemeral_123", StringComparison.Ordinal));

        Assert.InRange(refIdx, 0, separatorIdx - 1);
        Assert.InRange(uaIdx, 0, separatorIdx - 1);
        Assert.InRange(originArgIdx, 0, separatorIdx - 1);
        Assert.InRange(cookieArgIdx, 0, separatorIdx - 1);

        // YtDlpExtractor.BuildDumpJsonArguments also emits validated context headers before "--"
        var dumpArgs = YtDlpExtractor.BuildDumpJsonArguments(req.Url, null, null, req.RequestContext).ToList();
        var dumpSep = dumpArgs.IndexOf("--");
        Assert.True(dumpSep > 0);
        Assert.InRange(dumpArgs.IndexOf("--referer"), 0, dumpSep - 1);
        Assert.InRange(dumpArgs.IndexOf("--user-agent"), 0, dumpSep - 1);
        Assert.InRange(dumpArgs.FindIndex(a => a.StartsWith("Cookie:auth=ephemeral_123", StringComparison.Ordinal)), 0, dumpSep - 1);

        // Generic manifest title falls back to pageTitle, while specific titles stay intact
        Assert.Equal("Live Session Recording", MediaRequestContextValidator.ResolveReadableTitle("master", "Live Session Recording", req.Url));
        Assert.Equal("Live Session Recording", MediaRequestContextValidator.ResolveReadableTitle("chunklist_b1200000", "Live Session Recording", req.Url));
        Assert.Equal("Real Documentary Title", MediaRequestContextValidator.ResolveReadableTitle("Real Documentary Title", "Live Session Recording", req.Url));

        // Cloudflare / Turnstile / CAPTCHA / anti-bot / DRM honest classification
        Assert.Equal(DownloadErrorKind.AccessRestricted, ErrorClassifier.Classify("HTTP Error 403: Forbidden - Cloudflare Just a moment...").Kind);
        Assert.Equal(DownloadErrorKind.AccessRestricted, ErrorClassifier.Classify("Please complete Turnstile CAPTCHA anti-bot verification").Kind);
        var drm = ErrorClassifier.Classify("This video is DRM protected (Widevine)");
        Assert.Equal(DownloadErrorKind.PrivateOrProtected, drm.Kind);
        Assert.Equal("Error_DrmProtected", drm.ResourceKey);
    }

    // ==================== 7. CLEAN-ROOM STREAM DETECTOR ENGINE (NODE.JS FOR CHROMIUM & FIREFOX) ====================

    [Fact]
    public async Task CompanionV3_CleanRoomStreamDetector_ChromiumAndFirefox_PassFullMatrix()
    {
        var repoRoot = FindRepositoryRoot();
        var scriptPath = Path.Combine(_tempDir, "test_stream_detector_v3.cjs");
        const string nodeTestScript = """
            const fs = require('fs');
            const path = require('path');
            const assert = require('assert');

            const repoRoot = process.argv[2];
            const dirs = [
              { name: 'chromium', dir: path.join(repoRoot, 'extension', 'down2u-companion') },
              { name: 'firefox', dir: path.join(repoRoot, 'extension', 'down2u-companion-firefox') }
            ];

            // Verify clean-room MIT (zero MPL-2.0 text) and manifests
            for (const { name, dir } of dirs) {
              const manifest = JSON.parse(fs.readFileSync(path.join(dir, 'manifest.json'), 'utf8'));
              assert.strictEqual(manifest.version, '3.0.1', `${name} manifest must be 3.0.1`);
              assert.ok(manifest.permissions.includes('webRequest'), `${name} must declare webRequest`);
              if (name === 'chromium') {
                assert.ok(manifest.side_panel && manifest.side_panel.default_path === 'sidepanel.html');
                assert.ok(manifest.permissions.includes('sidePanel'));
              } else {
                assert.ok(manifest.sidebar_action && manifest.sidebar_action.default_panel === 'sidepanel.html');
                assert.strictEqual(manifest.browser_specific_settings.gecko.strict_min_version, '140.0');
                assert.deepStrictEqual(manifest.browser_specific_settings.gecko.data_collection_permissions.required, ['none']);
              }

              for (const f of ['stream-detector.js', 'i18n.js', 'background.js', 'popup.js', 'options.js']) {
                const src = fs.readFileSync(path.join(dir, f), 'utf8');
                assert.ok(!/Mozilla Public License|subject to the terms of the Mozilla|rowrawer/i.test(src), `${name}/${f} must be clean-room MIT without MPL-2.0`);
              }

              // Load engine & i18n
              const det = require(path.join(dir, 'stream-detector.js'));
              const i18n = require(path.join(dir, 'i18n.js'));

              // 1. i18n 3-language exact parity
              const ptKeys = Object.keys(i18n.CATALOG['pt-BR']).sort();
              const enKeys = Object.keys(i18n.CATALOG['en-US']).sort();
              const esKeys = Object.keys(i18n.CATALOG['es-ES']).sort();
              assert.deepStrictEqual(ptKeys, enKeys, `${name} i18n pt-BR vs en-US mismatch`);
              assert.deepStrictEqual(ptKeys, esKeys, `${name} i18n pt-BR vs es-ES mismatch`);

              // 2. Content-Type '; charset=utf-8' normalization
              assert.strictEqual(det.normalizeContentType('application/vnd.apple.mpegurl; charset=utf-8'), 'application/vnd.apple.mpegurl');
              assert.strictEqual(det.normalizeContentType('VIDEO/MP4; codecs="avc1"'), 'video/mp4');

              // 3. Strict final-segment extension matching (no false positives!)
              assert.strictEqual(det.extractPathExtension(new URL('https://cdn.example.com/hls/master.m3u8?token=abc')), 'm3u8');
              assert.strictEqual(det.extractPathExtension(new URL('https://cdn.example.com/thumb.mp4.jpg')), 'jpg');
              assert.strictEqual(det.extractPathExtension(new URL('https://cdn.example.com/assets.ts/img.png')), 'png');

              const opts = { ...det.DEFAULT_STREAM_OPTIONS };
              // False positives must return null
              assert.strictEqual(det.detectNetworkMedia({
                url: 'https://cdn.example.com/thumb.mp4.jpg',
                contentType: 'image/jpeg'
              }, opts), null);
              assert.strictEqual(det.detectNetworkMedia({
                url: 'https://cdn.example.com/assets.ts/img.png',
                contentType: 'image/png'
              }, opts), null);
              assert.strictEqual(det.detectNetworkMedia({
                url: 'https://example.com/m3u8/page.html',
                contentType: 'text/html; charset=utf-8'
              }, opts), null);

              // Valid HLS with charset Content-Type on extensionless CDN URL
              const hlsNoExt = det.detectNetworkMedia({
                url: 'https://edge.cdn.example.com/v1/stream/98123?sig=xyz',
                contentType: 'application/vnd.apple.mpegurl; charset=utf-8'
              }, opts);
              assert.ok(hlsNoExt && hlsNoExt.category === 'stream' && hlsNoExt.format === 'HLS' && hlsNoExt.isManifest === true);

              // DASH .mpd, MSS .ism/manifest, Vimeo master.json?base64_init=1, Subtitles .vtt
              const dash = det.detectNetworkMedia({ url: 'https://cdn.example.com/live/manifest.mpd' }, opts);
              assert.ok(dash && dash.category === 'stream' && dash.format === 'DASH');
              const mss = det.detectNetworkMedia({ url: 'https://cdn.example.com/vid.ism/manifest' }, opts);
              assert.ok(mss && mss.category === 'stream' && mss.format === 'MSS');
              const vimeo = det.detectNetworkMedia({ url: 'https://skyfire.vimeocdn.com/123/master.json?base64_init=1' }, opts);
              assert.ok(vimeo && vimeo.category === 'stream' && vimeo.format === 'DASH');
              const sub = det.detectNetworkMedia({ url: 'https://cdn.example.com/captions/en.vtt' }, opts);
              assert.ok(sub && sub.category === 'subtitles' && sub.format === 'VTT');

              // 4. Anti-spam: HLS segment .ts ignored when hideSegments=true; minSizeMb enforced on direct files
              const directOpts = { ...det.DEFAULT_STREAM_OPTIONS, detectDirectFiles: true, hideSegments: true, minSizeMb: 5 };
              assert.strictEqual(det.detectNetworkMedia({
                url: 'https://cdn.example.com/seg001.ts',
                contentType: 'video/mp2t'
              }, directOpts), null);
              assert.strictEqual(det.detectNetworkMedia({
                url: 'https://cdn.example.com/tiny.mp4',
                contentType: 'video/mp4',
                contentLength: 1024 * 1024
              }, directOpts), null);
              assert.ok(det.detectNetworkMedia({
                url: 'https://cdn.example.com/large.mp4',
                contentType: 'video/mp4',
                contentLength: 6 * 1024 * 1024
              }, directOpts));

              // 5. Blacklist filtering
              const blOpts = { ...det.DEFAULT_STREAM_OPTIONS, blacklist: 'ads.example.com\ntracker.test' };
              assert.strictEqual(det.detectNetworkMedia({
                url: 'https://ads.example.com/promo/master.m3u8'
              }, blOpts), null);

              // 6. requestId header correlation (Referer, Origin, User-Agent, Cookie)
              const cache = det.createRequestHeaderCache(15000);
              const parsedReqHdrs = det.parseHeaderList([
                { name: 'Referer', value: 'https://site.example.com/watch/1' },
                { name: 'Origin', value: 'https://site.example.com' },
                { name: 'User-Agent', value: 'Mozilla/5.0 UnitTest' },
                { name: 'Cookie', value: 'session=abc123' }
              ]);
              cache.set('req-42', parsedReqHdrs);
              const taken = cache.get('req-42');
              assert.strictEqual(taken.referer, 'https://site.example.com/watch/1');
              assert.strictEqual(taken.origin, 'https://site.example.com');
              assert.strictEqual(taken['user-agent'], 'Mozilla/5.0 UnitTest');
              assert.strictEqual(taken.cookie, 'session=abc123');
              cache.delete('req-42');
              assert.strictEqual(cache.get('req-42'), null);

              // 7. Incognito isolation + Cookie stripping when saving previous sessions
              const rawEntries = [
                { id: '1', url: 'https://a.com/m.m3u8', tabId: 10, incognito: false, headers: { referer: 'https://a.com', cookie: 'secret=1' } },
                { id: '2', url: 'https://b.com/p.m3u8', tabId: 20, incognito: true, headers: { referer: 'https://b.com', cookie: 'incog=2' } }
              ];
              const savedPrev = det.sanitizeEntriesForPreviousSessions(rawEntries);
              assert.strictEqual(savedPrev.length, 1);
              assert.strictEqual(savedPrev[0].id, '1');
              assert.strictEqual(savedPrev[0].headers.cookie, undefined);
              assert.strictEqual(savedPrev[0].headers.referer, 'https://a.com');

              // Non-incognito window must NEVER see incognito entries
              const normalAll = det.filterEntriesForScope(rawEntries, { scope: 'all', activeTabId: 10, isIncognitoContext: false });
              assert.strictEqual(normalAll.length, 1);
              assert.strictEqual(normalAll[0].id, '1');
              // Incognito window sees only incognito entries in its scope
              const incogTab = det.filterEntriesForScope(rawEntries, { scope: 'tab', activeTabId: 20, isIncognitoContext: true });
              assert.strictEqual(incogTab.length, 1);
              assert.strictEqual(incogTab[0].id, '2');

              // 8. Anti-Command Injection across ALL CLI generators
              const hostileEntry = {
                url: 'https://cdn.example.com/master.m3u8?x=$(calc)&y=`whoami`',
                tabTitle: 'Evil"; rm -rf /; $(calc) %COMSPEC%\r\n',
                filename: 'master.m3u8',
                category: 'stream',
                format: 'HLS',
                headers: {
                  referer: 'https://site.example.com/p?a="$(calc)"\r\nX-Bad: 1',
                  origin: 'https://site.example.com',
                  userAgent: 'UA`id`$(whoami)',
                  cookie: 'sid=1";calc;'
                }
              };
              const cliModes = ['yt-dlp', 'ffmpeg', 'streamlink', 'hlsdl', 'n_m3u8dl_re', 'kodi', 'user1', 'user2', 'user3'];
              const cliOpts = {
                ...det.DEFAULT_STREAM_OPTIONS,
                sendHeadersToApp: true,
                includeCookieInHeaders: true,
                userCommand1: 'custom1 --url "%url%" --ref "%referer%" --out "%filename%"',
                userCommand2: 'custom2 "%url%" "%origin%"',
                userCommand3: 'custom3 "%url%" "%useragent%"'
              };
              for (const mode of cliModes) {
                const cmd = det.generateCliCommand(hostileEntry, mode, cliOpts);
                assert.ok(typeof cmd === 'string' && cmd.length > 0, `Empty CLI for ${mode}`);
                assert.ok(!/[\r\n]/.test(cmd), `CRLF leaked into CLI (${mode}): ${cmd}`);
                assert.ok(!cmd.includes('$(calc)'), `Command substitution leaked into CLI (${mode}): ${cmd}`);
                assert.ok(!cmd.includes('`whoami`'), `Backtick injection leaked into CLI (${mode}): ${cmd}`);
              }

              // 9. ReDoS-guarded Regex validation
              assert.strictEqual(det.validateUserRegex('(a+)+$').valid, false);
              assert.strictEqual(det.validateUserRegex('([a-zA-Z]+)*$').valid, false);
              assert.strictEqual(det.validateUserRegex('x'.repeat(300)).valid, false);
              assert.strictEqual(det.validateUserRegex('[').valid, false);
              assert.strictEqual(det.validateUserRegex('^\\s*\\[Live\\]\\s*').valid, true);
              assert.strictEqual(det.applySafeRegexReplace('[Live] Concert', '^\\s*\\[Live\\]\\s*', ''), 'Concert');

              // 10. Strict Options JSON import validation (rejects prototype pollution, unknown schemas, & clamps bounds)
              const badSchema = det.validateAndNormalizeOptions({ schemaVersion: 99, options: { minSizeMb: 1 } });
              assert.strictEqual(badSchema.valid, false);
              const badType = det.validateAndNormalizeOptions({ minSizeMb: 'not-a-number' });
              assert.strictEqual(badType.valid, false);
              const goodCheck = det.validateAndNormalizeOptions({
                minSizeMb: 99999,
                maxSessionEntries: 5,
                copyFormat: 'invalid_mode',
                blacklist: 'good.example'
              });
              assert.strictEqual(goodCheck.valid, true);
              assert.strictEqual(({}).polluted, undefined);
              assert.ok(goodCheck.options.minSizeMb <= 10000);
              assert.ok(goodCheck.options.maxSessionEntries >= 20);
              assert.strictEqual(goodCheck.options.copyFormat, 'yt-dlp');
            }

            console.log('ALL_COMPANION_V3_TESTS_PASSED');
            """;

        await File.WriteAllTextAsync(scriptPath, nodeTestScript, new UTF8Encoding(false));

        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add(repoRoot);

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.True(proc.ExitCode == 0, $"Node stream detector test failed (exit {proc.ExitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        Assert.Contains("ALL_COMPANION_V3_TESTS_PASSED", stdout);
    }

    [Fact]
    public async Task CompanionBridgeV3_PostPingAndQueue_FixesChromiumOriginOmissionAndModernBrowserNamespace()
    {
        var (paths, logger, dbFactory, settings) = CreateTestInfra("bridge_post_ping");
        var historyRepo = new SqliteHistoryRepository(dbFactory);
        await historyRepo.InitializeAsync();

        using var http = new HttpClient();
        var updateSvc = new AppUpdateService(paths, http, logger, "3.0.2");
        var dlStub = new FakeDownloadManager();
        var analyzerStub = new FakeMediaAnalysisService();

        using var bridge = new CompanionBridgeServer(
            analyzerStub,
            dlStub,
            historyRepo,
            settings,
            updateSvc,
            logger,
            paths);

        var port = GetFreeLoopbackPort();
        Assert.True(bridge.Start(port));
        var baseUrl = $"http://127.0.0.1:{port}";
        const string extOrigin = "chrome-extension://chromium158testext";
        const string otherOrigin = "chrome-extension://otherext999999999";

        // 1. POST /api/ping rejects missing Origin (403), web Origin (403), and missing X-Down2u-Client (403)
        using (var noOrigin = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/ping"))
        {
            noOrigin.Headers.Add("X-Down2u-Client", "extension");
            using var r = await http.SendAsync(noOrigin);
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        using (var webOrigin = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/ping"))
        {
            webOrigin.Headers.Add("Origin", "https://evil.example");
            webOrigin.Headers.Add("X-Down2u-Client", "extension");
            using var r = await http.SendAsync(webOrigin);
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        using (var noClient = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/ping"))
        {
            noClient.Headers.Add("Origin", extOrigin);
            using var r = await http.SendAsync(noClient);
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        // 2. Unpaired POST /api/ping returns 200 with paired=false
        using (var unpairedPing = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/ping"))
        {
            unpairedPing.Headers.Add("Origin", extOrigin);
            unpairedPing.Headers.Add("X-Down2u-Client", "extension");
            using var r = await http.SendAsync(unpairedPing);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("authRequired").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("paired").GetBoolean());
        }

        // 3. Pair via /api/pair, then verify POST /api/ping (paired=true) and POST /api/queue (200)
        var pairCode = bridge.CreatePairingCode(TimeSpan.FromMinutes(2));
        string token;
        using (var pairReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/pair"))
        {
            pairReq.Headers.Add("Origin", extOrigin);
            pairReq.Headers.Add("X-Down2u-Client", "extension");
            pairReq.Content = new StringContent(JsonSerializer.Serialize(new { pairingCode = pairCode, clientName = "Chromium Companion v3" }), Encoding.UTF8, "application/json");
            using var pairResp = await http.SendAsync(pairReq);
            Assert.Equal(HttpStatusCode.OK, pairResp.StatusCode);
            using var doc = JsonDocument.Parse(await pairResp.Content.ReadAsStringAsync());
            token = doc.RootElement.GetProperty("token").GetString()!;
        }

        using (var pairedPing = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/ping"))
        {
            pairedPing.Headers.Add("Origin", extOrigin);
            pairedPing.Headers.Add("X-Down2u-Client", "extension");
            pairedPing.Headers.Add(CompanionBridgeServer.TokenHeaderName, token);
            using var r = await http.SendAsync(pairedPing);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("paired").GetBoolean());
        }

        using (var pairedQueue = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/queue"))
        {
            pairedQueue.Headers.Add("Origin", extOrigin);
            pairedQueue.Headers.Add("X-Down2u-Client", "extension");
            pairedQueue.Headers.Add(CompanionBridgeServer.TokenHeaderName, token);
            using var r = await http.SendAsync(pairedQueue);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("activeCount").GetInt32());
        }

        // 4. Origin-binding still holds on POST /api/ping (paired=false) and POST /api/queue (401) for another extension
        using (var wrongOriginPing = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/ping"))
        {
            wrongOriginPing.Headers.Add("Origin", otherOrigin);
            wrongOriginPing.Headers.Add("X-Down2u-Client", "extension");
            wrongOriginPing.Headers.Add(CompanionBridgeServer.TokenHeaderName, token);
            using var r = await http.SendAsync(wrongOriginPing);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("paired").GetBoolean());
        }

        using (var wrongOriginQueue = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/queue"))
        {
            wrongOriginQueue.Headers.Add("Origin", otherOrigin);
            wrongOriginQueue.Headers.Add("X-Down2u-Client", "extension");
            wrongOriginQueue.Headers.Add(CompanionBridgeServer.TokenHeaderName, token);
            using var r = await http.SendAsync(wrongOriginQueue);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        }

        // 5. Verify extension background.js under modern Chromium (globalThis.browser + chrome-extension://)
        //    and real Firefox (globalThis.browser + globalThis.chrome + moz-extension://)
        var repoRoot = FindRepositoryRoot();
        var scriptPath = Path.Combine(_tempDir, "test_companion_pairing_fix.cjs");
        const string nodeScript = """
            const fs = require('fs');
            const path = require('path');
            const vm = require('vm');
            const assert = require('assert');

            const repoRoot = process.argv[2];

            function makeResp(status, obj) {
              const raw = obj === null ? '' : JSON.stringify(obj);
              return { ok: status >= 200 && status < 300, status, async text() { return raw; } };
            }

            async function runExtension(relPath, mode) {
              const code = fs.readFileSync(path.join(repoRoot, relPath), 'utf8');
              const storage = {};
              const fetchCalls = [];
              let fetchImpl = null;
              let messageListener = null;
              let reqSpecCaptured = null;

              const runtimeUrl = mode === 'firefox-both'
                ? 'moz-extension://11111111-2222-3333-4444-555555555555/'
                : 'chrome-extension://ojejfdfkaaglcimfjoanamepojepgkeh/';

              const makeApi = () => ({
                storage: {
                  local: {
                    async get(defs) { return { ...defs, ...storage }; },
                    async set(obj) { Object.assign(storage, obj); },
                    async remove(k) { delete storage[k]; }
                  }
                },
                action: { setBadgeBackgroundColor() {}, setBadgeTextColor() {}, setBadgeText() {} },
                alarms: { create() {}, clear() {}, onAlarm: { addListener() {} } },
                runtime: {
                  getURL(p = '') { return runtimeUrl + p; },
                  onMessage: { addListener(fn) { messageListener = fn; } },
                  onInstalled: { addListener() {} },
                  onStartup: { addListener() {} }
                },
                contextMenus: {
                  removeAll(cb) { if (cb) cb(); return Promise.resolve(); },
                  create(item, cb) { if (cb) cb(); return item.id; },
                  onClicked: { addListener() {} }
                },
                webRequest: {
                  onBeforeSendHeaders: { addListener(_fn, _f, spec) { reqSpecCaptured = spec; } },
                  onHeadersReceived: { addListener() {} },
                  onCompleted: { addListener() {} },
                  onErrorOccurred: { addListener() {} }
                }
              });

              const chromeApi = makeApi();
              const browserApi = makeApi();
              const sandbox = {
                console, setTimeout, clearTimeout, AbortController, URL, Promise, Set, Map, Number, Object, Array, JSON, Error, TypeError, String, Boolean, Math, Date,
                Down2uStreamDetector: require(path.join(repoRoot, path.dirname(relPath), 'stream-detector.js')),
                Down2uI18n: require(path.join(repoRoot, path.dirname(relPath), 'i18n.js')),
                fetch: (...args) => {
                  fetchCalls.push({ url: args[0], opts: args[1] || {} });
                  return fetchImpl(...args);
                }
              };
              sandbox.globalThis = sandbox;
              sandbox.chrome = chromeApi;
              sandbox.browser = browserApi;

              vm.runInNewContext(code, sandbox, { filename: relPath });
              assert.ok(messageListener, 'onMessage listener missing');

              const isFx = mode === 'firefox-both';
              const sendMsg = (msg) => {
                if (isFx) return messageListener(msg, {});
                return new Promise((resolve) => {
                  const keepOpen = messageListener(msg, {}, resolve);
                  assert.strictEqual(keepOpen, true, 'Chromium must use sendResponse + return true even when globalThis.browser exists');
                });
              };

              // webRequest spec: Chromium gets extraHeaders; Firefox omits it
              const normalizedSpec = Array.from(reqSpecCaptured || []);
              if (isFx) {
                assert.deepStrictEqual(normalizedSpec, ['requestHeaders']);
              } else {
                assert.deepStrictEqual(normalizedSpec, ['requestHeaders', 'extraHeaders']);
              }

              // Pair -> clientName matches actual engine
              let seenClientName = null;
              fetchImpl = async (url, opts) => {
                if (url.endsWith('/api/pair')) {
                  seenClientName = JSON.parse(opts.body).clientName;
                  return makeResp(200, { ok: true, sessionId: 's1', token: 'tok_valid_1234567890abcdef' });
                }
                if (url.endsWith('/api/ping')) {
                  assert.strictEqual(opts.method, 'POST', '/api/ping must use POST so Chromium sends Origin');
                  assert.strictEqual(opts.headers['X-Down2u-Token'], 'tok_valid_1234567890abcdef');
                  return makeResp(200, { app: 'down2u', version: '3.0.2', apiVersion: 3, minApiVersion: 2, ready: true, authRequired: true, paired: true });
                }
                if (url.endsWith('/api/queue')) {
                  assert.strictEqual(opts.method, 'POST', '/api/queue must use POST so Chromium sends Origin');
                  return makeResp(200, { activeCount: 0, items: [] });
                }
                return makeResp(404, { error: 'Not found.' });
              };

              const pairRes = await sendMsg({ type: 'DOWN2U_PAIR', pairingCode: 'ABCD-EFGH-2345' });
              assert.strictEqual(pairRes.ok, true);
              assert.strictEqual(seenClientName, isFx ? 'Firefox Companion v3' : 'Chromium Companion v3');
              assert.strictEqual(storage.bridgeSessionToken, 'tok_valid_1234567890abcdef');

              const pingRes = await sendMsg({ type: 'DOWN2U_PING' });
              assert.strictEqual(pingRes.online, true);
              assert.strictEqual(pingRes.paired, true);
              assert.strictEqual(storage.bridgeSessionToken, 'tok_valid_1234567890abcdef');

              const queueRes = await sendMsg({ type: 'DOWN2U_QUEUE' });
              assert.strictEqual(queueRes.ok, true);

              // Legacy v3.0.0–v3.0.2 desktop server fallback:
              // POST /api/ping passes token validation -> 404; GET /api/ping omits Origin -> paired:false; extension must keep token & report paired:true!
              fetchImpl = async (url, opts) => {
                if (url.endsWith('/api/ping') && opts.method === 'POST') {
                  return makeResp(404, { error: 'Not found.' });
                }
                if (url.endsWith('/api/ping') && opts.method === 'GET') {
                  return makeResp(200, { app: 'down2u', version: '3.0.2', apiVersion: 3, minApiVersion: 2, ready: true, authRequired: true, paired: false });
                }
                return makeResp(404, { error: 'Not found.' });
              };
              const legacyPing = await sendMsg({ type: 'DOWN2U_PING' });
              assert.strictEqual(legacyPing.online, true);
              assert.strictEqual(legacyPing.paired, true);
              assert.strictEqual(storage.bridgeSessionToken, 'tok_valid_1234567890abcdef');
            }

            (async () => {
              await runExtension('extension/down2u-companion/background.js', 'chromium-both');
              await runExtension('extension/down2u-companion-firefox/background.js', 'firefox-both');
              console.log('PAIRING_FIX_VERIFIED');
            })().catch((err) => { console.error(err); process.exit(1); });
            """;

        await File.WriteAllTextAsync(scriptPath, nodeScript, new UTF8Encoding(false));
        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add(repoRoot);

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.True(proc.ExitCode == 0, $"Node pairing fix test failed (exit {proc.ExitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        Assert.Contains("PAIRING_FIX_VERIFIED", stdout);
    }

    // ==================== 8. DESKTOP 3-LANGUAGE LOCALIZATION PARITY ====================

    [Fact]
    public void DesktopLocalization_ThreeLanguagesHaveExactKeyParity_ZeroDuplicates_AndV30Keys()
    {
        var repoRoot = FindRepositoryRoot();
        var locDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App", "Resources", "Localization");
        var langs = new[] { "pt-BR", "en-US", "es-ES" };
        var keySets = new Dictionary<string, HashSet<string>>();
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        foreach (var lang in langs)
        {
            var file = Path.Combine(locDir, $"Strings.{lang}.xaml");
            Assert.True(File.Exists(file), $"Missing localization file: {file}");
            var doc = XDocument.Load(file);
            var keys = doc.Root!.Elements()
                .Select(e => e.Attribute(xNs + "Key")?.Value)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Cast<string>()
                .ToList();

            var duplicates = keys.GroupBy(k => k, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Assert.True(duplicates.Count == 0, $"Duplicate keys in {lang}: {string.Join(", ", duplicates)}");
            keySets[lang] = new HashSet<string>(keys, StringComparer.Ordinal);
        }

        Assert.True(keySets["pt-BR"].SetEquals(keySets["en-US"]),
            "pt-BR vs en-US diff: " + string.Join(", ", keySets["pt-BR"].SymmetricExceptWithCopy(keySets["en-US"])));
        Assert.True(keySets["pt-BR"].SetEquals(keySets["es-ES"]),
            "pt-BR vs es-ES diff: " + string.Join(", ", keySets["pt-BR"].SymmetricExceptWithCopy(keySets["es-ES"])));
    }

    [Fact]
    public void EveryTabAndSubTab_HasIsolatedScrollViewerAndResetsScrollToTopOnSwitch()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App");
        var viewsDir = Path.Combine(appDir, "Views");

        // SettingsView: 5 independent ScrollViewers (General, Downloads, Components, Advanced, Capture)
        var settingsXaml = File.ReadAllText(Path.Combine(viewsDir, "SettingsView.xaml"));
        foreach (var name in new[] { "GeneralScrollViewer", "DownloadsScrollViewer", "ComponentsScrollViewer", "AdvancedScrollViewer", "CaptureScrollViewer" })
            Assert.Contains($"x:Name=\"{name}\"", settingsXaml, StringComparison.Ordinal);

        // ToolsView: independent ScrollViewers for Catalog vs Active Tool detail
        var toolsXaml = File.ReadAllText(Path.Combine(viewsDir, "ToolsView.xaml"));
        Assert.Contains("x:Name=\"CatalogScrollViewer\"", toolsXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ActiveToolScrollViewer\"", toolsXaml, StringComparison.Ordinal);

        // Every primary tab view resets its scroll containers on visibility/sub-tab changes
        foreach (var viewCs in new[]
        {
            "HomeView.xaml.cs",
            "DownloadsView.xaml.cs",
            "HistoryView.xaml.cs",
            "ConverterView.xaml.cs",
            "ToolsView.xaml.cs",
            "CaptureHubView.xaml.cs",
            "SettingsView.xaml.cs"
        })
        {
            var code = File.ReadAllText(Path.Combine(viewsDir, viewCs));
            Assert.Contains("ResetAllScrolls()", code, StringComparison.Ordinal);
            Assert.Contains("IsVisibleChanged", code, StringComparison.Ordinal);
        }

        // MainWindow resets tab scrolls when switching primary sidebar tabs
        var mainWindowCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.xaml.cs"));
        Assert.Contains("ResetAllTabScrollPositions", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("nameof(MainViewModel.SelectedTabIndex)", mainWindowCs, StringComparison.Ordinal);
    }

    [Fact]
    public void TabSwitchingPerformance_UsesInstantTabHostLazyViewsAndNonBlockingRefreshes()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App");
        var viewsDir = Path.Combine(appDir, "Views");
        var vmDir = Path.Combine(appDir, "ViewModels");

        // Primary shell & sub-tab hosts use InstantTabHost for zero-relayout tab swaps
        Assert.True(File.Exists(Path.Combine(appDir, "Controls", "InstantTabHost.cs")));
        Assert.Contains("controls:InstantTabHost", File.ReadAllText(Path.Combine(appDir, "MainWindow.xaml")), StringComparison.Ordinal);
        Assert.Contains("controls:InstantTabHost", File.ReadAllText(Path.Combine(viewsDir, "SettingsView.xaml")), StringComparison.Ordinal);
        Assert.Contains("controls:InstantTabHost", File.ReadAllText(Path.Combine(viewsDir, "ToolsView.xaml")), StringComparison.Ordinal);

        // MainWindow lazily instantiates non-Home tabs on first visit
        var mainWindowCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.xaml.cs"));
        Assert.Contains("EnsureTabViewCreated", mainWindowCs, StringComparison.Ordinal);

        // MainViewModel uses dirty/stale-aware refreshes instead of full rebuilds + process spawns on every tab switch
        var mainVm = File.ReadAllText(Path.Combine(vmDir, "MainViewModel.cs"));
        Assert.Contains("History.RefreshIfNeededAsync()", mainVm, StringComparison.Ordinal);
        Assert.Contains("CaptureHub.RefreshIfNeededAsync()", mainVm, StringComparison.Ordinal);
        Assert.Contains("Settings.RefreshForTabEnterAsync()", mainVm, StringComparison.Ordinal);

        // SettingsViewModel enumerates WASAPI devices off the UI thread
        var settingsVm = File.ReadAllText(Path.Combine(vmDir, "SettingsViewModel.cs"));
        Assert.Contains("RefreshAudioDevicesAsync()", settingsVm, StringComparison.Ordinal);
    }

    [Fact]
    public void QuickAccessIsCollapsedByDefault_AndAllSubmenusProvideExplicitCloseButtons()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App");
        var viewsDir = Path.Combine(appDir, "Views");

        // Shared close button styles exist via ControlTemplate (never shared Content instances)
        var stylesXaml = File.ReadAllText(Path.Combine(appDir, "Themes", "ControlStyles.xaml"));
        Assert.Contains("x:Key=\"SubmenuCloseButton\"", stylesXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"SubmenuCloseIconButton\"", stylesXaml, StringComparison.Ordinal);

        // HomeView: collapsible Quick Access drawer + explicit close buttons on every submenu
        var homeXaml = File.ReadAllText(Path.Combine(viewsDir, "HomeView.xaml"));
        foreach (var cmd in new[]
        {
            "ToggleQuickToolsDrawerCommand",
            "CloseQuickToolsDrawerCommand",
            "ClosePodcastsPanelCommand",
            "CloseBatchPanelCommand",
            "CloseTechnicalDetailsCommand",
            "CloseDownloadProfileEditorCommand",
            "CloseClipPanelCommand",
            "CloseAdvancedAudioParamsCommand",
            "ClosePlatformsDialogCommand"
        })
        {
            Assert.Contains(cmd, homeXaml, StringComparison.Ordinal);
        }

        // DownloadsView, ConverterView, and MainWindow modals all provide explicit close controls
        Assert.Contains("CloseTechnicalDetailsCommand", File.ReadAllText(Path.Combine(viewsDir, "DownloadsView.xaml")), StringComparison.Ordinal);
        var converterXaml = File.ReadAllText(Path.Combine(viewsDir, "ConverterView.xaml"));
        Assert.Contains("CloseProfileEditorCommand", converterXaml, StringComparison.Ordinal);
        Assert.Contains("CloseTrimPreviewCommand", converterXaml, StringComparison.Ordinal);
        var mainXaml = File.ReadAllText(Path.Combine(appDir, "MainWindow.xaml"));
        Assert.Contains("SubmenuCloseIconButton", mainXaml, StringComparison.Ordinal);
    }

    // ==================== TEST STUBS ====================

    private sealed class FakeDownloadManager : IDownloadManager
    {
        public List<DownloadRequest> EnqueuedRequests { get; } = [];
        public List<DownloadJob> CreatedJobs { get; } = [];

        public event EventHandler<DownloadJob>? JobAdded;
        public event EventHandler<DownloadJob>? JobUpdated;
        public event EventHandler<DownloadJob>? JobRemoved;
        public event EventHandler<DownloadJob>? JobCompleted;
        public event EventHandler<DownloadJob>? JobFailed;

        public Task InitializeAndRestoreQueueAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IReadOnlyList<DownloadJob> GetSnapshot() => CreatedJobs;

        public Task<DownloadJob> EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default)
        {
            EnqueuedRequests.Add(request);
            var job = new DownloadJob
            {
                Id = Guid.NewGuid().ToString("N")[..10],
                Url = request.Url,
                Title = request.Title,
                Status = DownloadStatus.Queued
            };
            CreatedJobs.Add(job);
            JobAdded?.Invoke(this, job);
            return Task.FromResult(job);
        }

        public async Task<IReadOnlyList<DownloadJob>> EnqueueBatchAsync(IEnumerable<DownloadRequest> requests, CancellationToken cancellationToken = default)
        {
            var result = new List<DownloadJob>();
            foreach (var r in requests)
                result.Add(await EnqueueAsync(r, cancellationToken));
            return result;
        }

        public void CompleteJob(DownloadJob job, string? outputPath = null)
        {
            job.Status = DownloadStatus.Completed;
            job.OutputFilePath = outputPath;
            JobUpdated?.Invoke(this, job);
            JobCompleted?.Invoke(this, job);
        }

        public Task PauseAsync(string jobId) => Task.CompletedTask;
        public Task ResumeAsync(string jobId) => Task.CompletedTask;
        public Task CancelAsync(string jobId) => Task.CompletedTask;
        public Task RetryAsync(string jobId) => Task.CompletedTask;
        public Task MoveToTopAsync(string jobId) => Task.CompletedTask;
        public Task RemoveAsync(string jobId)
        {
            var j = CreatedJobs.FirstOrDefault(x => x.Id == jobId);
            if (j is not null) { CreatedJobs.Remove(j); JobRemoved?.Invoke(this, j); }
            return Task.CompletedTask;
        }
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync() => Task.CompletedTask;
        public Task RetryAllFailedAsync() => Task.CompletedTask;
        public Task ClearCompletedAsync() => Task.CompletedTask;
        public void ApplySettings(AppSettings settings) { }
        public Task ShutdownAsync() => Task.CompletedTask;
        public void TriggerFailed(DownloadJob job) => JobFailed?.Invoke(this, job);
    }

    private sealed class FakeMediaAnalysisService : IMediaAnalysisService
    {
        public Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, CancellationToken cancellationToken = default) =>
            AnalyzeAsync(rawUrl, (MediaRequestContext?)null, cancellationToken);

        public Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, string? refererUrl = null, CancellationToken cancellationToken = default) =>
            AnalyzeAsync(rawUrl, refererUrl is not null ? new MediaRequestContext { Referer = refererUrl } : null, cancellationToken);

        public Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, MediaRequestContext? requestContext, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MediaAnalysisResult
            {
                SourceUrl = rawUrl,
                Platform = PlatformRegistry.Detect(new Uri(rawUrl)),
                RequestContext = requestContext,
                Items =
                [
                    new MediaItemInfo
                    {
                        Id = "fake1",
                        SourceUrl = rawUrl,
                        Title = MediaRequestContextValidator.ResolveReadableTitle("master", requestContext?.PageTitle, rawUrl),
                        MediaKind = MediaKind.Video
                    }
                ]
            });
    }

    private sealed class FakeConverterService : ILocalMediaConverterService
    {
        public Task<LocalMediaProbeResult?> ProbeAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<LocalMediaProbeResult?>(null);

        public Task<LocalConversionResult> ConvertAsync(LocalConversionRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default)
        {
            var outDir = string.IsNullOrWhiteSpace(request.OutputDirectory) ? Path.GetDirectoryName(request.InputFilePath)! : request.OutputDirectory!;
            Directory.CreateDirectory(outDir);
            var outPath = Path.Combine(outDir, Path.GetFileNameWithoutExtension(request.InputFilePath) + "_conv.mp4");
            File.Copy(request.InputFilePath, outPath, overwrite: true);
            return Task.FromResult(new LocalConversionResult(true, outPath, 0, 0));
        }

        public Task<LocalConversionResult> ConcatenateAsync(LocalConcatenationRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalConversionResult(false, null, 0, 0, ErrorResourceKey: "Not implemented"));

        public Task<LocalConversionResult> CaptureFrameAsync(string inputFilePath, double timestampSeconds, ThumbnailImageFormat imageFormat, string? outputDirectory = null, DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalConversionResult(false, null, 0, 0, ErrorResourceKey: "Not implemented"));

        public Task<BatchFrameExtractionResult> ExtractFramesBatchAsync(BatchFrameExtractionRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new BatchFrameExtractionResult(false, null, [], 0, ErrorResourceKey: "Not implemented"));
    }

    private sealed class FlakyImageProcessingService : ILocalImageProcessingService
    {
        private readonly int _failOnCallNumber;
        private int _totalCalls;
        public int CompressCalls { get; private set; }
        public int StripCalls { get; private set; }

        public FlakyImageProcessingService(int failOnCallNumber = -1, int failCountOnSecondCall = 0, bool failFirstCall = false)
        {
            _failOnCallNumber = failOnCallNumber;
        }

        public Task<LocalMediaProbeResult?> ProbeImageAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<LocalMediaProbeResult?>(null);

        public async Task<LocalConversionResult> ConvertImageAsync(LocalImageConvertRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default)
        {
            _totalCalls++;
            if (_totalCalls == _failOnCallNumber)
                return new LocalConversionResult(false, null, 0, 0, ErrorResourceKey: "Simulated transient error");
            var outDir = string.IsNullOrWhiteSpace(request.OutputDirectory) ? Path.GetDirectoryName(request.InputFilePath)! : request.OutputDirectory!;
            Directory.CreateDirectory(outDir);
            var outPath = Path.Combine(outDir, Path.GetFileNameWithoutExtension(request.InputFilePath) + $"_conv{_totalCalls}.png");
            await File.WriteAllBytesAsync(outPath, "PROCESSED_IMAGE_BYTES"u8.ToArray(), cancellationToken);
            return new LocalConversionResult(true, outPath, 0, 21);
        }

        public async Task<LocalConversionResult> CompressImageAsync(LocalImageCompressRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default)
        {
            _totalCalls++;
            CompressCalls++;
            if (_totalCalls == _failOnCallNumber)
                return new LocalConversionResult(false, null, 0, 0, ErrorResourceKey: "Simulated transient error");
            var outDir = string.IsNullOrWhiteSpace(request.OutputDirectory) ? Path.GetDirectoryName(request.InputFilePath)! : request.OutputDirectory!;
            Directory.CreateDirectory(outDir);
            var outPath = Path.Combine(outDir, Path.GetFileNameWithoutExtension(request.InputFilePath) + $"_comp{_totalCalls}.png");
            await File.WriteAllBytesAsync(outPath, "COMPRESSED_IMAGE_BYTES"u8.ToArray(), cancellationToken);
            return new LocalConversionResult(true, outPath, 0, 22);
        }

        public Task<LocalConversionResult> ResizeImageAsync(LocalImageResizeRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalConversionResult(true, request.InputFilePath, 0, 0));

        public Task<LocalConversionResult> CreateAnimationFromImagesAsync(ImageSequenceAnimationRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalConversionResult(false, null, 0, 0, ErrorResourceKey: "Not implemented"));

        public Task<ImageMetadataInspectionResult?> InspectImageMetadataAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<ImageMetadataInspectionResult?>(null);

        public async Task<LocalConversionResult> StripImageMetadataAsync(string inputFilePath, string? outputDirectory = null, bool overwriteOriginal = false, DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename, CancellationToken cancellationToken = default)
        {
            _totalCalls++;
            StripCalls++;
            if (_totalCalls == _failOnCallNumber)
                return new LocalConversionResult(false, null, 0, 0, ErrorResourceKey: "Simulated transient error on step 2");
            var outDir = string.IsNullOrWhiteSpace(outputDirectory) ? Path.GetDirectoryName(inputFilePath)! : outputDirectory!;
            Directory.CreateDirectory(outDir);
            var outPath = Path.Combine(outDir, Path.GetFileNameWithoutExtension(inputFilePath) + $"_strip{_totalCalls}.png");
            await File.WriteAllBytesAsync(outPath, "STRIPPED_IMAGE_BYTES"u8.ToArray(), cancellationToken);
            return new LocalConversionResult(true, outPath, 0, 20);
        }
    }

    private sealed class SlowCancellableImageService : ILocalImageProcessingService
    {
        public TaskCompletionSource<bool> EnteredStep { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<LocalMediaProbeResult?> ProbeImageAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<LocalMediaProbeResult?>(null);

        public Task<LocalConversionResult> ConvertImageAsync(LocalImageConvertRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalConversionResult(true, request.InputFilePath, 0, 0));

        public async Task<LocalConversionResult> CompressImageAsync(LocalImageCompressRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default)
        {
            EnteredStep.TrySetResult(true);
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return new LocalConversionResult(true, request.InputFilePath, 0, 0);
        }

        public Task<LocalConversionResult> ResizeImageAsync(LocalImageResizeRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalConversionResult(true, request.InputFilePath, 0, 0));

        public Task<LocalConversionResult> CreateAnimationFromImagesAsync(ImageSequenceAnimationRequest request, IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalConversionResult(false, null, 0, 0));

        public Task<ImageMetadataInspectionResult?> InspectImageMetadataAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<ImageMetadataInspectionResult?>(null);

        public Task<LocalConversionResult> StripImageMetadataAsync(string inputFilePath, string? outputDirectory = null, bool overwriteOriginal = false, DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalConversionResult(true, inputFilePath, 0, 0));
    }

    private sealed class FakeAudioMetadataService : IAudioMetadataService
    {
        public bool SupportsTagging(string filePath) => false;
        public bool SupportsCoverArt(string filePath) => false;
        public AudioTagMetadata? ReadTags(string filePath) => null;
        public bool WriteTags(string filePath, AudioTagMetadata metadata, bool preserveExisting = true) => true;
    }

    private sealed class FakeOptionalComponentManager : IOptionalComponentManager
    {
        private readonly HashSet<string> _installed;
        public FakeOptionalComponentManager(IEnumerable<string> installedIds) =>
            _installed = new HashSet<string>(installedIds, StringComparer.OrdinalIgnoreCase);

        public event EventHandler? ComponentsChanged { add { } remove { } }
        public string ModelsDirectory => string.Empty;
        public IReadOnlyList<OptionalComponentDescriptor> GetCatalog() => [];
        public OptionalComponentDescriptor? GetDescriptor(string componentId) => null;
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<OptionalComponentStatus>> GetStatusesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OptionalComponentStatus>>([]);
        public Task<OptionalComponentStatus?> GetStatusAsync(string componentId, CancellationToken cancellationToken = default) =>
            Task.FromResult<OptionalComponentStatus?>(null);
        public Task<OptionalComponentInstallResult> InstallAsync(string componentId, IProgress<(double Percent, string Message)>? progress = null, bool forceReinstall = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OptionalComponentInstallResult(false, componentId, null, 0));
        public Task<bool> RemoveAsync(string componentId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public long CalculateTotalInstalledBytes() => 0;
        public string? ResolveVerifiedPath(string componentId) => _installed.Contains(componentId) ? "fake" : null;
        public bool IsComponentReady(string componentId) => _installed.Contains(componentId);
    }
}

internal static class HashSetDiffExtensions
{
    public static List<string> SymmetricExceptWithCopy(this HashSet<string> left, HashSet<string> right)
    {
        var copy = new HashSet<string>(left, StringComparer.Ordinal);
        copy.SymmetricExceptWith(right);
        return copy.OrderBy(x => x, StringComparer.Ordinal).ToList();
    }
}
