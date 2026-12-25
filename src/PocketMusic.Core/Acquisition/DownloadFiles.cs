using ATL;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// File operations of the downloads in their private staging folders.
/// </summary>
public interface IDownloadFiles
{
    /// <summary>
    /// Gets the free space of the volume that holds a path (<c>StatFs</c>).
    /// </summary>
    /// <param name="path">
    /// A path on the volume; it need not exist.
    /// </param>
    /// <returns>
    /// Free bytes.
    /// </returns>
    long FreeSpace(string path);

    /// <summary>
    /// Sums the sizes of the files in a folder and below it (partial data of a job).
    /// </summary>
    /// <param name="folder">
    /// The folder.
    /// </param>
    /// <returns>
    /// Bytes, 0 when the folder is missing.
    /// </returns>
    long SizeOf(string folder);

    /// <summary>
    /// Tells whether a file exists.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it exists.
    /// </returns>
    bool FileExists(string path);

    /// <summary>
    /// Tells whether a file of the collection exists, in the way the app reaches the collection.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it exists.
    /// </returns>
    bool CollectionFileExists(string path) => FileExists(path);

    /// <summary>
    /// Creates a folder.
    /// </summary>
    /// <param name="folder">
    /// The folder.
    /// </param>
    void EnsureFolder(string folder);

    /// <summary>
    /// Deletes a folder with everything in it; a missing folder is not an error.
    /// </summary>
    /// <param name="folder">
    /// The folder.
    /// </param>
    void DeleteTree(string folder);

    /// <summary>
    /// Deletes the files of a folder (not below it) whose names do not start with the prefix.
    /// </summary>
    /// <param name="folder">
    /// The folder.
    /// </param>
    /// <param name="keepPrefix">
    /// Files whose names start with it stay.
    /// </param>
    /// <returns>
    /// How many files were deleted.
    /// </returns>
    int DeleteOthers(string folder, string keepPrefix);

    /// <summary>
    /// Renames a file in staging.
    /// </summary>
    /// <param name="from">
    /// The file.
    /// </param>
    /// <param name="to">
    /// The new path.
    /// </param>
    void Move(string from, string to);

    /// <summary>
    /// Opens a downloaded file in private staging for verification.
    /// </summary>
    Stream OpenRead(string path);

    /// <summary>
    /// Writes the tags the source gave into a downloaded file, where the container allows it.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <param name="job">
    /// The track job with the title, the artist and the album.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the tags were written.
    /// </returns>
    bool WriteSourceTags(string path, DownloadJob job);

    /// <summary>
    /// Computes the SHA-256 of a file.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <returns>
    /// The hash in lowercase hex, as the publication journal stores it.
    /// </returns>
    string Sha256(string path);

    /// <summary>
    /// Gets the size of a file.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <returns>
    /// The size in bytes, or 0 when the file is missing.
    /// </returns>
    long FileSize(string path);
}

/// <summary>
/// <see cref="IDownloadFiles"/> over the local file system.
/// </summary>
public sealed class LocalDownloadFiles(ILogger<LocalDownloadFiles> logger, Platform.IPublishFileSystem? collection = null) : IDownloadFiles
{
    /// <inheritdoc />
    public long FreeSpace(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
        {
            current = Path.GetDirectoryName(current);
        }

        return string.IsNullOrEmpty(current) ? long.MaxValue : new DriveInfo(current).AvailableFreeSpace;
    }

    /// <inheritdoc />
    public long SizeOf(string folder)
    {
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
            : 0;
    }

    /// <inheritdoc />
    public bool FileExists(string path) => File.Exists(path);

    /// <inheritdoc />
    public bool CollectionFileExists(string path) => collection?.FileExists(path) ?? FileExists(path);

    /// <inheritdoc />
    public void EnsureFolder(string folder) => Directory.CreateDirectory(folder);

    /// <inheritdoc />
    public void DeleteTree(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <inheritdoc />
    public int DeleteOthers(string folder, string keepPrefix)
    {
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        var deleted = 0;
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            if (!Path.GetFileName(file).StartsWith(keepPrefix, StringComparison.Ordinal))
            {
                File.Delete(file);
                deleted++;
            }
        }

        return deleted;
    }

    /// <inheritdoc />
    public void Move(string from, string to)
    {
        File.Move(from, to, overwrite: true);
    }

    /// <inheritdoc />
    public Stream OpenRead(string path) => File.OpenRead(path);

    /// <inheritdoc />
    public string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    /// <inheritdoc />
    public long FileSize(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : 0;
    }

    /// <inheritdoc />
    public bool WriteSourceTags(string path, DownloadJob job)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
            var sniff = ContainerSniffer.Sniff(stream);
            if (!TagWriter.CanWrite(sniff.Container)) return false;
            stream.Position = 0;
            var track = new Track(stream, sniff.MimeType);
            if (job.Link is not null || string.IsNullOrWhiteSpace(track.Title))
            {
                track.Title = job.Title;
            }

            if ((job.Link is not null || string.IsNullOrWhiteSpace(track.Artist)) && job.Artist is { Length: > 0 } artist)
            {
                track.Artist = artist;
            }

            if ((job.Link is not null || string.IsNullOrWhiteSpace(track.Album)) && job.Album is { Length: > 0 } album)
            {
                track.Album = album;
            }

            if (job.Link is { } metadata)
            {
                if (metadata.Year is { } year) track.Year = year;
                if (metadata.AlbumArtist is { } artistName) track.AlbumArtist = artistName;
            }
            if ((job.Link is not null || (track.TrackNumber ?? 0) == 0) && (job.Link?.TrackNumber ?? (job.Link is null ? job.ItemIndex : null)) is { } index)
            {
                track.TrackNumber = index;
            }

            return track.Save();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Publication can still fill missing fields from its durable tag hints.
            logger.LogInformation("Source tags were not written into a {Extension} file ({Error}).", Path.GetExtension(path), exception.GetType().Name);
            return false;
        }
    }
}

/// <summary>
/// The names of the staging folders and files of the downloads.
/// </summary>
public static class DownloadStaging
{
    /// <summary>
    /// The folder of the downloads under the app's staging: <c>staging/downloads</c>.
    /// </summary>
    /// <param name="stagingDirectory">
    /// <see cref="Platform.IAppDirectories.StagingDirectory"/>.
    /// </param>
    /// <returns>
    /// The folder.
    /// </returns>
    public static string Root(string stagingDirectory) => Path.Combine(stagingDirectory, "downloads");

    /// <summary>
    /// The staging folder of a job.
    /// </summary>
    /// <param name="stagingDirectory">
    /// <see cref="Platform.IAppDirectories.StagingDirectory"/>.
    /// </param>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <returns>
    /// The folder.
    /// </returns>
    public static string Of(string stagingDirectory, long jobId) =>
        Path.Combine(Root(stagingDirectory), jobId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// The name a finished file gets before its publication: «NN - Title.ext» in a folder named after the album, so the layout
    /// is right even for a container without tags.
    /// </summary>
    /// <param name="folder">
    /// The staging folder of the track.
    /// </param>
    /// <param name="job">
    /// The track job.
    /// </param>
    /// <param name="downloaded">
    /// The file the extractor wrote.
    /// </param>
    /// <param name="attempt">
    /// A name of this publication attempt, unique to it.
    /// </param>
    /// <returns>
    /// The path of the ready file.
    /// </returns>
    public static string ReadyPath(string folder, DownloadJob job, string downloaded, string attempt)
    {
        var album = LibraryLayout.SanitizeComponent(string.IsNullOrWhiteSpace(job.Album) ? "_" : job.Album);
        var name = job.ItemIndex is { } index && job.ParentId is not null
            ? index.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + " - " + job.Title
            : job.Title;
        // The attempt folder makes the path, and the journal row that names it, belong to this one publication.
        return Path.Combine(folder, "ready", attempt, album, LibraryLayout.SanitizeComponent(name, Path.GetExtension(downloaded)));
    }

    /// <summary>
    /// Tells whether a staged file was already moved to its readable name.
    /// </summary>
    /// <param name="path">
    /// The staged file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a file under <c>ready</c>.
    /// </returns>
    public static bool IsReady(string path)
    {
        return path.Contains(Path.DirectorySeparatorChar + "ready" + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
