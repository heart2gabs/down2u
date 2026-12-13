using System.Text.Json;
using System.Xml.Linq;
using ImageMagick;
using Microsoft.Data.Sqlite;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Capture;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Storage;
using Xunit;

namespace UniversalVideoDownloader.Tests;

public sealed class V25CaptureUpdateTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;
    private readonly DiagnosticsLogger _logger;

    public V25CaptureUpdateTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "d2u_v25_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(_tempDir);
        _logger = new DiagnosticsLogger(_paths);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static CaptureImageBuffer CreateTestBuffer(int width, int height, Func<int, int, (byte R, byte G, byte B)> pixelGenerator)
    {
        var stride = width * 4;
        var bytes = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (r, g, b) = pixelGenerator(x, y);
                var off = y * stride + x * 4;
                bytes[off] = b;
                bytes[off + 1] = g;
                bytes[off + 2] = r;
                bytes[off + 3] = 255;
            }
        }

        return new CaptureImageBuffer
        {
            Width = width,
            Height = height,
            Stride = stride,
            BgraPixels = bytes,
            ScreenRegion = new CaptureRegion(0, 0, width, height),
            BackendUsed = "Test"
        };
    }

    // ==================== 1. MULTI-MONITOR, MIXED DPI, NEGATIVE COORDS & REPEAT LAST REGION ====================

    [Fact]
    public void CaptureCoordinateHelper_MixedDpiAndNegativeMonitors_ConvertsAccurately()
    {
        var leftMon = new MonitorInfo
        {
            DeviceName = @"\\.\DISPLAY2",
            PhysicalBounds = new CaptureRegion(-1920, -200, 1920, 1080),
            DpiX = 96,
            DpiY = 96,
            RefreshRateHz = 60
        };
        var primaryMon = new MonitorInfo
        {
            DeviceName = @"\\.\DISPLAY1",
            PhysicalBounds = new CaptureRegion(0, 0, 3840, 2160),
            DpiX = 144, // 150% DPI
            DpiY = 144,
            RefreshRateHz = 144,
            IsPrimary = true
        };

        var monitors = new[] { leftMon, primaryMon };
        var virtualBounds = CaptureCoordinateHelper.ComputeVirtualDesktopBounds(monitors);

        Assert.Equal(-1920, virtualBounds.X);
        Assert.Equal(-200, virtualBounds.Y);
        Assert.Equal(5760, virtualBounds.Width);
        Assert.Equal(2360, virtualBounds.Height);

        // Hit-test negative monitor
        var foundNeg = CaptureCoordinateHelper.FindMonitorAtPhysicalPoint(monitors, -500, 100);
        Assert.Equal(leftMon.DeviceName, foundNeg?.DeviceName);

        // Mixed DPI conversion on 150% 4K monitor
        var (lx, ly) = CaptureCoordinateHelper.PhysicalToLogical(1500, 750, primaryMon);
        Assert.Equal(1000.0, lx, 2);
        Assert.Equal(500.0, ly, 2);

        var (px, py) = CaptureCoordinateHelper.LogicalToPhysical(lx, ly, primaryMon);
        Assert.Equal(1500, px);
        Assert.Equal(750, py);

        // Buffer-relative coordinate mapping for negative virtual desktop
        var targetOnLeft = new CaptureRegion(-1600, 50, 640, 360);
        var rel = CaptureCoordinateHelper.ToBufferRelativeRegion(targetOnLeft, virtualBounds);
        Assert.Equal(320, rel.X);
        Assert.Equal(250, rel.Y);
        Assert.Equal(640, rel.Width);
        Assert.Equal(360, rel.Height);
    }

    [Fact]
    public void RepeatLastRegion_ValidatesMonitorLayoutAndRejectsDpiOrMonitorDisconnectChanges()
    {
        var mon1 = new MonitorInfo
        {
            DeviceName = @"\\.\DISPLAY1",
            PhysicalBounds = new CaptureRegion(0, 0, 1920, 1080),
            DpiX = 96,
            DpiY = 96,
            IsPrimary = true
        };
        var mon2 = new MonitorInfo
        {
            DeviceName = @"\\.\DISPLAY2",
            PhysicalBounds = new CaptureRegion(-1920, 0, 1920, 1080),
            DpiX = 120,
            DpiY = 120
        };

        var initialMonitors = new[] { mon1, mon2 };
        var regionOnMon2 = new CaptureRegion(-1400, 100, 800, 500);
        var saved = CaptureCoordinateHelper.CreateSavedRegion(regionOnMon2, initialMonitors);
        var roundTrip = CaptureCoordinateHelper.DeserializeSavedRegion(CaptureCoordinateHelper.SerializeSavedRegion(saved));

        // 1. Unchanged layout -> valid!
        Assert.True(CaptureCoordinateHelper.CanRepeatRegion(roundTrip, initialMonitors, out var valid));
        Assert.Equal(regionOnMon2, valid);

        // 2. Monitor 2 disconnected -> MUST fall back (invalid)
        Assert.False(CaptureCoordinateHelper.CanRepeatRegion(roundTrip, [mon1], out _));

        // 3. Monitor 2 DPI changed from 125% to 150% -> MUST invalidate!
        var mon2Scaled = mon2 with { DpiX = 144, DpiY = 144 };
        Assert.False(CaptureCoordinateHelper.CanRepeatRegion(roundTrip, [mon1, mon2Scaled], out _));

        // 4. Monitor 2 rotated -> MUST invalidate!
        var mon2Rotated = mon2 with { OrientationDegrees = 90 };
        Assert.False(CaptureCoordinateHelper.CanRepeatRegion(roundTrip, [mon1, mon2Rotated], out _));
    }

    [Fact]
    public void CaptureCoordinateHelper_FullscreenAndLShapedMultiMonitor_KeepsToolbarAndBadgeStrictlyInsideActiveMonitor()
    {
        // Reproduces an asymmetric portrait + landscape layout with dead virtual-desktop voids above/below DISPLAY1
        var display1 = new MonitorInfo
        {
            DeviceName = @"\\.\DISPLAY1",
            PhysicalBounds = new CaptureRegion(0, 0, 1920, 1080),
            WorkArea = new CaptureRegion(0, 0, 1920, 1032),
            DpiX = 96,
            DpiY = 96,
            IsPrimary = true
        };
        var display2 = new MonitorInfo
        {
            DeviceName = @"\\.\DISPLAY2",
            PhysicalBounds = new CaptureRegion(-1080, -727, 1080, 1920),
            WorkArea = new CaptureRegion(-1080, -727, 1080, 1872),
            DpiX = 96,
            DpiY = 96,
            IsPrimary = false
        };

        var monitors = new[] { display1, display2 };
        var vb = CaptureCoordinateHelper.ComputeVirtualDesktopBounds(monitors); // (-1080, -727, 3000, 1920)
        Assert.Equal(-1080, vb.X);
        Assert.Equal(-727, vb.Y);
        Assert.Equal(3000, vb.Width);
        Assert.Equal(1920, vb.Height);

        // 1. Fullscreen selection on DISPLAY1 (canvas coords: X=1080..3000, Y=727..1807, WorkBottom=1759)
        var d1SelPhys = new CaptureRegion(0, 0, 1920, 1080);
        var host1 = CaptureCoordinateHelper.FindPrimaryMonitorForRegion(monitors, d1SelPhys);
        Assert.Equal(display1.DeviceName, host1?.DeviceName);

        var (d1Left, d1Top, d1W, d1H) = CaptureCoordinateHelper.PhysicalRegionToOverlayDipRect(display1.PhysicalBounds, vb, 1, 1);
        var (_, d1WorkTop, _, d1WorkH) = CaptureCoordinateHelper.PhysicalRegionToOverlayDipRect(display1.WorkArea, vb, 1, 1);
        var d1WorkBottom = d1WorkTop + d1WorkH;

        const double barW = 580;
        const double barH = 114;
        var (tbLeft, tbTop) = CaptureCoordinateHelper.ComputeFloatingToolbarPlacement(
            d1Left, d1Top, d1W, d1H,
            barW, barH,
            d1Left, d1Top, d1W, d1H,
            d1WorkBottom);

        // Must NEVER escape into dead voids above (Y < 727) or below (Y + barH > 1807) DISPLAY1
        Assert.InRange(tbLeft, d1Left + 12, d1Left + d1W - barW - 12);
        Assert.InRange(tbTop, d1Top + 12, d1WorkBottom - barH);

        // Dimensions badge in fullscreen on DISPLAY1 must also stay inside DISPLAY1 (not Y = 695 in the dead void)
        var (badgeLeft, badgeTop) = CaptureCoordinateHelper.ComputeDimensionsBadgePlacement(
            d1Left, d1Top, 120, 26,
            d1Left, d1Top, d1W, d1H);
        Assert.InRange(badgeLeft, d1Left + 8, d1Left + d1W - 128);
        Assert.InRange(badgeTop, d1Top + 8, d1Top + d1H - 34);

        // 2. Partial selection near bottom of DISPLAY1 -> flips ABOVE selection, still inside DISPLAY1
        var (aboveLeft, aboveTop) = CaptureCoordinateHelper.ComputeFloatingToolbarPlacement(
            d1Left + 200, d1Top + 600, 800, 460,
            barW, barH,
            d1Left, d1Top, d1W, d1H,
            d1WorkBottom);
        Assert.Equal(d1Left + 200, aboveLeft);
        Assert.Equal(d1Top + 600 - barH - 10, aboveTop);
        Assert.True(aboveTop >= d1Top + 12);

        // 3. Partial selection in upper/middle of DISPLAY1 -> stays directly BELOW selection
        var (belowLeft, belowTop) = CaptureCoordinateHelper.ComputeFloatingToolbarPlacement(
            d1Left + 100, d1Top + 100, 700, 400,
            barW, barH,
            d1Left, d1Top, d1W, d1H,
            d1WorkBottom);
        Assert.Equal(d1Left + 100, belowLeft);
        Assert.Equal(d1Top + 500 + 10, belowTop);

        // 4. Cross-monitor selection predominantly on DISPLAY2 -> hosted strictly inside DISPLAY2
        var crossRegion = new CaptureRegion(-900, 100, 1100, 600); // 900px on DISPLAY2, 200px on DISPLAY1
        var hostCross = CaptureCoordinateHelper.FindPrimaryMonitorForRegion(monitors, crossRegion);
        Assert.Equal(display2.DeviceName, hostCross?.DeviceName);

        var (d2Left, d2Top, d2W, d2H) = CaptureCoordinateHelper.PhysicalRegionToOverlayDipRect(display2.PhysicalBounds, vb, 1, 1);
        var (crossLeft, crossTop) = CaptureCoordinateHelper.ComputeFloatingToolbarPlacement(
            d2Left, d2Top, d2W, d2H,
            barW, barH,
            d2Left, d2Top, d2W, d2H,
            d2Top + 1872);
        Assert.InRange(crossLeft, d2Left + 12, d2Left + d2W - barW - 12);
        Assert.InRange(crossTop, d2Top + 12, d2Top + 1872 - barH);
    }

    // ==================== 2. HOTKEY PARSER, CONFLICT DETECTION, FILENAME SANITIZER & SETTINGS ====================

    [Fact]
    public void HotkeyParser_ParsesFormatsDetectsDuplicatesAndBlocksPlainTypingKeys()
    {
        Assert.True(HotkeyParser.TryParse("PrintScreen", HotkeyAction.CaptureRegion, out var prt));
        Assert.Equal(HotkeyParser.VkPrintScreen, prt.VirtualKey);
        Assert.Equal(HotkeyModifiers.None, prt.Modifiers);
        Assert.True(HotkeyParser.IsPrintScreenKey(prt));
        Assert.Equal("PrintScreen", HotkeyParser.FormatBinding(prt));

        Assert.True(HotkeyParser.TryParse("Ctrl + Shift + R", HotkeyAction.RecordScreen, out var rec));
        Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Shift, rec.Modifiers);
        Assert.Equal('R', rec.VirtualKey);
        Assert.Equal("Ctrl + Shift + R", HotkeyParser.FormatBinding(rec));

        // Plain typing keys without modifiers must be rejected
        Assert.False(HotkeyParser.TryParse("A", HotkeyAction.CaptureRegion, out _));
        Assert.False(HotkeyParser.TryParse("Escape", HotkeyAction.CaptureRegion, out _));

        // Duplicate binding detection
        var dupes = HotkeyParser.FindDuplicateBindings([
            new HotkeyBinding { Action = HotkeyAction.CaptureOcr, Modifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift, VirtualKey = 'X', Enabled = true },
            new HotkeyBinding { Action = HotkeyAction.ColorPicker, Modifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift, VirtualKey = 'X', Enabled = true }
        ]);
        Assert.Single(dupes);
        Assert.Equal(HotkeyAction.CaptureOcr, dupes[0].First);
        Assert.Equal(HotkeyAction.ColorPicker, dupes[0].Second);
    }

    [Fact]
    public void CaptureFilenameHelper_SanitizesUnsafeWindowNamesAndWindowsReservedTokens()
    {
        var ts = new DateTime(2026, 12, 12, 14, 30, 05);
        var name = CaptureFilenameHelper.BuildCaptureBaseName(
            "{type}_{window}_{width}x{height}_{date}_{time}",
            CaptureKind.Screenshot,
            1920,
            1080,
            windowTitle: @"CON: ../secret<>|*?tab",
            localTimestamp: ts);

        Assert.DoesNotContain("..", name);
        Assert.DoesNotContain(":", name);
        Assert.DoesNotContain("<", name);
        Assert.DoesNotContain("*", name);
        Assert.Contains("1920x1080", name);
        Assert.Contains("2026-12-12", name);

        var reserved = CaptureFilenameHelper.BuildCaptureBaseName("{window}", CaptureKind.Screenshot, 100, 100, "CON", ts);
        Assert.NotEqual("CON", reserved, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SettingsService_NormalizesCaptureSettingsAndExportsImportsCapturePresets()
    {
        var factory = new SqliteConnectionFactory(_paths);
        var presetRepo = new SqliteCapturePresetRepository(factory);
        await presetRepo.InitializeAsync();
        await presetRepo.UpsertAsync(new CapturePreset
        {
            Id = "custom_brand_card",
            Name = "Brand Deck 16:9",
            PresetType = CapturePresetType.BeautifulScreenshot,
            ConfigJson = JsonSerializer.Serialize(new BeautifulScreenshotPreset { Name = "Brand Deck 16:9", PaddingX = 80 }),
            IsBuiltIn = false
        });

        var settingsService = new SettingsService(_paths, profileService: null, capturePresetRepo: presetRepo);
        var s = AppSettings.CreateDefault();
        s.Capture.CaptureImageQuality = 999; // Out of range -> clamp to 100
        s.Capture.FloatingPreviewDurationSeconds = 0; // Clamp to 2
        s.Capture.RecordingFps = 99; // Invalid -> fallback to 30
        s.Capture.RecordingSystemAudioVolume = 5.0; // Clamp to 2.0
        await settingsService.SaveAsync(s);

        Assert.Equal(100, settingsService.Current.Capture.CaptureImageQuality);
        Assert.Equal(2, settingsService.Current.Capture.FloatingPreviewDurationSeconds);
        Assert.Equal(30, settingsService.Current.Capture.RecordingFps);
        Assert.Equal(2.0, settingsService.Current.Capture.RecordingSystemAudioVolume);

        // Export versioned backup with presets and import into fresh DB
        var backupPath = Path.Combine(_tempDir, "v25-backup.json");
        await settingsService.ExportToFileAsync(backupPath, includeProfiles: true);

        var tempDir2 = Path.Combine(_tempDir, "restore_env");
        var paths2 = new AppPaths(tempDir2);
        var presetRepo2 = new SqliteCapturePresetRepository(new SqliteConnectionFactory(paths2));
        var settingsService2 = new SettingsService(paths2, profileService: null, capturePresetRepo: presetRepo2);

        var restored = await settingsService2.ImportFromFileAsync(backupPath);
        Assert.Equal(100, restored.Capture.CaptureImageQuality);
        var restoredPresets = await presetRepo2.GetAllAsync(CapturePresetType.BeautifulScreenshot);
        Assert.Contains(restoredPresets, p => p.Id == "custom_brand_card" && p.Name == "Brand Deck 16:9");
    }

    // ==================== 3. ANNOTATION DOCUMENT & IRREVERSIBLE PRIVACY REDACTION PROOF ====================

    [Fact]
    public void AnnotationDocument_UndoRedoMoveCropStepNumberAndHitTest_WorkDeterministically()
    {
        var doc = new AnnotationDocument();
        Assert.False(doc.CanUndo);
        Assert.False(doc.CanRedo);

        var step1 = new AnnotationItem { Tool = AnnotationToolType.StepNumber, StartX = 50, StartY = 50, StepNumber = 0 };
        doc.Add(step1);
        Assert.Equal(1, doc.Items[0].StepNumber);
        Assert.Equal(2, doc.NextStepNumber);

        var redact = new AnnotationItem { Tool = AnnotationToolType.Redact, StartX = 100, StartY = 100, EndX = 200, EndY = 150 };
        doc.Add(redact);
        Assert.True(doc.HasSensitiveRedactions);
        Assert.Equal(redact.Id, doc.HitTest(150, 125)?.Id);

        // Move & Undo/Redo
        Assert.True(doc.Move(redact.Id, 20, -10));
        Assert.Equal(120, doc.Items[1].StartX);
        Assert.Equal(90, doc.Items[1].StartY);

        Assert.True(doc.Undo());
        Assert.Equal(100, doc.Items[1].StartX);
        Assert.True(doc.Redo());
        Assert.Equal(120, doc.Items[1].StartX);

        // Non-destructive crop + undo
        doc.SetCrop(new CaptureRegion(10, 10, 180, 120));
        Assert.NotNull(doc.CropRegion);
        Assert.True(doc.Undo());
        Assert.Null(doc.CropRegion);
    }

    [Fact]
    public void AnnotationRenderer_IrreversibleRedaction_DestroysOriginalPixelsCompletelyInFlattenedOutput()
    {
        // Build a 240x120 synthetic image containing high-contrast 1px alternating black/white "secret" bars
        // across three distinct sensitive zones (Redact, Pixelate, Blur) + a control zone outside them.
        var source = CreateTestBuffer(240, 120, (x, y) =>
        {
            if (y is >= 20 and < 100 && x is >= 10 and < 230)
            {
                // 1px alternating secret barcode pattern (0 vs 255 every pixel!)
                var v = ((x + y) % 2 == 0) ? (byte)255 : (byte)0;
                return (v, v, v);
            }
            // Control background outside secret zones: pure solid blue (#2040C0)
            return (0x20, 0x40, 0xC0);
        });

        var renderer = new AnnotationRenderer(new BeautifulScreenshotService());
        var request = new CaptureExportRequest
        {
            Format = CaptureOutputFormat.Png,
            Quality = 95,
            StripMetadata = true,
            Annotations =
            [
                // Zone 1: Solid opaque redaction (#112233)
                new AnnotationItem { Tool = AnnotationToolType.Redact, StartX = 10, StartY = 20, EndX = 74, EndY = 100, ColorHex = "#112233" },
                // Zone 2: Mosaic pixelation (16x16 blocks)
                new AnnotationItem { Tool = AnnotationToolType.Pixelate, StartX = 88, StartY = 20, EndX = 152, EndY = 100, PixelBlockSize = 16 },
                // Zone 3: Destructive Gaussian blur
                new AnnotationItem { Tool = AnnotationToolType.Blur, StartX = 166, StartY = 20, EndX = 230, EndY = 100, BlurRadius = 18 },
                // Vector arrow + step badge outside sensitive zones
                new AnnotationItem { Tool = AnnotationToolType.Arrow, StartX = 5, StartY = 5, EndX = 40, EndY = 12, ColorHex = "#FF4D4F", StrokeThickness = 3 }
            ]
        };

        var exported = renderer.RenderAndExport(source, request);
        Assert.True(exported.Success);
        Assert.NotEmpty(exported.EncodedBytes);
        Assert.Equal(240, exported.OutputWidth);
        Assert.Equal(120, exported.OutputHeight);

        // Reload exported PNG independently to verify zero layers, zero metadata, and zero surviving secret pixels
        using var reloadedCollection = new MagickImageCollection(exported.EncodedBytes);
        Assert.Single(reloadedCollection); // Strictly flattened single raster layer!

        using var reloaded = new MagickImage(exported.EncodedBytes);
        Assert.Null(reloaded.GetExifProfile());
        Assert.Null(reloaded.GetXmpProfile());
        Assert.Null(reloaded.GetIptcProfile());

        using var px = reloaded.GetPixelsUnsafe();
        var outBgra = px.ToByteArray(PixelMapping.BGRA)!;

        // Proof 1: Solid Redact zone -> 100% of interior pixels equal exact mask color (#112233) with zero variance
        for (var y = 22; y < 98; y++)
        {
            for (var x = 12; x < 72; x++)
            {
                var off = (y * 240 + x) * 4;
                Assert.Equal(0x33, outBgra[off]);     // B
                Assert.Equal(0x22, outBgra[off + 1]); // G
                Assert.Equal(0x11, outBgra[off + 2]); // R
                Assert.Equal(0xFF, outBgra[off + 3]); // Opaque A
            }
        }

        // Proof 2: Pixelate zone -> every pixel inside each 16x16 block is strictly identical (0 intra-block variance)
        for (var by = 20; by < 84; by += 16)
        {
            for (var bx = 88; bx < 136; bx += 16)
            {
                var refOff = (by * 240 + bx) * 4;
                byte rb = outBgra[refOff], rg = outBgra[refOff + 1], rr = outBgra[refOff + 2];
                for (var y = by; y < by + 16; y++)
                {
                    for (var x = bx; x < bx + 16; x++)
                    {
                        var off = (y * 240 + x) * 4;
                        Assert.Equal(rb, outBgra[off]);
                        Assert.Equal(rg, outBgra[off + 1]);
                        Assert.Equal(rr, outBgra[off + 2]);
                    }
                }
            }
        }

        // Proof 3: Blur zone -> alternating 0/255 secret energy (originally 255 delta between neighbors) is permanently destroyed
        double neighborDeltaSum = 0;
        var pairs = 0;
        for (var y = 28; y < 92; y++)
        {
            for (var x = 174; x < 222; x++)
            {
                var off1 = (y * 240 + x) * 4;
                var off2 = (y * 240 + (x + 1)) * 4;
                neighborDeltaSum += Math.Abs(outBgra[off1 + 2] - outBgra[off2 + 2]);
                pairs++;
            }
        }
        var avgNeighborContrast = neighborDeltaSum / pairs;
        Assert.True(avgNeighborContrast < 12.0, $"Expected destroyed high-frequency contrast (<12), got {avgNeighborContrast:F2}");

        // Proof 4: Unredacted control region remains intact (#2040C0)
        var ctrlOff = (112 * 240 + 200) * 4;
        Assert.Equal(0xC0, outBgra[ctrlOff]);
        Assert.Equal(0x40, outBgra[ctrlOff + 1]);
        Assert.Equal(0x20, outBgra[ctrlOff + 2]);
    }

    // ==================== 4. BEAUTIFUL SCREENSHOT, COLOR CONVERTER, OCR BRIDGE & SCROLL STITCHING ====================

    [Fact]
    public void BeautifulScreenshotService_AppliesBuiltInPresetsAndAspectRatios()
    {
        var svc = new BeautifulScreenshotService();
        var presets = svc.GetBuiltInPresets();
        Assert.True(presets.Count >= 5);

        var src = CreateTestBuffer(200, 120, (_, _) => (40, 120, 220));
        var squarePreset = presets.First(p => p.AspectRatio == BeautifulAspectRatio.Ratio1x1);
        var framed = svc.ApplyPreset(src, squarePreset);

        Assert.Equal(framed.Width, framed.Height); // Exact 1:1 square
        Assert.True(framed.Width >= src.Width + squarePreset.PaddingX * 2);

        var widePreset = presets.First(p => p.AspectRatio == BeautifulAspectRatio.Ratio16x9);
        var framedWide = svc.ApplyPreset(src, widePreset);
        Assert.True(Math.Abs(((double)framedWide.Width / framedWide.Height) - (16.0 / 9.0)) < 0.02);
    }

    [Theory]
    [InlineData(255, 0, 0, "#FF0000", "rgb(255, 0, 0)", "hsl(0, 100%, 50%)")]
    [InlineData(0, 255, 0, "#00FF00", "rgb(0, 255, 0)", "hsl(120, 100%, 50%)")]
    [InlineData(0, 0, 255, "#0000FF", "rgb(0, 0, 255)", "hsl(240, 100%, 50%)")]
    [InlineData(128, 128, 128, "#808080", "rgb(128, 128, 128)", "hsl(0, 0%, 50%)")]
    [InlineData(167, 204, 247, "#A7CCF7", "rgb(167, 204, 247)", "hsl(212, 83%, 81%)")]
    public void ColorConverterHelper_RoundTripsRgbHexHslAccurately(
        byte r, byte g, byte b, string expectedHex, string expectedRgb, string expectedHsl)
    {
        var sample = ColorConverterHelper.FromRgb(r, g, b);
        Assert.Equal(expectedHex, sample.Hex);
        Assert.Equal(expectedRgb, sample.Rgb);
        Assert.Equal(expectedHsl, sample.Hsl);

        Assert.True(ColorConverterHelper.TryParseHex(expectedHex, out var pr, out var pg, out var pb, out var pa));
        Assert.Equal(r, pr);
        Assert.Equal(g, pg);
        Assert.Equal(b, pb);
        Assert.Equal(255, pa);

        var (h, s, l) = ColorConverterHelper.RgbToHsl(r, g, b);
        var (rr, rg, rb) = ColorConverterHelper.HslToRgb(h, s, l);
        Assert.InRange(Math.Abs(rr - r), 0, 1);
        Assert.InRange(Math.Abs(rg - g), 0, 1);
        Assert.InRange(Math.Abs(rb - b), 0, 1);
    }

    private sealed class StubLocalOcrService : ILocalOcrService
    {
        public string? LastCapturedFilePath { get; private set; }
        public bool FileExistedDuringCall { get; private set; }
        public OcrResult NextResult { get; set; } = new(true, "Hello down2u OCR", 16, 3);

        public Task<OcrResult> ExtractTextAsync(
            OcrRequest request,
            IProgress<(double Percent, string Status)>? progress = null,
            CancellationToken cancellationToken = default)
        {
            LastCapturedFilePath = request.InputFilePath;
            FileExistedDuringCall = File.Exists(request.InputFilePath);
            return Task.FromResult(NextResult);
        }
    }

    [Fact]
    public async Task CaptureOcrService_DelegatesToV24LocalOcrServiceAndCleansUpTempPng()
    {
        var stub = new StubLocalOcrService();
        var ocrSvc = new CaptureOcrService(stub);
        var buf = CreateTestBuffer(64, 32, (_, _) => (255, 255, 255));

        var res = await ocrSvc.ExtractTextFromBufferAsync(buf, ["por", "eng"]);

        Assert.True(res.Success);
        Assert.Equal("Hello down2u OCR", res.ExtractedText);
        Assert.True(stub.FileExistedDuringCall);
        Assert.NotNull(stub.LastCapturedFilePath);
        Assert.False(File.Exists(stub.LastCapturedFilePath!), "Temporary OCR PNG must be deleted in finally.");
    }

    [Fact]
    public void ScrollingCaptureService_StitchFrames_DetectsExactOverlapAndRespectsHeightCap()
    {
        // Construct a 120x300 "tall document" with distinct horizontal colored stripes every row
        var fullDoc = CreateTestBuffer(120, 300, (x, y) =>
        {
            var r = (byte)((y * 7 + x) % 256);
            var g = (byte)((y * 13 + 40) % 256);
            var b = (byte)((y * 29 + 100) % 256);
            return (r, g, b);
        });

        // Slice two overlapping 120x180 viewport frames with 60px overlap (y=0..180 and y=120..300)
        var frame1 = WindowsGraphicsCaptureService.CropBuffer(fullDoc, new CaptureRegion(0, 0, 120, 180))!;
        var frame2 = WindowsGraphicsCaptureService.CropBuffer(fullDoc, new CaptureRegion(0, 120, 120, 180))!;

        var svc = new ScrollingCaptureService(new WindowsGraphicsCaptureService(_logger), _logger);
        var stitched = svc.StitchFrames([frame1, frame2], maxTotalHeightPx: 1000);

        Assert.Equal(120, stitched.Width);
        Assert.InRange(stitched.Height, 298, 302); // Exact 300px stitched height

        // Also enforce safety max height cap
        var capped = svc.StitchFrames([frame1, frame2], maxTotalHeightPx: 220);
        Assert.Equal(220, capped.Height);
    }

    // ==================== 5. SCREEN RECORDER FFMPEG ARGUMENT BUILDER & GUARDS ====================

    [Fact]
    public void ScreenRecordingArgumentBuilder_GeneratesValidArgsForMp4GpuCpuFallbackWebMAndGif()
    {
        var nvencCaps = new HardwareEncoderCapabilities(
            HasNvidiaNvenc: true,
            HasAmdAmf: false,
            HasIntelQsv: false,
            DetectedGpus: ["NVIDIA RTX"],
            RecommendedMode: HardwareAccelerationMode.NvidiaNvenc,
            HasHevcNvidiaNvenc: true);

        // 1. MP4 + NVENC (odd dimensions auto-clamped to even mod-2!)
        var gpuArgs = ScreenRecordingArgumentBuilder.BuildVideoPipeArguments(
            1281, 721, 60,
            RecordingOutputFormat.Mp4,
            RecordingQualityPreset.Balanced,
            VideoCodecPreference.H264,
            HardwareAccelerationMode.Auto,
            nvencCaps,
            "out.mp4");

        Assert.Contains("-protocol_whitelist", gpuArgs);
        Assert.Contains("file,pipe", gpuArgs);
        Assert.Contains("1280x720", gpuArgs);
        Assert.Contains("h264_nvenc", gpuArgs);
        Assert.Contains("+faststart", gpuArgs);

        // 2. Forced CPU fallback -> libx264
        var cpuArgs = ScreenRecordingArgumentBuilder.BuildVideoPipeArguments(
            1280, 720, 30,
            RecordingOutputFormat.Mp4,
            RecordingQualityPreset.High,
            VideoCodecPreference.H264,
            HardwareAccelerationMode.Auto,
            nvencCaps,
            "out.mp4",
            forceCpuFallback: true);
        Assert.Contains("libx264", cpuArgs);
        Assert.DoesNotContain("h264_nvenc", cpuArgs);

        // 3. WebM -> VP9
        var webmArgs = ScreenRecordingArgumentBuilder.BuildVideoPipeArguments(
            1280, 720, 30,
            RecordingOutputFormat.WebM,
            RecordingQualityPreset.Balanced,
            VideoCodecPreference.Auto,
            HardwareAccelerationMode.Auto,
            nvencCaps,
            "out.webm");
        Assert.Contains("libvpx-vp9", webmArgs);

        // 4. GIF -> 2-pass palettegen/paletteuse
        var gifArgs = ScreenRecordingArgumentBuilder.BuildGifPaletteConvertArguments("tmp.mp4", "out.gif", 15, RecordingQualityPreset.Balanced);
        Assert.Contains(gifArgs, a => a.Contains("palettegen", StringComparison.Ordinal) && a.Contains("paletteuse", StringComparison.Ordinal));

        // 5. Lossless A/V Mux
        var muxArgs = ScreenRecordingArgumentBuilder.BuildAudioMuxArguments("tmp.mp4", "tmp.pcm", RecordingOutputFormat.Mp4, "final.mp4");
        Assert.Contains("-c:v", muxArgs);
        Assert.Contains("copy", muxArgs);
        Assert.Contains("aac", muxArgs);

        // 6. 120 FPS gate: requires >= 120 Hz monitor AND hardware encoder AND MP4
        var mon60 = new MonitorInfo { RefreshRateHz = 60 };
        var mon144 = new MonitorInfo { RefreshRateHz = 144 };
        var cpuOnly = new HardwareEncoderCapabilities(false, false, false, [], HardwareAccelerationMode.CpuOnly);
        Assert.False(ScreenRecordingArgumentBuilder.CanEnable120Fps(mon60, nvencCaps, RecordingOutputFormat.Mp4));
        Assert.False(ScreenRecordingArgumentBuilder.CanEnable120Fps(mon144, cpuOnly, RecordingOutputFormat.Mp4));
        Assert.False(ScreenRecordingArgumentBuilder.CanEnable120Fps(mon144, nvencCaps, RecordingOutputFormat.Gif));
        Assert.True(ScreenRecordingArgumentBuilder.CanEnable120Fps(mon144, nvencCaps, RecordingOutputFormat.Mp4));

        // 7. Low disk space safety guard
        Assert.True(ScreenRecordingArgumentBuilder.ShouldStopForLowDiskSpace(100L * 1024 * 1024));
        Assert.False(ScreenRecordingArgumentBuilder.ShouldStopForLowDiskSpace(2L * 1024 * 1024 * 1024));
    }

    // ==================== 6. SQLITE v2.5 IDEMPOTENT MIGRATIONS, OCR SEARCH, FAVORITES & RETENTION ====================

    [Fact]
    public async Task SqliteHistoryRepository_IdempotentV25Migrations_SupportsCaptureFiltersOcrSearchFavoritesAndRetention()
    {
        var factory = new SqliteConnectionFactory(_paths);

        // Simulate a legacy v2.4 DownloadHistory table WITHOUT CaptureKind, IsFavorite, or OcrText
        await using (var conn = await factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE DownloadHistory (
                    Id TEXT PRIMARY KEY,
                    Url TEXT NOT NULL,
                    MediaId TEXT,
                    NormalizedUrl TEXT,
                    Title TEXT NOT NULL,
                    Author TEXT NOT NULL DEFAULT '',
                    PlatformId TEXT NOT NULL,
                    PlatformName TEXT NOT NULL,
                    ThumbnailPath TEXT,
                    FilePath TEXT NOT NULL,
                    FileSizeBytes INTEGER NOT NULL DEFAULT 0,
                    Format TEXT NOT NULL DEFAULT '',
                    Resolution TEXT NOT NULL DEFAULT '',
                    DurationSeconds INTEGER,
                    DownloadedAtUtc TEXT NOT NULL,
                    MediaKind TEXT NOT NULL DEFAULT 'Video',
                    OperationType TEXT NOT NULL DEFAULT 'Download',
                    CollectionGroupId TEXT
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var repo = new SqliteHistoryRepository(factory);
        // Run InitializeAsync twice to prove strict idempotency
        await repo.InitializeAsync();
        await repo.InitializeAsync();

        var oldShot = new HistoryEntry
        {
            Id = "cap_old",
            Title = "Invoice Screen",
            PlatformId = "capture",
            PlatformName = "Capture",
            FilePath = Path.Combine(_tempDir, "old.png"),
            FileSizeBytes = 1024,
            Format = "PNG",
            Resolution = "1920x1080",
            DownloadedAtUtc = DateTime.UtcNow.AddDays(-45),
            MediaKind = MediaKind.Image,
            OperationType = HistoryOperationType.Capture,
            CaptureKind = CaptureKind.Screenshot,
            IsFavorite = false,
            OcrText = "Order #98765 Total $49.90"
        };
        var favOldShot = new HistoryEntry
        {
            Id = "cap_fav_old",
            Title = "Pinned Spec",
            PlatformId = "capture",
            PlatformName = "Capture",
            FilePath = Path.Combine(_tempDir, "fav.png"),
            FileSizeBytes = 2048,
            Format = "PNG",
            Resolution = "1280x720",
            DownloadedAtUtc = DateTime.UtcNow.AddDays(-60),
            MediaKind = MediaKind.Image,
            OperationType = HistoryOperationType.Capture,
            CaptureKind = CaptureKind.Screenshot,
            IsFavorite = true
        };
        var rec = new HistoryEntry
        {
            Id = "cap_rec",
            Title = "Demo Clip",
            PlatformId = "capture",
            PlatformName = "Capture",
            FilePath = Path.Combine(_tempDir, "demo.mp4"),
            FileSizeBytes = 80000,
            Format = "MP4",
            Resolution = "1280x720",
            DurationSeconds = 12,
            DownloadedAtUtc = DateTime.UtcNow,
            MediaKind = MediaKind.Video,
            OperationType = HistoryOperationType.Capture,
            CaptureKind = CaptureKind.ScreenRecording
        };

        await repo.AddAsync(oldShot);
        await repo.AddAsync(favOldShot);
        await repo.AddAsync(rec);

        // Search by OCR text
        var ocrMatches = await repo.QueryCapturesFilteredAsync(search: "Order #98765");
        Assert.Single(ocrMatches);
        Assert.Equal("cap_old", ocrMatches[0].Id);

        // Filter by CaptureKind
        var recMatches = await repo.QueryCapturesFilteredAsync(operationType: HistoryOperationType.Capture, captureKind: CaptureKind.ScreenRecording);
        Assert.Single(recMatches);
        Assert.Equal("cap_rec", recMatches[0].Id);

        // Toggle favorite & query Favorites
        await repo.SetFavoriteAsync("cap_rec", true);
        var favs = await repo.QueryCapturesFilteredAsync(favoritesOnly: true);
        Assert.Equal(2, favs.Count);

        // Retention policy cleanup (> 30 days) deletes old non-favorite capture but preserves favorites & recent captures!
        var deleted = await repo.DeleteCapturesOlderThanAsync(DateTime.UtcNow.AddDays(-30), preserveFavorites: true);
        Assert.Equal(1, deleted);

        var remaining = await repo.QueryCapturesFilteredAsync();
        Assert.Equal(2, remaining.Count);
        Assert.Contains(remaining, e => e.Id == "cap_fav_old");
        Assert.Contains(remaining, e => e.Id == "cap_rec");
    }

    // ==================== 7. 3-LANGUAGE LOCALIZATION EXACT PARITY CHECK ====================

    [Fact]
    public void LocalizationDictionaries_V25_HaveExactParityAcrossAllThreeLanguages()
    {
        var repoRoot = FindRepoRoot();
        var locDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App", "Resources", "Localization");
        var ptKeys = LoadResourceKeys(Path.Combine(locDir, "Strings.pt-BR.xaml"));
        var enKeys = LoadResourceKeys(Path.Combine(locDir, "Strings.en-US.xaml"));
        var esKeys = LoadResourceKeys(Path.Combine(locDir, "Strings.es-ES.xaml"));

        Assert.Equal(ptKeys.Count, ptKeys.Distinct().Count());
        Assert.Equal(enKeys.Count, enKeys.Distinct().Count());
        Assert.Equal(esKeys.Count, esKeys.Distinct().Count());

        var ptSet = ptKeys.ToHashSet(StringComparer.Ordinal);
        var enSet = enKeys.ToHashSet(StringComparer.Ordinal);
        var esSet = esKeys.ToHashSet(StringComparer.Ordinal);

        Assert.True(ptSet.SetEquals(enSet), $"pt-BR vs en-US mismatch: +{string.Join(",", ptSet.Except(enSet))} / -{string.Join(",", enSet.Except(ptSet))}");
        Assert.True(ptSet.SetEquals(esSet), $"pt-BR vs es-ES mismatch: +{string.Join(",", ptSet.Except(esSet))} / -{string.Join(",", esSet.Except(ptSet))}");

        // Verify core v2.5 capture keys exist
        Assert.Contains("Settings_TabCapture", ptSet);
        Assert.Contains("Capture_PrintScreenConflictBanner", ptSet);
        Assert.Contains("Capture_RecSettingsTitle", ptSet);
        Assert.Contains("History_FilterScreenshots", ptSet);
        Assert.Contains("Tools_CapBeautifulTitle", ptSet);
        Assert.Contains("Capture_ActionCopyTip", ptSet);
        Assert.Contains("Capture_ActionSaveAsTip", ptSet);
        Assert.Contains("Capture_SaveAsDialogTitle", ptSet);
        Assert.Contains("Capture_CopiedAndSavedNotice", ptSet);
    }

    // ==================== 8. COPY AUTO-SAVE & SAVE-AS OUTPUT POLICY ====================

    [Fact]
    public void CaptureOutputPolicy_CopyAlwaysAutoSavesToDefaultFolder_AndSaveAsTargetsCustomPath()
    {
        var defaultSettings = CaptureSettings.CreateDefault();
        Assert.False(defaultSettings.AutoSaveCapture);

        // 1. Clicking Copy MUST copy to clipboard AND auto-save to the default captures folder even when AutoSaveCapture is false
        var copyPlan = CaptureOutputPolicy.ResolvePlan(CaptureActionIntent.Copy, defaultSettings);
        Assert.True(copyPlan.ShouldCopyToClipboard);
        Assert.True(copyPlan.ShouldSave);
        Assert.Equal(CaptureSaveTarget.DefaultDirectory, copyPlan.SaveTarget);

        // 2. Clicking Save MUST target a user-selected custom file path (Save As), never silently default directory
        var saveAsPlan = CaptureOutputPolicy.ResolvePlan(CaptureActionIntent.SaveAs, defaultSettings);
        Assert.True(saveAsPlan.ShouldSave);
        Assert.Equal(CaptureSaveTarget.CustomFilePath, saveAsPlan.SaveTarget);
        Assert.True(saveAsPlan.ShouldCopyToClipboard);

        // Respects AutoCopyCaptureToClipboard = false on Save As
        var noAutoCopySettings = CaptureSettings.CreateDefault();
        noAutoCopySettings.AutoCopyCaptureToClipboard = false;
        noAutoCopySettings.AutoSaveCapture = true;
        var saveAsNoCopyPlan = CaptureOutputPolicy.ResolvePlan(CaptureActionIntent.SaveAs, noAutoCopySettings);
        Assert.False(saveAsNoCopyPlan.ShouldCopyToClipboard);
        Assert.Equal(CaptureSaveTarget.CustomFilePath, saveAsNoCopyPlan.SaveTarget);

        // 3. Fast-path AutoCopyAndSave still auto-saves to DefaultDirectory (never pops up Save As dialog)
        var fastAutoSave = CaptureSettings.CreateDefault();
        fastAutoSave.CapturePostAction = CapturePostAction.AutoCopyAndSave;
        var fastAutoSavePlan = CaptureOutputPolicy.ResolvePlan(CaptureActionIntent.AutoPostAction, fastAutoSave);
        Assert.True(fastAutoSavePlan.ShouldCopyToClipboard);
        Assert.Equal(CaptureSaveTarget.DefaultDirectory, fastAutoSavePlan.SaveTarget);

        // 4. Fast-path AutoCopyOnly without AutoSaveCapture only copies
        var fastCopyOnly = CaptureSettings.CreateDefault();
        fastCopyOnly.CapturePostAction = CapturePostAction.AutoCopyOnly;
        var fastCopyOnlyPlan = CaptureOutputPolicy.ResolvePlan(CaptureActionIntent.AutoPostAction, fastCopyOnly);
        Assert.True(fastCopyOnlyPlan.ShouldCopyToClipboard);
        Assert.Equal(CaptureSaveTarget.None, fastCopyOnlyPlan.SaveTarget);
    }

    [Fact]
    public async Task AnnotationRenderer_RenderAndSaveToFileAsync_SavesToCustomFolderAndMatchesExtensionFormat()
    {
        var source = CreateTestBuffer(120, 80, (x, y) => ((byte)(x * 2), (byte)(y * 3), 180));
        var renderer = new AnnotationRenderer(new BeautifulScreenshotService());
        var customFolder = Path.Combine(_tempDir, "custom_client_folder", "nested");
        var jpegTarget = Path.Combine(customFolder, "my_capture.jpg");
        var webpTarget = Path.Combine(customFolder, "my_capture.webp");

        var pngRequest = new CaptureExportRequest
        {
            Format = CaptureOutputFormat.Png,
            Quality = 90,
            StripMetadata = true
        };

        // Even when request default format is PNG, choosing .jpg in Save As encodes real JPEG bytes
        var jpgResult = await renderer.RenderAndSaveToFileAsync(source, pngRequest, jpegTarget);
        Assert.True(jpgResult.Success);
        Assert.Equal(Path.GetFullPath(jpegTarget), jpgResult.OutputFilePath);
        Assert.Equal("jpg", jpgResult.Extension);
        Assert.True(File.Exists(jpegTarget));
        Assert.Equal("jpg", PreviewFileState.DetectCaptureImageExtension(await File.ReadAllBytesAsync(jpegTarget)));

        // Choosing .webp in Save As encodes real WebP bytes
        var webpResult = await renderer.RenderAndSaveToFileAsync(source, pngRequest, webpTarget);
        Assert.True(webpResult.Success);
        Assert.Equal(Path.GetFullPath(webpTarget), webpResult.OutputFilePath);
        Assert.Equal("webp", webpResult.Extension);
        Assert.True(File.Exists(webpTarget));
        Assert.Equal("webp", PreviewFileState.DetectCaptureImageExtension(await File.ReadAllBytesAsync(webpTarget)));

        // Filter index helper aligns with configured preferred format
        var filterPng = CaptureFilenameHelper.BuildImageSaveFilter(CaptureOutputFormat.Png, out var pngIdx);
        var filterJpg = CaptureFilenameHelper.BuildImageSaveFilter(CaptureOutputFormat.Jpg, out var jpgIdx);
        var filterWebp = CaptureFilenameHelper.BuildImageSaveFilter(CaptureOutputFormat.WebP, out var webpIdx);
        Assert.Contains("*.png", filterPng);
        Assert.Equal(filterPng, filterJpg);
        Assert.Equal(filterPng, filterWebp);
        Assert.Equal(1, pngIdx);
        Assert.Equal(2, jpgIdx);
        Assert.Equal(3, webpIdx);
    }

    private static List<string> LoadResourceKeys(string xamlPath)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Load(xamlPath);
        return doc.Root!
            .Elements()
            .Select(el => el.Attribute(x + "Key")?.Value)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k!)
            .ToList();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "UniversalVideoDownloader.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
