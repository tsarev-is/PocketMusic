namespace PocketMusic.Core.Presentation;

/// <summary>
/// Contains metadata and playback state for displaying and announcing one track.
/// </summary>
public sealed record TrackRowModel(string Title, string Artist, string Album, TimeSpan Duration,
    RowVariant Variant = RowVariant.Library, TrackState State = TrackState.Idle, string? UnavailableReason = null,
    string? AlbumArtist = null, int Number = 1, IReadOnlyList<string>? Badges = null)
{
    /// <summary>
    /// Gets secondary text for the current placement and availability.
    /// </summary>
    public string Subtitle => UnavailableReason ?? (Variant == RowVariant.Album
        ? (Artist == AlbumArtist ? "" : Artist) : $"{Artist} · {Album}");

    /// <summary>
    /// Gets the complete accessibility label for the playback action.
    /// </summary>
    public string Speech => TrackSpeech.Format(Title, Artist, Duration, State, UnavailableReason);
}
