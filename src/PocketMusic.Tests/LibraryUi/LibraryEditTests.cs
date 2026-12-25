using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.LibraryUi;

public sealed class LibraryEditTests
{
    private TempLibrary lib = null!;
    private PinService pins = null!;
    private PlaylistService playlists = null!;
    [SetUp]
    public async Task SetUp()
    {
        lib = await TempLibrary.CreateAsync();
        pins = new(lib.Writer); playlists = new(lib.Writer, lib.Time);
        await UiCollection.Seed(lib);
    }
    [TearDown]
    public async Task TearDown() => await lib.DisposeAsync();

    [Test]
    public async Task PlaylistAddRemoveMoveAndDeleteUndoPreserveMembershipMetadataAndPin()
    {
        Assert.ThrowsAsync<ArgumentException>(() => playlists.CreateAsync("   "));
        var id = await playlists.CreateAsync("  Дорога  ", [1, 2, 3]);
        var ids = Enumerable.Range(1, 20).Select(i => (long)i).ToArray();
        Assert.That(await playlists.AddAsync(id, ids), Is.EqualTo(new AddResult(17, 3)));
        var undo = await playlists.RemoveAsync(id, [5, 6, 12]);
        Assert.That((await playlists.ItemsAsync(id)).Select(r => r.Track), Is.EqualTo(ids.Except(new long[] { 5, 6, 12 })));
        await undo.UndoAsync();
        Assert.That((await playlists.ItemsAsync(id)).Select(r => r.Track), Is.EqualTo(ids));
        await playlists.MoveAsync(id, 10, 1);
        Assert.That((await playlists.ItemsAsync(id))[1].Track, Is.EqualTo(10));
        var art = Path.Combine(lib.Root, "cover.jpg");
        File.WriteAllBytes(art, [1, 2, 3]);
        await playlists.EditAsync(id, "Дорога", "Описание", art);
        await pins.PinAsync(new("release", 1));
        await pins.PinAsync(new("playlist", id));
        await pins.SetActionAsync(new("playlist", id), "shuffle");
        var before = await playlists.ItemsAsync(id);
        var pinsBefore = await pins.ReadAsync();
        string cache = Path.Combine(lib.Root, "undo");
        var deletion = await playlists.DeleteAsync(id, cache);
        Assert.That(await playlists.FindByNameAsync("Дорога"), Is.Null);
        Assert.That(File.Exists(art), Is.False);
        Assert.That(await pins.ReadAsync(), Has.Count.EqualTo(1));
        await deletion.UndoAsync();
        Assert.That(File.ReadAllBytes(art), Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(await playlists.ItemsAsync(id), Is.EqualTo(before));
        Assert.That(await pins.ReadAsync(), Is.EqualTo(pinsBefore));
        var row = (await new LibraryCatalogue(lib.Database).List(new(Section.Playlists, new(ListSort.Modified))).GetPageAsync(0)).Single();
        Assert.That((row.Title, row.Subtitle, row.Cover), Is.EqualTo(("Дорога", "Описание", art)));
        (await playlists.DeleteAsync(id, cache)).Dispose();
        Assert.That(Directory.EnumerateFiles(cache), Is.Empty);
        Assert.That(lib.Count("SELECT count(*) FROM track"), Is.EqualTo(24));
    }

    [Test]
    public async Task PinsStopAtNineMoveAndRestoreToOriginalPosition()
    {
        for (int i = 1; i <= 10; i++) await playlists.CreateAsync($"Playlist {i}");
        var targets = Enumerable.Range(1, 10).Select(i => new PinTarget("playlist", i)).ToArray();
        foreach (var target in targets.Take(9)) Assert.That(await pins.PinAsync(target), Is.EqualTo(PinResult.Added));
        Assert.That(await pins.PinAsync(targets[9]), Is.EqualTo(PinResult.PinLimitReached));
        await pins.SetActionAsync(targets[6], "play");
        await pins.MoveAsync(targets[6], 0);
        var ordered = await new PinService(lib.Writer).ReadAsync();
        Assert.That(ordered[0], Is.EqualTo(new Pin(targets[6], "play")));
        var removed = await pins.UnpinAsync(targets[6]);
        await pins.RestoreAsync(removed!);
        Assert.That(await pins.ReadAsync(), Is.EqualTo(ordered));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AlbumVisibilityUndoRestoresOnlyChangedTracksAndOriginalPin(bool trash)
    {
        await pins.PinAsync(new("release", 1));
        await pins.SetActionAsync(new("release", 1), "shuffle");
        var catalog = new LibraryCatalogue(lib.Database);
        var tracks = await catalog.List(new(Section.Tracks, new(ListSort.Position), Album: 1)).IdsAsync();
        var undo = await lib.Commands.ChangeVisibilityAsync(tracks, trash, trash ? null : 1);
        Assert.That(await pins.ReadAsync(), Is.Empty);
        Assert.That(await catalog.List(new(Section.Albums, new(ListSort.Name))).CountAsync(), Is.EqualTo(2));
        await undo.UndoAsync();
        Assert.That(await pins.ReadAsync(), Is.EqualTo(new[] { new Pin(new("release", 1), "shuffle") }));
        Assert.That(await catalog.List(new(Section.Albums, new(ListSort.Name))).CountAsync(), Is.EqualTo(3));
        await lib.Commands.ChangeVisibilityAsync(tracks, trash, trash ? null : 1);
        if (trash) await lib.Commands.RestoreTracksAsync(tracks); else await lib.Commands.UnhideReleaseAsync(1);
        Assert.That(await pins.ReadAsync(), Is.Empty);
    }

    [Test]
    public async Task PlaylistUnavailableStatusesDoNotEnterPlaybackOrEraseOtherMemberships()
    {
        var id = await playlists.CreateAsync("Дорога", [1, 2, 3, 4, 5]);
        await lib.Commands.HideTracksAsync([2]);
        await lib.Commands.TrashTracksAsync([3]);
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state='missing' WHERE id=4"));
        var catalog = new LibraryCatalogue(lib.Database);
        var spec = new ListSpec(Section.Tracks, new(ListSort.Position), Playlist: id);
        Assert.That(await catalog.List(spec).IdsAsync(true), Is.EqualTo(new[] { 1, 5 }));
        Assert.That(await catalog.List(spec).IdsAsync(), Is.EqualTo(new[] { 1, 3, 4, 5 }));
        var rows = await catalog.List(spec with { State = new(ListSort.Position, Filters: new(ShowHidden: true)) }).GetPageAsync(0);
        Assert.That(rows.Select(r => r.Status), Is.EqualTo(new[] { "visible", "hidden", "trashed", "missing", "visible" }));
        var undo = await playlists.RemoveAsync(id, [4]);
        Assert.That(lib.Count("SELECT count(*) FROM track WHERE id=4"), Is.EqualTo(1));
        await undo.UndoAsync();
        Assert.That((await playlists.ItemsAsync(id))[3].Track, Is.EqualTo(4));
    }

    [Test]
    public async Task FavoritesRecentShelvesAndArtistCreditsReflectLibraryState()
    {
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface) VALUES('recording',2,'like',20,'tracks'),('recording',4,'like',30,'tracks');
            INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,surface_type,surface_id,initiated_by,route,counted,ended_at_utc,last_checkpoint_at_utc)
            VALUES(1,1,'1',1,0,'album','1','user','speaker',1,5,5),(2,2,'2',2,0,'playlist','1','user','speaker',1,8,8),
                (3,3,'3',3,0,'album','2','user','speaker',0,10,10);
            INSERT INTO recording_artist(recording_id,artist_id,role,position) VALUES(1,1,'feat',1);
            """));
        await playlists.CreateAsync("Вечер", [1]);
        var c = new LibraryCatalogue(lib.Database);
        Assert.That(await c.List(new(Section.Tracks, new(ListSort.Liked, true), Favorites: true)).IdsAsync(), Is.EqualTo(new[] { 4, 2 }));
        var history = await c.List(new(Section.History, new(ListSort.LastPlayed))).GetPageAsync(0);
        Assert.That(history.Select(r => r.Title), Is.EqualTo(new[] { "Вечер", "Album 1" }));
        var album = (await c.List(new(Section.Albums, new(ListSort.Added))).GetPageAsync(0)).Single(row => row.Title == "Album 1");
        Assert.That(album.Subtitle, Is.Not.Empty);
        Assert.That((history[1].Subtitle, history[1].Date), Is.EqualTo((album.Subtitle, album.Date)), "an album says its artist and year here too");
        Assert.That(await c.ArtistsAsync(1), Has.Count.EqualTo(2));
        Assert.That(await c.List(new(Section.Tracks, new(ListSort.Position), Artist: 1)).IdsAsync(), Does.Contain(1));
        await lib.Commands.TrashTracksAsync([4]);
        Assert.That(await c.List(new(Section.Tracks, new(ListSort.Liked, true), Favorites: true)).IdsAsync(), Is.EqualTo(new[] { 2 }));
        var order = await c.List(new(Section.Albums, new(ListSort.Added, true))).IdsAsync();
        Assert.That(order, Is.EqualTo(new[] { 3, 2, 1 }));
    }

    [Test]
    public async Task RecentlyPlayedArtistsAndPlaylistsCountTheirAlbumsAndTracks()
    {
        // On the emulator the shelf of recently played said «Кино, 0 альбомов · 0 треков» for an artist with three tracks.
        var playlist = await playlists.CreateAsync("Вечер", [1, 2]);
        await lib.Writer.ExecuteAsync(c => c.Execute($"""
            INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,surface_type,surface_id,initiated_by,route,counted,ended_at_utc,last_checkpoint_at_utc)
            VALUES(1,1,'1',1,0,'artist','1','user','speaker',1,5,5),(2,2,'2',2,0,'playlist','{playlist}','user','speaker',1,8,8);
            """));
        var c = new LibraryCatalogue(lib.Database);
        var artist = (await c.List(new(Section.Artists, new(ListSort.Name), Artist: 1)).GetPageAsync(0)).Single();

        var history = await c.List(new(Section.History, new(ListSort.LastPlayed))).GetPageAsync(0);

        Assert.That(artist.Tracks, Is.GreaterThan(0));
        Assert.That(history.Select(r => (r.Kind, r.Title, r.Albums, r.Tracks)), Is.EqualTo(new[]
        {
            (Section.Playlists, "Вечер", 0, 2),
            (Section.Artists, artist.Title, artist.Albums, artist.Tracks),
        }));
    }

    [Test]
    public void SelectionKeepsOnlyExceptionsForSelectAllAndSupportsRanges()
    {
        var selection = new LibrarySelection();
        foreach (var id in Enumerable.Range(3, 6)) selection.Include(id);
        Assert.That(selection.Count(10000), Is.EqualTo(6));
        selection.SelectAll(); selection.Toggle(2); selection.Toggle(10000);
        Assert.That(selection.Count(10000), Is.EqualTo(9998));
        Assert.That(selection.Contains(9999), Is.True);
        Assert.That(selection.Contains(2), Is.False);
        selection.Clear();
        Assert.That(selection.Count(10000), Is.Zero);
    }

    [Test]
    public void MenusKeepApplicableActionsInOrder()
    {
        var track = TrackMenuBuilder.Build("visible", false, true, false, false, false);
        Assert.That(track, Has.Count.EqualTo(4));
        Assert.That(track[0], Is.EqualTo(new[] { LibraryAction.Next, LibraryAction.Append }));
        Assert.That(track[1], Is.EqualTo(new[] { LibraryAction.ToPlaylist, LibraryAction.Like, LibraryAction.Artist, LibraryAction.Album }));
        Assert.That(track[2], Is.EqualTo(new[] { LibraryAction.Lyrics, LibraryAction.Details }));
        Assert.That(track[3], Is.EqualTo(new[] { LibraryAction.Hide, LibraryAction.Trash }));
        Assert.That(TrackMenuBuilder.Build("visible", false, true, false, false, false, reactions: true)[3],
            Is.EqualTo(new[] { LibraryAction.LessLike, LibraryAction.Hide, LibraryAction.Trash }),
            "«Не рекомендовать такое» stands before «Скрыть» and «В корзину»");
        Assert.That(TrackMenuBuilder.Build("visible", false, true, false, true, false, hideOthers: true)[3],
            Is.EqualTo(new[] { LibraryAction.Hide, LibraryAction.HideOthers, LibraryAction.Trash }));
        Assert.That(ObjectMenuBuilder.Build(Section.Albums, false, hidden: true).Single(), Is.EqualTo(new[] { LibraryAction.Unhide }));
        Assert.That(ObjectMenuBuilder.Build(Section.Artists, false, reactions: true)[^1], Is.EqualTo(new[] { LibraryAction.Never }));
        Assert.That(ObjectMenuBuilder.Build(Section.Playlists, false, reactions: true)[1],
            Is.EqualTo(new[] { LibraryAction.Edit, LibraryAction.Pin, LibraryAction.ToFolder, LibraryAction.ExcludeFromRecommendations }));
        Assert.That(ObjectMenuBuilder.Build(Section.Playlists, false, reactions: true, generated: true), Has.Length.EqualTo(1));
        Assert.That(TrackMenuBuilder.Build("visible", false, true, false, false, false, reactions: true)[0],
            Is.EqualTo(new[] { LibraryAction.Next, LibraryAction.Append, LibraryAction.Radio }),
            "«Радио по треку»");
        foreach (var list in new[] { Section.Albums, Section.Playlists })
        {
            Assert.That(ObjectMenuBuilder.Build(list, false, reactions: true)[0], Is.EqualTo(new[]
            {
                LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.SmartShuffle, LibraryAction.Radio, LibraryAction.Next, LibraryAction.Append, LibraryAction.Replace,
            }));
        }

        Assert.That(ObjectMenuBuilder.Build(Section.Artists, false, reactions: true)[0],
            Is.EqualTo(new[] { LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.Radio, LibraryAction.Replace }));
        var limited = TrackMenuBuilder.Build("visible", true, false, true, true, true);
        Assert.That(limited[1], Is.EqualTo(new[] { LibraryAction.ToPlaylist, LibraryAction.Unlike }));
        Assert.That(limited[2], Is.EqualTo(new[] { LibraryAction.Lyrics, LibraryAction.Details }),
            "«Текст» is there for a track without lyrics too: its screen says «Текста нет» and offers «Найти текст»");
        Assert.That(limited[3][0], Is.EqualTo(LibraryAction.Remove));
        Assert.That(TrackMenuBuilder.Build("missing", false, false, true, false, false)[0], Is.EqualTo(new[] { LibraryAction.Find, LibraryAction.Remove }));
        Assert.That(TrackMenuBuilder.Build("missing", false, false, false, false, false)[0][1], Is.EqualTo(LibraryAction.RemoveMissing));
        Assert.That(TrackMenuBuilder.Build("hidden", false, false, true, false, false)[0], Is.EqualTo(new[] { LibraryAction.Unhide }));
        Assert.That(TrackMenuBuilder.Build("trashed", false, false, true, false, false)[0], Is.EqualTo(new[] { LibraryAction.Restore }));
        Assert.That(ObjectMenuBuilder.Build(Section.Artists, true).SelectMany(x => x),
            Is.EqualTo(new[] { LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.Replace, LibraryAction.Unpin }));
        Assert.That(ObjectMenuBuilder.Build(Section.Folders, false)[0], Is.EqualTo(new[] { LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.Append, LibraryAction.Replace }));
        Assert.That(ObjectMenuBuilder.Build(Section.Playlists, false, true, true)[1], Is.EqualTo(new[] { LibraryAction.Pin }));
        Assert.That(ObjectMenuBuilder.Build(Section.Playlists, false)[^1], Is.EqualTo(new[] { LibraryAction.Delete }));
        Assert.That(ObjectMenuBuilder.Build(Section.Albums, true, true)[1], Is.EqualTo(new[] { LibraryAction.ToPlaylist, LibraryAction.Unlike, LibraryAction.Unpin }));
    }
}
