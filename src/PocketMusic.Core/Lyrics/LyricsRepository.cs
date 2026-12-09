using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Lyrics;

/// <summary>
/// Reads the lyrics the catalogue knows for a track.
/// </summary>
public interface ILyricsSource
{
    /// <summary>
    /// Raised after lyrics were added or removed for some recordings.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Reads the lyrics of a track.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The lyrics, or <see langword="null"/> when the track has none.
    /// </returns>
    Task<LyricsText?> GetAsync(long trackId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Lyrics from the <c>lyrics</c> table.
/// </summary>
public sealed class LyricsRepository(LibraryDatabase database) : ILyricsSource
{
    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public Task<LyricsText?> GetAsync(long trackId, CancellationToken cancellationToken = default)
    {
        return database.ReadAsync(connection =>
        {
            var rows = connection.Query(
                "SELECT l.plain, l.synced_lrc FROM lyrics l JOIN track t ON t.recording_id = l.recording_id WHERE t.id = @t",
                r => new LyricsText(r.GetStringOrNull(0), r.GetStringOrNull(1)),
                ("@t", trackId));
            return rows.FirstOrDefault();
        }, cancellationToken);
    }

    /// <summary>
    /// Tells the screens that lyrics changed.
    /// </summary>
    public void NotifyChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
