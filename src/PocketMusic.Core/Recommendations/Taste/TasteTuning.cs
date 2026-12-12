namespace PocketMusic.Core.Recommendations.Taste;

/// <summary>
/// A kind of event that tells the owner's taste.
/// </summary>
public enum TasteSignalKind
{
    /// <summary>
    /// ♥.
    /// </summary>
    Like,

    /// <summary>
    /// «Меньше такого» on the track itself.
    /// </summary>
    LessLike,

    /// <summary>
    /// «Меньше такого», as it counts for the artist and the styles of the track.
    /// </summary>
    LessLikeRelated,

    /// <summary>
    /// «Больше такого», for the artist and the styles of the track.
    /// </summary>
    MoreLike,

    /// <summary>
    /// «Не сейчас».
    /// </summary>
    NotNow,

    /// <summary>
    /// The owner put the track into a playlist of their own.
    /// </summary>
    PlaylistAdd,

    /// <summary>
    /// The owner downloaded the track from a recommendation.
    /// </summary>
    Download,

    /// <summary>
    /// The owner moved the track to the trash.
    /// </summary>
    Removed,

    /// <summary>
    /// The track sounded to its end.
    /// </summary>
    Finished,

    /// <summary>
    /// 60 to 90 % of the track sounded.
    /// </summary>
    LateSkip,

    /// <summary>
    /// An early skip of a track the app put on.
    /// </summary>
    EarlySkipAutomatic,

    /// <summary>
    /// An early skip of a track the owner chose.
    /// </summary>
    EarlySkipManual,

    /// <summary>
    /// An early skip of a loved track: the wrong mood, not a change of taste.
    /// </summary>
    LovedSkip,

    /// <summary>
    /// The track was finished again in one session.
    /// </summary>
    Repeat,
}

/// <summary>
/// How one kind of signal counts.
/// </summary>
/// <param name="Reward">
/// From −1 (does not like) to +1 (likes).
/// </param>
/// <param name="Weight">
/// How many observations it is worth.
/// </param>
/// <param name="HalfLifeDays">
/// After how many days half of the weight is left.
/// </param>
/// <param name="ShortTermOnly">
/// The signal counts only for the profile of the last days.
/// </param>
/// <param name="Own">
/// The signal is about the track and says nothing about its artist, release and styles.
/// </param>
public readonly record struct SignalWeight(double Reward, double Weight, double HalfLifeDays, bool ShortTermOnly = false, bool Own = false);

/// <summary>
/// The constants of the taste.
/// </summary>
public static class TasteTuning
{
    /// <summary>
    /// From this share of the track on, the listen is finished.
    /// </summary>
    public const double FinishedShare = 0.9;

    /// <summary>
    /// From this share of the track on, a skip is late.
    /// </summary>
    public const double LateSkipShare = 0.6;

    /// <summary>
    /// A skip before this many milliseconds sounded is early.
    /// </summary>
    public const long EarlySkipMs = 30_000;

    /// <summary>
    /// Skips in a row, each before this many milliseconds, are leafing through.
    /// </summary>
    public const long FastSkipMs = 3_000;

    /// <summary>
    /// What a skip of leafing through is worth.
    /// </summary>
    public const double FastSkipFactor = 0.3;

    /// <summary>
    /// What an early skip in «Открытия недели» is worth: there it is expected.
    /// </summary>
    public const double DiscoverySkipFactor = 0.6;

    /// <summary>
    /// Above this affinity a track that gave a positive signal of its own is loved.
    /// </summary>
    public const double LovedAffinity = 0.8;

    /// <summary>
    /// Pseudo-observations of the prior of a track and a release.
    /// </summary>
    public const double TrackPrior = 2;

    /// <summary>
    /// Pseudo-observations of the prior of an artist and a style.
    /// </summary>
    public const double ArtistPrior = 3;

    /// <summary>
    /// What standing in the library adds to the prior of a track.
    /// </summary>
    public const double LibraryBonus = 0.2;

    /// <summary>
    /// The highest prior: no track is loved before it sounded.
    /// </summary>
    public const double MaxPrior = 0.95;

    /// <summary>
    /// How much a signal counts for an artist who is a guest or a remixer on the recording.
    /// </summary>
    public const double GuestShare = 0.5;

    /// <summary>
    /// Half-life of the short-term profile.
    /// </summary>
    public const double ShortHalfLifeDays = 2;

    /// <summary>
    /// The short-term profile looks at this many last days.
    /// </summary>
    public static readonly TimeSpan ShortWindow = TimeSpan.FromDays(3);

    /// <summary>
    /// After how many days the fatigue of one listen falls to 1/e.
    /// </summary>
    public const double FatigueDays = 2;

    /// <summary>
    /// The app does not put the same track on twice within this time.
    /// </summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromHours(4);

    /// <summary>
    /// An artist of the collection with fewer listens than this is hardly known: its tracks belong to the new of «Знакомое и новое». A ♥ makes
    /// the artist known at once.
    /// </summary>
    public const int KnownArtistPlays = 3;

    /// <summary>
    /// How long «Не сейчас» lasts.
    /// </summary>
    public static readonly TimeSpan NotNow = TimeSpan.FromHours(24);

    /// <summary>
    /// The weight of a kind of signal.
    /// </summary>
    /// <param name="kind">
    /// The kind.
    /// </param>
    /// <returns>
    /// Its reward, weight and half-life.
    /// </returns>
    public static SignalWeight Of(TasteSignalKind kind) => kind switch
    {
        TasteSignalKind.Like => new(1, 3, 730),
        TasteSignalKind.LessLike => new(-1, 3, 365, Own: true),
        TasteSignalKind.LessLikeRelated => new(-1, 1, 365),
        TasteSignalKind.MoreLike => new(0.8, 2, 365),
        TasteSignalKind.NotNow => new(-0.5, 1, 1, ShortTermOnly: true, Own: true),
        TasteSignalKind.PlaylistAdd => new(0.8, 2, 365),
        TasteSignalKind.Download => new(0.8, 2, 365),
        TasteSignalKind.Removed => new(-0.5, 1, 365, Own: true),
        TasteSignalKind.Finished => new(0.5, 1, 120),
        TasteSignalKind.LateSkip => new(0.2, 1, 120),
        TasteSignalKind.EarlySkipAutomatic => new(-0.6, 1, 120),
        TasteSignalKind.EarlySkipManual => new(-0.2, 0.5, 120),
        TasteSignalKind.LovedSkip => new(-0.3, 1, 1, ShortTermOnly: true, Own: true),
        TasteSignalKind.Repeat => new(0.7, 1.5, 120),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
