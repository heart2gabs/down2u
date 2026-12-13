using System.Globalization;
using System.Text;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

public static class FormatSelectionEngine
{
    public static ConversionAssessment Evaluate(
        DownloadMode mode,
        VideoQualityPreset quality,
        VideoContainer videoContainer,
        AudioFormat audioFormat,
        AudioBitrate audioBitrate,
        VideoCodecPreference codecPreference,
        bool preferWatermarkFree,
        bool preferRemuxOverRecode,
        IReadOnlyList<MediaFormatOption>? availableFormats,
        string? preferredAudioLanguage = null,
        bool preserveOriginalAudioQuality = false,
        int audioSampleRate = 0,
        int audioChannels = 0,
        int? audioVbrQuality = null)
    {
        var formats = availableFormats ?? [];

        if (mode == DownloadMode.ImageOrCarousel)
        {
            return new ConversionAssessment(
                RequiresReencode: false,
                RequiresRemux: false,
                ReasonCode: "DirectMediaOriginal",
                OutputExtension: "jpg",
                FormatSelector: "best",
                EffectiveQualityLabel: "Original",
                EffectiveCodecLabel: "Original",
                EstimatedBytes: formats.FirstOrDefault()?.FileSizeBytes);
        }

        if (mode == DownloadMode.ThumbnailOnly)
        {
            return new ConversionAssessment(
                RequiresReencode: false,
                RequiresRemux: false,
                ReasonCode: "ThumbnailOnly",
                OutputExtension: "jpg",
                FormatSelector: "best",
                EffectiveQualityLabel: "Thumbnail",
                EffectiveCodecLabel: "IMG",
                EstimatedBytes: null);
        }

        if (mode == DownloadMode.SubtitlesOnly)
        {
            return new ConversionAssessment(
                RequiresReencode: false,
                RequiresRemux: false,
                ReasonCode: "SubtitlesOnly",
                OutputExtension: "srt",
                FormatSelector: "best",
                EffectiveQualityLabel: "Subtitles",
                EffectiveCodecLabel: "SUB",
                EstimatedBytes: null);
        }

        if (mode == DownloadMode.AudioOnly)
        {
            return EvaluateAudio(
                audioFormat,
                audioBitrate,
                formats,
                preferredAudioLanguage,
                preserveOriginalAudioQuality,
                audioSampleRate,
                audioChannels,
                audioVbrQuality);
        }

        if (mode == DownloadMode.QuickMp4)
        {
            return EvaluateQuickMp4(quality, preferWatermarkFree, formats, preferredAudioLanguage);
        }

        return EvaluateCustomVideo(quality, videoContainer, codecPreference, preferWatermarkFree, preferRemuxOverRecode, formats, preferredAudioLanguage);
    }

    public static List<AudioTrackOption> ExtractAudioTracks(IReadOnlyList<MediaFormatOption> formats)
    {
        if (formats is null || formats.Count == 0)
            return [];

        var byCode = new Dictionary<string, (string Code, bool IsOriginal, string? FormatNote)>(StringComparer.OrdinalIgnoreCase);

        foreach (var fmt in formats)
        {
            if (!fmt.HasAudio)
                continue;

            var code = SanitizeLanguageCode(fmt.AudioLanguage);
            if (string.IsNullOrEmpty(code) ||
                code.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                code.Equals("und", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (byCode.TryGetValue(code, out var existing))
            {
                if (fmt.IsOriginalAudio && !existing.IsOriginal)
                {
                    byCode[code] = (code, true, fmt.FormatNote);
                }
            }
            else
            {
                byCode[code] = (code, fmt.IsOriginalAudio, fmt.FormatNote);
            }
        }

        if (byCode.Count == 0)
            return [];

        return byCode.Values
            .OrderByDescending(v => v.IsOriginal)
            .ThenBy(v => GetLanguageDisplayName(v.Code), StringComparer.OrdinalIgnoreCase)
            .Select(v => new AudioTrackOption(
                v.Code,
                GetLanguageDisplayName(v.Code),
                v.IsOriginal))
            .ToList();
    }

    public static string SanitizeLanguageCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var trimmed = raw.Trim();
        var sb = new StringBuilder(Math.Min(trimmed.Length, 16));
        foreach (var ch in trimmed)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            {
                sb.Append(ch);
                if (sb.Length == 16)
                    break;
            }
            else
            {
                break;
            }
        }

        return sb.ToString().TrimEnd('-', '_');
    }

    public static string GetLanguageDisplayName(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return "Auto";

        var normalized = code.Replace('_', '-').Trim();
        try
        {
            var culture = CultureInfo.GetCultureInfo(normalized);
            if (!string.IsNullOrWhiteSpace(culture.NativeName) &&
                !culture.NativeName.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase))
            {
                var native = culture.NativeName;
                return char.ToUpper(native[0], culture) + native[1..];
            }
        }
        catch
        {
            // Fallback to primary subtag or code
        }

        var dashIdx = normalized.IndexOf('-');
        if (dashIdx > 0)
        {
            try
            {
                var baseCulture = CultureInfo.GetCultureInfo(normalized[..dashIdx]);
                if (!string.IsNullOrWhiteSpace(baseCulture.NativeName) &&
                    !baseCulture.NativeName.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase))
                {
                    var native = baseCulture.NativeName;
                    return $"{char.ToUpper(native[0], baseCulture) + native[1..]} ({normalized})";
                }
            }
            catch
            {
                // Ignore
            }
        }

        return normalized.ToUpperInvariant();
    }

    private static string ResolveAudioLanguageFilter(string? preferredAudioLanguage, IReadOnlyList<MediaFormatOption> formats)
    {
        var pref = SanitizeLanguageCode(preferredAudioLanguage);
        if (string.IsNullOrEmpty(pref) || pref.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        if (pref.Equals("original", StringComparison.OrdinalIgnoreCase))
        {
            // Only apply language/original filter when formats actually have multiple languages or when formats weren't pre-analyzed
            var tracks = ExtractAudioTracks(formats);
            if (formats.Count > 0)
            {
                if (tracks.Count <= 1)
                    return string.Empty;

                var originalTrack = tracks.FirstOrDefault(t => t.IsOriginal);
                if (originalTrack is not null)
                    return $"[language^={originalTrack.LanguageCode}]";

                if (formats.Any(f => f.HasAudio && f.IsOriginalAudio))
                    return "[format_note*=original]";

                return string.Empty;
            }

            return "[format_note*=original]";
        }

        if (formats.Count > 0)
        {
            var tracks = ExtractAudioTracks(formats);
            if (tracks.Count > 0)
            {
                var exact = tracks.FirstOrDefault(t => t.LanguageCode.Equals(pref, StringComparison.OrdinalIgnoreCase));
                if (exact is not null)
                    return $"[language^={exact.LanguageCode}]";

                var basePref = pref.Split(['-', '_'])[0];
                var byPrefix = tracks.FirstOrDefault(t =>
                    t.LanguageCode.StartsWith(basePref, StringComparison.OrdinalIgnoreCase));
                if (byPrefix is not null)
                    return $"[language^={byPrefix.LanguageCode}]";

                // Requested language not present in analyzed tracks -> safe fallback with no broken filter
                return string.Empty;
            }
        }

        return $"[language^={pref}]";
    }

    public static bool IsLosslessAudioFormat(AudioFormat format) =>
        format is AudioFormat.Wav or AudioFormat.Flac or AudioFormat.Aiff or AudioFormat.Alac;

    public static bool SupportsAudioVbr(AudioFormat format) =>
        format is AudioFormat.Mp3 or AudioFormat.Ogg or AudioFormat.M4a or AudioFormat.Aac or AudioFormat.Opus;

    /// <summary>
    /// Shared encoder-supported sample rate matrix (0 = keep original).
    /// libopus strictly accepts 8/12/16/24/48 kHz and rejects 44.1 kHz (BUG-015).
    /// </summary>
    public static IReadOnlyList<int> GetSupportedAudioSampleRates(AudioFormat format) =>
        format == AudioFormat.Opus
            ? [0, 48000]
            : [0, 44100, 48000];

    /// <summary>
    /// Normalizes a requested sample rate against the target encoder's supported rates.
    /// Prevents impossible combinations (e.g. Opus + 44.1 kHz from legacy profiles or direct requests) (BUG-015).
    /// </summary>
    public static int NormalizeAudioSampleRateForFormat(AudioFormat format, int requestedSampleRate)
    {
        if (requestedSampleRate <= 0)
            return 0;

        if (format == AudioFormat.Opus)
        {
            return requestedSampleRate is 8000 or 12000 or 16000 or 24000 or 48000
                ? requestedSampleRate
                : 48000;
        }

        return requestedSampleRate is 44100 or 48000 ? requestedSampleRate : 0;
    }

    public static string GetExtensionForAudioFormat(AudioFormat format) => format switch
    {
        AudioFormat.Aac => "m4a",
        AudioFormat.Alac => "m4a",
        _ => format.ToString().ToLowerInvariant()
    };

    public static bool IsLossyAudioCodec(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec))
            return false;

        var c = codec.Trim().ToLowerInvariant();
        if (c is "flac" or "alac" or "wav" or "aiff" || c.StartsWith("pcm_", StringComparison.Ordinal))
            return false;

        return c.Contains("mp3", StringComparison.Ordinal) ||
               c.Contains("aac", StringComparison.Ordinal) ||
               c.Contains("mp4a", StringComparison.Ordinal) ||
               c.Contains("opus", StringComparison.Ordinal) ||
               c.Contains("vorbis", StringComparison.Ordinal) ||
               c.Contains("ogg", StringComparison.Ordinal) ||
               c.Contains("wma", StringComparison.Ordinal) ||
               c.Contains("ac3", StringComparison.Ordinal) ||
               c.Contains("eac3", StringComparison.Ordinal) ||
               c.Contains("mp2", StringComparison.Ordinal);
    }

    public static string NormalizeAudioCodecDisplay(string? codec, string? fallbackExt = null)
    {
        if (!string.IsNullOrWhiteSpace(codec) && !codec.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            var c = codec.Trim().ToLowerInvariant();
            if (c.StartsWith("mp4a", StringComparison.Ordinal) || c.Contains("aac", StringComparison.Ordinal)) return "AAC";
            if (c.Contains("opus", StringComparison.Ordinal)) return "OPUS";
            if (c.Contains("mp3", StringComparison.Ordinal)) return "MP3";
            if (c.Contains("vorbis", StringComparison.Ordinal)) return "VORBIS";
            if (c.Contains("flac", StringComparison.Ordinal)) return "FLAC";
            if (c.Contains("alac", StringComparison.Ordinal)) return "ALAC";
            if (c.Contains("wma", StringComparison.Ordinal)) return "WMA";
            if (c.StartsWith("pcm_", StringComparison.Ordinal)) return "PCM";
            return codec.ToUpperInvariant();
        }

        return !string.IsNullOrWhiteSpace(fallbackExt)
            ? fallbackExt.TrimStart('.').ToUpperInvariant()
            : "ORIGINAL";
    }

    private static string ResolveOriginalAudioExtension(string sourceExt, string sourceCodec)
    {
        if (sourceCodec.Contains("opus", StringComparison.Ordinal)) return "opus";
        if (sourceCodec.Contains("mp4a", StringComparison.Ordinal) || sourceCodec.Contains("aac", StringComparison.Ordinal)) return "m4a";
        if (sourceCodec.Contains("mp3", StringComparison.Ordinal)) return "mp3";
        if (sourceCodec.Contains("flac", StringComparison.Ordinal)) return "flac";
        if (sourceCodec.Contains("vorbis", StringComparison.Ordinal)) return "ogg";
        if (sourceCodec.Contains("alac", StringComparison.Ordinal)) return "m4a";
        if (sourceCodec.Contains("wma", StringComparison.Ordinal)) return "wma";
        if (sourceExt is "mp3" or "m4a" or "opus" or "ogg" or "flac" or "wav" or "aiff" or "wma" or "aac")
            return sourceExt;
        return "m4a";
    }

    private static ConversionAssessment EvaluateAudio(
        AudioFormat targetFormat,
        AudioBitrate bitrate,
        IReadOnlyList<MediaFormatOption> formats,
        string? preferredAudioLanguage = null,
        bool preserveOriginalAudioQuality = false,
        int audioSampleRate = 0,
        int audioChannels = 0,
        int? audioVbrQuality = null)
    {
        var langFilter = ResolveAudioLanguageFilter(preferredAudioLanguage, formats);
        var bestAudio = FindBestAudioFormat(formats, preferAac: false, preferredAudioLanguage: preferredAudioLanguage)
                        ?? formats.Where(f => f.HasAudio)
                            .OrderByDescending(f => f.IsAudioOnly)
                            .ThenByDescending(f => f.AudioBitrateKbps ?? 0)
                            .FirstOrDefault();

        var sourceExt = bestAudio?.Extension?.ToLowerInvariant() ?? string.Empty;
        var sourceCodec = bestAudio?.AudioCodec?.ToLowerInvariant() ?? string.Empty;

        var selector = string.IsNullOrEmpty(langFilter)
            ? "bestaudio/best"
            : $"bestaudio{langFilter}/bestaudio/best";

        var hasCustomAudioParams = audioSampleRate is 44100 or 48000 ||
                                   audioChannels is 1 or 2 ||
                                   audioVbrQuality.HasValue;

        if (preserveOriginalAudioQuality && !hasCustomAudioParams)
        {
            var origExt = ResolveOriginalAudioExtension(sourceExt, sourceCodec);
            var origLabel = bestAudio?.AudioBitrateKbps > 0
                ? $"Original (~{(int)Math.Round(bestAudio.AudioBitrateKbps.Value)} kbps)"
                : "Original";

            return new ConversionAssessment(
                RequiresReencode: false,
                RequiresRemux: bestAudio is { IsAudioOnly: false },
                ReasonCode: "AudioPreserveOriginal",
                OutputExtension: origExt,
                FormatSelector: selector,
                EffectiveQualityLabel: origLabel,
                EffectiveCodecLabel: NormalizeAudioCodecDisplay(bestAudio?.AudioCodec, origExt),
                EstimatedBytes: bestAudio?.FileSizeBytes,
                IsLosslessFromLossySource: false,
                IsOriginalPreserved: true,
                SourceAudioCodec: bestAudio?.AudioCodec,
                SourceAudioBitrateKbps: bestAudio?.AudioBitrateKbps);
        }

        // yt-dlp --audio-format aac / alac writes an .m4a container (P2-07 / v2.2)
        var ext = GetExtensionForAudioFormat(targetFormat);

        var nativeMatch =
            !hasCustomAudioParams &&
            bitrate == AudioBitrate.Original &&
            ((targetFormat == AudioFormat.M4a && (sourceExt == "m4a" || sourceCodec.Contains("mp4a"))) ||
             (targetFormat == AudioFormat.Opus && (sourceExt == "opus" || sourceCodec.Contains("opus"))) ||
             (targetFormat == AudioFormat.Mp3 && (sourceExt == "mp3" || sourceCodec.Contains("mp3"))) ||
             (targetFormat == AudioFormat.Aac && sourceCodec.Contains("aac")) ||
             (targetFormat == AudioFormat.Flac && sourceCodec.Contains("flac")) ||
             (targetFormat == AudioFormat.Ogg && sourceCodec.Contains("vorbis")) ||
             (targetFormat == AudioFormat.Alac && sourceCodec.Contains("alac")) ||
             (targetFormat == AudioFormat.Aiff && sourceExt is "aiff" or "aif") ||
             (targetFormat == AudioFormat.Wma && (sourceExt == "wma" || sourceCodec.Contains("wma"))) ||
             (targetFormat == AudioFormat.Wav && (sourceExt == "wav" || sourceCodec.StartsWith("pcm_", StringComparison.Ordinal))));

        var isLosslessTarget = IsLosslessAudioFormat(targetFormat);
        var isLosslessFromLossy = isLosslessTarget &&
                                  ((bestAudio is not null && IsLossyAudioCodec(sourceCodec)) ||
                                   (string.IsNullOrEmpty(sourceCodec) && sourceExt is "mp3" or "m4a" or "aac" or "opus" or "ogg" or "webm" or "mp4" or "wma"));

        string bitrateLabel;
        if (isLosslessTarget)
        {
            bitrateLabel = "Lossless";
        }
        else if (audioVbrQuality.HasValue && SupportsAudioVbr(targetFormat))
        {
            bitrateLabel = $"VBR V{Math.Clamp(audioVbrQuality.Value, 0, 9)}";
        }
        else if (bitrate == AudioBitrate.Original)
        {
            bitrateLabel = bestAudio?.AudioBitrateKbps > 0
                ? $"Original (~{(int)Math.Round(bestAudio.AudioBitrateKbps.Value)} kbps)"
                : "Original";
        }
        else
        {
            bitrateLabel = $"{(int)bitrate} kbps";
        }

        return new ConversionAssessment(
            RequiresReencode: !nativeMatch,
            RequiresRemux: false,
            ReasonCode: nativeMatch ? "AudioStreamCopy" : "AudioTranscodeRequired",
            OutputExtension: ext,
            FormatSelector: selector,
            EffectiveQualityLabel: bitrateLabel,
            EffectiveCodecLabel: targetFormat.ToString().ToUpperInvariant(),
            EstimatedBytes: bestAudio?.FileSizeBytes,
            IsLosslessFromLossySource: isLosslessFromLossy,
            IsOriginalPreserved: false,
            SourceAudioCodec: bestAudio?.AudioCodec,
            SourceAudioBitrateKbps: bestAudio?.AudioBitrateKbps);
    }

    private static ConversionAssessment EvaluateQuickMp4(
        VideoQualityPreset quality,
        bool preferWatermarkFree,
        IReadOnlyList<MediaFormatOption> formats,
        string? preferredAudioLanguage = null)
    {
        var maxHeight = ResolveEffectiveMaxHeight(quality, formats);
        var heightFilter = maxHeight.HasValue ? $"[height<={maxHeight.Value}]" : string.Empty;
        var wmFilter = preferWatermarkFree && formats.Any(f => f.IsWatermarkFree) ? "[format_note!*=watermark]" : string.Empty;
        var langFilter = ResolveAudioLanguageFilter(preferredAudioLanguage, formats);

        var bestAtTarget = FindBestVideoFormat(formats, maxHeight, VideoCodecPreference.Auto, preferWatermarkFree);
        var bestH264 = FindBestVideoFormat(formats, maxHeight, VideoCodecPreference.H264, preferWatermarkFree);

        // If the user explicitly requested a resolution above 1080p (e.g. 1440p/4K/8K) and no native H.264
        // exists at that tier, honor their resolution choice and transcode honestly instead of downgrading to 1080p (P1-10).
        var explicitHighResNeedsTranscode =
            quality != VideoQualityPreset.Best &&
            maxHeight is > 1080 &&
            bestAtTarget?.Height is > 1080 &&
            (bestH264?.Height ?? 0) < (int)(bestAtTarget.Height.Value * 0.85);

        string selector;
        MediaFormatOption? matchedVideo;
        if (explicitHighResNeedsTranscode)
        {
            var langPrefix = string.IsNullOrEmpty(langFilter)
                ? string.Empty
                : $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}[acodec^=mp4a]/" +
                  $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}/";

            selector =
                $"{langPrefix}" +
                $"bestvideo{heightFilter}{wmFilter}+bestaudio[acodec^=mp4a]/" +
                $"bestvideo{heightFilter}{wmFilter}+bestaudio/" +
                $"best{heightFilter}{wmFilter}/best";
            matchedVideo = bestAtTarget;
        }
        else
        {
            var langPrefix = string.IsNullOrEmpty(langFilter)
                ? string.Empty
                : $"bestvideo{heightFilter}{wmFilter}[vcodec^=avc1]+bestaudio{langFilter}[acodec^=mp4a]/" +
                  $"bestvideo{heightFilter}{wmFilter}[vcodec^=avc1]+bestaudio{langFilter}/" +
                  $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}[acodec^=mp4a]/" +
                  $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}/";

            // Prioritize H.264 (avc1) + AAC (mp4a) in MP4 for universal editor & social compatibility without re-encoding
            selector =
                $"{langPrefix}" +
                $"bestvideo{heightFilter}{wmFilter}[vcodec^=avc1]+bestaudio[acodec^=mp4a]/" +
                $"bestvideo{heightFilter}{wmFilter}[ext=mp4]+bestaudio[ext=m4a]/" +
                $"best{heightFilter}{wmFilter}[ext=mp4]/" +
                $"bestvideo{heightFilter}+bestaudio[acodec^=mp4a]/" +
                $"bestvideo{heightFilter}+bestaudio/best{heightFilter}/best";
            matchedVideo = bestH264;
        }

        var matchedAudio = FindBestAudioFormat(formats, preferAac: true, preferredAudioLanguage: preferredAudioLanguage);

        var hasNativeH264 = matchedVideo is not null && MatchesCodec(matchedVideo.VideoCodec, VideoCodecPreference.H264);
        var hasNativeAac = matchedAudio is not null && IsAacCodec(matchedAudio.AudioCodec);
        var requiresRecode = formats.Count > 0 && (!hasNativeH264 || (matchedVideo is not null && !matchedVideo.HasAudio && !hasNativeAac && matchedAudio is not null));

        var effectiveHeight = matchedVideo?.Height ?? maxHeight;
        var fpsSuffix = matchedVideo?.Fps is >= 48 ? $" {(int)Math.Round(matchedVideo.Fps.Value)}fps" : string.Empty;
        var qualityLabel = effectiveHeight.HasValue ? $"{effectiveHeight.Value}p{fpsSuffix}" : FormatPresetLabel(quality);
        var estimatedBytes = EstimateCombinedBytes(matchedVideo, matchedAudio);

        return new ConversionAssessment(
            RequiresReencode: requiresRecode,
            RequiresRemux: !requiresRecode,
            ReasonCode: requiresRecode ? "QuickMp4RecodeToH264Aac" : "QuickMp4NativeH264Aac",
            OutputExtension: "mp4",
            FormatSelector: selector,
            EffectiveQualityLabel: qualityLabel,
            EffectiveCodecLabel: "H.264 + AAC",
            EstimatedBytes: estimatedBytes);
    }

    private static ConversionAssessment EvaluateCustomVideo(
        VideoQualityPreset quality,
        VideoContainer container,
        VideoCodecPreference codecPref,
        bool preferWatermarkFree,
        bool preferRemuxOverRecode,
        IReadOnlyList<MediaFormatOption> formats,
        string? preferredAudioLanguage = null)
    {
        var ext = container.ToString().ToLowerInvariant();
        var maxHeight = ResolveEffectiveMaxHeight(quality, formats);
        var heightFilter = maxHeight.HasValue ? $"[height<={maxHeight.Value}]" : string.Empty;
        var codecFilter = BuildCodecFilter(codecPref);
        var wmFilter = preferWatermarkFree && formats.Any(f => f.IsWatermarkFree) ? "[format_note!*=watermark]" : string.Empty;
        var langFilter = ResolveAudioLanguageFilter(preferredAudioLanguage, formats);

        var preferAacAudio = container is VideoContainer.Mp4 or VideoContainer.Mov;
        string selector;
        if (!string.IsNullOrEmpty(codecFilter))
        {
            var langPrefix = string.IsNullOrEmpty(langFilter)
                ? string.Empty
                : preferAacAudio
                    ? $"bestvideo{heightFilter}{wmFilter}{codecFilter}+bestaudio{langFilter}[acodec^=mp4a]/" +
                      $"bestvideo{heightFilter}{wmFilter}{codecFilter}+bestaudio{langFilter}/" +
                      $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}[acodec^=mp4a]/" +
                      $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}/"
                    : $"bestvideo{heightFilter}{wmFilter}{codecFilter}+bestaudio{langFilter}/" +
                      $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}/";

            selector = preferAacAudio
                ? $"{langPrefix}" +
                  $"bestvideo{heightFilter}{wmFilter}{codecFilter}+bestaudio[acodec^=mp4a]/" +
                  $"bestvideo{heightFilter}{wmFilter}{codecFilter}+bestaudio/" +
                  $"bestvideo{heightFilter}{wmFilter}+bestaudio[acodec^=mp4a]/" +
                  $"bestvideo{heightFilter}{wmFilter}+bestaudio/" +
                  $"best{heightFilter}{wmFilter}/best"
                : $"{langPrefix}" +
                  $"bestvideo{heightFilter}{wmFilter}{codecFilter}+bestaudio/" +
                  $"bestvideo{heightFilter}{wmFilter}+bestaudio/" +
                  $"best{heightFilter}{wmFilter}/best";
        }
        else if (container == VideoContainer.WebM)
        {
            var langPrefix = string.IsNullOrEmpty(langFilter)
                ? string.Empty
                : $"bestvideo{heightFilter}{wmFilter}[ext=webm]+bestaudio{langFilter}[ext=webm]/" +
                  $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}/";
            selector =
                $"{langPrefix}" +
                $"bestvideo{heightFilter}{wmFilter}[ext=webm]+bestaudio[ext=webm]/" +
                $"bestvideo{heightFilter}{wmFilter}+bestaudio/best{heightFilter}/best";
        }
        else if (preferAacAudio)
        {
            var langPrefix = string.IsNullOrEmpty(langFilter)
                ? string.Empty
                : $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}[acodec^=mp4a]/" +
                  $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}/";
            selector =
                $"{langPrefix}" +
                $"bestvideo{heightFilter}{wmFilter}+bestaudio[acodec^=mp4a]/" +
                $"bestvideo{heightFilter}{wmFilter}+bestaudio/" +
                $"best{heightFilter}{wmFilter}/best";
        }
        else
        {
            var langPrefix = string.IsNullOrEmpty(langFilter)
                ? string.Empty
                : $"bestvideo{heightFilter}{wmFilter}+bestaudio{langFilter}/";
            selector =
                $"{langPrefix}" +
                $"bestvideo{heightFilter}{wmFilter}+bestaudio/" +
                $"best{heightFilter}{wmFilter}/best";
        }

        var matchedVideo = FindBestVideoFormat(formats, maxHeight, codecPref, preferWatermarkFree);
        var matchedAudio = FindBestAudioFormat(formats, preferAac: container is VideoContainer.Mp4 or VideoContainer.Mov, preferredAudioLanguage: preferredAudioLanguage);

        // Determine honestly whether FFmpeg re-encoding is needed vs container remux (no quality loss)
        var requiresReencode = false;
        var requiresRemux = false;
        var reason = "StreamCopyDirect";

        if (container == VideoContainer.Avi)
        {
            requiresReencode = true;
            reason = "ContainerRequiresReencode";
        }
        else if (formats.Count > 0 && matchedVideo is not null)
        {
            var codecMatches = codecPref == VideoCodecPreference.Auto || MatchesCodec(matchedVideo.VideoCodec, codecPref);
            if (!codecMatches)
            {
                requiresReencode = true;
                reason = "RequestedCodecRequiresReencode";
            }
            else if (container == VideoContainer.WebM &&
                     !MatchesCodec(matchedVideo.VideoCodec, VideoCodecPreference.Vp9) &&
                     !MatchesCodec(matchedVideo.VideoCodec, VideoCodecPreference.Av1))
            {
                requiresReencode = true;
                reason = "WebMRequiresVp9OrAv1";
            }
            else if (container is VideoContainer.Mp4 or VideoContainer.Mov &&
                     matchedAudio is not null &&
                     matchedAudio.AudioCodec.Contains("opus", StringComparison.OrdinalIgnoreCase) &&
                     !preferRemuxOverRecode)
            {
                requiresReencode = true;
                reason = "AudioCodecIncompatibleWithContainer";
            }
            else if (!string.Equals(matchedVideo.Extension, ext, StringComparison.OrdinalIgnoreCase) || matchedVideo.IsVideoOnly)
            {
                requiresRemux = true;
                reason = "LosslessRemuxMerge";
            }
        }
        else if (container != VideoContainer.Mp4)
        {
            requiresRemux = true;
            reason = "LosslessRemuxMerge";
        }

        var effectiveHeight = matchedVideo?.Height ?? maxHeight;
        var fpsSuffix = matchedVideo?.Fps is >= 48 ? $" {(int)Math.Round(matchedVideo.Fps.Value)}fps" : string.Empty;
        var qualityLabel = effectiveHeight.HasValue ? $"{effectiveHeight.Value}p{fpsSuffix}" : FormatPresetLabel(quality);
        var codecLabel = codecPref != VideoCodecPreference.Auto
            ? FormatCodecLabel(codecPref)
            : NormalizeCodecDisplay(matchedVideo?.VideoCodec);

        return new ConversionAssessment(
            RequiresReencode: requiresReencode,
            RequiresRemux: requiresRemux,
            ReasonCode: reason,
            OutputExtension: ext,
            FormatSelector: selector,
            EffectiveQualityLabel: qualityLabel,
            EffectiveCodecLabel: codecLabel,
            EstimatedBytes: EstimateCombinedBytes(matchedVideo, matchedAudio));
    }

    public static IReadOnlyList<VideoQualityPreset> GetAvailableQualityPresets(IReadOnlyList<MediaFormatOption> formats)
    {
        var presets = new List<VideoQualityPreset> { VideoQualityPreset.Best };
        var maxSourceHeight = formats.Where(f => f.HasVideo && f.Height.HasValue).Select(f => f.Height!.Value).DefaultIfEmpty(0).Max();

        // Never offer resolutions above actual source height (no artificial upscaling)
        var allTiers = new[]
        {
            VideoQualityPreset.Uhd8K,
            VideoQualityPreset.Uhd4K,
            VideoQualityPreset.Qhd1440p,
            VideoQualityPreset.Fhd1080p,
            VideoQualityPreset.Hd720p,
            VideoQualityPreset.Sd480p,
            VideoQualityPreset.Low360p,
            VideoQualityPreset.Low240p
        };

        if (maxSourceHeight <= 0)
        {
            presets.AddRange(allTiers);
            return presets;
        }

        foreach (var tier in allTiers)
        {
            var tierHeight = (int)tier;
            // Include tier only if source has a stream at or above (or within 10% for aspect-ratio variance like 1920x800)
            if (maxSourceHeight >= tierHeight * 0.85)
            {
                presets.Add(tier);
            }
        }

        return presets;
    }

    private static int? ResolveEffectiveMaxHeight(VideoQualityPreset quality, IReadOnlyList<MediaFormatOption> formats)
    {
        if (quality == VideoQualityPreset.Best)
            return null;

        var requested = (int)quality;
        var maxSource = formats.Where(f => f.HasVideo && f.Height.HasValue).Select(f => f.Height!.Value).DefaultIfEmpty(0).Max();
        if (maxSource > 0 && requested > maxSource)
            return maxSource;

        return requested;
    }

    private static MediaFormatOption? FindBestVideoFormat(
        IReadOnlyList<MediaFormatOption> formats,
        int? maxHeight,
        VideoCodecPreference codecPref,
        bool preferWatermarkFree)
    {
        var videoFormats = formats.Where(f => f.HasVideo).ToList();
        if (videoFormats.Count == 0)
            return null;

        IEnumerable<MediaFormatOption> candidates = videoFormats;
        if (maxHeight.HasValue)
        {
            var within = videoFormats.Where(f => (f.Height ?? 0) <= maxHeight.Value).ToList();
            if (within.Count > 0)
                candidates = within;
        }

        if (preferWatermarkFree)
        {
            var noWm = candidates.Where(f => f.IsWatermarkFree).ToList();
            if (noWm.Count > 0)
                candidates = noWm;
        }

        if (codecPref != VideoCodecPreference.Auto)
        {
            var codecMatched = candidates.Where(f => MatchesCodec(f.VideoCodec, codecPref)).ToList();
            if (codecMatched.Count > 0)
                candidates = codecMatched;
        }

        return candidates
            .OrderByDescending(f => f.Height ?? 0)
            .ThenByDescending(f => f.Fps ?? 0)
            .ThenByDescending(f => f.VideoBitrateKbps ?? 0)
            .FirstOrDefault();
    }

    private static MediaFormatOption? FindBestAudioFormat(
        IReadOnlyList<MediaFormatOption> formats,
        bool preferAac,
        string? preferredAudioLanguage = null)
    {
        var audioOnly = formats.Where(f => f.IsAudioOnly).ToList();
        if (audioOnly.Count == 0)
            return null;

        IEnumerable<MediaFormatOption> pool = audioOnly;
        var pref = SanitizeLanguageCode(preferredAudioLanguage);
        if (!string.IsNullOrEmpty(pref) && !pref.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            List<MediaFormatOption> langMatches;
            if (pref.Equals("original", StringComparison.OrdinalIgnoreCase))
            {
                langMatches = audioOnly.Where(f => f.IsOriginalAudio).ToList();
            }
            else
            {
                langMatches = audioOnly
                    .Where(f => !string.IsNullOrWhiteSpace(f.AudioLanguage) &&
                                (f.AudioLanguage.Equals(pref, StringComparison.OrdinalIgnoreCase) ||
                                 f.AudioLanguage.StartsWith(pref.Split(['-', '_'])[0], StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            if (langMatches.Count > 0)
                pool = langMatches;
        }

        if (preferAac)
        {
            var aac = pool.Where(f => IsAacCodec(f.AudioCodec))
                .OrderByDescending(f => f.AudioBitrateKbps ?? 0)
                .FirstOrDefault();
            if (aac is not null)
                return aac;
        }

        return pool.OrderByDescending(f => f.AudioBitrateKbps ?? 0).FirstOrDefault();
    }

    private static long? EstimateCombinedBytes(MediaFormatOption? video, MediaFormatOption? audio)
    {
        if (video is null)
            return audio?.FileSizeBytes;

        if (video.HasAudio)
            return video.FileSizeBytes;

        if (video.FileSizeBytes.HasValue && audio?.FileSizeBytes.HasValue == true)
            return video.FileSizeBytes.Value + audio.FileSizeBytes.Value;

        return video.FileSizeBytes;
    }

    private static string BuildCodecFilter(VideoCodecPreference codec) => codec switch
    {
        VideoCodecPreference.H264 => "[vcodec~='^(avc|h264)']",
        VideoCodecPreference.H265 => "[vcodec~='^(hev|hvc|h265)']",
        VideoCodecPreference.Av1 => "[vcodec~='^(av01|av1)']",
        VideoCodecPreference.Vp9 => "[vcodec~='^(vp9|vp09)']",
        _ => string.Empty
    };

    public static bool MatchesCodec(string? codec, VideoCodecPreference pref)
    {
        if (string.IsNullOrWhiteSpace(codec)) return false;
        var c = codec.ToLowerInvariant();
        return pref switch
        {
            VideoCodecPreference.H264 => c.StartsWith("avc", StringComparison.Ordinal) || c.Contains("h264", StringComparison.Ordinal),
            VideoCodecPreference.H265 => c.StartsWith("hev", StringComparison.Ordinal) || c.StartsWith("hvc", StringComparison.Ordinal) || c.Contains("h265", StringComparison.Ordinal),
            VideoCodecPreference.Av1 => c.StartsWith("av01", StringComparison.Ordinal) || c.Equals("av1", StringComparison.Ordinal),
            VideoCodecPreference.Vp9 => c.StartsWith("vp9", StringComparison.Ordinal) || c.StartsWith("vp09", StringComparison.Ordinal),
            _ => true
        };
    }

    private static bool IsAacCodec(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec)) return false;
        var c = codec.ToLowerInvariant();
        return c.StartsWith("mp4a", StringComparison.Ordinal) || c.Contains("aac", StringComparison.Ordinal);
    }

    public static string FormatPresetLabel(VideoQualityPreset preset) => preset switch
    {
        VideoQualityPreset.Best => "Best",
        VideoQualityPreset.Uhd8K => "8K (4320p)",
        VideoQualityPreset.Uhd4K => "4K (2160p)",
        VideoQualityPreset.Qhd1440p => "1440p",
        VideoQualityPreset.Fhd1080p => "1080p",
        VideoQualityPreset.Hd720p => "720p",
        VideoQualityPreset.Sd480p => "480p",
        VideoQualityPreset.Low360p => "360p",
        VideoQualityPreset.Low240p => "240p",
        _ => "Best"
    };

    public static string FormatCodecLabel(VideoCodecPreference pref) => pref switch
    {
        VideoCodecPreference.H264 => "H.264",
        VideoCodecPreference.H265 => "H.265 (HEVC)",
        VideoCodecPreference.Av1 => "AV1",
        VideoCodecPreference.Vp9 => "VP9",
        _ => "Auto"
    };

    public static string NormalizeCodecDisplay(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec) || codec.Equals("none", StringComparison.OrdinalIgnoreCase))
            return "Auto";

        var c = codec.ToLowerInvariant();
        if (c.StartsWith("avc", StringComparison.Ordinal) || c.Contains("264", StringComparison.Ordinal)) return "H.264";
        if (c.StartsWith("hev", StringComparison.Ordinal) || c.StartsWith("hvc", StringComparison.Ordinal) || c.Contains("265", StringComparison.Ordinal)) return "H.265";
        if (c.StartsWith("av01", StringComparison.Ordinal) || c.Contains("av1", StringComparison.Ordinal)) return "AV1";
        if (c.StartsWith("vp9", StringComparison.Ordinal) || c.StartsWith("vp09", StringComparison.Ordinal)) return "VP9";
        if (c.StartsWith("vp8", StringComparison.Ordinal)) return "VP8";
        return codec.ToUpperInvariant();
    }
}
