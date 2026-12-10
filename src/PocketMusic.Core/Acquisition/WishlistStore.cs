using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// A recording the owner wants and does not have («Желаемое»).
/// </summary>
/// <param name="Id">
/// The row ID.
/// </param>
/// <param name="Source">
/// The source of the copy that was found (<c>YouTubeMusic</c>).
/// </param>
/// <param name="SourceId">
/// The ID of the copy in its source.
/// </param>
/// <param name="Url">
/// The address of the copy.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Album">
/// The album.
/// </param>
/// <param name="DurationMs">
/// The duration, when known.
/// </param>
/// <param name="CreatedAt">
/// When it was added.
/// </param>
public sealed record WishlistItem(long Id, string Source, string SourceId, string? Url, string Title, string? Artist, string? Album, long? DurationMs,
    DateTimeOffset CreatedAt);

/// <summary>
/// The wishlist in the library database (<c>wishlist_item</c>, part of the open backup).
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
public sealed class WishlistStore(LibraryDbWriter writer, TimeProvider time)
{
    private const string Columns = "id, source, source_id, url, title, artist, album, duration_ms, created_at";

    /// <summary>
    /// Raised when the list changed.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Adds a recording; a copy that is already in the list is not added twice.
    /// </summary>
    /// <param name="item">
    /// The recording: its <see cref="WishlistItem.Id"/> and <see cref="WishlistItem.CreatedAt"/> are ignored.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it was added, <see langword="false"/> when it was already there.
    /// </returns>
    public async Task<bool> AddAsync(WishlistItem item)
    {
        await writer.Ready.ConfigureAwait(false);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var added = await writer.ExecuteAsync(c => c.Execute(
            """
            INSERT OR IGNORE INTO wishlist_item (source, source_id, url, title, artist, album, duration_ms, created_at)
            VALUES (@source, @sid, @url, @title, @artist, @album, @duration, @now)
            """,
            ("@source", item.Source), ("@sid", item.SourceId), ("@url", item.Url), ("@title", item.Title), ("@artist", item.Artist),
            ("@album", item.Album), ("@duration", item.DurationMs), ("@now", now))).ConfigureAwait(false) > 0;
        if (added)
            Changed?.Invoke();
        return added;
    }

    /// <summary>
    /// Reads the list, the newest first.
    /// </summary>
    /// <returns>
    /// The items.
    /// </returns>
    public async Task<IReadOnlyList<WishlistItem>> ListAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(
            $"SELECT {Columns} FROM wishlist_item ORDER BY created_at DESC, id DESC",
            r => new WishlistItem(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetInt64(7),
                DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8))))).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells whether a copy is in the list.
    /// </summary>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <param name="sourceId">
    /// The ID of the copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it is.
    /// </returns>
    public async Task<bool> ContainsAsync(string source, string sourceId)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT id FROM wishlist_item WHERE source = @s AND source_id = @i",
            ("@s", source), ("@i", sourceId)) is not null).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes an item.
    /// </summary>
    /// <param name="id">
    /// The row ID.
    /// </param>
    /// <returns>
    /// A task that completes when it is removed.
    /// </returns>
    public async Task RemoveAsync(long id)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c => c.Execute("DELETE FROM wishlist_item WHERE id = @id", ("@id", id))).ConfigureAwait(false);
        Changed?.Invoke();
    }
}
