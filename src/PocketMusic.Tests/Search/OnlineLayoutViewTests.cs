using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The look of the network results: the pictures, the ends of the lines, the labels, «Всё» with its shelf,
/// the line of the sources and the waiting state.
/// </summary>
public sealed class OnlineLayoutViewTests
{
    private static readonly string[] Titles = ["Creep", "Karma Police", "Let Down", "Airbag", "No Surprises", "Lucky", "Paranoid Android", "Street Spirit"];

    private sealed class Scene : IAsyncDisposable
    {
        public Scene(Action<FakeSource> configure, FakeArtwork? artwork = null)
        {
            Source = new FakeSource();
            configure(Source);
            Artwork = artwork ?? new FakeArtwork();
            Settings = new MemorySettings();
            Settings.Set(SearchViewModel.ModeKey, "FindAndDownload");
            Rig = SearchRig.Start(golden: false, online: library => OnlineRig.Create(library, [Source], new FakeNetwork { IsConnected = true }, artwork: Artwork), settings: Settings);
        }

        public FakeSource Source { get; }

        public FakeArtwork Artwork { get; }

        public MemorySettings Settings { get; }

        public SearchRig Rig { get; }

        public SearchViewModel Model => Rig.Model;

        public SearchView View => Rig.View;

        public async Task SearchAsync(string query = "radiohead")
        {
            await Model.SetQueryAsync(query, SearchInput.Pasted);
            await Model.SubmitAsync();
            Until(() => Model.Online is { HasCards: true });
        }

        public void Until(Func<bool> condition)
        {
            ShellHarness.PumpUntil(condition);
            Rig.Harness.Pump();
            Assert.That(condition(), Is.True);
        }

        public IEnumerable<T> All<T>() where T : Visual => View.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);

        public StackPanel? Section(string title) => All<StackPanel>().FirstOrDefault(p => p.Name == "Section" + title);

        public WindowedRows? List(string title) => Section(title)?.Children.OfType<WindowedRows>().SingleOrDefault();

        public IEnumerable<string?> SourceNames() => All<Control>().Where(c => c.Name == "OnlineSourceItem").Select(AutomationProperties.GetName);

        public bool HasText(string text) => All<TextBlock>().Any(t => t.Text == text);

        public ValueTask DisposeAsync() => Rig.Harness.DisposeAsync();
    }

    private static IReadOnlyList<RawResult> Many(string query) =>
    [
        .. Enumerable.Range(0, 5).Select(i => Raws.Artist("UCartist" + i, "Artist number " + new string((char)('a' + i), 6))),
        .. Enumerable.Range(0, 12).Select(i => Raws.Album("MPREb_" + i, "Album " + new string((char)('a' + i), 5), "Radiohead", 1990 + i)),
        .. Titles.Select((t, i) => Raws.Track($"vid{i:D8}", t, "Radiohead", durationMs: 200_000 + i * 20_000)),
    ];

    // «Всё»

    [AvaloniaTest]
    public async Task All_ShowsAFewOfEveryKindAndEachSectionOffersShowAll()
    {
        await using var s = new Scene(src => src.Results = Many);

        await s.SearchAsync();

        Assert.Multiple(() =>
        {
            Assert.That(s.Section(OnlineSearchTexts.Artists)!.Children.OfType<Control>().Count(c => c is Button), Is.EqualTo(3), "the artists up to three");
            Assert.That(s.Section(OnlineSearchTexts.Tracks)!.Children.OfType<NetworkTrackRow>().Count(), Is.EqualTo(5), "the tracks up to five");
            foreach (var title in new[] { OnlineSearchTexts.Artists, OnlineSearchTexts.Albums, OnlineSearchTexts.Tracks })
                Assert.That(s.Section(title)!.GetVisualDescendants().OfType<Button>().Any(b => b.Content as string == SearchTexts.ShowAll), Is.True, title);
        });
    }

    [AvaloniaTest]
    public async Task All_ShowAllOfTheTracksOpensTheWholeList()
    {
        await using var s = new Scene(src => src.Results = Many);
        await s.SearchAsync();

        var button = s.Section(OnlineSearchTexts.Tracks)!.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == SearchTexts.ShowAll);
        s.Rig.Harness.Click(button);
        s.Until(() => s.Model.Chip == SearchChip.Tracks);
        s.Until(() => s.List(OnlineSearchTexts.Tracks)?.Rows.Count == Titles.Length);

        Assert.That(s.Section(OnlineSearchTexts.Artists), Is.Null, "one kind on the screen");
    }

    [AvaloniaTest]
    public async Task AThousandCopiesBuildOnlyTheRowsAroundTheScreenAndTheLastOneIsReached()
    {
        var tracks = Enumerable.Range(1, 1000).Select(i => Raws.Track($"vid{i:D8}", "Song " + i, "Radiohead", durationMs: 100_000 + i * 10_000)).ToList();
        await using var s = new Scene(src => src.Results = _ => tracks);
        await s.SearchAsync();
        await s.Model.SelectChipAsync(SearchChip.Tracks);
        s.Until(() => s.List(OnlineSearchTexts.Tracks)?.Rows.Count == tracks.Count && s.All<NetworkTrackRow>().Any());
        s.Rig.Harness.Pump();
        Assert.That(s.All<NetworkTrackRow>().Count(), Is.InRange(5, 40));

        for (var step = 0; step < 5; step++)
        {
            s.View.Scroller.Offset = new Vector(0, s.View.Scroller.Extent.Height);
            s.Rig.Harness.Pump();
        }

        s.Until(() => s.All<NetworkTrackRow>().Any(row => row.Card.Primary.Title == "Song 1000"));
        Assert.That(s.All<NetworkTrackRow>().Count(), Is.InRange(5, 40));
    }

    [AvaloniaTest]
    public async Task LongListOfTracksLoadsTheCoversOnlyNearTheScreen()
    {
        var tracks = Enumerable.Range(1, 80).Select(i => Raws.Track($"vid{i:D8}", "Song " + i, "Radiohead", durationMs: 100_000 + i * 10_000)).ToList();
        await using var s = new Scene(src => src.Results = _ => tracks);
        await s.SearchAsync();
        await s.Model.SelectChipAsync(SearchChip.Tracks);
        s.Until(() => s.List(OnlineSearchTexts.Tracks)?.Rows.Count == tracks.Count);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
        s.Rig.Harness.Pump();

        var last = tracks[^1].ThumbnailUrl!;
        Assert.That(s.Artwork.Calls.Select(c => c.Url).Distinct().Count(), Is.LessThan(tracks.Count), "the rows far below wait");
        Assert.That(s.Artwork.Calls.Select(c => c.Url), Does.Not.Contain(last));

        s.View.Scroller.Offset = new Vector(0, s.View.Scroller.Extent.Height);
        s.Until(() => s.Artwork.Calls.Any(c => c.Url == last));
    }

    [AvaloniaTest]
    public async Task All_AlbumsAreAShelfThatScrollsSidewaysAndTheChipAlbumsIsAList()
    {
        await using var s = new Scene(src => src.Results = Many);
        await s.SearchAsync();

        var shelf = s.All<ScrollViewer>().Single(v => v.Name == "AlbumShelf");
        var cards = (StackPanel)shelf.Content!;
        Assert.Multiple(() =>
        {
            Assert.That(cards.Orientation, Is.EqualTo(Orientation.Horizontal));
            Assert.That(cards.GetVisualDescendants().OfType<PocketMusic.DesignSystem.Controls.AlbumCard>().Count(), Is.EqualTo(10), "ten on the shelf, the rest behind «Показать все»");
        });

        await s.Model.SelectChipAsync(SearchChip.Albums);
        s.Until(() => s.All<ScrollViewer>().All(v => v.Name != "AlbumShelf"));
        var list = s.Section(OnlineSearchTexts.Albums)!.Children.OfType<WindowedRows>().Single();
        Assert.That(list.Rows, Has.Count.EqualTo(12), "the whole list in rows");
        s.Until(() => list.Children.OfType<ItemRow>().Any());
    }

    [AvaloniaTest]
    public async Task ReleaseTypesAreInRussian()
    {
        await using var s = new Scene(src => src.Results = _ => [Raws.Album("MPREb_a", "OK Computer", "Radiohead", 1997)]);
        await s.SearchAsync();
        await s.Model.SelectChipAsync(SearchChip.Albums);
        s.Until(() => s.HasText("Radiohead · Альбом · 1997"));

        Assert.That(s.All<TextBlock>().Any(t => t.Text?.Contains("Album") == true && t.Text.Contains('·')), Is.False);
    }

    [TestCase("Album", "Альбом")]
    [TestCase("Single", "Сингл")]
    [TestCase("EP", "EP")]
    [TestCase(null, "")]
    public void ReleaseKinds_HaveRussianNames(string? english, string russian) => Assert.That(OnlineSearchTexts.ReleaseKind(english), Is.EqualTo(russian));

    // The line of the sources and the waiting state

    [AvaloniaTest]
    public async Task TheLineOfTheSourcesSaysHowManyWereFound()
    {
        await using var s = new Scene(src => src.Results = Many);
        await s.SearchAsync();

        s.Until(() => s.Model.Online!.Sources.All(x => x.Status == SourceStatus.Done));
        var found = s.Model.Online!.Sources.Single().Found;

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.GreaterThan(0));
            Assert.That(s.All<WrapPanel>().Any(p => p.Name == "OnlineSourceStatus"), Is.True);
            Assert.That(s.SourceNames(), Does.Contain($"YouTube Music · {found}"));
        });
    }

    [AvaloniaTest]
    public async Task TheLineOfTheSourcesSaysThatASourceIsNotAvailable()
    {
        await using var s = new Scene(src =>
        {
            src.Partial = [Raws.Track("vid00000001", "Glory Box", "Portishead")];
            src.Failure = SourceFailure.Unreachable;
        });

        await s.Model.SetQueryAsync("portishead", SearchInput.Pasted);
        await s.Model.SubmitAsync();
        s.Until(() => s.SourceNames().Any(name => name!.StartsWith("YouTube Music · недоступен", StringComparison.Ordinal)));
    }

    [AvaloniaTest]
    public async Task WhileTheSourceAnswersTheScreenSaysWhereItSearchesAndShowsSkeletonRows()
    {
        await using var s = new Scene(src =>
        {
            src.Gate = new TaskCompletionSource();
            src.Results = Many;
        });

        var search = s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Model.OnlineState == OnlineScreenState.Searching);

        Assert.Multiple(() =>
        {
            Assert.That(s.HasText("Ищем в YouTube Music…"), Is.True);
            Assert.That(s.All<Grid>().Count(g => g.Name == "OnlineSkeleton"), Is.GreaterThanOrEqualTo(4));
        });
        s.Source.Gate!.SetResult();
        await search;
    }

    [AvaloniaTest]
    public async Task UncheckedDurationWrapsInTheAvailableTrackWidth()
    {
        await using var s = new Scene(src => src.Results = _ => [Raws.Track("vid00000001", "Unknown length", "Portishead", durationMs: null)]);
        await s.SearchAsync();
        var row = s.All<NetworkTrackRow>().Single();
        var duration = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == OnlineSearchTexts.DurationUnchecked);
        duration.Measure(new Avalonia.Size(90, double.PositiveInfinity));
        Assert.Multiple(() =>
        {
            Assert.That(duration.TextWrapping, Is.EqualTo(Avalonia.Media.TextWrapping.Wrap));
            Assert.That(duration.TextTrimming, Is.EqualTo(Avalonia.Media.TextTrimming.None));
            Assert.That(duration.TextLayout.TextLines, Has.Count.GreaterThan(1));
        });
    }

    // The rows

    [AvaloniaTest]
    public async Task ALongTitleEndsWithAnEllipsisInsideItsColumnAndNeverReachesTheLength()
    {
        const string title = "Never Gonna Give You Up (The Pride of the Longest Recording Title in the Whole Catalogue of the Source)";
        await using var s = new Scene(src => src.Results = _ => [Raws.Track("vid00000001", title, "Rick Astley", durationMs: 213_000)]);
        await s.SearchAsync();
        s.Rig.Harness.Pump();

        var row = s.All<NetworkTrackRow>().Single();
        var name = row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == title);
        var length = row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "3:33");
        var nameEnd = name.TranslatePoint(new Point(name.Bounds.Width, 0), row)!.Value.X;
        var lengthStart = length.TranslatePoint(default, row)!.Value.X;

        Assert.Multiple(() =>
        {
            Assert.That(name.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
            Assert.That(name.MaxLines, Is.EqualTo(1));
            Assert.That(nameEnd, Is.LessThanOrEqualTo(lengthStart), "the title stops before the length column");
        });
    }

    [AvaloniaTest]
    public async Task NarrowSearchAtLargeTypeKeepsFullArtistAndTrackSurfaces()
    {
        const string artist = "Исполнитель с очень длинным именем, которое занимает больше одной строки";
        const string track = "Очень длинное название концертной записи в полной версии";
        await using var s = new Scene(src => src.Results = _ =>
        [
            Raws.Artist("UClongname", artist),
            Raws.Track("vid00000001", track, artist, durationMs: 213_000),
        ]);
        var window = s.Rig.Harness.Window;
        window.Width = 280;
        DesignSystem.Typography.Apply(window.Resources, new DesignControlTests.Font(1.3));
        await s.SearchAsync();

        var artistRow = s.Section(OnlineSearchTexts.Artists)!.Children.OfType<ItemSurface>().Single();
        Assert.That(AutomationProperties.GetName(artistRow), Does.Contain(artist));
        var artistLabel = artistRow.GetVisualDescendants().OfType<TextBlock>().Single(label => label.Text == artist);
        var trackRow = s.All<NetworkTrackRow>().Single();
        var trackTitle = trackRow.GetVisualDescendants().OfType<TextBlock>().Single(label => label.Text == track);
        var download = trackRow.Button;
        Assert.Multiple(() =>
        {
            Assert.That(artistRow.Bounds.Width, Is.EqualTo(s.View.Scroller.Viewport.Width));
            Assert.That(artistLabel.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
            Assert.That(trackTitle.Bounds.Width, Is.GreaterThan(0));
            Assert.That(trackTitle.TranslatePoint(new Point(trackTitle.Bounds.Width, 0), trackRow)!.Value.X,
                Is.LessThan(download.TranslatePoint(default, trackRow)!.Value.X));
            Assert.That(download.TranslatePoint(new Point(download.Bounds.Width, 0), trackRow)!.Value.X,
                Is.LessThanOrEqualTo(trackRow.Bounds.Width));
        });
        DesignResourceTests.AssertSharedRows(s.View);
        DesignControlTests.AssertItemFeedback(window, artistRow, artistRow);
        DesignControlTests.AssertItemFeedback(window, trackRow, trackRow.GetVisualDescendants().OfType<ItemSurface>().Single());
    }

    [AvaloniaTest]
    public async Task LabelsAreCompactAndTakeNoLineOfTheirOwn()
    {
        await using var s = new Scene(src => src.Results = _ =>
        [
            Raws.Track("vid00000001", "Creep (Live)", "Radiohead", durationMs: 239_000),
            Raws.Track("vid00000002", "Lucky", "Fan", durationMs: 249_000, officiality: 0.2),
        ]);
        await s.SearchAsync();

        var live = s.All<NetworkTrackRow>().First(r => r.Card.Primary.Raw.Id == "vid00000001");
        var upload = s.All<NetworkTrackRow>().First(r => r.Card.Primary.Raw.Id == "vid00000002");
        Control? Chip(NetworkTrackRow row, string text) => row.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == text)?.Parent as Border;

        Assert.Multiple(() =>
        {
            Assert.That(Chip(live, "LIVE"), Is.Not.Null, "the version label after the title");
            var official = Chip(live, OnlineSearchTexts.Official);
            Assert.That(official, Is.TypeOf<Border>());
            Assert.That(official!.VerticalAlignment, Is.EqualTo(VerticalAlignment.Center));
            Assert.That(official.Bounds.Height, Is.EqualTo(official.DesiredSize.Height).Within(.5));
            Assert.That(Chip(upload, OnlineSearchTexts.ReuploadLabel), Is.Not.Null);
            Assert.That(upload.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == OnlineSearchTexts.Reupload), Is.False, "no long phrase on a line of its own");
            Assert.That(live.Bounds.Height, Is.LessThanOrEqualTo(72), "two lines, as a row of a track (64 dp)");
        });
    }

    // The pictures

    [AvaloniaTest]
    public async Task EveryKindOfResultShowsItsPictureAndArtistsAreRound()
    {
        await using var s = new Scene(src => src.Results = _ =>
        [
            Raws.Artist("UCradiohead", "Radiohead"),
            Raws.Album("MPREb_okcomputer", "OK Computer", "Radiohead"),
            Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000),
        ]);
        await s.SearchAsync();

        var tile = s.All<PocketMusic.DesignSystem.Controls.AlbumCard>().Single();
        var row = s.All<NetworkTrackRow>().Single();
        var round = s.All<Artwork>().Single(a => a.CornerRadius == new CornerRadius(28));
        s.Until(() => tile.Cover.Source is not null && row.Cover.Source is not null && round.Source is not null);

        Assert.Multiple(() =>
        {
            Assert.That(s.Artwork.Calls.Select(c => c.Intent), Has.All.Not.Null, "every picture goes under the trigger of the search");
            Assert.That(s.Artwork.Calls.Select(c => c.SizePx), Does.Contain(48).And.Contain(56).And.Contain(144), "a row asks for the size it shows");
        });
    }

    [AvaloniaTest]
    public async Task NothingIsRequestedUntilTheOwnerSearches()
    {
        await using var s = new Scene(src => src.Results = Many);

        await s.Model.SetQueryAsync("ab", SearchInput.Typed);
        await s.Model.SelectModeAsync(SearchMode.Collection);
        await s.Model.SelectModeAsync(SearchMode.FindAndDownload);
        s.Rig.Harness.Pump();

        Assert.That(s.Artwork.Calls, Is.Empty);
        Assert.That(s.Source.Calls, Is.Empty);
    }

    [AvaloniaTest]
    public async Task ResultsWithoutATriggerAskForThePictureWithoutAnIntent()
    {
        await using var s = new Scene(src => src.Results = Many);

        var bytes = await s.Model.LoadArtworkAsync("https://yt3.googleusercontent.com/x=w60-h60", 64, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(bytes, Is.Null);
            Assert.That(s.Artwork.Calls.Single().Intent, Is.Null);
        });
    }
}
