using Microsoft.Win32;

namespace UniversalVideoDownloader.App.Services;

public sealed class WindowsStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "down2u";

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
}
