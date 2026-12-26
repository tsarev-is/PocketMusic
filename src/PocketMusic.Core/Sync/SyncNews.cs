namespace PocketMusic.Core.Sync;

/// <summary>
/// What a connection of a paired device is for.
/// </summary>
internal enum SyncPurpose
{
    /// <summary>
    /// A sync of the library the owner has started.
    /// </summary>
    Library,

    /// <summary>
    /// The same sync, begun by the app itself.
    /// </summary>
    Quiet,

    /// <summary>
    /// The short talk: what plays, the listens, the mixes, the settings and the podcasts.
    /// </summary>
    Talk,

    /// <summary>
    /// The guest is the remote control of the player of the host for as long as the connection lasts.
    /// </summary>
    Remote,

    /// <summary>
    /// The guest leaves the connection with the host, which may become the remote control of its player at any time.
    /// </summary>
    Offer,
}

/// <summary>
/// The first word of a talk: what this side has and wants.
/// </summary>
/// <param name="Time">
/// Its clock.
/// </param>
/// <param name="PlaysAfter">
/// The last listen of the other side's journal it has, or -1 when it takes none.
/// </param>
/// <param name="LastPlay">
/// The last finished listen of its own journal.
/// </param>
/// <param name="PlaybackAt">
/// When something was played here last, 0 for never or when it does not share it.
/// </param>
internal sealed record SyncGreeting(long Time, long PlaysAfter, long LastPlay, long PlaybackAt)
{
    /// <summary>
    /// The generated lists it has.
    /// </summary>
    public MixHead[] Mixes { get; init; } = [];

    /// <summary>
    /// The runs, by who made them and when, it cannot take: most of their tracks never come here.
    /// </summary>
    public string[] Declined { get; init; } = [];

    /// <summary>
    /// Whether it takes and gives generated lists.
    /// </summary>
    public bool SharesMixes { get; init; }

    /// <summary>
    /// Whether it takes and gives what plays.
    /// </summary>
    public bool SharesPlayback { get; init; }

    /// <summary>
    /// Whether it is making generated lists right now or is about to.
    /// </summary>
    public bool IsMaking { get; init; }

    /// <summary>
    /// Whether its library has changed since the last sync of the two.
    /// </summary>
    public bool HasChanges { get; init; }

    /// <summary>
    /// Whether the last sync of the two left something undone here that can be done now.
    /// </summary>
    public bool WantsSync { get; init; }

    /// <summary>
    /// Up to where it knows the places in the episodes, as the other side has named it, empty for none; <c>null</c> when it does not ask.
    /// </summary>
    public string? EpisodesAfter { get; init; }
}

/// <summary>
/// One run of a generated list.
/// </summary>
/// <param name="List">
/// The generator.
/// </param>
/// <param name="Day">
/// The date of the run as the list writes it.
/// </param>
/// <param name="Made">
/// The device that made it and the moment by its clock: the same on every device that has this run.
/// </param>
internal sealed record MixHead(string List, string Day, string Made)
{
    public bool Remade { get; init; }

    public bool Provisional { get; init; }

    public bool Ready { get; init; }

    public bool Seen { get; init; }

    /// <summary>
    /// The moment it was made.
    /// </summary>
    internal long MadeAt => long.TryParse(Made.AsSpan(Made.IndexOf(':') + 1), out var at) ? at : 0;

    /// <summary>
    /// Tells which of two runs of the same list and day both devices keep. It does not depend on the side that asks.
    /// </summary>
    /// <param name="other">
    /// The other run.
    /// </param>
    /// <returns>
    /// Whether this one stays.
    /// </returns>
    internal bool Beats(MixHead other)
    {
        if (Made == other.Made)
            return false;
        if (Ready != other.Ready)
            return Ready;
        if (Provisional != other.Provisional)
            return !Provisional;
        if (Remade != other.Remade)
            return Remade;
        // What the owner has looked at does not change under their eyes; otherwise the one that was there first.
        if (!Remade && Seen != other.Seen)
            return Seen;
        return MadeAt != other.MadeAt ? MadeAt > other.MadeAt == Remade : string.CompareOrdinal(Made, other.Made) < 0;
    }
}

/// <summary>
/// The second word of a talk: what the other side is missing.
/// </summary>
internal sealed record SyncNews
{
    /// <summary>
    /// The tracks outside the library that the rest names by their ID.
    /// </summary>
    public NewsTrack[] Tracks { get; init; } = [];

    public NewsPlayback? Playback { get; init; }

    public NewsPlay[] Plays { get; init; } = [];

    /// <summary>
    /// The number of the last listen looked at; the next talk goes on after it.
    /// </summary>
    public long PlaysTo { get; init; }

    /// <summary>
    /// Whether there are more listens than fit into one word.
    /// </summary>
    public bool HasMore { get; init; }

    public NewsMix[] Mixes { get; init; } = [];

    public NewsSetting[] Settings { get; init; } = [];

    public NewsPodcast[] Podcasts { get; init; } = [];

    public NewsEpisode[] Episodes { get; init; } = [];

    /// <summary>
    /// Up to where the places in the episodes are told; the next talk goes on after it.
    /// </summary>
    public string? EpisodesTo { get; init; }

    /// <summary>
    /// The pairs of files the owner keeps as two tracks, each as its two SHA-256; <c>null</c> from version 1.0.0, which does not tell them.
    /// </summary>
    public string[]? Apart { get; init; }
}

/// <summary>
/// A track outside the library.
/// </summary>
internal sealed record NewsTrack(string Id, string Artist, string Title, long Length, string Version, string Styles)
{
    public string? Album { get; init; }

    public string? Mbid { get; init; }

    public string? Copy { get; init; }
}

/// <summary>
/// What a device played last. A track has the uid it has there or the ID of a network track.
/// </summary>
internal sealed record NewsPlayback(long At, bool IsPlaying, long Position, int Current, NewsEntry[] Entries)
{
    public bool Shuffle { get; init; }

    public int Seed { get; init; }

    public int Repeat { get; init; }

    public bool Ended { get; init; }

    public bool Autoplay { get; init; }

    // The owner cleared what follows: the queue stops after its track.
    public bool Stops { get; init; }

    public string? SourceType { get; init; }

    public string? SourceId { get; init; }

    public string? SourceTitle { get; init; }
}

internal sealed record NewsEntry(string? Uid, string? Net, int Part, int SourceIndex, string Surface, bool ByUser)
{
    /// <summary>
    /// Gets whether the entry came with the list the queue plays: then its reason and its thumbs are those of that list.
    /// </summary>
    public bool OfSource { get; init; }
}

/// <summary>
/// One listen, with what tells its value for the taste.
/// </summary>
internal sealed record NewsPlay(string Origin, long At, string? Uid, string? Net, long Started)
{
    public string Session { get; init; } = "";

    public int Zone { get; init; }

    public long? Ended { get; init; }

    public long Length { get; init; }

    public long Played { get; init; }

    public long Furthest { get; init; }

    public string? End { get; init; }

    public string Surface { get; init; } = "tracks";

    public bool ByUser { get; init; }

    public string Route { get; init; } = "unknown";

    public string? Ignore { get; init; }

    public string? Pause { get; init; }

    public bool Counted { get; init; }

    public double? Weight { get; init; }

    public string? Outcome { get; init; }

    public double Factor { get; init; }

    public bool LovedSkip { get; init; }

    public bool ReactionSkip { get; init; }

    public bool Excluded { get; init; }

    public string? List { get; init; }
}

/// <summary>
/// A whole run of a generated list.
/// </summary>
internal sealed record NewsMix(MixHead Head, NewsIssue[] Issues);

internal sealed record NewsIssue(int Slot, string From)
{
    public string? Hint { get; init; }

    public string? Subtitle { get; init; }

    public string[] Artists { get; init; } = [];

    public bool ColdStart { get; init; }

    public bool First { get; init; }

    public string? Model { get; init; }

    public byte[]? Center { get; init; }

    public string? Family { get; init; }

    public NewsRow[] Rows { get; init; } = [];
}

internal sealed record NewsRow(string? Uid, string? Net)
{
    public string? Offer { get; init; }

    public string? Reason { get; init; }

    /// <summary>
    /// The track the reason names.
    /// </summary>
    public string? ReasonTrack { get; init; }

    public string? Score { get; init; }
}

internal sealed record NewsSetting(string Key, string? Value, long At);

/// <summary>
/// A subscription, or the mark of one that was ended.
/// </summary>
internal sealed record NewsPodcast(string Feed, string Title, long At, bool Gone)
{
    /// <summary>
    /// The address the feed has moved to: it is the same subscription, not an ended one.
    /// </summary>
    public string? To { get; init; }
}

internal sealed record NewsEpisode(string Feed, string Guid, long Position, bool Played, long At);
