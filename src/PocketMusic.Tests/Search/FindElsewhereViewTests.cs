using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Links;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Discography;
using PocketMusic.Downloads;
using PocketMusic.Library;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.LibraryUi;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;
using AlbumTile = PocketMusic.DesignSystem.Controls.AlbumCard;

namespace PocketMusic.Tests.Search;

public sealed class FindElsewhereViewTests
{
    [AvaloniaTest]
    public async Task AnAlbumFromTheSearchShelfStartsOneAlbumSearchAndPutsItsCopyLast()
    {
        var original = Raws.Album("MPREb_a", "OK Computer", "Radiohead");
        var first = new FakeSource { Results = _ => [original] };
        var other = SoundCloudCopyOf(original);
        var rig = Start(first, other);
        await using var shell = rig.Harness;
        await rig.Model.SetQueryAsync("OK Computer", SearchInput.Pasted);
        await rig.Model.SubmitAsync();
        ShellHarness.PumpUntil(() => rig.View.GetVisualDescendants().OfType<AlbumTile>().Any());
        var tile = rig.View.GetVisualDescendants().OfType<AlbumTile>().Single();
        shell.Tap(ButtonIn((Control)tile.GetVisualParent()!, ShellTexts.More));

        other.IsEnabled = true;
        shell.Click(MenuButton(shell, OnlineSearchTexts.FindElsewhere));
        CheckSearch(rig, first, "Radiohead OK Computer", SearchChip.Albums, 2);

        var album = rig.Model.Online!.Albums.Single();
        Assert.That(album.AllSources.Select(copy => (copy.Source, copy.Id)), Is.EqualTo(new[]
        {
            ("SoundCloud", original.Id), ("YouTubeMusic", original.Id),
        }));
        Assert.That(rig.View.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
            Has.Some.Contains("SoundCloud; YouTube Music · отсюда открыто"));
        Assert.That(other.Calls, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task ASpotifyAlbumPageKeepsItsSourceLinkAndStartsOneNewAlbumSearch()
    {
        const string url = "https://open.spotify.com/album/abc";
        var source = new FakeSource { Results = _ => [Raws.Album("MPREb_a", "OK Computer", "Radiohead")] };
        var rig = Start(source, resolver: new SpotifyAlbumResolver());
        await using var shell = rig.Harness;
        await using var catalogue = await DiscographyRig.CreateAsync();
        await using var services = catalogue.Services().AddSingleton(shell.Shell).AddSingleton(shell.Snackbars).BuildServiceProvider();
        services.GetRequiredService<DiscographyPages>().Register(shell.Navigator.Pages);
        rig.Host.Edition = new("MPREb_a", "MPREb_a", "OK Computer", "Radiohead", null, null, true,
            [new DiscographyTrack(1, 1, 1, "Airbag", 240_000)]);

        await rig.Model.ShareMusicLinkAsync(MusicLinks.Parse(url)!, url);
        shell.View.FinishTransitions();
        var page = shell.Shell.SelectedTab.Stack.Top.GetOrCreateView();
        Assert.That(page, Is.TypeOf<DiscographyAlbumView>());
        shell.Click(ButtonIn(page, ShellTexts.More));
        Assert.That(MenuButton(shell, "Открыть в Spotify"), Is.Not.Null);
        shell.Click(MenuButton(shell, OnlineSearchTexts.FindElsewhere));

        CheckSearch(rig, source, "Radiohead OK Computer", SearchChip.Albums, 2);
        Assert.That(rig.Model.Music, Is.Null);
        Assert.That(rig.Model.Online!.OpenedFrom, Is.EqualTo(new SearchCopyOrigin("YouTubeMusic", "MPREb_a", Kind: RawKind.Album)));
        Assert.That(rig.Model.Online.Albums.Single().Raw.CopyOrigin, Is.EqualTo(SearchCopyReason.Opened));
    }

    [AvaloniaTest]
    public async Task DiscographyTrackMenuStartsATrackSearchForTheEditionCopy()
    {
        const string videoId = "editioncopy";
        var track = Raws.Track(videoId, "Airbag", "Radiohead");
        var source = new FakeSource { Results = _ => [track] };
        var rig = Start(source);
        await using var shell = rig.Harness;
        await using var catalogue = await DiscographyRig.CreateAsync();
        await using var services = catalogue.Services().AddSingleton(shell.Shell).AddSingleton(shell.Snackbars).BuildServiceProvider();
        services.GetRequiredService<DiscographyPages>().Register(shell.Navigator.Pages);
        var album = new NetworkAlbumRef("MPREb_album", "OK Computer", "Radiohead")
        {
            Prepared = new("MPREb_album", "MPREb_album", "OK Computer", "Radiohead", null, null, true,
                [new DiscographyTrack(1, 1, 1, "Airbag", 240_000, VideoId: videoId)]),
        };
        Assert.That(shell.Navigator.Open(album), Is.True);
        shell.View.FinishTransitions();
        var page = shell.Shell.SelectedTab.Stack.Top.GetOrCreateView();
        ShellHarness.PumpUntil(() => page.GetVisualDescendants().OfType<TrackRow>().Any(row => row.Name == "EditionTrack.1"));
        var row = page.GetVisualDescendants().OfType<TrackRow>().Single(r => r.Name == "EditionTrack.1");
        shell.Click(row.GetVisualDescendants().OfType<Button>().Last());
        shell.Click(MenuButton(shell, OnlineSearchTexts.FindElsewhere));

        CheckSearch(rig, source, "Radiohead Airbag", SearchChip.Tracks, 1);
        Assert.That(rig.Model.Online!.Tracks.Single().Primary.Raw.CopyOrigin, Is.EqualTo(SearchCopyReason.Opened));
    }

    [AvaloniaTest]
    public async Task CollectionTrackAndAlbumsSearchByTheirCreditsAndOmitVariousArtists()
    {
        var source = new FakeSource();
        LibraryActions? library = null;
        var rig = Start(source, configureRoots: (shell, _) =>
        {
            var data = shell.Library;
            Task.Run(async () =>
            {
                await UiCollection.Seed(data);
                await data.Writer.ExecuteAsync(c => c.Execute(
                    """
                    INSERT INTO artist(id,name,name_norm,sort_name,kind) VALUES(3,'Various Artists','various artists','various artists','various');
                    UPDATE release SET album_artist_id=3 WHERE id=2;
                    DELETE FROM recording_artist WHERE recording_id=2
                    """));
            }).GetAwaiter().GetResult();
            var playlists = new PlaylistService(data.Writer, data.Time);
            library = new(new(data.Database, data.Time), new(data.Writer), new(data.Writer), playlists,
                new(data.Writer, data.Time, playlists, data.Events, shell.Favorites), shell.Navigator, data.Commands, shell.Favorites,
                shell.Playback, new EmptyContinue(), shell.TrackInfo, shell.Snackbars, data.Events, data.Storage,
                new AppDirectories(data.Root, data.Root), new NoPicker(), data.Time, NullLogger<LibraryActions>.Instance);
        }, online: false);
        await using var shell = rig.Harness;

        shell.Shell.SelectTab(TabId.Library);
        library!.ShowTrackMenu(1, "library");
        shell.Click(MenuButton(shell, OnlineSearchTexts.FindInNetworkButton));
        CheckSearch(rig, source, "Pearl Jam Song 000001", SearchChip.Tracks, 1);

        shell.Shell.SelectTab(TabId.Library);
        library.ShowAlbumMenu(1);
        shell.Click(MenuButton(shell, OnlineSearchTexts.FindInNetworkButton));
        CheckSearch(rig, source, "Pearl Jam Album 1", SearchChip.Albums, 2);

        shell.Shell.SelectTab(TabId.Library);
        library.ShowAlbumMenu(2);
        shell.Click(MenuButton(shell, OnlineSearchTexts.FindInNetworkButton));
        CheckSearch(rig, source, "Album 2", SearchChip.Albums, 3);

        shell.Shell.SelectTab(TabId.Library);
        library.ShowTrackMenu(2, "library");
        shell.Click(MenuButton(shell, OnlineSearchTexts.FindInNetworkButton));
        CheckSearch(rig, source, "Song 000002", SearchChip.Tracks, 4);

        // On a computer the queue is beside the page: a track in it is not added once more, and none is squeezed in.
        shell.Shell.SelectTab(TabId.Library);
        HostFeatures.Current = new(IsPhone: false);
        try
        {
            await shell.Playback.PlayContext(new(new("album", "1", "Album"), [1]));
            Assert.That((Offers(1), Offers(2)), Is.EqualTo(((false, false), (false, true))),
                string.Join(' ', shell.Playback.State.Queue.Entries.Select(entry => entry.TrackId)));
        }
        finally
        {
            HostFeatures.Current = new();
        }

        Assert.That(Offers(1), Is.EqualTo((true, true)));

        (bool Next, bool Append) Offers(long track)
        {
            if (Menus().Any())
                shell.Shell.HandleBack();
            ShellHarness.RunUntil(() => !Menus().Any());
            library.ShowTrackMenu(track, "library");
            ShellHarness.RunUntil(() => Has(PocketMusic.Resources.Strings.LibActionToPlaylist));
            return (Has(PocketMusic.Resources.Strings.LibActionNext), Has(PocketMusic.Resources.Strings.LibActionAppend));
        }

        IEnumerable<BottomSheet> Menus() => shell.Window.GetVisualDescendants().OfType<BottomSheet>();
        bool Has(string label) => Menus().SelectMany(menu => menu.GetVisualDescendants()).OfType<TextBlock>().Any(text => text.Text == label);
    }

    [AvaloniaTest]
    public async Task OnlyTheTrackCopyWithTheSameSourceAndIdIsMarkedAndListedLast()
    {
        var original = Raws.Track("same", "Creep", "Radiohead");
        var first = new FakeSource { Results = _ => [original] };
        var other = SoundCloudCopyOf(original);
        var rig = Start(first, other);
        await using var shell = rig.Harness;
        await rig.Model.SetQueryAsync("Creep", SearchInput.Pasted);
        await rig.Model.SubmitAsync();
        OpenTrackMenu(rig);

        first.Results = _ => [original, original with { Id = "different", Officiality = 0.6 }];
        other.IsEnabled = true;
        shell.Click(MenuButton(shell, OnlineSearchTexts.FindElsewhere));
        CheckSearch(rig, first, "Radiohead Creep", SearchChip.Tracks, 2);

        var card = rig.Model.Online!.Tracks.Single();
        Assert.That(card.Copies.Select(copy => (copy.Raw.Source, copy.Raw.Id)), Is.EquivalentTo(new[]
        {
            ("YouTubeMusic", "different"), ("SoundCloud", "same"), ("YouTubeMusic", "same"),
        }));
        Assert.That(card.Copies.Last().Raw.Ref, Is.EqualTo(original.Ref));
        OpenTrackMenu(rig);
        shell.Click(MenuButton(shell, OnlineSearchTexts.CopiesCaption(2)));
        var options = ActiveSheet(shell).GetVisualDescendants().OfType<Button>().Where(button => button.Name == "CopyOption")
            .Select(AutomationProperties.GetName).ToList();
        Assert.That(options[0], Does.Not.Contain("отсюда открыто"));
        Assert.That(options[1], Does.EndWith("отсюда открыто"));
    }

    [AvaloniaTest]
    public async Task NowPlayingSearchesTheCurrentTrackAndCollapsesThePlayer()
    {
        var source = new FakeSource { PlansOwnVariants = true };
        var rig = Start(source, online: false);
        await using var shell = rig.Harness;
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.Session.Current is not null);
        var track = shell.Session.Current!;

        shell.Click("NowPlayingMenuButton");
        shell.Click(MenuButton(shell, OnlineSearchTexts.FindInNetworkButton));

        CheckSearch(rig, source, SearchIntent.Track(track.Artist, track.Title).Query, SearchChip.Tracks, 1);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.Session.IsPlaying, Is.True);
    }

    [AvaloniaTest]
    public async Task AnOfflineSearchKeepsTheIntentForRetry()
    {
        var track = Raws.Track("same", "Creep", "Radiohead");
        var source = new FakeSource { Results = _ => [track] };
        var network = new FakeNetwork { IsConnected = false };
        var rig = SearchRig.Start(golden: false, online: library => OnlineRig.Create(library, source, network));
        await using var shell = rig.Harness;

        await shell.Shell.OpenFindAndDownloadAsync(SearchIntent.Track("Radiohead", "Creep", new(track.Source, track.Id)));
        Assert.That(rig.Model.OnlineState, Is.EqualTo(OnlineScreenState.NoNetwork));
        Assert.That(source.Calls, Is.Empty);
        network.IsConnected = true;
        await rig.Model.RetryAsync();

        CheckSearch(rig, source, "Radiohead Creep", SearchChip.Tracks, 1);
        Assert.That(rig.View.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text), Does.Contain("отсюда открыто"));
    }

    [AvaloniaTest]
    public async Task DownloadsUsesTheSameIntentAndKeepsTheExistingCandidateChoice()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        var original = Raws.Track("failed", "Creep", "Radiohead");
        var source = new FakeSource { Results = _ => [original, original with { Id = "another", Officiality = 0.7 }] };
        DownloadsViewModel? model = null;
        var rig = Start(source, online: false, configureRoots: (shell, roots) =>
        {
            model = new(downloads.Coordinator, shell.Navigator, shell.Settings);
            shell.AddDownloads(model);
        });
        await using var shell = rig.Harness;
        var row = new DownloadRowModel(model!);
        var job = new DownloadJob { Kind = DownloadKind.Track, State = DownloadState.Failed, Title = "Creep", Artist = "Radiohead",
            Source = original.Source, SourceId = original.Id };
        row.Update(job, null, false, false, 0, false);
        shell.OpenDownloads();
        await model!.ExecuteAsync(row, DownloadAction.OtherSource);
        CheckSearch(rig, source, "Radiohead Creep", SearchChip.Tracks, 1);
        Assert.That(rig.Model.Online!.Tracks.Single().Copies.Last().Raw.Ref, Is.EqualTo(original.Ref));
        OpenTrackMenu(rig);
        shell.Click(MenuButton(shell, OnlineSearchTexts.CopiesCaption(1)));
        Assert.That(ActiveSheet(shell).GetVisualDescendants().OfType<Button>().Where(button => button.Name == "CopyOption")
            .Select(AutomationProperties.GetName), Has.One.EndsWith("не скачалась"));
        ActiveHost(shell).TryCloseTop();

        var choices = 0;
        model.ChoiceRequested += _ => choices++;
        row.Update(job with { CandidatesJson = """
            [{"ref":"a","title":"Creep","source":"YouTube Music"},{"ref":"b","title":"Creep","source":"SoundCloud"}]
            """ }, null, false, false, 0, false);
        shell.OpenDownloads();
        await model.ExecuteAsync(row, DownloadAction.OtherSource);
        Assert.That(choices, Is.EqualTo(1));
        Assert.That(source.Calls, Has.Count.EqualTo(1));
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
    }

    [TestCase(DownloadKind.Track, "Creep", "Radiohead", "Pablo Honey", "Radiohead Creep", SearchChip.Tracks)]
    [TestCase(DownloadKind.Album, "Release", "Radiohead", "Pablo Honey", "Radiohead Pablo Honey", SearchChip.Albums)]
    [TestCase(DownloadKind.Link, "Radiohead: Pablo Honey", null, null, "Radiohead: Pablo Honey", SearchChip.All)]
    [TestCase(DownloadKind.Link, "https://youtu.be/unknown", null, null, "", SearchChip.All)]
    public void DownloadIntentUsesTheAvailableMetadata(DownloadKind kind, string title, string? artist, string? album,
        string query, SearchChip chip)
    {
        var intent = SearchIntent.FromDownload(new DownloadJob { Kind = kind, Title = title, Artist = artist, Album = album });

        Assert.That((intent.Query, intent.Chip), Is.EqualTo((query, chip)));
    }

    [Test]
    public void AnUnresolvedYouTubeMusicLinkOpensWithoutAQuery()
    {
        var link = DownloadLinks.Parse("https://music.youtube.com/watch?v=unknown")!.Request(true);
        var job = new DownloadJob { Kind = link.Kind, Source = link.Item.Source, Title = link.Item.Title, Url = link.Item.Url };

        Assert.That(SearchIntent.FromDownload(job).Query, Is.Empty);
    }

    private static FakeSource SoundCloudCopyOf(Core.Sources.RawResult result) => new()
    {
        Id = "SoundCloud", DisplayName = "SoundCloud", Provider = OutboundProvider.SoundCloud, IsEnabled = false,
        Results = _ => [result with { Source = "SoundCloud" }],
    };

    private static SearchRig Start(FakeSource source, FakeSource? other = null, IMusicLinkResolver? resolver = null,
        Action<ShellHarness, TabRootRegistry>? configureRoots = null, bool online = true)
    {
        var settings = new MemorySettings();
        if (online)
            settings.Set(SearchViewModel.ModeKey, nameof(SearchMode.FindAndDownload));
        return SearchRig.Start(golden: false, settings: settings, resolver: resolver, configureRoots: configureRoots,
            online: library => OnlineRig.Create(library, other is null ? [source] : [source, other]));
    }

    private static void CheckSearch(SearchRig rig, FakeSource source, string query, SearchChip chip, int calls)
    {
        ShellHarness.PumpUntil(() => source.Calls.Count >= calls && rig.Model.Online is { Searching: false });
        rig.Harness.View.FinishTransitions();
        rig.Harness.Playback.Clock.Advance(SearchViewModel.TypingPause);
        ShellHarness.PumpUntil(() => rig.Model.RecentQueries.Any(recent => recent.Query == query));
        rig.Harness.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Harness.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
            Assert.That(rig.Harness.Shell.SelectedTab.Stack.Top, Is.SameAs(rig.Harness.Shell.SelectedTab.Stack.Root));
            Assert.That(rig.Model.Mode, Is.EqualTo(SearchMode.FindAndDownload));
            Assert.That(rig.View.Field.Box.Text, Is.EqualTo(query));
            Assert.That(rig.View.Field.Box.IsFocused, Is.False);
            Assert.That(rig.Model.Chip, Is.EqualTo(chip));
            Assert.That(rig.View.GetVisualDescendants().OfType<Chip>().Single(c => c.Name == "Chip" + chip).Selected, Is.True);
            Assert.That(source.Calls, Has.Count.EqualTo(calls));
            Assert.That(source.Calls.Last().Query, Is.EqualTo(query));
            Assert.That(rig.Model.RecentQueries.Select(recent => recent.Query), Does.Contain(query));
        });
    }

    private static void OpenTrackMenu(SearchRig rig)
    {
        Button? Row() => rig.View.GetVisualDescendants().OfType<Button>()
            .SingleOrDefault(button => button.Name == "NetworkTrackOpen" && button.IsEffectivelyVisible);
        ShellHarness.PumpUntil(() => Row() is not null);
        rig.Harness.Click(Row()!);
    }

    private static SheetHost ActiveHost(ShellHarness shell) =>
        shell.View.GetVisualDescendants().OfType<SheetHost>().First(host => host.Current is not null);

    private static BottomSheet ActiveSheet(ShellHarness shell) => ActiveHost(shell).Current!;

    private static Button MenuButton(ShellHarness shell, string label)
    {
        ShellHarness.PumpUntil(() => shell.View.GetVisualDescendants().OfType<SheetHost>().Any(host => host.Current is not null));
        return ButtonIn(ActiveSheet(shell), label);
    }

    private static Button ButtonIn(Control parent, string label) =>
        parent.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == label);

    private sealed class SpotifyAlbumResolver : IMusicLinkResolver
    {
        public Task<LinkResolution> ResolveAsync(MusicLink link, CancellationToken token) =>
            Task.FromResult(new LinkResolution(link, new(link.Service, link.Kind, "Radiohead", "OK Computer", TrackCount: 1)));
    }

    private sealed class NoPicker : IImagePicker
    {
        public Task<string?> PickCoverAsync(long playlist) => Task.FromResult<string?>(null);
    }

    private sealed class EmptyContinue : IContinueProvider
    {
        public IReadOnlyList<ContinueItem> Items => [];
        public event EventHandler<IReadOnlyList<ContinueItem>>? Changed { add { } remove { } }
        public Task<IReadOnlyList<ContinueItem>> GetRecentAsync(int limit = 6, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ContinueItem>>([]);
        public Task<long?> GetPlaceAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);
        public Task<bool> ResumeAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
