using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ImageMagick;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.AI;

/// <summary>
/// 100% offline 2x / 4x image upscaler powered by on-demand SHA-256-verified Real-ESRGAN (ncnn-vulkan)
/// with strict output-dimension protection, Vulkan availability check, VRAM tile-size fallback, and atomic output.
/// </summary>
public sealed partial class LocalImageUpscaleService : ILocalImageUpscaleService
{
    public const int MaxOutputSidePixels = 16_384;
    public const long MaxOutputAreaPixels = 128_000_000L; // 128 MP ceiling against OOM/VRAM exhaustion

    private static readonly HashSet<string> NativeInputExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp"
    };

    [GeneratedRegex(@"(\d{1,3}(?:\.\d+)?)\s*%", RegexOptions.Compiled)]
    private static partial Regex ProgressPercentRegex();

    private readonly IOptionalComponentManager _components;
    private readonly ILocalImageProcessingService _imageService;
    private readonly ProcessRunner _runner;
    private readonly AiExecutionGate _gate;
    private readonly IDiagnosticsLogger _logger;

    public LocalImageUpscaleService(
        IOptionalComponentManager components,
        ILocalImageProcessingService imageService,
        ProcessRunner runner,
        AiExecutionGate gate,
        IDiagnosticsLogger logger)
    {
        _components = components;
        _imageService = imageService;
        _runner = runner;
        _gate = gate;
        _logger = logger;
        LocalImageProcessingService.EnsureResourceLimitsConfigured();
    }

    public async Task<ImageUpscaleResult> UpscaleAsync(
        ImageUpscaleRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!LocalImageProcessingService.IsAllowedLocalImagePath(request.InputFilePath))
            return new ImageUpscaleResult(false, ErrorResourceKey: "Error_FileNotFound");

        var exePath = _components.ResolveVerifiedPath(OptionalComponentIds.RealEsrganVulkan);
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new ImageUpscaleResult(
                false,
                MissingComponentId: OptionalComponentIds.RealEsrganVulkan,
                ErrorResourceKey: "AiComp_MissingRequired");
        }

        if (!IsVulkanRuntimeAvailable())
        {
            return new ImageUpscaleResult(false, ErrorResourceKey: "AiUpscale_VulkanUnavailable");
        }

        var probe = await _imageService.ProbeImageAsync(request.InputFilePath, cancellationToken).ConfigureAwait(false);
        if (probe is null || !probe.IsValid || probe.Width is not > 0 || probe.Height is not > 0)
            return new ImageUpscaleResult(false, ErrorResourceKey: "Error_ConversionFailure");

        var dimCheck = ValidateOutputDimensions(probe.Width.Value, probe.Height.Value, request.Scale);
        if (!dimCheck.IsValid)
        {
            return new ImageUpscaleResult(
                false,
                ErrorResourceKey: "AiUpscale_OutputTooLarge",
                TechnicalDetails: $"{dimCheck.TargetWidth}x{dimCheck.TargetHeight}");
        }

        using var _ = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);

        var inputFull = Path.GetFullPath(request.InputFilePath);
        var targetDir = !string.IsNullOrWhiteSpace(request.OutputDirectory) && Directory.Exists(request.OutputDirectory)
            ? Path.GetFullPath(request.OutputDirectory)
            : Path.GetDirectoryName(inputFull)!;
        Directory.CreateDirectory(targetDir);

        var modelsDir = Path.Combine(Path.GetDirectoryName(exePath)!, "models");
        var (modelName, internalScale, needsPostDownscale) = SelectModelAndInternalScale(request.Model, request.Scale);
        var outFormat = request.OutputFormat switch
        {
            ImageFormat.Jpg => ImageFormat.Jpg,
            ImageFormat.WebP => ImageFormat.WebP,
            _ => ImageFormat.Png
        };
        var outExt = outFormat switch
        {
            ImageFormat.Jpg => "jpg",
            ImageFormat.WebP => "webp",
            _ => "png"
        };

        var tempDir = Path.Combine(Path.GetTempPath(), $"d2u_esrgan_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            progress?.Report((5, "Preparing image"));
            var effectiveInput = inputFull;
            if (!NativeInputExtensions.Contains(Path.GetExtension(inputFull)))
            {
                effectiveInput = Path.Combine(tempDir, "input.png");
                await Task.Run(() =>
                {
                    using var fs = new FileStream(inputFull, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var img = new MagickImage();
                    img.Read(fs);
                    img.AutoOrient();
                    img.Format = MagickFormat.Png;
                    using var outFs = new FileStream(effectiveInput, FileMode.Create, FileAccess.Write, FileShare.None);
                    img.Write(outFs);
                }, cancellationToken).ConfigureAwait(false);
            }

            var rawOutExt = needsPostDownscale ? "png" : outExt;
            var rawOutPath = Path.Combine(tempDir, $"upscaled.{rawOutExt}");
            var tileAttempts = request.TileSize >= 32
                ? new[] { request.TileSize, 64 }
                : new[] { 0, 128, 64 };

            var usedReducedTileFallback = false;
            int exitCode = -1;
            string lastStderr = string.Empty;

            for (var attempt = 0; attempt < tileAttempts.Length; attempt++)
            {
                var tile = tileAttempts[attempt];
                if (attempt > 0)
                {
                    usedReducedTileFallback = true;
                    progress?.Report((10, $"VRAM tile={tile}"));
                }

                var args = BuildRealEsrganArguments(effectiveInput, rawOutPath, modelsDir, modelName, internalScale, rawOutExt, tile);
                var stderrSb = new StringBuilder();

                exitCode = await _runner.RunStreamingAsync(
                    exePath,
                    args,
                    onStdoutLine: line =>
                    {
                        if (TryParseRealEsrganProgress(line, out var pct))
                            progress?.Report((10 + pct * 0.80, $"{pct:F0}%"));
                    },
                    onStderrLine: line =>
                    {
                        stderrSb.AppendLine(line);
                        if (TryParseRealEsrganProgress(line, out var pct))
                            progress?.Report((10 + pct * 0.80, $"{pct:F0}%"));
                    },
                    workingDirectory: Path.GetDirectoryName(exePath),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                lastStderr = stderrSb.ToString();
                if (exitCode == 0 && File.Exists(rawOutPath))
                    break;

                if (IsVulkanMissingError(lastStderr))
                {
                    return new ImageUpscaleResult(false, ErrorResourceKey: "AiUpscale_VulkanUnavailable", TechnicalDetails: lastStderr);
                }

                if (!IsVramExhaustedError(lastStderr))
                    break;
            }

            if (exitCode != 0 || !File.Exists(rawOutPath))
            {
                _logger.Error("AI.Upscale", $"Real-ESRGAN failed (exit={exitCode}): {lastStderr}");
                var errKey = IsVramExhaustedError(lastStderr)
                    ? "AiUpscale_VramExceeded"
                    : "AiUpscale_Failed";
                return new ImageUpscaleResult(
                    false,
                    UsedReducedTileFallback: usedReducedTileFallback,
                    ErrorResourceKey: errKey,
                    TechnicalDetails: lastStderr);
            }

            var baseName = FilenameSanitizer.SanitizeSegment(Path.GetFileNameWithoutExtension(inputFull), "image");
            var finalPath = ResolveDestinationPath(targetDir, $"{baseName}_{(int)request.Scale}x", outExt, request.DuplicatePolicy);
            if (finalPath is null)
                return new ImageUpscaleResult(false, ErrorResourceKey: "Error_DuplicateFile");

            var tempFinal = Path.Combine(targetDir, $".d2u_up_{Guid.NewGuid():N}.{outExt}");
            try
            {
                if (needsPostDownscale)
                {
                    progress?.Report((92, "Finalizing 2x"));
                    await Task.Run(() =>
                    {
                        using var fs = new FileStream(rawOutPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var img = new MagickImage();
                        img.Read(fs);
                        img.FilterType = FilterType.Lanczos;
                        img.Resize(new MagickGeometry((uint)dimCheck.TargetWidth, (uint)dimCheck.TargetHeight) { IgnoreAspectRatio = true });
                        img.Format = outFormat switch
                        {
                            ImageFormat.Jpg => MagickFormat.Jpeg,
                            ImageFormat.WebP => MagickFormat.WebP,
                            _ => MagickFormat.Png
                        };
                        if (outFormat is ImageFormat.Jpg or ImageFormat.WebP)
                            img.Quality = 92;
                        using var outFs = new FileStream(tempFinal, FileMode.Create, FileAccess.Write, FileShare.None);
                        img.Write(outFs);
                    }, cancellationToken).ConfigureAwait(false);
                    File.Move(tempFinal, finalPath, overwrite: true);
                }
                else
                {
                    File.Copy(rawOutPath, tempFinal, overwrite: true);
                    File.Move(tempFinal, finalPath, overwrite: true);
                }

                var finalInfo = new FileInfo(finalPath);
                progress?.Report((100, "Done"));
                return new ImageUpscaleResult(
                    Success: true,
                    OutputFilePath: finalPath,
                    OutputWidth: dimCheck.TargetWidth,
                    OutputHeight: dimCheck.TargetHeight,
                    OutputSizeBytes: finalInfo.Length,
                    UsedReducedTileFallback: usedReducedTileFallback);
            }
            finally
            {
                try { if (File.Exists(tempFinal)) File.Delete(tempFinal); } catch { }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("AI.Upscale", "Unexpected image upscale error", ex);
            return new ImageUpscaleResult(false, ErrorResourceKey: "AiUpscale_Failed", TechnicalDetails: ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static (bool IsValid, int TargetWidth, int TargetHeight) ValidateOutputDimensions(
        int inputWidth,
        int inputHeight,
        ImageUpscaleScale scale)
    {
        if (inputWidth <= 0 || inputHeight <= 0)
            return (false, 0, 0);

        var factor = (int)scale;
        var targetW = (long)inputWidth * factor;
        var targetH = (long)inputHeight * factor;
        var area = targetW * targetH;

        var ok = targetW <= MaxOutputSidePixels &&
                 targetH <= MaxOutputSidePixels &&
                 area <= MaxOutputAreaPixels;

        return (ok, (int)Math.Min(int.MaxValue, targetW), (int)Math.Min(int.MaxValue, targetH));
    }

    public static (string ModelName, int InternalScale, bool NeedsPostDownscale) SelectModelAndInternalScale(
        ImageUpscaleModel model,
        ImageUpscaleScale scale) =>
        (model, scale) switch
        {
            (ImageUpscaleModel.Anime, ImageUpscaleScale.X2) => ("realesr-animevideov3-x2", 2, false),
            (ImageUpscaleModel.Anime, ImageUpscaleScale.X4) => ("realesrgan-x4plus-anime", 4, false),
            (ImageUpscaleModel.General, ImageUpscaleScale.X2) => ("realesrgan-x4plus", 4, true),
            _ => ("realesrgan-x4plus", 4, false)
        };

    public static IReadOnlyList<string> BuildRealEsrganArguments(
        string inputPath,
        string outputPath,
        string modelsDir,
        string modelName,
        int scale,
        string formatExt,
        int tileSize = 0)
    {
        var args = new List<string>
        {
            "-i", inputPath,
            "-o", outputPath,
            "-m", modelsDir,
            "-n", modelName,
            "-s", Math.Clamp(scale, 2, 4).ToString(CultureInfo.InvariantCulture),
            "-f", formatExt
        };

        if (tileSize >= 32)
        {
            args.Add("-t");
            args.Add(tileSize.ToString(CultureInfo.InvariantCulture));
        }

        return args;
    }

    public static bool TryParseRealEsrganProgress(string? line, out double percent)
    {
        percent = 0;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var m = ProgressPercentRegex().Match(line);
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            percent = Math.Clamp(parsed, 0, 100);
            return true;
        }

        return false;
    }

    public static bool IsVulkanRuntimeAvailable()
    {
        try
        {
            if (NativeLibrary.TryLoad("vulkan-1.dll", out var handle))
            {
                NativeLibrary.Free(handle);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsVulkanMissingError(string? stderr) =>
        !string.IsNullOrWhiteSpace(stderr) &&
        (stderr.Contains("vkCreateInstance failed", StringComparison.OrdinalIgnoreCase) ||
         stderr.Contains("vkEnumeratePhysicalDevices failed", StringComparison.OrdinalIgnoreCase) ||
         stderr.Contains("no vulkan", StringComparison.OrdinalIgnoreCase) ||
         stderr.Contains("invalid gpu device", StringComparison.OrdinalIgnoreCase));

    public static bool IsVramExhaustedError(string? stderr) =>
        !string.IsNullOrWhiteSpace(stderr) &&
        (stderr.Contains("vkAllocateMemory failed", StringComparison.OrdinalIgnoreCase) ||
         stderr.Contains("out of device memory", StringComparison.OrdinalIgnoreCase) ||
         stderr.Contains("ERROR_OUT_OF_DEVICE_MEMORY", StringComparison.OrdinalIgnoreCase) ||
         stderr.Contains("out of memory", StringComparison.OrdinalIgnoreCase));

    private static string? ResolveDestinationPath(string directory, string baseName, string ext, DuplicateFilePolicy policy)
    {
        var candidate = Path.Combine(directory, $"{baseName}.{ext}");
        if (!File.Exists(candidate) || policy == DuplicateFilePolicy.Overwrite)
            return candidate;
        if (policy == DuplicateFilePolicy.Skip)
            return null;

        for (var i = 2; i < 1000; i++)
        {
            var next = Path.Combine(directory, $"{baseName} ({i}).{ext}");
            if (!File.Exists(next))
                return next;
        }

        return Path.Combine(directory, $"{baseName}_{Guid.NewGuid():N}.{ext}");
    }
}
