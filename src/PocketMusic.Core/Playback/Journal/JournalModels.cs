using PocketMusic.Core.Recommendations.Signals;

namespace PocketMusic.Core.Playback.Journal;

/// <summary>
/// Reason a listening event closed.
/// </summary>
public enum PlayEndReason
{
    /// <summary>
    /// The track played to its natural end.
    /// </summary>
    Completed,

    /// <summary>
    /// The owner pressed Next on any surface or controller.
    /// </summary>
    SkipNext,

    /// <summary>
    /// The owner pressed Previous and playback moved to a different track.
    /// </summary>
    SkipPrev,

    /// <summary>
    /// Playback switched to another track via tapping a list/queue item, ReplaceQueue, Continue, or History.
    /// </summary>
    SeekAway,

    /// <summary>
    /// Stopped by the sleep timer or an explicit Stop command.
    /// </summary>
    Stop,

    /// <summary>
    /// A pause lasted longer than the long-pause threshold (30 minutes).
    /// </summary>
    Interrupted,

    /// <summary>
    /// The process terminated while the event was still open.
    /// </summary>
    Killed,
}

/// <summary>
/// Why playback paused during an open listening event.
/// </summary>
public enum PauseReason
{
    /// <summary>
    /// Explicit pause requested by the owner.
    /// </summary>
    User,

    /// <summary>
    /// Audio focus was lost (incoming call or another media application).
    /// </summary>
    FocusLoss,

    /// <summary>
    /// Audio output became noisy (headphones unplugged or Bluetooth disconnected).
    /// </summary>
    Noisy,

    /// <summary>
    /// Paused by the sleep timer.
    /// </summary>
    SleepTimer,
}

/// <summary>
/// Audio output route recorded at the start of a listening event.
/// </summary>
public enum EventRoute
{
    /// <summary>
    /// Built-in speaker.
    /// </summary>
    Speaker,

    /// <summary>
    /// Wired headphones, wired headset, or USB headset.
    /// </summary>
    Wired,

    /// <summary>
    /// Bluetooth audio output other than a confirmed car.
    /// </summary>
    BtHeadphones,

    /// <summary>
    /// Recognised car Bluetooth audio.
    /// </summary>
    BtCar,

    /// <summary>
    /// External cast receiver.
    /// </summary>
    Cast,

    /// <summary>
    /// No output was recorded. Imported listens use this so statistics by route stay about playback.
    /// </summary>
    Unknown,
}

/// <summary>
/// Object category in <c>resume_point</c>.
/// </summary>
public enum ResumeObjectType
{
    /// <summary>
    /// Album (<c>release.id</c>).
    /// </summary>
    Album,

    /// <summary>
    /// User playlist (<c>playlist.id</c>).
    /// </summary>
    Playlist,

    /// <summary>
    /// Single slot for other queue sources.
    /// </summary>
    Queue,

    /// <summary>
    /// A frozen edition identified by generated_issue.id.
    /// </summary>
    Edition,

    /// <summary>
    /// Personal radio.
    /// </summary>
    MyRadio,

    /// <summary>
    /// Radio seeded by a track.
    /// </summary>
    TrackRadio,

    /// <summary>
    /// Radio seeded by an artist.
    /// </summary>
    ArtistRadio,

    /// <summary>
    /// Radio seeded by an album.
    /// </summary>
    AlbumRadio,

    /// <summary>
    /// Radio seeded by a playlist.
    /// </summary>
    PlaylistRadio,
}

/// <summary>
/// Database string mappings and counting rules for journal types.
/// </summary>
public static class JournalCodes
{
    /// <summary>
    /// Evaluates the «засчитанное прослушивание» («уже слышал») rule: strictly more than 50% of track duration
    /// or strictly more than 4 minutes (240 000 ms) of unique played positions.
    /// </summary>
    /// <param name="playedMs">
    /// Unique played duration in milliseconds.
    /// </param>
    /// <param name="durationMs">
    /// Total track duration in milliseconds, or 0 when unknown.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the event counts as a play.
    /// </returns>
    public static bool IsCountedPlay(long playedMs, long durationMs)
    {
        if (playedMs > JournalTuning.CountedMinPlayedMs)
        {
            return true;
        }

        return durationMs > 0 && playedMs * 2 > durationMs;
    }

    /// <summary>
    /// Maps a platform <see cref="OutputDevice"/> to the journal route and optional device name.
    /// </summary>
    /// <param name="device">
    /// Current audio output device.
    /// </param>
    /// <returns>
    /// The journal route and the device name (populated for Bluetooth devices).
    /// </returns>
    public static (EventRoute Route, string? RouteName) MapOutput(OutputDevice device) => device.Kind switch
    {
        OutputKind.Wired => (EventRoute.Wired, string.IsNullOrWhiteSpace(device.Name) ? null : device.Name),
        OutputKind.Car => (EventRoute.BtCar, string.IsNullOrWhiteSpace(device.Name) ? null : device.Name),
        OutputKind.Bluetooth => (EventRoute.BtHeadphones, string.IsNullOrWhiteSpace(device.Name) ? null : device.Name),
        _ => (EventRoute.Speaker, null),
    };

    /// <summary>
    /// Converts <paramref name="reason"/> to its database string.
    /// </summary>
    /// <param name="reason">
    /// End reason, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// Database value, or <see langword="null"/>.
    /// </returns>
    public static string? ToCode(this PlayEndReason? reason) => reason switch
    {
        null => null,
        PlayEndReason.Completed => "completed",
        PlayEndReason.SkipNext => "skip_next",
        PlayEndReason.SkipPrev => "skip_prev",
        PlayEndReason.SeekAway => "seek_away",
        PlayEndReason.Stop => "stop",
        PlayEndReason.Interrupted => "interrupted",
        PlayEndReason.Killed => "killed",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    /// <summary>
    /// Converts <paramref name="reason"/> to its database string.
    /// </summary>
    /// <param name="reason">
    /// End reason.
    /// </param>
    /// <returns>
    /// Database value.
    /// </returns>
    public static string ToCode(this PlayEndReason reason) => ((PlayEndReason?)reason).ToCode()!;

    /// <summary>
    /// Parses a nullable database end reason.
    /// </summary>
    /// <param name="code">
    /// Database value, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// Parsed reason, or <see langword="null"/>.
    /// </returns>
    public static PlayEndReason? ParseEndReason(string? code) => code switch
    {
        null => null,
        "completed" => PlayEndReason.Completed,
        "skip_next" => PlayEndReason.SkipNext,
        "skip_prev" => PlayEndReason.SkipPrev,
        "seek_away" => PlayEndReason.SeekAway,
        "stop" => PlayEndReason.Stop,
        "interrupted" => PlayEndReason.Interrupted,
        "killed" => PlayEndReason.Killed,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown end_reason."),
    };

    /// <summary>
    /// Converts <paramref name="reason"/> to its database string.
    /// </summary>
    /// <param name="reason">
    /// Pause reason, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// Database value, or <see langword="null"/>.
    /// </returns>
    public static string? ToCode(this PauseReason? reason) => reason switch
    {
        null => null,
        PauseReason.User => "user",
        PauseReason.FocusLoss => "focus_loss",
        PauseReason.Noisy => "noisy",
        PauseReason.SleepTimer => "sleep_timer",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    /// <summary>
    /// Parses a nullable database pause reason.
    /// </summary>
    /// <param name="code">
    /// Database value, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// Parsed pause reason, or <see langword="null"/>.
    /// </returns>
    public static PauseReason? ParsePauseReason(string? code) => code switch
    {
        null => null,
        "user" => PauseReason.User,
        "focus_loss" => PauseReason.FocusLoss,
        "noisy" => PauseReason.Noisy,
        "sleep_timer" => PauseReason.SleepTimer,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown pause_reason."),
    };

    /// <summary>
    /// Converts <paramref name="route"/> to its database string.
    /// </summary>
    /// <param name="route">
    /// Output route.
    /// </param>
    /// <returns>
    /// Database value.
    /// </returns>
    public static string ToCode(this EventRoute route) => route switch
    {
        EventRoute.Speaker => "speaker",
        EventRoute.Wired => "wired",
        EventRoute.BtHeadphones => "bt_headphones",
        EventRoute.BtCar => "bt_car",
        EventRoute.Cast => "cast",
        EventRoute.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };

    /// <summary>
    /// Parses a database route string.
    /// </summary>
    /// <param name="code">
    /// Database value.
    /// </param>
    /// <returns>
    /// Parsed route.
    /// </returns>
    public static EventRoute ParseRoute(string code) => code switch
    {
        "speaker" => EventRoute.Speaker,
        "wired" => EventRoute.Wired,
        "bt_headphones" => EventRoute.BtHeadphones,
        "bt_car" => EventRoute.BtCar,
        "cast" => EventRoute.Cast,
        "unknown" => EventRoute.Unknown,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown route."),
    };

    /// <summary>
    /// Converts <paramref name="type"/> to its database string.
    /// </summary>
    /// <param name="type">
    /// Resume object type.
    /// </param>
    /// <returns>
    /// Database value.
    /// </returns>
    public static string ToCode(this ResumeObjectType type) => type switch
    {
        ResumeObjectType.Album => "album",
        ResumeObjectType.Playlist => "playlist",
        ResumeObjectType.Queue => "queue",
        ResumeObjectType.Edition => "edition",
        ResumeObjectType.MyRadio => "my_radio",
        ResumeObjectType.TrackRadio => "track_radio",
        ResumeObjectType.ArtistRadio => "artist_radio",
        ResumeObjectType.AlbumRadio => "album_radio",
        ResumeObjectType.PlaylistRadio => "playlist_radio",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    /// <summary>
    /// Parses a database resume object type string.
    /// </summary>
    /// <param name="code">
    /// Database value.
    /// </param>
    /// <returns>
    /// Parsed resume object type.
    /// </returns>
    public static ResumeObjectType ParseResumeObjectType(string code) => code switch
    {
        "album" => ResumeObjectType.Album,
        "playlist" => ResumeObjectType.Playlist,
        "queue" => ResumeObjectType.Queue,
        "edition" => ResumeObjectType.Edition,
        "my_radio" => ResumeObjectType.MyRadio,
        "track_radio" => ResumeObjectType.TrackRadio,
        "artist_radio" => ResumeObjectType.ArtistRadio,
        "album_radio" => ResumeObjectType.AlbumRadio,
        "playlist_radio" => ResumeObjectType.PlaylistRadio,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown resume_point object_type."),
    };
}

/// <summary>
/// Thresholds and intervals for the listening journal. Long-pause and session thresholds can be overridden in Debug builds
/// for device checks (<c>journal-thresholds &lt;sec&gt;</c>).
/// </summary>
public sealed class JournalTuning
{
    /// <summary>
    /// Default threshold (30 minutes) for both long pause interruption and session boundary.
    /// </summary>
    public static readonly TimeSpan DefaultInactivityThreshold = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Default window (3 seconds) after an output route change during which a skip is marked <c>route_change_skip</c>.
    /// </summary>
    public static readonly TimeSpan DefaultRouteChangeSkipWindow = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Periodic checkpoint cadence while audio is playing (5 seconds, within the 10-second loss budget).
    /// </summary>
    public static readonly TimeSpan DefaultCheckpointInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Maximum step (2 500 ms) between consecutive position samples treated as continuous playback without a discontinuity.
    /// </summary>
    public const long MaxContinuousStepMs = 2_500;

    /// <summary>
    /// Absolute unique played duration above which any track counts as played (4 minutes = 240 000 ms).
    /// </summary>
    public const long CountedMinPlayedMs = 240_000;

    /// <summary>
    /// Maximum number of source track IDs stored on the <c>queue</c> resume point.
    /// </summary>
    public const int MaxQueueSourceTracks = 20_000;

    /// <summary>
    /// Maximum number of items in the «Продолжить» feed.
    /// </summary>
    public const int MaxContinueItems = 6;

    /// <summary>
    /// Shared default tuning instance.
    /// </summary>
    public static JournalTuning Default { get; } = new();

    /// <summary>
    /// Pause duration above which an open event closes as <see cref="PlayEndReason.Interrupted"/>.
    /// </summary>
    public TimeSpan LongPauseThreshold { get; set; } = DefaultInactivityThreshold;

    /// <summary>
    /// Silence duration above which the next sound opens a new listening session.
    /// </summary>
    public TimeSpan SessionTimeout { get; set; } = DefaultInactivityThreshold;

    /// <summary>
    /// Window after an output route change during which a skip is tagged <see cref="SignalIgnoreReason.RouteChangeSkip"/>.
    /// </summary>
    public TimeSpan RouteChangeSkipWindow { get; set; } = DefaultRouteChangeSkipWindow;

    /// <summary>
    /// Interval between periodic database checkpoints of an open event during playback.
    /// </summary>
    public TimeSpan CheckpointInterval { get; set; } = DefaultCheckpointInterval;

    /// <summary>
    /// Restores all thresholds to their specification defaults.
    /// </summary>
    public void ResetDefaults()
    {
        LongPauseThreshold = DefaultInactivityThreshold;
        SessionTimeout = DefaultInactivityThreshold;
        RouteChangeSkipWindow = DefaultRouteChangeSkipWindow;
        CheckpointInterval = DefaultCheckpointInterval;
    }
}

/// <summary>
/// Parameters used to insert a newly opened listening event into <c>play_event</c>.
/// </summary>
/// <param name="TrackId">
/// Library track ID.
/// </param>
/// <param name="RecordingId">
/// Recording ID of the track at the start of the event.
/// </param>
/// <param name="SessionId">
/// Identifier of the listening session.
/// </param>
/// <param name="StartedAtUtc">
/// Event start timestamp in Unix milliseconds (UTC).
/// </param>
/// <param name="TzOffsetMin">
/// Local time zone offset from UTC in minutes at the moment playback started.
/// </param>
/// <param name="DurationMs">
/// Track duration in milliseconds (0 when unknown).
/// </param>
/// <param name="InitialPositionMs">
/// Starting position within the track in milliseconds.
/// </param>
/// <param name="SurfaceType">
/// Surface from which the track entered the queue.
/// </param>
/// <param name="SurfaceId">
/// Identifier of the surface object, if any.
/// </param>
/// <param name="InitiatedBy">
/// <c>user</c> or <c>auto</c>.
/// </param>
/// <param name="Route">
/// Audio output route at the start of the event.
/// </param>
/// <param name="RouteName">
/// Device name at the start of the event (populated for Bluetooth).
/// </param>
/// <param name="PrevTrackId">
/// Track ID of the preceding event in the same session, or <see langword="null"/> for the first event of a session.
/// </param>
/// <param name="ExposureId">
/// Algorithmic exposure ID (M4+), or <see langword="null"/>.
/// </param>
/// <param name="Excluded">
/// The listen starts in a session with «Не учитывать эту сессию».
/// </param>
/// <param name="ListId">
/// The edition of the generated list the track was started from (<c>exposure.list_id</c>), or <see langword="null"/>.
/// </param>
/// <param name="ListRow">
/// The row of that edition.
/// </param>
public sealed record NewPlayEvent(
    long TrackId,
    long RecordingId,
    string SessionId,
    long StartedAtUtc,
    int TzOffsetMin,
    long DurationMs,
    long InitialPositionMs,
    string SurfaceType,
    string? SurfaceId,
    string InitiatedBy,
    EventRoute Route,
    string? RouteName,
    long? PrevTrackId,
    long? ExposureId = null,
    bool Excluded = false,
    string? ListId = null,
    int? ListRow = null);

/// <summary>
/// Full row of <c>play_event</c>.
/// </summary>
public sealed record PlayEventRecord(
    long Id,
    long TrackId,
    long RecordingId,
    string SessionId,
    long StartedAtUtc,
    int TzOffsetMin,
    long? EndedAtUtc,
    long DurationMs,
    long PlayedMs,
    long MaxPosMs,
    PlayEndReason? EndReason,
    string SurfaceType,
    string? SurfaceId,
    string InitiatedBy,
    EventRoute Route,
    string? RouteName,
    long? PrevTrackId,
    SignalIgnoreReason? SignalIgnore,
    PauseReason? PauseReason,
    long? PausedAtUtc,
    long LastCheckpointAtUtc,
    bool Counted,
    long? ExposureId);

/// <summary>
/// Stored row of <c>resume_point</c>.
/// </summary>
public sealed record ResumePointRecord(
    ResumeObjectType ObjectType,
    long ObjectId,
    long TrackId,
    int SourceIndex,
    long PositionMs,
    bool Finished,
    IReadOnlyList<long>? SourceTrackIds,
    long UpdatedAtUtc)
{
    internal string? RadioTitle { get; init; }

    internal Recommendations.Endless.RadioSeed? Radio => ObjectType switch
    {
        ResumeObjectType.MyRadio => new(Recommendations.Endless.RadioSeedKind.Taste, ObjectId),
        ResumeObjectType.TrackRadio => new(Recommendations.Endless.RadioSeedKind.Track, ObjectId),
        ResumeObjectType.ArtistRadio => new(Recommendations.Endless.RadioSeedKind.Artist, ObjectId),
        ResumeObjectType.AlbumRadio => new(Recommendations.Endless.RadioSeedKind.Album, ObjectId),
        ResumeObjectType.PlaylistRadio => new(Recommendations.Endless.RadioSeedKind.Playlist, ObjectId),
        _ => null,
    };
}

/// <summary>
/// Denormalised play statistics for a library track (<c>listen_stats</c>).
/// </summary>
/// <param name="TrackId">
/// Library track ID.
/// </param>
/// <param name="PlayCount">
/// Number of counted plays.
/// </param>
/// <param name="LastPlayedAtUtc">
/// End timestamp (Unix ms UTC) of the latest counted play.
/// </param>
public sealed record TrackListenStats(long TrackId, long PlayCount, long LastPlayedAtUtc);
