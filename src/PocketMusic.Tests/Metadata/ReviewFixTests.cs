using System.Globalization;
using System.Text.RegularExpressions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The behaviour of the queue, the work, the coordinator and the identification that the review of the change asked to pin down:
/// nothing is skipped by a cursor, a cooldown is kept across a reconnect, a released move starts no network work, a switch that is
/// turned on during an operation is not lost, the identifiers in the tags are not trusted blindly.
/// </summary>
public sealed class ReviewFixTests
{
    private MetadataRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await MetadataRig.CreateAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _rig.DisposeAsync();
    }

    private string OutcomeOf(long fileId) => _rig.Library.Read(c => c.Scalar<string>("SELECT outcome FROM enrichment_item WHERE file_id = @f", ("@f", fileId))!);

    private string PathOf(long fileId) => _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId))!);

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.That(condition(), Is.True, "the awaited change did not happen");
    }

    private static string Rec(int i) => string.Create(CultureInfo.InvariantCulture, $"7a000000-0000-4000-8000-{i:000000000000}");

    private static string Credit => "\"artist-credit\":[{\"name\":\"Radiohead\",\"joinphrase\":\"\",\"artist\":{\"id\":\"" + MusicBrainzAnswers.Radiohead + "\",\"name\":\"Radiohead\"}}]";

    /// <summary>
    /// An album of twelve tracks "Track 1" to "Track 12": the search answers by the title it is asked, the edition lists them all.
    /// </summary>
    private static void WithTwelveTrackAlbum(FakeWeb web, long length)
    {
        web.Route(u => u.AbsolutePath == "/ws/2/recording" && u.Query.Contains("query=", StringComparison.Ordinal), request =>
        {
            var asked = Regex.Match(Uri.UnescapeDataString(request.RequestUri!.Query), @"Track (\d+)");
            var i = int.Parse(asked.Groups[1].Value, CultureInfo.InvariantCulture);
            return FakeWeb.JsonAnswer("{\"recordings\":[{\"id\":\"" + Rec(i) + "\",\"score\":100,\"title\":\"Track " + i + "\",\"length\":" + length.ToString(CultureInfo.InvariantCulture)
                + "," + Credit + ",\"releases\":[{\"id\":\"" + MusicBrainzAnswers.OkComputerRelease + "\",\"title\":\"OK Computer\",\"status\":\"Official\",\"date\":\"1997-05-21\","
                + "\"release-group\":{\"id\":\"" + MusicBrainzAnswers.OkComputerGroup + "\",\"title\":\"OK Computer\",\"primary-type\":\"Album\",\"secondary-types\":[]}}]}]}");
        });
        var tracks = string.Join(",", Enumerable.Range(1, 12).Select(i =>
            "{\"id\":\"7b000000-0000-4000-8000-" + i.ToString("000000000000", CultureInfo.InvariantCulture) + "\",\"position\":" + i + ",\"number\":\"" + i + "\",\"title\":\"Track " + i
            + "\",\"length\":" + length.ToString(CultureInfo.InvariantCulture) + ",\"recording\":{\"id\":\"" + Rec(i) + "\",\"title\":\"Track " + i + "\",\"length\":"
            + length.ToString(CultureInfo.InvariantCulture) + "," + Credit + "}}"));
        web.Json(u => u.AbsolutePath == "/ws/2/release/" + MusicBrainzAnswers.OkComputerRelease,
            "{\"id\":\"" + MusicBrainzAnswers.OkComputerRelease + "\",\"title\":\"OK Computer\",\"status\":\"Official\",\"date\":\"1997-05-21\"," + Credit
            + ",\"release-group\":{\"id\":\"" + MusicBrainzAnswers.OkComputerGroup + "\",\"title\":\"OK Computer\",\"primary-type\":\"Album\",\"secondary-types\":[]},"
            + "\"media\":[{\"position\":1,\"track-count\":12,\"tracks\":[" + tracks + "]}]}");
    }

    // The portions

    [Test]
    public async Task AlbumOfTwelveTracks_EveryTrackReachesFound_ThroughThePortionPath_AndShareOneRelease()
    {
        await _rig.Coordinator.StartAsync();
        var imported = new List<(long FileId, long TrackId, string Path)>();
        for (var i = 1; i <= 12; i++)
        {
            imported.Add(await _rig.ImportAsync("Track " + i, "Radiohead", "OK Computer (Remastered)", 2009, trackNo: i));
        }

        WithTwelveTrackAlbum(_rig.Network, _rig.DurationOf(imported[0].Path));
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);

        var outcome = await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(MaintenanceOutcome.Done));
            Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM enrichment_item WHERE outcome = 'found'"), Is.EqualTo(12), "all twelve, not the first few");
            Assert.That(_rig.Library.Count("SELECT COUNT(DISTINCT release_id) FROM track"), Is.EqualTo(1), "one album, not split");
            Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(12));
            for (var i = 1; i <= 12; i++)
            {
                Assert.That(_rig.TagsOf(PathOf(imported[i - 1].FileId)).RecordingMbid, Is.EqualTo(Rec(i)), "track " + i);
            }
        });
    }

    [Test]
    public async Task TracksImportedWhileARunGoes_AreNotSkippedByTheCursor()
    {
        var first = await _rig.ImportAsync("Track 1", "Radiohead", "OK Computer", 1997, trackNo: 1);
        WithTwelveTrackAlbum(_rig.Network, _rig.DurationOf(first.Path));
        await _rig.RunPortionAsync();
        Assert.That(_rig.Batches.CursorOf(EnrichmentWork.WorkName), Is.Not.Null, "the cursor moved past the first file");

        // A file that comes later gets a smaller number than a cursor that has moved far on would allow.
        var late = await _rig.ImportAsync("Track 2", "Radiohead", "OK Computer", 1997, trackNo: 2, subfolder: "Late");
        Assert.That(await _rig.Work.NextAsync(long.MaxValue - 1, 50, default), Is.EqualTo(new[] { late.FileId }), "the work asks what waits, wherever the cursor is");
        await _rig.RunPortionAsync();

        Assert.That(OutcomeOf(late.FileId), Is.EqualTo("found"));
    }

    private sealed class LateWork : IMaintenanceWork
    {
        private readonly Queue<long> _items = new();
        private bool _fired;

        public MaintenanceBatches? Batches { get; set; }

        public List<long> Done { get; } = [];

        public string Name => "late-work";

        public Task<IReadOnlyList<long>> NextAsync(long? after, int count, CancellationToken cancellationToken)
        {
            var portion = _items.ToList();
            _items.Clear();
            if (portion.Count == 0 && !_fired)
            {
                // The read found nothing; an item arrives right after it, while the run goes on.
                _fired = true;
                _items.Enqueue(7);
                Batches!.WorkAdded(this);
            }

            return Task.FromResult<IReadOnlyList<long>>(portion);
        }

        public Task ProcessAsync(long item, CancellationToken cancellationToken)
        {
            Done.Add(item);
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task ARequestAfterTheLastEmptyRead_IsNotDropped()
    {
        var work = new LateWork { Batches = _rig.Batches };

        var outcome = await _rig.Batches.RunAsync(work, default);

        Assert.That(outcome, Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That(work.Done, Is.EqualTo(new long[] { 7 }), "the run looked again before it ended");
    }

    [Test]
    public async Task AFileThatCannotBeRead_LeavesTheQueue_SoThePortionEnds()
    {
        var gone = await _rig.ImportAsync("Gone", "Radiohead", "OK Computer", 1997);
        File.Delete(gone.Path);

        var outcome = await _rig.RunPortionAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(outcome, Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That(OutcomeOf(gone.FileId), Is.EqualTo("unavailable"), "it waits for a later try, it is not asked again at once");
    }

    // A released move starts no network work

    [Test]
    public async Task ReleasingADeferredMove_DoesNotQueueTheFilesThatWaitForARetry()
    {
        await _rig.DisposeAsync();
        _rig = await MetadataRig.CreateAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], UnavailableBackoff = TimeSpan.FromMinutes(2) });
        var playing = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009, subfolder: "Playing");
        var waiting = await _rig.ImportAsync("Other", "Radiohead", "Else", 2001, subfolder: "Waiting");
        _rig.Network.WithKarmaPolice(_rig.DurationOf(playing.Path));
        await _rig.Coordinator.StartAsync();
        _rig.Playing.Tracks.Add(playing.TrackId);
        await _rig.Engine.EnrichAsync(playing.FileId, default);
        Assert.That(PathOf(playing.FileId), Is.EqualTo(playing.Path), "the file the player holds is not moved yet");
        await _rig.Store.SetOutcomeAsync(waiting.FileId, EnrichmentOutcome.Unavailable);

        // The file waits for MusicBrainz only: nothing of its lyrics and credits steps is queued.
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM enrichment_step WHERE file_id = @f", ("@f", waiting.FileId)));
        await _rig.Store.SetRetryAfterAsync(_rig.Library.Time.GetUtcNow() + TimeSpan.FromMinutes(2));
        _rig.Scheduler.Clear();
        var asked = _rig.Network.Requests.Count;

        _rig.Playing.Release();
        await WaitAsync(() => PathOf(playing.FileId) != playing.Path);
        await Task.Delay(100);

        Assert.Multiple(() =>
        {
            Assert.That(OutcomeOf(waiting.FileId), Is.EqualTo("unavailable"), "a move is no reason to ask the service again");
            Assert.That(_rig.Scheduler.Scheduled, Is.Empty, "and no network work is scheduled");
            Assert.That(_rig.Network.Requests, Has.Count.EqualTo(asked));
        });
    }

    // The pause after an outage

    [Test]
    public async Task Outage_ReconnectInsideThePause_AsksNothing_AndTheEndOfThePauseQueuesTheFile()
    {
        await _rig.DisposeAsync();
        _rig = await MetadataRig.CreateAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], UnavailableBackoff = TimeSpan.FromMinutes(2) });
        var (fileId, _, path) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        _rig.Network.WithKarmaPolice(_rig.DurationOf(path));
        _rig.Network.Offline = true;
        await _rig.Coordinator.StartAsync();
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);
        await _rig.RunPortionAsync();
        Assert.That(OutcomeOf(fileId), Is.EqualTo("unavailable"));
        var asked = _rig.Network.Requests.Count;
        _rig.Scheduler.Clear();

        // The network is back a minute into the two minutes of pause.
        _rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        _rig.Network.Offline = false;
        _rig.Connectivity.IsConnected = true;
        _rig.Connectivity.Raise();
        await Task.Delay(100);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("unavailable"), "the pause is not over");
        Assert.That(_rig.Scheduler.Scheduled, Is.Empty);
        Assert.That(_rig.Network.Requests, Has.Count.EqualTo(asked));

        _rig.Library.Time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);
        await _rig.RunPortionAsync();

        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"), "when the pause ended the file was queued and tried");
    }

    [Test]
    public async Task Outage_ThePauseSurvivesARestart()
    {
        await _rig.DisposeAsync();
        _rig = await MetadataRig.CreateAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], UnavailableBackoff = TimeSpan.FromMinutes(2) });
        var (fileId, _, path) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        _rig.Network.WithKarmaPolice(_rig.DurationOf(path));
        _rig.Network.Offline = true;
        await _rig.RunPortionAsync();

        _rig.Build(null);
        _rig.Network.Offline = false;
        _rig.Scheduler.Clear();
        await _rig.Coordinator.StartAsync();

        Assert.That(OutcomeOf(fileId), Is.EqualTo("unavailable"), "a start inside the pause does not requeue the file");
        _rig.Library.Time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);
        Assert.That(OutcomeOf(fileId), Is.EqualTo("pending"));
    }

    // A switch turned on while an operation runs, and rows left behind at start

    [Test]
    public async Task MusicBrainzSwitchedOnWhileTheFileIsBeingRecordedAsDisabled_TheFileIsQueuedAgain()
    {
        var (fileId, _, _) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        _rig.Services.SetEnabled(OutboundProvider.MusicBrainz, false);
        // The owner switches the service on right after the engine has seen it off: the queueing after the switch has passed already.
        _rig.Settings.Flip = ("privacy.musicbrainz", 2, "on"); // the first read was the switch-off itself
        var requeued = 0;
        _rig.Engine.Requeued += (_, _) => requeued++;

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("pending"), "not left as «выключено» for a service that is on");
        Assert.That(requeued, Is.EqualTo(1));
    }

    [Test]
    public async Task CoverArchiveSwitchedOnWhileTheCoverStepWasSkipped_TheCoverIsQueuedAgain()
    {
        var (fileId, _, path) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        _rig.Network.WithKarmaPolice(_rig.DurationOf(path));
        // Reads of the switch: the switch-off itself, the check before the fetch, the cover step; the next one is the check after the outcome is stored.
        _rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
        _rig.Settings.Flip = ("privacy.cover-art", 3, "on");

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("pending"), "the cover waits in the queue, not for a switch that was already turned");
    }

    [Test]
    public async Task Start_RowsThatWaitForAServiceThatIsOn_AreQueued()
    {
        var disabled = await _rig.ImportAsync("One", "Radiohead", "A", 2000, subfolder: "One");
        var noCover = await _rig.ImportAsync("Two", "Radiohead", "A", 2000, subfolder: "Two");
        await _rig.Store.SetOutcomeAsync(disabled.FileId, EnrichmentOutcome.Disabled);
        await _rig.Store.SetOutcomeAsync(noCover.FileId, EnrichmentOutcome.Found, "A (2000)", coverPending: true);
        _rig.Scheduler.Clear();

        await _rig.Coordinator.StartAsync();

        Assert.That(OutcomeOf(disabled.FileId), Is.EqualTo("pending"));
        Assert.That(OutcomeOf(noCover.FileId), Is.EqualTo("pending"));
        Assert.That(_rig.Scheduler.Scheduled, Does.Contain(EnrichmentWork.WorkName));
    }

    [Test]
    public async Task Start_RowsThatWaitForAServiceThatIsOff_StayAndTheSheetCanSwitchTheCoverArchiveOn()
    {
        var noCover = await _rig.ImportAsync("Two", "Radiohead", "A", 2000);
        await _rig.Store.SetOutcomeAsync(noCover.FileId, EnrichmentOutcome.Found, "A (2000)", coverPending: true);
        _rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);

        await _rig.Coordinator.StartAsync();

        var status = (await _rig.Coordinator.GetStatusAsync(noCover.TrackId))!;
        Assert.That(status.Outcome, Is.EqualTo(EnrichmentOutcome.Found));
        Assert.That(status.CoverPending, Is.True, "the sheet explains the missing cover");

        _rig.Coordinator.EnableCoverArt();
        await WaitAsync(() => OutcomeOf(noCover.FileId) == "pending");
        Assert.That(_rig.Services.IsEnabled(OutboundProvider.CoverArtArchive), Is.True);
    }

    // The sheet

    [Test]
    public async Task TheCoordinator_RelaysWhatHappensInTheBackground_ToTheSheet()
    {
        var (fileId, _, path) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        _rig.Network.WithKarmaPolice(_rig.DurationOf(path));
        var changes = 0;
        await _rig.Coordinator.StartAsync();
        _rig.Coordinator.Changed += (_, _) => Interlocked.Increment(ref changes);

        await _rig.RunPortionAsync();

        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
        Assert.That(Volatile.Read(ref changes), Is.GreaterThan(0));
    }

    [Test]
    public async Task ChoosingACandidate_IsToldByItsIdentity_AndOnlyWhileTheTrackWaitsForTheChoice()
    {
        var (fileId, trackId, path) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer", 1997);
        _rig.Network.WithKarmaPolice(_rig.DurationOf(path));
        var offered = new EnrichmentCandidate(MusicBrainzAnswers.KarmaPoliceRecording, MusicBrainzAnswers.OkComputerRelease, "Karma Police", "Radiohead", "OK Computer", 1997, null, null);

        Assert.That(await _rig.Coordinator.ChooseAsync(trackId, offered), Is.False, "the track does not wait for a choice");

        await _rig.Store.SaveCandidatesAsync(fileId, [offered]);
        await _rig.Store.SetOutcomeAsync(fileId, EnrichmentOutcome.NeedsReview);
        var stale = offered with { RecordingMbid = "00000000-0000-4000-8000-000000000000" };
        Assert.That(await _rig.Coordinator.ChooseAsync(trackId, stale), Is.False, "a candidate that is not among the stored ones is not applied");
        Assert.That(OutcomeOf(fileId), Is.EqualTo("needs_review"));

        Assert.That(await _rig.Coordinator.ChooseAsync(trackId, offered), Is.True);
        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));

        await _rig.Coordinator.KeepAsync(trackId);
        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"), "a result that arrived is not overwritten by a late «оставить»");
    }

    [Test]
    public async Task StorageBack_TheRewritesThatWereLeftAreSettledThen()
    {
        var (fileId, _, path) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        await _rig.Rewriter.PlanAsync(fileId, new TagEdit { RecordingMbid = MusicBrainzAnswers.KarmaPoliceRecording }, null, default, automatic: false);
        _rig.Build(new PocketMusic.Tests.DataSafety.ThrowingCrashPoint(FileRewriter.CrashCopied));
        Assert.ThrowsAsync<PocketMusic.Tests.DataSafety.SimulatedCrash>(() => _rig.Rewriter.RunAsync(fileId, default));
        _rig.Build(null);
        _rig.Library.Storage.IsMounted = false;
        await _rig.Coordinator.StartAsync();
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT write_state FROM enrichment_item WHERE file_id = @f", ("@f", fileId))), Is.EqualTo("copying"), "nothing is settled while the volume is away");

        _rig.Library.Storage.IsMounted = true;
        _rig.Library.Storage.RaiseChanged();

        await WaitAsync(() => _rig.Library.Read(c => c.Scalar<string?>("SELECT write_state FROM enrichment_item WHERE file_id = @f", ("@f", fileId))) is null);
        Assert.That(_rig.TagsOf(path).RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
    }

    // «Искать снова»

    [Test]
    public async Task SearchAgain_ForgetsOnlyTheSearchesOfThatTrack()
    {
        var first = await _rig.ImportAsync("Aaa", "Radiohead", "Album", 2000, subfolder: "A");
        var second = await _rig.ImportAsync("Bbb", "Radiohead", "Album", 2000, subfolder: "B");
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/recording", """{"recordings":[]}""");
        await _rig.RunPortionAsync();
        Assert.That(OutcomeOf(first.FileId), Is.EqualTo("not_found"));
        long Cached(string title) => _rig.Library.Count($"SELECT COUNT(*) FROM metadata_cache WHERE provider = 'musicbrainz' AND key LIKE 'recording-search:{title}|%'");
        Assert.That(Cached("aaa"), Is.GreaterThan(0));
        Assert.That(Cached("bbb"), Is.GreaterThan(0));
        var others = Cached("bbb");

        await _rig.Coordinator.SearchAgainAsync(first.TrackId);

        Assert.That(Cached("aaa"), Is.Zero, "the track asks again");
        Assert.That(Cached("bbb"), Is.EqualTo(others), "the other track keeps its answers");
        Assert.That(OutcomeOf(first.FileId), Is.EqualTo("pending"));
    }

    // The identification

    private static string ReleaseOf(string id, params (string Title, string RecordingId, int Position)[] tracks)
    {
        var list = string.Join(",", tracks.Select(t => "{\"id\":\"" + Guid.NewGuid() + "\",\"position\":" + t.Position + ",\"number\":\"" + t.Position + "\",\"title\":\"" + t.Title
            + "\",\"length\":261000,\"recording\":{\"id\":\"" + t.RecordingId + "\",\"title\":\"" + t.Title + "\",\"length\":261000," + Credit + "}}"));
        return "{\"id\":\"" + id + "\",\"title\":\"Edition\",\"status\":\"Official\",\"date\":\"2001-01-01\"," + Credit
            + ",\"release-group\":{\"id\":\"" + id + "\",\"title\":\"Edition\",\"primary-type\":\"Album\",\"secondary-types\":[]},\"media\":[{\"position\":1,\"track-count\":" + tracks.Length + ",\"tracks\":[" + list + "]}]}";
    }

    [Test]
    public async Task KnownEdition_ThatDoesNotHoldTheFile_NeverFallsBackToASearchOfAllMusicBrainz()
    {
        var (fileId, _, path) = await _rig.ImportAsync("Totally Different Song", "Radiohead", "Elsewhere", 2005);
        var before = _rig.TagsOf(path).Digest();
        _rig.Network.WithKarmaPolice();
        await _rig.Store.SetKnownEditionAsync(fileId, MusicBrainzAnswers.OkComputerRelease);

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("not_found"));
        Assert.That(_rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Does.Not.Contain("/ws/2/recording"), "no search");
        Assert.That(_rig.TagsOf(path).Digest(), Is.EqualTo(before));
    }

    [Test]
    public async Task KnownEdition_WithTwoAlikeTracks_OffersThemFromThatEdition()
    {
        var (fileId, trackId, path) = await _rig.ImportAsync("Karma Police", "Radiohead", "Elsewhere", 2005);
        var edition = "9f000000-0000-4000-8000-000000000001";
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/release/" + edition, ReleaseOf(edition, ("Karma Police", Rec(1), 1), ("Karma Police", Rec(2), 2)));
        await _rig.Store.SetKnownEditionAsync(fileId, edition);

        await _rig.Engine.EnrichAsync(fileId, default);

        var status = (await _rig.Store.GetStatusAsync(trackId))!;
        Assert.That(status.Outcome, Is.EqualTo(EnrichmentOutcome.NeedsReview));
        Assert.That(status.Candidates.Select(c => c.ReleaseMbid), Is.All.EqualTo(edition), "the candidates are tracks of the known edition");
        Assert.That(_rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Does.Not.Contain("/ws/2/recording"));
        Assert.That(_rig.TagsOf(path).Album, Is.EqualTo("Elsewhere"));
    }

    [Test]
    public async Task TaggedRelease_ThatDoesNotHoldTheTaggedRecording_IsForReview_NotSilentlyAnotherRelease()
    {
        var (fileId, trackId, path) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        _rig.Network.WithKarmaPolice(_rig.DurationOf(path));
        var other = "9f000000-0000-4000-8000-000000000002";
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/release/" + other, ReleaseOf(other, ("Paranoid Android", Rec(3), 1)));
        new TagWriter(_rig.Library.Log.For<TagWriter>(), new Core.Platform.LocalFileSystem()).Write(path, new TagEdit { RecordingMbid = MusicBrainzAnswers.KarmaPoliceRecording, ReleaseMbid = other });

        // The edition is looked up by the tags the library has read: another program's write is scanned first.
        await _rig.Library.ScanAsync();
        var before = _rig.TagsOf(path).Digest();

        await _rig.Engine.EnrichAsync(fileId, default);

        var status = (await _rig.Store.GetStatusAsync(trackId))!;
        Assert.That(status.Outcome, Is.EqualTo(EnrichmentOutcome.NeedsReview));
        Assert.That(status.Candidates.Select(c => c.RecordingMbid), Does.Contain(MusicBrainzAnswers.KarmaPoliceRecording), "the tagged recording is offered");
        Assert.That(_rig.TagsOf(path).Digest(), Is.EqualTo(before), "the file is not touched");
    }

    [Test]
    public async Task TaggedRecordingOfAnotherSong_AStrongSearchMatchIsOfferedToo_EvenWhenItIsTheOnlyOne()
    {
        var (fileId, trackId, path) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        _rig.Network.WithKarmaPolice(_rig.DurationOf(path));
        var wrong = "9f000000-0000-4000-8000-000000000003";
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/recording/" + wrong, "{\"id\":\"" + wrong + "\",\"title\":\"Fake Plastic Trees\",\"length\":290000," + Credit + ",\"releases\":[]}");
        new TagWriter(_rig.Library.Log.For<TagWriter>(), new Core.Platform.LocalFileSystem()).Write(path, new TagEdit { RecordingMbid = wrong });

        // The edition is looked up by the tags the library has read: another program's write is scanned first.
        await _rig.Library.ScanAsync();

        await _rig.Engine.EnrichAsync(fileId, default);

        var status = (await _rig.Store.GetStatusAsync(trackId))!;
        Assert.That(status.Outcome, Is.EqualTo(EnrichmentOutcome.NeedsReview));
        Assert.That(status.Candidates.Select(c => c.RecordingMbid), Is.EquivalentTo(new[] { wrong, MusicBrainzAnswers.KarmaPoliceRecording }));
    }

    // Dates

    [Test]
    public async Task ADateOfMonthPrecision_IsWrittenAsItsYear_AndTheReadBackAgrees()
    {
        var (fileId, _, path) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        var edit = new TagEdit { Title = "Karma Police", Album = "OK Computer", Date = "1997-05", RecordingMbid = MusicBrainzAnswers.KarmaPoliceRecording };
        Assert.That(edit.Date, Is.EqualTo("1997"));
        Assert.That(new TagEdit { Date = "1997-05-21" }.Date, Is.EqualTo("1997-05-21"));
        Assert.That(new TagEdit { Date = "nonsense" }.Date, Is.Null);

        await _rig.Rewriter.PlanAsync(fileId, edit, null, default, automatic: false);
        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That(result, Is.EqualTo(RewriteResult.Done));
        Assert.That(_rig.TagsOf(PathOf(fileId)).Year, Is.EqualTo(1997));
        Assert.That(_rig.Library.Read(c => c.Scalar<string?>("SELECT write_state FROM enrichment_item WHERE file_id = @f", ("@f", fileId))), Is.Null);
    }
}
