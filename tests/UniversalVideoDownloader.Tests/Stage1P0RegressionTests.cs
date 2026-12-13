using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Capture;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using Xunit;

namespace UniversalVideoDownloader.Tests;

/// <summary>
/// Regression tests for Stage 1 (P0) audit findings:
/// BUG-004 (partial cleanup ownership &amp; staging isolation),
/// BUG-001 (lyrics &amp; auxiliary sidecar isolation + duplicate policy),
/// BUG-002 (video concatenation input protection across all inputs),
/// BUG-003 (screen recorder Skip policy &amp; exclusive temp recording).
/// </summary>
public sealed class Stage1P0RegressionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;

    public Stage1P0RegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "uvd-stage1-p0-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(Path.Combine(_tempDir, "appdata"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string Sha256Hex(string filePath) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(filePath)));

    private static Dictionary<string, string> SnapshotHashes(IEnumerable<string> paths) =>
        paths.ToDictionary(p => p, Sha256Hex, StringComparer.OrdinalIgnoreCase);

    private static void AssertHashesUnchanged(Dictionary<string, string> before)
    {
        foreach (var (path, expectedHash) in before)
        {
            Assert.True(File.Exists(path), $"Protected sentinel file was deleted: {path}");
            Assert.Equal(expectedHash, Sha256Hex(path));
        }
    }

    private static async Task<DownloadJob> WaitForJobStatusAsync(
        DownloadManager dm,
        string jobId,
        TimeSpan timeout,
        params DownloadStatus[] desiredStatuses)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var job = dm.GetSnapshot().FirstOrDefault(j => j.Id == jobId);
            if (job is not null && desiredStatuses.Contains(job.Status))
                return job;
            await Task.Delay(25);
        }

        var last = dm.GetSnapshot().FirstOrDefault(j => j.Id == jobId);
        throw new TimeoutException($"Timed out waiting for job {jobId}. Last status: {last?.Status}");
    }

    // ==================== BUG-004: Partial cleanup ownership & staging isolation ====================

    [Fact]
    public void Bug004_CleanupPartialFiles_DeletesOnlyExactKnownPartialsAndIgnoresParentFolderNames()
    {
        var dir = Path.Combine(_tempDir, "bug004_direct");
        Directory.CreateDirectory(dir);

        var exactPart = Path.Combine(dir, "clipe.mp4.part");
        var exactYtdl = Path.Combine(dir, "clipe.mp4.ytdl");
        var exactFrag = Path.Combine(dir, "clipe.mp4.part-Frag12");
        var exactFragPart = Path.Combine(dir, "clipe.mp4.part-Frag13.part");

        var siblingLangPart = Path.Combine(dir, "clipe.en.mp4.part");
        var userDocWithMarker = Path.Combine(dir, "clipe.part-Frag-revisao.txt");
        var userDocExactPrefix = Path.Combine(dir, "clipe.mp4.part-Frag-revisao.txt");
        var siblingOriginal = Path.Combine(dir, "clipe.original.mp4");
        var finalClip = Path.Combine(dir, "clipe.mp4");

        File.WriteAllText(exactPart, "exact-part");
        File.WriteAllText(exactYtdl, "exact-ytdl");
        File.WriteAllText(exactFrag, "exact-frag");
        File.WriteAllText(exactFragPart, "exact-frag-part");
        File.WriteAllText(siblingLangPart, "other-task-part");
        File.WriteAllText(userDocWithMarker, "important-review-notes");
        File.WriteAllText(userDocExactPrefix, "important-review-notes-2");
        File.WriteAllText(siblingOriginal, "original-video-bytes");
        File.WriteAllText(finalClip, "final-video-bytes");

        var protectedHashes = SnapshotHashes([
            siblingLangPart, userDocWithMarker, userDocExactPrefix, siblingOriginal, finalClip
        ]);

        DownloadManager.CleanupPartialFiles(finalClip);

        Assert.False(File.Exists(exactPart));
        Assert.False(File.Exists(exactYtdl));
        Assert.False(File.Exists(exactFrag));
        Assert.False(File.Exists(exactFragPart));
        AssertHashesUnchanged(protectedHashes);

        // Directory name containing ".part-Frag" must NEVER cause deletion of the final file
        var fragDir = Path.Combine(_tempDir, "versao.part-Frag");
        Directory.CreateDirectory(fragDir);
        var finalInFragDir = Path.Combine(fragDir, "teste.mp4");
        var noteInFragDir = Path.Combine(fragDir, "teste.notas.txt");
        File.WriteAllText(finalInFragDir, "final-media-in-frag-dir");
        File.WriteAllText(noteInFragDir, "notes-in-frag-dir");
        var fragDirHashes = SnapshotHashes([finalInFragDir, noteInFragDir]);

        DownloadManager.CleanupPartialFiles(finalInFragDir);

        AssertHashesUnchanged(fragDirHashes);
    }

    [Fact]
    public async Task Bug004_CancelQueuedAndActiveJobs_InFragNamedFolder_PreservesAllNeighborSentinels()
    {
        var outDir = Path.Combine(_tempDir, "versao.part-Frag");
        Directory.CreateDirectory(outDir);

        // Pre-existing third-party sentinels sharing the exact stem AND even the ".mp4.part" name
        var sentinelExactPart = Path.Combine(outDir, "clipe.mp4.part");
        var sentinelLangPart = Path.Combine(outDir, "clipe.en.mp4.part");
        var sentinelFragTxt = Path.Combine(outDir, "clipe.part-Frag-revisao.txt");
        var sentinelOriginal = Path.Combine(outDir, "clipe.original.mp4");
        var sentinelFinal = Path.Combine(outDir, "teste.mp4");
        File.WriteAllText(sentinelExactPart, "third-party-part");
        File.WriteAllText(sentinelLangPart, "third-party-lang-part");
        File.WriteAllText(sentinelFragTxt, "third-party-review");
        File.WriteAllText(sentinelOriginal, "third-party-original");
        File.WriteAllText(sentinelFinal, "third-party-final");
        var sentinelHashes = SnapshotHashes([
            sentinelExactPart, sentinelLangPart, sentinelFragTxt, sentinelOriginal, sentinelFinal
        ]);

        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        await settings.LoadAsync();
        settings.Current.MaxConcurrentDownloads = 1;
        settings.Current.AutoRetryAttempts = 0;

        var factory = new SqliteConnectionFactory(_paths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        using var runner = new ProcessRunner();
        var activeStartedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new StreamingMockHandler(activeStartedTcs));
        var deps = new DependencyManager(_paths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var thumbs = new ThumbnailCache(_paths, http);
        var dm = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, thumbs, runner, http, logger);
        await dm.InitializeAndRestoreQueueAsync();

        try
        {
            // Job 1 starts downloading immediately (occupies the single concurrency slot)
            var activeJob = await dm.EnqueueAsync(new DownloadRequest
            {
                Url = "https://example.org/slow-active",
                DirectMediaUrl = "https://example.org/slow-active",
                DirectMediaExtension = "mp4",
                Title = "clipe",
                Mode = DownloadMode.QuickMp4,
                OutputDirectory = outDir,
                DuplicatePolicy = DuplicateFilePolicy.AutoRename
            });

            // Job 2 remains strictly Queued while Job 1 is active
            var queuedJob = await dm.EnqueueAsync(new DownloadRequest
            {
                Url = "https://example.org/slow-queued",
                DirectMediaUrl = "https://example.org/slow-queued",
                DirectMediaExtension = "mp4",
                Title = "teste",
                Mode = DownloadMode.QuickMp4,
                OutputDirectory = outDir,
                DuplicatePolicy = DuplicateFilePolicy.AutoRename
            });

            await activeStartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(80); // let active job write partial bytes into its own private staging dir

            var activeStagingDir = DownloadManager.GetJobStagingDirectory(outDir, activeJob.Id);
            Assert.True(Directory.Exists(activeStagingDir), "Active job must isolate partial files in its own staging directory");

            // 1. Cancel the Queued-only job first -> must touch ZERO files in outDir
            await dm.CancelAsync(queuedJob.Id);
            var cancelledQueued = await WaitForJobStatusAsync(dm, queuedJob.Id, TimeSpan.FromSeconds(5), DownloadStatus.Cancelled);
            Assert.Equal(DownloadStatus.Cancelled, cancelledQueued.Status);
            AssertHashesUnchanged(sentinelHashes);
            Assert.True(Directory.Exists(activeStagingDir), "Cancelling a queued job must not delete another job's staging directory");

            // 2. Cancel the Active job -> must delete ONLY its own staging directory and preserve every sentinel
            await dm.CancelAsync(activeJob.Id);
            var cancelledActive = await WaitForJobStatusAsync(dm, activeJob.Id, TimeSpan.FromSeconds(5), DownloadStatus.Cancelled);
            Assert.Equal(DownloadStatus.Cancelled, cancelledActive.Status);

            Assert.False(Directory.Exists(activeStagingDir), "Active job's own staging directory must be cleaned on cancel");
            AssertHashesUnchanged(sentinelHashes);
        }
        finally
        {
            await dm.ShutdownAsync();
        }
    }

    [Fact]
    public async Task Bug004_PauseRestartAndCancelOrResume_TracksOwnedStagingAcrossRestartsAndRecovers416()
    {
        var outDir = Path.Combine(_tempDir, "bug004_resume");
        Directory.CreateDirectory(outDir);

        var sentinel = Path.Combine(outDir, "resumeclip.mp4.part");
        File.WriteAllText(sentinel, "unrelated-part-sentinel");
        var sentinelHash = Sha256Hex(sentinel);

        var payload = new byte[128 * 1024];
        new Random(42).NextBytes(payload);

        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        await settings.LoadAsync();
        settings.Current.MaxConcurrentDownloads = 2;
        settings.Current.AutoRetryAttempts = 0;

        var factory = new SqliteConnectionFactory(_paths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        using var runner = new ProcessRunner();
        var chunkWrittenTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ResumableMockHandler(payload, chunkWrittenTcs);
        using var http = new HttpClient(handler);
        var deps = new DependencyManager(_paths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var thumbs = new ThumbnailCache(_paths, http);

        var dm1 = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, thumbs, runner, http, logger);
        await dm1.InitializeAndRestoreQueueAsync();

        var jobToCancelAfterRestart = await dm1.EnqueueAsync(new DownloadRequest
        {
            Url = "https://example.org/slow-pause",
            DirectMediaUrl = "https://example.org/slow-pause",
            DirectMediaExtension = "mp4",
            Title = "resumeclip",
            Mode = DownloadMode.QuickMp4,
            OutputDirectory = outDir
        });

        await chunkWrittenTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(80);
        await dm1.PauseAsync(jobToCancelAfterRestart.Id);
        await WaitForJobStatusAsync(dm1, jobToCancelAfterRestart.Id, TimeSpan.FromSeconds(5), DownloadStatus.Paused);

        var stagingDir = DownloadManager.GetJobStagingDirectory(outDir, jobToCancelAfterRestart.Id);
        Assert.True(Directory.Exists(stagingDir), "Paused job must retain its own private staging directory for resume");
        await dm1.ShutdownAsync();

        // Simulate app restart: new DownloadManager restores Paused job from SQLite and cancels it cleanly
        var dm2 = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, thumbs, runner, http, logger);
        await dm2.InitializeAndRestoreQueueAsync();
        await dm2.CancelAsync(jobToCancelAfterRestart.Id);
        await WaitForJobStatusAsync(dm2, jobToCancelAfterRestart.Id, TimeSpan.FromSeconds(5), DownloadStatus.Cancelled);

        Assert.False(Directory.Exists(stagingDir), "Cancelling a restored paused job must remove its owned staging directory");
        Assert.Equal(sentinelHash, Sha256Hex(sentinel));

        // Verify real HTTP 416 recovery on a job's own oversized staged partial file
        var job416 = new DownloadJob
        {
            Url = "https://example.org/range-416",
            Title = "recover416",
            FileName = "recover416.mp4",
            OutputFilePath = Path.Combine(outDir, "recover416.mp4"),
            Status = DownloadStatus.Paused,
            RequestJson = System.Text.Json.JsonSerializer.Serialize(new DownloadRequest
            {
                Url = "https://example.org/range-416",
                DirectMediaUrl = "https://example.org/range-416",
                DirectMediaExtension = "mp4",
                Title = "recover416",
                Mode = DownloadMode.QuickMp4,
                OutputDirectory = outDir
            }, new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })
        };
        await queueRepo.UpsertAsync(job416);

        var job416Staging = DownloadManager.GetJobStagingDirectory(outDir, job416.Id);
        Directory.CreateDirectory(job416Staging);
        File.WriteAllBytes(Path.Combine(job416Staging, "download.mp4.part"), new byte[payload.Length + 5000]);

        var dm3 = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, thumbs, runner, http, logger);
        await dm3.InitializeAndRestoreQueueAsync();
        await dm3.ResumeAsync(job416.Id);
        var done416 = await WaitForJobStatusAsync(dm3, job416.Id, TimeSpan.FromSeconds(5), DownloadStatus.Completed, DownloadStatus.Failed);
        await dm3.ShutdownAsync();

        Assert.Equal(DownloadStatus.Completed, done416.Status);
        Assert.True(handler.Saw416Recovery, "Expected real HTTP 416 Range rejection followed by clean byte-0 restart");
        Assert.True(File.Exists(done416.OutputFilePath));
        Assert.Equal(payload, File.ReadAllBytes(done416.OutputFilePath!));
        Assert.False(Directory.Exists(job416Staging));
        Assert.Equal(sentinelHash, Sha256Hex(sentinel));
    }

    // ==================== BUG-001: Lyrics & auxiliary sidecar isolation ====================

    [Theory]
    [InlineData(false, DuplicateFilePolicy.AutoRename)]
    [InlineData(false, DuplicateFilePolicy.Skip)]
    [InlineData(false, DuplicateFilePolicy.Overwrite)]
    [InlineData(true, DuplicateFilePolicy.AutoRename)]
    [InlineData(true, DuplicateFilePolicy.Skip)]
    [InlineData(true, DuplicateFilePolicy.Overwrite)]
    public async Task Bug001_AudioDownloadWithSaveLyrics_PreservesNeighborSubtitlesAndHonorsDuplicatePolicy(
        bool hasExplicitLyrics,
        DuplicateFilePolicy policy)
    {
        var outDir = Path.Combine(_tempDir, $"bug001_{hasExplicitLyrics}_{policy}");
        Directory.CreateDirectory(outDir);

        // Pre-existing neighbor sentinels in two languages plus existing .txt and .lrc files
        var enSrt = Path.Combine(outDir, "song.en.srt");
        var ptVtt = Path.Combine(outDir, "song.pt.vtt");
        var notesVtt = Path.Combine(outDir, "song.notes.vtt");
        var origTxt = Path.Combine(outDir, "song.txt");
        var origLrc = Path.Combine(outDir, "song.lrc");

        File.WriteAllText(enSrt, "1\n00:00:00,000 --> 00:00:01,000\nEnglish sentinel subtitle\n");
        File.WriteAllText(ptVtt, "WEBVTT\n\n00:00:00.000 --> 00:00:01.000\nLegenda sentinela PT\n");
        File.WriteAllText(notesVtt, "WEBVTT\n\n00:00:00.000 --> 00:00:01.000\nPersonal annotations\n");
        File.WriteAllText(origTxt, "ORIGINAL_PERSONAL_TXT");
        File.WriteAllText(origLrc, "ORIGINAL_PERSONAL_LRC");

        var alwaysProtected = SnapshotHashes([enSrt, ptVtt, notesVtt, origLrc]);
        var origTxtHash = Sha256Hex(origTxt);

        var wavBytes = BuildMinimalWavBytes();
        var logger = new DiagnosticsLogger(_paths);
        var settings = new SettingsService(_paths);
        await settings.LoadAsync();
        settings.Current.AutoRetryAttempts = 0;

        var dbPaths = new AppPaths(Path.Combine(_tempDir, $"appdata_bug001_{hasExplicitLyrics}_{policy}"));
        var factory = new SqliteConnectionFactory(dbPaths);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        var historyRepo = new SqliteHistoryRepository(factory);
        using var runner = new ProcessRunner();
        using var http = new HttpClient(new StaticBytesMockHandler(wavBytes, "audio/wav"));
        var deps = new DependencyManager(dbPaths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var thumbs = new ThumbnailCache(dbPaths, http);
        var dm = new DownloadManager(queueRepo, historyRepo, settings, deps, hw, thumbs, runner, http, logger);
        await dm.InitializeAndRestoreQueueAsync();

        try
        {
            var job = await dm.EnqueueAsync(new DownloadRequest
            {
                Url = "https://example.org/song.wav",
                DirectMediaUrl = "https://example.org/song.wav",
                DirectMediaExtension = "wav",
                Title = "song",
                Mode = DownloadMode.AudioOnly,
                MediaKind = MediaKind.Audio,
                PreserveOriginalAudioQuality = true,
                SaveLyrics = true,
                LyricsText = hasExplicitLyrics ? "New track lyrics line 1" : null,
                DownloadSubtitles = false,
                OutputDirectory = outDir,
                DuplicatePolicy = policy
            });

            var done = await WaitForJobStatusAsync(dm, job.Id, TimeSpan.FromSeconds(5), DownloadStatus.Completed, DownloadStatus.Failed);
            Assert.Equal(DownloadStatus.Completed, done.Status);
            Assert.True(File.Exists(done.OutputFilePath));
            Assert.Equal(wavBytes, File.ReadAllBytes(done.OutputFilePath!));

            // Neighbor subtitles in both languages and .lrc must ALWAYS remain byte-identical
            AssertHashesUnchanged(alwaysProtected);

            if (!hasExplicitLyrics)
            {
                // No lyrics produced by this task -> existing .txt must NEVER be modified
                Assert.Equal(origTxtHash, Sha256Hex(origTxt));
            }
            else if (policy == DuplicateFilePolicy.AutoRename)
            {
                Assert.Equal(origTxtHash, Sha256Hex(origTxt));
                var renamedTxt = Path.Combine(outDir, "song (1).txt");
                Assert.True(File.Exists(renamedTxt), "AutoRename must write new lyrics to song (1).txt");
                Assert.Equal("New track lyrics line 1", File.ReadAllText(renamedTxt));
            }
            else if (policy == DuplicateFilePolicy.Skip)
            {
                Assert.Equal(origTxtHash, Sha256Hex(origTxt));
                Assert.False(File.Exists(Path.Combine(outDir, "song (1).txt")));
            }
            else if (policy == DuplicateFilePolicy.Overwrite)
            {
                Assert.Equal("New track lyrics line 1", File.ReadAllText(origTxt));
            }

            // No leftover private staging directories after completion
            Assert.Empty(Directory.GetDirectories(outDir, ".d2u_job_*"));
        }
        finally
        {
            await dm.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(DuplicateFilePolicy.AutoRename)]
    [InlineData(DuplicateFilePolicy.Skip)]
    [InlineData(DuplicateFilePolicy.Overwrite)]
    public async Task Bug001_StagedSubtitlesToLyricsAndPromotion_UsesOnlyOwnedWorkDirAndRespectsPolicy(DuplicateFilePolicy policy)
    {
        var outDir = Path.Combine(_tempDir, $"bug001_staged_{policy}");
        Directory.CreateDirectory(outDir);

        // Pre-existing neighbor files in targetDir (two languages + .lrc)
        var neighborEn = Path.Combine(outDir, "track.en.srt");
        var neighborPt = Path.Combine(outDir, "track.pt.vtt");
        var neighborLrc = Path.Combine(outDir, "track.lrc");
        File.WriteAllText(neighborEn, "1\n00:00:00,000 --> 00:00:01,000\nNeighbor EN\n");
        File.WriteAllText(neighborPt, "WEBVTT\n\n00:00:00.000 --> 00:00:01.000\nNeighbor PT\n");
        File.WriteAllText(neighborLrc, "NEIGHBOR_LRC");
        var neighborSubHashes = SnapshotHashes([neighborEn, neighborPt]);
        var neighborLrcHash = Sha256Hex(neighborLrc);

        var dbPaths = new AppPaths(Path.Combine(_tempDir, $"appdata_bug001_staged_{policy}"));
        var logger = new DiagnosticsLogger(dbPaths);
        var settings = new SettingsService(dbPaths);
        await settings.LoadAsync();
        var factory = new SqliteConnectionFactory(dbPaths);
        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var dm = new DownloadManager(
            new SqliteDownloadQueueRepository(factory),
            new SqliteHistoryRepository(factory),
            settings,
            new DependencyManager(dbPaths, settings, runner, http, logger),
            new HardwareAccelerationDetector(runner, logger),
            new ThumbnailCache(dbPaths, http),
            runner,
            http,
            logger);

        var workDir = DownloadManager.GetJobStagingDirectory(outDir, "stagedjob1234");
        Directory.CreateDirectory(workDir);

        // 1. Passing ONLY a foreign path outside workDir must be ignored (never read or deleted!)
        var reqForeign = new DownloadRequest
        {
            Title = "track",
            Author = "artist",
            Mode = DownloadMode.AudioOnly,
            SaveLyrics = true,
            DownloadSubtitles = false,
            DuplicatePolicy = policy
        };
        var ignoredResult = await dm.SaveLyricsSidecarAsync(reqForeign, workDir, [neighborEn, neighborPt], outDir, "track", CancellationToken.None);
        Assert.Null(ignoredResult);
        AssertHashesUnchanged(neighborSubHashes);
        Assert.Equal(neighborLrcHash, Sha256Hex(neighborLrc));

        // 2. Now stage two real subtitle files INSIDE workDir (simulating yt-dlp output in private staging area)
        var stagedEn = Path.Combine(workDir, "media.en.srt");
        var stagedPt = Path.Combine(workDir, "media.pt.vtt");
        File.WriteAllText(stagedEn, "1\n00:00:01,000 --> 00:00:03,000\nEnglish staged lyric\n");
        File.WriteAllText(stagedPt, "WEBVTT\n\n00:00:01.500 --> 00:00:04.000\nLetra sincronizada em PT\n");

        var reqOwned = new DownloadRequest
        {
            Title = "track",
            Author = "artist",
            Mode = DownloadMode.AudioOnly,
            SaveLyrics = true,
            DownloadSubtitles = false,
            SubtitleLanguages = "pt,en",
            DuplicatePolicy = policy
        };
        var promotedLrc = await dm.SaveLyricsSidecarAsync(reqOwned, workDir, [stagedEn, stagedPt], outDir, "track", CancellationToken.None);

        // Neighbor .srt/.vtt in targetDir must STILL be 100% untouched
        AssertHashesUnchanged(neighborSubHashes);

        if (policy == DuplicateFilePolicy.AutoRename)
        {
            Assert.Equal(neighborLrcHash, Sha256Hex(neighborLrc));
            Assert.NotNull(promotedLrc);
            Assert.Equal("track (1).lrc", Path.GetFileName(promotedLrc));
            Assert.Contains("Letra sincronizada em PT", File.ReadAllText(promotedLrc!));
        }
        else if (policy == DuplicateFilePolicy.Skip)
        {
            Assert.Null(promotedLrc);
            Assert.Equal(neighborLrcHash, Sha256Hex(neighborLrc));
        }
        else
        {
            Assert.Equal(neighborLrc, promotedLrc);
            Assert.Contains("Letra sincronizada em PT", File.ReadAllText(neighborLrc));
        }

        // 3. When DownloadSubtitles == true, promoting staged subtitles must also honor DuplicatePolicy
        dm.PromoteStagedSubtitles([stagedEn, stagedPt], workDir, outDir, "track", policy);
        if (policy == DuplicateFilePolicy.AutoRename)
        {
            AssertHashesUnchanged(neighborSubHashes);
            Assert.True(File.Exists(Path.Combine(outDir, "track.en (1).srt")));
            Assert.True(File.Exists(Path.Combine(outDir, "track.pt (1).vtt")));
        }
        else if (policy == DuplicateFilePolicy.Skip)
        {
            AssertHashesUnchanged(neighborSubHashes);
            Assert.False(File.Exists(Path.Combine(outDir, "track.en (1).srt")));
            Assert.False(File.Exists(Path.Combine(outDir, "track.pt (1).vtt")));
        }
        else
        {
            Assert.Contains("English staged lyric", File.ReadAllText(neighborEn));
            Assert.Contains("Letra sincronizada em PT", File.ReadAllText(neighborPt));
        }
    }

    // ==================== BUG-002: Video concatenation input protection ====================

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [Fact]
    public void Bug002_ResolveSafeOutputPath_ProtectsAllInputsAliasesTruncatedNamesAndSkip()
    {
        var dir = Path.Combine(_tempDir, "bug002_resolver");
        Directory.CreateDirectory(dir);

        var first = Path.Combine(dir, "clip.mp4");
        var second = Path.Combine(dir, "clip_joined.mp4");
        var third = Path.Combine(dir, "clip_joined (1).mp4");
        var targetForAlias = Path.Combine(dir, "source_other.mp4");
        var aliasJoined = Path.Combine(dir, "alias_joined.mp4");
        File.WriteAllText(first, "clip-1");
        File.WriteAllText(second, "clip-2");
        File.WriteAllText(third, "clip-3");
        File.WriteAllText(targetForAlias, "alias-source-bytes");

        // 1. Overwrite with collisions on 2nd and 3rd inputs must pick a separate non-input file
        var set1 = new LocalMediaConverterService.ProtectedInputSet([first, second, third]);
        var (out1, skip1) = LocalMediaConverterService.ResolveSafeOutputPath(
            dir, "clip_joined", "mp4", DuplicateFilePolicy.Overwrite, set1);
        Assert.False(skip1);
        Assert.Equal(Path.Combine(dir, "clip_joined (2).mp4"), out1, StringComparer.OrdinalIgnoreCase);
        Assert.False(set1.Matches(out1));

        // 2. Skip must refuse before writing when destination collides with an input
        var (outSkip, skip2) = LocalMediaConverterService.ResolveSafeOutputPath(
            dir, "clip_joined", "mp4", DuplicateFilePolicy.Skip, set1);
        Assert.True(skip2);
        Assert.Equal(second, outSkip, StringComparer.OrdinalIgnoreCase);

        // 3. Hard-link alias on Windows: alias_joined.mp4 points to the exact same NTFS file as source_other.mp4
        if (OperatingSystem.IsWindows() && CreateHardLink(aliasJoined, targetForAlias, IntPtr.Zero))
        {
            var aliasSet = new LocalMediaConverterService.ProtectedInputSet([first, targetForAlias]);
            Assert.True(aliasSet.Matches(aliasJoined), "ProtectedInputSet must recognize NTFS hard-link alias to an input");
            var (aliasOut, aliasSkip) = LocalMediaConverterService.ResolveSafeOutputPath(
                dir, "alias_joined", "mp4", DuplicateFilePolicy.Overwrite, aliasSet);
            Assert.False(aliasSkip);
            Assert.Equal(Path.Combine(dir, "alias_joined (1).mp4"), aliasOut, StringComparer.OrdinalIgnoreCase);
            Assert.False(aliasSet.Matches(aliasOut));
        }

        // 4. Deep directory causing truncation back to first input filename
        var deepDir = Path.Combine(dir, new string('d', 60), new string('e', 60), new string('f', 60));
        Directory.CreateDirectory(deepDir);
        var truncatedFirst = Path.Combine(deepDir, "abcdefgh.mp4");
        File.WriteAllText(truncatedFirst, "deep-first");
        var deepSet = new LocalMediaConverterService.ProtectedInputSet([truncatedFirst]);
        var (deepOut, deepSkip) = LocalMediaConverterService.ResolveSafeOutputPath(
            deepDir, "abcdefgh_joined", "mp4", DuplicateFilePolicy.Overwrite, deepSet);
        Assert.False(deepSkip);
        Assert.False(deepSet.Matches(deepOut), "Truncated base name must NEVER collide with first input");
    }

    [Fact]
    public async Task Bug002_ConcatenateAsync_RealFfmpeg_PreservesFirstSecondLastInputsAndHandlesContainerChange()
    {
        var binDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "down2u", "bin");
        var ffmpegPath = Path.Combine(binDir, "ffmpeg.exe");
        var ffprobePath = Path.Combine(binDir, "ffprobe.exe");
        Assert.True(File.Exists(ffmpegPath) && File.Exists(ffprobePath),
            $"Real FFmpeg/FFprobe required in {binDir} to validate BUG-002 concatenation regression.");

        var dbPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug002"));
        var logger = new DiagnosticsLogger(dbPaths);
        var settings = new SettingsService(dbPaths);
        await settings.LoadAsync();
        settings.Current.CustomDependenciesDirectory = binDir;

        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var deps = new DependencyManager(dbPaths, settings, runner, http, logger);
        var hw = new HardwareAccelerationDetector(runner, logger);
        var converter = new LocalMediaConverterService(deps, hw, runner, logger);

        // Generate two real tiny synthetic MP4 clips (same specs for lossless concat) and one different-res MKV clip
        var fixturesDir = Path.Combine(_tempDir, "bug002_fixtures");
        Directory.CreateDirectory(fixturesDir);
        var baseMp4A = Path.Combine(fixturesDir, "srcA.mp4");
        var baseMp4B = Path.Combine(fixturesDir, "srcB.mp4");
        var baseMkvDiff = Path.Combine(fixturesDir, "srcDiff.mkv");

        async Task GenerateClipAsync(string output, string color, string size, int freq)
        {
            var res = await runner.RunBufferedAsync(ffmpegPath, [
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", $"color=c={color}:s={size}:r=24:d=1",
                "-f", "lavfi", "-i", $"sine=frequency={freq}:sample_rate=48000:duration=1",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "96k",
                "-shortest", output
            ], timeout: TimeSpan.FromSeconds(30));
            Assert.Equal(0, res.ExitCode);
            Assert.True(File.Exists(output) && new FileInfo(output).Length > 0);
        }

        await GenerateClipAsync(baseMp4A, "blue", "320x180", 440);
        await GenerateClipAsync(baseMp4B, "green", "320x180", 554);
        await GenerateClipAsync(baseMkvDiff, "red", "426x240", 660);

        // Scenario A: Exact audit reproducer — [clip.mp4, clip_joined.mp4] with Overwrite (repeated twice)
        for (var run = 0; run < 2; run++)
        {
            var dirA = Path.Combine(_tempDir, $"bug002_second_{run}");
            Directory.CreateDirectory(dirA);
            var one = Path.Combine(dirA, "clip.mp4");
            var two = Path.Combine(dirA, "clip_joined.mp4");
            File.Copy(baseMp4A, one);
            File.Copy(baseMp4B, two);
            var hashesA = SnapshotHashes([one, two]);

            var resA = await converter.ConcatenateAsync(new LocalConcatenationRequest
            {
                InputFilePaths = [one, two],
                DuplicatePolicy = DuplicateFilePolicy.Overwrite,
                HardwareAcceleration = HardwareAccelerationMode.CpuOnly
            });

            Assert.True(resA.Success, resA.TechnicalDetails);
            Assert.NotNull(resA.OutputFilePath);
            Assert.NotEqual(one, resA.OutputFilePath, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual(two, resA.OutputFilePath, StringComparer.OrdinalIgnoreCase);
            AssertHashesUnchanged(hashesA);

            var probeA = await converter.ProbeAsync(resA.OutputFilePath!);
            Assert.NotNull(probeA);
            Assert.True(probeA!.IsValid && probeA.DurationSeconds >= 1.8);
        }

        // Scenario B: Collision on last item AND chained collision — [clip.mp4, mid.mp4, clip_joined.mp4, clip_joined (1).mp4]
        var dirB = Path.Combine(_tempDir, "bug002_last");
        Directory.CreateDirectory(dirB);
        var b1 = Path.Combine(dirB, "clip.mp4");
        var b2 = Path.Combine(dirB, "mid.mp4");
        var b3 = Path.Combine(dirB, "clip_joined.mp4");
        var b4 = Path.Combine(dirB, "clip_joined (1).mp4");
        File.Copy(baseMp4A, b1);
        File.Copy(baseMp4B, b2);
        File.Copy(baseMp4A, b3);
        File.Copy(baseMp4B, b4);
        var hashesB = SnapshotHashes([b1, b2, b3, b4]);

        var resB = await converter.ConcatenateAsync(new LocalConcatenationRequest
        {
            InputFilePaths = [b1, b2, b3, b4],
            DuplicatePolicy = DuplicateFilePolicy.Overwrite,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly
        });

        Assert.True(resB.Success, resB.TechnicalDetails);
        Assert.Equal("clip_joined (2).mp4", Path.GetFileName(resB.OutputFilePath));
        AssertHashesUnchanged(hashesB);

        // Scenario C: Collision on first item via long truncated name (>140 chars)
        var dirC = Path.Combine(_tempDir, "bug002_first_trunc");
        Directory.CreateDirectory(dirC);
        var longStem = new string('a', 142);
        var c1 = Path.Combine(dirC, longStem + ".mp4");
        var c2 = Path.Combine(dirC, "second.mp4");
        File.Copy(baseMp4A, c1);
        File.Copy(baseMp4B, c2);
        var hashesC = SnapshotHashes([c1, c2]);

        var resC = await converter.ConcatenateAsync(new LocalConcatenationRequest
        {
            InputFilePaths = [c1, c2],
            DuplicatePolicy = DuplicateFilePolicy.Overwrite,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly
        });

        Assert.True(resC.Success, resC.TechnicalDetails);
        Assert.NotEqual(c1, resC.OutputFilePath, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(c2, resC.OutputFilePath, StringComparer.OrdinalIgnoreCase);
        AssertHashesUnchanged(hashesC);

        // Scenario D: Container change (.mkv -> .mp4 due to incompatible resolution) colliding with second input
        var dirD = Path.Combine(_tempDir, "bug002_container_change");
        Directory.CreateDirectory(dirD);
        var d1 = Path.Combine(dirD, "clip.mkv");
        var d2 = Path.Combine(dirD, "clip_joined.mp4");
        File.Copy(baseMkvDiff, d1);
        File.Copy(baseMp4A, d2);
        var hashesD = SnapshotHashes([d1, d2]);

        // D1: Skip policy must refuse BEFORE writing and preserve all inputs
        var resDSkip = await converter.ConcatenateAsync(new LocalConcatenationRequest
        {
            InputFilePaths = [d1, d2],
            DuplicatePolicy = DuplicateFilePolicy.Skip,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly
        });
        Assert.False(resDSkip.Success);
        Assert.Equal("Error_DuplicateFile", resDSkip.ErrorResourceKey);
        AssertHashesUnchanged(hashesD);

        // D2: Overwrite policy must still protect d2 (clip_joined.mp4) and write to clip_joined (1).mp4
        var resDOverwrite = await converter.ConcatenateAsync(new LocalConcatenationRequest
        {
            InputFilePaths = [d1, d2],
            DuplicatePolicy = DuplicateFilePolicy.Overwrite,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly
        });
        Assert.True(resDOverwrite.Success, resDOverwrite.TechnicalDetails);
        Assert.Equal("clip_joined (1).mp4", Path.GetFileName(resDOverwrite.OutputFilePath));
        AssertHashesUnchanged(hashesD);
        var probeD = await converter.ProbeAsync(resDOverwrite.OutputFilePath!);
        Assert.NotNull(probeD);
        Assert.True(probeD!.IsValid && probeD.DurationSeconds >= 1.8);
    }

    // ==================== BUG-003: Screen recorder Skip policy & exclusive temp staging ====================

    [Theory]
    [InlineData(RecordingOutputFormat.Mp4, false, false, "mp4")]
    [InlineData(RecordingOutputFormat.Mp4, true, false, "mp4")]
    [InlineData(RecordingOutputFormat.WebM, false, false, "webm")]
    [InlineData(RecordingOutputFormat.Gif, false, false, "gif")]
    public async Task Bug003_SkipPolicy_StopsBeforeLaunchingEncoderAndPreservesSentinel(
        RecordingOutputFormat format,
        bool systemAudio,
        bool micAudio,
        string ext)
    {
        var outDir = Path.Combine(_tempDir, $"bug003_skip_{format}_{systemAudio}");
        Directory.CreateDirectory(outDir);

        var sentinelPath = Path.Combine(outDir, $"Recording.{ext}");
        File.WriteAllText(sentinelPath, $"PROTECTED_SENTINEL_{format}_{systemAudio}");
        var fixedStamp = new DateTime(2025, 1, 15, 10, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(sentinelPath, fixedStamp);
        var sentinelHash = Sha256Hex(sentinelPath);

        // Use a non-executable dummy marker as ffmpegPath to prove StartAsync NEVER attempts to spawn FFmpeg on Skip
        var fakeFfmpeg = Path.Combine(_tempDir, "fake_ffmpeg_never_run.exe");
        File.WriteAllText(fakeFfmpeg, "not-an-executable");

        var logger = new DiagnosticsLogger(_paths);
        using var runner = new ProcessRunner();
        using var wasapi = new WasapiAudioCaptureService(logger);
        using var recorder = new ScreenRecorderService(
            new StubDependencyManager(fakeFfmpeg),
            new StubHardwareDetector(),
            new StubScreenCaptureService(),
            wasapi,
            runner,
            logger);

        var started = await recorder.StartAsync(new ScreenRecordingRequest
        {
            Mode = CaptureMode.Region,
            Region = new CaptureRegion(0, 0, 160, 120),
            OutputDirectory = outDir,
            FileNameTemplate = "Recording",
            Format = format,
            Fps = 15,
            SystemAudioEnabled = systemAudio,
            MicrophoneEnabled = micAudio,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
            DuplicatePolicy = DuplicateFilePolicy.Skip
        });

        Assert.False(started, "StartAsync must return false when DuplicatePolicy is Skip and destination already exists");
        Assert.Equal("Error_DuplicateFile", recorder.LastStartErrorResourceKey);
        Assert.Equal(RecordingState.Idle, recorder.CurrentState);
        Assert.Equal(sentinelHash, Sha256Hex(sentinelPath));
        Assert.Equal(fixedStamp, File.GetLastWriteTimeUtc(sentinelPath));
        Assert.Empty(Directory.GetFiles(outDir, ".d2u_rec_*"));
    }

    [Fact]
    public async Task Bug003_SyntheticRecording_PreservesSentinelOnCancelBeforeAndAfterFramesAndOverwritesOnlyOnSuccess()
    {
        var binDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "down2u", "bin");
        var ffmpegPath = Path.Combine(binDir, "ffmpeg.exe");
        var ffprobePath = Path.Combine(binDir, "ffprobe.exe");
        Assert.True(File.Exists(ffmpegPath) && File.Exists(ffprobePath),
            $"Real FFmpeg/FFprobe required in {binDir} to validate BUG-003 synthetic recording regression.");

        var logger = new DiagnosticsLogger(_paths);
        using var runner = new ProcessRunner();
        using var wasapi = new WasapiAudioCaptureService(logger);
        using var recorder = new ScreenRecorderService(
            new StubDependencyManager(ffmpegPath, ffprobePath),
            new StubHardwareDetector(),
            new StubScreenCaptureService(),
            wasapi,
            runner,
            logger);

        // --- Scenario 1: Overwrite + Cancel BEFORE first frame ---
        var dir1 = Path.Combine(_tempDir, "bug003_cancel_before_frame");
        Directory.CreateDirectory(dir1);
        var sentinel1 = Path.Combine(dir1, "Recording.mp4");
        File.WriteAllText(sentinel1, "SENTINEL_BEFORE_FIRST_FRAME");
        var hash1 = Sha256Hex(sentinel1);

        recorder.SyntheticFrameProvider = (_, _, ct) =>
        {
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            return false;
        };

        var started1 = await recorder.StartAsync(new ScreenRecordingRequest
        {
            Mode = CaptureMode.Region,
            Region = new CaptureRegion(0, 0, 160, 120),
            OutputDirectory = dir1,
            FileNameTemplate = "Recording",
            Format = RecordingOutputFormat.Mp4,
            Fps = 15,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
            DuplicatePolicy = DuplicateFilePolicy.Overwrite
        });
        Assert.True(started1);
        Assert.Equal(RecordingState.Recording, recorder.CurrentState);
        Assert.Equal(hash1, Sha256Hex(sentinel1)); // Must NOT be truncated on startup!

        var cancel1 = await recorder.CancelAsync();
        Assert.True(cancel1.WasCancelled);
        Assert.False(cancel1.Success);
        Assert.Equal(RecordingState.Idle, recorder.CurrentState);
        Assert.Equal(hash1, Sha256Hex(sentinel1));
        Assert.Empty(Directory.GetFiles(dir1, ".d2u_rec_*"));

        // --- Scenario 2: Overwrite + Cancel AFTER frames have been piped ---
        var dir2 = Path.Combine(_tempDir, "bug003_cancel_after_frames");
        Directory.CreateDirectory(dir2);
        var sentinel2 = Path.Combine(dir2, "Recording.mp4");
        File.WriteAllText(sentinel2, "SENTINEL_AFTER_FRAMES");
        var hash2 = Sha256Hex(sentinel2);

        int frames2 = 0;
        var tenFramesTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.SyntheticFrameProvider = (_, buf, _) =>
        {
            buf.AsSpan().Fill(0x40);
            if (Interlocked.Increment(ref frames2) >= 10)
                tenFramesTcs.TrySetResult();
            return true;
        };

        var started2 = await recorder.StartAsync(new ScreenRecordingRequest
        {
            Mode = CaptureMode.Region,
            Region = new CaptureRegion(0, 0, 160, 120),
            OutputDirectory = dir2,
            FileNameTemplate = "Recording",
            Format = RecordingOutputFormat.Mp4,
            Fps = 30,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
            DuplicatePolicy = DuplicateFilePolicy.Overwrite
        });
        Assert.True(started2);
        await tenFramesTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(hash2, Sha256Hex(sentinel2)); // Still untouched while active!
        Assert.NotEmpty(Directory.GetFiles(dir2, ".d2u_rec_*_video.mp4"));

        var cancel2 = await recorder.CancelAsync();
        Assert.True(cancel2.WasCancelled);
        Assert.Equal(hash2, Sha256Hex(sentinel2));
        Assert.Empty(Directory.GetFiles(dir2, ".d2u_rec_*"));

        // --- Scenario 3: Overwrite + Success (MP4) — previous version changes ONLY after successful stop ---
        var dir3 = Path.Combine(_tempDir, "bug003_overwrite_success_mp4");
        Directory.CreateDirectory(dir3);
        var sentinel3 = Path.Combine(dir3, "Recording.mp4");
        File.WriteAllText(sentinel3, "OLD_RECORDING_TO_REPLACE_ONLY_ON_SUCCESS");
        var hash3 = Sha256Hex(sentinel3);

        int frames3 = 0;
        var frames3Tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.SyntheticFrameProvider = (_, buf, _) =>
        {
            var n = Interlocked.Increment(ref frames3);
            buf.AsSpan().Fill((byte)((n * 17) & 0xFF));
            if (n >= 15)
                frames3Tcs.TrySetResult();
            return true;
        };

        Assert.True(await recorder.StartAsync(new ScreenRecordingRequest
        {
            Mode = CaptureMode.Region,
            Region = new CaptureRegion(0, 0, 160, 120),
            OutputDirectory = dir3,
            FileNameTemplate = "Recording",
            Format = RecordingOutputFormat.Mp4,
            Fps = 30,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
            DuplicatePolicy = DuplicateFilePolicy.Overwrite
        }));
        await frames3Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(hash3, Sha256Hex(sentinel3)); // Original still intact right before StopAsync!

        var stop3 = await recorder.StopAsync();
        Assert.True(stop3.Success, stop3.TechnicalDetails);
        Assert.Equal(sentinel3, stop3.OutputFilePath, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(hash3, Sha256Hex(sentinel3)); // Replaced cleanly upon success
        Assert.Empty(Directory.GetFiles(dir3, ".d2u_rec_*"));

        var probe3 = await runner.RunBufferedAsync(ffprobePath, [
            "-v", "error", "-show_entries", "stream=codec_type", "-of", "default=noprint_wrappers=1", sentinel3
        ]);
        Assert.Equal(0, probe3.ExitCode);
        Assert.Contains("codec_type=video", probe3.StandardOutput);

        // --- Scenario 4: Overwrite + Success (GIF) — sentinel stays intact until palettegen/paletteuse finishes ---
        var dir4 = Path.Combine(_tempDir, "bug003_overwrite_success_gif");
        Directory.CreateDirectory(dir4);
        var sentinel4 = Path.Combine(dir4, "Recording.gif");
        File.WriteAllText(sentinel4, "OLD_GIF_SENTINEL");
        var hash4 = Sha256Hex(sentinel4);

        int frames4 = 0;
        var frames4Tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.SyntheticFrameProvider = (_, buf, _) =>
        {
            var n = Interlocked.Increment(ref frames4);
            buf.AsSpan().Fill((byte)((n * 29) & 0xFF));
            if (n >= 10)
                frames4Tcs.TrySetResult();
            return true;
        };

        Assert.True(await recorder.StartAsync(new ScreenRecordingRequest
        {
            Mode = CaptureMode.Region,
            Region = new CaptureRegion(0, 0, 160, 120),
            OutputDirectory = dir4,
            FileNameTemplate = "Recording",
            Format = RecordingOutputFormat.Gif,
            Fps = 15,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
            DuplicatePolicy = DuplicateFilePolicy.Overwrite
        }));
        await frames4Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(hash4, Sha256Hex(sentinel4));

        var stop4 = await recorder.StopAsync();
        Assert.True(stop4.Success, stop4.TechnicalDetails);
        Assert.Equal(sentinel4, stop4.OutputFilePath, StringComparer.OrdinalIgnoreCase);
        var gifHeader = Encoding.ASCII.GetString(File.ReadAllBytes(sentinel4), 0, 6);
        Assert.StartsWith("GIF8", gifHeader);
        Assert.Empty(Directory.GetFiles(dir4, ".d2u_rec_*"));

        // --- Scenario 5: Skip policy race — destination appears externally while recording is in progress ---
        var dir5 = Path.Combine(_tempDir, "bug003_skip_race");
        Directory.CreateDirectory(dir5);
        var raceTarget = Path.Combine(dir5, "RaceSkip.mp4");

        int frames5 = 0;
        var frames5Tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.SyntheticFrameProvider = (_, buf, _) =>
        {
            buf.AsSpan().Fill(0x77);
            if (Interlocked.Increment(ref frames5) >= 10)
                frames5Tcs.TrySetResult();
            return true;
        };

        Assert.True(await recorder.StartAsync(new ScreenRecordingRequest
        {
            Mode = CaptureMode.Region,
            Region = new CaptureRegion(0, 0, 160, 120),
            OutputDirectory = dir5,
            FileNameTemplate = "RaceSkip",
            Format = RecordingOutputFormat.Mp4,
            Fps = 30,
            HardwareAcceleration = HardwareAccelerationMode.CpuOnly,
            DuplicatePolicy = DuplicateFilePolicy.Skip
        }));
        await frames5Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // External process/user creates RaceSkip.mp4 while recording is active
        File.WriteAllText(raceTarget, "EXTERNALLY_CREATED_SENTINEL");
        var raceHash = Sha256Hex(raceTarget);

        var stop5 = await recorder.StopAsync();
        Assert.False(stop5.Success);
        Assert.Equal("Error_DuplicateFile", stop5.ErrorResourceKey);
        Assert.Equal(raceHash, Sha256Hex(raceTarget));
        Assert.Empty(Directory.GetFiles(dir5, ".d2u_rec_*"));
    }

    private sealed class StubDependencyManager(string ffmpegPath, string ffprobePath = "") : IDependencyManager
    {
        public Task<DependencyStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DependencyStatus(
                YtDlpPath: string.Empty,
                YtDlpVersion: null,
                FfmpegPath: ffmpegPath,
                FfmpegVersion: "test",
                FfprobePath: ffprobePath,
                FfprobeVersion: "test",
                IsYtDlpReady: false,
                IsFfmpegReady: true));

        public Task<DependencyStatus> CheckForUpdatesAsync(CancellationToken cancellationToken = default) =>
            GetStatusAsync(cancellationToken);

        public Task<bool> EnsureYtDlpAsync(IProgress<(double Percent, string Message)>? progress = null, bool forceUpdate = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<bool> EnsureFfmpegAsync(IProgress<(double Percent, string Message)>? progress = null, bool forceUpdate = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public string ResolveToolsDirectory() =>
            Path.GetDirectoryName(ffmpegPath) ?? string.Empty;
    }

    private sealed class StubHardwareDetector : IHardwareAccelerationDetector
    {
        public Task<HardwareEncoderCapabilities> DetectAsync(string ffmpegPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HardwareEncoderCapabilities(false, false, false, [], HardwareAccelerationMode.CpuOnly));
    }

    private sealed class StubScreenCaptureService : IScreenCaptureService
    {
        public IReadOnlyList<MonitorInfo> GetMonitors() =>
            [new MonitorInfo
            {
                DeviceName = "SYNTH-1",
                FriendlyName = "Synthetic",
                PhysicalBounds = new CaptureRegion(0, 0, 1920, 1080),
                WorkArea = new CaptureRegion(0, 0, 1920, 1040),
                DpiX = 96.0,
                DpiY = 96.0,
                RefreshRateHz = 60,
                IsPrimary = true
            }];

        public CaptureRegion GetVirtualDesktopBounds() => new(0, 0, 1920, 1080);
        public IReadOnlyList<WindowCaptureTarget> EnumerateVisibleWindows(int? excludeProcessId = null) => [];
        public WindowCaptureTarget? GetForegroundWindowTarget(int? excludeProcessId = null) => null;
        public Task<CaptureOperationResult> CaptureVirtualDesktopAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CaptureOperationResult(false));
        public Task<CaptureOperationResult> CaptureMonitorAsync(MonitorInfo monitor, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CaptureOperationResult(false));
        public Task<CaptureOperationResult> CaptureRegionAsync(CaptureRegion region, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CaptureOperationResult(false));
        public Task<CaptureOperationResult> CaptureWindowAsync(long windowHandle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CaptureOperationResult(false));
        public ColorSample? SamplePixelColor(int physicalX, int physicalY) => null;
    }

    private static byte[] BuildMinimalWavBytes()
    {
        // Valid minimal 44-byte PCM WAV header + 64 bytes of silence
        const int dataSize = 64;
        var wav = new byte[44 + dataSize];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BitConverter.GetBytes(36 + dataSize).CopyTo(wav, 4);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BitConverter.GetBytes(16).CopyTo(wav, 16);       // PCM chunk size
        BitConverter.GetBytes((short)1).CopyTo(wav, 20); // PCM format
        BitConverter.GetBytes((short)1).CopyTo(wav, 22); // mono
        BitConverter.GetBytes(44100).CopyTo(wav, 24);    // sample rate
        BitConverter.GetBytes(88200).CopyTo(wav, 28);    // byte rate
        BitConverter.GetBytes((short)2).CopyTo(wav, 32); // block align
        BitConverter.GetBytes((short)16).CopyTo(wav, 34);// bits per sample
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BitConverter.GetBytes(dataSize).CopyTo(wav, 40);
        return wav;
    }

    private sealed class StaticBytesMockHandler(byte[] data, string mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            resp.Content.Headers.ContentLength = data.Length;
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return Task.FromResult(resp);
        }
    }

    private sealed class StreamingMockHandler(TaskCompletionSource startedTcs) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new PushStreamContent(startedTcs)
            };
            response.Content.Headers.ContentLength = 10_000_000;
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            return Task.FromResult(response);
        }

        private sealed class PushStreamContent(TaskCompletionSource startedTcs) : HttpContent
        {
            protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
                Task.FromResult<Stream>(new SlowInfiniteStream(startedTcs));

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
                Task.CompletedTask;

            protected override bool TryComputeLength(out long length)
            {
                length = 10_000_000;
                return true;
            }
        }

        private sealed class SlowInfiniteStream(TaskCompletionSource startedTcs) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => 10_000_000;
            public override long Position { get; set; }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Position == 0)
                {
                    var len = Math.Min(buffer.Length, 4096);
                    buffer[..len].Span.Fill((byte)'A');
                    Position += len;
                    startedTcs.TrySetResult();
                    return len;
                }

                await Task.Delay(50, cancellationToken);
                var next = Math.Min(buffer.Length, 1024);
                buffer[..next].Span.Fill((byte)'B');
                Position += next;
                return next;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed class ResumableMockHandler(byte[] payload, TaskCompletionSource chunkWrittenTcs) : HttpMessageHandler
    {
        public bool Saw416Recovery { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "/";
            if (path == "/slow-pause")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new SlowPayloadContent(payload, chunkWrittenTcs)
                };
                resp.Content.Headers.ContentLength = payload.Length;
                return Task.FromResult(resp);
            }

            if (path == "/range-416")
            {
                if (request.Headers.Range is not null)
                {
                    Saw416Recovery = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
                }

                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
                ok.Content.Headers.ContentLength = payload.Length;
                return Task.FromResult(ok);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private sealed class SlowPayloadContent(byte[] data, TaskCompletionSource chunkWrittenTcs) : HttpContent
        {
            protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
                Task.FromResult<Stream>(new SlowSliceStream(data, chunkWrittenTcs));

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
                Task.CompletedTask;

            protected override bool TryComputeLength(out long length)
            {
                length = data.Length;
                return true;
            }
        }

        private sealed class SlowSliceStream(byte[] data, TaskCompletionSource chunkWrittenTcs) : Stream
        {
            private int _offset;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => data.Length;
            public override long Position { get => _offset; set => _offset = (int)value; }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_offset >= data.Length)
                    return 0;

                if (_offset > 0)
                    await Task.Delay(80, cancellationToken);

                var count = Math.Min(buffer.Length, Math.Min(4096, data.Length - _offset));
                data.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                chunkWrittenTcs.TrySetResult();
                return count;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
