using PocketMusic.Core.Search.Online;

namespace PocketMusic.Search;

/// <summary>
/// The collection cover, copy thumbnail and album identity a search track row can try in order.
/// </summary>
/// <param name="CollectionHash">
/// The cover hash used by playback, when the track is in the collection.
/// </param>
/// <param name="ThumbnailUrl">
/// The first available thumbnail address among copies of the track.
/// </param>
/// <param name="Artist">
/// The artist name for the album lookup.
/// </param>
/// <param name="Album">
/// The album title for the album lookup.
/// </param>
internal sealed record TrackCardCover(string? CollectionHash, string? ThumbnailUrl, string? Artist, string? Album)
{
    internal static TrackCardCover Pick(TrackCard card, string? owned)
    {
        var thumbnail = card.Copies.Select(copy => copy.Raw.ThumbnailUrl).FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));
        foreach (var copy in card.Copies)
        {
            var artist = copy.Artists.FirstOrDefault();
            var album = string.IsNullOrWhiteSpace(copy.Raw.Album) ? copy.FolderAlbum : copy.Raw.Album;
            if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(album))
                return new(owned, thumbnail, artist, album);
        }

        return new(owned, thumbnail, null, null);
    }
}
