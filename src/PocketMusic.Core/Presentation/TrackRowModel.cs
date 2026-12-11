namespace PocketMusic.Core.Presentation;

/// <summary>
/// Contains metadata and playback state for displaying and announcing one track.
/// </summary>
public sealed record TrackRowModel(string Title, string Artist, string Album, TimeSpan Duration,
    RowVariant Variant = RowVariant.Library, TrackState State = TrackState.Idle, string? UnavailableReason = null,
    string? AlbumArtist = null, int Number = 1, IReadOnlyList<string>? Badges = null)
{
    /// <summary>
    /// Whether a swipe can append this track to the playback queue.
    /// </summary>
    public bool CanQueue { get; init; } = true;

    /// <summary>
    /// The current download or availability status displayed below the title.
    /// </summary>
    public string? Status { get; init; }

    /// <summary>
    /// Gets secondary text for the current placement and availability.
    /// </summary>
    public string Subtitle => Status ?? UnavailableReason ?? (Variant == RowVariant.Album
        ? (Artist == AlbumArtist ? "" : Artist) : $"{Artist} · {Album}");

    /// <summary>
    /// Gets the complete accessibility label for the playback action.
    /// </summary>
    public string Speech => TrackSpeech.Format(Title, Artist, Duration, State, UnavailableReason) + (Status is null ? "" : ", " + Status);
}
