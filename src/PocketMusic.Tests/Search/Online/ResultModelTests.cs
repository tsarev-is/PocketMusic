using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// The result model: snapshots that stay stable while results arrive, the states of the sources and the marks «есть».
/// </summary>
public sealed class ResultModelTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task SetUp() => _library = await TempLibrary.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _library.DisposeAsync();

    private static OnlineResultsBuilder Builder() => new(1, "creep");

    private sealed class CountingIdentity : IRecordingIdentity
    {
        public int Reads { get; private set; }

        public Task<string?> MbidOfAsync(NormalizedCopy copy, CancellationToken token)
        {
            Reads++;
            return Task.FromResult<string?>(null);
        }
    }

    [Test]
    public async Task RepeatedReferencesAreDiscardedBeforeIdentityLookup()
    {
        var identity = new CountingIdentity();
        var raw = Raws.Track("a", "Creep", "Radiohead");
        var source = new FakeSource { Results = _ => [raw, raw with { Title = "Another spelling" }] };
        var search = new OnlineSearch([source], Matcher(), null, _library.Time, NullLogger<OnlineSearch>.Instance,
            identity, new OnlineSearchTuning(TimeSpan.FromSeconds(5)));
        var results = await OnlineRig.RunAsync(search, "creep");
        Assert.That(identity.Reads, Is.EqualTo(1));
        Assert.That(results.Tracks.Single().Primary.Title, Is.EqualTo("Creep"));
    }

    [Test]
    public void FirstPortion_IsOrderedByOfficialityAndKeepsTheSourceOrderBetweenEquals()
    {
        var builder = Builder();
        builder.Add(Raws.Track("u1", "Creep (Lyrics)", "Fan", officiality: 0.2));
        builder.Add(Raws.Track("s1", "Let Down", "Radiohead", officiality: 1.0));
        builder.Add(Raws.Track("s2", "Karma Police", "Radiohead", officiality: 1.0));

        var shown = builder.Publish();

        Assert.That(shown.Tracks.Select(c => c.Primary.Raw.Id), Is.EqualTo(new[] { "s1", "s2", "u1" }));
    }

    [Test]
    public void FirstPortion_PutsTheReleaseAudioFirstThenTheOfficialVideoThenTheUploads()
    {
        var builder = new OnlineResultsBuilder(1, "rick astley");
        builder.Add(Raws.Track("u1", "Rick Astley Greatest Hits #rick #80s", "Fan", officiality: 0.2, durationMs: 2_160_000));
        builder.Add(Raws.Track("u2", "Rick Astley - Cry Baby", "Fan", officiality: 0.2, durationMs: 190_000));
        builder.Add(Raws.Track("v1", "Whenever You Need Somebody", "Rick Astley", officiality: 0.8, durationMs: 233_000));
        builder.Add(Raws.Track("s1", "Together Forever", "Rick Astley", officiality: 1.0, durationMs: 205_000));
        builder.Add(Raws.Track("s2", "Never Gonna Give You Up", "Rick Astley", officiality: 1.0, durationMs: 213_000));
        builder.Add(Raws.Track("s3", "Cry for Help", "Rick Astley", officiality: 1.0, durationMs: 245_000));

        var shown = builder.Publish();

        Assert.That(shown.Tracks.Select(c => c.Primary.Raw.Id), Is.EqualTo(new[] { "s1", "s2", "s3", "v1", "u2", "u1" }),
            "the release audio, then the official video, then the uploads; the mix of 36 minutes is last");
    }

    [Test]
    public void FirstPortion_PutsAMixLastEvenWhenItIsOfficial()
    {
        var builder = new OnlineResultsBuilder(1, "creep");
        builder.Add(Raws.Track("mix", "Radiohead Full Album", "Radiohead", officiality: 1.0, durationMs: 3_000_000));
        builder.Add(Raws.Track("a", "Let Down", "Radiohead", officiality: 0.2, durationMs: 299_000));

        Assert.That(builder.Publish().Tracks.Select(c => c.Primary.Raw.Id), Is.EqualTo(new[] { "a", "mix" }));
    }

    [Test]
    public void FirstPortion_PutsTheCardThatFitsTheQueryFirstInsideATier()
    {
        var builder = new OnlineResultsBuilder(1, "creep");
        builder.Add(Raws.Track("a", "Let Down", "Radiohead"));
        builder.Add(Raws.Track("b", "Creep", "Radiohead"));

        Assert.That(builder.Publish().Tracks.Select(c => c.Primary.Raw.Id), Is.EqualTo(new[] { "b", "a" }));
    }

    [Test]
    public void ASnapshotWithoutCardsDoesNotCloseTheFirstPortion()
    {
        var builder = Builder();
        builder.SetSource(new SourceState("YouTubeMusic", SourceStatus.Searching, null, 0));
        builder.Publish();

        builder.Add(Raws.Track("u1", "Creep (Lyrics)", "Fan", officiality: 0.2));
        builder.Add(Raws.Track("s1", "Creep", "Radiohead", officiality: 1.0));

        Assert.That(builder.Publish().Tracks.Select(c => c.Primary.Raw.Id), Is.EqualTo(new[] { "s1", "u1" }), "the first cards are ordered");
    }

    [Test]
    public void LaterResults_AreAppendedAndNeverMoveACardThatWasShown()
    {
        var builder = Builder();
        builder.Add(Raws.Track("s1", "Let Down", "Radiohead"));
        builder.Add(Raws.Track("s2", "Karma Police", "Radiohead"));
        builder.Add(Raws.Track("s3", "Paranoid Android", "Radiohead", officiality: 0.2));
        var first = builder.Publish();

        builder.Add(Raws.Track("late", "Creep", "Radiohead"));
        var second = builder.Publish();

        Assert.That(second.Tracks.Take(3).Select(c => c.ClusterId), Is.EqualTo(first.Tracks.Select(c => c.ClusterId)), "the third card stays where it was");
        Assert.That(second.Tracks[3].Primary.Raw.Id, Is.EqualTo("late"), "an official card that arrives late goes to the end");
    }

    [Test]
    public void ABetterLateCopy_DoesNotReplaceThePrimaryButIsOfferedAndMarked()
    {
        var builder = Builder();
        builder.Add(Raws.Track("up", "Creep", "Radiohead", durationMs: 239_000, officiality: 0.2));
        var first = builder.Publish();
        var shownPrimary = first.Tracks.Single().Primary;

        builder.Add(Raws.Track("official", "Creep", "Radiohead", durationMs: 239_000, officiality: 1.0));
        var second = builder.Publish();

        var card = second.Tracks.Single();
        Assert.That(card.Primary.Ref, Is.EqualTo(shownPrimary.Ref), "the copy under the finger does not change");
        Assert.That(card.HasBetterCopy, Is.True);
        Assert.That(card.Alternatives.Select(a => a.Raw.Id), Is.EqualTo(new[] { "official" }));
    }

    [Test]
    public void ACopyOfTheSameRecordingJoinsTheCardInsteadOfMakingAnother()
    {
        var builder = Builder();
        builder.Add(Raws.Track("a", "Creep", "Radiohead", durationMs: 239_000));
        builder.Add(Raws.Track("b", "Radiohead - Creep [HD]", "Fan", officiality: 0.2, durationMs: 240_000) with { ArtistIsChannel = true });
        var live = Raws.Track("c", "Creep (Live)", "Radiohead");
        builder.Add(live);

        var shown = builder.Publish();

        Assert.That(shown.Tracks, Has.Count.EqualTo(2), "the studio recording with its upload, and the live one");
        Assert.That(shown.Tracks.Single(c => c.Primary.Raw.Id == "a").Alternatives, Has.Count.EqualTo(1));
    }

    [Test]
    public void TheSameResultTwiceIsOneCard()
    {
        var builder = Builder();
        builder.Add(Raws.Track("a", "Creep", "Radiohead"));
        builder.Add(Raws.Track("a", "Creep", "Radiohead"));
        builder.Add(Raws.Artist("UC1", "Radiohead"));
        builder.Add(Raws.Artist("UC1", "Radiohead"));

        var shown = builder.Publish();

        Assert.That(shown.Tracks, Has.Count.EqualTo(1));
        Assert.That(shown.Artists, Has.Count.EqualTo(1));
    }

    [Test]
    public void ASnapshot_IsNotChangedByWhatArrivesAfterIt()
    {
        var builder = Builder();
        builder.Add(Raws.Track("a", "Creep", "Radiohead"));
        var first = builder.Publish();

        builder.Add(Raws.Track("b", "Let Down", "Radiohead"));
        builder.Publish();

        Assert.That(first.Tracks, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Search_ShowsSearchingFirstAndThenTheCards()
    {
        var source = new FakeSource { Results = _ => [Raws.Track("a", "Creep", "Radiohead")] };
        var search = OnlineRig.Create(_library, source);
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "creep")!;

        var snapshots = new List<OnlineResults>();
        await foreach (var snapshot in search.SearchAsync("creep", intent, CancellationToken.None))
            snapshots.Add(snapshot);

        Assert.That(snapshots[0].Searching, Is.True);
        Assert.That(snapshots[0].HasCards, Is.False);
        Assert.That(snapshots[^1].Searching, Is.False);
        Assert.That(snapshots[^1].Tracks, Has.Count.EqualTo(1));
        Assert.That(snapshots[^1].Sources.Single().Status, Is.EqualTo(SourceStatus.Done));
    }

    [Test]
    public async Task Search_WithoutResultsIsNothingFound()
    {
        var results = await OnlineRig.RunAsync(OnlineRig.Create(_library, new FakeSource()), "zzzz");

        Assert.That(results.NothingFound, Is.True);
        Assert.That(results.AllFailed, Is.False);
    }

    [TestCase(SourceFailure.Unreachable)]
    [TestCase(SourceFailure.Broken)]
    [TestCase(SourceFailure.Disabled)]
    public async Task Search_WhenTheOnlySourceFailsEveryoneKnowsWhy(SourceFailure failure)
    {
        var results = await OnlineRig.RunAsync(OnlineRig.Create(_library, new FakeSource { Failure = failure }), "creep");

        Assert.That(results.AllFailed, Is.True);
        Assert.That(results.Sources.Single().Failure, Is.EqualTo(failure));
    }

    [Test]
    public async Task Search_KeepsThePartialResultsOfASourceThatFailedLater()
    {
        var source = new FakeSource { Partial = [Raws.Track("a", "Creep", "Radiohead")], Failure = SourceFailure.Unreachable };

        var results = await OnlineRig.RunAsync(OnlineRig.Create(_library, source), "creep");

        Assert.That(results.Tracks, Has.Count.EqualTo(1));
        Assert.That(results.AllFailed, Is.False);
        Assert.That(results.Sources.Single().Status, Is.EqualTo(SourceStatus.Failed));
    }

    [Test]
    public async Task Search_WithADisabledSourceDoesNotAskIt()
    {
        var source = new FakeSource { IsEnabled = false };

        var results = await OnlineRig.RunAsync(OnlineRig.Create(_library, source), "creep");

        Assert.That(source.Calls, Is.Empty);
        Assert.That(results.Sources.Single().Failure, Is.EqualTo(SourceFailure.Disabled));
    }

    [Test]
    public async Task Search_OfTwoSourcesKeepsWhatTheFirstGaveWhenTheSecondFails()
    {
        var good = new FakeSource { Id = "A", DisplayName = "A", Results = _ => [Raws.Track("a", "Creep", "Radiohead")] };
        var bad = new FakeSource { Id = "B", DisplayName = "B", Failure = SourceFailure.Unreachable };

        var results = await OnlineRig.RunAsync(OnlineRig.Create(_library, [good, bad]), "creep");

        Assert.That(results.Tracks, Has.Count.EqualTo(1));
        Assert.That(results.Sources.Select(s => s.Status), Is.EquivalentTo(new[] { SourceStatus.Done, SourceStatus.Failed }));
    }

    private static readonly OnlineSearchTuning Window = new(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(600));

    [Test]
    public async Task Search_HoldsTheFirstCardsForTheOtherSourceAndOrdersOverBoth()
    {
        var gate = new TaskCompletionSource();
        var quick = new FakeSource { Id = "A", Results = _ => [Raws.Track("u", "Creep (Lyrics)", "Fan", officiality: 0.2)] };
        var slow = new FakeSource { Id = "B", Gate = gate, Results = _ => [Raws.Track("s", "Creep", "Radiohead", officiality: 1.0)] };
        var search = OnlineRig.Create(_library, [quick, slow], tuning: Window);
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "creep")!;
        await using var snapshots = search.SearchAsync("creep", intent, CancellationToken.None).GetAsyncEnumerator();
        Assert.That(await snapshots.MoveNextAsync(), Is.True, "the waiting state");

        var next = snapshots.MoveNextAsync().AsTask();
        await Task.Delay(150);
        Assert.That(next.IsCompleted, Is.False, "the first cards wait for the other source");
        gate.SetResult();

        Assert.That(await next, Is.True);
        Assert.That(snapshots.Current.Tracks.Select(c => c.Primary.Raw.Id), Is.EqualTo(new[] { "s", "u" }), "ordered over both answers");
    }

    [Test]
    public async Task Search_ShowsTheFirstCardsWhenTheWindowEndsAndAppendsWhatComesLater()
    {
        var gate = new TaskCompletionSource();
        var quick = new FakeSource { Id = "A", Results = _ => [Raws.Track("u", "Creep (Lyrics)", "Fan", officiality: 0.2)] };
        var slow = new FakeSource { Id = "B", Gate = gate, Results = _ => [Raws.Track("s", "Creep", "Radiohead", officiality: 1.0)] };
        var search = OnlineRig.Create(_library, [quick, slow], tuning: Window);
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "creep")!;
        await using var snapshots = search.SearchAsync("creep", intent, CancellationToken.None).GetAsyncEnumerator();
        await snapshots.MoveNextAsync();

        var next = snapshots.MoveNextAsync().AsTask();
        await Task.Delay(150);
        _library.Time.Advance(TimeSpan.FromMilliseconds(700));

        Assert.That(await next, Is.True);
        Assert.That(snapshots.Current.Tracks.Select(c => c.Primary.Raw.Id), Is.EqualTo(new[] { "u" }), "the window is over, the first answer is shown alone");
        gate.SetResult();
        OnlineResults last = snapshots.Current;
        while (await snapshots.MoveNextAsync())
            last = snapshots.Current;
        Assert.That(last.Tracks.Select(c => c.Primary.Raw.Id), Is.EqualTo(new[] { "u", "s" }), "the late official card goes to the end");
    }

    [Test]
    public async Task Search_ShowsSearchingWhileASourceIsSlow()
    {
        var gate = new TaskCompletionSource();
        var source = new FakeSource { Gate = gate, Results = _ => [Raws.Track("a", "Creep", "Radiohead")] };
        var search = OnlineRig.Create(_library, source);
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "creep")!;
        await using var snapshots = search.SearchAsync("creep", intent, CancellationToken.None).GetAsyncEnumerator();

        Assert.That(await snapshots.MoveNextAsync(), Is.True);
        Assert.That(snapshots.Current.Searching, Is.True);
        gate.SetResult();
        OnlineResults last = snapshots.Current;
        while (await snapshots.MoveNextAsync())
            last = snapshots.Current;
        Assert.That(last.Searching, Is.False);
    }

    [Test]
    public async Task Search_ReportsTheNetworkAndTheSwitches()
    {
        var network = new FakeNetwork { IsConnected = false };
        var search = OnlineRig.Create(_library, new FakeSource(), network);

        Assert.That(search.HasNetwork, Is.False);
        network.IsConnected = true;
        Assert.That(search.HasNetwork, Is.True);
        Assert.That(search.AnySourceEnabled, Is.True);
        Assert.That(search.CanPreview("YouTubeMusic"), Is.True);
        Assert.That(search.CanPreview("SoundCloud"), Is.False);
        await Task.CompletedTask;
    }

    [Test]
    public async Task SavedResults_AreRestoredSettledAndWithoutAnyRequest()
    {
        var store = new SearchSessionStore(_library.Writer, _library.Time);
        var builder = Builder();
        builder.Add(Raws.Track("a", "Creep", "Radiohead"));
        builder.SetSource(new SourceState("YouTube Music", SourceStatus.Searching, null, 1));
        await store.SaveAsync(new SearchSession("creep", "Tracks", 120.5, builder.Publish()));

        var loaded = (await store.LoadAsync())!;

        Assert.That(loaded.Query, Is.EqualTo("creep"));
        Assert.That(loaded.Chip, Is.EqualTo("Tracks"));
        Assert.That(loaded.Scroll, Is.EqualTo(120.5));
        Assert.That(loaded.Results!.Tracks.Single().Primary.Title, Is.EqualTo("Creep"));
        Assert.That(loaded.Results.Searching, Is.False, "a search that was running when the app closed is not running now");
        Assert.That(_library.Count("SELECT count(*) FROM outbound_log"), Is.Zero);
    }

    [Test]
    public async Task SavedResults_FromAnOlderVersionWithoutSourceLists_AreRestoredAndFiltered()
    {
        // 0.3.4 saved album and artist cards without «sources» and «others»; 0.3.5 crashed on start when it filtered them.
        var store = new SearchSessionStore(_library.Writer, _library.Time);
        var builder = Builder();
        builder.Add(Raws.Album("MPREb_1", "OK Computer", "Radiohead"));
        builder.Add(Raws.Artist("UC1", "Radiohead"));
        await store.SaveAsync(new SearchSession("radiohead", "All", 0, builder.Publish()));
        var json = System.Text.Json.Nodes.JsonNode.Parse(_library.Database.Read(c =>
            c.Query("SELECT results_json FROM search_session", r => r.GetString(0)).Single()))!;
        foreach (var album in json["albums"]!.AsArray())
            album!.AsObject().Remove("sources");
        foreach (var artist in json["artists"]!.AsArray())
            artist!.AsObject().Remove("others");
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE search_session SET results_json = @j", ("@j", json.ToJsonString())));

        var loaded = (await store.LoadAsync())!.Results!;

        Assert.That(loaded.Albums.Single().AllSources.Single().Title, Is.EqualTo("OK Computer"));
        Assert.That(loaded.Artists.Single().AllSources.Single().Title, Is.EqualTo("Radiohead"));
        Assert.That(ResultFilter.SourcesOf(loaded), Is.EqualTo(new[] { "YouTubeMusic" }));
    }

    [Test]
    public async Task SavedResults_AreOneRowThatIsOverwritten()
    {
        var store = new SearchSessionStore(_library.Writer, _library.Time);

        await store.SaveAsync(new SearchSession("one", "All", 0, null));
        await store.SaveAsync(new SearchSession("two", "All", 0, null));

        Assert.That(_library.Count("SELECT count(*) FROM search_session"), Is.EqualTo(1));
        Assert.That((await store.LoadAsync())!.Query, Is.EqualTo("two"));
    }

    // The collection

    private async Task AddAsync(string artist, string album, string title, long? durationMs, int number = 1, string? downloaded = null)
    {
        var file = _library.Lib(artist, album, $"{number:00} {title}.mp3");
        var tags = new TagSnapshot { Title = title, Artists = [artist], AlbumArtist = artist, Album = album, TrackNumber = number, DurationMs = durationMs };
        var provenance = downloaded is null ? Provenance.LocalScan : new Provenance(ProvenanceSource.Download, downloaded);
        await _library.Indexer.IndexBatchAsync([new IndexRequest(new FileFacts(file, 1000, 1, SniffResult.Ok(ContainerKind.Mp3, "mp3")), tags, null, provenance)]);
    }

    private CollectionMatcher Matcher(AlbumTotals? totals = null) => new(_library.Database, totals ?? new AlbumTotals());

    private static NormalizedCopy Copy(string title, string artist, long? durationMs, string id = "vid00000001") =>
        ResultNormalizer.Normalize(Raws.Track(id, title, artist, durationMs: durationMs));

    // Other migration tests clear all SQLite pools, which would discard the traced connection.
    [Test, NonParallelizable]
    public async Task OneBatchLooksUpOwnershipWithTwoReads()
    {
        await AddAsync("Кино", "Группа крови", "Группа крови", 285_000);
        var queries = new List<string>();
        _library.Database.ClearPool();
        using (var reader = _library.Database.OpenConnection())
            SQLitePCL.raw.sqlite3_trace(reader.Handle, (object _, string sql) =>
            {
                if (sql.Contains("FROM track ", StringComparison.OrdinalIgnoreCase) || sql.Contains("FROM provenance ", StringComparison.OrdinalIgnoreCase))
                    queries.Add(sql);
            }, null);
        var source = new FakeSource
        {
            Results = _ => [Raws.Track("a", "Gruppa krovi", "Kino", durationMs: 285_000),
                .. Enumerable.Range(1, 25).Select(i => Raws.Track("id" + i, "Missing " + i, "Unknown"))],
        };
        var results = await OnlineRig.RunAsync(OnlineRig.Create(_library, source), "kino");
        Assert.That(results.Tracks.Single(c => c.Primary.Raw.Id == "a").Owned.State, Is.EqualTo(OwnedState.Yes));
        Assert.That(queries.Count, Is.EqualTo(2));
    }

    [Test]
    public async Task SavedResultsSayWhatWasDownloadedOrRemovedSince()
    {
        var source = new FakeSource { Results = _ => [Raws.Track("a", "Группа крови", "Кино", durationMs: 285_000)] };
        var search = OnlineRig.Create(_library, source);
        var results = await OnlineRig.RunAsync(search, "кино");
        Assert.That(results.Tracks.Single().Owned.State, Is.EqualTo(OwnedState.No));
        await AddAsync("Кино", "Группа крови", "Группа крови", 285_000);
        var now = await search.RefreshOwnedTracksAsync(results);
        Assert.That(now.Tracks.Single().Owned.State, Is.EqualTo(OwnedState.Yes));
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state = 'trashed'"));
        Assert.That((await search.RefreshOwnedTracksAsync(now)).Tracks.Single().Owned.State, Is.EqualTo(OwnedState.No));
    }

    [Test]
    public async Task Owned_TrackIsFoundByArtistTitleAndLength()
    {
        await AddAsync("Radiohead", "Pablo Honey", "Creep", 239_000);

        var mark = await Matcher().TrackAsync(Copy("Creep", "Radiohead", 239_000));

        Assert.That(mark.State, Is.EqualTo(OwnedState.Yes));
        Assert.That(mark.TrackId, Is.Not.Null);
    }

    [Test]
    public async Task Owned_StudioTrackDoesNotMatchALiveVersionOfNearlyTheSameLength()
    {
        await AddAsync("Radiohead", "Pablo Honey", "Creep", 239_000);

        var mark = await Matcher().TrackAsync(Copy("Creep (Live)", "Radiohead", 240_000));

        Assert.That(mark.State, Is.EqualTo(OwnedState.No));
    }

    [Test]
    public async Task Owned_TrackWithinThreeSecondsIsTheSameAndFourIsNot()
    {
        await AddAsync("Radiohead", "Pablo Honey", "Creep", 239_000);

        Assert.That((await Matcher().TrackAsync(Copy("Creep", "Radiohead", 242_000))).State, Is.EqualTo(OwnedState.Yes));
        Assert.That((await Matcher().TrackAsync(Copy("Creep", "Radiohead", 243_000))).State, Is.EqualTo(OwnedState.No));
    }

    [Test]
    public async Task Owned_TrackOfAnotherArtistIsNotMine()
    {
        await AddAsync("Radiohead", "Pablo Honey", "Creep", 239_000);

        Assert.That((await Matcher().TrackAsync(Copy("Creep", "Stone Temple Pilots", 239_000))).State, Is.EqualTo(OwnedState.No));
    }

    [Test]
    public async Task Owned_TrackIsFoundAcrossTheAlphabets()
    {
        await AddAsync("Кино", "Группа крови", "Группа крови", 285_000);

        Assert.That((await Matcher().TrackAsync(Copy("Gruppa krovi", "Kino", 285_000))).State, Is.EqualTo(OwnedState.Yes));
        Assert.That((await Matcher().TrackAsync(Copy("Группа крови", "Кино", 285_000))).State, Is.EqualTo(OwnedState.Yes));
    }

    [Test]
    public async Task Owned_TrackDownloadedFromTheSameCopyIsMineWhateverItsTags()
    {
        await AddAsync("Somebody", "Else", "Renamed by the owner", 100_000, downloaded: "YouTubeMusic:vid00000009");

        var mark = await Matcher().TrackAsync(Copy("Creep", "Radiohead", 239_000, "vid00000009"));

        Assert.That(mark.State, Is.EqualTo(OwnedState.Yes));
    }

    [Test]
    public async Task Owned_TrackWithTheMusicBrainzRecordingIsMine()
    {
        await AddAsync("Radiohead", "Pablo Honey", "Creep", 239_000);
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE recording SET mbid = @m", ("@m", "0a9ec1b1-3a7e-4cde-9e0c-5d4ad8e17d11")));

        var mark = await Matcher().TrackAsync(Copy("Creep (other title)", "Other Artist", 100_000) with { Mbid = "0a9ec1b1-3a7e-4cde-9e0c-5d4ad8e17d11" });

        Assert.That(mark.State, Is.EqualTo(OwnedState.Yes));
    }

    private static IReadOnlyList<EditionTrackKey> Edition(int count, string prefix = "Track ") =>
        [.. Enumerable.Range(1, count).Select(n => new EditionTrackKey(prefix + n, 200_000))];

    [Test]
    public async Task Owned_AlbumWithSevenOfTenTracksSaysSoOnlyWhenTheEditionIsKnown()
    {
        for (var n = 1; n <= 7; n++)
            await AddAsync("Radiohead", "OK Computer", "Track " + n, 200_000, n);
        var album = Raws.Album("MPREb_x", "OK Computer", "Radiohead");

        var unknownEdition = await Matcher().AlbumAsync(album);
        var totals = new AlbumTotals();
        totals.Set(album.Ref, Edition(10));
        var knownEdition = await Matcher(totals).AlbumAsync(album);

        Assert.That(unknownEdition.State, Is.EqualTo(OwnedState.No), "a search result alone does not tell the edition, so no mark");
        Assert.That(knownEdition.State, Is.EqualTo(OwnedState.Partial));
        Assert.That((knownEdition.Have, knownEdition.Total), Is.EqualTo((7, 10)));
    }

    [Test]
    public async Task Owned_AlbumThatIsCompleteIsOwned()
    {
        for (var n = 1; n <= 3; n++)
            await AddAsync("Radiohead", "OK Computer", "Track " + n, 200_000, n);
        var album = Raws.Album("MPREb_x", "OK Computer", "Radiohead");
        var totals = new AlbumTotals();
        totals.Set(album.Ref, Edition(3));

        Assert.That((await Matcher(totals).AlbumAsync(album)).State, Is.EqualTo(OwnedState.Yes));
        Assert.That((await Matcher().AlbumAsync(Raws.Album("MPREb_y", "The Bends", "Radiohead"))).State, Is.EqualTo(OwnedState.No));
    }

    [Test]
    public async Task Owned_AlbumWithTheSameCountButOtherTracksIsNotOwned()
    {
        for (var n = 1; n <= 3; n++)
            await AddAsync("Radiohead", "OK Computer", "Other " + n, 200_000, n);
        var album = Raws.Album("MPREb_x", "OK Computer", "Radiohead");
        var totals = new AlbumTotals();
        totals.Set(album.Ref, Edition(3));

        Assert.That((await Matcher(totals).AlbumAsync(album)).State, Is.EqualTo(OwnedState.No), "three tracks of the other edition are not this album");
    }

    [Test]
    public async Task Owned_TrackWithOnlyTheTitleInCommonIsNotOwned()
    {
        await AddAsync("Radiohead", "Pablo Honey", "Creep", 239_000);

        var titleOnly = Copy("Creep", "", null);
        var otherArtist = Copy("Creep", "Stone Temple Pilots", 239_000);

        Assert.That((await Matcher().TrackAsync(titleOnly)).State, Is.Not.EqualTo(OwnedState.Yes));
        Assert.That((await Matcher().TrackAsync(otherArtist)).State, Is.Not.EqualTo(OwnedState.Yes));
    }

    [Test]
    public async Task Owned_TrackWithAConflictingMusicBrainzRecordingIsNotOwned()
    {
        await AddAsync("Radiohead", "Pablo Honey", "Creep", 239_000);
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE recording SET mbid = @m", ("@m", "0a9ec1b1-3a7e-4cde-9e0c-5d4ad8e17d11")));

        var mark = await Matcher().TrackAsync(Copy("Creep", "Radiohead", 239_000) with { Mbid = "ffffffff-3a7e-4cde-9e0c-5d4ad8e17d11" });

        Assert.That(mark.State, Is.Not.EqualTo(OwnedState.Yes));
    }

    [Test]
    public async Task Owned_ArtistIsMarkedWhenTheCollectionHasHisTracks()
    {
        await AddAsync("Radiohead", "Pablo Honey", "Creep", 239_000);

        Assert.That((await Matcher().ArtistAsync(Raws.Artist("UC1", "Radiohead"))).State, Is.EqualTo(OwnedState.Yes));
        Assert.That((await Matcher().ArtistAsync(Raws.Artist("UC2", "Thom Yorke"))).State, Is.EqualTo(OwnedState.No));
    }

    [Test]
    public async Task Search_MarksTheCardsOfTheCollection()
    {
        await AddAsync("Radiohead", "Pablo Honey", "Creep", 239_000);
        var source = new FakeSource
        {
            Results = _ => [Raws.Track("a", "Creep", "Radiohead", durationMs: 239_000), Raws.Track("b", "Let Down", "Radiohead"), Raws.Artist("UC1", "Radiohead")],
        };

        var results = await OnlineRig.RunAsync(OnlineRig.Create(_library, source), "radiohead");

        Assert.That(results.Tracks.Single(c => c.Primary.Raw.Id == "a").Owned.State, Is.EqualTo(OwnedState.Yes));
        Assert.That(results.Tracks.Single(c => c.Primary.Raw.Id == "b").Owned.State, Is.EqualTo(OwnedState.No));
        Assert.That(results.Artists.Single().Owned.State, Is.EqualTo(OwnedState.Yes));
    }
}
