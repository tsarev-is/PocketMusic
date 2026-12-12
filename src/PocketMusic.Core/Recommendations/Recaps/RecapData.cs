namespace PocketMusic.Core.Recommendations.Recaps;

/// <summary>
/// A place in a top.
/// </summary>
/// <param name="Id">
/// The artist, the album or the track.
/// </param>
/// <param name="Plays">
/// Counted listens.
/// </param>
/// <param name="PlayedMs">
/// The time it sounded.
/// </param>
public sealed record RecapEntry(long Id, long Plays, long PlayedMs)
{
    /// <summary>
    /// The copies that took the place of a track when duplicates were merged, the last one in force; <see langword="null"/> for a track
    /// that stands for itself. The undo of a merge takes its step back.
    /// </summary>
    public IReadOnlyList<long>? Moved { get; init; }

    /// <summary>
    /// The track that stands here now.
    /// </summary>
    internal long Current => Moved is { Count: > 0 } moved ? moved[^1] : Id;
}

/// <summary>
/// The time a genre sounded. The library has no IDs for genres: the name in the tags is what tells them apart.
/// </summary>
/// <param name="Genre">
/// The genre as the tags spell it.
/// </param>
/// <param name="PlayedMs">
/// The time.
/// </param>
public sealed record RecapGenre(string Genre, long PlayedMs);

/// <summary>
/// The saved numbers of a recap (<c>recap.payload_json</c>). Artists, albums and tracks are IDs: their names are read when the recap opens.
/// </summary>
/// <param name="PlayedMs">
/// Everything that sounded.
/// </param>
/// <param name="Plays">
/// Counted listens.
/// </param>
/// <param name="Days">
/// Days with at least one counted listen.
/// </param>
public sealed record RecapData(long PlayedMs, long Plays, int Days)
{
    /// <summary>
    /// The fewest counted listens of a month with tops and a playlist.
    /// </summary>
    public const int MonthMinimum = 10;

    /// <summary>
    /// The fewest counted listens of a year with tops and a playlist.
    /// </summary>
    public const int YearMinimum = 50;

    /// <summary>
    /// There were too few listens for tops: a month has one card, a year only the cards with numbers.
    /// </summary>
    public bool Few { get; init; }

    /// <summary>
    /// The most days in a row with a counted listen.
    /// </summary>
    public int Streak { get; init; }

    /// <summary>
    /// The first places among the artists.
    /// </summary>
    public IReadOnlyList<RecapEntry> Artists { get; init; } = [];

    /// <summary>
    /// The first places among the albums.
    /// </summary>
    public IReadOnlyList<RecapEntry> Albums { get; init; } = [];

    /// <summary>
    /// The tracks of the playlist in their order: 25 of a month, 100 of a year.
    /// </summary>
    public IReadOnlyList<RecapEntry> Tracks { get; init; } = [];

    /// <summary>
    /// The artists whose first counted listen ever is in the period, the most played first.
    /// </summary>
    public IReadOnlyList<long> NewArtists { get; init; } = [];

    /// <summary>
    /// The listens of the period (<c>play_event.id</c>) that had not ended when it was counted: once one ends, the recap is counted again.
    /// </summary>
    public IReadOnlyList<long> Unfinished { get; init; } = [];

    /// <summary>
    /// The day with the most music.
    /// </summary>
    public DateOnly? BestDay { get; init; }

    /// <summary>
    /// The time it sounded on that day.
    /// </summary>
    public long BestDayMs { get; init; }

    /// <summary>
    /// The three main genres by time.
    /// </summary>
    public IReadOnlyList<RecapGenre> Genres { get; init; } = [];

    /// <summary>
    /// The time of each month of a year from January; empty for a month.
    /// </summary>
    public IReadOnlyList<long> Months { get; init; } = [];
}
