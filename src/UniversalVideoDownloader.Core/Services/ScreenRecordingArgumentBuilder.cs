using System.Globalization;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Deterministic FFmpeg argument builder and capability validator for native screen recording
/// (MP4 H.264/H.265 with NVENC/AMF/QSV + CPU fallback, WebM VP9, and palette-optimized GIF).
/// </summary>
public static class ScreenRecordingArgumentBuilder
{
    public const long DefaultMinFreeDiskBytes = 250L * 1024 * 1024; // 250 MB safety floor

    public static int NormalizeFps(int requestedFps, bool allow120Fps)
    {
        if (requestedFps >= 120 && allow120Fps)
            return 120;
        if (requestedFps >= 60)
            return 60;
        if (requestedFps >= 30)
            return 30;
        return 15;
    }

    /// <summary>
    /// 120 FPS is strictly gated on BOTH a >= 120 Hz monitor refresh rate AND a verified hardware encoder.
    /// </summary>
    public static bool CanEnable120Fps(
        MonitorInfo? monitor,
        HardwareEncoderCapabilities? hwCaps,
        RecordingOutputFormat format)
    {
        if (format != RecordingOutputFormat.Mp4)
            return false;
        if (monitor is null || monitor.RefreshRateHz < 120)
            return false;
        if (hwCaps is null)
            return false;

        return hwCaps.HasNvidiaNvenc || hwCaps.HasAmdAmf || hwCaps.HasIntelQsv;
    }

    public static bool ShouldStopForLowDiskSpace(long availableBytes, long minFreeDiskBytes = DefaultMinFreeDiskBytes)
    {
        var floor = Math.Max(50L * 1024 * 1024, minFreeDiskBytes);
        return availableBytes > 0 && availableBytes <= floor;
    }

    public static (string Encoder, bool IsHardware) ResolveVideoEncoder(
        RecordingOutputFormat format,
        VideoCodecPreference codecPreference,
        HardwareAccelerationMode hwPreference,
        HardwareEncoderCapabilities? capabilities,
        bool forceCpuFallback = false)
    {
        if (format == RecordingOutputFormat.WebM)
            return ("libvpx-vp9", false);

        if (format == RecordingOutputFormat.Gif)
            return ("libx264", false); // Intermediate crisp capture before 2-pass palettegen/paletteuse

        var wantHevc = codecPreference == VideoCodecPreference.H265;

        if (!forceCpuFallback && hwPreference != HardwareAccelerationMode.CpuOnly && capabilities is not null)
        {
            var effectiveMode = hwPreference == HardwareAccelerationMode.Auto
                ? capabilities.RecommendedMode
                : hwPreference;

            if (effectiveMode == HardwareAccelerationMode.NvidiaNvenc)
            {
                if (wantHevc && capabilities.HasHevcNvidiaNvenc) return ("hevc_nvenc", true);
                if (!wantHevc && capabilities.HasNvidiaNvenc) return ("h264_nvenc", true);
            }
            else if (effectiveMode == HardwareAccelerationMode.AmdAmf)
            {
                if (wantHevc && capabilities.HasHevcAmdAmf) return ("hevc_amf", true);
                if (!wantHevc && capabilities.HasAmdAmf) return ("h264_amf", true);
            }
            else if (effectiveMode == HardwareAccelerationMode.IntelQsv)
            {
                if (wantHevc && capabilities.HasHevcIntelQsv) return ("hevc_qsv", true);
                if (!wantHevc && capabilities.HasIntelQsv) return ("h264_qsv", true);
            }
        }

        return (wantHevc ? "libx265" : "libx264", false);
    }

    /// <summary>
    /// Builds hardened FFmpeg arguments to encode raw BGRA frames piped via stdin (<c>pipe:0</c>).
    /// </summary>
    public static List<string> BuildVideoPipeArguments(
        int width,
        int height,
        int fps,
        RecordingOutputFormat format,
        RecordingQualityPreset quality,
        VideoCodecPreference codecPreference,
        HardwareAccelerationMode hwPreference,
        HardwareEncoderCapabilities? capabilities,
        string outputPath,
        int maxWidth = 0,
        bool forceCpuFallback = false)
    {
        var evenW = Math.Max(2, width & ~1);
        var evenH = Math.Max(2, height & ~1);
        var safeFps = Math.Clamp(fps, 5, 120);

        var (encoder, isHardware) = ResolveVideoEncoder(
            format,
            codecPreference,
            hwPreference,
            capabilities,
            forceCpuFallback);

        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "warning",
            "-y",
            "-protocol_whitelist", "file,pipe",
            "-f", "rawvideo",
            "-pix_fmt", "bgra",
            "-video_size", $"{evenW}x{evenH}",
            "-framerate", safeFps.ToString(CultureInfo.InvariantCulture),
            "-i", "pipe:0",
            "-an"
        };

        // Optional clean downscaling filter (always keeping even dimensions)
        var filters = new List<string>();
        if (maxWidth >= 160 && evenW > maxWidth)
        {
            var targetW = maxWidth & ~1;
            filters.Add($"scale={targetW}:-2:flags=lanczos");
        }

        if (format == RecordingOutputFormat.Gif)
        {
            // Capture intermediate lossless-ish MP4/MKV cleanly before 2-pass palettegen
            if (filters.Count > 0)
            {
                args.Add("-vf");
                args.Add(string.Join(",", filters));
            }
            args.AddRange([
                "-c:v", "libx264",
                "-preset", "ultrafast",
                "-crf", "16",
                "-pix_fmt", "yuv420p",
                outputPath
            ]);
            return args;
        }

        if (format == RecordingOutputFormat.WebM)
        {
            if (filters.Count > 0)
            {
                args.Add("-vf");
                args.Add(string.Join(",", filters));
            }
            var crf = quality switch
            {
                RecordingQualityPreset.High => "24",
                RecordingQualityPreset.Compact => "35",
                _ => "30"
            };
            args.AddRange([
                "-c:v", "libvpx-vp9",
                "-b:v", "0",
                "-crf", crf,
                "-deadline", "realtime",
                "-cpu-used", "6",
                "-row-mt", "1",
                "-pix_fmt", "yuv420p",
                outputPath
            ]);
            return args;
        }

        // MP4 (H.264 / H.265)
        if (filters.Count > 0)
        {
            args.Add("-vf");
            args.Add(string.Join(",", filters));
        }

        args.AddRange(["-c:v", encoder]);

        if (isHardware)
        {
            if (encoder.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase))
            {
                var cq = quality switch
                {
                    RecordingQualityPreset.High => "19",
                    RecordingQualityPreset.Compact => "28",
                    _ => "23"
                };
                args.AddRange(["-preset", "p4", "-rc", "vbr", "-cq", cq, "-b:v", "0"]);
            }
            else if (encoder.EndsWith("_amf", StringComparison.OrdinalIgnoreCase))
            {
                var qp = quality switch
                {
                    RecordingQualityPreset.High => "20",
                    RecordingQualityPreset.Compact => "28",
                    _ => "24"
                };
                args.AddRange(["-quality", "balanced", "-rc", "cqp", "-qp_i", qp, "-qp_p", qp]);
            }
            else if (encoder.EndsWith("_qsv", StringComparison.OrdinalIgnoreCase))
            {
                var q = quality switch
                {
                    RecordingQualityPreset.High => "20",
                    RecordingQualityPreset.Compact => "28",
                    _ => "24"
                };
                args.AddRange(["-preset", "medium", "-global_quality", q]);
            }
        }
        else
        {
            var crf = quality switch
            {
                RecordingQualityPreset.High => "18",
                RecordingQualityPreset.Compact => "27",
                _ => "22"
            };
            args.AddRange(["-preset", "veryfast", "-crf", crf]);
        }

        if (encoder.Contains("hevc", StringComparison.OrdinalIgnoreCase) ||
            encoder.Contains("265", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["-tag:v", "hvc1"]);
        }

        args.AddRange([
            "-pix_fmt", "yuv420p",
            "-movflags", "+faststart",
            outputPath
        ]);

        return args;
    }

    /// <summary>
    /// Builds arguments to mux a recorded video track with a synchronized 48 kHz stereo PCM audio track
    /// losslessly (<c>-c:v copy</c>) without re-encoding video.
    /// </summary>
    public static List<string> BuildAudioMuxArguments(
        string videoPath,
        string pcmAudioPath,
        RecordingOutputFormat format,
        string finalOutputPath,
        int sampleRate = 48000,
        int channels = 2)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "warning",
            "-y",
            "-protocol_whitelist", "file,pipe",
            "-i", videoPath,
            "-f", "s16le",
            "-ar", sampleRate.ToString(CultureInfo.InvariantCulture),
            "-ac", channels.ToString(CultureInfo.InvariantCulture),
            "-i", pcmAudioPath,
            "-map", "0:v:0",
            "-map", "1:a:0",
            "-c:v", "copy",
            "-shortest"
        };

        if (format == RecordingOutputFormat.WebM)
        {
            args.AddRange(["-c:a", "libopus", "-b:a", "128k", finalOutputPath]);
        }
        else
        {
            args.AddRange(["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", finalOutputPath]);
        }

        return args;
    }

    /// <summary>
    /// Builds arguments to convert an intermediate recording clip into a palette-optimized animated GIF
    /// using <c>palettegen</c> and <c>paletteuse</c>.
    /// </summary>
    public static List<string> BuildGifPaletteConvertArguments(
        string intermediateVideoPath,
        string outputGifPath,
        int fps,
        RecordingQualityPreset quality,
        int maxWidth = 0)
    {
        var gifFps = Math.Clamp(fps, 5, 30);
        var effectiveMaxWidth = maxWidth > 0 ? maxWidth : quality switch
        {
            RecordingQualityPreset.High => 1280,
            RecordingQualityPreset.Compact => 640,
            _ => 960
        };
        var maxColors = quality switch
        {
            RecordingQualityPreset.High => 256,
            RecordingQualityPreset.Compact => 128,
            _ => 224
        };

        var scaleFilter = $"fps={gifFps},scale='min({effectiveMaxWidth},iw)':-2:flags=lanczos";
        var filterComplex = $"[0:v]{scaleFilter},split[s0][s1];[s0]palettegen=max_colors={maxColors}:stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3";

        return
        [
            "-hide_banner",
            "-loglevel", "warning",
            "-y",
            "-protocol_whitelist", "file,pipe",
            "-i", intermediateVideoPath,
            "-filter_complex", filterComplex,
            "-loop", "0",
            outputGifPath
        ];
    }

    /// <summary>
    /// Builds FFmpeg arguments for fast post-recording start/end trimming.
    /// Uses accurate re-encode when exact frame boundaries are requested or stream copy for instant lossless trim.
    /// </summary>
    public static List<string> BuildQuickTrimArguments(
        string inputVideoPath,
        string outputVideoPath,
        double startSeconds,
        double endSeconds,
        bool losslessCopy = false)
    {
        var start = Math.Max(0.0, startSeconds);
        var duration = Math.Max(0.1, endSeconds - start);
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "warning",
            "-y",
            "-protocol_whitelist", "file,pipe",
            "-ss", start.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", inputVideoPath,
            "-t", duration.ToString("0.###", CultureInfo.InvariantCulture)
        };

        if (losslessCopy)
        {
            args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero", outputVideoPath]);
        }
        else if (outputVideoPath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["-c:v", "libvpx-vp9", "-crf", "28", "-b:v", "0", "-c:a", "libopus", outputVideoPath]);
        }
        else
        {
            args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", outputVideoPath]);
        }

        return args;
    }

    /// <summary>
    /// Extracts a crisp PNG thumbnail frame from a recorded video/GIF for floating previews.
    /// </summary>
    public static List<string> BuildThumbnailFrameArguments(string inputVideoPath, string outputPngPath) =>
    [
        "-hide_banner",
        "-loglevel", "error",
        "-y",
        "-protocol_whitelist", "file,pipe",
        "-i", inputVideoPath,
        "-frames:v", "1",
        "-vf", "scale='min(480,iw)':-2:flags=lanczos",
        outputPngPath
    ];
}
