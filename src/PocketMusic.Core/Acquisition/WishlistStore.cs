using System.Text.Json;
using PocketMusic.Core.Acquisition.Discography;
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
    DateTimeOffset CreatedAt)
{
    /// <summary>
    /// The selected edition for an album wish.
    /// </summary>
    public DiscographyEdition? Edition { get; init; }
    /// <summary>
    /// The surface from which the item was added.
    /// </summary>
    public string Origin { get; init; } = "search";
    /// <summary>
    /// The last time the listener asked for copies.
    /// </summary>
    public DateTimeOffset? LastSearchedAt { get; init; }
    /// <summary>
    /// The outcome of the last copy search.
    /// </summary>
    public WishlistSearchState SearchState { get; init; }
    /// <summary>
    /// How many matching copies the last search found.
    /// </summary>
    public int CopyCount { get; init; }

    /// <summary>
    /// Creates a wishlist entry for the selected edition of an album.
    /// </summary>
    public static WishlistItem ForEdition(DiscographyEdition edition) => new(0, "Edition", edition.Id, null,
        edition.Title, edition.Artist, null, null, default) { Edition = edition with { CoverUrl = null }, Origin = "discography" };
}

public enum WishlistSearchState { New, Found, NoSource, NeedsChoice, Unavailable }

/// <summary>
/// The wishlist in the library database (<c>external_item</c>, part of the open backup).
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
public sealed class WishlistStore(LibraryDbWriter writer, TimeProvider time)
{
    private const string Columns = "id, source, source_id, url, title, artist, album, duration_ms, created_at, edition_json, origin, last_searched_at, search_state, copy_count";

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
        return await InsertAsync(item with { CreatedAt = time.GetUtcNow() }).ConfigureAwait(false);
    }

    public Task<bool> RestoreAsync(WishlistItem item) => InsertAsync(item);

    private async Task<bool> InsertAsync(WishlistItem item)
    {
        await writer.Ready.ConfigureAwait(false);
        var added = await writer.ExecuteAsync(c => c.Execute(
            """
            INSERT OR IGNORE INTO external_item
                (source,source_id,url,title,artist,album,duration_ms,created_at,kind,edition_json,origin,last_searched_at,search_state,copy_count)
            VALUES (@source,@sid,@url,@title,@artist,@album,@duration,@now,@kind,@edition,@origin,@last,@state,@count)
            """,
            ("@source", item.Source), ("@sid", item.SourceId), ("@url", item.Url), ("@title", item.Title), ("@artist", item.Artist),
            ("@album", item.Album), ("@duration", item.DurationMs), ("@now", item.CreatedAt.ToUnixTimeMilliseconds()),
            ("@kind", item.Edition is null ? "recording" : "release"),
            ("@edition", item.Edition is { } edition ? JsonSerializer.Serialize(edition, DiscographyJson.Default.DiscographyEdition) : null),
            ("@origin", item.Origin), ("@last", item.LastSearchedAt?.ToUnixTimeMilliseconds()),
            ("@state", item.SearchState.ToString()), ("@count", item.CopyCount))).ConfigureAwait(false) > 0;
        if (added)
            Changed?.Invoke();
        return added;
    }

    internal async Task SaveSearchAsync(long id, WishlistSearchState state, int count)
    {
        await writer.ExecuteAsync(c => c.Execute("""
            UPDATE external_item SET last_searched_at=@time, search_state=@state, copy_count=@count WHERE id=@id
            """, ("@id", id), ("@time", time.GetUtcNow().ToUnixTimeMilliseconds()), ("@state", state.ToString()), ("@count", count))).ConfigureAwait(false);
        Changed?.Invoke();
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
            $"SELECT {Columns} FROM external_item WHERE status='wishlist' ORDER BY created_at DESC, id DESC",
            r => new WishlistItem(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetString(4),
                r.GetStringOrNull(5), r.GetStringOrNull(6), r.GetInt64OrNull(7), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)))
            {
                Edition = r.GetStringOrNull(9) is { } json ? JsonSerializer.Deserialize(json, DiscographyJson.Default.DiscographyEdition) : null,
                Origin = r.GetString(10),
                LastSearchedAt = r.GetInt64OrNull(11) is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : null,
                SearchState = Enum.TryParse<WishlistSearchState>(r.GetStringOrNull(12), out var state) ? state : WishlistSearchState.New,
                CopyCount = r.GetInt32(13),
            })).ConfigureAwait(false);
    }

    internal Task<bool> TrackAvailableAsync(long track) => writer.Database.ReadAsync(c => c.Scalar<long>("""
        SELECT EXISTS(SELECT 1 FROM track_file tf JOIN file f ON f.id=tf.file_id
            JOIN track t ON t.id=tf.track_id WHERE t.id=@id AND t.state='active' AND f.publish_state='published')
        """, ("@id", track)) != 0);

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
        return await writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT id FROM external_item WHERE source = @s AND source_id = @i",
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
        if (await writer.ExecuteAsync(c => c.Execute("DELETE FROM external_item WHERE id = @id", ("@id", id))).ConfigureAwait(false) > 0)
            Changed?.Invoke();
    }
}
