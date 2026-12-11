using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Matching;

/// <summary>
/// The one scale of officiality for the copies of every source.
/// </summary>
public static class Officiality
{
    /// <summary>
    /// A song, an Art Track or a «Topic» channel of YouTube Music, a page of the artist or the label on Bandcamp.
    /// </summary>
    public const double Release = 1.0;

    /// <summary>
    /// The official channel of the artist.
    /// </summary>
    public const double OfficialChannel = 0.8;

    /// <summary>
    /// The account of the artist on SoundCloud.
    /// </summary>
    public const double ArtistAccount = 0.7;

    /// <summary>
    /// A file of Telegram or Soulseek whose tags name the artist and the title.
    /// </summary>
    public const double TaggedFile = 0.5;

    /// <summary>
    /// A reupload: a video or a file of somebody else.
    /// </summary>
    public const double Reupload = 0.2;

    /// <summary>
    /// Gets the officiality of a file of a peer or a channel (Soulseek, Telegram).
    /// </summary>
    /// <param name="fullTags">
    /// Whether the tags name the artist and the title.
    /// </param>
    /// <returns>
    /// <see cref="TaggedFile"/> or <see cref="Reupload"/>.
    /// </returns>
    public static double OfFile(bool fullTags) => fullTags ? TaggedFile : Reupload;
}

/// <summary>
/// How available a copy is: for Soulseek <c>+0.1·[free slot] − 0.05·ln(1+queue) + 0.05·ln(speed/100 KB/s)</c>;
/// for the other sources 1 when the copy can be had from the current network, otherwise 0.
/// </summary>
public static class CopyAvailability
{
    /// <summary>
    /// The speed that the formula counts as neutral, in KB/s.
    /// </summary>
    public const double NeutralSpeedKBps = 100;

    /// <summary>
    /// Gets the availability of a copy.
    /// </summary>
    /// <param name="raw">
    /// The copy.
    /// </param>
    /// <returns>
    /// The value; higher is better.
    /// </returns>
    public static double Of(RawResult raw)
    {
        if (raw.Peer is { } peer)
            return Of(peer);
        return CopyRanking.Unavailable(raw) ? 0 : 1;
    }

    /// <summary>
    /// Gets the availability of a peer.
    /// </summary>
    /// <param name="peer">
    /// The state of the peer.
    /// </param>
    /// <returns>
    /// The value of the formula.
    /// </returns>
    public static double Of(PeerState peer) =>
        (peer.FreeSlot ? 0.1 : 0) - 0.05 * Math.Log(1 + Math.Max(0, peer.QueueLength)) + 0.05 * Math.Log(Math.Max(1, peer.SpeedKBps) / NeutralSpeedKBps);
}
