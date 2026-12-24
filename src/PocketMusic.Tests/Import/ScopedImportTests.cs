using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.DataSafety.Inbox;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Import;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Import;

internal sealed class PhoneMusicStub : IPhoneMusic
{
    internal IReadOnlyList<FoundFile> Rows { get; init; } = [];
    internal bool Granted { get; init; } = true;
    internal Func<IReadOnlyList<string>, bool?> Delete { get; set; } = _ => false;
    internal int Requests { get; private set; }
    public Task<bool> RequestReadAsync()
    {
        Requests++;
        return Task.FromResult(Granted);
    }
    public IReadOnlyList<FoundFile> Query(CancellationToken token) => Rows;
    internal IReadOnlySet<string> Missing { get; set; } = new HashSet<string>();
    public Task<IReadOnlySet<string>?> DeleteAsync(IReadOnlyList<string> paths)
    {
        var rows = paths.Select((path, i) => (Path: path, Id: (long)i)).Where(r => !Missing.Contains(r.Path));
        return DecideAsync();

        async Task<IReadOnlySet<string>?> DecideAsync() =>
            await PhoneMusicDeletion.RequestAsync(paths, rows, ids => Task.FromResult(Delete(ids.Select(id => paths[(int)id]).ToList())));
    }
}

public sealed class ScopedImportTests
{
    [Test]
    public void MediaRowsGroupByTheirExactFolderAndExcludeTheCollection()
    {
        var phone = new PhoneMusicStub { Rows = [new("/vol/Music/a.mp3", 9), new("/vol/Music/b.mp3", 6),
            new("/vol/Music/sub/c.flac", 7), new("/vol/Music/PocketMusic/Inbox/d.mp3", 6), new("/vol/Music/e.webm", 8), new("/vol/Android/media/chat/voice.mp3", 9)] };
        var finder = new FolderFinder(new FakeStorageAccess("/vol/Music/PocketMusic"), NullLogger<FolderFinder>.Instance, phone: phone);
        var found = new List<FoundFolder>();
        finder.Find(found.Add, default);
        Assert.That(found.Select(f => (f.Name, f.FileCount, f.TotalBytes)), Is.EqualTo(new[] { ("Music", 2, 15L), ("Music/sub", 1, 7L) }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task MovePublishesTheWholeBatchBeforeOneDecision(bool allow)
    {
        var phone = new PhoneMusicStub();
        await using var fx = await ImportFixture.CreateAsync(phone: phone);
        var originals = new List<FoundFile>();
        for (var index = 0; index < 3; index++)
        {
            var path = Path.Combine(fx.Library.Root, index + ".mp3");
            var bytes = fx.Mp3("Track " + index);
            File.WriteAllBytes(path, bytes);
            originals.Add(new FoundFile(path, bytes.Length));
        }
        var decisions = 0;
        var publishedAtDecision = 0L;
        ImportSummary? summary = null;
        fx.Service.BatchFinished += (_, result) => summary = result;
        phone.Delete = paths =>
        {
            decisions++;
            publishedAtDecision = fx.Tracks();
            if (allow) foreach (var path in paths) File.Delete(path);
            return allow;
        };
        await fx.Service.ImportFoldersAsync([new FolderChoice(new FoundFolder(fx.Library.Root, "Music", originals), FolderAction.Move)]);
        await fx.Service.WaitIdleAsync();
        Assert.That(decisions, Is.EqualTo(1));
        Assert.That(publishedAtDecision, Is.EqualTo(3));
        Assert.That(summary?.OriginalsKept, Is.EqualTo(!allow));
        Assert.That(originals.All(f => File.Exists(f.Path) == !allow), Is.True);
        Assert.That((await fx.ItemsAsync()).Count(i => i.Reason == ImportReasons.SourceNotRemoved), Is.EqualTo(allow ? 0 : 3));
        fx.Restart();
        await fx.Service.ResumeAsync();
        await fx.Service.WaitIdleAsync();
        Assert.That(decisions, Is.EqualTo(1));
    }

    [Test]
    public async Task MixedMoveAsksOnceForIndexedVerifiedOriginals()
    {
        var phone = new PhoneMusicStub();
        await using var fx = await ImportFixture.CreateAsync(phone: phone);
        var valid = fx.Data.External("indexed");
        var duplicate = Path.Combine(fx.Library.Root, "second-copy.mp3");
        File.Copy(valid, duplicate);
        var missingRow = fx.Data.External("dropped from index");
        var unsupported = Path.Combine(fx.Library.Root, "unsupported.wav");
        File.WriteAllText(unsupported, "not audio");
        phone.Missing = new HashSet<string> { missingRow };
        var requested = new List<string>();
        phone.Delete = paths =>
        {
            requested.AddRange(paths);
            foreach (var path in paths) File.Delete(path);
            return true;
        };
        var originals = new[] { valid, duplicate, missingRow, unsupported }.Select(p => new FoundFile(p, new FileInfo(p).Length)).ToList();
        await fx.Service.ImportFoldersAsync([new FolderChoice(new FoundFolder(fx.Library.Root, "Music", originals), FolderAction.Move)]);
        await fx.Service.WaitIdleAsync();
        Assert.That(requested, Is.EquivalentTo(new[] { valid, duplicate }));
        var items = (await fx.ItemsAsync()).ToDictionary(i => i.SourceRef);
        Assert.That(items[valid].Reason, Is.Null);
        Assert.That(items[duplicate].State, Is.EqualTo(ImportItemState.AlreadyInLibrary));
        Assert.That(items[missingRow].Reason, Is.EqualTo(ImportReasons.SourceNotRemoved));
        Assert.That(items[unsupported].Detail, Is.EqualTo(ImportReasons.SourceNotRemoved));
        Assert.That(File.Exists(missingRow) && File.Exists(unsupported), Is.True);
    }

    [Test]
    public async Task DialogDestructionDefersOnlyItsOwnRequest()
    {
        var prompt = new PhoneMusicPrompt<object>();
        var first = new object();
        var second = new object();
        var stopped = new TaskCompletionSource<bool?>();
        prompt.Show(first, 1, false, stopped, () => Assert.Fail("Stopped activity opened a dialog."));
        Assert.That(await stopped.Task, Is.Null);
        var original = new TaskCompletionSource<bool?>();
        prompt.Show(first, 1, true, original, () => { });
        prompt.Destroy(first);
        Assert.That(await original.Task, Is.Null);
        var replacement = new TaskCompletionSource<bool?>();
        prompt.Show(second, 2, true, replacement, () => { });
        prompt.Complete(first, 2, false);
        prompt.Destroy(first);
        prompt.Complete(second, 1, false);
        Assert.That(replacement.Task.IsCompleted, Is.False);
        prompt.Complete(second, 2, true);
        Assert.That(await replacement.Task, Is.True);
    }

    [Test]
    public async Task InterruptedConfirmationIsRequestedAgainOnResume()
    {
        var phone = new PhoneMusicStub { Delete = _ => null };
        await using var fx = await ImportFixture.CreateAsync(phone: phone);
        var path = fx.Data.External("deferred");
        var folder = new FoundFolder(fx.Library.Root, "Music", [new FoundFile(path, new FileInfo(path).Length)]);
        await fx.Service.ImportFoldersAsync([new FolderChoice(folder, FolderAction.Move)]);
        await fx.Service.WaitIdleAsync();
        Assert.That(fx.Summaries, Is.Empty);
        phone.Delete = paths => { File.Delete(paths.Single()); return true; };
        fx.Library.Storage.RaiseChanged();
        await fx.Service.WaitIdleAsync();
        Assert.That(File.Exists(path), Is.False);
        Assert.That(fx.Summaries.Single().OriginalsKept, Is.False);
    }

    [Test]
    public async Task InterruptedMoveResumesBeforeRequestingDeletion()
    {
        var phone = new PhoneMusicStub();
        await using var fx = await ImportFixture.CreateAsync(phone: phone);
        var sources = Enumerable.Range(1, 4).Select(n => fx.Data.External(n.ToString())).ToList();
        var folder = new FoundFolder(fx.Library.Root, "Music", sources.Select(p => new FoundFile(p, new FileInfo(p).Length)).ToList());
        var count = 0;
        fx.Publishing.BeforePublish = _ =>
        {
            if (++count == 3) fx.Data.Restart(new DataSafety.ThrowingCrashPoint(Core.Platform.CrashSteps.Copied));
        };
        var decisions = 0;
        phone.Delete = _ => { decisions++; return false; };
        await fx.Service.ImportFoldersAsync([new FolderChoice(folder, FolderAction.Move)]);
        await fx.Service.WaitIdleAsync();
        Assert.That(fx.Tracks(), Is.EqualTo(2));
        Assert.That(sources.All(File.Exists), Is.True);
        Assert.That(decisions, Is.Zero);
        fx.Restart();
        await fx.Service.ResumeAsync();
        await fx.Service.WaitIdleAsync();
        Assert.That(fx.Tracks(), Is.EqualTo(4));
        Assert.That(decisions, Is.EqualTo(1));
    }

    [Test]
    public async Task ABlockedRewriteDoesNotHoldTheImportQueue()
    {
        await using var fx = await ImportFixture.CreateAsync();
        await using var metadata = Metadata.MetadataRig.Over(fx.Library);
        var (id, _, _) = await metadata.ImportAsync("Song", "Artist");
        await metadata.Rewriter.PlanAsync(id, new Core.Metadata.Enrichment.TagEdit { RecordingMbid = Metadata.MusicBrainzAnswers.KarmaPoliceRecording }, null, default, automatic: false);
        metadata.Build(new DataSafety.ThrowingCrashPoint(Core.Metadata.Enrichment.FileRewriter.CrashCopied));
        Assert.ThrowsAsync<DataSafety.SimulatedCrash>(() => metadata.Rewriter.RunAsync(id, default));
        var part = fx.Library.Read(c => c.Scalar<string>( "SELECT write_part FROM enrichment_item WHERE file_id = @id", ("@id", id)))!;
        metadata.Files.Undeletable.Add(part);
        metadata.Build(null);
        fx.Restart(metadata.Rewriter);
        await fx.Service.ReceiveAsync(ImportOrigin.Share, [fx.Source("next.mp3", fx.Mp3("Next"))]);
        await fx.Service.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(fx.Data.Reconciler.IsComplete, Is.True);
        Assert.That(fx.Tracks(), Is.EqualTo(2));
        Assert.That(File.Exists(part), Is.True);
        metadata.Files.Undeletable.Clear();
        Assert.That(await metadata.Rewriter.RecoverAsync(default), Is.True);
        Assert.That(File.Exists(part), Is.False);
    }

    [Test]
    public async Task ShareStagedBeforeGrantSurvivesProcessRestart()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var pending = new DeferredShares(fx.Data.Directories, fx.Streams, new Core.Platform.LocalStagingWriter());
        fx.Library.Storage.AwaitingUpgradeGrant = true;
        fx.Library.Storage.HasCollectionAccess = false;
        await fx.Service.ReceiveAsync(ImportOrigin.Share, [fx.Source("song.mp3", fx.Mp3("Song"))]);
        Assert.That(pending.WaitingCount, Is.EqualTo(1));
        Assert.That(await fx.ItemsAsync(), Is.Empty);
        fx.Restart();
        var restarted = new DeferredShares(fx.Data.Directories, fx.Streams, new Core.Platform.LocalStagingWriter());
        Assert.That(restarted.WaitingCount, Is.EqualTo(1));
        fx.Library.Storage.HasCollectionAccess = true;
        fx.Library.Storage.AwaitingUpgradeGrant = false;
        fx.Library.Storage.RaiseChanged();
        await fx.Service.WaitIdleAsync();
        Assert.That(restarted.WaitingCount, Is.Zero);
        Assert.That(fx.Tracks(), Is.EqualTo(1));
    }

    [Test]
    public async Task DeferredShareFailureAndMalformedFolderDoNotPreventLaterAdoption()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var pending = new DeferredShares(fx.Data.Directories, fx.Streams, new Core.Platform.LocalStagingWriter());
        var failed = fx.Source("bad.mp3", fx.Mp3("Bad"));
        fx.Streams.Failing.Add(failed.Reference);
        Assert.ThrowsAsync<IOException>(() => pending.SaveAsync([failed], default));
        var root = Path.Combine(fx.Data.Directories.StagingDirectory, "awaiting-folder");
        Assert.That(Directory.GetDirectories(root), Is.Empty);
        Directory.CreateDirectory(Path.Combine(root, "unfinished.partial"));
        var malformed = Directory.CreateDirectory(Path.Combine(root, "malformed")).FullName;
        File.WriteAllText(Path.Combine(malformed, "one"), "one");
        File.WriteAllText(Path.Combine(malformed, "two"), "two");
        await pending.SaveAsync([fx.Source("next.mp3", fx.Mp3("Next"))], default);
        await pending.DrainAsync(fx.Intake, fx.Store);
        Assert.That(Directory.GetDirectories(root), Is.EqualTo(new[] { malformed }));
        await fx.Service.ResumeAsync();
        await fx.Service.WaitIdleAsync();
        Assert.That(fx.Tracks(), Is.EqualTo(1));
    }

    [TestCase(true, 400)]
    [TestCase(true, 1200)]
    [TestCase(false, 400)]
    public async Task QuietInboxCoverFinishesAfterEarlierImportRowsAreCleared(bool hasAlbum, int size)
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var inbox = Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName;
        var temporary = Path.Combine(inbox, "~syncthing~x.tmp");
        File.WriteAllText(temporary, "not ready");
        tracker.OnInboxFile(temporary);
        Assert.That(tracker.Waiting, Is.Zero);
        if (hasAlbum)
        {
            var song = Path.Combine(inbox, "song.mp3");
            File.WriteAllBytes(song, fx.Mp3("Song", album: "Album"));
            tracker.OnInboxFile(song);
            fx.Library.Time.Advance(InboxStabilityTracker.QuietPeriod);
            await WaitForIntakeAsync(tracker, fx);
            Assert.That(File.Exists(song), Is.False);
            await fx.Store.ClearFinishedAsync();
            Assert.That(await fx.ItemsAsync(), Is.Empty);
        }
        var cover = Path.Combine(inbox, "cover.jpg");
        File.WriteAllBytes(cover, Metadata.CoverFixtures.Image(size, size / 2));
        tracker.OnInboxFile(cover);
        fx.Library.Time.Advance(InboxStabilityTracker.QuietPeriod);
        await WaitForIntakeAsync(tracker, fx);
        var item = (await fx.ItemsAsync()).Single();
        Assert.That(item.State, Is.EqualTo(hasAlbum ? ImportItemState.Done : ImportItemState.Skipped));
        Assert.That(item.StagingPath, Is.Null);
        Assert.That(File.Exists(cover), Is.EqualTo(!hasAlbum));
        Assert.That(File.Exists(temporary), Is.True);
        if (!hasAlbum)
        {
            var unsupported = Path.Combine(inbox, "notes.txt");
            File.WriteAllText(unsupported, "notes");
            fx.Restart();
            using var next = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
            next.OnInboxFile(unsupported);
            next.OnInboxFile(cover);
            fx.Library.Time.Advance(InboxStabilityTracker.QuietPeriod);
            await WaitForIntakeAsync(next, fx);
            Assert.That(await fx.ItemsAsync(), Has.Count.EqualTo(1));
            File.SetLastWriteTimeUtc(cover, File.GetLastWriteTimeUtc(cover).AddSeconds(2));
            next.OnInboxFile(cover);
            fx.Library.Time.Advance(InboxStabilityTracker.QuietPeriod);
            await WaitForIntakeAsync(next, fx);
            Assert.That(await fx.ItemsAsync(), Has.Count.EqualTo(2));
        }
        Assert.That(Directory.GetFiles(fx.Library.LibraryRoot, "cover.jpg", SearchOption.AllDirectories).Length, Is.EqualTo(hasAlbum ? 1 : 0));
        Assert.That(fx.Library.Count("SELECT count(*) FROM cover_origin WHERE provider='folder' AND app_managed=0"),
            Is.EqualTo(hasAlbum ? 1 : 0));
    }

    private static async Task WaitForIntakeAsync(InboxStabilityTracker tracker, ImportFixture fx)
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (tracker.Waiting > 0) await Task.Delay(10, wait.Token);
        await fx.Service.WaitIdleAsync().WaitAsync(wait.Token);
    }

    [Test]
    public async Task InboxFolderStagesAnAlbumAndItsCoverBeforeRemovingOriginals()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var inbox = Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Album")).FullName;
        var files = new[] { "cover.jpg", "a.mp3", "b.mp3" };
        File.WriteAllBytes(Path.Combine(inbox, files[0]), Metadata.CoverFixtures.Image(1200));
        foreach (var name in files.Skip(1))
            File.WriteAllBytes(Path.Combine(inbox, name), fx.Mp3(name, album: "Album"));
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        tracker.OnInboxFile(Path.Combine(inbox, "a.mp3"));
        tracker.OnInboxFile(Path.Combine(inbox, "b.mp3"));
        fx.Library.Time.Advance(InboxStabilityTracker.PollInterval);
        tracker.OnInboxFile(Path.Combine(inbox, "cover.jpg"));
        fx.Library.Time.Advance(InboxStabilityTracker.QuietPeriod - InboxStabilityTracker.PollInterval);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (tracker.Waiting > 1) await Task.Delay(10, wait.Token);
        fx.Library.Time.Advance(InboxStabilityTracker.PollInterval);
        await WaitForIntakeAsync(tracker, fx);
        Assert.That((await fx.Store.GetBatchesAsync()).Count, Is.EqualTo(2));
        Assert.That(fx.Tracks(), Is.EqualTo(2));
        Assert.That(Directory.GetFiles(inbox), Is.Empty);
        Assert.That(Directory.GetFiles(fx.Library.LibraryRoot, "cover.jpg", SearchOption.AllDirectories), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task InboxOriginalThatCannotBeDeleted_DoesNotHoldBackTheResult()
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var inbox = Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName;
        var song = Path.Combine(inbox, "song.mp3");
        File.WriteAllBytes(song, fx.Mp3("Song", album: "Album"));
        fx.Data.Files.Undeletable.Add(song);
        tracker.OnInboxFile(song);
        fx.Library.Time.Advance(InboxStabilityTracker.QuietPeriod);
        await WaitForIntakeAsync(tracker, fx);

        await fx.ShareAsync(fx.Source("next.mp3", fx.Mp3("Next")));

        Assert.That(fx.Tracks(), Is.EqualTo(2));
        Assert.That(fx.Summaries.Select(summary => summary.OriginalsKept), Is.EqualTo(new[] { true, false }), "The result says that an original stays.");

        // The next look at the folder deletes it, without another import.
        fx.Data.Files.Undeletable.Clear();
        tracker.OnInboxFile(song);
        fx.Library.Time.Advance(InboxStabilityTracker.QuietPeriod);
        await WaitForIntakeAsync(tracker, fx);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(song), Is.False);
            Assert.That(fx.Library.Count("SELECT COUNT(*) FROM import_item WHERE reason='source_not_removed'"), Is.Zero);
            Assert.That(fx.Summaries, Has.Count.EqualTo(2));
        });
    }

    [TestCase("gone")]
    [TestCase("changed")]
    [TestCase("trashed")]
    public async Task InboxOriginalLeftBehind_StaysWhenTheLibraryNoLongerHoldsItsMusic(string copy)
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var song = Path.Combine(Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName, "song.mp3");
        File.WriteAllBytes(song, fx.Mp3("Song", album: "Album"));
        await LeaveInInboxAsync(tracker, fx, song);

        var published = fx.Data.LibraryFiles().Single();
        if (copy == "gone")
            File.Delete(published);
        else if (copy == "changed")
            File.WriteAllBytes(published, fx.Mp3("Another song"));
        else
            await fx.Library.Commands.TrashTracksAsync([fx.Library.Count("SELECT id FROM track")]);
        await LookAgainAsync(tracker, fx, song);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(song), Is.True, "It may be the last copy.");
            Assert.That(fx.Library.Count("SELECT COUNT(*) FROM import_item WHERE reason='source_not_removed'"), Is.EqualTo(1));
            Assert.That(fx.Summaries, Has.Count.EqualTo(1), "Nothing is asked or told again.");
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task InboxArchiveLeftBehind_GoesOnlyWhileTheLibraryHoldsAllItsTracks(bool complete)
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var archive = Path.Combine(Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName, "album.zip");
        File.WriteAllBytes(archive, ZipBuilder.Create(("1.mp3", fx.Mp3("One", album: "Album")), ("2.mp3", fx.Mp3("Two", album: "Album"))));
        await LeaveInInboxAsync(tracker, fx, archive);
        Assert.That(fx.Tracks(), Is.EqualTo(2));
        var rows = ImportProgressService.Build(await fx.ItemsAsync(), await fx.Store.GetBatchesAsync()).Rows;
        Assert.That(rows.Count(row => row.Name == "album.zip" && row.Reason == ImportReasons.SourceNotRemoved), Is.EqualTo(1), "The details name the archive that stays.");

        if (!complete)
            File.Delete(fx.Data.LibraryFiles().Last());
        await LookAgainAsync(tracker, fx, archive);

        Assert.That(File.Exists(archive), Is.EqualTo(!complete));
    }

    [Test]
    public async Task InboxCoverLeftBehind_IsToldAndNamed()
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var inbox = Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName;
        var song = Path.Combine(inbox, "song.mp3");
        File.WriteAllBytes(song, fx.Mp3("Song", album: "Album"));
        await LookAgainAsync(tracker, fx, song);
        var cover = Path.Combine(inbox, "cover.jpg");
        File.WriteAllBytes(cover, Metadata.CoverFixtures.Image(400));

        await LeaveInInboxAsync(tracker, fx, cover);

        var rows = ImportProgressService.Build(await fx.ItemsAsync(), await fx.Store.GetBatchesAsync()).Rows;
        Assert.Multiple(() =>
        {
            Assert.That(fx.Summaries.Select(summary => summary.OriginalsKept), Is.EqualTo(new[] { false, true }));
            Assert.That(rows.Where(row => row.Reason == ImportReasons.SourceNotRemoved).Select(row => row.Name), Is.EqualTo(new[] { "cover.jpg" }));
        });
    }

    // Imports a file of Inbox that cannot be deleted, and gives the right to delete it back.
    private static async Task LeaveInInboxAsync(InboxStabilityTracker tracker, ImportFixture fx, string path)
    {
        fx.Data.Files.Undeletable.Add(path);
        await LookAgainAsync(tracker, fx, path);
        fx.Data.Files.Undeletable.Clear();
        Assert.That(File.Exists(path), Is.True);
    }

    private static async Task LookAgainAsync(InboxStabilityTracker tracker, ImportFixture fx, string path)
    {
        tracker.OnInboxFile(path);
        fx.Library.Time.Advance(InboxStabilityTracker.QuietPeriod);
        await WaitForIntakeAsync(tracker, fx);
    }

    [Test]
    public async Task DeferredShareWithOneUnreadableFileKeepsTheOthers()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var pending = new DeferredShares(fx.Data.Directories, fx.Streams, new Core.Platform.LocalStagingWriter());
        var sources = new[] { "a.mp3", "bad.mp3", "c.mp3" }.Select(name => fx.Source(name, fx.Mp3(name))).ToList();
        fx.Streams.Failing.Add(sources[1].Reference);

        Assert.ThrowsAsync<IOException>(() => pending.SaveAsync(sources, default));

        Assert.That(pending.WaitingCount, Is.EqualTo(2));
    }

    [TestCase("trash")]
    [TestCase("trash, file gone")]
    [TestCase("trash, file changed")]
    [TestCase("elsewhere")]
    public async Task SongPutIntoTheInboxAgain_IsInTheLibraryAfterwards(string state)
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var song = Path.Combine(Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName, "song.mp3");
        var bytes = fx.Mp3("Song", album: "Album");
        File.WriteAllBytes(song, bytes);
        await LookAgainAsync(tracker, fx, song);
        var published = fx.Data.LibraryFiles().Single();
        var track = fx.Library.Count("SELECT id FROM track");
        if (state == "elsewhere")
        {
            // The row of a file outside the folder of the music, as after another folder was chosen: this copy is out of reach for the app.
            var other = Path.Combine(fx.Library.Root, "Before", "song.mp3");
            Directory.CreateDirectory(Path.GetDirectoryName(other)!);
            File.Move(published, other);
            await fx.Library.Writer.ExecuteAsync(c => Core.Library.Data.Sql.Execute(c, "UPDATE file SET path = @p", ("@p", other)));
        }
        else
        {
            await fx.Library.Commands.TrashTracksAsync([track]);
            if (state == "trash, file gone") File.Delete(published);
            if (state == "trash, file changed") File.WriteAllBytes(published, fx.Mp3("Another song"));
        }

        File.WriteAllBytes(song, bytes);
        await LookAgainAsync(tracker, fx, song);
        await fx.Library.Commands.EmptyTrashAsync();

        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var copies = fx.Data.LibraryFiles().Where(path => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))) == sha).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(copies, Has.Count.EqualTo(1), "The music is in the library, not only in the trash.");
            Assert.That(fx.Library.Read(c => Core.Library.Data.Sql.Scalar<long>(c,
                "SELECT count(*) FROM track t JOIN track_file tf ON tf.track_id = t.id JOIN file f ON f.id = tf.file_id WHERE t.state = 'active' AND f.path = @p",
                ("@p", copies.FirstOrDefault()))), Is.EqualTo(1));
            Assert.That(File.Exists(song), Is.False);
            if (state == "trash") Assert.That(fx.Library.Count($"SELECT count(*) FROM track WHERE id = {track} AND state = 'active'"), Is.EqualTo(1), "The same track with its marks.");
        });
    }

    [Test]
    public async Task InboxOriginal_StaysWhenTheLibraryLosesItsCopyDuringTheImport()
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var folder = Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName;
        var first = Path.Combine(folder, "1.mp3");
        var second = Path.Combine(folder, "2.mp3");
        File.WriteAllBytes(first, fx.Mp3("One", album: "Album", trackNo: 1));
        File.WriteAllBytes(second, fx.Mp3("Two", album: "Album", trackNo: 2));
        var published = 0;
        fx.Publishing.BeforePublish = _ =>
        {
            if (++published == 2) File.Delete(fx.Data.LibraryFiles().Single());
        };

        tracker.OnInboxFile(first);
        tracker.OnInboxFile(second);
        fx.Library.Time.Advance(InboxStabilityTracker.QuietPeriod);
        await WaitForIntakeAsync(tracker, fx);

        Assert.That(new[] { first, second }.Count(File.Exists), Is.EqualTo(1), "It is the last copy.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SongPutIntoTheInboxAgainWithTheSameNameAndTime_IsReceived(bool importedByAnEarlierVersion)
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var song = Path.Combine(Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName, "song.mp3");
        var bytes = fx.Mp3("Song", album: "Album");
        File.WriteAllBytes(song, bytes);
        var time = File.GetLastWriteTimeUtc(song);
        var stamp = fx.Data.Files.GetStamp(song)!.Value;
        await LookAgainAsync(tracker, fx, song);
        Assert.That(File.Exists(song), Is.False);
        if (importedByAnEarlierVersion)
        {
            // Those versions kept the size and the time of an original after it was gone.
            await fx.Library.Writer.ExecuteAsync(c => Core.Library.Data.Sql.Execute(c,
                "INSERT OR REPLACE INTO app_state (key, value) SELECT 'inbox_mtime:' || id, @m FROM import_item",
                ("@m", stamp.MtimeMs.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }

        await fx.Library.Commands.TrashTracksAsync([fx.Library.Count("SELECT id FROM track")]);
        File.WriteAllBytes(song, bytes);
        File.SetLastWriteTimeUtc(song, time);
        await LookAgainAsync(tracker, fx, song);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(song), Is.False, "The song was received.");
            Assert.That(fx.Library.Count("SELECT count(*) FROM track WHERE state = 'active'"), Is.EqualTo(1));
            Assert.That(fx.Data.LibraryFiles(), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task InboxOriginal_StaysWhenOnlyAnotherCopyOfItsTrackIsLeft()
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        await fx.ShareAsync(fx.Source("a.mp3", fx.Mp3("Song", album: "Album", trackNo: 1)));
        await fx.Service.WaitIdleAsync();
        var before = fx.Data.LibraryFiles().Single();
        var folder = Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName;
        var first = Path.Combine(folder, "1.mp3");
        var second = Path.Combine(folder, "2.mp3");
        File.WriteAllBytes(first, fx.Mp3("Song", album: "Album", trackNo: 1, comment: "another version"));
        File.WriteAllBytes(second, fx.Mp3("Two", album: "Album", trackNo: 2));
        var published = 0;
        string? version = null;
        fx.Publishing.BeforePublish = request =>
        {
            if (++published != 2) return;
            version = fx.Data.LibraryFiles().Single(path => path != before);
            Assert.That(fx.Tracks(), Is.EqualTo(1), "Both files are of one track.");
            File.Delete(version);
        };

        tracker.OnInboxFile(first);
        tracker.OnInboxFile(second);
        fx.Library.Time.Advance(InboxStabilityTracker.QuietPeriod);
        await WaitForIntakeAsync(tracker, fx);

        Assert.That(version, Is.Not.Null);
        Assert.That(new[] { first, second }.Count(File.Exists), Is.EqualTo(1), "Nothing else has the sound of that version.");
    }

    [Test]
    public async Task InboxArchiveReplacedWhileTheLibraryIsLookedAt_Stays()
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var archive = Path.Combine(Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName, "album.zip");
        File.WriteAllBytes(archive, ZipBuilder.Create(("1.mp3", fx.Mp3("One", album: "Album")), ("2.mp3", fx.Mp3("Two", album: "Album"))));
        var another = ZipBuilder.Create(("3.mp3", fx.Mp3("Three", album: "Next")));
        var replaced = false;
        fx.Data.Files.BeforeGetStamp = path =>
        {
            if (replaced || !Core.Library.CollectionPaths.IsInside(path, fx.Library.LibraryRoot) || fx.Data.LibraryFiles().Count < 2
                || fx.Data.Files.Hashed.LastOrDefault() != archive) return;
            replaced = true;
            File.WriteAllBytes(archive, another);
        };

        await LookAgainAsync(tracker, fx, archive);

        Assert.That(replaced, Is.True);
        Assert.That(File.Exists(archive), Is.True);
        Assert.That(File.ReadAllBytes(archive), Is.EqualTo(another));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task InboxArchiveWithSeveralPictures_Stays(bool several)
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var archive = Path.Combine(Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName, "album.zip");
        var entries = new List<(string Name, byte[] Data)> { ("1.mp3", fx.Mp3("One", album: "Album")), ("cover.jpg", Metadata.CoverFixtures.Image(400)) };
        if (several) entries.Add(("back.jpg", Metadata.CoverFixtures.Image(500)));
        File.WriteAllBytes(archive, ZipBuilder.Create([.. entries]));

        await LookAgainAsync(tracker, fx, archive);

        Assert.That(fx.Tracks(), Is.EqualTo(1));
        Assert.That(File.Exists(archive), Is.EqualTo(several), "The library takes one picture of an album.");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task InboxArchiveWithPicturesOfOneSize_StaysOnlyWhenTheyDiffer(bool different)
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var archive = Path.Combine(Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName, "album.zip");
        var cover = Metadata.CoverFixtures.Image(400);
        var back = different ? Metadata.CoverFixtures.Image(500) : cover;
        var size = Math.Max(cover.Length, back.Length);
        Array.Resize(ref cover, size);
        Array.Resize(ref back, size);
        File.WriteAllBytes(archive, ZipBuilder.Create([("1.mp3", fx.Mp3("One", album: "Album")), ("cover.jpg", cover), ("back.jpg", back)]));

        await LookAgainAsync(tracker, fx, archive);

        Assert.That(fx.Tracks(), Is.EqualTo(1));
        Assert.That(File.Exists(archive), Is.EqualTo(different));
    }

    [Test]
    public async Task InboxImport_DoesNotReadThePublishedFilesOnceMore()
    {
        await using var fx = await ImportFixture.CreateAsync();
        using var queue = new PublishQueue(fx.Data.Publisher, fx.Data.Reconciler, NullLogger<PublishQueue>.Instance);
        using var tracker = new InboxStabilityTracker(queue, fx.Data.Files, fx.Library.Time, NullLogger<InboxStabilityTracker>.Instance, fx.Service);
        var song = Path.Combine(Directory.CreateDirectory(Path.Combine(fx.Library.InboxRoot, "Drop")).FullName, "song.mp3");
        File.WriteAllBytes(song, fx.Mp3("Song", album: "Album"));

        await LookAgainAsync(tracker, fx, song);

        var published = fx.Data.LibraryFiles().Single();
        Assert.That(File.Exists(song), Is.False);
        Assert.That(fx.Data.Files.Hashed.Count(path => path == published), Is.LessThanOrEqualTo(1));
    }
}
