using PocketMusic.Core.Text;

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
    /// The track is not in the collection and plays by a stream: the row carries the mark of the network, and its length stands in the second line.
    /// </summary>
    public bool FromNetwork { get; init; }

    /// <summary>
    /// What the owner has said about the track, when the list passes over it for that: the row is grey, and a press still plays it.
    /// </summary>
    public string? Disliked { get; init; }

    /// <summary>
    /// Whether the owner has said it by excluding an artist of the track.
    /// </summary>
    public bool Excluded { get; init; }

    /// <summary>
    /// Gets secondary text for the current placement and availability.
    /// </summary>
    public string Subtitle => Status ?? UnavailableReason ?? (Variant == RowVariant.Album
        ? Artist == AlbumArtist ? "" : Artist
        : TextFormat.JoinParts(Disliked, Artist, !FromNetwork ? Album : Duration > TimeSpan.Zero ? TextFormat.TrackTime(Duration) : null));

    /// <summary>
    /// Gets the complete accessibility label for the playback action.
    /// </summary>
    public string Speech => TrackSpeech.Format(Title, Artist, Duration, State, UnavailableReason) + (Disliked is null ? "" : ", " + (State != TrackState.Idle ? Disliked : Excluded ? Resources.CoreStrings.Speech_Excluded : Resources.CoreStrings.Speech_Disliked)) + (FromNetwork ? ", " + Resources.CoreStrings.Speech_FromNetwork : "") + (Status is null ? "" : ", " + Status);
}
