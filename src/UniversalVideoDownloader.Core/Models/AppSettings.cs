using UniversalVideoDownloader.Core.Enums;

namespace UniversalVideoDownloader.Core.Models;

public sealed class AppSettings
{
    // General
    public string Language { get; set; } = "pt-BR";
    public AppThemeMode Theme { get; set; } = AppThemeMode.System;
    public string AccentColorHex { get; set; } = "#A7CCF7";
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

    public static AppSettings CreateDefault() => new();
}
