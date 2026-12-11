using System.Globalization;
using System.Text;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

public static class MediaInspectorFormatter
{
    public static string FormatColorSummary(LocalMediaProbeResult probe)
    {
        if (!probe.HasVideo)
            return "—";

        var space = string.IsNullOrWhiteSpace(probe.ColorSpace) ? null : probe.ColorSpace.ToUpperInvariant();
        var transfer = string.IsNullOrWhiteSpace(probe.ColorTransfer) ? null : probe.ColorTransfer.ToLowerInvariant();
        var primaries = string.IsNullOrWhiteSpace(probe.ColorPrimaries) ? null : probe.ColorPrimaries.ToUpperInvariant();

        if (probe.IsHdr)
        {
            var hdrKind = transfer switch
            {
                "smpte2084" => "HDR10 / PQ",
                "arib-std-b67" => "HDR / HLG",
                _ => "HDR"
            };
            var detail = !string.IsNullOrWhiteSpace(primaries) ? primaries : space ?? "BT.2020";
            return $"{hdrKind} ({detail})";
        }

        var sdrSpace = space ?? primaries ?? "BT.709";
        return $"SDR ({sdrSpace})";
    }

    public static string FormatFpsSummary(LocalMediaProbeResult probe)
    {
        if (!probe.HasVideo || probe.Fps is not > 0)
            return "—";

        var fps = probe.Fps.Value;
        var fpsText = Math.Abs(fps - Math.Round(fps)) < 0.05
            ? $"{Math.Round(fps):F0} fps"
            : $"{fps.ToString("F2", CultureInfo.InvariantCulture)} fps";

        return probe.IsVariableFrameRate ? $"{fpsText} (VFR)" : $"{fpsText} (CFR)";
    }

    public static string FormatBitrateSummary(LocalMediaProbeResult probe)
    {
        if (probe.BitrateBps is not > 0)
            return "—";

        var kbps = probe.BitrateBps.Value / 1000.0;
        return kbps >= 1000
            ? $"{(kbps / 1000.0).ToString("F2", CultureInfo.InvariantCulture)} Mbps"
            : $"{Math.Round(kbps):F0} kbps";
    }

    public static string FormatAudioSummary(LocalMediaProbeResult probe)
    {
        if (!probe.HasAudio)
            return "—";

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(probe.AudioCodec))
            parts.Add(probe.AudioCodec.ToUpperInvariant());
        if (probe.AudioSampleRate is > 0)
            parts.Add($"{probe.AudioSampleRate.Value / 1000.0:0.#} kHz");
        if (probe.AudioChannels is > 0)
        {
            parts.Add(probe.AudioChannels.Value switch
            {
                1 => "Mono",
                2 => "Stereo",
                6 => "5.1",
                8 => "7.1",
                var ch => $"{ch} ch"
            });
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : "—";
    }

    public static string FormatSummary(LocalMediaProbeResult probe)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"File: {probe.FileName}");
        sb.AppendLine($"Size: {ByteFormatter.FormatBytes(probe.FileSizeBytes)}");

        if (probe.IsImage)
        {
            if (!string.IsNullOrWhiteSpace(probe.ImageFormatName))
                sb.AppendLine($"Format: {probe.ImageFormatName}");
            if (probe.Width is > 0 && probe.Height is > 0)
                sb.AppendLine($"Dimensions: {probe.Width}x{probe.Height}");
            if (probe.ColorDepth is > 0)
                sb.AppendLine($"Color Depth: {probe.ColorDepth}-bit");
            if (probe.HasAlpha.HasValue)
                sb.AppendLine($"Alpha Channel: {(probe.HasAlpha.Value ? "Yes" : "No")}");
            if (probe.FrameCount is > 1)
                sb.AppendLine($"Frames: {probe.FrameCount.Value}");
            if (probe.HasExif.HasValue)
                sb.AppendLine($"Metadata (EXIF/XMP/IPTC): {(probe.HasExif.Value ? "Present" : "None")}");
            return sb.ToString().TrimEnd();
        }

        if (probe.DurationSeconds > 0)
            sb.AppendLine($"Duration: {ByteFormatter.FormatDuration(TimeSpan.FromSeconds(probe.DurationSeconds))}");
        if (!string.IsNullOrWhiteSpace(probe.ContainerFormat))
            sb.AppendLine($"Container: {probe.ContainerFormat}");
        if (probe.HasVideo)
        {
            var res = probe.Width is > 0 && probe.Height is > 0 ? $"{probe.Width}x{probe.Height}" : "—";
            sb.AppendLine($"Resolution: {res}");
            sb.AppendLine($"Frame Rate: {FormatFpsSummary(probe)}");
            sb.AppendLine($"Video Codec: {FormatSelectionEngine.NormalizeCodecDisplay(probe.VideoCodec)}" +
                          (string.IsNullOrWhiteSpace(probe.PixelFormat) ? string.Empty : $" ({probe.PixelFormat})"));
            sb.AppendLine($"Color: {FormatColorSummary(probe)}");
        }
        if (probe.HasAudio)
            sb.AppendLine($"Audio: {FormatAudioSummary(probe)}");
        if (probe.BitrateBps is > 0)
            sb.AppendLine($"Bitrate: {FormatBitrateSummary(probe)}");

        return sb.ToString().TrimEnd();
    }
}
