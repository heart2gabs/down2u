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
        var baseW = source.Width + padX * 2;
        var baseH = source.Height + padY * 2;
        var (canvasW, canvasH) = ComputeCanvasDimensions(baseW, baseH, preset.AspectRatio);

        // Guard against extreme canvas allocations
        canvasW = Math.Clamp(canvasW, source.Width, 8192);
        canvasH = Math.Clamp(canvasH, source.Height, 8192);

        var bgPixels = GenerateBackdropBgra(canvasW, canvasH, preset);
        using var canvas = new MagickImage();
        canvas.ReadPixels(bgPixels, new PixelReadSettings((uint)canvasW, (uint)canvasH, StorageType.Char, PixelMapping.BGRA));

        using var fg = AnnotationRenderer.CreateMagickImageFromBgra(source);
        fg.Alpha(AlphaAction.Set);

        var cornerRadius = Math.Clamp(preset.CornerRadius, 0, Math.Min(source.Width, source.Height) / 3);
        if (cornerRadius > 0)
        {
            ApplyRoundedCornersMask(fg, cornerRadius);
        }

        var placeX = (canvasW - source.Width) / 2;
        var placeY = (canvasH - source.Height) / 2;

        // Soft drop shadow
        if (preset.ShadowBlur > 0 && preset.ShadowOpacity > 0.01)
        {
            var shadowBlur = Math.Clamp(preset.ShadowBlur, 2, 80);
            var shadowAlpha = (byte)Math.Clamp((int)Math.Round(255 * Math.Clamp(preset.ShadowOpacity, 0.0, 0.95)), 0, 240);
            var margin = shadowBlur * 2;
            var sw = source.Width + margin * 2;
            var sh = source.Height + margin * 2;

            using var shadowLayer = new MagickImage(MagickColors.Transparent, (uint)sw, (uint)sh);
            new Drawables()
                .FillColor(new MagickColor(0, 0, 0, shadowAlpha))
                .StrokeColor(MagickColors.Transparent)
                .RoundRectangle(margin, margin, margin + source.Width - 1, margin + source.Height - 1, cornerRadius, cornerRadius)
                .Draw(shadowLayer);
            shadowLayer.GaussianBlur(0, shadowBlur * 0.55);

            var shadowX = placeX - margin;
            var shadowY = placeY - margin + Math.Clamp(preset.ShadowOffsetY, -64, 64);
            canvas.Composite(shadowLayer, shadowX, shadowY, CompositeOperator.Over);
        }

        // Composite rounded screenshot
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
                .RoundRectangle(placeX, placeY, placeX + source.Width - 1, placeY + source.Height - 1, cornerRadius, cornerRadius)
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
