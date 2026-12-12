using Microsoft.Win32;

namespace UniversalVideoDownloader.App.Services;

public sealed class WindowsStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "down2u";
    private const string ExplorerVerbKeyName = "down2uConvert";

    public static readonly string[] ExplorerMediaExtensions =
    [
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".flv", ".wmv", ".m4v", ".ts", ".mts", ".3gp", ".ogv",
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma", ".aiff", ".aif", ".alac",
        ".jpg", ".jpeg", ".png", ".webp", ".avif", ".heic", ".bmp", ".tiff", ".ico", ".gif"
    ];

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
    /// Registers per-user down2u:// URI protocol (zero admin rights required) so the Chromium
    /// companion extension can launch down2u cleanly if it is not yet running.
    /// </summary>
    public void EnsureUriProtocolRegistered()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return;

            using var root = Registry.CurrentUser.CreateSubKey(@"Software\Classes\down2u");
            root.SetValue(string.Empty, "URL:down2u Protocol");
            root.SetValue("URL Protocol", string.Empty);

            using var iconKey = root.CreateSubKey("DefaultIcon");
            iconKey.SetValue(string.Empty, $"\"{exePath}\",0");

            using var cmdKey = root.CreateSubKey(@"shell\open\command");
            cmdKey.SetValue(string.Empty, $"\"{exePath}\" \"%1\"");
        }
        catch
        {
            // Non-fatal if registry access is restricted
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
    /// Opt-in per-user Windows Explorer context menu ("Convert with down2u") registered strictly under
    /// HKCU\Software\Classes\SystemFileAssociations (zero administrator privileges required).
    /// </summary>
    public void SetExplorerContextMenuEnabled(bool enabled, string? menuLabel = null)
    {
        var label = string.IsNullOrWhiteSpace(menuLabel)
            ? LocalizationService.Instance["Shell_ConvertWithDown2u"]
            : menuLabel;

        var exePath = Environment.ProcessPath;
        foreach (var ext in ExplorerMediaExtensions)
        {
            var verbPath = $@"Software\Classes\SystemFileAssociations\{ext}\shell\{ExplorerVerbKeyName}";
            try
            {
                if (enabled)
                {
                    if (string.IsNullOrWhiteSpace(exePath))
                        continue;

                    using var verbKey = Registry.CurrentUser.CreateSubKey(verbPath);
                    verbKey.SetValue(string.Empty, label);
                    verbKey.SetValue("Icon", $"\"{exePath}\",0");

                    using var cmdKey = verbKey.CreateSubKey("command");
                    cmdKey.SetValue(string.Empty, $"\"{exePath}\" --convert \"%1\"");
                }
                else
                {
                    Registry.CurrentUser.DeleteSubKeyTree(verbPath, throwOnMissingSubKey: false);
                }
            }
            catch
            {
                // Non-fatal if registry access is restricted by policy
            }
        }
    }
}
