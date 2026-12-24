using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Settings;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.DataSafety;

public sealed class FileSwapTests
{
    [TestCase("file-swap-recorded", 1, false)]
    [TestCase("file-swap-reserved", 1, false)]
    [TestCase("file-swap-before-copy", 1, false)]
    [TestCase("file-swap-copied", 1, false)]
    [TestCase("file-swap-renamed", 1, false)]
    [TestCase("file-swap-pending", 1, false)]
    [TestCase("file-swap-switch-member", 1, false)]
    [TestCase("file-swap-switched", 1, true)]
    [TestCase("file-swap-copied", 2, true)]
    [TestCase("file-swap-renamed", 2, true)]
    [TestCase("file-swap-before-retire-delete", 1, true)]
    [TestCase("file-swap-retire-deleted", 1, true)]
    [TestCase("file-swap-retired", 1, true)]
    [TestCase("file-swap-done", 1, true)]
    public async Task RestartFinishesEachDurableStepWithTwoWholeCopies(string step, int occurrence, bool committed)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps(new AtStep(step, () => throw new SimulatedCrash(step), occurrence));
        var track = await PrepareAsync(fixture, swaps, "One");
        Assert.ThrowsAsync<SimulatedCrash>(() => swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate])));
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(committed ? track.NewHash : track.OldHash));
        Assert.That(File.Exists(Primary(fixture, track).Path), Is.True);

        fixture.Restart();
        await Reconciler(fixture, fixture.Swaps()).ReconcileAsync(default);
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
        Assert.That(fixture.Files.ComputeSha256(Primary(fixture, track).Path), Is.EqualTo(track.NewHash));
        Assert.That(fixture.Files.ComputeSha256(ArchivedPath(fixture, track)), Is.EqualTo(track.OldHash));
        Assert.That(fixture.TrackCount(), Is.EqualTo(1));
        Assert.That(IsStaged(track), Is.False);
        Assert.That(fixture.LibraryFiles(), Is.EqualTo(new[] { Primary(fixture, track).Path }));
    }

    [TestCase("CREATE TRIGGER broken_row BEFORE UPDATE ON file_swap WHEN OLD.id={0} BEGIN SELECT RAISE(ABORT, 'damaged'); END")]
    [TestCase("UPDATE file_swap SET candidate_cutoff_hz=16000, candidate_transcode_confidence='?' WHERE id={0}", Description = "the row does not even read")]
    [TestCase("UPDATE file_swap SET candidate_cutoff_hz=16000, candidate_transcode_confidence='99999999999' WHERE id={0}", Description = "nor fits a number")]
    public async Task OneReplacementThatCannotBeSettledHoldsNeitherTheOthersNorTheStart(string damage)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps(new ThrowingCrashPoint("file-swap-pending"));
        var stuck = await PrepareAsync(fixture, swaps, "Stuck");
        var other = await PrepareAsync(fixture, swaps, "Other");
        Assert.ThrowsAsync<SimulatedCrash>(() => swaps.ReplaceAsync(new(FileSwapKind.Manual, [stuck.Candidate])));
        Assert.ThrowsAsync<SimulatedCrash>(() => swaps.ReplaceAsync(new(FileSwapKind.Manual, [other.Candidate])));
        var first = fixture.Library.Read(c => c.Scalar<long>("SELECT MIN(id) FROM file_swap"));
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute(string.Format(System.Globalization.CultureInfo.InvariantCulture, damage, first)));

        fixture.Restart();
        var reconciler = Reconciler(fixture, fixture.Swaps());
        await reconciler.ReconcileAsync(default);

        Assert.That(reconciler.IsComplete, Is.True, "new publications do not wait for the damaged row");
        Assert.That(Primary(fixture, stuck).Hash, Is.EqualTo(stuck.OldHash));
        Assert.That(Primary(fixture, other).Hash, Is.EqualTo(other.NewHash));
    }

    [Test]
    public async Task RepeatedReplacementNumbersTheNameFromItsBaseAndKeepsTheOwnersNumber()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Again");
        var owners = await PrepareAsync(fixture, swaps, "Take (2)");
        var folder = Path.GetDirectoryName(track.OldPath)!;
        var stem = Path.GetFileNameWithoutExtension(track.OldPath);
        var extension = Path.GetExtension(track.OldPath);

        await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate, owners.Candidate]));
        Assert.That(Primary(fixture, track).Path, Is.EqualTo(Path.Combine(folder, $"{stem} (2){extension}")));
        var ownersStem = Path.GetFileNameWithoutExtension(owners.OldPath);
        Assert.That(Primary(fixture, owners).Path, Is.EqualTo(Path.Combine(Path.GetDirectoryName(owners.OldPath)!, $"{ownersStem} (2){extension}")));

        var version = (await swaps.GetVersionAsync(track.Id))!;
        await swaps.ReplaceAsync(new(FileSwapKind.Manual, [new(track.Id, version, fixture.Stage("Newer Again"))]));
        Assert.That(Primary(fixture, track).Path, Is.EqualTo(Path.Combine(folder, $"{stem} (3){extension}")));
    }

    [Test]
    public async Task RestartReplacesAPartialCopyFromStaging()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Partial");
        fixture.Files.CrashMidCopy = true;
        Assert.ThrowsAsync<SimulatedCrash>(() => swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate])));

        fixture.Restart();
        await Reconciler(fixture, fixture.Swaps()).ReconcileAsync(default);
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
        Assert.That(fixture.Files.ComputeSha256(ArchivedPath(fixture, track)), Is.EqualTo(track.OldHash));
    }

    [Test]
    public async Task EveryRenameInTheCollectionStaysInOneFolderAsTheAndroidProviderRequires()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Provider");
        var renames = new List<(string From, string To)>();
        fixture.Files.BeforeMove = (from, to) => renames.Add((from, to));

        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        Assert.That(result.Switched, Is.True);
        Assert.That(ArchivedPath(fixture, track), Does.StartWith(Path.Combine(fixture.Library.CollectionRoot, ".trash")));
        Assert.That((await swaps.UndoAsync(result.Id)).Switched, Is.True);
        Assert.That(Primary(fixture, track).Path, Is.EqualTo(track.OldPath));
        Assert.That(fixture.Files.ComputeSha256(track.OldPath), Is.EqualTo(track.OldHash));

        // A move from Library/ to .trash/ and back would be refused by the document provider of the collection.
        Assert.That(renames, Is.Not.Empty);
        Assert.That(renames.All(rename => Path.GetDirectoryName(rename.From) == Path.GetDirectoryName(rename.To)), Is.True);
    }

    [Test]
    public async Task AnAlbumIsHashedAndCopiedWhileTheWriterStaysFree()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var album = await PrepareAlbumAsync(fixture, swaps);
        var blocked = 0;
        // Inside a writer transaction this probe could not run until the transaction ends.
        void Probe()
        {
            if (!fixture.Library.Writer.ExecuteAsync(_ => 0).Wait(TimeSpan.FromSeconds(2))) Interlocked.Increment(ref blocked);
        }
        fixture.Files.HashHook = _ => Probe();
        fixture.Files.CopyHook = Probe;

        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, album.Select(t => t.Candidate).ToArray()));
        fixture.Files.HashHook = null;
        fixture.Files.CopyHook = null;

        Assert.That(result.State, Is.EqualTo("done"));
        Assert.That(album.Count(t => Primary(fixture, t).Hash == t.NewHash), Is.EqualTo(12));
        Assert.That(album.All(t => File.Exists(ArchivedPath(fixture, t))), Is.True);
        Assert.That(blocked, Is.Zero, "no file is hashed or copied inside a writer transaction");
    }

    [Test]
    public async Task OutOfSpaceKeepsTheOriginalAndReplaysWhenSpaceIsAvailable()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Space");
        fixture.Files.FreeSpace = new FileInfo(track.Candidate.StagingPath).Length;
        var pending = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        Assert.That(pending.Reason, Is.EqualTo(PublishCodes.NoSpace));
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.OldHash));
        Assert.That(fixture.LibraryFiles(), Is.EqualTo(new[] { track.OldPath }));
        fixture.Files.FreeSpace = null;
        await swaps.ReconcileAsync();
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
    }

    [Test]
    public async Task ACrashAfterCancellingLeavesTheNewPathReservedUntilCleanup()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps(new AtStep("file-swap-cancelled", () => throw new SimulatedCrash("cancelled")));
        var track = await PrepareAsync(fixture, swaps, "Cancel");
        fixture.Files.AfterMove = (_, _) =>
        {
            fixture.Files.AfterMove = null;
            File.AppendAllText(track.OldPath, "Owner change");
        };
        Assert.ThrowsAsync<SimulatedCrash>(() => swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate])));
        Assert.That(fixture.LibraryFiles(), Has.Count.EqualTo(2));

        await fixture.Library.Scanner.ScanAsync(ScanScope.Full);
        Assert.That(fixture.TrackCount(), Is.EqualTo(1));
        await Reconciler(fixture, fixture.Swaps()).ReconcileAsync(default);
        Assert.That(fixture.LibraryFiles(), Is.EqualTo(new[] { track.OldPath }));
        Assert.That(IsStaged(track), Is.False);
    }

    [TestCase("edit")]
    [TestCase("trash")]
    [TestCase("replace")]
    public async Task ChangeBeforeTheCommitCancelsTheCandidate(string change)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps(new ThrowingCrashPoint("file-swap-pending"));
        var track = await PrepareAsync(fixture, swaps, "Race");
        Assert.ThrowsAsync<SimulatedCrash>(() => swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate])));
        var replacement = fixture.Swaps();
        var expected = track.OldHash;
        switch (change)
        {
            case "edit":
                File.AppendAllText(track.OldPath, "Owner's edit");
                expected = fixture.Files.ComputeSha256(track.OldPath);
                break;
            case "trash":
                await fixture.Library.Commands.TrashTracksAsync([track.Id]);
                break;
            case "replace":
                var stage = fixture.Stage("Owner's replacement");
                Assert.That((await replacement.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate with { StagingPath = stage }]))).Switched, Is.True);
                expected = Primary(fixture, track).Hash;
                break;
        }

        await Reconciler(fixture, replacement).ReconcileAsync(default);
        Assert.That(fixture.Library.Count("SELECT count(*) FROM file_swap WHERE state='cancelled' AND error_code='track_changed'"), Is.EqualTo(1));
        Assert.That(fixture.Files.ComputeSha256(Primary(fixture, track).Path), Is.EqualTo(expected));
        Assert.That(IsStaged(track), Is.False);
        if (change == "trash")
            Assert.That(fixture.Library.Count("SELECT count(*) FROM track WHERE state='trashed'"), Is.EqualTo(1));
    }

    [TestCase(null, false, false)]
    [TestCase(null, true, false)]
    [TestCase("file-swap-pending", false, false)]
    [TestCase("file-swap-pending", true, false)]
    [TestCase("file-swap-switch-member", false, false)]
    [TestCase("file-swap-switched", false, false)]
    [TestCase(null, true, true)]
    public async Task AlbumCommitUsesAllVersionsAndOneUndo(string? interruption, bool changeThird, bool import)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        Track[] album = [];
        var swaps = fixture.Swaps(interruption is { } step ? new ThrowingCrashPoint(step)
            : changeThird ? new AtStep("file-swap-pending", () => EditThird()) : null);
        album = await PrepareAlbumAsync(fixture, swaps);
        var request = new FileSwapRequest(import ? FileSwapKind.Import : FileSwapKind.Manual, album.Select(t => t.Candidate).ToArray());

        if (interruption is not null)
        {
            Assert.ThrowsAsync<SimulatedCrash>(() => swaps.ReplaceAsync(request));
            var committed = interruption == "file-swap-switched";
            Assert.That(album.Count(t => Primary(fixture, t).Hash == t.NewHash), Is.EqualTo(committed ? 12 : 0));
            if (changeThird) EditThird();
        }
        else
        {
            await swaps.ReplaceAsync(request);
        }

        fixture.Restart();
        swaps = fixture.Swaps();
        await Reconciler(fixture, swaps).ReconcileAsync(default);
        Assert.That(album.Count(t => Primary(fixture, t).Hash == t.NewHash), Is.EqualTo(changeThird ? 0 : 12));
        var group = Group(fixture);
        if (changeThird)
        {
            Assert.That(fixture.LibraryFiles(), Has.Count.EqualTo(12));
            Assert.That(album.Count(IsStaged), Is.EqualTo(import ? 12 : 0));
            Assert.That(fixture.Library.Count("SELECT error_position FROM file_swap WHERE parent_id IS NULL"), Is.EqualTo(3));
            if (import)
            {
                var review = (await swaps.GetReviewsAsync()).Single();
                Assert.That(review.Status.Reason, Is.EqualTo(FileSwapService.Changed));
                var revised = new Dictionary<long, FileSwapVersion>();
                foreach (var t in album) revised[t.Id] = (await swaps.GetVersionAsync(t.Id))!;
                Assert.That((await swaps.ApproveReviewAsync(review.Id, revised)).Switched, Is.True);
                Assert.That(album.Count(t => Primary(fixture, t).Hash == t.NewHash), Is.EqualTo(12));
            }
        }
        else
        {
            Assert.That((await swaps.UndoAsync(group)).Switched, Is.True);
            Assert.That(album.Count(t => Primary(fixture, t).Hash == t.OldHash), Is.EqualTo(12));
            Assert.That(fixture.Library.Count("SELECT count(*) FROM file_swap WHERE parent_id IS NULL AND undo_of IS NOT NULL"), Is.EqualTo(1));
        }

        void EditThird()
        {
            var path = album[2].OldPath;
            File.AppendAllText(path, "New tags");
            fixture.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256=@sha WHERE path=@path",
                ("@sha", fixture.Files.ComputeSha256(path)), ("@path", path))).GetAwaiter().GetResult();
        }
    }

    [TestCase("approve")]
    [TestCase("stale")]
    [TestCase("expire")]
    [TestCase("expire-import")]
    [TestCase("add-as-new")]
    public async Task AGroupInReviewOwnsAllStagingUntilDecisionOrExpiry(string decision)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var album = await PrepareAlbumAsync(fixture, swaps);
        var candidates = album.Select((track, i) => track.Candidate with { NeedsReview = i == 6 }).ToArray();
        var import = decision is "expire-import" or "add-as-new";
        var waiting = await swaps.ReplaceAsync(new(import ? FileSwapKind.Import : FileSwapKind.Manual, candidates));
        Assert.That(waiting.State, Is.EqualTo("review"));
        Assert.That((await swaps.GetReviewsAsync()).Single().Candidates, Has.Count.EqualTo(12));
        Assert.That(album.All(IsStaged), Is.True);
        Assert.That(fixture.LibraryFiles(), Has.Count.EqualTo(12));
        Assert.That((await new SharingIndex(fixture.Library.Database).ReadAsync()).Count, Is.EqualTo(12));

        fixture.Library.Time.Advance(TimeSpan.FromDays(29));
        await swaps.ReconcileAsync();
        Assert.That(album.All(IsStaged), Is.True);
        if (decision is "expire" or "expire-import")
        {
            fixture.Library.Time.Advance(TimeSpan.FromDays(1));
            await Reconciler(fixture, swaps).ReconcileAsync(default);
            Assert.That(await swaps.GetStatusAsync(waiting.Id), Is.EqualTo(new FileSwapResult(waiting.Id, "expired", "review_expired")));
        }
        else if (decision == "add-as-new")
        {
            Assert.That((await swaps.AddReviewAsNewAsync(waiting.Id)).State, Is.EqualTo("done"));
        }
        else
        {
            if (decision == "stale") File.AppendAllText(album[2].OldPath, "Actual manual edit");
            var result = await swaps.ApproveReviewAsync(waiting.Id);
            Assert.That(result.Switched, Is.EqualTo(decision == "approve"));
            if (decision == "stale") Assert.That(result.TrackPosition, Is.EqualTo(3));
        }
        Assert.That(album.Any(IsStaged), Is.False);
        Assert.That(fixture.Library.Count("SELECT count(DISTINCT added_track_id) FROM file_swap"), Is.EqualTo(import ? 12 : 0),
            "every candidate published as new has its own track");
        Assert.That(album.Count(t => Primary(fixture, t).Hash == t.NewHash), Is.EqualTo(decision == "approve" ? 12 : 0));
        Assert.That(fixture.TrackCount(), Is.EqualTo(import ? 24 : 12));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnImportCandidateAlreadyInTheLibraryIsRecordedWithTheTrackThatHoldsIt(bool expire)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Imported again");
        var other = await PrepareAsync(fixture, swaps, "Already here");
        var staging = Path.Combine(fixture.Directories.StagingDirectory, "copy-of-other.mp3");
        File.Copy(other.OldPath, staging);
        var waiting = await swaps.ReplaceAsync(new(FileSwapKind.Import,
            [track.Candidate with { StagingPath = staging, NeedsReview = true }]));
        var tracks = fixture.TrackCount();

        FileSwapResult? result;
        if (expire)
        {
            fixture.Library.Time.Advance(TimeSpan.FromDays(30));
            await swaps.ReconcileAsync();
            result = await swaps.GetStatusAsync(waiting.Id);
        }
        else result = await swaps.AddReviewAsNewAsync(waiting.Id);

        Assert.That(result!.State, Is.EqualTo(expire ? "expired" : "done"));
        Assert.That(fixture.Library.Count("SELECT added_track_id FROM file_swap"), Is.EqualTo(other.Id));
        Assert.That(fixture.TrackCount(), Is.EqualTo(tracks), "the bytes are not published a second time");
        Assert.That(File.Exists(staging), Is.False);
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.OldHash));
    }

    [Test]
    public async Task ACommittedRevocationRemovesTheStagedReviewWithoutAnotherReconciliation()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var grants = new ExternalServices(new MemorySettings(), fixture.Library.Writer);
        await grants.CoverPermissionsReady;
        var swaps = fixture.Swaps(grants: grants);
        var track = await PrepareAsync(fixture, swaps, "Revoked review");
        var waiting = await swaps.ReplaceAsync(new(FileSwapKind.Upgrade, [track.Candidate with { NeedsReview = true }], "CoverFromSources", 0));
        Assert.That(waiting.State, Is.EqualTo("review"));
        var changed = new TaskCompletionSource();
        swaps.ReviewsChanged += () => changed.TrySetResult();

        await grants.SetCoverFromSourcesAsync(false);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(await swaps.GetReviewsAsync(), Is.Empty);
        Assert.That(await swaps.GetStatusAsync(waiting.Id), Is.EqualTo(new FileSwapResult(waiting.Id, "cancelled", FileSwapService.Revoked)));
        Assert.That(IsStaged(track), Is.False);
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.OldHash));
    }

    [Test]
    public async Task ADownloadedReviewExpiresWithoutCollectionAccessAndShowsItsExpiryUntilDismissed()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Expired review");
        var waiting = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate with { NeedsReview = true }]));
        fixture.Library.Storage.HasCollectionAccess = false;
        fixture.Library.Time.Advance(TimeSpan.FromDays(30));

        await swaps.ReconcileAsync();

        Assert.That(IsStaged(track), Is.False, "private staging does not wait for collection access");
        var expired = (await swaps.GetReviewsAsync()).Single();
        Assert.That(expired.Status, Is.EqualTo(new FileSwapResult(waiting.Id, "expired", "review_expired")));
        Assert.That(expired.Title, Is.EqualTo("Expired review"));
        await swaps.DismissReviewAsync(waiting.Id);
        Assert.That(await swaps.GetReviewsAsync(), Is.Empty);
        fixture.Library.Storage.HasCollectionAccess = true;
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.OldHash));
    }

    [Test]
    public async Task SharedBytesStayPlayableOnAnotherTrackThroughoutPurgeAndUndo()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Shared");
        var shared = await LinkAnotherTrackAsync(fixture, track);
        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        Assert.That(Primary(fixture, shared).Path, Is.EqualTo(track.OldPath));
        Assert.That(File.Exists(track.OldPath), Is.True);
        Assert.That(fixture.Library.Read(swaps.ReadTrash), Is.Empty);
        var purger = Purger(fixture, swaps);
        Assert.That((await purger.EmptyTrashAsync()).DeletedFiles, Is.Zero);
        Assert.That((await swaps.UndoAsync(result.Id)).Switched, Is.True);
        Assert.That(Primary(fixture, track), Is.EqualTo(Primary(fixture, shared)));
        Assert.That(fixture.Files.ComputeSha256(track.OldPath), Is.EqualTo(track.OldHash));
    }

    [Test]
    public async Task UndoAfterTheSharedFileWasRenamedRestoresOnlyTheLinkAtItsCurrentPath()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Shared renamed");
        var shared = await LinkAnotherTrackAsync(fixture, track);
        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        var renamed = Path.Combine(Path.GetDirectoryName(track.OldPath)!, "Renamed by the owner.mp3");
        File.Move(track.OldPath, renamed);
        await fixture.Library.Scanner.ScanAsync(ScanScope.Full);
        Assert.That(ArchivedPath(fixture, track), Is.EqualTo(renamed), "the scanner kept the file ID");

        Assert.That((await swaps.UndoAsync(result.Id)).Switched, Is.True);

        Assert.That(Primary(fixture, track).Path, Is.EqualTo(renamed));
        Assert.That(Primary(fixture, shared).Path, Is.EqualTo(renamed));
        Assert.That(File.Exists(track.OldPath), Is.False, "the bytes are not copied back to the original name");
        Assert.That(fixture.LibraryFiles(), Is.EqualTo(new[] { renamed }));
        Assert.That(fixture.TrackCount(), Is.EqualTo(2));
    }

    [Test]
    public async Task AlbumUndoRestoresTheSameArchivedFileToTwoOriginalLinks()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var first = await PrepareAsync(fixture, swaps, "Shared album geometry");
        var second = await LinkAnotherTrackAsync(fixture, first);
        var replacement = await swaps.ReplaceAsync(new(FileSwapKind.Manual,
            [first.Candidate, new(second, first.Candidate.Expected, fixture.Stage("Second new copy"))]));
        Assert.That(replacement.Switched, Is.True);
        Assert.That(File.Exists(first.OldPath), Is.False);
        Assert.That((await swaps.UndoAsync(replacement.Id)).Switched, Is.True);
        Assert.That(Primary(fixture, first), Is.EqualTo(Primary(fixture, second)));
        Assert.That(fixture.Files.ComputeSha256(first.OldPath), Is.EqualTo(first.OldHash));
        Assert.That(fixture.LibraryFiles(), Is.EqualTo(new[] { first.OldPath }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AccessLostBeforeOrAfterSwitchWaitsForStartupReconciliation(bool afterCommit)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var point = afterCommit ? "file-swap-switched" : "file-swap-pending";
        var swaps = fixture.Swaps(new AtStep(point, () => fixture.Library.Storage.HasCollectionAccess = false));
        var track = await PrepareAsync(fixture, swaps, "Access");
        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        Assert.That(result.Reason, Is.EqualTo(FileSwapService.Access));
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(afterCommit ? track.NewHash : track.OldHash));
        Assert.That(File.Exists(track.OldPath), Is.True);

        var recovery = Reconciler(fixture, fixture.Swaps());
        await recovery.ReconcileAsync(default);
        Assert.That(recovery.IsComplete, Is.False);
        fixture.Library.Storage.HasCollectionAccess = true;
        await recovery.ReconcileAsync(default);
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
        Assert.That(fixture.Files.ComputeSha256(ArchivedPath(fixture, track)), Is.EqualTo(track.OldHash));
    }

    [Test]
    public async Task AReadyProcessReconcilesPendingSwapsWhenCollectionAccessReturns()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var library = fixture.Library;
        var swaps = fixture.Swaps(new AtStep("file-swap-pending", () =>
        {
            library.Storage.HasCollectionAccess = false;
            library.Storage.RaiseChanged();
        }));
        var reconciler = Reconciler(fixture, swaps);
        using var startup = new LibraryStartup(library.Writer, new MigrationRunner(), reconciler, library.Storage,
            library.AppState, new CollectionFolders(library.Storage, library.Log.For<CollectionFolders>(), fixture.Files),
            library.Scanner, Purger(fixture, swaps), library.Log.For<LibraryStartup>());
        await startup.StartAsync();
        Assert.That(reconciler.IsComplete, Is.True);
        Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
        var track = await PrepareAsync(fixture, swaps, "Return");
        await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        Assert.That(startup.Status, Is.EqualTo(CollectionStatus.WaitingForAccess));

        library.Storage.HasCollectionAccess = true;
        library.Storage.RaiseChanged();
        await startup.RetryAsync();
        Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
        Assert.That(fixture.LibraryFiles(), Has.Count.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TransactionOrderDecidesWhetherRevocationWins(bool switchFirst)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var checkpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        var point = switchFirst ? "file-swap-switch-member" : "file-swap-pending";
        var swaps = fixture.Swaps(new AtStep(point, () =>
        {
            checkpoint.TrySetResult();
            release.Task.WaitAsync(timeout).GetAwaiter().GetResult();
        }), verifier: Analysis.CopyVerificationStorageTests.Confirming(fixture.Library.Time));
        var track = await PrepareAsync(fixture, swaps, "Grant race");
        var replacement = Task.Run(() => swaps.ReplaceAsync(new(FileSwapKind.Upgrade, [track.Candidate], "CoverFromSources", 0)));
        await checkpoint.Task.WaitAsync(timeout);
        var revoke = RevokeAsync(fixture);
        try
        {
            if (!switchFirst) await revoke.WaitAsync(timeout);
            else Assert.That(revoke.IsCompleted, Is.False);
        }
        finally { release.TrySetResult(); }
        await revoke.WaitAsync(timeout);
        Assert.That((await replacement.WaitAsync(timeout)).Switched, Is.EqualTo(switchFirst));
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(switchFirst ? track.NewHash : track.OldHash));
        if (switchFirst)
        {
            Assert.That((await swaps.CheckUndoAsync(Group(fixture))).State, Is.EqualTo("available"));
            Assert.That(await swaps.GetUpgradeTrashBytesAsync(), Is.EqualTo(new FileInfo(ArchivedPath(fixture, track)).Length));
        }
    }

    [TestCase("file-swap-recorded")]
    [TestCase("file-swap-pending")]
    public async Task RevocationSurvivesProcessExitAndRemovesCandidates(string point)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps(new ThrowingCrashPoint(point), verifier: Analysis.CopyVerificationStorageTests.Confirming(fixture.Library.Time));
        var track = await PrepareAsync(fixture, swaps, "Grant");
        Assert.ThrowsAsync<SimulatedCrash>(() => swaps.ReplaceAsync(new(FileSwapKind.Upgrade, [track.Candidate], "CoverFromSources", 0)));
        await RevokeAsync(fixture);
        fixture.Restart();
        await Reconciler(fixture, fixture.Swaps()).ReconcileAsync(default);
        Assert.That(fixture.Library.Count("SELECT count(*) FROM file_swap WHERE state='cancelled' AND error_code='grant_revoked'"), Is.EqualTo(1));
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.OldHash));
        Assert.That(IsStaged(track), Is.False);
        Assert.That(fixture.LibraryFiles(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task PreviousCopyExpiresAndCannotBeRestoredAfterPurge()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Retention");
        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        var archived = ArchivedPath(fixture, track);
        var purger = Purger(fixture, swaps);
        var settings = new StorageSettings(fixture.Library.Writer, fixture.Library.Storage, fixture.Files, purger, null!, swaps);
        var trash = await settings.ReadItemsAsync(trash: true);
        Assert.That(trash.Tracks, Is.Empty);
        Assert.That(trash.PreviousCopies.Single().Title, Is.EqualTo("Retention"));
        Assert.That(trash.PreviousCopies.Single().Size, Is.EqualTo(new FileInfo(archived).Length));
        var usage = await settings.ReadUsageAsync();
        Assert.That((usage.TrashCount, usage.TrashCopyCount), Is.EqualTo((0, 1)));
        fixture.Library.Time.Advance(TimeSpan.FromDays(29));
        Assert.That((await purger.PurgeExpiredAsync()).DeletedFiles, Is.Zero);
        fixture.Library.Time.Advance(TimeSpan.FromDays(1));
        Assert.That((await purger.PurgeExpiredAsync()).DeletedFiles, Is.EqualTo(1));
        Assert.That(File.Exists(archived), Is.False);
        Assert.That((await swaps.UndoAsync(result.Id)).Reason, Is.EqualTo(FileSwapService.Removed));
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
    }

    [TestCase(true, 3)]
    [TestCase(false, 7)]
    public async Task OneUnavailableMemberBlocksAlbumUndoAndOtherMembersCanRestore(bool changed, int position)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var album = await PrepareAlbumAsync(fixture, swaps);
        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, album.Select(t => t.Candidate).ToArray()));
        var copy = fixture.Library.Read(swaps.ReadTrash).Single(row => row.TrackId == album[position - 1].Id);
        if (changed)
        {
            var track = album[position - 1];
            var current = (await swaps.GetVersionAsync(track.Id))!;
            await swaps.ReplaceAsync(new(FileSwapKind.Manual, [new(track.Id, current, fixture.Stage("Another primary"))]));
        }
        else await swaps.PurgePreviousAsync(copy.Id);

        var undo = await swaps.UndoAsync(result.Id);
        Assert.That(undo.Switched, Is.False);
        Assert.That(undo.Reason, Is.EqualTo(changed ? FileSwapService.Changed : FileSwapService.Removed));
        Assert.That(undo.TrackPosition, Is.EqualTo(position));
        Assert.That(album.Count(t => Primary(fixture, t).Hash == t.OldHash), Is.Zero);
        var firstCopy = fixture.Library.Read(swaps.ReadTrash).Single(row => row.TrackId == album[0].Id);
        Assert.That((await swaps.UndoAsync(firstCopy.Id)).Switched, Is.True);
        Assert.That(album.Count(t => Primary(fixture, t).Hash == t.OldHash), Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task UndoBeforeRetirementOrAfterRestartUsesTheOriginalBytes(bool leased)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var leases = new PlaybackFileLeases();
        var swaps = fixture.Swaps(leases: leases);
        var track = await PrepareAsync(fixture, swaps, "Undo");
        if (leased) leases.Update(track.OldPath);
        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        var superseded = Primary(fixture, track).Path;
        Assert.That(File.Exists(track.OldPath), Is.EqualTo(leased));
        if (!leased)
        {
            fixture.Restart();
            swaps = fixture.Swaps();
        }
        var changes = new List<LibraryChange>();
        fixture.Library.Events.Changed += (_, change) => { if (change.CopiesReplaced) changes.Add(change); };
        Assert.That((await swaps.UndoAsync(result.Id)).Switched, Is.True);
        Assert.That(changes.Select(change => change.ByOwner), Is.EqualTo(new[] { true }), "the player returns to the previous file too");
        Assert.That(Primary(fixture, track).Path, Is.EqualTo(track.OldPath));
        Assert.That(fixture.Files.ComputeSha256(track.OldPath), Is.EqualTo(track.OldHash));
        Assert.That(File.Exists(superseded), Is.False);
        Assert.That(fixture.Library.Read(swaps.ReadTrash), Has.Count.EqualTo(leased ? 0 : 1));
    }

    [TestCase("file-swap-pending", false)]
    [TestCase("file-swap-switch-member", false)]
    [TestCase("file-swap-switched", true)]
    public async Task InterruptedAlbumUndoReplaysAllMembers(string point, bool alreadyUndone)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var tracks = await PrepareAlbumAsync(fixture, swaps);
        var original = await swaps.ReplaceAsync(new(FileSwapKind.Manual, tracks.Select(t => t.Candidate).ToArray()));
        swaps = fixture.Swaps(new ThrowingCrashPoint(point));
        Assert.ThrowsAsync<SimulatedCrash>(() => swaps.UndoAsync(original.Id));
        Assert.That(tracks.Count(track => Primary(fixture, track).Hash == track.OldHash), Is.EqualTo(alreadyUndone ? 12 : 0));
        Assert.That(tracks.All(track => File.Exists(Primary(fixture, track).Path)), Is.True);

        await Reconciler(fixture, fixture.Swaps()).ReconcileAsync(default);
        Assert.That(tracks.Count(track => Primary(fixture, track).Hash == track.OldHash), Is.EqualTo(12));
        Assert.That(fixture.Library.Read(fixture.Swaps().ReadTrash), Has.Count.EqualTo(12));
    }

    [Test]
    public async Task PurgeHashesThePreviousCopyWithoutHoldingThePlaybackLeaseLockOrTheWriter()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var leases = new PlaybackFileLeases();
        var swaps = fixture.Swaps(leases: leases);
        var track = await PrepareAsync(fixture, swaps, "Purge unlocked");
        var replacement = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        var archived = ArchivedPath(fixture, track);
        var blocked = 0;
        fixture.Files.HashHook = path =>
        {
            if (path != archived) return;
            // The player changes its leases on its own thread; a hash under the lease lock would stall it.
            if (!Task.Run(() => leases.Update("other.mp3", null)).Wait(TimeSpan.FromSeconds(2))) Interlocked.Increment(ref blocked);
            if (!fixture.Library.Writer.ExecuteAsync(_ => 0).Wait(TimeSpan.FromSeconds(2))) Interlocked.Increment(ref blocked);
        };

        var purged = await swaps.PurgePreviousAsync(replacement.Id);
        fixture.Files.HashHook = null;

        Assert.That(purged.DeletedFiles, Is.EqualTo(1));
        Assert.That(File.Exists(archived), Is.False);
        Assert.That(blocked, Is.Zero);
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
    }

    [Test]
    public async Task InterruptedTrashDeletionCanBeRetriedWithoutLosingThePrimary()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Purge");
        var replacement = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        var archived = ArchivedPath(fixture, track);
        swaps = fixture.Swaps(new ThrowingCrashPoint("file-swap-trash-deleted"));
        Assert.ThrowsAsync<SimulatedCrash>(() => swaps.PurgePreviousAsync(replacement.Id));
        Assert.That(File.Exists(archived), Is.False);
        swaps = fixture.Swaps();
        Assert.That((await swaps.CheckUndoAsync(replacement.Id)).Reason, Is.EqualTo(FileSwapService.Removed));
        Assert.That((await swaps.PurgePreviousAsync(replacement.Id)).DeletedFiles, Is.EqualTo(1));
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OpenBackupKeepsThePrimaryAndOmitsPreviousCopiesAndUndo(bool leased)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var leases = new PlaybackFileLeases();
        var swaps = fixture.Swaps(leases: leases);
        var track = await PrepareAsync(fixture, swaps, "Backup");
        if (leased) leases.Update(track.OldPath);
        var outcome = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        var snapshot = Path.Combine(fixture.Library.Root, "snapshot.db");
        var backup = Path.Combine(fixture.Library.Root, "open.db");
        using (var source = fixture.Library.Database.OpenConnection())
        using (var destination = new LibraryDatabase(snapshot).OpenConnection()) source.BackupDatabase(destination);

        PartBuilder.BuildFromSnapshot(snapshot, TableClass.Open, backup);
        using var open = new LibraryDatabase(backup).OpenConnection();
        Assert.That(open.Scalar<long>("SELECT count(*) FROM file_swap"), Is.Zero);
        Assert.That(open.Scalar<long>("SELECT count(*) FROM track_file WHERE is_primary=0"), Is.EqualTo(leased ? 1 : 0),
            "a copy the player still holds stays a known file of its track");
        Assert.That(open.Scalar<string>("""
            SELECT f.sha256 FROM track_file tf JOIN file f ON f.id=tf.file_id WHERE tf.is_primary=1
            """), Is.EqualTo(track.NewHash));
        Assert.That(open.Scalar<long>("SELECT count(*) FROM file"), Is.EqualTo(leased ? 2 : 1), "a copy in the trash is not in the backup");
        Assert.That((await swaps.CheckUndoAsync(outcome.Id)).State, Is.EqualTo("available"));
    }

    [Test]
    public async Task ARestoreOnThisPhoneWhilePlaybackHeldThePreviousCopyDoesNotImportItAsANewTrack()
    {
        await using var backups = await BackupFixture.CreateAsync(tracks: 1);
        var fixture = backups.Data;
        var leases = new PlaybackFileLeases();
        var swaps = fixture.Swaps(leases: leases);
        var track = await PrepareAsync(fixture, swaps, "Restored while held");
        leases.Update(track.OldPath);
        Assert.That((await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]))).Switched, Is.True);
        Assert.That(File.Exists(track.OldPath), Is.True);
        // Enrichment renamed the recording, so the old file's own tags no longer lead the scanner to this track.
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE recording SET title='Корректное название' WHERE id=(SELECT recording_id FROM track WHERE id=@track);
            UPDATE track SET title_norm='корректное название' WHERE id=@track;
            """, ("@track", track.Id)));
        var tracks = fixture.TrackCount();
        await backups.Service.RunNowAsync();

        var rig = RestoreRig.For(backups);
        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), "correct horse", includeHistory: true), Is.EqualTo(RestoreStatus.Ready));
        await fixture.Library.Scanner.ScanAsync(ScanScope.Full);

        Assert.That(fixture.TrackCount(), Is.EqualTo(tracks), "the held previous copy is not a new track");
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
        Assert.That(fixture.Library.Count($"""
            SELECT count(*) FROM track_file tf JOIN file f ON f.id=tf.file_id
            WHERE tf.track_id={track.Id} AND tf.is_primary=0 AND f.path='{track.OldPath.Replace("'", "''")}'
            """), Is.EqualTo(1));
    }

    [Test]
    public async Task ScannerAndSharingIndexSkipPendingStagedAndUnretiredPreviousFiles()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var leases = new PlaybackFileLeases();
        var swaps = fixture.Swaps(new ThrowingCrashPoint("file-swap-pending"));
        var track = await PrepareAsync(fixture, swaps, "Hidden intermediate");
        var waiting = await PrepareAsync(fixture, swaps, "Waiting");
        await swaps.ReplaceAsync(new(FileSwapKind.Manual, [waiting.Candidate with { NeedsReview = true }]));
        Assert.ThrowsAsync<SimulatedCrash>(() => swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate])));
        var share = new SharingIndex(fixture.Library.Database);

        await fixture.Library.Scanner.ScanAsync(ScanScope.Full);
        Assert.That(fixture.TrackCount(), Is.EqualTo(2));
        Assert.That((await share.ReadAsync()).Select(f => f.Path), Is.EquivalentTo(new[] { track.OldPath, waiting.OldPath }));
        leases.Update(track.OldPath);
        swaps = fixture.Swaps(leases: leases);
        await swaps.ReconcileAsync();
        Assert.That(File.Exists(track.OldPath), Is.True);
        await fixture.Library.Scanner.ScanAsync(ScanScope.Full);
        Assert.That(fixture.TrackCount(), Is.EqualTo(2));
        Assert.That((await share.ReadAsync()).Select(f => f.Path), Is.EquivalentTo(new[] { Primary(fixture, track).Path, waiting.OldPath }));
        leases.Clear();
        await swaps.ReconcileAsync();
        await fixture.Library.Scanner.ScanAsync(ScanScope.Full);
        Assert.That(File.Exists(track.OldPath), Is.False);
        Assert.That(fixture.TrackCount(), Is.EqualTo(2));
    }

    [Test]
    public async Task ManagedM3u8UpdatesToTheNewExtensionAndBothPathsReachTheMediaIndex()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Export");
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO playlist (id,name) VALUES (10,'Test'),(11,'Another');
            INSERT INTO playlist_item (playlist_id,pos,track_id) VALUES (10,0,@track);
            """, ("@track", track.Id)));
        await fixture.Exporter().ExportAsync(fixture.Library.CollectionRoot);
        var folder = Path.Combine(fixture.Library.CollectionRoot, M3u8Exporter.FolderName);
        var exported = Path.Combine(folder, "Test.m3u8");
        var unrelated = Path.Combine(folder, "Another.m3u8");
        await File.AppendAllTextAsync(unrelated, "# Unrelated");
        var source = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(fixture.Directories.StagingDirectory, "new.webm"));

        Assert.That((await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate with { StagingPath = source }]))).Switched, Is.True);
        var path = Primary(fixture, track).Path;
        Assert.That(path, Does.EndWith(".webm"));
        Assert.That(await File.ReadAllTextAsync(exported), Does.Contain(Path.GetRelativePath(folder, path)));
        Assert.That(await File.ReadAllTextAsync(unrelated), Does.EndWith("# Unrelated"));
        Assert.That(fixture.Library.MediaIndex.Paths, Does.Contain(track.OldPath).And.Contain(path));
        Assert.That(fixture.Library.Count("SELECT track_id FROM playlist_item WHERE playlist_id=10"), Is.EqualTo(track.Id));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ASwapRewritesTheFileEachPlaylistWasExportedToAfterARenameOrANameCollision(bool collision)
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Exported");
        var other = await PrepareAsync(fixture, swaps, "Other");
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO playlist (id,name) VALUES (10,'Mix'),(11,'Mix');
            INSERT INTO playlist_item (playlist_id,pos,track_id) VALUES (10,0,@other),(11,0,@track);
            """, ("@track", track.Id), ("@other", other.Id)));
        await fixture.Exporter().ExportAsync(fixture.Library.CollectionRoot);
        var folder = Path.Combine(fixture.Library.CollectionRoot, M3u8Exporter.FolderName);
        var first = Path.Combine(folder, "Mix.m3u8");
        var second = Path.Combine(folder, "Mix (2).m3u8");
        Assert.That(await File.ReadAllTextAsync(second), Does.Contain(Path.GetFileName(track.OldPath)));
        // After the export the owner renames the playlist, or deletes the first one so the recomputed names shift.
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute(collision
            ? "DELETE FROM playlist WHERE id=10"
            : "UPDATE playlist SET name='Renamed' WHERE id=11"));
        var firstContent = await File.ReadAllTextAsync(first);

        Assert.That((await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]))).Switched, Is.True);

        var path = Path.GetRelativePath(folder, Primary(fixture, track).Path).Replace('\\', '/');
        Assert.That(await File.ReadAllTextAsync(second), Does.Contain(path), "the file the playlist was exported to follows the swap");
        Assert.That(await File.ReadAllTextAsync(first), Is.EqualTo(firstContent), "another playlist's export is untouched");
        Assert.That(Directory.GetFiles(folder, "*.m3u8").Select(Path.GetFileName), Is.EquivalentTo(new[] { "Mix.m3u8", "Mix (2).m3u8" }));
    }

    [Test]
    public async Task TheJournalFinishesOnlyAfterTheMediaIndexConfirmedBothScans()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Media scan");
        fixture.Library.MediaIndex.Confirm = false;

        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        Assert.That(result.State, Is.EqualTo("retired"), "the switch and the retirement stand, the journal waits for the scans");
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
        Assert.That(fixture.Library.Count("SELECT media_scanned FROM file_swap"), Is.Zero);

        fixture.Library.MediaIndex.Confirm = true;
        fixture.Library.MediaIndex.Paths.Clear();
        await swaps.ReconcileAsync();
        Assert.That((await swaps.GetStatusAsync(result.Id))!.State, Is.EqualTo("done"));
        Assert.That(fixture.Library.Count("SELECT media_scanned FROM file_swap"), Is.EqualTo(2));
        Assert.That(fixture.Library.MediaIndex.Paths, Does.Contain(track.OldPath).And.Contain(Primary(fixture, track).Path));

        fixture.Library.MediaIndex.Paths.Clear();
        await swaps.ReconcileAsync();
        Assert.That(fixture.Library.MediaIndex.Paths, Is.Empty, "confirmed scans are not repeated");
    }

    [Test]
    public async Task FailedManagedExportIsRetriedAfterTheSwitchWithoutLosingEitherCopy()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Retry export");
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO playlist (id,name) VALUES (10,'Test');
            INSERT INTO playlist_item (playlist_id,pos,track_id) VALUES (10,0,@track);
            """, ("@track", track.Id)));
        await fixture.Exporter().ExportAsync(fixture.Library.CollectionRoot);
        var folder = Path.Combine(fixture.Library.CollectionRoot, M3u8Exporter.FolderName);
        var exported = Path.Combine(folder, "Test.m3u8");
        fixture.Files.BeforeMove = (_, to) =>
        {
            if (to == exported) throw new IOException("Media volume write failed.");
        };

        var outcome = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        Assert.That(outcome.State, Is.EqualTo("switched"));
        Assert.That(File.Exists(track.OldPath), Is.True);
        Assert.That(Primary(fixture, track).Hash, Is.EqualTo(track.NewHash));
        Assert.That(await File.ReadAllTextAsync(exported), Does.Contain(Path.GetRelativePath(folder, track.OldPath)));

        fixture.Restart();
        await Reconciler(fixture, fixture.Swaps()).ReconcileAsync(default);
        Assert.That(await File.ReadAllTextAsync(exported), Does.Contain(Path.GetRelativePath(folder, Primary(fixture, track).Path)));
        Assert.That(fixture.Files.ComputeSha256(ArchivedPath(fixture, track)), Is.EqualTo(track.OldHash));
    }

    [Test]
    public async Task ThePreviousCopyOutlivesItsDaysWhileTheBetterOneIsMissing()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var swaps = fixture.Swaps();
        var track = await PrepareAsync(fixture, swaps, "Last copy");
        await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        var archived = ArchivedPath(fixture, track);
        File.Delete(Primary(fixture, track).Path);

        fixture.Library.Time.Advance(TimeSpan.FromDays(31));
        await Purger(fixture, swaps).PurgeExpiredAsync();

        Assert.That(File.Exists(archived), Is.True);
        Assert.That(fixture.Files.ComputeSha256(archived), Is.EqualTo(track.OldHash));
    }

    [Test]
    public async Task TheArchivedCopyGoesAfterAnUndoOnlyWhenTheRestoredFileIsWhole()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var track = await PrepareAsync(fixture, fixture.Swaps(), "Undone");
        var result = await fixture.Swaps().ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        var archived = ArchivedPath(fixture, track);
        Assert.ThrowsAsync<SimulatedCrash>(() => fixture.Swaps(new ThrowingCrashPoint("file-swap-retired")).UndoAsync(result.Id));
        Assert.That(File.Exists(archived), Is.True);
        var restored = Primary(fixture, track).Path;
        Assert.That(restored, Is.Not.EqualTo(archived));
        var bytes = await File.ReadAllBytesAsync(restored);
        File.Delete(restored);

        await fixture.Swaps().ReconcileAsync();
        Assert.That(File.Exists(archived), Is.True, "It is the last copy.");

        await File.WriteAllBytesAsync(restored, bytes);
        await fixture.Swaps().ReconcileAsync();
        Assert.That(File.Exists(archived), Is.False);
        Assert.That(File.Exists(restored), Is.True);
    }

    [Test]
    public async Task TheFormerFileReplacedWhileAScanHoldsTheRetirementUp_Stays()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var leases = new PlaybackFileLeases();
        var swaps = fixture.Swaps(leases: leases);
        var track = await PrepareAsync(fixture, swaps, "Retired");
        leases.Update(track.OldPath);
        await swaps.ReplaceAsync(new(FileSwapKind.Manual, [track.Candidate]));
        Assert.That(File.Exists(track.OldPath), Is.True);
        var scan = new TaskCompletionSource();
        var holding = fixture.Library.ScanGate.RunAsync(async () =>
        {
            await scan.Task;
            return 0;
        }, CancellationToken.None);
        // The release sets the retirement off at once, so the scan has to be there before.
        leases.Update("other.mp3");
        var trash = Path.Combine(fixture.Library.CollectionRoot, ".trash");

        var retiring = Task.Run(() => swaps.ReconcileAsync());
        for (var i = 0; i < 40 && !(Directory.Exists(trash) && Directory.EnumerateFiles(trash, "*.mp3", SearchOption.AllDirectories).Any()); i++) await Task.Delay(25);
        await Task.Delay(100);
        var time = File.GetLastWriteTimeUtc(track.OldPath);
        var other = await File.ReadAllBytesAsync(track.OldPath);
        other[^1] ^= 1;
        await File.WriteAllBytesAsync(track.OldPath, other);
        File.SetLastWriteTimeUtc(track.OldPath, time);
        scan.SetResult();
        await Task.WhenAll(holding, retiring);

        Assert.That(File.Exists(track.OldPath), Is.True);
        Assert.That(await File.ReadAllBytesAsync(track.OldPath), Is.EqualTo(other));
    }

    private static Reconciler Reconciler(DataSafetyFixture fixture, FileSwapService swaps) =>
        new(fixture.Journal, fixture.Publisher, fixture.Files, fixture.Library.Storage, fixture.Library.Log.For<Reconciler>(), swaps: swaps);

    private static TrashPurger Purger(DataSafetyFixture fixture, FileSwapService swaps) =>
        new(fixture.Library.Writer, fixture.Library.Storage, fixture.Library.MediaIndex, fixture.Library.Events, fixture.Library.Time,
            fixture.Library.Log.For<TrashPurger>(), fixture.Files, swaps);

    private static Task<long> LinkAnotherTrackAsync(DataSafetyFixture fixture, Track track) =>
        fixture.Library.Writer.ExecuteAsync(c =>
        {
            var id = c.Insert("""
                INSERT INTO track(recording_id,title_norm,added_at)
                SELECT recording_id,'other',added_at FROM track WHERE id=@track
                """, ("@track", track.Id));
            c.Execute("INSERT INTO track_file(track_id,file_id,is_primary) VALUES (@track,@file,1)",
                ("@track", id), ("@file", track.Candidate.Expected.FileId));
            return id;
        });

    private static Task RevokeAsync(DataSafetyFixture fixture) => fixture.Library.Writer.ExecuteAsync(c =>
        c.Execute("UPDATE operation_grant SET grant_epoch=grant_epoch+1,enabled=0 WHERE operation='CoverFromSources'"));

    private static async Task<Track[]> PrepareAlbumAsync(DataSafetyFixture fixture, FileSwapService swaps)
    {
        var tracks = new List<Track>();
        for (var index = 1; index <= 12; index++) tracks.Add(await PrepareAsync(fixture, swaps, $"Album {index}"));
        return tracks.ToArray();
    }

    private static async Task<Track> PrepareAsync(DataSafetyFixture fixture, FileSwapService swaps, string title)
    {
        var old = await fixture.Publisher.PublishAsync(fixture.Share(fixture.Stage(title)));
        Assert.That(old.Outcome, Is.EqualTo(PublishOutcome.Published));
        var track = old.TrackId!.Value;
        var version = (await swaps.GetVersionAsync(track))!;
        var staging = fixture.Stage("New " + title);
        return new(track, old.TargetPath!, version.Sha256, fixture.Files.ComputeSha256(staging), new(track, version, staging));
    }

    private static (string Path, string Hash) Primary(DataSafetyFixture fixture, Track track) => Primary(fixture, track.Id);

    private static (string Path, string Hash) Primary(DataSafetyFixture fixture, long track) => fixture.Library.Read(c => c.Query("""
        SELECT f.path,f.sha256 FROM track_file tf JOIN file f ON f.id=tf.file_id
        WHERE tf.track_id=@track AND tf.is_primary=1
        """, r => (r.GetString(0), r.GetString(1)), ("@track", track)).Single());

    private static string ArchivedPath(DataSafetyFixture fixture, Track track) => fixture.Library.Read(c =>
        c.Scalar<string>("SELECT path FROM file WHERE id=@file", ("@file", track.Candidate.Expected.FileId)))!;

    private static long Group(DataSafetyFixture fixture) =>
        fixture.Library.Count("SELECT min(id) FROM file_swap WHERE parent_id IS NULL");

    private static bool IsStaged(Track track) => File.Exists(track.Candidate.StagingPath);

    private sealed record Track(long Id, string OldPath, string OldHash, string NewHash, FileSwapCandidate Candidate);

    private sealed class AtStep(string step, Action action, int occurrence = 1) : ICrashPoint
    {
        private int _seen;

        public void Reach(string name)
        {
            if (name == step && ++_seen == occurrence) action();
        }
    }
}
