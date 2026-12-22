using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Background;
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
        public Func<string, CopyAlignment?>? AlignmentOf { get; set; }
        public Action? OnCompare { get; set; }
        public Action? OnAnalyze { get; set; }

        /// <summary>
        /// What each comparison was asked to measure, and whether it got the copy already decoded.
        /// </summary>
        public List<(CopyComparison Comparison, bool Decoded)> Comparisons { get; } = [];

        /// <summary>
        /// The copies decoded ahead of their comparison, when the decoder keeps them; their streams tell whether they were freed.
        /// </summary>
        public List<KeptStream>? Kept { get; set; }

        public DecodedCopy? Decode(string path, CopyComparison comparison, CancellationToken token)
        {
            if (Kept is null) return null;
            var stream = new KeptStream(path);
            Kept.Add(stream);
            return new(Analyze(path, token), stream, comparison);
        }

        public ComparedCopies Compare(string current, string candidate, CopyComparison comparison, DecodedCopy? decoded, Action checkpoint,
            CancellationToken token)
        {
            Comparisons.Add((comparison, decoded is not null));
            checkpoint();
            OnCompare?.Invoke();
            return new(Current, decoded?.Measurements ?? Analyze(candidate, token), (AlignmentOf?.Invoke(candidate) ?? Alignment) with { OffsetMs = Shift });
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

    internal sealed class KeptStream(string path) : IDisposable
    {
        public string Path { get; } = path;

        public bool Freed { get; private set; }

        public void Dispose() => Freed = true;
    }

    private sealed class Conditions : IAnalysisConditions
    {
        public bool CanRead => true;
        public bool Playing => false;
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
        var work = new AnalysisWork(store, decoder, new Conditions(), new PowerRig().Calm, library.Time, NullLogger<AnalysisWork>.Instance);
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
            // The same loudness: only the band differs.
            Current = CopyVerdictTests.Audio(lufs: -20) with { Profile = new(800, new("flac", null)) },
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

    private const long Epoch = 7;

    // The release of the album: the library's tracks hold their places on it, a copy shows it in its own tags.
    private const string Release = "a3b0b9f4-5c5e-4d64-9b0b-0d8f1c6f6a11";

    // A check that confirms every copy with evidence it trusts: for tests of what happens to a proved copy afterwards.
    internal static CopyVerifier Confirming(TimeProvider time) => new(new Decoder(), new Conditions(), time, NullLogger<CopyVerifier>.Instance)
    {
        Calibration = CopyVerdictTests.AllProofs,
        Judge = (_, _, _, _) => new CopyVerification(CopyDecision.SameVersion, CopyReason.None, CopyEvidence.SameEdition),
    };

    // The check as the automatic replacement would run it with «то же издание» enabled; the app does not ship it enabled.
    private static CopyVerifier Calibrated(Decoder decoder, DataSafetyFixture fixture) =>
        new(decoder, new Conditions(), fixture.Library.Time, NullLogger<CopyVerifier>.Instance)
        {
            Calibration = new(true, true, false, false),
        };

    private static async Task<(long Track, FileSwapVersion Version)> PublishAsync(DataSafetyFixture fixture, FileSwapService swaps, string title, int number)
    {
        var published = await fixture.Publisher.PublishAsync(fixture.Share(fixture.Stage(title, album: "Album", trackNo: number)));
        var track = published.TrackId!.Value;
        return (track, (await swaps.GetVersionAsync(track))!);
    }

    // A copy of the album's track as the automatic replacement describes it: the place the library's track holds on the verified edition.
    private static FileSwapCandidate Copy(DataSafetyFixture fixture, long track, FileSwapVersion version, string title, int number,
        string? release = Release)
    {
        var staged = fixture.Stage(title, album: "Album", trackNo: number);
        if (release is not null)
        {
            var tags = new ATL.Track(staged);
            tags.AdditionalFields["MUSICBRAINZ_ALBUMID"] = release;
            Assert.That(tags.Save(), Is.True);
        }
        return new(track, version, staged)
        {
            CurrentIdentity = new() { ReleaseId = Release, Position = new(1, number, PositionSource.ReleaseTracklist) },
            CandidateIdentity = new() { Tracklist = new(1, number, PositionSource.FileTags, title, 80000) },
        };
    }

    private static Task GrantAsync(DataSafetyFixture fixture) => fixture.Library.Writer.ExecuteAsync(c => c.Execute(
        "INSERT OR REPLACE INTO operation_grant (operation, grant_epoch, enabled) VALUES (@op, @epoch, 1)",
        ("@op", FileSwapService.UnattendedOperation), ("@epoch", Epoch)));

    private static FileSwapRequest Automatic(params FileSwapCandidate[] candidates) =>
        new(FileSwapKind.Manual, candidates, FileSwapService.UnattendedOperation, Epoch);

    [Test]
    public async Task AnAutomaticCopyOfTheSameEditionReplacesTheFile_WhenItsTagsAndTheWholeTrackAgree_AndUndoBringsItBack()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        await GrantAsync(fixture);
        var decoder = new Decoder { Current = CopyVerdictTests.Audio(lufs: -20) };
        var swaps = fixture.Swaps(verifier: Calibrated(decoder, fixture), audio: decoder);
        var (track, version) = await PublishAsync(fixture, swaps, "Song", 3);

        var outside = await swaps.ReplaceAsync(Automatic(Copy(fixture, track, version, "Song", 3)));
        Assert.That((outside.State, outside.Reason), Is.EqualTo(("cancelled", FileSwapService.Deferred)), "only the work that downloaded it takes it");

        // The stored recognition fingerprint covers two minutes at most and may be missing or stale: the check decodes the file itself.
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file_analysis SET fingerprint = 'stale' WHERE file_id = @id", ("@id", version.FileId)));
        var compared = 0;
        decoder.OnCompare = () => compared++;
        FileSwapResult result;
        using (FileSwapService.Attend((_, _) => null))
            result = await swaps.ReplaceAsync(Automatic(Copy(fixture, track, version, "Song", 3)));
        Assert.That(result.Switched, Is.True);
        Assert.That(compared, Is.EqualTo(1), "both files were decoded whole");
        Assert.That(await swaps.GetDecisionsAsync(result.Id), Is.EqualTo(new[] { new CopyCheck(track, 1, CopyDecision.SameVersion, CopyReason.None) }));
        Assert.That((await swaps.GetVersionAsync(track))!.FileId, Is.Not.EqualTo(version.FileId));

        Assert.That((await swaps.UndoAsync(result.Id)).Switched, Is.True);
        Assert.That((await swaps.GetVersionAsync(track))!.Sha256, Is.EqualTo(version.Sha256));
    }

    [Test]
    public async Task AnAutomaticCopyWaitsForTheOwner_WhenItsTagsTheWholeTrackOrTheCheckSayOtherwise()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        await GrantAsync(fixture);
        var decoder = new Decoder { Current = CopyVerdictTests.Audio(lufs: -20) };
        var swaps = fixture.Swaps(verifier: Calibrated(decoder, fixture), audio: decoder);
        var (track, version) = await PublishAsync(fixture, swaps, "Song", 3);

        async Task<(string State, CopyReason? Reason)> TryAsync(FileSwapService journal, FileSwapCandidate candidate)
        {
            FileSwapResult result;
            using (FileSwapService.Attend((_, _) => null))
                result = await journal.ReplaceAsync(Automatic(candidate));
            var decisions = await journal.GetDecisionsAsync(result.Id);
            if (result.State == "review")
                Assert.That(await journal.KeepReviewAsync(result.Id), Has.Property(nameof(FileSwapResult.State)).EqualTo("cancelled"));
            Assert.That((await journal.GetVersionAsync(track))!.FileId, Is.EqualTo(version.FileId), "the file stays");
            return (result.State, decisions.SingleOrDefault()?.Reason);
        }

        Assert.Multiple(async () =>
        {
            // The copy's own tags name another release, or none.
            Assert.That(await TryAsync(swaps, Copy(fixture, track, version, "Song", 3, release: "another")),
                Is.EqualTo(("review", (CopyReason?)CopyReason.EvidenceMissing)));
            Assert.That(await TryAsync(swaps, Copy(fixture, track, version, "Song", 3, release: null)),
                Is.EqualTo(("review", (CopyReason?)CopyReason.EvidenceMissing)));
            // Its tags put it at another place.
            Assert.That(await TryAsync(swaps, Copy(fixture, track, version, "Song", 4) with
            {
                CurrentIdentity = new() { ReleaseId = Release, Position = new(1, 3, PositionSource.ReleaseTracklist) },
            }), Is.EqualTo(("review", (CopyReason?)CopyReason.EvidenceMissing)));

            // A word edited after the first two minutes: the recognition fingerprint would not see it, the whole track does.
            decoder.Alignment = CopyVerdictTests.Agreement with { Whole = CopyVerdictTests.Whole with { WorstWave = 0.1, WorstLevelDb = 18 } };
            Assert.That(await TryAsync(swaps, Copy(fixture, track, version, "Song", 3)), Is.EqualTo(("review", (CopyReason?)CopyReason.Sound)));

            // The whole track was not measured (a native library without it, a track too long).
            decoder.Alignment = CopyVerdictTests.Agreement with { Whole = null };
            Assert.That(await TryAsync(swaps, Copy(fixture, track, version, "Song", 3)), Is.EqualTo(("review", (CopyReason?)CopyReason.Inconclusive)));

            // The copy could not be compared at all.
            decoder.Alignment = CopyVerdictTests.Agreement;
            decoder.OnCompare = () => throw new InvalidDataException("Malformed encoded stream.");
            Assert.That(await TryAsync(swaps, Copy(fixture, track, version, "Song", 3)), Is.EqualTo(("review", (CopyReason?)CopyReason.Unavailable)));
            decoder.OnCompare = null;

            // A journal without the check never takes a copy nobody chose.
            Assert.That(await TryAsync(fixture.Swaps(), Copy(fixture, track, version, "Song", 3)), Is.EqualTo(("review", (CopyReason?)null)));
        });
    }

    [Test]
    public async Task AnAutomaticAlbumSwitchesWholeOnlyWhenEveryTrackPasses_OneDoubtfulTrackKeepsItAllForTheOwner()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        await GrantAsync(fixture);
        var decoder = new Decoder { Current = CopyVerdictTests.Audio(lufs: -20) };
        var swaps = fixture.Swaps(verifier: Calibrated(decoder, fixture), audio: decoder);
        var first = await PublishAsync(fixture, swaps, "One", 1);
        var second = await PublishAsync(fixture, swaps, "Two", 2);

        // The second track's copy has a clean edit late in the track.
        var doubtful = Copy(fixture, second.Track, second.Version, "Two", 2);
        decoder.AlignmentOf = path => path == doubtful.StagingPath
            ? CopyVerdictTests.Agreement with { Whole = CopyVerdictTests.Whole with { WorstWave = 0.2 } } : null;
        FileSwapResult review;
        using (FileSwapService.Attend((_, _) => null))
            review = await swaps.ReplaceAsync(Automatic(Copy(fixture, first.Track, first.Version, "One", 1), doubtful));
        Assert.That(review.State, Is.EqualTo("review"));
        Assert.That((await swaps.GetDecisionsAsync(review.Id)).Select(check => check.Decision),
            Is.EqualTo(new[] { CopyDecision.SameVersion, CopyDecision.NeedsReview }));
        Assert.That(new[] { (await swaps.GetVersionAsync(first.Track))!.FileId, (await swaps.GetVersionAsync(second.Track))!.FileId },
            Is.EqualTo(new[] { first.Version.FileId, second.Version.FileId }), "no track of the album is replaced");

        // A restart reconciles the journal: the album still waits for the owner, also inside the work.
        var restarted = fixture.Swaps(verifier: Calibrated(decoder, fixture), audio: decoder);
        using (FileSwapService.Attend((_, _) => null))
            await restarted.ReconcileAsync();
        Assert.That((await restarted.GetStatusAsync(review.Id))!.State, Is.EqualTo("review"));
        Assert.That((await restarted.GetVersionAsync(first.Track))!.FileId, Is.EqualTo(first.Version.FileId));

        // Both tracks pass: the album switches as one group.
        Assert.That((await restarted.KeepReviewAsync(review.Id)).State, Is.EqualTo("cancelled"));
        decoder.AlignmentOf = null;
        var current = (await restarted.GetVersionAsync(first.Track))!;
        var next = (await restarted.GetVersionAsync(second.Track))!;
        FileSwapResult whole;
        using (FileSwapService.Attend((_, _) => null))
            whole = await restarted.ReplaceAsync(Automatic(Copy(fixture, first.Track, current, "One", 1), Copy(fixture, second.Track, next, "Two", 2)));
        Assert.That(whole.Switched, Is.True);
        Assert.That((await restarted.GetVersionAsync(second.Track))!.FileId, Is.Not.EqualTo(next.FileId));
    }

    [Test]
    public async Task AnAutomaticCopyWhosePrimaryChangedDuringTheComparisonIsNotTaken()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        await GrantAsync(fixture);
        var decoder = new Decoder { Current = CopyVerdictTests.Audio(lufs: -20) };
        var swaps = fixture.Swaps(verifier: Calibrated(decoder, fixture), audio: decoder);
        var (track, version) = await PublishAsync(fixture, swaps, "Song", 3);
        var path = fixture.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @id", ("@id", version.FileId)))!;
        // The owner edits the tags of the file while the copies are compared.
        decoder.OnCompare = () => File.AppendAllText(path, "changed");

        FileSwapResult result;
        using (FileSwapService.Attend((_, _) => null))
            result = await swaps.ReplaceAsync(Automatic(Copy(fixture, track, version, "Song", 3)));

        Assert.That(result.Switched, Is.False);
        Assert.That((await swaps.GetVersionAsync(track))!.FileId, Is.EqualTo(version.FileId));
    }

    private sealed class PowerCut(string step) : ICrashPoint
    {
        public void Reach(string reached)
        {
            if (reached == step) throw new OperationCanceledException("The process ends here.");
        }
    }

    // A group an earlier version left: the process ended when the copies were recorded, or when they were already in the collection.
    [TestCase("file-swap-recorded", "UPDATE file_swap SET verifier_version=verifier_version-1", CopyReason.EvidenceMissing)]
    [TestCase("file-swap-pending", "UPDATE file_swap SET verifier_version=verifier_version-1", CopyReason.EvidenceMissing)]
    [TestCase("file-swap-pending", "UPDATE file_swap SET copy_evidence=NULL WHERE id=(SELECT max(id) FROM file_swap)", CopyReason.EvidenceMissing)]
    [TestCase("file-swap-pending", "UPDATE file_swap SET copy_decision='needs_review' WHERE id=(SELECT max(id) FROM file_swap)", CopyReason.EvidenceMissing)]
    [TestCase("file-swap-pending", null, CopyReason.Calibration)]
    public async Task APendingGroupWithoutCurrentProofOfEveryCopyGoesToTheOwner(string step, string? change, CopyReason reason)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        await GrantAsync(fixture);
        var decoder = new Decoder { Current = CopyVerdictTests.Audio(lufs: -20) };
        var first = fixture.Swaps(new PowerCut(step), verifier: Calibrated(decoder, fixture), audio: decoder);
        var one = await PublishAsync(fixture, first, "One", 1);
        var two = await PublishAsync(fixture, first, "Two", 2);
        using (FileSwapService.Attend((_, _) => null))
        {
            Assert.ThrowsAsync<OperationCanceledException>(() => first.ReplaceAsync(
                Automatic(Copy(fixture, one.Track, one.Version, "One", 1), Copy(fixture, two.Track, two.Version, "Two", 2))));
        }

        var group = fixture.Library.Read(c => c.Scalar<long>("SELECT id FROM file_swap WHERE parent_id IS NULL AND state='pending'"));
        Assert.That(fixture.Library.Count("SELECT count(*) FROM file_swap WHERE unattended=1 AND (copy_evidence='sameedition' OR parent_id IS NULL)"), Is.EqualTo(3));
        if (change is not null) await fixture.Library.Writer.ExecuteAsync(c => c.Execute(change));
        var before = Directory.GetFiles(fixture.Library.CollectionRoot, "*", SearchOption.AllDirectories).Length;

        // The next process: its evidence is trusted no more in the last case.
        var verifier = change is null ? new CopyVerifier(decoder, new Conditions(), fixture.Library.Time, NullLogger<CopyVerifier>.Instance)
            : Calibrated(decoder, fixture);
        var next = fixture.Swaps(verifier: verifier, audio: decoder);
        using (FileSwapService.Attend((_, _) => null))
            await next.ReconcileAsync();

        var status = (await next.GetStatusAsync(group))!;
        Assert.That(status.State, Is.EqualTo("review"));
        Assert.That((await next.GetDecisionsAsync(group)).Where(check => check.Decision == CopyDecision.NeedsReview).Select(check => check.Reason),
            Is.Not.Empty.And.All.EqualTo(reason));
        Assert.That(new[] { (await next.GetVersionAsync(one.Track))!, (await next.GetVersionAsync(two.Track))! },
            Is.EqualTo(new[] { one.Version, two.Version }), "both tracks keep their files");
        Assert.That(Directory.GetFiles(fixture.Library.CollectionRoot, "*", SearchOption.AllDirectories),
            Has.Length.EqualTo(step == "file-swap-pending" ? before - 2 : before), "the copies installed for the switch are taken back");

        // The owner's word takes the place of the proof.
        Assert.That((await next.ApproveReviewAsync(group)).Switched, Is.True);
        Assert.That((await next.GetVersionAsync(two.Track))!.FileId, Is.Not.EqualTo(two.Version.FileId));
    }

    [Test]
    public async Task AnUpgradeOfAnEarlierVersionGoesToTheOwner_AndGoesOnOnceApproved()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("INSERT OR REPLACE INTO operation_grant (operation, grant_epoch, enabled) VALUES (@op, @epoch, 1)",
            ("@op", Core.Acquisition.DownloadJobStore.UpgradeOperation), ("@epoch", Epoch)));
        var decoder = new Decoder { Current = CopyVerdictTests.Audio(lufs: -20) };
        var first = fixture.Swaps(new PowerCut("file-swap-recorded"), verifier: Calibrated(decoder, fixture), audio: decoder);
        var (track, version) = await PublishAsync(fixture, first, "Song", 3);
        Assert.ThrowsAsync<OperationCanceledException>(() => first.ReplaceAsync(new(FileSwapKind.Upgrade, [Copy(fixture, track, version, "Song", 3)],
            Core.Acquisition.DownloadJobStore.UpgradeOperation, Epoch)));
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET verifier_version=3"));

        var next = fixture.Swaps(verifier: Calibrated(decoder, fixture), audio: decoder);
        await next.ReconcileAsync();
        var review = (await next.GetReviewsAsync()).Single();
        Assert.That((await next.GetVersionAsync(track))!.FileId, Is.EqualTo(version.FileId));
        Assert.That((await next.ApproveReviewAsync(review.Id)).Switched, Is.True);
    }

    [Test]
    public async Task TheComparisonIsChosenBeforeTheFilesAreDecoded()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        await GrantAsync(fixture);
        var decoder = new Decoder { Current = CopyVerdictTests.Audio(lufs: -20) };
        var swaps = fixture.Swaps(verifier: Calibrated(decoder, fixture), audio: decoder);
        var (track, version) = await PublishAsync(fixture, swaps, "Song", 3);
        decoder.Alignment = CopyVerdictTests.Agreement with { Whole = null };
        var chosen = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [Copy(fixture, track, version, "Song", 3)]) { Chosen = true });
        Assert.That(chosen.Switched, Is.True, "the owner's choice does not wait for the whole track");
        version = (await swaps.GetVersionAsync(track))!;
        using (FileSwapService.Attend((_, _) => null))
            await swaps.ReplaceAsync(Automatic(Copy(fixture, track, version, "Song", 3)));
        Assert.That(decoder.Comparisons, Is.EqualTo(new[] { (CopyComparison.Alignment, false), (CopyComparison.WholeTrack, false) }));
    }

    [Test]
    public async Task TheLyricsMoveWithACopyCutALittleEarlier()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var decoder = new Decoder { Current = CopyVerdictTests.Audio(lufs: -20), Alignment = CopyVerdictTests.OtherCut, Shift = 526 };
        var swaps = fixture.Swaps(verifier: new CopyVerifier(decoder, new Conditions(), fixture.Library.Time, NullLogger<CopyVerifier>.Instance), audio: decoder);
        var (track, version) = await PublishAsync(fixture, swaps, "Song", 3);

        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [Copy(fixture, track, version, "Song", 3)]) { Chosen = true });

        Assert.That(result.Switched, Is.True, "the same recording: nothing to ask");
        var file = (await swaps.GetVersionAsync(track))!.FileId;
        Assert.That(fixture.Library.Read(c => c.Scalar<long>("SELECT offset_ms FROM lyrics_offset WHERE file_id=@id", ("@id", file))), Is.EqualTo(526));
    }

    [TestCase(false, true, CopyDecision.SameVersion, 2)]
    [TestCase(true, true, CopyDecision.DifferentRecording, 1)]
    [TestCase(false, false, CopyDecision.DifferentRecording, 1)]
    public async Task ACopyCutALittleEarlierIsComparedOverTheWholeTrackBeforeTheOwnerIsAsked(bool missingPart, bool chosen, CopyDecision expected, int comparisons)
    {
        var decoder = new Decoder { Current = CopyVerdictTests.Audio(lufs: -20) };
        // The alignment alone measures nothing of the whole track.
        decoder.AlignmentOf = _ => CopyVerdictTests.OtherCut with
        {
            Whole = decoder.Comparisons[^1].Comparison == CopyComparison.WholeTrack ? CopyVerdictTests.OtherCut.Whole : null,
            EndShift = missingPart ? 16 : 4,
        };
        var verifier = new CopyVerifier(decoder, new Conditions(), TimeProvider.System, NullLogger<CopyVerifier>.Instance);

        var result = await verifier.VerifyAsync("a", "b", CopyVerdictTests.Track, CopyVerdictTests.Track, chosen: chosen);

        Assert.That(result.Verification.Decision, Is.EqualTo(expected));
        Assert.That(decoder.Comparisons, Has.Count.EqualTo(comparisons));
    }

    [Test]
    public async Task ACopyDecodedForItsQualityIsNotDecodedAgainForItsComparison()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var decoder = new Decoder { Kept = [] };
        var verifier = new CopyVerifier(decoder, new Conditions(), fixture.Library.Time, NullLogger<CopyVerifier>.Instance);
        Task<CopyVerificationResult> Verify(string sha, bool chosen) =>
            verifier.VerifyAsync("current", sha, CopyVerdictTests.Edition, CopyVerdictTests.Edition, chosen: chosen, candidateSha: sha);

        Assert.That(verifier.Measure("a", "a", chosen: false, default), Is.Not.Null);
        await Verify("a", chosen: false);
        Assert.That(decoder.Staged, Is.EqualTo(new[] { "a" }), "one decode serves both");
        Assert.That(decoder.Kept.Single().Freed, Is.True);
        await Verify("a", chosen: false);
        // What was decoded for the alignment alone does not do for the whole track.
        verifier.Measure("b", "b", chosen: true, default);
        await Verify("b", chosen: false);
        Assert.That(decoder.Comparisons.Select(c => c.Decoded), Is.EqualTo(new[] { true, false, false }));

        // An album does not stay in memory whole, and nothing stays after the work.
        decoder.Kept.Clear();
        foreach (var index in Enumerable.Range(0, 40)) verifier.Measure($"t{index}", $"t{index}", chosen: false, default);
        // 80 s of the fake at 38 bytes a millisecond: 16 of them fit 48 MB.
        Assert.That(decoder.Kept.Count(stream => !stream.Freed), Is.EqualTo(16));
        Assert.That(decoder.Kept.TakeLast(16).All(stream => !stream.Freed), Is.True, "the oldest go first");
        verifier.Forget();
        Assert.That(decoder.Kept.All(stream => stream.Freed), Is.True);
    }

    [Test]
    public async Task ATrackTooLongToCompareIsAskedAbout()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var decoder = new Decoder { OnCompare = () => throw new CopyTooLongException() };
        var verifier = new CopyVerifier(decoder, new Conditions(), fixture.Library.Time, NullLogger<CopyVerifier>.Instance);
        foreach (var chosen in new[] { false, true })
        {
            var result = await verifier.VerifyAsync("current", "candidate", CopyVerdictTests.Edition, CopyVerdictTests.Edition, chosen: chosen);
            Assert.That(result, Is.EqualTo(new CopyVerificationResult(new(CopyDecision.NeedsReview, CopyReason.Inconclusive), null)));
        }
    }
}
