using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.InternetRadio;

/// <summary>
/// The stations of the phone: the favourite ones (the open part of the backup), the recent ones (at most <see cref="RecentLimit"/>, the
/// encrypted part), and the station the player holds. A station that was only found is not kept anywhere.
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
public sealed class RadioStations(LibraryDbWriter writer, TimeProvider time)
{
    /// <summary>
    /// How many recent stations are kept.
    /// </summary>
    public const int RecentLimit = 20;

    private const string Columns = "source, source_id, name, stream_url, homepage, favicon_url, tags, country_code, codec, bitrate, hls";

    /// <summary>
    /// Raised after the favourite or the recent stations change.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// The favourite stations in the owner's order.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The stations.
    /// </returns>
    public async Task<IReadOnlyList<RadioStation>> FavoritesAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(
            $"SELECT {Columns} FROM radio_station WHERE favorite_pos IS NOT NULL ORDER BY favorite_pos, id", Read), token).ConfigureAwait(false);
    }

    /// <summary>
    /// The recent stations, the last played first.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// At most <see cref="RecentLimit"/> stations.
    /// </returns>
    public async Task<IReadOnlyList<RadioStation>> RecentAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(
            $"SELECT {Columns} FROM radio_recent ORDER BY last_played_at DESC, rowid DESC LIMIT {RecentLimit}", Read), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds a station to the end of the favourites; a favourite one stays where it is.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it was not a favourite.
    /// </returns>
    public async Task<bool> AddFavoriteAsync(RadioStation station)
    {
        await writer.Ready.ConfigureAwait(false);
        var added = await writer.ExecuteAsync(c =>
        {
            if (FindId(c, station) is { } id)
            {
                return c.Execute("""
                    UPDATE radio_station SET favorite_pos = (SELECT coalesce(max(favorite_pos), 0) + 1 FROM radio_station)
                    WHERE id = @id AND favorite_pos IS NULL
                    """, ("@id", id)) > 0;
            }

            c.Execute($"""
                INSERT INTO radio_station ({Columns}, favorite_pos, added_at)
                VALUES (@source, @sid, @name, @url, @home, @logo, @tags, @country, @codec, @bitrate, @hls,
                    (SELECT coalesce(max(favorite_pos), 0) + 1 FROM radio_station), @now)
                """, Parameters(station, ("@now", time.GetUtcNow().ToUnixTimeMilliseconds())));
            return true;
        }).ConfigureAwait(false);
        if (added)
            Changed?.Invoke();
        return added;
    }

    /// <summary>
    /// Removes a station from the favourites: it is not kept any more (a recent one stays among the recent).
    /// </summary>
    /// <param name="key">
    /// The key of the station.
    /// </param>
    /// <returns>
    /// A task that completes when it is removed.
    /// </returns>
    public async Task RemoveFavoriteAsync(string key)
    {
        await writer.Ready.ConfigureAwait(false);
        var removed = await writer.ExecuteAsync(c => c.Execute(
            $"DELETE FROM radio_station WHERE {KeyExpression} = @key", ("@key", key))).ConfigureAwait(false);
        if (removed > 0)
            Changed?.Invoke();
    }

    /// <summary>
    /// Notes that a station started to play: it goes first among the recent, and it is the station of the player until another one or a
    /// track plays.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <returns>
    /// A task that completes when it is written.
    /// </returns>
    public async Task PlayedAsync(RadioStation station)
    {
        await writer.Ready.ConfigureAwait(false);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        await writer.ExecuteAsync(c =>
        {
            c.Execute($"""
                INSERT INTO radio_recent (station_key, {Columns}, last_played_at)
                VALUES (@key, @source, @sid, @name, @url, @home, @logo, @tags, @country, @codec, @bitrate, @hls, @now)
                ON CONFLICT (station_key) DO UPDATE SET source = excluded.source, source_id = excluded.source_id, name = excluded.name,
                    stream_url = excluded.stream_url, homepage = excluded.homepage, favicon_url = excluded.favicon_url, tags = excluded.tags,
                    country_code = excluded.country_code, codec = excluded.codec, bitrate = excluded.bitrate, hls = excluded.hls,
                    last_played_at = excluded.last_played_at
                """, Parameters(station, ("@key", station.Key), ("@now", now)));
            c.Execute($"""
                DELETE FROM radio_recent WHERE station_key NOT IN
                    (SELECT station_key FROM radio_recent ORDER BY last_played_at DESC, rowid DESC LIMIT {RecentLimit})
                """);
            c.Execute("""
                INSERT INTO radio_session (id, station_key, updated_at) VALUES (1, @key, @now)
                ON CONFLICT (id) DO UPDATE SET station_key = excluded.station_key, updated_at = excluded.updated_at
                """, ("@key", station.Key), ("@now", now));
        }).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// The station the player held when the process was unloaded.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The station, or <see langword="null"/> when the player held a queue of tracks.
    /// </returns>
    public async Task<RadioStation?> SessionAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query($"""
            SELECT {Columns} FROM radio_recent WHERE station_key = (SELECT station_key FROM radio_session WHERE id = 1)
            """, Read).FirstOrDefault(), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Forgets the station of the player: a track plays now.
    /// </summary>
    /// <returns>
    /// A task that completes when it is written.
    /// </returns>
    public async Task EndSessionAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c => c.Execute("DELETE FROM radio_session")).ConfigureAwait(false);
    }

    // The key of a stored station, as RadioStation.Key computes it.
    private const string KeyExpression =
        "(CASE WHEN source = 'radio_browser' AND coalesce(source_id, '') <> '' THEN 'rb:' || source_id ELSE 'url:' || stream_url END)";

    private static long? FindId(SqliteConnection c, RadioStation station) =>
        c.Scalar<long?>($"SELECT id FROM radio_station WHERE {KeyExpression} = @key", ("@key", station.Key));

    private static (string, object?)[] Parameters(RadioStation station, params (string, object?)[] extra) =>
    [
        ("@source", SourceName(station.Source)), ("@sid", station.SourceId), ("@name", station.Name), ("@url", station.StreamUrl),
        ("@home", station.Homepage), ("@logo", station.FaviconUrl), ("@tags", station.Tags), ("@country", station.CountryCode),
        ("@codec", station.Codec), ("@bitrate", station.Bitrate), ("@hls", station.Hls), .. extra,
    ];

    private static string SourceName(RadioSource source) => source == RadioSource.RadioBrowser ? "radio_browser" : "url";

    private static RadioStation Read(SqliteDataReader r) =>
        new(r.GetString(0) == "radio_browser" ? RadioSource.RadioBrowser : RadioSource.Url, r.GetStringOrNull(1), r.GetString(2), r.GetString(3))
        {
            Homepage = r.GetStringOrNull(4),
            FaviconUrl = r.GetStringOrNull(5),
            Tags = r.GetString(6),
            CountryCode = r.GetStringOrNull(7),
            Codec = r.GetStringOrNull(8),
            Bitrate = r.IsDBNull(9) ? null : r.GetInt32(9),
            Hls = r.GetBoolean(10),
        };
}
