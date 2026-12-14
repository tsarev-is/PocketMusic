using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Tests.Recommendations;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// The migration to the tracks outside the collection over a database of 0.6.0.
/// </summary>
public sealed class NetworkTrackStorageTests
{
    private const int Release060 = 52;
    private string _path = null!;

    [SetUp]
    public void SetUp() => _path = Path.Combine(Path.GetTempPath(), "pm-network-" + Guid.NewGuid().ToString("N") + ".db");

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    [Test]
    public async Task ADatabaseOf060KeepsItsQueueEditionsJournalAndReactions()
    {
        await using var connection = Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= Release060)).ApplyAsync(connection, default);
        Fill(connection);
        var before = Snapshot(connection);

        await new MigrationRunner().ApplyAsync(connection, default);

        Assert.That(Snapshot(connection), Is.EqualTo(before));
        Assert.That(connection.Scalar<long>("SELECT count(*) FROM pragma_foreign_key_check"), Is.Zero);
        Assert.That(connection.Scalar<string>("PRAGMA integrity_check"), Is.EqualTo("ok"));
    }

    [Test]
    public async Task TheTriggersOfTheJournalAndTheReactionsStillWork()
    {
        await using var connection = Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= Release060)).ApplyAsync(connection, default);
        Fill(connection);
        string[] Triggers() => [.. connection.Query("SELECT name FROM sqlite_master WHERE type = 'trigger' ORDER BY name", r => r.GetString(0))];
        string[] Indexes() => [.. connection.Query("SELECT name FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%' ORDER BY name", r => r.GetString(0))];
        var (triggers, indexes) = (Triggers(), Indexes());

        await new MigrationRunner().ApplyAsync(connection, default);

        Assert.That(Triggers(), Is.SupersetOf(triggers));
        Assert.That(Indexes(), Is.SupersetOf(indexes));
        connection.Execute("DELETE FROM affinity_dirty; UPDATE play_event SET outcome = 'late_skip' WHERE id = 1");
        Assert.That(connection.Scalar<long>("SELECT recording_id FROM affinity_dirty"), Is.EqualTo(10));
    }

    [TestCase("INSERT INTO queue_entry (entry_id, seq, part, source_index) VALUES (9, 9, 'source', 0)")]
    [TestCase("INSERT INTO queue_entry (entry_id, seq, track_id, network_track_id, part, source_index) VALUES (9, 9, 1, 'YouTubeMusic:a', 'source', 0)")]
    [TestCase("INSERT INTO generated_issue_item (issue_id, pos) VALUES (1, 9)")]
    [TestCase("INSERT INTO generated_issue_item (issue_id, pos, track_id, network_track_id) VALUES (1, 9, 1, 'YouTubeMusic:a')")]
    [TestCase("INSERT INTO play_event (recording_id, session_id, started_at_utc, tz_offset_min, surface_type, initiated_by, route, last_checkpoint_at_utc) VALUES (1, 's', 1, 0, 'tracks', 'user', 'speaker', 1)")]
    public async Task ARowWithoutExactlyOneTrackIsRefused(string sql)
    {
        await using var connection = Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= Release060)).ApplyAsync(connection, default);
        Fill(connection);
        await new MigrationRunner().ApplyAsync(connection, default);

        Assert.That(() => connection.Execute(sql), Throws.TypeOf<SqliteException>().With.Message.Contains("CHECK"));
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={_path}");
        connection.Open();
        return connection;
    }

    private static void Fill(SqliteConnection connection) => connection.Execute(
        """
        INSERT INTO artist (id, name, name_norm, sort_name) VALUES (5, 'Кино', 'кино', 'Кино');
        INSERT INTO recording (id, title) VALUES (10, 'Песня');
        INSERT INTO recording_artist (recording_id, artist_id) VALUES (10, 5);
        INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (1, 10, 'песня', 1), (2, 10, 'песня', 1);
        INSERT INTO queue_entry (entry_id, seq, track_id, part, source_index, origin_surface_type, origin_surface_id, origin_initiated_by, origin_list_id, origin_list_row)
            VALUES (7, 0, 1, 'source', 0, 'album', '3', 'user', NULL, NULL), (8, 1, 2, 'autoplay', -1, 'autoplay', NULL, 'auto', 'radio:1', 4);
        INSERT INTO play_event (id, track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms, end_reason, surface_type,
            surface_id, initiated_by, route, last_checkpoint_at_utc, counted, outcome, list_id, list_row) VALUES
            (1, 1, 10, 's1', 1000, 180, 201000, 200000, 200000, 200000, 'completed', 'album', '3', 'user', 'bt_car', 201000, 1, 'finished', 'radio:1', 2),
            (2, 2, 10, 's1', 202000, 180, NULL, 200000, 5000, 5000, NULL, 'tracks', NULL, 'auto', 'speaker', 207000, 0, NULL, NULL, NULL);
        INSERT INTO generated_issue (id, generator, slot, issue_date, visible_from, visible_utc, state, created_at) VALUES (1, 'mix', 1, '2026-03-01', '2026-03-01T04:00', 0, 'ready', 0);
        INSERT INTO generated_issue_item (issue_id, pos, track_id, recording_id, reason_json) VALUES (1, 0, 1, 10, '{"k":1}');
        INSERT INTO taste_signal (id, action_id, kind, target_type, target_id, style_key, created_at_utc, surface, context_track_id)
            VALUES (1, 'a', 'less_like', 'recording', 10, NULL, 5, 'my_radio', 1), (2, 'a', 'less_like', 'style', 0, 'рок', 5, 'my_radio', 1);
        """);

    private static string[] Snapshot(SqliteConnection connection) =>
    [
        .. connection.Query("SELECT entry_id || '|' || seq || '|' || track_id || '|' || part || '|' || source_index || '|' || origin_surface_type || '|' || coalesce(origin_surface_id, '-') "
            + "|| '|' || origin_initiated_by || '|' || coalesce(origin_list_id, '-') || '|' || coalesce(origin_list_row, '-') FROM queue_entry ORDER BY seq", r => r.GetString(0)),
        .. connection.Query("SELECT id || '|' || track_id || '|' || recording_id || '|' || session_id || '|' || started_at_utc || '|' || tz_offset_min || '|' || coalesce(ended_at_utc, '-') || '|' "
            + "|| played_ms || '|' || coalesce(end_reason, '-') || '|' || surface_type || '|' || route || '|' || counted || '|' || coalesce(outcome, '-') || '|' || coalesce(list_row, '-') FROM play_event "
            + "ORDER BY id", r => r.GetString(0)),
        .. connection.Query("SELECT issue_id || '|' || pos || '|' || track_id || '|' || recording_id || '|' || reason_json FROM generated_issue_item ORDER BY issue_id, pos", r => r.GetString(0)),
        .. connection.Query("SELECT id || '|' || kind || '|' || target_type || '|' || target_id || '|' || coalesce(style_key, '-') || '|' || context_track_id FROM taste_signal ORDER BY id", r => r.GetString(0)),
    ];
}

/// <summary>
/// A downloaded track takes over everything the network track had.
/// </summary>
public sealed class NetworkTrackAdoptionTests
{
    [Test]
    public async Task TwoListensTheHeartAndTheRowOfAnEditionMoveToTheTrackOfTheLibraryInOneTransaction()
    {
        await using var rig = await EditionRig.CreateAsync();
        var network = await rig.Taste.NetworkTrackAsync("Песня", "Чужой", ["рок"], id: "abc");
        await rig.Taste.ListenAsync(network, ago: TimeSpan.FromDays(1));
        await rig.Taste.ListenAsync(network, ago: TimeSpan.FromDays(2));
        await rig.Taste.SkipAsync(network, ago: TimeSpan.FromDays(3));
        await rig.Taste.LikeAsync(network);
        await rig.Taste.Reactions.ReactAsync(network, Core.Recommendations.Control.TasteReaction.MoreLike, "my_radio");
        await rig.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO queue_entry (entry_id, seq, network_track_id, part, source_index) VALUES (7, 0, 'YouTubeMusic:abc', 'source', 0);
            INSERT INTO playlist (id, name, name_norm, kind, source, created_at, modified_at) VALUES (9, 'Микс 1', 'микс 1', 'generated', 'mix', 5, 5);
            INSERT INTO generated_issue (id, generator, slot, issue_date, visible_from, visible_utc, state, playlist_id, created_at) VALUES (1, 'mix', 1, '2026-03-01', '2026-03-01T04:00', 0, 'ready', 9, 5);
            INSERT INTO generated_issue_item (issue_id, pos, network_track_id, recording_id, network_json) VALUES (1, 3, 'YouTubeMusic:abc', @number, '{"Artist":"Чужой","Title":"Песня","DurationMs":200000}');
            """, ("@number", network)));
        Assert.That((await rig.Store.OpenAsync(1))!.Rows.Single().NetworkId, Is.EqualTo("YouTubeMusic:abc"));

        // The transaction is not finished: nothing of it is left.
        var track = await rig.Taste.TrackAsync("Песня", "Чужой");
        Assert.That(async () => await rig.Writer.ExecuteAsync<long>(c =>
        {
            NetworkTrackAdoption.Adopt(c, "YouTubeMusic:abc", track, 1);
            throw new InvalidOperationException("killed");
        }), Throws.InvalidOperationException);
        Assert.That(rig.Count("SELECT count(*) FROM play_event WHERE network_track_id = 'YouTubeMusic:abc'"), Is.EqualTo(3));

        var number = await rig.Writer.ExecuteAsync(c => NetworkTrackAdoption.Adopt(c, "YouTubeMusic:abc", track, 1));

        var recording = rig.Taste.Recording(track);
        Assert.That(number, Is.EqualTo(network));
        Assert.That(rig.Count("SELECT count(*) FROM play_event WHERE track_id = @t AND recording_id = @r AND network_track_id IS NULL", ("@t", track), ("@r", recording)), Is.EqualTo(3));
        Assert.That(rig.Count("SELECT play_count FROM listen_stats WHERE track_id = @t", ("@t", track)), Is.EqualTo(2));
        Assert.That(rig.Count("SELECT count(*) FROM feedback WHERE target_type = 'recording' AND kind = 'like' AND target_id = @r", ("@r", recording)), Is.EqualTo(1));
        Assert.That(rig.Count("SELECT count(*) FROM queue_entry WHERE track_id = @t AND network_track_id IS NULL", ("@t", track)), Is.EqualTo(1));
        Assert.That(rig.Count("SELECT count(*) FROM taste_signal WHERE target_type = 'artist' AND target_id = @a", ("@a", await rig.Taste.ArtistAsync("Чужой"))), Is.EqualTo(1));
        Assert.That(rig.Count("SELECT count(*) FROM feedback WHERE target_id < 0") + rig.Count("SELECT count(*) FROM taste_signal WHERE target_id < 0"), Is.Zero, "nothing is left of the number below zero");
        var row = (await rig.Store.OpenAsync(1))!.Rows.Single();
        Assert.That((row.TrackId, row.NetworkId, row.Position, row.Playable), Is.EqualTo(((long?)track, (string?)null, 3, true)), "a usual row in the same place");
        Assert.That(await rig.Writer.ExecuteAsync(c => NetworkTrackAdoption.Adopt(c, "YouTubeMusic:abc", track, 1)), Is.Null, "once");
    }

    [Test]
    public async Task NamesakesOfTheNetworkAreTwoArtists()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.NetworkTrackAsync("One", "Aria", id: "1", mbid: "A");
        var namesake = await rig.NetworkTrackAsync("Two", "Aria", id: "2", mbid: "B");
        await rig.Reactions.NeverAsync((await rig.Reactions.TargetsAsync(track))!.Artists.Single(), "menu", track);
        Assert.That(rig.Library.Count("SELECT count(*) FROM network_artist"), Is.EqualTo(2));
        Assert.That(rig.Library.Count("SELECT count(*) FROM network_artist WHERE never_at IS NOT NULL"), Is.EqualTo(1));
        Assert.That((await rig.Reactions.TargetsAsync(namesake))!.Artists.Single().Name, Is.EqualTo("Aria"));

        // The library gets the second one: what was said about the first does not go to it.
        var own = await rig.ArtistAsync("Aria", "B");
        await rig.TrackAsync("Three", "Aria");
        await rig.Library.Writer.ExecuteAsync(NetworkTrackTable.LinkArtists);
        Assert.That(rig.Library.Count("SELECT artist_id FROM network_artist WHERE mbid = 'B'"), Is.EqualTo(own));
        Assert.That(rig.Library.Count("SELECT count(*) FROM network_artist WHERE mbid = 'A' AND artist_id IS NULL"), Is.EqualTo(1));
        Assert.That(rig.Library.Count($"SELECT count(*) FROM feedback WHERE target_id = {own}"), Is.Zero);
    }

    [Test]
    public async Task ADownloadByAnotherArtistTakesNothingOver()
    {
        await using var rig = await TasteRig.CreateAsync();
        var network = await rig.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        await rig.Reactions.ReactAsync(network, Core.Recommendations.Control.TasteReaction.LessLike, "my_radio");
        var track = await rig.TrackAsync("Песня", "Другой, Чужой");
        await rig.TrackAsync("Своя", "Другой");
        await rig.Library.Writer.ExecuteAsync(c => NetworkTrackAdoption.Adopt(c, "YouTubeMusic:abc", track, 1));
        Assert.That(rig.Library.Count("SELECT artist_id FROM network_artist"), Is.EqualTo(rig.Library.Count("SELECT id FROM artist WHERE name = 'Чужой'")));
        Assert.That(rig.Library.Count("SELECT count(*) FROM taste_signal s JOIN artist a ON a.id = s.target_id WHERE s.target_type = 'artist' AND a.name = 'Другой'"), Is.Zero);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task NeverTakesATrackOutOfAnEditionThatIsOutAlready(bool artist)
    {
        await using var rig = await EditionRig.CreateAsync();
        var network = await rig.Taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        await rig.Taste.NetworkTrackAsync("Другая", "Другой", id: "other");
        await rig.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO generated_issue (id, generator, slot, issue_date, visible_from, visible_utc, state, created_at) VALUES (1, 'mix', 1, '2026-03-01', '2026-03-01T04:00', 0, 'ready', 5);
            INSERT INTO generated_issue_item (issue_id, pos, network_track_id, recording_id, network_json) VALUES
                (1, 0, 'YouTubeMusic:abc', -1, '{"Artist":"Чужой","Title":"Песня","DurationMs":1}'), (1, 1, 'YouTubeMusic:other', -2, '{"Artist":"Другой","Title":"Другая","DurationMs":1}');
            """));
        var catalogue = new Core.Playback.LibraryPlaybackCatalogue(rig.Taste.Library.Database, rig.Taste.Library.Storage, rig.Taste.Library.Scanner, new Core.Platform.LocalFileSystem());
        Assert.That(catalogue.GetTracks([network])[network].IsRefused, Is.False);

        var target = artist ? (await rig.Taste.Reactions.TargetsAsync(network))!.Artists.Single() : new(Core.Recommendations.Signals.FeedbackTargetType.Recording, network, "Песня");
        await rig.Taste.Reactions.NeverAsync(target, "mix", network);

        Assert.That((await rig.Store.OpenAsync(1))!.Rows.Select(r => r.Title), Is.EqualTo(new[] { "Другая" }));
        var tracks = catalogue.GetTracks([network, -2]);
        Assert.That((tracks[network].IsRefused, tracks[-2].IsRefused), Is.EqualTo((true, false)), "a queue that holds it passes it over");
    }

    [Test]
    public async Task NeverKeepsATrackOutOfThePoolForGood()
    {
        await using var rig = await TasteRig.CreateAsync();
        var network = await rig.NetworkTrackAsync("Песня", "Чужой", id: "abc");

        await rig.Reactions.NeverAsync(new(Core.Recommendations.Signals.FeedbackTargetType.Recording, network, "Песня"), "my_radio", network);
        Assert.That(rig.Library.Count("SELECT pooled FROM network_track"), Is.Zero);
        await rig.NetworkTrackAsync("Песня", "Чужой", id: "abc");

        Assert.That(rig.Library.Count("SELECT pooled FROM network_track"), Is.Zero, "the next search does not bring it back");
        Assert.That((await rig.Reactions.NeverListAsync()).Select(t => (t.Name, t.Artist)), Is.EqualTo(new[] { ("Песня", "Чужой") }), "the owner can take it back");
    }
}
