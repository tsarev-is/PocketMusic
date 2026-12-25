using System.Globalization;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// What the player reports.
/// </summary>
internal enum MpvEventKind
{
    /// <summary>
    /// An entry of the playlist begins to open.
    /// </summary>
    Started,

    /// <summary>
    /// The entry is open.
    /// </summary>
    Loaded,

    /// <summary>
    /// The sound goes on after a start or a seek.
    /// </summary>
    Restarted,

    /// <summary>
    /// The entry has played to its end.
    /// </summary>
    Finished,

    /// <summary>
    /// The entry could not be opened or decoded.
    /// </summary>
    Failed,

    /// <summary>
    /// A stream waits for data, or goes on after the wait.
    /// </summary>
    Waiting,

    /// <summary>
    /// A stream of the app gives nothing more before its end. The player goes on with what it has read, and takes the rest for the end.
    /// </summary>
    Broken,
}

/// <summary>
/// One report of the player.
/// </summary>
/// <param name="Kind">
/// What happened.
/// </param>
/// <param name="Id">
/// The playlist entry it is about.
/// </param>
/// <param name="Error">
/// The words of the player about a failure.
/// </param>
/// <param name="Waits">
/// Whether a stream waits for data.
/// </param>
/// <param name="Address">
/// The address of the stream that broke; the entry is not known then.
/// </param>
internal readonly record struct MpvEvent(MpvEventKind Kind, long Id, string? Error = null, bool Waits = false, string? Address = null);

/// <summary>
/// The last known place of the player.
/// </summary>
/// <param name="Id">
/// The playlist entry.
/// </param>
/// <param name="PositionMs">
/// The position, or <c>null</c> before the first sound.
/// </param>
/// <param name="DurationMs">
/// The length, or <c>null</c> while it is unknown.
/// </param>
/// <param name="Stamp">
/// The time of the position, by <see cref="TimeProvider.GetTimestamp" />.
/// </param>
internal sealed record MpvPlace(long Id, long? PositionMs, long? DurationMs, long Stamp);

/// <summary>
/// One player of the media library: commands in, reports out.
/// </summary>
internal interface IMpvCore : IDisposable
{
    /// <summary>
    /// Raised on the thread of the player.
    /// </summary>
    event Action<MpvEvent>? Reported;

    /// <summary>
    /// The last known place, updated on the thread of the player.
    /// </summary>
    MpvPlace? Place { get; }

    /// <summary>
    /// Opens an address in the place of everything that plays.
    /// </summary>
    /// <param name="address">
    /// The path or the address.
    /// </param>
    /// <param name="options">
    /// The options of this entry only.
    /// </param>
    /// <returns>
    /// The number of the playlist entry.
    /// </returns>
    long Load(string address, IReadOnlyDictionary<string, string> options);

    /// <summary>
    /// Leaves only the playing entry in the playlist and puts another one after it.
    /// </summary>
    /// <param name="address">
    /// The path or the address, or <c>null</c> to end after the playing entry.
    /// </param>
    /// <param name="options">
    /// The options of the next entry.
    /// </param>
    /// <returns>
    /// The number of the next entry, or <c>null</c> when nothing plays any more or nothing is to follow.
    /// </returns>
    long? Follow(string? address, IReadOnlyDictionary<string, string> options);

    /// <summary>
    /// Moves within an entry, if that is still the one that plays.
    /// </summary>
    /// <param name="id">
    /// The number of the entry.
    /// </param>
    /// <param name="positionMs">
    /// The new position.
    /// </param>
    /// <returns>
    /// <see langword="false" /> when the player has gone on to another entry.
    /// </returns>
    bool Seek(long id, long positionMs);

    /// <summary>
    /// Stops and forgets the playlist.
    /// </summary>
    void Stop();

    /// <summary>
    /// Changes a property of the player.
    /// </summary>
    /// <param name="name">
    /// Its name.
    /// </param>
    /// <param name="value">
    /// Its value.
    /// </param>
    void Set(string name, string value);

    /// <summary>
    /// A time in the form the player reads.
    /// </summary>
    /// <param name="milliseconds">
    /// The time.
    /// </param>
    /// <returns>
    /// Seconds with a decimal point.
    /// </returns>
    static string Seconds(long milliseconds) => (milliseconds / 1000d).ToString("0.000", CultureInfo.InvariantCulture);
}
