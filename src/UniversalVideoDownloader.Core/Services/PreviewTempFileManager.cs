namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Manages the separate lifecycles of a floating preview's temporary drag-out copy and its definitive
/// user-saved file, while ensuring the temporary file extension always matches the actual encoded image
/// byte signature (BUG-027, BUG-028).
/// </summary>
public sealed class PreviewFileState
{
    private static readonly string DefaultTempDragDirectory = Path.Combine(Path.GetTempPath(), "down2u_drag");
    private int _cleanupScheduled;

    private PreviewFileState(string? savedFilePath, string? ownedTempFilePath, string? tempFileExtension)
    {
        SavedFilePath = string.IsNullOrWhiteSpace(savedFilePath) ? null : savedFilePath;
        OwnedTempFilePath = string.IsNullOrWhiteSpace(ownedTempFilePath) ? null : ownedTempFilePath;
        TempFileExtension = tempFileExtension;
    }

    /// <summary>
    /// Immutable path to the temporary drag-out file created and owned by this preview instance.
    /// Never cleared when <see cref="SetSavedPath"/> is called, guaranteeing cleanup on save/close (BUG-027).
    /// </summary>
    public string? OwnedTempFilePath { get; }

    /// <summary>
    /// Normalized extension (<c>png</c>, <c>jpg</c>, or <c>webp</c>) matching the actual encoded bytes of
    /// <see cref="OwnedTempFilePath"/>, or <c>null</c> if no temporary file was created.
    /// </summary>
    public string? TempFileExtension { get; }

    /// <summary>
    /// Definitive user-saved file path (either provided at preview creation or updated via <see cref="SetSavedPath"/>).
    /// </summary>
    public string? SavedFilePath { get; private set; }

    /// <summary>
    /// Active file path exposed for clipboard/drag-out/open-folder operations: prefers <see cref="SavedFilePath"/>
    /// once saved, falling back to <see cref="OwnedTempFilePath"/> while unsaved.
    /// </summary>
    public string? ActiveFilePath => !string.IsNullOrWhiteSpace(SavedFilePath) ? SavedFilePath : OwnedTempFilePath;

    public bool HasDefinitiveSavedFile => !string.IsNullOrWhiteSpace(SavedFilePath);

    public bool IsUsingTempDragFile => !HasDefinitiveSavedFile && !string.IsNullOrWhiteSpace(OwnedTempFilePath);

    /// <summary>
    /// Detects the actual capture image format from magic byte signatures.
    /// Maps only known capture image formats (<c>png</c>, <c>jpg</c>, <c>webp</c>).
    /// </summary>
    public static string? DetectCaptureImageExtension(ReadOnlySpan<byte> encodedBytes)
    {
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (encodedBytes.Length >= 8 &&
            encodedBytes[0] == 0x89 &&
            encodedBytes[1] == 0x50 &&
            encodedBytes[2] == 0x4E &&
            encodedBytes[3] == 0x47 &&
            encodedBytes[4] == 0x0D &&
            encodedBytes[5] == 0x0A &&
            encodedBytes[6] == 0x1A &&
            encodedBytes[7] == 0x0A)
        {
            return "png";
        }

        // JPEG: FF D8 FF
        if (encodedBytes.Length >= 3 &&
            encodedBytes[0] == 0xFF &&
            encodedBytes[1] == 0xD8 &&
            encodedBytes[2] == 0xFF)
        {
            return "jpg";
        }

        // WebP: RIFF....WEBP
        if (encodedBytes.Length >= 12 &&
            encodedBytes[0] == (byte)'R' &&
            encodedBytes[1] == (byte)'I' &&
            encodedBytes[2] == (byte)'F' &&
            encodedBytes[3] == (byte)'F' &&
            encodedBytes[8] == (byte)'W' &&
            encodedBytes[9] == (byte)'E' &&
            encodedBytes[10] == (byte)'B' &&
            encodedBytes[11] == (byte)'P')
        {
            return "webp";
        }

        return null;
    }

    public static string? NormalizeKnownCaptureExtension(string? rawExtension)
    {
        if (string.IsNullOrWhiteSpace(rawExtension))
            return null;

        return rawExtension.Trim().TrimStart('.').ToLowerInvariant() switch
        {
            "png" => "png",
            "jpg" or "jpeg" => "jpg",
            "webp" => "webp",
            _ => null
        };
    }

    /// <summary>
    /// Resolves the safe file extension for temporary preview drag-out bytes.
    /// Always trusts the verified byte signature over any caller hint so JPEG/WebP bytes are never
    /// disguised with a <c>.png</c> extension (BUG-028).
    /// </summary>
    public static string? ResolveTempDragExtension(ReadOnlySpan<byte> encodedBytes, string? declaredExtension = null)
    {
        var detected = DetectCaptureImageExtension(encodedBytes);
        if (!string.IsNullOrWhiteSpace(detected))
            return detected;

        // Never assign a capture image extension to unrecognized/corrupt bytes
        _ = NormalizeKnownCaptureExtension(declaredExtension);
        return null;
    }

    public static PreviewFileState Create(
        string? savedFilePath,
        byte[]? fallbackDragBytes,
        string? declaredExtension = null,
        string? tempDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(savedFilePath) && File.Exists(savedFilePath))
        {
            return new PreviewFileState(savedFilePath, ownedTempFilePath: null, tempFileExtension: null);
        }

        if (fallbackDragBytes is { Length: > 0 })
        {
            var ext = ResolveTempDragExtension(fallbackDragBytes, declaredExtension);
            if (!string.IsNullOrWhiteSpace(ext))
            {
                try
                {
                    var dragDir = string.IsNullOrWhiteSpace(tempDirectory) ? DefaultTempDragDirectory : tempDirectory;
                    Directory.CreateDirectory(dragDir);
                    var uniqueName = $"capture_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}"[..36] + $".{ext}";
                    var tempPath = Path.Combine(dragDir, uniqueName);
                    File.WriteAllBytes(tempPath, fallbackDragBytes);
                    return new PreviewFileState(savedFilePath: null, ownedTempFilePath: tempPath, tempFileExtension: ext);
                }
                catch
                {
                    // Non-fatal if temp directory is unavailable
                }
            }
        }

        return new PreviewFileState(savedFilePath: null, ownedTempFilePath: null, tempFileExtension: null);
    }

    /// <summary>
    /// Records the definitive saved file path without relinquishing ownership of <see cref="OwnedTempFilePath"/>.
    /// </summary>
    public void SetSavedPath(string savedPath)
    {
        if (string.IsNullOrWhiteSpace(savedPath))
            return;

        SavedFilePath = savedPath;
    }

    /// <summary>
    /// Schedules or awaits idempotent deletion of <see cref="OwnedTempFilePath"/> only, preserving
    /// <see cref="SavedFilePath"/> unconditionally (BUG-027).
    /// </summary>
    public Task CleanupOwnedTempFileAsync(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(OwnedTempFilePath))
            return Task.CompletedTask;

        if (Interlocked.Exchange(ref _cleanupScheduled, 1) != 0)
            return Task.CompletedTask;

        var tempToDelete = OwnedTempFilePath;
        return Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Still attempt safe temp deletion if cancelled during shutdown
            }

            DeleteOwnedTempSafely(tempToDelete);
        }, CancellationToken.None);
    }

    private void DeleteOwnedTempSafely(string tempPath)
    {
        try
        {
            // Defense in depth: never delete the definitive user-saved destination
            if (!string.IsNullOrWhiteSpace(SavedFilePath) && PathsEqual(tempPath, SavedFilePath))
                return;

            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
        catch
        {
            // Non-fatal if locked by an external target app
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd('\\', '/'),
                Path.GetFullPath(right).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }
}
