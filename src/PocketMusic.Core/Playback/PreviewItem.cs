namespace PocketMusic.Core.Playback;

/// <summary>
/// A stream of a network copy that plays as a preview. The address is resolved outside playback; playback only plays it.
/// </summary>
/// <param name="Ref">
/// The reference of the copy (<c>Source:Id</c>).
/// </param>
/// <param name="StreamUrl">
/// The address of the stream.
/// </param>
/// <param name="Headers">
/// The headers the stream needs.
/// </param>
/// <param name="Title">
/// The title shown in the mini player.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="DurationMs">
/// The duration, when known.
/// </param>
public sealed record PreviewItem(string Ref, string StreamUrl, IReadOnlyDictionary<string, string> Headers, string Title, string? Artist, long? DurationMs)
{
    /// <summary>
    /// Whether the address is an HLS playlist (SoundCloud), which the player opens with its HLS source.
    /// </summary>
    public bool Hls { get; init; }

    /// <summary>
    /// How the address was found, for the measurement of the start: «fast» (one request of the source) or «yt-dlp»; <see langword="null"/>
    /// when the source does not tell.
    /// </summary>
    public string? Origin { get; init; }

    /// <summary>
    /// The number of the press in <see cref="PlaybackChoices" />, or <see langword="null"/> for a stream that is played as soon as it is
    /// pressed.
    /// </summary>
    public long? Choice { get; init; }
}

/// <summary>
/// What the screens know about the preview that plays.
/// </summary>
/// <param name="Ref">
/// The reference of the copy.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="DurationMs">
/// The duration, when known.
/// </param>
public sealed record PreviewInfo(string Ref, string Title, string? Artist, long? DurationMs);

/// <summary>
/// Plays previews in the main player and gives the queue back afterwards.
/// </summary>
public interface IPreviewPlayback
{
    /// <summary>
    /// Saves the queue, the position and the modes, and plays the stream. A preview that already plays is replaced and the saved queue stays.
    /// </summary>
    /// <param name="item">
    /// The stream.
    /// </param>
    /// <returns>
    /// A task that completes when the command is sent.
    /// </returns>
    Task StartPreview(PreviewItem item);

    /// <summary>
    /// Replaces the stream of the preview that plays (the address expired), keeping the position.
    /// </summary>
    /// <param name="item">
    /// The stream with a fresh address.
    /// </param>
    /// <returns>
    /// A task that completes when the command is sent.
    /// </returns>
    Task ReplacePreviewStream(PreviewItem item);

    /// <summary>
    /// Leaves the preview.
    /// </summary>
    /// <param name="restore">
    /// Whether to give the saved queue back: the owner's choice of another playback leaves it as it is.
    /// </param>
    /// <returns>
    /// A task that completes when the command is sent.
    /// </returns>
    Task EndPreview(bool restore = true);
}

/// <summary>
/// The part of the platform player that plays a preview stream. A player that cannot play streams does not implement it.
/// </summary>
public interface IPreviewPlayer
{
    /// <summary>
    /// Replaces the timeline with the stream.
    /// </summary>
    /// <param name="item">
    /// The stream.
    /// </param>
    /// <param name="positionMs">
    /// Where to start.
    /// </param>
    /// <param name="play">
    /// Start a new preview or preserve the current play request when refreshing a stream.
    /// </param>
    void PlayPreview(PreviewItem item, long positionMs, bool play);
}

/// <summary>
/// The marker row of a preview in the database.
/// </summary>
public interface IPreviewMarker
{
    /// <summary>
    /// Writes the marker.
    /// </summary>
    /// <param name="positionMs">
    /// The position of the saved track.
    /// </param>
    /// <param name="wasPlaying">
    /// Whether the music played before the preview.
    /// </param>
    /// <returns>
    /// A task that completes when the marker is written.
    /// </returns>
    Task SetAsync(long positionMs, bool wasPlaying);

    /// <summary>
    /// Deletes the marker.
    /// </summary>
    /// <returns>
    /// A task that completes when the marker is deleted.
    /// </returns>
    Task ClearAsync();

    /// <summary>
    /// Reads the marker.
    /// </summary>
    /// <returns>
    /// The position and whether the music played, or <see langword="null"/> when no preview was active.
    /// </returns>
    Task<(long PositionMs, bool WasPlaying)?> ReadAsync();
}

/// <summary>
/// The marker row in SQLite (<c>preview_snapshot</c>).
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="clock">
/// The clock.
/// </param>
public sealed class PreviewMarkerStore(Library.Data.LibraryDbWriter writer, TimeProvider clock) : IPreviewMarker
{
    /// <inheritdoc />
    public async Task SetAsync(long positionMs, bool wasPlaying)
    {
        await writer.Ready.ConfigureAwait(false);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        await writer.ExecuteAsync(c => Library.Data.Sql.Execute(c,
            """
            INSERT INTO preview_snapshot (id, position_ms, was_playing, created_at) VALUES (1, @pos, @playing, @now)
            ON CONFLICT (id) DO UPDATE SET position_ms = @pos, was_playing = @playing, created_at = @now
            """,
            ("@pos", positionMs), ("@playing", wasPlaying ? 1 : 0), ("@now", now))).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ClearAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c => Library.Data.Sql.Execute(c, "DELETE FROM preview_snapshot")).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<(long PositionMs, bool WasPlaying)?> ReadAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        var rows = await writer.Database.ReadAsync(c => Library.Data.Sql.Query(c, "SELECT position_ms, was_playing FROM preview_snapshot WHERE id = 1",
            r => (r.GetInt64(0), r.GetInt64(1) != 0))).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }
}
