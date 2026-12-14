using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Analysis;

public sealed class CopyVerificationStorageTests
{
    internal sealed class Decoder : ICopyAudioAnalyzer, IAudioAnalyzer
    {
        // The same sound in one channel and in two speaks against a copy, also one the owner chose: they are asked.
        public static Decoder Doubtful() => new() { Current = CopyVerdictTests.Audio(channels: 1) };

        public List<string> Staged { get; } = [];
        public int? Shift { get; set; }
        public AudioMeasurements Current { get; set; } = CopyVerdictTests.Audio();
        public CopyAlignment Alignment { get; set; } = CopyVerdictTests.Agreement;
        public Action? OnCompare { get; set; }
        public Action? OnAnalyze { get; set; }

        public ComparedCopies Compare(string current, string candidate, Action checkpoint, CancellationToken token)
        {
            checkpoint();
            OnCompare?.Invoke();
            return new(Current, Analyze(candidate, token), Alignment with { OffsetMs = Shift });
        }

        public AudioMeasurements Analyze(string path, CancellationToken token)
        {
            OnAnalyze?.Invoke();
            Staged.Add(path);
            var histogram = new uint[AnalysisTuning.HistogramBins];
            histogram[500] = 50;
            return CopyVerdictTests.Audio(lufs: -20) with
            {
                Transition = new(9, true, 0.9, Math.Abs(Shift ?? 0), 180000, 160000),
                Histogram = histogram, Profile = new(128, new("mp3", 320, AudioBitrateMode.Variable)), Fingerprint = "local",
            };
        }
    }

    private sealed class Conditions : IAnalysisConditions
    {
        public bool CanRead => true;
        public bool Playing => false;
        public bool Charging => true;
        public bool Hot => false;
    }

    [Test]
    public async Task BeforeCalibrationCopiesWaitAndTheSwitchPublishesStagedGainAndChainedSignedOffsets()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var library = fixture.Library;
        var decoder = new Decoder { Shift = 2000 };
        var verifier = new CopyVerifier(decoder, new Conditions(), library.Time, NullLogger<CopyVerifier>.Instance);
        var swaps = fixture.Swaps(verifier: verifier, audio: decoder);
        var initial = await fixture.Publisher.PublishAsync(fixture.Share(fixture.Stage("Current", album: "Album")));
        var track = initial.TrackId!.Value;
        var original = (await swaps.GetVersionAsync(track))!;
        await library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file SET rg_track_gain=99,rg_album_gain=99,rg_track_peak=0.1,rg_album_peak=0.1 WHERE id=@file;
            INSERT INTO lyrics_offset VALUES(@file,1000);
            """, ("@file", original.FileId)));
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, fixture.Files);
        var first = await ReplaceAsync();
        var adjusted = catalogue.GetTracks([track])[track];
        Assert.Multiple(() =>
        {
            Assert.That(adjusted.Transition, Is.EqualTo(new TransitionAnalysis(9, true, 0.9, 2000, 180000, 160000)));
            Assert.That(adjusted.LyricsOffsetMs, Is.EqualTo(3000));
            Assert.That(adjusted.Gain?.TrackGain, Is.EqualTo(2));
            Assert.That(adjusted.Gain?.AlbumGain, Is.EqualTo(2).Within(0.1));
            Assert.That(adjusted.Gain?.TrackPeak, Is.EqualTo(0.8));
            Assert.That(adjusted.Gain?.AlbumPeak, Is.EqualTo(0.8));
            Assert.That(Offset(original.FileId), Is.EqualTo(1000));
        });
        var files = new ShellQueries(library.Database);
        var details = (await files.GetTrackDetailsAsync(track))!;
        Assert.That(details.BitrateKbps, Is.EqualTo(128));
        Assert.That(details.CanRecognize, Is.False);
        Assert.That(details.TrackGainDb, Is.Null);
        Assert.That(details.AlbumGainDb, Is.Null);
        Assert.That(library.Read(c => c.Scalar<string>("SELECT fingerprint FROM file_analysis WHERE file_id=@id", ("@id", details.FileId))), Is.Null);

        decoder.Shift = -500;
        var second = await ReplaceAsync();
        Assert.That(catalogue.GetTracks([track])[track].Transition?.AudibleStartMs, Is.EqualTo(500));
        Assert.That(catalogue.GetTracks([track])[track].LyricsOffsetMs, Is.EqualTo(2500));
        Assert.That((await swaps.UndoAsync(second)).Switched, Is.True);
        var restored = catalogue.GetTracks([track])[track];
        Assert.That(restored.LyricsOffsetMs, Is.EqualTo(3000));
        Assert.That(restored.Transition, Is.EqualTo(adjusted.Transition));
        Assert.That(library.Count($"SELECT count(*) FROM file_analysis WHERE file_id={details.FileId} AND state='done' AND transition_pending=0"),
            Is.EqualTo(1), "undo can reuse the restored file's measurements immediately");
        Assert.That(library.Count($"SELECT verifier_version FROM file_swap WHERE id={first}"), Is.EqualTo(CopyVerdict.VerifierVersion));

        long Offset(long id) => library.Read(c => c.Scalar<long>("SELECT offset_ms FROM lyrics_offset WHERE file_id=@id", ("@id", id)));

        async Task<long> ReplaceAsync()
        {
            var staged = fixture.Stage("Candidate " + decoder.Shift);
            var expected = (await swaps.GetVersionAsync(track))!;
            var candidate = new FileSwapCandidate(track, expected, staged)
            {
                CurrentIdentity = CopyVerdictTests.Edition, CandidateIdentity = CopyVerdictTests.Edition,
            };
            var waiting = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [candidate]));
            Assert.That(waiting.State, Is.EqualTo("review"));
            Assert.That(waiting.VerifierVersion, Is.EqualTo(CopyVerdict.VerifierVersion));
            Assert.That((await swaps.GetReviewsAsync()).Single().Id, Is.EqualTo(waiting.Id));
            Assert.That((await swaps.GetVersionAsync(track))!.FileId, Is.EqualTo(expected.FileId));
            Assert.That((await swaps.ApproveReviewAsync(waiting.Id)).Switched, Is.True);
            Assert.That(decoder.Staged, Does.Contain(staged));
            return waiting.Id;
        }
    }

    [Test]
    public async Task UndoKeepsAnUnfinishedTransitionUpgradeInTheCollectionQueue()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var library = fixture.Library;
        var decoder = new Decoder { Shift = 500 };
        var verifier = new CopyVerifier(decoder, new Conditions(), library.Time, NullLogger<CopyVerifier>.Instance);
        var swaps = fixture.Swaps(verifier: verifier, audio: decoder);
        var old = await fixture.Publisher.PublishAsync(fixture.Share(fixture.Stage("Current")));
        var track = old.TrackId!.Value;
        var original = (await swaps.GetVersionAsync(track))!;
        await library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file_analysis SET state='done',analyzer_version=1,transition_pending=1 WHERE file_id=@id
            """, ("@id", original.FileId)));
        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [new(track, original, fixture.Stage("Suggested"))]));
        Assert.That((await swaps.ApproveReviewAsync(result.Id)).Switched, Is.True);
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, fixture.Files);
        Assert.That(catalogue.GetTracks([track])[track].Transition?.AudibleStartMs, Is.EqualTo(500));

        Assert.That((await swaps.UndoAsync(result.Id)).Switched, Is.True);
        Assert.That(catalogue.GetTracks([track])[track].Transition, Is.Null);
        var store = new AnalysisStore(library.Writer, library.Time, library.Events);
        Assert.That((await store.PendingAsync(false, 25)).Any(job => job.Id == original.FileId && job.TransitionsOnly), Is.True);
        decoder.Shift = 2000;
        var work = new AnalysisWork(store, decoder, new Conditions(), new(new MemorySettings()), library.Time, NullLogger<AnalysisWork>.Instance);
        await work.RunAsync(false, default);
        Assert.That(catalogue.GetTracks([track])[track].Transition?.AudibleStartMs, Is.EqualTo(2000));
    }

    [Test]
    public async Task KnownLocalRecordingConflictsArePersistedForReview()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var library = fixture.Library;
        var decoder = new Decoder();
        var swaps = fixture.Swaps(verifier: new CopyVerifier(decoder, new Conditions(), library.Time, NullLogger<CopyVerifier>.Instance),
            audio: decoder);
        var original = await fixture.Publisher.PublishAsync(fixture.Share(fixture.Stage("Current")));
        var track = original.TrackId!.Value;
        var version = (await swaps.GetVersionAsync(track))!;
        await library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file_analysis SET acoustid_state='confirmed',acoustid_recording_mbid='current' WHERE file_id=@id
            """, ("@id", version.FileId)));
        var staged = fixture.Stage("Candidate");
        var candidate = new FileSwapCandidate(track, version, staged)
        {
            CurrentIdentity = CopyVerdictTests.Edition,
            CandidateIdentity = CopyVerdictTests.Edition with { RecordingId = "different", ReliableRecordingId = true },
        };
        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [candidate]));
        Assert.That(result, Has.Property(nameof(FileSwapResult.State)).EqualTo("review")
            .And.Property(nameof(FileSwapResult.Reason)).EqualTo(FileSwapService.RecordingConflict));
        Assert.That((await swaps.GetReviewsAsync()).Single().Status.Reason, Is.EqualTo(FileSwapService.RecordingConflict));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UndoCanRunDuringComparisonOrStagedDecode(bool approving)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var old = await fixture.Publisher.PublishAsync(fixture.Share(fixture.Stage("Original")));
        var track = old.TrackId!.Value;
        var legacy = fixture.Swaps();
        var previous = await legacy.ReplaceAsync(new(FileSwapKind.Manual,
            [new(track, (await legacy.GetVersionAsync(track))!, fixture.Stage("Previous"))]));
        Assert.That(previous.Switched, Is.True);

        var decoder = new Decoder();
        var verifier = new CopyVerifier(decoder, new Conditions(), fixture.Library.Time, NullLogger<CopyVerifier>.Instance);
        var swaps = fixture.Swaps(verifier: verifier, audio: decoder);
        var expected = (await swaps.GetVersionAsync(track))!;
        var candidate = new FileSwapCandidate(track, expected, fixture.Stage("Suggested"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        void Pause()
        {
            started.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
        }

        Task<FileSwapResult> replacement;
        if (approving)
        {
            var review = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [candidate]));
            Assert.That(review.State, Is.EqualTo("review"));
            decoder.OnAnalyze = Pause;
            replacement = swaps.ApproveReviewAsync(review.Id);
        }
        else
        {
            decoder.OnCompare = Pause;
            replacement = swaps.ReplaceAsync(new(FileSwapKind.Manual, [candidate]));
        }

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That((await swaps.UndoAsync(previous.Id).WaitAsync(TimeSpan.FromSeconds(10))).Switched, Is.True);
        }
        finally
        {
            resume.Set();
        }

        var stale = await replacement;
        Assert.That(stale.Reason, Is.EqualTo(FileSwapService.Changed));
        Assert.That(stale.Switched, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ApprovingWithoutAnAlignmentKeepsThePreviousLyricsOffset(bool nativeFailure)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var library = fixture.Library;
        var decoder = new Decoder();
        if (nativeFailure) decoder.OnCompare = () => throw new InvalidOperationException("Native analyzer failed.");
        var verifier = new CopyVerifier(decoder, new Conditions(), library.Time, NullLogger<CopyVerifier>.Instance);
        var swaps = fixture.Swaps(verifier: verifier, audio: decoder);
        var old = await fixture.Publisher.PublishAsync(fixture.Share(fixture.Stage("Current")));
        var track = old.TrackId!.Value;
        var before = (await swaps.GetVersionAsync(track))!;
        await library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO lyrics_offset VALUES(@id,4000)", ("@id", before.FileId)));

        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [new(track, before, fixture.Stage("Suggested"))]));
        Assert.That(result.State, Is.EqualTo("review"));
        Assert.That((await swaps.ApproveReviewAsync(result.Id)).Switched, Is.True);
        Assert.That(new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, fixture.Files)
            .GetTracks([track])[track].LyricsOffsetMs, Is.EqualTo(4000));
        Assert.That(library.Read(c => c.Scalar<long>("SELECT offset_ms FROM lyrics_offset WHERE file_id=@id", ("@id", before.FileId))),
            Is.EqualTo(4000));
    }

    [Test]
    public async Task EvidenceCanCorroborateTheCurrentCutoffBeforeAutomaticReplacementIsCalibrated()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var library = fixture.Library;
        var decoder = new Decoder
        {
            Current = CopyVerdictTests.Audio() with { Profile = new(800, new("flac", null)) },
            Alignment = CopyVerdictTests.Agreement with { CurrentBand = new(16000, TranscodeConfidence.High) },
        };
        var verifier = new CopyVerifier(decoder, new Conditions(), library.Time, NullLogger<CopyVerifier>.Instance);
        var swaps = fixture.Swaps(verifier: verifier, audio: decoder);
        var old = await fixture.Publisher.PublishAsync(fixture.Share(fixture.Stage("Current")));
        var track = old.TrackId!.Value;
        var version = (await swaps.GetVersionAsync(track))!;
        var facts = new ShellQueries(library.Database);
        Assert.That((await facts.GetTrackDetailsAsync(track))!.ConfirmedTranscode, Is.False);
        var candidate = new FileSwapCandidate(track, version, fixture.Stage("Suggested"))
        {
            CurrentIdentity = CopyVerdictTests.Edition, CandidateIdentity = CopyVerdictTests.Edition,
        };
        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [candidate]));
        Assert.That(result.State, Is.EqualTo("review"));
        Assert.That((await facts.GetTrackDetailsAsync(track))!.ConfirmedTranscode, Is.True);
        Assert.That((await swaps.GetVersionAsync(track))!.FileId, Is.EqualTo(version.FileId));
        await new AnalysisStore(library.Writer, library.Time, library.Events).CheckAgainAsync(version.FileId);
        Assert.That((await facts.GetTrackDetailsAsync(track))!.ConfirmedTranscode, Is.False);
    }

    [Test]
    public async Task DifferentRecordingsAreRecordedAndTheCallerCanRetryTheSameCandidate()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var library = fixture.Library;
        var decoder = new Decoder { Alignment = CopyVerdictTests.Agreement with { Coverage = 0.50 } };
        var verifier = new CopyVerifier(decoder, new Conditions(), library.Time, NullLogger<CopyVerifier>.Instance);
        var swaps = fixture.Swaps(verifier: verifier, audio: decoder);
        var old = await fixture.Publisher.PublishAsync(fixture.Share(fixture.Stage("Current")));
        var track = old.TrackId!.Value;
        var staged = fixture.Stage("Suggested");
        var expected = (await swaps.GetVersionAsync(track))!;
        var request = new FileSwapRequest(FileSwapKind.Import, [new(track, expected, staged)]);
        var rejection = await swaps.ReplaceAsync(request);
        Assert.That(rejection.Id, Is.Positive);
        Assert.That(rejection.Reason, Is.EqualTo(FileSwapService.DifferentRecording));
        Assert.That(rejection.VerifierVersion, Is.EqualTo(CopyVerdict.VerifierVersion));
        await swaps.ReconcileAsync();
        Assert.That(await swaps.GetStatusAsync(rejection.Id), Is.EqualTo(rejection));
        Assert.That(await swaps.GetReviewsAsync(), Is.Empty);
        Assert.That(File.Exists(staged), Is.True);

        decoder.Alignment = CopyVerdictTests.Agreement;
        Assert.That((await swaps.ReplaceAsync(request)).State, Is.EqualTo("review"));
    }

    [Test]
    public async Task Nominal320WithUnknownEffectiveBitrateIsMeasuredAs128BeforeTargetEvaluation()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var initial = await fixture.Publisher.PublishAsync(fixture.Share(fixture.Stage("Quality")));
        var track = initial.TrackId!.Value;
        var swaps = fixture.Swaps();
        var version = (await swaps.GetVersionAsync(track))!;
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET bitrate=320 WHERE id=@id", ("@id", version.FileId)));
        var decoder = new Decoder();
        var quality = new AudioQualityReader(fixture.Library.Writer, decoder, fixture.Files);
        var first = await quality.ReadAsync(version.FileId);
        Assert.That(first, Is.EqualTo(new AudioFileProfile(128, new("mp3", 320, AudioBitrateMode.Variable))));
        Assert.That(await quality.ReadAsync(version.FileId), Is.EqualTo(first));
        Assert.That((await quality.ReadAsync(version.FileId, sourceNamesV0: true))?.Nominal.Mode, Is.EqualTo(AudioBitrateMode.LameV0));
        Assert.That((await quality.ReadAsync(version.FileId))?.Nominal.Mode, Is.EqualTo(AudioBitrateMode.LameV0));
        Assert.That(decoder.Staged, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task BackupClassifiesMeasurementsAndOffsetsWithTheirPublishedFiles()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        Assert.That(TableClasses.Classify("file_analysis"), Is.EqualTo(TableClass.Open));
        Assert.That(TableClasses.Classify("lyrics_offset"), Is.EqualTo(TableClass.Open));
        Assert.That(TableClasses.Classify("file_swap"), Is.EqualTo(TableClass.Excluded));
        Assert.That(TableClasses.OpenFilters.Single(f => f.Table == "lyrics_offset").KeepWhere, Does.Contain("SELECT id FROM file"));
        var columns = fixture.Library.Read(c => c.Query("PRAGMA table_info(file_analysis)", r => r.GetString(1)));
        Assert.That(columns, Is.SupersetOf(new[] { "effective_bitrate_kbps", "nominal_codec", "nominal_bitrate_kbps",
            "bitrate_mode", "transcode_cutoff_hz", "transcode_confidence", "local_replacement" }));
    }
}
