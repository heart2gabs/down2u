using System.Runtime.InteropServices;
using UniversalVideoDownloader.Core.Interfaces;

namespace UniversalVideoDownloader.Infrastructure.Media;

/// <summary>
/// Moves files safely to the Windows Recycle Bin using Win32 SHFileOperationW (FO_DELETE + FOF_ALLOWUNDO).
/// Never performs silent permanent deletion.
/// </summary>
public sealed class WindowsRecycleBinService : IRecycleBinService
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT lpFileOp);

    public bool MoveToRecycleBin(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
            if (!File.Exists(fullPath))
                return false;
        }
        catch
        {
            return false;
        }

        // pFrom MUST be double-null-terminated per Win32 SHFILEOPSTRUCT specification
        var op = new SHFILEOPSTRUCT
        {
            hwnd = IntPtr.Zero,
            wFunc = FO_DELETE,
            pFrom = fullPath + "\0\0",
            pTo = null,
            fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT)
        };

        var result = SHFileOperationW(ref op);
        return result == 0 && !op.fAnyOperationsAborted && !File.Exists(fullPath);
    }
}
