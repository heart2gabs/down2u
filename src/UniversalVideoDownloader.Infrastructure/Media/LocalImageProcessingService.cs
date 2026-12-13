using ImageMagick;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Media;

/// <summary>
/// 100% offline local image processor powered by Magick.NET-Q8.
/// Security hardening:
/// - Strict ResourceLimits (RAM, width, height, area) against image bombs.
/// - Rejects non-local paths and remote protocol prefixes (http:, https:, ftp:, msl:, mvg:, url:).
/// - Always reads from FileStream rather than passing raw file strings to ImageMagick coders.
/// - Atomic temp-file write + move; never overwrites original files unless explicitly requested.
/// </summary>
public sealed class LocalImageProcessingService : ILocalImageProcessingService
{
    public const ulong DefaultMaxMemoryBytes = 512UL * 1024 * 1024;
    public const ulong DefaultMaxImageDimension = 16_384UL;
    public const ulong DefaultMaxImageArea = 256UL * 1024 * 1024;

    private static readonly object LimitsLock = new();
    private static bool _limitsConfigured;

    private static readonly string[] BlockedSchemePrefixes =
    [
        "http:", "https:", "ftp:", "ftps:", "msl:", "mvg:", "url:", "vid:", "ephemeral:", "label:", "caption:", "pango:", "text:", "fd:"
    ];

    private readonly IDiagnosticsLogger _logger;
    private readonly int _maxDimension;

    public LocalImageProcessingService(IDiagnosticsLogger logger, int maxDimension = (int)DefaultMaxImageDimension)
    {
        _logger = logger;
        _maxDimension = Math.Clamp(maxDimension, 64, 65_536);
        EnsureResourceLimitsConfigured();
    }

    public static void EnsureResourceLimitsConfigured()
    {
        if (_limitsConfigured)
            return;

        lock (LimitsLock)
        {
            if (_limitsConfigured)
                return;

            ResourceLimits.Memory = DefaultMaxMemoryBytes;
            ResourceLimits.Width = DefaultMaxImageDimension;
            ResourceLimits.Height = DefaultMaxImageDimension;
            ResourceLimits.Area = DefaultMaxImageArea;
            _limitsConfigured = true;
        }
    }

    public static bool IsAllowedLocalImagePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        var trimmed = filePath.Trim();
        foreach (var prefix in BlockedSchemePrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
            return false;

        try
        {
            var full = Path.GetFullPath(trimmed);
            return File.Exists(full);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the actual delivered pixel dimensions from an image file header without decoding the full
    /// raster, adjusting width/height when EXIF orientation rotates the image by 90 or 270 degrees (BUG-017).
    /// </summary>
    public static bool TryMeasureDeliveredImageDimensions(string filePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!IsAllowedLocalImagePath(filePath))
            return false;

        try
        {
            using var img = new MagickImage();
            img.Ping(filePath);
            var w = (int)img.Width;
            var h = (int)img.Height;
            if (w <= 0 || h <= 0)
                return false;

            // Swap dimensions for 90°/270° EXIF orientations (TIFF orientation tags 5, 6, 7, 8)
            var isRotated = img.Orientation is Orientation.LeftTop
                or Orientation.RightTop
                or Orientation.RightBottom
                or Orientation.LeftBottom;

            if (!isRotated && img.Orientation == Orientation.Undefined)
            {
                var exifTagVal = img.GetExifProfile()?.GetValue(ExifTag.Orientation)?.Value;
                if (exifTagVal is 5 or 6 or 7 or 8)
                    isRotated = true;
            }

            if (isRotated)
            {
                (w, h) = (h, w);
            }

            width = w;
            height = h;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string GetExtensionForFormat(ImageFormat format, string? sourceFilePath = null)
    {
        if (format == ImageFormat.Original)
        {
            var srcExt = Path.GetExtension(sourceFilePath ?? string.Empty).TrimStart('.').ToLowerInvariant();
            return string.IsNullOrWhiteSpace(srcExt) ? "png" : FilenameSanitizer.SanitizeExtension(srcExt, "png");
        }

        return format switch
        {
            ImageFormat.Jpg => "jpg",
            ImageFormat.Png => "png",
            ImageFormat.WebP => "webp",
            ImageFormat.Avif => "avif",
            ImageFormat.Heic => "heic",
            ImageFormat.Bmp => "bmp",
            ImageFormat.Tiff => "tiff",
            ImageFormat.Ico => "ico",
            ImageFormat.Gif => "gif",
            _ => "png"
        };
    }

    public static MagickFormat MapToMagickFormat(ImageFormat format, string? sourceFilePath = null)
    {
        if (format == ImageFormat.Original)
        {
            var ext = GetExtensionForFormat(ImageFormat.Original, sourceFilePath);
            return ext switch
            {
                "jpg" or "jpeg" => MagickFormat.Jpeg,
                "png" => MagickFormat.Png,
                "webp" => MagickFormat.WebP,
                "avif" => MagickFormat.Avif,
                "heic" or "heif" => MagickFormat.Heic,
                "bmp" => MagickFormat.Bmp,
                "tif" or "tiff" => MagickFormat.Tiff,
                "ico" => MagickFormat.Ico,
                "gif" => MagickFormat.Gif,
                _ => MagickFormat.Png
            };
        }

        return format switch
        {
            ImageFormat.Jpg => MagickFormat.Jpeg,
            ImageFormat.Png => MagickFormat.Png,
            ImageFormat.WebP => MagickFormat.WebP,
            ImageFormat.Avif => MagickFormat.Avif,
            ImageFormat.Heic => MagickFormat.Heic,
            ImageFormat.Bmp => MagickFormat.Bmp,
            ImageFormat.Tiff => MagickFormat.Tiff,
            ImageFormat.Ico => MagickFormat.Ico,
            ImageFormat.Gif => MagickFormat.Gif,
            _ => MagickFormat.Png
        };
    }

    public Task<LocalMediaProbeResult?> ProbeImageAsync(string filePath, CancellationToken cancellationToken = default)
    {
        return Task.Run<LocalMediaProbeResult?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsAllowedLocalImagePath(filePath))
                return null;

            var fullPath = Path.GetFullPath(filePath.Trim());
            var fi = new FileInfo(fullPath);
            if (!fi.Exists || fi.Length <= 0)
            {
                return CreateInvalidImageProbe(fullPath, fi.Name, fi.Length);
            }

            try
            {
                // Header-only ping first (guards against image bombs before decoding pixels)
                var (headerWidth, headerHeight, headerFormat, headerColorSpace) = PingHeader(fullPath);

                if (headerWidth == 0 || headerHeight == 0 ||
                    headerWidth > (uint)_maxDimension || headerHeight > (uint)_maxDimension)
                {
                    return CreateInvalidImageProbe(fullPath, fi.Name, fi.Length);
                }

                cancellationToken.ThrowIfCancellationRequested();

                int frameCount = 1;
                bool hasAlpha = false;
                bool hasExif = false;
                int colorDepth = 8;
                var formatName = NormalizeImageFormatName(headerFormat);

                var ext = Path.GetExtension(fullPath).ToLowerInvariant();
                if (ext is ".gif" or ".webp" or ".tif" or ".tiff" or ".ico")
                {
                    frameCount = PingCollectionCount(fullPath);

                    using var first = ReadImage(fullPath);
                    hasAlpha = first.HasAlpha;
                    colorDepth = (int)first.Depth;
                    hasExif = HasMetadataProfiles(first);
                    if (first.Format != MagickFormat.Unknown)
                        formatName = NormalizeImageFormatName(first.Format);
                }
                else
                {
                    using var image = ReadImage(fullPath);
                    hasAlpha = image.HasAlpha;
                    colorDepth = (int)image.Depth;
                    hasExif = HasMetadataProfiles(image);
                    if (image.Format != MagickFormat.Unknown)
                        formatName = NormalizeImageFormatName(image.Format);
                }

                return new LocalMediaProbeResult(
                    FilePath: fullPath,
                    FileName: fi.Name,
                    FileSizeBytes: fi.Length,
                    DurationSeconds: 0,
                    Width: (int)headerWidth,
                    Height: (int)headerHeight,
                    VideoCodec: string.Empty,
                    AudioCodec: string.Empty,
                    HasVideo: false,
                    HasAudio: false,
                    IsValid: true,
                    ColorSpace: headerColorSpace.ToString(),
                    ContainerFormat: formatName,
                    ColorDepth: colorDepth,
                    HasAlpha: hasAlpha,
                    FrameCount: frameCount,
                    HasExif: hasExif,
                    ImageFormatName: formatName,
                    IsImage: true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn("ImageProcessor", $"Image probe failed for {fi.Name}: {ex.Message}");
                return CreateInvalidImageProbe(fullPath, fi.Name, fi.Length);
            }
        }, cancellationToken);
    }

    public Task<LocalConversionResult> ConvertImageAsync(
        LocalImageConvertRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsAllowedLocalImagePath(request.InputFilePath))
            {
                return new LocalConversionResult(false, null, 0, 0, "Error_MediaUnavailable", "Input image file is missing or not a valid local path.");
            }

            var inputFull = Path.GetFullPath(request.InputFilePath.Trim());
            var inputSize = new FileInfo(inputFull).Length;
            progress?.Report((10, "Status_Analyzing"));

            if (!ValidateHeaderDimensions(inputFull, out var dimErr))
            {
                return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", dimErr);
            }

            var targetExt = GetExtensionForFormat(request.TargetFormat, inputFull);
            var magickFormat = MapToMagickFormat(request.TargetFormat, inputFull);
            var quality = (uint)Math.Clamp(request.Quality, 1, 100);

            var (finalPath, skipped, targetDir) = ResolveOutputDestination(
                inputFull,
                request.OutputDirectory,
                request.ExplicitOutputPath,
                suffix: request.TargetFormat == ImageFormat.Original ? "_processed" : string.Empty,
                targetExt,
                request.DuplicatePolicy);

            if (skipped)
            {
                return new LocalConversionResult(false, finalPath, inputSize, 0, "Error_DuplicateFile", "Destination image already exists.");
            }

            Directory.CreateDirectory(targetDir);
            var tempPath = Path.Combine(targetDir, $".d2u_img_{Guid.NewGuid():N}.{targetExt}");

            try
            {
                progress?.Report((35, "Status_Converting"));
                cancellationToken.ThrowIfCancellationRequested();

                var preserveAnimation = magickFormat is MagickFormat.Gif or MagickFormat.WebP;
                using var collection = ReadImageCollection(inputFull);
                if (collection.Count == 0)
                    return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", "Image contains no frames.");

                if (preserveAnimation && collection.Count > 1)
                {
                    foreach (var frame in collection)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        PrepareFrameForFormat(frame, magickFormat, quality, request.StripMetadata);
                    }

                    progress?.Report((75, "Status_Converting"));
                    using var outStream = File.Create(tempPath);
                    collection.Write(outStream, magickFormat);
                }
                else
                {
                    if (collection.Count > 1)
                        collection.Coalesce();

                    var frame = collection[0];
                    PrepareFrameForFormat(frame, magickFormat, quality, request.StripMetadata);

                    progress?.Report((75, "Status_Converting"));
                    using var outStream = File.Create(tempPath);
                    frame.Write(outStream, magickFormat);
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (!File.Exists(tempPath) || new FileInfo(tempPath).Length <= 0)
                {
                    return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", "Output image was empty.");
                }

                File.Move(tempPath, finalPath, overwrite: true);
                var outputSize = new FileInfo(finalPath).Length;
                progress?.Report((100, "Converter_Done"));
                return new LocalConversionResult(true, finalPath, inputSize, outputSize);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error("ImageProcessor", $"ConvertImageAsync failed for {Path.GetFileName(inputFull)}", ex);
                return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", ErrorClassifier.SanitizeTechnicalDetails(ex.Message));
            }
            finally
            {
                SafeDeleteTemp(tempPath);
            }
        }, cancellationToken);
    }

    public Task<LocalConversionResult> CompressImageAsync(
        LocalImageCompressRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsAllowedLocalImagePath(request.InputFilePath))
            {
                return new LocalConversionResult(false, null, 0, 0, "Error_MediaUnavailable", "Input image file is missing or not a valid local path.");
            }

            var inputFull = Path.GetFullPath(request.InputFilePath.Trim());
            var inputSize = new FileInfo(inputFull).Length;
            progress?.Report((10, "Status_Analyzing"));

            if (!ValidateHeaderDimensions(inputFull, out var dimErr))
            {
                return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", dimErr);
            }

            var targetExt = GetExtensionForFormat(request.TargetFormat, inputFull);
            var magickFormat = MapToMagickFormat(request.TargetFormat, inputFull);
            var (finalPath, skipped, targetDir) = ResolveOutputDestination(
                inputFull,
                request.OutputDirectory,
                explicitOutputPath: null,
                suffix: "_compressed",
                targetExt,
                request.DuplicatePolicy);

            if (skipped)
            {
                return new LocalConversionResult(false, finalPath, inputSize, 0, "Error_DuplicateFile", "Destination image already exists.");
            }

            Directory.CreateDirectory(targetDir);
            var tempPath = Path.Combine(targetDir, $".d2u_cmp_{Guid.NewGuid():N}.{targetExt}");

            try
            {
                progress?.Report((30, "Status_Converting"));
                using var sourceImage = ReadImage(inputFull);
                if (request.StripMetadata)
                    sourceImage.Strip();

                byte[] outputBytes;
                long? requestedTargetBytes = null;
                if (request.TargetSizeKb is > 0)
                {
                    requestedTargetBytes = request.TargetSizeKb.Value * 1024L;
                    outputBytes = CompressToTargetSize(sourceImage, magickFormat, requestedTargetBytes.Value, request.StripMetadata, progress, cancellationToken);
                }
                else
                {
                    var quality = (uint)Math.Clamp(request.Quality, 1, 100);
                    outputBytes = EncodeSingleFrame(sourceImage, magickFormat, quality, request.StripMetadata, paletteColors: magickFormat == MagickFormat.Png && quality < 90 ? 256 : null);
                }

                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report((88, "Status_Converting"));

                if (outputBytes.Length <= 0)
                    return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", "Compressed image was empty.");

                // Never report false target-size compliance when the smallest achievable candidate still exceeds the KB ceiling (BUG-019)
                if (requestedTargetBytes.HasValue && outputBytes.Length > requestedTargetBytes.Value)
                {
                    var missedDetails =
                        $"Smallest achievable {targetExt.ToUpperInvariant()} is {ByteFormatter.FormatBytes(outputBytes.Length)} ({outputBytes.Length} bytes), " +
                        $"exceeding target {ByteFormatter.FormatBytes(requestedTargetBytes.Value)} ({requestedTargetBytes.Value} bytes).";
                    _logger.Warn("ImageProcessor", $"CompressImageAsync missed target KB cap for {Path.GetFileName(inputFull)}: {missedDetails}");
                    return new LocalConversionResult(
                        Success: false,
                        OutputFilePath: null,
                        InputSizeBytes: inputSize,
                        OutputSizeBytes: outputBytes.Length,
                        ErrorResourceKey: "Error_ImageTargetSizeMissed",
                        TechnicalDetails: missedDetails,
                        TargetConstraintMissed: true,
                        WarningResourceKey: "Error_ImageTargetSizeMissed");
                }

                File.WriteAllBytes(tempPath, outputBytes);
                File.Move(tempPath, finalPath, overwrite: true);

                var outputSize = new FileInfo(finalPath).Length;
                progress?.Report((100, "Converter_Done"));
                return new LocalConversionResult(true, finalPath, inputSize, outputSize);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error("ImageProcessor", $"CompressImageAsync failed for {Path.GetFileName(inputFull)}", ex);
                return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", ErrorClassifier.SanitizeTechnicalDetails(ex.Message));
            }
            finally
            {
                SafeDeleteTemp(tempPath);
            }
        }, cancellationToken);
    }

    public Task<LocalConversionResult> ResizeImageAsync(
        LocalImageResizeRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsAllowedLocalImagePath(request.InputFilePath))
            {
                return new LocalConversionResult(false, null, 0, 0, "Error_MediaUnavailable", "Input image file is missing or not a valid local path.");
            }

            var inputFull = Path.GetFullPath(request.InputFilePath.Trim());
            var inputSize = new FileInfo(inputFull).Length;
            progress?.Report((10, "Status_Analyzing"));

            if (!ValidateHeaderDimensions(inputFull, out var dimErr))
            {
                return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", dimErr);
            }

            var targetExt = GetExtensionForFormat(request.TargetFormat, inputFull);
            var magickFormat = MapToMagickFormat(request.TargetFormat, inputFull);
            var quality = (uint)Math.Clamp(request.Quality, 1, 100);

            var (finalPath, skipped, targetDir) = ResolveOutputDestination(
                inputFull,
                request.OutputDirectory,
                explicitOutputPath: null,
                suffix: "_resized",
                targetExt,
                request.DuplicatePolicy);

            if (skipped)
            {
                return new LocalConversionResult(false, finalPath, inputSize, 0, "Error_DuplicateFile", "Destination image already exists.");
            }

            Directory.CreateDirectory(targetDir);
            var tempPath = Path.Combine(targetDir, $".d2u_rsz_{Guid.NewGuid():N}.{targetExt}");

            try
            {
                progress?.Report((35, "Status_Converting"));
                using var collection = ReadImageCollection(inputFull);
                if (collection.Count == 0)
                    return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", "Image contains no frames.");

                var preserveAnimation = magickFormat is MagickFormat.Gif or MagickFormat.WebP && collection.Count > 1;
                if (collection.Count > 1)
                    collection.Coalesce();

                var srcW = (int)collection[0].Width;
                var srcH = (int)collection[0].Height;
                var (newW, newH) = ComputeTargetDimensions(srcW, srcH, request, _maxDimension);

                if (preserveAnimation)
                {
                    foreach (var frame in collection)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (newW != (int)frame.Width || newH != (int)frame.Height)
                        {
                            frame.Resize(new MagickGeometry((uint)newW, (uint)newH) { IgnoreAspectRatio = true });
                        }
                        PrepareFrameForFormat(frame, magickFormat, quality, request.StripMetadata);
                    }

                    if (magickFormat == MagickFormat.Gif)
                        collection.OptimizeTransparency();

                    progress?.Report((80, "Status_Converting"));
                    using var outStream = File.Create(tempPath);
                    collection.Write(outStream, magickFormat);
                }
                else
                {
                    var frame = collection[0];
                    if (newW != srcW || newH != srcH)
                    {
                        frame.Resize(new MagickGeometry((uint)newW, (uint)newH) { IgnoreAspectRatio = true });
                    }
                    PrepareFrameForFormat(frame, magickFormat, quality, request.StripMetadata);

                    progress?.Report((80, "Status_Converting"));
                    using var outStream = File.Create(tempPath);
                    frame.Write(outStream, magickFormat);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(tempPath) || new FileInfo(tempPath).Length <= 0)
                    return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", "Resized image was empty.");

                File.Move(tempPath, finalPath, overwrite: true);
                var outputSize = new FileInfo(finalPath).Length;
                progress?.Report((100, "Converter_Done"));
                return new LocalConversionResult(true, finalPath, inputSize, outputSize);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error("ImageProcessor", $"ResizeImageAsync failed for {Path.GetFileName(inputFull)}", ex);
                return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", ErrorClassifier.SanitizeTechnicalDetails(ex.Message));
            }
            finally
            {
                SafeDeleteTemp(tempPath);
            }
        }, cancellationToken);
    }

    public static (int Width, int Height) ComputeTargetDimensions(int srcWidth, int srcHeight, LocalImageResizeRequest request, int maxDim = (int)DefaultMaxImageDimension)
    {
        if (srcWidth <= 0 || srcHeight <= 0)
            return (Math.Max(1, srcWidth), Math.Max(1, srcHeight));

        double scale = 1.0;
        switch (request.Mode)
        {
            case ImageResizeMode.Percentage:
                var pct = Math.Clamp(request.Percentage ?? 100.0, 1.0, 400.0);
                scale = pct / 100.0;
                break;

            case ImageResizeMode.ExactWidth:
                if (request.Width is > 0)
                    scale = request.Width.Value / (double)srcWidth;
                break;

            case ImageResizeMode.ExactHeight:
                if (request.Height is > 0)
                    scale = request.Height.Value / (double)srcHeight;
                break;

            case ImageResizeMode.FitWithin:
            default:
                var hasW = request.Width is > 0;
                var hasH = request.Height is > 0;
                if (hasW && hasH)
                    scale = Math.Min(request.Width!.Value / (double)srcWidth, request.Height!.Value / (double)srcHeight);
                else if (hasW)
                    scale = request.Width!.Value / (double)srcWidth;
                else if (hasH)
                    scale = request.Height!.Value / (double)srcHeight;
                break;
        }

        if (request.DoNotUpscale && scale > 1.0)
            scale = 1.0;

        var targetW = Math.Clamp((int)Math.Round(srcWidth * scale), 1, maxDim);
        var targetH = Math.Clamp((int)Math.Round(srcHeight * scale), 1, maxDim);

        // Enforce exact requested primary axis when not upscaling-blocked
        if (request.Mode == ImageResizeMode.ExactWidth && request.Width is > 0 && (!request.DoNotUpscale || request.Width.Value <= srcWidth))
            targetW = Math.Clamp(request.Width.Value, 1, maxDim);
        else if (request.Mode == ImageResizeMode.ExactHeight && request.Height is > 0 && (!request.DoNotUpscale || request.Height.Value <= srcHeight))
            targetH = Math.Clamp(request.Height.Value, 1, maxDim);

        return (targetW, targetH);
    }

    public static ConversionSizeEstimate? EstimateImageOutputSize(
        LocalMediaProbeResult? probe,
        ImageConversionOperation operation,
        ImageFormat targetFormat,
        int quality,
        long? targetSizeKb = null,
        LocalImageResizeRequest? resizeReq = null)
    {
        if (probe is null || !probe.IsValid)
            return null;

        if (operation == ImageConversionOperation.Compress && targetSizeKb is > 0)
        {
            var targetBytes = targetSizeKb.Value * 1024L;
            var est = probe.FileSizeBytes > 0 ? Math.Min(probe.FileSizeBytes, targetBytes) : targetBytes;
            return new ConversionSizeEstimate(est, (long)(est * 0.80), targetBytes, IsApproximate: true, "TargetSize");
        }

        var srcW = probe.Width is > 0 ? probe.Width.Value : 1920;
        var srcH = probe.Height is > 0 ? probe.Height.Value : 1080;
        var (outW, outH) = operation == ImageConversionOperation.Resize && resizeReq is not null
            ? ComputeTargetDimensions(srcW, srcH, resizeReq)
            : (srcW, srcH);

        var areaRatio = srcW > 0 && srcH > 0 ? (outW * (double)outH) / (srcW * (double)srcH) : 1.0;
        var effectiveFmt = targetFormat == ImageFormat.Original
            ? ParseImageFormatFromExtension(probe.FilePath)
            : targetFormat;

        var qFactor = Math.Clamp(quality, 1, 100) / 100.0;
        var bpp = effectiveFmt switch
        {
            ImageFormat.Bmp => 24.0,
            ImageFormat.Tiff => 16.0,
            ImageFormat.Png => 5.5,
            ImageFormat.Gif => 2.2,
            ImageFormat.Ico => 4.0,
            ImageFormat.Jpg => 0.45 + (qFactor * qFactor * 2.8),
            ImageFormat.WebP => 0.30 + (qFactor * qFactor * 1.9),
            ImageFormat.Avif => 0.18 + (qFactor * qFactor * 1.2),
            ImageFormat.Heic => 0.24 + (qFactor * qFactor * 1.5),
            _ => 1.8
        };

        var pixelEstimate = (long)(outW * (double)outH * bpp / 8.0);
        var sizeBased = probe.FileSizeBytes > 0 ? (long)(probe.FileSizeBytes * areaRatio) : pixelEstimate;
        var blended = effectiveFmt is ImageFormat.Bmp or ImageFormat.Tiff
            ? pixelEstimate
            : (long)((pixelEstimate * 0.65) + (sizeBased * 0.35));

        var finalEst = Math.Max(2048L, blended);
        return new ConversionSizeEstimate(finalEst, (long)(finalEst * 0.65), (long)(finalEst * 1.45), IsApproximate: true, "ImageEstimate");
    }

    private static ImageFormat ParseImageFormatFromExtension(string? path) =>
        Path.GetExtension(path ?? string.Empty).TrimStart('.').ToLowerInvariant() switch
        {
            "jpg" or "jpeg" => ImageFormat.Jpg,
            "png" => ImageFormat.Png,
            "webp" => ImageFormat.WebP,
            "avif" => ImageFormat.Avif,
            "heic" or "heif" => ImageFormat.Heic,
            "bmp" => ImageFormat.Bmp,
            "tif" or "tiff" => ImageFormat.Tiff,
            "ico" => ImageFormat.Ico,
            "gif" => ImageFormat.Gif,
            _ => ImageFormat.Png
        };

    public Task<LocalConversionResult> CreateAnimationFromImagesAsync(
        ImageSequenceAnimationRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var validPaths = (request.InputFilePaths ?? [])
                .Where(IsAllowedLocalImagePath)
                .Select(p => Path.GetFullPath(p.Trim()))
                .ToList();

            if (validPaths.Count < 2)
            {
                return new LocalConversionResult(false, null, 0, 0, "Error_ConversionFailure", "At least two valid local image files are required to create an animation.");
            }

            if (validPaths.Count > 300)
            {
                validPaths = validPaths.Take(300).ToList();
            }

            var totalInputBytes = validPaths.Sum(p => new FileInfo(p).Length);
            var targetFmt = request.OutputFormat == ImageFormat.WebP ? ImageFormat.WebP : ImageFormat.Gif;
            var magickFmt = targetFmt == ImageFormat.WebP ? MagickFormat.WebP : MagickFormat.Gif;
            var ext = targetFmt == ImageFormat.WebP ? "webp" : "gif";

            var targetDir = !string.IsNullOrWhiteSpace(request.OutputDirectory)
                ? Path.GetFullPath(request.OutputDirectory.Trim())
                : Path.GetDirectoryName(validPaths[0])!;

            var baseName = FilenameSanitizer.SanitizeSegment(
                string.IsNullOrWhiteSpace(request.OutputFileName)
                    ? $"{Path.GetFileNameWithoutExtension(validPaths[0])}_anim"
                    : request.OutputFileName,
                "animation",
                120);

            var (finalPath, skipped) = FilenameSanitizer.ResolveUniqueFilePath(targetDir, baseName, ext, request.DuplicatePolicy);
            if (skipped)
            {
                return new LocalConversionResult(false, finalPath, totalInputBytes, 0, "Error_DuplicateFile", "Destination animation file already exists.");
            }

            Directory.CreateDirectory(targetDir);
            var tempPath = Path.Combine(targetDir, $".d2u_anim_{Guid.NewGuid():N}.{ext}");

            // Magick.NET AnimationDelay uses 1/100th-second ticks
            uint delayTicks;
            if (request.FrameDelayMs is > 0)
            {
                delayTicks = (uint)Math.Clamp((int)Math.Round(request.FrameDelayMs.Value / 10.0), 2, 1000);
            }
            else
            {
                var fps = Math.Clamp(request.Fps, 0.5, 30.0);
                delayTicks = (uint)Math.Clamp((int)Math.Round(100.0 / fps), 2, 1000);
            }

            var loopCount = (uint)Math.Clamp(request.LoopCount, 0, 100);
            var quality = (uint)Math.Clamp(request.Quality, 20, 100);
            var maxWidth = request.MaxWidth > 0 ? Math.Clamp(request.MaxWidth, 64, 1920) : 0;

            try
            {
                progress?.Report((5, "Status_Analyzing"));
                var (firstW, firstH, _, _) = PingHeader(validPaths[0]);
                if (firstW == 0 || firstH == 0)
                    return new LocalConversionResult(false, null, totalInputBytes, 0, "Error_ConversionFailure", "First image header is unreadable.");

                var canvasW = maxWidth > 0 && firstW > (uint)maxWidth ? (uint)maxWidth : firstW;
                var canvasH = firstW > 0 ? Math.Max(1U, (uint)Math.Round(firstH * (canvasW / (double)firstW))) : firstH;
                canvasW = Math.Min(canvasW, (uint)_maxDimension);
                canvasH = Math.Min(canvasH, (uint)_maxDimension);

                using var collection = new MagickImageCollection();

                for (var i = 0; i < validPaths.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = validPaths[i];
                    if (!ValidateHeaderDimensions(path, out var dimErr))
                        return new LocalConversionResult(false, null, totalInputBytes, 0, "Error_ConversionFailure", dimErr);

                    var img = ReadImage(path);
                    img.Strip();

                    if (img.Width != canvasW || img.Height != canvasH)
                    {
                        img.Resize(new MagickGeometry(canvasW, canvasH));
                        img.BackgroundColor = magickFmt == MagickFormat.Gif ? MagickColors.Transparent : MagickColors.None;
                        img.Extent(canvasW, canvasH, Gravity.Center);
                    }

                    img.AnimationDelay = delayTicks;
                    img.AnimationIterations = loopCount;
                    img.GifDisposeMethod = GifDisposeMethod.Background;
                    img.Quality = quality;
                    img.Format = magickFmt;
                    collection.Add(img);

                    var pct = 10 + (int)((i + 1) / (double)validPaths.Count * 70);
                    progress?.Report((pct, "Status_Converting"));
                }

                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report((85, "Status_Converting"));

                if (magickFmt == MagickFormat.Gif && request.OptimizePalette)
                {
                    collection.Quantize(new QuantizeSettings
                    {
                        Colors = 256,
                        DitherMethod = DitherMethod.FloydSteinberg
                    });
                    collection.OptimizeTransparency();
                }

                using (var outStream = File.Create(tempPath))
                {
                    collection.Write(outStream, magickFmt);
                }

                if (!File.Exists(tempPath) || new FileInfo(tempPath).Length <= 0)
                    return new LocalConversionResult(false, null, totalInputBytes, 0, "Error_ConversionFailure", "Generated animation file was empty.");

                File.Move(tempPath, finalPath, overwrite: true);
                var outputSize = new FileInfo(finalPath).Length;
                progress?.Report((100, "Converter_Done"));
                _logger.Info("ImageProcessor", $"Created animated {ext.ToUpperInvariant()} from {validPaths.Count} frame(s) ({ByteFormatter.FormatBytes(outputSize)})");
                return new LocalConversionResult(true, finalPath, totalInputBytes, outputSize);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error("ImageProcessor", "CreateAnimationFromImagesAsync failed", ex);
                return new LocalConversionResult(false, null, totalInputBytes, 0, "Error_ConversionFailure", ErrorClassifier.SanitizeTechnicalDetails(ex.Message));
            }
            finally
            {
                SafeDeleteTemp(tempPath);
            }
        }, cancellationToken);
    }

    public Task<ImageMetadataInspectionResult?> InspectImageMetadataAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<ImageMetadataInspectionResult?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsAllowedLocalImagePath(filePath))
                return null;

            var fullPath = Path.GetFullPath(filePath.Trim());
            if (!ValidateHeaderDimensions(fullPath, out _))
                return null;

            try
            {
                using var image = ReadImage(fullPath);
                var entries = new List<ImageMetadataEntry>();

                var exif = image.GetExifProfile();
                if (exif is not null)
                {
                    foreach (var val in exif.Values)
                    {
                        var tagName = val.Tag.ToString();
                        var rawVal = FormatExifValue(val.GetValue());
                        if (string.IsNullOrWhiteSpace(rawVal))
                            continue;

                        var isSensitive = IsSensitiveImageTag(tagName);
                        entries.Add(new ImageMetadataEntry("EXIF", tagName, rawVal, isSensitive));
                    }
                }

                var iptc = image.GetIptcProfile();
                if (iptc is not null)
                {
                    foreach (var val in iptc.Values)
                    {
                        var tagName = val.Tag.ToString();
                        var text = val.Value?.Trim();
                        if (string.IsNullOrWhiteSpace(text))
                            continue;
                        entries.Add(new ImageMetadataEntry("IPTC", tagName, text, IsSensitiveImageTag(tagName)));
                    }
                }

                var xmp = image.GetXmpProfile();
                if (xmp is not null)
                {
                    var xmpDoc = xmp.ToXDocument();
                    var desc = xmpDoc?.Descendants()
                        .Where(e => !e.HasElements && !string.IsNullOrWhiteSpace(e.Value))
                        .Take(40);
                    if (desc is not null)
                    {
                        foreach (var el in desc)
                        {
                            var name = el.Name.LocalName;
                            var text = el.Value.Trim();
                            if (text.Length > 200) text = text[..200] + "…";
                            entries.Add(new ImageMetadataEntry("XMP", name, text, IsSensitiveImageTag(name)));
                        }
                    }
                }

                var hasSensitive = entries.Any(e => e.IsSensitive);
                return new ImageMetadataInspectionResult(
                    fullPath,
                    entries,
                    HasExif: exif is not null,
                    HasIptc: iptc is not null,
                    HasXmp: xmp is not null,
                    HasSensitiveLocationOrCameraData: hasSensitive);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn("ImageProcessor", $"InspectImageMetadataAsync failed for {Path.GetFileName(fullPath)}: {ex.Message}");
                return null;
            }
        }, cancellationToken);
    }

    public Task<LocalConversionResult> StripImageMetadataAsync(
        string inputFilePath,
        string? outputDirectory = null,
        bool overwriteOriginal = false,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
        CancellationToken cancellationToken = default)
    {
        if (!IsAllowedLocalImagePath(inputFilePath))
            return Task.FromResult(new LocalConversionResult(false, null, 0, 0, "Error_MediaUnavailable", "Input image file is missing or not a valid local path."));

        var fullInput = Path.GetFullPath(inputFilePath.Trim());
        var req = new LocalImageConvertRequest
        {
            InputFilePath = fullInput,
            OutputDirectory = overwriteOriginal ? Path.GetDirectoryName(fullInput) : outputDirectory,
            ExplicitOutputPath = overwriteOriginal ? fullInput : null,
            TargetFormat = ImageFormat.Original,
            Quality = 95,
            StripMetadata = true,
            DuplicatePolicy = overwriteOriginal ? DuplicateFilePolicy.Overwrite : duplicatePolicy
        };

        return ConvertImageAsync(req, progress: null, cancellationToken);
    }

    private static string FormatExifValue(object? val)
    {
        if (val is null) return string.Empty;
        if (val is byte[] bytes)
            return bytes.Length <= 16 ? BitConverter.ToString(bytes) : $"[{bytes.Length} bytes]";
        if (val is Array arr)
        {
            var items = new List<string>(Math.Min(arr.Length, 8));
            for (var i = 0; i < Math.Min(arr.Length, 8); i++)
                items.Add(arr.GetValue(i)?.ToString() ?? string.Empty);
            return string.Join(", ", items);
        }

        var str = val.ToString()?.Trim() ?? string.Empty;
        return str.Length > 200 ? str[..200] + "…" : str;
    }

    private static bool IsSensitiveImageTag(string tagName)
    {
        var lower = tagName.ToLowerInvariant();
        return lower.Contains("gps", StringComparison.Ordinal) ||
               lower.Contains("latitude", StringComparison.Ordinal) ||
               lower.Contains("longitude", StringComparison.Ordinal) ||
               lower.Contains("altitude", StringComparison.Ordinal) ||
               lower.Contains("serial", StringComparison.Ordinal) ||
               lower is "make" or "model" or "lensmodel" or "lensmake" or "bodyserialnumber" or "cameraownername" or "artist" or "software" or "datetimeoriginal";
    }

    private byte[] CompressToTargetSize(
        MagickImage source,
        MagickFormat format,
        long targetBytes,
        bool stripMetadata,
        IProgress<(double Percent, string Status)>? progress,
        CancellationToken cancellationToken)
    {
        if (format is MagickFormat.Jpeg or MagickFormat.WebP or MagickFormat.Avif or MagickFormat.Heic)
        {
            // Binary search quality 15..95
            int low = 15;
            int high = 95;
            byte[]? bestFit = null;
            byte[]? smallest = null;

            for (var iter = 0; iter < 7 && low <= high; iter++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mid = (low + high) / 2;
                var candidate = EncodeSingleFrame(source, format, (uint)mid, stripMetadata, paletteColors: null);
                if (smallest is null || candidate.Length < smallest.Length)
                    smallest = candidate;

                if (candidate.Length <= targetBytes)
                {
                    bestFit = candidate;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }

                progress?.Report((35 + iter * 7, "Status_Converting"));
            }

            if (bestFit is not null)
                return bestFit;

            // If even minimum quality exceeds target size, gently downscale while keeping aspect ratio
            var scaled = source.Clone();
            try
            {
                for (var step = 0; step < 3; step++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var nw = Math.Max(64U, (uint)Math.Round(scaled.Width * 0.8));
                    var nh = Math.Max(64U, (uint)Math.Round(scaled.Height * 0.8));
                    scaled.Resize(new MagickGeometry(nw, nh) { IgnoreAspectRatio = true });
                    foreach (var stepQuality in new uint[] { 45, 20 })
                    {
                        var candidate = EncodeSingleFrame((MagickImage)scaled, format, stepQuality, stripMetadata, paletteColors: null);
                        if (smallest is null || candidate.Length < smallest.Length)
                            smallest = candidate;
                        if (candidate.Length <= targetBytes)
                            return candidate;
                    }
                }
            }
            finally
            {
                scaled.Dispose();
            }

            return smallest ?? EncodeSingleFrame(source, format, 30, stripMetadata, paletteColors: null);
        }

        // Lossless formats (PNG, BMP, TIFF, GIF): try strip + palette quantization + optional downscale
        var baseEncoded = EncodeSingleFrame(source, format, 90, stripMetadata, paletteColors: null);
        if (baseEncoded.Length <= targetBytes)
            return baseEncoded;

        byte[] best = baseEncoded;
        foreach (var colors in new[] { 256, 128, 64 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = EncodeSingleFrame(source, format, 80, stripMetadata, paletteColors: colors);
            if (candidate.Length < best.Length)
                best = candidate;
            if (candidate.Length <= targetBytes)
                return candidate;
        }

        var working = source.Clone();
        try
        {
            for (var step = 0; step < 3; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var nw = Math.Max(64U, (uint)Math.Round(working.Width * 0.75));
                var nh = Math.Max(64U, (uint)Math.Round(working.Height * 0.75));
                working.Resize(new MagickGeometry(nw, nh) { IgnoreAspectRatio = true });
                var candidate = EncodeSingleFrame((MagickImage)working, format, 80, stripMetadata, paletteColors: 128);
                if (candidate.Length < best.Length)
                    best = candidate;
                if (candidate.Length <= targetBytes)
                    return candidate;
            }
        }
        finally
        {
            working.Dispose();
        }

        return best;
    }

    private static byte[] EncodeSingleFrame(
        MagickImage source,
        MagickFormat format,
        uint quality,
        bool stripMetadata,
        int? paletteColors)
    {
        using var clone = (MagickImage)source.Clone();
        if (paletteColors is > 0 && format is MagickFormat.Png or MagickFormat.Gif)
        {
            clone.Quantize(new QuantizeSettings
            {
                Colors = (uint)paletteColors.Value,
                DitherMethod = DitherMethod.FloydSteinberg
            });
        }
        PrepareFrameForFormat(clone, format, quality, stripMetadata);
        using var ms = new MemoryStream();
        clone.Write(ms, format);
        return ms.ToArray();
    }

    private static void PrepareFrameForFormat(IMagickImage<byte> image, MagickFormat targetFormat, uint quality, bool stripMetadata)
    {
        if (stripMetadata)
            image.Strip();

        image.Quality = quality;
        image.Format = targetFormat;

        if (targetFormat == MagickFormat.Jpeg && image.HasAlpha)
        {
            image.BackgroundColor = MagickColors.White;
            image.Alpha(AlphaAction.Remove);
        }
        else if (targetFormat == MagickFormat.Ico && (image.Width > 256 || image.Height > 256))
        {
            image.Resize(new MagickGeometry(256, 256) { Greater = true });
        }
        else if (targetFormat == MagickFormat.Png)
        {
            image.Settings.SetDefine(MagickFormat.Png, "compression-level", "9");
        }
    }

    private bool ValidateHeaderDimensions(string fullPath, out string error)
    {
        try
        {
            var (width, height, _, _) = PingHeader(fullPath);
            if (width == 0 || height == 0)
            {
                error = "Corrupted or unreadable image header.";
                return false;
            }

            if (width > (uint)_maxDimension || height > (uint)_maxDimension)
            {
                error = $"Image dimensions ({width}x{height}) exceed safety limit ({_maxDimension}px).";
                return false;
            }

            if ((ulong)width * height > DefaultMaxImageArea)
            {
                error = $"Image pixel area ({width}x{height}) exceeds safety limit.";
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ErrorClassifier.SanitizeTechnicalDetails(ex.Message);
            return false;
        }
    }

    private static (string FinalPath, bool Skipped, string TargetDir) ResolveOutputDestination(
        string inputFullPath,
        string? outputDirectory,
        string? explicitOutputPath,
        string suffix,
        string targetExt,
        DuplicateFilePolicy duplicatePolicy)
    {
        if (!string.IsNullOrWhiteSpace(explicitOutputPath))
        {
            var fullExplicit = Path.GetFullPath(explicitOutputPath);
            var dirExplicit = Path.GetDirectoryName(fullExplicit) ?? Path.GetDirectoryName(inputFullPath)!;
            if (File.Exists(fullExplicit) && duplicatePolicy == DuplicateFilePolicy.Skip)
                return (fullExplicit, true, dirExplicit);
            if (File.Exists(fullExplicit) && duplicatePolicy == DuplicateFilePolicy.AutoRename)
            {
                var (uniqueExplicit, skippedExplicit) = FilenameSanitizer.ResolveUniqueFilePath(
                    dirExplicit,
                    Path.GetFileNameWithoutExtension(fullExplicit),
                    targetExt,
                    DuplicateFilePolicy.AutoRename);
                return (uniqueExplicit, skippedExplicit, dirExplicit);
            }
            return (fullExplicit, false, dirExplicit);
        }

        var targetDir = !string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.GetFullPath(outputDirectory.Trim())
            : Path.GetDirectoryName(inputFullPath)!;

        var baseName = Path.GetFileNameWithoutExtension(inputFullPath) + suffix;
        var (resolved, skipped) = FilenameSanitizer.ResolveUniqueFilePath(
            targetDir,
            baseName,
            targetExt,
            duplicatePolicy);

        // Preserve original file when output path equals input path under Overwrite (use AutoRename unless explicit)
        if (!skipped && string.Equals(resolved, inputFullPath, StringComparison.OrdinalIgnoreCase))
        {
            (resolved, skipped) = FilenameSanitizer.ResolveUniqueFilePath(
                targetDir,
                baseName + "_out",
                targetExt,
                DuplicateFilePolicy.AutoRename);
        }

        return (resolved, skipped, targetDir);
    }

    private static FileStream OpenReadStream(string fullPath) =>
        new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);

    private static MagickFormat? TryGetFormatHintFromExtension(string fullPath) =>
        Path.GetExtension(fullPath).ToLowerInvariant() switch
        {
            ".ico" => MagickFormat.Ico,
            ".jpg" or ".jpeg" => MagickFormat.Jpeg,
            ".png" => MagickFormat.Png,
            ".webp" => MagickFormat.WebP,
            ".avif" => MagickFormat.Avif,
            ".heic" or ".heif" => MagickFormat.Heic,
            ".gif" => MagickFormat.Gif,
            ".bmp" => MagickFormat.Bmp,
            ".tif" or ".tiff" => MagickFormat.Tiff,
            _ => null
        };

    private static (uint Width, uint Height, MagickFormat Format, ColorSpace ColorSpace) PingHeader(string fullPath)
    {
        using var stream = OpenReadStream(fullPath);
        try
        {
            var info = new MagickImageInfo(stream);
            return (info.Width, info.Height, info.Format, info.ColorSpace);
        }
        catch (MagickException)
        {
            var hint = TryGetFormatHintFromExtension(fullPath);
            if (hint is null)
                throw;

            stream.Position = 0;
            using var pingImage = new MagickImage();
            pingImage.Ping(stream, new MagickReadSettings { Format = hint.Value });
            return (pingImage.Width, pingImage.Height, pingImage.Format, pingImage.ColorSpace);
        }
    }

    private static int PingCollectionCount(string fullPath)
    {
        using var stream = OpenReadStream(fullPath);
        try
        {
            using var collection = new MagickImageCollection();
            collection.Ping(stream);
            return Math.Max(1, collection.Count);
        }
        catch (MagickException)
        {
            var hint = TryGetFormatHintFromExtension(fullPath);
            if (hint is null)
                throw;

            stream.Position = 0;
            using var collection = new MagickImageCollection();
            collection.Ping(stream, new MagickReadSettings { Format = hint.Value });
            return Math.Max(1, collection.Count);
        }
    }

    private static MagickImage ReadImage(string fullPath)
    {
        using var stream = OpenReadStream(fullPath);
        try
        {
            return new MagickImage(stream);
        }
        catch (MagickException)
        {
            var hint = TryGetFormatHintFromExtension(fullPath);
            if (hint is null)
                throw;

            stream.Position = 0;
            return new MagickImage(stream, new MagickReadSettings { Format = hint.Value });
        }
    }

    private static MagickImageCollection ReadImageCollection(string fullPath)
    {
        using var stream = OpenReadStream(fullPath);
        try
        {
            return new MagickImageCollection(stream);
        }
        catch (MagickException)
        {
            var hint = TryGetFormatHintFromExtension(fullPath);
            if (hint is null)
                throw;

            stream.Position = 0;
            return new MagickImageCollection(stream, new MagickReadSettings { Format = hint.Value });
        }
    }

    private static bool HasMetadataProfiles(IMagickImage<byte> image) =>
        image.GetExifProfile() is not null ||
        image.GetIptcProfile() is not null ||
        image.GetXmpProfile() is not null;

    private static string NormalizeImageFormatName(MagickFormat fmt) => fmt switch
    {
        MagickFormat.Jpg or MagickFormat.Jpeg or MagickFormat.Pjpeg => "JPEG",
        MagickFormat.Png or MagickFormat.Png8 or MagickFormat.Png24 or MagickFormat.Png32 or MagickFormat.Png64 or MagickFormat.Png00 => "PNG",
        MagickFormat.WebP => "WEBP",
        MagickFormat.Avif => "AVIF",
        MagickFormat.Heic or MagickFormat.Heif => "HEIC",
        MagickFormat.Gif or MagickFormat.Gif87 => "GIF",
        MagickFormat.Bmp or MagickFormat.Bmp2 or MagickFormat.Bmp3 => "BMP",
        MagickFormat.Tif or MagickFormat.Tiff or MagickFormat.Tiff64 => "TIFF",
        MagickFormat.Ico or MagickFormat.Icon => "ICO",
        _ => fmt.ToString().ToUpperInvariant()
    };

    public static bool TryValidateImageFile(
        string filePath,
        string? expectedExtension,
        out string? detectedExtension,
        out string? errorReason)
    {
        detectedExtension = null;
        errorReason = null;

        EnsureResourceLimitsConfigured();

        if (!IsAllowedLocalImagePath(filePath))
        {
            errorReason = "Image path is missing or invalid.";
            return false;
        }

        var fullPath = Path.GetFullPath(filePath.Trim());
        var fi = new FileInfo(fullPath);
        if (!fi.Exists || fi.Length < 8)
        {
            errorReason = "Downloaded image file is empty or too small to be a valid image.";
            return false;
        }

        try
        {
            if (!TryDetectAndCheckImageBinaryStructure(fullPath, fi.Length, out detectedExtension, out errorReason))
                return false;

            if (!string.IsNullOrWhiteSpace(expectedExtension))
            {
                var normalizedExpected = NormalizeImageExtension(expectedExtension);
                if (!string.IsNullOrWhiteSpace(normalizedExpected) &&
                    !string.Equals(detectedExtension, normalizedExpected, StringComparison.OrdinalIgnoreCase))
                {
                    errorReason = $"Image binary format ({detectedExtension}) does not match expected format ({normalizedExpected}).";
                    return false;
                }
            }

            // Bounded header ping + full pixel decode via Magick.NET (ResourceLimits enforced)
            var (headerWidth, headerHeight, _, _) = PingHeader(fullPath);
            if (headerWidth == 0 || headerHeight == 0 ||
                headerWidth > DefaultMaxImageDimension || headerHeight > DefaultMaxImageDimension ||
                (ulong)headerWidth * headerHeight > DefaultMaxImageArea)
            {
                errorReason = "Image dimensions are invalid or exceed safety limits.";
                return false;
            }

            using var image = ReadImage(fullPath);
            if (image.Width == 0 || image.Height == 0)
            {
                errorReason = "Decoded image has zero dimensions.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            errorReason = $"Image decode validation failed: {ex.Message}";
            return false;
        }
    }

    private static string NormalizeImageExtension(string ext) =>
        FilenameSanitizer.SanitizeExtension(ext, string.Empty) switch
        {
            "jpeg" => "jpg",
            "tif" => "tiff",
            "heif" => "heic",
            var other => other
        };

    private static bool TryDetectAndCheckImageBinaryStructure(
        string fullPath,
        long fileLength,
        out string? detectedExt,
        out string? errorReason)
    {
        detectedExt = null;
        errorReason = null;

        var headerLen = (int)Math.Min(32, fileLength);
        var header = new byte[headerLen];
        var tailLen = (int)Math.Min(64, fileLength);
        var tail = new byte[tailLen];

        using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var readHead = fs.Read(header, 0, headerLen);
            if (readHead < 8)
            {
                errorReason = "Image header is truncated.";
                return false;
            }

            fs.Seek(fileLength - tailLen, SeekOrigin.Begin);
            _ = fs.Read(tail, 0, tailLen);
        }

        // PNG: 89 50 4E 47 0D 0A 1A 0A + must terminate with IEND chunk
        if (headerLen >= 8 &&
            header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47 &&
            header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
        {
            detectedExt = "png";
            ReadOnlySpan<byte> iend = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];
            if (tail.AsSpan().IndexOf(iend) < 0)
            {
                errorReason = "PNG stream is truncated (missing IEND trailer).";
                return false;
            }
            return true;
        }

        // JPEG: FF D8 FF + must end with EOI marker FF D9
        if (headerLen >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
        {
            detectedExt = "jpg";
            ReadOnlySpan<byte> eoi = [0xFF, 0xD9];
            if (tail.AsSpan().LastIndexOf(eoi) < 0)
            {
                errorReason = "JPEG stream is truncated (missing EOI marker).";
                return false;
            }
            return true;
        }

        // GIF: GIF87a / GIF89a + trailer 0x3B
        if (headerLen >= 6 &&
            header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F' &&
            header[3] == (byte)'8' && (header[4] == (byte)'7' || header[4] == (byte)'9') &&
            header[5] == (byte)'a')
        {
            detectedExt = "gif";
            if (tail.AsSpan().LastIndexOf((byte)0x3B) < 0)
            {
                errorReason = "GIF stream is truncated (missing trailer byte).";
                return false;
            }
            return true;
        }

        // WebP: RIFF <size> WEBP
        if (headerLen >= 12 &&
            header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
            header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
        {
            detectedExt = "webp";
            var riffPayloadSize = BitConverter.ToUInt32(header, 4);
            if (fileLength < 8L + riffPayloadSize)
            {
                errorReason = "WebP RIFF container is truncated.";
                return false;
            }
            return true;
        }

        // BMP: BM + declared size check
        if (headerLen >= 14 && header[0] == (byte)'B' && header[1] == (byte)'M')
        {
            detectedExt = "bmp";
            var declaredSize = BitConverter.ToUInt32(header, 2);
            if (declaredSize >= 14 && fileLength < declaredSize)
            {
                errorReason = "BMP image file is truncated.";
                return false;
            }
            return true;
        }

        // TIFF: II*\0 or MM\0*
        if (headerLen >= 4 &&
            ((header[0] == 0x49 && header[1] == 0x49 && header[2] == 0x2A && header[3] == 0x00) ||
             (header[0] == 0x4D && header[1] == 0x4D && header[2] == 0x00 && header[3] == 0x2A)))
        {
            detectedExt = "tiff";
            return true;
        }

        // ICO: 00 00 01 00
        if (headerLen >= 6 && header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x01 && header[3] == 0x00)
        {
            detectedExt = "ico";
            return true;
        }

        // ISO BMFF (AVIF / HEIC / HEIF): ....ftyp<brand>
        if (headerLen >= 12 &&
            header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p')
        {
            var brandRegion = System.Text.Encoding.ASCII.GetString(header, 8, headerLen - 8);
            if (brandRegion.Contains("avif", StringComparison.OrdinalIgnoreCase) ||
                brandRegion.Contains("avis", StringComparison.OrdinalIgnoreCase))
            {
                detectedExt = "avif";
                return true;
            }

            if (brandRegion.Contains("heic", StringComparison.OrdinalIgnoreCase) ||
                brandRegion.Contains("heix", StringComparison.OrdinalIgnoreCase) ||
                brandRegion.Contains("hevc", StringComparison.OrdinalIgnoreCase) ||
                brandRegion.Contains("mif1", StringComparison.OrdinalIgnoreCase) ||
                brandRegion.Contains("msf1", StringComparison.OrdinalIgnoreCase))
            {
                detectedExt = "heic";
                return true;
            }
        }

        errorReason = "File signature does not match a supported raster image format.";
        return false;
    }

    private static LocalMediaProbeResult CreateInvalidImageProbe(string fullPath, string fileName, long sizeBytes) =>
        new(fullPath, fileName, sizeBytes, 0, null, null, string.Empty, string.Empty, false, false, IsValid: false, IsImage: true);

    private static void SafeDeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }
}
