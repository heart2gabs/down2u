using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Infrastructure.Storage;

public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly AppPaths _paths;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public AppSettings Current { get; private set; } = AppSettings.CreateDefault();
    public event EventHandler<AppSettings>? SettingsChanged;

    public SettingsService(AppPaths paths)
    {
        _paths = paths;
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

        if (string.IsNullOrWhiteSpace(s.OutputDirectory))
            s.OutputDirectory = AppSettings.GetDefaultDownloadsFolder();

        s.MaxConcurrentDownloads = Math.Clamp(s.MaxConcurrentDownloads, 1, 10);
        s.SpeedLimitKbps = Math.Max(0, s.SpeedLimitKbps);
        s.AutoRetryAttempts = Math.Clamp(s.AutoRetryAttempts, 0, 5);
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
}
