using System.Text;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Tests.Import;
using PocketMusic.Tests.Library;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Imports;

public sealed class AccountTransferTests
{
    internal static AccountTransferService Service(HistoryLibrary library, LibraryDatabase? database = null,
        LibraryDbWriter? writer = null, WishlistStore? wishlist = null) =>
        new(database ?? library.Database, writer ?? library.Writer, wishlist ?? library.Wishlist,
            library.Network, new TestLog().For<AccountTransferService>());

    internal static ExportTrack Track(string title, string? id = null, string artist = "Kept") =>
        new(artist, title, null, null, null, null) { SourceId = id };

    internal static LibraryExport Export(ExportPlaylist[]? playlists = null, ExportTrack[]? saved = null,
        ExportAlbum[]? albums = null, ExportArtist[]? artists = null, ExportArchiveKind kind = ExportArchiveKind.SpotifyAccount) =>
        new(kind, ExportProblem.None, "synthetic-hash", false, playlists ?? [], saved ?? [], albums ?? [], artists ?? []);

    internal static TransferSelection Select(AccountTransferPlan plan, bool removed = false, ImportSwitches? switches = null) =>
        new(plan.Playlists.SelectMany(list => list.Rows()).Where(row => row.State == TransferRowState.New || removed)
                .Select(row => (row.Playlist, row.Index)).ToHashSet(),
            plan.Playlists.Where(list => list.HasBindingChange || list.ExportTrackCount == 0 && list.IsNewOrRemoved && (!list.WasRemoved || removed))
                .Select(list => list.Index).ToHashSet(),
            plan.Items.Where(item => item.SelectedByDefault || removed).Select(item => (item.Kind, item.Key)).ToHashSet(), new Dictionary<string, long>(),
            switches ?? ImportSwitches.Default);

    internal static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "AccountTransfer", name));

    internal static string Zip(HistoryLibrary library, string name, params (string Name, string Contents)[] files) =>
        library.Bytes(name, ZipBuilder.Create(files.Select(file => (file.Name, Encoding.UTF8.GetBytes(file.Contents))).ToArray()));

    private static long Count(HistoryLibrary library, string sql) => library.Database.Read(c => c.Scalar<long>(sql));

    [Test]
    public async Task TransferredWishesUseOnlyPositiveExportedDurations()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var plan = await service.PlanAsync(Export(saved:
            [Track("Known") with { DurationMs = 180_000 }, Track("Unknown") with { DurationMs = 0 }]));
        await service.ApplyAsync(plan, Select(plan));
        var wishes = await library.Wishlist.ListAsync();
        Assert.That(wishes.Single(w => w.Title == "Known").DurationMs, Is.EqualTo(180_000));
        Assert.That(wishes.Single(w => w.Title == "Unknown").DurationMs, Is.Null);
    }

    [Test]
    public async Task Spotify_OpensOnlyLibraryEntriesAndKeepsOnlyMusicFields()
    {
        await using var library = await HistoryLibrary.Create();
        var opened = new List<string>();
        var archive = new (string Name, string Contents)[]
        {
            ("Spotify Account Data/Playlist1.json", Fixture("spotify-playlists.json")),
            ("Spotify Account Data/YourLibrary.json", Fixture("spotify-library.json")),
            ("Spotify Account Data/Userdata.json", """{"email":"synthetic-private@example.invalid","country":"ZZ"}"""),
            ("Spotify Account Data/StreamingHistory_music_0.json", Fixture("damaged.json")),
        };
        var export = await ExportArchive.ReadEntriesAsync(archive.Select(entry => (entry.Name, (Func<Stream>)(() =>
        {
            opened.Add(entry.Name);
            return new MemoryStream(Encoding.UTF8.GetBytes(entry.Contents));
        }))), null, default);
        Assert.That(opened, Is.EqualTo(archive.Take(2).Select(entry => entry.Name)));
        Assert.That(export.HasHistory, Is.True);
        Assert.That(export.Podcasts, Is.EqualTo(1));
        Assert.That(export.Playlists.Single().Tracks.Select(track => track.SourceId), Is.EqualTo(new[] { "spotify:track:synthetic1", null }));
        Assert.That(export.Playlists.Single().Tracks[0].AddedAt, Is.EqualTo(DateTimeOffset.Parse("2024-01-02T00:00:00Z")));
        Assert.That(export.Albums, Has.Count.EqualTo(2));
        Assert.That(export.Artists, Has.Count.EqualTo(2));

        await library.SeedAsync(1, "Kept", "Song");
        var service = Service(library);
        var plan = await service.PlanAsync(export);
        await service.ApplyAsync(plan, Select(plan));
        Assert.Multiple(() =>
        {
            Assert.That(Count(library, "SELECT count(*) FROM play_event"), Is.Zero);
            Assert.That(Count(library, "SELECT count(*) FROM history_import"), Is.Zero);
            Assert.That(Count(library, "SELECT count(*) FROM outbound_log"), Is.Zero);
            Assert.That(service.NetworkCreations, Is.Zero);
            Assert.That(Count(library, "SELECT count(*) FROM transfer_entry WHERE occurrence_key LIKE '%spotify:track:synthetic1%'"), Is.EqualTo(1));
        });
        var snapshot = Path.Combine(library.Root, "snapshot.db");
        var open = Path.Combine(library.Root, "open.db");
        PartBuilder.TakeSnapshot(library.Database.Path, snapshot);
        PartBuilder.BuildFromSnapshot(snapshot, TableClass.Open, open);
        foreach (var path in new[] { snapshot, open })
        {
            var bytes = Encoding.UTF8.GetString(File.ReadAllBytes(path));
            Assert.That(bytes, Does.Not.Contain("synthetic-private@example.invalid"));
        }
    }

    [TestCase("en", "YouTube and YouTube Music", "playlists", "Road", "music library songs.csv", "subscriptions.csv", "Liked videos")]
    [TestCase("ru", "YouTube и YouTube Music", "плейлисты", "Дорога", "песни из фонотеки.csv", "подписки.csv", "Понравившиеся видео")]
    public async Task Takeout_LocalizedLibraryAndPlaylistIndex(string language, string folder, string lists, string title,
        string songs, string subscriptions, string liked)
    {
        await using var library = await HistoryLibrary.Create();
        var basePath = "Takeout/" + folder;
        var archive = Zip(library, "takeout.zip",
            ($"{basePath}/{lists}/{lists}.csv", Fixture($"takeout-{language}-index.csv")),
            ($"{basePath}/{lists}/{title}-videos.csv", Fixture($"takeout-{language}-videos.csv")),
            ($"{basePath}/{songs}", Fixture($"takeout-{language}-songs.csv")),
            ($"{basePath}/{subscriptions}", Fixture($"takeout-{language}-subscriptions.csv")),
            ($"{basePath}/{liked}.csv", Fixture($"takeout-{language}-videos.csv")),
            ($"{basePath}/history/watch-history.json", Fixture("damaged.json")));
        Assert.That(ExportArchive.Recognize(archive), Is.EqualTo(ExportArchiveKind.Takeout));
        Assert.That(ExportReader.IsHistoryFile(archive), Is.True);
        var export = await ExportArchive.ReadLibraryAsync(archive, null, default);
        Assert.That(export.Problem, Is.EqualTo(ExportProblem.None));
        Assert.That(export.HasHistory, Is.True);
        Assert.That(export.Playlists.Select(row => row.Name), Is.EqualTo(new[] { title, "Понравившиеся" }));
        Assert.That(export.Playlists[0].SourceId, Is.EqualTo("PLsynthetic"));
        Assert.That(export.Playlists[1].SourceId, Is.Null);
        Assert.That(export.Playlists[0].Tracks[0].Title, Is.EqualTo("Library Song"));
        Assert.That(export.SavedTracks.Single().Artist, Is.EqualTo("Kept"));

        await library.SeedAsync(1, "Kept", "Library Song", sourceId: "YouTubeMusic:abcdefghijk");
        var service = Service(library);
        var plan = await service.PlanAsync(export);
        Assert.That(plan.Playlists[0].Rows()[1].Title, Is.EqualTo("Видео YouTube · lmnopqrstuv"));
        Assert.That(plan.Items.Where(row => row.Kind == "artist").Select(row => row.SelectedByDefault), Is.EqualTo(new[] { true, false }));
        await service.ApplyAsync(plan, Select(plan, switches: new(false, true)));
        Assert.That(Count(library, "SELECT count(*) FROM feedback"), Is.Zero);
        Assert.That(await service.ArtistCountAsync(), Is.EqualTo(1));
    }

    [TestCase("en", "Liked")]
    [TestCase("ru", "Понравившиеся")]
    public async Task TheListOfLikedVideosIsNamedInTheLanguageOfTheApp(string language, string expected)
    {
        using var _ = TestLanguage.Use(language);
        await using var library = await HistoryLibrary.Create();
        var archive = Zip(library, "takeout.zip", ("Takeout/YouTube and YouTube Music/playlists/Liked videos.csv", Fixture("takeout-en-videos.csv")));

        var export = await ExportArchive.ReadLibraryAsync(archive, null, default);

        Assert.That(export.Playlists.Single().Shown, Is.EqualTo(expected));
        Assert.That(export.Playlists.Single().Name, Is.EqualTo("Понравившиеся"), "the name a transferred list is recognised by has no language");
        var service = Service(library);
        var plan = await service.PlanAsync(export);
        Assert.That(plan.Playlists.Single().Title, Is.EqualTo(expected));
        await service.ApplyAsync(plan, Select(plan));
        Assert.That(await library.Database.ReadAsync(c => c.Scalar<string>("SELECT name FROM playlist")), Is.EqualTo(expected));
    }

    [Test]
    public async Task ALanguageSwitchBringsNoSecondListOfLikedVideosAndAPersonalOneStaysApart()
    {
        await using var library = await HistoryLibrary.Create();
        const string lists = "Takeout/YouTube and YouTube Music/playlists/";
        var archive = Zip(library, "takeout.zip",
            (lists + "playlists.csv", "Playlist ID,Playlist Title (Original)\nPLpersonal,Liked\n"),
            (lists + "Liked videos.csv", Fixture("takeout-en-videos.csv")),
            (lists + "Liked-videos.csv", Fixture("takeout-en-videos.csv")));
        var service = Service(library);
        using (TestLanguage.Use("en"))
        {
            var export = await ExportArchive.ReadLibraryAsync(archive, null, default);
            Assert.That(export.Playlists.Select(list => (list.Shown, list.SourceId)), Is.EquivalentTo(new[] { ("Liked", (string?)null), ("Liked", "PLpersonal") }));
            var first = await service.PlanAsync(export);
            Assert.That(first.Playlists.Select(list => list.RequiresAnswer), Has.All.False);
            await service.ApplyAsync(first, Select(first));
            Assert.That(Count(library, "SELECT count(*) FROM playlist"), Is.EqualTo(2));
        }

        using (TestLanguage.Use("ru"))
        {
            var again = await service.PlanAsync(await ExportArchive.ReadLibraryAsync(archive, null, default));

            Assert.That(again.Playlists.Select(list => (list.RequiresAnswer, list.IsNewOrRemoved, list.Rows().Count)), Has.All.EqualTo((false, false, 0)));
        }
    }

    [Test]
    public async Task APersonalListNamedLikeTheLikedOne_StaysAListOfItsOwn()
    {
        await using var library = await HistoryLibrary.Create();
        const string lists = "Takeout/YouTube and YouTube Music/playlists/";
        await library.SeedAsync(1, "Artist", "First", sourceId: "YouTubeMusic:abcdefghijk");
        await library.SeedAsync(2, "Artist", "Second", sourceId: "YouTubeMusic:bcdefghijkl");
        var archive = Zip(library, "takeout.zip",
            (lists + "playlists.csv", "Playlist ID,Playlist Title (Original)\nPLpersonal,Liked videos\n"),
            (lists + "Liked videos-videos.csv", "Video ID\nbcdefghijkl\n"),
            (lists + "Liked videos.csv", "Video ID\nabcdefghijk\n"));
        var service = Service(library);

        var export = await ExportArchive.ReadLibraryAsync(archive, null, default);

        Assert.That(export.Playlists.Select(list => (list.Name, list.Tracks.Single().VideoId)),
            Is.EqualTo(new[] { ("Liked videos", "bcdefghijkl"), ("Понравившиеся", "abcdefghijk") }));
        Assert.That(export.Playlists.Select(list => list.SourceId).OfType<string>(), Is.Unique);
        var plan = await service.PlanAsync(export);
        await service.ApplyAsync(plan, Select(plan));
        Assert.That(Count(library, "SELECT count(*) FROM playlist"), Is.EqualTo(2));
        Assert.That(Count(library, "SELECT count(DISTINCT playlist_id) FROM playlist_item"), Is.EqualTo(2));
    }

    [Test]
    public async Task TwoListsOfOneTitle_DoNotShareTheIdOfTheIndex()
    {
        await using var library = await HistoryLibrary.Create();
        const string lists = "Takeout/YouTube and YouTube Music/playlists/";
        var archive = Zip(library, "takeout.zip",
            (lists + "playlists.csv", "Playlist ID,Playlist Title (Original)\nPLroad,Road\nPLother,Other\n"),
            (lists + "Road.csv", "Video ID\nabcdefghijk\n"),
            (lists + "Road-videos.csv", "Video ID\nbcdefghijkl\n"),
            (lists + "Other-videos.csv", "Video ID\nbcdefghijkl\n"));

        var export = await ExportArchive.ReadLibraryAsync(archive, null, default);

        Assert.That(export.Playlists.Select(list => (list.Name, list.SourceId)),
            Is.EqualTo(new[] { ("Road", null), ("Road", (string?)null), ("Other", "PLother") }));
    }

    [Test]
    public async Task TakeoutWithoutAnIndexUsesTheFilenameAndTitlesFromLocalProvenance()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Local Artist", "Local Title", sourceId: "YouTubeMusic:abcdefghijk");
        var archive = Zip(library, "standalone.zip",
            ("Takeout/YouTube and YouTube Music/playlists/Named-videos.csv", Fixture("takeout-en-videos.csv")));
        var export = await ExportArchive.ReadLibraryAsync(archive, null, default);
        Assert.That(export.Playlists.Single().Name, Is.EqualTo("Named"));
        Assert.That(export.Playlists.Single().SourceId, Is.Null);
        Assert.That(export.SavedTracks, Is.Empty);

        var plan = await Service(library).PlanAsync(export);
        Assert.That(plan.Playlists.Single().Rows().Select(track => (track.Artist, track.Title)), Is.EqualTo(
            new[] { ("Local Artist", "Local Title"), ("", "Видео YouTube · lmnopqrstuv") }));
    }

    [Test]
    public async Task RecognitionAndSpecificErrors()
    {
        await using var library = await HistoryLibrary.Create();
        var albums = Zip(library, "albums.zip", ("YourLibrary.json", Fixture("spotify-albums.json")));
        var extended = Zip(library, "extended.zip", ("Streaming_History_Audio_0.json", Fixture("spotify-extended.json")));
        var damaged = Zip(library, "bad.zip", ("YourLibrary.json", Fixture("damaged.json")));
        var unknown = Zip(library, "unknown.zip", ("note.txt", "example"));
        var empty = Zip(library, "empty.zip", ("YourLibrary.json", """{"albums":[]}"""));
        var rus = Zip(library, "subscriptions.zip",
            ("Takeout/YouTube и YouTube Music/подписки/подписки.csv", Fixture("takeout-ru-subscriptions.csv")));
        Assert.That(ExportArchive.Recognize(rus), Is.EqualTo(ExportArchiveKind.Takeout));
        Assert.That(ExportReader.IsHistoryFile(rus), Is.True);
        Assert.That(ExportArchive.Recognize(extended), Is.EqualTo(ExportArchiveKind.SpotifyHistory));
        Assert.That((await ExportArchive.ReadLibraryAsync(albums, null, default)).Albums, Has.Count.EqualTo(1));
        foreach (var (archive, expected) in new[]
        {
            (extended, AccountTransferTexts.HistoryOnly), (damaged, AccountTransferTexts.Damaged),
            (unknown, AccountTransferTexts.Unrecognized), (empty, AccountTransferTexts.Empty),
        })
            Assert.That(AccountTransferTexts.Problem(await ExportArchive.ReadLibraryAsync(archive, null, default)), Is.EqualTo(expected));
    }

    [Test]
    public async Task OnlyNew_OccurrenceRemovalUndoManualRowsAndLateId()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song");
        await library.SeedAsync(2, "Kept", "Second");
        var service = Service(library);
        var playlistService = new PlaylistService(library.Writer, TimeProvider.System);
        var a = Track("Song");
        var b = Track("Second");
        var first = await service.PlanAsync(Export([new("Road", [a, a])]));
        var original = (await service.ApplyAsync(first, Select(first)))!;
        var id = Count(library, "SELECT id FROM playlist");
        var entries = await playlistService.ItemsAsync(id);
        await playlistService.MoveEntryAsync(id, entries[1].EntryId, 0);
        Assert.That((await playlistService.ItemsAsync(id)).Select(item => item.EntryId), Is.EqualTo(new[] { entries[1].EntryId, entries[0].EntryId }));
        using (var undo = await playlistService.RemoveEntriesAsync(id, [entries[0].EntryId]))
        {
            Assert.That((await service.PlanAsync(first.Export)).Playlists[0].Rows(), Is.Empty);
            await undo.UndoAsync();
        }
        Assert.That((await playlistService.ItemsAsync(id)).Select(item => item.EntryId), Does.Contain(entries[0].EntryId));
        using var removed = await playlistService.RemoveEntriesAsync(id, [entries[0].EntryId]);
        await playlistService.AddAsync(id, [2]);

        var repeat = await service.PlanAsync(Export([new("Road", [a with { SourceId = "spotify:track:id" }, a, b]), new("Sea", [a])]));
        var binding = repeat.Playlists[0].Candidates.Single().Id;
        Assert.That(repeat.ChoosePlaylist(0, binding), Is.True);
        Assert.That(repeat.Playlists[0].Rows(), Is.Empty);
        Assert.That(repeat.Playlists[1].Candidates, Is.Not.Empty);
        Assert.That(repeat.ChoosePlaylist(1, binding), Is.False);
        Assert.That(repeat.ChoosePlaylist(1, 0), Is.True);
        await service.ApplyAsync(repeat, Select(repeat));
        Assert.That(Count(library, "SELECT count(*) FROM transfer_entry WHERE occurrence_key LIKE '%spotify:track:id%'"), Is.EqualTo(1));
        Assert.That(Count(library, "SELECT count(*) FROM playlist_item"), Is.EqualTo(3));

        await service.RemoveAsync(original.Batch);
        Assert.That((await playlistService.ItemsAsync(id)).Select(item => item.Track), Is.EqualTo(new[] { 2L }));
        Assert.That(library.Database.Read(c => c.Scalar<string>("SELECT kind FROM playlist WHERE id=@id", ("@id", id))), Is.EqualTo("manual"));
        var retry = await service.PlanAsync(first.Export);
        Assert.That(retry.Playlists[0].Rows().Single().State, Is.EqualTo(TransferRowState.Removed));
    }

    [Test]
    public async Task NamesSimilarityAndTakeoutIdPromotion()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var a = Track("A");
        var first = await service.PlanAsync(Export([new("Mix", [a]), new("Mix", [Track("B")]), new("Other", [a, Track("C")])]));
        await service.ApplyAsync(first, Select(first));
        var repeat = await service.PlanAsync(Export([new("Mix", [a, Track("D")]), new("Renamed", [a, Track("E")])]));
        Assert.That(repeat.Playlists[0].Candidates.Select(candidate => candidate.Title), Does.Contain("Mix (2)"));
        Assert.That(repeat.Playlists[1].Candidates[0].Title, Is.EqualTo("Mix"));
        var other = repeat.Playlists[1].Alternatives.Single(candidate => candidate.Title == "Mix (2)").Id;
        Assert.That(repeat.ChoosePlaylist(0, 0), Is.True);
        Assert.That(repeat.ChoosePlaylist(1, other), Is.True);
        await service.ApplyAsync(repeat, Select(repeat));
        Assert.That((await service.PlanAsync(repeat.Export)).Playlists.All(list => !list.RequiresAnswer && list.Rows().Count == 0), Is.True);
        Assert.That(Count(library, "SELECT count(*) FROM playlist WHERE name='Mix (3)'"), Is.EqualTo(1));

        var takeout = await service.PlanAsync(Export([new("First title", [a])], kind: ExportArchiveKind.Takeout));
        await service.ApplyAsync(takeout, Select(takeout));
        var newer = await service.PlanAsync(Export([new("Recognize this", [a]) { SourceId = "PL-id" }],
            kind: ExportArchiveKind.Takeout));
        Assert.That(newer.ChoosePlaylist(0, newer.Playlists[0].Candidates.Single().Id), Is.True);
        Assert.That(newer.Playlists[0].HasBindingChange, Is.True);
        await service.ApplyAsync(newer, Select(newer));
        var rename = await service.PlanAsync(Export([new("New title", [a, Track("Third")]) { SourceId = "PL-id" }],
            kind: ExportArchiveKind.Takeout));
        Assert.That(rename.Playlists[0].RequiresAnswer, Is.False);
        Assert.That(rename.Playlists[0].Rows().Single().Title, Is.EqualTo("Third"));
        await service.ApplyAsync(rename, Select(rename));
        Assert.That(Count(library, "SELECT count(*) FROM playlist WHERE name='First title'"), Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task BothModesSharePlaylistsWishesAndHearts(bool historyFirst)
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song");
        var service = Service(library);
        var file = Zip(library, "spotify.zip", ("Playlist1.json", Fixture("spotify-playlists.json")),
            ("YourLibrary.json", Fixture("spotify-library.json")), ("Streaming_History_Audio_0.json", Fixture("spotify-extended.json")));
        var export = await ExportArchive.ReadLibraryAsync(file, null, default);
        var history = await library.Service.ReadAsync(file, null, null, default);
        if (historyFirst)
            await library.Service.ApplyAsync(await library.Service.PlanAsync(history), ImportSwitches.Default);
        var plan = await service.PlanAsync(export);
        var batch = (await service.ApplyAsync(plan, Select(plan)))!;
        if (!historyFirst)
            await library.Service.ApplyAsync(await library.Service.PlanAsync(history), ImportSwitches.Default);
        Assert.That(Count(library, "SELECT count(*) FROM playlist"), Is.EqualTo(1));
        Assert.That(Count(library, "SELECT count(*) FROM feedback"), Is.EqualTo(1));
        Assert.That(Count(library, "SELECT count(*) FROM play_event"), Is.EqualTo(1));
        Assert.That(Count(library, "SELECT count(*) FROM external_item WHERE title='Without ID'"), Is.EqualTo(1));

        if (historyFirst)
        {
            var changed = export with { Playlists = [export.Playlists[0] with { Tracks = [.. export.Playlists[0].Tracks, Track("New")] }] };
            var more = await service.PlanAsync(changed);
            more.ChoosePlaylist(0, more.Playlists[0].Candidates.Single().Id);
            await service.ApplyAsync(more, Select(more));
            await library.Service.DeleteAsync(Count(library, "SELECT id FROM history_import"));
            Assert.That(Count(library, "SELECT count(*) FROM playlist_item"), Is.EqualTo(1));
            Assert.That(Count(library, "SELECT count(*) FROM feedback"), Is.EqualTo(1));
        }
        else
        {
            await service.RemoveAsync(batch.Batch);
            Assert.That(Count(library, "SELECT count(*) FROM feedback"), Is.EqualTo(1));
            Assert.That(Count(library, "SELECT count(*) FROM external_item WHERE title='Without ID'"), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task RemovalAndOpenBackupRetainLaterAndManualRowsSkipsAndSharedWishes()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Manual");
        var service = Service(library);
        var manual = new PlaylistService(library.Writer, TimeProvider.System);
        await library.Wishlist.AddAsync(new(0, "Test", "shared", null, "A", "Unmatched Artist", null, null, default));
        var export = Export([new("Road", [Track("A", artist: "Unmatched Artist"), Track("B", artist: "Unmatched Artist")])], albums: [new("Other", "Skipped Album", null)]);
        var plan = await service.PlanAsync(export);
        var initial = Select(plan) with { Items = new HashSet<(string, string)>() };
        var first = (await service.ApplyAsync(plan, initial))!;
        var localId = Count(library, "SELECT id FROM playlist");
        var removedByOwner = (await manual.ItemsAsync(localId))[1];
        using var undo = await manual.RemoveEntriesAsync(localId, [removedByOwner.EntryId]);
        Assert.That(await manual.AddAsync(localId, [1]), Is.EqualTo(new AddResult(1, 0)));
        var updatedExport = export with { Playlists = [new("Road", [Track("A", artist: "Unmatched Artist"), Track("B", artist: "Unmatched Artist"), Track("C", artist: "Unmatched Artist")])] };
        var later = await service.PlanAsync(updatedExport);
        later.ChoosePlaylist(0, later.Playlists[0].Candidates.Single().Id);
        var second = (await service.ApplyAsync(later, Select(later)))!;
        await service.RemoveAsync(first.Batch);
        Assert.That((await manual.ItemsAsync(localId)).Select(row => row.Title ?? row.Track.ToString()),
            Is.EqualTo(new[] { "1", "C" }));

        var snapshot = Path.Combine(library.Root, "snapshot.db");
        var path = Path.Combine(library.Root, "restored.db");
        PartBuilder.TakeSnapshot(library.Database.Path, snapshot);
        PartBuilder.BuildFromSnapshot(snapshot, TableClass.Open, path);
        var db = new LibraryDatabase(path);
        await using var writer = new LibraryDbWriter(db, new TestLog().For<LibraryDbWriter>());
        await writer.MigrateAsync(new MigrationRunner());
        var wishlist = new WishlistStore(writer, TimeProvider.System);
        var restored = Service(library, db, writer, wishlist);

        Assert.That((await restored.PastAsync()).Single().Batch, Is.EqualTo(second.Batch));
        var retry = await restored.PlanAsync(updatedExport);
        Assert.That(retry.Playlists[0].Rows().Select(row => (row.Title, row.State)), Is.EqualTo(new[] { ("A", TransferRowState.Removed) }));
        Assert.That(retry.Items.Single().State, Is.EqualTo(TransferRowState.Skipped));
        await restored.RemoveAsync(second.Batch);
        Assert.That(db.Read(c => c.Scalar<long>("SELECT count(*) FROM playlist_item")), Is.EqualTo(1));
        Assert.That((await wishlist.ListAsync()).Single().Origin, Is.EqualTo("search"));
    }

    [Test]
    public async Task CachedOpenAlbumWishlistAndSwitches()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song");
        var service = Service(library);
        var edition = new DiscographyEdition("known-edition", "known-group", "Shared", "Kept", null, null, true, []);
        await library.Wishlist.AddAsync(WishlistItem.ForEdition(edition));
        var export = Export([new("Road", [Track("Missing", artist: "Unmatched Artist")])], [Track("Song")],
            [new("Kept", "Shared", null), new("Kept", "Other", "spotify:album:new")]);
        var plan = await service.PlanAsync(export);
        var transferred = (await service.ApplyAsync(plan, Select(plan, switches: new(false, true))))!;
        var wishes = await library.Wishlist.ListAsync();
        Assert.That(wishes.Select(wish => wish.Title), Is.EquivalentTo(new[] { "Shared", "Other", "Missing" }),
            "The playlist recording and both release wishes should be tracked.");
        Assert.That(wishes.Single(wish => wish.Title == "Shared").ImportLabels, Is.EqualTo("Перенос из Spotify"));
        Assert.That(wishes.Single(wish => wish.Title == "Other"), Has.Property(nameof(WishlistItem.Kind)).EqualTo(WishlistKind.Release)
            .And.Property(nameof(WishlistItem.Edition)).Null);
        Assert.That(Count(library, "SELECT count(*) FROM feedback"), Is.Zero);
        await service.RemoveAsync(transferred.Batch);
        Assert.That((await library.Wishlist.ListAsync()).Single().Origin, Is.EqualTo("discography"));

        var off = await service.PlanAsync(export);
        await service.ApplyAsync(off, Select(off, removed: true, switches: new(false, false)));
        Assert.That(Count(library, "SELECT count(*) FROM feedback"), Is.Zero);
        Assert.That((await library.Wishlist.ListAsync()).Single().Origin, Is.EqualTo("discography"));
        Assert.That(Count(library, "SELECT count(*) FROM playlist_item WHERE track_id IS NULL"), Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AHandledFailureOrCancellationLeavesNoInterruptedTransfer(bool cancel)
    {
        await using var library = await HistoryLibrary.Create();
        using var cancellation = new CancellationTokenSource();
        var service = Service(library);
        service.BeforeCommit = () =>
        {
            if (cancel)
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
            throw new InvalidOperationException("Synthetic failure");
        };
        var plan = await service.PlanAsync(Export([new("Road", [Track("Missing")])]));
        var failure = cancel ? typeof(OperationCanceledException) : typeof(InvalidOperationException);
        Assert.CatchAsync(failure, async () => await service.ApplyAsync(plan, Select(plan), cancellation.Token));
        Assert.That(Count(library, "SELECT count(*) FROM playlist"), Is.Zero);
        Assert.That(Count(library, "SELECT count(*) FROM external_item"), Is.Zero);
        Assert.That(Count(library, "SELECT count(*) FROM transfer_batch"), Is.Zero);
        Assert.That(await Service(library).RecoverAsync(), Is.False);
    }

    [Test]
    public async Task ATransferThatIsSavedIsReportedSoWhateverHappensAfterwards()
    {
        await using var library = await HistoryLibrary.Create();
        await using var broken = await HistoryLibrary.Create();
        await broken.Writer.ExecuteAsync(c => c.Execute("DROP TABLE feedback"));
        using var favorites = new Core.Library.Favorites.FavoritesService(broken.Writer, new(new(broken.Writer), TimeProvider.System),
            new Core.Library.LibraryEvents());
        var service = new AccountTransferService(library.Database, library.Writer, library.Wishlist, library.Network,
            new TestLog().For<AccountTransferService>(), favorites);
        using var cancellation = new CancellationTokenSource();
        // The last moment before the commit: the transaction does not stop any more.
        service.BeforeCommit = cancellation.Cancel;
        var plan = await service.PlanAsync(Export([new("Road", [Track("Missing")])]));

        var applied = await service.ApplyAsync(plan, Select(plan), cancellation.Token);

        Assert.That(applied, Is.Not.Null);
        Assert.That(Count(library, "SELECT count(*) FROM transfer_batch WHERE state='applied'"), Is.EqualTo(1));
        await service.RemoveAsync(applied!.Batch);
        Assert.That(Count(library, "SELECT count(*) FROM playlist"), Is.Zero);
    }

    [Test]
    public async Task RestartRecoversAnAbandonedMarkerAndKeepsACompletedTransfer()
    {
        await using var library = await HistoryLibrary.Create();
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO transfer_batch(batch_key,source,file_hash,created_at,state)
            VALUES('old-process','spotify','sample',1,'started')
            """));
        var restarted = Service(library);
        Assert.That(await restarted.RecoverAsync(), Is.True);
        Assert.That(Count(library, "SELECT count(*) FROM transfer_batch"), Is.Zero);
        Assert.That(Count(library, "SELECT count(*) FROM playlist"), Is.Zero);
        var plan = await restarted.PlanAsync(Export([new("Road", [Track("Missing")])]));
        await restarted.ApplyAsync(plan, Select(plan));
        var again = Service(library);
        Assert.That(await again.RecoverAsync(), Is.False);
        Assert.That(await again.PastAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task MissingSavedItemsAreOfferedAgainAfterTheWishlistSwitchWasOff()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var export = Export(saved: [Track("Missing song")], albums: [new("Kept", "Missing album", null)]);
        var plan = await service.PlanAsync(export);
        await service.ApplyAsync(plan, Select(plan, switches: new(true, false)));
        Assert.That(await library.Wishlist.ListAsync(), Is.Empty);

        var repeated = await service.PlanAsync(export);
        Assert.That(repeated.Items.Select(item => item.State), Is.EqualTo(new[] { TransferRowState.Skipped, TransferRowState.Skipped }));
        Assert.That(repeated.Items.Any(item => item.SelectedByDefault), Is.False);
        await service.ApplyAsync(repeated, Select(repeated, removed: true));
        Assert.That((await library.Wishlist.ListAsync()).Select(item => item.Title),
            Is.EquivalentTo(new[] { "Missing song", "Missing album" }));
    }

    [Test]
    public async Task TakeoutCsvThatBreaksAnEntryLimitIsUnsafe()
    {
        const string name = "Takeout/YouTube and YouTube Music/playlists/Road-videos.csv";
        var csv = "Video ID\nabcdefghijk\n"u8.ToArray();
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(ZipBuilder.Create((name, csv))));
        var entry = zip.Entries.Single();
        var result = await ExportArchive.ReadEntriesAsync([
            (name, () => new LimitedEntryStream(entry.Open(), entry, new(MaxEntries: 10, MaxTotalBytes: 8, MaxRatio: 100, RatioFloorBytes: 0)))
        ], null, default);
        Assert.That(result.Problem, Is.EqualTo(ExportProblem.Unsafe));
        Assert.That(result.Playlists, Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CleanupAndReusedArtistIdDoNotRedirectATransferredFollow(bool initiallyLocal)
    {
        await using var library = await HistoryLibrary.Create();
        if (initiallyLocal)
            await library.SeedAsync(1, "Original", "Song");
        var service = Service(library);
        var follows = new ArtistFollows(library.Writer, TimeProvider.System);
        var plan = await service.PlanAsync(Export(artists: [new("Original", "spotify:artist:one")]));
        await service.ApplyAsync(plan, Select(plan));
        var row = (await service.ArtistsAsync()).Single();
        var followed = await follows.FollowAsync(row.Target with { Mbid = "original-mbid" });
        await service.RecordFollowAsync(row, followed.Id);
        await follows.UnfollowAsync(followed.Id);
        var reused = await library.Writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM track");
            LibraryIndexer.Cleanup(c, null);
            var id = c.Insert("INSERT INTO artist(name,name_norm,sort_name,mbid) VALUES('Other','other','other','other-mbid')");
            c.Execute("""
                INSERT INTO recording(id,title) VALUES(2,'New song');
                INSERT INTO recording_artist(recording_id,artist_id,position) VALUES(2,@id,0);
                INSERT INTO track(recording_id,title_norm,added_at) VALUES(2,'new song',1);
                """, ("@id", id));
            return id;
        });
        Assert.That(reused, Is.EqualTo(followed.Id));
        Assert.That(Count(library, "SELECT count(*) FROM transfer_item WHERE local_ref IS NOT NULL OR related_artist_id IS NOT NULL"), Is.Zero);

        // A backup made before the cleanup fix may already contain both stale references.
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE transfer_item SET local_ref=@id,related_artist_id=@id", ("@id", reused)));
        var current = (await service.ArtistsAsync()).Single();
        Assert.That(current.Name, Is.EqualTo("Original"));
        Assert.That(current.LocalId, Is.Null);
        Assert.That(current.Target, Is.EqualTo(new FollowTarget("Original")));
        var again = await follows.FollowAsync(current.Target);
        Assert.That(again.Id, Is.Not.EqualTo(reused));
        Assert.That(again.Mbid, Is.Null);
    }

    [Test]
    public async Task LaterImportsMatchVisibleTracksByNameAndAliasWithoutGuessingBetweenNamesakes()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var plan = await service.PlanAsync(Export(artists: [new("Absent", null), new("Kept", null), new("Nickname", null)]));
        await service.ApplyAsync(plan, Select(plan));
        Assert.That((await service.ArtistsAsync()).All(row => row.LocalId is null), Is.True);

        await library.SeedAsync(1, "Кепт", "Song");
        await library.SeedAsync(2, "Stage Name", "Another", alias: "Nickname");
        var matched = await service.ArtistsAsync();
        Assert.That(matched.Select(row => row.Name), Is.EqualTo(new[] { "Кепт", "Stage Name", "Absent" }));
        Assert.That(matched.Select(row => row.LocalId), Is.EqualTo(new long?[] { 1, 2, null }));
        Assert.That(matched.Select(row => row.Tracks), Is.EqualTo(new[] { 1, 1, 0 }));
        Assert.That(matched[1].Target.LocalId, Is.EqualTo(2));

        await library.Writer.ExecuteAsync(c =>
        {
            // Different MBIDs keep the two namesakes separate despite the shared transliteration.
            HistoryLibrary.Seed(c, 3, "Kept", "Namesake");
            c.Execute("UPDATE artist SET mbid=CASE id WHEN 1 THEN 'A' ELSE 'B' END WHERE id IN (1,3)");
            c.Execute("UPDATE track SET hidden_at=1 WHERE id=2");
        });
        Assert.That(Count(library, "SELECT count(*) FROM artist WHERE id IN (1,3)"), Is.EqualTo(2));
        Assert.That((await service.ArtistsAsync()).All(row => row.LocalId is null), Is.True);
        Assert.That(library.Network.Creations, Is.Zero);
    }

    [Test]
    public async Task AFollowedChannelWithLaterTracksKeepsItsIdentityAmongNamesakes()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var plan = await service.PlanAsync(Export(artists: [new("Band", "UCband")], kind: ExportArchiveKind.Takeout));
        await service.ApplyAsync(plan, Select(plan, removed: true));
        var row = (await service.ArtistsAsync()).Single();
        var follows = new ArtistFollows(library.Writer, TimeProvider.System);
        var followed = await follows.FollowAsync(row.Target);
        await service.RecordFollowAsync(row, followed.Id);
        await library.SeedAsync(2, "Band", "Namesake");
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO recording(id,title) VALUES(3,'Later');
            INSERT INTO recording_artist(recording_id,artist_id,position) VALUES(3,@artist,0);
            INSERT INTO track(recording_id,title_norm,added_at) VALUES(3,'later',1);
            """, ("@artist", followed.Id)));
        var current = (await service.ArtistsAsync()).Single();
        Assert.That(current.LocalId, Is.EqualTo(followed.Id));
        Assert.That(current.Tracks, Is.EqualTo(1));
        Assert.That(current.Target.SourceId, Is.EqualTo("UCband"));
    }

    [Test]
    public async Task BrowsingAllTransferredArtistsOrdersTheCollectionFirstAndSendsNothing()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        await library.Writer.ExecuteAsync(c =>
        {
            for (var i = 1; i <= 120; i++)
                HistoryLibrary.Seed(c, i, $"Band {i:000}", "Track");
        });
        var artists = Enumerable.Range(1, 170).Reverse()
            .Select(i => new ExportArtist(i <= 120 ? $"Band {i:000}" : $"Act {i:000}", $"spotify:artist:{i}")).ToArray();
        var plan = await service.PlanAsync(Export(artists: artists));
        await service.ApplyAsync(plan, Select(plan));
        var rows = await service.ArtistsAsync();
        Assert.That(rows.Select(r => r.Name), Is.EqualTo(artists.Reverse().Select(a => a.Name)));
        Assert.That(rows.Take(120).All(r => r.Tracks == 1 && r.LocalId.HasValue), Is.True);
        Assert.That(rows.Skip(120).All(r => r.LocalId is null), Is.True);
        Assert.That(rows.All(r => r.Target.SourceId is null), Is.True);
        Assert.That(await service.ArtistCountAsync(), Is.EqualTo(170));
        Assert.That(Count(library, "SELECT count(*) FROM artist WHERE followed=1"), Is.Zero);
        Assert.That(service.NetworkCreations, Is.Zero);
        Assert.That(Count(library, "SELECT count(*) FROM outbound_log"), Is.Zero);
    }

    [Test]
    public async Task TakeoutSelectsOnlyCollectionMatchesAndRemovalAppliesOnlyToThatSource()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        await library.Writer.ExecuteAsync(c =>
        {
            for (var i = 1; i <= 20; i++)
                HistoryLibrary.Seed(c, i, $"Channel {i:00}", "Track");
        });
        var channels = Enumerable.Range(1, 60).Select(i => new ExportArtist($"Channel {i:00}", $"UC{i}")).ToArray();
        var takeout = await service.PlanAsync(Export(artists: channels, kind: ExportArchiveKind.Takeout));
        Assert.That(takeout.Items.Count(i => i.SelectedByDefault && i.LocalId is not null), Is.EqualTo(20));
        Assert.That(takeout.Items.Count(i => !i.SelectedByDefault && i.LocalId is null), Is.EqualTo(40));
        await service.ApplyAsync(takeout, Select(takeout, removed: true));
        var spotify = await service.PlanAsync(Export(artists: [new("Another", "UC1")]));
        await service.ApplyAsync(spotify, Select(spotify));
        var rows = await service.ArtistsAsync();
        Assert.That(rows, Has.Count.EqualTo(61));
        Assert.That(rows[20].Source, Is.EqualTo("spotify"));
        Assert.That(rows[21].Name, Is.EqualTo("Channel 21"));
        using var undo = await service.RemoveArtistAsync("youtube_music", "UC1");
        Assert.That((await service.ArtistsAsync()).Single(r => r.Key == "UC1").Source, Is.EqualTo("spotify"));
        Assert.That((await service.PlanAsync(takeout.Export)).Items, Is.Empty);
        await undo.UndoAsync();
        Assert.That(await service.ArtistCountAsync(), Is.EqualTo(61));
    }

    [Test]
    public async Task EditionsAndArtistsUseOnlyTheCollection()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Кепт", "Song", path: "/music/one.mp3");
        await library.SeedAsync(2, "Another", "Second", path: "/music/two.mp3");
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO release(id,title,title_norm,album_artist_id,created_at,date) VALUES
            (1,'Album','album',1,1,'2024'),(2,'Album','album',1,1,'2025');
            UPDATE track SET release_id=id;
            UPDATE artist SET followed=1,follow_auto_download=1 WHERE id=1;
            """));
        var service = Service(library);
        var plan = await service.PlanAsync(Export(albums: [new("Kept", "Album", null)],
            artists: [new("Another", null), new("Kept", null), new("Zed", null)]));
        var album = plan.Items.Single(item => item.Kind == "album");
        Assert.That(album.Choices, Has.Count.EqualTo(2));
        var selected = Select(plan);
        selected = selected with { Items = selected.Items.Append((album.Kind, album.Key)).ToHashSet(),
            AlbumChoices = new Dictionary<string, long> { [album.Key] = 2 } };
        await service.ApplyAsync(plan, selected);
        Assert.That(await service.AlbumSourcesAsync(2), Is.EqualTo(new[] { "spotify" }));
        Assert.That(await service.AlbumSourcesAsync(1), Is.Empty);
        var artists = await service.ArtistsAsync();
        Assert.That(artists.Select(artist => artist.LocalId), Is.EqualTo(new long?[] { 1, 2, null }));
        var follows = new ArtistFollows(library.Writer, TimeProvider.System);
        await follows.LoadAsync();
        Assert.That(follows.Find(artists[0].Target)?.Mode, Is.EqualTo(FollowMode.AutoDownload));
        Assert.That(artists[0].Tracks, Is.EqualTo(2), "a track credited on both the recording and album counts once");
        Assert.That(Count(library, "SELECT follow_auto_download FROM artist WHERE id=1"), Is.EqualTo(1));
        Assert.That(service.NetworkCreations, Is.Zero);
        Assert.That(Count(library, "SELECT count(*) FROM outbound_log"), Is.Zero);
        using var undo = await service.RemoveArtistAsync("spotify", artists[0].Key);
        Assert.That((await service.PlanAsync(plan.Export)).Items, Is.Empty);
        Assert.That(await service.ArtistsAsync(), Has.Count.EqualTo(2));
        await undo.UndoAsync();
        Assert.That(await service.ArtistsAsync(), Has.Count.EqualTo(3));
    }

    [Test]
    public async Task ManualHeartsSurviveAndRemovedHeartsAndWishesStayRemoved()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Manual favorite");
        await library.SeedAsync(2, "Kept", "Imported favorite");
        using var favorites = new Core.Library.Favorites.FavoritesService(library.Writer, new(new(library.Writer), TimeProvider.System),
            new Core.Library.LibraryEvents());
        var service = Service(library);
        await favorites.AddManyAsync([1], "library");
        var export = Export(saved: [Track("Manual favorite"), Track("Imported favorite"), Track("Wishlist title", artist: "Synthetic artist")]);
        var plan = await service.PlanAsync(export);
        var original = (await service.ApplyAsync(plan, Select(plan)))!;
        Assert.That(Count(library, "SELECT count(*) FROM feedback"), Is.EqualTo(2));
        await favorites.RemoveAsync(2);
        var wished = (await library.Wishlist.ListAsync()).Single();
        await library.Wishlist.RemoveAsync(wished.Id);
        Assert.That((await service.PlanAsync(export)).Items, Is.Empty);
        await service.RemoveAsync(original.Batch);
        Assert.That(Count(library, "SELECT target_id FROM feedback"), Is.EqualTo(1));
        var repeat = await service.PlanAsync(export);
        Assert.That(repeat.Items, Is.Empty);
    }

    [Test]
    public async Task RemovedSavedTrackIsNotOfferedWhileAnotherTransferKeepsItsWish()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var track = Track("Still desired");
        var saved = Export(saved: [track]);
        var first = await service.PlanAsync(saved);
        var transferred = (await service.ApplyAsync(first, Select(first)))!;
        var second = await service.PlanAsync(Export([new("Road", [track])]));
        var keeping = (await service.ApplyAsync(second, Select(second)))!;

        await service.RemoveAsync(transferred.Batch);
        Assert.That((await library.Wishlist.ListAsync()).Single().Title, Is.EqualTo(track.Title));
        Assert.That((await service.PlanAsync(saved)).Items, Is.Empty);

        await service.RemoveAsync(keeping.Batch);
        Assert.That((await service.PlanAsync(saved)).Items.Single().State, Is.EqualTo(TransferRowState.Removed));
    }

    [Test]
    public async Task MigrationFromHistoryKeepsStableRowsAndOpenClassifications()
    {
        await using var library = await HistoryLibrary.Create();
        var path = Path.Combine(library.Root, "schema20.db");
        var db = new LibraryDatabase(path);
        await using var writer = new LibraryDbWriter(db, new TestLog().For<LibraryDbWriter>());
        await writer.MigrateAsync(new MigrationRunner(MigrationRunner.LoadEmbedded().Where(migration => migration.Version <= 20)));
        await writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO playlist(name,name_norm,kind,created_at,modified_at,import_batch) VALUES('Road','road','imported',1,1,'old');
            INSERT INTO playlist_item(playlist_id,pos,artist,title,added_at) VALUES(1,0,'Kept','Song',1);
            """));
        await writer.MigrateAsync(new MigrationRunner());
        Assert.That(db.Read(c => c.Scalar<long>("SELECT entry_id FROM playlist_item")), Is.Positive);
        Assert.That(db.Read(c => c.Scalar<string>("SELECT legacy_batch FROM playlist_item")), Is.EqualTo("old"));
        Assert.That(db.Read(TableClasses.FindUnclassified), Is.Empty);
        Assert.That(TableClasses.Classify("transfer_batch"), Is.EqualTo(TableClass.Open));
        Assert.That(TableClasses.Classify("transfer_entry"), Is.EqualTo(TableClass.Open));
    }
}
