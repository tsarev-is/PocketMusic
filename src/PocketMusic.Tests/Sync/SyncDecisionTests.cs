using PocketMusic.Core.Sync;

namespace PocketMusic.Tests.Sync;

/// <summary>
/// What the sync makes of the decisions of the owner where two devices, or a third one, disagree.
/// </summary>
[TestFixture]
public sealed class SyncDecisionTests
{
    private SyncPair _pair = null!;

    private SyncSide Host => _pair.Host;

    private SyncSide Guest => _pair.Guest;

    [SetUp]
    public async Task SetUp() => _pair = await SyncPair.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _pair.DisposeAsync();

    private void AssertSame() => Assert.That(Guest.Content, Is.EqualTo(Host.Content));

    private static async Task RenameAsync(SyncSide side, string title, string next)
    {
        var track = side.Track(title);
        var form = (await side.Tags.ReadAsync(track))!;
        var result = await side.Tags.SaveTrackAsync(track, form.Tags with { Title = next }, form.Tags);
        Assert.That((result.Changed, result.Failed), Is.EqualTo((1, 0)));
    }

    private static long Active(SyncSide side) => side.Library.Count("SELECT count(*) FROM track WHERE state = 'active'");

    private static Task TrashAsync(SyncSide side, string title) => side.Library.Commands.TrashTracksAsync([side.Track(title)]);

    // The owner did it that long ago or that long from now.
    private static Task MoveAsync(SyncSide side, string kind, int seconds) =>
        side.DoAsync($"UPDATE sync_change SET at = at + {seconds * 1000} WHERE kind = '{kind}' AND origin IS NULL");

    [Test]
    public async Task TwoSongsOfOneName_StayTwo_AndOneIsDeletedAlone()
    {
        Host.Put("Intro", 1);
        Guest.Put("Intro", 2, seconds: 20);
        await Host.Library.ScanAsync();
        await Guest.Library.ScanAsync();

        await _pair.SyncedAsync();
        Assert.That((Active(Host), Active(Guest)), Is.EqualTo((2, 2)));

        // The one that lasts longer is the phone's own.
        var own = Guest.Library.Count("SELECT t.id FROM track t JOIN track_file tf ON tf.track_id = t.id JOIN file f ON f.id = tf.file_id ORDER BY f.size DESC LIMIT 1");
        await Guest.Library.Commands.TrashTracksAsync([own]);
        await _pair.SyncedAsync();

        const string sizes = "SELECT CAST(f.size AS TEXT) FROM track t JOIN track_file tf ON tf.track_id = t.id JOIN file f ON f.id = tf.file_id WHERE t.state = 'active'";
        Assert.That(Host.Lines(sizes), Has.Length.EqualTo(1).And.EqualTo(Guest.Lines(sizes)));
    }

    [Test]
    public async Task ADeletion_KeepsItsTimeOverASecondDevice()
    {
        await using var laptop = await SyncSide.CreateAsync("Laptop");
        await Host.PutAsync(("One", 1), ("Two", 2));
        await _pair.SyncedAsync();
        var other = SyncPair.Of(laptop, Guest);
        await other.SyncedAsync();
        // Deleted on the computer an hour ago, deleted and wanted again on the laptop since.
        await TrashAsync(Host, "One");
        await MoveAsync(Host, "track", -3600);
        var kept = laptop.Track("One");
        await laptop.Library.Commands.TrashTracksAsync([kept]);
        await laptop.Library.Commands.RestoreTracksAsync([kept]);

        await _pair.SyncedAsync();
        Assert.That(Guest.Track("One"), Is.Zero);
        await other.SyncedAsync();
        await _pair.SyncedAsync();

        Assert.That((Host.Track("One") > 0, Guest.Track("One") > 0, laptop.Track("One") > 0), Is.EqualTo((true, true, true)));
    }

    [Test]
    public async Task AFileReplacedDuringTheSync_IsNotTrashed()
    {
        await Host.PutAsync(("One", 1));
        await _pair.SyncedAsync();
        var (list, top) = await Host.Synced.ReadAsync(Guest.Device.Id, null, CancellationToken.None);
        var track = list.Tracks.Single();
        Host.Put("One", 7);
        await Host.Library.ScanAsync();
        var plan = new SidePlan();
        plan.Trash.Add(new(track.Id, track.Files, Host.Time.GetUtcNow().ToUnixTimeMilliseconds()));

        var work = new SyncLibrary.Work(Guest.Device.Id, top, 0);
        await Host.Synced.PrepareAsync(plan, work, null, CancellationToken.None);

        Assert.That((work.Trashed, Host.Track("One")), Is.EqualTo((0, track.Id)));
    }

    [Test]
    public async Task WhatTheOwnerDoesDuringTheSync_IsNotOverwritten()
    {
        await Host.PutAsync(("One", 1), ("Two", 2));
        var id = await Host.Playlists.CreateAsync("Road", [Host.Track("One")]);
        var (list, top) = await Host.Synced.ReadAsync(Guest.Device.Id, null, CancellationToken.None);
        var uid = list.Playlists.Single().Uid;
        var one = Host.Track("One");
        await Host.Playlists.AddAsync(id, [Host.Track("Two")]);
        await Host.Favorites.AddAsync(one, "test");
        await RenameAsync(Host, "One", "One of mine");
        var now = Host.Time.GetUtcNow().ToUnixTimeMilliseconds();
        var plan = new SidePlan();
        plan.Playlists.Add(new(uid, uid, "Other", null, [], now));
        plan.Removals.Add(new(uid, now));
        plan.Flags.Add(new(new(one, 0), SyncFlagKind.Like, 0, now));
        plan.Tags.Add(new(new(one, 0), new("One of theirs", "Artist", null, null), now));

        var work = new SyncLibrary.Work(Guest.Device.Id, top, 0);
        await Host.Synced.PrepareAsync(plan, work, null, CancellationToken.None);
        await Host.Synced.CompleteAsync(plan, new Dictionary<long, SyncLibrary.Taken>(), work, null, CancellationToken.None);

        Assert.That(Host.Content, Does.Contain("list Road: One of mine, Two").And.Contain("One of mine / Artist / Artist like"));
    }

    [Test]
    public async Task AHiddenTrack_TakesNoPart()
    {
        await Host.PutAsync(("One", 1), ("Two", 2), ("Three", 3));
        await Host.Library.Commands.HideTracksAsync([Host.Track("One")]);
        await _pair.SyncedAsync();
        Assert.That((Guest.Track("One"), Active(Guest)), Is.EqualTo((0, 2)), "not sent");

        var (two, three) = (Host.Track("Two"), Host.Track("Three"));
        await Host.Library.Commands.HideTracksAsync([two, three]);
        await TrashAsync(Guest, "Two");
        await RenameAsync(Guest, "Three", "Three, corrected");
        await _pair.SyncedAsync();
        Assert.That((Host.Track("Two"), Host.Track("Three")), Is.EqualTo((two, three)), "neither deleted nor changed");

        // Shown again it is wanted.
        await Host.Library.Commands.UnhideTracksAsync([two, three]);
        await _pair.SyncedAsync();
        Assert.That((Guest.Track("Two") > 0, Host.Track("Three, corrected")), Is.EqualTo((true, three)));
    }

    [Test]
    public async Task AHiddenTrack_DoesNotComeBackUnderOtherTags()
    {
        await Host.PutAsync(("One", 1));
        await Host.Library.Commands.HideTracksAsync([Host.Track("One")]);
        await Guest.PutAsync(("One, corrected", 1), ("Two", 2));

        for (var i = 0; i < 2; i++)
        {
            var (host, guest) = await _pair.SyncedAsync();
            Assert.That((host.Added, host.Failed, guest.Added, guest.Failed), Is.EqualTo((1 - i, 0, 0, 0)));
        }

        Assert.That((Host.Track("One, corrected"), Host.Track("Two") > 0, Active(Guest)), Is.EqualTo((0, true, 2)));
    }

    [Test]
    public async Task WithoutSpaceOnBothSides_NoEntryOfAPlaylistIsLost()
    {
        await Host.PutAsync(("One", 1));
        var road = await Host.Playlists.CreateAsync("Road", [Host.Track("One")]);
        await _pair.SyncedAsync();
        await Host.PutAsync(("Of the computer", 2));
        await Guest.PutAsync(("Of the phone", 3));
        await Host.Playlists.AddAsync(road, [Host.Track("Of the computer")]);
        await Guest.Playlists.AddAsync(Guest.Library.Count("SELECT id FROM playlist WHERE name = 'Road'"), [Guest.Track("Of the phone")]);
        Host.Files.FreeSpace = Guest.Files.FreeSpace = 1000;
        var (host, guest) = await _pair.SyncedAsync();
        Assert.That((host.Failed, guest.Failed), Is.EqualTo((1, 1)));

        Host.Files.FreeSpace = Guest.Files.FreeSpace = null;
        await _pair.SyncedAsync();

        AssertSame();
        Assert.That(Host.Lines("SELECT r.title FROM playlist_item i JOIN track t ON t.id = i.track_id JOIN recording r ON r.id = t.recording_id"),
            Is.EquivalentTo(new[] { "One", "Of the computer", "Of the phone" }));
    }

    [Test]
    public async Task APlaylistOfThreeDevices_StaysOne()
    {
        await using var laptop = await SyncSide.CreateAsync("Laptop");
        foreach (var side in new[] { Host, Guest, laptop })
        {
            await side.PutAsync(("One", 1), ("Two", 2));
            await side.Playlists.CreateAsync("Road", [side.Track(side == Host ? "One" : "Two")]);
        }

        var other = SyncPair.Of(laptop, Guest);
        for (var round = 0; round < 3; round++)
        {
            await _pair.SyncedAsync();
            await other.SyncedAsync();
        }

        var uid = Guest.Lines("SELECT uid FROM playlist").Single();
        foreach (var title in new[] { "First", "Second" })
        {
            await Guest.Playlists.EditAsync(Guest.Library.Count("SELECT id FROM playlist"), title, null, null);
            await _pair.SyncedAsync();
            await other.SyncedAsync();
            Assert.That(new[] { Host.Lines("SELECT name FROM playlist"), laptop.Lines("SELECT name FROM playlist") }, Has.All.EqualTo(new[] { title }));
            Assert.That(Guest.Lines("SELECT uid FROM playlist"), Is.EqualTo(new[] { uid }));
        }
    }

    [Test]
    public async Task ARestoredTrack_BringsItsCorrection()
    {
        await Host.PutAsync(("One", 1), ("Two", 2));
        await _pair.SyncedAsync();
        await TrashAsync(Host, "One");
        await _pair.SyncedAsync();
        await Host.Library.Commands.RestoreTracksAsync([Host.Library.Count("SELECT id FROM track WHERE state = 'trashed'")]);
        await MoveAsync(Host, "track", 40);
        await RenameAsync(Host, "One", "One, corrected");

        await _pair.SyncedAsync();

        AssertSame();
        Assert.That(Guest.Track("One, corrected"), Is.Not.Zero);
        var (host, guest) = await _pair.SyncedAsync();
        Assert.That((host.Changed, guest.Changed), Is.EqualTo((0, 0)));
    }

    [Test]
    public async Task ALostFile_ComesBackIntoItsTrack()
    {
        await Host.PutAsync(("One", 1), ("Two", 2));
        await _pair.SyncedAsync();
        var one = Guest.Track("One");
        await Guest.Playlists.CreateAsync("Road", [one]);
        await Guest.Reactions.ReactAsync(one, Core.Recommendations.Control.TasteReaction.LessLike, "test");
        // The computer has corrected it meanwhile, so the file that comes has another hash and another name.
        await RenameAsync(Host, "One", "One, corrected");
        File.Delete(Guest.Lines($"SELECT f.path FROM file f JOIN track_file tf ON tf.file_id = f.id WHERE tf.track_id = {one}").Single());
        await Guest.Library.ScanAsync();

        var (_, guest) = await _pair.SyncedAsync();

        AssertSame();
        Assert.That((guest.Added, Active(Guest), Guest.Track("One, corrected")), Is.EqualTo((1, 2L, one)));
        Assert.That(Guest.Content, Does.Contain("list Road: One, corrected"));
        Assert.That(await Guest.Reactions.GivenAsync(one), Is.Not.Null);
    }

    [Test]
    public async Task ATrackInTwoEncodings_StaysOneAfterACorrection()
    {
        await Host.PutAsync(("One", 1));
        await Guest.PutAsync(("One", 9));
        await _pair.SyncedAsync();
        Assert.That((Active(Host), Active(Guest)), Is.EqualTo((1, 1)));
        await RenameAsync(Host, "One", "One, corrected");

        await _pair.SyncedAsync();

        AssertSame();
        Assert.That((Active(Host), Active(Guest)), Is.EqualTo((1, 1)));
    }

    [Test]
    public async Task ThePurgedFile_LeavesNoNoteForTheNextOneOfItsNumber()
    {
        await Host.PutAsync(("One", 1));
        await RenameAsync(Host, "One", "One, corrected");
        Assert.That(Host.Library.Count("SELECT count(*) FROM sync_change WHERE kind = 'tags'"), Is.EqualTo(1));
        await TrashAsync(Host, "One, corrected");
        await Host.Library.Commands.EmptyTrashAsync();
        Assert.That(Host.Library.Count("SELECT count(*) FROM sync_change WHERE kind = 'tags'"), Is.Zero);
    }

    [Test]
    public async Task ADeviceForgottenDuringItsGreeting_OrItsSync_IsStopped([Values(300, 1_700, 2_300, 4_000, 60_000)] int bytes)
    {
        Host.Put("One", 1, size: 200_000);
        await Host.Library.ScanAsync();
        await _pair.SyncedAsync();
        Host.Put("Two", 2, size: 200_000);
        await Host.Library.ScanAsync();
        var phone = (await Host.Device.DevicesAsync())!.Single().Id;
        Task<bool>? forgotten = null;
        Host.Wrap = stream => new TornStream(stream, bytes, () =>
        {
            forgotten = Host.Device.ForgetAsync(phone);
            // The key goes at once, the rest when the sync is over.
            Thread.Sleep(100);
        });

        var (_, guest) = await _pair.SyncAsync();

        Assert.That(await forgotten!.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(guest.Phase, Is.EqualTo(SyncPhase.Stopped));
        Assert.That(Host.Library.Count("SELECT (SELECT count(*) FROM sync_peer) + (SELECT count(*) FROM sync_pair)"), Is.Zero);
        Assert.That(await Host.Device.DevicesAsync(), Is.Empty);
    }

    [Test]
    public async Task DeletedPlaylists_ComeBack()
    {
        await Host.PutAsync(("One", 1));
        for (var i = 1; i <= 6; i++)
            await Host.Playlists.CreateAsync($"List {i}", [Host.Track("One")]);
        await _pair.SyncedAsync();
        foreach (var id in Guest.Lines("SELECT CAST(id AS TEXT) FROM playlist"))
            await Guest.Playlists.DeleteAsync(long.Parse(id, System.Globalization.CultureInfo.InvariantCulture), Guest.Library.Root);

        await _pair.SyncedAsync();

        Assert.That(Host.Lines("SELECT name FROM playlist"), Is.Empty);
        var removed = await Host.Device.RemovedPlaylistsAsync();
        Assert.That(removed, Has.Count.EqualTo(6));
        await Host.Device.BringBackAsync(removed.Single(p => p.Name == "List 3").Uid);
        Assert.That(await Host.Device.RemovedPlaylistsAsync(), Has.Count.EqualTo(5));
        await _pair.SyncedAsync();
        AssertSame();
        Assert.That(Guest.Content, Does.Contain("list List 3: One"));
    }

    [Test]
    public async Task ADeletedPlaylist_ComesBackWhole()
    {
        await Host.PutAsync(("One", 1));
        var list = await Host.Playlists.CreateAsync("Road", [Host.Track("One")]);
        await _pair.SyncedAsync();
        var picture = Path.Combine(Host.Library.Root, "road.jpg");
        await File.WriteAllBytesAsync(picture, [1, 2, 3]);
        await Host.DoAsync($"INSERT INTO playlist_folder (id, name, pos, created_at) VALUES (4, 'Trips', 0, 0); UPDATE playlist SET cover_path = '{picture}', folder_id = 4, "
            + $"exclude_from_recs = 1, source = 'link', origin_label = 'Import' WHERE id = {list}");
        const string all = "SELECT cover_path || folder_id || exclude_from_recs || source || origin_label || kind FROM playlist";
        var before = Host.Lines(all).Single();
        await Guest.Playlists.DeleteAsync(Guest.Library.Count("SELECT id FROM playlist"), Guest.Library.Root);

        await _pair.SyncedAsync();
        Assert.That((Host.Library.Count("SELECT count(*) FROM playlist"), File.Exists(picture)), Is.EqualTo((0L, true)));
        await Host.Device.BringBackAsync((await Host.Device.RemovedPlaylistsAsync()).Single().Uid);

        Assert.That(Host.Lines(all).Single(), Is.EqualTo(before));
        Assert.That(File.Exists(picture));

        // Once it cannot come back any more its picture goes too.
        await _pair.SyncedAsync();
        await Guest.Playlists.DeleteAsync(Guest.Library.Count("SELECT id FROM playlist"), Guest.Library.Root);
        await _pair.SyncedAsync();
        await Host.DoAsync("UPDATE sync_removed SET removed_at = 1");
        await _pair.SyncedAsync();
        Assert.That((Host.Library.Count("SELECT count(*) FROM sync_removed"), File.Exists(picture)), Is.EqualTo((0L, false)));
    }

    [Test]
    public async Task WithTheSwitchOff_NoFileLeavesTheDevice_WhateverTheOtherSideAnswers()
    {
        await Guest.PutAsync(("One", 1));
        var token = CancellationToken.None;
        using var door = LanSockets.Listen(0);
        var accepted = door.AcceptAsync(token);
        await using var phone = new SyncChannel(await LanSockets.ConnectAsync(System.Net.IPAddress.Loopback, door.Port, token));
        await using var computer = new SyncChannel(await accepted);
        var session = new SyncSession(phone, isHost: false, Guest.Synced, new string('c', 32), (_, _, _, _) => { }, music: false).RunAsync(token);

        for (var i = 0; i < 3; i++)
        {
            await computer.ReceiveAsync(SyncFrame.Clock, token);
            await computer.SendAsync(SyncFrame.Clock, new(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), SyncJson.Default.SyncClock, token);
        }

        Assert.That((await computer.ReceiveAsync(SyncFrame.Start, SyncJson.Default.SyncStart, token)).NoMusic, Is.True);
        await computer.SendAsync(SyncFrame.Base, new(null, new string('d', 32), true, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), SyncJson.Default.SyncBase, token);
        // The lists, then the hashes: the computer has nothing of either.
        long track = 0;
        for (var part = 0; part < 2; part++)
        {
            await computer.ReceiveAsync(SyncFrame.End, token);
            await computer.SendAsync(SyncFrame.End, token);
            while (await computer.ReadAsync(token) is { Kind: not SyncFrame.End } read)
            {
                if (read.Kind == SyncFrame.List)
                    track = SyncChannel.Read(read.Body, SyncJson.Default.SyncList).Tracks.Single().Id;
            }
        }

        await computer.ReceiveAsync(SyncFrame.End, token);
        await computer.SendAsync(SyncFrame.Want, new(track, 0, false), SyncJson.Default.SyncWant, token);

        Assert.That(track, Is.Positive);
        Assert.That(Assert.ThrowsAsync<SyncException>(() => session.WaitAsync(TimeSpan.FromSeconds(10)))!.Reason, Is.EqualTo(SyncFailure.Unexpected));
    }

    [Test]
    public async Task AnEditThatChangesNothing_IsNoLaterWord()
    {
        await Host.PutAsync(("One", 1), ("Two", 2));
        var road = await Host.Playlists.CreateAsync("Road", [Host.Track("One"), Host.Track("Two")]);
        await _pair.SyncedAsync();
        await Guest.Playlists.DeleteAsync(Guest.Library.Count("SELECT id FROM playlist"), Guest.Library.Root);

        await Host.Playlists.MoveAsync(road, Host.Track("One"), 0);
        await Host.Playlists.EditAsync(road, "Road", null, null);
        await _pair.SyncedAsync();

        Assert.That((Host.Lines("SELECT name FROM playlist"), Guest.Lines("SELECT name FROM playlist")), Is.EqualTo((Array.Empty<string>(), Array.Empty<string>())));
    }

    [Test]
    public async Task ATrackInTheTrashWithoutItsFile_ComesBackInItsPlace()
    {
        await Host.PutAsync(("One", 1));
        await _pair.SyncedAsync();
        await TrashAsync(Host, "One");
        await _pair.SyncedAsync();
        File.Delete(Guest.Lines("SELECT path FROM file")[0]);
        await Guest.Library.ScanAsync();
        await Host.Library.Commands.RestoreTracksAsync([Host.Library.Count("SELECT id FROM track")]);

        await _pair.SyncedAsync();

        Assert.That(Guest.Lines("SELECT t.state || ' ' || f.publish_state FROM track t JOIN track_file tf ON tf.track_id = t.id JOIN file f ON f.id = tf.file_id"),
            Is.EqualTo(new[] { "active published" }));
    }

    [Test]
    public async Task ALikedAlbumWithoutAnIdentifier_IsLikedOnBoth()
    {
        Host.Put("One", 1, "Кино", "Группа крови", 1);
        await Host.Library.ScanAsync();
        await Host.Favorites.ToggleReleaseAsync(Host.Library.Count("SELECT id FROM release LIMIT 1"), "test");

        await _pair.SyncedAsync();

        const string liked = "SELECT g.title FROM feedback f JOIN release_group g ON g.id = f.target_id WHERE f.target_type = 'release_group' AND f.kind = 'like'";
        Assert.That(Guest.Lines(liked), Is.EqualTo(new[] { "Группа крови" }));
        await Guest.Favorites.ToggleReleaseAsync(Guest.Library.Count("SELECT id FROM release LIMIT 1"), "test");
        await MoveAsync(Guest, "feedback", 40);
        await _pair.SyncedAsync();
        Assert.That(Host.Lines(liked), Is.Empty);
    }

    [Test]
    public async Task TwoBreaksAtTheLastWord_KeepTheCommonSync()
    {
        await Host.PutAsync(("One", 1), ("Two", 2));
        await _pair.SyncedAsync();
        await Guest.DoAsync("CREATE TABLE kept AS SELECT * FROM sync_peer");
        for (var i = 0; i < 2; i++)
        {
            await _pair.SyncedAsync();
            // The computer has written the end down, the phone never heard of it.
            await Guest.DoAsync("DELETE FROM sync_peer; INSERT INTO sync_peer SELECT * FROM kept");
        }

        await TrashAsync(Guest, "One");
        await MoveAsync(Guest, "track", 40);
        var (host, _) = await _pair.SyncedAsync();

        Assert.That((host.Trashed, Host.Track("One")), Is.EqualTo((1, 0)));
    }

    [Test]
    public async Task AFailedNewPairing_LeavesTheOldOneAtWork()
    {
        await _pair.SyncedAsync();
        var computer = (await Guest.Device.DevicesAsync())!.Single().Id;
        Guest.Secrets.SaveFailure = new IOException();
        await Guest.Device.PairAsync((await _pair.OpenAsync()).Picture);
        Assert.That(Guest.Device.Status.Failure, Is.EqualTo(SyncFailure.NoSecrets));
        Guest.Secrets.SaveFailure = null;
        Guest.Restart();

        await Guest.Device.SyncAsync(computer);
        Assert.That(Guest.Device.Status.Phase, Is.EqualTo(SyncPhase.Done), "with the key of before");
        await SyncPair.UntilAsync(() => !Host.Device.Status.IsRunning);
        await Guest.Device.PairAsync((await _pair.OpenAsync()).Picture);
        Assert.That(Guest.Device.Status.Phase, Is.EqualTo(SyncPhase.Done), "with a new one");
        await SyncPair.UntilAsync(() => !Host.Device.Status.IsRunning);
        Guest.Restart();
        await Guest.Device.SyncAsync(computer);
        Assert.That(Guest.Device.Status.Phase, Is.EqualTo(SyncPhase.Done));
    }

    [Test]
    public async Task ASyncWithASecondComputer_KeepsWhatTheFirstHasSent()
    {
        await using var laptop = await SyncSide.CreateAsync("Laptop");
        Host.Put("One", 1, size: 600_000);
        await Host.Library.ScanAsync();
        Guest.Wrap = stream => new TornStream(stream, 400_000);
        await _pair.SyncAsync();
        Guest.Wrap = null;
        long Received() => new DirectoryInfo(Guest.Safety.Directories.StagingDirectory).EnumerateFiles("*.part", SearchOption.AllDirectories).Sum(f => f.Length);
        var received = Received();
        Assert.That(received, Is.Positive);

        await SyncPair.Of(laptop, Guest).SyncedAsync();

        Assert.That(Received(), Is.EqualTo(received));
        await _pair.SyncedAsync();
        Assert.That((Guest.Track("One") > 0, Received()), Is.EqualTo((true, 0L)));
    }

    [Test]
    public async Task TheCode_AppearsWhenTheNetworkIsBack()
    {
        Host.IsOnline = false;
        Host.Device.Open();
        await SyncPair.UntilAsync(() => Host.Device.Status is { Phase: SyncPhase.Waiting, Offer: null, Failure: SyncFailure.NoNetwork });
        Host.IsOnline = true;
        await SyncPair.UntilAsync(() => Host.Device.Status is { Offer: not null, Failure: SyncFailure.None });
    }

    [Test]
    public async Task ALongPlaylist_IsWrittenQuickly()
    {
        const int many = 20_000;
        await Host.DoAsync($"""
            WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {many}) INSERT INTO recording (id, title) SELECT i, 'Song ' || i FROM n;
            INSERT INTO track (id, recording_id, title_norm, added_at) SELECT id, id, lower(title), 1 FROM recording;
            """);
        await Host.Playlists.CreateAsync("Road", [.. Enumerable.Range(1, many).Select(i => (long)i)]);
        var uid = Host.Lines("SELECT uid FROM playlist").Single();
        var plan = new SidePlan();
        plan.Shared.UnionWith(Enumerable.Range(1, many).Select(i => (long)i));
        plan.Playlists.Add(new(uid, uid, "Road", null, [.. Enumerable.Range(1, many).Reverse().Select(i => new SyncRef(i, i))], Host.Time.GetUtcNow().ToUnixTimeMilliseconds()));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await Host.Synced.CompleteAsync(plan, new Dictionary<long, SyncLibrary.Taken>(), new("p", long.MaxValue, 0), null, CancellationToken.None);

        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)));
        Assert.That(Host.Library.Count("SELECT track_id FROM playlist_item ORDER BY pos LIMIT 1"), Is.EqualTo(many));
        TestContext.Out.WriteLine(watch.Elapsed);
    }
}
