using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.AI;

/// <summary>
/// 100% offline speech-to-text &amp; subtitle generation powered by verified local FFmpeg + Whisper.cpp.
/// Extracts temporary 16 kHz mono PCM WAV, invokes whisper-cli.exe under WindowsJobObject with live progress,
/// automatically falls back to CPU (-ng) on GPU/VRAM failure, exports .srt/.vtt/.txt (via SubtitleCleaner),
/// optionally muxes soft subtitles into MP4/MKV without video re-encoding, and cleans up all temp files in finally.
/// </summary>
public sealed partial class LocalTranscriptionService : ILocalTranscriptionService
{
    [GeneratedRegex(@"progress\s*=\s*(\d{1,3})\s*%", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex WhisperProgressRegex();

    private readonly IOptionalComponentManager _components;
    private readonly DependencyManager _dependencies;
    private readonly ProcessRunner _runner;
    private readonly AiExecutionGate _gate;
    private readonly IDiagnosticsLogger _logger;

    public LocalTranscriptionService(
        IOptionalComponentManager components,
        DependencyManager dependencies,
        ProcessRunner runner,
        AiExecutionGate gate,
        IDiagnosticsLogger logger)
    {
        _components = components;
        _dependencies = dependencies;
        _runner = runner;
        _gate = gate;
        _logger = logger;
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        TranscriptionRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.InputFilePath) || !File.Exists(request.InputFilePath))
            return new TranscriptionResult(false, ErrorResourceKey: "Error_FileNotFound");

        var whisperExe = _components.ResolveVerifiedPath(OptionalComponentIds.WhisperCli);
        if (string.IsNullOrWhiteSpace(whisperExe))
        {
            return new TranscriptionResult(
                false,
                MissingComponentId: OptionalComponentIds.WhisperCli,
                ErrorResourceKey: "AiComp_MissingRequired");
        }

        var modelCompId = OptionalComponentIds.ForWhisperModel(request.ModelSize);
        var modelPath = _components.ResolveVerifiedPath(modelCompId);
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            return new TranscriptionResult(
                false,
                MissingComponentId: modelCompId,
                ErrorResourceKey: "AiComp_MissingRequired");
        }

        var ffmpegPath = _dependencies.ResolveToolPath("ffmpeg.exe");
        if (!DependencyManager.HasRecordedIntegrity(ffmpegPath))
            return new TranscriptionResult(false, ErrorResourceKey: "Error_FfmpegMissing");

        using var _ = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);

        var inputFull = Path.GetFullPath(request.InputFilePath);
        var targetDir = !string.IsNullOrWhiteSpace(request.OutputDirectory) && Directory.Exists(request.OutputDirectory)
            ? Path.GetFullPath(request.OutputDirectory)
            : Path.GetDirectoryName(inputFull)!;
        Directory.CreateDirectory(targetDir);

        var tempDir = Path.Combine(Path.GetTempPath(), $"d2u_whisper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var tempWav = Path.Combine(tempDir, "audio_16k.wav");
            progress?.Report((5, "FFmpeg 16 kHz WAV"));

            var wavArgs = BuildFfmpegWavArguments(inputFull, tempWav);
            var wavRes = await _runner.RunBufferedAsync(
                ffmpegPath,
                wavArgs,
                timeout: TimeSpan.FromMinutes(15),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (wavRes.ExitCode != 0 || !File.Exists(tempWav))
            {
                _logger.Error("AI.Whisper", $"FFmpeg 16kHz extraction failed (exit={wavRes.ExitCode}): {wavRes.StandardError}");
                return new TranscriptionResult(
                    false,
                    ErrorResourceKey: "AiWhisper_ExtractAudioFailed",
                    TechnicalDetails: wavRes.StandardError);
            }

            var outPrefix = Path.Combine(tempDir, "transcript");
            var wantSrt = request.ExportSrt || request.ExportTxt || request.EmbedSubtitlesInVideo;
            var wantVtt = request.ExportVtt;
            var threads = Math.Clamp(Environment.ProcessorCount - 1, 1, 8);
            var startCpuOnly = request.ExecutionPreference == AiExecutionPreference.CpuOnly;
            var usedCpuFallback = false;

            progress?.Report((15, "Whisper"));
            var (exitCode, stderr) = await ExecuteWhisperOnceAsync(
                whisperExe,
                modelPath,
                tempWav,
                outPrefix,
                request.Language,
                request.TranslateToEnglish,
                wantSrt,
                wantVtt,
                startCpuOnly,
                threads,
                progress,
                cancellationToken).ConfigureAwait(false);

            if (exitCode != 0 && !startCpuOnly && IsGpuFailureOutput(stderr))
            {
                _logger.Warn("AI.Whisper", "GPU execution failed for whisper-cli; retrying cleanly with CPU (-ng).");
                usedCpuFallback = true;
                progress?.Report((20, "CPU fallback"));
                (exitCode, stderr) = await ExecuteWhisperOnceAsync(
                    whisperExe,
                    modelPath,
                    tempWav,
                    outPrefix,
                    request.Language,
                    request.TranslateToEnglish,
                    wantSrt,
                    wantVtt,
                    useCpuOnly: true,
                    threads,
                    progress,
                    cancellationToken).ConfigureAwait(false);
            }

            if (exitCode != 0)
            {
                _logger.Error("AI.Whisper", $"whisper-cli failed (exit={exitCode}): {stderr}");
                return new TranscriptionResult(
                    false,
                    UsedCpuFallback: usedCpuFallback,
                    ErrorResourceKey: "AiWhisper_Failed",
                    TechnicalDetails: stderr);
            }

            var tempSrt = outPrefix + ".srt";
            var tempVtt = outPrefix + ".vtt";
            var rawSrt = File.Exists(tempSrt) ? await File.ReadAllTextAsync(tempSrt, Encoding.UTF8, cancellationToken).ConfigureAwait(false) : string.Empty;
            var rawVtt = File.Exists(tempVtt) ? await File.ReadAllTextAsync(tempVtt, Encoding.UTF8, cancellationToken).ConfigureAwait(false) : string.Empty;
            var cleanText = SubtitleCleaner.ConvertToPlainText(!string.IsNullOrWhiteSpace(rawSrt) ? rawSrt : rawVtt);

            var baseName = FilenameSanitizer.SanitizeSegment(Path.GetFileNameWithoutExtension(inputFull), "transcript");
            string? finalSrt = null;
            string? finalVtt = null;
            string? finalTxt = null;
            string? embeddedVideo = null;

            if (request.ExportSrt && File.Exists(tempSrt))
            {
                finalSrt = ResolveDestinationPath(targetDir, baseName, "srt", request.DuplicatePolicy);
                if (finalSrt is not null)
                    await AtomicWriteTextAsync(finalSrt, rawSrt, cancellationToken).ConfigureAwait(false);
            }

            if (request.ExportVtt && File.Exists(tempVtt))
            {
                finalVtt = ResolveDestinationPath(targetDir, baseName, "vtt", request.DuplicatePolicy);
                if (finalVtt is not null)
                    await AtomicWriteTextAsync(finalVtt, rawVtt, cancellationToken).ConfigureAwait(false);
            }

            if (request.ExportTxt)
            {
                finalTxt = ResolveDestinationPath(targetDir, baseName, "txt", request.DuplicatePolicy);
                if (finalTxt is not null)
                    await AtomicWriteTextAsync(finalTxt, cleanText, cancellationToken).ConfigureAwait(false);
            }

            if (request.EmbedSubtitlesInVideo &&
                LocalMediaConverterService.IsSupportedVideoFile(inputFull) &&
                File.Exists(tempSrt))
            {
                progress?.Report((92, "Embedding subtitles"));
                embeddedVideo = await EmbedSubtitlesLosslesslyAsync(
                    ffmpegPath,
                    inputFull,
                    tempSrt,
                    targetDir,
                    baseName,
                    request.DuplicatePolicy,
                    cancellationToken).ConfigureAwait(false);
            }

            progress?.Report((100, "Done"));
            return new TranscriptionResult(
                Success: true,
                SrtFilePath: finalSrt,
                VttFilePath: finalVtt,
                TxtFilePath: finalTxt,
                EmbeddedVideoPath: embeddedVideo,
                TranscriptText: cleanText,
                UsedCpuFallback: usedCpuFallback);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("AI.Whisper", "Unexpected transcription error", ex);
            return new TranscriptionResult(false, ErrorResourceKey: "AiWhisper_Failed", TechnicalDetails: ex.Message);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private async Task<(int ExitCode, string Stderr)> ExecuteWhisperOnceAsync(
        string whisperExe,
        string modelPath,
        string wavPath,
        string outputPrefix,
        string language,
        bool translateToEnglish,
        bool exportSrt,
        bool exportVtt,
        bool useCpuOnly,
        int threads,
        IProgress<(double Percent, string Status)>? progress,
        CancellationToken cancellationToken)
    {
        var args = BuildWhisperArguments(
            modelPath,
            wavPath,
            outputPrefix,
            language,
            translateToEnglish,
            exportSrt,
            exportVtt,
            useCpuOnly,
            threads);

        var stderrSb = new StringBuilder();
        var exitCode = await _runner.RunStreamingAsync(
            whisperExe,
            args,
            onStdoutLine: line =>
            {
                if (TryParseWhisperProgress(line, out var pct))
                    progress?.Report((15 + pct * 0.75, $"{pct:F0}%"));
            },
            onStderrLine: line =>
            {
                stderrSb.AppendLine(line);
                if (TryParseWhisperProgress(line, out var pct))
                    progress?.Report((15 + pct * 0.75, $"{pct:F0}%"));
            },
            workingDirectory: Path.GetDirectoryName(whisperExe),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return (exitCode, stderrSb.ToString());
    }

    private async Task<string?> EmbedSubtitlesLosslesslyAsync(
        string ffmpegPath,
        string inputVideoPath,
        string srtPath,
        string targetDir,
        string baseName,
        DuplicateFilePolicy policy,
        CancellationToken cancellationToken)
    {
        var srcExt = Path.GetExtension(inputVideoPath).TrimStart('.').ToLowerInvariant();
        var (outExt, subCodec) = srcExt switch
        {
            "mp4" or "m4v" or "mov" => (srcExt, "mov_text"),
            _ => ("mkv", "srt")
        };

        var destPath = ResolveDestinationPath(targetDir, $"{baseName}_subtitled", outExt, policy);
        if (destPath is null)
            return null;

        var tempOut = Path.Combine(targetDir, $".d2u_sub_{Guid.NewGuid():N}.{outExt}");
        try
        {
            var args = BuildFfmpegEmbedSubtitleArguments(inputVideoPath, srtPath, tempOut, subCodec);
            var res = await _runner.RunBufferedAsync(
                ffmpegPath,
                args,
                timeout: TimeSpan.FromMinutes(15),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (res.ExitCode != 0 || !File.Exists(tempOut))
            {
                _logger.Warn("AI.Whisper", $"Subtitle embed failed (exit={res.ExitCode}): {res.StandardError}");
                return null;
            }

            File.Move(tempOut, destPath, overwrite: true);
            return destPath;
        }
        finally
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
        }
    }

    public static IReadOnlyList<string> BuildFfmpegWavArguments(string inputPath, string tempWavPath) =>
    [
        "-y",
        "-hide_banner",
        "-loglevel", "error",
        "-protocol_whitelist", "file,pipe",
        "-i", inputPath,
        "-vn",
        "-ac", "1",
        "-ar", "16000",
        "-c:a", "pcm_s16le",
        tempWavPath
    ];

    public static IReadOnlyList<string> BuildFfmpegEmbedSubtitleArguments(
        string inputVideoPath,
        string srtPath,
        string outputVideoPath,
        string subtitleCodec) =>
    [
        "-y",
        "-hide_banner",
        "-loglevel", "error",
        "-protocol_whitelist", "file,pipe",
        "-i", inputVideoPath,
        "-i", srtPath,
        "-map", "0:v?",
        "-map", "0:a?",
        "-map", "1:0",
        "-c", "copy",
        "-c:s", subtitleCodec,
        outputVideoPath
    ];

    public static IReadOnlyList<string> BuildWhisperArguments(
        string modelPath,
        string wavPath,
        string outputPrefix,
        string language,
        bool translateToEnglish,
        bool exportSrt,
        bool exportVtt,
        bool useCpuOnly,
        int threads)
    {
        var safeLang = FormatSelectionEngine.SanitizeLanguageCode(language);
        if (string.IsNullOrWhiteSpace(safeLang))
            safeLang = "auto";

        var args = new List<string>
        {
            "-m", modelPath,
            "-f", wavPath,
            "-l", safeLang.ToLowerInvariant(),
            "-t", Math.Clamp(threads, 1, 16).ToString(CultureInfo.InvariantCulture),
            "-pp",
            "-of", outputPrefix
        };

        if (exportSrt)
            args.Add("-osrt");
        if (exportVtt)
            args.Add("-ovtt");
        if (translateToEnglish)
            args.Add("-tr");
        if (useCpuOnly)
            args.Add("-ng");

        return args;
    }

    public static bool TryParseWhisperProgress(string? line, out double percent)
    {
        percent = 0;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var m = WhisperProgressRegex().Match(line);
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            percent = Math.Clamp(parsed, 0, 100);
            return true;
        }

        return false;
    }

    public static bool IsGpuFailureOutput(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
            return false;

        return stderr.Contains("vulkan", StringComparison.OrdinalIgnoreCase) ||
               stderr.Contains("cuda", StringComparison.OrdinalIgnoreCase) ||
               stderr.Contains("opencl", StringComparison.OrdinalIgnoreCase) ||
               stderr.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
               stderr.Contains("failed to allocate", StringComparison.OrdinalIgnoreCase) ||
               stderr.Contains("gpu", StringComparison.OrdinalIgnoreCase) && stderr.Contains("error", StringComparison.OrdinalIgnoreCase);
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

    private static async Task AtomicWriteTextAsync(string destinationPath, string content, CancellationToken cancellationToken)
    {
        var temp = destinationPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content ?? string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
                .ConfigureAwait(false);
            File.Move(temp, destinationPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Non-fatal temp cleanup
        }
    }
}
