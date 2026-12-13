using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.Media;

/// <summary>
/// Offline local FFmpeg media converter, editor-prep pipeline &amp; size-target compressor
/// (Discord 10 MB, WhatsApp 25 MB, custom target MB, lossless trim, HDR-&gt;SDR BT.709 + CFR,
/// -14 LUFS loudness normalization, resolution downscale, clip concatenation, lossless MP4 remux,
/// audio extraction, mute, animated GIF/WebP, and clean native-resolution frame capture).
/// Enforces R2 security: verified co-located FFmpeg/FFprobe binaries, ArgumentList without shell,
/// and strict '-protocol_whitelist file,pipe'.
/// </summary>
public sealed class LocalMediaConverterService : ILocalMediaConverterService
{
    private readonly DependencyManager _dependencies;
    private readonly IHardwareAccelerationDetector _hwDetector;
    private readonly ProcessRunner _runner;
    private readonly IDiagnosticsLogger _logger;

    public static readonly HashSet<string> SupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".flv", ".wmv", ".m4v", ".ts", ".mts", ".3gp", ".ogv"
    };

    public static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma", ".aiff", ".aif", ".alac"
    };

    public static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".avif", ".heic", ".heif", ".bmp", ".tiff", ".tif", ".ico", ".gif"
    };

    public static readonly HashSet<string> SupportedMediaExtensions = new(
        SupportedVideoExtensions.Concat(SupportedAudioExtensions).Concat(SupportedImageExtensions),
        StringComparer.OrdinalIgnoreCase);

    public static bool IsSupportedImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && SupportedImageExtensions.Contains(ext);
    }

    public static bool IsSupportedAudioFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && SupportedAudioExtensions.Contains(ext);
    }

    public static bool IsSupportedVideoFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && SupportedVideoExtensions.Contains(ext);
    }

    public static MediaCategory DetectMediaCategory(string? path)
    {
        if (IsSupportedImageFile(path)) return MediaCategory.Image;
        if (IsSupportedAudioFile(path)) return MediaCategory.Audio;
        if (IsSupportedVideoFile(path)) return MediaCategory.Video;
        return MediaCategory.Auto;
    }

    public LocalMediaConverterService(
        DependencyManager dependencies,
        IHardwareAccelerationDetector hwDetector,
        ProcessRunner runner,
        IDiagnosticsLogger logger)
    {
        _dependencies = dependencies;
        _hwDetector = hwDetector;
        _runner = runner;
        _logger = logger;
    }

    public static bool IsSupportedMediaFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && SupportedMediaExtensions.Contains(ext);
    }

    public static List<string> ExpandSupportedMediaPaths(IEnumerable<string> paths, int maxFiles = 50)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in paths)
        {
            if (results.Count >= maxFiles || string.IsNullOrWhiteSpace(raw))
                continue;

            try
            {
                if (File.Exists(raw) && IsSupportedMediaFile(raw))
                {
                    var full = Path.GetFullPath(raw);
                    if (seen.Add(full))
                        results.Add(full);
                }
                else if (Directory.Exists(raw))
                {
                    foreach (var file in Directory.EnumerateFiles(raw))
                    {
                        if (results.Count >= maxFiles)
                            break;
                        if (IsSupportedMediaFile(file))
                        {
                            var full = Path.GetFullPath(file);
                            if (seen.Add(full))
                                results.Add(full);
                        }
                    }
                }
            }
            catch
            {
                // Ignore inaccessible paths
            }
        }

        return results;
    }

    public async Task<LocalMediaProbeResult?> ProbeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        var fullPath = Path.GetFullPath(filePath);
        var fileInfo = new FileInfo(fullPath);

        if (!_dependencies.TryResolveVerifiedFfmpegPair(out _, out var ffprobePath, out _))
        {
            return new LocalMediaProbeResult(
                fullPath, fileInfo.Name, fileInfo.Length, 0, null, null, string.Empty, string.Empty, true, true);
        }

        var args = new[]
        {
            "-v", "quiet",
            "-protocol_whitelist", "file,pipe",
            "-print_format", "json",
            "-show_format",
            "-show_streams",
            fullPath
        };

        var res = await _runner.RunBufferedAsync(ffprobePath, args, timeout: TimeSpan.FromSeconds(20), cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StandardOutput))
        {
            return new LocalMediaProbeResult(
                fullPath, fileInfo.Name, fileInfo.Length, 0, null, null, string.Empty, string.Empty, false, false, IsValid: false);
        }

        return ParseFfprobeJson(res.StandardOutput, fullPath, fileInfo.Name, fileInfo.Length, _logger);
    }

    public static LocalMediaProbeResult ParseFfprobeJson(
        string json,
        string fullPath,
        string fileName,
        long fileSizeBytes,
        IDiagnosticsLogger? logger = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            double duration = 0;
            long? bitrateBps = null;
            string? containerFormat = null;
            if (root.TryGetProperty("format", out var fmt) && fmt.ValueKind == JsonValueKind.Object)
            {
                if (fmt.TryGetProperty("duration", out var durEl) &&
                    double.TryParse(durEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedDur) &&
                    parsedDur > 0)
                {
                    duration = parsedDur;
                }

                if (fmt.TryGetProperty("bit_rate", out var brEl) &&
                    long.TryParse(brEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBr) &&
                    parsedBr > 0)
                {
                    bitrateBps = parsedBr;
                }

                if (fmt.TryGetProperty("format_long_name", out var flnEl) && flnEl.ValueKind == JsonValueKind.String)
                    containerFormat = flnEl.GetString();
                else if (fmt.TryGetProperty("format_name", out var fnEl) && fnEl.ValueKind == JsonValueKind.String)
                    containerFormat = fnEl.GetString();
            }

            int? width = null;
            int? height = null;
            var vcodec = string.Empty;
            var acodec = string.Empty;
            var hasVideo = false;
            var hasAudio = false;
            double? fps = null;
            string? colorSpace = null;
            string? colorTransfer = null;
            string? colorPrimaries = null;
            string? pixelFormat = null;
            var isHdr = false;
            var isVfr = false;
            int? audioSampleRate = null;
            int? audioChannels = null;

            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in streams.EnumerateArray())
                {
                    var codecType = s.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
                    var codecName = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? string.Empty : string.Empty;

                    if (codecType == "video" && !hasVideo)
                    {
                        // Ignore embedded album art images on MP3/FLAC files
                        var isAttachedPic = s.TryGetProperty("disposition", out var disp) &&
                                            disp.TryGetProperty("attached_pic", out var ap) &&
                                            ap.ValueKind == JsonValueKind.Number &&
                                            ap.GetInt32() == 1;
                        if (!isAttachedPic)
                        {
                            hasVideo = true;
                            vcodec = codecName;
                            if (s.TryGetProperty("width", out var w) && w.TryGetInt32(out var wi)) width = wi;
                            if (s.TryGetProperty("height", out var h) && h.TryGetInt32(out var hi)) height = hi;

                            var avgFps = s.TryGetProperty("avg_frame_rate", out var avgEl) ? ParseFrameRate(avgEl.GetString()) : null;
                            var rFps = s.TryGetProperty("r_frame_rate", out var rEl) ? ParseFrameRate(rEl.GetString()) : null;
                            fps = avgFps is > 0 and <= 240 ? avgFps : rFps is > 0 and <= 240 ? rFps : null;

                            if (avgFps is > 0 && rFps is > 0)
                            {
                                var relDiff = Math.Abs(rFps.Value - avgFps.Value) / Math.Max(avgFps.Value, 1.0);
                                isVfr = relDiff > 0.025 || (rFps.Value > 120 && avgFps.Value <= 65);
                            }

                            colorSpace = GetJsonString(s, "color_space");
                            colorTransfer = GetJsonString(s, "color_transfer");
                            colorPrimaries = GetJsonString(s, "color_primaries");
                            pixelFormat = GetJsonString(s, "pix_fmt");

                            isHdr = DetectHdr(colorTransfer, colorPrimaries, colorSpace, pixelFormat, s);
                        }
                    }
                    else if (codecType == "audio" && !hasAudio)
                    {
                        hasAudio = true;
                        acodec = codecName;
                        if (s.TryGetProperty("sample_rate", out var srEl) &&
                            int.TryParse(srEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sr) && sr > 0)
                        {
                            audioSampleRate = sr;
                        }
                        if (s.TryGetProperty("channels", out var chEl) && chEl.TryGetInt32(out var ch) && ch > 0)
                        {
                            audioChannels = ch;
                        }
                    }
                }
            }

            return new LocalMediaProbeResult(
                fullPath,
                fileName,
                fileSizeBytes,
                duration,
                width,
                height,
                vcodec,
                acodec,
                hasVideo,
                hasAudio,
                IsValid: true,
                Fps: fps,
                BitrateBps: bitrateBps,
                ColorSpace: colorSpace,
                ColorTransfer: colorTransfer,
                ColorPrimaries: colorPrimaries,
                PixelFormat: pixelFormat,
                IsHdr: isHdr,
                IsVariableFrameRate: isVfr,
                AudioSampleRate: audioSampleRate,
                AudioChannels: audioChannels,
                ContainerFormat: containerFormat);
        }
        catch (Exception ex)
        {
            logger?.Warn("LocalConverter", $"FFprobe parse failed: {ex.Message}");
            return new LocalMediaProbeResult(
                fullPath, fileName, fileSizeBytes, 0, null, null, string.Empty, string.Empty, false, false, IsValid: false);
        }
    }

    public async Task<LocalConversionResult> ConvertAsync(
        LocalConversionRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.InputFilePath) || !File.Exists(request.InputFilePath))
        {
            return new LocalConversionResult(false, null, 0, 0, "Error_MediaUnavailable", "Input file does not exist.");
        }

        if (request.HasTrimRange)
        {
            var start = Math.Max(0, request.TrimStartSeconds ?? 0);
            if (request.TrimEndSeconds.HasValue && request.TrimEndSeconds.Value <= start)
            {
                return new LocalConversionResult(false, null, 0, 0, "Error_ConversionFailure", "Trim end time must be greater than start time.");
            }
        }

        var inputPath = Path.GetFullPath(request.InputFilePath);
        var inputSize = new FileInfo(inputPath).Length;

        if (!_dependencies.TryResolveVerifiedFfmpegPair(out var ffmpegPath, out var ffprobePath, out _))
        {
            return new LocalConversionResult(false, null, inputSize, 0, "Error_MissingFfmpeg", "Verified FFmpeg and FFprobe binaries were not found.");
        }

        progress?.Report((-1, "Status_Analyzing"));
        var probe = await ProbeAsync(inputPath, cancellationToken).ConfigureAwait(false);
        if (probe is not null && !probe.IsValid)
        {
            return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", "Input media file appears corrupted or unsupported by FFprobe.");
        }

        if (request.Preset is LocalConversionPreset.ExtractAudio or LocalConversionPreset.NormalizeAudioLufs &&
            probe is not null && !probe.HasAudio)
        {
            return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", "Input media file does not contain an audio stream.");
        }

        if (request.Preset == LocalConversionPreset.LosslessTrim &&
            probe is not null && !probe.HasVideo && !probe.HasAudio)
        {
            return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", "Input media file has no playable video or audio stream.");
        }

        if (request.Preset is not (LocalConversionPreset.ExtractAudio or LocalConversionPreset.LosslessTrim or LocalConversionPreset.NormalizeAudioLufs) &&
            probe is not null && !probe.HasVideo)
        {
            return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", "Input media file does not contain a video stream.");
        }

        var durationSec = ResolveEffectiveDuration(request, probe);
        var hasAudioStream = probe?.HasAudio ?? true;
        var targetSizePlan = EvaluateTargetSizePlan(request, durationSec, hasAudioStream);
        if (targetSizePlan.IsTargetSizePreset && durationSec > 0 && !targetSizePlan.IsFeasible)
        {
            var infeasibleDetails =
                $"Estimated minimum output {ByteFormatter.FormatBytes(targetSizePlan.MinEstimatedBytes)} ({targetSizePlan.MinEstimatedBytes} bytes) " +
                $"for {durationSec.ToString("0.#", CultureInfo.InvariantCulture)}s exceeds target limit " +
                $"{ByteFormatter.FormatBytes(targetSizePlan.MaxAllowedBytes)} ({targetSizePlan.MaxAllowedBytes} bytes).";
            _logger.Warn("LocalConverter", $"Target-size preset {request.Preset} infeasible before encode: {infeasibleDetails}");
            return new LocalConversionResult(false, null, inputSize, 0, "Error_TargetSizeExceeded", infeasibleDetails);
        }

        string targetDir;
        string outputExt;
        string outputPath;
        string tempOutputPath;
        var protectedInputs = new ProtectedInputSet([inputPath]);
        try
        {
            targetDir = !string.IsNullOrWhiteSpace(request.OutputDirectory)
                ? Path.GetFullPath(request.OutputDirectory)
                : Path.GetDirectoryName(inputPath)!;
            Directory.CreateDirectory(targetDir);

            string suffix;
            (outputExt, suffix) = ResolveOutputExtensionAndSuffix(request, probe);
            var rawBase = Path.GetFileNameWithoutExtension(inputPath);
            var trimSuffix = request.HasTrimRange && request.Preset != LocalConversionPreset.LosslessTrim
                ? $"_{ByteFormatter.FormatClipFilenameTag(request.TrimStartSeconds, request.TrimEndSeconds)}"
                : string.Empty;
            var baseName = FilenameSanitizer.SanitizeSegment($"{rawBase}{suffix}{trimSuffix}", "converted", 140);
            bool skipped;
            (outputPath, skipped) = ResolveSafeOutputPath(
                targetDir,
                baseName,
                outputExt,
                request.DuplicatePolicy,
                protectedInputs,
                fallbackBaseName: $"{rawBase}{suffix}_out");

            if (skipped)
            {
                return new LocalConversionResult(false, outputPath, inputSize, 0, "Error_DuplicateFile", "Output file already exists.");
            }

            // Check free disk space on destination volume before invoking FFmpeg
            if (!HasSufficientDiskSpace(targetDir, EstimateOutputBytes(request, inputSize)))
            {
                return new LocalConversionResult(false, null, inputSize, 0, "Error_InsufficientDiskSpace", "Insufficient free disk space in destination folder.");
            }

            // Always encode to an isolated temporary file in targetDir and move atomically on success,
            // preventing cancellation/failure from deleting an existing file when DuplicatePolicy == Overwrite.
            tempOutputPath = Path.Combine(targetDir, $".d2u_tmp_{Guid.NewGuid():N}.{outputExt}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classifiedDir = ErrorClassifier.Classify(ex.Message, ex);
            var key = classifiedDir.Kind != DownloadErrorKind.Unknown ? classifiedDir.ResourceKey : "Error_PermissionDenied";
            return new LocalConversionResult(false, null, inputSize, 0, key, classifiedDir.SanitizedTechnicalDetails);
        }

        var remuxNeedsVideoRecode = request.Preset == LocalConversionPreset.RemuxToMp4 &&
                                    !IsMp4CompatibleVideoCodec(probe?.VideoCodec);
        var customNeedsHwProbe = request.Preset == LocalConversionPreset.CustomVideo &&
                                 request.CustomVideoFormat is not (CustomVideoOutputFormat.Gif or CustomVideoOutputFormat.Wmv) &&
                                 ResolveCustomVideoCodec(request) is VideoCodecPreference.H264 or VideoCodecPreference.H265;
        var needsVideoEncode = remuxNeedsVideoRecode ||
                               customNeedsHwProbe ||
                               request.Preset is LocalConversionPreset.CompressDiscord10Mb
                                   or LocalConversionPreset.CompressWhatsApp25Mb
                                   or LocalConversionPreset.CompressCustomTargetMb
                                   or LocalConversionPreset.PrepareForEditorsHdrToSdrCfr
                                   or LocalConversionPreset.ResizeResolution;

        var hwCaps = needsVideoEncode && request.HardwareAcceleration != HardwareAccelerationMode.CpuOnly
            ? await _hwDetector.DetectAsync(ffmpegPath, cancellationToken).ConfigureAwait(false)
            : null;

        var args = BuildFfmpegArgumentsInternal(request, probe, inputPath, tempOutputPath, hwCaps, targetSizePlan.IsTargetSizePreset ? targetSizePlan : null, strictVbv: false);
        var stderr = new StringBuilder();

        // Use indeterminate (-1) until real out_time_us ticks arrive (especially for unknown duration or GIF palettegen)
        var isGifOutput = request.Preset == LocalConversionPreset.ConvertToGif ||
                          (request.Preset == LocalConversionPreset.CustomVideo && request.CustomVideoFormat == CustomVideoOutputFormat.Gif);
        var initialPercent = durationSec > 0 && !isGifOutput ? 5.0 : -1.0;
        progress?.Report((initialPercent, "Status_Converting"));

        int exitCode;
        try
        {
            exitCode = await RunFfmpegWithProgressAsync(ffmpegPath, args, durationSec, progress, stderr, cancellationToken)
                .ConfigureAwait(false);

            // Automatic CPU fallback if a hardware encoder rejected the stream
            if (exitCode != 0 && hwCaps is not null && IsHardwareEncoderError(stderr.ToString()))
            {
                _logger.Warn("LocalConverter", "Hardware encoder failed during local conversion; falling back to CPU libx264.");
                CleanupPartialOutput(tempOutputPath);
                stderr.Clear();
                var cpuArgs = BuildFfmpegArgumentsInternal(request, probe, inputPath, tempOutputPath, hwCaps: null, targetSizePlan.IsTargetSizePreset ? targetSizePlan : null, strictVbv: false);
                exitCode = await RunFfmpegWithProgressAsync(ffmpegPath, cpuArgs, durationSec, progress, stderr, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Target-size hard ceiling check + single bounded strict-VBV retry before promotion (BUG-011)
            if (exitCode == 0 &&
                targetSizePlan.IsTargetSizePreset &&
                targetSizePlan.MaxAllowedBytes > 0 &&
                File.Exists(tempOutputPath))
            {
                var achievedBytes = new FileInfo(tempOutputPath).Length;
                if (achievedBytes > targetSizePlan.MaxAllowedBytes)
                {
                    var retryScale = Math.Clamp((targetSizePlan.MaxAllowedBytes * 0.90) / achievedBytes, 0.25, 0.88);
                    var retryPlan = EvaluateTargetSizePlan(request, durationSec, hasAudioStream, budgetScale: retryScale);
                    if (retryPlan.IsFeasible && (retryPlan.VideoKbps < targetSizePlan.VideoKbps || hwCaps is not null))
                    {
                        _logger.Warn(
                            "LocalConverter",
                            $"Target-size pass 1 exceeded limit ({achievedBytes} > {targetSizePlan.MaxAllowedBytes} bytes); retrying once with strict VBV ({retryPlan.VideoKbps}k video / {retryPlan.AudioKbps}k audio).");
                        CleanupPartialOutput(tempOutputPath);
                        stderr.Clear();
                        var retryArgs = BuildFfmpegArgumentsInternal(request, probe, inputPath, tempOutputPath, hwCaps: null, retryPlan, strictVbv: true);
                        exitCode = await RunFfmpegWithProgressAsync(ffmpegPath, retryArgs, durationSec, progress, stderr, cancellationToken)
                            .ConfigureAwait(false);
                        achievedBytes = exitCode == 0 && File.Exists(tempOutputPath)
                            ? new FileInfo(tempOutputPath).Length
                            : achievedBytes;
                    }

                    if (exitCode != 0 || achievedBytes <= 0 || achievedBytes > targetSizePlan.MaxAllowedBytes)
                    {
                        CleanupPartialOutput(tempOutputPath);
                        var exceededDetails =
                            $"Achieved {ByteFormatter.FormatBytes(achievedBytes)} ({achievedBytes} bytes), " +
                            $"exceeding target limit {ByteFormatter.FormatBytes(targetSizePlan.MaxAllowedBytes)} ({targetSizePlan.MaxAllowedBytes} bytes).";
                        _logger.Warn("LocalConverter", $"Target-size preset {request.Preset} exceeded hard ceiling after verification: {exceededDetails}");
                        return new LocalConversionResult(false, null, inputSize, achievedBytes, "Error_TargetSizeExceeded", exceededDetails);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            CleanupPartialOutput(tempOutputPath);
            throw;
        }

        if (exitCode != 0 || !File.Exists(tempOutputPath) || new FileInfo(tempOutputPath).Length <= 0)
        {
            CleanupPartialOutput(tempOutputPath);
            var classified = ErrorClassifier.Classify(stderr.ToString());
            var resourceKey = classified.Kind != DownloadErrorKind.Unknown
                ? classified.ResourceKey
                : "Error_ConversionFailure";
            return new LocalConversionResult(false, null, inputSize, 0, resourceKey, classified.SanitizedTechnicalDetails);
        }

        var finalResult = FinalizeAtomicOutput(tempOutputPath, outputPath, targetDir, outputExt, inputPath, inputSize, request.DuplicatePolicy, request.Preset.ToString(), protectedInputs, progress);

        // Measure actual lossless-trim duration and flag keyframe-aligned variance so users know
        // when stream copy kept material before the requested In point (BUG-020).
        if (finalResult.Success &&
            request.Preset == LocalConversionPreset.LosslessTrim &&
            !string.IsNullOrWhiteSpace(finalResult.OutputFilePath) &&
            File.Exists(finalResult.OutputFilePath))
        {
            var outProbe = await ProbeAsync(finalResult.OutputFilePath, cancellationToken).ConfigureAwait(false);
            if (outProbe is { IsValid: true, DurationSeconds: > 0 })
            {
                var requestedDuration = request.HasTrimRange ? durationSec : (probe?.DurationSeconds ?? 0);
                var delta = requestedDuration > 0 ? Math.Abs(outProbe.DurationSeconds - requestedDuration) : 0;
                if (request.HasTrimRange && requestedDuration > 0 && delta > 0.25)
                {
                    var notice =
                        $"Requested {requestedDuration.ToString("0.##", CultureInfo.InvariantCulture)}s; " +
                        $"keyframe-aligned lossless output is {outProbe.DurationSeconds.ToString("0.##", CultureInfo.InvariantCulture)}s.";
                    finalResult = finalResult with
                    {
                        WarningResourceKey = "Converter_LosslessTrimKeyframeNotice",
                        TechnicalDetails = notice,
                        MeasuredDurationSeconds = outProbe.DurationSeconds
                    };
                }
                else
                {
                    finalResult = finalResult with
                    {
                        MeasuredDurationSeconds = outProbe.DurationSeconds
                    };
                }
            }
        }

        return finalResult;
    }

    public async Task<LocalConversionResult> ConcatenateAsync(
        LocalConcatenationRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var inputPaths = (request.InputFilePaths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Select(Path.GetFullPath)
            .ToList();

        if (inputPaths.Count < 2)
        {
            return new LocalConversionResult(false, null, 0, 0, "Error_ConversionFailure", "At least two existing media files are required to concatenate.");
        }

        var totalInputBytes = inputPaths.Sum(p => new FileInfo(p).Length);
        if (!_dependencies.TryResolveVerifiedFfmpegPair(out var ffmpegPath, out var ffprobePath, out _))
        {
            return new LocalConversionResult(false, null, totalInputBytes, 0, "Error_MissingFfmpeg", "Verified FFmpeg and FFprobe binaries were not found.");
        }

        progress?.Report((-1, "Status_Analyzing"));
        var probes = new List<LocalMediaProbeResult>(inputPaths.Count);
        foreach (var path in inputPaths)
        {
            var probe = await ProbeAsync(path, cancellationToken).ConfigureAwait(false);
            if (probe is null || !probe.IsValid)
            {
                return new LocalConversionResult(false, null, totalInputBytes, 0, "Error_ConversionFailure", $"Input file is invalid or unsupported: {Path.GetFileName(path)}");
            }
            probes.Add(probe);
        }

        var anyVideo = probes.Any(p => p.HasVideo);
        var anyAudio = probes.Any(p => p.HasAudio);
        if (!anyVideo && !anyAudio)
        {
            return new LocalConversionResult(false, null, totalInputBytes, 0, "Error_ConversionFailure", "No playable streams found in input files.");
        }

        var canStreamCopy = CanConcatenateLosslessly(probes);
        var totalDuration = probes.Sum(p => Math.Max(0, p.DurationSeconds));
        var protectedInputs = new ProtectedInputSet(inputPaths);

        string targetDir;
        string baseName;
        string outputExt;
        string outputPath;
        string tempOutputPath;
        string? concatListPath = null;

        try
        {
            targetDir = !string.IsNullOrWhiteSpace(request.OutputDirectory)
                ? Path.GetFullPath(request.OutputDirectory)
                : Path.GetDirectoryName(inputPaths[0])!;
            Directory.CreateDirectory(targetDir);

            if (canStreamCopy)
            {
                var firstExt = Path.GetExtension(inputPaths[0]).TrimStart('.').ToLowerInvariant();
                outputExt = SupportedMediaExtensions.Contains("." + firstExt) ? firstExt : (anyVideo ? "mp4" : "m4a");
            }
            else
            {
                outputExt = anyVideo ? "mp4" : (inputPaths.All(p => p.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)) ? "mp3" : "m4a");
            }

            var rawBase = Path.GetFileNameWithoutExtension(inputPaths[0]);
            var maxRawLen = Math.Max(8, 140 - "_joined".Length);
            var safeRawBase = FilenameSanitizer.SanitizeSegment(rawBase, "joined", maxRawLen);
            baseName = FilenameSanitizer.SanitizeSegment($"{safeRawBase}_joined", "joined", 140);
            bool skipped;
            (outputPath, skipped) = ResolveSafeOutputPath(
                targetDir,
                baseName,
                outputExt,
                request.DuplicatePolicy,
                protectedInputs);
            if (skipped)
            {
                return new LocalConversionResult(false, outputPath, totalInputBytes, 0, "Error_DuplicateFile", "Output file already exists.");
            }

            if (!HasSufficientDiskSpace(targetDir, Math.Max(totalInputBytes, 20L * 1024 * 1024)))
            {
                return new LocalConversionResult(false, null, totalInputBytes, 0, "Error_InsufficientDiskSpace", "Insufficient free disk space in destination folder.");
            }

            tempOutputPath = Path.Combine(targetDir, $".d2u_tmp_{Guid.NewGuid():N}.{outputExt}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classifiedDir = ErrorClassifier.Classify(ex.Message, ex);
            var key = classifiedDir.Kind != DownloadErrorKind.Unknown ? classifiedDir.ResourceKey : "Error_PermissionDenied";
            return new LocalConversionResult(false, null, totalInputBytes, 0, key, classifiedDir.SanitizedTechnicalDetails);
        }

        var stderr = new StringBuilder();
        progress?.Report((totalDuration > 0 ? 5.0 : -1.0, "Status_Converting"));

        int exitCode = -1;
        try
        {
            if (canStreamCopy)
            {
                concatListPath = Path.Combine(targetDir, $".d2u_concat_{Guid.NewGuid():N}.txt");
                await File.WriteAllTextAsync(concatListPath, BuildConcatDemuxerManifest(inputPaths), new UTF8Encoding(false), cancellationToken)
                    .ConfigureAwait(false);

                var copyArgs = BuildLosslessConcatArguments(concatListPath, tempOutputPath);
                exitCode = await RunFfmpegWithProgressAsync(ffmpegPath, copyArgs, totalDuration, progress, stderr, cancellationToken)
                    .ConfigureAwait(false);

                if (exitCode != 0 || !File.Exists(tempOutputPath) || new FileInfo(tempOutputPath).Length <= 0)
                {
                    _logger.Warn("LocalConverter", "Lossless concat demuxer failed; falling back to normalized concat filter.");
                    CleanupPartialOutput(tempOutputPath);
                    stderr.Clear();
                    canStreamCopy = false;
                    // Normalize target extension for re-encoded fallback and re-check ALL inputs + duplicate policy
                    var fallbackExt = anyVideo
                        ? "mp4"
                        : (inputPaths.All(p => p.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)) ? "mp3" : "m4a");
                    if (!outputExt.Equals(fallbackExt, StringComparison.OrdinalIgnoreCase))
                    {
                        outputExt = fallbackExt;
                        bool fallbackSkipped;
                        (outputPath, fallbackSkipped) = ResolveSafeOutputPath(
                            targetDir,
                            baseName,
                            outputExt,
                            request.DuplicatePolicy,
                            protectedInputs);
                        if (fallbackSkipped)
                        {
                            return new LocalConversionResult(false, outputPath, totalInputBytes, 0, "Error_DuplicateFile", "Output file already exists.");
                        }

                        tempOutputPath = Path.Combine(targetDir, $".d2u_tmp_{Guid.NewGuid():N}.{outputExt}");
                    }
                }
            }

            if (!canStreamCopy)
            {
                var hwCaps = anyVideo && request.HardwareAcceleration != HardwareAccelerationMode.CpuOnly
                    ? await _hwDetector.DetectAsync(ffmpegPath, cancellationToken).ConfigureAwait(false)
                    : null;

                var reencodeArgs = BuildNormalizedConcatArguments(request, probes, tempOutputPath, hwCaps);
                exitCode = await RunFfmpegWithProgressAsync(ffmpegPath, reencodeArgs, totalDuration, progress, stderr, cancellationToken)
                    .ConfigureAwait(false);

                if (exitCode != 0 && hwCaps is not null && IsHardwareEncoderError(stderr.ToString()))
                {
                    _logger.Warn("LocalConverter", "Hardware encoder failed during clip concatenation; falling back to CPU.");
                    CleanupPartialOutput(tempOutputPath);
                    stderr.Clear();
                    var cpuArgs = BuildNormalizedConcatArguments(request, probes, tempOutputPath, hwCaps: null);
                    exitCode = await RunFfmpegWithProgressAsync(ffmpegPath, cpuArgs, totalDuration, progress, stderr, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            CleanupPartialOutput(tempOutputPath);
            throw;
        }
        finally
        {
            CleanupPartialOutput(concatListPath);
        }

        if (exitCode != 0 || !File.Exists(tempOutputPath) || new FileInfo(tempOutputPath).Length <= 0)
        {
            CleanupPartialOutput(tempOutputPath);
            var classified = ErrorClassifier.Classify(stderr.ToString());
            var resourceKey = classified.Kind != DownloadErrorKind.Unknown
                ? classified.ResourceKey
                : "Error_ConversionFailure";
            return new LocalConversionResult(false, null, totalInputBytes, 0, resourceKey, classified.SanitizedTechnicalDetails);
        }

        return FinalizeAtomicOutput(tempOutputPath, outputPath, targetDir, outputExt, inputPaths[0], totalInputBytes, request.DuplicatePolicy, "ConcatenateClips", protectedInputs, progress);
    }

    public async Task<LocalConversionResult> CaptureFrameAsync(
        string inputFilePath,
        double timestampSeconds,
        ThumbnailImageFormat imageFormat,
        string? outputDirectory = null,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(inputFilePath) || !File.Exists(inputFilePath))
        {
            return new LocalConversionResult(false, null, 0, 0, "Error_MediaUnavailable", "Input file does not exist.");
        }

        var inputPath = Path.GetFullPath(inputFilePath);
        var inputSize = new FileInfo(inputPath).Length;
        if (!_dependencies.TryResolveVerifiedFfmpegPair(out var ffmpegPath, out _, out _))
        {
            return new LocalConversionResult(false, null, inputSize, 0, "Error_MissingFfmpeg", "Verified FFmpeg and FFprobe binaries were not found.");
        }

        var probe = await ProbeAsync(inputPath, cancellationToken).ConfigureAwait(false);
        if (probe is not null && (!probe.IsValid || !probe.HasVideo))
        {
            return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", "Input media file does not contain a video stream.");
        }

        var safeTimestamp = Math.Max(0, timestampSeconds);
        if (probe is { DurationSeconds: > 0.2 } && safeTimestamp >= probe.DurationSeconds)
        {
            safeTimestamp = Math.Max(0, probe.DurationSeconds - 0.1);
        }

        var ext = imageFormat == ThumbnailImageFormat.Png ? "png" : "jpg";
        var targetDir = !string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.GetFullPath(outputDirectory)
            : Path.GetDirectoryName(inputPath)!;
        Directory.CreateDirectory(targetDir);

        var protectedInputs = new ProtectedInputSet([inputPath]);
        var rawBase = Path.GetFileNameWithoutExtension(inputPath);
        var tsTag = ByteFormatter.FormatClipFilenameTag(safeTimestamp, null).Replace("-end", string.Empty, StringComparison.Ordinal);
        var baseName = FilenameSanitizer.SanitizeSegment($"{rawBase}_frame_{tsTag}", "frame", 140);
        var (outputPath, skipped) = ResolveSafeOutputPath(targetDir, baseName, ext, duplicatePolicy, protectedInputs);
        if (skipped)
        {
            return new LocalConversionResult(false, outputPath, inputSize, 0, "Error_DuplicateFile", "Output frame file already exists.");
        }

        var tempOutputPath = Path.Combine(targetDir, $".d2u_tmp_{Guid.NewGuid():N}.{ext}");
        var args = BuildCaptureFrameArguments(inputPath, safeTimestamp, imageFormat, tempOutputPath);

        try
        {
            var res = await _runner.RunBufferedAsync(ffmpegPath, args, timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (res.ExitCode != 0 || !File.Exists(tempOutputPath) || new FileInfo(tempOutputPath).Length <= 0)
            {
                CleanupPartialOutput(tempOutputPath);
                var classified = ErrorClassifier.Classify(res.StandardError);
                return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", classified.SanitizedTechnicalDetails);
            }

            return FinalizeAtomicOutput(tempOutputPath, outputPath, targetDir, ext, inputPath, inputSize, duplicatePolicy, $"CaptureFrame({ext})", protectedInputs, progress: null);
        }
        catch (OperationCanceledException)
        {
            CleanupPartialOutput(tempOutputPath);
            throw;
        }
    }

    public static IReadOnlyList<string> BuildCaptureFrameArguments(
        string inputPath,
        double timestampSeconds,
        ThumbnailImageFormat imageFormat,
        string outputPath)
    {
        var ts = Math.Max(0, timestampSeconds).ToString("0.###", CultureInfo.InvariantCulture);
        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel", "error",
            "-protocol_whitelist", "file,pipe",
            "-ss", ts,
            "-i", inputPath,
            "-frames:v", "1"
        };

        if (imageFormat == ThumbnailImageFormat.Jpg)
        {
            args.AddRange(["-q:v", "2"]);
        }

        args.Add(outputPath);
        return args;
    }

    public async Task<BatchFrameExtractionResult> ExtractFramesBatchAsync(
        BatchFrameExtractionRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.InputFilePath) || !File.Exists(request.InputFilePath))
        {
            return new BatchFrameExtractionResult(false, null, [], 0, false, "Error_MediaUnavailable", "Input video file does not exist.");
        }

        var inputPath = Path.GetFullPath(request.InputFilePath);
        if (!_dependencies.TryResolveVerifiedFfmpegPair(out var ffmpegPath, out _, out _))
        {
            return new BatchFrameExtractionResult(false, null, [], 0, false, "Error_MissingFfmpeg", "Verified FFmpeg and FFprobe binaries were not found.");
        }

        progress?.Report((-1, "Status_Analyzing"));
        var probe = await ProbeAsync(inputPath, cancellationToken).ConfigureAwait(false);
        if (probe is not null && (!probe.IsValid || !probe.HasVideo))
        {
            return new BatchFrameExtractionResult(false, null, [], 0, false, "Error_ConversionFailure", "Input media file does not contain a video stream.");
        }

        if (request.StartSeconds.HasValue && request.EndSeconds.HasValue &&
            request.EndSeconds.Value <= Math.Max(0, request.StartSeconds.Value))
        {
            return new BatchFrameExtractionResult(false, null, [], 0, false, "Error_ConversionFailure", "End time must be greater than start time.");
        }

        var maxFrames = Math.Clamp(request.MaxFramesLimit, 1, 1000);
        var ext = GetFrameOutputExtension(request.ImageFormat);
        var baseDir = !string.IsNullOrWhiteSpace(request.OutputDirectory)
            ? Path.GetFullPath(request.OutputDirectory)
            : Path.GetDirectoryName(inputPath)!;

        string targetDir;
        try
        {
            Directory.CreateDirectory(baseDir);
            if (request.CreateSubfolder)
            {
                var rawBase = FilenameSanitizer.SanitizeSegment(Path.GetFileNameWithoutExtension(inputPath), "video", 80);
                var folderName = $"{rawBase}_frames";
                var candidate = Path.Combine(baseDir, folderName);
                var suffixIdx = 1;
                while (Directory.Exists(candidate) && Directory.EnumerateFileSystemEntries(candidate).Any())
                {
                    candidate = Path.Combine(baseDir, $"{folderName} ({suffixIdx++})");
                }
                targetDir = candidate;
                Directory.CreateDirectory(targetDir);
            }
            else
            {
                targetDir = baseDir;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classifiedDir = ErrorClassifier.Classify(ex.Message, ex);
            return new BatchFrameExtractionResult(false, null, [], 0, false, "Error_PermissionDenied", classifiedDir.SanitizedTechnicalDetails);
        }

        var filePrefix = FilenameSanitizer.SanitizeSegment(Path.GetFileNameWithoutExtension(inputPath), "frame", 60);
        var patternPath = Path.Combine(targetDir, $"{filePrefix}_%05d.{ext}");
        var args = BuildBatchFrameExtractionArguments(request, inputPath, patternPath, maxFrames);

        var durationSec = ResolveBatchFrameEffectiveDuration(request, probe);
        var stderr = new StringBuilder();
        progress?.Report((durationSec > 0 ? 5.0 : -1.0, "Status_Converting"));

        int exitCode;
        try
        {
            exitCode = await RunFfmpegWithProgressAsync(ffmpegPath, args, durationSec, progress, stderr, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        if (exitCode != 0)
        {
            var classified = ErrorClassifier.Classify(stderr.ToString());
            var key = classified.Kind != DownloadErrorKind.Unknown ? classified.ResourceKey : "Error_ConversionFailure";
            return new BatchFrameExtractionResult(false, targetDir, [], 0, false, key, classified.SanitizedTechnicalDetails);
        }

        var extracted = Directory.GetFiles(targetDir, $"{filePrefix}_*.{ext}")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (extracted.Count == 0)
        {
            return new BatchFrameExtractionResult(false, targetDir, [], 0, false, "Error_ConversionFailure", "No frames were extracted for the specified range/interval.");
        }

        progress?.Report((100, "Converter_Done"));
        _logger.Info("LocalConverter", $"Extracted {extracted.Count} frame(s) ({ext}) from {Path.GetFileName(inputPath)}");
        return new BatchFrameExtractionResult(
            Success: true,
            OutputDirectory: targetDir,
            ExtractedFiles: extracted,
            FrameCount: extracted.Count,
            ReachedSafetyLimit: extracted.Count >= maxFrames);
    }

    public static IReadOnlyList<string> BuildBatchFrameExtractionArguments(
        BatchFrameExtractionRequest request,
        string inputPath,
        string outputPatternPath,
        int? maxFramesOverride = null)
    {
        var maxFrames = Math.Clamp(maxFramesOverride ?? request.MaxFramesLimit, 1, 1000);
        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-nostats",
            "-protocol_whitelist", "file,pipe"
        };

        var start = Math.Max(0, request.StartSeconds ?? 0);
        if (request.StartSeconds.HasValue && start > 0)
        {
            args.AddRange(["-ss", start.ToString("0.###", CultureInfo.InvariantCulture)]);
        }

        args.AddRange(["-i", inputPath]);

        if (request.EndSeconds.HasValue && request.EndSeconds.Value > start)
        {
            var dur = request.EndSeconds.Value - start;
            args.AddRange(["-t", dur.ToString("0.###", CultureInfo.InvariantCulture)]);
        }

        string vfFilter;
        switch (request.Mode)
        {
            case FrameExtractionMode.FramesPerSecond:
                var fps = Math.Clamp(request.FramesPerSecond, 0.05, 60.0);
                vfFilter = $"fps={fps.ToString("0.###", CultureInfo.InvariantCulture)}";
                break;

            case FrameExtractionMode.TimeRange:
                if (request.FramesPerSecond > 0 && request.IntervalSeconds <= 0)
                {
                    var rangeFps = Math.Clamp(request.FramesPerSecond, 0.05, 60.0);
                    vfFilter = $"fps={rangeFps.ToString("0.###", CultureInfo.InvariantCulture)}";
                }
                else
                {
                    var rangeInterval = Math.Clamp(request.IntervalSeconds > 0 ? request.IntervalSeconds : 1.0, 0.1, 3600.0);
                    vfFilter = $"fps=1/{rangeInterval.ToString("0.###", CultureInfo.InvariantCulture)}";
                }
                break;

            case FrameExtractionMode.EveryNSeconds:
            default:
                var interval = Math.Clamp(request.IntervalSeconds, 0.1, 3600.0);
                vfFilter = $"fps=1/{interval.ToString("0.###", CultureInfo.InvariantCulture)}";
                break;
        }

        args.AddRange(["-vf", vfFilter, "-frames:v", maxFrames.ToString(CultureInfo.InvariantCulture)]);

        switch (request.ImageFormat)
        {
            case FrameOutputImageFormat.Jpg:
                args.AddRange(["-q:v", "2"]);
                break;
            case FrameOutputImageFormat.WebP:
                args.AddRange(["-c:v", "libwebp", "-q:v", "85"]);
                break;
        }

        args.Add(outputPatternPath);
        return args;
    }

    public static string GetFrameOutputExtension(FrameOutputImageFormat format) => format switch
    {
        FrameOutputImageFormat.Jpg => "jpg",
        FrameOutputImageFormat.WebP => "webp",
        _ => "png"
    };

    private static double ResolveBatchFrameEffectiveDuration(BatchFrameExtractionRequest request, LocalMediaProbeResult? probe)
    {
        var sourceDur = probe?.DurationSeconds is > 0 ? probe.DurationSeconds : 0;
        var start = Math.Max(0, request.StartSeconds ?? 0);
        if (request.EndSeconds.HasValue && request.EndSeconds.Value > start)
        {
            var end = sourceDur > start && request.EndSeconds.Value > sourceDur ? sourceDur : request.EndSeconds.Value;
            return Math.Max(0.25, end - start);
        }
        return sourceDur > start ? Math.Max(0.25, sourceDur - start) : sourceDur;
    }

    public static bool CanConcatenateLosslessly(IReadOnlyList<LocalMediaProbeResult> probes)
    {
        if (probes is null || probes.Count < 2)
            return false;

        var first = probes[0];
        var firstExt = Path.GetExtension(first.FilePath);

        for (var i = 1; i < probes.Count; i++)
        {
            var p = probes[i];
            if (p.HasVideo != first.HasVideo || p.HasAudio != first.HasAudio)
                return false;

            if (first.HasVideo)
            {
                if (p.Width != first.Width || p.Height != first.Height)
                    return false;
                if (!string.Equals(p.VideoCodec, first.VideoCodec, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else
            {
                if (!string.Equals(Path.GetExtension(p.FilePath), firstExt, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (first.HasAudio)
            {
                if (!string.Equals(p.AudioCodec, first.AudioCodec, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (first.AudioSampleRate.HasValue && p.AudioSampleRate.HasValue && p.AudioSampleRate != first.AudioSampleRate)
                    return false;
                if (first.AudioChannels.HasValue && p.AudioChannels.HasValue && p.AudioChannels != first.AudioChannels)
                    return false;
            }
        }

        return true;
    }

    public static string BuildConcatDemuxerManifest(IReadOnlyList<string> inputPaths)
    {
        var sb = new StringBuilder();
        foreach (var path in inputPaths)
        {
            // FFmpeg concat demuxer single-quote escaping
            var escaped = path.Replace("'", @"'\''", StringComparison.Ordinal);
            sb.Append("file '").Append(escaped).AppendLine("'");
        }
        return sb.ToString();
    }

    public static IReadOnlyList<string> BuildLosslessConcatArguments(string manifestPath, string outputPath)
    {
        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-nostats",
            "-protocol_whitelist", "file,pipe",
            "-f", "concat",
            "-safe", "0",
            "-i", manifestPath,
            "-c", "copy"
        };

        var outExt = Path.GetExtension(outputPath).ToLowerInvariant();
        if (outExt is ".mp4" or ".mov" or ".m4v" or ".m4a")
            args.AddRange(["-movflags", "+faststart"]);

        args.Add(outputPath);
        return args;
    }

    public static IReadOnlyList<string> BuildNormalizedConcatArguments(
        LocalConcatenationRequest request,
        IReadOnlyList<LocalMediaProbeResult> probes,
        string outputPath,
        HardwareEncoderCapabilities? hwCaps)
    {
        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-nostats"
        };

        foreach (var p in probes)
        {
            args.AddRange(["-protocol_whitelist", "file,pipe", "-i", p.FilePath]);
        }

        var anyVideo = probes.Any(p => p.HasVideo);
        var anyAudio = probes.Any(p => p.HasAudio);
        var n = probes.Count;
        var filter = new StringBuilder();

        if (anyVideo)
        {
            var refVideo = probes.First(p => p.HasVideo);
            var targetW = Math.Max(2, ((refVideo.Width ?? 1920) / 2) * 2);
            var targetH = Math.Max(2, ((refVideo.Height ?? 1080) / 2) * 2);
            var targetFps = ResolveEditorialCfrFps(refVideo.Fps, 0);

            for (var i = 0; i < n; i++)
            {
                var p = probes[i];
                if (p.HasVideo)
                {
                    filter.Append(CultureInfo.InvariantCulture,
                        $"[{i}:v]scale={targetW}:{targetH}:force_original_aspect_ratio=decrease,pad={targetW}:{targetH}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps={targetFps:0.###},format=yuv420p[v{i}];");
                }
                else
                {
                    var dur = Math.Max(0.5, p.DurationSeconds > 0 ? p.DurationSeconds : 3.0);
                    filter.Append(CultureInfo.InvariantCulture,
                        $"color=c=black:s={targetW}x{targetH}:r={targetFps:0.###}:d={dur:0.###},format=yuv420p[v{i}];");
                }

                if (anyAudio)
                {
                    if (p.HasAudio)
                    {
                        filter.Append(CultureInfo.InvariantCulture,
                            $"[{i}:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[a{i}];");
                    }
                    else
                    {
                        var dur = Math.Max(0.1, p.DurationSeconds > 0 ? p.DurationSeconds : 1.0);
                        filter.Append(CultureInfo.InvariantCulture,
                            $"anullsrc=channel_layout=stereo:sample_rate=48000,atrim=0:{dur:0.###}[a{i}];");
                    }
                }
            }

            for (var i = 0; i < n; i++)
            {
                filter.Append($"[v{i}]");
                if (anyAudio)
                    filter.Append($"[a{i}]");
            }

            filter.Append(anyAudio
                ? $"concat=n={n}:v=1:a=1[outv][outa]"
                : $"concat=n={n}:v=1:a=0[outv]");

            args.AddRange(["-filter_complex", filter.ToString(), "-map", "[outv]"]);
            if (anyAudio)
                args.AddRange(["-map", "[outa]"]);

            AppendH264QualityEncoderArgs(args, request.HardwareAcceleration, hwCaps, request.ConversionPreset, crf: 20);
            if (anyAudio)
                args.AddRange(["-c:a", "aac", "-b:a", "192k"]);
            else
                args.Add("-an");

            args.AddRange(["-movflags", "+faststart", outputPath]);
        }
        else
        {
            for (var i = 0; i < n; i++)
            {
                filter.Append(CultureInfo.InvariantCulture,
                    $"[{i}:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[a{i}];");
            }
            for (var i = 0; i < n; i++)
                filter.Append($"[a{i}]");
            filter.Append($"concat=n={n}:v=0:a=1[outa]");

            args.AddRange(["-filter_complex", filter.ToString(), "-map", "[outa]", "-vn"]);
            var outExt = Path.GetExtension(outputPath).ToLowerInvariant();
            if (outExt == ".mp3")
                args.AddRange(["-c:a", "libmp3lame", "-b:a", "320k"]);
            else
                args.AddRange(["-c:a", "aac", "-b:a", "256k"]);

            args.Add(outputPath);
        }

        return args;
    }

    internal static (string OutputPath, bool Skipped) ResolveSafeOutputPath(
        string targetDir,
        string baseName,
        string outputExt,
        DuplicateFilePolicy duplicatePolicy,
        ProtectedInputSet protectedInputs,
        string? fallbackBaseName = null)
    {
        var (candidate, skipped) = FilenameSanitizer.ResolveUniqueFilePath(
            targetDir,
            baseName,
            outputExt,
            duplicatePolicy,
            path => File.Exists(path) || protectedInputs.Matches(path));

        if (skipped)
            return (candidate, true);

        // Even under DuplicateFilePolicy.Overwrite, NEVER allow any input file (or alias to one) to be overwritten.
        if (!protectedInputs.Matches(candidate))
            return (candidate, false);

        var safeFallbackBase = string.IsNullOrWhiteSpace(fallbackBaseName) ? baseName : fallbackBaseName;
        var (nonInputCandidate, _) = FilenameSanitizer.ResolveUniqueFilePath(
            targetDir,
            safeFallbackBase,
            outputExt,
            DuplicateFilePolicy.AutoRename,
            path => File.Exists(path) || protectedInputs.Matches(path));

        if (!protectedInputs.Matches(nonInputCandidate))
            return (nonInputCandidate, false);

        var cleanExt = FilenameSanitizer.SanitizeExtension(outputExt);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var available = 248 - targetDir.Length - cleanExt.Length - 10;
        var maxBase = available >= 8 ? Math.Min(available, 140) : 8;
        var prefixLen = Math.Max(1, maxBase - suffix.Length - 1);
        var uniqueBase = FilenameSanitizer.SanitizeSegment(
            $"{FilenameSanitizer.SanitizeSegment(safeFallbackBase, "output", prefixLen)}_{suffix}",
            $"out_{suffix}",
            maxBase);
        return (Path.Combine(targetDir, $"{uniqueBase}.{cleanExt}"), false);
    }

    private LocalConversionResult FinalizeAtomicOutput(
        string tempOutputPath,
        string outputPath,
        string targetDir,
        string outputExt,
        string inputLabelPath,
        long inputSize,
        DuplicateFilePolicy duplicatePolicy,
        string operationName,
        ProtectedInputSet protectedInputs,
        IProgress<(double Percent, string Status)>? progress)
    {
        try
        {
            // Final defense-in-depth check: never overwrite any protected input or alias right before File.Move
            if (protectedInputs.Matches(outputPath))
            {
                if (duplicatePolicy == DuplicateFilePolicy.Skip)
                {
                    CleanupPartialOutput(tempOutputPath);
                    return new LocalConversionResult(false, outputPath, inputSize, 0, "Error_DuplicateFile", "Output file matches an input file.");
                }

                (outputPath, _) = ResolveSafeOutputPath(
                    targetDir,
                    Path.GetFileNameWithoutExtension(outputPath),
                    outputExt,
                    DuplicateFilePolicy.AutoRename,
                    protectedInputs);
            }

            if (duplicatePolicy == DuplicateFilePolicy.Skip)
            {
                if (File.Exists(outputPath))
                {
                    CleanupPartialOutput(tempOutputPath);
                    return new LocalConversionResult(false, outputPath, inputSize, 0, "Error_DuplicateFile", "Output file already exists.");
                }

                try
                {
                    File.Move(tempOutputPath, outputPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(outputPath))
                {
                    CleanupPartialOutput(tempOutputPath);
                    return new LocalConversionResult(false, outputPath, inputSize, 0, "Error_DuplicateFile", "Output file already exists.");
                }
            }
            else if (duplicatePolicy == DuplicateFilePolicy.Overwrite)
            {
                File.Move(tempOutputPath, outputPath, overwrite: true);
            }
            else
            {
                try
                {
                    File.Move(tempOutputPath, outputPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(outputPath))
                {
                    var moved = false;
                    var stem = Path.GetFileNameWithoutExtension(outputPath);
                    for (var attempt = 0; attempt < 5; attempt++)
                    {
                        var (freshPath, _) = ResolveSafeOutputPath(
                            targetDir,
                            stem,
                            outputExt,
                            DuplicateFilePolicy.AutoRename,
                            protectedInputs);
                        try
                        {
                            File.Move(tempOutputPath, freshPath, overwrite: false);
                            outputPath = freshPath;
                            moved = true;
                            break;
                        }
                        catch (IOException) when (File.Exists(freshPath) && attempt < 4)
                        {
                            // Retry with next unique suffix
                        }
                    }

                    if (!moved)
                        throw;
                }
            }
        }
        catch (Exception ex)
        {
            CleanupPartialOutput(tempOutputPath);
            var classifiedMove = ErrorClassifier.Classify(ex.Message, ex);
            var key = classifiedMove.Kind != DownloadErrorKind.Unknown ? classifiedMove.ResourceKey : "Error_PermissionDenied";
            return new LocalConversionResult(false, null, inputSize, 0, key, classifiedMove.SanitizedTechnicalDetails);
        }

        var outputSize = new FileInfo(outputPath).Length;
        progress?.Report((100, "Converter_Done"));
        _logger.Info("LocalConverter", $"Converted {Path.GetFileName(inputLabelPath)} ({ByteFormatter.FormatBytes(inputSize)} -> {ByteFormatter.FormatBytes(outputSize)}) using {operationName}");

        return new LocalConversionResult(true, outputPath, inputSize, outputSize);
    }

    internal sealed class ProtectedInputSet
    {
        private readonly HashSet<string> _canonicalPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<WindowsFileIdentity> _fileIdentities = [];

        public ProtectedInputSet(IEnumerable<string> inputPaths)
        {
            foreach (var raw in inputPaths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var full = NormalizePath(raw);
                _canonicalPaths.Add(full);

                var resolvedLink = TryResolveLinkTarget(full);
                if (!string.IsNullOrWhiteSpace(resolvedLink))
                    _canonicalPaths.Add(resolvedLink);

                if (File.Exists(full) && TryGetWindowsFileIdentity(full, out var identity))
                    _fileIdentities.Add(identity);
            }
        }

        public bool Matches(string? candidatePath)
        {
            if (string.IsNullOrWhiteSpace(candidatePath))
                return false;

            var full = NormalizePath(candidatePath);
            if (_canonicalPaths.Contains(full))
                return true;

            var resolvedLink = TryResolveLinkTarget(full);
            if (!string.IsNullOrWhiteSpace(resolvedLink) && _canonicalPaths.Contains(resolvedLink))
                return true;

            if (File.Exists(full) &&
                TryGetWindowsFileIdentity(full, out var identity) &&
                _fileIdentities.Contains(identity))
            {
                return true;
            }

            return false;
        }

        private static string NormalizePath(string path) =>
            Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        private static string? TryResolveLinkTarget(string fullPath)
        {
            try
            {
                var target = new FileInfo(fullPath).ResolveLinkTarget(returnFinalTarget: true);
                return target is not null ? NormalizePath(target.FullName) : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool TryGetWindowsFileIdentity(string fullPath, out WindowsFileIdentity identity)
        {
            identity = default;
            if (!OperatingSystem.IsWindows())
                return false;

            try
            {
                using var handle = File.OpenHandle(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (!GetFileInformationByHandle(handle, out var info))
                    return false;

                identity = new WindowsFileIdentity(info.dwVolumeSerialNumber, info.nFileIndexHigh, info.nFileIndexLow);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private readonly record struct WindowsFileIdentity(uint VolumeSerialNumber, uint FileIndexHigh, uint FileIndexLow);

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh;
            public uint nFileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);
    }

    public static void CleanupPartialOutput(string? outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            return;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
                return;
            }
            catch
            {
                if (attempt < 4)
                    Thread.Sleep(60);
            }
        }
    }

    private async Task<int> RunFfmpegWithProgressAsync(
        string ffmpegPath,
        IReadOnlyList<string> args,
        double durationSec,
        IProgress<(double Percent, string Status)>? progress,
        StringBuilder stderr,
        CancellationToken ct)
    {
        return await _runner.RunStreamingAsync(
            ffmpegPath,
            args,
            onStdoutLine: line =>
            {
                if (durationSec > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal))
                {
                    var raw = line["out_time_us=".Length..].Trim();
                    if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
                    {
                        var sec = us / 1_000_000.0;
                        var pct = Math.Clamp(sec / durationSec * 100.0, 1, 99);
                        progress?.Report((pct, $"{pct:F0}%"));
                    }
                }
            },
            onStderrLine: line =>
            {
                if (stderr.Length < 6000)
                    stderr.AppendLine(line);
            },
            cancellationToken: ct).ConfigureAwait(false);
    }

    public static double ResolveEffectiveDuration(LocalConversionRequest request, LocalMediaProbeResult? probe)
    {
        var sourceDur = probe?.DurationSeconds is > 0 ? probe.DurationSeconds : 0;
        if (!request.HasTrimRange)
            return sourceDur;

        var start = Math.Max(0, request.TrimStartSeconds ?? 0);
        if (request.TrimEndSeconds.HasValue)
        {
            var end = request.TrimEndSeconds.Value;
            if (sourceDur > start && end > sourceDur)
                end = sourceDur;
            return Math.Max(0.25, end - start);
        }

        if (sourceDur > start)
            return Math.Max(0.25, sourceDur - start);

        return sourceDur;
    }

    public static double ResolveEditorialCfrFps(double? sourceFps, double requestedFps)
    {
        if (requestedFps is >= 12 and <= 120)
            return requestedFps;

        if (sourceFps is not > 0)
            return 30.0;

        var f = sourceFps.Value;
        if (f <= 24.4) return 24.0;
        if (f <= 26.5) return 25.0;
        if (f <= 35.0) return 30.0;
        if (f <= 54.0) return 50.0;
        return 60.0;
    }

    public static int ClampResizeHeight(int targetHeight) => targetHeight switch
    {
        <= 480 => 480,
        <= 720 => 720,
        _ => 1080
    };

    public sealed record TargetSizePlan(
        bool IsTargetSizePreset,
        long MaxAllowedBytes,
        long MinEstimatedBytes,
        bool IsFeasible,
        int VideoKbps,
        int AudioKbps,
        int? MaxHeight);

    private const int MinTargetVideoKbps = 24;
    private const int MinTargetAudioKbps = 24;
    private const double TargetOverheadFactor = 0.94;
    private const long TargetFixedMuxOverheadBytes = 32_768L;

    public static long ResolveTargetSizeLimitBytes(LocalConversionRequest request) =>
        request.Preset switch
        {
            LocalConversionPreset.CompressDiscord10Mb => 10_000_000L, // Strict 10 MB ceiling (<= both 10 MB and 10 MiB)
            LocalConversionPreset.CompressWhatsApp25Mb => 25_000_000L, // Strict 25 MB ceiling (<= both 25 MB and 25 MiB)
            LocalConversionPreset.CompressCustomTargetMb => (long)Math.Floor(Math.Clamp(request.CustomTargetSizeMb, 1.0, 4096.0) * 1024.0 * 1024.0),
            _ => 0L
        };

    public static TargetSizePlan EvaluateTargetSizePlan(
        LocalConversionRequest request,
        double durationSeconds,
        bool hasAudio,
        double budgetScale = 1.0)
    {
        var maxAllowedBytes = ResolveTargetSizeLimitBytes(request);
        if (maxAllowedBytes <= 0)
            return new TargetSizePlan(false, 0, 0, true, 0, 0, null);

        var safeDuration = Math.Max(1.0, durationSeconds);
        var effectiveScale = Math.Clamp(budgetScale, 0.25, 1.0);
        var budgetBytes = Math.Max(0.0, (maxAllowedBytes * TargetOverheadFactor * effectiveScale) - TargetFixedMuxOverheadBytes);
        var totalKbps = (budgetBytes * 8.0) / safeDuration / 1000.0;

        var minRequiredKbps = MinTargetVideoKbps + (hasAudio ? MinTargetAudioKbps : 0);
        var minEstimatedBytes = (long)Math.Ceiling((((minRequiredKbps * 1000.0) / 8.0) * safeDuration) / TargetOverheadFactor + TargetFixedMuxOverheadBytes);
        var isFeasible = totalKbps >= minRequiredKbps;

        var (videoKbps, audioKbps, maxHeight) = ComputeTargetBitratesFromTotalKbps(totalKbps, hasAudio);
        return new TargetSizePlan(true, maxAllowedBytes, minEstimatedBytes, isFeasible, videoKbps, audioKbps, maxHeight);
    }

    public static (int VideoKbps, int AudioKbps, int? MaxHeight) ComputeTargetBitrates(
        double targetSizeMb,
        double durationSeconds,
        bool hasAudio)
    {
        var safeTargetMb = Math.Clamp(targetSizeMb, 0.5, 4096.0);
        // Reserve 6% + fixed MP4 muxer overhead so Discord/WhatsApp/Custom limits are strictly respected
        var effectiveBytes = Math.Max(0.0, (safeTargetMb * TargetOverheadFactor * 1024.0 * 1024.0) - TargetFixedMuxOverheadBytes);
        var safeDuration = Math.Max(1.0, durationSeconds);
        var totalKbps = (effectiveBytes * 8.0) / safeDuration / 1000.0;
        return ComputeTargetBitratesFromTotalKbps(totalKbps, hasAudio);
    }

    private static (int VideoKbps, int AudioKbps, int? MaxHeight) ComputeTargetBitratesFromTotalKbps(
        double totalKbps,
        bool hasAudio)
    {
        int audioKbps = 0;
        if (hasAudio)
        {
            audioKbps = totalKbps switch
            {
                >= 800 => 128,
                >= 400 => 96,
                >= 180 => 64,
                >= 120 => 48,
                >= 75 => 32,
                _ => MinTargetAudioKbps
            };
        }

        var videoKbps = (int)Math.Max(MinTargetVideoKbps, Math.Floor(totalKbps - audioKbps));
        int? maxHeight = videoKbps switch
        {
            < 60 => 160,
            < 120 => 240,
            < 220 => 360,
            < 450 => 480,
            < 950 => 720,
            _ => null
        };

        return (videoKbps, audioKbps, maxHeight);
    }

    public static bool IsMp4CompatibleVideoCodec(string? videoCodec)
    {
        if (string.IsNullOrWhiteSpace(videoCodec))
            return true;

        var c = videoCodec.Trim().ToLowerInvariant();
        return c is "h264" or "avc1" or "hevc" or "h265" or "hvc1" or "av1" or "av01" or "vp9" or "vp09" or "mpeg4" or "mpeg2video" or "mjpeg";
    }

    private static bool IsMp4SafeAudioCodec(string? audioCodec)
    {
        var c = audioCodec?.ToLowerInvariant() ?? string.Empty;
        return string.IsNullOrEmpty(c) ||
               c.Contains("aac", StringComparison.Ordinal) ||
               c.Contains("mp3", StringComparison.Ordinal) ||
               c.Contains("mp4a", StringComparison.Ordinal) ||
               c.Contains("ac3", StringComparison.Ordinal);
    }

    private static bool IsStreamCopyCompatibleAudio(string? sourceAudioCodec, AudioFormat targetFormat)
    {
        if (string.IsNullOrWhiteSpace(sourceAudioCodec))
            return false;

        var c = sourceAudioCodec.Trim().ToLowerInvariant();
        return targetFormat switch
        {
            AudioFormat.Mp3 => c is "mp3" or "mp3float",
            AudioFormat.M4a or AudioFormat.Aac => c is "aac" or "mp4a",
            AudioFormat.Opus => c is "opus",
            AudioFormat.Ogg => c is "vorbis",
            AudioFormat.Flac => c is "flac",
            AudioFormat.Alac => c is "alac",
            AudioFormat.Wav => c.StartsWith("pcm_", StringComparison.Ordinal) && c.EndsWith("le", StringComparison.Ordinal),
            AudioFormat.Aiff => c.StartsWith("pcm_", StringComparison.Ordinal) && c.EndsWith("be", StringComparison.Ordinal),
            AudioFormat.Wma => c.StartsWith("wma", StringComparison.Ordinal),
            _ => false
        };
    }

    public static double NormalizeLoudnessTargetLufs(double value)
    {
        if (Math.Abs(value - (-16.0)) <= 1.0) return -16.0;
        if (Math.Abs(value - (-23.0)) <= 2.0) return -23.0;
        return -14.0;
    }

    public static string BuildLoudnormFilter(double targetLufs)
    {
        var normalized = (int)Math.Round(NormalizeLoudnessTargetLufs(targetLufs));
        return $"loudnorm=I={normalized}:TP=-1.5:LRA=11";
    }

    private static bool IsHardwareEncoderError(string stderr) =>
        stderr.Contains("nvenc", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("amf", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("qsv", StringComparison.OrdinalIgnoreCase);

    private static bool NeedsEvenDimensionsFilter(LocalMediaProbeResult? probe) =>
        probe is null ||
        probe.Width is null ||
        probe.Height is null ||
        (probe.Width.Value % 2 != 0) ||
        (probe.Height.Value % 2 != 0);

    public static ConversionSizeEstimate? EstimateOutputSize(
        LocalConversionRequest request,
        LocalMediaProbeResult? probe)
    {
        if (request is null)
            return null;

        var sourceSize = probe?.FileSizeBytes ?? 0;
        var sourceDur = probe?.DurationSeconds is > 0 ? probe.DurationSeconds : 0;
        var effectiveDur = ResolveEffectiveDuration(request, probe);
        if (effectiveDur <= 0)
            effectiveDur = sourceDur;

        var trimRatio = sourceDur > 0 && effectiveDur > 0
            ? Math.Clamp(effectiveDur / sourceDur, 0.01, 1.0)
            : 1.0;

        switch (request.Preset)
        {
            case LocalConversionPreset.CompressDiscord10Mb:
                {
                    var target = (long)(9.6 * 1024 * 1024);
                    var est = sourceSize > 0 ? Math.Min(target, (long)(sourceSize * trimRatio * 1.05)) : target;
                    return new ConversionSizeEstimate(est, (long)(est * 0.85), (long)(9.95 * 1024 * 1024), IsApproximate: true, "TargetSize");
                }

            case LocalConversionPreset.CompressWhatsApp25Mb:
                {
                    var target = (long)(24.0 * 1024 * 1024);
                    var est = sourceSize > 0 ? Math.Min(target, (long)(sourceSize * trimRatio * 1.05)) : target;
                    return new ConversionSizeEstimate(est, (long)(est * 0.85), (long)(24.8 * 1024 * 1024), IsApproximate: true, "TargetSize");
                }

            case LocalConversionPreset.CompressCustomTargetMb:
                {
                    var clampedMb = Math.Clamp(request.CustomTargetSizeMb, 1.0, 4096.0);
                    var target = (long)(clampedMb * 0.96 * 1024 * 1024);
                    return new ConversionSizeEstimate(target, (long)(target * 0.88), (long)(clampedMb * 1024 * 1024), IsApproximate: true, "TargetSize");
                }

            case LocalConversionPreset.LosslessTrim:
            case LocalConversionPreset.RemuxToMp4:
                if (sourceSize <= 0) return null;
                {
                    var est = Math.Max(4096L, (long)(sourceSize * trimRatio * 1.01));
                    return new ConversionSizeEstimate(est, (long)(est * 0.92), (long)(est * 1.08), IsApproximate: true, "StreamCopy");
                }

            case LocalConversionPreset.RemoveAudioMute:
                if (sourceSize <= 0) return null;
                {
                    var est = Math.Max(4096L, (long)(sourceSize * trimRatio * 0.92));
                    return new ConversionSizeEstimate(est, (long)(est * 0.85), (long)(est * 0.99), IsApproximate: true, "StreamCopy");
                }

            case LocalConversionPreset.NormalizeAudioLufs:
                if (probe?.HasVideo == true && sourceSize > 0)
                {
                    var est = Math.Max(4096L, (long)(sourceSize * trimRatio));
                    return new ConversionSizeEstimate(est, (long)(est * 0.90), (long)(est * 1.12), IsApproximate: true, "AudioNormalize");
                }
                else if (effectiveDur > 0)
                {
                    var est = Math.Max(4096L, (long)(224.0 * 1000.0 / 8.0 * effectiveDur));
                    return new ConversionSizeEstimate(est, (long)(est * 0.80), (long)(est * 1.25), IsApproximate: true, "AudioBitrate");
                }
                return null;

            case LocalConversionPreset.ExtractAudio:
                if (effectiveDur <= 0)
                    return sourceSize > 0 ? new ConversionSizeEstimate(Math.Max(4096L, sourceSize / 4), sourceSize / 6, sourceSize / 2, true, "AudioFallback") : null;
                {
                    if (request.PreserveOriginalAudioQuality && sourceSize > 0 && probe?.HasVideo == false)
                    {
                        var copyEst = Math.Max(4096L, (long)(sourceSize * trimRatio));
                        return new ConversionSizeEstimate(copyEst, (long)(copyEst * 0.95), (long)(copyEst * 1.05), true, "StreamCopy");
                    }

                    var sr = request.AudioSampleRate is 44100 or 48000 ? request.AudioSampleRate : (probe?.AudioSampleRate ?? 44100);
                    var ch = request.AudioChannels is 1 or 2 ? request.AudioChannels : (probe?.AudioChannels ?? 2);
                    double kbps = request.AudioFormat switch
                    {
                        AudioFormat.Wav or AudioFormat.Aiff => sr * ch * 16.0 / 1000.0,
                        AudioFormat.Flac or AudioFormat.Alac => sr * ch * 16.0 / 1000.0 * 0.58,
                        _ when request.AudioVbrQuality.HasValue => request.AudioVbrQuality.Value switch
                        {
                            <= 1 => 245,
                            <= 3 => 190,
                            <= 5 => 145,
                            _ => 115
                        },
                        _ => request.AudioBitrate == AudioBitrate.Original ? 256.0 : (int)request.AudioBitrate
                    };

                    var est = Math.Max(4096L, (long)(kbps * 1000.0 / 8.0 * effectiveDur));
                    return new ConversionSizeEstimate(est, (long)(est * 0.85), (long)(est * 1.18), IsApproximate: true, "AudioBitrate");
                }

            case LocalConversionPreset.ConvertToGif:
            case LocalConversionPreset.ConvertToWebP:
                if (effectiveDur <= 0) return null;
                {
                    var fps = Math.Clamp(request.AnimatedFps, 5, 30);
                    var maxW = Math.Clamp(request.AnimatedMaxWidth, 160, 1280);
                    var srcW = probe?.Width ?? 1280;
                    var srcH = probe?.Height ?? 720;
                    var outW = Math.Min(srcW, maxW);
                    var outH = srcW > 0 ? Math.Max(60, (int)Math.Round(srcH * (outW / (double)srcW))) : (int)(outW * 9.0 / 16.0);
                    var bpp = request.Preset == LocalConversionPreset.ConvertToGif ? 0.52 : 0.22;
                    var est = Math.Max(16384L, (long)(outW * outH * fps * effectiveDur * bpp / 8.0));
                    return new ConversionSizeEstimate(est, (long)(est * 0.55), (long)(est * 1.65), IsApproximate: true, "AnimatedEstimate");
                }

            case LocalConversionPreset.CustomVideo:
                if (request.CustomVideoFormat == CustomVideoOutputFormat.Gif)
                {
                    var gifReq = request with
                    {
                        Preset = LocalConversionPreset.ConvertToGif,
                        AnimatedFps = request.CustomVideoFps is >= 5 and <= 30 ? (int)Math.Round(request.CustomVideoFps) : 15,
                        AnimatedMaxWidth = request.CustomVideoMaxHeight > 0 ? (int)Math.Round(request.CustomVideoMaxHeight * 16.0 / 9.0) : 640
                    };
                    return EstimateOutputSize(gifReq, probe);
                }
                return EstimateVideoEncodeSize(
                    effectiveDur,
                    probe,
                    targetMaxHeight: request.CustomVideoMaxHeight,
                    targetFps: request.CustomVideoFps,
                    codec: ResolveCustomVideoCodec(request),
                    crf: Math.Clamp(request.CustomVideoCrf, 14, 38),
                    audioKbps: ResolveCustomAudioEstimateKbps(request, probe));

            case LocalConversionPreset.ResizeResolution:
                return EstimateVideoEncodeSize(
                    effectiveDur,
                    probe,
                    targetMaxHeight: ClampResizeHeight(request.TargetResizeHeight),
                    targetFps: 0,
                    codec: VideoCodecPreference.H264,
                    crf: 20,
                    audioKbps: probe?.HasAudio == false ? 0 : 192);

            case LocalConversionPreset.PrepareForEditorsHdrToSdrCfr:
                return EstimateVideoEncodeSize(
                    effectiveDur,
                    probe,
                    targetMaxHeight: 0,
                    targetFps: ResolveEditorialCfrFps(probe?.Fps, request.TargetCfrFps),
                    codec: VideoCodecPreference.H264,
                    crf: 18,
                    audioKbps: probe?.HasAudio == false ? 0 : 192);

            default:
                return sourceSize > 0
                    ? new ConversionSizeEstimate(sourceSize, (long)(sourceSize * 0.8), (long)(sourceSize * 1.2), true, "Fallback")
                    : null;
        }
    }

    private static ConversionSizeEstimate? EstimateVideoEncodeSize(
        double effectiveDur,
        LocalMediaProbeResult? probe,
        int targetMaxHeight,
        double targetFps,
        VideoCodecPreference codec,
        int crf,
        int audioKbps)
    {
        if (effectiveDur <= 0)
            return null;

        var srcW = probe?.Width is > 0 ? probe.Width.Value : 1920;
        var srcH = probe?.Height is > 0 ? probe.Height.Value : 1080;
        var outH = targetMaxHeight > 0 ? Math.Min(srcH, targetMaxHeight) : srcH;
        var scaleRatio = srcH > 0 ? outH / (double)srcH : 1.0;
        var outW = Math.Max(2, (int)Math.Round(srcW * scaleRatio));

        var srcFps = probe?.Fps is > 0 and <= 240 ? probe.Fps.Value : 30.0;
        var outFps = targetFps is >= 5 and <= 120 ? targetFps : srcFps;

        // Baseline H.264 CRF 22 bitrate scaled by pixel area and sqrt-weighted frame rate
        var pixelFactor = (outW * (double)outH) / (1920.0 * 1080.0);
        var fpsFactor = Math.Pow(Math.Max(10.0, outFps) / 30.0, 0.65);
        var baseH264Crf22Kbps = 4200.0 * Math.Max(0.08, pixelFactor) * fpsFactor;

        // If source bitrate is known and much lower (e.g., screen recording), blend gently to avoid wild overestimation
        if (probe?.BitrateBps is > 0)
        {
            var srcVideoKbps = Math.Max(150.0, probe.BitrateBps.Value / 1000.0 - 160.0);
            var scaledSrc = srcVideoKbps * Math.Pow(scaleRatio, 1.55);
            baseH264Crf22Kbps = (baseH264Crf22Kbps * 0.55) + (scaledSrc * 0.45);
        }

        // CRF doubles/halves bitrate roughly every 6 steps
        var crfFactor = Math.Pow(2.0, (22.0 - crf) / 6.0);
        var codecFactor = codec switch
        {
            VideoCodecPreference.H265 => 0.68,
            VideoCodecPreference.Vp9 => 0.72,
            VideoCodecPreference.Av1 => 0.58,
            _ => 1.0
        };

        var estVideoKbps = Math.Clamp(baseH264Crf22Kbps * crfFactor * codecFactor, 120.0, 120_000.0);
        var totalKbps = estVideoKbps + Math.Max(0, audioKbps);
        var estBytes = Math.Max(8192L, (long)(totalKbps * 1000.0 / 8.0 * effectiveDur * 1.02));
        return new ConversionSizeEstimate(
            estBytes,
            (long)(estBytes * 0.70),
            (long)(estBytes * 1.35),
            IsApproximate: true,
            Basis: "CrfBitrate");
    }

    private static int ResolveCustomAudioEstimateKbps(LocalConversionRequest request, LocalMediaProbeResult? probe)
    {
        if (probe?.HasAudio == false || request.CustomVideoAudioCodec == CustomVideoAudioCodec.None)
            return 0;

        return request.CustomVideoAudioCodec switch
        {
            CustomVideoAudioCodec.Flac => 800,
            CustomVideoAudioCodec.Opus => Math.Clamp(request.CustomVideoAudioBitrateKbps > 0 ? request.CustomVideoAudioBitrateKbps : 160, 64, 320),
            CustomVideoAudioCodec.Mp3 => Math.Clamp(request.CustomVideoAudioBitrateKbps > 0 ? request.CustomVideoAudioBitrateKbps : 192, 96, 320),
            CustomVideoAudioCodec.Copy => 192,
            _ => Math.Clamp(request.CustomVideoAudioBitrateKbps > 0 ? request.CustomVideoAudioBitrateKbps : 192, 64, 320)
        };
    }

    public static VideoCodecPreference ResolveCustomVideoCodec(LocalConversionRequest request)
    {
        if (request.CustomVideoFormat == CustomVideoOutputFormat.WebM)
        {
            return request.CustomVideoCodec is VideoCodecPreference.Vp9 or VideoCodecPreference.Av1
                ? request.CustomVideoCodec
                : VideoCodecPreference.Vp9;
        }

        if (request.CustomVideoFormat == CustomVideoOutputFormat.Wmv)
            return VideoCodecPreference.Auto; // WMV uses native wmv2 encoder for broad Windows compatibility

        if (request.CustomVideoFormat == CustomVideoOutputFormat.Ts)
        {
            return request.CustomVideoCodec == VideoCodecPreference.H265
                ? VideoCodecPreference.H265
                : VideoCodecPreference.H264;
        }

        return request.CustomVideoCodec == VideoCodecPreference.Auto
            ? VideoCodecPreference.H264
            : request.CustomVideoCodec;
    }

    public static string GetCustomVideoExtension(CustomVideoOutputFormat format) => format switch
    {
        CustomVideoOutputFormat.Mkv => "mkv",
        CustomVideoOutputFormat.Mov => "mov",
        CustomVideoOutputFormat.Avi => "avi",
        CustomVideoOutputFormat.WebM => "webm",
        CustomVideoOutputFormat.M4v => "m4v",
        CustomVideoOutputFormat.Ts => "ts",
        CustomVideoOutputFormat.Wmv => "wmv",
        CustomVideoOutputFormat.Gif => "gif",
        _ => "mp4"
    };

    private static long EstimateOutputBytes(LocalConversionRequest request, long inputSizeBytes) =>
        request.Preset switch
        {
            LocalConversionPreset.CompressDiscord10Mb => 12L * 1024 * 1024,
            LocalConversionPreset.CompressWhatsApp25Mb => 28L * 1024 * 1024,
            LocalConversionPreset.CompressCustomTargetMb => (long)(Math.Clamp(request.CustomTargetSizeMb, 1.0, 4096.0) * 1.2 * 1024 * 1024),
            LocalConversionPreset.ExtractAudio => request.AudioFormat is AudioFormat.Wav or AudioFormat.Flac or AudioFormat.Aiff or AudioFormat.Alac
                ? Math.Max(inputSizeBytes, 50L * 1024 * 1024)
                : Math.Max(inputSizeBytes / 4, 10L * 1024 * 1024),
            _ => Math.Max(inputSizeBytes, 10L * 1024 * 1024)
        };

    private static bool HasSufficientDiskSpace(string directory, long estimatedBytes)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrWhiteSpace(root))
                return true;

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return true;

            const long safetyMarginBytes = 25L * 1024 * 1024;
            return drive.AvailableFreeSpace >= estimatedBytes + safetyMarginBytes;
        }
        catch
        {
            return true;
        }
    }

    public static IReadOnlyList<string> BuildFfmpegArguments(
        LocalConversionRequest request,
        LocalMediaProbeResult? probe,
        string inputPath,
        string outputPath,
        HardwareEncoderCapabilities? hwCaps) =>
        BuildFfmpegArgumentsInternal(request, probe, inputPath, outputPath, hwCaps, targetPlanOverride: null, strictVbv: false);

    private static IReadOnlyList<string> BuildFfmpegArgumentsInternal(
        LocalConversionRequest request,
        LocalMediaProbeResult? probe,
        string inputPath,
        string outputPath,
        HardwareEncoderCapabilities? hwCaps,
        TargetSizePlan? targetPlanOverride,
        bool strictVbv)
    {
        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-nostats",
            "-protocol_whitelist", "file,pipe"
        };

        var trimStart = Math.Max(0, request.TrimStartSeconds ?? 0);
        if (request.TrimStartSeconds.HasValue && trimStart > 0)
        {
            args.Add("-ss");
            args.Add(trimStart.ToString("0.###", CultureInfo.InvariantCulture));
        }

        args.Add("-i");
        args.Add(inputPath);

        if (request.TrimEndSeconds.HasValue && request.TrimEndSeconds.Value > trimStart)
        {
            var trimDur = request.TrimEndSeconds.Value - trimStart;
            args.Add("-t");
            args.Add(trimDur.ToString("0.###", CultureInfo.InvariantCulture));
        }

        var hasAudio = probe?.HasAudio ?? true;
        var hasVideo = probe?.HasVideo ?? true;
        var effectiveDuration = ResolveEffectiveDuration(request, probe);
        var durationSec = effectiveDuration > 0 ? effectiveDuration : 60.0;

        switch (request.Preset)
        {
            case LocalConversionPreset.CustomVideo:
                {
                    if (request.CustomVideoFormat == CustomVideoOutputFormat.Gif)
                    {
                        var gifFps = request.CustomVideoFps is >= 5 and <= 30
                            ? (int)Math.Round(request.CustomVideoFps)
                            : Math.Clamp(request.AnimatedFps, 5, 30);
                        var gifScale = request.CustomVideoMaxHeight > 0
                            ? $"scale=-1:'min(ih,{Math.Clamp(request.CustomVideoMaxHeight, 120, 1080)})':flags=lanczos"
                            : $"scale='min(iw,{Math.Clamp(request.AnimatedMaxWidth, 160, 1280)})':-1:flags=lanczos";
                        args.AddRange([
                            "-vf", $"fps={gifFps},{gifScale},split[s0][s1];[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=5",
                            "-loop", "0",
                            outputPath
                        ]);
                        break;
                    }

                    var crf = Math.Clamp(request.CustomVideoCrf, 14, 38);
                    var maxH = request.CustomVideoMaxHeight > 0 ? Math.Clamp(request.CustomVideoMaxHeight, 144, 4320) : 0;

                    if (maxH > 0)
                    {
                        args.AddRange(["-vf", $"scale=-2:'trunc(min(ih,{maxH})/2)*2'"]);
                    }
                    else if (NeedsEvenDimensionsFilter(probe))
                    {
                        args.AddRange(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"]);
                    }

                    if (request.CustomVideoFps is >= 5 and <= 120)
                    {
                        args.AddRange(["-r", request.CustomVideoFps.ToString("0.###", CultureInfo.InvariantCulture)]);
                    }

                    if (request.CustomVideoFormat == CustomVideoOutputFormat.Wmv)
                    {
                        // Map CRF (14..38) to wmv2 q:v scale (2..18)
                        var wmvQ = Math.Clamp((int)Math.Round((crf - 12) * 0.65), 2, 18);
                        args.AddRange(["-c:v", "wmv2", "-q:v", wmvQ.ToString(CultureInfo.InvariantCulture)]);
                    }
                    else
                    {
                        var resolvedCodec = ResolveCustomVideoCodec(request);
                        AppendCustomVideoCodecArgs(
                            args,
                            resolvedCodec,
                            request.CustomVideoFormat,
                            request.HardwareAcceleration,
                            hwCaps,
                            request.ConversionPreset,
                            crf);
                    }

                    AppendCustomVideoAudioArgs(args, request, probe, hasAudio);

                    if (request.CustomVideoFormat is CustomVideoOutputFormat.Mp4 or CustomVideoOutputFormat.Mov or CustomVideoOutputFormat.M4v)
                        args.AddRange(["-movflags", "+faststart"]);

                    args.Add(outputPath);
                    break;
                }

            case LocalConversionPreset.CompressDiscord10Mb:
            case LocalConversionPreset.CompressWhatsApp25Mb:
            case LocalConversionPreset.CompressCustomTargetMb:
                {
                    var plan = targetPlanOverride ?? EvaluateTargetSizePlan(request, durationSec, hasAudio);
                    var vKbps = plan.VideoKbps;
                    var aKbps = plan.AudioKbps;
                    var maxH = plan.MaxHeight;
                    var maxRateKbps = strictVbv ? vKbps : Math.Max(vKbps, (int)Math.Floor(vKbps * 1.08));
                    var bufSizeKbps = strictVbv ? vKbps : Math.Max(vKbps, vKbps * 2);

                    if (maxH.HasValue && (probe?.Height is not { } srcH || srcH > maxH.Value))
                    {
                        args.Add("-vf");
                        args.Add($"scale=-2:'trunc(min(ih,{maxH.Value})/2)*2'");
                    }
                    else if (NeedsEvenDimensionsFilter(probe))
                    {
                        args.Add("-vf");
                        args.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2");
                    }

                    var preset = request.ConversionPreset is "fast" or "medium" or "slow" ? request.ConversionPreset : "medium";
                    var encoderMode = ResolveHardwareMode(request.HardwareAcceleration, hwCaps);
                    switch (encoderMode)
                    {
                        case HardwareAccelerationMode.NvidiaNvenc:
                            args.AddRange(["-c:v", "h264_nvenc", "-preset", "p4", "-b:v", $"{vKbps}k", "-maxrate", $"{maxRateKbps}k", "-bufsize", $"{bufSizeKbps}k", "-pix_fmt", "yuv420p"]);
                            break;
                        case HardwareAccelerationMode.AmdAmf:
                            args.AddRange(["-c:v", "h264_amf", "-quality", "balanced", "-b:v", $"{vKbps}k", "-maxrate", $"{maxRateKbps}k", "-pix_fmt", "yuv420p"]);
                            break;
                        case HardwareAccelerationMode.IntelQsv:
                            args.AddRange(["-c:v", "h264_qsv", "-b:v", $"{vKbps}k", "-maxrate", $"{maxRateKbps}k", "-pix_fmt", "yuv420p"]);
                            break;
                        default:
                            args.AddRange(["-c:v", "libx264", "-preset", preset, "-b:v", $"{vKbps}k", "-maxrate", $"{maxRateKbps}k", "-bufsize", $"{bufSizeKbps}k", "-pix_fmt", "yuv420p"]);
                            break;
                    }

                    if (hasAudio && aKbps > 0)
                    {
                        if (aKbps <= 32)
                            args.AddRange(["-c:a", "aac", "-ac", "1", "-b:a", $"{aKbps}k"]);
                        else
                            args.AddRange(["-c:a", "aac", "-b:a", $"{aKbps}k"]);
                    }
                    else
                    {
                        args.Add("-an");
                    }

                    args.AddRange(["-movflags", "+faststart", outputPath]);
                    break;
                }

            case LocalConversionPreset.LosslessTrim:
                {
                    var outExt = Path.GetExtension(outputPath).ToLowerInvariant();
                    args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero"]);
                    if (outExt is ".mp4" or ".mov" or ".m4v" or ".m4a")
                        args.AddRange(["-movflags", "+faststart"]);
                    args.Add(outputPath);
                    break;
                }

            case LocalConversionPreset.PrepareForEditorsHdrToSdrCfr:
                {
                    var targetFps = ResolveEditorialCfrFps(probe?.Fps, request.TargetCfrFps);
                    var vf = probe?.IsHdr == true
                        ? "scale=trunc(iw/2)*2:trunc(ih/2)*2,zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p"
                        : "scale=trunc(iw/2)*2:trunc(ih/2)*2,format=yuv420p";

                    args.AddRange(["-vf", vf]);
                    args.AddRange(["-fps_mode", "cfr", "-r", targetFps.ToString("0.###", CultureInfo.InvariantCulture)]);
                    AppendH264QualityEncoderArgs(args, request.HardwareAcceleration, hwCaps, request.ConversionPreset, crf: 18);
                    args.AddRange(["-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv"]);

                    if (hasAudio)
                        args.AddRange(["-c:a", "aac", "-b:a", "192k"]);
                    else
                        args.Add("-an");

                    args.AddRange(["-movflags", "+faststart", outputPath]);
                    break;
                }

            case LocalConversionPreset.NormalizeAudioLufs:
                {
                    var outExt = Path.GetExtension(outputPath).ToLowerInvariant();
                    args.AddRange(["-af", BuildLoudnormFilter(request.LoudnessTargetLufs)]);
                    var effectiveSr = ResolveLoudnormOutputSampleRate(outExt, probe?.AudioCodec, request.AudioSampleRate, probe?.AudioSampleRate);
                    var effectiveCh = request.AudioChannels is 1 or 2
                        ? request.AudioChannels
                        : (probe?.AudioChannels is > 0 ? probe.AudioChannels.Value : 0);

                    if (hasVideo)
                    {
                        args.AddRange(["-c:v", "copy"]);
                        if (outExt == ".webm")
                            args.AddRange(["-c:a", "libopus", "-b:a", "160k"]);
                        else
                            args.AddRange(["-c:a", "aac", "-b:a", "192k"]);

                        args.AddRange(["-ar", effectiveSr.ToString(CultureInfo.InvariantCulture)]);
                        if (effectiveCh > 0)
                            args.AddRange(["-ac", effectiveCh.ToString(CultureInfo.InvariantCulture)]);

                        if (outExt is ".mp4" or ".mov" or ".m4v")
                            args.AddRange(["-movflags", "+faststart"]);
                    }
                    else
                    {
                        args.Add("-vn");
                        AppendAudioCodecByExtension(args, outExt, probe?.AudioCodec, request.AudioBitrate, request.AudioVbrQuality, probe?.BitrateBps);
                        args.AddRange(["-ar", effectiveSr.ToString(CultureInfo.InvariantCulture)]);
                        if (effectiveCh > 0)
                            args.AddRange(["-ac", effectiveCh.ToString(CultureInfo.InvariantCulture)]);
                    }

                    args.Add(outputPath);
                    break;
                }

            case LocalConversionPreset.ResizeResolution:
                {
                    var targetH = ClampResizeHeight(request.TargetResizeHeight);
                    args.AddRange(["-vf", $"scale=-2:'trunc(min(ih,{targetH})/2)*2'"]);
                    AppendH264QualityEncoderArgs(args, request.HardwareAcceleration, hwCaps, request.ConversionPreset, crf: 20);

                    if (!hasAudio)
                        args.Add("-an");
                    else if (IsMp4SafeAudioCodec(probe?.AudioCodec))
                        args.AddRange(["-c:a", "copy"]);
                    else
                        args.AddRange(["-c:a", "aac", "-b:a", "192k"]);

                    args.AddRange(["-movflags", "+faststart", outputPath]);
                    break;
                }

            case LocalConversionPreset.RemuxToMp4:
                {
                    var mp4SafeAudio = IsMp4SafeAudioCodec(probe?.AudioCodec);

                    if (IsMp4CompatibleVideoCodec(probe?.VideoCodec))
                    {
                        args.AddRange(["-c:v", "copy"]);
                    }
                    else
                    {
                        if (NeedsEvenDimensionsFilter(probe))
                        {
                            args.Add("-vf");
                            args.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2");
                        }

                        AppendH264QualityEncoderArgs(args, request.HardwareAcceleration, hwCaps, request.ConversionPreset, crf: 20);
                    }

                    if (!hasAudio)
                        args.Add("-an");
                    else if (mp4SafeAudio)
                        args.AddRange(["-c:a", "copy"]);
                    else
                        args.AddRange(["-c:a", "aac", "-b:a", "192k"]);

                    args.AddRange(["-movflags", "+faststart", outputPath]);
                    break;
                }

            case LocalConversionPreset.ExtractAudio:
                {
                    args.Add("-vn");
                    var hasCustomAudioParams = request.AudioSampleRate is 44100 or 48000 ||
                                               request.AudioChannels is 1 or 2 ||
                                               request.AudioVbrQuality.HasValue;
                    var isOriginal = request.AudioBitrate == AudioBitrate.Original;

                    if ((request.PreserveOriginalAudioQuality && !hasCustomAudioParams) ||
                        (!hasCustomAudioParams && isOriginal && IsStreamCopyCompatibleAudio(probe?.AudioCodec, request.AudioFormat)))
                    {
                        args.AddRange(["-c:a", "copy", outputPath]);
                        break;
                    }

                    AppendAudioEncodeArguments(
                        args,
                        request.AudioFormat,
                        request.AudioBitrate,
                        request.AudioSampleRate,
                        request.AudioChannels,
                        request.AudioVbrQuality);
                    args.Add(outputPath);
                    break;
                }

            case LocalConversionPreset.RemoveAudioMute:
                {
                    var outExt = Path.GetExtension(outputPath).ToLowerInvariant();
                    args.AddRange(["-c:v", "copy", "-an"]);
                    if (outExt is ".mp4" or ".mov" or ".m4v")
                        args.AddRange(["-movflags", "+faststart"]);
                    args.Add(outputPath);
                    break;
                }

            case LocalConversionPreset.ConvertToGif:
                {
                    var fps = Math.Clamp(request.AnimatedFps, 5, 30);
                    var maxW = Math.Clamp(request.AnimatedMaxWidth, 160, 1280);
                    args.AddRange([
                        "-vf", $"fps={fps},scale='min(iw,{maxW})':-1:flags=lanczos,split[s0][s1];[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=5",
                        "-loop", "0",
                        outputPath
                    ]);
                    break;
                }

            case LocalConversionPreset.ConvertToWebP:
                {
                    var fps = Math.Clamp(request.AnimatedFps, 5, 30);
                    var maxW = Math.Clamp(request.AnimatedMaxWidth, 160, 1280);
                    args.AddRange([
                        "-vcodec", "libwebp",
                        "-vf", $"fps={fps},scale='min(iw,{maxW})':-1:flags=lanczos",
                        "-lossless", "0",
                        "-compression_level", "4",
                        "-q:v", "75",
                        "-loop", "0",
                        "-an",
                        outputPath
                    ]);
                    break;
                }
        }

        return args;
    }

    public static (string Extension, string Suffix) ResolveOutputExtensionAndSuffix(
        LocalConversionRequest request,
        LocalMediaProbeResult? probe = null)
    {
        var rawExt = Path.GetExtension(request.InputFilePath ?? string.Empty).TrimStart('.').ToLowerInvariant();
        var isSupportedInputExt = !string.IsNullOrEmpty(rawExt) && SupportedMediaExtensions.Contains("." + rawExt);

        if (request.Preset == LocalConversionPreset.CustomVideo)
        {
            var customExt = GetCustomVideoExtension(request.CustomVideoFormat);
            var suffix = string.Equals(rawExt, customExt, StringComparison.OrdinalIgnoreCase)
                ? "_converted"
                : string.Empty;
            return (customExt, suffix);
        }

        if (request.Preset == LocalConversionPreset.RemoveAudioMute)
        {
            var muteExt = rawExt is "mp4" or "mkv" or "mov" or "webm" or "avi" or "flv" or "wmv" or "m4v" or "ts" or "mts" or "3gp" or "ogv"
                ? rawExt
                : "mp4";
            return (muteExt, "_muted");
        }

        if (request.Preset == LocalConversionPreset.LosslessTrim)
        {
            var trimExt = isSupportedInputExt ? rawExt : "mp4";
            return (trimExt, "_trim");
        }

        if (request.Preset == LocalConversionPreset.NormalizeAudioLufs)
        {
            var hasVideo = probe?.HasVideo ?? (rawExt is not ("mp3" or "m4a" or "aac" or "wav" or "flac" or "ogg" or "opus" or "wma" or "aiff" or "aif" or "alac"));
            var normExt = hasVideo
                ? (rawExt is "mp4" or "mkv" or "mov" or "webm" or "m4v" ? rawExt : "mp4")
                : (rawExt is "mp3" or "m4a" or "wav" or "flac" or "ogg" or "opus" or "aiff" or "wma" ? rawExt : "m4a");
            var lufsInt = Math.Abs((int)Math.Round(NormalizeLoudnessTargetLufs(request.LoudnessTargetLufs)));
            return (normExt, $"_norm{lufsInt}lufs");
        }

        if (request.Preset == LocalConversionPreset.ExtractAudio &&
            request.PreserveOriginalAudioQuality &&
            request.AudioSampleRate is not (44100 or 48000) &&
            request.AudioChannels is not (1 or 2) &&
            !request.AudioVbrQuality.HasValue)
        {
            var origExt = ResolveOriginalExtractExtension(rawExt, probe?.AudioCodec);
            return (origExt, "_audio");
        }

        return request.Preset switch
        {
            LocalConversionPreset.CompressDiscord10Mb => ("mp4", "_discord"),
            LocalConversionPreset.CompressWhatsApp25Mb => ("mp4", "_whatsapp"),
            LocalConversionPreset.CompressCustomTargetMb => ("mp4", $"_{(int)Math.Round(Math.Clamp(request.CustomTargetSizeMb, 1, 4096))}mb"),
            LocalConversionPreset.PrepareForEditorsHdrToSdrCfr => ("mp4", "_editor_sdr"),
            LocalConversionPreset.ResizeResolution => ("mp4", $"_{ClampResizeHeight(request.TargetResizeHeight)}p"),
            LocalConversionPreset.ConcatenateClips => ("mp4", "_joined"),
            LocalConversionPreset.RemuxToMp4 => ("mp4", "_remux"),
            LocalConversionPreset.ExtractAudio => (FormatSelectionEngine.GetExtensionForAudioFormat(request.AudioFormat), "_audio"),
            LocalConversionPreset.ConvertToGif => ("gif", string.Empty),
            LocalConversionPreset.ConvertToWebP => ("webp", string.Empty),
            _ => ("mp4", "_converted")
        };
    }

    public static void AppendAudioEncodeArguments(
        List<string> args,
        AudioFormat format,
        AudioBitrate bitrate,
        int sampleRate = 0,
        int channels = 0,
        int? vbrQuality = null)
    {
        var isOriginal = bitrate == AudioBitrate.Original;
        var bitrateArg = isOriginal ? "320k" : $"{(int)bitrate}k";

        switch (format)
        {
            case AudioFormat.Mp3:
                if (vbrQuality.HasValue)
                    args.AddRange(["-c:a", "libmp3lame", "-q:a", Math.Clamp(vbrQuality.Value, 0, 9).ToString(CultureInfo.InvariantCulture)]);
                else if (isOriginal)
                    args.AddRange(["-c:a", "libmp3lame", "-q:a", "0"]);
                else
                    args.AddRange(["-c:a", "libmp3lame", "-b:a", bitrateArg]);
                break;

            case AudioFormat.M4a:
            case AudioFormat.Aac:
                if (vbrQuality.HasValue)
                {
                    var aacKbps = vbrQuality.Value switch
                    {
                        <= 1 => "256k",
                        <= 3 => "192k",
                        <= 5 => "160k",
                        _ => "128k"
                    };
                    args.AddRange(["-c:a", "aac", "-b:a", aacKbps]);
                }
                else
                {
                    args.AddRange(["-c:a", "aac", "-b:a", isOriginal ? "256k" : bitrateArg]);
                }
                break;

            case AudioFormat.Wav:
                args.AddRange(["-c:a", "pcm_s16le"]);
                break;

            case AudioFormat.Flac:
                args.AddRange(["-c:a", "flac"]);
                break;

            case AudioFormat.Ogg:
                if (vbrQuality.HasValue)
                {
                    var vorbisQ = Math.Clamp(10 - vbrQuality.Value, 1, 10);
                    args.AddRange(["-c:a", "libvorbis", "-q:a", vorbisQ.ToString(CultureInfo.InvariantCulture)]);
                }
                else if (isOriginal)
                {
                    args.AddRange(["-c:a", "libvorbis", "-q:a", "8"]);
                }
                else
                {
                    args.AddRange(["-c:a", "libvorbis", "-b:a", bitrateArg]);
                }
                break;

            case AudioFormat.Opus:
                if (vbrQuality.HasValue)
                {
                    var opusKbps = vbrQuality.Value switch
                    {
                        <= 1 => "256k",
                        <= 3 => "192k",
                        <= 5 => "128k",
                        _ => "96k"
                    };
                    args.AddRange(["-c:a", "libopus", "-vbr", "on", "-b:a", opusKbps]);
                }
                else
                {
                    args.AddRange(["-c:a", "libopus", "-b:a", isOriginal ? "256k" : bitrateArg]);
                }
                break;

            case AudioFormat.Aiff:
                args.AddRange(["-c:a", "pcm_s16be"]);
                break;

            case AudioFormat.Wma:
                args.AddRange(["-c:a", "wmav2", "-b:a", isOriginal ? "192k" : bitrateArg]);
                break;

            case AudioFormat.Alac:
                args.AddRange(["-c:a", "alac"]);
                break;
        }

        var effectiveSampleRate = FormatSelectionEngine.NormalizeAudioSampleRateForFormat(format, sampleRate);
        if (effectiveSampleRate > 0)
        {
            args.AddRange(["-ar", effectiveSampleRate.ToString(CultureInfo.InvariantCulture)]);
        }

        if (channels is 1 or 2)
        {
            args.AddRange(["-ac", channels.ToString(CultureInfo.InvariantCulture)]);
        }
    }

    /// <summary>
    /// Selects an explicit output sample rate after FFmpeg's <c>loudnorm</c> filter (which internally
    /// upsamples to 192 kHz) so normalized WAV/FLAC/MP3/AAC/Opus outputs preserve the requested or
    /// original sample rate instead of inflating to 192 kHz or switching away from 44.1 kHz (BUG-016).
    /// </summary>
    public static int ResolveLoudnormOutputSampleRate(
        string outputExt,
        string? sourceAudioCodec,
        int requestedSampleRate,
        int? probedSampleRate)
    {
        var ext = (outputExt ?? string.Empty).Trim().ToLowerInvariant();
        if (ext is ".opus" or ".webm")
        {
            if (requestedSampleRate is 8000 or 12000 or 16000 or 24000 or 48000)
                return requestedSampleRate;
            if (probedSampleRate is 8000 or 12000 or 16000 or 24000 or 48000)
                return probedSampleRate.Value;
            return 48000;
        }

        var candidate = requestedSampleRate is 44100 or 48000
            ? requestedSampleRate
            : (probedSampleRate is >= 8000 and <= 192000 ? probedSampleRate.Value : 48000);

        var isLossless = ext is ".wav" or ".flac" or ".aiff" or ".aif" ||
                         (ext == ".m4a" && string.Equals(sourceAudioCodec, "alac", StringComparison.OrdinalIgnoreCase));
        if (isLossless)
            return candidate;

        // Standard lossy codecs (MP3/AAC/Vorbis/WMA) cap cleanly at 48 kHz
        return candidate > 48000 ? 48000 : candidate;
    }

    private static string ResolveOriginalExtractExtension(string rawExt, string? probeAudioCodec)
    {
        var c = probeAudioCodec?.Trim().ToLowerInvariant() ?? string.Empty;
        if (c is "mp3" or "mp3float") return "mp3";
        if (c is "aac" or "mp4a" or "alac") return "m4a";
        if (c is "opus") return "opus";
        if (c is "vorbis") return "ogg";
        if (c is "flac") return "flac";
        if (c.StartsWith("wma", StringComparison.Ordinal)) return "wma";
        if (c.StartsWith("pcm_", StringComparison.Ordinal)) return rawExt is "aiff" or "aif" ? "aiff" : "wav";
        if (rawExt is "mp3" or "m4a" or "wav" or "flac" or "ogg" or "opus" or "aiff" or "wma")
            return rawExt;
        return "m4a";
    }

    private static void AppendH264QualityEncoderArgs(
        List<string> args,
        HardwareAccelerationMode requestedHw,
        HardwareEncoderCapabilities? hwCaps,
        string conversionPreset,
        int crf)
    {
        var preset = conversionPreset is "fast" or "medium" or "slow" ? conversionPreset : "medium";
        var encoderMode = ResolveHardwareMode(requestedHw, hwCaps);
        switch (encoderMode)
        {
            case HardwareAccelerationMode.NvidiaNvenc:
                args.AddRange(["-c:v", "h264_nvenc", "-preset", "p4", "-cq", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p"]);
                break;
            case HardwareAccelerationMode.AmdAmf:
                args.AddRange(["-c:v", "h264_amf", "-quality", crf <= 18 ? "quality" : "balanced", "-pix_fmt", "yuv420p"]);
                break;
            case HardwareAccelerationMode.IntelQsv:
                args.AddRange(["-c:v", "h264_qsv", "-global_quality", (crf + 1).ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p"]);
                break;
            default:
                args.AddRange(["-c:v", "libx264", "-preset", preset, "-crf", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p"]);
                break;
        }
    }

    public static void AppendAudioCodecByExtension(
        List<string> args,
        string ext,
        string? sourceAudioCodec = null,
        AudioBitrate requestedBitrate = AudioBitrate.Original,
        int? requestedVbrQuality = null,
        long? probedBitrateBps = null)
    {
        var effectiveBitrateKbps = requestedBitrate != AudioBitrate.Original
            ? (int)requestedBitrate
            : (probedBitrateBps is >= 32_000 and <= 320_000 ? (int)Math.Clamp(Math.Round(probedBitrateBps.Value / 1000.0), 64, 320) : 0);

        switch (ext)
        {
            case ".mp3":
                if (requestedVbrQuality.HasValue)
                    args.AddRange(["-c:a", "libmp3lame", "-q:a", Math.Clamp(requestedVbrQuality.Value, 0, 9).ToString(CultureInfo.InvariantCulture)]);
                else if (effectiveBitrateKbps > 0)
                    args.AddRange(["-c:a", "libmp3lame", "-b:a", $"{effectiveBitrateKbps}k"]);
                else
                    args.AddRange(["-c:a", "libmp3lame", "-b:a", "320k"]);
                break;
            case ".flac":
                args.AddRange(["-c:a", "flac"]);
                break;
            case ".wav":
                args.AddRange(["-c:a", "pcm_s16le"]);
                break;
            case ".aiff":
            case ".aif":
                args.AddRange(["-c:a", "pcm_s16be"]);
                break;
            case ".wma":
                args.AddRange(["-c:a", "wmav2", "-b:a", effectiveBitrateKbps > 0 ? $"{effectiveBitrateKbps}k" : "192k"]);
                break;
            case ".ogg":
                if (requestedVbrQuality.HasValue)
                    args.AddRange(["-c:a", "libvorbis", "-q:a", Math.Clamp(10 - requestedVbrQuality.Value, 1, 10).ToString(CultureInfo.InvariantCulture)]);
                else if (effectiveBitrateKbps > 0)
                    args.AddRange(["-c:a", "libvorbis", "-b:a", $"{effectiveBitrateKbps}k"]);
                else
                    args.AddRange(["-c:a", "libvorbis", "-q:a", "8"]);
                break;
            case ".opus":
                if (requestedVbrQuality.HasValue)
                {
                    var opusVbrKbps = requestedVbrQuality.Value switch
                    {
                        <= 1 => "256k",
                        <= 3 => "192k",
                        <= 5 => "128k",
                        _ => "96k"
                    };
                    args.AddRange(["-c:a", "libopus", "-vbr", "on", "-b:a", opusVbrKbps]);
                }
                else
                {
                    args.AddRange(["-c:a", "libopus", "-b:a", effectiveBitrateKbps > 0 ? $"{effectiveBitrateKbps}k" : "192k"]);
                }
                break;
            case ".m4a" when string.Equals(sourceAudioCodec, "alac", StringComparison.OrdinalIgnoreCase):
                args.AddRange(["-c:a", "alac"]);
                break;
            default:
                args.AddRange(["-c:a", "aac", "-b:a", effectiveBitrateKbps > 0 ? $"{effectiveBitrateKbps}k" : "256k"]);
                break;
        }
    }

    private static void AppendCustomVideoCodecArgs(
        List<string> args,
        VideoCodecPreference codec,
        CustomVideoOutputFormat container,
        HardwareAccelerationMode requestedHw,
        HardwareEncoderCapabilities? hwCaps,
        string conversionPreset,
        int crf)
    {
        var preset = conversionPreset is "fast" or "medium" or "slow" ? conversionPreset : "medium";
        switch (codec)
        {
            case VideoCodecPreference.H265:
                {
                    var hevcMode = ResolveHardwareMode(requestedHw, hwCaps, forHevc: true);
                    switch (hevcMode)
                    {
                        case HardwareAccelerationMode.NvidiaNvenc:
                            args.AddRange(["-c:v", "hevc_nvenc", "-preset", "p4", "-cq", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p"]);
                            break;
                        case HardwareAccelerationMode.AmdAmf:
                            args.AddRange(["-c:v", "hevc_amf", "-quality", crf <= 18 ? "quality" : "balanced", "-pix_fmt", "yuv420p"]);
                            break;
                        case HardwareAccelerationMode.IntelQsv:
                            args.AddRange(["-c:v", "hevc_qsv", "-global_quality", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p"]);
                            break;
                        default:
                            args.AddRange(["-c:v", "libx265", "-preset", preset, "-crf", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p"]);
                            break;
                    }

                    if (container is CustomVideoOutputFormat.Mp4 or CustomVideoOutputFormat.Mov or CustomVideoOutputFormat.M4v)
                        args.AddRange(["-tag:v", "hvc1"]);
                    break;
                }

            case VideoCodecPreference.Vp9:
                {
                    var vp9Crf = Math.Clamp(crf + 6, 15, 50);
                    args.AddRange(["-c:v", "libvpx-vp9", "-crf", vp9Crf.ToString(CultureInfo.InvariantCulture), "-b:v", "0", "-row-mt", "1", "-pix_fmt", "yuv420p"]);
                    break;
                }

            case VideoCodecPreference.Av1:
                {
                    var av1Crf = Math.Clamp(crf + 6, 18, 50);
                    args.AddRange(["-c:v", "libsvtav1", "-crf", av1Crf.ToString(CultureInfo.InvariantCulture), "-preset", "6", "-pix_fmt", "yuv420p"]);
                    break;
                }

            default:
                AppendH264QualityEncoderArgs(args, requestedHw, hwCaps, preset, crf);
                break;
        }
    }

    private static void AppendCustomVideoAudioArgs(
        List<string> args,
        LocalConversionRequest request,
        LocalMediaProbeResult? probe,
        bool hasAudio)
    {
        if (!hasAudio || request.CustomVideoAudioCodec == CustomVideoAudioCodec.None)
        {
            args.Add("-an");
            return;
        }

        var bitrateKbps = Math.Clamp(request.CustomVideoAudioBitrateKbps > 0 ? request.CustomVideoAudioBitrateKbps : 192, 64, 320);
        var container = request.CustomVideoFormat;

        if (request.CustomVideoAudioCodec == CustomVideoAudioCodec.Copy &&
            IsAudioCodecCompatibleWithContainer(probe?.AudioCodec, container))
        {
            args.AddRange(["-c:a", "copy"]);
            return;
        }

        if (container == CustomVideoOutputFormat.WebM)
        {
            args.AddRange(["-c:a", "libopus", "-b:a", $"{Math.Clamp(bitrateKbps, 64, 256)}k"]);
            return;
        }

        if (container == CustomVideoOutputFormat.Wmv)
        {
            args.AddRange(["-c:a", "wmav2", "-b:a", $"{bitrateKbps}k"]);
            return;
        }

        switch (request.CustomVideoAudioCodec)
        {
            case CustomVideoAudioCodec.Opus:
                args.AddRange(["-c:a", "libopus", "-b:a", $"{bitrateKbps}k"]);
                break;
            case CustomVideoAudioCodec.Mp3:
                args.AddRange(["-c:a", "libmp3lame", "-b:a", $"{bitrateKbps}k"]);
                break;
            case CustomVideoAudioCodec.Flac when container is CustomVideoOutputFormat.Mkv or CustomVideoOutputFormat.Mov:
                args.AddRange(["-c:a", "flac"]);
                break;
            default:
                args.AddRange(["-c:a", "aac", "-b:a", $"{bitrateKbps}k"]);
                break;
        }
    }

    private static bool IsAudioCodecCompatibleWithContainer(string? sourceAudioCodec, CustomVideoOutputFormat container)
    {
        if (string.IsNullOrWhiteSpace(sourceAudioCodec))
            return false;

        var c = sourceAudioCodec.Trim().ToLowerInvariant();
        return container switch
        {
            CustomVideoOutputFormat.Mkv => true,
            CustomVideoOutputFormat.WebM => c is "opus" or "vorbis",
            CustomVideoOutputFormat.Wmv => c.StartsWith("wma", StringComparison.Ordinal) || c.Contains("mp3", StringComparison.Ordinal),
            CustomVideoOutputFormat.Ts => c.Contains("aac", StringComparison.Ordinal) || c.Contains("mp3", StringComparison.Ordinal) || c.Contains("ac3", StringComparison.Ordinal),
            _ => IsMp4SafeAudioCodec(c)
        };
    }

    private static HardwareAccelerationMode ResolveHardwareMode(
        HardwareAccelerationMode requested,
        HardwareEncoderCapabilities? caps,
        bool forHevc = false)
    {
        if (caps is null || requested == HardwareAccelerationMode.CpuOnly)
            return HardwareAccelerationMode.CpuOnly;

        if (forHevc)
        {
            return requested switch
            {
                HardwareAccelerationMode.NvidiaNvenc => caps.HasHevcNvidiaNvenc ? HardwareAccelerationMode.NvidiaNvenc : HardwareAccelerationMode.CpuOnly,
                HardwareAccelerationMode.AmdAmf => caps.HasHevcAmdAmf ? HardwareAccelerationMode.AmdAmf : HardwareAccelerationMode.CpuOnly,
                HardwareAccelerationMode.IntelQsv => caps.HasHevcIntelQsv ? HardwareAccelerationMode.IntelQsv : HardwareAccelerationMode.CpuOnly,
                HardwareAccelerationMode.Auto => caps.HasHevcNvidiaNvenc ? HardwareAccelerationMode.NvidiaNvenc
                    : caps.HasHevcAmdAmf ? HardwareAccelerationMode.AmdAmf
                    : caps.HasHevcIntelQsv ? HardwareAccelerationMode.IntelQsv
                    : HardwareAccelerationMode.CpuOnly,
                _ => HardwareAccelerationMode.CpuOnly
            };
        }

        return requested switch
        {
            HardwareAccelerationMode.NvidiaNvenc => caps.HasNvidiaNvenc ? HardwareAccelerationMode.NvidiaNvenc : HardwareAccelerationMode.CpuOnly,
            HardwareAccelerationMode.AmdAmf => caps.HasAmdAmf ? HardwareAccelerationMode.AmdAmf : HardwareAccelerationMode.CpuOnly,
            HardwareAccelerationMode.IntelQsv => caps.HasIntelQsv ? HardwareAccelerationMode.IntelQsv : HardwareAccelerationMode.CpuOnly,
            HardwareAccelerationMode.Auto => caps.RecommendedMode,
            _ => HardwareAccelerationMode.CpuOnly
        };
    }

    private static double? ParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "0/0")
            return null;

        var parts = raw.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0 && num > 0)
        {
            return num / den;
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var direct) && direct > 0)
            return direct;

        return null;
    }

    private static string? GetJsonString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;

    private static bool DetectHdr(
        string? transfer,
        string? primaries,
        string? space,
        string? pixFmt,
        JsonElement streamEl)
    {
        if (!string.IsNullOrWhiteSpace(transfer) &&
            (transfer.Equals("smpte2084", StringComparison.OrdinalIgnoreCase) ||
             transfer.Equals("arib-std-b67", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(primaries) &&
            primaries.Contains("bt2020", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(pixFmt) &&
            (pixFmt.Contains("10", StringComparison.OrdinalIgnoreCase) ||
             pixFmt.Contains("12", StringComparison.OrdinalIgnoreCase) ||
             pixFmt.Contains("p010", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (streamEl.TryGetProperty("side_data_list", out var sideData) && sideData.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sideData.EnumerateArray())
            {
                var sdType = GetJsonString(item, "side_data_type");
                if (!string.IsNullOrWhiteSpace(sdType) &&
                    (sdType.Contains("DOVI", StringComparison.OrdinalIgnoreCase) ||
                     sdType.Contains("Dolby Vision", StringComparison.OrdinalIgnoreCase) ||
                     sdType.Contains("Mastering display metadata", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
