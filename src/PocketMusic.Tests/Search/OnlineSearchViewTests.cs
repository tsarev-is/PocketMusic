using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;
using Avalonia;
using PocketMusic.Core.Search;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.Sources.Soulseek;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The mode «Найти и скачать»: when a request is sent, what the screen shows, and that the collection mode never goes to the network.
/// </summary>
public sealed class OnlineSearchViewTests
{
    private static readonly TimeSpan Pause = SearchViewModel.TypingPause;

    private sealed class Setup : IAsyncDisposable
    {
        public Setup(Action<FakeSource>? configure = null, bool connected = true, bool online = true, string? mode = "FindAndDownload", Func<TempLibraryHandle, SearchSessionStore>? session = null, FakeSource? extra = null)
        {
            Source = new FakeSource();
            configure?.Invoke(Source);
            Network = new FakeNetwork { IsConnected = connected };
            Settings = new MemorySettings();
            if (mode is not null)
                Settings.Set(SearchViewModel.ModeKey, mode);
            Rig = SearchRig.Start(golden: false, online: online ? library => OnlineRig.Create(library, extra is null ? [Source] : [Source, extra], Network) : null, settings: Settings,
                session: session is null ? null : library => session(new TempLibraryHandle(library)));
        }

        public FakeSource Source { get; }

        public FakeNetwork Network { get; }

        public MemorySettings Settings { get; }

        public SearchRig Rig { get; }

        public SearchViewModel Model => Rig.Model;

        public SearchView View => Rig.View;

        public Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock => Rig.Harness.Playback.Clock;

        public long JournalRows => Rig.Harness.Library.Count("SELECT count(*) FROM outbound_log");

        public async Task TypeAsync(string text, SearchInput input = SearchInput.Typed)
        {
            await Model.SetQueryAsync(text, input);
        }

        public void WaitPause() => Clock.Advance(Pause);

        public void Until(Func<bool> condition)
        {
            ShellHarness.PumpUntil(condition);
            Rig.Harness.Pump();
            Assert.That(condition(), Is.True);
        }

        public T? Find<T>(string name) where T : Control => View.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name && c.IsEffectivelyVisible);

        public bool HasSource(string state) => View.GetVisualDescendants().OfType<Control>().Any(c => c.Name == "OnlineSourceItem" &&
            AutomationProperties.GetName(c)?.StartsWith(state, StringComparison.Ordinal) == true);

        public bool HasText(string text) => View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text);

        public ValueTask DisposeAsync() => Rig.Harness.DisposeAsync();
    }

    private sealed record TempLibraryHandle(PocketMusic.Tests.Library.TempLibrary Library);

    private static IReadOnlyList<RawResult> Found(string query) =>
    [
        Raws.Artist("UCradiohead", "Radiohead"),
        Raws.Album("MPREb_okcomputer", "OK Computer", "Radiohead"),
        Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000),
        Raws.Track("vid00000002", "Creep (Live)", "Radiohead", durationMs: 250_000),
    ];

    // Triggers

    [AvaloniaTest]
    public async Task EditingInTheCollectionDropsOnlineResultsWithoutSendingAnotherRequest()
    {
        await using var s = new Setup(src => src.Results = Found);
        await s.Model.SubmitAsyncWith("radiohead");
        Assert.That(s.Model.Online!.HasCards, Is.True);

        await s.Model.SelectModeAsync(SearchMode.Collection);
        await s.TypeAsync("portishead");
        await s.Model.SelectModeAsync(SearchMode.FindAndDownload);

        Assert.That(s.Model.OnlineState, Is.EqualTo(OnlineScreenState.Hint));
        Assert.That(s.Model.Online, Is.Null);
        Assert.That(s.Source.Calls, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task ADelayedAnswerDuringTheTypingPauseCannotBeShownOrSavedWithTheNewText()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var s = new Setup(src => { src.Gate = gate; src.Results = Found; },
            session: handle => new(handle.Library.Writer, handle.Library.Time));
        var search = s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Source.Calls.Count > 0);
        var typing = s.TypeAsync("portishead");
        gate.SetResult();
        await search;
        s.Model.SaveSession();
        var library = s.Rig.Harness.Library;
        s.Until(() => library.Count("SELECT count(*) FROM search_session WHERE query='portishead'") == 1);
        Assert.That((await new SearchSessionStore(library.Writer, library.Time).LoadAsync())!.Results, Is.Null);
        Assert.That(s.Model.Online, Is.Null);
        s.WaitPause();
        await typing;
        Assert.That(s.Model.Online!.Query, Is.EqualTo("portishead"));
    }

    [AvaloniaTest]
    public async Task SwitchingModesSettlesAnInterruptedSearchAndKeepsItsCards()
    {
        var slow = new FakeSource { Id = "Other", DisplayName = "Other", Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var s = new Setup(src => src.Results = Found, extra: slow);
        var search = s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Model.Online is { Searching: true, HasCards: true });
        await s.Model.SelectModeAsync(SearchMode.Collection);
        slow.Gate.SetResult();
        await search;
        await s.Model.SelectModeAsync(SearchMode.FindAndDownload);

        Assert.That(s.Model.Online, Is.Not.Null);
        Assert.That(s.Model.Online!.Searching, Is.False);
        Assert.That(s.Model.Online.HasCards, Is.True);
        Assert.That(s.Source.Calls, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task RestoringAMismatchedSessionKeepsOnlyTheField()
    {
        await using var original = new Setup(src => src.Results = Found);
        await original.Model.SubmitAsyncWith("radiohead");
        var library = original.Rig.Harness.Library;
        var store = new SearchSessionStore(library.Writer, library.Time);
        await store.SaveAsync(new("portishead", "Tracks", 360, original.Model.Online));

        await using var reopened = new Setup(session: _ => store);
        reopened.Until(() => reopened.Model.Query == "portishead");
        Assert.That(reopened.Model.Online, Is.Null);
        Assert.That(reopened.Source.Calls, Is.Empty);
    }

    [AvaloniaTest]
    public async Task Typing_SendsOneRequestWhenTheTypingStopsForHalfASecond()
    {
        await using var s = new Setup(src => src.Results = Found);

        var typing = s.TypeAsync("portishead");
        s.Clock.Advance(Pause / 2);
        Assert.That(s.Source.Calls, Is.Empty, "not yet");
        s.Clock.Advance(Pause);
        await typing;

        Assert.That(s.Source.Calls, Is.EqualTo(new[] { ("portishead", OutboundOperation.SourceSearch) }));
    }

    [AvaloniaTest]
    public async Task Typing_EachKeyRestartsThePause()
    {
        await using var s = new Setup();

        var first = s.TypeAsync("portis");
        s.Clock.Advance(Pause - TimeSpan.FromMilliseconds(100));
        var second = s.TypeAsync("portish");
        s.Clock.Advance(Pause - TimeSpan.FromMilliseconds(100));
        Assert.That(s.Source.Calls, Is.Empty);
        s.Clock.Advance(TimeSpan.FromMilliseconds(200));
        await Task.WhenAll(first, second);

        Assert.That(s.Source.Calls.Select(c => c.Query), Is.EqualTo(new[] { "portish" }));
    }

    [AvaloniaTest]
    public async Task ATextShorterThanThreeCharactersSendsNothingAndShowsTheHint()
    {
        await using var s = new Setup();

        await s.TypeAsync("ab");
        s.WaitPause();
        s.Rig.Harness.Pump();

        Assert.That(s.Source.Calls, Is.Empty);
        Assert.That(s.Model.OnlineState, Is.EqualTo(OnlineScreenState.Hint));
        Assert.That(s.HasText(OnlineSearchTexts.Hint), Is.True);
    }

    [AvaloniaTest]
    public async Task ATextTypedForTheCollectionIsOfferedInTheOtherModeAndSentOnlyByATouch()
    {
        await using var s = new Setup(src => src.Results = Found, mode: null);
        await s.TypeAsync(" radiohead ");

        await s.Model.SelectModeAsync(SearchMode.FindAndDownload);
        s.Clock.Advance(TimeSpan.FromSeconds(10));
        s.Rig.Harness.Pump();
        Assert.That(s.Source.Calls, Is.Empty);
        Assert.That(s.HasText(OnlineSearchTexts.Hint), Is.False, "the text is long enough already");

        var find = s.Find<EmptyState>("OnlineHint")!.GetVisualDescendants().OfType<Button>().Single();
        Assert.That(find.Content, Is.EqualTo("Найти „radiohead“"));
        s.Rig.Harness.Tap(find);
        s.Until(() => s.Model.OnlineState == OnlineScreenState.Results);
        Assert.That(s.Source.Calls, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task APastedTextSendsNothingUntilFindIsPressed()
    {
        await using var s = new Setup(src => src.Results = Found);

        await s.TypeAsync("portishead glory box", SearchInput.Pasted);
        s.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(s.Source.Calls, Is.Empty);

        await s.Model.SubmitAsync();

        Assert.That(s.Source.Calls, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task AVoiceResultSendsNothingUntilFindIsPressed()
    {
        await using var s = new Setup(src => src.Results = Found);
        s.Rig.Speech.Outcome = new SpeechOutcome(SpeechResult.Recognized, "Земфира");

        await s.Model.ListenAsync();
        s.Clock.Advance(TimeSpan.FromSeconds(10));

        Assert.That(s.Model.Query, Is.EqualTo("Земфира"));
        Assert.That(s.Source.Calls, Is.Empty);

        await s.Model.SubmitAsync();
        Assert.That(s.Source.Calls.Select(c => c.Query), Is.EquivalentTo(new[] { "Земфира", PocketMusic.Core.Search.Text.TranslitKey.Romanize("Земфира") }),
            "one search: the text and its Latin spelling");
    }

    [AvaloniaTest]
    public async Task OpeningTheScreenOrComingBackSendsNothing()
    {
        await using var s = new Setup();
        await Task.Delay(50);
        s.Rig.Harness.Pump();

        Assert.That(s.Source.Calls, Is.Empty);
        Assert.That(s.JournalRows, Is.Zero);
    }

    [AvaloniaTest]
    public async Task TheFindButtonOfTheKeyboardSendsAtOnceWithoutThePause()
    {
        await using var s = new Setup(src => src.Results = Found);

        await s.TypeAsync("ab");
        await s.TypeAsync("abc", SearchInput.Pasted);
        await s.Model.SubmitAsync();

        Assert.That(s.Source.Calls.Select(c => c.Query), Is.EqualTo(new[] { "abc" }));
    }

    [AvaloniaTest]
    public async Task TheTextOfTheFieldIsNotWrittenBackWhileTyping()
    {
        await using var s = new Setup(src => src.Results = Found);
        var seen = new List<string?>();
        s.View.Field.Box.TextChanged += (_, _) => seen.Add(s.View.Field.Box.Text);

        s.View.Field.Box.Text = "portis";
        s.Rig.Harness.Pump();
        s.Clock.Advance(Pause);
        s.Until(() => s.Source.Calls.Count == 1);
        s.View.Field.Box.Text = "portishead ";
        s.Rig.Harness.Pump();

        Assert.That(s.View.Field.Box.Text, Is.EqualTo("portishead "), "the trailing space survives");
        Assert.That(seen, Is.EqualTo(new[] { "portis", "portishead " }));
    }

    [AvaloniaTest]
    public async Task SoulseekShowsCollectionStatusAndGroupsTracksByPeerFolder()
    {
        var first = SoulseekFixture.Hit(path: @"Music\Artist\Album\01. First.mp3");
        var second = SoulseekFixture.Hit(path: @"Music\Artist\Album\02. Second.mp3");
        var other = SoulseekFixture.Hit("other", path: @"Music\Artist\Album\03. Third.mp3");
        RawResult Result(SoulseekHit hit, string title, long? duration) =>
            new(RawKind.Track, SourceIds.Soulseek, SoulseekReference.Id(hit), title, ["Artist"], "Album", duration, 0.5)
            {
                AlbumId = SoulseekReference.Id(hit with { File = new(SoulseekPaths.ReleaseFolder(hit.File.Path), 0) }),
                Soulseek = new(hit, true),
            };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var soulseek = new FakeSource
        {
            Id = SourceIds.Soulseek, DisplayName = SourceIds.Soulseek, Gate = gate,
            Results = _ => [Result(first, "First", null), Result(second, "Second", 60_000), Result(other, "Third", 60_000)],
        };
        await using var s = new Setup(extra: soulseek);
        await s.TypeAsync("artist", SearchInput.Pasted);
        var searching = s.Model.SubmitAsync();
        s.Until(() => s.HasSource("Soulseek · Ищем ещё"));
        gate.SetResult();
        await searching;
        s.Rig.Harness.Pump();

        var groups = s.View.GetVisualDescendants().OfType<SettingsRow>().Where(row => row.Name == "SoulseekFolderGroup").ToArray();
        Assert.That(groups, Has.Length.EqualTo(1));
        Assert.That(groups[0].Description, Is.EqualTo("peer"));
        Assert.That(s.HasText(OnlineSearchTexts.DurationUnchecked), Is.True);
        ((Button)groups[0].FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(s.Rig.Host.Opened.OfType<SoulseekFolderRef>().Single().Hit.Peer.Name, Is.EqualTo("peer"));
    }

    // The empty collection and the modes

    [AvaloniaTest]
    public async Task FindInNetworkFromAnEmptyCollectionResultSendsExactlyOneRequest()
    {
        await using var s = new Setup(src => src.Results = Found, mode: null);
        s.View.Field.Box.Text = "zzqq nothing";
        s.Until(() => s.Model.Results?.Query == "zzqq nothing");
        Assert.That(s.Source.Calls, Is.Empty);

        await s.Model.FindInNetworkAsync();

        Assert.That(s.Model.Mode, Is.EqualTo(SearchMode.FindAndDownload));
        Assert.That(s.Source.Calls, Is.EqualTo(new[] { ("zzqq nothing", OutboundOperation.SourceSearch) }));
        Assert.That(s.Model.Query, Is.EqualTo("zzqq nothing"));
    }

    [AvaloniaTest]
    public async Task TheCollectionModeNeverReachesTheNetwork()
    {
        await using var s = new Setup(src => src.Results = Found, mode: null);

        await s.TypeAsync("portishead");
        s.Clock.Advance(TimeSpan.FromSeconds(5));
        await s.Model.SubmitAsync();
        await s.TypeAsync("https://example.com/x", SearchInput.Pasted);
        await s.Model.SelectChipAsync(PocketMusic.Core.Search.SearchChip.Albums);

        Assert.That(s.Model.Mode, Is.EqualTo(SearchMode.Collection));
        Assert.That(s.Source.Calls, Is.Empty);
        Assert.That(s.JournalRows, Is.Zero, "no row in the outbound journal");
    }

    [AvaloniaTest]
    public async Task TheModeIsRememberedAndComesBack()
    {
        await using var s = new Setup(mode: null);

        await s.Model.SelectModeAsync(SearchMode.FindAndDownload);

        Assert.That(s.Settings.Get(SearchViewModel.ModeKey), Is.EqualTo("FindAndDownload"));
        await s.Model.SelectModeAsync(SearchMode.Collection);
        Assert.That(s.Settings.Get(SearchViewModel.ModeKey), Is.EqualTo("Collection"));

        await using var again = new Setup(mode: "FindAndDownload");
        Assert.That(again.Model.Mode, Is.EqualTo(SearchMode.FindAndDownload));
    }

    [AvaloniaTest]
    public async Task WithoutAnOnlineSearchTheScreenIsTheOldOneAndHasNoModeBar()
    {
        await using var s = new Setup(online: false);

        Assert.That(s.Model.OnlineAvailable, Is.False);
        Assert.That(s.Find<Control>("SearchModes"), Is.Null);
    }

    [AvaloniaTest]
    public async Task TheModeBarOffersBothModes()
    {
        await using var s = new Setup(mode: null);

        Assert.That(s.Find<Button>("SearchModeCollection")!.Content, Is.EqualTo(OnlineSearchTexts.ModeCollection));
        Assert.That(s.Find<Button>("SearchModeNetwork")!.Content, Is.EqualTo(OnlineSearchTexts.ModeFindAndDownload));

        s.Rig.Harness.Click("SearchModeNetwork");
        s.Until(() => s.Model.Mode == SearchMode.FindAndDownload);
    }

    // No network, chips, states

    [AvaloniaTest]
    public async Task WithoutANetworkNothingIsSentAndTheCollectionStaysUsable()
    {
        await using var s = new Setup(connected: false);

        await s.TypeAsync("portishead", SearchInput.Pasted);
        await s.Model.SubmitAsync();
        s.Rig.Harness.Pump();

        Assert.That(s.Source.Calls, Is.Empty);
        Assert.That(s.Model.OnlineState, Is.EqualTo(OnlineScreenState.NoNetwork));
        Assert.That(s.HasText(OnlineSearchTexts.NoNetworkTitle), Is.True);
        await s.Model.SelectModeAsync(SearchMode.Collection);
        Assert.That(s.Model.Mode, Is.EqualTo(SearchMode.Collection));
    }

    [AvaloniaTest]
    public async Task ChipsFilterWhatIsFoundAndSendNothing()
    {
        await using var s = new Setup(src => src.Results = Found);
        await s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Model.Online is { HasCards: true });
        var calls = s.Source.Calls.Count;
        Assert.That(s.HasText(OnlineSearchTexts.Albums), Is.True);
        Assert.That(s.HasText(OnlineSearchTexts.Tracks), Is.True);

        await s.Model.SelectChipAsync(PocketMusic.Core.Search.SearchChip.Albums);
        s.Rig.Harness.Pump();

        Assert.That(s.Source.Calls, Has.Count.EqualTo(calls));
        Assert.That(s.HasText("OK Computer"), Is.True);
        Assert.That(s.View.GetVisualDescendants().OfType<Control>().Any(c => c.IsEffectivelyVisible && c.Name?.StartsWith("NetworkTrack.") == true && c.Name != "NetworkTrackOpen"), Is.False);
    }

    [AvaloniaTest]
    public async Task Results_ShowArtistsAlbumsAndTracksWithBadgesAndTheDownloadButton()
    {
        await using var s = new Setup(src => src.Results = Found);

        await s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Model.OnlineState == OnlineScreenState.Results);

        Assert.That(s.HasText("Radiohead"), Is.True);
        Assert.That(s.HasText("OK Computer"), Is.True);
        Assert.That(s.HasText("Creep"), Is.True);
        Assert.That(s.HasText("LIVE"), Is.True, "the live version carries its badge");
        Assert.That(s.View.GetVisualDescendants().OfType<Control>().Count(c => c.Name?.StartsWith("NetworkTrack.") == true && c.Name != "NetworkTrackOpen"), Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task HoldingAnOnlineAlbumOpensItsActionsWithoutOpeningThePage()
    {
        await using var s = new Setup(src => src.Results = Found);
        await s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.View.GetVisualDescendants().OfType<PocketMusic.DesignSystem.Controls.AlbumCard>().Any());
        var card = s.View.GetVisualDescendants().OfType<PocketMusic.DesignSystem.Controls.AlbumCard>().Single();
        var point = s.Rig.Harness.BoundsInWindow(card).Center;
        s.Rig.Harness.Window.MouseDown(point, MouseButton.Left);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(850));
        s.Rig.Harness.Window.MouseUp(point, MouseButton.Left);
        Assert.That(s.Rig.Harness.View.Sheets.IsOpen, Is.True);
        Assert.That(s.Rig.Host.Opened, Is.Empty);
    }

    [AvaloniaTest]
    public async Task WhileASourceIsSlowTheScreenSaysSearching()
    {
        await using var s = new Setup(src =>
        {
            src.Gate = new TaskCompletionSource();
            src.Results = Found;
        });

        var search = s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Model.OnlineState == OnlineScreenState.Searching);
        s.Source.Gate!.SetResult();
        await search;

        Assert.That(s.Model.OnlineState, Is.EqualTo(OnlineScreenState.Results));
    }

    [AvaloniaTest]
    public async Task ASearchWithoutResultsSaysNothingWasFound()
    {
        await using var s = new Setup();

        await s.Model.SubmitAsyncWith("zzqqxx");
        s.Until(() => s.Model.OnlineState == OnlineScreenState.NothingFound);

        Assert.That(s.HasText(OnlineSearchTexts.NothingFoundTitle), Is.True);
    }

    [AvaloniaTest]
    public async Task ASourceThatCannotBeReachedSaysSoAndOffersARetry()
    {
        await using var s = new Setup(src => src.Failure = SourceFailure.Unreachable);

        await s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Model.OnlineState == OnlineScreenState.Unreachable);

        Assert.That(s.HasText(OnlineSearchTexts.Unreachable), Is.True);
        s.Source.Failure = null;
        s.Source.Results = Found;
        var retry = s.View.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && b.Content as string == OnlineSearchTexts.Retry);
        retry.Command!.Execute(retry.CommandParameter);
        s.Until(() => s.Model.OnlineState == OnlineScreenState.Results);
        Assert.That(s.Source.Calls, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task ASourceThatIsSwitchedOffAndOneThatAnsweredBadlyHaveTheirOwnWords()
    {
        await using var off = new Setup(src => src.Failure = SourceFailure.Disabled);
        await off.Model.SubmitAsyncWith("radiohead");
        off.Until(() => off.Model.OnlineState == OnlineScreenState.Disabled);
        Assert.That(off.HasText(OnlineSearchTexts.Disabled), Is.True);

        await using var broken = new Setup(src => src.Failure = SourceFailure.Broken);
        await broken.Model.SubmitAsyncWith("radiohead");
        broken.Until(() => broken.Model.OnlineState == OnlineScreenState.Broken);
        Assert.That(broken.HasText(OnlineSearchTexts.Broken), Is.True);
    }

    [AvaloniaTest]
    public async Task OnlySoundCloudOnAndFailing_NamesSoundCloudNotYouTube()
    {
        var soundCloud = new FakeSource { Id = "SoundCloud", DisplayName = "SoundCloud", Failure = SourceFailure.Blocked };
        await using var s = new Setup(src => src.IsEnabled = false, extra: soundCloud);

        await s.Model.SubmitAsyncWith("burial");
        s.Until(() => s.Model.OnlineState == OnlineScreenState.Unreachable);

        Assert.That(s.HasText("SoundCloud недоступен из текущей сети"), Is.True);
        Assert.That(s.HasText("SoundCloud · недоступен из текущей сети"), Is.True, "the line of the source from the snapshot");
        Assert.That(s.View.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? ""),
            Has.None.Contains("YouTube Music"), "the source that is switched off is not named");
    }

    [AvaloniaTest]
    public async Task OnlySoundCloudOnAndSwitchedOffMeanwhile_SaysThatSoundCloudIsOff()
    {
        var soundCloud = new FakeSource { Id = "SoundCloud", DisplayName = "SoundCloud", Failure = SourceFailure.Disabled };
        await using var s = new Setup(src => src.IsEnabled = false, extra: soundCloud);

        await s.Model.SubmitAsyncWith("burial");
        s.Until(() => s.Model.OnlineState == OnlineScreenState.Disabled);

        Assert.That(s.HasText("SoundCloud выключен в настройках"), Is.True);
        Assert.That(s.HasText(OnlineSearchTexts.Disabled), Is.False);
    }

    [AvaloniaTest]
    public async Task NothingFoundAnywhere_SaysSoForEverySource()
    {
        var soundCloud = new FakeSource { Id = "SoundCloud", DisplayName = "SoundCloud" };
        await using var s = new Setup(extra: soundCloud);

        await s.Model.SubmitAsyncWith("zzqqxx");
        s.Until(() => s.Model.OnlineState == OnlineScreenState.NothingFound);

        Assert.That(s.HasText(OnlineSearchTexts.NothingFoundTitle), Is.True);
        Assert.That(s.HasText("YouTube Music · ничего не найдено"), Is.True);
        Assert.That(s.HasText("SoundCloud · ничего не найдено"), Is.True);
    }

    [AvaloniaTest]
    public async Task BandcampAndYouTubeFailuresShareAHeadingAndInsetSourceDetails()
    {
        var bandcamp = new FakeSource { Id = SourceIds.Bandcamp, DisplayName = SourceIds.Bandcamp, Failure = SourceFailure.Unreachable };
        await using var s = new Setup(src => src.Failure = SourceFailure.Unreachable, extra: bandcamp);
        await s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Model.OnlineState == OnlineScreenState.Unreachable);
        var status = s.Find<WrapPanel>("OnlineSourceStatus")!;
        var detail = s.View.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == OnlineSearchTexts.BandcampUnreachable);
        Assert.Multiple(() =>
        {
            Assert.That(s.HasText(OnlineSearchTexts.SourcesDidNotRespond), Is.True);
            Assert.That(s.HasText(OnlineSearchTexts.Unreachable), Is.False);
            Assert.That(s.HasSource("Bandcamp · не ответил"), Is.True);
            Assert.That(status.Margin.Left, Is.EqualTo(16));
            Assert.That(detail.Margin.Left, Is.EqualTo(16));
        });
    }

    [AvaloniaTest]
    public async Task TheSameAlbumAndArtistOfTwoSourcesAreOneCardThatNamesBothAndLabelsStaySeparate()
    {
        var bandcamp = new FakeSource
        {
            Id = SourceIds.Bandcamp, DisplayName = SourceIds.Bandcamp,
            Results = _ =>
            [
                Raws.Album("11", "OK Computer", "Radiohead") with { Source = SourceIds.Bandcamp },
                Raws.Artist("12", "Radiohead") with { Source = SourceIds.Bandcamp },
                Raws.Artist("13", "Example Label") with { Source = SourceIds.Bandcamp, IsLabel = true },
            ],
        };
        await using var s = new Setup(src => src.Results = Found, extra: bandcamp);
        await s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Model.Online?.Sources.All(source => source.Status == SourceStatus.Done) == true);
        var tile = s.View.GetVisualDescendants().OfType<PocketMusic.DesignSystem.Controls.AlbumCard>().Single();
        Assert.That(AutomationProperties.GetName(tile), Is.EqualTo(SearchTexts.SpeakAlbum("OK Computer", "Radiohead") + ", YouTube Music; Bandcamp"));
        Assert.That(tile.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == SourceIds.Bandcamp), Is.True);

        await s.Model.SelectChipAsync(PocketMusic.Core.Search.SearchChip.Artists);
        s.Rig.Harness.Pump();
        var names = s.View.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible)
            .Select(AutomationProperties.GetName).ToArray();
        Assert.That(names, Does.Contain(SearchTexts.SpeakArtist("Radiohead") + ", YouTube Music, Bandcamp"));
        Assert.That(names.Count(n => n?.StartsWith(SearchTexts.SpeakArtist("Radiohead"), StringComparison.Ordinal) == true), Is.EqualTo(1));
        Assert.That(names, Does.Contain("Лейбл Example Label, Bandcamp"));
    }

    // Saved state

    [AvaloniaTest]
    public async Task AfterTheProcessWasKilledTheSavedResultsReturnWithoutARequest()
    {
        PocketMusic.Tests.Library.TempLibrary? library = null;
        var seeded = false;
        await using var s = new Setup(session: handle =>
        {
            library = handle.Library;
            var store = new SearchSessionStore(handle.Library.Writer, handle.Library.Time);
            if (!seeded)
            {
                seeded = true;
                var builder = new OnlineResultsBuilder(1, "portishead");
                builder.Add(Raws.Track("vid00000001", "Glory Box", "Portishead"));
                Task.Run(() => store.SaveAsync(new SearchSession("portishead", "All", 0, builder.Publish()))).GetAwaiter().GetResult();
            }

            return store;
        });

        s.Until(() => s.Model.Query == "portishead");

        Assert.That(s.Source.Calls, Is.Empty, "restoring is not a trigger");
        Assert.That(s.Model.Online!.Tracks.Single().Primary.Title, Is.EqualTo("Glory Box"));
        Assert.That(s.View.Field.Box.Text, Is.EqualTo("portishead"));
        Assert.That(s.JournalRows, Is.Zero);
    }

    [AvaloniaTest]
    public async Task TheArtistActionSwitchesTheModeAndSendsOneRequest()
    {
        await using var s = new Setup(src => src.Results = Found, mode: null);

        await s.Model.FindArtistAsync("Radiohead");

        Assert.That(s.Model.Mode, Is.EqualTo(SearchMode.FindAndDownload));
        Assert.That(s.Model.Query, Is.EqualTo("Radiohead"));
        Assert.That(s.Source.Calls, Has.Count.EqualTo(1));
    }

    // Review fixes

    [AvaloniaTest]
    public async Task APasteThatIsSlowDoesNotSwallowWhatWasTypedWhileItWaited()
    {
        await using var s = new Setup(src => src.Results = Found);
        var clipboard = new TaskCompletionSource<string?>();
        s.View.Field.ClipboardReader = () => clipboard.Task;

        var paste = s.View.Field.PasteAsync();
        s.View.Field.Box.Text = "ab";
        s.Until(() => s.Model.Query == "ab");
        s.View.Field.Box.CaretIndex = 2;
        clipboard.SetResult(" portishead");
        await paste;
        s.Rig.Harness.Pump();

        Assert.That(s.View.Field.Box.Text, Is.EqualTo("ab portishead"), "the text of the box at the end of the wait, the paste at the caret");
        Assert.That(s.Model.Query, Is.EqualTo("ab portishead"));
        s.WaitPause();
        s.Rig.Harness.Pump();
        Assert.That(s.Source.Calls, Is.Empty, "a pasted text is sent only by «Найти»");
    }

    [AvaloniaTest]
    public async Task ATypedPauseThatEndsAfterTheModeChangedSendsNothing()
    {
        await using var s = new Setup(src => src.Results = Found);

        var typing = s.TypeAsync("portishead");
        s.Clock.Advance(Pause / 2);
        await s.Model.SelectModeAsync(SearchMode.Collection);
        s.Clock.Advance(Pause * 2);
        await typing;

        Assert.That(s.Source.Calls, Is.Empty);
    }

    [AvaloniaTest]
    public async Task TheEmptyCollectionOffersTheNetworkAndTheButtonSendsExactlyOneRequest()
    {
        await using var s = new Setup(src => src.Results = Found, mode: "Collection");

        await s.Model.SubmitAsyncWith("zzqqxx");
        s.Until(() => s.Find<Button>("FindInNetwork") is not null);
        Assert.That(s.Source.Calls, Is.Empty, "the collection mode does not touch the network");
        var button = s.Find<Button>("FindInNetwork")!;
        Assert.That(button.Content, Is.EqualTo(OnlineSearchTexts.FindInNetwork("zzqqxx")));
        s.Rig.Harness.Click(button);
        s.Until(() => s.Source.Calls.Count == 1);

        Assert.That(s.Model.Mode, Is.EqualTo(SearchMode.FindAndDownload));
        Assert.That(s.Source.Calls.Select(c => c.Query), Is.EqualTo(new[] { "zzqqxx" }));
    }

    [AvaloniaTest]
    public async Task ThePartialResultsQueryAndScrollSurviveTheKillOfTheProcessWithoutARequest()
    {
        PocketMusic.Tests.Library.TempLibrary? library = null;
        await using var first = new Setup(src =>
        {
            src.Partial = [Raws.Track("vid00000001", "Glory Box", "Portishead")];
            src.Failure = SourceFailure.Unreachable;
        }, session: handle =>
        {
            library = handle.Library;
            return new SearchSessionStore(handle.Library.Writer, handle.Library.Time);
        });
        await first.Model.SubmitAsyncWith("portishead");
        first.Until(() => first.Model.Online is { HasCards: true });
        first.Model.ScrollOffset = 120;
        first.Clock.Advance(TimeSpan.FromSeconds(2));
        first.Rig.Harness.Pump();
        first.Until(() => library!.Count("SELECT count(*) FROM search_session WHERE scroll = 120") == 1);

        await using var second = new Setup(session: handle => new SearchSessionStore(library!.Writer, library.Time));
        second.Until(() => second.Model.Query == "portishead" && second.Model.Online is not null);

        Assert.That(second.Model.Online!.Tracks.Single().Primary.Title, Is.EqualTo("Glory Box"), "the cards of the partial answer");
        // The headless list is too short to scroll, so the view clamps the offset of its own control; the saved row keeps the position.
        Assert.That((await new SearchSessionStore(library!.Writer, library.Time).LoadAsync())!.Scroll, Is.EqualTo(120));
        Assert.That(second.Source.Calls, Is.Empty, "restoring is not a trigger");
    }

    [AvaloniaTest]
    public async Task TheRowOnTheScreenSurvivesTheKillOfTheProcessInALongListOfUnevenRows()
    {
        PocketMusic.Tests.Library.TempLibrary? library = null;
        await using var first = new Setup(src => src.Results = _ => Enumerable.Range(1, 400).Select(i =>
            Raws.Track($"vid{i:D8}", "Song " + i, "Portishead", durationMs: 100_000 + i * 7_000) with { Format = i % 3 == 0 ? new AudioFormat("opus", 160) : null }).ToList(), session: handle =>
        {
            library = handle.Library;
            return new SearchSessionStore(handle.Library.Writer, handle.Library.Time);
        });
        await first.Model.SubmitAsyncWith("portishead");
        await first.Model.SelectChipAsync(SearchChip.Tracks);
        first.Until(() => first.View.GetVisualDescendants().OfType<WindowedRows>().SingleOrDefault()?.Rows.Count > 300);
        for (var offset = 800; offset <= 12_000; offset += 800)
        {
            first.View.Scroller.Offset = new Vector(0, offset);
            first.Rig.Harness.Pump();
        }

        (string Title, double Top) Shown(Setup s) => s.View.GetVisualDescendants().OfType<NetworkTrackRow>()
            .Select(row => (row.Card.Primary.Title, Top: row.TranslatePoint(default, s.View.Scroller)?.Y ?? -1)).Where(row => row.Top > -1).MinBy(row => row.Top);
        var shown = Shown(first);
        first.Model.SaveSession();
        first.Until(() => library!.Count("SELECT count(*) FROM search_session WHERE results_json LIKE '%\"anchor\"%'") == 1);

        await using var second = new Setup(session: handle => new SearchSessionStore(library!.Writer, library.Time));
        second.Until(() => second.View.GetVisualDescendants().OfType<NetworkTrackRow>().Any() && second.View.Scroller.Offset.Y > 1000);
        second.Rig.Harness.Pump();

        var restored = Shown(second);
        Assert.That(restored.Title, Is.EqualTo(shown.Title));
        Assert.That(restored.Top, Is.EqualTo(shown.Top).Within(2));
    }

    [AvaloniaTest]
    public async Task AnUnsentPastedQuerySurvivesTheKillOfTheProcessAndStillWaitsForFind()
    {
        PocketMusic.Tests.Library.TempLibrary? library = null;
        await using var first = new Setup(session: handle =>
        {
            library = handle.Library;
            return new SearchSessionStore(handle.Library.Writer, handle.Library.Time);
        });
        await first.Model.SetQueryAsync("portishead", SearchInput.Pasted);
        first.Until(() => library!.Count("SELECT count(*) FROM search_session WHERE query = 'portishead'") == 1);

        await using var second = new Setup(session: handle => new SearchSessionStore(library!.Writer, library.Time));
        second.Until(() => second.Model.Query == "portishead");
        second.WaitPause();
        second.Rig.Harness.Pump();

        Assert.That(second.Source.Calls, Is.Empty);
        Assert.That(second.Model.Online, Is.Null);
    }

    [AvaloniaTest]
    public async Task AFailureAfterPartialResultsKeepsTheCardsAndSaysThatTheSourceDidNotAnswerInFull()
    {
        await using var s = new Setup(src =>
        {
            src.Partial = [Raws.Track("vid00000001", "Glory Box", "Portishead")];
            src.Failure = SourceFailure.Unreachable;
        });

        await s.Model.SubmitAsyncWith("portishead");
        s.Until(() => s.Find<Control>("OnlineSource") is not null);

        Assert.That(s.Model.Online!.Tracks, Has.Count.EqualTo(1));
        Assert.That(s.HasText("Glory Box"), Is.True);
    }

    [AvaloniaTest]
    public async Task ARowSurvivesALaterSnapshotAsTheSameControl()
    {
        var second = new FakeSource { Id = "Other", DisplayName = "Other", Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Results = _ => [Raws.Album("MPREb_x", "Album", "Portishead")] };
        await using var s = new Setup(src => src.Results = _ => [Raws.Track("vid00000001", "Glory Box", "Portishead")], extra: second);

        var search = s.Model.SubmitAsyncWith("portishead");
        s.Until(() => s.View.GetVisualDescendants().OfType<NetworkTrackRow>().Any(r => r.IsEffectivelyVisible));
        var row = s.View.GetVisualDescendants().OfType<NetworkTrackRow>().First(r => r.IsEffectivelyVisible);

        second.Gate!.SetResult();
        await search;
        s.Until(() => s.Model.Online!.Albums.Count == 1 && s.HasText("Album"));

        Assert.That(s.View.GetVisualDescendants().OfType<NetworkTrackRow>().First(r => r.IsEffectivelyVisible), Is.SameAs(row),
            "the row that the owner may be touching is not rebuilt");
    }

    [AvaloniaTest]
    public async Task TheCardSaysWhereTheCopyIsFromHowSureItIsAndThatThereAreOtherCopies()
    {
        await using var s = new Setup(src => src.Results = _ =>
        [
            Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000),
            Raws.Track("vid00000003", "Creep", "Radiohead", durationMs: 239_000, officiality: 0.2),
        ]);

        await s.Model.SubmitAsyncWith("creep");
        s.Until(() => s.View.GetVisualDescendants().OfType<NetworkTrackRow>().Any(r => r.IsEffectivelyVisible));
        var open = s.View.GetVisualDescendants().OfType<Button>().First(b => b.Name == "NetworkTrackOpen");
        var spoken = AutomationProperties.GetName(open);

        Assert.That(spoken, Does.Contain("YouTube Music"));
        Assert.That(spoken, Does.Contain(OnlineSearchTexts.Official));
        Assert.That(spoken, Does.Contain(OnlineSearchTexts.CopiesCaption(1)));
        Assert.That(s.HasText(OnlineSearchTexts.CopiesCaption(1)), Is.True);
    }
}

internal static class OnlineViewModelExtensions
{
    /// <summary>
    /// Puts the text into the field as a typed text would, and presses «Найти».
    /// </summary>
    public static async Task SubmitAsyncWith(this SearchViewModel model, string text)
    {
        await model.SetQueryAsync(text, SearchInput.Pasted);
        await model.SubmitAsync();
    }
}
