using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.Infrastructure.AI;

public static class OptionalComponentIds
{
    public const string GalleryDl = "gallery-dl";

    public const string WhisperCli = "whisper-cli";
    public const string WhisperTiny = "whisper-tiny";
    public const string WhisperBase = "whisper-base";
    public const string WhisperSmall = "whisper-small";
    public const string WhisperMedium = "whisper-medium";

    public const string OnnxRuntimeDml = "onnxruntime-dml";
    public const string BgU2NetP = "bg-u2netp";
    public const string BgBiRefNetLite = "bg-birefnet-lite";

    public const string TesseractCli = "tesseract-cli";
    public const string OcrPor = "ocr-por";
    public const string OcrEng = "ocr-eng";
    public const string OcrSpa = "ocr-spa";
    public const string OcrFra = "ocr-fra";
    public const string OcrDeu = "ocr-deu";
    public const string OcrIta = "ocr-ita";

    public const string RealEsrganVulkan = "realesrgan-vulkan";
    public const string DeepFilterNetCli = "deepfilternet-cli";

    public static string ForWhisperModel(WhisperModelSize size) => size switch
    {
        WhisperModelSize.Tiny => WhisperTiny,
        WhisperModelSize.Small => WhisperSmall,
        WhisperModelSize.Medium => WhisperMedium,
        _ => WhisperBase
    };

    public static string ForBackgroundRemovalModel(BackgroundRemovalModel model) => model switch
    {
        BackgroundRemovalModel.BiRefNetLite => BgBiRefNetLite,
        _ => BgU2NetP
    };

    public static string ForOcrLanguage(string langCode) => langCode.Trim().ToLowerInvariant() switch
    {
        "por" => OcrPor,
        "eng" => OcrEng,
        "spa" => OcrSpa,
        "fra" => OcrFra,
        "deu" => OcrDeu,
        "ita" => OcrIta,
        _ => string.Empty
    };
}

/// <summary>
/// Manages on-demand download, constant-time SHA-256 verification, disk accounting,
/// SQLite catalog persistence, and 1-click clean removal for all optional components &amp; local AI models.
/// Ensures 0 MB of AI runtimes or model weights are bundled in the base down2u installer/portable ZIP.
/// </summary>
public sealed class OptionalComponentManager : IOptionalComponentManager
{
    private const long MaxSingleDownloadBytes = 2L * 1024 * 1024 * 1024; // 2 GB safety cap
    private const long MaxExtractedEntryBytes = 512L * 1024 * 1024;     // 512 MB zip-bomb cap
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ChunkInactivityTimeout = TimeSpan.FromSeconds(45);
    private static readonly Regex Sha256HexRegex = new(@"\A[0-9a-fA-F]{64}\z", RegexOptions.Compiled);

    private static readonly (string Host, string PathPrefix)[] AllowedOrigins =
    [
        ("github.com", "/ggml-org/whisper.cpp/releases/download/"),
        ("github.com", "/danielgatis/rembg/releases/download/"),
        ("github.com", "/xinntao/Real-ESRGAN/releases/download/"),
        ("github.com", "/Rikorose/DeepFilterNet/releases/download/"),
        ("github.com", "/mikf/gallery-dl/releases/download/"),
        ("codeberg.org", "/mikf/gallery-dl/releases/download/"),
        ("huggingface.co", "/ggerganov/whisper.cpp/resolve/"),
        ("huggingface.co", "/onnx-community/BiRefNet_lite-ONNX/resolve/"),
        ("raw.githubusercontent.com", "/tesseract-ocr/tessdata_fast/"),
        ("api.nuget.org", "/v3-flatcontainer/microsoft.ml.onnxruntime.directml/"),
        ("api.nuget.org", "/v3-flatcontainer/tesseractocr/")
    ];

    private const string TessDataCommit = "87416418657359cb625c412a48b6e1d6d41c29bd";
    private const string BiRefNetCommit = "de15b22ba131738a16dff04aab8bdf8dc32e3ac1";

    private readonly AppPaths _paths;
    private readonly IOptionalComponentRepository _repository;
    private readonly IDependencyManager _dependencyManager;
    private readonly HttpClient _http;
    private readonly IDiagnosticsLogger _logger;
    private readonly IReadOnlyList<OptionalComponentDescriptor> _catalog;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public event EventHandler? ComponentsChanged;
    public string ModelsDirectory => _paths.ModelsDirectory;

    public OptionalComponentManager(
        AppPaths paths,
        IOptionalComponentRepository repository,
        IDependencyManager dependencyManager,
        HttpClient httpClient,
        IDiagnosticsLogger logger,
        IReadOnlyList<OptionalComponentDescriptor>? customCatalog = null)
    {
        _paths = paths;
        _repository = repository;
        _dependencyManager = dependencyManager;
        _http = httpClient;
        _logger = logger;
        _catalog = customCatalog ?? BuildOfficialCatalog();
    }

    public static IReadOnlyList<OptionalComponentDescriptor> BuildOfficialCatalog() =>
    [
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.GalleryDl,
            DisplayName = "gallery-dl",
            DescriptionKey = "AiComp_GalleryDlDesc",
            Kind = OptionalComponentKind.Binary,
            Category = OptionalComponentCategory.Download,
            Version = "latest",
            EstimatedSizeBytes = 18_500_000,
            License = "GPL-2.0-only",
            LicenseUrl = "https://codeberg.org/mikf/gallery-dl/src/branch/master/LICENSE",
            RequirementsKey = "AiReq_CpuLight",
            ManagedByDependencyManager = true
        },
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.WhisperCli,
            DisplayName = "Whisper.cpp Runtime",
            DescriptionKey = "AiComp_WhisperCliDesc",
            Kind = OptionalComponentKind.Runtime,
            Category = OptionalComponentCategory.Transcription,
            Version = "b5907",
            EstimatedSizeBytes = 9_168_428,
            License = "MIT",
            LicenseUrl = "https://github.com/ggml-org/whisper.cpp/blob/master/LICENSE",
            RequirementsKey = "AiReq_CpuOrGpu",
            DownloadUrlX64 = "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip",
            ExpectedSha256X64 = "ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b",
            DownloadUrlArm64 = "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-win-cpu-arm64.zip",
            ExpectedSha256Arm64 = "4e522946827dcbc517d3cd7ee8d6cfe760e8143076924ac8513622694aa3ccfd",
            IsArchive = true,
            RelativeEntryPath = Path.Combine("whisper", "whisper-cli.exe"),
            SupportsGpu = true
        },
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.WhisperTiny,
            DisplayName = "Whisper Tiny (Multilingual)",
            DescriptionKey = "AiComp_WhisperTinyDesc",
            Kind = OptionalComponentKind.Model,
            Category = OptionalComponentCategory.Transcription,
            Version = "ggml-v1",
            EstimatedSizeBytes = 77_691_713,
            License = "MIT",
            LicenseUrl = "https://huggingface.co/ggerganov/whisper.cpp",
            RequirementsKey = "AiReq_Ram1Gb",
            DownloadUrlX64 = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-tiny.bin",
            ExpectedSha256X64 = "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21",
            RelativeEntryPath = Path.Combine("whisper", "models", "ggml-tiny.bin"),
            RequiredComponentIds = [OptionalComponentIds.WhisperCli]
        },
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.WhisperBase,
            DisplayName = "Whisper Base (Multilingual)",
            DescriptionKey = "AiComp_WhisperBaseDesc",
            Kind = OptionalComponentKind.Model,
            Category = OptionalComponentCategory.Transcription,
            Version = "ggml-v1",
            EstimatedSizeBytes = 147_951_465,
            License = "MIT",
            LicenseUrl = "https://huggingface.co/ggerganov/whisper.cpp",
            RequirementsKey = "AiReq_Ram1Gb",
            DownloadUrlX64 = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin",
            ExpectedSha256X64 = "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe",
            RelativeEntryPath = Path.Combine("whisper", "models", "ggml-base.bin"),
            RequiredComponentIds = [OptionalComponentIds.WhisperCli]
        },
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.WhisperSmall,
            DisplayName = "Whisper Small (Multilingual)",
            DescriptionKey = "AiComp_WhisperSmallDesc",
            Kind = OptionalComponentKind.Model,
            Category = OptionalComponentCategory.Transcription,
            Version = "ggml-v1",
            EstimatedSizeBytes = 487_601_967,
            License = "MIT",
            LicenseUrl = "https://huggingface.co/ggerganov/whisper.cpp",
            RequirementsKey = "AiReq_Ram2Gb",
            DownloadUrlX64 = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin",
            ExpectedSha256X64 = "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b",
            RelativeEntryPath = Path.Combine("whisper", "models", "ggml-small.bin"),
            RequiredComponentIds = [OptionalComponentIds.WhisperCli]
        },
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.WhisperMedium,
            DisplayName = "Whisper Medium (Multilingual)",
            DescriptionKey = "AiComp_WhisperMediumDesc",
            Kind = OptionalComponentKind.Model,
            Category = OptionalComponentCategory.Transcription,
            Version = "ggml-v1",
            EstimatedSizeBytes = 1_533_763_059,
            License = "MIT",
            LicenseUrl = "https://huggingface.co/ggerganov/whisper.cpp",
            RequirementsKey = "AiReq_Ram4Gb",
            DownloadUrlX64 = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-medium.bin",
            ExpectedSha256X64 = "6c14d5adee5f86394037b4e4e8b59f1673b6cee10e3cf0b11bbdbee79c156208",
            RelativeEntryPath = Path.Combine("whisper", "models", "ggml-medium.bin"),
            RequiredComponentIds = [OptionalComponentIds.WhisperCli]
        },
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.OnnxRuntimeDml,
            DisplayName = "ONNX Runtime (DirectML + CPU)",
            DescriptionKey = "AiComp_OnnxDmlDesc",
            Kind = OptionalComponentKind.Runtime,
            Category = OptionalComponentCategory.Vision,
            Version = "1.24.4",
            EstimatedSizeBytes = 12_458_649,
            License = "MIT",
            LicenseUrl = "https://github.com/microsoft/onnxruntime/blob/main/LICENSE",
            RequirementsKey = "AiReq_DirectMlOrCpu",
            DownloadUrlX64 = "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.directml/1.24.4/microsoft.ml.onnxruntime.directml.1.24.4.nupkg",
            ExpectedSha256X64 = "57e9f11b73437bef7a309496135d4c1f96b1a8e9ddba60013fa27bfc1d788681",
            DownloadUrlArm64 = "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.directml/1.24.4/microsoft.ml.onnxruntime.directml.1.24.4.nupkg",
            ExpectedSha256Arm64 = "57e9f11b73437bef7a309496135d4c1f96b1a8e9ddba60013fa27bfc1d788681",
            IsArchive = true,
            RelativeEntryPath = Path.Combine("onnxruntime-dml", "onnxruntime.dll"),
            SupportsGpu = true
        },
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.BgU2NetP,
            DisplayName = "U²-Netp (Fast Background Removal)",
            DescriptionKey = "AiComp_BgU2NetPDesc",
            Kind = OptionalComponentKind.Model,
            Category = OptionalComponentCategory.Vision,
            Version = "1.0",
            EstimatedSizeBytes = 4_574_861,
            License = "Apache-2.0",
            LicenseUrl = "https://github.com/xuebinqin/U-2-Net/blob/master/LICENSE",
            RequirementsKey = "AiReq_CpuLight",
            DownloadUrlX64 = "https://github.com/danielgatis/rembg/releases/download/v0.0.0/u2netp.onnx",
            ExpectedSha256X64 = "309c8469258dda742793dce0ebea8e6dd393174f89934733ecc8b14c76f4ddd8",
            RelativeEntryPath = Path.Combine("bg-removal", "u2netp.onnx"),
            RequiredComponentIds = [OptionalComponentIds.OnnxRuntimeDml],
            SupportsGpu = true
        },
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.BgBiRefNetLite,
            DisplayName = "BiRefNet Lite FP16 (High-Detail Cutout)",
            DescriptionKey = "AiComp_BgBiRefNetDesc",
            Kind = OptionalComponentKind.Model,
            Category = OptionalComponentCategory.Vision,
            Version = "lite-fp16",
            EstimatedSizeBytes = 114_538_221,
            License = "MIT",
            LicenseUrl = "https://huggingface.co/onnx-community/BiRefNet_lite-ONNX",
            RequirementsKey = "AiReq_Ram2GbGpu",
            DownloadUrlX64 = $"https://huggingface.co/onnx-community/BiRefNet_lite-ONNX/resolve/{BiRefNetCommit}/onnx/model_fp16.onnx",
            ExpectedSha256X64 = "d39b897ceb16ae654c1731f3dba0cf9b368d9cae74b5a57459b455cc8bfec402",
            RelativeEntryPath = Path.Combine("bg-removal", "birefnet-lite-fp16.onnx"),
            RequiredComponentIds = [OptionalComponentIds.OnnxRuntimeDml],
            SupportsGpu = true
        },
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.TesseractCli,
            DisplayName = "Tesseract OCR 5.5",
            DescriptionKey = "AiComp_TesseractCliDesc",
            Kind = OptionalComponentKind.Runtime,
            Category = OptionalComponentCategory.Vision,
            Version = "5.5.5",
            EstimatedSizeBytes = 23_707_576,
            License = "Apache-2.0",
            LicenseUrl = "https://github.com/tesseract-ocr/tesseract/blob/main/LICENSE",
            RequirementsKey = "AiReq_CpuLight",
            DownloadUrlX64 = "https://api.nuget.org/v3-flatcontainer/tesseractocr/5.5.8/tesseractocr.5.5.8.nupkg",
            ExpectedSha256X64 = "a4818a9a865d5adb93d3ca00dc66409cb48045f41169947c2b89a5c666d158e3",
            DownloadUrlArm64 = "https://api.nuget.org/v3-flatcontainer/tesseractocr/5.5.8/tesseractocr.5.5.8.nupkg",
            ExpectedSha256Arm64 = "a4818a9a865d5adb93d3ca00dc66409cb48045f41169947c2b89a5c666d158e3",
            IsArchive = true,
            RelativeEntryPath = Path.Combine("tesseract", "tesseract.exe")
        },
        CreateTessLanguage(OptionalComponentIds.OcrPor, "OCR — Português (por)", "por", 1_982_756, "c4932b937207a9514b7514d518b931a99938c02a28a5a5a553f8599ed58b7deb"),
        CreateTessLanguage(OptionalComponentIds.OcrEng, "OCR — English (eng)", "eng", 4_113_088, "7d4322bd2a7749724879683fc3912cb542f19906c83bcc1a52132556427170b2"),
        CreateTessLanguage(OptionalComponentIds.OcrSpa, "OCR — Español (spa)", "spa", 2_294_433, "6f2e04d02774a18f01bed44b1111f2cd7f3ba7ac9dc4373cd3f898a40ea6b464"),
        CreateTessLanguage(OptionalComponentIds.OcrFra, "OCR — Français (fra)", "fra", 1_130_365, "ced037562e8c80c13122dece28dd477d399af80911a28791a66a63ac1e3445ca"),
        CreateTessLanguage(OptionalComponentIds.OcrDeu, "OCR — Deutsch (deu)", "deu", 1_525_436, "19d219bbb6672c869d20a9636c6816a81eb9a71796cb93ebe0cb1530e2cdb22d"),
        CreateTessLanguage(OptionalComponentIds.OcrIta, "OCR — Italiano (ita)", "ita", 2_701_314, "b8f89e1e785118dac4d51ae042c029a64edb5c3ee42ef73027a6d412748d8827"),
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.RealEsrganVulkan,
            DisplayName = "Real-ESRGAN (ncnn-vulkan 2× / 4×)",
            DescriptionKey = "AiComp_RealEsrganDesc",
            Kind = OptionalComponentKind.Binary,
            Category = OptionalComponentCategory.Vision,
            Version = "0.2.5.0",
            EstimatedSizeBytes = 45_474_481,
            License = "BSD-3-Clause / MIT",
            LicenseUrl = "https://github.com/xinntao/Real-ESRGAN/blob/master/LICENSE",
            RequirementsKey = "AiReq_VulkanGpu",
            DownloadUrlX64 = "https://github.com/xinntao/Real-ESRGAN/releases/download/v0.2.5.0/realesrgan-ncnn-vulkan-20220424-windows.zip",
            ExpectedSha256X64 = "abc02804e17982a3be33675e4d471e91ea374e65b70167abc09e31acb412802d",
            IsArchive = true,
            RelativeEntryPath = Path.Combine("realesrgan", "realesrgan-ncnn-vulkan.exe"),
            SupportsGpu = true,
            RequiresVulkanGpu = true
        },
        new OptionalComponentDescriptor
        {
            Id = OptionalComponentIds.DeepFilterNetCli,
            DisplayName = "DeepFilterNet3 (Audio Denoise)",
            DescriptionKey = "AiComp_DeepFilterDesc",
            Kind = OptionalComponentKind.Binary,
            Category = OptionalComponentCategory.AudioAi,
            Version = "0.5.6",
            EstimatedSizeBytes = 26_912_256,
            License = "MIT / Apache-2.0",
            LicenseUrl = "https://github.com/Rikorose/DeepFilterNet/blob/main/LICENSE-MIT",
            RequirementsKey = "AiReq_Cpu48k",
            DownloadUrlX64 = "https://github.com/Rikorose/DeepFilterNet/releases/download/v0.5.6/deep-filter-0.5.6-x86_64-pc-windows-msvc.exe",
            ExpectedSha256X64 = "75e11fa16445f560cb6b021521ddb89e89270d13b83089705d98776f58fd7915",
            RelativeEntryPath = Path.Combine("deepfilternet", "deep-filter.exe")
        }
    ];

    private static OptionalComponentDescriptor CreateTessLanguage(
        string id,
        string displayName,
        string langCode,
        long sizeBytes,
        string sha256) =>
        new()
        {
            Id = id,
            DisplayName = displayName,
            DescriptionKey = "AiComp_TessLangDesc",
            Kind = OptionalComponentKind.LanguagePack,
            Category = OptionalComponentCategory.Vision,
            Version = "4.1.0-fast",
            EstimatedSizeBytes = sizeBytes,
            License = "Apache-2.0",
            LicenseUrl = "https://github.com/tesseract-ocr/tessdata_fast/blob/main/LICENSE",
            RequirementsKey = "AiReq_CpuLight",
            DownloadUrlX64 = $"https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/{TessDataCommit}/{langCode}.traineddata",
            ExpectedSha256X64 = sha256,
            RelativeEntryPath = Path.Combine("tesseract", "tessdata", $"{langCode}.traineddata"),
            RequiredComponentIds = [OptionalComponentIds.TesseractCli]
        };

    public IReadOnlyList<OptionalComponentDescriptor> GetCatalog() => _catalog;

    public OptionalComponentDescriptor? GetDescriptor(string componentId) =>
        _catalog.FirstOrDefault(c => c.Id.Equals(componentId, StringComparison.OrdinalIgnoreCase));

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        _repository.InitializeAsync(cancellationToken);

    public async Task<IReadOnlyList<OptionalComponentStatus>> GetStatusesAsync(CancellationToken cancellationToken = default)
    {
        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var records = (await _repository.GetAllAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(r => r.ComponentId, StringComparer.OrdinalIgnoreCase);

        var result = new List<OptionalComponentStatus>(_catalog.Count);
        foreach (var desc in _catalog)
        {
            result.Add(BuildStatus(desc, records.GetValueOrDefault(desc.Id)));
        }

        return result;
    }

    public async Task<OptionalComponentStatus?> GetStatusAsync(string componentId, CancellationToken cancellationToken = default)
    {
        var desc = GetDescriptor(componentId);
        if (desc is null)
            return null;

        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var record = await _repository.GetByIdAsync(desc.Id, cancellationToken).ConfigureAwait(false);
        return BuildStatus(desc, record);
    }

    private OptionalComponentStatus BuildStatus(
        OptionalComponentDescriptor desc,
        InstalledComponentRecord? record)
    {
        if (desc.ManagedByDependencyManager && desc.Id.Equals(OptionalComponentIds.GalleryDl, StringComparison.OrdinalIgnoreCase))
        {
            var gdlPath = ResolveVerifiedPath(OptionalComponentIds.GalleryDl);
            var ready = !string.IsNullOrWhiteSpace(gdlPath) && File.Exists(gdlPath);
            var size = ready ? new FileInfo(gdlPath!).Length : 0L;

            return new OptionalComponentStatus
            {
                Descriptor = desc,
                IsInstalled = ready,
                IsIntegrityVerified = ready,
                UpdateAvailable = false,
                InstalledVersion = ready ? (record?.Version ?? "latest") : null,
                InstalledPath = ready ? gdlPath : null,
                InstalledSizeBytes = size,
                InstalledAtUtc = ready ? File.GetLastWriteTimeUtc(gdlPath!) : null
            };
        }

        var entryPath = ResolveEntryFilePath(desc);
        var verified = VerifyInstalledComponentFiles(desc, entryPath);
        var installedBytes = verified ? CalculateComponentDiskBytes(desc, entryPath) : 0L;
        var updateAvailable = verified &&
                              record is not null &&
                              !string.Equals(record.Version, desc.Version, StringComparison.OrdinalIgnoreCase);

        return new OptionalComponentStatus
        {
            Descriptor = desc,
            IsInstalled = verified,
            IsIntegrityVerified = verified,
            UpdateAvailable = updateAvailable,
            InstalledVersion = verified ? (record?.Version ?? desc.Version) : null,
            InstalledPath = verified ? entryPath : null,
            InstalledSizeBytes = installedBytes,
            InstalledAtUtc = verified ? (record?.InstalledAtUtc ?? File.GetLastWriteTimeUtc(entryPath)) : null
        };
    }

    public bool IsComponentReady(string componentId) => ResolveVerifiedPath(componentId) is not null;

    public string? ResolveVerifiedPath(string componentId)
    {
        var desc = GetDescriptor(componentId);
        if (desc is null)
            return null;

        if (desc.ManagedByDependencyManager && desc.Id.Equals(OptionalComponentIds.GalleryDl, StringComparison.OrdinalIgnoreCase))
        {
            var gdl = Path.Combine(_dependencyManager.ResolveToolsDirectory(), "gallery-dl.exe");
            return DependencyManager.HasRecordedIntegrity(gdl) ? gdl : null;
        }

        var entryPath = ResolveEntryFilePath(desc);
        return VerifyInstalledComponentFiles(desc, entryPath) ? entryPath : null;
    }

    public string ResolveEntryFilePath(OptionalComponentDescriptor desc)
    {
        var full = Path.GetFullPath(Path.Combine(_paths.ModelsDirectory, desc.RelativeEntryPath));
        if (!FilenameSanitizer.IsSubPathOf(full, _paths.ModelsDirectory))
            throw new InvalidOperationException($"Component path traversal blocked for {desc.Id}.");
        return full;
    }

    public long CalculateTotalInstalledBytes()
    {
        long total = 0;
        if (Directory.Exists(_paths.ModelsDirectory))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_paths.ModelsDirectory, "*", SearchOption.AllDirectories))
                {
                    if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                        continue;
                    try { total += new FileInfo(file).Length; } catch { }
                }
            }
            catch
            {
                // Best effort
            }
        }

        // Include optional gallery-dl binary if installed
        var gdlPath = ResolveVerifiedPath(OptionalComponentIds.GalleryDl);
        if (!string.IsNullOrWhiteSpace(gdlPath) && File.Exists(gdlPath))
        {
            try { total += new FileInfo(gdlPath).Length; } catch { }
        }

        return total;
    }

    public async Task<OptionalComponentInstallResult> InstallAsync(
        string componentId,
        IProgress<(double Percent, string Message)>? progress = null,
        bool forceReinstall = false,
        CancellationToken cancellationToken = default)
    {
        var desc = GetDescriptor(componentId);
        if (desc is null)
        {
            return new OptionalComponentInstallResult(false, componentId, ErrorResourceKey: "AiComp_UnknownComponent");
        }

        // Handle gallery-dl delegation cleanly through DependencyManager
        if (desc.ManagedByDependencyManager && desc.Id.Equals(OptionalComponentIds.GalleryDl, StringComparison.OrdinalIgnoreCase))
        {
            var ok = await _dependencyManager.EnsureGalleryDlAsync(progress, forceReinstall, cancellationToken).ConfigureAwait(false);
            if (!ok)
                return new OptionalComponentInstallResult(false, desc.Id, ErrorResourceKey: "AiComp_InstallFailed");

            var gdlPath = ResolveVerifiedPath(desc.Id);
            var size = !string.IsNullOrWhiteSpace(gdlPath) && File.Exists(gdlPath) ? new FileInfo(gdlPath).Length : 0L;
            ComponentsChanged?.Invoke(this, EventArgs.Empty);
            return new OptionalComponentInstallResult(true, desc.Id, gdlPath, size);
        }

        // Install required runtime prerequisites first (e.g. whisper-cli before whisper-base)
        if (desc.RequiredComponentIds.Count > 0)
        {
            foreach (var reqId in desc.RequiredComponentIds)
            {
                if (!IsComponentReady(reqId))
                {
                    var reqDesc = GetDescriptor(reqId);
                    var subProg = new Progress<(double Percent, string Message)>(p =>
                        progress?.Report((p.Percent * 0.35, $"{reqDesc?.DisplayName ?? reqId}: {p.Message}")));
                    var reqRes = await InstallAsync(reqId, subProg, forceReinstall: false, cancellationToken).ConfigureAwait(false);
                    if (!reqRes.Success)
                        return reqRes;
                }
            }
        }

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var entryPath = ResolveEntryFilePath(desc);

            if (!forceReinstall && VerifyInstalledComponentFiles(desc, entryPath))
            {
                var existingBytes = CalculateComponentDiskBytes(desc, entryPath);
                progress?.Report((100, desc.DisplayName));
                return new OptionalComponentInstallResult(true, desc.Id, entryPath, existingBytes);
            }

            var (downloadUrl, expectedSha256) = ResolveArchAsset(desc);
            ValidateComponentUrl(downloadUrl);

            if (!Sha256HexRegex.IsMatch(expectedSha256))
                throw new InvalidOperationException($"Missing or invalid pinned SHA-256 for component '{desc.Id}'.");

            var entryDir = Path.GetDirectoryName(entryPath)!;
            Directory.CreateDirectory(entryDir);

            var tempDownload = Path.Combine(entryDir, $".{desc.Id}.{Guid.NewGuid():N}.download.tmp");
            try
            {
                var basePct = desc.RequiredComponentIds.Count > 0 ? 35.0 : 5.0;
                var dlSpan = 85.0 - basePct;
                progress?.Report((basePct, desc.DisplayName));

                await DownloadFileWithProgressAsync(
                    downloadUrl,
                    tempDownload,
                    pct => progress?.Report((basePct + pct * (dlSpan / 100.0), $"{desc.DisplayName} ({pct:F0}%)")),
                    cancellationToken).ConfigureAwait(false);

                progress?.Report((88, "SHA-256"));
                var verifiedHash = VerifyFileSha256ConstantTime(tempDownload, expectedSha256, desc.Id);

                progress?.Report((93, desc.DisplayName));
                if (desc.IsArchive)
                {
                    ExtractVerifiedArchive(desc, tempDownload, entryDir);
                }
                else
                {
                    DependencyManager.InstallVerifiedBinary(tempDownload, entryPath, verifiedHash);
                }

                if (!VerifyInstalledComponentFiles(desc, entryPath))
                {
                    throw new InvalidOperationException($"Post-install integrity verification failed for '{desc.Id}'.");
                }

                var totalBytes = CalculateComponentDiskBytes(desc, entryPath);
                await _repository.UpsertAsync(new InstalledComponentRecord
                {
                    ComponentId = desc.Id,
                    Version = desc.Version,
                    InstalledPath = entryPath,
                    SizeBytes = totalBytes,
                    Sha256 = verifiedHash,
                    License = desc.License,
                    InstalledAtUtc = DateTime.UtcNow
                }, cancellationToken).ConfigureAwait(false);

                _logger.Info("AI.Components", $"Installed verified optional component '{desc.Id}' v{desc.Version} ({totalBytes} bytes).");
                progress?.Report((100, desc.DisplayName));
                ComponentsChanged?.Invoke(this, EventArgs.Empty);

                return new OptionalComponentInstallResult(true, desc.Id, entryPath, totalBytes);
            }
            finally
            {
                TryDeleteFile(tempDownload);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.Info("AI.Components", $"Installation cancelled for component '{desc.Id}'.");
            throw;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("SHA-256", StringComparison.OrdinalIgnoreCase))
        {
            _logger.Error("AI.Components", $"SHA-256 integrity failure for '{desc.Id}'", ex);
            return new OptionalComponentInstallResult(false, desc.Id, ErrorResourceKey: "AiComp_ErrorSha256", TechnicalDetails: ex.Message);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("origin", StringComparison.OrdinalIgnoreCase))
        {
            _logger.Error("AI.Components", $"Untrusted origin refused for '{desc.Id}'", ex);
            return new OptionalComponentInstallResult(false, desc.Id, ErrorResourceKey: "AiComp_ErrorUntrustedOrigin", TechnicalDetails: ex.Message);
        }
        catch (Exception ex)
        {
            _logger.Error("AI.Components", $"Failed installing optional component '{desc.Id}'", ex);
            return new OptionalComponentInstallResult(false, desc.Id, ErrorResourceKey: "AiComp_InstallFailed", TechnicalDetails: ex.Message);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<bool> RemoveAsync(string componentId, CancellationToken cancellationToken = default)
    {
        var desc = GetDescriptor(componentId);
        if (desc is null)
            return false;

        if (desc.ManagedByDependencyManager && desc.Id.Equals(OptionalComponentIds.GalleryDl, StringComparison.OrdinalIgnoreCase))
        {
            var removed = await _dependencyManager.RemoveGalleryDlAsync(cancellationToken).ConfigureAwait(false);
            if (removed)
                ComponentsChanged?.Invoke(this, EventArgs.Empty);
            return removed;
        }

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var entryPath = ResolveEntryFilePath(desc);
            var entryDir = Path.GetDirectoryName(entryPath)!;

            if (desc.IsArchive)
            {
                if (desc.Id.Equals(OptionalComponentIds.WhisperCli, StringComparison.OrdinalIgnoreCase))
                {
                    // Remove runtime binaries & DLLs in whisper/, preserving models/ if other whisper models exist
                    DeleteMatchingFilesInDirectory(entryDir, f =>
                        !f.StartsWith(Path.Combine(entryDir, "models"), StringComparison.OrdinalIgnoreCase));
                }
                else if (desc.Id.Equals(OptionalComponentIds.TesseractCli, StringComparison.OrdinalIgnoreCase))
                {
                    // Remove tesseract runtime binaries while preserving downloaded tessdata/ packs
                    DeleteMatchingFilesInDirectory(entryDir, f =>
                        !f.StartsWith(Path.Combine(entryDir, "tessdata"), StringComparison.OrdinalIgnoreCase));
                }
                else if (Directory.Exists(entryDir) && FilenameSanitizer.IsSubPathOf(entryDir, _paths.ModelsDirectory))
                {
                    Directory.Delete(entryDir, recursive: true);
                }
            }
            else
            {
                TryDeleteFile(entryPath);
                TryDeleteFile(entryPath + ".sha256");
                CleanupTemporaryFilesInDirectory(entryDir, desc.Id);
            }

            TryPruneEmptyParentDirectory(entryDir, _paths.ModelsDirectory);
            await _repository.DeleteAsync(desc.Id, cancellationToken).ConfigureAwait(false);
            _logger.Info("AI.Components", $"Removed optional component '{desc.Id}'.");
            ComponentsChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("AI.Components", $"Failed removing optional component '{desc.Id}'", ex);
            return false;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public static void ValidateComponentUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException("Untrusted component download origin.");
        }

        if (uri.AbsolutePath.Contains("..", StringComparison.Ordinal) ||
            uri.OriginalString.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            throw new InvalidOperationException("Untrusted component download origin.");
        }

        var allowed = AllowedOrigins.Any(o =>
            uri.Host.Equals(o.Host, StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.StartsWith(o.PathPrefix, StringComparison.OrdinalIgnoreCase));

        if (!allowed)
            throw new InvalidOperationException($"Untrusted component download origin: {uri.Host}");
    }

    public static string VerifyFileSha256ConstantTime(string filePath, string expectedSha256Hex, string componentLabel)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256Hex) || !Sha256HexRegex.IsMatch(expectedSha256Hex.Trim()))
            throw new InvalidOperationException($"Invalid expected SHA-256 hash for {componentLabel}.");

        var expectedNormalized = expectedSha256Hex.Trim().ToLowerInvariant();
        var actualHex = DependencyManager.ComputeSha256Hex(filePath).ToLowerInvariant();

        var isMatch = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actualHex),
            Encoding.ASCII.GetBytes(expectedNormalized));

        if (!isMatch)
        {
            throw new InvalidOperationException(
                $"SHA-256 verification failed for {componentLabel}. Expected {expectedNormalized}, got {actualHex}.");
        }

        return actualHex;
    }

    public static bool IsPermissiveOpenLicense(string? license)
    {
        if (string.IsNullOrWhiteSpace(license))
            return false;

        var upper = license.ToUpperInvariant();
        if (upper.Contains("NC", StringComparison.Ordinal) ||
            upper.Contains("NON-COMMERCIAL", StringComparison.Ordinal) ||
            upper.Contains("PROPRIETARY", StringComparison.Ordinal))
        {
            return false;
        }

        return upper.Contains("MIT", StringComparison.Ordinal) ||
               upper.Contains("APACHE-2.0", StringComparison.Ordinal) ||
               upper.Contains("BSD", StringComparison.Ordinal) ||
               upper.Contains("GPL-2.0", StringComparison.Ordinal);
    }

    private static (string Url, string ExpectedSha256) ResolveArchAsset(OptionalComponentDescriptor desc)
    {
        if (RuntimeInformation.OSArchitecture == Architecture.Arm64 &&
            !string.IsNullOrWhiteSpace(desc.DownloadUrlArm64) &&
            !string.IsNullOrWhiteSpace(desc.ExpectedSha256Arm64))
        {
            return (desc.DownloadUrlArm64, desc.ExpectedSha256Arm64);
        }

        return (desc.DownloadUrlX64, desc.ExpectedSha256X64);
    }

    private void ExtractVerifiedArchive(OptionalComponentDescriptor desc, string archivePath, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        using var archive = ZipFile.OpenRead(archivePath);
        var ridFolder = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";

        if (desc.Id.Equals(OptionalComponentIds.WhisperCli, StringComparison.OrdinalIgnoreCase))
        {
            var extractedExe = false;
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue;

                var isNeeded = entry.Name.Equals("whisper-cli.exe", StringComparison.OrdinalIgnoreCase) ||
                               entry.Name.Equals("whisper.dll", StringComparison.OrdinalIgnoreCase) ||
                               entry.Name.StartsWith("ggml", StringComparison.OrdinalIgnoreCase) && entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                               entry.Name.StartsWith("libomp", StringComparison.OrdinalIgnoreCase) && entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                if (!isNeeded)
                    continue;

                ExtractSingleEntryVerified(entry, Path.Combine(targetDir, entry.Name), targetDir);
                if (entry.Name.Equals("whisper-cli.exe", StringComparison.OrdinalIgnoreCase))
                    extractedExe = true;
            }

            if (!extractedExe)
                throw new InvalidOperationException("whisper-cli.exe not found inside verified Whisper archive.");
        }
        else if (desc.Id.Equals(OptionalComponentIds.OnnxRuntimeDml, StringComparison.OrdinalIgnoreCase))
        {
            var prefix = $"runtimes/{ridFolder}/native/";
            var extractedDll = false;
            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    !entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ExtractSingleEntryVerified(entry, Path.Combine(targetDir, entry.Name), targetDir);
                if (entry.Name.Equals("onnxruntime.dll", StringComparison.OrdinalIgnoreCase))
                    extractedDll = true;
            }

            if (!extractedDll)
                throw new InvalidOperationException($"onnxruntime.dll ({ridFolder}) not found inside verified DirectML archive.");
        }
        else if (desc.Id.Equals(OptionalComponentIds.TesseractCli, StringComparison.OrdinalIgnoreCase))
        {
            var prefix = $"runtimes/{ridFolder}/native/";
            var extractedExe = false;
            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                if (!entry.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    !entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ExtractSingleEntryVerified(entry, Path.Combine(targetDir, entry.Name), targetDir);
                if (entry.Name.Equals("tesseract.exe", StringComparison.OrdinalIgnoreCase))
                    extractedExe = true;
            }

            if (!extractedExe)
                throw new InvalidOperationException($"tesseract.exe ({ridFolder}) not found inside verified Tesseract archive.");
        }
        else if (desc.Id.Equals(OptionalComponentIds.RealEsrganVulkan, StringComparison.OrdinalIgnoreCase))
        {
            var extractedExe = false;
            var modelsDir = Path.Combine(targetDir, "models");
            Directory.CreateDirectory(modelsDir);

            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue;

                var normFull = entry.FullName.Replace('\\', '/');
                if (entry.Name.Equals("realesrgan-ncnn-vulkan.exe", StringComparison.OrdinalIgnoreCase) ||
                    entry.Name.Equals("vcomp140.dll", StringComparison.OrdinalIgnoreCase))
                {
                    ExtractSingleEntryVerified(entry, Path.Combine(targetDir, entry.Name), targetDir);
                    if (entry.Name.Equals("realesrgan-ncnn-vulkan.exe", StringComparison.OrdinalIgnoreCase))
                        extractedExe = true;
                }
                else if (normFull.StartsWith("models/", StringComparison.OrdinalIgnoreCase) &&
                         (entry.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) ||
                          entry.Name.EndsWith(".param", StringComparison.OrdinalIgnoreCase)))
                {
                    ExtractSingleEntryVerified(entry, Path.Combine(modelsDir, entry.Name), targetDir);
                }
            }

            if (!extractedExe)
                throw new InvalidOperationException("realesrgan-ncnn-vulkan.exe not found inside verified Real-ESRGAN archive.");
        }
        else
        {
            // Generic single-archive extraction (safe against zip-slip)
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue;

                var rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                var dest = Path.GetFullPath(Path.Combine(targetDir, rel));
                ExtractSingleEntryVerified(entry, dest, targetDir);
            }
        }
    }

    private static void ExtractSingleEntryVerified(ZipArchiveEntry entry, string destPath, string rootAllowedDir)
    {
        var fullDest = Path.GetFullPath(destPath);
        if (!FilenameSanitizer.IsSubPathOf(fullDest, rootAllowedDir))
            throw new InvalidOperationException($"Blocked zip-slip entry: {entry.FullName}");

        if (entry.Length < 0 || entry.Length > MaxExtractedEntryBytes)
            throw new InvalidOperationException($"Oversized archive entry refused: {entry.FullName}");

        var parent = Path.GetDirectoryName(fullDest)!;
        Directory.CreateDirectory(parent);
        var tempFile = Path.Combine(parent, $".{Path.GetFileName(fullDest)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var src = entry.Open())
            using (var dst = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
            {
                var buffer = new byte[81920];
                long written = 0;
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    written += read;
                    if (written > MaxExtractedEntryBytes)
                        throw new InvalidOperationException($"Archive entry exceeded safety limit: {entry.FullName}");
                    dst.Write(buffer, 0, read);
                }
            }

            var hash = DependencyManager.ComputeSha256Hex(tempFile);
            DependencyManager.InstallVerifiedBinary(tempFile, fullDest, hash);
        }
        finally
        {
            TryDeleteFile(tempFile);
        }
    }

    private static bool VerifyInstalledComponentFiles(OptionalComponentDescriptor desc, string entryPath)
    {
        if (!DependencyManager.HasRecordedIntegrity(entryPath))
            return false;

        var entryDir = Path.GetDirectoryName(entryPath)!;
        if (desc.Id.Equals(OptionalComponentIds.WhisperCli, StringComparison.OrdinalIgnoreCase))
        {
            return DependencyManager.HasRecordedIntegrity(Path.Combine(entryDir, "whisper.dll")) &&
                   DependencyManager.HasRecordedIntegrity(Path.Combine(entryDir, "ggml.dll"));
        }

        if (desc.Id.Equals(OptionalComponentIds.TesseractCli, StringComparison.OrdinalIgnoreCase))
        {
            return DependencyManager.HasRecordedIntegrity(Path.Combine(entryDir, "tesseract55.dll")) &&
                   DependencyManager.HasRecordedIntegrity(Path.Combine(entryDir, "leptonica-1.87.0.dll"));
        }

        if (desc.Id.Equals(OptionalComponentIds.RealEsrganVulkan, StringComparison.OrdinalIgnoreCase))
        {
            var modelsDir = Path.Combine(entryDir, "models");
            return DependencyManager.HasRecordedIntegrity(Path.Combine(modelsDir, "realesrgan-x4plus.bin")) &&
                   DependencyManager.HasRecordedIntegrity(Path.Combine(modelsDir, "realesrgan-x4plus.param"));
        }

        return true;
    }

    private static long CalculateComponentDiskBytes(OptionalComponentDescriptor desc, string entryPath)
    {
        if (!desc.IsArchive)
        {
            return File.Exists(entryPath) ? new FileInfo(entryPath).Length : 0L;
        }

        var dir = Path.GetDirectoryName(entryPath)!;
        if (!Directory.Exists(dir))
            return 0L;

        long total = 0;
        try
        {
            if (desc.Id.Equals(OptionalComponentIds.WhisperCli, StringComparison.OrdinalIgnoreCase))
            {
                var modelsSub = Path.Combine(dir, "models");
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    if (!f.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                        !f.StartsWith(modelsSub, StringComparison.OrdinalIgnoreCase))
                    {
                        total += new FileInfo(f).Length;
                    }
                }
                return total;
            }

            if (desc.Id.Equals(OptionalComponentIds.TesseractCli, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    if (!f.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        total += new FileInfo(f).Length;
                    }
                }
                return total;
            }

            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (!f.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) &&
                    !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    total += new FileInfo(f).Length;
                }
            }
        }
        catch
        {
            // Ignore transient IO race
        }

        return total;
    }

    private async Task DownloadFileWithProgressAsync(
        string url,
        string destinationPath,
        Action<double> onPercent,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("down2u/2.4 (+https://github.com/heart2gabs/down2u)");

        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headerCts.CancelAfter(HeaderTimeout);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var totalBytes = resp.Content.Headers.ContentLength ?? -1;
        if (totalBytes > MaxSingleDownloadBytes)
            throw new InvalidOperationException($"Component archive exceeds maximum allowed size ({MaxSingleDownloadBytes} bytes).");

        await using var input = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long readTotal = 0;
        var lastReportedPct = -1.0;

        while (true)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readCts.CancelAfter(ChunkInactivityTimeout);
            int read;
            try
            {
                read = await input.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Component download timed out due to network inactivity.");
            }

            if (read <= 0)
                break;

            readTotal += read;
            if (readTotal > MaxSingleDownloadBytes)
                throw new InvalidOperationException("Component download exceeded maximum allowed size.");

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

            if (totalBytes > 0)
            {
                var pct = Math.Min(100.0, readTotal * 100.0 / totalBytes);
                if (pct - lastReportedPct >= 0.5 || pct >= 100.0)
                {
                    lastReportedPct = pct;
                    onPercent(pct);
                }
            }
        }
    }

    private static void DeleteMatchingFilesInDirectory(string dir, Func<string, bool> predicate)
    {
        if (!Directory.Exists(dir))
            return;

        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            if (predicate(file))
                TryDeleteFile(file);
        }
    }

    private static void CleanupTemporaryFilesInDirectory(string dir, string componentId)
    {
        if (!Directory.Exists(dir))
            return;

        foreach (var file in Directory.EnumerateFiles(dir, $".{componentId}.*.tmp", SearchOption.TopDirectoryOnly))
        {
            TryDeleteFile(file);
        }
    }

    private static void TryPruneEmptyParentDirectory(string dir, string stopRoot)
    {
        try
        {
            var current = Path.GetFullPath(dir);
            var root = Path.GetFullPath(stopRoot);
            while (!string.Equals(current, root, StringComparison.OrdinalIgnoreCase) &&
                   FilenameSanitizer.IsSubPathOf(current, root) &&
                   Directory.Exists(current) &&
                   !Directory.EnumerateFileSystemEntries(current).Any())
            {
                Directory.Delete(current, recursive: false);
                current = Path.GetDirectoryName(current)!;
            }
        }
        catch
        {
            // Non-fatal
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
