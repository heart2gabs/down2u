using ImageMagick;
using ImageMagick.Drawing;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.Infrastructure.Capture;

/// <summary>
/// Renders vector annotations (including Spotlight, Callout, filled shapes, text background pills)
/// and irreversible raster privacy redactions (Blur, Pixelate, Solid Redact) onto a flattened output
/// image (<c>PNG</c>, <c>JPG</c>, or <c>WebP</c>) via offline <c>Magick.NET-Q8</c>, guaranteeing zero
/// surviving original pixels, layers, or metadata under redacted zones.
/// </summary>
public sealed class AnnotationRenderer : IAnnotationRenderer
{
    private readonly IBeautifulScreenshotService _beautifulService;

    public AnnotationRenderer(IBeautifulScreenshotService beautifulService)
    {
        _beautifulService = beautifulService;
        LocalImageProcessingService.EnsureResourceLimitsConfigured();
    }

    public CaptureImageBuffer? RenderToBuffer(
        CaptureImageBuffer source,
        CaptureExportRequest request,
        bool includeBeautifulPreset = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);

        if (source.Width <= 0 || source.Height <= 0 || source.BgraPixels.Length < source.Width * source.Height * 4)
            return null;

        try
        {
            using var rendered = RenderEditedMagickImage(source, request, includeBeautifulPreset, out var screenRegion);
            return ExtractBgraBuffer(rendered, screenRegion, source.BackendUsed);
        }
        catch
        {
            return null;
        }
    }

    public CaptureExportResult RenderAndExport(CaptureImageBuffer source, CaptureExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);

        if (source.Width <= 0 || source.Height <= 0 || source.BgraPixels.Length < source.Width * source.Height * 4)
        {
            return new CaptureExportResult(false, [], 0, 0, CaptureFilenameHelper.GetImageExtension(request.Format), ErrorResourceKey: "Capture_ErrorInvalidRegion");
        }

        try
        {
            using var finalImage = RenderEditedMagickImage(source, request, includeBeautifulPreset: true, out _);

            // Flatten & strip metadata so exported file is strictly a single irreversible raster layer
            finalImage.Alpha(AlphaAction.Set);
            if (request.Format == CaptureOutputFormat.Jpg)
            {
                finalImage.BackgroundColor = MagickColors.White;
                finalImage.Alpha(AlphaAction.Remove);
            }

            if (request.StripMetadata)
            {
                finalImage.Strip();
            }

            var ext = CaptureFilenameHelper.GetImageExtension(request.Format);
            var quality = (uint)Math.Clamp(request.Quality, 10, 100);
            finalImage.Quality = quality;
            finalImage.Format = request.Format switch
            {
                CaptureOutputFormat.Jpg => MagickFormat.Jpg,
                CaptureOutputFormat.WebP => MagickFormat.WebP,
                _ => MagickFormat.Png
            };

            var encoded = finalImage.ToByteArray();
            return new CaptureExportResult(
                Success: true,
                EncodedBytes: encoded,
                OutputWidth: (int)finalImage.Width,
                OutputHeight: (int)finalImage.Height,
                Extension: ext);
        }
        catch (Exception ex)
        {
            return new CaptureExportResult(
                false,
                [],
                0,
                0,
                CaptureFilenameHelper.GetImageExtension(request.Format),
                ErrorResourceKey: "Error_ConversionFailure",
                TechnicalDetails: ex.Message);
        }
    }

    private MagickImage RenderEditedMagickImage(
        CaptureImageBuffer source,
        CaptureExportRequest request,
        bool includeBeautifulPreset,
        out CaptureRegion effectiveScreenRegion)
    {
        // 1. Apply non-destructive crop first (if requested)
        var workingBuffer = source;
        var offsetX = 0.0;
        var offsetY = 0.0;

        if (request.CropRegion is { IsEmpty: false } crop)
        {
            var cropped = WindowsGraphicsCaptureService.CropBuffer(source, crop);
            if (cropped is not null)
            {
                var normCrop = crop.Normalize().Intersect(new CaptureRegion(0, 0, source.Width, source.Height));
                offsetX = normCrop.X;
                offsetY = normCrop.Y;
                workingBuffer = cropped;
            }
        }

        effectiveScreenRegion = workingBuffer.ScreenRegion;
        var image = CreateMagickImageFromBgra(workingBuffer);
        try
        {
            // 2. Render combined Spotlight dim mask first (so multiple spotlights stay bright together and vector annotations stay crisp on top)
            if (request.Annotations is { Count: > 0 })
            {
                var spotlights = request.Annotations.Where(a => a.Tool == AnnotationToolType.Spotlight).ToList();
                if (spotlights.Count > 0)
                {
                    ApplyCombinedSpotlights(image, spotlights, offsetX, offsetY);
                }

                // 3. Render all remaining annotations in exact Z-order directly onto the raster image
                foreach (var item in request.Annotations)
                {
                    if (item.Tool == AnnotationToolType.Spotlight)
                        continue;
                    ApplyAnnotation(image, item, offsetX, offsetY);
                }
            }

            // 4. Optional Beautiful Screenshot framing
            if (includeBeautifulPreset && request.BeautifulPreset is not null)
            {
                var annotatedBuffer = ExtractBgraBuffer(image, workingBuffer.ScreenRegion, workingBuffer.BackendUsed);
                var framed = _beautifulService.ApplyPreset(annotatedBuffer, request.BeautifulPreset);
                var beautifiedImage = CreateMagickImageFromBgra(framed);
                image.Dispose();
                return beautifiedImage;
            }

            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public async Task<CaptureExportResult> RenderAndSaveAsync(
        CaptureImageBuffer source,
        CaptureExportRequest request,
        string outputDirectory,
        string fileNameBase,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rendered = RenderAndExport(source, request);
            if (!rendered.Success || rendered.EncodedBytes.Length == 0)
                return rendered;

            var dir = string.IsNullOrWhiteSpace(outputDirectory)
                ? AppSettings.GetDefaultCapturesFolder()
                : Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(dir);

            var (finalPath, skipped) = FilenameSanitizer.ResolveUniqueFilePath(
                dir,
                fileNameBase,
                rendered.Extension,
                duplicatePolicy);

            if (skipped)
                return rendered with { OutputFilePath = finalPath };

            var tempPath = finalPath + ".tmp";
            try
            {
                File.WriteAllBytes(tempPath, rendered.EncodedBytes);
                File.Move(tempPath, finalPath, overwrite: true);
                return rendered with { OutputFilePath = finalPath };
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                return rendered with
                {
                    Success = false,
                    ErrorResourceKey = "Error_PermissionDenied",
                    TechnicalDetails = ex.Message
                };
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CaptureExportResult> RenderAndSaveToFileAsync(
        CaptureImageBuffer source,
        CaptureExportRequest request,
        string destinationFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(destinationFilePath))
            {
                return new CaptureExportResult(
                    false,
                    [],
                    0,
                    0,
                    CaptureFilenameHelper.GetImageExtension(request.Format),
                    ErrorResourceKey: "Error_PermissionDenied");
            }

            var effectiveFormat = CaptureFilenameHelper.ResolveImageFormatFromFilePath(destinationFilePath, request.Format);
            var effectiveRequest = effectiveFormat == request.Format
                ? request
                : new CaptureExportRequest
                {
                    Format = effectiveFormat,
                    Quality = request.Quality,
                    StripMetadata = request.StripMetadata,
                    CropRegion = request.CropRegion,
                    Annotations = request.Annotations,
                    BeautifulPreset = request.BeautifulPreset
                };

            var rendered = RenderAndExport(source, effectiveRequest);
            if (!rendered.Success || rendered.EncodedBytes.Length == 0)
                return rendered;

            string finalPath;
            try
            {
                finalPath = Path.GetFullPath(destinationFilePath.Trim());
                if (string.IsNullOrWhiteSpace(Path.GetExtension(finalPath)))
                    finalPath += "." + rendered.Extension;

                var dir = Path.GetDirectoryName(finalPath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                return rendered with
                {
                    Success = false,
                    ErrorResourceKey = "Error_PermissionDenied",
                    TechnicalDetails = ex.Message
                };
            }

            var tempPath = finalPath + ".tmp";
            try
            {
                File.WriteAllBytes(tempPath, rendered.EncodedBytes);
                File.Move(tempPath, finalPath, overwrite: true);
                return rendered with { OutputFilePath = finalPath };
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                return rendered with
                {
                    Success = false,
                    ErrorResourceKey = "Error_PermissionDenied",
                    TechnicalDetails = ex.Message
                };
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static MagickImage CreateMagickImageFromBgra(CaptureImageBuffer buffer)
    {
        var readSettings = new PixelReadSettings((uint)buffer.Width, (uint)buffer.Height, StorageType.Char, PixelMapping.BGRA);
        var img = new MagickImage();
        img.ReadPixels(buffer.BgraPixels, readSettings);
        return img;
    }

    public static CaptureImageBuffer ExtractBgraBuffer(MagickImage image, CaptureRegion screenRegion, string backendUsed)
    {
        var w = (int)image.Width;
        var h = (int)image.Height;
        using var pixels = image.GetPixelsUnsafe();
        var bytes = pixels.ToByteArray(PixelMapping.BGRA) ?? new byte[w * h * 4];
        return new CaptureImageBuffer
        {
            Width = w,
            Height = h,
            Stride = w * 4,
            BgraPixels = bytes,
            ScreenRegion = screenRegion,
            BackendUsed = backendUsed
        };
    }

    private static void ApplyCombinedSpotlights(MagickImage image, IReadOnlyList<AnnotationItem> spotlights, double offsetX, double offsetY)
    {
        var w = (int)image.Width;
        var h = (int)image.Height;
        if (w <= 0 || h <= 0)
            return;

        var dimOpacity = Math.Clamp(spotlights.Max(s => s.SpotlightDimOpacity > 0 ? s.SpotlightDimOpacity : 0.62), 0.15, 0.90);
        var dimAlpha = (byte)Math.Round(dimOpacity * 255.0);

        using var dimLayer = new MagickImage(new MagickColor(9, 11, 16, dimAlpha), (uint)w, (uint)h);
        dimLayer.Alpha(AlphaAction.Set);

        // Punch transparent holes directly out of dimLayer for every spotlight rectangle
        using var punchMask = new MagickImage(MagickColors.Transparent, (uint)w, (uint)h);
        var boxes = new List<(CaptureRegion Box, AnnotationItem Item)>();
        foreach (var item in spotlights)
        {
            var box = ClampBoxToImage(image, item.StartX - offsetX, item.StartY - offsetY, item.EndX - offsetX, item.EndY - offsetY);
            if (box is null)
                continue;
            boxes.Add((box, item));
            new Drawables()
                .FillColor(MagickColors.White)
                .StrokeColor(MagickColors.Transparent)
                .EnableStrokeAntialias()
                .RoundRectangle(box.X, box.Y, box.Right - 1, box.Bottom - 1, 6, 6)
                .Draw(punchMask);
        }

        if (boxes.Count == 0)
            return;

        dimLayer.Composite(punchMask, CompositeOperator.DstOut);
        image.Composite(dimLayer, CompositeOperator.Over);

        // Subtle luminous rim around each spotlighted region
        foreach (var (box, item) in boxes)
        {
            var stroke = ParseColor(item.ColorHex, Math.Clamp(item.Opacity, 0.35, 1.0));
            new Drawables()
                .StrokeColor(stroke)
                .FillColor(MagickColors.Transparent)
                .StrokeWidth(Math.Clamp(item.StrokeThickness, 1.5, 8))
                .EnableStrokeAntialias()
                .RoundRectangle(box.X, box.Y, box.Right - 1, box.Bottom - 1, 6, 6)
                .Draw(image);
        }
    }

    private static void ApplyAnnotation(MagickImage image, AnnotationItem item, double offsetX, double offsetY)
    {
        var sx = item.StartX - offsetX;
        var sy = item.StartY - offsetY;
        var ex = item.EndX - offsetX;
        var ey = item.EndY - offsetY;

        switch (item.Tool)
        {
            case AnnotationToolType.Blur:
                ApplyIrreversibleBlur(image, sx, sy, ex, ey, item.BlurRadius);
                break;
            case AnnotationToolType.Pixelate:
                ApplyIrreversiblePixelate(image, sx, sy, ex, ey, item.PixelBlockSize);
                break;
            case AnnotationToolType.Redact:
                ApplyIrreversibleSolidRedact(image, sx, sy, ex, ey, item.ColorHex);
                break;
            case AnnotationToolType.Rectangle:
                DrawRectangle(image, sx, sy, ex, ey, item);
                break;
            case AnnotationToolType.Ellipse:
                DrawEllipse(image, sx, sy, ex, ey, item);
                break;
            case AnnotationToolType.Line:
                DrawLine(image, sx, sy, ex, ey, item);
                break;
            case AnnotationToolType.Arrow:
                DrawArrow(image, sx, sy, ex, ey, item);
                break;
            case AnnotationToolType.Freehand:
                DrawPolyline(image, item, offsetX, offsetY, isHighlighter: false);
                break;
            case AnnotationToolType.Highlighter:
                DrawPolyline(image, item, offsetX, offsetY, isHighlighter: true);
                break;
            case AnnotationToolType.StepNumber:
                DrawStepNumber(image, sx, sy, item);
                break;
            case AnnotationToolType.Text:
                DrawText(image, sx, sy, item);
                break;
            case AnnotationToolType.Callout:
                DrawCallout(image, sx, sy, ex, ey, item);
                break;
        }
    }

    private static CaptureRegion? ClampBoxToImage(MagickImage image, double x1, double y1, double x2, double y2)
    {
        var left = (int)Math.Floor(Math.Min(x1, x2));
        var top = (int)Math.Floor(Math.Min(y1, y2));
        var right = (int)Math.Ceiling(Math.Max(x1, x2));
        var bottom = (int)Math.Ceiling(Math.Max(y1, y2));

        var imgBounds = new CaptureRegion(0, 0, (int)image.Width, (int)image.Height);
        var clipped = new CaptureRegion(left, top, right - left, bottom - top).Intersect(imgBounds);
        return clipped.IsEmpty ? null : clipped;
    }

    /// <summary>
    /// Irreversible destructive Gaussian blur: downscales + blurs + upscales + blurs so original
    /// high-frequency pixel information (text/passwords/faces) cannot be deconvolved back.
    /// </summary>
    private static void ApplyIrreversibleBlur(MagickImage image, double x1, double y1, double x2, double y2, int blurRadius)
    {
        var box = ClampBoxToImage(image, x1, y1, x2, y2);
        if (box is null)
            return;

        var radius = Math.Clamp(blurRadius, 6, 48);
        using var patch = (MagickImage)image.CloneArea(new MagickGeometry(box.X, box.Y, (uint)box.Width, (uint)box.Height));

        var factor = Math.Max(4, radius / 2);
        var smallW = (uint)Math.Max(1, box.Width / factor);
        var smallH = (uint)Math.Max(1, box.Height / factor);
        patch.FilterType = FilterType.Box;
        patch.Resize(new MagickGeometry(smallW, smallH) { IgnoreAspectRatio = true });
        patch.FilterType = FilterType.Triangle;
        patch.Resize(new MagickGeometry((uint)box.Width, (uint)box.Height) { IgnoreAspectRatio = true });
        patch.GaussianBlur(0, Math.Max(4.0, radius * 0.55));
        patch.Alpha(AlphaAction.Opaque);

        image.Composite(patch, box.X, box.Y, CompositeOperator.Copy);
    }

    /// <summary>
    /// Irreversible mosaic pixelation: averages each block into a single uniform RGB color and
    /// replaces every pixel in the block identically, leaving zero residual original pixel variance.
    /// </summary>
    private static void ApplyIrreversiblePixelate(MagickImage image, double x1, double y1, double x2, double y2, int blockSize)
    {
        var box = ClampBoxToImage(image, x1, y1, x2, y2);
        if (box is null)
            return;

        var block = Math.Clamp(blockSize, 4, 64);
        using var pixels = image.GetPixelsUnsafe();
        var fullBytes = pixels.ToByteArray(box.X, box.Y, (uint)box.Width, (uint)box.Height, PixelMapping.BGRA);
        if (fullBytes is null)
            return;

        var stride = box.Width * 4;
        for (var by = 0; by < box.Height; by += block)
        {
            var bh = Math.Min(block, box.Height - by);
            for (var bx = 0; bx < box.Width; bx += block)
            {
                var bw = Math.Min(block, box.Width - bx);
                long sumB = 0, sumG = 0, sumR = 0;
                var count = bw * bh;

                for (var y = by; y < by + bh; y++)
                {
                    var rowOff = y * stride;
                    for (var x = bx; x < bx + bw; x++)
                    {
                        var off = rowOff + x * 4;
                        sumB += fullBytes[off];
                        sumG += fullBytes[off + 1];
                        sumR += fullBytes[off + 2];
                    }
                }

                var avgB = (byte)(sumB / count);
                var avgG = (byte)(sumG / count);
                var avgR = (byte)(sumR / count);

                for (var y = by; y < by + bh; y++)
                {
                    var rowOff = y * stride;
                    for (var x = bx; x < bx + bw; x++)
                    {
                        var off = rowOff + x * 4;
                        fullBytes[off] = avgB;
                        fullBytes[off + 1] = avgG;
                        fullBytes[off + 2] = avgR;
                        fullBytes[off + 3] = 255;
                    }
                }
            }
        }

        using var mosaicPatch = new MagickImage();
        mosaicPatch.ReadPixels(fullBytes, new PixelReadSettings((uint)box.Width, (uint)box.Height, StorageType.Char, PixelMapping.BGRA));
        image.Composite(mosaicPatch, box.X, box.Y, CompositeOperator.Copy);
    }

    private static void ApplyIrreversibleSolidRedact(MagickImage image, double x1, double y1, double x2, double y2, string colorHex)
    {
        var box = ClampBoxToImage(image, x1, y1, x2, y2);
        if (box is null)
            return;

        var color = ParseColor(colorHex, opacity: 1.0, forceOpaque: true);
        using var solidPatch = new MagickImage(color, (uint)box.Width, (uint)box.Height);
        image.Composite(solidPatch, box.X, box.Y, CompositeOperator.Copy);
    }

    private static void DrawRectangle(MagickImage image, double x1, double y1, double x2, double y2, AnnotationItem item)
    {
        var left = Math.Min(x1, x2);
        var top = Math.Min(y1, y2);
        var right = Math.Max(x1, x2);
        var bottom = Math.Max(y1, y2);
        if (right - left < 1 || bottom - top < 1)
            return;

        var stroke = ParseColor(item.ColorHex, item.Opacity);
        var fill = item.FillShape
            ? ParseColor(item.ColorHex, item.Opacity * Math.Clamp(item.FillOpacity, 0.08, 0.85))
            : MagickColors.Transparent;

        new Drawables()
            .StrokeColor(stroke)
            .FillColor(fill)
            .StrokeWidth(Math.Clamp(item.StrokeThickness, 1, 32))
            .EnableStrokeAntialias()
            .RoundRectangle(left, top, right, bottom, 4, 4)
            .Draw(image);
    }

    private static void DrawEllipse(MagickImage image, double x1, double y1, double x2, double y2, AnnotationItem item)
    {
        var cx = (x1 + x2) / 2.0;
        var cy = (y1 + y2) / 2.0;
        var rx = Math.Abs(x2 - x1) / 2.0;
        var ry = Math.Abs(y2 - y1) / 2.0;
        if (rx < 1 || ry < 1)
            return;

        var stroke = ParseColor(item.ColorHex, item.Opacity);
        var fill = item.FillShape
            ? ParseColor(item.ColorHex, item.Opacity * Math.Clamp(item.FillOpacity, 0.08, 0.85))
            : MagickColors.Transparent;

        new Drawables()
            .StrokeColor(stroke)
            .FillColor(fill)
            .StrokeWidth(Math.Clamp(item.StrokeThickness, 1, 32))
            .EnableStrokeAntialias()
            .Ellipse(cx, cy, rx, ry, 0, 360)
            .Draw(image);
    }

    private static void DrawLine(MagickImage image, double x1, double y1, double x2, double y2, AnnotationItem item)
    {
        var stroke = ParseColor(item.ColorHex, item.Opacity);
        new Drawables()
            .StrokeColor(stroke)
            .StrokeWidth(Math.Clamp(item.StrokeThickness, 1, 32))
            .StrokeLineCap(LineCap.Round)
            .EnableStrokeAntialias()
            .Line(x1, y1, x2, y2)
            .Draw(image);
    }

    private static void DrawArrow(MagickImage image, double x1, double y1, double x2, double y2, AnnotationItem item)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 2)
            return;

        var strokeWidth = Math.Clamp(item.StrokeThickness, 1.5, 32);
        var headLength = Math.Max(12.0, strokeWidth * 4.2);
        var angle = Math.Atan2(dy, dx);

        var shaftEndX = x2 - Math.Cos(angle) * (headLength * 0.65);
        var shaftEndY = y2 - Math.Sin(angle) * (headLength * 0.65);

        var leftWingX = x2 - Math.Cos(angle - 0.45) * headLength;
        var leftWingY = y2 - Math.Sin(angle - 0.45) * headLength;
        var rightWingX = x2 - Math.Cos(angle + 0.45) * headLength;
        var rightWingY = y2 - Math.Sin(angle + 0.45) * headLength;

        var color = ParseColor(item.ColorHex, item.Opacity);
        new Drawables()
            .StrokeColor(color)
            .FillColor(color)
            .StrokeWidth(strokeWidth)
            .StrokeLineCap(LineCap.Round)
            .EnableStrokeAntialias()
            .Line(x1, y1, shaftEndX, shaftEndY)
            .StrokeWidth(1)
            .Polygon(
                new PointD(x2, y2),
                new PointD(leftWingX, leftWingY),
                new PointD(rightWingX, rightWingY))
            .Draw(image);
    }

    private static void DrawPolyline(MagickImage image, AnnotationItem item, double offsetX, double offsetY, bool isHighlighter)
    {
        var pts = item.Points.Count >= 2
            ? item.Points.Select(p => new PointD(p.X - offsetX, p.Y - offsetY)).ToArray()
            : [new PointD(item.StartX - offsetX, item.StartY - offsetY), new PointD(item.EndX - offsetX, item.EndY - offsetY)];

        if (pts.Length < 2)
            return;

        var effOpacity = isHighlighter ? Math.Clamp(item.Opacity, 0.15, 0.55) : Math.Clamp(item.Opacity, 0.05, 1.0);
        var effWidth = isHighlighter ? Math.Clamp(item.StrokeThickness * 3.5, 10, 48) : Math.Clamp(item.StrokeThickness, 1, 32);
        var stroke = ParseColor(item.ColorHex, effOpacity);

        new Drawables()
            .StrokeColor(stroke)
            .FillColor(MagickColors.Transparent)
            .StrokeWidth(effWidth)
            .StrokeLineCap(LineCap.Round)
            .StrokeLineJoin(LineJoin.Round)
            .EnableStrokeAntialias()
            .Polyline(pts)
            .Draw(image);
    }

    private static void DrawStepNumber(MagickImage image, double cx, double cy, AnnotationItem item)
    {
        var fontSize = Math.Clamp(item.FontSize, 12, 48);
        var radius = Math.Max(14.0, fontSize * 0.82);
        var fill = ParseColor(item.ColorHex, item.Opacity);
        ColorConverterHelper.TryParseHex(item.ColorHex, out var r, out var g, out var b, out _);
        var textColor = ColorConverterHelper.IsLightColor(r, g, b) ? new MagickColor(17, 18, 24, 255) : MagickColors.White;

        var label = Math.Max(1, item.StepNumber).ToString();
        new Drawables()
            .StrokeColor(MagickColors.White)
            .StrokeWidth(2.0)
            .FillColor(fill)
            .EnableStrokeAntialias()
            .Circle(cx, cy, cx + radius, cy)
            .Draw(image);

        new Drawables()
            .Font("Segoe UI")
            .FontPointSize(fontSize)
            .FillColor(textColor)
            .StrokeColor(MagickColors.Transparent)
            .TextAlignment(TextAlignment.Center)
            .EnableTextAntialias()
            .Text(cx, cy + (fontSize * 0.35), label)
            .Draw(image);
    }

    private static void DrawText(MagickImage image, double x, double y, AnnotationItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Text))
            return;

        var fontSize = Math.Clamp(item.FontSize, 10, 96);
        var lines = item.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var lineHeight = fontSize * 1.3;

        if (item.TextBackgroundPill)
        {
            ColorConverterHelper.TryParseHex(item.ColorHex, out var r, out var g, out var b, out _);
            var bgFill = ParseColor(item.ColorHex, Math.Clamp(item.Opacity * 0.92, 0.25, 0.96));
            var fgText = ColorConverterHelper.IsLightColor(r, g, b)
                ? new MagickColor(17, 18, 24, (byte)Math.Round(255 * Math.Clamp(item.Opacity, 0.2, 1.0)))
                : new MagickColor(255, 255, 255, (byte)Math.Round(255 * Math.Clamp(item.Opacity, 0.2, 1.0)));

            var longestChars = Math.Max(1, lines.Max(l => l.Length));
            var padX = Math.Max(10.0, fontSize * 0.55);
            var padY = Math.Max(6.0, fontSize * 0.35);
            var boxW = Math.Max(36.0, longestChars * fontSize * 0.58 + padX * 2);
            var boxH = lines.Length * lineHeight + padY * 2;

            new Drawables()
                .FillColor(bgFill)
                .StrokeColor(new MagickColor(255, 255, 255, 85))
                .StrokeWidth(1.2)
                .EnableStrokeAntialias()
                .RoundRectangle(x, y, x + boxW, y + boxH, 8, 8)
                .Draw(image);

            for (var i = 0; i < lines.Length; i++)
            {
                if (string.IsNullOrEmpty(lines[i])) continue;
                var baselineY = y + padY + fontSize + (i * lineHeight);
                new Drawables()
                    .Font("Segoe UI")
                    .FontPointSize(fontSize)
                    .FillColor(fgText)
                    .EnableTextAntialias()
                    .Text(x + padX, baselineY, lines[i])
                    .Draw(image);
            }
            return;
        }

        var textColor = ParseColor(item.ColorHex, item.Opacity);
        var shadowColor = new MagickColor(0, 0, 0, (byte)Math.Clamp((int)(165 * item.Opacity), 0, 255));

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrEmpty(line))
                continue;
            var baselineY = y + fontSize + (i * lineHeight);
            new Drawables()
                .Font("Segoe UI")
                .FontPointSize(fontSize)
                .FillColor(shadowColor)
                .EnableTextAntialias()
                .Text(x + 1.5, baselineY + 1.5, line)
                .FillColor(textColor)
                .Text(x, baselineY, line)
                .Draw(image);
        }
    }

    /// <summary>
    /// Draws a speech-bubble callout box at (EndX, EndY) with a pointer tail aimed at (StartX, StartY).
    /// </summary>
    private static void DrawCallout(MagickImage image, double tipX, double tipY, double boxX, double boxY, AnnotationItem item)
    {
        var text = string.IsNullOrWhiteSpace(item.Text) ? "Note" : item.Text;
        var fontSize = Math.Clamp(item.FontSize, 11, 72);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var lineHeight = fontSize * 1.3;
        var padX = Math.Max(12.0, fontSize * 0.65);
        var padY = Math.Max(8.0, fontSize * 0.45);
        var longestChars = Math.Max(2, lines.Max(l => l.Length));
        var boxW = Math.Max(80.0, longestChars * fontSize * 0.60 + padX * 2);
        var boxH = Math.Max(34.0, lines.Length * lineHeight + padY * 2);

        ColorConverterHelper.TryParseHex(item.ColorHex, out var r, out var g, out var b, out _);
        var bubbleFill = ParseColor(item.ColorHex, Math.Clamp(item.Opacity * 0.94, 0.3, 0.98));
        var fgText = ColorConverterHelper.IsLightColor(r, g, b)
            ? new MagickColor(17, 18, 24, 255)
            : MagickColors.White;

        var cx = boxX + boxW / 2.0;
        var cy = boxY + boxH / 2.0;
        var dx = tipX - cx;
        var dy = tipY - cy;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len > 14.0)
        {
            var nx = -dy / len;
            var ny = dx / len;
            var baseHalfW = Math.Min(12.0, Math.Min(boxW, boxH) * 0.25);
            new Drawables()
                .FillColor(bubbleFill)
                .StrokeColor(MagickColors.Transparent)
                .EnableStrokeAntialias()
                .Polygon(
                    new PointD(tipX, tipY),
                    new PointD(cx + nx * baseHalfW, cy + ny * baseHalfW),
                    new PointD(cx - nx * baseHalfW, cy - ny * baseHalfW))
                .Draw(image);
        }

        new Drawables()
            .FillColor(bubbleFill)
            .StrokeColor(new MagickColor(255, 255, 255, 110))
            .StrokeWidth(1.5)
            .EnableStrokeAntialias()
            .RoundRectangle(boxX, boxY, boxX + boxW, boxY + boxH, 10, 10)
            .Draw(image);

        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrEmpty(lines[i])) continue;
            var baselineY = boxY + padY + fontSize + (i * lineHeight);
            new Drawables()
                .Font("Segoe UI")
                .FontPointSize(fontSize)
                .FillColor(fgText)
                .EnableTextAntialias()
                .Text(boxX + padX, baselineY, lines[i])
                .Draw(image);
        }
    }

    private static MagickColor ParseColor(string? hex, double opacity, bool forceOpaque = false)
    {
        if (!ColorConverterHelper.TryParseHex(hex, out var r, out var g, out var b, out var a))
        {
            r = 255; g = 77; b = 79; a = 255;
        }

        var alpha = forceOpaque
            ? (byte)255
            : (byte)Math.Clamp((int)Math.Round(a * Math.Clamp(opacity, 0.0, 1.0)), 0, 255);
        return new MagickColor(r, g, b, alpha);
    }
}
