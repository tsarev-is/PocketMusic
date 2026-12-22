using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Tests.Library;
using SQLitePCL;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The reads over the albums cost as much as the library is large, not its square: counted in the steps of SQLite, not in time, so that a busy
/// machine changes nothing.
/// </summary>
public sealed class QueryCostTests
{
    private const int Tracks = 600;

    // Every track of the library read for each of its 300 albums takes more than 1 000 steps a track.
    private const int StepsPerTrack = 250;

    // One item read through its indexes; one pass over the tracks of the library takes more.
    private const int StepsPerItem = 3_000;

    [Test]
    public async Task TheAlbumsAreReadThroughTheirOwnTracks()
    {
        await using var library = await TempLibrary.CreateAsync();
        await FillAsync(library);
        var file = library.Read(c => c.Scalar<long>("SELECT max(id) FROM file"));
        var release = library.Read(c => c.Scalar<long>("SELECT max(id) FROM release"));

        Assert.Multiple(() =>
        {
            Cost(library, "the albums without a cover", Tracks * StepsPerTrack, c => HealthQueries.Count(c, HealthCategory.NoCover), Tracks / 4);
            Cost(library, "the covers to replace", Tracks * StepsPerTrack, c => TidyCovers.Candidates(c).Count, Tracks / 4);
            Cost(library, "the albums whose quality is checked", Tracks * StepsPerTrack, c => c.Query(
                $"SELECT r.id, {AlbumQualityOffers.Files}, {AlbumQualityOffers.Versions} FROM release r WHERE {AlbumQualityOffers.Checked}",
                r => r.GetInt64(0)).Count, Tracks / 2);
            Cost(library, "the single tracks", Tracks * StepsPerTrack, c => (int)c.Scalar<long>($"SELECT count(*) FROM {AlbumQualityOffers.SingleTracks}"), 0);
            Cost(library, "the names of one file", StepsPerItem, c => TidyNames.Read(c, file).Count, 1);
            Cost(library, "the copies of one album", StepsPerItem, c => AlbumBetterCopy.ReadAlbum(c, release)!.Tracks.Count, 2);
        });
    }

    [Test]
    public async Task TheTracksOfALargeAlbumAreNotCountedForEachOfThem()
    {
        await using var library = await TempLibrary.CreateAsync();
        await FillAsync(library, Tracks);
        Cost(library, "the single tracks", Tracks * StepsPerTrack, c => (int)c.Scalar<long>($"SELECT count(*) FROM {AlbumQualityOffers.SingleTracks}"), 0);
    }

    // The next page of a long search costs the same at its end as at its start.
    [Test]
    public async Task TheQueueOfASearchIsNotReadFromItsStartForEachItem()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.Writer.ExecuteAsync(c => c.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000)
            INSERT INTO health_batch_item (kind, subject_id, state, updated_at) SELECT 'lyrics', i, iif(i <= 19000, 'found', 'pending'), 1 FROM n
            """));
        Cost(library, "the next items of a search", StepsPerItem, c => HealthBatch.Pending(c, HealthBatchKind.Lyrics, 19_000).Count, HealthBatch.PageSize);
    }

    private static void Cost(TempLibrary library, string what, int limit, Func<SqliteConnection, int> read, int found)
    {
        var steps = 0;
        var count = library.Read(c =>
        {
            raw.sqlite3_progress_handler(c.Handle, 100, _ =>
            {
                steps += 100;
                return 0;
            }, null);
            try
            {
                return read(c);
            }
            finally
            {
                raw.sqlite3_progress_handler(c.Handle, 0, null, null);
            }
        });
        TestContext.Out.WriteLine($"{what}: {steps} steps");
        Assert.That(count, Is.EqualTo(found), what);
        Assert.That(steps, Is.LessThan(limit), what);
    }

    // Every second album has a cover.
    private static Task FillAsync(TempLibrary library, int perAlbum = 2) => library.Writer.ExecuteAsync(c =>
    {
        var artist = c.Insert("INSERT INTO artist (name, name_norm, sort_name, kind) VALUES ('Artist', 'artist', 'Artist', 'normal')");
        var artwork = c.Insert("INSERT INTO artwork (sha256, source_kind, source_path, width, height, mime) VALUES ('cover', 'folder', 'cover.jpg', 100, 100, 'image/jpeg')");
        for (var i = 0; i < Tracks; i += perAlbum)
        {
            var release = c.Insert(
                "INSERT INTO release (title, title_norm, album_artist_id, mbid, artwork_id, created_at) VALUES (@n, @n, @a, @n, @art, 1)",
                ("@n", "album " + i), ("@a", artist), ("@art", i / perAlbum % 2 == 0 ? artwork : null));
            for (var number = 1; number <= perAlbum; number++)
            {
                var name = $"song {i + number}";
                var recording = c.Insert("INSERT INTO recording (title) VALUES (@t)", ("@t", name));
                c.Execute("INSERT INTO recording_artist (recording_id, artist_id, role, position) VALUES (@r, @a, 'primary', 0)",
                    ("@r", recording), ("@a", artist));
                var track = c.Insert(
                    "INSERT INTO track (recording_id, release_id, track_no, title_norm, added_at, state) VALUES (@r, @l, @n, @t, 1, 'active')",
                    ("@r", recording), ("@l", release), ("@n", number), ("@t", name));
                var file = c.Insert(
                    """
                    INSERT INTO file (path, size, mtime, sha256, container, codec, bitrate, duration_ms, publish_state, tags_read_at)
                    VALUES (@p, 1000, 1, @p, 'mp3', 'mp3', 320, 200000, 'published', 1)
                    """, ("@p", library.Lib(name + ".mp3")));
                c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", track), ("@f", file));
            }
        }
    });
}
