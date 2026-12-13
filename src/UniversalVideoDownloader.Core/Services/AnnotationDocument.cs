using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Manages editable vector and privacy annotations with complete Undo/Redo history,
/// non-destructive crop bounds, step-number auto-increment, hit-testing, and mutation helpers.
/// </summary>
public sealed class AnnotationDocument
{
    private sealed record DocumentSnapshot(List<AnnotationItem> Items, CaptureRegion? CropRegion);

    private readonly Stack<DocumentSnapshot> _undoStack = new();
    private readonly Stack<DocumentSnapshot> _redoStack = new();
    private List<AnnotationItem> _items = [];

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

    public void Add(AnnotationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        PushUndoSnapshot();
        var clone = item.Clone();
        if (clone.Tool == AnnotationToolType.StepNumber && clone.StepNumber <= 0)
            clone.StepNumber = NextStepNumber;
        _items.Add(clone);
    }

    public bool Update(string itemId, Action<AnnotationItem> mutate)
    {
        var idx = _items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (idx < 0)
            return false;

        PushUndoSnapshot();
        var copy = _items[idx].Clone();
        mutate(copy);
        _items[idx] = copy;
        return true;
    }

    public bool Move(string itemId, double deltaX, double deltaY)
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
        if (_redoStack.Count == 0)
            return false;

        _undoStack.Push(CaptureSnapshot());
        var next = _redoStack.Pop();
        _items = next.Items;
        CropRegion = next.CropRegion;
        return true;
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

        if (item.Tool == AnnotationToolType.Text)
        {
            var estWidth = Math.Max(40.0, (item.Text?.Length ?? 0) * item.FontSize * 0.62);
            var estHeight = Math.Max(22.0, item.FontSize * 1.45);
            return x >= item.StartX - pad && x <= item.StartX + estWidth + pad &&
                   y >= item.StartY - pad && y <= item.StartY + estHeight + pad;
        }

        var left = Math.Min(item.StartX, item.EndX);
        var top = Math.Min(item.StartY, item.EndY);
        var right = Math.Max(item.StartX, item.EndX);
        var bottom = Math.Max(item.StartY, item.EndY);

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
