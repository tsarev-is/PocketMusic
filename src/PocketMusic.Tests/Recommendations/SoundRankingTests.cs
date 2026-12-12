using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The sound in the ranking, the reasons it gives, the filter of the voice, and the shares of the facets in «Моё радио».
/// </summary>
public sealed class SoundRankingTests
{
    private static async Task<(TasteRig Rig, List<long> Rock)> CreateAsync()
    {
        var rig = await TasteRig.CreateAsync();
        var rock = await rig.LikedAsync("Пост-рок", 0, 40, "Rock---Post Rock");
        await rig.Facets.RebuildAsync();
        return (rig, rock);
    }

    private static async Task<long> UnheardAsync(TasteRig rig, string title, int? direction, string? artist = null)
    {
        var track = await rig.TrackAsync(title, artist ?? title);
        if (direction is { } d)
        {
            await rig.SoundAsync(track, TasteRig.Near(d, title.Length + 50));
        }

        return track;
    }

    [Test]
    public async Task WhatSoundsLikeTheLovedStandsAboveWhatDoesNot()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;

        // Two strangers without a connection or a style: only the sound tells them apart.
        var far = await UnheardAsync(rig, "Далёкая", 7);
        var near = await UnheardAsync(rig, "Близкая", 0);

        var tracks = (await rig.AskAsync(100)).Tracks.ToDictionary(t => t.Track.TrackId);

        Assert.That(tracks[near].Score, Is.GreaterThan(tracks[far].Score));
        Assert.That((tracks[near].Parts.Graph, tracks[near].Parts.Style), Is.EqualTo((tracks[far].Parts.Graph, tracks[far].Parts.Style)));
    }

    [Test]
    public async Task ATrackThatWasNotAnalysedIsStillOffered()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;
        var yesterday = await UnheardAsync(rig, "Вчерашняя", null, "Пост-рок 1");
        var far = await UnheardAsync(rig, "Далёкая", 7);

        var tracks = (await rig.AskAsync(100)).Tracks.ToDictionary(t => t.Track.TrackId);

        Assert.That(tracks[yesterday].Parts.Content, Is.Null);
        Assert.That(tracks[yesterday].Score, Is.GreaterThan(tracks[far].Score), "its artist is loved");
        Assert.That(tracks[yesterday].Reason.Kind, Is.EqualTo(ExplanationKind.FavoriteArtist));
    }

    [Test]
    public async Task WithoutAnyVectorTheOrderIsTheOneOfV1()
    {
        await using var rig = await TasteRig.CreateAsync();
        for (var i = 0; i < 50; i++)
        {
            var track = await rig.TrackAsync("Песня " + i, "Исполнитель " + i % 7, [i % 2 == 0 ? "рок" : "джаз"]);
            if (i % 3 == 0)
            {
                await rig.ListenAsync(track, ago: TimeSpan.FromDays(i + 1));
            }
        }

        await rig.Facets.RebuildAsync();
        foreach (var track in (await rig.AskAsync()).Tracks)
        {
            Assert.That(track.Score, Is.EqualTo(ScoreOfV1(track)).Within(1e-9));
        }
    }

    // At 30 % of the slider.
    private static double ScoreOfV1(RankedTrack track) => 0.3 * track.Parts.Graph + 0.3 * track.Parts.Style + 0.2 * track.Parts.Affinity + 0.15 * 0.3 * track.Parts.Novelty
        + 0.15 * 0.7 * (track.Track.Heard ? track.Parts.Affinity : 0) - 0.3 * track.Parts.Fatigue - 0.1 * (1 - track.Parts.ContextFit);

    [Test]
    public async Task WhatWasRefusedCostsATrackWithoutAVectorNothing()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;
        var seed = await rig.TrackAsync("Сид", "Сид", ["джаз"]);
        await rig.SoundAsync(seed, TasteRig.Near(7, 1));
        var unknown = await rig.TrackAsync("Без анализа", "Незнакомец", ["джаз"]);
        var known = await rig.TrackAsync("С анализом", "Другой", ["джаз"]);
        await rig.SoundAsync(known, TasteRig.Near(7, 2));
        for (var i = 0; i < 3; i++)
        {
            await rig.Reactions.ReactAsync(await UnheardAsync(rig, "Плохая" + new string('!', i), 7), TasteReaction.LessLike, RecommendationSurfaces.MyRadio);
        }

        var ranked = (await rig.AskAsync(100)).Tracks.ToDictionary(t => t.Track.TrackId);
        Assert.That(ranked[unknown].Score, Is.EqualTo(ScoreOfV1(ranked[unknown])).Within(1e-9));
        Assert.That(ranked[unknown].Parts.Refused, Is.Null);
        Assert.That(ranked[known].Parts.Refused, Is.GreaterThan(0.5), "there is something to pay for");

        var radio = (await rig.Recommender.RecommendAsync(new RecommendationRequest(RecommendationSurfaces.Radio, 100) { Seed = new(RadioSeedKind.Track, seed) })).Tracks
            .ToDictionary(t => t.Track.TrackId);
        var parts = radio[unknown].Parts;
        Assert.That(radio[unknown].Score, Is.EqualTo(0.45 * parts.Graph + 0.25 * parts.Style + 0.15 * parts.Affinity - 0.3 * parts.Fatigue).Within(1e-9));
        Assert.That(radio[known].Parts.Refused, Is.Not.Null);
    }

    [Test]
    public void EveryCandidateIsComparedWithEveryRatedTrack()
    {
        // Many tracks near the heavy facet, with much evidence; the candidate and the one track that is like it stand far from all of them.
        const int crowd = 700;
        float[] Crowd(int i) => Unit(TasteRig.Near(0, i));
        var library = Enumerable.Range(1, crowd).Select(i => new TrackCandidate(i, i, []) { Sound = new(Crowd(i)) }).ToList();
        var loved = new TrackCandidate(crowd + 1, crowd + 1, []) { Sound = new(Unit(TasteRig.Near(5, 1))) };
        library.Add(loved);
        var sums = Enumerable.Range(1, crowd).ToDictionary(i => (long)i, _ => new RecordingSums { Shared = new() { Positive = 50 } });
        sums[loved.RecordingId] = new RecordingSums { Shared = new() { Positive = 3 } };
        var profile = new TasteProfile(0, sums, new Dictionary<long, RecordingLinks>(), []);
        var facets = new[] { new TasteFacet(Unit(TasteRig.Near(0, 0)), 0.95, "Rock", [], new Dictionary<string, int>()), new TasteFacet(Unit(TasteRig.Near(9, 0)), 0.05, "Jazz", [], new Dictionary<string, int>()) };
        var taste = new SoundTaste(SoundSpace.Empty, facets, [0.95, 0.05], library, profile, []);
        var candidate = new TrackCandidate(5000, 5000, []) { Sound = new(Unit(TasteRig.Near(5, 2))) };
        var pool = Enumerable.Range(1, crowd).Select(i => new TrackCandidate(6000 + i, 6000 + i, []) { Sound = new(Crowd(crowd + i)) }).Append(candidate).ToArray();

        var score = taste.Score(pool, default)[^1]!.Value;

        Assert.That(score.Like, Is.EqualTo(loved), "the nearest loved track, however little is known of it");
        Assert.That(score, Is.EqualTo(taste.Score([candidate], default)[0]), "the others in the pool change nothing");
        Assert.That(score.Content, Is.GreaterThan(0.3), "its neighbours count as those of any other track");

        static float[] Unit(float[] vector) => SoundSpace.Normalize(vector) ? vector : throw new InvalidOperationException();
    }

    [Test]
    public async Task TheSoundOfRefusedTracksSinksAlsoOfOtherArtists()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;
        var (alike, other) = (await UnheardAsync(rig, "Похожая на плохое", 7), await UnheardAsync(rig, "Нейтральная", 9));
        for (var i = 0; i < 3; i++)
        {
            await UnheardAsync(rig, "Плохая" + new string('!', i), 7);
        }

        async Task<double> GapAsync()
        {
            var tracks = (await rig.AskAsync(100)).Tracks.ToDictionary(t => t.Track.TrackId);
            return tracks[other].Score - tracks[alike].Score;
        }

        var before = await GapAsync();
        foreach (var bad in rig.Library.Read(c => Core.Library.Data.Sql.Query(c, "SELECT t.id FROM track t JOIN recording r ON r.id = t.recording_id WHERE r.title LIKE 'Плохая%'", r => r.GetInt64(0))))
        {
            await rig.Reactions.ReactAsync(bad, TasteReaction.LessLike, RecommendationSurfaces.MyRadio);
        }

        Assert.That(await GapAsync(), Is.GreaterThan(before + 0.08));
    }

    [Test]
    public async Task EarlySkipsOfTheRadioAreRefusalsAndTheOwnersOwnAreNot()
    {
        var (rig, rock) = await CreateAsync();
        await using var _1 = rig;
        async Task<IReadOnlyList<long>> RefusedAsync() => await rig.Library.Database.ReadAsync(c => RankingData.Read(c, rig.Now.ToUnixTimeMilliseconds(), TimeSpan.Zero).Refused.Select(r => r.Recording).ToArray());
        var (automatic, own, excluded) = (await UnheardAsync(rig, "Сама", 7), await UnheardAsync(rig, "Выбрал", 7), await UnheardAsync(rig, "Не в счёт", 7));
        await rig.SkipAsync(automatic, ago: TimeSpan.FromHours(5));
        await rig.SkipAsync(own, automatic: false, ago: TimeSpan.FromHours(5));
        await rig.ListenAsync(excluded, 0.05, PlayEndReason.SkipNext, automatic: true, surface: RecommendationSurfaces.MyRadio, excluded: true);

        Assert.That(await RefusedAsync(), Is.EqualTo(new[] { rig.Recording(automatic) }));

        // The skip of a loved track is a mood, not a refusal.
        await rig.SkipAsync(rock[0]);
        Assert.That(await RefusedAsync(), Has.No.Member(rig.Recording(rock[0])));
    }

    private static Task<long[]> RefusedAsync(TasteRig rig) => rig.Library.Database.ReadAsync(c =>
        RankingData.Read(c, rig.Now.ToUnixTimeMilliseconds(), TimeSpan.Zero).Refused.Select(r => r.Recording).ToArray());

    [Test]
    public async Task ASkipIsARefusalOnlyWhereTheAppChoseTheTrack()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;
        var (album, own, radio, mix) = (await UnheardAsync(rig, "Из альбома", 7), await UnheardAsync(rig, "Из плейлиста", 7), await UnheardAsync(rig, "Из радио", 7), await UnheardAsync(rig, "Из микса", 7));
        var manual = await rig.PlaylistAsync("Дорога", [own]);
        await rig.SkipAsync(album, surface: Core.Playback.PlaybackSurfaces.Album, surfaceId: "1");
        await rig.SkipAsync(own, surface: Core.Playback.PlaybackSurfaces.Playlist, surfaceId: manual.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await rig.SkipAsync(radio, surface: RecommendationSurfaces.Radio, surfaceId: "track:1");
        Assert.That(await RefusedAsync(rig), Is.EqualTo(new[] { rig.Recording(radio) }));

        // A mix plays as a playlist: the journal knows that the app made it.
        var generated = await rig.PlaylistAsync("Микс 1", [mix], "generated", RecommendationSurfaces.Mix);
        await rig.Library.Writer.ExecuteAsync(c => Core.Library.Data.Sql.Execute(c, """
            INSERT INTO generated_issue(generator, slot, issue_date, visible_from, visible_utc, state, playlist_id, artists_json, created_at)
            SELECT 'mix', 1, '2026-03-01', '2026-03-01T04:00', 0, 'ready', id, '[]', created_at FROM playlist WHERE id = @id
            """, ("@id", generated)));
        await rig.SkipAsync(mix, surface: Core.Playback.PlaybackSurfaces.Playlist, surfaceId: generated.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.That(await RefusedAsync(rig), Is.EquivalentTo(new[] { rig.Recording(radio), rig.Recording(mix) }));
    }

    [Test]
    public async Task LessLikeThisHoldsUntilTheOwnerDoesTheOpposite()
    {
        var (rig, rock) = await CreateAsync();
        await using var _1 = rig;
        for (var i = 0; i < 12; i++)
        {
            await rig.ListenAsync(rock[0], ago: TimeSpan.FromDays(2 + i));
        }

        await rig.LikeAsync(rock[1], ago: TimeSpan.FromDays(3));
        var refused = new[] { rig.Recording(rock[0]), rig.Recording(rock[1]), rig.Recording(rock[2]), rig.Recording(rock[3]) };
        foreach (var track in rock.Take(4))
        {
            await rig.Reactions.ReactAsync(track, TasteReaction.LessLike, RecommendationSurfaces.MyRadio);
        }

        Assert.That(await RefusedAsync(rig), Is.EquivalentTo(refused), "however much it was liked before");

        rig.Library.Time.Advance(TimeSpan.FromHours(6));
        await rig.ListenAsync(rock[0], automatic: true, surface: RecommendationSurfaces.MyRadio);
        Assert.That(await RefusedAsync(rig), Is.EquivalentTo(refused), "the radio played it, not the owner");
        await rig.ListenAsync(rock[0]);
        await rig.LikeAsync(rock[2]);
        await rig.PlaylistAsync("Дорога", [rock[3]]);
        Assert.That(await RefusedAsync(rig), Is.EqualTo(new[] { refused[1] }));

        rig.Library.Time.Advance(TimeSpan.FromHours(1));
        await rig.Reactions.ReactAsync(rock[2], TasteReaction.LessLike, RecommendationSurfaces.MyRadio);
        Assert.That(await RefusedAsync(rig), Is.EquivalentTo(new[] { refused[1], refused[2] }), "the last word counts");
    }

    [Test]
    public async Task TheReasonNamesTheLovedTrackItSoundsLike()
    {
        var (rig, rock) = await CreateAsync();
        await using var _1 = rig;
        var near = await UnheardAsync(rig, "Близкая", 0);

        var reason = (await rig.AskAsync(100)).Tracks.Single(t => t.Track.TrackId == near).Reason;

        Assert.That(reason.Kind, Is.EqualTo(ExplanationKind.SoundsLike));
        Assert.That(rock, Does.Contain(reason.TrackId!.Value));
        Assert.That(reason.Subject, Does.StartWith("Пост-рок "), "the title as the library shows it");
        Assert.That(RecommendationTexts.Reason(reason), Is.EqualTo($"Похоже по звучанию на „{reason.Subject}“, {reason.Detail}"));
        Assert.That(Explanation.FromJson(reason.ToJson()), Is.EqualTo(reason));
        Assert.That(RecommendationTexts.Reason(new(ExplanationKind.TasteFacet, "Shoegaze · Dream Pop")), Is.EqualTo("Ваш вкус: Shoegaze · Dream Pop"));
        Assert.That(RecommendationTexts.Reason(new(ExplanationKind.SoundsLike, "Дорога")), Is.EqualTo("Похоже по звучанию на Дорога"));
    }

    [Test]
    public void WithoutALovedTrackNearbyTheReasonIsTheFacet()
    {
        var facet = new TasteFacet([1, 0], 1, "Shoegaze", [], new Dictionary<string, int>());
        var profile = new TasteProfile(0, new Dictionary<long, RecordingSums>(), new Dictionary<long, RecordingLinks>(), []);
        var context = new RankingContext { Profile = profile, Novelty = 0, Sound = new SoundTaste(SoundSpace.Empty, [facet], [1], [], profile, []) };

        var track = Ranker.Rank([new TrackCandidate(1, 1, []) { Sound = new([0.8f, 0.6f]) }], context).Single();

        Assert.That(track.Reason, Is.EqualTo(new Explanation(ExplanationKind.TasteFacet, "Shoegaze")));
        Assert.That(track.Facet, Is.Zero);
    }

    [Test]
    public async Task TheFilterOfTheVoiceLeavesWhatWasNotAnalysed()
    {
        await using var rig = await TasteRig.CreateAsync();
        var (sung, instrumental, unknown) = (await rig.TrackAsync("Песня", "А"), await rig.TrackAsync("Пьеса", "Б"), await rig.TrackAsync("Неизвестная", "В"));
        await rig.SoundAsync(sung, TasteRig.Near(0, 1), voice: 0.9);
        await rig.SoundAsync(instrumental, TasteRig.Near(0, 2), voice: 0.1);

        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { sung, instrumental, unknown }));
        await rig.Settings.SetAsync(RecommendationSettings.Voice, VoiceFilter.Instrumental);
        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { instrumental, unknown }));
        await rig.Settings.SetAsync(RecommendationSettings.Voice, VoiceFilter.Vocal);
        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { sung, unknown }));
    }

    [Test]
    public async Task ARareTasteHasItsPlaceAmongTwentyTracks()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.LikedAsync("Рок", 0, 60, "Rock---Post Rock", listens: 4);
        var jazz = await rig.LikedAsync("Джаз", 5, 12, "Jazz---Bop", listens: 2, ago: TimeSpan.FromDays(30));
        await rig.Facets.RebuildAsync();
        var facets = rig.Library.Read(c => FacetStore.Load(c, SoundSpace.Read(c)));
        Assert.That(facets.Where(f => f.Label == "Bop").Sum(f => f.Weight), Is.InRange(0.03, 0.12));

        var tracks = await rig.RadioAsync(60);
        var shares = rig.Library.Read(c => RankingData.Read(c, rig.Now.ToUnixTimeMilliseconds(), TimeSpan.Zero).FacetShares);
        Assert.That(facets.Select((f, i) => (f.Label, Share: shares[i])).Where(f => f.Label == "Bop").Max(f => f.Share), Is.GreaterThan(0.05));
        for (var i = 0; i + 20 <= tracks.Length; i++)
        {
            Assert.That(tracks.Skip(i).Take(20).Count(jazz.Contains), Is.InRange(1, 4), "tracks " + i + " to " + (i + 20));
        }
    }

    [Test]
    public void FacetsThatWaitForTheSameLastPlaceBeginEarlier()
    {
        // The first one has most of the taste; five small ones have not sounded yet.
        double[] shares = [0.65, 0.07, 0.07, 0.07, 0.07, 0.07];
        var balance = new FacetBalance(shares, Enumerable.Repeat<int?>(0, 10));
        var row = new List<int?>(Enumerable.Repeat<int?>(0, 10));
        var all = Enumerable.Range(0, 6).ToHashSet();
        while (row.Count < 80)
        {
            var waiting = balance.Waiting(all);
            var next = FacetBalance.Tight(waiting) > 0 ? waiting[0].Facet : (balance.Allows(0) ? 0 : Enumerable.Range(1, 5).First(k => balance.Allows(k)));
            balance.Add(next);
            row.Add(next);
        }

        for (var i = 0; i + 20 <= row.Count; i++)
        {
            var window = row.Skip(i).Take(20).ToArray();
            Assert.That(window.Distinct().Count(), Is.EqualTo(6), "at " + i);
            Assert.That(window.Count(f => f == 0), Is.LessThanOrEqualTo(13), "at " + i);
        }

        Assert.That(FacetBalance.Tight(new FacetBalance([1, 0.06], []).Waiting(new HashSet<int> { 0 })), Is.Zero, "a facet without tracks is not waited for");
        Assert.That(new FacetBalance([0.5], []).Allows(null), Is.True);
    }

    private static RankedTrack Track(long id, int? facet, params long[] artists) =>
        new(new TrackCandidate(id, id, artists), -id, new ScoreParts(0, 0, 0, 0, 0, 1), new Explanation(ExplanationKind.OwnCollection)) { Facet = facet };

    [Test]
    public void ATrackThatWouldTakeTheLastPlaceOfAFacetWaits()
    {
        // Eighteen tracks without jazz, whose only artist also has the best track of the third facet: after that one jazz could not follow.
        double[] shares = [0.4, 0.3, 0.23, 0.07];
        int?[] before = [0, 1, 2, 0, 1, 0, 2, 1, 0, 0, 1, 2, 0, 1, 0, 2, 1, 0];
        const long sole = 1;
        RankedTrack[] pool = [Track(1, 2, sole), Track(2, 2, 2), Track(3, 1, 3), Track(4, 0, 4), Track(5, 3, sole), Track(6, 3, sole)];

        var both = Diversifier.Arrange(pool, 2, balance: new FacetBalance(shares, before));
        Assert.That(both.Select(t => t.Track.TrackId), Is.EqualTo(new long[] { 2, 5 }));

        // The same when the radio is continued by one track at a time.
        var first = Diversifier.Arrange(pool, 1, balance: new FacetBalance(shares, before)).Single();
        var second = Diversifier.Arrange(pool.Where(t => t != first).ToArray(), 1, previousArtists: first.Track.ArtistIds, balance: new FacetBalance(shares, before.Append(first.Facet))).Single();
        Assert.That((first.Track.TrackId, second.Track.TrackId), Is.EqualTo((2L, 5L)));
    }

    [Test]
    public void TwoFacetsOfOneArtistAreKeptApart()
    {
        // Both small facets have only tracks of one artist; one needs a place among the next three, the other among the next four.
        double[] shares = [0.86, 0.07, 0.07];
        int?[] before = [1, 2, .. Enumerable.Repeat<int?>(0, 16)];
        RankedTrack[] pool = [Track(1, 0, 10), Track(2, 0, 11), Track(3, 0, 12), Track(4, 1, 1), Track(5, 2, 1)];

        var facets = Diversifier.Arrange(pool, 4, balance: new FacetBalance(shares, before)).Select(t => t.Facet).ToArray();

        Assert.That(facets, Is.EqualTo(new int?[] { 0, 1, 0, 2 }));
    }

    [Test]
    public void EveryTwentyTracksHaveTheRareTasteHoweverTheRadioIsContinued([Values(1, 2, 3, 20)] int step, [Values(1, 2, 3, 4, 5)] int seed)
    {
        // Jazz comes from one artist, who has the best tracks of the other facets too.
        var random = new Random(seed);
        double[] shares = [0.4, 0.3, 0.23, 0.07];
        var left = Enumerable.Range(1, 600).Select(id => random.Next(10) == 0 ? Track(id, 3, 1) : Track(id, random.Next(3), random.Next(3) == 0 ? 1 : 2 + random.Next(6))).ToList();
        var row = new List<RankedTrack>();
        while (row.Count < 100)
        {
            var next = Diversifier.Arrange(left, step, previousArtists: row.Count == 0 ? null : row[^1].Track.ArtistIds, balance: new FacetBalance(shares, row.Select(t => t.Facet)));
            Assert.That(next, Has.Count.EqualTo(step));
            row.AddRange(next);
            left.RemoveAll(next.Contains);
        }

        for (var i = 0; i + 20 <= row.Count; i++)
        {
            var window = row.Skip(i).Take(20).Select(t => t.Facet).ToArray();
            Assert.That(window.Distinct().Count(), Is.EqualTo(4), "at " + i);
        }

        Assert.That(row.Zip(row.Skip(1)).Any(p => p.First.Track.ArtistIds.Intersect(p.Second.Track.ArtistIds).Any()), Is.False);
    }
}
