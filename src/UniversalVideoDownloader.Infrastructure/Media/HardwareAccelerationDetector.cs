using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.Media;

public sealed class HardwareAccelerationDetector : IHardwareAccelerationDetector
{
    private readonly ProcessRunner _runner;
    private readonly IDiagnosticsLogger _logger;
    private readonly SemaphoreSlim _detectLock = new(1, 1);
    private HardwareEncoderCapabilities? _cached;
    private string? _cachedFfmpegPath;

    public HardwareAccelerationDetector(ProcessRunner runner, IDiagnosticsLogger logger)
    {
        _runner = runner;
        _logger = logger;
    }

    public async Task<HardwareEncoderCapabilities> DetectAsync(string ffmpegPath, CancellationToken cancellationToken = default)
    {
        var normalizedPath = string.IsNullOrWhiteSpace(ffmpegPath) ? string.Empty : Path.GetFullPath(ffmpegPath);
        if (_cached is not null && string.Equals(_cachedFfmpegPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
            return _cached;

        await _detectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cached is not null && string.Equals(_cachedFfmpegPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
                return _cached;

            var gpus = DetectGpuNamesViaPowerShellOrFallback();

            if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            {
                return new HardwareEncoderCapabilities(false, false, false, gpus, HardwareAccelerationMode.CpuOnly);
            }

            string encodersOutput;
            try
            {
                var res = await _runner.RunBufferedAsync(
                    ffmpegPath,
                    ["-hide_banner", "-encoders"],
                    timeout: TimeSpan.FromSeconds(8),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                encodersOutput = res.StandardOutput;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn("HWAccel", $"Failed listing FFmpeg encoders: {ex.Message}");
                return new HardwareEncoderCapabilities(false, false, false, gpus, HardwareAccelerationMode.CpuOnly);
            }

            // Actually probe each compiled encoder with a 50ms synthetic black frame so we never
            // report a hardware encoder as usable when the corresponding GPU/driver isn't present.
            var hasNvenc = encodersOutput.Contains("h264_nvenc", StringComparison.OrdinalIgnoreCase) &&
                           await ProbeEncoderAsync(ffmpegPath, "h264_nvenc", cancellationToken).ConfigureAwait(false);

            var hasAmf = encodersOutput.Contains("h264_amf", StringComparison.OrdinalIgnoreCase) &&
                         await ProbeEncoderAsync(ffmpegPath, "h264_amf", cancellationToken).ConfigureAwait(false);

            var hasQsv = encodersOutput.Contains("h264_qsv", StringComparison.OrdinalIgnoreCase) &&
                         await ProbeEncoderAsync(ffmpegPath, "h264_qsv", cancellationToken).ConfigureAwait(false);

            // Probe HEVC hardware encoders independently (older GPUs may support H.264 but not HEVC)
            var hasHevcNvenc = hasNvenc &&
                               encodersOutput.Contains("hevc_nvenc", StringComparison.OrdinalIgnoreCase) &&
                               await ProbeEncoderAsync(ffmpegPath, "hevc_nvenc", cancellationToken).ConfigureAwait(false);

            var hasHevcAmf = hasAmf &&
                             encodersOutput.Contains("hevc_amf", StringComparison.OrdinalIgnoreCase) &&
                             await ProbeEncoderAsync(ffmpegPath, "hevc_amf", cancellationToken).ConfigureAwait(false);

            var hasHevcQsv = hasQsv &&
                             encodersOutput.Contains("hevc_qsv", StringComparison.OrdinalIgnoreCase) &&
                             await ProbeEncoderAsync(ffmpegPath, "hevc_qsv", cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            var recommended = hasNvenc ? HardwareAccelerationMode.NvidiaNvenc
                : hasAmf ? HardwareAccelerationMode.AmdAmf
                : hasQsv ? HardwareAccelerationMode.IntelQsv
                : HardwareAccelerationMode.CpuOnly;

            _cached = new HardwareEncoderCapabilities(
                hasNvenc, hasAmf, hasQsv, gpus, recommended,
                hasHevcNvenc, hasHevcAmf, hasHevcQsv);
            _cachedFfmpegPath = normalizedPath;
            _logger.Info("HWAccel", $"Detected encoders: NVENC={hasNvenc}(HEVC={hasHevcNvenc}), AMF={hasAmf}(HEVC={hasHevcAmf}), QSV={hasQsv}(HEVC={hasHevcQsv}), Recommended={recommended}");
            return _cached;
        }
        finally
        {
            _detectLock.Release();
        }
    }

    private async Task<bool> ProbeEncoderAsync(string ffmpegPath, string encoder, CancellationToken cancellationToken)
    {
        try
        {
            var res = await _runner.RunBufferedAsync(
                ffmpegPath,
                [
                    "-hide_banner", "-loglevel", "error",
                    "-f", "lavfi", "-i", "color=c=black:s=256x256:d=0.05:r=30",
                    "-frames:v", "1",
                    "-c:v", encoder,
                    "-f", "null", "-"
                ],
                timeout: TimeSpan.FromSeconds(6),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return res.ExitCode == 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyList<string> DetectGpuNamesViaPowerShellOrFallback()
    {
        var names = new List<string>();
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (key is not null)
            {
                foreach (var sub in key.GetSubKeyNames())
                {
                    if (sub.Length != 4 || !sub.All(char.IsDigit))
                        continue;

                    using var adapter = key.OpenSubKey(sub);
                    var desc = adapter?.GetValue("DriverDesc")?.ToString();
                    if (!string.IsNullOrWhiteSpace(desc) && !names.Contains(desc, StringComparer.OrdinalIgnoreCase))
                    {
                        names.Add(desc);
                    }
                }
            }
        }
        catch
        {
            // Registry read is optional informational metadata
        }

        return names;
    }
}
