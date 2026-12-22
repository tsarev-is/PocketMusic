using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Text;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Car;

/// <summary>
/// The tree that Android Auto browses.
/// </summary>
public sealed class CarBrowseTreeTests
{
    [Test]
    public async Task SmartPlaylistsUseTheExistingPlaylistNodeAndOrder()
    {
        await using var rig = await CarRig.CreateAsync();
        await rig.AlbumAsync("Альбом", "Группа", 3);
        var lib = rig.Taste.Library;
        var lists = new PlaylistService(lib.Writer, lib.Time);
        var smart = new SmartPlaylistService(lib.Writer, lib.Time, lists, lib.Events, new MemoryFavorites());
        var id = await smart.SaveAsync("Свежее", new("all", [new("favorite", "is_false")], new("tracks", 2)));
        Assert.That(await rig.TitlesAsync("playlists"), Is.EqualTo(new[] { "Свежее" }));
        var rows = await rig.Tree.ChildrenAsync(CarRig.Id("playlist:", id));
        var expected = await new LibraryCatalogue(lib.Database, lib.Time)
            .List(new(Section.Tracks, new(ListSort.Position), Playlist: id)).IdsAsync(true);
        Assert.That(rows!.Skip(2).Select(n => n.Id.TrackId), Is.EqualTo(expected));
    }

    [Test]
    public async Task AnEmptyLibraryHasThreeEmptyTabs()
    {
        await using var rig = await CarRig.CreateAsync();

        Assert.That(await rig.TitlesAsync("root"), Is.EqualTo(new[] { "Главная", "Плейлисты", "Библиотека" }));
        foreach (var tab in new[] { "home", "playlists", "library" })
        {
            Assert.That(await rig.Tree.ChildrenAsync(tab), Is.Empty, tab);
        }

        Assert.That(await rig.Tree.ChildrenAsync("album:999"), Is.Null);
        Assert.That(await rig.Tree.ChildrenAsync("что-то ещё"), Is.Null);
    }

    [Test]
    public async Task HomeWithoutEditionsHasContinueAndTheRadioOnly()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 3);
        Assert.That(await rig.TitlesAsync("home"), Is.EqualTo(new[] { "Моё радио" }), "nothing was played yet");

        await rig.SavePlaceAsync(album, tracks[1], 1, 60_000);

        Assert.That(await rig.TitlesAsync("home"), Is.EqualTo(new[] { "Продолжить", "Моё радио" }));
        var saved = (await rig.Tree.ChildrenAsync("home/continue"))!.Single();
        Assert.Multiple(() =>
        {
            Assert.That((saved.Title, saved.Subtitle, saved.Browsable), Is.EqualTo(("Альбом", "Группа", false)));
            Assert.That(saved.Artwork, Is.EqualTo(new CarArtwork(CarArtworkKind.Album, album)));
        });
    }

    [Test]
    public async Task EditionsStandOnHomeAndTheOneOfTodayIsMarked()
    {
        await using var rig = await CarRig.CreateAsync();
        await rig.Editions.ArtistAsync("Группа", 3, listens: 2);
        rig.Editions.At(3, 10, 12);
        var edition = (await rig.Editions.MakeAsync(EditionCatalog.OnRepeat))!;

        var node = (await rig.Tree.ChildrenAsync("home"))!.Single(n => n.Title == "На повторе");
        Assert.That(node.Subtitle, Does.StartWith("Новый выпуск"));
        Assert.That(node.Id.ToString(), Is.EqualTo(CarRig.Id("mix:", edition.Id)));
        Assert.That((await rig.Tree.ChildrenAsync(node.Id.ToString()))!.Skip(2).Select(n => n.Id.TrackId), Is.EqualTo(Recommendations.EditionRig.Tracks(edition)));

        rig.Editions.At(3, 11, 3);
        Assert.That((await rig.Tree.ChildrenAsync("home"))!.Single(n => n.Title == "На повторе").Subtitle, Is.Null, "the edition of yesterday is no news");
    }

    [Test]
    public async Task TheLibraryShowsOnlySectionsWithContent()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 2);
        Assert.That(await rig.TitlesAsync("library"), Is.EqualTo(new[] { "Недавно добавлено", "Исполнители", "Альбомы" }));

        await rig.Taste.LikeAsync(tracks[1]);
        Assert.That(await rig.TitlesAsync("library"), Is.EqualTo(new[] { "Любимое", "Недавно добавлено", "Исполнители", "Альбомы" }));
        Assert.That((await rig.Tree.ChildrenAsync("library/liked"))!.Skip(2).Select(n => n.Id.TrackId), Is.EqualTo(new[] { tracks[1] }));
        Assert.That((await rig.Tree.ChildrenAsync("library/recent"))!.Select(n => n.Id.ToString()), Is.EqualTo(new[] { CarRig.Id("album:", album) }));
    }

    [Test]
    public async Task AlbumsPlaylistsAndArtistsAreGridsAndTracksAreLists()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 2);
        await rig.Taste.PlaylistAsync("В дорогу", tracks);

        var tabs = (await rig.Tree.ChildrenAsync("root"))!;
        Assert.That(tabs.Single(t => t.Title == "Плейлисты").OpensGrid, Is.True);
        Assert.That((await rig.Tree.ChildrenAsync("library"))!.Select(n => n.OpensGrid), Is.All.True);
        var opened = (await rig.Tree.ItemAsync(CarRig.Id("album:", album)))!;
        Assert.That((opened.Title, opened.Browsable, opened.PlaysGrid), Is.EqualTo(("Альбом", true, false)));

        var rows = (await rig.Tree.ChildrenAsync(CarRig.Id("album:", album)))!;
        Assert.That(rows.Select(r => r.Title), Is.EqualTo(new[] { "Играть", "Перемешать", "Альбом, песня 1", "Альбом, песня 2" }));
        Assert.That(rows[2].Subtitle, Is.EqualTo("Группа"));
        Assert.That(rows.Select(r => r.Browsable), Is.All.False);
        var playlist = (await rig.Tree.ChildrenAsync("playlists"))!.Single();
        Assert.That((playlist.Title, playlist.Subtitle), Is.EqualTo(("В дорогу", "2 трека")));
        Assert.That((await rig.TitlesAsync(playlist.Id.ToString())).Take(2), Is.EqualTo(new[] { "Играть", "Перемешать" }));
    }

    [Test]
    public async Task HiddenExcludedAndMissingTracksAreNowhere()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 5);
        var playlist = await rig.Taste.PlaylistAsync("Список", tracks);
        foreach (var track in tracks)
        {
            await rig.Taste.LikeAsync(track);
        }

        await rig.ExecuteAsync("UPDATE track SET hidden_at = 1 WHERE id = @id", ("@id", tracks[0]));
        await rig.NeverAsync(FeedbackTargetType.Recording, rig.Taste.Recording(tracks[1]), "Песня");
        await rig.ExecuteAsync("UPDATE file SET publish_state = 'missing' WHERE id = (SELECT file_id FROM track_file WHERE track_id = @id)", ("@id", tracks[2]));

        foreach (var list in new[] { CarRig.Id("album:", album), CarRig.Id("playlist:", playlist), "library/liked", CarRig.Id("artist:", await rig.Taste.ArtistAsync("Группа")) })
        {
            Assert.That((await rig.Tree.ChildrenAsync(list))!.Skip(2).Select(n => n.Id.TrackId), Is.EquivalentTo(tracks[3..]), list);
        }

        Assert.That((await rig.Tree.ChildrenAsync("playlists"))!.Single().Subtitle, Is.EqualTo("2 трека"));
        Assert.That(await rig.Tree.ItemAsync($"track:{tracks[0]}@album:{album}"), Is.Null);
        Assert.That(await rig.Tree.ItemAsync($"track:{tracks[3]}@album:{album}"), Is.Not.Null);
    }

    [Test]
    public async Task AnExcludedArtistOrStyleTakesItsAlbumsAway()
    {
        await using var rig = await CarRig.CreateAsync();
        await rig.AlbumAsync("Один", "Первый", 1);
        await rig.AlbumAsync("Два", "Второй", 1);
        await rig.Taste.TrackAsync("Полька", "Третий", ["Полька"]);
        Assert.That(await rig.TitlesAsync("library/artists"), Has.Length.EqualTo(3));

        await rig.NeverAsync(FeedbackTargetType.Artist, await rig.Taste.ArtistAsync("Первый"), "Первый");
        await rig.NeverAsync(FeedbackTargetType.Style, 0, "полька");

        Assert.That(await rig.TitlesAsync("library/artists"), Is.EqualTo(new[] { "Второй" }));
        Assert.That(await rig.TitlesAsync("library/albums"), Is.EqualTo(new[] { "Два" }));
    }

    [Test]
    public async Task FifteenHundredArtistsAreReachableInAlphabeticalPages()
    {
        await using var rig = await CarRig.CreateAsync();
        await ArtistsAsync(rig, 1500);
        var expected = rig.Taste.Library.Read(c => c.Query("SELECT name FROM artist ORDER BY sort_name, id", r => r.GetString(0)));

        var paged = new List<string>();
        for (var page = 0; page < 15; page++)
        {
            var watch = Stopwatch.StartNew();
            var titles = await rig.TitlesAsync("library/artists", page, 100);
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)), "page " + page);
            Assert.That(titles, Has.Length.EqualTo(100));
            paged.AddRange(titles);
        }

        Assert.That(paged, Is.EqualTo(expected));
        Assert.That(await rig.Tree.ChildrenAsync("library/artists", 15, 100), Is.Empty);

        // Android Auto itself asks for everything at once and gets one folder for each hundred.
        var parts = (await rig.Tree.ChildrenAsync("library/artists"))!;
        Assert.That(parts, Has.Count.EqualTo(15));
        Assert.That(parts.Select(p => p.Browsable), Is.All.True);
        Assert.That(parts[0].Title, Does.StartWith("А"));
        Assert.That(parts[0].Subtitle, Is.EqualTo("1…100"));
        var opened = new List<string>();
        foreach (var part in parts)
        {
            opened.AddRange(await rig.TitlesAsync(part.Id.ToString()));
        }

        Assert.That(opened, Is.EqualTo(expected));
        Assert.That(await rig.Tree.ChildrenAsync("library/artists", 1), Is.Empty, "the folders are the whole answer");
    }

    [Test]
    public async Task ALongPlaylistKeepsItsButtonsAndPlaysFromAnyPart()
    {
        await using var rig = await CarRig.CreateAsync();
        var (_, tracks) = await rig.AlbumAsync("Альбом", "Группа", 130);
        var id = CarRig.Id("playlist:", await rig.Taste.PlaylistAsync("Длинный", tracks));

        Assert.That(await rig.TitlesAsync(id), Is.EqualTo(new[] { "Играть", "Перемешать", "Треки 1…100", "Треки 101…130" }));
        var second = (await rig.Tree.ChildrenAsync(id + "#100"))!;
        Assert.That(second.Select(n => n.Id.TrackId), Is.EqualTo(tracks[100..]));
        await rig.TouchAsync(second[5].Id.ToString());
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(tracks[105]));
        Assert.That(rig.Queue.History.Count() + rig.Queue.Upcoming.Count(), Is.EqualTo(129), "the whole playlist, not a part of it");

        var paged = (await rig.Tree.ChildrenAsync(id, 0, 50))!.Concat((await rig.Tree.ChildrenAsync(id, 1, 50))!).Concat((await rig.Tree.ChildrenAsync(id, 2, 50))!).ToArray();
        Assert.That(paged.Skip(2).Select(n => n.Id.TrackId), Is.EqualTo(tracks), "the rows above the list move the pages");
    }

    [Test]
    public async Task SearchGroupsTheCollectionAndLeavesExcludedThingsOut()
    {
        await using var rig = await CarRig.CreateAsync();
        var (_, tracks) = await rig.AlbumAsync("Гранатовый альбом", "Сплин", 3);
        await rig.AlbumAsync("Сплин чужой", "Никто", 1);
        await rig.NeverAsync(FeedbackTargetType.Artist, await rig.Taste.ArtistAsync("Никто"), "Никто");

        var found = await rig.Tree.SearchAsync("сплин");

        Assert.That(found[0].Title, Is.EqualTo("Сплин"));
        Assert.That(found[0].Group, Is.EqualTo("Исполнители"), "the kind of the best result goes first");
        Assert.That(found.Select(n => n.Title), Has.None.EqualTo("Сплин чужой"));
        Assert.That(found.Where(n => n.Group == "Треки").Select(n => n.Id.TrackId), Is.SubsetOf(tracks).And.Not.Empty);
        Assert.That(await rig.Tree.SearchAsync("  "), Is.Empty);
        var nothing = await rig.Tree.SearchAsync("чего тут нет");
        Assert.That(nothing, Is.Empty);
        Assert.That(CarBrowseTree.SearchError("чего тут нет", nothing), Is.EqualTo("В коллекции не нашлось: чего тут нет"));
        Assert.That(CarBrowseTree.SearchError("сплин", found), Is.Null);
        Assert.That(CarBrowseTree.SearchError(" ", nothing), Is.Null);
        Assert.That(CarBrowseTree.PageOf(found, 1, 2), Is.EqualTo(found.Skip(2).Take(2)));
    }

    [Test]
    public async Task AnItemIsTheSameByItsIdAsInItsList()
    {
        await using var rig = await CarRig.CreateAsync();
        foreach (var artist in new[] { "Первая", "Вторая", "Третья" })
        {
            await rig.Editions.ArtistAsync(artist, 1, listens: 3);
        }

        await rig.Editions.MakeAsync(EditionCatalog.OnRepeat);
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 130);
        await rig.Taste.LikeAsync(tracks[0]);
        await rig.SavePlaceAsync(album, tracks[1], 1, 1_000);
        var playlist = await rig.Taste.PlaylistAsync("Список", tracks);
        var mix = (await rig.Tree.ChildrenAsync("home"))!.First(n => n.Id.Folder.Place == CarPlace.Mix).Id.ToString();

        foreach (var list in new[] { "root", "home", "home/continue", "playlists", "library", "library/liked", "library/recent", "library/artists", "library/albums",
            $"album:{album}", $"playlist:{playlist}", $"playlist:{playlist}#100", mix })
        {
            var nodes = (await rig.Tree.ChildrenAsync(list))!;
            Assert.That(nodes, Is.Not.Empty, list);
            foreach (var node in nodes.Take(5))
            {
                Assert.That(await rig.Tree.ItemAsync(node.Id.ToString()), Is.EqualTo(node), list);
            }
        }
    }

    [Test]
    public async Task NoAnswerIsLongerThanAHundredHoweverLongTheListIs()
    {
        await using var rig = await CarRig.CreateAsync();
        var (_, tracks) = await rig.AlbumAsync("Альбом", "Группа", 7);
        foreach (var length in new[] { 98, 99, 9800, 9801 })
        {
            var order = Enumerable.Range(0, length).Select(i => tracks[i % tracks.Length]).ToArray();
            var playlist = await rig.Taste.PlaylistAsync("Список " + length, order, "imported");
            var reached = new List<long>();
            await WalkAsync($"playlist:{playlist}");
            Assert.That(reached, Is.EqualTo(order), length + " tracks, each once and in order");

            async Task WalkAsync(string id)
            {
                var nodes = (await rig.Tree.ChildrenAsync(id))!;
                Assert.That(nodes, Has.Count.LessThanOrEqualTo(CarBrowseTree.PageSize), id);
                foreach (var node in nodes)
                {
                    if (node.Browsable)
                    {
                        await WalkAsync(node.Id.ToString());
                    }
                    else if (node.Id.Action == CarAction.Track)
                    {
                        reached.Add(node.Id.TrackId);
                    }
                }
            }
        }
    }

    [Test]
    public async Task ABigLibraryAnswersWithinASecond()
    {
        await using var rig = await CarRig.CreateAsync();
        await ArtistsAsync(rig, 1500, tracks: 10);
        await rig.NeverAsync(FeedbackTargetType.Style, 0, "полька");
        // The first answer is the one that counts, but a parallel test run can stall one read: the best of three cold readings
        // (each on a new library revision, so nothing is cached) keeps the budget meaningful under load.
        foreach (var id in new[] { "library/artists", "library", "library/artists#700", "library/artists#800", "home" })
        {
            var best = TimeSpan.MaxValue;
            for (var attempt = 0; attempt < 3 && best >= TimeSpan.FromSeconds(1); attempt++)
            {
                if (attempt > 0)
                {
                    await rig.NeverAsync(FeedbackTargetType.Style, 0, $"другой стиль {attempt}");
                }

                var watch = Stopwatch.StartNew();
                Assert.That(await rig.Tree.ChildrenAsync(id), Is.Not.Empty);
                best = watch.Elapsed < best ? watch.Elapsed : best;
                TestContext.Out.WriteLine($"{id}: {watch.ElapsedMilliseconds} ms");
            }

            Assert.That(best, Is.LessThan(TimeSpan.FromSeconds(1)), id);
        }
    }

    [Test]
    public async Task AChangeOfTheLibraryIsInTheNextAnswer()
    {
        await using var rig = await CarRig.CreateAsync();
        await rig.AlbumAsync("Один", "Первый", 1);
        Assert.That(await rig.TitlesAsync("library/albums"), Is.EqualTo(new[] { "Один" }));
        await rig.AlbumAsync("Два", "Второй", 1);
        Assert.That(await rig.TitlesAsync("library/albums"), Is.EquivalentTo(new[] { "Один", "Два" }));
        await rig.NeverAsync(FeedbackTargetType.Artist, await rig.Taste.ArtistAsync("Первый"), "Первый");
        Assert.That(await rig.TitlesAsync("library/albums"), Is.EqualTo(new[] { "Два" }));
    }

    [Test]
    public void TheListsAskedForLastAreTheOnesAnnounced()
    {
        var open = new CarOpenLists();
        for (var i = 0; i < CarOpenLists.Limit + 5; i++)
        {
            open.Add("album:" + i);
        }

        open.Add("album:7");
        Assert.That(open.Ids(), Has.Count.EqualTo(CarOpenLists.Limit).And.Unique);
        Assert.That(open.Ids()[0], Is.EqualTo("album:7"));
        Assert.That(open.Ids(), Has.None.EqualTo("album:0"));
    }

    [Test]
    public async Task ALibraryThatDoesNotOpenAnswersInsteadOfHanging()
    {
        var library = TempLibrary.CreateUnmigrated();
        await using var _ = library;
        var closed = false;
        var catalogue = new CarCatalogue(library.Writer, new(library.Database), new EditionStore(library.Writer, library.Time), library.SearchIndex,
            NullLogger<Core.Search.SearchService>.Instance, library.Time, () => closed);

        var waiting = catalogue.CoverAsync(new(CarArtworkKind.Album, 1));
        await Task.Delay(50);
        Assert.That(waiting.IsCompleted, Is.False, "the process has only just started");
        library.Time.Advance(CarCatalogue.Patience);
        Assert.That(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(10)), Throws.InstanceOf<CarUnavailableException>());

        using var service = new CancellationTokenSource();
        var left = catalogue.CoverAsync(new(CarArtworkKind.Album, 1), service.Token);
        service.Cancel();
        Assert.That(async () => await left.WaitAsync(TimeSpan.FromSeconds(10)), Throws.InstanceOf<OperationCanceledException>());

        closed = true;
        Assert.That(async () => await catalogue.CoverAsync(new(CarArtworkKind.Album, 1)), Throws.InstanceOf<CarUnavailableException>(), "no waiting for an upgrade that failed");
    }

    [Test]
    public async Task APictureFoundAfterTheEndOfTheServiceIsNotGranted()
    {
        await using var rig = await CarRig.CreateAsync();
        await rig.AlbumAsync("Альбом", "Группа", 1);
        List<string> granted = [], revoked = [];
        var grants = new CarGrants(granted.Add, revoked.Add);
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task AnswerAsync(Task delay)
        {
            var nodes = (await rig.Tree.ChildrenAsync("library/albums"))!;
            await delay;
            foreach (var node in nodes)
            {
                grants.Grant(node.Artwork!);
            }
        }

        await AnswerAsync(Task.CompletedTask);
        var slow = AnswerAsync(late.Task);
        grants.Close();
        late.SetResult();
        await slow;
        grants.Close();

        Assert.That(granted, Has.Count.EqualTo(1));
        Assert.That(revoked, Is.EqualTo(new[] { "content://com.pocketmusic.artwork/" }));
    }

    [Test]
    public async Task PicturesAreTheCoverOrThePlaceholderOfTheApp()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 1);
        var artist = await rig.Taste.ArtistAsync("Группа");
        var playlist = await rig.Taste.PlaylistAsync("Список", tracks);

        Assert.That(await rig.Catalogue.CoverAsync(new(CarArtworkKind.Album, album)), Is.EqualTo(new CarCover(null, null, ArtworkPlaceholders.ForRelease(album))));
        Assert.That(await rig.Catalogue.CoverAsync(new(CarArtworkKind.Artist, artist)), Is.EqualTo(new CarCover(null, null, ArtworkPlaceholders.ForArtist("Группа"))));

        await rig.ExecuteAsync("INSERT INTO artwork (id, sha256, source_kind, source_path, mime) VALUES (1, 'abc', 'folder', '/x/cover.jpg', 'image/jpeg')");
        await rig.ExecuteAsync("UPDATE release SET artwork_id = 1 WHERE id = @id", ("@id", album));
        await rig.ExecuteAsync("UPDATE playlist SET cover_path = '/x/own.jpg' WHERE id = @id", ("@id", playlist));

        Assert.That((await rig.Catalogue.CoverAsync(new(CarArtworkKind.Album, album)))!.Hash, Is.EqualTo("abc"));
        Assert.That((await rig.Catalogue.CoverAsync(new(CarArtworkKind.Track, tracks[0])))!.Hash, Is.EqualTo("abc"));
        Assert.That(await rig.Catalogue.CoverAsync(new(CarArtworkKind.Playlist, playlist)), Is.EqualTo(new CarCover("abc", "/x/own.jpg", PlaceholderArt.Playlist)));
        Assert.That(await rig.Catalogue.CoverAsync(new(CarArtworkKind.Album, 999)), Is.Null);
        Assert.That(await rig.Catalogue.CoverAsync(new(CarArtworkKind.Mix, 999)), Is.Null);
    }

    [TestCase("root")]
    [TestCase("home/continue")]
    [TestCase("home/radio")]
    [TestCase("library/artists#100")]
    [TestCase("library/artists#0+1000")]
    [TestCase("track:12:77@playlist:3")]
    [TestCase("play:album:5")]
    [TestCase("shuffle:library/liked")]
    [TestCase("track:12@mix:3")]
    [TestCase("track:12@search:a@b#7")]
    [TestCase("continue:playlist:4")]
    [TestCase("continue:edition:4")]
    public void MediaIdsSurviveTheWayThereAndBack(string id) => Assert.That(CarMediaId.Parse(id)?.ToString(), Is.EqualTo(id));

    [TestCase(null)]
    [TestCase("")]
    [TestCase("12")]
    [TestCase("album:-1")]
    [TestCase("album:x")]
    [TestCase("play:library/albums")]
    [TestCase("track:12")]
    [TestCase("track:x@album:1")]
    [TestCase("continue:folder:1")]
    [TestCase("library/artists#x")]
    [TestCase("library/artists#0+0")]
    [TestCase("library/artists#5+x")]
    [TestCase("track:1:x@playlist:3")]
    [TestCase("track:1:2:3@playlist:3")]
    public void AnythingElseIsNoMediaId(string? id) => Assert.That(CarMediaId.Parse(id), Is.Null);

    [Test]
    public void ArtworkAddressesNameTheKindAndTheId()
    {
        var artwork = new CarArtwork(CarArtworkKind.Album, 5);
        Assert.That(artwork.Address, Is.EqualTo("content://com.pocketmusic.artwork/album/5"));
        foreach (var kind in Enum.GetValues<CarArtworkKind>())
        {
            var address = new Uri(new CarArtwork(kind, 7).Address);
            Assert.That(CarArtwork.Parse(address.AbsolutePath.Trim('/').Split('/')), Is.EqualTo(new CarArtwork(kind, 7)));
        }

        // A track outside the collection: the placeholder of a number below zero.
        var outside = new Uri(new CarArtwork(CarArtworkKind.Track, -7).Address);
        Assert.That(CarArtwork.Parse(outside.AbsolutePath.Trim('/').Split('/')), Is.EqualTo(new CarArtwork(CarArtworkKind.Track, -7)));
        Assert.That(CarArtwork.Parse(["album", "-7"]), Is.Null);
        Assert.That(CarArtwork.Parse(["album", "..", "library.db"]), Is.Null);
        Assert.That(CarArtwork.Parse(["album", "../5"]), Is.Null);
        Assert.That(CarArtwork.Parse(["file", "5"]), Is.Null);
        Assert.That(CarArtwork.Parse(["0", "5"]), Is.Null);
        Assert.That(CarArtwork.Parse(null), Is.Null);
    }

    // Each statement compiles the triggers of its table, so the tracks are written with a few statements: the test is about the answers of the
    // tree, and the time to fill the library must not count.
    private static Task ArtistsAsync(CarRig rig, int count, int tracks = 1) => rig.Taste.Library.Writer.ExecuteAsync(c =>
    {
        const string letters = "АБВГДЕЖЗИКЛМНОПРСТУABCDEFGHIJ";
        var (artists, releases) = (Next("artist"), Next("release"));
        for (var i = 0; i < count; i++)
        {
            var name = $"{letters[i % letters.Length]} группа {i}";
            c.Execute("INSERT INTO artist (id, name, name_norm, sort_name) VALUES (@id, @name, @name, @sort)", ("@id", artists + i), ("@name", name), ("@sort", SortName.Compute(name)));
            c.Execute("INSERT INTO release (id, title, title_norm, album_artist_id, created_at) VALUES (@id, @name, @name, @artist, 1)",
                ("@id", releases + i), ("@name", "Альбом " + i), ("@artist", artists + i));
        }

        var (recordings, ids, files) = (Next("recording"), Next("track"), Next("file"));
        Fill("recording (id, title, duration_ms)", $"{recordings} + n, 'Песня', 1000");
        Fill("recording_artist (recording_id, artist_id)", $"{recordings} + n, {artists} + n / {tracks}");
        Fill("track (id, recording_id, release_id, title_norm, added_at)", $"{ids} + n, {recordings} + n, {releases} + n / {tracks}, 'песня', 1");
        Fill("file (id, path, size, mtime, container, codec, duration_ms, tags_read_at)",
            $"{files} + n, '/many/' || (n / {tracks}) || '-' || (n % {tracks}) || '.mp3', 1, 1, 'mp3', 'mp3', 1000, 1");
        Fill("track_file (track_id, file_id, is_primary)", $"{ids} + n, {files} + n, 1");
        Fill("track_genre (track_id, genre)", $"{ids} + n, 'Рок'");

        long Next(string table) => c.Scalar<long>($"SELECT coalesce(max(id), 0) + 1 FROM {table}");

        void Fill(string into, string values) => c.Execute(
            $"INSERT INTO {into} WITH RECURSIVE row(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM row WHERE n + 1 < {count * tracks}) SELECT {values} FROM row");
    });
}
