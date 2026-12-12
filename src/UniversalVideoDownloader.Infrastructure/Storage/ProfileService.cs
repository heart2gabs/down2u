using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Infrastructure.Storage;

public sealed class ProfileService : IProfileService
{
    public const int MaxProfileNameLength = 80;
    public const int MaxProfileConfigBytes = 64 * 1024;

    public static readonly JsonSerializerOptions ProfileJsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IMediaProfileRepository _repository;
    private readonly IDiagnosticsLogger _logger;
    private volatile bool _initialized;

    public event EventHandler? ProfilesChanged;

    public ProfileService(IMediaProfileRepository repository, IDiagnosticsLogger logger)
    {
        _repository = repository;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
            return;

        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        _initialized = true;
    }

    public async Task<IReadOnlyList<MediaProfile>> GetProfilesAsync(
        MediaProfileScope? scope = null,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return await _repository.GetAllAsync(scope, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MediaProfile?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return await _repository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MediaProfile> SaveProfileAsync(MediaProfile profile, CancellationToken cancellationToken = default)
    {
        if (profile is null)
            throw new ArgumentNullException(nameof(profile));

        var sanitizedName = NormalizeName(profile.Name);
        if (string.IsNullOrWhiteSpace(sanitizedName))
            throw new ArgumentException("Profile name is required.", nameof(profile));

        var configJson = NormalizeConfigJson(profile.ConfigJson);

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var entity = new MediaProfile
        {
            Id = string.IsNullOrWhiteSpace(profile.Id) ? Guid.NewGuid().ToString("N") : profile.Id.Trim(),
            Name = sanitizedName,
            Scope = profile.Scope,
            MediaCategory = profile.MediaCategory,
            ConfigJson = configJson,
            IsBuiltIn = profile.IsBuiltIn,
            CreatedAtUtc = profile.CreatedAtUtc == default ? now : profile.CreatedAtUtc,
            UpdatedAtUtc = now
        };

        await _repository.UpsertAsync(entity, cancellationToken).ConfigureAwait(false);
        _logger.Info("Profiles", $"Saved profile '{entity.Name}' ({entity.Scope}/{entity.MediaCategory}).");
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
        return entity;
    }

    public async Task<bool> RenameProfileAsync(string id, string newName, CancellationToken cancellationToken = default)
    {
        var sanitized = NormalizeName(newName);
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(sanitized))
            return false;

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var existing = await _repository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (existing is null || existing.IsBuiltIn)
            return false;

        existing.Name = sanitized;
        existing.UpdatedAtUtc = DateTime.UtcNow;
        await _repository.UpsertAsync(existing, cancellationToken).ConfigureAwait(false);
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task<bool> DeleteProfileAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var existing = await _repository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (existing is null || existing.IsBuiltIn)
            return false;

        await _repository.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        _logger.Info("Profiles", $"Deleted profile '{existing.Name}'.");
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task<int> ImportProfilesAsync(
        IEnumerable<MediaProfile> profiles,
        CancellationToken cancellationToken = default)
    {
        if (profiles is null)
            return 0;

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var importedCount = 0;

        foreach (var raw in profiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (raw is null || raw.IsBuiltIn)
                continue;

            var name = NormalizeName(raw.Name);
            if (string.IsNullOrWhiteSpace(name))
                continue;

            string configJson;
            try
            {
                configJson = NormalizeConfigJson(raw.ConfigJson);
            }
            catch
            {
                continue;
            }

            var entity = new MediaProfile
            {
                Id = string.IsNullOrWhiteSpace(raw.Id) ? Guid.NewGuid().ToString("N") : raw.Id.Trim(),
                Name = name,
                Scope = raw.Scope,
                MediaCategory = raw.MediaCategory,
                ConfigJson = configJson,
                IsBuiltIn = false,
                CreatedAtUtc = raw.CreatedAtUtc == default ? DateTime.UtcNow : raw.CreatedAtUtc,
                UpdatedAtUtc = DateTime.UtcNow
            };

            await _repository.UpsertAsync(entity, cancellationToken).ConfigureAwait(false);
            importedCount++;
        }

        if (importedCount > 0)
        {
            _logger.Info("Profiles", $"Imported {importedCount} custom profile(s) from backup.");
            ProfilesChanged?.Invoke(this, EventArgs.Empty);
        }

        return importedCount;
    }

    public static string SerializeConfig<T>(T config) =>
        JsonSerializer.Serialize(config, ProfileJsonOptions);

    public static T? DeserializeConfig<T>(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
            return default;

        try
        {
            return JsonSerializer.Deserialize<T>(configJson, ProfileJsonOptions);
        }
        catch
        {
            return default;
        }
    }

    private static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        var clean = new string(name.Trim().Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > MaxProfileNameLength ? clean[..MaxProfileNameLength].Trim() : clean;
    }

    private static string NormalizeConfigJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "{}";

        if (json.Length > MaxProfileConfigBytes)
            throw new InvalidDataException("Profile ConfigJson exceeds safety cap.");

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Profile ConfigJson must be a JSON object.");

        return doc.RootElement.GetRawText();
    }
}
