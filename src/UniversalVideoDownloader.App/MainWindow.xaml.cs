using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Microsoft.Win32;
using UniversalVideoDownloader.App.Controls;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;
using UniversalVideoDownloader.App.Views;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Media;
using Forms = System.Windows.Forms;

namespace UniversalVideoDownloader.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ISettingsService _settingsService;
    private readonly ThemeManager _themeManager;
    private readonly ClipboardMonitorService _clipboardMonitor;
    private readonly TrayIconService _trayIcon;
    private readonly CaptureCoordinatorService _captureCoordinator;
    private readonly NotificationService _notifications;

    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private const int GWL_STYLE = -16;
    private const int WS_SYSMENU = 0x00080000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_FRAMECHANGED = 0x0020;

    // Windows 11 Snap Layouts & System Menu WndProc constants
    private const int WM_ACTIVATE = 0x0006;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_NCLBUTTONUP = 0x00A2;
    private const int WM_NCRBUTTONUP = 0x00A5;
    private const int WM_NCMOUSELEAVE = 0x02A2;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int HTCAPTION = 2;
    private const int HTMAXBUTTON = 9;
    private const int SC_MOVE = 0xF010;
    private const int SC_MINIMIZE = 0xF020;
    private const int SC_MAXIMIZE = 0xF030;
    private const int SC_RESTORE = 0xF120;
    private const int SC_CLOSE = 0xF060;
    private const int SM_CXSIZEFRAME = 32;
    private const int SM_CYSIZEFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;

    private HwndSource? _hwndSource;
    private bool _isMaxButtonNcHover;
    private bool _isMaxButtonNcPressed;
    private bool _shownTrayHintThisSession;
    private bool _isExitingForUpdate;
    private bool _isSessionEnding;
    private DropPayloadKind? _cachedDragKind;

    // Lazily created primary tab views (instantiated on first visit and cached inside TabViewsHost)
    private DownloadsView? _downloadsView;
    private HistoryView? _historyView;
    private ConverterView? _converterView;
    private ToolsView? _toolsView;
    private CaptureHubView? _captureHubView;
    private SettingsView? _settingsView;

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

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    private const string SidebarNavDragFormat = "down2u.SidebarNavId";
    private readonly Dictionary<string, RadioButton> _primaryNavButtonsById = new(StringComparer.OrdinalIgnoreCase);
    private Point? _navDragStartPoint;
    private RadioButton? _navDragButton;
    private bool _isReorderingSidebarNav;

    public bool AllowTrueClose { get; set; }
    public bool StartHiddenInTray { get; set; }

    public MainWindow(
        MainViewModel viewModel,
        ISettingsService settingsService,
        ThemeManager themeManager,
        ClipboardMonitorService clipboardMonitor,
        TrayIconService trayIcon,
        CaptureCoordinatorService captureCoordinator,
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
        _captureCoordinator = captureCoordinator;
        _notifications = notifications;

        DataContext = viewModel;
        InitializeSidebarNavReordering();
        _viewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        EnsureTabViewCreated(_viewModel.SelectedTabIndex);
        RestoreWindowPlacement();

        Loaded += OnLoaded;
        Closed += OnClosed;
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        _settingsService.SettingsChanged += OnSettingsChangedForSidebar;
    }

    private void InitializeSidebarNavReordering()
    {
        _primaryNavButtonsById["home"] = NavHomeBtn;
        _primaryNavButtonsById["downloads"] = NavDownloadsBtn;
        _primaryNavButtonsById["history"] = NavHistoryBtn;
        _primaryNavButtonsById["converter"] = NavConverterBtn;
        _primaryNavButtonsById["tools"] = NavToolsBtn;
        _primaryNavButtonsById["capture"] = NavCaptureHubBtn;

        ApplySidebarNavOrder(_settingsService.Current.SidebarNavOrder);
    }

    private void OnSettingsChangedForSidebar(object? sender, AppSettings settings)
    {
        Dispatcher.BeginInvoke(() => ApplySidebarNavOrder(settings.SidebarNavOrder));
    }

    private void ApplySidebarNavOrder(IEnumerable<string>? rawOrder)
    {
        if (PrimaryNavPanel is null || _primaryNavButtonsById.Count == 0)
            return;

        var normalized = SidebarNavOrderHelper.NormalizeOrder(rawOrder);
        var currentIds = PrimaryNavPanel.Children
            .OfType<RadioButton>()
            .Select(b => b.Tag as string ?? string.Empty)
            .ToList();
        if (currentIds.SequenceEqual(normalized, StringComparer.OrdinalIgnoreCase))
            return;

        PrimaryNavPanel.Children.Clear();
        for (var i = 0; i < normalized.Count; i++)
        {
            if (i == 3 && NavSectionSeparator is not null)
                PrimaryNavPanel.Children.Add(NavSectionSeparator);
            if (_primaryNavButtonsById.TryGetValue(normalized[i], out var btn))
                PrimaryNavPanel.Children.Add(btn);
        }
    }

    private void PrimaryNav_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var btn = FindNavRadioButton(e.OriginalSource as DependencyObject);
        if (btn is not null && btn.Tag is string)
        {
            _navDragStartPoint = e.GetPosition(PrimaryNavPanel);
            _navDragButton = btn;
        }
        else
        {
            _navDragStartPoint = null;
            _navDragButton = null;
        }
    }

    private void PrimaryNav_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _navDragStartPoint = null;
        _navDragButton = null;
    }

    private void PrimaryNav_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _navDragButton is null || _navDragStartPoint is null)
            return;

        var pos = e.GetPosition(PrimaryNavPanel);
        var dy = Math.Abs(pos.Y - _navDragStartPoint.Value.Y);
        var dx = Math.Abs(pos.X - _navDragStartPoint.Value.X);
        if (dy < SystemParameters.MinimumVerticalDragDistance && dx < SystemParameters.MinimumHorizontalDragDistance)
            return;

        var draggedBtn = _navDragButton;
        var navId = draggedBtn.Tag as string;
        _navDragStartPoint = null;
        _navDragButton = null;

        if (string.IsNullOrWhiteSpace(navId))
            return;

        _isReorderingSidebarNav = true;
        draggedBtn.Opacity = 0.42;
        try
        {
            var data = new DataObject(SidebarNavDragFormat, navId);
            DragDrop.DoDragDrop(draggedBtn, data, DragDropEffects.Move);
        }
        catch { }
        finally
        {
            _isReorderingSidebarNav = false;
            draggedBtn.Opacity = 1.0;
            NavDropIndicator.Visibility = Visibility.Collapsed;
        }
    }

    private void PrimaryNav_OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(SidebarNavDragFormat))
            return;

        var pos = e.GetPosition(PrimaryNavPanel);
        if (ResolveSidebarDropTarget(pos, out var targetBtn, out var insertAfter, out var indicatorY))
        {
            NavDropIndicator.Margin = new Thickness(12, Math.Max(0, indicatorY - 1.5), 12, 0);
            NavDropIndicator.Visibility = Visibility.Visible;
            e.Effects = DragDropEffects.Move;
        }
        else
        {
            NavDropIndicator.Visibility = Visibility.Collapsed;
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void PrimaryNav_OnDragLeave(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(SidebarNavDragFormat))
            return;

        var pos = e.GetPosition(PrimaryNavHost);
        if (pos.X < 0 || pos.Y < 0 || pos.X > PrimaryNavHost.ActualWidth || pos.Y > PrimaryNavHost.ActualHeight)
            NavDropIndicator.Visibility = Visibility.Collapsed;
    }

    private void PrimaryNav_OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(SidebarNavDragFormat))
            return;

        NavDropIndicator.Visibility = Visibility.Collapsed;
        e.Handled = true;

        var sourceId = e.Data.GetData(SidebarNavDragFormat) as string;
        if (string.IsNullOrWhiteSpace(sourceId))
            return;

        var pos = e.GetPosition(PrimaryNavPanel);
        if (!ResolveSidebarDropTarget(pos, out var targetBtn, out var insertAfter, out _) ||
            targetBtn?.Tag is not string targetId)
        {
            return;
        }

        var updated = SidebarNavOrderHelper.Reorder(_settingsService.Current.SidebarNavOrder, sourceId, targetId, insertAfter);
        ApplySidebarNavOrder(updated);
        _settingsService.Current.SidebarNavOrder = updated;
        _ = _settingsService.SaveSilentAsync(_settingsService.Current);
    }

    private bool ResolveSidebarDropTarget(
        Point panelPos,
        out RadioButton? targetBtn,
        out bool insertAfter,
        out double indicatorY)
    {
        targetBtn = null;
        insertAfter = false;
        indicatorY = 0;

        var buttons = PrimaryNavPanel.Children.OfType<RadioButton>().ToList();
        if (buttons.Count == 0)
            return false;

        RadioButton? nearest = null;
        var bestDist = double.MaxValue;
        Rect nearestBounds = default;

        foreach (var b in buttons)
        {
            var topLeft = b.TranslatePoint(new Point(0, 0), PrimaryNavPanel);
            var rect = new Rect(topLeft, new Size(b.ActualWidth, b.ActualHeight));
            var midY = rect.Top + rect.Height / 2.0;
            var dist = Math.Abs(panelPos.Y - midY);
            if (dist < bestDist)
            {
                bestDist = dist;
                nearest = b;
                nearestBounds = rect;
            }
        }

        if (nearest is null)
            return false;

        targetBtn = nearest;
        insertAfter = panelPos.Y >= nearestBounds.Top + nearestBounds.Height / 2.0;
        indicatorY = insertAfter ? nearestBounds.Bottom : nearestBounds.Top;
        return true;
    }

    private RadioButton? FindNavRadioButton(DependencyObject? origin)
    {
        var current = origin;
        while (current is not null && !ReferenceEquals(current, PrimaryNavPanel))
        {
            if (current is RadioButton rb)
                return rb;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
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
        _clipboardMonitor.CompatibleUrlDetected += (_, payload) =>
        {
            _ = Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await _viewModel.HandleClipboardDetectedAsync(payload.Url, payload.Platform);
                }
                catch
                {
                    // Non-fatal clipboard handler failure
                }
            });
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateResponsiveSidebar();
        UpdateMaximizedPadding();
        UpdateWindowCaptionState();
        LocalizationService.Instance.LanguageChanged += (_, _) => Dispatcher.BeginInvoke(UpdateWindowCaptionState);
        if (Application.Current is not null)
        {
            Application.Current.SessionEnding += (_, _) =>
            {
                _isSessionEnding = true;
                AllowTrueClose = true;
            };
        }
        _trayIcon.Initialize();
        _notifications.Initialize();

        _trayIcon.OpenRequested += (_, _) => Dispatcher.BeginInvoke(BringToForeground);
        _trayIcon.PasteAnalyzeRequested += (_, _) => _ = Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                BringToForeground();
                _viewModel.SelectedTabIndex = 0;
                await _viewModel.Home.PasteAndOptionallyAnalyzeCommand.ExecuteAsync(null);
            }
            catch
            {
                // Non-fatal tray paste action failure
            }
        });
        _trayIcon.PauseAllRequested += (_, _) => Dispatcher.BeginInvoke(() => _viewModel.Downloads.PauseAllCommand.Execute(null));
        _trayIcon.ResumeAllRequested += (_, _) => Dispatcher.BeginInvoke(() => _viewModel.Downloads.ResumeAllCommand.Execute(null));
        _trayIcon.CaptureRegionRequested += (_, _) => _ = Dispatcher.BeginInvoke(() => _captureCoordinator.StartRegionCaptureAsync());
        _trayIcon.CaptureFullscreenRequested += (_, _) => _ = Dispatcher.BeginInvoke(() => _captureCoordinator.StartFullscreenCaptureAsync(allMonitors: false));
        _trayIcon.CaptureActiveWindowRequested += (_, _) => _ = Dispatcher.BeginInvoke(() => _captureCoordinator.StartActiveWindowCaptureAsync());
        _trayIcon.CaptureDelayedRequested += (_, sec) => _ = Dispatcher.BeginInvoke(() => _captureCoordinator.StartDelayedCaptureAsync(sec));
        _trayIcon.CaptureScrollingRequested += (_, _) => _ = Dispatcher.BeginInvoke(() => _captureCoordinator.StartScrollingCaptureAsync());
        _trayIcon.CaptureRecordScreenRequested += (_, _) => _ = Dispatcher.BeginInvoke(() => _captureCoordinator.StartScreenRecordingAsync());
        _trayIcon.CaptureRecordPauseToggleRequested += (_, _) => Dispatcher.BeginInvoke(() => _captureCoordinator.TogglePauseRecording());
        _trayIcon.CaptureRecordStopRequested += (_, _) => _ = Dispatcher.BeginInvoke(() => _captureCoordinator.StopRecordingAsync());
        _trayIcon.CaptureColorPickerRequested += (_, _) => _ = Dispatcher.BeginInvoke(() => _captureCoordinator.StartColorPickerAsync());
        _trayIcon.CaptureOcrRequested += (_, _) => _ = Dispatcher.BeginInvoke(() => _captureCoordinator.StartInstantOcrAsync());
        _trayIcon.EditClipboardImageRequested += (_, _) => _ = Dispatcher.BeginInvoke(() => _captureCoordinator.StartEditClipboardImageAsync());
        _trayIcon.PinClipboardImageRequested += (_, _) => Dispatcher.BeginInvoke(() => _captureCoordinator.PinClipboardImage());
        _trayIcon.OpenCaptureHubRequested += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            BringToForeground();
            _viewModel.SelectedTabIndex = 5;
        });
        _trayIcon.ExitRequested += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            AllowTrueClose = true;
            Close();
        });

        _viewModel.RequestAppExitForUpdate += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _isExitingForUpdate = true;
            AllowTrueClose = true;
            Close();
        });

        _viewModel.BringToForegroundRequested += (_, _) => Dispatcher.BeginInvoke(BringToForeground);

        _notifications.ToastActionInvoked += (_, eArgs) => _ = Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                if (eArgs.Action is "analyze_url" or "quick_download_url")
                    BringToForeground();
                await _viewModel.HandleToastActionAsync(eArgs.Action, eArgs.Payload);
            }
            catch
            {
                // Non-fatal toast action failure
            }
        });

        if (!StartHiddenInTray)
        {
            // Defend against parent installers (/SILENT or hidden shells) passing STARTUPINFO.wShowWindow = SW_HIDE
            _ = Dispatcher.BeginInvoke(() =>
            {
                EnsureVisibleAndActive();
                if (_viewModel.SelectedTabIndex == 0 && !_viewModel.HasAnyModalOpen)
                {
                    HomeViewControl.FocusUrlInput();
                }
            }, DispatcherPriority.Loaded);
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

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateMaximizedPadding();
        UpdateResponsiveSidebar();
    }

    private void MainWindow_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveSidebar();
    }

    private void UpdateResponsiveSidebar()
    {
        var compact = ActualWidth < 1040;
        _viewModel.IsCompactSidebar = compact;
        SidebarColumn.Width = new GridLength(compact ? 64 : 256);
    }

    private void MainWindow_OnStateChanged(object? sender, EventArgs e)
    {
        UpdateMaximizedPadding();
        UpdateWindowCaptionState();
    }

    private void UpdateMaximizedPadding()
    {
        if (RootLayout is null)
            return;

        if (WindowState == WindowState.Maximized)
        {
            // Calculate exact DWM invisible resize overhang for the current monitor DPI
            var dpi = VisualTreeHelper.GetDpi(this);
            var dpiX = (uint)Math.Max(96, Math.Round(dpi.PixelsPerInchX));
            var dpiY = (uint)Math.Max(96, Math.Round(dpi.PixelsPerInchY));
            int padX, padY;
            try
            {
                var padded = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpiX);
                padX = GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpiX) + padded;
                padY = GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpiY) + padded;
            }
            catch
            {
                var padded = GetSystemMetrics(SM_CXPADDEDBORDER);
                padX = GetSystemMetrics(SM_CXSIZEFRAME) + padded;
                padY = GetSystemMetrics(SM_CYSIZEFRAME) + padded;
            }

            var dipX = Math.Clamp(padX / Math.Max(1.0, dpi.DpiScaleX), 4, 14);
            var dipY = Math.Clamp(padY / Math.Max(1.0, dpi.DpiScaleY), 4, 14);
            RootLayout.Margin = new Thickness(dipX, dipY, dipX, dipY);
        }
        else
        {
            RootLayout.Margin = new Thickness(0);
        }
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

            case WM_NCRBUTTONUP:
                if (wParam.ToInt32() == HTCAPTION)
                {
                    ShowWindowSystemMenu(atMouse: true);
                    handled = true;
                    return IntPtr.Zero;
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
            _viewModel.IsMediaInspectorVisible ||
            _viewModel.MediaViewer.IsVisible ||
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

    private void ShowWindowSystemMenu(bool atMouse)
    {
        var loc = LocalizationService.Instance;
        var hwnd = new WindowInteropHelper(this).Handle;
        var isMax = WindowState == WindowState.Maximized;

        var menu = new ContextMenu();

        var restoreItem = new MenuItem { Header = loc["Window_Restore"], IsEnabled = isMax };
        restoreItem.Click += (_, _) => WindowState = WindowState.Normal;

        var moveItem = new MenuItem { Header = loc["Window_Move"], IsEnabled = !isMax };
        moveItem.Click += (_, _) =>
        {
            if (hwnd != IntPtr.Zero)
                PostMessage(hwnd, WM_SYSCOMMAND, new IntPtr(SC_MOVE), IntPtr.Zero);
        };

        var minItem = new MenuItem { Header = loc["Window_Minimize"] };
        minItem.Click += (_, _) => WindowState = WindowState.Minimized;

        var maxItem = new MenuItem { Header = loc["Window_Maximize"], IsEnabled = !isMax };
        maxItem.Click += (_, _) => WindowState = WindowState.Maximized;

        var closeItem = new MenuItem { Header = loc["Window_Close"] };
        closeItem.Click += (_, _) => Close();

        menu.Items.Add(restoreItem);
        menu.Items.Add(moveItem);
        menu.Items.Add(minItem);
        menu.Items.Add(maxItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(closeItem);

        menu.PlacementTarget = this;
        if (atMouse)
        {
            menu.Placement = PlacementMode.MousePoint;
        }
        else
        {
            menu.Placement = PlacementMode.Relative;
            menu.HorizontalOffset = 12;
            menu.VerticalOffset = 38;
        }
        menu.IsOpen = true;
    }

    private void UpdateModalBackdrop_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) && !_viewModel.IsApplyingAppUpdate)
        {
            _viewModel.DismissAppUpdateCommand.Execute(null);
        }
    }

    private void MediaInspectorBackdrop_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
        {
            _viewModel.CloseMediaInspectorCommand.Execute(null);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _viewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
        _settingsService.SettingsChanged -= OnSettingsChangedForSidebar;
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }

    private FrameworkElement? EnsureTabViewCreated(int tabIndex)
    {
        switch (tabIndex)
        {
            case 0:
                return HomeViewControl;
            case 1:
                if (_downloadsView is null)
                {
                    _downloadsView = new DownloadsView { DataContext = _viewModel.Downloads };
                    InstantTabHost.SetTabKey(_downloadsView, 1);
                    TabViewsHost.Children.Add(_downloadsView);
                }
                return _downloadsView;
            case 2:
                if (_historyView is null)
                {
                    _historyView = new HistoryView { DataContext = _viewModel.History };
                    InstantTabHost.SetTabKey(_historyView, 2);
                    TabViewsHost.Children.Add(_historyView);
                }
                return _historyView;
            case 3:
                if (_converterView is null)
                {
                    _converterView = new ConverterView { DataContext = _viewModel.Converter };
                    InstantTabHost.SetTabKey(_converterView, 3);
                    TabViewsHost.Children.Add(_converterView);
                }
                return _converterView;
            case 4:
                if (_toolsView is null)
                {
                    _toolsView = new ToolsView { DataContext = _viewModel.Tools };
                    InstantTabHost.SetTabKey(_toolsView, 4);
                    TabViewsHost.Children.Add(_toolsView);
                }
                return _toolsView;
            case 5:
                if (_captureHubView is null)
                {
                    _captureHubView = new CaptureHubView { DataContext = _viewModel.CaptureHub };
                    InstantTabHost.SetTabKey(_captureHubView, 5);
                    TabViewsHost.Children.Add(_captureHubView);
                }
                return _captureHubView;
            case 6:
                if (_settingsView is null)
                {
                    _settingsView = new SettingsView { DataContext = _viewModel.Settings };
                    InstantTabHost.SetTabKey(_settingsView, 6);
                    TabViewsHost.Children.Add(_settingsView);
                }
                return _settingsView;
            default:
                return HomeViewControl;
        }
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedTabIndex))
        {
            EnsureTabViewCreated(_viewModel.SelectedTabIndex);
            TabViewsHost.SyncChildrenVisibility();
            ResetAllTabScrollPositions();
        }
    }

    private void ResetAllTabScrollPositions()
    {
        switch (_viewModel.SelectedTabIndex)
        {
            case 0:
                HomeViewControl?.ResetAllScrolls();
                break;
            case 1:
                _downloadsView?.ResetAllScrolls();
                break;
            case 2:
                _historyView?.ResetAllScrolls();
                break;
            case 3:
                _converterView?.ResetAllScrolls();
                break;
            case 4:
                _toolsView?.ResetAllScrolls();
                break;
            case 5:
                _captureHubView?.ResetAllScrolls();
                break;
            case 6:
                _settingsView?.ResetAllScrolls();
                break;
        }
    }

    private void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        // Safety first: never allow a hidden countdown to silently sleep/shut down the PC after clicking X
        if (_viewModel.IsPowerCountdownVisible)
        {
            _viewModel.CancelPowerCountdownIfActive();
        }

        if (!AllowTrueClose && _settingsService.Current.MinimizeToTray)
        {
            _viewModel.Home.StopAudioPreview();
            SaveWindowPlacement(waitForCompletion: false);
            e.Cancel = true;
            Hide();
            if (!_shownTrayHintThisSession)
            {
                _shownTrayHintThisSession = true;
                _notifications.ShowMinimizedToTrayHint();
            }
            return;
        }

        if (!_isSessionEnding && !_isExitingForUpdate && _viewModel.HasActiveOperations)
        {
            // Ensure window is visible before passing 'this' as MessageBox owner when exiting from tray (P2-13)
            if (!IsVisible)
            {
                BringToForeground();
            }

            var loc = LocalizationService.Instance;
            var result = MessageBox.Show(
                this,
                loc.Format("Exit_ConfirmMessage", _viewModel.ActiveOperationsCount),
                loc["Exit_ConfirmTitle"],
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                AllowTrueClose = false;
                return;
            }
        }

        _viewModel.Home.StopAudioPreview();
        SaveWindowPlacement(waitForCompletion: true);
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
    }

    private void MainWindow_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Native-like Alt + Space window menu (since WS_SYSMENU is stripped to prevent DWM ghost icons)
        if (e.Key == Key.System && e.SystemKey == Key.Space)
        {
            ShowWindowSystemMenu(atMouse: false);
            e.Handled = true;
            return;
        }

        // Global Escape handling: close modals, cancel power countdown, clear search, or collapse sub-panels
        if (e.Key == Key.Escape)
        {
            if (_viewModel.IsPowerCountdownVisible)
            {
                _viewModel.CancelPowerCountdownIfActive();
                e.Handled = true;
                return;
            }

            if (_viewModel.MediaViewer.IsVisible)
            {
                _viewModel.MediaViewer.CloseCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (_viewModel.IsMediaInspectorVisible)
            {
                _viewModel.CloseMediaInspectorCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (_viewModel.IsAppUpdatePromptVisible)
            {
                if (!_viewModel.IsApplyingAppUpdate)
                    _viewModel.DismissAppUpdateCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (_viewModel.Home.IsPlatformsDialogOpen)
            {
                _viewModel.Home.IsPlatformsDialogOpen = false;
                e.Handled = true;
                return;
            }

            if (Keyboard.FocusedElement is TextBox focusedTb && !string.IsNullOrEmpty(focusedTb.Text) &&
                (focusedTb.Name == "SearchBox"))
            {
                focusedTb.Clear();
                e.Handled = true;
                return;
            }

            if (_viewModel.SelectedTabIndex == 0)
            {
                if (_viewModel.Home.IsClipPanelOpen)
                {
                    _viewModel.Home.IsClipPanelOpen = false;
                    e.Handled = true;
                    return;
                }
                if (_viewModel.Home.IsDownloadProfileEditorOpen)
                {
                    _viewModel.Home.IsDownloadProfileEditorOpen = false;
                    e.Handled = true;
                    return;
                }
                if (_viewModel.Home.ShowAdvancedAudioParams)
                {
                    _viewModel.Home.ShowAdvancedAudioParams = false;
                    e.Handled = true;
                    return;
                }
                if (_viewModel.Home.IsRefererPanelOpen)
                {
                    _viewModel.Home.IsRefererPanelOpen = false;
                    e.Handled = true;
                    return;
                }
                if (_viewModel.Home.IsBatchPanelOpen)
                {
                    _viewModel.Home.IsBatchPanelOpen = false;
                    e.Handled = true;
                    return;
                }
                if (_viewModel.Home.IsPodcastsPanelOpen)
                {
                    _viewModel.Home.IsPodcastsPanelOpen = false;
                    e.Handled = true;
                    return;
                }
                if (_viewModel.Home.IsQuickToolsDrawerOpen)
                {
                    _viewModel.Home.IsQuickToolsDrawerOpen = false;
                    e.Handled = true;
                    return;
                }
                if (_viewModel.Home.ShowTechnicalDetails)
                {
                    _viewModel.Home.ShowTechnicalDetails = false;
                    e.Handled = true;
                    return;
                }
                if (_viewModel.Home.IsAnalyzing)
                {
                    _viewModel.Home.CancelAnalysisCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
            }
            else if (_viewModel.SelectedTabIndex == 3)
            {
                if (_viewModel.Converter.IsProfileEditorOpen)
                {
                    _viewModel.Converter.IsProfileEditorOpen = false;
                    e.Handled = true;
                    return;
                }
                if (_viewModel.Converter.IsTrimPreviewOpen)
                {
                    _viewModel.Converter.IsTrimPreviewOpen = false;
                    e.Handled = true;
                    return;
                }
            }
            else if (_viewModel.SelectedTabIndex == 4 && !_viewModel.Tools.IsCatalogVisible)
            {
                _viewModel.Tools.BackToCatalogCommand.Execute(null);
                e.Handled = true;
                return;
            }
            return;
        }

        // Media Viewer lightbox keyboard navigation (Left / Right / Space)
        if (_viewModel.MediaViewer.IsVisible)
        {
            if (e.Key == Key.Left)
            {
                _viewModel.MediaViewer.PreviousCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Right)
            {
                _viewModel.MediaViewer.NextCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Space && _viewModel.MediaViewer.IsPlayableMedia)
            {
                _viewModel.MediaViewer.RequestTogglePlayback();
                e.Handled = true;
                return;
            }
            return;
        }

        // Block background Ctrl shortcuts whenever a modal dialog is active
        if (_viewModel.HasAnyModalOpen)
            return;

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

            case Key.T:
                _viewModel.SelectedTabIndex = 4;
                e.Handled = true;
                break;

            case Key.U:
                _viewModel.SelectedTabIndex = 5;
                e.Handled = true;
                break;

            case Key.OemComma:
                _viewModel.SelectedTabIndex = 6;
                e.Handled = true;
                break;

            case Key.F:
                if (_viewModel.SelectedTabIndex == 1 && EnsureTabViewCreated(1) is DownloadsView dlView)
                    dlView.FocusSearch();
                else if (_viewModel.SelectedTabIndex == 2 && EnsureTabViewCreated(2) is HistoryView histView)
                    histView.FocusSearch();
                else if (_viewModel.SelectedTabIndex == 4 && _viewModel.Tools.IsCatalogVisible && EnsureTabViewCreated(4) is ToolsView toolsView)
                    toolsView.FocusSearch();
                else if (_viewModel.SelectedTabIndex == 5 && EnsureTabViewCreated(5) is CaptureHubView capView)
                    capView.FocusSearch();
                else
                {
                    _viewModel.SelectedTabIndex = 0;
                    HomeViewControl.FocusUrlInput();
                }
                e.Handled = true;
                break;

            case Key.V:
                if (_viewModel.SelectedTabIndex == 0 &&
                    Keyboard.FocusedElement is not TextBox &&
                    _viewModel.Home.PasteAndOptionallyAnalyzeCommand.CanExecute(null))
                {
                    _ = _viewModel.Home.PasteAndOptionallyAnalyzeCommand.ExecuteAsync(null);
                    e.Handled = true;
                }
                break;
        }
    }

    private enum DropPayloadKind { None, MediaFiles, ToolsFiles, LinkFiles, Text }

    private DropPayloadKind ClassifyDropData(IDataObject data)
    {
        if (data.GetDataPresent(DataFormats.FileDrop) &&
            data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            if (_viewModel.SelectedTabIndex == 4 && !_viewModel.Tools.IsCatalogVisible)
                return DropPayloadKind.ToolsFiles;

            if (LocalMediaConverterService.ExpandSupportedMediaPaths(files, maxFiles: 1).Count > 0)
                return DropPayloadKind.MediaFiles;

            if (files.Any(f => File.Exists(f) &&
                (f.EndsWith(".url", StringComparison.OrdinalIgnoreCase) ||
                 f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))))
            {
                return DropPayloadKind.LinkFiles;
            }

            return DropPayloadKind.None;
        }

        if (data.GetDataPresent(DataFormats.UnicodeText) || data.GetDataPresent(DataFormats.Text))
            return DropPayloadKind.Text;

        return DropPayloadKind.None;
    }

    private void HandlePreviewDrag(DragEventArgs e, bool isDragEnter)
    {
        if (_isReorderingSidebarNav || e.Data.GetDataPresent(SidebarNavDragFormat))
        {
            _cachedDragKind = null;
            DropOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        if (FileDragOutHelper.IsInternalDragActive || _viewModel.HasAnyModalOpen)
        {
            _cachedDragKind = null;
            e.Effects = DragDropEffects.None;
            DropOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }

        // Compute filesystem-aware ClassifyDropData ONCE on DragEnter and cache for DragOver (P2-03)
        if (isDragEnter || !_cachedDragKind.HasValue)
        {
            _cachedDragKind = ClassifyDropData(e.Data);
        }

        var kind = _cachedDragKind.Value;
        if (kind is DropPayloadKind.MediaFiles or DropPayloadKind.ToolsFiles)
        {
            e.Effects = DragDropEffects.Copy;
            DropOverlayText.Text = LocalizationService.Instance["Home_DropMediaHint"];
            DropOverlay.Visibility = Visibility.Visible;
            e.Handled = true;
        }
        else if (kind is DropPayloadKind.LinkFiles or DropPayloadKind.Text)
        {
            e.Effects = DragDropEffects.Copy;
            DropOverlayText.Text = LocalizationService.Instance["Home_DropHint"];
            DropOverlay.Visibility = Visibility.Visible;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            DropOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
    }

    private void MainWindow_OnPreviewDragEnter(object sender, DragEventArgs e) => HandlePreviewDrag(e, isDragEnter: true);

    private void MainWindow_OnPreviewDragOver(object sender, DragEventArgs e) => HandlePreviewDrag(e, isDragEnter: false);

    private void MainWindow_OnPreviewDragLeave(object sender, DragEventArgs e)
    {
        var pt = e.GetPosition(this);
        if (pt.X <= 2 || pt.Y <= 2 || pt.X >= ActualWidth - 2 || pt.Y >= ActualHeight - 2)
        {
            _cachedDragKind = null;
            DropOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async void MainWindow_OnPreviewDrop(object sender, DragEventArgs e)
    {
        if (_isReorderingSidebarNav || e.Data.GetDataPresent(SidebarNavDragFormat))
        {
            _cachedDragKind = null;
            DropOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        _cachedDragKind = null;
        DropOverlay.Visibility = Visibility.Collapsed;
        if (FileDragOutHelper.IsInternalDragActive || _viewModel.HasAnyModalOpen)
        {
            e.Handled = true;
            return;
        }

        var loc = LocalizationService.Instance;

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] droppedFiles)
        {
            e.Handled = true;
            if (_viewModel.SelectedTabIndex == 4 && !_viewModel.Tools.IsCatalogVisible)
            {
                await _viewModel.Tools.HandleDroppedPathsAsync(droppedFiles);
                return;
            }

            var localMedia = LocalMediaConverterService.ExpandSupportedMediaPaths(droppedFiles);
            if (localMedia.Count > 0)
            {
                _viewModel.SelectedTabIndex = 3; // Converter tab
                await _viewModel.Converter.AddFilesAsync(localMedia);
                return;
            }

            var collected = new List<string>();
            var hadLinkFile = false;
            foreach (var file in droppedFiles.Take(10))
            {
                if (File.Exists(file) &&
                    (file.EndsWith(".url", StringComparison.OrdinalIgnoreCase) ||
                     file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
                {
                    hadLinkFile = true;
                    try { collected.Add(await File.ReadAllTextAsync(file)); } catch { }
                }
            }

            if (!hadLinkFile)
            {
                _viewModel.ShowTransientNotice(loc["Home_DropUnsupported"], isError: true);
                return;
            }

            var fileUrls = UrlValidator.ExtractValidUrls(string.Join(Environment.NewLine, collected));
            if (fileUrls.Count == 0)
            {
                _viewModel.ShowTransientNotice(loc["Home_DropNoValidLinks"], isError: true);
                return;
            }

            await RouteDroppedUrlsAsync(fileUrls);
            return;
        }

        string? droppedText = null;
        if (e.Data.GetDataPresent(DataFormats.UnicodeText))
            droppedText = e.Data.GetData(DataFormats.UnicodeText) as string;
        else if (e.Data.GetDataPresent(DataFormats.Text))
            droppedText = e.Data.GetData(DataFormats.Text) as string;

        if (string.IsNullOrWhiteSpace(droppedText))
        {
            e.Handled = true;
            return;
        }

        var urls = UrlValidator.ExtractValidUrls(droppedText);
        if (urls.Count > 0)
        {
            e.Handled = true;
            await RouteDroppedUrlsAsync(urls);
            return;
        }

        // Allow dropping plain non-URL text into normal TextBoxes; warn if dropped elsewhere
        if (!IsDescendantOfTextBox(e.OriginalSource as DependencyObject))
        {
            e.Handled = true;
            _viewModel.ShowTransientNotice(loc["Home_DropNoValidLinks"], isError: true);
        }
    }

    private async Task RouteDroppedUrlsAsync(IReadOnlyList<Uri> urls)
    {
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

    private static bool IsDescendantOfTextBox(DependencyObject? origin)
    {
        var current = origin;
        while (current is not null)
        {
            if (current is TextBoxBase)
                return true;
            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private void RestoreWindowPlacement()
    {
        var s = _settingsService.Current;
        var primaryScaleX = Math.Max(1.0, VisualTreeHelper.GetDpi(this).DpiScaleX);
        var primaryScaleY = Math.Max(1.0, VisualTreeHelper.GetDpi(this).DpiScaleY);

        var maxLogicalW = Math.Max(MinWidth, SystemParameters.VirtualScreenWidth);
        var maxLogicalH = Math.Max(MinHeight, SystemParameters.VirtualScreenHeight);

        Width = Math.Clamp(s.WindowWidth, MinWidth, maxLogicalW);
        Height = Math.Clamp(s.WindowHeight, MinHeight, maxLogicalH);

        if (s.WindowLeft.HasValue && s.WindowTop.HasValue)
        {
            // Validate against both WPF logical virtual screen bounds (safe across mixed-DPI monitors)
            // and physical monitor working areas to guard against disconnected secondary monitors (P2-13).
            var logicalCenterX = s.WindowLeft.Value + Width * 0.5;
            var logicalCenterY = s.WindowTop.Value + Math.Min(Height, 80) * 0.5;
            var insideVirtualLogical =
                logicalCenterX >= SystemParameters.VirtualScreenLeft &&
                logicalCenterX <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth &&
                logicalCenterY >= SystemParameters.VirtualScreenTop &&
                logicalCenterY <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight;

            var physCenterX = (int)Math.Round(logicalCenterX * primaryScaleX);
            var physCenterY = (int)Math.Round(logicalCenterY * primaryScaleY);
            var insideAnyMonitor = Forms.Screen.AllScreens.Any(scr =>
                scr.WorkingArea.Contains(physCenterX, physCenterY));

            if (insideAnyMonitor || (insideVirtualLogical && Forms.Screen.AllScreens.Length > 1))
            {
                Left = s.WindowLeft.Value;
                Top = s.WindowTop.Value;
                WindowStartupLocation = WindowStartupLocation.Manual;
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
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

    private void SaveWindowPlacement(bool waitForCompletion = false)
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

        if (waitForCompletion)
        {
            try
            {
                Task.Run(() => _settingsService.SaveSilentAsync(s)).Wait(TimeSpan.FromMilliseconds(800));
            }
            catch
            {
                // Best-effort flush on exit
            }
        }
        else
        {
            _ = _settingsService.SaveSilentAsync(s);
        }
    }
}
