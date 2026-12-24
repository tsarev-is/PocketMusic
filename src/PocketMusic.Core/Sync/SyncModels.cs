using System.Text.Json.Serialization;

namespace PocketMusic.Core.Sync;

/// <summary>
/// The names a track is shown by, as its owner may correct them.
/// </summary>
internal sealed record SyncTags(string? Title, string? Artist, string? Album, string? AlbumArtist);

/// <summary>
/// A yes or no of the owner about a track, or the thumb given to it: 1 yes or up, -1 down, 0 no. The time is that of the last change, 0 when
/// nobody touched it.
/// </summary>
internal sealed record SyncFlag(int Value, long At, bool Changed)
{
    internal static SyncFlag None { get; } = new(0, 0, false);
}

/// <summary>
/// Where a track is on its device.
/// </summary>
internal enum SyncPlace
{
    Library,

    /// <summary>
    /// The owner removed it, and it can still be restored.
    /// </summary>
    Trash,

    /// <summary>
    /// Its files are gone too.
    /// </summary>
    Gone,
}

/// <summary>
/// A track of one device. The number is only a reference inside this sync, the uid stays with the track for good.
/// </summary>
internal sealed record SyncTrack(long Id, string Uid, string[] Files, SyncTags Tags)
{
    /// <summary>
    /// The uid the track has on the other device, as this one remembers it from the syncs before.
    /// </summary>
    public string? There { get; init; }

    public SyncPlace Place { get; init; }

    /// <summary>
    /// The hashes of the audio without the tags; they are asked for only when the hashes of the files did not answer.
    /// </summary>
    public string[] Sounds { get; set; } = [];

    /// <summary>
    /// What the library itself joins two copies of a track by, as a hash.
    /// </summary>
    public string? Key { get; init; }

    public string? Mbid { get; init; }

    /// <summary>
    /// The MBID of the first artist: two artists may have one name.
    /// </summary>
    public string? Artist { get; init; }

    /// <summary>
    /// The length in milliseconds.
    /// </summary>
    public long Length { get; init; }

    public int? Number { get; init; }

    /// <summary>
    /// Whether the file is there to be sent.
    /// </summary>
    public bool Available { get; init; }

    /// <summary>
    /// Whether the file is still the one both devices knew after the last sync.
    /// </summary>
    public bool Same { get; init; }

    /// <summary>
    /// Whether both had the track when a sync ended, so that its place in the playlists is a word of the owner.
    /// </summary>
    public bool Whole { get; init; }

    public long Size { get; init; }

    public long At { get; init; }

    public bool Changed { get; init; }

    public SyncFlag? Like { get; init; }

    public SyncFlag? Never { get; init; }

    public SyncFlag? Thumb { get; init; }

    /// <summary>
    /// When the owner corrected the tags: 0 when never, 1 when nobody knows any more.
    /// </summary>
    public long EditedAt { get; init; }

    public bool EditChanged { get; init; }

    /// <summary>
    /// Whether the picture stands beside the file and not in it.
    /// </summary>
    public bool Cover { get; init; }
}

/// <summary>
/// A hidden track both devices know: only that it is left alone.
/// </summary>
internal sealed record SyncHidden(string Uid, string There);

/// <summary>
/// A liked or excluded artist, album or style, by its name.
/// </summary>
internal sealed record SyncMark(string Type, string Kind, string Name, string? Artist, string? Mbid, bool On, long At, bool Changed);

/// <summary>
/// A playlist with the tracks of the library in it, in their order. What is not in the library is left out.
/// </summary>
internal sealed record SyncPlaylist(string Uid, string Name, string? Description, long[] Tracks, long At, bool Changed)
{
    public string? There { get; init; }

    public bool Gone { get; init; }

    /// <summary>
    /// More tracks of the playlist before it: a long one goes over in parts.
    /// </summary>
    public bool More { get; init; }
}

/// <summary>
/// Everything one device tells about its library. The files follow on request.
/// </summary>
internal sealed class SyncList
{
    public List<SyncTrack> Tracks { get; init; } = [];

    public List<SyncHidden> Hidden { get; init; } = [];

    public List<SyncMark> Marks { get; init; } = [];

    public List<SyncPlaylist> Playlists { get; init; } = [];
}

internal sealed record SyncHello(int Version, bool Pairing, string Id, string Name, string Nonce)
{
    public SyncPurpose Purpose { get; init; }
}

/// <summary>
/// The answer of the host. A new key it does not know yet to be with the guest is proved beside the former one.
/// </summary>
internal sealed record SyncWelcome(string Id, string Name, string Nonce, string Proof, string[] Addresses, int Port)
{
    public string? NextProof { get; init; }
}

internal sealed record SyncProof(string Proof);

internal sealed record SyncAccepted(string? Key);

internal sealed record SyncStop(SyncFailure Reason);

internal sealed record SyncClock(long Time);

/// <summary>
/// What the guest tells before the lists: the difference of the clocks now and at the last sync, and the syncs it has finished with this host.
/// </summary>
internal sealed record SyncStart(long Offset, long? FormerOffset, string[] Finished)
{
    /// <summary>
    /// Whether the owner has left the files out.
    /// </summary>
    public bool NoMusic { get; init; }
}

/// <summary>
/// What the host makes of it.
/// </summary>
/// <param name="Common">
/// The last sync both have finished, or <c>null</c>: nothing is removed then.
/// </param>
/// <param name="Next">
/// The ID of this sync.
/// </param>
/// <param name="Steady">
/// Whether both clocks went on as before, so that the times of the changes can be compared.
/// </param>
/// <param name="Now">
/// The time of the host.
/// </param>
internal sealed record SyncBase(string? Common, string Next, bool Steady, long Now)
{
    /// <summary>
    /// Whether one of the two leaves the files out.
    /// </summary>
    public bool NoMusic { get; init; }
}

/// <summary>
/// A request of a file, or of the picture beside it.
/// </summary>
internal sealed record SyncWant(long Track, long From, bool Cover);

/// <summary>
/// What comes before the bytes; a size below zero says that there is no file.
/// </summary>
internal sealed record SyncFile(long Size, string? Hash, string? Lyrics, string? Synced, string? Source);

/// <summary>
/// What became of the tracks one side received: their uids there by the number on the side that gave them.
/// </summary>
internal sealed record SyncReceived(Dictionary<long, string> Tracks);

/// <summary>
/// What a finished sync did on one device.
/// </summary>
public sealed record SyncResult(int Added = 0, int Changed = 0, int Trashed = 0, int Failed = 0)
{
    /// <summary>
    /// Whether files were left out because the storage is full.
    /// </summary>
    public bool NoSpace { get; init; }

    /// <summary>
    /// The titles of the first tracks that failed.
    /// </summary>
    public IReadOnlyList<string> FailedTitles { get; init; } = [];
}

/// <summary>
/// Why a sync ended without a result.
/// </summary>
public enum SyncFailure
{
    /// <summary>
    /// It did not fail.
    /// </summary>
    None,

    /// <summary>
    /// It was cancelled here.
    /// </summary>
    Cancelled,

    /// <summary>
    /// It was cancelled on the other device.
    /// </summary>
    CancelledThere,

    /// <summary>
    /// The other device did not answer at its address.
    /// </summary>
    NotFound,

    /// <summary>
    /// The connection broke off.
    /// </summary>
    Lost,

    /// <summary>
    /// The text is not a code of this app.
    /// </summary>
    BadCode,

    /// <summary>
    /// The code is wrong, was used, or its time is over.
    /// </summary>
    CodeRefused,

    /// <summary>
    /// The other device does not know this one, or answered with another key.
    /// </summary>
    NotPaired,

    /// <summary>
    /// Another sync is running there.
    /// </summary>
    Busy,

    /// <summary>
    /// The apps are of versions that do not understand each other.
    /// </summary>
    Version,

    /// <summary>
    /// The music folder of this device is not there.
    /// </summary>
    NoFolder,

    /// <summary>
    /// The music folder of the other device is not there.
    /// </summary>
    NoFolderThere,

    /// <summary>
    /// The store of the passwords of this device cannot be read.
    /// </summary>
    NoSecrets,

    /// <summary>
    /// The network does not let this device listen.
    /// </summary>
    NoNetwork,

    /// <summary>
    /// Anything else; the log knows more.
    /// </summary>
    Unexpected,
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = false, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(SyncList))]
[JsonSerializable(typeof(Dictionary<long, string>))]
[JsonSerializable(typeof(SyncHello))]
[JsonSerializable(typeof(SyncWelcome))]
[JsonSerializable(typeof(SyncProof))]
[JsonSerializable(typeof(SyncAccepted))]
[JsonSerializable(typeof(SyncStop))]
[JsonSerializable(typeof(SyncClock))]
[JsonSerializable(typeof(SyncStart))]
[JsonSerializable(typeof(SyncBase))]
[JsonSerializable(typeof(SyncGreeting))]
[JsonSerializable(typeof(SyncNews))]
[JsonSerializable(typeof(NewsPlay))]
[JsonSerializable(typeof(SyncWant))]
[JsonSerializable(typeof(SyncFile))]
[JsonSerializable(typeof(SyncReceived))]
[JsonSerializable(typeof(SyncSecrets))]
[JsonSerializable(typeof(RemoteState))]
[JsonSerializable(typeof(RemoteCommand))]
[JsonSerializable(typeof(RemoteAnswer))]
[JsonSerializable(typeof(RemoteMessage))]
[JsonSerializable(typeof(RemoteSound))]
internal sealed partial class SyncJson : JsonSerializerContext;
