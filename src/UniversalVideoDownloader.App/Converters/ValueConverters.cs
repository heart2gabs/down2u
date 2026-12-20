using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility v && (Invert ? v != Visibility.Visible : v == Visibility.Visible);
}

public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var hasText = !string.IsNullOrWhiteSpace(value as string);
        if (Invert) hasText = !hasText;
        return hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class IntGreaterThanZeroToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int i && i > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : false;
}

public sealed class IntGreaterThanZeroToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int i && i > 0;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class FilePathToImageConverter : IValueConverter
{
    private const int MaxCacheEntries = 128;
    private static readonly long ValidationTtlTicks = TimeSpan.FromSeconds(5).Ticks;
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (long LastWriteTicks, long ValidatedAtUtcTicks, BitmapImage? Image, LinkedListNode<string> Node)> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> LruOrder = new();

    public static void ClearCache()
    {
        lock (CacheLock)
        {
            Cache.Clear();
            LruOrder.Clear();
        }
    }

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            var nowTicks = DateTime.UtcNow.Ticks;

            lock (CacheLock)
            {
                if (Cache.TryGetValue(path, out var entry) &&
                    (nowTicks - entry.ValidatedAtUtcTicks) < ValidationTtlTicks)
                {
                    LruOrder.Remove(entry.Node);
                    LruOrder.AddFirst(entry.Node);
                    return entry.Image;
                }
            }

            if (!File.Exists(path))
            {
                StoreCacheEntry(path, 0, nowTicks, null);
                return null;
            }

            var lastWriteTicks = File.GetLastWriteTimeUtc(path).Ticks;
            lock (CacheLock)
            {
                if (Cache.TryGetValue(path, out var entry))
                {
                    if (entry.Image is not null && entry.LastWriteTicks == lastWriteTicks)
                    {
                        LruOrder.Remove(entry.Node);
                        var node = LruOrder.AddFirst(path);
                        Cache[path] = (lastWriteTicks, nowTicks, entry.Image, node);
                        return entry.Image;
                    }
                    LruOrder.Remove(entry.Node);
                    Cache.Remove(path);
                }
            }

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 320;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();

            StoreCacheEntry(path, lastWriteTicks, nowTicks, bmp);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void StoreCacheEntry(string path, long lastWriteTicks, long validatedAtUtcTicks, BitmapImage? image)
    {
        lock (CacheLock)
        {
            if (Cache.TryGetValue(path, out var existing))
            {
                LruOrder.Remove(existing.Node);
                Cache.Remove(path);
            }
            else if (Cache.Count >= MaxCacheEntries && LruOrder.Last is { } oldest)
            {
                Cache.Remove(oldest.Value);
                LruOrder.RemoveLast();
            }

            var node = LruOrder.AddFirst(path);
            Cache[path] = (lastWriteTicks, validatedAtUtcTicks, image, node);
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class DownloadStatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var key = value is DownloadStatus s ? s switch
        {
            DownloadStatus.Completed => "SuccessBrush",
            DownloadStatus.Failed => "ErrorBrush",
            DownloadStatus.Paused or DownloadStatus.Merging or DownloadStatus.Converting => "WarningBrush",
            DownloadStatus.Downloading => "AccentBrush",
            _ => "TextSecondaryBrush"
        } : "TextSecondaryBrush";

        return Application.Current?.TryFindResource(key) ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class DownloadStatusToBgBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var key = value is DownloadStatus s ? s switch
        {
            DownloadStatus.Completed => "SuccessBgBrush",
            DownloadStatus.Failed => "ErrorBgBrush",
            DownloadStatus.Paused or DownloadStatus.Merging or DownloadStatus.Converting => "WarningBgBrush",
            DownloadStatus.Downloading => "AccentSubtleBrush",
            _ => "BadgeNeutralBgBrush"
        } : "BadgeNeutralBgBrush";

        return Application.Current?.TryFindResource(key) ?? Brushes.Transparent;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BytesFormatConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        long l => ByteFormatter.FormatBytes(l),
        int i => ByteFormatter.FormatBytes(i),
        _ => "—"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SupportLevelToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var key = value is PlatformSupportLevel level ? level switch
        {
            PlatformSupportLevel.Verified => "SuccessBrush",
            PlatformSupportLevel.VerifiedWithLimits or PlatformSupportLevel.PublicExtractor => "WarningBrush",
            _ => "TextSecondaryBrush"
        } : "TextSecondaryBrush";

        return Application.Current?.TryFindResource(key) ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class EnumFriendlyNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var loc = Services.LocalizationService.Instance;
        return value switch
        {
            VideoQualityPreset q => q == VideoQualityPreset.Best ? loc["Preview_QualityBest"] : FormatSelectionEngine.FormatPresetLabel(q),
            VideoContainer vc => vc.ToString().ToUpperInvariant(),
            AudioFormat af => af switch
            {
                AudioFormat.Alac => "ALAC (M4A)",
                AudioFormat.Aac => "AAC (M4A)",
                _ => af.ToString().ToUpperInvariant()
            },
            AudioBitrate ab => ab == AudioBitrate.Original ? "Original" : $"{(int)ab} kbps",
            VideoCodecPreference cp => FormatSelectionEngine.FormatCodecLabel(cp),
            MediaCategory mc => mc switch
            {
                MediaCategory.Auto => loc["Category_Auto"],
                MediaCategory.Video => loc["Category_Video"],
                MediaCategory.Audio => loc["Category_Audio"],
                MediaCategory.Image => loc["Category_Image"],
                _ => mc.ToString()
            },
            ImageFormat imgFmt => imgFmt switch
            {
                ImageFormat.Original => loc["Image_FormatOriginal"],
                ImageFormat.Jpg => "JPG",
                ImageFormat.Png => "PNG",
                ImageFormat.WebP => "WebP",
                ImageFormat.Avif => "AVIF",
                ImageFormat.Heic => "HEIC",
                ImageFormat.Bmp => "BMP",
                ImageFormat.Tiff => "TIFF",
                ImageFormat.Ico => "ICO",
                ImageFormat.Gif => "GIF",
                _ => imgFmt.ToString().ToUpperInvariant()
            },
            ImageResizeMode rm => rm switch
            {
                ImageResizeMode.FitWithin => loc["Image_ResizeFitWithin"],
                ImageResizeMode.ExactWidth => loc["Image_ResizeExactWidth"],
                ImageResizeMode.ExactHeight => loc["Image_ResizeExactHeight"],
                ImageResizeMode.Percentage => loc["Image_ResizePercentage"],
                _ => rm.ToString()
            },
            ImageConversionOperation op => op switch
            {
                ImageConversionOperation.Convert => loc["Image_OpConvert"],
                ImageConversionOperation.Compress => loc["Image_OpCompress"],
                ImageConversionOperation.Resize => loc["Image_OpResize"],
                _ => op.ToString()
            },
            DownloadMode dm => dm switch
            {
                DownloadMode.QuickMp4 => loc["Preview_ModeQuick"],
                DownloadMode.Video => loc["Preview_ModeVideo"],
                DownloadMode.AudioOnly => loc["Preview_ModeAudio"],
                DownloadMode.ImageOrCarousel => loc["Preview_ModeMedia"],
                DownloadMode.ThumbnailOnly => loc["Preview_ThumbnailOnly"],
                DownloadMode.SubtitlesOnly => loc["Preview_SubtitlesOnly"],
                _ => dm.ToString()
            },
            ThumbnailImageFormat tf => tf.ToString().ToUpperInvariant(),
            SubtitleExportFormat sf => sf switch
            {
                SubtitleExportFormat.Srt => "SRT",
                SubtitleExportFormat.Vtt => "VTT",
                SubtitleExportFormat.Txt => "TXT",
                _ => sf.ToString().ToUpperInvariant()
            },
            PostQueueAction pqa => pqa switch
            {
                PostQueueAction.None => loc["PostQueue_None"],
                PostQueueAction.OpenFolder => loc["PostQueue_OpenFolder"],
                PostQueueAction.SleepPc => loc["PostQueue_SleepPc"],
                PostQueueAction.ShutdownPc => loc["PostQueue_ShutdownPc"],
                _ => pqa.ToString()
            },
            LocalConversionPreset lcp => lcp switch
            {
                LocalConversionPreset.CustomVideo => loc["Converter_PresetCustomVideo"],
                LocalConversionPreset.CompressDiscord10Mb => loc["Converter_PresetDiscord"],
                LocalConversionPreset.CompressWhatsApp25Mb => loc["Converter_PresetWhatsApp"],
                LocalConversionPreset.CompressCustomTargetMb => loc["Converter_PresetCustom"],
                LocalConversionPreset.LosslessTrim => loc["Converter_PresetLosslessTrim"],
                LocalConversionPreset.PrepareForEditorsHdrToSdrCfr => loc["Converter_PresetEditorPrep"],
                LocalConversionPreset.NormalizeAudioLufs => loc["Converter_PresetNormalizeLufs"],
                LocalConversionPreset.ResizeResolution => loc["Converter_PresetResize"],
                LocalConversionPreset.ConcatenateClips => loc["Converter_PresetConcat"],
                LocalConversionPreset.RemuxToMp4 => loc["Converter_PresetRemux"],
                LocalConversionPreset.ExtractAudio => loc["Converter_PresetExtractAudio"],
                LocalConversionPreset.RemoveAudioMute => loc["Converter_PresetMute"],
                LocalConversionPreset.ConvertToGif => loc["Converter_PresetGif"],
                LocalConversionPreset.ConvertToWebP => loc["Converter_PresetWebP"],
                _ => lcp.ToString()
            },
            CustomVideoOutputFormat cvf => cvf switch
            {
                CustomVideoOutputFormat.WebM => "WebM",
                _ => cvf.ToString().ToUpperInvariant()
            },
            CustomVideoAudioCodec cvac => cvac switch
            {
                CustomVideoAudioCodec.Auto => loc["Converter_AudioCodecAuto"],
                CustomVideoAudioCodec.Copy => loc["Converter_AudioCodecCopy"],
                CustomVideoAudioCodec.Aac => "AAC",
                CustomVideoAudioCodec.Opus => "Opus",
                CustomVideoAudioCodec.Mp3 => "MP3",
                CustomVideoAudioCodec.Flac => "FLAC",
                CustomVideoAudioCodec.None => loc["Converter_AudioCodecNone"],
                _ => cvac.ToString()
            },
            FrameExtractionMode fem => fem switch
            {
                FrameExtractionMode.EveryNSeconds => loc["Tools_FramesModeInterval"],
                FrameExtractionMode.FramesPerSecond => loc["Tools_FramesModeFps"],
                FrameExtractionMode.TimeRange => loc["Tools_FramesModeRange"],
                _ => fem.ToString()
            },
            FrameOutputImageFormat foif => foif switch
            {
                FrameOutputImageFormat.WebP => "WebP",
                _ => foif.ToString().ToUpperInvariant()
            },
            BatchRenameCaseMode brcm => brcm switch
            {
                BatchRenameCaseMode.KeepOriginal => loc["Tools_RenameCaseKeep"],
                BatchRenameCaseMode.Lowercase => loc["Tools_RenameCaseLower"],
                BatchRenameCaseMode.Uppercase => loc["Tools_RenameCaseUpper"],
                BatchRenameCaseMode.TitleCase => loc["Tools_RenameCaseTitle"],
                _ => brcm.ToString()
            },
            DuplicateScanMode dsm => dsm switch
            {
                DuplicateScanMode.ExactHash => loc["Tools_DupModeExact"],
                DuplicateScanMode.SimilarImages => loc["Tools_DupModeSimilar"],
                _ => dsm.ToString()
            },
            AiExecutionPreference aep => aep switch
            {
                AiExecutionPreference.Auto => loc["AiExec_Auto"],
                AiExecutionPreference.Gpu => loc["AiExec_Gpu"],
                AiExecutionPreference.CpuOnly => loc["AiExec_CpuOnly"],
                _ => aep.ToString()
            },
            WhisperModelSize wms => wms switch
            {
                WhisperModelSize.Tiny => loc["AiWhisper_ModelTiny"],
                WhisperModelSize.Base => loc["AiWhisper_ModelBase"],
                WhisperModelSize.Small => loc["AiWhisper_ModelSmall"],
                WhisperModelSize.Medium => loc["AiWhisper_ModelMedium"],
                _ => wms.ToString()
            },
            BackgroundRemovalModel brm => brm switch
            {
                BackgroundRemovalModel.U2NetP => loc["AiBg_ModelU2NetP"],
                BackgroundRemovalModel.BiRefNetLite => loc["AiBg_ModelBiRefNet"],
                _ => brm.ToString()
            },
            ImageUpscaleModel ium => ium switch
            {
                ImageUpscaleModel.General => loc["AiUpscale_ModelGeneral"],
                ImageUpscaleModel.Anime => loc["AiUpscale_ModelAnime"],
                _ => ium.ToString()
            },
            ImageUpscaleScale ius => $"{(int)ius}×",
            AppThemeMode tm => tm switch
            {
                AppThemeMode.System => loc["Settings_ThemeSystem"],
                AppThemeMode.Light => loc["Settings_ThemeLight"],
                AppThemeMode.Dark => loc["Settings_ThemeDark"],
                _ => tm.ToString()
            },
            DuplicateFilePolicy dp => dp switch
            {
                DuplicateFilePolicy.AutoRename => loc["Settings_DuplicateAutoRename"],
                DuplicateFilePolicy.Skip => loc["Settings_DuplicateSkip"],
                DuplicateFilePolicy.Overwrite => loc["Settings_DuplicateOverwrite"],
                _ => dp.ToString()
            },
            HardwareAccelerationMode hw => hw switch
            {
                HardwareAccelerationMode.Auto => "Auto",
                HardwareAccelerationMode.NvidiaNvenc => "NVIDIA NVENC",
                HardwareAccelerationMode.AmdAmf => "AMD AMF",
                HardwareAccelerationMode.IntelQsv => "Intel Quick Sync (QSV)",
                HardwareAccelerationMode.CpuOnly => "CPU",
                _ => hw.ToString()
            },
            PlatformSupportLevel sl => sl switch
            {
                PlatformSupportLevel.Verified => loc["Support_Verified"],
                PlatformSupportLevel.VerifiedWithLimits => loc["Support_VerifiedLimits"],
                PlatformSupportLevel.PublicExtractor => loc["Support_PublicExtractor"],
                _ => "yt-dlp"
            },
            CaptureOutputFormat cof => cof switch
            {
                CaptureOutputFormat.WebP => "WebP",
                _ => cof.ToString().ToUpperInvariant()
            },
            CapturePostAction cpa => cpa switch
            {
                CapturePostAction.OpenEditor => loc["Capture_PostActionEditor"],
                CapturePostAction.ShowFloatingPreview => loc["Capture_PostActionPreview"],
                CapturePostAction.AutoCopyAndSave => loc["Capture_PostActionCopySave"],
                CapturePostAction.AutoCopyOnly => loc["Capture_PostActionCopyOnly"],
                _ => cpa.ToString()
            },
            RecordingOutputFormat rof => rof switch
            {
                RecordingOutputFormat.WebM => "WebM",
                _ => rof.ToString().ToUpperInvariant()
            },
            RecordingQualityPreset rqp => rqp switch
            {
                RecordingQualityPreset.High => loc["Capture_RecQualityHigh"],
                RecordingQualityPreset.Compact => loc["Capture_RecQualityCompact"],
                _ => loc["Capture_RecQualityBalanced"]
            },
            BeautifulAspectRatio bar => bar switch
            {
                BeautifulAspectRatio.Ratio16x9 => "16:9",
                BeautifulAspectRatio.Ratio4x3 => "4:3",
                BeautifulAspectRatio.Ratio1x1 => "1:1",
                BeautifulAspectRatio.Ratio9x16 => "9:16",
                _ => loc["Capture_AspectAuto"]
            },
            BeautifulWindowFrameStyle wfs => wfs switch
            {
                BeautifulWindowFrameStyle.MacOs => "macOS",
                BeautifulWindowFrameStyle.Windows11 => "Windows 11",
                _ => loc["Capture_BeautifulFrameNone"]
            },
            CaptureOcrEngineMode oem => oem switch
            {
                CaptureOcrEngineMode.WindowsNative => loc["Capture_OcrEngineWindows"],
                CaptureOcrEngineMode.Tesseract => "Tesseract",
                _ => loc["Capture_OcrEngineAuto"]
            },
            ScrollingCaptureMode scm => scm switch
            {
                ScrollingCaptureMode.ManualAssisted => loc["Capture_ScrollModeManual"],
                _ => loc["Capture_ScrollModeAuto"]
            },
            ColorFormatMode cfm => cfm switch
            {
                ColorFormatMode.CssRgba => "CSS rgba()",
                ColorFormatMode.Tailwind => "Tailwind",
                _ => cfm.ToString().ToUpperInvariant()
            },
            _ => value?.ToString() ?? string.Empty
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
