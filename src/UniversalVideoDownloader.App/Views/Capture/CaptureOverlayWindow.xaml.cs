using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Capture;

namespace UniversalVideoDownloader.App.Views.Capture;

public enum CaptureOverlayMode
{
    ScreenshotRegion,
    OcrRegion,
    ScrollingRegion,
    RecordingRegion,
    EditExistingBuffer
}

public enum CaptureOverlayOutcome
{
    Cancelled,
    Copy,
    Save,
    Pin,
    Ocr,
    SendToConverter,
    OpenExternal,
    StartRecording,
    ConfirmSimpleRegion,
    AutoPostAction,
    SwitchToDelayed3,
    SwitchToDelayed5,
    CaptureWindow
}

public sealed class CaptureOverlayResult
{
    public CaptureOverlayOutcome Outcome { get; init; } = CaptureOverlayOutcome.Cancelled;
    public CaptureRegion SelectedPhysicalRegion { get; init; } = new(0, 0, 0, 0);
    public CaptureRegion? RelativeCropRegion { get; init; }
    public IReadOnlyList<AnnotationItem> Annotations { get; init; } = [];
    public BeautifulScreenshotPreset? SelectedBeautifulPreset { get; init; }
    public bool HasSensitiveRedactions { get; init; }
    public string? DestinationFilePath { get; init; }
    public long SelectedWindowHandle { get; init; }
    public string? SelectedWindowTitle { get; init; }

    // Remembered Editor Style Preferences
    public AnnotationToolType LastTool { get; init; } = AnnotationToolType.Select;
    public string LastColorHex { get; init; } = "#FF4D4F";
    public double LastThickness { get; init; } = 3.0;
    public double LastFontSize { get; init; } = 18.0;
    public double LastOpacity { get; init; } = 1.0;
    public int LastBlurRadius { get; init; } = 16;
    public int LastPixelBlockSize { get; init; } = 14;
    public bool LastShapeFilled { get; init; }
    public bool LastTextBackgroundPill { get; init; } = true;

    // Scrolling options when Outcome == ConfirmSimpleRegion in ScrollingRegion mode
    public ScrollingCaptureMode ScrollingMode { get; init; } = ScrollingCaptureMode.AutoScroll;

    // Recording options when Outcome == StartRecording
    public RecordingOutputFormat RecordingFormat { get; init; } = RecordingOutputFormat.Mp4;
    public RecordingQualityPreset RecordingQuality { get; init; } = RecordingQualityPreset.Balanced;
    public int RecordingFps { get; init; } = 30;
    public bool RecordingIncludeCursor { get; init; } = true;
    public bool RecordingHighlightClicks { get; init; }
    public bool RecordingShowKeystrokes { get; init; }
    public bool RecordingSystemAudio { get; init; }
    public bool RecordingMicrophone { get; init; }
    public string? RecordingSystemAudioDeviceId { get; init; }
    public string? RecordingMicrophoneDeviceId { get; init; }
    public long RecordingWindowHandle { get; init; }
}

public partial class CaptureOverlayWindow : Window
{
    private sealed record BeautifulPresetOption(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record ScrollModeOption(ScrollingCaptureMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private enum AnnotationResizeHandle
    {
        None = 0,
        StartPoint = 1,
        EndPoint = 2,
        TopLeft = 3,
        TopRight = 4,
        BottomLeft = 5,
        BottomRight = 6
    }

    private readonly CaptureImageBuffer _desktopBuffer;
    private readonly BitmapSource _desktopBitmap;
    private readonly IReadOnlyList<WindowCaptureTarget> _visibleWindows;
    private readonly IReadOnlyList<MonitorInfo> _monitors;
    private readonly CaptureOverlayMode _mode;
    private readonly CaptureSettings _captureSettings;
    private readonly IReadOnlyList<BeautifulScreenshotPreset> _beautifulPresets;
    private readonly IBeautifulScreenshotService? _beautifulService;
    private readonly IReadOnlyList<AudioDeviceInfo> _outputAudioDevices;
    private readonly IReadOnlyList<AudioDeviceInfo> _inputAudioDevices;
    private readonly bool _allow120Fps;
    private readonly Func<CaptureRegion, Window, string?>? _pickSaveFilePath;
    private bool _isSaveDialogOpen;
    private bool _isInitializingControls;

    private readonly AnnotationDocument _document = new();
    private AnnotationToolType _activeTool = AnnotationToolType.Select;
    private string _activeColorHex = "#FF4D4F";
    private double _activeThickness = 3.0;
    private double _activeFontSize = 18.0;
    private double _activeOpacity = 1.0;
    private int _activeBlurRadius = 16;
    private int _activePixelBlockSize = 14;
    private bool _activeFillShape;
    private bool _activeTextBackgroundPill = true;

    // Selection state in DIP canvas coordinates
    private bool _hasSelection;
    private Rect _selectionDip;
    private bool _isDraggingSelection;
    private bool _isMovingSelection;
    private bool _isResizingSelection;
    private int _resizeEdges; // bitmask: 1=L, 2=T, 4=R, 8=B
    private Point _dragAnchorDip;
    private Rect _selectionBeforeDrag;
    private WindowCaptureTarget? _hoveredWindow;
    private WindowCaptureTarget? _snappedWindow;
    private bool _isWindowPickMode;

    // EditExistingBuffer Zoom + Pan state
    private double _editZoom = 1.0;
    private bool _isEditFitZoom = true;

    // Annotation drawing & editing state
    private bool _isDrawingAnnotation;
    private AnnotationItem? _inProgressAnnotation;
    private string? _selectedAnnotationId;
    private bool _isMovingAnnotation;
    private Point _annotationMoveLastBufPt;
    private AnnotationResizeHandle _activeAnnotationHandle = AnnotationResizeHandle.None;
    private bool _isDraggingCrop;
    private Point _cropStartDip;
    private DateTime _lastAnnotationClickUtc = DateTime.MinValue;
    private string? _lastClickedAnnotationId;

    // Inline text / callout edit state
    private Point _inlineTextAnchorDip;
    private string? _editingExistingTextAnnotationId;
    private AnnotationItem? _pendingCalloutItem;

    // Live Beautiful preview CTS
    private CancellationTokenSource? _beautifulPreviewCts;

    private static readonly string[] SwatchColors =
    [
        "#FF4D4F", "#F59E0B", "#FCD34D", "#22C55E", "#3B82F6", "#A7CCF7", "#D7C8F9", "#FFFFFF", "#111218"
    ];

    public CaptureOverlayResult Result { get; private set; } = new();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    public CaptureOverlayWindow(
        CaptureImageBuffer desktopBuffer,
        IReadOnlyList<WindowCaptureTarget> visibleWindows,
        CaptureOverlayMode mode,
        CaptureSettings captureSettings,
        IReadOnlyList<BeautifulScreenshotPreset> beautifulPresets,
        bool allow120Fps = false,
        IReadOnlyList<MonitorInfo>? monitors = null,
        Func<CaptureRegion, Window, string?>? pickSaveFilePath = null,
        IBeautifulScreenshotService? beautifulService = null,
        IReadOnlyList<AudioDeviceInfo>? outputAudioDevices = null,
        IReadOnlyList<AudioDeviceInfo>? inputAudioDevices = null)
    {
        InitializeComponent();
        _desktopBuffer = desktopBuffer;
        _desktopBitmap = CaptureBitmapHelper.ToFrozenBitmapSource(desktopBuffer);
        _visibleWindows = visibleWindows;
        _monitors = monitors ?? [];
        _mode = mode;
        _captureSettings = captureSettings;
        _beautifulPresets = beautifulPresets;
        _beautifulService = beautifulService;
        _outputAudioDevices = outputAudioDevices ?? [];
        _inputAudioDevices = inputAudioDevices ?? [];
        _allow120Fps = allow120Fps;
        _pickSaveFilePath = pickSaveFilePath;

        // Restore user's remembered tool & style preferences from CaptureSettings
        _activeTool = captureSettings.LastAnnotationTool is AnnotationToolType.Crop or AnnotationToolType.Eraser
            ? AnnotationToolType.Select
            : captureSettings.LastAnnotationTool;
        _activeColorHex = string.IsNullOrWhiteSpace(captureSettings.LastAnnotationColorHex) ? "#FF4D4F" : captureSettings.LastAnnotationColorHex;
        _activeThickness = Math.Clamp(captureSettings.LastAnnotationThickness, 1.0, 32.0);
        _activeFontSize = Math.Clamp(captureSettings.LastAnnotationFontSize, 10.0, 96.0);
        _activeOpacity = Math.Clamp(captureSettings.LastAnnotationOpacity, 0.2, 1.0);
        _activeBlurRadius = Math.Clamp(captureSettings.LastBlurRadius, 6, 48);
        _activePixelBlockSize = Math.Clamp(captureSettings.LastPixelBlockSize, 4, 64);
        _activeFillShape = captureSettings.LastShapeFilled;
        _activeTextBackgroundPill = captureSettings.LastTextBackgroundPill;

        if (_mode == CaptureOverlayMode.EditExistingBuffer)
        {
            DesktopImage.Visibility = Visibility.Collapsed;
            EditScrollViewer.Visibility = Visibility.Visible;
            EditDesktopImage.Source = _desktopBitmap;
            EditScrollViewer.ScrollChanged += (_, _) => SyncEditModeSelectionRect();
        }
        else
        {
            DesktopImage.Source = _desktopBitmap;
        }

        Cursor = mode == CaptureOverlayMode.EditExistingBuffer ? Cursors.Arrow : Cursors.Cross;

        InitializeToolbarControls();

        EditorToolbar.SizeChanged += FloatingToolbar_OnSizeChanged;
        RecordingSetupBar.SizeChanged += FloatingToolbar_OnSizeChanged;
        RegionConfirmBar.SizeChanged += FloatingToolbar_OnSizeChanged;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeCaptureInterop.TrySetExcludeFromCapture(hwnd, true);
            if (_mode == CaptureOverlayMode.EditExistingBuffer)
            {
                var wa = SystemParameters.WorkArea;
                WindowState = WindowState.Normal;
                Width = Math.Round(Math.Min(wa.Width * 0.92, Math.Max(860, _desktopBuffer.Width + 120)));
                Height = Math.Round(Math.Min(wa.Height * 0.92, Math.Max(580, _desktopBuffer.Height + 250)));
                Left = Math.Round(wa.Left + (wa.Width - Width) / 2);
                Top = Math.Round(wa.Top + (wa.Height - Height) / 2);
            }
            else
            {
                var vb = _desktopBuffer.ScreenRegion;
                SetWindowPos(hwnd, new IntPtr(-1), vb.X, vb.Y, vb.Width, vb.Height, 0x0040);
            }
        };

        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            ConfigureModeInstructions();
            UpdateDimMask();
            PositionInstructionBanner();

            if (_mode == CaptureOverlayMode.EditExistingBuffer)
            {
                EditModeTopBar.Visibility = Visibility.Visible;
                EditWindowChromeBorder.Visibility = Visibility.Visible;
                EditHeaderDimensionsText.Text = $"{_desktopBuffer.Width} × {_desktopBuffer.Height} px";
                EditZoomControls.Visibility = Visibility.Visible;
                InstructionBanner.Visibility = Visibility.Collapsed;
                _hasSelection = true;
                ApplyEditModeZoom(fitToWindow: true);
                ShowActiveToolbarForSelection();
            }
        };

        Closed += (_, _) =>
        {
            try { _beautifulPreviewCts?.Cancel(); _beautifulPreviewCts?.Dispose(); } catch { }
        };
    }

    private void InitializeToolbarControls()
    {
        _isInitializingControls = true;
        try
        {
            ColorPalettePanel.Children.Clear();
            foreach (var hex in SwatchColors)
            {
                var swatchHex = hex;
                var btn = new Button
                {
                    Width = 18,
                    Height = 18,
                    Margin = new Thickness(0, 0, 4, 0),
                    Cursor = Cursors.Hand,
                    Tag = swatchHex,
                    ToolTip = swatchHex,
                    Background = (SolidColorBrush)new BrushConverter().ConvertFromString(swatchHex)!,
                    BorderBrush = string.Equals(swatchHex, _activeColorHex, StringComparison.OrdinalIgnoreCase)
                        ? Brushes.White
                        : new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                    BorderThickness = new Thickness(string.Equals(swatchHex, _activeColorHex, StringComparison.OrdinalIgnoreCase) ? 2 : 1)
                };
                btn.Click += (_, _) =>
                {
                    _activeColorHex = swatchHex;
                    RefreshColorSwatchBorders();
                    ApplyStyleToSelectedAnnotationIfAny(colorHex: swatchHex);
                };
                ColorPalettePanel.Children.Add(btn);
            }

            var thicknesses = new double[] { 2, 3, 5, 8, 12 };
            ThicknessCombo.ItemsSource = thicknesses;
            ThicknessCombo.SelectedItem = thicknesses.OrderBy(t => Math.Abs(t - _activeThickness)).First();

            var fontSizes = new double[] { 14, 18, 24, 32, 44 };
            FontSizeCombo.ItemsSource = fontSizes;
            FontSizeCombo.SelectedItem = fontSizes.OrderBy(f => Math.Abs(f - _activeFontSize)).First();

            FillShapeCheck.IsChecked = _activeFillShape;
            TextPillCheck.IsChecked = _activeTextBackgroundPill;
            RedactionStrengthSlider.Value = Math.Clamp(_activeBlurRadius, 6, 40);
            OpacitySlider.Value = Math.Clamp(_activeOpacity, 0.2, 1.0);

            var loc = LocalizationService.Instance;
            var presetOptions = new List<BeautifulPresetOption> { new(string.Empty, loc["Capture_BeautifulNone"]) };
            foreach (var p in _beautifulPresets)
                presetOptions.Add(new BeautifulPresetOption(p.Id, p.Name));
            BeautifulPresetCombo.ItemsSource = presetOptions;
            BeautifulPresetCombo.DisplayMemberPath = nameof(BeautifulPresetOption.Name);
            BeautifulPresetCombo.SelectedIndex = 0;

            // Scrolling mode selector
            ScrollModeCombo.ItemsSource = new[]
            {
                new ScrollModeOption(ScrollingCaptureMode.AutoScroll, loc["Capture_ScrollModeAuto"]),
                new ScrollModeOption(ScrollingCaptureMode.ManualAssisted, loc["Capture_ScrollModeManual"])
            };
            ScrollModeCombo.SelectedIndex = _captureSettings.DefaultScrollingMode == ScrollingCaptureMode.ManualAssisted ? 1 : 0;
            ScrollModeCombo.Visibility = _mode == CaptureOverlayMode.ScrollingRegion ? Visibility.Visible : Visibility.Collapsed;

            // Recording setup options
            RecFormatCombo.ItemsSource = new[] { RecordingOutputFormat.Mp4, RecordingOutputFormat.WebM, RecordingOutputFormat.Gif };
            RecFormatCombo.SelectedItem = _captureSettings.RecordingFormat;

            var fpsList = _allow120Fps ? new[] { 15, 30, 60, 120 } : new[] { 15, 30, 60 };
            RecFpsCombo.ItemsSource = fpsList.Select(f => $"{f} FPS").ToList();
            var defaultFps = _allow120Fps ? _captureSettings.RecordingFps : Math.Min(60, _captureSettings.RecordingFps);
            RecFpsCombo.SelectedItem = $"{defaultFps} FPS";
            if (RecFpsCombo.SelectedIndex < 0) RecFpsCombo.SelectedIndex = 1;

            RecQualityCombo.ItemsSource = Enum.GetValues<RecordingQualityPreset>();
            RecQualityCombo.SelectedItem = _captureSettings.RecordingQuality;

            RecCursorCheck.IsChecked = _captureSettings.RecordingIncludeCursor;
            RecClicksCheck.IsChecked = _captureSettings.RecordingHighlightClicks;
            RecKeystrokesCheck.IsChecked = _captureSettings.RecordingShowKeystrokes;
            RecSysAudioCheck.IsChecked = _captureSettings.RecordingSystemAudioEnabled;
            RecMicCheck.IsChecked = _captureSettings.RecordingMicrophoneEnabled;

            // Audio device pickers directly in setup bar
            var sysDevices = new List<AudioDeviceInfo> { new(string.Empty, loc["Capture_AudioDeviceDefault"], false, true) };
            sysDevices.AddRange(_outputAudioDevices);
            RecSysDeviceCombo.ItemsSource = sysDevices;
            RecSysDeviceCombo.SelectedItem = sysDevices.FirstOrDefault(d =>
                string.Equals(d.Id, _captureSettings.RecordingSystemAudioDeviceId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                ?? sysDevices[0];

            var micDevices = new List<AudioDeviceInfo> { new(string.Empty, loc["Capture_AudioDeviceDefault"], true, true) };
            micDevices.AddRange(_inputAudioDevices);
            RecMicDeviceCombo.ItemsSource = micDevices;
            RecMicDeviceCombo.SelectedItem = micDevices.FirstOrDefault(d =>
                string.Equals(d.Id, _captureSettings.RecordingMicrophoneDeviceId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                ?? micDevices[0];

            UpdateRecordingAudioDeviceVisibility();
            HighlightActiveToolButton();
        }
        finally
        {
            _isInitializingControls = false;
        }
    }

    private void UpdateRecordingAudioDeviceVisibility()
    {
        var showSys = RecSysAudioCheck.IsChecked == true;
        var showMic = RecMicCheck.IsChecked == true;
        RecSysDeviceHost.Visibility = showSys ? Visibility.Visible : Visibility.Collapsed;
        RecMicDeviceHost.Visibility = showMic ? Visibility.Visible : Visibility.Collapsed;
        RecAudioDevicesRow.Visibility = (showSys || showMic) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ConfigureModeInstructions()
    {
        var loc = LocalizationService.Instance;
        InstructionText.Text = _mode switch
        {
            CaptureOverlayMode.OcrRegion => loc["Capture_OverlayHintOcr"],
            CaptureOverlayMode.ScrollingRegion => loc["Capture_OverlayHintScroll"],
            CaptureOverlayMode.RecordingRegion => loc["Capture_OverlayHintRecord"],
            CaptureOverlayMode.EditExistingBuffer => loc["Capture_OverlayHintEdit"],
            _ => loc["Capture_OverlayHintRegion"]
        };

        QuickModeSwitcherPanel.Visibility = _mode == CaptureOverlayMode.ScreenshotRegion
            ? Visibility.Visible
            : Visibility.Collapsed;

        RegionConfirmPrimaryBtn.Content = _mode switch
        {
            CaptureOverlayMode.OcrRegion => loc["Capture_ActionExtractText"],
            CaptureOverlayMode.ScrollingRegion => loc["Capture_ActionStartScroll"],
            _ => loc["Action_Confirm"]
        };
    }

    private void RefreshColorSwatchBorders()
    {
        foreach (var child in ColorPalettePanel.Children.OfType<Button>())
        {
            var isSel = string.Equals(child.Tag as string, _activeColorHex, StringComparison.OrdinalIgnoreCase);
            child.BorderBrush = isSel ? Brushes.White : new SolidColorBrush(Color.FromArgb(90, 255, 255, 255));
            child.BorderThickness = new Thickness(isSel ? 2 : 1);
        }
    }

    private void HighlightActiveToolButton()
    {
        var buttons = new[]
        {
            ToolSelectBtn, ToolArrowBtn, ToolLineBtn, ToolRectBtn, ToolEllipseBtn,
            ToolFreehandBtn, ToolHighlighterBtn, ToolTextBtn, ToolCalloutBtn, ToolStepBtn, ToolSpotlightBtn,
            ToolBlurBtn, ToolPixelateBtn, ToolRedactBtn, ToolEraserBtn, ToolCropBtn
        };
        foreach (var btn in buttons)
        {
            var isMatch = Enum.TryParse<AnnotationToolType>(btn.Tag as string, out var t) && t == _activeTool;
            btn.Background = isMatch
                ? new SolidColorBrush(Color.FromArgb(80, 167, 204, 247))
                : Brushes.Transparent;
        }
    }

    // ==================== EDIT-EXISTING-BUFFER ZOOM & SCROLL ====================

    private void ApplyEditModeZoom(bool fitToWindow)
    {
        if (_mode != CaptureOverlayMode.EditExistingBuffer)
            return;

        _isEditFitZoom = fitToWindow;
        var availW = Math.Max(160, ActualWidth - 64);
        var availH = Math.Max(160, ActualHeight - 236);

        if (fitToWindow)
        {
            // For tall scrolling screenshots, fit to width cleanly so text remains readable instead of squishing vertically!
            var isTallScroll = _desktopBuffer.Height > _desktopBuffer.Width * 1.8 && _desktopBuffer.Height > availH;
            _editZoom = isTallScroll
                ? Math.Clamp(availW / Math.Max(1.0, _desktopBuffer.Width), 0.25, 1.0)
                : Math.Clamp(Math.Min(availW / Math.Max(1.0, _desktopBuffer.Width), availH / Math.Max(1.0, _desktopBuffer.Height)), 0.15, 1.0);
        }

        _editZoom = Math.Clamp(_editZoom, 0.15, 4.0);
        var displayW = Math.Max(32, Math.Round(_desktopBuffer.Width * _editZoom));
        var displayH = Math.Max(32, Math.Round(_desktopBuffer.Height * _editZoom));
        EditViewportHost.Width = displayW;
        EditViewportHost.Height = displayH;
        EditDesktopImage.Width = displayW;
        EditDesktopImage.Height = displayH;
        EditZoomLabel.Text = $"{(int)Math.Round(_editZoom * 100)}%";

        EditScrollViewer.UpdateLayout();
        SyncEditModeSelectionRect();
    }

    private void SyncEditModeSelectionRect()
    {
        if (_mode != CaptureOverlayMode.EditExistingBuffer || !IsLoaded)
            return;

        try
        {
            var origin = EditViewportHost.TranslatePoint(new Point(0, 0), OverlayCanvas);
            _selectionDip = new Rect(origin.X, origin.Y, EditViewportHost.ActualWidth, EditViewportHost.ActualHeight);
            UpdateSelectionVisuals();
        }
        catch
        {
            // Layout not yet measured
        }
    }

    private void ZoomIn_OnClick(object sender, RoutedEventArgs e)
    {
        _editZoom = Math.Clamp(_editZoom * 1.2, 0.15, 4.0);
        ApplyEditModeZoom(fitToWindow: false);
    }

    private void ZoomOut_OnClick(object sender, RoutedEventArgs e)
    {
        _editZoom = Math.Clamp(_editZoom / 1.2, 0.15, 4.0);
        ApplyEditModeZoom(fitToWindow: false);
    }

    private void ZoomFit_OnClick(object sender, RoutedEventArgs e) => ApplyEditModeZoom(fitToWindow: true);

    // ==================== QUICK MODE SWITCHER (INITIAL OVERLAY BANNER) ====================

    private void QuickModeFullscreen_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isWindowPickMode)
            SetWindowPickMode(false);

        var monBounds = GetActiveMonitorDipBoundsForSelection().Bounds;
        if (_monitors.Count > 0 && NativeCaptureInterop.GetCursorPos(out var pt))
        {
            var mon = CaptureCoordinateHelper.FindMonitorAtPhysicalPoint(_monitors, pt.X, pt.Y) ?? _monitors[0];
            monBounds = GetMonitorDipBounds(mon).Bounds;
        }
        _selectionDip = monBounds;
        _hasSelection = _selectionDip.Width >= 8 && _selectionDip.Height >= 8;
        InstructionBanner.Visibility = Visibility.Collapsed;
        MagnifierCard.Visibility = Visibility.Collapsed;
        HoverWindowRect.Visibility = Visibility.Collapsed;
        UpdateSelectionVisuals();

        if (_captureSettings.CapturePostAction != CapturePostAction.OpenEditor)
            CompleteWithOutcome(CaptureOverlayOutcome.AutoPostAction);
        else
            ShowActiveToolbarForSelection();
    }

    private void QuickModeWindow_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_mode != CaptureOverlayMode.ScreenshotRegion || _hasSelection)
            return;

        SetWindowPickMode(!_isWindowPickMode);
    }

    private void SetWindowPickMode(bool enabled)
    {
        _isWindowPickMode = enabled;
        _hoveredWindow = null;
        HoverWindowRect.Visibility = Visibility.Collapsed;
        DimensionsBadge.Visibility = Visibility.Collapsed;

        QuickModeWindowBtn.Background = enabled
            ? new SolidColorBrush(Color.FromArgb(85, 167, 204, 247))
            : Brushes.Transparent;
        QuickModeWindowBtn.Foreground = enabled
            ? Brushes.White
            : new SolidColorBrush(Color.FromRgb(167, 204, 247));

        if (enabled)
        {
            InstructionText.Text = LocalizationService.Instance["Capture_OverlayHintWindow"];
            MagnifierCard.Visibility = Visibility.Collapsed;
            Cursor = Cursors.Arrow;
        }
        else
        {
            ConfigureModeInstructions();
            Cursor = Cursors.Cross;
        }

        UpdateDimMask();
        PositionInstructionBanner();
    }

    private void QuickModeDelay3_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CompleteWithOutcome(CaptureOverlayOutcome.SwitchToDelayed3);
    }

    private void QuickModeDelay5_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CompleteWithOutcome(CaptureOverlayOutcome.SwitchToDelayed5);
    }

    // ==================== MOUSE INTERACTION ====================

    private bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        var current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
                return true;

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private bool IsSourceInsideFloatingToolbar(DependencyObject? source) =>
        IsDescendantOf(source, EditorToolbar) ||
        IsDescendantOf(source, RecordingSetupBar) ||
        IsDescendantOf(source, RegionConfirmBar) ||
        IsDescendantOf(source, InstructionBanner);

    private void OverlayCanvas_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var origSource = e.OriginalSource as DependencyObject;
        if (IsDescendantOf(origSource, InlineTextBoxHost))
            return;

        if (IsSourceInsideFloatingToolbar(origSource))
        {
            e.Handled = true;
            return;
        }

        if (InlineTextBoxHost.Visibility == Visibility.Visible)
        {
            CommitInlineText();
            return;
        }

        var pos = e.GetPosition(OverlayCanvas);

        // Phase 1: No selection yet -> dedicated Window Pick Mode OR freeform drag / single-click snap
        if (!_hasSelection)
        {
            if (_isWindowPickMode && _mode == CaptureOverlayMode.ScreenshotRegion)
            {
                UpdateWindowHover(pos);
                if (_hoveredWindow is not null && !_hoveredWindow.PhysicalBounds.IsEmpty)
                {
                    _selectionDip = PhysicalRegionToDipRect(_hoveredWindow.PhysicalBounds);
                    _hasSelection = _selectionDip.Width >= 8 && _selectionDip.Height >= 8;
                    _snappedWindow = _hoveredWindow;
                    InstructionBanner.Visibility = Visibility.Collapsed;
                    HoverWindowRect.Visibility = Visibility.Collapsed;
                    DimensionsBadge.Visibility = Visibility.Collapsed;
                    CompleteWithOutcome(CaptureOverlayOutcome.CaptureWindow);
                }
                e.Handled = true;
                return;
            }

            _isDraggingSelection = true;
            _dragAnchorDip = pos;
            _selectionDip = new Rect(pos, new Size(0, 0));
            _snappedWindow = null;
            HoverWindowRect.Visibility = Visibility.Collapsed;
            InstructionBanner.Visibility = Visibility.Collapsed;
            OverlayCanvas.CaptureMouse();
            e.Handled = true;
            return;
        }

        // Phase 2: Selection exists -> check annotation resize handles FIRST when Select tool is active
        if (_mode is CaptureOverlayMode.ScreenshotRegion or CaptureOverlayMode.EditExistingBuffer &&
            _activeTool == AnnotationToolType.Select &&
            !string.IsNullOrEmpty(_selectedAnnotationId))
        {
            var handle = HitTestSelectedAnnotationHandles(pos);
            if (handle != AnnotationResizeHandle.None)
            {
                _activeAnnotationHandle = handle;
                _document.BeginBatchEdit();
                OverlayCanvas.CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        // Check region selection resize edges
        var edges = HitTestSelectionEdges(pos);
        if (edges != 0 && _mode != CaptureOverlayMode.EditExistingBuffer)
        {
            _isResizingSelection = true;
            _resizeEdges = edges;
            _dragAnchorDip = pos;
            _selectionBeforeDrag = _selectionDip;
            _snappedWindow = null;
            HideToolbars();
            OverlayCanvas.CaptureMouse();
            e.Handled = true;
            return;
        }

        // Inside selection?
        if (_selectionDip.Contains(pos))
        {
            if (_mode is CaptureOverlayMode.ScreenshotRegion or CaptureOverlayMode.EditExistingBuffer)
            {
                if (_activeTool == AnnotationToolType.Select)
                {
                    var bufPt = DipToSelectionBufferPoint(pos);
                    var hit = _document.HitTest(bufPt.X, bufPt.Y, tolerance: 12);
                    if (hit is not null)
                    {
                        var now = DateTime.UtcNow;
                        var isDoubleClick = string.Equals(_lastClickedAnnotationId, hit.Id, StringComparison.Ordinal) &&
                                            (now - _lastAnnotationClickUtc).TotalMilliseconds < 420;
                        _lastClickedAnnotationId = hit.Id;
                        _lastAnnotationClickUtc = now;

                        _selectedAnnotationId = hit.Id;
                        SyncStyleControlsFromAnnotation(hit);

                        if (isDoubleClick && hit.Tool is AnnotationToolType.Text or AnnotationToolType.Callout)
                        {
                            BeginInlineTextForExistingAnnotation(hit);
                            e.Handled = true;
                            return;
                        }

                        _isMovingAnnotation = true;
                        _annotationMoveLastBufPt = bufPt;
                        _document.BeginBatchEdit();
                        OverlayCanvas.CaptureMouse();
                        RenderAnnotationsOverlay();
                        e.Handled = true;
                        return;
                    }

                    // Clicked empty space inside selection -> deselect annotation & move selection if allowed
                    if (!string.IsNullOrEmpty(_selectedAnnotationId))
                    {
                        _selectedAnnotationId = null;
                        RenderAnnotationsOverlay();
                    }

                    if (_mode != CaptureOverlayMode.EditExistingBuffer)
                    {
                        _isMovingSelection = true;
                        _dragAnchorDip = pos;
                        _selectionBeforeDrag = _selectionDip;
                        _snappedWindow = null;
                        HideToolbars();
                        OverlayCanvas.CaptureMouse();
                        e.Handled = true;
                        return;
                    }
                }
                else if (_activeTool == AnnotationToolType.Eraser)
                {
                    var bufPt = DipToSelectionBufferPoint(pos);
                    var hit = _document.HitTest(bufPt.X, bufPt.Y, tolerance: 14);
                    if (hit is not null)
                    {
                        if (string.Equals(_selectedAnnotationId, hit.Id, StringComparison.Ordinal))
                            _selectedAnnotationId = null;
                        _document.Remove(hit.Id);
                        RenderAnnotationsOverlay();
                        RefreshBeautifulLivePreview();
                    }
                    e.Handled = true;
                    return;
                }
                else if (_activeTool == AnnotationToolType.StepNumber)
                {
                    var bufPt = DipToSelectionBufferPoint(pos);
                    var stepItem = new AnnotationItem
                    {
                        Tool = AnnotationToolType.StepNumber,
                        StartX = bufPt.X,
                        StartY = bufPt.Y,
                        EndX = bufPt.X,
                        EndY = bufPt.Y,
                        ColorHex = _activeColorHex,
                        FontSize = _activeFontSize,
                        Opacity = _activeOpacity,
                        StepNumber = _document.NextStepNumber
                    };
                    _document.Add(stepItem);
                    _selectedAnnotationId = stepItem.Id;
                    RenderAnnotationsOverlay();
                    RefreshBeautifulLivePreview();
                    e.Handled = true;
                    return;
                }
                else if (_activeTool == AnnotationToolType.Text)
                {
                    BeginInlineText(pos);
                    e.Handled = true;
                    return;
                }
                else if (_activeTool == AnnotationToolType.Crop)
                {
                    _isDraggingCrop = true;
                    _cropStartDip = pos;
                    CropPreviewBorder.Visibility = Visibility.Visible;
                    Canvas.SetLeft(CropPreviewBorder, pos.X);
                    Canvas.SetTop(CropPreviewBorder, pos.Y);
                    CropPreviewBorder.Width = 0;
                    CropPreviewBorder.Height = 0;
                    OverlayCanvas.CaptureMouse();
                    e.Handled = true;
                    return;
                }
                else
                {
                    var bufPt = DipToSelectionBufferPoint(pos);
                    _inProgressAnnotation = new AnnotationItem
                    {
                        Tool = _activeTool,
                        StartX = bufPt.X,
                        StartY = bufPt.Y,
                        EndX = bufPt.X,
                        EndY = bufPt.Y,
                        ColorHex = _activeColorHex,
                        StrokeThickness = _activeThickness,
                        FontSize = _activeFontSize,
                        Opacity = _activeTool == AnnotationToolType.Highlighter ? Math.Min(_activeOpacity, 0.42) : _activeOpacity,
                        BlurRadius = _activeBlurRadius,
                        PixelBlockSize = _activePixelBlockSize,
                        FillShape = _activeFillShape,
                        TextBackgroundPill = _activeTextBackgroundPill,
                        Points = _activeTool is AnnotationToolType.Freehand or AnnotationToolType.Highlighter
                            ? [new AnnotationPoint(bufPt.X, bufPt.Y)]
                            : []
                    };
                    _isDrawingAnnotation = true;
                    OverlayCanvas.CaptureMouse();
                    RenderAnnotationsOverlay();
                    e.Handled = true;
                    return;
                }
            }
            else
            {
                _isMovingSelection = true;
                _dragAnchorDip = pos;
                _selectionBeforeDrag = _selectionDip;
                _snappedWindow = null;
                HideToolbars();
                OverlayCanvas.CaptureMouse();
                e.Handled = true;
                return;
            }
        }
        else if (_mode != CaptureOverlayMode.EditExistingBuffer)
        {
            _document.ClearAnnotations();
            _document.ResetCrop();
            _selectedAnnotationId = null;
            _hasSelection = false;
            _snappedWindow = null;
            _isDraggingSelection = true;
            _dragAnchorDip = pos;
            _selectionDip = new Rect(pos, new Size(0, 0));
            HideToolbars();
            BeautifulLivePreviewCard.Visibility = Visibility.Collapsed;
            OverlayCanvas.CaptureMouse();
            UpdateSelectionVisuals();
            e.Handled = true;
        }
    }

    private void OverlayCanvas_OnMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(OverlayCanvas);

        if (_isDraggingSelection)
        {
            var x = Math.Min(_dragAnchorDip.X, pos.X);
            var y = Math.Min(_dragAnchorDip.Y, pos.Y);
            var w = Math.Abs(pos.X - _dragAnchorDip.X);
            var h = Math.Abs(pos.Y - _dragAnchorDip.Y);
            _selectionDip = new Rect(x, y, w, h);
            _hasSelection = w >= 4 && h >= 4;
            UpdateSelectionVisuals();
            UpdateMagnifier(pos);
            return;
        }

        if (_isMovingSelection)
        {
            var dx = pos.X - _dragAnchorDip.X;
            var dy = pos.Y - _dragAnchorDip.Y;
            var nx = Math.Clamp(_selectionBeforeDrag.X + dx, 0, Math.Max(0, ActualWidth - _selectionBeforeDrag.Width));
            var ny = Math.Clamp(_selectionBeforeDrag.Y + dy, 0, Math.Max(0, ActualHeight - _selectionBeforeDrag.Height));
            _selectionDip = new Rect(nx, ny, _selectionBeforeDrag.Width, _selectionBeforeDrag.Height);
            UpdateSelectionVisuals();
            return;
        }

        if (_isResizingSelection)
        {
            var dx = pos.X - _dragAnchorDip.X;
            var dy = pos.Y - _dragAnchorDip.Y;
            var left = _selectionBeforeDrag.Left;
            var top = _selectionBeforeDrag.Top;
            var right = _selectionBeforeDrag.Right;
            var bottom = _selectionBeforeDrag.Bottom;

            if ((_resizeEdges & 1) != 0) left = Math.Min(right - 16, Math.Max(0, left + dx));
            if ((_resizeEdges & 2) != 0) top = Math.Min(bottom - 16, Math.Max(0, top + dy));
            if ((_resizeEdges & 4) != 0) right = Math.Max(left + 16, Math.Min(ActualWidth, right + dx));
            if ((_resizeEdges & 8) != 0) bottom = Math.Max(top + 16, Math.Min(ActualHeight, bottom + dy));

            _selectionDip = new Rect(left, top, right - left, bottom - top);
            UpdateSelectionVisuals();
            return;
        }

        if (_activeAnnotationHandle != AnnotationResizeHandle.None && !string.IsNullOrEmpty(_selectedAnnotationId))
        {
            var target = _document.FindById(_selectedAnnotationId);
            if (target is not null)
            {
                var bufPt = DipToSelectionBufferPoint(pos);
                var sx = target.StartX;
                var sy = target.StartY;
                var ex = target.EndX;
                var ey = target.EndY;

                switch (_activeAnnotationHandle)
                {
                    case AnnotationResizeHandle.StartPoint:
                        sx = bufPt.X; sy = bufPt.Y;
                        break;
                    case AnnotationResizeHandle.EndPoint:
                        ex = bufPt.X; ey = bufPt.Y;
                        break;
                    case AnnotationResizeHandle.TopLeft:
                        sx = bufPt.X; sy = bufPt.Y;
                        break;
                    case AnnotationResizeHandle.TopRight:
                        ex = bufPt.X; sy = bufPt.Y;
                        break;
                    case AnnotationResizeHandle.BottomLeft:
                        sx = bufPt.X; ey = bufPt.Y;
                        break;
                    case AnnotationResizeHandle.BottomRight:
                        ex = bufPt.X; ey = bufPt.Y;
                        break;
                }

                _document.Resize(target.Id, sx, sy, ex, ey, recordUndo: false);
                RenderAnnotationsOverlay();
            }
            return;
        }

        if (_isDrawingAnnotation && _inProgressAnnotation is not null)
        {
            var bufPt = DipToSelectionBufferPoint(pos);
            var shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

            if (shift)
            {
                bufPt = ApplyShiftConstraint(_inProgressAnnotation.Tool, _inProgressAnnotation.StartX, _inProgressAnnotation.StartY, bufPt);
            }

            _inProgressAnnotation.EndX = bufPt.X;
            _inProgressAnnotation.EndY = bufPt.Y;
            if (_inProgressAnnotation.Tool is AnnotationToolType.Freehand or AnnotationToolType.Highlighter)
            {
                _inProgressAnnotation.Points.Add(new AnnotationPoint(bufPt.X, bufPt.Y));
            }
            RenderAnnotationsOverlay();
            return;
        }

        if (_isMovingAnnotation && !string.IsNullOrEmpty(_selectedAnnotationId))
        {
            var bufPt = DipToSelectionBufferPoint(pos);
            var dx = bufPt.X - _annotationMoveLastBufPt.X;
            var dy = bufPt.Y - _annotationMoveLastBufPt.Y;
            if (Math.Abs(dx) >= 0.5 || Math.Abs(dy) >= 0.5)
            {
                _document.Move(_selectedAnnotationId, dx, dy, recordUndo: false);
                _annotationMoveLastBufPt = bufPt;
                RenderAnnotationsOverlay();
            }
            return;
        }

        if (_isDraggingCrop)
        {
            var clamped = new Point(
                Math.Clamp(pos.X, _selectionDip.Left, _selectionDip.Right),
                Math.Clamp(pos.Y, _selectionDip.Top, _selectionDip.Bottom));
            var cx = Math.Min(_cropStartDip.X, clamped.X);
            var cy = Math.Min(_cropStartDip.Y, clamped.Y);
            Canvas.SetLeft(CropPreviewBorder, cx);
            Canvas.SetTop(CropPreviewBorder, cy);
            CropPreviewBorder.Width = Math.Abs(clamped.X - _cropStartDip.X);
            CropPreviewBorder.Height = Math.Abs(clamped.Y - _cropStartDip.Y);
            return;
        }

        // Hover phase before selection: show precision magnifier + auto-detected window bounds
        if (!_hasSelection && _mode != CaptureOverlayMode.EditExistingBuffer)
        {
            var origSource = e.OriginalSource as DependencyObject;
            if (IsSourceInsideFloatingToolbar(origSource))
            {
                Cursor = Cursors.Arrow;
                MagnifierCard.Visibility = Visibility.Collapsed;
                if (_isWindowPickMode && _hoveredWindow is not null)
                {
                    _hoveredWindow = null;
                    HoverWindowRect.Visibility = Visibility.Collapsed;
                    DimensionsBadge.Visibility = Visibility.Collapsed;
                    UpdateDimMask();
                }
                return;
            }

            if (_isWindowPickMode)
            {
                MagnifierCard.Visibility = Visibility.Collapsed;
                UpdateWindowHover(pos);
                Cursor = _hoveredWindow is not null ? Cursors.Hand : Cursors.Arrow;
            }
            else
            {
                Cursor = Cursors.Cross;
                UpdateMagnifier(pos);
                UpdateWindowHover(pos);
            }

            if (InstructionBanner.Visibility == Visibility.Visible)
                PositionInstructionBanner(pos);
        }
        else if (_hasSelection)
        {
            MagnifierCard.Visibility = Visibility.Collapsed;
            var origSource = e.OriginalSource as DependencyObject;
            if (IsSourceInsideFloatingToolbar(origSource) || IsDescendantOf(origSource, InlineTextBoxHost))
            {
                Cursor = Cursors.Arrow;
                return;
            }

            if (_activeTool == AnnotationToolType.Select && !string.IsNullOrEmpty(_selectedAnnotationId))
            {
                var handle = HitTestSelectedAnnotationHandles(pos);
                if (handle != AnnotationResizeHandle.None)
                {
                    Cursor = handle switch
                    {
                        AnnotationResizeHandle.TopLeft or AnnotationResizeHandle.BottomRight => Cursors.SizeNWSE,
                        AnnotationResizeHandle.TopRight or AnnotationResizeHandle.BottomLeft => Cursors.SizeNESW,
                        _ => Cursors.SizeAll
                    };
                    return;
                }
            }

            var edges = HitTestSelectionEdges(pos);
            Cursor = edges switch
            {
                1 or 4 => Cursors.SizeWE,
                2 or 8 => Cursors.SizeNS,
                3 or 12 => Cursors.SizeNWSE,
                6 or 9 => Cursors.SizeNESW,
                _ => _selectionDip.Contains(pos) && _activeTool != AnnotationToolType.Select
                    ? Cursors.Cross
                    : Cursors.Arrow
            };
        }
    }

    private static Point ApplyShiftConstraint(AnnotationToolType tool, double startX, double startY, Point endPt)
    {
        var dx = endPt.X - startX;
        var dy = endPt.Y - startY;

        if (tool is AnnotationToolType.Line or AnnotationToolType.Arrow)
        {
            var dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < 1e-3) return endPt;
            var angle = Math.Atan2(dy, dx);
            var snapped = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
            return new Point(startX + Math.Cos(snapped) * dist, startY + Math.Sin(snapped) * dist);
        }

        if (tool is AnnotationToolType.Rectangle or AnnotationToolType.Ellipse or AnnotationToolType.Blur
            or AnnotationToolType.Pixelate or AnnotationToolType.Redact or AnnotationToolType.Spotlight)
        {
            var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            return new Point(startX + Math.Sign(dx == 0 ? 1 : dx) * side, startY + Math.Sign(dy == 0 ? 1 : dy) * side);
        }

        return endPt;
    }

    private void OverlayCanvas_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (OverlayCanvas.IsMouseCaptured)
            OverlayCanvas.ReleaseMouseCapture();

        if (_isDraggingSelection)
        {
            _isDraggingSelection = false;
            MagnifierCard.Visibility = Visibility.Collapsed;

            // Single-click without dragging -> snap to auto-detected hovered window!
            if (_selectionDip.Width < 8 || _selectionDip.Height < 8)
            {
                if (_hoveredWindow is not null && !_hoveredWindow.PhysicalBounds.IsEmpty)
                {
                    _selectionDip = PhysicalRegionToDipRect(_hoveredWindow.PhysicalBounds);
                    _hasSelection = _selectionDip.Width >= 8 && _selectionDip.Height >= 8;
                    _snappedWindow = _hoveredWindow;
                }
                else
                {
                    _hasSelection = false;
                    UpdateSelectionVisuals();
                    InstructionBanner.Visibility = Visibility.Visible;
                    PositionInstructionBanner(e.GetPosition(OverlayCanvas));
                    return;
                }
            }

            if (_hasSelection)
            {
                UpdateSelectionVisuals();

                if (_mode == CaptureOverlayMode.RecordingRegion)
                {
                    RecFollowWindowCheck.Visibility = _snappedWindow is not null ? Visibility.Visible : Visibility.Collapsed;
                    RecFollowWindowCheck.IsChecked = _snappedWindow is not null;
                }

                if (_mode == CaptureOverlayMode.ScreenshotRegion &&
                    _captureSettings.CapturePostAction != CapturePostAction.OpenEditor)
                {
                    CompleteWithOutcome(CaptureOverlayOutcome.AutoPostAction);
                    return;
                }

                if (_mode == CaptureOverlayMode.OcrRegion)
                {
                    CompleteWithOutcome(CaptureOverlayOutcome.Ocr);
                    return;
                }

                ShowActiveToolbarForSelection();
            }
            return;
        }

        if (_isMovingSelection || _isResizingSelection)
        {
            _isMovingSelection = false;
            _isResizingSelection = false;
            ShowActiveToolbarForSelection();
            RefreshBeautifulLivePreview();
            return;
        }

        if (_activeAnnotationHandle != AnnotationResizeHandle.None)
        {
            _activeAnnotationHandle = AnnotationResizeHandle.None;
            _document.CommitBatchEdit();
            RenderAnnotationsOverlay();
            RefreshBeautifulLivePreview();
            return;
        }

        if (_isDrawingAnnotation && _inProgressAnnotation is not null)
        {
            _isDrawingAnnotation = false;
            var ann = _inProgressAnnotation;
            _inProgressAnnotation = null;

            if (ann.Tool == AnnotationToolType.Callout)
            {
                // Ensure the callout box is offset slightly from tip if user just clicked
                if (Math.Abs(ann.EndX - ann.StartX) < 12 && Math.Abs(ann.EndY - ann.StartY) < 12)
                {
                    ann.EndX = ann.StartX + 36;
                    ann.EndY = Math.Max(8, ann.StartY - 52);
                }
                _pendingCalloutItem = ann;
                var boxDip = SelectionBufferToDipPoint(ann.EndX, ann.EndY);
                BeginInlineText(boxDip);
                return;
            }

            if (Math.Abs(ann.EndX - ann.StartX) >= 3 || Math.Abs(ann.EndY - ann.StartY) >= 3 || ann.Points.Count >= 2)
            {
                _document.Add(ann);
                _selectedAnnotationId = ann.Id;
            }
            RenderAnnotationsOverlay();
            RefreshBeautifulLivePreview();
            return;
        }

        if (_isMovingAnnotation)
        {
            _isMovingAnnotation = false;
            _document.CommitBatchEdit();
            RenderAnnotationsOverlay();
            RefreshBeautifulLivePreview();
            return;
        }

        if (_isDraggingCrop)
        {
            _isDraggingCrop = false;
            CropPreviewBorder.Visibility = Visibility.Collapsed;
            var cw = CropPreviewBorder.Width;
            var ch = CropPreviewBorder.Height;
            if (cw >= 12 && ch >= 12)
            {
                var cx = Canvas.GetLeft(CropPreviewBorder);
                var cy = Canvas.GetTop(CropPreviewBorder);
                var topLeftBuf = DipToSelectionBufferPoint(new Point(cx, cy));
                var botRightBuf = DipToSelectionBufferPoint(new Point(cx + cw, cy + ch));
                _document.SetCrop(new CaptureRegion(
                    (int)Math.Round(topLeftBuf.X),
                    (int)Math.Round(topLeftBuf.Y),
                    Math.Max(4, (int)Math.Round(botRightBuf.X - topLeftBuf.X)),
                    Math.Max(4, (int)Math.Round(botRightBuf.Y - topLeftBuf.Y))));
                RenderAnnotationsOverlay();
                RefreshBeautifulLivePreview();
            }
        }
    }

    private void OverlayCanvas_OnMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var origSource = e.OriginalSource as DependencyObject;
        if (IsSourceInsideFloatingToolbar(origSource) || IsDescendantOf(origSource, InlineTextBoxHost))
        {
            e.Handled = true;
            return;
        }

        if (_hasSelection && _mode != CaptureOverlayMode.EditExistingBuffer)
        {
            _hasSelection = false;
            _snappedWindow = null;
            _selectedAnnotationId = null;
            _document.ClearAnnotations();
            _document.ResetCrop();
            HideToolbars();
            BeautifulLivePreviewCard.Visibility = Visibility.Collapsed;
            UpdateSelectionVisuals();
            InstructionBanner.Visibility = Visibility.Visible;
            PositionInstructionBanner(e.GetPosition(OverlayCanvas));
            Cursor = Cursors.Cross;
        }
        else
        {
            CompleteWithOutcome(CaptureOverlayOutcome.Cancelled);
        }
    }

    private void Window_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (InlineTextBoxHost.Visibility == Visibility.Visible)
            return;

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        if (_mode == CaptureOverlayMode.EditExistingBuffer && ctrl)
        {
            _editZoom = Math.Clamp(_editZoom * (e.Delta > 0 ? 1.15 : 1.0 / 1.15), 0.15, 4.0);
            ApplyEditModeZoom(fitToWindow: false);
            e.Handled = true;
            return;
        }

        if (!_hasSelection || _mode is not (CaptureOverlayMode.ScreenshotRegion or CaptureOverlayMode.EditExistingBuffer))
            return;

        if (_mode == CaptureOverlayMode.EditExistingBuffer && !ctrl)
            return; // Let ScrollViewer scroll normally when Ctrl is not held

        if (_activeTool is AnnotationToolType.Blur or AnnotationToolType.Pixelate)
        {
            var delta = e.Delta > 0 ? 2 : -2;
            var next = Math.Clamp((int)RedactionStrengthSlider.Value + delta, 6, 40);
            RedactionStrengthSlider.Value = next;
            e.Handled = true;
            return;
        }

        // Cycle stroke thickness with wheel
        var thicknesses = new double[] { 2, 3, 5, 8, 12 };
        var idx = Array.FindIndex(thicknesses, t => Math.Abs(t - _activeThickness) < 0.5);
        if (idx < 0) idx = 1;
        idx = Math.Clamp(idx + (e.Delta > 0 ? 1 : -1), 0, thicknesses.Length - 1);
        ThicknessCombo.SelectedItem = thicknesses[idx];
        e.Handled = true;
    }

    // ==================== VISUAL UPDATES & COORDINATE MAPPING ====================

    private CaptureRegion DipSelectionToPhysicalRegion()
    {
        if (_mode == CaptureOverlayMode.EditExistingBuffer)
            return new CaptureRegion(0, 0, _desktopBuffer.Width, _desktopBuffer.Height);

        var scaleX = _desktopBuffer.Width / Math.Max(1.0, ActualWidth);
        var scaleY = _desktopBuffer.Height / Math.Max(1.0, ActualHeight);

        var x = _desktopBuffer.ScreenRegion.X + (int)Math.Round(_selectionDip.X * scaleX);
        var y = _desktopBuffer.ScreenRegion.Y + (int)Math.Round(_selectionDip.Y * scaleY);
        var w = Math.Max(1, (int)Math.Round(_selectionDip.Width * scaleX));
        var h = Math.Max(1, (int)Math.Round(_selectionDip.Height * scaleY));

        return new CaptureRegion(x, y, w, h).Intersect(_desktopBuffer.ScreenRegion);
    }

    private Rect PhysicalRegionToDipRect(CaptureRegion phys)
    {
        var scaleX = ActualWidth / Math.Max(1.0, _desktopBuffer.Width);
        var scaleY = ActualHeight / Math.Max(1.0, _desktopBuffer.Height);
        return new Rect(
            (phys.X - _desktopBuffer.ScreenRegion.X) * scaleX,
            (phys.Y - _desktopBuffer.ScreenRegion.Y) * scaleY,
            phys.Width * scaleX,
            phys.Height * scaleY);
    }

    private Point DipToSelectionBufferPoint(Point canvasDip)
    {
        var phys = DipSelectionToPhysicalRegion();
        var relX = (canvasDip.X - _selectionDip.X) / Math.Max(1.0, _selectionDip.Width) * phys.Width;
        var relY = (canvasDip.Y - _selectionDip.Y) / Math.Max(1.0, _selectionDip.Height) * phys.Height;
        return new Point(Math.Clamp(relX, 0, phys.Width), Math.Clamp(relY, 0, phys.Height));
    }

    private Point SelectionBufferToDipPoint(double bufX, double bufY)
    {
        var phys = DipSelectionToPhysicalRegion();
        var dipX = _selectionDip.X + (bufX / Math.Max(1.0, phys.Width) * _selectionDip.Width);
        var dipY = _selectionDip.Y + (bufY / Math.Max(1.0, phys.Height) * _selectionDip.Height);
        return new Point(dipX, dipY);
    }

    private void UpdateWindowHover(Point dipPos)
    {
        var scaleX = _desktopBuffer.Width / Math.Max(1.0, ActualWidth);
        var scaleY = _desktopBuffer.Height / Math.Max(1.0, ActualHeight);
        var physX = _desktopBuffer.ScreenRegion.X + (int)Math.Round(dipPos.X * scaleX);
        var physY = _desktopBuffer.ScreenRegion.Y + (int)Math.Round(dipPos.Y * scaleY);

        _hoveredWindow = CaptureCoordinateHelper.FindWindowAtPoint(_visibleWindows, physX, physY);
        if (_hoveredWindow is not null)
        {
            var r = PhysicalRegionToDipRect(_hoveredWindow.PhysicalBounds);
            HoverWindowRect.Visibility = Visibility.Visible;
            Canvas.SetLeft(HoverWindowRect, r.X);
            Canvas.SetTop(HoverWindowRect, r.Y);
            HoverWindowRect.Width = r.Width;
            HoverWindowRect.Height = r.Height;

            if (_isWindowPickMode)
            {
                HoverWindowRect.BorderBrush = new SolidColorBrush(Color.FromRgb(167, 204, 247));
                HoverWindowRect.BorderThickness = new Thickness(2.5);
                HoverWindowRect.Background = Brushes.Transparent;

                var title = _hoveredWindow.Title?.Trim() ?? string.Empty;
                if (title.Length > 42)
                    title = title[..41] + "…";
                var dim = $"{_hoveredWindow.PhysicalBounds.Width} × {_hoveredWindow.PhysicalBounds.Height} px";
                DimensionsText.Text = string.IsNullOrWhiteSpace(title) ? dim : $"{title} · {dim}";
                DimensionsBadge.Visibility = Visibility.Visible;
                DimensionsBadge.Measure(new Size(420, 48));
                var badgeW = DimensionsBadge.DesiredSize.Width > 0 ? DimensionsBadge.DesiredSize.Width : 160;
                var badgeH = DimensionsBadge.DesiredSize.Height > 0 ? DimensionsBadge.DesiredSize.Height : 26;
                var (monRect, _) = GetActiveMonitorDipBoundsForDipPoint(dipPos);
                var (badgeLeft, badgeTop) = CaptureCoordinateHelper.ComputeDimensionsBadgePlacement(
                    r.X,
                    r.Y,
                    badgeW,
                    badgeH,
                    monRect.Left,
                    monRect.Top,
                    monRect.Width,
                    monRect.Height);
                Canvas.SetLeft(DimensionsBadge, SnapDipToDevicePixelX(badgeLeft));
                Canvas.SetTop(DimensionsBadge, SnapDipToDevicePixelY(badgeTop));
                UpdateDimMask();
            }
            else
            {
                HoverWindowRect.BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0xA7, 0xCC, 0xF7));
                HoverWindowRect.BorderThickness = new Thickness(2);
                HoverWindowRect.Background = new SolidColorBrush(Color.FromArgb(0x1A, 0xA7, 0xCC, 0xF7));
            }
        }
        else
        {
            HoverWindowRect.Visibility = Visibility.Collapsed;
            if (_isWindowPickMode)
            {
                DimensionsBadge.Visibility = Visibility.Collapsed;
                UpdateDimMask();
            }
        }
    }

    private (Rect Bounds, double WorkAreaBottom) GetMonitorDipBounds(MonitorInfo? monitor)
    {
        var fullViewport = new Rect(0, 0, Math.Max(1.0, ActualWidth), Math.Max(1.0, ActualHeight));
        if (_mode == CaptureOverlayMode.EditExistingBuffer || monitor is null || ActualWidth <= 0 || ActualHeight <= 0)
            return (fullViewport, fullViewport.Bottom);

        var monRect = PhysicalRegionToDipRect(monitor.PhysicalBounds);
        monRect.Intersect(fullViewport);
        if (monRect.IsEmpty || monRect.Width < 1 || monRect.Height < 1)
            return (fullViewport, fullViewport.Bottom);

        var workBottom = monRect.Bottom;
        if (!monitor.WorkArea.IsEmpty)
        {
            var workRect = PhysicalRegionToDipRect(monitor.WorkArea);
            workBottom = Math.Clamp(workRect.Bottom, monRect.Top, monRect.Bottom);
        }

        return (monRect, workBottom);
    }

    private (Rect Bounds, double WorkAreaBottom) GetActiveMonitorDipBoundsForSelection()
    {
        if (_mode == CaptureOverlayMode.EditExistingBuffer || _monitors.Count == 0)
            return GetMonitorDipBounds(null);

        var selPhys = DipSelectionToPhysicalRegion();
        var mon = CaptureCoordinateHelper.FindPrimaryMonitorForRegion(_monitors, selPhys)
                  ?? _monitors.FirstOrDefault(m => m.IsPrimary)
                  ?? _monitors[0];
        return GetMonitorDipBounds(mon);
    }

    private (Rect Bounds, double WorkAreaBottom) GetActiveMonitorDipBoundsForDipPoint(Point dipPos)
    {
        if (_mode == CaptureOverlayMode.EditExistingBuffer || _monitors.Count == 0 || ActualWidth <= 0 || ActualHeight <= 0)
            return GetMonitorDipBounds(null);

        var scaleX = _desktopBuffer.Width / Math.Max(1.0, ActualWidth);
        var scaleY = _desktopBuffer.Height / Math.Max(1.0, ActualHeight);
        var physX = _desktopBuffer.ScreenRegion.X + (int)Math.Round(dipPos.X * scaleX);
        var physY = _desktopBuffer.ScreenRegion.Y + (int)Math.Round(dipPos.Y * scaleY);
        var mon = CaptureCoordinateHelper.FindMonitorAtPhysicalPoint(_monitors, physX, physY)
                  ?? _monitors.FirstOrDefault(m => m.IsPrimary)
                  ?? _monitors[0];
        return GetMonitorDipBounds(mon);
    }

    private void EditModeTopBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject src && IsDescendantOf(src, EditCloseBtn))
            return;

        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
            e.Handled = true;
        }
    }

    private double SnapDipToDevicePixelX(double dip)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var scale = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        return Math.Round(dip * scale) / scale;
    }

    private double SnapDipToDevicePixelY(double dip)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var scale = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        return Math.Round(dip * scale) / scale;
    }

    private void PositionInstructionBanner(Point? dipPos = null)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
            return;

        Rect monRect;
        if (_mode == CaptureOverlayMode.EditExistingBuffer || _monitors.Count == 0)
        {
            monRect = new Rect(0, 0, ActualWidth, ActualHeight);
        }
        else if (dipPos is { } pt)
        {
            monRect = GetActiveMonitorDipBoundsForDipPoint(pt).Bounds;
        }
        else if (NativeCaptureInterop.GetCursorPos(out var cur))
        {
            var mon = CaptureCoordinateHelper.FindMonitorAtPhysicalPoint(_monitors, cur.X, cur.Y)
                      ?? _monitors.FirstOrDefault(m => m.IsPrimary)
                      ?? _monitors[0];
            monRect = GetMonitorDipBounds(mon).Bounds;
        }
        else
        {
            var mon = _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors[0];
            monRect = GetMonitorDipBounds(mon).Bounds;
        }

        InstructionBanner.MaxWidth = Math.Max(260, monRect.Width - 32);
        InstructionBanner.Measure(new Size(InstructionBanner.MaxWidth, 120));
        var bw = InstructionBanner.DesiredSize.Width > 0 ? InstructionBanner.DesiredSize.Width : 380;
        var left = monRect.Left + (monRect.Width - bw) / 2.0;
        var minLeft = monRect.Left + 12;
        var maxLeft = Math.Max(minLeft, monRect.Right - bw - 12);

        Canvas.SetLeft(InstructionBanner, SnapDipToDevicePixelX(Math.Clamp(left, minLeft, maxLeft)));
        Canvas.SetTop(InstructionBanner, SnapDipToDevicePixelY(monRect.Top + 24));
    }

    private void UpdateMagnifier(Point dipPos)
    {
        var bufX = (int)Math.Clamp(Math.Round(dipPos.X / Math.Max(1.0, ActualWidth) * _desktopBuffer.Width), 0, _desktopBuffer.Width - 1);
        var bufY = (int)Math.Clamp(Math.Round(dipPos.Y / Math.Max(1.0, ActualHeight) * _desktopBuffer.Height), 0, _desktopBuffer.Height - 1);

        var cw = Math.Min(15, _desktopBuffer.Width);
        var ch = Math.Min(11, _desktopBuffer.Height);
        var cx = Math.Clamp(bufX - cw / 2, 0, Math.Max(0, _desktopBuffer.Width - cw));
        var cy = Math.Clamp(bufY - ch / 2, 0, Math.Max(0, _desktopBuffer.Height - ch));

        try
        {
            var crop = new CroppedBitmap(_desktopBitmap, new Int32Rect(cx, cy, cw, ch));
            crop.Freeze();
            MagnifierImage.Source = crop;
        }
        catch { }

        var col = CaptureBitmapHelper.SampleBufferPixel(_desktopBuffer, bufX, bufY);
        var hex = ColorConverterHelper.ToHex(col.R, col.G, col.B);
        MagnifierInfoText.Text = $"{_desktopBuffer.ScreenRegion.X + bufX}, {_desktopBuffer.ScreenRegion.Y + bufY} · {hex}";

        MagnifierCard.Visibility = Visibility.Visible;
        var (monRect, _) = GetActiveMonitorDipBoundsForDipPoint(dipPos);
        var left = dipPos.X + 20;
        var top = dipPos.Y + 20;
        if (left + 168 > monRect.Right - 8) left = dipPos.X - 176;
        if (top + 135 > monRect.Bottom - 8) top = dipPos.Y - 142;
        var minLeft = monRect.Left + 8;
        var maxLeft = Math.Max(minLeft, monRect.Right - 164);
        var minTop = monRect.Top + 8;
        var maxTop = Math.Max(minTop, monRect.Bottom - 135);
        Canvas.SetLeft(MagnifierCard, SnapDipToDevicePixelX(Math.Clamp(left, minLeft, maxLeft)));
        Canvas.SetTop(MagnifierCard, SnapDipToDevicePixelY(Math.Clamp(top, minTop, maxTop)));
    }

    private void UpdateSelectionVisuals()
    {
        UpdateDimMask();

        if (!_hasSelection)
        {
            SelectionBorder.Visibility = Visibility.Collapsed;
            DimensionsBadge.Visibility = Visibility.Collapsed;
            AnnotationCanvas.Children.Clear();
            SelectionHandlesCanvas.Children.Clear();
            return;
        }

        SelectionBorder.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionBorder, _selectionDip.X);
        Canvas.SetTop(SelectionBorder, _selectionDip.Y);
        SelectionBorder.Width = Math.Max(1, _selectionDip.Width);
        SelectionBorder.Height = Math.Max(1, _selectionDip.Height);

        var phys = DipSelectionToPhysicalRegion();
        var dimLabel = $"{phys.Width} × {phys.Height} px";
        if (_mode == CaptureOverlayMode.EditExistingBuffer)
        {
            EditHeaderDimensionsText.Text = dimLabel;
            DimensionsBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            DimensionsText.Text = dimLabel;
            DimensionsBadge.Visibility = Visibility.Visible;
            DimensionsBadge.Measure(new Size(260, 48));
            var badgeW = DimensionsBadge.DesiredSize.Width > 0 ? DimensionsBadge.DesiredSize.Width : 120;
            var badgeH = DimensionsBadge.DesiredSize.Height > 0 ? DimensionsBadge.DesiredSize.Height : 26;
            var (monRect, _) = GetActiveMonitorDipBoundsForSelection();
            var (badgeLeft, badgeTop) = CaptureCoordinateHelper.ComputeDimensionsBadgePlacement(
                _selectionDip.X,
                _selectionDip.Y,
                badgeW,
                badgeH,
                monRect.Left,
                monRect.Top,
                monRect.Width,
                monRect.Height);
            Canvas.SetLeft(DimensionsBadge, SnapDipToDevicePixelX(badgeLeft));
            Canvas.SetTop(DimensionsBadge, SnapDipToDevicePixelY(badgeTop));
        }

        RenderAnnotationsOverlay();
    }

    private void UpdateDimMask()
    {
        if (_mode == CaptureOverlayMode.EditExistingBuffer)
        {
            DimMaskPath.Data = null;
            return;
        }

        var full = new RectangleGeometry(new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight)));
        if (!_hasSelection || _selectionDip.Width < 2 || _selectionDip.Height < 2)
        {
            if (_isWindowPickMode && _hoveredWindow is not null && !_hoveredWindow.PhysicalBounds.IsEmpty)
            {
                var hoverRect = PhysicalRegionToDipRect(_hoveredWindow.PhysicalBounds);
                if (hoverRect.Width >= 2 && hoverRect.Height >= 2)
                {
                    DimMaskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(hoverRect));
                    return;
                }
            }

            DimMaskPath.Data = full;
            return;
        }

        var cutout = new RectangleGeometry(_selectionDip);
        DimMaskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, cutout);
    }

    private void HideToolbars()
    {
        EditorToolbar.Visibility = Visibility.Collapsed;
        RecordingSetupBar.Visibility = Visibility.Collapsed;
        RegionConfirmBar.Visibility = Visibility.Collapsed;
    }

    private void ShowActiveToolbarForSelection()
    {
        HideToolbars();
        FrameworkElement bar = _mode switch
        {
            CaptureOverlayMode.RecordingRegion => RecordingSetupBar,
            CaptureOverlayMode.OcrRegion or CaptureOverlayMode.ScrollingRegion => RegionConfirmBar,
            _ => EditorToolbar
        };

        bar.Visibility = Visibility.Visible;
        PositionToolbar(bar, useActualSize: false);
    }

    private void FloatingToolbar_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_hasSelection && sender is FrameworkElement bar && bar.Visibility == Visibility.Visible)
        {
            PositionToolbar(bar, useActualSize: true);
        }
    }

    private void PositionToolbar(FrameworkElement bar, bool useActualSize)
    {
        var (monRect, workAreaBottom) = GetActiveMonitorDipBoundsForSelection();
        var maxAllowedW = Math.Max(280.0, monRect.Width - 24.0);
        var maxAllowedH = Math.Max(140.0, monRect.Height - 24.0);
        bar.MaxWidth = maxAllowedW;

        double barW;
        double barH;
        if (useActualSize && bar.ActualWidth > 0 && bar.ActualHeight > 0)
        {
            barW = Math.Min(bar.ActualWidth, maxAllowedW);
            barH = Math.Min(bar.ActualHeight, maxAllowedH);
        }
        else
        {
            bar.Measure(new Size(maxAllowedW, maxAllowedH));
            barW = bar.DesiredSize.Width > 0 ? Math.Min(bar.DesiredSize.Width, maxAllowedW) : Math.Min(680.0, maxAllowedW);
            barH = bar.DesiredSize.Height > 0 ? Math.Min(bar.DesiredSize.Height, maxAllowedH) : 120.0;
        }

        if (_mode == CaptureOverlayMode.EditExistingBuffer)
        {
            // Pin comfortably to bottom center of edit window snapped to physical device pixels
            Canvas.SetLeft(bar, SnapDipToDevicePixelX(Math.Max(12, (ActualWidth - barW) / 2.0)));
            Canvas.SetTop(bar, SnapDipToDevicePixelY(Math.Max(52, ActualHeight - barH - 14)));
            return;
        }

        var (left, top) = CaptureCoordinateHelper.ComputeFloatingToolbarPlacement(
            _selectionDip.X,
            _selectionDip.Y,
            _selectionDip.Width,
            _selectionDip.Height,
            barW,
            barH,
            monRect.Left,
            monRect.Top,
            monRect.Width,
            monRect.Height,
            workAreaBottom);

        Canvas.SetLeft(bar, SnapDipToDevicePixelX(left));
        Canvas.SetTop(bar, SnapDipToDevicePixelY(top));
    }

    private int HitTestSelectionEdges(Point pt)
    {
        if (!_hasSelection)
            return 0;

        const double tol = 8;
        if (pt.X < _selectionDip.Left - tol || pt.X > _selectionDip.Right + tol ||
            pt.Y < _selectionDip.Top - tol || pt.Y > _selectionDip.Bottom + tol)
        {
            return 0;
        }

        var mask = 0;
        if (Math.Abs(pt.X - _selectionDip.Left) <= tol) mask |= 1;
        if (Math.Abs(pt.Y - _selectionDip.Top) <= tol) mask |= 2;
        if (Math.Abs(pt.X - _selectionDip.Right) <= tol) mask |= 4;
        if (Math.Abs(pt.Y - _selectionDip.Bottom) <= tol) mask |= 8;
        return mask;
    }

    // ==================== LIVE WYSIWYG VECTOR, SPOTLIGHT, BLUR & PIXELATE RENDERING ====================

    private void RenderAnnotationsOverlay()
    {
        AnnotationCanvas.Children.Clear();
        SelectionHandlesCanvas.Children.Clear();
        if (!_hasSelection)
            return;

        if (_document.CropRegion is { IsEmpty: false } crop)
        {
            var tl = SelectionBufferToDipPoint(crop.X, crop.Y);
            var br = SelectionBufferToDipPoint(crop.Right, crop.Bottom);
            var cropRect = new Rectangle
            {
                Width = Math.Max(2, br.X - tl.X),
                Height = Math.Max(2, br.Y - tl.Y),
                Stroke = new SolidColorBrush(Color.FromRgb(252, 211, 77)),
                StrokeThickness = 2,
                StrokeDashArray = [5, 3],
                Fill = Brushes.Transparent
            };
            Canvas.SetLeft(cropRect, tl.X);
            Canvas.SetTop(cropRect, tl.Y);
            AnnotationCanvas.Children.Add(cropRect);
        }

        var all = _document.Items.ToList();
        if (_inProgressAnnotation is not null)
            all.Add(_inProgressAnnotation);

        // Render combined live Spotlight mask first
        var spotlights = all.Where(a => a.Tool == AnnotationToolType.Spotlight).ToList();
        if (spotlights.Count > 0)
        {
            RenderLiveSpotlights(spotlights);
        }

        foreach (var item in all)
        {
            if (item.Tool == AnnotationToolType.Spotlight)
                continue;
            RenderAnnotationVisual(item);
        }

        // Render crisp selection outline & draggable handles on selected annotation
        if (!string.IsNullOrEmpty(_selectedAnnotationId))
        {
            var selected = _document.FindById(_selectedAnnotationId);
            if (selected is not null)
                RenderSelectionHandles(selected);
        }
    }

    private void RenderLiveSpotlights(IReadOnlyList<AnnotationItem> spotlights)
    {
        Geometry combined = new RectangleGeometry(_selectionDip);
        foreach (var item in spotlights)
        {
            var p1 = SelectionBufferToDipPoint(item.StartX, item.StartY);
            var p2 = SelectionBufferToDipPoint(item.EndX, item.EndY);
            var rect = new Rect(
                Math.Min(p1.X, p2.X),
                Math.Min(p1.Y, p2.Y),
                Math.Max(2, Math.Abs(p2.X - p1.X)),
                Math.Max(2, Math.Abs(p2.Y - p1.Y)));
            combined = new CombinedGeometry(GeometryCombineMode.Exclude, combined, new RectangleGeometry(rect, 6, 6));
        }

        var dimOpacity = spotlights.Max(s => s.SpotlightDimOpacity > 0 ? s.SpotlightDimOpacity : 0.62);
        AnnotationCanvas.Children.Add(new Path
        {
            Data = combined,
            Fill = new SolidColorBrush(Color.FromArgb((byte)Math.Round(dimOpacity * 255), 9, 11, 16))
        });

        foreach (var item in spotlights)
        {
            var p1 = SelectionBufferToDipPoint(item.StartX, item.StartY);
            var p2 = SelectionBufferToDipPoint(item.EndX, item.EndY);
            var rim = new Rectangle
            {
                Width = Math.Max(2, Math.Abs(p2.X - p1.X)),
                Height = Math.Max(2, Math.Abs(p2.Y - p1.Y)),
                Stroke = CreateBrush(item.ColorHex, Math.Clamp(item.Opacity, 0.35, 1.0)),
                StrokeThickness = Math.Clamp(item.StrokeThickness, 1.5, 8),
                RadiusX = 6,
                RadiusY = 6,
                Fill = Brushes.Transparent
            };
            Canvas.SetLeft(rim, Math.Min(p1.X, p2.X));
            Canvas.SetTop(rim, Math.Min(p1.Y, p2.Y));
            AnnotationCanvas.Children.Add(rim);
        }
    }

    private void RenderAnnotationVisual(AnnotationItem item)
    {
        var p1 = SelectionBufferToDipPoint(item.StartX, item.StartY);
        var p2 = SelectionBufferToDipPoint(item.EndX, item.EndY);
        var brush = CreateBrush(item.ColorHex, item.Opacity);

        switch (item.Tool)
        {
            case AnnotationToolType.Rectangle:
            {
                var r = new Rectangle
                {
                    Width = Math.Max(1, Math.Abs(p2.X - p1.X)),
                    Height = Math.Max(1, Math.Abs(p2.Y - p1.Y)),
                    Stroke = brush,
                    StrokeThickness = item.StrokeThickness,
                    Fill = item.FillShape ? CreateBrush(item.ColorHex, item.Opacity * item.FillOpacity) : Brushes.Transparent,
                    RadiusX = 3,
                    RadiusY = 3
                };
                Canvas.SetLeft(r, Math.Min(p1.X, p2.X));
                Canvas.SetTop(r, Math.Min(p1.Y, p2.Y));
                AnnotationCanvas.Children.Add(r);
                break;
            }
            case AnnotationToolType.Ellipse:
            {
                var el = new Ellipse
                {
                    Width = Math.Max(1, Math.Abs(p2.X - p1.X)),
                    Height = Math.Max(1, Math.Abs(p2.Y - p1.Y)),
                    Stroke = brush,
                    StrokeThickness = item.StrokeThickness,
                    Fill = item.FillShape ? CreateBrush(item.ColorHex, item.Opacity * item.FillOpacity) : Brushes.Transparent
                };
                Canvas.SetLeft(el, Math.Min(p1.X, p2.X));
                Canvas.SetTop(el, Math.Min(p1.Y, p2.Y));
                AnnotationCanvas.Children.Add(el);
                break;
            }
            case AnnotationToolType.Line:
            {
                AnnotationCanvas.Children.Add(new Line
                {
                    X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                    Stroke = brush,
                    StrokeThickness = item.StrokeThickness,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                });
                break;
            }
            case AnnotationToolType.Arrow:
            {
                AnnotationCanvas.Children.Add(new Line
                {
                    X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                    Stroke = brush,
                    StrokeThickness = item.StrokeThickness,
                    StrokeStartLineCap = PenLineCap.Round
                });
                var angle = Math.Atan2(p2.Y - p1.Y, p2.X - p1.X);
                var headLen = Math.Max(12.0, item.StrokeThickness * 4.0);
                AnnotationCanvas.Children.Add(new Polygon
                {
                    Fill = brush,
                    Points =
                    [
                        p2,
                        new Point(p2.X - Math.Cos(angle - 0.45) * headLen, p2.Y - Math.Sin(angle - 0.45) * headLen),
                        new Point(p2.X - Math.Cos(angle + 0.45) * headLen, p2.Y - Math.Sin(angle + 0.45) * headLen)
                    ]
                });
                break;
            }
            case AnnotationToolType.Freehand or AnnotationToolType.Highlighter:
            {
                var pts = new PointCollection();
                foreach (var pt in item.Points)
                    pts.Add(SelectionBufferToDipPoint(pt.X, pt.Y));
                if (pts.Count >= 2)
                {
                    AnnotationCanvas.Children.Add(new Polyline
                    {
                        Points = pts,
                        Stroke = item.Tool == AnnotationToolType.Highlighter
                            ? CreateBrush(item.ColorHex, Math.Min(item.Opacity, 0.42))
                            : brush,
                        StrokeThickness = item.Tool == AnnotationToolType.Highlighter
                            ? Math.Max(12, item.StrokeThickness * 3.5)
                            : item.StrokeThickness,
                        StrokeLineJoin = PenLineJoin.Round,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round
                    });
                }
                break;
            }
            case AnnotationToolType.StepNumber:
            {
                var size = Math.Max(26, item.FontSize * 1.55);
                ColorConverterHelper.TryParseHex(item.ColorHex, out var sr, out var sg, out var sb, out _);
                var fg = ColorConverterHelper.IsLightColor(sr, sg, sb)
                    ? new SolidColorBrush(Color.FromRgb(17, 18, 24))
                    : Brushes.White;
                var badge = new Border
                {
                    Width = size,
                    Height = size,
                    CornerRadius = new CornerRadius(size / 2),
                    Background = brush,
                    BorderBrush = Brushes.White,
                    BorderThickness = new Thickness(2),
                    Child = new TextBlock
                    {
                        Text = item.StepNumber.ToString(),
                        FontSize = Math.Max(12, item.FontSize * 0.8),
                        FontWeight = FontWeights.Bold,
                        Foreground = fg,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                Canvas.SetLeft(badge, p1.X - size / 2);
                Canvas.SetTop(badge, p1.Y - size / 2);
                AnnotationCanvas.Children.Add(badge);
                break;
            }
            case AnnotationToolType.Text:
            {
                if (item.TextBackgroundPill)
                {
                    ColorConverterHelper.TryParseHex(item.ColorHex, out var tr, out var tg, out var tb, out _);
                    var fg = ColorConverterHelper.IsLightColor(tr, tg, tb)
                        ? new SolidColorBrush(Color.FromRgb(17, 18, 24))
                        : Brushes.White;
                    var pill = new Border
                    {
                        Background = CreateBrush(item.ColorHex, Math.Clamp(item.Opacity * 0.92, 0.25, 0.96)),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(7),
                        Padding = new Thickness(Math.Max(9, item.FontSize * 0.5), Math.Max(5, item.FontSize * 0.3), Math.Max(9, item.FontSize * 0.5), Math.Max(5, item.FontSize * 0.3)),
                        Child = new TextBlock
                        {
                            Text = item.Text,
                            FontSize = item.FontSize,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = fg
                        }
                    };
                    Canvas.SetLeft(pill, p1.X);
                    Canvas.SetTop(pill, p1.Y);
                    AnnotationCanvas.Children.Add(pill);
                }
                else
                {
                    var tb = new TextBlock
                    {
                        Text = item.Text,
                        FontSize = item.FontSize,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = brush
                    };
                    Canvas.SetLeft(tb, p1.X);
                    Canvas.SetTop(tb, p1.Y);
                    AnnotationCanvas.Children.Add(tb);
                }
                break;
            }
            case AnnotationToolType.Callout:
            {
                ColorConverterHelper.TryParseHex(item.ColorHex, out var cr, out var cg, out var cb, out _);
                var fg = ColorConverterHelper.IsLightColor(cr, cg, cb)
                    ? new SolidColorBrush(Color.FromRgb(17, 18, 24))
                    : Brushes.White;
                var bubbleBrush = CreateBrush(item.ColorHex, Math.Clamp(item.Opacity * 0.94, 0.3, 0.98));

                var bubble = new Border
                {
                    Background = bubbleBrush,
                    BorderBrush = new SolidColorBrush(Color.FromArgb(115, 255, 255, 255)),
                    BorderThickness = new Thickness(1.4),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(11, 6, 11, 6),
                    Child = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(item.Text) ? "..." : item.Text,
                        FontSize = item.FontSize,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = fg
                    }
                };
                bubble.Measure(new Size(420, 200));
                var bw = Math.Max(68, bubble.DesiredSize.Width);
                var bh = Math.Max(30, bubble.DesiredSize.Height);
                var cx = p2.X + bw / 2.0;
                var cy = p2.Y + bh / 2.0;
                var dx = p1.X - cx;
                var dy = p1.Y - cy;
                var len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 12)
                {
                    var nx = -dy / len;
                    var ny = dx / len;
                    var baseHalfW = Math.Min(10.0, Math.Min(bw, bh) * 0.25);
                    AnnotationCanvas.Children.Add(new Polygon
                    {
                        Fill = bubbleBrush,
                        Points =
                        [
                            p1,
                            new Point(cx + nx * baseHalfW, cy + ny * baseHalfW),
                            new Point(cx - nx * baseHalfW, cy - ny * baseHalfW)
                        ]
                    });
                }

                Canvas.SetLeft(bubble, p2.X);
                Canvas.SetTop(bubble, p2.Y);
                AnnotationCanvas.Children.Add(bubble);
                break;
            }
            case AnnotationToolType.Blur or AnnotationToolType.Pixelate or AnnotationToolType.Redact:
            {
                var w = Math.Max(4, Math.Abs(p2.X - p1.X));
                var h = Math.Max(4, Math.Abs(p2.Y - p1.Y));
                var left = Math.Min(p1.X, p2.X);
                var top = Math.Min(p1.Y, p2.Y);

                if (item.Tool == AnnotationToolType.Redact)
                {
                    var solid = new Rectangle
                    {
                        Width = w,
                        Height = h,
                        Fill = CreateBrush(item.ColorHex, 1.0)
                    };
                    Canvas.SetLeft(solid, left);
                    Canvas.SetTop(solid, top);
                    AnnotationCanvas.Children.Add(solid);
                }
                else
                {
                    // TRUE REAL-TIME WYSIWYG BLUR & PIXELATE PREVIEW!
                    var previewBmp = CreateLivePrivacyPatchBitmap(item);
                    if (previewBmp is not null)
                    {
                        var img = new Image
                        {
                            Source = previewBmp,
                            Width = w,
                            Height = h,
                            Stretch = Stretch.Fill
                        };
                        RenderOptions.SetBitmapScalingMode(img, item.Tool == AnnotationToolType.Pixelate
                            ? BitmapScalingMode.NearestNeighbor
                            : BitmapScalingMode.Linear);
                        Canvas.SetLeft(img, left);
                        Canvas.SetTop(img, top);
                        AnnotationCanvas.Children.Add(img);
                    }

                    // Crisp subtle outline so user sees boundaries while editing
                    var outline = new Rectangle
                    {
                        Width = w,
                        Height = h,
                        Stroke = new SolidColorBrush(Color.FromArgb(140, 215, 200, 249)),
                        StrokeThickness = 1,
                        StrokeDashArray = [4, 3],
                        Fill = Brushes.Transparent
                    };
                    Canvas.SetLeft(outline, left);
                    Canvas.SetTop(outline, top);
                    AnnotationCanvas.Children.Add(outline);
                }
                break;
            }
        }
    }

    private BitmapSource? CreateLivePrivacyPatchBitmap(AnnotationItem item)
    {
        try
        {
            var selPhys = DipSelectionToPhysicalRegion();
            var relOffset = CaptureCoordinateHelper.ToBufferRelativeRegion(selPhys, _desktopBuffer.ScreenRegion);

            var left = (int)Math.Floor(Math.Min(item.StartX, item.EndX)) + relOffset.X;
            var top = (int)Math.Floor(Math.Min(item.StartY, item.EndY)) + relOffset.Y;
            var right = (int)Math.Ceiling(Math.Max(item.StartX, item.EndX)) + relOffset.X;
            var bottom = (int)Math.Ceiling(Math.Max(item.StartY, item.EndY)) + relOffset.Y;

            var bounds = new CaptureRegion(0, 0, _desktopBuffer.Width, _desktopBuffer.Height);
            var box = new CaptureRegion(left, top, right - left, bottom - top).Intersect(bounds);
            if (box.Width < 2 || box.Height < 2)
                return null;

            var block = item.Tool == AnnotationToolType.Pixelate
                ? Math.Clamp(item.PixelBlockSize, 4, 64)
                : Math.Clamp(Math.Max(6, item.BlurRadius / 2), 4, 32);

            // Downsample into a coarse block grid in microseconds!
            var gridW = Math.Max(1, (int)Math.Ceiling(box.Width / (double)block));
            var gridH = Math.Max(1, (int)Math.Ceiling(box.Height / (double)block));
            var gridStride = gridW * 4;
            var gridBytes = new byte[gridStride * gridH];

            for (var gy = 0; gy < gridH; gy++)
            {
                var y0 = box.Y + gy * block;
                var y1 = Math.Min(box.Bottom, y0 + block);
                for (var gx = 0; gx < gridW; gx++)
                {
                    var x0 = box.X + gx * block;
                    var x1 = Math.Min(box.Right, x0 + block);
                    long sb = 0, sg = 0, sr = 0, cnt = 0;
                    var yStep = Math.Max(1, (y1 - y0) / 4);
                    var xStep = Math.Max(1, (x1 - x0) / 4);

                    for (var y = y0; y < y1; y += yStep)
                    {
                        var rowOff = y * _desktopBuffer.Stride;
                        for (var x = x0; x < x1; x += xStep)
                        {
                            var off = rowOff + x * 4;
                            sb += _desktopBuffer.BgraPixels[off];
                            sg += _desktopBuffer.BgraPixels[off + 1];
                            sr += _desktopBuffer.BgraPixels[off + 2];
                            cnt++;
                        }
                    }

                    if (cnt == 0) continue;
                    var dstOff = gy * gridStride + gx * 4;
                    gridBytes[dstOff] = (byte)(sb / cnt);
                    gridBytes[dstOff + 1] = (byte)(sg / cnt);
                    gridBytes[dstOff + 2] = (byte)(sr / cnt);
                    gridBytes[dstOff + 3] = 255;
                }
            }

            // Extra 3x3 box-blur pass on the coarse grid for realistic soft Blur look
            if (item.Tool == AnnotationToolType.Blur && gridW > 2 && gridH > 2)
            {
                var smoothed = new byte[gridBytes.Length];
                for (var y = 0; y < gridH; y++)
                {
                    for (var x = 0; x < gridW; x++)
                    {
                        long sb = 0, sg = 0, sr = 0, cnt = 0;
                        for (var dy = -1; dy <= 1; dy++)
                        {
                            var ny = Math.Clamp(y + dy, 0, gridH - 1);
                            for (var dx = -1; dx <= 1; dx++)
                            {
                                var nx = Math.Clamp(x + dx, 0, gridW - 1);
                                var o = ny * gridStride + nx * 4;
                                sb += gridBytes[o];
                                sg += gridBytes[o + 1];
                                sr += gridBytes[o + 2];
                                cnt++;
                            }
                        }
                        var dst = y * gridStride + x * 4;
                        smoothed[dst] = (byte)(sb / cnt);
                        smoothed[dst + 1] = (byte)(sg / cnt);
                        smoothed[dst + 2] = (byte)(sr / cnt);
                        smoothed[dst + 3] = 255;
                    }
                }
                gridBytes = smoothed;
            }

            var bmp = BitmapSource.Create(gridW, gridH, 96, 96, PixelFormats.Bgra32, null, gridBytes, gridStride);
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    // ==================== SELECTION BOUNDING BOX & RESIZE HANDLES ====================

    private void RenderSelectionHandles(AnnotationItem item)
    {
        var accent = new SolidColorBrush(Color.FromRgb(167, 204, 247));

        if (item.Tool is AnnotationToolType.Line or AnnotationToolType.Arrow or AnnotationToolType.Callout)
        {
            var p1 = SelectionBufferToDipPoint(item.StartX, item.StartY);
            var p2 = SelectionBufferToDipPoint(item.EndX, item.EndY);
            AddHandleDot(p1, accent);
            AddHandleDot(p2, accent);
            return;
        }

        var (bl, bt, br, bb) = AnnotationDocument.GetBounds(item);
        var tl = SelectionBufferToDipPoint(bl, bt);
        var rb = SelectionBufferToDipPoint(br, bb);
        var rect = new Rectangle
        {
            Width = Math.Max(4, rb.X - tl.X + 8),
            Height = Math.Max(4, rb.Y - tl.Y + 8),
            Stroke = accent,
            StrokeThickness = 1.3,
            StrokeDashArray = [4, 3],
            Fill = Brushes.Transparent
        };
        Canvas.SetLeft(rect, tl.X - 4);
        Canvas.SetTop(rect, tl.Y - 4);
        SelectionHandlesCanvas.Children.Add(rect);

        if (item.Tool is AnnotationToolType.Rectangle or AnnotationToolType.Ellipse
            or AnnotationToolType.Blur or AnnotationToolType.Pixelate or AnnotationToolType.Redact
            or AnnotationToolType.Spotlight)
        {
            var p1 = SelectionBufferToDipPoint(item.StartX, item.StartY);
            var p2 = SelectionBufferToDipPoint(item.EndX, item.EndY);
            AddHandleDot(p1, accent);
            AddHandleDot(new Point(p2.X, p1.Y), accent);
            AddHandleDot(new Point(p1.X, p2.Y), accent);
            AddHandleDot(p2, accent);
        }
    }

    private void AddHandleDot(Point center, Brush stroke)
    {
        var dot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = Brushes.White,
            Stroke = stroke,
            StrokeThickness = 2
        };
        Canvas.SetLeft(dot, center.X - 5);
        Canvas.SetTop(dot, center.Y - 5);
        SelectionHandlesCanvas.Children.Add(dot);
    }

    private AnnotationResizeHandle HitTestSelectedAnnotationHandles(Point dipPos)
    {
        var item = _document.FindById(_selectedAnnotationId);
        if (item is null)
            return AnnotationResizeHandle.None;

        const double r = 9.0;
        static bool Near(Point a, Point b, double tol) =>
            Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol;

        var p1 = SelectionBufferToDipPoint(item.StartX, item.StartY);
        var p2 = SelectionBufferToDipPoint(item.EndX, item.EndY);

        if (item.Tool is AnnotationToolType.Line or AnnotationToolType.Arrow or AnnotationToolType.Callout)
        {
            if (Near(dipPos, p1, r)) return AnnotationResizeHandle.StartPoint;
            if (Near(dipPos, p2, r)) return AnnotationResizeHandle.EndPoint;
            return AnnotationResizeHandle.None;
        }

        if (item.Tool is AnnotationToolType.Rectangle or AnnotationToolType.Ellipse
            or AnnotationToolType.Blur or AnnotationToolType.Pixelate or AnnotationToolType.Redact
            or AnnotationToolType.Spotlight)
        {
            if (Near(dipPos, p1, r)) return AnnotationResizeHandle.TopLeft;
            if (Near(dipPos, new Point(p2.X, p1.Y), r)) return AnnotationResizeHandle.TopRight;
            if (Near(dipPos, new Point(p1.X, p2.Y), r)) return AnnotationResizeHandle.BottomLeft;
            if (Near(dipPos, p2, r)) return AnnotationResizeHandle.BottomRight;
        }

        return AnnotationResizeHandle.None;
    }

    // ==================== LIVE BEAUTIFUL SCREENSHOT PREVIEW IN OVERLAY ====================

    private void BeautifulPresetCombo_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingControls)
            return;
        RefreshBeautifulLivePreview();
    }

    private void RefreshBeautifulLivePreview()
    {
        if (_beautifulService is null || !_hasSelection ||
            BeautifulPresetCombo.SelectedItem is not BeautifulPresetOption opt ||
            string.IsNullOrEmpty(opt.Id))
        {
            BeautifulLivePreviewCard.Visibility = Visibility.Collapsed;
            return;
        }

        var preset = _beautifulPresets.FirstOrDefault(p => p.Id.Equals(opt.Id, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            BeautifulLivePreviewCard.Visibility = Visibility.Collapsed;
            return;
        }

        _beautifulPreviewCts?.Cancel();
        _beautifulPreviewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _beautifulPreviewCts = cts;
        var token = cts.Token;

        var phys = DipSelectionToPhysicalRegion();
        var rel = CaptureCoordinateHelper.ToBufferRelativeRegion(phys, _desktopBuffer.ScreenRegion);

        _ = Task.Run(() =>
        {
            try
            {
                if (token.IsCancellationRequested) return;
                var cropped = WindowsGraphicsCaptureService.CropBuffer(_desktopBuffer, rel, phys);
                if (cropped is null || token.IsCancellationRequested) return;

                var framed = _beautifulService.ApplyPreset(cropped, preset);
                if (token.IsCancellationRequested) return;

                var bmp = CaptureBitmapHelper.ToFrozenBitmapSource(framed);
                Dispatcher.BeginInvoke(() =>
                {
                    if (token.IsCancellationRequested || !IsLoaded) return;
                    BeautifulPreviewLabel.Text = $"✨ {preset.Name} ({framed.Width} × {framed.Height})";
                    BeautifulLivePreviewImage.Source = bmp;
                    BeautifulLivePreviewCard.Visibility = Visibility.Visible;
                    var (monRect, _) = GetActiveMonitorDipBoundsForSelection();
                    var previewTop = _mode == CaptureOverlayMode.EditExistingBuffer ? monRect.Top + 56 : monRect.Top + 16;
                    Canvas.SetLeft(BeautifulLivePreviewCard, SnapDipToDevicePixelX(Math.Max(monRect.Left + 16, monRect.Right - 392)));
                    Canvas.SetTop(BeautifulLivePreviewCard, SnapDipToDevicePixelY(previewTop));
                });
            }
            catch { }
        }, token);
    }

    private static SolidColorBrush CreateBrush(string hex, double opacity)
    {
        if (!ColorConverterHelper.TryParseHex(hex, out var r, out var g, out var b, out var a))
        {
            r = 255; g = 77; b = 79; a = 255;
        }
        var alpha = (byte)Math.Clamp((int)Math.Round(a * Math.Clamp(opacity, 0.05, 1.0)), 0, 255);
        return new SolidColorBrush(Color.FromArgb(alpha, r, g, b));
    }

    // ==================== INLINE TEXT / CALLOUT TOOL ====================

    private void BeginInlineText(Point dipPos)
    {
        _editingExistingTextAnnotationId = null;
        _inlineTextAnchorDip = dipPos;
        InlineTextBox.Text = string.Empty;
        InlineTextBox.FontSize = _activeFontSize;
        InlineTextBox.Foreground = CreateBrush(_activeColorHex, _activeOpacity);
        PositionInlineTextBox(dipPos);
    }

    private void BeginInlineTextForExistingAnnotation(AnnotationItem existing)
    {
        _editingExistingTextAnnotationId = existing.Id;
        var anchor = existing.Tool == AnnotationToolType.Callout
            ? SelectionBufferToDipPoint(existing.EndX, existing.EndY)
            : SelectionBufferToDipPoint(existing.StartX, existing.StartY);
        _inlineTextAnchorDip = anchor;
        InlineTextBox.Text = existing.Text;
        InlineTextBox.FontSize = existing.FontSize;
        InlineTextBox.Foreground = CreateBrush(existing.ColorHex, existing.Opacity);
        PositionInlineTextBox(anchor);
        InlineTextBox.SelectAll();
    }

    private void PositionInlineTextBox(Point dipPos)
    {
        var (monRect, _) = GetActiveMonitorDipBoundsForDipPoint(dipPos);
        var minLeft = monRect.Left + 8;
        var maxLeft = Math.Max(minLeft, monRect.Right - 180);
        var minTop = monRect.Top + 8;
        var maxTop = Math.Max(minTop, monRect.Bottom - 48);
        Canvas.SetLeft(InlineTextBoxHost, SnapDipToDevicePixelX(Math.Clamp(dipPos.X, minLeft, maxLeft)));
        Canvas.SetTop(InlineTextBoxHost, SnapDipToDevicePixelY(Math.Clamp(dipPos.Y, minTop, maxTop)));
        InlineTextBoxHost.Visibility = Visibility.Visible;
        InlineTextBox.Focus();
    }

    private void CommitInlineText()
    {
        if (InlineTextBoxHost.Visibility != Visibility.Visible)
            return;

        var text = InlineTextBox.Text?.Trim();
        InlineTextBoxHost.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrEmpty(_editingExistingTextAnnotationId))
        {
            var id = _editingExistingTextAnnotationId;
            _editingExistingTextAnnotationId = null;
            if (!string.IsNullOrWhiteSpace(text))
                _document.ApplyStyle(id, text: text);
            else
                _document.Remove(id);
            RenderAnnotationsOverlay();
            RefreshBeautifulLivePreview();
            return;
        }

        if (_pendingCalloutItem is not null)
        {
            var callout = _pendingCalloutItem;
            _pendingCalloutItem = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                callout.Text = text;
                _document.Add(callout);
                _selectedAnnotationId = callout.Id;
            }
            RenderAnnotationsOverlay();
            RefreshBeautifulLivePreview();
            return;
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            var bufPt = DipToSelectionBufferPoint(_inlineTextAnchorDip);
            var item = new AnnotationItem
            {
                Tool = AnnotationToolType.Text,
                StartX = bufPt.X,
                StartY = bufPt.Y,
                EndX = bufPt.X,
                EndY = bufPt.Y,
                ColorHex = _activeColorHex,
                FontSize = _activeFontSize,
                Opacity = _activeOpacity,
                TextBackgroundPill = _activeTextBackgroundPill,
                Text = text
            };
            _document.Add(item);
            _selectedAnnotationId = item.Id;
            RenderAnnotationsOverlay();
            RefreshBeautifulLivePreview();
        }
    }

    private void InlineTextBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            InlineTextBoxHost.Visibility = Visibility.Collapsed;
            _pendingCalloutItem = null;
            _editingExistingTextAnnotationId = null;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) != ModifierKeys.Shift)
        {
            CommitInlineText();
            e.Handled = true;
        }
    }

    // ==================== TOOLBAR & STYLE SYNC HANDLERS ====================

    private void SyncStyleControlsFromAnnotation(AnnotationItem item)
    {
        _isInitializingControls = true;
        try
        {
            _activeColorHex = item.ColorHex;
            RefreshColorSwatchBorders();
            _activeThickness = item.StrokeThickness;
            _activeFontSize = item.FontSize;
            _activeOpacity = item.Opacity;
            _activeFillShape = item.FillShape;
            _activeTextBackgroundPill = item.TextBackgroundPill;
            _activeBlurRadius = item.BlurRadius;
            _activePixelBlockSize = item.PixelBlockSize;

            FillShapeCheck.IsChecked = item.FillShape;
            TextPillCheck.IsChecked = item.TextBackgroundPill;
            OpacitySlider.Value = Math.Clamp(item.Opacity, 0.2, 1.0);
            RedactionStrengthSlider.Value = item.Tool == AnnotationToolType.Pixelate
                ? Math.Clamp(item.PixelBlockSize, 6, 40)
                : Math.Clamp(item.BlurRadius, 6, 40);
        }
        finally
        {
            _isInitializingControls = false;
        }
    }

    private void ApplyStyleToSelectedAnnotationIfAny(
        string? colorHex = null,
        double? thickness = null,
        double? fontSize = null,
        double? opacity = null,
        int? blurRadius = null,
        int? pixelBlockSize = null,
        bool? fillShape = null,
        bool? textBackgroundPill = null)
    {
        if (_isInitializingControls || string.IsNullOrEmpty(_selectedAnnotationId))
            return;

        if (_document.ApplyStyle(
            _selectedAnnotationId,
            colorHex: colorHex,
            strokeThickness: thickness,
            fontSize: fontSize,
            opacity: opacity,
            blurRadius: blurRadius,
            pixelBlockSize: pixelBlockSize,
            fillShape: fillShape,
            textBackgroundPill: textBackgroundPill))
        {
            RenderAnnotationsOverlay();
            RefreshBeautifulLivePreview();
        }
    }

    private void SelectTool_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && Enum.TryParse<AnnotationToolType>(btn.Tag as string, out var tool))
        {
            SetActiveTool(tool);
        }
    }

    private void SetActiveTool(AnnotationToolType tool)
    {
        _activeTool = tool;
        if (tool != AnnotationToolType.Select)
            _selectedAnnotationId = null;
        HighlightActiveToolButton();
        RenderAnnotationsOverlay();
    }

    private void StyleControl_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingControls) return;
        if (ReferenceEquals(sender, ThicknessCombo) && ThicknessCombo?.SelectedItem is double t)
        {
            _activeThickness = t;
            ApplyStyleToSelectedAnnotationIfAny(thickness: t);
        }
        else if (ReferenceEquals(sender, FontSizeCombo) && FontSizeCombo?.SelectedItem is double f)
        {
            _activeFontSize = f;
            ApplyStyleToSelectedAnnotationIfAny(fontSize: f);
        }
    }

    private void StyleToggle_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializingControls) return;
        if (ReferenceEquals(sender, FillShapeCheck))
        {
            _activeFillShape = FillShapeCheck.IsChecked == true;
            ApplyStyleToSelectedAnnotationIfAny(fillShape: _activeFillShape);
        }
        else if (ReferenceEquals(sender, TextPillCheck))
        {
            _activeTextBackgroundPill = TextPillCheck.IsChecked == true;
            ApplyStyleToSelectedAnnotationIfAny(textBackgroundPill: _activeTextBackgroundPill);
        }
    }

    private void RedactionStrengthSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializingControls) return;
        var val = (int)Math.Round(Math.Clamp(e.NewValue, 6, 40));
        _activeBlurRadius = val;
        _activePixelBlockSize = val;
        ApplyStyleToSelectedAnnotationIfAny(blurRadius: val, pixelBlockSize: val);
    }

    private void OpacitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializingControls) return;
        _activeOpacity = Math.Clamp(e.NewValue, 0.2, 1.0);
        ApplyStyleToSelectedAnnotationIfAny(opacity: _activeOpacity);
    }

    private void RecAudioCheck_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializingControls) return;
        UpdateRecordingAudioDeviceVisibility();
    }

    private void Undo_OnClick(object sender, RoutedEventArgs e)
    {
        if (_document.Undo())
        {
            RenderAnnotationsOverlay();
            RefreshBeautifulLivePreview();
        }
    }

    private void Redo_OnClick(object sender, RoutedEventArgs e)
    {
        if (_document.Redo())
        {
            RenderAnnotationsOverlay();
            RefreshBeautifulLivePreview();
        }
    }

    private void CopyAction_OnClick(object sender, RoutedEventArgs e) => CompleteWithOutcome(CaptureOverlayOutcome.Copy);
    private void SaveAction_OnClick(object sender, RoutedEventArgs e) => HandleSaveAction();
    private void PinAction_OnClick(object sender, RoutedEventArgs e) => CompleteWithOutcome(CaptureOverlayOutcome.Pin);
    private void OcrAction_OnClick(object sender, RoutedEventArgs e) => CompleteWithOutcome(CaptureOverlayOutcome.Ocr);
    private void ConverterAction_OnClick(object sender, RoutedEventArgs e) => CompleteWithOutcome(CaptureOverlayOutcome.SendToConverter);
    private void ExternalAction_OnClick(object sender, RoutedEventArgs e) => CompleteWithOutcome(CaptureOverlayOutcome.OpenExternal);
    private void DiscardAction_OnClick(object sender, RoutedEventArgs e) => CompleteWithOutcome(CaptureOverlayOutcome.Cancelled);
    private void StartRecording_OnClick(object sender, RoutedEventArgs e) => CompleteWithOutcome(CaptureOverlayOutcome.StartRecording);
    private void ConfirmSimpleRegion_OnClick(object sender, RoutedEventArgs e) => CompleteWithOutcome(CaptureOverlayOutcome.ConfirmSimpleRegion);

    private void HandleSaveAction()
    {
        if (!_hasSelection || _isSaveDialogOpen)
            return;

        CommitInlineText();

        if (_pickSaveFilePath is null)
        {
            CompleteWithOutcome(CaptureOverlayOutcome.Save);
            return;
        }

        var region = _document.CropRegion is { IsEmpty: false } crop
            ? crop
            : DipSelectionToPhysicalRegion();

        string? destinationPath = null;
        _isSaveDialogOpen = true;
        var previousTopmost = Topmost;
        try
        {
            Topmost = false;
            destinationPath = _pickSaveFilePath(region, this);
        }
        finally
        {
            _isSaveDialogOpen = false;
            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                Topmost = previousTopmost;
                Activate();
                Focus();
            }
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
            return;

        CompleteWithOutcome(CaptureOverlayOutcome.Save, destinationPath);
    }

    private void CompleteWithOutcome(CaptureOverlayOutcome outcome, string? destinationFilePath = null)
    {
        CommitInlineText();

        BeautifulScreenshotPreset? chosenPreset = null;
        if (BeautifulPresetCombo.SelectedItem is BeautifulPresetOption opt && !string.IsNullOrEmpty(opt.Id))
        {
            chosenPreset = _beautifulPresets.FirstOrDefault(p => p.Id.Equals(opt.Id, StringComparison.OrdinalIgnoreCase));
        }

        var selectedFps = 30;
        if (RecFpsCombo.SelectedItem is string fpsStr &&
            int.TryParse(fpsStr.Replace("FPS", "", StringComparison.OrdinalIgnoreCase).Trim(), out var parsedFps))
        {
            selectedFps = parsedFps;
        }

        var sysDevId = (RecSysDeviceCombo.SelectedItem as AudioDeviceInfo)?.Id;
        var micDevId = (RecMicDeviceCombo.SelectedItem as AudioDeviceInfo)?.Id;
        var followHwnd = RecFollowWindowCheck.IsChecked == true && _snappedWindow is not null
            ? _snappedWindow.Handle
            : 0L;

        Result = new CaptureOverlayResult
        {
            Outcome = outcome,
            SelectedPhysicalRegion = DipSelectionToPhysicalRegion(),
            RelativeCropRegion = _document.CropRegion,
            Annotations = _document.Items.Select(a => a.Clone()).ToList(),
            SelectedBeautifulPreset = chosenPreset,
            HasSensitiveRedactions = _document.HasSensitiveRedactions,
            DestinationFilePath = destinationFilePath,
            SelectedWindowHandle = _snappedWindow?.Handle ?? 0L,
            SelectedWindowTitle = _snappedWindow?.Title,
            LastTool = _activeTool,
            LastColorHex = _activeColorHex,
            LastThickness = _activeThickness,
            LastFontSize = _activeFontSize,
            LastOpacity = _activeOpacity,
            LastBlurRadius = _activeBlurRadius,
            LastPixelBlockSize = _activePixelBlockSize,
            LastShapeFilled = _activeFillShape,
            LastTextBackgroundPill = _activeTextBackgroundPill,
            ScrollingMode = (ScrollModeCombo.SelectedItem as ScrollModeOption)?.Mode ?? ScrollingCaptureMode.AutoScroll,
            RecordingFormat = RecFormatCombo.SelectedItem is RecordingOutputFormat rf ? rf : RecordingOutputFormat.Mp4,
            RecordingQuality = RecQualityCombo.SelectedItem is RecordingQualityPreset rq ? rq : RecordingQualityPreset.Balanced,
            RecordingFps = selectedFps,
            RecordingIncludeCursor = RecCursorCheck.IsChecked == true,
            RecordingHighlightClicks = RecClicksCheck.IsChecked == true,
            RecordingShowKeystrokes = RecKeystrokesCheck.IsChecked == true,
            RecordingSystemAudio = RecSysAudioCheck.IsChecked == true,
            RecordingMicrophone = RecMicCheck.IsChecked == true,
            RecordingSystemAudioDeviceId = string.IsNullOrWhiteSpace(sysDevId) ? null : sysDevId,
            RecordingMicrophoneDeviceId = string.IsNullOrWhiteSpace(micDevId) ? null : micDevId,
            RecordingWindowHandle = followHwnd
        };

        DialogResult = outcome != CaptureOverlayOutcome.Cancelled;
        Close();
    }

    // ==================== KEYBOARD SHORTCUTS, 1-LETTER TOOLS & PIXEL NUDGING ====================

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (InlineTextBoxHost.Visibility == Visibility.Visible || _isSaveDialogOpen)
            return;

        if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(_selectedAnnotationId))
            {
                _selectedAnnotationId = null;
                RenderAnnotationsOverlay();
                e.Handled = true;
                return;
            }
            CompleteWithOutcome(CaptureOverlayOutcome.Cancelled);
            e.Handled = true;
            return;
        }

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        var alt = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;

        // Delete selected annotation
        if (e.Key is Key.Delete or Key.Back && !string.IsNullOrEmpty(_selectedAnnotationId))
        {
            _document.Remove(_selectedAnnotationId);
            _selectedAnnotationId = null;
            RenderAnnotationsOverlay();
            RefreshBeautifulLivePreview();
            e.Handled = true;
            return;
        }

        // Arrow-key 1px (or Shift=10px) nudging for selected annotation OR region selection (Ctrl+Arrow resizes region)
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down && _hasSelection)
        {
            var step = shift ? 10.0 : 1.0;
            var dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0.0;
            var dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0.0;

            if (!string.IsNullOrEmpty(_selectedAnnotationId))
            {
                _document.Move(_selectedAnnotationId, dx, dy);
                RenderAnnotationsOverlay();
                RefreshBeautifulLivePreview();
                e.Handled = true;
                return;
            }

            if (_mode != CaptureOverlayMode.EditExistingBuffer)
            {
                if (ctrl)
                {
                    var nw = Math.Clamp(_selectionDip.Width + dx, 16, Math.Max(16, ActualWidth - _selectionDip.X));
                    var nh = Math.Clamp(_selectionDip.Height + dy, 16, Math.Max(16, ActualHeight - _selectionDip.Y));
                    _selectionDip = new Rect(_selectionDip.X, _selectionDip.Y, nw, nh);
                }
                else
                {
                    var nx = Math.Clamp(_selectionDip.X + dx, 0, Math.Max(0, ActualWidth - _selectionDip.Width));
                    var ny = Math.Clamp(_selectionDip.Y + dy, 0, Math.Max(0, ActualHeight - _selectionDip.Height));
                    _selectionDip = new Rect(nx, ny, _selectionDip.Width, _selectionDip.Height);
                }
                UpdateSelectionVisuals();
                ShowActiveToolbarForSelection();
                e.Handled = true;
                return;
            }
        }

        if (ctrl && e.Key == Key.Z)
        {
            if (_document.Undo()) { RenderAnnotationsOverlay(); RefreshBeautifulLivePreview(); }
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.Y)
        {
            if (_document.Redo()) { RenderAnnotationsOverlay(); RefreshBeautifulLivePreview(); }
            e.Handled = true;
            return;
        }
        if ((ctrl && e.Key == Key.C) || (e.Key == Key.Enter && _hasSelection))
        {
            if (_mode == CaptureOverlayMode.RecordingRegion)
                CompleteWithOutcome(CaptureOverlayOutcome.StartRecording);
            else if (_mode is CaptureOverlayMode.OcrRegion or CaptureOverlayMode.ScrollingRegion)
                CompleteWithOutcome(CaptureOverlayOutcome.ConfirmSimpleRegion);
            else if (_hasSelection)
                CompleteWithOutcome(CaptureOverlayOutcome.Copy);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.S && _hasSelection &&
            _mode is CaptureOverlayMode.ScreenshotRegion or CaptureOverlayMode.EditExistingBuffer)
        {
            HandleSaveAction();
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.P && _hasSelection &&
            _mode is CaptureOverlayMode.ScreenshotRegion or CaptureOverlayMode.EditExistingBuffer)
        {
            CompleteWithOutcome(CaptureOverlayOutcome.Pin);
            e.Handled = true;
            return;
        }

        // Single-letter fast tool shortcuts when editor toolbar is active
        if (!ctrl && !alt && _hasSelection &&
            _mode is CaptureOverlayMode.ScreenshotRegion or CaptureOverlayMode.EditExistingBuffer)
        {
            AnnotationToolType? quickTool = e.Key switch
            {
                Key.V => AnnotationToolType.Select,
                Key.A => AnnotationToolType.Arrow,
                Key.L => AnnotationToolType.Line,
                Key.R => AnnotationToolType.Rectangle,
                Key.E => AnnotationToolType.Ellipse,
                Key.F => AnnotationToolType.Freehand,
                Key.H => AnnotationToolType.Highlighter,
                Key.T => AnnotationToolType.Text,
                Key.Q => AnnotationToolType.Callout,
                Key.N or Key.D1 => AnnotationToolType.StepNumber,
                Key.S => AnnotationToolType.Spotlight,
                Key.B => AnnotationToolType.Blur,
                Key.P => AnnotationToolType.Pixelate,
                Key.X => AnnotationToolType.Redact,
                Key.D => AnnotationToolType.Eraser,
                Key.C => AnnotationToolType.Crop,
                _ => null
            };

            if (quickTool.HasValue)
            {
                SetActiveTool(quickTool.Value);
                e.Handled = true;
            }
        }
    }
}
