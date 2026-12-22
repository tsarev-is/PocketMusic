using System.Globalization;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Scenarios of untagged compilations on real files: the library assembles a compilation without tags from the tag facts it
/// keeps, and never moves a file for it.
/// </summary>
public sealed class UntaggedCompilationTests
{
    private const string Chapter = "Majestic Casual - Chapter 3";
    private const string ChapterFolder = "2016 - " + Chapter;

    private const string ForgetFacts =
        """
        UPDATE file SET fact_album = NULL, fact_album_norm = NULL, fact_year = NULL, fact_disc = NULL, fact_track = NULL, fact_artist = NULL,
            fact_album_artist = 0, fact_compilation = 0, fact_release_mbid = 0, facts_read_at = NULL
        """;

    private const string VariousAlbums = "SELECT COUNT(*) FROM release r JOIN artist a ON a.id = r.album_artist_id WHERE a.kind = 'various'";

    private TempLibrary _library = null!;

    [SetUp]
    public async Task Create()
    {
        _library = await TempLibrary.CreateAsync();
    }

    [TearDown]
    public async Task Dispose()
    {
        await _library.DisposeAsync();
    }

    private static string Place(TempLibrary library, string artist, string album, int? year, int number, string? title = null, string? albumArtist = null)
    {
        title ??= "Track " + number.ToString(CultureInfo.InvariantCulture);
        var folder = year is { } y ? y.ToString(CultureInfo.InvariantCulture) + " - " + album : album;
        return AudioFiles.Tagged(
            library.Lib(artist, folder, number.ToString("00", CultureInfo.InvariantCulture) + " - " + title + ".mp3"),
            title, artist, album, albumArtist, number, year: year);
    }

    private string Place(string artist, string album, int? year, int number, string? title = null, string? albumArtist = null)
    {
        return Place(_library, artist, album, year, number, title, albumArtist);
    }

    private List<string> PlaceChapter(int count = 40)
    {
        return Enumerable.Range(1, count).Select(n => Place("Artist " + n, Chapter, 2016, n)).ToList();
    }

    private List<string> LibraryFiles()
    {
        return Directory.EnumerateFiles(_library.LibraryRoot, "*", SearchOption.AllDirectories).Order().ToList();
    }

    /// <summary>
    /// What the phone held before the update: every file in the album of its own artist, with its hash, and no tag facts (the columns
    /// are new).
    /// </summary>
    private async Task IndexAsBeforeTheUpdateAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            var tags = _library.Tags.Read(path, ContainerSniffer.Sniff(path));
            await _library.IndexAsync(path, tags with { AlbumArtist = tags.Artists[0] }, new Core.Platform.LocalFileSystem().ComputeSha256(path));
        }

        await _library.Writer.ExecuteAsync(c => c.Execute(ForgetFacts));
    }

    private long ReleaseOf(long trackId)
    {
        return _library.Count("SELECT release_id FROM track WHERE id = " + trackId.ToString(CultureInfo.InvariantCulture));
    }

    private long TrackOf(string artist)
    {
        return _library.Count(
            "SELECT t.id FROM track t JOIN recording_artist ra ON ra.recording_id = t.recording_id AND ra.position = 0 JOIN artist a ON a.id = ra.artist_id WHERE a.name = '"
            + artist + "'");
    }

    // Requirement «Сборник без признака»

    [Test]
    public async Task FortyTracksOfFortyArtists_AreOneAlbumOfVariousArtists()
    {
        var paths = PlaceChapter();

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(40));
            Assert.That(
                _library.Count(VariousAlbums + " AND a.name = 'Various Artists' AND r.title = '" + Chapter + "' AND r.date = '2016'"),
                Is.EqualTo(1));
            Assert.That(_library.Count("SELECT COUNT(DISTINCT ra.artist_id) FROM recording_artist ra WHERE ra.role = 'primary'"), Is.EqualTo(40), "every track keeps its own artist");
            Assert.That(LibraryFiles(), Is.EqualTo(paths.Order().ToList()), "the files stay where they are");
        });
    }

    [Test]
    public async Task AnAlbumWithGuests_IsOneAlbumOfTheArtist_AndKeepsTheTrackArtists()
    {
        for (var n = 1; n <= 7; n++)
        {
            Place("ODESZA", "A Moment Apart", 2017, n);
        }

        var guest = Place("ODESZA feat. Madelyn Grant", "A Moment Apart", 2017, 8);
        Place("ODESZA & RY X", "A Moment Apart", 2017, 9);
        Place("ODESZA x Naomi Wild", "A Moment Apart", 2017, 10);

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT COUNT(*) FROM release r JOIN artist a ON a.id = r.album_artist_id WHERE a.name = 'ODESZA'"), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(10));
            Assert.That(
                _library.Count("SELECT COUNT(*) FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id WHERE a.name = 'ODESZA feat. Madelyn Grant'"),
                Is.EqualTo(1));
            Assert.That(_library.Count("SELECT COUNT(DISTINCT recording_id) FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id WHERE a.name = 'ODESZA'"), Is.EqualTo(10),
                "every track is also of the artist of the album");
            Assert.That(_library.Count("SELECT COUNT(*) FROM artist WHERE kind = 'various'"), Is.Zero);
            Assert.That(File.Exists(guest), Is.True);
        });
    }

    [Test]
    public async Task GreatestHitsOfThreeArtists_AreThreeAlbums()
    {
        foreach (var artist in new[] { "A", "B", "C" })
        {
            for (var n = 1; n <= 12; n++)
            {
                Place(artist, "Greatest Hits", 2000, n);
            }
        }

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(3));
            Assert.That(_library.Count("SELECT COUNT(*) FROM artist WHERE kind = 'various'"), Is.Zero);
        });
    }

    [Test]
    public async Task TwoTracksOfTwoArtists_AreTwoAlbums()
    {
        Place("A", Chapter, 2016, 1);
        Place("B", Chapter, 2016, 2);

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(2));
            Assert.That(_library.Count("SELECT COUNT(*) FROM artist WHERE kind = 'various'"), Is.Zero);
        });
    }

    [Test]
    public async Task ACompilationWithAFlagOrAnAlbumArtist_IsStillTheirs_NextToTheUntaggedOne()
    {
        for (var n = 1; n <= 4; n++)
        {
            Place("Artist " + n, "Majestic Casual - Chapter 1", 2015, n, albumArtist: "Various Artists ");
            Place("Other " + n, "Majestic Casual - Chapter 2", 2015, n, albumArtist: "Various Artists");
        }

        PlaceChapter(5);

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(3));
            Assert.That(_library.Count(VariousAlbums), Is.EqualTo(3));
            Assert.That(_library.Count("SELECT COUNT(*) FROM artist WHERE kind = 'various'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task TwoCompilationsOfOneTitleInDifferentYears_AreTwoAlbums()
    {
        for (var n = 1; n <= 4; n++)
        {
            Place("Old " + n, "Hits", 2015, n);
            Place("New " + n, "Hits", 2016, n);
        }

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(2));
            Assert.That(_library.Count(VariousAlbums + " AND r.date = '2015'"), Is.EqualTo(1));
            Assert.That(_library.Count(VariousAlbums + " AND r.date = '2016'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task TwoEditionsWithTheSameTracks_AreOneAlbumOfCopies_WhateverComesFirst()
    {
        // Same artists, titles and slots in 2015 and 2016: copies of one track, as for any album; the year is the earliest one,
        // not the one of the file that came first.
        var old = Enumerable.Range(1, 3).Select(n => Place("Artist " + n, "Hits", 2015, n)).ToList();
        var reissue = Enumerable.Range(1, 3).Select(n => AudioFiles.Tagged(
            _library.Lib("Reissue", n.ToString(CultureInfo.InvariantCulture) + ".mp3"), "Track " + n, "Artist " + n, "Hits", null, n, year: 2016, comment: "reissue")).ToList();

        foreach (var path in reissue.Concat(old))
        {
            await _library.IndexAsync(path, _library.Tags.Read(path, ContainerSniffer.Sniff(path)));
        }

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(3));
            Assert.That(_library.Count("SELECT COUNT(*) FROM track_file"), Is.EqualTo(6));
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_library.Count(VariousAlbums + " AND r.date = '2015'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AnExplicitAlbumArtistEqualToTheTrackArtist_IsNotUntagged()
    {
        foreach (var n in new[] { 1, 2, 3 })
        {
            Place("Artist " + n, "Split", 2010, n, albumArtist: "Artist " + n);
        }

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(3), "the owner tagged the album artist: it is theirs to decide");
            Assert.That(_library.Count("SELECT COUNT(*) FROM artist WHERE kind = 'various'"), Is.Zero);
        });
    }

    [Test]
    public async Task FlaggedTracks_DoNotMakeAnOtherwiseTooSmallGroupACompilation()
    {
        Place("A", "Mix", 2012, 1);
        Place("B", "Mix", 2012, 2);
        AudioFiles.Tagged(_library.Lib("C", "2012 - Mix", "03 - Three.mp3"), "Three", "C", "Mix", null, 3, year: 2012, compilation: true);

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release r JOIN artist a ON a.id = r.album_artist_id WHERE a.kind = 'normal'"), Is.EqualTo(2), "two untagged tracks are two albums");
            Assert.That(_library.Count(VariousAlbums), Is.EqualTo(1), "the flagged track is a compilation of its own");
            Assert.That(_library.Count("SELECT COUNT(*) FROM track t JOIN release r ON r.id = t.release_id JOIN artist a ON a.id = r.album_artist_id WHERE a.kind = 'various'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AReleaseMbid_KeepsTheTracksOutOfTheRule()
    {
        foreach (var n in new[] { 1, 2, 3 })
        {
            var path = Place("Artist " + n, "Tagged", 2014, n);
            var tags = _library.Tags.Read(path, ContainerSniffer.Sniff(path));
            await _library.IndexAsync(path, tags with { ReleaseMbid = "11111111-2222-3333-4444-55555555555" + n.ToString(CultureInfo.InvariantCulture) });
        }

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM artist WHERE kind = 'various'"), Is.Zero);
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(3));
        });
    }

    [Test]
    public async Task ATrackWithoutAYear_DoesNotTakeTheYearOfItsAlbum()
    {
        Place("A", "Mix", 2012, 1);
        Place("B", "Mix", 2012, 2);
        Place("C", "Mix", 2012, 3);
        var yearless = Place("C", "Mix", null, 4);

        await _library.ScanAsync();

        var track = _library.Count("SELECT track_id FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE f.path = '" + yearless + "'");
        Assert.Multiple(() =>
        {
            Assert.That(_library.Count(VariousAlbums), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT COUNT(*) FROM track t JOIN release r ON r.id = t.release_id JOIN artist a ON a.id = r.album_artist_id WHERE a.kind = 'various'"), Is.EqualTo(3));
            Assert.That(
                _library.Count("SELECT a.kind = 'normal' AND a.name = 'C' FROM track t JOIN release r ON r.id = t.release_id JOIN artist a ON a.id = r.album_artist_id WHERE t.id = " + track),
                Is.EqualTo(1), "the track without a year stays in the album of its artist");
        });
    }

    [Test]
    public async Task ALateTrack_JoinsTheCompilation_WhereverItsFileLies()
    {
        PlaceChapter();
        await _library.ScanAsync();

        var late = Place("Artist 41", Chapter, 2016, 41);
        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(41));
            Assert.That(File.Exists(late), Is.True);
        });
    }

    [Test]
    public async Task ALateCopyOfATrack_IsACopy_AndTheCompilationStays()
    {
        PlaceChapter(5);
        await _library.ScanAsync();

        // Other bytes, the same tags: another copy of track 3, which is in the «Various Artists» album now.
        AudioFiles.Tagged(_library.Lib("Elsewhere", "three.mp3"), "Track 3", "Artist 3", Chapter, null, 3, year: 2016, comment: "another rip");
        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(5));
            Assert.That(_library.Count("SELECT COUNT(*) FROM track_file"), Is.EqualTo(6));
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_library.Count(VariousAlbums), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task TheGroupStopsBeingACompilation_WhenLaterFilesBreakIt()
    {
        foreach (var (artist, n) in new[] { ("A", 1), ("B", 2), ("C", 3) })
        {
            Place(artist, "Greatest Hits", 2000, n);
        }

        await _library.ScanAsync();
        Assert.That(_library.Count("SELECT COUNT(*) FROM artist WHERE kind = 'various'"), Is.EqualTo(1), "three tracks of three artists are a compilation for now");
        var ids = _library.Read(c => ReadAll(c, "SELECT id, recording_id FROM track ORDER BY id"));
        var first = LibraryFiles();

        foreach (var artist in new[] { "A", "B", "C" })
        {
            for (var n = 1; n <= 12; n++)
            {
                if (!(artist == "A" && n == 1) && !(artist == "B" && n == 2) && !(artist == "C" && n == 3))
                {
                    Place(artist, "Greatest Hits", 2000, n);
                }
            }
        }

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(3));
            Assert.That(_library.Count(VariousAlbums), Is.Zero);
            Assert.That(_library.Read(c => ReadAll(c, "SELECT id, recording_id FROM track WHERE id <= 3 ORDER BY id")), Is.EqualTo(ids), "the first three keep their IDs");
            Assert.That(first.All(File.Exists), Is.True, "no file is moved");
            Assert.That(_library.Count("SELECT COUNT(*) FROM track t JOIN release r ON r.id = t.release_id JOIN artist a ON a.id = r.album_artist_id WHERE a.name = 'A'"), Is.EqualTo(12));
        });
    }

    [Test]
    public async Task TheOrderOfArrival_DoesNotChangeTheResult()
    {
        var results = new List<List<string>>();
        foreach (var order in new Func<List<string>, IEnumerable<string>>[]
        {
            paths => paths,
            paths => Enumerable.Reverse(paths),
            paths => paths.Select((p, i) => (p, i)).OrderBy(x => (x.i * 7) % paths.Count).Select(x => x.p),
        })
        {
            await using var library = await TempLibrary.CreateAsync();
            foreach (var path in order(PlaceMixture(library)))
            {
                await library.IndexAsync(path, library.Tags.Read(path, ContainerSniffer.Sniff(path)));
            }

            results.Add(Fingerprint(library));
        }

        PlaceMixture(_library);
        await _library.ScanAsync();
        results.Add(Fingerprint(_library));

        Assert.Multiple(() =>
        {
            Assert.That(results[0], Has.Count.EqualTo(22));
            Assert.That(results[0].Count(r => r.StartsWith("Various Artists|" + Chapter, StringComparison.Ordinal)), Is.EqualTo(6));
            Assert.That(results[1], Is.EqualTo(results[0]), "reversed");
            Assert.That(results[2], Is.EqualTo(results[0]), "interleaved");
            Assert.That(results[3], Is.EqualTo(results[0]), "a full scan");
        });
    }

    /// <summary>
    /// A compilation, three albums of one title with repeated numbers, an album with a guest, and two tracks that are too few.
    /// </summary>
    private static List<string> PlaceMixture(TempLibrary library)
    {
        var paths = Enumerable.Range(1, 6).Select(n => Place(library, "Artist " + n, Chapter, 2016, n)).ToList();
        foreach (var artist in new[] { "A", "B", "C" })
        {
            paths.AddRange(Enumerable.Range(1, 3).Select(n => Place(library, artist, "Greatest Hits", 2000, n)));
        }

        paths.AddRange(Enumerable.Range(1, 4).Select(n => Place(library, "ODESZA", "A Moment Apart", 2017, n)));
        paths.Add(Place(library, "ODESZA feat. Madelyn Grant", "A Moment Apart", 2017, 5));
        paths.Add(Place(library, "D", "Mix", 2012, 1));
        paths.Add(Place(library, "E", "Mix", 2012, 2));
        return paths;
    }

    private static List<string> Fingerprint(TempLibrary library)
    {
        return library.Read(c => c.Query(
            """
            SELECT a.name || '|' || r.title || '|' || coalesce(substr(r.date, 1, 4), '') || '|' || ta.name || '|' || t.title_norm
            FROM track t
            JOIN release r ON r.id = t.release_id
            JOIN artist a ON a.id = r.album_artist_id
            JOIN recording_artist ra ON ra.recording_id = t.recording_id AND ra.position = 0
            JOIN artist ta ON ta.id = ra.artist_id
            ORDER BY 1
            """,
            r => r.GetString(0)));
    }

    // Requirement «Раскладка сборника без признака»: «Уже разложенная коллекция»

    [Test]
    public async Task ACollectionLaidOutByArtist_IsOneAlbumAfterTheUpdate_AndKeepsFilesIdsLikesHistoryAndPlaylists()
    {
        var paths = PlaceChapter();
        await IndexAsBeforeTheUpdateAsync(paths);
        Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(40), "the state of the phone before the update");
        var tracks = _library.Read(c => ReadAll(c, "SELECT id, recording_id FROM track ORDER BY id"));
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO playlist (id, name) VALUES (1, 'Вечер');
            INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 0, 9), (1, 1, 3), (1, 2, 27);
            INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface)
            SELECT 'recording', recording_id, 'like', 1, 'test' FROM track WHERE id IN (1, 7);
            INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, last_checkpoint_at_utc, surface_type, initiated_by, route)
            SELECT id, recording_id, 's', 1000, 0, 1000, 'album', 'user', 'speaker' FROM track WHERE id IN (1, 2, 7);
            INSERT INTO queue_entry (entry_id, seq, track_id, part, source_index) VALUES (1, 1, 7, 'manual', 0);
            """));

        var likes = Dump("SELECT target_type, target_id, kind, created_at_utc FROM feedback ORDER BY id");
        var history = Dump("SELECT id, track_id, recording_id, started_at_utc FROM play_event ORDER BY id");
        var queue = Dump("SELECT entry_id, seq, track_id, part, source_index FROM queue_entry ORDER BY seq");
        var playlist = Dump("SELECT playlist_id, pos, track_id FROM playlist_item ORDER BY playlist_id, pos");

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_library.Count(VariousAlbums + " AND r.title = '" + Chapter + "'"), Is.EqualTo(1));
            Assert.That(_library.Read(c => ReadAll(c, "SELECT id, recording_id FROM track ORDER BY id")), Is.EqualTo(tracks), "track IDs and recordings are the same");
            Assert.That(likes, Has.Count.EqualTo(2));
            Assert.That(Dump("SELECT target_type, target_id, kind, created_at_utc FROM feedback ORDER BY id"), Is.EqualTo(likes), "the saved ♥ rows are the same");
            Assert.That(Dump("SELECT id, track_id, recording_id, started_at_utc FROM play_event ORDER BY id"), Is.EqualTo(history), "the history rows are the same");
            Assert.That(Dump("SELECT entry_id, seq, track_id, part, source_index FROM queue_entry ORDER BY seq"), Is.EqualTo(queue), "the queue is the same");
            Assert.That(Dump("SELECT playlist_id, pos, track_id FROM playlist_item ORDER BY playlist_id, pos"), Is.EqualTo(playlist), "the playlist is the same, in its order");
            Assert.That(LibraryFiles(), Is.EqualTo(paths.Order().ToList()), "the files stay where they are");
            Assert.That(Directory.Exists(_library.Lib("Various Artists")), Is.False);
            Assert.That(_library.Count("SELECT COUNT(*) FROM file WHERE publish_state = 'published' AND facts_read_at IS NOT NULL"), Is.EqualTo(40));
        });
    }

    // Tag facts in the database

    [Test]
    public async Task IndexedFiles_GetTheirFacts()
    {
        Place("Artist 1", Chapter, 2016, 1);
        AudioFiles.Tagged(_library.Lib("C", "2012 - Mix", "03 - Three.mp3"), "Three", "C", "Mix", "C", 3, discNo: 2, year: 2012, compilation: true);

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                Dump("SELECT fact_album, fact_album_norm, fact_year, fact_disc, fact_track, fact_artist, fact_album_artist, fact_compilation, fact_release_mbid FROM file ORDER BY fact_track"),
                Is.EqualTo(new[] { Chapter + "|majestic casual - chapter 3|2016||1|Artist 1|0|0|0", "Mix|mix|2012|2|3|C|1|1|0" }));
            Assert.That(_library.Count("SELECT COUNT(*) FROM file WHERE facts_read_at IS NULL"), Is.Zero);
        });
    }

    [Test]
    public async Task TheSchemaUpdate_LeavesTheKnownFilesWithoutFacts_ForTheBackgroundPass()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var all = MigrationRunner.LoadEmbedded();
        var facts = all.Single(m => m.Name == "tag_facts");
        await new MigrationRunner(all.Where(m => m.Version < facts.Version)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("INSERT INTO file (path, size, mtime, container, codec, tags_read_at) VALUES ('/a.mp3', 1, 1, 'mp3', 'mp3', 1)");

        await new MigrationRunner(all).ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(all.Max(m => m.Version)));
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM file WHERE facts_read_at IS NULL AND fact_album IS NULL AND fact_album_artist = 0"), Is.EqualTo(1));
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE name IN ('ix_file_fact_album', 'ix_file_facts_pending')"), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task AfterTheUpdate_TheBackgroundPassReadsTheFactsOnce_AndAnUnchangedScanReadsNoTags()
    {
        var paths = PlaceChapter(10);
        await IndexAsBeforeTheUpdateAsync(paths);
        Assert.That(_library.Count("SELECT COUNT(*) FROM file WHERE facts_read_at IS NULL"), Is.EqualTo(10));
        var before = _library.Tags.ReadCount;

        await _library.ScanAsync();
        var afterUpdate = _library.Tags.ReadCount;
        await _library.ScanAsync();
        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(afterUpdate - before, Is.EqualTo(10), "every known file is read once for its facts");
            Assert.That(_library.Tags.ReadCount, Is.EqualTo(afterUpdate), "an unchanged scan opens no file for the rule");
            Assert.That(_library.Count("SELECT COUNT(*) FROM file WHERE facts_read_at IS NULL"), Is.Zero);
            Assert.That(_library.Count(VariousAlbums), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AnUnchangedScanOfAnAssembledLibrary_ReadsNoTagsAndChangesNothing()
    {
        PlaceChapter();
        await _library.ScanAsync();
        var paths = LibraryFiles();
        var tracks = _library.Read(c => ReadAll(c, "SELECT id, release_id FROM track ORDER BY id"));
        var changes = _library.Changes.Count;
        var reads = _library.Tags.ReadCount;

        var result = await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Tags.ReadCount, Is.EqualTo(reads), "no tags are read");
            Assert.That(LibraryFiles(), Is.EqualTo(paths));
            Assert.That(_library.Read(c => ReadAll(c, "SELECT id, release_id FROM track ORDER BY id")), Is.EqualTo(tracks));
            Assert.That(result.AddedTracks, Is.Zero);
            Assert.That(_library.Changes.Count, Is.EqualTo(changes), "no library change is raised");
        });
    }

    [Test]
    public async Task TheFactsPass_GoesOnWhereAKilledPassStopped()
    {
        var paths = PlaceChapter(10);
        await IndexAsBeforeTheUpdateAsync(paths);

        // A pass killed after its first batch: the facts of the first files are saved, the rest are not.
        foreach (var path in paths.Take(4))
        {
            var facts = TagFacts.From(path, _library.Tags.Read(path, ContainerSniffer.Sniff(path)));
            await _library.Writer.ExecuteAsync(c => c.Execute(
                $"UPDATE file SET {TagFacts.SetColumns} WHERE path = @p", [.. facts.Parameters(1), ("@p", path)]));
        }

        Assert.That(_library.Count(VariousAlbums), Is.Zero, "the album waits while the facts of its files are not all known");
        var reads = _library.Tags.ReadCount;

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Tags.ReadCount - reads, Is.EqualTo(6), "only the files without facts are read");
            Assert.That(_library.Count("SELECT COUNT(*) FROM file WHERE facts_read_at IS NULL"), Is.Zero);
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
        });
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task AFileThatCannotBeReadNow_HoldsItsAlbumBack_AndIsReadByALaterPass()
    {
        var paths = PlaceChapter(6);
        await IndexAsBeforeTheUpdateAsync(paths);
        File.SetUnixFileMode(paths[2], UnixFileMode.None);
        try
        {
            await _library.ScanAsync();

            Assert.Multiple(() =>
            {
                Assert.That(_library.Count("SELECT COUNT(*) FROM file WHERE facts_read_at IS NULL"), Is.EqualTo(1));
                Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(6), "the album is not judged on five of its six tracks");
            });
        }
        finally
        {
            File.SetUnixFileMode(paths[2], UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM file WHERE facts_read_at IS NULL"), Is.Zero);
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
        });
    }

    // Hidden albums and «Продолжить»

    [Test]
    public async Task ATrackOfAHiddenAlbum_StaysHidden_AndJoinsTheCompilationWhenTheAlbumIsShown()
    {
        var paths = PlaceChapter(5);
        await IndexAsBeforeTheUpdateAsync(paths);
        var hiddenTrack = TrackOf("Artist 2");
        var hiddenAlbum = ReleaseOf(hiddenTrack);
        await _library.Commands.HideReleaseAsync(hiddenAlbum);

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(ReleaseOf(hiddenTrack), Is.EqualTo(hiddenAlbum), "the track stays in its hidden album");
            Assert.That(_library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.EqualTo(4));
            Assert.That(_library.Count("SELECT COUNT(*) FROM track WHERE hidden_at IS NOT NULL"), Is.Zero, "no hide of a track is made up");
            Assert.That(_library.Count(VariousAlbums), Is.EqualTo(1), "the other four make the compilation, the hidden one counts");
        });

        await _library.Commands.UnhideReleaseAsync(hiddenAlbum);

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.EqualTo(5));
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT COUNT(*) FROM release WHERE id = " + hiddenAlbum), Is.Zero);
        });
    }

    [Test]
    public async Task UndoingTheHideOfAnAlbum_LetsItsTrackJoinTheCompilation()
    {
        var paths = PlaceChapter(5);
        await IndexAsBeforeTheUpdateAsync(paths);
        var hiddenTrack = TrackOf("Artist 2");
        var hiddenAlbum = ReleaseOf(hiddenTrack);
        using var undo = await _library.Commands.ChangeVisibilityAsync([], trash: false, albumToHide: hiddenAlbum);

        await _library.ScanAsync();
        Assert.That(ReleaseOf(hiddenTrack), Is.EqualTo(hiddenAlbum), "the track waits in its hidden album");

        await undo.UndoAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.EqualTo(5));
            Assert.That(ReleaseOf(hiddenTrack), Is.Not.EqualTo(hiddenAlbum));
        });
    }

    [Test]
    public async Task AHiddenCompilation_StaysHidden_WhenItsGroupBreaks()
    {
        foreach (var (artist, n) in new[] { ("A", 1), ("B", 2), ("C", 3) })
        {
            Place(artist, "Greatest Hits", 2000, n);
        }

        await _library.ScanAsync();
        var compilation = _library.Count("SELECT r.id FROM release r JOIN artist a ON a.id = r.album_artist_id WHERE a.kind = 'various'");
        await _library.Commands.HideReleaseAsync(compilation);

        Place("A", "Greatest Hits", 2000, 2);
        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM track WHERE release_id = " + compilation), Is.EqualTo(3), "the hidden album keeps its tracks");
            Assert.That(_library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.EqualTo(1), "only the new track is visible");
        });
    }

    [Test]
    public async Task TheResumePoint_FollowsItsTrack_WhenAlbumsMergeAndSplit()
    {
        foreach (var (artist, n) in new[] { ("A", 1), ("B", 2), ("C", 3) })
        {
            Place(artist, "Greatest Hits", 2000, n);
        }

        await IndexAsBeforeTheUpdateAsync(Directory.EnumerateFiles(_library.LibraryRoot, "*", SearchOption.AllDirectories).Order());
        var track = TrackOf("B");
        await _library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO resume_point (object_type, object_id, track_id, source_index, position_ms, updated_at_utc) VALUES ('album', @r, @t, 0, 61000, 5)",
            ("@r", ReleaseOf(track)), ("@t", track)));

        await _library.ScanAsync();
        var compilation = ReleaseOf(track);

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count(VariousAlbums), Is.EqualTo(1));
            Assert.That(Dump("SELECT object_type, object_id, track_id, source_index, position_ms FROM resume_point"), Is.EqualTo(new[] { $"album|{compilation}|{track}|1|61000" }));
        });

        Place("A", "Greatest Hits", 2000, 2);
        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count(VariousAlbums), Is.Zero);
            Assert.That(ReleaseOf(track), Is.Not.EqualTo(compilation));
            Assert.That(Dump("SELECT object_type, object_id, track_id, source_index, position_ms FROM resume_point"), Is.EqualTo(new[] { $"album|{ReleaseOf(track)}|{track}|0|61000" }), "the position is in the album the track went back to");
        });
    }

    [Test]
    public async Task AnAlbumLike_GoesWithTheAlbumIntoTheCompilation()
    {
        var paths = PlaceChapter(4);
        await IndexAsBeforeTheUpdateAsync(paths);
        var track = TrackOf("Artist 3");
        await _library.Writer.ExecuteAsync(c =>
        {
            var release = c.Query("SELECT album_artist_id, title_norm FROM release WHERE id = @r", r => (r.GetInt64(0), r.GetString(1)), ("@r", ReleaseOf(track))).Single();
            var group = c.Insert(
                "INSERT INTO release_group (local_key, title) VALUES (@k, 'x')", ("@k", LibraryIndexer.LocalReleaseGroupKey(release.Item1, release.Item2)));
            c.Execute("UPDATE release SET release_group_id = @g WHERE id = @r", ("@g", group), ("@r", ReleaseOf(track)));
            c.Execute("INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('release_group', @g, 'like', 1, 'test')", ("@g", group));
        });

        await _library.ScanAsync();

        Assert.That(
            _library.Count("SELECT COUNT(*) FROM release r JOIN feedback f ON f.target_type = 'release_group' AND f.target_id = r.release_group_id WHERE r.id = " + ReleaseOf(track)),
            Is.EqualTo(1));
    }

    [Test]
    public async Task NewTagsOnEveryFileOfACompilation_KeepTheAlbumAndItsId()
    {
        var paths = PlaceChapter(4);
        await _library.ScanAsync();
        var compilation = _library.Count("SELECT id FROM release");

        foreach (var (path, n) in paths.Select((p, i) => (p, i + 1)))
        {
            // Tagged again (a new title on every file at once): new bytes, the same album.
            AudioFiles.Tagged(path, "Track " + n + " (remastered)", "Artist " + n, Chapter, null, n, year: 2016, comment: "remastered");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        }

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT id FROM release"), Is.EqualTo(compilation));
        });
    }

    private long TrackOfPath(string path)
    {
        return _library.Count("SELECT tf.track_id FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE f.path = '" + path + "'");
    }

    [Test]
    public async Task AMissingFile_DoesNotVote_AndItsTrackFollowsTheAlbum()
    {
        Place("A", "Mix", 2012, 1);
        Place("B", "Mix", 2012, 2);
        Place("C", "Mix", 2012, 3);
        var extra = Place("D", "Mix", 2012, 3, title: "Other");
        await _library.ScanAsync();
        Assert.That(_library.Count(VariousAlbums), Is.Zero, "a repeated number: not a compilation");
        var track = TrackOfPath(extra);
        var bytes = await File.ReadAllBytesAsync(extra);
        var stamp = File.GetLastWriteTimeUtc(extra);

        File.Delete(extra);
        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count(VariousAlbums), Is.EqualTo(1), "the three files in the library are a compilation, as a fresh scan of them finds");
            Assert.That(_library.Count("SELECT COUNT(*) FROM track WHERE id = " + track + " AND state = 'active'"), Is.EqualTo(1), "the missing track keeps its record");
            Assert.That(
                _library.Count("SELECT a.kind = 'various' FROM track t JOIN release r ON r.id = t.release_id JOIN artist a ON a.id = r.album_artist_id WHERE t.id = " + track),
                Is.EqualTo(1), "and is shown greyed in the compilation");
        });

        await File.WriteAllBytesAsync(extra, bytes);
        File.SetLastWriteTimeUtc(extra, stamp);
        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(TrackOfPath(extra), Is.EqualTo(track), "the file comes back to its track");
            Assert.That(_library.Count(VariousAlbums), Is.Zero, "with the file back the numbers repeat again");
        });
    }

    [Test]
    public async Task ResumePoints_OfAnAlbumThatSendsAndReceivesInOnePass_StayWithTheirTracks()
    {
        var first = Place("A", "T", 2016, 1);
        Place("B", "T", 2016, 2);
        Place("C", "T", 2016, 3);
        var fifth = Place("A", "T", 2015, 5);
        await _library.ScanAsync();
        var a1 = TrackOfPath(first);
        var a5 = TrackOfPath(fifth);
        var artistAlbum = ReleaseOf(a5);
        await _library.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO resume_point (object_type, object_id, track_id, source_index, position_ms, updated_at_utc)
            VALUES ('album', @va, @a1, 0, 1000, 20), ('album', @aa, @a5, 0, 5000, 10)
            """,
            ("@va", ReleaseOf(a1)), ("@a1", a1), ("@aa", artistAlbum), ("@a5", a5)));

        // One pass: the compilation of 2016 breaks (a repeated number), the tracks of 2015 become one.
        Place("D", "T", 2016, 1, title: "Other");
        Place("B", "T", 2015, 6);
        Place("C", "T", 2015, 7);
        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(ReleaseOf(a1), Is.EqualTo(artistAlbum), "the album of A receives its track of 2016 and sends its track of 2015");
            Assert.That(_library.Count(VariousAlbums + " AND r.date = '2015' AND r.id = " + ReleaseOf(a5)), Is.EqualTo(1));
            Assert.That(
                Dump("SELECT object_id, track_id, position_ms, updated_at_utc FROM resume_point ORDER BY updated_at_utc"),
                Is.EqualTo(new[] { $"{ReleaseOf(a5)}|{a5}|5000|10", $"{artistAlbum}|{a1}|1000|20" }));
        });
    }

    [Test]
    public async Task AVisibleTrack_DoesNotGoIntoAHiddenAlbum_WhenItsCompilationBreaks()
    {
        var first = Place("A", "T", 2016, 1);
        Place("B", "T", 2016, 2);
        Place("C", "T", 2016, 3);
        var old = Place("A", "T", 2010, 9);
        await _library.ScanAsync();
        var hidden = ReleaseOf(TrackOfPath(old));
        await _library.Commands.HideReleaseAsync(hidden);

        Place("D", "T", 2016, 1, title: "Other");
        await _library.ScanAsync();

        var a1 = TrackOfPath(first);
        Assert.Multiple(() =>
        {
            Assert.That(_library.Count(VariousAlbums), Is.Zero);
            Assert.That(ReleaseOf(a1), Is.Not.EqualTo(hidden));
            Assert.That(_library.Count("SELECT COUNT(*) FROM v_track_visible WHERE id = " + a1), Is.EqualTo(1), "the track stays visible");
            Assert.That(_library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.EqualTo(4));
            Assert.That(_library.Count("SELECT COUNT(*) FROM track WHERE release_id = " + hidden), Is.EqualTo(1), "the hidden album keeps only its own track");
        });
    }

    [Test]
    public async Task LikedAlbumsThatMerge_AreOneLikedCompilation_InTheFavorites()
    {
        var paths = PlaceChapter(4);
        await IndexAsBeforeTheUpdateAsync(paths);
        var signals = new PocketMusic.Core.Recommendations.Signals.ReactionSignalService(
            new PocketMusic.Core.Recommendations.Signals.FeedbackRepository(_library.Writer), _library.Time);
        using var favorites = new PocketMusic.Core.Library.Favorites.FavoritesService(_library.Writer, signals, _library.Events);
        await favorites.EnsureLoadedAsync();

        // The album of the first artist has a group without a ♥ (liked and unliked); the second and third are liked.
        await favorites.ToggleReleaseAsync(ReleaseOf(TrackOf("Artist 1")), "test");
        await favorites.ToggleReleaseAsync(ReleaseOf(TrackOf("Artist 1")), "test");
        await favorites.ToggleReleaseAsync(ReleaseOf(TrackOf("Artist 2")), "test");
        await favorites.ToggleReleaseAsync(ReleaseOf(TrackOf("Artist 3")), "test");

        await _library.ScanAsync();

        var liked = await favorites.GetFavoriteAlbumsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(liked.Select(a => a.ReleaseId), Is.EqualTo(new[] { ReleaseOf(TrackOf("Artist 1")) }), "the compilation is liked once");
            Assert.That(_library.Count("SELECT COUNT(*) FROM feedback WHERE target_type = 'release_group'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ATagReadInterruptedByTheDisk_IsTriedAgain_WithTheSameFileStamp()
    {
        var paths = PlaceChapter(3);
        await IndexAsBeforeTheUpdateAsync(paths);
        var flaky = paths[1];
        var failures = 2;
        var open = _library.Tags.OpenFile;
        _library.Tags.OpenFile = path => path == flaky && failures-- > 0 ? new FailingAfterRewind(open(path)) : open(path);

        var interrupted = _library.Tags.Read(flaky, ContainerSniffer.Sniff(flaky));
        Assert.That(interrupted.ProblemCode is not null && interrupted.ReadInterrupted, Is.True, "a read cut off by the disk is told from damaged tags");

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM file WHERE facts_read_at IS NULL"), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(3));
        });

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT COUNT(*) FROM file WHERE facts_read_at IS NULL"), Is.Zero);
            Assert.That(_library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
        });
    }

    /// <summary>
    /// A file whose reads fail once the tag reader went back to its start for the parser: the ID3 probe reads (it rewinds once
    /// itself), the parser does not.
    /// </summary>
    internal sealed class FailingAfterRewind(Stream inner) : Stream
    {
        private int _rewinds;
        private bool _read;

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set
            {
                _rewinds += _read && value == 0 ? 1 : 0;
                inner.Position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_rewinds >= 2)
            {
                throw new IOException("I/O error");
            }

            _read = true;
            return inner.Read(buffer, offset, count);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _rewinds += _read && origin == SeekOrigin.Begin && offset == 0 ? 1 : 0;
            return inner.Seek(offset, origin);
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private List<string> Dump(string sql)
    {
        return _library.Read(c => c.Query(sql, r => string.Join('|', Enumerable.Range(0, r.FieldCount).Select(i => Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)))));
    }

    private static List<(long, long)> ReadAll(Microsoft.Data.Sqlite.SqliteConnection c, string sql)
    {
        return c.Query(sql, r => (r.GetInt64(0), r.GetInt64(1)));
    }
}
