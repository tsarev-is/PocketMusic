using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Library.Data;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using AlbumCard = PocketMusic.DesignSystem.Controls.AlbumCard;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The search screen on the real shell: states, sections, chips, actions, keyboard, saved state, history, voice, accessibility.
/// </summary>
public sealed class SearchViewTests
{
    [AvaloniaTest]
    public async Task PastingALinkOnlyOffersTheDownloadUntilTheCardIsPressed()
    {
        await using var h = await Acquisition.DownloadHarness.CreateAsync();
        using var messages = new DesignSystem.SnackbarQueue(h.Library.Time, new DesignBehaviorTests.Timeout());
        using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider();
        var intake = new Downloads.LinkIntake(h.Coordinator, messages, services);
        var rig = SearchRig.Start(golden: false, links: intake);
        await using var shell = rig.Harness;
        await intake.ReceiveAsync("Текст без адреса");
        shell.Pump();
        Assert.That(messages.Current!.Text, Is.EqualTo("В тексте нет ссылки"));
        messages.Dismiss(messages.Current!);
        await rig.Model.SetQueryAsync("https://soundcloud.com/artist/track");
        Await(rig, () => Find<Button>(rig, b => b.Name == "DownloadLink") != null);
        var card = Find<Button>(rig, b => b.Name == "DownloadLink")!;
        Assert.That(card.Content, Is.EqualTo("Скачать по ссылке · SoundCloud"));
        Assert.That(await h.Store.GetAllAsync(), Is.Empty);
        Assert.That(await h.Library.Database.ReadAsync(c => c.Scalar<long>("SELECT count(*) FROM outbound_log")), Is.Zero);
        shell.Click(card);
        await Task.Yield();
        ShellHarness.PumpUntil(() => messages.Current is not null);
        Assert.That(messages.Current!.Text, Is.EqualTo("Ссылка добавлена в загрузки"));
        Assert.That(messages.Current.ActionLabel, Is.EqualTo("Открыть"));
        await intake.ReceiveAsync("https://youtu.be/a?si=1 https://youtu.be/a https://youtu.be/b");
        Assert.That(await h.Store.GetAllAsync(), Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    public async Task ChannelActionOpensFindAndDownloadWithTheArtistName()
    {
        await using var h = await Acquisition.DownloadHarness.CreateAsync();
        Downloads.DownloadsViewModel? downloads = null;
        var source = new FakeSource();
        var rig = SearchRig.Start(golden: false, online: library => OnlineRig.Create(library, source), configureRoots: (host, roots) =>
        {
            downloads = new(h.Coordinator, host.Navigator, h.Settings, h.Library.Storage, time: h.Library.Time);
            host.AddDownloads(downloads);
        });
        await using var shell = rig.Harness;
        using var model = downloads!;
        var id = await h.Coordinator.EnqueueAsync(Core.Acquisition.DownloadLinks.Parse("https://youtube.com/@Example")!.Request(true));
        shell.OpenDownloads();
        await model.RefreshAsync();
        shell.View.FinishTransitions();
        shell.Pump();
        shell.Click("DownloadAction.FindArtist." + id);
        ShellHarness.PumpUntil(() => source.Calls.Count == 1);
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
        Assert.That(rig.Model.Mode, Is.EqualTo(SearchMode.FindAndDownload));
        Assert.That(rig.Model.Query, Is.EqualTo("Example"));
        Assert.That(source.Calls.Single(), Is.EqualTo(("Example", OutboundOperation.SourceSearch)));
        Await(rig, () => HasText(rig, "Найти и скачать"));
    }

    private static IEnumerable<T> All<T>(SearchRig rig) where T : Visual => rig.View.GetVisualDescendants().OfType<T>();

    private static T? Find<T>(SearchRig rig, Func<T, bool> match) where T : Control =>
        All<T>(rig).FirstOrDefault(c => c.IsEffectivelyVisible && match(c));

    // Section headings (level 2); chips carry the same words.
    private static bool HasHeading(SearchRig rig, string text) =>
        Find<TextBlock>(rig, t => t.Text == text && AutomationProperties.GetHeadingLevel(t) == 2) != null;

    private static bool HasText(SearchRig rig, string text) => Find<TextBlock>(rig, t => t.Text == text) != null;

    private static void Await(SearchRig rig, Func<bool> condition)
    {
        ShellHarness.PumpUntil(condition);
        rig.Harness.Pump();
        Assert.That(condition(), Is.True);
    }

    private static void Type(SearchRig rig, string text)
    {
        rig.View.Field.Box.Text = text;
        rig.Harness.Pump();
    }

    private static Button ButtonNamed(SearchRig rig, string name)
    {
        Button? button = null;
        ShellHarness.PumpUntil(() => (button = Find<Button>(rig, b => AutomationProperties.GetName(b) == name || b.Content as string == name)) != null);
        return button ?? throw new AssertionException($"No visible button «{name}»");
    }

    // The harness raises Click only; the buttons of the state templates run commands.
    private static void Press(SearchRig rig, Button button)
    {
        button.Command!.Execute(button.CommandParameter);
        rig.Harness.Pump();
    }

    private static void Show(SearchRig rig, string query, SearchChip? chip = null)
    {
        Type(rig, query);
        Await(rig, () => rig.Model.Results?.Query == query && rig.Model.State != SearchScreenState.Recent);
        if (chip is { } selected)
        {
            _ = rig.Model.SelectChipAsync(selected);
            Await(rig, () => rig.Model.Results?.Chip == selected);
        }

        rig.Harness.Pump();
    }

    // Пустой запрос

    [AvaloniaTest]
    public async Task EntryDoesNotRaiseTheKeyboard_AndTheRecentListsAreEmptyOnFirstStart()
    {
        await using var h = new Disposer(SearchRig.Start(golden: false));
        var rig = h.Rig;
        Await(rig, () => rig.Model.State == SearchScreenState.Recent);
        Assert.Multiple(() =>
        {
            Assert.That(rig.View.Field.Box.IsFocused, Is.False);
            Assert.That(HasText(rig, SearchTexts.RecentQueries), Is.False);
            Assert.That(HasText(rig, SearchTexts.RecentObjects), Is.False);
            Assert.That(HasText(rig, SearchTexts.Genres), Is.False);
            Assert.That(Find<Button>(rig, b => b.Name == "ClearHistory"), Is.Null);
            Assert.That(Find<ChipStrip>(rig, _ => true), Is.Null, "no chips without a query");
        });
    }

    [AvaloniaTest]
    public async Task EmptyQuery_ShowsRecentQueriesRecentObjectsAndGenreTiles()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        await rig.History.RecordQueryAsync("радиохед");
        var album = (await rig.Search.QueryAsync("OK Computer", SearchChip.Albums)).Albums[0];
        await rig.History.RecordObjectAsync(SearchKind.Album, album.Id);
        await rig.Model.RefreshAsync();
        rig.Harness.Pump();

        Await(rig, () => HasText(rig, SearchTexts.RecentQueries));
        Assert.Multiple(() =>
        {
            Assert.That(HasText(rig, "радиохед"), Is.True);
            Assert.That(HasText(rig, SearchTexts.RecentObjects), Is.True);
            Assert.That(HasText(rig, "OK Computer"), Is.True);
            Assert.That(HasText(rig, SearchTexts.Genres), Is.True);
            Assert.That(Find<Button>(rig, b => b.Name == "GenreRock"), Is.Not.Null, "a tile for the genre «Rock»");
        });
    }

    [AvaloniaTest]
    [TestCase("dark", false)]
    [TestCase("light", false)]
    [TestCase("mixed", false)]
    [TestCase("none", false)]
    [TestCase("dark", true)]
    [TestCase("light", true)]
    [TestCase("mixed", true)]
    [TestCase("none", true)]
    public async Task GenreTileTextHasContrastOverCoverGradientsInBothThemes(string palette, bool darkTheme)
    {
        var requested = new List<string?>();
        await using var test = new Disposer(SearchRig.Start(golden: false, theme: darkTheme ? ThemeVariant.Dark : ThemeVariant.Light,
            arrange: lib =>
            {
                LibraryUi.UiCollection.Seed(lib, tracks: 8, albums: 2).GetAwaiter().GetResult();
                lib.Writer.ExecuteAsync(db => db.Execute("""
                    INSERT INTO track_genre SELECT id, 'Рок' FROM track;
                    INSERT INTO artwork(id,sha256,source_kind,source_path,mime)
                    SELECT id, 'cover-' || id, 'embedded', 'song', 'image/jpeg' FROM release;
                    UPDATE release SET artwork_id=id;
                    """)).GetAwaiter().GetResult();
            }, cover: hash =>
            {
                requested.Add(hash);
                if (palette == "none") return null;
                var second = hash == "cover-2";
                var bitmap = new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                using var buffer = bitmap.Lock();
                for (var y = 0; y < 8; y++)
                {
                    for (var x = 0; x < 8; x++)
                    {
                        var color = palette switch
                        {
                            "dark" => second ? 0xff241834 : 0xff172d2c,
                            "light" => second ? 0xffffeedd : 0xffffffff,
                            _ when x < 4 => second ? 0xff00ff00 : 0xffff0000,
                            _ => second ? 0xff0080ff : 0xffffff00,
                        };
                        System.Runtime.InteropServices.Marshal.WriteInt32(buffer.Address, y * buffer.RowBytes + x * 4, unchecked((int)color));
                    }
                }
                return bitmap;
            }));
        var rig = test.Rig;
        Await(rig, () => Find<MediaCard>(rig, tile => tile.Name == "GenreРок") is not null);
        var tile = Find<MediaCard>(rig, card => card.Name == "GenreРок")!;
        var face = (Grid)tile.Content!;
        var background = ((Border)face.Children[0]).Background;
        var labels = ((StackPanel)face.Children[1]).Children.Cast<TextBlock>().ToArray();
        Assert.That(requested, Is.SupersetOf(new[] { "cover-1", "cover-2" }));
        Assert.That(labels.Select(label => label.Text), Is.EqualTo(new[] { "Рок", "8 треков" }));
        static Rgb RgbOf(Color color) => Rgb.FromBytes(color.R, color.G, color.B);
        foreach (var label in labels)
        {
            var text = RgbOf(((ISolidColorBrush)label.Foreground!).Color);
            Assert.That(text.Luminance, Is.GreaterThan(0.8));
            var stops = ((LinearGradientBrush)background!).GradientStops;
            var first = RgbOf(stops[0].Color);
            var last = RgbOf(stops[1].Color);
            foreach (var step in Enumerable.Range(0, 101))
                Assert.That(text.Contrast(first.Mix(last, step / 100d)), Is.GreaterThanOrEqualTo(4.5));
        }
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void NetworkTrackRowOpensFromEveryCorner(int corner)
    {
        var copy = ResultNormalizer.Normalize(new RawResult(RawKind.Track, InnerTubeSearchParser.SourceName, "track",
            "Трек", ["Исполнитель"], null, 180000, 1));
        var card = new TrackCard("track", copy, [], false, new(OwnedState.No));
        TrackCard? opened = null;
        var row = new NetworkTrackRow(card, null, item => opened = item,
            (_, _) => Assert.Fail("Row tap started the separate download action"));
        var window = DesignTestApp.Show(new StackPanel { Children = { row } });
        try
        {
            DesignControlTests.TapRowCorner(window, row, corner, rightInset: row.Button.Bounds.Width + row.Button.Margin.Right);
            Assert.That(opened, Is.SameAs(card));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task GenreTile_OpensTheGenrePageInTheSearchStack(int corner)
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Await(rig, () => Find<Button>(rig, b => b.Name == "GenreRock") != null);
        DesignControlTests.TapRowCorner(rig.Harness.Window, Find<Button>(rig, b => b.Name == "GenreRock")!, corner);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Harness.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
            Assert.That(rig.Harness.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new PocketMusic.Library.GenreRef("Rock")));
        });
    }

    [AvaloniaTest]
    [TestCase(1.0, 2)]
    [TestCase(1.5, 1)]
    [TestCase(2.0, 1)]
    public async Task GenreTiles_GoToOneColumnFromFontScaleOnePointFive(double scale, int columns)
    {
        await using var h = new Disposer(SearchRig.Start(scale: scale));
        var rig = h.Rig;
        Await(rig, () => Find<UniformGrid>(rig, g => g.Name == "GenreTiles") != null);
        Assert.That(Find<UniformGrid>(rig, g => g.Name == "GenreTiles")!.Columns, Is.EqualTo(columns));
    }

    [AvaloniaTest]
    public async Task RecentQuery_TouchPutsItIntoTheFieldAndShowsResults_AndCrossRemovesIt()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        await rig.History.RecordQueryAsync("земфира");
        await rig.History.RecordQueryAsync("muse");
        await rig.Model.RefreshAsync();
        Await(rig, () => HasText(rig, "земфира") && HasText(rig, "muse"));

        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnHistoryChanged() => saved.TrySetResult();
        rig.History.Changed += OnHistoryChanged;
        try
        {
            rig.Harness.Click(ButtonNamed(rig, SearchTexts.RemoveQuery("muse")));
            await saved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            rig.History.Changed -= OnHistoryChanged;
        }
        Await(rig, () => !HasText(rig, "muse"));
        Assert.That((await rig.History.QueriesAsync()).Select(q => q.Query), Is.EqualTo(new[] { "земфира" }));

        rig.Harness.Click(ButtonNamed(rig, "земфира"));
        Await(rig, () => rig.Model.State == SearchScreenState.Results);
        Assert.That(rig.View.Field.Box.Text, Is.EqualTo("земфира"));
    }

    [AvaloniaTest]
    public async Task ClearHistory_AsksFirst_CancelChangesNothing_ConfirmEmptiesBothLists()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        var album = (await rig.Search.QueryAsync("OK Computer", SearchChip.Albums)).Albums[0];
        await rig.History.RecordQueryAsync("radiohead");
        await rig.History.RecordObjectAsync(SearchKind.Album, album.Id);
        await rig.Model.RefreshAsync();
        rig.Harness.Pump();

        rig.Host.Confirm = false;
        rig.Harness.Click(ButtonNamed(rig, SearchTexts.ClearHistory));
        rig.Harness.Pump();
        Assert.That(await rig.History.QueriesAsync(), Has.Count.EqualTo(1));
        Assert.That(await rig.History.ObjectsAsync(), Has.Count.EqualTo(1));

        rig.Host.Confirm = true;
        rig.Harness.Click(ButtonNamed(rig, SearchTexts.ClearHistory));
        Await(rig, () => !HasText(rig, SearchTexts.RecentQueries));
        Assert.That(await rig.History.QueriesAsync(), Is.Empty);
        Assert.That(await rig.History.ObjectsAsync(), Is.Empty);
        Assert.That(HasText(rig, SearchTexts.RecentObjects), Is.False);
    }

    // Выдача

    [AvaloniaTest]
    public async Task ArtistQuery_ShowsBestResultAndSectionsWithShowAllOnTracks()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");

        Assert.Multiple(() =>
        {
            Assert.That(Find<Button>(rig, b => b.Name == "BestResult"), Is.Not.Null);
            Assert.That(Find<Button>(rig, b => b.Name == "BestPlay"), Is.Not.Null);
            Assert.That(HasHeading(rig, SearchTexts.ChipArtists), Is.True);
            Assert.That(HasHeading(rig, SearchTexts.ChipAlbums), Is.True);
            Assert.That(HasHeading(rig, SearchTexts.ChipTracks), Is.True);
            Assert.That(HasHeading(rig, SearchTexts.ChipPlaylists), Is.False, "a section without results is not shown");
            Assert.That(All<TrackRow>(rig).ToList(), Has.Count.EqualTo(5));
            Assert.That(Find<ScrollViewer>(rig, s => s.Name == "AlbumShelf"), Is.Not.Null);
            Assert.That(ButtonNamed(rig, SearchTexts.ShowAllName(SearchTexts.ChipTracks)), Is.Not.Null);
            Assert.That(Find<Button>(rig, b => AutomationProperties.GetName(b) == SearchTexts.ShowAllName(SearchTexts.ChipArtists)), Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task ShowAll_SelectsTheTypeChip_AndTheListHoldsEveryFoundTrack()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        rig.Harness.Click(ButtonNamed(rig, SearchTexts.ShowAllName(SearchTexts.ChipTracks)));
        Await(rig, () => rig.Model.Results?.Chip == SearchChip.Tracks);

        Assert.Multiple(() =>
        {
            Assert.That(rig.Model.Chip, Is.EqualTo(SearchChip.Tracks));
            Assert.That(rig.Model.Results!.Tracks, Has.Count.EqualTo(50));
            Assert.That(Find<Chip>(rig, c => c.Name == "ChipTracks")!.Selected, Is.True);
            Assert.That(Find<Chip>(rig, c => c.Name == "ChipAll")!.Selected, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task ChipTouch_ShowsTheListOfThatTypeOnly()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        rig.Harness.Click(Find<Chip>(rig, c => c.Name == "ChipAlbums")!);
        Await(rig, () => rig.Model.Results?.Chip == SearchChip.Albums);
        Assert.Multiple(() =>
        {
            Assert.That(All<TrackRow>(rig), Is.Empty);
            Assert.That(HasText(rig, "Прости меня моя любовь"), Is.True);
            Assert.That(Find<Chip>(rig, c => c.Name == "ChipAlbums")!.Selected, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task NothingFound_ShowsTheQueryAndClearReturnsToTheRecentLists()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "qwzx");
        Assert.That(rig.Model.State, Is.EqualTo(SearchScreenState.NothingFound));
        Assert.That(HasText(rig, "Ничего не найдено по „qwzx“"), Is.True);
        Assert.That(HasText(rig, SearchTexts.NothingFoundHint), Is.True);

        Press(rig, ButtonNamed(rig, SearchTexts.ClearQuery));
        Await(rig, () => rig.Model.State == SearchScreenState.Recent);
        Assert.That(rig.View.Field.Box.Text ?? "", Is.Empty);
        Await(rig, () => HasText(rig, SearchTexts.Genres));
    }

    [AvaloniaTest]
    public async Task EmptyCollection_ShowsTheStateWithAddFiles()
    {
        await using var h = new Disposer(SearchRig.Start(golden: false));
        var rig = h.Rig;
        Show(rig, "земфира");
        Assert.That(rig.Model.State, Is.EqualTo(SearchScreenState.CollectionEmpty));
        Assert.That(HasText(rig, SearchTexts.CollectionEmptyTitle), Is.True);
        Press(rig, ButtonNamed(rig, SearchTexts.AddFiles));
        Assert.That(rig.Host.FilesAdded, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task IndexBuilding_NothingFoundReadsAsIndexing_PartialResultsHaveANoticeThatGoesWhenTheIndexIsReady()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        rig.Index.Current = new SearchIndexState(true, 0.4);
        Show(rig, "qwzx");
        Assert.That(rig.Model.State, Is.EqualTo(SearchScreenState.IndexingEmpty));
        Assert.That(HasText(rig, SearchTexts.IndexingTitle), Is.True);
        Assert.That(Find<ProgressBar>(rig, _ => true), Is.Not.Null);

        Type(rig, "земфира");
        Await(rig, () => rig.Model.Results?.Query == "земфира" && rig.Model.State == SearchScreenState.Results);
        Await(rig, () => HasText(rig, SearchTexts.IndexingPartial));

        rig.Index.Current = SearchIndexState.Ready;
        rig.Index.Raise();
        Await(rig, () => !rig.Model.IsPartial);
        Await(rig, () => !HasText(rig, SearchTexts.IndexingPartial));
        Assert.That(rig.Model.State, Is.EqualTo(SearchScreenState.Results));
    }

    [AvaloniaTest]
    public async Task Failure_ShowsTheErrorAndRetryRecovers()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        rig.Search.Fail = true;
        Type(rig, "земфира");
        Await(rig, () => rig.Model.State == SearchScreenState.Error);
        Assert.That(HasText(rig, SearchTexts.ErrorTitle), Is.True);

        rig.Search.Fail = false;
        Press(rig, ButtonNamed(rig, SearchTexts.Retry));
        Await(rig, () => rig.Model.State == SearchScreenState.Results);
    }

    [AvaloniaTest]
    public async Task SlowSearch_KeepsThePreviousResultsThenShowsSkeletonsAfter150Ms()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        var rows = All<TrackRow>(rig).Count();
        rig.Search.Gate = new TaskCompletionSource<bool>();

        Type(rig, "radiohead");
        rig.Harness.Pump();
        Assert.That(rig.Model.ShowSkeleton, Is.False, "the previous results stay for the first 150 ms");
        Assert.That(All<TrackRow>(rig).Count(), Is.EqualTo(rows));

        rig.Harness.Playback.Clock.Advance(TimeSpan.FromMilliseconds(200));
        Await(rig, () => rig.Model.ShowSkeleton);
        Assert.That(All<Skeleton>(rig), Is.Not.Empty);

        rig.Search.Gate.SetResult(true);
        Await(rig, () => !rig.Model.ShowSkeleton && rig.Model.Results?.Query == "radiohead");
        Assert.That(All<Skeleton>(rig), Is.Empty);
    }

    [AvaloniaTest]
    public async Task QuickTyping_ShowsTheResultsOfTheFinalQuery()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        foreach (var length in Enumerable.Range(1, 9))
        {
            rig.View.Field.Box.Text = "radiohead"[..length];
        }

        Await(rig, () => rig.Model.Results?.Query == "radiohead");
        rig.Harness.Pump();
        Assert.That(rig.Model.Results!.Artists.Select(a => a.Name), Does.Contain("Radiohead"));
    }

    // Действия

    [AvaloniaTest]
    public async Task AppendingACollectionPageKeepsFocusAndPlaysTheExtendedQueue()
    {
        var rig = SearchRig.Start(golden: false, arrange: library => LibraryUi.UiCollection.Seed(library, 130).GetAwaiter().GetResult());
        await using var shell = rig.Harness;
        Show(rig, "song", SearchChip.Tracks);
        var row = All<TrackRow>(rig).First();
        var button = Find<Button>(rig, b => AutomationProperties.GetName(b) == row.Model.Speech)!;
        Assert.That(button.Focus(), Is.True);
        Assert.That(rig.Model.Results!.MoreTracks, Is.True);

        rig.View.Scroller.Offset = new Vector(0, rig.View.Scroller.Extent.Height);
        Await(rig, () => rig.Model.Results!.Tracks.Count == 130);
        shell.Pump();
        Assert.That(row.IsKeyboardFocusWithin, Is.True);
        Assert.That(All<TrackRow>(rig), Does.Contain(row));
        Assert.That(All<TrackRow>(rig).Count(shown => shown.IsEffectivelyVisible), Is.LessThan(40));

        rig.View.Scroller.Offset = default;
        shell.Pump();
        shell.Click(button);
        ShellHarness.PumpUntil(() => shell.Playback.Calls.Contains("PlayContext(search)"));
        Assert.That(shell.Playback.Engine.State.Queue.Entries.Select(e => e.TrackId),
            Is.EqualTo(rig.Model.Results!.Tracks.Select(track => track.Id)));
    }

    [AvaloniaTest]
    public async Task TrackTouch_StartsTheFoundTracksFromTheTouchedOne()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        var rows = All<TrackRow>(rig).ToList();
        var shown = rig.Model.Results!.Tracks.Select(t => t.Id).ToList();
        Assert.That(rows, Has.Count.EqualTo(5));

        rig.Harness.Click(Find<Button>(rig, b => AutomationProperties.GetName(b) == rows[1].Model.Speech)!);
        ShellHarness.PumpUntil(() => rig.Harness.Playback.Calls.Contains("PlayContext(search)") && rig.Harness.Session.Current?.TrackId == shown[1]);

        var queue = rig.Harness.Playback.Engine.State.Queue.Entries.Select(e => e.TrackId).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Harness.Playback.Calls, Does.Contain("PlayContext(search)"));
            Assert.That(rig.Harness.Session.Current?.TrackId, Is.EqualTo(shown[1]));
            Assert.That(queue, Is.EqualTo(shown), "the found tracks in the order of the results");
        });
    }

    [AvaloniaTest]
    public async Task ArtistTouch_OpensThePageInTheSearchStackAndBackReturnsToTheSameScroll()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира", SearchChip.Tracks);
        rig.View.Scroller.Offset = new Vector(0, 300);
        rig.Harness.Pump();
        var offset = rig.View.Scroller.Offset.Y;
        Assert.That(offset, Is.GreaterThan(100));

        rig.Model.Host.Open(new ArtistRef(1));
        rig.Harness.Pump();
        Assert.That(rig.Harness.Shell.SelectedTab.Stack.Top.Target, Is.TypeOf<ArtistRef>());
        Assert.That(rig.Harness.Shell.HandleBack(), Is.True);
        rig.Harness.View.FinishTransitions();
        rig.Harness.Pump();
        Await(rig, () => Math.Abs(rig.View.Scroller.Offset.Y - offset) < 2);
        Assert.That(rig.Model.Chip, Is.EqualTo(SearchChip.Tracks));
    }

    [AvaloniaTest]
    public async Task OpeningAnObject_RemembersTheQueryAndTheObject()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        var artist = Find<Button>(rig, b => AutomationProperties.GetName(b) == SearchTexts.SpeakArtist("Земфира"))!;
        var bounds = rig.Harness.BoundsInWindow(artist);
        Assert.That(bounds.Right, Is.EqualTo(rig.Harness.BoundsInWindow(rig.View.Scroller).Right).Within(1));
        DesignControlTests.Tap(rig.Harness.Window, new Point(bounds.Right - 2, bounds.Bottom - 2));
        ShellHarness.PumpUntil(() => rig.Host.Opened.Count > 0);
        await Task.Delay(100);
        // The query and the object are written one after the other: wait for both, not just the first.
        ShellHarness.PumpUntil(() => rig.History.QueriesAsync().GetAwaiter().GetResult().Count > 0 &&
            rig.History.ObjectsAsync().GetAwaiter().GetResult().Count > 0);

        Assert.That((await rig.History.QueriesAsync()).Select(q => q.Query), Is.EqualTo(new[] { "земфира" }));
        Assert.That((await rig.History.ObjectsAsync()).Select(o => (o.Kind, o.Title)), Is.EqualTo(new[] { (SearchKind.Artist, "Земфира") }));
    }

    [AvaloniaTest]
    public async Task HoldingAnAlbumOnTheSearchShelfRequestsItsLibraryMenu()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        var shelf = Find<ScrollViewer>(rig, viewer => viewer.Name == "AlbumShelf")!;
        var card = shelf.GetVisualDescendants().OfType<AlbumCard>().First();
        var point = rig.Harness.BoundsInWindow(card).Center;
        rig.Harness.Window.MouseDown(point, MouseButton.Left);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(850));
        rig.Harness.Window.MouseUp(point, MouseButton.Left);
        Assert.That(rig.Host.AlbumMenus, Is.EqualTo(new[] { rig.Model.Results!.Albums[0].Id }));
        Assert.That(rig.Host.Opened, Is.Empty);
    }

    [AvaloniaTest]
    public async Task ByTypingOnly_NothingIsRemembered()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "зем");
        rig.Harness.Click(Find<Button>(rig, b => b.Name == "SearchClear")!);
        Await(rig, () => rig.Model.State == SearchScreenState.Recent);
        Assert.That(await rig.History.QueriesAsync(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task BestPlay_PlaysTheObjectLikeItsPage()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        rig.Harness.Click(Find<Button>(rig, b => b.Name == "BestPlay")!);
        ShellHarness.PumpUntil(() => rig.Host.Played.Count > 0);
        Assert.That(rig.Host.Played.Single(), Is.EqualTo((new ArtistRef(rig.Model.Results!.Artists[0].Id), "Земфира")));
    }

    [AvaloniaTest]
    public async Task TrackMenu_AndSwipeToTheEndOfTheQueue_GoThroughTheLibraryContracts()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        var row = All<TrackRow>(rig).First();
        var id = rig.Model.Results!.Tracks[0].Id;

        rig.Harness.Click(Find<Button>(rig, b => AutomationProperties.GetName(b) == string.Format(PocketMusic.Resources.Strings.More, row.Model.Title))!);
        Assert.That(rig.Harness.Menu.Shown.Last(), Is.EqualTo((id, PocketMusic.Player.TrackMenuContext.Search)));

        await rig.Model.AddToEndAsync(rig.Model.Results.Tracks[0]);
        Assert.That(rig.Harness.Playback.Calls, Does.Contain($"AddToEnd({id})"));
    }

    [AvaloniaTest]
    public async Task TrackWithoutFile_ShowsTheReason()
    {
        await using var h = new Disposer(SearchRig.Start(arrange: lib => Task.Run(() => lib.Writer.ExecuteAsync(c => PocketMusic.Core.Library.Data.Sql.Execute(c,
            "UPDATE file SET publish_state = 'missing' WHERE id IN (SELECT file_id FROM track_file WHERE track_id = (SELECT t.id FROM track t JOIN recording r ON r.id = t.recording_id WHERE r.title = 'Lacrimosa'))"))).GetAwaiter().GetResult()));
        var rig = h.Rig;
        Show(rig, "Lacrimosa");
        var row = All<TrackRow>(rig).Single();
        Assert.That(row.Model.UnavailableReason, Is.EqualTo(PocketMusic.Resources.Strings.FileMissing));
    }

    // Клавиатура и сохранение экрана

    [AvaloniaTest]
    public async Task OpeningAnEmptySearchFromTheTabFocusesItButReturningToResultsKeepsTheKeyboardAway()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        void Open()
        {
            rig.Harness.Click("TabButton.Home");
            rig.Harness.Click("TabButton.Search");
            rig.Harness.View.FinishTransitions();
            rig.Harness.Pump();
        }
        Open();
        Assert.That(rig.View.Field.Box.IsFocused, Is.True);
        Show(rig, "земфира");
        Open();
        Assert.That(rig.View.Field.Box.IsFocused, Is.False);
    }

    [AvaloniaTest]
    public async Task RepeatedTouchOfTheTab_FocusesTheFieldAndSelectsTheQuery()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        Assert.That(rig.View.Field.Box.IsFocused, Is.False);

        rig.Harness.Shell.SelectTab(TabId.Search);
        rig.Harness.Pump();

        var box = rig.View.Field.Box;
        Assert.Multiple(() =>
        {
            Assert.That(box.IsFocused, Is.True);
            Assert.That(Math.Abs(box.SelectionEnd - box.SelectionStart), Is.EqualTo("земфира".Length));
        });
    }

    [AvaloniaTest]
    public async Task Back_WithTheKeyboardOpen_ClosesOnlyTheKeyboard()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        rig.View.Field.Box.Focus();
        rig.Harness.View.Insets.Override(default, keyboard: 300);
        rig.Harness.Pump();

        Assert.That(rig.Harness.Shell.HandleBack(), Is.True);
        rig.Harness.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Model.State, Is.EqualTo(SearchScreenState.Results));
            Assert.That(rig.Model.Query, Is.EqualTo("земфира"));
            Assert.That(rig.Harness.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
        });
    }

    [AvaloniaTest]
    public async Task ScrollingTheResults_HidesTheKeyboard()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира", SearchChip.Tracks);
        rig.View.Field.Box.Focus();
        rig.Harness.Pump();
        var before = rig.Host.KeyboardHidden;

        rig.View.Scroller.Offset = new Vector(0, 240);
        rig.Harness.Pump();

        Assert.That(rig.Host.KeyboardHidden, Is.GreaterThan(before));
    }

    [AvaloniaTest]
    public async Task QueryChipResultsAndScroll_SurviveASwitchToAnotherTab()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира", SearchChip.Tracks);
        rig.View.Scroller.Offset = new Vector(0, 260);
        rig.Harness.Pump();
        var offset = rig.View.Scroller.Offset.Y;

        rig.Harness.Shell.SelectTab(TabId.Home);
        rig.Harness.View.FinishTransitions();
        rig.Harness.Pump();
        rig.Harness.Shell.SelectTab(TabId.Search);
        rig.Harness.View.FinishTransitions();
        rig.Harness.Pump();

        Await(rig, () => Math.Abs(rig.View.Scroller.Offset.Y - offset) < 2);
        Assert.Multiple(() =>
        {
            Assert.That(rig.View.Field.Box.Text, Is.EqualTo("земфира"));
            Assert.That(rig.Model.Chip, Is.EqualTo(SearchChip.Tracks));
            Assert.That(rig.Model.Results!.Tracks, Has.Count.EqualTo(50));
            Assert.That(rig.View.Field.Box.IsFocused, Is.False, "no keyboard on entering the tab");
        });
    }

    // Голос

    [AvaloniaTest]
    public async Task Voice_Recognised_FillsTheFieldAndShowsResults_WhileListeningTheFieldReadsListening()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        rig.Speech.Outcome = new SpeechOutcome(SpeechResult.Recognized, "Земфира");
        rig.Speech.Hold = new TaskCompletionSource<bool>();
        rig.Harness.Click(Find<Button>(rig, b => b.Name == "SearchVoice")!);
        Await(rig, () => rig.Model.IsListening);
        Assert.That(rig.View.Field.Box.PlaceholderText, Is.EqualTo(SearchTexts.Listening));

        rig.Speech.Hold.SetResult(true);
        Await(rig, () => rig.Model.Results?.Query == "Земфира");
        Assert.Multiple(() =>
        {
            Assert.That(rig.View.Field.Box.Text, Is.EqualTo("Земфира"));
            Assert.That(rig.Model.IsListening, Is.False);
            Assert.That(rig.Model.State, Is.EqualTo(SearchScreenState.Results));
        });
    }

    [AvaloniaTest]
    [TestCase(SpeechResult.NoPermission, "Нет доступа к микрофону", true)]
    [TestCase(SpeechResult.Unavailable, "Голосовой ввод недоступен без офлайн-распознавания", true)]
    [TestCase(SpeechResult.NothingHeard, "Не удалось распознать речь", false)]
    public async Task Voice_Failure_ShowsTheMessage_AndOpensTheKeyboardExceptWhenNothingWasHeard(SpeechResult result, string message, bool keyboard)
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        var focus = 0;
        rig.Model.FocusRequested += _ => focus++;
        rig.Speech.Outcome = new SpeechOutcome(result);

        await rig.Model.ListenAsync();

        Assert.Multiple(() =>
        {
            Assert.That(rig.Host.Messages, Is.EqualTo(new[] { message }));
            Assert.That(focus, Is.EqualTo(keyboard ? 1 : 0));
            Assert.That(rig.Model.Query, Is.Empty);
            Assert.That(rig.Model.IsListening, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Voice_ARecogniserReadyAfterTheAttemptEnded_DoesNotLeaveTheFieldListening()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        rig.Speech.Listening = false;
        await rig.Model.ListenAsync();

        rig.Speech.Ready!();

        Assert.That(rig.Model.IsListening, Is.False);
    }

    [AvaloniaTest]
    public async Task Voice_StoppedByWhoeverHearsThatTheAttemptIsOver_DropsWhatWasSaid()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        rig.Speech.Outcome = new SpeechOutcome(SpeechResult.Recognized, "Земфира");
        rig.Model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SearchViewModel.IsListening) && !rig.Model.IsListening) rig.Model.CancelVoice();
        };

        await rig.Model.ListenAsync();

        Assert.That(rig.Model.Query, Is.Empty);
    }

    [AvaloniaTest]
    public async Task TheRecentListsThatWereReadAtTheEnd_ChangeNothingAfterIt()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        await rig.Model.RefreshAsync();
        rig.Harness.Pump();
        var changes = new List<string?>();
        rig.Model.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        await rig.History.RecordQueryAsync("Земфира");

        var reading = rig.Model.RefreshAsync();
        rig.Model.Dispose();
        await reading;

        Assert.That(changes, Is.Empty);
    }

    [AvaloniaTest]
    public async Task AChangeOfTheLibraryJustBeforeTheEnd_ReadsNothingAfterIt()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        await rig.Model.SetQueryAsync("Земфира");
        var read = rig.Search.Calls.Count;
        rig.Host.RaiseLibraryChanged();

        rig.Model.Dispose();
        rig.Harness.Playback.Clock.Advance(TimeSpan.FromSeconds(1));
        ShellHarness.Wait(TimeSpan.FromMilliseconds(100));

        Assert.That(rig.Search.Calls, Has.Count.EqualTo(read));
    }

    [AvaloniaTest]
    public async Task NoMicrophoneButton_WithoutASpeechPort()
    {
        await using var h = new Disposer(SearchRig.Start(speech: false));
        var rig = h.Rig;
        Assert.That(Find<Button>(rig, b => b.Name == "SearchVoice"), Is.Null);
    }

    // Доступность

    [AvaloniaTest]
    public async Task Accessibility_RowsAreOnePhraseWithTheType_SectionsAreHeadings_ControlsHaveNames()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        await rig.History.RecordQueryAsync("radiohead");
        Show(rig, "radiohead");
        var names = All<Button>(rig).Select(AutomationProperties.GetName).Where(n => n != null).ToList();
        var track = rig.Model.Results!.Tracks[0];
        var album = rig.Model.Results.Albums[0];

        Assert.Multiple(() =>
        {
            Assert.That(names, Does.Contain(SearchTexts.SpeakArtist("Radiohead")));
            Assert.That(names, Does.Contain(SearchTexts.SpeakAlbum(album.Title, album.Artist)));
            Assert.That(names.Any(n => n!.StartsWith("Трек", StringComparison.Ordinal) && n.Contains("исполнитель Radiohead", StringComparison.Ordinal)), Is.True);
            Assert.That(names, Does.Contain(string.Format(PocketMusic.Resources.Strings.More, track.Title)), "the ⋮ button has its own name");
            Assert.That(names, Does.Contain(SearchTexts.Clear));
            Assert.That(names, Does.Contain(SearchTexts.Play + ": Radiohead"));
            Assert.That(AutomationProperties.GetHeadingLevel(Find<TextBlock>(rig, t => t.Text == SearchTexts.ChipTracks && AutomationProperties.GetHeadingLevel(t) == 2)!), Is.EqualTo(2));
            Assert.That(AutomationProperties.GetHeadingLevel(Find<TextBlock>(rig, t => t.Name == "RootHeader")!), Is.EqualTo(1));
        });

        Type(rig, "");
        Await(rig, () => rig.Model.State == SearchScreenState.Recent && HasText(rig, "radiohead"));
        var recent = All<Button>(rig).Select(AutomationProperties.GetName).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(recent, Does.Contain(SearchTexts.RemoveQuery("radiohead")), "the cross has a name");
            Assert.That(recent, Does.Contain(SearchTexts.Voice));
        });
    }

    [AvaloniaTest]
    public async Task LargeFont_RowsStayWithoutClippedActions()
    {
        await using var h = new Disposer(SearchRig.Start(scale: 2.0));
        var rig = h.Rig;
        await rig.History.RecordQueryAsync("земфира");
        await rig.Model.RefreshAsync();
        Await(rig, () => HasText(rig, "земфира"));
        var cross = ButtonNamed(rig, SearchTexts.RemoveQuery("земфира"));
        rig.Harness.Pump();
        var bounds = rig.Harness.BoundsInWindow(cross);
        Assert.Multiple(() =>
        {
            Assert.That(bounds.Right, Is.LessThanOrEqualTo(rig.Harness.Window.Bounds.Width + 0.5), "the cross is inside the window");
            Assert.That(bounds.Width, Is.GreaterThan(0));
        });
    }

    private sealed class Disposer(SearchRig rig) : IAsyncDisposable
    {
        public SearchRig Rig { get; } = rig;

        public async ValueTask DisposeAsync()
        {
            Rig.Model.Dispose();
            await Rig.Harness.DisposeAsync();
        }
    }
}
