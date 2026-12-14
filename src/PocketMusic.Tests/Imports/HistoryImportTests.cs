using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Tests.Import;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Imports;

/// <summary>
/// A library under the test output directory, which stays on the worktree disk.
/// </summary>
internal sealed class HistoryLibrary : IAsyncDisposable
{
    private HistoryLibrary(string root, LibraryDatabase database, LibraryDbWriter writer, HistoryImportService service, IdleImportNetworkFactory network, WishlistStore wishlist)
    {
        Root = root;
        Database = database;
        Writer = writer;
        Service = service;
        Network = network;
        Wishlist = wishlist;
    }

    public string Root { get; }

    public LibraryDatabase Database { get; }

    public LibraryDbWriter Writer { get; }

    public WishlistStore Wishlist { get; }

    public HistoryImportService Service { get; }

    public IdleImportNetworkFactory Network { get; }

    public HistoryImportService NewSession() => new(Database, Writer, Network, new TestLog().For<HistoryImportService>(), Wishlist);

    public static async Task<HistoryLibrary> Create(Action<SqliteConnection>? afterWrite = null)
    {
        var root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "history-import", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.db"));
        var log = new TestLog();
        var writer = new LibraryDbWriter(database, log.For<LibraryDbWriter>(), afterWrite is null ? null : [afterWrite]);
        await writer.MigrateAsync(new MigrationRunner());
        var network = new IdleImportNetworkFactory();
        var wishlist = new WishlistStore(writer, TimeProvider.System);
        var service = new HistoryImportService(database, writer, network, log.For<HistoryImportService>(), wishlist);
        return new HistoryLibrary(root, database, writer, service, network, wishlist);
    }

    public async Task SeedAsync(long id, string artist, string title, string version = "original", long? duration = null, string? path = null, string? sourceId = null, string? url = null, string? alias = null)
    {
        await Writer.ExecuteAsync(connection => Seed(connection, id, artist, title, version, duration, path, sourceId, url));
        if (alias is not null)
        {
            // The writer rebuilds artist_fts from the artist row when the seed commits, which clears aliases.
            // The alias is written afterwards, the way the search column holds a name that is not a credited artist.
            await Writer.ExecuteAsync(connection => connection.Execute(
                "UPDATE artist_fts SET aliases = @extra WHERE rowid = @id",
                ("@id", id),
                ("@extra", alias)));
        }
    }

    public static void Seed(SqliteConnection connection, long id, string artist, string title, string version = "original", long? duration = null, string? path = null, string? sourceId = null, string? url = null)
    {
        connection.Execute(
            "INSERT INTO artist(id, name, name_norm, sort_name) VALUES (@i, @n, @norm, @n)",
            ("@i", id), ("@n", artist), ("@norm", artist.ToLowerInvariant()));
        connection.Execute(
            "INSERT INTO recording(id, title, duration_ms, version) VALUES (@i, @t, @d, @v)",
            ("@i", id), ("@t", title), ("@d", duration), ("@v", version));
        connection.Execute("INSERT INTO recording_artist(recording_id, artist_id, position) VALUES (@r, @a, 0)", ("@r", id), ("@a", id));

        connection.Execute(
            "INSERT INTO track(id, recording_id, title_norm, added_at) VALUES (@i, @i, @n, 1)",
            ("@i", id), ("@n", title.ToLowerInvariant()));
        if (path is null && sourceId is null && url is null)
        {
            return;
        }

        connection.Execute(
            "INSERT INTO file(id, path, size, mtime, container, codec, duration_ms, tags_read_at) VALUES (@i, @p, 1, 1, 'mp3', 'mp3', @d, 1)",
            ("@i", id), ("@p", path ?? "/music/" + id + ".mp3"), ("@d", duration));
        connection.Execute("INSERT INTO track_file(track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", id), ("@f", id));
        if (sourceId is not null || url is not null)
        {
            connection.Execute(
                "INSERT INTO provenance(file_id, source, source_id, url, fetched_at) VALUES (@f, 'download', @s, @u, 1)",
                ("@f", id), ("@s", sourceId), ("@u", url));
        }
    }

    public string File(string name, string text)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    public string Bytes(string name, byte[] data)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllBytes(path, data);
        return path;
    }

    public async ValueTask DisposeAsync()
    {
        await Writer.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, true);
        }
    }
}

public sealed class HistoryMigrationTests
{
    [Test]
    public void HistoryImportsFollowOutboundCancellation()
    {
        var migrations = MigrationRunner.LoadEmbedded();
        Assert.That(migrations.Single(m => m.Version == 19).Name, Is.EqualTo("outbound_cancellation"));
        Assert.That(migrations.Single(m => m.Version == 20).Name, Is.EqualTo("history_imports"));
    }

    [Test]
    public async Task Schema15_GainsHistoryTables_AndKeepsWhatWasAlreadyThere()
    {
        var root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "history-import", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.db"));
        var writer = new LibraryDbWriter(database, new TestLog().For<LibraryDbWriter>());
        try
        {
            var upTo15 = MigrationRunner.LoadEmbedded().Where(migration => migration.Version <= 15).ToList();
            await writer.MigrateAsync(new MigrationRunner(upTo15));
            Assert.That(database.Read(connection => MigrationRunner.GetVersion(connection)), Is.EqualTo(15));
            await writer.ExecuteAsync(connection =>
            {
                HistoryLibrary.Seed(connection, 1, "Kept", "Song");
                connection.Execute("INSERT INTO playlist(name, name_norm, kind, created_at, modified_at) VALUES ('Keep', 'keep', 'manual', 1, 1)");
                connection.Execute("INSERT INTO playlist_item(playlist_id, pos, track_id, added_at) VALUES (1, 0, 1, 1)");
                connection.Execute("INSERT INTO feedback(target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', 1, 'like', 1, 'library')");
                connection.Execute(
                    """
                    INSERT INTO play_event(track_id, recording_id, session_id, started_at_utc, tz_offset_min, duration_ms, played_ms, max_pos_ms, surface_type, initiated_by, route, last_checkpoint_at_utc, counted)
                    VALUES (1, 1, 's', 1, 0, 0, 0, 0, 'album', 'user', 'speaker', 1, 1)
                    """);
            });

            await writer.MigrateAsync(new MigrationRunner());

            database.Read(connection =>
            {
                Assert.Multiple(() =>
                {
                    Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(new MigrationRunner().LatestVersion));
                    Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM playlist WHERE name = 'Keep'"), Is.EqualTo(1));
                    Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM playlist_item WHERE track_id = 1"), Is.EqualTo(1));
                    Assert.That(connection.Scalar<string>("SELECT surface FROM feedback WHERE kind = 'like'"), Is.EqualTo("library"));
                    Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM play_event"), Is.EqualTo(1));
                    Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM history_import"), Is.EqualTo(0));
                    Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM history_listen"), Is.EqualTo(0));
                    Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM external_item"), Is.EqualTo(0));
                    Assert.That(TableClasses.FindUnclassified(connection), Is.Empty);
                    Assert.That(TableClasses.Classify("history_import"), Is.EqualTo(TableClass.Private));
                    Assert.That(TableClasses.Classify("history_listen"), Is.EqualTo(TableClass.Private));
                    Assert.That(TableClasses.Classify("history_choice"), Is.EqualTo(TableClass.Private));
                    Assert.That(TableClasses.Classify("external_item"), Is.EqualTo(TableClass.Open));
                    Assert.That(TableClasses.Classify("playlist"), Is.EqualTo(TableClass.Open));
                    Assert.That(TableClasses.Classify("feedback"), Is.EqualTo(TableClass.Open));
                    Assert.That(TableClasses.Classify("play_event"), Is.EqualTo(TableClass.Private));
                });
                return 0;
            });
        }
        finally
        {
            await writer.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }
}

public sealed class HistoryParseTests
{
    [Test]
    public async Task Spotify_ReadsPlaylistsLibraryAndHistory_AndDropsTheAddress()
    {
        await using var library = await HistoryLibrary.Create();
        var playlist = """
            {"playlists":[{"name":"Morning","items":[
              {"track":{"trackName":"Song","artistName":"Kept","albumName":"Album"}},
              {"track":null},
              {"episode":{"name":"A podcast"}}
            ]}]}
            """;
        var loved = """{"tracks":[{"artist":"Kept","album":"Album","track":"Loved"}],"albums":[{"name":"Not expanded"}]}""";
        var history = """
            [{"endTime":"2024-01-02 03:04","artistName":"Kept","trackName":"Song","msPlayed":180000,"ip_addr":"203.0.113.8","conn_country":"ZZ"}]
            """;
        var extended = """
            [
              {"ts":"2024-02-02T03:04:05Z","ms_played":180000,"master_metadata_track_name":"Song","master_metadata_album_artist_name":"Kept","master_metadata_album_album_name":"Album","reason_end":"trackdone","skipped":false,"ip_addr":"203.0.113.8","conn_country":"ZZ"},
              {"ts":"2024-02-02T04:00:00Z","ms_played":1000,"master_metadata_track_name":"Song","master_metadata_album_artist_name":"Kept","skipped":true,"episode_name":null,"ip_addr":"203.0.113.8"},
              {"ts":"2024-02-02T05:00:00Z","ms_played":60000,"episode_name":"Show","episode_show_name":"Pod","ip_addr":"203.0.113.8"}
            ]
            """;
        var zip = library.Bytes("spotify.zip", ZipBuilder.Create(
            ("Playlist1.json", Encoding.UTF8.GetBytes(playlist)),
            ("YourLibrary.json", Encoding.UTF8.GetBytes(loved)),
            ("StreamingHistory_music_0.json", Encoding.UTF8.GetBytes(history))));
        var parsed = await library.Service.ReadAsync(zip, null, null, CancellationToken.None);
        var extendedPath = library.File("Streaming_History_Audio_0.json", extended);
        var extendedParsed = await library.Service.ReadAsync(extendedPath, null, null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(parsed.Problem, Is.EqualTo(ExportProblem.None));
            Assert.That(parsed.Kind, Is.EqualTo(ExportKind.Spotify));
            Assert.That(parsed.Playlists.Single().Name, Is.EqualTo("Morning"));
            Assert.That(parsed.Playlists.Single().Tracks, Has.Count.EqualTo(1));
            Assert.That(parsed.Loved.Single().Title, Is.EqualTo("Loved"));
            Assert.That(parsed.Listens, Has.Count.EqualTo(1));
            Assert.That(parsed.Keeps("203.0.113.8"), Is.False);
            Assert.That(parsed.Keeps("ZZ"), Is.False);
            Assert.That(extendedParsed.Kind, Is.EqualTo(ExportKind.SpotifyExtended));
            Assert.That(extendedParsed.Listens, Has.Count.EqualTo(2));
            Assert.That(extendedParsed.Listens.Count(listen => listen.CountsAsFull), Is.EqualTo(1));
            Assert.That(extendedParsed.Keeps("203.0.113.8"), Is.False);
            Assert.That(extendedParsed.Keeps("ZZ"), Is.False);
        });
    }

    [Test]
    public async Task Zip_RefusesUnsafePathsBombsAndUnknownArchives()
    {
        await using var library = await HistoryLibrary.Create();
        var spotify = library.Bytes("ok.zip", ZipBuilder.Create(("StreamingHistory_music_0.json", Encoding.UTF8.GetBytes("""[{"endTime":"2024-01-02 03:04","artistName":"A","trackName":"T","msPlayed":1}]"""))));
        var extended = library.Bytes("ext.zip", ZipBuilder.Create(("Streaming_History_Audio_0.json", Encoding.UTF8.GetBytes("""[{"ts":"2024-01-02T00:00:00Z","ms_played":1,"master_metadata_track_name":"T","master_metadata_album_artist_name":"A"}]"""))));
        var takeout = library.Bytes("takeout.zip", ZipBuilder.Create(("Takeout/YouTube and YouTube Music/history/watch-history.json", Encoding.UTF8.GetBytes("""[{"header":"YouTube Music","title":"Watched Song","titleUrl":"https://music.youtube.com/watch?v=abcdefghijk","time":"2024-01-02T00:00:00Z","subtitles":[{"name":"Artist - Topic"}]}]"""))));
        var unknown = library.Bytes("notes.zip", ZipBuilder.Create(("notes.txt", Encoding.UTF8.GetBytes("hello"))));
        var unsafePath = library.Bytes("unsafe.zip", ZipBuilder.Create(("../secret.json", Encoding.UTF8.GetBytes("{}"))));
        var bomb = library.Bytes("bomb.zip", ZipBuilder.Create(CompressionLevel.Optimal, ("StreamingHistory_music_0.json", new byte[200 * 1024])));

        Assert.Multiple(() =>
        {
            Assert.That(Read(spotify).Listens, Has.Count.EqualTo(1));
            Assert.That(Read(extended).Kind, Is.EqualTo(ExportKind.SpotifyExtended));
            Assert.That(Read(takeout).Listens.Single().Artist, Is.EqualTo("Artist"));
            Assert.That(Read(takeout).Listens.Single().Title, Is.EqualTo("Song"));
            Assert.That(Read(unknown).Problem, Is.EqualTo(ExportProblem.Unrecognized));
            Assert.That(Read(unsafePath).Problem, Is.EqualTo(ExportProblem.Unsafe));
            Assert.That(Read(bomb).Problem, Is.EqualTo(ExportProblem.Unsafe));
        });

        ParsedExport Read(string path) => library.Service.ReadAsync(path, null, null, CancellationToken.None).GetAwaiter().GetResult();
    }

    [Test]
    public async Task Takeout_ReadsPlaylistCsvAndJson_AndLeavesHtmlUnread()
    {
        await using var library = await HistoryLibrary.Create();
        var history = """
            [
              {"header":"YouTube Music","title":"Watched Song","titleUrl":"https://www.youtube.com/watch?v=abcdefghijk","time":"2024-01-02T03:04:05Z","subtitles":[{"name":"Artist - Topic"}]},
              {"header":"YouTube","title":"Watched Something Else","titleUrl":"https://www.youtube.com/watch?v=zzzzzzzzzzz","time":"2024-01-02T03:04:05Z"}
            ]
            """;
        var csv = "ID видео,Время добавления\nabcdefghijk,2024-01-02\n";
        var zip = library.Bytes("takeout.zip", ZipBuilder.Create(
            ("Takeout/YouTube and YouTube Music/playlists/Morning-videos.csv", Encoding.UTF8.GetBytes(csv)),
            ("Takeout/YouTube and YouTube Music/history/watch-history.json", Encoding.UTF8.GetBytes(history)),
            ("Takeout/YouTube and YouTube Music/history/watch-history.html", Encoding.UTF8.GetBytes("<html>watched</html>"))));
        var parsed = await library.Service.ReadAsync(zip, null, null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(parsed.Kind, Is.EqualTo(ExportKind.YouTubeMusic));
            Assert.That(parsed.HtmlHistory, Is.True);
            Assert.That(parsed.Listens, Has.Count.EqualTo(1));
            Assert.That(parsed.Listens[0].VideoId, Is.EqualTo("abcdefghijk"));
            Assert.That(parsed.Playlists.Single().Name, Is.EqualTo("Morning"));
            Assert.That(parsed.Playlists.Single().Tracks.Single().Title, Is.EqualTo("Song"));
            Assert.That(parsed.Playlists.Single().Tracks.Single().Artist, Is.EqualTo("Artist"));
        });
    }

    [Test]
    public async Task Lists_ReadTextCsvAndM3u_IncludingCp1251()
    {
        await using var library = await HistoryLibrary.Create();
        var text = library.File("list.txt", "Kept — Song\n\nno dash here\nOther - Title\n");
        var csv = library.File("list.csv", "исполнитель;название;альбом\nKept;Song;Album\n");
        var tabs = library.File("tabs.csv", "artist\ttitle\tdate\nKept\tSong\t2024-03-01\n");
        var odd = library.File("odd.csv", "col_a,col_b\nKept,Song\n");
        var m3u = library.File("radio.m3u8", "\uFEFF#EXTM3U\n#EXTINF:180,Kept - Song\nKept/Song.mp3\n# a comment\n");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var legacy = library.Bytes("legacy.m3u", Encoding.GetEncoding(1251).GetBytes("#EXTINF:200,Пётр - Песня\nПётр/Песня.mp3\n"));
        var legacyCsv = library.Bytes("legacy.csv", Encoding.GetEncoding(1251).GetBytes("исполнитель,название,альбом\nПётр,Песня,Альбом\n"));

        var textParsed = await library.Service.ReadAsync(text, null, null, CancellationToken.None);
        var csvParsed = await library.Service.ReadAsync(csv, null, null, CancellationToken.None);
        var dated = await library.Service.ReadAsync(tabs, null, null, CancellationToken.None);
        var choice = await library.Service.ReadAsync(odd, null, null, CancellationToken.None);
        var chosen = await library.Service.ReadAsync(odd, new CsvColumnChoice(0, 1, null, null), null, CancellationToken.None);
        var playlist = await library.Service.ReadAsync(m3u, null, null, CancellationToken.None);
        var cyrillic = await library.Service.ReadAsync(legacy, null, null, CancellationToken.None);
        var cyrillicCsv = await library.Service.ReadAsync(legacyCsv, null, null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(textParsed.Playlists.Single().Tracks, Has.Count.EqualTo(2));
            Assert.That(textParsed.UnrecognizedLines, Is.EqualTo(1));
            Assert.That(csvParsed.Playlists.Single().Tracks.Single().Album, Is.EqualTo("Album"));
            Assert.That(dated.Listens, Has.Count.EqualTo(1));
            Assert.That(dated.Playlists, Is.Empty);
            Assert.That(choice.NeedsColumnChoice, Is.True);
            Assert.That(choice.SampleRows, Is.Not.Empty);
            Assert.That(chosen.Playlists.Single().Tracks.Single().Title, Is.EqualTo("Song"));
            Assert.That(playlist.Playlists.Single().Tracks.Single().Path, Is.EqualTo("Kept/Song.mp3"));
            Assert.That(playlist.Playlists.Single().Tracks.Single().DurationMs, Is.EqualTo(180_000));
            Assert.That(cyrillic.Playlists.Single().Tracks.Single().Artist, Is.EqualTo("Пётр"));
            Assert.That(cyrillic.Playlists.Single().Tracks.Single().Title, Is.EqualTo("Песня"));
            Assert.That(cyrillicCsv.NeedsColumnChoice, Is.False);
            Assert.That(cyrillicCsv.Playlists.Single().Tracks.Single().Artist, Is.EqualTo("Пётр"));
            Assert.That(cyrillicCsv.Playlists.Single().Tracks.Single().Title, Is.EqualTo("Песня"));
            Assert.That(cyrillicCsv.Playlists.Single().Tracks.Single().Album, Is.EqualTo("Альбом"));
        });
    }

    [Test]
    public async Task LargeListenFile_DoesNotReportEveryRow()
    {
        await using var library = await HistoryLibrary.Create();
        var builder = new StringBuilder();
        builder.Append('[');
        for (var i = 0; i < 5_000; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append("{\"endTime\":\"2010-01-01 00:00\",\"artistName\":\"A\",\"trackName\":\"T\",\"msPlayed\":1}");
        }

        builder.Append(']');
        var path = library.File("many.json", builder.ToString());
        var reports = 0;
        var progress = new Progress<ParseProgress>(_ => reports++);
        var parsed = await library.Service.ReadAsync(path, null, progress, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(parsed.Listens, Has.Count.EqualTo(5_000));
            Assert.That(reports, Is.GreaterThan(0));
            Assert.That(reports, Is.LessThan(20));
        });
    }
}

public sealed class HistoryMatchTests
{
    [Test]
    public async Task Pairs_AreUnique_AndUseTranslitAliasesDurationVersionAndProvenance()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Ляпис Трубецкой", "Капитал");
        await library.SeedAsync(2, "Alpha", "Same", duration: 180_000);
        await library.SeedAsync(3, "Alpha", "Same", duration: 180_000);
        await library.SeedAsync(4, "Band", "Plain", version: "live");
        await library.SeedAsync(5, "Video Artist", "Other", sourceId: "YouTube:abcdefghijk", url: "https://music.youtube.com/watch?v=abcdefghijk");
        await library.SeedAsync(6, "Path Artist", "On Disk", path: "/music/Kept/Song.mp3");
        await library.SeedAsync(7, "Kept", "Song", alias: "The Alias");
        var export = new ParsedExport(ExportKind.Spotify, ExportProblem.None)
        {
            Playlists =
            [
                new ExportPlaylist("One", [
                    new ExportTrack("Lyapis Trubetskoy", "Капитал", null, null, null, null),
                    new ExportTrack("Lyapis Trubetskoy", "Капитал", null, null, null, null),
                    new ExportTrack("Alpha", "Same", null, 180_000, null, null),
                    new ExportTrack("Band", "Plain", null, null, null, null),
                    new ExportTrack("", "", null, null, "abcdefghijk", null),
                    new ExportTrack("", "", null, null, null, "Kept/Song.mp3"),
                    new ExportTrack("The Alias", "Song", null, null, null, null),
                ]),
            ],
            Listens =
            [
                new ExportListen("Lyapis Trubetskoy", "Капитал", null, DateTimeOffset.UnixEpoch, null, null, null, null, null, true),
            ],
        };
        var plan = await library.Service.PlanAsync(export);

        PlannedPair Pair(string artist, string title, string? video = null) =>
            plan.Pairs.Single(pair => pair.Key == HistoryMatcher.Key(artist, title, video));

        Assert.Multiple(() =>
        {
            Assert.That(plan.Pairs, Has.Count.EqualTo(6));
            Assert.That(Pair("Lyapis Trubetskoy", "Капитал").Band, Is.EqualTo(MatchBand.Found));
            Assert.That(Pair("Lyapis Trubetskoy", "Капитал").TrackId, Is.EqualTo(1));
            Assert.That(Pair("Alpha", "Same").Band, Is.EqualTo(MatchBand.Review));
            Assert.That(Pair("Band", "Plain").Band, Is.Not.EqualTo(MatchBand.Found));
            Assert.That(Pair("", "", "abcdefghijk").Band, Is.EqualTo(MatchBand.Found));
            Assert.That(Pair("", "", "abcdefghijk").TrackId, Is.EqualTo(5));
            Assert.That(plan.Pairs.Single(pair => pair.TrackId == 6).Band, Is.EqualTo(MatchBand.Found));
            Assert.That(Pair("The Alias", "Song").Band, Is.EqualTo(MatchBand.Found));
            Assert.That(Pair("The Alias", "Song").TrackId, Is.EqualTo(7));
        });
    }

    [Test]
    public async Task Duration_PrefersTheCandidateWhoseLengthAgrees()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Alpha", "Same", duration: 180_000);
        await library.SeedAsync(2, "Alpha", "Same", duration: 30_000);
        var export = new ParsedExport(ExportKind.Text, ExportProblem.None)
        {
            Playlists = [new ExportPlaylist("L", [new ExportTrack("Alpha", "Same", null, 180_000, null, null)])],
        };
        var plan = await library.Service.PlanAsync(export);

        Assert.Multiple(() =>
        {
            Assert.That(plan.Pairs.Single().Band, Is.EqualTo(MatchBand.Found));
            Assert.That(plan.Pairs.Single().TrackId, Is.EqualTo(1));
            Assert.That(RecordingMatcher.AcceptThreshold, Is.EqualTo(0.85));
            Assert.That(HistoryMatcher.ReviewThreshold, Is.EqualTo(0.70));
        });
    }
}

public sealed class HistoryApplyTests
{
    [TestCase("list.csv", "artist,title,duration\nAlpha,Signal,3:00\nNobody,Lost,120\n")]
    [TestCase("list.m3u", "#EXTM3U\n#EXTINF:180,Alpha - Signal\nother.mp3\n#EXTINF:120,Nobody - Lost\nlost.mp3\n")]
    public async Task MissingAndRejectedWishesKeepExportedDurations(string name, string contents)
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Alpha", "Signal", duration: 30_000);
        var plan = await library.Service.PlanAsync(await library.Service.ReadAsync(library.File(name, contents), null, null, default));
        var rejected = plan.Pairs.Single(p => p.Title == "Signal");
        Assert.That(rejected.Band, Is.EqualTo(MatchBand.Review));
        rejected.Answer = false;
        var applied = await library.Service.ApplyAsync(plan, ImportSwitches.Default);
        var wishes = await library.Wishlist.ListAsync(applied.Id);
        Assert.That(wishes.Single(w => w.Title == "Lost").DurationMs, Is.EqualTo(120_000));
        Assert.That(wishes.Single(w => w.Title == "Signal").DurationMs, Is.EqualTo(180_000));
    }

    [Test]
    public async Task Apply_WritesPlaylistsHeartsHistoryAndWishlist_AndRollsBackWhenCutOff()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        await library.Writer.ExecuteAsync(connection =>
        {
            connection.Execute("INSERT INTO playlist(name, name_norm, kind, created_at, modified_at) VALUES ('Morning', 'morning', 'manual', 1, 1)");
            connection.Execute("INSERT INTO feedback(target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', 1, 'like', 1, 'library')");
        });
        var path = library.File("export.json", """
            {"playlists":[{"name":"Morning","items":[
              {"track":{"trackName":"Song","artistName":"Kept","albumName":"Album"}},
              {"track":{"trackName":"Missing","artistName":"Nobody","albumName":"No"}}
            ]}],
            "tracks":[{"artist":"Kept","track":"Song"}]}
            """);
        var history = library.File("history.json", """
            [
              {"endTime":"2024-01-02 03:04","artistName":"Kept","trackName":"Song","msPlayed":180000},
              {"endTime":"2024-01-03 03:04","artistName":"Nobody","trackName":"Missing","msPlayed":1000},
              {"endTime":"2024-01-04 03:04","artistName":"Nobody","trackName":"Missing","msPlayed":1000},
              {"endTime":"2024-01-05 03:04","artistName":"Nobody","trackName":"Missing","msPlayed":1000},
              {"endTime":"2024-01-06 03:04","artistName":"Rare","trackName":"Twice","msPlayed":1000},
              {"endTime":"2024-01-07 03:04","artistName":"Rare","trackName":"Twice","msPlayed":1000}
            ]
            """);
        var export = await library.Service.ReadAsync(path, null, null, CancellationToken.None);
        var plan = await library.Service.PlanAsync(export);
        var applied = await library.Service.ApplyAsync(plan, ImportSwitches.Default);
        var listens = await library.Service.ReadAsync(history, null, null, CancellationToken.None);
        await library.Service.ApplyAsync(await library.Service.PlanAsync(listens), ImportSwitches.Default);

        library.Database.Read(connection =>
        {
            Assert.Multiple(() =>
            {
                Assert.That(applied.Interrupted, Is.False);
                Assert.That(connection.Scalar<string>("SELECT name FROM playlist WHERE import_origin = 'spotify'"), Is.EqualTo("Morning (2)"));
                Assert.That(connection.Scalar<string>("SELECT origin_label FROM playlist WHERE import_origin = 'spotify'"), Is.EqualTo("Из Spotify"));
                Assert.That(connection.Scalar<string>("SELECT kind FROM playlist WHERE import_origin = 'spotify'"), Is.EqualTo("imported"));
                Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM playlist_item WHERE track_id = 1"), Is.EqualTo(1));
                Assert.That(connection.Scalar<string>("SELECT title FROM playlist_item WHERE track_id IS NULL"), Is.EqualTo("Missing"));
                Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM feedback WHERE history_import_id IS NOT NULL"), Is.EqualTo(0));
                Assert.That(connection.Scalar<string>("SELECT surface FROM feedback"), Is.EqualTo("library"));
                Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM play_event WHERE surface_type = 'import' AND counted = 0"), Is.EqualTo(1));
                Assert.That(connection.Scalar<double>("SELECT import_weight FROM play_event WHERE surface_type = 'import'"), Is.EqualTo(1));
                Assert.That(connection.Scalar<string>("SELECT route FROM play_event WHERE surface_type = 'import'"), Is.EqualTo("unknown"));
                Assert.That(connection.Scalar<string>("SELECT phase FROM history_import WHERE id = @id", ("@id", applied.Id)), Is.EqualTo("done"));
                Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM listen_stats"), Is.EqualTo(0));
                Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM external_item WHERE title = 'Missing'"), Is.EqualTo(1));
                Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM external_item WHERE title = 'Twice'"), Is.EqualTo(0));
            });
            return 0;
        });

        var grey = library.Database.Read(connection =>
        {
            var id = connection.Scalar<long>("SELECT id FROM playlist WHERE import_origin = 'spotify'");
            var query = new ListQuery(new ListSpec(Section.Tracks, new ListState(ListSort.Position), Playlist: id));
            return connection.Query("SELECT title, status" + query.From, reader => (reader.GetString(0), reader.GetString(1)), query.Parameters);
        });
        Assert.That(grey, Does.Contain(("Missing", "not_in_library")));
        var listed = library.Database.Read(connection =>
        {
            var query = new ListQuery(new ListSpec(Section.Playlists, new ListState(ListSort.Name)));
            return connection.Scalar<long>("SELECT tracks" + query.From + " WHERE title = 'Morning (2)'", query.Parameters);
        });
        Assert.That(listed, Is.EqualTo(2));

        library.Service.FaultDuringApply = _ => throw new InvalidOperationException("cut");
        var again = library.File("again.json", """
            {"playlists":[{"name":"Other","items":[{"track":{"trackName":"Song","artistName":"Kept"}}]}]}
            """);
        var cut = await library.Service.ApplyAsync(await library.Service.PlanAsync(await library.Service.ReadAsync(again, null, null, CancellationToken.None)), ImportSwitches.Default);
        Assert.Multiple(() =>
        {
            Assert.That(cut.Interrupted, Is.True);
            Assert.That(library.Database.Read(connection => connection.Scalar<string>("SELECT state FROM history_import WHERE id = @id", ("@id", cut.Id))), Is.EqualTo("interrupted"));
            Assert.That(library.Database.Read(connection => connection.Scalar<long>("SELECT COUNT(*) FROM playlist WHERE name = 'Other'")), Is.EqualTo(0));
        });
        library.Service.FaultDuringApply = null;
        await library.Writer.ExecuteAsync(connection => connection.Execute("UPDATE history_import SET state = 'running' WHERE id = @id", ("@id", cut.Id)));
        await library.NewSession().RecoverInterruptedAsync();
        Assert.That(await library.Service.HasInterruptedAsync(), Is.True);
    }

    [Test]
    public async Task Reimport_AddsOnlyNewListens_AndDeleteRemovesTheImport()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var first = library.File("h1.json", """[{"endTime":"2024-01-02 03:04","artistName":"Kept","trackName":"Song","msPlayed":180000}]""");
        var parsed = await library.Service.ReadAsync(first, null, null, CancellationToken.None);
        var applied = await library.Service.ApplyAsync(await library.Service.PlanAsync(parsed), ImportSwitches.Default);
        var secondPlan = await library.Service.PlanAsync(await library.Service.ReadAsync(first, null, null, CancellationToken.None));
        var second = await library.Service.ApplyAsync(secondPlan, ImportSwitches.Default);
        var newer = library.File("h2.json", """
            [
              {"endTime":"2024-01-02 03:04","artistName":"Kept","trackName":"Song","msPlayed":180000},
              {"endTime":"2024-06-01 00:00","artistName":"Kept","trackName":"Song","msPlayed":180000}
            ]
            """);
        await library.Service.ApplyAsync(await library.Service.PlanAsync(await library.Service.ReadAsync(newer, null, null, CancellationToken.None)), ImportSwitches.Default);

        Assert.Multiple(() =>
        {
            Assert.That(secondPlan.FileAlreadyImported, Is.True);
            Assert.That(second.Already, Is.True);
            Assert.That(library.Database.Read(connection => connection.Scalar<long>("SELECT COUNT(*) FROM play_event WHERE surface_type = 'import'")), Is.EqualTo(2));
            Assert.That(library.Network.Creations, Is.EqualTo(0));
        });

        await library.Service.DeleteAsync(applied.Id);
        Assert.Multiple(() =>
        {
            Assert.That(library.Database.Read(connection => connection.Scalar<long>("SELECT COUNT(*) FROM play_event WHERE history_import_id = @id", ("@id", applied.Id))), Is.EqualTo(0));
            Assert.That(library.Database.Read(connection => connection.Scalar<long>("SELECT COUNT(*) FROM history_import WHERE id = @id", ("@id", applied.Id))), Is.EqualTo(0));
            Assert.That(library.Database.Read(connection => connection.Scalar<long>("SELECT COUNT(*) FROM track WHERE id = 1")), Is.EqualTo(1));
            Assert.That(library.Database.Read(connection => connection.Scalar<long>("SELECT COUNT(*) FROM play_event WHERE surface_type = 'import'")), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Import_LeavesWishesReadyForExplicitSearch_AndNeverCreatesAClient()
    {
        await using var library = await HistoryLibrary.Create();
        var path = library.File("missing.json", """
            {"playlists":[{"name":"Gaps","items":[{"track":{"trackName":"Gone","artistName":"Nobody"}}]}]}
            """);
        var plan = await library.Service.PlanAsync(await library.Service.ReadAsync(path, null, null, CancellationToken.None));
        var applied = await library.Service.ApplyAsync(plan, ImportSwitches.Default);
        var wish = (await library.Wishlist.ListAsync(applied.Id)).Single();

        Assert.Multiple(() =>
        {
            Assert.That(library.Network.Creations, Is.EqualTo(0));
            Assert.That(library.Service.NetworkCreations, Is.EqualTo(0));
            Assert.That(wish.SearchState, Is.EqualTo(WishlistSearchState.New));
            Assert.That(wish.ImportLabels, Is.EqualTo("Импорт из Spotify"));
        });
        var text = Encoding.UTF8.GetString(await library.Writer.ExecuteAsync(_ => System.IO.File.ReadAllBytes(library.Database.Path)));
        Assert.That(text, Does.Not.Contain("203.0.113.8"));
    }

    [Test]
    public async Task AddressFromTheExport_IsNotInTheDatabase()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var path = library.File("addr.json", """[{"ts":"2024-01-02T03:04:05Z","ms_played":180000,"master_metadata_track_name":"Song","master_metadata_album_artist_name":"Kept","ip_addr":"203.0.113.8","conn_country":"ZZ"}]""");
        var parsed = await library.Service.ReadAsync(path, null, null, CancellationToken.None);
        Assert.That(parsed.Keeps("203.0.113.8"), Is.False);
        await library.Service.ApplyAsync(await library.Service.PlanAsync(parsed), ImportSwitches.Default);
        var stored = Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(library.Database.Path));
        var wal = library.Database.Path + "-wal";
        if (System.IO.File.Exists(wal))
        {
            stored += Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(wal));
        }
        Assert.That(stored, Does.Not.Contain("203.0.113.8"));
        Assert.That(stored, Does.Not.Contain("conn_country"));
    }

    [Test]
    public async Task ExactCollectionRows_AreFoundWithoutAQuestion()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Тестовый Исполнитель", "Утро 1", duration: 180_000, path: "/music/утро/1.mp3");
        await library.SeedAsync(2, "Тестовый Исполнитель", "Утро 2", duration: 181_000, path: "/music/утро/2.mp3");
        await library.SeedAsync(3, "Тестовый Исполнитель", "Утро 3", duration: 182_000, path: "/music/утро/3.mp3");
        await library.SeedAsync(8, "Тестовый Исполнитель", "Утро 8", duration: 180_000, path: "/music/утро/8.mp3");
        await library.SeedAsync(9, "Тестовый Исполнитель", "Утро 9", duration: 180_000, path: "/music/утро/9.mp3");
        await library.Writer.ExecuteAsync(connection =>
        {
            connection.Execute("INSERT INTO release(id, title, title_norm, album_artist_id, created_at) VALUES (1, 'Утро', 'утро', 1, 1)");
            connection.Execute("INSERT INTO release(id, title, title_norm, album_artist_id, created_at) VALUES (2, 'Другое', 'другое', 1, 1)");
            connection.Execute("UPDATE track SET release_id = 1 WHERE id IN (1, 2, 3, 8)");
            connection.Execute("UPDATE track SET release_id = 2 WHERE id = 9");
        });
        var path = library.File("morning.json", """
            {"playlists":[{"name":"Утренний","items":[
              {"track":{"trackName":"Утро 1","artistName":"Тестовый Исполнитель","albumName":"Утро"}},
              {"track":{"trackName":"Утро 2","artistName":"Тестовый Исполнитель","albumName":"Утро"}},
              {"track":{"trackName":"Утро 3","artistName":"Тестовый Исполнитель","albumName":"Утро"}},
              {"track":{"trackName":"Утро 9","artistName":"Тестовый Исполнитель","albumName":"Утро"}}
            ]}]}
            """);
        var plan = await library.Service.PlanAsync(await library.Service.ReadAsync(path, null, null, CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(plan.Pairs.Single(pair => pair.Title == "Утро 1").Band, Is.EqualTo(MatchBand.Found));
            Assert.That(plan.Pairs.Single(pair => pair.Title == "Утро 1").TrackId, Is.EqualTo(1));
            Assert.That(plan.Pairs.Single(pair => pair.Title == "Утро 2").TrackId, Is.EqualTo(2));
            Assert.That(plan.Pairs.Single(pair => pair.Title == "Утро 3").TrackId, Is.EqualTo(3));
            Assert.That(plan.Pairs.Single(pair => pair.Title == "Утро 9").Band, Is.EqualTo(MatchBand.Review));
            Assert.That(plan.Pairs.Single(pair => pair.Title == "Утро 9").CollectionAlbum, Is.EqualTo("Утро").Or.EqualTo("Другое"));
        });
    }

    [Test]
    public async Task RememberedAnswer_IsNotAskedAgain()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000, path: "/music/a.mp3");
        await library.SeedAsync(2, "Kept", "Song", duration: 180_000, path: "/music/b.mp3");
        var first = library.File("ask.json", """[{"endTime":"2024-01-02 03:04","artistName":"Kept","trackName":"Song","msPlayed":180000}]""");
        var plan = await library.Service.PlanAsync(await library.Service.ReadAsync(first, null, null, CancellationToken.None));
        var asked = plan.Pairs.Single();
        Assert.That(asked.Band, Is.EqualTo(MatchBand.Review));
        asked.Answer = true;
        await library.Service.ApplyAsync(plan, ImportSwitches.Default);

        var later = library.File("later.json", """[{"endTime":"2024-06-01 00:00","artistName":"Kept","trackName":"Song","msPlayed":180000}]""");
        var again = await library.Service.PlanAsync(await library.Service.ReadAsync(later, null, null, CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(again.Pairs.Single().Band, Is.EqualTo(MatchBand.Found));
            Assert.That(again.Pairs.Single().TrackId, Is.EqualTo(asked.TrackId));
            Assert.That(library.Database.Read(connection => connection.Scalar<long>("SELECT accepted FROM history_choice")), Is.EqualTo(1));
        });
    }
}
