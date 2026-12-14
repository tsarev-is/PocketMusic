using PocketMusic.Core.DataSafety.Publishing;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Settings;

/// <summary>
/// Collection and trash usage, shared volume space, and the number of hidden items.
/// </summary>
public sealed record StorageUsage(bool HasAccess, long CollectionBytes, long TrackCount, long FreeBytes, long TrashBytes,
    int TrashCount, int HiddenCount)
{
    /// <summary>
    /// Previous audio copies in the trash, counted apart from the trashed tracks.
    /// </summary>
    public int TrashCopyCount { get; init; }

    /// <summary>
    /// The size of the shared volume, 0 when it is unknown.
    /// </summary>
    public long TotalBytes { get; init; }
}

/// <summary>
/// A track listed in trash or hidden items.
/// </summary>
public sealed record StoredTrack(long Id, string Title, string Artist, DateTimeOffset? TrashedAt);
/// <summary>
/// A hidden release and the artist displayed with it.
/// </summary>
public sealed record HiddenAlbum(long Id, string Title, string Artist);
/// <summary>
/// The tracks and albums on a stored-items settings page.
/// </summary>
public sealed record StoredItems(IReadOnlyList<StoredTrack> Tracks, IReadOnlyList<HiddenAlbum> Albums)
{
    /// <summary>
    /// Previous audio copies held by the replacement journal.
    /// </summary>
    public IReadOnlyList<TrashedFileCopy> PreviousCopies { get; init; } = [];
}

/// <summary>
/// The library and cache reads and operations behind storage settings.
/// </summary>
public interface IStorageSettings
{
    /// <summary>
    /// Reads collection, shared volume, trash and hidden item counts.
    /// </summary>
    Task<StorageUsage> ReadUsageAsync();
    /// <summary>
    /// Reads the trash or hidden library items shown on the corresponding page.
    /// </summary>
    Task<StoredItems> ReadItemsAsync(bool trash);
    /// <summary>
    /// Measures the regenerable cache on disk.
    /// </summary>
    Task<long> ReadCacheAsync();
    /// <summary>
    /// Evicts regenerable files and memory caches and returns the bytes freed.
    /// </summary>
    Task<long> ClearCacheAsync();
}

/// <summary>
/// Reads storage settings from the library database and the shared volume.
/// </summary>
public sealed class StorageSettings(LibraryDbWriter writer, IStorageAccess access, IPublishFileSystem files, ITrashPurger trash,
    SettingsCache cache, FileSwapService? swaps = null) : IStorageSettings
{
    /// <inheritdoc />
    public async Task<StorageUsage> ReadUsageAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        var readable = access.HasCollectionAccess && access.IsMounted;
        var trashBytes = await trash.GetTrashSizeAsync().ConfigureAwait(false);
        return await writer.Database.ReadAsync(connection => new StorageUsage(
            readable,
            readable ? connection.Scalar<long>("SELECT coalesce(sum(size), 0) FROM file WHERE publish_state = 'published'") : 0,
            readable ? connection.Scalar<long>("""
                SELECT count(*) FROM track t
                WHERE t.state = 'active' AND EXISTS (
                    SELECT 1 FROM track_file tf JOIN file f ON f.id = tf.file_id
                    WHERE tf.track_id = t.id AND f.publish_state = 'published')
                """) : 0,
            readable ? Math.Max(0, files.GetFreeSpace(access.CollectionRoot)) : 0,
            trashBytes,
            connection.Scalar<int>("SELECT count(*) FROM track WHERE state = 'trashed'"),
            connection.Scalar<int>("""
                SELECT (SELECT count(*) FROM track WHERE hidden_at IS NOT NULL AND state = 'active') +
                       (SELECT count(*) FROM release WHERE hidden_at IS NOT NULL)
                """))
        {
            TotalBytes = readable ? Math.Max(0, files.GetTotalSpace(access.CollectionRoot)) : 0,
            TrashCopyCount = connection.Scalar<int>("""
                SELECT count(*) FROM file_swap s JOIN file f ON f.id=s.expected_file_id AND f.path=s.trash_path
                WHERE s.previous_removed=0 AND s.retired_at IS NOT NULL
                """),
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StoredItems> ReadItemsAsync(bool trash)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(connection =>
        {
            var filter = trash ? "t.state = 'trashed'" : "t.state = 'active' AND t.hidden_at IS NOT NULL";
            var tracks = connection.Query($"""
                SELECT t.id, coalesce(t.title_override, r.title), a.name, t.trashed_at
                FROM track t JOIN recording r ON r.id = t.recording_id
                LEFT JOIN artist a ON a.id = (
                    SELECT artist_id FROM recording_credit WHERE recording_id = r.id AND role = 'primary'
                    ORDER BY position, artist_id LIMIT 1)
                WHERE {filter}
                ORDER BY t.trashed_at DESC, t.title_norm, t.id
                """, row => new StoredTrack(row.GetInt64(0), row.GetString(1), row.GetStringOrNull(2) ?? "",
                    row.GetInt64OrNull(3) is { } time ? DateTimeOffset.FromUnixTimeMilliseconds(time) : null));

            var albums = trash ? [] : connection.Query("""
                SELECT r.id, r.title, a.name FROM release r JOIN artist a ON a.id = r.album_artist_id
                WHERE r.hidden_at IS NOT NULL ORDER BY r.title_norm, r.id
                """, row => new HiddenAlbum(row.GetInt64(0), row.GetString(1), row.GetString(2)));
            return new StoredItems(tracks, albums)
            {
                PreviousCopies = trash && swaps is not null ? swaps.ReadTrash(connection) : [],
            };
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<long> ReadCacheAsync() => cache.ReadAsync();
    /// <inheritdoc />
    public Task<long> ClearCacheAsync() => cache.ClearAsync();
}

/// <summary>
/// Clears only regenerable artwork and media caches.
/// </summary>
public sealed class SettingsCache
{
    private readonly string _media;
    private readonly ThumbnailCache _thumbnails;
    private readonly Action _resetMemory;
    private readonly ILogger<SettingsCache> _logger;
    private readonly Action<string> _deleteDirectory;
    private readonly NetworkTracks.INetworkTrackCache? _streams;

    /// <summary>
    /// Uses the app's cache directory, artwork caches and the cache of the network tracks, which keeps the track that plays.
    /// </summary>
    public SettingsCache(string cacheDirectory, ThumbnailCache thumbnails, Action resetMemory, ILogger<SettingsCache> logger, NetworkTracks.INetworkTrackCache? streams = null)
        : this(cacheDirectory, thumbnails, resetMemory, logger, path => Directory.Delete(path, recursive: true), streams)
    {
    }

    internal SettingsCache(string cacheDirectory, ThumbnailCache thumbnails, Action resetMemory, ILogger<SettingsCache> logger,
        Action<string> deleteDirectory, NetworkTracks.INetworkTrackCache? streams = null)
    {
        _streams = streams;
        _media = Path.Combine(cacheDirectory, "media");
        _thumbnails = thumbnails;
        _resetMemory = resetMemory;
        _logger = logger;
        _deleteDirectory = deleteDirectory;
    }

    /// <summary>
    /// Measures the disk space occupied by thumbnails and streamed media.
    /// </summary>
    public Task<long> ReadAsync() => Task.Run(() => Size(_thumbnails.Directory) + Size(_media) + (_streams?.Size() ?? 0));

    /// <summary>
    /// Clears the cache folders independently and returns the total bytes freed.
    /// </summary>
    public Task<long> ClearAsync() => Task.Run(async () =>
    {
        var thumbnailBytes = await _thumbnails.ClearAsync(Remove).ConfigureAwait(false);
        var mediaBytes = Remove(_media);
        _resetMemory();
        return thumbnailBytes + mediaBytes + (_streams?.Clear() ?? 0);
    });

    private long Remove(string directory)
    {
        long? before = null;
        try
        {
            if (!Directory.Exists(directory)) return 0;
            before = Size(directory);
            _deleteDirectory(directory);
            return before.Value;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "A cache directory could not be fully cleared: {Path}", directory);
            if (before is { } size)
            {
                try { return Math.Max(0, size - Size(directory)); }
                catch (Exception readError) when (readError is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(readError, "The remaining cache could not be measured: {Path}", directory);
                }
            }
            return 0;
        }
    }

    private static long Size(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        return new DirectoryInfo(directory).EnumerateFiles("*", options).Sum(file => file.Exists ? file.Length : 0);
    }
}
