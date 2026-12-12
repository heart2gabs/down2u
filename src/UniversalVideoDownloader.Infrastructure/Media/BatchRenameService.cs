using ImageMagick;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Media;

/// <summary>
/// Batch file renamer with metadata extraction ({width}x{height}, {artist}, {album}, {date}),
/// collision-free two-phase atomic rename execution, and full Undo of the last completed batch.
/// </summary>
public sealed class BatchRenameService : IBatchRenameService
{
    private readonly IAudioMetadataService _audioMetadata;
    private readonly IDiagnosticsLogger _logger;
    private readonly object _undoLock = new();
    private List<(string OldPath, string NewPath)>? _lastBatchMoves;

    public bool CanUndo
    {
        get
        {
            lock (_undoLock)
                return _lastBatchMoves is { Count: > 0 };
        }
    }

    public BatchRenameService(IAudioMetadataService audioMetadata, IDiagnosticsLogger logger)
    {
        _audioMetadata = audioMetadata;
        _logger = logger;
    }

    public Task<IReadOnlyList<BatchRenamePreviewItem>> BuildPreviewAsync(
        IReadOnlyList<string> filePaths,
        BatchRenameOptions options,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<BatchRenamePreviewItem>>(() =>
        {
            if (filePaths is null || filePaths.Count == 0)
                return [];

            var needsDimensions = options.Pattern.Contains("{width}", StringComparison.OrdinalIgnoreCase) ||
                                  options.Pattern.Contains("{height}", StringComparison.OrdinalIgnoreCase) ||
                                  options.Pattern.Contains("{width}x{height}", StringComparison.OrdinalIgnoreCase);
            var needsAudioTags = options.Pattern.Contains("{artist}", StringComparison.OrdinalIgnoreCase) ||
                                 options.Pattern.Contains("{album}", StringComparison.OrdinalIgnoreCase);

            var metadataItems = new List<BatchRenameFileMetadata>(filePaths.Count);
            foreach (var rawPath in filePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath))
                    continue;

                var full = Path.GetFullPath(rawPath);
                var fi = new FileInfo(full);
                int? width = null;
                int? height = null;
                string? artist = null;
                string? album = null;

                if (needsDimensions && LocalMediaConverterService.IsSupportedImageFile(full))
                {
                    try
                    {
                        using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                        var info = new MagickImageInfo(fs);
                        if (info.Width > 0 && info.Height > 0)
                        {
                            width = (int)info.Width;
                            height = (int)info.Height;
                        }
                    }
                    catch
                    {
                        // Ignore unreadable image dimensions
                    }
                }

                if (needsAudioTags && _audioMetadata.SupportsTagging(full))
                {
                    var tags = _audioMetadata.ReadTags(full);
                    artist = tags?.Artist;
                    album = tags?.Album;
                }

                metadataItems.Add(new BatchRenameFileMetadata(full, fi.LastWriteTime, width, height, artist, album));
            }

            return BatchRenameEngine.ComputePreview(metadataItems, options, File.Exists);
        }, cancellationToken);
    }

    public Task<BatchRenameExecutionResult> ExecuteAsync(
        IReadOnlyList<BatchRenamePreviewItem> previewItems,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (previewItems is null || previewItems.Count == 0)
                return new BatchRenameExecutionResult(true, 0, 0, []);

            if (previewItems.Any(i => i.HasConflict || !string.IsNullOrWhiteSpace(i.ErrorCode)))
            {
                return new BatchRenameExecutionResult(
                    false,
                    0,
                    previewItems.Count,
                    [],
                    "Resolve naming conflicts or invalid rules before renaming.");
            }

            var toMove = previewItems
                .Where(i => i.HasChanged && File.Exists(i.OriginalPath))
                .ToList();

            var skippedCount = previewItems.Count - toMove.Count;
            if (toMove.Count == 0)
                return new BatchRenameExecutionResult(true, 0, skippedCount, []);

            return ExecuteTwoPhaseMoves(toMove.Select(i => (i.OriginalPath, i.ProposedPath)).ToList(), skippedCount, recordForUndo: true, cancellationToken);
        }, cancellationToken);
    }

    public Task<BatchRenameExecutionResult> UndoLastBatchAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            List<(string OldPath, string NewPath)>? snapshot;
            lock (_undoLock)
            {
                if (_lastBatchMoves is null || _lastBatchMoves.Count == 0)
                    return new BatchRenameExecutionResult(false, 0, 0, [], "No recent rename batch to undo.");
                snapshot = _lastBatchMoves.ToList();
            }

            // Reverse moves: NewPath -> OldPath
            var reverseMoves = snapshot
                .Select(m => (Source: m.NewPath, Target: m.OldPath))
                .Where(m => File.Exists(m.Source))
                .ToList();

            if (reverseMoves.Count == 0)
            {
                lock (_undoLock) _lastBatchMoves = null;
                return new BatchRenameExecutionResult(false, 0, snapshot.Count, [], "Renamed files could no longer be found to undo.");
            }

            // Ensure no external file took over an original target path
            var reverseSourceSet = new HashSet<string>(reverseMoves.Select(m => m.Source), StringComparer.OrdinalIgnoreCase);
            foreach (var move in reverseMoves)
            {
                if (!string.Equals(move.Source, move.Target, StringComparison.OrdinalIgnoreCase) &&
                    !reverseSourceSet.Contains(move.Target) &&
                    File.Exists(move.Target))
                {
                    return new BatchRenameExecutionResult(
                        false,
                        0,
                        reverseMoves.Count,
                        [],
                        $"Cannot undo because '{Path.GetFileName(move.Target)}' already exists.");
                }
            }

            var result = ExecuteTwoPhaseMoves(reverseMoves, snapshot.Count - reverseMoves.Count, recordForUndo: false, cancellationToken);
            if (result.Success)
            {
                lock (_undoLock) _lastBatchMoves = null;
                _logger.Info("BatchRename", $"Undid batch rename ({result.RenamedCount} file(s) restored).");
            }
            return result;
        }, cancellationToken);
    }

    private BatchRenameExecutionResult ExecuteTwoPhaseMoves(
        List<(string Source, string Target)> moves,
        int skippedCount,
        bool recordForUndo,
        CancellationToken cancellationToken)
    {
        var staged = new List<(string Original, string Temp, string Final)>(moves.Count);
        var finalized = new List<(string OldPath, string NewPath)>(moves.Count);

        try
        {
            // Phase 1: Move all sources to unique temporary siblings in their own directories
            // This cleanly handles swap renames (A->B, B->A), index shifts (01->02, 02->03), and case-only Windows renames.
            foreach (var (source, target) in moves)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dir = Path.GetDirectoryName(source)!;
                var temp = Path.Combine(dir, $".d2u_ren_{Guid.NewGuid():N}{Path.GetExtension(source)}");
                File.Move(source, temp, overwrite: false);
                staged.Add((source, temp, target));
            }

            // Phase 2: Move all staged temps to their final destinations
            foreach (var item in staged)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(item.Temp, item.Final, overwrite: false);
                finalized.Add((item.Original, item.Final));
            }

            if (recordForUndo && finalized.Count > 0)
            {
                lock (_undoLock)
                    _lastBatchMoves = finalized;
                _logger.Info("BatchRename", $"Renamed {finalized.Count} file(s) in batch.");
            }

            return new BatchRenameExecutionResult(true, finalized.Count, skippedCount, finalized);
        }
        catch (Exception ex)
        {
            // Best-effort full rollback of any already-moved files
            for (var i = finalized.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (File.Exists(finalized[i].NewPath) && !File.Exists(finalized[i].OldPath))
                        File.Move(finalized[i].NewPath, finalized[i].OldPath, overwrite: false);
                }
                catch { }
            }
            for (var i = staged.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (File.Exists(staged[i].Temp) && !File.Exists(staged[i].Original))
                        File.Move(staged[i].Temp, staged[i].Original, overwrite: false);
                }
                catch { }
            }

            _logger.Error("BatchRename", "Batch rename failed and was rolled back", ex);
            return new BatchRenameExecutionResult(false, 0, moves.Count + skippedCount, [], ErrorClassifier.SanitizeTechnicalDetails(ex.Message));
        }
    }
}
