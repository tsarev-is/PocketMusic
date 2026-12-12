using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

/// <summary>
/// A playlist in the search results looks the way it does in the library: its own cover, else the mosaic or the cover of its
/// tracks, else the playlist picture; a playlist from the network without an image gets the playlist picture, not an album's.
/// </summary>
public sealed class SearchPlaceholderTests
{
    [Test]
    public void APlaylistFromTheNetworkGetsThePlaylistPictureAndAReleaseThePictureOfItsAlbum()
    {
        Assert.That(ArtworkPlaceholders.ForNetworkRelease("Radiohead", "Mix", "Playlist"), Is.EqualTo(PlaceholderArt.Playlist));
        Assert.That(ArtworkPlaceholders.ForNetworkRelease("Radiohead", "Mix", "playlist"), Is.EqualTo(PlaceholderArt.Playlist));
        Assert.That(ArtworkPlaceholders.ForNetworkRelease("Radiohead", "OK Computer", "Album"),
            Is.EqualTo(ArtworkPlaceholders.ForAlbum("Radiohead", "OK Computer")));
        Assert.That(ArtworkPlaceholders.ForNetworkRelease("Radiohead", "OK Computer", null),
            Is.EqualTo(ArtworkPlaceholders.ForAlbum("Radiohead", "OK Computer")));
    }

    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(2)]
    public void TheRussianQueryHintFitsOrTrimsWithAnEllipsis(double scale)
    {
        using var language = TestLanguage.Use("ru");
        var field = new SearchField(() => { }, () => { }) { CanListen = true };
        var window = DesignTestApp.Show(field, font: new DesignControlTests.Font(scale), width: 360);
        try
        {
            var hint = ShellHarness.Find<TextBlock>(field, "SearchPlaceholder")!;
            Assert.That(hint.Text, Is.EqualTo("Исполнитель, альбом, трек…").Or.EqualTo(SearchTexts.Placeholder));
            Assert.That(hint.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
            Assert.That(hint.Bounds.Width, Is.LessThanOrEqualTo(field.Box.Bounds.Width));
            if (scale == 2)
                Assert.That(hint.TextLayout.TextLines.Single().HasCollapsed, Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ALocalPlaylistWithoutItsOwnCoverShowsTheLibrarysPictureOfIt()
    {
        var rig = SearchRig.Start();
        try
        {
            var playlist = (await rig.Search.QueryAsync("Дорога", SearchChip.Playlists)).Playlists[0];
            Assert.That(playlist.CoverPath, Is.Null);

            // Its tracks have no covers: the playlist picture.
            Show(rig, "Дорога");
            var art = Slot(rig, art => art.ShownFallback == PlaceholderArt.Playlist);
            Assert.That(rig.Host.PlaylistArtRequests, Does.Contain(playlist.Id), "the library was asked for the mosaic");
            Assert.That(art.Source, Is.Null);

            // The library has a mosaic of its tracks: it replaces the picture, as in the library.
            Bitmap? mosaic = null;
            rig.Host.PlaylistArt = id => id == playlist.Id
                ? mosaic = new WriteableBitmap(new PixelSize(320, 320), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul)
                : null;
            Show(rig, "");
            Show(rig, "Дорога");
            var shown = Slot(rig, art => art.Source is not null && ReferenceEquals(art.Source, mosaic));
            Assert.That(shown.Fallback, Is.EqualTo(PlaceholderArt.Playlist), "the picture stays under the mosaic while it fades in");
        }
        finally
        {
            rig.Model.Dispose();
            await rig.Harness.DisposeAsync();
        }
    }

    private static void Show(SearchRig rig, string query)
    {
        rig.View.Field.Box.Text = query;
        rig.Harness.Pump();
        if (query.Length > 0)
        {
            ShellHarness.PumpUntil(() => rig.Model.Results?.Query == query && rig.Model.State != SearchScreenState.Recent);
        }

        rig.Harness.Pump();
    }

    private static Artwork Slot(SearchRig rig, Func<Artwork, bool> match)
    {
        Artwork? found = null;
        ShellHarness.PumpUntil(() => (found = rig.View.GetVisualDescendants().OfType<Artwork>().FirstOrDefault(a => a.IsEffectivelyVisible && match(a))) != null);
        return found ?? throw new AssertionException("No matching picture in the results");
    }
}
