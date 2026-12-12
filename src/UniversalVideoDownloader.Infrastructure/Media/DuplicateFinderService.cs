using System.Numerics;
using System.Security.Cryptography;
using ImageMagick;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Infrastructure.Media;

/// <summary>
/// Offline local duplicate file finder supporting:
/// 1) Exact duplicates: Size pre-filter -> 64 KB head+tail partial hash -> full streaming SHA-256 (zero false positives).
/// 2) Similar images: 64-bit perceptual difference hash (dHash) via Magick.NET with configurable similarity threshold.
/// </summary>
public sealed class DuplicateFinderService : IDuplicateFinderService
{
    private const int PartialHashWindowBytes = 64 * 1024;
    private const int MaxFilesToScan = 200_000;

    private readonly IDiagnosticsLogger _logger;

    public DuplicateFinderService(IDiagnosticsLogger logger)
    {
        _logger = logger;
        LocalImageProcessingService.EnsureResourceLimitsConfigured();
    }

    public Task<DuplicateScanResult> ScanAsync(
        IReadOnlyList<string> folders,
        DuplicateScanMode mode,
        bool includeSubfolders = true,
        double similarityThresholdPercent = 90.0,
        IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var validFolders = (folders ?? [])
                .Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (validFolders.Count == 0)
                return new DuplicateScanResult(mode, 0, [], 0);

            progress?.Report(new DuplicateScanProgress("Enumerating", 0, 0, 0));
            var allFiles = EnumerateCandidateFiles(validFolders, mode, includeSubfolders, cancellationToken);
            if (allFiles.Count < 2)
                return new DuplicateScanResult(mode, allFiles.Count, [], 0);

            return mode == DuplicateScanMode.SimilarImages
                ? ScanSimilarImages(allFiles, similarityThresholdPercent, progress, cancellationToken)
                : ScanExactDuplicates(allFiles, progress, cancellationToken);
        }, cancellationToken);
    }

    private static List<FileInfo> EnumerateCandidateFiles(
        List<string> folders,
        DuplicateScanMode mode,
        bool includeSubfolders,
        CancellationToken cancellationToken)
    {
        var results = new List<FileInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = includeSubfolders,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
        };

        foreach (var root in folders)
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(root, "*", enumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (results.Count >= MaxFilesToScan)
                        return results;

                    if (mode == DuplicateScanMode.SimilarImages && !LocalMediaConverterService.IsSupportedImageFile(path))
                        continue;

                    if (!seen.Add(path))
                        continue;

                    try
                    {
                        var fi = new FileInfo(path);
                        if (fi.Exists && fi.Length > 0)
                            results.Add(fi);
                    }
                    catch
                    {
                        // Skip files removed or locked mid-enumeration
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Skip inaccessible root folders gracefully
            }
        }

        return results;
    }

    private DuplicateScanResult ScanExactDuplicates(
        List<FileInfo> allFiles,
        IProgress<DuplicateScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        // Stage 1: Group by exact file size (instant O(N) elimination of unique files)
        var sizeGroups = allFiles
            .GroupBy(f => f.Length)
            .Where(g => g.Count() > 1)
            .ToList();

        var candidates = sizeGroups.SelectMany(g => g).ToList();
        var totalToHash = candidates.Count;
        var processed = 0;

        progress?.Report(new DuplicateScanProgress("PartialHash", 0, totalToHash, 0));

        // Stage 2: Fast partial hash (first 64 KB + last 64 KB) for files larger than 128 KB
        var partialBuckets = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
        foreach (var group in sizeGroups)
        {
            foreach (var fi in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? key;
                if (fi.Length <= PartialHashWindowBytes * 2)
                {
                    key = $"{fi.Length}:full";
                }
                else
                {
                    var partialHash = ComputePartialSha256(fi.FullName, fi.Length);
                    if (partialHash is null) continue;
                    key = $"{fi.Length}:{partialHash}";
                }

                if (!partialBuckets.TryGetValue(key, out var list))
                {
                    list = [];
                    partialBuckets[key] = list;
                }
                list.Add(fi);

                processed++;
                if (processed % 25 == 0 || processed == totalToHash)
                    progress?.Report(new DuplicateScanProgress("PartialHash", processed, totalToHash, 0));
            }
        }

        // Stage 3: Full streaming SHA-256 verification (zero false positives)
        var fullCandidates = partialBuckets.Values.Where(l => l.Count > 1).SelectMany(l => l).ToList();
        var fullTotal = fullCandidates.Count;
        var fullDone = 0;
        var shaBuckets = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);

        progress?.Report(new DuplicateScanProgress("FullHash", 0, fullTotal, 0));

        foreach (var fi in fullCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = ComputeFullSha256(fi.FullName, cancellationToken);
            if (hash is not null)
            {
                if (!shaBuckets.TryGetValue(hash, out var list))
                {
                    list = [];
                    shaBuckets[hash] = list;
                }
                list.Add(fi);
            }

            fullDone++;
            if (fullDone % 10 == 0 || fullDone == fullTotal)
                progress?.Report(new DuplicateScanProgress("FullHash", fullDone, fullTotal, shaBuckets.Values.Count(v => v.Count > 1)));
        }

        var groups = shaBuckets
            .Where(kv => kv.Value.Count > 1)
            .Select(kv =>
            {
                var items = kv.Value
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Select(f => new DuplicateFileItem(
                        f.FullName,
                        f.Name,
                        f.DirectoryName ?? string.Empty,
                        f.Length,
                        f.LastWriteTimeUtc,
                        SimilarityPercent: 100.0))
                    .ToList();
                return new DuplicateGroup(kv.Key[..16], DuplicateScanMode.ExactHash, 100.0, items);
            })
            .OrderByDescending(g => g.ReclaimableBytes)
            .ToList();

        var reclaimable = groups.Sum(g => g.ReclaimableBytes);
        _logger.Info("DuplicateFinder", $"Exact scan finished: {allFiles.Count} file(s), {groups.Count} duplicate group(s).");
        return new DuplicateScanResult(DuplicateScanMode.ExactHash, allFiles.Count, groups, reclaimable);
    }

    private DuplicateScanResult ScanSimilarImages(
        List<FileInfo> imageFiles,
        double similarityThresholdPercent,
        IProgress<DuplicateScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var clampedSim = Math.Clamp(similarityThresholdPercent, 70.0, 100.0);
        var maxHammingDistance = (int)Math.Floor((100.0 - clampedSim) / 100.0 * 64.0);

        var hashed = new List<(FileInfo File, ulong DHash, int Width, int Height)>(imageFiles.Count);
        var total = imageFiles.Count;

        progress?.Report(new DuplicateScanProgress("PerceptualHash", 0, total, 0));

        for (var i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fi = imageFiles[i];
            if (TryComputeImageDHash(fi.FullName, out var dhash, out var width, out var height))
            {
                hashed.Add((fi, dhash, width, height));
            }

            if ((i + 1) % 10 == 0 || i + 1 == total)
                progress?.Report(new DuplicateScanProgress("PerceptualHash", i + 1, total, 0));
        }

        if (hashed.Count < 2)
            return new DuplicateScanResult(DuplicateScanMode.SimilarImages, total, [], 0);

        // Union-Find clustering of images within maxHammingDistance
        var n = hashed.Count;
        var parent = new int[n];
        for (var i = 0; i < n; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb)
                parent[rb] = ra;
        }

        var bestSim = new double[n];
        Array.Fill(bestSim, 0.0);

        progress?.Report(new DuplicateScanProgress("Comparing", 0, n, 0));
        for (var i = 0; i < n; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hi = hashed[i].DHash;
            for (var j = i + 1; j < n; j++)
            {
                var dist = BitOperations.PopCount(hi ^ hashed[j].DHash);
                if (dist <= maxHammingDistance)
                {
                    Union(i, j);
                    var sim = Math.Round((64 - dist) / 64.0 * 100.0, 1);
                    if (sim > bestSim[i]) bestSim[i] = sim;
                    if (sim > bestSim[j]) bestSim[j] = sim;
                }
            }

            if ((i + 1) % 50 == 0 || i + 1 == n)
                progress?.Report(new DuplicateScanProgress("Comparing", i + 1, n, 0));
        }

        var clusters = new Dictionary<int, List<int>>();
        for (var i = 0; i < n; i++)
        {
            var root = Find(i);
            if (!clusters.TryGetValue(root, out var list))
            {
                list = [];
                clusters[root] = list;
            }
            list.Add(i);
        }

        var groups = new List<DuplicateGroup>();
        var groupIdx = 1;
        foreach (var cluster in clusters.Values.Where(c => c.Count > 1))
        {
            var items = cluster
                .Select(idx =>
                {
                    var entry = hashed[idx];
                    return new DuplicateFileItem(
                        entry.File.FullName,
                        entry.File.Name,
                        entry.File.DirectoryName ?? string.Empty,
                        entry.File.Length,
                        entry.File.LastWriteTimeUtc,
                        entry.Width,
                        entry.Height,
                        bestSim[idx] > 0 ? bestSim[idx] : 100.0);
                })
                .OrderByDescending(item => (long)(item.Width ?? 0) * (item.Height ?? 0))
                .ThenByDescending(item => item.FileSizeBytes)
                .ToList();

            var avgSim = Math.Round(items.Average(x => x.SimilarityPercent), 1);
            groups.Add(new DuplicateGroup($"img-{groupIdx++:D4}", DuplicateScanMode.SimilarImages, avgSim, items));
        }

        groups = groups.OrderByDescending(g => g.ReclaimableBytes).ToList();
        var reclaimable = groups.Sum(g => g.ReclaimableBytes);
        _logger.Info("DuplicateFinder", $"Similar image scan finished: {total} image(s), {groups.Count} similar group(s) at >={clampedSim:F0}%.");
        return new DuplicateScanResult(DuplicateScanMode.SimilarImages, total, groups, reclaimable);
    }

    public static bool TryComputeImageDHash(string filePath, out ulong dhash, out int width, out int height)
    {
        dhash = 0;
        width = 0;
        height = 0;

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.SequentialScan);
            using var image = new MagickImage(stream);
            width = (int)image.Width;
            height = (int)image.Height;
            if (width <= 0 || height <= 0)
                return false;

            // Classic 64-bit horizontal gradient dHash: 9x8 grayscale -> 8x8 bit comparisons
            image.ColorSpace = ColorSpace.Gray;
            image.Resize(new MagickGeometry(9, 8) { IgnoreAspectRatio = true });
            using var pixels = image.GetPixelsUnsafe();

            ulong hash = 0;
            var bit = 0;
            for (var y = 0; y < 8; y++)
            {
                for (var x = 0; x < 8; x++)
                {
                    var left = pixels.GetPixel(x, y).GetChannel(0);
                    var right = pixels.GetPixel(x + 1, y).GetChannel(0);
                    if (left > right)
                        hash |= 1UL << bit;
                    bit++;
                }
            }

            dhash = hash;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static double ComputeSimilarityPercent(ulong hashA, ulong hashB)
    {
        var dist = BitOperations.PopCount(hashA ^ hashB);
        return Math.Round((64 - dist) / 64.0 * 100.0, 1);
    }

    private static string? ComputePartialSha256(string filePath, long length)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[PartialHashWindowBytes];

            var readHead = fs.Read(buffer, 0, buffer.Length);
            if (readHead > 0)
                sha.AppendData(buffer, 0, readHead);

            if (length > PartialHashWindowBytes)
            {
                fs.Seek(Math.Max(0, length - PartialHashWindowBytes), SeekOrigin.Begin);
                var readTail = fs.Read(buffer, 0, buffer.Length);
                if (readTail > 0)
                    sha.AppendData(buffer, 0, readTail);
            }

            return Convert.ToHexString(sha.GetHashAndReset());
        }
        catch
        {
            return null;
        }
    }

    private static string? ComputeFullSha256(string filePath, CancellationToken cancellationToken)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            int bytesRead;
            while ((bytesRead = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, bytesRead);
            }
            return Convert.ToHexString(sha.GetHashAndReset());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
