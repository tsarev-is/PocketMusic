using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Sync;

/// <summary>
/// What a remote control can want.
/// </summary>
internal enum RemoteAct
{
    // Numbers of the protocol: a new one goes to the end.
    GoOn, Play, Pause, Next, Previous, SkipForReaction, Seek, Jump, Start, Replace, PlayNext, AddToEnd, Remove, MoveUp, MoveDown, Move, Clear, Autoplay, Shuffle, Repeat,
    Timer, Undo, Save, Volume, StartRadio, EndRadio, StartEpisode, ResetEpisode, EpisodeSpeed, StartPreview, ReplacePreview, EndPreview, NextSource,
    Sync,
}

/// <summary>
/// What became of a command.
/// </summary>
internal enum RemoteOutcome
{
    /// <summary>
    /// It was done.
    /// </summary>
    Done,

    /// <summary>
    /// The music it is about is not on the computer.
    /// </summary>
    Lacks,

    /// <summary>
    /// It could not be done.
    /// </summary>
    Failed,

    /// <summary>
    /// It was never answered: there is no connection.
    /// </summary>
    Lost,

    /// <summary>
    /// The music is not there yet, but a sync is bringing some.
    /// </summary>
    Receives,
}

/// <summary>
/// A track by the name both devices know.
/// </summary>
/// <param name="Uid">
/// The one in the library of the sender.
/// </param>
/// <param name="Net">
/// The one of a network track.
/// </param>
internal sealed record RemoteTrack(string? Uid, string? Net);

/// <summary>
/// An entry of the queue of the computer, with the number it has there.
/// </summary>
internal sealed record RemoteEntry(long Id, string? Uid, string? Net, int Part, int SourceIndex, string Surface, bool ByUser)
{
    /// <summary>
    /// Gets whether the entry came with the list the queue plays.
    /// </summary>
    public bool OfSource { get; init; }
}

/// <summary>
/// The queue of the computer. It is told when it changes.
/// </summary>
internal sealed record RemoteQueue(RemoteEntry[] Entries)
{
    public string? SourceType { get; init; }

    public string? SourceId { get; init; }

    public string? SourceTitle { get; init; }

    public NewsTrack[] Outside { get; init; } = [];
}

/// <summary>
/// The station the computer plays.
/// </summary>
internal sealed record RemoteRadio(RadioStation Station, int Status, bool CanSkip, bool Wanted)
{
    public string? Artist { get; init; }

    public string? Title { get; init; }
}

/// <summary>
/// The episode the computer plays.
/// </summary>
internal sealed record RemoteEpisode(string Feed, string Guid, string Show, string Title, long Duration, int Speed)
{
    /// <summary>
    /// Gets whether it was played to its end once; <see langword="null"/> when the other device does not tell.
    /// </summary>
    public bool? Played { get; init; }
}

/// <summary>
/// What the player of the computer does.
/// </summary>
internal sealed record RemoteState
{
    /// <summary>
    /// Gets the queue; <see langword="null"/> when it is the one told last.
    /// </summary>
    public RemoteQueue? Queue { get; init; }

    public long Current { get; init; }

    // The track by its words: the phone may not have it.
    public string? Title { get; init; }

    public string? Artist { get; init; }

    public long Length { get; init; }

    public bool IsPlaying { get; init; }

    public bool IsLoading { get; init; }

    public long Position { get; init; }

    // Where the queue stands under a station, an episode or a preview.
    public long QueuePosition { get; init; }

    public bool Shuffle { get; init; }

    public int Repeat { get; init; }

    public bool StopsAfter { get; init; }

    public bool Autoplay { get; init; }

    public bool FilesMissing { get; init; }

    public long[] Passed { get; init; } = [];

    public long[] Broken { get; init; } = [];

    public int[] Issues { get; init; } = [];

    public int Sleep { get; init; }

    public long? SleepLeft { get; init; }

    public Guid? Undo { get; init; }

    public long Skips { get; init; }

    public long LyricsOffset { get; init; }

    public double Volume { get; init; }

    public RemoteRadio? Radio { get; init; }

    public RemoteEpisode? Episode { get; init; }

    public PreviewInfo? Preview { get; init; }
}

/// <summary>
/// A command of a remote control. What the other fields mean depends on the act.
/// </summary>
internal sealed record RemoteCommand(long Number, RemoteAct Act)
{
    public long Entry { get; init; }

    public long Value { get; init; }

    public bool IsOn { get; init; }

    // The episode was played to its end once.
    public bool IsPlayed { get; init; }

    public double Volume { get; init; }

    public string? Text { get; init; }

    public RemoteTrack[] Tracks { get; init; } = [];

    public NewsTrack[] Outside { get; init; } = [];

    public NewsPlayback? Queue { get; init; }

    public RemoteContext? Context { get; init; }

    public RadioStation? Station { get; init; }

    public PreviewItem? Preview { get; init; }
}

/// <summary>
/// A list to play; its tracks stand in the command.
/// </summary>
internal sealed record RemoteContext(string Type, string? Id, string? Title, int Start, bool Shuffle, long Position, int Order, bool AsWhole)
{
    public string? Surface { get; init; }

    public int[]? Indices { get; init; }

    public int[]? Inserts { get; init; }
}

/// <summary>
/// Whether the player of a device sounds.
/// </summary>
/// <param name="IsOn">
/// Whether it does.
/// </param>
/// <param name="Age">
/// For how long, in milliseconds: the clocks of the two may differ.
/// </param>
internal sealed record RemoteSound(bool IsOn, long Age);

/// <summary>
/// The answer to a command.
/// </summary>
internal sealed record RemoteAnswer(long Number, RemoteOutcome Outcome)
{
    /// <summary>
    /// Gets the places in the queue of the command whose tracks are not here.
    /// </summary>
    public int[]? Missing { get; init; }
}

/// <summary>
/// A message of the player of the computer.
/// </summary>
internal sealed record RemoteMessage(int Kind)
{
    public string? Title { get; init; }

    public Guid? Undo { get; init; }

    public int Count { get; init; }
}
