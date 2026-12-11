using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
using PocketMusic.Tests.Import;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

/// <summary>
/// «Найти и скачать» over several sources: the line of the sources with every state, its sheets, one announcement of the end, «Ищем ещё»,
/// the reason of «Есть копия лучше», and the filters.
/// </summary>
public sealed class FederatedSearchViewTests
{
    private sealed class Setup : IAsyncDisposable
    {
        public Setup(params FakeSource[] sources)
            : this(null, sources)
        {
        }

        public Setup(FakeArtwork? artwork, params FakeSource[] sources)
        {
            Sources = sources;
            var settings = new MemorySettings();
            settings.Set(SearchViewModel.ModeKey, "FindAndDownload");
            Rig = SearchRig.Start(golden: false, online: library => OnlineRig.Create(library, sources, artwork: artwork), settings: settings, announcer: Announcer);
        }

        public FakeSource[] Sources { get; }

        public RecordingAnnouncer Announcer { get; } = new();

        public SearchRig Rig { get; }

        public SearchViewModel Model => Rig.Model;

        public SearchView View => Rig.View;

        public void Until(Func<bool> condition)
        {
            ShellHarness.PumpUntil(condition);
            Rig.Harness.Pump();
            Assert.That(condition(), Is.True);
        }

        public IEnumerable<T> All<T>(string name) where T : Control =>
            Rig.Harness.Window.GetVisualDescendants().OfType<T>().Where(c => c.Name == name && c.IsEffectivelyVisible);

        public T? Find<T>(string name) where T : Control => All<T>(name).FirstOrDefault();

        public bool HasText(string text) => Rig.Harness.Window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text);

        public ValueTask DisposeAsync() => Rig.Harness.DisposeAsync();
    }

    private static FakeSource Source(string id, string name, Func<string, IReadOnlyList<RawResult>>? results = null) =>
        new() { Id = id, DisplayName = name, Results = results ?? (_ => []) };

    private static RawResult File(string id, string path, AudioFormat format, PeerState? peer = null, long? size = null) =>
        new(RawKind.Track, "Soulseek", id, "", [], null, 239_000, Officiality.OfFile(true)) { FilePath = path, Format = format, Peer = peer, SizeBytes = size, FullTags = true };

    [AvaloniaTest]
    public async Task SourceLineShowsEveryStateAndSaysItInText()
    {
        var gate = new TaskCompletionSource();
        var youTube = Source("YouTubeMusic", "YouTube Music", _ => [Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000)]);
        var soundCloud = Source("SoundCloud", "SoundCloud");
        var bandcamp = Source(SourceIds.Bandcamp, SourceIds.Bandcamp);
        bandcamp.Failure = SourceFailure.Unreachable;
        var telegram = Source("Telegram", "Telegram");
        telegram.Failure = SourceFailure.SignInRequired;
        var soulseek = Source("Soulseek", "Soulseek");
        soulseek.Gate = gate;
        await using var s = new Setup(youTube, soundCloud, bandcamp, telegram, soulseek);

        var submit = s.Model.SubmitAsyncWith("creep");
        s.Until(() => s.Model.Online?.Sources.Count(x => x.Status != SourceStatus.Searching) == 4);

        var names = s.All<Control>("OnlineSourceItem").Select(AutomationProperties.GetName).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(names, Does.Contain("YouTube Music · 1"));
            Assert.That(names, Does.Contain("SoundCloud · ничего не найдено"));
            Assert.That(names, Does.Contain("Soulseek · " + OnlineSearchTexts.SearchingMore), "Soulseek collects for minutes: more may come");
            Assert.That(names.Single(n => n!.StartsWith("Bandcamp", StringComparison.Ordinal)), Does.StartWith("Bandcamp · не ответил. Bandcamp не ответил."));
            Assert.That(names.Single(n => n!.StartsWith("Telegram", StringComparison.Ordinal)), Does.StartWith("Telegram · нужен вход."));
            Assert.That(s.Find<TextBlock>("OnlineSearchingMore")?.Text, Is.EqualTo(OnlineSearchTexts.SearchingMore), "«Ищем ещё» under the results");
            Assert.That(AutomationProperties.GetLiveSetting(s.Find<WrapPanel>("OnlineSourceStatus")!), Is.Not.EqualTo(AutomationLiveSetting.Polite),
                "the line is not read on every change");
            Assert.That(s.Announcer.Messages, Is.Empty, "not yet: Soulseek still searches");
        });

        gate.SetResult();
        s.Until(() => s.Model.Online?.Searching == false);
        await submit;

        Assert.That(s.Find<TextBlock>("OnlineSearchingMore"), Is.Null);
        Assert.That(s.Announcer.Messages, Is.EqualTo(new[] { "Поиск завершён: найдено 1" }), "said once");
        s.Rig.Harness.Pump();
        Assert.That(s.Announcer.Messages, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task SourceLineIsShownBeforeTheFirstCard()
    {
        var gate = new TaskCompletionSource();
        var youTube = Source("YouTubeMusic", "YouTube Music", _ => [Raws.Track("vid00000001", "Creep", "Radiohead")]);
        youTube.Gate = gate;
        var soundCloud = Source("SoundCloud", "SoundCloud");
        var bandcamp = Source(SourceIds.Bandcamp, SourceIds.Bandcamp);
        bandcamp.Failure = SourceFailure.Unreachable;
        await using var s = new Setup(youTube, soundCloud, bandcamp);

        var submit = s.Model.SubmitAsyncWith("creep");
        s.Until(() => s.Model.Online?.Sources.Count(x => x.Status != SourceStatus.Searching) == 2);

        Assert.That(s.Model.OnlineState, Is.EqualTo(OnlineScreenState.Searching));
        var names = s.All<Control>("OnlineSourceItem").Select(AutomationProperties.GetName).ToList();
        Assert.That(names, Does.Contain("YouTube Music · ищет"));
        Assert.That(names, Does.Contain("SoundCloud · ничего не найдено"));
        Assert.That(names.Any(n => n!.StartsWith("Bandcamp · не ответил", StringComparison.Ordinal)), Is.True);
        gate.SetResult();
        s.Until(() => s.Model.Online?.Searching == false);
        await submit;
    }

    [AvaloniaTest]
    public async Task ArtistOfSoundCloudAndBandcampOpensTheCommonDiscographyNotTheAccount()
    {
        var soundCloud = Source("SoundCloud", "SoundCloud", _ =>
            [new RawResult(RawKind.Artist, "SoundCloud", "sc-atlas", "Atlas Field", ["Atlas Field"], null, null, Officiality.ArtistAccount) { ArtistId = "sc-atlas" }]);
        var bandcamp = Source(SourceIds.Bandcamp, SourceIds.Bandcamp, _ =>
            [new RawResult(RawKind.Artist, SourceIds.Bandcamp, "11", "Atlas Field", ["Atlas Field"], null, null, Officiality.Release) { ArtistId = "11" }]);
        await using var s = new Setup(soundCloud, bandcamp);

        await s.Model.SubmitAsyncWith("atlas field");
        s.Until(() => s.Model.Online is { Searching: false, Artists.Count: 1 });
        var row = s.Rig.View.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b)?.Contains("Atlas Field", StringComparison.Ordinal) == true);
        try
        {
            s.Rig.Harness.Click(row);
        }
        catch (Exception)
        {
            // The test shell has no route for the page; the host still got the request.
        }

        Assert.That(s.Rig.Host.Opened.OfType<PocketMusic.Search.SoundCloudAccountRef>(), Is.Empty);
        var opened = s.Rig.Host.Opened.OfType<NetworkArtistRef>().Single();
        Assert.That((opened.BrowseId, opened.Source), Is.EqualTo(("11", SourceIds.Bandcamp)), "whichever source answered first");
    }

    [AvaloniaTest]
    public async Task CardThatGetsANewCopyKeepsItsPlaceOnTheScreen()
    {
        var tracks = Enumerable.Range(1, 40).Select(i => Raws.Track($"vid{i:D8}", "Song " + i, "Radiohead", durationMs: 100_000 + i * 10_000)).ToList();
        var youTube = Source("YouTubeMusic", "YouTube Music", _ => tracks);
        var gate = new TaskCompletionSource();
        var late = Source("SoundCloud", "SoundCloud");
        late.Gate = gate;
        await using var s = new Setup(youTube, late);

        var submit = s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Count() >= 5);
        await s.Model.SelectChipAsync(SearchChip.Tracks);
        s.Until(() => s.Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Count() == tracks.Count);
        s.Rig.View.Scroller.Offset = new Vector(0, 900);
        s.Rig.Harness.Pump();
        var anchor = s.Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().First(r => r.TranslatePoint(default, s.Rig.View.Scroller) is { Y: >= 0 });
        var top = anchor.TranslatePoint(default, s.Rig.View.Scroller)!.Value.Y;
        var id = anchor.Card.ClusterId;

        // Another source brings a copy of that card: the row is drawn anew and stays where it was.
        late.Results = _ => [new RawResult(RawKind.Track, "SoundCloud", "sc-copy", anchor.Card.Primary.Title, ["Radiohead"], null,
            anchor.Card.Primary.Raw.DurationMs, Officiality.Reupload)];
        gate.SetResult();
        s.Until(() => s.Model.Online?.Searching == false);
        await submit;
        s.Rig.Harness.Pump();

        var again = s.Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Single(r => r.Card.ClusterId == id);
        Assert.That(again.Card.Alternatives.Select(c => c.Raw.Id), Does.Contain("sc-copy"));
        Assert.That(again.TranslatePoint(default, s.Rig.View.Scroller)!.Value.Y, Is.EqualTo(top).Within(1));
    }

    [AvaloniaTest]
    public async Task AtTheTopOfTheListLateResultsKeepTheLineOfTheSourcesInView()
    {
        var gate = new TaskCompletionSource();
        var youTube = Source("YouTubeMusic", "YouTube Music", _ =>
            [Raws.Artist("UCtoto", "Toto"), Raws.Album("MPREb_iv", "Toto IV", "Toto"), Raws.Track("vid00000001", "Africa", "Toto", durationMs: 295_000)]);
        var late = Source("SoundCloud", "SoundCloud", _ =>
        [
            new RawResult(RawKind.Artist, "SoundCloud", "sc1", "toto africa", ["toto africa"], null, null, Officiality.ArtistAccount) { ArtistId = "sc1" },
            new RawResult(RawKind.Artist, "SoundCloud", "sc2", "africa covers", ["africa covers"], null, null, Officiality.ArtistAccount) { ArtistId = "sc2" },
        ]);
        late.Gate = gate;
        await using var s = new Setup(youTube, late);

        var submit = s.Model.SubmitAsyncWith("toto africa");
        s.Until(() => s.Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Any());
        Assert.That(s.Rig.View.Scroller.Offset.Y, Is.EqualTo(0));
        gate.SetResult();
        s.Until(() => s.Model.Online?.Searching == false);
        await submit;
        s.Rig.Harness.Pump();

        var status = s.Find<Control>("OnlineSourceStatus")!;
        Assert.That(s.Rig.View.Scroller.Offset.Y, Is.EqualTo(0), "the list stays at its top");
        Assert.That(status.TranslatePoint(default, s.Rig.View.Scroller)!.Value.Y, Is.GreaterThanOrEqualTo(0), "the line of the sources is not under the chips");
    }

    [AvaloniaTest]
    public async Task TheQueryAndSectionHeadingFitAtDoubleFontScale()
    {
        var source = Source("YouTubeMusic", "YouTube Music", _ =>
            Enumerable.Range(1, 4).Select(index => Raws.Artist($"UCtoto{index}", $"Toto {index}")).ToArray());
        await using var s = new Setup(source);
        var font = new DesignControlTests.Font(2);
        Typography.Apply(s.Rig.Harness.Window.Resources, font);
        await s.Model.SubmitAsyncWith("toto");
        s.Until(() => s.Model.Online?.Searching == false && s.Model.Shown?.Artists.Count == 4);

        var title = s.View.GetVisualDescendants().OfType<TextBlock>().Single(text =>
            text.Text == OnlineSearchTexts.Artists && AutomationProperties.GetHeadingLevel(text) == 2);
        var more = s.View.GetVisualDescendants().OfType<Button>().Single(button =>
            AutomationProperties.GetName(button) == SearchTexts.ShowAllName(OnlineSearchTexts.Artists));
        Assert.Multiple(() =>
        {
            Assert.That(s.View.Field.Box.FontSize, Is.EqualTo(font.ToDip(15)));
            Assert.That(title.TextLayout.TextLines, Has.Count.EqualTo(1));
            Assert.That(title.TextLayout.TextLines.Any(line => line.HasCollapsed), Is.False);
            Assert.That(title.Bounds.Height, Is.GreaterThanOrEqualTo(title.TextLayout.Height));
            Assert.That(title.Bounds.Bottom, Is.LessThan(more.Bounds.Top));
        });
    }

    [AvaloniaTest]
    public async Task TrackCardShowsItsSourceAndIsPressedAcrossTheWholeRow()
    {
        var long1 = Raws.Track("vid00000001", "Africa", "Toto", album: "Toto IV (Expanded Edition with a very long name that does not fit at all)");
        var bandcamp = new RawResult(RawKind.Track, SourceIds.Bandcamp, "bc1", "African Rain", ["A very long name of a Bandcamp artist page"],
            "A very long album title that never fits on a phone", 240_000, Officiality.Release);
        await using var s = new Setup(Source("YouTubeMusic", "YouTube Music", _ => [long1]), Source(SourceIds.Bandcamp, SourceIds.Bandcamp, _ => [bandcamp]));
        await s.Model.SubmitAsyncWith("africa");
        s.Until(() => s.Model.Online?.Searching == false && s.Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Count() == 2);
        s.Rig.Harness.Pump();

        foreach (var row in s.Rig.View.GetVisualDescendants().OfType<NetworkTrackRow>())
        {
            var source = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "NetworkTrackSource");
            Assert.That(source.Text, Does.EndWith(row.Card.Primary.Raw.Source == SourceIds.Bandcamp ? "Bandcamp" : "YouTube Music"));
            Assert.That(source.DesiredSize.Width, Is.LessThanOrEqualTo(source.Bounds.Width + 0.5), "the source is never cut");
            var open = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NetworkTrackOpen");
            Assert.That(open.Classes, Does.Contain("row"));
            Assert.That(open.Bounds.Width, Is.EqualTo(row.Bounds.Width).Within(0.5), "the pressed row reaches under the download button");
            Assert.That(row.Bounds.Width, Is.EqualTo(s.Rig.View.Scroller.Viewport.Width).Within(0.5), "edge to edge");
        }
    }

    [AvaloniaTest]
    public async Task ArtistRowIsPressedAcrossTheWholeRow()
    {
        await using var s = new Setup(Source("YouTubeMusic", "YouTube Music", _ => [Raws.Artist("UCtoto", "Toto")]));
        await s.Model.SubmitAsyncWith("toto");
        s.Until(() => s.Model.Online?.Searching == false);
        s.Rig.Harness.Pump();

        var row = s.Rig.View.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b)?.Contains("Toto", StringComparison.Ordinal) == true);
        Assert.That(row.Classes, Does.Contain("row"));
        Assert.That(row.Bounds.Width, Is.EqualTo(s.Rig.View.Scroller.Viewport.Width).Within(0.5), "edge to edge");
    }

    [AvaloniaTest]
    public async Task SourceThatNeedsASignInLeadsToSignIn()
    {
        var telegram = Source("Telegram", "Telegram");
        telegram.Failure = SourceFailure.SignInRequired;
        await using var s = new Setup(Source("YouTubeMusic", "YouTube Music", _ => [Raws.Track("vid00000001", "Creep", "Radiohead")]), telegram);
        await s.Model.SubmitAsyncWith("creep");
        s.Until(() => s.Model.Online?.Searching == false);

        var item = s.All<Button>("OnlineSourceItem").Single();
        Assert.That(item.HorizontalContentAlignment, Is.EqualTo(Avalonia.Layout.HorizontalAlignment.Left));
        s.Rig.Harness.Click(item);
        s.Until(() => s.Find<Button>("OnlineSourceSignIn") is not null);
        var signIn = s.Find<Button>("OnlineSourceSignIn")!;

        Assert.That(AutomationProperties.GetName(signIn), Is.EqualTo("Войти"));
        Assert.That(s.Find<TextBlock>("OnlineSourceReason")!.Text, Does.Contain("Telegram"));
        s.Rig.Harness.Click(signIn);
        s.Rig.Harness.Pump();
        Assert.That(s.Rig.Host.Opened.OfType<PocketMusic.Downloads.SourceSignInRef>().Single().Source, Is.EqualTo("Telegram"));
    }

    [AvaloniaTest]
    public async Task SourceWithoutASignInPageOffersNoDeadSignIn()
    {
        var telegram = Source("Telegram", "Telegram");
        telegram.Failure = SourceFailure.SignInRequired;
        await using var s = new Setup(Source("YouTubeMusic", "YouTube Music", _ => [Raws.Track("vid00000001", "Creep", "Radiohead")]), telegram);
        s.Rig.Host.Missing.Add(typeof(PocketMusic.Downloads.SourceSignInRef));
        await s.Model.SubmitAsyncWith("creep");
        s.Until(() => s.Model.Online?.Searching == false);

        s.Rig.Harness.Click(s.All<Button>("OnlineSourceItem").Single());
        s.Until(() => s.Find<TextBlock>("OnlineSourceReason") is not null);

        Assert.That(s.Find<TextBlock>("OnlineSourceReason")!.Text, Does.Contain("Telegram"));
        Assert.That(s.Find<Button>("OnlineSourceSignIn"), Is.Null, "«Войти» that leads nowhere is not shown");
    }

    [AvaloniaTest]
    public async Task UnavailableSourceTellsWhyAndWhatToDo()
    {
        var bandcamp = Source(SourceIds.Bandcamp, SourceIds.Bandcamp);
        bandcamp.Failure = SourceFailure.Unreachable;
        await using var s = new Setup(Source("YouTubeMusic", "YouTube Music", _ => [Raws.Track("vid00000001", "Creep", "Radiohead")]), bandcamp);
        await s.Model.SubmitAsyncWith("creep");
        s.Until(() => s.Model.Online?.Searching == false);

        s.Rig.Harness.Click(s.All<Button>("OnlineSourceItem").Single());
        s.Until(() => s.Find<TextBlock>("OnlineSourceReason") is not null);

        Assert.That(s.Find<TextBlock>("OnlineSourceReason")!.Text, Is.EqualTo("Bandcamp не ответил. Попробуйте позже или выберите другой источник"));
        Assert.That(s.Find<Button>("OnlineSourceSignIn"), Is.Null);
    }

    [AvaloniaTest]
    public async Task LateOfficialCopyLabelsTheCardWithItsReason()
    {
        var gate = new TaskCompletionSource();
        var soulseek = Source("Soulseek", "Soulseek", _ => [File("k1", @"Music\Radiohead\Pablo Honey\02 - Creep.mp3", new AudioFormat("mp3", 320))]);
        var youTube = Source("YouTubeMusic", "YouTube Music", _ => [Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000)]);
        youTube.Gate = gate;
        await using var s = new Setup(youTube, soulseek);
        var submit = s.Model.SubmitAsyncWith("creep");
        s.Until(() => s.Model.Online?.Tracks.Count == 1);
        Assert.That(s.Find<TextBlock>("BetterCopy"), Is.Null);

        gate.SetResult();
        s.Until(() => s.Find<TextBlock>("BetterCopy") is not null);
        await submit;

        Assert.That(s.Find<TextBlock>("BetterCopy")!.Text, Is.EqualTo("Есть копия лучше: официальнее"));
        Assert.That(s.Model.Online!.Tracks.Single().Primary.Raw.Source, Is.EqualTo("Soulseek"), "the shown copy stays, nothing is replaced");
    }

    [AvaloniaTest]
    public async Task LateCopyOfHigherQualityLabelsTheCardWithQuality()
    {
        var gate = new TaskCompletionSource();
        var first = Source("Soulseek", "Soulseek", _ => [File("k1", @"Music\Radiohead\Pablo Honey\02 - Creep.mp3", new AudioFormat("mp3", 128))]);
        var late = Source("Telegram", "Telegram", _ => [new RawResult(RawKind.Track, "Telegram", "t1", "", [], null, 239_000, Officiality.OfFile(true))
            { FilePath = "Radiohead - Creep.mp3", Format = new AudioFormat("mp3", 320), FullTags = true }]);
        late.Gate = gate;
        await using var s = new Setup(first, late);
        var submit = s.Model.SubmitAsyncWith("creep");
        s.Until(() => s.Model.Online?.Tracks.Count == 1);

        gate.SetResult();
        s.Until(() => s.Find<TextBlock>("BetterCopy") is not null);
        await submit;

        Assert.That(s.Find<TextBlock>("BetterCopy")!.Text, Is.EqualTo("Есть копия лучше: качество выше"));
    }

    [AvaloniaTest]
    public async Task FiltersNarrowTheResultsWithoutRequestsAndResetBringsThemBack()
    {
        var youTube = Source("YouTubeMusic", "YouTube Music", _ =>
        [
            Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000) with { Format = new AudioFormat("opus", 160) },
            Raws.Track("vid00000002", "Nude", "Radiohead", durationMs: 255_000) with { Format = new AudioFormat("opus", 160) },
        ]);
        var soulseek = Source("Soulseek", "Soulseek", _ => [File("k1", @"Music\Radiohead\Pablo Honey\02 - Creep.mp3", new AudioFormat("mp3", 320))]);
        await using var s = new Setup(youTube, soulseek);
        await s.Model.SubmitAsyncWith("radiohead");
        s.Until(() => s.Model.Online?.Searching == false);
        var calls = s.Sources.Sum(x => x.Calls.Count);
        var strip = s.Find<ChipStrip>("OnlineFilters");

        Assert.That(strip, Is.Not.Null);
        Assert.That(s.Find<Chip>("FilterSource"), Is.Not.Null);
        Assert.That(s.Find<Chip>("FilterFormat"), Is.Not.Null);
        Assert.That(s.Find<Chip>("FilterFullAlbum"), Is.Not.Null);
        Assert.That(s.Find<Chip>("FilterReset"), Is.Null, "nothing to reset yet");

        s.Model.SetFilter(new ResultFilter(Source: "Soulseek"));
        s.Rig.Harness.Pump();
        Assert.That(s.Model.Shown!.Tracks.Single().Primary.Raw.Source, Is.EqualTo("Soulseek"));
        Assert.That(s.Find<Chip>("FilterReset"), Is.Not.Null);

        s.Model.SetFilter(new ResultFilter(Source: "Soulseek", Format: "FLAC"));
        s.Until(() => s.Model.OnlineState == OnlineScreenState.FilteredOut);
        Assert.That(s.HasText(OnlineSearchTexts.FilteredOut), Is.True);
        var reset = s.Find<EmptyState>("OnlineFilteredOut")!.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible);
        Assert.That(AutomationProperties.GetName(reset), Is.EqualTo(OnlineSearchTexts.FilterReset));
        reset.Command!.Execute(reset.CommandParameter);
        s.Until(() => s.Model.OnlineState != OnlineScreenState.FilteredOut);

        Assert.That(s.Model.Filter, Is.EqualTo(ResultFilter.None));
        Assert.That(s.Model.Shown!.Tracks, Has.Count.EqualTo(2));
        Assert.That(s.Sources.Sum(x => x.Calls.Count), Is.EqualTo(calls), "the filters send nothing");
    }

    [AvaloniaTest]
    public async Task FilteredRowTakesItsPictureOnlyFromTheMemory()
    {
        var artwork = new FakeArtwork();
        var youTube = Source("YouTubeMusic", "YouTube Music", _ => [Raws.Track("vid00000001", "Creep", "Radiohead", durationMs: 239_000)]);
        var soulseek = Source("Soulseek", "Soulseek", _ => [File("k1", @"Music\Radiohead\Pablo Honey\02 - Creep.mp3", new AudioFormat("mp3", 320)) with
            { ThumbnailUrl = "https://i.example/k1.jpg" }]);
        await using var s = new Setup(artwork, youTube, soulseek);
        await s.Model.SubmitAsyncWith("creep");
        s.Until(() => s.Model.Online?.Searching == false && artwork.Calls.Count > 0);
        var before = artwork.Calls.Count;

        s.Model.SetFilter(new ResultFilter(Source: "Soulseek"));
        s.Until(() => artwork.Calls.Count > before);

        Assert.That(s.Model.Shown!.Tracks.Single().Primary.Raw.Id, Is.EqualTo("k1"));
        Assert.That(artwork.Calls.Skip(before).Select(c => c.Intent), Is.All.Null, "a filter sends nothing to the network");
        Assert.That(artwork.Calls.Skip(before).Select(c => c.Url), Does.Contain("https://i.example/k1.jpg"));
    }

    [AvaloniaTest]
    public async Task NewSearchClearsTheFilters()
    {
        await using var s = new Setup(Source("YouTubeMusic", "YouTube Music", _ => [Raws.Track("vid00000001", "Creep", "Radiohead")]));
        await s.Model.SubmitAsyncWith("creep");
        s.Until(() => s.Model.Online?.Searching == false);
        s.Model.SetFilter(new ResultFilter(Format: "MP3"));

        await s.Model.SubmitAsyncWith("nude");
        s.Until(() => s.Model.Online?.Searching == false);

        Assert.That(s.Model.Filter, Is.EqualTo(ResultFilter.None));
    }
}
