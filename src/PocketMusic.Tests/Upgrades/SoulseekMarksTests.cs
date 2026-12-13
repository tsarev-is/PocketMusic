using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Health;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Sources.Soulseek;

namespace PocketMusic.Tests.Upgrades;

/// <summary>
/// «Отметки Soulseek»: the marks of library tracks, the searches while the client is connected for another reason, what they find, and the
/// end of searches that find almost nothing.
/// </summary>
public sealed class SoulseekMarksTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(20);

    [Test]
    public async Task AMarkOfATrackInTheLibraryStays()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.TrackAsync("Кукушка");

        Assert.That(await rig.Marks.MarkAsync(track, true), Is.True);
        rig.Restart();

        var listed = await rig.Marks.ListAsync();
        Assert.That(listed.Select(m => (m.TrackId, m.Title, m.State)), Is.EqualTo(new[] { (track, "Кукушка", MarkState.Waiting) }));
        Assert.That(await rig.Marks.MarkAsync(track, false), Is.False);
        Assert.That(await rig.Marks.ListAsync(), Is.Empty);
    }

    [Test]
    public async Task WithoutTheConsentAMarkIsNeverSearched()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Marks.MarkAsync(await rig.TrackAsync("Кукушка"), true);

        rig.Marks.Start();
        await rig.Fixture.SignInAsync();
        await Task.Delay(200);

        Assert.That(rig.Wishes, Is.Zero);
    }

    [Test]
    public async Task ASearchNeverConnectsTheClient()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Marks.MarkAsync(await rig.TrackAsync("Кукушка"), true);
        await rig.Marks.SetEnabledAsync(true);

        rig.Marks.Start();
        await rig.AdvanceAsync(TimeSpan.FromHours(2));

        Assert.That((rig.Wishes, rig.Fixture.Wire.Logins.Count), Is.EqualTo((0, 0)));
    }

    [Test]
    public async Task OneSearchAnIntervalOfTheServer_AlsoAfterARestart()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Marks.MarkAsync(await rig.TrackAsync("Кукушка"), true);
        await rig.Marks.MarkAsync(await rig.TrackAsync("Звезда"), true);
        await rig.Marks.SetEnabledAsync(true);
        rig.Marks.Start();
        await rig.Fixture.SignInAsync();
        await rig.WishesAsync(1);

        for (var i = 0; i < 4; i++)
        {
            await rig.UseClientAsync();
            await rig.AdvanceAsync(TimeSpan.FromMinutes(4));
        }

        Assert.That(rig.Wishes, Is.EqualTo(1), "16 minutes of 20");
        rig.Restart();
        rig.Marks.Start();
        await rig.UseClientAsync();
        await Task.Delay(100);
        Assert.That(rig.Wishes, Is.EqualTo(1), "the moment of the last search is kept");

        await rig.AdvanceAsync(TimeSpan.FromMinutes(4));
        await rig.WishesAsync(2);
        var journal = await rig.Fixture.Journal.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Fixture.Wire.Wishes, Has.Some.Contains("кукушка").And.Some.Contains("звезда"), "the marks take turns");
            Assert.That(journal.Where(e => e.Operation == OutboundOperation.SoulseekWishlist).Select(e => e.Provider),
                Is.EqualTo(new OutboundProvider?[] { OutboundProvider.Soulseek, OutboundProvider.Soulseek }));
        });
    }

    [Test]
    public async Task TheServerWithoutAnIntervalGetsNoSearch()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Fixture.Wire.WishlistInterval = null;
        await rig.Marks.MarkAsync(await rig.TrackAsync("Кукушка"), true);
        await rig.Marks.SetEnabledAsync(true);
        rig.Marks.Start();
        await rig.Fixture.SignInAsync();
        await Task.Delay(100);
        Assert.That(rig.Wishes, Is.Zero);

        rig.Fixture.Wire.WishlistInterval = Interval;
        await rig.AdvanceAsync(TimeSpan.FromSeconds(5));
        await rig.WishesAsync(1);
    }

    [Test]
    public async Task TheClientClosesAfterFiveMinutesAsBefore()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Marks.MarkAsync(await rig.TrackAsync("Кукушка"), true);
        await rig.Marks.SetEnabledAsync(true);
        // The search of the mark goes out late: it must not put off the close either.
        rig.Fixture.Wire.WishlistInterval = null;
        rig.Marks.Start();
        await rig.Fixture.SignInAsync();
        await rig.AdvanceAsync(TimeSpan.FromMinutes(4));
        rig.Fixture.Wire.WishlistInterval = Interval;
        await rig.AdvanceAsync(TimeSpan.FromSeconds(5));
        await rig.WishesAsync(1);

        await rig.AdvanceAsync(TimeSpan.FromSeconds(55));
        await DownloadHarness.WaitUntilAsync(() => !rig.Fixture.Wire.Connected, "the close of the idle client");
        await rig.AdvanceAsync(TimeSpan.FromHours(1));

        Assert.That((rig.Wishes, rig.Fixture.Wire.Logins.Count), Is.EqualTo((1, 1)), "nothing connects the client again");
    }

    [Test]
    public async Task AFindWaitsForThePress()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.TrackAsync("Кукушка");
        rig.Answer("Кукушка");
        await rig.SearchAsync(track);

        var find = (await rig.Marks.FindsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That((find.TrackId, find.Title, find.Offered, find.Current), Is.EqualTo((track, "Кукушка", "MP3 320", "MP3 128")));
            Assert.That(rig.Fixture.Wire.Transfers, Is.Empty);
            Assert.That(rig.Jobs, Is.Zero, "no download without a press");
        });
        Assert.That((await rig.Marks.ListAsync()).Single().State, Is.EqualTo(MarkState.Found));

        Assert.That(await rig.Marks.ReplaceAsync(find), Is.EqualTo(BetterCopyStart.Queued));

        var job = (await rig.Fixture.Downloads.Store.GetAllAsync()).Single();
        Assert.That((job.Source, job.Replacement!.TrackId, job.IsUpgrade), Is.EqualTo(("Soulseek", track, false)), "the owner's own replacement, checked like any other");
        Assert.That(await rig.Marks.FindsAsync(), Is.Empty);
    }

    [Test]
    public async Task ARefusedFindIsNotOfferedAgain_TheMarkStays()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.TrackAsync("Кукушка");
        rig.Answer("Кукушка");
        await rig.SearchAsync(track);

        Assert.That(await rig.Marks.RejectAsync((await rig.Marks.FindsAsync()).Single()), Is.True);
        Assert.That(await rig.Marks.FindsAsync(), Is.Empty);
        await rig.UseClientAsync();
        await rig.NextIntervalAsync(2);

        Assert.That((await rig.Marks.ListAsync()).Single().State, Is.EqualTo(MarkState.NothingYet));
        Assert.That(await rig.Marks.FindsAsync(), Is.Empty);
    }

    [Test]
    public async Task ATrackThatSoundsGoodIsNotSearched()
    {
        await using var rig = await Rig.CreateAsync();
        var good = await rig.TrackAsync("Кукушка", kbps: 320);
        await rig.Marks.MarkAsync(good, true);
        await rig.Marks.SetEnabledAsync(true);
        rig.Marks.Start();
        await rig.Fixture.SignInAsync();
        await Task.Delay(200);

        Assert.That((rig.Wishes, (await rig.Marks.ListAsync()).Single().State), Is.EqualTo((0, MarkState.AtTarget)));
    }

    // 6 %: switched off with the reason, the marks stay. 26 %: the searches go on.
    [TestCase(3, false)]
    [TestCase(13, true)]
    public async Task AfterFiftySearchesTheYieldDecides(int found, bool goesOn)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Fixture.Wire.WishlistInterval = TimeSpan.FromSeconds(1);
        for (var i = 0; i < SoulseekMarks.JudgedSearches; i++)
        {
            var title = "Песня" + (char)('а' + i / 10) + (char)('а' + i % 10);
            await rig.Marks.MarkAsync(await rig.TrackAsync(title), true);
            if (i < found)
                rig.Answer(title);
        }

        await rig.Marks.SetEnabledAsync(true);
        rig.Marks.Start();
        await rig.Fixture.SignInAsync();
        for (var i = 1; i <= SoulseekMarks.JudgedSearches; i++)
        {
            await rig.JudgedAsync(i);
            if (i < SoulseekMarks.JudgedSearches)
                Assert.That(rig.Marks.Enabled, Is.True, "not judged before the 50th search");
            if (i == SoulseekMarks.JudgedSearches - 1)
                Assert.That(await rig.Marks.FindsAsync(), Has.Count.EqualTo(found));
            await rig.AdvanceAsync(TimeSpan.FromSeconds(1));
        }

        if (!goesOn)
            await DownloadHarness.WaitUntilAsync(() => !rig.Marks.Enabled, "the searches are switched off");
        Assert.That((rig.Marks.Enabled, rig.Marks.StoppedForYield), Is.EqualTo((goesOn, !goesOn)));
        Assert.That(await rig.Marks.ListAsync(), Has.Count.EqualTo(SoulseekMarks.JudgedSearches), "the marks stay");
        if (goesOn)
            return;
        await rig.Marks.SetEnabledAsync(true);
        Assert.That((rig.Marks.StoppedForYield, rig.Fixture.Library.Count("SELECT count(*) FROM upgrade_mark_search WHERE searches > 1")),
            Is.EqualTo((false, 0L)), "a new consent counts from the start");
    }

    [Test]
    public async Task AReplacedFileEndsItsMark_AndTheNewOneCanBeMarked()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.TrackAsync("Кукушка");
        rig.Answer("Кукушка");
        await rig.SearchAsync(track);
        Assert.That(await rig.Marks.FindsAsync(), Has.Count.EqualTo(1));

        await rig.SwapFileAsync(track);
        Assert.That((await rig.Marks.IsMarkedAsync(track), (await rig.Marks.FindsAsync()).Count), Is.EqualTo((false, 0)));

        Assert.That(await rig.Marks.MarkAsync(track, true), Is.True);
        Assert.That((await rig.Marks.ListAsync()).Single().State, Is.EqualTo(MarkState.Waiting), "what was found for the old file is forgotten");
        Assert.That(rig.Fixture.Library.Count("SELECT count(*) FROM upgrade_mark"), Is.EqualTo(1));
    }

    [Test]
    public async Task APressOnAnOldRowChangesNothing()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.TrackAsync("Кукушка");
        rig.Answer("Кукушка");
        await rig.SearchAsync(track);
        var shown = (await rig.Marks.FindsAsync()).Single();

        // Another copy was found while the sheet was open.
        Assert.That(await rig.Marks.ReplaceAsync(shown with { Copy = "Soulseek:other" }), Is.EqualTo(BetterCopyStart.Changed));
        Assert.That(await rig.Marks.RejectAsync(shown with { Copy = "Soulseek:other" }), Is.False);
        Assert.That(await rig.Marks.FindsAsync(), Has.Count.EqualTo(1));

        // The file was replaced meanwhile and marked again.
        await rig.SwapFileAsync(track);
        await rig.Marks.MarkAsync(track, true);
        Assert.That(await rig.Marks.ReplaceAsync(shown), Is.EqualTo(BetterCopyStart.Changed));
        Assert.That(await rig.Marks.RejectAsync(shown), Is.False);
        Assert.That((rig.Jobs, rig.Fixture.Library.Count("SELECT count(*) FROM replacement_rejection")), Is.EqualTo((0L, 0L)));
    }

    [Test]
    public async Task AMarkTakenAwayStopsItsSearch()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.TrackAsync("Кукушка");
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Fixture.Wire.Search = async (_, _, token) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                stopped.TrySetResult();
            }
        };
        await rig.Marks.MarkAsync(track, true);
        await rig.Marks.SetEnabledAsync(true);
        rig.Marks.Start();
        await rig.Fixture.SignInAsync();
        await rig.WishesAsync(1);

        await rig.Marks.MarkAsync(track, false);

        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(rig.Fixture.Library.Count("SELECT count(*) FROM upgrade_mark_search"), Is.Zero);
    }

    [Test]
    public async Task ASearchWaitsForAnotherBackgroundLoad_AndLooksAgainAfterIt()
    {
        await using var rig = await Rig.CreateAsync();
        var (first, second) = (await rig.TrackAsync("Кукушка"), await rig.TrackAsync("Звезда"));
        await rig.Marks.MarkAsync(first, true);
        await rig.Marks.MarkAsync(second, true);
        await rig.Marks.SetEnabledAsync(true);
        // A step of the upgrades counts the traffic of the whole app now.
        var upgrade = await rig.Network.EnterAsync(CancellationToken.None);
        rig.Marks.Start();
        await rig.Fixture.SignInAsync();
        await Task.Delay(200);
        Assert.That(rig.Wishes, Is.Zero);

        await rig.Marks.MarkAsync(first, false);
        upgrade.Dispose();
        await rig.WishesAsync(1);
        Assert.That(rig.Fixture.Wire.Wishes.Single(), Does.Contain("звезда"), "the mark taken away meanwhile is not sent");
    }

    [Test]
    public async Task AClientThatClosedWhileTheSearchWaitedIsNotOpened()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Marks.MarkAsync(await rig.TrackAsync("Кукушка"), true);
        await rig.Marks.SetEnabledAsync(true);
        var upgrade = await rig.Network.EnterAsync(CancellationToken.None);
        rig.Marks.Start();
        await rig.Fixture.SignInAsync();
        await rig.AdvanceAsync(TimeSpan.FromMinutes(5));
        await DownloadHarness.WaitUntilAsync(() => !rig.Fixture.Wire.Connected, "the close of the idle client");

        upgrade.Dispose();
        await Task.Delay(200);
        Assert.That((rig.Wishes, rig.Fixture.Wire.Logins.Count), Is.EqualTo((0, 1)));
        using var free = await rig.Network.EnterAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    // The downloads found for a mark go out as a download of the owner, never as the wishlist.
    [Test]
    public async Task TheSearchAndTheDownloadHaveTheirOwnOperationsInTheJournal()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.TrackAsync("Кукушка");
        rig.Answer("Кукушка");
        await rig.SearchAsync(track);
        await rig.Marks.ReplaceAsync((await rig.Marks.FindsAsync()).Single());
        var run = rig.Fixture.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => !rig.Fixture.Wire.Transfers.IsEmpty, "the transfer");
        rig.Fixture.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        var journal = await rig.Fixture.Journal.ReadAsync();
        Assert.That(journal.Select(e => (e.Operation, e.Provider)).Distinct(), Is.EquivalentTo(new (OutboundOperation?, OutboundProvider?)[]
        {
            (OutboundOperation.SoulseekLogin, OutboundProvider.Soulseek), (OutboundOperation.SoulseekWishlist, OutboundProvider.Soulseek),
            (OutboundOperation.SoulseekDownload, OutboundProvider.Soulseek),
        }));
    }

    // Ten marks of fifty have a gain: exactly 20 % is enough. Nine are not.
    [TestCase(10, true)]
    [TestCase(9, false)]
    public async Task TwentyPercentIsTheBoundary(int gains, bool goesOn)
    {
        await using var rig = await Rig.CreateAsync();
        await rig.JudgedBeforeAsync(tracks: 49, gains: gains, searches: 49);

        await rig.SearchAsync(await rig.TrackAsync("Кукушка"), judged: 50);

        await rig.SettledAsync(goesOn);
    }

    [Test]
    public async Task RemovedMarksCountAsSearches_ButNotInTheShare()
    {
        await using var rig = await Rig.CreateAsync();
        // 40 searches of marks taken away, all without a gain; of the five marks left two have one.
        await rig.JudgedBeforeAsync(tracks: 40, gains: 0, searches: 40, marked: false);
        await rig.JudgedBeforeAsync(tracks: 5, gains: 2, searches: 9);

        await rig.SearchAsync(await rig.TrackAsync("Кукушка"), judged: 50);

        await rig.SettledAsync(goesOn: true);
    }

    [Test]
    public async Task RepeatedSearchesOfAFewMarksAreJudgedByTheTracks()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.JudgedBeforeAsync(tracks: 5, gains: 1, searches: 49);

        await rig.SearchAsync(await rig.TrackAsync("Кукушка"), judged: 50);

        await rig.SettledAsync(goesOn: false);
    }

    [Test]
    public async Task ALongListIsJudgedByTheMarksThatHadTheirTurn()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.JudgedBeforeAsync(tracks: 49, gains: 15, searches: 49);
        await rig.JudgedBeforeAsync(tracks: 100, gains: 0, searches: 0);

        // 15 of 50 searched tracks have a gain; that 100 others wait for their turn is not a low yield.
        await rig.SearchAsync(await rig.TrackAsync("Кукушка"), judged: 50);

        await rig.SettledAsync(goesOn: true);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly MemorySettings _settings = new();
        private readonly List<string> _answers = [];

        private Rig(SoulseekFixture fixture)
        {
            Fixture = fixture;
            fixture.BuildRunner();
            fixture.Wire.Search = (query, found, _) =>
            {
                foreach (var title in _answers.Where(title => query.Contains(title, StringComparison.OrdinalIgnoreCase)))
                    found(new(new("peer", true, 0, 200_000), new($@"Music\Artist\2003 - Album [MP3 320]\01. Artist - {title}.mp3", 8_000_000, Seconds: 200, Bitrate: 320)));
                return Task.CompletedTask;
            };
            Marks = Build();
        }

        public SoulseekFixture Fixture { get; }

        public SoulseekMarks Marks { get; private set; }

        public BackgroundNetwork Network { get; } = new();

        public int Wishes => Fixture.Wire.Wishes.Count;

        public long Jobs => Fixture.Library.Count("SELECT count(*) FROM download_job");

        public static async Task<Rig> CreateAsync() => new(await SoulseekFixture.CreateAsync());

        public void Restart()
        {
            Marks.Dispose();
            Marks = Build();
        }

        public async Task<long> TrackAsync(string title, int kbps = 128)
        {
            var (track, file) = await Fixture.Library.TrackAsync(title);
            await Fixture.Library.AnalysedAsync(file, kbps: kbps);
            return track;
        }

        public void Answer(string title) => _answers.Add(title);

        // Marks a track, allows the searches, connects the client and waits until the first search is judged.
        public async Task SearchAsync(long track, int judged = 1)
        {
            await Marks.MarkAsync(track, true);
            await Marks.SetEnabledAsync(true);
            Marks.Start();
            await Fixture.SignInAsync();
            await JudgedAsync(judged);
        }

        /// <summary>
        /// Marked tracks (or tracks whose mark is gone) with the searches they had, made by hand; the next search is of another mark.
        /// </summary>
        public async Task JudgedBeforeAsync(int tracks, int gains, int searches, bool marked = true)
        {
            // The consent clears the counts, so it is given first.
            await Marks.SetEnabledAsync(true);
            for (var i = 0; i < tracks; i++)
            {
                var track = await TrackAsync("Старая песня " + Guid.NewGuid().ToString("N"));
                if (marked)
                    await Marks.MarkAsync(track, true);
                var own = searches / tracks + (i < searches % tracks ? 1 : 0);
                if (own > 0)
                    await Fixture.Library.Writer.ExecuteAsync(c => c.Execute(
                        """
                        INSERT INTO upgrade_mark_search (track_id, file_id, searches, gain, searched_at)
                        SELECT track_id, file_id, @n, @g, @now FROM track_file WHERE track_id = @t AND is_primary = 1
                        """, ("@t", track), ("@n", own), ("@g", i < gains), ("@now", Fixture.Library.Time.GetUtcNow().ToUnixTimeMilliseconds())));
                else if (marked)
                    // It waits behind the mark the test searches.
                    await Fixture.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE upgrade_mark SET created_at = created_at + 1000 WHERE track_id = @t", ("@t", track)));
            }
        }

        public async Task SettledAsync(bool goesOn)
        {
            if (!goesOn)
                await DownloadHarness.WaitUntilAsync(() => !Marks.Enabled, "the searches are switched off");
            await Task.Delay(50);
            Assert.That((Marks.Enabled, Marks.StoppedForYield), Is.EqualTo((goesOn, !goesOn)));
        }

        /// <summary>
        /// The file of a track is replaced by another one, as by the replacement journal.
        /// </summary>
        public async Task SwapFileAsync(long track)
        {
            var (other, file) = await Fixture.Library.TrackAsync("Другой файл");
            await Fixture.Library.Writer.ExecuteAsync(c =>
            {
                c.Execute("DELETE FROM track_file WHERE track_id IN (@t, @o)", ("@t", track), ("@o", other));
                c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", track), ("@f", file));
            });
            await Fixture.Library.AnalysedAsync(file, kbps: 128);
        }

        public Task WishesAsync(int count) => DownloadHarness.WaitUntilAsync(() => Wishes >= count, $"search {count} of the marks");

        public Task JudgedAsync(int searches) => DownloadHarness.WaitUntilAsync(
            () => Fixture.Library.Count("SELECT coalesce(sum(searches), 0) FROM upgrade_mark_search") >= searches, $"the judgement of search {searches}");

        // The clock moves in small steps, so that each wait set meanwhile starts from its own moment.
        public async Task AdvanceAsync(TimeSpan time)
        {
            await Task.Delay(30);
            Fixture.Library.Time.Advance(time);
            await Task.Delay(30);
        }

        public async Task NextIntervalAsync(int searches)
        {
            for (var i = 0; i < 5; i++)
            {
                await UseClientAsync();
                await AdvanceAsync(TimeSpan.FromMinutes(4));
            }

            await JudgedAsync(searches);
        }

        // The owner searches something in Soulseek: the client is connected for that.
        public async Task UseClientAsync()
        {
            using (Fixture.Session.Use(download: false))
                await Fixture.Session.ConnectAsync(CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            Marks.Dispose();
            await Fixture.DisposeAsync();
        }

        private SoulseekMarks Build()
        {
            var library = Fixture.Library;
            var rejections = new ReplacementRejections(library.Writer, library.Time);
            var copies = new BetterCopySearch(library.Writer, OnlineRig.Create(library, new FakeSource(), Fixture.Network), rejections, Fixture.Downloads.Swaps(),
                Fixture.Coordinator, library.Time, library.Log.For<BetterCopySearch>());
            return new SoulseekMarks(library.Writer, Fixture.Session, Fixture.Services, copies, rejections, _settings,
                Network, library.Time, library.Log.For<SoulseekMarks>());
        }
    }
}
