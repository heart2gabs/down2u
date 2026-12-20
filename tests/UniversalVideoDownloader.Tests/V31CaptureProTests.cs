using System.IO;
using System.Security.Cryptography;
using System.Xml.Linq;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Capture;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using Xunit;

namespace UniversalVideoDownloader.Tests;

public sealed class V31CaptureProTests
{
    private static CaptureImageBuffer CreateSolidBuffer(int w, int h, byte r, byte g, byte b)
    {
        var stride = w * 4;
        var px = new byte[stride * h];
        for (var i = 0; i < px.Length; i += 4)
        {
            px[i] = b;
            px[i + 1] = g;
            px[i + 2] = r;
            px[i + 3] = 255;
        }
        return new CaptureImageBuffer
        {
            Width = w,
            Height = h,
            Stride = stride,
            BgraPixels = px,
            ScreenRegion = new CaptureRegion(0, 0, w, h),
            BackendUsed = "Test"
        };
    }

    private static (byte R, byte G, byte B) ReadRgb(CaptureImageBuffer buf, int x, int y)
    {
        var off = y * buf.Stride + x * 4;
        return (buf.BgraPixels[off + 2], buf.BgraPixels[off + 1], buf.BgraPixels[off]);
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
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public void AnnotationDocument_BatchEditCollapsesDragIntoSingleUndoStep_AndSupportsResizeAndStyleUpdate()
    {
        var doc = new AnnotationDocument();
        var item = new AnnotationItem
        {
            Tool = AnnotationToolType.Rectangle,
            StartX = 10,
            StartY = 20,
            EndX = 110,
            EndY = 80,
            ColorHex = "#FF4D4F",
            StrokeThickness = 3
        };
        doc.Add(item);

        // Simulate 15 mousemove deltas inside a single drag batch
        doc.BeginBatchEdit();
        for (var i = 0; i < 15; i++)
            doc.Move(item.Id, 2, 1);
        doc.CommitBatchEdit();

        var moved = doc.FindById(item.Id)!;
        Assert.Equal(40, moved.StartX);
        Assert.Equal(35, moved.StartY);

        // A single Undo must revert the entire drag cleanly
        Assert.True(doc.Undo());
        var undone = doc.FindById(item.Id)!;
        Assert.Equal(10, undone.StartX);
        Assert.Equal(20, undone.StartY);

        // Resize and live style update
        doc.Resize(item.Id, 15, 25, 160, 120);
        doc.ApplyStyle(item.Id, colorHex: "#22C55E", strokeThickness: 6, fillShape: true, textBackgroundPill: true);
        var updated = doc.FindById(item.Id)!;
        Assert.Equal(160, updated.EndX);
        Assert.Equal(120, updated.EndY);
        Assert.Equal("#22C55E", updated.ColorHex);
        Assert.Equal(6, updated.StrokeThickness);
        Assert.True(updated.FillShape);
    }

    [Fact]
    public void AnnotationRenderer_SpotlightDimsOutsideAndPreservesInside_AndRendersCalloutAndFilledShape()
    {
        var src = CreateSolidBuffer(200, 120, r: 220, g: 220, b: 220);
        var renderer = new AnnotationRenderer(new BeautifulScreenshotService());

        var req = new CaptureExportRequest
        {
            Format = CaptureOutputFormat.Png,
            Annotations =
            [
                new AnnotationItem
                {
                    Tool = AnnotationToolType.Spotlight,
                    StartX = 60,
                    StartY = 30,
                    EndX = 140,
                    EndY = 90,
                    SpotlightDimOpacity = 0.65
                },
                new AnnotationItem
                {
                    Tool = AnnotationToolType.Rectangle,
                    StartX = 70,
                    StartY = 40,
                    EndX = 100,
                    EndY = 70,
                    ColorHex = "#EF4444",
                    FillShape = true,
                    FillOpacity = 0.85,
                    StrokeThickness = 2
                },
                new AnnotationItem
                {
                    Tool = AnnotationToolType.Callout,
                    StartX = 150,
                    StartY = 20,
                    EndX = 115,
                    EndY = 55,
                    Text = "Check",
                    ColorHex = "#3B82F6",
                    FontSize = 14
                }
            ]
        };

        var rendered = renderer.RenderToBuffer(src, req, includeBeautifulPreset: false);
        Assert.NotNull(rendered);

        // Outside spotlight (top-left corner) must be significantly dimmed
        var outside = ReadRgb(rendered!, 10, 10);
        Assert.True(outside.R < 110, $"Expected dimmed pixel outside spotlight, got R={outside.R}");

        // Inside spotlight (right of red rect x=100, above blue callout bubble y=55) must stay bright (~220)
        var inside = ReadRgb(rendered!, 125, 42);
        Assert.True(inside.R > 200, $"Expected preserved bright pixel inside spotlight, got R={inside.R}");

        // Inside filled red rectangle must be reddish
        var filled = ReadRgb(rendered!, 85, 55);
        Assert.True(filled.R > filled.G + 80, $"Expected reddish fill pixel, got ({filled.R},{filled.G},{filled.B})");

        // Inside blue callout bubble (EndX=115, EndY=55) must be bluish
        var calloutPx = ReadRgb(rendered!, 125, 75);
        Assert.True(calloutPx.B > calloutPx.R + 100, $"Expected bluish callout pixel, got ({calloutPx.R},{calloutPx.G},{calloutPx.B})");
    }

    [Fact]
    public void BeautifulScreenshotService_SupportsMacOsWindows11FramesAndWatermark()
    {
        var src = CreateSolidBuffer(180, 100, r: 240, g: 240, b: 245);
        var svc = new BeautifulScreenshotService();

        var macPreset = new BeautifulScreenshotPreset
        {
            BackgroundType = BeautifulBackgroundType.Gradient,
            StartColorHex = "#1E293B",
            EndColorHex = "#312E81",
            GradientAngleDegrees = 45,
            PaddingX = 24,
            PaddingY = 24,
            CornerRadius = 12,
            ShadowBlur = 10,
            WindowFrameStyle = BeautifulWindowFrameStyle.MacOs,
            WindowTitle = "down2u preview",
            WatermarkText = "@down2u"
        };

        var macOut = svc.ApplyPreset(src, macPreset);
        // Output height includes 36px macOS chrome titlebar + 2*24 padding
        Assert.Equal(180 + 48, macOut.Width);
        Assert.Equal(100 + 36 + 48, macOut.Height);

        var winPreset = macPreset with { WindowFrameStyle = BeautifulWindowFrameStyle.Windows11 };
        var winOut = svc.ApplyPreset(src, winPreset);
        Assert.Equal(180 + 48, winOut.Width);
        Assert.Equal(100 + 36 + 48, winOut.Height);
    }

    [Fact]
    public void ColorConverterHelper_FormatsCssRgbaTailwind_AndComputesWcag21Contrast()
    {
        var white = ColorConverterHelper.FromRgb(255, 255, 255);
        var black = ColorConverterHelper.FromRgb(0, 0, 0);
        var sky500 = ColorConverterHelper.FromRgb(14, 165, 233);

        Assert.Equal("rgba(14, 165, 233, 1)", ColorConverterHelper.Format(sky500, ColorFormatMode.CssRgba));
        Assert.Equal("sky-500", ColorConverterHelper.Format(sky500, ColorFormatMode.Tailwind));

        var ratio = ColorConverterHelper.ComputeWcagContrastRatio(white, black);
        Assert.InRange(ratio, 20.9, 21.1);
        Assert.Equal("AAA", ColorConverterHelper.FormatWcagGrade(ratio));
        Assert.Equal("AA", ColorConverterHelper.FormatWcagGrade(5.0));
        Assert.Equal("AA Large", ColorConverterHelper.FormatWcagGrade(3.2));
        Assert.Equal("Fail", ColorConverterHelper.FormatWcagGrade(1.8));
    }

    [Fact]
    public void OcrTextHelper_ExtractsUrlsAndJoinsWrappedLinesIntoParagraphs()
    {
        var sample = "Confira o repo em https://github.com/user/down2u,\n" +
                     "ou acesse www.example.com/docs.\n\n" +
                     "Segundo paragrafo\ncontinua aqui.";

        var urls = OcrTextHelper.ExtractUrls(sample);
        Assert.Contains("https://github.com/user/down2u", urls);
        Assert.Contains("https://www.example.com/docs", urls);

        var joined = OcrTextHelper.JoinLinesIntoParagraphs(sample);
        Assert.Contains("Segundo paragrafo continua aqui.", joined);
        Assert.Contains("\n\n", joined.Replace("\r\n", "\n"));
    }

    [Fact]
    public void ScrollingCaptureService_SuppressesStickyHeaderAndFooterDuringStitching()
    {
        // Build 2 synthetic 120x100 frames with:
        // - 20px sticky top navbar (identical RGB)
        // - 60px scrolling striped content shifted by 30px
        // - 20px sticky bottom footer (identical RGB)
        const int w = 120;
        const int h = 100;
        const int stickyTop = 20;
        const int stickyBottom = 20;
        const int shift = 30;

        CaptureImageBuffer BuildPageFrame(int scrollY)
        {
            var px = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    byte r, g, b;
                    if (y < stickyTop)
                    {
                        r = 30; g = 40; b = 55; // Fixed navbar
                    }
                    else if (y >= h - stickyBottom)
                    {
                        r = 22; g = 28; b = 36; // Fixed footer
                    }
                    else
                    {
                        var docY = (y - stickyTop) + scrollY;
                        r = (byte)((docY * 11 + x * 2) % 256);
                        g = (byte)((docY * 19 + 50) % 256);
                        b = (byte)((docY * 31 + 90) % 256);
                    }

                    var off = (y * w + x) * 4;
                    px[off] = b;
                    px[off + 1] = g;
                    px[off + 2] = r;
                    px[off + 3] = 255;
                }
            }
            return new CaptureImageBuffer
            {
                Width = w,
                Height = h,
                Stride = w * 4,
                BgraPixels = px,
                ScreenRegion = new CaptureRegion(0, 0, w, h)
            };
        }

        var f0 = BuildPageFrame(0);
        var f1 = BuildPageFrame(shift);

        var detected = ScrollingCaptureService.DetectStickyHeaderFooter([f0, f1]);
        Assert.Equal(stickyTop, detected.StickyTop);
        Assert.Equal(stickyBottom, detected.StickyBottom);

        var svc = new ScrollingCaptureService(null!, new DiagnosticsLogger(new AppPaths()));
        var stitched = svc.StitchFrames([f0, f1], maxTotalHeightPx: 4000, suppressStickyRegions: true);

        // Expected total height = 20 (stickyTop once) + 60 (f0 content) + 30 (new scrolled content) + 20 (stickyBottom once) = 130px!
        Assert.InRange(stitched.Height, 128, 132);
    }

    [Fact]
    public void ScreenRecordingArgumentBuilder_BuildsQuickTrimAndThumbnailArguments()
    {
        var copyArgs = ScreenRecordingArgumentBuilder.BuildQuickTrimArguments("in.mp4", "out.mp4", 1.5, 6.25, losslessCopy: true);
        Assert.Contains("-ss", copyArgs);
        Assert.Contains("-t", copyArgs);
        Assert.Contains("-c", copyArgs);
        Assert.Contains("copy", copyArgs);

        var reencodeArgs = ScreenRecordingArgumentBuilder.BuildQuickTrimArguments("in.mp4", "out.mp4", 0.5, 4.0, losslessCopy: false);
        Assert.Contains("libx264", reencodeArgs);

        var thumbArgs = ScreenRecordingArgumentBuilder.BuildThumbnailFrameArguments("in.mp4", "thumb.png");
        Assert.Contains("-frames:v", thumbArgs);
        Assert.Contains("1", thumbArgs);
    }

    [Fact]
    public void CaptureSettings_NormalizesNewV31HotkeysAndDefaults_AndAutomationsModuleIsCompletelyRemoved()
    {
        var defaults = CaptureSettings.CreateDefaultHotkeys();
        Assert.Equal(9, defaults.Count);
        Assert.Contains(defaults, h => h.Action == HotkeyAction.PauseResumeRecording);
        Assert.Contains(defaults, h => h.Action == HotkeyAction.PinClipboard);

        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App");
        var infraDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.Infrastructure");

        // Confirm Automations UI, VMs, and Infrastructure services are completely removed
        Assert.False(File.Exists(Path.Combine(appDir, "Views", "AutomationsView.xaml")));
        Assert.False(File.Exists(Path.Combine(appDir, "ViewModels", "AutomationsViewModel.cs")));
        Assert.False(File.Exists(Path.Combine(appDir, "ViewModels", "BookmarksViewModel.cs")));
        Assert.False(Directory.Exists(Path.Combine(infraDir, "Automation")));

        // Confirm Capture Hub & Click-to-Open Floating Preview exist and are wired
        Assert.True(File.Exists(Path.Combine(appDir, "Views", "CaptureHubView.xaml")));
        Assert.True(File.Exists(Path.Combine(appDir, "Views", "Capture", "QuickVideoTrimWindow.xaml")));
        Assert.True(File.Exists(Path.Combine(appDir, "Views", "Capture", "OcrResultWindow.xaml")));
        Assert.True(File.Exists(Path.Combine(appDir, "Views", "Capture", "KeystrokeOverlayWindow.xaml")));
        Assert.True(File.Exists(Path.Combine(appDir, "Views", "Capture", "LiveRecordingAnnotationWindow.xaml")));

        var floatingCs = File.ReadAllText(Path.Combine(appDir, "Views", "Capture", "FloatingPreviewWindow.xaml.cs"));
        Assert.Contains("OpenExternalRequested", floatingCs, StringComparison.Ordinal);
        var coordinatorCs = File.ReadAllText(Path.Combine(appDir, "Services", "CaptureCoordinatorService.cs"));
        Assert.Contains("OpenScreenshotInDefaultViewer", coordinatorCs, StringComparison.Ordinal);
    }

    [Fact]
    public void SidebarNavOrderHelper_NormalizesAndReordersAllSixPrimaryTabs()
    {
        var defaults = SidebarNavOrderHelper.CreateDefaultOrder();
        Assert.Equal(["home", "downloads", "history", "converter", "tools", "capture"], defaults);

        // Move capture above converter
        var movedAboveConverter = SidebarNavOrderHelper.Reorder(defaults, "capture", "converter", insertAfter: false);
        Assert.Equal(["home", "downloads", "history", "capture", "converter", "tools"], movedAboveConverter);

        // Move capture all the way above home
        var movedToTop = SidebarNavOrderHelper.Reorder(movedAboveConverter, "capture", "home", insertAfter: false);
        Assert.Equal(["capture", "home", "downloads", "history", "converter", "tools"], movedToTop);

        // Move home after tools
        var movedAfterTools = SidebarNavOrderHelper.Reorder(movedToTop, "home", "tools", insertAfter: true);
        Assert.Equal(["capture", "downloads", "history", "converter", "tools", "home"], movedAfterTools);

        // Normalize corrupted/partial/duplicate inputs safely
        var normalized = SidebarNavOrderHelper.NormalizeOrder(["CAPTURE", "unknown_tab", "capture", "home"]);
        Assert.Equal(["capture", "home", "downloads", "history", "converter", "tools"], normalized);
    }

    [Fact]
    public void CaptureHub_UsesUniformQuickActionsAsyncThumbnailsAndSidebarDragReorder()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App");

        var hubXaml = File.ReadAllText(Path.Combine(appDir, "Views", "CaptureHubView.xaml"));
        Assert.Contains("x:Name=\"QuickActionsGrid\" Columns=\"4\"", hubXaml, StringComparison.Ordinal);
        Assert.Contains("Source=\"{Binding ThumbnailBitmap}\"", hubXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Converter={StaticResource FilePathToImg}", hubXaml, StringComparison.Ordinal);
        Assert.Contains("LoadMoreCommand", hubXaml, StringComparison.Ordinal);

        var mainXaml = File.ReadAllText(Path.Combine(appDir, "MainWindow.xaml"));
        Assert.Contains("x:Name=\"PrimaryNavPanel\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"NavDropIndicator\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("PrimaryNav_OnDrop", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Style=\"{StaticResource GlyphIcon}\" FontSize=\"15\" Width=\"22\"", mainXaml, StringComparison.Ordinal);

        var controlStyles = File.ReadAllText(Path.Combine(appDir, "Themes", "ControlStyles.xaml"));
        Assert.Contains("Property=\"TextAlignment\" Value=\"Center\"", controlStyles, StringComparison.Ordinal);
        Assert.Contains("HorizontalAlignment=\"{TemplateBinding HorizontalContentAlignment}\"", controlStyles, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptureOverlay_HasQuickModeCaptureWindow_AndToolsTabOmitsCaptureCategory()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App");

        var overlayXaml = File.ReadAllText(Path.Combine(appDir, "Views", "Capture", "CaptureOverlayWindow.xaml"));
        Assert.Contains("x:Name=\"QuickModeFullscreenBtn\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"QuickModeWindowBtn\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"QuickModeWindow_OnClick\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("Capture_QuickModeWindow", overlayXaml, StringComparison.Ordinal);

        var overlayCs = File.ReadAllText(Path.Combine(appDir, "Views", "Capture", "CaptureOverlayWindow.xaml.cs"));
        Assert.Contains("CaptureOverlayOutcome.CaptureWindow", overlayCs, StringComparison.Ordinal);
        Assert.Contains("Capture_OverlayHintWindow", overlayCs, StringComparison.Ordinal);

        var coordinatorCs = File.ReadAllText(Path.Combine(appDir, "Services", "CaptureCoordinatorService.cs"));
        Assert.Contains("CaptureOverlayOutcome.CaptureWindow", coordinatorCs, StringComparison.Ordinal);

        // Tools tab no longer duplicates the Capture category or capture action launchers
        var toolsXaml = File.ReadAllText(Path.Combine(appDir, "Views", "ToolsView.xaml"));
        Assert.DoesNotContain("Tools_CategoryCapture", toolsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsFilterCapture", toolsXaml, StringComparison.Ordinal);

        var toolsVm = File.ReadAllText(Path.Combine(appDir, "ViewModels", "ToolsViewModel.cs"));
        Assert.DoesNotContain("cap_region", toolsVm, StringComparison.Ordinal);
        Assert.DoesNotContain("cap_record", toolsVm, StringComparison.Ordinal);
        Assert.DoesNotContain("cap_color", toolsVm, StringComparison.Ordinal);
        Assert.DoesNotContain("cap_ocr", toolsVm, StringComparison.Ordinal);
        Assert.DoesNotContain("cap_scroll", toolsVm, StringComparison.Ordinal);
        Assert.DoesNotContain("cap_delay", toolsVm, StringComparison.Ordinal);
        Assert.Contains("Id = \"beautiful_screenshot\"", toolsVm, StringComparison.Ordinal);

        var mainVm = File.ReadAllText(Path.Combine(appDir, "ViewModels", "MainViewModel.cs"));
        Assert.Contains("Tools.OpenToolById(\"beautiful_screenshot\", path)", mainVm, StringComparison.Ordinal);
        Assert.DoesNotContain("HandleToolsCaptureActionAsync", mainVm, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptureOverlayAndFloatingHuds_HaveEditCloseButtonAndCrispNonBlurredEffects()
    {
        var repoRoot = FindRepositoryRoot();
        var captureViewsDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App", "Views", "Capture");

        var overlayXamlPath = Path.Combine(captureViewsDir, "CaptureOverlayWindow.xaml");
        var overlayXaml = File.ReadAllText(overlayXamlPath);
        Assert.Contains("UseLayoutRounding=\"True\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("SnapsToDevicePixels=\"True\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("TextOptions.TextFormattingMode=\"Display\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("TextOptions.TextRenderingMode=\"ClearType\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("RenderOptions.ClearTypeHint=\"Enabled\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"EditModeTopBar\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"EditCloseBtn\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"DiscardAction_OnClick\"", overlayXaml, StringComparison.Ordinal);

        var overlayCs = File.ReadAllText(Path.Combine(captureViewsDir, "CaptureOverlayWindow.xaml.cs"));
        Assert.Contains("SnapDipToDevicePixelX", overlayCs, StringComparison.Ordinal);
        Assert.Contains("SnapDipToDevicePixelY", overlayCs, StringComparison.Ordinal);
        Assert.Contains("EditModeTopBar.Visibility = Visibility.Visible", overlayCs, StringComparison.Ordinal);

        // Every DropShadowEffect across floating capture HUD windows must live on an empty sibling shadow Border
        // (never on a Border that wraps interactive/text children, which causes WPF effect rasterization blur).
        string[] hudXamlFiles =
        [
            "CaptureOverlayWindow.xaml",
            "FloatingPreviewWindow.xaml",
            "RecordingHudWindow.xaml",
            "PinnedCaptureWindow.xaml",
            "ColorPickerOverlay.xaml",
            "KeystrokeOverlayWindow.xaml"
        ];

        foreach (var file in hudXamlFiles)
        {
            var doc = XDocument.Load(Path.Combine(captureViewsDir, file));
            var shadowElements = doc.Descendants().Where(e => e.Name.LocalName == "DropShadowEffect").ToList();
            Assert.NotEmpty(shadowElements);
            foreach (var shadow in shadowElements)
            {
                var effectProp = shadow.Parent;
                Assert.NotNull(effectProp);
                var hostBorder = effectProp!.Parent;
                Assert.NotNull(hostBorder);
                Assert.Equal("Border", hostBorder!.Name.LocalName);

                var nonEffectChildren = hostBorder.Elements()
                    .Where(c => c.Name.LocalName != "Border.Effect")
                    .ToList();
                Assert.True(
                    nonEffectChildren.Count == 0,
                    $"{file}: DropShadowEffect must not be applied directly to a content-bearing Border (found {nonEffectChildren.Count} child elements).");
            }
        }
    }

    [Fact]
    public async Task ScreenRecorderService_ResolvesVerifiedFfmpegPairDirectlyWithoutSpawningVersionChecks()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"d2u_v31_rec_resolve_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new AppPaths(Path.Combine(tempRoot, "appdata"));
            var logger = new DiagnosticsLogger(paths);
            var settings = new SettingsService(paths);
            await settings.LoadAsync();

            using var runner = new ProcessRunner();
            using var http = new HttpClient();
            var deps = new DependencyManager(paths, settings, runner, http, logger);
            var hw = new HardwareAccelerationDetector(runner, logger);
            var capture = new SimpleDesktopBoundsStub();
            using var wasapi = new WasapiAudioCaptureService(logger);

            // 1. Without verified pair, StartAsync must report Error_MissingFfmpeg
            var outDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(outDir);
            var sentinel = Path.Combine(outDir, "Clip.mp4");
            File.WriteAllText(sentinel, "existing");

            using (var recorder = new ScreenRecorderService(deps, hw, capture, wasapi, runner, logger))
            {
                var startedMissing = await recorder.StartAsync(new ScreenRecordingRequest
                {
                    Mode = CaptureMode.Region,
                    Region = new CaptureRegion(0, 0, 160, 120),
                    OutputDirectory = outDir,
                    FileNameTemplate = "Clip",
                    Format = RecordingOutputFormat.Mp4,
                    Fps = 24,
                    DuplicatePolicy = DuplicateFilePolicy.Skip
                });
                Assert.False(startedMissing);
                Assert.Equal("Error_MissingFfmpeg", recorder.LastStartErrorResourceKey);
            }

            // 2. With SHA-256 verified pair (non-executable dummy files), StartAsync resolves the pair directly
            // via TryResolveVerifiedFfmpegPair WITHOUT spawning ffmpeg -version / ffprobe -version, advancing
            // straight to duplicate policy check (Error_DuplicateFile).
            static void WriteVerifiedDummy(string path, string content)
            {
                File.WriteAllText(path, content);
                var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
                File.WriteAllText(path + ".sha256", hash);
            }

            WriteVerifiedDummy(Path.Combine(paths.ManagedToolsDirectory, "ffmpeg.exe"), "verified-dummy-ffmpeg");
            WriteVerifiedDummy(Path.Combine(paths.ManagedToolsDirectory, "ffprobe.exe"), "verified-dummy-ffprobe");

            using (var recorder = new ScreenRecorderService(deps, hw, capture, wasapi, runner, logger))
            {
                var startedVerified = await recorder.StartAsync(new ScreenRecordingRequest
                {
                    Mode = CaptureMode.Region,
                    Region = new CaptureRegion(0, 0, 160, 120),
                    OutputDirectory = outDir,
                    FileNameTemplate = "Clip",
                    Format = RecordingOutputFormat.Mp4,
                    Fps = 24,
                    DuplicatePolicy = DuplicateFilePolicy.Skip
                });
                Assert.False(startedVerified);
                Assert.Equal("Error_DuplicateFile", recorder.LastStartErrorResourceKey);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class SimpleDesktopBoundsStub : IScreenCaptureService
    {
        public IReadOnlyList<MonitorInfo> GetMonitors() =>
            [new MonitorInfo
            {
                DeviceName = "DISPLAY1",
                FriendlyName = "Primary",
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
        public Task<CaptureOperationResult> CaptureVirtualDesktopAsync(CancellationToken cancellationToken = default) => Task.FromResult(new CaptureOperationResult(false));
        public Task<CaptureOperationResult> CaptureMonitorAsync(MonitorInfo monitor, CancellationToken cancellationToken = default) => Task.FromResult(new CaptureOperationResult(false));
        public Task<CaptureOperationResult> CaptureRegionAsync(CaptureRegion region, CancellationToken cancellationToken = default) => Task.FromResult(new CaptureOperationResult(false));
        public Task<CaptureOperationResult> CaptureWindowAsync(long windowHandle, CancellationToken cancellationToken = default) => Task.FromResult(new CaptureOperationResult(false));
        public ColorSample? SamplePixelColor(int physicalX, int physicalY) => null;
    }
}
