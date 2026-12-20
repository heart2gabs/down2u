using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace UniversalVideoDownloader.Infrastructure.Capture;

/// <summary>
/// Native Windows 10 2004+ / Windows 11 screen capture service powered by
/// <c>Windows.Graphics.Capture</c> (with automatic HDR → SDR tone-mapping and DWM extended frame bounds)
/// plus deterministic GDI / <c>PrintWindow(PW_RENDERFULLCONTENT)</c> fallback for multi-monitor
/// negative-coordinate virtual desktops and headless/RDP environments.
/// </summary>
public sealed class WindowsGraphicsCaptureService : IScreenCaptureService
{
    private readonly IDiagnosticsLogger _logger;

    public WindowsGraphicsCaptureService(IDiagnosticsLogger logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var list = new List<MonitorInfo>();
        var idx = 0;

        NativeCaptureInterop.EnumDisplayMonitors(
            IntPtr.Zero,
            IntPtr.Zero,
            (IntPtr hMonitor, IntPtr _, ref NativeCaptureInterop.RECT _, IntPtr _) =>
            {
                idx++;
                var mi = new NativeCaptureInterop.MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf<NativeCaptureInterop.MONITORINFOEX>()
                };

                if (!NativeCaptureInterop.GetMonitorInfoW(hMonitor, ref mi))
                    return true;

                uint dpiX = 96, dpiY = 96;
                try
                {
                    if (NativeCaptureInterop.GetDpiForMonitor(hMonitor, NativeCaptureInterop.MDT_EFFECTIVE_DPI, out var dx, out var dy) == 0)
                    {
                        dpiX = dx;
                        dpiY = dy;
                    }
                }
                catch
                {
                    // Fallback to 96 DPI
                }

                var refreshHz = 60;
                var orientationDeg = 0;
                try
                {
                    var dm = new NativeCaptureInterop.DEVMODE
                    {
                        dmSize = (short)Marshal.SizeOf<NativeCaptureInterop.DEVMODE>()
                    };
                    if (NativeCaptureInterop.EnumDisplaySettingsW(mi.szDevice, NativeCaptureInterop.ENUM_CURRENT_SETTINGS, ref dm))
                    {
                        if (dm.dmDisplayFrequency > 1)
                            refreshHz = dm.dmDisplayFrequency;
                        orientationDeg = dm.dmDisplayOrientation switch
                        {
                            1 => 90,
                            2 => 180,
                            3 => 270,
                            _ => 0
                        };
                    }
                }
                catch
                {
                    // Keep defaults
                }

                var isPrimary = (mi.dwFlags & NativeCaptureInterop.MONITORINFOF_PRIMARY) != 0;
                list.Add(new MonitorInfo
                {
                    DeviceName = mi.szDevice ?? $"DISPLAY{idx}",
                    FriendlyName = $"Display {idx}{(isPrimary ? " (Primary)" : string.Empty)}",
                    Handle = hMonitor.ToInt64(),
                    PhysicalBounds = new CaptureRegion(
                        mi.rcMonitor.Left,
                        mi.rcMonitor.Top,
                        Math.Max(1, mi.rcMonitor.Width),
                        Math.Max(1, mi.rcMonitor.Height)),
                    WorkArea = new CaptureRegion(
                        mi.rcWork.Left,
                        mi.rcWork.Top,
                        Math.Max(1, mi.rcWork.Width),
                        Math.Max(1, mi.rcWork.Height)),
                    DpiX = dpiX,
                    DpiY = dpiY,
                    RefreshRateHz = refreshHz,
                    OrientationDegrees = orientationDeg,
                    IsPrimary = isPrimary
                });

                return true;
            },
            IntPtr.Zero);

        if (list.Count == 0)
        {
            var vBounds = GetVirtualDesktopBounds();
            list.Add(new MonitorInfo
            {
                DeviceName = "DISPLAY1",
                FriendlyName = "Display 1 (Primary)",
                PhysicalBounds = vBounds,
                WorkArea = vBounds,
                DpiX = 96,
                DpiY = 96,
                RefreshRateHz = 60,
                IsPrimary = true
            });
        }

        return list;
    }

    public CaptureRegion GetVirtualDesktopBounds()
    {
        var x = NativeCaptureInterop.GetSystemMetrics(NativeCaptureInterop.SM_XVIRTUALSCREEN);
        var y = NativeCaptureInterop.GetSystemMetrics(NativeCaptureInterop.SM_YVIRTUALSCREEN);
        var w = NativeCaptureInterop.GetSystemMetrics(NativeCaptureInterop.SM_CXVIRTUALSCREEN);
        var h = NativeCaptureInterop.GetSystemMetrics(NativeCaptureInterop.SM_CYVIRTUALSCREEN);
        return w > 0 && h > 0
            ? new CaptureRegion(x, y, w, h)
            : new CaptureRegion(0, 0, 1920, 1080);
    }

    public IReadOnlyList<WindowCaptureTarget> EnumerateVisibleWindows(int? excludeProcessId = null)
    {
        var excludePid = excludeProcessId ?? Environment.ProcessId;
        var results = new List<WindowCaptureTarget>();
        var virtualBounds = GetVirtualDesktopBounds();

        NativeCaptureInterop.EnumWindows((hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero ||
                !NativeCaptureInterop.IsWindowVisible(hwnd) ||
                NativeCaptureInterop.IsIconic(hwnd))
            {
                return true;
            }

            NativeCaptureInterop.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || (int)pid == excludePid)
                return true;

            // Skip cloaked UWP / background virtual-desktop windows
            if (NativeCaptureInterop.DwmGetWindowAttribute(hwnd, NativeCaptureInterop.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 &&
                cloaked != 0)
            {
                return true;
            }

            var bounds = GetAccurateWindowBounds(hwnd);
            if (bounds.Width < 24 || bounds.Height < 24)
                return true;

            var clipped = bounds.Intersect(virtualBounds);
            if (clipped.Width < 20 || clipped.Height < 20)
                return true;

            var titleLen = NativeCaptureInterop.GetWindowTextLengthW(hwnd);
            if (titleLen <= 0)
                return true;

            var sb = new StringBuilder(Math.Min(titleLen + 1, 260));
            _ = NativeCaptureInterop.GetWindowTextW(hwnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title) || title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase))
                return true;

            var isProtected = NativeCaptureInterop.GetWindowDisplayAffinity(hwnd, out var affinity) &&
                              affinity != NativeCaptureInterop.WDA_NONE;

            var procName = string.Empty;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch
            {
                // Ignore restricted/elevated process name lookup
            }

            results.Add(new WindowCaptureTarget
            {
                Handle = hwnd.ToInt64(),
                Title = title,
                ProcessName = procName,
                ProcessId = (int)pid,
                PhysicalBounds = clipped,
                IsProtected = isProtected
            });

            return true;
        }, IntPtr.Zero);

        return results;
    }

    public WindowCaptureTarget? GetForegroundWindowTarget(int? excludeProcessId = null)
    {
        var fg = NativeCaptureInterop.GetForegroundWindow();
        if (fg == IntPtr.Zero || !NativeCaptureInterop.IsWindow(fg) || NativeCaptureInterop.IsIconic(fg))
            return null;

        var excludePid = excludeProcessId ?? Environment.ProcessId;
        NativeCaptureInterop.GetWindowThreadProcessId(fg, out var pid);
        if ((int)pid == excludePid)
            return EnumerateVisibleWindows(excludePid).FirstOrDefault();

        var bounds = GetAccurateWindowBounds(fg);
        if (bounds.IsEmpty)
            return null;

        var titleLen = NativeCaptureInterop.GetWindowTextLengthW(fg);
        var sb = new StringBuilder(Math.Clamp(titleLen + 1, 1, 260));
        if (titleLen > 0)
            _ = NativeCaptureInterop.GetWindowTextW(fg, sb, sb.Capacity);

        var isProtected = NativeCaptureInterop.GetWindowDisplayAffinity(fg, out var affinity) &&
                          affinity != NativeCaptureInterop.WDA_NONE;

        return new WindowCaptureTarget
        {
            Handle = fg.ToInt64(),
            Title = sb.ToString().Trim(),
            ProcessId = (int)pid,
            PhysicalBounds = bounds,
            IsProtected = isProtected
        };
    }

    public Task<CaptureOperationResult> CaptureVirtualDesktopAsync(CancellationToken cancellationToken = default)
    {
        var bounds = GetVirtualDesktopBounds();
        return CaptureRegionAsync(bounds, cancellationToken);
    }

    public async Task<CaptureOperationResult> CaptureMonitorAsync(MonitorInfo monitor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        cancellationToken.ThrowIfCancellationRequested();

        // Try native Windows.Graphics.Capture first (automatic HDR -> SDR + WDA_EXCLUDEFROMCAPTURE)
        if (monitor.Handle != 0 && GraphicsCaptureSession.IsSupported())
        {
            var wgc = await TryCaptureItemViaWgcAsync(
                new IntPtr(monitor.Handle),
                isMonitor: true,
                monitor.PhysicalBounds,
                cancellationToken).ConfigureAwait(false);
            if (wgc is not null)
                return new CaptureOperationResult(true, wgc);
        }

        return await CaptureRegionAsync(monitor.PhysicalBounds, cancellationToken).ConfigureAwait(false);
    }

    public Task<CaptureOperationResult> CaptureRegionAsync(CaptureRegion region, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var virtualBounds = GetVirtualDesktopBounds();
            var target = region.Normalize().Intersect(virtualBounds);
            if (target.IsEmpty)
                return new CaptureOperationResult(false, ErrorResourceKey: "Capture_ErrorInvalidRegion");

            // If region fits inside a single monitor and WGC is supported, try WGC for HDR-safe capture first
            var monitors = GetMonitors();
            var singleMonitor = monitors.FirstOrDefault(m =>
                target.X >= m.PhysicalBounds.X && target.Right <= m.PhysicalBounds.Right &&
                target.Y >= m.PhysicalBounds.Y && target.Bottom <= m.PhysicalBounds.Bottom);

            if (singleMonitor is not null && singleMonitor.Handle != 0 && GraphicsCaptureSession.IsSupported())
            {
                var wgcFull = TryCaptureItemViaWgcAsync(
                    new IntPtr(singleMonitor.Handle),
                    isMonitor: true,
                    singleMonitor.PhysicalBounds,
                    cancellationToken).GetAwaiter().GetResult();
                if (wgcFull is not null)
                {
                    var rel = CaptureCoordinateHelper.ToBufferRelativeRegion(target, singleMonitor.PhysicalBounds);
                    var cropped = CropBuffer(wgcFull, rel, target);
                    if (cropped is not null)
                        return new CaptureOperationResult(true, cropped);
                }
            }

            // Multi-monitor or fallback atomic GDI desktop snapshot
            var gdi = CaptureRegionWithGdi(target, includeCursor: false);
            return gdi is not null
                ? new CaptureOperationResult(true, gdi)
                : new CaptureOperationResult(false, ErrorResourceKey: "Capture_ErrorCaptureFailed");
        }, cancellationToken);
    }

    public async Task<CaptureOperationResult> CaptureWindowAsync(long windowHandle, CancellationToken cancellationToken = default)
    {
        var hwnd = new IntPtr(windowHandle);
        if (hwnd == IntPtr.Zero || !NativeCaptureInterop.IsWindow(hwnd))
            return new CaptureOperationResult(false, ErrorResourceKey: "Capture_ErrorWindowUnavailable");

        if (NativeCaptureInterop.GetWindowDisplayAffinity(hwnd, out var affinity) &&
            affinity != NativeCaptureInterop.WDA_NONE)
        {
            return new CaptureOperationResult(
                false,
                ErrorResourceKey: "Capture_ErrorProtectedContent",
                IsProtectedContent: true);
        }

        var bounds = GetAccurateWindowBounds(hwnd);
        if (bounds.IsEmpty)
            return new CaptureOperationResult(false, ErrorResourceKey: "Capture_ErrorWindowUnavailable");

        // 1. Primary path: Windows.Graphics.Capture for window (captures DirectX/UWP/HDR accurately)
        if (GraphicsCaptureSession.IsSupported())
        {
            var wgc = await TryCaptureItemViaWgcAsync(hwnd, isMonitor: false, bounds, cancellationToken).ConfigureAwait(false);
            if (wgc is not null)
                return new CaptureOperationResult(true, wgc);
        }

        // 2. Fallback: PrintWindow(PW_RENDERFULLCONTENT)
        var pw = await Task.Run(() => CaptureWindowWithPrintWindow(hwnd, bounds), cancellationToken).ConfigureAwait(false);
        if (pw is not null)
            return new CaptureOperationResult(true, pw);

        // 3. Final fallback: screen region capture of DWM extended bounds
        return await CaptureRegionAsync(bounds, cancellationToken).ConfigureAwait(false);
    }

    public ColorSample? SamplePixelColor(int physicalX, int physicalY)
    {
        var screenDc = NativeCaptureInterop.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return null;

        try
        {
            using var surface = new NativeCaptureInterop.SafeBgraDibSurface(screenDc, 1, 1);
            if (!NativeCaptureInterop.BitBlt(
                    surface.MemoryDc, 0, 0, 1, 1,
                    screenDc, physicalX, physicalY,
                    NativeCaptureInterop.SRCCOPY))
            {
                return null;
            }

            var bgra = surface.CopyPixels();
            return ColorConverterHelper.FromRgb(bgra[2], bgra[1], bgra[0]);
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeCaptureInterop.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public static CaptureImageBuffer? CropBuffer(
        CaptureImageBuffer source,
        CaptureRegion relativeRegion,
        CaptureRegion? newScreenRegion = null)
    {
        if (source is null || source.BgraPixels.Length == 0)
            return null;

        var srcBounds = new CaptureRegion(0, 0, source.Width, source.Height);
        var crop = relativeRegion.Normalize().Intersect(srcBounds);
        if (crop.IsEmpty)
            return null;

        if (crop.X == 0 && crop.Y == 0 && crop.Width == source.Width && crop.Height == source.Height)
            return source;

        var dstStride = crop.Width * 4;
        var dst = new byte[dstStride * crop.Height];

        for (var row = 0; row < crop.Height; row++)
        {
            var srcOffset = ((crop.Y + row) * source.Stride) + (crop.X * 4);
            var dstOffset = row * dstStride;
            Buffer.BlockCopy(source.BgraPixels, srcOffset, dst, dstOffset, dstStride);
        }

        var screenRect = newScreenRegion ?? new CaptureRegion(
            source.ScreenRegion.X + crop.X,
            source.ScreenRegion.Y + crop.Y,
            crop.Width,
            crop.Height);

        return new CaptureImageBuffer
        {
            Width = crop.Width,
            Height = crop.Height,
            Stride = dstStride,
            BgraPixels = dst,
            ScreenRegion = screenRect,
            BackendUsed = source.BackendUsed
        };
    }

    internal static CaptureImageBuffer? CaptureRegionWithGdi(CaptureRegion physicalRegion, bool includeCursor)
    {
        var norm = physicalRegion.Normalize();
        if (norm.IsEmpty)
            return null;

        var screenDc = NativeCaptureInterop.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return null;

        try
        {
            using var surface = new NativeCaptureInterop.SafeBgraDibSurface(screenDc, norm.Width, norm.Height);
            var ok = NativeCaptureInterop.BitBlt(
                surface.MemoryDc,
                0,
                0,
                norm.Width,
                norm.Height,
                screenDc,
                norm.X,
                norm.Y,
                NativeCaptureInterop.SRCCOPY);

            if (!ok)
                return null;

            if (includeCursor)
            {
                DrawCursorOntoDc(surface.MemoryDc, norm.X, norm.Y);
            }

            var pixels = surface.CopyPixels();
            // Ensure alpha channel is 255 (GDI BitBlt can leave alpha=0 for some surfaces)
            ForceOpaqueAlpha(pixels);

            return new CaptureImageBuffer
            {
                Width = norm.Width,
                Height = norm.Height,
                Stride = surface.Stride,
                BgraPixels = pixels,
                ScreenRegion = norm,
                BackendUsed = "GDI"
            };
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeCaptureInterop.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    internal static bool CaptureRegionIntoSurface(
        NativeCaptureInterop.SafeBgraDibSurface surface,
        CaptureRegion physicalRegion,
        bool includeCursor,
        byte[] destinationBuffer)
    {
        var screenDc = NativeCaptureInterop.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return false;

        try
        {
            var ok = NativeCaptureInterop.BitBlt(
                surface.MemoryDc,
                0,
                0,
                surface.Width,
                surface.Height,
                screenDc,
                physicalRegion.X,
                physicalRegion.Y,
                NativeCaptureInterop.SRCCOPY);

            if (!ok)
                return false;

            if (includeCursor)
            {
                DrawCursorOntoDc(surface.MemoryDc, physicalRegion.X, physicalRegion.Y);
            }

            surface.CopyPixelsInto(destinationBuffer);
            ForceOpaqueAlpha(destinationBuffer);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            NativeCaptureInterop.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void DrawCursorOntoDc(IntPtr targetDc, int originX, int originY)
    {
        try
        {
            var ci = new NativeCaptureInterop.CURSORINFO
            {
                cbSize = Marshal.SizeOf<NativeCaptureInterop.CURSORINFO>()
            };
            if (!NativeCaptureInterop.GetCursorInfo(ref ci) ||
                (ci.flags & NativeCaptureInterop.CURSOR_SHOWING) == 0 ||
                ci.hCursor == IntPtr.Zero)
            {
                return;
            }

            var hotX = 0;
            var hotY = 0;
            if (NativeCaptureInterop.GetIconInfo(ci.hCursor, out var iconInfo))
            {
                hotX = iconInfo.xHotspot;
                hotY = iconInfo.yHotspot;
                if (iconInfo.hbmMask != IntPtr.Zero) NativeCaptureInterop.DeleteObject(iconInfo.hbmMask);
                if (iconInfo.hbmColor != IntPtr.Zero) NativeCaptureInterop.DeleteObject(iconInfo.hbmColor);
            }

            NativeCaptureInterop.DrawIconEx(
                targetDc,
                ci.ptScreenPos.X - originX - hotX,
                ci.ptScreenPos.Y - originY - hotY,
                ci.hCursor,
                0,
                0,
                0,
                IntPtr.Zero,
                NativeCaptureInterop.DI_NORMAL);
        }
        catch
        {
            // Cursor overlay is best-effort
        }
    }

    private static CaptureImageBuffer? CaptureWindowWithPrintWindow(IntPtr hwnd, CaptureRegion bounds)
    {
        var screenDc = NativeCaptureInterop.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return null;

        try
        {
            using var surface = new NativeCaptureInterop.SafeBgraDibSurface(screenDc, bounds.Width, bounds.Height);
            var ok = NativeCaptureInterop.PrintWindow(hwnd, surface.MemoryDc, NativeCaptureInterop.PW_RENDERFULLCONTENT);
            if (!ok)
                return null;

            var pixels = surface.CopyPixels();
            ForceOpaqueAlpha(pixels);

            return new CaptureImageBuffer
            {
                Width = bounds.Width,
                Height = bounds.Height,
                Stride = surface.Stride,
                BgraPixels = pixels,
                ScreenRegion = bounds,
                BackendUsed = "PrintWindow"
            };
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeCaptureInterop.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    internal static CaptureRegion GetAccurateWindowBounds(IntPtr hwnd)
    {
        // DWMWA_EXTENDED_FRAME_BOUNDS removes the invisible Windows 10/11 resize shadow margin
        if (NativeCaptureInterop.DwmGetWindowAttribute(
                hwnd,
                NativeCaptureInterop.DWMWA_EXTENDED_FRAME_BOUNDS,
                out NativeCaptureInterop.RECT dwmRect,
                Marshal.SizeOf<NativeCaptureInterop.RECT>()) == 0 &&
            dwmRect.Width > 0 && dwmRect.Height > 0)
        {
            return new CaptureRegion(dwmRect.Left, dwmRect.Top, dwmRect.Width, dwmRect.Height);
        }

        if (NativeCaptureInterop.GetWindowRect(hwnd, out var rect) && rect.Width > 0 && rect.Height > 0)
            return new CaptureRegion(rect.Left, rect.Top, rect.Width, rect.Height);

        return new CaptureRegion(0, 0, 0, 0);
    }

    private static void ForceOpaqueAlpha(byte[] bgra)
    {
        for (var i = 3; i < bgra.Length; i += 4)
            bgra[i] = 255;
    }

    // ==================== WINDOWS.GRAPHICS.CAPTURE (WGC + DIRECT3D 11) ====================

    private async Task<CaptureImageBuffer?> TryCaptureItemViaWgcAsync(
        IntPtr handle,
        bool isMonitor,
        CaptureRegion screenRegion,
        CancellationToken cancellationToken)
    {
        IntPtr d3dDevicePtr = IntPtr.Zero;
        IntPtr d3dContextPtr = IntPtr.Zero;
        IntPtr dxgiDevicePtr = IntPtr.Zero;
        IDirect3DDevice? winrtDevice = null;
        Direct3D11CaptureFramePool? framePool = null;
        GraphicsCaptureSession? session = null;

        try
        {
            var item = CreateGraphicsCaptureItem(handle, isMonitor);
            if (item is null || item.Size.Width <= 0 || item.Size.Height <= 0)
                return null;

            // Create D3D11 BGRA-capable device
            var hr = D3D11CreateDevice(
                IntPtr.Zero,
                D3D_DRIVER_TYPE_HARDWARE,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                IntPtr.Zero,
                0,
                D3D11_SDK_VERSION,
                out d3dDevicePtr,
                out _,
                out d3dContextPtr);

            if (hr < 0 || d3dDevicePtr == IntPtr.Zero)
            {
                hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    D3D_DRIVER_TYPE_WARP,
                    IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    IntPtr.Zero,
                    0,
                    D3D11_SDK_VERSION,
                    out d3dDevicePtr,
                    out _,
                    out d3dContextPtr);
            }

            if (hr < 0 || d3dDevicePtr == IntPtr.Zero || d3dContextPtr == IntPtr.Zero)
                return null;

            var iidDxgiDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            if (Marshal.QueryInterface(d3dDevicePtr, in iidDxgiDevice, out dxgiDevicePtr) < 0 || dxgiDevicePtr == IntPtr.Zero)
                return null;

            if (CreateDirect3D11DeviceFromDXGIDevice(dxgiDevicePtr, out var inspectablePtr) < 0 || inspectablePtr == IntPtr.Zero)
                return null;

            try
            {
                winrtDevice = MarshalInspectable<IDirect3DDevice>.FromAbi(inspectablePtr);
            }
            finally
            {
                Marshal.Release(inspectablePtr);
            }

            var tcs = new TaskCompletionSource<CaptureImageBuffer?>(TaskCreationOptions.RunContinuationsAsynchronously);
            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                1,
                item.Size);

            framePool.FrameArrived += (sender, _) =>
            {
                try
                {
                    using var frame = sender.TryGetNextFrame();
                    if (frame is null)
                        return;

                    var extracted = CopyD3D11SurfaceToBuffer(d3dDevicePtr, d3dContextPtr, frame.Surface, screenRegion);
                    tcs.TrySetResult(extracted);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            };

            session = framePool.CreateCaptureSession(item);
            try { session.IsCursorCaptureEnabled = false; } catch { }
            try
            {
                // Disable yellow capture border on Windows 11 2104+ via runtime property check (SDK 19041 compatible)
                var prop = typeof(GraphicsCaptureSession).GetProperty("IsBorderRequired");
                if (prop is not null && prop.CanWrite)
                    prop.SetValue(session, false);
            }
            catch
            {
                // Optional on older Windows 10 builds
            }

            session.StartCapture();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(900));
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult(null));

            return await tcs.Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warn("Capture.WGC", $"WGC capture fell back to GDI: {ex.Message}");
            return null;
        }
        finally
        {
            try { session?.Dispose(); } catch { }
            try { framePool?.Dispose(); } catch { }
            try { winrtDevice?.Dispose(); } catch { }
            if (dxgiDevicePtr != IntPtr.Zero) Marshal.Release(dxgiDevicePtr);
            if (d3dContextPtr != IntPtr.Zero) Marshal.Release(d3dContextPtr);
            if (d3dDevicePtr != IntPtr.Zero) Marshal.Release(d3dDevicePtr);
        }
    }

    private static GraphicsCaptureItem? CreateGraphicsCaptureItem(IntPtr handle, bool isMonitor)
    {
        var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var interop = factory.AsInterface<IGraphicsCaptureItemInterop>();
        var iidItem = typeof(GraphicsCaptureItem).GUID;
        if (iidItem == Guid.Empty)
            iidItem = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");

        var hr = isMonitor
            ? interop.CreateForMonitor(handle, ref iidItem, out var itemPtr)
            : interop.CreateForWindow(handle, ref iidItem, out itemPtr);

        if (hr < 0 || itemPtr == IntPtr.Zero)
            return null;

        try
        {
            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            Marshal.Release(itemPtr);
        }
    }

    private static unsafe CaptureImageBuffer? CopyD3D11SurfaceToBuffer(
        IntPtr d3dDevicePtr,
        IntPtr d3dContextPtr,
        IDirect3DSurface surface,
        CaptureRegion screenRegion)
    {
        IntPtr srcTexPtr = IntPtr.Zero;
        IntPtr stagingTexPtr = IntPtr.Zero;
        var mapped = false;

        try
        {
            var access = surface.As<IDirect3DDxgiInterfaceAccess>();
            var iidTex2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            if (access.GetInterface(ref iidTex2D, out srcTexPtr) < 0 || srcTexPtr == IntPtr.Zero)
                return null;

            // ID3D11Texture2D::GetDesc (vtable slot 10)
            var texVtbl = *(IntPtr**)srcTexPtr;
            var getDesc = (delegate* unmanaged[Stdcall]<IntPtr, out D3D11_TEXTURE2D_DESC, void>)texVtbl[10];
            getDesc(srcTexPtr, out var desc);

            if (desc.Width == 0 || desc.Height == 0)
                return null;

            var stagingDesc = desc;
            stagingDesc.BindFlags = 0;
            stagingDesc.MiscFlags = 0;
            stagingDesc.Usage = D3D11_USAGE_STAGING;
            stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            stagingDesc.MipLevels = 1;
            stagingDesc.ArraySize = 1;

            // ID3D11Device::CreateTexture2D (vtable slot 5)
            var devVtbl = *(IntPtr**)d3dDevicePtr;
            var createTex2D = (delegate* unmanaged[Stdcall]<IntPtr, ref D3D11_TEXTURE2D_DESC, IntPtr, out IntPtr, int>)devVtbl[5];
            if (createTex2D(d3dDevicePtr, ref stagingDesc, IntPtr.Zero, out stagingTexPtr) < 0 || stagingTexPtr == IntPtr.Zero)
                return null;

            // ID3D11DeviceContext::CopyResource (vtable slot 47)
            var ctxVtbl = *(IntPtr**)d3dContextPtr;
            var copyResource = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)ctxVtbl[47];
            copyResource(d3dContextPtr, stagingTexPtr, srcTexPtr);

            // ID3D11DeviceContext::Map (vtable slot 14)
            var mapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, out D3D11_MAPPED_SUBRESOURCE, int>)ctxVtbl[14];
            if (mapFn(d3dContextPtr, stagingTexPtr, 0, D3D11_MAP_READ, 0, out var sub) < 0 || sub.pData == IntPtr.Zero)
                return null;

            mapped = true;
            var w = (int)desc.Width;
            var h = (int)desc.Height;
            var dstStride = w * 4;
            var pixels = new byte[dstStride * h];

            for (var row = 0; row < h; row++)
            {
                var rowSrc = IntPtr.Add(sub.pData, row * (int)sub.RowPitch);
                Marshal.Copy(rowSrc, pixels, row * dstStride, dstStride);
            }

            ForceOpaqueAlpha(pixels);

            return new CaptureImageBuffer
            {
                Width = w,
                Height = h,
                Stride = dstStride,
                BgraPixels = pixels,
                ScreenRegion = new CaptureRegion(screenRegion.X, screenRegion.Y, w, h),
                BackendUsed = "WGC"
            };
        }
        finally
        {
            if (mapped && stagingTexPtr != IntPtr.Zero && d3dContextPtr != IntPtr.Zero)
            {
                var ctxVtbl = *(IntPtr**)d3dContextPtr;
                var unmapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)ctxVtbl[15];
                unmapFn(d3dContextPtr, stagingTexPtr, 0);
            }

            if (stagingTexPtr != IntPtr.Zero) Marshal.Release(stagingTexPtr);
            if (srcTexPtr != IntPtr.Zero) Marshal.Release(srcTexPtr);
        }
    }

    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const int D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(ref Guid iid, out IntPtr result);
    }

    // ==================== CONTINUOUS HARDWARE WGC RECORDING SESSION ====================

    /// <summary>
    /// Reusable hardware-accelerated <c>Windows.Graphics.Capture</c> session for continuous screen and
    /// window-following recording. Keeps a single D3D11 device, capture frame pool, and staging texture
    /// alive across frames for low CPU usage, HDR -> SDR tone-mapping, and occluded window capture.
    /// </summary>
    internal sealed class ContinuousWgcCaptureSession : IDisposable
    {
        private readonly object _sync = new();
        private readonly ManualResetEventSlim _firstFrameReady = new(false);
        private IntPtr _d3dDevicePtr;
        private IntPtr _d3dContextPtr;
        private IntPtr _dxgiDevicePtr;
        private IntPtr _stagingTexPtr;
        private uint _stagingWidth;
        private uint _stagingHeight;
        private uint _stagingFormat;
        private IDirect3DDevice? _winrtDevice;
        private GraphicsCaptureItem? _item;
        private Direct3D11CaptureFramePool? _framePool;
        private GraphicsCaptureSession? _session;
        private byte[]? _latestFrame;
        private int _latestWidth;
        private int _latestHeight;
        private volatile bool _itemClosed;
        private volatile bool _disposed;

        public bool IsTargetClosed => _itemClosed;

        private ContinuousWgcCaptureSession() { }

        public static ContinuousWgcCaptureSession? TryCreate(
            IntPtr handle,
            bool isMonitor,
            bool includeCursor,
            IDiagnosticsLogger? logger = null)
        {
            if (handle == IntPtr.Zero)
                return null;

            ContinuousWgcCaptureSession? inst = null;
            try
            {
                var item = CreateGraphicsCaptureItem(handle, isMonitor);
                if (item is null || item.Size.Width <= 0 || item.Size.Height <= 0)
                    return null;

                var hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    D3D_DRIVER_TYPE_HARDWARE,
                    IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    IntPtr.Zero,
                    0,
                    D3D11_SDK_VERSION,
                    out var d3dDevicePtr,
                    out _,
                    out var d3dContextPtr);

                if (hr < 0 || d3dDevicePtr == IntPtr.Zero)
                {
                    hr = D3D11CreateDevice(
                        IntPtr.Zero,
                        D3D_DRIVER_TYPE_WARP,
                        IntPtr.Zero,
                        D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                        IntPtr.Zero,
                        0,
                        D3D11_SDK_VERSION,
                        out d3dDevicePtr,
                        out _,
                        out d3dContextPtr);
                }

                if (hr < 0 || d3dDevicePtr == IntPtr.Zero || d3dContextPtr == IntPtr.Zero)
                {
                    if (d3dContextPtr != IntPtr.Zero) Marshal.Release(d3dContextPtr);
                    if (d3dDevicePtr != IntPtr.Zero) Marshal.Release(d3dDevicePtr);
                    return null;
                }

                var iidDxgiDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
                if (Marshal.QueryInterface(d3dDevicePtr, in iidDxgiDevice, out var dxgiDevicePtr) < 0 || dxgiDevicePtr == IntPtr.Zero)
                {
                    Marshal.Release(d3dContextPtr);
                    Marshal.Release(d3dDevicePtr);
                    return null;
                }

                if (CreateDirect3D11DeviceFromDXGIDevice(dxgiDevicePtr, out var inspectablePtr) < 0 || inspectablePtr == IntPtr.Zero)
                {
                    Marshal.Release(dxgiDevicePtr);
                    Marshal.Release(d3dContextPtr);
                    Marshal.Release(d3dDevicePtr);
                    return null;
                }

                IDirect3DDevice winrtDevice;
                try
                {
                    winrtDevice = MarshalInspectable<IDirect3DDevice>.FromAbi(inspectablePtr);
                }
                finally
                {
                    Marshal.Release(inspectablePtr);
                }

                inst = new ContinuousWgcCaptureSession
                {
                    _d3dDevicePtr = d3dDevicePtr,
                    _d3dContextPtr = d3dContextPtr,
                    _dxgiDevicePtr = dxgiDevicePtr,
                    _winrtDevice = winrtDevice,
                    _item = item
                };

                item.Closed += inst.OnItemClosed;
                inst._framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    winrtDevice,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    2,
                    item.Size);
                inst._framePool.FrameArrived += inst.OnFrameArrived;

                inst._session = inst._framePool.CreateCaptureSession(item);
                try { inst._session.IsCursorCaptureEnabled = includeCursor; } catch { }
                try
                {
                    var prop = typeof(GraphicsCaptureSession).GetProperty("IsBorderRequired");
                    if (prop is not null && prop.CanWrite)
                        prop.SetValue(inst._session, false);
                }
                catch { }

                inst._session.StartCapture();

                if (!inst._firstFrameReady.Wait(500))
                {
                    logger?.Warn("Capture.WGC", "Continuous WGC did not deliver an initial frame within 500ms; falling back to GDI.");
                    inst.Dispose();
                    return null;
                }

                return inst;
            }
            catch (Exception ex)
            {
                logger?.Warn("Capture.WGC", $"Continuous WGC init failed (falling back to GDI): {ex.Message}");
                inst?.Dispose();
                return null;
            }
        }

        private void OnItemClosed(GraphicsCaptureItem sender, object args)
        {
            _itemClosed = true;
        }

        private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
        {
            if (_disposed)
                return;

            try
            {
                using var frame = sender.TryGetNextFrame();
                if (frame is null)
                    return;

                var contentSize = frame.ContentSize;
                if (contentSize.Width > 0 && contentSize.Height > 0 &&
                    _winrtDevice is not null &&
                    (contentSize.Width != _latestWidth || contentSize.Height != _latestHeight) &&
                    _latestWidth > 0 && _latestHeight > 0)
                {
                    try
                    {
                        sender.Recreate(
                            _winrtDevice,
                            DirectXPixelFormat.B8G8R8A8UIntNormalized,
                            2,
                            contentSize);
                    }
                    catch { }
                }

                CopySurfaceIntoLatest(frame.Surface);
            }
            catch
            {
                // Transient frame drop on display change/resize
            }
        }

        private unsafe void CopySurfaceIntoLatest(IDirect3DSurface surface)
        {
            IntPtr srcTexPtr = IntPtr.Zero;
            var mapped = false;

            lock (_sync)
            {
                if (_disposed || _d3dDevicePtr == IntPtr.Zero || _d3dContextPtr == IntPtr.Zero)
                    return;

                try
                {
                    var access = surface.As<IDirect3DDxgiInterfaceAccess>();
                    var iidTex2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                    if (access.GetInterface(ref iidTex2D, out srcTexPtr) < 0 || srcTexPtr == IntPtr.Zero)
                        return;

                    var texVtbl = *(IntPtr**)srcTexPtr;
                    var getDesc = (delegate* unmanaged[Stdcall]<IntPtr, out D3D11_TEXTURE2D_DESC, void>)texVtbl[10];
                    getDesc(srcTexPtr, out var desc);
                    if (desc.Width == 0 || desc.Height == 0)
                        return;

                    // Recreate staging texture only when dimensions or format change
                    if (_stagingTexPtr == IntPtr.Zero ||
                        _stagingWidth != desc.Width ||
                        _stagingHeight != desc.Height ||
                        _stagingFormat != desc.Format)
                    {
                        if (_stagingTexPtr != IntPtr.Zero)
                        {
                            Marshal.Release(_stagingTexPtr);
                            _stagingTexPtr = IntPtr.Zero;
                        }

                        var stagingDesc = desc;
                        stagingDesc.BindFlags = 0;
                        stagingDesc.MiscFlags = 0;
                        stagingDesc.Usage = D3D11_USAGE_STAGING;
                        stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                        stagingDesc.MipLevels = 1;
                        stagingDesc.ArraySize = 1;

                        var devVtbl = *(IntPtr**) _d3dDevicePtr;
                        var createTex2D = (delegate* unmanaged[Stdcall]<IntPtr, ref D3D11_TEXTURE2D_DESC, IntPtr, out IntPtr, int>)devVtbl[5];
                        if (createTex2D(_d3dDevicePtr, ref stagingDesc, IntPtr.Zero, out _stagingTexPtr) < 0 || _stagingTexPtr == IntPtr.Zero)
                            return;

                        _stagingWidth = desc.Width;
                        _stagingHeight = desc.Height;
                        _stagingFormat = desc.Format;
                    }

                    var ctxVtbl = *(IntPtr**)_d3dContextPtr;
                    var copyResource = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)ctxVtbl[47];
                    copyResource(_d3dContextPtr, _stagingTexPtr, srcTexPtr);

                    var mapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, out D3D11_MAPPED_SUBRESOURCE, int>)ctxVtbl[14];
                    if (mapFn(_d3dContextPtr, _stagingTexPtr, 0, D3D11_MAP_READ, 0, out var sub) < 0 || sub.pData == IntPtr.Zero)
                        return;

                    mapped = true;
                    var w = (int)desc.Width;
                    var h = (int)desc.Height;
                    var dstStride = w * 4;
                    var totalBytes = dstStride * h;

                    if (_latestFrame is null || _latestFrame.Length < totalBytes)
                        _latestFrame = new byte[totalBytes];

                    for (var row = 0; row < h; row++)
                    {
                        var rowSrc = IntPtr.Add(sub.pData, row * (int)sub.RowPitch);
                        Marshal.Copy(rowSrc, _latestFrame, row * dstStride, dstStride);
                    }

                    _latestWidth = w;
                    _latestHeight = h;
                    _firstFrameReady.Set();
                }
                finally
                {
                    if (mapped && _stagingTexPtr != IntPtr.Zero && _d3dContextPtr != IntPtr.Zero)
                    {
                        var ctxVtbl = *(IntPtr**)_d3dContextPtr;
                        var unmapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)ctxVtbl[15];
                        unmapFn(_d3dContextPtr, _stagingTexPtr, 0);
                    }

                    if (srcTexPtr != IntPtr.Zero)
                        Marshal.Release(srcTexPtr);
                }
            }
        }

        public bool TryCopyLatestFrame(
            byte[] destinationBgra,
            int targetWidth,
            int targetHeight,
            int cropX,
            int cropY,
            bool centerIfSizeDiffers)
        {
            lock (_sync)
            {
                if (_disposed || _latestFrame is null || _latestWidth <= 0 || _latestHeight <= 0)
                    return false;

                var dstStride = targetWidth * 4;
                var required = dstStride * targetHeight;
                if (destinationBgra.Length < required)
                    return false;

                var srcStride = _latestWidth * 4;

                if (!centerIfSizeDiffers)
                {
                    var safeCropX = Math.Clamp(cropX, 0, Math.Max(0, _latestWidth - 1));
                    var safeCropY = Math.Clamp(cropY, 0, Math.Max(0, _latestHeight - 1));
                    var copyW = Math.Min(targetWidth, _latestWidth - safeCropX);
                    var copyH = Math.Min(targetHeight, _latestHeight - safeCropY);
                    if (copyW <= 0 || copyH <= 0)
                        return false;

                    if (copyW < targetWidth || copyH < targetHeight)
                        Array.Clear(destinationBgra, 0, required);

                    var copyRowBytes = copyW * 4;
                    var srcXBytes = safeCropX * 4;
                    for (var row = 0; row < copyH; row++)
                    {
                        var srcOff = (safeCropY + row) * srcStride + srcXBytes;
                        var dstOff = row * dstStride;
                        Buffer.BlockCopy(_latestFrame, srcOff, destinationBgra, dstOff, copyRowBytes);
                    }
                }
                else
                {
                    // Window-following mode: if user resized the window mid-recording, center cleanly on dark matte
                    var copyW = Math.Min(targetWidth, _latestWidth);
                    var copyH = Math.Min(targetHeight, _latestHeight);
                    var dstOffsetX = Math.Max(0, (targetWidth - copyW) / 2);
                    var dstOffsetY = Math.Max(0, (targetHeight - copyH) / 2);
                    if (copyW != targetWidth || copyH != targetHeight)
                    {
                        Array.Clear(destinationBgra, 0, required);
                        for (var i = 3; i < required; i += 4)
                            destinationBgra[i] = 255;
                    }

                    var copyRowBytes = copyW * 4;
                    var dstXBytes = dstOffsetX * 4;
                    for (var row = 0; row < copyH; row++)
                    {
                        var srcOff = row * srcStride;
                        var dstOff = (dstOffsetY + row) * dstStride + dstXBytes;
                        Buffer.BlockCopy(_latestFrame, srcOff, destinationBgra, dstOff, copyRowBytes);
                    }
                }

                // Ensure alpha channel is opaque for FFmpeg bgra pipe
                for (var i = 3; i < required; i += 4)
                    destinationBgra[i] = 255;

                return true;
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;

                try
                {
                    if (_item is not null)
                        _item.Closed -= OnItemClosed;
                }
                catch { }

                try
                {
                    if (_framePool is not null)
                        _framePool.FrameArrived -= OnFrameArrived;
                }
                catch { }

                try { _session?.Dispose(); } catch { }
                try { _framePool?.Dispose(); } catch { }
                try { _winrtDevice?.Dispose(); } catch { }

                _session = null;
                _framePool = null;
                _winrtDevice = null;
                _item = null;
                _latestFrame = null;

                if (_stagingTexPtr != IntPtr.Zero) { Marshal.Release(_stagingTexPtr); _stagingTexPtr = IntPtr.Zero; }
                if (_dxgiDevicePtr != IntPtr.Zero) { Marshal.Release(_dxgiDevicePtr); _dxgiDevicePtr = IntPtr.Zero; }
                if (_d3dContextPtr != IntPtr.Zero) { Marshal.Release(_d3dContextPtr); _d3dContextPtr = IntPtr.Zero; }
                if (_d3dDevicePtr != IntPtr.Zero) { Marshal.Release(_d3dDevicePtr); _d3dDevicePtr = IntPtr.Zero; }
            }

            _firstFrameReady.Dispose();
        }
    }
}
