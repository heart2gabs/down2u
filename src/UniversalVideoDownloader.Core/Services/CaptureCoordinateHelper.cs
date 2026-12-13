using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Pure-logic coordinate math for multi-monitor PerMonitorV2 DPI layouts,
/// negative virtual desktop coordinates, monitor layout fingerprinting, and
/// RepeatLastRegion validation.
/// </summary>
public static class CaptureCoordinateHelper
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static CaptureRegion ComputeVirtualDesktopBounds(IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors is null || monitors.Count == 0)
            return new CaptureRegion(0, 0, 1920, 1080);

        var minX = monitors.Min(m => m.PhysicalBounds.X);
        var minY = monitors.Min(m => m.PhysicalBounds.Y);
        var maxRight = monitors.Max(m => m.PhysicalBounds.Right);
        var maxBottom = monitors.Max(m => m.PhysicalBounds.Bottom);
        return new CaptureRegion(minX, minY, Math.Max(1, maxRight - minX), Math.Max(1, maxBottom - minY));
    }

    public static MonitorInfo? FindMonitorAtPhysicalPoint(IReadOnlyList<MonitorInfo> monitors, int physicalX, int physicalY)
    {
        if (monitors is null || monitors.Count == 0)
            return null;

        foreach (var m in monitors)
        {
            if (physicalX >= m.PhysicalBounds.X && physicalX < m.PhysicalBounds.Right &&
                physicalY >= m.PhysicalBounds.Y && physicalY < m.PhysicalBounds.Bottom)
            {
                return m;
            }
        }

        // Nearest monitor fallback
        return monitors
            .OrderBy(m => DistanceSquaredToRect(physicalX, physicalY, m.PhysicalBounds))
            .FirstOrDefault();
    }

    public static (double LogicalX, double LogicalY) PhysicalToLogical(
        int physicalX,
        int physicalY,
        MonitorInfo monitor)
    {
        var sx = monitor.ScaleX > 0 ? monitor.ScaleX : 1.0;
        var sy = monitor.ScaleY > 0 ? monitor.ScaleY : 1.0;
        var localPhysX = physicalX - monitor.PhysicalBounds.X;
        var localPhysY = physicalY - monitor.PhysicalBounds.Y;
        return (localPhysX / sx, localPhysY / sy);
    }

    public static (int PhysicalX, int PhysicalY) LogicalToPhysical(
        double logicalLocalX,
        double logicalLocalY,
        MonitorInfo monitor)
    {
        var sx = monitor.ScaleX > 0 ? monitor.ScaleX : 1.0;
        var sy = monitor.ScaleY > 0 ? monitor.ScaleY : 1.0;
        var px = monitor.PhysicalBounds.X + (int)Math.Round(logicalLocalX * sx);
        var py = monitor.PhysicalBounds.Y + (int)Math.Round(logicalLocalY * sy);
        return (px, py);
    }

    /// <summary>
    /// Converts a selection rectangle drawn on a virtual-desktop WPF canvas (using a uniform window DPI scale)
    /// into exact physical screen pixels, correctly handling negative virtual desktop origins and mixed DPI.
    /// </summary>
    public static CaptureRegion OverlayDipRectToPhysicalRegion(
        double dipX,
        double dipY,
        double dipWidth,
        double dipHeight,
        CaptureRegion virtualBounds,
        double overlayDpiScaleX,
        double overlayDpiScaleY)
    {
        var sx = overlayDpiScaleX > 0 ? overlayDpiScaleX : 1.0;
        var sy = overlayDpiScaleY > 0 ? overlayDpiScaleY : 1.0;

        var physX = virtualBounds.X + (int)Math.Round(dipX * sx);
        var physY = virtualBounds.Y + (int)Math.Round(dipY * sy);
        var physW = Math.Max(1, (int)Math.Round(dipWidth * sx));
        var physH = Math.Max(1, (int)Math.Round(dipHeight * sy));

        var raw = new CaptureRegion(physX, physY, physW, physH).Normalize();
        return raw.Intersect(virtualBounds);
    }

    public static (double DipX, double DipY, double DipWidth, double DipHeight) PhysicalRegionToOverlayDipRect(
        CaptureRegion physicalRegion,
        CaptureRegion virtualBounds,
        double overlayDpiScaleX,
        double overlayDpiScaleY)
    {
        var sx = overlayDpiScaleX > 0 ? overlayDpiScaleX : 1.0;
        var sy = overlayDpiScaleY > 0 ? overlayDpiScaleY : 1.0;
        var norm = physicalRegion.Normalize();
        return (
            (norm.X - virtualBounds.X) / sx,
            (norm.Y - virtualBounds.Y) / sy,
            norm.Width / sx,
            norm.Height / sy);
    }

    /// <summary>
    /// Converts a physical screen region into buffer-relative coordinates for a captured image buffer
    /// spanning <paramref name="bufferScreenRegion"/>.
    /// </summary>
    public static CaptureRegion ToBufferRelativeRegion(CaptureRegion targetPhysical, CaptureRegion bufferScreenRegion)
    {
        var clipped = targetPhysical.Normalize().Intersect(bufferScreenRegion.Normalize());
        if (clipped.IsEmpty)
            return new CaptureRegion(0, 0, 0, 0);

        return new CaptureRegion(
            clipped.X - bufferScreenRegion.X,
            clipped.Y - bufferScreenRegion.Y,
            clipped.Width,
            clipped.Height);
    }

    /// <summary>
    /// Builds a deterministic fingerprint of monitor positions, sizes, DPI scales, and rotations.
    /// Changes whenever monitors are added/removed, repositioned, rotated, or DPI-rescaled.
    /// </summary>
    public static string ComputeMonitorLayoutFingerprint(IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors is null || monitors.Count == 0)
            return "empty";

        var sb = new StringBuilder();
        foreach (var m in monitors
                     .OrderBy(x => x.PhysicalBounds.X)
                     .ThenBy(x => x.PhysicalBounds.Y)
                     .ThenBy(x => x.DeviceName, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "{0}:{1},{2},{3}x{4}@{5:F0}x{6:F0}:r{7}|",
                m.DeviceName,
                m.PhysicalBounds.X,
                m.PhysicalBounds.Y,
                m.PhysicalBounds.Width,
                m.PhysicalBounds.Height,
                m.DpiX,
                m.DpiY,
                m.OrientationDegrees);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash[..12]).ToLowerInvariant();
    }

    public static SavedCaptureRegion CreateSavedRegion(CaptureRegion region, IReadOnlyList<MonitorInfo> monitors)
    {
        return new SavedCaptureRegion
        {
            Region = region.Normalize(),
            MonitorLayoutFingerprint = ComputeMonitorLayoutFingerprint(monitors),
            VirtualDesktopBounds = ComputeVirtualDesktopBounds(monitors),
            SavedAtUtc = DateTime.UtcNow
        };
    }

    public static string SerializeSavedRegion(SavedCaptureRegion saved) =>
        JsonSerializer.Serialize(saved, JsonOptions);

    public static SavedCaptureRegion? DeserializeSavedRegion(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<SavedCaptureRegion>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Validates whether a previously saved region can be safely repeated under the current
    /// monitor layout and DPI configuration. Returns false if monitors changed, DPI changed,
    /// or the region falls outside the current virtual desktop.
    /// </summary>
    public static bool CanRepeatRegion(
        SavedCaptureRegion? saved,
        IReadOnlyList<MonitorInfo> currentMonitors,
        out CaptureRegion validRegion)
    {
        validRegion = new CaptureRegion(0, 0, 0, 0);
        if (saved is null || saved.Region.IsEmpty || currentMonitors is null || currentMonitors.Count == 0)
            return false;

        var currentFingerprint = ComputeMonitorLayoutFingerprint(currentMonitors);
        if (!string.Equals(saved.MonitorLayoutFingerprint, currentFingerprint, StringComparison.Ordinal))
            return false;

        var virtualBounds = ComputeVirtualDesktopBounds(currentMonitors);
        var norm = saved.Region.Normalize();
        if (norm.Width < 4 || norm.Height < 4)
            return false;

        // Require the entire saved region to still lie inside the current virtual desktop
        var clipped = norm.Intersect(virtualBounds);
        if (clipped.Width != norm.Width || clipped.Height != norm.Height)
            return false;

        // Also ensure at least one actual monitor contains the center of the region (handles L-shaped monitor gaps)
        var centerX = norm.X + norm.Width / 2;
        var centerY = norm.Y + norm.Height / 2;
        var intersectsRealMonitor = currentMonitors.Any(m => !norm.Intersect(m.PhysicalBounds).IsEmpty) &&
                                    currentMonitors.Any(m =>
                                        centerX >= m.PhysicalBounds.X && centerX < m.PhysicalBounds.Right &&
                                        centerY >= m.PhysicalBounds.Y && centerY < m.PhysicalBounds.Bottom);
        if (!intersectsRealMonitor)
            return false;

        validRegion = norm;
        return true;
    }

    public static WindowCaptureTarget? FindWindowAtPoint(
        IReadOnlyList<WindowCaptureTarget> zOrderedWindows,
        int physicalX,
        int physicalY)
    {
        if (zOrderedWindows is null || zOrderedWindows.Count == 0)
            return null;

        foreach (var w in zOrderedWindows)
        {
            var b = w.PhysicalBounds;
            if (!b.IsEmpty &&
                physicalX >= b.X && physicalX < b.Right &&
                physicalY >= b.Y && physicalY < b.Bottom)
            {
                return w;
            }
        }

        return null;
    }

    private static long DistanceSquaredToRect(int x, int y, CaptureRegion r)
    {
        var dx = x < r.X ? r.X - x : (x > r.Right ? x - r.Right : 0);
        var dy = y < r.Y ? r.Y - y : (y > r.Bottom ? y - r.Bottom : 0);
        return (long)dx * dx + (long)dy * dy;
    }
}
