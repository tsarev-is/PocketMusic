using PocketMusic.Core.Library;
using PocketMusic.Core.Lyrics;

namespace PocketMusic.Player;

/// <summary>
/// Catalogue facts «Сейчас играет» needs beyond the playback state: the file, the artist to go to, the lyrics.
/// </summary>
public interface ITrackFacts
{
    /// <summary>
    /// Raised when lyrics were added or removed for some tracks.
    /// </summary>
    event EventHandler? LyricsChanged;

    /// <summary>
    /// Reads the file facts of a track.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The facts, or <see langword="null"/>.
    /// </returns>
    Task<TrackFileDetails?> GetDetailsAsync(long trackId);

    /// <summary>
    /// Finds the artists of a track.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The artists in the order of the credit.
    /// </returns>
    Task<IReadOnlyList<TrackArtist>> GetArtistsAsync(long trackId);

    /// <summary>
    /// Reads the lyrics of a track.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The lyrics, or <see langword="null"/>.
    /// </returns>
    Task<LyricsText?> GetLyricsAsync(long trackId);

    /// <summary>
    /// Lists the playlists of the owner that hold a track.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The playlists; empty when the track is in none.
    /// </returns>
    Task<IReadOnlyList<TrackPlaylist>> GetPlaylistsAsync(long trackId) => Task.FromResult<IReadOnlyList<TrackPlaylist>>([]);

    /// <summary>
    /// Reads what is known about the lyrics of a track: the text, or why there is none.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The state.
    /// </returns>
    async Task<LyricsState> GetLyricsStateAsync(long trackId)
    {
        var text = await GetLyricsAsync(trackId);
        return text is { Exists: true } ? new LyricsState(text.IsSynced ? LyricsOutcome.Synced : LyricsOutcome.Plain, text) : LyricsState.Unchecked;
    }
}

/// <summary>
/// Facts from the library database.
/// </summary>
public sealed class LibraryTrackFacts : ITrackFacts, IDisposable
{
    private readonly ShellQueries _queries;
    private readonly ILyricsSource _lyrics;

    /// <summary>
    /// Creates the facts source.
    /// </summary>
    /// <param name="queries">
    /// Shell queries.
    /// </param>
    /// <param name="lyrics">
    /// Lyrics of the catalogue.
    /// </param>
    public LibraryTrackFacts(ShellQueries queries, ILyricsSource lyrics)
    {
        _queries = queries;
        _lyrics = lyrics;
        _lyrics.Changed += OnLyricsChanged;
    }

    /// <inheritdoc />
    public event EventHandler? LyricsChanged;

    /// <inheritdoc />
    public Task<TrackFileDetails?> GetDetailsAsync(long trackId) => _queries.GetTrackDetailsAsync(trackId);

    /// <inheritdoc />
    public Task<IReadOnlyList<TrackArtist>> GetArtistsAsync(long trackId) => _queries.GetArtistsAsync(trackId);

    /// <inheritdoc />
    public Task<LyricsText?> GetLyricsAsync(long trackId) => _lyrics.GetAsync(trackId);

    /// <inheritdoc />
    public Task<LyricsState> GetLyricsStateAsync(long trackId) => _lyrics.GetStateAsync(trackId);

    /// <inheritdoc />
    public Task<IReadOnlyList<TrackPlaylist>> GetPlaylistsAsync(long trackId) => _queries.GetPlaylistsOfTrackAsync(trackId);

    /// <inheritdoc />
    public void Dispose()
    {
        _lyrics.Changed -= OnLyricsChanged;
    }

    private void OnLyricsChanged(object? sender, EventArgs e)
    {
        LyricsChanged?.Invoke(this, EventArgs.Empty);
    }
}
