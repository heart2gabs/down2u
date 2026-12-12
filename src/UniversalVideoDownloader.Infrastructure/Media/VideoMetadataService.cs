using System.Text.Json;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.Media;

/// <summary>
/// Reads and writes video container metadata losslessly using FFprobe / FFmpeg (-c copy -metadata ...)
/// without re-encoding video or audio streams. Preserves original file by default unless overwriteOriginal is true.
/// </summary>
public sealed class VideoMetadataService : IVideoMetadataService
{
    private readonly DependencyManager _dependencies;
    private readonly ProcessRunner _runner;
    private readonly IDiagnosticsLogger _logger;

    public VideoMetadataService(
        DependencyManager dependencies,
        ProcessRunner runner,
        IDiagnosticsLogger logger)
    {
        _dependencies = dependencies;
        _runner = runner;
        _logger = logger;
    }

    public async Task<VideoTagMetadata?> ReadTagsAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        var ffprobePath = _dependencies.ResolveToolPath("ffprobe.exe");
        if (!File.Exists(ffprobePath))
            return null;

        var fullPath = Path.GetFullPath(filePath);
        var args = new[]
        {
            "-v", "quiet",
            "-protocol_whitelist", "file,pipe",
            "-print_format", "json",
            "-show_format",
            fullPath
        };

        var res = await _runner.RunBufferedAsync(ffprobePath, args, timeout: TimeSpan.FromSeconds(15), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StandardOutput))
            return null;

        return ParseFfprobeTagsJson(res.StandardOutput);
    }

    public static VideoTagMetadata ParseFfprobeTagsJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("format", out var fmt) ||
                fmt.ValueKind != JsonValueKind.Object ||
                !fmt.TryGetProperty("tags", out var tags) ||
                tags.ValueKind != JsonValueKind.Object)
            {
                return new VideoTagMetadata();
            }

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in tags.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var v = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(v))
                        map[prop.Name] = v;
                }
            }

            map.TryGetValue("title", out var title);
            if (!map.TryGetValue("artist", out var artist))
                map.TryGetValue("author", out artist);
            map.TryGetValue("album", out var album);
            if (!map.TryGetValue("date", out var year))
                map.TryGetValue("year", out year);
            map.TryGetValue("genre", out var genre);
            if (!map.TryGetValue("comment", out var comment))
                map.TryGetValue("description", out comment);

            return new VideoTagMetadata
            {
                Title = title,
                Artist = artist,
                Album = album,
                Year = year,
                Genre = genre,
                Comment = comment
            };
        }
        catch
        {
            return new VideoTagMetadata();
        }
    }

    public async Task<LocalConversionResult> WriteTagsAsync(
        string filePath,
        VideoTagMetadata metadata,
        bool overwriteOriginal = false,
        string? outputDirectory = null,
        DuplicateFilePolicy duplicatePolicy = DuplicateFilePolicy.AutoRename,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new LocalConversionResult(false, null, 0, 0, "Error_MediaUnavailable", "Video file does not exist.");

        var fullInput = Path.GetFullPath(filePath);
        var inputSize = new FileInfo(fullInput).Length;
        var ffmpegPath = _dependencies.ResolveToolPath("ffmpeg.exe");
        if (!File.Exists(ffmpegPath))
            return new LocalConversionResult(false, null, inputSize, 0, "Error_MissingFfmpeg", "Verified FFmpeg binary was not found.");

        var ext = Path.GetExtension(fullInput).TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ext))
            ext = "mp4";

        var targetDir = overwriteOriginal
            ? Path.GetDirectoryName(fullInput)!
            : (!string.IsNullOrWhiteSpace(outputDirectory) ? Path.GetFullPath(outputDirectory) : Path.GetDirectoryName(fullInput)!);
        Directory.CreateDirectory(targetDir);

        string finalPath;
        if (overwriteOriginal)
        {
            finalPath = fullInput;
        }
        else
        {
            var baseName = FilenameSanitizer.SanitizeSegment($"{Path.GetFileNameWithoutExtension(fullInput)}_tagged", "video_tagged", 140);
            var (resolved, skipped) = FilenameSanitizer.ResolveUniqueFilePath(targetDir, baseName, ext, duplicatePolicy);
            if (skipped)
                return new LocalConversionResult(false, resolved, inputSize, 0, "Error_DuplicateFile", "Output file already exists.");
            finalPath = resolved;
        }

        var tempPath = Path.Combine(targetDir, $".d2u_meta_{Guid.NewGuid():N}.{ext}");
        var args = BuildWriteMetadataArguments(fullInput, tempPath, metadata);

        try
        {
            var res = await _runner.RunBufferedAsync(ffmpegPath, args, timeout: TimeSpan.FromMinutes(3), cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (res.ExitCode != 0 || !File.Exists(tempPath) || new FileInfo(tempPath).Length <= 0)
            {
                LocalMediaConverterService.CleanupPartialOutput(tempPath);
                var classified = ErrorClassifier.Classify(res.StandardError);
                return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", classified.SanitizedTechnicalDetails);
            }

            File.Move(tempPath, finalPath, overwrite: overwriteOriginal || duplicatePolicy == DuplicateFilePolicy.Overwrite);
            var outSize = new FileInfo(finalPath).Length;
            _logger.Info("VideoMetadata", $"Updated video container metadata losslessly for {Path.GetFileName(finalPath)}");
            return new LocalConversionResult(true, finalPath, inputSize, outSize);
        }
        catch (OperationCanceledException)
        {
            LocalMediaConverterService.CleanupPartialOutput(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            LocalMediaConverterService.CleanupPartialOutput(tempPath);
            _logger.Error("VideoMetadata", "WriteTagsAsync failed", ex);
            return new LocalConversionResult(false, null, inputSize, 0, "Error_ConversionFailure", ErrorClassifier.SanitizeTechnicalDetails(ex.Message));
        }
    }

    public static IReadOnlyList<string> BuildWriteMetadataArguments(
        string inputPath,
        string outputPath,
        VideoTagMetadata metadata)
    {
        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel", "error",
            "-protocol_whitelist", "file,pipe",
            "-i", inputPath,
            "-map", "0",
            "-c", "copy",
            "-map_metadata", "0"
        };

        AppendMetadataField(args, "title", metadata.Title);
        AppendMetadataField(args, "artist", metadata.Artist);
        AppendMetadataField(args, "album", metadata.Album);
        AppendMetadataField(args, "date", metadata.Year);
        AppendMetadataField(args, "genre", metadata.Genre);
        AppendMetadataField(args, "comment", metadata.Comment);

        var outExt = Path.GetExtension(outputPath).ToLowerInvariant();
        if (outExt is ".mp4" or ".mov" or ".m4v")
            args.AddRange(["-movflags", "+faststart"]);

        args.Add(outputPath);
        return args;
    }

    private static void AppendMetadataField(List<string> args, string key, string? value)
    {
        var clean = string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ').Trim();
        args.Add("-metadata");
        args.Add($"{key}={clean}");
    }
}
