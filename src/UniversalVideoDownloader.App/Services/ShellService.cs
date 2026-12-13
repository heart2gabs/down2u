using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;

namespace UniversalVideoDownloader.App.Services;

public sealed class ShellService
{
    private readonly ClipboardMonitorService _clipboardMonitor;
    private DateTime _lastOpenFileUtc = DateTime.MinValue;
    private string? _lastOpenFilePath;
    private DateTime _lastOpenFolderUtc = DateTime.MinValue;
    private string? _lastOpenFolderPath;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr[] apidl, uint dwFlags);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    public ShellService(ClipboardMonitorService clipboardMonitor)
    {
        _clipboardMonitor = clipboardMonitor;
    }

    public void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore browser association failure
        }
    }

    public void OpenFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        var now = DateTime.UtcNow;
        if (string.Equals(_lastOpenFilePath, path, StringComparison.OrdinalIgnoreCase) &&
            (now - _lastOpenFileUtc).TotalMilliseconds < 450)
        {
            return;
        }
        _lastOpenFilePath = path;
        _lastOpenFileUtc = now;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore OS association failures
        }
    }

    public void OpenDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return;

        try
        {
            var fullPath = Path.GetFullPath(directoryPath);
            if (!Directory.Exists(fullPath))
                Directory.CreateDirectory(fullPath);

            OpenInExplorer(fullPath);
        }
        catch
        {
            // Ignore directory creation/shell failure
        }
    }

    public void OpenInExplorer(string? fileOrFolderPath)
    {
        if (string.IsNullOrWhiteSpace(fileOrFolderPath))
            return;

        var now = DateTime.UtcNow;
        if (string.Equals(_lastOpenFolderPath, fileOrFolderPath, StringComparison.OrdinalIgnoreCase) &&
            (now - _lastOpenFolderUtc).TotalMilliseconds < 450)
        {
            return;
        }
        _lastOpenFolderPath = fileOrFolderPath;
        _lastOpenFolderUtc = now;

        try
        {
            var fullPath = Path.GetFullPath(fileOrFolderPath);

            if (File.Exists(fullPath))
            {
                // Native Win32 SHOpenFolderAndSelectItems handles accents, spaces, commas, and reuses open Explorer windows reliably
                if (TryRevealFileWithShellApi(fullPath))
                    return;

                // Clean fallback using raw Arguments (never ArgumentList, which double-escapes quotes for explorer.exe)
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{fullPath}\"",
                    UseShellExecute = true
                });
                return;
            }

            var dir = Directory.Exists(fullPath)
                ? fullPath
                : Path.GetDirectoryName(fullPath);

            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Ignore shell failure
        }
    }

    private static bool TryRevealFileWithShellApi(string fullFilePath)
    {
        IntPtr folderPidl = IntPtr.Zero;
        IntPtr filePidl = IntPtr.Zero;
        try
        {
            var folder = Path.GetDirectoryName(fullFilePath);
            if (string.IsNullOrWhiteSpace(folder))
                return false;

            if (SHParseDisplayName(folder, IntPtr.Zero, out folderPidl, 0, out _) != 0 || folderPidl == IntPtr.Zero)
                return false;

            if (SHParseDisplayName(fullFilePath, IntPtr.Zero, out filePidl, 0, out _) != 0 || filePidl == IntPtr.Zero)
                return false;

            return SHOpenFolderAndSelectItems(folderPidl, 1, [filePidl], 0) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (filePidl != IntPtr.Zero) CoTaskMemFree(filePidl);
            if (folderPidl != IntPtr.Zero) CoTaskMemFree(folderPidl);
        }
    }

    public void CopyTextSafely(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            _clipboardMonitor.SuppressNextCopy(text);
            Clipboard.SetText(text);
        }
        catch
        {
            // Clipboard locked transiently
        }
    }

    public int CopyFileToClipboard(string? filePath) =>
        CopyFilesToClipboard([filePath]);

    public int CopyFilesToClipboard(IEnumerable<string?> filePaths)
    {
        if (filePaths is null) return 0;

        var valid = new StringCollection();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in filePaths)
        {
            if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw))
                continue;

            try
            {
                var full = Path.GetFullPath(raw);
                if (seen.Add(full))
                    valid.Add(full);
            }
            catch
            {
                // Skip invalid path
            }
        }

        if (valid.Count == 0)
            return 0;

        try
        {
            Clipboard.SetFileDropList(valid);
            return valid.Count;
        }
        catch
        {
            return 0;
        }
    }

    public string? GetClipboardText()
    {
        try
        {
            return Clipboard.ContainsText() ? Clipboard.GetText() : null;
        }
        catch
        {
            return null;
        }
    }

    public string? PickFolder(string? initialDirectory, string title)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            InitialDirectory = !string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory)
                ? initialDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public string? PickTextFile(string title)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = "Text files (*.txt;*.url)|*.txt;*.url|All files (*.*)|*.*",
            CheckFileExists = true
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string[] PickMediaFiles(string title, Core.Enums.MediaCategory preferredCategory = Core.Enums.MediaCategory.Auto)
    {
        const string allMedia = "*.mp4;*.mkv;*.mov;*.webm;*.avi;*.flv;*.wmv;*.m4v;*.ts;*.mts;*.3gp;*.ogv;*.mp3;*.wav;*.flac;*.m4a;*.ogg;*.opus;*.aac;*.wma;*.aiff;*.aif;*.alac;*.jpg;*.jpeg;*.png;*.webp;*.avif;*.heic;*.heif;*.bmp;*.tiff;*.tif;*.ico;*.gif";
        const string imageOnly = "*.jpg;*.jpeg;*.png;*.webp;*.avif;*.heic;*.heif;*.bmp;*.tiff;*.tif;*.ico;*.gif";
        const string audioOnly = "*.mp3;*.wav;*.flac;*.m4a;*.ogg;*.opus;*.aac;*.wma;*.aiff;*.aif;*.alac;*.mp4;*.mkv;*.mov;*.webm";
        const string videoOnly = "*.mp4;*.mkv;*.mov;*.webm;*.avi;*.flv;*.wmv;*.m4v;*.ts;*.mts;*.3gp;*.ogv";

        var filter = preferredCategory switch
        {
            Core.Enums.MediaCategory.Image => $"Images ({imageOnly})|{imageOnly}|All media ({allMedia})|{allMedia}|All files (*.*)|*.*",
            Core.Enums.MediaCategory.Audio => $"Audio & Video ({audioOnly})|{audioOnly}|All media ({allMedia})|{allMedia}|All files (*.*)|*.*",
            Core.Enums.MediaCategory.Video => $"Videos ({videoOnly})|{videoOnly}|All media ({allMedia})|{allMedia}|All files (*.*)|*.*",
            _ => $"Media files ({allMedia})|{allMedia}|Images ({imageOnly})|{imageOnly}|All files (*.*)|*.*"
        };

        var dialog = new OpenFileDialog
        {
            Title = title,
            Multiselect = true,
            Filter = filter,
            CheckFileExists = true
        };

        return dialog.ShowDialog() == true ? dialog.FileNames : [];
    }

    public string? PickSaveFile(
        string title,
        string defaultFileName,
        string filter,
        string? initialDirectory = null,
        int filterIndex = 1,
        string? defaultExt = null,
        Window? owner = null)
    {
        var dialog = new SaveFileDialog
        {
            Title = title,
            FileName = defaultFileName,
            Filter = filter,
            FilterIndex = Math.Max(1, filterIndex),
            AddExtension = true,
            OverwritePrompt = true
        };

        if (!string.IsNullOrWhiteSpace(defaultExt))
            dialog.DefaultExt = defaultExt.Trim().TrimStart('.');

        if (!string.IsNullOrWhiteSpace(initialDirectory))
        {
            try
            {
                var fullDir = Path.GetFullPath(initialDirectory);
                if (Directory.Exists(fullDir))
                {
                    dialog.InitialDirectory = fullDir;
                }
                else
                {
                    var parentDir = Path.GetDirectoryName(fullDir);
                    if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
                        dialog.InitialDirectory = parentDir;
                }
            }
            catch
            {
                // Ignore invalid initial directory syntax and let Windows fall back cleanly
            }
        }

        var confirmed = owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return confirmed == true ? dialog.FileName : null;
    }

    public string? PickOpenFile(string title, string filter)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public bool SleepComputer()
    {
        try
        {
            return SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false);
        }
        catch
        {
            return false;
        }
    }

    public bool ShutdownComputer()
    {
        try
        {
            var shutdownExe = Path.Combine(Environment.SystemDirectory, "shutdown.exe");
            if (!File.Exists(shutdownExe))
                return false;

            var psi = new ProcessStartInfo
            {
                FileName = shutdownExe,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("/s");
            psi.ArgumentList.Add("/t");
            psi.ArgumentList.Add("0");
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
