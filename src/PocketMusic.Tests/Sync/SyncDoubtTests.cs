using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sync;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Sync;

/// <summary>
/// Where the notes of a library or a match say less than they seem to: nothing is deleted then, and no later word of the owner is lost.
/// </summary>
[TestFixture]
public sealed class SyncDoubtTests
{
    private const long Hour = 3_600_000;

    private SyncPair _pair = null!;

    private SyncSide Host => _pair.Host;

    private SyncSide Guest => _pair.Guest;

    [SetUp]
    public async Task SetUp() => _pair = await SyncPair.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _pair.DisposeAsync();

    private static long Active(SyncSide side) => side.Library.Count("SELECT count(*) FROM track WHERE state = 'active'");

    private static Task TrashAsync(SyncSide side, string title) => side.Library.Commands.TrashTracksAsync([side.Track(title)]);

    private static async Task RenameAsync(SyncSide side, string title, string next)
    {
        var track = side.Track(title);
        var form = (await side.Tags.ReadAsync(track))!;
        var result = await side.Tags.SaveTrackAsync(track, form.Tags with { Title = next }, form.Tags);
        Assert.That((result.Changed, result.Failed), Is.EqualTo((1, 0)));
    }

    // Everything that is in the library was done that long ago.
    private static Task AgeAsync(SyncSide side, long by) =>
        side.DoAsync($"UPDATE sync_change SET at = at - {by} WHERE at > 1; UPDATE track SET added_at = added_at - {by}; UPDATE playlist SET modified_at = modified_at - {by}");

    private static bool HasAsked(SyncSide side)
    {
        lock (side.Seen)
            return side.Seen.Exists(s => s.Phase == SyncPhase.Question);
    }

    [Test]
    public async Task ADeletion_LeavesATrackWithACopyTheOtherDeviceNeverHad()
    {
        Host.Put("One", 1, album: "Album", number: 1);
        await Host.Library.ScanAsync();
        await _pair.SyncedAsync();
        await TrashAsync(Guest, "One");
        var better = Host.Put("One", 7, album: "Album", number: 1, folder: "better");
        await Host.Library.ScanAsync();
        Assert.That(Host.Library.Count("SELECT count(*) FROM track_file"), Is.EqualTo(2), "a second copy of the same track");

        await _pair.SyncedAsync();

        Assert.That((HasAsked(Host), Active(Host), Active(Guest)), Is.EqualTo((false, 1L, 1L)));
        Assert.That(File.Exists(better), Is.True);
    }

    [Test]
    public async Task ADeletion_LeavesARecordingTheOtherDeviceNeverHad([Values] bool isReplaced)
    {
        // Either the file became another one after the sync, or the two devices had different files of one name from the beginning.
        await Host.PutAsync(("One", 1));
        await Guest.PutAsync(("One", isReplaced ? 1 : 9));
        await _pair.SyncedAsync();
        if (isReplaced)
        {
            await Host.PutAsync(("One", 7));
            await _pair.SyncedAsync();
        }

        await TrashAsync(Guest, "One");
        await _pair.SyncedAsync();

        Assert.That((HasAsked(Host), Active(Host), Active(Guest)), Is.EqualTo((false, 1L, 1L)));
    }

    [Test]
    public async Task ACorrectedFile_IsStillTheOneBothKnow_AndOneDeletionIsAskedAbout()
    {
        await Host.PutAsync(("One", 1), ("Two", 2));
        await _pair.SyncedAsync();
        await RenameAsync(Host, "One", "One, corrected");
        await _pair.SyncedAsync();
        await TrashAsync(Guest, "One, corrected");
        await Guest.Library.Commands.EmptyTrashAsync();

        await _pair.SyncedAsync();

        lock (Host.Seen)
            Assert.That(Host.Seen.Single(s => s.Phase == SyncPhase.Question).Question!.Tracks, Is.EqualTo(new[] { "One, corrected" }));
        Assert.That((Active(Host), Active(Guest)), Is.EqualTo((1L, 1L)));
    }

    [Test]
    public async Task ASongOfAKnownName_StaysItsOwn_WhenTheAppDiesBeforeItIsIndexed()
    {
        Host.Put("Intro", 1, album: "Album", number: 1);
        Guest.Put("Intro", 2, album: "Album", number: 1, seconds: 20);
        await Host.Library.ScanAsync();
        await Guest.Library.ScanAsync();
        var source = Path.Combine(Guest.Safety.Directories.StagingDirectory, "own", "track.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.Copy(Host.Lines("SELECT path FROM file")[0], source);

        Guest.Safety.Restart(new ThrowingCrashPoint(CrashSteps.Renamed));
        Assert.ThrowsAsync<SimulatedCrash>(() => Guest.Safety.Publisher.PublishAsync(new(PublishKind.Copy, source, Staging: true) { IsOwnTrack = true }));
        Guest.Safety.Restart();
        await Guest.Safety.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(Guest.Lines("SELECT CAST(count(*) AS TEXT) FROM track_file GROUP BY track_id"), Is.EqualTo(new[] { "1", "1" }));
    }

    [Test]
    public async Task ALostFile_ReturnsIntoItsTrack_WhenTheAppDiesBeforeItIsIndexed()
    {
        await Guest.PutAsync(("One", 1));
        var path = Guest.Lines("SELECT path FROM file")[0];
        var source = Path.Combine(Guest.Safety.Directories.StagingDirectory, "own", "track.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        AudioFiles.Tagged(source, "Another name", "Artist");
        File.Delete(path);
        await Guest.Library.ScanAsync();

        Guest.Safety.Restart(new ThrowingCrashPoint(CrashSteps.Renamed));
        Assert.ThrowsAsync<SimulatedCrash>(() => Guest.Safety.Publisher.PublishAsync(
            new(PublishKind.Copy, source, Staging: true) { IntoFileId = Guest.Library.Count("SELECT id FROM file"), IsOwnTrack = true }));
        Guest.Safety.Restart();
        await Guest.Safety.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(Guest.Lines("SELECT publish_state FROM file"), Is.EqualTo(new[] { "published" }));
        Assert.That(Active(Guest), Is.EqualTo(1));
    }

    [Test]
    public async Task OneDeletion_TakesNoneOfSeveralTracks()
    {
        Host.Put("One", 1, album: "First");
        Host.Put("One, once more", 1, album: "Second");
        Guest.Put("Uno", 1, album: "Third");
        await Host.Library.ScanAsync();
        await Guest.Library.ScanAsync();
        await _pair.SyncedAsync();
        Assert.That((Active(Host), Active(Guest)), Is.EqualTo((2L, 1L)));

        await Guest.Library.Commands.TrashTracksAsync([Guest.Library.Count("SELECT id FROM track WHERE state = 'active'")]);
        await _pair.SyncedAsync();

        Assert.That((HasAsked(Host), Active(Host)), Is.EqualTo((false, 2L)));
    }

    [Test]
    public async Task TwoTracksWithOneAudio_AreBothDeleted_WhenBothWere()
    {
        Host.Put("One", 1, album: "First");
        Host.Put("One, once more", 1, album: "Second");
        await Host.Library.ScanAsync();
        await _pair.SyncedAsync();
        Assert.That((Active(Host), Active(Guest)), Is.EqualTo((2L, 2L)));

        await Guest.Library.Commands.TrashTracksAsync([Guest.Track("One"), Guest.Track("One, once more")]);
        await _pair.SyncedAsync();

        Assert.That((HasAsked(Host), Active(Host)), Is.EqualTo((true, 0L)));
    }

    [Test]
    public async Task ATrackWantedAgain_StaysWanted_AfterARestore()
    {
        await using var laptop = await SyncSide.CreateAsync("Laptop");
        await Host.PutAsync(("One", 1), ("Two", 2));
        await _pair.SyncedAsync();
        var other = SyncPair.Of(laptop, Guest);
        await other.SyncedAsync();
        foreach (var side in new[] { Host, Guest, laptop })
            await AgeAsync(side, 2 * Hour);
        // Deleted on the laptop an hour ago, deleted and wanted again on the computer since.
        await TrashAsync(laptop, "One");
        await laptop.DoAsync($"UPDATE sync_change SET at = at - {Hour} WHERE kind = 'track' AND gone = 1");
        var track = Host.Track("One");
        await Host.Library.Commands.TrashTracksAsync([track]);
        await Host.Library.Commands.RestoreTracksAsync([track]);
        await Host.Backup.Service.RunNowAsync();
        await Host.RestoreAsync();

        await _pair.SyncedAsync();
        await other.SyncedAsync();
        await _pair.SyncedAsync();

        Assert.That((Host.Track("One") > 0, Guest.Track("One") > 0, laptop.Track("One") > 0), Is.EqualTo((true, true, true)));
    }

    [Test]
    public async Task ATrackWantedAgain_StaysWanted_WhenAClockIsSetAnew([Values(1, -1)] int hours, [Values] bool isDeletedOnBoth)
    {
        await using var laptop = await SyncSide.CreateAsync("Laptop");
        await laptop.PutAsync(("One", 1), ("Two", 2));
        var other = SyncPair.Of(laptop, Guest);
        await other.SyncedAsync();
        await _pair.SyncedAsync();
        foreach (var side in new[] { Host, Guest, laptop })
            await AgeAsync(side, 2 * Hour);
        await TrashAsync(Host, "One");
        if (isDeletedOnBoth)
        {
            await _pair.SyncedAsync();
            await other.SyncedAsync();
        }
        else
        {
            await TrashAsync(laptop, "One");
        }

        await laptop.Library.Commands.RestoreTracksAsync([laptop.Library.Count("SELECT id FROM track WHERE state = 'trashed'")]);
        laptop.Time.Shift = TimeSpan.FromHours(hours);
        await other.SyncedAsync();
        await _pair.SyncedAsync();
        await other.SyncedAsync();

        Assert.That((Host.Track("One") > 0, Guest.Track("One") > 0, laptop.Track("One") > 0), Is.EqualTo((true, true, true)));
    }

    [Test]
    public async Task ACorrectionOfALostFile_SurvivesABreakAfterTheFileCameBack()
    {
        await Host.PutAsync(("One", 1));
        await _pair.SyncedAsync();
        await RenameAsync(Guest, "One", "One, corrected");
        File.Delete(Guest.Lines("SELECT path FROM file")[0]);
        await Guest.Library.ScanAsync();
        TornStream? torn = null;
        Guest.Wrap = stream => torn = new(stream, long.MaxValue);
        Guest.Library.Events.Changed += Tear;
        Assert.That((await _pair.SyncAsync()).Guest.Phase, Is.EqualTo(SyncPhase.Stopped));
        Guest.Library.Events.Changed -= Tear;
        Assert.That(Guest.Lines("SELECT publish_state FROM file"), Is.EqualTo(new[] { "published" }), "the file is back");
        Guest.Wrap = null;

        await _pair.SyncedAsync();
        await _pair.SyncedAsync();

        Assert.That((Host.Track("One, corrected") > 0, Guest.Track("One, corrected") > 0), Is.EqualTo((true, true)), Host.Content + "\n" + Guest.Content);
        Assert.That(Guest.Library.Count("SELECT count(*) FROM sync_words"), Is.Zero);

        void Tear(object? sender, LibraryChange change) => torn!.Tear();
    }

    [Test]
    public async Task TheFirstSyncAfterARestore_TakesNoLikeBack_AndNoTrackOutOfAPlaylist()
    {
        await Host.PutAsync(("One", 1), ("Two", 2));
        var list = await Host.Playlists.CreateAsync("Road", [Host.Track("One"), Host.Track("Two")]);
        await Host.Favorites.AddAsync(Host.Track("One"), "test");
        await _pair.SyncedAsync();
        await AgeAsync(Host, Hour);
        await AgeAsync(Guest, Hour);
        var here = Guest.Library.Count("SELECT id FROM playlist");
        await Guest.Favorites.RemoveAsync(Guest.Track("One"));
        await Guest.Playlists.RemoveAsync(here, [Guest.Track("Two")]);
        await Guest.Backup.Service.RunNowAsync();
        await Guest.RestoreAsync();

        await _pair.SyncedAsync();

        Assert.That(Host.Content, Does.Contain("One / Artist / Artist like").And.Contain("list Road: One, Two"));
        Assert.That(Guest.Content, Is.EqualTo(Host.Content));
        Assert.That(list, Is.Not.Zero);
    }

    [Test]
    public async Task TheCoverOfAnAlbum_IsNoCorrectionOfItsNames()
    {
        Host.Put("One", 1, album: "Album", number: 1);
        Host.Put("Two", 2, album: "Album", number: 2);
        await Host.Library.ScanAsync();
        await _pair.SyncedAsync();
        await RenameAsync(Host, "One", "One, corrected");
        await Host.DoAsync("UPDATE sync_change SET at = at - 60000 WHERE kind = 'tags'");
        var album = Guest.Library.Count("SELECT id FROM release WHERE title = 'Album'");
        var form = (await Guest.Tags.ReadAsync(Guest.Track("One")))!.Tags;
        var cover = OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png")))!;
        Assert.That((await Guest.Tags.SaveAlbumAsync(album, form, form, cover)).Changed, Is.EqualTo(2));

        await _pair.SyncedAsync();

        Assert.That((Host.Track("One, corrected") > 0, Guest.Track("One, corrected") > 0), Is.EqualTo((true, true)));
    }

    [Test]
    public async Task ThePictureOfAPlaylist_IsNoLaterList([Values(null, "")] string? description)
    {
        await Host.PutAsync(("One", 1), ("Two", 2));
        var list = await Host.Playlists.CreateAsync("Road", [Host.Track("One")]);
        await _pair.SyncedAsync();
        await AgeAsync(Host, Hour);
        await AgeAsync(Guest, Hour);
        await Host.Playlists.AddAsync(list, [Host.Track("Two")]);
        await Host.DoAsync("UPDATE sync_change SET at = at - 60000 WHERE kind = 'playlist'");
        await Guest.Playlists.EditAsync(Guest.Library.Count("SELECT id FROM playlist"), "Road", description, Path.Combine(Guest.Library.Root, "picture.jpg"));

        await _pair.SyncedAsync();

        Assert.That(Host.Content, Does.Contain("list Road: One, Two"));
        Assert.That(Guest.Content, Is.EqualTo(Host.Content));
        Assert.That(Guest.Lines("SELECT cover_path FROM playlist"), Has.Length.EqualTo(1), "the picture is there");
    }

    [Test]
    public async Task ABetterCopy_KeepsTheTimeOfTheCorrection([Values] bool isUndone)
    {
        await Host.PutAsync(("One", 1));
        await _pair.SyncedAsync();
        await RenameAsync(Host, "One", "One, once corrected");
        await Host.DoAsync("UPDATE sync_change SET at = at - 60000 WHERE kind = 'tags'");
        await RenameAsync(Guest, "One", "One, corrected");
        var track = Guest.Track("One, corrected");
        var swaps = Guest.Safety.Swaps();
        var better = AudioFiles.Tagged(Path.Combine(Guest.Safety.Directories.StagingDirectory, "better", "new.mp3"), "One, corrected", "Artist", comment: "better");
        var done = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [new(track, (await swaps.GetVersionAsync(track))!, better)]));
        Assert.That(done.Switched, Is.True);
        await swaps.ReconcileAsync();
        if (isUndone)
        {
            Assert.That((await swaps.UndoAsync(done.Id)).Switched, Is.True);
            await swaps.ReconcileAsync();
        }

        await _pair.SyncedAsync();

        Assert.That((Host.Track("One, corrected") > 0, Guest.Track("One, corrected") > 0), Is.EqualTo((true, true)), Host.Content + "\n" + Guest.Content);
    }

    [Test]
    public async Task TheNumberOfARecordingThatIsGone_BringsNoOldWordToTheNextOne()
    {
        await Guest.PutAsync(("One", 1), ("Two", 2));
        var recording = Guest.Library.Count("SELECT max(id) FROM recording");
        var track = Guest.Library.Count($"SELECT id FROM track WHERE recording_id = {recording}");
        await Guest.Favorites.AddAsync(track, "test");
        await Guest.Favorites.RemoveAsync(track);
        Assert.That(Guest.Library.Count("SELECT count(*) FROM sync_change WHERE kind = 'feedback' AND gone = 1"), Is.EqualTo(1));

        await Guest.DoAsync($"DELETE FROM track_file WHERE track_id = {track}; DELETE FROM track WHERE id = {track}; DELETE FROM recording WHERE id = {recording}");

        Assert.That(Guest.Library.Count("SELECT count(*) FROM sync_change WHERE kind = 'feedback'"), Is.Zero);
    }

    [Test]
    public async Task ATrackThatBecomesAnotherRecording_TakesTheTimeOfItsLikeAlong()
    {
        await Guest.PutAsync(("One", 1));
        await Guest.Favorites.AddAsync(Guest.Track("One"), "test");
        // The other device liked it later, which only its note tells.
        await Guest.DoAsync("UPDATE sync_change SET at = at + 40000 WHERE kind = 'feedback'");
        var at = Guest.Library.Count("SELECT at FROM sync_change WHERE kind = 'feedback'");
        await Guest.DoAsync("INSERT INTO recording (title) VALUES ('One'); UPDATE track SET recording_id = (SELECT max(id) FROM recording)");

        Assert.That(Guest.Library.Count("SELECT at FROM sync_change WHERE key = 'recording:like:' || (SELECT max(id) FROM recording)"), Is.EqualTo(at));
    }

    [Test]
    public async Task ATrackAddedToAPlaylistByItsDownload_IsNoLaterWord()
    {
        await Guest.PutAsync(("One", 1));
        await Guest.Playlists.CreateAsync("Road", [Guest.Track("One")]);
        const string note = "SELECT seq || ' ' || at FROM sync_change WHERE kind = 'playlist'";
        var before = Guest.Lines(note);

        await Guest.Library.Writer.ExecuteAsync(c => SyncChanges.KeepPlaylistTime(c, 1, () => c.Execute("UPDATE playlist SET modified_at = modified_at + 60000")));

        Assert.That(Guest.Lines(note), Is.EqualTo(before));
    }
}
