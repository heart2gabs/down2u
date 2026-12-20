using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Infrastructure.Capture;

/// <summary>
/// Incremental scrolling screen capture with strip-alignment overlap detection and
/// safety height bounds, producing a seamless stitched buffer ready for user review and crop.
/// </summary>
public sealed class ScrollingCaptureService : IScrollingCaptureService
{
    private readonly IScreenCaptureService _screenCapture;
    private readonly IDiagnosticsLogger _logger;

    public ScrollingCaptureService(IScreenCaptureService screenCapture, IDiagnosticsLogger logger)
    {
        _screenCapture = screenCapture;
        _logger = logger;
    }

    public async Task<ScrollingCaptureResult> CaptureScrollingAsync(
        ScrollingCaptureRequest request,
        IProgress<ScrollingCaptureProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var region = request.Region.Normalize();
        if (region.Width < 32 || region.Height < 32)
            return new ScrollingCaptureResult(false, ErrorResourceKey: "Capture_ErrorInvalidRegion");

        var maxFrames = Math.Clamp(request.MaxFrames, 2, 60);
        var maxTotalHeight = Math.Clamp(request.MaxTotalHeightPx, region.Height, 16384);
        var stepDelayMs = Math.Clamp(request.StepDelayMs, 120, 1500);
        var notches = Math.Clamp(request.ScrollWheelNotches, 1, 12);

        var frames = new List<CaptureImageBuffer>();
        var reachedLimit = false;

        var isManualAssisted = request.CaptureMode == ScrollingCaptureMode.ManualAssisted || !request.AutoScroll;

        try
        {
            // Place cursor safely inside target scroll area before auto-scrolling
            if (!isManualAssisted)
            {
                NativeCaptureInterop.SetCursorPos(region.X + region.Width / 2, region.Y + region.Height / 2);
                await Task.Delay(120, cancellationToken).ConfigureAwait(false);
            }

            var first = await _screenCapture.CaptureRegionAsync(region, cancellationToken).ConfigureAwait(false);
            if (!first.Success || first.Image is null)
                return new ScrollingCaptureResult(false, ErrorResourceKey: first.ErrorResourceKey ?? "Capture_ErrorCaptureFailed");

            frames.Add(first.Image);
            var estHeight = first.Image.Height;
            progress?.Report(new ScrollingCaptureProgress(frames.Count, estHeight, "Capturing..."));

            var identicalStreak = 0;

            if (isManualAssisted)
            {
                var pollMs = Math.Clamp(stepDelayMs, 140, 350);
                while (frames.Count < maxFrames && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(pollMs, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();

                    var next = await _screenCapture.CaptureRegionAsync(region, cancellationToken).ConfigureAwait(false);
                    if (!next.Success || next.Image is null)
                        continue;

                    if (AreFramesVirtuallyIdentical(frames[^1], next.Image))
                        continue;

                    frames.Add(next.Image);
                    estHeight += Math.Max(1, next.Image.Height / 2);
                    progress?.Report(new ScrollingCaptureProgress(frames.Count, Math.Min(estHeight, maxTotalHeight), "Capturing..."));

                    if (estHeight >= maxTotalHeight)
                    {
                        reachedLimit = true;
                        break;
                    }
                }
            }
            else
            {
                for (var i = 1; i < maxFrames; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    NativeCaptureInterop.TrySendMouseWheelScroll(notches);

                    await Task.Delay(stepDelayMs, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();

                    var next = await _screenCapture.CaptureRegionAsync(region, cancellationToken).ConfigureAwait(false);
                    if (!next.Success || next.Image is null)
                        break;

                    if (AreFramesVirtuallyIdentical(frames[^1], next.Image))
                    {
                        identicalStreak++;
                        if (identicalStreak >= 2)
                            break; // Reached bottom of scrollable container
                        continue;
                    }

                    identicalStreak = 0;
                    frames.Add(next.Image);
                    estHeight += Math.Max(1, next.Image.Height / 2);
                    progress?.Report(new ScrollingCaptureProgress(frames.Count, Math.Min(estHeight, maxTotalHeight), "Capturing..."));

                    if (estHeight >= maxTotalHeight)
                    {
                        reachedLimit = true;
                        break;
                    }
                }
            }

            progress?.Report(new ScrollingCaptureProgress(frames.Count, estHeight, "Stitching..."));
            var stitched = await Task.Run(() => StitchFrames(frames, maxTotalHeight, request.SuppressStickyRegions), cancellationToken).ConfigureAwait(false);
            if (stitched.Height >= maxTotalHeight)
                reachedLimit = true;

            return new ScrollingCaptureResult(
                Success: true,
                Image: stitched,
                FramesStitched: frames.Count,
                ReachedMaxHeightLimit: reachedLimit);
        }
        catch (OperationCanceledException)
        {
            if (frames.Count >= 1)
            {
                var partial = StitchFrames(frames, maxTotalHeight, request.SuppressStickyRegions);
                return new ScrollingCaptureResult(
                    Success: true,
                    Image: partial,
                    FramesStitched: frames.Count,
                    WasCancelled: !isManualAssisted);
            }
            return new ScrollingCaptureResult(false, WasCancelled: true);
        }
        catch (Exception ex)
        {
            _logger.Error("Capture.Scroll", "Scrolling capture failed", ex);
            return new ScrollingCaptureResult(false, ErrorResourceKey: "Capture_ErrorCaptureFailed", TechnicalDetails: ex.Message);
        }
    }

    /// <summary>
    /// Stitches sequential same-width BGRA frames vertically using strip-correlation overlap matching,
    /// ignoring outer scrollbar columns and clamping safely at <paramref name="maxTotalHeightPx"/>.
    /// </summary>
    public CaptureImageBuffer StitchFrames(IReadOnlyList<CaptureImageBuffer> frames, int maxTotalHeightPx = 16384, bool suppressStickyRegions = true)
    {
        if (frames is null || frames.Count == 0)
            throw new ArgumentException("At least one frame is required for stitching.", nameof(frames));

        if (frames.Count == 1)
            return frames[0];

        var width = frames[0].Width;
        var stride = width * 4;
        var safeMaxH = Math.Clamp(maxTotalHeightPx, frames[0].Height, 16384);

        var (stickyTop, stickyBottom) = suppressStickyRegions
            ? DetectStickyHeaderFooter(frames)
            : (0, 0);

        // Accumulate rows into a list of (Frame, StartRow, RowCount) segments so we allocate the final buffer once
        var firstContentEnd = Math.Max(1, frames[0].Height - stickyBottom);
        var segments = new List<(CaptureImageBuffer Frame, int StartRow, int RowCount)>
        {
            (frames[0], 0, Math.Min(firstContentEnd, safeMaxH))
        };
        var totalHeight = segments[0].RowCount;
        var prev = frames[0];
        var lastUsedFrame = frames[0];

        for (var i = 1; i < frames.Count && totalHeight < safeMaxH; i++)
        {
            var curr = frames[i];
            if (curr.Width != width || curr.Height < 16)
                continue;

            var usableEnd = Math.Max(stickyTop + 1, curr.Height - stickyBottom);
            var overlap = FindVerticalOverlap(prev, curr, stickyTop, stickyBottom);
            if (overlap >= usableEnd - 2)
                continue; // Duplicate / unmoved frame

            var appendStartRow = Math.Clamp(Math.Max(stickyTop, overlap), 0, usableEnd - 1);
            var availableRows = usableEnd - appendStartRow;
            var takeRows = Math.Min(availableRows, safeMaxH - totalHeight);
            if (takeRows <= 0)
                break;

            segments.Add((curr, appendStartRow, takeRows));
            totalHeight += takeRows;
            prev = curr;
            lastUsedFrame = curr;
        }

        // Re-append sticky footer once at the very bottom
        if (stickyBottom > 0 && totalHeight < safeMaxH && lastUsedFrame.Height >= stickyBottom)
        {
            var takeFooter = Math.Min(stickyBottom, safeMaxH - totalHeight);
            if (takeFooter > 0)
            {
                segments.Add((lastUsedFrame, lastUsedFrame.Height - stickyBottom, takeFooter));
                totalHeight += takeFooter;
            }
        }

        var output = new byte[stride * totalHeight];
        var dstY = 0;
        foreach (var (frame, startRow, rowCount) in segments)
        {
            Buffer.BlockCopy(frame.BgraPixels, startRow * stride, output, dstY * stride, rowCount * stride);
            dstY += rowCount;
        }

        return new CaptureImageBuffer
        {
            Width = width,
            Height = totalHeight,
            Stride = stride,
            BgraPixels = output,
            ScreenRegion = new CaptureRegion(frames[0].ScreenRegion.X, frames[0].ScreenRegion.Y, width, totalHeight),
            BackendUsed = frames[0].BackendUsed
        };
    }

    /// <summary>
    /// Detects persistent fixed/sticky top navbars and bottom toolbars across consecutive scrolled frames
    /// so they are kept once (top and bottom) instead of duplicated on every stitched page.
    /// </summary>
    public static (int StickyTop, int StickyBottom) DetectStickyHeaderFooter(IReadOnlyList<CaptureImageBuffer> frames)
    {
        if (frames is null || frames.Count < 2)
            return (0, 0);

        var baseW = frames[0].Width;
        var baseH = frames[0].Height;
        if (baseH < 64)
            return (0, 0);

        var maxTop = (int)(baseH * 0.35);
        var maxBottom = (int)(baseH * 0.25);
        var marginLeft = baseW > 64 ? 8 : 0;
        var marginRight = baseW > 96 ? 24 : 0;
        var xEnd = Math.Max(marginLeft + 1, baseW - marginRight);
        var xStep = Math.Max(1, (xEnd - marginLeft) / 48);

        var stickyTop = maxTop;
        var stickyBottom = maxBottom;
        var pairsChecked = 0;

        for (var i = 0; i < frames.Count - 1 && pairsChecked < 5; i++)
        {
            var a = frames[i];
            var b = frames[i + 1];
            if (a.Width != baseW || b.Width != baseW || a.Height != baseH || b.Height != baseH)
                continue;
            if (AreFramesVirtuallyIdentical(a, b))
                continue;

            pairsChecked++;

            var pairTop = 0;
            while (pairTop < stickyTop && AreRowsNearlyIdentical(a, b, pairTop, marginLeft, xEnd, xStep))
                pairTop++;
            stickyTop = Math.Min(stickyTop, pairTop);

            var pairBottom = 0;
            while (pairBottom < stickyBottom && AreRowsNearlyIdentical(a, b, baseH - 1 - pairBottom, marginLeft, xEnd, xStep))
                pairBottom++;
            stickyBottom = Math.Min(stickyBottom, pairBottom);
        }

        if (pairsChecked == 0)
            return (0, 0);

        // Require at least 8px of genuinely sticky region to avoid stripping single-line window chrome
        if (stickyTop < 8) stickyTop = 0;
        if (stickyBottom < 8) stickyBottom = 0;
        if (stickyTop + stickyBottom >= baseH * 0.65)
            return (0, 0);

        return (stickyTop, stickyBottom);
    }

    private static bool AreRowsNearlyIdentical(CaptureImageBuffer a, CaptureImageBuffer b, int row, int xStart, int xEnd, int xStep)
    {
        var rowA = row * a.Stride;
        var rowB = row * b.Stride;
        long diff = 0;
        long count = 0;
        for (var x = xStart; x < xEnd; x += xStep)
        {
            var oa = rowA + x * 4;
            var ob = rowB + x * 4;
            diff += Math.Abs(a.BgraPixels[oa] - b.BgraPixels[ob]) +
                    Math.Abs(a.BgraPixels[oa + 1] - b.BgraPixels[ob + 1]) +
                    Math.Abs(a.BgraPixels[oa + 2] - b.BgraPixels[ob + 2]);
            count += 3;
        }
        return count > 0 && (double)diff / count <= 2.2;
    }

    /// <summary>
    /// Finds the number of overlapping rows between the bottom of <paramref name="previous"/>
    /// and the top of <paramref name="current"/> using multi-band luminance MAD matching.
    /// </summary>
    public static int FindVerticalOverlap(CaptureImageBuffer previous, CaptureImageBuffer current) =>
        FindVerticalOverlap(previous, current, stickyTop: 0, stickyBottom: 0);

    public static int FindVerticalOverlap(
        CaptureImageBuffer previous,
        CaptureImageBuffer current,
        int stickyTop,
        int stickyBottom)
    {
        var w = previous.Width;
        var prevUsableH = previous.Height - stickyTop - stickyBottom;
        var currUsableH = current.Height - stickyTop - stickyBottom;
        if (w != current.Width || prevUsableH < 24 || currUsableH < 24)
            return stickyTop;

        // Ignore right 24px (scrollbar) and left 8px (window border) when width allows
        var marginLeft = w > 64 ? 8 : 0;
        var marginRight = w > 96 ? 24 : 0;
        var xEnd = Math.Max(marginLeft + 1, w - marginRight);
        var xStep = Math.Max(1, (xEnd - marginLeft) / 64);

        var bandHeight = Math.Clamp(Math.Min(prevUsableH, currUsableH) / 6, 12, 48);
        var bottomOffset = stickyBottom > 0
            ? 0
            : Math.Min(8, Math.Max(0, prevUsableH - bandHeight - 1));
        var prevBandTop = previous.Height - stickyBottom - bandHeight - bottomOffset;

        var bestOverlap = stickyTop;
        var bestMad = double.MaxValue;
        var maxSearchTop = current.Height - stickyBottom - bandHeight;

        for (var currTop = stickyTop; currTop <= maxSearchTop; currTop++)
        {
            var mad = ComputeBandMad(
                previous.BgraPixels, previous.Stride, prevBandTop,
                current.BgraPixels, current.Stride, currTop,
                bandHeight, marginLeft, xEnd, xStep,
                earlyAbortThreshold: bestMad);

            if (mad < bestMad)
            {
                bestMad = mad;
                bestOverlap = currTop + bandHeight + bottomOffset;
            }
        }

        // Accept overlap only if band alignment error is genuinely low (<= 6.5 / 255 average luminance delta)
        return bestMad <= 6.5 ? Math.Clamp(bestOverlap, stickyTop, current.Height - stickyBottom) : stickyTop;
    }

    private static bool AreFramesVirtuallyIdentical(CaptureImageBuffer a, CaptureImageBuffer b)
    {
        if (a.Width != b.Width || a.Height != b.Height)
            return false;

        var marginRight = a.Width > 96 ? 24 : 0;
        var xEnd = Math.Max(1, a.Width - marginRight);
        var xStep = Math.Max(1, xEnd / 48);
        var yStep = Math.Max(1, a.Height / 48);

        long diffSum = 0;
        long samples = 0;

        for (var y = 0; y < a.Height; y += yStep)
        {
            var rowOff = y * a.Stride;
            for (var x = 0; x < xEnd; x += xStep)
            {
                var off = rowOff + x * 4;
                diffSum += Math.Abs(a.BgraPixels[off] - b.BgraPixels[off]) +
                           Math.Abs(a.BgraPixels[off + 1] - b.BgraPixels[off + 1]) +
                           Math.Abs(a.BgraPixels[off + 2] - b.BgraPixels[off + 2]);
                samples += 3;
            }
        }

        return samples > 0 && (double)diffSum / samples < 1.5;
    }

    private static double ComputeBandMad(
        byte[] prevBytes,
        int prevStride,
        int prevTop,
        byte[] currBytes,
        int currStride,
        int currTop,
        int bandHeight,
        int xStart,
        int xEnd,
        int xStep,
        double earlyAbortThreshold)
    {
        long totalDiff = 0;
        long samples = 0;
        var yStep = bandHeight > 24 ? 2 : 1;

        for (var dy = 0; dy < bandHeight; dy += yStep)
        {
            var pRow = (prevTop + dy) * prevStride;
            var cRow = (currTop + dy) * currStride;
            for (var x = xStart; x < xEnd; x += xStep)
            {
                var po = pRow + x * 4;
                var co = cRow + x * 4;
                var lumP = (prevBytes[po + 2] * 3 + prevBytes[po + 1] * 6 + prevBytes[po]) / 10;
                var lumC = (currBytes[co + 2] * 3 + currBytes[co + 1] * 6 + currBytes[co]) / 10;
                totalDiff += Math.Abs(lumP - lumC);
                samples++;
            }

            if (samples > 32 && (double)totalDiff / samples > earlyAbortThreshold + 2.0)
                return double.MaxValue;
        }

        return samples > 0 ? (double)totalDiff / samples : double.MaxValue;
    }
}
