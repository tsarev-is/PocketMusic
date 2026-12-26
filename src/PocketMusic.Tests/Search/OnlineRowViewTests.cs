using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Playback;

namespace PocketMusic.Tests.Search;

/// <summary>
/// A found track on the screen: the menu of the row, the button at its end, the preview, and the wishlist.
/// </summary>
public sealed class OnlineRowViewTests
{
    private sealed class Scene : IAsyncDisposable
    {
        private readonly NoPreviewPlayback _previewPlayback = new();
        private readonly IServiceProvider? _previousServices = App.Services;
        private readonly ServiceProvider _actionServices;
        private readonly ServiceProvider _snackbarServices;

        public Scene(DownloadHarness downloads, Action<TempLibrary>? arrange = null, string sourceId = "YouTubeMusic",
            IPreviewStreamResolver? resolver = null, ISourceLinkLauncher? browser = null, FakeSource? extra = null, IArtworkSource? artwork = null)
        {
            Downloads = downloads;
            Source = new FakeSource
            {
                Id = sourceId,
                DisplayName = sourceId == SourceIds.Bandcamp ? SourceIds.Bandcamp : "YouTube Music",
                Results = _ =>
                [
                    Raws.Artist("UCradiohead", "Radiohead"),
                    Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000),
                    Raws.Track("vid00000003", "Creep", "Radiohead", durationMs: 239_000, officiality: 0.2),
                ],
            };
            Settings = new MemorySettings();
            Settings.Set(SearchViewModel.ModeKey, "FindAndDownload");
            ServiceProvider actionServices = null!;
            // Set below, once the shell exists.
            ISearchSource[] sources = extra is null ? [Source] : [Source, extra];
            Rig = SearchRig.Start(golden: false, arrange: arrange, online: library => OnlineRig.Create(library, sources, artwork: artwork), settings: Settings,
                network: h =>
                {
                    Preview = new PreviewController(h.Playback, _previewPlayback, resolver ?? new Resolver(), NullLogger<PreviewController>.Instance);
                    Wishlist = new WishlistStore(h.Library.Writer, h.Library.Time);
                    // The browser the test gives, or one that records what it was asked to open.
                    actionServices = new ServiceCollection().AddSingleton(browser ?? Links).AddSingleton<INavigator>(h.Navigator)
                        .AddSingleton(h.Library.Events).BuildServiceProvider();
                    return Actions = new NetworkSearchActions(downloads.Coordinator, Preview, Wishlist, OnlineRig.Create(h.Library, sources), h.Snackbars,
                        actionServices, h.Library.Time);
                }, configureRoots: (h, _) => h.AddDownloads(new DownloadsViewModel(downloads.Coordinator, h.Navigator, h.Settings)));
            _actionServices = actionServices;
            // The sheets of the screen take the snackbars from the services of the app.
            _snackbarServices = new ServiceCollection().AddSingleton(Rig.Harness.Snackbars).BuildServiceProvider();
            App.Services = new Layered(_snackbarServices, _previousServices);
        }

        public DownloadHarness Downloads { get; }

        public RecordingLinks Links { get; } = new();

        public FakeSource Source { get; }

        public MemorySettings Settings { get; }

        public SearchRig Rig { get; }

        public NetworkSearchActions Actions { get; private set; } = null!;

        public PreviewController Preview { get; private set; } = null!;

        public WishlistStore Wishlist { get; private set; } = null!;

        public List<string> PreviewCalls => _previewPlayback.Calls;

        public async Task SearchAsync()
        {
            await Rig.Model.SetQueryAsync("radiohead creep", SearchInput.Pasted);
            await Rig.Model.SubmitAsync();
            Until(() => Rig.Model.Online is { HasCards: true } && Row("vid00000001") is not null);
        }

        public NetworkTrackRow? Row(string id) => Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>()
            .FirstOrDefault(r => r.IsEffectivelyVisible && r.Card.Primary.Raw.Id == id);

        public void Until(Func<bool> condition)
        {
            ShellHarness.PumpUntil(condition);
            Rig.Harness.Pump();
            Assert.That(condition(), Is.True);
        }

        public IEnumerable<Control> MenuControls => Rig.Harness.Window.GetVisualDescendants().OfType<SheetHost>()
            .Where(host => host.IsEffectivelyVisible).Select(host => host.Current).OfType<BottomSheet>()
            .SelectMany(sheet => sheet.GetVisualDescendants().OfType<Control>());

        public Button? MenuButton(string label) => MenuControls.OfType<Button>()
            .FirstOrDefault(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == label);

        public void OpenMenu(string id)
        {
            var row = Row(id) ?? throw new AssertionException("No row " + id);
            Rig.Harness.Click(row.GetVisualDescendants().OfType<Button>().First(b => b.Name == "NetworkTrackOpen"));
        }

        public void Choose(string label)
        {
            var button = MenuButton(label) ?? throw new AssertionException("No menu item " + label);
            if (button.Command is { } command)
            {
                command.Execute(button.CommandParameter);
                Rig.Harness.Pump();
            }
            else
            {
                Rig.Harness.Click(button);
            }
        }

        public async ValueTask DisposeAsync()
        {
            App.Services = _previousServices;
            await Rig.Harness.DisposeAsync();
            Actions.Dispose();
            Preview.Dispose();
            await _snackbarServices.DisposeAsync();
            await _actionServices.DisposeAsync();
        }
    }

    internal sealed class RecordingLinks : ISourceLinkLauncher
    {
        public List<Uri> Opened { get; } = [];

        public bool Open(Uri address)
        {
            Opened.Add(address);
            return true;
        }
    }

    private static RawResult SoundCloud(string fixture) => Core.Sources.SoundCloud.SoundCloudResults.Track(
        Core.Sources.SoundCloud.SoundCloudParser.Track(Sources.SoundCloudFixtures.Read(fixture)));

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task MenuHeaderUsesTheCoverOrTheRowsPlaceholder(bool hasCover)
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads, artwork: hasCover ? new FakeArtwork() : null);
        const string id = "vid00000001";
        await scene.SearchAsync();
        scene.OpenMenu(id);

        var header = scene.MenuControls.OfType<Artwork>().Single(artwork => artwork.Name == "ActionMenuArtwork");
        Assert.That(header.Fallback, Is.Not.Null);
        Assert.That(header.Fallback, Is.EqualTo(scene.Row(id)!.Cover.Fallback));
        if (hasCover)
            scene.Until(() => header.Source is not null);
        else
            Assert.That(header.Source, Is.Null);
        Assert.That(header.ShownFallback, Is.EqualTo(hasCover ? null : header.Fallback));
    }

    [AvaloniaTest]
    public async Task ASoundCloudCardWhoseOriginalIsAllowed_TellsItAndOpensThePageOfTheTrack()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        scene.Source.Results = _ => [SoundCloud("track-downloadable.json"), SoundCloud("track-mp3.json")];
        await scene.Rig.Model.SetQueryAsync("archangel", SearchInput.Pasted);
        await scene.Rig.Model.SubmitAsync();
        scene.Until(() => scene.Row("161335611") is not null && scene.Row("1954602163") is not null);

        var row = scene.Row("161335611")!;
        Assert.That(row.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("AAC 160"), "the quality is written as everywhere else: «AAC 160»");
        scene.OpenMenu("161335611");

        Assert.That(scene.MenuControls.OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
            t.Text?.Contains(OnlineSearchTexts.OriginalOnSite, StringComparison.Ordinal) == true), Is.True);
        Assert.That(scene.MenuButton(OnlineSearchTexts.OpenInSoundCloud), Is.Not.Null);
        Assert.That(scene.MenuButton(OnlineSearchTexts.Download), Is.Not.Null, "the stream is downloaded, not the original");
        scene.Choose(OnlineSearchTexts.OpenInSoundCloud);
        // The sheet leaves on a dispatcher timer, which only a running dispatcher loop fires: without it the wait below ran out
        // its ten seconds.
        ShellHarness.Wait(TimeSpan.FromMilliseconds(500));
        scene.Until(() => scene.MenuButton(OnlineSearchTexts.OpenInSoundCloud) is null);
        Assert.That(scene.Links.Opened, Is.EqualTo(new[] { new Uri("https://soundcloud.com/burial-uk-1/archangel") }),
            "the page of the track is opened once, by its permalink");

        scene.OpenMenu("1954602163");
        scene.Until(() => scene.MenuButton(OnlineSearchTexts.Download) is not null);
        Assert.That(scene.MenuButton(OnlineSearchTexts.OpenInSoundCloud), Is.Null, "no hint when the uploader did not allow the original");
        Assert.That(scene.MenuControls.OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
            t.Text?.Contains(OnlineSearchTexts.OriginalOnSite, StringComparison.Ordinal) == true), Is.False);
    }

    [Test]
    public void WhitespaceCreditsLeaveNoSeparatorOnAlbumsOrSets()
    {
        var set = Core.Sources.SoundCloud.SoundCloudResults.Playlist(Core.Sources.SoundCloud.SoundCloudParser.Page(
            Sources.SoundCloudFixtures.Read("user-albums.json"), Core.Sources.SoundCloud.SoundCloudParser.Playlist).Items[0]);
        Assert.Multiple(() =>
        {
            Assert.That(SearchTexts.AlbumLine("  ", "2001"), Is.EqualTo("2001"));
            Assert.That(OnlineSearchTexts.SetLine(set with { Artists = [" "] }), Is.EqualTo("SoundCloud · Альбом · 2 трека"));
        });
    }

    [AvaloniaTest]
    public async Task ASoundCloudReuploadAndASoundCloudSet_SayTheirSourceInTheirOwnWords()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        var set = Core.Sources.SoundCloud.SoundCloudResults.Playlist(Core.Sources.SoundCloud.SoundCloudParser.Page(
            Sources.SoundCloudFixtures.Read("user-albums.json"), Core.Sources.SoundCloud.SoundCloudParser.Playlist).Items[0]);
        scene.Source.Results = _ => [SoundCloud("track-downloadable.json"), set];
        await scene.Rig.Model.SetQueryAsync("archangel", SearchInput.Pasted);
        await scene.Rig.Model.SubmitAsync();
        scene.Until(() => scene.Row("161335611") is not null);

        var open = scene.Row("161335611")!.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NetworkTrackOpen");
        var spoken = AutomationProperties.GetName(open);
        Assert.That(spoken, Does.Contain("SoundCloud, перезаливка"));
        Assert.That(spoken, Does.Not.Contain("видео"), "SoundCloud has no videos");
        var card = scene.Rig.Harness.Window.GetVisualDescendants().OfType<PocketMusic.DesignSystem.Controls.AlbumCard>().Single();
        Assert.That(AutomationProperties.GetName(card), Does.Contain("SoundCloud"));
        Assert.That(card.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("SoundCloud", StringComparison.Ordinal) == true), Is.True,
            "the set says it is from SoundCloud on the card too");
        Assert.That(OnlineSearchTexts.SetLine(set), Is.EqualTo("SoundCloud · Альбом · After The Burial · 2 трека"), "the sheet of the set tells its size");
    }

    [AvaloniaTest]
    public async Task ASoundCloudCopyOnlyBySubscription_IsMutedWithItsReasonAndNoDownload()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        scene.Source.Results = _ => [SoundCloud("track-snip.json")];
        await scene.Rig.Model.SetQueryAsync("gods plan", SearchInput.Pasted);
        await scene.Rig.Model.SubmitAsync();
        scene.Until(() => scene.Row("386265671") is not null);

        var row = scene.Row("386265671")!;
        Assert.That(row.Restricted, Is.True);
        Assert.That(row.Button.IsVisible, Is.False, "no «Скачать»");
        Assert.That(row.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == OnlineSearchTexts.SubscriptionOnly), Is.True);
        var title = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == row.Card.Primary.Title);
        var mutedTitleParents = title.GetVisualAncestors().TakeWhile(parent => parent != row)
            .Where(parent => parent.Opacity < 1).ToHashSet();
        Assert.That(row.Cover.GetVisualAncestors().Any(mutedTitleParents.Contains), Is.True,
            "the title and cover are muted together");
        scene.OpenMenu("386265671");
        Assert.That(scene.MenuButton(OnlineSearchTexts.Download), Is.Null);
        Assert.That(scene.MenuButton(OnlineSearchTexts.Preview), Is.Null, "no «Послушать фрагмент»");
        Assert.That(scene.Rig.Harness.Window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
            t.Text?.Contains(OnlineSearchTexts.SubscriptionOnly, StringComparison.Ordinal) == true), Is.True);
    }

    private sealed class Layered(IServiceProvider own, IServiceProvider? fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => own.GetService(serviceType) ?? fallback?.GetService(serviceType);
    }

    private sealed class NoPreviewPlayback : IPreviewPlayback
    {
        public List<string> Calls { get; } = [];

        public Task StartPreview(PreviewItem item)
        {
            Calls.Add("Start:" + item.Ref);
            return Task.CompletedTask;
        }

        public Task ReplacePreviewStream(PreviewItem item) => Task.CompletedTask;

        public Task EndPreview(bool restore = true)
        {
            Calls.Add("End");
            return Task.CompletedTask;
        }
    }

    private sealed class Resolver : IPreviewStreamResolver
    {
        public Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token) =>
            Task.FromResult(new PreviewItem(copy.Ref, "https://stream.example/a", new Dictionary<string, string>(), copy.Title, copy.Artists.FirstOrDefault(), copy.Raw.DurationMs));
    }

    [AvaloniaTest]
    public async Task TappingARowOpensTheMenuAndLeavesThePlaybackAlone()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        await scene.SearchAsync();
        scene.Rig.Harness.StartAlbum();
        var calls = scene.Rig.Harness.Playback.Calls.Count;

        scene.OpenMenu("vid00000001");

        Assert.That(scene.MenuButton(OnlineSearchTexts.Download), Is.Not.Null);
        Assert.That(scene.MenuButton(OnlineSearchTexts.Preview), Is.Not.Null);
        Assert.That(scene.MenuButton(OnlineSearchTexts.AddToWishlist), Is.Not.Null);
        Assert.That(scene.MenuButton(OnlineSearchTexts.ToArtist), Is.Not.Null);
        Assert.That(scene.MenuButton($"{OnlineSearchTexts.OtherCopiesTitle} (1)"), Is.Not.Null, "the second upload of the same recording is an alternative");
        Assert.That(scene.Rig.Harness.Playback.Calls, Has.Count.EqualTo(calls), "the tap on the row did not touch the playback");
    }

    [AvaloniaTest]
    public async Task BandcampPurchaseOnlyMenuOffersTheBrowserInsteadOfDownloadOrPreview()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        var browser = new BandcampBrowser();
        await using var scene = new Scene(downloads, sourceId: SourceIds.Bandcamp, browser: browser);
        scene.Source.Results = _ => [BandcampTrack(available: false)];
        await scene.SearchAsync();

        scene.OpenMenu("vid00000001");

        Assert.Multiple(() =>
        {
            Assert.That(scene.MenuButton(OnlineSearchTexts.Download), Is.Null);
            Assert.That(scene.MenuButton(OnlineSearchTexts.Preview), Is.Null);
            Assert.That(scene.MenuButton(OnlineSearchTexts.OpenBandcamp), Is.Not.Null);
        });
        scene.Choose(OnlineSearchTexts.OpenBandcamp);
        Assert.That(browser.Opened.Single().AbsoluteUri, Is.EqualTo(BandcampReleaseUrl));
    }

    [AvaloniaTest]
    public async Task BandcampRestrictedPreviewSnackbarOpensTheReleaseAndKeepsTheQueue()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        var browser = new BandcampBrowser();
        await using var scene = new Scene(downloads, sourceId: SourceIds.Bandcamp, resolver: new RestrictedPreview(), browser: browser);
        scene.Source.Results = _ => [BandcampTrack(available: true)];
        await scene.SearchAsync();
        scene.Rig.Harness.StartAlbum();
        var playing = scene.Rig.Harness.Playback.State.Queue;

        scene.OpenMenu("vid00000001");
        scene.Choose(OnlineSearchTexts.Preview);
        scene.Until(() => scene.Rig.Harness.Snackbars.Current?.Text == OnlineSearchTexts.BandcampLimited);

        var notice = scene.Rig.Harness.Snackbars.Current!;
        Assert.Multiple(() =>
        {
            Assert.That(notice.ActionLabel, Is.EqualTo(OnlineSearchTexts.OpenBandcamp));
            Assert.That(scene.PreviewCalls, Is.Empty);
            Assert.That(scene.Rig.Harness.Playback.State.Queue, Is.EqualTo(playing));
        });
        notice.Action!.Invoke();
        Assert.That(browser.Opened.Single().AbsoluteUri, Is.EqualTo(BandcampReleaseUrl));
    }

    private const string BandcampReleaseUrl = "https://atlas-field.bandcamp.com/album/signal-atlas";

    private static RawResult BandcampTrack(bool available) => Raws.Track("vid00000001", "Creep", "Radiohead") with
    {
        Source = SourceIds.Bandcamp, Url = "https://atlas-field.bandcamp.com/track/creep", ReleaseUrl = BandcampReleaseUrl,
        StreamAvailable = available,
    };

    private sealed class RestrictedPreview : IPreviewStreamResolver
    {
        public Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token) =>
            Task.FromException<PreviewItem>(new BandcampPreviewRestrictedException());
    }

    private sealed class BandcampBrowser : ISourceLinkLauncher
    {
        internal List<Uri> Opened { get; } = [];
        public bool Open(Uri address)
        {
            Opened.Add(address);
            return true;
        }
    }

    [AvaloniaTest]
    public async Task TheCardShowsTheSecondUploadAsAnAlternativeNotAsAnotherRow()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);

        await scene.SearchAsync();

        var rows = scene.Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Where(r => r.IsEffectivelyVisible).ToList();
        Assert.That(rows, Has.Count.EqualTo(1));
        Assert.That(rows[0].Card.Alternatives, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Download_FromTheMenuQueuesTheShownCopyAndTheButtonShowsTheWait()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        await scene.SearchAsync();
        Assert.That(scene.Row("vid00000001")!.Button.State, Is.EqualTo(DownloadButtonState.Download));

        scene.OpenMenu("vid00000001");
        scene.Choose(OnlineSearchTexts.Download);
        scene.Until(() => scene.Row("vid00000001")!.Button.State == DownloadButtonState.Waiting);

        var job = (await downloads.Store.GetAllAsync()).Single();
        Assert.That(job.SourceId, Is.EqualTo("vid00000001"));
    }

    [AvaloniaTest]
    public async Task Download_TheButtonGoesFromTheRingToTheCheckWhenTheJobEnds()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        await scene.SearchAsync();
        scene.Rig.Harness.Click(scene.Row("vid00000001")!.Button);
        scene.Until(() => scene.Row("vid00000001")!.Button.State == DownloadButtonState.Waiting);
        var job = (await downloads.Store.GetAllAsync()).Single();

        await downloads.Store.ApplyAsync(job.Id, DownloadTrigger.AlreadyImported);

        scene.Until(() => scene.Row("vid00000001")!.Button.State == DownloadButtonState.Done);
    }

    private static async Task<(TrackCard First, TrackCard Second, long One, long Two)> DownloadPairAsync(Scene scene)
    {
        scene.Source.Results = _ =>
        [
            Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000),
            Raws.Track("vid00000002", "Airbag", "Radiohead", durationMs: 284_000),
        ];
        await scene.SearchAsync();
        scene.Until(() => scene.Row("vid00000002") is not null);
        var first = scene.Row("vid00000001")!.Card;
        var second = scene.Row("vid00000002")!.Card;
        await scene.Actions.DownloadAsync(first.Primary);
        await scene.Actions.DownloadAsync(second.Primary);
        var one = scene.Actions.JobOf(first)!.Id;
        var two = scene.Actions.JobOf(second)!.Id;
        return (first, second, one, two);
    }

    [AvaloniaTest]
    public async Task SearchFollowsOnlyAttachedRowsAndCatchesUpOnReturn()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        TrackCard Card(string id) => new(id, ResultNormalizer.Normalize(Raws.Track(id, "Creep", "Radiohead")), [], false, new OwnedMark(OwnedState.No));
        NetworkTrackRow Row(string id) => new(Card(id), scene.Actions, _ => { }, (_, _) => { });
        var first = Row("vid00000001");
        var second = Row("vid00000002");
        var rows = new StackPanel { Children = { first, second } };
        var window = new Window { Content = rows };
        window.Show();
        try
        {
            await scene.Actions.DownloadAsync(first.Card.Primary);
            await scene.Actions.DownloadAsync(second.Card.Primary);
            var one = scene.Actions.JobOf(first.Card)!.Id;
            var two = scene.Actions.JobOf(second.Card)!.Id;
            rows.Children.Remove(first);
            await downloads.Store.ApplyAsync(one, DownloadTrigger.WaitForUser, DownloadReason.LowSpace);
            await downloads.Store.ApplyAsync(two, DownloadTrigger.WaitForUser, DownloadReason.LowSpace);
            scene.Until(() => scene.Actions.StateOf(second.Card).Phase == NetworkPhase.Blocked);
            Assert.That(scene.Actions.JobOf(first.Card), Is.Null);
            rows.Children.Add(first);
            scene.Until(() => scene.Actions.StateOf(first.Card).Phase == NetworkPhase.Blocked);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task SearchRefreshReadsAllActiveJobsInOneQueryAndRetiresFinishedOnes()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        var (first, second, one, two) = await DownloadPairAsync(scene);
        var reads = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using (var reader = downloads.Library.Database.OpenConnection())
        {
            SQLitePCL.raw.sqlite3_trace(reader.Handle, (object _, string sql) =>
            {
                // Only reads of known jobs, as the search asks: «Загрузки» lists the jobs too, on a timer of its own.
                if (sql.Contains("FROM download_job WHERE id ", StringComparison.OrdinalIgnoreCase)) reads.Enqueue(sql);
            }, null);
        }
        Settle();
        await downloads.Store.ApplyAsync(one, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = 4242 });
        scene.Until(() => scene.Actions.StateOf(first).Phase == NetworkPhase.Done);
        Assert.That(reads, Has.Count.EqualTo(1));
        Assert.That(scene.Actions.JobOf(first), Is.Null);
        Settle();
        await downloads.Store.ApplyAsync(two, DownloadTrigger.WaitForUser, DownloadReason.LowSpace);
        scene.Until(() => scene.Actions.StateOf(second).Phase == NetworkPhase.Blocked);
        Assert.That(reads, Has.Count.EqualTo(1));
        Assert.That(scene.Actions.StateOf(first).TrackId, Is.EqualTo(4242));

        // The refresh a change before asked for may still run: it is not one of the reads that are counted.
        void Settle()
        {
            int before;
            do
            {
                before = reads.Count;
                var quiet = System.Diagnostics.Stopwatch.StartNew();
                scene.Until(() => quiet.ElapsedMilliseconds > 150);
            }
            while (reads.Count != before);
            reads.Clear();
        }
    }

    [AvaloniaTest]
    public async Task TrashingAnImportedTrackLetsSearchDownloadItAgain()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        var (first, second, one, two) = await DownloadPairAsync(scene);
        await downloads.Store.ApplyAsync(one, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = 4242 });
        await downloads.Store.ApplyAsync(two, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = 4243 });
        scene.Until(() => scene.Actions.StateOf(first).Phase == NetworkPhase.Done && scene.Actions.StateOf(second).Phase == NetworkPhase.Done);

        scene.Rig.Harness.Library.Events.Raise(new([4242], LibraryChangeKind.Trashed));

        Assert.That(scene.Actions.StateOf(first), Is.EqualTo(NetworkDownloadState.Idle));
        Assert.That(scene.Actions.StateOf(second).TrackId, Is.EqualTo(4243));
    }

    [AvaloniaTest]
    public async Task ReturningToAnOffscreenDownloadDoesNotReviveARemovedTrack()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        var copy = ResultNormalizer.Normalize(Raws.Track("vid00000001", "Creep", "Radiohead"));
        var card = new TrackCard("first", copy, [], false, new OwnedMark(OwnedState.No));
        await scene.Actions.DownloadAsync(copy);
        var id = scene.Actions.StateOf(card).JobId!.Value;
        await downloads.Store.ApplyAsync(id, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = 4242 });
        scene.Rig.Harness.Library.Events.Raise(new([4242], LibraryChangeKind.Deleted));

        scene.Actions.Watch(card);
        try
        {
            scene.Until(() => scene.Actions.StateOf(card).Phase != NetworkPhase.Waiting);
            Assert.That(scene.Actions.StateOf(card), Is.EqualTo(NetworkDownloadState.Idle));
        }
        finally { scene.Actions.Leave(card); }
    }

    [AvaloniaTest]
    public async Task ARemovedJobLeavesSearchWhileAFinishedCopyStillPlays()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        var (first, second, one, two) = await DownloadPairAsync(scene);
        await downloads.Store.ApplyAsync(one, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = 4242 });
        scene.Until(() => scene.Actions.StateOf(first).Phase == NetworkPhase.Done);
        await downloads.Store.RemoveAsync([one, two]);
        scene.Until(() => scene.Actions.StateOf(second).Phase == NetworkPhase.Idle);
        Assert.That(scene.Actions.StateOf(first).TrackId, Is.EqualTo(4242));
        Assert.That(scene.Actions.JobOf(second), Is.Null);
    }

    [AvaloniaTest]
    public async Task Download_AWaitForSpaceIsNotAQuestionAndTheTapOpensTheDownloads()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        await scene.SearchAsync();
        scene.Rig.Harness.Click(scene.Row("vid00000001")!.Button);
        scene.Until(() => scene.Row("vid00000001")!.Button.State == DownloadButtonState.Waiting);
        var job = (await downloads.Store.GetAllAsync()).Single();

        await downloads.Store.ApplyAsync(job.Id, DownloadTrigger.WaitForUser, DownloadReason.LowSpace);
        scene.Until(() => scene.Actions.StateOf(scene.Row("vid00000001")!.Card).Phase == NetworkPhase.Blocked);

        Assert.That(scene.Row("vid00000001")!.Button.State, Is.EqualTo(DownloadButtonState.Waiting), "a ring, not «?»");
    }

    [AvaloniaTest]
    public async Task Download_AWaitForTheChoiceOfACopyIsTheQuestion()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        await scene.SearchAsync();
        scene.Rig.Harness.Click(scene.Row("vid00000001")!.Button);
        scene.Until(() => scene.Row("vid00000001")!.Button.State == DownloadButtonState.Waiting);
        var job = (await downloads.Store.GetAllAsync()).Single();

        await downloads.Store.UpdateAsync(job.Id, j => j with
        {
            CandidatesJson = DownloadCandidates.Write([new DownloadCandidate("YouTubeMusic:a", "Creep", null, null, "YouTubeMusic", 239_000, "https://music.youtube.com/watch?v=a")]),
        });
        await downloads.Store.ApplyAsync(job.Id, DownloadTrigger.NeedsChoice);

        scene.Until(() => scene.Row("vid00000001")!.Button.State == DownloadButtonState.Choice);
    }

    [AvaloniaTest]
    public async Task Download_RapidChangesOfTheJobEndInTheFinalStateAndThePlayButtonUsesTheTrackOfTheJob()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        await scene.SearchAsync();
        scene.Rig.Harness.Click(scene.Row("vid00000001")!.Button);
        scene.Until(() => scene.Row("vid00000001")!.Button.State == DownloadButtonState.Waiting);
        var job = (await downloads.Store.GetAllAsync()).Single();

        // From other threads, one after the other, without the screen pumping in between.
        await Task.Run(async () =>
        {
            await downloads.Store.ApplyAsync(job.Id, DownloadTrigger.WaitForUser, DownloadReason.LowSpace);
            await downloads.Store.ApplyAsync(job.Id, DownloadTrigger.Unblock);
            await downloads.Store.ApplyAsync(job.Id, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = 4242 });
        });

        scene.Until(() => scene.Row("vid00000001")!.Button.State == DownloadButtonState.Play);
        var row = scene.Row("vid00000001")!;
        Assert.That(scene.Actions.StateOf(row.Card).TrackId, Is.EqualTo(4242));
        Assert.That(row.GetVisualDescendants().OfType<PmIcon>().Any(i => i.Text == Icons.DownloadDone && i.IsEffectivelyVisible), Is.True);
        Assert.That(AutomationProperties.GetName(row.GetVisualDescendants().OfType<ItemSurface>().Single()), Does.Contain("есть в коллекции"));
    }

    [AvaloniaTest]
    public async Task ACopyWithoutAnArtistPageOffersToFindTheArtistAndTheActionSendsOneRequest()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        scene.Source.Results = _ => [Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000) with { ArtistId = null }];
        await scene.SearchAsync();

        scene.OpenMenu("vid00000001");
        Assert.That(scene.MenuButton(OnlineSearchTexts.ToArtist), Is.Null, "there is no page to go to");
        var calls = scene.Source.Calls.Count;
        scene.Choose(OnlineSearchTexts.FindArtist);
        scene.Until(() => scene.Source.Calls.Count == calls + 1);

        Assert.That(scene.Source.Calls.Last().Query, Is.EqualTo("Radiohead"));
    }

    [AvaloniaTest]
    public async Task ATrackThatIsInTheCollectionIsMarkedAndItsButtonPlaysIt()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads, library =>
        {
            var path = library.Lib("Radiohead", "Pablo Honey", "02 Creep.mp3");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, 3]);
            var tags = new TagSnapshot { Title = "Creep", Artists = ["Radiohead"], AlbumArtist = "Radiohead", Album = "Pablo Honey", TrackNumber = 2, DurationMs = 239_000 };
            Task.Run(() => library.IndexAsync(path, tags)).GetAwaiter().GetResult();
        });
        scene.Source.Results = _ =>
        [
            Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000),
            Raws.Track("vid00000002", "Creep (Live)", "Radiohead", durationMs: 727_000),
        ];
        await scene.SearchAsync();
        scene.Until(() => scene.Row("vid00000002") is not null);

        var row = scene.Row("vid00000001")!;
        var missing = scene.Row("vid00000002")!;
        var icon = row.GetVisualDescendants().OfType<PmIcon>().Single(i => i.Text == Icons.DownloadDone);
        var bounds = scene.Rig.Harness.BoundsInWindow(icon);
        Rect Duration(NetworkTrackRow track) => scene.Rig.Harness.BoundsInWindow(
            track.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "TrackDuration"));

        Assert.That(row.Card.Owned.State, Is.EqualTo(OwnedState.Yes));
        Assert.That(row.Button.State, Is.EqualTo(DownloadButtonState.Play));
        Assert.That(missing.Card.Owned.State, Is.EqualTo(OwnedState.No));
        Assert.That(missing.GetVisualDescendants().OfType<PmIcon>().Any(i => i.Text == Icons.DownloadDone && i.IsEffectivelyVisible), Is.False);
        Assert.That(row.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "есть"), Is.False);
        Assert.That(icon.IsEffectivelyVisible, Is.True);
        Assert.That(icon.FontSize, Is.EqualTo(20));
        Assert.That(bounds.Center.Y, Is.EqualTo(Duration(row).Center.Y).Within(2));
        Assert.That(bounds.Right, Is.LessThanOrEqualTo(Duration(row).Left));
        Assert.That(Duration(row).Right, Is.EqualTo(Duration(missing).Right).Within(2));
        Assert.That(AutomationProperties.GetName(row.GetVisualDescendants().OfType<ItemSurface>().Single()), Does.Contain("есть в коллекции"));
    }

    [AvaloniaTest]
    public async Task Preview_FromTheMenuShowsTheWaitAndStartsThePreviewWithoutTouchingTheQueue()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        await scene.SearchAsync();
        scene.Rig.Harness.StartAlbum();
        var calls = scene.Rig.Harness.Playback.Calls.ToList();

        scene.OpenMenu("vid00000001");
        scene.Choose(OnlineSearchTexts.Preview);
        scene.Until(() => scene.PreviewCalls.Count == 1);

        Assert.That(scene.PreviewCalls, Is.EqualTo(new[] { "Start:YouTubeMusic:vid00000001" }));
        Assert.That(scene.Rig.Harness.Playback.Calls, Is.EqualTo(calls));
    }

    [AvaloniaTest]
    public async Task ADownloadLeadsToItsRowFromTheMessageAndFromItsButtonAndBackToTheSameResults()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        scene.Source.Results = _ => [.. Enumerable.Range(1, 30).Select(i => Raws.Track($"vid{i:00000000}", "Song " + i, "Radiohead", durationMs: 200_000 + i * 5_000))];
        await scene.Rig.Model.SetQueryAsync("radiohead", SearchInput.Pasted);
        await scene.Rig.Model.SubmitAsync();
        await scene.Rig.Model.SelectChipAsync(SearchChip.Tracks);
        scene.Until(() => scene.Rig.Model.Online is { Searching: false } && scene.Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Count() > 5);
        var harness = scene.Rig.Harness;
        var search = scene.Rig.View;
        search.Scroller.Offset = new(0, 300);
        harness.Pump();
        var offset = search.Scroller.Offset;
        Assert.That(offset.Y, Is.EqualTo(300));
        var row = scene.Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Skip(2).First();

        harness.Click(row.Button);
        scene.Until(() => harness.Snackbars.Current is not null);
        var message = harness.Snackbars.Current!;
        Assert.That((message.Text, message.ActionLabel), Is.EqualTo((OnlineSearchTexts.DownloadStarted, OnlineSearchTexts.Open)));
        var job = scene.Actions.JobOf(row.Card)!.Id;
        harness.Snackbars.Activate(message);
        CheckDownloads();

        // The button of a download that runs or waits leads to the same place.
        Assert.That(row.Button.State, Is.EqualTo(DownloadButtonState.Waiting));
        harness.Click(row.Button);
        CheckDownloads();

        void CheckDownloads()
        {
            harness.View.FinishTransitions();
            harness.Pump();
            var stack = harness.Shell.SelectedTab.Stack;
            Assert.That(harness.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
            Assert.That(stack.Top.Target, Is.EqualTo(new DownloadsRef(DownloadSegment.Downloads, job)));
            Assert.That(stack.Pages, Has.Count.EqualTo(2));
            harness.View.HandleBack();
            harness.View.FinishTransitions();
            harness.Pump();
            Assert.That(scene.Rig.View, Is.SameAs(search));
            Assert.That(search.Scroller.Offset, Is.EqualTo(offset));
        }
    }

    [AvaloniaTest]
    public async Task Wishlist_FromTheMenuAddsTheCopyAndTheSnackbarOffersToOpenTheList()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        await scene.SearchAsync();

        scene.OpenMenu("vid00000001");
        scene.Choose(OnlineSearchTexts.AddToWishlist);
        scene.Until(() => scene.Rig.Harness.Snackbars.Current is not null);

        Assert.That((await scene.Wishlist.ListAsync()).Single().SourceId, Is.EqualTo("vid00000001"));
        Assert.That(scene.Rig.Harness.Snackbars.Current!.Text, Is.EqualTo(OnlineSearchTexts.AddedToWishlist));
        Assert.That(scene.Rig.Harness.Snackbars.Current.ActionLabel, Is.EqualTo(OnlineSearchTexts.Open));

        scene.Rig.Harness.Snackbars.Activate(scene.Rig.Harness.Snackbars.Current);
        Assert.That(scene.Rig.Harness.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new DownloadsRef(DownloadSegment.Wishlist)));
        Assert.That(scene.Rig.Harness.Downloads!.Segment, Is.EqualTo(DownloadSegment.Wishlist));
    }

    [AvaloniaTest]
    public async Task TheArtistRowOpensTheArtistPageOfTheNetwork()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        await scene.SearchAsync();
        var row = scene.Rig.View.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b)?.Contains("Radiohead", StringComparison.Ordinal) == true && b.Name != "NetworkTrackOpen" && b.Name != "DownloadButton");

        try
        {
            scene.Rig.Harness.Click(row);
        }
        catch (Exception)
        {
            // The test shell has no route for the page; the host still got the request.
        }

        var opened = scene.Rig.Host.Opened.OfType<NetworkArtistRef>().Single();
        Assert.That((opened.BrowseId, opened.Name, opened.Thumbnail), Is.EqualTo(
            ("UCradiohead", "Radiohead", "https://yt3.googleusercontent.com/UCradiohead=w120-h120-l90-rj")));
        Assert.That(opened.ArtistPlaceholder, Is.EqualTo(scene.Rig.Model.Online!.Artists.Single().Placeholder));
    }

    [AvaloniaTest]
    public async Task TheSoundCloudCopyOpensTheUploadersAccountByItsName()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        var copy = SoundCloud("track-downloadable.json");
        scene.Source.Results = _ => [copy];
        await scene.Rig.Model.SubmitAsyncWith("archangel");
        scene.Until(() => scene.Row(copy.Id) is not null);
        scene.OpenMenu(copy.Id);
        scene.Choose(OnlineSearchTexts.ToAccount);
        scene.Until(() => scene.Rig.Host.Opened.OfType<SoundCloudAccountRef>().Any());

        var opened = scene.Rig.Host.Opened.OfType<SoundCloudAccountRef>().Single();
        Assert.That(opened.Name, Is.EqualTo("Burial Uk"));
        Assert.That(opened.AccountId, Is.EqualTo(copy.ArtistId));
        Assert.That(opened.ArtistPlaceholder,
            Is.EqualTo(ArtworkPlaceholders.ForArtist(opened.Name, source: copy.Source, sourceId: copy.ArtistId)));
    }

    private static FakeSource Soulseek(params RawResult[] results) => new()
    {
        Id = "Soulseek", DisplayName = "Soulseek", CanPreview = false, Results = _ => results,
    };

    private static RawResult SoulseekCreep(double officiality = 0.5) =>
        new(RawKind.Track, "Soulseek", "peer|Creep.mp3", "", [], null, 239_000, officiality)
        {
            FilePath = @"Music\Radiohead\Pablo Honey\02 - Creep.mp3", Format = new AudioFormat("mp3", 320), SizeBytes = 9_600_000,
            Peer = new PeerState(true, 0, 800), FullTags = true,
        };

    private static async Task SearchUntilAsync(Scene scene, Func<bool> ready)
    {
        await scene.Rig.Model.SetQueryAsync("radiohead creep", SearchInput.Pasted);
        await scene.Rig.Model.SubmitAsync();
        scene.Until(ready);
    }

    [AvaloniaTest]
    public async Task ADayLongRecordingShowsTotalHoursOnTheRowAndInBothCopyLines()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        scene.Source.Results = _ => [Raws.Track("vid00000001", "Live", "Radiohead", durationMs: 86_400_000)];
        await scene.SearchAsync();
        var row = scene.Row("vid00000001")!;
        var length = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "TrackDuration");
        Assert.Multiple(() =>
        {
            Assert.That(length.Text, Is.EqualTo("24:00:00"));
            Assert.That(OnlineSearchTexts.CopyLine(row.Card.Primary), Does.Contain("24:00:00"));
            Assert.That(OnlineSearchTexts.CopyFacts(row.Card.Primary), Does.Contain("24:00:00"));
        });
    }

    [AvaloniaTest]
    public async Task ReopeningTheMenuAfterImportHidesDownloadAndWishlist()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads);
        await scene.SearchAsync();
        scene.OpenMenu("vid00000001");
        scene.Choose(OnlineSearchTexts.Download);
        scene.Until(() => scene.Row("vid00000001")!.Button.State == DownloadButtonState.Waiting);
        var job = (await downloads.Store.GetAllAsync()).Single();
        await downloads.Store.ApplyAsync(job.Id, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = 4242 });
        scene.Until(() => scene.Row("vid00000001")!.Button.State == DownloadButtonState.Play);

        scene.OpenMenu("vid00000001");
        scene.Until(() => scene.MenuButton(OnlineSearchTexts.Preview) is not null);
        Assert.That(scene.MenuButton(OnlineSearchTexts.Download), Is.Null);
        Assert.That(scene.MenuButton(OnlineSearchTexts.AddToWishlist), Is.Null);
    }

    [AvaloniaTest]
    public async Task OtherCopiesShowSourceFormatSizeDurationAndTheSlotOfThePeer()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads, extra: Soulseek(SoulseekCreep()));
        await SearchUntilAsync(scene, () => scene.Rig.Model.Online is { Searching: false } && scene.Row("vid00000001") is not null);
        var card = scene.Row("vid00000001")!.Card;
        var file = card.Alternatives.Single(c => c.Raw.Source == "Soulseek");

        scene.OpenMenu("vid00000001");
        scene.Choose($"{OnlineSearchTexts.OtherCopiesTitle} (2)");
        scene.Until(() => scene.Rig.Harness.Window.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "CopyOption" && b.IsEffectivelyVisible));
        var options = scene.Rig.Harness.Window.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "CopyOption" && b.IsEffectivelyVisible).ToList();
        var facts = OnlineSearchTexts.CopyFacts(file);

        Assert.That(facts, Does.StartWith("Soulseek · MP3 320 · "));
        Assert.That(facts, Does.Contain("3:59"));
        Assert.That(facts, Does.EndWith(OnlineSearchTexts.FreeSlot));
        Assert.That(facts, Does.Contain(PocketMusic.Core.Text.TextFormat.Size(9_600_000)));
        Assert.That(options.Select(AutomationProperties.GetName), Has.Some.EndsWith(". " + facts));
        Assert.That(options.All(o => o.HorizontalAlignment == Avalonia.Layout.HorizontalAlignment.Stretch), Is.True, "the whole row is pressed");
    }

    [AvaloniaTest]
    public async Task FragmentOfACardOfSoulseekPlaysItsCopyOfYouTubeMusic()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads, extra: Soulseek(SoulseekCreep()));
        scene.Source.Results = _ => [Raws.Track("vid00000003", "Creep", "Radiohead", durationMs: 239_000, officiality: 0.2)];
        await SearchUntilAsync(scene, () => scene.Rig.Model.Online is { Searching: false, HasCards: true } && scene.Row("peer|Creep.mp3") is not null);

        scene.OpenMenu("peer|Creep.mp3");
        scene.Choose(OnlineSearchTexts.Preview);
        scene.Until(() => scene.PreviewCalls.Count == 1);

        Assert.That(scene.PreviewCalls, Is.EqualTo(new[] { "Start:YouTubeMusic:vid00000003" }));
    }

    [AvaloniaTest]
    public async Task CardWithoutACopyThatHasAFragmentOffersNoFragment()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await using var scene = new Scene(downloads, extra: Soulseek(SoulseekCreep()));
        scene.Source.Results = _ => [];
        await SearchUntilAsync(scene, () => scene.Rig.Model.Online is { Searching: false, HasCards: true } && scene.Row("peer|Creep.mp3") is not null);

        scene.OpenMenu("peer|Creep.mp3");
        scene.Until(() => scene.MenuButton(OnlineSearchTexts.AddToWishlist) is not null);

        Assert.That(scene.MenuButton(OnlineSearchTexts.Preview), Is.Null);
        Assert.That(scene.MenuButton(OnlineSearchTexts.Download), Is.Null, "the app has no downloader of Soulseek yet");
    }
}
