using Microsoft.Data.Sqlite;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Tests.DataSafety;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The facets of the taste: how they are found among synthetic vectors, kept and forgotten.
/// </summary>
public sealed class FacetTests
{
    private static IReadOnlyList<TasteFacet> Load(TasteRig rig) => rig.Library.Read(c => FacetStore.Load(c, SoundSpace.Read(c)));

    private static int FacetOf(TasteRig rig, IReadOnlyList<TasteFacet> facets, long track) => rig.Library.Read(c =>
        FacetClusters.Nearest(SoundSpace.Read(c).Tracks[rig.Recording(track)].Vector, facets.Select(f => f.Center).ToArray()).Group);

    private static bool IsWhole(TasteFacet facet) => facet.Examples.Count == 3 && facet.Examples.Distinct().Count() == 3 && facet.Label.Length > 0;

    [TestCase(0, 0)]
    [TestCase(31, 0)]
    [TestCase(32, 4)]
    [TestCase(200, 10)]
    [TestCase(1152, 24)]
    [TestCase(20000, 24)]
    public void TheNumberFollowsWhatIsLiked(int liked, int facets) => Assert.That(FacetClusters.Count(liked), Is.EqualTo(facets));

    [Test]
    public async Task DifferentTastesStandInDifferentFacets()
    {
        await using var rig = await TasteRig.CreateAsync();
        var rock = await rig.LikedAsync("Пост-рок", 0, 24, "Rock---Post Rock", listens: 3);
        var techno = await rig.LikedAsync("Техно", 5, 16, "Electronic---Techno");

        Assert.That(await rig.Facets.RebuildAsync(), Is.EqualTo(4));

        var facets = Load(rig);
        var (ofRock, ofTechno) = (rock.Select(t => FacetOf(rig, facets, t)).ToHashSet(), techno.Select(t => FacetOf(rig, facets, t)).ToHashSet());
        Assert.That(ofRock.Intersect(ofTechno), Is.Empty, "never averaged into one");
        Assert.That(ofRock.Select(i => facets[i].Label), Is.All.EqualTo("Post Rock"));
        Assert.That(ofTechno.Select(i => facets[i].Label), Is.All.EqualTo("Techno"));
        Assert.That(facets.Sum(f => f.Weight), Is.EqualTo(1).Within(1e-6));
        Assert.That(facets.Select(f => f.Weight), Is.Ordered.Descending);
        Assert.That(ofRock.Sum(i => facets[i].Weight), Is.GreaterThan(ofTechno.Sum(i => facets[i].Weight)));
        var recordings = rock.Concat(techno).Select(rig.Recording).ToHashSet();
        Assert.That(facets, Has.All.Matches<TasteFacet>(IsWhole));
        Assert.That(facets.SelectMany(f => f.Examples), Is.SubsetOf(recordings));
    }

    [Test]
    public async Task TooLittleLikedMakesNoFacets()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.LikedAsync("Пост-рок", 0, 31, "Rock---Post Rock");
        var unheard = await rig.TrackAsync("Не слышал", "Другой");
        await rig.SoundAsync(unheard, TasteRig.Near(0, 99));

        Assert.That(await rig.Facets.RebuildAsync(), Is.Zero);
        Assert.That(Load(rig), Is.Empty);
        Assert.That((await rig.AskAsync()).Tracks, Has.All.Matches<RankedTrack>(t => t.Parts.Content is null && t.Parts.Refused is null), "the rules of v1");
    }

    [Test]
    public async Task OnlyWhatIsStillLikedCounts()
    {
        await using var rig = await TasteRig.CreateAsync();
        var liked = await rig.LikedAsync("Пост-рок", 0, 33, "Rock---Post Rock", listens: 1);
        Assert.That(await rig.Facets.RebuildAsync(), Is.EqualTo(4));

        await rig.Reactions.NeverAsync(new(FeedbackTargetType.Recording, rig.Recording(liked[0]), "Песня"), "test");
        await rig.Reactions.ReactAsync(liked[1], TasteReaction.LessLike, "test");

        Assert.That(await rig.Facets.RebuildAsync(), Is.Zero, "31 are left");
    }

    [Test]
    public async Task AFacetWeighsMoreWhenItIsListenedTo()
    {
        await using var rig = await TasteRig.CreateAsync();

        // The clock of the rig stands at noon of a Sunday: an hour later belongs to the same four hours, ten hours earlier to the night.
        var day = await rig.LikedAsync("День", 0, 20, "Rock---Post Rock", ago: TimeSpan.FromDays(7) - TimeSpan.FromHours(1), listens: 1);
        var night = await rig.LikedAsync("Ночь", 5, 20, "Electronic---Ambient", ago: TimeSpan.FromDays(7) + TimeSpan.FromHours(10), listens: 1, route: EventRoute.Wired);
        await rig.Facets.RebuildAsync();
        var facets = Load(rig);
        var now = rig.Now.ToUnixTimeMilliseconds();
        double ShareOf(List<long> tracks, long at, string route)
        {
            var shares = FacetStore.Shares(facets, RankingData.MomentKey(at, 0, route));
            Assert.That(shares.Sum(), Is.EqualTo(1).Within(1e-6));
            return tracks.Select(t => FacetOf(rig, facets, t)).Distinct().Sum(i => shares[i]);
        }

        Assert.That(ShareOf(day, now, "speaker"), Is.GreaterThan(0.8));
        Assert.That(ShareOf(night, now - 10 * 3_600_000, "wired"), Is.GreaterThan(0.8));
        Assert.That(ShareOf(day, now, "bt_car"), Is.EqualTo(0.5).Within(0.1), "nothing is known of the car: the usual shares");
    }

    [Test]
    public async Task TheyAreFoundOnceADayAndForgottenWithTheProfile()
    {
        await using var rig = await TasteRig.CreateAsync();
        var liked = await rig.LikedAsync("Пост-рок", 0, 40, "Rock---Post Rock");
        await rig.Facets.EnsureFreshAsync();
        long Computed() => rig.Library.Read(c => c.Scalar<long>("SELECT value FROM taste_state WHERE key = 'facets_at'"));
        var first = Computed();

        rig.Library.Time.Advance(TimeSpan.FromHours(3));
        await rig.Facets.EnsureFreshAsync();
        Assert.That(Computed(), Is.EqualTo(first));
        rig.Library.Time.Advance(TimeSpan.FromHours(20));
        await rig.Facets.EnsureFreshAsync();
        Assert.That(Computed(), Is.GreaterThan(first));
        Assert.That(Load(rig), Has.Count.EqualTo(4));

        rig.Library.Time.Advance(TimeSpan.FromHours(1));
        await new TasteReset(rig.Affinities, rig.Graph).ResetAsync();
        Assert.That(Load(rig), Is.Empty, "they go in the same step as the taste");
        foreach (var track in liked.Take(32))
        {
            await rig.LikeAsync(track);
        }

        await new TasteReset(rig.Affinities, rig.Graph, rig.Facets).ResetAsync();
        Assert.That(Load(rig), Has.Count.EqualTo(4), "a ♥ outlives the reset");
    }

    [Test]
    public async Task FacetsLiveOnWhenTheVectorsArePackedAndEndWithTheModel()
    {
        await using var rig = await TasteRig.CreateAsync();
        var liked = await rig.LikedAsync("Пост-рок", 0, 40, "Rock---Post Rock");
        await rig.Facets.RebuildAsync();
        var whole = Load(rig);

        // Half of the directions is enough for this library.
        var basis = new SoundBasis([.. Enumerable.Range(0, 8).Select(k => Enumerable.Range(0, 16).Select(i => i == k ? 1f : 0f).ToArray())]);
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO sound_basis VALUES ('test', 8, @basis, 1)", ("@basis", basis.Pack()));
            foreach (var (id, vector) in c.Query("SELECT recording_id, emb_f16 FROM track_vec", r => (r.GetInt64(0), SoundMath.Unpack((byte[])r[1]))))
            {
                c.Execute("UPDATE track_vec SET emb_f16 = @v WHERE recording_id = @id", ("@v", SoundMath.Pack(basis.Project(vector))), ("@id", id));
            }
        });
        var packed = Load(rig);
        Assert.That(packed.Select(f => f.Center.Length), Is.All.EqualTo(8));
        Assert.That(packed.Select(f => f.Label), Is.EqualTo(whole.Select(f => f.Label)));
        Assert.That((await rig.AskAsync()).Tracks[0].Parts.Content, Is.Not.Null);

        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM sound_basis; UPDATE track_vec SET model = 'other'"));
        Assert.That(Load(rig), Is.Empty, "vectors of two models are never compared");
        Assert.That((await rig.AskAsync()).Tracks, Has.Count.GreaterThan(0));
        await rig.Facets.EnsureFreshAsync();
        Assert.That(Load(rig), Has.Count.EqualTo(4), "found again without waiting for the next day");
        Assert.That(liked, Has.Count.EqualTo(40));
    }

    [Test]
    public void TheLabelIsTheCommonStyles()
    {
        static IReadOnlyList<SoundStyle> Track(params (string, double)[] styles) => [.. styles.Select(s => new SoundStyle(s.Item1, s.Item2))];

        Assert.That(FacetStore.Label([Track(("Rock---Shoegaze", 0.6), ("Rock---Dream Pop", 0.3)), Track(("Rock---Shoegaze", 0.5), ("Rock---Dream Pop", 0.2), ("Rock---Indie", 0.01))]),
            Is.EqualTo("Dream Pop · Shoegaze"));
        Assert.That(FacetStore.Label([Track(("Rock---Shoegaze", 0.6)), Track(("Rock---Shoegaze", 0.6)), Track(("Rock---Shoegaze", 0.6)), Track(("Pop---Ballad", 0.05))]), Is.EqualTo("Shoegaze"),
            "a rare style is no name");
        Assert.That(FacetStore.Label([[]]), Is.Empty);
    }

    [Test]
    public async Task AFacetOfOneTrackHasThreeExamplesAndAName()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.LikedAsync("Пост-рок", 0, 36, "Rock---Post Rock");

        // Three lonely tastes: the models named no style of the first, whose file has a tag; nothing is known of the second, and the file of the
        // third is away.
        var lonely = new[] { (await rig.LikedAsync("Полька", 3, 1, "x"))[0], (await rig.LikedAsync("Шум", 6, 1, "x"))[0], (await rig.LikedAsync("Фанк", 9, 1, "Funk---Deep Funk"))[0] };
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE track_vec SET styles_topk = NULL WHERE recording_id IN (@a, @b)", ("@a", rig.Recording(lonely[0])), ("@b", rig.Recording(lonely[1])));
            c.Execute("INSERT INTO track_genre (track_id, genre) VALUES (@t, 'Полька')", ("@t", lonely[0]));
            c.Execute("DELETE FROM track_file WHERE track_id = @t", ("@t", lonely[2]));
        });

        Assert.That(await rig.Facets.RebuildAsync(), Is.EqualTo(4));

        var facets = Load(rig);
        Assert.That(facets, Has.All.Matches<TasteFacet>(IsWhole));
        var own = lonely.Select(t => facets[FacetOf(rig, facets, t)]).ToArray();
        Assert.That(own.Select(f => f.Label), Is.EqualTo(new[] { "Полька", "Разные стили", "Deep Funk" }));
        Assert.That(own[0].Examples[0], Is.EqualTo(rig.Recording(lonely[0])), "its own track first");
        Assert.That(own[2].Examples, Has.No.Member(rig.Recording(lonely[2])), "an example can be played");
    }

    [Test]
    public async Task WhenNothingPlaysThereAreNoFacets()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.LikedAsync("Пост-рок", 0, 40, "Rock---Post Rock");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM track_file WHERE track_id NOT IN (SELECT id FROM track ORDER BY id LIMIT 2)"));

        Assert.That(await rig.Facets.RebuildAsync(), Is.Zero, "two tracks are no three examples");
    }

    [Test]
    public async Task AResetDuringTheCalculationLeavesNothingOfTheOldTaste([Values] bool cancelled)
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.LikedAsync("Пост-рок", 0, 40, "Rock---Post Rock");
        using var stop = new CancellationTokenSource();
        var passes = 0;
        rig.Facets.BeforePublish = async () =>
        {
            if (++passes == 1)
            {
                await new TasteReset(rig.Affinities, rig.Graph).ResetAsync();
                if (cancelled)
                {
                    await stop.CancelAsync();
                }
            }
        };

        if (cancelled)
        {
            Assert.That(async () => await rig.Facets.RebuildAsync(stop.Token), Throws.InstanceOf<OperationCanceledException>());
        }
        else
        {
            Assert.That(await rig.Facets.RebuildAsync(), Is.Zero, "found again in what is left after the reset");
            Assert.That(passes, Is.EqualTo(2));
        }

        Assert.That(Load(rig), Is.Empty);
        Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM taste_facet")), Is.Zero);
    }

    [Test]
    public async Task TheyAreFoundAgainEveryNightWhateverWasDoneInTheDay()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.LikedAsync("Пост-рок", 0, 40, "Rock---Post Rock");
        async Task<bool> FoundAgainAsync()
        {
            long Computed() => rig.Library.Read(c => c.Scalar<long?>("SELECT value FROM taste_state WHERE key = 'facets_at'")) ?? 0;
            var before = Computed();
            await rig.Facets.EnsureFreshAsync();
            return Computed() != before;
        }

        // Noon of the first day: the night was missed.
        Assert.That(await FoundAgainAsync(), Is.True);
        rig.Library.Time.Advance(TimeSpan.FromHours(10));
        Assert.That(await FoundAgainAsync(), Is.False, "the same day, late in the evening");
        rig.Library.Time.Advance(TimeSpan.FromHours(5.5));
        Assert.That(await FoundAgainAsync(), Is.True, "half past three: a new night, however little time has passed");
        rig.Library.Time.Advance(TimeSpan.FromHours(23));
        Assert.That(await FoundAgainAsync(), Is.False, "half past two belongs to the night before");
        rig.Library.Time.Advance(TimeSpan.FromHours(6));
        Assert.That(await FoundAgainAsync(), Is.True);
    }

    [Test]
    public async Task ADatabaseOfRelease050KeepsItsEditions()
    {
        // Release 0.5.0 ends with the script 44.
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 44)).ApplyAsync(connection, default);
        connection.Execute("""
            INSERT INTO generated_issue(generator, slot, issue_date, visible_from, visible_utc, state, subtitle, artists_json, created_at)
            VALUES ('mix', 2, '2026-12-11', '2026-12-11T04:00', 0, 'ready', 'Рок · А', '[1]', 0);
            """);

        var runner = new MigrationRunner();
        await runner.ApplyAsync(connection, default);

        Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(runner.LatestVersion));
        Assert.That(connection.Scalar<long>("SELECT count(*) FROM generated_issue WHERE slot = 2 AND subtitle = 'Рок · А' AND facet_model IS NULL AND first_by_sound = 0"), Is.EqualTo(1));
        Assert.That(connection.Scalar<long>("SELECT count(*) FROM taste_facet"), Is.Zero);
    }

    [Test]
    public async Task TheFacetsAreOnlyInTheEncryptedPart()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        await library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO taste_facet VALUES (1, 'test', x'003c', 1, 'Тайный вкус', '[]', '{}')"));
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var (open, closed) = (Path.Combine(work, "open.db"), Path.Combine(work, "private.db"));

        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Open, open);
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Private, closed);

        Assert.That(BackupFixture.Count(open, "SELECT count(*) FROM taste_facet"), Is.Zero);
        Assert.That(File.ReadAllText(open), Does.Not.Contain("Тайный вкус"));
        Assert.That(BackupFixture.Count(closed, "SELECT count(*) FROM taste_facet"), Is.EqualTo(1));
    }
}
