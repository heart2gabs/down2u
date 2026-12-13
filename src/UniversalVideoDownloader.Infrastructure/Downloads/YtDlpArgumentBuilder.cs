using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Downloads;

public static class YtDlpArgumentBuilder
{
    public const string ProgressPrefix = "UVD_PROG|";
    public const string PostProcessPrefix = "UVD_PP|";
    public const string FinalFilePrefix = "UVD_FILE|";

    public static IReadOnlyList<string> BuildArguments(
        DownloadRequest request,
        string outputTemplateWithoutExt,
        string? ffmpegDirectory,
        HardwareEncoderCapabilities? hwCaps,
        string conversionPreset,
        bool preferRemuxOverRecode)
    {
        // Escape literal '%' in user/video path so yt-dlp does not expand %(id)s / %(title)s templates (P0-05)
        var escapedOutputBase = outputTemplateWithoutExt.Replace("%", "%%", StringComparison.Ordinal);

        var isHls = request.IsHlsStream || HlsStreamHelper.IsHlsUrl(request.Url);
        var args = new List<string>
        {
            "--newline",
            "--progress",
            "--no-color",
            "--no-warnings",
            "--no-playlist",
            "--continue",
            "--windows-filenames",
            "--retries", "5",
            "--fragment-retries", isHls ? "8" : "5",
            "--socket-timeout", "25",
            "--progress-delta", "0.25",
            "--progress-template", $"download:{ProgressPrefix}%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s|%(progress._percent_str)s",
            "--progress-template", $"postprocess:{PostProcessPrefix}%(progress.status)s|%(progress.postprocessor)s",
            "--print", $"after_move:{FinalFilePrefix}%(filepath)s",
            "-o", $"{escapedOutputBase}.%(ext)s"
        };

        if (isHls)
        {
            args.Add("--concurrent-fragments");
            args.Add("4");
        }

        AppendValidatedRequestContextArguments(args, request.RequestContext, request.RefererUrl);

        if (!string.IsNullOrWhiteSpace(ffmpegDirectory) && Directory.Exists(ffmpegDirectory))
        {
            args.Add("--ffmpeg-location");
            args.Add(ffmpegDirectory);
        }

        if (request.DuplicatePolicy == DuplicateFilePolicy.Overwrite)
        {
            args.Add("--force-overwrites");
        }
        else
        {
            args.Add("--no-overwrites");
        }

        if (request.SpeedLimitKbps > 0)
        {
            args.Add("--limit-rate");
            args.Add($"{request.SpeedLimitKbps}K");
        }

        if (request.Mode == DownloadMode.ThumbnailOnly)
        {
            var thumbFmt = request.ThumbnailFormat == ThumbnailImageFormat.Png ? "png" : "jpg";
            args.Add("--skip-download");
            args.Add("--write-thumbnail");
            args.Add("--convert-thumbnails");
            args.Add(thumbFmt);
            args.Add("--");
            args.Add(request.Url);
            return args;
        }

        if (request.Mode == DownloadMode.SubtitlesOnly)
        {
            var subConvert = request.SubtitleFormat == SubtitleExportFormat.Srt ? "srt" : "vtt";
            args.Add("--skip-download");
            args.Add("--write-subs");
            args.Add("--write-auto-subs");
            args.Add("--sub-langs");
            args.Add(string.IsNullOrWhiteSpace(request.SubtitleLanguages) ? "pt,en,es" : request.SubtitleLanguages.Trim());
            args.Add("--convert-subs");
            args.Add(subConvert);
            args.Add("--");
            args.Add(request.Url);
            return args;
        }

        var selector = !string.IsNullOrWhiteSpace(request.FormatSelectorOverride)
            ? request.FormatSelectorOverride
            : FormatSelectionEngine.Evaluate(
                request.Mode,
                request.VideoQuality,
                request.VideoContainer,
                request.AudioFormat,
                request.AudioBitrate,
                request.CodecPreference,
                request.PreferWatermarkFree,
                preferRemuxOverRecode,
                availableFormats: null,
                preferredAudioLanguage: request.AudioLanguage,
                preserveOriginalAudioQuality: request.PreserveOriginalAudioQuality,
                audioSampleRate: request.AudioSampleRate,
                audioChannels: request.AudioChannels,
                audioVbrQuality: request.AudioVbrQuality).FormatSelector;

        args.Add("-f");
        args.Add(selector);

        if (request.Mode == DownloadMode.AudioOnly)
        {
            var hasCustomAudioParams = request.AudioSampleRate is 44100 or 48000 ||
                                       request.AudioChannels is 1 or 2 ||
                                       request.AudioVbrQuality.HasValue;

            if (request.PreserveOriginalAudioQuality && !hasCustomAudioParams)
            {
                // Preserve original audio stream without re-encoding (stream copy / remux only if needed)
                args.Add("--extract-audio");
                args.Add("--audio-format");
                args.Add("best");
            }
            else if (request.AudioFormat is AudioFormat.Aiff or AudioFormat.Wma)
            {
                // yt-dlp does not support aiff/wma directly in --audio-format; extract best audio losslessly
                // and let DownloadManager transcode via FFmpeg with exact sample rate/channels/bitrate/tags.
                args.Add("--extract-audio");
                args.Add("--audio-format");
                args.Add("best");
            }
            else
            {
                var audioExt = request.AudioFormat switch
                {
                    AudioFormat.Ogg => "vorbis",
                    _ => request.AudioFormat.ToString().ToLowerInvariant()
                };

                args.Add("--extract-audio");
                args.Add("--audio-format");
                args.Add(audioExt);
                args.Add("--audio-quality");
                if (request.AudioVbrQuality.HasValue && FormatSelectionEngine.SupportsAudioVbr(request.AudioFormat))
                {
                    args.Add(Math.Clamp(request.AudioVbrQuality.Value, 0, 9).ToString());
                }
                else
                {
                    args.Add(request.AudioBitrate == AudioBitrate.Original ? "0" : $"{(int)request.AudioBitrate}K");
                }

                var ppAudioTokens = new List<string>();
                var effectiveSampleRate = FormatSelectionEngine.NormalizeAudioSampleRateForFormat(request.AudioFormat, request.AudioSampleRate);
                if (effectiveSampleRate > 0)
                {
                    ppAudioTokens.Add("-ar");
                    ppAudioTokens.Add(effectiveSampleRate.ToString());
                }
                if (request.AudioChannels is 1 or 2)
                {
                    ppAudioTokens.Add("-ac");
                    ppAudioTokens.Add(request.AudioChannels.ToString());
                }
                if (request.AudioVbrQuality.HasValue && request.AudioFormat == AudioFormat.Mp3)
                {
                    ppAudioTokens.Add("-q:a");
                    ppAudioTokens.Add(Math.Clamp(request.AudioVbrQuality.Value, 0, 9).ToString());
                }
                else if (request.AudioVbrQuality.HasValue && request.AudioFormat == AudioFormat.Ogg)
                {
                    var vorbisQ = Math.Clamp(10 - request.AudioVbrQuality.Value, 1, 10);
                    ppAudioTokens.Add("-q:a");
                    ppAudioTokens.Add(vorbisQ.ToString());
                }

                if (ppAudioTokens.Count > 0)
                {
                    args.Add("--postprocessor-args");
                    args.Add($"ExtractAudio:{string.Join(' ', ppAudioTokens)}");
                }

                if (request.EmbedAudioCoverArt && SupportsEmbeddedCoverArt(request.AudioFormat))
                {
                    args.Add("--embed-thumbnail");
                    args.Add("--convert-thumbnails");
                    args.Add("jpg");
                }
            }
        }
        else if (request.Mode == DownloadMode.QuickMp4)
        {
            if (request.RequiresConversion)
            {
                // Merge into intermediate .mkv so yt-dlp's FFmpegVideoConvertorPP does NOT skip
                // recoding when source/merged container is already .mp4 (P1-02).
                args.Add("--merge-output-format");
                args.Add("mkv");
                args.Add("--recode-video");
                args.Add("mp4");
                var videoEncoderArgs = BuildFfmpegVideoEncoderArgs(
                    VideoCodecPreference.H264,
                    request.HardwareAcceleration,
                    hwCaps,
                    conversionPreset,
                    VideoContainer.Mp4);
                args.Add("--postprocessor-args");
                args.Add($"VideoConvertor:-vf scale=trunc(iw/2)*2:trunc(ih/2)*2 {videoEncoderArgs} -c:a aac -b:a 192k -movflags +faststart");
            }
            else
            {
                args.Add("--merge-output-format");
                args.Add("mp4");
                args.Add("--remux-video");
                args.Add("mp4");
                args.Add("--postprocessor-args");
                args.Add("Merger:-movflags +faststart");
            }
        }
        else if (request.Mode == DownloadMode.Video)
        {
            var targetExt = request.VideoContainer.ToString().ToLowerInvariant();

            if (request.RequiresConversion)
            {
                // Merge into intermediate .mkv so yt-dlp's FFmpegVideoConvertorPP does not no-op on MP4/WebM/MOV/AVI targets (P1-02).
                // For MKV targets, keep mkv for safe lossless merging of arbitrary codecs; EnsureRequestedCodecsAsync verifies & recodes if skipped.
                args.Add("--merge-output-format");
                args.Add("mkv");

                args.Add("--recode-video");
                args.Add(targetExt);

                var codecForEncode = request.CodecPreference != VideoCodecPreference.Auto
                    ? request.CodecPreference
                    : request.VideoContainer == VideoContainer.WebM ? VideoCodecPreference.Vp9 : VideoCodecPreference.H264;

                var videoEncoderArgs = BuildFfmpegVideoEncoderArgs(
                    codecForEncode,
                    request.HardwareAcceleration,
                    hwCaps,
                    conversionPreset,
                    request.VideoContainer);

                var audioEncoder = request.VideoContainer == VideoContainer.WebM ? "-c:a libopus -b:a 160k" : "-c:a aac -b:a 192k";
                var extra = request.VideoContainer is VideoContainer.Mp4 or VideoContainer.Mov ? " -movflags +faststart" : string.Empty;
                var evenFilter = codecForEncode is VideoCodecPreference.H264 or VideoCodecPreference.H265
                    ? "-vf scale=trunc(iw/2)*2:trunc(ih/2)*2 "
                    : string.Empty;
                args.Add("--postprocessor-args");
                args.Add($"VideoConvertor:{evenFilter}{videoEncoderArgs} {audioEncoder}{extra}");
            }
            else
            {
                args.Add("--merge-output-format");
                args.Add(targetExt);
                if (preferRemuxOverRecode)
                {
                    args.Add("--remux-video");
                    args.Add(targetExt);
                }
            }
        }

        if (request.DownloadSubtitles)
        {
            args.Add("--write-subs");
            args.Add("--write-auto-subs");
            args.Add("--sub-langs");
            args.Add(string.IsNullOrWhiteSpace(request.SubtitleLanguages) ? "pt,en,es" : request.SubtitleLanguages.Trim());

            if (request.EmbedSubtitles &&
                request.Mode != DownloadMode.AudioOnly &&
                (request.Mode == DownloadMode.QuickMp4 ||
                 request.VideoContainer is VideoContainer.Mp4 or VideoContainer.Mkv or VideoContainer.WebM))
            {
                args.Add("--embed-subs");
            }
        }
        else if (request.Mode == DownloadMode.AudioOnly &&
                 request.SaveLyrics &&
                 string.IsNullOrWhiteSpace(request.LyricsText))
        {
            // Request only author-provided public lyrics/subtitles (never scraping third-party sites)
            args.Add("--write-subs");
            args.Add("--sub-langs");
            args.Add(string.IsNullOrWhiteSpace(request.SubtitleLanguages) ? "all" : request.SubtitleLanguages.Trim());
        }

        if (request.DownloadThumbnail)
        {
            args.Add("--write-thumbnail");
        }

        if (request.PreserveMetadata)
        {
            args.Add("--embed-metadata");
        }

        if (request.HasClipRange &&
            request.Mode is DownloadMode.QuickMp4 or DownloadMode.Video or DownloadMode.AudioOnly)
        {
            var startSec = Math.Max(0, request.ClipStartSeconds ?? 0);
            var endSec = request.ClipEndSeconds;
            if (!endSec.HasValue || endSec.Value > startSec)
            {
                var startToken = ByteFormatter.FormatYtDlpSectionTime(startSec);
                var endToken = endSec.HasValue ? ByteFormatter.FormatYtDlpSectionTime(endSec.Value) : "inf";
                args.Add("--download-sections");
                args.Add($"*{startToken}-{endToken}");
                args.Add("--force-keyframes-at-cuts");
            }
        }

        // Security barrier: stop option parsing before passing user URL
        args.Add("--");
        args.Add(request.Url);

        return args;
    }

    public static void AppendValidatedRequestContextArguments(
        List<string> args,
        MediaRequestContext? context,
        string? legacyRefererUrl = null)
    {
        var effectiveReferer = !string.IsNullOrWhiteSpace(context?.Referer) ? context.Referer : legacyRefererUrl;
        var check = MediaRequestContextValidator.Validate(
            effectiveReferer,
            context?.Origin,
            context?.UserAgent,
            context?.Cookie,
            context?.PageTitle);

        if (!check.IsValid || check.SanitizedContext is null)
            return;

        var ctx = check.SanitizedContext;
        if (!string.IsNullOrWhiteSpace(ctx.Referer))
        {
            args.Add("--referer");
            args.Add(ctx.Referer);
        }

        if (!string.IsNullOrWhiteSpace(ctx.UserAgent))
        {
            args.Add("--user-agent");
            args.Add(ctx.UserAgent);
        }

        if (!string.IsNullOrWhiteSpace(ctx.Origin))
        {
            args.Add("--add-header");
            args.Add($"Origin:{ctx.Origin}");
        }

        if (!string.IsNullOrWhiteSpace(ctx.Cookie))
        {
            args.Add("--add-header");
            args.Add($"Cookie:{ctx.Cookie}");
        }
    }

    public static bool SupportsEmbeddedCoverArt(AudioFormat format) =>
        format is AudioFormat.Mp3 or AudioFormat.M4a or AudioFormat.Aac or AudioFormat.Flac or AudioFormat.Opus or AudioFormat.Alac;

    public static string BuildFfmpegVideoEncoderArgs(
        VideoCodecPreference codec,
        HardwareAccelerationMode requestedMode,
        HardwareEncoderCapabilities? hwCaps,
        string preset,
        VideoContainer targetContainer = VideoContainer.Mp4)
    {
        var effectiveMode = ResolveHardwareMode(requestedMode, hwCaps, forHevc: codec == VideoCodecPreference.H265);
        var normalizedPreset = preset is "fast" or "medium" or "slow" ? preset : "medium";

        if (codec == VideoCodecPreference.H264)
        {
            return effectiveMode switch
            {
                HardwareAccelerationMode.NvidiaNvenc => "-c:v h264_nvenc -preset p4 -cq 20 -pix_fmt yuv420p",
                HardwareAccelerationMode.AmdAmf => "-c:v h264_amf -quality balanced -pix_fmt yuv420p",
                HardwareAccelerationMode.IntelQsv => "-c:v h264_qsv -global_quality 21 -pix_fmt yuv420p",
                _ => $"-c:v libx264 -preset {normalizedPreset} -crf 20 -pix_fmt yuv420p"
            };
        }

        if (codec == VideoCodecPreference.H265)
        {
            // -tag:v hvc1 is only valid for MP4/MOV containers (P2-05)
            var hvc1Tag = targetContainer is VideoContainer.Mp4 or VideoContainer.Mov ? " -tag:v hvc1" : string.Empty;
            return effectiveMode switch
            {
                HardwareAccelerationMode.NvidiaNvenc => $"-c:v hevc_nvenc -preset p4 -cq 23 -pix_fmt yuv420p{hvc1Tag}",
                HardwareAccelerationMode.AmdAmf => $"-c:v hevc_amf -quality balanced -pix_fmt yuv420p{hvc1Tag}",
                HardwareAccelerationMode.IntelQsv => $"-c:v hevc_qsv -global_quality 23 -pix_fmt yuv420p{hvc1Tag}",
                _ => $"-c:v libx265 -preset {normalizedPreset} -crf 23 -pix_fmt yuv420p{hvc1Tag}"
            };
        }

        if (codec == VideoCodecPreference.Vp9)
        {
            return "-c:v libvpx-vp9 -crf 30 -b:v 0 -row-mt 1";
        }

        if (codec == VideoCodecPreference.Av1)
        {
            return "-c:v libsvtav1 -crf 30 -preset 6";
        }

        return $"-c:v libx264 -preset {normalizedPreset} -crf 20 -pix_fmt yuv420p";
    }

    private static HardwareAccelerationMode ResolveHardwareMode(
        HardwareAccelerationMode requested,
        HardwareEncoderCapabilities? caps,
        bool forHevc)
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
}
