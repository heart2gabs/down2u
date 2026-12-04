using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.Extractors;

public sealed class MediaExtractionException : Exception
{
    public DownloadErrorKind ErrorKind { get; }
    public string ResourceKey { get; }
    public string TechnicalDetails { get; }

    public MediaExtractionException(ClassifiedError error, string? message = null)
        : base(message ?? error.ResourceKey)
    {
        ErrorKind = error.Kind;
        ResourceKey = error.ResourceKey;
        TechnicalDetails = error.SanitizedTechnicalDetails;
    }

    public MediaExtractionException(DownloadErrorKind kind, string resourceKey, string technicalDetails)
        : base(resourceKey)
    {
        ErrorKind = kind;
        ResourceKey = resourceKey;
        TechnicalDetails = ErrorClassifier.SanitizeTechnicalDetails(technicalDetails);
    }
}
