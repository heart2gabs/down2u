using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Storage;

public sealed class SettingsService : ISettingsService
{
    public const int CurrentBackupSchemaVersion = 3;
    private const long MaxImportFileBytes = 5 * 1024 * 1024;
    public const int MaxRecentDirectories = 5;
    public const int MaxFavoriteDirectories = 10;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HashSet<string> KnownAppSettingsKeys = typeof(AppSettings)
        .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
        .Where(p => p.CanWrite)
        .Select(p => p.Name)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> KnownEnvelopeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "SchemaVersion", "ExportedAtUtc", "Settings", "Profiles", "CapturePresets"
    };

    private sealed class SettingsBackupEnvelope
    {
        public int SchemaVersion { get; set; } = CurrentBackupSchemaVersion;
        public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
        public AppSettings Settings { get; set; } = AppSettings.CreateDefault();
        public List<MediaProfile>? Profiles { get; set; }
        public List<CapturePreset>? CapturePresets { get; set; }
    }

    private readonly AppPaths _paths;
    private readonly IProfileService? _profileService;
    private readonly ICapturePresetRepository? _capturePresetRepo;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public AppSettings Current { get; private set; } = AppSettings.CreateDefault();
    public event EventHandler<AppSettings>? SettingsChanged;

    public SettingsService(
        AppPaths paths,
        IProfileService? profileService = null,
        ICapturePresetRepository? capturePresetRepo = null)
    {
        _paths = paths;
        _profileService = profileService;
        _capturePresetRepo = capturePresetRepo;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(_paths.SettingsFilePath))
            {
                var json = await File.ReadAllTextAsync(_paths.SettingsFilePath, cancellationToken).ConfigureAwait(false);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    Normalize(loaded);
                    Current = loaded;
                    return Current;
                }
            }

            Current = AppSettings.CreateDefault();
            Normalize(Current);
            await SaveInternalAsync(Current, cancellationToken).ConfigureAwait(false);
            return Current;
        }
        catch
        {
            Current = AppSettings.CreateDefault();
            return Current;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await SaveCoreAsync(settings, notifyListeners: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Persists settings (e.g. window geometry on close/minimize) without raising SettingsChanged
    /// so active UI state in HomeViewModel is not unexpectedly reset (P2-04).
    /// </summary>
    public async Task SaveSilentAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await SaveCoreAsync(settings, notifyListeners: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveCoreAsync(AppSettings settings, bool notifyListeners, CancellationToken cancellationToken)
    {
        Normalize(settings);
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Current = settings;
            await SaveInternalAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }

        if (notifyListeners)
            SettingsChanged?.Invoke(this, settings);
    }

    public async Task<AppSettings> ResetToDefaultsAsync(CancellationToken cancellationToken = default)
    {
        var defaults = AppSettings.CreateDefault();
        await SaveAsync(defaults, cancellationToken).ConfigureAwait(false);
        return defaults;
    }

    public Task ExportToFileAsync(string destinationPath, CancellationToken cancellationToken = default) =>
        ExportToFileAsync(destinationPath, includeProfiles: false, cancellationToken);

    public async Task ExportToFileAsync(
        string destinationPath,
        bool includeProfiles,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("Destination path is required.", nameof(destinationPath));

        var fullDest = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);

        AppSettings snapshot;
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            snapshot = Current;
        }
        finally
        {
            _ioLock.Release();
        }

        string json;
        if (includeProfiles)
        {
            var customProfiles = _profileService is not null
                ? (await _profileService.GetProfilesAsync(scope: null, cancellationToken).ConfigureAwait(false))
                    .Where(p => !p.IsBuiltIn)
                    .ToList()
                : new List<MediaProfile>();

            var customCapturePresets = _capturePresetRepo is not null
                ? (await _capturePresetRepo.GetAllAsync(presetType: null, cancellationToken).ConfigureAwait(false))
                    .Where(p => !p.IsBuiltIn)
                    .ToList()
                : new List<CapturePreset>();

            var envelope = new SettingsBackupEnvelope
            {
                SchemaVersion = CurrentBackupSchemaVersion,
                ExportedAtUtc = DateTime.UtcNow,
                Settings = snapshot,
                Profiles = customProfiles,
                CapturePresets = customCapturePresets
            };
            json = JsonSerializer.Serialize(envelope, JsonOptions);
        }
        else
        {
            json = JsonSerializer.Serialize(snapshot, JsonOptions);
        }

        var tempPath = fullDest + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, fullDest, overwrite: true);
    }

    public async Task<AppSettings> ImportFromFileAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("Settings file was not found.", sourcePath);

        var fileInfo = new FileInfo(sourcePath);
        if (fileInfo.Length <= 0 || fileInfo.Length > MaxImportFileBytes)
            throw new InvalidDataException("Settings JSON file is empty or exceeds the maximum allowed size (1 MB).");

        var json = await File.ReadAllTextAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        AppSettings imported;
        List<MediaProfile>? importedProfiles = null;
        List<CapturePreset>? importedCapturePresets = null;

        using (var doc = JsonDocument.Parse(json))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Settings JSON root must be an object.");

            var root = doc.RootElement;
            var hasSchemaVersion = root.TryGetProperty("SchemaVersion", out var schemaVersionEl);
            var hasSettingsProp = root.TryGetProperty("Settings", out var settingsEl);

            // Support both v2.3+ versioned envelope ({ SchemaVersion, Settings, Profiles, CapturePresets }) and v2.0.5 flat AppSettings JSON (BUG-023)
            if (hasSchemaVersion || hasSettingsProp)
            {
                if (hasSchemaVersion)
                {
                    if (schemaVersionEl.ValueKind != JsonValueKind.Number ||
                        !schemaVersionEl.TryGetInt32(out var version) ||
                        version < 1 ||
                        version > CurrentBackupSchemaVersion)
                    {
                        throw new InvalidDataException($"Unsupported settings backup schema version (supported: 1..{CurrentBackupSchemaVersion}).");
                    }
                }

                if (!hasSettingsProp || settingsEl.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Settings backup envelope must contain a valid Settings object.");

                ValidateRecognizedSettingsObject(settingsEl);

                imported = JsonSerializer.Deserialize<AppSettings>(settingsEl.GetRawText(), JsonOptions)
                           ?? throw new InvalidDataException("Settings JSON envelope could not be deserialized.");

                if (root.TryGetProperty("Profiles", out var profilesEl))
                {
                    if (profilesEl.ValueKind != JsonValueKind.Null && profilesEl.ValueKind != JsonValueKind.Array)
                        throw new InvalidDataException("Settings backup Profiles section must be an array.");

                    if (profilesEl.ValueKind == JsonValueKind.Array)
                    {
                        importedProfiles = JsonSerializer.Deserialize<List<MediaProfile>>(profilesEl.GetRawText(), JsonOptions)
                            ?? throw new InvalidDataException("Settings backup Profiles section could not be deserialized.");
                        ValidateImportedProfiles(importedProfiles);
                    }
                }

                if (root.TryGetProperty("CapturePresets", out var capPresetsEl))
                {
                    if (capPresetsEl.ValueKind != JsonValueKind.Null && capPresetsEl.ValueKind != JsonValueKind.Array)
                        throw new InvalidDataException("Settings backup CapturePresets section must be an array.");

                    if (capPresetsEl.ValueKind == JsonValueKind.Array)
                    {
                        importedCapturePresets = JsonSerializer.Deserialize<List<CapturePreset>>(capPresetsEl.GetRawText(), JsonOptions)
                            ?? throw new InvalidDataException("Settings backup CapturePresets section could not be deserialized.");
                        ValidateImportedCapturePresets(importedCapturePresets);
                    }
                }
            }
            else
            {
                ValidateRecognizedSettingsObject(root);
                imported = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
                           ?? throw new InvalidDataException("Settings JSON could not be deserialized.");
            }
        }

        Normalize(imported);

        // Snapshot previous settings before writing so any downstream profile/preset failure rolls back cleanly
        var previousSettingsSnapshot = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(Current, JsonOptions), JsonOptions) ?? Current;
        var hadPreviousFile = File.Exists(_paths.SettingsFilePath);
        byte[]? previousFileBytes = hadPreviousFile
            ? await File.ReadAllBytesAsync(_paths.SettingsFilePath, cancellationToken).ConfigureAwait(false)
            : null;

        try
        {
            if (importedProfiles is { Count: > 0 } && _profileService is not null)
            {
                await _profileService.ImportProfilesAsync(importedProfiles, cancellationToken).ConfigureAwait(false);
            }

            if (importedCapturePresets is { Count: > 0 } && _capturePresetRepo is not null)
            {
                await _capturePresetRepo.InitializeAsync(cancellationToken).ConfigureAwait(false);
                foreach (var preset in importedCapturePresets)
                {
                    preset.IsBuiltIn = false;
                    await _capturePresetRepo.UpsertAsync(preset, cancellationToken).ConfigureAwait(false);
                }
            }

            await SaveAsync(imported, cancellationToken).ConfigureAwait(false);
            return imported;
        }
        catch
        {
            await _ioLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                Current = previousSettingsSnapshot;
                if (previousFileBytes is not null)
                {
                    var tmpRestore = _paths.SettingsFilePath + ".restore.tmp";
                    await File.WriteAllBytesAsync(tmpRestore, previousFileBytes, CancellationToken.None).ConfigureAwait(false);
                    File.Move(tmpRestore, _paths.SettingsFilePath, overwrite: true);
                }
            }
            catch
            {
                // Best-effort snapshot recovery
            }
            finally
            {
                _ioLock.Release();
            }

            throw;
        }
    }

    private static void ValidateRecognizedSettingsObject(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Settings JSON must be an object.");

        var totalProps = 0;
        var recognizedProps = 0;
        foreach (var prop in obj.EnumerateObject())
        {
            totalProps++;
            if (KnownAppSettingsKeys.Contains(prop.Name))
                recognizedProps++;
        }

        if (totalProps == 0 || recognizedProps == 0)
            throw new InvalidDataException("Settings JSON does not contain any recognized down2u configuration fields.");

        // Reject unrelated JSON documents that happen to share a stray key among mostly unknown keys
        if (recognizedProps < totalProps && recognizedProps * 2 < totalProps)
            throw new InvalidDataException("Settings JSON contains too many unrecognized fields to be a valid down2u configuration.");
    }

    private static void ValidateImportedProfiles(List<MediaProfile> profiles)
    {
        foreach (var profile in profiles)
        {
            if (profile is null || string.IsNullOrWhiteSpace(profile.Name))
                throw new InvalidDataException("Settings backup contains a malformed profile entry (missing Name).");
        }
    }

    private static void ValidateImportedCapturePresets(List<CapturePreset> presets)
    {
        foreach (var preset in presets)
        {
            if (preset is null || string.IsNullOrWhiteSpace(preset.Name))
                throw new InvalidDataException("Settings backup contains a malformed capture preset entry (missing Name).");
        }
    }

    public static void RecordRecentOutputDirectory(AppSettings settings, string? directoryPath)
    {
        if (settings is null || string.IsNullOrWhiteSpace(directoryPath))
            return;

        string normalized;
        try
        {
            normalized = Path.GetFullPath(directoryPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(normalized))
            return;

        settings.RecentOutputDirectories ??= [];
        settings.RecentOutputDirectories.RemoveAll(d => string.Equals(d, normalized, StringComparison.OrdinalIgnoreCase));
        settings.RecentOutputDirectories.Insert(0, normalized);
        if (settings.RecentOutputDirectories.Count > MaxRecentDirectories)
            settings.RecentOutputDirectories.RemoveRange(MaxRecentDirectories, settings.RecentOutputDirectories.Count - MaxRecentDirectories);
    }

    public static bool ToggleFavoriteOutputDirectory(AppSettings settings, string? directoryPath)
    {
        if (settings is null || string.IsNullOrWhiteSpace(directoryPath))
            return false;

        string normalized;
        try
        {
            normalized = Path.GetFullPath(directoryPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(normalized))
            return false;

        settings.FavoriteOutputDirectories ??= [];
        var existingIdx = settings.FavoriteOutputDirectories.FindIndex(d => string.Equals(d, normalized, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            settings.FavoriteOutputDirectories.RemoveAt(existingIdx);
            return false;
        }

        settings.FavoriteOutputDirectories.Insert(0, normalized);
        if (settings.FavoriteOutputDirectories.Count > MaxFavoriteDirectories)
            settings.FavoriteOutputDirectories.RemoveRange(MaxFavoriteDirectories, settings.FavoriteOutputDirectories.Count - MaxFavoriteDirectories);
        return true;
    }

    private async Task SaveInternalAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SettingsFilePath)!);
        var tempPath = _paths.SettingsFilePath + ".tmp";
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, _paths.SettingsFilePath, overwrite: true);
    }

    private static void Normalize(AppSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.Language) ||
            s.Language is not ("pt-BR" or "en-US" or "es-ES"))
        {
            s.Language = "pt-BR";
        }

        s.SidebarNavOrder = SidebarNavOrderHelper.NormalizeOrder(s.SidebarNavOrder);

        if (string.IsNullOrWhiteSpace(s.OutputDirectory) || !IsValidDirectorySyntax(s.OutputDirectory))
            s.OutputDirectory = AppSettings.GetDefaultDownloadsFolder();

        s.RecentOutputDirectories = NormalizeDirectoryList(s.RecentOutputDirectories, MaxRecentDirectories);
        s.FavoriteOutputDirectories = NormalizeDirectoryList(s.FavoriteOutputDirectories, MaxFavoriteDirectories);

        var safeLangPref = FormatSelectionEngine.SanitizeLanguageCode(s.PreferredAudioLanguage);
        s.PreferredAudioLanguage = string.IsNullOrEmpty(safeLangPref) ? "original" : safeLangPref.ToLowerInvariant();

        s.MaxConcurrentDownloads = Math.Clamp(s.MaxConcurrentDownloads, 1, 10);
        s.SpeedLimitKbps = Math.Max(0, s.SpeedLimitKbps);
        s.AutoRetryAttempts = Math.Clamp(s.AutoRetryAttempts, 0, 5);
        s.DefaultImageQuality = Math.Clamp(s.DefaultImageQuality, 1, 100);
        s.DefaultAudioSampleRate = s.DefaultAudioSampleRate is 44100 or 48000 ? s.DefaultAudioSampleRate : 0;
        s.DefaultAudioChannels = s.DefaultAudioChannels is 1 or 2 ? s.DefaultAudioChannels : 0;
        s.DefaultAudioVbrQuality = s.DefaultAudioVbrQuality.HasValue
            ? Math.Clamp(s.DefaultAudioVbrQuality.Value, 0, 9)
            : null;
        s.DefaultLoudnessTargetLufs = NormalizeLoudnessTargetLufs(s.DefaultLoudnessTargetLufs);
        s.RssAutoCheckIntervalMinutes = s.RssAutoCheckIntervalMinutes is 30 or 60 or 180 or 360 or 720 or 1440
            ? s.RssAutoCheckIntervalMinutes
            : 0;
        if (s.DefaultWhisperModel is not ("tiny" or "base" or "small" or "medium"))
            s.DefaultWhisperModel = "base";
        var safeWhisperLang = FormatSelectionEngine.SanitizeLanguageCode(s.DefaultWhisperLanguage);
        s.DefaultWhisperLanguage = string.IsNullOrWhiteSpace(safeWhisperLang) ? "auto" : safeWhisperLang.ToLowerInvariant();
        if (s.DefaultBgRemovalModel is not ("u2netp" or "birefnet"))
            s.DefaultBgRemovalModel = "u2netp";
        if (string.IsNullOrWhiteSpace(s.FilenameTemplate))
            s.FilenameTemplate = "{title}";
        if (string.IsNullOrWhiteSpace(s.SubtitleLanguages))
            s.SubtitleLanguages = "pt,en,es";
        if (string.IsNullOrWhiteSpace(s.AccentColorHex) ||
            (!s.AccentColorHex.Equals("System", StringComparison.OrdinalIgnoreCase) && !IsValidHexColor(s.AccentColorHex)))
            s.AccentColorHex = "#A7CCF7";
        if (s.BrowserCompanionPort is < 1024 or > 65535)
            s.BrowserCompanionPort = 47291;
        if (s.ConversionPreset is not ("fast" or "medium" or "slow"))
            s.ConversionPreset = "medium";
        // Match MainWindow MinWidth=740 for Snap 50/50 at 1080p@125% (P2-13)
        s.WindowWidth = Math.Clamp(s.WindowWidth, 740, 3840);
        s.WindowHeight = Math.Clamp(s.WindowHeight, 580, 2160);

        NormalizeCaptureSettings(s);
    }

    private static void NormalizeCaptureSettings(AppSettings s)
    {
        s.Capture ??= CaptureSettings.CreateDefault();
        var c = s.Capture;

        if (string.IsNullOrWhiteSpace(c.CaptureOutputDirectory) || !IsValidDirectorySyntax(c.CaptureOutputDirectory))
            c.CaptureOutputDirectory = AppSettings.GetDefaultCapturesFolder();

        if (string.IsNullOrWhiteSpace(c.CaptureFileNameTemplate))
            c.CaptureFileNameTemplate = "{type}_{date}_{time}";

        c.CaptureImageQuality = Math.Clamp(c.CaptureImageQuality, 10, 100);
        c.FloatingPreviewDurationSeconds = Math.Clamp(c.FloatingPreviewDurationSeconds, 2, 30);
        c.CaptureHistoryRetentionDays = c.CaptureHistoryRetentionDays is 0 or 7 or 14 or 30 or 90 or 180 or 365
            ? c.CaptureHistoryRetentionDays
            : Math.Clamp(c.CaptureHistoryRetentionDays, 0, 3650);
        c.DefaultDelaySeconds = c.DefaultDelaySeconds is 3 or 5 or 10 ? c.DefaultDelaySeconds : 3;
        c.CaptureHotkeys = HotkeyParser.NormalizeBindings(c.CaptureHotkeys);

        c.RecordingFps = c.RecordingFps is 15 or 30 or 60 or 120 ? c.RecordingFps : 30;
        c.RecordingCountdownSeconds = c.RecordingCountdownSeconds is 0 or 3 or 5 ? c.RecordingCountdownSeconds : 3;
        c.RecordingSystemAudioVolume = Math.Clamp(c.RecordingSystemAudioVolume, 0.0, 2.0);
        c.RecordingMicrophoneVolume = Math.Clamp(c.RecordingMicrophoneVolume, 0.0, 2.0);

        if (string.IsNullOrWhiteSpace(c.LastAnnotationColorHex) || !IsValidHexColor(c.LastAnnotationColorHex))
            c.LastAnnotationColorHex = "#FF4D4F";
        c.LastAnnotationThickness = Math.Clamp(c.LastAnnotationThickness, 1.0, 32.0);
        c.LastAnnotationFontSize = Math.Clamp(c.LastAnnotationFontSize, 10.0, 96.0);
        c.LastAnnotationOpacity = Math.Clamp(c.LastAnnotationOpacity, 0.2, 1.0);
        c.LastBlurRadius = Math.Clamp(c.LastBlurRadius, 6, 48);
        c.LastPixelBlockSize = Math.Clamp(c.LastPixelBlockSize, 4, 64);
        c.ScrollingMaxFrames = Math.Clamp(c.ScrollingMaxFrames, 4, 60);

        c.OcrLanguages = (c.OcrLanguages ?? ["por", "eng"])
            .Where(l => l is "por" or "eng" or "spa")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (c.OcrLanguages.Count == 0)
            c.OcrLanguages = ["por", "eng"];

        c.RecentPickedColors = (c.RecentPickedColors ?? [])
            .Where(h => !string.IsNullOrWhiteSpace(h) && IsValidHexColor(h))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(16)
            .ToList();
    }

    private static bool IsValidHexColor(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length is not (4 or 7 or 9) || trimmed[0] != '#')
            return false;

        for (var i = 1; i < trimmed.Length; i++)
        {
            if (!Uri.IsHexDigit(trimmed[i]))
                return false;
        }

        return true;
    }

    private static bool IsValidDirectorySyntax(string path)
    {
        try
        {
            var trimmed = path.Trim();
            if (trimmed.Length == 0 || trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                return false;
            _ = Path.GetFullPath(trimmed);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<string> NormalizeDirectoryList(List<string>? dirs, int maxCount)
    {
        var result = new List<string>();
        if (dirs is null || dirs.Count == 0)
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in dirs)
        {
            if (string.IsNullOrWhiteSpace(raw) || !IsValidDirectorySyntax(raw))
                continue;
            try
            {
                var norm = Path.GetFullPath(raw.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.IsNullOrWhiteSpace(norm) && seen.Add(norm))
                {
                    result.Add(norm);
                    if (result.Count >= maxCount)
                        break;
                }
            }
            catch
            {
                // Ignore malformed paths
            }
        }

        return result;
    }

    public static double NormalizeLoudnessTargetLufs(double value)
    {
        if (Math.Abs(value - (-16.0)) <= 1.0) return -16.0;
        if (Math.Abs(value - (-23.0)) <= 2.0) return -23.0;
        return -14.0;
    }
}
