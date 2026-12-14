using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Search;
using PocketMusic.Tests.Metadata;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Library;

public sealed class ArtistMergeTests
{
    private TempLibrary _lib = null!;

    [SetUp]
    public async Task Create() => _lib = await TempLibrary.CreateAsync();

    [TearDown]
    public async Task Dispose() => await _lib.DisposeAsync();

    private Task Add(int number, string artist, string? mbid = null) =>
        _lib.IndexAsync(_lib.Lib($"{number}.mp3"), new TagSnapshot
        {
            Artists = [artist], Title = $"Song {number}", ArtistMbid = mbid, Album = $"Album {number}",
        });

    private Task Aliases(string id, params string[] aliases) => _lib.Writer.ExecuteAsync(c =>
        ArtistGraphRefresh.StoreAliases(c, id, aliases.Select(name => new MbArtistAlias(name, null, null)).ToList()));

    private IndexRequest Live(int number, string artist, string? mbid = null) =>
        new(new FileFacts(_lib.Lib($"{number}.mp3"), 1000, 1, SniffResult.Ok(ContainerKind.Mp3, "mp3")),
            new TagSnapshot { Artists = [artist], Title = $"Song {number}", Album = "Live", TrackNumber = number,
                ArtistMbid = mbid }, null, Provenance.LocalScan);

    [TestCase(true)]
    [TestCase(false)]
    public async Task SameAlbumSurvivesAChangeOfAlphabet(bool together)
    {
        var first = Live(1, "Земфира");
        var second = Live(2, "Zemfira");
        if (together) await _lib.Indexer.IndexBatchAsync([first, second]);
        else
        {
            await _lib.Indexer.IndexBatchAsync([first]);
            await _lib.Indexer.IndexBatchAsync([second]);
        }
        Assert.That(_lib.Count("SELECT count(*) FROM release"), Is.EqualTo(1));
        Assert.That(_lib.Count("SELECT count(*) FROM track t JOIN release r ON r.id=t.release_id WHERE r.title='Live'"), Is.EqualTo(2));

        await _lib.Indexer.IndexBatchAsync([Live(2, "Zemfira", "B")]);
        await Aliases("B", "Zemfira");
        Assert.That(_lib.Count("SELECT count(*) FROM release"), Is.EqualTo(2));
        Assert.That(_lib.Count("""
            SELECT count(*) FROM track t JOIN release r ON r.id=t.release_id
            JOIN recording_artist ra ON ra.recording_id=t.recording_id WHERE ra.artist_id=r.album_artist_id
            """), Is.EqualTo(2));
    }

    [Test]
    public async Task DifferentEditionsKeepSeparateTracks()
    {
        await _lib.IndexAsync(_lib.Lib("a.mp3"), new TagSnapshot { Artists = ["Земфира"], Album = "Live", Title = "a", ReleaseMbid = "X" });
        await _lib.IndexAsync(_lib.Lib("b.mp3"), new TagSnapshot { Artists = ["Zemfira"], Album = "Live", Title = "b", ReleaseMbid = "Y" });
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(1));
        Assert.That(_lib.Count("SELECT count(DISTINCT mbid) FROM release"), Is.EqualTo(2));
    }

    [TestCase(null, 1)]
    [TestCase("source:other", 2)]
    public async Task AnEditionJoinsOnlyACompatibleLocalAlbum(string? firstEdition, int count)
    {
        await _lib.IndexAsync(_lib.Lib("a.mp3"), new TagSnapshot
            { Artists = ["Земфира"], Album = "Live", Title = "a", SourceEdition = firstEdition });
        await _lib.IndexAsync(_lib.Lib("b.mp3"), new TagSnapshot
            { Artists = ["Zemfira"], Album = "Live", Title = "b", SourceEdition = "source:live" });
        Assert.That(_lib.Count("SELECT count(*) FROM release"), Is.EqualTo(count));
        Assert.That(_lib.Count("SELECT count(*) FROM release WHERE source_edition='source:live'"), Is.EqualTo(1));
    }

    [TestCase(null)]
    [TestCase("Live")]
    public async Task SecondarySpellingFindsTheSameCopyTarget(string? album)
    {
        await Add(1, "Земфира");
        var tags = new TagSnapshot { Artists = ["Zemfira"], Title = "Song", Album = album };
        var first = await _lib.IndexAsync(_lib.Lib("first.mp3"), tags);
        var second = await _lib.IndexAsync(_lib.Lib("second.mp3"), tags);
        Assert.That(second.Kind, Is.EqualTo(IndexOutcomeKind.Copy));
        Assert.That(second.TrackId, Is.EqualTo(first.TrackId));
        Assert.That(_lib.Count("SELECT count(*) FROM track_file"), Is.EqualTo(3));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task FollowingANetworkSpellingReturnsTheSurvivor(bool alreadyMerged)
    {
        await Add(1, "Земфира");
        var local = _lib.Count("SELECT id FROM artist");
        if (alreadyMerged) await Add(2, "Zemfira");
        var follows = new ArtistFollows(_lib.Writer, _lib.Time);
        var target = new FollowTarget("Zemfira");
        var result = await follows.FollowAsync(target, FollowMode.AutoDownload);
        Assert.That(result.Id, Is.EqualTo(local));
        Assert.That(result.Mode, Is.EqualTo(FollowMode.AutoDownload));
        Assert.That(follows.Find(target)?.Id, Is.EqualTo(local));
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(1));
    }

    [Test]
    public async Task RestoringANetworkSpellingReturnsTheSurvivor()
    {
        await Add(1, "Земфира");
        var follows = new ArtistFollows(_lib.Writer, _lib.Time);
        var previous = new FollowedArtist(99, "Zemfira", null, FollowMode.RadarOnly, FollowedArtist.DefaultTypes, null, null);
        var result = await follows.RestoreAsync(previous);
        Assert.That(result?.Id, Is.EqualTo(_lib.Count("SELECT id FROM artist WHERE followed=1")));
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(1));
    }

    [Test]
    public async Task LocalSpellingsAreSearchableBeforeRelationsArrive()
    {
        await Add(1, "Сплин", "A");
        await Add(2, "Splean", "A");
        Assert.That((await _lib.Search.QueryAsync("Splean", SearchChip.Artists)).Artists.Single().Name, Is.EqualTo("Сплин"));
        Assert.That((await new LibraryArtistAliases(_lib.Database).LoadAsync(default)).Of(["Сплин"]), Does.Contain("Splean"));
        await using var metadata = MetadataRig.Over(_lib);
        var store = new DiscographyStore(_lib.Writer, _lib.Events, metadata.Rewriter);
        Assert.That((await store.OptionsAsync(new("Splean"))).ArtistMbid, Is.EqualTo("A"));
        Assert.That(await store.CollectionAsync("Splean"), Has.Count.EqualTo(2));
        Assert.That(await store.CollectionAsync("Other", additionalArtists: ["Splean"]), Has.Count.EqualTo(2));
        var credit = new MbRecordingCredit(CreditGroup.Performers, "performer", "Splean", null, []);
        Assert.That((await metadata.Credits.FindArtistsAsync([credit]))[credit], Is.EqualTo(_lib.Count("SELECT id FROM artist")));
    }

    [Test]
    public async Task DownloadPresenceAndCoverUseTheOtherSpelling()
    {
        await Add(1, "Сплин", "A");
        var track = await _lib.IndexAsync(_lib.Lib("live.mp3"), new TagSnapshot
        {
            Artists = ["Splean"], ArtistMbid = "A", Album = "Live", Title = "Opening", TrackNumber = 1,
            DurationMs = 120000, Artwork = new ArtworkFacts("cover", "image/png", 400, 400),
        });
        var edition = new DiscographyEdition("edition", "group", "Live", "Splean", null, null, true,
            [new(1, 1, 1, "Opening", 120000, VideoId: "video")]);
        var job = new DownloadJob { Artist = "Splean", Album = "Live", Discography = new DiscographyJob(edition, 1) };
        var jobs = new DownloadJobStore(_lib.Writer, _lib.Time, _lib.Log.For<DownloadJobStore>());
        Assert.That(await jobs.FindEditionTrackAsync(job), Is.EqualTo((track.TrackId, false)));
        Assert.That(await jobs.HasPublishedCoverAsync(job, edition, default), Is.True);

        await _lib.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE release SET source_edition='YouTubeMusic:MPREb123' WHERE title='Live';
            UPDATE provenance SET source='download',source_id='YouTubeMusic:video' WHERE file_id=@id;
            """, ("@id", track.FileId)));
        await using var metadata = MetadataRig.Over(_lib);
        var store = new DiscographyStore(_lib.Writer, _lib.Events, metadata.Rewriter);
        Assert.That(await store.LegacyBrowseIdAsync(edition, default), Is.EqualTo("MPREb123"));
    }

    [Test]
    public async Task SearchNormalizesAliasesButSourceMatchingKeepsTheirSpelling()
    {
        await Add(1, "Alena", "A");
        await Aliases("A", "Алёна");
        Assert.That((await _lib.Search.QueryAsync("алена", SearchChip.Artists)).Artists.Single().Name, Is.EqualTo("Alena"));
        Assert.That((await new LibraryArtistAliases(_lib.Database).LoadAsync(default)).Of(["Alena"]), Does.Contain("Алёна"));
    }

    [Test]
    public async Task AliasChangesNotifyAfterTheNewArtistListIsVisible()
    {
        await Add(1, "Сплин", "A");
        await Add(2, "Splean");
        var counts = new List<long>();
        _lib.Changes.Clear();
        _lib.Events.Changed += (_, _) => counts.Add(_lib.Count("SELECT count(*) FROM artist"));
        await Aliases("A", "Splean");
        await Aliases("A", "Сплин");
        Assert.That(counts, Is.EqualTo(new[] { 1L, 2L }));
        foreach (var change in _lib.Changes)
        {
            Assert.That(change.Kind, Is.EqualTo(LibraryChangeKind.Updated));
            Assert.That(change.TrackIds, Is.EquivalentTo(new[] { 1L, 2L }));
        }
    }

    [Test]
    public async Task MoreTracksWinEvenWhenTheMinorityWasIndexedFirst()
    {
        for (var i = 0; i < 14; i++) await Add(i, i < 4 ? "Zemfira" : "Земфира");
        var catalog = new LibraryCatalogue(_lib.Database);
        var row = (await catalog.List(new(Section.Artists, new(ListSort.Name))).GetPageAsync(0)).Single();
        Assert.That((row.Title, row.Tracks, row.Albums), Is.EqualTo(("Земфира", 14, 14)));
        Assert.That(await catalog.List(new(Section.Tracks, new(ListSort.Name), Artist: row.Id)).CountAsync(), Is.EqualTo(14));
    }

    [Test]
    public async Task RelationsIncludeSearchHintsAndFeedTheOfflineIndex()
    {
        const string fixture = """
            {"name":"Сплин","sort-name":"Сплин, группа","aliases":[{"name":"Splean","locale":"en","type":"Search hint"}],"relations":[]}
            """;
        var details = MusicBrainzParser.ParseArtistRelations(fixture);
        Assert.That(details.Aliases, Has.Count.EqualTo(3));
        Assert.That(details.Aliases, Does.Contain(new MbArtistAlias("Splean", "en", "Search hint")));
        await Add(1, "Сплин", "A");
        await Add(2, "Splean");
        await _lib.Writer.ExecuteAsync(c => ArtistGraphRefresh.StoreAliases(c, "A", details.Aliases));
        await Add(3, "Splean");
        Assert.That((await _lib.Queries.GetArtistsAsync()).Single().Name, Is.EqualTo("Сплин"));
        Assert.That(_lib.Count("SELECT count(*) FROM recording_artist"), Is.EqualTo(3));
        Assert.That(_lib.Count("SELECT count(*) FROM artist_fts WHERE artist_fts MATCH 'splean'"), Is.EqualTo(1));
        var names = await new LibraryArtistAliases(_lib.Database).LoadAsync(default);
        Assert.That(names.Of(["Сплин"]), Does.Contain("Splean"));
    }

    [Test]
    public async Task AliasMustIdentifyOneArtistEvenWhenTheSecondAnswerArrivesLater()
    {
        await Add(1, "Сплин", "A");
        await Add(2, "Другая группа", "B");
        await Add(3, "Splean");
        await Aliases("A", "Splean");
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(2));
        await Aliases("B", "Splean");
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(3));
    }

    [Test]
    public async Task EnrichmentCanConfirmATentativeSpelling()
    {
        await Add(1, "Земфира");
        await Add(2, "Zemfira");
        await _lib.Writer.ExecuteAsync(c => c.Execute("UPDATE artist SET mbid='A'"));
        await Aliases("A", "Zemfira");
        Assert.That(_lib.Count("SELECT count(*) FROM artist_name WHERE basis='alias'"), Is.EqualTo(1));
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(1));
    }

    [Test]
    public async Task DifferentArtistsStayApart()
    {
        await Add(1, "Ария", "A");
        await Add(2, "Aria", "B");
        await Add(3, "Сплин", "C");
        await Aliases("C", "Splean");
        await Add(4, "Splin");
        await Add(5, "Tatu");
        await Add(6, "Tattu");
        await Add(7, "Тату");
        await Add(8, "Ая");
        await Add(9, "Aya");
        await Add(10, "Da");
        await Add(11, "Да");
        await Add(12, "Various Artists");
        await Add(13, "Неизвестный исполнитель");
        await _lib.IndexAsync(_lib.Lib("unknown.mp3"), new TagSnapshot { Album = "Mix", IsCompilation = true });
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(15));
        await Aliases("A", "Test");
        await Aliases("B", "Test");
        await Add(14, "Test");
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(16));
    }

    [Test]
    public async Task ExplicitMbidUnitesDifferentKeysAndCorrectsExistingDuplicates()
    {
        await Add(1, "Сплин", "A");
        await Add(2, "Splean");
        await Add(2, "Splean", "A");
        await Add(3, "Splin", "A");
        Assert.That((await _lib.Queries.GetArtistsAsync()).Single().Mbid, Is.EqualTo("A"));
        Assert.That(_lib.Count("SELECT count(*) FROM artist_name"), Is.EqualTo(3));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ConflictingEvidenceRestoresTheOriginalCredits(bool otherMbid)
    {
        await Add(1, "Земфира");
        await Add(2, "Zemfira");
        await Add(3, "Земфира");
        await Add(2, "Zemfira", "B");
        Assert.That((await _lib.Queries.GetArtistsAsync()).Single().Name, Is.EqualTo("Zemfira"));
        if (otherMbid) await Add(1, "Земфира", "A");
        else await Aliases("B", "Zemfira");
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(2));
        Assert.That(_lib.Count("SELECT count(*) FROM recording_artist r JOIN artist a ON a.id=r.artist_id WHERE a.name='Земфира'"), Is.EqualTo(2));
        Assert.That(_lib.Count("SELECT count(*) FROM release r JOIN artist a ON a.id=r.album_artist_id WHERE a.name='Земфира'"), Is.EqualTo(2));
        Assert.That(_lib.Log.WithCode("LIB-ARTIST-SPLIT").Single().Message, Does.Not.Contain("Земфира"));
    }

    [Test]
    public async Task AThirdSpellingTakesAGuessBackWhateverCameFirst([Values("Tatu|Tattu|Тату", "Тату|Tatu|Tattu", "Tattu|Тату|Tatu", "Tatu|Тату|Tattu")] string order)
    {
        var number = 0;
        foreach (var name in order.Split('|')) await Add(++number, name);
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(3));
        Assert.That(_lib.Count("SELECT count(DISTINCT artist_id) FROM recording_artist"), Is.EqualTo(3));
    }

    [Test]
    public async Task WhatWasSaidAboutATrackGoesWithItsArtist()
    {
        await Add(1, "Земфира");
        await Add(2, "Zemfira");
        var joint = _lib.Count("SELECT id FROM artist");
        await _lib.Writer.ExecuteAsync(c => c.Execute($"""
            INSERT INTO taste_signal(action_id,kind,target_type,target_id,created_at_utc,surface,context_track_id)
                VALUES('a','less_like','artist',{joint},1,'x',1),('b','more_like','artist',{joint},1,'x',2);
            """));
        await Add(2, "Zemfira", "B");
        await Add(1, "Земфира", "A");
        string Of(string action) => _lib.Read(c => c.Scalar<string>("SELECT a.name FROM taste_signal s JOIN artist a ON a.id=s.target_id WHERE action_id=@a", ("@a", action)))!;
        Assert.That((Of("a"), Of("b")), Is.EqualTo(("Земфира", "Zemfira")));
    }

    [TestCase("Земфира")]
    [TestCase("Zemfira")]
    [TestCase(null)]
    public async Task AnExclusionStaysWithTheArtistItWasSaidAbout(string? before)
    {
        Task Never(string name) => _lib.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface) SELECT 'artist',artist_id,'never',5,'x' FROM artist_name WHERE name=@n
            """, ("@n", name)));
        await _lib.IndexAsync(_lib.Lib("0.mp3"), new TagSnapshot { Artists = ["Other"], Title = "x" });
        await Add(1, "Земфира");
        if (before == "Земфира") await Never(before);
        if (before == "Zemfira")
        {
            await _lib.Writer.ExecuteAsync(c => c.Execute("INSERT INTO artist(id,name,name_norm,sort_name) VALUES(77,'Zemfira','zemfira','z')"));
            Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.EqualTo(2), "matched at once");
            await _lib.DisposeAsync();
            _lib = await TempLibrary.CreateAsync();
            await Add(2, "Zemfira");
            await Never(before);
            await Add(1, "Земфира");
        }
        else await Add(2, "Zemfira");
        if (before is null) await Never("Zemfira");
        Assert.That(_lib.Count("SELECT count(*) FROM feedback"), Is.EqualTo(1));

        await Add(1, "Земфира", "A");
        await Add(2, "Zemfira", "B");
        var excluded = _lib.Read(c => c.Query("SELECT a.name FROM feedback f JOIN artist a ON a.id=f.target_id ORDER BY a.name", r => r.GetString(0)));
        Assert.That(excluded, Is.EqualTo(before is null ? ["Zemfira", "Земфира"] : new[] { before }));
    }

    [TestCase("Земфира", 1)]
    [TestCase("Zemfira", 2)]
    public async Task AnExclusionFromATrackStaysWithTheArtistOfTheTrack(string name, int number)
    {
        await _lib.IndexAsync(_lib.Lib("0.mp3"), new TagSnapshot { Artists = ["Other"], Title = "x" });
        await Add(1, "Земфира");
        await Add(2, "Zemfira");
        var track = _lib.Count($"SELECT tf.track_id FROM track_file tf JOIN file f ON f.id=tf.file_id WHERE f.path LIKE '%{number}.mp3'");
        await _lib.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface,context_track_id) SELECT 'artist',artist_id,'never',5,'x',@track FROM artist_name WHERE name=@n
            """, ("@n", name), ("@track", track)));

        await Add(1, "Земфира", "A");
        await Add(2, "Zemfira", "B");

        var excluded = _lib.Read(c => c.Query("SELECT a.name FROM feedback f JOIN artist a ON a.id=f.target_id", r => r.GetString(0)));
        Assert.That(excluded, Is.EqualTo(new[] { name }));
    }

    [Test]
    public async Task DiscographyChoicesFollowAMergeButNotAReusedArtistId()
    {
        await using var metadata = MetadataRig.Over(_lib);
        var store = new DiscographyStore(_lib.Writer, _lib.Events, metadata.Rewriter);
        await Add(1, "Сплин", "A");
        await Add(2, "Splean");
        var kept = _lib.Count("SELECT id FROM artist WHERE name='Сплин'");
        var gone = _lib.Count("SELECT id FROM artist WHERE name='Splean'");
        await store.SaveOptionsAsync(new("Splean", gone), new("chosen"));

        await Aliases("A", "Splean");
        Assert.That((await store.OptionsAsync(new("Сплин", kept))).ArtistMbid, Is.EqualTo("chosen"));
        var orphan = await _lib.Writer.ExecuteAsync(c => c.Insert("INSERT INTO artist(name,name_norm,sort_name) VALUES('Other','other','other')"));
        Assert.That(orphan, Is.EqualTo(gone));
        Assert.That((await store.OptionsAsync(new("Other", orphan))).ArtistMbid, Is.Null);

        await store.SaveOptionsAsync(new("Other", orphan), new("other"));
        await _lib.Writer.ExecuteAsync(c => LibraryIndexer.Cleanup(c, null));
        await Add(3, "New");
        Assert.That(_lib.Count("SELECT id FROM artist WHERE name='New'"), Is.EqualTo(orphan));
        Assert.That((await store.OptionsAsync(new("New", orphan))).ArtistMbid, Is.Null);
    }

    [Test]
    public async Task ADeletedOrJoinedArtistLeavesNothingToTheNextOne()
    {
        await Add(1, "Сплин", "A");
        await Add(2, "Splean");
        var (kept, gone) = (_lib.Count("SELECT id FROM artist WHERE name='Сплин'"), _lib.Count("SELECT id FROM artist WHERE name='Splean'"));
        await _lib.Writer.ExecuteAsync(c => c.Execute($"INSERT INTO network_artist(key,name,artist_id) VALUES('splean','Splean',{gone})"));
        await Aliases("A", "Splean");
        Assert.That(_lib.Count("SELECT artist_id FROM network_artist"), Is.EqualTo(kept));

        await _lib.Writer.ExecuteAsync(c => c.Execute("DELETE FROM artist_name; UPDATE artist SET mbid=NULL"));
        await _lib.Writer.ExecuteAsync(c =>
        {
            c.Execute($"""
                INSERT INTO graph_artist VALUES('local:{kept}',NULL,'Сплин');
                INSERT INTO artist_edge(a,b,kind,weight,updated_at) VALUES('local:{kept}','mbid:x','lb_sim',1,1);
                DELETE FROM track_file; DELETE FROM file; DELETE FROM track; DELETE FROM release;
                """);
            LibraryIndexer.Cleanup(c, null);
        });
        Assert.That(_lib.Count("SELECT count(*) FROM artist"), Is.Zero);
        Assert.That(_lib.Count("SELECT count(*) FROM network_artist WHERE artist_id IS NOT NULL"), Is.Zero);
        Assert.That(_lib.Count("SELECT (SELECT count(*) FROM graph_artist)+(SELECT count(*) FROM artist_edge)"), Is.Zero);
    }

    [Test]
    public async Task NamesakesKeepTheirAliasesApart()
    {
        await Add(1, "Ария", "A");
        await Add(2, "Aria", "B");
        await Add(3, "Сплин", "C");
        await Aliases("A", "Ария", "Хеви");
        await Aliases("B", "Aria", "Metal", "Хеви");
        await Aliases("C", "Сплин", "Splean");
        var names = await new LibraryArtistAliases(_lib.Database).LoadAsync(default);
        Assert.Multiple(() =>
        {
            Assert.That(names.Of(["Ария"]), Is.EquivalentTo(new[] { "Ария", "Хеви" }));
            Assert.That(names.Of(_lib.Count("SELECT id FROM artist WHERE mbid='B'")), Is.EquivalentTo(new[] { "Aria", "Metal", "Хеви" }));
            Assert.That(names.Of(["Хеви"]), Is.Empty, "an alias of two artists names neither");
            Assert.That(names.Same("Splean", "Сплин"), Is.True);
            Assert.That(names.Same("Ария", "Aria"), Is.False);
        });
        var collection = new PocketMusic.Core.Search.Online.CollectionMatcher(_lib.Database, new());
        Assert.That((await collection.FindArtistsAsync("Splean", default)).Select(a => a.Mbid), Is.EqualTo(new[] { "C" }));
        Assert.That(await collection.FindArtistsAsync("Хеви", default), Is.Empty);
    }

    [Test]
    public async Task UpgradeCombinesTheAlbumAndRekeysLocalGroupsEvenForSeparateEditions()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Take(40)).ApplyAsync(c, default);
        c.Execute("""
            INSERT INTO artist(id,name,name_norm,sort_name) VALUES(1,'Земфира','земфира','a'),(2,'Zemfira','zemfira','b');
            INSERT INTO recording(id,title) VALUES(1,'one'),(2,'two');
            INSERT INTO recording_artist VALUES(1,1,'primary',0),(2,2,'primary',0);
            INSERT INTO release_group(id,artist_id,title,local_key) VALUES
                (1,1,'Live','1:live'),(2,2,'Live','2:live'),(3,1,'More','1:more'),(4,2,'More','2:more');
            INSERT INTO release(id,album_artist_id,title,title_norm,created_at,release_group_id,mbid) VALUES
                (1,1,'Live','live',1,1,NULL),(2,2,'Live','live',1,2,NULL),(3,1,'More','more',1,3,'A'),(4,2,'More','more',1,4,'B');
            INSERT INTO track(recording_id,title_norm,release_id,added_at) VALUES(1,'one',1,1),(2,'two',2,2);
            INSERT INTO pin VALUES(2,'release',1,'open'),(0,'release',2,'play');
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface)
                VALUES('release_group',1,'like',20,'x'),('release_group',2,'like',10,'x'),('release_group',4,'like',12,'x');
            """);
        await new MigrationRunner().ApplyAsync(c, default);
        Assert.That(c.Scalar<long>("SELECT count(*) FROM release"), Is.EqualTo(3));
        Assert.That(c.Scalar<long>("SELECT count(*) FROM release_group"), Is.EqualTo(2));
        Assert.That(c.Scalar<long>("SELECT count(*) FROM release_group WHERE local_key LIKE '2:%'"), Is.Zero);
        Assert.That(c.Scalar<long>("SELECT count(*) FROM track WHERE release_id=1"), Is.EqualTo(2));
        Assert.That(c.Scalar<long>("SELECT count(*) FROM pin WHERE target_id=1 AND position=0"), Is.EqualTo(1));
        Assert.That(c.Scalar<long>("SELECT created_at_utc FROM feedback WHERE target_id=1"), Is.EqualTo(10));
        Assert.That(c.Scalar<long>("SELECT created_at_utc FROM feedback WHERE target_id=3"), Is.EqualTo(12));
        Assert.That(c.Scalar<long>("SELECT count(*) FROM pragma_foreign_key_check"), Is.Zero);
    }

    [Test]
    public async Task UpgradeMovesReferencesAndKeepsTheEarlierFollowAndPin()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Take(40)).ApplyAsync(c, default);
        c.Execute("""
            INSERT INTO artist(id,name,name_norm,sort_name,followed,followed_at,follow_auto_download)
                VALUES(1,'Земфира','земфира','a',1,20,0),(2,'Zemfira','zemfira','b',1,10,1);
            INSERT INTO recording(id,title) VALUES(1,'one'),(2,'two');
            INSERT INTO recording_artist VALUES(1,1,'primary',0),(2,2,'primary',0);
            INSERT INTO track(recording_id,title_norm,added_at) VALUES(1,'one',1),(2,'two',2);
            INSERT INTO release_group(id,artist_id,title,local_key) VALUES(1,2,'Two','2:two');
            INSERT INTO release(album_artist_id,title,title_norm,created_at,release_group_id) VALUES(2,'Two','two',1,1);
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface) VALUES('artist',1,'like',20,'x'),('artist',2,'like',10,'x');
            INSERT INTO taste_signal(action_id,kind,target_type,target_id,created_at_utc,surface) VALUES('x','more_like','artist',2,1,'x');
            INSERT INTO pin VALUES(3,'artist',1,'open'),(1,'artist',2,'play');
            INSERT INTO follow_release(artist_id,release_key,title,found_at) VALUES(2,'new','Two',3);
            INSERT INTO transfer_follow_channel VALUES(2,'channel');
            INSERT INTO search_recent_object VALUES('artist','1',10),('artist','2',20);
            INSERT INTO transfer_item(source,kind,item_key,local_ref,name,batch_key,state,related_artist_id)
                VALUES('spotify','artist','artist',2,'Zemfira','b','applied',2);
            INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,surface_type,surface_id,
                initiated_by,route,last_checkpoint_at_utc) VALUES(2,2,'session',1,0,'artist','2','user','speaker',1);
            INSERT INTO graph_artist VALUES('local:2',NULL,'Zemfira');
            INSERT INTO artist_edge(a,b,kind,weight,updated_at) VALUES('local:2','other','lb_sim',1,1);
            INSERT INTO file(path,size,mtime,container,codec,tags_read_at) VALUES('x',1,1,'mp3','mp3',1),('y',1,1,'flac','flac',1);
            """);
        await new MigrationRunner().ApplyAsync(c, default);
        Assert.That(c.Scalar<long>("SELECT count(*) FROM artist"), Is.EqualTo(1));
        Assert.That(c.Scalar<long>("SELECT follow_auto_download FROM artist WHERE id=1"), Is.EqualTo(1));
        Assert.That(c.Scalar<long>("SELECT position FROM pin WHERE target_id=1"), Is.EqualTo(1));
        Assert.That(c.Scalar<long>("SELECT created_at_utc FROM feedback WHERE target_id=1"), Is.EqualTo(10));
        Assert.That(c.Scalar<long>("SELECT target_id FROM taste_signal"), Is.EqualTo(1));
        foreach (var table in new[] { "recording_artist", "release_group", "follow_release", "transfer_follow_channel" })
            Assert.That(c.Scalar<long>($"SELECT count(*) FROM {table} WHERE artist_id=1"), Is.EqualTo(table == "recording_artist" ? 2 : 1));
        Assert.That(c.Scalar<long>("SELECT album_artist_id FROM release"), Is.EqualTo(1));
        Assert.That(c.Scalar<long>("SELECT count(*) FROM transfer_item WHERE local_ref=1 AND related_artist_id=1"), Is.EqualTo(1));
        Assert.That(c.Scalar<long>("SELECT at FROM search_recent_object WHERE object_type='artist' AND object_id='1'"), Is.EqualTo(20));
        Assert.That(c.Scalar<string>("SELECT surface_id FROM play_event WHERE track_id=2"), Is.EqualTo("1"));
        Assert.That(c.Scalar<string>("SELECT key FROM graph_artist"), Is.EqualTo("local:1"));
        Assert.That(c.Scalar<string>("SELECT a FROM artist_edge"), Is.EqualTo("local:1"));
        Assert.That(c.Scalar<string>("SELECT group_concat(codec) FROM file WHERE tech_recheck=1"), Is.EqualTo("mp3"));
        Assert.That(c.Scalar<long>("SELECT count(*) FROM pragma_foreign_key_check"), Is.Zero);
    }
}
