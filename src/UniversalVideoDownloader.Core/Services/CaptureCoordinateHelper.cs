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

    /// <summary>
    /// Selects the physical monitor that best hosts floating overlay UI anchored to
    /// <paramref name="region"/> — preferring the monitor with the largest intersection area
    /// (falling back to the nearest monitor to the region's center).
    /// </summary>
    public static MonitorInfo? FindPrimaryMonitorForRegion(IReadOnlyList<MonitorInfo> monitors, CaptureRegion region)
    {
        if (monitors is null || monitors.Count == 0)
            return null;

        var norm = region.Normalize();
        var centerX = norm.X + norm.Width / 2;
        var centerY = norm.Y + norm.Height / 2;

        MonitorInfo? best = null;
        long bestArea = -1;
        long bestDist = long.MaxValue;

        foreach (var m in monitors)
        {
            var inter = norm.Intersect(m.PhysicalBounds);
            var area = inter.IsEmpty ? 0L : (long)inter.Width * inter.Height;
            var dist = DistanceSquaredToRect(centerX, centerY, m.PhysicalBounds);

            if (area > bestArea ||
                (area == bestArea && best is not null && m.IsPrimary && !best.IsPrimary) ||
                (area == bestArea && (best is null || m.IsPrimary == best.IsPrimary) && dist < bestDist))
            {
                best = m;
                bestArea = area;
                bestDist = dist;
            }
        }

        return best ?? FindMonitorAtPhysicalPoint(monitors, centerX, centerY);
    }

    /// <summary>
    /// Computes a guaranteed-visible floating toolbar position strictly inside the active
    /// monitor (or editor viewport) container, preventing the toolbar from landing in dead
    /// multi-monitor virtual-desktop voids or off-screen when capturing fullscreen.
    /// Placement priority: below selection → above selection → docked inside near the bottom
    /// (above the taskbar work area when space allows).
    /// </summary>
    public static (double Left, double Top) ComputeFloatingToolbarPlacement(
        double selectionLeft,
        double selectionTop,
        double selectionWidth,
        double selectionHeight,
        double toolbarWidth,
        double toolbarHeight,
        double containerLeft,
        double containerTop,
        double containerWidth,
        double containerHeight,
        double workAreaBottom,
        double margin = 12.0,
        double gap = 10.0)
    {
        var cW = Math.Max(1.0, containerWidth);
        var cH = Math.Max(1.0, containerHeight);
        var cRight = containerLeft + cW;
        var cBottom = containerTop + cH;

        var barW = Math.Max(1.0, toolbarWidth);
        var barH = Math.Max(1.0, toolbarHeight);

        var minLeft = containerLeft + margin;
        var maxLeft = Math.Max(minLeft, cRight - barW - margin);
        var minTop = containerTop + margin;
        var maxTop = Math.Max(minTop, cBottom - barH - margin);

        var selRight = selectionLeft + Math.Max(0.0, selectionWidth);
        var selBottom = selectionTop + Math.Max(0.0, selectionHeight);

        var aLeft = Math.Max(selectionLeft, containerLeft);
        var aTop = Math.Max(selectionTop, containerTop);
        var aRight = Math.Min(selRight, cRight);
        var aBottom = Math.Min(selBottom, cBottom);
        if (aRight <= aLeft || aBottom <= aTop)
        {
            aLeft = containerLeft;
            aTop = containerTop;
            aRight = cRight;
            aBottom = cBottom;
        }

        // 1. Prefer directly below the selection if it fits cleanly inside this monitor
        var belowTop = aBottom + gap;
        if (belowTop + barH <= cBottom - margin)
        {
            var left = Math.Clamp(aLeft, minLeft, maxLeft);
            return (left, Math.Clamp(belowTop, minTop, maxTop));
        }

        // 2. Otherwise try directly above the selection if it fits inside this monitor
        var aboveTop = aTop - barH - gap;
        if (aboveTop >= containerTop + margin)
        {
            var left = Math.Clamp(aLeft, minLeft, maxLeft);
            return (left, Math.Clamp(aboveTop, minTop, maxTop));
        }

        // 3. Fullscreen or tall selection: dock inside near the bottom-center (clearing the taskbar when possible)
        var effectiveWorkBottom = Math.Clamp(workAreaBottom, containerTop, cBottom);
        var preferredBottom = (Math.Min(aBottom, effectiveWorkBottom) - aTop >= barH + margin * 2)
            ? Math.Min(aBottom, effectiveWorkBottom)
            : aBottom;

        var insideTop = preferredBottom - barH - Math.Max(margin, 16.0);
        var centeredLeft = aLeft + (aRight - aLeft - barW) / 2.0;

        return (
            Math.Clamp(centeredLeft, minLeft, maxLeft),
            Math.Clamp(insideTop, minTop, maxTop));
    }

    /// <summary>
    /// Computes a guaranteed-visible position for the live selection dimensions badge strictly
    /// within the active monitor (or editor viewport) bounds.
    /// </summary>
    public static (double Left, double Top) ComputeDimensionsBadgePlacement(
        double selectionLeft,
        double selectionTop,
        double badgeWidth,
        double badgeHeight,
        double containerLeft,
        double containerTop,
        double containerWidth,
        double containerHeight,
        double margin = 8.0)
    {
        var cRight = containerLeft + Math.Max(1.0, containerWidth);
        var cBottom = containerTop + Math.Max(1.0, containerHeight);
        var bw = Math.Max(1.0, badgeWidth);
        var bh = Math.Max(1.0, badgeHeight);

        var minLeft = containerLeft + margin;
        var maxLeft = Math.Max(minLeft, cRight - bw - margin);
        var minTop = containerTop + margin;
        var maxTop = Math.Max(minTop, cBottom - bh - margin);

        var anchorLeft = Math.Max(selectionLeft, containerLeft);
        var anchorTop = Math.Max(selectionTop, containerTop);

        var top = anchorTop - bh - 6.0;
        if (top < minTop)
            top = anchorTop + margin;

        return (
            Math.Clamp(anchorLeft, minLeft, maxLeft),
            Math.Clamp(top, minTop, maxTop));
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
