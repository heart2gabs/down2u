using System.Drawing;
using System.Windows;
using UniversalVideoDownloader.Core.Enums;
using Forms = System.Windows.Forms;

namespace UniversalVideoDownloader.App.Services;

public sealed class TrayIconService : IDisposable
{
    private Forms.NotifyIcon? _notifyIcon;
    private Icon? _ownedIcon;
    private Icon? _recordingIcon;
    private bool _disposed;
    private bool _languageSubscribed;
    private bool _captureEnabled = true;
    private RecordingState _recordingState = RecordingState.Idle;

    public event EventHandler? OpenRequested;
    public event EventHandler? PasteAnalyzeRequested;
    public event EventHandler? PauseAllRequested;
    public event EventHandler? ResumeAllRequested;
    public event EventHandler? ExitRequested;

    // v2.5 Capture & Recording Tray Quick Actions
    public event EventHandler? CaptureRegionRequested;
    public event EventHandler? CaptureFullscreenRequested;
    public event EventHandler? CaptureActiveWindowRequested;
    public event EventHandler<int>? CaptureDelayedRequested;
    public event EventHandler? CaptureScrollingRequested;
    public event EventHandler? CaptureRecordScreenRequested;
    public event EventHandler? CaptureRecordPauseToggleRequested;
    public event EventHandler? CaptureRecordStopRequested;
    public event EventHandler? CaptureColorPickerRequested;
    public event EventHandler? CaptureOcrRequested;
    public event EventHandler? OpenCaptureHubRequested;
    public event EventHandler? EditClipboardImageRequested;
    public event EventHandler? PinClipboardImageRequested;

    public void Initialize()
    {
        if (_notifyIcon is not null)
            return;

        Icon? icon = null;
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (streamInfo is not null)
            {
                using var stream = streamInfo.Stream;
                _ownedIcon = new Icon(stream);
                icon = _ownedIcon;
            }
        }
        catch
        {
            icon = SystemIcons.Application;
        }

        _recordingIcon = CreateRecordingOverlayIcon(icon ?? SystemIcons.Application);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = icon ?? SystemIcons.Application,
            Text = "down2u — Download. Capture. Convert.",
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        RebuildMenu();
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        _languageSubscribed = true;
    }

    public void SetCaptureModuleEnabled(bool enabled)
    {
        if (_captureEnabled == enabled)
            return;
        _captureEnabled = enabled;
        Application.Current?.Dispatcher.BeginInvoke(RebuildMenu);
    }

    public void SetRecordingState(RecordingState state)
    {
        if (_recordingState == state)
            return;
        _recordingState = state;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_notifyIcon is null)
                return;

            var isRec = state is RecordingState.Recording or RecordingState.Paused or RecordingState.Countdown;
            _notifyIcon.Icon = isRec && _recordingIcon is not null
                ? _recordingIcon
                : (_ownedIcon ?? SystemIcons.Application);
            _notifyIcon.Text = isRec
                ? $"down2u — {(state == RecordingState.Paused ? "PAUSED" : "REC")}"
                : "down2u — Download. Capture. Convert.";
            RebuildMenu();
        });
    }

    private void OnLanguageChanged(object? sender, string language) => RebuildMenu();

    public void RebuildMenu()
    {
        if (_notifyIcon is null) return;
        var loc = LocalizationService.Instance;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(loc["Tray_Show"], null, (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(loc["Tray_PasteAnalyze"], null, (_, _) => PasteAnalyzeRequested?.Invoke(this, EventArgs.Empty));

        if (_captureEnabled)
        {
            menu.Items.Add(new Forms.ToolStripSeparator());
            if (_recordingState is RecordingState.Recording or RecordingState.Paused)
            {
                menu.Items.Add(
                    loc[_recordingState == RecordingState.Paused ? "Capture_RecResume" : "Capture_RecPause"],
                    null,
                    (_, _) => CaptureRecordPauseToggleRequested?.Invoke(this, EventArgs.Empty));
                menu.Items.Add(
                    loc["Capture_RecStop"],
                    null,
                    (_, _) => CaptureRecordStopRequested?.Invoke(this, EventArgs.Empty));
            }
            else
            {
                menu.Items.Add(loc["Tray_CaptureRegion"], null, (_, _) => CaptureRegionRequested?.Invoke(this, EventArgs.Empty));
                menu.Items.Add(loc["Tray_CaptureFullscreen"], null, (_, _) => CaptureFullscreenRequested?.Invoke(this, EventArgs.Empty));
                menu.Items.Add(loc["Tray_CaptureWindow"], null, (_, _) => CaptureActiveWindowRequested?.Invoke(this, EventArgs.Empty));

                var delayMenu = new Forms.ToolStripMenuItem(loc["Tray_CaptureDelay"]);
                delayMenu.DropDownItems.Add("3s", null, (_, _) => CaptureDelayedRequested?.Invoke(this, 3));
                delayMenu.DropDownItems.Add("5s", null, (_, _) => CaptureDelayedRequested?.Invoke(this, 5));
                delayMenu.DropDownItems.Add("10s", null, (_, _) => CaptureDelayedRequested?.Invoke(this, 10));
                menu.Items.Add(delayMenu);

                menu.Items.Add(loc["Tray_CaptureScrolling"], null, (_, _) => CaptureScrollingRequested?.Invoke(this, EventArgs.Empty));
                menu.Items.Add(loc["Tray_RecordScreen"], null, (_, _) => CaptureRecordScreenRequested?.Invoke(this, EventArgs.Empty));
                menu.Items.Add(loc["Tray_ColorPicker"], null, (_, _) => CaptureColorPickerRequested?.Invoke(this, EventArgs.Empty));
                menu.Items.Add(loc["Tray_CaptureOcr"], null, (_, _) => CaptureOcrRequested?.Invoke(this, EventArgs.Empty));
                menu.Items.Add(new Forms.ToolStripSeparator());
                menu.Items.Add(loc["Tray_EditClipboardImage"], null, (_, _) => EditClipboardImageRequested?.Invoke(this, EventArgs.Empty));
                menu.Items.Add(loc["Tray_PinClipboardImage"], null, (_, _) => PinClipboardImageRequested?.Invoke(this, EventArgs.Empty));
                menu.Items.Add(loc["Tray_OpenCaptureHub"], null, (_, _) => OpenCaptureHubRequested?.Invoke(this, EventArgs.Empty));
            }
        }

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(loc["Downloads_PauseAll"], null, (_, _) => PauseAllRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(loc["Downloads_ResumeAll"], null, (_, _) => ResumeAllRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(loc["Tray_Exit"], null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        var oldMenu = _notifyIcon.ContextMenuStrip;
        _notifyIcon.ContextMenuStrip = menu;
        oldMenu?.Dispose();
    }

    private static Icon? CreateRecordingOverlayIcon(Icon baseIcon)
    {
        try
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.DrawIcon(baseIcon, new Rectangle(0, 0, 32, 32));
                using var borderBrush = new SolidBrush(Color.FromArgb(245, 255, 255, 255));
                using var recBrush = new SolidBrush(Color.FromArgb(255, 239, 68, 68));
                g.FillEllipse(borderBrush, 16, 16, 15, 15);
                g.FillEllipse(recBrush, 18, 18, 11, 11);
            }

            var hIcon = bmp.GetHicon();
            try
            {
                using var tmp = Icon.FromHandle(hIcon);
                return (Icon)tmp.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
        catch
        {
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void ShowBalloonFallback(string title, string message, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Info)
    {
        if (_notifyIcon is null) return;
        try
        {
            _notifyIcon.ShowBalloonTip(3500, title, message, icon);
        }
        catch
        {
            // Ignore tray balloon issues
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_languageSubscribed)
        {
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            _languageSubscribed = false;
        }
        if (_notifyIcon is not null)
        {
            var oldMenu = _notifyIcon.ContextMenuStrip;
            _notifyIcon.ContextMenuStrip = null;
            oldMenu?.Dispose();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        _recordingIcon?.Dispose();
        _recordingIcon = null;
        _ownedIcon?.Dispose();
        _ownedIcon = null;
    }
}
