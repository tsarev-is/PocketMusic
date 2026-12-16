using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Library.Data;
using PocketMusic.Tests.Library;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The copies of a whole album: «Найти копию лучше» of an album («Soulseek · MP3 320 · 12/12») and «Дополнить альбом».
/// </summary>
public sealed class AlbumCopyTests
{
    private static AlbumCopyFacts Album(int tracks, string codec = "mp3", double kbps = 128) => new(1, "Группа крови", "Кино", null, null,
        Enumerable.Range(1, tracks).Select(i => new TrackCopyFacts(i, "Трек " + i, ["Кино"], "Группа крови", 1, 200_000, null,
            new QualityFacts(codec, kbps) { Evidence = QualityEvidence.Declared }, i, new string('a', 64), false)).ToList())
    {
        Positions = Enumerable.Range(1, tracks).Select(i => (1, (int?)i)).ToList(),
    };

    private static AlbumCandidate Copy(string source, string id, int matched, int total, AudioFormat? format, int? copyTracks = null) =>
        new(new AlbumCopy(id, "Группа крови", "Кино",
                Enumerable.Range(1, copyTracks ?? 0).Select(i => new AlbumCopyTrack(i, id + i, "Трек " + i, 200_000)).ToList(), 1, format, source),
            Enumerable.Range(1, matched).ToDictionary(i => i, i => new AlbumCopyTrack(i, id + i, "Трек " + i, 200_000)), total);

    // A verified edition of MusicBrainz: two discs, the recordings named.
    private static DiscographyEdition Verified(params (int Disc, int Number, string Title, string Mbid)[] tracks) =>
        new("release-mbid", "group-mbid", "Группа крови", "Кино", null, null, true,
            tracks.Select((t, i) => new DiscographyTrack(i + 1, t.Disc, t.Number, t.Title, 200_000, t.Mbid)).ToList(), Types: ReleaseTypes.Album,
            DiscCount: tracks.Max(t => t.Disc));

    private static AlbumCopyFacts Local(params (int Disc, int? Number, string Title, string? Mbid)[] tracks) => new(1, "Группа крови", "Кино", null,
        "release-mbid", tracks.Select((t, i) => new TrackCopyFacts(100 + i, t.Title, ["Кино"], "Группа крови", 1, 200_000, t.Mbid,
            new QualityFacts("mp3", 128) { Evidence = QualityEvidence.Declared }, i, new string('a', 64), false)).ToList())
    {
        Positions = tracks.Select(t => (t.Disc, t.Number)).ToList(),
    };

    [TestCase(@"Music\Кино - Группа крови [V0]", @"Music\Кино - Группа крови [V0]", true, TestName = "ACopyWhosePeerFolderNamesV0IsV0")]
    [TestCase(@"Music\Кино - Группа крови", @"Music\Кино - Группа крови\V0", true, TestName = "ACopyWhoseEveryFileNamesV0IsV0")]
    [TestCase(@"Music\Кино - Группа крови", @"Music\Кино - Группа крови", false, TestName = "ACopyWhoseOnlyOneFileNamesV0IsNoV0")]
    public void AnAlbumCopyIsV0ByThePathsItsPeerShares_NotByTheirEncodedReferences(string folder, string files, bool v0)
    {
        var album = Album(3);
        var peer = new Core.Sources.Soulseek.SoulseekPeer("peer", true, 0, 100_000);
        // The second file names V0 in every case: in the last one only it does.
        var tracks = Enumerable.Range(1, 3).Select(i =>
        {
            var hit = new Core.Sources.Soulseek.SoulseekHit(peer, new($@"{(i == 2 ? folder + @"\V0" : files)}\0{i} Трек {i}.mp3", 5_000_000));
            return new AlbumCopyTrack(i, Core.Sources.Soulseek.SoulseekReference.Id(hit), "Трек " + i, 200_000, hit.File.Size,
                Core.Sources.Soulseek.SoulseekReference.Address(hit));
        }).ToList();
        var id = Core.Sources.Soulseek.SoulseekReference.Id(new(peer, new(folder, 0)));
        var copy = new AlbumCandidate(new AlbumCopy(id, "Группа крови", "Кино", tracks, 1, new AudioFormat("mp3", null), SourceIds.Soulseek),
            tracks.ToDictionary(track => track.Index), 3);

        Assert.That(AlbumBetterCopy.Candidates(album.Edition, [copy]).Single().Quality.V0, Is.EqualTo(v0));
    }

    [Test]
    public void ACopyTellsHowManyTracksOfTheAlbumItHas()
    {
        var album = Album(12);
        var candidates = AlbumBetterCopy.Candidates(album.Edition,
        [
            Copy(SourceIds.Soulseek, "lossless", 12, 12, new AudioFormat("flac", null), copyTracks: 12),
            Copy(SourceIds.Soulseek, "full", 12, 12, new AudioFormat("mp3", 320), copyTracks: 12),
            Copy(SourceIds.Soulseek, "part", 11, 12, new AudioFormat("mp3", 320), copyTracks: 11),
            Copy(SourceIds.Soulseek, "deluxe", 12, 12, new AudioFormat("mp3", 320), copyTracks: 14),
        ]);
        var choices = BetterCopyChoices.Choose(album.Quality, null, candidates, new HashSet<string>());

        Assert.Multiple(() =>
        {
            Assert.That(candidates.Select(c => c.Coverage), Is.EqualTo(new[] { "12/12", "12/12", "11/12", "12/12" }));
            Assert.That(choices.Offered.Select(c => c.Candidate.Ref.Key), Is.EqualTo(new[] { "Soulseek:full", "Soulseek:part" }),
                "equal copies once; a lossless one only while no whole lossy copy reaches the goal");
            Assert.That(choices.Others.Select(c => c.Candidate.Ref.Key), Does.Contain("Soulseek:lossless"));
            Assert.That(choices.Offered[0].Decision.Outcome, Is.EqualTo(ReplacementOutcome.Gain));
            Assert.That($"{candidates[0].Source} · {candidates[0].Quality.Caption} · {candidates[0].Coverage}", Is.EqualTo("Soulseek · MP3 320 · 12/12"));
        });
    }

    [Test]
    public void ACopyWithAPartOfTheAlbumIsOfferedAfterTheWholeOnes()
    {
        var album = Album(34, "opus", 130);
        AlbumCandidate[] copies =
        [
            Peer(Copy(SourceIds.Soulseek, "lossless", 33, 34, new AudioFormat("flac", null)), 49),
            Peer(Copy(SourceIds.Soulseek, "slow", 19, 34, new AudioFormat("mp3", 320)), 20),
            Peer(Copy(SourceIds.Soulseek, "fast", 19, 34, new AudioFormat("mp3", 320)), 2512),
            Peer(Copy(SourceIds.Soulseek, "few", 9, 34, new AudioFormat("mp3", 320)), 5000),
            Peer(Copy(SourceIds.Soulseek, "lossless part", 12, 34, new AudioFormat("flac", null)), 5000),
        ];
        var candidates = AlbumBetterCopy.Candidates(album.Edition, copies);

        Assert.That(Offered([]), Is.EqualTo(new[] { "lossless 33/34", "fast 19/34" }), "a part of what is there whole, and a smaller part, are of no use");
        Assert.That(candidates.Single(c => c.Ref.Key == "Soulseek:fast"), Has.Property(nameof(CopyCandidate.IsPartial)).True
            .And.Property(nameof(CopyCandidate.Peer)).EqualTo(new PeerState(true, 0, 2512)));
        Assert.That(Offered(["Soulseek:fast"]), Is.EqualTo(new[] { "lossless 33/34", "slow 19/34" }), "a refused one leaves its place to the next");

        string[] Offered(string[] refused) => [.. BetterCopyChoices.Choose(album.Quality, null, AlbumBetterCopy.Shown(candidates, refused.ToHashSet()), refused.ToHashSet())
            .Offered.Select(c => c.Candidate.Ref.Key["Soulseek:".Length..] + " " + c.Candidate.Coverage)];

        static AlbumCandidate Peer(AlbumCandidate copy, int speed)
        {
            var peer = new Core.Sources.Soulseek.SoulseekPeer("peer", true, 0, speed * 1024);
            return copy with { Copy = copy.Copy with { Availability = peer.Availability, Peer = peer } };
        }
    }

    [Test]
    public void TheAlbumIsAsGoodAsItsWeakestTrack()
    {
        var album = Album(3, "opus", 160) with { };
        var tracks = album.Tracks.ToList();
        tracks[1] = tracks[1] with { Quality = new QualityFacts("mp3", 128) { Evidence = QualityEvidence.Declared } };

        Assert.That((album with { Tracks = tracks }).Quality.Caption, Is.EqualTo("MP3 128"));
    }

    [Test]
    public void TheEditionOfTheLibraryAlbumListsItsTracksInOrder()
    {
        var edition = Album(3).Edition;

        Assert.Multiple(() =>
        {
            Assert.That(edition.Tracks.Select(t => (t.Position, t.Title)), Is.EqualTo(new[] { (1, "Трек 1"), (2, "Трек 2"), (3, "Трек 3") }));
            Assert.That(edition.Id, Is.EqualTo("library:1"));
        });
    }

    [Test]
    public void TheLibraryAlbumKeepsTheDiscsAndNumbersOfItsFiles_AlsoWithAGap()
    {
        var whole = Local((1, 1, "Один", null), (1, 2, "Два", null), (2, 1, "Три", null));
        var gap = Local((1, 1, "Один", null), (1, 3, "Три", null));
        var unnumbered = Local((1, 1, "Один", null), (1, null, "Два", null));

        Assert.Multiple(() =>
        {
            Assert.That(whole.Edition.Tracks.Select(t => (t.Position, t.Disc, t.Number)), Is.EqualTo(new[] { (1, 1, 1), (2, 1, 2), (3, 2, 1) }),
                "not renumbered as one disc");
            Assert.That(whole.Edition.DiscCount, Is.EqualTo(2));
            Assert.That(gap.Edition.Tracks.Select(t => (t.Position, t.Disc, t.Number)), Is.EqualTo(new[] { (1, 1, 1), (2, 1, 3) }));
            Assert.That(unnumbered.Edition.Tracks.Select(t => t.Number), Is.EqualTo(new[] { 1, 2 }));
        });
    }

    [Test]
    public void TheVerifiedEditionPairsEveryTrackOneToOne()
    {
        var edition = Verified((1, 1, "Группа крови", "r1"), (1, 2, "Закрой за мной дверь", "r2"), (2, 1, "Война", "r3"));
        var local = Local((1, 1, "Группа крови", "r1"), (1, 2, "Закрой за мной дверь", null), (2, 1, "Война", "r3"));

        var pairs = AlbumBetterCopy.Pair(local, edition);

        Assert.That(pairs, Is.EqualTo(new Dictionary<int, long> { [1] = 100, [2] = 101, [3] = 102 }),
            "by the recording, or by the disc, the number and the title when the file has no recording");
    }

    [Test]
    public void AnIncompleteAlbumOrAnotherEditionWithSimilarTitlesIsNotPaired()
    {
        var edition = Verified((1, 1, "Группа крови", "r1"), (1, 2, "Закрой за мной дверь", "r2"), (1, 3, "Война", "r3"));

        Assert.Multiple(() =>
        {
            Assert.That(AlbumBetterCopy.Pair(Local((1, 1, "Группа крови", "r1"), (1, 2, "Закрой за мной дверь", "r2")), edition), Is.Null,
                "a track of the edition is missing");
            Assert.That(AlbumBetterCopy.Pair(Local((1, 1, "Группа крови", "x1"), (1, 2, "Закрой за мной дверь", "x2"), (1, 3, "Война", "x3")), edition),
                Is.Null, "the same titles, other recordings: the remaster edition");
            Assert.That(AlbumBetterCopy.Pair(Local((1, 1, "Группа крови", null), (1, 2, "Война", null), (1, 3, "Закрой за мной дверь", null)), edition),
                Is.Null, "another order of the tracks");
            Assert.That(AlbumBetterCopy.Pair(Local((1, 1, "Группа крови", "r1"), (1, 2, "Закрой за мной дверь", "r2"), (1, 3, "Война", "r3"),
                (1, 4, "Бонус", null)), edition), Is.Null, "a track the edition does not have");
        });
    }

    [Test]
    public void CompletingPrefersTheSourceAndTheFormatTheAlbumHas()
    {
        var youtube = Copy("YouTubeMusic", "yt", 10, 10, null);
        var flac = Copy(SourceIds.Soulseek, "flac", 10, 10, new AudioFormat("flac", null));
        var mp3 = Copy(SourceIds.Soulseek, "mp3", 10, 10, new AudioFormat("mp3", 320));

        Assert.Multiple(() =>
        {
            Assert.That(AlbumCompletion.Prefer([youtube, flac, mp3], SourceIds.Soulseek, "mp3").Select(c => c.Copy.Id),
                Is.EqualTo(new[] { "mp3", "flac", "yt" }), "the same source and format, then the same source");
            Assert.That(AlbumCompletion.Prefer([flac, mp3, youtube], "YouTubeMusic", "opus").Select(c => c.Copy.Id),
                Is.EqualTo(new[] { "yt", "flac", "mp3" }), "YouTube Music copies are Opus");
            Assert.That(AlbumCompletion.Prefer([flac, mp3], null, null).Select(c => c.Copy.Id), Is.EqualTo(new[] { "flac", "mp3" }),
                "without a preference the order of the sources stays");
        });
    }

    [Test]
    public async Task CompletionReadsTheFolderTheAlbumCameFromAndItsBitrate()
    {
        await using var library = await TempLibrary.CreateAsync();
        var first = await library.TrackAsync("Один", album: "Группа крови");
        var second = await library.TrackAsync("Два", album: "Группа крови");
        var release = library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", first.Track)));
        await library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE file SET codec = 'mp3', bitrate = 320");
            var json = """
                {"candidateIndex":1,"candidates":[{"copy":{"id":"other-folder","source":"Soulseek"}},{"copy":{"id":"own-folder","source":"Soulseek"}}]}
                """;
            c.Execute("""
                INSERT INTO download_job (id, kind, target_ref, title, state, created_at, updated_at, discography_json)
                VALUES (1, 'album', 'a', 'Группа крови', 'imported', 1, 1, @json)
                """, ("@json", json));
            foreach (var track in new[] { first.Track, second.Track })
            {
                c.Execute("""
                    INSERT INTO download_job (parent_id, kind, target_ref, title, state, created_at, updated_at, track_id)
                    VALUES (1, 'track', 't', 't', 'imported', 1, 1, @t)
                    """, ("@t", track));
            }
        });

        var target = await new AlbumCompletion(library.Writer).ReadAsync(release);

        Assert.That((target?.Copy, target?.Codec, target?.BitrateKbps), Is.EqualTo(("Soulseek:own-folder", "mp3", (int?)320)));
    }

    [Test]
    public void TheAlbumIsFoundInTheCatalogByItsTitle()
    {
        IReadOnlyList<CatalogRelease> catalog =
        [
            new("g1", "Звезда по имени Солнце", ReleaseTypes.Album),
            new("g2", "Группа крови", ReleaseTypes.Album),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(AlbumCompletion.Match(catalog, "Группа крови")?.Id, Is.EqualTo("g2"));
            Assert.That(AlbumCompletion.Match(catalog, "Чёрный альбом"), Is.Null);
        });
    }

    [TestCase(10, 10, "Альбом дополнен: 10 из 10")]
    [TestCase(9, 10, "Не найдено 1 трек")]
    [TestCase(7, 10, "Не найдено 3 трека")]
    public void TheSummaryOfCompletingTellsWhatIsMissing(int present, int total, string text) =>
        Assert.That(HealthTexts.Completed(present, total), Is.EqualTo(text));
}
