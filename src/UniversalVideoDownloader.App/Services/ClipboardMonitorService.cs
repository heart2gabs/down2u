using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.App.Services;

/// <summary>
/// Event-driven Win32 clipboard listener (WM_CLIPBOARDUPDATE) with zero background polling.
/// Disabled by default; processes copied text strictly locally and fires only for valid supported URLs.
/// </summary>
public sealed class ClipboardMonitorService : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _listening;
    private string? _lastProcessedUrl;
    private string? _suppressedOwnUrl;
    private DateTime _lastTriggerUtc = DateTime.MinValue;

    public bool IsEnabled { get; private set; }
    public event EventHandler<(Uri Url, PlatformDescriptor Platform)>? CompatibleUrlDetected;

    public void Attach(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.Handle;
        if (_hwnd == IntPtr.Zero) return;

        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        if (IsEnabled)
            StartListening();
    }

    public void SetEnabled(bool enabled)
    {
        IsEnabled = enabled;
        if (enabled)
            StartListening();
        else
            StopListening();
    }

    public void SuppressNextCopy(string url)
    {
        var validation = UrlValidator.Validate(url);
        _suppressedOwnUrl = validation.IsValid && validation.NormalizedUri is not null
            ? validation.NormalizedUri.AbsoluteUri
            : url.Trim();
    }

    private void StartListening()
    {
        if (_listening || _hwnd == IntPtr.Zero) return;
        _listening = AddClipboardFormatListener(_hwnd);
    }

    private void StopListening()
    {
        if (!_listening || _hwnd == IntPtr.Zero) return;
        _ = RemoveClipboardFormatListener(_hwnd);
        _listening = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE && IsEnabled)
        {
            HandleClipboardUpdate();
        }
        return IntPtr.Zero;
    }

    private void HandleClipboardUpdate()
    {
        try
        {
            if ((DateTime.UtcNow - _lastTriggerUtc).TotalMilliseconds < 600)
                return;

            if (!Clipboard.ContainsText())
                return;

            var text = Clipboard.GetText()?.Trim();
            if (string.IsNullOrWhiteSpace(text) || text.Length > 2048 || text.Contains('\n'))
                return;

            var validation = UrlValidator.Validate(text);
            if (!validation.IsValid || validation.NormalizedUri is null)
                return;

            var normalized = validation.NormalizedUri.AbsoluteUri;
            if (string.Equals(normalized, _suppressedOwnUrl, StringComparison.OrdinalIgnoreCase))
            {
                _suppressedOwnUrl = null;
                return;
            }

            if (string.Equals(normalized, _lastProcessedUrl, StringComparison.OrdinalIgnoreCase))
                return;

            var platform = PlatformRegistry.Detect(validation.NormalizedUri);
            // Fire for recognized media platforms (avoid noisy alerts on random website links while browsing)
            if (platform.Id == "generic")
                return;

            _lastProcessedUrl = normalized;
            _lastTriggerUtc = DateTime.UtcNow;
            CompatibleUrlDetected?.Invoke(this, (validation.NormalizedUri, platform));
        }
        catch
        {
            // Clipboard may momentarily be locked by another process
        }
    }

    public void Dispose()
    {
        StopListening();
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
    }
}
