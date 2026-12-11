using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search.Online;
using PocketMusic.Discography;
using PocketMusic.Search;

namespace PocketMusic.Tests.Search;

/// <summary>
/// Results from the network whose picture is missing (or not loaded yet) show the placeholder of their album or artist.
/// </summary>
public sealed class NetworkPlaceholderTests
{
    [AvaloniaTest]
    public void ATrackFromTheNetworkShowsThePictureOfItsAlbumByName()
    {
        var copy = ResultNormalizer.Normalize(Raws.Track("vid000000001", "Airbag", "Radiohead", album: "OK Computer"));
        var row = new NetworkTrackRow(new TrackCard("c1", copy, [], false, new OwnedMark(OwnedState.No)), null, _ => { }, (_, _) => { });
        var window = DesignTestApp.Show(row);
        try
        {
            Assert.That(row.Cover.Source, Is.Null);
            Assert.That(row.Cover.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForAlbum("Radiohead", "OK Computer")));
            Assert.That(row.Cover.Bounds.Width, Is.EqualTo(48));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheAlbumAndArtistPagesFromTheNetworkShowTheirPictures()
    {
        var album = DiscographySection.Picture(null, 220, ArtworkPlaceholders.ForAlbum("Radiohead", "OK Computer"));
        var artist = DiscographySection.Picture(null, 120, PlaceholderArt.Artist);
        var window = DesignTestApp.Show(new StackPanel { Children = { album, artist } });
        try
        {
            Assert.That(album.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForAlbum("radiohead", "OK  Computer")), "the same album by its normalised names");
            Assert.That(artist.ShownFallback, Is.EqualTo(PlaceholderArt.Artist));
        }
        finally { window.Close(); }
    }
}
