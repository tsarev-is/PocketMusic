using System.Text.Json.Serialization;
using PocketMusic.Core.Presentation;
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
/// The copy the card acts on. It stays in place unless a later copy can replace a failed or unavailable download.
/// </param>
/// <param name="Alternatives">
/// The other copies («Другие копии»), the better first and the failed download last.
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
    /// Why the better copy is better: «официальнее» or «качество выше».
    /// </summary>
    public BetterCopyReason BetterReason { get; init; }

    /// <summary>
    /// Every copy of the card: the primary first, then the others.
    /// </summary>
    [JsonIgnore]
    public IEnumerable<NormalizedCopy> Copies => Alternatives.Prepend(Primary);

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
public sealed record AlbumCard(RawResult Raw, OwnedMark Owned)
{
    /// <summary>
    /// The original card identity when the search promotes another source to the top of the card.
    /// </summary>
    public string? InitialRef { get; init; }

    /// <summary>
    /// The card's stable key as sources arrive.
    /// </summary>
    [JsonIgnore]
    public string Key => InitialRef ?? Raw.Ref;

    /// <summary>
    /// Every source of the edition with what it has, the first shown first: «Soulseek · FLAC · 12/12». Empty for a card of one source
    /// read from an older session.
    /// </summary>
    // A session saved before this property existed reads it as null (source-generated JSON sets every init property).
    public IReadOnlyList<RawResult> Sources { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The number of tracks of the edition, when a source tells it.
    /// </summary>
    public int? Total { get; init; }

    /// <summary>
    /// The sources of the card; the result itself when the list is empty.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<RawResult> AllSources => Sources.Count > 0 ? Sources : [Raw];

    /// <summary>
    /// Whether at least one source has every track of the edition.
    /// </summary>
    [JsonIgnore]
    public bool Complete => Total is > 0 && AllSources.Any(s => s.TrackCount >= Total);
}

/// <summary>
/// A card of an artist.
/// </summary>
/// <param name="Raw">
/// The result.
/// </param>
/// <param name="Owned">
/// «в коллекции» or none.
/// </param>
public sealed record ArtistCard(RawResult Raw, OwnedMark Owned)
{
    /// <summary>
    /// The same artist in the other sources.
    /// </summary>
    // A session saved before this property existed reads it as null (source-generated JSON sets every init property).
    public IReadOnlyList<RawResult> Others { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The MBID of the artist, when the name has several artists in MusicBrainz and this row is one of them.
    /// </summary>
    public string? Mbid { get; init; }

    /// <summary>
    /// The country, the years and the note of the row («GB, 1985»), when the name has several artists in MusicBrainz.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>
    /// The type of that artist as MusicBrainz names it. The results stay on the screen and in the session when the language changes, so the
    /// word for it is chosen by <see cref="Note"/> when the row is shown.
    /// </summary>
    public string? ArtistType { get; init; }

    /// <summary>
    /// The disambiguation of the row in the language of the interface: «группа, GB, 1985».
    /// </summary>
    [JsonIgnore]
    public string Note => string.Join(", ", new[] { CachedRecordingIdentity.TypeName(ArtistType), Detail ?? "" }.Where(p => p.Length > 0));

    /// <summary>
    /// The fallback selected when the card first appears, saved with the search results.
    /// </summary>
    public PlaceholderArt? ArtworkFallback { get; init; }

    /// <summary>
    /// The artwork for this card and for the page it opens.
    /// </summary>
    [JsonIgnore]
    public PlaceholderArt Placeholder => ArtworkFallback ?? ArtworkPlaceholders.ForArtist(Raw.Title, Mbid, Raw.Source, Raw.Id);

    /// <summary>
    /// The key of the row: the reference, and the MBID of a disambiguated row.
    /// </summary>
    [JsonIgnore]
    public string Key => Mbid is null ? Raw.Ref : Raw.Ref + "#" + Mbid;

    /// <summary>
    /// Every source of the row.
    /// </summary>
    [JsonIgnore]
    public IEnumerable<RawResult> AllSources => Others.Prepend(Raw);
}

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
public sealed record SourceState(string Name, SourceStatus Status, SourceFailure? Failure, int Found)
{
    /// <summary>
    /// The ID of the source in references (<c>Soulseek</c>), or <see langword="null"/> in a session saved before it was kept.
    /// </summary>
    public string? Id { get; init; }

    /// <summary>
    /// Whether the source answered and found nothing: «ничего не найдено».
    /// </summary>
    [JsonIgnore]
    public bool Empty => Status == SourceStatus.Done && Found == 0;
}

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
    /// The copy that prompted the search, kept with the results so Retry can mark it again after restore.
    /// </summary>
    public SearchCopyOrigin? OpenedFrom { get; init; }

    /// <summary>
    /// The row that stood first on the screen when the results were saved. The offset alone does not find it in a long list: the heights of
    /// the rows above are not known after a restart.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResultAnchor? Anchor { get; init; }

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
    /// The number of cards: what «Поиск завершён: найдено N» counts.
    /// </summary>
    [JsonIgnore]
    public int CardCount => Artists.Count + Albums.Count + Tracks.Count;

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

    /// <summary>
    /// Whether the search itself broke off in the app before every source had answered. No source is to blame for that.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Interrupted { get; init; }

    /// <summary>
    /// Gets the same results after the search itself broke off.
    /// </summary>
    /// <returns>
    /// The cards that were found, and the sources that answered or found something: the others said nothing.
    /// </returns>
    public OnlineResults BrokenOff() => this with
    {
        Interrupted = true,
        Sources = Sources.Where(s => s.Status != SourceStatus.Searching || s.Found > 0)
            .Select(s => s.Status == SourceStatus.Searching ? s with { Status = SourceStatus.Done } : s).ToList(),
    };
}

/// <summary>
/// A row of the results and its place on the screen.
/// </summary>
/// <param name="Key">
/// The key of the row.
/// </param>
/// <param name="Top">
/// The distance from the top of the screen, in dp.
/// </param>
public sealed record ResultAnchor(string Key, double Top);
