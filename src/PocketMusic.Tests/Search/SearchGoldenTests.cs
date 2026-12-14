using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Search;

/// <summary>
/// Scenarios of the local-search spec on the golden collection: what is searched, sections, normalisation, translit, layout,
/// word forms, substrings, typos, short queries, ranking and stable order.
/// </summary>
public sealed class SearchGoldenTests
{
    private TempLibrary _lib = null!;

    [OneTimeSetUp]
    public async Task Load()
    {
        _lib = await TempLibrary.CreateAsync();
        await GoldenCollection.LoadAsync(_lib);
    }

    [OneTimeTearDown]
    public async Task Unload() => await _lib.DisposeAsync();

    private Task<SearchResults> Query(string text, SearchChip chip = SearchChip.All) => _lib.Search.QueryAsync(text, chip);

    private static IEnumerable<string> Names(SearchResults r) =>
        r.Artists.Select(a => a.Name).Concat(r.Albums.Select(a => a.Title)).Concat(r.Tracks.Select(t => t.Title));

    // Что ищется

    [Test]
    public async Task Album_IsFoundByItsTitleWithItsTracks()
    {
        var all = await Query("OK Computer");
        var tracks = await Query("OK Computer", SearchChip.Tracks);
        Assert.Multiple(() =>
        {
            Assert.That(all.Albums.Select(a => a.Title), Does.Contain("OK Computer"));
            Assert.That(tracks.Tracks.Select(t => t.Title), Is.SupersetOf(new[] { "Airbag", "Karma Police", "No Surprises" }));
        });
    }

    [Test]
    public async Task Track_IsFoundByGenre()
    {
        var results = await Query("Metal", SearchChip.Tracks);
        Assert.That(results.Tracks.Select(t => t.Title), Does.Contain("Engel"));
    }

    [Test]
    public async Task Folder_IsFoundByItsName()
    {
        var results = await Query("Radiohead");
        Assert.That(results.Folders.Select(f => f.Name), Does.Contain("Radiohead"));
        var best = await Query("OK Computer");
        Assert.That(best.Folders.Select(f => f.Name), Does.Contain("OK Computer"));
    }

    [Test]
    public async Task Playlist_IsFoundByItsName()
    {
        var results = await Query("дорога");
        Assert.That(results.Playlists.Select(p => p.Name), Does.Contain("Дорога"));
    }

    [Test]
    public async Task HiddenTrack_IsNotFoundAndComesBack()
    {
        var id = GoldenCollection.TrackId(_lib, "Hysteria");
        await _lib.Commands.HideTracksAsync([id]);
        try
        {
            Assert.That((await Query("Hysteria", SearchChip.Tracks)).Tracks, Is.Empty);
        }
        finally
        {
            await _lib.Commands.UnhideTracksAsync([id]);
        }

        Assert.That((await Query("Hysteria", SearchChip.Tracks)).Tracks.Select(t => t.Id), Does.Contain(id));
    }

    [Test]
    public async Task ArtistAndAlbum_WithAllTracksHiddenAreNotFound()
    {
        var ids = _lib.Read(c => c.Query("SELECT id FROM track WHERE release_id = (SELECT id FROM release WHERE title = 'Surfacing')", r => r.GetInt64(0)));
        await _lib.Commands.HideTracksAsync(ids);
        try
        {
            var results = await Query("Sarah McLachlan");
            var album = await Query("Surfacing");
            Assert.Multiple(() =>
            {
                Assert.That(results.Artists.Select(a => a.Name), Does.Not.Contain("Sarah McLachlan"));
                Assert.That(album.Albums, Is.Empty);
            });
        }
        finally
        {
            await _lib.Commands.UnhideTracksAsync(ids);
        }
    }

    [Test]
    public async Task TrackWithoutFile_IsMarkedMissing()
    {
        var id = GoldenCollection.TrackId(_lib, "Lacrimosa");
        await _lib.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state = 'missing' WHERE id IN (SELECT file_id FROM track_file WHERE track_id = @id)", ("@id", id)));
        try
        {
            var found = (await Query("Lacrimosa", SearchChip.Tracks)).Tracks.Single();
            Assert.That(found.IsMissing, Is.True);
        }
        finally
        {
            await _lib.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state = 'published' WHERE id IN (SELECT file_id FROM track_file WHERE track_id = @id)", ("@id", id)));
        }
    }

    // Выдача по секциям и чипы

    [Test]
    public async Task ArtistQuery_GivesBestArtistFourAlbumsAndFiveTracksWithMore()
    {
        var r = await Query("Земфира");
        Assert.Multiple(() =>
        {
            Assert.That(r.Best?.Kind, Is.EqualTo(SearchKind.Artist));
            Assert.That(((SearchArtist)r.Best!.Item).Name, Is.EqualTo("Земфира"));
            Assert.That(r.Albums, Has.Count.EqualTo(4));
            Assert.That(r.Tracks, Has.Count.EqualTo(5));
            Assert.That(r.MoreTracks, Is.True);
            Assert.That(r.MoreAlbums, Is.False);
        });
    }

    [Test]
    public async Task TrackOnlyQuery_BestIsATrackAndOtherSectionsAreEmpty()
    {
        var r = await Query("Hold Up");
        Assert.Multiple(() =>
        {
            Assert.That(r.Best?.Kind, Is.EqualTo(SearchKind.Track));
            Assert.That(r.Artists, Is.Empty);
            Assert.That(r.Albums, Is.Empty);
            Assert.That(r.Playlists, Is.Empty);
        });
    }

    [Test]
    public async Task TrackChip_ListsAllFoundTracksInRankingOrder()
    {
        var all = await Query("Земфира");
        var chip = await Query("Земфира", SearchChip.Tracks);
        Assert.Multiple(() =>
        {
            Assert.That(chip.Tracks, Has.Count.EqualTo(50));
            Assert.That(chip.Tracks.Take(5).Select(t => t.Id), Is.EqualTo(all.Tracks.Select(t => t.Id)));
            Assert.That(chip.Best, Is.Null);
        });
    }

    // Нормализация, транслит, раскладка, словоформы

    [TestCase("елка", "Ёлка")]
    [TestCase("beyonce", "Beyoncé")]
    [TestCase("motley crue", "Mötley Crüe")]
    [TestCase("ляпис трубецкой", "Lyapis Trubetskoy")]
    [TestCase("zemfira", "Земфира")]
    [TestCase("yolka", "Ёлка")]
    [TestCase("rbyj", "Кино")]
    [TestCase("ьгыу", "Muse")]
    [TestCase("radiohed", "Radiohead")]
    [TestCase("земфра", "Земфира")]
    [TestCase("zepelin", "Led Zeppelin")]
    [TestCase("beatels", "The Beatles")]
    [TestCase("наутилс", "Наутилус Помпилиус")]
    [TestCase("head", "Radiohead")]
    public async Task Artist_IsFoundByNormalisedTranslitLayoutTypoAndSubstringQueries(string query, string artist)
    {
        var r = await Query(query, SearchChip.Artists);
        Assert.That(r.Artists.Select(a => a.Name), Does.Contain(artist), query);
    }

    [Test]
    public async Task QuotesAndDashes_DoNotMatter()
    {
        var r = await Query("город - сад", SearchChip.Tracks);
        Assert.That(r.Tracks.Select(t => t.Title), Does.Contain("Город — „Сад“"));
    }

    [TestCase("звёзды", "Звезда по имени Солнце")]
    [TestCase("dreaming", "Dreams")]
    public async Task WordForms_FindTracksByTheirStems(string query, string track)
    {
        var r = await Query(query, SearchChip.Tracks);
        Assert.That(r.Tracks.Select(t => t.Title), Does.Contain(track));
    }

    [Test]
    public async Task OriginalMatch_RanksAboveLayoutMatch()
    {
        await _lib.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO artist(id, name, name_norm, sort_name) VALUES (9001, 'ghbdtn', 'ghbdtn', '1ghbdtn'), (9002, 'привет', 'привет', '0привет')");
            c.Execute("INSERT INTO recording(id, title) VALUES (9001, 'x1'), (9002, 'x2')");
            c.Execute("INSERT INTO track(id, recording_id, title_norm, added_at) VALUES (9001, 9001, 'x1', 1), (9002, 9002, 'x2', 1)");
            c.Execute("INSERT INTO recording_artist(recording_id, artist_id) VALUES (9001, 9001), (9002, 9002)");
        });
        try
        {
            var r = await Query("ghbdtn", SearchChip.Artists);
            Assert.That(r.Artists.Select(a => a.Name), Is.EqualTo(new[] { "ghbdtn", "привет" }));
        }
        finally
        {
            await _lib.Writer.ExecuteAsync(c => c.Execute("DELETE FROM recording_artist WHERE artist_id IN (9001, 9002); DELETE FROM track WHERE id IN (9001, 9002); DELETE FROM recording WHERE id IN (9001, 9002); DELETE FROM artist WHERE id IN (9001, 9002)"));
        }
    }

    // Короткий запрос

    [Test]
    public async Task TwoLetters_MatchOnlyTheStartOfWords()
    {
        var r = await Query("ra");
        Assert.Multiple(() =>
        {
            Assert.That(r.Artists.Select(a => a.Name), Is.SupersetOf(new[] { "Radiohead", "Rammstein" }));
            Assert.That(r.Tracks.Select(t => t.Title), Does.Contain("Rain"));
            Assert.That(Names(r), Does.Not.Contain("Sarah McLachlan"));
        });
    }

    [Test]
    public async Task OneLetter_NamesStartingWithItComeBeforeOtherWords()
    {
        var r = await Query("к", SearchChip.Artists);
        var names = r.Artists.Select(a => a.Name).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(names, Does.Contain("Кино"));
            Assert.That(names, Does.Contain("Агата Кристи"));
            Assert.That(names.IndexOf("Кино"), Is.LessThan(names.IndexOf("Агата Кристи")));
            Assert.That(names.IndexOf("Кукрыниксы"), Is.LessThan(names.IndexOf("Агата Кристи")));
        });
    }

    [Test]
    public async Task ShortQuery_DoesNotUseSubstringsOrTypos()
    {
        var r = await Query("ad", SearchChip.Artists);
        Assert.That(r.Artists.Select(a => a.Name), Does.Not.Contain("Radiohead"));
    }

    // Ранжирование и стабильный порядок

    [Test]
    public async Task ExactName_RanksAbovePrefix()
    {
        var r = await Query("Muse", SearchChip.Artists);
        var names = r.Artists.Select(a => a.Name).ToList();
        Assert.That(names.IndexOf("Muse"), Is.LessThan(names.IndexOf("Museum of Love")));
    }

    [Test]
    public async Task TrackTitle_RanksAboveAlbumMatch()
    {
        var r = await Query("Help", SearchChip.Tracks);
        Assert.That(r.Tracks[0].Title, Is.EqualTo("Help!"));
        Assert.That(r.Tracks.Select(t => t.Title), Does.Contain("The Night Before"));
    }

    [Test]
    public async Task EqualScores_BestResultIsTheArtist()
    {
        var r = await Query("кино");
        Assert.Multiple(() =>
        {
            Assert.That(r.Best?.Kind, Is.EqualTo(SearchKind.Artist));
            Assert.That(r.Albums.Select(a => a.Title), Does.Contain("Кино"));
        });
    }

    [Test]
    public async Task EqualScores_KeepTheSameOrderOnRepeatedQueries()
    {
        var first = (await Query("intro", SearchChip.Tracks)).Tracks;
        var second = (await Query("intro", SearchChip.Tracks)).Tracks;
        var exact = first.Where(t => t.Title == "Intro").Select(t => t.Id).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(exact, Has.Count.EqualTo(2));
            Assert.That(first.Take(2).Select(t => t.Id), Is.EqualTo(exact), "the exact titles come first");
            Assert.That(exact, Is.Ordered, "equal scores and names go by ID");
            Assert.That(second.Select(t => t.Id), Is.EqualTo(first.Select(t => t.Id)));
        });
    }

    [Test]
    public async Task NothingFound_ForGibberish()
    {
        var r = await Query("qwzx");
        Assert.That(r.IsEmpty, Is.True);
    }

    [Test]
    public async Task FtsSyntax_InQueryIsPlainText()
    {
        foreach (var query in new[] { "\"a\" OR b", "NOT", "near(a b)", "a*", "\"", "x AND", "(", "title:help" })
        {
            Assert.DoesNotThrowAsync(async () => await Query(query), query);
        }
    }

    [Test]
    public async Task EmptyQuery_GivesNoResults()
    {
        Assert.That((await Query("  ")).IsEmpty, Is.True);
    }
}
