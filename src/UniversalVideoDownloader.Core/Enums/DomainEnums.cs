namespace UniversalVideoDownloader.Core.Enums;

public enum MediaKind
{
    Video,
    Audio,
    Image,
    Gif,
    Carousel,
    Playlist
}

public enum MediaCategory
{
    Auto,
    Video,
    Audio,
    Image
}

public enum ImageFormat
{
    Original,
    Jpg,
    Png,
    WebP,
    Avif,
    Heic,
    Bmp,
    Tiff,
    Ico,
    Gif
}

public enum HistoryOperationType
{
    Download,
    Conversion,
    Tool,
    Capture
}

public enum ImageResizeMode
{
    FitWithin,
    ExactWidth,
    ExactHeight,
    Percentage
}

public enum ImageConversionOperation
{
    Convert,
    Compress,
    Resize
}

public enum DownloadMode
{
    QuickMp4,
    Video,
    AudioOnly,
    ImageOrCarousel,
    ThumbnailOnly,
    SubtitlesOnly
}

public enum ThumbnailImageFormat
{
    Jpg,
    Png
}

public enum SubtitleExportFormat
{
    Srt,
    Vtt,
    Txt
}

public enum PostQueueAction
{
    None,
    OpenFolder,
    SleepPc,
    ShutdownPc
}

public enum LocalConversionPreset
{
    CustomVideo,
    CompressDiscord10Mb,
    CompressWhatsApp25Mb,
    CompressCustomTargetMb,
    LosslessTrim,
    PrepareForEditorsHdrToSdrCfr,
    NormalizeAudioLufs,
    ResizeResolution,
    ConcatenateClips,
    RemuxToMp4,
    ExtractAudio,
    RemoveAudioMute,
    ConvertToGif,
    ConvertToWebP
}

public enum CustomVideoOutputFormat
{
    Mp4,
    Mkv,
    Mov,
    Avi,
    WebM,
    M4v,
    Ts,
    Wmv,
    Gif
}

public enum CustomVideoAudioCodec
{
    Auto,
    Copy,
    Aac,
    Opus,
    Mp3,
    Flac,
    None
}

public enum MediaProfileScope
{
    Download,
    Converter
}

public enum FrameExtractionMode
{
    EveryNSeconds,
    FramesPerSecond,
    TimeRange
}

public enum FrameOutputImageFormat
{
    Png,
    Jpg,
    WebP
}

public enum BatchRenameCaseMode
{
    KeepOriginal,
    Lowercase,
    Uppercase,
    TitleCase
}

public enum DuplicateScanMode
{
    ExactHash,
    SimilarImages
}

public enum VideoQualityPreset
{
    Best = 0,
    Uhd8K = 4320,
    Uhd4K = 2160,
    Qhd1440p = 1440,
    Fhd1080p = 1080,
    Hd720p = 720,
    Sd480p = 480,
    Low360p = 360,
    Low240p = 240
}

public enum VideoContainer
{
    Mp4,
    Mkv,
    WebM,
    Mov,
    Avi
}

public enum AudioFormat
{
    Mp3,
    M4a,
    Aac,
    Wav,
    Flac,
    Ogg,
    Opus,
    Aiff,
    Wma,
    Alac
}

public enum AudioBitrate
{
    Original = 0,
    Kbps320 = 320,
    Kbps256 = 256,
    Kbps192 = 192,
    Kbps128 = 128
}

public enum VideoCodecPreference
{
    Auto,
    H264,
    H265,
    Av1,
    Vp9
}

public enum DownloadStatus
{
    Queued,
    Analyzing,
    Downloading,
    Merging,
    Converting,
    Paused,
    Completed,
    Failed,
    Cancelled
}

public enum DuplicateFilePolicy
{
    AutoRename,
    Skip,
    Overwrite
}

public enum AppThemeMode
{
    System,
    Light,
    Dark
}

public enum HardwareAccelerationMode
{
    Auto,
    NvidiaNvenc,
    AmdAmf,
    IntelQsv,
    CpuOnly
}

public enum PlatformSupportLevel
{
    Verified,
    VerifiedWithLimits,
    PublicExtractor,
    YtDlpGeneric
}

public enum DownloadErrorKind
{
    None,
    InvalidUrl,
    UnsupportedPlatform,
    MediaUnavailable,
    PrivateOrProtected,
    AccessRestricted,
    NetworkFailure,
    ConversionFailure,
    InsufficientDiskSpace,
    DuplicateFile,
    OutdatedDependencies,
    RateLimited,
    QualityUnavailable,
    NoSubtitlesAvailable,
    Interrupted,
    Unknown
}

// ==================== v2.4 LOCAL INTELLIGENCE ENUMS ====================

public enum AiExecutionPreference
{
    Auto,
    Gpu,
    CpuOnly
}

public enum OptionalComponentKind
{
    Binary,
    Runtime,
    Model,
    LanguagePack
}

public enum OptionalComponentCategory
{
    Download,
    Transcription,
    Vision,
    AudioAi
}

public enum WhisperModelSize
{
    Tiny,
    Base,
    Small,
    Medium
}

public enum BackgroundRemovalModel
{
    U2NetP,
    BiRefNetLite
}

public enum ImageUpscaleModel
{
    General,
    Anime
}

public enum ImageUpscaleScale
{
    X2 = 2,
    X4 = 4
}

// ==================== v2.5 CAPTURE & RECORDING ENUMS ====================

public enum CaptureKind
{
    Screenshot,
    ScrollingScreenshot,
    ScreenRecording,
    ScreenGif
}

public enum CaptureMode
{
    Region,
    Window,
    Monitor,
    AllMonitors,
    Scrolling,
    RepeatLastRegion
}

public enum CaptureOutputFormat
{
    Png,
    Jpg,
    WebP
}

public enum RecordingOutputFormat
{
    Mp4,
    WebM,
    Gif
}

public enum RecordingQualityPreset
{
    High,
    Balanced,
    Compact
}

public enum CapturePostAction
{
    OpenEditor,
    ShowFloatingPreview,
    AutoCopyAndSave,
    AutoCopyOnly
}

public enum AnnotationToolType
{
    Select,
    Arrow,
    Line,
    Rectangle,
    Ellipse,
    Freehand,
    Text,
    Highlighter,
    StepNumber,
    Blur,
    Pixelate,
    Redact,
    Eraser,
    Crop
}

public enum HotkeyAction
{
    CaptureRegion,
    CaptureFullscreen,
    CaptureActiveWindow,
    RepeatLastRegion,
    CaptureOcr,
    ColorPicker,
    RecordScreen
}

[Flags]
public enum HotkeyModifiers
{
    None = 0,
    Alt = 1,
    Control = 2,
    Shift = 4,
    Win = 8
}

public enum BeautifulBackgroundType
{
    Gradient,
    Solid
}

public enum BeautifulAspectRatio
{
    Auto,
    Ratio16x9,
    Ratio4x3,
    Ratio1x1,
    Ratio9x16
}

public enum CapturePresetType
{
    BeautifulScreenshot,
    Recording
}

public enum ColorFormatMode
{
    Hex,
    Rgb,
    Hsl
}

public enum RecordingState
{
    Idle,
    Countdown,
    Recording,
    Paused,
    Finalizing
}

// ==================== v3.0 AUTOMATIONS, WATCH FOLDERS & SCHEDULING ENUMS ====================

public enum AutomationTriggerType
{
    Manual,
    WatchFolder,
    Schedule
}

public enum AutomationStepKind
{
    // Sources
    DownloadUrl,
    LocalFile,
    CaptureSource,

    // Transformations
    ConvertVideo,
    ConvertAudio,
    NormalizeAudioLufs,
    UpdateAudioMetadata,
    ConvertImage,
    CompressImage,
    StripImageMetadata,

    // Optional Local Intelligence (v2.4)
    GenerateSubtitlesWhisper,
    RemoveBackground,
    ExtractTextOcr,
    UpscaleImage,
    EnhanceAudio,

    // Destination
    SaveToFolder,
    CompressToZip
}

public enum AutomationRunStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled
}

public enum AutomationStepStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Skipped
}

public enum ScheduleRecurrence
{
    Once,
    Daily,
    Weekly
}

public enum ScheduledDownloadStatus
{
    Pending,
    Triggered,
    Completed,
    Failed,
    Cancelled
}
