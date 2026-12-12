using ImageMagick;
using TagLib;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using File = System.IO.File;

namespace UniversalVideoDownloader.Infrastructure.Media;

/// <summary>
/// Offline structured audio metadata service powered by TagLibSharp (v2.3.0, LGPL-2.1-only dynamic link).
/// Reads and writes ID3v2 / Vorbis / FLAC / MP4-ALAC / WAV / AIFF / WMA tags and FrontCover artwork safely,
/// normalizing WebP/AVIF cover images to JPEG for maximum player compatibility and gracefully ignoring
/// unsupported fields on legacy formats without ever failing a download.
/// </summary>
public sealed class AudioMetadataService : IAudioMetadataService
{
    private const long MaxTaggableFileBytes = 2L * 1024 * 1024 * 1024; // 2 GB safety cap
    private const uint MaxCoverDimension = 1200;

    private static readonly HashSet<string> TaggableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".ogg", ".opus", ".m4a", ".mp4", ".aac", ".alac", ".wav", ".aiff", ".aif", ".wma"
    };

    private static readonly HashSet<string> CoverArtSupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".ogg", ".opus", ".m4a", ".mp4", ".alac", ".aiff", ".aif", ".wma"
    };

    private readonly IDiagnosticsLogger _logger;

    public AudioMetadataService(IDiagnosticsLogger logger)
    {
        _logger = logger;
    }

    public bool SupportsTagging(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && TaggableExtensions.Contains(ext);
    }

    public bool SupportsCoverArt(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && CoverArtSupportedExtensions.Contains(ext);
    }

    public AudioTagMetadata? ReadTags(string filePath)
    {
        if (!TryValidateAudioPath(filePath, out var fullPath))
            return null;

        try
        {
            using var tagFile = TagLib.File.Create(fullPath);
            var tag = tagFile.Tag;
            if (tag is null)
                return null;

            var artist = tag.Performers is { Length: > 0 }
                ? string.Join(", ", tag.Performers.Where(p => !string.IsNullOrWhiteSpace(p)))
                : tag.FirstAlbumArtist;

            var genre = tag.Genres is { Length: > 0 }
                ? string.Join(", ", tag.Genres.Where(g => !string.IsNullOrWhiteSpace(g)))
                : null;

            IPicture? frontCover = tag.Pictures?.FirstOrDefault(p => p.Type == PictureType.FrontCover)
                                   ?? tag.Pictures?.FirstOrDefault();

            return new AudioTagMetadata
            {
                Title = NullIfEmpty(tag.Title),
                Artist = NullIfEmpty(artist),
                Album = NullIfEmpty(tag.Album),
                Year = tag.Year > 0 ? (int)tag.Year : null,
                TrackNumber = tag.Track > 0 ? (int)tag.Track : null,
                TrackCount = tag.TrackCount > 0 ? (int)tag.TrackCount : null,
                Genre = NullIfEmpty(genre),
                Comment = NullIfEmpty(tag.Comment),
                CoverArtBytes = frontCover?.Data?.Data is { Length: > 0 } bytes ? bytes : null,
                CoverArtMimeType = NullIfEmpty(frontCover?.MimeType)
            };
        }
        catch (Exception ex) when (ex is CorruptFileException or UnsupportedFormatException or IOException or UnauthorizedAccessException)
        {
            _logger.Warn("AudioMetadata", $"Could not read tags from '{Path.GetFileName(fullPath)}': {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warn("AudioMetadata", $"Unexpected error reading tags from '{Path.GetFileName(fullPath)}': {ex.Message}");
            return null;
        }
    }

    public bool WriteTags(string filePath, AudioTagMetadata metadata, bool preserveExisting = true)
    {
        if (metadata is null || !TryValidateAudioPath(filePath, out var fullPath))
            return false;

        try
        {
            using var tagFile = TagLib.File.Create(fullPath);
            var tag = tagFile.Tag;
            if (tag is null)
                return false;

            var modified = false;

            if (!string.IsNullOrWhiteSpace(metadata.Title) &&
                (!preserveExisting || string.IsNullOrWhiteSpace(tag.Title)))
            {
                tag.Title = metadata.Title.Trim();
                modified = true;
            }

            if (!string.IsNullOrWhiteSpace(metadata.Artist) &&
                (!preserveExisting || tag.Performers is null || tag.Performers.Length == 0 || string.IsNullOrWhiteSpace(tag.Performers[0])))
            {
                var artist = metadata.Artist.Trim();
                tag.Performers = [artist];
                if (!preserveExisting || tag.AlbumArtists is null || tag.AlbumArtists.Length == 0)
                    tag.AlbumArtists = [artist];
                modified = true;
            }

            if (!string.IsNullOrWhiteSpace(metadata.Album) &&
                (!preserveExisting || string.IsNullOrWhiteSpace(tag.Album)))
            {
                tag.Album = metadata.Album.Trim();
                modified = true;
            }

            if (metadata.Year is >= 1900 and <= 2199 &&
                (!preserveExisting || tag.Year == 0))
            {
                tag.Year = (uint)metadata.Year.Value;
                modified = true;
            }

            if (metadata.TrackNumber is > 0 and <= 9999 &&
                (!preserveExisting || tag.Track == 0))
            {
                tag.Track = (uint)metadata.TrackNumber.Value;
                modified = true;
            }

            if (metadata.TrackCount is > 0 and <= 9999 &&
                (!preserveExisting || tag.TrackCount == 0))
            {
                tag.TrackCount = (uint)metadata.TrackCount.Value;
                modified = true;
            }

            if (!string.IsNullOrWhiteSpace(metadata.Genre) &&
                (!preserveExisting || tag.Genres is null || tag.Genres.Length == 0 || string.IsNullOrWhiteSpace(tag.Genres[0])))
            {
                tag.Genres = [metadata.Genre.Trim()];
                modified = true;
            }

            if (!string.IsNullOrWhiteSpace(metadata.Comment) &&
                (!preserveExisting || string.IsNullOrWhiteSpace(tag.Comment)))
            {
                tag.Comment = metadata.Comment.Trim();
                modified = true;
            }

            if (metadata.CoverArtBytes is { Length: >= 32 } &&
                SupportsCoverArt(fullPath) &&
                (!preserveExisting || tag.Pictures is null || tag.Pictures.Length == 0))
            {
                var (normalizedBytes, mime) = NormalizeCoverArtForEmbedding(metadata.CoverArtBytes, metadata.CoverArtMimeType);
                if (normalizedBytes is { Length: >= 32 })
                {
                    var picture = new Picture(new ByteVector(normalizedBytes))
                    {
                        Type = PictureType.FrontCover,
                        MimeType = mime,
                        Description = "Cover"
                    };
                    tag.Pictures = [picture];
                    modified = true;
                }
            }

            if (!modified)
                return true;

            tagFile.Save();
            return true;
        }
        catch (Exception ex) when (ex is CorruptFileException or UnsupportedFormatException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.Warn("AudioMetadata", $"Could not write tags to '{Path.GetFileName(fullPath)}': {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            _logger.Warn("AudioMetadata", $"Unexpected error writing tags to '{Path.GetFileName(fullPath)}': {ex.Message}");
            return false;
        }
    }

    public bool UpdateTags(string filePath, AudioTagMetadata metadata, bool removeCoverArt = false)
    {
        if (metadata is null || !TryValidateAudioPath(filePath, out var fullPath))
            return false;

        try
        {
            using var tagFile = TagLib.File.Create(fullPath);
            var tag = tagFile.Tag;
            if (tag is null)
                return false;

            tag.Title = NullIfEmpty(metadata.Title);

            var artist = NullIfEmpty(metadata.Artist);
            tag.Performers = artist is not null ? [artist] : [];
            tag.AlbumArtists = artist is not null ? [artist] : [];

            tag.Album = NullIfEmpty(metadata.Album);
            tag.Year = metadata.Year is >= 1900 and <= 2199 ? (uint)metadata.Year.Value : 0;
            tag.Track = metadata.TrackNumber is > 0 and <= 9999 ? (uint)metadata.TrackNumber.Value : 0;
            tag.TrackCount = metadata.TrackCount is > 0 and <= 9999 ? (uint)metadata.TrackCount.Value : 0;

            var genre = NullIfEmpty(metadata.Genre);
            tag.Genres = genre is not null ? [genre] : [];
            tag.Comment = NullIfEmpty(metadata.Comment);

            if (SupportsCoverArt(fullPath))
            {
                if (removeCoverArt)
                {
                    tag.Pictures = [];
                }
                else if (metadata.CoverArtBytes is { Length: >= 32 })
                {
                    var (normalizedBytes, mime) = NormalizeCoverArtForEmbedding(metadata.CoverArtBytes, metadata.CoverArtMimeType);
                    if (normalizedBytes is { Length: >= 32 })
                    {
                        var picture = new Picture(new ByteVector(normalizedBytes))
                        {
                            Type = PictureType.FrontCover,
                            MimeType = mime,
                            Description = "Cover"
                        };
                        tag.Pictures = [picture];
                    }
                }
            }

            tagFile.Save();
            return true;
        }
        catch (Exception ex) when (ex is CorruptFileException or UnsupportedFormatException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.Warn("AudioMetadata", $"Could not update tags on '{Path.GetFileName(fullPath)}': {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            _logger.Warn("AudioMetadata", $"Unexpected error updating tags on '{Path.GetFileName(fullPath)}': {ex.Message}");
            return false;
        }
    }

    public static (byte[]? Bytes, string MimeType) NormalizeCoverArtForEmbedding(byte[] rawBytes, string? hintedMime = null)
    {
        if (rawBytes is null || rawBytes.Length < 32)
            return (null, "image/jpeg");

        // JPEG magic bytes: FF D8 FF
        if (rawBytes[0] == 0xFF && rawBytes[1] == 0xD8 && rawBytes[2] == 0xFF)
            return (rawBytes, "image/jpeg");

        // PNG magic bytes: 89 50 4E 47
        if (rawBytes[0] == 0x89 && rawBytes[1] == 0x50 && rawBytes[2] == 0x4E && rawBytes[3] == 0x47)
            return (rawBytes, "image/png");

        // Transcode WebP / AVIF / BMP / etc. to clean baseline JPEG so all music players render cover art reliably
        try
        {
            using var image = new MagickImage(rawBytes);
            if (image.Width > MaxCoverDimension || image.Height > MaxCoverDimension)
            {
                image.Resize(new MagickGeometry(MaxCoverDimension, MaxCoverDimension) { Greater = true });
            }
            image.Strip();
            image.Format = MagickFormat.Jpeg;
            image.Quality = 90;
            return (image.ToByteArray(), "image/jpeg");
        }
        catch
        {
            return (rawBytes, string.IsNullOrWhiteSpace(hintedMime) ? "image/jpeg" : hintedMime);
        }
    }

    private bool TryValidateAudioPath(string? filePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath) || !SupportsTagging(filePath))
            return false;

        try
        {
            fullPath = Path.GetFullPath(filePath);
            if (!File.Exists(fullPath))
                return false;

            var info = new FileInfo(fullPath);
            return info.Length > 0 && info.Length <= MaxTaggableFileBytes;
        }
        catch
        {
            return false;
        }
    }

    private static string? NullIfEmpty(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
