using System.Net;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Podcasts;
using static PocketMusic.Tests.Podcasts.PodcastRig;

namespace PocketMusic.Tests.Podcasts;

public sealed class PodcastPlaybackTests
{
    private sealed class Player : IPlaybackPlayer, IEpisodePlayer
    {
        public int CurrentIndex => 0;
        public long PositionMs { get; set; }
        public long? DurationMs { get; set; }
        public bool IsPlaying { get; private set; }
        public bool WantsPlayback => IsPlaying;
        public bool LoudnessAvailable => true;
        public bool Local;
        public int Speed;
        public string? MediaId;
        public VideoFailure? EpisodeFailure { get; set; }
        public bool HasEpisodeChanged { get; set; }
        public bool MayOpen { get; set; } = true;
        public bool OpenEpisode(Episode episode, long position, bool local)
        {
            if (!MayOpen)
                return false;
            MediaId = episode.MediaId;
            DurationMs = episode.Duration;
            PositionMs = position;
            Local = local;
            Play();
            return true;
        }
        public void CloseEpisode() { Pause(); MediaId = null; }
        public void SetSpeed(int tenths) => Speed = tenths;
        public void Seek(int index, long positionMs) => PositionMs = positionMs;
        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void SetWindow(PlaybackWindow window, long positionMs) { }
        public void AddItems(int index, IReadOnlyList<WindowItem> items) { }
        public void RemoveItems(int start, int end) { }
        public void SetRepeatOne(bool enabled) { }
        public void SetPauseAtEnd(bool enabled) { }
        public void SetVolume(float volume) { }
        public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains) { }
    }

    private static PlaybackCoordinator Engine(PodcastRig rig, Player player, ListeningJournal? journal = null)
    {
        var lib = rig.Library;
        return new PlaybackCoordinator(player, new LibraryPlaybackCatalogue(lib.Database, lib.Storage, lib.Scanner, new LocalFileSystem()), null,
            new PlaybackSnapshotStore(lib.Writer, lib.Time, lib.Log.For<PlaybackSnapshotStore>()), lib.Time,
            lib.Log.For<PlaybackCoordinator>(), journal: journal) { Podcasts = rig.Store };
    }

    [Test]
    public async Task CheckpointPauseRestoreSeekSpeedAndEndOfEpisode()
    {
        await using var rig = await CreateAsync();
        rig.Http.Items = 2;
        await rig.Refresh.SubscribeAsync(Link);
        var episodes = await rig.Store.EpisodesAsync();
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(episodes[0], episodes.Skip(1));
        Assert.That(player.MediaId, Does.StartWith("podcast:"));
        Assert.That(player.Local, Is.False);
        engine.EpisodeSpeed(15);
        engine.EpisodeSpeed(21);
        Assert.That(player.Speed, Is.EqualTo(15));
        player.PositionMs = 120000;
        rig.Library.Time.Advance(TimeSpan.FromSeconds(10));
        engine.Tick();
        Assert.That(await engine.WaitForPendingWritesAsync(), Is.True);
        Assert.That((await rig.Store.SessionAsync())!.Position, Is.EqualTo(120000));
        player.DurationMs = 1800000;
        player.PositionMs = 1390000;
        engine.Pause();
        await engine.WaitForPendingWritesAsync();
        var restored = (await rig.Store.SessionAsync())!;
        Assert.That((restored.Position, restored.Speed), Is.EqualTo((1390000L, 15)));
        player = new Player();
        engine = Engine(rig, player);
        engine.StartEpisode(restored, (await rig.Store.EpisodesAsync()).Skip(1), restore: true);
        Assert.That(player.MediaId, Is.Null);
        engine.Play();
        Assert.That(player.PositionMs, Is.EqualTo(1387000));
        player.DurationMs = 1800000;
        engine.Previous();
        Assert.That(player.PositionMs, Is.EqualTo(1372000));
        engine.Next();
        Assert.That(player.PositionMs, Is.EqualTo(1402000));
        engine.OnEnded();
        Assert.That((player.MediaId, player.Speed), Is.EqualTo((episodes[1].MediaId, 15)));
        engine.SetTimer(SleepChoice.EndOfTrack);
        engine.OnEnded();
        Assert.That((player.IsPlaying, engine.State.Sleep.Choice), Is.EqualTo((false, SleepChoice.Off)));
        await engine.WaitForPendingWritesAsync();
        Assert.That((await rig.Store.EpisodesAsync()).All(e => e.Played));
    }

    [Test]
    public async Task APausedEpisodeGoesOnWhereItWasLeftOnAnotherDevice([Values] bool isMoved)
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var player = new Player();
        var engine = Engine(rig, player);
        rig.Store.ProgressTaken += episode =>
        {
            if (isMoved)
                engine.EpisodeMoved(episode);
        };
        engine.StartEpisode((await rig.Store.EpisodesAsync()).Single());
        player.PositionMs = 300_000;
        engine.Pause();
        await engine.WaitForPendingWritesAsync();
        rig.Library.Time.Advance(TimeSpan.FromMinutes(20));
        var guid = rig.Library.Read(c => c.Scalar<string>("SELECT guid FROM podcast_episode"))!;
        await rig.Store.TakeProgressAsync([new(Link, guid, 600_000, false, rig.Library.Time.GetUtcNow().ToUnixTimeMilliseconds())]);

        // The news may not have come yet when the stream is closed; nothing was listened to meanwhile.
        rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        engine.SuspendEpisode();
        await engine.WaitForPendingWritesAsync();

        Assert.That((await rig.Store.EpisodesAsync()).Single().Position, Is.EqualTo(600_000));
        if (!isMoved)
            return;
        engine.Play();
        Assert.That(player.PositionMs, Is.EqualTo(597_000));
    }

    [Test]
    public async Task APausedEpisodeMovedToItsEndPutsTheNextOneOnHold()
    {
        await using var rig = await CreateAsync();
        rig.Http.Items = 2;
        await rig.Refresh.SubscribeAsync(Link);
        var episodes = await rig.Store.EpisodesAsync();
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(episodes[0], episodes.Skip(1));
        engine.Pause();
        engine.SeekTo(episodes[0].Duration);

        engine.OnEnded();

        Assert.That((engine.State.Episode?.Id, player.IsPlaying, player.MediaId), Is.EqualTo((episodes[1].Id, false, (string?)null)));
        await engine.WaitForPendingWritesAsync();
        Assert.That((await rig.Store.SessionAsync())?.Id, Is.EqualTo(episodes[1].Id), "a restart comes back to the episode on hold");
        engine.Play();
        Assert.That((player.IsPlaying, player.MediaId), Is.EqualTo((true, episodes[1].MediaId)));
    }

    [Test]
    public async Task TheEndOfAnEpisodeAndTheOneOnHoldAreSavedTogetherOrNotAtAll()
    {
        await using var rig = await CreateAsync();
        rig.Http.Items = 2;
        await rig.Refresh.SubscribeAsync(Link);
        var episodes = await rig.Store.EpisodesAsync();
        var engine = Engine(rig, new Player());
        engine.StartEpisode(episodes[0], episodes.Skip(1));
        engine.Pause();
        await engine.WaitForPendingWritesAsync();
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            CREATE TRIGGER reject_session BEFORE INSERT ON podcast_session
            BEGIN SELECT RAISE(ABORT, 'Cannot save the session'); END
            """));

        engine.SeekTo(episodes[0].Duration);
        engine.OnEnded();

        Assert.That(engine.State.Episode?.Id, Is.EqualTo(episodes[1].Id));
        Assert.That(await engine.WaitForPendingWritesAsync(), Is.False, "whoever waits hears that the next episode is not saved");
        Assert.That((await rig.Store.SessionAsync())?.Id, Is.EqualTo(episodes[0].Id));
        Assert.That((await rig.Store.EpisodesAsync()).Any(e => e.Played), Is.False);
    }

    [Test]
    public async Task ADownloadedEpisodeOnHoldAfterAStreamStaysWhenPodcastsAreSwitchedOff()
    {
        await using var rig = await CreateAsync();
        rig.Http.Items = 2;
        await rig.Refresh.SubscribeAsync(Link);
        var streamed = await rig.Store.EpisodesAsync();
        Directory.CreateDirectory(rig.Store.DirectoryPath);
        var file = Path.Combine(rig.Store.DirectoryPath, "next.mp3");
        await File.WriteAllTextAsync(file, "audio");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO podcast_download(episode_id,path,size,state,downloaded_at,grant_epoch) VALUES(@id,@path,5,'done',1,0)",
            ("@id", streamed[1].Id), ("@path", file)));
        var episodes = await rig.Store.EpisodesAsync();
        Assert.That(episodes.Select(e => e.Downloaded), Is.EqualTo(new[] { false, true }));
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(episodes[0], episodes.Skip(1));
        engine.Pause();
        engine.OnEnded();

        engine.RevokePodcasts();

        Assert.That(engine.State.Episode?.Id, Is.EqualTo(episodes[1].Id));
        await engine.WaitForPendingWritesAsync();
        Assert.That((await rig.Store.SessionAsync())?.Id, Is.EqualTo(episodes[1].Id));
        engine.Play();
        Assert.That((player.IsPlaying, player.Local), Is.EqualTo((true, true)));
    }

    [Test]
    public async Task AFailedPodcastCheckpointIsReportedToTheCaller()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var engine = Engine(rig, new Player());
        engine.StartEpisode((await rig.Store.EpisodesAsync()).First());
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            CREATE TRIGGER reject_progress BEFORE INSERT ON podcast_progress
            BEGIN SELECT RAISE(ABORT, 'Cannot save progress'); END
            """));

        engine.Pause();

        Assert.That(await engine.WaitForPendingWritesAsync(), Is.False);
        Assert.That(engine.NeedsTick, Is.False);
        engine.RevokePodcasts();
        Assert.That(await engine.WaitForPendingWritesAsync(), Is.False);
        Assert.That(engine.NeedsTick, Is.False, "a failed podcast write must not schedule a music queue retry");
    }

    [Test]
    public async Task NinetyFivePercentManualResetAndNoMusicHistoryOrTaste()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var lib = rig.Library;
        var events = new PlayEventRepository(lib.Writer);
        var journal = new ListeningJournal(events, lib.Time, lib.Log.For<ListeningJournal>());
        await journal.RecoverAsync();
        var player = new Player();
        var engine = Engine(rig, player, journal);
        var item = (await rig.Store.EpisodesAsync()).Single();
        engine.StartEpisode(item);
        engine.ObservePlayer(false);
        for (var minute = 1; minute <= 19; minute++)
        {
            lib.Time.Advance(TimeSpan.FromMinutes(1));
            player.PositionMs = minute * 60000L;
            engine.Tick();
            Assert.That(engine.Transition, Is.EqualTo(TransitionPlan.None));
            await engine.WaitForPendingWritesAsync();
            Assert.That(EpisodeQueue.For(await rig.Store.EpisodesAsync(), PodcastSegment.Continue).Count(), Is.EqualTo(minute == 19 ? 0 : 1));
        }
        engine.Pause();
        await journal.FlushAsync();
        Assert.That(await events.GetAllAsync(), Is.Empty);
        foreach (var table in new[] { "taste_signal", "listen_stats", "exposure", "resume_point" })
            Assert.That(lib.Count($"SELECT count(*) FROM {table}"), Is.Zero);
        await rig.Store.ProgressAsync(item, 0, false, reset: true);
        Assert.That(EpisodeQueue.For(await rig.Store.EpisodesAsync(), PodcastSegment.New).Single().Position, Is.Zero);
        await rig.Store.ProgressAsync(item, 0, true);
        Assert.That((await rig.Store.EpisodesAsync()).Single().Played);
        engine.RevokePodcasts();
        Assert.That(engine.State.Episode, Is.Null);
    }

    [Test]
    public async Task StreamChecksSelectionRedirectAndGrantOnEveryOpen()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        var ticket = rig.Stream.Open(item)!;
        Assert.That(ticket.Begin("https://other.example/file"), Is.Negative);
        var attempt = ticket.Begin(item.Audio.AbsoluteUri);
        Assert.That(attempt, Is.Positive);
        Assert.That(ticket.Allows("https://counter.example/redirect", true));
        Assert.That(ticket.Allows("file:///data/example", true), Is.False);
        ticket.Opened(attempt, true);
        var entry = (await rig.Journal.ReadAsync()).Single(e => e.Operation == OutboundOperation.PodcastEpisode);
        Assert.That((entry.Host, entry.Ok), Is.EqualTo(("audio.example", true)));
        await rig.Services.Podcasts.SetAsync(false);
        Assert.That(ticket.Begin(item.Audio.AbsoluteUri), Is.Negative);
    }

    [Test]
    public async Task MissingCompletedFileCanBeDownloadedAgainUnderCurrentGrant()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Downloads.EnqueueAsync(item);
        await rig.Downloads.RunAsync(default);
        var completed = (await rig.Store.EpisodesAsync()).Single();
        Assert.That(completed.Downloaded);
        File.Delete(completed.FilePath!);
        await rig.Services.Podcasts.SetAsync(false);
        await rig.Services.Podcasts.SetAsync(true);

        Assert.That(await rig.Downloads.EnqueueAsync(item));
        Assert.That((await rig.Store.QueuedAsync(default)).Single().Id, Is.EqualTo(item.Id));
        Assert.That(await rig.Downloads.SizeAsync(), Is.Zero);
        await rig.Downloads.RunAsync(default);
        Assert.That((await rig.Store.EpisodesAsync()).Single().Downloaded);
    }

    [Test]
    public async Task ExistingFileOrUnavailableStoreDoesNotScheduleAnotherDownload()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Downloads.EnqueueAsync(item);
        await rig.Downloads.RunAsync(default);
        var completed = (await rig.Store.EpisodesAsync()).Single();
        Assert.That(await rig.Downloads.EnqueueAsync(item), Is.False);
        var root = rig.Store.DirectoryPath;
        Directory.Move(root, root + ".away");
        try
        {
            Assert.That(await rig.Downloads.EnqueueAsync(completed), Is.False);
            Assert.That(await rig.Store.QueuedAsync(default), Is.Empty);
        }
        finally
        {
            Directory.Move(root + ".away", root);
        }
        Assert.That((await rig.Store.EpisodesAsync()).Single().Downloaded);
    }

    [Test]
    public async Task ResumeFromRangeAndListenOfflineEvenAfterWithdrawal()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Downloads.EnqueueAsync(item);
        rig.Http.Handler = (_, _) =>
        {
            var response = Reply("abc"u8.ToArray(), "audio/mpeg");
            response.Headers.ETag = new("\"first\"");
            response.Content.Headers.ContentLength = 6;
            return Task.FromResult(response);
        };
        Assert.That(await rig.Downloads.RunAsync(default), Is.True);
        rig.Http.Handler = (request, _) =>
        {
            Assert.That(request.Headers.Range!.Ranges.Single().From, Is.EqualTo(3));
            Assert.That(request.Headers.IfRange?.EntityTag?.Tag, Is.EqualTo("\"first\""));
            if (request.RequestUri!.Host == "audio.example")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new("https://counter.example/file") } });
            var response = Reply("def"u8.ToArray(), "audio/mpeg", HttpStatusCode.PartialContent);
            response.Content.Headers.ContentRange = new(3, 5, 6);
            return Task.FromResult(response);
        };
        Assert.That(await rig.Downloads.RunAsync(default), Is.False);
        item = (await rig.Store.EpisodesAsync()).Single();
        Assert.That(File.ReadAllText(item.FilePath!), Is.EqualTo("abcdef"));
        Assert.That(item.FilePath, Does.StartWith(rig.Store.DirectoryPath));
        Assert.That(rig.Library.Count("SELECT count(*) FROM track"), Is.Zero);
        Assert.That(await rig.Downloads.SizeAsync(), Is.EqualTo(6));
        await rig.Services.Podcasts.SetAsync(false);
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(item);
        engine.RevokePodcasts();
        Assert.That(player.Local && player.IsPlaying);
        engine.Pause();
        await engine.WaitForPendingWritesAsync();
        await rig.Store.ProgressAsync(item, 0, true);
        rig.Library.Time.Advance(TimeSpan.FromDays(8));
        Assert.That(rig.Downloads.Retention, Is.EqualTo(7));
        foreach (var days in new[] { 0, 30, 7, 1 })
        {
            rig.Downloads.Retention = days;
            await rig.Downloads.ClearAsync(expired: true);
            Assert.That(item.Downloaded, Is.EqualTo(days is 0 or 30));
        }
        Assert.That((await rig.Store.EpisodesAsync()).Single().FilePath, Is.Null);
    }

    [TestCase("text/html", 6)]
    [TestCase("audio/mpeg", 0)]
    public async Task InvalidTypeOrEmptyFileIsReported(string type, int bytes)
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Downloads.EnqueueAsync((await rig.Store.EpisodesAsync()).Single());
        rig.Http.Handler = (_, _) => Task.FromResult(Reply(new byte[bytes], type));
        await rig.Downloads.RunAsync(default);
        Assert.That(await rig.Downloads.SizeAsync(), Is.Zero);
        var failed = (await rig.Store.EpisodesAsync()).Single();
        Assert.That(failed.Pending, Is.False);
        Assert.That(failed.Failed, Is.True);
    }

    // The space ends at a write, or at the last bytes that go out when the file is closed.
    [TestCase(false)]
    [TestCase(true)]
    public async Task AFullPhoneEndsTheDownloadAndGetsItsSpaceBack(bool atTheEnd)
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Downloads.EnqueueAsync(item);
        var open = rig.Downloads.OpenPart;
        rig.Downloads.OpenPart = (path, mode) => new FullFile(path, mode, atTheEnd);

        Assert.That(await rig.Downloads.RunAsync(default), Is.False, "the job is not repeated until there is space");

        Assert.That((await rig.Store.EpisodesAsync()).Single().Failed, Is.True);
        Assert.That(Directory.GetFiles(rig.Store.DirectoryPath, "*.part", SearchOption.AllDirectories), Is.Empty);

        rig.Downloads.OpenPart = open;
        await rig.Downloads.EnqueueAsync(item);
        await rig.Downloads.RunAsync(default);
        Assert.That((await rig.Store.EpisodesAsync()).Single().Downloaded, Is.True);
    }

    [Test]
    public async Task AFullPhoneThatCannotEvenKeepTheMark_LeavesTheEpisodeInTheQueue()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Downloads.EnqueueAsync((await rig.Store.EpisodesAsync()).Single());
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            CREATE TRIGGER full BEFORE UPDATE OF state ON podcast_download BEGIN SELECT RAISE(ABORT, 'database or disk is full'); END
            """));
        rig.Downloads.OpenPart = (path, mode) => new FullFile(path, mode);

        Assert.That(await rig.Downloads.RunAsync(default), Is.True, "a later pass tries again");

        Assert.That((await rig.Store.EpisodesAsync()).Single().Pending, Is.True);
        Assert.That(Directory.GetFiles(rig.Store.DirectoryPath, "*.part", SearchOption.AllDirectories), Is.Empty);
    }

    [Test]
    public async Task AnEpisodeWhoseRecordIsNotSaved_LeavesNoFile([Values] bool night)
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        if (night)
        {
            await rig.Services.PodcastNightRefresh.SetAsync(true);
            await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE podcast SET auto_download=1; UPDATE podcast_episode SET wanted=1"));
        }
        else
            await rig.Downloads.EnqueueAsync(item);
        // The check of the reference comes with the commit, when the file has its place already.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            CREATE TABLE late(id INTEGER REFERENCES podcast(id) DEFERRABLE INITIALLY DEFERRED);
            CREATE TRIGGER late_done AFTER INSERT ON podcast_download WHEN new.state='done' BEGIN INSERT INTO late VALUES(-1); END;
            """));
        Task Run() => night ? rig.Downloads.RunNightAsync(1, () => true, default) : rig.Downloads.RunAsync(default);

        await Run();

        Assert.That(rig.Http.Calls.Count(uri => uri.Host == "audio.example"), Is.EqualTo(1));
        Assert.That((await rig.Store.EpisodesAsync()).Single().FilePath, Is.Null);
        Assert.That(Directory.GetFiles(rig.Store.DirectoryPath, "*", SearchOption.AllDirectories), Is.Empty);

        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DROP TRIGGER late_done"));
        await Run();
        Assert.That((await rig.Store.EpisodesAsync()).Single().Downloaded, Is.True);
    }

    [Test]
    public async Task AnEpisodeWhoseTypeChangesInTheQueueKeepsItsFile()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Downloads.EnqueueAsync(item);
        rig.Http.Handler = (request, _) =>
        {
            if (request.RequestUri!.Host != "audio.example")
                return Task.FromResult(Reply(System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(Feed()).Replace("audio/mpeg", "audio/mp4"))));
            // Three bytes of six.
            var answer = Reply("abc"u8.ToArray(), "audio/mp4");
            answer.Content = new StreamContent(new MemoryStream("abc"u8.ToArray())) { Headers = { ContentType = new("audio/mp4"), ContentLength = 6 } };
            return Task.FromResult(answer);
        };
        await rig.Refresh.RefreshAsync(true);

        Assert.That(await rig.Downloads.RunAsync(default), Is.True);
        Assert.That(Directory.GetFiles(rig.Store.DirectoryPath, "*.part", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        await rig.Downloads.ClearAsync(item.Id);

        Assert.That(Directory.GetFiles(rig.Store.DirectoryPath, "*.part", SearchOption.AllDirectories), Is.Empty);
    }

    [Test]
    public async Task NotificationPauseRequiresAnExplicitResume()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Downloads.EnqueueAsync(item);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            sent.SetResult();
            await Task.Delay(-1, token);
            return Reply([]);
        };
        var task = rig.Downloads.RunAsync(default);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(rig.Downloads.ActiveTitle, Is.EqualTo(item.Title));
        await rig.Downloads.PauseAsync();
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Http.Handler = null;
        await rig.Downloads.RunAsync(default);
        Assert.That(rig.Http.Calls.Count, Is.EqualTo(2));
        await rig.Downloads.EnqueueAsync(item);
        await rig.Downloads.RunAsync(default);
        Assert.That(await rig.Downloads.SizeAsync(), Is.EqualTo(6));
    }

    [Test]
    public async Task WifiOnlyBreaksOffATransferOfAnyNetworkAndItGoesOnFromItsPart()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Downloads.EnqueueAsync((await rig.Store.EpisodesAsync()).Single());
        rig.Http.Handler = (_, _) =>
        {
            var reply = Reply("abc"u8.ToArray(), "audio/mpeg");
            reply.Headers.ETag = new("\"first\"");
            reply.Content.Headers.ContentLength = 6;
            return Task.FromResult(reply);
        };
        Assert.That(await rig.Downloads.RunAsync(default), Is.True);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            sent.SetResult();
            await Task.Delay(-1, token);
            return Reply([]);
        };
        var run = rig.Downloads.RunAsync(default);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Downloads.FollowWifiRule();
        Assert.That(run.IsCompleted, Is.False, "the rule is off");

        rig.Settings.Set(Core.Acquisition.DownloadCoordinator.WifiOnlyKey, "on");
        rig.Downloads.FollowWifiRule();

        Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(5)), Is.True, "the system is asked for another pass");
        Assert.That(rig.Work.Scheduled[^1].Network, Is.EqualTo(DownloadNetwork.Unmetered));
        Assert.That((await rig.Store.EpisodesAsync()).Single().Pending, Is.True);
        rig.Http.Handler = (request, _) =>
        {
            Assert.That(request.Headers.Range!.Ranges.Single().From, Is.EqualTo(3));
            var reply = Reply("def"u8.ToArray(), "audio/mpeg", HttpStatusCode.PartialContent);
            reply.Content.Headers.ContentRange = new(3, 5, 6);
            return Task.FromResult(reply);
        };
        Assert.That(await rig.Downloads.RunAsync(default), Is.False);
        Assert.That(await rig.Downloads.SizeAsync(), Is.EqualTo(6));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task BesideTheMusicOnlyTheStopOfTheExecutorIsThrown(bool stopped)
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Downloads.EnqueueAsync((await rig.Store.EpisodesAsync()).Single());
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            sent.SetResult();
            await Task.Delay(-1, token);
            return Reply([]);
        };
        using var stop = new CancellationTokenSource();
        var run = rig.Downloads.RunBesideMusicAsync(stop.Token);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (stopped)
        {
            await stop.CancelAsync();
            Assert.CatchAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
            return;
        }

        await rig.Services.Podcasts.SetAsync(false);
        Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(5)), Is.False, "the consent is withdrawn: no other pass");
    }

    [Test]
    public async Task RevocationRemovesAnInterruptedFileAndCancelsTheRetry()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Downloads.EnqueueAsync((await rig.Store.EpisodesAsync()).Single());
        rig.Http.Handler = (_, _) =>
        {
            var reply = Reply([1, 2], "audio/mpeg");
            reply.Content.Headers.ContentLength = 6;
            return Task.FromResult(reply);
        };
        await rig.Downloads.RunAsync(default);
        var part = Directory.GetFiles(rig.Store.DirectoryPath, "*.part", SearchOption.AllDirectories).Single();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            sent.SetResult();
            await Task.Delay(-1, token);
            return Reply([]);
        };
        var task = rig.Downloads.RunAsync(default);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Services.Podcasts.SetAsync(false);
        Assert.CatchAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        await rig.Downloads.ClearAsync(revoked: true);
        Assert.That(File.Exists(part), Is.False);
        Assert.That((await rig.Store.EpisodesAsync()).Single().Pending, Is.False);
    }

    [TestCase("audio/mpeg")]
    [TestCase("binary/octet-stream")]
    [TestCase("application/octet-stream")]
    public async Task ServerLengthOverridesFeedEstimate(string type)
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Downloads.EnqueueAsync((await rig.Store.EpisodesAsync()).Single());
        rig.Http.Handler = (_, _) => Task.FromResult(Reply([1, 2, 3], type));
        Assert.That(await rig.Downloads.RunAsync(default), Is.False);
        Assert.That(await rig.Downloads.SizeAsync(), Is.EqualTo(3));
    }

    [TestCase(403, false)]
    [TestCase(401, false)]
    [TestCase(503, true)]
    [TestCase(429, true)]
    public async Task ErrorDoesNotBlockLaterEpisodes(int code, bool retry)
    {
        await using var rig = await CreateAsync();
        rig.Http.Items = 2;
        await rig.Refresh.SubscribeAsync(Link);
        var items = await rig.Store.EpisodesAsync();
        foreach (var item in items)
            await rig.Downloads.EnqueueAsync(item);
        rig.Http.Calls.Clear();
        rig.Http.Handler = (r, _) => Task.FromResult(r.RequestUri == items[0].Audio
            ? new HttpResponseMessage((HttpStatusCode)code) : Reply([1, 2], "audio/mpeg"));
        Assert.That(await rig.Downloads.RunAsync(default), Is.EqualTo(retry));
        Assert.That(rig.Http.Calls, Has.Count.EqualTo(2));
        items = await rig.Store.EpisodesAsync();
        Assert.That((items[0].Failed, items[0].Pending, items[1].Downloaded), Is.EqualTo((!retry, retry, true)));
        rig.Http.Handler = null;
        if (!retry)
        {
            await rig.Downloads.RunAsync(default);
            Assert.That(rig.Http.Calls, Has.Count.EqualTo(2));
            await rig.Downloads.EnqueueAsync(items[0]);
        }
        await rig.Downloads.RunAsync(default);
        Assert.That((await rig.Store.EpisodesAsync()).All(e => e.Downloaded));
    }

    [Test]
    public async Task StalledHeadersTimeOutAndChangedFileReplacesPartial()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Downloads.EnqueueAsync(item);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            sent.TrySetResult();
            await Task.Delay(-1, token);
            return Reply([]);
        };
        var task = rig.Downloads.RunAsync(default);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rig.Library.Time.Advance(TimeSpan.FromSeconds(31));
        Assert.That(await task.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
        rig.Http.Handler = (_, _) =>
        {
            var response = Reply("old"u8.ToArray(), "audio/mpeg");
            response.Content.Headers.LastModified = Library.TempLibrary.Start;
            response.Content.Headers.ContentLength = 6;
            return Task.FromResult(response);
        };
        Assert.That(await rig.Downloads.RunAsync(default), Is.True);
        rig.Http.Handler = (r, _) =>
        {
            Assert.That(r.Headers.IfRange?.Date, Is.EqualTo(Library.TempLibrary.Start));
            Assert.That(r.Headers.Range!.Ranges.Single().From, Is.EqualTo(3));
            return Task.FromResult(Reply("newest"u8.ToArray(), "audio/mpeg"));
        };
        await rig.Downloads.RunAsync(default);
        Assert.That(File.ReadAllText((await rig.Store.EpisodesAsync()).Single().FilePath!), Is.EqualTo("newest"));
    }

    [TestCase("episode")]
    [TestCase("show")]
    [TestCase("all")]
    public async Task DeletionIsIndependentAndCancelsOnlyMatchingTransfers(string remove)
    {
        await using var rig = await CreateAsync();
        rig.Http.Items = 2;
        await rig.Refresh.SubscribeAsync(Link);
        var items = await rig.Store.EpisodesAsync();
        await rig.Downloads.EnqueueAsync(items[0]);
        await rig.Downloads.RunAsync(default);
        await rig.Downloads.EnqueueAsync(items[1]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            sent.TrySetResult();
            await Task.Delay(-1, token);
            return Reply([]);
        };
        var task = rig.Downloads.RunAsync(default);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await rig.Downloads.ClearAsync(items[0].Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(await rig.Downloads.SizeAsync(), Is.Zero);
        Assert.That(task.IsCompleted, Is.False);
        if (remove == "show")
            await rig.Store.RemoveAsync(items[1].PodcastId);
        else
            await rig.Downloads.ClearAsync(remove == "episode" ? items[1].Id : null);
        Assert.That(await task.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        Assert.That((await rig.Store.EpisodesAsync()).Any(e => e.Downloaded || e.Pending), Is.False);
    }

    [Test]
    public async Task PausedAndUpcomingStreamsUseNewLocalFilesAndUpdateWidget()
    {
        await using var rig = await CreateAsync();
        rig.Http.Items = 2;
        await rig.Refresh.SubscribeAsync(Link);
        var items = await rig.Store.EpisodesAsync();
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(items[0], items.Skip(1));
        var widget = WidgetState.From(engine.State, null, true);
        Assert.That((widget.Title, widget.Artist, widget.IsPlaying, widget.CanLike),
            Is.EqualTo((items[0].Title, items[0].Show, true, false)));
        player.PositionMs = 23000;
        engine.Pause();
        Assert.That(WidgetState.From(engine.State, null, true).IsPlaying, Is.False);
        foreach (var item in items)
            await rig.Downloads.EnqueueAsync(item);
        await rig.Downloads.RunAsync(default);
        engine.Play();
        Assert.That((player.Local, player.PositionMs), Is.EqualTo((true, 20000L)));
        engine.DownloadsChanged(await rig.Store.DownloadPathsAsync());
        engine.RevokePodcasts();
        engine.OnEnded();
        Assert.That((player.MediaId, player.Local), Is.EqualTo((items[1].MediaId, true)));
        engine.Pause();
        await engine.WaitForPendingWritesAsync();
    }

    [Test]
    public async Task ReplayMeasuredDurationResetAndErrorsUseEpisodeStateOnly()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        var revision = rig.Library.Writer.ListeningRevision;
        await rig.Store.ProgressAsync(item, 1390000, true, measured: 1800000);
        Assert.That(rig.Library.Writer.ListeningRevision, Is.EqualTo(revision));
        var played = (await rig.Store.EpisodesAsync()).Single();
        Assert.That((played.Duration, played.Resume), Is.EqualTo((1800000L, 1387000L)));
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(played);
        engine.ResetEpisode(item.Id);
        await rig.Store.ProgressAsync(played, 0, false, reset: true);
        Assert.That((player.PositionMs, engine.State.Episode!.Played), Is.EqualTo((0L, false)));
        var messages = new List<PlaybackMessageKind>();
        engine.Message += (_, msg) => messages.Add(msg.Kind);
        engine.OnPlayerError(PlaybackIssue.NetworkLost);
        engine.Play();
        player.DurationMs = 1900000;
        engine.OnPlayerError(PlaybackIssue.DecodeFailed);
        await engine.WaitForPendingWritesAsync();
        Assert.That(messages, Is.EqualTo(new[] { PlaybackMessageKind.EpisodeOffline, PlaybackMessageKind.EpisodeFailed }));
        var saved = (await rig.Store.EpisodesAsync()).Single();
        Assert.That((saved.Position, saved.Duration, saved.Played), Is.EqualTo((0L, 1900000L, false)));
    }

    [Test]
    public async Task AChangedFileIsOpenedAnewAtItsTimeAndOnlyOnceAtOnePlace()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        var player = new Player();
        var engine = Engine(rig, player);
        var messages = new List<PlaybackMessage>();
        engine.Message += (_, msg) => messages.Add(msg);
        engine.StartEpisode(item);
        player.PositionMs = 90000;
        player.HasEpisodeChanged = true;
        engine.OnPlayerError(PlaybackIssue.NetworkLost);
        Assert.That((player.MediaId, player.PositionMs, player.IsPlaying, messages.Count), Is.EqualTo((item.MediaId, 90000L, true, 0)));
        engine.OnPlayerError(PlaybackIssue.NetworkLost);
        Assert.That((player.IsPlaying, messages.Count), Is.EqualTo((false, 1)));
        await engine.WaitForPendingWritesAsync();
    }

    [Test]
    public async Task AFileThatChangesAgainAfterItPlayedOnIsOpenedAnew()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(item);
        player.PositionMs = 90000;
        player.HasEpisodeChanged = true;
        engine.OnPlayerError(PlaybackIssue.NetworkLost);
        player.PositionMs = 95000;
        engine.Tick();
        player.PositionMs = 90000;
        engine.OnPlayerError(PlaybackIssue.NetworkLost);
        Assert.That((player.MediaId, player.IsPlaying), Is.EqualTo((item.MediaId, true)));
        await engine.WaitForPendingWritesAsync();
    }

    [Test]
    public async Task AnEpisodeOfARemovedSubscriptionIsNotOpenedAnew([Values] bool paused)
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(item);
        await engine.WaitForPendingWritesAsync();
        if (paused)
            player.Pause();
        await rig.Store.RemoveAsync(item.PodcastId);
        engine.PodcastRemoved(item.PodcastId);
        player.HasEpisodeChanged = true;
        engine.OnPlayerError(PlaybackIssue.NetworkLost);
        Assert.That((player.IsPlaying, player.MediaId, engine.State.Episode), Is.EqualTo((false, (string?)null, (Episode?)null)));
        Assert.That(await engine.WaitForPendingWritesAsync());
    }

    [Test]
    public async Task TheEndOfAnEpisodeBeforeTheNewsOfTheRemovalGoesOnToAnotherSubscription()
    {
        await using var rig = await CreateAsync();
        rig.Http.Items = 3;
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Refresh.SubscribeAsync(Link + "/other");
        var shows = (await rig.Store.EpisodesAsync()).GroupBy(item => item.PodcastId).Select(show => show.ToList()).ToList();
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(shows[0][0], [.. shows[0].Skip(1), shows[1][0]]);
        await engine.WaitForPendingWritesAsync();
        await rig.Store.RemoveAsync(shows[0][0].PodcastId);
        engine.OnEnded();
        Assert.That((player.IsPlaying, player.MediaId), Is.EqualTo((true, shows[1][0].MediaId)));
        engine.PodcastRemoved(shows[0][0].PodcastId);
        Assert.That((player.IsPlaying, player.MediaId), Is.EqualTo((true, shows[1][0].MediaId)));
        Assert.That(await engine.WaitForPendingWritesAsync());
    }

    [Test]
    public async Task AStreamOfAClosedAppIsOpenedAtItsPlaceByTheNextPress()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(item);
        player.PositionMs = 90000;
        engine.Pause();
        engine.SuspendEpisode();
        Assert.That((player.MediaId, engine.State.Episode?.Id), Is.EqualTo(((string?)null, item.Id)));
        engine.Play();
        Assert.That((player.MediaId, player.PositionMs, player.IsPlaying), Is.EqualTo((item.MediaId, 90000L, true)));
        await engine.WaitForPendingWritesAsync();
    }

    [Test]
    public async Task AnEpisodeOfARemovedSubscriptionPlaysToItsEndAndNothingFollows()
    {
        await using var rig = await CreateAsync();
        rig.Http.Items = 3;
        await rig.Refresh.SubscribeAsync(Link);
        var items = await rig.Store.EpisodesAsync();
        var player = new Player();
        var engine = Engine(rig, player);
        engine.StartEpisode(items[0], items.Skip(1));
        await engine.WaitForPendingWritesAsync();
        await rig.Store.RemoveAsync(items[0].PodcastId);
        engine.PodcastRemoved(items[0].PodcastId);
        Assert.That((player.IsPlaying, player.MediaId), Is.EqualTo((true, items[0].MediaId)));
        engine.OnEnded();
        Assert.That((player.IsPlaying, player.MediaId, engine.State.Episode), Is.EqualTo((false, (string?)null, (Episode?)null)));
        Assert.That(await engine.WaitForPendingWritesAsync());
    }

    [Test]
    public async Task AVideoThatYouTubeRefusesSaysWhyAndSwitchingYouTubeOffEndsVideosOnly()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var ordinary = (await rig.Store.EpisodesAsync()).Single();
        _ = new FakeTube(rig, videos: 1);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        var video = (await rig.Store.EpisodesAsync()).Single(item => item.Video is not null);
        var player = new Player();
        var engine = Engine(rig, player);
        var messages = new List<PlaybackMessage>();
        engine.Message += (_, msg) => messages.Add(msg);

        engine.StartEpisode(video);
        player.EpisodeFailure = VideoFailure.AgeRestricted;
        engine.OnPlayerError(PlaybackIssue.DecodeFailed);
        player.EpisodeFailure = null;
        // Switched off, YouTube gives no ticket for the stream.
        player.MayOpen = false;
        engine.StartEpisode(video);
        player.MayOpen = true;
        Assert.That(messages.Select(message => message.Kind), Is.EqualTo(new[] { PlaybackMessageKind.VideoAgeRestricted, PlaybackMessageKind.VideosOff }));
        Assert.That(messages.Select(PocketMusic.Texts.PlaybackTexts.Notice),
            Is.EqualTo(new[] { "YouTube даёт это видео только взрослым со входом в аккаунт", "YouTube выключен в «Источниках»" }));

        // The owner switches YouTube off while something plays.
        engine.StartEpisode(video);
        engine.RevokePodcasts(videosOnly: true);
        Assert.That((player.IsPlaying, engine.State.Episode), Is.EqualTo((false, (Episode?)null)));
        engine.StartEpisode(ordinary);
        engine.RevokePodcasts(videosOnly: true);
        Assert.That(player.IsPlaying);
        Assert.That(messages, Has.Count.EqualTo(2));
        await engine.WaitForPendingWritesAsync();
    }

    private sealed class StalledAudio : MemoryStream
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            await Task.Delay(-1, cancellationToken);
            return 0;
        }
    }

    [Test]
    public async Task SilentBodyTimesOutAndAnOverlongResponseIsNotPublished()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Downloads.EnqueueAsync((await rig.Store.EpisodesAsync()).Single());
        var stream = new StalledAudio();
        rig.Http.Handler = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new("audio/mpeg");
            response.Content.Headers.ContentLength = 6;
            return Task.FromResult(response);
        };
        var task = rig.Downloads.RunAsync(default);
        await stream.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rig.Library.Time.Advance(TimeSpan.FromSeconds(31));
        Assert.That(await task.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
        rig.Http.Handler = (_, _) =>
        {
            var response = Reply([1, 2, 3], "audio/mpeg");
            response.Content.Headers.ContentLength = 2;
            return Task.FromResult(response);
        };
        Assert.That(await rig.Downloads.RunAsync(default), Is.False);
        var item = (await rig.Store.EpisodesAsync()).Single();
        Assert.That(item.Failed && !item.Downloaded);
        Assert.That(await rig.Downloads.SizeAsync(), Is.Zero);
    }
}
