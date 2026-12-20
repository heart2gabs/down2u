using System.Runtime.InteropServices.WindowsRuntime;
using ImageMagick;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using OcrResult = UniversalVideoDownloader.Core.Models.OcrResult;

namespace UniversalVideoDownloader.Infrastructure.Capture;

/// <summary>
/// Instant on-screen OCR + QR Code bridge. Prefers zero-download native Windows 10/11 OCR
/// (<see cref="OcrEngine"/>) with automatic fallback to local Tesseract (<see cref="ILocalOcrService"/>),
/// plus offline QR code decoding and clickable URL detection.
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
        CancellationToken cancellationToken = default,
        CaptureOcrEngineMode engineMode = CaptureOcrEngineMode.Auto)
    {
        if (buffer is null || buffer.Width <= 0 || buffer.Height <= 0 || buffer.BgraPixels.Length == 0)
            return new OcrResult(false, ErrorResourceKey: "Capture_ErrorInvalidRegion");

        var effectiveLangs = languages is { Count: > 0 } ? languages : ["por", "eng"];

        // Fast offline QR code scan in parallel / upfront
        string? detectedQr = null;
        try
        {
            detectedQr = await Task.Run(() => QrCodeDecoder.TryDecode(buffer), cancellationToken).ConfigureAwait(false);
        }
        catch { }

        OcrResult? winResult = null;
        OcrResult? result = null;

        if (engineMode is CaptureOcrEngineMode.Auto or CaptureOcrEngineMode.WindowsNative)
        {
            winResult = await TryWindowsNativeOcrAsync(buffer, effectiveLangs, cancellationToken).ConfigureAwait(false);
            result = winResult;
        }

        var winFoundText = winResult is { Success: true } && !string.IsNullOrWhiteSpace(winResult.ExtractedText);
        if (engineMode == CaptureOcrEngineMode.Tesseract ||
            (engineMode == CaptureOcrEngineMode.Auto && !winFoundText))
        {
            var tessResult = await RunTesseractOcrAsync(buffer, effectiveLangs, cancellationToken).ConfigureAwait(false);
            if (tessResult.Success || winResult is null || !winResult.Success || engineMode == CaptureOcrEngineMode.Tesseract)
            {
                result = tessResult;
            }
        }

        if (result is null)
        {
            result = new OcrResult(false, ErrorResourceKey: "Capture_OcrNoTextFound", EngineUsed: "Windows OCR");
        }

        var extractedText = result.ExtractedText?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(extractedText) && !string.IsNullOrWhiteSpace(detectedQr))
        {
            var qrUrls = OcrTextHelper.ExtractUrls(detectedQr);
            return new OcrResult(
                Success: true,
                ExtractedText: detectedQr,
                WordCount: detectedQr.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Length,
                CharacterCount: detectedQr.Length,
                DetectedQrPayload: detectedQr,
                DetectedUrls: qrUrls,
                EngineUsed: "QR Code");
        }

        var urls = OcrTextHelper.ExtractUrls(extractedText);
        if (!string.IsNullOrWhiteSpace(detectedQr))
        {
            var qrUrls = OcrTextHelper.ExtractUrls(detectedQr);
            if (qrUrls.Count > 0)
            {
                urls = qrUrls.Concat(urls).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        return result with
        {
            DetectedQrPayload = detectedQr,
            DetectedUrls = urls
        };
    }

    private static async Task<OcrResult?> TryWindowsNativeOcrAsync(
        CaptureImageBuffer buffer,
        IReadOnlyList<string> preferredLangs,
        CancellationToken cancellationToken)
    {
        try
        {
            var available = OcrEngine.AvailableRecognizerLanguages;
            if (available is null || available.Count == 0)
                return null;

            OcrEngine? engine = null;
            foreach (var code in preferredLangs)
            {
                var prefix = MapToBcp47Prefix(code);
                var matched = available.FirstOrDefault(l =>
                    l.LanguageTag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    engine = OcrEngine.TryCreateFromLanguage(matched);
                    if (engine is not null)
                        break;
                }
            }

            engine ??= OcrEngine.TryCreateFromUserProfileLanguages();
            engine ??= OcrEngine.TryCreateFromLanguage(available[0]);
            if (engine is null)
                return null;

            // Upscale very small crops (< 64px height) slightly for noticeably better native OCR accuracy
            var ocrBuffer = buffer;
            if (buffer.Height < 64 && buffer.Width < 1600)
            {
                ocrBuffer = await Task.Run(() => UpscaleBuffer2x(buffer), cancellationToken).ConfigureAwait(false);
            }

            var ibuf = ocrBuffer.BgraPixels.AsBuffer(0, ocrBuffer.Stride * ocrBuffer.Height);
            using var softBmp = SoftwareBitmap.CreateCopyFromBuffer(
                ibuf,
                BitmapPixelFormat.Bgra8,
                ocrBuffer.Width,
                ocrBuffer.Height,
                BitmapAlphaMode.Premultiplied);

            var ocrRes = await engine.RecognizeAsync(softBmp).AsTask(cancellationToken).ConfigureAwait(false);
            var lines = ocrRes.Lines
                .Select(l => l.Text?.Trim())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
            var text = string.Join(Environment.NewLine, lines);

            if (string.IsNullOrWhiteSpace(text))
            {
                return new OcrResult(
                    Success: true,
                    ExtractedText: string.Empty,
                    WordCount: 0,
                    CharacterCount: 0,
                    EngineUsed: $"Windows OCR ({engine.RecognizerLanguage.LanguageTag})");
            }

            var wordCount = text.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Length;
            return new OcrResult(
                Success: true,
                ExtractedText: text,
                WordCount: wordCount,
                CharacterCount: text.Length,
                EngineUsed: $"Windows OCR ({engine.RecognizerLanguage.LanguageTag})");
        }
        catch
        {
            return null;
        }
    }

    private async Task<OcrResult> RunTesseractOcrAsync(
        CaptureImageBuffer buffer,
        IReadOnlyList<string> effectiveLangs,
        CancellationToken cancellationToken)
    {
        var tempPng = Path.Combine(Path.GetTempPath(), $"d2u_cap_ocr_{Guid.NewGuid():N}.png");
        try
        {
            await Task.Run(() =>
            {
                using var img = AnnotationRenderer.CreateMagickImageFromBgra(buffer);
                img.Format = MagickFormat.Png;
                img.Write(tempPng);
            }, cancellationToken).ConfigureAwait(false);

            var res = await _localOcr.ExtractTextAsync(
                new OcrRequest
                {
                    InputFilePath = tempPng,
                    Languages = effectiveLangs,
                    PageSegmentationMode = 3
                },
                progress: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return res with { EngineUsed = "Tesseract" };
        }
        finally
        {
            try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }
        }
    }

    private static string MapToBcp47Prefix(string langCode) => langCode.Trim().ToLowerInvariant() switch
    {
        "por" or "pt" or "pt-br" or "pt-pt" => "pt",
        "eng" or "en" or "en-us" or "en-gb" => "en",
        "spa" or "es" or "es-es" or "es-mx" => "es",
        "fra" or "fr" => "fr",
        "deu" or "de" => "de",
        "ita" or "it" => "it",
        "jpn" or "ja" => "ja",
        _ => langCode.Trim()
    };

    private static CaptureImageBuffer UpscaleBuffer2x(CaptureImageBuffer src)
    {
        using var img = AnnotationRenderer.CreateMagickImageFromBgra(src);
        img.FilterType = FilterType.Lanczos;
        img.Resize((uint)(src.Width * 2), (uint)(src.Height * 2));
        return AnnotationRenderer.ExtractBgraBuffer(img, new CaptureRegion(0, 0, (int)img.Width, (int)img.Height), src.BackendUsed);
    }
}
