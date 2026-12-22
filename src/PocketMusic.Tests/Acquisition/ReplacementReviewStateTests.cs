using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Tests.Analysis;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// A download candidate the copy check did not switch at once: «Ждёт проверки» with its reason,
/// «Другая запись, замены нет», the owner's decision in «Нужна проверка», and a restart while the candidate waits.
/// </summary>
public sealed class ReplacementReviewStateTests
{
    internal sealed class Conditions : IAnalysisConditions
    {
        public bool CanRead => true;
        public bool Playing => false;
        public bool Hot => false;
    }

    // 1.1: the journal's results reach the job as their own outcomes, not as an I/O error or «Other».

    [TestCase(null)]
    [TestCase(FileSwapService.IsrcConflict)]
    [TestCase(FileSwapService.RecordingConflict)]
    public void AReviewReachesTheJobAsAwaitingReviewWithItsReason(string? reason)
    {
        var result = DownloadFileReplacement.Unswitched(new FileSwapResult(7, "review", reason), track: 3);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.AwaitingReview));
            Assert.That(result.ErrorCode, Is.EqualTo(reason));
            Assert.That(result.TrackId, Is.EqualTo(3));
            Assert.That(result.IsSuccess, Is.False, "nothing is switched yet");
        });
    }

    [Test]
    public void AnotherRecordingReachesTheJobAsRejected_AndOtherResultsStayFailures()
    {
        var rejected = DownloadFileReplacement.Unswitched(new FileSwapResult(7, "cancelled", FileSwapService.DifferentRecording, 1), 3);
        var changed = DownloadFileReplacement.Unswitched(new FileSwapResult(7, "cancelled", FileSwapService.Changed, 1), 3);
        var unknown = DownloadFileReplacement.Unswitched(new FileSwapResult(7, "pending"), 3);

        Assert.Multiple(() =>
        {
            Assert.That(rejected.Outcome, Is.EqualTo(PublishOutcome.Rejected));
            Assert.That(rejected.ErrorCode, Is.EqualTo(FileSwapService.DifferentRecording));
            Assert.That((changed.Outcome, changed.ErrorCode), Is.EqualTo((PublishOutcome.Failed, PublishCodes.SourceChanged)));
            Assert.That((unknown.Outcome, unknown.ErrorCode), Is.EqualTo((PublishOutcome.Failed, PublishCodes.IoError)),
                "a row still pending is the journal's to finish");
        });
    }

    [TestCase(null, "Ждёт проверки: нет уверенности, что запись та же")]
    [TestCase(FileSwapService.IsrcConflict, "Ждёт проверки: другой ISRC")]
    [TestCase(FileSwapService.RecordingConflict, "Ждёт проверки: источник называет другую запись")]
    public void AWaitingCandidateSaysWhyAndIsNoError(string? conflict, string status)
    {
        var job = new DownloadJob
        {
            Id = 5, Kind = DownloadKind.Track, State = DownloadState.Imported, Reason = DownloadReason.AwaitingReview,
            ErrorDetail = conflict, Title = "Кукушка", Replacement = new(3, new(4, new string('a', 64)), FileSwapKind.Manual),
        };

        Assert.Multiple(() =>
        {
            Assert.That(DownloadTexts.Status(job), Is.EqualTo(status));
            Assert.That(DownloadActions.For(job), Is.EqualTo(new[] { DownloadAction.OpenReview }));
            Assert.That(DownloadTexts.ActionLabel(DownloadAction.OpenReview), Is.EqualTo("Открыть"));
            Assert.That(DownloadActions.SectionOf(job), Is.EqualTo(DownloadSection.Done), "not under «Ошибки»");
            Assert.That(DownloadStateMachine.IsUnfinished(job.State), Is.False, "not publishing any more");
            Assert.That(DownloadTexts.Announcement(job with { State = DownloadState.Publishing }, job), Is.EqualTo("„Кукушка“: " + status));
        });
    }

    [Test]
    public void AWaitingCandidateStaysListedPastTheWeekOfDone()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var old = now - TimeSpan.FromDays(20);
        var waiting = new DownloadJob { Id = 1, Kind = DownloadKind.Track, State = DownloadState.Imported, Reason = DownloadReason.AwaitingReview, FinishedAt = old };
        var done = waiting with { Id = 2, Reason = DownloadReason.ReviewKept };

        Assert.That(DownloadActions.Group([waiting, done], now).SelectMany(s => s.Jobs).Select(j => j.Id), Is.EqualTo(new[] { 1L }));
    }

    // 1.2: the final states, staging, and a restart.

    [Test]
    public async Task AnUncertainComparisonEndsTheJobAwaitingReview_AndTheTrackKeepsItsFile()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var (target, version, id) = await DownloadCandidateAsync(h);

        var job = await h.JobAsync(id);
        var review = (await h.Swaps().GetReviewsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.AwaitingReview)));
            Assert.That(job.ErrorDetail, Is.Null, "no conflict: the comparison was only not certain");
            Assert.That(DownloadTexts.Status(job), Does.StartWith("Ждёт проверки"));
            Assert.That(DownloadActions.For(job), Is.EqualTo(new[] { DownloadAction.OpenReview }));
            Assert.That(DownloadActions.SectionOf(job), Is.EqualTo(DownloadSection.Done));
            Assert.That(job.StagedFile, Is.Null);
            Assert.That(review.DownloadJobId, Is.EqualTo(id), "«Открыть» finds its row in «Нужна проверка»");
            Assert.That(File.Exists(review.Candidates.Single().StagingPath), Is.True, "the review keeps the staged copy");
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId), "the track keeps its file");
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AnotherRecordingEndsTheJobWithoutAnErrorAndLeavesStaging()
    {
        var decoder = new CopyVerificationStorageTests.Decoder
        {
            Alignment = CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 },
        };
        await using var h = await HarnessAsync(decoder);
        var target = await ReplacementTargetTests.PublishAsync(h, "Кукушка");
        var version = await ReplacementTargetTests.Version(h, target);
        var id = await SettleAutomaticAsync(h, target, version);

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.DifferentRecording)));
            Assert.That(DownloadTexts.Status(job), Is.EqualTo("Другая запись, замены нет"));
            Assert.That(DownloadActions.SectionOf(job), Is.EqualTo(DownloadSection.Done), "no error");
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.False, "the candidate leaves staging");
            Assert.That(h.Library.Count($"SELECT count(*) FROM file_swap WHERE state='cancelled' AND error_code='{FileSwapService.DifferentRecording}'"),
                Is.EqualTo(1));
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AnotherRecordingTheOwnerPressedForWaitsForTheAnswer(bool replace)
    {
        await using var h = await HarnessAsync(new CopyVerificationStorageTests.Decoder
        {
            Alignment = CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 },
        });
        var (target, version, id) = await DownloadCandidateAsync(h);

        var review = (await h.Swaps().GetReviewsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId), "nothing changes before the answer");
            Assert.That(review.DownloadJobId, Is.EqualTo(id));
            Assert.That(File.Exists(review.Candidates.Single().StagingPath), Is.True, "the copy can be listened to");
            Assert.That(PocketMusic.Texts.FileSwapTexts.Reason(review), Is.EqualTo("Похоже, это другая запись: звук отличается"));
        });

        var changes = new List<PocketMusic.Core.Library.LibraryChange>();
        h.Library.Events.Changed += (_, change) => { if (change.CopiesReplaced) changes.Add(change); };
        var result = replace ? await h.Swaps().ApproveReviewAsync(review.Id) : await h.Swaps().KeepReviewAsync(review.Id);

        Assert.That(changes.Select(change => (change.TrackIds.Single(), change.ByOwner)), Is.EqualTo(replace ? new[] { (target, true) } : []),
            "the player goes on with the new copy at once");
        Assert.Multiple(() =>
        {
            Assert.That(result.Switched, Is.EqualTo(replace));
            Assert.That(PrimaryFile(h, target), replace ? Is.Not.EqualTo(version.FileId) : Is.EqualTo(version.FileId));
        });
    }

    [Test]
    public async Task ARestartLeavesAWaitingCandidateWaiting_WithoutAnotherDownload()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var (_, _, id) = await DownloadCandidateAsync(h);
        var before = await h.JobAsync(id);
        var units = h.Engine.Units.Count;

        // A new process: the startup reconciliation, the recovery of the queue, and the executor.
        h.BuildRunner();
        await h.RepairPublisher().ReconcileAsync(CancellationToken.None);
        await h.Coordinator.ReconcileAtStartAsync();
        await h.RunAsync();

        var after = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That((after.State, after.Reason, after.UpdatedAt), Is.EqualTo((before.State, before.Reason, before.UpdatedAt)));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(units), "nothing is downloaded again");
            Assert.That(h.Library.Read(c => c.Scalar<string>($"SELECT state FROM file_swap WHERE download_job_id={id}")), Is.EqualTo("review"));
        });
    }

    [Test]
    public async Task AProcessKilledAfterTheJournalTookTheReviewEndsAwaitingReviewAtTheStart()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var target = await ReplacementTargetTests.PublishAsync(h, "Кукушка");
        var version = await ReplacementTargetTests.Version(h, target);
        var (id, staged) = await VerifiedCandidateAsync(h, target, version);
        Assert.ThrowsAsync<SimulatedCrash>(async () =>
            await h.RepairPublisher(new ThrowingCrashPoint("file-swap-recorded")).PublishAsync(await h.JobAsync(id), staged));
        Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Publishing), "killed before the job heard of the review");

        h.BuildRunner();
        await h.RepairPublisher().ReconcileAsync(CancellationToken.None);
        await h.Coordinator.ReconcileAtStartAsync();
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.AwaitingReview)));
            Assert.That(h.Engine.Units, Is.Empty, "no download again");
            Assert.That(File.Exists(staged), Is.True);
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId));
        });
    }

    [Test]
    public async Task ClearingDoneKeepsAWaitingCandidateAndItsStagedCopy()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var (_, _, id) = await DownloadCandidateAsync(h);
        var staged = (await h.Swaps().GetReviewsAsync()).Single().Candidates.Single().StagingPath;

        await h.Coordinator.ClearDoneAsync();
        await h.Coordinator.RemoveAsync([id]);

        Assert.That(File.Exists(staged), Is.True, "«Нужна проверка» still decides about the staged copy");
    }

    [Test]
    public async Task AnIsrcConflictFoundByTheCheckIsKeptOnTheJob()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var target = await PublishWithIsrcConflictAsync(h.Safety);
        var version = await ReplacementTargetTests.Version(h, target);
        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, ReplacementTargetTests.Candidate("better")))!.Value;
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.Reason, job.ErrorDetail),
                Is.EqualTo((DownloadState.Imported, DownloadReason.AwaitingReview, FileSwapService.IsrcConflict)));
            Assert.That(DownloadTexts.Status(job), Is.EqualTo("Ждёт проверки: другой ISRC"));
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId));
        });
    }

    [Test]
    public async Task ARepeatedRequestFindsTheCandidateThatWaitsForReview()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var (target, version, id) = await DownloadCandidateAsync(h);

        var again = await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, ReplacementTargetTests.Candidate("other"));
        await h.RunAsync();

        Assert.Multiple(() =>
        {
            Assert.That(again, Is.EqualTo(id));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(1), "no second transfer");
        });
    }

    [Test]
    public async Task CancellingARowReadBeforeItWentToReviewKeepsTheStagedCopy()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var (_, _, id) = await DownloadCandidateAsync(h);
        var review = (await h.Swaps().GetReviewsAsync()).Single();

        // The row on screen still offered «Отменить»; the job is «Ждёт проверки» by now.
        await h.Coordinator.CancelAsync(id);

        var open = await h.Swaps().GetReviewsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(review.Candidates.Single().StagingPath), Is.True);
            Assert.That(open.Single().Id, Is.EqualTo(review.Id), "the review stays open");
        });
        Assert.That((await h.Swaps().ApproveReviewAsync(review.Id)).Switched, Is.True, "and can still replace the file");
    }

    [Test]
    public async Task AKilledProcessReadsTheRejectionAgainWithoutComparing_AndStagingGoes()
    {
        var compared = 0;
        var decoder = new CopyVerificationStorageTests.Decoder
        {
            Alignment = CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 },
            OnCompare = () => compared++,
        };
        await using var h = await HarnessAsync(decoder);
        var target = await ReplacementTargetTests.PublishAsync(h, "Кукушка");
        var version = await ReplacementTargetTests.Version(h, target);
        var (id, staged) = await VerifiedCandidateAsync(h, target, version);
        await NobodyPressedAsync(h, id);
        Assert.ThrowsAsync<SimulatedCrash>(async () =>
            await h.RepairPublisher(new ThrowingCrashPoint("file-swap-rejected")).PublishAsync(await h.JobAsync(id), staged));
        Assert.That(((await h.JobAsync(id)).State, compared), Is.EqualTo((DownloadState.Publishing, 1)));
        await NobodyPressedAsync(h, id, automatic: false);

        h.BuildRunner();
        await h.RepairPublisher().ReconcileAsync(CancellationToken.None);
        await h.Coordinator.ReconcileAtStartAsync();
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.DifferentRecording)));
            Assert.That(compared, Is.EqualTo(1), "the journal's verdict is read, not made again");
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.False);
            Assert.That(job.StagedFile, Is.Null);
            Assert.That(h.Engine.Units, Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true, Description = "the replacements cannot be settled: the downloads do not wait for them")]
    public async Task ARejectedCandidateWhoseStagingCouldNotBeDeletedLeavesAtTheNextStart(bool replacementsFail)
    {
        var decoder = new CopyVerificationStorageTests.Decoder
        {
            Alignment = CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 },
        };
        await using var h = await HarnessAsync(decoder);
        var target = await ReplacementTargetTests.PublishAsync(h, "Кукушка");
        var version = await ReplacementTargetTests.Version(h, target);
        h.Files.FailDelete = _ => true;
        var id = await SettleAutomaticAsync(h, target, version);

        var failed = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That((failed.State, failed.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.DifferentRecording)), "no error");
            Assert.That(failed.StagedFile, Is.Not.Null, "the path is kept for the next attempt");
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.True);
        });

        h.Files.FailDelete = null;
        h.BuildRunner();
        if (replacementsFail)
        {
            var swaps = h.Safety.Swaps();
            await h.Library.Writer.ExecuteAsync(c => c.Execute("ALTER TABLE file_swap RENAME TO file_swap_away"));
            await new Core.DataSafety.Reconciliation.Reconciler(h.Safety.Journal, h.Safety.Publisher, h.Safety.Files, h.Library.Storage,
                h.Library.Log.For<Core.DataSafety.Reconciliation.Reconciler>(), downloadRepairs: h.RepairPublisher(), swaps: swaps).ReconcileAsync(default);
        }
        else await h.RepairPublisher().ReconcileAsync(CancellationToken.None);

        var swept = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.False);
            Assert.That(swept.StagedFile, Is.Null);
        });
    }

    // 1.3: the owner's decision updates the row.

    [Test]
    public async Task ADecisionMadeBeforeTheRowWentToReviewShowsOnTheRow()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var target = await ReplacementTargetTests.PublishAsync(h, "Кукушка");
        var version = await ReplacementTargetTests.Version(h, target);
        var (id, staged) = await VerifiedCandidateAsync(h, target, version);
        var replacement = h.RepairPublisher();
        var result = await replacement.PublishAsync(await h.JobAsync(id), staged);
        Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.AwaitingReview));

        // The review is on screen before the job heard of it, and the owner accepts it at once.
        Assert.That((await h.Swaps().ApproveReviewAsync((await h.Swaps().GetReviewsAsync()).Single().Id)).Switched, Is.True);
        await h.Coordinator.SettleReviewsAsync();
        Assert.That(await replacement.SettleAsync(await h.JobAsync(id), result), Is.True);

        Assert.That((await h.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.ReviewReplaced));
    }

    [Test]
    public async Task AnAcceptedSwitchTheJournalFinishesInTheBackgroundShowsOnTheRow()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var (target, version, id) = await DownloadCandidateAsync(h);
        var review = (await h.Swaps().GetReviewsAsync()).Single();
        // The owner accepted, and the process ended before the switch: the replacement is pending.
        Assert.ThrowsAsync<SimulatedCrash>(async () =>
            await h.Swaps(new ThrowingCrashPoint("file-swap-reserved")).ApproveReviewAsync(review.Id));
        await h.Coordinator.SettleReviewsAsync();
        Assert.That((await h.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.AwaitingReview), "the switch is still under way");

        // The journal finishes it on its own (a reconciliation after a lease, the trash purger), with no screen open.
        var swaps = h.Swaps();
        h.RepairPublisher(swaps: swaps).Listen();
        await swaps.ReconcileAsync();

        await DownloadHarness.WaitUntilAsync(() => h.JobAsync(id).Result.Reason == DownloadReason.ReviewReplaced, "the row shows «Заменено»");
        Assert.That(PrimaryFile(h, target), Is.Not.EqualTo(version.FileId));
    }

    [Test]
    public async Task ReplaceInNeedsReviewShowsReplacedOnTheRow()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var (target, version, id) = await DownloadCandidateAsync(h);
        var review = (await h.Swaps().GetReviewsAsync()).Single();
        await h.Coordinator.SettleReviewsAsync();
        Assert.That((await h.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.AwaitingReview), "no decision yet");

        Assert.That((await h.Swaps().ApproveReviewAsync(review.Id)).Switched, Is.True);
        await h.Coordinator.SettleReviewsAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.ReviewReplaced)));
            Assert.That(DownloadTexts.Status(job), Is.EqualTo("Заменено"));
            Assert.That(DownloadActions.For(job).First(), Is.EqualTo(DownloadAction.Open));
            Assert.That(PrimaryFile(h, target), Is.Not.EqualTo(version.FileId));
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.False);
        });
    }

    [Test]
    public async Task KeepInNeedsReviewShowsThePreviousFileKept()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var (target, version, id) = await DownloadCandidateAsync(h);
        var review = (await h.Swaps().GetReviewsAsync()).Single();
        var staged = review.Candidates.Single().StagingPath;
        var changes = 0;
        var swaps = h.Swaps();
        swaps.ReviewsChanged += () => changes++;

        var kept = await swaps.KeepReviewAsync(review.Id);
        await h.Coordinator.SettleReviewsAsync();

        var job = await h.JobAsync(id);
        var reviews = await swaps.GetReviewsAsync();
        Assert.Multiple(() =>
        {
            Assert.That((kept.State, kept.Reason), Is.EqualTo(("cancelled", FileSwapService.Kept)));
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(reviews, Is.Empty);
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.ReviewKept)));
            Assert.That(DownloadTexts.Status(job), Is.EqualTo("Оставлен прежний файл"));
            Assert.That(File.Exists(staged), Is.False, "the staged copy goes");
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.False);
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId));
        });
    }

    [Test]
    public async Task AnExpiredReviewShowsThePreviousFileKeptAfterTheStart()
    {
        await using var h = await HarnessAsync(CopyVerificationStorageTests.Decoder.Doubtful());
        var (_, _, id) = await DownloadCandidateAsync(h);

        h.Library.Time.Advance(TimeSpan.FromDays(30));
        await h.Swaps().ReconcileAsync();
        await h.RepairPublisher().ReconcileAsync(CancellationToken.None);

        Assert.That((await h.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.ReviewKept));
    }

    /// <summary>
    /// Publishes a track whose file tags carry one ISRC while the library records another: the copy check then sends every
    /// candidate to «Нужна проверка» with an ISRC conflict.
    /// </summary>
    /// <param name="data">
    /// The library and journal.
    /// </param>
    /// <returns>
    /// The track.
    /// </returns>
    internal static async Task<long> PublishWithIsrcConflictAsync(DataSafetyFixture data)
    {
        var staged = data.Stage("Кукушка");
        var tags = new ATL.Track(staged) { ISRC = "SUA018900006" };
        Assert.That(tags.Save(), Is.True);
        var published = await data.Publisher.PublishAsync(data.Share(staged));
        var track = published.TrackId!.Value;
        await data.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE recording SET isrc='GBAYE2600001' WHERE id=(SELECT recording_id FROM track WHERE id=@track)", ("@track", track)));
        return track;
    }

    private static async Task<DownloadHarness> HarnessAsync(CopyVerificationStorageTests.Decoder decoder)
    {
        var h = await DownloadHarness.CreateAsync();
        h.SwapAudio = decoder;
        h.SwapVerifier = new CopyVerifier(decoder, new Conditions(), h.Library.Time, NullLogger<CopyVerifier>.Instance);
        h.BuildRunner();
        return h;
    }

    // A manual candidate downloaded by the executor and handed to the journal, which compares the copies.
    private static async Task<(long Target, FileSwapVersion Version, long Id)> DownloadCandidateAsync(DownloadHarness h)
    {
        var target = await ReplacementTargetTests.PublishAsync(h, "Кукушка");
        var version = await ReplacementTargetTests.Version(h, target);
        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, ReplacementTargetTests.Candidate("better")))!.Value;
        await h.RunAsync();
        return (target, version, id);
    }

    // A copy of «Заменять автоматически».
    private static Task NobodyPressedAsync(DownloadHarness h, long id, bool automatic = true) =>
        h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET auto_replace=@a WHERE id=@id", ("@a", automatic), ("@id", id)));

    // The executor of the owner's downloads leaves such a copy to the work without a press: here its last step runs by itself.
    private static async Task<long> SettleAutomaticAsync(DownloadHarness h, long target, FileSwapVersion version)
    {
        var (id, staged) = await VerifiedCandidateAsync(h, target, version);
        await NobodyPressedAsync(h, id);
        var publisher = h.RepairPublisher();
        var job = await h.JobAsync(id);
        Assert.That(await publisher.SettleAsync(job, await publisher.PublishAsync(job, staged)), Is.True);
        // An earlier version refused the copies of the owner the same way: from here on the job is one of those.
        await NobodyPressedAsync(h, id, automatic: false);
        return id;
    }

    private static async Task<(long Id, string Staged)> VerifiedCandidateAsync(DownloadHarness h, long target, FileSwapVersion version)
    {
        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, ReplacementTargetTests.Candidate("better")))!.Value;
        var folder = h.StagingOf(id);
        Directory.CreateDirectory(folder);
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(folder, "better.f251.webm"));
        await h.Store.ApplyAsync(id, DownloadTrigger.Start);
        await h.Store.ApplyAsync(id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = staged });
        await h.Store.ApplyAsync(id, DownloadTrigger.Verified);
        return (id, staged);
    }

    private static long PrimaryFile(DownloadHarness h, long track) => h.Library.Read(c => c.Scalar<long>(
        "SELECT file_id FROM track_file WHERE track_id=@track AND is_primary=1", ("@track", track)));
}
