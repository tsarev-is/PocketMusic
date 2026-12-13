namespace PocketMusic.Core.Recommendations.Signals;

/// <summary>
/// Marks a listening event that must not be treated as a taste signal.
/// </summary>
public enum SignalIgnoreReason
{
    /// <summary>
    /// Playback paused due to a phone call or another application taking audio focus, and did not resume within the threshold.
    /// </summary>
    FocusLoss,

    /// <summary>
    /// Playback paused when headphones or Bluetooth disconnected, and did not resume within the threshold.
    /// </summary>
    OutputDisconnected,

    /// <summary>
    /// The owner paused playback and did not resume within the threshold.
    /// </summary>
    LongPause,

    /// <summary>
    /// The application process terminated before the event closed normally.
    /// </summary>
    ProcessKilled,

    /// <summary>
    /// The owner skipped within the first seconds after an audio output route change.
    /// </summary>
    RouteChangeSkip,
}

/// <summary>
/// Database and diagnostic names for <see cref="SignalIgnoreReason"/>.
/// </summary>
public static class SignalIgnoreReasonNames
{
    /// <summary>
    /// Converts a <see cref="SignalIgnoreReason"/> to its database code.
    /// </summary>
    /// <param name="reason">
    /// The reason, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The database string, or <see langword="null"/>.
    /// </returns>
    public static string? ToCode(this SignalIgnoreReason? reason) => reason switch
    {
        null => null,
        SignalIgnoreReason.FocusLoss => "focus_loss",
        SignalIgnoreReason.OutputDisconnected => "output_disconnected",
        SignalIgnoreReason.LongPause => "long_pause",
        SignalIgnoreReason.ProcessKilled => "process_killed",
        SignalIgnoreReason.RouteChangeSkip => "route_change_skip",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    /// <summary>
    /// Parses a database code into a <see cref="SignalIgnoreReason"/>.
    /// </summary>
    /// <param name="code">
    /// Database value, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The parsed reason, or <see langword="null"/>.
    /// </returns>
    public static SignalIgnoreReason? Parse(string? code) => code switch
    {
        null => null,
        "focus_loss" => SignalIgnoreReason.FocusLoss,
        "output_disconnected" => SignalIgnoreReason.OutputDisconnected,
        "long_pause" => SignalIgnoreReason.LongPause,
        "process_killed" => SignalIgnoreReason.ProcessKilled,
        "route_change_skip" => SignalIgnoreReason.RouteChangeSkip,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown signal_ignore value."),
    };
}

/// <summary>
/// Entity targeted by an owner reaction in <c>feedback</c>.
/// </summary>
public enum FeedbackTargetType
{
    /// <summary>
    /// A musical recording (<c>recording.id</c>).
    /// </summary>
    Recording,

    /// <summary>
    /// An artist (<c>artist.id</c>).
    /// </summary>
    Artist,

    /// <summary>
    /// An album release group (<c>release_group.id</c>).
    /// </summary>
    ReleaseGroup,

    /// <summary>
    /// A style identifier (M4+).
    /// </summary>
    Style,

    /// <summary>
    /// A user or genre tag identifier (M4+).
    /// </summary>
    Tag,
}

/// <summary>
/// Kind of explicit taste reaction stored in <c>feedback</c>.
/// </summary>
public enum FeedbackKind
{
    /// <summary>
    /// ♥ («Любимое»).
    /// </summary>
    Like,

    /// <summary>
    /// Dislike («Меньше такого», M4+).
    /// </summary>
    Dislike,

    /// <summary>
    /// Hard exclusion («Никогда», M4+).
    /// </summary>
    Never,

    /// <summary>
    /// Short-term deferral («Не сейчас», M4+).
    /// </summary>
    NotNow,

    /// <summary>
    /// Positive steering («Больше такого», M4+).
    /// </summary>
    MoreLike,

    /// <summary>
    /// Negative steering («Меньше такого», M4+).
    /// </summary>
    LessLike,
}

/// <summary>
/// Database conversions for <see cref="FeedbackTargetType"/> and <see cref="FeedbackKind"/>.
/// </summary>
public static class FeedbackCodes
{
    /// <summary>
    /// Converts <paramref name="type"/> to its database string.
    /// </summary>
    /// <param name="type">
    /// Target type.
    /// </param>
    /// <returns>
    /// Database value.
    /// </returns>
    public static string ToCode(this FeedbackTargetType type) => type switch
    {
        FeedbackTargetType.Recording => "recording",
        FeedbackTargetType.Artist => "artist",
        FeedbackTargetType.ReleaseGroup => "release_group",
        FeedbackTargetType.Style => "style",
        FeedbackTargetType.Tag => "tag",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    /// <summary>
    /// Parses a database target type string.
    /// </summary>
    /// <param name="code">
    /// Database value.
    /// </param>
    /// <returns>
    /// Target type.
    /// </returns>
    public static FeedbackTargetType ParseTargetType(string code) => code switch
    {
        "recording" => FeedbackTargetType.Recording,
        "artist" => FeedbackTargetType.Artist,
        "release_group" => FeedbackTargetType.ReleaseGroup,
        "style" => FeedbackTargetType.Style,
        "tag" => FeedbackTargetType.Tag,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown feedback target_type."),
    };

    /// <summary>
    /// Converts <paramref name="kind"/> to its database string.
    /// </summary>
    /// <param name="kind">
    /// Feedback kind.
    /// </param>
    /// <returns>
    /// Database value.
    /// </returns>
    public static string ToCode(this FeedbackKind kind) => kind switch
    {
        FeedbackKind.Like => "like",
        FeedbackKind.Dislike => "dislike",
        FeedbackKind.Never => "never",
        FeedbackKind.NotNow => "not_now",
        FeedbackKind.MoreLike => "more_like",
        FeedbackKind.LessLike => "less_like",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>
    /// Parses a database feedback kind string.
    /// </summary>
    /// <param name="code">
    /// Database value.
    /// </param>
    /// <returns>
    /// Feedback kind.
    /// </returns>
    public static FeedbackKind ParseKind(string code) => code switch
    {
        "like" => FeedbackKind.Like,
        "dislike" => FeedbackKind.Dislike,
        "never" => FeedbackKind.Never,
        "not_now" => FeedbackKind.NotNow,
        "more_like" => FeedbackKind.MoreLike,
        "less_like" => FeedbackKind.LessLike,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown feedback kind."),
    };
}

/// <summary>
/// One stored taste reaction row in <c>feedback</c>.
/// </summary>
/// <param name="Id">
/// Primary key in <c>feedback</c>.
/// </param>
/// <param name="TargetType">
/// Kind of target entity.
/// </param>
/// <param name="TargetId">
/// Identifier of the target entity.
/// </param>
/// <param name="Kind">
/// Reaction kind.
/// </param>
/// <param name="CreatedAtUtc">
/// Unix milliseconds (UTC) when the reaction was originally placed.
/// </param>
/// <param name="Surface">
/// Surface where the reaction was placed.
/// </param>
/// <param name="ContextTrackId">
/// Specific track on which ♥ was placed, when <paramref name="TargetType"/> is <see cref="FeedbackTargetType.Recording"/>.
/// </param>
public sealed record FeedbackRecord(
    long Id,
    FeedbackTargetType TargetType,
    long TargetId,
    FeedbackKind Kind,
    long CreatedAtUtc,
    string Surface,
    long? ContextTrackId = null);
