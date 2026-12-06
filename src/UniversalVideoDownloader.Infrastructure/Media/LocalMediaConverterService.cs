using System.Globalization;
using System.Text;
using System.Text.Json;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.Media;

/// <summary>
/// Offline local FFmpeg media converter & size-target compressor (Discord 10 MB, WhatsApp 25 MB,
/// custom target MB, lossless MP4 remux, audio extraction, mute, animated GIF/WebP).
/// Enforces R2 security: verified co-located FFmpeg/FFprobe binaries, ArgumentList without shell,
/// and strict '-protocol_whitelist file,pipe'.
/// </summary>
public sealed class LocalMediaConverterService : ILocalMediaConverterService
{
    private readonly DependencyManager _dependencies;
    private readonly IHardwareAccelerationDetector _hwDetector;
    private readonly ProcessRunner _runner;
    private readonly IDiagnosticsLogger _logger;

    public static readonly HashSet<string> SupportedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".flv", ".wmv", ".m4v", ".ts", ".mts", ".3gp", ".ogv",
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma"
    };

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

        var ffprobePath = _dependencies.ResolveToolPath("ffprobe.exe");
        if (!File.Exists(ffprobePath))
        {
            return new LocalMediaProbeResult(
                fullPath, fileInfo.Name, fileInfo.Length, 0, null, null, string.Empty, string.Empty, true, true);
        }

        var args = new[]
        {
            "-v", "quiet",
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
                fullPath, fileInfo.Name, fileInfo.Length, 0, null, null, string.Empty, string.Empty, true, true);
        }

        try
        {
            using var doc = JsonDocument.Parse(res.StandardOutput);
            var root = doc.RootElement;

            double duration = 0;
            if (root.TryGetProperty("format", out var fmt) &&
                fmt.TryGetProperty("duration", out var durEl) &&
                double.TryParse(durEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedDur) &&
                parsedDur > 0)
            {
                duration = parsedDur;
            }

            int? width = null;
            int? height = null;
            var vcodec = string.Empty;
            var acodec = string.Empty;
            var hasVideo = false;
            var hasAudio = false;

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
                        }
                    }
                    else if (codecType == "audio" && !hasAudio)
                    {
                        hasAudio = true;
                        acodec = codecName;
                    }
                }
            }

            return new LocalMediaProbeResult(
                fullPath,
                fileInfo.Name,
                fileInfo.Length,
                duration,
                width,
                height,
                vcodec,
                acodec,
                hasVideo,
                hasAudio);
        }
        catch (Exception ex)
        {
            _logger.Warn("LocalConverter", $"FFprobe parse failed: {ex.Message}");
            return new LocalMediaProbeResult(
                fullPath, fileInfo.Name, fileInfo.Length, 0, null, null, string.Empty, string.Empty, true, true);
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

        var inputPath = Path.GetFullPath(request.InputFilePath);
        var inputSize = new FileInfo(inputPath).Length;

        var ffmpegPath = _dependencies.ResolveToolPath("ffmpeg.exe");
        var ffprobePath = _dependencies.ResolveToolPath("ffprobe.exe");
        if (!File.Exists(ffmpegPath) || !File.Exists(ffprobePath))
        {
            return new LocalConversionResult(false, null, inputSize, 0, "Error_MissingFfmpeg", "Verified FFmpeg and FFprobe binaries were not found.");
        }

        progress?.Report((-1, "Status_Analyzing"));
        var probe = await ProbeAsync(inputPath, cancellationToken).ConfigureAwait(false);
        var durationSec = probe?.DurationSeconds ?? 0;

        var targetDir = !string.IsNullOrWhiteSpace(request.OutputDirectory)
            ? Path.GetFullPath(request.OutputDirectory)
            : Path.GetDirectoryName(inputPath)!;
        Directory.CreateDirectory(targetDir);

        var (outputExt, suffix) = ResolveOutputExtensionAndSuffix(request);
        var rawBase = Path.GetFileNameWithoutExtension(inputPath);
        var baseName = FilenameSanitizer.SanitizeSegment($"{rawBase}{suffix}", "converted", 140);
        var (outputPath, skipped) = FilenameSanitizer.ResolveUniqueFilePath(
            targetDir,
            baseName,
            outputExt,
            request.DuplicatePolicy);

        if (skipped)
        {
            return new LocalConversionResult(false, outputPath, inputSize, 0, "Error_DuplicateFile", "Output file already exists.");
        }

        // Prevent overwriting the exact same file in-place while FFmpeg reads it
        if (string.Equals(outputPath, inputPath, StringComparison.OrdinalIgnoreCase))
        {
            (outputPath, _) = FilenameSanitizer.ResolveUniqueFilePath(
                targetDir,
                $"{rawBase}{suffix}_out",
                outputExt,
                DuplicateFilePolicy.AutoRename);
        }

        var needsVideoEncode = request.Preset is LocalConversionPreset.CompressDiscord10Mb
            or LocalConversionPreset.CompressWhatsApp25Mb
            or LocalConversionPreset.CompressCustomTargetMb;

        var hwCaps = needsVideoEncode && request.HardwareAcceleration != HardwareAccelerationMode.CpuOnly
            ? await _hwDetector.DetectAsync(ffmpegPath, cancellationToken).ConfigureAwait(false)
            : null;

        var args = BuildFfmpegArguments(request, probe, inputPath, outputPath, hwCaps);
        var stderr = new StringBuilder();

        // Use indeterminate (-1) until real out_time_us ticks arrive (especially for unknown duration or GIF palettegen)
        var initialPercent = durationSec > 0 && request.Preset != LocalConversionPreset.ConvertToGif ? 5.0 : -1.0;
        progress?.Report((initialPercent, "Status_Converting"));

        int exitCode;
        try
        {
            exitCode = await RunFfmpegWithProgressAsync(ffmpegPath, args, durationSec, progress, stderr, cancellationToken)
                .ConfigureAwait(false);

            // Automatic CPU fallback if a hardware encoder rejected the stream
            if (exitCode != 0 && hwCaps is not null &&
                (stderr.ToString().Contains("nvenc", StringComparison.OrdinalIgnoreCase) ||
                 stderr.ToString().Contains("amf", StringComparison.OrdinalIgnoreCase) ||
                 stderr.ToString().Contains("qsv", StringComparison.OrdinalIgnoreCase)))
            {
                _logger.Warn("LocalConverter", "Hardware encoder failed during local conversion; falling back to CPU libx264.");
                stderr.Clear();
                var cpuArgs = BuildFfmpegArguments(request, probe, inputPath, outputPath, hwCaps: null);
                exitCode = await RunFfmpegWithProgressAsync(ffmpegPath, cpuArgs, durationSec, progress, stderr, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            CleanupPartialOutput(outputPath);
            throw;
        }

        if (exitCode != 0 || !File.Exists(outputPath))
        {
            CleanupPartialOutput(outputPath);
            var classified = ErrorClassifier.Classify(stderr.ToString());
            return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", classified.SanitizedTechnicalDetails);
        }

        var outputSize = new FileInfo(outputPath).Length;
        progress?.Report((100, "Converter_Done"));
        _logger.Info("LocalConverter", $"Converted {Path.GetFileName(inputPath)} ({ByteFormatter.FormatBytes(inputSize)} -> {ByteFormatter.FormatBytes(outputSize)}) using {request.Preset}");

        return new LocalConversionResult(true, outputPath, inputSize, outputSize);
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

    public static (int VideoKbps, int AudioKbps, int? MaxHeight) ComputeTargetBitrates(
        double targetSizeMb,
        double durationSeconds,
        bool hasAudio)
    {
        var safeTargetMb = Math.Clamp(targetSizeMb, 0.5, 4096.0);
        // Reserve 6% overhead for MP4 moov atom & container muxing so Discord/WhatsApp limits are strictly respected
        var effectiveBytes = safeTargetMb * 0.94 * 1024.0 * 1024.0;
        var safeDuration = Math.Max(1.0, durationSeconds);
        var totalKbps = (effectiveBytes * 8.0) / safeDuration / 1000.0;

        int audioKbps = 0;
        if (hasAudio)
        {
            audioKbps = totalKbps switch
            {
                >= 800 => 128,
                >= 400 => 96,
                >= 180 => 64,
                _ => 48
            };
        }

        var videoKbps = (int)Math.Max(80, Math.Floor(totalKbps - audioKbps));
        int? maxHeight = videoKbps switch
        {
            < 220 => 360,
            < 450 => 480,
            < 950 => 720,
            _ => null
        };

        return (videoKbps, audioKbps, maxHeight);
    }

    public static IReadOnlyList<string> BuildFfmpegArguments(
        LocalConversionRequest request,
        LocalMediaProbeResult? probe,
        string inputPath,
        string outputPath,
        HardwareEncoderCapabilities? hwCaps)
    {
        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-nostats",
            "-protocol_whitelist", "file,pipe",
            "-i", inputPath
        };

        var hasAudio = probe?.HasAudio ?? true;
        var durationSec = probe?.DurationSeconds is > 0 ? probe.DurationSeconds : 60.0;

        switch (request.Preset)
        {
            case LocalConversionPreset.CompressDiscord10Mb:
            case LocalConversionPreset.CompressWhatsApp25Mb:
            case LocalConversionPreset.CompressCustomTargetMb:
                {
                    var targetMb = request.Preset switch
                    {
                        LocalConversionPreset.CompressDiscord10Mb => 9.8,
                        LocalConversionPreset.CompressWhatsApp25Mb => 24.5,
                        _ => Math.Clamp(request.CustomTargetSizeMb, 1.0, 4096.0)
                    };

                    var (vKbps, aKbps, maxH) = ComputeTargetBitrates(targetMb, durationSec, hasAudio);
                    if (maxH.HasValue && (probe?.Height is not { } srcH || srcH > maxH.Value))
                    {
                        args.Add("-vf");
                        args.Add($"scale=-2:'min(ih,{maxH.Value})'");
                    }

                    var preset = request.ConversionPreset is "fast" or "medium" or "slow" ? request.ConversionPreset : "medium";
                    var encoderMode = ResolveHardwareMode(request.HardwareAcceleration, hwCaps);
                    switch (encoderMode)
                    {
                        case HardwareAccelerationMode.NvidiaNvenc:
                            args.AddRange(["-c:v", "h264_nvenc", "-preset", "p4", "-b:v", $"{vKbps}k", "-maxrate", $"{(int)(vKbps * 1.15)}k", "-bufsize", $"{vKbps * 2}k", "-pix_fmt", "yuv420p"]);
                            break;
                        case HardwareAccelerationMode.AmdAmf:
                            args.AddRange(["-c:v", "h264_amf", "-quality", "balanced", "-b:v", $"{vKbps}k", "-maxrate", $"{(int)(vKbps * 1.15)}k", "-pix_fmt", "yuv420p"]);
                            break;
                        case HardwareAccelerationMode.IntelQsv:
                            args.AddRange(["-c:v", "h264_qsv", "-b:v", $"{vKbps}k", "-maxrate", $"{(int)(vKbps * 1.15)}k", "-pix_fmt", "yuv420p"]);
                            break;
                        default:
                            args.AddRange(["-c:v", "libx264", "-preset", preset, "-b:v", $"{vKbps}k", "-maxrate", $"{(int)(vKbps * 1.15)}k", "-bufsize", $"{vKbps * 2}k", "-pix_fmt", "yuv420p"]);
                            break;
                    }

                    if (hasAudio && aKbps > 0)
                    {
                        args.AddRange(["-c:a", "aac", "-b:a", $"{aKbps}k"]);
                    }
                    else
                    {
                        args.Add("-an");
                    }

                    args.AddRange(["-movflags", "+faststart", outputPath]);
                    break;
                }

            case LocalConversionPreset.RemuxToMp4:
                {
                    var audioCodec = probe?.AudioCodec?.ToLowerInvariant() ?? string.Empty;
                    var mp4SafeAudio = string.IsNullOrEmpty(audioCodec) ||
                                       audioCodec.Contains("aac", StringComparison.Ordinal) ||
                                       audioCodec.Contains("mp3", StringComparison.Ordinal) ||
                                       audioCodec.Contains("mp4a", StringComparison.Ordinal) ||
                                       audioCodec.Contains("ac3", StringComparison.Ordinal);

                    args.AddRange(["-c:v", "copy"]);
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
                    var bitrateArg = request.AudioBitrate == AudioBitrate.Original ? "192k" : $"{(int)request.AudioBitrate}k";
                    switch (request.AudioFormat)
                    {
                        case AudioFormat.Mp3:
                            args.AddRange(["-c:a", "libmp3lame", "-b:a", bitrateArg]);
                            break;
                        case AudioFormat.M4a:
                        case AudioFormat.Aac:
                            args.AddRange(["-c:a", "aac", "-b:a", bitrateArg]);
                            break;
                        case AudioFormat.Wav:
                            args.AddRange(["-c:a", "pcm_s16le"]);
                            break;
                        case AudioFormat.Flac:
                            args.AddRange(["-c:a", "flac"]);
                            break;
                        case AudioFormat.Ogg:
                            args.AddRange(["-c:a", "libvorbis", "-b:a", bitrateArg]);
                            break;
                        case AudioFormat.Opus:
                            args.AddRange(["-c:a", "libopus", "-b:a", bitrateArg]);
                            break;
                    }
                    args.Add(outputPath);
                    break;
                }

            case LocalConversionPreset.RemoveAudioMute:
                {
                    args.AddRange(["-c:v", "copy", "-an", "-movflags", "+faststart", outputPath]);
                    break;
                }

            case LocalConversionPreset.ConvertToGif:
                {
                    var fps = Math.Clamp(request.AnimatedFps, 5, 30);
                    var maxW = Math.Clamp(request.AnimatedMaxWidth, 160, 1280);
                    args.AddRange([
                        "-vf", $"fps={fps},scale={maxW}:-1:flags=lanczos,split[s0][s1];[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=5",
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
                        "-vf", $"fps={fps},scale={maxW}:-1:flags=lanczos",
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

    public static (string Extension, string Suffix) ResolveOutputExtensionAndSuffix(LocalConversionRequest request) =>
        request.Preset switch
        {
            LocalConversionPreset.CompressDiscord10Mb => ("mp4", "_discord"),
            LocalConversionPreset.CompressWhatsApp25Mb => ("mp4", "_whatsapp"),
            LocalConversionPreset.CompressCustomTargetMb => ("mp4", $"_{(int)Math.Round(Math.Clamp(request.CustomTargetSizeMb, 1, 4096))}mb"),
            LocalConversionPreset.RemuxToMp4 => ("mp4", "_remux"),
            LocalConversionPreset.ExtractAudio => (request.AudioFormat.ToString().ToLowerInvariant(), "_audio"),
            LocalConversionPreset.RemoveAudioMute => ("mp4", "_muted"),
            LocalConversionPreset.ConvertToGif => ("gif", string.Empty),
            LocalConversionPreset.ConvertToWebP => ("webp", string.Empty),
            _ => ("mp4", "_converted")
        };

    private static HardwareAccelerationMode ResolveHardwareMode(
        HardwareAccelerationMode requested,
        HardwareEncoderCapabilities? caps)
    {
        if (caps is null || requested == HardwareAccelerationMode.CpuOnly)
            return HardwareAccelerationMode.CpuOnly;

        return requested switch
        {
            HardwareAccelerationMode.NvidiaNvenc => caps.HasNvidiaNvenc ? HardwareAccelerationMode.NvidiaNvenc : HardwareAccelerationMode.CpuOnly,
            HardwareAccelerationMode.AmdAmf => caps.HasAmdAmf ? HardwareAccelerationMode.AmdAmf : HardwareAccelerationMode.CpuOnly,
            HardwareAccelerationMode.IntelQsv => caps.HasIntelQsv ? HardwareAccelerationMode.IntelQsv : HardwareAccelerationMode.CpuOnly,
            HardwareAccelerationMode.Auto => caps.RecommendedMode,
            _ => HardwareAccelerationMode.CpuOnly
        };
    }
}
