using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ImageMagick;
using Microsoft.Data.Sqlite;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Extractors;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using Xunit;

namespace UniversalVideoDownloader.Tests;

public sealed class V21ImageUpdateTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;
    private readonly DiagnosticsLogger _logger;

    public V21ImageUpdateTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "d2u_v21_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(_tempDir);
        _logger = new DiagnosticsLogger(_paths);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore locked temp files on Windows teardown
        }
    }

    // ==================== PILLAR 1: MODELS, SANITIZER, SQLITE, JSON EXPORT ====================

    [Fact]
    public void FilenameSanitizer_AlbumTokenAndSafeSubfolders_BlockTraversalAndRespectMaxPath()
    {
        var withAlbum = FilenameSanitizer.BuildBaseFileName(
            "{author} - {album} - {title}",
            "Sunset",
            "Alice",
            "Flickr",
            "4K",
            "999",
            "2026-08-10",
            album: "Summer Vacation");
        Assert.Equal("Alice - Summer Vacation - Sunset", withAlbum);

        var withoutAlbum = FilenameSanitizer.BuildBaseFileName(
            "{album} - {title}",
            "Sunset",
            "Alice",
            "Flickr",
            "4K",
            "999",
            "2026-08-10",
            album: null);
        Assert.Equal("Sunset", withoutAlbum);

        var baseRoot = Path.Combine(_tempDir, "Downloads");
        var composed = FilenameSanitizer.ResolveTargetDirectory(
            baseRoot,
            organizeByPlatform: true,
            platformName: "Pixiv",
            playlistSubfolder: "IgnoredDuplicateAlbum",
            organizeByAuthor: true,
            authorName: "..\\..\\EvilAuthor",
            organizeByAlbum: true,
            albumName: "IgnoredDuplicateAlbum",
            organizeByDate: true,
            uploadDate: "20260815");

        Assert.StartsWith(Path.GetFullPath(baseRoot) + Path.DirectorySeparatorChar, composed, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Pixiv", composed);
        Assert.Contains("2026-08-15", composed);
        Assert.DoesNotContain("..", composed);
        Assert.True(composed.Length <= 215);

        // Very deep root still respects MAX_PATH cap safely without throwing
        var longAlbum = new string('A', 120);
        var longAuthor = new string('B', 120);
        var bounded = FilenameSanitizer.ResolveTargetDirectory(
            baseRoot,
            organizeByPlatform: true,
            platformName: "DeviantArt",
            organizeByAuthor: true,
            authorName: longAuthor,
            organizeByAlbum: true,
            albumName: longAlbum,
            organizeByDate: true,
            uploadDate: "2026-12-11");
        Assert.StartsWith(Path.GetFullPath(baseRoot), bounded, StringComparison.OrdinalIgnoreCase);
        Assert.True(bounded.Length <= 215);
    }

    [Fact]
    public void HistoryExporter_ExportToJson_SerializesGeneralizedFieldsCleanly()
    {
        var entries = new[]
        {
            new HistoryEntry
            {
                Id = "h1",
                Url = "https://www.pixiv.net/en/artworks/42",
                Title = "Cyberpunk City",
                Author = "ArtistA",
                PlatformId = "pixiv",
                PlatformName = "Pixiv",
                FilePath = @"C:\Downloads\city.webp",
                FileSizeBytes = 123_456,
                Format = "WEBP",
                Resolution = "1920×1080",
                MediaKind = MediaKind.Image,
                OperationType = HistoryOperationType.Download,
                CollectionGroupId = "grp-01"
            },
            new HistoryEntry
            {
                Id = "h2",
                Url = string.Empty,
                Title = "Converted Photo",
                Author = "Converter",
                PlatformId = "local",
                PlatformName = "Converter",
                FilePath = @"C:\Downloads\photo.avif",
                FileSizeBytes = 45_000,
                Format = "AVIF",
                Resolution = "1280×720",
                MediaKind = MediaKind.Image,
                OperationType = HistoryOperationType.Conversion
            }
        };

        var json = HistoryExporter.ExportToJson(entries);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(2, doc.RootElement.GetArrayLength());

        var first = doc.RootElement[0];
        Assert.Equal("Cyberpunk City", first.GetProperty("title").GetString());
        Assert.Equal("Image", first.GetProperty("mediaKind").GetString());
        Assert.Equal("Download", first.GetProperty("operationType").GetString());
        Assert.Equal("grp-01", first.GetProperty("collectionGroupId").GetString());

        var second = doc.RootElement[1];
        Assert.Equal("Conversion", second.GetProperty("operationType").GetString());
        Assert.Equal("AVIF", second.GetProperty("format").GetString());
    }

    [Fact]
    public async Task SqliteMigration_V205ToV21_IsIdempotentBackfillsMediaKindAndFiltersCorrectly()
    {
        var factory = new SqliteConnectionFactory(_paths);

        // 1. Seed a legacy v2.0.5 database WITHOUT MediaKind, OperationType, or CollectionGroupId
        await using (var conn = await factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE DownloadHistory (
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
                    DownloadedAtUtc TEXT NOT NULL
                );
                INSERT INTO DownloadHistory (Id, Url, Title, Author, PlatformId, PlatformName, FilePath, FileSizeBytes, Format, Resolution, DownloadedAtUtc)
                VALUES
                    ('v1', 'https://youtube.com/watch?v=abc12345678', 'Legacy Video', 'Author', 'youtube', 'YouTube', 'C:\v.mp4', 1000, 'MP4', '1080p', '2026-01-01T00:00:00Z'),
                    ('a1', 'https://youtube.com/watch?v=aud12345678', 'Legacy Audio', 'Author', 'youtube', 'YouTube', 'C:\a.mp3', 500, 'MP3', '320 kbps', '2026-01-02T00:00:00Z'),
                    ('i1', 'https://i.redd.it/sample.png', 'Legacy Image', 'Author', 'reddit', 'Reddit', 'C:\i.png', 200, 'PNG', 'Original', '2026-01-03T00:00:00Z');

                CREATE TABLE DownloadQueue (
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
                    RequestJson TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        // 2. Run v2.1 migrations twice to verify strict idempotency
        var historyRepo = new SqliteHistoryRepository(factory);
        var queueRepo = new SqliteDownloadQueueRepository(factory);
        await historyRepo.InitializeAsync();
        await historyRepo.InitializeAsync();
        await queueRepo.InitializeAsync();
        await queueRepo.InitializeAsync();

        // 3. Verify automatic backfill of legacy rows
        var all = await historyRepo.QueryAsync();
        Assert.Equal(3, all.Count);
        Assert.Equal(MediaKind.Video, all.Single(x => x.Id == "v1").MediaKind);
        Assert.Equal(MediaKind.Audio, all.Single(x => x.Id == "a1").MediaKind);
        Assert.Equal(MediaKind.Image, all.Single(x => x.Id == "i1").MediaKind);
        Assert.All(all, e => Assert.Equal(HistoryOperationType.Download, e.OperationType));

        // 4. Add a local conversion entry and a GIF download entry
        await historyRepo.AddAsync(new HistoryEntry
        {
            Id = "c1",
            Url = string.Empty,
            Title = "Converted WebP",
            Author = "Converter",
            PlatformId = "local",
            PlatformName = "Converter",
            FilePath = @"C:\out.webp",
            FileSizeBytes = 1234,
            Format = "WEBP",
            Resolution = "800×600",
            MediaKind = MediaKind.Image,
            OperationType = HistoryOperationType.Conversion
        });
        await historyRepo.AddAsync(new HistoryEntry
        {
            Id = "g1",
            Url = "https://example.com/anim.gif",
            Title = "Animated Gif",
            Author = "Web",
            PlatformId = "generic",
            PlatformName = "Web",
            FilePath = @"C:\anim.gif",
            FileSizeBytes = 900,
            Format = "GIF",
            Resolution = "480×480",
            MediaKind = MediaKind.Gif,
            OperationType = HistoryOperationType.Download,
            CollectionGroupId = "gallery-99"
        });

        var imagesOnly = await historyRepo.QueryFilteredAsync(mediaKind: MediaKind.Image);
        Assert.Equal(3, imagesOnly.Count); // i1 + c1 + g1 (Gif included in Image filter)

        var conversionsOnly = await historyRepo.QueryFilteredAsync(operationType: HistoryOperationType.Conversion);
        Assert.Single(conversionsOnly);
        Assert.Equal("c1", conversionsOnly[0].Id);

        var audiosOnly = await historyRepo.QueryFilteredAsync(mediaKind: MediaKind.Audio);
        Assert.Single(audiosOnly);
        Assert.Equal("a1", audiosOnly[0].Id);

        // 5. Verify DownloadQueue persists MediaKind & CollectionGroupId
        var job = new DownloadJob
        {
            Id = "q1",
            Url = "https://i.redd.it/photo.jpg",
            Title = "Photo 1",
            PlatformId = "reddit",
            PlatformName = "Reddit",
            FileName = "photo.jpg",
            MediaKind = MediaKind.Image,
            CollectionGroupId = "gallery-99",
            Status = DownloadStatus.Queued,
            RequestJson = "{}"
        };
        await queueRepo.UpsertAsync(job);
        var loadedQueue = await queueRepo.LoadAllAsync();
        Assert.Single(loadedQueue);
        Assert.Equal(MediaKind.Image, loadedQueue[0].MediaKind);
        Assert.Equal("gallery-99", loadedQueue[0].CollectionGroupId);
    }

    [Fact]
    public async Task SettingsService_PersistsAndNormalizesV21ImageDefaults()
    {
        var svc = new SettingsService(_paths);
        var s = AppSettings.CreateDefault();
        Assert.Equal(ImageFormat.Original, s.DefaultImageFormat);
        Assert.Equal(90, s.DefaultImageQuality);
        Assert.True(s.PreserveImageMetadata);
        Assert.False(s.OrganizeByAuthor);
        Assert.False(s.OrganizeByAlbum);
        Assert.False(s.OrganizeByDate);
        Assert.False(s.ExportGalleryAsZip);

        s.DefaultImageFormat = ImageFormat.WebP;
        s.DefaultImageQuality = 999; // Should clamp to 100
        s.PreserveImageMetadata = false;
        s.OrganizeByAuthor = true;
        s.OrganizeByAlbum = true;
        s.OrganizeByDate = true;
        s.ExportGalleryAsZip = true;
        await svc.SaveAsync(s);

        var reloaded = await svc.LoadAsync();
        Assert.Equal(ImageFormat.WebP, reloaded.DefaultImageFormat);
        Assert.Equal(100, reloaded.DefaultImageQuality);
        Assert.False(reloaded.PreserveImageMetadata);
        Assert.True(reloaded.OrganizeByAuthor);
        Assert.True(reloaded.OrganizeByAlbum);
        Assert.True(reloaded.OrganizeByDate);
        Assert.True(reloaded.ExportGalleryAsZip);
    }

    // ==================== PILLAR 2: EXTRACTORS, HARDENING, GALLERY-DL ====================

    [Fact]
    public async Task DirectImageExtractor_HandlesDirectImageAndGifViaHeadAndSkipsHtml()
    {
        var handler = new StubHttpHandler(req =>
        {
            Assert.Equal(HttpMethod.Head, req.Method);
            var uri = req.RequestUri!.AbsoluteUri;
            if (uri.Contains("photo.png", StringComparison.Ordinal))
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                r.Content.Headers.ContentLength = 42_000;
                return r;
            }
            if (uri.Contains("anim.gif", StringComparison.Ordinal))
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("image/gif");
                r.Content.Headers.ContentLength = 88_000;
                return r;
            }
            var html = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            html.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
            return html;
        });

        using var http = new HttpClient(handler);
        var extractor = new DirectImageExtractor(http, _logger);

        var pngUri = new Uri("https://i.redd.it/photo.png");
        var pngPlatform = PlatformRegistry.Detect(pngUri);
        Assert.True(extractor.CanHandle(pngUri, pngPlatform));
        var pngResult = await extractor.ExtractAsync(pngUri, pngPlatform);
        Assert.NotNull(pngResult);
        Assert.Single(pngResult!.Items);
        Assert.Equal(MediaKind.Image, pngResult.Items[0].MediaKind);
        Assert.Equal("png", pngResult.Items[0].DirectMediaExtension);
        Assert.Equal(42_000, pngResult.Items[0].FileSizeBytes);
        Assert.Equal("image/png", pngResult.Items[0].MimeType);

        var gifUri = new Uri("https://example.com/media/anim.gif");
        var gifResult = await extractor.ExtractAsync(gifUri, PlatformRegistry.Detect(gifUri));
        Assert.NotNull(gifResult);
        Assert.Equal(MediaKind.Gif, gifResult!.Items[0].MediaKind);
        Assert.Equal("gif", gifResult.Items[0].OriginalExtension);

        var htmlUri = new Uri("https://example.com/post/12345");
        var htmlResult = await extractor.ExtractAsync(htmlUri, PlatformRegistry.Detect(htmlUri), MediaCategory.Image);
        Assert.Null(htmlResult);
    }

    [Fact]
    public void GalleryDlExtractor_ParsesDumpJsonArrayMixedMediaAndPagination()
    {
        const string sampleDump = """
            [
              [2, {"title": "Art Collection", "author": "Mika", "album": "Portraits 2026"}],
              [3, "https://i.pximg.net/img-original/img/2026/05/01/p0.png", {"id": "1001", "title": "Portrait", "width": 2400, "height": 1600, "extension": "png", "filesize": 1200000, "date": "2026-05-01 14:22:00", "preview": "https://i.pximg.net/c/540x540/p0.jpg"}],
              [3, "https://i.pximg.net/img-original/img/2026/05/01/p1.gif", {"id": "1002", "title": "Portrait", "width": 800, "height": 600, "extension": "gif", "date": "2026-05-01"}],
              [3, "https://video.example.com/clip.mp4", {"id": "1003", "title": "Timelapse", "width": 1920, "height": 1080, "extension": "mp4"}],
              [3, "http://127.0.0.1/secret.png", {"id": "evil", "title": "SSRF", "extension": "png"}],
              [3, "https://i.pximg.net/img-original/img/2026/05/01/p3.jpg", {"id": "1004", "title": "Extra Page", "extension": "jpg"}]
            ]
            """;

        var sourceUri = new Uri("https://www.pixiv.net/en/artworks/1001");
        var platform = PlatformRegistry.Detect(sourceUri);
        Assert.Equal("pixiv", platform.Id);
        Assert.True(platform.SupportsImageGalleries);

        // Request limit = 3 -> 4 valid items exist (SSRF blocked) so HasMoreItems must be true and Items.Count == 3
        var result = GalleryDlExtractor.ParseDumpJson(sampleDump, sourceUri, platform, requestedLimit: 3);
        Assert.NotNull(result);
        Assert.True(result!.IsCollection);
        Assert.True(result.HasMoreItems);
        Assert.Equal(3, result.Items.Count);
        Assert.Equal("gallery-dl", result.ExtractorUsed);
        Assert.Equal("Mika", result.Author);

        Assert.Equal(MediaKind.Image, result.Items[0].MediaKind);
        Assert.Equal(2400, result.Items[0].Width);
        Assert.Equal(1600, result.Items[0].Height);
        Assert.Equal("Portraits 2026", result.Items[0].Album);
        Assert.Equal("2026-05-01", result.Items[0].UploadDate);
        Assert.Equal("https://i.pximg.net/c/540x540/p0.jpg", result.Items[0].ThumbnailUrl);

        Assert.Equal(MediaKind.Gif, result.Items[1].MediaKind);
        Assert.Equal(MediaKind.Video, result.Items[2].MediaKind);
        Assert.DoesNotContain(result.Items, i => i.DirectMediaUrl?.Contains("127.0.0.1") == true);
    }

    [Fact]
    public async Task ProcessRunner_HardensGalleryDlArgumentsAndBlocksNonPublicUrls()
    {
        var fakeGalleryDl = Path.Combine(_tempDir, "gallery-dl.exe");
        await File.WriteAllBytesAsync(fakeGalleryDl, [0x4D, 0x5A]);

        var normalized = ProcessRunner.NormalizeToolArguments(fakeGalleryDl, ["--dump-json", "--", "https://example.com"]);
        Assert.Equal("--ignore-config", normalized[0]);

        using var runner = new ProcessRunner();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunStreamingAsync(fakeGalleryDl, ["--dump-json", "--", "http://127.0.0.1/admin"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunStreamingAsync("gallery-dl.exe", ["--version"]));
    }

    [Fact]
    public async Task DependencyManager_GalleryDlValidationIntegrityAndRemoval()
    {
        // Valid official origins (Codeberg & GitHub mikf/gallery-dl)
        DependencyManager.ValidateGalleryDlAssetUrl("https://codeberg.org/mikf/gallery-dl/releases/download/v1.32.22/gallery-dl.exe");
        DependencyManager.ValidateGalleryDlAssetUrl("https://github.com/mikf/gallery-dl/releases/download/v1.32.22/gallery-dl.exe");

        // Invalid / spoofed / HTTP origins refused
        Assert.Throws<InvalidOperationException>(() =>
            DependencyManager.ValidateGalleryDlAssetUrl("http://codeberg.org/mikf/gallery-dl/releases/download/v1.32.22/gallery-dl.exe"));
        Assert.Throws<InvalidOperationException>(() =>
            DependencyManager.ValidateGalleryDlAssetUrl("https://evil.example.com/mikf/gallery-dl/releases/download/v1.32.22/gallery-dl.exe"));
        Assert.Throws<InvalidOperationException>(() =>
            DependencyManager.ValidateGalleryDlAssetUrl("https://github.com/someoneelse/gallery-dl/releases/download/v1.0/gallery-dl.exe"));

        var settingsSvc = new SettingsService(_paths);
        await settingsSvc.LoadAsync();
        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var depMgr = new DependencyManager(_paths, settingsSvc, runner, http, _logger);

        var installTarget = depMgr.ResolveInstallPath("gallery-dl.exe");
        Assert.EndsWith("gallery-dl.exe", installTarget, StringComparison.OrdinalIgnoreCase);
        Assert.False(depMgr.TryResolveVerifiedTool("gallery-dl.exe", out _));
        Assert.Equal(string.Empty, depMgr.ResolveToolPath("gallery-dl.exe"));

        // Install synthetic verified binary + SHA-256 manifest verification
        Directory.CreateDirectory(_paths.ManagedToolsDirectory);
        var tempBin = Path.Combine(_paths.ManagedToolsDirectory, "gallery-dl.tmp");
        var payload = Encoding.UTF8.GetBytes("synthetic-gallery-dl-binary-v2.1");
        await File.WriteAllBytesAsync(tempBin, payload);
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        var manifest = $"{expectedHash}  gallery-dl.exe\n";
        var verifiedHash = DependencyManager.VerifySha256OrThrow(tempBin, "gallery-dl.exe", manifest);
        Assert.Equal(expectedHash, verifiedHash);

        var finalBin = Path.Combine(_paths.ManagedToolsDirectory, "gallery-dl.exe");
        DependencyManager.InstallVerifiedBinary(tempBin, finalBin, verifiedHash);

        Assert.True(DependencyManager.HasRecordedIntegrity(finalBin));
        Assert.False(DependencyManager.HasUnverifiedBinariesInDirectory(_paths.ManagedToolsDirectory));

        // Tampering invalidates integrity immediately
        await File.WriteAllBytesAsync(finalBin, Encoding.UTF8.GetBytes("tampered"));
        Assert.False(DependencyManager.HasRecordedIntegrity(finalBin));
        Assert.True(DependencyManager.HasUnverifiedBinariesInDirectory(_paths.ManagedToolsDirectory));

        // Removal deletes both binary and sidecar cleanly
        var removed = await depMgr.RemoveGalleryDlAsync();
        Assert.True(removed);
        Assert.False(File.Exists(finalBin));
        Assert.False(File.Exists(finalBin + ".sha256"));
    }

    // ==================== PILLAR 4: REAL OFFLINE MAGICK.NET IMAGE PROCESSING ====================

    [Fact]
    public async Task LocalImageProcessingService_ProbeConvertExifCompressResizeAndSecurityLimits()
    {
        var processor = new LocalImageProcessingService(_logger);

        // Create a real synthetic 400x300 PNG with alpha channel & EXIF profile
        var srcPng = Path.Combine(_tempDir, "sample_photo.png");
        CreateSyntheticImage(srcPng, 400, 300, MagickFormat.Png, withAlpha: true, withExif: true);
        var origBytes = await File.ReadAllBytesAsync(srcPng);

        // 1. Probe image metadata + MediaInspectorFormatter
        var probe = await processor.ProbeImageAsync(srcPng);
        Assert.NotNull(probe);
        Assert.True(probe!.IsValid);
        Assert.True(probe.IsImage);
        Assert.Equal(400, probe.Width);
        Assert.Equal(300, probe.Height);
        Assert.Equal("PNG", probe.ImageFormatName);
        Assert.True(probe.HasAlpha);
        Assert.Equal(1, probe.FrameCount);
        Assert.True(probe.HasExif);

        var summary = MediaInspectorFormatter.FormatSummary(probe);
        Assert.Contains("400x300", summary);
        Assert.Contains("PNG", summary);
        Assert.Contains("Present", summary);

        // 2. Convert PNG -> JPG (with EXIF stripped), WebP, AVIF, ICO (auto-capped to <=256px)
        var outDir = Path.Combine(_tempDir, "converted");
        var jpgRes = await processor.ConvertImageAsync(new LocalImageConvertRequest
        {
            InputFilePath = srcPng,
            OutputDirectory = outDir,
            TargetFormat = ImageFormat.Jpg,
            Quality = 88,
            StripMetadata = true
        });
        Assert.True(jpgRes.Success, jpgRes.TechnicalDetails);
        Assert.True(File.Exists(jpgRes.OutputFilePath));
        var jpgProbe = await processor.ProbeImageAsync(jpgRes.OutputFilePath!);
        Assert.Equal("JPEG", jpgProbe!.ImageFormatName);
        Assert.False(jpgProbe.HasExif);
        Assert.False(jpgProbe.HasAlpha);

        var webpRes = await processor.ConvertImageAsync(new LocalImageConvertRequest
        {
            InputFilePath = srcPng,
            OutputDirectory = outDir,
            TargetFormat = ImageFormat.WebP,
            Quality = 85,
            StripMetadata = false
        });
        Assert.True(webpRes.Success, webpRes.TechnicalDetails);
        Assert.Equal("WEBP", (await processor.ProbeImageAsync(webpRes.OutputFilePath!))!.ImageFormatName);

        var avifRes = await processor.ConvertImageAsync(new LocalImageConvertRequest
        {
            InputFilePath = srcPng,
            OutputDirectory = outDir,
            TargetFormat = ImageFormat.Avif,
            Quality = 75
        });
        Assert.True(avifRes.Success, avifRes.TechnicalDetails);
        Assert.True(new FileInfo(avifRes.OutputFilePath!).Length > 0);

        var icoRes = await processor.ConvertImageAsync(new LocalImageConvertRequest
        {
            InputFilePath = srcPng,
            OutputDirectory = outDir,
            TargetFormat = ImageFormat.Ico
        });
        Assert.True(icoRes.Success, icoRes.TechnicalDetails);
        var icoProbe = await processor.ProbeImageAsync(icoRes.OutputFilePath!);
        Assert.NotNull(icoProbe);
        Assert.True(icoProbe.IsValid);
        Assert.Equal("ICO", icoProbe.ImageFormatName);
        Assert.True(icoProbe.Width is > 0 and <= 256 && icoProbe.Height is > 0 and <= 256);

        // 3. Compress JPEG toward target size in KB
        var noisyJpg = Path.Combine(_tempDir, "noisy.jpg");
        CreateNoisyJpeg(noisyJpg, 800, 600);
        var cmpRes = await processor.CompressImageAsync(new LocalImageCompressRequest
        {
            InputFilePath = noisyJpg,
            OutputDirectory = outDir,
            TargetFormat = ImageFormat.Jpg,
            TargetSizeKb = 25,
            StripMetadata = true
        });
        Assert.True(cmpRes.Success, cmpRes.TechnicalDetails);
        Assert.True(cmpRes.OutputSizeBytes < cmpRes.InputSizeBytes);

        // 4. Resize with aspect ratio + DoNotUpscale guard
        var resizeDown = await processor.ResizeImageAsync(new LocalImageResizeRequest
        {
            InputFilePath = srcPng,
            OutputDirectory = outDir,
            Mode = ImageResizeMode.ExactWidth,
            Width = 200,
            DoNotUpscale = true
        });
        Assert.True(resizeDown.Success, resizeDown.TechnicalDetails);
        var downProbe = await processor.ProbeImageAsync(resizeDown.OutputFilePath!);
        Assert.Equal(200, downProbe!.Width);
        Assert.Equal(150, downProbe.Height);

        var resizeNoUpscale = await processor.ResizeImageAsync(new LocalImageResizeRequest
        {
            InputFilePath = srcPng,
            OutputDirectory = outDir,
            Mode = ImageResizeMode.FitWithin,
            Width = 1920,
            Height = 1080,
            DoNotUpscale = true
        });
        Assert.True(resizeNoUpscale.Success, resizeNoUpscale.TechnicalDetails);
        var noUpProbe = await processor.ProbeImageAsync(resizeNoUpscale.OutputFilePath!);
        Assert.Equal(400, noUpProbe!.Width);
        Assert.Equal(300, noUpProbe.Height);

        // 5. Corrupted file handling & dimension bomb protection & remote protocol blocking
        var corruptPath = Path.Combine(_tempDir, "corrupted.png");
        await File.WriteAllBytesAsync(corruptPath, [0x01, 0x02, 0x03, 0x04, 0x05]);
        var corruptProbe = await processor.ProbeImageAsync(corruptPath);
        Assert.NotNull(corruptProbe);
        Assert.False(corruptProbe!.IsValid);
        var corruptConv = await processor.ConvertImageAsync(new LocalImageConvertRequest
        {
            InputFilePath = corruptPath,
            TargetFormat = ImageFormat.Jpg
        });
        Assert.False(corruptConv.Success);

        var strictProcessor = new LocalImageProcessingService(_logger, maxDimension: 128);
        var bombBlocked = await strictProcessor.ConvertImageAsync(new LocalImageConvertRequest
        {
            InputFilePath = srcPng, // 400x300 exceeds strict 128px limit
            OutputDirectory = outDir,
            TargetFormat = ImageFormat.WebP
        });
        Assert.False(bombBlocked.Success);
        Assert.Contains("limit", bombBlocked.TechnicalDetails, StringComparison.OrdinalIgnoreCase);

        Assert.False(LocalImageProcessingService.IsAllowedLocalImagePath("https://example.com/image.png"));
        Assert.False(LocalImageProcessingService.IsAllowedLocalImagePath("http://127.0.0.1/test.jpg"));
        Assert.False(LocalImageProcessingService.IsAllowedLocalImagePath("msl:evil.xml"));

        // 6. Verify atomic writes left zero temp files and original image untouched
        Assert.Equal(origBytes, await File.ReadAllBytesAsync(srcPng));
        Assert.Empty(Directory.GetFiles(outDir, ".d2u_*"));
    }

    // ==================== PILLAR 2.3: GALLERY ZIP PACKAGING ====================

    [Fact]
    public async Task PackageGalleryToZip_CreatesValidArchiveHandlesCollisionsAndKeepOption()
    {
        var galleryDir = Path.Combine(_tempDir, "gallery_src");
        var zipDestDir = Path.Combine(_tempDir, "gallery_zips");
        Directory.CreateDirectory(galleryDir);

        var f1 = Path.Combine(galleryDir, "img1.png");
        var f2 = Path.Combine(galleryDir, "img2.jpg");
        await File.WriteAllTextAsync(f1, "image-one-bytes");
        await File.WriteAllTextAsync(f2, "image-two-bytes");

        double lastProgress = 0;
        var prog = new Progress<double>(p => lastProgress = p);

        // 1. Package keeping originals
        var zip1 = await DownloadManager.PackageGalleryToZipAsync(
            "My Art Album",
            [f1, f2],
            zipDestDir,
            DuplicateFilePolicy.AutoRename,
            keepOriginalFiles: true,
            progress: prog);

        Assert.NotNull(zip1);
        Assert.True(File.Exists(zip1));
        Assert.True(File.Exists(f1));
        Assert.True(File.Exists(f2));

        using (var archive = ZipFile.OpenRead(zip1!))
        {
            Assert.Equal(2, archive.Entries.Count);
            Assert.Contains(archive.Entries, e => e.Name == "img1.png");
            Assert.Contains(archive.Entries, e => e.Name == "img2.jpg");
        }

        // 2. Collision creates numbered zip AND keepOriginalFiles=false deletes source files
        var zip2 = await DownloadManager.PackageGalleryToZipAsync(
            "My Art Album",
            [f1, f2],
            zipDestDir,
            DuplicateFilePolicy.AutoRename,
            keepOriginalFiles: false);

        Assert.NotNull(zip2);
        Assert.NotEqual(zip1, zip2);
        Assert.Contains("(1).zip", zip2!, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(f1));
        Assert.False(File.Exists(f2));
        Assert.True(lastProgress >= 0);
    }

    // ==================== PILLAR 4.2 & 5.1: SUPPORTED EXTENSIONS & LOCALIZATION PARITY ====================

    [Fact]
    public void LocalMediaConverterService_AcceptsAndCategorizesImageExtensions()
    {
        var imgFile = Path.Combine(_tempDir, "art.webp");
        var avifFile = Path.Combine(_tempDir, "hdr.avif");
        var mp3File = Path.Combine(_tempDir, "song.mp3");
        var mp4File = Path.Combine(_tempDir, "clip.mp4");
        File.WriteAllText(imgFile, "x");
        File.WriteAllText(avifFile, "x");
        File.WriteAllText(mp3File, "x");
        File.WriteAllText(mp4File, "x");

        var expanded = LocalMediaConverterService.ExpandSupportedMediaPaths([_tempDir]);
        Assert.Equal(4, expanded.Count);
        Assert.Equal(MediaCategory.Image, LocalMediaConverterService.DetectMediaCategory(imgFile));
        Assert.Equal(MediaCategory.Image, LocalMediaConverterService.DetectMediaCategory(avifFile));
        Assert.Equal(MediaCategory.Audio, LocalMediaConverterService.DetectMediaCategory(mp3File));
        Assert.Equal(MediaCategory.Video, LocalMediaConverterService.DetectMediaCategory(mp4File));
    }

    [Fact]
    public void LocalizationDictionaries_HaveExactKeyParityAcrossPtBrEnUsEsEs()
    {
        var repoRoot = FindRepoRoot();
        var locDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App", "Resources", "Localization");
        var ptKeys = ReadXamlKeys(Path.Combine(locDir, "Strings.pt-BR.xaml"));
        var enKeys = ReadXamlKeys(Path.Combine(locDir, "Strings.en-US.xaml"));
        var esKeys = ReadXamlKeys(Path.Combine(locDir, "Strings.es-ES.xaml"));

        Assert.True(ptKeys.Count >= 450);
        Assert.Equal(ptKeys, enKeys);
        Assert.Equal(ptKeys, esKeys);
    }

    [Fact]
    public async Task MediaAnalysisService_MissingGalleryDlOnPixivSignalsActionableErrorAndFallbackRecommendsBanner()
    {
        var settingsSvc = new SettingsService(_paths);
        await settingsSvc.LoadAsync();
        using var runner = new ProcessRunner();
        using var http = new HttpClient();
        var deps = new DependencyManager(_paths, settingsSvc, runner, http, _logger);
        var thumbs = new StubThumbnailCache();

        // 1. Without gallery-dl installed, Pixiv URL with no returning extractor raises Error_MissingGalleryDl
        var emptyExtractor = new StubExtractor("NoOp", 10, _ => false, (_, _) => null);
        var serviceMissing = new MediaAnalysisService([emptyExtractor], thumbs, _logger, deps);
        var missingEx = await Assert.ThrowsAsync<MediaExtractionException>(() =>
            serviceMissing.AnalyzeAsync("https://www.pixiv.net/en/artworks/12345678", MediaCategory.Image));
        Assert.Equal("Error_MissingGalleryDl", missingEx.ResourceKey);

        // 2. When fallback extractor returns image metadata on a gallery-capable platform without gallery-dl, GalleryDlRecommended is flagged
        var fallbackExtractor = new StubExtractor(
            "PublicFallback",
            20,
            _ => true,
            (uri, platform) => new MediaAnalysisResult
            {
                SourceUrl = uri.AbsoluteUri,
                Platform = platform,
                Title = "Gallery Post",
                Author = "artist",
                ExtractorUsed = "PublicFallback",
                Items =
                [
                    new MediaItemInfo
                    {
                        Id = "img_1",
                        Title = "Image 1",
                        SourceUrl = uri.AbsoluteUri,
                        MediaKind = MediaKind.Image,
                        DirectMediaUrl = "https://cdn.example.com/photo.jpg"
                    }
                ]
            });

        var serviceFallback = new MediaAnalysisService([fallbackExtractor], thumbs, _logger, deps);
        var result = await serviceFallback.AnalyzeAsync("https://www.pinterest.com/pin/12345/", MediaCategory.Image);
        Assert.True(result.GalleryDlRecommended);
        Assert.Single(result.Items);
    }

    private sealed class StubThumbnailCache : IThumbnailCache
    {
        public Task<string?> GetOrDownloadAsync(string? thumbnailUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
        public void PruneOldEntries(int maxAgeDays) { }
    }

    private sealed class StubExtractor(
        string name,
        int priority,
        Func<Uri, bool> canHandle,
        Func<Uri, PlatformDescriptor, MediaAnalysisResult?> extract) : IMediaExtractor
    {
        public string Name { get; } = name;
        public int Priority { get; } = priority;
        public bool CanHandle(Uri uri, PlatformDescriptor platform) => canHandle(uri);
        public Task<MediaAnalysisResult?> ExtractAsync(Uri uri, PlatformDescriptor platform, CancellationToken cancellationToken = default) =>
            Task.FromResult(extract(uri, platform));
    }

    private static void CreateSyntheticImage(string path, uint width, uint height, MagickFormat format, bool withAlpha, bool withExif)
    {
        using var img = new MagickImage(withAlpha ? new MagickColor(40, 120, 220, 180) : MagickColors.SteelBlue, width, height);
        if (withExif)
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Artist, "down2u-test");
            exif.SetValue(ExifTag.Software, "down2u v2.1");
            img.SetProfile(exif);
        }
        img.Write(path, format);
    }

    private static void CreateNoisyJpeg(string path, uint width, uint height)
    {
        var rng = new Random(42);
        var pixels = new byte[width * height * 3];
        rng.NextBytes(pixels);
        var settings = new PixelReadSettings(width, height, StorageType.Char, PixelMapping.RGB);
        using var img = new MagickImage();
        img.ReadPixels(pixels, settings);
        img.Quality = 98;
        img.Write(path, MagickFormat.Jpeg);
    }

    private static HashSet<string> ReadXamlKeys(string path)
    {
        var doc = XDocument.Load(path);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return doc.Root!.Elements()
            .Select(e => e.Attribute(x + "Key")?.Value)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "UniversalVideoDownloader.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
