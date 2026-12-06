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
using UniversalVideoDownloader.Infrastructure.Media;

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

    // Windows 11 Snap Layouts WndProc constants
    private const int WM_ACTIVATE = 0x0006;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_NCLBUTTONUP = 0x00A2;
    private const int WM_NCMOUSELEAVE = 0x02A2;
    private const int HTMAXBUTTON = 9;

    private HwndSource? _hwndSource;
    private bool _isMaxButtonNcHover;
    private bool _isMaxButtonNcPressed;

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
        // Register SourceInitialized BEFORE InitializeComponent() so our WndProc hook sits ahead of
        // WindowChromeWorker and can return HTMAXBUTTON (9) for native Windows 11 Snap Layouts.
        SourceInitialized += OnSourceInitialized;
        InitializeComponent();

        _viewModel = viewModel;
        _settingsService = settingsService;
        _themeManager = themeManager;
        _clipboardMonitor = clipboardMonitor;
        _trayIcon = trayIcon;
        _notifications = notifications;

        DataContext = viewModel;
        RestoreWindowPlacement();

        Loaded += OnLoaded;
        Closed += OnClosed;
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // Strip WS_SYSMENU so Windows 11 DWM never paints ghost native (- [] X) caption icons behind our custom buttons
        // while keeping WS_MAXIMIZEBOX intact for Windows 11 Snap Layouts via HTMAXBUTTON.
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var style = GetWindowLong(hwnd, GWL_STYLE);
            SetWindowLong(hwnd, GWL_STYLE, style & ~WS_SYSMENU);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);

            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WndProc);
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

        _viewModel.BringToForegroundRequested += (_, _) => Dispatcher.Invoke(BringToForeground);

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

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                if (IsPointOverMaximizeButton(lParam))
                {
                    SetMaxButtonNcState(hover: true, pressed: null);
                    handled = true;
                    return new IntPtr(HTMAXBUTTON);
                }
                if (_isMaxButtonNcHover || _isMaxButtonNcPressed)
                {
                    SetMaxButtonNcState(hover: false, pressed: false);
                }
                break;

            case WM_NCLBUTTONDOWN:
                if (wParam.ToInt32() == HTMAXBUTTON)
                {
                    SetMaxButtonNcState(hover: true, pressed: true);
                    handled = true;
                    return IntPtr.Zero;
                }
                break;

            case WM_NCLBUTTONUP:
                if (wParam.ToInt32() == HTMAXBUTTON)
                {
                    var wasPressed = _isMaxButtonNcPressed;
                    SetMaxButtonNcState(hover: false, pressed: false);
                    if (wasPressed)
                    {
                        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                    }
                    handled = true;
                    return IntPtr.Zero;
                }
                break;

            case WM_NCMOUSELEAVE:
                if (_isMaxButtonNcHover || _isMaxButtonNcPressed)
                {
                    SetMaxButtonNcState(hover: false, pressed: false);
                }
                break;

            case WM_ACTIVATE:
                if ((wParam.ToInt64() & 0xFFFF) == 0 && (_isMaxButtonNcHover || _isMaxButtonNcPressed))
                {
                    SetMaxButtonNcState(hover: false, pressed: false);
                }
                break;
        }

        return IntPtr.Zero;
    }

    private bool IsPointOverMaximizeButton(IntPtr lParam)
    {
        if (MaximizeRestoreButton is null ||
            !MaximizeRestoreButton.IsVisible ||
            MaximizeRestoreButton.ActualWidth <= 0 ||
            MaximizeRestoreButton.ActualHeight <= 0)
        {
            return false;
        }

        if (_viewModel.IsAppUpdatePromptVisible ||
            _viewModel.IsPowerCountdownVisible ||
            _viewModel.Home.IsPlatformsDialogOpen)
        {
            return false;
        }

        try
        {
            var raw = lParam.ToInt64();
            var screenX = (short)(raw & 0xFFFF);
            var screenY = (short)((raw >> 16) & 0xFFFF);

            var topLeft = MaximizeRestoreButton.PointToScreen(new Point(0, 0));
            var bottomRight = MaximizeRestoreButton.PointToScreen(new Point(MaximizeRestoreButton.ActualWidth, MaximizeRestoreButton.ActualHeight));

            return screenX >= topLeft.X && screenX <= bottomRight.X &&
                   screenY >= topLeft.Y && screenY <= bottomRight.Y;
        }
        catch
        {
            return false;
        }
    }

    private void SetMaxButtonNcState(bool hover, bool? pressed)
    {
        if (MaximizeRestoreButton is null)
            return;

        if (_isMaxButtonNcHover != hover)
        {
            _isMaxButtonNcHover = hover;
            CaptionButtonState.SetIsNcHover(MaximizeRestoreButton, hover);
        }

        if (pressed.HasValue && _isMaxButtonNcPressed != pressed.Value)
        {
            _isMaxButtonNcPressed = pressed.Value;
            CaptionButtonState.SetIsNcPressed(MaximizeRestoreButton, pressed.Value);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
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

            case Key.K:
                _viewModel.SelectedTabIndex = 3;
                e.Handled = true;
                break;

            case Key.OemComma:
                _viewModel.SelectedTabIndex = 4;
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
        if (FileDragOutHelper.IsInternalDragActive)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Any(LocalMediaConverterService.IsSupportedMediaFile))
        {
            e.Effects = DragDropEffects.Copy;
            DropOverlayText.Text = LocalizationService.Instance["Home_DropMediaHint"];
            DropOverlay.Visibility = Visibility.Visible;
        }
        else if (e.Data.GetDataPresent(DataFormats.UnicodeText) ||
                 e.Data.GetDataPresent(DataFormats.Text) ||
                 e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DropOverlayText.Text = LocalizationService.Instance["Home_DropHint"];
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
        if (FileDragOutHelper.IsInternalDragActive)
            return;

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] droppedFiles)
        {
            var localMedia = droppedFiles
                .Where(f => File.Exists(f) && LocalMediaConverterService.IsSupportedMediaFile(f))
                .ToList();

            if (localMedia.Count > 0)
            {
                _viewModel.SelectedTabIndex = 3; // Converter tab
                await _viewModel.Converter.AddFilesAsync(localMedia);
                return;
            }
        }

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
