using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Centralized privacy and eligibility rules for capture OCR and history persistence,
/// ensuring main save, floating preview save, and pinned window save all enforce the exact same policy.
/// </summary>
public static class CapturePrivacyPolicy
{
    public static bool HasSensitiveRedactions(
        bool explicitlyFlaggedSensitive,
        IReadOnlyList<AnnotationItem>? annotations) =>
        explicitlyFlaggedSensitive || (annotations?.Any(a => a.IsRedactionTool) ?? false);

    public static bool HasVisualEdits(CaptureExportRequest? request) =>
        request is not null &&
        ((request.CropRegion is { IsEmpty: false }) ||
         (request.Annotations is { Count: > 0 }) ||
         request.BeautifulPreset is not null);

    public static bool ShouldRecordInHistory(
        CaptureSettings? settings,
        bool hasSensitiveRedactions)
    {
        if (settings is null || !settings.RecordCapturesInHistory)
            return false;

        if (settings.ExcludeRedactedCapturesFromHistory && hasSensitiveRedactions)
            return false;

        return true;
    }

    public static bool ShouldAutoIndexOcr(
        CaptureSettings? settings,
        bool hasSensitiveRedactions,
        bool isOcrComponentReady) =>
        isOcrComponentReady &&
        settings is not null &&
        settings.AutoIndexCaptureOcr &&
        ShouldRecordInHistory(settings, hasSensitiveRedactions);
}
