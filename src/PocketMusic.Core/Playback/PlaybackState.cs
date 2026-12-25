using System.Collections.Immutable;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The state shared by app screens and the media session.
/// </summary>
public sealed record PlaybackState(
    PlaybackQueue Queue, bool IsPlaying, long PositionMs, bool QueueFilesMissing,
    ImmutableDictionary<long, PlaybackIssue> Unavailable, SleepState Sleep,
    LoudnessMode LoudnessMode, LoudnessInfo Loudness, OutputDevice Output, Guid? UndoToken)
{
    public static PlaybackState Empty { get; } = new(PlaybackQueue.Empty, false, 0, false,
        ImmutableDictionary<long, PlaybackIssue>.Empty, SleepState.Off, LoudnessMode.Auto,
        new(LoudnessBasis.NoData), new(OutputKind.Speaker), null);

    /// <summary>
    /// The entries the queue passes over: the app had chosen them, and the owner answered with «Меньше такого» or excluded an artist of the track.
    /// A press on one plays it.
    /// </summary>
    public ImmutableHashSet<long> PassedOver { get; init; } = [];

    /// <summary>
    /// The entries of <see cref="PassedOver"/> with an excluded artist.
    /// </summary>
    public ImmutableHashSet<long> Excluded { get; init; } = [];

    /// <summary>
    /// Whether «следующий» has somewhere to go in the queue (<see cref="PlaybackQueue.CanSkipNext"/>) past the entries it passes over.
    /// </summary>
    public bool CanSkipNext => Queue.CanSkipPast(PassedOver);

    /// <summary>
    /// The preview that plays in place of the queue, or <see langword="null"/>. While it is set, <see cref="Queue"/> is the queue to restore.
    /// </summary>
    public PreviewInfo? Preview { get; init; }

    /// <summary>
    /// Gets the station that plays instead of the queue, or <see langword="null"/>.
    /// </summary>
    public RadioInfo? Radio { get; init; }
    public Podcasts.Episode? Episode { get; init; }

    /// <summary>
    /// Whether the player controls the music queue, including when it is paused or empty.
    /// </summary>
    public bool IsQueueActive => PlaysQueue(Preview is not null, Radio is not null, Episode is not null);

    internal static bool PlaysQueue(bool preview, bool radio, bool episode) => !preview && !radio && !episode;

    /// <summary>
    /// How many tracks the owner has left by hand since the start of the process: a radio builds what follows again after each.
    /// </summary>
    public long Skips { get; init; }

    /// <summary>
    /// The signed lyric offset of the file currently held by the player.
    /// </summary>
    public long LyricsOffsetMs { get; init; }

    /// <summary>
    /// Whether the owner wants a track outside the collection or a preview to sound and its stream is still being opened: the mini player and
    /// «Сейчас играет» say «Загружается» from the press to the first sound.
    /// </summary>
    public bool IsLoading { get; init; }

    /// <summary>
    /// Gets where the current track of the queue stands while something else than the queue is open, in milliseconds.
    /// </summary>
    public long QueuePositionMs { get; init; }

    /// <summary>
    /// Gets the other device that plays, controlled from here; <see langword="null"/> while this one plays itself.
    /// </summary>
    public RemoteOutput? Remote { get; init; }
}

/// <summary>
/// Another device that plays while this one is its remote control.
/// </summary>
/// <param name="Device">
/// Its name.
/// </param>
/// <param name="IsReachable">
/// Whether it answers now.
/// </param>
public sealed record RemoteOutput(string Device, bool IsReachable);
