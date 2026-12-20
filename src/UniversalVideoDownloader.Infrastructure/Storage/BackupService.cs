using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Storage;

/// <summary>
/// Unified JSON Backup &amp; Restore service with granular section selection, strict schema validation,
/// backward compatibility with v2.0.5 flat JSON &amp; v2.3/v2.5/v3.0 SchemaVersion 1-3 envelopes, and zero credential export.
/// </summary>
public sealed class BackupService : IBackupService
{
    public const int CurrentSchemaVersion = 3;
    private const long MaxBackupBytes = 5L * 1024 * 1024; // 5 MB safety ceiling

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HashSet<string> KnownAppSettingsKeys = typeof(AppSettings)
        .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
        .Where(p => p.CanWrite)
        .Select(p => p.Name)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private sealed class UnifiedBackupEnvelope
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
        public AppSettings? Settings { get; set; }
        public List<MediaProfile>? Profiles { get; set; }
        public List<CapturePreset>? CapturePresets { get; set; }
        public List<RssFeedSubscription>? RssFeeds { get; set; }
    }

    private readonly ISettingsService _settingsService;
    private readonly IProfileService? _profileService;
    private readonly ICapturePresetRepository? _capturePresetRepo;
    private readonly IRssSubscriptionRepository? _rssRepo;

    public BackupService(
        ISettingsService settingsService,
        IProfileService? profileService = null,
        ICapturePresetRepository? capturePresetRepo = null,
        IRssSubscriptionRepository? rssRepo = null)
    {
        _settingsService = settingsService;
        _profileService = profileService;
        _capturePresetRepo = capturePresetRepo;
        _rssRepo = rssRepo;
    }

    public async Task ExportBackupAsync(
        string destinationPath,
        BackupSelectionOptions? selection = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("Destination path is required.", nameof(destinationPath));

        var opts = selection ?? BackupSelectionOptions.All;
        var fullDest = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);

        var envelope = new UnifiedBackupEnvelope
        {
            SchemaVersion = CurrentSchemaVersion,
            ExportedAtUtc = DateTime.UtcNow,
            Settings = opts.IncludeSettings ? _settingsService.Current : null
        };

        if (opts.IncludeProfiles && _profileService is not null)
        {
            envelope.Profiles = (await _profileService.GetProfilesAsync(scope: null, cancellationToken).ConfigureAwait(false))
                .Where(p => !p.IsBuiltIn)
                .ToList();
        }

        if (opts.IncludeCapturePresets && _capturePresetRepo is not null)
        {
            await _capturePresetRepo.InitializeAsync(cancellationToken).ConfigureAwait(false);
            envelope.CapturePresets = (await _capturePresetRepo.GetAllAsync(presetType: null, cancellationToken).ConfigureAwait(false))
                .Where(p => !p.IsBuiltIn)
                .ToList();
        }

        if (opts.IncludeRssFeeds && _rssRepo is not null)
        {
            await _rssRepo.InitializeAsync(cancellationToken).ConfigureAwait(false);
            envelope.RssFeeds = (await _rssRepo.GetAllFeedsAsync(cancellationToken).ConfigureAwait(false)).ToList();
        }

        var json = JsonSerializer.Serialize(envelope, JsonOptions);
        var tempPath = fullDest + $".{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, fullDest, overwrite: true);
    }

    public async Task<BackupInspectionResult> InspectBackupAsync(
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        var parsed = await ReadAndValidateAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        return new BackupInspectionResult(
            SchemaVersion: parsed.SchemaVersion,
            ExportedAtUtc: parsed.ExportedAtUtc,
            HasSettings: parsed.Settings is not null,
            ProfilesCount: parsed.Profiles?.Count ?? 0,
            CapturePresetsCount: parsed.CapturePresets?.Count ?? 0,
            RssFeedsCount: parsed.RssFeeds?.Count ?? 0);
    }

    public async Task<BackupRestoreSummary> ImportBackupAsync(
        string sourcePath,
        BackupSelectionOptions? selection = null,
        CancellationToken cancellationToken = default)
    {
        var opts = selection ?? BackupSelectionOptions.All;
        var envelope = await ReadAndValidateAsync(sourcePath, cancellationToken).ConfigureAwait(false);

        AppSettings? restoredSettings = null;
        var settingsRestored = false;
        var profilesRestored = 0;
        var capturePresetsRestored = 0;
        var rssFeedsRestored = 0;

        if (opts.IncludeProfiles && envelope.Profiles is { Count: > 0 } && _profileService is not null)
        {
            profilesRestored = await _profileService.ImportProfilesAsync(envelope.Profiles, cancellationToken).ConfigureAwait(false);
        }

        if (opts.IncludeCapturePresets && envelope.CapturePresets is { Count: > 0 } && _capturePresetRepo is not null)
        {
            await _capturePresetRepo.InitializeAsync(cancellationToken).ConfigureAwait(false);
            foreach (var preset in envelope.CapturePresets)
            {
                preset.IsBuiltIn = false;
                await _capturePresetRepo.UpsertAsync(preset, cancellationToken).ConfigureAwait(false);
                capturePresetsRestored++;
            }
        }

        if (opts.IncludeRssFeeds && envelope.RssFeeds is { Count: > 0 } && _rssRepo is not null)
        {
            await _rssRepo.InitializeAsync(cancellationToken).ConfigureAwait(false);
            foreach (var feed in envelope.RssFeeds)
            {
                var urlCheck = UrlValidator.Validate(feed.FeedUrl);
                if (!urlCheck.IsValid || urlCheck.NormalizedUri is null)
                    continue;
                feed.FeedUrl = urlCheck.NormalizedUri.AbsoluteUri;
                await _rssRepo.UpsertFeedAsync(feed, cancellationToken).ConfigureAwait(false);
                rssFeedsRestored++;
            }
        }

        if (opts.IncludeSettings && envelope.Settings is not null)
        {
            await _settingsService.SaveAsync(envelope.Settings, cancellationToken).ConfigureAwait(false);
            restoredSettings = _settingsService.Current;
            settingsRestored = true;
        }

        return new BackupRestoreSummary(
            SettingsRestored: settingsRestored,
            ProfilesRestored: profilesRestored,
            CapturePresetsRestored: capturePresetsRestored,
            RssFeedsRestored: rssFeedsRestored,
            RestoredSettings: restoredSettings);
    }

    private static async Task<UnifiedBackupEnvelope> ReadAndValidateAsync(string sourcePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("Backup file was not found.", sourcePath);

        var fileInfo = new FileInfo(sourcePath);
        if (fileInfo.Length <= 0 || fileInfo.Length > MaxBackupBytes)
            throw new InvalidDataException("Backup JSON file is empty or exceeds the maximum allowed size (5 MB).");

        var json = await File.ReadAllTextAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Backup JSON root must be an object.");

        var root = doc.RootElement;
        var hasSchemaVersion = root.TryGetProperty("SchemaVersion", out var schemaVersionEl);
        var hasEnvelopeKeys = hasSchemaVersion ||
                              root.TryGetProperty("Settings", out _) ||
                              root.TryGetProperty("Profiles", out _) ||
                              root.TryGetProperty("CapturePresets", out _) ||
                              root.TryGetProperty("RssFeeds", out _) ||
                              root.TryGetProperty("Automations", out _) ||
                              root.TryGetProperty("WatchFolders", out _) ||
                              root.TryGetProperty("Bookmarks", out _);

        if (!hasEnvelopeKeys)
        {
            // Legacy v2.0.5 flat AppSettings JSON
            ValidateRecognizedSettingsObject(root);
            var flat = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
                       ?? throw new InvalidDataException("Legacy settings JSON could not be deserialized.");
            return new UnifiedBackupEnvelope
            {
                SchemaVersion = 1,
                Settings = flat
            };
        }

        var schemaVersion = 1;
        if (hasSchemaVersion)
        {
            if (schemaVersionEl.ValueKind != JsonValueKind.Number ||
                !schemaVersionEl.TryGetInt32(out schemaVersion) ||
                schemaVersion < 1 ||
                schemaVersion > CurrentSchemaVersion)
            {
                throw new InvalidDataException($"Unsupported backup schema version (supported: 1..{CurrentSchemaVersion}).");
            }
        }

        var result = new UnifiedBackupEnvelope { SchemaVersion = schemaVersion };

        if (root.TryGetProperty("ExportedAtUtc", out var expEl) && expEl.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(expEl.GetString(), out var expDt))
        {
            result.ExportedAtUtc = expDt.ToUniversalTime();
        }

        if (root.TryGetProperty("Settings", out var settingsEl) && settingsEl.ValueKind != JsonValueKind.Null)
        {
            if (settingsEl.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Backup Settings section must be an object.");
            ValidateRecognizedSettingsObject(settingsEl);
            result.Settings = JsonSerializer.Deserialize<AppSettings>(settingsEl.GetRawText(), JsonOptions)
                              ?? throw new InvalidDataException("Backup Settings section could not be deserialized.");
        }

        result.Profiles = DeserializeValidatedArray<MediaProfile>(root, "Profiles", p => !string.IsNullOrWhiteSpace(p.Name));
        result.CapturePresets = DeserializeValidatedArray<CapturePreset>(root, "CapturePresets", p => !string.IsNullOrWhiteSpace(p.Name));
        result.RssFeeds = DeserializeValidatedArray<RssFeedSubscription>(root, "RssFeeds", f => !string.IsNullOrWhiteSpace(f.FeedUrl) && UrlValidator.Validate(f.FeedUrl).IsValid);

        if (result.Settings is null &&
            result.Profiles is null &&
            result.CapturePresets is null &&
            result.RssFeeds is null)
        {
            throw new InvalidDataException("Backup JSON does not contain any valid down2u data sections.");
        }

        return result;
    }

    private static List<T>? DeserializeValidatedArray<T>(JsonElement root, string propertyName, Func<T, bool> validator)
    {
        if (!root.TryGetProperty(propertyName, out var el) || el.ValueKind == JsonValueKind.Null)
            return null;

        if (el.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"Backup {propertyName} section must be an array.");

        var list = JsonSerializer.Deserialize<List<T>>(el.GetRawText(), JsonOptions)
                   ?? throw new InvalidDataException($"Backup {propertyName} section could not be deserialized.");

        foreach (var item in list)
        {
            if (item is null || !validator(item))
                throw new InvalidDataException($"Backup {propertyName} section contains an invalid entry.");
        }

        return list;
    }

    private static void ValidateRecognizedSettingsObject(JsonElement obj)
    {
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

        if (recognizedProps < totalProps && recognizedProps * 2 < totalProps)
            throw new InvalidDataException("Settings JSON contains too many unrecognized fields to be a valid down2u configuration.");
    }
}
