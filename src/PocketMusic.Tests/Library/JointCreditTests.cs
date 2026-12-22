using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Search;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Joint credits: the track shows the credit as it is written and belongs to each of the artists, and the list has no row for the credit.
/// </summary>
public sealed class JointCreditTests
{
    private TempLibrary _lib = null!;
    private int _files;

    [SetUp]
    public async Task Create()
    {
        _files = 0;
        _lib = await TempLibrary.CreateAsync();
    }

    [TearDown]
    public async Task Dispose() => await _lib.DisposeAsync();

    private async Task<long> Add(string artist, string? mbid = null, string? album = null, string? albumArtist = null, int? number = null, string? file = null,
        IReadOnlyList<CreditedArtist>? credited = null, string? title = null)
    {
        var n = ++_files;
        return (await _lib.IndexAsync(_lib.Lib(file ?? $"{n}.mp3"), new TagSnapshot
        {
            Artists = [artist], Title = title ?? $"Song {n}", ArtistMbid = mbid, Album = album, AlbumArtist = albumArtist, TrackNumber = number, CreditedArtists = credited ?? [],
        })).TrackId!.Value;
    }

    private async Task<string[]> Artists() =>
        (await new LibraryCatalogue(_lib.Database).List(new(Section.Artists, new(ListSort.Name))).GetPageAsync(0)).Select(r => r.Title).Order(StringComparer.Ordinal).ToArray();

    private static string[] Sorted(params string[] names) => names.Order(StringComparer.Ordinal).ToArray();

    private async Task<ListRow> Row(long track) =>
        (await new LibraryCatalogue(_lib.Database).List(new(Section.Tracks, new(ListSort.Name), Track: track)).GetPageAsync(0)).Single();

    private async Task<string[]> OfTrack(long track) => (await new LibraryCatalogue(_lib.Database).ArtistsAsync(track)).Select(a => a.Name).ToArray();

    private long Id(string name) => _lib.Read(c => c.Scalar<long>("SELECT id FROM artist WHERE name = @n", ("@n", name)));

    private Task<ListRow?> Page(long artist) => Task.Run(async () =>
        (await new LibraryCatalogue(_lib.Database).List(new(Section.Artists, new(ListSort.Name), Artist: artist)).GetPageAsync(0)).SingleOrDefault());

    [TestCase("Goldroom feat. Chela")]
    [TestCase("Goldroom (feat. Chela)")]
    [TestCase("Goldroom ft Chela")]
    [TestCase("Goldroom [Featuring Chela]")]
    [TestCase("Goldroom при уч. Chela")]
    public async Task AGuestIsAlwaysApart(string credit)
    {
        var track = await Add(credit);
        Assert.Multiple(async () =>
        {
            Assert.That(await Artists(), Is.EqualTo(Sorted("Goldroom", "Chela")));
            Assert.That((await Row(track)).Subtitle, Is.EqualTo(credit), "the track shows what is written");
            Assert.That(await OfTrack(track), Is.EqualTo(new[] { "Goldroom", "Chela" }));
            Assert.That((await new ShellQueries(_lib.Database).GetArtistsAsync(track)).Select(a => a.Name), Is.EqualTo(new[] { "Goldroom", "Chela" }), "in the player too");
            Assert.That(_lib.Count($"SELECT count(*) FROM recording_artist WHERE role = 'feat' AND artist_id = {Id("Chela")}"), Is.EqualTo(1));
        });
    }

    [TestCase("Crosby, Stills & Nash")]
    [TestCase("Years & Years")]
    [TestCase("Earth, Wind & Fire")]
    [TestCase("Tyler, The Creator")]
    [TestCase("Alina Baraz & Galimatias")]
    [TestCase("AC/DC")]
    [TestCase("10,000 Maniacs")]
    [TestCase("Little Feat")]
    [TestCase("Агата Кристи и Би-2")]
    public async Task WithoutEvidenceTheNameIsWhole(string name)
    {
        await Add("Somebody Else");
        await Add(name);
        Assert.That(await Artists(), Is.EqualTo(Sorted("Somebody Else", name)));
    }

    private static readonly string[] OwnersCredits =
    [
        "Биг Берия Тейп", "Биг Берия Тейп, ZombieFido, Dessar, Мутный", "Биг Берия Тейп, Горькие Усы, Мутный, Dessar", "Dessar", "Последний критерий, Dessar",
        "Goldroom feat. Chela", "Chela", "РОДНАЯ РЕЧЬ & kraenkova", "РОДНАЯ РЕЧЬ", "Alina Baraz & Galimatias", "Tom x Chela",
    ];

    [TestCase(0, true)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(2, false)]
    [TestCase(3, false)]
    public async Task TheOrderOfTheImportDoesNotMatter(int seed, bool together)
    {
        var order = OwnersCredits.ToArray();
        if (seed > 0)
        {
            new Random(seed).Shuffle(order);
        }

        var requests = order.Select((name, i) => new IndexRequest(new FileFacts(_lib.Lib($"{i}.mp3"), 1000, 1, SniffResult.Ok(ContainerKind.Mp3, "mp3")),
            new TagSnapshot { Artists = [name], Title = name }, null, Provenance.LocalScan)).ToList();
        foreach (var portion in together ? [requests] : requests.Select(r => new List<IndexRequest> { r }))
        {
            await _lib.Indexer.IndexBatchAsync(portion);
        }

        Assert.That(await Artists(), Is.EqualTo(Sorted("Биг Берия Тейп", "ZombieFido", "Dessar", "Мутный", "Горькие Усы", "Последний критерий", "Goldroom", "Chela",
            "РОДНАЯ РЕЧЬ", "kraenkova", "Alina Baraz & Galimatias", "Tom")));
        Assert.That((await _lib.Queries.GetAllTracksAsync()).Select(t => t.Title), Is.EquivalentTo(OwnersCredits));
        foreach (var track in await _lib.Queries.GetAllTracksAsync())
        {
            Assert.That((await Row(track.Id)).Subtitle, Is.EqualTo(track.Title));
        }
    }

    [Test]
    public async Task EvidenceIsWeighedAgainWhenItComesAndWhenItGoes()
    {
        var joint = await Add("Последний критерий, Dessar");
        Assert.That(await Artists(), Is.EqualTo(new[] { "Последний критерий, Dessar" }));

        var alone = await Add("Dessar");
        Assert.That(await Artists(), Is.EqualTo(Sorted("Последний критерий", "Dessar")));
        Assert.That(_lib.Changes[^1].TrackIds.Concat(_lib.Changes[^2].TrackIds), Does.Contain(joint), "the open lists hear of the older track");

        await _lib.IndexAsync(_lib.Lib("2.mp3"), new TagSnapshot { Artists = ["Another"], Title = "Song 2" });
        Assert.That(await Artists(), Is.EqualTo(Sorted("Последний критерий, Dessar", "Another")));
        Assert.That(await OfTrack(joint), Is.EqualTo(new[] { "Последний критерий, Dessar" }));
        Assert.That(await OfTrack(alone), Is.EqualTo(new[] { "Another" }));
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task TheSourceNamesTheArtists(bool withIdentifiers)
    {
        var track = await Add("Alina Baraz & Galimatias", credited:
            [new("Alina Baraz", withIdentifiers ? "A" : null), new("Galimatias", withIdentifiers ? "G" : null)]);
        var other = await Add("Alina Baraz & Galimatias");
        Assert.Multiple(async () =>
        {
            Assert.That(await Artists(), Is.EqualTo(new[] { "Alina Baraz", "Galimatias" }));
            Assert.That((await Row(track)).Subtitle, Is.EqualTo("Alina Baraz & Galimatias"));
            Assert.That(await OfTrack(other), Is.EqualTo(new[] { "Alina Baraz", "Galimatias" }), "the same credit means the same artists");
            Assert.That(_lib.Read(c => c.Scalar<string>("SELECT mbid FROM artist WHERE name = 'Galimatias'")), Is.EqualTo(withIdentifiers ? "G" : null));
        });
    }

    [Test]
    public async Task NamesakesBehindOneCreditKeepTheirOwnRecordings()
    {
        async Task<long> Duet(string nova, string album, string? file = null) => await Add("Nova & B", credited: [new("Nova", nova), new("B", "B")], album: album, file: file);
        string[] Identifiers(long track) => _lib.Read(c => c.Query(
            "SELECT a.mbid FROM track t JOIN recording_artist ra ON ra.recording_id = t.recording_id JOIN artist a ON a.id = ra.artist_id WHERE t.id = @t ORDER BY ra.position",
            r => r.GetString(0), ("@t", track))).ToArray();
        var first = await Duet("N1", "One", "first.mp3");
        var second = await Duet("N2", "Two", "second.mp3");
        var third = await Duet("N1", "One");
        var fourth = await Duet("N2", "Two");
        var unknown = await Add("Nova & B", album: "Three");
        await Duet("N1", "One", "first.mp3");
        await Duet("N2", "Two", "second.mp3");
        Assert.Multiple(async () =>
        {
            foreach (var (track, nova) in new[] { (first, "N1"), (second, "N2"), (third, "N1"), (fourth, "N2"), (unknown, "N1") })
            {
                Assert.That(Identifiers(track), Is.EqualTo(new[] { nova, "B" }));
                Assert.That((await Row(track)).Subtitle, Is.EqualTo("Nova & B"));
            }

            Assert.That(_lib.Count("SELECT count(*) FROM artist WHERE name = 'Nova & B'"), Is.EqualTo(2), "one row for each of the two");
            Assert.That(_lib.Count("SELECT count(*) FROM release"), Is.EqualTo(3));
            Assert.That(await Artists(), Is.EqualTo(new[] { "B", "Nova", "Nova" }));
        });
    }

    [Test]
    public async Task AKnownSingleArtistStaysWhole()
    {
        await Add("Fire");
        await Add("Earth, Wind & Fire", mbid: "EWF");
        await Add("Tyler, The Creator", mbid: "T");
        await Add("Frank");
        await Add("Frank & Tyler, The Creator");
        await Add("Nick Cave");
        for (var i = 1; i <= 2; i++)
        {
            await Add("Nick Cave & The Bad Seeds", album: "Tender Prey", albumArtist: "Nick Cave & The Bad Seeds", number: i);
        }

        Assert.That(await Artists(), Is.EqualTo(Sorted("Fire", "Earth, Wind & Fire", "Tyler, The Creator", "Frank", "Nick Cave", "Nick Cave & The Bad Seeds")));
    }

    [Test]
    public async Task AGroupIsKnownByTheTracksOfItsAlbums()
    {
        const string group = "Nick Cave & The Bad Seeds";
        await Add("Nick Cave");
        for (var i = 1; i <= 2; i++)
        {
            await Add(group, album: "Tender Prey", albumArtist: group, number: i);
        }

        Assert.That(await Artists(), Is.EqualTo(Sorted("Nick Cave", group)));

        // The second track goes to another album: one track is no album of a group.
        await _lib.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET release_id = NULL WHERE track_no = 2"));
        Assert.That(await Artists(), Is.EqualTo(Sorted("Nick Cave", "The Bad Seeds")));
        await _lib.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET release_id = (SELECT id FROM release) WHERE track_no = 2"));
        Assert.That(await Artists(), Is.EqualTo(Sorted("Nick Cave", group)));
    }

    [Test]
    public async Task ANumberInOtherDigitsIsPartOfTheName()
    {
        await Add("\u0666. Schokk", number: 6);
        await Add("Schokk");
        Assert.That(await Artists(), Is.EqualTo(Sorted("\u0666. Schokk", "Schokk")));
    }

    [Test]
    public async Task AnIdentifierOfTheWholeTakesTheDecisionBack()
    {
        await Add("Fire");
        var track = await Add("Earth, Wind & Fire");
        Assert.That(await Artists(), Is.EqualTo(Sorted("Fire", "Earth", "Wind")));
        await Add("Earth, Wind & Fire", mbid: "EWF");
        Assert.That(await Artists(), Is.EqualTo(Sorted("Fire", "Earth, Wind & Fire")));
        Assert.That(await OfTrack(track), Is.EqualTo(new[] { "Earth, Wind & Fire" }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task TheIdentifierOfOneArtistIsNotTheOneOfTheCredit(bool jointFirst)
    {
        if (jointFirst)
        {
            await Add("A & B", mbid: "A-ID");
            await Add("A", mbid: "A-ID");
        }
        else
        {
            await Add("A", mbid: "A-ID");
            await Add("A & B", mbid: "A-ID");
        }

        await Add("G feat. C", mbid: "G-ID");
        Assert.That(await Artists(), Is.EqualTo(new[] { "A", "B", "C", "G" }));
        Assert.That(_lib.Count("SELECT count(*) FROM artist WHERE mbid IS NOT NULL AND name IN ('A', 'G')"), Is.EqualTo(2));
        Assert.That(_lib.Count("SELECT count(*) FROM artist WHERE mbid IS NOT NULL"), Is.EqualTo(2));
    }

    [Test]
    public async Task TheAliasesTellWhoseIdentifierAJointCreditCarries()
    {
        await Add("A & B", mbid: "A-ID");
        await Add("B");
        Assert.That(await Artists(), Is.EqualTo(new[] { "A & B", "B" }));
        await _lib.Writer.ExecuteAsync(c => ArtistGraphRefresh.StoreAliases(c, "A-ID", [new MbArtistAlias("A", null, null)]));
        Assert.That(await Artists(), Is.EqualTo(new[] { "A", "B" }));
        Assert.That(_lib.Read(c => c.Scalar<string>("SELECT mbid FROM artist WHERE name = 'A'")), Is.EqualTo("A-ID"));
    }

    [Test]
    public async Task AnAlbumOfSeveralArtistsIsOneAlbumOnThePageOfEach()
    {
        await Add("Биг Берия Тейп");
        await Add("Dessar");
        const string joint = "Биг Берия Тейп, Dessar, ZombieFido";
        await Add("Биг Берия Тейп, Dessar", album: "Лента", albumArtist: joint, number: 1);
        await Add("Dessar", album: "Лента", albumArtist: joint, number: 2);
        Assert.That(_lib.Count("SELECT count(*) FROM release"), Is.EqualTo(1));
        Assert.That(await Artists(), Is.EqualTo(Sorted("Биг Берия Тейп", "Dessar")));
        var catalogue = new LibraryCatalogue(_lib.Database);
        var album = _lib.Count("SELECT id FROM release");
        var artists = await catalogue.AlbumArtistsAsync(album);
        Assert.That(artists.Select(a => a.Name), Is.EqualTo(new[] { "Биг Берия Тейп", "Dessar", "ZombieFido" }));
        foreach (var artist in artists)
        {
            var rows = await catalogue.List(new(Section.Albums, new(ListSort.Name), Artist: artist.Id)).GetPageAsync(0);
            Assert.That(rows.Single().Subtitle, Is.EqualTo(joint));
            Assert.That((await Page(artist.Id))?.Title, Is.EqualTo(artist.Name));
        }
    }

    [TestCase("6. Schokk", null, "track.mp3", true)]
    [TestCase("6) Schokk", 5, "track.mp3", true)]
    [TestCase("6 - Schokk", 6, "track.mp3", true)]
    [TestCase("6 - Schokk", null, "06 - Title.mp3", true)]
    [TestCase("6 - Schokk", 5, "track.mp3", false)]
    public async Task TheNumberOfTheTrackLeavesTheArtist(string credit, int? number, string file, bool dropped)
    {
        var track = await Add(credit, number: number, file: file);
        Assert.That(await Artists(), Is.EqualTo(new[] { credit }));
        await Add("SCHOKK");
        Assert.That(await Artists(), Is.EqualTo(dropped ? ["SCHOKK"] : Sorted(credit, "SCHOKK")));
        Assert.That((await Row(track)).Subtitle, Is.EqualTo(dropped ? "SCHOKK" : credit));
    }

    [Test]
    public async Task ANumberWithoutAnArtistBehindItIsPartOfTheName()
    {
        await Add("2. Platz");
        await Add("Platz Eins");
        await Add("Kla$");
        await Add("1.Kla$", mbid: "KLAS");
        Assert.That(await Artists(), Is.EqualTo(Sorted("2. Platz", "Platz Eins", "Kla$", "1.Kla$")), "nobody is called Platz, and 1.Kla$ has an identifier of his own");
    }

    [Test]
    public async Task TheTrackIsFoundByEachName()
    {
        await Add("Dessar");
        var track = await Add("Биг Берия Тейп, Dessar", title: "Вместе");
        foreach (var query in new[] { "Биг Берия", "Dessar", "Вместе dessar" })
        {
            Assert.That((await _lib.Search.QueryAsync(query, SearchChip.Tracks)).Tracks.Select(t => t.Id), Does.Contain(track), query);
        }

        Assert.That((await _lib.Search.QueryAsync("Биг Берия", SearchChip.Artists)).Artists.Select(a => a.Name), Is.EqualTo(new[] { "Биг Берия Тейп" }));
    }

    [Test]
    public async Task ACopyOfATrackOfSeveralArtistsIsStillACopy()
    {
        await Add("Dessar");
        var first = await Add("Биг Берия Тейп, Dessar", title: "Вместе");
        Assert.That(await Add("Биг Берия Тейп, Dessar", title: "Вместе"), Is.EqualTo(first));
        Assert.That(await Add("Биг Берия Тейп", title: "Вместе"), Is.Not.EqualTo(first));
    }

    [Test]
    public async Task WhatWasSaidAboutTheCreditStays()
    {
        var track = await Add("Последний критерий, Dessar");
        var joint = Id("Последний критерий, Dessar");
        await _lib.Writer.ExecuteAsync(c => c.Execute($"""
            INSERT INTO pin VALUES (0, 'artist', {joint}, 'open');
            INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('artist', {joint}, 'never', 1, 'x');
            INSERT INTO taste_signal (action_id, kind, target_type, target_id, created_at_utc, surface) VALUES ('a', 'less_like', 'artist', {joint}, 1, 'x');
            """));
        var alone = await Add("Dessar");

        var signals = _lib.Read(c => AffinityStore.ReadArtistSignals(c, 0)).Select(s => s.Artist);
        Assert.That(signals, Is.EquivalentTo(new[] { Id("Последний критерий"), Id("Dessar") }));
        var never = _lib.Read(RankingData.ReadNever);
        Assert.That(never.Recordings, Is.EqualTo(new[] { _lib.Count($"SELECT recording_id FROM track WHERE id = {track}") }), "only the tracks of the credit are excluded");
        Assert.That(never.Artists, Does.Not.Contain(Id("Dessar")));
        Assert.That(await Page(joint), Has.Property(nameof(ListRow.Tracks)).EqualTo(1), "the pin still opens");

        // The credit is one artist again: everything is where it was.
        await _lib.IndexAsync(_lib.Lib("2.mp3"), new TagSnapshot { Artists = ["Another"], Title = "Song 2" });
        Assert.That(alone, Is.GreaterThan(0));
        Assert.That(_lib.Read(c => AffinityStore.ReadArtistSignals(c, 0)).Select(s => s.Artist), Is.EqualTo(new[] { joint }));
        Assert.That(_lib.Count("SELECT target_id FROM pin"), Is.EqualTo(joint));
    }

    [Test]
    public async Task ALibraryFromBeforeIsBroughtToItByTheScan()
    {
        // As the version before wrote it: one artist per credit, and the credit of a duet taken for a spelling of its first artist.
        await _lib.Writer.ExecuteAsync(c =>
        {
            c.Execute("""
                INSERT INTO artist (id, name, name_norm, sort_name, mbid) VALUES (1, 'Dessar', 'dessar', '1dessar', NULL), (2, 'Последний критерий, Dessar', 'последний критерий, dessar', '0п', NULL),
                    (3, 'A', 'a', '1a', 'A-ID'), (4, 'Crosby, Stills & Nash', 'crosby, stills & nash', '1c', NULL),
                    (5, '6. Schokk', '6. schokk', '26', NULL), (6, 'SCHOKK', 'schokk', '1s', NULL);
                INSERT INTO artist_name (name_norm, artist_id, name, basis, translit_key) VALUES ('a & b', 3, 'A & B', 'mbid', 'a & b');
                INSERT INTO recording (id, title) VALUES (1, 'one'), (2, 'two'), (3, 'three'), (4, 'four'), (5, 'five'), (6, 'six'), (7, 'seven');
                INSERT INTO recording_artist (recording_id, artist_id, role, position, credit_norm) VALUES (1, 1, 'primary', 0, 'dessar'), (2, 2, 'primary', 0, 'последний критерий, dessar'),
                    (3, 3, 'primary', 0, 'a'), (4, 3, 'primary', 0, 'a & b'), (5, 4, 'primary', 0, 'crosby, stills & nash'),
                    (6, 5, 'primary', 0, '6. schokk'), (7, 6, 'primary', 0, 'schokk');
                INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (1, 1, 'one', 1), (2, 2, 'two', 1), (3, 3, 'three', 1), (4, 4, 'four', 1), (5, 5, 'five', 1), (6, 6, 'six', 1), (7, 7, 'seven', 1);
                INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', 2, 'like', 1, 'x');
                INSERT INTO credit_pending SELECT id FROM artist;
                DELETE FROM search_dirty WHERE kind = 'artist-credit';
                """);
        });
        Assert.That(await Artists(), Does.Contain("Последний критерий, Dessar"));

        await _lib.ScanAsync();

        Assert.That(await Artists(), Is.EqualTo(Sorted("Dessar", "Последний критерий", "A", "B", "Crosby, Stills & Nash", "SCHOKK")));
        Assert.That((await Row(4)).Subtitle, Is.EqualTo("A & B"));
        Assert.That((await Row(6)).Subtitle, Is.EqualTo("SCHOKK"));
        Assert.That(_lib.Count("SELECT count(*) FROM credit_pending"), Is.Zero);
        Assert.That(_lib.Count("SELECT target_id FROM feedback"), Is.EqualTo(2));
        Assert.That(_lib.Count("SELECT count(*) FROM pragma_foreign_key_check"), Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    [TestCase(false, true)]
    public async Task AFileThatIsBackAfterTheUpgradeStillNamesItsArtists(bool ofAlbum, bool unreadable = false)
    {
        if (unreadable && OperatingSystem.IsWindows())
            Assert.Ignore("The test takes the right to read from the file.");

        var path = AudioFiles.Tagged(_lib.Lib("1.mp3"), title: "Song", artist: ofAlbum ? "Solo" : "A & B", album: "Album");
        new TagWriter(NullLogger<TagWriter>.Instance, new LocalFileSystem()).Write(path, ofAlbum
            ? new TagEdit { AlbumArtist = "A & B", CreditedAlbumArtists = [new("A", "A-ID"), new("B", "B-ID")] }
            : new TagEdit { CreditedArtists = [new("A", "A-ID"), new("B", "B-ID")] });
        await _lib.ScanAsync();
        await _lib.Writer.ExecuteAsync(c =>
        {
            // As the version before left it: the credit is one artist.
            var id = c.Scalar<long>("SELECT id FROM artist WHERE name = 'A & B'");
            c.Execute("""
                DELETE FROM credit_part;
                DELETE FROM recording_artist WHERE credit_id = @id;
                INSERT INTO recording_artist (recording_id, artist_id, role, position, credit_norm) SELECT id, @id, 'primary', 0, 'a & b' FROM recording WHERE @album = 0;
                DELETE FROM artist_name WHERE name_norm IN ('a', 'b');
                DELETE FROM artist WHERE name IN ('A', 'B');
                INSERT INTO credit_pending SELECT id FROM artist;
                DELETE FROM credit_name;
                DELETE FROM search_dirty;
                """, ("@id", id), ("@album", ofAlbum));
        });
        var away = Path.Combine(_lib.Root, "away.mp3");
        if (unreadable && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.None);
        else
            File.Move(path, away);
        await _lib.ScanAsync();
        await _lib.ScanAsync();
        Assert.That(_lib.Count("SELECT count(*) FROM credit_part"), Is.Zero);
        Assert.That(_lib.Count("SELECT count(*) FROM credit_pending"), Is.EqualTo(1), "only the credit waits");

        if (unreadable && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        else
            File.Move(away, path);
        await _lib.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_lib.Read(c => c.Query("SELECT a.mbid FROM credit_part p JOIN artist a ON a.id = p.artist_id ORDER BY p.position", r => r.GetStringOrNull(0))), Is.EqualTo(new[] { "A-ID", "B-ID" }));
            Assert.That(_lib.Count("SELECT count(*) FROM credit_pending"), Is.Zero);
            Assert.That(_lib.Count("SELECT count(*) FROM pragma_foreign_key_check"), Is.Zero);
        });
    }

    [Test]
    public void TheTracksOfACreditAreFoundFromItsName()
    {
        foreach (var (sql, name) in new[] { (JointCredits.AlbumTracks, "@n"), (JointCredits.CreditFile("published"), "@id") })
        {
            var plan = _lib.Read(c => c.Query("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), (name, 1)));
            Assert.That(plan, Has.None.Contains("ix_track_state").And.None.Match("SCAN (ra|r|t|tf|f)( |$)"));
        }
    }

    [Test]
    [Explicit("Measures the pass over a library of 20 000 tracks.")]
    public async Task TwentyThousandTracks()
    {
        await _lib.Writer.ExecuteAsync(c =>
        {
            c.Execute("""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 4000)
                INSERT INTO artist (id, name, name_norm, sort_name) SELECT i, CASE WHEN i > 2500 THEN 'Artist ' || (i - 2500) || ', Guest ' || i ELSE 'Artist ' || i END,
                    CASE WHEN i > 2500 THEN 'artist ' || (i - 2500) || ', guest ' || i ELSE 'artist ' || i END, '1' || i FROM n;
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000) INSERT INTO recording (id, title) SELECT i, 'Song ' || i FROM n;
                INSERT INTO recording_artist (recording_id, artist_id, role, position) SELECT id, id % 4000 + 1, 'primary', 0 FROM recording;
                INSERT INTO track (id, recording_id, title_norm, added_at) SELECT id, id, 'song ' || id, 1 FROM recording;
                INSERT INTO credit_pending SELECT id FROM artist;
                DELETE FROM search_dirty WHERE kind IN ('artist-credit', 'artist-match');
                """);
        });
        var started = System.Diagnostics.Stopwatch.StartNew();
        await _lib.ScanAsync();
        TestContext.Out.WriteLine($"{started.ElapsedMilliseconds} ms, {_lib.Count("SELECT count(*) FROM credit_part")} parts");
        Assert.That(_lib.Count("SELECT count(*) FROM credit_part"), Is.EqualTo(3000));
    }
}
