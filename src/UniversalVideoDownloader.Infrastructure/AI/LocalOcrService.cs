using System.Globalization;
using System.Text.RegularExpressions;
using ImageMagick;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.Infrastructure.AI;

/// <summary>
/// 100% offline image OCR powered by on-demand SHA-256-verified Tesseract 5.5 CLI + tessdata_fast language packs
/// executed under WindowsJobObject via ProcessRunner.
/// </summary>
public sealed partial class LocalOcrService : ILocalOcrService
{
    private static readonly HashSet<string> TesseractNativeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp"
    };

    [GeneratedRegex(@"\n{3,}", RegexOptions.Compiled)]
    private static partial Regex MultiBlankLinesRegex();

    private readonly IOptionalComponentManager _components;
    private readonly ProcessRunner _runner;
    private readonly AiExecutionGate _gate;
    private readonly IDiagnosticsLogger _logger;

    public LocalOcrService(
        IOptionalComponentManager components,
        ProcessRunner runner,
        AiExecutionGate gate,
        IDiagnosticsLogger logger)
    {
        _components = components;
        _runner = runner;
        _gate = gate;
        _logger = logger;
        LocalImageProcessingService.EnsureResourceLimitsConfigured();
    }

    public async Task<OcrResult> ExtractTextAsync(
        OcrRequest request,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!LocalImageProcessingService.IsAllowedLocalImagePath(request.InputFilePath))
            return new OcrResult(false, ErrorResourceKey: "Error_FileNotFound");

        var tesseractExe = _components.ResolveVerifiedPath(OptionalComponentIds.TesseractCli);
        if (string.IsNullOrWhiteSpace(tesseractExe))
        {
            return new OcrResult(
                false,
                MissingComponentId: OptionalComponentIds.TesseractCli,
                ErrorResourceKey: "AiComp_MissingRequired");
        }

        var normalizedLangs = NormalizeLanguages(request.Languages);
        string? tessdataDir = null;
        foreach (var lang in normalizedLangs)
        {
            var langCompId = OptionalComponentIds.ForOcrLanguage(lang);
            if (string.IsNullOrEmpty(langCompId))
                continue;

            var langPath = _components.ResolveVerifiedPath(langCompId);
            if (string.IsNullOrWhiteSpace(langPath))
            {
                return new OcrResult(
                    false,
                    MissingComponentId: langCompId,
                    ErrorResourceKey: "AiComp_MissingRequired");
            }

            tessdataDir ??= Path.GetDirectoryName(langPath);
        }

        if (string.IsNullOrWhiteSpace(tessdataDir))
        {
            return new OcrResult(
                false,
                MissingComponentId: OptionalComponentIds.OcrPor,
                ErrorResourceKey: "AiComp_MissingRequired");
        }

        using var _ = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);

        var inputFull = Path.GetFullPath(request.InputFilePath);
        string? tempPng = null;

        try
        {
            progress?.Report((15, "Preparing image"));
            var effectiveInput = inputFull;
            var ext = Path.GetExtension(inputFull);
            if (!TesseractNativeExtensions.Contains(ext))
            {
                tempPng = Path.Combine(Path.GetTempPath(), $"d2u_ocr_{Guid.NewGuid():N}.png");
                await Task.Run(() =>
                {
                    using var fs = new FileStream(inputFull, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var img = new MagickImage();
                    img.Read(fs);
                    img.AutoOrient();
                    img.Format = MagickFormat.Png;
                    using var outFs = new FileStream(tempPng, FileMode.Create, FileAccess.Write, FileShare.None);
                    img.Write(outFs);
                }, cancellationToken).ConfigureAwait(false);
                effectiveInput = tempPng;
            }

            progress?.Report((45, "Running Tesseract OCR"));
            var args = BuildTesseractArguments(effectiveInput, tessdataDir, normalizedLangs, request.PageSegmentationMode);
            var res = await _runner.RunBufferedAsync(
                tesseractExe,
                args,
                workingDirectory: Path.GetDirectoryName(tesseractExe),
                timeout: TimeSpan.FromMinutes(3),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (res.ExitCode != 0)
            {
                _logger.Error("AI.OCR", $"Tesseract failed (exit={res.ExitCode}): {res.StandardError}");
                return new OcrResult(false, ErrorResourceKey: "AiOcr_Failed", TechnicalDetails: res.StandardError);
            }

            var cleaned = NormalizeOcrText(res.StandardOutput);
            var words = string.IsNullOrWhiteSpace(cleaned)
                ? 0
                : cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

            progress?.Report((100, "Done"));
            return new OcrResult(
                Success: true,
                ExtractedText: cleaned,
                CharacterCount: cleaned.Length,
                WordCount: words);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("AI.OCR", "Unexpected OCR failure", ex);
            return new OcrResult(false, ErrorResourceKey: "AiOcr_Failed", TechnicalDetails: ex.Message);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(tempPng))
            {
                try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }
            }
        }
    }

    public static IReadOnlyList<string> NormalizeLanguages(IReadOnlyList<string>? languages)
    {
        if (languages is null || languages.Count == 0)
            return ["por", "eng"];

        var valid = new List<string>();
        foreach (var raw in languages)
        {
            var code = raw?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!string.IsNullOrEmpty(OptionalComponentIds.ForOcrLanguage(code)) && !valid.Contains(code))
                valid.Add(code);
        }

        return valid.Count > 0 ? valid : ["por"];
    }

    public static IReadOnlyList<string> BuildTesseractArguments(
        string imagePath,
        string tessdataDir,
        IReadOnlyList<string> languages,
        int pageSegmentationMode = 3)
    {
        var langs = NormalizeLanguages(languages);
        var psm = Math.Clamp(pageSegmentationMode, 0, 13);

        return
        [
            imagePath,
            "stdout",
            "--tessdata-dir", tessdataDir,
            "-l", string.Join('+', langs),
            "--oem", "1",
            "--psm", psm.ToString(CultureInfo.InvariantCulture)
        ];
    }

    public static string NormalizeOcrText(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return string.Empty;

        var normalized = rawText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\f", "\n", StringComparison.Ordinal);

        var lines = normalized.Split('\n').Select(l => l.TrimEnd());
        var joined = string.Join("\n", lines);
        joined = MultiBlankLinesRegex().Replace(joined, "\n\n").Trim();
        return joined.Replace("\n", Environment.NewLine, StringComparison.Ordinal);
    }
}
