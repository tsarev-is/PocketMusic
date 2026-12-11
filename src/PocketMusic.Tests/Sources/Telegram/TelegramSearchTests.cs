using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Telegram;
using PocketMusic.Search;
using PocketMusic.Tests.Acquisition;

namespace PocketMusic.Tests.Sources.Telegram;

public sealed class TelegramSearchTests
{
    private static OutboundIntent Find => OutboundIntent.Search(true, SearchTrigger.Find, "Кукушка")!;

    [Test]
    public async Task WithoutSelectedChannelsTelegramAsksToChooseThemAndSendsNothing()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Calls.Clear();

        var error = Assert.ThrowsAsync<SourceSearchException>(() => CollectAsync(fixture.Search, CancellationToken.None));
        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.NeedsChannels));
        Assert.That(fixture.Wire.Calls, Is.Empty);
        Assert.That(OnlineSearchTexts.StatusLine(new SourceState("Telegram", SourceStatus.Failed, SourceFailure.NeedsChannels, 0)),
            Is.EqualTo("Telegram · Выберите каналы"));
    }

    [Test]
    public async Task WithTheGlobalSearchOnButNoChannelsTelegramStillAsksToChooseThemAndSendsNothing()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetGlobalSearchAsync(true);
        fixture.Wire.Calls.Clear();

        var error = Assert.ThrowsAsync<SourceSearchException>(() => CollectAsync(fixture.Search, CancellationToken.None));
        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.NeedsChannels));
        Assert.That(fixture.Wire.Calls, Is.Empty, "neither the channels nor the global search is asked");
    }

    [Test]
    public async Task AGlobalSearchCutByTheTimeBeforeItsFirstResultIsStillAPart()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetGlobalSearchAsync(true);
        await fixture.SelectAsync(TelegramFixture.Channel());
        fixture.Wire.Global = async (_, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new TelegramGlobalPage([], null);
        };

        var search = CollectAsync(fixture.Search, CancellationToken.None);
        await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Calls.Any(call => call.StartsWith("global", StringComparison.Ordinal)), "request");
        fixture.Library.Time.Advance(TelegramSearch.Budget);
        var error = Assert.ThrowsAsync<SourceSearchException>(() => search);
        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.Partial));
    }

    [Test]
    public async Task AGlobalSearchCutByAWaitBeforeItsFirstResultIsAPartWithTheWait()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetGlobalSearchAsync(true);
        await fixture.SelectAsync(TelegramFixture.Channel());
        fixture.Wire.Global = (_, _, _) => throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_300", TimeSpan.FromMinutes(5));

        var error = Assert.ThrowsAsync<SourceSearchException>(() => CollectAsync(fixture.Search, CancellationToken.None));
        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.Partial));
        Assert.That(error.Wait, Is.EqualTo(TimeSpan.FromMinutes(5)));
    }

    [Test]
    public async Task AnEmptyGlobalPageThatOffersOnlyAPaidContinuationIsAPart()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetGlobalSearchAsync(true);
        await fixture.SelectAsync(TelegramFixture.Channel());
        fixture.Wire.Global = (_, _, _) => Task.FromResult(new TelegramGlobalPage([], null, PaidContinuation: true));

        var online = new OnlineSearch([fixture.Search], new CollectionMatcher(fixture.Library.Database, new AlbumTotals()),
            null, fixture.Library.Time, fixture.Library.Log.For<OnlineSearch>(), tuning: new OnlineSearchTuning(TimeSpan.FromSeconds(20)));
        OnlineResults last = OnlineResults.Empty;
        await foreach (var snapshot in online.SearchAsync("Кукушка", Find, CancellationToken.None))
            last = snapshot;

        var telegram = last.Sources.Single();
        Assert.That((telegram.Status, telegram.Partial, telegram.Found), Is.EqualTo((SourceStatus.Done, true, 0)));
        Assert.That(fixture.Wire.Calls.Count(call => call.StartsWith("global", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [Test]
    public void ThePressedStateOfTelegramTellsWhyAndWhatToDo()
    {
        Assert.That(OnlineSearchTexts.SourceReason(new SourceState("Telegram", SourceStatus.Failed, SourceFailure.NeedsChannels, 0)),
            Is.EqualTo("Telegram ищет только в выбранных каналах. Выберите их в «Мои каналы»"));
        Assert.That(OnlineSearchTexts.SourceReason(new SourceState("Telegram", SourceStatus.Failed, SourceFailure.Paused, 0) { Wait = TimeSpan.FromMinutes(9) }),
            Is.EqualTo("Telegram попросил подождать 9 мин. Другие источники ищут как обычно"));
    }

    [Test]
    public async Task ATelegramCopyOfTheFederatedSearchIsDownloadedByTelegramAndSearchedOnceAsTyped()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(TelegramFixture.Channel());
        fixture.Wire.Search = (channel, _, filter, _, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>(
            filter == TelegramFilter.Music ? [TelegramFixture.Audio(channel, 1)] : []);

        var online = new OnlineSearch([fixture.Search], new CollectionMatcher(fixture.Library.Database, new AlbumTotals()),
            null, fixture.Library.Time, fixture.Library.Log.For<OnlineSearch>(), tuning: new OnlineSearchTuning(TimeSpan.FromSeconds(20)));
        OnlineResults last = OnlineResults.Empty;
        await foreach (var snapshot in online.SearchAsync("Кукушка", Find, CancellationToken.None))
            last = snapshot;

        var copy = last.Tracks.Single().Primary;
        Assert.That(copy.Raw.Source, Is.EqualTo(SourceIds.Telegram));
        Assert.That(NetworkSearchActions.HasDownloader(copy.Raw.Source), Is.True);
        Assert.That(NetworkSearchActions.CanDownload(copy), Is.True);
        Assert.That((copy.Raw.SizeBytes, copy.Raw.FilePath, copy.Raw.FullTags), Is.EqualTo(((long?)9_600_000, "kino.mp3", true)));
        // A Cyrillic query goes once, without a Latin variant: careful mode sends as few requests as it can.
        Assert.That(fixture.Wire.Calls.Count(call => call.StartsWith("search", StringComparison.Ordinal)), Is.EqualTo(2));
        Assert.That(last.Sources.Single().Id, Is.EqualTo(SourceIds.Telegram));
    }

    [Test]
    public async Task SignedOutTelegramTakesNoPartAndHasNoPreview()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        Assert.That(fixture.Search.IsEnabled, Is.False);
        Assert.That(fixture.Search.CanPreview, Is.False);
    }

    [Test]
    public async Task TheSelectedChannelsAreSearchedThreeAtATimeAndOnlyAudioComesBack()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var channels = Enumerable.Range(1, 5).Select(i => TelegramFixture.Channel(i, "Канал " + i)).ToArray();
        await fixture.SelectAsync(channels);
        var running = 0;
        var most = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Search = async (channel, query, filter, _, token) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            try
            {
                if (now >= 3)
                    gate.TrySetResult();
                await gate.Task.WaitAsync(token);
                return filter == TelegramFilter.Music
                    ? [TelegramFixture.Audio(channel, (int)channel.Id)]
                    : [TelegramFixture.Audio(channel, 50 + (int)channel.Id, mime: "application/zip", fileName: "album.zip", audioAttribute: false)];
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        };

        var results = await CollectAsync(fixture.Search, CancellationToken.None);
        Assert.That(most, Is.EqualTo(TelegramSearch.ParallelChannels));
        Assert.That(results.Select(r => r.Id), Is.EquivalentTo(channels.Select(c => $"c{c.Id}/{c.Id}")));
        Assert.That(results.All(r => r.Source == SourceIds.Telegram && r.Telegram is not null), Is.True);
        Assert.That(fixture.Wire.Calls.Any(call => call.StartsWith("global", StringComparison.Ordinal)), Is.False, "the global search is off");
        Assert.That((await fixture.Journal.ReadAsync()).Count(entry => entry.Operation == OutboundOperation.TelegramSearch), Is.EqualTo(1));
    }

    [Test]
    public async Task TelegramThatDoesNotAnswerInEightSecondsIsUnavailable()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(TelegramFixture.Channel());
        fixture.Wire.Search = async (_, _, _, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [];
        };

        var search = CollectAsync(fixture.Search, CancellationToken.None);
        await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Calls.Any(call => call.StartsWith("search", StringComparison.Ordinal)), "request");
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(7.9));
        Assert.That(search.IsCompleted, Is.False);
        fixture.Library.Time.Advance(TelegramSearch.Budget - TimeSpan.FromSeconds(7.9));
        var error = Assert.ThrowsAsync<SourceSearchException>(() => search);
        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.Unreachable));
        Assert.That(OnlineSearchTexts.StatusLine(new SourceState("Telegram", SourceStatus.Failed, SourceFailure.Unreachable, 0)),
            Is.EqualTo("Telegram · Источник недоступен"));
    }

    [Test]
    public async Task WhatCameWithinEightSecondsStaysAndIsMarkedAsAPart()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var fast = TelegramFixture.Channel(1, "Быстрый");
        await fixture.SelectAsync(fast, TelegramFixture.Channel(2, "Медленный"));
        fixture.Wire.Search = async (channel, _, filter, _, token) =>
        {
            if (channel.Id == 2)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return filter == TelegramFilter.Music ? [TelegramFixture.Audio(channel, 1)] : [];
        };

        var results = new List<RawResult>();
        var search = Task.Run(async () =>
        {
            await foreach (var result in fixture.Search.SearchAsync("Кукушка", Find, CancellationToken.None))
                lock (results)
                    results.Add(result);
        });
        await DownloadHarness.WaitUntilAsync(() => { lock (results) return results.Count == 1; }, "the fast channel");
        fixture.Library.Time.Advance(TelegramSearch.Budget);
        var error = Assert.ThrowsAsync<SourceSearchException>(() => search);
        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.Partial));
        Assert.That(results.Single().Id, Is.EqualTo("c1/1"));
    }

    [Test]
    public async Task TheGlobalSearchStopsAfterThreePagesOfFiftyAndMarksAPart()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetGlobalSearchAsync(true);
        // The global search runs only beside selected channels: without them nothing is sent.
        await fixture.SelectAsync(TelegramFixture.Channel());
        var page = 0;
        fixture.Wire.Global = (_, offset, _) =>
        {
            page++;
            var chat = TelegramFixture.Channel(900 + page, "Чат " + page);
            return Task.FromResult(new TelegramGlobalPage([TelegramFixture.Audio(chat, page)], new TelegramGlobalOffset(page, chat.Peer, page)));
        };

        var error = Assert.ThrowsAsync<SourceSearchException>(() => CollectAsync(fixture.Search, CancellationToken.None));
        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.Partial));
        Assert.That(fixture.Wire.Calls.Where(call => call.StartsWith("global", StringComparison.Ordinal)),
            Is.EqualTo(Enumerable.Repeat("global:50", TelegramSearch.GlobalPages)));
        Assert.That(OnlineSearchTexts.PartialNote(new SourceState("Telegram", SourceStatus.Done, null, 3) { Partial = true }),
            Is.EqualTo("Telegram: показана часть результатов"));
    }

    [Test]
    public async Task TheGlobalSearchNeverGoesOnForStars()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetGlobalSearchAsync(true);
        // The global search runs only beside selected channels: without them nothing is sent.
        await fixture.SelectAsync(TelegramFixture.Channel());
        var chat = TelegramFixture.Channel(900, "Чат");
        fixture.Wire.Global = (_, _, _) => Task.FromResult(new TelegramGlobalPage([TelegramFixture.Audio(chat, 1)],
            new TelegramGlobalOffset(1, chat.Peer, 1), PaidContinuation: true));

        var results = new List<RawResult>();
        var error = Assert.ThrowsAsync<SourceSearchException>(async () =>
        {
            await foreach (var result in fixture.Search.SearchAsync("Кукушка", Find, CancellationToken.None))
                results.Add(result);
        });
        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.Partial));
        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(fixture.Wire.Calls.Count(call => call.StartsWith("global", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [Test]
    public async Task AWaitAskedDuringTheGlobalSearchKeepsWhatCameAsAPart()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetGlobalSearchAsync(true);
        // The global search runs only beside selected channels: without them nothing is sent.
        await fixture.SelectAsync(TelegramFixture.Channel());
        var chat = TelegramFixture.Channel(900, "Чат");
        var calls = 0;
        fixture.Wire.Global = (_, _, _) => ++calls == 1
            ? Task.FromResult(new TelegramGlobalPage([TelegramFixture.Audio(chat, 1)], new TelegramGlobalOffset(1, chat.Peer, 1)))
            : throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_300", TimeSpan.FromMinutes(5));

        var error = Assert.ThrowsAsync<SourceSearchException>(() => CollectAsync(fixture.Search, CancellationToken.None));
        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.Partial));
        Assert.That(fixture.Session.WaitLeft, Is.EqualTo(TimeSpan.FromMinutes(5)));
    }

    [Test]
    public async Task DuringAWaitTelegramIsPausedAndOtherSourcesSearch()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(TelegramFixture.Channel());
        fixture.Wire.Channels = () => throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_540", TimeSpan.FromMinutes(9));
        Assert.ThrowsAsync<TelegramException>(() => fixture.Feed.ChannelsAsync(CancellationToken.None));
        fixture.Wire.Calls.Clear();

        var online = new OnlineSearch([fixture.Search, new OtherSource()], new CollectionMatcher(fixture.Library.Database, new AlbumTotals()),
            null, fixture.Library.Time, fixture.Library.Log.For<OnlineSearch>(), tuning: new OnlineSearchTuning(TimeSpan.FromSeconds(20)));
        OnlineResults last = OnlineResults.Empty;
        await foreach (var snapshot in online.SearchAsync("Кукушка", Find, CancellationToken.None))
            last = snapshot;

        var telegram = last.Sources.Single(source => source.Name == "Telegram");
        Assert.That(telegram.Failure, Is.EqualTo(SourceFailure.Paused));
        Assert.That(OnlineSearchTexts.StatusLine(telegram), Is.EqualTo("Telegram · Пауза · ещё 9 мин"));
        Assert.That(last.Sources.Single(source => source.Name == "Другой").Found, Is.EqualTo(1));
        Assert.That(fixture.Wire.Calls, Is.Empty);
    }

    [Test]
    public async Task APartialAnswerStaysAnsweredInTheResultsOfTheSearch()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetGlobalSearchAsync(true);
        // The global search runs only beside selected channels: without them nothing is sent.
        await fixture.SelectAsync(TelegramFixture.Channel());
        var chat = TelegramFixture.Channel(900, "Чат");
        fixture.Wire.Global = (_, _, _) => Task.FromResult(new TelegramGlobalPage([TelegramFixture.Audio(chat, 1)],
            new TelegramGlobalOffset(1, chat.Peer, 1), PaidContinuation: true));

        var online = new OnlineSearch([fixture.Search], new CollectionMatcher(fixture.Library.Database, new AlbumTotals()),
            null, fixture.Library.Time, fixture.Library.Log.For<OnlineSearch>(), tuning: new OnlineSearchTuning(TimeSpan.FromSeconds(20)));
        OnlineResults last = OnlineResults.Empty;
        await foreach (var snapshot in online.SearchAsync("Кукушка", Find, CancellationToken.None))
            last = snapshot;

        var telegram = last.Sources.Single();
        Assert.That((telegram.Status, telegram.Partial, telegram.Found), Is.EqualTo((SourceStatus.Done, true, 1)));
        Assert.That(last.Tracks, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AnOperationOutsideTheListIsRefusedAndLoggedWithItsCode()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Calls.Clear();

        var error = Assert.ThrowsAsync<TelegramException>(() => fixture.Session.RunAsync(OutboundOperation.SourceSearch,
            (wire, token) => wire.ChannelsAsync(token), CancellationToken.None));
        Assert.That(error!.Problem, Is.EqualTo(TelegramProblem.NotAllowed));
        Assert.That(fixture.Wire.Calls, Is.Empty);
        var logged = fixture.Library.Log.Entries.Single(entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Error);
        Assert.That(logged.Message, Does.Contain("OUT-TG").And.Contain(nameof(OutboundOperation.SourceSearch)));
        Assert.That((await fixture.Journal.ReadAsync()).Any(entry => entry.Operation == OutboundOperation.SourceSearch), Is.False);
    }

    [Test]
    public async Task TheJournalNamesEveryTelegramOperationWithoutItsContent()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(TelegramFixture.Channel());
        await fixture.Feed.ChannelsAsync(CancellationToken.None);
        await fixture.Feed.RefreshAsync(TelegramFixture.Channel(), CancellationToken.None);
        await CollectAsync(fixture.Search, CancellationToken.None);

        var names = fixture.Library.Read(c => Core.Library.Data.Sql.Query(c, "SELECT operation FROM outbound_log", r => r.GetString(0)));
        Assert.That(names, Is.SupersetOf(new[] { "telegram.login", "telegram.dialogs", "telegram.feed", "telegram.search" }));
        var rows = fixture.Library.Read(c => Core.Library.Data.Sql.Query(c, "SELECT * FROM outbound_log", r =>
            string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : r.GetValue(i).ToString()))));
        Assert.That(rows, Has.None.Contains("79000000000").And.None.Contains("Кукушка").And.None.Contains("11111"));
        var labels = new Dictionary<OutboundOperation, string>
        {
            [OutboundOperation.TelegramLogin] = "Telegram: вход",
            [OutboundOperation.TelegramSession] = "Telegram: сессия",
            [OutboundOperation.TelegramDialogs] = "Telegram: каналы",
            [OutboundOperation.TelegramFeed] = "Telegram: лента",
            [OutboundOperation.TelegramSearch] = "Telegram: поиск",
            [OutboundOperation.TelegramDownload] = "Telegram: загрузка",
        };
        foreach (var (operation, label) in labels)
            Assert.That(ViewModels.OutboundLogViewModel.Format(new OutboundEntry(operation, OutboundProvider.Telegram, default, true, false), default).Text,
                Is.EqualTo(label));
    }

    private static async Task<List<RawResult>> CollectAsync(ISearchSource source, CancellationToken token)
    {
        var results = new List<RawResult>();
        await foreach (var result in source.SearchAsync("Кукушка", Find, token))
            results.Add(result);
        return results;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private sealed class OtherSource : ISearchSource
    {
        public string Id => "Other";
        public string DisplayName => "Другой";
        public OutboundProvider Provider => OutboundProvider.YouTubeMusic;
        public bool IsEnabled => true;
        public bool CanPreview => false;

        public async IAsyncEnumerable<RawResult> SearchAsync(string query, OutboundIntent intent,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new RawResult(RawKind.Track, "Other", "x1", "Кукушка", ["Кино"], null, 240_000, 1);
        }
    }
}
