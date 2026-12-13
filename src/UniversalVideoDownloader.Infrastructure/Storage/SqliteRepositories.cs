using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Storage;

public sealed class SqliteConnectionFactory
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private volatile bool _walInitialized;

    public SqliteConnectionFactory(AppPaths paths)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(paths.DatabaseFilePath)!);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabaseFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // Default cache mode is strongly recommended with WAL to prevent SQLITE_LOCKED under concurrency (P2-10)
            Cache = SqliteCacheMode.Default
        };
        _connectionString = builder.ToString();
    }

    /// <summary>
    /// Opens a SQLite connection on a thread-pool worker so calling code (including WPF Dispatcher)
    /// is never synchronously blocked by SQLite open/pragma/busy_timeout I/O (BUG-024).
    /// </summary>
    public Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => OpenCoreAsync(cancellationToken), cancellationToken);

    /// <summary>
    /// Executes a SQLite write operation on a background thread with bounded in-process write concurrency
    /// so UI threads never block even when another connection holds a SQLite transaction lock (BUG-024).
    /// </summary>
    public Task RunWriteAsync(Func<SqliteConnection, Task> operation, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var conn = await OpenCoreAsync(cancellationToken).ConfigureAwait(false);
                await operation(conn).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }, cancellationToken);

    public Task<T> RunWriteAsync<T>(Func<SqliteConnection, Task<T>> operation, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var conn = await OpenCoreAsync(cancellationToken).ConfigureAwait(false);
                return await operation(conn).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }, cancellationToken);

    private async Task<SqliteConnection> OpenCoreAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var pragma = conn.CreateCommand();
        if (!_walInitialized)
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _walInitialized = true;
        }
        else
        {
            pragma.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        return conn;
    }
}

public sealed class SqliteHistoryRepository : IHistoryRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteHistoryRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS DownloadHistory (
                Id TEXT PRIMARY KEY,
                Url TEXT NOT NULL,
                MediaId TEXT,
                NormalizedUrl TEXT,
                Title TEXT NOT NULL,
                Author TEXT NOT NULL DEFAULT '',
                PlatformId TEXT NOT NULL,
                PlatformName TEXT NOT NULL,
                ThumbnailPath TEXT,
                FilePath TEXT NOT NULL,
                FileSizeBytes INTEGER NOT NULL DEFAULT 0,
                Format TEXT NOT NULL DEFAULT '',
                Resolution TEXT NOT NULL DEFAULT '',
                DurationSeconds INTEGER,
                DownloadedAtUtc TEXT NOT NULL,
                MediaKind TEXT NOT NULL DEFAULT 'Video',
                OperationType TEXT NOT NULL DEFAULT 'Download',
                CollectionGroupId TEXT,
                CaptureKind TEXT,
                IsFavorite INTEGER NOT NULL DEFAULT 0,
                OcrText TEXT
            );
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_Date ON DownloadHistory(DownloadedAtUtc DESC);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_Platform ON DownloadHistory(PlatformId);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_Url ON DownloadHistory(Url);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Safe idempotent migrations for v1.x / v2.0.x databases
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var infoCmd = conn.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(DownloadHistory);";
            await using var reader = await infoCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                columns.Add(reader.GetString(1));
        }

        if (!columns.Contains("MediaId"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadHistory ADD COLUMN MediaId TEXT;";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("NormalizedUrl"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadHistory ADD COLUMN NormalizedUrl TEXT;";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var migratedMediaKind = false;
        if (!columns.Contains("MediaKind"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadHistory ADD COLUMN MediaKind TEXT NOT NULL DEFAULT 'Video';";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            migratedMediaKind = true;
        }

        if (!columns.Contains("OperationType"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadHistory ADD COLUMN OperationType TEXT NOT NULL DEFAULT 'Download';";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("CollectionGroupId"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadHistory ADD COLUMN CollectionGroupId TEXT;";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("CaptureKind"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadHistory ADD COLUMN CaptureKind TEXT;";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("IsFavorite"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadHistory ADD COLUMN IsFavorite INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("OcrText"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadHistory ADD COLUMN OcrText TEXT;";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (migratedMediaKind)
        {
            await using var backfill = conn.CreateCommand();
            backfill.CommandText = """
                UPDATE DownloadHistory
                SET MediaKind = 'Audio'
                WHERE UPPER(Format) IN ('MP3', 'FLAC', 'WAV', 'M4A', 'AAC', 'OGG', 'OPUS', 'WMA', 'AIFF', 'ALAC');

                UPDATE DownloadHistory
                SET MediaKind = 'Image'
                WHERE UPPER(Format) IN ('JPG', 'JPEG', 'PNG', 'GIF', 'WEBP', 'AVIF', 'HEIC', 'HEIF', 'BMP', 'TIFF', 'TIF', 'ICO');
                """;
            await backfill.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var idxCmd = conn.CreateCommand();
        idxCmd.CommandText = """
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_MediaId ON DownloadHistory(PlatformId, MediaId);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_NormUrl ON DownloadHistory(NormalizedUrl);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_Url_NC ON DownloadHistory(Url COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_NormUrl_NC ON DownloadHistory(NormalizedUrl COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_MediaId_NC ON DownloadHistory(PlatformId COLLATE NOCASE, MediaId COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_MediaIdOnly_NC ON DownloadHistory(MediaId COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_MediaKind ON DownloadHistory(MediaKind);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_OperationType ON DownloadHistory(OperationType);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_CollectionGroup ON DownloadHistory(CollectionGroupId);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_CaptureKind ON DownloadHistory(CaptureKind);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_IsFavorite ON DownloadHistory(IsFavorite);
            CREATE INDEX IF NOT EXISTS IX_DownloadHistory_DateId ON DownloadHistory(DownloadedAtUtc DESC, Id DESC);
            """;
        await idxCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task AddAsync(HistoryEntry entry, CancellationToken cancellationToken = default)
    {
        var (normUrl, canonicalMediaId, _) = MediaIdentityHelper.ExtractIdentity(entry.Url, entry.MediaId, entry.PlatformId);

        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO DownloadHistory
                (Id, Url, MediaId, NormalizedUrl, Title, Author, PlatformId, PlatformName, ThumbnailPath, FilePath, FileSizeBytes, Format, Resolution, DurationSeconds, DownloadedAtUtc, MediaKind, OperationType, CollectionGroupId, CaptureKind, IsFavorite, OcrText)
                VALUES
                ($id, $url, $mediaId, $normUrl, $title, $author, $platformId, $platformName, $thumb, $filePath, $size, $format, $res, $dur, $date, $mediaKind, $opType, $groupId, $captureKind, $isFav, $ocrText);
                """;
            cmd.Parameters.AddWithValue("$id", entry.Id);
            cmd.Parameters.AddWithValue("$url", entry.Url);
            cmd.Parameters.AddWithValue("$mediaId", (object?)canonicalMediaId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$normUrl", string.IsNullOrWhiteSpace(normUrl) ? DBNull.Value : normUrl);
            cmd.Parameters.AddWithValue("$title", entry.Title);
            cmd.Parameters.AddWithValue("$author", entry.Author ?? string.Empty);
            cmd.Parameters.AddWithValue("$platformId", entry.PlatformId);
            cmd.Parameters.AddWithValue("$platformName", entry.PlatformName);
            cmd.Parameters.AddWithValue("$thumb", (object?)entry.ThumbnailPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$filePath", entry.FilePath);
            cmd.Parameters.AddWithValue("$size", entry.FileSizeBytes);
            cmd.Parameters.AddWithValue("$format", entry.Format);
            cmd.Parameters.AddWithValue("$res", entry.Resolution);
            cmd.Parameters.AddWithValue("$dur", (object?)entry.DurationSeconds ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$date", entry.DownloadedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$mediaKind", entry.MediaKind.ToString());
            cmd.Parameters.AddWithValue("$opType", entry.OperationType.ToString());
            cmd.Parameters.AddWithValue("$groupId", (object?)entry.CollectionGroupId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$captureKind", entry.CaptureKind.HasValue ? entry.CaptureKind.Value.ToString() : DBNull.Value);
            cmd.Parameters.AddWithValue("$isFav", entry.IsFavorite ? 1 : 0);
            cmd.Parameters.AddWithValue("$ocrText", string.IsNullOrWhiteSpace(entry.OcrText) ? DBNull.Value : entry.OcrText);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<HistoryEntry>> QueryAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        string sortBy = "date_desc",
        int limit = 500,
        CancellationToken cancellationToken = default) =>
        QueryFilteredAsync(search, platformId, format, mediaKind: null, operationType: null, sortBy, limit, cancellationToken);

    public Task<IReadOnlyList<HistoryEntry>> QueryFilteredAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        MediaKind? mediaKind = null,
        HistoryOperationType? operationType = null,
        string sortBy = "date_desc",
        int limit = 500,
        CancellationToken cancellationToken = default) =>
        QueryCapturesFilteredAsync(
            search, platformId, format, mediaKind, operationType,
            captureKind: null, favoritesOnly: false, sortBy, limit, cancellationToken);

    public async Task<IReadOnlyList<HistoryEntry>> QueryCapturesFilteredAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        MediaKind? mediaKind = null,
        HistoryOperationType? operationType = null,
        CaptureKind? captureKind = null,
        bool favoritesOnly = false,
        string sortBy = "date_desc",
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();

        var clauses = new List<string>();
        AppendHistoryFilterClauses(cmd, clauses, search, platformId, format, mediaKind, operationType, captureKind, favoritesOnly);

        var where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;
        var orderBy = ResolveHistoryOrderBy(sortBy);

        cmd.CommandText = $"""
            SELECT Id, Url, MediaId, Title, Author, PlatformId, PlatformName, ThumbnailPath, FilePath, FileSizeBytes, Format, Resolution, DurationSeconds, DownloadedAtUtc, MediaKind, OperationType, CollectionGroupId, CaptureKind, IsFavorite, OcrText
            FROM DownloadHistory
            {where}
            ORDER BY {orderBy}
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));

        var list = new List<HistoryEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadHistoryEntry(reader));
        }

        return list;
    }

    /// <summary>
    /// Streams all matching history rows in deterministic keyset-paginated batches with no upper row ceiling (BUG-022).
    /// Handles identical timestamp/title/size ties safely via the primary key <c>Id</c> tie-breaker.
    /// </summary>
    public async IAsyncEnumerable<IReadOnlyList<HistoryEntry>> StreamAllFilteredPagesAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        MediaKind? mediaKind = null,
        HistoryOperationType? operationType = null,
        CaptureKind? captureKind = null,
        bool favoritesOnly = false,
        string sortBy = "date_desc",
        int pageSize = 500,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var effectivePageSize = Math.Clamp(pageSize, 1, 2000);
        var normalizedSort = sortBy switch
        {
            "date_asc" or "title_asc" or "size_desc" => sortBy,
            _ => "date_desc"
        };
        var orderBy = ResolveHistoryOrderBy(normalizedSort);

        string? cursorId = null;
        string? cursorDateRaw = null;
        string? cursorTitle = null;
        long cursorSize = 0;

        while (true)
        {
            var pageResult = await Task.Run(async () =>
            {
                await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();

                var clauses = new List<string>();
                AppendHistoryFilterClauses(cmd, clauses, search, platformId, format, mediaKind, operationType, captureKind, favoritesOnly);

                if (cursorId is not null)
                {
                    switch (normalizedSort)
                    {
                        case "date_asc":
                            clauses.Add("(DownloadedAtUtc > $cursorDate OR (DownloadedAtUtc = $cursorDate AND Id > $cursorId))");
                            cmd.Parameters.AddWithValue("$cursorDate", cursorDateRaw ?? string.Empty);
                            cmd.Parameters.AddWithValue("$cursorId", cursorId);
                            break;
                        case "title_asc":
                            clauses.Add("(Title COLLATE NOCASE > $cursorTitle OR (Title COLLATE NOCASE = $cursorTitle AND Id > $cursorId))");
                            cmd.Parameters.AddWithValue("$cursorTitle", cursorTitle ?? string.Empty);
                            cmd.Parameters.AddWithValue("$cursorId", cursorId);
                            break;
                        case "size_desc":
                            clauses.Add("(FileSizeBytes < $cursorSize OR (FileSizeBytes = $cursorSize AND (DownloadedAtUtc < $cursorDate OR (DownloadedAtUtc = $cursorDate AND Id < $cursorId))))");
                            cmd.Parameters.AddWithValue("$cursorSize", cursorSize);
                            cmd.Parameters.AddWithValue("$cursorDate", cursorDateRaw ?? string.Empty);
                            cmd.Parameters.AddWithValue("$cursorId", cursorId);
                            break;
                        default: // date_desc
                            clauses.Add("(DownloadedAtUtc < $cursorDate OR (DownloadedAtUtc = $cursorDate AND Id < $cursorId))");
                            cmd.Parameters.AddWithValue("$cursorDate", cursorDateRaw ?? string.Empty);
                            cmd.Parameters.AddWithValue("$cursorId", cursorId);
                            break;
                    }
                }

                var where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;
                cmd.CommandText = $"""
                    SELECT Id, Url, MediaId, Title, Author, PlatformId, PlatformName, ThumbnailPath, FilePath, FileSizeBytes, Format, Resolution, DurationSeconds, DownloadedAtUtc, MediaKind, OperationType, CollectionGroupId, CaptureKind, IsFavorite, OcrText
                    FROM DownloadHistory
                    {where}
                    ORDER BY {orderBy}
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$limit", effectivePageSize);

                var page = new List<HistoryEntry>(effectivePageSize);
                string? lastId = null;
                string? lastDateRaw = null;
                string? lastTitle = null;
                long lastSize = 0;

                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var entry = ReadHistoryEntry(reader);
                    page.Add(entry);
                    lastId = entry.Id;
                    lastDateRaw = reader.IsDBNull(13) ? string.Empty : reader.GetString(13);
                    lastTitle = entry.Title;
                    lastSize = entry.FileSizeBytes;
                }

                return (Page: page, LastId: lastId, LastDateRaw: lastDateRaw, LastTitle: lastTitle, LastSize: lastSize);
            }, cancellationToken).ConfigureAwait(false);

            if (pageResult.Page.Count == 0)
                yield break;

            yield return pageResult.Page;

            if (pageResult.Page.Count < effectivePageSize || pageResult.LastId is null)
                yield break;

            cursorId = pageResult.LastId;
            cursorDateRaw = pageResult.LastDateRaw;
            cursorTitle = pageResult.LastTitle;
            cursorSize = pageResult.LastSize;
        }
    }

    public async Task<IReadOnlyList<HistoryEntry>> QueryAllFilteredAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        MediaKind? mediaKind = null,
        HistoryOperationType? operationType = null,
        CaptureKind? captureKind = null,
        bool favoritesOnly = false,
        string sortBy = "date_desc",
        CancellationToken cancellationToken = default)
    {
        var all = new List<HistoryEntry>();
        await foreach (var page in StreamAllFilteredPagesAsync(
            search, platformId, format, mediaKind, operationType, captureKind, favoritesOnly, sortBy, pageSize: 500, cancellationToken).ConfigureAwait(false))
        {
            all.AddRange(page);
        }

        return all;
    }

    public Task<int> CountAllFilteredAsync(
        string? search = null,
        string? platformId = null,
        string? format = null,
        MediaKind? mediaKind = null,
        HistoryOperationType? operationType = null,
        CaptureKind? captureKind = null,
        bool favoritesOnly = false,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(async () =>
        {
            await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();

            var clauses = new List<string>();
            AppendHistoryFilterClauses(cmd, clauses, search, platformId, format, mediaKind, operationType, captureKind, favoritesOnly);
            var where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;

            cmd.CommandText = $"SELECT COUNT(*) FROM DownloadHistory {where};";
            var scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return scalar is null || scalar == DBNull.Value ? 0 : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
        }, cancellationToken);
    }

    private static string ResolveHistoryOrderBy(string sortBy) => sortBy switch
    {
        "date_asc" => "DownloadedAtUtc ASC, Id ASC",
        "title_asc" => "Title COLLATE NOCASE ASC, Id ASC",
        "size_desc" => "FileSizeBytes DESC, DownloadedAtUtc DESC, Id DESC",
        _ => "DownloadedAtUtc DESC, Id DESC"
    };

    private static void AppendHistoryFilterClauses(
        SqliteCommand cmd,
        List<string> clauses,
        string? search,
        string? platformId,
        string? format,
        MediaKind? mediaKind,
        HistoryOperationType? operationType,
        CaptureKind? captureKind,
        bool favoritesOnly)
    {
        if (!string.IsNullOrWhiteSpace(search))
        {
            var escaped = EscapeLikePattern(search.Trim());
            clauses.Add(@"(Title LIKE $search ESCAPE '\' OR Author LIKE $search ESCAPE '\' OR PlatformName LIKE $search ESCAPE '\' OR Url LIKE $search ESCAPE '\' OR FilePath LIKE $search ESCAPE '\' OR OcrText LIKE $search ESCAPE '\' OR DownloadedAtUtc LIKE $search ESCAPE '\')");
            cmd.Parameters.AddWithValue("$search", $"%{escaped}%");
        }

        if (!string.IsNullOrWhiteSpace(platformId) && !platformId.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            clauses.Add("PlatformId = $platformId");
            cmd.Parameters.AddWithValue("$platformId", platformId);
        }

        if (!string.IsNullOrWhiteSpace(format) && !format.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            clauses.Add("LOWER(Format) = LOWER($format)");
            cmd.Parameters.AddWithValue("$format", format);
        }

        if (mediaKind.HasValue)
        {
            if (mediaKind.Value == MediaKind.Image)
            {
                clauses.Add("MediaKind IN ('Image', 'Gif')");
            }
            else
            {
                clauses.Add("MediaKind = $mediaKind");
                cmd.Parameters.AddWithValue("$mediaKind", mediaKind.Value.ToString());
            }
        }

        if (operationType.HasValue)
        {
            clauses.Add("OperationType = $opType");
            cmd.Parameters.AddWithValue("$opType", operationType.Value.ToString());
        }

        if (captureKind.HasValue)
        {
            if (captureKind.Value == CaptureKind.Screenshot)
            {
                clauses.Add("CaptureKind IN ('Screenshot', 'ScrollingScreenshot')");
            }
            else
            {
                clauses.Add("CaptureKind = $captureKind");
                cmd.Parameters.AddWithValue("$captureKind", captureKind.Value.ToString());
            }
        }

        if (favoritesOnly)
        {
            clauses.Add("IsFavorite = 1");
        }
    }

    public Task SetFavoriteAsync(string id, bool isFavorite, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Task.CompletedTask;
        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE DownloadHistory SET IsFavorite = $fav WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task UpdateOcrTextAsync(string id, string? ocrText, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Task.CompletedTask;
        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE DownloadHistory SET OcrText = $ocr WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$ocr", string.IsNullOrWhiteSpace(ocrText) ? DBNull.Value : ocrText);
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<int> DeleteCapturesOlderThanAsync(
        DateTime cutoffUtc,
        bool preserveFavorites = true,
        CancellationToken cancellationToken = default)
    {
        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            var favGuard = preserveFavorites ? " AND IsFavorite = 0" : string.Empty;
            cmd.CommandText = $"""
                DELETE FROM DownloadHistory
                WHERE OperationType = 'Capture'
                  AND DownloadedAtUtc < $cutoff{favGuard};
                """;
            cmd.Parameters.AddWithValue("$cutoff", cutoffUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task<HistoryEntry?> FindDuplicateAsync(
        string? url,
        string? mediaId = null,
        string? platformId = null,
        CancellationToken cancellationToken = default)
    {
        var (normUrl, canonicalId, resolvedPlatform) = MediaIdentityHelper.ExtractIdentity(url, mediaId, platformId);
        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(canonicalId))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await FindDuplicateWithConnectionAsync(conn, url?.Trim(), normUrl, canonicalId, resolvedPlatform, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, HistoryEntry>> FindDuplicatesBatchAsync(
        IEnumerable<(string Key, string? Url, string? MediaId, string? PlatformId)> items,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, HistoryEntry>(StringComparer.OrdinalIgnoreCase);
        var list = items.ToList();
        if (list.Count == 0)
            return results;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        foreach (var item in list)
        {
            if (string.IsNullOrWhiteSpace(item.Key) || results.ContainsKey(item.Key))
                continue;

            var (normUrl, canonicalId, resolvedPlatform) = MediaIdentityHelper.ExtractIdentity(item.Url, item.MediaId, item.PlatformId);
            var match = await FindDuplicateWithConnectionAsync(conn, item.Url?.Trim(), normUrl, canonicalId, resolvedPlatform, cancellationToken)
                .ConfigureAwait(false);
            if (match is not null)
                results[item.Key] = match;
        }

        return results;
    }

    private static async Task<HistoryEntry?> FindDuplicateWithConnectionAsync(
        SqliteConnection conn,
        string? rawUrl,
        string normUrl,
        string? canonicalId,
        string? platformId,
        CancellationToken cancellationToken)
    {
        // 1. Fast indexed lookup using COLLATE NOCASE indexes (avoids LOWER() full table scans - P2-10)
        await using (var cmd = conn.CreateCommand())
        {
            var predicates = new List<string>();
            if (!string.IsNullOrWhiteSpace(rawUrl))
            {
                predicates.Add("Url = $rawUrl COLLATE NOCASE");
                cmd.Parameters.AddWithValue("$rawUrl", rawUrl);
            }
            if (!string.IsNullOrWhiteSpace(normUrl))
            {
                predicates.Add("NormalizedUrl = $normUrl COLLATE NOCASE");
                predicates.Add("Url = $normUrl COLLATE NOCASE");
                cmd.Parameters.AddWithValue("$normUrl", normUrl);
            }
            if (!string.IsNullOrWhiteSpace(canonicalId))
            {
                if (!string.IsNullOrWhiteSpace(platformId))
                {
                    predicates.Add("(PlatformId = $pid COLLATE NOCASE AND MediaId = $mid COLLATE NOCASE)");
                    cmd.Parameters.AddWithValue("$pid", platformId);
                }
                else
                {
                    predicates.Add("MediaId = $mid COLLATE NOCASE");
                }
                cmd.Parameters.AddWithValue("$mid", canonicalId);
            }

            if (predicates.Count == 0)
                return null;

            cmd.CommandText = $"""
                SELECT Id, Url, MediaId, Title, Author, PlatformId, PlatformName, ThumbnailPath, FilePath, FileSizeBytes, Format, Resolution, DurationSeconds, DownloadedAtUtc, MediaKind, OperationType, CollectionGroupId, CaptureKind, IsFavorite, OcrText
                FROM DownloadHistory
                WHERE ({string.Join(" OR ", predicates)})
                  AND OperationType = 'Download'
                  AND Resolution NOT IN ('Thumbnail', 'Subtitles')
                ORDER BY DownloadedAtUtc DESC
                LIMIT 1;
                """;

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return ReadHistoryEntry(reader);
        }

        // 2. Fallback for legacy v1.x rows whose MediaId/NormalizedUrl weren't populated yet
        if (!string.IsNullOrWhiteSpace(canonicalId))
        {
            await using var legacyCmd = conn.CreateCommand();
            legacyCmd.CommandText = """
                SELECT Id, Url, MediaId, Title, Author, PlatformId, PlatformName, ThumbnailPath, FilePath, FileSizeBytes, Format, Resolution, DurationSeconds, DownloadedAtUtc, MediaKind, OperationType, CollectionGroupId, CaptureKind, IsFavorite, OcrText
                FROM DownloadHistory
                WHERE MediaId IS NULL AND OperationType = 'Download' AND Url LIKE $likePattern ESCAPE '\' AND Resolution NOT IN ('Thumbnail', 'Subtitles')
                ORDER BY DownloadedAtUtc DESC
                LIMIT 10;
                """;
            legacyCmd.Parameters.AddWithValue("$likePattern", $"%{EscapeLikePattern(canonicalId)}%");

            await using var reader = await legacyCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var candidate = ReadHistoryEntry(reader);
                var (_, candId, candPlat) = MediaIdentityHelper.ExtractIdentity(candidate.Url, candidate.MediaId, candidate.PlatformId);
                if (string.Equals(candId, canonicalId, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(platformId) || string.Equals(candPlat, platformId, StringComparison.OrdinalIgnoreCase)))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string EscapeLikePattern(string value) =>
        value.Replace(@"\", @"\\", StringComparison.Ordinal)
             .Replace("%", @"\%", StringComparison.Ordinal)
             .Replace("_", @"\_", StringComparison.Ordinal);

    private static HistoryEntry ReadHistoryEntry(SqliteDataReader reader)
    {
        var mediaKind = Enum.TryParse<MediaKind>(reader.IsDBNull(14) ? "Video" : reader.GetString(14), ignoreCase: true, out var mk)
            ? mk
            : MediaKind.Video;
        var opType = Enum.TryParse<HistoryOperationType>(reader.IsDBNull(15) ? "Download" : reader.GetString(15), ignoreCase: true, out var ot)
            ? ot
            : HistoryOperationType.Download;

        var captureKind = reader.FieldCount > 17 && !reader.IsDBNull(17) &&
                          Enum.TryParse<CaptureKind>(reader.GetString(17), ignoreCase: true, out var ck)
            ? ck
            : (CaptureKind?)null;
        var isFavorite = reader.FieldCount > 18 && !reader.IsDBNull(18) && reader.GetInt32(18) == 1;
        var ocrText = reader.FieldCount > 19 && !reader.IsDBNull(19) ? reader.GetString(19) : null;

        return new HistoryEntry
        {
            Id = reader.GetString(0),
            Url = reader.GetString(1),
            MediaId = reader.IsDBNull(2) ? null : reader.GetString(2),
            Title = reader.GetString(3),
            Author = reader.GetString(4),
            PlatformId = reader.GetString(5),
            PlatformName = reader.GetString(6),
            ThumbnailPath = reader.IsDBNull(7) ? null : reader.GetString(7),
            FilePath = reader.GetString(8),
            FileSizeBytes = reader.GetInt64(9),
            Format = reader.GetString(10),
            Resolution = reader.GetString(11),
            DurationSeconds = reader.IsDBNull(12) ? null : reader.GetInt32(12),
            DownloadedAtUtc = DateTime.TryParse(reader.GetString(13), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                ? dt
                : DateTime.UtcNow,
            MediaKind = mediaKind,
            OperationType = opType,
            CollectionGroupId = reader.IsDBNull(16) ? null : reader.GetString(16),
            CaptureKind = captureKind,
            IsFavorite = isFavorite,
            OcrText = ocrText
        };
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM DownloadHistory WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task DeleteBatchAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
    {
        var list = ids
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (list.Count == 0)
            return Task.CompletedTask;

        return _factory.RunWriteAsync(async conn =>
        {
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM DownloadHistory WHERE Id = $id;";
                var param = cmd.Parameters.Add("$id", SqliteType.Text);
                foreach (var id in list)
                {
                    param.Value = id;
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken);
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM DownloadHistory;";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }
}

public sealed class SqliteDownloadQueueRepository : IDownloadQueueRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteDownloadQueueRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS DownloadQueue (
                Id TEXT PRIMARY KEY,
                Url TEXT NOT NULL,
                Title TEXT NOT NULL,
                Author TEXT NOT NULL DEFAULT '',
                PlatformId TEXT NOT NULL,
                PlatformName TEXT NOT NULL,
                ThumbnailUrl TEXT,
                LocalThumbnailPath TEXT,
                FileName TEXT NOT NULL,
                OutputFilePath TEXT,
                QualityLabel TEXT NOT NULL DEFAULT '',
                FormatLabel TEXT NOT NULL DEFAULT '',
                CodecLabel TEXT NOT NULL DEFAULT '',
                Status TEXT NOT NULL,
                ProgressPercent REAL NOT NULL DEFAULT 0,
                DownloadedBytes INTEGER NOT NULL DEFAULT 0,
                TotalBytes INTEGER,
                RequiresConversion INTEGER NOT NULL DEFAULT 0,
                ErrorKind TEXT NOT NULL DEFAULT 'None',
                ErrorMessage TEXT,
                ErrorTechnicalDetails TEXT,
                RetryCount INTEGER NOT NULL DEFAULT 0,
                Priority INTEGER NOT NULL DEFAULT 0,
                CreatedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                CompletedAtUtc TEXT,
                RequestJson TEXT NOT NULL,
                MediaKind TEXT NOT NULL DEFAULT 'Video',
                CollectionGroupId TEXT
            );
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Safe idempotent migrations for pre-v2.0.5 / v2.0.x databases
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var infoCmd = conn.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(DownloadQueue);";
            await using var reader = await infoCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                columns.Add(reader.GetString(1));
        }

        if (!columns.Contains("Priority"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadQueue ADD COLUMN Priority INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("MediaKind"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadQueue ADD COLUMN MediaKind TEXT NOT NULL DEFAULT 'Video';";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("CollectionGroupId"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE DownloadQueue ADD COLUMN CollectionGroupId TEXT;";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task UpsertAsync(DownloadJob job, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO DownloadQueue
            (Id, Url, Title, Author, PlatformId, PlatformName, ThumbnailUrl, LocalThumbnailPath, FileName, OutputFilePath,
             QualityLabel, FormatLabel, CodecLabel, Status, ProgressPercent, DownloadedBytes, TotalBytes, RequiresConversion,
             ErrorKind, ErrorMessage, ErrorTechnicalDetails, RetryCount, Priority, CreatedAtUtc, UpdatedAtUtc, CompletedAtUtc, RequestJson, MediaKind, CollectionGroupId)
            VALUES
            ($id, $url, $title, $author, $pid, $pname, $turl, $tlocal, $fname, $opath,
             $qlabel, $flabel, $clabel, $status, $prog, $dlbytes, $totbytes, $reqconv,
             $ekind, $emsg, $etech, $retries, $priority, $created, $updated, $completed, $reqjson, $mediaKind, $groupId)
            ON CONFLICT(Id) DO UPDATE SET
                Url = excluded.Url,
                Title = excluded.Title,
                Author = excluded.Author,
                PlatformId = excluded.PlatformId,
                PlatformName = excluded.PlatformName,
                ThumbnailUrl = excluded.ThumbnailUrl,
                LocalThumbnailPath = excluded.LocalThumbnailPath,
                FileName = excluded.FileName,
                OutputFilePath = excluded.OutputFilePath,
                QualityLabel = excluded.QualityLabel,
                FormatLabel = excluded.FormatLabel,
                CodecLabel = excluded.CodecLabel,
                Status = excluded.Status,
                ProgressPercent = excluded.ProgressPercent,
                DownloadedBytes = excluded.DownloadedBytes,
                TotalBytes = excluded.TotalBytes,
                RequiresConversion = excluded.RequiresConversion,
                ErrorKind = excluded.ErrorKind,
                ErrorMessage = excluded.ErrorMessage,
                ErrorTechnicalDetails = excluded.ErrorTechnicalDetails,
                RetryCount = excluded.RetryCount,
                Priority = excluded.Priority,
                UpdatedAtUtc = excluded.UpdatedAtUtc,
                CompletedAtUtc = excluded.CompletedAtUtc,
                RequestJson = excluded.RequestJson,
                MediaKind = excluded.MediaKind,
                CollectionGroupId = excluded.CollectionGroupId;
            """;

        cmd.Parameters.AddWithValue("$id", job.Id);
        cmd.Parameters.AddWithValue("$url", job.Url);
        cmd.Parameters.AddWithValue("$title", job.Title);
        cmd.Parameters.AddWithValue("$author", job.Author ?? string.Empty);
        cmd.Parameters.AddWithValue("$pid", job.PlatformId);
        cmd.Parameters.AddWithValue("$pname", job.PlatformName);
        cmd.Parameters.AddWithValue("$turl", (object?)job.ThumbnailUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tlocal", (object?)job.LocalThumbnailPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$fname", job.FileName);
        cmd.Parameters.AddWithValue("$opath", (object?)job.OutputFilePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$qlabel", job.QualityLabel);
        cmd.Parameters.AddWithValue("$flabel", job.FormatLabel);
        cmd.Parameters.AddWithValue("$clabel", job.CodecLabel);
        cmd.Parameters.AddWithValue("$status", job.Status.ToString());
        cmd.Parameters.AddWithValue("$prog", job.ProgressPercent);
        cmd.Parameters.AddWithValue("$dlbytes", job.DownloadedBytes);
        cmd.Parameters.AddWithValue("$totbytes", (object?)job.TotalBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$reqconv", job.RequiresConversion ? 1 : 0);
        cmd.Parameters.AddWithValue("$ekind", job.ErrorKind.ToString());
        cmd.Parameters.AddWithValue("$emsg", (object?)job.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$etech", (object?)job.ErrorTechnicalDetails ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$retries", job.RetryCount);
        cmd.Parameters.AddWithValue("$priority", job.Priority);
        cmd.Parameters.AddWithValue("$created", job.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$updated", job.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$completed", job.CompletedAtUtc.HasValue ? job.CompletedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        cmd.Parameters.AddWithValue("$reqjson", job.RequestJson);
        cmd.Parameters.AddWithValue("$mediaKind", job.MediaKind.ToString());
        cmd.Parameters.AddWithValue("$groupId", (object?)job.CollectionGroupId ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DownloadJob>> LoadAllAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Url, Title, Author, PlatformId, PlatformName, ThumbnailUrl, LocalThumbnailPath, FileName, OutputFilePath,
                   QualityLabel, FormatLabel, CodecLabel, Status, ProgressPercent, DownloadedBytes, TotalBytes, RequiresConversion,
                   ErrorKind, ErrorMessage, ErrorTechnicalDetails, RetryCount, Priority, CreatedAtUtc, UpdatedAtUtc, CompletedAtUtc, RequestJson, MediaKind, CollectionGroupId
            FROM DownloadQueue
            ORDER BY Priority DESC, CreatedAtUtc DESC;
            """;

        var list = new List<DownloadJob>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            _ = Enum.TryParse<DownloadStatus>(reader.GetString(13), out var status);
            _ = Enum.TryParse<DownloadErrorKind>(reader.GetString(18), out var errorKind);
            var mediaKind = Enum.TryParse<MediaKind>(reader.IsDBNull(27) ? "Video" : reader.GetString(27), ignoreCase: true, out var mk)
                ? mk
                : MediaKind.Video;

            list.Add(new DownloadJob
            {
                Id = reader.GetString(0),
                Url = reader.GetString(1),
                Title = reader.GetString(2),
                Author = reader.GetString(3),
                PlatformId = reader.GetString(4),
                PlatformName = reader.GetString(5),
                ThumbnailUrl = reader.IsDBNull(6) ? null : reader.GetString(6),
                LocalThumbnailPath = reader.IsDBNull(7) ? null : reader.GetString(7),
                FileName = reader.GetString(8),
                OutputFilePath = reader.IsDBNull(9) ? null : reader.GetString(9),
                QualityLabel = reader.GetString(10),
                FormatLabel = reader.GetString(11),
                CodecLabel = reader.GetString(12),
                Status = status,
                ProgressPercent = reader.GetDouble(14),
                DownloadedBytes = reader.GetInt64(15),
                TotalBytes = reader.IsDBNull(16) ? null : reader.GetInt64(16),
                RequiresConversion = reader.GetInt32(17) == 1,
                ErrorKind = errorKind,
                ErrorMessage = reader.IsDBNull(19) ? null : reader.GetString(19),
                ErrorTechnicalDetails = reader.IsDBNull(20) ? null : reader.GetString(20),
                RetryCount = reader.GetInt32(21),
                Priority = reader.GetInt32(22),
                CreatedAtUtc = ParseDate(reader.GetString(23)),
                UpdatedAtUtc = ParseDate(reader.GetString(24)),
                CompletedAtUtc = reader.IsDBNull(25) ? null : ParseDate(reader.GetString(25)),
                RequestJson = reader.GetString(26),
                MediaKind = mediaKind,
                CollectionGroupId = reader.IsDBNull(28) ? null : reader.GetString(28)
            });
        }

        return list;
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM DownloadQueue WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteByStatusAsync(DownloadStatus status, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM DownloadQueue WHERE Status = $status;";
        cmd.Parameters.AddWithValue("$status", status.ToString());
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static DateTime ParseDate(string raw) =>
        DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt : DateTime.UtcNow;
}

public sealed class SqliteRssRepository : IRssSubscriptionRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteRssRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA foreign_keys = ON;
            CREATE TABLE IF NOT EXISTS RssFeeds (
                Id TEXT PRIMARY KEY,
                FeedUrl TEXT NOT NULL UNIQUE COLLATE NOCASE,
                Title TEXT NOT NULL,
                Author TEXT NOT NULL DEFAULT '',
                ArtworkUrl TEXT,
                LastCheckedUtc TEXT,
                AutoCheckEnabled INTEGER NOT NULL DEFAULT 0,
                OutputDirectory TEXT,
                CreatedAtUtc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS RssEpisodes (
                Id TEXT PRIMARY KEY,
                FeedId TEXT NOT NULL,
                Guid TEXT NOT NULL,
                Title TEXT NOT NULL,
                AudioUrl TEXT NOT NULL,
                PublishedAtUtc TEXT,
                DurationSeconds INTEGER,
                IsDownloaded INTEGER NOT NULL DEFAULT 0,
                HistoryEntryId TEXT,
                FOREIGN KEY (FeedId) REFERENCES RssFeeds(Id) ON DELETE CASCADE,
                UNIQUE(FeedId, Guid)
            );
            CREATE INDEX IF NOT EXISTS IX_RssFeeds_AutoCheck ON RssFeeds(AutoCheckEnabled);
            CREATE INDEX IF NOT EXISTS IX_RssEpisodes_FeedDate ON RssEpisodes(FeedId, PublishedAtUtc DESC);
            CREATE INDEX IF NOT EXISTS IX_RssEpisodes_Downloaded ON RssEpisodes(FeedId, IsDownloaded);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertFeedAsync(RssFeedSubscription feed, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO RssFeeds (Id, FeedUrl, Title, Author, ArtworkUrl, LastCheckedUtc, AutoCheckEnabled, OutputDirectory, CreatedAtUtc)
            VALUES ($id, $url, $title, $author, $art, $lastChecked, $autoCheck, $outDir, $created)
            ON CONFLICT(Id) DO UPDATE SET
                FeedUrl = excluded.FeedUrl,
                Title = excluded.Title,
                Author = excluded.Author,
                ArtworkUrl = excluded.ArtworkUrl,
                LastCheckedUtc = excluded.LastCheckedUtc,
                AutoCheckEnabled = excluded.AutoCheckEnabled,
                OutputDirectory = excluded.OutputDirectory;
            """;
        cmd.Parameters.AddWithValue("$id", feed.Id);
        cmd.Parameters.AddWithValue("$url", feed.FeedUrl.Trim());
        cmd.Parameters.AddWithValue("$title", string.IsNullOrWhiteSpace(feed.Title) ? feed.FeedUrl : feed.Title);
        cmd.Parameters.AddWithValue("$author", feed.Author ?? string.Empty);
        cmd.Parameters.AddWithValue("$art", (object?)feed.ArtworkUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lastChecked", feed.LastCheckedUtc.HasValue ? feed.LastCheckedUtc.Value.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        cmd.Parameters.AddWithValue("$autoCheck", feed.AutoCheckEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$outDir", (object?)feed.OutputDirectory ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", feed.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RssFeedSubscription>> GetAllFeedsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, FeedUrl, Title, Author, ArtworkUrl, LastCheckedUtc, AutoCheckEnabled, OutputDirectory, CreatedAtUtc
            FROM RssFeeds
            ORDER BY Title COLLATE NOCASE ASC;
            """;

        var list = new List<RssFeedSubscription>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadFeed(reader));
        }
        return list;
    }

    public async Task<RssFeedSubscription?> GetFeedByUrlAsync(string feedUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(feedUrl))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, FeedUrl, Title, Author, ArtworkUrl, LastCheckedUtc, AutoCheckEnabled, OutputDirectory, CreatedAtUtc
            FROM RssFeeds
            WHERE FeedUrl = $url COLLATE NOCASE
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$url", feedUrl.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadFeed(reader) : null;
    }

    public async Task<RssFeedSubscription?> GetFeedByIdAsync(string feedId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(feedId))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, FeedUrl, Title, Author, ArtworkUrl, LastCheckedUtc, AutoCheckEnabled, OutputDirectory, CreatedAtUtc
            FROM RssFeeds
            WHERE Id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", feedId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadFeed(reader) : null;
    }

    public async Task DeleteFeedAsync(string feedId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var fk = conn.CreateCommand();
        fk.CommandText = "PRAGMA foreign_keys = ON;";
        await fk.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM RssEpisodes WHERE FeedId = $id;
            DELETE FROM RssFeeds WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", feedId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> UpsertEpisodesAsync(
        string feedId,
        IEnumerable<RssEpisodeRecord> episodes,
        CancellationToken cancellationToken = default)
    {
        var list = episodes.Where(e => !string.IsNullOrWhiteSpace(e.Guid) && !string.IsNullOrWhiteSpace(e.AudioUrl)).ToList();
        if (list.Count == 0)
            return 0;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var fk = conn.CreateCommand();
        fk.CommandText = "PRAGMA foreign_keys = ON;";
        await fk.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        var existingGuids = new HashSet<string>(StringComparer.Ordinal);
        await using (var existingCmd = conn.CreateCommand())
        {
            existingCmd.CommandText = "SELECT Guid FROM RssEpisodes WHERE FeedId = $feedId;";
            existingCmd.Parameters.AddWithValue("$feedId", feedId);
            await using var r = await existingCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                existingGuids.Add(r.GetString(0));
        }

        var newlyInserted = 0;
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO RssEpisodes (Id, FeedId, Guid, Title, AudioUrl, PublishedAtUtc, DurationSeconds, IsDownloaded, HistoryEntryId)
                VALUES ($id, $feedId, $guid, $title, $audioUrl, $pub, $dur, $isDl, $histId)
                ON CONFLICT(FeedId, Guid) DO UPDATE SET
                    Title = excluded.Title,
                    AudioUrl = excluded.AudioUrl,
                    PublishedAtUtc = COALESCE(excluded.PublishedAtUtc, RssEpisodes.PublishedAtUtc),
                    DurationSeconds = COALESCE(excluded.DurationSeconds, RssEpisodes.DurationSeconds);
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pFeedId = cmd.Parameters.Add("$feedId", SqliteType.Text);
            var pGuid = cmd.Parameters.Add("$guid", SqliteType.Text);
            var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
            var pAudioUrl = cmd.Parameters.Add("$audioUrl", SqliteType.Text);
            var pPub = cmd.Parameters.Add("$pub", SqliteType.Text);
            var pDur = cmd.Parameters.Add("$dur", SqliteType.Integer);
            var pIsDl = cmd.Parameters.Add("$isDl", SqliteType.Integer);
            var pHist = cmd.Parameters.Add("$histId", SqliteType.Text);

            foreach (var ep in list)
            {
                if (existingGuids.Add(ep.Guid))
                    newlyInserted++;

                pId.Value = ep.Id;
                pFeedId.Value = feedId;
                pGuid.Value = ep.Guid;
                pTitle.Value = ep.Title;
                pAudioUrl.Value = ep.AudioUrl;
                pPub.Value = ep.PublishedAtUtc.HasValue ? ep.PublishedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value;
                pDur.Value = ep.DurationSeconds.HasValue ? ep.DurationSeconds.Value : DBNull.Value;
                pIsDl.Value = ep.IsDownloaded ? 1 : 0;
                pHist.Value = (object?)ep.HistoryEntryId ?? DBNull.Value;
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }

        return newlyInserted;
    }

    public async Task<IReadOnlyList<RssEpisodeRecord>> GetEpisodesByFeedAsync(
        string feedId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, FeedId, Guid, Title, AudioUrl, PublishedAtUtc, DurationSeconds, IsDownloaded, HistoryEntryId
            FROM RssEpisodes
            WHERE FeedId = $feedId
            ORDER BY COALESCE(PublishedAtUtc, '') DESC, Title COLLATE NOCASE ASC;
            """;
        cmd.Parameters.AddWithValue("$feedId", feedId);

        var list = new List<RssEpisodeRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new RssEpisodeRecord
            {
                Id = reader.GetString(0),
                FeedId = reader.GetString(1),
                Guid = reader.GetString(2),
                Title = reader.GetString(3),
                AudioUrl = reader.GetString(4),
                PublishedAtUtc = reader.IsDBNull(5) ? null : ParseNullableDate(reader.GetString(5)),
                DurationSeconds = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                IsDownloaded = reader.GetInt32(7) == 1,
                HistoryEntryId = reader.IsDBNull(8) ? null : reader.GetString(8)
            });
        }
        return list;
    }

    public async Task MarkEpisodeDownloadedAsync(
        string feedId,
        string episodeGuid,
        string? historyEntryId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(feedId) || string.IsNullOrWhiteSpace(episodeGuid))
            return;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE RssEpisodes
            SET IsDownloaded = 1,
                HistoryEntryId = COALESCE($histId, HistoryEntryId)
            WHERE FeedId = $feedId AND Guid = $guid;
            """;
        cmd.Parameters.AddWithValue("$feedId", feedId);
        cmd.Parameters.AddWithValue("$guid", episodeGuid);
        cmd.Parameters.AddWithValue("$histId", (object?)historyEntryId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static RssFeedSubscription ReadFeed(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        FeedUrl = reader.GetString(1),
        Title = reader.GetString(2),
        Author = reader.GetString(3),
        ArtworkUrl = reader.IsDBNull(4) ? null : reader.GetString(4),
        LastCheckedUtc = reader.IsDBNull(5) ? null : ParseNullableDate(reader.GetString(5)),
        AutoCheckEnabled = reader.GetInt32(6) == 1,
        OutputDirectory = reader.IsDBNull(7) ? null : reader.GetString(7),
        CreatedAtUtc = ParseNullableDate(reader.GetString(8)) ?? DateTime.UtcNow
    };

    private static DateTime? ParseNullableDate(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) &&
        DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
            ? dt
            : null;
}

public sealed class SqliteMediaProfileRepository : IMediaProfileRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteMediaProfileRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS MediaProfiles (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Scope TEXT NOT NULL,
                MediaCategory TEXT NOT NULL DEFAULT 'Auto',
                ConfigJson TEXT NOT NULL,
                IsBuiltIn INTEGER NOT NULL DEFAULT 0,
                CreatedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_MediaProfiles_Scope ON MediaProfiles(Scope, Name COLLATE NOCASE);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MediaProfile>> GetAllAsync(
        MediaProfileScope? scope = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        if (scope.HasValue)
        {
            cmd.CommandText = """
                SELECT Id, Name, Scope, MediaCategory, ConfigJson, IsBuiltIn, CreatedAtUtc, UpdatedAtUtc
                FROM MediaProfiles
                WHERE Scope = $scope
                ORDER BY IsBuiltIn DESC, Name COLLATE NOCASE ASC;
                """;
            cmd.Parameters.AddWithValue("$scope", scope.Value.ToString());
        }
        else
        {
            cmd.CommandText = """
                SELECT Id, Name, Scope, MediaCategory, ConfigJson, IsBuiltIn, CreatedAtUtc, UpdatedAtUtc
                FROM MediaProfiles
                ORDER BY Scope ASC, IsBuiltIn DESC, Name COLLATE NOCASE ASC;
                """;
        }

        var list = new List<MediaProfile>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadProfile(reader));
        }
        return list;
    }

    public async Task<MediaProfile?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Name, Scope, MediaCategory, ConfigJson, IsBuiltIn, CreatedAtUtc, UpdatedAtUtc
            FROM MediaProfiles
            WHERE Id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadProfile(reader)
            : null;
    }

    public async Task UpsertAsync(MediaProfile profile, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO MediaProfiles (Id, Name, Scope, MediaCategory, ConfigJson, IsBuiltIn, CreatedAtUtc, UpdatedAtUtc)
            VALUES ($id, $name, $scope, $cat, $cfg, $builtIn, $created, $updated)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                Scope = excluded.Scope,
                MediaCategory = excluded.MediaCategory,
                ConfigJson = excluded.ConfigJson,
                IsBuiltIn = excluded.IsBuiltIn,
                UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        cmd.Parameters.AddWithValue("$id", profile.Id);
        cmd.Parameters.AddWithValue("$name", profile.Name.Trim());
        cmd.Parameters.AddWithValue("$scope", profile.Scope.ToString());
        cmd.Parameters.AddWithValue("$cat", profile.MediaCategory.ToString());
        cmd.Parameters.AddWithValue("$cfg", string.IsNullOrWhiteSpace(profile.ConfigJson) ? "{}" : profile.ConfigJson);
        cmd.Parameters.AddWithValue("$builtIn", profile.IsBuiltIn ? 1 : 0);
        cmd.Parameters.AddWithValue("$created", profile.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$updated", profile.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM MediaProfiles WHERE Id = $id AND IsBuiltIn = 0;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static MediaProfile ReadProfile(SqliteDataReader reader)
    {
        _ = Enum.TryParse<MediaProfileScope>(reader.GetString(2), ignoreCase: true, out var scope);
        _ = Enum.TryParse<MediaCategory>(reader.GetString(3), ignoreCase: true, out var cat);
        var created = DateTime.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cdt)
            ? cdt
            : DateTime.UtcNow;
        var updated = DateTime.TryParse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var udt)
            ? udt
            : created;

        return new MediaProfile
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            Scope = scope,
            MediaCategory = cat,
            ConfigJson = reader.GetString(4),
            IsBuiltIn = reader.GetInt32(5) == 1,
            CreatedAtUtc = created,
            UpdatedAtUtc = updated
        };
    }
}

public sealed class SqliteOptionalComponentRepository : IOptionalComponentRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteOptionalComponentRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS InstalledComponents (
                ComponentId TEXT PRIMARY KEY,
                Version TEXT NOT NULL,
                InstalledPath TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL DEFAULT 0,
                Sha256 TEXT NOT NULL,
                License TEXT NOT NULL DEFAULT '',
                InstalledAtUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_InstalledComponents_InstalledAt ON InstalledComponents(InstalledAtUtc DESC);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<InstalledComponentRecord>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ComponentId, Version, InstalledPath, SizeBytes, Sha256, License, InstalledAtUtc
            FROM InstalledComponents
            ORDER BY ComponentId COLLATE NOCASE ASC;
            """;

        var list = new List<InstalledComponentRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadRecord(reader));
        }

        return list;
    }

    public async Task<InstalledComponentRecord?> GetByIdAsync(string componentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(componentId))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ComponentId, Version, InstalledPath, SizeBytes, Sha256, License, InstalledAtUtc
            FROM InstalledComponents
            WHERE ComponentId = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", componentId.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadRecord(reader)
            : null;
    }

    public async Task UpsertAsync(InstalledComponentRecord record, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO InstalledComponents (ComponentId, Version, InstalledPath, SizeBytes, Sha256, License, InstalledAtUtc)
            VALUES ($id, $ver, $path, $size, $sha, $lic, $dt)
            ON CONFLICT(ComponentId) DO UPDATE SET
                Version = excluded.Version,
                InstalledPath = excluded.InstalledPath,
                SizeBytes = excluded.SizeBytes,
                Sha256 = excluded.Sha256,
                License = excluded.License,
                InstalledAtUtc = excluded.InstalledAtUtc;
            """;
        cmd.Parameters.AddWithValue("$id", record.ComponentId.Trim());
        cmd.Parameters.AddWithValue("$ver", record.Version ?? string.Empty);
        cmd.Parameters.AddWithValue("$path", record.InstalledPath ?? string.Empty);
        cmd.Parameters.AddWithValue("$size", Math.Max(0, record.SizeBytes));
        cmd.Parameters.AddWithValue("$sha", (record.Sha256 ?? string.Empty).ToLowerInvariant());
        cmd.Parameters.AddWithValue("$lic", record.License ?? string.Empty);
        cmd.Parameters.AddWithValue("$dt", record.InstalledAtUtc.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string componentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(componentId))
            return;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM InstalledComponents WHERE ComponentId = $id;";
        cmd.Parameters.AddWithValue("$id", componentId.Trim());
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static InstalledComponentRecord ReadRecord(SqliteDataReader reader)
    {
        var dt = DateTime.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTime.UtcNow;

        return new InstalledComponentRecord
        {
            ComponentId = reader.GetString(0),
            Version = reader.GetString(1),
            InstalledPath = reader.GetString(2),
            SizeBytes = reader.GetInt64(3),
            Sha256 = reader.GetString(4),
            License = reader.GetString(5),
            InstalledAtUtc = dt
        };
    }
}

public sealed class SqliteCapturePresetRepository : ICapturePresetRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteCapturePresetRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS CapturePresets (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                PresetType TEXT NOT NULL,
                ConfigJson TEXT NOT NULL DEFAULT '{}',
                IsBuiltIn INTEGER NOT NULL DEFAULT 0,
                CreatedAtUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_CapturePresets_Type ON CapturePresets(PresetType);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CapturePreset>> GetAllAsync(
        CapturePresetType? presetType = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        if (presetType.HasValue)
        {
            cmd.CommandText = """
                SELECT Id, Name, PresetType, ConfigJson, IsBuiltIn, CreatedAtUtc
                FROM CapturePresets
                WHERE PresetType = $type
                ORDER BY IsBuiltIn DESC, Name COLLATE NOCASE ASC;
                """;
            cmd.Parameters.AddWithValue("$type", presetType.Value.ToString());
        }
        else
        {
            cmd.CommandText = """
                SELECT Id, Name, PresetType, ConfigJson, IsBuiltIn, CreatedAtUtc
                FROM CapturePresets
                ORDER BY PresetType ASC, IsBuiltIn DESC, Name COLLATE NOCASE ASC;
                """;
        }

        var list = new List<CapturePreset>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadPreset(reader));
        }
        return list;
    }

    public async Task<CapturePreset?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Name, PresetType, ConfigJson, IsBuiltIn, CreatedAtUtc
            FROM CapturePresets
            WHERE Id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadPreset(reader)
            : null;
    }

    public async Task UpsertAsync(CapturePreset preset, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO CapturePresets (Id, Name, PresetType, ConfigJson, IsBuiltIn, CreatedAtUtc)
            VALUES ($id, $name, $type, $json, $builtIn, $created)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                PresetType = excluded.PresetType,
                ConfigJson = excluded.ConfigJson,
                IsBuiltIn = excluded.IsBuiltIn;
            """;
        cmd.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(preset.Id) ? Guid.NewGuid().ToString("N") : preset.Id.Trim());
        cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(preset.Name) ? "Preset" : preset.Name.Trim());
        cmd.Parameters.AddWithValue("$type", preset.PresetType.ToString());
        cmd.Parameters.AddWithValue("$json", string.IsNullOrWhiteSpace(preset.ConfigJson) ? "{}" : preset.ConfigJson);
        cmd.Parameters.AddWithValue("$builtIn", preset.IsBuiltIn ? 1 : 0);
        cmd.Parameters.AddWithValue("$created", preset.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM CapturePresets WHERE Id = $id AND IsBuiltIn = 0;";
        cmd.Parameters.AddWithValue("$id", id.Trim());
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static CapturePreset ReadPreset(SqliteDataReader reader)
    {
        _ = Enum.TryParse<CapturePresetType>(reader.GetString(2), ignoreCase: true, out var presetType);
        var created = DateTime.TryParse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
            ? dt
            : DateTime.UtcNow;

        return new CapturePreset
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            PresetType = presetType,
            ConfigJson = reader.GetString(3),
            IsBuiltIn = reader.GetInt32(4) == 1,
            CreatedAtUtc = created
        };
    }
}

// ==================== v3.0 SQLITE REPOSITORIES (AUTOMATIONS, WATCH FOLDERS, BOOKMARKS, SCHEDULES) ====================

public sealed class SqliteAutomationRepository : IAutomationRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteAutomationRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS AutomationPipelines (
                    Id TEXT PRIMARY KEY,
                    Name TEXT NOT NULL,
                    Description TEXT NOT NULL DEFAULT '',
                    TriggerType TEXT NOT NULL DEFAULT 'Manual',
                    StepsJson TEXT NOT NULL DEFAULT '[]',
                    OutputDirectory TEXT NOT NULL DEFAULT '',
                    IsEnabled INTEGER NOT NULL DEFAULT 1,
                    IsBuiltIn INTEGER NOT NULL DEFAULT 0,
                    CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_AutomationPipelines_Trigger ON AutomationPipelines(TriggerType, IsEnabled);

                CREATE TABLE IF NOT EXISTS AutomationRuns (
                    Id TEXT PRIMARY KEY,
                    PipelineId TEXT NOT NULL,
                    PipelineName TEXT NOT NULL DEFAULT '',
                    InputSource TEXT NOT NULL DEFAULT '',
                    Status TEXT NOT NULL DEFAULT 'Pending',
                    StepStatesJson TEXT NOT NULL DEFAULT '[]',
                    FinalOutputPath TEXT,
                    StagingDirectory TEXT,
                    ProgressPercent REAL NOT NULL DEFAULT 0,
                    CurrentStepName TEXT NOT NULL DEFAULT '',
                    StartedAtUtc TEXT NOT NULL,
                    CompletedAtUtc TEXT,
                    ErrorSummary TEXT
                );
                CREATE INDEX IF NOT EXISTS IX_AutomationRuns_StartedAt ON AutomationRuns(StartedAtUtc DESC);
                CREATE INDEX IF NOT EXISTS IX_AutomationRuns_Pipeline ON AutomationRuns(PipelineId, StartedAtUtc DESC);
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AutomationPipeline>> GetPipelinesAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Name, Description, TriggerType, StepsJson, OutputDirectory, IsEnabled, IsBuiltIn, CreatedAtUtc, UpdatedAtUtc
            FROM AutomationPipelines
            ORDER BY IsBuiltIn DESC, Name COLLATE NOCASE ASC;
            """;

        var list = new List<AutomationPipeline>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(ReadPipeline(reader));
        return list;
    }

    public async Task<AutomationPipeline?> GetPipelineByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Name, Description, TriggerType, StepsJson, OutputDirectory, IsEnabled, IsBuiltIn, CreatedAtUtc, UpdatedAtUtc
            FROM AutomationPipelines
            WHERE Id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadPipeline(reader) : null;
    }

    public Task UpsertPipelineAsync(AutomationPipeline pipeline, CancellationToken cancellationToken = default)
    {
        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO AutomationPipelines (Id, Name, Description, TriggerType, StepsJson, OutputDirectory, IsEnabled, IsBuiltIn, CreatedAtUtc, UpdatedAtUtc)
                VALUES ($id, $name, $desc, $trigger, $steps, $outDir, $enabled, $builtIn, $created, $updated)
                ON CONFLICT(Id) DO UPDATE SET
                    Name = excluded.Name,
                    Description = excluded.Description,
                    TriggerType = excluded.TriggerType,
                    StepsJson = excluded.StepsJson,
                    OutputDirectory = excluded.OutputDirectory,
                    IsEnabled = excluded.IsEnabled,
                    IsBuiltIn = excluded.IsBuiltIn,
                    UpdatedAtUtc = excluded.UpdatedAtUtc;
                """;
            cmd.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(pipeline.Id) ? Guid.NewGuid().ToString("N") : pipeline.Id.Trim());
            cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(pipeline.Name) ? "Automation" : pipeline.Name.Trim());
            cmd.Parameters.AddWithValue("$desc", pipeline.Description ?? string.Empty);
            cmd.Parameters.AddWithValue("$trigger", pipeline.TriggerType.ToString());
            cmd.Parameters.AddWithValue("$steps", string.IsNullOrWhiteSpace(pipeline.StepsJson) ? "[]" : pipeline.StepsJson);
            cmd.Parameters.AddWithValue("$outDir", pipeline.OutputDirectory ?? string.Empty);
            cmd.Parameters.AddWithValue("$enabled", pipeline.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$builtIn", pipeline.IsBuiltIn ? 1 : 0);
            cmd.Parameters.AddWithValue("$created", pipeline.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$updated", pipeline.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task DeletePipelineAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Task.CompletedTask;

        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM AutomationPipelines WHERE Id = $id AND IsBuiltIn = 0;";
            cmd.Parameters.AddWithValue("$id", id.Trim());
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<AutomationRun>> GetRunsAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, PipelineId, PipelineName, InputSource, Status, StepStatesJson, FinalOutputPath, StagingDirectory, ProgressPercent, CurrentStepName, StartedAtUtc, CompletedAtUtc, ErrorSummary
            FROM AutomationRuns
            ORDER BY StartedAtUtc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));

        var list = new List<AutomationRun>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(ReadRun(reader));
        return list;
    }

    public async Task<AutomationRun?> GetRunByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, PipelineId, PipelineName, InputSource, Status, StepStatesJson, FinalOutputPath, StagingDirectory, ProgressPercent, CurrentStepName, StartedAtUtc, CompletedAtUtc, ErrorSummary
            FROM AutomationRuns
            WHERE Id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRun(reader) : null;
    }

    public Task UpsertRunAsync(AutomationRun run, CancellationToken cancellationToken = default)
    {
        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO AutomationRuns (Id, PipelineId, PipelineName, InputSource, Status, StepStatesJson, FinalOutputPath, StagingDirectory, ProgressPercent, CurrentStepName, StartedAtUtc, CompletedAtUtc, ErrorSummary)
                VALUES ($id, $pid, $pname, $src, $status, $steps, $finalOut, $stage, $prog, $curStep, $started, $completed, $err)
                ON CONFLICT(Id) DO UPDATE SET
                    PipelineName = excluded.PipelineName,
                    Status = excluded.Status,
                    StepStatesJson = excluded.StepStatesJson,
                    FinalOutputPath = excluded.FinalOutputPath,
                    StagingDirectory = excluded.StagingDirectory,
                    ProgressPercent = excluded.ProgressPercent,
                    CurrentStepName = excluded.CurrentStepName,
                    CompletedAtUtc = excluded.CompletedAtUtc,
                    ErrorSummary = excluded.ErrorSummary;
                """;
            cmd.Parameters.AddWithValue("$id", run.Id);
            cmd.Parameters.AddWithValue("$pid", run.PipelineId);
            cmd.Parameters.AddWithValue("$pname", run.PipelineName ?? string.Empty);
            cmd.Parameters.AddWithValue("$src", run.InputSource ?? string.Empty);
            cmd.Parameters.AddWithValue("$status", run.Status.ToString());
            cmd.Parameters.AddWithValue("$steps", string.IsNullOrWhiteSpace(run.StepStatesJson) ? "[]" : run.StepStatesJson);
            cmd.Parameters.AddWithValue("$finalOut", (object?)run.FinalOutputPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$stage", (object?)run.StagingDirectory ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$prog", Math.Clamp(run.ProgressPercent, 0, 100));
            cmd.Parameters.AddWithValue("$curStep", run.CurrentStepName ?? string.Empty);
            cmd.Parameters.AddWithValue("$started", run.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$completed", run.CompletedAtUtc.HasValue ? run.CompletedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$err", (object?)run.ErrorSummary ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task DeleteRunAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Task.CompletedTask;

        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM AutomationRuns WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id.Trim());
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task ClearCompletedRunsAsync(CancellationToken cancellationToken = default)
    {
        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM AutomationRuns WHERE Status IN ('Completed', 'Failed', 'Cancelled');";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    private static AutomationPipeline ReadPipeline(SqliteDataReader reader)
    {
        _ = Enum.TryParse<AutomationTriggerType>(reader.GetString(3), ignoreCase: true, out var trigger);
        var created = DateTime.TryParse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cdt) ? cdt : DateTime.UtcNow;
        var updated = DateTime.TryParse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var udt) ? udt : created;

        return new AutomationPipeline
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            Description = reader.GetString(2),
            TriggerType = trigger,
            StepsJson = reader.GetString(4),
            OutputDirectory = reader.GetString(5),
            IsEnabled = reader.GetInt32(6) == 1,
            IsBuiltIn = reader.GetInt32(7) == 1,
            CreatedAtUtc = created,
            UpdatedAtUtc = updated
        };
    }

    private static AutomationRun ReadRun(SqliteDataReader reader)
    {
        _ = Enum.TryParse<AutomationRunStatus>(reader.GetString(4), ignoreCase: true, out var status);
        var started = DateTime.TryParse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var sdt) ? sdt : DateTime.UtcNow;
        DateTime? completed = null;
        if (!reader.IsDBNull(11) && DateTime.TryParse(reader.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cdt))
            completed = cdt;

        return new AutomationRun
        {
            Id = reader.GetString(0),
            PipelineId = reader.GetString(1),
            PipelineName = reader.GetString(2),
            InputSource = reader.GetString(3),
            Status = status,
            StepStatesJson = reader.GetString(5),
            FinalOutputPath = reader.IsDBNull(6) ? null : reader.GetString(6),
            StagingDirectory = reader.IsDBNull(7) ? null : reader.GetString(7),
            ProgressPercent = reader.GetDouble(8),
            CurrentStepName = reader.GetString(9),
            StartedAtUtc = started,
            CompletedAtUtc = completed,
            ErrorSummary = reader.IsDBNull(12) ? null : reader.GetString(12)
        };
    }
}

public sealed class SqliteWatchFolderRepository : IWatchFolderRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteWatchFolderRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS WatchFolders (
                    Id TEXT PRIMARY KEY,
                    FolderPath TEXT NOT NULL,
                    PipelineId TEXT NOT NULL,
                    FilePattern TEXT NOT NULL DEFAULT '*.*',
                    IncludeSubfolders INTEGER NOT NULL DEFAULT 0,
                    IsEnabled INTEGER NOT NULL DEFAULT 1,
                    LastProcessedUtc TEXT
                );
                CREATE INDEX IF NOT EXISTS IX_WatchFolders_Enabled ON WatchFolders(IsEnabled);
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WatchFolderRule>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, FolderPath, PipelineId, FilePattern, IncludeSubfolders, IsEnabled, LastProcessedUtc
            FROM WatchFolders
            ORDER BY FolderPath COLLATE NOCASE ASC;
            """;

        var list = new List<WatchFolderRule>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(ReadRule(reader));
        return list;
    }

    public async Task<WatchFolderRule?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, FolderPath, PipelineId, FilePattern, IncludeSubfolders, IsEnabled, LastProcessedUtc
            FROM WatchFolders
            WHERE Id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRule(reader) : null;
    }

    public Task UpsertAsync(WatchFolderRule rule, CancellationToken cancellationToken = default)
    {
        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO WatchFolders (Id, FolderPath, PipelineId, FilePattern, IncludeSubfolders, IsEnabled, LastProcessedUtc)
                VALUES ($id, $folder, $pid, $pattern, $sub, $enabled, $lastProc)
                ON CONFLICT(Id) DO UPDATE SET
                    FolderPath = excluded.FolderPath,
                    PipelineId = excluded.PipelineId,
                    FilePattern = excluded.FilePattern,
                    IncludeSubfolders = excluded.IncludeSubfolders,
                    IsEnabled = excluded.IsEnabled,
                    LastProcessedUtc = COALESCE(excluded.LastProcessedUtc, WatchFolders.LastProcessedUtc);
                """;
            cmd.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id.Trim());
            cmd.Parameters.AddWithValue("$folder", rule.FolderPath.Trim());
            cmd.Parameters.AddWithValue("$pid", rule.PipelineId.Trim());
            cmd.Parameters.AddWithValue("$pattern", string.IsNullOrWhiteSpace(rule.FilePattern) ? "*.*" : rule.FilePattern.Trim());
            cmd.Parameters.AddWithValue("$sub", rule.IncludeSubfolders ? 1 : 0);
            cmd.Parameters.AddWithValue("$enabled", rule.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$lastProc", rule.LastProcessedUtc.HasValue ? rule.LastProcessedUtc.Value.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task UpdateLastProcessedAsync(string id, DateTime processedUtc, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Task.CompletedTask;

        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE WatchFolders SET LastProcessedUtc = $dt WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$dt", processedUtc.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$id", id.Trim());
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Task.CompletedTask;

        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM WatchFolders WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id.Trim());
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    private static WatchFolderRule ReadRule(SqliteDataReader reader)
    {
        DateTime? lastProc = null;
        if (!reader.IsDBNull(6) && DateTime.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
            lastProc = dt;

        return new WatchFolderRule
        {
            Id = reader.GetString(0),
            FolderPath = reader.GetString(1),
            PipelineId = reader.GetString(2),
            FilePattern = reader.GetString(3),
            IncludeSubfolders = reader.GetInt32(4) == 1,
            IsEnabled = reader.GetInt32(5) == 1,
            LastProcessedUtc = lastProc
        };
    }
}

public sealed class SqliteBookmarksRepository : IBookmarksRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteBookmarksRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS Bookmarks (
                    Id TEXT PRIMARY KEY,
                    Url TEXT NOT NULL,
                    NormalizedUrl TEXT NOT NULL,
                    Title TEXT NOT NULL DEFAULT '',
                    PlatformId TEXT NOT NULL DEFAULT 'generic',
                    PlatformName TEXT NOT NULL DEFAULT 'Web',
                    ThumbnailPath TEXT,
                    FolderTag TEXT NOT NULL DEFAULT '',
                    Notes TEXT NOT NULL DEFAULT '',
                    CreatedAtUtc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_Bookmarks_NormalizedUrl ON Bookmarks(NormalizedUrl COLLATE NOCASE);
                CREATE INDEX IF NOT EXISTS IX_Bookmarks_FolderTag ON Bookmarks(FolderTag COLLATE NOCASE);
                CREATE INDEX IF NOT EXISTS IX_Bookmarks_CreatedAt ON Bookmarks(CreatedAtUtc DESC);
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<BookmarkItem>> QueryAsync(
        string? search = null,
        string? folderTag = null,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        var clauses = new List<string>();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var escaped = search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            clauses.Add(@"(Title LIKE $search ESCAPE '\' OR Url LIKE $search ESCAPE '\' OR PlatformName LIKE $search ESCAPE '\' OR FolderTag LIKE $search ESCAPE '\' OR Notes LIKE $search ESCAPE '\')");
            cmd.Parameters.AddWithValue("$search", $"%{escaped}%");
        }

        if (!string.IsNullOrWhiteSpace(folderTag) && !folderTag.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            clauses.Add("FolderTag = $tag COLLATE NOCASE");
            cmd.Parameters.AddWithValue("$tag", folderTag.Trim());
        }

        var where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;
        cmd.CommandText = $"""
            SELECT Id, Url, NormalizedUrl, Title, PlatformId, PlatformName, ThumbnailPath, FolderTag, Notes, CreatedAtUtc
            FROM Bookmarks
            {where}
            ORDER BY CreatedAtUtc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));

        var list = new List<BookmarkItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(ReadBookmark(reader));
        return list;
    }

    public async Task<IReadOnlyList<string>> GetFolderTagsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT FolderTag
            FROM Bookmarks
            WHERE TRIM(FolderTag) <> ''
            ORDER BY FolderTag COLLATE NOCASE ASC;
            """;

        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(reader.GetString(0));
        return list;
    }

    public async Task<BookmarkItem?> FindByUrlAsync(string url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var norm = UrlValidator.CanonicalizeUrlKey(url);
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Url, NormalizedUrl, Title, PlatformId, PlatformName, ThumbnailPath, FolderTag, Notes, CreatedAtUtc
            FROM Bookmarks
            WHERE NormalizedUrl = $norm COLLATE NOCASE OR Url = $url COLLATE NOCASE
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$norm", norm);
        cmd.Parameters.AddWithValue("$url", url.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadBookmark(reader) : null;
    }

    public async Task<BookmarkItem?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Url, NormalizedUrl, Title, PlatformId, PlatformName, ThumbnailPath, FolderTag, Notes, CreatedAtUtc
            FROM Bookmarks
            WHERE Id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadBookmark(reader) : null;
    }

    public Task UpsertAsync(BookmarkItem bookmark, CancellationToken cancellationToken = default)
    {
        var normUrl = string.IsNullOrWhiteSpace(bookmark.NormalizedUrl)
            ? UrlValidator.CanonicalizeUrlKey(bookmark.Url)
            : bookmark.NormalizedUrl.Trim();

        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Bookmarks (Id, Url, NormalizedUrl, Title, PlatformId, PlatformName, ThumbnailPath, FolderTag, Notes, CreatedAtUtc)
                VALUES ($id, $url, $norm, $title, $pid, $pname, $thumb, $tag, $notes, $created)
                ON CONFLICT(Id) DO UPDATE SET
                    Url = excluded.Url,
                    NormalizedUrl = excluded.NormalizedUrl,
                    Title = excluded.Title,
                    PlatformId = excluded.PlatformId,
                    PlatformName = excluded.PlatformName,
                    ThumbnailPath = COALESCE(excluded.ThumbnailPath, Bookmarks.ThumbnailPath),
                    FolderTag = excluded.FolderTag,
                    Notes = excluded.Notes;
                """;
            cmd.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(bookmark.Id) ? Guid.NewGuid().ToString("N") : bookmark.Id.Trim());
            cmd.Parameters.AddWithValue("$url", bookmark.Url.Trim());
            cmd.Parameters.AddWithValue("$norm", normUrl);
            cmd.Parameters.AddWithValue("$title", string.IsNullOrWhiteSpace(bookmark.Title) ? bookmark.Url.Trim() : bookmark.Title.Trim());
            cmd.Parameters.AddWithValue("$pid", string.IsNullOrWhiteSpace(bookmark.PlatformId) ? "generic" : bookmark.PlatformId.Trim());
            cmd.Parameters.AddWithValue("$pname", string.IsNullOrWhiteSpace(bookmark.PlatformName) ? "Web" : bookmark.PlatformName.Trim());
            cmd.Parameters.AddWithValue("$thumb", (object?)bookmark.ThumbnailPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tag", (bookmark.FolderTag ?? string.Empty).Trim());
            cmd.Parameters.AddWithValue("$notes", (bookmark.Notes ?? string.Empty).Trim());
            cmd.Parameters.AddWithValue("$created", bookmark.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Task.CompletedTask;

        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM Bookmarks WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id.Trim());
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task DeleteBatchAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
    {
        var list = ids.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0)
            return Task.CompletedTask;

        return _factory.RunWriteAsync(async conn =>
        {
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM Bookmarks WHERE Id = $id;";
                var param = cmd.Parameters.Add("$id", SqliteType.Text);
                foreach (var id in list)
                {
                    param.Value = id;
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken);
    }

    private static BookmarkItem ReadBookmark(SqliteDataReader reader)
    {
        var created = DateTime.TryParse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt : DateTime.UtcNow;
        return new BookmarkItem
        {
            Id = reader.GetString(0),
            Url = reader.GetString(1),
            NormalizedUrl = reader.GetString(2),
            Title = reader.GetString(3),
            PlatformId = reader.GetString(4),
            PlatformName = reader.GetString(5),
            ThumbnailPath = reader.IsDBNull(6) ? null : reader.GetString(6),
            FolderTag = reader.GetString(7),
            Notes = reader.GetString(8),
            CreatedAtUtc = created
        };
    }
}

public sealed class SqliteScheduledDownloadsRepository : IScheduledDownloadsRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteScheduledDownloadsRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS ScheduledDownloads (
                    Id TEXT PRIMARY KEY,
                    Title TEXT NOT NULL DEFAULT '',
                    Url TEXT NOT NULL DEFAULT '',
                    RequestJson TEXT NOT NULL,
                    ScheduledForUtc TEXT NOT NULL,
                    Recurrence TEXT NOT NULL DEFAULT 'Once',
                    PostQueueAction TEXT NOT NULL DEFAULT 'None',
                    SpeedLimitKbps INTEGER NOT NULL DEFAULT 0,
                    Status TEXT NOT NULL DEFAULT 'Pending',
                    LastRunUtc TEXT,
                    ErrorMessage TEXT,
                    CreatedAtUtc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_ScheduledDownloads_StatusDue ON ScheduledDownloads(Status, ScheduledForUtc ASC);
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScheduledDownloadItem>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Title, Url, RequestJson, ScheduledForUtc, Recurrence, PostQueueAction, SpeedLimitKbps, Status, LastRunUtc, ErrorMessage, CreatedAtUtc
            FROM ScheduledDownloads
            ORDER BY ScheduledForUtc ASC;
            """;

        var list = new List<ScheduledDownloadItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(ReadItem(reader));
        return list;
    }

    public async Task<IReadOnlyList<ScheduledDownloadItem>> GetDuePendingAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Title, Url, RequestJson, ScheduledForUtc, Recurrence, PostQueueAction, SpeedLimitKbps, Status, LastRunUtc, ErrorMessage, CreatedAtUtc
            FROM ScheduledDownloads
            WHERE Status = 'Pending' AND ScheduledForUtc <= $now
            ORDER BY ScheduledForUtc ASC;
            """;
        cmd.Parameters.AddWithValue("$now", nowUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

        var list = new List<ScheduledDownloadItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(ReadItem(reader));
        return list;
    }

    public async Task<ScheduledDownloadItem?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        await using var conn = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Title, Url, RequestJson, ScheduledForUtc, Recurrence, PostQueueAction, SpeedLimitKbps, Status, LastRunUtc, ErrorMessage, CreatedAtUtc
            FROM ScheduledDownloads
            WHERE Id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadItem(reader) : null;
    }

    public Task UpsertAsync(ScheduledDownloadItem item, CancellationToken cancellationToken = default)
    {
        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ScheduledDownloads (Id, Title, Url, RequestJson, ScheduledForUtc, Recurrence, PostQueueAction, SpeedLimitKbps, Status, LastRunUtc, ErrorMessage, CreatedAtUtc)
                VALUES ($id, $title, $url, $reqJson, $schedFor, $rec, $postAct, $speed, $status, $lastRun, $err, $created)
                ON CONFLICT(Id) DO UPDATE SET
                    Title = excluded.Title,
                    Url = excluded.Url,
                    RequestJson = excluded.RequestJson,
                    ScheduledForUtc = excluded.ScheduledForUtc,
                    Recurrence = excluded.Recurrence,
                    PostQueueAction = excluded.PostQueueAction,
                    SpeedLimitKbps = excluded.SpeedLimitKbps,
                    Status = excluded.Status,
                    LastRunUtc = excluded.LastRunUtc,
                    ErrorMessage = excluded.ErrorMessage;
                """;
            cmd.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id.Trim());
            cmd.Parameters.AddWithValue("$title", item.Title ?? string.Empty);
            cmd.Parameters.AddWithValue("$url", item.Url ?? string.Empty);
            cmd.Parameters.AddWithValue("$reqJson", string.IsNullOrWhiteSpace(item.RequestJson) ? "{}" : item.RequestJson);
            cmd.Parameters.AddWithValue("$schedFor", item.ScheduledForUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$rec", item.Recurrence.ToString());
            cmd.Parameters.AddWithValue("$postAct", item.PostQueueAction.ToString());
            cmd.Parameters.AddWithValue("$speed", Math.Max(0, item.SpeedLimitKbps));
            cmd.Parameters.AddWithValue("$status", item.Status.ToString());
            cmd.Parameters.AddWithValue("$lastRun", item.LastRunUtc.HasValue ? item.LastRunUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$err", (object?)item.ErrorMessage ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", item.CreatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Task.CompletedTask;

        return _factory.RunWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM ScheduledDownloads WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id.Trim());
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    private static ScheduledDownloadItem ReadItem(SqliteDataReader reader)
    {
        var sched = DateTime.TryParse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var sdt) ? sdt : DateTime.UtcNow;
        _ = Enum.TryParse<ScheduleRecurrence>(reader.GetString(5), ignoreCase: true, out var rec);
        _ = Enum.TryParse<PostQueueAction>(reader.GetString(6), ignoreCase: true, out var postAct);
        _ = Enum.TryParse<ScheduledDownloadStatus>(reader.GetString(8), ignoreCase: true, out var status);
        DateTime? lastRun = null;
        if (!reader.IsDBNull(9) && DateTime.TryParse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ldt))
            lastRun = ldt;
        var created = DateTime.TryParse(reader.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cdt) ? cdt : DateTime.UtcNow;

        return new ScheduledDownloadItem
        {
            Id = reader.GetString(0),
            Title = reader.GetString(1),
            Url = reader.GetString(2),
            RequestJson = reader.GetString(3),
            ScheduledForUtc = sched,
            Recurrence = rec,
            PostQueueAction = postAct,
            SpeedLimitKbps = reader.GetInt32(7),
            Status = status,
            LastRunUtc = lastRun,
            ErrorMessage = reader.IsDBNull(10) ? null : reader.GetString(10),
            CreatedAtUtc = created
        };
    }
}
