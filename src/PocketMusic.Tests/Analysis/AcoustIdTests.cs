using PocketMusic.Core.Acquisition;
using PocketMusic.Tests.Acquisition;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.AcoustId;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Analysis;

public sealed class AcoustIdTests
{
    internal const string Recording = "d5d9c2c0-637a-4055-a07e-b6704fe9b51b";
    private TempLibrary _library = null!;
    private AcoustIdAccount _account = null!;
    private AcoustIdWork _work = null!;
    private ExternalServices _services = null!;
    private AnalysisStore _analysis = null!;
    private SecretStore _secrets = null!;
    private readonly StubLookup _lookup = new();
    private PlaybackInUse _playing = null!;
    private CoordinatorPlayback _playback = null!;

    private sealed class StubLookup : IAcoustIdLookup
    {
        internal readonly List<string?> Keys = [];
        internal Queue<LookupResult> Responses { get; } = new();
        internal LookupResult Answer = new("confirmed", Recording);
        internal readonly List<OutboundIntent?> Intents = [];
        internal Func<Task>? Asked { get; set; }
        public async Task<LookupResult> LookupAsync(string fingerprint, long durationMs, string? userKey, CancellationToken token, OutboundIntent? intent = null)
        {
            Keys.Add(userKey);
            Intents.Add(intent);
            if (Asked is not null) await Asked();
            return Responses.TryDequeue(out var result) ? result : Answer;
        }
    }

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _services = new(new MemorySettings());
        _secrets = new(Path.Combine(_library.Root, "secrets.bin"), new FakeDeviceKeyWrapper(), NullLogger<SecretStore>.Instance);
        _account = new(_library.Writer, _secrets, new("fixture-app"));
        _playback = new(1);
        _playing = new(_playback);
        _work = new(_library.Writer, _lookup, _account, _services, _playing, _library.Time, _library.Events);
        _analysis = new(_library.Writer, _library.Time, _library.Events);
        _lookup.Keys.Clear();
        _lookup.Intents.Clear();
        _lookup.Asked = null;
        _lookup.Responses.Clear();
        _lookup.Answer = new("confirmed", Recording);
    }

    [TearDown]
    public async Task TearDown()
    {
        _playing.Dispose();
        await _library.DisposeAsync();
    }

    private async Task<long> Add(int index, string? tagged = null, string? target = null, string? fingerprint = "AQAA")
    {
        var item = await _library.IndexAsync(_library.Lib(index + ".mp3"),
            new TagSnapshot { Title = "Track " + index, Artists = ["Artist"], RecordingMbid = tagged });
        await _analysis.RecognizeAsync(item.FileId);
        await _analysis.CompleteAsync(item.FileId, 0, AnalysisWorkTests.Measure(fingerprint: fingerprint), "done", default);
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_analysis SET target_mbid=@target WHERE file_id=@id", ("@id", item.FileId), ("@target", target)));
        return item.FileId;
    }

    private string? State(long id) => _library.Read(c => c.Scalar<string>("SELECT acoustid_state FROM file_analysis WHERE file_id=@id", ("@id", id)));

    private AnalysisJobQueue Jobs(AnalysisWorkTests.Device device, AnalysisWorkTests.Decoder decoder)
    {
        var analysis = new AnalysisWork(_analysis, decoder, device, device.Power.Calm, _library.Time, NullLogger<AnalysisWork>.Instance);
        return new(analysis, _analysis, _work, device);
    }

    [Test]
    public async Task StoredFingerprintIsScheduledAndVerifiedWithNoFolderOrStartupRecovery()
    {
        var id = await Add(1, target: Recording);
        var decoder = new AnalysisWorkTests.Decoder();
        var jobs = Jobs(new() { CanRead = false }, decoder);
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _library.IndexAsync(_library.Lib("pending.mp3"), new TagSnapshot { Title = "Pending scan" });

        Assert.That(await jobs.NextDueAsync(AnalysisJobQueue.Collection), Is.Null);
        Assert.That(await jobs.NextDueAsync(AnalysisJobQueue.Lookup), Is.Not.Null);
        await jobs.RunAsync(AnalysisJobQueue.Lookup, _library.Writer.Ready, recovery.Task, default, default)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(State(id), Is.EqualTo(VerificationState.Confirmed));
        Assert.That(_lookup.Keys, Has.Count.EqualTo(1));
        Assert.That(decoder.Calls, Is.Empty);
        Assert.That(await jobs.NextDueAsync(AnalysisJobQueue.Lookup), Is.Null);
    }

    [Test]
    public async Task AFileTheTidyPassWaitsForLeavesTheNamesToIt()
    {
        var waiting = await Add(1);
        var other = await Add(2);
        await _library.Writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM enrichment_item");
            c.Execute("INSERT INTO tidy_name (file_id, state, created_at, updated_at) VALUES (@id, 'waiting', 0, 0)", ("@id", waiting));
        });

        await _work.RunAsync(default);

        Assert.Multiple(() =>
        {
            Assert.That(State(waiting), Is.EqualTo(VerificationState.Confirmed));
            Assert.That(State(other), Is.EqualTo(VerificationState.Confirmed));
            Assert.That(_library.Read(c => c.Query("SELECT file_id FROM enrichment_item", r => r.GetInt64(0))), Is.EqualTo(new[] { other }));
        });
    }

    private async Task<long> AddForTidyAsync(int index)
    {
        var id = await Add(index);
        await _library.Writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM enrichment_item");
            c.Execute("INSERT INTO tidy_name (file_id, state, created_at, updated_at) VALUES (@id, 'waiting', 0, 0)", ("@id", id));
            AnalysisStore.Authorize(c, id, tidy: true);
        });
        return id;
    }

    [Test]
    public async Task AFingerprintTheTidyPassAsksAboutGoesOnlyWhileThatPassMayWork()
    {
        var id = await AddForTidyAsync(1);

        Assert.That(await _work.NextDueAsync(), Is.Null, "the job of the lookups runs on any network");
        await _work.RunAsync(default);
        Assert.That(await _work.RunTidyAsync(() => false, default), Is.Zero);
        Assert.That(_lookup.Keys, Is.Empty);

        _services.SetEnabled(OutboundProvider.AcoustID, false);
        Assert.That(await _work.RunTidyAsync(() => true, default), Is.Zero);
        _services.SetEnabled(OutboundProvider.AcoustID, true);
        Assert.That(_lookup.Keys, Is.Empty);

        Assert.That(await _work.RunTidyAsync(() => true, default), Is.EqualTo(1));
        Assert.That(State(id), Is.EqualTo(VerificationState.Confirmed));
        Assert.That(_lookup.Intents.Single(), Is.Not.Null.And.Property(nameof(OutboundIntent.WifiOnly)).True.And.Property(nameof(OutboundIntent.Automatic)).True);
    }

    [Test]
    public async Task ATidyLookupStopsAtTheNextFileWhenItsMomentIsOver()
    {
        await AddForTidyAsync(1);
        await AddForTidyAsync(2);

        Assert.That(await _work.RunTidyAsync(() => _lookup.Keys.Count == 0, default), Is.EqualTo(1));
        Assert.That(_lookup.Keys, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task WhatTheOwnerAsksAboutDoesNotWaitForTheTidyPass()
    {
        var id = await AddForTidyAsync(1);
        await _analysis.RecognizeAsync(id);

        await _work.RunAsync(default);

        Assert.That(State(id), Is.EqualTo(VerificationState.Confirmed));
    }

    [TestCase(false, false)]
    [TestCase(true, true)]
    public async Task ATidyFingerprintLeavesOnlyOverWifi(bool wifi, bool sent)
    {
        var id = await AddForTidyAsync(1);
        var journal = new OutboundJournal(_library.Writer, _library.Time);
        var requests = 0;
        var factory = new OutboundHttpClientFactory(new OutboundBoundary(journal, _services, () => wifi, _library.Log.For<OutboundBoundary>()));
        using var client = new AcoustIdClient(factory.CreateClient(new CountingTransport(() => requests++)), new("app"));
        var work = new AcoustIdWork(_library.Writer, client, _account, _services, _playing, _library.Time, _library.Events);

        await work.RunTidyAsync(() => true, default);

        Assert.That(requests, Is.EqualTo(sent ? 1 : 0));
        Assert.That(_library.Read(c => c.Scalar<long>("SELECT attempts FROM file_analysis WHERE file_id = @id", ("@id", id))), Is.EqualTo(sent ? 1 : 0), "no try is lost");
    }

    private sealed class CountingTransport(Action sent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"ok\",\"results\":[]}") });
        }
    }

    [TestCase("keep")]
    [TestCase("edit")]
    public async Task AnAnswerAfterTheOwnerDecidedBringsNoOtherNames(string decision)
    {
        var id = await AddForTidyAsync(1);
        _lookup.Asked = () => _library.Writer.ExecuteAsync(c => c.Execute(decision == "keep"
            ? "UPDATE tidy_name SET state = 'kept' WHERE file_id = @id"
            : "DELETE FROM tidy_name; INSERT INTO owner_edit (file_id, revision, updated_at) VALUES (@id, 1, 0)", ("@id", id)));

        await _work.RunTidyAsync(() => true, default);

        Assert.That(State(id), Is.EqualTo(VerificationState.Confirmed));
        Assert.That(_library.Count("SELECT count(*) FROM enrichment_item"), Is.Zero);
    }

    private const string SwitchedOff = """
        UPDATE file_analysis SET lookup_requested = 0, lookup_tidy = 0 WHERE lookup_tidy = 1;
        DELETE FROM tidy_name WHERE state = 'waiting';
        """;

    [Test]
    public async Task AnAnswerAfterTheTidyPassWasSwitchedOffChangesNothing()
    {
        var id = await AddForTidyAsync(1);
        _lookup.Asked = () => _library.Writer.ExecuteAsync(c => c.Execute(SwitchedOff));

        await _work.RunTidyAsync(() => true, default);

        Assert.That(State(id), Is.EqualTo(VerificationState.None));
        Assert.That(_library.Count("SELECT count(*) FROM enrichment_item"), Is.Zero, "the ordinary enrichment did not ask for it");
        Assert.That(_library.Count("SELECT count(*) FROM recording WHERE mbid IS NOT NULL"), Is.Zero);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AnAnswerBelongsToWhoeverAskedLast(bool owner)
    {
        var id = await AddForTidyAsync(1);
        _lookup.Asked = () => _library.Writer.ExecuteAsync(c =>
        {
            // The record of the pass is gone; either the owner asked for the file meanwhile, or it is still the question of the pass.
            c.Execute("DELETE FROM tidy_name");
            if (owner)
            {
                c.Execute(SwitchedOff);
                c.Execute("UPDATE file_analysis SET lookup_requested = 1 WHERE file_id = @id", ("@id", id));
            }
        });

        await _work.RunTidyAsync(() => true, default);

        Assert.That(State(id), Is.EqualTo(VerificationState.Confirmed));
        Assert.That(_library.Count("SELECT count(*) FROM enrichment_item WHERE outcome = 'pending'"), Is.EqualTo(owner ? 1 : 0));
    }

    [TestCase(AnalysisJobQueue.Imports)]
    [TestCase(AnalysisJobQueue.Collection)]
    public async Task ColdDecodeWaitsForRecoveryAndCanBeStoppedWhileWaiting(int job)
    {
        var file = await _library.IndexAsync(_library.Lib("pending.mp3"), new TagSnapshot { Title = "Pending decode" });
        if (job == AnalysisJobQueue.Imports) await _analysis.CheckAgainAsync(file.FileId);
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decoder = new AnalysisWorkTests.Decoder { Measure = _ =>
        {
            Assert.That(recovery.Task.IsCompletedSuccessfully, Is.True);
            return AnalysisWorkTests.Measure();
        } };
        var device = new AnalysisWorkTests.Device { Charging = true };
        var jobs = Jobs(device, decoder);
        Assert.That(await jobs.NextDueAsync(job), Is.Null);
        await jobs.RunAsync(job, _library.Writer.Ready, recovery.Task, default, default).WaitAsync(TimeSpan.FromSeconds(5));

        device.CanRead = true;
        Assert.That(await jobs.NextDueAsync(job), Is.Not.Null);
        using var stop = new CancellationTokenSource();
        var interrupted = jobs.RunAsync(job, _library.Writer.Ready, recovery.Task, stop.Token, default);
        await stop.CancelAsync();
        Assert.CatchAsync<OperationCanceledException>(async () => await interrupted.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.That(decoder.Calls, Is.Empty);
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE state='pending' AND decode_attempts=0"), Is.EqualTo(1));

        var resumed = jobs.RunAsync(job, _library.Writer.Ready, recovery.Task, default, default);
        recovery.SetResult();
        await resumed.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(decoder.Calls, Has.Count.EqualTo(1));
        Assert.That(await _analysis.ProgressAsync(), Is.EqualTo((1L, 1L)));
    }

    [TestCase("single", 225000, "confirmed")]
    [TestCase("single", 224999, "unrecognized")]
    [TestCase("tie", 225000, "unrecognized")]
    [TestCase("weak", 225000, "unrecognized")]
    [TestCase("empty", 225000, "unrecognized")]
    [TestCase("required", 225000, "key_required")]
    [TestCase("rejected", 225000, "key_required")]
    public void RecordedAnswers(string fixture, long duration, string expected)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "analysis", "acoustid.json")));
        var answer = AcoustIdClient.Parse(doc.RootElement.GetProperty(fixture).GetRawText(), duration);
        Assert.That(answer.State, Is.EqualTo(expected));
        Assert.That(answer.RejectedKey, Is.EqualTo(fixture == "rejected"));
    }

    [Test]
    public async Task ReplacementCandidatesNeverReachAcoustIdEvenWithAnOwnerKey()
    {
        _services.SetEnabled(OutboundProvider.AcoustID, true);
        await _account.SaveAsync("owner-key");
        var candidate = await Add(1);
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file_analysis SET local_replacement=1 WHERE file_id=@id
            """, ("@id", candidate)));
        await _analysis.RecognizeAsync(candidate);
        await _work.RunAsync(default);
        Assert.That(_lookup.Keys, Is.Empty);

        var ordinary = await Add(2);
        await _work.RunAsync(default);
        Assert.That(_lookup.Keys, Is.EqualTo(new[] { "owner-key" }));
        Assert.That(State(ordinary), Is.EqualTo("confirmed"));
        Assert.That(State(candidate), Is.EqualTo("none"));
    }

    [Test]
    public async Task ConfirmedTargetUnknownFileAndConflictsPreserveTheirSeparateIdentities()
    {
        const string other = "06e0dea5-2521-4796-977c-d588501c658c";
        var confirmed = await Add(1, target: Recording);
        var unknown = await Add(2);
        var tagged = await Add(3, tagged: other);
        var wrong = await Add(4, target: other);
        await _work.RunAsync(default);
        Assert.That(new[] { State(confirmed), State(unknown), State(tagged), State(wrong) },
            Is.EqualTo(new[] { "confirmed", "confirmed", "other_recording", "other_recording" }));
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE identity_by_fingerprint=1"), Is.EqualTo(2));
        Assert.That(_library.Read(c => c.Scalar<string>("SELECT mbid FROM recording WHERE title='Track 3'")), Is.EqualTo(other));
        Assert.That(_library.Count("SELECT count(*) FROM enrichment_item WHERE outcome='pending'"), Is.EqualTo(2));
        Assert.That(_library.Count("SELECT count(*) FROM enrichment_item e JOIN file f ON f.id=e.file_id WHERE e.outcome='pending' AND f.enrichment_state='pending'"), Is.EqualTo(2));
        Assert.That(_library.Count("SELECT count(*) FROM enrichment_item WHERE write_state IS NOT NULL"), Is.Zero);
        Assert.That(_library.Count("SELECT count(*) FROM track"), Is.EqualTo(4));
    }

    [Test]
    public async Task DiscographyTrackKeepsItsVerificationTargetInBothJobViews()
    {
        await using var harness = await DownloadHarness.CreateAsync();
        var track = new Core.Acquisition.Discography.DiscographyTrack(1, 1, 1, "Recording", 225000, Recording);
        var item = DownloadHarness.Item("target", "Recording") with { Discography = new(Position: 1, Track: track) };
        var (id, _) = await harness.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, item));
        var job = await harness.JobAsync(id);
        var overview = (await harness.Store.GetOverviewAsync()).Single();
        Assert.That(job.Discography?.TrackDetails, Is.EqualTo(track));
        Assert.That(overview.Discography?.Position, Is.EqualTo(1));
        Assert.That(overview.OtherRecording, Is.False);
        Assert.That(harness.Library.Read(c => c.Scalar<string>("SELECT target_recording_mbid FROM download_job WHERE id=@id",
            ("@id", id))), Is.EqualTo(Recording));
    }

    [Test]
    public async Task PublishedDownloadVerifiesItsRequestedRecordingAndDuplicateKeepsTheResult()
    {
        await using var harness = await DownloadHarness.CreateAsync();
        var library = harness.Library;
        var item = DownloadHarness.Item("target", "Recording") with { TargetRecordingMbid = Recording };
        var (job, _) = await harness.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, item));
        Assert.That(library.Read(c => c.Scalar<string>("SELECT target_recording_mbid FROM download_job WHERE id=@id", ("@id", job))), Is.EqualTo(Recording));
        await harness.RunAsync();

        var published = await harness.JobAsync(job);
        Assert.That(published.State, Is.EqualTo(DownloadState.Imported));
        var file = library.Read(c => c.Query("""
            SELECT a.file_id,a.target_mbid,a.lookup_requested FROM publish_job p JOIN file_analysis a ON a.file_id=p.file_id
            WHERE p.id=@id
            """, r => (Id: r.GetInt64(0), Target: r.GetStringOrNull(1), Requested: r.GetBoolean(2)), ("@id", published.PublishJobId)).Single());
        Assert.That((file.Target, file.Requested), Is.EqualTo((Recording, true)));

        var analysis = new AnalysisStore(library.Writer, library.Time, library.Events);
        await analysis.CompleteAsync(file.Id, 0, AnalysisWorkTests.Measure(), AnalysisState.Done, default);
        _lookup.Answer = new(VerificationState.Confirmed, "06e0dea5-2521-4796-977c-d588501c658c");
        var account = new AcoustIdAccount(library.Writer, _secrets, new("application"));
        await new AcoustIdWork(library.Writer, _lookup, account, _services, _playing, library.Time, library.Events).RunAsync(default);
        Assert.That((await harness.JobAsync(job)).OtherRecording, Is.True);

        var duplicate = DownloadHarness.Item("duplicate", "Recording") with { TargetRecordingMbid = _lookup.Answer.Recording };
        var (second, _) = await harness.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, duplicate));
        await harness.Store.ApplyAsync(second, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = published.TrackId });
        Assert.That((await harness.JobAsync(job)).OtherRecording, Is.True);
        Assert.That(library.Read(c => c.Scalar<string>("SELECT target_mbid FROM file_analysis WHERE file_id=@id", ("@id", file.Id))), Is.EqualTo(Recording));
    }

    [Test]
    public async Task ExpectedRecordingResolvesATieWhileAnUnknownTrackKeepsItsTags()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "analysis", "acoustid.json")));
        _lookup.Answer = AcoustIdClient.Parse(json.RootElement.GetProperty("tie").GetRawText(), 225000);
        var target = await Add(1, target: Recording);
        var tagged = await Add(2, tagged: Recording);
        var unknown = await Add(3);
        await _work.RunAsync(default);
        Assert.That(new[] { State(target), State(tagged), State(unknown) }, Is.EqualTo(new[] { "confirmed", "confirmed", "unrecognized" }));
    }

    [Test]
    public async Task WeakTargetDoesNotHideAConfidentDifferentRecording()
    {
        var file = await Add(1, target: Recording);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "analysis", "acoustid.json")));
        _lookup.Answer = AcoustIdClient.Parse(json.RootElement.GetProperty("weak_target").GetRawText(), 225000);
        await _work.RunAsync(default);
        Assert.That(State(file), Is.EqualTo(VerificationState.OtherRecording));
    }

    [TestCase(3)]
    [TestCase(5)]
    [TestCase(999)]
    public async Task PermanentRequestErrorsOnlySettleTheOffendingFile(int code)
    {
        var bad = await Add(1);
        var good = await Add(2);
        _lookup.Responses.Enqueue(AcoustIdClient.Parse($$$"""{"error":{"code":{{{code}}}}}""", 225000));
        await _work.RunAsync(default);
        Assert.That(_library.Read(c => c.Scalar<string>("SELECT error_code FROM file_analysis WHERE file_id=@id", ("@id", bad))), Is.EqualTo("invalid_request"));
        Assert.That(State(good), Is.EqualTo("confirmed"));
        Assert.That(await _work.NextDueAsync(), Is.Null);
    }

    [Test]
    public void UnknownRecordingDurationRetainsTheScoredMatch()
    {
        var result = AcoustIdClient.Parse($$$"""{"status":"ok","results":[{"score":0.95,"recordings":[{"id":"{{{Recording}}}"}]}]}""", 225000);
        Assert.That(result.Recording, Is.EqualTo(Recording));
    }

    [Test]
    public async Task PlayingLegacyAndShortFilesAreExcludedUntilEligible()
    {
        var playing = await Add(1);
        var legacy = await Add(2);
        await Add(3, fingerprint: null);
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_analysis SET lookup_requested=0 WHERE file_id=@id", ("@id", legacy)));
        _playback.StartAlbum();
        await _work.RunAsync(default);
        Assert.That(_lookup.Keys, Is.Empty);
        await _playback.Pause();
        await _work.RunAsync(default);
        Assert.That(State(playing), Is.EqualTo("confirmed"));
        await _analysis.RecognizeAsync(legacy);
        await _work.RunAsync(default);
        Assert.That(_lookup.Keys.Count, Is.EqualTo(2));
    }

    [Test]
    public async Task SwitchesMissingAppKeyAndRejectedUserKeyStopWholeBatches()
    {
        var first = await Add(1);
        var second = await Add(2);
        _services.SetEnabled(OutboundProvider.AcoustID, false);
        await _work.RunAsync(default);
        Assert.That(State(second), Is.EqualTo("disabled"));
        _services.SetEnabled(OutboundProvider.AcoustID, true);
        var noKey = new AcoustIdAccount(_library.Writer, _secrets, new(null));
        await new AcoustIdWork(_library.Writer, _lookup, noKey, _services, _playing, _library.Time, _library.Events).RunAsync(default);
        Assert.That(State(second), Is.EqualTo("key_required"));
        Assert.That(_library.Read(c => c.Scalar<string>("SELECT error_code FROM file_analysis WHERE file_id=@id", ("@id", second))),
            Is.EqualTo(VerificationState.UnavailableInBuild));
        Assert.That(_lookup.Keys, Is.Empty);

        _lookup.Answer = new("key_required");
        await _work.RunAsync(default);
        await _work.RunAsync(default);
        Assert.That(_lookup.Keys, Has.Count.EqualTo(1));
        await _account.SaveAsync("first-owner-key");
        _lookup.Answer = new("key_required", RejectedKey: true);
        await _work.RunAsync(default);
        await _work.RunAsync(default);
        Assert.That((await _account.StatusAsync()).Block, Is.EqualTo("rejected"));
        await _account.SaveAsync("second-owner-key");
        _lookup.Answer = new("unrecognized");
        await _work.RunAsync(default);
        Assert.That(_lookup.Keys, Is.EqualTo(new string?[] { null, "first-owner-key", "second-owner-key", "second-owner-key" }));
        Assert.That(State(first), Is.EqualTo("unrecognized"));
    }

    [TestCase(4)]
    [TestCase(17)]
    public async Task OnlyAChangedBuildCredentialReleasesAnApplicationKeyRejection(int code)
    {
        var first = await Add(1);
        _lookup.Answer = AcoustIdClient.Parse($$$"""{"error":{"code":{{{code}}}}}""", 225000);
        await _work.RunAsync(default);
        Assert.That((await _account.StatusAsync()).Block, Is.EqualTo("application"));
        Assert.That(await _work.NextDueAsync(), Is.Null);
        var corrected = new AcoustIdAccount(_library.Writer, _secrets, new("updated-build-key"));
        Assert.That((await corrected.StatusAsync()).Block, Is.Null);
        var work = new AcoustIdWork(_library.Writer, _lookup, corrected, _services, _playing, _library.Time, _library.Events);
        _lookup.Answer = new(VerificationState.Confirmed, Recording);
        await work.RunAsync(default);
        Assert.That(State(first), Is.EqualTo(VerificationState.Confirmed));
    }

    [Test]
    public async Task DeferredOfflineWorkKeepsItsBackoffAcrossRestart()
    {
        long id = await Add(1);
        _lookup.Answer = new("deferred");
        await _work.RunAsync(default);
        Assert.That(State(id), Is.EqualTo("deferred"));
        var restarted = new AcoustIdWork(_library.Writer, _lookup, _account, _services, _playing, _library.Time, _library.Events);
        await restarted.RunAsync(default);
        Assert.That(_lookup.Keys, Has.Count.EqualTo(1));
        _library.Time.Advance(TimeSpan.FromMinutes(1));
        await restarted.RunAsync(default);
        Assert.That(await restarted.NextDueAsync(), Is.EqualTo(_library.Time.GetUtcNow().AddMinutes(2).ToUnixTimeMilliseconds()));
        Assert.That(AcoustIdWork.Backoff(12), Is.EqualTo(TimeSpan.FromHours(6)));
    }

    [Test]
    public async Task APauseSetUnderAClockThatRanAheadIsOver()
    {
        long id = await Add(1);
        _lookup.Responses.Enqueue(new("deferred"));
        await _work.RunAsync(default);
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE app_state SET value = value + 86400000 * 365 WHERE key = 'acoustid.retry';
            UPDATE file_analysis SET retry_at = retry_at + 86400000 * 365;
            """));

        Assert.That(await _work.NextDueAsync(), Is.LessThanOrEqualTo(_library.Time.GetUtcNow().ToUnixTimeMilliseconds()));
        await _work.RunAsync(default);

        Assert.That(State(id), Is.EqualTo(VerificationState.Confirmed));
    }

    private sealed class Answering(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    [TestCase(HttpStatusCode.OK, "<html>Sign in to the network</html>", "deferred")]
    [TestCase(HttpStatusCode.OK, """{"status":"ok","results":[{"sc""", "deferred")]
    [TestCase(HttpStatusCode.RequestUriTooLong, "<html>Too long</html>", "invalid_request")]
    [TestCase(HttpStatusCode.BadRequest, "", "invalid_request")]
    [TestCase(HttpStatusCode.OK, """{"status":"ok","results":7}""", "invalid_request")]
    public async Task APageInPlaceOfAnAnswerIsAskedAboutAgain(HttpStatusCode status, string body, string outcome)
    {
        using var client = new AcoustIdClient(new HttpClient(new Answering(status, body)), new("app"));
        Assert.That((await client.LookupAsync("AQAA", 225000, null, default)).State, Is.EqualTo(outcome));
    }

    private sealed class Transport(TimeProvider time, HttpStatusCode status) : HttpMessageHandler
    {
        internal readonly List<DateTimeOffset> Starts = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Starts.Add(time.GetUtcNow());
            Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo("/v2/lookup"));
            Assert.That(request.RequestUri.Query, Does.Contain("duration=225").And.Not.Contain("owner-key"));
            Assert.That(request.Headers.GetValues("Acoustid-User-Key"), Is.EqualTo(new[] { "owner-key" }));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("""{"status":"ok","results":[]}""") });
        }
    }

    [TestCase(HttpStatusCode.OK, "unrecognized")]
    [TestCase(HttpStatusCode.TooManyRequests, "deferred")]
    [TestCase(HttpStatusCode.ServiceUnavailable, "deferred")]
    [TestCase(HttpStatusCode.BadRequest, "invalid_request")]
    public async Task AuditedRequestsReachOnlyThePacedLookupEndpoint(HttpStatusCode status, string outcome)
    {
        var journal = new OutboundJournal(_library.Writer, _library.Time);
        var factory = new OutboundHttpClientFactory(new OutboundBoundary(journal, _services, () => true, _library.Log.For<OutboundBoundary>()));
        var transport = new Transport(_library.Time, status);
        using var client = new AcoustIdClient(factory.CreateClient(new HostRequestSpacing(transport, TimeSpan.FromMilliseconds(334), _library.Time, "api.acoustid.org")), new("app"));
        var tasks = Enumerable.Range(0, 4).Select(_ => client.LookupAsync("AQAA", 225000, "owner-key", default)).ToArray();
        var all = Task.WhenAll(tasks);
        for (int i = 0; i < 500 && !all.IsCompleted; i++) { _library.Time.Advance(TimeSpan.FromMilliseconds(30)); await Task.Delay(2); }
        Assert.That((await all.WaitAsync(TimeSpan.FromSeconds(5))).Select(x => x.State), Is.All.EqualTo(outcome));
        Assert.That(transport.Starts[3] - transport.Starts[0], Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(1)));
        Assert.That((await journal.ReadAsync()).Select(e => e.Operation), Is.All.EqualTo(OutboundOperation.AcoustIdLookup));
        Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.AcoustIdLookup, new("https://api.acoustid.org/v2/submit"), HttpMethod.Get, false), Is.Null);
    }

    [Test]
    public async Task BackupPartsAndDiagnosticsNeverExportTheOwnerKey()
    {
        const string key = "test-owner-secret-for-acoustid";
        await _account.SaveAsync(key);
        foreach (var part in new[] { TableClass.Open, TableClass.Private })
        {
            var path = Path.Combine(_library.Root, $"{part}.db");
            PartBuilder.BuildDatabase(_library.Database.Path, part, path);
            Assert.That(Encoding.UTF8.GetString(File.ReadAllBytes(path)), Does.Not.Contain(key));
        }
        var dir = Path.Combine(_library.Root, "diagnostics");
        using var logs = new FileLoggerProvider(dir, _library.Time, privacy: new DiagnosticPrivacy(_secrets.Redact, _library.Root));
        logs.CreateLogger("test").LogWarning("Credential {Value}", key);
        var export = await new DiagnosticsArchive(logs, dir).BuildAsync(new("1", 1, 20, "test", 34, "test", "test", [], null, null), false);
        using var zip = ZipFile.OpenRead(export);
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            Assert.That(await reader.ReadToEndAsync(), Does.Not.Contain(key));
        }
    }
}
