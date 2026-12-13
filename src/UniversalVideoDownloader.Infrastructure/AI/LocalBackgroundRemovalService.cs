using System.Reflection;
using System.Runtime.InteropServices;
using ImageMagick;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.Infrastructure.AI;

/// <summary>
/// 100% offline AI background removal powered by on-demand SHA-256-verified ONNX Runtime (DirectML GPU + automatic CPU fallback)
/// and permissive open-source models (U²-Netp Apache-2.0, BiRefNet Lite FP16 MIT).
/// Zero native ONNX DLLs or AI models are bundled in the base application installer.
/// </summary>
public sealed class LocalBackgroundRemovalService : ILocalBackgroundRemovalService
{
    private static readonly float[] ImageNetMean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] ImageNetStd = [0.229f, 0.224f, 0.225f];

    private static readonly object ResolverLock = new();
    private static bool _resolverRegistered;
    private static volatile string? _verifiedOnnxRuntimePath;

    private readonly IOptionalComponentManager _components;
    private readonly AiExecutionGate _gate;
    private readonly IDiagnosticsLogger _logger;

    public LocalBackgroundRemovalService(
        IOptionalComponentManager components,
        AiExecutionGate gate,
        IDiagnosticsLogger logger)
    {
        _components = components;
        _gate = gate;
        _logger = logger;
        LocalImageProcessingService.EnsureResourceLimitsConfigured();
    }

    public async Task<BackgroundRemovalResult> RemoveBackgroundAsync(
        BackgroundRemovalRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!LocalImageProcessingService.IsAllowedLocalImagePath(request.InputFilePath))
            return new BackgroundRemovalResult(false, ErrorResourceKey: "Error_FileNotFound");

        var runtimeDll = _components.ResolveVerifiedPath(OptionalComponentIds.OnnxRuntimeDml);
        if (string.IsNullOrWhiteSpace(runtimeDll))
        {
            return new BackgroundRemovalResult(
                false,
                MissingComponentId: OptionalComponentIds.OnnxRuntimeDml,
                ErrorResourceKey: "AiComp_MissingRequired");
        }

        var modelCompId = OptionalComponentIds.ForBackgroundRemovalModel(request.Model);
        var modelPath = _components.ResolveVerifiedPath(modelCompId);
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            return new BackgroundRemovalResult(
                false,
                MissingComponentId: modelCompId,
                ErrorResourceKey: "AiComp_MissingRequired");
        }

        using var _ = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureOnnxDllResolver(runtimeDll);

            var inputFull = Path.GetFullPath(request.InputFilePath);
            var targetDir = !string.IsNullOrWhiteSpace(request.OutputDirectory) && Directory.Exists(request.OutputDirectory)
                ? Path.GetFullPath(request.OutputDirectory)
                : Path.GetDirectoryName(inputFull)!;
            Directory.CreateDirectory(targetDir);

            var inputSize = GetModelInputSize(request.Model);
            progress?.Report((10, "Loading image"));

            using var original = LoadMagickImageSafely(inputFull);
            var origWidth = (int)original.Width;
            var origHeight = (int)original.Height;
            if (origWidth <= 0 || origHeight <= 0)
                return new BackgroundRemovalResult(false, ErrorResourceKey: "Error_ConversionFailure");

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((25, "Preparing tensor"));

            var rgbFloats = BuildNormalizedNchwInput(original, inputSize, inputSize);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((40, "Running ONNX inference"));

            var (alphaMap, usedDirectMl, usedCpuFallback, errorDetails) = RunInferenceWithFallback(
                modelPath,
                rgbFloats,
                inputSize,
                inputSize,
                request.ExecutionPreference,
                request.Model);

            if (alphaMap is null)
            {
                return new BackgroundRemovalResult(
                    false,
                    UsedGpuDirectMl: usedDirectMl,
                    UsedCpuFallback: usedCpuFallback,
                    ErrorResourceKey: "AiBg_InferenceFailed",
                    TechnicalDetails: errorDetails);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((80, "Compositing transparency"));

            var outFormat = request.OutputFormat == ImageFormat.WebP ? ImageFormat.WebP : ImageFormat.Png;
            var outExt = outFormat == ImageFormat.WebP ? "webp" : "png";
            var baseName = FilenameSanitizer.SanitizeSegment(Path.GetFileNameWithoutExtension(inputFull), "image");
            var finalPath = ResolveDestinationPath(targetDir, $"{baseName}_nobg", outExt, request.DuplicatePolicy);
            if (finalPath is null)
                return new BackgroundRemovalResult(false, ErrorResourceKey: "Error_DuplicateFile");

            var tempOut = Path.Combine(targetDir, $".d2u_nobg_{Guid.NewGuid():N}.{outExt}");
            try
            {
                ApplyAlphaMatteAndWrite(original, alphaMap, inputSize, inputSize, tempOut, outFormat, Math.Clamp(request.Quality, 10, 100));
                File.Move(tempOut, finalPath, overwrite: true);

                var outSize = new FileInfo(finalPath).Length;
                progress?.Report((100, "Done"));
                return new BackgroundRemovalResult(
                    Success: true,
                    OutputFilePath: finalPath,
                    OutputSizeBytes: outSize,
                    UsedGpuDirectMl: usedDirectMl,
                    UsedCpuFallback: usedCpuFallback);
            }
            finally
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public static int GetModelInputSize(BackgroundRemovalModel model) => model switch
    {
        BackgroundRemovalModel.BiRefNetLite => 1024,
        _ => 320
    };

    public static float[] BuildNormalizedNchwInput(MagickImage sourceImage, int targetWidth, int targetHeight)
    {
        using var resized = sourceImage.Clone();
        resized.ColorSpace = ColorSpace.sRGB;
        resized.Alpha(AlphaAction.Remove);
        resized.BackgroundColor = MagickColors.White;
        resized.Resize(new MagickGeometry((uint)targetWidth, (uint)targetHeight) { IgnoreAspectRatio = true });

        var rgbBytes = resized.GetPixelsUnsafe().ToByteArray(PixelMapping.RGB)
                       ?? throw new InvalidOperationException("Failed to extract RGB pixel buffer.");

        return NormalizeRgbBytesToNchw(rgbBytes, targetWidth, targetHeight);
    }

    public static float[] NormalizeRgbBytesToNchw(byte[] rgbBytes, int width, int height)
    {
        var pixelCount = width * height;
        var tensor = new float[3 * pixelCount];
        var rOffset = 0;
        var gOffset = pixelCount;
        var bOffset = pixelCount * 2;

        for (var i = 0; i < pixelCount; i++)
        {
            var idx = i * 3;
            tensor[rOffset + i] = ((rgbBytes[idx] / 255.0f) - ImageNetMean[0]) / ImageNetStd[0];
            tensor[gOffset + i] = ((rgbBytes[idx + 1] / 255.0f) - ImageNetMean[1]) / ImageNetStd[1];
            tensor[bOffset + i] = ((rgbBytes[idx + 2] / 255.0f) - ImageNetMean[2]) / ImageNetStd[2];
        }

        return tensor;
    }

    public static byte[] NormalizeMaskToAlphaBytes(ReadOnlySpan<float> rawMask, bool applySigmoidIfLogits)
    {
        var count = rawMask.Length;
        var alpha = new byte[count];
        if (count == 0)
            return alpha;

        float min = float.MaxValue;
        float max = float.MinValue;
        for (var i = 0; i < count; i++)
        {
            var v = rawMask[i];
            if (float.IsNaN(v) || float.IsInfinity(v))
                v = 0f;
            if (v < min) min = v;
            if (v > max) max = v;
        }

        var useSigmoid = applySigmoidIfLogits && (min < -0.05f || max > 1.05f);
        if (useSigmoid)
        {
            for (var i = 0; i < count; i++)
            {
                var v = Math.Clamp(rawMask[i], -20f, 20f);
                var prob = 1.0f / (1.0f + MathF.Exp(-v));
                alpha[i] = (byte)Math.Clamp((int)MathF.Round(prob * 255.0f), 0, 255);
            }
            return alpha;
        }

        var span = max - min;
        if (span < 1e-6f)
        {
            var constant = (byte)(max >= 0.5f ? 255 : 0);
            Array.Fill(alpha, constant);
            return alpha;
        }

        for (var i = 0; i < count; i++)
        {
            var norm = (rawMask[i] - min) / span;
            alpha[i] = (byte)Math.Clamp((int)MathF.Round(norm * 255.0f), 0, 255);
        }

        return alpha;
    }

    private (byte[]? AlphaBytes, bool UsedDirectMl, bool UsedCpuFallback, string? ErrorDetails) RunInferenceWithFallback(
        string modelPath,
        float[] nchwInput,
        int width,
        int height,
        AiExecutionPreference preference,
        BackgroundRemovalModel model)
    {
        var tryGpuFirst = preference != AiExecutionPreference.CpuOnly;

        if (tryGpuFirst)
        {
            try
            {
                var alpha = ExecuteOnnxSession(modelPath, nchwInput, width, height, useDirectMl: true, model);
                return (alpha, UsedDirectMl: true, UsedCpuFallback: false, null);
            }
            catch (Exception gpuEx)
            {
                _logger.Warn("AI.BgRemoval", $"DirectML execution failed ({gpuEx.Message}); falling back to CPU.");
                try
                {
                    var alphaCpu = ExecuteOnnxSession(modelPath, nchwInput, width, height, useDirectMl: false, model);
                    return (alphaCpu, UsedDirectMl: false, UsedCpuFallback: true, null);
                }
                catch (Exception cpuEx)
                {
                    _logger.Error("AI.BgRemoval", "CPU fallback inference also failed", cpuEx);
                    return (null, false, true, $"DirectML: {gpuEx.Message} | CPU: {cpuEx.Message}");
                }
            }
        }

        try
        {
            var alpha = ExecuteOnnxSession(modelPath, nchwInput, width, height, useDirectMl: false, model);
            return (alpha, UsedDirectMl: false, UsedCpuFallback: false, null);
        }
        catch (Exception ex)
        {
            _logger.Error("AI.BgRemoval", "ONNX CPU inference failed", ex);
            return (null, false, false, ex.Message);
        }
    }

    private static byte[] ExecuteOnnxSession(
        string modelPath,
        float[] nchwInput,
        int width,
        int height,
        bool useDirectMl,
        BackgroundRemovalModel model)
    {
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableMemoryPattern = !useDirectMl
        };

        if (useDirectMl)
        {
            options.AppendExecutionProvider_DML(0);
        }
        else
        {
            options.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount - 1, 1, 8);
        }

        using var session = new InferenceSession(modelPath, options);
        var inputEntry = session.InputMetadata.First();
        var inputName = inputEntry.Key;
        var inputMeta = inputEntry.Value;

        NamedOnnxValue namedInput;
        if (inputMeta.ElementDataType == TensorElementType.Float16)
        {
            var halfData = new Float16[nchwInput.Length];
            for (var i = 0; i < nchwInput.Length; i++)
                halfData[i] = new Float16(BitConverter.HalfToUInt16Bits((Half)nchwInput[i]));

            var halfTensor = new DenseTensor<Float16>(halfData, [1, 3, height, width]);
            namedInput = NamedOnnxValue.CreateFromTensor(inputName, halfTensor);
        }
        else
        {
            var floatTensor = new DenseTensor<float>(nchwInput, [1, 3, height, width]);
            namedInput = NamedOnnxValue.CreateFromTensor(inputName, floatTensor);
        }

        using var results = session.Run([namedInput]);
        // U²-Netp outputs d0..d6 where the first output (d0) is the fused matte; BiRefNet outputs a single or final matte tensor.
        var outputValue = model == BackgroundRemovalModel.U2NetP
            ? results.First()
            : results.Last();

        float[] rawFloatMask;
        if (outputValue.ElementType == TensorElementType.Float16)
        {
            var halfOut = outputValue.AsTensor<Float16>();
            rawFloatMask = new float[(int)halfOut.Length];
            var idx = 0;
            foreach (var h in halfOut)
                rawFloatMask[idx++] = (float)BitConverter.UInt16BitsToHalf(h.value);
        }
        else
        {
            var floatOut = outputValue.AsTensor<float>();
            rawFloatMask = floatOut.ToArray();
        }

        var expectedPixels = width * height;
        if (rawFloatMask.Length > expectedPixels)
            rawFloatMask = rawFloatMask.AsSpan(0, expectedPixels).ToArray();

        return NormalizeMaskToAlphaBytes(rawFloatMask, applySigmoidIfLogits: model == BackgroundRemovalModel.BiRefNetLite);
    }

    private static void ApplyAlphaMatteAndWrite(
        MagickImage original,
        byte[] alphaBytes,
        int maskWidth,
        int maskHeight,
        string outputPath,
        ImageFormat format,
        int quality)
    {
        // Build grayscale matte from normalized alpha bytes and resize with Lanczos to original dimensions
        using var grayMask = new MagickImage();
        grayMask.ReadPixels(alphaBytes, new PixelReadSettings((uint)maskWidth, (uint)maskHeight, StorageType.Char, "I"));
        grayMask.ColorSpace = ColorSpace.Gray;
        grayMask.FilterType = FilterType.Lanczos;
        grayMask.Resize(new MagickGeometry(original.Width, original.Height) { IgnoreAspectRatio = true });

        using var result = original.Clone();
        result.ColorSpace = ColorSpace.sRGB;
        result.Alpha(AlphaAction.Set);
        result.Composite(grayMask, CompositeOperator.CopyAlpha);

        if (format == ImageFormat.WebP)
        {
            result.Format = MagickFormat.WebP;
            result.Quality = (uint)quality;
        }
        else
        {
            result.Format = MagickFormat.Png32;
        }

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        result.Write(fs);
    }

    private static MagickImage LoadMagickImageSafely(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var img = new MagickImage();
        img.Read(fs);
        img.AutoOrient();
        return img;
    }

    public static void EnsureOnnxDllResolver(string verifiedOnnxRuntimeDllPath)
    {
        _verifiedOnnxRuntimePath = Path.GetFullPath(verifiedOnnxRuntimeDllPath);
        if (_resolverRegistered)
            return;

        lock (ResolverLock)
        {
            if (_resolverRegistered)
                return;

            NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, ResolveOnnxNativeLibrary);
            _resolverRegistered = true;
        }
    }

    private static IntPtr ResolveOnnxNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName.Equals("onnxruntime", StringComparison.OrdinalIgnoreCase) ||
            libraryName.Equals("onnxruntime.dll", StringComparison.OrdinalIgnoreCase))
        {
            var path = _verifiedOnnxRuntimePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                // Ensure sibling providers shared DLL is searchable if present
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    var shared = Path.Combine(dir, "onnxruntime_providers_shared.dll");
                    if (File.Exists(shared))
                        NativeLibrary.TryLoad(shared, out _);
                }

                if (NativeLibrary.TryLoad(path, out var handle))
                    return handle;
            }
        }

        return IntPtr.Zero;
    }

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
