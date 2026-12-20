using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Manages editable vector and privacy annotations with complete Undo/Redo history,
/// single-snapshot drag/resize batching, non-destructive crop bounds, step-number
/// auto-increment, hit-testing, and mutation helpers.
/// </summary>
public sealed class AnnotationDocument
{
    private sealed record DocumentSnapshot(List<AnnotationItem> Items, CaptureRegion? CropRegion);

    private readonly Stack<DocumentSnapshot> _undoStack = new();
    private readonly Stack<DocumentSnapshot> _redoStack = new();
    private List<AnnotationItem> _items = [];
    private DocumentSnapshot? _pendingBatchSnapshot;
    private bool _pendingBatchMutated;

    public IReadOnlyList<AnnotationItem> Items => _items;
    public CaptureRegion? CropRegion { get; private set; }
    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public bool HasSensitiveRedactions => _items.Any(i => i.IsRedactionTool);

    public int NextStepNumber =>
        _items.Where(i => i.Tool == AnnotationToolType.StepNumber)
              .Select(i => i.StepNumber)
              .DefaultIfEmpty(0)
              .Max() + 1;

    public AnnotationItem? FindById(string? itemId) =>
        string.IsNullOrWhiteSpace(itemId)
            ? null
            : _items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));

    public void Add(AnnotationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        PushUndoSnapshot();
        var clone = item.Clone();
        if (clone.Tool == AnnotationToolType.StepNumber && clone.StepNumber <= 0)
            clone.StepNumber = NextStepNumber;
        _items.Add(clone);
    }

    /// <summary>
    /// Starts an interactive mutation batch (e.g., dragging or resizing an annotation) so the
    /// entire mouse gesture collapses into a single Undo snapshot instead of one per pixel moved.
    /// </summary>
    public void BeginBatchEdit()
    {
        _pendingBatchSnapshot = CaptureSnapshot();
        _pendingBatchMutated = false;
    }

    public void CommitBatchEdit()
    {
        if (_pendingBatchSnapshot is not null && _pendingBatchMutated)
        {
            _undoStack.Push(_pendingBatchSnapshot);
            _redoStack.Clear();
        }
        _pendingBatchSnapshot = null;
        _pendingBatchMutated = false;
    }

    public void CancelBatchEdit()
    {
        if (_pendingBatchSnapshot is not null && _pendingBatchMutated)
        {
            _items = _pendingBatchSnapshot.Items;
            CropRegion = _pendingBatchSnapshot.CropRegion;
        }
        _pendingBatchSnapshot = null;
        _pendingBatchMutated = false;
    }

    public bool Update(string itemId, Action<AnnotationItem> mutate, bool recordUndo = true)
    {
        var idx = _items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (idx < 0)
            return false;

        if (_pendingBatchSnapshot is not null)
        {
            _pendingBatchMutated = true;
        }
        else if (recordUndo)
        {
            PushUndoSnapshot();
        }

        var copy = _items[idx].Clone();
        mutate(copy);
        _items[idx] = copy;
        return true;
    }

    public bool Move(string itemId, double deltaX, double deltaY, bool recordUndo = true)
    {
        return Update(itemId, item =>
        {
            item.StartX += deltaX;
            item.StartY += deltaY;
            item.EndX += deltaX;
            item.EndY += deltaY;
            if (item.Points.Count > 0)
            {
                item.Points = item.Points
                    .Select(p => new AnnotationPoint(p.X + deltaX, p.Y + deltaY))
                    .ToList();
            }
        }, recordUndo);
    }

    public bool Resize(string itemId, double startX, double startY, double endX, double endY, bool recordUndo = true)
    {
        return Update(itemId, item =>
        {
            item.StartX = startX;
            item.StartY = startY;
            item.EndX = endX;
            item.EndY = endY;
        }, recordUndo);
    }

    public bool ApplyStyle(
        string itemId,
        string? colorHex = null,
        double? strokeThickness = null,
        double? fontSize = null,
        double? opacity = null,
        int? blurRadius = null,
        int? pixelBlockSize = null,
        bool? fillShape = null,
        bool? textBackgroundPill = null,
        string? text = null)
    {
        return Update(itemId, item =>
        {
            if (!string.IsNullOrWhiteSpace(colorHex)) item.ColorHex = colorHex;
            if (strokeThickness.HasValue) item.StrokeThickness = Math.Clamp(strokeThickness.Value, 1, 32);
            if (fontSize.HasValue) item.FontSize = Math.Clamp(fontSize.Value, 10, 96);
            if (opacity.HasValue) item.Opacity = Math.Clamp(opacity.Value, 0.1, 1.0);
            if (blurRadius.HasValue) item.BlurRadius = Math.Clamp(blurRadius.Value, 6, 48);
            if (pixelBlockSize.HasValue) item.PixelBlockSize = Math.Clamp(pixelBlockSize.Value, 4, 64);
            if (fillShape.HasValue) item.FillShape = fillShape.Value;
            if (textBackgroundPill.HasValue) item.TextBackgroundPill = textBackgroundPill.Value;
            if (text is not null) item.Text = text;
        });
    }

    public bool Remove(string itemId)
    {
        var idx = _items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (idx < 0)
            return false;

        PushUndoSnapshot();
        _items.RemoveAt(idx);
        return true;
    }

    public void SetCrop(CaptureRegion? cropRegion)
    {
        PushUndoSnapshot();
        CropRegion = cropRegion is { IsEmpty: false } ? cropRegion.Normalize() : null;
    }

    public void ResetCrop()
    {
        if (CropRegion is null)
            return;
        PushUndoSnapshot();
        CropRegion = null;
    }

    public void ClearAnnotations()
    {
        if (_items.Count == 0)
            return;
        PushUndoSnapshot();
        _items.Clear();
    }

    public bool Undo()
    {
        _pendingBatchSnapshot = null;
        _pendingBatchMutated = false;

        if (_undoStack.Count == 0)
            return false;

        _redoStack.Push(CaptureSnapshot());
        var prev = _undoStack.Pop();
        _items = prev.Items;
        CropRegion = prev.CropRegion;
        return true;
    }

    public bool Redo()
    {
        _pendingBatchSnapshot = null;
        _pendingBatchMutated = false;

        if (_redoStack.Count == 0)
            return false;

        _undoStack.Push(CaptureSnapshot());
        var next = _redoStack.Pop();
        _items = next.Items;
        CropRegion = next.CropRegion;
        return true;
    }

    /// <summary>
    /// Computes the axis-aligned bounding box of an annotation in buffer pixel coordinates.
    /// </summary>
    public static (double Left, double Top, double Right, double Bottom) GetBounds(AnnotationItem item)
    {
        if (item.Tool is AnnotationToolType.Freehand or AnnotationToolType.Highlighter && item.Points.Count > 0)
        {
            var minX = item.Points.Min(p => p.X);
            var minY = item.Points.Min(p => p.Y);
            var maxX = item.Points.Max(p => p.X);
            var maxY = item.Points.Max(p => p.Y);
            return (minX, minY, maxX, maxY);
        }

        if (item.Tool == AnnotationToolType.StepNumber)
        {
            var r = Math.Max(14.0, item.FontSize * 0.85);
            return (item.StartX - r, item.StartY - r, item.StartX + r, item.StartY + r);
        }

        if (item.Tool is AnnotationToolType.Text or AnnotationToolType.Callout)
        {
            var lines = (item.Text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var longest = Math.Max(1, lines.Max(l => l.Length));
            var padX = item.Tool == AnnotationToolType.Callout || item.TextBackgroundPill ? 16.0 : 4.0;
            var padY = item.Tool == AnnotationToolType.Callout || item.TextBackgroundPill ? 12.0 : 4.0;
            var estWidth = Math.Max(48.0, longest * item.FontSize * 0.60 + padX * 2);
            var estHeight = Math.Max(24.0, lines.Length * item.FontSize * 1.35 + padY * 2);
            if (item.Tool == AnnotationToolType.Callout)
            {
                var left = Math.Min(item.StartX, item.EndX);
                var top = Math.Min(item.StartY, item.EndY);
                var right = Math.Max(left + estWidth, Math.Max(item.StartX, item.EndX));
                var bottom = Math.Max(top + estHeight, Math.Max(item.StartY, item.EndY));
                return (left, top, right, bottom);
            }
            return (item.StartX, item.StartY, item.StartX + estWidth, item.StartY + estHeight);
        }

        return (
            Math.Min(item.StartX, item.EndX),
            Math.Min(item.StartY, item.EndY),
            Math.Max(item.StartX, item.EndX),
            Math.Max(item.StartY, item.EndY));
    }

    /// <summary>
    /// Hit-tests annotations in reverse Z-order (topmost first) for Select / Eraser tools.
    /// </summary>
    public AnnotationItem? HitTest(double x, double y, double tolerance = 10.0)
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var item = _items[i];
            if (IsPointHit(item, x, y, tolerance))
                return item;
        }
        return null;
    }

    private static bool IsPointHit(AnnotationItem item, double x, double y, double tolerance)
    {
        var pad = Math.Max(tolerance, item.StrokeThickness * 0.6);

        if (item.Tool is AnnotationToolType.Freehand or AnnotationToolType.Highlighter && item.Points.Count > 0)
        {
            if (item.Points.Count == 1)
                return Distance(x, y, item.Points[0].X, item.Points[0].Y) <= pad;

            for (var i = 0; i < item.Points.Count - 1; i++)
            {
                if (DistanceToSegment(x, y, item.Points[i].X, item.Points[i].Y, item.Points[i + 1].X, item.Points[i + 1].Y) <= pad)
                    return true;
            }
            return false;
        }

        if (item.Tool is AnnotationToolType.Line or AnnotationToolType.Arrow)
        {
            return DistanceToSegment(x, y, item.StartX, item.StartY, item.EndX, item.EndY) <= pad;
        }

        if (item.Tool == AnnotationToolType.StepNumber)
        {
            var radius = Math.Max(14.0, item.FontSize * 0.85) + pad * 0.5;
            return Distance(x, y, item.StartX, item.StartY) <= radius;
        }

        var (left, top, right, bottom) = GetBounds(item);
        return x >= left - pad && x <= right + pad && y >= top - pad && y <= bottom + pad;
    }

    private static double Distance(double x1, double y1, double x2, double y2)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double DistanceToSegment(double px, double py, double x1, double y1, double x2, double y2)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        var lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6)
            return Distance(px, py, x1, y1);

        var t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / lenSq, 0.0, 1.0);
        return Distance(px, py, x1 + t * dx, y1 + t * dy);
    }

    private void PushUndoSnapshot()
    {
        _undoStack.Push(CaptureSnapshot());
        _redoStack.Clear();
    }

    private DocumentSnapshot CaptureSnapshot() =>
        new(_items.Select(i => i.Clone()).ToList(), CropRegion);
}
