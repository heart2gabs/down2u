using UniversalVideoDownloader.Core.Enums;

namespace UniversalVideoDownloader.Core.Models;

public sealed class AppSettings
{
    // General
    public string Language { get; set; } = "pt-BR";
    public AppThemeMode Theme { get; set; } = AppThemeMode.System;
    public string AccentColorHex { get; set; } = "#A7CCF7";
    public List<string> SidebarNavOrder { get; set; } = UniversalVideoDownloader.Core.Services.SidebarNavOrderHelper.CreateDefaultOrder();
    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool EnableNotifications { get; set; } = true;
    public bool EnableClipboardMonitor { get; set; } = false; // Disabled by default for privacy
    public bool ClipboardAutoDownload { get; set; } = false;
    public DownloadMode ClipboardAutoDownloadMode { get; set; } = DownloadMode.QuickMp4;
    public bool AutoCheckAppUpdates { get; set; } = true;
    public bool EnableBrowserCompanion { get; set; } = true;
    public int BrowserCompanionPort { get; set; } = 47291;
    public bool EnableExplorerContextMenu { get; set; } = false; // Opt-in per-user HKCU Explorer menu

    // Downloads
    public string OutputDirectory { get; set; } = GetDefaultDownloadsFolder();
    public List<string> RecentOutputDirectories { get; set; } = [];
    public List<string> FavoriteOutputDirectories { get; set; } = [];
    public DownloadMode DefaultDownloadMode { get; set; } = DownloadMode.QuickMp4;
    public VideoQualityPreset DefaultVideoQuality { get; set; } = VideoQualityPreset.Best;
    public VideoContainer DefaultVideoContainer { get; set; } = VideoContainer.Mp4;
    public AudioFormat DefaultAudioFormat { get; set; } = AudioFormat.Mp3;
    public AudioBitrate DefaultAudioBitrate { get; set; } = AudioBitrate.Kbps320;
    public VideoCodecPreference DefaultVideoCodec { get; set; } = VideoCodecPreference.Auto;
    public string PreferredAudioLanguage { get; set; } = "original"; // "original", "auto", or ISO language code (e.g. "pt", "en")
    public bool EmbedAudioCoverArt { get; set; } = false;
    public bool CreatePlaylistSubfolder { get; set; } = false;
    public int MaxConcurrentDownloads { get; set; } = 3;
    public int SpeedLimitKbps { get; set; } = 0; // 0 = unlimited
    public int AutoRetryAttempts { get; set; } = 2;
    public bool OrganizeByPlatform { get; set; } = false;
    public string FilenameTemplate { get; set; } = "{title}";
    public bool AutoDownloadSubtitles { get; set; } = false;
    public string SubtitleLanguages { get; set; } = "pt,en,es";
    public bool EmbedSubtitles { get; set; } = false;
    public bool DownloadThumbnail { get; set; } = false;
    public bool PreserveMetadata { get; set; } = true;
    public DuplicateFilePolicy DuplicatePolicy { get; set; } = DuplicateFilePolicy.AutoRename;

    // Images & Galleries (v2.1)
    public ImageFormat DefaultImageFormat { get; set; } = ImageFormat.Original;
    public int DefaultImageQuality { get; set; } = 90;
    public bool PreserveImageMetadata { get; set; } = true;
    public bool OrganizeByAuthor { get; set; } = false;
    public bool OrganizeByAlbum { get; set; } = false;
    public bool OrganizeByDate { get; set; } = false;
    public bool ExportGalleryAsZip { get; set; } = false;
    public bool KeepFilesAfterZip { get; set; } = true;

    // Audio & Podcasts (v2.2)
    public bool AudioPreserveOriginalQuality { get; set; } = true;
    public int DefaultAudioSampleRate { get; set; } = 0; // 0 = original, 44100, 48000
    public int DefaultAudioChannels { get; set; } = 0; // 0 = original, 1 = mono, 2 = stereo
    public int? DefaultAudioVbrQuality { get; set; } = null; // Optional codec VBR level (0..9)
    public double DefaultLoudnessTargetLufs { get; set; } = -14.0; // -14, -16, -23
    public bool NormalizeDownloadedAudio { get; set; } = false;
    public bool SaveLyricsWhenAvailable { get; set; } = false;
    public int RssAutoCheckIntervalMinutes { get; set; } = 0; // 0 = manual only (zero background network calls by default)

    // Local AI & Optional Components (v2.4 — 100% offline & opt-in)
    public AiExecutionPreference AiExecutionPreference { get; set; } = AiExecutionPreference.Auto;
    public string DefaultWhisperModel { get; set; } = "base"; // tiny, base, small, medium
    public string DefaultWhisperLanguage { get; set; } = "auto";
    public string DefaultBgRemovalModel { get; set; } = "u2netp"; // u2netp, birefnet

    // Screen Capture & Recording Module (v2.5 — 100% local, lightweight & optional)
    public CaptureSettings Capture { get; set; } = CaptureSettings.CreateDefault();

    // Advanced
    public string CustomDependenciesDirectory { get; set; } = string.Empty;
    public bool AutoCheckDependencyUpdates { get; set; } = false; // Disabled by default (no background network calls on startup)
    public string ConversionPreset { get; set; } = "medium"; // fast, medium, slow
    public HardwareAccelerationMode HardwareAcceleration { get; set; } = HardwareAccelerationMode.Auto;
    public bool PreferRemuxOverRecode { get; set; } = true;

    // Window Persistence
    public double WindowWidth { get; set; } = 1140;
    public double WindowHeight { get; set; } = 740;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool WindowMaximized { get; set; }

    public static string GetDefaultDownloadsFolder()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, "Downloads", "down2u");
    }

    public static string GetDefaultCapturesFolder()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (!string.IsNullOrWhiteSpace(pictures))
            return Path.Combine(pictures, "down2u");
        return Path.Combine(GetDefaultDownloadsFolder(), "Captures");
    }

    public static AppSettings CreateDefault() => new();
}

public sealed class CaptureSettings
{
    public bool CaptureModuleEnabled { get; set; } = true;
    public string CaptureOutputDirectory { get; set; } = AppSettings.GetDefaultCapturesFolder();
    public string CaptureFileNameTemplate { get; set; } = "{type}_{date}_{time}";
    public CaptureOutputFormat CaptureImageFormat { get; set; } = CaptureOutputFormat.Png;
    public int CaptureImageQuality { get; set; } = 92;
    public bool StripCaptureMetadata { get; set; } = true;
    public CapturePostAction CapturePostAction { get; set; } = CapturePostAction.OpenEditor;
    public bool AutoCopyCaptureToClipboard { get; set; } = true;
    public bool AutoSaveCapture { get; set; } = false;
    public bool ShowFloatingPreview { get; set; } = true;
    public int FloatingPreviewDurationSeconds { get; set; } = 8;
    public bool RecordCapturesInHistory { get; set; } = true;
    public bool ExcludeRedactedCapturesFromHistory { get; set; } = true;
    public bool AutoIndexCaptureOcr { get; set; } = false;
    public int CaptureHistoryRetentionDays { get; set; } = 0; // 0 = unlimited
    public int DefaultDelaySeconds { get; set; } = 3; // 3, 5, 10
    public ColorFormatMode DefaultColorFormat { get; set; } = ColorFormatMode.Hex;
    public List<string> RecentPickedColors { get; set; } = [];
    public List<HotkeyBinding> CaptureHotkeys { get; set; } = CreateDefaultHotkeys();
    public string? LastCaptureRegionJson { get; set; }

    // Remembered Editor Tool & Style Preferences
    public AnnotationToolType LastAnnotationTool { get; set; } = AnnotationToolType.Select;
    public string LastAnnotationColorHex { get; set; } = "#FF4D4F";
    public double LastAnnotationThickness { get; set; } = 3.0;
    public double LastAnnotationFontSize { get; set; } = 18.0;
    public double LastAnnotationOpacity { get; set; } = 1.0;
    public int LastBlurRadius { get; set; } = 16;
    public int LastPixelBlockSize { get; set; } = 14;
    public bool LastShapeFilled { get; set; } = false;
    public bool LastTextBackgroundPill { get; set; } = true;

    // Instant OCR & Scrolling Preferences
    public CaptureOcrEngineMode OcrEngineMode { get; set; } = CaptureOcrEngineMode.Auto;
    public List<string> OcrLanguages { get; set; } = ["por", "eng"];
    public bool ShowOcrReviewPopup { get; set; } = true;
    public ScrollingCaptureMode DefaultScrollingMode { get; set; } = ScrollingCaptureMode.AutoScroll;
    public int ScrollingMaxFrames { get; set; } = 36;

    // Screen Recording (Video & GIF)
    public RecordingOutputFormat RecordingFormat { get; set; } = RecordingOutputFormat.Mp4;
    public RecordingQualityPreset RecordingQuality { get; set; } = RecordingQualityPreset.Balanced;
    public VideoCodecPreference RecordingVideoCodec { get; set; } = VideoCodecPreference.H264;
    public int RecordingFps { get; set; } = 30;
    public int RecordingCountdownSeconds { get; set; } = 3;
    public bool RecordingIncludeCursor { get; set; } = true;
    public bool RecordingHighlightClicks { get; set; } = false;
    public bool RecordingShowKeystrokes { get; set; } = false;
    public bool RecordingSystemAudioEnabled { get; set; } = false;
    public bool RecordingMicrophoneEnabled { get; set; } = false;
    public string? RecordingSystemAudioDeviceId { get; set; }
    public string? RecordingMicrophoneDeviceId { get; set; }
    public double RecordingSystemAudioVolume { get; set; } = 1.0;
    public double RecordingMicrophoneVolume { get; set; } = 1.0;

    public static List<HotkeyBinding> CreateDefaultHotkeys() =>
    [
        new() { Action = HotkeyAction.CaptureRegion, Modifiers = HotkeyModifiers.None, VirtualKey = 0x2C, Enabled = true },       // Print Screen
        new() { Action = HotkeyAction.CaptureFullscreen, Modifiers = HotkeyModifiers.Control, VirtualKey = 0x2C, Enabled = true }, // Ctrl + Print Screen
        new() { Action = HotkeyAction.CaptureActiveWindow, Modifiers = HotkeyModifiers.Alt, VirtualKey = 0x2C, Enabled = true },   // Alt + Print Screen
        new() { Action = HotkeyAction.RepeatLastRegion, Modifiers = HotkeyModifiers.Shift, VirtualKey = 0x2C, Enabled = true },    // Shift + Print Screen
        new() { Action = HotkeyAction.CaptureOcr, Modifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift, VirtualKey = 0x58, Enabled = true }, // Ctrl + Shift + X
        new() { Action = HotkeyAction.ColorPicker, Modifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift, VirtualKey = 0x43, Enabled = true }, // Ctrl + Shift + C
        new() { Action = HotkeyAction.RecordScreen, Modifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift, VirtualKey = 0x52, Enabled = true }, // Ctrl + Shift + R
        new() { Action = HotkeyAction.PauseResumeRecording, Modifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift, VirtualKey = 0x50, Enabled = true }, // Ctrl + Shift + P
        new() { Action = HotkeyAction.PinClipboard, Modifiers = HotkeyModifiers.Control | HotkeyModifiers.Alt, VirtualKey = 0x56, Enabled = true } // Ctrl + Alt + V
    ];

    public static CaptureSettings CreateDefault() => new();
}
