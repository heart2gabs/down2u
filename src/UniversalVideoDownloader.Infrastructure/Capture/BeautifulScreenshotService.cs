using ImageMagick;
using ImageMagick.Drawing;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.Infrastructure.Capture;

/// <summary>
/// Transforms raw screenshots into polished presentation cards (Beautiful Screenshots) with
/// solid/gradient backdrops, customizable padding, aspect ratios (Auto, 16:9, 4:3, 1:1, 9:16),
/// anti-aliased rounded corners, subtle border highlights, and soft drop shadows — 100% offline.
/// </summary>
public sealed class BeautifulScreenshotService : IBeautifulScreenshotService
{
    private static readonly IReadOnlyList<BeautifulScreenshotPreset> BuiltInPresets =
    [
        new()
        {
            Id = "github_readme",
            Name = "GitHub / README",
            BackgroundType = BeautifulBackgroundType.Gradient,
            StartColorHex = "#1E293B",
            EndColorHex = "#312E81",
            GradientAngleDegrees = 135,
            PaddingX = 64,
            PaddingY = 56,
            CornerRadius = 16,
            ShadowBlur = 28,
            ShadowOffsetY = 14,
            ShadowOpacity = 0.45,
            AspectRatio = BeautifulAspectRatio.Auto,
            AddSubtleBorder = true,
            BorderColorHex = "#38FFFFFF",
            IsBuiltIn = true
        },
        new()
        {
            Id = "documentation",
            Name = "Documentation",
            BackgroundType = BeautifulBackgroundType.Gradient,
            StartColorHex = "#E2E8F0",
            EndColorHex = "#C7D2FE",
            GradientAngleDegrees = 125,
            PaddingX = 56,
            PaddingY = 48,
            CornerRadius = 12,
            ShadowBlur = 22,
            ShadowOffsetY = 10,
            ShadowOpacity = 0.28,
            AspectRatio = BeautifulAspectRatio.Ratio4x3,
            AddSubtleBorder = true,
            BorderColorHex = "#50FFFFFF",
            IsBuiltIn = true
        },
        new()
        {
            Id = "down2u_signature",
            Name = "down2u Pastel (16:9)",
            BackgroundType = BeautifulBackgroundType.Gradient,
            StartColorHex = "#A7CCF7",
            EndColorHex = "#D7C8F9",
            GradientAngleDegrees = 135,
            PaddingX = 72,
            PaddingY = 64,
            CornerRadius = 18,
            ShadowBlur = 32,
            ShadowOffsetY = 16,
            ShadowOpacity = 0.35,
            AspectRatio = BeautifulAspectRatio.Ratio16x9,
            AddSubtleBorder = true,
            BorderColorHex = "#60FFFFFF",
            IsBuiltIn = true
        },
        new()
        {
            Id = "social_square",
            Name = "Social 1:1 (Sunset)",
            BackgroundType = BeautifulBackgroundType.Gradient,
            StartColorHex = "#FB7185",
            EndColorHex = "#F59E0B",
            GradientAngleDegrees = 135,
            PaddingX = 64,
            PaddingY = 64,
            CornerRadius = 18,
            ShadowBlur = 30,
            ShadowOffsetY = 14,
            ShadowOpacity = 0.38,
            AspectRatio = BeautifulAspectRatio.Ratio1x1,
            AddSubtleBorder = true,
            BorderColorHex = "#48FFFFFF",
            IsBuiltIn = true
        },
        new()
        {
            Id = "social_vertical",
            Name = "Stories / Reels (9:16)",
            BackgroundType = BeautifulBackgroundType.Gradient,
            StartColorHex = "#0EA5E9",
            EndColorHex = "#8B5CF6",
            GradientAngleDegrees = 160,
            PaddingX = 52,
            PaddingY = 96,
            CornerRadius = 20,
            ShadowBlur = 32,
            ShadowOffsetY = 16,
            ShadowOpacity = 0.42,
            AspectRatio = BeautifulAspectRatio.Ratio9x16,
            AddSubtleBorder = true,
            BorderColorHex = "#45FFFFFF",
            IsBuiltIn = true
        },
        new()
        {
            Id = "minimal_dark",
            Name = "Minimal Dark",
            BackgroundType = BeautifulBackgroundType.Solid,
            StartColorHex = "#161820",
            EndColorHex = "#161820",
            PaddingX = 56,
            PaddingY = 48,
            CornerRadius = 14,
            ShadowBlur = 24,
            ShadowOffsetY = 12,
            ShadowOpacity = 0.50,
            AspectRatio = BeautifulAspectRatio.Auto,
            AddSubtleBorder = true,
            BorderColorHex = "#24CBD8F5",
            IsBuiltIn = true
        }
    ];

    public BeautifulScreenshotService()
    {
        LocalImageProcessingService.EnsureResourceLimitsConfigured();
    }

    public IReadOnlyList<BeautifulScreenshotPreset> GetBuiltInPresets() => BuiltInPresets;

    public CaptureImageBuffer ApplyPreset(CaptureImageBuffer source, BeautifulScreenshotPreset preset)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(preset);

        var padX = Math.Clamp(preset.PaddingX, 0, 512);
        var padY = Math.Clamp(preset.PaddingY, 0, 512);
        var titleBarH = preset.WindowFrameStyle == BeautifulWindowFrameStyle.None ? 0 : 36;
        var cardW = source.Width;
        var cardH = source.Height + titleBarH;

        var baseW = cardW + padX * 2;
        var baseH = cardH + padY * 2;
        var (canvasW, canvasH) = ComputeCanvasDimensions(baseW, baseH, preset.AspectRatio);

        // Guard against extreme canvas allocations
        canvasW = Math.Clamp(canvasW, cardW, 8192);
        canvasH = Math.Clamp(canvasH, cardH, 8192);

        using var canvas = CreateBackdropCanvas(canvasW, canvasH, preset);

        using var fg = BuildFramedForeground(source, preset.WindowFrameStyle, preset.WindowTitle, titleBarH);
        fg.Alpha(AlphaAction.Set);

        var cornerRadius = Math.Clamp(preset.CornerRadius, 0, Math.Min(cardW, cardH) / 3);
        if (cornerRadius > 0)
        {
            ApplyRoundedCornersMask(fg, cornerRadius);
        }

        var placeX = (canvasW - cardW) / 2;
        var placeY = (canvasH - cardH) / 2;

        // Soft drop shadow
        if (preset.ShadowBlur > 0 && preset.ShadowOpacity > 0.01)
        {
            var shadowBlur = Math.Clamp(preset.ShadowBlur, 2, 80);
            var shadowAlpha = (byte)Math.Clamp((int)Math.Round(255 * Math.Clamp(preset.ShadowOpacity, 0.0, 0.95)), 0, 240);
            var margin = shadowBlur * 2;
            var sw = cardW + margin * 2;
            var sh = cardH + margin * 2;

            using var shadowLayer = new MagickImage(MagickColors.Transparent, (uint)sw, (uint)sh);
            new Drawables()
                .FillColor(new MagickColor(0, 0, 0, shadowAlpha))
                .StrokeColor(MagickColors.Transparent)
                .RoundRectangle(margin, margin, margin + cardW - 1, margin + cardH - 1, cornerRadius, cornerRadius)
                .Draw(shadowLayer);
            shadowLayer.GaussianBlur(0, shadowBlur * 0.55);

            var shadowX = placeX - margin;
            var shadowY = placeY - margin + Math.Clamp(preset.ShadowOffsetY, -64, 64);
            canvas.Composite(shadowLayer, shadowX, shadowY, CompositeOperator.Over);
        }

        // Composite rounded screenshot card
        canvas.Composite(fg, placeX, placeY, CompositeOperator.Over);

        // Optional subtle glass border highlight
        if (preset.AddSubtleBorder)
        {
            ColorConverterHelper.TryParseHex(preset.BorderColorHex, out var br, out var bg, out var bb, out var ba);
            if (ba == 0) ba = 70;
            new Drawables()
                .StrokeColor(new MagickColor(br, bg, bb, ba))
                .FillColor(MagickColors.Transparent)
                .StrokeWidth(1.25)
                .EnableStrokeAntialias()
                .RoundRectangle(placeX, placeY, placeX + cardW - 1, placeY + cardH - 1, cornerRadius, cornerRadius)
                .Draw(canvas);
        }

        // Optional bottom-right subtle watermark text
        if (!string.IsNullOrWhiteSpace(preset.WatermarkText))
        {
            var wm = preset.WatermarkText.Trim();
            var fontSize = Math.Clamp(Math.Min(canvasW, canvasH) * 0.024, 12.0, 22.0);
            var wmX = Math.Max(16, canvasW - 22);
            var wmY = Math.Max(20, canvasH - 16);

            new Drawables()
                .Font("Segoe UI")
                .FontPointSize(fontSize)
                .TextAlignment(TextAlignment.Right)
                .FillColor(new MagickColor(0, 0, 0, 110))
                .StrokeColor(MagickColors.Transparent)
                .Text(wmX + 1, wmY + 1, wm)
                .FillColor(new MagickColor(255, 255, 255, 165))
                .Text(wmX, wmY, wm)
                .Draw(canvas);
        }

        return AnnotationRenderer.ExtractBgraBuffer(
            canvas,
            new CaptureRegion(0, 0, canvasW, canvasH),
            source.BackendUsed);
    }

    public async Task<CaptureExportResult> ApplyPresetToFileAsync(
        string inputFilePath,
        BeautifulScreenshotPreset preset,
        CaptureOutputFormat format,
        int quality,
        bool stripMetadata,
        string outputDirectory,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
        CancellationToken cancellationToken = default)
    {
        if (!LocalImageProcessingService.IsAllowedLocalImagePath(inputFilePath))
        {
            return new CaptureExportResult(false, [], 0, 0, CaptureFilenameHelper.GetImageExtension(format), ErrorResourceKey: "Error_FileNotFound");
        }

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var fs = new FileStream(Path.GetFullPath(inputFilePath), FileMode.Open, FileAccess.Read, FileShare.Read);
                using var srcImg = new MagickImage();
                srcImg.Read(fs);
                srcImg.AutoOrient();
                srcImg.Alpha(AlphaAction.Set);

                var srcBuffer = AnnotationRenderer.ExtractBgraBuffer(
                    srcImg,
                    new CaptureRegion(0, 0, (int)srcImg.Width, (int)srcImg.Height),
                    "File");

                var framed = ApplyPreset(srcBuffer, preset);
                using var outImg = AnnotationRenderer.CreateMagickImageFromBgra(framed);
                if (format == CaptureOutputFormat.Jpg)
                {
                    outImg.BackgroundColor = MagickColors.White;
                    outImg.Alpha(AlphaAction.Remove);
                }

                if (stripMetadata)
                    outImg.Strip();

                var ext = CaptureFilenameHelper.GetImageExtension(format);
                outImg.Quality = (uint)Math.Clamp(quality, 10, 100);
                outImg.Format = format switch
                {
                    CaptureOutputFormat.Jpg => MagickFormat.Jpg,
                    CaptureOutputFormat.WebP => MagickFormat.WebP,
                    _ => MagickFormat.Png
                };

                var bytes = outImg.ToByteArray();
                var dir = string.IsNullOrWhiteSpace(outputDirectory)
                    ? Path.GetDirectoryName(Path.GetFullPath(inputFilePath)) ?? AppSettings.GetDefaultCapturesFolder()
                    : Path.GetFullPath(outputDirectory);
                Directory.CreateDirectory(dir);

                var stem = Path.GetFileNameWithoutExtension(inputFilePath);
                var (finalPath, skipped) = FilenameSanitizer.ResolveUniqueFilePath(dir, $"{stem}_beautiful", ext, duplicatePolicy);
                if (!skipped)
                {
                    var tempPath = finalPath + ".tmp";
                    File.WriteAllBytes(tempPath, bytes);
                    File.Move(tempPath, finalPath, overwrite: true);
                }

                return new CaptureExportResult(
                    Success: true,
                    EncodedBytes: bytes,
                    OutputWidth: (int)outImg.Width,
                    OutputHeight: (int)outImg.Height,
                    Extension: ext,
                    OutputFilePath: finalPath);
            }
            catch (Exception ex)
            {
                return new CaptureExportResult(
                    false,
                    [],
                    0,
                    0,
                    CaptureFilenameHelper.GetImageExtension(format),
                    ErrorResourceKey: "Error_ConversionFailure",
                    TechnicalDetails: ex.Message);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public static (int Width, int Height) ComputeCanvasDimensions(int baseWidth, int baseHeight, BeautifulAspectRatio ratio)
    {
        var targetRatio = ratio switch
        {
            BeautifulAspectRatio.Ratio16x9 => 16.0 / 9.0,
            BeautifulAspectRatio.Ratio4x3 => 4.0 / 3.0,
            BeautifulAspectRatio.Ratio1x1 => 1.0,
            BeautifulAspectRatio.Ratio9x16 => 9.0 / 16.0,
            _ => 0.0
        };

        if (targetRatio <= 0.0)
            return (baseWidth, baseHeight);

        var currentRatio = (double)baseWidth / Math.Max(1, baseHeight);
        if (currentRatio < targetRatio)
        {
            return ((int)Math.Ceiling(baseHeight * targetRatio), baseHeight);
        }

        return (baseWidth, (int)Math.Ceiling(baseWidth / targetRatio));
    }

    private static MagickImage CreateBackdropCanvas(int width, int height, BeautifulScreenshotPreset preset)
    {
        if (preset.BackgroundType == BeautifulBackgroundType.Image &&
            !string.IsNullOrWhiteSpace(preset.BackgroundImagePath) &&
            File.Exists(preset.BackgroundImagePath))
        {
            try
            {
                using var fs = new FileStream(Path.GetFullPath(preset.BackgroundImagePath), FileMode.Open, FileAccess.Read, FileShare.Read);
                var img = new MagickImage();
                img.Read(fs);
                img.AutoOrient();
                img.Alpha(AlphaAction.Set);
                var geo = new MagickGeometry((uint)width, (uint)height) { FillArea = true };
                img.Resize(geo);
                img.Crop((uint)width, (uint)height, Gravity.Center);
                img.ResetPage();
                return img;
            }
            catch
            {
                // Fallback gracefully to gradient/solid backdrop
            }
        }

        var bgPixels = GenerateBackdropBgra(width, height, preset);
        var canvas = new MagickImage();
        canvas.ReadPixels(bgPixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.BGRA));
        return canvas;
    }

    private static MagickImage BuildFramedForeground(
        CaptureImageBuffer source,
        BeautifulWindowFrameStyle frameStyle,
        string? windowTitle,
        int titleBarH)
    {
        if (frameStyle == BeautifulWindowFrameStyle.None || titleBarH <= 0)
            return AnnotationRenderer.CreateMagickImageFromBgra(source);

        var cardW = source.Width;
        var cardH = source.Height + titleBarH;
        var card = new MagickImage(new MagickColor(27, 30, 38, 255), (uint)cardW, (uint)cardH);
        card.Alpha(AlphaAction.Set);

        var barColor = frameStyle == BeautifulWindowFrameStyle.MacOs
            ? new MagickColor(30, 32, 40, 255)
            : new MagickColor(24, 27, 35, 255);

        var draw = new Drawables()
            .FillColor(barColor)
            .StrokeColor(MagickColors.Transparent)
            .Rectangle(0, 0, cardW - 1, titleBarH - 1)
            .StrokeColor(new MagickColor(255, 255, 255, 28))
            .StrokeWidth(1)
            .Line(0, titleBarH - 1, cardW - 1, titleBarH - 1)
            .EnableStrokeAntialias();

        if (frameStyle == BeautifulWindowFrameStyle.MacOs)
        {
            var cy = titleBarH / 2.0;
            draw.StrokeColor(MagickColors.Transparent)
                .FillColor(new MagickColor(255, 95, 86, 255)).Circle(20, cy, 26, cy)
                .FillColor(new MagickColor(255, 189, 46, 255)).Circle(40, cy, 46, cy)
                .FillColor(new MagickColor(39, 201, 63, 255)).Circle(60, cy, 66, cy);

            if (!string.IsNullOrWhiteSpace(windowTitle))
            {
                draw.Font("Segoe UI")
                    .FontPointSize(13)
                    .TextAlignment(TextAlignment.Center)
                    .FillColor(new MagickColor(203, 213, 225, 230))
                    .Text(cardW / 2.0, cy + 5, windowTitle.Trim());
            }
        }
        else if (frameStyle == BeautifulWindowFrameStyle.Windows11)
        {
            var cy = titleBarH / 2.0;
            var iconStroke = new MagickColor(203, 213, 225, 220);

            if (!string.IsNullOrWhiteSpace(windowTitle))
            {
                draw.Font("Segoe UI")
                    .FontPointSize(13)
                    .TextAlignment(TextAlignment.Left)
                    .FillColor(new MagickColor(203, 213, 225, 230))
                    .StrokeColor(MagickColors.Transparent)
                    .Text(16, cy + 5, windowTitle.Trim());
            }

            // Right-aligned Win11 minimize, maximize, close glyphs
            var closeX = cardW - 22;
            var maxX = cardW - 56;
            var minX = cardW - 90;
            draw.FillColor(MagickColors.Transparent)
                .StrokeColor(iconStroke)
                .StrokeWidth(1.4)
                .Line(minX - 5, cy, minX + 5, cy)
                .Rectangle(maxX - 5, cy - 5, maxX + 5, cy + 5)
                .Line(closeX - 5, cy - 5, closeX + 5, cy + 5)
                .Line(closeX + 5, cy - 5, closeX - 5, cy + 5);
        }

        draw.Draw(card);

        using var srcImg = AnnotationRenderer.CreateMagickImageFromBgra(source);
        srcImg.Alpha(AlphaAction.Set);
        card.Composite(srcImg, 0, titleBarH, CompositeOperator.Over);
        return card;
    }

    private static byte[] GenerateBackdropBgra(int width, int height, BeautifulScreenshotPreset preset)
    {
        if (!ColorConverterHelper.TryParseHex(preset.StartColorHex, out var sr, out var sg, out var sb, out _))
        {
            sr = 30; sg = 41; sb = 59;
        }

        if (preset.BackgroundType == BeautifulBackgroundType.Solid ||
            !ColorConverterHelper.TryParseHex(preset.EndColorHex, out var er, out var eg, out var eb, out _))
        {
            er = sr; eg = sg; eb = sb;
        }

        var pixels = new byte[width * height * 4];
        if (sr == er && sg == eg && sb == eb)
        {
            for (var i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = sb;
                pixels[i + 1] = sg;
                pixels[i + 2] = sr;
                pixels[i + 3] = 255;
            }
            return pixels;
        }

        var rad = preset.GradientAngleDegrees * Math.PI / 180.0;
        var dx = Math.Cos(rad);
        var dy = Math.Sin(rad);

        // Project all 4 corners to normalize gradient range [0..1]
        var corners = new[]
        {
            0.0,
            (width - 1) * dx,
            (height - 1) * dy,
            (width - 1) * dx + (height - 1) * dy
        };
        var minProj = corners.Min();
        var span = Math.Max(1e-6, corners.Max() - minProj);

        var dr = er - sr;
        var dg = eg - sg;
        var db = eb - sb;

        for (var y = 0; y < height; y++)
        {
            var rowBase = y * width * 4;
            var yProj = y * dy - minProj;
            for (var x = 0; x < width; x++)
            {
                var t = Math.Clamp((x * dx + yProj) / span, 0.0, 1.0);
                var off = rowBase + x * 4;
                pixels[off] = (byte)(sb + db * t);
                pixels[off + 1] = (byte)(sg + dg * t);
                pixels[off + 2] = (byte)(sr + dr * t);
                pixels[off + 3] = 255;
            }
        }

        return pixels;
    }

    private static void ApplyRoundedCornersMask(MagickImage image, int radius)
    {
        using var mask = new MagickImage(MagickColors.Transparent, image.Width, image.Height);
        new Drawables()
            .FillColor(MagickColors.White)
            .StrokeColor(MagickColors.Transparent)
            .EnableStrokeAntialias()
            .RoundRectangle(0, 0, image.Width - 1, image.Height - 1, radius, radius)
            .Draw(mask);

        image.Composite(mask, CompositeOperator.DstIn);
    }
}
