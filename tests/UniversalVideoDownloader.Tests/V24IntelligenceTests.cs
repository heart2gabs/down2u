using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Infrastructure.AI;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using Xunit;

namespace UniversalVideoDownloader.Tests;

public sealed class V24IntelligenceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;
    private readonly DiagnosticsLogger _logger;

    public V24IntelligenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "d2u_v24_tests_" + Guid.NewGuid().ToString("N"));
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
            // Ignore transient file lock
        }
    }

    private sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        public int CallCount { get; private set; }

        public MockHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return _responder(request, cancellationToken);
        }
    }

    private (OptionalComponentManager Manager, SqliteOptionalComponentRepository Repo, MockHttpHandler Handler) CreateTestManager(
        IReadOnlyList<OptionalComponentDescriptor> catalog,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        var factory = new SqliteConnectionFactory(_paths);
        var repo = new SqliteOptionalComponentRepository(factory);
        var settings = new SettingsService(_paths);
        var runner = new ProcessRunner();
        var handler = new MockHttpHandler(responder);
        var http = new HttpClient(handler);
        var deps = new DependencyManager(_paths, settings, runner, http, _logger);
        var manager = new OptionalComponentManager(_paths, repo, deps, http, _logger, catalog);
        return (manager, repo, handler);
    }

    private static string Sha256OfBytes(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    // ==================== PILLAR 1: CATALOG, LICENSES, SHA-256 & COMPONENT MANAGER ====================

    [Fact]
    public void OfficialCatalog_AllEntriesHaveValidOrigins_Sha256_AndPermissiveOpenLicenses()
    {
        var catalog = OptionalComponentManager.BuildOfficialCatalog();
        Assert.NotEmpty(catalog);

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var comp in catalog)
        {
            Assert.True(ids.Add(comp.Id), $"Duplicate component ID: {comp.Id}");
            Assert.True(OptionalComponentManager.IsPermissiveOpenLicense(comp.License),
                $"Component {comp.Id} has non-permissive or disallowed license: {comp.License}");
            Assert.False(comp.License.Contains("CC-BY-NC", StringComparison.OrdinalIgnoreCase),
                $"Non-commercial CC-BY-NC model forbidden: {comp.Id}");
            Assert.True(comp.EstimatedSizeBytes > 0);
            Assert.False(string.IsNullOrWhiteSpace(comp.DescriptionKey));
            Assert.False(string.IsNullOrWhiteSpace(comp.RequirementsKey));

            if (!comp.ManagedByDependencyManager)
            {
                OptionalComponentManager.ValidateComponentUrl(comp.DownloadUrlX64);
                Assert.Matches(@"\A[0-9a-f]{64}\z", comp.ExpectedSha256X64);
                if (!string.IsNullOrWhiteSpace(comp.DownloadUrlArm64))
                {
                    OptionalComponentManager.ValidateComponentUrl(comp.DownloadUrlArm64);
                    Assert.Matches(@"\A[0-9a-f]{64}\z", comp.ExpectedSha256Arm64!);
                }
            }
        }
    }

    [Theory]
    [InlineData("MIT", true)]
    [InlineData("Apache-2.0", true)]
    [InlineData("BSD-3-Clause / MIT", true)]
    [InlineData("MIT / Apache-2.0", true)]
    [InlineData("GPL-2.0-only", true)]
    [InlineData("CC-BY-NC-4.0", false)]
    [InlineData("Non-Commercial", false)]
    [InlineData("Proprietary", false)]
    [InlineData("", false)]
    public void LicensePolicy_RejectsNonCommercialAndProprietaryWeights(string license, bool expectedAllowed)
    {
        Assert.Equal(expectedAllowed, OptionalComponentManager.IsPermissiveOpenLicense(license));
    }

    [Theory]
    [InlineData("https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip", true)]
    [InlineData("https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin", true)]
    [InlineData("https://huggingface.co/onnx-community/BiRefNet_lite-ONNX/resolve/abc/onnx/model_fp16.onnx", true)]
    [InlineData("https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.directml/1.24.4/microsoft.ml.onnxruntime.directml.1.24.4.nupkg", true)]
    [InlineData("https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/abc/por.traineddata", true)]
    [InlineData("http://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip", false)]
    [InlineData("https://evil.example.com/ggml-base.bin", false)]
    [InlineData("https://github.com/random-user/malware/releases/download/v1/x.exe", false)]
    [InlineData("https://user:pass@github.com/ggml-org/whisper.cpp/releases/download/b5907/x.zip", false)]
    [InlineData("https://github.com/ggml-org/whisper.cpp/releases/download/../../../etc/passwd", false)]
    public void ValidateComponentUrl_EnforcesStrictOfficialAllowlist(string url, bool expectedValid)
    {
        if (expectedValid)
        {
            OptionalComponentManager.ValidateComponentUrl(url);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => OptionalComponentManager.ValidateComponentUrl(url));
        }
    }

    [Fact]
    public async Task OptionalComponentManager_InstallVerifyCalculateDiskAndCleanRemove_SucceedsOffline()
    {
        var payload = Encoding.UTF8.GetBytes("verified-offline-ai-model-weights-v24-test-payload");
        var sha = Sha256OfBytes(payload);
        var url = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/test-model.bin";

        var desc = new OptionalComponentDescriptor
        {
            Id = "test-model",
            DisplayName = "Test Model",
            DescriptionKey = "AiComp_WhisperTinyDesc",
            RequirementsKey = "AiReq_CpuLight",
            Kind = OptionalComponentKind.Model,
            Category = OptionalComponentCategory.Transcription,
            Version = "1.0.0",
            EstimatedSizeBytes = payload.Length,
            License = "MIT",
            DownloadUrlX64 = url,
            ExpectedSha256X64 = sha,
            RelativeEntryPath = Path.Combine("test", "test-model.bin")
        };

        var (manager, repo, handler) = CreateTestManager([desc], (_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            resp.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(resp);
        });

        var reportedPercents = new List<double>();
        var progress = new Progress<(double Percent, string Message)>(p => reportedPercents.Add(p.Percent));

        var installRes = await manager.InstallAsync("test-model", progress);
        Assert.True(installRes.Success);
        Assert.Equal(payload.Length, installRes.SizeBytes);
        Assert.NotNull(installRes.InstalledPath);
        Assert.True(File.Exists(installRes.InstalledPath));
        Assert.True(File.Exists(installRes.InstalledPath + ".sha256"));
        Assert.True(manager.IsComponentReady("test-model"));
        Assert.Equal(1, handler.CallCount);

        // Disk calculation includes installed model bytes
        Assert.True(manager.CalculateTotalInstalledBytes() >= payload.Length);

        // SQLite record persisted
        var record = await repo.GetByIdAsync("test-model");
        Assert.NotNull(record);
        Assert.Equal(sha, record.Sha256);
        Assert.Equal("MIT", record.License);

        // Re-running InstallAsync without forceReinstall hits local verified cache (0 extra HTTP calls)
        var secondRes = await manager.InstallAsync("test-model");
        Assert.True(secondRes.Success);
        Assert.Equal(1, handler.CallCount);

        // 1-click clean removal deletes file, sidecar, empty folder & SQLite row
        var removed = await manager.RemoveAsync("test-model");
        Assert.True(removed);
        Assert.False(File.Exists(installRes.InstalledPath));
        Assert.False(File.Exists(installRes.InstalledPath + ".sha256"));
        Assert.False(manager.IsComponentReady("test-model"));
        Assert.Null(await repo.GetByIdAsync("test-model"));
    }

    [Fact]
    public async Task OptionalComponentManager_TamperedSha256_RefusesInstallAndCleansTempFiles()
    {
        var payload = Encoding.UTF8.GetBytes("tampered-malicious-bytes");
        var wrongSha = new string('a', 64);

        var desc = new OptionalComponentDescriptor
        {
            Id = "tampered-model",
            DisplayName = "Tampered Model",
            DescriptionKey = "AiComp_WhisperTinyDesc",
            RequirementsKey = "AiReq_CpuLight",
            Kind = OptionalComponentKind.Model,
            Category = OptionalComponentCategory.Transcription,
            Version = "1.0.0",
            EstimatedSizeBytes = payload.Length,
            License = "MIT",
            DownloadUrlX64 = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/tampered.bin",
            ExpectedSha256X64 = wrongSha,
            RelativeEntryPath = Path.Combine("tampered", "tampered.bin")
        };

        var (manager, repo, _) = CreateTestManager([desc], (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }));

        var res = await manager.InstallAsync("tampered-model");
        Assert.False(res.Success);
        Assert.Equal("AiComp_ErrorSha256", res.ErrorResourceKey);
        Assert.False(manager.IsComponentReady("tampered-model"));
        Assert.Null(await repo.GetByIdAsync("tampered-model"));

        var targetDir = Path.Combine(_paths.ModelsDirectory, "tampered");
        if (Directory.Exists(targetDir))
        {
            Assert.Empty(Directory.EnumerateFiles(targetDir));
        }
    }

    [Fact]
    public async Task OptionalComponentManager_UntrustedOrigin_RefusesBeforeNetworkRequest()
    {
        var desc = new OptionalComponentDescriptor
        {
            Id = "evil-model",
            DisplayName = "Evil Model",
            DescriptionKey = "AiComp_WhisperTinyDesc",
            RequirementsKey = "AiReq_CpuLight",
            Kind = OptionalComponentKind.Model,
            Category = OptionalComponentCategory.Transcription,
            Version = "1.0.0",
            EstimatedSizeBytes = 100,
            License = "MIT",
            DownloadUrlX64 = "https://untrusted.example.org/model.onnx",
            ExpectedSha256X64 = new string('b', 64),
            RelativeEntryPath = Path.Combine("evil", "model.onnx")
        };

        var (manager, _, handler) = CreateTestManager([desc], (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        var res = await manager.InstallAsync("evil-model");
        Assert.False(res.Success);
        Assert.Equal("AiComp_ErrorUntrustedOrigin", res.ErrorResourceKey);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task OptionalComponentManager_CancelledDownload_ThrowsAndCleansTempFile()
    {
        using var cts = new CancellationTokenSource();
        var desc = new OptionalComponentDescriptor
        {
            Id = "cancel-model",
            DisplayName = "Cancel Model",
            DescriptionKey = "AiComp_WhisperTinyDesc",
            RequirementsKey = "AiReq_CpuLight",
            Kind = OptionalComponentKind.Model,
            Category = OptionalComponentCategory.Transcription,
            Version = "1.0.0",
            EstimatedSizeBytes = 1024,
            License = "MIT",
            DownloadUrlX64 = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/cancel.bin",
            ExpectedSha256X64 = new string('c', 64),
            RelativeEntryPath = Path.Combine("cancel", "cancel.bin")
        };

        var (manager, _, _) = CreateTestManager([desc], async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(10, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.InstallAsync("cancel-model", cancellationToken: cts.Token));

        var dir = Path.Combine(_paths.ModelsDirectory, "cancel");
        if (Directory.Exists(dir))
            Assert.Empty(Directory.EnumerateFiles(dir));
    }

    [Fact]
    public async Task SqliteOptionalComponentRepository_IdempotentInit_UpsertAndDelete()
    {
        var factory = new SqliteConnectionFactory(_paths);
        var repo = new SqliteOptionalComponentRepository(factory);

        await repo.InitializeAsync();
        await repo.InitializeAsync(); // Idempotent check

        var rec = new InstalledComponentRecord
        {
            ComponentId = OptionalComponentIds.BgU2NetP,
            Version = "1.0",
            InstalledPath = Path.Combine(_paths.ModelsDirectory, "bg-removal", "u2netp.onnx"),
            SizeBytes = 4_574_861,
            Sha256 = new string('1', 64),
            License = "Apache-2.0",
            InstalledAtUtc = DateTime.UtcNow
        };
        await repo.UpsertAsync(rec);

        var loaded = await repo.GetByIdAsync(OptionalComponentIds.BgU2NetP);
        Assert.NotNull(loaded);
        Assert.Equal("1.0", loaded.Version);
        Assert.Equal(4_574_861, loaded.SizeBytes);

        await repo.UpsertAsync(rec with { Version = "1.1", SizeBytes = 5_000_000 });
        var updated = await repo.GetByIdAsync(OptionalComponentIds.BgU2NetP);
        Assert.NotNull(updated);
        Assert.Equal("1.1", updated.Version);
        Assert.Equal(5_000_000, updated.SizeBytes);

        await repo.DeleteAsync(OptionalComponentIds.BgU2NetP);
        Assert.Null(await repo.GetByIdAsync(OptionalComponentIds.BgU2NetP));
    }

    [Fact]
    public async Task AppSettings_V24AiPreferences_NormalizeAndPersistCleanly()
    {
        var settingsService = new SettingsService(_paths);
        var s = AppSettings.CreateDefault();
        Assert.Equal(AiExecutionPreference.Auto, s.AiExecutionPreference);
        Assert.Equal("base", s.DefaultWhisperModel);
        Assert.Equal("auto", s.DefaultWhisperLanguage);
        Assert.Equal("u2netp", s.DefaultBgRemovalModel);

        // Invalid values should normalize cleanly
        s.DefaultWhisperModel = "invalid_model";
        s.DefaultBgRemovalModel = "cc-by-nc-model";
        s.AiExecutionPreference = AiExecutionPreference.CpuOnly;
        await settingsService.SaveAsync(s);

        var reloaded = await settingsService.LoadAsync();
        Assert.Equal(AiExecutionPreference.CpuOnly, reloaded.AiExecutionPreference);
        Assert.Equal("base", reloaded.DefaultWhisperModel);
        Assert.Equal("u2netp", reloaded.DefaultBgRemovalModel);
    }

    // ==================== PILLAR 2: WHISPER.CPP TRANSCRIPTION TESTS ====================

    [Fact]
    public void Whisper_ArgumentBuildersAndProgressParser_ProduceHardenedOfflinePipeline()
    {
        var wavArgs = LocalTranscriptionService.BuildFfmpegWavArguments("C:\\video.mp4", "C:\\tmp\\a.wav");
        Assert.Contains("-protocol_whitelist", wavArgs);
        Assert.Contains("file,pipe", wavArgs);
        Assert.Contains("16000", wavArgs);
        Assert.Contains("pcm_s16le", wavArgs);

        var wArgs = LocalTranscriptionService.BuildWhisperArguments(
            "C:\\models\\ggml-base.bin",
            "C:\\tmp\\a.wav",
            "C:\\tmp\\out",
            "pt",
            translateToEnglish: true,
            exportSrt: true,
            exportVtt: true,
            useCpuOnly: true,
            threads: 4);

        Assert.Contains("-m", wArgs);
        Assert.Contains("-l", wArgs);
        Assert.Contains("pt", wArgs);
        Assert.Contains("-osrt", wArgs);
        Assert.Contains("-ovtt", wArgs);
        Assert.Contains("-tr", wArgs);
        Assert.Contains("-ng", wArgs);
        Assert.Contains("-pp", wArgs);

        Assert.True(LocalTranscriptionService.TryParseWhisperProgress("whisper_print_progress_callback: progress =  68%", out var pct));
        Assert.Equal(68.0, pct);
        Assert.False(LocalTranscriptionService.TryParseWhisperProgress("random log line", out _));

        Assert.True(LocalTranscriptionService.IsGpuFailureOutput("ggml_vulkan: out of memory allocating buffer"));
        Assert.False(LocalTranscriptionService.IsGpuFailureOutput("whisper_full: done"));

        var embedArgs = LocalTranscriptionService.BuildFfmpegEmbedSubtitleArguments("C:\\v.mp4", "C:\\v.srt", "C:\\out.mp4", "mov_text");
        Assert.Contains("-protocol_whitelist", embedArgs);
        Assert.Contains("copy", embedArgs);
        Assert.Contains("mov_text", embedArgs);
    }

    [Fact]
    public async Task LocalTranscriptionService_ReturnsMissingComponentId_WhenNotInstalled()
    {
        var (manager, _, _) = CreateTestManager(OptionalComponentManager.BuildOfficialCatalog(), (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        var settings = new SettingsService(_paths);
        using var runner = new ProcessRunner();
        using var gate = new AiExecutionGate();
        var deps = new DependencyManager(_paths, settings, runner, new HttpClient(), _logger);
        var svc = new LocalTranscriptionService(manager, deps, runner, gate, _logger);

        var fakeFile = Path.Combine(_tempDir, "sample.mp4");
        await File.WriteAllBytesAsync(fakeFile, [0, 1, 2, 3]);

        var res = await svc.TranscribeAsync(new TranscriptionRequest { InputFilePath = fakeFile });
        Assert.False(res.Success);
        Assert.Equal(OptionalComponentIds.WhisperCli, res.MissingComponentId);
        Assert.Equal("AiComp_MissingRequired", res.ErrorResourceKey);
    }

    // ==================== PILLAR 3: VISION (ONNX BG REMOVAL, TESSERACT OCR, REAL-ESRGAN) ====================

    [Fact]
    public void BackgroundRemoval_TensorNormalizationAndAlphaMatte_ProduceExpectedValues()
    {
        Assert.Equal(320, LocalBackgroundRemovalService.GetModelInputSize(BackgroundRemovalModel.U2NetP));
        Assert.Equal(1024, LocalBackgroundRemovalService.GetModelInputSize(BackgroundRemovalModel.BiRefNetLite));

        // 2x1 image: pure white (255,255,255) and pure black (0,0,0)
        byte[] rgb = [255, 255, 255, 0, 0, 0];
        var nchw = LocalBackgroundRemovalService.NormalizeRgbBytesToNchw(rgb, 2, 1);
        Assert.Equal(6, nchw.Length);
        Assert.True(nchw[0] > 2.0f);  // White R > 2
        Assert.True(nchw[1] < -2.0f); // Black R < -2

        // Probability mask (U²-Netp)
        var probAlpha = LocalBackgroundRemovalService.NormalizeMaskToAlphaBytes([0.0f, 0.5f, 1.0f], applySigmoidIfLogits: false);
        Assert.Equal(0, probAlpha[0]);
        Assert.InRange(probAlpha[1], 126, 129);
        Assert.Equal(255, probAlpha[2]);

        // Logit mask (BiRefNet Lite)
        var logitAlpha = LocalBackgroundRemovalService.NormalizeMaskToAlphaBytes([-10.0f, 0.0f, 10.0f], applySigmoidIfLogits: true);
        Assert.Equal(0, logitAlpha[0]);
        Assert.InRange(logitAlpha[1], 126, 129);
        Assert.Equal(255, logitAlpha[2]);
    }

    [Fact]
    public void OcrService_ArgumentsAndTextNormalization_WorkCleanly()
    {
        var args = LocalOcrService.BuildTesseractArguments("C:\\img.png", "C:\\tessdata", ["por", "eng", "invalid"], 3);
        Assert.Equal("C:\\img.png", args[0]);
        Assert.Equal("stdout", args[1]);
        Assert.Contains("--tessdata-dir", args);
        Assert.Contains("por+eng", args);
        Assert.Contains("--oem", args);
        Assert.Contains("--psm", args);

        var cleaned = LocalOcrService.NormalizeOcrText("Linha 1   \r\n\r\n\r\n\r\nLinha 2\f");
        Assert.Equal($"Linha 1{Environment.NewLine}{Environment.NewLine}Linha 2", cleaned);
    }

    [Fact]
    public void UpscaleService_DimensionSafetyGuard_ModelSelection_AndProgressParsing()
    {
        // Safe 1080p -> 4K (2x) and 8K (4x)
        var ok2x = LocalImageUpscaleService.ValidateOutputDimensions(1920, 1080, ImageUpscaleScale.X2);
        Assert.True(ok2x.IsValid);
        Assert.Equal((3840, 2160), (ok2x.TargetWidth, ok2x.TargetHeight));

        // Unsafe huge 8000x8000 at 4x (32000x32000) blocked before invoking GPU
        var tooLarge = LocalImageUpscaleService.ValidateOutputDimensions(8000, 8000, ImageUpscaleScale.X4);
        Assert.False(tooLarge.IsValid);

        // Model selection
        Assert.Equal(("realesrgan-x4plus", 4, true), LocalImageUpscaleService.SelectModelAndInternalScale(ImageUpscaleModel.General, ImageUpscaleScale.X2));
        Assert.Equal(("realesrgan-x4plus", 4, false), LocalImageUpscaleService.SelectModelAndInternalScale(ImageUpscaleModel.General, ImageUpscaleScale.X4));
        Assert.Equal(("realesr-animevideov3-x2", 2, false), LocalImageUpscaleService.SelectModelAndInternalScale(ImageUpscaleModel.Anime, ImageUpscaleScale.X2));
        Assert.Equal(("realesrgan-x4plus-anime", 4, false), LocalImageUpscaleService.SelectModelAndInternalScale(ImageUpscaleModel.Anime, ImageUpscaleScale.X4));

        var args = LocalImageUpscaleService.BuildRealEsrganArguments("in.png", "out.png", "models", "realesrgan-x4plus", 4, "png", tileSize: 128);
        Assert.Contains("-t", args);
        Assert.Contains("128", args);

        Assert.True(LocalImageUpscaleService.TryParseRealEsrganProgress("45.50%", out var pct));
        Assert.Equal(45.5, pct);
        Assert.True(LocalImageUpscaleService.IsVulkanMissingError("vkEnumeratePhysicalDevices failed -3"));
        Assert.True(LocalImageUpscaleService.IsVramExhaustedError("vkAllocateMemory failed ERROR_OUT_OF_DEVICE_MEMORY"));
    }

    // ==================== PILLAR 4: DEEPFILTERNET3 AUDIO ENHANCE & AI GATE ====================

    [Fact]
    public void AudioEnhanceService_ArgumentsEnforce48kHzAndHardenedFfmpeg()
    {
        var prepArgs = LocalAudioEnhanceService.BuildFfmpegTo48kWavArguments("C:\\voice.mp3", "C:\\tmp\\in.wav");
        Assert.Contains("-protocol_whitelist", prepArgs);
        Assert.Contains("48000", prepArgs);
        Assert.Contains("pcm_s16le", prepArgs);

        var dfArgs = LocalAudioEnhanceService.BuildDeepFilterArguments("C:\\tmp\\in.wav", "C:\\tmp\\out", 24.0, enablePostFilter: true);
        Assert.Contains("-D", dfArgs);
        Assert.Contains("--pf", dfArgs);
        Assert.Contains("-a", dfArgs);
        Assert.Contains("24", dfArgs);

        var flacArgs = LocalAudioEnhanceService.BuildOutputEncodeArguments("C:\\tmp\\out\\in.wav", "C:\\final.flac", AudioFormat.Flac);
        Assert.Contains("flac", flacArgs);
        Assert.Contains("-protocol_whitelist", flacArgs);
    }

    [Fact]
    public async Task AiExecutionGate_SerializesConcurrentJobsToOneAtATime()
    {
        using var gate = new AiExecutionGate();
        var active = 0;
        var maxObserved = 0;

        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            using var lease = await gate.AcquireAsync();
            var now = Interlocked.Increment(ref active);
            maxObserved = Math.Max(maxObserved, now);
            await Task.Delay(25);
            Interlocked.Decrement(ref active);
        }));

        await Task.WhenAll(tasks);
        Assert.Equal(1, maxObserved);
    }

    // ==================== PILLAR 5: ZERO BASE BLOAT & 3-LANGUAGE PARITY ====================

    [Fact]
    public void BaseApplicationBuild_ContainsZeroEmbeddedAiModelsOrNativeAiRuntimes()
    {
        var repoRoot = FindRepoRoot();
        var candidateBinDirs = new[]
        {
            Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App", "bin"),
            Path.Combine(repoRoot, "src", "UniversalVideoDownloader.Infrastructure", "bin"),
            Path.Combine(repoRoot, "src", "UniversalVideoDownloader.Core", "bin"),
            AppContext.BaseDirectory
        }
        .Where(Directory.Exists)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

        Assert.NotEmpty(candidateBinDirs);

        var forbiddenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "onnxruntime.dll",
            "onnxruntime_providers_shared.dll",
            "DirectML.dll",
            "whisper-cli.exe",
            "whisper.dll",
            "ggml.dll",
            "tesseract.exe",
            "tesseract55.dll",
            "leptonica-1.87.0.dll",
            "realesrgan-ncnn-vulkan.exe",
            "deep-filter.exe"
        };

        var forbiddenExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".onnx",
            ".traineddata",
            ".param"
        };

        foreach (var binDir in candidateBinDirs)
        {
            foreach (var file in Directory.EnumerateFiles(binDir, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                var ext = Path.GetExtension(file);
                Assert.False(forbiddenFileNames.Contains(name), $"Forbidden native AI runtime found in base build output: {file}");
                Assert.False(forbiddenExtensions.Contains(ext), $"Forbidden AI model file found in base build output: {file}");
                Assert.False(name.StartsWith("ggml-", StringComparison.OrdinalIgnoreCase) && ext.Equals(".bin", StringComparison.OrdinalIgnoreCase),
                    $"Forbidden Whisper GGML model found in base build output: {file}");
            }
        }
    }

    [Fact]
    public void Localization_V24KeysHave100PercentParityAcrossPtBrEnUsEsEs()
    {
        var repoRoot = FindRepoRoot();
        var locDir = Path.Combine(repoRoot, "src", "UniversalVideoDownloader.App", "Resources", "Localization");

        HashSet<string> ReadKeys(string fileName)
        {
            var doc = XDocument.Load(Path.Combine(locDir, fileName));
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            return doc.Descendants()
                .Select(e => e.Attribute(x + "Key")?.Value)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k!)
                .ToHashSet(StringComparer.Ordinal);
        }

        var pt = ReadKeys("Strings.pt-BR.xaml");
        var en = ReadKeys("Strings.en-US.xaml");
        var es = ReadKeys("Strings.es-ES.xaml");

        Assert.Equal(pt.Count, en.Count);
        Assert.Equal(pt.Count, es.Count);
        Assert.Empty(pt.Except(en));
        Assert.Empty(en.Except(pt));
        Assert.Empty(pt.Except(es));
        Assert.Empty(es.Except(pt));

        // Verify key v2.4 sections are present
        Assert.Contains("Settings_TabComponents", pt);
        Assert.Contains("Tools_AiSubtitlesTitle", pt);
        Assert.Contains("Tools_AiBgTitle", pt);
        Assert.Contains("Tools_AiOcrTitle", pt);
        Assert.Contains("Tools_AiUpscaleTitle", pt);
        Assert.Contains("Tools_AiAudioDenoiseTitle", pt);
        Assert.Contains("QuickAccess_Subtitles", pt);
    }

    [Fact]
    [Trait("Category", "AiE2E")]
    public async Task AiE2E_OptionalLocalModels_RunWhenInstalledOnMachine()
    {
        var localPaths = new AppPaths(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "down2u"));
        var factory = new SqliteConnectionFactory(localPaths);
        var repo = new SqliteOptionalComponentRepository(factory);
        var settings = new SettingsService(localPaths);
        using var runner = new ProcessRunner();
        using var gate = new AiExecutionGate();
        var deps = new DependencyManager(localPaths, settings, runner, new HttpClient(), _logger);
        var components = new OptionalComponentManager(localPaths, repo, deps, new HttpClient(), _logger);

        // Opt-in real check: if DeepFilterNet3 is already installed on developer PC, verify CLI executes --version cleanly
        var dfPath = components.ResolveVerifiedPath(OptionalComponentIds.DeepFilterNetCli);
        if (!string.IsNullOrWhiteSpace(dfPath))
        {
            var ver = await runner.RunBufferedAsync(dfPath, ["--version"], timeout: TimeSpan.FromSeconds(10));
            Assert.Equal(0, ver.ExitCode);
        }

        // If Tesseract is already installed on developer PC, verify CLI executes --version cleanly
        var tessPath = components.ResolveVerifiedPath(OptionalComponentIds.TesseractCli);
        if (!string.IsNullOrWhiteSpace(tessPath))
        {
            var ver = await runner.RunBufferedAsync(tessPath, ["--version"], timeout: TimeSpan.FromSeconds(10));
            Assert.Equal(0, ver.ExitCode);
        }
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
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
