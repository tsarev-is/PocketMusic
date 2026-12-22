using Avalonia;
using Avalonia.Styling;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.Links;
using PocketMusic.Downloads;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

public sealed class MusicLinkViewTests
{
    private const string Track = "https://open.spotify.com/track/abc";
    private const string Album = "https://music.apple.com/gb/album/ok-computer/1";

    private sealed class Resolver : IMusicLinkResolver
    {
        public int Calls;
        public bool Fail;
        public bool Throw;
        public TaskCompletionSource? Hold;
        public CancellationToken LastToken;

        public async Task<LinkResolution> ResolveAsync(MusicLink link, CancellationToken token)
        {
            LastToken = token;
            Interlocked.Increment(ref Calls);
            if (Hold is not null)
                await Hold.Task.WaitAsync(token);
            if (Throw)
                throw new InvalidOperationException("Journal unavailable");
            return new(link, Fail ? null : link.Kind switch
            {
                MusicLinkKind.Album => new(link.Service, link.Kind, "Radiohead", "OK Computer", TrackCount: 12),
                MusicLinkKind.Artist => new(link.Service, link.Kind, "Кино", "Кино"),
                _ => new(link.Service, link.Kind, "Radiohead", "Creep", DurationMs: 200000),
            });
        }
    }

    private sealed class Screen : IAsyncDisposable
    {
        internal readonly Resolver Resolver = new();
        internal readonly FakeNetwork Network = new();
        internal readonly FakeSource Source = new()
        {
            Results = _ => [Raws.Track("k", "Creep (Karaoke)", "Radiohead"), Raws.Track("b", "Creep", "Radiohead")],
        };
        internal readonly SearchRig Rig;
        internal SearchSessionStore Store = null!;
        internal SearchViewModel Model => Rig.Model;
        internal ShellHarness Shell => Rig.Harness;
        internal Button? Card => Rig.View.GetVisualDescendants().OfType<Button>().FirstOrDefault(c => c.Name == "MusicLinkCard");
        internal string? Label => Card is { } card ? AutomationProperties.GetName(card) : null;

        internal Screen(double scale = 1, SearchSessionStore? store = null, bool online = true, FakeArtwork? artwork = null, ThemeVariant? theme = null)
        {
            var settings = new MemorySettings();
            if (online)
                settings.Set(SearchViewModel.ModeKey, nameof(SearchMode.FindAndDownload));
            Rig = SearchRig.Start(golden: false, scale: scale, online: library => OnlineRig.Create(library, Source, Network, artwork: artwork),
                settings: settings, resolver: Resolver, session: library => Store = store ?? new(library.Writer, library.Time), theme: theme);
            Shell.Navigator.Pages.Register<NetworkAlbumRef>(album => album, _ => new Border());
            Shell.Navigator.Pages.Register<NetworkArtistRef>(artist => artist, _ => new Border());
        }

        internal void Wait(Func<bool> condition)
        {
            ShellHarness.PumpUntil(condition);
            Shell.Pump();
            Assert.That(condition(), Is.True);
        }

        public ValueTask DisposeAsync() => Shell.DisposeAsync();
    }

    internal static async Task CheckResolvedAlbumContrast(ThemeVariant theme, Action<ShellHarness, Visual, string[]> check)
    {
        await using var screen = new Screen(theme: theme);
        await screen.Model.SetQueryAsync(Album, SearchInput.Pasted);
        screen.Wait(() => screen.Label?.Contains("Radiohead · OK Computer", StringComparison.Ordinal) == true);
        check(screen.Shell, screen.Card!, ["Apple Music · альбом", "Radiohead · OK Computer"]);
    }

    [AvaloniaTest]
    public async Task PasteReadsOnlyTheDescriptionAndRestoresTheAccessibleCardAtDoubleScale()
    {
        await using var first = new Screen(2);
        await first.Model.SetQueryAsync("https://www.deezer.com/track/3135556", SearchInput.Pasted);
        first.Wait(() => first.Label?.Contains("Radiohead · Creep") == true);
        Assert.That(first.Label, Is.EqualTo("Deezer · трек, Radiohead · Creep, Найти"));
        Assert.That(first.Card!.Bounds.Width, Is.LessThanOrEqualTo(first.Rig.View.Bounds.Width));
        Assert.That(first.Card.GetVisualDescendants().OfType<TextBlock>().All(text => text.Bounds.Width <= first.Card.Bounds.Width));
        Assert.That(first.Resolver.Calls, Is.EqualTo(1));
        Assert.That(first.Source.Calls, Is.Empty);
        first.Wait(() => first.Shell.Library.Count("SELECT count(*) FROM search_session WHERE results_json LIKE '%Creep%'") == 1);

        await using var restored = new Screen(store: first.Store);
        restored.Wait(() => restored.Label == first.Label);
        restored.Shell.Playback.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.That(restored.Resolver.Calls, Is.Zero);
        Assert.That(restored.Source.Calls, Is.Empty);
        restored.Shell.Click(restored.Card!);
        restored.Wait(() => restored.Model.Online is { Searching: false, HasCards: true });
        Assert.That(restored.Resolver.Calls, Is.Zero);
        Assert.That(restored.Source.Calls.Single(), Is.EqualTo(("Radiohead Creep", OutboundOperation.SourceSearch)));
        Assert.That(restored.Rig.View.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text == "Совпадает со ссылкой"), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task PastingAnAppleTrackMovesToNetworkModeWithoutSearching()
    {
        await using var screen = new Screen(online: false);
        await screen.Model.SetQueryAsync(Album + "?i=42", SearchInput.Pasted);
        screen.Wait(() => screen.Label == "Apple Music · трек, Radiohead · Creep, Найти");
        Assert.That(screen.Model.InOnline, Is.True);
        Assert.That(screen.Resolver.Calls, Is.EqualTo(1));
        Assert.That(screen.Source.Calls, Is.Empty);
        Assert.That(screen.Rig.View.GetVisualDescendants().Any(v => v is Button { Name: "DownloadLink" }), Is.False);
    }

    [AvaloniaTest]
    public async Task ManualEntryWaitsForACardPress()
    {
        await using var screen = new Screen();
        var edits = Enumerable.Range(1, Track.Length).Select(i => screen.Model.SetQueryAsync(Track[..i])).ToList();
        screen.Shell.Playback.Clock.Advance(TimeSpan.FromSeconds(2));
        await Task.WhenAll(edits);
        screen.Wait(() => screen.Card is not null);
        Assert.That(screen.Resolver.Calls, Is.Zero);
        Assert.That(screen.Source.Calls, Is.Empty);
        screen.Shell.Click(screen.Card!);
        screen.Wait(() => screen.Model.Online is { HasCards: true });
        Assert.That(screen.Resolver.Calls, Is.EqualTo(1));
        Assert.That(screen.Source.Calls.Single().Query, Is.EqualTo("Radiohead Creep"));
    }

    [AvaloniaTest]
    public async Task MixedShareOpensSearchAndQueuesOnlyTheOrdinaryLink()
    {
        await using var screen = new Screen(online: false);
        await using var downloads = await DownloadHarness.CreateAsync();
        screen.Shell.Shell.SelectTab(TabId.Library);
        using var services = new ServiceCollection().AddSingleton(screen.Shell.Shell).BuildServiceProvider();
        var intake = new LinkIntake(downloads.Coordinator, screen.Shell.Snackbars, services);
        screen.Resolver.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await intake.ReceiveAsync($"{Track} https://soundcloud.com/artist/song {Album}");
        screen.Wait(() => screen.Shell.Shell.SelectedTab.Id == TabId.Search);
        screen.Wait(() => screen.Label?.Contains("Читаем ссылку") == true);
        Assert.That(screen.Model.InOnline, Is.True);
        Assert.That(screen.Shell.Snackbars.Current?.Text, Does.Contain("1"));
        Assert.That((await downloads.Store.GetAllAsync()).Single().Source, Is.EqualTo("SoundCloud"));
        screen.Resolver.Hold.SetResult();
        screen.Wait(() => screen.Model.Online is { HasCards: true });
        Assert.That(screen.Label, Does.Contain("Spotify · трек"));
        Assert.That(screen.Model.Query, Is.EqualTo("Radiohead Creep"));
        Assert.That(screen.Resolver.Calls, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task OfflineShareWaitsForRetryAndFallbackWaitsForFind()
    {
        await using var screen = new Screen();
        screen.Network.IsConnected = false;
        await screen.Model.ShareMusicLinkAsync(MusicLinks.Parse(Track)!, Track);
        screen.Wait(() => screen.Label?.Contains("Нет сети. Проверьте подключение и нажмите «Повторить»") == true);
        Assert.That(screen.Resolver.Calls, Is.Zero);
        Assert.That(screen.Card!.IsEnabled, Is.True);
        screen.Network.IsConnected = true;
        screen.Shell.Click(screen.Card);
        screen.Wait(() => screen.Source.Calls.Count == 1);
        screen.Resolver.Fail = true;
        const string url = "https://music.yandex.ru/album/2/track/3";
        await screen.Model.ShareMusicLinkAsync(MusicLinks.Parse(url)!, "Кино - Группа крови " + url);
        screen.Wait(() => screen.Label?.Contains("Не удалось прочитать ссылку Яндекс Музыки. Ищем по тексту ссылки") == true);
        Assert.That(screen.Model.Query, Is.EqualTo("Кино - Группа крови"));
        Assert.That(screen.Source.Calls, Has.Count.EqualTo(1));
        screen.Shell.Click(screen.Card!);
        screen.Wait(() => screen.Source.Calls.Count > 1);
        Assert.That(screen.Source.Calls[1].Query, Is.EqualTo("Кино - Группа крови"));
    }

    [AvaloniaTest]
    public async Task NoTextGivesRetryAndUnsupportedPagesNeverSend()
    {
        await using var screen = new Screen();
        screen.Resolver.Fail = true;
        await screen.Model.SetQueryAsync(Track, SearchInput.Pasted);
        screen.Wait(() => screen.Label?.EndsWith("Повторить", StringComparison.Ordinal) == true);
        await screen.Model.SetQueryAsync("https://open.spotify.com/playlist/abc", SearchInput.Pasted);
        screen.Wait(() => screen.Label?.Contains("Плейлисты Spotify по ссылке не переносятся") == true);
        await screen.Model.SubmitAsync();
        await screen.Model.SetQueryAsync("https://open.spotify.com/episode/abc", SearchInput.Pasted);
        screen.Wait(() => screen.Label?.Contains("По этой ссылке нет трека, альбома или исполнителя") == true);
        Assert.That(screen.Resolver.Calls, Is.EqualTo(1));
        Assert.That(screen.Source.Calls, Is.Empty);
    }

    [AvaloniaTest]
    public async Task AlbumOpensOverResultsAndAMismatchKeepsTheSearchVisible()
    {
        await using var screen = new Screen();
        screen.Source.Results = _ => [Raws.Album("MPREb_a", "OK Computer", "Radiohead") with { TrackCount = 13 }];
        await screen.Model.SetQueryAsync(Album, SearchInput.Pasted);
        screen.Wait(() => screen.Label?.Contains("Открыть альбом") == true);
        Assert.That(screen.Source.Calls, Is.Empty);
        screen.Shell.Click(screen.Card!);
        screen.Wait(() => screen.Shell.Shell.SelectedTab.Stack.Top.ViewModel is NetworkAlbumRef);
        Assert.That(screen.Rig.Host.Opened.Single(), Is.TypeOf<NetworkAlbumRef>());
        screen.Shell.Shell.HandleBack();
        screen.Shell.View.FinishTransitions();
        Assert.That(screen.Model.Online?.Albums.Single().Raw.Id, Is.EqualTo("MPREb_a"));
        screen.Source.Results = _ => [Raws.Album("MPREb_b", "OK Computer", "Radiohead") with { TrackCount = 18 }];
        await screen.Model.ShareMusicLinkAsync(MusicLinks.Parse(Album)!, Album);
        screen.Wait(() => screen.Label?.Contains("Точного совпадения нет. Выберите альбом в выдаче") == true);
        Assert.That(screen.Rig.Host.Opened, Has.Count.EqualTo(1));
        Assert.That(screen.Model.Online?.HasCards, Is.True);
    }

    [AvaloniaTest]
    public async Task ASearchThatBreaksOff_KeepsItsCardsAndSaysSoBesideRetry([Values] bool cancelledInside)
    {
        await using var screen = new Screen();
        screen.Source.Results = _ => [Raws.Album("MPREb_a", "OK Computer", "Radiohead")];
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        screen.Source.AfterResults = later.Task;
        // A time limit inside the app ends with a cancellation too, though nobody cancelled this search.
        screen.Rig.Host.EditionFailure = cancelledInside ? new TaskCanceledException() : new InvalidOperationException("The database is closed.");

        await screen.Model.ShareMusicLinkAsync(MusicLinks.Parse(Album)!, Album);

        Assert.That(screen.Model.Online!.Searching, Is.False);
        Assert.That(screen.Model.Online.Sources.Single().Status, Is.EqualTo(SourceStatus.Done), "the source is not to blame");
        Assert.That(screen.Model.Online.HasCards, Is.True, "what was found stays");
        screen.Wait(() => Text(screen, "OnlineInterruptedText") == "Поиск прервался");
        Assert.That(screen.Rig.View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "OK Computer"), Is.True);

        later.SetResult();
        screen.Rig.Host.EditionFailure = null;
        var asked = screen.Source.Calls.Count;
        screen.Shell.Tap(screen.Rig.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "OnlineInterruptedRetry"));
        screen.Wait(() => screen.Source.Calls.Count > asked && screen.Model.Online is { Searching: false, Interrupted: false, HasCards: true });
        Assert.That(Text(screen, "OnlineInterruptedText"), Is.Null);
    }

    [AvaloniaTest]
    public async Task ALinkedAlbumThatFailsAfterEverySourceAnswered_IsAnInterruptedSearchToo()
    {
        await using var screen = new Screen();
        screen.Source.Results = _ => [Raws.Album("MPREb_a", "OK Computer", "Radiohead")];
        screen.Rig.Host.EditionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        screen.Rig.Host.EditionFailure = new InvalidOperationException("The database is closed.");

        var run = screen.Model.ShareMusicLinkAsync(MusicLinks.Parse(Album)!, Album);
        screen.Wait(() => screen.Rig.Host.EditionToken != default);
        Assert.That(screen.Model.Online, Has.Property("Searching").False.And.Property("HasCards").True, "the last answer is on the screen");
        screen.Rig.Host.EditionGate.SetResult();
        ShellHarness.PumpUntil(() => run.IsCompleted);

        screen.Wait(() => Text(screen, "OnlineInterruptedText") == "Поиск прервался");
        Assert.That(screen.Model.Online!.HasCards, Is.True, "what was found stays");
        Assert.That(screen.Rig.View.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "OnlineInterruptedRetry" && b.IsEffectivelyVisible), Is.True);
        SearchSession? saved = null;
        screen.Wait(() => (saved = screen.Store.LoadAsync().GetAwaiter().GetResult())?.Results is { Interrupted: true });
        Assert.That(saved!.Results!.HasCards, Is.True, "the session of the last answer does not replace the interrupted one");
    }

    [AvaloniaTest]
    public async Task ASearchThatBreaksOffBeforeAnythingWasFound_SaysSoAndCanBeRepeated()
    {
        await using var screen = new Screen();
        screen.Source.Broken = new InvalidOperationException("test");
        await screen.Model.SetQueryAsync("radiohead creep", SearchInput.Pasted);
        await screen.Model.SubmitAsync();

        screen.Wait(() => screen.Model.OnlineState == OnlineScreenState.Interrupted);
        var notice = screen.Rig.View.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "OnlineInterrupted");
        Assert.That(notice.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Поиск прервался"));
        Assert.That(screen.Model.Online!.Sources, Is.Empty, "a source that said nothing is not named as failed");

        screen.Source.Broken = null;
        screen.Shell.Tap(notice.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible));
        screen.Wait(() => screen.Model.Online is { Searching: false, HasCards: true });
    }

    private static string? Text(Screen screen, string name) =>
        screen.Rig.View.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Name == name && t.IsEffectivelyVisible)?.Text;

    [AvaloniaTest]
    public async Task AnAlbumWithoutACountUsesItsTracklistAndPassesItToThePage()
    {
        await using var screen = new Screen();
        screen.Source.Results = _ => [Raws.Album("MPREb_a", "OK Computer", "Radiohead")];
        screen.Rig.Host.Edition = new("a", "a", "OK Computer", "Radiohead", null, null, true,
            Enumerable.Range(1, 12).Select(i => new Core.Acquisition.Discography.DiscographyTrack(i, 1, i, "Track", null)).ToList());
        var run = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        screen.Source.BeforeAnswer = (intent, _) =>
        {
            run.TrySetResult(intent.RunId);
            return Task.CompletedTask;
        };
        await screen.Model.ShareMusicLinkAsync(MusicLinks.Parse(Album)!, Album);
        var page = screen.Rig.Host.Opened.OfType<NetworkAlbumRef>().Single();
        Assert.That(page.Prepared, Is.SameAs(screen.Rig.Host.Edition));
        // Neither the tracklist read nor the page the link opened by itself is an artist catalog the owner opened.
        var search = await run.Task;
        Assert.That((screen.Rig.Host.EditionIntent?.Operation, screen.Rig.Host.EditionIntent?.RunId),
            Is.EqualTo(((OutboundOperation?)OutboundOperation.SourceSearch, (Guid?)search)));
        Assert.That((page.LinkSearch?.Operation, page.LinkSearch?.RunId), Is.EqualTo(((OutboundOperation?)OutboundOperation.SourceSearch, (Guid?)search)));
        Assert.That(OutboundIntent.ArtistDiscography.Operation, Is.EqualTo(OutboundOperation.ArtistCatalog), "the scope ends with the read");
    }

    [AvaloniaTest]
    public async Task ArtistOpensByNameOrByChannelWithoutAQueryToSources()
    {
        await using var screen = new Screen();
        await screen.Model.SetQueryAsync("https://music.yandex.ru/artist/123", SearchInput.Pasted);
        screen.Wait(() => screen.Label?.Contains("Открыть исполнителя") == true);
        screen.Shell.Click(screen.Card!);
        screen.Wait(() => screen.Rig.Host.Opened.Count == 1);
        Assert.That(screen.Rig.Host.Opened.Single(), Is.EqualTo(new NetworkArtistRef(null, "Кино")));
        screen.Shell.Shell.HandleBack();
        screen.Shell.View.FinishTransitions();
        const string channel = "https://music.youtube.com/channel/UCabc";
        await screen.Model.ShareMusicLinkAsync(MusicLinks.Parse(channel)!, channel);
        Assert.That(screen.Rig.Host.Opened.Last(), Is.EqualTo(new NetworkArtistRef("UCabc", "")));
        screen.Shell.Shell.HandleBack();
        screen.Shell.View.FinishTransitions();
        screen.Wait(() => screen.Label?.Contains("Исполнитель YouTube Music") == true);
        Assert.That(screen.Model.Query, Is.EqualTo("Исполнитель YouTube Music"));
        Assert.That(screen.Label, Does.Not.Contain("UCabc"));
        await screen.Model.SetQueryAsync(channel, SearchInput.Pasted);
        Assert.That(screen.Model.Query, Does.Not.Contain("UCabc"));
        Assert.That(screen.Resolver.Calls, Is.EqualTo(1));
        Assert.That(screen.Source.Calls, Is.Empty);
    }

    [AvaloniaTest]
    public async Task AHiddenTrackSearchFinishesAndShowsTheLateAnswerOnReturn()
    {
        await using var screen = new Screen();
        screen.Source.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = screen.Model.ShareMusicLinkAsync(MusicLinks.Parse(Track)!, Track);
        screen.Wait(() => screen.Source.Calls.Count > 0 && screen.Model.Online is { Searching: true });
        screen.Shell.Shell.SelectTab(TabId.Library);
        screen.Shell.View.FinishTransitions();
        screen.Source.Gate.SetResult();
        await search;
        screen.Shell.Shell.SelectTab(TabId.Search);
        screen.Shell.View.FinishTransitions();
        screen.Wait(() => screen.Model.Online is { Searching: false, HasCards: true });
        Assert.That(screen.Rig.View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Совпадает со ссылкой"));
    }

    [AvaloniaTest]
    public async Task AlbumCardsAppearBeforeTheTracklistAndLeavingCancelsOnlyTheOpening()
    {
        await using var screen = new Screen();
        screen.Rig.Host.EditionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        screen.Source.Results = _ => [Raws.Album("MPREb_a", "OK Computer", "Radiohead")];
        var search = screen.Model.ShareMusicLinkAsync(MusicLinks.Parse(Album)!, Album);
        screen.Wait(() => screen.Rig.Host.EditionToken.CanBeCanceled);
        screen.Wait(() => screen.Rig.View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "OK Computer"));
        screen.Shell.Shell.SelectTab(TabId.Library);
        screen.Shell.View.FinishTransitions();
        screen.Wait(() => screen.Rig.Host.EditionToken.IsCancellationRequested);
        await search;
        Assert.That(screen.Model.Online, Is.Not.Null);
        Assert.That(screen.Model.Online!.Searching, Is.False);
        Assert.That(screen.Model.Online.Albums, Has.Count.EqualTo(1));
        Assert.That(screen.Rig.Host.Opened, Is.Empty);
        screen.Shell.Shell.SelectTab(TabId.Search);
        screen.Shell.View.FinishTransitions();
        screen.Wait(() => screen.Label?.Contains("Открыть альбом") == true);
    }

    [AvaloniaTest]
    public async Task RestoredLinkResultsAllowOnlySavedArtworkRequests()
    {
        await using var first = new Screen();
        await first.Model.ShareMusicLinkAsync(MusicLinks.Parse(Track)!, Track);
        first.Wait(() => first.Shell.Library.Count("SELECT count(*) FROM search_session WHERE results_json LIKE '%googleusercontent%'") == 1);
        var artwork = new FakeArtwork();
        await using var restored = new Screen(store: first.Store, artwork: artwork);
        restored.Wait(() => restored.Model.Online is { HasCards: true } && restored.Model.Music is not null);
        var url = restored.Model.Online!.Tracks[0].Primary.Raw.ThumbnailUrl!;
        await restored.Model.LoadArtworkAsync(url, 72, default);
        Assert.That(artwork.Calls.Any(call => call.Url == url && call.Intent?.Operation == OutboundOperation.RestoredSearchArtwork));
        Assert.That(restored.Resolver.Calls, Is.Zero);
        Assert.That(restored.Source.Calls, Is.Empty);
    }

    [AvaloniaTest]
    public async Task UnexpectedSharedLinkFailureOffersRetry()
    {
        await using var screen = new Screen();
        await using var downloads = await DownloadHarness.CreateAsync();
        using var services = new ServiceCollection().AddSingleton(screen.Shell.Shell).BuildServiceProvider();
        screen.Resolver.Throw = true;
        await new LinkIntake(downloads.Coordinator, screen.Shell.Snackbars, services).ReceiveAsync(Track);
        screen.Wait(() => screen.Label?.EndsWith("Повторить", StringComparison.Ordinal) == true);
        Assert.That(screen.Model.Music?.Status, Is.EqualTo(MusicLinkStatus.Failed));
        screen.Resolver.Throw = false;
        screen.Shell.Click(screen.Card!);
        screen.Wait(() => screen.Model.Online is { HasCards: true });
        Assert.That(screen.Resolver.Calls, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task EditingOrLeavingCancelsTheOutstandingRead()
    {
        await using var screen = new Screen();
        screen.Resolver.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = screen.Model.SetQueryAsync(Track, SearchInput.Pasted);
        screen.Wait(() => screen.Resolver.Calls == 1);
        await screen.Model.SetQueryAsync("other", SearchInput.Pasted);
        await read;
        Assert.That(screen.Resolver.LastToken.IsCancellationRequested);
        Assert.That(screen.Model.Music, Is.Null);
        read = screen.Model.SetQueryAsync(Track, SearchInput.Pasted);
        screen.Wait(() => screen.Resolver.Calls == 2);
        screen.Shell.Shell.SelectTab(TabId.Library);
        screen.Shell.View.FinishTransitions();
        screen.Wait(() => screen.Resolver.LastToken.IsCancellationRequested);
        await read;
        Assert.That(screen.Source.Calls, Is.Empty);
    }
}
