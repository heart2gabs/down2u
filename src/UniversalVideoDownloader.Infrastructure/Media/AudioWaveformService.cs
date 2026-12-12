using System.Text;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.Media;

/// <summary>
/// On-demand audio waveform peak extractor using verified local FFmpeg
/// (-protocol_whitelist file,pipe -vn -ac 1 -ar 4000 -f s16le pipe:1).
/// Streams raw PCM directly in bounded chunks with adaptive O(1) memory bucketing
/// (safe for 2h+ podcasts), fast cancellation, and bounded LRU in-memory cache.
/// </summary>
public sealed class AudioWaveformService : IAudioWaveformService
{
    public const int DecodeSampleRate = 4000;
    private const int MaxCacheEntries = 32;
    private const int MaxInternalBuckets = 4096;

    private readonly DependencyManager _dependencies;
    private readonly ProcessRunner _runner;
    private readonly IDiagnosticsLogger _logger;

    private readonly object _cacheLock = new();
    private readonly Dictionary<string, (AudioWaveformData Data, LinkedListNode<string> Node)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lru = new();

    public AudioWaveformService(
        DependencyManager dependencies,
        ProcessRunner runner,
        IDiagnosticsLogger logger)
    {
        _dependencies = dependencies;
        _runner = runner;
        _logger = logger;
    }

    public static IReadOnlyList<string> BuildFfmpegArguments(string inputFilePath) =>
    [
        "-hide_banner",
        "-loglevel", "error",
        "-protocol_whitelist", "file,pipe",
        "-i", inputFilePath,
        "-vn",
        "-ac", "1",
        "-ar", DecodeSampleRate.ToString(),
        "-f", "s16le",
        "pipe:1"
    ];

    public async Task<AudioWaveformData?> GenerateWaveformAsync(
        string filePath,
        int targetPeaks = 240,
        double? knownDurationSeconds = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        var clampedPeaks = Math.Clamp(targetPeaks, 32, 1024);
        var fullPath = Path.GetFullPath(filePath);
        var fileInfo = new FileInfo(fullPath);
        var cacheKey = $"{fullPath}|{fileInfo.LastWriteTimeUtc.Ticks}|{fileInfo.Length}|{clampedPeaks}";

        if (TryGetCached(cacheKey, out var cached))
            return cached;

        var ffmpegPath = _dependencies.ResolveToolPath("ffmpeg.exe");
        if (!File.Exists(ffmpegPath))
            return null;

        var args = BuildFfmpegArguments(fullPath);
        var stderr = new StringBuilder();
        AudioWaveformData? result = null;

        try
        {
            var exitCode = await _runner.RunBinaryStdoutAsync(
                ffmpegPath,
                args,
                consumeStdoutAsync: async (stream, ct) =>
                {
                    result = await BuildPeaksFromPcmStreamAsync(
                        stream,
                        fullPath,
                        clampedPeaks,
                        knownDurationSeconds,
                        ct).ConfigureAwait(false);
                },
                onStderrLine: line =>
                {
                    if (stderr.Length < 2000)
                        stderr.AppendLine(line);
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (exitCode != 0 || result is null || result.Peaks.Length == 0)
            {
                if (stderr.Length > 0)
                    _logger.Warn("AudioWaveform", $"FFmpeg waveform decode returned {exitCode} for '{fileInfo.Name}': {stderr}");
                return null;
            }

            StoreCache(cacheKey, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("AudioWaveform", $"Waveform extraction failed for '{fileInfo.Name}': {ex.Message}");
            return null;
        }
    }

    public void ClearCache()
    {
        lock (_cacheLock)
        {
            _cache.Clear();
            _lru.Clear();
        }
    }

    /// <summary>
    /// Streams raw 16-bit signed little-endian mono PCM (4000 Hz) in fixed chunks into an adaptive
    /// bounded bucket buffer, guaranteeing O(1) memory regardless of audio duration.
    /// </summary>
    public static async Task<AudioWaveformData> BuildPeaksFromPcmStreamAsync(
        Stream pcmStream,
        string filePath,
        int targetPeaks,
        double? knownDurationSeconds = null,
        CancellationToken cancellationToken = default)
    {
        var clampedPeaks = Math.Clamp(targetPeaks, 32, 1024);
        var buckets = new float[MaxInternalBuckets];
        var bucketCount = 0;

        long samplesPerBucket = knownDurationSeconds is > 0
            ? Math.Max(1, (long)Math.Floor((knownDurationSeconds.Value * DecodeSampleRate) / Math.Max(clampedPeaks * 4, 256)))
            : 16;

        long samplesInCurrentBucket = 0;
        float currentPeak = 0f;
        long totalSamples = 0;

        var buffer = new byte[16384];
        byte carryByte = 0;
        var hasCarry = false;

        int bytesRead;
        while ((bytesRead = await pcmStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            var offset = 0;

            if (hasCarry)
            {
                short sample = (short)(carryByte | (buffer[0] << 8));
                ProcessSample(sample);
                offset = 1;
                hasCarry = false;
            }

            for (; offset + 1 < bytesRead; offset += 2)
            {
                short sample = (short)(buffer[offset] | (buffer[offset + 1] << 8));
                ProcessSample(sample);
            }

            if (offset < bytesRead)
            {
                carryByte = buffer[offset];
                hasCarry = true;
            }
        }

        if (samplesInCurrentBucket > 0)
        {
            PushBucket(currentPeak);
        }

        if (bucketCount == 0)
        {
            return new AudioWaveformData(filePath, knownDurationSeconds ?? 0, [], 0);
        }

        var peaks = ResampleBuckets(buckets, bucketCount, clampedPeaks);
        var computedDuration = totalSamples / (double)DecodeSampleRate;
        var finalDuration = computedDuration > 0.05 ? computedDuration : (knownDurationSeconds ?? 0);

        return new AudioWaveformData(filePath, finalDuration, peaks, (int)Math.Min(int.MaxValue, totalSamples));

        void ProcessSample(short sample)
        {
            totalSamples++;
            var abs = sample == short.MinValue ? 32768 : Math.Abs((int)sample);
            var norm = abs / 32768f;
            if (norm > currentPeak)
                currentPeak = norm;

            samplesInCurrentBucket++;
            if (samplesInCurrentBucket >= samplesPerBucket)
            {
                PushBucket(currentPeak);
                currentPeak = 0f;
                samplesInCurrentBucket = 0;
            }
        }

        void PushBucket(float value)
        {
            if (bucketCount >= MaxInternalBuckets)
            {
                // Pairwise-merge adjacent buckets in-place so memory never grows above MaxInternalBuckets
                var half = MaxInternalBuckets / 2;
                for (var i = 0; i < half; i++)
                {
                    buckets[i] = Math.Max(buckets[i * 2], buckets[i * 2 + 1]);
                }
                bucketCount = half;
                samplesPerBucket *= 2;
            }

            buckets[bucketCount++] = value;
        }
    }

    private static float[] ResampleBuckets(float[] buckets, int bucketCount, int targetPeaks)
    {
        if (bucketCount <= 0)
            return [];

        var outputCount = Math.Min(targetPeaks, Math.Max(bucketCount, Math.Min(targetPeaks, 64)));
        var peaks = new float[outputCount];
        var maxPeak = 0f;

        for (var i = 0; i < outputCount; i++)
        {
            var start = (int)Math.Floor(i * (double)bucketCount / outputCount);
            var end = (int)Math.Floor((i + 1) * (double)bucketCount / outputCount);
            if (end <= start) end = Math.Min(bucketCount, start + 1);

            var peak = 0f;
            for (var j = start; j < end && j < bucketCount; j++)
            {
                if (buckets[j] > peak)
                    peak = buckets[j];
            }

            peaks[i] = peak;
            if (peak > maxPeak)
                maxPeak = peak;
        }

        // Normalize gently when audio is very quiet so waveforms remain clearly readable
        if (maxPeak is > 0.001f and < 0.85f)
        {
            var gain = Math.Min(4.0f, 0.92f / maxPeak);
            for (var i = 0; i < peaks.Length; i++)
            {
                peaks[i] = Math.Min(1.0f, peaks[i] * gain);
            }
        }

        return peaks;
    }

    private bool TryGetCached(string key, out AudioWaveformData data)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var entry))
            {
                _lru.Remove(entry.Node);
                _lru.AddFirst(entry.Node);
                data = entry.Data;
                return true;
            }
        }

        data = null!;
        return false;
    }

    private void StoreCache(string key, AudioWaveformData data)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var existing))
            {
                _lru.Remove(existing.Node);
                _cache.Remove(key);
            }
            else if (_cache.Count >= MaxCacheEntries && _lru.Last is { } oldest)
            {
                _cache.Remove(oldest.Value);
                _lru.RemoveLast();
            }

            var node = _lru.AddFirst(key);
            _cache[key] = (data, node);
        }
    }
}
