using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Library.Data;
using PocketMusic.Texts;
using PocketMusic.Tests.Worker;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The mixes by the facets of the taste: their names and numbers, the line about the change, and the way back to the rules of v1.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
public sealed class FacetMixTests(bool worker)
{
    private readonly ComparedWorker? _worker = worker ? new ComparedWorker() : null;

    [OneTimeTearDown]
    public void EndTheWorker() => _worker?.Dispose();

    // Twenty liked tracks of two tastes make four facets; with the tracks nobody heard yet each has enough for a mix.
    private async Task<(EditionRig Rig, Dictionary<string, List<long>> Tastes)> CreateAsync(bool analysed = true)
    {
        var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        var tastes = new Dictionary<string, List<long>>();
        foreach (var (artist, direction, style, listens) in new[] { ("Туман", 0, "Rock---Shoegaze", 4), ("Бит", 3, "Electronic---Techno", 2) })
        {
            var tracks = await rig.Taste.LikedAsync(artist, direction, 20, style, listens);
            for (var i = 20; i < 100; i++)
            {
                tracks.Add(await rig.Taste.TrackAsync($"{artist} {i}", $"{artist} {i % 10}"));
                await rig.Taste.SoundAsync(tracks[^1], TasteRig.Near(direction, i), style);
            }

            tastes[style.Split("---")[1]] = tracks;
        }

        if (!analysed)
        {
            await rig.Writer.ExecuteAsync(c => c.Execute("DELETE FROM track_vec"));
        }

        return (rig, tastes);
    }

    private static async Task<EditionState[]> MixesAsync(EditionRig rig) => (await rig.Store.StatesAsync()).Where(s => s.List == EditionCatalog.Mix && s.IssueId is not null).ToArray();

    [Test]
    public async Task EveryMixIsOneFacetAndTheFirstOnesSayIt()
    {
        var (rig, tastes) = await CreateAsync();
        await using var _ = rig;

        await rig.Service.RunDueAsync(ahead: true);
        var states = await MixesAsync(rig);

        Assert.That(states, Has.Length.InRange(2, EditionCatalog.MaxMixes));
        Assert.That(states.Select(s => s.FirstBySound), Is.All.True);
        Assert.That(states.Select(s => s.Title), Is.EqualTo(states.Select(s => "Микс " + s.Slot)));
        foreach (var state in states)
        {
            var mix = (await rig.Store.OpenAsync(state.IssueId!.Value))!;
            var label = state.Subtitle!.Split(" · ")[0];
            Assert.That(EditionRig.Tracks(mix), Is.Not.Empty.And.SubsetOf(tastes[label]), "no track of another taste");
            Assert.That(state.Subtitle, Does.Match(@"^(Shoegaze · Туман \d, Туман \d и Туман \d|Techno · Бит \d, Бит \d и Бит \d)$"));
            Assert.That(mix.FirstBySound, Is.True);
            Assert.That(mix.Rows.Select(r => r.Reason), Has.None.Null);
        }

        Assert.That(states.Select(s => s.Subtitle!.Split(" · ")[0]).Distinct(), Is.EquivalentTo(tastes.Keys));
        Assert.That(EditionTexts.Line(states[0], new DateOnly(2026, 3, 2)), Does.Contain("Миксы теперь собираются по звучанию"));
    }

    [Test]
    public async Task TheMixesOfTheFacetsHaveOtherTracksTheNextDay()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;
        await rig.Service.RunDueAsync(ahead: true);
        var first = await TracksAsync();

        rig.At(3, 2, 12);
        await rig.Service.RunDueAsync(ahead: true);
        var second = await MixesAsync(rig);
        Assert.That(second, Is.Not.Empty);
        Assert.That(await TracksAsync(), Is.Not.Empty.And.None.Matches<long>(first.Contains));
        Assert.That(second.Select(s => s.FirstBySound), Is.All.False, "only the first ones say it");

        async Task<HashSet<long>> TracksAsync()
        {
            var tracks = new HashSet<long>();
            foreach (var state in await MixesAsync(rig))
            {
                tracks.UnionWith(EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value)));
            }

            return tracks;
        }
    }

    [Test]
    public async Task TheMixesOfV1GiveWayToTheFacetsOnce()
    {
        var (rig, _) = await CreateAsync(analysed: false);
        await using var _1 = rig;
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That(await MixesAsync(rig), Is.Empty, "neither the graph nor the tags connect these artists");
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE facet_model IS NOT NULL"), Is.Zero);

        // The model was installed, and the night has heard the collection.
        foreach (var (track, title) in rig.Taste.Library.Read(c => c.Query("SELECT id, title_norm FROM track WHERE title_norm LIKE 'бит%' OR title_norm LIKE 'туман%'", r => (r.GetInt64(0), r.GetString(1)))))
        {
            var fog = title.StartsWith("туман", StringComparison.Ordinal);
            await rig.Taste.SoundAsync(track, TasteRig.Near(fog ? 0 : 3, (int)track), fog ? "Rock---Shoegaze" : "Electronic---Techno");
        }

        rig.At(3, 3, 12);
        await rig.Service.RunDueAsync(ahead: true);
        var states = await MixesAsync(rig);

        Assert.That(states.Select(s => s.FirstBySound), Is.All.True);
        Assert.That(states.Select(s => s.Subtitle!.Split(" · ")[0]).Distinct(), Is.EquivalentTo(new[] { "Shoegaze", "Techno" }));
    }

    [Test]
    public async Task ATrackThatWasNotAnalysedGoesWithItsArtist()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;
        var fresh = await rig.Taste.TrackAsync("Новая", "Туман 1");
        await rig.Taste.ListenAsync(fresh, ago: TimeSpan.FromDays(3));
        for (var i = 0; i < 4; i++)
        {
            await rig.Taste.ListenAsync(fresh, ago: TimeSpan.FromDays(9 + i));
        }

        // A theme goes round in some days.
        var found = new HashSet<string>();
        for (var day = 3; day <= 7; day++)
        {
            rig.At(3, day, 12);
            await rig.Service.RunDueAsync(ahead: true);
            foreach (var state in await MixesAsync(rig))
            {
                if (EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value)).Contains(fresh))
                {
                    found.Add(state.Subtitle!.Split(" · ")[0]);
                }
            }
        }

        Assert.That(found, Is.EqualTo(new[] { "Shoegaze" }));
    }

    [Test]
    public async Task TheReasonInAMixNamesATrackThatSoundsAlike()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;
        var unheard = new List<long>();
        for (var i = 0; i < 20; i++)
        {
            var track = await rig.Taste.TrackAsync("Незнакомая " + i, "Незнакомец " + i);
            await rig.Taste.SoundAsync(track, TasteRig.Near(0, 500 + i));
            unheard.Add(track);
        }

        await rig.Service.RunDueAsync(ahead: true);
        var rows = new List<EditionRow>();
        foreach (var state in await MixesAsync(rig))
        {
            rows.AddRange((await rig.Store.OpenAsync(state.IssueId!.Value))!.Rows.Where(r => unheard.Contains(r.TrackId!.Value)));
        }

        // What stands at the end of a mix may be there only because it is new.
        var bySound = rows.Where(r => r.Reason!.Kind == ExplanationKind.SoundsLike).ToArray();
        Assert.That(bySound, Has.Length.GreaterThan(rows.Count / 2));
        Assert.That(rows.Except(bySound).Select(r => r.Reason!.Kind), Is.All.EqualTo(ExplanationKind.Exploring));
        Assert.That(bySound.Select(r => r.Reason!.Subject), Is.All.StartsWith("Туман "));
    }

    private static TrackCandidate[] Candidates(int from, int count, Func<int, long[]> artists) =>
        Enumerable.Range(from, count).Select(i => new TrackCandidate(i, i, artists(i))).ToArray();

    private static float[] Direction(params (int Axis, float Value)[] parts)
    {
        var vector = new float[10];
        foreach (var (axis, value) in parts)
        {
            vector[axis] = value;
        }

        return vector;
    }

    [Test]
    public void AFacetTooSmallForAMixGivesItsTracksToTheNearestOne()
    {
        float[][] centers = [Direction((0, 1)), Direction((1, 1)), Direction((0, 0.6f), (2, 0.8f)), Direction((1, 0.6f), (3, 0.8f)), Direction((1, 0.6f), (4, 0.8f))];
        var fog = Candidates(100, 30, i => [i % 5]);
        var beat = Candidates(200, 30, i => [10 + i % 5]);
        var solo = Candidates(300, 12, _ => [99]);
        var few = Candidates(400, 14, i => [20 + i % 3]);

        // Twenty tracks of three artists by the first one, but X sings on sixteen of them: the quota of X leaves fourteen.
        var duets = Candidates(500, 20, i => i < 508 ? [30, 33] : i < 516 ? [31, 33] : [32]);

        var groups = EditionGenerators.GatherFacets([.. new[] { fog, beat, solo, few, duets }.Select((tracks, facet) => (facet, GenreFamily.Rock, tracks))], centers, [1, 1, 1, 1, 1]);

        Assert.That(groups.Select(g => g.Facet), Is.EqualTo(new[] { 0, 1 }), "neither twelve tracks of one artist, nor fourteen of three, nor fourteen within the quotas make a mix");
        Assert.That(groups[0].Tracks, Is.EquivalentTo(fog.Concat(solo)), "the single artist sounds nearest to the first facet");
        Assert.That(groups[1].Tracks, Is.EquivalentTo(beat.Concat(few).Concat(duets)));
        Assert.That(EditionGenerators.GatherFacets([(2, GenreFamily.Rock, solo), (3, GenreFamily.Rock, few), (4, GenreFamily.Rock, duets)], centers, [1, 1, 1, 1, 1]), Is.Empty,
            "without a facet that makes a mix there is none");
    }

    [Test]
    public void EveryFacetThatCanFillAMixIsOneToChooseFrom()
    {
        // Six facets of rock fill a mix each; fifteen tracks of jazz make a short one, too few for a mix by the rules of v1.
        var centers = Enumerable.Range(0, 7).Select(i => Direction((i, 1))).ToArray();
        var groups = Enumerable.Range(0, 6).Select(f => (Facet: f, Family: GenreFamily.Rock, Tracks: Candidates(100 * (f + 1), 30, i => [10 * f + i % 5]))).ToList();
        var jazz = Candidates(700, 15, i => [70 + i % 3]);
        groups.Add((6, GenreFamily.Jazz, jazz));

        var mixes = EditionGenerators.GatherFacets(groups, centers, [6, 5, 4, 3, 2, 1, 1]);

        Assert.That(mixes.Select(m => (m.Facet, m.Family)), Is.EqualTo(new[] { (0, GenreFamily.Rock), (1, GenreFamily.Rock), (2, GenreFamily.Rock), (3, GenreFamily.Rock),
            (4, GenreFamily.Rock), (5, GenreFamily.Rock), (6, GenreFamily.Jazz) }), "more than there are places: the days share them");
        Assert.That(mixes[^1].Tracks, Is.EquivalentTo(jazz));
    }

    // Tracks of one artist in a direction of their own; with listens they are liked, and twelve of them give the facet «Bop».
    private static async Task<List<long>> BopAsync(EditionRig rig, string artist, int from, int count, int listens)
    {
        var result = new List<long>();
        for (var i = from; i < from + count; i++)
        {
            var track = await rig.Taste.TrackAsync($"{artist} {i}", artist);
            await rig.Taste.SoundAsync(track, TasteRig.Near(6, i), "Jazz---Bop");
            for (var j = 0; j < listens; j++)
            {
                await rig.Taste.ListenAsync(track, ago: TimeSpan.FromDays(10 + j));
            }

            result.Add(track);
        }

        return result;
    }

    [Test]
    public async Task RapDubstepAndClassicalThatSoundTheSameMakeMixesOfTheirOwn()
    {
        // The examples of the owner: no dubstep in the rap and no classical music in the electronic one, here with the very same vectors.
        var rig = await EditionRig.CreateAsync(_worker);
        await using var _ = rig;
        await rig.WarmUpAsync();
        var kinds = new Dictionary<string, List<long>>();
        foreach (var (artist, style) in new[] { ("Рэп", "Hip Hop---Trap"), ("Дабстеп", "Electronic---Dubstep"), ("Хор", "Classical---Choral") })
        {
            var tracks = await rig.Taste.LikedAsync(artist, 0, 20, style);
            for (var i = 20; i < 80; i++)
            {
                tracks.Add(await rig.Taste.TrackAsync($"{artist} {i}", $"{artist} {i % 5}"));
                await rig.Taste.SoundAsync(tracks[^1], TasteRig.Near(0, i), style);
            }

            kinds[artist] = tracks;
        }

        await rig.Service.RunDueAsync(ahead: true);
        var mixes = await MixesAsync(rig);

        var kindsOfMixes = new List<string>();
        foreach (var state in mixes)
        {
            var tracks = EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value));
            var kind = kinds.Single(k => k.Value.Contains(tracks[0])).Key;
            Assert.That(tracks, Is.SubsetOf(kinds[kind]), $"{state.Title} is {kind} only");
            kindsOfMixes.Add(kind);
        }

        Assert.That(kindsOfMixes.Distinct(), Is.EquivalentTo(kinds.Keys), "every kind has a mix");
        Assert.That(mixes.Where(m => kindsOfMixes[Array.IndexOf(mixes, m)] == "Хор").Select(m => m.Subtitle), Is.All.StartsWith("Choral · "),
            "the label is of the kind of the mix");
    }

    [Test]
    public async Task AnArtistOfTwoKindsOfMusicGivesTheTracksThatWereNotAnalysedToTheMixOfTheirKind()
    {
        // Five artists play rap and techno; of each artist twenty more tracks were not analysed, tagged rap or dubstep.
        var rig = await EditionRig.CreateAsync(_worker);
        await using var _ = rig;
        await rig.WarmUpAsync();
        var analysed = new Dictionary<string, List<long>>();
        foreach (var (direction, style) in new[] { (0, "Hip Hop---Trap"), (3, "Electronic---Techno") })
        {
            analysed[style] = [];
            for (var i = 0; i < 30; i++)
            {
                var track = await rig.Taste.TrackAsync($"{style} {i}", $"Двойной {i % 5}");
                await rig.Taste.SoundAsync(track, TasteRig.Near(direction, i), style);
                await rig.Taste.ListenAsync(track, ago: TimeSpan.FromDays(10));
                await rig.Taste.ListenAsync(track, ago: TimeSpan.FromDays(11));
                analysed[style].Add(track);
            }
        }

        var tagged = new Dictionary<string, List<long>> { ["рэп"] = [], ["дабстеп"] = [] };
        foreach (var tag in tagged.Keys)
        {
            for (var i = 0; i < 10; i++)
            {
                tagged[tag].Add(await rig.Taste.TrackAsync($"{tag} {i}", $"Двойной {i % 5}", [tag]));
            }
        }

        await rig.Service.RunDueAsync(ahead: true);
        var rows = new List<long[]>();
        foreach (var state in await MixesAsync(rig))
        {
            rows.Add(EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value)));
        }

        Assert.That(rows, Has.Count.GreaterThanOrEqualTo(2));
        foreach (var mix in rows)
        {
            var rap = mix.Intersect(analysed["Hip Hop---Trap"]).Any();
            Assert.That(mix.Intersect(rap ? [.. analysed["Electronic---Techno"], .. tagged["дабстеп"]] : [.. analysed["Hip Hop---Trap"], .. tagged["рэп"]]), Is.Empty);
        }

        Assert.That(rows.SelectMany(m => m).Intersect(tagged["дабстеп"]), Is.Not.Empty, "they come into the techno mix");
    }

    [Test]
    public async Task AKindOfMusicThatWasNotAnalysedStillHasAMixOfItsOwn()
    {
        // Shoegaze and techno were analysed; the rap of five loved artists was not, it is only tagged.
        var (rig, tastes) = await CreateAsync();
        await using var _1 = rig;
        var rap = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            rap.AddRange(await rig.ArtistAsync($"Рэпер {i}", 10, 2, "рэп"));
        }

        await rig.Service.RunDueAsync(ahead: true);
        var mixes = new List<(EditionState State, long[] Tracks)>();
        foreach (var state in await MixesAsync(rig))
        {
            mixes.Add((state, EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value))));
        }

        var own = mixes.Where(m => m.Tracks.Intersect(rap).Any()).ToArray();
        Assert.That(own, Has.Length.EqualTo(1), "a mix by the rules of v1 beside the ones by the sound");
        Assert.That(own[0].Tracks, Is.SubsetOf(rap));
        Assert.That(mixes.Except(own).Select(m => m.State.Subtitle!.Split(" · ")[0]).Distinct(), Is.EquivalentTo(tastes.Keys));
        Assert.That(mixes.Select(m => m.State.FirstBySound), Is.All.True, "the day the mixes began to follow the sound");
    }

    [Test]
    public async Task AFacetOfOneArtistOfAnotherKindOfMusicStaysOutOfTheMixes()
    {
        var (rig, tastes) = await CreateAsync();
        await using var _1 = rig;
        var solo = await BopAsync(rig, "Соло", 0, 12, listens: 2);

        await rig.Service.RunDueAsync(ahead: true);
        var mixes = await MixesAsync(rig);

        Assert.That(mixes, Has.Length.GreaterThanOrEqualTo(2));
        Assert.That(mixes.Select(s => s.Subtitle), Has.None.StartsWith("Bop"), "no mix of one artist");
        foreach (var state in mixes)
        {
            var tracks = EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value));
            Assert.That(tracks.Intersect(solo), Is.Empty, $"{state.Subtitle}: jazz goes into neither shoegaze nor techno, however near it sounds");
            Assert.That(tracks, Is.SubsetOf(tastes["Shoegaze"]).Or.SubsetOf(tastes["Techno"]));
        }
    }

    [Test]
    public async Task AMixOfAFacetOfFewArtistsComesOutAgainTheNextDay()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;

        // Twenty tracks of A, twelve of them liked, and five each of B and C: the quota leaves twenty, the first mix takes fifteen.
        await BopAsync(rig, "Соло", 0, 12, listens: 2);
        await BopAsync(rig, "Соло", 12, 8, listens: 0);
        await BopAsync(rig, "Бас", 20, 5, listens: 0);
        await BopAsync(rig, "Ветер", 25, 5, listens: 0);

        await rig.Service.RunDueAsync(ahead: true);
        var first = (await MixesAsync(rig)).Single(s => s.Subtitle!.StartsWith("Bop", StringComparison.Ordinal));
        Assert.That(EditionRig.Tracks(await rig.Store.OpenAsync(first.IssueId!.Value)), Has.Length.GreaterThanOrEqualTo(EditionGenerators.MixMinimum));

        rig.At(3, 2, 12);
        await rig.Service.RunDueAsync(ahead: true);
        var next = (await MixesAsync(rig)).Single(s => s.Subtitle!.StartsWith("Bop", StringComparison.Ordinal));
        Assert.That(next.IssueId, Is.Not.Null.And.Not.EqualTo(first.IssueId), "before, the plan saw five new tracks and the mix did not come out");
        Assert.That(next.Day, Is.EqualTo(new DateOnly(2026, 3, 2)));
        Assert.That(EditionRig.Tracks(await rig.Store.OpenAsync(next.IssueId!.Value)), Has.Length.GreaterThanOrEqualTo(EditionGenerators.MixMinimum));
    }

    // Four tastes of twenty tracks that the tags and the graph would put into one mix.
    private async Task<(EditionRig Rig, Dictionary<string, List<long>> Tastes)> CreateSmallAsync()
    {
        var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        var tastes = new Dictionary<string, List<long>>();
        foreach (var (artist, direction, style) in new[] { ("Туман", 0, "Rock---Shoegaze"), ("Бит", 3, "Electronic---Techno"), ("Труба", 6, "Jazz---Bop"), ("Хор", 9, "Classical---Choral") })
        {
            var tracks = await rig.Taste.LikedAsync(artist, direction, 10, style);
            for (var i = 10; i < 20; i++)
            {
                tracks.Add(await rig.Taste.TrackAsync($"{artist} {i}", $"{artist} {i % 5}"));
                await rig.Taste.SoundAsync(tracks[^1], TasteRig.Near(direction, i), style);
            }

            tastes[style.Split("---")[1]] = tracks;
        }

        await rig.Writer.ExecuteAsync(c => c.Execute("INSERT INTO track_genre (track_id, genre) SELECT id, 'музыка' FROM track WHERE title_norm <> 'разогрев'"));
        return (rig, tastes);
    }

    [Test]
    public async Task SmallFacetsMakeShorterMixesAndNotOneOfTheGraph()
    {
        var (rig, tastes) = await CreateSmallAsync();
        await using var _ = rig;
        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE track_vec SET state = 'pending'"));
        await rig.Service.RunDueAsync(ahead: true);
        var before = await MixesAsync(rig);
        Assert.That(before, Is.Not.Empty.And.All.Matches<EditionState>(s => !s.FirstBySound), "the rules of v1 have a mix of these");
        var old = EditionRig.Tracks(await rig.Store.OpenAsync(before[0].IssueId!.Value));
        Assert.That(tastes.Values.Count(t => t.Intersect(old).Any()), Is.GreaterThan(1), "of several tastes");

        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE track_vec SET state = 'done'"));
        rig.At(3, 3, 12);
        await rig.Service.RunDueAsync(ahead: true);
        var states = await MixesAsync(rig);

        Assert.That(states.Select(s => s.Subtitle!.Split(" · ")[0]), Is.EquivalentTo(tastes.Keys));
        foreach (var state in states)
        {
            var tracks = EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value));
            Assert.That(tracks, Has.Length.InRange(EditionGenerators.MixMinimum, 20).And.SubsetOf(tastes[state.Subtitle!.Split(" · ")[0]]));
            Assert.That(state.FirstBySound, Is.True);
        }
    }

    [Test]
    public async Task AMixThatHoldsNearlyAllItsTracksComesOutAgainAfterADayWithoutIt()
    {
        // Twenty tracks of each taste: the first editions hold so many of them that the next day has too few for another one.
        var (rig, tastes) = await CreateSmallAsync();
        await using var _ = rig;
        var days = new Dictionary<string, List<int>>();
        for (var day = 1; day <= 5; day++)
        {
            rig.At(3, day, 13);
            await rig.Service.RunDueAsync(ahead: false);
            foreach (var state in (await MixesAsync(rig)).Where(s => s.Day == new DateOnly(2026, 3, day)))
            {
                var label = state.Subtitle!.Split(" · ")[0];
                Assert.That(EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value)), Has.Length.InRange(EditionGenerators.MixMinimum, 20).And.SubsetOf(tastes[label]));
                (days.TryGetValue(label, out var list) ? list : days[label] = []).Add(day);
            }

            Assert.That(await MixesAsync(rig), Has.Length.EqualTo(4), "on the day between, the last run stays");
        }

        Assert.That(days.Keys, Is.EquivalentTo(tastes.Keys));
        Assert.That(days.Values, Is.All.EqualTo(new[] { 1, 3, 5 }));
    }

    [Test]
    public async Task ADayWithoutThePhoneIsADayWithoutAMix()
    {
        var (rig, tastes) = await CreateSmallAsync();
        await using var _ = rig;
        rig.At(3, 2, 13);
        await rig.Service.RunDueAsync(ahead: false);
        Assert.That(await MixesAsync(rig), Has.Length.EqualTo(4));

        // Nothing ran on Tuesday: on Wednesday the mixes of Monday hold back nothing.
        rig.At(3, 4, 13);
        await rig.Service.RunDueAsync(ahead: false);

        var mixes = await MixesAsync(rig);
        Assert.That(mixes.Select(s => s.Subtitle!.Split(" · ")[0]), Is.EquivalentTo(tastes.Keys));
        Assert.That(mixes.Select(s => s.Day), Is.All.EqualTo(new DateOnly(2026, 3, 4)));
    }

    [Test]
    public async Task AnEmptyGenerationDoesNotUseUpTheLineAboutTheChange()
    {
        var (rig, _) = await CreateSmallAsync();
        await using var _1 = rig;

        // Facets are there, but hardly a file is: nothing to make a mix of.
        await rig.Writer.ExecuteAsync(c =>
        {
            c.Execute("CREATE TABLE away AS SELECT * FROM track_file WHERE track_id % 10 <> 0");
            c.Execute("DELETE FROM track_file WHERE track_id % 10 <> 0");
        });
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That(rig.Count("SELECT count(*) FROM taste_facet"), Is.EqualTo(4));
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'mix'"), Is.EqualTo(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'mix' AND state = 'empty'")));

        await rig.Writer.ExecuteAsync(c => c.Execute("INSERT INTO track_file SELECT * FROM away; DROP TABLE away"));
        rig.At(3, 3, 12);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That((await MixesAsync(rig)).Select(s => s.FirstBySound), Is.Not.Empty.And.All.True);
    }

    [Test]
    public async Task TheLineAboutTheChangeDoesNotComeBackWhenTheEditionsAreForgotten()
    {
        var (rig, _) = await CreateSmallAsync();
        await using var _1 = rig;
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That((await MixesAsync(rig)).Select(s => s.FirstBySound), Is.Not.Empty.And.All.True);

        // Four months by the rules of v1, without a model: no mix by a facet is kept.
        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE track_vec SET state = 'pending'"));
        rig.At(7, 20, 12);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE facet_model IS NOT NULL"), Is.Zero);

        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE track_vec SET state = 'done'"));
        rig.At(7, 22, 12);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE facet_model IS NOT NULL"), Is.GreaterThan(0));
        Assert.That((await MixesAsync(rig)).Select(s => s.FirstBySound), Is.All.False);
    }
}
