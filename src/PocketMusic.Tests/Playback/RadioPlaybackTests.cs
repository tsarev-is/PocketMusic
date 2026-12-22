using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// A station in the main player on a fake player: «В эфире» and the track of the stream, the favourites under «следующий», the
/// reconnections after 2, 5 and 10 seconds, the network, «Радио только по Wi-Fi», and nothing in the listening journal.
/// </summary>
public sealed class RadioPlaybackTests
{
    private static RadioStation Station(int i) => new(RadioSource.RadioBrowser, $"uuid-{i}", $"Station {i}", $"http://s{i}.example:8000/live");

    private static readonly IReadOnlyList<RadioStation> Five = Enumerable.Range(1, 5).Select(Station).ToArray();

    private sealed class Rig
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

        public RadioPlayer Player { get; } = new();

        public Host Host { get; } = new();

        public Snapshots Store { get; } = new();

        public PlaybackCoordinator Engine { get; }

        public List<PlaybackMessage> Messages { get; } = [];

        public Rig(IRadioHost? host = null)
        {
            Engine = new PlaybackCoordinator(Player, new Catalogue(), null, Store, Clock, NullLogger<PlaybackCoordinator>.Instance) { RadioHost = host ?? Host };
            Engine.Message += (_, message) => Messages.Add(message);
        }

        public RadioInfo Radio => Engine.State.Radio!;

        // The stream sounds: Media3 reports that it plays.
        public void Sounds()
        {
            Player.Sound();
            Engine.ObservePlayer(false);
        }

        public void Wait(double seconds)
        {
            Clock.Advance(TimeSpan.FromSeconds(seconds));
            Engine.Tick();
        }
    }

    [Test]
    public void ShuffleAndRepeatCannotReplaceTheStationWithTheSavedQueue()
    {
        var rig = new Rig();
        rig.Engine.PlayContext(new(new("album"), [1, 2, 3], 0));
        rig.Engine.StartRadio(Station(1));
        var saved = rig.Engine.State.Queue;

        rig.Engine.SetShuffle(true);
        rig.Engine.SetRepeat(RepeatMode.One);

        Assert.That(rig.Engine.State.Radio?.Station, Is.EqualTo(Station(1)));
        Assert.That(rig.Engine.State.Queue, Is.SameAs(saved));
        Assert.That(rig.Engine.Window.Items, Is.Empty);
    }

    private static void StartOther(CoordinatorPlayback playback, string other)
    {
        if (other == "station")
            playback.Engine.StartRadio(Station(1));
        else if (other == "episode")
            playback.Engine.StartEpisode(new("e1", 1, "Подкаст", "Выпуск", 0, 1_800_000, new("https://example.com/e.mp3"), "audio/mpeg", 0, 0, false, 10, null, false));
        else
            playback.Engine.StartPreview(new("YouTubeMusic:1", "https://stream.example/1", new Dictionary<string, string>(), "Creep", null, 239_000));
    }

    [Test]
    public void ARequestForTheMusicGivesTheQueueBackAtItsPlace([Values("station", "episode", "preview")] string other, [Values] bool currentIsMissing)
    {
        var playback = new CoordinatorPlayback(3);
        playback.StartAlbum(1);
        playback.Player.PositionMs = 50_000;
        StartOther(playback, other);
        if (currentIsMissing)
        {
            playback.Catalogue.Missing.Add(2);
            playback.Engine.RecheckFiles();
        }

        var reads = playback.Catalogue.FileReads;
        var window = playback.Engine.ResumeQueue();

        Assert.That(playback.Catalogue.FileReads - reads, Is.EqualTo(currentIsMissing ? 3 : 1), "only the file to begin with is asked for anew");
        Assert.That((playback.State.Radio, playback.State.Episode, playback.State.Preview), Is.EqualTo(((RadioInfo?)null, (PocketMusic.Core.Podcasts.Episode?)null, (PreviewInfo?)null)));
        Assert.That((window.Items[window.CurrentIndex].Entry.TrackId, playback.Engine.PositionMs), Is.EqualTo(currentIsMissing ? (3, 0) : (2, 50_000L)));
    }

    [Test]
    public void ARequestForTheMusicThatCannotBeMetLeavesWhatPlays([Values("station", "episode")] string other, [Values("missing", "gone", "repair", "empty")] string queue)
    {
        var playback = new CoordinatorPlayback(3);
        if (queue == "repair")
            playback.Catalogue.DownloadedWebm.Add(2);
        if (queue != "empty")
            playback.StartAlbum(1);
        if (queue == "repair")
            playback.Engine.OnPlayerError(PlaybackIssue.DecodeFailed, play: false);
        StartOther(playback, other);
        if (queue is "missing" or "gone")
            playback.Catalogue.Missing.UnionWith([1, 2, 3]);
        // The files of the other case went after the player had found them, and nobody has told it.
        if (queue == "missing")
            playback.Engine.RecheckFiles();

        var saved = playback.State.Queue;
        var plays = (playback.State.Radio?.Station, playback.State.Episode?.Id);

        Assert.That(playback.Engine.ResumeQueue().Items, Is.Empty);

        Assert.That((playback.State.Radio?.Station, playback.State.Episode?.Id), Is.EqualTo(plays));
        Assert.That(playback.Player.WantsPlayback, Is.True);
        Assert.That(playback.State.Queue, Is.EqualTo(saved));
    }

    [Test]
    public void AStation_IsOnAirWithTheTrackOfTheStreamAndNoProgress()
    {
        var rig = new Rig();
        rig.Engine.PlayContext(new(new("album"), [1, 2, 3], 1));
        rig.Player.PositionMs = 50_000;

        rig.Engine.StartRadio(Station(1), Five);
        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.Connecting));
        Assert.That(rig.Player.Opened, Is.EqualTo(new[] { Station(1) }));
        Assert.That(rig.Host.Played, Is.Empty, "a station that has not sounded yet is not «Недавние»");
        rig.Sounds();
        Assert.That(rig.Host.Played, Is.EqualTo(new[] { Station(1) }), "the station goes to «Недавние» once it sounds");
        rig.Sounds();
        Assert.That(rig.Host.Played, Has.Count.EqualTo(1));
        rig.Engine.OnRadioTitle(IcyTitle.Parse("Кино - Группа крови", "Station 1"));

        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.OnAir));
        Assert.That(rig.Radio.NowPlaying!.Display, Is.EqualTo("Кино - Группа крови"));
        Assert.That(rig.Player.Shown, Is.EqualTo(new IcyTitle("Кино", "Группа крови")), "the lock screen and the notification show it");
        Assert.That(rig.Engine.State.PositionMs, Is.Zero);
        Assert.That(rig.Engine.State.Queue.Current!.TrackId, Is.EqualTo(2), "the queue of tracks stays saved");
        Assert.That(rig.Store.Last.PositionMs, Is.EqualTo(50_000));

        rig.Engine.SeekTo(10_000);
        Assert.That(rig.Player.Seeks, Is.Zero, "a live stream has no seeking");
        rig.Engine.SetTimer(SleepChoice.EndOfTrack);
        Assert.That(rig.Engine.State.Sleep.Choice, Is.EqualTo(SleepChoice.Off), "a station has no end of a track");
        rig.Engine.SetTimer(SleepChoice.Minutes15);
        Assert.That(rig.Engine.State.Sleep.Choice, Is.EqualTo(SleepChoice.Minutes15), "the sleep timer works");
    }

    [Test]
    public void NextAndPreviousStepThroughTheFavourites()
    {
        var rig = new Rig();
        rig.Engine.StartRadio(Five[1], Five);
        Assert.That(rig.Radio.CanSkip, Is.True);

        rig.Engine.Next();
        Assert.That(rig.Radio.Station, Is.EqualTo(Five[2]), "the third favourite plays after the second");
        Assert.That(rig.Player.Opened[^1], Is.EqualTo(Five[2]));
        Assert.That(rig.Host.Closed, Is.EqualTo(1), "the server of the second station is not reachable any more");
        rig.Engine.Previous();
        rig.Engine.Previous();
        Assert.That(rig.Radio.Station, Is.EqualTo(Five[0]));
        rig.Engine.Previous();
        Assert.That(rig.Radio.Station, Is.EqualTo(Five[4]), "the favourites go round");

        var single = new Rig();
        single.Engine.StartRadio(Station(9), []);
        Assert.That(single.Radio.CanSkip, Is.False, "without favourites «следующий» is not active");
        single.Engine.Next();
        Assert.That(single.Radio.Station, Is.EqualTo(Station(9)));
    }

    [Test]
    public void APause_ReleasesTheStreamAndPlayOpensItAgain()
    {
        var rig = new Rig();
        rig.Engine.StartRadio(Station(1), Five);
        rig.Sounds();

        rig.Engine.Pause();
        Assert.That((rig.Radio.Status, rig.Player.Stops, rig.Host.Closed), Is.EqualTo((RadioStatus.Paused, 1, 1)),
            "a paused station sends nothing to its server");
        rig.Engine.Play();
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(2));
        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.Connecting));
    }

    [Test]
    public void AShortBreak_IsBridgedByTheReconnectionsWithoutTheOwner()
    {
        var rig = new Rig();
        rig.Engine.StartRadio(Station(1), Five);
        rig.Sounds();

        // The server is gone for 4 seconds.
        rig.Engine.OnPlayerError(PlaybackIssue.DecodeFailed);
        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.Reconnecting));
        Assert.That(rig.Engine.NeedsTick, Is.True);
        rig.Wait(1.9);
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(1), "nothing before 2 s");
        rig.Wait(0.1);
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(2), "the first reconnection after 2 s");
        rig.Engine.OnPlayerError(PlaybackIssue.DecodeFailed);
        rig.Wait(4.9);
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(2));
        rig.Wait(0.1);
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(3), "the second one 5 s later");
        rig.Sounds();

        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.OnAir));
        Assert.That(rig.Player.WantsPlayback, Is.True);
    }

    [Test]
    public void ThreeFailedReconnections_MakeTheStationUnavailableAndTheRequestsStop()
    {
        var rig = new Rig();
        rig.Engine.StartRadio(Station(1), Five);
        rig.Sounds();
        foreach (var delay in new[] { 2, 5, 10 })
        {
            rig.Engine.OnPlayerError(PlaybackIssue.DecodeFailed);
            rig.Wait(delay);
        }

        Assert.That(rig.Player.Opened, Has.Count.EqualTo(4));
        rig.Engine.OnEnded();
        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.Unavailable));
        Assert.That(rig.Engine.NeedsTick, Is.False);
        rig.Wait(60);
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(4), "no request after «Станция недоступна»");

        rig.Engine.Play();
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(5), "«Повторить» opens it again");
    }

    [Test]
    public void ARefusalOfTheServer_IsUnavailableAtOnce()
    {
        var rig = new Rig();
        rig.Engine.StartRadio(Station(1), Five);
        rig.Engine.OnPlayerError(PlaybackIssue.StationRefused);
        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.Unavailable));
        rig.Wait(20);
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(1));
    }

    [Test]
    public void WithoutNetwork_TheStationWaitsAndGoesOnUnlessPaused()
    {
        var rig = new Rig();
        rig.Engine.StartRadio(Station(1), Five);
        rig.Sounds();

        rig.Engine.OnNetworkChanged(connected: false, unmetered: false);
        rig.Engine.OnPlayerError(PlaybackIssue.NetworkLost);
        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.NoNetwork));
        rig.Wait(30);
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(1));
        rig.Engine.OnNetworkChanged(connected: true, unmetered: true);
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(2), "the station goes on with the network");

        rig.Engine.OnNetworkChanged(connected: false, unmetered: false);
        rig.Engine.Pause();
        rig.Engine.OnNetworkChanged(connected: true, unmetered: true);
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(2), "a paused station stays paused");
    }

    [Test]
    public void RadioOnWifiOnly_DoesNotStartOnAMobileNetwork()
    {
        var rig = new Rig();
        rig.Host.WifiOnly = true;
        rig.Engine.OnNetworkChanged(connected: true, unmetered: false);

        rig.Engine.StartRadio(Station(1), Five);
        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.WifiOnly));
        Assert.That(rig.Player.Opened, Is.Empty, "the stream is not asked for");

        rig.Host.WifiOnly = false;
        rig.Engine.Play();
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(1), "after «Изменить» the station plays");

        rig.Host.WifiOnly = true;
        rig.Engine.OnNetworkChanged(connected: true, unmetered: true);
        rig.Engine.OnNetworkChanged(connected: true, unmetered: false);
        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.WifiOnly), "leaving Wi-Fi stops the station");
    }

    [Test]
    public void WithoutTheConsent_NoStreamIsOpened()
    {
        var rig = new Rig();
        rig.Host.Allowed = false;
        rig.Engine.StartRadio(Station(1), Five);
        Assert.That(rig.Player.Opened, Is.Empty);
        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.Unavailable));
        Assert.That(rig.Messages.Select(m => m.Kind), Does.Contain(PlaybackMessageKind.RadioConsentRequired));
    }

    [Test]
    public void EndingTheRadio_ReleasesTheStreamAndGivesTheQueueBackPaused()
    {
        var rig = new Rig();
        rig.Engine.PlayContext(new(new("album"), [1, 2, 3], 1));
        rig.Player.PositionMs = 30_000;
        rig.Engine.StartRadio(Station(1), Five);
        rig.Sounds();

        rig.Engine.EndRadio();

        Assert.That(rig.Engine.State.Radio, Is.Null);
        Assert.That((rig.Player.Stops, rig.Host.Closed, rig.Host.Ends), Is.EqualTo((1, 1, 1)));
        Assert.That(rig.Player.Items[rig.Player.CurrentIndex].Entry.TrackId, Is.EqualTo(2));
        Assert.That(rig.Player.PositionMs, Is.EqualTo(30_000));
        Assert.That(rig.Player.WantsPlayback, Is.False);
    }

    [Test]
    public void ATrackPlayedLeavesTheRadio()
    {
        var rig = new Rig();
        rig.Engine.StartRadio(Station(1), Five);
        rig.Engine.PlayContext(new(new("album"), [1, 2, 3], 0));
        Assert.That(rig.Engine.State.Radio, Is.Null);
        Assert.That(rig.Player.Items, Has.Count.EqualTo(3));
        Assert.That(rig.Player.WantsPlayback, Is.True);
        Assert.That(rig.Host.Ends, Is.EqualTo(1));
    }

    [Test]
    public void ARestoredStationWaitsForPlay()
    {
        var rig = new Rig();
        rig.Engine.Restore(new PlaybackSnapshot(PlaybackQueue.Empty.Start(new(new("album"), [1, 2], 0), new HashSet<long>(), false, 0), 0, false));
        rig.Engine.RestoreRadio(Station(3), Five);

        Assert.That(rig.Radio.Status, Is.EqualTo(RadioStatus.Paused));
        Assert.That(rig.Player.Opened, Is.Empty, "a restored station does not open its stream by itself");
        Assert.That(rig.Player.Items, Is.Empty);
        Assert.That(rig.Engine.PrepareResumption().Items, Is.Empty, "the system cannot resume it either");
        rig.Engine.Play();
        Assert.That(rig.Player.Opened, Is.EqualTo(new[] { Station(3) }));
    }

    [Test]
    public async Task AnHourOfRadio_LeavesNoListenAndNoTasteAndTheStationIsRecent()
    {
        await using var library = await TempLibrary.CreateAsync();
        var ids = new List<long>();
        for (var n = 1; n <= 2; n++)
        {
            var path = library.Lib("A", $"0{n}.mp3");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            ids.Add((await library.IndexAsync(path, new TagSnapshot { Title = "T" + n, Artists = ["Кино"], Album = "Альбом", TrackNumber = n, DurationMs = 600_000 })).TrackId!.Value);
        }

        var events = new PlayEventRepository(library.Writer);
        var journal = new ListeningJournal(events, library.Time, NullLogger<ListeningJournal>.Instance);
        await journal.RecoverAsync();
        var stations = new RadioStations(library.Writer, library.Time);
        var host = new Host { Stations = stations };
        var player = new RadioPlayer();
        var engine = new PlaybackCoordinator(player, new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem()), null,
            new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance), library.Time,
            NullLogger<PlaybackCoordinator>.Instance, journal: journal) { RadioHost = host };
        engine.PlayContext(new(new("album"), ids, 0));
        for (var s = 1; s <= 10; s++)
        {
            library.Time.Advance(TimeSpan.FromSeconds(1));
            player.PositionMs = s * 1_000L;
            engine.Tick();
        }

        await journal.FlushAsync();
        var before = (await events.GetAllAsync()).Count;
        var tables = new[] { "taste_signal", "listen_stats", "exposure", "resume_point" }.ToDictionary(t => t, t => library.Count($"SELECT count(*) FROM {t}"));

        engine.StartRadio(Station(1), []);
        player.Sound();
        engine.ObservePlayer(false);
        for (var minute = 1; minute <= 60; minute++)
        {
            library.Time.Advance(TimeSpan.FromMinutes(1));
            player.PositionMs = minute * 60_000L;
            engine.Tick();
        }

        engine.Pause();
        await journal.FlushAsync();
        await Task.WhenAll(host.Pending);
        var after = await events.GetAllAsync();
        Assert.That(after.Count, Is.LessThanOrEqualTo(before + 1), "only the owner's own track may have an event");
        Assert.That(after.All(e => ids.Contains(e.TrackId)), Is.True);
        Assert.That(after.Sum(e => e.PlayedMs), Is.LessThanOrEqualTo(11_000), "the hour of radio is not counted");
        foreach (var (table, count) in tables)
            Assert.That(library.Count($"SELECT count(*) FROM {table}"), Is.EqualTo(count), table);
        Assert.That((await stations.RecentAsync()).Select(s => s.Key), Is.EqualTo(new[] { Station(1).Key }));
    }

    [Test]
    public async Task AutomaticReconnections_AreAttemptsOfOneRowThatEachOpeningCompletes()
    {
        await using var library = await TempLibrary.CreateAsync();
        var (guard, journal, _) = await Guard(library);
        var rig = new Rig(guard);
        var url = Station(1).StreamUrl;

        rig.Engine.StartRadio(Station(1), Five);
        var first = guard.Ticket!;
        var attempt = first.Begin(url);
        Assert.That(attempt, Is.Positive);
        Assert.That((await journal.ReadAsync()).Single().Ok, Is.False, "the attempt is written before the request leaves");
        first.Opened(attempt, ok: true);
        rig.Sounds();
        Assert.That((await journal.ReadAsync()).Single().Ok, Is.True, "the server answered");

        rig.Engine.OnPlayerError(PlaybackIssue.DecodeFailed);
        rig.Wait(2);
        Assert.That(first.Begin(url), Is.Negative, "the stream that broke off sends nothing more");
        var second = guard.Ticket!;
        second.Opened(second.Begin(url), ok: false);
        Assert.That((await journal.ReadAsync()).Single().Ok, Is.False, "a failed opening is a failed attempt of the same row");

        rig.Engine.OnNetworkChanged(connected: false, unmetered: false);
        rig.Engine.OnPlayerError(PlaybackIssue.NetworkLost);
        rig.Engine.OnNetworkChanged(connected: true, unmetered: true);
        var third = guard.Ticket!;
        third.Opened(third.Begin(url), ok: true);
        Assert.That((await journal.ReadAsync()).Single().Ok, Is.True);
        Assert.That(library.Count("SELECT attempts FROM outbound_log"), Is.EqualTo(3), "one start, three openings");

        rig.Engine.Pause();
        rig.Engine.Play();
        guard.Allows(url, redirect: false);
        Assert.That(await journal.ReadAsync(), Has.Count.EqualTo(2), "«Играть» after a pause is a new start");
    }

    [Test]
    public async Task AWithdrawalWhileTheAttemptIsWritten_KeepsTheRequestAtHome()
    {
        await using var library = await TempLibrary.CreateAsync();
        var (guard, journal, services) = await Guard(library);
        var rig = new Rig(guard);
        rig.Engine.StartRadio(Station(1), Five);
        var ticket = guard.Ticket!;

        // The owner switches «Интернет-радио» off after the row is committed and before the request would leave.
        guard.JournalWritten = () => services.InternetRadio.SetAsync(false).GetAwaiter().GetResult();
        Assert.That(ticket.Begin(Station(1).StreamUrl), Is.Negative);
        var entry = (await journal.ReadAsync()).Single();
        Assert.That((entry.Ok, entry.Cancelled), Is.EqualTo((false, true)), "the attempt is cancelled, nothing was sent");

        // Another station is chosen while the row of the first one is written.
        await services.InternetRadio.SetAsync(true);
        rig.Engine.StartRadio(Station(2), Five);
        var old = guard.Ticket!;
        guard.JournalWritten = () => rig.Engine.Next();
        Assert.That(old.Begin(Station(2).StreamUrl), Is.Negative, "the stream of a station that was left sends nothing");
        guard.JournalWritten = null;
        Assert.That(old.Allows(Station(2).StreamUrl, redirect: true), Is.False);
        Assert.That(guard.Ticket!.Begin(Station(3).StreamUrl), Is.Positive);
    }

    [Test]
    public async Task AStartThatNeverSounds_IsNotRecent()
    {
        await using var library = await TempLibrary.CreateAsync();
        var stations = new RadioStations(library.Writer, library.Time);

        var refused = new Rig(new Host { Stations = stations });
        refused.Engine.StartRadio(Station(1), Five);
        refused.Engine.OnPlayerError(PlaybackIssue.StationRefused);

        var offline = new Rig(new Host { Stations = stations });
        offline.Engine.OnNetworkChanged(connected: false, unmetered: false);
        offline.Engine.StartRadio(Station(2), Five);
        Assert.That(offline.Radio.Status, Is.EqualTo(RadioStatus.NoNetwork));

        var mobile = new Rig(new Host { Stations = stations, WifiOnly = true });
        mobile.Engine.OnNetworkChanged(connected: true, unmetered: false);
        mobile.Engine.StartRadio(Station(3), Five);
        Assert.That(mobile.Radio.Status, Is.EqualTo(RadioStatus.WifiOnly));

        var failing = new Rig(new Host { Stations = stations });
        failing.Engine.StartRadio(Station(4), Five);
        foreach (var delay in new[] { 2, 5, 10, 0 })
        {
            failing.Engine.OnPlayerError(PlaybackIssue.DecodeFailed);
            failing.Wait(delay);
        }

        Assert.That(failing.Radio.Status, Is.EqualTo(RadioStatus.Unavailable));
        Assert.That(await stations.RecentAsync(), Is.Empty);

        var sounding = new Rig(new Host { Stations = stations });
        sounding.Engine.StartRadio(Station(5), Five);
        sounding.Sounds();
        await Task.WhenAll(((Host)sounding.Engine.RadioHost!).Pending);
        Assert.That((await stations.RecentAsync()).Select(s => s.Key), Is.EqualTo(new[] { Station(5).Key }));
    }

    [Test]
    public void TheSleepTimer_EndsAStationThatWaitsForTheNetwork()
    {
        var rig = new Rig();
        rig.Engine.StartRadio(Station(1), Five);
        rig.Sounds();
        rig.Engine.SetTimer(SleepChoice.Minutes15);
        rig.Engine.OnNetworkChanged(connected: false, unmetered: false);
        rig.Engine.OnPlayerError(PlaybackIssue.NetworkLost);
        Assert.That((rig.Radio.Status, rig.Radio.Wanted, rig.Player.WantsPlayback), Is.EqualTo((RadioStatus.NoNetwork, true, false)));

        for (var minute = 0; minute < 16; minute++)
            rig.Wait(60);
        Assert.That((rig.Radio.Status, rig.Radio.Wanted), Is.EqualTo((RadioStatus.Paused, false)));

        rig.Engine.OnNetworkChanged(connected: true, unmetered: true);
        Assert.That(rig.Player.Opened, Has.Count.EqualTo(1), "the network coming back after the timer opens nothing");
    }

    [Test]
    public void TheSongOfAStream_CountsOnlyForTheStreamThatIsOpen()
    {
        var rig = new Rig();
        rig.Engine.StartRadio(Station(1), Five);
        rig.Sounds();
        var first = rig.Player.Generations[^1];
        rig.Engine.OnRadioTitle(IcyTitle.Parse("Кино - Звезда", "Station 1"), first);
        Assert.That(rig.Radio.NowPlaying!.Display, Is.EqualTo("Кино - Звезда"));

        rig.Engine.OnPlayerError(PlaybackIssue.DecodeFailed);
        rig.Wait(2);
        var second = rig.Player.Generations[^1];
        Assert.That(second, Is.Not.EqualTo(first));
        Assert.That(rig.Radio.NowPlaying, Is.Null, "a reopened stream has not said its song yet");

        rig.Engine.OnRadioTitle(IcyTitle.Parse("Кино - Пачка сигарет", "Station 1"), first);
        Assert.That(rig.Radio.NowPlaying, Is.Null, "the song of the closed stream is dropped");
        rig.Engine.OnRadioTitle(IcyTitle.Parse("Кино - Кукушка", "Station 1"), second);
        Assert.That(rig.Radio.NowPlaying!.Display, Is.EqualTo("Кино - Кукушка"));

        rig.Engine.Next();
        rig.Engine.OnRadioTitle(IcyTitle.Parse("Кино - Кукушка", "Station 1"), second);
        Assert.That(rig.Radio.NowPlaying, Is.Null, "the song of the previous station does not move to the next one");
    }

    [Test]
    public void APauseOfTheOwner_FadesAndAWithdrawalStopsAtOnce()
    {
        var rig = new Rig();
        var gains = new List<float>();
        var fader = new SoftFader(rig.Clock, () => rig.Player.IsPlaying, () => rig.Player.WantsPlayback, gains.Add);
        void Advance(int milliseconds)
        {
            for (var step = 0; step < milliseconds; step += FadeCurve.StepMs)
            {
                rig.Clock.Advance(TimeSpan.FromMilliseconds(FadeCurve.StepMs));
                fader.Step();
            }
        }

        rig.Engine.StartRadio(Station(1), Five);
        rig.Sounds();
        fader.Run(SoftFadeKind.Pause, rig.Engine.Pause);
        Advance(FadeCurve.PauseMs / 2);
        Assert.That((rig.Player.Stops, rig.Radio.Status), Is.EqualTo((0, RadioStatus.OnAir)), "the stream sounds while it fades");
        Assert.That(gains[^1], Is.GreaterThan(0).And.LessThan(1));
        Advance(FadeCurve.PauseMs);
        Assert.That((rig.Player.Stops, rig.Radio.Status, rig.Host.Closed), Is.EqualTo((1, RadioStatus.Paused, 1)),
            "after the fade the stream is released");
        Assert.That(gains[^1], Is.EqualTo(1));

        rig.Engine.Play();
        rig.Sounds();
        fader.Run(SoftFadeKind.Pause, rig.Engine.Pause);
        Advance(FadeCurve.PauseMs / 2);
        fader.Run(SoftFadeKind.Resume, rig.Engine.Play);
        Advance(FadeCurve.PauseMs * 2);
        Assert.That((rig.Player.Stops, rig.Radio.Status), Is.EqualTo((1, RadioStatus.OnAir)), "«Играть» during the fade keeps the stream");
        Assert.That(gains[^1], Is.EqualTo(1));

        fader.Run(SoftFadeKind.Pause, rig.Engine.Pause);
        Advance(FadeCurve.StepMs);
        // «Интернет-радио» switched off: the service drops the fade and ends the station at once.
        fader.Drop();
        rig.Engine.EndRadio();
        Assert.That((rig.Player.Stops, rig.Engine.State.Radio), Is.EqualTo((2, (RadioInfo?)null)));
        Advance(FadeCurve.PauseMs);
        Assert.That(gains[^1], Is.EqualTo(1));
    }

    private static async Task<(RadioStreamGuard Guard, OutboundJournal Journal, ExternalServices Services)> Guard(TempLibrary library)
    {
        var services = new ExternalServices(new MemorySettings(), library.Writer);
        await services.InternetRadio.SetAsync(true);
        var journal = new OutboundJournal(library.Writer, library.Time);
        return (new RadioStreamGuard(services, journal, library.Log.For<RadioStreamGuard>()), journal, services);
    }

    internal sealed class Host : IRadioHost
    {
        public bool Allowed { get; set; } = true;

        public bool WifiOnly { get; set; }

        public int Opens { get; private set; }

        public int Closed { get; private set; }

        public int Ends { get; private set; }

        public List<RadioStation> Played { get; } = [];

        public RadioStations? Stations { get; init; }

        public List<Task> Pending { get; } = [];

        public List<bool> Reconnects { get; } = [];

        public bool Open(RadioStation station, bool reconnect)
        {
            Opens++;
            Reconnects.Add(reconnect);
            return Allowed;
        }

        public void Close() => Closed++;

        void IRadioHost.Played(RadioStation station)
        {
            Played.Add(station);
            if (Stations is { } stations)
                Pending.Add(stations.PlayedAsync(station));
        }

        public void Ended() => Ends++;
    }

    internal sealed class RadioPlayer : IPlaybackPlayer, IRadioPlayer
    {
        public List<WindowItem> Items { get; private set; } = [];

        public int CurrentIndex { get; private set; } = -1;

        public long PositionMs { get; set; }

        public long? DurationMs => Items.Count == 0 ? null : 600_000;

        public bool IsPlaying { get; private set; }

        public bool WantsPlayback { get; private set; }

        public bool LoudnessAvailable => true;

        public List<RadioStation> Opened { get; } = [];

        public int Stops { get; private set; }

        public int Seeks { get; private set; }

        public IcyTitle? Shown { get; private set; }

        public void Sound() => IsPlaying = WantsPlayback = true;

        public List<long> Generations { get; } = [];

        public void PlayRadio(RadioStation station, long generation)
        {
            Opened.Add(station);
            Generations.Add(generation);
            Items = [];
            CurrentIndex = -1;
            PositionMs = 0;
            WantsPlayback = true;
            IsPlaying = false;
        }

        public void StopRadio()
        {
            Stops++;
            IsPlaying = WantsPlayback = false;
        }

        public void ShowRadioTitle(RadioStation station, IcyTitle? title) => Shown = title;

        public void SetWindow(PlaybackWindow window, long positionMs)
        {
            Items = window.Items.ToList();
            CurrentIndex = window.CurrentIndex;
            PositionMs = positionMs;
        }

        public void AddItems(int index, IReadOnlyList<WindowItem> items)
        {
            Items.InsertRange(index, items);
            if (index <= CurrentIndex)
                CurrentIndex += items.Count;
        }

        public void RemoveItems(int start, int end)
        {
            Items.RemoveRange(start, end - start);
            if (start < CurrentIndex)
                CurrentIndex -= end - start;
        }

        public void Seek(int index, long positionMs)
        {
            Seeks++;
            CurrentIndex = index;
            PositionMs = positionMs;
        }

        public void Pause() => IsPlaying = WantsPlayback = false;

        public void Play() => IsPlaying = WantsPlayback = true;

        public void SetRepeatOne(bool enabled)
        {
        }

        public void SetPauseAtEnd(bool enabled)
        {
        }

        public void SetVolume(float volume)
        {
        }

        public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains)
        {
        }
    }

    private sealed class Catalogue : IPlaybackCatalogue
    {
        public bool CanReadFiles => true;

        public IReadOnlySet<long> ExcludedTracks() => new HashSet<long>();
        public IReadOnlySet<long> DislikedTracks() => new HashSet<long>();

        public IReadOnlyDictionary<long, PlaybackTrack> GetTracks(IReadOnlyList<long> trackIds) =>
            trackIds.Distinct().ToDictionary(id => id, id => new PlaybackTrack(id, $"Track {id}", id.ToString(), ReleaseId: 1));

        public bool FileExists(string path) => true;

        public Task RescanAsync() => Task.CompletedTask;
    }

    private sealed class Snapshots : IPlaybackSnapshotStore
    {
        public PlaybackSnapshot Last { get; private set; } = PlaybackSnapshot.Empty;

        public Task<PlaybackSnapshot> ReadAsync() => Task.FromResult(Last);

        public Task SaveAsync(PlaybackSnapshot snapshot, bool writeQueue)
        {
            Last = snapshot;
            return Task.CompletedTask;
        }
    }
}
