using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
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
            IPreviewStreamResolver? resolver = null, ISourceLinkLauncher? browser = null)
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
            var services = new ServiceCollection();
            if (browser is not null)
                services.AddSingleton(browser);
            _actionServices = services.BuildServiceProvider();
            Settings = new MemorySettings();
            Settings.Set(SearchViewModel.ModeKey, "FindAndDownload");
            // Set below, once the shell exists.
            Rig = SearchRig.Start(golden: false, arrange: arrange, online: library => OnlineRig.Create(library, Source), settings: Settings,
                network: h =>
                {
                    Preview = new PreviewController(h.Playback, _previewPlayback, resolver ?? new Resolver(), NullLogger<PreviewController>.Instance);
                    Wishlist = new WishlistStore(h.Library.Writer, h.Library.Time);
                    return Actions = new NetworkSearchActions(downloads.Coordinator, Preview, Wishlist, OnlineRig.Create(h.Library, Source), h.Snackbars,
                        _actionServices, h.Library.Time);
                });
            // The sheets of the screen take the snackbars from the services of the app.
            _snackbarServices = new ServiceCollection().AddSingleton(Rig.Harness.Snackbars).BuildServiceProvider();
            App.Services = new Layered(_snackbarServices, _previousServices);
        }

        public DownloadHarness Downloads { get; }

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

        public Button? MenuButton(string label) => Rig.Harness.Window.GetVisualDescendants().OfType<Button>()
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
        public void Open(Uri address) => Opened.Add(address);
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
        Assert.That(scene.Actions.StateOf(scene.Row("vid00000001")!.Card).TrackId, Is.EqualTo(4242));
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
        await scene.SearchAsync();

        var row = scene.Row("vid00000001")!;

        Assert.That(row.Card.Owned.State, Is.EqualTo(OwnedState.Yes));
        Assert.That(row.Button.State, Is.EqualTo(DownloadButtonState.Play));
        Assert.That(scene.Rig.View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == OnlineSearchTexts.Owned), Is.True);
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

        Assert.That(scene.Rig.Host.Opened.OfType<NetworkArtistRef>().Single(), Is.EqualTo(new NetworkArtistRef(
            "UCradiohead", "Radiohead", "https://yt3.googleusercontent.com/UCradiohead=w120-h120-l90-rj")));
    }
}
