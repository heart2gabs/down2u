using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ISettingsService _settingsService;
    private readonly ThemeManager _themeManager;
    private readonly ClipboardMonitorService _clipboardMonitor;
    private readonly TrayIconService _trayIcon;
    private readonly NotificationService _notifications;

    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private const int GWL_STYLE = -16;
    private const int WS_SYSMENU = 0x00080000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_FRAMECHANGED = 0x0020;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    public bool AllowTrueClose { get; set; }
    public bool StartHiddenInTray { get; set; }

    public MainWindow(
        MainViewModel viewModel,
        ISettingsService settingsService,
        ThemeManager themeManager,
        ClipboardMonitorService clipboardMonitor,
        TrayIconService trayIcon,
        NotificationService notifications)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _settingsService = settingsService;
        _themeManager = themeManager;
        _clipboardMonitor = clipboardMonitor;
        _trayIcon = trayIcon;
        _notifications = notifications;

        DataContext = viewModel;
        RestoreWindowPlacement();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // Strip WS_SYSMENU so Windows 11 DWM never paints ghost native (- [] X) caption icons behind our custom buttons
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var style = GetWindowLong(hwnd, GWL_STYLE);
            SetWindowLong(hwnd, GWL_STYLE, style & ~WS_SYSMENU);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
        }

        var s = _settingsService.Current;
        _themeManager.ApplyTheme(s.Theme, s.AccentColorHex, this);
        _clipboardMonitor.Attach(this);
        _clipboardMonitor.SetEnabled(s.EnableClipboardMonitor);
        _clipboardMonitor.CompatibleUrlDetected += async (_, payload) =>
        {
            await Dispatcher.InvokeAsync(async () =>
            {
                await _viewModel.HandleClipboardDetectedAsync(payload.Url, payload.Platform);
            });
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateResponsiveSidebar();
        UpdateWindowCaptionState();
        LocalizationService.Instance.LanguageChanged += (_, _) => Dispatcher.BeginInvoke(UpdateWindowCaptionState);
        if (Application.Current is not null)
        {
            Application.Current.SessionEnding += (_, _) => AllowTrueClose = true;
        }
        _trayIcon.Initialize();
        _notifications.Initialize();

        _trayIcon.OpenRequested += (_, _) => Dispatcher.Invoke(BringToForeground);
        _trayIcon.PasteAnalyzeRequested += (_, _) => Dispatcher.Invoke(async () =>
        {
            BringToForeground();
            _viewModel.SelectedTabIndex = 0;
            await _viewModel.Home.PasteAndOptionallyAnalyzeCommand.ExecuteAsync(null);
        });
        _trayIcon.PauseAllRequested += (_, _) => Dispatcher.Invoke(() => _viewModel.Downloads.PauseAllCommand.Execute(null));
        _trayIcon.ResumeAllRequested += (_, _) => Dispatcher.Invoke(() => _viewModel.Downloads.ResumeAllCommand.Execute(null));
        _trayIcon.ExitRequested += (_, _) => Dispatcher.Invoke(() =>
        {
            AllowTrueClose = true;
            Close();
        });

        _viewModel.RequestAppExitForUpdate += (_, _) => Dispatcher.Invoke(() =>
        {
            AllowTrueClose = true;
            Close();
        });

        _notifications.ToastActionInvoked += (_, eArgs) => Dispatcher.Invoke(async () =>
        {
            if (eArgs.Action is "analyze_url" or "quick_download_url")
                BringToForeground();
            await _viewModel.HandleToastActionAsync(eArgs.Action, eArgs.Payload);
        });

        if (!StartHiddenInTray)
        {
            // Defend against parent installers (/SILENT or hidden shells) passing STARTUPINFO.wShowWindow = SW_HIDE
            _ = Dispatcher.BeginInvoke(EnsureVisibleAndActive, DispatcherPriority.Loaded);
        }

        await _viewModel.InitializeAsync();
    }

    public void BringToForeground()
    {
        StartHiddenInTray = false;
        EnsureVisibleAndActive();
    }

    private void EnsureVisibleAndActive()
    {
        ShowInTaskbar = true;

        if (!IsVisible || Visibility != Visibility.Visible)
        {
            Visibility = Visibility.Visible;
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_RESTORE);
            }
            else if (!IsWindowVisible(hwnd))
            {
                ShowWindow(hwnd, SW_SHOW);
            }

            SetForegroundWindow(hwnd);
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            Dispatcher.BeginInvoke(() =>
            {
                var s = _settingsService.Current;
                if (s.Theme == AppThemeMode.System || s.AccentColorHex.Equals("System", StringComparison.OrdinalIgnoreCase))
                {
                    _themeManager.ApplyTheme(s.Theme, s.AccentColorHex, this);
                }
            });
        }
    }

    private void MainWindow_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveSidebar();
    }

    private void UpdateResponsiveSidebar()
    {
        var compact = ActualWidth < 920;
        _viewModel.IsCompactSidebar = compact;
        SidebarColumn.Width = new GridLength(compact ? 64 : 256);
    }

    private void MainWindow_OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            // Prevent window content clipping beyond monitor work area when maximized with WindowChrome
            RootLayout.Margin = new Thickness(7);
        }
        else
        {
            RootLayout.Margin = new Thickness(0);
        }

        UpdateWindowCaptionState();
    }

    private void UpdateWindowCaptionState()
    {
        if (MaximizeRestoreGlyph is null || MaximizeRestoreButton is null)
            return;

        var isMax = WindowState == WindowState.Maximized;
        MaximizeRestoreGlyph.Text = isMax ? "\uE923" : "\uE922";
        var tip = LocalizationService.Instance[isMax ? "Window_Restore" : "Window_Maximize"];
        MaximizeRestoreButton.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(MaximizeRestoreButton, tip);
    }

    private void MinimizeButton_OnClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeRestoreButton_OnClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        SaveWindowPlacement();

        if (!AllowTrueClose && _settingsService.Current.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
    }

    private void MainWindow_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
            return;

        switch (e.Key)
        {
            case Key.N:
                _viewModel.SelectedTabIndex = 0;
                HomeViewControl.FocusUrlInput();
                e.Handled = true;
                break;

            case Key.J:
                _viewModel.SelectedTabIndex = 1;
                e.Handled = true;
                break;

            case Key.H:
                _viewModel.SelectedTabIndex = 2;
                e.Handled = true;
                break;

            case Key.OemComma:
                _viewModel.SelectedTabIndex = 3;
                e.Handled = true;
                break;

            case Key.F:
                if (_viewModel.SelectedTabIndex == 1)
                    DownloadsViewControl.FocusSearch();
                else if (_viewModel.SelectedTabIndex == 2)
                    HistoryViewControl.FocusSearch();
                else
                {
                    _viewModel.SelectedTabIndex = 0;
                    HomeViewControl.FocusUrlInput();
                }
                e.Handled = true;
                break;

            case Key.V:
                if (Keyboard.FocusedElement is not TextBox)
                {
                    _viewModel.SelectedTabIndex = 0;
                    _ = _viewModel.Home.PasteAndOptionallyAnalyzeCommand.ExecuteAsync(null);
                    e.Handled = true;
                }
                break;
        }
    }

    private void MainWindow_OnDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.UnicodeText) ||
            e.Data.GetDataPresent(DataFormats.Text) ||
            e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DropOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void MainWindow_OnDragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void MainWindow_OnDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;

        string? droppedText = null;
        if (e.Data.GetDataPresent(DataFormats.UnicodeText))
        {
            droppedText = e.Data.GetData(DataFormats.UnicodeText) as string;
        }
        else if (e.Data.GetDataPresent(DataFormats.Text))
        {
            droppedText = e.Data.GetData(DataFormats.Text) as string;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
                 e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            var collected = new List<string>();
            foreach (var file in files.Take(10))
            {
                if (File.Exists(file) &&
                    (file.EndsWith(".url", StringComparison.OrdinalIgnoreCase) ||
                     file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
                {
                    try { collected.Add(await File.ReadAllTextAsync(file)); } catch { }
                }
            }
            droppedText = string.Join(Environment.NewLine, collected);
        }

        if (string.IsNullOrWhiteSpace(droppedText))
            return;

        var urls = UrlValidator.ExtractValidUrls(droppedText);
        if (urls.Count == 0)
            return;

        _viewModel.SelectedTabIndex = 0;
        if (urls.Count == 1)
        {
            await _viewModel.Home.AnalyzeUrlExternalAsync(urls[0].AbsoluteUri);
        }
        else
        {
            _viewModel.Home.IsBatchPanelOpen = true;
            _viewModel.Home.BatchUrlsText = string.Join(Environment.NewLine, urls.Select(u => u.AbsoluteUri));
        }
    }

    private void RestoreWindowPlacement()
    {
        var s = _settingsService.Current;
        Width = Math.Clamp(s.WindowWidth, MinWidth, SystemParameters.VirtualScreenWidth);
        Height = Math.Clamp(s.WindowHeight, MinHeight, SystemParameters.VirtualScreenHeight);

        if (s.WindowLeft.HasValue && s.WindowTop.HasValue)
        {
            var minX = SystemParameters.VirtualScreenLeft;
            var minY = SystemParameters.VirtualScreenTop;
            var maxX = minX + SystemParameters.VirtualScreenWidth - 180;
            var maxY = minY + SystemParameters.VirtualScreenHeight - 120;

            Left = Math.Clamp(s.WindowLeft.Value, minX, Math.Max(minX, maxX));
            Top = Math.Clamp(s.WindowTop.Value, minY, Math.Max(minY, maxY));
            WindowStartupLocation = WindowStartupLocation.Manual;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (s.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SaveWindowPlacement()
    {
        var s = _settingsService.Current;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (bounds.Width >= MinWidth && bounds.Height >= MinHeight)
        {
            s.WindowWidth = bounds.Width;
            s.WindowHeight = bounds.Height;
            s.WindowLeft = bounds.Left;
            s.WindowTop = bounds.Top;
        }
        s.WindowMaximized = WindowState == WindowState.Maximized;
        _ = _settingsService.SaveAsync(s);
    }
}
