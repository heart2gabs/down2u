using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.App.Services;

/// <summary>
/// Manages Win32 global hotkeys (<c>RegisterHotKey</c> / <c>UnregisterHotKey</c>) on a dedicated
/// hidden message-only <see cref="HwndSource"/> window, detecting both duplicate bindings and
/// OS/application conflicts (such as Windows 11 Snipping Tool claiming Print Screen) without ever
/// altering Windows system settings silently.
/// </summary>
public sealed class GlobalHotkeyService : IGlobalHotkeyService
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private readonly IDiagnosticsLogger _logger;
    private readonly Dictionary<int, HotkeyAction> _idToAction = [];
    private readonly List<HotkeyRegistrationStatus> _statuses = [];
    private HwndSource? _messageWindow;
    private int _nextId = 0x4200;
    private bool _disposed;

    public event EventHandler<HotkeyAction>? HotkeyPressed;
    public bool IsActive => _idToAction.Count > 0;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public GlobalHotkeyService(IDiagnosticsLogger logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<HotkeyRegistrationStatus> ApplyBindings(bool moduleEnabled, IEnumerable<HotkeyBinding> bindings)
    {
        var list = HotkeyParser.NormalizeBindings(bindings);
        var dispatcher = Application.Current?.Dispatcher;

        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            return dispatcher.Invoke(() => ApplyBindingsOnUiThread(moduleEnabled, list));
        }

        return ApplyBindingsOnUiThread(moduleEnabled, list);
    }

    public IReadOnlyList<HotkeyRegistrationStatus> GetCurrentStatuses() => _statuses.ToList();

    public void UnregisterAll()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            try { dispatcher.Invoke(UnregisterAllOnUiThread); } catch { }
            return;
        }

        UnregisterAllOnUiThread();
    }

    private IReadOnlyList<HotkeyRegistrationStatus> ApplyBindingsOnUiThread(
        bool moduleEnabled,
        IReadOnlyList<HotkeyBinding> bindings)
    {
        UnregisterAllOnUiThread();
        _statuses.Clear();

        if (!moduleEnabled || _disposed)
        {
            DestroyMessageWindow();
            foreach (var b in bindings)
            {
                _statuses.Add(new HotkeyRegistrationStatus(b.Action, b.Clone(), IsRegistered: false, IsConflict: false));
            }
            return _statuses.ToList();
        }

        EnsureMessageWindow();
        if (_messageWindow is null || _messageWindow.Handle == IntPtr.Zero)
        {
            foreach (var b in bindings)
            {
                _statuses.Add(new HotkeyRegistrationStatus(
                    b.Action,
                    b.Clone(),
                    IsRegistered: false,
                    IsConflict: b.Enabled,
                    ConflictMessageKey: b.Enabled ? "Capture_HotkeyRegisterFailed" : null));
            }
            return _statuses.ToList();
        }

        var duplicatePairs = HotkeyParser.FindDuplicateBindings(bindings);
        var duplicateActions = new HashSet<HotkeyAction>(duplicatePairs.Select(p => p.Second));

        foreach (var b in bindings)
        {
            if (!b.Enabled || b.VirtualKey <= 0)
            {
                _statuses.Add(new HotkeyRegistrationStatus(b.Action, b.Clone(), IsRegistered: false, IsConflict: false));
                continue;
            }

            if (duplicateActions.Contains(b.Action))
            {
                _statuses.Add(new HotkeyRegistrationStatus(
                    b.Action,
                    b.Clone(),
                    IsRegistered: false,
                    IsConflict: true,
                    ConflictMessageKey: "Capture_HotkeyDuplicateConflict"));
                continue;
            }

            var id = _nextId++;
            var mods = ToNativeModifiers(b.Modifiers) | MOD_NOREPEAT;
            var registered = RegisterHotKey(_messageWindow.Handle, id, mods, (uint)b.VirtualKey);
            if (registered)
            {
                _idToAction[id] = b.Action;
                _statuses.Add(new HotkeyRegistrationStatus(b.Action, b.Clone(), IsRegistered: true, IsConflict: false));
            }
            else
            {
                var err = Marshal.GetLastWin32Error();
                var isPrintScreenConflict = HotkeyParser.IsPrintScreenKey(b);
                _logger.Warn("Capture.Hotkeys", $"RegisterHotKey failed for {b.Action} ({HotkeyParser.FormatBinding(b)}), Win32Error={err}");
                _statuses.Add(new HotkeyRegistrationStatus(
                    b.Action,
                    b.Clone(),
                    IsRegistered: false,
                    IsConflict: true,
                    ConflictMessageKey: isPrintScreenConflict
                        ? "Capture_HotkeyPrintScreenConflict"
                        : "Capture_HotkeyInUseConflict",
                    IsPrintScreenWindowsConflict: isPrintScreenConflict));
            }
        }

        return _statuses.ToList();
    }

    private void UnregisterAllOnUiThread()
    {
        if (_messageWindow is not null && _messageWindow.Handle != IntPtr.Zero)
        {
            foreach (var id in _idToAction.Keys)
            {
                try { UnregisterHotKey(_messageWindow.Handle, id); } catch { }
            }
        }

        _idToAction.Clear();
    }

    private void EnsureMessageWindow()
    {
        if (_messageWindow is not null && _messageWindow.Handle != IntPtr.Zero)
            return;

        var parameters = new HwndSourceParameters("down2u_GlobalHotkeyHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = HWND_MESSAGE
        };

        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(WndProc);
    }

    private void DestroyMessageWindow()
    {
        if (_messageWindow is null)
            return;

        try
        {
            _messageWindow.RemoveHook(WndProc);
            _messageWindow.Dispose();
        }
        catch
        {
            // Ignore shutdown cleanup errors
        }
        finally
        {
            _messageWindow = null;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            var id = wParam.ToInt32();
            if (_idToAction.TryGetValue(id, out var action))
            {
                handled = true;
                HotkeyPressed?.Invoke(this, action);
            }
        }
        return IntPtr.Zero;
    }

    private static uint ToNativeModifiers(HotkeyModifiers mods)
    {
        uint native = 0;
        if (mods.HasFlag(HotkeyModifiers.Alt)) native |= MOD_ALT;
        if (mods.HasFlag(HotkeyModifiers.Control)) native |= MOD_CONTROL;
        if (mods.HasFlag(HotkeyModifiers.Shift)) native |= MOD_SHIFT;
        if (mods.HasFlag(HotkeyModifiers.Win)) native |= MOD_WIN;
        return native;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        UnregisterAll();
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            try { dispatcher.Invoke(DestroyMessageWindow); } catch { }
        }
        else
        {
            DestroyMessageWindow();
        }
    }
}
