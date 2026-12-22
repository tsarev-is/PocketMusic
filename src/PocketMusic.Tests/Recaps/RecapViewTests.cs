using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Home;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Stats;
using PocketMusic.Tests.LibraryUi;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Recaps;

/// <summary>
/// «Итоги» on the screen: the cards, the shelf of «Главная», the archive in «Статистика» and the picture.
/// </summary>
public sealed class RecapViewTests
{
    private sealed class Share : IShareImage
    {
        public List<string> Paths { get; } = [];

        public bool Opens { get; set; } = true;

        bool IShareImage.Share(string path)
        {
            Paths.Add(path);
            return Opens;
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        internal required ShellHarness Shell { get; init; }

        internal required RecapStore Store { get; init; }

        internal required RecapService Service { get; init; }

        internal Share Share { get; } = new();

        internal string Folder => Path.Combine(Shell.Library.Root, "cache", "share");

        internal RecapView View => (RecapView)Shell.Shell.SelectedTab.Stack.Top.View!;

        internal RecapViewModel Model => (RecapViewModel)Shell.Shell.SelectedTab.Stack.Top.ViewModel;

        internal static Rig Create(double width = 360, double height = 800, double fontScale = 1, ThemeVariant? theme = null)
        {
            var shell = ShellHarness.Create(width: width, height: height, fontScale: fontScale, theme: theme);
            Task.Run(() => UiCollection.Seed(shell.Library, 40, 40)).GetAwaiter().GetResult();
            var store = new RecapStore(shell.Library.Writer, shell.Library.Time);
            var rig = new Rig { Shell = shell, Store = store, Service = new(shell.Library.Writer, store, shell.Library.Time, NullLogger<RecapService>.Instance) };
            shell.Navigator.Pages.Register<RecapRef>(
                target => new RecapViewModel(target, store, shell.Navigator, shell.Playback, new SharedImageFiles(rig.Folder, shell.Library.Time), rig.Share, shell.Snackbars, shell.Library.Time,
                    NullLogger<RecapViewModel>.Instance, shell.Announcer),
                model => new RecapView((RecapViewModel)model));
            shell.Navigator.Pages.Register<RecapsRef>(target => target, _ => new RecapsView(store, shell.Navigator, shell.Library.Time, NullLogger<RecapsView>.Instance));
            return rig;
        }

        internal void Play(int track, string local, int times) => Task.Run(() => Shell.Library.Writer.ExecuteAsync(c =>
        {
            for (var i = 0; i < times; i++)
            {
                RecapRig.Play(c, track, DateTime.Parse(local).AddMinutes(5 * i));
            }
        })).GetAwaiter().GetResult();

        internal void At(string local)
        {
            var now = Shell.Library.Time.GetLocalNow();
            Shell.Library.Time.Advance(new DateTimeOffset(DateTime.Parse(local), now.Offset) - now);
        }

        internal RecapSummary Make(RecapKind kind)
        {
            Task.Run(() => Service.RunDueAsync()).GetAwaiter().GetResult();
            return Task.Run(() => Store.ArchiveAsync()).GetAwaiter().GetResult().First(r => r.Period.Kind == kind);
        }

        internal void February()
        {
            for (var i = 1; i <= 30; i++)
            {
                Play(i, "2026-02-10T10:00", i == 1 ? 18 : i == 2 ? 9 : 1);
            }

            Open(Make(RecapKind.Month));
        }

        internal void Year()
        {
            for (var i = 1; i <= 30; i++)
            {
                Play(i, $"2026-{1 + i % 11:00}-10T10:00", i == 1 ? 40 : 3);
            }

            Task.Run(() => Shell.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO track_genre VALUES (1, 'Рок'), (2, 'Инди'), (3, 'Джаз'), (4, 'Фолк'), (5, 'Рок')"))).GetAwaiter().GetResult();
            At("2026-12-01T06:00");
            Open(Make(RecapKind.Year));
        }

        internal void Open(RecapSummary recap)
        {
            Assert.That(Shell.Navigator.Open(new RecapRef(recap.Id, recap.Period)), Is.True);
            Shell.View.FinishTransitions();
            ShellHarness.RunUntil(() => Model.Cards.Count > 0);
            Shell.Pump();
        }

        internal string[] Texts() => View.Pager.Current!.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text!).ToArray();

        internal void Settle()
        {
            ShellHarness.RunUntil(() => !View.Pager.IsMoving);
            Shell.Pump();
        }

        public ValueTask DisposeAsync() => Shell.DisposeAsync();
    }

    private static App App => (App)Application.Current!;

    [AvaloniaTest]
    public async Task TheButtonsLeafThroughTheCardsAndTalkBackHearsNumberAndCaption()
    {
        await using var rig = Rig.Create();
        rig.February();
        var shell = rig.Shell;
        var (back, next) = (shell.Get<Button>("RecapBack"), shell.Get<Button>("RecapNext"));
        Assert.That((back.Content, next.Content), Is.EqualTo(((object)"Назад", (object)"Далее")));
        Assert.That((back.IsEnabled, next.IsEnabled), Is.EqualTo((false, true)));
        Assert.That(rig.Texts(), Is.SupersetOf(new[] { "Время с музыкой", "165", "минут", "55 прослушиваний, 1 день с музыкой" }));
        Assert.That(AutomationProperties.GetName(shell.Get<Control>("RecapDots")), Is.EqualTo("Карточка 1 из 5"));

        var titles = new List<string>();
        for (var i = 1; i < 5; i++)
        {
            shell.Tap(next);
            rig.Settle();
            titles.Add(rig.Texts()[0]);
        }

        Assert.That(titles, Is.EqualTo(new[] { "Исполнители", "Альбомы", "Треки", "Впервые услышал" }));
        Assert.That(next.IsEnabled, Is.False);
        Assert.That(shell.Announcer.Messages, Is.EqualTo(new[]
        {
            "Исполнители. 1. Pearl Jam, 32 прослушивания", "Альбомы. 1. Album 1, Pearl Jam · 18 прослушиваний", "Треки. 1. Song 000001, Pearl Jam · 18 прослушиваний",
            "Впервые услышал. 2 исполнителя",
        }));
        shell.Tap(back);
        rig.Settle();
        Assert.That(rig.Texts()[0], Is.EqualTo("Треки"));
        Assert.That(AutomationProperties.GetName(shell.Get<Control>("RecapDots")), Is.EqualTo("Карточка 4 из 5"));
        Assert.That(rig.View.Pager.Children, Has.Count.EqualTo(1), "the cards that left are gone");
    }

    [AvaloniaTest]
    [TestCase(-.6, 300, 1)]
    [TestCase(-.15, 15, 1)]
    [TestCase(-.15, 400, 0)]
    [TestCase(.6, 300, 0)]
    public async Task ASwipeBringsTheNextCardUnderTheFinger(double share, int milliseconds, int expected)
    {
        await using var rig = Rig.Create();
        rig.February();
        var pager = rig.View.Pager;
        ulong time = 0;
        pager.Timestamp = _ => time;
        var start = rig.Shell.BoundsInWindow(pager).Center;
        var end = start + new Vector(pager.Bounds.Width * share, 0);
        using (var finger = rig.Shell.Window.TouchBegin(start))
        {
            time += (ulong)milliseconds;
            rig.Shell.Window.TouchMove(finger, start + (end - start) / 2);
            time += (ulong)milliseconds;
            rig.Shell.Window.TouchMove(finger, end);
            Assert.That(pager.IsMoving, Is.True);
            Assert.That(pager.Index, Is.Zero, "nothing is decided until the finger goes");
            var shift = ((TranslateTransform)pager.Current!.RenderTransform!).X;
            Assert.That(shift, Is.EqualTo(share < 0 ? end.X - start.X : (end.X - start.X) * .2).Within(1), "there is no card before the first one");
            time += (ulong)milliseconds;
            rig.Shell.Window.TouchEnd(finger, end);
        }

        rig.Settle();
        Assert.That(pager.Index, Is.EqualTo(expected));
        Assert.That(((TranslateTransform)pager.Current!.RenderTransform!).X, Is.Zero);
        Assert.That(rig.Shell.Shell.SelectedTab.Stack.Top.Target, Is.TypeOf<RecapRef>(), "a drag over a row opens nothing");
    }

    [AvaloniaTest]
    public async Task WithAnimationsRemovedTheCardsFadeAndDoNotSlide()
    {
        await using var rig = Rig.Create();
        rig.February();
        App.Motion.Reduce(true);
        try
        {
            var pager = rig.View.Pager;
            rig.Shell.Click("RecapNext");
            Assert.That(pager.Index, Is.EqualTo(1));
            Assert.That(pager.Children.Select(c => ((TranslateTransform)c.RenderTransform!).X), Is.All.Zero);
            rig.Settle();
            Assert.That(pager.Children, Has.Count.EqualTo(1));
            Assert.That(pager.Current!.IsVisible, Is.True);

            var start = rig.Shell.BoundsInWindow(pager).Center;
            var end = start - new Vector(pager.Bounds.Width * .6, 0);
            using var finger = rig.Shell.Window.TouchBegin(start);
            rig.Shell.Window.TouchMove(finger, end);
            Assert.That(((TranslateTransform)pager.Current!.RenderTransform!).X, Is.Zero);
            rig.Shell.Window.TouchEnd(finger, end);
            rig.Settle();
            Assert.That(pager.Index, Is.EqualTo(2));
        }
        finally
        {
            App.Motion.Reduce(false);
        }
    }

    [AvaloniaTest]
    public async Task ATouchOpensTheArtistAndTheAlbumAndPlaysThePlaylistFromTheTrack()
    {
        await using var rig = Rig.Create();
        rig.February();
        var shell = rig.Shell;
        foreach (var (index, name, target) in new (int, string, NavRef)[] { (1, "2. Земфира", new ArtistRef(1)), (2, "1. Album 1", new AlbumRef(1)) })
        {
            rig.View.Pager.Show(index);
            rig.Settle();
            var row = rig.View.Pager.Current!.GetVisualDescendants().OfType<ItemRow>().Single(r => AutomationProperties.GetName(r.Surface)!.StartsWith(name, StringComparison.Ordinal));
            Assert.That(row.Surface.Bounds.Width, Is.EqualTo(rig.View.Pager.Bounds.Width).Within(1), "the press fills the whole row of the card");
            shell.Tap(row.Surface);
            Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(target));
            shell.Shell.HandleBack();
            shell.View.FinishTransitions();
            shell.Pump();
            Assert.That(rig.View.Pager.Index, Is.EqualTo(index), "the card stays while a page is open above it");
        }

        rig.View.Pager.Show(3);
        rig.Settle();
        shell.Tap(rig.View.Pager.Current!.GetVisualDescendants().OfType<ItemRow>().ElementAt(1).Surface);
        ShellHarness.RunUntil(() => shell.Playback.LastContext is not null);
        var queue = shell.Playback.LastContext!;
        var playlist = rig.Model.Recap!.PlaylistId!.Value;
        Assert.That((queue.TrackIds.Count, queue.StartIndex, queue.TrackIds[1]), Is.EqualTo((25, 1, 2L)));
        Assert.That(queue.Source, Is.EqualTo(new QueueSource(PlaybackSurfaces.Playlist, playlist.ToString(), "Итоги февраля")));
        shell.Click("RecapPlaylist");
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new PlaylistRef(playlist)));
    }

    [AvaloniaTest]
    public async Task WhatWasHeardOnlyByStreamsIsReadAndNotPressed()
    {
        await using var rig = Rig.Create();
        var network = Task.Run(() => rig.Shell.Library.Writer.ExecuteAsync(c =>
        {
            NetworkTrackTable.Add(c, new PoolTrack(new RawResult(RawKind.Track, "YouTubeMusic", "abc", "Поток", ["Из сети"], null, 240_000, 1), "Поток", "Из сети", "original", []),
                NetworkTrackTable.ArtistNum(c, "Из сети", null), 1);
            return -c.Scalar<long>("SELECT num FROM network_track");
        })).GetAwaiter().GetResult();
        rig.Play((int)network, "2026-02-11T10:00", 40);
        rig.February();
        foreach (var (title, name) in new[] { ("Исполнители", "1. Из сети, 40 прослушиваний"), ("Треки", "1. Поток, Из сети · 40 прослушиваний") })
        {
            var index = rig.Model.Cards.ToList().FindIndex(c => c.Title == title);
            Assert.That(rig.Model.Cards[index].Rows[0].Id, Is.Negative);
            rig.View.Pager.Show(index);
            rig.Settle();
            var card = rig.View.Pager.Current!;

            Assert.That(card.GetVisualDescendants().OfType<TextBlock>().Select(AutomationProperties.GetName), Has.One.EqualTo(name));
            Assert.That(card.GetVisualDescendants().OfType<ItemSurface>().Select(AutomationProperties.GetName), Is.Not.Empty.And.None.Contain(name[3..9]));
        }
    }

    [AvaloniaTest]
    public async Task AMonthWithFewListensIsOneCardWithMinutes()
    {
        await using var rig = Rig.Create();
        rig.Play(1, "2026-02-10T10:00", 4);
        rig.Open(rig.Make(RecapKind.Month));
        Assert.That(rig.Texts(), Is.EqualTo(new[] { "Мало прослушиваний в этом месяце", "12", "минут" }));
        Assert.That(rig.Shell.Get<Control>("RecapNext").IsVisible, Is.False);
        Assert.That(rig.Shell.Get<Control>("RecapPlaylist").IsVisible, Is.False);
        Assert.That(rig.Shell.Get<Control>("RecapShare").IsVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task AYearHasAllItsCards()
    {
        await using var rig = Rig.Create();
        rig.Year();
        var cards = rig.Model.Cards;
        Assert.That(cards.Select(c => c.Title), Is.EqualTo(new[]
        {
            "Время с музыкой", "Дни с музыкой", "Самая длинная серия", "Исполнители", "Альбомы", "Треки", "Новые исполнители года", "Самый музыкальный день", "Главные жанры", "Месяцы",
        }));
        Assert.That(cards[3].Rows[0].Detail, Is.EqualTo("82 прослушивания · 246 минут"));
        Assert.That(cards[5].Rows, Has.Count.EqualTo(5));
        Assert.That((cards[7].Number, cards[7].Note), Is.EqualTo(("10 февраля", "138 минут")));
        Assert.That(cards[8].Rows.Select(r => r.Title), Is.EqualTo(new[] { "Рок", "Инди", "Джаз" }));
        Assert.That(cards[9].Rows, Has.Count.EqualTo(11), "December is not counted on its first day");

        for (var i = 1; i < cards.Count; i++)
        {
            rig.View.Pager.Show(i);
            rig.Settle();
            Assert.That(rig.Texts()[0], Is.EqualTo(cards[i].Title));
        }
    }

    [AvaloniaTest]
    public async Task DecemberYearShowsTheSnapshotDateUnderItsTitle()
    {
        await using var rig = Rig.Create();
        rig.Play(1, "2026-11-10T10:00", 20);
        rig.At("2026-12-12T12:00");
        var recap = rig.Make(RecapKind.Year);
        rig.Open(recap);
        var title = rig.Shell.Get<TextBlock>("SettingsPageTitle");
        var through = rig.Shell.Get<TextBlock>("RecapThrough");
        Assert.That(title.Text, Is.EqualTo("Мой 2026"));
        Assert.That(through.Text, Is.EqualTo("по 11 декабря"));
        Assert.That(rig.Shell.BoundsInWindow(through).Top, Is.GreaterThanOrEqualTo(rig.Shell.BoundsInWindow(title).Bottom));
        var tile = new RecapTile(recap, recap.Title, single: true);
        Assert.That(AutomationProperties.GetName(tile), Does.StartWith("Мой 2026, по 11 декабря, "));

        rig.At("2026-12-13T12:00");
        rig.Make(RecapKind.Year);
        ShellHarness.RunUntil(() => through.Text == "по 12 декабря");

        rig.At("2027-01-01T12:00");
        rig.Make(RecapKind.Year);
        ShellHarness.RunUntil(() => !through.IsVisible);
        Assert.That(rig.Model.Recap!.Period.End, Is.EqualTo(new DateOnly(2026, 12, 31)));
    }

    [AvaloniaTest]
    public async Task PartialYearShowsItsSnapshotDateUntilTheFinalIssue()
    {
        await using var rig = Rig.Create();
        rig.Play(1, "2026-11-10T10:00", 20);
        rig.At("2026-12-31T12:00");
        var recap = rig.Make(RecapKind.Year);

        rig.At("2027-01-01T05:59");
        rig.Open(recap);
        var through = rig.Shell.Get<TextBlock>("RecapThrough");
        Assert.That(through.IsVisible, Is.True);
        Assert.That(through.Text, Is.EqualTo("по 30 декабря"));
        Assert.That(AutomationProperties.GetName(new RecapTile(recap, recap.Title, single: true)),
            Does.StartWith("Мой 2026, по 30 декабря, "));

        rig.At("2027-01-01T06:00");
        rig.Make(RecapKind.Year);
        ShellHarness.RunUntil(() => !through.IsVisible);
    }

    [AvaloniaTest]
    public async Task AYearBelowFiftyListensHasNoTops()
    {
        await using var rig = Rig.Create();
        rig.Play(1, "2026-11-10T10:00", 20);
        rig.At("2026-12-01T06:00");
        rig.Open(rig.Make(RecapKind.Year));
        Assert.That(rig.Model.Cards.Select(c => c.Title), Is.EqualTo(new[] { "Время с музыкой", "Дни с музыкой", "Самая длинная серия", "Самый музыкальный день", "Месяцы" }));
    }

    [AvaloniaTest]
    public async Task NewArtistsOpenPageByPageToTheLastOne()
    {
        await using var rig = Rig.Create();
        await rig.Shell.Library.Writer.ExecuteAsync(c => c.Execute(
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 101) INSERT INTO artist (id, name, name_norm, sort_name) SELECT 10 + i, 'Группа ' || i, 'группа ' || i, 'группа ' || i FROM n;
            DELETE FROM recording_artist WHERE recording_id = 1;
            INSERT INTO recording_artist (recording_id, artist_id, position) SELECT 1, id, id FROM artist WHERE id > 10;
            """));
        rig.Play(1, "2026-02-10T10:00", 12);
        rig.Open(rig.Make(RecapKind.Month));
        rig.View.Pager.Show(4);
        rig.Settle();
        Assert.That(rig.Texts(), Does.Contain("101"));
        ItemRow[] Rows() => rig.View.Pager.Current!.GetVisualDescendants().OfType<ItemRow>().ToArray();
        Assert.That(Rows(), Has.Length.EqualTo(5));
        var more = rig.Shell.Get<Button>("RecapShowMore");
        Assert.That(more.Content, Is.EqualTo("Показать ещё: 96"));
        rig.Shell.Tap(more);
        Assert.That(Rows(), Has.Length.EqualTo(55));
        Assert.That(more.Content, Is.EqualTo("Показать ещё: 46"));
        rig.Shell.Click(more);
        Assert.That(Rows().Select(r => ((RecapRow)r.Tag!).Id).Distinct().Count(), Is.EqualTo(101));
        Assert.That(more.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task TheYearOnTheScreenFollowsItsDailyIssueAndPlaysThePlaylistOfNow()
    {
        await using var rig = Rig.Create();
        rig.Year();
        var pager = rig.View.Pager;
        pager.Show(5);
        rig.Settle();
        string[] Tracks() => pager.Current!.GetVisualDescendants().OfType<ItemRow>().Select(r => ((RecapRow)r.Tag!).Title).ToArray();
        Assert.That(Tracks()[0], Is.EqualTo("Song 000001"));

        rig.Play(9, "2026-12-01T10:00", 60);
        rig.At("2026-12-02T06:00");
        rig.Make(RecapKind.Year);
        ShellHarness.RunUntil(() => Tracks()[0] == "Song 000009");
        rig.Shell.Pump();
        Assert.That(pager.Index, Is.EqualTo(5), "the owner stays on the same card");
        rig.Shell.Tap(pager.Current!.GetVisualDescendants().OfType<ItemRow>().ElementAt(1).Surface);
        ShellHarness.RunUntil(() => rig.Shell.Playback.LastContext is not null);
        var queue = rig.Shell.Playback.LastContext!;
        var playlist = rig.Model.Recap!.PlaylistId!.Value;
        var rows = rig.Shell.Library.Read(c => c.Query("SELECT track_id FROM playlist_item WHERE playlist_id = @id ORDER BY pos", r => r.GetInt64(0), ("@id", playlist)));
        Assert.That(queue.TrackIds, Is.EqualTo(rows));
        Assert.That((queue.StartIndex, queue.TrackIds[1], queue.Source.Id), Is.EqualTo((1, 1L, playlist.ToString())));

        // A touch between the new issue and the new card takes the new playlist too.
        rig.Play(11, "2026-12-02T10:00", 90);
        rig.At("2026-12-03T06:00");
        rig.Model.Deactivate();
        rig.Make(RecapKind.Year);
        Assert.That(Tracks()[0], Is.EqualTo("Song 000009"));
        await rig.Model.PlayAsync(9);
        Assert.That((rig.Shell.Playback.LastContext!.TrackIds[0], rig.Shell.Playback.LastContext.StartIndex), Is.EqualTo((11L, 1)));
    }

    [Test]
    public async Task PicturesOfEarlierLaunchesGoWhateverTheClockSays()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pocketmusic-share-" + Guid.NewGuid().ToString("N"));
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 3, 2, 0, 0, 0, TimeSpan.Zero));
        try
        {
            var files = new SharedImageFiles(folder, clock);
            Assert.That(files.Clean(), Is.Zero);
            var old = await files.WriteAsync([1]);
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(2));
            Assert.That(files.Clean(), Is.Zero);
            Assert.That(File.Exists(old), Is.True, "still the same launch");

            // The same process is opened again: what is shared from now on stays.
            files.StartLaunch();
            var shared = await files.WriteAsync([2]);
            Assert.That(files.Clean(), Is.Zero);
            Assert.That((File.Exists(old), File.Exists(shared)), Is.EqualTo((false, true)));

            // Another process, with the clock set a day back.
            var next = new SharedImageFiles(folder, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)));
            Assert.That(next.Clean(), Is.Zero);
            Assert.That(Directory.GetFileSystemEntries(folder), Is.Empty);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnOpenHomeTakesARecapOffWhenItsDaysAreOver(bool year)
    {
        await using var rig = Rig.Create();
        var library = rig.Shell.Library;
        rig.Play(1, year ? "2026-10-10T10:00" : "2026-02-10T10:00", 12);
        if (year)
        {
            rig.At("2027-01-31T23:57");
        }

        rig.Make(RecapKind.Month);
        using var source = new LibraryHomeSource(new(library.Database), new NoContinue(), rig.Shell.Favorites, new(library.Database), library.Events, library.Thumbnails, library.Writer, rig.Store);
        using var model = new HomeViewModel(source, rig.Shell.Navigator);
        var window = DesignTestApp.Show(new HomeView(model));
        try
        {
            ShellHarness.RunUntil(() => model.IsLoaded);
            window.UpdateLayout();
            var shelf = ShellHarness.Find<Shelf>(window, "RecapShelf")!;
            string[] Tiles() => shelf.IsVisible ? shelf.GetVisualDescendants().OfType<RecapTile>().Select(t => AutomationProperties.GetName(t)!.Split(',')[0]).ToArray() : [];
            Assert.That(Tiles(), Is.EqualTo(year ? new[] { "Итоги декабря", "Мой 2026" } : new[] { "Итоги февраля" }));

            rig.At(year ? "2027-01-31T23:59" : "2026-03-08T11:59");
            ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
            Assert.That(Tiles(), Has.Length.EqualTo(year ? 2 : 1));

            rig.At(year ? "2027-02-01T00:01" : "2026-03-08T12:01");
            ShellHarness.RunUntil(() => Tiles().Length == (year ? 1 : 0));
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class NoContinue : IContinueProvider
    {
        public IReadOnlyList<ContinueItem> Items => [];

        public event EventHandler<IReadOnlyList<ContinueItem>>? Changed
        {
            add
            {
            }

            remove
            {
            }
        }

        public Task<IReadOnlyList<ContinueItem>> GetRecentAsync(int limit = 6, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ContinueItem>>([]);

        public Task<long?> GetPlaceAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);

        public Task<bool> ResumeAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    [AvaloniaTest]
    [TestCase("Dark")]
    [TestCase("Light")]
    public async Task AtDoubleFontEverythingFitsAndTheTextStandsOutFromTheCard(string theme)
    {
        await using var rig = Rig.Create(fontScale: 2, theme: theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light);
        rig.Year();
        var shell = rig.Shell;
        for (var i = 0; i < rig.Model.Cards.Count; i++)
        {
            rig.View.Pager.Show(i);
            rig.Settle();
            var plate = (Border)((ThemeVariantScope)rig.View.Pager.Current!).Child!;
            var background = Of(plate.Background);
            foreach (var text in plate.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.FindAncestorOfType<LabelButton>() is null))
            {
                Assert.That(Of(text.Foreground).Contrast(background), Is.GreaterThanOrEqualTo(4.5), text.Text);
                Assert.That(text.TextLayout.Height, Is.LessThanOrEqualTo(text.Bounds.Height + 1), text.Text);
                Assert.That(text.TextTrimming, Is.EqualTo(TextTrimming.None));
                Assert.That(text.Bounds.Width, Is.LessThanOrEqualTo(plate.Bounds.Width));
            }

            Assert.That(plate.Bounds.Height, Is.GreaterThan(150), "the card keeps room above the buttons");
        }

        foreach (var name in new[] { "RecapBack", "RecapNext", "RecapShare", "RecapPlaylist", "RecapShareHint" })
        {
            var bounds = shell.BoundsInWindow(shell.Get<Control>(name));
            Assert.That(bounds.Left >= 0 && bounds.Right <= 360 && bounds.Bottom <= 800, Is.True, $"{name} at {bounds}");
        }
    }

    [AvaloniaTest]
    public async Task APictureIsMadeOnlyByAPressAndGoesToTheSystemSheet()
    {
        await using var rig = Rig.Create();
        rig.February();
        var hint = rig.Shell.Get<TextBlock>("RecapShareHint");
        Assert.That(hint.Text, Is.EqualTo("На картинке ваши прослушивания; она уйдёт туда, куда вы её отправите"));
        rig.View.Pager.Show(1);
        rig.Settle();
        Assert.That(Directory.Exists(rig.Folder), Is.False);

        rig.Shell.Click("RecapShare");
        ShellHarness.RunUntil(() => rig.Share.Paths.Count == 1);
        Assert.That(rig.Share.Paths[0], Does.StartWith(rig.Folder + Path.DirectorySeparatorChar));
        using (var picture = SkiaSharp.SKBitmap.Decode(rig.Share.Paths[0]))
        {
            Assert.That((picture.Width, picture.Height), Is.EqualTo((1080, 1920)));
        }

        rig.Share.Opens = false;
        rig.Shell.Click("RecapShare");
        ShellHarness.RunUntil(() => rig.Shell.Snackbars.Current?.Text == "Не удалось поделиться. Попробуйте ещё раз");
    }

    [AvaloniaTest]
    public async Task ThePictureLooksTheSameInEveryThemeAndItsTextStandsOut()
    {
        await using var rig = Rig.Create(fontScale: 2, theme: ThemeVariant.Light);
        rig.Year();
        foreach (var card in rig.Model.Cards)
        {
            var page = RecapCardRenderer.Page(card, rig.Model.Title, rig.Model.Color);
            page.Measure(new Size(360, 640));
            page.Arrange(new Rect(0, 0, 360, 640));
            foreach (var text in page.GetVisualDescendants().OfType<TextBlock>())
            {
                Assert.That(Of(text.Foreground).Contrast(Of(page.Background)), Is.GreaterThanOrEqualTo(4.5));
                var place = text.TransformToVisual(page)!.Value.Transform(new Point(0, text.Bounds.Height));
                Assert.That(place.Y, Is.LessThanOrEqualTo(640), text.Text);
            }

            var png = RecapCardRenderer.Render(card, rig.Model.Title, rig.Model.Color);
            using var picture = SkiaSharp.SKBitmap.Decode(png);
            Assert.That((picture.Width, picture.Height), Is.EqualTo((1080, 1920)));
            Assert.That((uint)picture.GetPixel(5, 5) & 0xffffff, Is.EqualTo(rig.Model.Color.Packed));
            Assert.That(picture.Pixels.Count(p => p.Red > 230 && p.Green > 230 && p.Blue > 230), Is.GreaterThan(2000), "the text is drawn");
        }
    }

    [Test]
    public void ABackgroundIsDarkEnoughWhateverTheCover()
    {
        foreach (var color in new[] { Rgb.FromBytes(255, 255, 255), Rgb.FromBytes(255, 230, 0), Rgb.FromBytes(128, 128, 128), Rgb.FromBytes(0, 0, 0), Rgb.FromBytes(90, 200, 250), Rgb.FromBytes(200, 20, 40) })
        {
            var background = CardColor.Background(new ArtworkPalette(new Swatch(color, .3)), "X");
            Assert.That(background.Contrast(CardColor.Text), Is.GreaterThanOrEqualTo(4.5));
        }

        Assert.That(CardColor.Background(null, "Земфира"), Is.EqualTo(CardColor.Background(new ArtworkPalette(new Swatch(Rgb.FromBytes(255, 0, 0), .01)), "Земфира")), "a speck of color is no color of the cover");
        Assert.That(CardColor.Background(null, "Земфира").Contrast(CardColor.Text), Is.GreaterThanOrEqualTo(4.5));
    }

    [AvaloniaTest]
    public async Task HomeShowsTheShelfAfterTheEditionsAndOpensARecapAndTheArchive()
    {
        await using var rig = Rig.Create(height: 1200);
        var shell = rig.Shell;
        var shelf = shell.Get<Shelf>("RecapShelf");
        Assert.That(shelf.IsVisible, Is.False);
        rig.Play(1, "2026-02-10T10:00", 12);
        var month = rig.Make(RecapKind.Month);
        shell.HomeSource.Snapshot = new HomeSnapshot(10, [], [FakeHomeSource.Album(1, "Первый")], 3) { Recaps = [month] };
        await shell.Home.RefreshAsync();
        shell.Pump();

        Assert.That(shelf.IsVisible, Is.True);
        Assert.That(shell.BoundsInWindow(shelf).Bottom, Is.LessThanOrEqualTo(shell.BoundsInWindow(shell.Get<Control>("RecentShelf")).Top),
            "«Итоги» come right after the editions, so before «Недавно добавлено» and «Любимое»");
        var tile = shell.Get<RecapTile>("RecapTile" + month.Id);
        Assert.That(AutomationProperties.GetName(tile), Is.EqualTo("Итоги февраля, 36 минут · 12 прослушиваний"));
        Assert.That(tile.Bounds.Width, Is.EqualTo(328).Within(1), "one card takes the whole width");
        shell.Tap(tile);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new RecapRef(month.Id, month.Period)));
        shell.Shell.HandleBack();
        shell.View.FinishTransitions();

        shell.HomeSource.Snapshot = shell.HomeSource.Snapshot with { Recaps = [month with { Delayed = true }] };
        await shell.Home.RefreshAsync();
        shell.Pump();
        Assert.That(AutomationProperties.GetName(shell.Get<RecapTile>("RecapTile" + month.Id)), Is.EqualTo("Итоги февраля, Обновление задержалось"));

        shell.Tap(shelf.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Все"));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new RecapsRef()));
    }

    [AvaloniaTest]
    public async Task StatisticsHasTheSectionWithEveryRecapTheNewestFirst()
    {
        await using var rig = Rig.Create();
        var shell = rig.Shell;
        StatisticsView.Register(shell.Navigator.Pages, () => new StatisticsViewModel(new StatisticsReader(shell.Library.Writer, shell.Library.Time), shell.Settings, shell.Navigator, shell.Shell,
            shell.Playback, shell.Library.Time, NullLogger<StatisticsViewModel>.Instance, rig.Store));
        shell.Click("StatisticsButton");
        shell.View.FinishTransitions();
        shell.Pump();
        shell.Tap(shell.Get<SettingsRow>("StatsRecaps"));
        shell.View.FinishTransitions();
        ShellHarness.RunUntil(() => shell.Find<Control>("RecapsEmpty")?.IsVisible == true);

        rig.Play(1, "2026-11-10T10:00", 12);
        rig.At("2027-01-01T06:00");
        rig.Make(RecapKind.Year);
        var list = shell.Get<RowListBox>("Recaps");
        ShellHarness.RunUntil(() => list.ItemCount == 3);
        shell.Pump();
        var rows = list.GetVisualDescendants().OfType<SettingsRow>().OrderBy(r => shell.BoundsInWindow(r).Top).ToArray();
        Assert.That(rows.Select(r => r.Label), Is.EqualTo(new[] { "Мой 2026", "Итоги декабря", "Итоги ноября" }));
        Assert.That(rows[0].Description, Is.EqualTo("36 минут · 12 прослушиваний"));
        Assert.That(shell.Get<Control>("RecapsEmpty").IsVisible, Is.False);
        shell.Tap(rows[2]);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.TypeOf<RecapRef>());
        Assert.That(RecapTexts.Title(RecapPeriod.Month(new DateOnly(2026, 2, 1)), new DateOnly(2027, 3, 1)), Is.EqualTo("Итоги февраля 2026"), "one of a year ago tells its year");
    }

    [AvaloniaTest]
    public async Task RecapsThatCannotBeRead_HaveTheirRetryInReachAtTheLargestFont()
    {
        await using var rig = Rig.Create(height: 360, fontScale: 2);
        var shell = rig.Shell;
        await shell.Library.Writer.ExecuteAsync(c => PocketMusic.Core.Library.Data.Sql.Execute(c, "ALTER TABLE recap RENAME TO recap_gone"));
        shell.Navigator.Open(new RecapsRef());
        shell.View.FinishTransitions();
        ShellHarness.RunUntil(() => shell.Find<Control>("RecapsFailed")?.IsVisible == true);
        shell.Pump();

        var retry = shell.Get<Control>("RecapsFailed").GetVisualDescendants().OfType<Button>().First();
        DesignTestApp.AssertReachable(shell.Window, retry);
        await shell.Library.Writer.ExecuteAsync(c => PocketMusic.Core.Library.Data.Sql.Execute(c, "ALTER TABLE recap_gone RENAME TO recap"));
        shell.Tap(retry);
        ShellHarness.RunUntil(() => shell.Find<Control>("RecapsEmpty")?.IsVisible == true);
        Assert.That(shell.Get<Control>("RecapsFailed").IsVisible, Is.False);
    }

    private static Rgb Of(IBrush? brush)
    {
        var color = ((ISolidColorBrush)brush!).Color;
        return Rgb.FromBytes(color.R, color.G, color.B);
    }
}
