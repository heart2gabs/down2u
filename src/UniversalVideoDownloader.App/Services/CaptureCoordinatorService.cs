using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using UniversalVideoDownloader.App.Views.Capture;
using CoreCaptureMode = UniversalVideoDownloader.Core.Enums.CaptureMode;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.AI;
using UniversalVideoDownloader.Infrastructure.Capture;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.App.Services;

/// <summary>
/// Central orchestrator for the optional v2.5 Capture &amp; Screen Recording module.
/// Runs seamlessly from global hotkeys, System Tray, or the Tools Hub — even while MainWindow
/// is hidden in the tray — and always returns focus cleanly to the user's previous application.
/// </summary>
public sealed class CaptureCoordinatorService : IDisposable
{
    private readonly IScreenCaptureService _captureService;
    private readonly IGlobalHotkeyService _hotkeyService;
    private readonly IAnnotationRenderer _annotationRenderer;
    private readonly IBeautifulScreenshotService _beautifulService;
    private readonly ICaptureOcrService _captureOcr;
    private readonly IScrollingCaptureService _scrollingCapture;
    private readonly IScreenRecorderService _recorderService;
    private readonly IWasapiAudioCaptureService _wasapiAudio;
    private readonly IOptionalComponentManager _componentManager;
    private readonly IDependencyManager _dependencyManager;
    private readonly ProcessRunner _processRunner;
    private readonly IRecycleBinService _recycleBin;
    private readonly IHistoryRepository _historyRepo;
    private readonly ICapturePresetRepository _presetRepo;
    private readonly ISettingsService _settingsService;
    private readonly ShellService _shell;
    private readonly NotificationService _notifications;
    private readonly IDiagnosticsLogger _logger;

    private readonly List<ColorSample> _sessionColorHistory = [];
    private readonly List<PinnedCaptureWindow> _pinnedWindows = [];
    private readonly List<FloatingPreviewWindow> _activeFloatingPreviews = [];
    private RecordingHudWindow? _activeRecordingHud;
    private KeystrokeOverlayWindow? _activeKeystrokeOverlay;
    private LiveRecordingAnnotationWindow? _activeLiveAnnotationOverlay;
    private CancellationTokenSource? _activeDelayOrScrollCts;
    private string? _lastCustomSaveDirectory;
    private bool _isCaptureSessionOpen;
    private bool _disposed;

    private const int MaxStackedFloatingPreviews = 4;

    public event EventHandler<IReadOnlyList<HotkeyRegistrationStatus>>? HotkeyStatusesChanged;
    public event EventHandler<RecordingState>? RecordingStateChanged;
    public event EventHandler<string>? SendToConverterRequested;
    public event EventHandler? HistoryRecorded;
    public event EventHandler<(string Message, bool IsError)>? TransientNoticeRequested;

    public bool IsRecording => _recorderService.IsRecording;
    public RecordingState RecordingState => _recorderService.CurrentState;

    public CaptureCoordinatorService(
        IScreenCaptureService captureService,
        IGlobalHotkeyService hotkeyService,
        IAnnotationRenderer annotationRenderer,
        IBeautifulScreenshotService beautifulService,
        ICaptureOcrService captureOcr,
        IScrollingCaptureService scrollingCapture,
        IScreenRecorderService recorderService,
        IWasapiAudioCaptureService wasapiAudio,
        IOptionalComponentManager componentManager,
        IDependencyManager dependencyManager,
        ProcessRunner processRunner,
        IRecycleBinService recycleBin,
        IHistoryRepository historyRepo,
        ICapturePresetRepository presetRepo,
        ISettingsService settingsService,
        ShellService shell,
        NotificationService notifications,
        IDiagnosticsLogger logger)
    {
        _captureService = captureService;
        _hotkeyService = hotkeyService;
        _annotationRenderer = annotationRenderer;
        _beautifulService = beautifulService;
        _captureOcr = captureOcr;
        _scrollingCapture = scrollingCapture;
        _recorderService = recorderService;
        _wasapiAudio = wasapiAudio;
        _componentManager = componentManager;
        _dependencyManager = dependencyManager;
        _processRunner = processRunner;
        _recycleBin = recycleBin;
        _historyRepo = historyRepo;
        _presetRepo = presetRepo;
        _settingsService = settingsService;
        _shell = shell;
        _notifications = notifications;
        _logger = logger;

        LoadPersistedColorHistory();
        _hotkeyService.HotkeyPressed += OnGlobalHotkeyPressed;
        _recorderService.TelemetryUpdated += OnRecorderTelemetryUpdated;
        _settingsService.SettingsChanged += OnSettingsChanged;
    }

    private void LoadPersistedColorHistory()
    {
        _sessionColorHistory.Clear();
        var recentHexes = _settingsService.Current.Capture?.RecentPickedColors;
        if (recentHexes is null || recentHexes.Count == 0)
            return;

        foreach (var hex in recentHexes.Take(12))
        {
            if (ColorConverterHelper.TryParseHex(hex, out var r, out var g, out var b, out _))
            {
                _sessionColorHistory.Add(ColorConverterHelper.FromRgb(r, g, b));
            }
        }
    }

    private void PersistColorHistory()
    {
        try
        {
            var cap = _settingsService.Current.Capture;
            if (cap is null)
                return;
            cap.RecentPickedColors = _sessionColorHistory.Take(12).Select(c => c.Hex).ToList();
            _ = _settingsService.SaveSilentAsync(_settingsService.Current);
        }
        catch { }
    }

    private void PersistEditorPreferences(CaptureOverlayResult res)
    {
        try
        {
            var cap = _settingsService.Current.Capture;
            if (cap is null)
                return;
            cap.LastAnnotationTool = res.LastTool;
            cap.LastAnnotationColorHex = res.LastColorHex;
            cap.LastAnnotationThickness = res.LastThickness;
            cap.LastAnnotationFontSize = res.LastFontSize;
            cap.LastAnnotationOpacity = res.LastOpacity;
            cap.LastBlurRadius = res.LastBlurRadius;
            cap.LastPixelBlockSize = res.LastPixelBlockSize;
            cap.LastShapeFilled = res.LastShapeFilled;
            cap.LastTextBackgroundPill = res.LastTextBackgroundPill;
            _ = _settingsService.SaveSilentAsync(_settingsService.Current);
        }
        catch { }
    }

    public async Task InitializeAsync()
    {
        await _presetRepo.InitializeAsync().ConfigureAwait(false);
        await RunRetentionCleanupAsync().ConfigureAwait(false);
        RefreshHotkeys();
    }

    public IReadOnlyList<HotkeyRegistrationStatus> RefreshHotkeys()
    {
        var cap = _settingsService.Current.Capture ?? CaptureSettings.CreateDefault();
        var statuses = _hotkeyService.ApplyBindings(cap.CaptureModuleEnabled, cap.CaptureHotkeys);
        HotkeyStatusesChanged?.Invoke(this, statuses);
        return statuses;
    }

    public IReadOnlyList<HotkeyRegistrationStatus> GetHotkeyStatuses() =>
        _hotkeyService.GetCurrentStatuses();

    public async Task<int> RunRetentionCleanupAsync(CancellationToken cancellationToken = default)
    {
        var days = _settingsService.Current.Capture?.CaptureHistoryRetentionDays ?? 0;
        if (days <= 0)
            return 0;

        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-days);
            var deleted = await _historyRepo.DeleteCapturesOlderThanAsync(cutoff, preserveFavorites: true, cancellationToken).ConfigureAwait(false);
            if (deleted > 0)
            {
                _logger.Info("Capture.Retention", $"Cleaned {deleted} capture history entries older than {days} days.");
                HistoryRecorded?.Invoke(this, EventArgs.Empty);
            }
            return deleted;
        }
        catch (Exception ex)
        {
            _logger.Warn("Capture.Retention", $"Retention cleanup failed: {ex.Message}");
            return 0;
        }
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        RefreshHotkeys();
    }

    private void OnGlobalHotkeyPressed(object? sender, HotkeyAction action)
    {
        if (_disposed || !(_settingsService.Current.Capture?.CaptureModuleEnabled ?? true))
            return;

        Application.Current?.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                switch (action)
                {
                    case HotkeyAction.CaptureRegion:
                        await StartRegionCaptureAsync();
                        break;
                    case HotkeyAction.CaptureFullscreen:
                        await StartFullscreenCaptureAsync(allMonitors: false);
                        break;
                    case HotkeyAction.CaptureActiveWindow:
                        await StartActiveWindowCaptureAsync();
                        break;
                    case HotkeyAction.RepeatLastRegion:
                        await StartRepeatLastRegionCaptureAsync();
                        break;
                    case HotkeyAction.CaptureOcr:
                        await StartInstantOcrAsync();
                        break;
                    case HotkeyAction.ColorPicker:
                        await StartColorPickerAsync();
                        break;
                    case HotkeyAction.RecordScreen:
                        if (_recorderService.IsRecording)
                            await StopRecordingAsync();
                        else
                            await StartScreenRecordingAsync();
                        break;
                    case HotkeyAction.PauseResumeRecording:
                        if (_recorderService.IsRecording)
                            TogglePauseRecording();
                        break;
                    case HotkeyAction.PinClipboard:
                        PinClipboardImage();
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.Error("Capture.Hotkey", $"Hotkey action {action} failed", ex);
            }
        });
    }

    // ==================== SCREENSHOT CAPTURE FLOWS ====================

    public async Task StartRegionCaptureAsync()
    {
        if (_isCaptureSessionOpen || _disposed)
            return;

        var previousHwnd = NativeCaptureInterop.GetForegroundWindow();
        _isCaptureSessionOpen = true;
        try
        {
            // Freeze full virtual desktop atomically BEFORE showing the overlay
            var desktop = await _captureService.CaptureVirtualDesktopAsync();
            if (!desktop.Success || desktop.Image is null)
            {
                NotifyError(desktop.ErrorResourceKey ?? "Capture_ErrorCaptureFailed");
                return;
            }

            var windows = _captureService.EnumerateVisibleWindows(Environment.ProcessId);
            var monitors = _captureService.GetMonitors();
            var presets = await LoadAllBeautifulPresetsAsync();

            var overlay = new CaptureOverlayWindow(
                desktop.Image,
                windows,
                CaptureOverlayMode.ScreenshotRegion,
                _settingsService.Current.Capture,
                presets,
                monitors: monitors,
                pickSaveFilePath: (region, owner) => PickScreenshotSaveFilePath(
                    CaptureKind.Screenshot,
                    region.Width,
                    region.Height,
                    windowTitle: null,
                    owner: owner),
                beautifulService: _beautifulService);

            var confirmed = overlay.ShowDialog() == true;
            var res = overlay.Result;

            if (res.Outcome is CaptureOverlayOutcome.SwitchToDelayed3 or CaptureOverlayOutcome.SwitchToDelayed5)
            {
                var delaySec = res.Outcome == CaptureOverlayOutcome.SwitchToDelayed5 ? 5 : 3;
                _isCaptureSessionOpen = false;
                RestoreFocus(previousHwnd);
                await StartDelayedCaptureAsync(delaySec, CoreCaptureMode.Region);
                return;
            }

            if (res.Outcome == CaptureOverlayOutcome.CaptureWindow && res.SelectedWindowHandle != 0)
            {
                var winCapture = await _captureService.CaptureWindowAsync(res.SelectedWindowHandle);
                if (winCapture.IsProtectedContent)
                {
                    RestoreFocus(previousHwnd);
                    NotifyError(winCapture.ErrorResourceKey ?? "Capture_ErrorProtectedContent");
                    return;
                }

                CaptureImageBuffer? targetBuffer = winCapture.Success ? winCapture.Image : null;
                if (targetBuffer is null && !res.SelectedPhysicalRegion.IsEmpty)
                {
                    var winRel = CaptureCoordinateHelper.ToBufferRelativeRegion(res.SelectedPhysicalRegion, desktop.Image.ScreenRegion);
                    targetBuffer = WindowsGraphicsCaptureService.CropBuffer(desktop.Image, winRel, res.SelectedPhysicalRegion);
                }

                if (targetBuffer is null)
                {
                    RestoreFocus(previousHwnd);
                    NotifyError(winCapture.ErrorResourceKey ?? "Capture_ErrorWindowUnavailable");
                    return;
                }

                await HandleDirectCapturedBufferAsync(
                    targetBuffer,
                    CaptureKind.Screenshot,
                    res.SelectedWindowTitle,
                    previousHwnd);
                return;
            }

            if (!confirmed || res.Outcome == CaptureOverlayOutcome.Cancelled || res.SelectedPhysicalRegion.IsEmpty)
            {
                RestoreFocus(previousHwnd);
                return;
            }

            PersistEditorPreferences(res);

            // Persist last captured region with monitor layout fingerprint for RepeatLastRegion
            SaveLastCapturedRegion(res.SelectedPhysicalRegion);

            var rel = CaptureCoordinateHelper.ToBufferRelativeRegion(res.SelectedPhysicalRegion, desktop.Image.ScreenRegion);
            var cropped = WindowsGraphicsCaptureService.CropBuffer(desktop.Image, rel, res.SelectedPhysicalRegion);
            if (cropped is null)
            {
                RestoreFocus(previousHwnd);
                return;
            }

            await ProcessCompletedScreenshotAsync(
                cropped,
                CaptureKind.Screenshot,
                res,
                windowTitle: res.SelectedWindowTitle,
                previousHwnd);
        }
        finally
        {
            _isCaptureSessionOpen = false;
        }
    }

    public async Task StartFullscreenCaptureAsync(bool allMonitors = false)
    {
        if (_isCaptureSessionOpen || _disposed)
            return;

        var previousHwnd = NativeCaptureInterop.GetForegroundWindow();
        _isCaptureSessionOpen = true;
        try
        {
            CaptureOperationResult capture;
            if (allMonitors)
            {
                capture = await _captureService.CaptureVirtualDesktopAsync();
            }
            else
            {
                var monitors = _captureService.GetMonitors();
                NativeCaptureInterop.GetCursorPos(out var pt);
                var activeMonitor = CaptureCoordinateHelper.FindMonitorAtPhysicalPoint(monitors, pt.X, pt.Y)
                                    ?? monitors.FirstOrDefault(m => m.IsPrimary)
                                    ?? monitors.FirstOrDefault();

                capture = activeMonitor is not null
                    ? await _captureService.CaptureMonitorAsync(activeMonitor)
                    : await _captureService.CaptureVirtualDesktopAsync();
            }

            if (!capture.Success || capture.Image is null)
            {
                NotifyError(capture.ErrorResourceKey ?? "Capture_ErrorCaptureFailed");
                return;
            }

            await HandleDirectCapturedBufferAsync(capture.Image, CaptureKind.Screenshot, windowTitle: null, previousHwnd);
        }
        finally
        {
            _isCaptureSessionOpen = false;
        }
    }

    public async Task StartActiveWindowCaptureAsync()
    {
        if (_isCaptureSessionOpen || _disposed)
            return;

        var previousHwnd = NativeCaptureInterop.GetForegroundWindow();
        _isCaptureSessionOpen = true;
        try
        {
            var target = _captureService.GetForegroundWindowTarget(Environment.ProcessId);
            if (target is null)
            {
                NotifyError("Capture_ErrorWindowUnavailable");
                return;
            }

            var capture = await _captureService.CaptureWindowAsync(target.Handle);
            if (!capture.Success || capture.Image is null)
            {
                NotifyError(capture.ErrorResourceKey ?? "Capture_ErrorCaptureFailed");
                return;
            }

            await HandleDirectCapturedBufferAsync(capture.Image, CaptureKind.Screenshot, target.Title, previousHwnd);
        }
        finally
        {
            _isCaptureSessionOpen = false;
        }
    }

    public async Task StartRepeatLastRegionCaptureAsync()
    {
        if (_isCaptureSessionOpen || _disposed)
            return;

        var previousHwnd = NativeCaptureInterop.GetForegroundWindow();
        var saved = CaptureCoordinateHelper.DeserializeSavedRegion(_settingsService.Current.Capture?.LastCaptureRegionJson);
        var monitors = _captureService.GetMonitors();

        if (!CaptureCoordinateHelper.CanRepeatRegion(saved, monitors, out var validRegion))
        {
            // Layout / DPI changed or no previous region -> fall back gracefully to region selection
            NotifyInfo(LocalizationService.Instance["Capture_RepeatRegionFallback"]);
            await StartRegionCaptureAsync();
            return;
        }

        _isCaptureSessionOpen = true;
        try
        {
            var capture = await _captureService.CaptureRegionAsync(validRegion);
            if (!capture.Success || capture.Image is null)
            {
                NotifyError(capture.ErrorResourceKey ?? "Capture_ErrorCaptureFailed");
                return;
            }

            await HandleDirectCapturedBufferAsync(capture.Image, CaptureKind.Screenshot, windowTitle: null, previousHwnd);
        }
        finally
        {
            _isCaptureSessionOpen = false;
        }
    }

    public async Task StartDelayedCaptureAsync(int delaySeconds, CoreCaptureMode mode = CoreCaptureMode.Region)
    {
        if (_isCaptureSessionOpen || _disposed)
            return;

        var seconds = Math.Clamp(delaySeconds, 1, 15);
        _activeDelayOrScrollCts?.Cancel();
        _activeDelayOrScrollCts?.Dispose();
        _activeDelayOrScrollCts = new CancellationTokenSource();
        var token = _activeDelayOrScrollCts.Token;

        var countdownWin = CreateCompactStatusPill(LocalizationService.Instance.Format("Capture_DelayCountdown", seconds), () => _activeDelayOrScrollCts?.Cancel());
        countdownWin.Show();

        try
        {
            for (var rem = seconds; rem > 0; rem--)
            {
                if (token.IsCancellationRequested)
                    return;
                UpdateCompactStatusPill(countdownWin, LocalizationService.Instance.Format("Capture_DelayCountdown", rem));
                await Task.Delay(1000, token);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            try { countdownWin.Close(); } catch { }
        }

        await Task.Delay(120); // Ensure countdown pill is fully off-screen
        switch (mode)
        {
            case CoreCaptureMode.Monitor:
                await StartFullscreenCaptureAsync(allMonitors: false);
                break;
            case CoreCaptureMode.Window:
                await StartActiveWindowCaptureAsync();
                break;
            default:
                await StartRegionCaptureAsync();
                break;
        }
    }

    // ==================== REOPEN IN EDITOR & CLIPBOARD WORKFLOWS ====================

    public async Task EditImageFileAsync(string filePath)
    {
        if (_isCaptureSessionOpen || _disposed || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        _isCaptureSessionOpen = true;
        try
        {
            var buffer = await Task.Run(() => CaptureBitmapHelper.TryLoadImageFileToBuffer(filePath));
            if (buffer is null)
            {
                NotifyError("Error_ConversionFailure");
                return;
            }

            var presets = await LoadAllBeautifulPresetsAsync();
            var editor = new CaptureOverlayWindow(
                buffer,
                [],
                CaptureOverlayMode.EditExistingBuffer,
                _settingsService.Current.Capture,
                presets,
                pickSaveFilePath: (region, owner) => PickScreenshotSaveFilePath(
                    CaptureKind.Screenshot,
                    region.Width,
                    region.Height,
                    windowTitle: Path.GetFileNameWithoutExtension(filePath),
                    preferredFileName: Path.GetFileName(filePath),
                    preferredDirectory: Path.GetDirectoryName(filePath),
                    owner: owner),
                beautifulService: _beautifulService);

            var ok = editor.ShowDialog() == true;
            if (!ok || editor.Result.Outcome == CaptureOverlayOutcome.Cancelled)
                return;

            PersistEditorPreferences(editor.Result);
            await ProcessCompletedScreenshotAsync(
                buffer,
                CaptureKind.Screenshot,
                editor.Result,
                windowTitle: Path.GetFileNameWithoutExtension(filePath),
                previousHwnd: IntPtr.Zero);
        }
        finally
        {
            _isCaptureSessionOpen = false;
        }
    }

    public async Task StartEditClipboardImageAsync()
    {
        if (_isCaptureSessionOpen || _disposed)
            return;

        var (buffer, _) = CaptureBitmapHelper.TryGetClipboardImageBuffer();
        if (buffer is null)
        {
            NotifyError("Capture_NoClipboardImageNotice");
            return;
        }

        _isCaptureSessionOpen = true;
        try
        {
            var presets = await LoadAllBeautifulPresetsAsync();
            var editor = new CaptureOverlayWindow(
                buffer,
                [],
                CaptureOverlayMode.EditExistingBuffer,
                _settingsService.Current.Capture,
                presets,
                pickSaveFilePath: (region, owner) => PickScreenshotSaveFilePath(
                    CaptureKind.Screenshot,
                    region.Width,
                    region.Height,
                    windowTitle: "clipboard",
                    owner: owner),
                beautifulService: _beautifulService);

            var ok = editor.ShowDialog() == true;
            if (!ok || editor.Result.Outcome == CaptureOverlayOutcome.Cancelled)
                return;

            PersistEditorPreferences(editor.Result);
            await ProcessCompletedScreenshotAsync(
                buffer,
                CaptureKind.Screenshot,
                editor.Result,
                windowTitle: "clipboard",
                previousHwnd: IntPtr.Zero);
        }
        finally
        {
            _isCaptureSessionOpen = false;
        }
    }

    public void PinClipboardImage()
    {
        if (_disposed)
            return;

        var (buffer, sourcePath) = CaptureBitmapHelper.TryGetClipboardImageBuffer();
        if (buffer is null)
        {
            NotifyError("Capture_NoClipboardImageNotice");
            return;
        }

        var bmp = CaptureBitmapHelper.ToFrozenBitmapSource(buffer);
        var cap = _settingsService.Current.Capture ?? CaptureSettings.CreateDefault();
        var exportReq = new CaptureExportRequest
        {
            Format = cap.CaptureImageFormat,
            Quality = cap.CaptureImageQuality,
            StripMetadata = cap.StripCaptureMetadata
        };

        ShowPinnedWindow(
            bmp,
            buffer,
            exportReq,
            hasSensitiveRedactions: false,
            initialSavedFilePath: sourcePath,
            kind: CaptureKind.Screenshot,
            windowTitle: "clipboard");
    }

    public async Task RunOcrOnImageFileAsync(string filePath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        var buffer = await Task.Run(() => CaptureBitmapHelper.TryLoadImageFileToBuffer(filePath));
        if (buffer is null)
        {
            NotifyError("Error_ConversionFailure");
            return;
        }

        await RunInstantOcrOnBufferAsync(buffer, IntPtr.Zero);
    }

    // ==================== COLOR PICKER ====================

    public async Task StartColorPickerAsync()
    {
        if (_isCaptureSessionOpen || _disposed)
            return;

        var previousHwnd = NativeCaptureInterop.GetForegroundWindow();
        _isCaptureSessionOpen = true;
        try
        {
            var desktop = await _captureService.CaptureVirtualDesktopAsync();
            if (!desktop.Success || desktop.Image is null)
            {
                NotifyError(desktop.ErrorResourceKey ?? "Capture_ErrorCaptureFailed");
                return;
            }

            var cap = _settingsService.Current.Capture ?? CaptureSettings.CreateDefault();
            var monitors = _captureService.GetMonitors();
            var picker = new ColorPickerOverlay(desktop.Image, cap.DefaultColorFormat, _sessionColorHistory, monitors);
            var ok = picker.ShowDialog() == true;

            if (cap.DefaultColorFormat != picker.SelectedFormatMode)
            {
                cap.DefaultColorFormat = picker.SelectedFormatMode;
                _ = _settingsService.SaveSilentAsync(_settingsService.Current);
            }

            PersistColorHistory();
            RestoreFocus(previousHwnd);

            if (ok && !string.IsNullOrWhiteSpace(picker.PickedFormattedText))
            {
                _shell.CopyTextSafely(picker.PickedFormattedText);
                NotifyInfo(LocalizationService.Instance.Format("Capture_ColorCopied", picker.PickedFormattedText));
            }
        }
        finally
        {
            _isCaptureSessionOpen = false;
        }
    }

    // ==================== INSTANT SCREEN OCR (REUSES v2.4 LocalOcrService) ====================

    public async Task StartInstantOcrAsync()
    {
        if (_isCaptureSessionOpen || _disposed)
            return;

        var previousHwnd = NativeCaptureInterop.GetForegroundWindow();
        _isCaptureSessionOpen = true;
        try
        {
            var desktop = await _captureService.CaptureVirtualDesktopAsync();
            if (!desktop.Success || desktop.Image is null)
            {
                NotifyError(desktop.ErrorResourceKey ?? "Capture_ErrorCaptureFailed");
                return;
            }

            var windows = _captureService.EnumerateVisibleWindows(Environment.ProcessId);
            var monitors = _captureService.GetMonitors();
            var overlay = new CaptureOverlayWindow(
                desktop.Image,
                windows,
                CaptureOverlayMode.OcrRegion,
                _settingsService.Current.Capture,
                [],
                monitors: monitors);

            var ok = overlay.ShowDialog() == true;
            var res = overlay.Result;
            if (!ok || res.Outcome == CaptureOverlayOutcome.Cancelled || res.SelectedPhysicalRegion.IsEmpty)
            {
                RestoreFocus(previousHwnd);
                return;
            }

            var rel = CaptureCoordinateHelper.ToBufferRelativeRegion(res.SelectedPhysicalRegion, desktop.Image.ScreenRegion);
            var cropped = WindowsGraphicsCaptureService.CropBuffer(desktop.Image, rel, res.SelectedPhysicalRegion);
            if (cropped is null)
            {
                RestoreFocus(previousHwnd);
                return;
            }

            await RunInstantOcrOnBufferAsync(cropped, previousHwnd);
        }
        finally
        {
            _isCaptureSessionOpen = false;
        }
    }

    private async Task RunInstantOcrOnBufferAsync(CaptureImageBuffer buffer, IntPtr previousHwnd)
    {
        var loc = LocalizationService.Instance;
        var cap = _settingsService.Current.Capture ?? CaptureSettings.CreateDefault();
        var langs = cap.OcrLanguages is { Count: > 0 } ? cap.OcrLanguages : ["por", "eng"];
        var engineMode = cap.OcrEngineMode;

        var ocrResult = await _captureOcr.ExtractTextFromBufferAsync(buffer, langs, engineMode: engineMode);

        if (!ocrResult.Success && !string.IsNullOrWhiteSpace(ocrResult.MissingComponentId))
        {
            var compId = ocrResult.MissingComponentId;
            var desc = _componentManager.GetDescriptor(compId);
            var compName = desc?.DisplayName ?? compId;

            var confirm = MessageBox.Show(
                loc.Format("Capture_OcrInstallPromptBody", compName),
                loc["Capture_OcrInstallPromptTitle"],
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
            {
                RestoreFocus(previousHwnd);
                return;
            }

            var statusPill = CreateCompactStatusPill(loc.Format("Capture_OcrInstalling", compName), null);
            statusPill.Show();
            try
            {
                var prog = new Progress<(double Percent, string Message)>(p =>
                    UpdateCompactStatusPill(statusPill, $"{compName}: {(int)Math.Clamp(p.Percent, 0, 100)}%"));
                var installRes = await _componentManager.InstallAsync(compId, prog);
                if (!installRes.Success)
                {
                    NotifyError(installRes.ErrorResourceKey ?? "AiComp_InstallFailed");
                    return;
                }
            }
            finally
            {
                try { statusPill.Close(); } catch { }
            }

            // Re-run OCR immediately after 1-click install (may also install second language pack if missing)
            ocrResult = await _captureOcr.ExtractTextFromBufferAsync(buffer, langs, engineMode: engineMode);
            if (!ocrResult.Success && !string.IsNullOrWhiteSpace(ocrResult.MissingComponentId))
            {
                var install2 = await _componentManager.InstallAsync(ocrResult.MissingComponentId);
                if (install2.Success)
                    ocrResult = await _captureOcr.ExtractTextFromBufferAsync(buffer, langs, engineMode: engineMode);
            }
        }

        if (!ocrResult.Success)
        {
            RestoreFocus(previousHwnd);
            NotifyError(ocrResult.ErrorResourceKey ?? "AiOcr_Failed");
            return;
        }

        if (string.IsNullOrWhiteSpace(ocrResult.ExtractedText) && string.IsNullOrWhiteSpace(ocrResult.DetectedQrPayload))
        {
            RestoreFocus(previousHwnd);
            NotifyInfo(loc["Capture_OcrNoTextFound"]);
            return;
        }

        var copyText = !string.IsNullOrWhiteSpace(ocrResult.ExtractedText)
            ? ocrResult.ExtractedText
            : ocrResult.DetectedQrPayload!;
        _shell.CopyTextSafely(copyText);

        var summary = !string.IsNullOrWhiteSpace(ocrResult.DetectedQrPayload)
            ? loc.Format("Capture_OcrQrCopiedNotice", ocrResult.DetectedQrPayload)
            : loc.Format("Capture_OcrCopiedNotice", ocrResult.WordCount, ocrResult.CharacterCount);
        NotifyInfo(summary);
        _notifications.ShowCaptureNotification(loc["Capture_OcrDoneTitle"], summary);

        if (cap.ShowOcrReviewPopup)
        {
            var popover = new OcrResultWindow(ocrResult, _shell);
            popover.Show();
        }
        else
        {
            RestoreFocus(previousHwnd);
        }
    }

    // ==================== SCROLLING CAPTURE ====================

    public async Task StartScrollingCaptureAsync()
    {
        if (_isCaptureSessionOpen || _disposed)
            return;

        var previousHwnd = NativeCaptureInterop.GetForegroundWindow();
        _isCaptureSessionOpen = true;
        try
        {
            var desktop = await _captureService.CaptureVirtualDesktopAsync();
            if (!desktop.Success || desktop.Image is null)
            {
                NotifyError(desktop.ErrorResourceKey ?? "Capture_ErrorCaptureFailed");
                return;
            }

            var windows = _captureService.EnumerateVisibleWindows(Environment.ProcessId);
            var monitors = _captureService.GetMonitors();
            var overlay = new CaptureOverlayWindow(
                desktop.Image,
                windows,
                CaptureOverlayMode.ScrollingRegion,
                _settingsService.Current.Capture,
                [],
                monitors: monitors);

            var ok = overlay.ShowDialog() == true;
            var res = overlay.Result;
            if (!ok || res.Outcome == CaptureOverlayOutcome.Cancelled || res.SelectedPhysicalRegion.IsEmpty)
            {
                RestoreFocus(previousHwnd);
                return;
            }

            RestoreFocus(previousHwnd);
            await Task.Delay(180);

            _activeDelayOrScrollCts?.Cancel();
            _activeDelayOrScrollCts?.Dispose();
            _activeDelayOrScrollCts = new CancellationTokenSource();

            var cap = _settingsService.Current.Capture ?? CaptureSettings.CreateDefault();
            var scrollMode = res.ScrollingMode;
            if (cap.DefaultScrollingMode != scrollMode)
            {
                cap.DefaultScrollingMode = scrollMode;
                _ = _settingsService.SaveSilentAsync(_settingsService.Current);
            }

            var isManualAssisted = scrollMode == ScrollingCaptureMode.ManualAssisted;
            var loc = LocalizationService.Instance;
            var initialPillText = isManualAssisted ? loc["Capture_ScrollManualHint"] : loc["Capture_ScrollCapturing"];
            var pillActionLabel = isManualAssisted ? loc["Capture_ScrollFinishBtn"] : "Esc";
            var statusPill = CreateCompactStatusPill(initialPillText, () => _activeDelayOrScrollCts?.Cancel(), pillActionLabel);
            statusPill.Show();

            ScrollingCaptureResult scrollRes;
            try
            {
                var progress = new Progress<ScrollingCaptureProgress>(p =>
                    UpdateCompactStatusPill(
                        statusPill,
                        isManualAssisted
                            ? loc.Format("Capture_ScrollManualProgress", p.CapturedFrames, p.CurrentStitchedHeight)
                            : loc.Format("Capture_ScrollProgress", p.CapturedFrames, p.CurrentStitchedHeight)));

                scrollRes = await _scrollingCapture.CaptureScrollingAsync(
                    new ScrollingCaptureRequest
                    {
                        Region = res.SelectedPhysicalRegion,
                        CaptureMode = scrollMode,
                        AutoScroll = !isManualAssisted,
                        MaxFrames = Math.Clamp(cap.ScrollingMaxFrames, 5, 60),
                        MaxTotalHeightPx = 16384,
                        SuppressStickyRegions = true
                    },
                    progress,
                    _activeDelayOrScrollCts.Token);
            }
            finally
            {
                try { statusPill.Close(); } catch { }
            }

            if (!scrollRes.Success || scrollRes.Image is null)
            {
                if (!scrollRes.WasCancelled)
                    NotifyError(scrollRes.ErrorResourceKey ?? "Capture_ErrorCaptureFailed");
                return;
            }

            // Always open stitched scrolling capture in explicit Review & Crop editor with Zoom/Pan
            var presets = await LoadAllBeautifulPresetsAsync();
            var reviewOverlay = new CaptureOverlayWindow(
                scrollRes.Image,
                [],
                CaptureOverlayMode.EditExistingBuffer,
                cap,
                presets,
                pickSaveFilePath: (region, owner) => PickScreenshotSaveFilePath(
                    CaptureKind.ScrollingScreenshot,
                    region.Width,
                    region.Height,
                    windowTitle: null,
                    owner: owner),
                beautifulService: _beautifulService);

            var reviewOk = reviewOverlay.ShowDialog() == true;
            if (!reviewOk || reviewOverlay.Result.Outcome == CaptureOverlayOutcome.Cancelled)
            {
                RestoreFocus(previousHwnd);
                return;
            }

            PersistEditorPreferences(reviewOverlay.Result);

            await ProcessCompletedScreenshotAsync(
                scrollRes.Image,
                CaptureKind.ScrollingScreenshot,
                reviewOverlay.Result,
                windowTitle: null,
                previousHwnd);
        }
        finally
        {
            _isCaptureSessionOpen = false;
        }
    }

    // ==================== SCREEN RECORDING (VIDEO & GIF + WASAPI) ====================

    public async Task StartScreenRecordingAsync()
    {
        if (_isCaptureSessionOpen || _recorderService.IsRecording || _disposed)
            return;

        var previousHwnd = NativeCaptureInterop.GetForegroundWindow();
        _isCaptureSessionOpen = true;
        try
        {
            var desktop = await _captureService.CaptureVirtualDesktopAsync();
            if (!desktop.Success || desktop.Image is null)
            {
                NotifyError(desktop.ErrorResourceKey ?? "Capture_ErrorCaptureFailed");
                return;
            }

            var windows = _captureService.EnumerateVisibleWindows(Environment.ProcessId);
            var monitors = _captureService.GetMonitors();
            var primaryMon = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
            var allow120 = await _recorderService.Is120FpsSupportedAsync(primaryMon);
            var outputDevices = _wasapiAudio.EnumerateOutputDevices();
            var inputDevices = _wasapiAudio.EnumerateInputDevices();

            var overlay = new CaptureOverlayWindow(
                desktop.Image,
                windows,
                CaptureOverlayMode.RecordingRegion,
                _settingsService.Current.Capture,
                [],
                allow120Fps: allow120,
                monitors: monitors,
                outputAudioDevices: outputDevices,
                inputAudioDevices: inputDevices);

            var ok = overlay.ShowDialog() == true;
            var res = overlay.Result;
            if (!ok || res.Outcome != CaptureOverlayOutcome.StartRecording || res.SelectedPhysicalRegion.IsEmpty)
            {
                RestoreFocus(previousHwnd);
                return;
            }

            // Persist user's last recording preferences silently
            var cap = _settingsService.Current.Capture;
            cap.RecordingFormat = res.RecordingFormat;
            cap.RecordingQuality = res.RecordingQuality;
            cap.RecordingFps = res.RecordingFps;
            cap.RecordingIncludeCursor = res.RecordingIncludeCursor;
            cap.RecordingHighlightClicks = res.RecordingHighlightClicks;
            cap.RecordingShowKeystrokes = res.RecordingShowKeystrokes;
            cap.RecordingSystemAudioEnabled = res.RecordingSystemAudio;
            cap.RecordingMicrophoneEnabled = res.RecordingMicrophone;
            if (!string.IsNullOrWhiteSpace(res.RecordingSystemAudioDeviceId))
                cap.RecordingSystemAudioDeviceId = res.RecordingSystemAudioDeviceId;
            if (!string.IsNullOrWhiteSpace(res.RecordingMicrophoneDeviceId))
                cap.RecordingMicrophoneDeviceId = res.RecordingMicrophoneDeviceId;
            _ = _settingsService.SaveSilentAsync(_settingsService.Current);

            RestoreFocus(previousHwnd);

            var recRegion = res.SelectedPhysicalRegion.EnsureEvenDimensions();
            var hud = new RecordingHudWindow(recRegion, res.RecordingSystemAudio, res.RecordingMicrophone);
            hud.PauseToggleRequested += (_, _) => TogglePauseRecording();
            hud.StopRequested += async (_, _) => await StopRecordingAsync();
            hud.CancelRequested += async (_, _) => await CancelRecordingAsync();
            hud.SystemAudioMuteToggled += (_, muted) =>
            {
                if (_recorderService is ScreenRecorderService concrete) concrete.SetSystemAudioMuted(muted);
            };
            hud.MicrophoneMuteToggled += (_, muted) =>
            {
                if (_recorderService is ScreenRecorderService concrete) concrete.SetMicrophoneMuted(muted);
            };

            var liveDraw = new LiveRecordingAnnotationWindow(recRegion);
            hud.LiveAnnotateToggled += (_, enabled) => liveDraw.SetDrawingEnabled(enabled);
            liveDraw.DrawingModeChanged += (_, enabled) => hud.SetLiveAnnotateActive(enabled);

            _activeRecordingHud = hud;
            _activeLiveAnnotationOverlay = liveDraw;
            hud.Show();
            liveDraw.Show();

            // Optional countdown before starting recording
            var countdown = Math.Clamp(cap.RecordingCountdownSeconds, 0, 5);
            if (countdown > 0)
            {
                _activeDelayOrScrollCts?.Cancel();
                _activeDelayOrScrollCts?.Dispose();
                _activeDelayOrScrollCts = new CancellationTokenSource();
                var ct = _activeDelayOrScrollCts.Token;
                var aborted = false;

                EventHandler cancelHandler = (_, _) => _activeDelayOrScrollCts?.Cancel();
                hud.CancelRequested += cancelHandler;
                try
                {
                    for (var s = countdown; s > 0; s--)
                    {
                        hud.ShowCountdown(s);
                        await Task.Delay(1000, ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    aborted = true;
                }
                finally
                {
                    hud.CancelRequested -= cancelHandler;
                }

                if (aborted)
                {
                    CloseRecordingHud();
                    return;
                }
            }

            if (res.RecordingShowKeystrokes)
            {
                _activeKeystrokeOverlay = new KeystrokeOverlayWindow(recRegion);
                _activeKeystrokeOverlay.Show();
            }

            var request = new ScreenRecordingRequest
            {
                Mode = res.RecordingWindowHandle != 0 ? CoreCaptureMode.Window : CoreCaptureMode.Region,
                Region = recRegion,
                WindowHandle = res.RecordingWindowHandle,
                OutputDirectory = cap.CaptureOutputDirectory,
                FileNameTemplate = cap.CaptureFileNameTemplate,
                Format = res.RecordingFormat,
                QualityPreset = res.RecordingQuality,
                VideoCodec = cap.RecordingVideoCodec,
                Fps = res.RecordingFps,
                IncludeCursor = res.RecordingIncludeCursor,
                HighlightClicks = res.RecordingHighlightClicks,
                ShowKeystrokes = res.RecordingShowKeystrokes,
                SystemAudioEnabled = res.RecordingSystemAudio,
                SystemAudioDeviceId = res.RecordingSystemAudioDeviceId ?? cap.RecordingSystemAudioDeviceId,
                SystemAudioVolume = cap.RecordingSystemAudioVolume,
                MicrophoneEnabled = res.RecordingMicrophone,
                MicrophoneDeviceId = res.RecordingMicrophoneDeviceId ?? cap.RecordingMicrophoneDeviceId,
                MicrophoneVolume = cap.RecordingMicrophoneVolume,
                HardwareAcceleration = _settingsService.Current.HardwareAcceleration,
                DuplicatePolicy = _settingsService.Current.DuplicatePolicy
            };

            var started = await _recorderService.StartAsync(request);
            if (!started)
            {
                CloseRecordingHud();
                var startErrorKey = (_recorderService as ScreenRecorderService)?.LastStartErrorResourceKey
                                    ?? "Capture_ErrorRecordingFailed";
                NotifyError(startErrorKey);
                return;
            }

            RecordingStateChanged?.Invoke(this, RecordingState.Recording);
        }
        finally
        {
            _isCaptureSessionOpen = false;
        }
    }

    public void TogglePauseRecording()
    {
        if (_recorderService.CurrentState == RecordingState.Recording)
        {
            _recorderService.Pause();
            RecordingStateChanged?.Invoke(this, RecordingState.Paused);
        }
        else if (_recorderService.CurrentState == RecordingState.Paused)
        {
            _recorderService.Resume();
            RecordingStateChanged?.Invoke(this, RecordingState.Recording);
        }
    }

    public async Task StopRecordingAsync()
    {
        if (!_recorderService.IsRecording)
        {
            try { _activeDelayOrScrollCts?.Cancel(); } catch { }
            CloseRecordingHud();
            return;
        }

        var result = await _recorderService.StopAsync();
        CloseRecordingHud();
        RecordingStateChanged?.Invoke(this, RecordingState.Idle);

        if ((!result.Success && !result.IsPartialRecovery) || string.IsNullOrWhiteSpace(result.OutputFilePath))
        {
            if (!result.WasCancelled)
                NotifyError(result.ErrorResourceKey ?? "Capture_ErrorRecordingFailed");
            return;
        }

        var cap = _settingsService.Current.Capture;
        var isGif = result.OutputFilePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
        var kind = isGif ? CaptureKind.ScreenGif : CaptureKind.ScreenRecording;

        if (cap.RecordCapturesInHistory)
        {
            await RecordCaptureInHistoryAsync(
                result.OutputFilePath,
                kind,
                isGif ? MediaKind.Gif : MediaKind.Video,
                result.Width,
                result.Height,
                (int)Math.Round(result.DurationSeconds),
                ocrText: null);
        }

        var loc = LocalizationService.Instance;
        var fileName = Path.GetFileName(result.OutputFilePath);
        if (result.IsPartialRecovery)
        {
            var warningKey = result.WarningResourceKey ?? "Capture_RecPartialEncoderInterruptedNotice";
            TransientNoticeRequested?.Invoke(this, (loc.Format(warningKey, fileName), true));
        }
        else if (result.StoppedByLowDiskSpace)
            NotifyInfo(loc.Format("Capture_RecStoppedLowDiskNotice", fileName));
        else
            NotifyInfo(loc.Format("Capture_RecSavedNotice", fileName));

        if (cap.ShowFloatingPreview)
        {
            ShowFloatingPreviewForRecording(result, isGif);
        }
    }

    public async Task CancelRecordingAsync()
    {
        try { _activeDelayOrScrollCts?.Cancel(); } catch { }
        if (_recorderService.IsRecording)
        {
            await _recorderService.CancelAsync();
        }
        CloseRecordingHud();
        RecordingStateChanged?.Invoke(this, RecordingState.Idle);
    }

    private void OnRecorderTelemetryUpdated(object? sender, ScreenRecordingTelemetry telemetry)
    {
        _activeRecordingHud?.UpdateTelemetry(telemetry);
        RecordingStateChanged?.Invoke(this, telemetry.State);
    }

    private void CloseRecordingHud()
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try { _activeKeystrokeOverlay?.Close(); } catch { }
            _activeKeystrokeOverlay = null;
            try { _activeLiveAnnotationOverlay?.Close(); } catch { }
            _activeLiveAnnotationOverlay = null;
            try { _activeRecordingHud?.Close(); } catch { }
            _activeRecordingHud = null;
        });
    }

    // ==================== SHARED POST-CAPTURE PIPELINE ====================

    private async Task HandleDirectCapturedBufferAsync(
        CaptureImageBuffer buffer,
        CaptureKind kind,
        string? windowTitle,
        IntPtr previousHwnd,
        bool forceOpenEditor = false)
    {
        var cap = _settingsService.Current.Capture;
        if (forceOpenEditor || cap.CapturePostAction == CapturePostAction.OpenEditor)
        {
            var presets = await LoadAllBeautifulPresetsAsync();
            var editor = new CaptureOverlayWindow(
                buffer,
                [],
                CaptureOverlayMode.EditExistingBuffer,
                cap,
                presets,
                pickSaveFilePath: (region, owner) => PickScreenshotSaveFilePath(
                    kind,
                    region.Width,
                    region.Height,
                    windowTitle,
                    owner: owner),
                beautifulService: _beautifulService);

            var ok = editor.ShowDialog() == true;
            if (!ok || editor.Result.Outcome == CaptureOverlayOutcome.Cancelled)
            {
                RestoreFocus(previousHwnd);
                return;
            }

            PersistEditorPreferences(editor.Result);
            await ProcessCompletedScreenshotAsync(buffer, kind, editor.Result, windowTitle, previousHwnd);
            return;
        }

        var defaultResult = new CaptureOverlayResult
        {
            Outcome = CaptureOverlayOutcome.AutoPostAction,
            SelectedPhysicalRegion = buffer.ScreenRegion
        };
        await ProcessCompletedScreenshotAsync(buffer, kind, defaultResult, windowTitle, previousHwnd);
    }

    private async Task ProcessCompletedScreenshotAsync(
        CaptureImageBuffer buffer,
        CaptureKind kind,
        CaptureOverlayResult overlayResult,
        string? windowTitle,
        IntPtr previousHwnd)
    {
        var cap = _settingsService.Current.Capture;
        var exportReq = new CaptureExportRequest
        {
            Format = cap.CaptureImageFormat,
            Quality = cap.CaptureImageQuality,
            StripMetadata = cap.StripCaptureMetadata,
            CropRegion = overlayResult.RelativeCropRegion,
            Annotations = overlayResult.Annotations,
            BeautifulPreset = overlayResult.SelectedBeautifulPreset
        };

        if (overlayResult.Outcome == CaptureOverlayOutcome.Ocr)
        {
            var ocrBuffer = await PrepareEditedBufferForOcrAsync(buffer, exportReq);
            if (ocrBuffer is null)
            {
                RestoreFocus(previousHwnd);
                NotifyError("Error_ConversionFailure");
                return;
            }

            await RunInstantOcrOnBufferAsync(ocrBuffer, previousHwnd);
            return;
        }

        var plan = CaptureOutputPolicy.ResolvePlan(MapOverlayOutcomeToIntent(overlayResult.Outcome), cap);
        var effWidth = overlayResult.RelativeCropRegion is { IsEmpty: false } cropW ? cropW.Width : buffer.Width;
        var effHeight = overlayResult.RelativeCropRegion is { IsEmpty: false } cropH ? cropH.Height : buffer.Height;

        CaptureExportResult exportRes;
        if (plan.SaveTarget == CaptureSaveTarget.CustomFilePath)
        {
            var destinationPath = overlayResult.DestinationFilePath;
            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                destinationPath = PickScreenshotSaveFilePath(kind, effWidth, effHeight, windowTitle);
                if (string.IsNullOrWhiteSpace(destinationPath))
                {
                    RestoreFocus(previousHwnd);
                    return;
                }
            }

            exportRes = await _annotationRenderer.RenderAndSaveToFileAsync(
                buffer,
                exportReq,
                destinationPath);
        }
        else if (plan.SaveTarget == CaptureSaveTarget.DefaultDirectory)
        {
            var baseName = CaptureFilenameHelper.BuildCaptureBaseName(
                cap.CaptureFileNameTemplate,
                kind,
                effWidth,
                effHeight,
                windowTitle);
            exportRes = await _annotationRenderer.RenderAndSaveAsync(
                buffer,
                exportReq,
                cap.CaptureOutputDirectory,
                baseName,
                _settingsService.Current.DuplicatePolicy);
        }
        else
        {
            exportRes = await Task.Run(() => _annotationRenderer.RenderAndExport(buffer, exportReq));
        }

        if (!exportRes.Success || exportRes.EncodedBytes.Length == 0)
        {
            if (plan.ShouldCopyToClipboard && exportRes.EncodedBytes.Length > 0)
            {
                CaptureBitmapHelper.CopyImageToClipboard(exportRes.EncodedBytes);
            }
            RestoreFocus(previousHwnd);
            NotifyError(exportRes.ErrorResourceKey ?? "Error_ConversionFailure");
            return;
        }

        if (plan.ShouldCopyToClipboard)
        {
            CaptureBitmapHelper.CopyImageToClipboard(exportRes.EncodedBytes, exportRes.OutputFilePath);
        }

        // Record in unified SQLite history unless disabled or excluded as redacted sensitive capture
        var isSensitive = CapturePrivacyPolicy.HasSensitiveRedactions(overlayResult.HasSensitiveRedactions, exportReq.Annotations);
        if (plan.ShouldSave && !string.IsNullOrWhiteSpace(exportRes.OutputFilePath))
        {
            await RecordSavedCaptureIfEligibleAsync(
                exportRes.OutputFilePath,
                kind,
                exportRes.OutputWidth,
                exportRes.OutputHeight,
                buffer,
                exportReq,
                isSensitive);
        }

        // Execute targeted outcome
        if (overlayResult.Outcome == CaptureOverlayOutcome.Pin)
        {
            var bmp = CaptureBitmapHelper.BytesToFrozenBitmapSource(exportRes.EncodedBytes);
            if (bmp is not null)
                ShowPinnedWindow(bmp, buffer, exportReq, isSensitive, exportRes.OutputFilePath, kind, windowTitle);
            RestoreFocus(previousHwnd);
            return;
        }

        if (overlayResult.Outcome == CaptureOverlayOutcome.SendToConverter && !string.IsNullOrWhiteSpace(exportRes.OutputFilePath))
        {
            SendToConverterRequested?.Invoke(this, exportRes.OutputFilePath);
            return;
        }

        if (overlayResult.Outcome == CaptureOverlayOutcome.OpenExternal && !string.IsNullOrWhiteSpace(exportRes.OutputFilePath))
        {
            _shell.OpenFile(exportRes.OutputFilePath);
            return;
        }

        // Fast-path return focus immediately to the user's previous app!
        RestoreFocus(previousHwnd);

        var loc = LocalizationService.Instance;
        if (plan.ShouldSave && !string.IsNullOrWhiteSpace(exportRes.OutputFilePath))
        {
            var noticeKey = plan.ShouldCopyToClipboard
                ? "Capture_CopiedAndSavedNotice"
                : "Capture_SavedAndCopiedNotice";
            NotifyInfo(loc.Format(noticeKey, Path.GetFileName(exportRes.OutputFilePath)));
        }
        else if (plan.ShouldCopyToClipboard)
        {
            NotifyInfo(loc["Capture_CopiedNotice"]);
        }

        if (cap.ShowFloatingPreview && cap.CapturePostAction != CapturePostAction.AutoCopyOnly)
        {
            ShowFloatingPreviewForScreenshot(buffer, exportReq, exportRes, kind, windowTitle, isSensitive);
        }
    }

    private static CaptureActionIntent MapOverlayOutcomeToIntent(CaptureOverlayOutcome outcome) => outcome switch
    {
        CaptureOverlayOutcome.Copy => CaptureActionIntent.Copy,
        CaptureOverlayOutcome.Save => CaptureActionIntent.SaveAs,
        CaptureOverlayOutcome.AutoPostAction => CaptureActionIntent.AutoPostAction,
        CaptureOverlayOutcome.Pin => CaptureActionIntent.Pin,
        CaptureOverlayOutcome.SendToConverter => CaptureActionIntent.SendToConverter,
        CaptureOverlayOutcome.OpenExternal => CaptureActionIntent.OpenExternal,
        _ => CaptureActionIntent.Copy
    };

    private string? PickScreenshotSaveFilePath(
        CaptureKind kind,
        int width,
        int height,
        string? windowTitle = null,
        string? preferredFileName = null,
        string? preferredDirectory = null,
        Window? owner = null)
    {
        var cap = _settingsService.Current.Capture ?? CaptureSettings.CreateDefault();
        var ext = CaptureFilenameHelper.GetImageExtension(cap.CaptureImageFormat);
        var defaultFileName = !string.IsNullOrWhiteSpace(preferredFileName)
            ? preferredFileName
            : $"{CaptureFilenameHelper.BuildCaptureBaseName(cap.CaptureFileNameTemplate, kind, width, height, windowTitle)}.{ext}";

        var effectiveFormat = CaptureFilenameHelper.ResolveImageFormatFromFilePath(defaultFileName, cap.CaptureImageFormat);
        var filter = CaptureFilenameHelper.BuildImageSaveFilter(effectiveFormat, out var filterIndex);
        var defaultExt = CaptureFilenameHelper.GetImageExtension(effectiveFormat);
        var initialDir = ResolveInitialSaveDirectory(preferredDirectory, cap.CaptureOutputDirectory);

        var chosen = _shell.PickSaveFile(
            LocalizationService.Instance["Capture_SaveAsDialogTitle"],
            defaultFileName,
            filter,
            initialDirectory: initialDir,
            filterIndex: filterIndex,
            defaultExt: defaultExt,
            owner: owner);

        if (!string.IsNullOrWhiteSpace(chosen))
        {
            var chosenDir = Path.GetDirectoryName(chosen);
            if (!string.IsNullOrWhiteSpace(chosenDir))
                _lastCustomSaveDirectory = chosenDir;
        }

        return chosen;
    }

    private string ResolveInitialSaveDirectory(string? preferredDirectory, string? configuredCapturesDirectory)
    {
        if (!string.IsNullOrWhiteSpace(_lastCustomSaveDirectory) && Directory.Exists(_lastCustomSaveDirectory))
            return _lastCustomSaveDirectory;

        if (!string.IsNullOrWhiteSpace(preferredDirectory) && Directory.Exists(preferredDirectory))
            return preferredDirectory;

        if (!string.IsNullOrWhiteSpace(configuredCapturesDirectory))
            return configuredCapturesDirectory;

        return AppSettings.GetDefaultCapturesFolder();
    }

    private static string BuildScreenshotSubtitle(CaptureExportResult exportRes) =>
        $"{exportRes.OutputWidth} × {exportRes.OutputHeight} px · {ByteFormatter.FormatBytes(exportRes.EncodedBytes.Length)}";

    private async Task<CaptureExportResult> SaveScreenshotToDefaultFolderAsync(
        CaptureImageBuffer sourceBuffer,
        CaptureExportRequest exportReq,
        CaptureKind kind,
        int width,
        int height,
        string? windowTitle,
        bool hasSensitiveRedactions)
    {
        var cap = _settingsService.Current.Capture;
        var baseName = CaptureFilenameHelper.BuildCaptureBaseName(
            cap.CaptureFileNameTemplate,
            kind,
            width,
            height,
            windowTitle);
        var saved = await _annotationRenderer.RenderAndSaveAsync(
            sourceBuffer,
            exportReq,
            cap.CaptureOutputDirectory,
            baseName,
            _settingsService.Current.DuplicatePolicy);

        if (saved.Success && !string.IsNullOrWhiteSpace(saved.OutputFilePath))
        {
            await RecordSavedCaptureIfEligibleAsync(
                saved.OutputFilePath,
                kind,
                saved.OutputWidth,
                saved.OutputHeight,
                sourceBuffer,
                exportReq,
                hasSensitiveRedactions);
        }

        return saved;
    }

    private Task<CaptureImageBuffer?> PrepareEditedBufferForOcrAsync(
        CaptureImageBuffer sourceBuffer,
        CaptureExportRequest exportReq)
    {
        var needsRender = (exportReq.CropRegion is { IsEmpty: false }) ||
                          (exportReq.Annotations is { Count: > 0 });
        if (!needsRender)
            return Task.FromResult<CaptureImageBuffer?>(sourceBuffer);

        // Render crop + all redaction/vector annotations onto a flattened raster without decorative framing
        return Task.Run(() => _annotationRenderer.RenderToBuffer(sourceBuffer, exportReq, includeBeautifulPreset: false));
    }

    private async Task RecordSavedCaptureIfEligibleAsync(
        string outputFilePath,
        CaptureKind kind,
        int width,
        int height,
        CaptureImageBuffer sourceBuffer,
        CaptureExportRequest exportReq,
        bool hasSensitiveRedactions)
    {
        var cap = _settingsService.Current.Capture;
        var isSensitive = CapturePrivacyPolicy.HasSensitiveRedactions(hasSensitiveRedactions, exportReq.Annotations);
        if (!CapturePrivacyPolicy.ShouldRecordInHistory(cap, isSensitive))
            return;

        var entryId = await RecordCaptureInHistoryAsync(
            outputFilePath,
            kind,
            MediaKind.Image,
            width,
            height,
            durationSeconds: null,
            ocrText: null);

        var ocrEngineAvailable = cap.OcrEngineMode != CaptureOcrEngineMode.Tesseract ||
                                 _componentManager.IsComponentReady(OptionalComponentIds.TesseractCli);
        if (CapturePrivacyPolicy.ShouldAutoIndexOcr(cap, isSensitive, ocrEngineAvailable))
        {
            var editedOcrBuffer = await PrepareEditedBufferForOcrAsync(sourceBuffer, exportReq);
            if (editedOcrBuffer is not null)
            {
                var langs = cap.OcrLanguages is { Count: > 0 } ? cap.OcrLanguages : ["por", "eng"];
                var engineMode = cap.OcrEngineMode;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var ocr = await _captureOcr.ExtractTextFromBufferAsync(editedOcrBuffer, langs, engineMode: engineMode).ConfigureAwait(false);
                        if (ocr.Success && !string.IsNullOrWhiteSpace(ocr.ExtractedText))
                            await _historyRepo.UpdateOcrTextAsync(entryId, ocr.ExtractedText).ConfigureAwait(false);
                    }
                    catch { }
                });
            }
        }
    }

    private void ShowFloatingPreviewForScreenshot(
        CaptureImageBuffer sourceBuffer,
        CaptureExportRequest exportReq,
        CaptureExportResult exportRes,
        CaptureKind kind,
        string? windowTitle,
        bool hasSensitiveRedactions)
    {
        var cap = _settingsService.Current.Capture;
        var bmp = CaptureBitmapHelper.BytesToFrozenBitmapSource(exportRes.EncodedBytes);
        var title = !string.IsNullOrWhiteSpace(exportRes.OutputFilePath)
            ? Path.GetFileName(exportRes.OutputFilePath)
            : LocalizationService.Instance["Capture_ScreenshotTitle"];
        var subtitle = BuildScreenshotSubtitle(exportRes);

        var preview = new FloatingPreviewWindow(
            bmp,
            title,
            subtitle,
            exportRes.Extension.ToUpperInvariant(),
            exportRes.OutputFilePath,
            exportRes.EncodedBytes,
            isVideoOrGif: false,
            durationSeconds: cap.FloatingPreviewDurationSeconds,
            fallbackDragExtension: exportRes.Extension);

        var isCopyInFlight = false;
        var isSaveInFlight = false;

        // Clicking the thumbnail opens the screenshot in the user's default system photo viewer!
        preview.OpenExternalRequested += (_, _) =>
        {
            OpenScreenshotInDefaultViewer(preview, exportRes.EncodedBytes, exportRes.Extension);
        };

        preview.CopyRequested += async (_, _) =>
        {
            if (isCopyInFlight)
                return;

            isCopyInFlight = true;
            try
            {
                var savedPath = preview.HasDefinitiveSavedFile ? preview.ActiveFilePath : null;
                var copiedBytes = exportRes.EncodedBytes;

                if (string.IsNullOrWhiteSpace(savedPath) || !File.Exists(savedPath))
                {
                    var saved = await SaveScreenshotToDefaultFolderAsync(
                        sourceBuffer,
                        exportReq,
                        kind,
                        exportRes.OutputWidth,
                        exportRes.OutputHeight,
                        windowTitle,
                        hasSensitiveRedactions);

                    if (saved.Success && !string.IsNullOrWhiteSpace(saved.OutputFilePath))
                    {
                        savedPath = saved.OutputFilePath;
                        copiedBytes = saved.EncodedBytes;
                        preview.UpdateSavedPath(saved.OutputFilePath, BuildScreenshotSubtitle(saved), saved.Extension.ToUpperInvariant());
                        CaptureBitmapHelper.CopyImageToClipboard(copiedBytes, savedPath);
                        NotifyInfo(LocalizationService.Instance.Format("Capture_CopiedAndSavedNotice", Path.GetFileName(savedPath)));
                        return;
                    }
                }

                CaptureBitmapHelper.CopyImageToClipboard(copiedBytes, savedPath ?? preview.ActiveFilePath);
                NotifyInfo(LocalizationService.Instance["Capture_CopiedNotice"]);
            }
            finally
            {
                isCopyInFlight = false;
            }
        };

        preview.SaveRequested += async (_, _) =>
        {
            if (isSaveInFlight)
                return;

            isSaveInFlight = true;
            var prevTopmost = preview.Topmost;
            preview.SuspendAutoDismiss();
            try
            {
                preview.Topmost = false;
                var preferredName = preview.HasDefinitiveSavedFile && !string.IsNullOrWhiteSpace(preview.ActiveFilePath)
                    ? Path.GetFileName(preview.ActiveFilePath)
                    : null;
                var destinationPath = PickScreenshotSaveFilePath(
                    kind,
                    exportRes.OutputWidth,
                    exportRes.OutputHeight,
                    windowTitle,
                    preferredFileName: preferredName,
                    owner: preview);

                if (string.IsNullOrWhiteSpace(destinationPath))
                    return;

                var saved = await _annotationRenderer.RenderAndSaveToFileAsync(
                    sourceBuffer,
                    exportReq,
                    destinationPath);

                if (saved.Success && !string.IsNullOrWhiteSpace(saved.OutputFilePath))
                {
                    preview.UpdateSavedPath(saved.OutputFilePath, BuildScreenshotSubtitle(saved), saved.Extension.ToUpperInvariant());
                    await RecordSavedCaptureIfEligibleAsync(
                        saved.OutputFilePath,
                        kind,
                        saved.OutputWidth,
                        saved.OutputHeight,
                        sourceBuffer,
                        exportReq,
                        hasSensitiveRedactions);
                    NotifyInfo(LocalizationService.Instance.Format("Capture_SavedAndCopiedNotice", Path.GetFileName(saved.OutputFilePath)));
                }
                else
                {
                    NotifyError(saved.ErrorResourceKey ?? "Error_PermissionDenied");
                }
            }
            finally
            {
                try
                {
                    preview.Topmost = prevTopmost;
                    preview.ResumeAutoDismiss();
                }
                catch { }
                isSaveInFlight = false;
            }
        };

        preview.EditRequested += async (_, _) =>
        {
            await HandleDirectCapturedBufferAsync(sourceBuffer, kind, windowTitle, IntPtr.Zero, forceOpenEditor: true);
        };

        preview.PinRequested += (_, _) =>
        {
            if (bmp is not null)
            {
                var pinnedSavedPath = preview.HasDefinitiveSavedFile ? preview.ActiveFilePath : null;
                ShowPinnedWindow(bmp, sourceBuffer, exportReq, hasSensitiveRedactions, pinnedSavedPath, kind, windowTitle);
            }
        };

        preview.OcrRequested += async (_, _) =>
        {
            var ocrBuffer = await PrepareEditedBufferForOcrAsync(sourceBuffer, exportReq);
            if (ocrBuffer is not null)
                await RunInstantOcrOnBufferAsync(ocrBuffer, IntPtr.Zero);
        };

        preview.SendToConverterRequested += async (_, _) =>
        {
            var path = preview.ActiveFilePath;
            if (!preview.HasDefinitiveSavedFile || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                var saved = await SaveScreenshotToDefaultFolderAsync(
                    sourceBuffer,
                    exportReq,
                    kind,
                    exportRes.OutputWidth,
                    exportRes.OutputHeight,
                    windowTitle,
                    hasSensitiveRedactions);
                path = saved.OutputFilePath;
                if (saved.Success && !string.IsNullOrWhiteSpace(saved.OutputFilePath))
                    preview.UpdateSavedPath(saved.OutputFilePath, BuildScreenshotSubtitle(saved), saved.Extension.ToUpperInvariant());
            }
            if (!string.IsNullOrWhiteSpace(path))
                SendToConverterRequested?.Invoke(this, path);
        };

        preview.OpenFolderRequested += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(preview.ActiveFilePath))
                _shell.OpenInExplorer(preview.ActiveFilePath);
        };

        preview.DeleteRequested += async (_, _) =>
        {
            if (preview.HasDefinitiveSavedFile && !string.IsNullOrWhiteSpace(preview.ActiveFilePath))
            {
                await DeleteCapturedFileToRecycleBinAsync(preview.ActiveFilePath);
                preview.Close();
            }
        };

        RegisterAndShowFloatingPreview(preview);
    }

    private void ShowFloatingPreviewForRecording(ScreenRecordingResult rec, bool isGif)
    {
        if (string.IsNullOrWhiteSpace(rec.OutputFilePath) || !File.Exists(rec.OutputFilePath))
            return;

        var cap = _settingsService.Current.Capture;
        var title = Path.GetFileName(rec.OutputFilePath);
        var dur = ByteFormatter.FormatDuration(TimeSpan.FromSeconds(Math.Max(0, rec.DurationSeconds)));
        var subtitle = $"{rec.Width} × {rec.Height} · {dur} · {ByteFormatter.FormatBytes(rec.FileSizeBytes)}";

        var preview = new FloatingPreviewWindow(
            previewBitmap: null,
            title,
            subtitle,
            isGif ? "GIF" : Path.GetExtension(rec.OutputFilePath).TrimStart('.').ToUpperInvariant(),
            rec.OutputFilePath,
            fallbackDragBytes: null,
            isVideoOrGif: true,
            durationSeconds: Math.Max(8, cap.FloatingPreviewDurationSeconds),
            isGif: isGif);

        // Clicking thumbnail opens recording/GIF in default media viewer
        preview.OpenExternalRequested += (_, _) => _shell.OpenFile(rec.OutputFilePath);

        preview.CopyRequested += (_, _) =>
        {
            _shell.CopyFileToClipboard(rec.OutputFilePath);
            NotifyInfo(LocalizationService.Instance["Notice_FileCopied"]);
        };

        preview.TrimRequested += async (_, _) => await OpenQuickTrimDialogAsync(rec.OutputFilePath, focusGifExport: false);
        preview.MakeGifRequested += async (_, _) => await OpenQuickTrimDialogAsync(rec.OutputFilePath, focusGifExport: true);

        preview.SendToConverterRequested += (_, _) =>
            SendToConverterRequested?.Invoke(this, rec.OutputFilePath);

        preview.OpenFolderRequested += (_, _) =>
            _shell.OpenInExplorer(rec.OutputFilePath);

        preview.DeleteRequested += async (_, _) =>
        {
            await DeleteCapturedFileToRecycleBinAsync(rec.OutputFilePath);
            preview.Close();
        };

        RegisterAndShowFloatingPreview(preview);
        _ = LoadRecordingThumbnailAsync(preview, rec.OutputFilePath, isGif);
    }

    private async Task OpenQuickTrimDialogAsync(string sourcePath, bool focusGifExport)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return;

        var win = new QuickVideoTrimWindow(sourcePath, _dependencyManager, _processRunner, focusGifExport);
        if (win.ShowDialog() == true && !string.IsNullOrWhiteSpace(win.OutputFilePath) && File.Exists(win.OutputFilePath))
        {
            var outPath = win.OutputFilePath;
            var isGif = win.ExportedAsGif || outPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
            var size = new FileInfo(outPath).Length;

            if (_settingsService.Current.Capture.RecordCapturesInHistory)
            {
                await RecordCaptureInHistoryAsync(
                    outPath,
                    isGif ? CaptureKind.ScreenGif : CaptureKind.ScreenRecording,
                    isGif ? MediaKind.Gif : MediaKind.Video,
                    0,
                    0,
                    durationSeconds: null,
                    ocrText: null);
            }

            NotifyInfo(LocalizationService.Instance.Format("Capture_RecSavedNotice", Path.GetFileName(outPath)));
            ShowFloatingPreviewForRecording(
                new ScreenRecordingResult(true, outPath, size, DurationSeconds: 0, Width: 0, Height: 0),
                isGif);
        }
    }

    private async Task LoadRecordingThumbnailAsync(FloatingPreviewWindow preview, string filePath, bool isGif)
    {
        try
        {
            if (isGif)
            {
                var gifThumb = await Task.Run(() => CaptureBitmapHelper.FileToFrozenBitmapSource(filePath, decodePixelWidth: 340));
                if (gifThumb is not null)
                    await preview.Dispatcher.InvokeAsync(() => preview.SetPreviewBitmap(gifThumb));
                return;
            }

            var dep = await _dependencyManager.GetStatusAsync().ConfigureAwait(false);
            if (!dep.IsFfmpegReady || string.IsNullOrWhiteSpace(dep.FfmpegPath) || !File.Exists(dep.FfmpegPath))
                return;

            var tempPng = Path.Combine(Path.GetTempPath(), $"d2u_vthumb_{Guid.NewGuid():N}.png");
            try
            {
                var args = ScreenRecordingArgumentBuilder.BuildThumbnailFrameArguments(filePath, tempPng);
                var res = await _processRunner.RunBufferedAsync(dep.FfmpegPath, args, timeout: TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                if (res.ExitCode == 0 && File.Exists(tempPng))
                {
                    var thumb = CaptureBitmapHelper.FileToFrozenBitmapSource(tempPng, decodePixelWidth: 340);
                    if (thumb is not null)
                        await preview.Dispatcher.InvokeAsync(() => preview.SetPreviewBitmap(thumb));
                }
            }
            finally
            {
                try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }
            }
        }
        catch { }
    }

    private void OpenScreenshotInDefaultViewer(FloatingPreviewWindow preview, byte[] encodedBytes, string extension)
    {
        if (preview.HasDefinitiveSavedFile &&
            !string.IsNullOrWhiteSpace(preview.ActiveFilePath) &&
            File.Exists(preview.ActiveFilePath))
        {
            _shell.OpenFile(preview.ActiveFilePath);
            return;
        }

        if (encodedBytes is null || encodedBytes.Length == 0)
            return;

        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "down2u_preview_view");
            Directory.CreateDirectory(dir);
            // Lazily prune stale viewer files older than 24 hours
            foreach (var old in Directory.EnumerateFiles(dir))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-24))
                        File.Delete(old);
                }
                catch { }
            }

            var cleanExt = string.IsNullOrWhiteSpace(extension) ? "png" : extension.Trim().TrimStart('.');
            var viewPath = Path.Combine(dir, $"capture_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.{cleanExt}");
            File.WriteAllBytes(viewPath, encodedBytes);
            _shell.OpenFile(viewPath);
        }
        catch
        {
            NotifyError("Error_OpenFileFailed");
        }
    }

    private async Task DeleteCapturedFileToRecycleBinAsync(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
                _recycleBin.MoveToRecycleBin(filePath);

            var recent = await _historyRepo.QueryCapturesFilteredAsync(limit: 200);
            var match = recent.FirstOrDefault(h =>
                !string.IsNullOrWhiteSpace(h.FilePath) &&
                string.Equals(h.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                await _historyRepo.DeleteAsync(match.Id);

            HistoryRecorded?.Invoke(this, EventArgs.Empty);
            NotifyInfo(LocalizationService.Instance["Capture_DeletedToRecycleBinNotice"]);
        }
        catch
        {
            NotifyError("Error_PermissionDenied");
        }
    }

    private void RegisterAndShowFloatingPreview(FloatingPreviewWindow preview)
    {
        while (_activeFloatingPreviews.Count >= MaxStackedFloatingPreviews)
        {
            var oldest = _activeFloatingPreviews[0];
            _activeFloatingPreviews.RemoveAt(0);
            try { oldest.Close(); } catch { }
        }

        _activeFloatingPreviews.Add(preview);
        preview.Closed += (_, _) =>
        {
            _activeFloatingPreviews.Remove(preview);
            ReflowFloatingPreviews();
        };
        preview.SizeChanged += (_, _) => ReflowFloatingPreviews();

        preview.Show();
        ReflowFloatingPreviews();
    }

    private void ReflowFloatingPreviews()
    {
        double offset = 0;
        // Stack newest at bottom-right and older previews upward cleanly
        for (var i = _activeFloatingPreviews.Count - 1; i >= 0; i--)
        {
            var p = _activeFloatingPreviews[i];
            p.SetStackBottomOffset(offset);
            var h = p.ActualHeight > 0 ? p.ActualHeight : 255;
            offset += h + 6;
        }
    }

    public void PinImageFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;
        try
        {
            var bytes = File.ReadAllBytes(filePath);
            var bmp = CaptureBitmapHelper.BytesToFrozenBitmapSource(bytes);
            if (bmp is not null)
            {
                var cap = _settingsService.Current.Capture ?? CaptureSettings.CreateDefault();
                var srcBuffer = CaptureBitmapHelper.ToCaptureImageBuffer(bmp, "File");
                var exportReq = new CaptureExportRequest
                {
                    Format = CaptureFilenameHelper.ResolveImageFormatFromFilePath(filePath, cap.CaptureImageFormat),
                    Quality = cap.CaptureImageQuality,
                    StripMetadata = cap.StripCaptureMetadata
                };
                ShowPinnedWindow(
                    bmp,
                    srcBuffer,
                    exportReq,
                    hasSensitiveRedactions: false,
                    initialSavedFilePath: filePath,
                    kind: CaptureKind.Screenshot,
                    windowTitle: null);
            }
        }
        catch { }
    }

    private void ShowPinnedWindow(
        System.Windows.Media.Imaging.BitmapSource bmp,
        CaptureImageBuffer srcBuffer,
        CaptureExportRequest exportReq,
        bool hasSensitiveRedactions,
        string? initialSavedFilePath = null,
        CaptureKind kind = CaptureKind.Screenshot,
        string? windowTitle = null)
    {
        var pin = new PinnedCaptureWindow(bmp, initialSavedFilePath);
        var currentSavedPath = initialSavedFilePath;
        var isCopyInFlight = false;
        var isSaveInFlight = false;

        pin.OcrRequested += async (_, _) =>
        {
            var ocrBuffer = await PrepareEditedBufferForOcrAsync(srcBuffer, exportReq);
            if (ocrBuffer is not null)
                await RunInstantOcrOnBufferAsync(ocrBuffer, IntPtr.Zero);
        };

        pin.EditRequested += async (_, _) =>
        {
            await HandleDirectCapturedBufferAsync(srcBuffer, kind, windowTitle, IntPtr.Zero, forceOpenEditor: true);
        };

        pin.CopyRequested += async (_, _) =>
        {
            if (isCopyInFlight)
                return;

            isCopyInFlight = true;
            try
            {
                if (string.IsNullOrWhiteSpace(currentSavedPath) || !File.Exists(currentSavedPath))
                {
                    var saved = await SaveScreenshotToDefaultFolderAsync(
                        srcBuffer,
                        exportReq,
                        kind,
                        bmp.PixelWidth,
                        bmp.PixelHeight,
                        windowTitle,
                        hasSensitiveRedactions);

                    if (saved.Success && !string.IsNullOrWhiteSpace(saved.OutputFilePath))
                    {
                        currentSavedPath = saved.OutputFilePath;
                        CaptureBitmapHelper.CopyImageToClipboard(saved.EncodedBytes, currentSavedPath);
                        NotifyInfo(LocalizationService.Instance.Format("Capture_CopiedAndSavedNotice", Path.GetFileName(currentSavedPath)));
                        return;
                    }
                }

                CaptureBitmapHelper.CopyBitmapToClipboard(bmp, currentSavedPath);
                NotifyInfo(LocalizationService.Instance["Capture_CopiedNotice"]);
            }
            finally
            {
                isCopyInFlight = false;
            }
        };

        pin.SaveRequested += async (_, _) =>
        {
            if (isSaveInFlight)
                return;

            isSaveInFlight = true;
            var prevTopmost = pin.Topmost;
            try
            {
                pin.Topmost = false;
                var preferredName = !string.IsNullOrWhiteSpace(currentSavedPath)
                    ? Path.GetFileName(currentSavedPath)
                    : null;
                var preferredDir = !string.IsNullOrWhiteSpace(currentSavedPath)
                    ? Path.GetDirectoryName(currentSavedPath)
                    : null;
                var destinationPath = PickScreenshotSaveFilePath(
                    kind,
                    bmp.PixelWidth,
                    bmp.PixelHeight,
                    windowTitle,
                    preferredFileName: preferredName,
                    preferredDirectory: preferredDir,
                    owner: pin);

                if (string.IsNullOrWhiteSpace(destinationPath))
                    return;

                var saved = await _annotationRenderer.RenderAndSaveToFileAsync(
                    srcBuffer,
                    exportReq,
                    destinationPath);

                if (saved.Success && !string.IsNullOrWhiteSpace(saved.OutputFilePath))
                {
                    currentSavedPath = saved.OutputFilePath;
                    await RecordSavedCaptureIfEligibleAsync(
                        saved.OutputFilePath,
                        kind,
                        saved.OutputWidth,
                        saved.OutputHeight,
                        srcBuffer,
                        exportReq,
                        hasSensitiveRedactions);
                    NotifyInfo(LocalizationService.Instance.Format("Capture_SavedAndCopiedNotice", Path.GetFileName(saved.OutputFilePath)));
                }
                else
                {
                    NotifyError(saved.ErrorResourceKey ?? "Error_PermissionDenied");
                }
            }
            finally
            {
                try { pin.Topmost = prevTopmost; } catch { }
                isSaveInFlight = false;
            }
        };
        pin.Closed += (_, _) => _pinnedWindows.Remove(pin);
        _pinnedWindows.Add(pin);
        pin.Show();
    }

    private void CloseFloatingPreview()
    {
        foreach (var p in _activeFloatingPreviews.ToList())
        {
            try { p.Close(); } catch { }
        }
        _activeFloatingPreviews.Clear();
    }

    private async Task<string> RecordCaptureInHistoryAsync(
        string filePath,
        CaptureKind captureKind,
        MediaKind mediaKind,
        int width,
        int height,
        int? durationSeconds,
        string? ocrText)
    {
        var id = Guid.NewGuid().ToString("N");
        try
        {
            var size = File.Exists(filePath) ? new FileInfo(filePath).Length : 0;
            var entry = new HistoryEntry
            {
                Id = id,
                Url = string.Empty,
                Title = Path.GetFileNameWithoutExtension(filePath),
                Author = string.Empty,
                PlatformId = "capture",
                PlatformName = LocalizationService.Instance["Capture_HistorySourceName"],
                ThumbnailPath = mediaKind == MediaKind.Image ? filePath : null,
                FilePath = filePath,
                FileSizeBytes = size,
                Format = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant(),
                Resolution = width > 0 && height > 0 ? $"{width}×{height}" : string.Empty,
                DurationSeconds = durationSeconds,
                DownloadedAtUtc = DateTime.UtcNow,
                MediaKind = mediaKind,
                OperationType = HistoryOperationType.Capture,
                CaptureKind = captureKind,
                IsFavorite = false,
                OcrText = ocrText
            };

            await _historyRepo.AddAsync(entry).ConfigureAwait(false);
            HistoryRecorded?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.Warn("Capture.History", $"Failed saving capture history entry: {ex.Message}");
        }
        return id;
    }

    private void SaveLastCapturedRegion(CaptureRegion region)
    {
        try
        {
            var monitors = _captureService.GetMonitors();
            var saved = CaptureCoordinateHelper.CreateSavedRegion(region, monitors);
            _settingsService.Current.Capture.LastCaptureRegionJson = CaptureCoordinateHelper.SerializeSavedRegion(saved);
            _ = _settingsService.SaveSilentAsync(_settingsService.Current);
        }
        catch { }
    }

    private async Task<IReadOnlyList<BeautifulScreenshotPreset>> LoadAllBeautifulPresetsAsync()
    {
        var list = _beautifulService.GetBuiltInPresets().ToList();
        try
        {
            var custom = await _presetRepo.GetAllAsync(CapturePresetType.BeautifulScreenshot);
            foreach (var p in custom)
            {
                try
                {
                    var parsed = System.Text.Json.JsonSerializer.Deserialize<BeautifulScreenshotPreset>(p.ConfigJson);
                    if (parsed is not null)
                        list.Add(parsed with { Id = p.Id, Name = p.Name, IsBuiltIn = false });
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static void RestoreFocus(IntPtr previousHwnd)
    {
        if (previousHwnd != IntPtr.Zero && NativeCaptureInterop.IsWindow(previousHwnd))
        {
            try { NativeCaptureInterop.SetForegroundWindow(previousHwnd); } catch { }
        }
    }

    private static Window CreateCompactStatusPill(string initialText, Action? onCancel, string actionButtonLabel = "Esc")
    {
        var textBlock = new TextBlock
        {
            Text = initialText,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 248)),
            VerticalAlignment = VerticalAlignment.Center
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(textBlock);

        if (onCancel is not null)
        {
            var cancelBtn = new Button
            {
                Content = actionButtonLabel,
                Margin = new Thickness(12, 0, 0, 0),
                Padding = new Thickness(9, 3, 9, 3),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(252, 165, 165)),
                Background = new SolidColorBrush(Color.FromArgb(40, 252, 165, 165)),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            cancelBtn.Click += (_, _) => onCancel();
            panel.Children.Add(cancelBtn);
        }

        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            Tag = textBlock,
            Content = new Border
            {
                Margin = new Thickness(10),
                Padding = new Thickness(16, 10, 16, 10),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(238, 20, 22, 29)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(80, 167, 204, 247)),
                BorderThickness = new Thickness(1),
                Child = panel
            }
        };

        win.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            NativeCaptureInterop.TrySetExcludeFromCapture(hwnd, true);
        };

        win.Loaded += (_, _) =>
        {
            var wa = SystemParameters.WorkArea;
            win.Left = wa.Left + (wa.Width - win.ActualWidth) / 2;
            win.Top = wa.Top + 28;
        };

        if (onCancel is not null)
        {
            win.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    onCancel();
                    e.Handled = true;
                }
            };
        }

        return win;
    }

    private static void UpdateCompactStatusPill(Window pill, string text)
    {
        pill.Dispatcher.BeginInvoke(() =>
        {
            if (pill.Tag is TextBlock tb)
                tb.Text = text;
        });
    }

    private void NotifyInfo(string message) =>
        TransientNoticeRequested?.Invoke(this, (message, false));

    private void NotifyError(string resourceKey) =>
        TransientNoticeRequested?.Invoke(this, (LocalizationService.Instance[resourceKey], true));

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _hotkeyService.HotkeyPressed -= OnGlobalHotkeyPressed;
        _recorderService.TelemetryUpdated -= OnRecorderTelemetryUpdated;
        _settingsService.SettingsChanged -= OnSettingsChanged;

        try { _activeDelayOrScrollCts?.Cancel(); } catch { }
        try { _activeDelayOrScrollCts?.Dispose(); } catch { }

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            CloseFloatingPreview();
            CloseRecordingHud();
            foreach (var pin in _pinnedWindows.ToList())
            {
                try { pin.Close(); } catch { }
            }
            _pinnedWindows.Clear();
        });

        _hotkeyService.Dispose();
        _recorderService.Dispose();
    }
}
