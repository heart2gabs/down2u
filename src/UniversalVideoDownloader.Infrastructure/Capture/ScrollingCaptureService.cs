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

        try
        {
            // Place cursor safely inside target scroll area before auto-scrolling
            if (request.AutoScroll)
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

            for (var i = 1; i < maxFrames; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (request.AutoScroll)
                {
                    NativeCaptureInterop.TrySendMouseWheelScroll(notches);
                }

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

            progress?.Report(new ScrollingCaptureProgress(frames.Count, estHeight, "Stitching..."));
            var stitched = await Task.Run(() => StitchFrames(frames, maxTotalHeight), cancellationToken).ConfigureAwait(false);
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
                var partial = StitchFrames(frames, maxTotalHeight);
                return new ScrollingCaptureResult(
                    Success: true,
                    Image: partial,
                    FramesStitched: frames.Count,
                    WasCancelled: true);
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
    public CaptureImageBuffer StitchFrames(IReadOnlyList<CaptureImageBuffer> frames, int maxTotalHeightPx = 16384)
    {
        if (frames is null || frames.Count == 0)
            throw new ArgumentException("At least one frame is required for stitching.", nameof(frames));

        if (frames.Count == 1)
            return frames[0];

        var width = frames[0].Width;
        var stride = width * 4;
        var safeMaxH = Math.Clamp(maxTotalHeightPx, frames[0].Height, 16384);

        // Accumulate rows into a list of (Frame, StartRow, RowCount) segments so we allocate the final buffer once
        var segments = new List<(CaptureImageBuffer Frame, int StartRow, int RowCount)>
        {
            (frames[0], 0, Math.Min(frames[0].Height, safeMaxH))
        };
        var totalHeight = segments[0].RowCount;
        var prev = frames[0];

        for (var i = 1; i < frames.Count && totalHeight < safeMaxH; i++)
        {
            var curr = frames[i];
            if (curr.Width != width || curr.Height < 16)
                continue;

            var overlap = FindVerticalOverlap(prev, curr);
            if (overlap >= curr.Height - 2)
                continue; // Duplicate / unmoved frame

            var appendStartRow = Math.Clamp(overlap, 0, curr.Height - 1);
            var availableRows = curr.Height - appendStartRow;
            var takeRows = Math.Min(availableRows, safeMaxH - totalHeight);
            if (takeRows <= 0)
                break;

            segments.Add((curr, appendStartRow, takeRows));
            totalHeight += takeRows;
            prev = curr;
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
    /// Finds the number of overlapping rows between the bottom of <paramref name="previous"/>
    /// and the top of <paramref name="current"/> using multi-band luminance MAD matching.
    /// </summary>
    public static int FindVerticalOverlap(CaptureImageBuffer previous, CaptureImageBuffer current)
    {
        var w = previous.Width;
        if (w != current.Width || previous.Height < 24 || current.Height < 24)
            return 0;

        // Ignore right 24px (scrollbar) and left 8px (window border) when width allows
        var marginLeft = w > 64 ? 8 : 0;
        var marginRight = w > 96 ? 24 : 0;
        var xEnd = Math.Max(marginLeft + 1, w - marginRight);
        var xStep = Math.Max(1, (xEnd - marginLeft) / 64);

        var bandHeight = Math.Clamp(Math.Min(previous.Height, current.Height) / 6, 12, 48);
        // Probe near the bottom of previous frame (skipping bottom 8px in case of subtle sticky footer)
        var bottomOffset = Math.Min(8, Math.Max(0, previous.Height - bandHeight - 1));
        var prevBandTop = previous.Height - bandHeight - bottomOffset;

        var bestOverlap = 0;
        var bestMad = double.MaxValue;
        var maxSearchTop = Math.Min(current.Height - bandHeight, previous.Height - bandHeight);

        for (var currTop = 0; currTop <= maxSearchTop; currTop++)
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
        return bestMad <= 6.5 ? Math.Clamp(bestOverlap, 0, current.Height) : 0;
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
