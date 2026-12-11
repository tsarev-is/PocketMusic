using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Shell;
using OwnedState = PocketMusic.Core.Search.Online.OwnedState;

namespace PocketMusic.Tests.LibraryUi;

/// <summary>
/// The seeded collection has no covers: every album, artist and playlist shows its placeholder picture.
/// </summary>
public sealed partial class LibraryScreenTests
{
    private static Artwork Slot(ShellHarness h, double side, PlaceholderArt expected)
    {
        Artwork? found = null;
        ShellHarness.PumpUntil(() => (found = Find<Artwork>(Screen(h), art => art.Width == side && art.ShownFallback == expected)) != null);
        return found ?? throw new AssertionException($"No {side} dp slot with {expected}");
    }

    [AvaloniaTest]
    public async Task AlbumsWithoutCoversShowTheirOwnPictureInTheGridTheTrackRowsAndTheHeader()
    {
        await using var h = Start();
        h.Click(Button(Screen(h), "Альбомы"));
        Rendered(h, "3 альбома");
        h.Pump();
        var cards = Screen(h).GetVisualDescendants().OfType<AlbumCard>().Where(card => card.Tag is ListRow).ToList();
        Assert.That(cards, Has.Count.EqualTo(3));
        foreach (var card in cards)
        {
            // The picture follows the album, not its place in the grid, so a different sort keeps it.
            var row = (ListRow)card.Tag!;
            Assert.That(card.Cover.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForRelease(row.Id)), row.Title);
            Assert.That(card.Cover.Placeholder.IsVisible, Is.False);
        }

        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "24 трека · 24 мин");
        h.Pump();
        var tracks = Screen(h).GetVisualDescendants().OfType<TrackRow>().Where(track => track.Tag is ListRow { ReleaseId: not null }).ToList();
        Assert.That(tracks, Is.Not.Empty);
        foreach (var track in tracks)
        {
            var row = (ListRow)track.Tag!;
            Assert.That(track.ArtworkSlot.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForRelease(row.ReleaseId!.Value)), row.Title);
        }

        h.Navigator.Open(new AlbumRef(3));
        Rendered(h, "Album 3");
        Assert.That(Slot(h, 220, ArtworkPlaceholders.ForRelease(3)).CornerRadius.TopLeft, Is.EqualTo(12));
    }

    [AvaloniaTest]
    public async Task AnArtistKeepsTheirMbidPictureInSearchTheArtistPageAndTheLibrary()
    {
        const string mbid = "a8d9f3fd-2a44-46e7-9c2c-c8924122320d";
        const PlaceholderArt expected = PlaceholderArt.ArtistRose;
        SearchViewModel search = null!;
        await using var h = Start(arrange: h =>
        {
            h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE artist SET mbid=@mbid WHERE id=1", ("@mbid", mbid))).GetAwaiter().GetResult();
            actions.Pins.PinAsync(new("artist", 1)).GetAwaiter().GetResult();
        }, configureRoots: (h, roots) => search = RegisterArtistSearch(h, roots));
        using var searchLifetime = search;
        Assert.That(Slot(h, 104, expected).CornerRadius.TopLeft, Is.EqualTo(52));
        h.Click(Button(Screen(h), "Исполнители"));
        Rendered(h, "2 исполнителя");
        var row = Slot(h, 56, expected);
        Assert.That(row.CornerRadius.TopLeft, Is.EqualTo(28), "cropped to a circle");

        h.Shell.SelectTab(TabId.Search);
        h.View.FinishTransitions();
        h.Pump();
        var searchView = (SearchView)h.Shell.SelectedTab.Stack.Top.GetOrCreateView();
        await search.SetQueryAsync("Земфира", SearchInput.Pasted);
        ShellHarness.PumpUntil(() => search.Results?.Best?.Item is SearchArtist);
        var best = Find<Artwork>(searchView, a => a.Width == 72);
        var artistRow = Find<Artwork>(searchView, a => a.Width == 56);
        Assert.That(best?.ShownFallback, Is.EqualTo(expected));
        Assert.That(artistRow?.ShownFallback, Is.EqualTo(expected));

        await search.OpenAsync(SearchKind.Artist, search.Results!.Artists.Single());
        Rendered(h, "Земфира");
        var header = Slot(h, 168, expected);
        Assert.That(header.CornerRadius.TopLeft, Is.EqualTo(84));

        Assert.That(h.Shell.HandleBack(), Is.True);
        h.View.FinishTransitions();
        h.Pump();
        await search.ClearQueryAsync();
        h.Pump();
        var recent = Find<StackPanel>(searchView, c => c.Name == "RecentObjects");
        Assert.That(recent, Is.Not.Null);
        Assert.That(Find<Artwork>(recent!, a => a.Width == 56)?.ShownFallback, Is.EqualTo(expected));
    }

    [AvaloniaTest]
    [TestCase("YouTubeMusic", null)]
    [TestCase("SoundCloud", "a8d9f3fd-2a44-46e7-9c2c-c8924122320d")]
    public async Task AnOwnedArtistShowsTheLibraryPictureInNetworkSearch(string provider, string? mbid)
    {
        var source = new FakeSource
        {
            Id = provider,
            Results = _ => [Raws.Artist("UCZemfira", "Zemfira") with { Source = provider, ThumbnailUrl = null }],
        };
        var expected = ArtworkPlaceholders.ForArtist("Земфира", mbid);
        SearchViewModel search = null!;
        await using var h = Start(arrange: h => h.Library.Writer.ExecuteAsync(c =>
            c.Execute("UPDATE artist SET mbid=@mbid WHERE id=1", ("@mbid", mbid))).GetAwaiter().GetResult(),
            configureRoots: (h, roots) => search = RegisterArtistSearch(h, roots, source));
        using var searchLifetime = search;
        h.Click(Button(Screen(h), "Исполнители"));
        var libraryPicture = Slot(h, 56, expected).ShownFallback;

        h.Shell.SelectTab(TabId.Search);
        h.View.FinishTransitions();
        h.Pump();
        await search.SubmitAsyncWith("Zemfira");
        h.Pump();
        var view = (SearchView)h.Shell.SelectedTab.Stack.Top.GetOrCreateView();
        var online = search.Online!;
        var card = online.Artists.Single();
        Assert.That(card.Owned.State, Is.EqualTo(OwnedState.Yes));
        Assert.That(Find<Artwork>(view, a => a.Width == 56)?.ShownFallback, Is.EqualTo(libraryPicture));

        var legacy = online with { Artists = [card with { ArtworkFallback = null }] };
        var restored = await OnlineRig.Create(h.Library, source).RestoreArtistArtworkAsync(legacy);
        Assert.That(restored.Artists.Single().Placeholder, Is.EqualTo(libraryPicture));
    }

    private static SearchViewModel RegisterArtistSearch(ShellHarness h, TabRootRegistry roots, FakeSource? source = null)
    {
        var index = new FakeIndexStatus();
        var history = new SearchHistory(h.Library.Writer, h.Library.Database, h.Library.Time);
        var settings = new MemorySettings();
        if (source is not null)
            settings.Set(SearchViewModel.ModeKey, nameof(SearchMode.FindAndDownload));
        var model = new SearchViewModel(new ControlledSearch(h.Library.Database, index), history, new TestSearchHost(h),
            h.Playback, index, h.Playback.Clock, online: source is null ? null : OnlineRig.Create(h.Library, source), settings: settings);
        SearchPages.Root(roots, model);
        return model;
    }

    [AvaloniaTest]
    public async Task AnArtistWhoseAlbumsHaveCoversStillShowsTheArtistPictureInTheRowThePinAndTheHeader()
    {
        var expected = ArtworkPlaceholders.ForArtist("Земфира");
        await using var h = Start(arrange: h =>
        {
            h.Playback.Catalogue.WithArtwork = true;
            h.Library.Writer.ExecuteAsync(c => c.Execute("""
                INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES(1,'album-cover','embedded','x.mp3','image/jpeg');
                UPDATE release SET artwork_id=1;
                UPDATE file SET artwork_id=1;
                """)).GetAwaiter().GetResult();
            actions.Pins.PinAsync(new("artist", 1)).GetAwaiter().GetResult();
        });

        // The pinned card on the library root.
        var pin = Slot(h, 104, expected);
        Assert.That(pin.CornerRadius.TopLeft, Is.EqualTo(52), "cropped to a circle");

        h.Click(Button(Screen(h), "Исполнители"));
        Rendered(h, "2 исполнителя");
        var row = Slot(h, 56, expected);
        Assert.That(row.CornerRadius.TopLeft, Is.EqualTo(28));

        h.Navigator.Open(new ArtistRef(1));
        Rendered(h, "Земфира");
        var header = Slot(h, 168, expected);
        Assert.That(header.CornerRadius.TopLeft, Is.EqualTo(84));

        // The albums of the artist keep their covers: only the artist's own picture is the placeholder.
        ShellHarness.PumpUntil(() => Find<Artwork>(Screen(h), art => art.Source is not null) != null);
        h.Pump();
        Assert.That(Find<Artwork>(Screen(h), art => art.Source is not null && art.Fallback == expected), Is.Null,
            "no album cover stands in for the artist");
        Assert.That(header.Source, Is.Null);
    }

    [AvaloniaTest]
    public async Task PressingAnAlbumCardInTheGridHighlightsThatCardOnly()
    {
        await using var h = Start();
        h.Click(Button(Screen(h), "Альбомы"));
        Rendered(h, "3 альбома");
        h.Pump();
        var cards = Screen(h).GetVisualDescendants().OfType<AlbumCard>().Where(card => card.Tag is ListRow).ToList();
        var left = cards.First();
        var line = left.FindAncestorOfType<ListBoxItem>()!;
        Assert.That(cards.Count(card => card.FindAncestorOfType<ListBoxItem>() == line), Is.EqualTo(2), "two cards share the grid line");
        var right = cards.Single(card => card != left && card.FindAncestorOfType<ListBoxItem>() == line);
        var point = h.BoundsInWindow(left).Center;
        var leftFeedback = left.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ItemFeedback");
        var rightFeedback = right.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ItemFeedback");
        leftFeedback.Transitions = rightFeedback.Transitions = null;

        h.Window.MouseDown(point, Avalonia.Input.MouseButton.Left);
        h.Pump();
        try
        {
            Assert.That(leftFeedback.Bounds.Size, Is.EqualTo(left.Bounds.Size));
            Assert.That(leftFeedback.Opacity, Is.GreaterThan(0), "the pressed card shows its feedback");
            Assert.That(rightFeedback.Opacity, Is.Zero, "the adjacent card stays unlit");
            var presenter = line.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
                .First(p => p.TemplatedParent == line);
            var lit = line.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
                .Where(p => p.Background is Avalonia.Media.ISolidColorBrush { Color.A: > 0 } && p.Bounds.Width >= line.Bounds.Width - 1)
                .Select(p => p.Name + " of " + p.TemplatedParent?.GetType().Name + " " + p.Background).ToList();
            Assert.That(lit, Is.Empty, "nothing as wide as the grid line is lit behind both cards");
            Assert.That(presenter.Background is null or Avalonia.Media.ISolidColorBrush { Color.A: 0 }, Is.True,
                "the grid line behind both cards stays unlit: " + presenter.Background);
            Assert.That(line.Background is null or Avalonia.Media.ISolidColorBrush { Color.A: 0 }, Is.True);
        }
        finally
        {
            h.Window.MouseMove(point + new Vector(0, 2000));
            h.Window.MouseUp(point + new Vector(0, 2000), Avalonia.Input.MouseButton.Left);
            h.Pump();
        }
    }

    [AvaloniaTest]
    public async Task AMessageOverTheEndOfAListKeepsItsLastRowInSightAndMovesNoOtherList()
    {
        await using var h = Start(40, player: true);
        h.StartAlbum();
        h.Click(Button(Screen(h), "Треки"));
        ShellHarness.PumpUntil(() => Screen(h).GetVisualDescendants().OfType<TrackRow>().Any());
        var list = Find<ListBox>(Screen(h), _ => true)!;
        var scroller = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        list.ScrollIntoView(list.ItemCount - 1);
        h.Pump();
        scroller.Offset = scroller.Offset.WithY(scroller.Extent.Height);
        h.Pump();

        h.Snackbars.Show(new PocketMusic.DesignSystem.SnackbarMessage("Добавлено 1 трек в «Дорога»"));
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
        h.Pump();

        var message = h.Get<SnackbarHost>("Snackbars");
        Assert.That(message.IsVisible, Is.True);
        var top = h.BoundsInWindow(message).Top;
        var last = Screen(h).GetVisualDescendants().OfType<TrackRow>().Where(row => row.IsEffectivelyVisible && row.Tag is ListRow)
            .MaxBy(row => h.BoundsInWindow(row).Top)!;
        Assert.That(h.BoundsInWindow(last).Bottom, Is.LessThanOrEqualTo(top + 0.5), "the last row stands above the message");
        Assert.That(scroller.Offset.Y, Is.EqualTo(scroller.Extent.Height - scroller.Viewport.Height).Within(1), "the list stays at its end");

        // The message goes: the list takes the space back.
        h.Snackbars.Dismiss(h.Snackbars.Current!);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
        h.Pump();
        Assert.That(h.BoundsInWindow(list).Bottom, Is.GreaterThan(top + 1));
        // In the middle of the list nothing moves under the finger: the rows keep their places and only the covered strip is given up.
        scroller.Offset = scroller.Offset.WithY((scroller.Extent.Height - scroller.Viewport.Height) / 2);
        h.Pump();
        var rows = Screen(h).GetVisualDescendants().OfType<TrackRow>().Where(row => row.IsEffectivelyVisible && row.Tag is ListRow)
            .ToDictionary(row => ((ListRow)row.Tag!).Id, row => h.BoundsInWindow(row).Top);
        var offset = scroller.Offset.Y;
        h.Snackbars.Show(new PocketMusic.DesignSystem.SnackbarMessage("Добавлено 1 трек в «Дорога»"));
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
        h.Pump();
        Assert.That(scroller.Offset.Y, Is.EqualTo(offset).Within(0.5));
        foreach (var row in Screen(h).GetVisualDescendants().OfType<TrackRow>().Where(row => row.IsEffectivelyVisible && row.Tag is ListRow))
        {
            var id = ((ListRow)row.Tag!).Id;
            if (rows.TryGetValue(id, out var before))
                Assert.That(h.BoundsInWindow(row).Top, Is.EqualTo(before).Within(0.5), "row " + id + " stays in place");
        }
    }

    [AvaloniaTest]
    public async Task TheActionSheetOfATrackWithoutACoverShowsThePictureOfItsAlbum()
    {
        await using var h = Start();
        var row = (await actions.Catalogue.List(new(Section.Tracks, new(ListSort.Name), Track: 1)).GetPageAsync(0)).Single();
        Assert.That(row.Cover, Is.Null);
        actions.Show(1, PocketMusic.Player.TrackMenuContext.Search);
        Button(h.View.Sheets, "Играть следующим");
        var art = Find<Artwork>(h.View.Sheets, art => art.Name == "ActionMenuArtwork")!;
        Assert.That(art.Source, Is.Null);
        Assert.That(art.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForTrack(1, row.ReleaseId)), "the picture of the row, not the note");
        Assert.That(art.Placeholder.IsVisible, Is.False);
    }

    [AvaloniaTest]
    [TestCase(810)]
    [TestCase(825)]
    [TestCase(840)]
    public async Task ATrackAddedToAShortPlaylistIsInSightAboveTheConfirmation(double height)
    {
        await using var h = Start(40, player: true, height: height);
        h.StartAlbum();
        var id = await actions.Playlists.CreateAsync("Дорога", [2, 3, 4]);
        h.Navigator.Open(new PlaylistRef(id));
        h.Click(Button(Screen(h), "Добавить треки"));
        Rendered(h, "Добавить треки");
        CheckBox? check = null;
        ShellHarness.PumpUntil(() => (check = Find<CheckBox>(Screen(h), c => c.Content is string text && text.StartsWith("Song 000001"))) != null);
        check!.IsChecked = true;
        h.Click(Button(Screen(h), "Добавить (1)"));
        ShellHarness.PumpUntil(() => Screen(h).Model.Target is PlaylistRef);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
        h.Pump();

        var message = h.Get<SnackbarHost>("Snackbars");
        Assert.That(message.IsVisible, Is.True);
        TrackRow? added = null;
        // The page reloads on a timer: run the dispatcher loop, not only its queue.
        for (var i = 0; i < 50 && (added = Screen(h).GetVisualDescendants().OfType<TrackRow>()
            .FirstOrDefault(row => row.IsEffectivelyVisible && row.Tag is ListRow { Id: 1 })) == null; i++)
            ShellHarness.Wait(TimeSpan.FromMilliseconds(100));
        ShellHarness.Wait(TimeSpan.FromMilliseconds(300));
        h.Pump();
        Assert.That(added, Is.Not.Null, "the added track is on screen: " + string.Join(", ", Screen(h).GetVisualDescendants().OfType<TrackRow>()
            .Where(row => row.Tag is ListRow).Select(row => ((ListRow)row.Tag!).Id + (row.IsEffectivelyVisible ? "v" : "h") + "@" + h.BoundsInWindow(row).Top)));
        var list = Find<ListBox>(Screen(h), _ => true)!;
        Assert.That(h.BoundsInWindow(added!).Top, Is.GreaterThanOrEqualTo(h.BoundsInWindow(list).Top - 0.5));
        var sv = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.That(h.BoundsInWindow(added!).Bottom, Is.LessThanOrEqualTo(h.BoundsInWindow(message).Top + 0.5),
            $"above the confirmation: offset {sv.Offset.Y} extent {sv.Extent.Height} viewport {sv.Viewport.Height} list {h.BoundsInWindow(list)} content {h.BoundsInWindow(h.Get<Avalonia.Controls.DockPanel>("ContentArea"))}");
    }

    [AvaloniaTest]
    public async Task APlaylistWithoutACoverOrAMosaicShowsThePlaylistPicture()
    {
        await using var h = Start(arrange: h => h.Library.Writer.ExecuteAsync(c =>
            c.Execute("INSERT INTO playlist(id,name,name_norm) VALUES(1,'Дорога','дорога')")).GetAwaiter().GetResult());
        h.Click(Button(Screen(h), "Плейлисты"));
        Slot(h, 48, PlaceholderArt.Playlist);

        h.Navigator.Open(new PlaylistRef(1));
        Rendered(h, "Дорога");
        Slot(h, 144, PlaceholderArt.Playlist);
    }

    [AvaloniaTest]
    public async Task ACoverThatArrivesLateInALongListMovesNoRowAndKeepsTheScroll()
    {
        var covers = new GatedCovers();
        await using var h = Start(90, artwork: covers, arrange: h => h.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES(1,'c1','embedded','x.mp3','image/jpeg');
            UPDATE file SET artwork_id=1;
            """)).GetAwaiter().GetResult());
        h.Click(Button(Screen(h), "Треки"));
        List<TrackRow> Rows() => Screen(h).GetVisualDescendants().OfType<TrackRow>()
            .Where(row => row.IsEffectivelyVisible && row.Tag is ListRow).ToList();
        ShellHarness.PumpUntil(() => Rows().Count > 0);
        var list = Find<ListBox>(Screen(h), _ => true)!;
        var scroller = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        list.ScrollIntoView(list.ItemCount / 2);
        h.Pump();
        ShellHarness.PumpUntil(() => covers.Requests > 0);
        h.Pump();

        // The covers are still being read: every row shows its album's picture in the reserved slot.
        var offset = scroller.Offset;
        Assert.That(offset.Y, Is.Positive, "the list is scrolled into its middle");
        var before = Rows().ToDictionary(row => ((ListRow)row.Tag!).Id, row => (Row: h.BoundsInWindow(row), Slot: h.BoundsInWindow(row.ArtworkSlot)));
        Assert.That(before, Has.Count.GreaterThan(3));
        Assert.That(Rows().All(row => row.ArtworkSource is null && row.ArtworkSlot.ShownFallback is not null));

        covers.Gate.SetResult();
        ShellHarness.PumpUntil(() => Rows().All(row => row.ArtworkSource is not null));
        h.Pump();

        Assert.That(Rows().All(row => row.ArtworkSource is not null), "the covers arrived");
        Assert.That(scroller.Offset, Is.EqualTo(offset), "the scroll position stays");
        var after = Rows().ToDictionary(row => ((ListRow)row.Tag!).Id, row => (Row: h.BoundsInWindow(row), Slot: h.BoundsInWindow(row.ArtworkSlot)));
        Assert.That(after.Keys, Is.EquivalentTo(before.Keys), "the same rows are on screen");
        foreach (var (id, bounds) in before)
        {
            Assert.That(after[id], Is.EqualTo(bounds), "row " + id + " did not move or resize");
        }
    }

    /// <summary>
    /// Reads covers only once the gate opens, the way a slow thumbnail decode does.
    /// </summary>
    private sealed class GatedCovers : ITrackInfoSource
    {
        private int requests;

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Requests => Volatile.Read(ref requests);

        public Task<IReadOnlyDictionary<long, Core.Playback.PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds) =>
            Task.FromResult<IReadOnlyDictionary<long, Core.Playback.PlaybackTrack>>(new Dictionary<long, Core.Playback.PlaybackTrack>());

        public async Task<Bitmap?> LoadCoverAsync(string? artworkHash, int size)
        {
            Interlocked.Increment(ref requests);
            await Gate.Task.ConfigureAwait(false);
            return new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        }
    }
}
