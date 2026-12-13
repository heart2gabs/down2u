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
    AutoPostAction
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

    // Recording options when Outcome == StartRecording
    public RecordingOutputFormat RecordingFormat { get; init; } = RecordingOutputFormat.Mp4;
    public RecordingQualityPreset RecordingQuality { get; init; } = RecordingQualityPreset.Balanced;
    public int RecordingFps { get; init; } = 30;
    public bool RecordingIncludeCursor { get; init; } = true;
    public bool RecordingHighlightClicks { get; init; }
    public bool RecordingSystemAudio { get; init; }
    public bool RecordingMicrophone { get; init; }
}

public partial class CaptureOverlayWindow : Window
{
    private sealed record BeautifulPresetOption(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly CaptureImageBuffer _desktopBuffer;
    private readonly BitmapSource _desktopBitmap;
    private readonly IReadOnlyList<WindowCaptureTarget> _visibleWindows;
    private readonly IReadOnlyList<MonitorInfo> _monitors;
    private readonly CaptureOverlayMode _mode;
    private readonly CaptureSettings _captureSettings;
    private readonly IReadOnlyList<BeautifulScreenshotPreset> _beautifulPresets;
    private readonly bool _allow120Fps;
    private readonly Func<CaptureRegion, Window, string?>? _pickSaveFilePath;
    private bool _isSaveDialogOpen;

    private readonly AnnotationDocument _document = new();
    private AnnotationToolType _activeTool = AnnotationToolType.Select;
    private string _activeColorHex = "#FF4D4F";
    private double _activeThickness = 3.0;
    private double _activeFontSize = 18.0;
    private double _activeOpacity = 1.0;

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

    // Annotation drawing state
    private bool _isDrawingAnnotation;
    private AnnotationItem? _inProgressAnnotation;
    private string? _selectedAnnotationId;
    private bool _isMovingAnnotation;
    private Point _annotationMoveLastBufPt;
    private bool _isDraggingCrop;
    private Point _cropStartDip;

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
        Func<CaptureRegion, Window, string?>? pickSaveFilePath = null)
    {
        InitializeComponent();
        _desktopBuffer = desktopBuffer;
        _desktopBitmap = CaptureBitmapHelper.ToFrozenBitmapSource(desktopBuffer);
        _visibleWindows = visibleWindows;
        _monitors = monitors ?? [];
        _mode = mode;
        _captureSettings = captureSettings;
        _beautifulPresets = beautifulPresets;
        _allow120Fps = allow120Fps;
        _pickSaveFilePath = pickSaveFilePath;

        DesktopImage.Source = _desktopBitmap;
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
                // Center comfortably on the primary work area when editing an existing buffer (window/scrolling capture)
                var wa = SystemParameters.WorkArea;
                WindowState = WindowState.Normal;
                Width = Math.Min(wa.Width * 0.92, Math.Max(780, _desktopBuffer.Width + 120));
                Height = Math.Min(wa.Height * 0.92, Math.Max(520, _desktopBuffer.Height + 190));
                Left = wa.Left + (wa.Width - Width) / 2;
                Top = wa.Top + (wa.Height - Height) / 2;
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
                // Select the entire image area centered with room for toolbar
                var marginX = Math.Max(24, (ActualWidth - Math.Min(ActualWidth - 48, _desktopBuffer.Width)) / 2);
                var marginY = 24.0;
                var w = Math.Max(60, ActualWidth - marginX * 2);
                var h = Math.Max(60, ActualHeight - 165);
                _selectionDip = new Rect(marginX, marginY, w, h);
                _hasSelection = true;
                DesktopImage.Stretch = Stretch.Uniform;
                UpdateSelectionVisuals();
                ShowActiveToolbarForSelection();
            }
        };
    }

    private void InitializeToolbarControls()
    {
        // Color swatches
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
                BorderBrush = swatchHex == _activeColorHex ? Brushes.White : new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                BorderThickness = new Thickness(swatchHex == _activeColorHex ? 2 : 1)
            };
            btn.Click += (_, _) =>
            {
                _activeColorHex = swatchHex;
                RefreshColorSwatchBorders();
            };
            ColorPalettePanel.Children.Add(btn);
        }

        ThicknessCombo.ItemsSource = new double[] { 2, 3, 5, 8, 12 };
        ThicknessCombo.SelectedItem = 3.0;

        FontSizeCombo.ItemsSource = new double[] { 14, 18, 24, 32, 44 };
        FontSizeCombo.SelectedItem = 18.0;

        var loc = LocalizationService.Instance;
        var presetOptions = new List<BeautifulPresetOption> { new(string.Empty, loc["Capture_BeautifulNone"]) };
        foreach (var p in _beautifulPresets)
            presetOptions.Add(new BeautifulPresetOption(p.Id, p.Name));
        BeautifulPresetCombo.ItemsSource = presetOptions;
        BeautifulPresetCombo.DisplayMemberPath = nameof(BeautifulPresetOption.Name);
        BeautifulPresetCombo.SelectedIndex = 0;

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
        RecSysAudioCheck.IsChecked = _captureSettings.RecordingSystemAudioEnabled;
        RecMicCheck.IsChecked = _captureSettings.RecordingMicrophoneEnabled;

        HighlightActiveToolButton();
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
            ToolFreehandBtn, ToolHighlighterBtn, ToolTextBtn, ToolStepBtn,
            ToolBlurBtn, ToolPixelateBtn, ToolRedactBtn, ToolEraserBtn, ToolCropBtn
        };
        foreach (var btn in buttons)
        {
            var isMatch = Enum.TryParse<AnnotationToolType>(btn.Tag as string, out var t) && t == _activeTool;
            btn.Background = isMatch
                ? new SolidColorBrush(Color.FromArgb(75, 167, 204, 247))
                : Brushes.Transparent;
        }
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
        IsDescendantOf(source, RegionConfirmBar);

    private void OverlayCanvas_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var origSource = e.OriginalSource as DependencyObject;
        if (IsDescendantOf(origSource, InlineTextBoxHost))
            return;

        if (IsSourceInsideFloatingToolbar(origSource))
        {
            // Keep clicks on toolbar padding/labels from clearing selection or dragging underneath
            e.Handled = true;
            return;
        }

        if (InlineTextBoxHost.Visibility == Visibility.Visible)
        {
            CommitInlineText();
            return;
        }

        var pos = e.GetPosition(OverlayCanvas);

        // Phase 1: No selection yet -> start dragging new region (or single click to capture hovered window)
        if (!_hasSelection)
        {
            _isDraggingSelection = true;
            _dragAnchorDip = pos;
            _selectionDip = new Rect(pos, new Size(0, 0));
            HoverWindowRect.Visibility = Visibility.Collapsed;
            InstructionBanner.Visibility = Visibility.Collapsed;
            OverlayCanvas.CaptureMouse();
            e.Handled = true;
            return;
        }

        // Phase 2: Selection exists -> check resize handles first
        var edges = HitTestSelectionEdges(pos);
        if (edges != 0 && _mode != CaptureOverlayMode.EditExistingBuffer)
        {
            _isResizingSelection = true;
            _resizeEdges = edges;
            _dragAnchorDip = pos;
            _selectionBeforeDrag = _selectionDip;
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
                        _selectedAnnotationId = hit.Id;
                        _isMovingAnnotation = true;
                        _annotationMoveLastBufPt = bufPt;
                        OverlayCanvas.CaptureMouse();
                        RenderAnnotationsOverlay();
                        e.Handled = true;
                        return;
                    }

                    if (_mode != CaptureOverlayMode.EditExistingBuffer)
                    {
                        _isMovingSelection = true;
                        _dragAnchorDip = pos;
                        _selectionBeforeDrag = _selectionDip;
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
                        _document.Remove(hit.Id);
                        RenderAnnotationsOverlay();
                    }
                    e.Handled = true;
                    return;
                }
                else if (_activeTool == AnnotationToolType.StepNumber)
                {
                    var bufPt = DipToSelectionBufferPoint(pos);
                    _document.Add(new AnnotationItem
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
                    });
                    RenderAnnotationsOverlay();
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
                    // Start drawing vector/privacy annotation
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
                // Move selection in Recording / OCR / Scroll mode
                _isMovingSelection = true;
                _dragAnchorDip = pos;
                _selectionBeforeDrag = _selectionDip;
                HideToolbars();
                OverlayCanvas.CaptureMouse();
                e.Handled = true;
                return;
            }
        }
        else if (_mode != CaptureOverlayMode.EditExistingBuffer)
        {
            // Click outside selection -> start fresh selection
            _document.ClearAnnotations();
            _document.ResetCrop();
            _hasSelection = false;
            _isDraggingSelection = true;
            _dragAnchorDip = pos;
            _selectionDip = new Rect(pos, new Size(0, 0));
            HideToolbars();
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

        if (_isDrawingAnnotation && _inProgressAnnotation is not null)
        {
            var bufPt = DipToSelectionBufferPoint(pos);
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
            if (Math.Abs(dx) >= 1 || Math.Abs(dy) >= 1)
            {
                _document.Move(_selectedAnnotationId, dx, dy);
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
            UpdateMagnifier(pos);
            UpdateWindowHover(pos);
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

                // Fast-path: if ScreenshotRegion + AutoCopyOnly/AutoCopyAndSave/ShowFloatingPreview,
                // complete immediately without even waiting for toolbar click (CleanShot X / Lightshot speed!)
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
            return;
        }

        if (_isDrawingAnnotation && _inProgressAnnotation is not null)
        {
            _isDrawingAnnotation = false;
            var ann = _inProgressAnnotation;
            _inProgressAnnotation = null;
            if (Math.Abs(ann.EndX - ann.StartX) >= 3 || Math.Abs(ann.EndY - ann.StartY) >= 3 || ann.Points.Count >= 2)
            {
                _document.Add(ann);
            }
            RenderAnnotationsOverlay();
            return;
        }

        if (_isMovingAnnotation)
        {
            _isMovingAnnotation = false;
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
            // Right-click resets selection cleanly without exiting overlay
            _hasSelection = false;
            _document.ClearAnnotations();
            _document.ResetCrop();
            HideToolbars();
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
        }
        else
        {
            HoverWindowRect.Visibility = Visibility.Collapsed;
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

        InstructionBanner.MaxWidth = Math.Max(240, monRect.Width - 32);
        InstructionBanner.Measure(new Size(InstructionBanner.MaxWidth, 120));
        var bw = InstructionBanner.DesiredSize.Width > 0 ? InstructionBanner.DesiredSize.Width : 320;
        var left = monRect.Left + (monRect.Width - bw) / 2.0;
        var minLeft = monRect.Left + 12;
        var maxLeft = Math.Max(minLeft, monRect.Right - bw - 12);

        Canvas.SetLeft(InstructionBanner, Math.Clamp(left, minLeft, maxLeft));
        Canvas.SetTop(InstructionBanner, monRect.Top + 24);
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
        Canvas.SetLeft(MagnifierCard, Math.Clamp(left, minLeft, maxLeft));
        Canvas.SetTop(MagnifierCard, Math.Clamp(top, minTop, maxTop));
    }

    private void UpdateSelectionVisuals()
    {
        UpdateDimMask();

        if (!_hasSelection)
        {
            SelectionBorder.Visibility = Visibility.Collapsed;
            DimensionsBadge.Visibility = Visibility.Collapsed;
            AnnotationCanvas.Children.Clear();
            return;
        }

        SelectionBorder.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionBorder, _selectionDip.X);
        Canvas.SetTop(SelectionBorder, _selectionDip.Y);
        SelectionBorder.Width = Math.Max(1, _selectionDip.Width);
        SelectionBorder.Height = Math.Max(1, _selectionDip.Height);

        var phys = DipSelectionToPhysicalRegion();
        DimensionsText.Text = $"{phys.Width} × {phys.Height} px";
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
        Canvas.SetLeft(DimensionsBadge, badgeLeft);
        Canvas.SetTop(DimensionsBadge, badgeTop);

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
        var maxAllowedW = Math.Max(260.0, monRect.Width - 24.0);
        var maxAllowedH = Math.Max(120.0, monRect.Height - 24.0);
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
            barW = bar.DesiredSize.Width > 0 ? Math.Min(bar.DesiredSize.Width, maxAllowedW) : Math.Min(560.0, maxAllowedW);
            barH = bar.DesiredSize.Height > 0 ? Math.Min(bar.DesiredSize.Height, maxAllowedH) : 114.0;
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

        Canvas.SetLeft(bar, left);
        Canvas.SetTop(bar, top);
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

    // ==================== LIVE VECTOR + PRIVACY PREVIEW RENDERING ====================

    private void RenderAnnotationsOverlay()
    {
        AnnotationCanvas.Children.Clear();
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

        foreach (var item in all)
        {
            RenderAnnotationVisual(item);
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
                    StrokeThickness = item.StrokeThickness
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
                var head = new Polygon
                {
                    Fill = brush,
                    Points =
                    [
                        p2,
                        new Point(p2.X - Math.Cos(angle - 0.45) * headLen, p2.Y - Math.Sin(angle - 0.45) * headLen),
                        new Point(p2.X - Math.Cos(angle + 0.45) * headLen, p2.Y - Math.Sin(angle + 0.45) * headLen)
                    ]
                };
                AnnotationCanvas.Children.Add(head);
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
                        Foreground = Brushes.White,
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
                break;
            }
            case AnnotationToolType.Blur or AnnotationToolType.Pixelate or AnnotationToolType.Redact:
            {
                var fill = item.Tool switch
                {
                    AnnotationToolType.Redact => CreateBrush(item.ColorHex, 1.0),
                    AnnotationToolType.Pixelate => new SolidColorBrush(Color.FromArgb(205, 34, 38, 52)),
                    _ => new SolidColorBrush(Color.FromArgb(190, 24, 28, 40))
                };
                var label = item.Tool switch
                {
                    AnnotationToolType.Redact => string.Empty,
                    AnnotationToolType.Pixelate => "PIXELATE",
                    _ => "BLUR"
                };
                var box = new Border
                {
                    Width = Math.Max(4, Math.Abs(p2.X - p1.X)),
                    Height = Math.Max(4, Math.Abs(p2.Y - p1.Y)),
                    Background = fill,
                    BorderBrush = new SolidColorBrush(Color.FromArgb(160, 215, 200, 249)),
                    BorderThickness = new Thickness(item.Tool == AnnotationToolType.Redact ? 0 : 1),
                    Child = string.IsNullOrEmpty(label) ? null : new TextBlock
                    {
                        Text = label,
                        FontSize = 10,
                        FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Color.FromArgb(200, 215, 200, 249)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                Canvas.SetLeft(box, Math.Min(p1.X, p2.X));
                Canvas.SetTop(box, Math.Min(p1.Y, p2.Y));
                AnnotationCanvas.Children.Add(box);
                break;
            }
        }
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

    // ==================== INLINE TEXT TOOL ====================

    private Point _inlineTextAnchorDip;

    private void BeginInlineText(Point dipPos)
    {
        _inlineTextAnchorDip = dipPos;
        InlineTextBox.Text = string.Empty;
        InlineTextBox.FontSize = _activeFontSize;
        InlineTextBox.Foreground = CreateBrush(_activeColorHex, _activeOpacity);
        var (monRect, _) = GetActiveMonitorDipBoundsForDipPoint(dipPos);
        var minLeft = monRect.Left + 8;
        var maxLeft = Math.Max(minLeft, monRect.Right - 160);
        var minTop = monRect.Top + 8;
        var maxTop = Math.Max(minTop, monRect.Bottom - 44);
        Canvas.SetLeft(InlineTextBoxHost, Math.Clamp(dipPos.X, minLeft, maxLeft));
        Canvas.SetTop(InlineTextBoxHost, Math.Clamp(dipPos.Y, minTop, maxTop));
        InlineTextBoxHost.Visibility = Visibility.Visible;
        InlineTextBox.Focus();
    }

    private void CommitInlineText()
    {
        if (InlineTextBoxHost.Visibility != Visibility.Visible)
            return;

        var text = InlineTextBox.Text?.Trim();
        InlineTextBoxHost.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(text))
        {
            var bufPt = DipToSelectionBufferPoint(_inlineTextAnchorDip);
            _document.Add(new AnnotationItem
            {
                Tool = AnnotationToolType.Text,
                StartX = bufPt.X,
                StartY = bufPt.Y,
                EndX = bufPt.X,
                EndY = bufPt.Y,
                ColorHex = _activeColorHex,
                FontSize = _activeFontSize,
                Opacity = _activeOpacity,
                Text = text
            });
            RenderAnnotationsOverlay();
        }
    }

    private void InlineTextBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            InlineTextBoxHost.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) != ModifierKeys.Shift)
        {
            CommitInlineText();
            e.Handled = true;
        }
    }

    // ==================== TOOLBAR COMMAND HANDLERS ====================

    private void SelectTool_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && Enum.TryParse<AnnotationToolType>(btn.Tag as string, out var tool))
        {
            _activeTool = tool;
            HighlightActiveToolButton();
        }
    }

    private void StyleControl_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThicknessCombo?.SelectedItem is double t) _activeThickness = t;
        if (FontSizeCombo?.SelectedItem is double f) _activeFontSize = f;
    }

    private void OpacitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _activeOpacity = Math.Clamp(e.NewValue, 0.2, 1.0);
    }

    private void Undo_OnClick(object sender, RoutedEventArgs e)
    {
        if (_document.Undo()) RenderAnnotationsOverlay();
    }

    private void Redo_OnClick(object sender, RoutedEventArgs e)
    {
        if (_document.Redo()) RenderAnnotationsOverlay();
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

        Result = new CaptureOverlayResult
        {
            Outcome = outcome,
            SelectedPhysicalRegion = DipSelectionToPhysicalRegion(),
            RelativeCropRegion = _document.CropRegion,
            Annotations = _document.Items.Select(a => a.Clone()).ToList(),
            SelectedBeautifulPreset = chosenPreset,
            HasSensitiveRedactions = _document.HasSensitiveRedactions,
            DestinationFilePath = destinationFilePath,
            RecordingFormat = RecFormatCombo.SelectedItem is RecordingOutputFormat rf ? rf : RecordingOutputFormat.Mp4,
            RecordingQuality = RecQualityCombo.SelectedItem is RecordingQualityPreset rq ? rq : RecordingQualityPreset.Balanced,
            RecordingFps = selectedFps,
            RecordingIncludeCursor = RecCursorCheck.IsChecked == true,
            RecordingHighlightClicks = RecClicksCheck.IsChecked == true,
            RecordingSystemAudio = RecSysAudioCheck.IsChecked == true,
            RecordingMicrophone = RecMicCheck.IsChecked == true
        };

        DialogResult = outcome != CaptureOverlayOutcome.Cancelled;
        Close();
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (InlineTextBoxHost.Visibility == Visibility.Visible || _isSaveDialogOpen)
            return;

        if (e.Key == Key.Escape)
        {
            CompleteWithOutcome(CaptureOverlayOutcome.Cancelled);
            e.Handled = true;
            return;
        }

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        if (ctrl && e.Key == Key.Z)
        {
            if (_document.Undo()) RenderAnnotationsOverlay();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.Y)
        {
            if (_document.Redo()) RenderAnnotationsOverlay();
            e.Handled = true;
        }
        else if ((ctrl && e.Key == Key.C) || (e.Key == Key.Enter && _hasSelection))
        {
            if (_mode == CaptureOverlayMode.RecordingRegion)
                CompleteWithOutcome(CaptureOverlayOutcome.StartRecording);
            else if (_mode is CaptureOverlayMode.OcrRegion or CaptureOverlayMode.ScrollingRegion)
                CompleteWithOutcome(CaptureOverlayOutcome.ConfirmSimpleRegion);
            else if (_hasSelection)
                CompleteWithOutcome(CaptureOverlayOutcome.Copy);
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.S && _hasSelection &&
                 _mode is CaptureOverlayMode.ScreenshotRegion or CaptureOverlayMode.EditExistingBuffer)
        {
            HandleSaveAction();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.P && _hasSelection &&
                 _mode is CaptureOverlayMode.ScreenshotRegion or CaptureOverlayMode.EditExistingBuffer)
        {
            CompleteWithOutcome(CaptureOverlayOutcome.Pin);
            e.Handled = true;
        }
    }
}
