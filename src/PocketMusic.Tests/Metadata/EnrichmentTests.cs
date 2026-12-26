using System.Globalization;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// Identification of imported tracks and its separate outcomes: found, unavailable, not found, needs review, disabled, kept.
/// </summary>
public sealed class EnrichmentTests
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

    private async Task<(long FileId, long TrackId, string Path)> ImportKarmaPoliceAsync(string album = "OK Computer (Remastered)", string title = "Karma Police")
    {
        var imported = await _rig.ImportAsync(title, "Radiohead", album, 2009);
        _rig.Network.WithKarmaPolice(_rig.DurationOf(imported.Path));
        return imported;
    }

    private string OutcomeOf(long fileId) => _rig.Library.Read(c => c.Scalar<string>("SELECT outcome FROM enrichment_item WHERE file_id = @f", ("@f", fileId))!);

    private string PathOf(long fileId) => _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId))!);

    private static string SearchJson(params (string Id, long Length, string? Disambiguation, string ReleaseId, string Album, string Date)[] recordings)
    {
        string Recording((string Id, long Length, string? Disambiguation, string ReleaseId, string Album, string Date) r) =>
            "{\"id\":\"" + r.Id + "\",\"score\":100,\"title\":\"Karma Police\",\"length\":" + r.Length.ToString(CultureInfo.InvariantCulture)
            + (r.Disambiguation is null ? string.Empty : ",\"disambiguation\":\"" + r.Disambiguation + "\"")
            + ",\"artist-credit\":[{\"name\":\"Radiohead\",\"joinphrase\":\"\",\"artist\":{\"id\":\"" + MusicBrainzAnswers.Radiohead + "\",\"name\":\"Radiohead\"}}]"
            + ",\"releases\":[{\"id\":\"" + r.ReleaseId + "\",\"title\":\"" + r.Album + "\",\"status\":\"Official\",\"date\":\"" + r.Date
            + "\",\"release-group\":{\"id\":\"" + r.ReleaseId + "\",\"title\":\"" + r.Album + "\",\"primary-type\":\"Album\",\"secondary-types\":[]}}]}";
        return "{\"recordings\":[" + string.Join(",", recordings.Select(Recording)) + "]}";
    }

    // Found

    [Test]
    public async Task Found_TracksGetTheIdentifiersAndTheCorrectedTagsInTheFileAndTheLibrary()
    {
        var (fileId, trackId, _) = await ImportKarmaPoliceAsync();

        await _rig.Engine.EnrichAsync(fileId, default);

        var status = await _rig.Store.GetStatusAsync(trackId);
        var now = PathOf(fileId);
        var tags = _rig.TagsOf(now);
        Assert.Multiple(() =>
        {
            Assert.That(status!.Outcome, Is.EqualTo(EnrichmentOutcome.Found));
            Assert.That(status.Summary, Is.EqualTo("OK Computer (1997)"));
            Assert.That(status.RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording), "the sheet shows the identified recording");
            Assert.That(status.RecordingTitle, Is.EqualTo("Karma Police"));
            Assert.That(tags.Album, Is.EqualTo("OK Computer"));
            Assert.That(tags.Year, Is.EqualTo(1997));
            Assert.That(tags.TrackNumber, Is.EqualTo(6));
            Assert.That(tags.RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
            Assert.That(tags.ReleaseMbid, Is.EqualTo(MusicBrainzAnswers.OkComputerRelease));
            Assert.That(tags.ReleaseGroupMbid, Is.EqualTo(MusicBrainzAnswers.OkComputerGroup));
            Assert.That(tags.Artists, Is.EqualTo(new[] { "Radiohead" }));
            Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(1));
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT title FROM release WHERE id = (SELECT release_id FROM track WHERE id = @t)", ("@t", trackId))), Is.EqualTo("OK Computer"));
        });
    }

    [Test]
    public async Task Found_ByMbidInTheTags_TakesTheDataWithoutASearch()
    {
        var (fileId, _, path) = await ImportKarmaPoliceAsync();
        new TagWriter(_rig.Library.Log.For<TagWriter>(), new Core.Platform.LocalFileSystem()).Write(path, new TagEdit { RecordingMbid = MusicBrainzAnswers.KarmaPoliceRecording, ReleaseMbid = MusicBrainzAnswers.OkComputerRelease });
        await _rig.Library.ScanAsync();

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
        Assert.That(_rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Does.Not.Contain("/ws/2/recording"), "no search");
        Assert.That(_rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Does.Contain("/ws/2/recording/" + MusicBrainzAnswers.KarmaPoliceRecording));
        Assert.That(_rig.TagsOf(PathOf(fileId)).Album, Is.EqualTo("OK Computer"));
    }

    [Test]
    public async Task TheEditionOfAFileThatWasReplacedWhileItWasLookedUpIsNotUsed()
    {
        var (fileId, _, path) = await ImportKarmaPoliceAsync();
        var came = default(string);
        _rig.Network.Json(_ =>
        {
            if (came is null)
            {
                var time = File.GetLastWriteTimeUtc(path);
                var bytes = File.ReadAllBytes(path);
                bytes[^200] ^= 0xFF;
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, time);
                came = _rig.Files.ComputeSha256(path);
            }

            return false;
        }, "{}");

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(came, Is.Not.Null);
        Assert.That((PathOf(fileId), _rig.Files.ComputeSha256(path), OutcomeOf(fileId)), Is.EqualTo((path, came, "pending")), "the file that came is looked up by itself");
    }

    // MusicBrainz calls the song «Karma Police»; which version of it the file is, the tags say.
    [TestCase("karma police (Remastered 2009)", "Karma Police (Remastered 2009)")]
    [TestCase("karma police [Explicit]", "Karma Police [Explicit]")]
    [TestCase("06 - karma police", "Karma Police")]
    [TestCase("karma police (Official Video)", "Karma Police")]
    [TestCase("karma police (film)", "karma police (film)")]
    public async Task Found_TheVersionInTheTitleStays(string title, string expected)
    {
        var (fileId, trackId, path) = await ImportKarmaPoliceAsync(title: title);
        new TagWriter(_rig.Library.Log.For<TagWriter>(), new Core.Platform.LocalFileSystem()).Write(path, new TagEdit { RecordingMbid = MusicBrainzAnswers.KarmaPoliceRecording, ReleaseMbid = MusicBrainzAnswers.OkComputerRelease });
        await _rig.Library.ScanAsync();

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
        Assert.That((_rig.TagsOf(PathOf(fileId)).Title, _rig.TagsOf(PathOf(fileId)).Album), Is.EqualTo((expected, "OK Computer")));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT r.title FROM track t JOIN recording r ON r.id = t.recording_id WHERE t.id = @t", ("@t", trackId))), Is.EqualTo(expected));
    }

    [Test]
    public async Task Found_KnownEdition_TakesIdentifiersAndTagsFromThatEditionWithoutASearch()
    {
        var (fileId, _, _) = await ImportKarmaPoliceAsync();
        await _rig.Store.SetKnownEditionAsync(fileId, MusicBrainzAnswers.OkComputerRelease);

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
        Assert.That(_rig.Network.Requests[0].Uri.AbsolutePath, Is.EqualTo("/ws/2/release/" + MusicBrainzAnswers.OkComputerRelease));
        Assert.That(_rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Does.Not.Contain("/ws/2/recording"));
        Assert.That(_rig.TagsOf(PathOf(fileId)).ReleaseMbid, Is.EqualTo(MusicBrainzAnswers.OkComputerRelease));
    }

    [Test]
    public void Found_ChoosesTheOfficialAlbumEditionOverACompilation()
    {
        var recording = MusicBrainzParserFor("recording-search-karma-police.json");

        var chosen = Identifier.ChooseRelease(recording.Releases, "OK Computer (Remastered)");

        Assert.That(chosen!.Id, Is.EqualTo(MusicBrainzAnswers.OkComputerRelease));
    }

    private static PocketMusic.Core.Metadata.MusicBrainz.MbRecording MusicBrainzParserFor(string fixture) =>
        PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzParser.ParseRecordingSearch(MusicBrainzAnswers.Read(fixture))[0];

    // Unavailable

    [Test]
    public async Task Unavailable_KeepsTheTagsWaitingAndIsRetriedWhenTheNetworkIsBack()
    {
        var (fileId, trackId, path) = await ImportKarmaPoliceAsync();
        var before = _rig.TagsOf(path).Digest();
        _rig.Network.Offline = true;

        await _rig.RunPortionAsync();

        var waiting = await _rig.Store.GetStatusAsync(trackId);
        Assert.That(waiting!.Outcome, Is.EqualTo(EnrichmentOutcome.Unavailable));
        Assert.That(_rig.TagsOf(path).Digest(), Is.EqualTo(before), "the tags are not changed");
        Assert.That(OutcomeOf(fileId), Is.EqualTo("unavailable"));

        // The network is back: the coordinator queues what could not reach the service.
        _rig.Network.Offline = false;
        await _rig.Coordinator.StartAsync();
        _rig.Connectivity.IsConnected = true;
        _rig.Connectivity.Raise();
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);
        await _rig.RunPortionAsync();

        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
    }

    [Test]
    public async Task Unavailable_IsNotNotFound_AndTheRestOfThePortionDoesNotWaitForTheServiceAgain()
    {
        var first = await _rig.ImportAsync("One", "Radiohead", "A", 2000);
        var second = await _rig.ImportAsync("Two", "Radiohead", "A", 2000);
        var rig = _rig;
        rig.Network.Offline = true;
        var tuning = new PocketMusic.Core.Metadata.MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], UnavailableBackoff = TimeSpan.FromMinutes(2) };
        var engine = new EnrichmentEngine(rig.Store, rig.Identifier, rig.Rewriter, rig.CoverPolicy, rig.Library.Writer,
            rig.Services, rig.Library.Tags, tuning, rig.Library.Time, rig.Library.Log.For<EnrichmentEngine>());

        await engine.EnrichAsync(first.FileId, default);
        await engine.EnrichAsync(second.FileId, default);

        Assert.That(OutcomeOf(first.FileId), Is.EqualTo("unavailable"));
        Assert.That(OutcomeOf(second.FileId), Is.EqualTo("unavailable"));
        Assert.That(_rig.Network.MusicBrainzCalls, Is.EqualTo(1), "the second file did not ask a service that did not answer");
    }

    // Not found

    [Test]
    public async Task NotFound_KeepsTheTags_IsNotSearchedAgainOnItsOwn_AndSearchAgainQueuesIt()
    {
        var (fileId, trackId, path) = await ImportKarmaPoliceAsync(title: "Нечто неизвестное");
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/recording", """{"recordings":[]}""");
        var before = _rig.TagsOf(path).Digest();

        await _rig.RunPortionAsync();

        Assert.That((await _rig.Store.GetStatusAsync(trackId))!.Outcome, Is.EqualTo(EnrichmentOutcome.NotFound));
        Assert.That(_rig.TagsOf(path).Digest(), Is.EqualTo(before));
        var asked = _rig.Network.MusicBrainzCalls;

        _rig.Batches.ResetCursor(EnrichmentWork.WorkName);
        await _rig.RunPortionAsync();
        await _rig.Coordinator.StartAsync();
        Assert.That(_rig.Network.MusicBrainzCalls, Is.EqualTo(asked), "no automatic search again");
        Assert.That(await _rig.Store.HasPendingAsync(), Is.False);

        await _rig.Coordinator.SearchAgainAsync(trackId);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("pending"));
        Assert.That(_rig.Scheduler.Scheduled, Does.Contain(EnrichmentWork.WorkName));
        await _rig.RunPortionAsync();
        Assert.That(_rig.Network.MusicBrainzCalls, Is.GreaterThan(asked));
    }

    // Needs review

    private async Task<(long FileId, long TrackId, string Path)> ImportAmbiguousAsync()
    {
        var imported = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer", 1997);
        var length = _rig.DurationOf(imported.Path);
        _rig.Network.WithKarmaPolice(length);
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/recording" && u.Query.Contains("query=", StringComparison.Ordinal), SearchJson(
            (MusicBrainzAnswers.KarmaPoliceRecording, length, null, MusicBrainzAnswers.OkComputerRelease, "OK Computer", "1997-05-21"),
            ("5c1d0b7e-6a2f-4b9d-8e3a-7b4c9d2f1a06", length + 400, "radio edit", "8d2e9a41-5b7c-4d3e-9f1a-2c6b8e0d4a07", "Singles", "1996-08-26")));
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/recording/5c1d0b7e-6a2f-4b9d-8e3a-7b4c9d2f1a06", """
            {"id":"5c1d0b7e-6a2f-4b9d-8e3a-7b4c9d2f1a06","title":"Karma Police","disambiguation":"radio edit",
             "artist-credit":[{"name":"Radiohead","artist":{"id":"a74b1b7f-71a5-4011-9441-d0b5e4122711","name":"Radiohead"}}],"releases":[]}
            """);
        return imported;
    }

    [Test]
    public async Task NeedsReview_CloseCandidates_LeaveTheTagsAndOfferBoth()
    {
        var (fileId, trackId, path) = await ImportAmbiguousAsync();
        var before = _rig.TagsOf(path).Digest();

        await _rig.RunPortionAsync();

        var status = (await _rig.Store.GetStatusAsync(trackId))!;
        Assert.Multiple(() =>
        {
            Assert.That(status.Outcome, Is.EqualTo(EnrichmentOutcome.NeedsReview));
            Assert.That(status.Candidates, Has.Count.EqualTo(2));
            Assert.That(status.Candidates[0].RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
            Assert.That(status.Candidates[1].Version, Is.EqualTo("radio edit"));
            Assert.That(status.Candidates[0].Label, Does.Contain("Radiohead").And.Contain("OK Computer (1997)"));
            Assert.That(_rig.TagsOf(path).Digest(), Is.EqualTo(before), "the tags are not changed");
            Assert.That(OutcomeOf(fileId), Is.EqualTo("needs_review"));
        });
    }

    [Test]
    public async Task NeedsReview_MbidThatContradictsTheTags_IsOfferedForReview()
    {
        var imported = await _rig.ImportAsync("Karma Police", "Some Other Band", "Other", 2001);
        new TagWriter(_rig.Library.Log.For<TagWriter>(), new Core.Platform.LocalFileSystem()).Write(imported.Path, new TagEdit { RecordingMbid = MusicBrainzAnswers.KarmaPoliceRecording });
        await _rig.Library.ScanAsync();
        _rig.Network.WithKarmaPolice(_rig.DurationOf(imported.Path));
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/recording" && u.Query.Contains("query=", StringComparison.Ordinal), """{"recordings":[]}""");
        var before = _rig.TagsOf(imported.Path).Digest();

        await _rig.Engine.EnrichAsync(imported.FileId, default);

        var status = (await _rig.Store.GetStatusAsync(imported.TrackId))!;
        Assert.That(status.Outcome, Is.EqualTo(EnrichmentOutcome.NeedsReview));
        Assert.That(status.Candidates.Select(c => c.RecordingMbid), Is.EqualTo(new[] { MusicBrainzAnswers.KarmaPoliceRecording }));
        Assert.That(_rig.TagsOf(imported.Path).Digest(), Is.EqualTo(before));
    }

    [Test]
    public async Task NeedsReview_ChoosingACandidateAppliesItAndTheStateBecomesFound()
    {
        var (fileId, trackId, _) = await ImportAmbiguousAsync();
        await _rig.RunPortionAsync();

        var offered = (await _rig.Store.GetStatusAsync(trackId))!.Candidates[0];
        var chosen = await _rig.Coordinator.ChooseAsync(trackId, offered);

        Assert.That(chosen, Is.True);
        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
        var tags = _rig.TagsOf(PathOf(fileId));
        Assert.That(tags.RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
        Assert.That(tags.Album, Is.EqualTo("OK Computer"));
    }

    [Test]
    public async Task NeedsReview_TheFileChangesWhileTheChosenEditionIsAskedAbout_TheChoiceIsNotCalledApplied()
    {
        var (fileId, trackId, path) = await ImportAmbiguousAsync();
        await _rig.RunPortionAsync();
        var offered = (await _rig.Store.GetStatusAsync(trackId))!.Candidates[0];
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM metadata_cache WHERE key LIKE 'release%'"));
        _rig.Network.Route(FakeWeb.Path("/ws/2/release/" + MusicBrainzAnswers.OkComputerRelease), _ =>
        {
            Library.AudioFiles.Tagged(path, "Another", "Somebody", "Else");
            return FakeWeb.JsonAnswer(MusicBrainzAnswers.Read("release-ok-computer.json"));
        });

        Assert.That(await _rig.Coordinator.ChooseAsync(trackId, offered), Is.False);

        Assert.That(_rig.TagsOf(path).Title, Is.EqualTo("Another"));
        Assert.That(OutcomeOf(fileId), Is.Not.EqualTo("found"));
    }

    [Test]
    public async Task NeedsReview_KeepAsIs_LeavesTheTagsAndStopsAutomaticSearch()
    {
        var (fileId, trackId, path) = await ImportAmbiguousAsync();
        await _rig.RunPortionAsync();
        var before = _rig.TagsOf(path).Digest();

        await _rig.Coordinator.KeepAsync(trackId);

        Assert.That((await _rig.Store.GetStatusAsync(trackId))!.Outcome, Is.EqualTo(EnrichmentOutcome.Kept));
        Assert.That(_rig.TagsOf(path).Digest(), Is.EqualTo(before));
        Assert.That(await _rig.Store.HasPendingAsync(), Is.False);
        _rig.Batches.ResetCursor(EnrichmentWork.WorkName);
        var asked = _rig.Network.MusicBrainzCalls;
        await _rig.RunPortionAsync();
        Assert.That(_rig.Network.MusicBrainzCalls, Is.EqualTo(asked));
        Assert.That(OutcomeOf(fileId), Is.EqualTo("kept"));
        Assert.That(_rig.Library.Count("SELECT count(*) FROM owner_edit"), Is.EqualTo(1), "the decision is kept apart from the work of this phone");
        Assert.That(await _rig.Store.RequeueFileAsync(fileId));
        Assert.That(_rig.Library.Count("SELECT count(*) FROM owner_edit"), Is.Zero);
    }

    [Test]
    public async Task Playback_OfATrackWithPendingEnrichment_AsksNothing()
    {
        var (fileId, trackId, _) = await ImportKarmaPoliceAsync();
        await _rig.Coordinator.StartAsync();
        _rig.Playing.Tracks.Add(trackId);

        // The player starts the track, pauses it and moves to another one.
        _rig.Playing.Release();
        await Task.Delay(100);
        await _rig.Rewriter.RunWaitingAsync(default);

        Assert.That(_rig.Network.Requests, Is.Empty);
        Assert.That(OutcomeOf(fileId), Is.EqualTo("pending"));
    }

    // Disabled

    [Test]
    public async Task Disabled_SendsNothing_AndSwitchingItOnQueuesTheTracksImportedMeanwhile()
    {
        var (fileId, trackId, _) = await ImportKarmaPoliceAsync();
        await _rig.Coordinator.StartAsync();
        _rig.Services.SetEnabled(OutboundProvider.MusicBrainz, false);

        await _rig.RunPortionAsync();

        // LRCLIB has its own switch: the lyrics step of the portion still runs.
        Assert.That(_rig.Network.Requests.Where(r => !r.IsLrclib), Is.Empty);
        Assert.That(OutcomeOf(fileId), Is.EqualTo("disabled"));
        Assert.That((await _rig.Store.GetStatusAsync(trackId))!.Outcome, Is.EqualTo(EnrichmentOutcome.Disabled));
        _rig.Scheduler.Clear();

        _rig.Services.SetEnabled(OutboundProvider.MusicBrainz, true);
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("pending"));
        await _rig.RunPortionAsync();
        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
    }

    [Test]
    public async Task Disabled_PendingTrackSaysSo_WithoutWaitingForAPortion()
    {
        var (_, trackId, _) = await ImportKarmaPoliceAsync();
        _rig.Services.SetEnabled(OutboundProvider.MusicBrainz, false);

        Assert.That((await _rig.Coordinator.GetStatusAsync(trackId))!.Outcome, Is.EqualTo(EnrichmentOutcome.Disabled));
    }

    [Test]
    public async Task OutcomesMapToTheCoarseStateOfTheFile()
    {
        var (fileId, _, _) = await ImportKarmaPoliceAsync();

        await _rig.Store.SetOutcomeAsync(fileId, EnrichmentOutcome.NotFound);
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT enrichment_state FROM file WHERE id = @f", ("@f", fileId))), Is.EqualTo("failed"));
        await _rig.Store.SetOutcomeAsync(fileId, EnrichmentOutcome.NeedsReview);
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT enrichment_state FROM file WHERE id = @f", ("@f", fileId))), Is.EqualTo("partial"));
        await _rig.Store.SetOutcomeAsync(fileId, EnrichmentOutcome.Found);
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT enrichment_state FROM file WHERE id = @f", ("@f", fileId))), Is.EqualTo("done"));
        await _rig.Store.SetOutcomeAsync(fileId, EnrichmentOutcome.Unavailable);
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT enrichment_state FROM file WHERE id = @f", ("@f", fileId))), Is.EqualTo("pending"));
    }

    // The portions

    [Test]
    public async Task Portion_AlbumOfTwelveTracks_IsEnrichedInOnePortionInTheBackground()
    {
        await _rig.Coordinator.StartAsync();
        for (var i = 1; i <= 12; i++)
        {
            await _rig.ImportAsync("Track " + i, "Radiohead", "OK Computer", 1997, trackNo: i);
        }

        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);
        Assert.That(_rig.Network.Requests, Is.Empty, "importing asks nothing itself");
        Assert.That(_rig.Scheduler.Scheduled.Distinct(), Is.EqualTo(new[] { EnrichmentWork.WorkName }));

        var outcome = await _rig.RunPortionAsync();

        Assert.That(outcome, Is.EqualTo(PocketMusic.Core.Acquisition.MaintenanceOutcome.Done));
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM enrichment_item WHERE outcome <> 'pending'"), Is.EqualTo(12));
    }

    [Test]
    public async Task Portion_OnlyDownloadsSharesAndInboxFilesAreEnriched()
    {
        await _rig.ImportAsync("Download", "A", source: ProvenanceSource.Download, subfolder: "d");
        await _rig.ImportAsync("Share", "A", source: ProvenanceSource.Share, subfolder: "s");
        await _rig.ImportAsync("Inbox", "A", source: ProvenanceSource.Inbox, subfolder: "i");
        await _rig.ImportAsync("Scanned", "A", source: ProvenanceSource.LocalScan, subfolder: "l");
        await _rig.ImportAsync("Picked", "A", source: ProvenanceSource.Picker, subfolder: "p");

        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(5));
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM enrichment_item"), Is.EqualTo(3));
    }

    [Test]
    public async Task Portion_CollectionScannedBeforeTheUpdate_IsQueuedForItsLyricsOnly()
    {
        for (var i = 0; i < 40; i++)
        {
            AudioFilesTagged(i);
        }

        await _rig.Library.ScanAsync();
        await _rig.Coordinator.StartAsync();

        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(40));
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM enrichment_item"), Is.Zero);
        Assert.That(await _rig.Work.NextAsync(null, 50, default), Has.Count.EqualTo(40));
        await _rig.RunPortionAsync();
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(80), "the lookup and the search of every track");
        Assert.That(_rig.Network.Requests, Has.Count.EqualTo(80), "nothing else is asked");
        Assert.That(await _rig.Store.HasPendingAsync(), Is.False);
    }

    private void AudioFilesTagged(int i) =>
        Library.AudioFiles.Tagged(_rig.Library.Lib("Old " + i, "Old " + i + ".mp3"), "Old " + i, "Artist " + i, "Album");

    [Test]
    public async Task Portion_AfterTheUpdate_AFileOfTheCollectionKeepsItsOwnState_WhenAMigrationRunsAgain()
    {
        AudioFilesTagged(1);
        await _rig.Library.ScanAsync();
        await _rig.ImportAsync("New one", "A", source: ProvenanceSource.Download, subfolder: "n");

        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM enrichment_item"), Is.EqualTo(1));
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM file WHERE enrichment_state = 'pending'"), Is.GreaterThanOrEqualTo(1));
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.That(condition(), Is.True, "the awaited change did not happen");
    }

    [Test]
    public async Task APauseStoredUnderAClockThatRanAhead_DoesNotHoldTheWork()
    {
        await _rig.Store.SetRetryAfterAsync(_rig.Library.Time.GetUtcNow().AddMinutes(2));
        Assert.That(await _rig.Store.GetRetryAfterAsync(), Is.EqualTo(_rig.Library.Time.GetUtcNow().AddMinutes(2)));

        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE metadata_cache SET payload = payload + 86400000 * 365, fetched_at = fetched_at + 86400000 * 365"));

        Assert.That(await _rig.Store.GetRetryAfterAsync(), Is.EqualTo(DateTimeOffset.MinValue));
    }

    [Test]
    public async Task AStepOfAFileThatWasTried_DoesNotTakeThePlaceOfAFreshOne()
    {
        var (first, _, _) = await ImportKarmaPoliceAsync();
        var (second, _, _) = await _rig.ImportAsync("Lucky", "Radiohead", "OK Computer", 1997);
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE enrichment_item SET outcome = CASE WHEN file_id = @f THEN 'pending' ELSE 'found' END, attempts = CASE WHEN file_id = @f THEN 1 ELSE 0 END", ("@f", first));
            c.Execute("DELETE FROM enrichment_step");
            c.Execute("INSERT INTO enrichment_step (file_id, lyrics_step, credits_step, created_at, updated_at) VALUES (@a, 'pending', 'done', 0, 0), (@b, 'pending', 'done', 0, 0)", ("@a", first), ("@b", second));
        });

        Assert.That(await _rig.Store.NextPendingAsync(1), Is.EqualTo(new[] { second }));
        Assert.That(await _rig.Store.NextPendingAsync(2), Is.EqualTo(new[] { second, first }));
    }

    [Test]
    public async Task WhatAFileIs_GoesBeforeTheWordsOfOthers()
    {
        var (first, _, _) = await ImportKarmaPoliceAsync();
        var (second, _, _) = await _rig.ImportAsync("Lucky", "Radiohead", "OK Computer", 1997);
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE enrichment_item SET outcome = CASE WHEN file_id = @f THEN 'found' ELSE 'pending' END, attempts = 0", ("@f", first));
            c.Execute("DELETE FROM enrichment_step");
            c.Execute("INSERT INTO enrichment_step (file_id, lyrics_step, credits_step, created_at, updated_at) VALUES (@a, 'pending', 'done', 0, 0), (@b, 'pending', 'done', 0, 0)", ("@a", first), ("@b", second));
        });

        Assert.That(await _rig.Store.NextPendingAsync(1), Is.EqualTo(new[] { second }));
        Assert.That(await _rig.Store.NextPendingAsync(2), Is.EqualTo(new[] { second, first }));
    }

    [Test]
    public async Task AFileTheServiceDidNotAnswerAbout_GoesAfterTheOnesItWasNotAskedAbout()
    {
        var (first, _, _) = await ImportKarmaPoliceAsync();
        var (second, _, _) = await _rig.ImportAsync("Lucky", "Radiohead", "OK Computer", 1997);
        await _rig.Store.SetOutcomeAsync(first, EnrichmentOutcome.Unavailable);
        await _rig.Store.PutOffAsync(second);
        Assert.That(OutcomeOf(second), Is.EqualTo("unavailable"));

        await _rig.Store.RequeueAsync(EnrichmentOutcome.Unavailable);

        Assert.That(await _rig.Store.NextPendingAsync(10), Is.EqualTo(new[] { second, first }));
        Assert.That(await _rig.Store.NextPendingAsync(1), Is.EqualTo(new[] { second }));
    }
}
