using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The lyrics in the local search: they enter the index with the transaction that stores them, the section «В текстах» finds the
/// line with its time mark, and nothing of it changes the ranking of names.
/// </summary>
public sealed class LyricsSearchTests
{
    private const string Tram =
        "[00:12.40] Утренний трамвай идёт на кольцо\n[00:18.75] В окнах дрожит золотое лицо\n[00:48.00] Город проснулся, и я вместе с ним\n[00:54.30] Дым над рекой, над мостами дым";

    private TempLibrary _lib = null!;

    [SetUp]
    public async Task Create()
    {
        _lib = await TempLibrary.CreateAsync();
        AudioFiles.Tagged(_lib.Lib("Кино", "Группа крови", "01.mp3"), title: "Группа крови", artist: "Кино", album: "Группа крови", trackNo: 1);
        AudioFiles.Tagged(_lib.Lib("Кино", "Группа крови", "02.mp3"), title: "Закрой за мной дверь", artist: "Кино", album: "Группа крови", trackNo: 2);
        AudioFiles.Tagged(_lib.Lib("Северный ветер", "Первый снег", "01.mp3"), title: "Утренний трамвай", artist: "Северный ветер", album: "Первый снег", trackNo: 1);
        AudioFiles.Tagged(_lib.Lib("Северный ветер", "Первый снег", "02.mp3"), title: "Колыбельная", artist: "Северный ветер", album: "Первый снег", trackNo: 2);
        await _lib.ScanAsync();
    }

    [TearDown]
    public async Task Dispose() => await _lib.DisposeAsync();

    private long Track(string title) => _lib.Read(c => c.Scalar<long>(
        "SELECT t.id FROM track t JOIN recording r ON r.id = t.recording_id WHERE r.title = @t", ("@t", title)));

    private Task SetLyricsAsync(string title, string? plain, string? synced = null)
    {
        var track = Track(title);
        var text = new LyricsText(plain, synced);
        return _lib.Writer.ExecuteAsync(c => LyricsRepository.SaveLookup(c, c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", track)),
            text.IsSynced ? LyricsOutcome.Synced : LyricsOutcome.Plain, text, "query", _lib.Time.GetUtcNow().ToUnixTimeMilliseconds(), null));
    }

    private static string Marked(SearchLyricsHit hit)
    {
        var text = hit.Line;
        foreach (var range in hit.Matches.OrderByDescending(r => r.Start))
        {
            text = text.Insert(range.Start + range.Length, "»").Insert(range.Start, "«");
        }

        return text;
    }

    [Test]
    public async Task LyricsStoredByThePortion_AreFoundAtOnce_WithTheLineItsMatchAndItsTime()
    {
        Assert.That((await _lib.Search.QueryAsync("золотое лицо", SearchChip.All)).Lyrics, Is.Empty);

        await SetLyricsAsync("Утренний трамвай", null, Tram);
        var results = await _lib.Search.QueryAsync("золотое лицо", SearchChip.All);

        var hit = results.Lyrics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(hit.Track.Title, Is.EqualTo("Утренний трамвай"));
            Assert.That(hit.Track.Artist, Is.EqualTo("Северный ветер"));
            Assert.That(Marked(hit), Is.EqualTo("В окнах дрожит «золотое лицо»"));
            Assert.That(hit.LineIndex, Is.EqualTo(1));
            Assert.That(hit.TimeMs, Is.EqualTo(18750), "«Играть с этой строки» starts at the time mark of the line");
            Assert.That(results.Tracks, Is.Empty, "a line of a song is not a match of a name");
            Assert.That(results.IsEmpty, Is.False);
            Assert.That(_lib.Count("SELECT count(*) FROM outbound_log"), Is.Zero, "typing a query sends nothing");
        });
    }

    [Test]
    public async Task TheSpecExample_GroupOfBloodOnTheSleeve()
    {
        await SetLyricsAsync("Группа крови", "Тёплое место, но улицы ждут\nГруппа крови на рукаве\nМой порядковый номер на рукаве");
        await SetLyricsAsync("Колыбельная", "Спи, а группа крови подождёт");

        var results = await _lib.Search.QueryAsync("группа крови на рукаве", SearchChip.All);

        var hit = results.Lyrics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(hit.Track.Title, Is.EqualTo("Группа крови"));
            Assert.That(Marked(hit), Is.EqualTo("«Группа крови на рукаве»"));
            Assert.That(hit.TimeMs, Is.Null, "plain lyrics have no time marks: the track starts from the beginning");
        });
    }

    [Test]
    public async Task AMatchInTheTitleAndInTheLyrics_IsInBothSections_AndLyricsNeverLiftATrackAmongTheNames()
    {
        await SetLyricsAsync("Группа крови", "Группа крови на рукаве");
        await SetLyricsAsync("Колыбельная", "Спи, а группа крови подождёт\nи снова группа крови, группа крови, группа крови");

        var results = await _lib.Search.QueryAsync("группа крови", SearchChip.All);

        Assert.Multiple(() =>
        {
            Assert.That(results.Tracks.Select(t => t.Title), Is.EqualTo(new[] { "Группа крови", "Закрой за мной дверь" }),
                "«Треки» hold the matches of the title and the album only; the lullaby with the words in its lyrics is not among them");
            Assert.That(results.Lyrics.Select(h => h.Track.Title), Is.EquivalentTo(new[] { "Группа крови", "Колыбельная" }));
            Assert.That(results.Best!.Kind, Is.Not.EqualTo(SearchKind.Track).Or.Property(nameof(SearchBest.Item)).Not.Property(nameof(SearchTrack.Title)).EqualTo("Колыбельная"));
        });

        var without = await _lib.Writer.ExecuteAsync(c => c.Execute("DELETE FROM lyrics"));
        var names = await _lib.Search.QueryAsync("группа крови", SearchChip.All);
        Assert.That(names.Tracks.Select(t => t.Title), Is.EqualTo(results.Tracks.Select(t => t.Title)), "the same order with and without lyrics");
        Assert.That(without, Is.EqualTo(2));
    }

    [Test]
    public async Task NoMatchInAnyLyrics_LeavesTheSectionOut_AndTheOtherSectionsStay()
    {
        await SetLyricsAsync("Утренний трамвай", null, Tram);

        var results = await _lib.Search.QueryAsync("кино", SearchChip.All);

        Assert.Multiple(() =>
        {
            Assert.That(results.Lyrics, Is.Empty);
            Assert.That(results.MoreLyrics, Is.False);
            Assert.That(results.Artists.Select(a => a.Name), Is.EqualTo(new[] { "Кино" }));
            Assert.That(results.Tracks, Is.Not.Empty);
        });
    }

    [Test]
    public async Task TheLastWordMayBeUnfinished_AndWordsCloseToEachOtherCount_ButWordsFarApartDoNot()
    {
        await SetLyricsAsync("Утренний трамвай", null, Tram);

        var prefix = await _lib.Search.QueryAsync("золотое ли", SearchChip.All);
        var near = await _lib.Search.QueryAsync("трамвай кольцо", SearchChip.All);
        var far = await _lib.Search.QueryAsync("утренний дым", SearchChip.All);

        Assert.Multiple(() =>
        {
            Assert.That(Marked(prefix.Lyrics.Single()), Is.EqualTo("В окнах дрожит «золотое лицо»"));
            Assert.That(Marked(near.Lyrics.Single()), Is.EqualTo("Утренний «трамвай» идёт на «кольцо»"), "the words of one line in any order");
            Assert.That(far.Lyrics, Is.Empty, "words of the first and the last line are not one place in the song");
        });
    }

    [Test]
    public async Task PunctuationAndCase_DoNotMatter_AndTheMatchIsMarkedInTheWrittenLine()
    {
        await SetLyricsAsync("Утренний трамвай", null, Tram);

        var results = await _lib.Search.QueryAsync("ПРОСНУЛСЯ и я", SearchChip.All);

        Assert.That(Marked(results.Lyrics.Single()), Is.EqualTo("Город «проснулся, и я» вместе с ним"));
        Assert.That(results.Lyrics.Single().TimeMs, Is.EqualTo(48000));
    }

    [Test]
    public async Task TheOtherKeyboardLayout_FindsTheLineToo()
    {
        await SetLyricsAsync("Утренний трамвай", null, Tram);

        var results = await _lib.Search.QueryAsync("pjkjnjt kbwj", SearchChip.All);

        Assert.That(results.Lyrics.Select(h => h.Line), Is.EqualTo(new[] { "В окнах дрожит золотое лицо" }));
    }

    [Test]
    public async Task OneOrTwoCharacters_DoNotSearchTheLyrics()
    {
        await SetLyricsAsync("Утренний трамвай", "я и ты");

        Assert.That((await _lib.Search.QueryAsync("ты", SearchChip.All)).Lyrics, Is.Empty);
        Assert.That((await _lib.Search.QueryAsync("ты", SearchChip.Lyrics)).Lyrics, Is.Empty);
    }

    [Test]
    public async Task ChangedLyrics_ReplaceTheOldOnesInTheIndex_AndRemovedLyricsLeaveIt()
    {
        await SetLyricsAsync("Утренний трамвай", "Старые слова песни");
        Assert.That((await _lib.Search.QueryAsync("старые слова", SearchChip.All)).Lyrics, Has.Count.EqualTo(1));

        await SetLyricsAsync("Утренний трамвай", "Новые слова песни");
        Assert.Multiple(async () =>
        {
            Assert.That((await _lib.Search.QueryAsync("старые слова", SearchChip.All)).Lyrics, Is.Empty);
            Assert.That((await _lib.Search.QueryAsync("новые слова", SearchChip.All)).Lyrics, Has.Count.EqualTo(1));
        });

        await _lib.Writer.ExecuteAsync(c => c.Execute("DELETE FROM lyrics"));
        Assert.That((await _lib.Search.QueryAsync("новые слова", SearchChip.All)).Lyrics, Is.Empty, "the lyrics leave the index with the text");
        Assert.That(_lib.Read(c => c.Scalar<long>($"SELECT count(*) FROM {SearchSchema.LyricsTable}")), Is.Zero);
    }

    [Test]
    public async Task TracksInTheTrash_AndHiddenTracks_AreNotFoundByTheirLyrics()
    {
        await SetLyricsAsync("Утренний трамвай", "Общие слова один");
        await SetLyricsAsync("Колыбельная", "Общие слова два");
        await SetLyricsAsync("Группа крови", "Общие слова три");
        Assert.That((await _lib.Search.QueryAsync("общие слова", SearchChip.Lyrics)).Lyrics, Has.Count.EqualTo(3));

        await _lib.Commands.TrashTracksAsync([Track("Утренний трамвай")]);
        await _lib.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET hidden_at = 1 WHERE id = @t", ("@t", Track("Колыбельная"))));
        var results = await _lib.Search.QueryAsync("общие слова", SearchChip.Lyrics);

        Assert.That(results.Lyrics.Select(h => h.Track.Title), Is.EqualTo(new[] { "Группа крови" }));
    }

    [Test]
    public async Task ATrackWhoseFileIsMissing_IsStillFound_AndMarked()
    {
        await SetLyricsAsync("Утренний трамвай", null, Tram);
        await _lib.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file SET publish_state = 'missing' WHERE id IN (SELECT file_id FROM track_file WHERE track_id = @t)", ("@t", Track("Утренний трамвай"))));

        var hit = (await _lib.Search.QueryAsync("золотое лицо", SearchChip.All)).Lyrics.Single();

        Assert.That(hit.Track.IsMissing, Is.True, "the row is grey with «Файл не найден» and playback does not start");
    }

    [Test]
    public async Task TheSectionShowsThree_AndTheChipShowsThemAll_AndNothingElse()
    {
        foreach (var title in new[] { "Группа крови", "Закрой за мной дверь", "Утренний трамвай", "Колыбельная" })
        {
            await SetLyricsAsync(title, "Первая строка\nОбщая строка припева\nПоследняя строка");
        }

        var all = await _lib.Search.QueryAsync("общая строка припева", SearchChip.All);
        var chip = await _lib.Search.QueryAsync("общая строка припева", SearchChip.Lyrics);
        var names = await _lib.Search.QueryAsync("кино", SearchChip.Lyrics);

        Assert.Multiple(() =>
        {
            Assert.That(all.Lyrics, Has.Count.EqualTo(SearchTuning.LyricsSection));
            Assert.That(all.MoreLyrics, Is.True, "«Показать все»");
            Assert.That(chip.Lyrics, Has.Count.EqualTo(4));
            Assert.That(chip.MoreLyrics, Is.False);
            Assert.That(chip.Lyrics.Select(h => h.LineIndex), Is.All.EqualTo(1));
            Assert.That(chip.Artists.Count + chip.Albums.Count + chip.Tracks.Count + chip.Playlists.Count + chip.Folders.Count, Is.Zero, "no sections of other types");
            Assert.That(chip.Best, Is.Null);
            Assert.That(names.IsEmpty, Is.True, "«В текстах ничего не найдено»: the artist «Кино» is not a line of a song");
        });
    }

    [Test]
    public async Task TheChip_LoadsTheNextPageFromWhereTheFirstEnded()
    {
        foreach (var title in new[] { "Группа крови", "Закрой за мной дверь", "Утренний трамвай", "Колыбельная" })
        {
            await SetLyricsAsync(title, "Общая строка припева");
        }

        var first = await _lib.Search.QueryAsync("общая строка", SearchChip.Lyrics);
        var rest = await _lib.Search.QueryAsync("общая строка", SearchChip.Lyrics, default, 3);

        Assert.That(rest.Lyrics.Select(h => h.Track.Id), Is.EqualTo(first.Lyrics.Skip(3).Select(h => h.Track.Id)));
        Assert.That(first.Append(rest).Lyrics, Has.Count.EqualTo(5), "the page is appended to the list");
    }

    [Test]
    public async Task AfterTheUpdate_TheRebuildIndexesTheLyricsThatWereThere_AndSaysSoWhileItRuns()
    {
        await SetLyricsAsync("Утренний трамвай", null, Tram);

        // The index of the earlier version: no lyrics in it, and the version is 1.
        await _lib.Writer.ExecuteAsync(c =>
        {
            c.Execute($"DELETE FROM {SearchSchema.LyricsTable}");
            SearchIndexWriter.SetMeta(c, "index_version", "1");
        });
        Assert.That((await _lib.Search.QueryAsync("золотое лицо", SearchChip.Lyrics)).Lyrics, Is.Empty);

        using var maintainer = new SearchIndexMaintainer(_lib.Writer, _lib.Database, _lib.Storage, null, _lib.Log.For<SearchIndexMaintainer>()) { BatchSize = 1 };
        var search = new SearchService(_lib.Database, maintainer, _lib.Log.For<SearchService>());
        SearchResults? during = null;
        maintainer.AfterBatch = () => during ??= search.QueryAsync("золотое лицо", SearchChip.Lyrics).GetAwaiter().GetResult();
        await maintainer.EnsureAsync();
        var after = await search.QueryAsync("золотое лицо", SearchChip.Lyrics);

        Assert.Multiple(() =>
        {
            Assert.That(during, Is.Not.Null);
            Assert.That(during!.IndexBuilding, Is.True, "«Индекс текстов строится», not «Ничего не найдено»");
            Assert.That(after.IndexBuilding, Is.False);
            Assert.That(after.Lyrics.Select(h => h.Line), Is.EqualTo(new[] { "В окнах дрожит золотое лицо" }));
            Assert.That(SearchSchema.IndexVersion, Is.GreaterThan(1), "the version of the index moved, so every installed index is rebuilt");
        });
    }

    [Test]
    public async Task AnIndexOfVersion4_WithTheLinesAmongTheNames_GetsATableOfLinesAndIsRebuilt()
    {
        await SetLyricsAsync("Утренний трамвай", null, Tram);

        // A development build of this change kept the lines in track_fts and has no table of its own for them.
        await _lib.Writer.ExecuteAsync(c =>
        {
            c.Execute($"DROP TABLE {SearchSchema.LyricsTable}");
            SearchIndexWriter.SetMeta(c, "index_version", "4");
        });

        using var maintainer = new SearchIndexMaintainer(_lib.Writer, _lib.Database, _lib.Storage, null, _lib.Log.For<SearchIndexMaintainer>());
        var search = new SearchService(_lib.Database, maintainer, _lib.Log.For<SearchService>());
        await maintainer.EnsureAsync();

        Assert.That((await search.QueryAsync("золотое лицо", SearchChip.Lyrics)).Lyrics.Select(h => h.Line), Is.EqualTo(new[] { "В окнах дрожит золотое лицо" }));
    }

    [Test]
    public async Task APhrase_NeverRunsOverTwoLines()
    {
        await SetLyricsAsync("Утренний трамвай", null, Tram);

        // The end of the first line and the start of the second, as one phrase and as words close to each other.
        var across = await _lib.Search.QueryAsync("на кольцо в окнах", SearchChip.Lyrics);
        var within = await _lib.Search.QueryAsync("идёт на кольцо", SearchChip.Lyrics);

        Assert.Multiple(() =>
        {
            Assert.That(across.Lyrics, Is.Empty, "every line is matched on its own: a result always shows, and plays from, the line that holds the whole match");
            Assert.That(within.Lyrics.Single().LineIndex, Is.Zero);
            Assert.That(Marked(within.Lyrics.Single()), Is.EqualTo("Утренний трамвай «идёт на кольцо»"));
        });
    }

    [Test]
    public async Task TheMatchOnALaterLine_IsShownWithThatLineAndItsTime()
    {
        await SetLyricsAsync("Утренний трамвай", null, Tram);

        var hit = (await _lib.Search.QueryAsync("дым над рекой", SearchChip.All)).Lyrics.Single();

        Assert.That((hit.LineIndex, hit.TimeMs, hit.Line), Is.EqualTo((3, 54300L, "Дым над рекой, над мостами дым")));
    }

    [Test]
    public async Task TheLengthOfTheLyrics_DoesNotChangeTheOrderOfNames()
    {
        // Two tracks with the same title; one of them gets long lyrics that repeat the title.
        AudioFiles.Tagged(_lib.Lib("Другие", "Сборник", "01.mp3"), title: "Утренний трамвай", artist: "Другие", album: "Сборник", trackNo: 1);
        await _lib.ScanAsync();
        var before = (await _lib.Search.QueryAsync("утренний трамвай", SearchChip.Tracks)).Tracks.Select(t => t.Id).ToList();
        var scores = _lib.Read(c => c.Query(
            "SELECT rowid, bm25(track_fts, 3, 2.5, 1.5, 2, 1.5, 1, 0.8, 0.4) FROM track_fts WHERE track_fts MATCH '{title} : \"утренний\" \"трамвай\"' ORDER BY rowid",
            r => (r.GetInt64(0), r.GetDouble(1))));

        await SetLyricsAsync("Утренний трамвай", string.Join('\n', Enumerable.Repeat("Утренний трамвай идёт на кольцо и снова утренний трамвай", 60)));
        var after = (await _lib.Search.QueryAsync("утренний трамвай", SearchChip.Tracks)).Tracks.Select(t => t.Id).ToList();
        var scoresAfter = _lib.Read(c => c.Query(
            "SELECT rowid, bm25(track_fts, 3, 2.5, 1.5, 2, 1.5, 1, 0.8, 0.4) FROM track_fts WHERE track_fts MATCH '{title} : \"утренний\" \"трамвай\"' ORDER BY rowid",
            r => (r.GetInt64(0), r.GetDouble(1))));

        Assert.Multiple(() =>
        {
            Assert.That(before, Has.Count.EqualTo(2));
            Assert.That(after, Is.EqualTo(before), "the track with lyrics keeps its place among equal titles");
            Assert.That(scoresAfter.Select(s => s.Item1), Is.EqualTo(scores.Select(s => s.Item1)), "the names stay one entry per track: the lyrics are entries of their own");

            // The two entries differ only by the words of their artist and album. Sixty lines of lyrics on one of them change
            // neither which of the two scores better nor by how much in proportion: the lyrics add nothing to the length of
            // the entry of the names, which is what bm25 normalises by.
            Assert.That(Math.Sign(scoresAfter[0].Item2 - scoresAfter[1].Item2), Is.EqualTo(Math.Sign(scores[0].Item2 - scores[1].Item2)));
            Assert.That(scoresAfter[0].Item2 / scoresAfter[1].Item2, Is.EqualTo(scores[0].Item2 / scores[1].Item2).Within(0.05));
            Assert.That(_lib.Read(c => c.Scalar<string>("SELECT lyrics FROM track_fts WHERE rowid = @id", ("@id", Track("Утренний трамвай")))), Is.Empty);
        });
    }

    [Test]
    public async Task LinesOfLyrics_DoNotChangeTheScoresOfNames_WhateverTheirTermFrequencyAndLength()
    {
        // Names with different term frequencies and lengths: their BM25 order depends on the row count and the average length of
        // the table. Lines of lyrics, hundreds of them and much longer than a name, must not enter those statistics.
        AudioFiles.Tagged(_lib.Lib("Ветер", "Один", "01.mp3"), title: "Трамвай", artist: "Ветер", album: "Один", trackNo: 1);
        AudioFiles.Tagged(_lib.Lib("Звёзды над рекой и городом", "Длинное название большого альбома", "01.mp3"),
            title: "Трамвай трамвай последний ночной трамвай через весь спящий город", artist: "Звёзды над рекой и городом",
            album: "Длинное название большого альбома", trackNo: 1);
        await _lib.ScanAsync();
        const string Scores = "SELECT rowid, bm25(track_fts, 3, 2.5, 1.5, 2, 1.5, 1, 0.8, 0.4) FROM track_fts WHERE track_fts MATCH '{title} : \"трамвай\"' ORDER BY rowid";
        var order = (await _lib.Search.QueryAsync("трамвай", SearchChip.Tracks)).Tracks.Select(t => t.Id).ToList();
        var scores = _lib.Read(c => c.Query(Scores, r => (r.GetInt64(0), r.GetDouble(1))));

        var verse = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"строка {i} длинной песни про трамвай который едет через весь город и ещё дальше"));
        await SetLyricsAsync("Колыбельная", verse);
        await SetLyricsAsync("Закрой за мной дверь", verse);
        var orderAfter = (await _lib.Search.QueryAsync("трамвай", SearchChip.Tracks)).Tracks.Select(t => t.Id).ToList();
        var scoresAfter = _lib.Read(c => c.Query(Scores, r => (r.GetInt64(0), r.GetDouble(1))));

        Assert.Multiple(() =>
        {
            Assert.That(order, Has.Count.GreaterThanOrEqualTo(3));
            Assert.That(orderAfter, Is.EqualTo(order), "the tracks found by name keep their order");
            Assert.That(scoresAfter.Select(s => s.Item1), Is.EqualTo(scores.Select(s => s.Item1)));
            Assert.That(scoresAfter.Select(s => s.Item2), Is.EqualTo(scores.Select(s => s.Item2)).Within(1e-9),
                "the scores of names are computed over names only");
            Assert.That(_lib.Read(c => c.Scalar<long>($"SELECT count(*) FROM {SearchSchema.LyricsTable}")), Is.EqualTo(400));
        });
    }

    [Test]
    public async Task Pages_AreDisjointAndInOneOrder_WhenHundredsOfLinesScoreTheSame()
    {
        // 400 generated tracks with the same line: every match has the same score, far beyond one page.
        await _lib.DisposeAsync();
        _lib = await TempLibrary.CreateAsync();
        await _lib.Writer.ExecuteAsync(c =>
        {
            SearchBenchmark.Seed(c, 400);
            for (var id = 1; id <= 400; id++)
            {
                c.Execute("INSERT OR REPLACE INTO lyrics(recording_id, plain, source, fetched_at, outcome) VALUES (@id, 'Одинаковая строка припева', 'lrclib', 1, 'plain')", ("@id", id));
            }
        });
        var expected = _lib.Read(c => c.Query(
            "SELECT t.id FROM track t JOIN lyrics l ON l.recording_id = t.recording_id WHERE l.plain = 'Одинаковая строка припева' ORDER BY t.sort_key, t.id", r => r.GetInt64(0)));

        var pages = new List<SearchResults>();
        for (var offset = 0; offset < expected.Count; offset += SearchTuning.ChipPage)
        {
            pages.Add(await _lib.Search.QueryAsync("одинаковая строка", SearchChip.Lyrics, default, offset));
        }

        var ids = pages.SelectMany(p => p.Lyrics.Select(h => h.Track.Id)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(expected, Has.Count.GreaterThan(300));
            Assert.That(ids, Is.Unique, "no track is on two pages");
            Assert.That(ids, Is.EqualTo(expected), "no track is skipped, and equal scores go by name and ID on every page");
            Assert.That(pages.Take(pages.Count - 1).Select(p => p.MoreLyrics), Is.All.True);
            Assert.That(pages[^1].MoreLyrics, Is.False);
        });
    }

    [Test]
    public async Task AWordThatMoreLinesSingThanAreOrderedByName_IsPagedInTheOrderOfTheLibrary_WithoutHiddenTracks()
    {
        // 300 tracks sing the word in five lines each: more lines than are read to order the tracks by name.
        await _lib.DisposeAsync();
        _lib = await TempLibrary.CreateAsync();
        const string Lines = "Припев про дорогу\nСнова дорога\nИ опять дорога\nДорога домой\nКонец дороге, дорога";
        await _lib.Writer.ExecuteAsync(c =>
        {
            SearchBenchmark.Seed(c, 300);
            for (var id = 1; id <= 300; id++)
            {
                c.Execute("INSERT OR REPLACE INTO lyrics(recording_id, plain, source, fetched_at, outcome) VALUES (@id, @text, 'lrclib', 1, 'plain')", ("@id", id), ("@text", Lines));
            }

            c.Execute("UPDATE track SET hidden_at = 1 WHERE id IN (2, 150)");
            c.Execute("UPDATE track SET state = 'trashed', trashed_at = 1 WHERE id = 3");
        });
        Assert.That(SearchTuning.LyricsRankedLines, Is.LessThan(300 * 5));
        var expected = Enumerable.Range(1, 300).Select(id => (long)id).Except([2L, 3L, 150L]).ToList();

        var pages = new List<SearchResults>();
        for (var offset = 0; offset < expected.Count; offset += SearchTuning.ChipPage)
        {
            pages.Add(await _lib.Search.QueryAsync("дорога", SearchChip.Lyrics, default, offset));
        }

        var hits = pages.SelectMany(p => p.Lyrics).ToList();
        var section = await _lib.Search.QueryAsync("дорога", SearchChip.All);
        Assert.Multiple(() =>
        {
            Assert.That(hits.Select(h => h.Track.Id), Is.EqualTo(expected), "every visible track once, in one order on every page");
            Assert.That(hits.Select(h => h.LineIndex), Is.All.EqualTo(1), "the first line with the whole word");
            Assert.That(hits.Select(Marked), Is.All.EqualTo("Снова «дорога»"));
            Assert.That(pages.Take(pages.Count - 1).Select(p => p.MoreLyrics), Is.All.True);
            Assert.That(pages[^1].MoreLyrics, Is.False);
            Assert.That(section.Lyrics.Select(h => h.Track.Id), Is.EqualTo(new[] { 1L, 4L, 5L }), "the section shows the first of them");
            Assert.That(section.MoreLyrics, Is.True);
        });
    }

    [Test]
    public void TheLinesOfTheIndex_AreTheLinesOfTheScreen()
    {
        var synced = new LyricsText("ignored", Tram);
        var plain = new LyricsText("Первая, строка!\r\n\r\nТретья «строка»\n", null);

        Assert.Multiple(() =>
        {
            Assert.That(LyricsLines.SearchLines(synced), Has.Count.EqualTo(LyricsLines.From(synced).Count));
            Assert.That(LyricsLines.SearchLines(synced)[2], Is.EqualTo("город проснулся и я вместе с ним"));
            Assert.That(LyricsLines.From(synced)[2].Time, Is.EqualTo(TimeSpan.FromSeconds(48)));
            Assert.That(LyricsLines.From(plain).Select(l => l.Text), Is.EqualTo(new[] { "Первая, строка!", "", "Третья «строка»" }));
            Assert.That(LyricsLines.SearchLines(plain), Is.EqualTo(new[] { "первая строка", "", "третья строка" }), "an empty line keeps its number");
            Assert.That(LyricsLines.SearchLines(null), Is.Empty);
        });
    }
}
