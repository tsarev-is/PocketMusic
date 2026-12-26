using System.Net;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Sync;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Sync;

/// <summary>
/// Two libraries in one process sync over a real connection.
/// </summary>
[TestFixture]
public sealed class DeviceSyncTests
{
    private SyncPair _pair = null!;

    private SyncSide Host => _pair.Host;

    private SyncSide Guest => _pair.Guest;

    [SetUp]
    public async Task SetUp() => _pair = await SyncPair.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _pair.DisposeAsync();

    private void AssertSame()
    {
        Assert.That(Guest.Content, Is.EqualTo(Host.Content));
    }

    [Test]
    public async Task TheFirstSync_BringsEverythingToBothSides_AndTheNextOneChangesNothing()
    {
        Host.Put("One", 1, "Кино", "Группа крови", 1);
        Host.Put("Two", 2, "Кино", "Группа крови", 2);
        await File.WriteAllBytesAsync(Host.Library.Lib("Кино", "cover.jpg"), Metadata.CoverFixtures.Image(300));
        await Host.Library.ScanAsync();
        await Guest.PutAsync(("Three", 3), ("Four", 4));
        await Host.Favorites.AddAsync(Host.Track("One"), "test");
        await Guest.Reactions.NeverArtistAsync("Somebody", null, null, "test");
        await Guest.Reactions.ReactAsync(Guest.Track("Three"), TasteReaction.LessLike, "test");
        await Host.Playlists.CreateAsync("Road", [Host.Track("Two"), Host.Track("One")]);

        var (host, guest) = await _pair.SyncedAsync();

        AssertSame();
        Assert.Multiple(() =>
        {
            Assert.That((host.Added, guest.Added, host.Failed, guest.Failed), Is.EqualTo((2, 2, 0, 0)));
            Assert.That(Guest.Content, Does.Contain("track One / Кино / Группа крови like").And.Contain("track Four").And.Contain("list Road: Two, One"));
            Assert.That(Host.Lines("SELECT a.name FROM feedback f JOIN network_artist a ON a.num = -f.target_id WHERE f.kind = 'never'"), Is.EqualTo(new[] { "Somebody" }));
            Assert.That(Guest.Library.Count("SELECT count(*) FROM file WHERE artwork_id IS NOT NULL OR folder_artwork_id IS NOT NULL"), Is.EqualTo(2), "the cover");
            Assert.That(Guest.Library.Count("SELECT count(*) FROM file WHERE publish_state = 'published'"), Is.EqualTo(4));
        });
        Assert.That((await Host.Reactions.GivenAsync(Host.Track("Three")))?.Reaction, Is.EqualTo(TasteReaction.LessLike));

        (host, guest) = await _pair.SyncedAsync();
        Assert.That((host, guest), Is.EqualTo((new SyncResult() { FailedTitles = host.FailedTitles }, new SyncResult() { FailedTitles = guest.FailedTitles })));
        AssertSame();
    }

    [Test]
    public async Task ACoverTheAppKeepsForAnAlbum_ComesWithItsMusic()
    {
        Host.Put("One", 1, "Кино", "Группа крови", 1);
        await Host.Library.ScanAsync();
        // The way a downloaded track without a picture of its own has it: only the album knows the cover, and it lies in the folder of the app.
        Directory.CreateDirectory(Host.Covers.AssetFolder);
        var cover = Path.Combine(Host.Covers.AssetFolder, "one.jpg");
        await File.WriteAllBytesAsync(cover, Metadata.CoverFixtures.Image(300));
        await Host.Library.Writer.ExecuteAsync(c =>
        {
            using var command = c.CreateCommand();
            command.CommandText = """
                INSERT INTO artwork (sha256, source_kind, source_path, width, height, mime) VALUES ('one', 'folder', $path, 300, 300, 'image/jpeg');
                UPDATE release SET artwork_id = last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$path", cover);
            command.ExecuteNonQuery();
        });

        await _pair.SyncedAsync();

        Assert.That(Guest.Library.Count("SELECT count(*) FROM release WHERE artwork_id IS NOT NULL"), Is.EqualTo(1));
    }

    [Test]
    public async Task TheSameRecording_IsNotCopied_WhateverItsTags()
    {
        var same = Host.Put("Same file", 1);
        File.Copy(same, Guest.Library.Lib("Same file.mp3"));
        Host.Put("Same audio", 2);
        Guest.Put("Same audio, other tags", 2, "Another");
        // Another file of the same song: known by its names.
        Host.Put("Same song", 3, "Кино", "Album", 3);
        Guest.Put("same song", 4, "КИНО", "Album", 3);
        await Host.Library.ScanAsync();
        await Guest.Library.ScanAsync();

        var (host, guest) = await _pair.SyncedAsync();

        Assert.That((host.Added, guest.Added), Is.EqualTo((0, 0)));
        Assert.That((Host.Library.Count("SELECT count(*) FROM track"), Guest.Library.Count("SELECT count(*) FROM track")), Is.EqualTo((3, 3)));
    }

    [Test]
    public async Task Corrections_GoOver_AndTheLaterOfTwoWins([Values(0, 60, -60)] int minutes)
    {
        Host.Put("One", 1, album: "Album", number: 1);
        Host.Put("Two", 2, album: "Album", number: 2);
        await Host.Library.ScanAsync();
        await _pair.SyncedAsync();
        await RenameAsync(Host, "One", "One, corrected");
        // Both sides correct the second one, the phone later; its clock may be an hour wrong.
        await RenameAsync(Host, "Two", "Two of the computer");
        await RenameAsync(Guest, "Two", "Two of the phone");
        await Host.DoAsync("UPDATE sync_change SET at = at - 60000 WHERE kind = 'tags'");
        await Guest.SetClockAsync(TimeSpan.FromMinutes(minutes));

        var (host, guest) = await _pair.SyncedAsync();

        AssertSame();
        Assert.Multiple(() =>
        {
            Assert.That(Host.Content, Does.Contain("One, corrected").And.Contain("Two of the phone"));
            Assert.That((host.Changed, guest.Changed, host.Failed, guest.Failed), Is.EqualTo((1, 1, 0, 0)));
        });
        Assert.That(Directory.EnumerateFiles(Guest.Library.LibraryRoot, "*.mp3", SearchOption.AllDirectories)
            .Select(path => Guest.Library.Tags.Read(path, ContainerSniffer.Sniff(path)).Title), Does.Contain("One, corrected"), "in the file itself");

        (host, guest) = await _pair.SyncedAsync();
        Assert.That((host.Changed, guest.Changed), Is.EqualTo((0, 0)));
    }

    // A WebM takes no tags: its names are in the library of each device only.
    [Test]
    public async Task ASongThatGoesToAnotherAlbum_GoesThereOnBoth_AlsoWithoutTagsInItsFile()
    {
        foreach (var title in new[] { "Zaritsa", "Kalinka" })
            AudioFiles.Copy("webm-opus.webm", Host.Library.Lib(title + ".webm"));
        await File.AppendAllTextAsync(Host.Library.Lib("Kalinka.webm"), "another file");
        await Host.Library.ScanAsync();
        await MoveAsync("Zaritsa", "Zaritsa", 3);
        await MoveAsync("Kalinka", "Slavic Roots", 4);
        await _pair.SyncedAsync();
        Assert.That(Albums(Guest), Is.EqualTo(new[] { "Slavic Roots|4|Kalinka", "Zaritsa|3|Zaritsa" }));

        await MoveAsync("Zaritsa", "Slavic Roots", 1);
        await _pair.SyncedAsync();

        AssertSame();
        Assert.That(Albums(Guest), Is.EqualTo(new[] { "Slavic Roots|1|Zaritsa", "Slavic Roots|4|Kalinka" }));
        Assert.That(Guest.Library.Count("SELECT count(DISTINCT release_id) FROM track"), Is.EqualTo(1));

        static string[] Albums(SyncSide side) => side.Lines("SELECT r.title || '|' || t.track_no || '|' || s.title FROM track t JOIN release r ON r.id = t.release_id JOIN recording s ON s.id = t.recording_id ORDER BY 1");

        async Task MoveAsync(string title, string album, int number)
        {
            var track = Host.Track(title);
            var form = (await Host.Tags.ReadAsync(track))!;
            var result = await Host.Tags.SaveTrackAsync(track, form.Tags with { Artist = "Kraenkova", Album = album, TrackNumber = number }, form.Tags);
            Assert.That((result.Changed, result.Failed), Is.EqualTo((1, 0)));
        }
    }

    private static async Task RenameAsync(SyncSide side, string title, string next)
    {
        var track = side.Track(title);
        var form = (await side.Tags.ReadAsync(track))!;
        var result = await side.Tags.SaveTrackAsync(track, form.Tags with { Title = next }, form.Tags);
        Assert.That((result.Changed, result.Failed), Is.EqualTo((1, 0)));
    }

    [Test]
    public async Task LikesAndPlaylists_AreTakenBackToo()
    {
        await Host.PutAsync(("One", 1), ("Two", 2), ("Three", 3));
        await Host.Favorites.AddAsync(Host.Track("One"), "test");
        var list = await Host.Playlists.CreateAsync("Road", [Host.Track("One"), Host.Track("Two"), Host.Track("Three")]);
        var other = await Host.Playlists.CreateAsync("Old", [Host.Track("One")]);
        await _pair.SyncedAsync();
        AssertSame();

        await Guest.Favorites.RemoveAsync(Guest.Track("One"));
        await Guest.Favorites.AddAsync(Guest.Track("Two"), "test");
        var there = Guest.Library.Count("SELECT id FROM playlist WHERE name = 'Road'");
        await Guest.Playlists.MoveAsync(there, Guest.Track("Three"), 0);
        await Guest.Playlists.EditAsync(there, "Long road", null, null);
        await Host.Playlists.DeleteAsync(other, Host.Library.Root);
        await _pair.SyncedAsync();

        AssertSame();
        Assert.That(Host.Content, Does.Contain("list Long road: Three, One, Two").And.Contain("Two / Artist / Artist like").And.Not.Contain("One / Artist / Artist like").And.Not.Contain("Old"));
        Assert.That(Host.Library.Count($"SELECT count(*) FROM playlist WHERE id = {list}"), Is.EqualTo(1), "the same playlist, not a new one");
    }

    [Test]
    public async Task ADeletedTrack_GoesToTheTrash_AndComesBackFromIt()
    {
        await Host.PutAsync(("One", 1), ("Two", 2), ("Three", 3));
        await _pair.SyncedAsync();
        await Guest.Library.Commands.TrashTracksAsync([Guest.Track("Two")]);

        var (host, _) = await _pair.SyncedAsync();

        AssertSame();
        Assert.Multiple(() =>
        {
            Assert.That(host.Trashed, Is.EqualTo(1));
            Assert.That(Host.Track("Two"), Is.Zero);
            Assert.That(File.Exists(Host.Library.Lib("Artist", "Two.mp3")), "the file is still there");
        });

        await Host.Library.Commands.RestoreTracksAsync([Host.Library.Count("SELECT id FROM track WHERE state = 'trashed'")]);
        var (_, guest) = await _pair.SyncedAsync();
        AssertSame();
        Assert.That((guest.Added, Guest.Track("Two") > 0), Is.EqualTo((1, true)));
    }

    [Test]
    public async Task TheFirstSync_RemovesNothing()
    {
        await Host.PutAsync(("One", 1), ("Two", 2));
        await Guest.PutAsync(("One", 1), ("Two", 2));
        await Guest.Library.Commands.TrashTracksAsync([Guest.Track("Two")]);

        var (host, guest) = await _pair.SyncedAsync();

        AssertSame();
        Assert.That((host.Trashed, guest.Trashed, Host.Track("Two") > 0), Is.EqualTo((0, 0, true)));
    }

    [Test]
    public async Task Removals_GoToTheTrashOnBoth_HoweverMany()
    {
        await Host.PutAsync([.. Enumerable.Range(1, 12).Select(n => ($"Track {n}", n))]);
        await _pair.SyncedAsync();
        await Guest.Library.Commands.TrashTracksAsync([.. Enumerable.Range(1, 8).Select(n => Guest.Track($"Track {n}"))]);

        var (host, guest) = await _pair.SyncedAsync();

        AssertSame();
        Assert.That((host.Trashed, guest.Trashed), Is.EqualTo((8, 0)));
        Assert.That(Host.Library.Count("SELECT count(*) FROM track WHERE state = 'trashed'"), Is.EqualTo(8), "they can be brought back");
    }

    [Test]
    public async Task AMissingFolder_StopsTheSync_AndDeletesNothing()
    {
        await Host.PutAsync(("One", 1));
        await _pair.SyncedAsync();
        Directory.Move(Guest.Library.LibraryRoot, Guest.Library.LibraryRoot + "-away");

        var (host, guest) = await _pair.SyncAsync();

        Assert.That((guest.Failure, host.Failure), Is.EqualTo((SyncFailure.NoFolder, SyncFailure.NoFolderThere)));
        Assert.That(Host.Track("One"), Is.Not.Zero);
    }

    [Test]
    public async Task ATornConnection_LeavesBothValid_AndTheNextSyncGoesOn([Values(5_000, 20_000, 700_000, 1_200_000, 2_900_000)] int bytes, [Values] bool atHost)
    {
        const int size = 600_000;
        foreach (var (title, sound) in new[] { ("One", 1), ("Two", 2), ("Three", 3) })
            Host.Put(title, sound, size: size);
        foreach (var (title, sound) in new[] { ("Four", 4), ("Five", 5) })
            Guest.Put(title, sound, size: size);
        await Host.Library.ScanAsync();
        await Guest.Library.ScanAsync();
        await Host.Playlists.CreateAsync("Road", [Host.Track("Two"), Host.Track("One")]);
        TornStream? torn = null, whole = null;
        (atHost ? Host : Guest).Wrap = stream => torn = new(stream, bytes);

        var (_, first) = await _pair.SyncAsync();

        Assert.That(first.Failure, Is.EqualTo(SyncFailure.Lost));
        Host.Wrap = null;
        Guest.Wrap = stream => whole = new(stream, long.MaxValue);
        TestContext.Out.WriteLine($"{first}; {Guest.Library.Count("SELECT count(*) FROM track")} tracks on the phone");
        foreach (var side in new[] { Host, Guest })
            Assert.That(side.Library.Count("SELECT count(*) FROM file WHERE publish_state = 'published'"), Is.EqualTo(side.Library.Count("SELECT count(*) FROM track")));
        var before = (Host: Host.Library.Count("SELECT count(*) FROM track"), Guest: Guest.Library.Count("SELECT count(*) FROM track"));
        var (host, guest) = await _pair.SyncedAsync();
        AssertSame();
        Assert.That((Host.Library.Count("SELECT count(*) FROM track"), Guest.Library.Count("SELECT count(*) FROM track")), Is.EqualTo((5, 5)));
        Assert.That((before.Host + host.Added, before.Guest + guest.Added), Is.EqualTo((5, 5)), "what had arrived was not copied again");
        // The part of a file that had arrived is not sent again either: at most one piece is lost.
        Assert.That(whole!.Through + (atHost ? 0 : torn!.Through), Is.LessThan(5 * size + 400_000));
        Assert.That(Directory.Exists(Path.Combine(Guest.Safety.Directories.StagingDirectory, "sync"))
            ? Directory.GetDirectories(Path.Combine(Guest.Safety.Directories.StagingDirectory, "sync")) : [], Is.Empty);
    }

    [Test]
    public async Task AConnectionTornWhileTheLibraryIsWritten_OrAtTheLastWord_LosesNothing([Values] bool lastWord)
    {
        await Host.PutAsync(("One", 1), ("Two", 2), ("Three", 3));
        await _pair.SyncedAsync();
        await Host.Favorites.AddAsync(Host.Track("One"), "test");
        await Host.Library.Commands.TrashTracksAsync([Host.Track("Three")]);
        await Guest.Playlists.CreateAsync("Road", [Guest.Track("Two"), Guest.Track("One")]);
        TornStream? torn = null;
        Guest.Wrap = stream => torn = new(stream, long.MaxValue);
        Guest.Device.Changed += () =>
        {
            if (!lastWord && Guest.Device.Status.Phase == SyncPhase.Applying)
                torn!.Tear();
        };
        if (lastWord)
        {
            // The computer has written the end down, the phone never heard of it.
            await _pair.SyncedAsync();
            await Guest.DoAsync("UPDATE sync_peer SET last_id = before_id, last_seq = before_seq, before_id = NULL, before_seq = 0");
        }
        else
        {
            Assert.That((await _pair.SyncAsync()).Guest.Failure, Is.EqualTo(SyncFailure.Lost));
        }

        Guest.Wrap = null;
        Guest.Restart();
        await Guest.Library.Commands.TrashTracksAsync([Guest.Track("Two")]);
        await _pair.SyncedAsync();

        AssertSame();
        Assert.That(Host.Content, Does.Contain("One / Artist / Artist like").And.Contain("list Road: One").And.Not.Contain("Three").And.Not.Contain("track Two"));
    }

    [Test]
    public async Task ASyncStoppedByTheSystem_SaysThatTheConnectionWasLost()
    {
        Host.Put("One", 1, size: 500_000);
        await Host.Library.ScanAsync();
        Guest.Wrap = stream => new TornStream(stream, 300_000, Guest.SystemStop.Cancel);

        var (_, guest) = await _pair.SyncAsync();

        Assert.That(guest.Failure, Is.EqualTo(SyncFailure.Lost), "Android stops the job when Wi-Fi is gone; nobody has cancelled the sync");
        (Guest.Wrap, Guest.SystemStop) = (null, new());
        await _pair.SyncedAsync();
        AssertSame();
    }

    [Test]
    public async Task ACancelledSync_SaysSoOnBothSides()
    {
        Host.Put("One", 1, size: 500_000);
        Host.Put("Two", 2, size: 500_000);
        await Host.Library.ScanAsync();
        Guest.Wrap = stream => new TornStream(stream, 300_000, Guest.Device.Cancel);

        var (host, guest) = await _pair.SyncAsync();

        Assert.That((guest.Failure, host.Failure), Is.EqualTo((SyncFailure.Cancelled, SyncFailure.CancelledThere)));
        Guest.Wrap = null;
        await _pair.SyncedAsync();
        AssertSame();
    }

    [Test]
    public async Task WithoutSpace_TheRestIsSynced_AndTheTracksAreNamed()
    {
        await Host.PutAsync(("One", 1), ("Two", 2));
        await Guest.PutAsync(("Three", 3));
        Guest.Files.FreeSpace = 1000;

        var (host, guest) = await _pair.SyncedAsync();

        Assert.Multiple(() =>
        {
            Assert.That((guest.NoSpace, guest.Failed, guest.Added), Is.EqualTo((true, 2, 0)));
            Assert.That(guest.FailedTitles, Is.EquivalentTo(new[] { "One", "Two" }));
            Assert.That((host.Added, host.NoSpace), Is.EqualTo((1, false)));
        });

        Guest.Files.FreeSpace = null;
        (_, guest) = await _pair.SyncedAsync();
        Assert.That((guest.Added, Host.Track("One") > 0), Is.EqualTo((2, true)), "what did not fit is no deletion");
        AssertSame();
    }

    [Test]
    public async Task ACode_WorksOnce_AndNotForLong()
    {
        var offer = await _pair.OpenAsync();
        Host.Time.Shift = DeviceSync.CodeLife + TimeSpan.FromSeconds(1);
        await Guest.Device.PairAsync(offer.Picture);
        Assert.That(Guest.Device.Status.Failure, Is.EqualTo(SyncFailure.CodeRefused), "expired");

        var next = Host.Device.Status.Offer!;
        Assert.That(next.Picture, Is.Not.EqualTo(offer.Picture));
        await Guest.Device.PairAsync(next.Typed);
        Assert.That(Guest.Device.Status.Phase, Is.EqualTo(SyncPhase.Done), "typed by hand: " + Guest.Device.Status);
        await SyncPair.UntilAsync(() => !Host.Device.Status.IsRunning);

        await using var stranger = await SyncSide.CreateAsync("Stranger");
        await stranger.Device.PairAsync(next.Picture);
        Assert.That(stranger.Device.Status.Failure, Is.EqualTo(SyncFailure.CodeRefused), "used");
        Assert.That(await Host.Device.DevicesAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AWrongSecret_IsRefused_AndEndsTheCodeAfterSomeTries()
    {
        var offer = await _pair.OpenAsync();
        var code = SyncCode.Parse(offer.Typed)!;
        var wrong = (code with { Secret = new byte[SyncCode.SecretBytes] }).ToTyped(IPAddress.Loopback);
        for (var i = 0; i < 6; i++)
        {
            await Guest.Device.PairAsync(wrong);
            Assert.That(Guest.Device.Status.Failure, Is.EqualTo(SyncFailure.CodeRefused));
        }

        await SyncPair.UntilAsync(() => Host.Device.Status.Offer?.Picture != offer.Picture);
        await Guest.Device.PairAsync(offer.Picture);
        Assert.That(Guest.Device.Status.Failure, Is.EqualTo(SyncFailure.CodeRefused));
        Assert.That(await Host.Device.DevicesAsync(), Is.Empty);
    }

    [Test]
    public async Task AnotherCertificate_IsNotSpokenTo()
    {
        var offer = await _pair.OpenAsync();
        var code = SyncCode.Parse(offer.Picture)!;
        await Guest.Device.PairAsync((code with { Fingerprint = new byte[32] }).ToPicture());
        Assert.That(Guest.Device.Status.Phase, Is.EqualTo(SyncPhase.Stopped));
        Assert.That(await Guest.Device.DevicesAsync(), Is.Empty);
    }

    [Test]
    public async Task AForgottenDevice_IsLetInOnlyWithANewCode([Values] bool atHost)
    {
        await _pair.SyncedAsync();
        var (forgetting, other) = atHost ? (Host, Guest) : (Guest, Host);
        Assert.That(await forgetting.Device.ForgetAsync((await forgetting.Device.DevicesAsync())!.Single().Id));
        Assert.That(await forgetting.Device.DevicesAsync(), Is.Empty);
        if (atHost)
        {
            await other.Device.SyncAsync((await other.Device.DevicesAsync())!.Single().Id);
            Assert.That(other.Device.Status.Failure, Is.EqualTo(SyncFailure.NotPaired));
        }

        await Guest.Device.PairAsync((await _pair.OpenAsync()).Picture);
        Assert.That(Guest.Device.Status.Phase, Is.EqualTo(SyncPhase.Done));
        Assert.That(await Host.Device.DevicesAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ThePair_IsKeptOverARestart_AndTheComputerMayMoveToAnotherPort()
    {
        await Host.PutAsync(("One", 1));
        await _pair.SyncedAsync();
        Guest.Restart();
        Assert.That((await Guest.Device.DevicesAsync())!.Single(), Has.Property("Name").EqualTo("Computer").And.Property("LastAt").Not.Null);
        var (_, guest) = await _pair.SyncedAsync();
        Assert.That(guest.Added, Is.Zero);
        // The page is closed: nobody listens.
        Host.Device.Close();
        await SyncPair.UntilAsync(() => Host.Device.Port == 0);
        await Guest.Device.SyncAsync((await Guest.Device.DevicesAsync())!.Single().Id);
        Assert.That(Guest.Device.Status.Failure, Is.EqualTo(SyncFailure.NotFound));
    }

    [Test]
    public async Task AComputerAtWork_IsBusyForOthers()
    {
        await Host.PutAsync([.. Enumerable.Range(1, 12).Select(n => ($"Track {n}", n))]);
        await _pair.SyncedAsync();
        await using var other = await SyncSide.CreateAsync("Other phone");
        await SyncPair.UntilAsync(() => Host.Device.Status.Phase == SyncPhase.Done);
        Host.Device.Dismiss();
        await other.Device.PairAsync((await _pair.OpenAsync()).Picture);
        await SyncPair.UntilAsync(() => !Host.Device.Status.IsRunning);
        await Guest.Library.Commands.TrashTracksAsync([.. Enumerable.Range(1, 8).Select(n => Guest.Track($"Track {n}"))]);
        using var work = new HeldSync(Host.Device);
        var sync = Guest.Device.SyncAsync((await Guest.Device.DevicesAsync())!.Single().Id);
        await SyncPair.UntilAsync(() => work.IsHeld);

        await other.Device.SyncAsync((await other.Device.DevicesAsync())!.Single().Id);

        Assert.That(other.Device.Status.Failure, Is.EqualTo(SyncFailure.Busy));
        work.Dispose();
        await sync;
        Assert.That(Guest.Device.Status.Phase, Is.EqualTo(SyncPhase.Done));
    }

    [Test]
    public async Task ARestore_EndsTheSyncFirst_AndLetsNoneBeginUntilItIsDone()
    {
        await Host.PutAsync([.. Enumerable.Range(1, 12).Select(n => ($"Track {n}", n))]);
        await _pair.SyncedAsync();
        await Guest.Library.Commands.TrashTracksAsync([.. Enumerable.Range(1, 8).Select(n => Guest.Track($"Track {n}"))]);
        var computer = (await Guest.Device.DevicesAsync())!.Single().Id;
        var work = new HeldSync(Host.Device);
        var sync = Guest.Device.SyncAsync(computer);
        await SyncPair.UntilAsync(() => work.IsHeld);
        Core.DataSafety.Restore.IRestoreParticipant restore = Host.Device;

        var ends = restore.BeforeSwitchAsync();
        work.Dispose();
        await ends.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(Host.Device.Status.Failure, Is.EqualTo(SyncFailure.Cancelled));
        await sync;
        Assert.That(Guest.Device.Status.Failure, Is.EqualTo(SyncFailure.CancelledThere));
        await Guest.Device.SyncAsync(computer);
        Assert.That(Guest.Device.Status.Failure, Is.EqualTo(SyncFailure.Busy));
        await restore.AfterSwitchAsync(true);
        await Guest.Device.SyncAsync(computer);
        Assert.That(Guest.Device.Status.Phase, Is.EqualTo(SyncPhase.Done));
    }

    [Test]
    public async Task ALockedKeyStore_IsSaid_AndLosesNoPair()
    {
        await _pair.SyncedAsync();
        Guest.Restart();
        Guest.Secrets.IsUnavailable = true;
        Assert.That(await Guest.Device.DevicesAsync(), Is.Null);
        await Guest.Device.PairAsync((await _pair.OpenAsync()).Picture);
        Assert.That(Guest.Device.Status.Failure, Is.EqualTo(SyncFailure.NoSecrets));
        Guest.Secrets.IsUnavailable = false;
        Assert.That(await Guest.Device.DevicesAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task HostileNames_StayInsideTheMusicFolder()
    {
        File.Move(Host.Put("harmless", 1, folder: "plain"), Host.Library.Lib("plain", "x.mp3"));
        AudioFiles.Tagged(Host.Library.Lib("plain", "x.mp3"), "../../../evil", "../..", "..\\..\\up");
        Host.Put("con", 2, "/etc/passwd", folder: "plain2");
        await Host.Library.ScanAsync();

        await _pair.SyncedAsync();

        var paths = Guest.Lines("SELECT path FROM file");
        Assert.That(paths, Has.Length.EqualTo(2));
        Assert.That(paths.Select(Path.GetFullPath), Has.All.StartWith(Guest.Library.LibraryRoot + Path.DirectorySeparatorChar));
        Assert.That(Directory.EnumerateFiles(Guest.Library.Root, "*.mp3", SearchOption.AllDirectories), Is.EquivalentTo(paths));
    }
}

/// <summary>
/// Stops a sync in its middle, until it is disposed of.
/// </summary>
internal sealed class HeldSync : IDisposable
{
    private readonly DeviceSync _device;
    private readonly ManualResetEventSlim _gate = new();

    public HeldSync(DeviceSync device)
    {
        _device = device;
        device.Changed += Hold;
    }

    public bool IsHeld { get; private set; }

    private void Hold()
    {
        if (_device.Status.Phase != SyncPhase.Comparing || _gate.IsSet)
            return;
        IsHeld = true;
        _gate.Wait();
    }

    public void Dispose()
    {
        _device.Changed -= Hold;
        _gate.Set();
    }
}
