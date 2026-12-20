using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using ImageMagick;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Capture;
using UniversalVideoDownloader.Infrastructure.Companion;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using UniversalVideoDownloader.Infrastructure.Updates;
using Xunit;

namespace UniversalVideoDownloader.Tests;

/// <summary>
/// Regression tests for Stage 2 (P1) audit findings (BUG-005 through BUG-014 in FIX_PLAN.md order).
/// </summary>
public sealed class Stage2P1RegressionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;

    public Stage2P1RegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "uvd-stage2-p1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(Path.Combine(_tempDir, "appdata"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static string Sha256Hex(string path) => Sha256Hex(File.ReadAllBytes(path));

    private static byte[] CreateValidPngBytes(int width = 64, int height = 48, byte r = 40, byte g = 140, byte b = 220)
    {
        LocalImageProcessingService.EnsureResourceLimitsConfigured();
        using var img = new MagickImage(new MagickColor(r, g, b), (uint)width, (uint)height);
        img.Format = MagickFormat.Png;
        return img.ToByteArray();
    }

    private static byte[] CreateValidJpegBytes(int width = 64, int height = 48)
    {
        LocalImageProcessingService.EnsureResourceLimitsConfigured();
        using var img = new MagickImage(MagickColors.OrangeRed, (uint)width, (uint)height);
        img.Format = MagickFormat.Jpeg;
        return img.ToByteArray();
    }

    private static async Task<DownloadJob> WaitForJobStatusAsync(
        DownloadManager dm,
        string jobId,
        TimeSpan timeout,
        params DownloadStatus[] desiredStatuses)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var job = dm.GetSnapshot().FirstOrDefault(j => j.Id == jobId);
            if (job is not null && desiredStatuses.Contains(job.Status))
                return job;
            await Task.Delay(25);
        }

        var last = dm.GetSnapshot().FirstOrDefault(j => j.Id == jobId);
        throw new TimeoutException($"Timed out waiting for job {jobId}. Last status: {last?.Status}");
    }

    // ==================== BUG-005: Direct HTTP empty/HTML/truncated/mismatched validation ====================

    [Fact]
    public async Task Bug005_DirectHttpDownload_RejectsEmptyHtmlTruncatedAndMismatchedBytesAndPreservesValidPng()
    {
        var validPng = CreateValidPngBytes(72, 48);
        var validPngHash = Sha256Hex(validPng);
        var truncatedPng = validPng[..(validPng.Length / 2)];
        var jpegBytes = CreateValidJpegBytes(72, 48);
        var zipHeaderBytes = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };

        var outDir = Path.Combine(_tempDir, "bug005_out");
        Directory.CreateDirectory(outDir);

        var dbPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug005"));
        var logger = new DiagnosticsLogger(dbPaths);
        var settings = new SettingsService(dbPaths);
        await settings.LoadAsync();
        settings.Current.AutoRetryAttempts = 0;
        settings.Current.MaxConcurrentDownloads = 2;

        var factory = new SqliteConnectionFactory(dbPaths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        using var runner = new ProcessRunner();
        using var http = new HttpClient(new Bug005MockHandler(validPng, truncatedPng, jpegBytes, zipHeaderBytes));
        var deps = new DependencyManager(dbPaths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var thumbs = new ThumbnailCache(dbPaths, http);
        var imgSvc = new LocalImageProcessingService(logger);
        var dm = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, thumbs, runner, http, logger, imageProcessor: imgSvc);
        await dm.InitializeAndRestoreQueueAsync();

        try
        {
            async Task<DownloadJob> RunCaseAsync(string key)
            {
                var job = await dm.EnqueueAsync(new DownloadRequest
                {
                    Url = $"https://example.org/{key}",
                    DirectMediaUrl = $"https://example.org/{key}",
                    DirectMediaExtension = "png",
                    Title = key,
                    Mode = DownloadMode.ImageOrCarousel,
                    MediaKind = MediaKind.Image,
                    TargetImageFormat = ImageFormat.Original,
                    PreserveImageMetadata = true,
                    OutputDirectory = outDir
                });
                return await WaitForJobStatusAsync(dm, job.Id, TimeSpan.FromSeconds(5), DownloadStatus.Completed, DownloadStatus.Failed);
            }

            // Invalid cases — NONE may produce Completed, output file, or history entry
            foreach (var badKey in new[] { "204", "zero200", "html", "html_octet", "truncated_png", "jpeg_as_png", "zip_as_png" })
            {
                var res = await RunCaseAsync(badKey);
                Assert.Equal(DownloadStatus.Failed, res.Status);
                Assert.False(File.Exists(Path.Combine(outDir, badKey + ".png")), $"Invalid case '{badKey}' must NOT publish a file");
            }

            Assert.Empty(await historyRepo.QueryAsync());
            Assert.Empty(Directory.GetDirectories(outDir, ".d2u_job_*"));

            // Valid cases: image/png, application/octet-stream, and missing Content-Type + missing Content-Length
            foreach (var okKey in new[] { "valid_png", "valid_octet", "valid_no_headers" })
            {
                var res = await RunCaseAsync(okKey);
                Assert.Equal(DownloadStatus.Completed, res.Status);
                Assert.True(File.Exists(res.OutputFilePath));
                Assert.Equal(validPngHash, Sha256Hex(res.OutputFilePath!));
            }

            Assert.Equal(3, (await historyRepo.QueryAsync()).Count);
        }
        finally
        {
            await dm.ShutdownAsync();
        }
    }

    // ==================== BUG-006: HTTP 206 resume Content-Range & strong validator integrity ====================

    [Fact]
    public async Task Bug006_DirectHttpResume_ValidatesContentRangeAndStrongValidatorsAcrossAllScenarios()
    {
        var pngV1 = CreateValidPngBytes(96, 64, r: 20, g: 120, b: 240);
        // Create a second valid PNG of the EXACT SAME BYTE LENGTH as pngV1 (by padding a valid PNG tEXt/comment or raw byte buffer for test!)
        // Wait: let's construct a second valid PNG and pad/size-match cleanly via an ancillary tEXt chunk or matching exact size!
        var pngV2Base = CreateValidPngBytes(96, 64, r: 220, g: 60, b: 30);
        var (sameSizeV1, sameSizeV2) = MakeSameLengthValidPngPair(pngV1, pngV2Base);
        Assert.Equal(sameSizeV1.Length, sameSizeV2.Length);
        Assert.NotEqual(Sha256Hex(sameSizeV1), Sha256Hex(sameSizeV2));

        var hashV1 = Sha256Hex(sameSizeV1);
        var hashV2 = Sha256Hex(sameSizeV2);

        var outDir = Path.Combine(_tempDir, "bug006_out");
        Directory.CreateDirectory(outDir);

        var dbPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug006"));
        var logger = new DiagnosticsLogger(dbPaths);
        var settings = new SettingsService(dbPaths);
        await settings.LoadAsync();
        settings.Current.AutoRetryAttempts = 0;
        settings.Current.MaxConcurrentDownloads = 1;

        var factory = new SqliteConnectionFactory(dbPaths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        using var runner = new ProcessRunner();
        var handler = new Bug006MockHandler(sameSizeV1, sameSizeV2);
        using var http = new HttpClient(handler);
        var deps = new DependencyManager(dbPaths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var thumbs = new ThumbnailCache(dbPaths, http);
        var imgSvc = new LocalImageProcessingService(logger);
        var dm = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, thumbs, runner, http, logger, imageProcessor: imgSvc);
        await dm.InitializeAndRestoreQueueAsync();

        try
        {
            async Task<DownloadJob> EnqueuePausedWithStagedPartAsync(string key, byte[] partialBytes, string? etagJson = null)
            {
                var req = new DownloadRequest
                {
                    Url = $"https://example.org/{key}",
                    DirectMediaUrl = $"https://example.org/{key}",
                    DirectMediaExtension = "png",
                    Title = key,
                    Mode = DownloadMode.ImageOrCarousel,
                    MediaKind = MediaKind.Image,
                    TargetImageFormat = ImageFormat.Original,
                    PreserveImageMetadata = true,
                    OutputDirectory = outDir
                };

                var job = new DownloadJob
                {
                    Url = req.Url,
                    Title = req.Title,
                    FileName = $"{key}.png",
                    OutputFilePath = Path.Combine(outDir, $"{key}.png"),
                    Status = DownloadStatus.Paused,
                    RequestJson = System.Text.Json.JsonSerializer.Serialize(req, new System.Text.Json.JsonSerializerOptions
                    {
                        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
                    })
                };
                await queueRepo.UpsertAsync(job);

                var stagingDir = DownloadManager.GetJobStagingDirectory(outDir, job.Id);
                Directory.CreateDirectory(stagingDir);
                var partPath = Path.Combine(stagingDir, "download.png.part");
                File.WriteAllBytes(partPath, partialBytes);
                if (etagJson is not null)
                    File.WriteAllText(partPath + ".meta.json", etagJson);

                return job;
            }

            // Re-init helper to reload newly seeded Paused jobs
            async Task<DownloadJob> SeedAndResumeAsync(string key, byte[] partialBytes, string? metaJson = null)
            {
                await dm.ShutdownAsync();
                var seeded = await EnqueuePausedWithStagedPartAsync(key, partialBytes, metaJson);
                dm = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, thumbs, runner, http, logger, imageProcessor: imgSvc);
                await dm.InitializeAndRestoreQueueAsync();
                await dm.ResumeAsync(seeded.Id);
                return await WaitForJobStatusAsync(dm, seeded.Id, TimeSpan.FromSeconds(5), DownloadStatus.Completed, DownloadStatus.Failed);
            }

            string MetaJson(string key, string? strongEtag, long totalLen, bool hadWeak = false) =>
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    Url = $"https://example.org/{key}",
                    StrongETag = strongEtag,
                    LastModified = (DateTimeOffset?)null,
                    TotalLength = (long?)totalLen,
                    HadWeakETag = hadWeak
                });

            // 1. 206 continuous with matching strong ETag -> exact V1 hash via 206 resume (no full restart)
            var resCont = await SeedAndResumeAsync("cont_206", sameSizeV1[..100], MetaJson("cont_206", "\"v1\"", sameSizeV1.Length));
            Assert.Equal(DownloadStatus.Completed, resCont.Status);
            Assert.Equal(hashV1, Sha256Hex(resCont.OutputFilePath!));
            Assert.True(handler.SawValidIfRangeHeader, "Expected If-Range header with strong ETag on resume");

            // 2. 206 discontinuous (From=200 instead of 100) with healthy byte-0 fallback -> restarts cleanly & yields intact V1 hash
            var resDiscontRecover = await SeedAndResumeAsync("discont_recover", sameSizeV1[..100], MetaJson("discont_recover", "\"v1\"", sameSizeV1.Length));
            Assert.Equal(DownloadStatus.Completed, resDiscontRecover.Status);
            Assert.Equal(hashV1, Sha256Hex(resDiscontRecover.OutputFilePath!));

            // 3. 206 discontinuous when server fails byte-0 retry -> MUST fail explicitly and NEVER publish corrupted file
            var resDiscontFail = await SeedAndResumeAsync("discont_fail", sameSizeV1[..100], MetaJson("discont_fail", "\"v1\"", sameSizeV1.Length));
            Assert.Equal(DownloadStatus.Failed, resDiscontFail.Status);
            Assert.False(File.Exists(Path.Combine(outDir, "discont_fail.png")));

            // 4. 416 stale partial -> clean restart from byte 0 -> intact V1 hash
            var res416 = await SeedAndResumeAsync("stale_416", sameSizeV1[..100], MetaJson("stale_416", "\"v1\"", sameSizeV1.Length));
            Assert.Equal(DownloadStatus.Completed, res416.Status);
            Assert.Equal(hashV1, Sha256Hex(res416.OutputFilePath!));

            // 5a. Same-size content change (V1 -> V2): server honors If-Range with 200 OK -> intact V2 hash
            var resSwapIfRange = await SeedAndResumeAsync("swap_ifrange", sameSizeV1[..100], MetaJson("swap_ifrange", "\"v1\"", sameSizeV1.Length));
            Assert.Equal(DownloadStatus.Completed, resSwapIfRange.Status);
            Assert.Equal(hashV2, Sha256Hex(resSwapIfRange.OutputFilePath!));

            // 5b. Same-size content change (V1 -> V2): buggy server IGNORES If-Range and sends 206 with ETag "v2" -> rejected & restarted -> intact V2 hash!
            var resSwapBuggy206 = await SeedAndResumeAsync("swap_buggy206", sameSizeV1[..100], MetaJson("swap_buggy206", "\"v1\"", sameSizeV1.Length));
            Assert.Equal(DownloadStatus.Completed, resSwapBuggy206.Status);
            Assert.Equal(hashV2, Sha256Hex(resSwapBuggy206.OutputFilePath!));

            // 5c. Same-size content change (V1 -> V2) with NO validator saved on initial transfer -> refuses unvalidated Range & restarts -> intact V2 hash!
            var resSwapNoVal = await SeedAndResumeAsync("swap_noval", sameSizeV1[..100], MetaJson("swap_noval", null, sameSizeV1.Length));
            Assert.Equal(DownloadStatus.Completed, resSwapNoVal.Status);
            Assert.Equal(hashV2, Sha256Hex(resSwapNoVal.OutputFilePath!));
        }
        finally
        {
            await dm.ShutdownAsync();
        }
    }

    private static (byte[] PngA, byte[] PngB) MakeSameLengthValidPngPair(byte[] pngA, byte[] pngB)
    {
        if (pngA.Length == pngB.Length)
            return (pngA, pngB);

        // Insert a valid ancillary PNG tEXt chunk right before IEND on the shorter PNG so both remain 100% valid PNGs with identical byte size
        static byte[] PadPngWithTextChunk(byte[] src, int extraBytesNeeded)
        {
            // Chunk layout: 4-byte length + 4-byte type ("tEXt") + payload + 4-byte CRC32 = payload.Length + 12
            // Ensure payload >= 12 overhead; if extraBytesNeeded < 12 we pad BOTH by +16/+etc.
            var payloadLen = extraBytesNeeded - 12;
            var payload = new byte[payloadLen];
            payload[0] = (byte)'p';
            payload[1] = 0; // null separator between keyword and text
            for (var i = 2; i < payloadLen; i++)
                payload[i] = (byte)'x';

            var chunk = new byte[12 + payloadLen];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(0, 4), (uint)payloadLen);
            chunk[4] = (byte)'t'; chunk[5] = (byte)'E'; chunk[6] = (byte)'X'; chunk[7] = (byte)'t';
            payload.CopyTo(chunk, 8);
            var crc = ComputeCrc32(chunk.AsSpan(4, 4 + payloadLen));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + payloadLen, 4), crc);

            // Insert right before the 12-byte IEND chunk
            var insertAt = src.Length - 12;
            var result = new byte[src.Length + chunk.Length];
            src.AsSpan(0, insertAt).CopyTo(result);
            chunk.CopyTo(result, insertAt);
            src.AsSpan(insertAt).CopyTo(result.AsSpan(insertAt + chunk.Length));
            return result;
        }

        // Guarantee >= 16 bytes delta by adding a 20-byte chunk to the larger one if difference < 16
        if (Math.Abs(pngA.Length - pngB.Length) < 16)
        {
            if (pngA.Length >= pngB.Length)
                pngA = PadPngWithTextChunk(pngA, 20);
            else
                pngB = PadPngWithTextChunk(pngB, 20);
        }

        if (pngA.Length < pngB.Length)
            pngA = PadPngWithTextChunk(pngA, pngB.Length - pngA.Length);
        else if (pngB.Length < pngA.Length)
            pngB = PadPngWithTextChunk(pngB, pngA.Length - pngB.Length);

        return (pngA, pngB);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
        }
        return ~crc;
    }

    private sealed class Bug006MockHandler(byte[] v1, byte[] v2) : HttpMessageHandler
    {
        public bool SawValidIfRangeHeader { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = request.RequestUri!.AbsolutePath.TrimStart('/');
            var hasRange = request.Headers.Range is not null;
            var ifRangeEtag = request.Headers.IfRange?.EntityTag?.Tag;

            if (key == "cont_206" && hasRange)
            {
                if (ifRangeEtag == "\"v1\"")
                    SawValidIfRangeHeader = true;
                return Task.FromResult(Build206(v1, 100, "\"v1\""));
            }

            if (key == "discont_recover")
            {
                if (hasRange)
                    return Task.FromResult(Build206(v1, 200, "\"v1\"")); // Wrong offset!
                return Task.FromResult(Build200(v1, "\"v1\""));
            }

            if (key == "discont_fail")
            {
                if (hasRange)
                    return Task.FromResult(Build206(v1, 200, "\"v1\"")); // Wrong offset!
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            if (key == "stale_416")
            {
                if (hasRange)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
                return Task.FromResult(Build200(v1, "\"v1\""));
            }

            if (key == "swap_ifrange")
            {
                // RFC-compliant server sees If-Range: "v1" != current "v2" and responds with full 200 OK (v2)
                if (hasRange && ifRangeEtag == "\"v2\"")
                    return Task.FromResult(Build206(v2, 100, "\"v2\""));
                return Task.FromResult(Build200(v2, "\"v2\""));
            }

            if (key == "swap_buggy206")
            {
                // Buggy server ignores If-Range and returns 206 for v2 with ETag "v2"
                if (hasRange)
                    return Task.FromResult(Build206(v2, 100, "\"v2\""));
                return Task.FromResult(Build200(v2, "\"v2\""));
            }

            if (key == "swap_noval")
            {
                // Server without ETag/Last-Modified; if client ever sent Range it would corrupt V1+V2!
                if (hasRange)
                    return Task.FromResult(Build206(v2, 100, null));
                return Task.FromResult(Build200(v2, null));
            }

            return Task.FromResult(Build200(v1, "\"v1\""));
        }

        private static HttpResponseMessage Build200(byte[] data, string? etag)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            if (!string.IsNullOrWhiteSpace(etag))
                resp.Headers.ETag = new EntityTagHeaderValue(etag);
            return resp;
        }

        private static HttpResponseMessage Build206(byte[] data, int fromOffset, string? etag)
        {
            var slice = data[fromOffset..];
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(fromOffset, data.Length - 1, data.Length);
            if (!string.IsNullOrWhiteSpace(etag))
                resp.Headers.ETag = new EntityTagHeaderValue(etag);
            return resp;
        }
    }

    // ==================== BUG-007: OCR receives ONLY edited raster (cropped & redacted) ====================

    [Fact]
    public async Task Bug007_AnnotationRendererAndCaptureOcr_ExcludesCroppedOutAndRedactedPixelsFromOcr()
    {
        // Build synthetic 200x100 BGRA image with 3 sentinel zones:
        // - [0..60):   Bright Red   (R=255,G=0,B=0)   -> outside editor crop (MUST disappear)
        // - [70..120): Bright Green (R=0,G=255,B=0)   -> covered by Solid Redact (MUST be overwritten)
        // - [140..190):Bright Blue  (R=0,G=0,B=255)   -> visible region (MUST survive)
        const int w = 200;
        const int h = 100;
        var bgra = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var off = (y * w + x) * 4;
                byte b = 255, g = 255, r = 255; // white background
                if (x < 60) { r = 255; g = 0; b = 0; }
                else if (x is >= 70 and < 120 && y is >= 20 and < 80) { r = 0; g = 255; b = 0; }
                else if (x is >= 140 and < 190 && y is >= 20 and < 80) { r = 0; g = 0; b = 255; }
                bgra[off] = b;
                bgra[off + 1] = g;
                bgra[off + 2] = r;
                bgra[off + 3] = 255;
            }
        }

        var source = new CaptureImageBuffer
        {
            Width = w,
            Height = h,
            Stride = w * 4,
            BgraPixels = bgra,
            ScreenRegion = new CaptureRegion(0, 0, w, h),
            BackendUsed = "Synthetic"
        };
        var exportReq = new CaptureExportRequest
        {
            Format = CaptureOutputFormat.Png,
            CropRegion = new CaptureRegion(60, 0, 140, 100),
            Annotations =
            [
                new AnnotationItem
                {
                    Tool = AnnotationToolType.Redact,
                    StartX = 68, StartY = 18,
                    EndX = 122, EndY = 82,
                    ColorHex = "#FF000000"
                }
            ]
        };

        var renderer = new AnnotationRenderer(new BeautifulScreenshotService());
        var editedBuffer = renderer.RenderToBuffer(source, exportReq, includeBeautifulPreset: false);
        Assert.NotNull(editedBuffer);
        Assert.Equal(140, editedBuffer!.Width);
        Assert.Equal(100, editedBuffer.Height);

        var inspectorOcr = new PixelInspectingOcrService();
        var captureOcr = new CaptureOcrService(inspectorOcr);
        var ocrRes = await captureOcr.ExtractTextFromBufferAsync(editedBuffer, ["eng"]);

        Assert.True(ocrRes.Success);
        Assert.Equal(140, inspectorOcr.ObservedWidth);
        Assert.Equal(100, inspectorOcr.ObservedHeight);
        Assert.Equal(0, inspectorOcr.RedPixelCount);   // Cropped-out region NEVER reaches OCR
        Assert.Equal(0, inspectorOcr.GreenPixelCount); // Redacted region NEVER reaches OCR
        Assert.True(inspectorOcr.BluePixelCount > 2000, "Visible unredacted pixels must still reach OCR intact");
    }

    // ==================== BUG-008: Unified sensitive capture history & OCR policy ====================

    [Theory]
    [InlineData(true,  true,  true,  true,  false, false, false)] // Redacted via annotation -> excluded from history & OCR
    [InlineData(true,  true,  true,  false, true,  false, false)] // Redacted via carried flag -> excluded from history & OCR
    [InlineData(true,  true,  true,  false, false, true,  true)]  // Non-redacted, history+OCR on -> allowed
    [InlineData(true,  false, true,  true,  true,  true,  true)]  // Exclusion explicitly disabled by user -> allowed
    [InlineData(false, true,  true,  false, false, false, false)] // History disabled -> neither history nor OCR index
    [InlineData(true,  true,  false, false, false, true,  false)] // History on, AutoIndexOcr off -> history yes, OCR no
    public void Bug008_CapturePrivacyPolicy_EnforcesConsistentHistoryAndOcrRules(
        bool recordHistory,
        bool excludeRedacted,
        bool autoIndexOcr,
        bool hasRedactionAnnotation,
        bool explicitSensitiveFlag,
        bool expectedHistoryAllowed,
        bool expectedOcrAllowed)
    {
        var settings = new CaptureSettings
        {
            RecordCapturesInHistory = recordHistory,
            ExcludeRedactedCapturesFromHistory = excludeRedacted,
            AutoIndexCaptureOcr = autoIndexOcr
        };

        IReadOnlyList<AnnotationItem> annotations = hasRedactionAnnotation
            ? [new AnnotationItem { Tool = AnnotationToolType.Blur, StartX = 0, StartY = 0, EndX = 20, EndY = 20 }]
            : [new AnnotationItem { Tool = AnnotationToolType.Arrow, StartX = 0, StartY = 0, EndX = 20, EndY = 20 }];

        var isSensitive = CapturePrivacyPolicy.HasSensitiveRedactions(explicitSensitiveFlag, annotations);
        Assert.Equal(hasRedactionAnnotation || explicitSensitiveFlag, isSensitive);
        Assert.Equal(expectedHistoryAllowed, CapturePrivacyPolicy.ShouldRecordInHistory(settings, isSensitive));
        Assert.Equal(expectedOcrAllowed, CapturePrivacyPolicy.ShouldAutoIndexOcr(settings, isSensitive, isOcrComponentReady: true));
        Assert.False(CapturePrivacyPolicy.ShouldAutoIndexOcr(settings, isSensitive, isOcrComponentReady: false));
    }

    private sealed class PixelInspectingOcrService : ILocalOcrService
    {
        public int ObservedWidth { get; private set; }
        public int ObservedHeight { get; private set; }
        public int RedPixelCount { get; private set; }
        public int GreenPixelCount { get; private set; }
        public int BluePixelCount { get; private set; }

        public Task<OcrResult> ExtractTextAsync(
            OcrRequest request,
            IProgress<(double Percent, string Status)>? progress = null,
            CancellationToken cancellationToken = default)
        {
            using var img = new MagickImage(request.InputFilePath);
            ObservedWidth = (int)img.Width;
            ObservedHeight = (int)img.Height;
            using var pixels = img.GetPixels();
            for (var y = 0; y < ObservedHeight; y++)
            {
                for (var x = 0; x < ObservedWidth; x++)
                {
                    var px = pixels.GetPixel(x, y).ToColor();
                    if (px is null) continue;
                    if (px.R > 220 && px.G < 30 && px.B < 30) RedPixelCount++;
                    else if (px.G > 220 && px.R < 30 && px.B < 30) GreenPixelCount++;
                    else if (px.B > 220 && px.R < 30 && px.G < 30) BluePixelCount++;
                }
            }

            return Task.FromResult(new OcrResult(true, ExtractedText: "VISIBLE_ONLY", WordCount: 1, CharacterCount: 12));
        }
    }

    // ==================== BUG-009: Fail-closed verified tool resolution ====================

    [Fact]
    public async Task Bug009_DependencyResolution_NeverReturnsUnverifiedMarkersAndRequiresVerifiedFfmpegPair()
    {
        var depPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug009"));
        var logger = new DiagnosticsLogger(depPaths);
        var settings = new SettingsService(depPaths);
        await settings.LoadAsync();
        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var deps = new DependencyManager(depPaths, settings, runner, http, logger);

        Directory.CreateDirectory(depPaths.ManagedToolsDirectory);

        // 1. Place inert non-executable marker files WITHOUT .sha256 sidecars
        var tools = new[] { "yt-dlp.exe", "ffmpeg.exe", "ffprobe.exe", "gallery-dl.exe" };
        foreach (var tool in tools)
        {
            var markerPath = Path.Combine(depPaths.ManagedToolsDirectory, tool);
            File.WriteAllText(markerPath, "INERT_NON_EXECUTABLE_MARKER");

            // Install target remains resolvable for reinstall flows, while execution resolution MUST fail closed!
            Assert.Equal(markerPath, deps.ResolveInstallPath(tool), StringComparer.OrdinalIgnoreCase);
            Assert.False(deps.TryResolveVerifiedTool(tool, out var verified), $"Unverified {tool} must never resolve for execution");
            Assert.Equal(string.Empty, verified);
            Assert.Equal(string.Empty, deps.ResolveToolPath(tool));
        }

        // Verify consumers (YtDlpExtractor, LocalMediaConverterService) refuse to launch unverified markers
        var ytExtractor = new UniversalVideoDownloader.Infrastructure.Extractors.YtDlpExtractor(deps, runner, logger);
        await Assert.ThrowsAsync<UniversalVideoDownloader.Infrastructure.Extractors.MediaExtractionException>(() =>
            ytExtractor.ExtractAsync(new Uri("https://example.org/video"), PlatformRegistry.GenericYtDlpPlatform));

        var converter = new LocalMediaConverterService(deps, new HardwareAccelerationDetector(runner, logger), runner, logger);
        var dummyMedia = Path.Combine(_tempDir, "bug009_dummy.mp4");
        File.WriteAllText(dummyMedia, "dummy");
        var convRes = await converter.ConvertAsync(new LocalConversionRequest { InputFilePath = dummyMedia, OutputDirectory = _tempDir });
        Assert.False(convRes.Success);
        Assert.Equal("Error_MissingFfmpeg", convRes.ErrorResourceKey);

        // 2. Tampered manifest (wrong SHA-256) must also fail closed
        var ytMarker = Path.Combine(depPaths.ManagedToolsDirectory, "yt-dlp.exe");
        File.WriteAllText(ytMarker + ".sha256", new string('a', 64));
        Assert.False(deps.TryResolveVerifiedTool("yt-dlp.exe", out _));
        Assert.Equal(string.Empty, deps.ResolveToolPath("yt-dlp.exe"));

        // 3. Valid ffmpeg.exe WITHOUT verified ffprobe.exe MUST NOT resolve either binary in the pair
        var ffMarker = Path.Combine(depPaths.ManagedToolsDirectory, "ffmpeg.exe");
        var fpMarker = Path.Combine(depPaths.ManagedToolsDirectory, "ffprobe.exe");
        File.WriteAllText(ffMarker + ".sha256", DependencyManager.ComputeSha256Hex(ffMarker));
        Assert.False(deps.TryResolveVerifiedTool("ffmpeg.exe", out _));
        Assert.False(deps.TryResolveVerifiedTool("ffprobe.exe", out _));
        Assert.False(deps.TryResolveVerifiedFfmpegPair(out _, out _, out _));

        // 4. Once BOTH ffmpeg.exe and ffprobe.exe have valid manifests (and yt-dlp has a valid manifest), resolution succeeds
        File.WriteAllText(fpMarker + ".sha256", DependencyManager.ComputeSha256Hex(fpMarker));
        File.WriteAllText(ytMarker + ".sha256", DependencyManager.ComputeSha256Hex(ytMarker));
        Assert.True(deps.TryResolveVerifiedTool("yt-dlp.exe", out var ytOk));
        Assert.Equal(ytMarker, ytOk, StringComparer.OrdinalIgnoreCase);
        Assert.True(deps.TryResolveVerifiedFfmpegPair(out var ffOk, out var fpOk, out var dirOk));
        Assert.Equal(ffMarker, ffOk, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(fpMarker, fpOk, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(depPaths.ManagedToolsDirectory, dirOk, StringComparer.OrdinalIgnoreCase);
    }

    // ==================== BUG-010: Transactional dependency installation & crash recovery ====================

    [Fact]
    public async Task Bug010_InstallVerifiedBinary_RollsBackOnLockedManifestOrBinaryAndReconcilesCrash()
    {
        var depPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug010"));
        var toolsDir = depPaths.ManagedToolsDirectory;
        Directory.CreateDirectory(toolsDir);

        var ytPath = Path.Combine(toolsDir, "yt-dlp.exe");
        var ffPath = Path.Combine(toolsDir, "ffmpeg.exe");
        var fpPath = Path.Combine(toolsDir, "ffprobe.exe");

        // Install initial verified v1 set
        var ytV1Tmp = Path.Combine(toolsDir, "yt_v1.tmp");
        var ffV1Tmp = Path.Combine(toolsDir, "ff_v1.tmp");
        var fpV1Tmp = Path.Combine(toolsDir, "fp_v1.tmp");
        File.WriteAllText(ytV1Tmp, "YT_DLP_V1_CONTENT");
        File.WriteAllText(ffV1Tmp, "FFMPEG_V1_CONTENT");
        File.WriteAllText(fpV1Tmp, "FFPROBE_V1_CONTENT");
        var ytV1Hash = DependencyManager.ComputeSha256Hex(ytV1Tmp);
        var ffV1Hash = DependencyManager.ComputeSha256Hex(ffV1Tmp);
        var fpV1Hash = DependencyManager.ComputeSha256Hex(fpV1Tmp);

        DependencyManager.InstallVerifiedBinary(ytV1Tmp, ytPath, ytV1Hash);
        DependencyManager.InstallVerifiedBinarySet([
            (ffV1Tmp, ffPath, ffV1Hash),
            (fpV1Tmp, fpPath, fpV1Hash)
        ]);
        Assert.True(DependencyManager.HasRecordedIntegrity(ytPath));
        Assert.True(DependencyManager.HasRecordedIntegrity(ffPath));
        Assert.True(DependencyManager.HasRecordedIntegrity(fpPath));

        // 1. Lock yt-dlp.exe.sha256 for read (without FileShare.Delete) -> update MUST fail and preserve verified v1
        var ytV2Tmp = Path.Combine(toolsDir, "yt_v2.tmp");
        File.WriteAllText(ytV2Tmp, "YT_DLP_V2_UPDATED_CONTENT");
        var ytV2Hash = DependencyManager.ComputeSha256Hex(ytV2Tmp);
        using (var manifestLock = File.OpenRead(ytPath + ".sha256"))
        {
            Assert.ThrowsAny<Exception>(() => DependencyManager.InstallVerifiedBinary(ytV2Tmp, ytPath, ytV2Hash));
        }

        Assert.True(DependencyManager.HasRecordedIntegrity(ytPath), "Locked manifest failure must preserve v1 integrity");
        Assert.Equal("YT_DLP_V1_CONTENT", File.ReadAllText(ytPath));
        Assert.Equal(ytV1Hash, File.ReadAllText(ytPath + ".sha256").Trim());
        Assert.Empty(Directory.GetDirectories(toolsDir, ".d2u_dep_tx_*"));

        // 2. Lock yt-dlp.exe itself for read -> update MUST fail and preserve verified v1
        using (var binLock = File.OpenRead(ytPath))
        {
            Assert.ThrowsAny<Exception>(() => DependencyManager.InstallVerifiedBinary(ytV2Tmp, ytPath, ytV2Hash));
        }

        Assert.True(DependencyManager.HasRecordedIntegrity(ytPath), "Locked binary failure must preserve v1 integrity");
        Assert.Equal("YT_DLP_V1_CONTENT", File.ReadAllText(ytPath));
        Assert.Equal(ytV1Hash, File.ReadAllText(ytPath + ".sha256").Trim());

        // 3. Pair update [ffmpeg.exe, ffprobe.exe] with ffprobe.exe.sha256 locked -> BOTH stay on verified v1
        var ffV2Tmp = Path.Combine(toolsDir, "ff_v2.tmp");
        var fpV2Tmp = Path.Combine(toolsDir, "fp_v2.tmp");
        File.WriteAllText(ffV2Tmp, "FFMPEG_V2_UPDATED_CONTENT");
        File.WriteAllText(fpV2Tmp, "FFPROBE_V2_UPDATED_CONTENT");
        var ffV2Hash = DependencyManager.ComputeSha256Hex(ffV2Tmp);
        var fpV2Hash = DependencyManager.ComputeSha256Hex(fpV2Tmp);

        using (var fpManifestLock = File.OpenRead(fpPath + ".sha256"))
        {
            Assert.ThrowsAny<Exception>(() => DependencyManager.InstallVerifiedBinarySet([
                (ffV2Tmp, ffPath, ffV2Hash),
                (fpV2Tmp, fpPath, fpV2Hash)
            ]));
        }

        Assert.True(DependencyManager.HasRecordedIntegrity(ffPath));
        Assert.True(DependencyManager.HasRecordedIntegrity(fpPath));
        Assert.Equal("FFMPEG_V1_CONTENT", File.ReadAllText(ffPath));
        Assert.Equal("FFPROBE_V1_CONTENT", File.ReadAllText(fpPath));

        // 4. Simulated mid-swap interruption AFTER placing ffmpeg.exe and BEFORE placing ffprobe.exe -> full rollback to v1
        Assert.Throws<IOException>(() => DependencyManager.InstallVerifiedBinarySetInternal(
            [(ffV2Tmp, ffPath, ffV2Hash), (fpV2Tmp, fpPath, fpV2Hash)],
            phase =>
            {
                if (phase == "after_place_sidecar:ffmpeg.exe")
                    throw new IOException("Simulated power/disk interruption mid-pair-swap.");
            }));

        Assert.True(DependencyManager.HasRecordedIntegrity(ffPath));
        Assert.True(DependencyManager.HasRecordedIntegrity(fpPath));
        Assert.Equal("FFMPEG_V1_CONTENT", File.ReadAllText(ffPath));
        Assert.Equal("FFPROBE_V1_CONTENT", File.ReadAllText(fpPath));

        // 5. Simulated unrecovered crash leaving .d2u_dep_tx_* in committing state with mixed/missing files
        var crashTxDir = Path.Combine(toolsDir, ".d2u_dep_tx_simulatedcrash");
        var crashBackup = Path.Combine(crashTxDir, "backup");
        Directory.CreateDirectory(crashBackup);
        var bakFf = Path.Combine(crashBackup, "00_ffmpeg.exe");
        var bakFfSha = Path.Combine(crashBackup, "00_ffmpeg.exe.sha256");
        var bakFp = Path.Combine(crashBackup, "01_ffprobe.exe");
        var bakFpSha = Path.Combine(crashBackup, "01_ffprobe.exe.sha256");
        File.Copy(ffPath, bakFf);
        File.Copy(ffPath + ".sha256", bakFfSha);
        File.Copy(fpPath, bakFp);
        File.Copy(fpPath + ".sha256", bakFpSha);

        // Corrupt active state: ffmpeg overwritten with v2, ffprobe deleted mid-swap
        File.WriteAllText(ffPath, "FFMPEG_V2_UPDATED_CONTENT");
        File.Delete(fpPath);
        Assert.False(DependencyManager.HasRecordedIntegrity(ffPath));
        Assert.False(DependencyManager.HasRecordedIntegrity(fpPath));

        var journalJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            State = "committing",
            Entries = new[]
            {
                new
                {
                    FileName = "ffmpeg.exe",
                    FinalBinaryPath = ffPath,
                    FinalSidecarPath = ffPath + ".sha256",
                    BackupBinaryPath = bakFf,
                    BackupSidecarPath = bakFfSha,
                    EvictedBinaryPath = string.Empty,
                    EvictedSidecarPath = string.Empty,
                    HadExistingBinary = true,
                    HadExistingSidecar = true,
                    ExpectedNewSha256 = ffV2Hash
                },
                new
                {
                    FileName = "ffprobe.exe",
                    FinalBinaryPath = fpPath,
                    FinalSidecarPath = fpPath + ".sha256",
                    BackupBinaryPath = bakFp,
                    BackupSidecarPath = bakFpSha,
                    EvictedBinaryPath = string.Empty,
                    EvictedSidecarPath = string.Empty,
                    HadExistingBinary = true,
                    HadExistingSidecar = true,
                    ExpectedNewSha256 = fpV2Hash
                }
            }
        });
        File.WriteAllText(Path.Combine(crashTxDir, "tx.json"), journalJson, Encoding.UTF8);

        // Next DependencyManager resolution MUST automatically reconcile and restore complete verified v1!
        var logger = new DiagnosticsLogger(depPaths);
        var settings = new SettingsService(depPaths);
        await settings.LoadAsync();
        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var deps = new DependencyManager(depPaths, settings, runner, http, logger);

        Assert.True(deps.TryResolveVerifiedFfmpegPair(out var recoveredFf, out var recoveredFp, out _));
        Assert.Equal("FFMPEG_V1_CONTENT", File.ReadAllText(recoveredFf));
        Assert.Equal("FFPROBE_V1_CONTENT", File.ReadAllText(recoveredFp));
        Assert.False(Directory.Exists(crashTxDir), "Reconciliation must clean up transaction directory after restoring v1");

        // 6. Happy-path upgrade to v2 completes cleanly with zero leftover tx directories
        DependencyManager.InstallVerifiedBinary(ytV2Tmp, ytPath, ytV2Hash);
        DependencyManager.InstallVerifiedBinarySet([
            (ffV2Tmp, ffPath, ffV2Hash),
            (fpV2Tmp, fpPath, fpV2Hash)
        ]);
        Assert.True(DependencyManager.HasRecordedIntegrity(ytPath));
        Assert.True(DependencyManager.HasRecordedIntegrity(ffPath));
        Assert.True(DependencyManager.HasRecordedIntegrity(fpPath));
        Assert.Equal("YT_DLP_V2_UPDATED_CONTENT", File.ReadAllText(ytPath));
        Assert.Equal("FFMPEG_V2_UPDATED_CONTENT", File.ReadAllText(ffPath));
        Assert.Equal("FFPROBE_V2_UPDATED_CONTENT", File.ReadAllText(fpPath));
        Assert.Empty(Directory.GetDirectories(toolsDir, ".d2u_dep_tx_*"));
    }

    // ==================== BUG-012: Transactional reversible portable update ====================

    [Fact]
    public async Task Bug012_PortableUpdate_RollsBackLockedDllReconcilesCrashAndPreservesUserData()
    {
        var root = Path.Combine(_tempDir, "bug012_portable");
        var dst = Path.Combine(root, "app_active");
        var src = Path.Combine(root, "staged_v2");
        var work1 = Path.Combine(root, "work_locked");
        var work2 = Path.Combine(root, "work_ok");

        Directory.CreateDirectory(Path.Combine(dst, "bin"));
        Directory.CreateDirectory(Path.Combine(dst, "data"));
        Directory.CreateDirectory(Path.Combine(src, "bin"));
        Directory.CreateDirectory(Path.Combine(src, "data"));
        Directory.CreateDirectory(work1);
        Directory.CreateDirectory(work2);

        // Active v1 files + preserved user data
        File.WriteAllText(Path.Combine(dst, "down2u.exe"), "APP_EXE_V1");
        File.WriteAllText(Path.Combine(dst, "a_first.dll"), "FIRST_DLL_V1");
        File.WriteAllText(Path.Combine(dst, "b_locked.dll"), "SECOND_DLL_V1");
        File.WriteAllText(Path.Combine(dst, "bin", "helper.dll"), "HELPER_DLL_V1");
        File.WriteAllText(Path.Combine(dst, "data", "settings.json"), "USER_SETTINGS_KEEP");
        File.WriteAllText(Path.Combine(dst, "portable.marker"), "KEEP_PORTABLE_MARKER");

        // Staged v2 files (including adversarial data/portable.marker that MUST be ignored)
        File.WriteAllText(Path.Combine(src, "down2u.exe"), "APP_EXE_V2_NEW");
        File.WriteAllText(Path.Combine(src, "a_first.dll"), "FIRST_DLL_V2_NEW");
        File.WriteAllText(Path.Combine(src, "b_locked.dll"), "SECOND_DLL_V2_NEW");
        File.WriteAllText(Path.Combine(src, "bin", "helper.dll"), "HELPER_DLL_V2_NEW");
        File.WriteAllText(Path.Combine(src, "new_v2_only.dll"), "NEW_ONLY_V2");
        File.WriteAllText(Path.Combine(src, "data", "settings.json"), "OVERWRITE_ATTEMPT");
        File.WriteAllText(Path.Combine(src, "portable.marker"), "OVERWRITE_MARKER");

        static async Task<int> RunUpdaterScriptAsync(string workDir, string srcDir, string dstDir)
        {
            var scriptPath = Path.Combine(workDir, "apply-portable-update.ps1");
            File.WriteAllText(scriptPath, AppUpdateService.BuildPortableUpdateScript(), Encoding.UTF8);

            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.Environment.Remove("PSModulePath");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("-OldPid");
            psi.ArgumentList.Add("999999");
            psi.ArgumentList.Add("-Src");
            psi.ArgumentList.Add(srcDir);
            psi.ArgumentList.Add("-Dst");
            psi.ArgumentList.Add(dstDir);
            psi.ArgumentList.Add("-Work");
            psi.ArgumentList.Add(workDir);
            psi.ArgumentList.Add("-SkipLaunch");

            using var proc = Process.Start(psi)!;
            await proc.WaitForExitAsync();
            return proc.ExitCode;
        }

        // 1. Lock b_locked.dll (after a_first.dll would be evicted) -> MUST roll back completely to coherent v1!
        int lockedExitCode;
        using (var dllLock = File.OpenRead(Path.Combine(dst, "b_locked.dll")))
        {
            lockedExitCode = await RunUpdaterScriptAsync(work1, src, dst);
        }

        Assert.NotEqual(0, lockedExitCode);
        Assert.Equal("APP_EXE_V1", File.ReadAllText(Path.Combine(dst, "down2u.exe")));
        Assert.Equal("FIRST_DLL_V1", File.ReadAllText(Path.Combine(dst, "a_first.dll")));
        Assert.Equal("SECOND_DLL_V1", File.ReadAllText(Path.Combine(dst, "b_locked.dll")));
        Assert.Equal("HELPER_DLL_V1", File.ReadAllText(Path.Combine(dst, "bin", "helper.dll")));
        Assert.False(File.Exists(Path.Combine(dst, "new_v2_only.dll")), "Rolled-back update must not leave partial v2 files");
        Assert.Equal("USER_SETTINGS_KEEP", File.ReadAllText(Path.Combine(dst, "data", "settings.json")));
        Assert.Equal("KEEP_PORTABLE_MARKER", File.ReadAllText(Path.Combine(dst, "portable.marker")));
        Assert.Empty(Directory.GetDirectories(dst, ".d2u_update_tx_*"));

        // 2. Simulated interrupted crash mid-swap -> ReconcilePendingPortableUpdates restores coherent v1
        var crashTx = Path.Combine(dst, ".d2u_update_tx_simulated");
        var crashBackup = Path.Combine(crashTx, "backup");
        Directory.CreateDirectory(Path.Combine(crashBackup, "bin"));
        File.Copy(Path.Combine(dst, "down2u.exe"), Path.Combine(crashBackup, "down2u.exe"));
        File.Copy(Path.Combine(dst, "a_first.dll"), Path.Combine(crashBackup, "a_first.dll"));
        File.Copy(Path.Combine(dst, "b_locked.dll"), Path.Combine(crashBackup, "b_locked.dll"));
        File.Copy(Path.Combine(dst, "bin", "helper.dll"), Path.Combine(crashBackup, "bin", "helper.dll"));

        // Corrupt active folder to look like a mid-swap crash (mixed v2 + deleted v1 + stray new v2 file)
        File.WriteAllText(Path.Combine(dst, "a_first.dll"), "FIRST_DLL_V2_NEW");
        File.Delete(Path.Combine(dst, "b_locked.dll"));
        File.WriteAllText(Path.Combine(dst, "new_v2_only.dll"), "NEW_ONLY_V2");

        var crashJournal = System.Text.Json.JsonSerializer.Serialize(new
        {
            state = "committing",
            entries = new object[]
            {
                new { rel = "down2u.exe", hadExisting = true, expectedLength = new FileInfo(Path.Combine(src, "down2u.exe")).Length, expectedSha256 = DependencyManager.ComputeSha256Hex(Path.Combine(src, "down2u.exe")) },
                new { rel = "a_first.dll", hadExisting = true, expectedLength = new FileInfo(Path.Combine(src, "a_first.dll")).Length, expectedSha256 = DependencyManager.ComputeSha256Hex(Path.Combine(src, "a_first.dll")) },
                new { rel = "b_locked.dll", hadExisting = true, expectedLength = new FileInfo(Path.Combine(src, "b_locked.dll")).Length, expectedSha256 = DependencyManager.ComputeSha256Hex(Path.Combine(src, "b_locked.dll")) },
                new { rel = @"bin\helper.dll", hadExisting = true, expectedLength = new FileInfo(Path.Combine(src, "bin", "helper.dll")).Length, expectedSha256 = DependencyManager.ComputeSha256Hex(Path.Combine(src, "bin", "helper.dll")) },
                new { rel = "new_v2_only.dll", hadExisting = false, expectedLength = new FileInfo(Path.Combine(src, "new_v2_only.dll")).Length, expectedSha256 = DependencyManager.ComputeSha256Hex(Path.Combine(src, "new_v2_only.dll")) }
            }
        });
        File.WriteAllText(Path.Combine(crashTx, "tx.json"), crashJournal, Encoding.UTF8);

        AppUpdateService.ReconcilePendingPortableUpdates(dst);
        Assert.Equal("APP_EXE_V1", File.ReadAllText(Path.Combine(dst, "down2u.exe")));
        Assert.Equal("FIRST_DLL_V1", File.ReadAllText(Path.Combine(dst, "a_first.dll")));
        Assert.Equal("SECOND_DLL_V1", File.ReadAllText(Path.Combine(dst, "b_locked.dll")));
        Assert.Equal("HELPER_DLL_V1", File.ReadAllText(Path.Combine(dst, "bin", "helper.dll")));
        Assert.False(File.Exists(Path.Combine(dst, "new_v2_only.dll")));
        Assert.Equal("USER_SETTINGS_KEEP", File.ReadAllText(Path.Combine(dst, "data", "settings.json")));
        Assert.Equal("KEEP_PORTABLE_MARKER", File.ReadAllText(Path.Combine(dst, "portable.marker")));
        Assert.False(Directory.Exists(crashTx));

        // 3. Happy-path complete update -> coherent v2, user data preserved, zero tx residue
        var okExitCode = await RunUpdaterScriptAsync(work2, src, dst);
        Assert.Equal(0, okExitCode);
        Assert.Equal("APP_EXE_V2_NEW", File.ReadAllText(Path.Combine(dst, "down2u.exe")));
        Assert.Equal("FIRST_DLL_V2_NEW", File.ReadAllText(Path.Combine(dst, "a_first.dll")));
        Assert.Equal("SECOND_DLL_V2_NEW", File.ReadAllText(Path.Combine(dst, "b_locked.dll")));
        Assert.Equal("HELPER_DLL_V2_NEW", File.ReadAllText(Path.Combine(dst, "bin", "helper.dll")));
        Assert.Equal("NEW_ONLY_V2", File.ReadAllText(Path.Combine(dst, "new_v2_only.dll")));
        Assert.Equal("USER_SETTINGS_KEEP", File.ReadAllText(Path.Combine(dst, "data", "settings.json")));
        Assert.Equal("KEEP_PORTABLE_MARKER", File.ReadAllText(Path.Combine(dst, "portable.marker")));
        Assert.Empty(Directory.GetDirectories(dst, ".d2u_update_tx_*"));

        // 4. Zip-slip & missing executable protection in ExtractAndValidatePortableArchive
        var evilZip = Path.Combine(root, "evil.zip");
        using (var z = System.IO.Compression.ZipFile.Open(evilZip, System.IO.Compression.ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("../escaped.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("escape");
        }
        Assert.Throws<InvalidOperationException>(() =>
            AppUpdateService.ExtractAndValidatePortableArchive(evilZip, Path.Combine(root, "extract_evil")));
    }

    // ==================== BUG-013: Screen recorder exit, stream probe & partial-recovery differentiation ====================

    [RequiresFfmpegFact]
    [Trait("Category", "MediaTools")]
    public async Task Bug013_ScreenRecorder_DifferentiatesFullSuccessPartialRecoveryAndUnreadableFailure()
    {
        var recPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug013"));
        var (_, ffprobePath) = VerifiedMediaToolsHelper.ProvisionVerifiedPairInto(recPaths);
        var logger = new DiagnosticsLogger(recPaths);
        var settings = new SettingsService(recPaths);
        await settings.LoadAsync();

        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var deps = new DependencyManager(recPaths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var fakeCapture = new SyntheticScreenCaptureStub();
        var wasapi = new WasapiAudioCaptureService(logger);

        static byte[] BuildSyntheticPcmStereo48k(double seconds)
        {
            const int sampleRate = 48000;
            const int channels = 2;
            var totalSamples = (int)(sampleRate * seconds);
            var bytes = new byte[totalSamples * channels * 2];
            for (var i = 0; i < totalSamples; i++)
            {
                var sample = (short)(Math.Sin(2 * Math.PI * 440.0 * i / sampleRate) * 12000);
                var off = i * 4;
                bytes[off] = (byte)(sample & 0xFF);
                bytes[off + 1] = (byte)((sample >> 8) & 0xFF);
                bytes[off + 2] = bytes[off];
                bytes[off + 3] = bytes[off + 1];
            }
            return bytes;
        }

        async Task<ScreenRecordingResult> RunScenarioAsync(
            string scenarioName,
            bool enableSystemAudio,
            Action<string>? pcmWriter = null,
            Func<string, IReadOnlyList<string>, Task<ProcessExecutionResult>>? muxOverride = null,
            int? simulatedEncoderExit = null,
            Action<string>? postEncodeMutator = null)
        {
            var outDir = Path.Combine(_tempDir, "bug013_" + scenarioName);
            Directory.CreateDirectory(outDir);
            using var recorder = new ScreenRecorderService(deps, hw, fakeCapture, wasapi, runner, logger);
            var frames = 0;
            var enoughFrames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            recorder.SyntheticFrameProvider = (_, buf, _) =>
            {
                var n = Interlocked.Increment(ref frames);
                buf.AsSpan().Fill((byte)((n * 19) & 0xFF));
                if (n >= 12)
                    enoughFrames.TrySetResult();
                return true;
            };
            recorder.SyntheticAudioPcmWriter = pcmWriter;
            recorder.AudioMuxRunnerOverride = muxOverride;
            recorder.SimulatedEncoderExitCodeOverride = simulatedEncoderExit;
            recorder.PostEncodeTempVideoMutator = postEncodeMutator;

            var started = await recorder.StartAsync(new ScreenRecordingRequest
            {
                Mode = CaptureMode.Region,
                Region = new CaptureRegion(0, 0, 160, 120),
                OutputDirectory = outDir,
                FileNameTemplate = scenarioName,
                Format = RecordingOutputFormat.Mp4,
                Fps = 24,
                SystemAudioEnabled = enableSystemAudio,
                MicrophoneEnabled = false,
                HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
                DuplicatePolicy = DuplicateFilePolicy.AutoRename
            });
            if (!started)
            {
                var pairOk = deps.TryResolveVerifiedFfmpegPair(out var diagFf, out var diagFp, out var diagDir);
                var files = Directory.Exists(recPaths.ManagedToolsDirectory)
                    ? string.Join(", ", Directory.GetFiles(recPaths.ManagedToolsDirectory).Select(Path.GetFileName))
                    : "<missing dir>";
                Assert.Fail(
                    $"Failed to start scenario {scenarioName}: {recorder.LastStartErrorResourceKey} | " +
                    $"TryResolveVerifiedFfmpegPair={pairOk} (dir='{diagDir}', ff='{diagFf}', fp='{diagFp}') | " +
                    $"ManagedToolsDir='{recPaths.ManagedToolsDirectory}' files=[{files}]");
            }
            await enoughFrames.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result = await recorder.StopAsync();
            Assert.Empty(Directory.GetFiles(outDir, ".d2u_rec_*"));
            return result;
        }

        // 1. Intentional video-only -> full Success == true, NOT partial
        var videoOnly = await RunScenarioAsync("video_only", enableSystemAudio: false);
        Assert.True(videoOnly.Success, videoOnly.TechnicalDetails);
        Assert.False(videoOnly.IsPartialRecovery);
        Assert.False(videoOnly.MissingRequestedAudio);
        Assert.False(videoOnly.EncoderExitedAbnormally);
        Assert.True(!string.IsNullOrWhiteSpace(videoOnly.OutputFilePath) && File.Exists(videoOnly.OutputFilePath));
        Assert.True(videoOnly.DurationSeconds > 0);

        // 2. Requested audio with real PCM + real FFmpeg AAC mux -> full Success == true with BOTH streams
        var validPcm = BuildSyntheticPcmStereo48k(1.0);
        var withAudio = await RunScenarioAsync(
            "with_audio_ok",
            enableSystemAudio: true,
            pcmWriter: path => File.WriteAllBytes(path, validPcm));
        Assert.True(withAudio.Success, withAudio.TechnicalDetails);
        Assert.False(withAudio.IsPartialRecovery);
        Assert.False(withAudio.MissingRequestedAudio);
        Assert.True(!string.IsNullOrWhiteSpace(withAudio.OutputFilePath) && File.Exists(withAudio.OutputFilePath));
        var probeWithAudio = await runner.RunBufferedAsync(ffprobePath, ["-v", "error", "-show_entries", "stream=codec_type", "-of", "default=noprint_wrappers=1", withAudio.OutputFilePath!]);
        Assert.Contains("codec_type=video", probeWithAudio.StandardOutput);
        Assert.Contains("codec_type=audio", probeWithAudio.StandardOutput);

        // 3. Requested audio with empty (0-byte) PCM -> video preserved, differentiated as partial recovery!
        var emptyPcm = await RunScenarioAsync(
            "empty_pcm",
            enableSystemAudio: true,
            pcmWriter: path => File.WriteAllBytes(path, []));
        Assert.False(emptyPcm.Success, "Missing requested audio must never be reported as full clean success");
        Assert.True(emptyPcm.IsPartialRecovery);
        Assert.True(emptyPcm.MissingRequestedAudio);
        Assert.Equal("Capture_RecPartialMissingAudioNotice", emptyPcm.WarningResourceKey);
        Assert.True(!string.IsNullOrWhiteSpace(emptyPcm.OutputFilePath) && File.Exists(emptyPcm.OutputFilePath));

        // 4. Requested audio with mux failure (exit code 1) -> video preserved, differentiated as partial recovery!
        var muxFailed = await RunScenarioAsync(
            "mux_failed",
            enableSystemAudio: true,
            pcmWriter: path => File.WriteAllBytes(path, validPcm),
            muxOverride: (_, _) => Task.FromResult(new ProcessExecutionResult(1, string.Empty, "Simulated mux error")));
        Assert.False(muxFailed.Success, "Failed audio mux must never be reported as full clean success");
        Assert.True(muxFailed.IsPartialRecovery);
        Assert.True(muxFailed.MissingRequestedAudio);
        Assert.Equal("Capture_RecPartialMissingAudioNotice", muxFailed.WarningResourceKey);
        Assert.True(!string.IsNullOrWhiteSpace(muxFailed.OutputFilePath) && File.Exists(muxFailed.OutputFilePath));

        // 5. Encoder abnormal non-zero exit with readable partial video -> preserved & flagged partial!
        var encoderAborted = await RunScenarioAsync(
            "encoder_aborted_readable",
            enableSystemAudio: false,
            simulatedEncoderExit: 1);
        Assert.False(encoderAborted.Success, "Abnormal encoder exit must never be reported as full clean success");
        Assert.True(encoderAborted.IsPartialRecovery);
        Assert.True(encoderAborted.EncoderExitedAbnormally);
        Assert.False(encoderAborted.MissingRequestedAudio);
        Assert.Equal("Capture_RecPartialEncoderInterruptedNotice", encoderAborted.WarningResourceKey);
        Assert.True(!string.IsNullOrWhiteSpace(encoderAborted.OutputFilePath) && File.Exists(encoderAborted.OutputFilePath));

        // 6. Corrupt / unreadable video after stop -> FFprobe rejects, NO corrupt file promoted!
        var corruptDir = Path.Combine(_tempDir, "bug013_corrupt_unreadable");
        var corruptResult = await RunScenarioAsync(
            "corrupt_unreadable",
            enableSystemAudio: false,
            simulatedEncoderExit: 1,
            postEncodeMutator: path => File.WriteAllBytes(path, Encoding.ASCII.GetBytes("NOT_A_VALID_MP4_STREAM")));
        Assert.False(corruptResult.Success);
        Assert.False(corruptResult.IsPartialRecovery);
        Assert.Null(corruptResult.OutputFilePath);
        Assert.Empty(Directory.GetFiles(corruptDir));
    }

    // ==================== BUG-011: Strict target-size compression feasibility & ceiling enforcement ====================

    [Fact]
    public void Bug011_TargetSizePresets_EnforceCapsAndRejectInfeasibleDurationsWithAndWithoutAudio()
    {
        // 1. Exact feasibility matrix for all 3 presets (with and without audio, below & above duration limits)
        var discordReq = new LocalConversionRequest { Preset = LocalConversionPreset.CompressDiscord10Mb };
        var whatsappReq = new LocalConversionRequest { Preset = LocalConversionPreset.CompressWhatsApp25Mb };
        var custom1MbReq = new LocalConversionRequest { Preset = LocalConversionPreset.CompressCustomTargetMb, CustomTargetSizeMb = 1.0 };

        Assert.True(LocalMediaConverterService.EvaluateTargetSizePlan(discordReq, 600, hasAudio: true).IsFeasible);
        Assert.False(LocalMediaConverterService.EvaluateTargetSizePlan(discordReq, 2000, hasAudio: true).IsFeasible);
        Assert.True(LocalMediaConverterService.EvaluateTargetSizePlan(discordReq, 2000, hasAudio: false).IsFeasible);
        Assert.False(LocalMediaConverterService.EvaluateTargetSizePlan(discordReq, 3500, hasAudio: false).IsFeasible);

        Assert.True(LocalMediaConverterService.EvaluateTargetSizePlan(whatsappReq, 1200, hasAudio: true).IsFeasible);
        Assert.False(LocalMediaConverterService.EvaluateTargetSizePlan(whatsappReq, 4800, hasAudio: true).IsFeasible);
        Assert.True(LocalMediaConverterService.EvaluateTargetSizePlan(whatsappReq, 4800, hasAudio: false).IsFeasible);
        Assert.False(LocalMediaConverterService.EvaluateTargetSizePlan(whatsappReq, 8500, hasAudio: false).IsFeasible);

        Assert.True(LocalMediaConverterService.EvaluateTargetSizePlan(custom1MbReq, 60, hasAudio: true).IsFeasible);
        Assert.False(LocalMediaConverterService.EvaluateTargetSizePlan(custom1MbReq, 240, hasAudio: true).IsFeasible);
        Assert.True(LocalMediaConverterService.EvaluateTargetSizePlan(custom1MbReq, 240, hasAudio: false).IsFeasible);
        Assert.False(LocalMediaConverterService.EvaluateTargetSizePlan(custom1MbReq, 400, hasAudio: false).IsFeasible);
    }

    [RequiresFfmpegFact]
    [Trait("Category", "MediaTools")]
    public async Task Bug011_TargetSizePresets_RealFfmpegEnforcesCapsAndRejectsInfeasibleClips()
    {
        // End-to-end validation with real verified FFmpeg + FFprobe
        var convPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug011"));
        var (ffmpegPath, _) = VerifiedMediaToolsHelper.ProvisionVerifiedPairInto(convPaths);
        var logger = new DiagnosticsLogger(convPaths);
        var settings = new SettingsService(convPaths);
        await settings.LoadAsync();

        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var deps = new DependencyManager(convPaths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var converter = new LocalMediaConverterService(deps, hw, runner, logger);

        var workDir = Path.Combine(_tempDir, "bug011_media");
        Directory.CreateDirectory(workDir);

        // Generate fast synthetic clips:
        // - clip30Audio.mp4 (30s with audio) -> below limit for Discord/WhatsApp/Custom 1 MiB
        // - clip240Audio.mp4 (240s with audio) -> above limit for Custom 1 MiB (audit Media.cs reproducer)
        // - clip240NoAudio.mp4 (240s video-only) -> below limit for Custom 1 MiB without audio
        // - clip400NoAudio.mp4 (400s video-only) -> above limit for Custom 1 MiB without audio
        // - clip2000Audio.mp4 (2000s with audio via lossless stream_loop) -> above limit for Discord 10 MB
        // - clip4800Audio.mp4 (4800s with audio via lossless stream_loop) -> above limit for WhatsApp 25 MB
        var clip30Audio = Path.Combine(workDir, "clip30_audio.mp4");
        var clip200Base = Path.Combine(workDir, "clip200_base.mp4");
        var clip240Audio = Path.Combine(workDir, "clip240_audio.mp4");
        var clip240NoAudio = Path.Combine(workDir, "clip240_noaudio.mp4");
        var clip400NoAudio = Path.Combine(workDir, "clip400_noaudio.mp4");
        var clip2000Audio = Path.Combine(workDir, "clip2000_audio.mp4");
        var clip4800Audio = Path.Combine(workDir, "clip4800_audio.mp4");

        async Task RunFfAsync(params string[] args)
        {
            var res = await runner.RunBufferedAsync(ffmpegPath, args, timeout: TimeSpan.FromMinutes(2));
            Assert.Equal(0, res.ExitCode);
        }

        await RunFfAsync("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=160x120:r=2:d=30", "-f", "lavfi", "-i", "sine=f=440:r=16000:d=30", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-b:a", "48k", clip30Audio);
        await RunFfAsync("-y", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=blue:s=160x120:r=2:d=200", "-f", "lavfi", "-i", "sine=f=440:r=16000:d=200", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-b:a", "32k", clip200Base);
        await RunFfAsync("-y", "-loglevel", "error", "-stream_loop", "7", "-i", clip30Audio, "-c", "copy", clip240Audio);
        await RunFfAsync("-y", "-loglevel", "error", "-i", clip240Audio, "-c:v", "copy", "-an", clip240NoAudio);
        await RunFfAsync("-y", "-loglevel", "error", "-stream_loop", "1", "-i", clip200Base, "-c:v", "copy", "-an", clip400NoAudio);
        await RunFfAsync("-y", "-loglevel", "error", "-stream_loop", "9", "-i", clip200Base, "-c", "copy", clip2000Audio);
        await RunFfAsync("-y", "-loglevel", "error", "-stream_loop", "23", "-i", clip200Base, "-c", "copy", clip4800Audio);

        var outDir = Path.Combine(workDir, "out");
        Directory.CreateDirectory(outDir);

        // Below limit WITH audio: all 3 presets succeed, stay <= ceiling, and remain valid/playable
        foreach (var (preset, customMb, ceiling) in new[]
        {
            (LocalConversionPreset.CompressDiscord10Mb, 10.0, 10_000_000L),
            (LocalConversionPreset.CompressWhatsApp25Mb, 25.0, 25_000_000L),
            (LocalConversionPreset.CompressCustomTargetMb, 1.0, 1_048_576L)
        })
        {
            var res = await converter.ConvertAsync(new LocalConversionRequest
            {
                Preset = preset,
                CustomTargetSizeMb = customMb,
                InputFilePath = clip30Audio,
                OutputDirectory = outDir,
                HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
                ConversionPreset = "fast",
                DuplicatePolicy = DuplicateFilePolicy.AutoRename
            });
            Assert.True(res.Success, $"{preset} should succeed for 30s audio clip: {res.TechnicalDetails}");
            Assert.True(!string.IsNullOrWhiteSpace(res.OutputFilePath) && File.Exists(res.OutputFilePath));
            Assert.True(res.OutputSizeBytes > 0 && res.OutputSizeBytes <= ceiling,
                $"{preset} exceeded ceiling: {res.OutputSizeBytes} > {ceiling}");

            var probe = await converter.ProbeAsync(res.OutputFilePath!);
            Assert.NotNull(probe);
            Assert.True(probe!.IsValid && probe.HasVideo && probe.HasAudio);
            Assert.InRange(probe.DurationSeconds, 28.0, 32.0);
        }

        // Below limit WITHOUT audio: 240s video-only fits inside 1 MiB cleanly
        var noAudioOk = await converter.ConvertAsync(new LocalConversionRequest
        {
            Preset = LocalConversionPreset.CompressCustomTargetMb,
            CustomTargetSizeMb = 1.0,
            InputFilePath = clip240NoAudio,
            OutputDirectory = outDir,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
            ConversionPreset = "fast",
            DuplicatePolicy = DuplicateFilePolicy.AutoRename
        });
        Assert.True(noAudioOk.Success, $"240s video-only should fit 1 MiB: {noAudioOk.TechnicalDetails}");
        Assert.True(noAudioOk.OutputSizeBytes > 0 && noAudioOk.OutputSizeBytes <= 1_048_576L,
            $"240s video-only exceeded 1 MiB: {noAudioOk.OutputSizeBytes}");
        var noAudioProbe = await converter.ProbeAsync(noAudioOk.OutputFilePath!);
        Assert.NotNull(noAudioProbe);
        Assert.True(noAudioProbe!.IsValid && noAudioProbe.HasVideo && !noAudioProbe.HasAudio);
        Assert.InRange(noAudioProbe.DurationSeconds, 235.0, 245.0);

        // Above limit (audit reproducers WITH audio + WITHOUT audio): MUST fail cleanly with Error_TargetSizeExceeded and publish NO oversized file
        var failOutDir = Path.Combine(workDir, "fail_out");
        Directory.CreateDirectory(failOutDir);
        foreach (var (preset, customMb, inputFile) in new[]
        {
            (LocalConversionPreset.CompressDiscord10Mb, 10.0, clip2000Audio),
            (LocalConversionPreset.CompressWhatsApp25Mb, 25.0, clip4800Audio),
            (LocalConversionPreset.CompressCustomTargetMb, 1.0, clip240Audio),
            (LocalConversionPreset.CompressCustomTargetMb, 1.0, clip400NoAudio)
        })
        {
            var res = await converter.ConvertAsync(new LocalConversionRequest
            {
                Preset = preset,
                CustomTargetSizeMb = customMb,
                InputFilePath = inputFile,
                OutputDirectory = failOutDir,
                HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
                ConversionPreset = "fast"
            });
            Assert.False(res.Success, $"{preset} on {Path.GetFileName(inputFile)} must NOT report success when infeasible");
            Assert.Equal("Error_TargetSizeExceeded", res.ErrorResourceKey);
            Assert.Null(res.OutputFilePath);
            Assert.False(string.IsNullOrWhiteSpace(res.TechnicalDetails));
        }

        Assert.Empty(Directory.GetFiles(failOutDir));
    }

    // ==================== BUG-014: Origin-bound revocable companion pairing & session authentication ====================

    [Fact]
    public async Task Bug014_CompanionBridge_RequiresOriginBoundPairingRejectsUnpairedRevokedAndWebOrigins()
    {
        var bridgePaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug014"));
        var logger = new DiagnosticsLogger(bridgePaths);
        var settings = new SettingsService(bridgePaths);
        await settings.LoadAsync();
        var factory = new SqliteConnectionFactory(bridgePaths);
        var historyRepo = new SqliteHistoryRepository(factory);
        await historyRepo.InitializeAsync();
        await historyRepo.AddAsync(new HistoryEntry
        {
            Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            MediaId = "dQw4w9WgXcQ",
            Title = "Synthetic Companion Video",
            PlatformId = "youtube",
            PlatformName = "YouTube",
            FilePath = Path.Combine(_tempDir, "nonexistent.mp4"),
            Format = "MP4",
            Resolution = "1080p"
        });

        using var http = new HttpClient();
        var updater = new AppUpdateService(bridgePaths, http, logger, currentVersionOverride: "2.5.0");
        var fakeAnalysis = new Bug014FakeAnalysisService();
        var fakeDm = new Bug014FakeDownloadManager();

        const int testPort = 47391;
        var baseUrl = $"http://127.0.0.1:{testPort}";
        const string authorizedOrigin = "chrome-extension://authorizedext001";
        const string otherExtOrigin = "chrome-extension://maliciousext999";
        const string webOrigin = "https://evil.example";

        string pairedSessionId;
        string pairedToken;
        string issuedPairingCode;

        using (var bridge = new CompanionBridgeServer(fakeAnalysis, fakeDm, historyRepo, settings, updater, logger, bridgePaths))
        {
            Assert.True(bridge.Start(testPort));
            using var client = new HttpClient();

            static HttpRequestMessage BuildReq(HttpMethod method, string url, string? origin, string? token = null, string? jsonBody = null)
            {
                var req = new HttpRequestMessage(method, url);
                if (origin is not null) req.Headers.Add("Origin", origin);
                req.Headers.Add("X-Down2u-Client", "extension");
                if (token is not null) req.Headers.Add(CompanionBridgeServer.TokenHeaderName, token);
                if (jsonBody is not null) req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                return req;
            }

            // 1. /api/ping reports authRequired=true, paired=false for unpaired extension and leaks no queue/history
            using (var resp = await client.SendAsync(BuildReq(HttpMethod.Get, $"{baseUrl}/api/ping", authorizedOrigin)))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var json = await resp.Content.ReadAsStringAsync();
                Assert.Contains("\"authRequired\":true", json);
                Assert.Contains("\"paired\":false", json);
                Assert.DoesNotContain("job-bug014", json);
            }

            // 2. Unpaired extension MUST be rejected (401) on queue, history, analyze, open-analyze, job actions, and download
            var protectedEndpoints = new (HttpMethod Method, string Path, string? Body)[]
            {
                (HttpMethod.Get, "/api/queue", null),
                (HttpMethod.Post, "/api/history/check", """{"url":"https://www.youtube.com/watch?v=dQw4w9WgXcQ"}"""),
                (HttpMethod.Post, "/api/analyze", """{"url":"https://www.youtube.com/watch?v=dQw4w9WgXcQ"}"""),
                (HttpMethod.Post, "/api/open-analyze", """{"url":"https://www.youtube.com/watch?v=dQw4w9WgXcQ"}"""),
                (HttpMethod.Post, "/api/job/pause", """{"jobId":"job-bug014"}"""),
                (HttpMethod.Post, "/api/download", """{"url":"https://www.youtube.com/watch?v=dQw4w9WgXcQ","mode":"QuickMp4"}""")
            };

            foreach (var (method, path, body) in protectedEndpoints)
            {
                using var resp = await client.SendAsync(BuildReq(method, baseUrl + path, authorizedOrigin, token: null, jsonBody: body));
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }
            Assert.Equal(0, fakeDm.EnqueuedCount);
            Assert.Equal(0, fakeDm.PausedCount);

            // 3. Brute-force protection: 5 bad pairing codes invalidate active code so even the real code fails
            var bruteCode = bridge.CreatePairingCode(TimeSpan.FromMinutes(2));
            for (var attempt = 0; attempt < 5; attempt++)
            {
                using var badResp = await client.SendAsync(BuildReq(
                    HttpMethod.Post, $"{baseUrl}/api/pair", authorizedOrigin,
                    jsonBody: """{"pairingCode":"WRONG-CODE-0000"}"""));
                Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
            }
            using (var lockedOutResp = await client.SendAsync(BuildReq(
                HttpMethod.Post, $"{baseUrl}/api/pair", authorizedOrigin,
                jsonBody: $$"""{"pairingCode":"{{bruteCode}}"}""")))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, lockedOutResp.StatusCode);
            }

            // 4. Legitimate single-use local pairing succeeds, binds session to authorizedOrigin, and cannot be reused
            issuedPairingCode = bridge.CreatePairingCode(TimeSpan.FromMinutes(2));
            using (var pairResp = await client.SendAsync(BuildReq(
                HttpMethod.Post, $"{baseUrl}/api/pair", authorizedOrigin,
                jsonBody: $$"""{"pairingCode":"{{issuedPairingCode}}","clientName":"Synthetic Chromium"}""")))
            {
                Assert.Equal(HttpStatusCode.OK, pairResp.StatusCode);
                var body = await pairResp.Content.ReadAsStringAsync();
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                pairedSessionId = doc.RootElement.GetProperty("sessionId").GetString()!;
                pairedToken = doc.RootElement.GetProperty("token").GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(pairedSessionId));
                Assert.True(pairedToken.Length >= 32);
            }

            // Reusing the consumed pairing code from another extension MUST fail
            using (var replayPair = await client.SendAsync(BuildReq(
                HttpMethod.Post, $"{baseUrl}/api/pair", otherExtOrigin,
                jsonBody: $$"""{"pairingCode":"{{issuedPairingCode}}"}""")))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, replayPair.StatusCode);
            }

            // 5. Authorized paired client succeeds on ping (paired=true), queue, history, analyze, pause, and download
            using (var resp = await client.SendAsync(BuildReq(HttpMethod.Get, $"{baseUrl}/api/ping", authorizedOrigin, pairedToken)))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Contains("\"paired\":true", await resp.Content.ReadAsStringAsync());
            }
            using (var resp = await client.SendAsync(BuildReq(HttpMethod.Get, $"{baseUrl}/api/queue", authorizedOrigin, pairedToken)))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Contains("job-bug014", await resp.Content.ReadAsStringAsync());
            }
            using (var resp = await client.SendAsync(BuildReq(HttpMethod.Post, $"{baseUrl}/api/history/check", authorizedOrigin, pairedToken, """{"url":"https://www.youtube.com/watch?v=dQw4w9WgXcQ"}""")))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Contains("\"downloaded\":true", await resp.Content.ReadAsStringAsync());
            }
            using (var resp = await client.SendAsync(BuildReq(HttpMethod.Post, $"{baseUrl}/api/job/pause", authorizedOrigin, pairedToken, """{"jobId":"job-bug014"}""")))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal(1, fakeDm.PausedCount);
            }
            using (var resp = await client.SendAsync(BuildReq(HttpMethod.Post, $"{baseUrl}/api/download", authorizedOrigin, pairedToken, """{"url":"https://www.youtube.com/watch?v=dQw4w9WgXcQ","mode":"QuickMp4"}""")))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal(1, fakeDm.EnqueuedCount);
            }

            // 6. Another extension Origin trying to replay the valid token MUST be rejected (401 — origin-bound!)
            using (var resp = await client.SendAsync(BuildReq(HttpMethod.Get, $"{baseUrl}/api/queue", otherExtOrigin, pairedToken)))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            // 7. Web origin MUST remain rejected (403) even when presenting a valid paired token!
            using (var resp = await client.SendAsync(BuildReq(HttpMethod.Get, $"{baseUrl}/api/queue", webOrigin, pairedToken)))
            {
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            }
            using (var resp = await client.SendAsync(BuildReq(HttpMethod.Post, $"{baseUrl}/api/download", webOrigin, pairedToken, """{"url":"https://www.youtube.com/watch?v=dQw4w9WgXcQ"}""")))
            {
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            }

            // 8. Secret hygiene: NEVER store plaintext token or pairing code in session file or diagnostic logs
            var sessionsFile = Path.Combine(bridgePaths.DataDirectory, "companion-sessions.json");
            Assert.True(File.Exists(sessionsFile));
            var persistedText = File.ReadAllText(sessionsFile);
            Assert.DoesNotContain(pairedToken, persistedText, StringComparison.Ordinal);
            Assert.DoesNotContain(issuedPairingCode, persistedText, StringComparison.Ordinal);
            foreach (var logFile in Directory.GetFiles(bridgePaths.LogsDirectory, "*", SearchOption.AllDirectories))
            {
                var logText = File.ReadAllText(logFile);
                Assert.DoesNotContain(pairedToken, logText, StringComparison.Ordinal);
                Assert.DoesNotContain(issuedPairingCode, logText, StringComparison.Ordinal);
            }
        }

        // 9. Session survives server restart via salted hash persistence AND stops working immediately once revoked!
        using (var restarted = new CompanionBridgeServer(fakeAnalysis, fakeDm, historyRepo, settings, updater, logger, bridgePaths))
        {
            Assert.Equal(1, restarted.ActiveSessionCount);
            Assert.True(restarted.Start(testPort));
            using var client = new HttpClient();

            using (var okAfterRestart = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/queue"))
            {
                okAfterRestart.Headers.Add("Origin", authorizedOrigin);
                okAfterRestart.Headers.Add("X-Down2u-Client", "extension");
                okAfterRestart.Headers.Add(CompanionBridgeServer.TokenHeaderName, pairedToken);
                using var resp = await client.SendAsync(okAfterRestart);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }

            // Revoke session -> immediate 401 on queue, history, and mutations
            Assert.True(restarted.RevokeSession(pairedSessionId));
            Assert.Equal(0, restarted.ActiveSessionCount);

            using (var revokedQueue = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/queue"))
            {
                revokedQueue.Headers.Add("Origin", authorizedOrigin);
                revokedQueue.Headers.Add("X-Down2u-Client", "extension");
                revokedQueue.Headers.Add(CompanionBridgeServer.TokenHeaderName, pairedToken);
                using var resp = await client.SendAsync(revokedQueue);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            using (var revokedDownload = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/download"))
            {
                revokedDownload.Headers.Add("Origin", authorizedOrigin);
                revokedDownload.Headers.Add("X-Down2u-Client", "extension");
                revokedDownload.Headers.Add(CompanionBridgeServer.TokenHeaderName, pairedToken);
                revokedDownload.Content = new StringContent("""{"url":"https://www.youtube.com/watch?v=dQw4w9WgXcQ","mode":"QuickMp4"}""", Encoding.UTF8, "application/json");
                using var resp = await client.SendAsync(revokedDownload);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }
        }
    }

    private sealed class Bug014FakeAnalysisService : IMediaAnalysisService
    {
        public Task<MediaAnalysisResult> AnalyzeAsync(string rawUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MediaAnalysisResult
            {
                SourceUrl = rawUrl,
                Title = "Synthetic Companion Video",
                Author = "Synthetic",
                Platform = PlatformRegistry.GenericYtDlpPlatform,
                Items =
                [
                    new MediaItemInfo
                    {
                        Id = "dQw4w9WgXcQ",
                        SourceUrl = rawUrl,
                        Title = "Synthetic Companion Video",
                        PlatformId = "youtube",
                        PlatformName = "YouTube",
                        MediaKind = MediaKind.Video
                    }
                ]
            });
    }

    private sealed class Bug014FakeDownloadManager : IDownloadManager
    {
        public int EnqueuedCount { get; private set; }
        public int PausedCount { get; private set; }
        public event EventHandler<DownloadJob>? JobAdded { add { } remove { } }
        public event EventHandler<DownloadJob>? JobUpdated { add { } remove { } }
        public event EventHandler<DownloadJob>? JobRemoved { add { } remove { } }
        public event EventHandler<DownloadJob>? JobCompleted { add { } remove { } }
        public event EventHandler<DownloadJob>? JobFailed { add { } remove { } }
        public IReadOnlyList<DownloadJob> GetSnapshot() =>
            [new DownloadJob { Id = "job-bug014", Title = "Active Synthetic Job", FileName = "active.mp4", Status = DownloadStatus.Downloading, ProgressPercent = 42 }];
        public Task InitializeAndRestoreQueueAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DownloadJob> EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default)
        {
            EnqueuedCount++;
            return Task.FromResult(new DownloadJob { Id = "job-new-" + EnqueuedCount, Title = request.Title, FormatLabel = request.FormatLabel, QualityLabel = request.QualityLabel });
        }
        public Task<IReadOnlyList<DownloadJob>> EnqueueBatchAsync(IEnumerable<DownloadRequest> requests, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DownloadJob>>([]);
        public Task PauseAsync(string jobId) { PausedCount++; return Task.CompletedTask; }
        public Task ResumeAsync(string jobId) => Task.CompletedTask;
        public Task CancelAsync(string jobId) => Task.CompletedTask;
        public Task RetryAsync(string jobId) => Task.CompletedTask;
        public Task RetryAllFailedAsync() => Task.CompletedTask;
        public Task MoveToTopAsync(string jobId) => Task.CompletedTask;
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync() => Task.CompletedTask;
        public Task RemoveAsync(string jobId) => Task.CompletedTask;
        public Task ClearCompletedAsync() => Task.CompletedTask;
        public void ApplySettings(AppSettings settings) { }
        public Task ShutdownAsync() => Task.CompletedTask;
    }

    private sealed class SyntheticScreenCaptureStub : IScreenCaptureService
    {
        public IReadOnlyList<MonitorInfo> GetMonitors() =>
            [new MonitorInfo
            {
                DeviceName = "SYNTH-1",
                FriendlyName = "Synthetic",
                PhysicalBounds = new CaptureRegion(0, 0, 1920, 1080),
                WorkArea = new CaptureRegion(0, 0, 1920, 1040),
                DpiX = 96.0,
                DpiY = 96.0,
                RefreshRateHz = 60,
                IsPrimary = true
            }];

        public CaptureRegion GetVirtualDesktopBounds() => new(0, 0, 1920, 1080);
        public IReadOnlyList<WindowCaptureTarget> EnumerateVisibleWindows(int? excludeProcessId = null) => [];
        public WindowCaptureTarget? GetForegroundWindowTarget(int? excludeProcessId = null) => null;
        public Task<CaptureOperationResult> CaptureVirtualDesktopAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CaptureOperationResult(false));
        public Task<CaptureOperationResult> CaptureMonitorAsync(MonitorInfo monitor, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CaptureOperationResult(false));
        public Task<CaptureOperationResult> CaptureRegionAsync(CaptureRegion region, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CaptureOperationResult(false));
        public Task<CaptureOperationResult> CaptureWindowAsync(long windowHandle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CaptureOperationResult(false));
        public ColorSample? SamplePixelColor(int physicalX, int physicalY) => null;
    }

    private sealed class Bug005MockHandler(byte[] validPng, byte[] truncatedPng, byte[] jpegBytes, byte[] zipBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = request.RequestUri!.AbsolutePath.TrimStart('/');
            return Task.FromResult(key switch
            {
                "204" => new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new ByteArrayContent([]) },
                "zero200" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) },
                "html" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Not available</html>", Encoding.UTF8, "text/html") },
                "html_octet" => BuildRaw(Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>Error</body></html>"), "application/octet-stream"),
                "truncated_png" => BuildNoLength(truncatedPng, "image/png"),
                "jpeg_as_png" => BuildRaw(jpegBytes, "application/octet-stream"),
                "zip_as_png" => BuildRaw(zipBytes, "application/octet-stream"),
                "valid_png" => BuildRaw(validPng, "image/png"),
                "valid_octet" => BuildRaw(validPng, "application/octet-stream"),
                "valid_no_headers" => BuildNoLength(validPng, null),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        }

        private static HttpResponseMessage BuildRaw(byte[] data, string? mediaType)
        {
            var content = new ByteArrayContent(data);
            if (!string.IsNullOrWhiteSpace(mediaType))
                content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }

        private static HttpResponseMessage BuildNoLength(byte[] data, string? mediaType)
        {
            var content = new StreamContent(new MemoryStream(data, writable: false));
            if (!string.IsNullOrWhiteSpace(mediaType))
                content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }
}
