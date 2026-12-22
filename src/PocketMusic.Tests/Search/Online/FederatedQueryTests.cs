using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// The query of the federated search: every enabled source at once, its own variants of the text, its own time, and the answers of an
/// earlier search kept out.
/// </summary>
public sealed class FederatedQueryTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task SetUp() => _library = await TempLibrary.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _library.DisposeAsync();

    private sealed class FixedAliases(ArtistNames names) : IArtistAliases
    {
        public int Loads { get; private set; }

        public Action? Loading { get; init; }

        public Task<ArtistNames> LoadAsync(CancellationToken token)
        {
            Loads++;
            Loading?.Invoke();
            return Task.FromResult(names);
        }
    }

    private static readonly ArtistNames Splean = new([["Сплин", "Splean"]]);

    // ---------- The variants of the query ----------

    [TestCase("The Beatles Here Comes The Sun - Remastered 2009", "Beatles Here Comes Sun")]
    [TestCase("Massive Attack Teardrop - Live", "Massive Attack Teardrop Live")]
    [TestCase("AC/DC — Back in Black", "ACDC Back Black")]
    [TestCase("AC/DC - Back In Black", "ACDC Back Black")]
    [TestCase("The Prodigy - Firestarter", "Prodigy Firestarter")]
    [TestCase("Daft Punk feat. Pharrell — Get Lucky", "Daft Punk Pharrell Get Lucky")]
    [TestCase("Blink-182 — All the Small Things", "Blink182 All Small Things")]
    [TestCase("U2 - One", "One")]
    [TestCase("Radiohead OK Computer 1997", "Radiohead Computer 1997")]
    [TestCase("Guns N' Roses - November Rain", "Guns Roses November Rain")]
    [TestCase("Сплин — Романс", "Сплин Романс")]
    [TestCase("ДДТ - Что такое осень", "ДДТ Что такое осень")]
    [TestCase("Ленинград - WWW", "Ленинград WWW")]
    [TestCase("Мумий Тролль — Утекай (2000)", "Мумий Тролль Утекай 2000")]
    [TestCase("Би-2 - Полковнику никто не пишет", "Би2 Полковнику никто пишет")]
    [TestCase("Кино – Группа крови", "Кино Группа крови")]
    [TestCase("Ю-Питер", "ЮПитер")]
    [TestCase("a b", "a b")]
    public void KeywordsDropPunctuationShortWordsAndStopWords(string query, string expected)
    {
        Assert.That(SourceQueryPlanner.Keywords(query), Is.EqualTo(expected));
    }

    [Test]
    public void LatinQueryGoesAsItIsToATextSource()
    {
        Assert.That(SourceQueryPlanner.Variants("  Radiohead Reckoner ", SourceQueryStyle.Text, false, Splean), Is.EqualTo(new[] { "Radiohead Reckoner" }));
    }

    [Test]
    public void CyrillicQueryGetsItsLatinSpellingAndTheAliasOfTheArtist()
    {
        var variants = SourceQueryPlanner.Variants("Сплин Романс", SourceQueryStyle.Text, false, Splean);

        Assert.That(variants[0], Is.EqualTo("Сплин Романс"), "the owner's text first");
        Assert.That(variants[1], Is.EqualTo(TranslitKey.Romanize("Сплин Романс")));
        Assert.That(TranslitKey.HasCyrillic(variants[1]), Is.False);
        Assert.That(variants[2], Is.EqualTo("Splean Романс"));
        Assert.That(variants, Has.Count.EqualTo(3));
    }

    [Test]
    public void SourceThatSpellsItselfGetsNoLatinSpelling()
    {
        Assert.That(SourceQueryPlanner.Variants("Сплин Романс", SourceQueryStyle.Text, true, Splean), Is.EqualTo(new[] { "Сплин Романс", "Splean Романс" }));
    }

    [Test]
    public void UnknownArtistGivesNoAlias()
    {
        Assert.That(SourceQueryPlanner.Variants("Кино Группа крови", SourceQueryStyle.Text, false, Splean), Has.Count.EqualTo(2));
        Assert.That(SourceQueryPlanner.Variants("Кино Группа крови", SourceQueryStyle.Text, false, null), Has.Count.EqualTo(2));
    }

    [Test]
    public void KeywordSourceGetsEveryVariantAsKeywords()
    {
        var variants = SourceQueryPlanner.Variants("Сплин — Романс", SourceQueryStyle.Keywords, false, Splean);

        Assert.That(variants[0], Is.EqualTo("Сплин Романс"));
        Assert.That(variants, Has.Some.EqualTo("Splean Романс"));
        Assert.That(variants.All(v => !v.Contains('—')), Is.True);
    }

    // ---------- The sources asked at once ----------

    [Test]
    public async Task KeywordSourceGetsKeywordsAndTheOthersTheOwnersText()
    {
        var text = new FakeSource { Id = "YouTubeMusic" };
        var keywords = new FakeSource { Id = "Soulseek", DisplayName = "Soulseek", QueryStyle = SourceQueryStyle.Keywords };
        var search = OnlineRig.Create(_library, [text, keywords]);

        await OnlineRig.RunAsync(search, "AC/DC — Back in Black");

        Assert.That(text.Calls.Select(c => c.Query), Is.EqualTo(new[] { "AC/DC — Back in Black" }));
        Assert.That(keywords.Calls.Select(c => c.Query), Is.EqualTo(new[] { "ACDC Back Black" }));
    }

    [Test]
    public async Task CyrillicQueryAsksEveryVariantAndCountsEachResultOnce()
    {
        var source = new FakeSource { Results = _ => [Raws.Track("a", "Романс", "Сплин"), Raws.Track("b", "Выхода нет", "Сплин")] };
        var aliases = new FixedAliases(Splean);
        var search = OnlineRig.Create(_library, [source], aliases: aliases);

        var results = await OnlineRig.RunAsync(search, "Сплин Романс");

        Assert.That(source.Calls.Select(c => c.Query), Is.EquivalentTo(new[] { "Сплин Романс", TranslitKey.Romanize("Сплин Романс"), "Splean Романс" }));
        Assert.That(results.Tracks, Has.Count.EqualTo(2), "the same results of three variants are one list without doubles");
        Assert.That(results.Sources.Single().Found, Is.EqualTo(2));
        Assert.That(aliases.Loads, Is.EqualTo(1), "the names are read once for the search");
    }

    [Test]
    public async Task ASourceSwitchedOffWhileTheNamesAreRead_IsNotAskedAndDoesNotSearchForEver()
    {
        var off = new FakeSource { Id = "SoundCloud", DisplayName = "SoundCloud", Provider = OutboundProvider.SoundCloud };
        var on = new FakeSource { Results = _ => [Raws.Track("a", "Романс", "Сплин")] };
        var search = OnlineRig.Create(_library, [off, on], aliases: new FixedAliases(Splean) { Loading = () => off.IsEnabled = false });

        var results = await OnlineRig.RunAsync(search, "Сплин Романс");

        Assert.Multiple(() =>
        {
            Assert.That(off.Calls, Is.Empty);
            Assert.That(results.Searching, Is.False);
            Assert.That(results.Sources.Single(s => s.Id == "SoundCloud"), Has.Property(nameof(SourceState.Status)).EqualTo(SourceStatus.Failed)
                .And.Property(nameof(SourceState.Failure)).EqualTo(SourceFailure.Disabled));
            Assert.That(results.Tracks, Has.Count.EqualTo(1), "the other source is asked as usual");
        });
    }

    [Test]
    public async Task LatinQueryDoesNotReadTheAliases()
    {
        var aliases = new FixedAliases(Splean);
        var search = OnlineRig.Create(_library, [new FakeSource()], aliases: aliases);

        await OnlineRig.RunAsync(search, "Radiohead");

        Assert.That(aliases.Loads, Is.Zero);
    }

    [Test]
    public async Task AllEnabledSourcesAreAskedBeforeAnyAnswers()
    {
        var gate = new TaskCompletionSource();
        var sources = new[] { "YouTubeMusic", "SoundCloud", "Bandcamp", "Soulseek" }
            .Select(id => new FakeSource { Id = id, DisplayName = id, Gate = gate }).ToList();
        var search = OnlineRig.Create(_library, sources);
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "Radiohead Reckoner")!;
        var snapshots = new List<OnlineResults>();
        var run = Task.Run(async () =>
        {
            await foreach (var snapshot in search.SearchAsync("Radiohead Reckoner", intent, CancellationToken.None))
                lock (snapshots)
                    snapshots.Add(snapshot);
        });

        for (var i = 0; i < 200 && sources.Any(s => s.Calls.Count == 0); i++)
            await Task.Delay(10);
        var calls = sources.Select(s => s.Calls.Count).ToList();
        gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(calls, Is.All.EqualTo(1), "every source is asked while none has answered");
        Assert.That(snapshots[0].Sources.Select(s => s.Status), Is.All.EqualTo(SourceStatus.Searching));
        Assert.That(snapshots[^1].Sources.Select(s => s.Status), Is.All.EqualTo(SourceStatus.Done));
    }

    [Test]
    public async Task FirstCardsComeBeforeASlowSourceAnswers()
    {
        var gate = new TaskCompletionSource();
        var quick = new FakeSource { Id = "YouTubeMusic", Results = _ => [Raws.Track("a", "Reckoner", "Radiohead")] };
        var slow = new FakeSource { Id = "Soulseek", DisplayName = "Soulseek", Gate = gate };
        var search = OnlineRig.Create(_library, [quick, slow]);
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "Reckoner")!;
        await using var snapshots = search.SearchAsync("Reckoner", intent, CancellationToken.None).GetAsyncEnumerator();

        await snapshots.MoveNextAsync();
        while (snapshots.Current.Tracks.Count == 0)
            Assert.That(await snapshots.MoveNextAsync(), Is.True);

        Assert.That(snapshots.Current.Sources.Single(s => s.Name == "Soulseek").Status, Is.EqualTo(SourceStatus.Searching));
        Assert.That(snapshots.Current.Sources.Single(s => s.Name == "YouTube Music").Status, Is.EqualTo(SourceStatus.Done));
        gate.SetResult();
        while (await snapshots.MoveNextAsync())
        {
        }
    }

    [Test]
    public async Task SourceWithItsOwnTimeIsUnreachableWhenItRunsOutAndTheOthersStay()
    {
        var never = new TaskCompletionSource();
        var quick = new FakeSource { Id = "YouTubeMusic", Results = _ => [Raws.Track("a", "Reckoner", "Radiohead")] };
        var slow = new FakeSource { Id = "Soulseek", DisplayName = "Soulseek", Gate = never, SearchTimeout = TimeSpan.FromSeconds(2) };
        var search = OnlineRig.Create(_library, [quick, slow], tuning: new OnlineSearchTuning(TimeSpan.FromMinutes(1)));
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "Reckoner")!;
        var run = Task.Run(async () =>
        {
            OnlineResults? last = null;
            await foreach (var snapshot in search.SearchAsync("Reckoner", intent, CancellationToken.None))
                last = snapshot;
            return last!;
        });

        for (var i = 0; i < 200 && !run.IsCompleted; i++)
        {
            await Task.Delay(10);
            _library.Time.Advance(TimeSpan.FromMilliseconds(100));
        }

        var results = await run.WaitAsync(TimeSpan.FromSeconds(10));
        var soulseek = results.Sources.Single(s => s.Name == "Soulseek");
        Assert.That(soulseek.Status, Is.EqualTo(SourceStatus.Failed));
        Assert.That(soulseek.Failure, Is.EqualTo(SourceFailure.Unreachable));
        Assert.That(results.Sources.Single(s => s.Name == "YouTube Music").Status, Is.EqualTo(SourceStatus.Done));
        Assert.That(results.Tracks, Has.Count.EqualTo(1), "the results of the other source stay");
    }

    [Test]
    public async Task PreparationThatIsCancelledByItselfEndsTheSourceAsUnreachable()
    {
        var broken = new FakeSource { Id = "Soulseek", DisplayName = "Soulseek", Prepare = _ => throw new OperationCanceledException() };
        var search = OnlineRig.Create(_library, [new FakeSource { Results = _ => [Raws.Track("a", "Reckoner", "Radiohead")] }, broken]);

        var results = await OnlineRig.RunAsync(search, "Reckoner").WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(results.Searching, Is.False, "every source that was started ends with a state");
        Assert.That(results.Sources.Single(s => s.Name == "Soulseek").Failure, Is.EqualTo(SourceFailure.Unreachable));
        Assert.That(broken.Calls, Is.Empty);
    }

    [Test]
    public async Task PreparationCountsInTheTimeOfTheSource()
    {
        var never = new TaskCompletionSource();
        var slow = new FakeSource { Id = "Soulseek", DisplayName = "Soulseek", SearchTimeout = TimeSpan.FromSeconds(2), Prepare = t => never.Task.WaitAsync(t) };
        var search = OnlineRig.Create(_library, [new FakeSource { Results = _ => [Raws.Track("a", "Reckoner", "Radiohead")] }, slow],
            tuning: new OnlineSearchTuning(TimeSpan.FromMinutes(1)));
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "Reckoner")!;
        var run = Task.Run(async () =>
        {
            OnlineResults? last = null;
            await foreach (var snapshot in search.SearchAsync("Reckoner", intent, CancellationToken.None))
                last = snapshot;
            return last!;
        });

        for (var i = 0; i < 200 && !run.IsCompleted; i++)
        {
            await Task.Delay(10);
            _library.Time.Advance(TimeSpan.FromMilliseconds(100));
        }

        var results = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(results.Sources.Single(s => s.Name == "Soulseek").Failure, Is.EqualTo(SourceFailure.Unreachable));
    }

    [Test]
    public async Task ReleaseWindowShowsTheFirstCardsWithoutWaitingForASlowSource()
    {
        var never = new TaskCompletionSource();
        var quick = new FakeSource { Results = _ => [Raws.Track("a", "Reckoner", "Radiohead")] };
        var slow = new FakeSource { Id = "Soulseek", DisplayName = "Soulseek", Gate = never, SearchTimeout = TimeSpan.FromSeconds(18) };
        var search = OnlineRig.Create(_library, [quick, slow], tuning: OnlineSearchTuning.Default);
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "Reckoner")!;
        await using var snapshots = search.SearchAsync("Reckoner", intent, CancellationToken.None).GetAsyncEnumerator();
        await snapshots.MoveNextAsync();

        var next = snapshots.MoveNextAsync().AsTask();
        await Task.Delay(100);
        _library.Time.Advance(OnlineSearchTuning.Default.RankingWindow);

        Assert.That(await next.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(snapshots.Current.Tracks, Has.Count.EqualTo(1), "the first cards come after the window of ordering, not after the window of Soulseek");
        Assert.That(OnlineSearchTuning.Default.RankingWindow, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(1.5)));
        Assert.That(snapshots.Current.Sources.Single(s => s.Name == "Soulseek").Status, Is.EqualTo(SourceStatus.Searching));
        never.SetResult();
        while (await snapshots.MoveNextAsync())
        {
        }
    }

    [Test]
    public async Task DisabledSourceIsNeitherAskedNorListed()
    {
        var soundCloud = new FakeSource { Id = "SoundCloud", DisplayName = "SoundCloud", IsEnabled = false };
        var search = OnlineRig.Create(_library, [new FakeSource(), soundCloud]);

        var results = await OnlineRig.RunAsync(search, "Reckoner");

        Assert.That(soundCloud.Calls, Is.Empty);
        Assert.That(results.Sources.Select(s => s.Name), Is.EqualTo(new[] { "YouTube Music" }));
    }

    [Test]
    public async Task CancelledSearchGivesNothingToTheNextOne()
    {
        var gate = new TaskCompletionSource();
        var source = new FakeSource { Gate = gate, Results = q => [Raws.Track(q, q, "Radiohead")] };
        var search = OnlineRig.Create(_library, source);
        using var first = new CancellationTokenSource();
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "Creep")!;
        var earlier = Task.Run(async () =>
        {
            await foreach (var _ in search.SearchAsync("Creep", intent, first.Token))
            {
            }
        });
        for (var i = 0; i < 100 && source.Calls.Count == 0; i++)
            await Task.Delay(10);

        await first.CancelAsync();
        Assert.That(async () => await earlier, Throws.InstanceOf<OperationCanceledException>());
        source.Gate = null;
        var results = await OnlineRig.RunAsync(search, "Reckoner");
        gate.SetResult();

        Assert.That(results.Tracks.Select(t => t.Primary.Raw.Id), Is.EqualTo(new[] { "Reckoner" }));
    }
}
