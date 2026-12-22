using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Artwork;

/// <summary>
/// Sizes of cover thumbnails (longer side in pixels).
/// </summary>
public static class ThumbnailSizes
{
    /// <summary>
    /// Rows and small cards.
    /// </summary>
    public const int Small = 160;

    /// <summary>
    /// Large cards and grids.
    /// </summary>
    public const int Large = 480;

    /// <summary>
    /// Every size rendered in the background.
    /// </summary>
    public static IReadOnlyList<int> All { get; } = [Small, Large];
}

/// <summary>
/// Gives the thumbnail file of a cover, rendering it from the source when the cache does not have it.
/// </summary>
public interface IArtworkProvider
{
    /// <summary>
    /// Path of the thumbnail of a cover; renders it from <c>artwork.source_path</c> when the file is missing
    /// (the cache was cleared), without rescanning the collection.
    /// </summary>
    /// <param name="artworkId">
    /// ID of the <c>artwork</c> row.
    /// </param>
    /// <param name="size">
    /// One of <see cref="ThumbnailSizes"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the rendering.
    /// </param>
    /// <returns>
    /// The thumbnail path, or <see langword="null"/> when the cover is gone or does not decode (the placeholder is shown).
    /// </returns>
    Task<string?> GetThumbnailAsync(long artworkId, int size, CancellationToken cancellationToken = default);
}

/// <summary>
/// Background rendering of thumbnails after the tags are read.
/// </summary>
public interface IThumbnailQueue
{
    /// <summary>
    /// Queues the covers with the given SHA-256 for rendering in every size.
    /// </summary>
    /// <param name="artworkSha256">
    /// Hashes of the covers.
    /// </param>
    void Enqueue(IEnumerable<string> artworkSha256);
}

/// <summary>
/// Thumbnail files <c>&lt;cacheDir&gt;/thumbnails/&lt;sha256&gt;-&lt;size&gt;.jpg</c>: <see cref="IArtworkProvider"/> and
/// <see cref="IThumbnailQueue"/> (one rendering at a time).
/// </summary>
public sealed class ThumbnailCache : IArtworkProvider, IThumbnailQueue
{
    private readonly IPublishFileSystem _files;
    private readonly LibraryDbWriter _writer;
    private readonly LibraryDatabase _database;
    private readonly IThumbnailRenderer _renderer;
    private readonly TagReader _tags;
    private readonly ILogger<ThumbnailCache> _logger;
    private readonly SemaphoreSlim _renderLock = new(1, 1);
    private readonly Lock _queueLock = new();
    private readonly Queue<string> _queue = new();
    private Task _worker = Task.CompletedTask;
    private bool _draining;
    private long _generation;

    public ThumbnailCache(string directory, LibraryDbWriter writer, IThumbnailRenderer renderer, TagReader tags, ILogger<ThumbnailCache> logger, IPublishFileSystem files)
    {
        _files = files;
        Directory = directory;
        _writer = writer;
        _database = writer.Database;
        _renderer = renderer;
        _tags = tags;
        _logger = logger;
    }

    /// <summary>
    /// Folder of the thumbnail files.
    /// </summary>
    public string Directory { get; }

    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>
    /// Raised on a background thread with the SHA-256 of a cover once one of its thumbnails is written.
    /// </summary>
    public event Action<string>? Rendered;

    internal async Task<long> ClearAsync(Func<string, long> remove)
    {
        await _renderLock.WaitAsync().ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref _generation);
            return remove(Directory);
        }
        finally
        {
            _renderLock.Release();
        }
    }

    /// <summary>
    /// Completes when the queue is empty (for tests and shutdown).
    /// </summary>
    public Task Idle
    {
        get
        {
            lock (_queueLock)
            {
                return _worker;
            }
        }
    }

    /// <summary>
    /// Path of the thumbnail file of a cover.
    /// </summary>
    /// <param name="sha256">
    /// SHA-256 of the cover.
    /// </param>
    /// <param name="size">
    /// Thumbnail size.
    /// </param>
    /// <returns>
    /// The path; the file may not exist.
    /// </returns>
    public string GetPath(string sha256, int size)
    {
        return Path.Combine(Directory, $"{sha256}-{size.ToString(CultureInfo.InvariantCulture)}.jpg");
    }

    /// <inheritdoc />
    public async Task<string?> GetThumbnailAsync(long artworkId, int size, CancellationToken cancellationToken = default)
    {
        var artwork = await _database.ReadAsync(c => LoadArtwork(c, "id = @v", artworkId), cancellationToken).ConfigureAwait(false);
        return artwork is null ? null : await RenderAsync(artwork, size, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads a requested cover independently of the background scan queue.
    /// </summary>
    public async Task<string?> GetThumbnailAsync(string sha256, int size, CancellationToken cancellationToken = default)
    {
        var path = GetPath(sha256, size);
        if (File.Exists(path)) return path;
        var artwork = await _database.ReadAsync(c => LoadArtwork(c, "sha256 = @v", sha256), cancellationToken).ConfigureAwait(false);
        return artwork == null ? null : await RenderAsync(artwork, size, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps a picture that is not a cover of the library, such as that of a track from the network, beside the covers.
    /// </summary>
    /// <param name="key">
    /// What the thumbnail is found by, in place of the hash of a cover.
    /// </param>
    /// <param name="size">
    /// Thumbnail size.
    /// </param>
    /// <param name="bytes">
    /// The encoded picture.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the rendering.
    /// </param>
    /// <returns>
    /// The path, or <see langword="null"/> when the picture does not decode.
    /// </returns>
    internal async Task<string?> SaveAsync(string key, int size, byte[] bytes, CancellationToken cancellationToken)
    {
        var target = GetPath(key, size);
        await _renderLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(target))
            {
                return target;
            }

            System.IO.Directory.CreateDirectory(Directory);
            var temporary = target + ".tmp";
            if (!_renderer.TryRender(bytes, size, temporary))
            {
                File.Delete(temporary);
                return null;
            }

            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            _renderLock.Release();
        }

        Rendered?.Invoke(key);
        return target;
    }

    /// <inheritdoc />
    public void Enqueue(IEnumerable<string> artworkSha256)
    {
        lock (_queueLock)
        {
            foreach (var sha in artworkSha256)
            {
                _queue.Enqueue(sha);
            }

            if (!_draining && _queue.Count > 0)
            {
                _draining = true;
                _worker = Task.Run(DrainAsync);
            }
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            string sha;
            lock (_queueLock)
            {
                if (!_queue.TryDequeue(out sha!))
                {
                    _draining = false;
                    return;
                }
            }

            try
            {
                // One that does not decode is no cover any more; its row stays for the files that still carry it.
                var artwork = _database.Read(c => LoadArtwork(c, $"sha256 = @v AND NOT EXISTS (SELECT 1 FROM app_state WHERE key = '{AppStateStore.RejectedCover}' || @v)", sha));
                if (artwork is null)
                {
                    continue;
                }

                foreach (var size in ThumbnailSizes.All)
                {
                    if (await RenderAsync(artwork, size, CancellationToken.None).ConfigureAwait(false) is null)
                    {
                        break;
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "Thumbnail rendering failed for cover {Sha}.", sha);
            }
        }
    }

    private async Task<string?> RenderAsync(ArtworkRow artwork, int size, CancellationToken cancellationToken)
    {
        var target = GetPath(artwork.Sha256, size);
        if (File.Exists(target))
        {
            return target;
        }

        await _renderLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(target))
            {
                return target;
            }

            var bytes = await Task.Run(() => LoadSource(artwork), cancellationToken).ConfigureAwait(false);
            if (bytes is null)
            {
                await RetireAsync(artwork, cancellationToken, editionOnly: true).ConfigureAwait(false);
                return null;
            }

            System.IO.Directory.CreateDirectory(Directory);
            var temporary = target + ".tmp";
            if (!_renderer.TryRender(bytes, size, temporary))
            {
                // The bytes are the cover's own (hash checked), so the image itself is broken: the albums fall back.
                _logger.LogWarning("{Code} Cover does not decode: {Path}", LibraryCodes.ArtworkBad, artwork.SourcePath);
                File.Delete(temporary);
                await RetireAsync(artwork, cancellationToken).ConfigureAwait(false);
                return null;
            }

            File.Move(temporary, target, overwrite: true);
            Rendered?.Invoke(artwork.Sha256);
            return target;
        }
        finally
        {
            _renderLock.Release();
        }
    }

    /// <summary>
    /// The cover's bytes from its recorded source or, when that is gone or changed, from any other file that still
    /// refers to it; every candidate is checked against the cover's SHA-256.
    /// </summary>
    private byte[]? LoadSource(ArtworkRow artwork)
    {
        foreach (var (kind, path) in Sources(artwork).Distinct())
        {
            try
            {
                if (!_files.FileExists(path))
                {
                    continue;
                }

                var bytes = kind is "folder" or "cover-copy" ? _files.ReadBytes(path) : _tags.ReadPicture(path, artwork.Sha256);
                if (bytes is not null && Convert.ToHexStringLower(SHA256.HashData(bytes)) == artwork.Sha256)
                {
                    return bytes;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(exception, "Cover source cannot be read: {Path}", path);
            }
        }

        return null;
    }

    // The recorded source nearly always has the cover: the other files are looked for, among all of the library, only when it has not.
    private IEnumerable<(string Kind, string Path)> Sources(ArtworkRow artwork)
    {
        yield return (artwork.SourceKind, artwork.SourcePath);
        var references = _database.Read(c => c.Query(
            """
            SELECT 'embedded', path FROM file WHERE artwork_id = @id AND publish_state = 'published'
            UNION ALL
            SELECT 'folder', path FROM file WHERE folder_artwork_id = @id AND publish_state = 'published'
            UNION ALL
            SELECT 'cover-copy', folder_file FROM cover_origin WHERE artwork_id = @id AND folder_file IS NOT NULL
            """,
            r => (Kind: r.GetString(0), Path: r.GetString(1)),
            ("@id", artwork.Id)));
        foreach (var reference in references)
        {
            if (reference.Kind is "embedded" or "cover-copy")
            {
                yield return reference;
                continue;
            }

            foreach (var image in FolderImages(Path.GetDirectoryName(reference.Path)))
            {
                yield return ("folder", image);
            }
        }
    }

    private IEnumerable<string> FolderImages(string? folder)
    {
        if (folder is null || !_files.DirectoryExists(folder))
        {
            return [];
        }

        try
        {
            return _files.List(folder).Where(e => !e.IsDirectory && FolderCoverFile.IsCover(e.Path)).Select(e => e.Path).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task RetireAsync(ArtworkRow artwork, CancellationToken cancellationToken, bool editionOnly = false)
    {
        await _writer.ExecuteAsync(
            c =>
            {
                var releases = c.Query(editionOnly ? "SELECT id FROM release WHERE edition_artwork_id=@id" :
                    """
                    SELECT DISTINCT t.release_id FROM track t JOIN track_file tf ON tf.track_id = t.id JOIN file f ON f.id = tf.file_id
                    WHERE (f.artwork_id = @id OR f.folder_artwork_id = @id) AND t.release_id IS NOT NULL
                    UNION SELECT id FROM release WHERE artwork_id = @id OR edition_artwork_id = @id
                    """,
                    r => r.GetInt64(0),
                    ("@id", artwork.Id));
                if (!editionOnly)
                {
                    c.Execute("UPDATE file SET artwork_id = NULL WHERE artwork_id = @id", ("@id", artwork.Id));
                    c.Execute("UPDATE file SET folder_artwork_id = NULL WHERE folder_artwork_id = @id", ("@id", artwork.Id));
                    c.Execute("INSERT OR REPLACE INTO app_state (key, value) VALUES (@k, '1')", ("@k", AppStateStore.RejectedCover + artwork.Sha256));
                }
                c.Execute("UPDATE release SET edition_artwork_id = NULL WHERE edition_artwork_id = @id", ("@id", artwork.Id));
                foreach (var releaseId in releases)
                {
                    Indexing.LibraryIndexer.RecomputeReleaseArtwork(c, releaseId);
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static ArtworkRow? LoadArtwork(SqliteConnection c, string where, object value)
    {
        return c.Query(
            $"SELECT id, sha256, source_kind, source_path FROM artwork WHERE {where}",
            r => new ArtworkRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3)),
            ("@v", value)).FirstOrDefault();
    }

    private sealed record ArtworkRow(long Id, string Sha256, string SourceKind, string SourcePath);
}
