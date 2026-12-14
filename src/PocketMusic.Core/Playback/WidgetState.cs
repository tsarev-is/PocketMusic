using PocketMusic.Core.Presentation;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The launcher projection of playback. Position changes do not affect its equality.
/// </summary>
/// <param name="TrackId">
/// The selected track, absent when the queue is empty or another source plays.
/// </param>
/// <param name="Title">
/// The displayed title, or null to show the empty prompt.
/// </param>
/// <param name="Artist">
/// The artist when known.
/// </param>
/// <param name="ArtworkHash">
/// The local thumbnail cache key.
/// </param>
/// <param name="ReleaseId">
/// The album used to select a consistent placeholder.
/// </param>
/// <param name="IsPlaying">
/// Whether the transport should offer pause.
/// </param>
/// <param name="Liked">
/// The heart shown to the owner, or null while unavailable.
/// </param>
public sealed record WidgetState(long? TrackId, string? Title, string? Artist, string? ArtworkHash,
    long? ReleaseId, bool IsPlaying, bool? Liked)
{
    /// <summary>
    /// The prompt shown before a track has been selected.
    /// </summary>
    public static WidgetState Empty { get; } = new(null, null, null, null, null, false, null);

    /// <summary>
    /// The cover used when artwork is missing or still being prepared.
    /// </summary>
    public PlaceholderArt Placeholder => TrackId is { } id ? ArtworkPlaceholders.ForTrack(id, ReleaseId) : PlaceholderArt.CoverBlue;

    /// <summary>
    /// Whether the widget represents a selection in the library queue.
    /// </summary>
    public bool HasQueue => TrackId.HasValue;

    /// <summary>
    /// Whether previous can act on the displayed track.
    /// </summary>
    public bool CanSkip { get; init; } = TrackId.HasValue;

    /// <summary>
    /// Whether there is another track or station to go to.
    /// </summary>
    public bool CanSkipNext { get; init; }

    /// <summary>
    /// Whether the heart has a known action on a library track.
    /// </summary>
    public bool CanLike => HasQueue && Liked.HasValue;

    /// <summary>
    /// Whether a tap opens Now Playing. The empty prompt opens Home.
    /// </summary>
    public bool OpensPlayer => Title is not null;

    /// <summary>
    /// Projects the current selection without exposing a saved queue behind another source.
    /// </summary>
    /// <param name="state">
    /// Current playback state.
    /// </param>
    /// <param name="track">
    /// Metadata from the player window, used only if its ID matches the selection.
    /// </param>
    /// <param name="liked">
    /// The session's current favorite state, if known.
    /// </param>
    /// <returns>
    /// The visible state of the widget.
    /// </returns>
    public static WidgetState From(PlaybackState state, PlaybackTrack? track, bool? liked)
    {
        if (!state.IsQueueActive)
        {
            if (state.Radio is { } radio)
                return Empty with
                {
                    Title = radio.Station.Name, Artist = radio.NowPlaying?.Display, IsPlaying = radio.Wanted,
                    CanSkip = radio.CanSkip, CanSkipNext = radio.CanSkip,
                };
            if (state.Episode is { } episode)
                return Empty with { Title = episode.Title, Artist = episode.Show, IsPlaying = state.IsPlaying };
            return Empty with { Title = state.Preview?.Title, Artist = state.Preview?.Artist, IsPlaying = state.IsPlaying };
        }

        if (state.Queue.Current is not { } entry)
            return Empty;

        if (track?.TrackId != entry.TrackId)
            track = null;
        return new(entry.TrackId, track?.Title ?? string.Empty, track?.Artist, track?.ArtworkHash,
            track?.ReleaseId, state.IsPlaying, liked) { CanSkipNext = state.Queue.CanSkipNext };
    }
}
