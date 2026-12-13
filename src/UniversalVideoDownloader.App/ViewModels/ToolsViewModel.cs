using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Media;

namespace UniversalVideoDownloader.App.ViewModels;

public sealed class ToolCatalogItemViewModel
{
    public string Id { get; init; } = string.Empty;
    public string CategoryKey { get; init; } = "video"; // video, audio, image, organization
    public string Glyph { get; init; } = "\uE90F";
    public string TitleKey { get; init; } = string.Empty;
    public string DescriptionKey { get; init; } = string.Empty;
    public string SearchKeywords { get; init; } = string.Empty;
    public bool IsAiTool { get; init; }
    public bool RoutesToConverter { get; init; }
    public MediaCategory ConverterCategory { get; init; } = MediaCategory.Video;
    public LocalConversionPreset? ConverterPreset { get; init; }
    public ImageConversionOperation? ConverterImageOp { get; init; }

    public string Title => LocalizationService.Instance[TitleKey];
    public string Description => LocalizationService.Instance[DescriptionKey];
    public string CategoryBadge => CategoryKey switch
    {
        "video" => LocalizationService.Instance["Category_Video"],
        "audio" => LocalizationService.Instance["Category_Audio"],
        "image" => LocalizationService.Instance["Category_Image"],
        "capture" => LocalizationService.Instance["Tools_CategoryCapture"],
        _ => LocalizationService.Instance["Tools_CategoryOrg"]
    };
}

public sealed class SequenceImageItemViewModel
{
    public string FilePath { get; }
    public string FileName { get; }
    public SequenceImageItemViewModel(string filePath)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
    }
}

public sealed partial class ToolsViewModel : ObservableObject
{
    private readonly ILocalMediaConverterService _converterService;
    private readonly ILocalImageProcessingService _imageService;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private readonly List<ToolCatalogItemViewModel> _allCatalogItems = [];
    private CancellationTokenSource? _toolCts;

    public event EventHandler<(MediaCategory Category, LocalConversionPreset? Preset, ImageConversionOperation? ImageOp)>? RouteToConverterRequested;
    public event EventHandler<string>? CaptureActionRequested;
    public event EventHandler<(IReadOnlyList<string> Paths, int StartIndex)>? OpenMediaViewerRequested;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public MetadataEditorViewModel MetadataEditor { get; }
    public BatchRenameViewModel BatchRename { get; }
    public DuplicateFinderViewModel DuplicateFinder { get; }
    public AiTranscriptionViewModel AiTranscription { get; }
    public AiBackgroundRemovalViewModel AiBgRemoval { get; }
    public AiOcrViewModel AiOcr { get; }
    public AiUpscaleViewModel AiUpscale { get; }
    public AiAudioEnhanceViewModel AiAudioEnhance { get; }
    public BeautifulScreenshotViewModel BeautifulScreenshot { get; }

    public ObservableCollection<ToolCatalogItemViewModel> FilteredCatalog { get; } = [];

    // Catalog navigation & filter state
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedCategoryFilter = "all";
    [ObservableProperty] private string? _activeToolId;

    // Tool 2.2: Batch Frame Extraction state
    public IReadOnlyList<FrameExtractionMode> FrameExtractionModes { get; } = Enum.GetValues<FrameExtractionMode>();
    public IReadOnlyList<FrameOutputImageFormat> FrameOutputFormats { get; } = Enum.GetValues<FrameOutputImageFormat>();
    [ObservableProperty] private string _frameVideoPath = string.Empty;
    [ObservableProperty] private string _frameVideoName = string.Empty;
    [ObservableProperty] private FrameExtractionMode _selectedFrameMode = FrameExtractionMode.EveryNSeconds;
    [ObservableProperty] private string _frameIntervalSecondsText = "2";
    [ObservableProperty] private string _frameRateFpsText = "1";
    [ObservableProperty] private string _frameStartText = string.Empty;
    [ObservableProperty] private string _frameEndText = string.Empty;
    [ObservableProperty] private FrameOutputImageFormat _selectedFrameFormat = FrameOutputImageFormat.Png;
    [ObservableProperty] private string _frameMaxLimitText = "200";
    [ObservableProperty] private string _frameOutputDirectory = string.Empty;
    [ObservableProperty] private bool _isExtractingFrames;
    [ObservableProperty] private double _frameExtractProgress;
    [ObservableProperty] private string _frameResultSummary = string.Empty;
    [ObservableProperty] private string? _lastFramesOutputDir;
    [ObservableProperty] private IReadOnlyList<string> _lastExtractedFrames = [];

    // Tool 2.3: Image Sequence to Animated GIF/WebP state
    public ObservableCollection<SequenceImageItemViewModel> SequenceImages { get; } = [];
    public IReadOnlyList<ImageFormat> AnimationOutputFormats { get; } = [ImageFormat.Gif, ImageFormat.WebP];
    [ObservableProperty] private ImageFormat _selectedAnimFormat = ImageFormat.Gif;
    [ObservableProperty] private string _animFpsText = "8";
    [ObservableProperty] private string _animMaxWidthText = "640";
    [ObservableProperty] private string _animLoopCountText = "0";
    [ObservableProperty] private string _animOutputName = "animation";
    [ObservableProperty] private bool _animOptimizePalette = true;
    [ObservableProperty] private bool _isCreatingAnimation;
    [ObservableProperty] private double _animProgress;
    [ObservableProperty] private string? _lastAnimationOutputPath;
    [ObservableProperty] private string _animResultSummary = string.Empty;

    public bool IsCatalogVisible => string.IsNullOrEmpty(ActiveToolId);
    public bool IsFrameExtractorActive => ActiveToolId == "frames";
    public bool IsGifMakerActive => ActiveToolId == "gif_maker";
    public bool IsMetadataEditorActive => ActiveToolId == "metadata";
    public bool IsBatchRenameActive => ActiveToolId == "batch_rename";
    public bool IsDuplicateFinderActive => ActiveToolId == "duplicates";
    public bool IsAiTranscriptionActive => ActiveToolId == "ai_subtitles";
    public bool IsAiBgRemovalActive => ActiveToolId == "ai_bg_removal";
    public bool IsAiOcrActive => ActiveToolId == "ai_ocr";
    public bool IsAiUpscaleActive => ActiveToolId == "ai_upscale";
    public bool IsAiAudioEnhanceActive => ActiveToolId == "ai_audio_denoise";
    public bool IsBeautifulScreenshotActive => ActiveToolId == "beautiful_screenshot";

    public bool IsFilterAll => SelectedCategoryFilter == "all";
    public bool IsFilterVideo => SelectedCategoryFilter == "video";
    public bool IsFilterAudio => SelectedCategoryFilter == "audio";
    public bool IsFilterImage => SelectedCategoryFilter == "image";
    public bool IsFilterOrg => SelectedCategoryFilter == "organization";
    public bool IsFilterAi => SelectedCategoryFilter == "ai";
    public bool IsFilterCapture => SelectedCategoryFilter == "capture";
    public bool IsCatalogEmpty => FilteredCatalog.Count == 0;

    public bool HasFrameVideo => !string.IsNullOrWhiteSpace(FrameVideoPath) && File.Exists(FrameVideoPath);
    public bool ShowFrameIntervalField => SelectedFrameMode is FrameExtractionMode.EveryNSeconds or FrameExtractionMode.TimeRange;
    public bool ShowFrameFpsField => SelectedFrameMode == FrameExtractionMode.FramesPerSecond;
    public bool ShowFrameRangeFields => SelectedFrameMode == FrameExtractionMode.TimeRange;
    public bool HasExtractedFrames => !string.IsNullOrWhiteSpace(LastFramesOutputDir) && Directory.Exists(LastFramesOutputDir);
    public bool HasSequenceImages => SequenceImages.Count > 0;
    public bool CanCreateAnimation => !IsCreatingAnimation && SequenceImages.Count >= 2;
    public bool HasCreatedAnimation => !string.IsNullOrWhiteSpace(LastAnimationOutputPath) && File.Exists(LastAnimationOutputPath);

    public string ActiveToolTitle => _allCatalogItems.FirstOrDefault(t => t.Id == ActiveToolId)?.Title ?? LocalizationService.Instance["Nav_Tools"];
    public string ActiveToolSubtitle => _allCatalogItems.FirstOrDefault(t => t.Id == ActiveToolId)?.Description ?? string.Empty;

    public ToolsViewModel(
        ILocalMediaConverterService converterService,
        ILocalImageProcessingService imageService,
        MetadataEditorViewModel metadataEditor,
        BatchRenameViewModel batchRename,
        DuplicateFinderViewModel duplicateFinder,
        AiTranscriptionViewModel aiTranscription,
        AiBackgroundRemovalViewModel aiBgRemoval,
        AiOcrViewModel aiOcr,
        AiUpscaleViewModel aiUpscale,
        AiAudioEnhanceViewModel aiAudioEnhance,
        BeautifulScreenshotViewModel beautifulScreenshot,
        ISettingsService settingsService,
        ShellService shell)
    {
        _converterService = converterService;
        _imageService = imageService;
        MetadataEditor = metadataEditor;
        BatchRename = batchRename;
        DuplicateFinder = duplicateFinder;
        AiTranscription = aiTranscription;
        AiBgRemoval = aiBgRemoval;
        AiOcr = aiOcr;
        AiUpscale = aiUpscale;
        AiAudioEnhance = aiAudioEnhance;
        BeautifulScreenshot = beautifulScreenshot;
        _settingsService = settingsService;
        _shell = shell;

        MetadataEditor.TransientNoticeRequested += (_, n) => TransientNoticeRequested?.Invoke(this, n);
        BatchRename.TransientNoticeRequested += (_, n) => TransientNoticeRequested?.Invoke(this, n);
        DuplicateFinder.TransientNoticeRequested += (_, n) => TransientNoticeRequested?.Invoke(this, n);
        DuplicateFinder.OpenMediaViewerRequested += (_, args) => OpenMediaViewerRequested?.Invoke(this, args);
        AiTranscription.TransientNoticeRequested += (_, n) => TransientNoticeRequested?.Invoke(this, n);
        AiBgRemoval.TransientNoticeRequested += (_, n) => TransientNoticeRequested?.Invoke(this, n);
        AiBgRemoval.OpenMediaViewerRequested += (_, args) => OpenMediaViewerRequested?.Invoke(this, args);
        AiOcr.TransientNoticeRequested += (_, n) => TransientNoticeRequested?.Invoke(this, n);
        AiUpscale.TransientNoticeRequested += (_, n) => TransientNoticeRequested?.Invoke(this, n);
        AiUpscale.OpenMediaViewerRequested += (_, args) => OpenMediaViewerRequested?.Invoke(this, args);
        AiAudioEnhance.TransientNoticeRequested += (_, n) => TransientNoticeRequested?.Invoke(this, n);
        BeautifulScreenshot.TransientNoticeRequested += (_, n) => TransientNoticeRequested?.Invoke(this, n);

        SequenceImages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasSequenceImages));
            OnPropertyChanged(nameof(CanCreateAnimation));
        };

        BuildCatalog();
        RebuildFilteredCatalog();
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RebuildFilteredCatalog();
            OnPropertyChanged(nameof(ActiveToolTitle));
            OnPropertyChanged(nameof(ActiveToolSubtitle));
        };
    }

    private void BuildCatalog()
    {
        _allCatalogItems.Clear();
        _allCatalogItems.AddRange([
            // v2.5 Native Screen Capture & Recording Tools
            new ToolCatalogItemViewModel
            {
                Id = "cap_region",
                CategoryKey = "capture",
                Glyph = "\uE7EF",
                TitleKey = "Tools_CapRegionTitle",
                DescriptionKey = "Tools_CapRegionDesc",
                SearchKeywords = "captura print screen screenshot regiao tela editar anotar blur"
            },
            new ToolCatalogItemViewModel
            {
                Id = "cap_record",
                CategoryKey = "capture",
                Glyph = "\uE7C8",
                TitleKey = "Tools_CapRecordTitle",
                DescriptionKey = "Tools_CapRecordDesc",
                SearchKeywords = "gravar tela video gif screen recorder wasapi microfone audio 60fps"
            },
            new ToolCatalogItemViewModel
            {
                Id = "beautiful_screenshot",
                CategoryKey = "capture",
                Glyph = "\uE790",
                TitleKey = "Tools_CapBeautifulTitle",
                DescriptionKey = "Tools_CapBeautifulDesc",
                SearchKeywords = "beautiful screenshot degrade fundo sombra cantos arredondados github readme social"
            },
            new ToolCatalogItemViewModel
            {
                Id = "cap_color",
                CategoryKey = "capture",
                Glyph = "\uEF3C",
                TitleKey = "Tools_CapColorTitle",
                DescriptionKey = "Tools_CapColorDesc",
                SearchKeywords = "cor color picker conta-gotas hex rgb hsl lupa pixel"
            },
            new ToolCatalogItemViewModel
            {
                Id = "cap_ocr",
                CategoryKey = "capture",
                Glyph = "\uE8D2",
                TitleKey = "Tools_CapOcrTitle",
                DescriptionKey = "Tools_CapOcrDesc",
                SearchKeywords = "ocr captura texto tela tesseract instantaneo copiar"
            },
            new ToolCatalogItemViewModel
            {
                Id = "cap_scroll",
                CategoryKey = "capture",
                Glyph = "\uE74A",
                TitleKey = "Tools_CapScrollTitle",
                DescriptionKey = "Tools_CapScrollDesc",
                SearchKeywords = "captura longa rolagem scrolling pagina inteira stitch"
            },
            new ToolCatalogItemViewModel
            {
                Id = "cap_delay",
                CategoryKey = "capture",
                Glyph = "\uE916",
                TitleKey = "Tools_CapDelayTitle",
                DescriptionKey = "Tools_CapDelayDesc",
                SearchKeywords = "captura atraso timer contagem regressiva 3s 5s 10s menu"
            },
            new ToolCatalogItemViewModel
            {
                Id = "ai_subtitles",
                CategoryKey = "video",
                Glyph = "\uED1E",
                TitleKey = "Tools_AiSubtitlesTitle",
                DescriptionKey = "Tools_AiSubtitlesDesc",
                SearchKeywords = "ia ai legendas subtitles whisper transcrever transcricao srt vtt txt audio video",
                IsAiTool = true
            },
            new ToolCatalogItemViewModel
            {
                Id = "ai_bg_removal",
                CategoryKey = "image",
                Glyph = "\uEF1F",
                TitleKey = "Tools_AiBgTitle",
                DescriptionKey = "Tools_AiBgDesc",
                SearchKeywords = "ia ai remover fundo background cutout png transparente onnx u2net birefnet",
                IsAiTool = true
            },
            new ToolCatalogItemViewModel
            {
                Id = "ai_ocr",
                CategoryKey = "image",
                Glyph = "\uE8D2",
                TitleKey = "Tools_AiOcrTitle",
                DescriptionKey = "Tools_AiOcrDesc",
                SearchKeywords = "ia ai ocr texto imagem tesseract extrair copiar documento print",
                IsAiTool = true
            },
            new ToolCatalogItemViewModel
            {
                Id = "ai_upscale",
                CategoryKey = "image",
                Glyph = "\uE740",
                TitleKey = "Tools_AiUpscaleTitle",
                DescriptionKey = "Tools_AiUpscaleDesc",
                SearchKeywords = "ia ai upscale ampliar melhorar qualidade resolucao 2x 4x realesrgan anime foto",
                IsAiTool = true
            },
            new ToolCatalogItemViewModel
            {
                Id = "ai_audio_denoise",
                CategoryKey = "audio",
                Glyph = "\uE995",
                TitleKey = "Tools_AiAudioDenoiseTitle",
                DescriptionKey = "Tools_AiAudioDenoiseDesc",
                SearchKeywords = "ia ai audio ruido denoise limpar voz podcast microfone deepfilternet",
                IsAiTool = true
            },
            new ToolCatalogItemViewModel
            {
                Id = "frames",
                CategoryKey = "video",
                Glyph = "\uE722",
                TitleKey = "Tools_FramesTitle",
                DescriptionKey = "Tools_FramesDesc",
                SearchKeywords = "frame frames screenshot captura extrair video png jpg webp"
            },
            new ToolCatalogItemViewModel
            {
                Id = "gif_maker",
                CategoryKey = "image",
                Glyph = "\uEB9F",
                TitleKey = "Tools_GifMakerTitle",
                DescriptionKey = "Tools_GifMakerDesc",
                SearchKeywords = "gif webp animado sequencia imagens frames animation"
            },
            new ToolCatalogItemViewModel
            {
                Id = "metadata",
                CategoryKey = "audio",
                Glyph = "\uE8EC",
                TitleKey = "Tools_MetaTitle",
                DescriptionKey = "Tools_MetaDesc",
                SearchKeywords = "metadados metadata tags id3 exif gps capa cover artista album video imagem"
            },
            new ToolCatalogItemViewModel
            {
                Id = "batch_rename",
                CategoryKey = "organization",
                Glyph = "\uE8AC",
                TitleKey = "Tools_RenameTitle",
                DescriptionKey = "Tools_RenameDesc",
                SearchKeywords = "renomear rename batch lote regex tokens prefixo sufixo organizar"
            },
            new ToolCatalogItemViewModel
            {
                Id = "duplicates",
                CategoryKey = "organization",
                Glyph = "\uE8C8",
                TitleKey = "Tools_DupTitle",
                DescriptionKey = "Tools_DupDesc",
                SearchKeywords = "duplicados duplicates sha256 hash imagens semelhantes limpeza lixeira"
            },
            // Smart zero-duplication shortcuts straight into Converter presets
            new ToolCatalogItemViewModel
            {
                Id = "conv_custom_video",
                CategoryKey = "video",
                Glyph = "\uE8AB",
                TitleKey = "Tools_ShortcutCustomVideoTitle",
                DescriptionKey = "Tools_ShortcutCustomVideoDesc",
                SearchKeywords = "converter video mp4 mkv mov avi webm wmv ts m4v h264 h265 av1 vp9 crf",
                RoutesToConverter = true,
                ConverterCategory = MediaCategory.Video,
                ConverterPreset = LocalConversionPreset.CustomVideo
            },
            new ToolCatalogItemViewModel
            {
                Id = "conv_compress",
                CategoryKey = "video",
                Glyph = "\uE740",
                TitleKey = "Tools_ShortcutCompressTitle",
                DescriptionKey = "Tools_ShortcutCompressDesc",
                SearchKeywords = "comprimir discord whatsapp 10mb 25mb reduzir tamanho video",
                RoutesToConverter = true,
                ConverterCategory = MediaCategory.Video,
                ConverterPreset = LocalConversionPreset.CompressDiscord10Mb
            },
            new ToolCatalogItemViewModel
            {
                Id = "conv_lufs",
                CategoryKey = "audio",
                Glyph = "\uE767",
                TitleKey = "Tools_ShortcutLufsTitle",
                DescriptionKey = "Tools_ShortcutLufsDesc",
                SearchKeywords = "audio normalizar volume lufs podcast youtube broadcast ebu r128",
                RoutesToConverter = true,
                ConverterCategory = MediaCategory.Audio,
                ConverterPreset = LocalConversionPreset.NormalizeAudioLufs
            },
            new ToolCatalogItemViewModel
            {
                Id = "conv_images",
                CategoryKey = "image",
                Glyph = "\uE91B",
                TitleKey = "Tools_ShortcutImagesTitle",
                DescriptionKey = "Tools_ShortcutImagesDesc",
                SearchKeywords = "imagem converter comprimir redimensionar jpg png webp avif heic ico",
                RoutesToConverter = true,
                ConverterCategory = MediaCategory.Image,
                ConverterImageOp = ImageConversionOperation.Convert
            }
        ]);
    }

    partial void OnSearchQueryChanged(string value) => RebuildFilteredCatalog();

    partial void OnSelectedCategoryFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterVideo));
        OnPropertyChanged(nameof(IsFilterAudio));
        OnPropertyChanged(nameof(IsFilterImage));
        OnPropertyChanged(nameof(IsFilterOrg));
        OnPropertyChanged(nameof(IsFilterAi));
        OnPropertyChanged(nameof(IsFilterCapture));
        RebuildFilteredCatalog();
    }

    partial void OnActiveToolIdChanged(string? value)
    {
        if (value != "ai_audio_denoise")
            AiAudioEnhance.StopPreviewCommand.Execute(null);

        OnPropertyChanged(nameof(IsCatalogVisible));
        OnPropertyChanged(nameof(IsFrameExtractorActive));
        OnPropertyChanged(nameof(IsGifMakerActive));
        OnPropertyChanged(nameof(IsMetadataEditorActive));
        OnPropertyChanged(nameof(IsBatchRenameActive));
        OnPropertyChanged(nameof(IsDuplicateFinderActive));
        OnPropertyChanged(nameof(IsAiTranscriptionActive));
        OnPropertyChanged(nameof(IsAiBgRemovalActive));
        OnPropertyChanged(nameof(IsAiOcrActive));
        OnPropertyChanged(nameof(IsAiUpscaleActive));
        OnPropertyChanged(nameof(IsAiAudioEnhanceActive));
        OnPropertyChanged(nameof(IsBeautifulScreenshotActive));
        OnPropertyChanged(nameof(ActiveToolTitle));
        OnPropertyChanged(nameof(ActiveToolSubtitle));
    }

    partial void OnSelectedFrameModeChanged(FrameExtractionMode value)
    {
        OnPropertyChanged(nameof(ShowFrameIntervalField));
        OnPropertyChanged(nameof(ShowFrameFpsField));
        OnPropertyChanged(nameof(ShowFrameRangeFields));
    }

    partial void OnFrameVideoPathChanged(string value) => OnPropertyChanged(nameof(HasFrameVideo));
    partial void OnLastFramesOutputDirChanged(string? value) => OnPropertyChanged(nameof(HasExtractedFrames));
    partial void OnIsCreatingAnimationChanged(bool value) => OnPropertyChanged(nameof(CanCreateAnimation));
    partial void OnLastAnimationOutputPathChanged(string? value) => OnPropertyChanged(nameof(HasCreatedAnimation));

    private void RebuildFilteredCatalog()
    {
        var q = SearchQuery?.Trim() ?? string.Empty;
        FilteredCatalog.Clear();

        foreach (var item in _allCatalogItems)
        {
            var catOk = SelectedCategoryFilter == "all" ||
                        (SelectedCategoryFilter == "ai" && item.IsAiTool) ||
                        string.Equals(item.CategoryKey, SelectedCategoryFilter, StringComparison.OrdinalIgnoreCase) ||
                        (item.Id == "metadata" && SelectedCategoryFilter is "video" or "audio" or "image") ||
                        (item.Id == "ai_subtitles" && SelectedCategoryFilter == "audio");

            if (!catOk)
                continue;

            if (!string.IsNullOrEmpty(q) &&
                !item.Title.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.Description.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.SearchKeywords.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredCatalog.Add(item);
        }

        OnPropertyChanged(nameof(IsCatalogEmpty));
    }

    [RelayCommand]
    private void SelectCategoryFilter(string? category)
    {
        if (!string.IsNullOrWhiteSpace(category))
            SelectedCategoryFilter = category.Trim().ToLowerInvariant();
    }

    [RelayCommand]
    private void OpenTool(ToolCatalogItemViewModel? item)
    {
        if (item is null)
            return;

        if (item.RoutesToConverter)
        {
            RouteToConverterRequested?.Invoke(this, (item.ConverterCategory, item.ConverterPreset, item.ConverterImageOp));
            return;
        }

        if (item.Id is "cap_region" or "cap_record" or "cap_color" or "cap_ocr" or "cap_scroll" or "cap_delay")
        {
            CaptureActionRequested?.Invoke(this, item.Id);
            return;
        }

        if (item.Id == "beautiful_screenshot")
        {
            _ = BeautifulScreenshot.RefreshCustomPresetsAsync();
        }

        ActiveToolId = item.Id;
    }

    [RelayCommand]
    private void BackToCatalog()
    {
        ActiveToolId = null;
    }

    public void OpenToolById(string toolId, string? initialFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(toolId))
            return;

        ActiveToolId = toolId;

        if (!string.IsNullOrWhiteSpace(initialFilePath) && File.Exists(initialFilePath))
        {
            if (toolId == "ai_subtitles")
                AiTranscription.AddFilePaths([initialFilePath]);
            else if (toolId == "ai_bg_removal")
                AiBgRemoval.AddImagePaths([initialFilePath]);
            else if (toolId == "ai_ocr")
                AiOcr.SetImagePaths([initialFilePath]);
            else if (toolId == "ai_upscale")
                _ = AiUpscale.LoadImageAsync(initialFilePath);
            else if (toolId == "ai_audio_denoise")
                AiAudioEnhance.SetInputFile(initialFilePath);
        }
    }

    // ==================== TOOL 2.2: BATCH FRAME EXTRACTION ====================

    [RelayCommand]
    private void PickFrameVideo()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["Tools_FramesPickVideo"], MediaCategory.Video);
        if (files.Length > 0 && LocalMediaConverterService.IsSupportedVideoFile(files[0]))
        {
            FrameVideoPath = Path.GetFullPath(files[0]);
            FrameVideoName = Path.GetFileName(FrameVideoPath);
            FrameResultSummary = string.Empty;
            LastFramesOutputDir = null;
            LastExtractedFrames = [];
        }
    }

    [RelayCommand]
    private void PickFrameOutputDir()
    {
        var picked = _shell.PickFolder(FrameOutputDirectory, LocalizationService.Instance["Settings_OutputDir"]);
        if (!string.IsNullOrWhiteSpace(picked))
            FrameOutputDirectory = picked;
    }

    [RelayCommand]
    private async Task ExtractFramesAsync()
    {
        if (!HasFrameVideo || IsExtractingFrames)
            return;

        _toolCts?.Cancel();
        _toolCts?.Dispose();
        _toolCts = new CancellationTokenSource();

        IsExtractingFrames = true;
        FrameExtractProgress = 0;
        FrameResultSummary = string.Empty;
        LastFramesOutputDir = null;
        LastExtractedFrames = [];

        try
        {
            double.TryParse((FrameIntervalSecondsText ?? "2").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var interval);
            double.TryParse((FrameRateFpsText ?? "1").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var fps);
            int.TryParse(FrameMaxLimitText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxLimit);

            double? startSec = ByteFormatter.TryParseTimestamp(FrameStartText, out var s) ? s : null;
            double? endSec = ByteFormatter.TryParseTimestamp(FrameEndText, out var e) ? e : null;

            var req = new BatchFrameExtractionRequest
            {
                InputFilePath = FrameVideoPath,
                OutputDirectory = string.IsNullOrWhiteSpace(FrameOutputDirectory) ? null : FrameOutputDirectory,
                Mode = SelectedFrameMode,
                IntervalSeconds = interval > 0 ? interval : 2.0,
                FramesPerSecond = fps > 0 ? fps : 1.0,
                StartSeconds = ShowFrameRangeFields ? startSec : null,
                EndSeconds = ShowFrameRangeFields ? endSec : null,
                ImageFormat = SelectedFrameFormat,
                MaxFramesLimit = maxLimit > 0 ? Math.Clamp(maxLimit, 1, 1000) : 200,
                CreateSubfolder = true
            };

            var progress = new Progress<(double Percent, string Status)>(p =>
            {
                if (p.Percent >= 0)
                    FrameExtractProgress = p.Percent;
            });

            var result = await _converterService.ExtractFramesBatchAsync(req, progress, _toolCts.Token);
            var loc = LocalizationService.Instance;
            if (result.Success)
            {
                LastFramesOutputDir = result.OutputDirectory;
                LastExtractedFrames = result.ExtractedFiles;
                FrameResultSummary = result.ReachedSafetyLimit
                    ? loc.Format("Tools_FramesDoneCap", result.FrameCount)
                    : loc.Format("Tools_FramesDone", result.FrameCount);
                TransientNoticeRequested?.Invoke(this, (FrameResultSummary, false));
            }
            else
            {
                var err = string.IsNullOrWhiteSpace(result.ErrorResourceKey)
                    ? loc["Error_ConversionFailure"]
                    : loc[result.ErrorResourceKey];
                FrameResultSummary = err;
                TransientNoticeRequested?.Invoke(this, (err, true));
            }
        }
        catch (OperationCanceledException)
        {
            FrameResultSummary = LocalizationService.Instance["Status_Cancelled"];
        }
        finally
        {
            IsExtractingFrames = false;
        }
    }

    [RelayCommand]
    private void OpenFramesOutputFolder()
    {
        if (HasExtractedFrames)
            _shell.OpenDirectory(LastFramesOutputDir);
    }

    [RelayCommand]
    private void PreviewExtractedFrames()
    {
        if (LastExtractedFrames.Count > 0)
            OpenMediaViewerRequested?.Invoke(this, (LastExtractedFrames, 0));
    }

    // ==================== TOOL 2.3: IMAGE SEQUENCE TO GIF/WEBP ====================

    [RelayCommand]
    private void AddSequenceImages()
    {
        var files = _shell.PickMediaFiles(LocalizationService.Instance["Tools_GifAddImages"], MediaCategory.Image);
        AddSequenceImagePaths(files);
    }

    public void AddSequenceImagePaths(IEnumerable<string> paths)
    {
        foreach (var raw in paths)
        {
            if (LocalMediaConverterService.IsSupportedImageFile(raw) && File.Exists(raw))
            {
                var full = Path.GetFullPath(raw);
                if (!SequenceImages.Any(i => string.Equals(i.FilePath, full, StringComparison.OrdinalIgnoreCase)))
                    SequenceImages.Add(new SequenceImageItemViewModel(full));
            }
        }
    }

    [RelayCommand]
    private void MoveSequenceUp(SequenceImageItemViewModel? item)
    {
        if (item is null) return;
        var idx = SequenceImages.IndexOf(item);
        if (idx > 0) SequenceImages.Move(idx, idx - 1);
    }

    [RelayCommand]
    private void MoveSequenceDown(SequenceImageItemViewModel? item)
    {
        if (item is null) return;
        var idx = SequenceImages.IndexOf(item);
        if (idx >= 0 && idx < SequenceImages.Count - 1) SequenceImages.Move(idx, idx + 1);
    }

    [RelayCommand]
    private void RemoveSequenceImage(SequenceImageItemViewModel? item)
    {
        if (item is not null) SequenceImages.Remove(item);
    }

    [RelayCommand]
    private void ClearSequenceImages()
    {
        SequenceImages.Clear();
        LastAnimationOutputPath = null;
        AnimResultSummary = string.Empty;
    }

    [RelayCommand]
    private async Task CreateAnimationAsync()
    {
        if (!CanCreateAnimation)
            return;

        _toolCts?.Cancel();
        _toolCts?.Dispose();
        _toolCts = new CancellationTokenSource();

        IsCreatingAnimation = true;
        AnimProgress = 0;
        LastAnimationOutputPath = null;
        AnimResultSummary = string.Empty;

        try
        {
            double.TryParse((AnimFpsText ?? "8").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var fps);
            int.TryParse(AnimMaxWidthText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxW);
            int.TryParse(AnimLoopCountText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var loops);

            var req = new ImageSequenceAnimationRequest
            {
                InputFilePaths = SequenceImages.Select(i => i.FilePath).ToList(),
                OutputFileName = string.IsNullOrWhiteSpace(AnimOutputName) ? "animation" : AnimOutputName.Trim(),
                OutputFormat = SelectedAnimFormat,
                Fps = fps > 0 ? Math.Clamp(fps, 0.5, 30) : 8.0,
                MaxWidth = maxW > 0 ? Math.Clamp(maxW, 64, 1920) : 640,
                LoopCount = Math.Max(0, loops),
                OptimizePalette = AnimOptimizePalette,
                DuplicatePolicy = _settingsService.Current.DuplicatePolicy
            };

            var progress = new Progress<(double Percent, string Status)>(p =>
            {
                if (p.Percent >= 0) AnimProgress = p.Percent;
            });

            var result = await _imageService.CreateAnimationFromImagesAsync(req, progress, _toolCts.Token);
            var loc = LocalizationService.Instance;
            if (result.Success && !string.IsNullOrWhiteSpace(result.OutputFilePath))
            {
                LastAnimationOutputPath = result.OutputFilePath;
                AnimResultSummary = $"{Path.GetFileName(result.OutputFilePath)} · {ByteFormatter.FormatBytes(result.OutputSizeBytes)}";
                TransientNoticeRequested?.Invoke(this, (loc.Format("Tools_GifCreatedNotice", Path.GetFileName(result.OutputFilePath)), false));
            }
            else
            {
                var err = string.IsNullOrWhiteSpace(result.ErrorResourceKey)
                    ? loc["Error_ConversionFailure"]
                    : loc[result.ErrorResourceKey];
                AnimResultSummary = err;
                TransientNoticeRequested?.Invoke(this, (err, true));
            }
        }
        catch (OperationCanceledException)
        {
            AnimResultSummary = LocalizationService.Instance["Status_Cancelled"];
        }
        finally
        {
            IsCreatingAnimation = false;
        }
    }

    [RelayCommand]
    private void PreviewCreatedAnimation()
    {
        if (HasCreatedAnimation && !string.IsNullOrWhiteSpace(LastAnimationOutputPath))
            OpenMediaViewerRequested?.Invoke(this, ([LastAnimationOutputPath], 0));
    }

    [RelayCommand]
    private void OpenAnimationFolder()
    {
        if (HasCreatedAnimation)
            _shell.OpenInExplorer(LastAnimationOutputPath);
    }

    [RelayCommand]
    private void CancelActiveToolWork()
    {
        try { _toolCts?.Cancel(); } catch { }
    }

    public void CancelForShutdown()
    {
        try { _toolCts?.Cancel(); } catch { }
        try
        {
            if (DuplicateFinder.CancelScanCommand.CanExecute(null))
                DuplicateFinder.CancelScanCommand.Execute(null);
        }
        catch { }

        AiTranscription.CancelForShutdown();
        AiBgRemoval.CancelForShutdown();
        AiOcr.CancelForShutdown();
        AiUpscale.CancelForShutdown();
        AiAudioEnhance.CancelForShutdown();
    }

    public async Task HandleDroppedPathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return;

        if (IsAiTranscriptionActive)
        {
            AiTranscription.AddFilePaths(paths);
        }
        else if (IsAiBgRemovalActive)
        {
            AiBgRemoval.AddImagePaths(paths);
        }
        else if (IsAiOcrActive)
        {
            AiOcr.SetImagePaths(paths);
        }
        else if (IsAiUpscaleActive)
        {
            var img = paths.FirstOrDefault(LocalMediaConverterService.IsSupportedImageFile);
            if (!string.IsNullOrWhiteSpace(img))
                await AiUpscale.LoadImageAsync(img);
        }
        else if (IsAiAudioEnhanceActive)
        {
            var media = paths.FirstOrDefault(p =>
                LocalMediaConverterService.IsSupportedAudioFile(p) || LocalMediaConverterService.IsSupportedVideoFile(p));
            if (!string.IsNullOrWhiteSpace(media))
                AiAudioEnhance.SetInputFile(media);
        }
        else if (IsFrameExtractorActive)
        {
            var vid = paths.FirstOrDefault(LocalMediaConverterService.IsSupportedVideoFile);
            if (!string.IsNullOrWhiteSpace(vid))
            {
                FrameVideoPath = Path.GetFullPath(vid);
                FrameVideoName = Path.GetFileName(FrameVideoPath);
            }
        }
        else if (IsGifMakerActive)
        {
            AddSequenceImagePaths(paths);
        }
        else if (IsMetadataEditorActive)
        {
            if (paths.Count > 1 && paths.All(LocalMediaConverterService.IsSupportedImageFile))
                MetadataEditor.AddImagesForBatchStrip(paths);
            await MetadataEditor.LoadFileAsync(paths[0]);
        }
        else if (IsBatchRenameActive)
        {
            await BatchRename.AddPathsAsync(paths);
        }
        else if (IsBeautifulScreenshotActive)
        {
            var img = paths.FirstOrDefault(LocalMediaConverterService.IsSupportedImageFile);
            if (!string.IsNullOrWhiteSpace(img))
                await BeautifulScreenshot.LoadImageAsync(img);
        }
        else if (IsDuplicateFinderActive)
        {
            foreach (var p in paths.Where(Directory.Exists))
            {
                var full = Path.GetFullPath(p);
                if (!DuplicateFinder.SelectedFolders.Any(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase)))
                    DuplicateFinder.SelectedFolders.Add(full);
            }
        }
    }
}
