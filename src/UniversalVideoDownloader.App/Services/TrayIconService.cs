using System.Drawing;
using System.Windows;
using Forms = System.Windows.Forms;

namespace UniversalVideoDownloader.App.Services;

public sealed class TrayIconService : IDisposable
{
    private Forms.NotifyIcon? _notifyIcon;
    private Icon? _ownedIcon;
    private bool _disposed;
    private bool _languageSubscribed;

    public event EventHandler? OpenRequested;
    public event EventHandler? PasteAnalyzeRequested;
    public event EventHandler? PauseAllRequested;
    public event EventHandler? ResumeAllRequested;
    public event EventHandler? ExitRequested;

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

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = icon ?? SystemIcons.Application,
            Text = "down2u — From the internet, straight to you.",
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        RebuildMenu();
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        _languageSubscribed = true;
    }

    private void OnLanguageChanged(object? sender, string language) => RebuildMenu();

    public void RebuildMenu()
    {
        if (_notifyIcon is null) return;
        var loc = LocalizationService.Instance;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(loc["Tray_Show"], null, (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(loc["Tray_PasteAnalyze"], null, (_, _) => PasteAnalyzeRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(loc["Downloads_PauseAll"], null, (_, _) => PauseAllRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(loc["Downloads_ResumeAll"], null, (_, _) => ResumeAllRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(loc["Tray_Exit"], null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        var oldMenu = _notifyIcon.ContextMenuStrip;
        _notifyIcon.ContextMenuStrip = menu;
        oldMenu?.Dispose();
    }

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
        _ownedIcon?.Dispose();
        _ownedIcon = null;
    }
}
