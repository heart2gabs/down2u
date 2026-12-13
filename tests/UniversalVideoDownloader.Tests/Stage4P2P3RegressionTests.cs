using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using ImageMagick;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Capture;
using Xunit;

namespace UniversalVideoDownloader.Tests;

/// <summary>
/// Regression tests for Stage 4 (P2/P3) audit findings in exact FIX_PLAN.md order:
/// BUG-027, BUG-028, BUG-032, BUG-036.
/// </summary>
public sealed class Stage4P2P3RegressionTests : IDisposable
{
    private readonly string _tempDir;

    public Stage4P2P3RegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"uvd_stage4_{Guid.NewGuid():N}");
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
            // Best-effort temp cleanup
        }
    }

    // ==================== BUG-027: Preview temporary file must not survive saving/closing ====================

    [Fact]
    public async Task Bug027_PreviewFileState_CleansOwnedTempAfterSaveCloseAndDragWithoutTouchingDefinitiveFile()
    {
        var buffer = CreateSyntheticCaptureBuffer(96, 64);
        var renderer = new AnnotationRenderer(new BeautifulScreenshotService());
        var exported = renderer.RenderAndExport(buffer, new CaptureExportRequest
        {
            Format = CaptureOutputFormat.Png,
            Quality = 92,
            StripMetadata = true
        });
        Assert.True(exported.Success);
        Assert.NotEmpty(exported.EncodedBytes);

        var dragTempDir = Path.Combine(_tempDir, "drag_temp");
        var savedDir = Path.Combine(_tempDir, "saved_captures");
        Directory.CreateDirectory(savedDir);

        // 1. Unsaved preview creates a temporary drag file -> user saves from preview -> preview closes -> temp deleted, saved preserved
        var stateSaveFlow = PreviewFileState.Create(
            savedFilePath: null,
            fallbackDragBytes: exported.EncodedBytes,
            declaredExtension: exported.Extension,
            tempDirectory: dragTempDir);

        Assert.True(stateSaveFlow.IsUsingTempDragFile);
        Assert.False(stateSaveFlow.HasDefinitiveSavedFile);
        Assert.NotNull(stateSaveFlow.OwnedTempFilePath);
        Assert.True(File.Exists(stateSaveFlow.OwnedTempFilePath));
        Assert.Equal(stateSaveFlow.OwnedTempFilePath, stateSaveFlow.ActiveFilePath);

        var ownedTempPath = stateSaveFlow.OwnedTempFilePath!;
        var definitivePath = Path.Combine(savedDir, "final_capture.png");
        await File.WriteAllBytesAsync(definitivePath, exported.EncodedBytes);

        stateSaveFlow.SetSavedPath(definitivePath);
        Assert.True(stateSaveFlow.HasDefinitiveSavedFile);
        Assert.False(stateSaveFlow.IsUsingTempDragFile);
        Assert.Equal(definitivePath, stateSaveFlow.ActiveFilePath);
        // Critical BUG-027 invariant: ownership of temp file is NOT relinquished by SetSavedPath
        Assert.Equal(ownedTempPath, stateSaveFlow.OwnedTempFilePath);

        // Cleanup triggered on save + again on close (must be idempotent)
        await stateSaveFlow.CleanupOwnedTempFileAsync(TimeSpan.FromMilliseconds(40));
        await stateSaveFlow.CleanupOwnedTempFileAsync(TimeSpan.Zero);

        Assert.False(File.Exists(ownedTempPath), "Temporary preview drag copy survived after save and close!");
        Assert.True(File.Exists(definitivePath), "Definitive saved capture must remain intact!");
        Assert.Equal(exported.EncodedBytes, await File.ReadAllBytesAsync(definitivePath));

        // 2. Unsaved preview closed without saving -> temp file deleted
        var stateCloseOnly = PreviewFileState.Create(null, exported.EncodedBytes, exported.Extension, dragTempDir);
        var closeOnlyTemp = stateCloseOnly.OwnedTempFilePath;
        Assert.NotNull(closeOnlyTemp);
        Assert.True(File.Exists(closeOnlyTemp));

        await stateCloseOnly.CleanupOwnedTempFileAsync(TimeSpan.FromMilliseconds(20));
        Assert.False(File.Exists(closeOnlyTemp));

        // 3. Auto-saved preview (already has savedFilePath) -> creates NO temp file and never deletes saved file on close
        var autoSavedPath = Path.Combine(savedDir, "auto_saved.png");
        await File.WriteAllBytesAsync(autoSavedPath, exported.EncodedBytes);
        var stateAutoSaved = PreviewFileState.Create(autoSavedPath, exported.EncodedBytes, exported.Extension, dragTempDir);
        Assert.Null(stateAutoSaved.OwnedTempFilePath);
        Assert.True(stateAutoSaved.HasDefinitiveSavedFile);
        Assert.Equal(autoSavedPath, stateAutoSaved.ActiveFilePath);

        await stateAutoSaved.CleanupOwnedTempFileAsync(TimeSpan.Zero);
        Assert.True(File.Exists(autoSavedPath));
        Assert.Empty(Directory.GetFiles(dragTempDir));
    }

    // ==================== BUG-028: Preview temp file extension must match actual PNG/JPEG/WebP bytes ====================

    [Theory]
    [InlineData(CaptureOutputFormat.Png, ".png", MagickFormat.Png)]
    [InlineData(CaptureOutputFormat.Jpg, ".jpg", MagickFormat.Jpeg)]
    [InlineData(CaptureOutputFormat.WebP, ".webp", MagickFormat.WebP)]
    public async Task Bug028_PreviewTempAndSavedFiles_MatchActualEncodedFormatSignatureAcrossPngJpgAndWebP(
        CaptureOutputFormat format,
        string expectedExtension,
        MagickFormat expectedMagickFormat)
    {
        var buffer = CreateSyntheticCaptureBuffer(120, 80);
        var renderer = new AnnotationRenderer(new BeautifulScreenshotService());
        var req = new CaptureExportRequest
        {
            Format = format,
            Quality = 88,
            StripMetadata = true
        };

        // 1. Unsaved temporary preview file (even if caller passes a wrong/misleading ".png" hint!)
        var exported = renderer.RenderAndExport(buffer, req);
        Assert.True(exported.Success);
        Assert.NotEmpty(exported.EncodedBytes);

        var dragDir = Path.Combine(_tempDir, $"drag_{format}");
        var previewState = PreviewFileState.Create(
            savedFilePath: null,
            fallbackDragBytes: exported.EncodedBytes,
            declaredExtension: "png", // deliberately misleading hint to prove signature wins
            tempDirectory: dragDir);

        Assert.NotNull(previewState.OwnedTempFilePath);
        Assert.Equal(expectedExtension, Path.GetExtension(previewState.OwnedTempFilePath), ignoreCase: true);

        var tempBytes = await File.ReadAllBytesAsync(previewState.OwnedTempFilePath!);
        Assert.Equal(expectedExtension.TrimStart('.'), PreviewFileState.DetectCaptureImageExtension(tempBytes));

        using (var img = new MagickImage(previewState.OwnedTempFilePath!))
        {
            Assert.Equal(expectedMagickFormat, img.Format);
            Assert.Equal(120u, img.Width);
            Assert.Equal(80u, img.Height);
        }

        // 2. Definitive saved file via AnnotationRenderer.RenderAndSaveAsync
        var outDir = Path.Combine(_tempDir, $"saved_{format}");
        var saved = await renderer.RenderAndSaveAsync(buffer, req, outDir, $"sample_{format}", DuplicateFilePolicy.AutoRename);
        Assert.True(saved.Success);
        Assert.NotNull(saved.OutputFilePath);
        Assert.Equal(expectedExtension, Path.GetExtension(saved.OutputFilePath), ignoreCase: true);

        var savedBytes = await File.ReadAllBytesAsync(saved.OutputFilePath!);
        Assert.Equal(expectedExtension.TrimStart('.'), PreviewFileState.DetectCaptureImageExtension(savedBytes));
        using (var savedImg = new MagickImage(saved.OutputFilePath!))
        {
            Assert.Equal(expectedMagickFormat, savedImg.Format);
            Assert.Equal(120u, savedImg.Width);
            Assert.Equal(80u, savedImg.Height);
        }

        await previewState.CleanupOwnedTempFileAsync(TimeSpan.Zero);
        Assert.False(File.Exists(previewState.OwnedTempFilePath!));

        // 3. Unknown/corrupt bytes must never be disguised as .png
        var invalidBytes = Encoding.UTF8.GetBytes("<html>not an image</html>");
        Assert.Null(PreviewFileState.ResolveTempDragExtension(invalidBytes, "png"));
        var invalidState = PreviewFileState.Create(null, invalidBytes, "png", dragDir);
        Assert.Null(invalidState.OwnedTempFilePath);
    }

    // ==================== BUG-032: CaptionText and text tokens meet WCAG AA 4.5:1 in Dark & Light themes ====================

    [Fact]
    public void Bug032_ThemesAndCaptionText_MeetWcagAa45ContrastAcrossOpaqueAndCompositedSurfaces()
    {
        var repoRoot = FindRepositoryRoot();
        var themesDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App", "Themes");

        // 1. Verify CaptionText style references a validated text token
        var controlStylesDoc = XDocument.Load(Path.Combine(themesDir, "ControlStyles.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        var captionStyle = controlStylesDoc
            .Descendants(wpf + "Style")
            .FirstOrDefault(el => string.Equals((string?)el.Attribute(x + "Key"), "CaptionText", StringComparison.Ordinal));
        Assert.NotNull(captionStyle);
        var captionFgSetter = captionStyle!
            .Elements(wpf + "Setter")
            .FirstOrDefault(s => string.Equals((string?)s.Attribute("Property"), "Foreground", StringComparison.Ordinal));
        Assert.NotNull(captionFgSetter);
        var captionFgValue = (string?)captionFgSetter!.Attribute("Value") ?? string.Empty;
        Assert.True(
            captionFgValue.Contains("TextTertiaryBrush", StringComparison.Ordinal) ||
            captionFgValue.Contains("TextSecondaryBrush", StringComparison.Ordinal),
            $"Unexpected CaptionText foreground binding: {captionFgValue}");

        // 2. Verify DarkTheme.xaml and LightTheme.xaml achieve >= 4.5:1 across all opaque & composited active surfaces
        var surfaceKeys = new[]
        {
            "WindowFallbackBackgroundBrush",
            "SidebarBackgroundBrush",
            "ContentCanvasBrush",
            "SurfaceBrush",
            "SurfaceElevatedBrush",
            "InputFillBrush",
            "TileBgBrush",
            "TileHoverBrush",
            "ControlFillBrush"
        };

        var themes = new (string FileName, string WorstCaseMicaBackdropHex)[]
        {
            ("DarkTheme.xaml", "#3A3F52"),
            ("LightTheme.xaml", "#C8CEDE")
        };

        foreach (var (fileName, micaBackdropHex) in themes)
        {
            var brushes = LoadSolidColorBrushes(Path.Combine(themesDir, fileName));
            var primary = ParseArgbHex(brushes["TextPrimaryBrush"]);
            var secondary = ParseArgbHex(brushes["TextSecondaryBrush"]);
            var tertiary = ParseArgbHex(brushes["TextTertiaryBrush"]);
            var windowFallback = ParseArgbHex(brushes["WindowFallbackBackgroundBrush"]);
            var micaBackdrop = ParseArgbHex(micaBackdropHex);

            foreach (var surfaceKey in surfaceKeys)
            {
                var surfaceRaw = ParseArgbHex(brushes[surfaceKey]);
                var opaqueSurface = (A: 1.0, surfaceRaw.R, surfaceRaw.G, surfaceRaw.B);
                var compositedOnWindow = CompositeOver(surfaceRaw, windowFallback);
                var compositedOnMica = CompositeOver(surfaceRaw, micaBackdrop);

                foreach (var (label, bg) in new[]
                {
                    ($"{fileName}:{surfaceKey} (opaque)", opaqueSurface),
                    ($"{fileName}:{surfaceKey} (over WindowFallback)", compositedOnWindow),
                    ($"{fileName}:{surfaceKey} (over Mica)", compositedOnMica)
                })
                {
                    var cPrimary = ComputeWcagContrastRatio(primary, bg);
                    var cSecondary = ComputeWcagContrastRatio(secondary, bg);
                    var cTertiary = ComputeWcagContrastRatio(tertiary, bg);

                    Assert.True(cTertiary >= 4.5, $"TextTertiaryBrush contrast {cTertiary:F2}:1 < 4.5:1 on {label}");
                    Assert.True(cSecondary >= 4.5, $"TextSecondaryBrush contrast {cSecondary:F2}:1 < 4.5:1 on {label}");
                    Assert.True(cPrimary >= 4.5, $"TextPrimaryBrush contrast {cPrimary:F2}:1 < 4.5:1 on {label}");

                    // Preserve clear 3-tier typographic hierarchy
                    Assert.True(
                        cPrimary > cSecondary && cSecondary > cTertiary,
                        $"Hierarchy broken on {label}: Primary={cPrimary:F2}, Secondary={cSecondary:F2}, Tertiary={cTertiary:F2}");
                }
            }
        }
    }

    // ==================== BUG-036: Context menu preserves selected media player srcUrl & safe fallbacks ====================

    [Fact]
    public async Task Bug036_CompanionContextMenu_PrioritizesEligibleMediaSrcUrlAndFallsBackSafely()
    {
        var repoRoot = FindRepositoryRoot();
        var scriptPath = Path.Combine(_tempDir, "verify_bug036.cjs");
        const string harness = """
            const fs = require('fs');
            const path = require('path');
            const vm = require('vm');
            const assert = require('assert');

            const repoRoot = process.argv[2];

            async function verifyWorker(scriptRelPath, isFirefox) {
              const code = fs.readFileSync(path.join(repoRoot, scriptRelPath), 'utf8');
              let clickListener = null;
              const downloadRequests = [];

              const extApi = {
                storage: { local: { async get(d) { return d; }, async set() {}, async remove() {} } },
                action: { setBadgeBackgroundColor() {}, setBadgeTextColor() {}, setBadgeText() {} },
                alarms: { create() {}, clear() {}, onAlarm: { addListener() {} } },
                runtime: {
                  onMessage: { addListener() {} },
                  onInstalled: { addListener() {} },
                  onStartup: { addListener() {} }
                },
                contextMenus: {
                  removeAll(cb) { if (isFirefox && cb) throw new TypeError('No cb'); if (cb) cb(); return Promise.resolve(); },
                  create(item, cb) { if (isFirefox && cb) throw new TypeError('No cb'); if (cb) cb(); return item.id; },
                  onClicked: { addListener(fn) { clickListener = fn; } }
                }
              };

              const sandbox = {
                console, setTimeout, clearTimeout, AbortController, URL, Promise, Set, Number, Object, Array, JSON, Error, TypeError,
                fetch: async (url, init) => {
                  if (String(url).endsWith('/api/download')) {
                    downloadRequests.push(JSON.parse(init.body));
                    return {
                      ok: true,
                      status: 200,
                      async text() { return JSON.stringify({ ok: true, jobId: 'job-1' }); }
                    };
                  }
                  return {
                    ok: true,
                    status: 200,
                    async text() { return JSON.stringify({ activeCount: 0, items: [] }); }
                  };
                }
              };
              sandbox.globalThis = sandbox;
              if (isFirefox) sandbox.browser = extApi;
              else sandbox.chrome = extApi;

              vm.runInNewContext(code, sandbox, { filename: scriptRelPath });
              assert.ok(clickListener, `contextMenus.onClicked not registered in ${scriptRelPath}`);

              async function clickAndCapture(info, tab) {
                const before = downloadRequests.length;
                await clickListener(info, tab);
                assert.strictEqual(downloadRequests.length, before + 1, `Expected 1 download call for ${JSON.stringify(info)}`);
                return downloadRequests[downloadRequests.length - 1];
              }

              // 1. Two players on the same page, no linkUrl -> preserves clicked player's srcUrl
              const p2 = await clickAndCapture(
                { menuItemId: 'down2u-quick-mp4', mediaType: 'video', srcUrl: 'https://example.org/selected.mp4', pageUrl: 'https://example.org/page' },
                { url: 'https://example.org/page' }
              );
              assert.strictEqual(p2.url, 'https://example.org/selected.mp4');

              const p1 = await clickAndCapture(
                { menuItemId: 'down2u-quick-mp4', mediaType: 'video', srcUrl: 'https://example.org/player1.mp4', pageUrl: 'https://example.org/page' },
                { url: 'https://example.org/page' }
              );
              assert.strictEqual(p1.url, 'https://example.org/player1.mp4');

              // 2. Audio player selected -> preserves audio srcUrl
              const aud = await clickAndCapture(
                { menuItemId: 'down2u-audio-mp3', mediaType: 'audio', srcUrl: 'https://example.org/track2.mp3', pageUrl: 'https://example.org/album' },
                { url: 'https://example.org/album' }
              );
              assert.strictEqual(aud.url, 'https://example.org/track2.mp3');

              // 3. Direct video wrapped inside a generic card link -> preserves direct video srcUrl
              const vidInGenericLink = await clickAndCapture(
                { menuItemId: 'down2u-quick-mp4', mediaType: 'video', srcUrl: 'https://cdn.example.org/clip2.mp4', linkUrl: 'https://example.org/post/2', pageUrl: 'https://example.org/feed' },
                { url: 'https://example.org/feed' }
              );
              assert.strictEqual(vidInGenericLink.url, 'https://cdn.example.org/clip2.mp4');

              // 4. Hover-preview video wrapped inside a YouTube watch link -> respects platform extractor linkUrl
              const vidInPlatformLink = await clickAndCapture(
                { menuItemId: 'down2u-quick-mp4', mediaType: 'video', srcUrl: 'https://cdn.example.org/preview.mp4', linkUrl: 'https://www.youtube.com/watch?v=dQw4w9WgXcQ', pageUrl: 'https://www.youtube.com/' },
                { url: 'https://www.youtube.com/' }
              );
              assert.strictEqual(vidInPlatformLink.url, 'https://www.youtube.com/watch?v=dQw4w9WgXcQ');

              // 5. Blob video inside a link -> safely falls back to linkUrl
              const blobInLink = await clickAndCapture(
                { menuItemId: 'down2u-quick-mp4', mediaType: 'video', srcUrl: 'blob:https://example.org/1234-5678', linkUrl: 'https://example.org/watch/2', pageUrl: 'https://example.org/feed' },
                { url: 'https://example.org/feed' }
              );
              assert.strictEqual(blobInLink.url, 'https://example.org/watch/2');

              // 6. Blob video on a page (no linkUrl) -> safely falls back to pageUrl
              const blobOnPage = await clickAndCapture(
                { menuItemId: 'down2u-quick-mp4', mediaType: 'video', srcUrl: 'blob:https://www.youtube.com/abcdef', pageUrl: 'https://www.youtube.com/watch?v=abc123' },
                { url: 'https://www.youtube.com/watch?v=abc123' }
              );
              assert.strictEqual(blobOnPage.url, 'https://www.youtube.com/watch?v=abc123');

              // 7. Restricted platform CDN / HLS manifest -> safely falls back to pageUrl
              const restrictedHls = await clickAndCapture(
                { menuItemId: 'down2u-quick-mp4', mediaType: 'video', srcUrl: 'https://cdn.example.org/live/stream.m3u8?sig=1', pageUrl: 'https://example.org/live' },
                { url: 'https://example.org/live' }
              );
              assert.strictEqual(restrictedHls.url, 'https://example.org/live');

              const restrictedCdn = await clickAndCapture(
                { menuItemId: 'down2u-quick-mp4', mediaType: 'video', srcUrl: 'https://rr1---sn.googlevideo.com/videoplayback?id=1', pageUrl: 'https://www.youtube.com/watch?v=abc123' },
                { url: 'https://www.youtube.com/watch?v=abc123' }
              );
              assert.strictEqual(restrictedCdn.url, 'https://www.youtube.com/watch?v=abc123');

              // 8. Private/loopback srcUrl rejected -> falls back to public pageUrl; image inside link -> keeps linkUrl; subtitles -> pageUrl
              const loopbackSrc = await clickAndCapture(
                { menuItemId: 'down2u-quick-mp4', mediaType: 'video', srcUrl: 'http://127.0.0.1:8080/internal.mp4', pageUrl: 'https://example.org/page' },
                { url: 'https://example.org/page' }
              );
              assert.strictEqual(loopbackSrc.url, 'https://example.org/page');

              const imgInLink = await clickAndCapture(
                { menuItemId: 'down2u-quick-mp4', mediaType: 'image', srcUrl: 'https://cdn.example.org/poster.jpg', linkUrl: 'https://example.org/watch/9', pageUrl: 'https://example.org/' },
                { url: 'https://example.org/' }
              );
              assert.strictEqual(imgInLink.url, 'https://example.org/watch/9');

              const subOnVideo = await clickAndCapture(
                { menuItemId: 'down2u-sub-txt', mediaType: 'video', srcUrl: 'https://example.org/selected.mp4', pageUrl: 'https://example.org/lesson' },
                { url: 'https://example.org/lesson' }
              );
              assert.strictEqual(subOnVideo.url, 'https://example.org/lesson');
            }

            (async () => {
              await verifyWorker('extension/down2u-companion/background.js', false);
              await verifyWorker('extension/down2u-companion-firefox/background.js', true);
              console.log('BUG036_OK');
            })().catch((err) => { console.error(err); process.exit(1); });
            """;

        await File.WriteAllTextAsync(scriptPath, harness, new UTF8Encoding(false));
        var nodeResult = await RunNodeScriptAsync(scriptPath, repoRoot);
        Assert.True(nodeResult.ExitCode == 0, $"BUG-036 Node verification failed:\nSTDOUT: {nodeResult.StdOut}\nSTDERR: {nodeResult.StdErr}");
        Assert.Contains("BUG036_OK", nodeResult.StdOut);
    }

    private static CaptureImageBuffer CreateSyntheticCaptureBuffer(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = (y * width + x) * 4;
                pixels[idx + 0] = (byte)((x * 255) / Math.Max(1, width - 1));  // B
                pixels[idx + 1] = (byte)((y * 255) / Math.Max(1, height - 1)); // G
                pixels[idx + 2] = (byte)(((x + y) * 127) / Math.Max(1, width + height)); // R
                pixels[idx + 3] = 255; // A
            }
        }

        return new CaptureImageBuffer
        {
            Width = width,
            Height = height,
            Stride = width * 4,
            BgraPixels = pixels,
            ScreenRegion = new CaptureRegion(0, 0, width, height),
            BackendUsed = "Synthetic"
        };
    }

    private static Dictionary<string, string> LoadSolidColorBrushes(string xamlPath)
    {
        var doc = XDocument.Load(xamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var el in doc.Descendants(wpf + "SolidColorBrush"))
        {
            var key = (string?)el.Attribute(x + "Key");
            var color = (string?)el.Attribute("Color");
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(color))
                dict[key] = color;
        }
        return dict;
    }

    private static (double A, double R, double G, double B) ParseArgbHex(string hex)
    {
        var clean = hex.Trim().TrimStart('#');
        if (clean.Length == 8)
        {
            var a = int.Parse(clean[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            var r = int.Parse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var g = int.Parse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var b = int.Parse(clean[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return (a, r, g, b);
        }

        var rr = int.Parse(clean[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var gg = int.Parse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var bb = int.Parse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (1.0, rr, gg, bb);
    }

    private static (double A, double R, double G, double B) CompositeOver(
        (double A, double R, double G, double B) fg,
        (double A, double R, double G, double B) bg)
    {
        var a = fg.A;
        return (1.0, fg.R * a + bg.R * (1.0 - a), fg.G * a + bg.G * (1.0 - a), fg.B * a + bg.B * (1.0 - a));
    }

    private static double ComputeWcagContrastRatio(
        (double A, double R, double G, double B) fg,
        (double A, double R, double G, double B) bg)
    {
        var l1 = RelativeLuminance(fg);
        var l2 = RelativeLuminance(bg);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance((double A, double R, double G, double B) c)
    {
        static double Linearize(double channel)
        {
            var s = channel / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(c.R) + 0.7152 * Linearize(c.G) + 0.0722 * Linearize(c.B);
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "UniversalVideoDownloader.slnx")) &&
                File.Exists(Path.Combine(dir.FullName, "extension", "down2u-companion", "background.js")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunNodeScriptAsync(string scriptPath, string repoRoot)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "node",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add(repoRoot);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start node process.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }
}
