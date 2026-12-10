using System.Text.Json.Serialization;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// Whether a result is already in the collection.
/// </summary>
public enum OwnedState
{
    /// <summary>
    /// Not in the collection: no mark.
    /// </summary>
    No,

    /// <summary>
    /// In the collection: «есть» (an artist: «в коллекции»).
    /// </summary>
    Yes,

    /// <summary>
    /// Some of the tracks of an album: «7 из 10».
    /// </summary>
    Partial,
}

/// <summary>
/// The mark «есть» of a result.
/// </summary>
/// <param name="State">
/// The state.
/// </param>
/// <param name="TrackId">
/// The track of the collection for a track that is there.
/// </param>
/// <param name="Have">
/// The tracks of the album in the collection.
/// </param>
/// <param name="Total">
/// The tracks of the album, or 0 when the number is not known.
/// </param>
public sealed record OwnedMark(OwnedState State, long? TrackId = null, int Have = 0, int Total = 0)
{
    /// <summary>
    /// No mark.
    /// </summary>
    public static OwnedMark None { get; } = new(OwnedState.No);
}

/// <summary>
/// A card of a recording: the copies of one recording in one place.
/// </summary>
/// <param name="ClusterId">
/// The identity of the card, fixed at the first show.
/// </param>
/// <param name="Primary">
/// The copy the card acts on: fixed at the first show, never replaced by a later one.
/// </param>
/// <param name="Alternatives">
/// The other copies («Другие копии»), the better first.
/// </param>
/// <param name="HasBetterCopy">
/// Whether a copy better than the primary came after the first show: «Есть копия лучше».
/// </param>
/// <param name="Owned">
/// The mark «есть».
/// </param>
public sealed record TrackCard(string ClusterId, NormalizedCopy Primary, IReadOnlyList<NormalizedCopy> Alternatives, bool HasBetterCopy, OwnedMark Owned)
{
    /// <summary>
    /// The version of the recording.
    /// </summary>
    [JsonIgnore]
    public RecordingVersion Version => Primary.Version;

    /// <summary>
    /// Whether the duration is known: when not, the card says «длительность не проверена».
    /// </summary>
    [JsonIgnore]
    public bool DurationChecked => Primary.Raw.DurationMs is not null;

    /// <summary>
    /// Whether the primary copy is an official one.
    /// </summary>
    [JsonIgnore]
    public bool Official => Primary.Raw.Officiality >= 0.8;
}

/// <summary>
/// A card of an album.
/// </summary>
/// <param name="Raw">
/// The result.
/// </param>
/// <param name="Owned">
/// The mark: «есть», «7 из 10» or none.
/// </param>
public sealed record AlbumCard(RawResult Raw, OwnedMark Owned);

/// <summary>
/// A card of an artist.
/// </summary>
/// <param name="Raw">
/// The result.
/// </param>
/// <param name="Owned">
/// «в коллекции» or none.
/// </param>
public sealed record ArtistCard(RawResult Raw, OwnedMark Owned);

/// <summary>
/// How one source stands in a search.
/// </summary>
public enum SourceStatus
{
    /// <summary>
    /// The source is still answering.
    /// </summary>
    Searching,

    /// <summary>
    /// The source answered.
    /// </summary>
    Done,

    /// <summary>
    /// The source could not answer.
    /// </summary>
    Failed,
}

/// <summary>
/// The line of one source under the results.
/// </summary>
/// <param name="Name">
/// «YouTube Music».
/// </param>
/// <param name="Status">
/// The status.
/// </param>
/// <param name="Failure">
/// Why it failed.
/// </param>
/// <param name="Found">
/// The number of results it gave.
/// </param>
public sealed record SourceState(string Name, SourceStatus Status, SourceFailure? Failure, int Found);

/// <summary>
/// An immutable picture of the results of one search. A snapshot never reorders cards that an earlier snapshot showed.
/// </summary>
/// <param name="Sequence">
/// The number of the search.
/// </param>
/// <param name="Query">
/// The searched text.
/// </param>
/// <param name="Artists">
/// The artists.
/// </param>
/// <param name="Albums">
/// The albums.
/// </param>
/// <param name="Tracks">
/// The recordings.
/// </param>
/// <param name="Sources">
/// The state of each source.
/// </param>
public sealed record OnlineResults(
    long Sequence,
    string Query,
    IReadOnlyList<ArtistCard> Artists,
    IReadOnlyList<AlbumCard> Albums,
    IReadOnlyList<TrackCard> Tracks,
    IReadOnlyList<SourceState> Sources)
{
    /// <summary>
    /// The results of nothing.
    /// </summary>
    public static OnlineResults Empty { get; } = new(0, string.Empty, [], [], [], []);

    /// <summary>
    /// Whether any source is still answering: «Ищем ещё».
    /// </summary>
    [JsonIgnore]
    public bool Searching => Sources.Any(s => s.Status == SourceStatus.Searching);

    /// <summary>
    /// Whether there is no card.
    /// </summary>
    [JsonIgnore]
    public bool HasCards => Artists.Count + Albums.Count + Tracks.Count > 0;

    /// <summary>
    /// Whether every source answered and none gave a result: «Ничего не найдено».
    /// </summary>
    [JsonIgnore]
    public bool NothingFound => !HasCards && Sources.Count > 0 && Sources.All(s => s.Status == SourceStatus.Done);

    /// <summary>
    /// Whether every source failed and there is nothing to show.
    /// </summary>
    [JsonIgnore]
    public bool AllFailed => !HasCards && Sources.Count > 0 && Sources.All(s => s.Status == SourceStatus.Failed);

    /// <summary>
    /// Gets the same results with no source still searching: how saved results are shown after the app was closed.
    /// </summary>
    /// <returns>
    /// The results; a source that was still searching counts as done.
    /// </returns>
    public OnlineResults Settled() => this with
    {
        Sources = Sources.Select(s => s.Status == SourceStatus.Searching ? s with { Status = SourceStatus.Done } : s).ToList(),
    };
}
