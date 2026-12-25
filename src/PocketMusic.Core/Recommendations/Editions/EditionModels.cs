using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// Why a list has no new edition.
/// </summary>
public enum EditionHint
{
    /// <summary>
    /// No edition was made yet.
    /// </summary>
    NotReady,

    /// <summary>
    /// «Открытия недели»: everything in the collection was heard.
    /// </summary>
    EverythingHeard,

    /// <summary>
    /// «Открытия недели»: what was not heard stood in the editions of the last four weeks.
    /// </summary>
    OfferedRecently,

    /// <summary>
    /// «Забытое любимое»: the history is shorter than three months.
    /// </summary>
    ShortHistory,

    /// <summary>
    /// «Забытое любимое»: nothing that was often played has been silent for long.
    /// </summary>
    NothingForgotten,

    /// <summary>
    /// The edition before had everything there is to choose from.
    /// </summary>
    NothingNew,

    /// <summary>
    /// «На повторе» and «Любимое, микс»: nothing was listened to yet.
    /// </summary>
    NoListens,

    /// <summary>
    /// «Радар релизов»: nothing new in a week.
    /// </summary>
    NoReleases,

    /// <summary>
    /// The mixes: no group of artists has enough tracks.
    /// </summary>
    SmallCollection,

    /// <summary>
    /// «Настроение недели»: nothing that sounded in seven days has a description of its sound.
    /// </summary>
    NoSoundOfWeek,

    /// <summary>
    /// «Сейчас подходит»: too few listens at this time of such days.
    /// </summary>
    QuietSlot,
}

/// <summary>
/// What happened to something offered from outside the collection.
/// </summary>
public enum OfferStatus
{
    /// <summary>
    /// It stands in the list.
    /// </summary>
    Offered,

    /// <summary>
    /// No source has a copy: it is not shown.
    /// </summary>
    Missing,

    /// <summary>
    /// «В желаемое».
    /// </summary>
    Saved,

    /// <summary>
    /// The download was queued.
    /// </summary>
    Queued,

    /// <summary>
    /// «Не интересно»: it is never offered again.
    /// </summary>
    Dismissed,
}

/// <summary>
/// An artist or a release outside the collection.
/// </summary>
/// <param name="Id">
/// <c>release_offer.id</c>, 0 before it is stored.
/// </param>
/// <param name="Key">
/// What it is, in the form of <c>release_offer.key</c>.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Title">
/// The release, or <see langword="null"/> for an artist.
/// </param>
public sealed record ReleaseOffer(long Id, string Key, string Artist, string? Title)
{
    /// <summary>
    /// The artist of MusicBrainz.
    /// </summary>
    public string? ArtistMbid { get; init; }

    /// <summary>
    /// The artist of the library, when it is there.
    /// </summary>
    public long? ArtistId { get; init; }

    /// <summary>
    /// The first release date, in the precision the source knows it.
    /// </summary>
    public string? Date { get; init; }

    /// <summary>
    /// The public page of the release, when the source gave one.
    /// </summary>
    public string? Url { get; init; }

    /// <summary>
    /// The copy whose fragment can be played, as the search found it.
    /// </summary>
    public Sources.RawResult? Copy { get; init; }

    /// <summary>
    /// Why it is offered.
    /// </summary>
    public Explanation? Reason { get; init; }

    /// <summary>
    /// Its score among the others.
    /// </summary>
    public double Score { get; init; }

    /// <summary>
    /// What happened to it.
    /// </summary>
    public OfferStatus Status { get; init; }

    /// <summary>
    /// The download, when there is one.
    /// </summary>
    public long? JobId { get; init; }

    /// <summary>
    /// A track of the release the owner asked for, once that edition is in the collection whole.
    /// </summary>
    public long? OwnedTrackId { get; init; }

    /// <summary>
    /// The row of the journal of shown recommendations.
    /// </summary>
    public long? ExposureId { get; init; }

    /// <summary>
    /// The release group of MusicBrainz, when the key names one.
    /// </summary>
    public string? ReleaseGroup => Key.StartsWith(ReleaseGroupPrefix, StringComparison.Ordinal) ? Key[ReleaseGroupPrefix.Length..] : null;

    internal const string ReleaseGroupPrefix = "mbrg:";
    internal const string ArtistPrefix = "mbid:";
    internal const string BandcampPrefix = "bandcamp:";
}

/// <summary>
/// One row of an edition that is being made: a track of the library or an offer.
/// </summary>
/// <param name="Entry">
/// The score and the reason.
/// </param>
/// <param name="RecordingId">
/// The recording of the track, 0 for an offer.
/// </param>
/// <param name="Offer">
/// The release outside the collection.
/// </param>
internal sealed record DraftRow(ExposureEntry Entry, long RecordingId, ReleaseOffer? Offer = null);

/// <summary>
/// An edition before it is written.
/// </summary>
/// <param name="List">
/// The list.
/// </param>
/// <param name="Slot">
/// The number of a mix, 0 for the others.
/// </param>
/// <param name="Day">
/// The day of the edition.
/// </param>
/// <param name="Rows">
/// Its rows; none when there was nothing to choose from.
/// </param>
internal sealed record EditionDraft(EditionList List, int Slot, DateOnly Day, IReadOnlyList<DraftRow> Rows)
{
    internal EditionHint? Hint { get; init; }

    /// <summary>
    /// The hour of an edition of a list that comes out several times a day, otherwise the hour of the list.
    /// </summary>
    internal int Hour { get; init; } = List.Hour;

    internal DateTime At => Day.ToDateTime(new TimeOnly(Hour, 0));

    internal string? Subtitle { get; init; }

    internal IReadOnlyList<long> Artists { get; init; } = [];

    internal bool ColdStart { get; init; }

    /// <summary>
    /// The facet of the taste a mix is made of: the version of the models and the middle.
    /// </summary>
    internal (string Model, float[] Center)? Facet { get; init; }

    /// <summary>
    /// The kind of music a mix keeps to, or <see langword="null"/> for the other lists.
    /// </summary>
    internal GenreFamily? Family { get; init; }

    /// <summary>
    /// The mixes are made by the sound for the first time.
    /// </summary>
    internal bool FirstBySound { get; init; }

    /// <summary>
    /// The data it needs of this day did not arrive: it may be made again until it is out.
    /// </summary>
    internal bool Provisional { get; init; }
}

/// <summary>
/// A release as an edition showed it when it came out, whatever later editions learn about it.
/// </summary>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Title">
/// The release.
/// </param>
/// <param name="Date">
/// The first release date.
/// </param>
internal sealed record OfferSnapshot(string Artist, string? Title, string? Date);

/// <summary>
/// A row of an edition on the screen.
/// </summary>
/// <param name="Position">
/// The place in the edition.
/// </param>
/// <param name="TrackId">
/// The track, or <see langword="null"/> for an offer.
/// </param>
/// <param name="Offer">
/// The release outside the collection.
/// </param>
/// <param name="Reason">
/// Why it stands here.
/// </param>
public sealed record EditionRow(int Position, long? TrackId, ReleaseOffer? Offer, Explanation? Reason)
{
    /// <summary>
    /// The title as the library shows it.
    /// </summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>
    /// The artists.
    /// </summary>
    public string Artist { get; init; } = string.Empty;

    /// <summary>
    /// The album.
    /// </summary>
    public string? Album { get; init; }

    /// <summary>
    /// The length, 0 when unknown.
    /// </summary>
    public long DurationMs { get; init; }

    /// <summary>
    /// The hash of the cover.
    /// </summary>
    public string? Cover { get; init; }

    /// <summary>
    /// The stable ID of a track outside the collection, which plays by a stream; <see cref="TrackId"/> is its negative number then.
    /// </summary>
    public string? NetworkId { get; init; }

    /// <summary>
    /// The track has a file, or a stream: «Играть» takes it.
    /// </summary>
    public bool Playable { get; init; }

    /// <summary>
    /// The owner answered with «Меньше такого» after the edition came out: the row is grey and passed over, and only a press on it plays it.
    /// </summary>
    public bool Disliked { get; init; }

    /// <summary>
    /// The owner excluded an artist of the row after the edition came out: it is passed over like a disliked one.
    /// </summary>
    public bool Excluded { get; init; }

    /// <summary>
    /// The app does not play the row by itself.
    /// </summary>
    public bool PassedOver => Disliked || Excluded;
}

/// <summary>
/// An edition as it came out.
/// </summary>
/// <param name="Id">
/// <c>generated_issue.id</c>.
/// </param>
/// <param name="List">
/// The list.
/// </param>
/// <param name="Slot">
/// The slot of a mix, which stays with it from edition to edition; 0 for the others.
/// </param>
/// <param name="Day">
/// The day it came out.
/// </param>
/// <param name="Rows">
/// Its rows.
/// </param>
public sealed record Edition(long Id, EditionList List, int Slot, DateOnly Day, IReadOnlyList<EditionRow> Rows)
{
    /// <summary>
    /// The number the mix is called by now (<see cref="MixNumbers"/>); its slot until the store tells it.
    /// </summary>
    public int Number { get; init; } = Slot;

    /// <summary>
    /// «Микс 2»; an edition of «Настроение недели» has a name of its own, «Медленные вечера · пост-рок».
    /// </summary>
    public string Title => List == EditionCatalog.WeeklyMood && !string.IsNullOrEmpty(Subtitle) ? WeekMood.Localize(Subtitle) : List.TitleOf(Number);

    /// <summary>
    /// The hour of an edition of a list that comes out several times a day, <see langword="null"/> for the others.
    /// </summary>
    public int? Hour { get; init; }

    /// <summary>
    /// «Инди-рок · X, Y и Z» of a mix, the name of «Настроение недели».
    /// </summary>
    public string? Subtitle
    {
        get => List == EditionCatalog.Mix ? MixSubtitle.Display(field) : field;
        init;
    }

    /// <summary>
    /// It was made while there were too few listens for the taste.
    /// </summary>
    public bool ColdStart { get; init; }

    /// <summary>
    /// It belongs to the first mixes made by the sound.
    /// </summary>
    public bool FirstBySound { get; init; }

    /// <summary>
    /// The playlist the queue plays, while the app keeps one for the edition.
    /// </summary>
    public long? PlaylistId { get; init; }

    /// <summary>
    /// The edition before this one, for «Прошлый выпуск»; none for the first one.
    /// </summary>
    public long? PreviousId { get; init; }
}

/// <summary>
/// What a list shows now.
/// </summary>
/// <param name="List">
/// The list.
/// </param>
/// <param name="Slot">
/// The slot of a mix, which stays with it from edition to edition; 0 for the others.
/// </param>
/// <param name="IssueId">
/// The edition, or <see langword="null"/> when the hint stands in its place.
/// </param>
/// <param name="Hint">
/// Why there is no edition.
/// </param>
public sealed record EditionState(EditionList List, int Slot, long? IssueId, EditionHint? Hint)
{
    /// <summary>
    /// The number the mix is called by now (<see cref="MixNumbers"/>); its slot until the store tells it.
    /// </summary>
    public int Number { get; init; } = Slot;

    /// <summary>
    /// The edition that should be out is not ready: «обновление задержалось».
    /// </summary>
    public bool Delayed { get; init; }

    /// <summary>
    /// The owner has neither opened nor played this edition.
    /// </summary>
    public bool IsNew { get; init; }

    /// <summary>
    /// The day of the edition.
    /// </summary>
    public DateOnly? Day { get; init; }

    /// <summary>
    /// The day of the next one.
    /// </summary>
    public DateOnly Next { get; init; }

    /// <summary>
    /// The hour of the edition, for a list that comes out several times a day.
    /// </summary>
    public int? Hour { get; init; }

    /// <summary>
    /// The hour of the next one, for a list that comes out several times a day.
    /// </summary>
    public int? NextHour { get; init; }

    /// <summary>
    /// The style and the artists of a mix.
    /// </summary>
    public string? Subtitle
    {
        get => List == EditionCatalog.Mix ? MixSubtitle.Display(field) : field;
        init;
    }

    /// <summary>
    /// Whether it was made before the app knew the taste.
    /// </summary>
    public bool ColdStart { get; init; }

    /// <summary>
    /// Whether it belongs to the first mixes made by the sound.
    /// </summary>
    public bool FirstBySound { get; init; }

    /// <summary>
    /// The last edition that had tracks, to open it from the hint.
    /// </summary>
    public long? LastIssueId { get; init; }

    /// <summary>
    /// «Микс 2».
    /// </summary>
    public string Title => List.TitleOf(Number);
}
