using System.Text.RegularExpressions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Core.Sources.SoundCloud;

namespace PocketMusic.Core.Sources.Links;

/// <summary>
/// The public page of a copy that came from a source, for a message to another person. The page is made from the ID of the copy wherever the
/// source allows it: an address of a stream, a private SoundCloud link or a path of this phone never gets into the message.
/// </summary>
internal static partial class SharedPages
{
    // The page of Bandcamp does not name the IDs its downloads need. A browser does not send the part after «#» and opens the page as usual.
    private const string BandcampMark = "#pocketmusic=";

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex VideoId();

    /// <summary>
    /// The page of a copy.
    /// </summary>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <param name="id">
    /// The ID of the copy at the source.
    /// </param>
    /// <param name="url">
    /// The address the copy was received from.
    /// </param>
    /// <param name="bandId">
    /// The page of Bandcamp that published it.
    /// </param>
    /// <param name="releaseId">
    /// The album of Bandcamp it belongs to.
    /// </param>
    /// <returns>
    /// The address, or <see langword="null"/> when the copy has no page for everyone.
    /// </returns>
    internal static string? Of(string? source, string? id, string? url, string? bandId = null, string? releaseId = null) => source switch
    {
        "YouTubeMusic" when id is not null && VideoId().IsMatch(id) => "https://music.youtube.com/watch?v=" + id,
        "YouTube" when id is not null && VideoId().IsMatch(id) => "https://www.youtube.com/watch?v=" + id,
        SoundCloudParser.SourceName => SoundCloud(id, url),
        SourceIds.Bandcamp => Bandcamp(id, url, bandId, releaseId),
        _ => null,
    };

    /// <summary>
    /// Reads the link of a Bandcamp track this app has written; any other address is <see langword="null"/>.
    /// </summary>
    internal static DownloadLink? BandcampTrack(string address)
    {
        var mark = address.IndexOf(BandcampMark, StringComparison.Ordinal);
        if (mark < 0 || BandcampAddresses.Page(address[..mark]) is not { } page ||
            address[(mark + BandcampMark.Length)..].Split('.') is not [var band, var track, .. var rest] || rest.Length > 1 ||
            !BandcampAddresses.IsId(band) || !BandcampAddresses.IsId(track) || rest.Length == 1 && !BandcampAddresses.IsId(rest[0]))
            return null;
        return new(page + address[mark..], SourceIds.Bandcamp, LinkType.Track, track)
        {
            Bandcamp = new(LinkType.Track, BandId: band, ReleaseId: rest.FirstOrDefault(), 
                // The page of another domain is told by Bandcamp when the track is asked for, not by the message.
                SourcePage: BandcampAddresses.IsOwnSite(page) ? BandcampAddresses.HomePage(page) : null),
        };
    }

    /// <summary>
    /// The page of a Bandcamp link without the IDs.
    /// </summary>
    internal static string WithoutMark(string address) => address.Split(BandcampMark)[0];

    private static string? SoundCloud(string? id, string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IdnHost is "soundcloud.com" or "www.soundcloud.com" or "m.soundcloud.com")
        {
            var path = uri.AbsolutePath.Trim('/').Split('/');
            // A third part is the key of a private track, and nobody else may open it.
            if (path is [_, _, var key, ..] && key.StartsWith("s-", StringComparison.Ordinal) || uri.Query.Contains("secret_token", StringComparison.Ordinal))
                return null;
            if (path is [{ Length: > 0 } account, { Length: > 0 } track] && track is not ("sets" or "tracks" or "albums" or "reposts" or "likes"))
                return "https://soundcloud.com/" + account + "/" + track;
        }

        return long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && number > 0
            ? SoundCloudSource.TrackAddress + id : null;
    }

    private static string? Bandcamp(string? id, string? url, string? bandId, string? releaseId)
    {
        if (BandcampAddresses.Page(url) is not { } page)
            return null;
        if (BandcampAddresses.IsId(id) && BandcampAddresses.IsId(bandId))
            return page + BandcampMark + bandId + "." + id + (BandcampAddresses.IsId(releaseId) && releaseId != id ? "." + releaseId : "");
        return new Uri(page).AbsolutePath.StartsWith("/track/", StringComparison.Ordinal) ? page : null;
    }
}
