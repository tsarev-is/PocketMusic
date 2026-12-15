using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;

namespace PocketMusic.Core.Sharing;

/// <summary>
/// A track a link of the site carries.
/// </summary>
/// <param name="Address">
/// The page of the track or the address of a file of the app.
/// </param>
/// <param name="Title">
/// The title the link brings, or <see langword="null"/> for a link without names.
/// </param>
/// <param name="Artist">
/// The artist the link brings, when it names one.
/// </param>
public sealed record SharedTrack(string Address, string? Title, string? Artist)
{
    /// <summary>
    /// The card of a network track for the link, drawn from what the link carries without asking the source.
    /// </summary>
    /// <returns>
    /// The card, or <see langword="null"/> for a link without names, a file of another phone, or a page that names no track the app downloads.
    /// </returns>
    public TrackCard? Card()
    {
        if (Title is not { Length: > 0 } title || Copy(title) is not { } raw)
            return null;
        var copy = ResultNormalizer.Normalize(raw);
        return new TrackCard(copy.Ref, copy, [], false, OwnedMark.None);
    }

    // The copy as a search of its source would show it, as far as the link tells: no duration, no album.
    private RawResult? Copy(string title)
    {
        IReadOnlyList<string> artists = Artist is { Length: > 0 } artist ? [artist] : [];
        if (Address.StartsWith(SoundCloudSource.TrackAddress, StringComparison.Ordinal))
            return Track(SoundCloudParser.SourceName, Address[SoundCloudSource.TrackAddress.Length..], 0.2) with { Url = Address };
        // A page of SoundCloud gives no number: the download asks SoundCloud for the page, and the ID stays the path of the page.
        if (Address.StartsWith("https://soundcloud.com/", StringComparison.Ordinal))
            return Track(SoundCloudParser.SourceName, Address["https://soundcloud.com/".Length..], 0.2) with { Url = Address, PageUrl = Address };

        return DownloadLinks.Parse(Address) switch
        {
            // A video of YouTube is downloaded by the same extractor as one of YouTube Music; a song of YouTube Music is taken as it is.
            { Source: "YouTube" or "YouTubeMusic", Type: LinkType.Track, Id: { } id } link => Track("YouTubeMusic", id, link.Source == "YouTubeMusic" ? 1.0 : 0.2) with
            {
                Url = link.Source == "YouTube" ? Address : null,
                ThumbnailUrl = "https://i.ytimg.com/vi/" + id + "/hqdefault.jpg",
            },
            // Only a page with the IDs of Bandcamp can be downloaded.
            { Source: SourceIds.Bandcamp, Id: { } id, Bandcamp: { } bandcamp } link => Track(SourceIds.Bandcamp, id, 1.0) with
            {
                Url = Sources.Links.SharedPages.WithoutMark(link.Url),
                ArtistId = bandcamp.BandId,
                AlbumId = bandcamp.ReleaseId,
                SourcePage = bandcamp.SourcePage,
            },
            _ => null,
        };

        RawResult Track(string source, string id, double officiality) => new(RawKind.Track, source, id, title, artists, null, null, officiality);
    }
}
