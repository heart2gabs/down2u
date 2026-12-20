using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.App.Views.Capture;

/// <summary>
/// Click-through HUD pill rendered inside the recorded region (intentionally NOT excluded from capture)
/// that surfaces live keyboard shortcuts and key presses while recording tutorials or demos.
/// Installs a low-level keyboard hook strictly while open and unhooks deterministically on Close.
/// </summary>
public partial class KeystrokeOverlayWindow : Window
{
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private readonly CaptureRegion _recordingRegion;
    private readonly DispatcherTimer _hideTimer;
    private readonly LowLevelKeyboardProc _hookProc;
    private IntPtr _hookId = IntPtr.Zero;

    public KeystrokeOverlayWindow(CaptureRegion recordingRegion)
    {
        InitializeComponent();
        _recordingRegion = recordingRegion;
        _hookProc = HookCallback;

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            KeyPill.Opacity = 0;
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
            InstallHook();
        };

        Loaded += (_, _) => RepositionAnchor();
        SizeChanged += (_, _) => RepositionAnchor();
        Closed += (_, _) => UninstallHook();
    }

    private void InstallHook()
    {
        if (_hookId != IntPtr.Zero)
            return;
        try
        {
            _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, IntPtr.Zero, 0);
        }
        catch
        {
            _hookId = IntPtr.Zero;
        }
    }

    private void UninstallHook()
    {
        _hideTimer.Stop();
        if (_hookId != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(_hookId); } catch { }
            _hookId = IntPtr.Zero;
        }
    }

    private void RepositionAnchor()
    {
        try
        {
            var src = PresentationSource.FromVisual(this);
            var scaleX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            var scaleY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            var dipLeft = _recordingRegion.X / scaleX;
            var dipTop = _recordingRegion.Y / scaleY;
            var dipW = _recordingRegion.Width / scaleX;
            var dipH = _recordingRegion.Height / scaleY;

            Left = dipLeft + (dipW - ActualWidth) / 2.0;
            Top = dipTop + dipH - ActualHeight - 24;
        }
        catch { }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
        {
            try
            {
                var vkCode = Marshal.ReadInt32(lParam);
                var formatted = FormatKeystroke(vkCode);
                if (!string.IsNullOrEmpty(formatted))
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        KeyText.Text = formatted;
                        KeyPill.Opacity = 1;
                        _hideTimer.Stop();
                        _hideTimer.Start();
                    });
                }
            }
            catch { }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private static string FormatKeystroke(int vkCode)
    {
        // Ignore pure standalone modifier presses to avoid visual spam
        if (vkCode is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C)
            return string.Empty;

        var parts = new List<string>(4);
        if ((GetAsyncKeyState(0x11) & 0x8000) != 0) parts.Add("Ctrl");
        if ((GetAsyncKeyState(0x12) & 0x8000) != 0) parts.Add("Alt");
        if ((GetAsyncKeyState(0x10) & 0x8000) != 0) parts.Add("Shift");
        if ((GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0) parts.Add("Win");

        var key = KeyInterop.KeyFromVirtualKey(vkCode);
        var keyLabel = key switch
        {
            Key.Return => "Enter",
            Key.Escape => "Esc",
            Key.Back => "Backspace",
            Key.Space => "Space",
            Key.Tab => "Tab",
            Key.Delete => "Del",
            Key.Up => "↑",
            Key.Down => "↓",
            Key.Left => "←",
            Key.Right => "→",
            Key.PageUp => "PgUp",
            Key.PageDown => "PgDn",
            Key.OemPlus => "+",
            Key.OemMinus => "-",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            >= Key.NumPad0 and <= Key.NumPad9 => ((char)('0' + (key - Key.NumPad0))).ToString(),
            _ => key.ToString()
        };

        // Always show chords and special navigation/function keys; show single characters only if non-empty
        if (parts.Count == 0 && keyLabel.Length == 1 && char.IsLetterOrDigit(keyLabel[0]))
        {
            return keyLabel;
        }

        parts.Add(keyLabel);
        return string.Join(" + ", parts);
    }
}
