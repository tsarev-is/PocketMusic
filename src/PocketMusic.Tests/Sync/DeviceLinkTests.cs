using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Sync;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Sync;

/// <summary>
/// What two paired devices exchange without a word of the owner.
/// </summary>
public sealed class DeviceLinkTests
{
    private static readonly string Today = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private SyncPair _pair = null!;

    private SyncSide Host => _pair.Host;

    private SyncSide Guest => _pair.Guest;

    [SetUp]
    public async Task SetUp()
    {
        _pair = await SyncPair.CreateAsync();
        await Host.PutAsync(("One", 1), ("Two", 2), ("Three", 3));
        await _pair.SyncedAsync();
        // The computer listens although its page is closed.
        _ = Host.Device.StayAsync(_over.Token);
        Host.Device.Dismiss();
        Host.Device.Close();
        await SyncPair.UntilAsync(() => Host.Device.Port != 0);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _over.CancelAsync();
        _over = new();
        await _pair.DisposeAsync();
    }

    private CancellationTokenSource _over = new();

    private async Task<string> ComputerAsync() => (await Guest.Device.DevicesAsync())!.Single().Id;

    private async Task<SyncTalked> TalkAsync()
    {
        var (news, failure) = await Guest.Device.TalkAsync(await ComputerAsync(), CancellationToken.None);
        Assert.That(failure, Is.EqualTo(SyncFailure.None), string.Join('\n', Guest.Library.Log.Entries.Concat(Host.Library.Log.Entries).TakeLast(8)));
        return news!;
    }

    /// <summary>
    /// A device with a player that only keeps its queue.
    /// </summary>
    private sealed class Linked : IQueueTransfer
    {
        public Linked(SyncSide side)
        {
            Store = new(side.Library.Writer, side.Time, NullLogger<PlaybackSnapshotStore>.Instance);
            Link = new(side.Device, side.Moments, new(side.Settings), this, Player, Store, new(side.Library.Writer), side.Playing, Presence, Network, side.Time, side.Library.Log.For<DeviceLink>());
            Link.QueueChanged += name => Arrived.Add(name);
        }

        public PlaybackSnapshotStore Store { get; }

        public CoordinatorPlayback Player { get; } = new();

        public AppPresence Presence { get; } = new() { IsVisible = true };

        public FakeNetwork Network { get; } = new();

        public DeviceLink Link { get; }

        public List<string?> Arrived { get; } = [];

        public PlaybackSnapshot? Taken { get; private set; }

        /// <summary>
        /// How often the player keeps its queue, because the music still fades out.
        /// </summary>
        public int Fades { get; set; }

        public async Task<bool> TakeOverAsync(PlaybackSnapshot queue)
        {
            if (Fades-- > 0)
                return false;
            Taken = queue;
            Player.Engine.TakeOver(queue);
            await Store.SaveAsync(queue, writeQueue: true);
            return true;
        }
    }

    private static PlaybackSnapshot Queue(long position, params long[] tracks) => new(new PlaybackQueue
    {
        Entries = [.. tracks.Select((track, i) => new QueueEntry(i + 1, track, QueuePart.Source, i))], CurrentIndex = tracks.Length - 1, Repeat = RepeatMode.All,
        Source = new("album", "7", "Album"),
    }, position);

    [Test]
    public async Task CopiesKeptAsTwoTracksOnOneDevice_AreNotMergedOnTheOther()
    {
        long File(SyncSide side, string title) => side.Library.Database.Read(c => c.Scalar<long>("SELECT file_id FROM track_file WHERE track_id = @t", ("@t", side.Track(title))));
        string Hash(SyncSide side, string title) => side.Library.Database.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", File(side, title))))!;
        string[] Kept(SyncSide side) => [.. side.Library.Database.Read(c => c.Query("SELECT subject_key FROM health_dismissal WHERE kind = 'duplicate_pair'", r => r.GetString(0)))];
        Task AnswerAsync(string key, long at) => Guest.Library.Writer.ExecuteAsync(c =>
            c.Execute("INSERT INTO health_dismissal (kind, subject_key, created_at) VALUES ('duplicate_pair', @k, @at)", ("@k", key), ("@at", at)));

        // Answered before the hashes were known: only the numbers the files have on that device.
        await AnswerAsync(DuplicateFinder.PairKey($"file:{File(Guest, "One")}", $"file:{File(Guest, "Two")}"), at: 1);
        await AnswerAsync(DuplicateFinder.PairKey(Hash(Guest, "One"), Hash(Guest, "Three")), Guest.Time.GetUtcNow().ToUnixTimeMilliseconds());
        await TalkAsync();

        Assert.That(Kept(Host), Is.EqualTo(new[] { DuplicateFinder.PairKey(Hash(Host, "One"), Hash(Host, "Two")) }), "an answer of this second can still be taken back");
        await TalkAsync();
        Assert.That(Kept(Host), Has.Length.EqualTo(1));
    }

    [Test]
    public void AVersionThatDoesNotTellOfCopies_IsHeardToo()
    {
        var word = JsonSerializer.Deserialize("{}", SyncJson.Default.SyncNews)! with { Tracks = [], Plays = [], Mixes = [], Settings = [], Podcasts = [], Episodes = [] };
        var greeting = new SyncGreeting(0, -1, 0, 0);

        Assert.DoesNotThrowAsync(() => Host.Moments.HearAsync("phone", "computer", greeting, greeting, word, ahead: 0));
    }

    [Test]
    public async Task TheComputer_GoesOnWhereThePhoneStopped_AndItsOwnQueueCanComeBack()
    {
        var (computer, phone) = (new Linked(Host), new Linked(Guest));
        await computer.Link.RunBrieflyAsync();
        await computer.Store.SaveAsync(Queue(5_000, Host.Track("Three")), writeQueue: true);
        // More than the clocks of the two are compared by.
        await Task.Delay(400);
        await phone.Store.SaveAsync(Queue(61_000, Guest.Track("One"), Guest.Track("Two")), writeQueue: true);

        await TalkAsync();
        await SyncPair.UntilAsync(() => computer.Arrived.Count == 1);

        var here = await computer.Store.ReadAsync();
        Assert.That(here.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new[] { Host.Track("One"), Host.Track("Two") }));
        Assert.That((here.Queue.CurrentIndex, here.PositionMs, here.Queue.Repeat, computer.Arrived.Single()), Is.EqualTo((1, 61_000L, RepeatMode.All, "Phone")));
        Assert.That(await computer.Link.BeforeAsync(), Is.EqualTo(new QueueBefore("Phone", "Album")));
        Assert.That(phone.Taken, Is.Null, "what came from the phone does not go back to it");
        await TalkAsync();
        await Task.Delay(200);
        Assert.That(phone.Taken, Is.Null);

        // A minute later on the phone: the same queue, only the place moves, and the way back stays the first one.
        await phone.Store.SaveAsync(Queue(121_000, Guest.Track("One"), Guest.Track("Two")), writeQueue: true);
        await TalkAsync();
        await SyncPair.UntilAsync(() => computer.Taken!.PositionMs == 121_000);
        Assert.That(computer.Arrived, Has.Count.EqualTo(1));

        Assert.That(await computer.Link.BringBackAsync(), Is.True);
        here = await computer.Store.ReadAsync();
        Assert.That((here.Queue.Current!.TrackId, here.PositionMs), Is.EqualTo((Host.Track("Three"), 5_000L)));
        Assert.That(await computer.Link.BeforeAsync(), Is.Null);
        // It is the last word of the owner now, for the phone too.
        await TalkAsync();
        await SyncPair.UntilAsync(() => phone.Taken is not null);
        Assert.That(phone.Taken!.Queue.Current!.TrackId, Is.EqualTo(Guest.Track("Three")));
    }

    [Test]
    public async Task AQueue_StaysWhereMusicPlays_AndWhereTheOwnerDoesNotWantAnother()
    {
        var (computer, phone) = (new Linked(Host), new Linked(Guest));
        await computer.Link.RunBrieflyAsync();
        Host.Playing.Play(Host.Track("Three"));
        await phone.Store.SaveAsync(Queue(61_000, Guest.Track("One")), writeQueue: true);
        await TalkAsync();
        await Task.Delay(200);
        Assert.That(computer.Taken, Is.Null, "music plays there");

        Host.Playing.Pause();
        await Guest.Settings.SetAsync(SyncSwitches.Playback(await ComputerAsync()), false);
        await TalkAsync();
        await Task.Delay(200);
        Assert.That(computer.Taken, Is.Null, "switched off on the phone");

        await Guest.Settings.SetAsync(SyncSwitches.Playback(await ComputerAsync()), true);
        await TalkAsync();
        await SyncPair.UntilAsync(() => computer.Taken is not null);
    }

    private static Task ListenAsync(SyncSide side, string title, long at, bool isOver = true) => side.DoAsync(
        $"""
        INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms, end_reason, surface_type,
            initiated_by, route, last_checkpoint_at_utc, counted)
        SELECT id, recording_id, 's{at}', {at}, 180, {(isOver ? (at + 200_000).ToString() : "NULL")}, 200000, 200000, 200000, {(isOver ? "'completed'" : "NULL")}, 'tracks', 'user', 'speaker', {at}, 1
        FROM track WHERE id = {side.Track(title)}
        """);

    private static string[] Listens(SyncSide side) => side.Lines(
        "SELECT r.title || ' ' || e.started_at_utc FROM play_event e JOIN track t ON t.id = e.track_id JOIN recording r ON r.id = t.recording_id ORDER BY e.started_at_utc, e.id");

    [Test]
    public async Task Listens_AreOnBothDevices_OnceEach()
    {
        const long at = 1_790_000_000_000;
        await ListenAsync(Host, "One", at);
        await ListenAsync(Guest, "Two", at + 1_000_000);
        await ListenAsync(Guest, "Three", at + 2_000_000, isOver: false);

        await TalkAsync();
        await TalkAsync();

        Assert.That(Listens(Host), Is.EqualTo(new[] { $"One {at}", $"Two {at + 1_000_000}" }));
        Assert.That(Listens(Guest), Is.EqualTo(new[] { $"One {at}", $"Two {at + 1_000_000}", $"Three {at + 2_000_000}" }));
        Assert.That(Guest.Library.Count($"SELECT play_count FROM listen_stats WHERE track_id = {Guest.Track("One")}"), Is.EqualTo(1));

        await Guest.DoAsync($"UPDATE play_event SET ended_at_utc = {at + 2_100_000}, end_reason = 'skip_next' WHERE ended_at_utc IS NULL");
        await TalkAsync();
        Assert.That(Listens(Host), Has.Length.EqualTo(3));
        Assert.That(Host.Library.Count("SELECT count(*) FROM play_event WHERE end_reason = 'skip_next'"), Is.EqualTo(1));
    }

    [Test]
    public async Task ManyListens_ComeInSeveralParts()
    {
        await Guest.DoAsync(
            $"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 4500)
            INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, end_reason, surface_type, initiated_by, route, last_checkpoint_at_utc)
            SELECT t.id, t.recording_id, 's', 1790000000000 + i * 1000, 0, 1790000000500 + i * 1000, 'completed', 'tracks', 'user', 'speaker', 0 FROM n, track t WHERE t.id = {Guest.Track("One")}
            """);

        await TalkAsync();

        Assert.That(Host.Library.Count("SELECT count(*) FROM play_event"), Is.EqualTo(4500));
    }

    [Test]
    public async Task AListenOfATrackThatIsNotThereYet_ComesAfterTheLibrary()
    {
        await Guest.PutAsync(("Four", 4));
        await ListenAsync(Guest, "Four", 1_790_000_000_000);
        Assert.That((await TalkAsync()).HasChanges, Is.False);
        Assert.That(Listens(Host), Is.Empty);
        var computer = await ComputerAsync();
        Assert.That(await Guest.Moments.HasChangesAsync(computer), Is.True);

        Assert.That(await Guest.Device.QuietAsync(computer, CancellationToken.None), Is.EqualTo(SyncFailure.None));
        await TalkedWhenReadyAsync();

        Assert.That(Listens(Host), Is.EqualTo(new[] { "Four 1790000000000" }));
        Assert.That(Guest.Device.Status.Phase, Is.EqualTo(SyncPhase.Idle), "nothing to be read afterwards");
        Assert.That(Host.Device.Status.Phase, Is.EqualTo(SyncPhase.Idle));
        Assert.That(await Guest.Moments.HasChangesAsync(computer), Is.False);
    }

    private static async Task PublishAsync(SyncSide side, bool remade, params string[] titles)
    {
        var rows = titles.Select(title => new DraftRow(new ExposureEntry("library", 1, null, new(ExplanationKind.AddedLately), side.Track(title)),
            side.Library.Count($"SELECT recording_id FROM track WHERE id = {side.Track(title)}"))).ToArray();
        await side.Editions.PublishAsync([new(EditionCatalog.OnRepeat, 0, DateOnly.FromDateTime(DateTime.Today), rows)], default, remade);
    }

    private static string[] Mix(SyncSide side) => side.Lines(
        $"""
        SELECT r.title FROM generated_issue g JOIN playlist_item i ON i.playlist_id = g.playlist_id JOIN track t ON t.id = i.track_id JOIN recording r ON r.id = t.recording_id
        WHERE g.issue_date = '{Today}' ORDER BY i.pos
        """);

    [Test]
    public async Task Mixes_OfOneDevice_AreTakenOver_AndOfTwoTheFirstOneStays()
    {
        await PublishAsync(Guest, false, "Two", "One");
        Assert.That(Mix(Guest), Is.EqualTo(new[] { "Two", "One" }), "the test itself");
        await TalkAsync();
        Assert.That(Mix(Host), Is.EqualTo(new[] { "Two", "One" }));
        Assert.That(await Host.Editions.MissingAsync(ahead: false, CancellationToken.None), Has.None.Matches<(EditionList List, DateTime At)>(missing => missing.List == EditionCatalog.OnRepeat));

        // Made anew by the owner on the computer: that is the later word.
        await Task.Delay(5);
        await PublishAsync(Host, true, "Three", "Two");
        await TalkAsync();
        Assert.That((Mix(Host), Mix(Guest)), Is.EqualTo((new[] { "Three", "Two" }, new[] { "Three", "Two" })));
    }

    [Test]
    public async Task AQueueOfAMix_StaysOneOfTheAppOnTheOtherDevice()
    {
        var (computer, phone) = (new Linked(Host), new Linked(Guest));
        await computer.Link.RunBrieflyAsync();
        // The same mix has another number on each of the two.
        await Guest.Editions.PublishAsync([new(EditionCatalog.OnRepeat, 0, DateOnly.FromDateTime(DateTime.Today.AddDays(-3)), [])]);
        await PublishAsync(Guest, false, "Two", "One");
        var issue = Guest.Library.Count($"SELECT id FROM generated_issue WHERE issue_date = '{Today}'");
        var source = new QueueSource(EditionCatalog.OnRepeat.Generator, $"issue:{issue}", "On repeat");
        var queue = Queue(5_000, Guest.Track("Two"), Guest.Track("One")).Queue;
        await phone.Store.SaveAsync(new(queue with
        {
            Source = source,
            Entries = [queue.Entries[0] with { Origin = new(PlaybackSurfaces.Playlist, source.Id) }, queue.Entries[1] with { Origin = new(PlaybackSurfaces.Tracks), Part = QueuePart.Manual }],
        }, 5_000), writeQueue: true);

        await TalkAsync();
        await SyncPair.UntilAsync(() => computer.Taken is not null);

        var taken = computer.Taken!.Queue;
        var there = $"issue:{Host.Library.Count($"SELECT id FROM generated_issue WHERE issue_date = '{Today}'")}";
        Assert.That((taken.Source!.Id, taken.Entries[0].EffectiveOrigin.SurfaceId, taken.Entries[1].EffectiveOrigin.SurfaceId), Is.EqualTo((there, there, (string?)null)));
        Assert.That((taken.IsOffer(taken.Entries[0]), taken.IsOffer(taken.Entries[1])), Is.EqualTo((true, false)));
        // One made on the other device alone still counts as a choice of the app.
        var unknown = taken with { Source = source with { Id = null }, Entries = [.. taken.Entries.Select(e => e with { Origin = e.EffectiveOrigin with { SurfaceId = null } })] };
        Assert.That((unknown.IsOffer(unknown.Entries[0]), unknown.IsOffer(unknown.Entries[1])), Is.EqualTo((true, false)));
    }

    [Test]
    public async Task ATrackWhoseFileIsGone_HoldsNothingBack()
    {
        var gone = Guest.Put("Four", 4);
        await Guest.PutAsync(("Five", 5));
        await ListenAsync(Guest, "Four", 1_790_000_000_000);
        await ListenAsync(Guest, "Five", 1_790_001_000_000);
        await PublishAsync(Guest, false, "One", "Four", "Two");
        File.Delete(gone);
        await Guest.Library.ScanAsync();

        await TalkAsync();
        Assert.That((Mix(Host), Listens(Host)), Is.EqualTo((Array.Empty<string>(), Array.Empty<string>())));
        await Guest.Device.QuietAsync(await ComputerAsync(), CancellationToken.None);
        var news = await TalkedWhenReadyAsync();

        Assert.That(Listens(Host), Is.EqualTo(new[] { "Five 1790001000000" }));
        Assert.That(Mix(Host), Is.EqualTo(new[] { "One", "Two" }));
        Assert.That(news.Waits, Is.False);
    }

    [Test]
    public async Task AnEmptyList_SaysNothingToTheOtherDevice()
    {
        await Host.Editions.PublishAsync([new(EditionCatalog.OnRepeat, 0, DateOnly.FromDateTime(DateTime.Today), [])]);
        await TalkAsync();
        Assert.That(Guest.Library.Count("SELECT count(*) FROM generated_issue"), Is.Zero);

        await PublishAsync(Guest, false, "Two", "One");
        await TalkAsync();
        Assert.That(Mix(Host), Is.EqualTo(new[] { "Two", "One" }));
    }

    // The computer may still write down what the sync has brought.
    private async Task<SyncTalked> TalkedWhenReadyAsync()
    {
        while (true)
        {
            if (await Guest.Device.TalkAsync(await ComputerAsync(), CancellationToken.None) is { News: { } news })
                return news;
            await Task.Delay(100);
        }
    }

    [Test]
    public async Task Mixes_MadeOnBothWithoutANetwork_BecomeOne()
    {
        await PublishAsync(Host, false, "One", "Two");
        await Task.Delay(5);
        await PublishAsync(Guest, false, "Three", "Two");

        await TalkAsync();

        Assert.That((Mix(Host), Mix(Guest)), Is.EqualTo((new[] { "One", "Two" }, new[] { "One", "Two" })));
    }

    [Test]
    public async Task ThePhone_WaitsForTheListsTheComputerIsMaking()
    {
        var (computer, phone) = (new Linked(Host), new Linked(Guest));
        await computer.Link.RunBrieflyAsync();
        var making = ((IEditionPartner)computer.Link).Making();
        var asks = ((IEditionPartner)phone.Link).AskAsync(CancellationToken.None);
        await Task.Delay(1500);
        Assert.That(asks.IsCompleted, Is.False);
        await PublishAsync(Host, false, "One", "Two");
        making.Dispose();

        await asks.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(Mix(Guest), Is.EqualTo(new[] { "One", "Two" }));
    }

    [Test]
    public async Task TheLaterSetting_IsOnBoth()
    {
        // A setting is moved more than once.
        await Host.Settings.SetAsync(RecommendationSettings.YearFrom, 1970);
        await Host.Settings.SetAsync(RecommendationSettings.YearFrom, 1980);
        await Task.Delay(20);
        await Guest.Settings.SetAsync(RecommendationSettings.YearFrom, 1990);
        await Host.Settings.SetAsync(RecommendationSettings.YearTo, 2010);

        await TalkAsync();

        foreach (var side in new[] { Host, Guest })
            Assert.That((side.Settings.Get(RecommendationSettings.YearFrom), side.Settings.Get(RecommendationSettings.YearTo)), Is.EqualTo((1990, 2010)), side.Name);
    }

    [Test]
    public async Task TheSettingsOfThePlayer_AreOnBoth_AndTheOnesOfTheDeviceStay()
    {
        await Guest.Settings.SetAsync(SettingsKeys.Autoplay, true);
        await Guest.Settings.SetAsync(SettingsKeys.Smooth, true);
        await Guest.Settings.SetAsync(SettingsKeys.SoftFades, false);
        await Host.Settings.SetAsync(SettingsKeys.Crossfade, 6);
        await Host.Settings.SetAsync(SettingsKeys.LoudnessMode, LoudnessMode.Off);
        await Host.Settings.SetAsync(SettingsKeys.Theme, ThemeChoice.Dark);
        await Host.Settings.SetAsync(SettingsKeys.Preamp, 3);
        var heard = new List<string>();
        Guest.Settings.Changed += heard.Add;

        await TalkAsync();

        foreach (var side in new[] { Host, Guest })
            Assert.That(Player(side.Settings), Is.EqualTo((true, true, false, 6, LoudnessMode.Off)), side.Name);
        // The player hears of it like of a change made here.
        Assert.That(heard, Is.EquivalentTo(new[] { SettingsKeys.Crossfade.Name, SettingsKeys.LoudnessMode.Name }));
        Assert.That((Guest.Settings.Get(SettingsKeys.Theme), Guest.Settings.Get(SettingsKeys.Preamp)), Is.EqualTo((ThemeChoice.System, 0m)));

        // Back to the default is a choice as well.
        await Task.Delay(20);
        await Host.Settings.SetAsync(SettingsKeys.Autoplay, false);
        await TalkAsync();
        Assert.That(Guest.Settings.Get(SettingsKeys.Autoplay), Is.False);

        static (bool, bool, bool, int, LoudnessMode) Player(ISettingsStore settings) => (settings.Get(SettingsKeys.Autoplay), settings.Get(SettingsKeys.Smooth),
            settings.Get(SettingsKeys.SoftFades), settings.Get(SettingsKeys.Crossfade), settings.Get(SettingsKeys.LoudnessMode));
    }

    [Test]
    public async Task Podcasts_AreOnBoth_AndAnEndedSubscriptionIsEndedOnBoth()
    {
        await Host.Podcasts.ImportAsync([new("Show", new Uri("https://example.com/feed"))]);
        await TalkAsync();
        Assert.That(Guest.Lines("SELECT title FROM podcast"), Is.EqualTo(new[] { "Show" }));

        await Task.Delay(20);
        await Guest.Podcasts.RemoveAsync(Guest.Library.Count("SELECT id FROM podcast"));
        await TalkAsync();
        Assert.That(Host.Lines("SELECT title FROM podcast"), Is.Empty);
    }

    private const string Feed = "https://example.com/feed";

    private static async Task SubscribeAsync(SyncSide side, int episodes = 1)
    {
        await side.Podcasts.ImportAsync([new("Show", new Uri(Feed))]);
        await side.DoAsync(
            $"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {episodes})
            INSERT INTO podcast_episode (id, podcast_id, guid, title, published_at, duration_ms, enclosure_url, mime, size, description, explicit)
            SELECT 'e' || i, (SELECT id FROM podcast), 'guid' || i, 'Episode ' || i, i, 1800000, 'https://example.com/' || i, 'audio/mpeg', 1, '', 0 FROM n
            """);
    }

    [Test]
    public async Task APodcastThatMoved_KeepsItsPlacesOnTheOtherDevice([Values] bool tellsAddress)
    {
        await SubscribeAsync(Host);
        await TalkAsync();
        var show = Guest.Library.Count("SELECT id FROM podcast");
        await Guest.DoAsync($"DELETE FROM podcast; UPDATE sqlite_sequence SET seq = 0 WHERE name = 'podcast'");
        await SubscribeAsync(Guest);
        show = Guest.Library.Count("SELECT id FROM podcast");
        await Guest.DoAsync($"INSERT INTO podcast_progress VALUES ('e1', {show}, 600000, 0, 5)");
        await Task.Delay(20);
        // The app of before did not say where the feed is now.
        await Host.DoAsync("UPDATE podcast SET feed_url = 'https://example.com/new'"
            + (tellsAddress ? $"; INSERT INTO app_state (key, value) VALUES ('podcast.moved:{Feed}', 'https://example.com/new')" : ""));

        await TalkAsync();
        await TalkAsync();

        Assert.That(Guest.Lines("SELECT id || ' ' || feed_url FROM podcast"), Is.EqualTo(new[] { $"{show} https://example.com/new" }));
        Assert.That(Guest.Library.Count("SELECT position_ms FROM podcast_progress"), Is.EqualTo(600_000));
        Assert.That((await Guest.Podcasts.MovedAsync())[new Uri(Feed)], Is.EqualTo(new Uri("https://example.com/new")));
        Assert.That(Host.Lines("SELECT feed_url FROM podcast"), Is.EqualTo(new[] { "https://example.com/new" }));
    }

    [Test]
    public async Task ASubscriptionBegunAgain_Stays_WhenAClockIsSetBack()
    {
        await SubscribeAsync(Host);
        await TalkAsync();
        await Task.Delay(20);
        await Host.Podcasts.RemoveAsync(Host.Library.Count("SELECT id FROM podcast"));
        await TalkAsync();
        Assert.That(Guest.Lines("SELECT title FROM podcast"), Is.Empty);
        await Task.Delay(20);
        await SubscribeAsync(Guest);

        // The removal of before is an hour younger now, as the phone sees it.
        Host.Time.Shift = TimeSpan.FromHours(-1);
        await TalkAsync();

        Assert.That(Guest.Lines("SELECT title FROM podcast"), Is.EqualTo(new[] { "Show" }));
    }

    [Test]
    public async Task ADecisionThatChangesNothing_IsRememberedWithItsTime()
    {
        await SubscribeAsync(Guest);
        var begun = Guest.Library.Count("SELECT at FROM sync_podcast");
        Task TellAsync(string peer, string feed, long at, bool gone) => Guest.Podcasts.TakeShowsAsync(peer, [new(feed, "Show", at, gone)], time => time);

        // Another computer has ended it and begun it again; the one that only ended it comes later with the older word.
        await TellAsync("a", Feed, begun + 60_000, gone: false);
        await TellAsync("b", Feed, begun + 30_000, gone: true);
        Assert.That(Guest.Lines("SELECT title FROM podcast"), Is.EqualTo(new[] { "Show" }));

        await TellAsync("a", "https://example.com/other", begun + 60_000, gone: true);
        await TellAsync("b", "https://example.com/other", begun + 30_000, gone: false);
        Assert.That(Guest.Lines("SELECT title FROM podcast"), Has.Length.EqualTo(1), "an unknown subscription that was ended");

        // The time of a removal is the one of the owner, not the moment it came here.
        await TellAsync("a", Feed, begun + 90_000, gone: true);
        Assert.That(Guest.Lines($"SELECT at || ' ' || gone FROM sync_podcast WHERE feed = '{Feed}'"), Is.EqualTo(new[] { $"{begun + 90_000} 1" }));
    }

    [Test]
    public async Task ThePlacesInManyEpisodes_AllComeOver()
    {
        await SubscribeAsync(Host, 450);
        await SubscribeAsync(Guest, 450);
        await Guest.DoAsync("INSERT INTO podcast_progress SELECT id, podcast_id, 1000, 0, published_at FROM podcast_episode");

        await TalkAsync();

        Assert.That(Host.Library.Count("SELECT count(*) FROM podcast_progress"), Is.EqualTo(450));
        // An episode that is here only now has its place too.
        await Host.DoAsync("DELETE FROM podcast_episode WHERE id = 'e3'; INSERT INTO podcast_episode (id, podcast_id, guid, title, published_at, duration_ms, enclosure_url, mime, size, "
            + "description, explicit) SELECT 'e3', podcast_id, 'guid3', title, 3, duration_ms, enclosure_url, mime, size, '', 0 FROM podcast_episode WHERE id = 'e4'");
        await TalkAsync();
        Assert.That(Host.Library.Count("SELECT count(*) FROM podcast_progress"), Is.EqualTo(450));
    }

    [Test]
    public async Task ADeviceForgottenDuringATalk_LeavesNothingBehind()
    {
        await Guest.DoAsync(
            $"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 9000)
            INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, end_reason, surface_type, initiated_by, route, last_checkpoint_at_utc)
            SELECT t.id, t.recording_id, 's', 1790000000000 + i * 1000, 0, 1790000000500 + i * 1000, 'completed', 'tracks', 'user', 'speaker', 0 FROM n, track t WHERE t.id = {Guest.Track("One")}
            """);
        var phone = (await Host.Device.DevicesAsync())!.Single().Id;
        var forgotten = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Host.Wrap = stream => new TornStream(stream, 1_000_000, () => forgotten.TrySetResult(Host.Device.ForgetAsync(phone)));

        var talk = Guest.Device.TalkAsync(await ComputerAsync(), CancellationToken.None);
        Assert.That(await (await forgotten.Task.WaitAsync(TimeSpan.FromSeconds(20))).WaitAsync(TimeSpan.FromSeconds(20)));
        var listens = Host.Library.Count("SELECT count(*) FROM play_event");
        Assert.That((await talk).News, Is.Null);
        await Task.Delay(200);

        Assert.That(Host.Library.Count("SELECT (SELECT count(*) FROM sync_peer) + (SELECT count(*) FROM sync_heard)"), Is.Zero);
        Assert.That(Host.Library.Count("SELECT count(*) FROM play_event"), Is.EqualTo(listens).And.LessThan(9000));
    }

    [Test]
    public async Task FilesThatStayedAway_ComeOnceTheSwitchIsOnAgain()
    {
        var computer = await ComputerAsync();
        await Guest.Settings.SetAsync(SyncSwitches.Music(computer), false);
        await Host.PutAsync(("Four", 4));
        await new Linked(Guest) { Presence = { IsVisible = false } }.Link.VisitAsync(CancellationToken.None);
        Assert.That((Guest.Track("Four"), await Guest.Moments.HasChangesAsync(computer)), Is.EqualTo((0L, false)));

        await Guest.Settings.SetAsync(SyncSwitches.Music(computer), true);
        await new Linked(Guest).Link.VisitAsync(CancellationToken.None);

        Assert.That(Guest.Track("Four"), Is.Positive);
        Assert.That(await Guest.Moments.WantsSyncAsync(computer, music: true), Is.False);
    }

    [Test]
    public async Task AQueueWithANewTrack_IsWholeAfterTheLibrary()
    {
        var (computer, phone) = (new Linked(Host), new Linked(Guest));
        await computer.Link.RunBrieflyAsync();
        await Guest.PutAsync(("Four", 4));
        await phone.Store.SaveAsync(Queue(61_000, Guest.Track("Four"), Guest.Track("One")), writeQueue: true);
        await TalkAsync();
        await SyncPair.UntilAsync(() => computer.Taken is not null);
        Assert.That(computer.Taken!.Queue.Entries, Has.Length.EqualTo(1));

        await Guest.Device.QuietAsync(await ComputerAsync(), CancellationToken.None);
        await TalkedWhenReadyAsync();

        await SyncPair.UntilAsync(() => computer.Taken!.Queue.Entries.Length == 2);
        Assert.That(phone.Taken, Is.Null);
    }

    [Test]
    public async Task AQueue_DoesNotReplaceWhatTheOwnerDidDuringTheTalk()
    {
        var (computer, phone) = (new Linked(Host), new Linked(Guest));
        await computer.Link.RunBrieflyAsync();
        await phone.Store.SaveAsync(Queue(61_000, Guest.Track("One")), writeQueue: true);
        var (asked, goesOn) = (new TaskCompletionSource(), new TaskCompletionSource<bool>());
        var other = computer.Link.KeepAsync(Queue(1, Host.Track("Two")), "Phone", _ =>
        {
            asked.SetResult();
            return goesOn.Task;
        });
        await asked.Task;
        await TalkAsync();
        await Task.Delay(400);
        await computer.Store.SaveAsync(Queue(5_000, Host.Track("Three")), writeQueue: true);
        goesOn.SetResult(false);
        await other;
        await Task.Delay(300);

        Assert.That(computer.Taken, Is.Null);
        Assert.That((await computer.Store.ReadAsync()).Queue.Current!.TrackId, Is.EqualTo(Host.Track("Three")));
    }

    private async Task<(Linked Computer, Linked Phone)> ReplacedAsync()
    {
        var (computer, phone) = (new Linked(Host), new Linked(Guest));
        await computer.Link.RunBrieflyAsync();
        await computer.Store.SaveAsync(Queue(5_000, Host.Track("Three")), writeQueue: true);
        await Task.Delay(400);
        await phone.Store.SaveAsync(Queue(61_000, Guest.Track("One")), writeQueue: true);
        await TalkAsync();
        await SyncPair.UntilAsync(() => computer.Arrived.Contains("Phone"));
        return (computer, phone);
    }

    [Test]
    public async Task TheWayBack_LeadsToTheOwnQueue_AlsoAfterASecondOneOfTheOtherDevice()
    {
        var (computer, phone) = await ReplacedAsync();
        await Task.Delay(20);
        var next = Queue(3_000, Guest.Track("Two"));
        await phone.Store.SaveAsync(next with { Queue = next.Queue with { Source = new("artist", "9", "Artist") } }, writeQueue: true);
        await TalkAsync();
        await SyncPair.UntilAsync(() => computer.Arrived.Count(name => name == "Phone") == 2);

        Assert.That(await computer.Link.BeforeAsync(), Is.EqualTo(new QueueBefore("Phone", "Album")));
        // The music that sounds fades out first.
        computer.Fades = 3;
        Assert.That(await computer.Link.BringBackAsync(), Is.True);
        Assert.That((await computer.Store.ReadAsync()).Queue.Current!.TrackId, Is.EqualTo(Host.Track("Three")));
    }

    [Test]
    public async Task TheWayBack_IsGone_OnceTheOwnerHasChosenSomethingElse()
    {
        var (computer, _) = await ReplacedAsync();
        Assert.That(await computer.Link.BeforeAsync(), Is.Not.Null);
        var told = computer.Arrived.Count;

        computer.Player.Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "8", "Another"), [Host.Track("Two")], 0), play: false);

        Assert.That(computer.Arrived.Skip(told), Is.EqualTo(new string?[] { null }), "the bar goes");
        Assert.That(await computer.Link.BringBackAsync(), Is.False);
        Assert.That(computer.Player.State.Queue.Current!.TrackId, Is.EqualTo(Host.Track("Two")));
    }

    [Test]
    public async Task TheJournal_IsToldWithItsDevice_AndWhatCountsThere()
    {
        const long at = 1_790_000_000_000;
        var list = await Guest.Playlists.CreateAsync("Sleep", [Guest.Track("One")]);
        await Guest.Playlists.SetExcludedAsync(list, true);
        await ListenAsync(Guest, "One", at);
        await Guest.DoAsync($"UPDATE play_event SET surface_type = 'playlist', surface_id = '{list}'");
        await ListenAsync(Guest, "Two", at + 1_000_000);
        await Guest.Library.Commands.TrashTracksAsync([Guest.Track("Two")]);

        await TalkAsync();

        Assert.That(Listens(Host), Is.EqualTo(new[] { $"One {at}", $"Two {at + 1_000_000}" }), "also of a track in the trash");
        Assert.That(Host.Lines("SELECT excluded || '' FROM play_event ORDER BY id"), Is.EqualTo(new[] { "1", "0" }));
        // A restored journal keeps the device it was made on.
        Assert.That(Guest.Lines("SELECT origin || at FROM sync_play ORDER BY at"), Is.EqualTo(Host.Lines("SELECT origin || at FROM sync_play ORDER BY at")).And.Length.EqualTo(2));

        await Guest.DoAsync("DELETE FROM play_event");
        await TalkAsync();
        Assert.That(Host.Library.Count("SELECT plays FROM sync_peer"), Is.Zero, "the numbers of a cleared journal begin anew");
    }

    [Test]
    public async Task AnOldMixMadeAnew_IsNotReplacedByTheOrdinaryOneOfItsDay()
    {
        static Task MakeAsync(SyncSide side, int day, bool remade, string title) => side.Editions.PublishAsync([new(EditionCatalog.OnRepeat, 0,
            DateOnly.FromDateTime(DateTime.Today.AddDays(day)), [new(new ExposureEntry("library", 1, null, null, side.Track(title)),
                side.Library.Count($"SELECT recording_id FROM track WHERE id = {side.Track(title)}"))])], default, remade);
        await MakeAsync(Guest, -5, false, "One");
        await MakeAsync(Host, -5, true, "Two");
        await MakeAsync(Host, -1, false, "One");
        await MakeAsync(Host, 0, false, "One");
        var mine = Host.Lines("SELECT id || '/' || issue_date FROM generated_issue ORDER BY id");

        await TalkAsync();

        Assert.That(Host.Lines("SELECT id || '/' || issue_date FROM generated_issue ORDER BY id"), Is.EqualTo(mine));
    }

    [Test]
    public async Task ADeviceTheOwnerSwitchedOff_IsNotAnswered_ButTheButtonWorks()
    {
        var phone = (await Host.Device.DevicesAsync())!.Single().Id;
        await Host.Settings.SetAsync(SyncSwitches.Auto(phone), false);
        var computer = await ComputerAsync();

        Assert.That((await Guest.Device.TalkAsync(computer, CancellationToken.None)).Failure, Is.EqualTo(SyncFailure.Busy));
        Assert.That(await Guest.Device.QuietAsync(computer, CancellationToken.None), Is.EqualTo(SyncFailure.Busy));
        await Guest.Device.SyncAsync(computer);
        Assert.That(Guest.Device.Status.Phase, Is.EqualTo(SyncPhase.Done));
    }

    [Test]
    public async Task WithoutTheFiles_TheRestGoesOver_AndTheyComeWhenWanted()
    {
        var computer = await ComputerAsync();
        await Guest.Settings.SetAsync(SyncSwitches.Music(computer), false);
        await Host.PutAsync(("Four", 4));
        await Host.Playlists.CreateAsync("List", [Host.Track("One"), Host.Track("Four")]);

        Assert.That(await Guest.Device.QuietAsync(computer, CancellationToken.None), Is.EqualTo(SyncFailure.None));
        Assert.That(Guest.Track("Four"), Is.Zero);
        Assert.That(Guest.Content, Does.Contain("list List: One"));

        await Guest.Settings.SetAsync(SyncSwitches.Music(computer), true);
        Assert.That(await Guest.Device.QuietAsync(computer, CancellationToken.None), Is.EqualTo(SyncFailure.None));
        Assert.That(Guest.Content, Is.EqualTo(Host.Content));
        Assert.That(Host.Content, Does.Contain("list List: One, Four"));
    }

    [Test]
    public async Task TheButton_TakesOverASyncTheAppHasBegun()
    {
        await Host.PutAsync(("Four", 4));
        var computer = await ComputerAsync();
        using var work = new HeldSync(Guest.Device);
        var quiet = Guest.Device.QuietAsync(computer, CancellationToken.None);
        await SyncPair.UntilAsync(() => work.IsHeld);
        var pressed = Guest.Device.SyncAsync(computer);
        await Task.Delay(100);
        work.Dispose();

        await pressed.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That(await quiet, Is.EqualTo(SyncFailure.None));
        Assert.That((Guest.Device.Status.Phase, Guest.Device.Status.Result!.Added), Is.EqualTo((SyncPhase.Done, 1)));
    }

    [Test]
    public async Task ThePhone_SyncsTheLibraryWhenItIsLeft_AndNotBecauseOfItsOwnChangeOnTheScreen()
    {
        var phone = new Linked(Guest);
        await Guest.PutAsync(("Four", 4));
        Assert.That(await phone.Link.VisitAsync(CancellationToken.None), Is.True);
        Assert.That(Host.Track("Four"), Is.Zero);

        phone.Presence.IsVisible = false;
        Assert.That(await phone.Link.VisitAsync(CancellationToken.None), Is.True);
        Assert.That(Host.Track("Four"), Is.Positive);

        phone.Network.IsUnmetered = false;
        Assert.That(await phone.Link.VisitAsync(CancellationToken.None), Is.False, "not over a network with a tariff");
    }

    [Test]
    public async Task MusicAddedOnTheComputer_ComesToThePhone_WhileMusicPlays()
    {
        var phone = new Linked(Guest);
        // On the phone this is also true while only the computer plays.
        Guest.Playing.Play(1);
        await Host.PutAsync(("Five", 5));

        Assert.That(await phone.Link.VisitAsync(CancellationToken.None), Is.True);

        Assert.That(Guest.Track("Five"), Is.Positive);
        Assert.That(Guest.Playing.IsPlaying, Is.True);
    }

    [Test]
    public async Task ACorrectionOfBoth_KeepsTheLaterName()
    {
        async Task RenameAsync(SyncSide side, string next)
        {
            var track = side.Track("One");
            var form = (await side.Tags.ReadAsync(track))!;
            await side.Tags.SaveTrackAsync(track, form.Tags with { Title = next }, form.Tags);
        }

        await RenameAsync(Guest, "Earlier");
        // The clock of these libraries stands still.
        await Guest.DoAsync("UPDATE sync_change SET at = at - 60000 WHERE kind = 'tags'");
        await RenameAsync(Host, "Later");

        Assert.That(await Guest.Device.QuietAsync(await ComputerAsync(), CancellationToken.None), Is.EqualTo(SyncFailure.None));

        Assert.That((Host.Track("Later") > 0, Guest.Track("Later") > 0, Guest.Track("Earlier")), Is.EqualTo((true, true, 0L)));
    }

    [Test]
    public async Task ADatabaseAfterTheMigration_CanRenameItsTables()
    {
        await Host.DoAsync("CREATE TABLE probe (id INTEGER); ALTER TABLE probe RENAME TO probe_two; DROP TABLE probe_two");
        Assert.That(Host.Library.Count("SELECT count(*) FROM sqlite_master WHERE name LIKE 'probe%'"), Is.Zero);
    }

    [Test]
    public async Task ATakenQueue_StandsPausedInTheEngine_AndNotOverPlayingMusic()
    {
        var player = new CoordinatorPlayback(3);
        player.StartAlbum();
        Assert.That(player.Engine.TakeOver(Queue(7_000, 2, 3)), Is.False, "music plays");
        await player.Pause();
        var last = player.State.Queue.Entries.Max(e => e.EntryId);

        Assert.That(player.Engine.TakeOver(Queue(7_000, 2, 3)), Is.True);

        Assert.That((player.State.Queue.Current!.TrackId, player.Engine.PositionMs, player.State.IsPlaying), Is.EqualTo((3L, 7_000L, false)));
        Assert.That(player.State.Queue.Entries.Select(e => e.EntryId), Has.All.GreaterThan(last));
        var ids = player.State.Queue.Entries.Select(e => e.EntryId).ToArray();
        Assert.That(player.Engine.TakeOver(Queue(9_000, 2, 3)), Is.True);
        Assert.That(player.State.Queue.Entries.Select(e => e.EntryId), Is.EqualTo(ids), "the same queue at another second");
        Assert.That(player.Engine.PositionMs, Is.EqualTo(9_000));
    }
}

/// <summary>
/// Shortcuts of the tests.
/// </summary>
internal static class DeviceLinkTestExtensions
{
    /// <summary>
    /// Tells the link that it is the one of a computer; the listening itself is not its business here.
    /// </summary>
    public static async Task RunBrieflyAsync(this DeviceLink link)
    {
        using var over = new CancellationTokenSource();
        var run = link.RunAsync(isComputer: true, over.Token);
        await over.CancelAsync();
        await run;
    }
}
