namespace UniversalVideoDownloader.Infrastructure.Storage;

public sealed class AppPaths
{
    public bool IsPortableMode { get; }
    public string AppBaseDirectory { get; }
    public string DataDirectory { get; }
    public string SettingsFilePath { get; }
    public string DatabaseFilePath { get; }
    public string LogsDirectory { get; }
    public string ThumbnailCacheDirectory { get; }
    public string ManagedToolsDirectory { get; }
    public string BundledToolsDirectory { get; }

    public AppPaths(string? customDataDirectory = null)
    {
        AppBaseDirectory = AppContext.BaseDirectory;
        BundledToolsDirectory = Path.Combine(AppBaseDirectory, "bin");
        IsPortableMode = File.Exists(Path.Combine(AppBaseDirectory, "portable.marker"));

        if (!string.IsNullOrWhiteSpace(customDataDirectory))
        {
            DataDirectory = Path.GetFullPath(customDataDirectory);
        }
        else if (IsPortableMode)
        {
            DataDirectory = Path.Combine(AppBaseDirectory, "data");
        }
        else
        {
            DataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "down2u");

            // Smoothly carry over previously downloaded tools & SQLite database if upgrading from earlier prototype dir
            var legacyDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "UniversalVideoDownloader");
            if (!Directory.Exists(DataDirectory) && Directory.Exists(legacyDir))
            {
                Directory.CreateDirectory(DataDirectory);
                TryCopyLegacyFile(Path.Combine(legacyDir, "uvd.db"), Path.Combine(DataDirectory, "uvd.db"));
                var legacyBin = Path.Combine(legacyDir, "bin");
                var newBin = Path.Combine(DataDirectory, "bin");
                if (Directory.Exists(legacyBin))
                {
                    Directory.CreateDirectory(newBin);
                    foreach (var f in Directory.GetFiles(legacyBin, "*.exe"))
                        TryCopyLegacyFile(f, Path.Combine(newBin, Path.GetFileName(f)));
                }
            }
        }

        SettingsFilePath = Path.Combine(DataDirectory, "settings.json");
        DatabaseFilePath = Path.Combine(DataDirectory, "uvd.db");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        ThumbnailCacheDirectory = Path.Combine(DataDirectory, "cache", "thumbnails");
        ManagedToolsDirectory = IsPortableMode
            ? BundledToolsDirectory
            : Path.Combine(DataDirectory, "bin");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(ThumbnailCacheDirectory);
        Directory.CreateDirectory(ManagedToolsDirectory);
    }

    private static void TryCopyLegacyFile(string src, string dest)
    {
        try
        {
            if (File.Exists(src) && !File.Exists(dest))
                File.Copy(src, dest, overwrite: false);
        }
        catch
        {
            // Non-fatal migration helper
        }
    }
}
