using Microsoft.Toolkit.Uwp.Notifications;
using UniversalVideoDownloader.Core.Interfaces;
using Forms = System.Windows.Forms;

namespace UniversalVideoDownloader.App.Services;

public sealed class NotificationService : IDisposable
{
    private readonly ISettingsService _settings;
    private readonly TrayIconService _tray;
    private readonly IDiagnosticsLogger _logger;
    private bool _subscribed;

    public event EventHandler<(string Action, string Payload)>? ToastActionInvoked;

    public NotificationService(ISettingsService settings, TrayIconService tray, IDiagnosticsLogger logger)
    {
        _settings = settings;
        _tray = tray;
        _logger = logger;
    }

    public void Initialize()
    {
        if (_subscribed) return;
        _subscribed = true;
        try
        {
            ToastNotificationManagerCompat.OnActivated += OnToastActivated;
        }
        catch (Exception ex)
        {
            _logger.Warn("Notifications", $"WinRT toast activation hook unavailable: {ex.Message}");
        }
    }

    public void ShowBrowserDownloadStarted(string title, string formatLabel, string qualityLabel)
    {
        if (!_settings.Current.EnableNotifications) return;
        var loc = LocalizationService.Instance;
        var header = loc["Notif_BrowserDownloadStarted"];
        var detail = string.IsNullOrWhiteSpace(qualityLabel)
            ? $"{title} ({formatLabel})"
            : $"{title} ({qualityLabel} · {formatLabel})";

        try
        {
            new ToastContentBuilder()
                .AddText(header)
                .AddText(detail)
                .Show();
        }
        catch
        {
            _tray.ShowBalloonFallback(header, detail, Forms.ToolTipIcon.Info);
        }
    }

    public void ShowDownloadCompleted(string title, string? filePath)
    {
        if (!_settings.Current.EnableNotifications) return;
        var loc = LocalizationService.Instance;

        try
        {
            var builder = new ToastContentBuilder()
                .AddText(loc["Notif_DownloadComplete"])
                .AddText(title);

            if (!string.IsNullOrWhiteSpace(filePath))
            {
                builder
                    .AddButton(new ToastButton()
                        .SetContent(loc["Action_OpenFile"])
                        .AddArgument("action", "open_file")
                        .AddArgument("payload", filePath))
                    .AddButton(new ToastButton()
                        .SetContent(loc["Action_OpenFolder"])
                        .AddArgument("action", "open_folder")
                        .AddArgument("payload", filePath));
            }

            builder.Show();
        }
        catch
        {
            _tray.ShowBalloonFallback(loc["Notif_DownloadComplete"], title, Forms.ToolTipIcon.Info);
        }
    }

    public void ShowConversionCompleted(int completedCount, string? firstOutputPath)
    {
        if (!_settings.Current.EnableNotifications || completedCount <= 0) return;
        var loc = LocalizationService.Instance;
        var title = loc["Notif_ConversionComplete"];
        var body = loc.Format("Notif_ConversionCompleteBody", completedCount);

        try
        {
            var builder = new ToastContentBuilder()
                .AddText(title)
                .AddText(body);

            if (!string.IsNullOrWhiteSpace(firstOutputPath))
            {
                builder
                    .AddButton(new ToastButton()
                        .SetContent(loc["Action_OpenFile"])
                        .AddArgument("action", "open_file")
                        .AddArgument("payload", firstOutputPath))
                    .AddButton(new ToastButton()
                        .SetContent(loc["Action_OpenFolder"])
                        .AddArgument("action", "open_folder")
                        .AddArgument("payload", firstOutputPath));
            }

            builder.Show();
        }
        catch
        {
            _tray.ShowBalloonFallback(title, body, Forms.ToolTipIcon.Info);
        }
    }

    public void ShowMinimizedToTrayHint()
    {
        var loc = LocalizationService.Instance;
        var title = loc["Tray_MinimizedTitle"];
        var body = loc["Tray_MinimizedBody"];
        _tray.ShowBalloonFallback(title, body, Forms.ToolTipIcon.Info);
    }

    public void ShowCaptureNotification(string title, string message)
    {
        if (!_settings.Current.EnableNotifications) return;
        try
        {
            new ToastContentBuilder()
                .AddText(title)
                .AddText(message)
                .Show();
        }
        catch
        {
            _tray.ShowBalloonFallback(title, message, Forms.ToolTipIcon.Info);
        }
    }

    public void ShowDownloadFailed(string title, string reason)
    {
        if (!_settings.Current.EnableNotifications) return;
        var loc = LocalizationService.Instance;

        try
        {
            new ToastContentBuilder()
                .AddText(loc["Notif_DownloadFailed"])
                .AddText($"{title} — {reason}")
                .Show();
        }
        catch
        {
            _tray.ShowBalloonFallback(loc["Notif_DownloadFailed"], $"{title}: {reason}", Forms.ToolTipIcon.Warning);
        }
    }

    public void ShowClipboardLinkDetected(string platformName, string url)
    {
        if (!_settings.Current.EnableNotifications) return;
        var loc = LocalizationService.Instance;
        var header = loc.Format("Notif_ClipboardDetected", platformName);

        try
        {
            new ToastContentBuilder()
                .AddText(header)
                .AddText(loc["Notif_ClipboardBody"])
                .AddButton(new ToastButton()
                    .SetContent(loc["Home_Analyze"])
                    .AddArgument("action", "analyze_url")
                    .AddArgument("payload", url))
                .AddButton(new ToastButton()
                    .SetContent(loc["Preview_DownloadNow"])
                    .AddArgument("action", "quick_download_url")
                    .AddArgument("payload", url))
                .Show();
        }
        catch
        {
            _tray.ShowBalloonFallback(header, url, Forms.ToolTipIcon.Info);
        }
    }

    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat e)
    {
        try
        {
            var args = ToastArguments.Parse(e.Argument);
            if (args.TryGetValue("action", out var action) && args.TryGetValue("payload", out var payload))
            {
                ToastActionInvoked?.Invoke(this, (action, payload));
            }
        }
        catch
        {
            // Ignore malformed toast arguments
        }
    }

    public void Dispose()
    {
        if (_subscribed)
        {
            try { ToastNotificationManagerCompat.OnActivated -= OnToastActivated; } catch { }
            _subscribed = false;
        }
    }
}
