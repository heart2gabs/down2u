using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Infrastructure.Storage;

public static class StorageMaintenanceService
{
    public static DriveFreeSpaceInfo? GetDriveFreeSpace(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return null;

        try
        {
            var full = Path.GetFullPath(directoryPath.Trim());
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root))
                return null;

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return null;

            var name = root.TrimEnd('\\', '/');
            return new DriveFreeSpaceInfo(drive.AvailableFreeSpace, drive.TotalSize, name);
        }
        catch
        {
            return null;
        }
    }

    public static CacheUsageInfo CalculateCacheUsage(AppPaths paths, string? activeLogFilePath = null)
    {
        long thumbBytes = 0;
        long oldLogBytes = 0;
        long tempBytes = 0;
        int fileCount = 0;

        if (Directory.Exists(paths.ThumbnailCacheDirectory))
        {
            foreach (var file in SafeEnumerateFiles(paths.ThumbnailCacheDirectory))
            {
                thumbBytes += SafeFileLength(file);
                fileCount++;
            }
        }

        var todayLogName = !string.IsNullOrWhiteSpace(activeLogFilePath)
            ? Path.GetFileName(activeLogFilePath)
            : $"uvd-{DateTime.Now:yyyy-MM-dd}.log";

        if (Directory.Exists(paths.LogsDirectory))
        {
            foreach (var file in SafeEnumerateFiles(paths.LogsDirectory))
            {
                var name = Path.GetFileName(file);
                if (name.Equals(todayLogName, StringComparison.OrdinalIgnoreCase))
                    continue;

                oldLogBytes += SafeFileLength(file);
                fileCount++;
            }
        }

        if (Directory.Exists(paths.DataDirectory))
        {
            foreach (var file in SafeEnumerateFiles(paths.DataDirectory))
            {
                if (IsTempCacheFile(file))
                {
                    tempBytes += SafeFileLength(file);
                    fileCount++;
                }
            }
        }

        foreach (var updateDir in SafeEnumerateTempUpdateDirs())
        {
            foreach (var file in SafeEnumerateFiles(updateDir, SearchOption.AllDirectories))
            {
                tempBytes += SafeFileLength(file);
                fileCount++;
            }
        }

        return new CacheUsageInfo(
            TotalBytes: thumbBytes + oldLogBytes + tempBytes,
            FileCount: fileCount,
            ThumbnailBytes: thumbBytes,
            OldLogBytes: oldLogBytes,
            TempBytes: tempBytes);
    }

    public static Task<(int DeletedFiles, long FreedBytes)> ClearCacheAsync(
        AppPaths paths,
        string? activeLogFilePath = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            int deleted = 0;
            long freed = 0;

            void TryDeleteFile(string path)
            {
                try
                {
                    var len = SafeFileLength(path);
                    File.Delete(path);
                    deleted++;
                    freed += len;
                }
                catch
                {
                    // Skip files currently locked by UI/OS
                }
            }

            if (Directory.Exists(paths.ThumbnailCacheDirectory))
            {
                foreach (var file in SafeEnumerateFiles(paths.ThumbnailCacheDirectory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    TryDeleteFile(file);
                }
            }

            var todayLogName = !string.IsNullOrWhiteSpace(activeLogFilePath)
                ? Path.GetFileName(activeLogFilePath)
                : $"uvd-{DateTime.Now:yyyy-MM-dd}.log";

            if (Directory.Exists(paths.LogsDirectory))
            {
                foreach (var file in SafeEnumerateFiles(paths.LogsDirectory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Path.GetFileName(file).Equals(todayLogName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    TryDeleteFile(file);
                }
            }

            if (Directory.Exists(paths.DataDirectory))
            {
                foreach (var file in SafeEnumerateFiles(paths.DataDirectory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsTempCacheFile(file))
                        TryDeleteFile(file);
                }
            }

            foreach (var updateDir in SafeEnumerateTempUpdateDirs())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    foreach (var file in SafeEnumerateFiles(updateDir, SearchOption.AllDirectories))
                    {
                        TryDeleteFile(file);
                    }
                    Directory.Delete(updateDir, recursive: true);
                }
                catch
                {
                    // Ignore active/locked temp directories
                }
            }

            return (deleted, freed);
        }, cancellationToken);
    }

    private static bool IsTempCacheFile(string filePath)
    {
        var name = Path.GetFileName(filePath);
        return name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith(".d2u_tmp_", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith(".d2u_concat_", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> SafeEnumerateTempUpdateDirs()
    {
        try
        {
            var tempRoot = Path.GetTempPath();
            if (!Directory.Exists(tempRoot))
                return [];

            return Directory.EnumerateDirectories(tempRoot, "down2u_update_*")
                .Where(d =>
                {
                    try { return Directory.GetLastWriteTimeUtc(d) < DateTime.UtcNow.AddMinutes(-15); }
                    catch { return false; }
                })
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string directory, SearchOption option = SearchOption.TopDirectoryOnly)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*", option).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }
}
