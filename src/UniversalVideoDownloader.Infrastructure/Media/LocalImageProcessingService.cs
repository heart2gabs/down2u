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
                if (request.TargetSizeKb is > 0)
                {
                    var targetBytes = request.TargetSizeKb.Value * 1024L;
                    outputBytes = CompressToTargetSize(sourceImage, magickFormat, targetBytes, request.StripMetadata, progress, cancellationToken);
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
                    var candidate = EncodeSingleFrame((MagickImage)scaled, format, 45, stripMetadata, paletteColors: null);
                    if (smallest is null || candidate.Length < smallest.Length)
                        smallest = candidate;
                    if (candidate.Length <= targetBytes)
                        return candidate;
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
