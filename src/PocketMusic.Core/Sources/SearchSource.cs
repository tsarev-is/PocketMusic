using System.Text.Json.Serialization;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.Sources;

/// <summary>
/// What a network search result stands for.
/// </summary>
public enum RawKind
{
    /// <summary>
    /// A recording: a song, an art track or a video.
    /// </summary>
    Track,

    /// <summary>
    /// A release.
    /// </summary>
    Album,

    /// <summary>
    /// An artist.
    /// </summary>
    Artist,
}

/// <summary>
/// The audio format of a copy, when the source reports it in the results.
/// </summary>
/// <param name="Codec">
/// The codec: <c>mp3</c>, <c>aac</c>, <c>opus</c>, <c>flac</c>, <c>vorbis</c> or another name.
/// </param>
/// <param name="BitrateKbps">
/// The bitrate in kbit/s, or <see langword="null"/> when it is not known.
/// </param>
public sealed record AudioFormat(string Codec, int? BitrateKbps);

/// <summary>
/// One answer of a source before it is matched with others.
/// </summary>
/// <param name="Kind">
/// A recording, a release or an artist.
/// </param>
/// <param name="Source">
/// The source name used in references (<c>YouTubeMusic</c>).
/// </param>
/// <param name="Id">
/// The ID in the source: a video ID, an album browse ID or an artist browse ID.
/// </param>
/// <param name="Title">
/// The title as the source shows it.
/// </param>
/// <param name="Artists">
/// The artists as the source shows them; for a video of a user channel, the channel.
/// </param>
/// <param name="Album">
/// The album of a recording, or <see langword="null"/>.
/// </param>
/// <param name="DurationMs">
/// The duration, or <see langword="null"/> when the source does not tell it.
/// </param>
/// <param name="Officiality">
/// 1.0 for a song, an art track or a «Topic» channel; 0.8 for an official channel; 0.2 for anything else.
/// </param>
public sealed record RawResult(
    RawKind Kind,
    string Source,
    string Id,
    string Title,
    IReadOnlyList<string> Artists,
    string? Album,
    long? DurationMs,
    double Officiality)
{
    /// <summary>
    /// The ID of the album in the source.
    /// </summary>
    public string? AlbumId { get; init; }

    /// <summary>
    /// The ID of the first artist in the source.
    /// </summary>
    public string? ArtistId { get; init; }

    /// <summary>
    /// The name on the page identified by <see cref="ArtistId"/>, when it can differ from the track's artist credit.
    /// </summary>
    public string? SourceArtistName { get; init; }

    /// <summary>
    /// The ID of the user channel that uploaded the copy, when the source names one (a video of YouTube).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChannelId { get; init; }

    /// <summary>
    /// The year of a release.
    /// </summary>
    public int? Year { get; init; }

    /// <summary>
    /// Views or plays: only compared between copies of one recording.
    /// </summary>
    public long? Popularity { get; init; }

    /// <summary>
    /// The format, when the results tell it.
    /// </summary>
    public AudioFormat? Format { get; init; }

    /// <summary>
    /// Whether <see cref="Artists"/> is the name of the uploader (a video of a user channel), not a credited artist.
    /// </summary>
    public bool ArtistIsChannel { get; init; }

    /// <summary>
    /// The kind of release for an album: «Album», «Single», «EP».
    /// </summary>
    public string? ReleaseType { get; init; }

    /// <summary>
    /// The address of the picture of the result (the cover, the avatar, the frame of a video), as the source gives it.
    /// </summary>
    public string? ThumbnailUrl { get; init; }

    /// <summary>
    /// The page of the result on the site of the source, for «Открыть в ...»; <see langword="null"/> when the source has none to give.
    /// </summary>
    public string? PageUrl { get; init; }

    /// <summary>
    /// The public link to this item.
    /// </summary>
    public string? Url { get; init; }

    /// <summary>
    /// The public page of the artist or label that supplied the item.
    /// </summary>
    public string? SourcePage { get; init; }

    /// <summary>
    /// The public page of the release that contains the track.
    /// </summary>
    public string? ReleaseUrl { get; init; }

    /// <summary>
    /// Whether an artist result represents a label.
    /// </summary>
    public bool IsLabel { get; init; }

    /// <summary>
    /// Whether the source offers a stream, or null until availability is known.
    /// </summary>
    public bool? StreamAvailable { get; init; }

    /// <summary>
    /// The number of tracks on the release, when known.
    /// </summary>
    public int? TrackCount { get; init; }

    /// <summary>
    /// Why the copy cannot be downloaded or previewed without an account; such a copy is shown muted and never chosen.
    /// </summary>
    public SourceRestriction Restriction { get; init; }

    /// <summary>
    /// Why this result prompted the search, when it matches the origin.
    /// </summary>
    public SearchCopyReason? CopyOrigin { get; init; }

    /// <summary>
    /// The failed-copy flag used in older saved search results.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DownloadFailed
    {
        get => CopyOrigin == SearchCopyReason.DownloadFailed;
        init
        {
            if (value)
                CopyOrigin = SearchCopyReason.DownloadFailed;
        }
    }

    /// <summary>
    /// Whether the uploader allowed the download of the original file, which the site gives only to a signed-in user.
    /// </summary>
    public bool OriginalOnSite { get; init; }

    public Soulseek.SoulseekResult? Soulseek { get; init; }

    /// <summary>
    /// The size of the file in bytes, when the source tells it (Soulseek).
    /// </summary>
    public long? SizeBytes { get; init; }

    /// <summary>
    /// The path of the file at the source: the folders and the file name of a Soulseek share;
    /// the artist and the album may be only there.
    /// </summary>
    public string? FilePath { get; init; }

    /// <summary>
    /// Whether the tags of a file name the artist and the title (Soulseek): such a copy stands above a reupload.
    /// </summary>
    public bool FullTags { get; init; }

    /// <summary>
    /// The state of the peer that shares the copy (Soulseek), or <see langword="null"/> for a source without queues.
    /// </summary>
    public PeerState? Peer { get; init; }

    /// <summary>
    /// The reference that identifies the copy: <c>Source:Id</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Ref => Source + ":" + Id;
}

/// <summary>
/// How available the peer of a Soulseek copy is.
/// </summary>
/// <param name="FreeSlot">
/// Whether the peer has a free upload slot now.
/// </param>
/// <param name="QueueLength">
/// The number of downloads waiting at the peer.
/// </param>
/// <param name="SpeedKBps">
/// The upload speed the peer reports, in KB/s.
/// </param>
public sealed record PeerState(bool FreeSlot, int QueueLength, double SpeedKBps);

/// <summary>
/// Why a copy of a source is not available without an account.
/// </summary>
public enum SourceRestriction
{
    /// <summary>
    /// Available.
    /// </summary>
    None,

    /// <summary>
    /// Only a snippet without a subscription of the source: «Только по подписке SoundCloud».
    /// </summary>
    SubscriptionOnly,

    /// <summary>
    /// Not available in the region of the request: «Недоступен в вашем регионе».
    /// </summary>
    Region,
}

/// <summary>
/// Why a source could not answer.
/// </summary>
public enum SourceFailure
{
    /// <summary>
    /// The network or the service did not answer.
    /// </summary>
    Unreachable,

    /// <summary>
    /// The owner switched the source off.
    /// </summary>
    Disabled,

    /// <summary>
    /// The service answered in a form the adapter does not understand.
    /// </summary>
    Broken,

    /// <summary>
    /// The service refused requests from the current network, or the connection breaks the way a block of the provider does:
    /// «недоступен из текущей сети».
    /// </summary>
    Blocked,

    /// <summary>
    /// The service kept refusing (429, or 401 after a new key) within the time of the source: «не ответил».
    /// </summary>
    NoAnswer,

    /// <summary>
    /// The site changed so that the adapter cannot start (the key of the web API is not on the page): «недоступен».
    /// </summary>
    SiteChanged,

    /// <summary>
    /// The Soulseek server does not search by a phrase of the query: «Soulseek не ищет по этому запросу».
    /// </summary>
    ExcludedPhrase = 7, // Keep the numeric values in saved search sessions.

    /// <summary>
    /// The connection to the server of the source broke during the search.
    /// </summary>
    ConnectionLost,
}

/// <summary>
/// A source could not complete a search.
/// </summary>
/// <param name="failure">
/// The reason.
/// </param>
/// <param name="inner">
/// The error that caused it.
/// </param>
public sealed class SourceSearchException(SourceFailure failure, Exception? inner = null)
    : Exception("The source could not complete the search: " + failure, inner)
{
    /// <summary>
    /// The reason.
    /// </summary>
    public SourceFailure Failure { get; } = failure;
}

/// <summary>
/// A source that answers a search for the owner's text.
/// </summary>
public interface ISearchSource
{
    /// <summary>
    /// The ID in references of copies (<c>YouTubeMusic</c>).
    /// </summary>
    string Id { get; }

    /// <summary>
    /// The name shown to the owner («YouTube Music»).
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    /// The provider the requests are journaled under.
    /// </summary>
    OutboundProvider Provider { get; }

    /// <summary>
    /// Whether the owner switched the source on.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Whether a copy of this source has a stream that can be previewed.
    /// </summary>
    bool CanPreview { get; }

    /// <summary>
    /// An optional source-specific search budget. A null value uses the shared default.
    /// </summary>
    TimeSpan? SearchTimeout => null;

    /// <summary>
    /// Searches the source; results come as the answers arrive.
    /// </summary>
    /// <param name="query">
    /// The owner's text.
    /// </param>
    /// <param name="intent">
    /// The label of the explicit trigger that authorizes the request.
    /// </param>
    /// <param name="token">
    /// Cancels the search.
    /// </param>
    /// <returns>
    /// The results; a <see cref="SourceSearchException"/> ends the sequence when the source cannot answer.
    /// </returns>
    IAsyncEnumerable<RawResult> SearchAsync(string query, OutboundIntent intent, CancellationToken token);

    /// <summary>
    /// Prepares what every search of the source needs once (SoundCloud: the key of its web API), before the time of the source for the
    /// search starts. Nothing by default.
    /// </summary>
    /// <param name="intent">
    /// The label of the explicit trigger that authorizes the request.
    /// </param>
    /// <param name="token">
    /// Cancels the preparation.
    /// </param>
    /// <returns>
    /// A task that completes when the source is ready, or when it could not be prepared (the search then says why).
    /// </returns>
    Task PrepareAsync(OutboundIntent intent, CancellationToken token) => Task.CompletedTask;

    /// <summary>
    /// How the source wants its query: as the owner typed it, or as key words (Soulseek: no punctuation, no short words).
    /// </summary>
    SourceQueryStyle QueryStyle => SourceQueryStyle.Text;

    /// <summary>
    /// Whether the source sends its own Latin variant of a Cyrillic query (SoundCloud); the search then gives it only the owner's text.
    /// </summary>
    bool PlansOwnVariants => false;

    /// <summary>
    /// Looks for the copies of one known recording with as few requests as the source allows: work without a press of the owner asks for
    /// nothing it does not need. By default the tracks of the whole search.
    /// </summary>
    /// <param name="query">
    /// The artist and the title.
    /// </param>
    /// <param name="suits">
    /// Tells whether a result may be the recording: a source that needs one more request per result makes it only for such ones.
    /// </param>
    /// <param name="intent">
    /// The permission of the requests.
    /// </param>
    /// <param name="token">
    /// Cancels the look-up.
    /// </param>
    /// <returns>
    /// The tracks found.
    /// </returns>
    /// <exception cref="SourceSearchException">
    /// The source is switched off or did not answer.
    /// </exception>
    async Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, Func<RawResult, bool> suits, OutboundIntent intent, CancellationToken token)
    {
        var found = new List<RawResult>();
        await foreach (var result in SearchAsync(query, intent, token).ConfigureAwait(false))
        {
            if (result.Kind == RawKind.Track)
                found.Add(result);
        }

        return found;
    }
}

/// <summary>
/// How a source wants its query.
/// </summary>
public enum SourceQueryStyle
{
    /// <summary>
    /// The text as the owner typed it.
    /// </summary>
    Text,

    /// <summary>
    /// Key words only: no punctuation, no words shorter than 3 letters (numbers stay), no stop words.
    /// </summary>
    Keywords,
}
