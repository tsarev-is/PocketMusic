using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Scanning;

/// <summary>
/// Reads files for one pass of the scanner and says what it saw; it writes nothing. The cover of a folder is looked for once in a pass.
/// </summary>
internal sealed class ScannedFileReader(IPublishFileSystem files, TagReader reader, ILogger logger)
{
    private const long MaxCoverBytes = 20 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, FolderArtwork?> _covers = new(StringComparer.Ordinal);

    // Null for a file that is gone since the listing. A file that cannot be read now is reported as damaged by a read error.
    public ScannedFile? Read(string path, FileStamp stamp)
    {
        try
        {
            var sniff = reader.Sniff(path);
            if (sniff.Status != SniffStatus.Supported)
            {
                // Gone since the listing: nothing to record.
                return sniff.IoError && !StillResolves(path) ? null : new ScannedFile(path, stamp, sniff, null, null);
            }

            var tags = reader.Read(path, sniff);
            if (tags.ReadInterrupted)
            {
                // The tags are only a part of what is written there: the names and marks of the track are not taken from them.
                return StillResolves(path) ? new ScannedFile(path, stamp, SniffResult.Damaged("The tags could not be read.") with { IoError = true }, null, null) : null;
            }

            return new ScannedFile(path, stamp, sniff, tags, CoverOf(Path.GetDirectoryName(path)!));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new ScannedFile(path, stamp, SniffResult.Damaged(exception.Message) with { IoError = true }, null, null);
        }
    }

    public FolderArtwork? CoverOf(string folder) => _covers.GetOrAdd(folder, FindCover);

    /// <summary>
    /// Asks storage for one file by its path. The Android document provider can list every folder empty while each file still opens, so a file
    /// missing from the listing is lost only when this lookup does not find it either; a failed lookup proves nothing and keeps the file.
    /// </summary>
    /// <param name="path">
    /// Absolute path of a file the listing did not return.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the file is still there or the lookup failed.
    /// </returns>
    public bool StillResolves(string path)
    {
        try
        {
            return files.FileExists(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(exception, "File lookup failed, the file is kept: {Path}", path);
            return true;
        }
    }

    // The artists a file names behind the credit, for its track or for its album; false when the file cannot be read now.
    public bool TryReadCredit(string path, string name, out ArtistRef? credit)
    {
        credit = null;
        try
        {
            var sniff = reader.Sniff(path);
            if (sniff.Status != SniffStatus.Supported)
            {
                return !sniff.IoError;
            }

            var tags = reader.Read(path, sniff, withArtwork: false);
            var credits = TrackDescriptor.From(path, tags);
            credit = credits.Artists.Append(credits.AlbumArtist).FirstOrDefault(credit => credit.Parts.Count > 1 && credit.NameNorm == NameNormalizer.Normalize(name));
            return !tags.ReadInterrupted;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Null when the file cannot be read now.
    public string? Hash(string path)
    {
        try
        {
            return files.ComputeSha256(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(exception, "File could not be hashed: {Path}", path);
            return null;
        }
    }

    private FolderArtwork? FindCover(string folder)
    {
        try
        {
            var images = files.List(folder).Where(e => !e.IsDirectory && FolderCoverFile.IsCover(e.Path))
                .OrderBy(e => FolderCoverFile.Rank(e.Path))
                .ThenBy(e => e.Path, StringComparer.Ordinal)
                .ToList();
            foreach (var file in images)
            {
                if (files.GetStamp(file.Path)?.Size > MaxCoverBytes)
                {
                    continue;
                }

                var bytes = files.ReadBytes(file.Path);
                var image = ImageProbe.TryRead(bytes);
                if (image is null)
                {
                    logger.LogWarning("{Code} Folder cover does not decode: {Path}", LibraryCodes.ArtworkBad, file.Path);
                    continue;
                }

                return new FolderArtwork(file.Path, new ArtworkFacts(Convert.ToHexStringLower(SHA256.HashData(bytes)), image.Mime, image.Width, image.Height));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(exception, "Folder cover lookup failed in {Path}", folder);
        }

        return null;
    }
}

/// <summary>
/// What a pass saw of one file: the size and the time of the listing, the kind of the bytes and, when the library accepts them, the tags and the cover of
/// the folder.
/// </summary>
internal sealed record ScannedFile(string Path, FileStamp Stamp, SniffResult Sniff, TagSnapshot? Tags, FolderArtwork? FolderArtwork);
