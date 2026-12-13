namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Pure decision policy for registering or removing the per-user <c>down2u://</c> URI protocol handler.
/// Prevents portable builds from hijacking an existing installed copy's protocol ownership (BUG-033).
/// </summary>
public static class UriProtocolRegistrationPolicy
{
    public static string? TryExtractExecutablePath(string? shellCommandValue)
    {
        if (string.IsNullOrWhiteSpace(shellCommandValue))
            return null;

        var trimmed = shellCommandValue.Trim();
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
                return trimmed[1..endQuote].Trim();
            return null;
        }

        // Unquoted command: handle paths ending with .exe even if directories contain spaces
        var exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
            return trimmed[..(exeIdx + 4)].Trim();

        var firstSpace = trimmed.IndexOf(' ');
        return firstSpace > 0 ? trimmed[..firstSpace].Trim() : trimmed;
    }

    /// <summary>
    /// Decides whether the current process should write <c>HKCU\Software\Classes\down2u</c>.
    /// Installed builds claim/refresh the registration; portable builds preserve any existing valid
    /// HKCU or HKLM owner unless the user explicitly requested reassignment.
    /// </summary>
    public static bool ShouldWritePerUserRegistration(
        bool isPortableMode,
        string? currentExecutablePath,
        string? existingHkcuCommand,
        string? existingHklmCommand,
        Func<string, bool> fileExists,
        bool explicitUserOptIn = false)
    {
        if (string.IsNullOrWhiteSpace(currentExecutablePath))
            return false;

        if (!isPortableMode)
        {
            // If a per-machine HKLM registration already points to this exact installed executable and
            // there is no overriding HKCU registration, no HKCU shadow write is needed.
            var hklmExe = TryExtractExecutablePath(existingHklmCommand);
            var hkcuExe = TryExtractExecutablePath(existingHkcuCommand);
            if (string.IsNullOrWhiteSpace(hkcuExe) &&
                !string.IsNullOrWhiteSpace(hklmExe) &&
                PathsEqual(hklmExe, currentExecutablePath) &&
                fileExists(hklmExe))
            {
                return false;
            }

            return true;
        }

        // Portable mode: never overwrite an active registration owned by another existing copy unless opted in.
        if (explicitUserOptIn)
            return true;

        var existingHkcuExe = TryExtractExecutablePath(existingHkcuCommand);
        if (!string.IsNullOrWhiteSpace(existingHkcuExe) &&
            !PathsEqual(existingHkcuExe, currentExecutablePath) &&
            fileExists(existingHkcuExe))
        {
            return false;
        }

        var existingHklmExe = TryExtractExecutablePath(existingHklmCommand);
        if (!string.IsNullOrWhiteSpace(existingHklmExe) &&
            !PathsEqual(existingHklmExe, currentExecutablePath) &&
            fileExists(existingHklmExe))
        {
            return false;
        }

        // Also avoid rewriting if HKCU already points to this exact portable copy
        if (!string.IsNullOrWhiteSpace(existingHkcuExe) &&
            PathsEqual(existingHkcuExe, currentExecutablePath))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Checks ownership before removing a per-user protocol registration so uninstalling or cleaning up
    /// one copy never removes another valid copy's protocol handler.
    /// </summary>
    public static bool ShouldRemovePerUserRegistration(
        string? currentExecutablePath,
        string? existingHkcuCommand)
    {
        if (string.IsNullOrWhiteSpace(currentExecutablePath))
            return false;

        var existingExe = TryExtractExecutablePath(existingHkcuCommand);
        return !string.IsNullOrWhiteSpace(existingExe) && PathsEqual(existingExe, currentExecutablePath);
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            var fullLeft = Path.GetFullPath(left).TrimEnd('\\', '/');
            var fullRight = Path.GetFullPath(right).TrimEnd('\\', '/');
            return string.Equals(fullLeft, fullRight, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
