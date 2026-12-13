using System.IO;
using Microsoft.Win32;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.App.Services;

public sealed class WindowsStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "down2u";
    private const string ExplorerVerbKeyName = "down2uConvert";
    private const string ExplorerCompressVerbKeyName = "down2uCompress";

    public static readonly string[] ExplorerMediaExtensions =
    [
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".flv", ".wmv", ".m4v", ".ts", ".mts", ".3gp", ".ogv",
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma", ".aiff", ".aif", ".alac",
        ".jpg", ".jpeg", ".png", ".webp", ".avif", ".heic", ".bmp", ".tiff", ".ico", ".gif"
    ];

    public static readonly HashSet<string> ExplorerCompressibleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".flv", ".wmv", ".m4v", ".ts", ".mts", ".3gp", ".ogv",
        ".jpg", ".jpeg", ".png", ".webp", ".avif", ".heic", ".bmp", ".tiff", ".gif"
    };

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(AppValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
            key.DeleteValue("UniversalVideoDownloader", throwOnMissingValue: false);
            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppValueName, $"\"{exePath}\" --minimized");
                }
            }
            else
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Non-fatal if group policy restricts HKCU\Run
        }
    }

    /// <summary>
    /// Registers per-user down2u:// URI protocol (zero admin rights required) so the companion
    /// extension can launch down2u cleanly if it is not yet running.
    /// In portable mode, preserves any existing valid HKCU/HKLM owner unless explicitly requested (BUG-033).
    /// </summary>
    public bool EnsureUriProtocolRegistered(bool isPortableMode = false, bool explicitUserOptIn = false)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return false;

            string? existingHkcu = null;
            using (var existingHkcuKey = Registry.CurrentUser.OpenSubKey(@"Software\Classes\down2u\shell\open\command", writable: false))
            {
                existingHkcu = existingHkcuKey?.GetValue(string.Empty) as string;
            }

            string? existingHklm = null;
            try
            {
                using var existingHklmKey = Registry.LocalMachine.OpenSubKey(@"Software\Classes\down2u\shell\open\command", writable: false);
                existingHklm = existingHklmKey?.GetValue(string.Empty) as string;
            }
            catch
            {
                // Non-fatal if HKLM read is restricted
            }

            if (!UriProtocolRegistrationPolicy.ShouldWritePerUserRegistration(
                isPortableMode,
                exePath,
                existingHkcu,
                existingHklm,
                File.Exists,
                explicitUserOptIn))
            {
                return false;
            }

            using var root = Registry.CurrentUser.CreateSubKey(@"Software\Classes\down2u");
            root.SetValue(string.Empty, "URL:down2u Protocol");
            root.SetValue("URL Protocol", string.Empty);

            using var iconKey = root.CreateSubKey("DefaultIcon");
            iconKey.SetValue(string.Empty, $"\"{exePath}\",0");

            using var cmdKey = root.CreateSubKey(@"shell\open\command");
            cmdKey.SetValue(string.Empty, $"\"{exePath}\" \"%1\"");
            return true;
        }
        catch
        {
            // Non-fatal if registry access is restricted
            return false;
        }
    }

    public bool TryRemoveOwnedUriProtocol()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            string? existingHkcu = null;
            using (var existingHkcuKey = Registry.CurrentUser.OpenSubKey(@"Software\Classes\down2u\shell\open\command", writable: false))
            {
                existingHkcu = existingHkcuKey?.GetValue(string.Empty) as string;
            }

            if (!UriProtocolRegistrationPolicy.ShouldRemovePerUserRegistration(exePath, existingHkcu))
                return false;

            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\down2u", throwOnMissingSubKey: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool IsExplorerContextMenuEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                $@"Software\Classes\SystemFileAssociations\.mp4\shell\{ExplorerVerbKeyName}",
                writable: false);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Opt-in per-user Windows Explorer context menu ("Convert with down2u" and "Compress with down2u")
    /// registered strictly under HKCU\Software\Classes\SystemFileAssociations (zero admin privileges required).
    /// </summary>
    public void SetExplorerContextMenuEnabled(bool enabled, string? menuLabel = null, string? compressLabel = null)
    {
        var convertText = string.IsNullOrWhiteSpace(menuLabel)
            ? LocalizationService.Instance["Shell_ConvertWithDown2u"]
            : menuLabel;
        var compressText = string.IsNullOrWhiteSpace(compressLabel)
            ? LocalizationService.Instance["Shell_CompressWithDown2u"]
            : compressLabel;

        var exePath = Environment.ProcessPath;
        foreach (var ext in ExplorerMediaExtensions)
        {
            var convertVerbPath = $@"Software\Classes\SystemFileAssociations\{ext}\shell\{ExplorerVerbKeyName}";
            var compressVerbPath = $@"Software\Classes\SystemFileAssociations\{ext}\shell\{ExplorerCompressVerbKeyName}";
            try
            {
                if (enabled)
                {
                    if (string.IsNullOrWhiteSpace(exePath))
                        continue;

                    using (var verbKey = Registry.CurrentUser.CreateSubKey(convertVerbPath))
                    {
                        verbKey.SetValue(string.Empty, convertText);
                        verbKey.SetValue("Icon", $"\"{exePath}\",0");

                        using var cmdKey = verbKey.CreateSubKey("command");
                        cmdKey.SetValue(string.Empty, $"\"{exePath}\" --convert \"%1\"");
                    }

                    if (ExplorerCompressibleExtensions.Contains(ext))
                    {
                        using var compKey = Registry.CurrentUser.CreateSubKey(compressVerbPath);
                        compKey.SetValue(string.Empty, compressText);
                        compKey.SetValue("Icon", $"\"{exePath}\",0");

                        using var cmdKey = compKey.CreateSubKey("command");
                        cmdKey.SetValue(string.Empty, $"\"{exePath}\" --compress \"%1\"");
                    }
                }
                else
                {
                    Registry.CurrentUser.DeleteSubKeyTree(convertVerbPath, throwOnMissingSubKey: false);
                    Registry.CurrentUser.DeleteSubKeyTree(compressVerbPath, throwOnMissingSubKey: false);
                }
            }
            catch
            {
                // Non-fatal if registry access is restricted by policy
            }
        }
    }
}
