using System.Text.Json;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Core.Search;

namespace PocketMusic.Tests.Library;

/// <summary>
/// The owner says who an artist is: accounts and misspellings become one artist, stay one, and can be told apart again.
/// </summary>
public sealed class ArtistJoinTests
{
    private TempLibrary _lib = null!;
    private ArtistJoins _joins = null!;
    private int _files;

    [SetUp]
    public async Task Create()
    {
        _files = 0;
        _lib = await TempLibrary.CreateAsync();
        _joins = new ArtistJoins(_lib.Writer, _lib.Time);
    }

    [TearDown]
    public async Task Dispose() => await _lib.DisposeAsync();

    private async Task<long> Add(string artist, string? title = null, string? mbid = null, string? album = null, IReadOnlyList<CreditedArtist>? credited = null, string? file = null)
    {
        var n = ++_files;
        return (await _lib.IndexAsync(_lib.Lib(file ?? $"{n}.mp3"), new TagSnapshot
        {
            Artists = [artist], Title = title ?? $"Song {n}", ArtistMbid = mbid, Album = album, CreditedArtists = credited ?? [],
        })).TrackId!.Value;
    }

    private Task FromSoundCloud(long track, string account) => _lib.Writer.ExecuteAsync(c => c.Execute(
        """
        INSERT INTO provenance (file_id, source, source_id, fetched_at, verification_json)
            SELECT file_id, 'download', 'SoundCloud:' || @t, 1, json_object('account', @account) FROM track_file WHERE track_id = @t
        """, ("@t", track), ("@account", account)));

    private long Id(string name) => _lib.Read(c => c.Scalar<long>("SELECT id FROM artist WHERE name = @n", ("@n", name)));

    private async Task<Dictionary<string, int>> Artists() =>
        (await new LibraryCatalogue(_lib.Database).List(new(Section.Artists, new(ListSort.Name))).GetPageAsync(0)).ToDictionary(row => row.Title, row => row.Tracks);

    private async Task<string> Shown(long track) =>
        (await new LibraryCatalogue(_lib.Database).List(new(Section.Tracks, new(ListSort.Name), Track: track)).GetPageAsync(0)).Single().Subtitle;

    // Every row of every table: an undo leaves nothing behind. The queues of the search and of the graph are worked off by themselves.
    private List<string> Everything() => _lib.Read(c => c.Query(
        """
        SELECT name FROM pragma_table_list WHERE schema = 'main' AND type = 'table' AND name NOT LIKE 'sqlite!_%' ESCAPE '!'
            AND name NOT IN ('search_dirty', 'search_meta', 'affinity_dirty', 'graph_stale') ORDER BY name
        """, r => r.GetString(0)).SelectMany(table => c.Query($"SELECT * FROM \"{table}\"", r => table + ": " + string.Join('|', Enumerable.Range(0, r.FieldCount).Select(r.GetValue))).Order(StringComparer.Ordinal)).ToList());

    private static Dictionary<string, int> Of(params (string Name, int Tracks)[] artists) => artists.ToDictionary(a => a.Name, a => a.Tracks);

    [Test]
    public async Task TwoNamesOfOneArtistBecomeOne_AndLaterTracksFollow()
    {
        await Add("K.R.A", album: "Demo");
        var other = await Add("KingKRA", album: "Demo");
        await Add("KingKRA");

        var done = await _joins.CorrectAsync(Id("KingKRA"), "  k.r.a ");

        Assert.That((done!.ArtistId, done.Name, done.Former), Is.EqualTo((Id("K.R.A"), "K.R.A", "KingKRA")));
        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 3))));
        Assert.That(await Shown(other), Is.EqualTo("K.R.A"));
        Assert.That(_lib.Count("SELECT count(*) FROM release WHERE title = 'Demo'"), Is.EqualTo(1), "the album they shared is one");
        Assert.That(_lib.Changes.SelectMany(change => change.TrackIds), Does.Contain(other), "the lists hear of it");

        // The files keep the former name: neither a new one nor one read again brings the artist back.
        await Add("KingKRA");
        await Add("KingKRA", mbid: "11111111-1111-1111-1111-111111111111");
        await _lib.IndexAsync(_lib.Lib("2.mp3"), new TagSnapshot { Artists = ["KingKRA"], Title = "Song 2", Album = "Demo", Genres = ["Rap"] });
        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 5))));
        Assert.That((await _lib.Search.QueryAsync("KingKRA", SearchChip.Artists)).Artists.Select(a => a.Id), Is.EqualTo(new[] { Id("K.R.A") }), "the former name still finds it");
    }

    [Test]
    public async Task AnAccountGetsANameTheLibraryDoesNotHave()
    {
        var track = await Add("LionSnake Studios", "Dessar - Агитпроп");
        await Add("LionSnake Studios");
        var id = Id("LionSnake Studios");

        var done = await _joins.CorrectAsync(id, "Dessar");

        Assert.That((done!.ArtistId, done.Name), Is.EqualTo((id, "Dessar")));
        await Add("LionSnake Studios");
        await Add("Dessar", mbid: "22222222-2222-2222-2222-222222222222");
        await Add("LionSnake Studios", mbid: "33333333-3333-3333-3333-333333333333");
        Assert.That(await Artists(), Is.EqualTo(Of(("Dessar", 5))));
        Assert.That(await Shown(track), Is.EqualTo("Dessar"));
        Assert.That((await _joins.JoinedAsync(id)).Select(s => (s.Name, s.Tracks)), Is.EqualTo(new[] { ("LionSnake Studios", 4) }));

        // The name in other letters is the same artist.
        var again = await _joins.CorrectAsync(id, "DESSAR");
        Assert.That((again!.ArtistId, (await Artists()).Keys.Single()), Is.EqualTo((id, "DESSAR")));
        await again.Undo.UndoAsync();
        Assert.That((await Artists()).Keys.Single(), Is.EqualTo("Dessar"));
    }

    [Test]
    public async Task UndoGivesBothArtistsBack()
    {
        await Add("K.R.A", album: "Demo");
        var other = await Add("KingKRA", album: "Demo");
        var (from, to) = (Id("KingKRA"), Id("K.R.A"));
        var follows = new ArtistFollows(_lib.Writer, _lib.Time);
        await follows.FollowAsync(new FollowTarget("KingKRA", from), FollowMode.RadarOnly);
        await _lib.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO pin (position, target_type, target_id, tap_action) VALUES (0, 'artist', @id, 'open')", ("@id", from));
            c.Execute("INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('artist', @id, 'like', 5, 'x')", ("@id", from));
        });
        var before = Everything();

        var done = await _joins.CorrectAsync(from, "K.R.A");
        Assert.That(_lib.Count($"SELECT count(*) FROM artist WHERE id = {to} AND followed = 1"), Is.EqualTo(1));
        Assert.That(_lib.Count($"SELECT count(*) FROM pin WHERE target_id = {to}"), Is.EqualTo(1));
        await done!.Undo.UndoAsync();

        Assert.That(Everything(), Is.EqualTo(before));
        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 1), ("KingKRA", 1))));
        Assert.That(await Shown(other), Is.EqualTo("KingKRA"));

        // The new name goes away with the undo as well.
        var renamed = await _joins.CorrectAsync(from, "King K.R.A");
        await renamed!.Undo.UndoAsync();
        Assert.That(Everything(), Is.EqualTo(before));
    }

    [Test]
    public async Task ASpellingIsSeparatedAgain()
    {
        await Add("K.R.A");
        await Add("KingKRA");
        await Add("KozzPorno");
        var id = Id("K.R.A");
        await _joins.CorrectAsync(Id("KingKRA"), "K.R.A");
        await _joins.CorrectAsync(Id("KozzPorno"), "KingKRA");
        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 3))), "the former name leads to the artist too");

        var apart = await _joins.SeparateAsync(id, (await _joins.JoinedAsync(id)).Single(s => s.Name == "KingKRA").Key);

        Assert.That(apart, Is.EqualTo(Id("KingKRA")));
        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 2), ("KingKRA", 1))));
        await Add("KingKRA");
        Assert.That((await Artists())["KingKRA"], Is.EqualTo(2));
        Assert.That(await _joins.SeparateAsync(id, "kingkra"), Is.Null);

        // An artist that only got another name gets its own back.
        var renamed = Id("KingKRA");
        await _joins.CorrectAsync(renamed, "King");
        Assert.That(await _joins.SeparateAsync(renamed, "kingkra"), Is.EqualTo(renamed));
        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 2), ("KingKRA", 2))));
        Assert.That(_lib.Count("SELECT count(*) FROM artist_name WHERE name = 'King'"), Is.Zero);
    }

    [Test]
    public async Task TheOwnersWordStandsAboveAliasesAndAlphabets()
    {
        const string mbid = "44444444-4444-4444-4444-444444444444";
        await Add("K.R.A");
        await Add("Кратос");
        await _joins.CorrectAsync(Id("Кратос"), "K.R.A");

        // The same word in the other alphabet follows its spelling, and the artist keeps the name the owner chose.
        await Add("Kratos");
        await Add("Kratos");
        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 4))));

        // A stranger whose alias it is does not take it away.
        await Add("Kratos Band", mbid: mbid);
        await _lib.Writer.ExecuteAsync(c => ArtistGraphRefresh.StoreAliases(c, mbid, [new MbArtistAlias("Кратос", null, null)]));
        Assert.That((await Artists())["K.R.A"], Is.GreaterThanOrEqualTo(2));
        Assert.That(_lib.Read(c => c.Scalar<long>("SELECT artist_id FROM artist_name WHERE name = 'Кратос'")), Is.EqualTo(Id("K.R.A")));
        await Add("Кратос", mbid: mbid);
        Assert.That((await Artists())["Kratos Band"], Is.EqualTo(1));
    }

    [Test]
    public async Task AJointCreditMayBeJoinedAndNamesTheRightArtist()
    {
        await Add("Full Crate x Mar");
        await Add("Full Crate x Mar");
        var whole = Id("Full Crate x Mar");
        await _joins.CorrectAsync(whole, "FCM");
        await Add("Full Crate");
        await Add("Full Crate x Mar", credited: [new("Full Crate", null), new("Mar", null)]);
        Assert.That(await Artists(), Is.EqualTo(Of(("FCM", 3), ("Full Crate", 1))));

        // A credit of several artists names the joined one.
        await Add("KingKRA");
        await Add("K.R.A");
        await _joins.CorrectAsync(Id("KingKRA"), "K.R.A");
        var both = await Add("KingKRA feat. Dessar");
        Assert.That((await new ShellQueries(_lib.Database).GetArtistsAsync(both)).Select(a => a.Name), Is.EqualTo(new[] { "K.R.A", "Dessar" }));

        await _joins.SeparateAsync(Id("K.R.A"), "kingkra");
        Assert.That((await new ShellQueries(_lib.Database).GetArtistsAsync(both)).Select(a => a.Name), Is.EqualTo(new[] { "KingKRA", "Dessar" }));
        var next = await Add("KingKRA feat. Dessar");
        Assert.That((await new ShellQueries(_lib.Database).GetArtistsAsync(next)).Select(a => a.Name), Is.EqualTo(new[] { "KingKRA", "Dessar" }));
    }

    [Test]
    public async Task WhatNamesNobodyOrSeveralIsRefused()
    {
        await Add("Dessar");
        await Add("K.R.A");
        await Add("K.R.A feat. Neuer");
        var id = Id("Dessar");
        foreach (var name in new[] { "", "  ", "Dessar", TrackDescriptor.UnknownArtistName, TrackDescriptor.VariousArtistsName, "Dessar feat. K.R.A", "Dessar, K.R.A", "K.R.A & Somebody", "K.R.A feat. Neuer" })
        {
            Assert.That(await _joins.CorrectAsync(id, name), Is.Null, name);
        }

        Assert.That(await _joins.CorrectAsync(12345, "Dessar"), Is.Null);
        Assert.That(await Artists(), Is.EqualTo(Of(("Dessar", 1), ("K.R.A", 2), ("Neuer", 1))));
        Assert.That(await _joins.CorrectAsync(id, "Earth, Wind & Fire"), Is.Not.Null, "a name with a comma that nothing divides");
    }

    [Test]
    public async Task WhatWasJoinedOutlivesTheTracks()
    {
        await Add("K.R.A");
        await Add("KingKRA");
        await _joins.CorrectAsync(Id("KingKRA"), "K.R.A");
        // Both files get another artist: nothing of this one is left, and an artist without tracks is removed otherwise.
        foreach (var n in new[] { 1, 2 })
        {
            await _lib.IndexAsync(_lib.Lib($"{n}.mp3"), new TagSnapshot { Artists = ["Dessar"], Title = $"Song {n}", Genres = ["Rap"] });
        }

        Assert.That(await Artists(), Is.EqualTo(Of(("Dessar", 2))));

        await Add("KingKRA", file: "new.mp3");

        Assert.That(await Artists(), Is.EqualTo(Of(("Dessar", 2), ("K.R.A", 1))));
    }

    [Test]
    public async Task TheFormSaysWhoItMayBe()
    {
        var first = await Add("LionSnake Studios", "Dessar - Агитпроп", album: "Single");
        var second = await Add("LionSnake Studios", "Песня - live");
        foreach (var track in new[] { first, second })
        {
            await FromSoundCloud(track, "KRA Official");
        }

        var form = await _joins.ReadTrackAsync(first);
        Assert.That((form.Artist!.Name, form.Artist.Tracks, form.Artist.IsAccount, form.OwnAlbum), Is.EqualTo(("LionSnake Studios", 2, true, true)));
        Assert.That(form.Hints, Is.EqualTo(new[] { "Dessar", "KRA Official" }));
        Assert.That((await _joins.ReadTrackAsync(second)).Hints, Is.EqualTo(new[] { "KRA Official" }));

        // The account of a label uploads many artists; and a file of the owner's own is no upload.
        var label = await Add("LionSnake Studios", "Neuer - Песня");
        await FromSoundCloud(label, "KRA Official");
        Assert.That((await _joins.ReadAsync(form.Artist.Id))!.IsAccount, Is.False);
        Assert.That((await _joins.ReadAsync(form.Artist.Id))!.Hints, Is.EquivalentTo(new[] { "Dessar", "Neuer" }));
        await Add("Own");
        Assert.That((await _joins.ReadAsync(Id("Own")))!.IsAccount, Is.False);

        // Two fields of the tags are two artists to choose from; one text would lose one of them.
        var two = await _lib.IndexAsync(_lib.Lib("two.mp3"), new TagSnapshot { Artists = ["Dessar", "Own"], Title = "Дуэт" });
        Assert.That((await _joins.ReadTrackAsync(two.TrackId!.Value)).Several.Select(artist => artist.Name), Is.EqualTo(new[] { "Dessar", "Own" }));
        Assert.That(form.Several, Is.Empty);

        var both = await _joins.ReadTrackAsync(await Add("K.R.A feat. Dessar", album: "Album"));
        Assert.That(both.Several, Is.Empty);
        Assert.That((both.Artist, both.OwnAlbum), Is.EqualTo(((ArtistForm?)null, true)));
        Assert.That(ArtistJoins.WithoutArtist("Dessar - Агитпроп", "dessar"), Is.EqualTo("Агитпроп"));
        Assert.That(ArtistJoins.WithoutArtist("Dessar - Агитпроп", "K.R.A"), Is.EqualTo("Dessar - Агитпроп"));
        Assert.That(ArtistJoins.WithoutArtist("Dessar - live", "Dessar"), Is.EqualTo("Dessar - live"));
    }

    [Test]
    public async Task ACorrectionIsOnlyForTheArtistTheOwnerSaw()
    {
        await Add("K.R.A");
        var id = Id("K.R.A");

        Assert.That(await _joins.CorrectAsync(id, "Dessar", "KingKRA"), Is.Null, "the ID went to another artist while the sheet was open");
        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 1))));
        Assert.That(await _joins.CorrectAsync(id, "Dessar", "K.R.A"), Is.Not.Null);
    }

    [Test]
    public async Task UndoIsOnlyForWhatHasNotChangedSince()
    {
        await Add("KingKRA");
        await Add("K.R.A");
        await Add("Dessar");
        async Task Refused(ArtistCorrection? done)
        {
            var before = await Artists();
            Assert.That(async () => await done!.Undo.UndoAsync(), Throws.InvalidOperationException);
            Assert.That(await Artists(), Is.EqualTo(before));
        }

        // A track that came under the new name, and one under the former name.
        var renamed = await _joins.CorrectAsync(Id("Dessar"), "Dessar X");
        await Add("Dessar X");
        await Refused(renamed);
        var joined = await _joins.CorrectAsync(Id("KingKRA"), "K.R.A");
        await Add("KingKRA");
        await Refused(joined);

        // The artist became one with a third one.
        var again = await _joins.CorrectAsync(Id("K.R.A"), "Neuer");
        await _joins.CorrectAsync(Id("Neuer"), "Dessar X");
        await Refused(again);

        // An identifier.
        await Add("Fourth");
        var fourth = await _joins.CorrectAsync(Id("Fourth"), "Fourth X");
        await Add("Fourth X", mbid: "55555555-5555-5555-5555-555555555555");
        await Refused(fourth);
        // A reaction since then is about the artist that stays.
        await Add("Fifth");
        var fifth = await _joins.CorrectAsync(Id("Fifth"), "Fourth X");
        await _lib.Writer.ExecuteAsync(c =>
            c.Execute("INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('artist', @id, 'like', 5, 'x')", ("@id", Id("Fourth X"))));
        await fifth!.Undo.UndoAsync();
        Assert.That((await Artists())["Fifth"], Is.EqualTo(1));
        Assert.That(_lib.Count($"SELECT count(*) FROM feedback WHERE target_id = {Id("Fourth X")}"), Is.EqualTo(1));

        // What the undo cannot do the menu can, and nothing is lost.
        await _joins.SeparateAsync(Id("Fourth X"), "fourth");
        var artists = await Artists();
        Assert.That((artists["Fourth"], artists["Fourth X"], artists["Fifth"]), Is.EqualTo((1, 1, 1)));
    }

    [Test]
    public async Task UndoGivesBackWhatBothArtistsHad()
    {
        await Add("KingKRA", album: "Demo");
        await Add("K.R.A", album: "Demo");
        await Add("KingKRA feat. K.R.A", album: "Demo");
        var (from, to) = (Id("KingKRA"), Id("K.R.A"));
        await _lib.Writer.ExecuteAsync(c =>
        {
            foreach (var (id, state) in new[] { (from, "queued"), (to, "owned") })
            {
                c.Execute(
                    """
                    UPDATE artist SET followed = 1, followed_at = @id WHERE id = @id;
                    INSERT INTO follow_release (artist_id, release_key, title, found_at, auto_state) VALUES (@id, 'same', 'Demo', 1, @state), (@id, 'own' || @id, 'Own', 1, NULL);
                    INSERT INTO transfer_follow_channel (artist_id, channel_id) VALUES (@id, 'UC' || @id);
                    INSERT INTO discography_preference (artist_key, artist_mbid, sort_by_name, include_unofficial, types) VALUES ('artist:' || @id, NULL, 0, @id = 1, 3);
                    INSERT INTO pin (position, target_type, target_id, tap_action) VALUES (@id, 'artist', @id, 'open');
                    INSERT INTO pin (position, target_type, target_id, tap_action) SELECT @id + 4, 'release', id, 'play' FROM release WHERE album_artist_id = @id;
                    INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('artist', @id, 'never', @id, 'O''Neil');
                    INSERT INTO search_recent_object (object_type, object_id, at) VALUES ('artist', CAST(@id AS TEXT), @id);
                    UPDATE release SET date = '200' || @id, label = 'Label ' || @id || char(0) || 'Ёлка, x''1''' WHERE album_artist_id = @id;
                    """, ("@id", id), ("@state", state));
            }

            c.Execute("INSERT INTO recap (kind, period_start, period_end, generated_at, payload_json) VALUES ('month', '2026-11-01', '2026-12-01', 1, @data)",
                ("@data", JsonSerializer.Serialize(new RecapData(10, 4, 1) { Artists = [new(from, 5, 2), new(to, 5, 2)] }, RecommendationJson.Default.RecapData)));
        });
        var before = Everything();

        var done = await _joins.CorrectAsync(from, "K.R.A");
        Assert.That(Everything(), Is.Not.EqualTo(before));
        await done!.Undo.UndoAsync();

        Assert.That(Everything(), Is.EqualTo(before));

        // A place among the pins that is taken since then is no reason to lose one of them.
        done = await _joins.CorrectAsync(from, "K.R.A");
        await _lib.Writer.ExecuteAsync(c => c.Execute("INSERT INTO pin (position, target_type, target_id, tap_action) VALUES (@p, 'playlist', 1, 'open')",
            ("@p", new[] { from, to }.Single(position => c.Scalar<long>("SELECT count(*) FROM pin WHERE position = @p", ("@p", position)) == 0))));
        before = Everything();
        Assert.That(async () => await done!.Undo.UndoAsync(), Throws.InvalidOperationException);
        Assert.That(Everything(), Is.EqualTo(before));
    }

    [Test]
    public async Task UndoLeavesWhatTheOwnerDidMeanwhile()
    {
        await Add("KingKRA");
        await Add("K.R.A");
        await Add("North Official");
        await Add("North & South");
        var (from, to) = (Id("KingKRA"), Id("K.R.A"));
        await _lib.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO search_recent_object (object_type, object_id, at) VALUES ('artist', CAST(@from AS TEXT), 1), ('artist', CAST(@to AS TEXT), 2);
            INSERT INTO play_event (id, track_id, recording_id, session_id, started_at_utc, tz_offset_min, surface_type, surface_id, initiated_by, route, last_checkpoint_at_utc)
                SELECT 1, min(id), min(recording_id), 's', 1, 0, 'artist', CAST(@from AS TEXT), 'user', 'speaker', 1 FROM track;
            """, ("@from", from), ("@to", to)));

        // The track from the page of the artist goes on, and the owner clears the recent searches.
        var done = await _joins.CorrectAsync(from, "K.R.A");
        Assert.That(_lib.Read(c => c.Scalar<string>("SELECT surface_id FROM play_event")), Is.EqualTo($"{to}"));
        await _lib.Writer.ExecuteAsync(c => c.Execute("UPDATE play_event SET played_ms = 77; DELETE FROM search_recent_object"));
        await done!.Undo.UndoAsync();
        Assert.That(_lib.Read(c => c.Scalar<string>("SELECT surface_id || ':' || played_ms FROM play_event")), Is.EqualTo($"{from}:77"));
        Assert.That(_lib.Count("SELECT count(*) FROM search_recent_object"), Is.Zero);

        // The name was evidence that a credit names two artists, and one of them stands among the pins.
        done = await _joins.CorrectAsync(Id("North Official"), "North");
        if (Id("South") == 0)
        {
            await Add("South");
        }

        await _lib.Writer.ExecuteAsync(c => c.Execute("INSERT INTO pin (position, target_type, target_id, tap_action) VALUES (0, 'artist', @id, 'open')", ("@id", Id("South"))));
        try
        {
            await done!.Undo.UndoAsync();
        }
        catch (InvalidOperationException)
        {
            Assert.That(Id("North"), Is.Not.Zero);
        }

        Assert.That(_lib.Count("SELECT count(*) FROM pin p WHERE NOT EXISTS (SELECT 1 FROM artist WHERE id = p.target_id)"), Is.Zero);
    }

    [Test]
    public async Task UndoTakesBackWhatFollowedFromTheNewName()
    {
        // The other alphabet, and evidence that a credit names two artists.
        await Add("Рената");
        await Add("First account");
        await Add("North & South");
        await Add("South");
        await Add("Second account");
        foreach (var (account, name, artists) in new[] { ("First account", "Renata", 4), ("Second account", "North", 4) })
        {
            var before = Everything();
            var done = await _joins.CorrectAsync(Id(account), name);
            Assert.That(await Artists(), Has.Count.EqualTo(artists), name);
            await done!.Undo.UndoAsync();
            Assert.That(Everything(), Is.EqualTo(before), name);
        }
    }

    [Test]
    public async Task UndoGivesARecordingOfBothItsTwoArtists()
    {
        await Add("K.R.A");
        await Add("KingKRA");
        var both = await Add("KingKRA feat. K.R.A");
        var queries = new ShellQueries(_lib.Database);
        Assert.That((await queries.GetArtistsAsync(both)).Select(a => a.Name), Is.EqualTo(new[] { "KingKRA", "K.R.A" }));

        var done = await _joins.CorrectAsync(Id("KingKRA"), "K.R.A");
        Assert.That((await queries.GetArtistsAsync(both)).Select(a => a.Name), Is.EqualTo(new[] { "K.R.A" }));
        await done!.Undo.UndoAsync();

        Assert.That((await queries.GetArtistsAsync(both)).Select(a => a.Name), Is.EqualTo(new[] { "KingKRA", "K.R.A" }));
        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 2), ("KingKRA", 2))));

        // The menu gives them back too, also when one of them stands nowhere alone.
        var guest = await Add("Dessar feat. Neuer");
        await _joins.CorrectAsync(Id("Dessar"), "Neuer");
        Assert.That((await queries.GetArtistsAsync(guest)).Select(a => a.Name), Is.EqualTo(new[] { "Neuer" }));
        await _joins.SeparateAsync(Id("Neuer"), "dessar");
        Assert.That((await queries.GetArtistsAsync(guest)).Select(a => a.Name), Is.EqualTo(new[] { "Dessar", "Neuer" }));
    }

    [Test]
    public async Task AnAliasDoesNotRenameWhatTheOwnerPutTogether()
    {
        const string mbid = "66666666-6666-6666-6666-666666666666";
        await Add("Splin Official");
        await _joins.CorrectAsync(Id("Splin Official"), "Splean");
        var id = Id("Splean");

        // MusicBrainz knows the name as an alias of an artist the library has under another one.
        await Add("Сплин", mbid: mbid);
        await _lib.Writer.ExecuteAsync(c => ArtistGraphRefresh.StoreAliases(c, mbid, [new MbArtistAlias("Splean", null, null), new MbArtistAlias("Splin Official", null, null)]));
        await Add("Splean");

        Assert.That(await Artists(), Is.EqualTo(Of(("Splean", 2), ("Сплин", 1))));

        // The same identifier in the tags of the chosen name is another thing: the two are one, under the name of the owner.
        await Add("Splean", album: "Demo");
        await Add("Сплин", album: "Demo");
        await _lib.IndexAsync(_lib.Lib("both.mp3"), new TagSnapshot { Artists = ["Splean"], ArtistMbid = mbid, AlbumArtist = "Сплин", Title = "Новая", Album = "Demo" });
        Assert.That(await Artists(), Is.EqualTo(Of(("Splean", 6))));
        Assert.That(Id("Splean"), Is.EqualTo(id));
        Assert.That(_lib.Count("SELECT count(*) FROM release WHERE title = 'Demo'"), Is.EqualTo(1));
    }

    [Test]
    public async Task ATrackThatShowsTwoChosenArtistsToBeOneComesIn()
    {
        const string mbid = "77777777-7777-7777-7777-777777777777";
        foreach (var (account, name) in new[] { ("First account", "Renata"), ("Second account", "Dessar") })
        {
            await Add(account, album: "Live");
            await _joins.CorrectAsync(Id(account), name);
        }

        await Add("Renata", mbid: mbid);
        await _lib.IndexAsync(_lib.Lib("both.mp3"), new TagSnapshot { Artists = ["Dessar"], ArtistMbid = mbid, AlbumArtist = "Dessar", Title = "Новая", Album = "Live" });

        Assert.That((await Artists()).Values, Is.EqualTo(new[] { 4 }));
        Assert.That(_lib.Count("SELECT count(*) FROM release WHERE title = 'Live'"), Is.EqualTo(1));
    }

    [Test]
    public async Task AnIdentifierDoesNotBringASeparatedNameBack()
    {
        const string mbid = "88888888-8888-8888-8888-888888888888";
        await Add("KingKRA", mbid: mbid);
        await _joins.CorrectAsync(Id("KingKRA"), "K.R.A");
        await Add("K.R.A");
        await _joins.SeparateAsync(Id("K.R.A"), "kingkra");
        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 1), ("KingKRA", 1))));

        await Add("KingKRA", mbid: mbid);

        Assert.That(await Artists(), Is.EqualTo(Of(("K.R.A", 1), ("KingKRA", 2))));
    }

    [Test]
    public async Task TwoNamesTheOwnerChoseStayTwo()
    {
        await Add("First account");
        await Add("Second account");
        await _joins.CorrectAsync(Id("First account"), "Renata");
        var second = await _joins.CorrectAsync(Id("Second account"), "Рената");

        Assert.That(await Artists(), Is.EqualTo(Of(("Renata", 1), ("Рената", 1))));
        await second!.Undo.UndoAsync();
        Assert.That(await Artists(), Is.EqualTo(Of(("Renata", 1), ("Second account", 1))));
    }

    [Test]
    public async Task AChosenNameOfTwoWordsIsNotDividedLater()
    {
        await Add("N&S Official");
        await _joins.CorrectAsync(Id("N&S Official"), "North & South");
        await Add("North");
        await Add("South");
        await Add("North & South");
        await Add("North & South", credited: [new("North", null), new("South", null)]);

        var guest = await Add("North & South feat. Dessar");

        Assert.That(await Artists(), Is.EqualTo(Of(("North & South", 4), ("North", 1), ("South", 1), ("Dessar", 1))));
        Assert.That((await new ShellQueries(_lib.Database).GetArtistsAsync(guest)).Select(a => a.Name), Is.EqualTo(new[] { "North & South", "Dessar" }));
    }

    [Test]
    public async Task ASeparatedSpellingStaysApart()
    {
        await Add("Рената");
        await Add("Renata Official");
        await _joins.CorrectAsync(Id("Рената"), "Renata Official");
        await _joins.SeparateAsync(Id("Renata Official"), "рената");

        // Its last track gets another artist meanwhile.
        await _lib.IndexAsync(_lib.Lib("1.mp3"), new TagSnapshot { Artists = ["Dessar"], Title = "Song 1", Genres = ["Rap"] });
        await Add("Рената");
        await Add("Renata");
        await Add("Рената");

        Assert.That((await Artists())["Рената"], Is.EqualTo(2));
        Assert.That((await Artists())["Renata"], Is.EqualTo(1));
        Assert.That((await Artists())["Renata Official"], Is.EqualTo(1));
    }
}
