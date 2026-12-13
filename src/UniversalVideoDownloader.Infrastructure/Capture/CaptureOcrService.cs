using ImageMagick;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Infrastructure.Capture;

/// <summary>
/// Instant on-screen OCR bridge that reuses the v2.4 <see cref="ILocalOcrService"/>
/// (<c>Tesseract 5.5</c> + <c>tessdata_fast</c> managed via <see cref="IOptionalComponentManager"/>)
/// with zero engine duplication and deterministic temp-file cleanup.
/// </summary>
public sealed class CaptureOcrService : ICaptureOcrService
{
    private readonly ILocalOcrService _localOcr;

    public CaptureOcrService(ILocalOcrService localOcr)
    {
        _localOcr = localOcr;
    }

    public async Task<OcrResult> ExtractTextFromBufferAsync(
        CaptureImageBuffer buffer,
        IReadOnlyList<string>? languages = null,
        CancellationToken cancellationToken = default)
    {
        if (buffer is null || buffer.Width <= 0 || buffer.Height <= 0 || buffer.BgraPixels.Length == 0)
            return new OcrResult(false, ErrorResourceKey: "Capture_ErrorInvalidRegion");

        var tempPng = Path.Combine(Path.GetTempPath(), $"d2u_cap_ocr_{Guid.NewGuid():N}.png");
        try
        {
            await Task.Run(() =>
            {
                using var img = AnnotationRenderer.CreateMagickImageFromBgra(buffer);
                img.Format = MagickFormat.Png;
                img.Write(tempPng);
            }, cancellationToken).ConfigureAwait(false);

            var effectiveLangs = languages is { Count: > 0 } ? languages : ["por", "eng"];
            return await _localOcr.ExtractTextAsync(
                new OcrRequest
                {
                    InputFilePath = tempPng,
                    Languages = effectiveLangs,
                    PageSegmentationMode = 3
                },
                progress: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }
        }
    }
}
