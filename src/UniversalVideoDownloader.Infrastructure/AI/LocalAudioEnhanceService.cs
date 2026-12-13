using System.Globalization;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.AI;

/// <summary>
/// 100% offline AI voice/podcast noise reduction powered by on-demand SHA-256-verified DeepFilterNet3
/// (MIT/Apache-2.0 standalone native Rust binary, zero Python) + verified local FFmpeg.
/// Always preserves the original file and cleans up all temporary WAV files in finally.
/// </summary>
public sealed class LocalAudioEnhanceService : ILocalAudioEnhanceService
{
    private readonly IOptionalComponentManager _components;
    private readonly DependencyManager _dependencies;
    private readonly ProcessRunner _runner;
    private readonly AiExecutionGate _gate;
    private readonly IDiagnosticsLogger _logger;

    public LocalAudioEnhanceService(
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

    public async Task<AudioEnhanceResult> DenoiseAsync(
        AudioEnhanceRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.InputFilePath) || !File.Exists(request.InputFilePath))
            return new AudioEnhanceResult(false, ErrorResourceKey: "Error_FileNotFound");

        var deepFilterExe = _components.ResolveVerifiedPath(OptionalComponentIds.DeepFilterNetCli);
        if (string.IsNullOrWhiteSpace(deepFilterExe))
        {
            return new AudioEnhanceResult(
                false,
                MissingComponentId: OptionalComponentIds.DeepFilterNetCli,
                ErrorResourceKey: "AiComp_MissingRequired");
        }

        var ffmpegPath = _dependencies.ResolveToolPath("ffmpeg.exe");
        if (!DependencyManager.HasRecordedIntegrity(ffmpegPath))
            return new AudioEnhanceResult(false, ErrorResourceKey: "Error_FfmpegMissing");

        using var _ = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);

        var inputFull = Path.GetFullPath(request.InputFilePath);
        var targetDir = !string.IsNullOrWhiteSpace(request.OutputDirectory) && Directory.Exists(request.OutputDirectory)
            ? Path.GetFullPath(request.OutputDirectory)
            : Path.GetDirectoryName(inputFull)!;
        Directory.CreateDirectory(targetDir);

        var tempDir = Path.Combine(Path.GetTempPath(), $"d2u_df_{Guid.NewGuid():N}");
        var tempOutDir = Path.Combine(tempDir, "out");
        Directory.CreateDirectory(tempOutDir);

        try
        {
            progress?.Report((10, "Preparing 48 kHz WAV"));
            var tempInputWav = Path.Combine(tempDir, "input_48k.wav");
            var wavRes = await _runner.RunBufferedAsync(
                ffmpegPath,
                BuildFfmpegTo48kWavArguments(inputFull, tempInputWav),
                timeout: TimeSpan.FromMinutes(15),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (wavRes.ExitCode != 0 || !File.Exists(tempInputWav))
            {
                _logger.Error("AI.DeepFilter", $"FFmpeg 48kHz prep failed (exit={wavRes.ExitCode}): {wavRes.StandardError}");
                return new AudioEnhanceResult(false, ErrorResourceKey: "AiAudio_Failed", TechnicalDetails: wavRes.StandardError);
            }

            progress?.Report((35, "DeepFilterNet3"));
            var dfArgs = BuildDeepFilterArguments(tempInputWav, tempOutDir, request.AttenuationLimitDb, request.EnablePostFilter);
            var dfRes = await _runner.RunBufferedAsync(
                deepFilterExe,
                dfArgs,
                workingDirectory: tempDir,
                timeout: TimeSpan.FromMinutes(20),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var enhancedWav = Directory.EnumerateFiles(tempOutDir, "*.wav").FirstOrDefault();
            if (dfRes.ExitCode != 0 || string.IsNullOrWhiteSpace(enhancedWav) || !File.Exists(enhancedWav))
            {
                _logger.Error("AI.DeepFilter", $"deep-filter failed (exit={dfRes.ExitCode}): {dfRes.StandardError}");
                return new AudioEnhanceResult(false, ErrorResourceKey: "AiAudio_Failed", TechnicalDetails: dfRes.StandardError);
            }

            var outExt = GetAudioExtension(request.OutputFormat);
            var baseName = FilenameSanitizer.SanitizeSegment(Path.GetFileNameWithoutExtension(inputFull), "audio");
            var finalPath = ResolveDestinationPath(targetDir, $"{baseName}_denoised", outExt, request.DuplicatePolicy);
            if (finalPath is null)
                return new AudioEnhanceResult(false, ErrorResourceKey: "Error_DuplicateFile");

            var tempFinal = Path.Combine(targetDir, $".d2u_df_{Guid.NewGuid():N}.{outExt}");
            try
            {
                progress?.Report((85, "Encoding output"));
                if (request.OutputFormat == AudioFormat.Wav)
                {
                    File.Copy(enhancedWav, tempFinal, overwrite: true);
                }
                else
                {
                    var encArgs = BuildOutputEncodeArguments(enhancedWav, tempFinal, request.OutputFormat);
                    var encRes = await _runner.RunBufferedAsync(
                        ffmpegPath,
                        encArgs,
                        timeout: TimeSpan.FromMinutes(15),
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    if (encRes.ExitCode != 0 || !File.Exists(tempFinal))
                    {
                        _logger.Error("AI.DeepFilter", $"Output encode failed (exit={encRes.ExitCode}): {encRes.StandardError}");
                        return new AudioEnhanceResult(false, ErrorResourceKey: "AiAudio_Failed", TechnicalDetails: encRes.StandardError);
                    }
                }

                File.Move(tempFinal, finalPath, overwrite: true);
                var size = new FileInfo(finalPath).Length;
                progress?.Report((100, "Done"));
                return new AudioEnhanceResult(true, finalPath, size);
            }
            finally
            {
                try { if (File.Exists(tempFinal)) File.Delete(tempFinal); } catch { }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("AI.DeepFilter", "Unexpected DeepFilterNet error", ex);
            return new AudioEnhanceResult(false, ErrorResourceKey: "AiAudio_Failed", TechnicalDetails: ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static IReadOnlyList<string> BuildFfmpegTo48kWavArguments(string inputPath, string tempWavPath) =>
    [
        "-y",
        "-hide_banner",
        "-loglevel", "error",
        "-protocol_whitelist", "file,pipe",
        "-i", inputPath,
        "-vn",
        "-ar", "48000",
        "-c:a", "pcm_s16le",
        tempWavPath
    ];

    public static IReadOnlyList<string> BuildDeepFilterArguments(
        string inputWavPath,
        string outputDir,
        double attenuationLimitDb = 100.0,
        bool enablePostFilter = true)
    {
        var clampedDb = Math.Clamp(attenuationLimitDb, 0.0, 100.0);
        var args = new List<string> { "-D" };
        if (enablePostFilter)
            args.Add("--pf");

        args.Add("-a");
        args.Add(clampedDb.ToString("0.#", CultureInfo.InvariantCulture));
        args.Add("-o");
        args.Add(outputDir);
        args.Add(inputWavPath);
        return args;
    }

    public static IReadOnlyList<string> BuildOutputEncodeArguments(
        string enhancedWavPath,
        string outputPath,
        AudioFormat format)
    {
        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel", "error",
            "-protocol_whitelist", "file,pipe",
            "-i", enhancedWavPath
        };

        switch (format)
        {
            case AudioFormat.Flac:
                args.AddRange(["-c:a", "flac"]);
                break;
            case AudioFormat.Mp3:
                args.AddRange(["-c:a", "libmp3lame", "-b:a", "320k"]);
                break;
            case AudioFormat.M4a:
            case AudioFormat.Aac:
                args.AddRange(["-c:a", "aac", "-b:a", "256k"]);
                break;
            case AudioFormat.Opus:
                args.AddRange(["-c:a", "libopus", "-b:a", "192k"]);
                break;
            case AudioFormat.Ogg:
                args.AddRange(["-c:a", "libvorbis", "-q:a", "6"]);
                break;
            case AudioFormat.Alac:
                args.AddRange(["-c:a", "alac"]);
                break;
            case AudioFormat.Aiff:
                args.AddRange(["-c:a", "pcm_s16be"]);
                break;
            case AudioFormat.Wma:
                args.AddRange(["-c:a", "wmav2", "-b:a", "192k"]);
                break;
            default:
                args.AddRange(["-c:a", "pcm_s16le"]);
                break;
        }

        args.Add(outputPath);
        return args;
    }

    public static string GetAudioExtension(AudioFormat format) => format switch
    {
        AudioFormat.Flac => "flac",
        AudioFormat.Mp3 => "mp3",
        AudioFormat.M4a or AudioFormat.Aac or AudioFormat.Alac => "m4a",
        AudioFormat.Opus => "opus",
        AudioFormat.Ogg => "ogg",
        AudioFormat.Aiff => "aiff",
        AudioFormat.Wma => "wma",
        _ => "wav"
    };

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
