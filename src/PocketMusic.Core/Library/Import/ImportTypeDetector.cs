using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// What the first bytes of a file say.
/// </summary>
/// <param name="Kind">
/// Audio, archive, image, or something the library does not take.
/// </param>
/// <param name="Reason">
/// <see cref="ImportReasons"/> value when the file cannot be imported; <see langword="null"/> for a usable file.
/// </param>
/// <param name="ImageExtension">
/// <c>.jpg</c> or <c>.png</c> for an image the library can use as a cover.
/// </param>
public sealed record ImportType(ImportKind Kind, string? Reason, string? ImageExtension = null)
{
    /// <summary>
    /// Whether the file can be imported as it is (audio the library takes, an archive, a usable image).
    /// </summary>
    public bool IsUsable => Reason is null;
}

/// <summary>
/// Recognises a file by its content, not by its MIME type or extension: MP3, M4A, FLAC, Ogg Opus and Vorbis, WebM with Opus,
/// ZIP and the images JPEG, PNG and WebP; then checks that the tags of an audio file can be read.
/// </summary>
public sealed class ImportTypeDetector
{
    private readonly TagReader _tags;
    private readonly ILogger<ImportTypeDetector> _logger;

    /// <summary>
    /// Creates the detector.
    /// </summary>
    /// <param name="tags">
    /// Tag reader used to check that an audio file is readable.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public ImportTypeDetector(TagReader tags, ILogger<ImportTypeDetector> logger)
    {
        _tags = tags;
        _logger = logger;
    }

    /// <summary>
    /// Looks at the file.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    /// <returns>
    /// The kind and, for a file that cannot be imported, the reason.
    /// </returns>
    public ImportType Detect(string path)
    {
        byte[] head;
        try
        {
            using var stream = _tags.OpenFile(path);
            head = new byte[16];
            var read = stream.Read(head, 0, head.Length);
            Array.Resize(ref head, read);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("{Code} The file could not be read: {Reason}", LibraryCodes.Unreadable, exception.Message);
            return new ImportType(ImportKind.Other, ImportReasons.Unreadable);
        }

        if (IsZip(head))
        {
            return new ImportType(ImportKind.Zip, null);
        }

        if (HeadImage(head) is { } image)
        {
            return image;
        }

        var sniff = _tags.Sniff(path);
        switch (sniff.Status)
        {
            case SniffStatus.Supported:
                return CheckReadable(path, sniff);
            case SniffStatus.Unsupported:
                _logger.LogInformation("{Code} Format not supported ({Format}): {Name}", LibraryCodes.Unsupported, sniff.Codec, Path.GetFileName(path));
                return new ImportType(ImportKind.Other, ImportReasons.UnsupportedFormat);
            case SniffStatus.NotAudio:
                _logger.LogInformation("{Code} Not an audio file: {Name}", LibraryCodes.Unsupported, Path.GetFileName(path));
                return new ImportType(ImportKind.Other, ImportReasons.UnsupportedFormat);
            default:
                if (!LooksLikeAudioCandidate(path))
                {
                    // Nothing of M1 in it and no name of audio: a document or something else from the general share filter.
                    _logger.LogInformation("{Code} Not an audio file: {Name}", LibraryCodes.Unsupported, Path.GetFileName(path));
                    return new ImportType(ImportKind.Other, ImportReasons.UnsupportedFormat);
                }

                _logger.LogInformation("{Code} The file does not read: {Reason}", LibraryCodes.Unreadable, sniff.Reason);
                return new ImportType(ImportKind.Other, ImportReasons.Unreadable);
        }
    }

    /// <summary>
    /// Whether a file is a ZIP archive, by its first bytes only.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a ZIP archive; <see langword="false"/> otherwise or when the file cannot be read.
    /// </returns>
    public static bool IsArchive(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16);
            var head = new byte[4];
            return stream.Read(head, 0, head.Length) == head.Length && IsZip(head);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The tag facts of an audio file of an import, for the rule «Сборник без признака» over the whole batch.
    /// </summary>
    /// <param name="path">
    /// The file (the staging copy or the original of a folder step).
    /// </param>
    /// <returns>
    /// The facts (without the cover); <see langword="null"/> when the file cannot be read now.
    /// </returns>
    public TagFacts? ReadFacts(string path)
    {
        return TagFacts.TryRead(_tags, path);
    }

    internal Uri? BandcampPageOf(string path)
    {
        try
        {
            var sniff = _tags.Sniff(path);
            return sniff.Status == SniffStatus.Supported
                ? Sources.Bandcamp.BandcampAddresses.ArchivePage(_tags.Read(path, sniff, withArtwork: false).Comment) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a file that has no known signature still claims to be audio by its name; a name without a meaning (<c>.bin</c> from a
    /// messenger) claims nothing and counts as a candidate, because the sender may have lost the real name.
    /// </summary>
    private static bool LooksLikeAudioCandidate(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension.Length == 0 || extension == ".bin" || FolderFinder.HasAudioExtension(path) || extension is ".oga" or ".mp4" or ".wma" or ".wav";
    }

    private ImportType CheckReadable(string path, SniffResult sniff)
    {
        try
        {
            var tags = _tags.Read(path, sniff);
            var unreadable = tags.DurationMs is <= 0 || (tags.DurationMs is null && tags.ProblemCode is not null);
            if (unreadable)
            {
                _logger.LogInformation("{Code} The file has no readable audio: {Name}", LibraryCodes.Unreadable, Path.GetFileName(path));
                return new ImportType(ImportKind.Other, ImportReasons.Unreadable);
            }

            return new ImportType(ImportKind.Audio, null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogInformation("{Code} The tags do not read ({Reason}): {Name}", LibraryCodes.Unreadable, exception.Message, Path.GetFileName(path));
            return new ImportType(ImportKind.Other, ImportReasons.Unreadable);
        }
    }

    private static bool IsZip(ReadOnlySpan<byte> head)
    {
        // A local file header, or the end record of an empty archive.
        return head.StartsWith(new byte[] { 0x50, 0x4B, 0x03, 0x04 }) || head.StartsWith(new byte[] { 0x50, 0x4B, 0x05, 0x06 });
    }

    private static ImportType? HeadImage(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }))
        {
            return new ImportType(ImportKind.Image, null, ".jpg");
        }

        if (head.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return new ImportType(ImportKind.Image, null, ".png");
        }

        if (head.Length >= 12 && head.StartsWith("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            // Recognised, but the library shows only JPEG and PNG covers.
            return new ImportType(ImportKind.Image, null, null);
        }

        return null;
    }
}
