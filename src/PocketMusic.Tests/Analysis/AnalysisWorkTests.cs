using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Tests.Background;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Analysis;

public sealed class AnalysisWorkTests
{
    private TempLibrary _library = null!;
    private AnalysisStore _store = null!;
    private readonly Device _device = new();
    private readonly Decoder _decoder = new();
    private AnalysisWork NewWorker() => new(_store, _decoder, _device, _device.Power.Calm, _library.Time, NullLogger<AnalysisWork>.Instance);

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _store = new(_library.Writer, _library.Time, _library.Events);
        _device.Power.Phone.BatteryLevel = 20;
        _device.Power.Phone.IsSaving = _device.Power.Presence.IsVisible = false;
        _device.Power.Switches.OnBattery = true;
        _device.CanRead = true;
        _device.Charging = true;
        _device.Hot = _device.Playing = false;
        _decoder.Calls.Clear();
        _decoder.TransitionCalls.Clear();
        _decoder.Measure = _ => Measure();
    }

    [TearDown]
    public async Task TearDown() => await _library.DisposeAsync();

    internal sealed class Decoder : IAudioAnalyzer
    {
        internal readonly List<string> Calls = [];
        internal readonly List<string> TransitionCalls = [];

        public AudioMeasurements AnalyzeTransitions(string path, CancellationToken token)
        {
            TransitionCalls.Add(path);
            return Measure(path);
        }

        internal CancellationToken LastToken;
        internal Func<string, AudioMeasurements> Measure = null!;
        public AudioMeasurements Analyze(string path, CancellationToken token)
        {
            LastToken = token;
            Calls.Add(path);
            return Measure(path);
        }
    }

    internal sealed class Device : IAnalysisConditions
    {
        public bool CanRead { get; set; }
        internal PowerRig Power { get; } = new();

        internal bool Charging
        {
            get => Power.Phone.IsCharging;
            set => Power.Phone.IsCharging = value;
        }

        public bool Hot { get; set; }
        public bool Playing { get; set; }
    }

    internal static AudioMeasurements Measure(double lufs = -8, double peak = 1, string? fingerprint = "AQAA")
    {
        var bins = new uint[AnalysisTuning.HistogramBins];
        bins[(int)((lufs + 70) * 10)] = 100;
        return new(lufs, peak, 16000, fingerprint, 225000, bins);
    }

    private Task<IndexOutcome> Add(int index, string? album = null, bool imported = false, double? gain = null)
    {
        var facts = new FileFacts(_library.Lib(index + ".mp3"), 100, 1, SniffResult.Ok(ContainerKind.Mp3, "mp3"));
        var tags = new TagSnapshot { Title = "Song " + index, Artists = ["Artist"], Album = album, TrackNumber = index, RgTrackGain = gain };
        return _library.Indexer.IndexAsync(facts, tags, null, imported ? new Provenance(ProvenanceSource.Share) : Provenance.LocalScan);
    }

    [Test]
    public async Task AnalysisAndRecognitionNotifyTheirOwnObserversWithoutReloadingTheCatalogue()
    {
        var item = await Add(1);
        var notifications = new List<bool>();
        var catalogueChanges = 0;
        _library.Events.Changed += (_, _) => catalogueChanges++;
        _library.Events.AnalysisChanged += (tracks, measurements) =>
        {
            Assert.That(tracks, Does.Contain(item.TrackId));
            notifications.Add(measurements);
        };
        await _store.CompleteAsync(item.FileId, 0, Measure(), AnalysisState.Done, default);
        await _store.RecognizeAsync(item.FileId);
        await _store.CheckAgainAsync(item.FileId);
        await _store.CompleteAsync(item.FileId, 0, Measure(), AnalysisState.Done, default);
        Assert.That(notifications, Is.EqualTo(new[] { true, false, true }));
        Assert.That(catalogueChanges, Is.Zero);
    }

    [Test]
    public async Task EditionIsAggregatedOnlyWhenCompleteAndRecomputedWithoutDecoding()
    {
        for (var i = 1; i <= 12; i++) await Add(i, "Edition");
        var files = await _store.PendingAsync(false, 25);
        async Task Finish(int i) => await _store.CompleteAsync(files[i].Id, files[i].Generation, Measure(), "done", default);
        for (int i = 0; i < 7; i++) await Finish(i);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((7L, 12L)));
        double? Gain() => _library.Read(c => c.Scalar<double?>("SELECT rg_album_gain_calc FROM release"));
        Assert.That(Gain(), Is.Null);
        for (int i = 7; i < 12; i++) await Finish(i);
        Assert.That(Gain(), Is.EqualTo(-10).Within(0.1));
        var extra = await Add(13, "Edition");
        Assert.That(Gain(), Is.Null);
        await _store.CompleteAsync(extra.FileId, 0, Measure(-2, 1.12), "done", default);
        Assert.That(Gain(), Is.LessThan(-10.2));
        Assert.That(_library.Read(c => c.Scalar<double>("SELECT rg_album_peak_calc FROM release")), Is.EqualTo(1.12));
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state='trashed' WHERE id=@id", ("@id", extra.TrackId)));
        Assert.That(Gain(), Is.EqualTo(-10).Within(0.1));
        Assert.That(_decoder.Calls, Is.Empty);
    }

    [Test]
    public async Task PlaybackReadsTagsFirstAndSinglesUseOnlyTrackGain()
    {
        var tagged = await Add(1, gain: -4);
        var single = await Add(2);
        var catalogue = new LibraryPlaybackCatalogue(_library.Database, _library.Storage, _library.Scanner, new LocalFileSystem());
        long[] ids = [tagged.TrackId!.Value, single.TrackId!.Value];
        var previous = catalogue.GetTracks(ids);
        await NewWorker().RunAsync(false, default);
        var next = catalogue.GetTracks(ids);
        Assert.Multiple(() =>
        {
            Assert.That(previous[ids[1]].Gain!.TrackGain, Is.Null);
            Assert.That(next[ids[0]].Gain!.TrackGain, Is.EqualTo(-4));
            Assert.That(next[ids[1]].Gain!.TrackGain, Is.EqualTo(-10));
            Assert.That(next[ids[1]].Gain!.AlbumGain, Is.Null);
        });
    }

    [Test]
    public async Task WorkSurvivesInterruptionsAndSeparatesImportsFromCollection()
    {
        for (int i = 1; i <= 27; i++) await Add(i);
        await Add(28, imported: true);
        _device.Charging = false;
        await NewWorker().RunAsync(false, default);
        Assert.That(_decoder.Calls, Is.Empty);
        await NewWorker().RunAsync(true, default);
        Assert.That(_decoder.Calls.Count, Is.EqualTo(1));
        _device.Power.Phone.BatteryLevel = 80;
        await NewWorker().RunAsync(false, default);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((26L, 28L)));
        await NewWorker().RunAsync(false, default);
        await NewWorker().RunAsync(false, default);
        Assert.That(_decoder.Calls.Distinct().Count(), Is.EqualTo(28));
        Assert.That(_decoder.Calls.Count, Is.EqualTo(28));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CollectionGrantRequiredBeforeStartingADecode(bool imported)
    {
        await Add(1, imported: imported);
        var worker = NewWorker();
        _device.CanRead = false;
        await worker.RunAsync(imported, default);
        Assert.That(_decoder.Calls, Is.Empty);
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE state='pending' AND decode_attempts=0"), Is.EqualTo(1));
        _device.CanRead = true;
        await worker.RunAsync(imported, default);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((1L, 1L)));
    }

    [Test]
    public async Task LosingTheGrantDuringOpenLeavesTheFileReadyWhenAccessReturns()
    {
        await Add(1);
        _decoder.Measure = _ =>
        {
            _device.CanRead = false;
            throw new FileNotFoundException();
        };
        var worker = NewWorker();
        await worker.RunAsync(false, default);
        Assert.That(_library.Count("""
            SELECT count(*) FROM file_analysis WHERE state='pending' AND waiting_file=0 AND decode_after=0
                AND transient_failures=0 AND decode_attempts=0
            """), Is.EqualTo(1));
        _device.CanRead = true;
        _decoder.Measure = _ => Measure();
        await worker.RunAsync(false, default);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((1L, 1L)));
    }

    [TestCase("heat")]
    [TestCase("unplug")]
    [TestCase("level")]
    [TestCase("saver")]
    [TestCase("app")]
    public async Task ConditionsAreCheckedBetweenFiles(string interruption)
    {
        await Add(1);
        await Add(2);
        _decoder.Measure = _ =>
        {
            if (interruption == "heat") _device.Hot = true;
            if (interruption == "unplug") _device.Charging = false;
            if (interruption == "level") _device.Power.Phone.BatteryLevel = 30;
            if (interruption == "saver") _device.Power.Phone.IsSaving = true;
            if (interruption == "app") _device.Power.Presence.IsVisible = true;
            return Measure();
        };
        if (interruption is "level" or "saver" or "app") _device.Power.Unplug(50);
        var worker = NewWorker();
        var delay = await worker.RunAsync(false, default);
        Assert.That(_decoder.Calls.Count, Is.EqualTo(1));
        Assert.That(delay, Is.EqualTo(interruption == "heat" ? AnalysisWork.ThermalRetry : AnalysisWork.CalmRetry));
        Assert.That(await worker.RunAsync(false, default), Is.EqualTo(delay));
        Assert.That(_decoder.Calls, Has.Count.EqualTo(1));
        _device.Hot = _device.Playing = _device.Power.Presence.IsVisible = false;
        _device.Charging = true;
        await worker.RunAsync(false, default);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((2L, 2L)));
    }

    [Test]
    public async Task TheChargerTakenAwayDoesNotEndAPortionTheBatteryCanCarry()
    {
        for (var i = 1; i <= 3; i++) await Add(i);
        _device.Power.Phone.BatteryLevel = 50;
        _decoder.Measure = _ =>
        {
            _device.Charging = false;
            return Measure();
        };

        await NewWorker().RunAsync(false, default);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((3L, 3L)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task OnTheChargerTheCollectionWaitsForTheOwnerToo(bool music)
    {
        await Add(1);
        await Add(2, imported: true);
        if (music) _device.Power.Playing.Play(1);
        else _device.Power.Presence.IsVisible = true;

        Assert.That(await NewWorker().RunAsync(false, default), Is.EqualTo(AnalysisWork.CalmRetry));
        Assert.That(_decoder.Calls, Is.Empty);
        await NewWorker().RunAsync(true, default);
        Assert.That(_decoder.Calls, Has.Count.EqualTo(1), "what has just arrived does not wait");

        _device.Power.Playing.Pause();
        _device.Power.Presence.IsVisible = false;
        await NewWorker().RunAsync(false, default);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((2L, 2L)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PowerConstraintAllowsCurrentFileToFinishButNormalCancellationInterruptsIt(bool powerConstraint)
    {
        await Add(1);
        await Add(2);
        using var portion = new CancellationTokenSource();
        using var decode = new CancellationTokenSource();
        _decoder.Measure = _ =>
        {
            portion.Cancel();
            _decoder.LastToken.ThrowIfCancellationRequested();
            return Measure();
        };
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await NewWorker().RunAsync(false, portion.Token, powerConstraint ? decode.Token : null));
        Assert.That(_decoder.LastToken, Is.EqualTo(powerConstraint ? decode.Token : portion.Token));
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((powerConstraint ? 1L : 0L, 2L)));
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE decode_attempts<>0"), Is.Zero);
    }

    [Test]
    public async Task SlowPlaybackGuardUsesTwentyBudgetLengthMeasurements()
    {
        for (int i = 1; i <= 23; i++) await Add(i);
        _device.Playing = true;
        _decoder.Measure = _ =>
        {
            _library.Time.Advance(TimeSpan.FromSeconds(4));
            return Measure() with { DurationMs = _decoder.Calls.Count == 1 ? 900000 : 240000 };
        };
        var worker = NewWorker();
        await worker.RunAsync(false, default);
        Assert.That(_decoder.Calls.Count, Is.EqualTo(21));
        Assert.That(worker.WaitingForPause, Is.True);
        _device.Playing = false;
        await worker.RunAsync(false, default);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((23L, 23L)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TransientOrSystemicFailuresRemainPendingWithABackoff(bool systemic)
    {
        await Add(1);
        await Add(2);
        _decoder.Measure = _ =>
        {
            if (_decoder.Calls.Count == 1) throw (systemic ? (Exception)new DllNotFoundException() : new IOException());
            return Measure();
        };
        await NewWorker().RunAsync(false, default);
        Assert.That(_decoder.Calls.Count, Is.EqualTo(systemic ? 1 : 2));
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE transient_failures=1 AND state='pending' AND decode_attempts=0"), Is.EqualTo(systemic ? 0 : 1));
        _library.Time.Advance(TimeSpan.FromMinutes(1));
        await NewWorker().RunAsync(false, default);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((2L, 2L)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PermissionFailureLeavesFilePendingWithoutUsingItsRetryBudget(bool wrapped)
    {
        await Add(1);
        await Add(2);
        var denial = new UnauthorizedAccessException("Collection access denied", new IOException("Provider refused the open"));
        _decoder.Measure = _ => throw (wrapped ? new IOException("Could not open document", denial) : denial);

        Assert.That(await NewWorker().RunAsync(false, default), Is.EqualTo(TimeSpan.FromMinutes(1)));
        Assert.That(_decoder.Calls, Has.Count.EqualTo(1));
        Assert.That(_library.Count("""
            SELECT count(*) FROM file_analysis WHERE state='pending' AND transient_failures=0 AND decode_attempts=0 AND decode_after>0
            """), Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task FileRetriesEndAfterFiveFailuresWhileMissingRuntimeCanRecover(bool missingRuntime)
    {
        var file = await Add(1);
        _decoder.Measure = _ => throw (missingRuntime ? (Exception)new DllNotFoundException() : new IOException());
        for (int attempt = 0; attempt < 6; attempt++)
        {
            await NewWorker().RunAsync(false, default);
            _library.Time.Advance(TimeSpan.FromHours(6));
        }
        Assert.That(_decoder.Calls.Count, Is.EqualTo(missingRuntime ? 6 : 5));
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE state='failed' AND error_code='decoder_error'"),
            Is.EqualTo(missingRuntime ? 0 : 1));
        Assert.That(await _store.NextDueAsync(false), missingRuntime ? Is.Not.Null : Is.Null);
        _decoder.Measure = _ => Measure();
        if (!missingRuntime) await _store.CheckAgainAsync(file.FileId);
        await NewWorker().RunAsync(!missingRuntime, default);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((1L, 1L)));
    }

    [TestCase(22050, 44100, "До 22,1 кГц")]
    [TestCase(15920, 32000, "До 16 кГц")]
    [TestCase(11025, 22050, "До 11 кГц")]
    public void FullBandwidthHasANeutralLabel(int cutoff, int rate, string expected) =>
        Assert.That(PocketMusic.Player.TrackInfo.BandLabel(cutoff, "flac", 900, rate), Is.EqualTo(expected));

    [Test]
    public async Task ThreeInterruptedDecodesQuarantineOnlyTheirFile()
    {
        var file = await Add(1);
        await Add(2);
        for (int i = 1; i <= 3; i++) Assert.That(await _store.BeginAsync(file.FileId, 0), Is.EqualTo(i));
        await NewWorker().RunAsync(false, default);
        Assert.That(_decoder.Calls.Count, Is.EqualTo(1));
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE error_code='interrupted_repeatedly' AND state='failed'"), Is.EqualTo(1));
    }

    [Test]
    public async Task ScannerHashPassInvalidatesSameGeometryButAJournalledTagRewriteKeepsIt()
    {
        var file = await Add(1, imported: true);
        Task Hash(string? value) => _library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file SET sha256=@s WHERE id=@id", ("@s", value), ("@id", file.FileId)));
        _decoder.Measure = _ => Measure() with { Transition = new(0, false, 1, 2000, 214000, 194000) };
        await Hash("first");
        await NewWorker().RunAsync(true, default);
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE enrichment_item SET write_state='swapped',write_sha='tagged' WHERE file_id=@id
            """, ("@id", file.FileId)));
        await Hash("tagged");
        Assert.That(_library.Count("SELECT count(*) FROM track_transition WHERE key=0"), Is.EqualTo(1));
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((1L, 1L)));
        await Hash(null);
        await Hash("replacement");
        Assert.That(_library.Count("SELECT count(*) FROM track_transition"), Is.Zero);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((0L, 1L)));
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE generation=1 AND fingerprint IS NULL AND rg_track_gain_calc IS NULL"), Is.EqualTo(1));
    }

    [Test]
    public async Task ImportedAndScannedFilesHaveDifferentLookupConsent()
    {
        var local = await Add(1);
        await Add(2, imported: true);
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE lookup_requested=1 AND priority=1"), Is.EqualTo(1));
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE lookup_requested=0"), Is.EqualTo(1));
        await _store.RecognizeAsync(local.FileId);
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE lookup_requested=1"), Is.EqualTo(2));
    }

    [Test]
    public async Task AlbumUpdateFailureKeepsTheReleaseDirtyAndCommitsUnrelatedWrites()
    {
        await Add(1, "Edition");
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            CREATE TRIGGER reject_gain BEFORE UPDATE OF rg_album_gain_calc ON release
            BEGIN SELECT RAISE(FAIL,'album update interrupted'); END;
            UPDATE release SET analysis_dirty=1;
            INSERT INTO app_state(key,value) VALUES('unrelated','saved');
            """));
        Assert.That(_library.Count("SELECT count(*) FROM release WHERE analysis_dirty=1"), Is.EqualTo(1));
        Assert.That(_library.Count("SELECT count(*) FROM app_state WHERE key='unrelated' AND value='saved'"), Is.EqualTo(1));
        await _library.Writer.ExecuteAsync(c => c.Execute("DROP TRIGGER reject_gain"));
        Assert.That(_library.Count("SELECT count(*) FROM release WHERE analysis_dirty=1"), Is.Zero);
    }

    [Test]
    public async Task CorruptHistogramRequeuesOneFileAndCommitsTheLibraryWrite()
    {
        var first = await Add(1, "Edition");
        await Add(2, "Edition");
        await NewWorker().RunAsync(false, default);
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file_analysis SET r128_hist=x'0001' WHERE file_id=@id;
            UPDATE release SET analysis_dirty=1;
            INSERT INTO app_state(key,value) VALUES('histogram-test','committed');
            """, ("@id", first.FileId)));
        Assert.That(_library.Count("SELECT count(*) FROM app_state WHERE key='histogram-test'"), Is.EqualTo(1));
        Assert.That(_library.Count("SELECT count(*) FROM release WHERE rg_album_gain_calc IS NULL"), Is.EqualTo(1));
        Assert.That((await _store.PendingAsync(false, 10)).Single().Id, Is.EqualTo(first.FileId));
    }

    [Test]
    public void RelativeAlbumGateExcludesQuietBins()
    {
        var bins = new long[AnalysisTuning.HistogramBins];
        bins[100] = 100;
        bins[500] = 100;
        Assert.That(AlbumHistogram.Gain(bins), Is.EqualTo(1.95).Within(.00001));
    }

    [Test]
    public void ClearlyPrematureEosIsCorruption()
    {
        Assert.Throws<InvalidDataException>(() => AnalysisTuning.CheckDuration(ContainerKind.Flac, 240000, 180000));
        Assert.DoesNotThrow(() => AnalysisTuning.CheckDuration(ContainerKind.Mp3, 240000, 180000));
        Assert.DoesNotThrow(() => AnalysisTuning.CheckDuration(ContainerKind.Flac, 240000, 239125));
        Assert.DoesNotThrow(() => AnalysisTuning.CheckDuration(ContainerKind.Flac, 0, 1000));
    }

    [Test]
    public async Task EditionsOfOneRecordingKeepTheirOwnKeysAndBoundaries()
    {
        var song = new TagSnapshot { Title = "Song", Artists = ["Artist"], Album = "Album", TrackNumber = 1, RecordingMbid = "rec-1" };
        var album = await _library.IndexAsync(_library.Lib("a.mp3"), song with { ReleaseMbid = "rel-a" });
        var compilation = await _library.IndexAsync(_library.Lib("b.mp3"), song with { ReleaseMbid = "rel-b" });
        var first = album.TrackId!.Value;
        var second = compilation.TrackId!.Value;
        Assert.That(first, Is.Not.EqualTo(second));
        Assert.That(_library.Count("SELECT count(*) FROM recording"), Is.EqualTo(1));

        var a = new TransitionAnalysis(0, false, 1, 2000, 214000, 194000);
        var b = new TransitionAnalysis(9, true, 0.9, 500, 217000, 211000);
        await _store.CompleteAsync(album.FileId, 0, Measure() with { Transition = a }, AnalysisState.Done, default);
        await _store.CompleteAsync(compilation.FileId, 0, Measure() with { Transition = b }, AnalysisState.Done, default);

        var catalogue = new LibraryPlaybackCatalogue(_library.Database, _library.Storage, _library.Scanner, new LocalFileSystem());
        var tracks = catalogue.GetTracks([first, second]);
        Assert.That(tracks[first].Transition, Is.EqualTo(a));
        Assert.That(tracks[second].Transition, Is.EqualTo(b));
        var sound = new Core.Analysis.Sound.SoundStore(_library.Writer, _library.Time, _library.Events);
        Assert.That((await sound.ReadAsync(first, "test")).Transition, Is.EqualTo(a));
        Assert.That((await sound.ReadAsync(second, "test")).Transition, Is.EqualTo(b));
    }

    [Test]
    public async Task PromotingAnAlreadyAnalyzedCopyUsesItsOwnMeasurements()
    {
        var original = await Add(1, "Edition");
        var copy = await _library.Indexer.IndexAsync(
            new FileFacts(_library.Lib("copy.flac"), 200, 2, SniffResult.Ok(ContainerKind.Flac, "flac")),
            new TagSnapshot { Title = "Song 1", Artists = ["Artist"], Album = "Edition", TrackNumber = 1 },
            null, Provenance.LocalScan);
        var track = original.TrackId!.Value;
        Assert.That(copy.TrackId, Is.EqualTo(track));
        var catalogue = new LibraryPlaybackCatalogue(_library.Database, _library.Storage, _library.Scanner, new LocalFileSystem());
        var measurements = new TransitionAnalysis(9, true, 0.9, 500, 217000, 211000);
        _decoder.Measure = path => Measure() with { Transition = path.EndsWith(".flac", StringComparison.Ordinal) ? measurements : null };
        await NewWorker().RunAsync(false, default);
        Assert.That(_decoder.Calls, Has.Count.EqualTo(2));
        Assert.That(catalogue.GetTracks([track])[track].Transition, Is.Null);

        await _library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE track_file SET is_primary=0 WHERE file_id=@old;
            UPDATE track_file SET is_primary=1 WHERE file_id=@new;
            """, ("@old", original.FileId), ("@new", copy.FileId)));
        Assert.That(catalogue.GetTracks([track])[track].Transition, Is.EqualTo(measurements));
    }

    [Test]
    public async Task ReplacingThePrimaryCopyRecalculatesTheEditionUsingTheNewFile()
    {
        var old = await Add(1, "Edition");
        await _store.CompleteAsync(old.FileId, 0, Measure(-8), "done", default);
        var replacement = await _library.Indexer.IndexAsync(
            new FileFacts(_library.Lib("copy.flac"), 200, 2, SniffResult.Ok(ContainerKind.Flac, "flac")),
            new TagSnapshot { Title = "Song 1", Artists = ["Artist"], Album = "Edition", TrackNumber = 1 },
            null, Provenance.LocalScan);
        Assert.That(replacement.TrackId, Is.EqualTo(old.TrackId));
        Assert.That(replacement.FileId, Is.Not.EqualTo(old.FileId));
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE track_file SET is_primary=0 WHERE file_id=@old;
            UPDATE track_file SET is_primary=1 WHERE file_id=@new;
            """, ("@old", old.FileId), ("@new", replacement.FileId)));
        double? Gain() => _library.Read(c => c.Scalar<double?>("SELECT rg_album_gain_calc FROM release"));
        Assert.That(Gain(), Is.Null);
        _decoder.Measure = _ => Measure(-16);
        await NewWorker().RunAsync(false, default);
        Assert.That(_decoder.Calls, Has.Count.EqualTo(1));
        Assert.That(Gain(), Is.EqualTo(-2).Within(.1));
    }

    [Test]
    public async Task ReplacingAFileDuringDecodingCannotPublishTheOldSamples()
    {
        var item = await Add(1);
        var original = (await _store.PendingAsync(false, 1)).Single();
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET codec='flac' WHERE id=@id", ("@id", item.FileId)));
        await _store.CompleteAsync(item.FileId, original.Generation, Measure() with { Transition = new(0, false, 1, 0, 220000, 220000) }, "done", default);
        Assert.That(_library.Count("SELECT count(*) FROM track_transition"), Is.Zero);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((0L, 1L)));
        Assert.That((await _store.PendingAsync(false, 1)).Single().Generation, Is.GreaterThan(original.Generation));
        await NewWorker().RunAsync(false, default);
        Assert.That(await _store.ProgressAsync(), Is.EqualTo((1L, 1L)));
    }

    [Test]
    public async Task RescanWakesAnUnchangedFileThatReturnedBeforeTheScannerSawItMissing()
    {
        var path = _library.Lib("returned.mp3");
        await File.WriteAllBytesAsync(path, new byte[100]);
        var file = await _library.IndexAsync(path, new TagSnapshot { Title = "Returned", Artists = ["Artist"] });
        await _store.WaitForScannerAsync(file.FileId, path, 0);
        Assert.That(await _store.PendingAsync(false, 1), Is.Empty);
        await _library.ScanAsync();
        Assert.That((await _store.PendingAsync(false, 1)).Single().Id, Is.EqualTo(file.FileId));
    }

    [Test]
    public async Task TransitionUpgradeRetriesTransientFailureAndKeepsEarlierResultsAfterABrokenStream()
    {
        var item = await Add(1);
        await _store.CompleteAsync(item.FileId, 0, Measure() with { AnalyzerVersion = 1 }, "done", default);
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_analysis SET transition_pending=1"));
        _decoder.Measure = _ => throw new IOException();
        await NewWorker().RunAsync(false, default);
        Assert.That(await _store.NextDueAsync(false), Is.GreaterThan(_library.Time.GetUtcNow().ToUnixTimeMilliseconds()));
        _library.Time.Advance(TimeSpan.FromMinutes(2));
        _decoder.Measure = _ => throw new InvalidDataException();
        await NewWorker().RunAsync(false, default);
        Assert.That(await _store.NextDueAsync(false), Is.Null);
        Assert.That(_decoder.TransitionCalls, Has.Count.EqualTo(2));
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE state='done' AND analyzer_version=1 AND fingerprint='AQAA'"), Is.EqualTo(1));
        Assert.That(_library.Count("SELECT count(*) FROM track_transition"), Is.Zero);
    }

    [TestCase("unsupported")]
    [TestCase("failed")]
    [TestCase("missing")]
    public async Task FailurePreservesFileAndExplicitRetryOrRediscoveryCompletes(string outcome)
    {
        var track = await Add(7);
        _decoder.Measure = _ => throw (outcome switch
        {
            "missing" => (Exception)new FileNotFoundException(),
            "unsupported" => new NotSupportedException(),
            _ => new InvalidDataException(),
        });
        await NewWorker().RunAsync(false, default);
        var details = await new ShellQueries(_library.Database).GetTrackDetailsAsync(track.TrackId!.Value);
        Assert.That(details!.AnalysisState, Is.EqualTo(outcome == "missing" ? "pending" : outcome));
        Assert.That(await _store.PendingAsync(false, 25), Is.Empty);
        if (outcome == "missing") await Add(7);
        else await _store.CheckAgainAsync(track.FileId);
        _decoder.Measure = _ => Measure(fingerprint: null);
        await NewWorker().RunAsync(outcome != "missing", default);
        var after = await new ShellQueries(_library.Database).GetTrackDetailsAsync(track.TrackId.Value);
        Assert.That(after!.AnalysisState, Is.EqualTo("done"));
        await _library.IndexAsync(details.Path, new TagSnapshot { Title = "Edited", Artists = ["Artist"] });
        await NewWorker().RunAsync(false, default);
        Assert.That(_decoder.Calls.Count, Is.EqualTo(2));
        Assert.That(_library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
    }

    [TestCase("mp3", 128, false)]
    [TestCase("flac", 900, true)]
    [TestCase("mp3", 320, true)]
    public void BandObservationIsAdvisory(string codec, int bitrate, bool suspected)
    {
        Assert.That(AnalysisTuning.SuspectedUpscale(16000, codec, bitrate, 44100), Is.EqualTo(suspected));
        Assert.That(PocketMusic.Player.TrackInfo.BandLabel(16000, codec, bitrate, 44100),
            Is.EqualTo(suspected ? "Срез на 16 кГц. Возможно, из 128 кбит/с" : "Срез на 16 кГц"));
    }
}
