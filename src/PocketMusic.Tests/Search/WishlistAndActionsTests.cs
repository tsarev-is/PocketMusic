using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;
using PocketMusic.DesignSystem;
using PocketMusic.Search;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The wishlist, the tables of the change and the actions of a found copy.
/// </summary>
public sealed class WishlistAndActionsTests
{
    private DownloadHarness _harness = null!;
    private SnackbarQueue _messages = null!;
    private NetworkSearchActions _actions = null!;
    private WishlistStore _wishlist = null!;
    private CoordinatorPlayback _playback = null!;
    private PreviewController _preview = null!;

    [SetUp]
    public async Task SetUp()
    {
        _harness = await DownloadHarness.CreateAsync();
        _messages = new SnackbarQueue(new FakeTimeProvider(), new DesignBehaviorTests.Timeout());
        _wishlist = new WishlistStore(_harness.Library.Writer, _harness.Library.Time);
        _playback = new CoordinatorPlayback(2);
        _preview = new PreviewController(_playback, new NoPreview(), new NoResolver(), NullLogger<PreviewController>.Instance);
        var search = OnlineRig.Create(_harness.Library, new FakeSource());
        _actions = new NetworkSearchActions(_harness.Coordinator, _preview, _wishlist, search, _messages, new ServiceCollection().BuildServiceProvider(),
            _harness.Library.Time);
    }

    [TearDown]
    public async Task TearDown()
    {
        _actions.Dispose();
        _preview.Dispose();
        _messages.Dispose();
        await _harness.DisposeAsync();
    }

    private static WishlistItem Item(string id = "vid00000001", string title = "Creep") =>
        new(0, "YouTubeMusic", id, "https://music.youtube.com/watch?v=" + id, title, "Radiohead", "Pablo Honey", 239_000, DateTimeOffset.UnixEpoch);

    [Test]
    public async Task Wishlist_AddsListsNewestFirstAndRemoves()
    {
        await _wishlist.AddAsync(Item("vid00000001", "Creep"));
        _harness.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await _wishlist.AddAsync(Item("vid00000002", "Let Down"));

        var list = await _wishlist.ListAsync();

        Assert.That(list.Select(i => i.Title), Is.EqualTo(new[] { "Let Down", "Creep" }));
        Assert.That(await _wishlist.ContainsAsync("YouTubeMusic", "vid00000001"), Is.True);
        await _wishlist.RemoveAsync(list[1].Id);
        Assert.That(await _wishlist.ContainsAsync("YouTubeMusic", "vid00000001"), Is.False);
    }

    [Test]
    public async Task Wishlist_DoesNotAddTheSameCopyTwice()
    {
        Assert.That(await _wishlist.AddAsync(Item()), Is.True);
        Assert.That(await _wishlist.AddAsync(Item()), Is.False);

        Assert.That(await _wishlist.ListAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Wishlist_RaisesChangedWhenTheListChanges()
    {
        var changes = 0;
        _wishlist.Changed += () => changes++;

        await _wishlist.AddAsync(Item());
        await _wishlist.AddAsync(Item());
        await _wishlist.RemoveAsync((await _wishlist.ListAsync())[0].Id);

        Assert.That(changes, Is.EqualTo(2), "the repeated add changes nothing");
    }

    [Test]
    public void Tables_OfThisChangeAreClassified()
    {
        Assert.That(TableClasses.Classify("external_item"), Is.EqualTo(TableClass.Open), "the wishlist is the owner's list");
        Assert.That(TableClasses.Classify("search_session"), Is.EqualTo(TableClass.Excluded));
        Assert.That(TableClasses.Classify("preview_snapshot"), Is.EqualTo(TableClass.Excluded));
        Assert.That(_harness.Library.Read(TableClasses.FindUnclassified), Is.Empty);
    }

    [Test]
    public async Task Download_EnqueuesTheCopyThatWasShownAtTheTap()
    {
        var shown = ResultNormalizer.Normalize(Raws.Track("vid0000shown", "Creep", "Radiohead", durationMs: 239_000, officiality: 0.2));
        var better = ResultNormalizer.Normalize(Raws.Track("vid000better", "Creep", "Radiohead", durationMs: 239_000, officiality: 1.0));
        var card = new TrackCard("c1", shown, [better], true, new OwnedMark(OwnedState.No));

        await _actions.DownloadAsync(card.Primary);

        var job = (await _harness.Store.GetAllAsync()).Single();
        Assert.That(job.SourceId, Is.EqualTo("vid0000shown"), "the better copy that arrived later is only offered");
        Assert.That(job.Title, Is.EqualTo("Creep"));
        Assert.That(_actions.StateOf(card).Phase, Is.EqualTo(NetworkPhase.Waiting));
        Assert.That(_messages.Current!.Text, Is.EqualTo(OnlineSearchTexts.DownloadStarted));
    }

    [Test]
    public async Task Download_OfAShownSoulseekCopyAfterAFragmentOfYouTubeMusicIsNotSentToYouTube()
    {
        var hit = Sources.Soulseek.SoulseekFixture.Hit(path: @"Music\Radiohead\Pablo Honey\02 - Creep.mp3");
        var shown = ResultNormalizer.Normalize(Core.Sources.Soulseek.SoulseekSearch.ToRaw(hit, true));
        var fragment = ResultNormalizer.Normalize(Raws.Track("vid00000003", "Creep", "Radiohead", durationMs: 239_000, officiality: 0.2));
        var card = new TrackCard("c1", shown, [fragment], true, new OwnedMark(OwnedState.No));
        Assert.That(_actions.PreviewCopyOf(card)?.Ref, Is.EqualTo(fragment.Ref), "the fragment is of YouTube Music");
        Assert.That(NetworkSearchActions.CanDownload(shown), Is.True, "a file of a peer is downloaded by Soulseek itself");

        // «Скачать» of the mini player downloads the copy the card shows (MiniPlayer_FragmentOfAnotherCopyOfTheCardNamesItsSource); this
        // harness has no Soulseek session, so the source is off and nothing goes to another downloader.
        await _actions.DownloadAsync(shown);

        Assert.That(await _harness.Store.GetAllAsync(), Is.Empty, "a copy of Soulseek never goes through the YouTube downloader");
        Assert.That(_messages.Current!.Text, Is.EqualTo(OnlineSearchTexts.SourceOff));
        var withoutPeer = ResultNormalizer.Normalize(new Core.Sources.RawResult(Core.Sources.RawKind.Track, "Soulseek", "peer|Creep.mp3", "", [], null,
            239_000, 0.5) { FilePath = @"Radiohead\Pablo Honey\02 - Creep.mp3" });
        Assert.That(NetworkSearchActions.CanDownload(withoutPeer), Is.False, "without the hit of its peer a file cannot be asked for");
        Assert.That(NetworkSearchActions.CanDownload(fragment), Is.True);
    }

    [Test]
    public async Task Download_WithTheSourceSwitchedOffEnqueuesNothingAndSaysWhy()
    {
        await _harness.Coordinator.SetYouTubeAsync(false);

        await _actions.DownloadAsync(ResultNormalizer.Normalize(Raws.Track("vid00000001", "Creep", "Radiohead")));

        Assert.That(await _harness.Store.GetAllAsync(), Is.Empty);
        Assert.That(_messages.Current!.Text, Is.EqualTo(OnlineSearchTexts.SourceOff));
    }

    [Test]
    public async Task Wishlist_FromACardRemembersTheCopyAndOffersToOpenTheList()
    {
        var copy = ResultNormalizer.Normalize(Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000));

        await _actions.AddToWishlistAsync(copy);

        var item = (await _wishlist.ListAsync()).Single();
        Assert.That((item.SourceId, item.Title, item.Artist, item.DurationMs), Is.EqualTo(("vid00000001", "Creep", "Radiohead", (long?)239_000)));
        Assert.That(_messages.Current!.Text, Is.EqualTo(OnlineSearchTexts.AddedToWishlist));
        Assert.That(_messages.Current.ActionLabel, Is.EqualTo(OnlineSearchTexts.Open));
    }

    [Test]
    public async Task Wishlist_TheSecondTapSaysItIsAlreadyThere()
    {
        var copy = ResultNormalizer.Normalize(Raws.Track("vid00000001", "Creep", "Radiohead"));

        await _actions.AddToWishlistAsync(copy);
        await _actions.AddToWishlistAsync(copy);

        Assert.That((await _wishlist.ListAsync()), Has.Count.EqualTo(1));
        Assert.That(_messages.Current!.Text, Is.EqualTo(OnlineSearchTexts.AddedToWishlist), "the first message is still on screen");
    }

    [Test]
    public void ACardOfTheCollectionIsDoneWithoutAnyJob()
    {
        var copy = ResultNormalizer.Normalize(Raws.Track("vid00000001", "Creep", "Radiohead"));
        var card = new TrackCard("c1", copy, [], false, new OwnedMark(OwnedState.Yes, TrackId: 7));

        var state = _actions.StateOf(card);

        Assert.That((state.Phase, state.TrackId), Is.EqualTo((NetworkPhase.Done, (long?)7)));
    }

    [Test]
    public void ThePreviewOfACopyIsOfferedOnlyWhenItsSourceGivesAStream()
    {
        Assert.That(_actions.CanPreview(ResultNormalizer.Normalize(Raws.Track("vid00000001", "Creep", "Radiohead"))), Is.True);
        Assert.That(_actions.CanPreview(ResultNormalizer.Normalize(Raws.Track("vid00000001", "Creep", "Radiohead") with { Source = "SoundCloud" })), Is.False);
    }

    private sealed class NoPreview : IPreviewPlayback
    {
        public Task StartPreview(PreviewItem item) => Task.CompletedTask;

        public Task ReplacePreviewStream(PreviewItem item) => Task.CompletedTask;

        public Task EndPreview(bool restore = true) => Task.CompletedTask;
    }

    private sealed class NoResolver : IPreviewStreamResolver
    {
        public Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token) => throw new InvalidOperationException();
    }
}
