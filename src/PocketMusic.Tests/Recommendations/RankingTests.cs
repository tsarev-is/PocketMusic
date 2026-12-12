using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The filters, the score, the variety and the reasons.
/// </summary>
public sealed class RankingTests
{
    [Test]
    public async Task TheRadioDoesNotRepeatATrackForFourHours()
    {
        await using var rig = await TasteRig.CreateAsync();
        var heard = await rig.TrackAsync("Слышанная", "А");
        var other = await rig.TrackAsync("Другая", "Б");
        await rig.ListenAsync(heard, ago: TimeSpan.FromHours(2), automatic: true, surface: RecommendationSurfaces.MyRadio);

        Assert.That(await rig.RadioAsync(), Is.EqualTo(new[] { other }));

        rig.Library.Time.Advance(TimeSpan.FromHours(2.1));
        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { heard, other }));
    }

    [Test]
    public async Task WhenEverythingSoundedLatelyTheCoreSaysSo()
    {
        await using var rig = await TasteRig.CreateAsync();
        Assert.That((await rig.AskAsync()).Outcome, Is.EqualTo(RecommendationOutcome.NoCandidates));

        await rig.ListenAsync(await rig.TrackAsync("Первая", "А"), ago: TimeSpan.FromHours(1));
        await rig.ListenAsync(await rig.TrackAsync("Вторая", "Б"), ago: TimeSpan.FromHours(1));

        var result = await rig.AskAsync();
        Assert.That(result.Outcome, Is.EqualTo(RecommendationOutcome.AllOnCooldown));
        Assert.That(result.Tracks, Is.Empty);
    }

    [Test]
    public async Task FatigueFallsWithinDays()
    {
        await using var rig = await TasteRig.CreateAsync();
        var yesterday = await rig.TrackAsync("Вчера", "А");
        var lastWeek = await rig.TrackAsync("Неделю назад", "А");
        await rig.TrackAsync("Между ними", "Б");
        await rig.ListenAsync(yesterday, ago: TimeSpan.FromDays(1));
        await rig.ListenAsync(lastWeek, ago: TimeSpan.FromDays(8));

        var tracks = (await rig.AskAsync()).Tracks.ToDictionary(t => t.Track.TrackId);

        Assert.That(tracks[yesterday].Parts.Fatigue, Is.EqualTo(Math.Exp(-0.5)).Within(0.01));
        Assert.That(tracks[lastWeek].Parts.Fatigue, Is.LessThan(0.05));
        Assert.That(tracks[yesterday].Score, Is.LessThan(tracks[lastWeek].Score));
    }

    [Test]
    public async Task WhatIsHiddenTrashedOrMissingIsNeverOffered()
    {
        await using var rig = await TasteRig.CreateAsync();
        var (hidden, trashed, missing, visible) = (await rig.TrackAsync("Скрытая", "А"), await rig.TrackAsync("В корзине", "Б"), await rig.TrackAsync("Без файла", "В"), await rig.TrackAsync("Видимая", "Г"));
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            """
            UPDATE track SET hidden_at = 1 WHERE id = @hidden;
            UPDATE track SET state = 'trashed', trashed_at = 1 WHERE id = @trashed;
            UPDATE file SET publish_state = 'missing' WHERE id = (SELECT file_id FROM track_file WHERE track_id = @missing);
            """,
            ("@hidden", hidden), ("@trashed", trashed), ("@missing", missing)));

        Assert.That(await rig.RadioAsync(), Is.EqualTo(new[] { visible }));
    }

    [Test]
    public async Task NeverRemovesTheTrackTheArtistWithItsGuestsAndTheStyle()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Трек", "А");
        await rig.TrackAsync("Своя", "Б");
        await rig.TrackAsync("С гостем", "В", guest: "Б");
        await rig.TrackAsync("Шансон 1", "Г", ["Chanson"]);
        var left = await rig.TrackAsync("Осталась", "А");
        var targets = (await rig.Reactions.TargetsAsync(track))!;
        await rig.Reactions.NeverAsync(targets.Track, "test", track);
        await rig.Reactions.NeverAsync(new NeverTarget(FeedbackTargetType.Artist, await rig.ArtistAsync("Б"), "Б"), "test");
        await rig.Reactions.NeverAsync(new NeverTarget(FeedbackTargetType.Style, 0, "chanson"), "test");

        Assert.That(await rig.RadioAsync(), Is.EqualTo(new[] { left }));
    }

    [Test]
    public async Task OneRecordingOfTwoEditionsIsOfferedOnceFromTheAlbum()
    {
        await using var rig = await TasteRig.CreateAsync();
        var compilation = await rig.TrackAsync("Песня", "А", release: await rig.ReleaseAsync("Сборник", "А", compilation: true));
        var album = await rig.TrackAsync("Песня", "А", release: await rig.ReleaseAsync("Альбом", "А"), recording: rig.Recording(compilation));
        await rig.TrackAsync("ПЕСНЯ", "А", durationMs: 201_500);
        var live = await rig.TrackAsync("Песня", "А", version: "live");
        var other = await rig.TrackAsync("Другая", "Б");

        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { album, other, live }), "the same names and length are one recording, a live version is another");

        await rig.ListenAsync(compilation, ago: TimeSpan.FromHours(1));
        Assert.That(await rig.RadioAsync(), Does.Not.Contain(album), "the copy rests with the one that sounded");
    }

    [Test]
    public async Task ExcludedVersionsLanguagesAndYearsAreNotOffered()
    {
        await using var rig = await TasteRig.CreateAsync();
        var studio = await rig.TrackAsync("Студия", "Группа", year: 1999);
        var live = await rig.TrackAsync("Концерт", "Другая группа", version: "live", year: 2005);
        var remix = await rig.TrackAsync("Remix", "Artist", version: "remix", year: 2010);
        var latin = await rig.TrackAsync("Song", "Band");
        var noLetters = await rig.TrackAsync("1979", "911", year: 1979);

        await rig.Settings.SetAsync(RecommendationSettings.ExcludedVersions, RecommendationSettings.Join(["live", "remix"]));
        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { studio, latin, noLetters }));

        await rig.Settings.SetAsync(RecommendationSettings.ExcludedVersions, string.Empty);
        await rig.Settings.SetAsync(RecommendationSettings.ChosenLanguages, nameof(TrackLanguage.Russian));
        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { studio, live, noLetters }), "a track whose language is not known stays");

        await rig.Settings.SetAsync(RecommendationSettings.ChosenLanguages, string.Empty);
        await rig.Settings.SetAsync(RecommendationSettings.YearFrom, 1990);
        await rig.Settings.SetAsync(RecommendationSettings.YearTo, 2006);
        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { studio, live, latin }), "a track whose year is not known stays");
        Assert.That(remix, Is.Positive);
    }

    [TestCase("Группа крови", "Кино", TrackLanguage.Russian)]
    [TestCase("Creep", "Radiohead", TrackLanguage.Latin)]
    [TestCase("Déjà vu", "Beyoncé", TrackLanguage.Latin)]
    [TestCase("Группа крови (Live)", "Kino", TrackLanguage.Russian)]
    [TestCase("Обійми", "Океан Ельзи", TrackLanguage.Other)]
    [TestCase("夜に駆ける", "YOASOBI", TrackLanguage.Other)]
    [TestCase("1979", "911", TrackLanguage.Unknown)]
    public void TheLanguageComesFromTheScriptOfTheNames(string title, string artist, TrackLanguage language) =>
        Assert.That(LanguageOf.Names(title, artist), Is.EqualTo(language));

    [Test]
    public async Task TheSliderMovesTheKnownAndTheNew()
    {
        await using var rig = await TasteRig.CreateAsync();
        var loved = await rig.TrackAsync("Любимая", "Свои");
        var unknown = await rig.TrackAsync("Неизвестная", "Чужие");
        await rig.LikeAsync(loved, TimeSpan.FromDays(10));
        await rig.ListenAsync(loved, ago: TimeSpan.FromDays(9));

        async Task<double> LeadAsync(int novelty)
        {
            await rig.Settings.SetAsync(RecommendationSettings.Novelty, novelty);
            var tracks = (await rig.AskAsync()).Tracks.ToDictionary(t => t.Track.TrackId);
            return tracks[loved].Score - tracks[unknown].Score;
        }

        var familiar = await LeadAsync(0);
        Assert.That(familiar, Is.Positive);
        Assert.That(await LeadAsync(100), Is.LessThan(familiar - 0.2));
        Assert.That((await rig.AskAsync()).Tracks.Single(t => t.Track.TrackId == unknown).Parts.Novelty, Is.EqualTo(1));
    }

    [Test]
    public async Task TheSameDataGiveTheSameOrder()
    {
        await using var rig = await TasteRig.CreateAsync();
        for (var i = 0; i < 30; i++)
        {
            var track = await rig.TrackAsync("Песня " + i, "Группа " + i % 7, [i % 2 == 0 ? "Rock" : "Pop"]);
            if (i % 3 == 0)
            {
                await rig.ListenAsync(track, ago: TimeSpan.FromDays(i + 1));
            }
        }

        var first = await rig.RadioAsync();
        Assert.That(await rig.RadioAsync(), Is.EqualTo(first).And.Not.Empty);
    }

    [Test]
    public async Task PopularityDoesNotChangeAScore()
    {
        await using var rig = await TasteRig.CreateAsync();
        var popular = await rig.TrackAsync("Первая", "А", ["Rock"]);
        var rare = await rig.TrackAsync("Вторая", "Б", ["Rock"]);
        await rig.Exposures.QueuedAsync("old", RecommendationSurfaces.MyRadio, 0,
        [
            new("youtube", 0, null, null, popular, Popularity: new("YouTubeMusic", 1_000_000_000)),
            new("youtube", 0, null, null, rare, Popularity: new("YouTubeMusic", 3)),
        ]);

        var tracks = (await rig.AskAsync()).Tracks;

        Assert.That(tracks[0].Score, Is.EqualTo(tracks[1].Score));
        Assert.That(typeof(TrackCandidate).GetProperties().Concat(typeof(ScoreParts).GetProperties()).Select(p => p.Name),
            Has.None.Contains("Popular"));
    }

    [Test]
    public async Task TwoTracksOfOneArtistNeverStandInARowAndTheListGetsShorter()
    {
        await using var rig = await TasteRig.CreateAsync();
        var loved = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            loved.Add(await rig.TrackAsync("Любимая " + i, "Свои"));
            await rig.LikeAsync(loved[^1], TimeSpan.FromDays(1));
        }

        var other = await rig.TrackAsync("Чужая", "Чужие");

        var radio = await rig.RadioAsync();
        Assert.That(radio, Has.Length.EqualTo(3));
        Assert.That(radio[1], Is.EqualTo(other));
        Assert.That(new[] { radio[0], radio[2] }, Is.SubsetOf(loved));

        var waits = await rig.Recommender.RecommendAsync(new RecommendationRequest(RecommendationSurfaces.MyRadio, 5) { PreviousTrackId = loved[0], Except = [other, loved[0]] });
        Assert.That(waits.Outcome, Is.EqualTo(RecommendationOutcome.OnlySameArtist));
    }

    [Test]
    public void QuotasOfArtistsAndAlbumsAreKept()
    {
        RankedTrack Track(long id, long artist, long album) => new(new TrackCandidate(id, id, [artist]) { ReleaseId = album }, -id, new(0, 0, 0, 0, 0, 1), new(ExplanationKind.Exploring));
        var ranked = Enumerable.Range(1, 30).Select(i => Track(i, i % 3, i % 6)).ToArray();

        var list = Diversifier.Arrange(ranked, 20, perArtist: 4, perAlbum: 3);

        Assert.That(list, Has.Count.EqualTo(12));
        Assert.That(list.GroupBy(t => t.Track.ArtistIds[0]).Select(g => g.Count()), Is.All.EqualTo(4));
        Assert.That(list.GroupBy(t => t.Track.ReleaseId).Select(g => g.Count()), Is.All.LessThanOrEqualTo(3));
        Assert.That(list.Zip(list.Skip(1)), Is.All.Matches<(RankedTrack First, RankedTrack Second)>(p => p.First.Track.ArtistIds[0] != p.Second.Track.ArtistIds[0]));
    }

    [Test]
    public async Task AnArtistOfAnotherTimeOrOutputFitsLess()
    {
        await using var rig = await TasteRig.CreateAsync();
        rig.Library.Time.Advance(TimeSpan.FromHours(1));
        var noon = await rig.TrackAsync("Дневная", "День");
        var night = await rig.TrackAsync("Ночная", "Ночь");
        for (var week = 1; week <= 6; week++)
        {
            await rig.ListenAsync(noon, ago: TimeSpan.FromDays(7 * week), route: EventRoute.Speaker);
            await rig.ListenAsync(night, ago: TimeSpan.FromDays(7 * week) + TimeSpan.FromHours(10), route: EventRoute.BtHeadphones);
        }

        var tracks = (await rig.Recommender.RecommendAsync(new RecommendationRequest(RecommendationSurfaces.MyRadio, 10) { Route = EventRoute.Speaker })).Tracks
            .ToDictionary(t => t.Track.TrackId);

        Assert.That(tracks[noon].Parts.ContextFit, Is.EqualTo(1));
        Assert.That(tracks[night].Parts.ContextFit, Is.LessThan(0.6));
    }

    [Test]
    public async Task TheMainReasonIsTheLargestPartWithEvidence()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.ArtistAsync("Сосед", ArtistGraphTests.Mbid(2));
        await rig.ArtistAsync("Любимые", ArtistGraphTests.Mbid(1));
        var loved = await rig.TrackAsync("Любимая", "Любимые", ["Синти-поп"]);
        var neighbour = await rig.TrackAsync("Соседняя", "Сосед");
        var style = await rig.TrackAsync("По стилю", "Похожие", ["синти-поп"]);
        var blank = await rig.TrackAsync("Без связей", "Неизвестные");
        await rig.LikeAsync(loved, TimeSpan.FromDays(5));
        await rig.ListenAsync(loved, ago: TimeSpan.FromDays(4));
        await ArtistGraphTests.EdgeAsync(rig, new ArtistEdge(ArtistGraph.Node(ArtistGraphTests.Mbid(1)), ArtistGraph.Node(ArtistGraphTests.Mbid(2)), ArtistEdgeKind.Similar, 1));

        var reasons = (await rig.AskAsync()).Tracks.ToDictionary(t => t.Track.TrackId, t => t.Reason);

        Assert.Multiple(() =>
        {
            Assert.That(reasons[neighbour], Is.EqualTo(new Explanation(ExplanationKind.ListenersAlsoPlay, "Любимые", "Сосед")));
            Assert.That(reasons[style].Kind, Is.EqualTo(ExplanationKind.SimilarTo));
            Assert.That(reasons[style].Subject, Is.EqualTo("Любимые"));
            Assert.That(reasons[blank], Is.EqualTo(new Explanation(ExplanationKind.Exploring, null, "Неизвестные")));
            Assert.That(reasons[loved].Kind, Is.EqualTo(ExplanationKind.FavoriteArtist).Or.EqualTo(ExplanationKind.FavoriteTrack));
            Assert.That(reasons.Values.Select(r => Explanation.FromJson(r.ToJson())), Is.EqualTo(reasons.Values), "the reason is saved with the list");
        });
        Assert.That(Explanation.FromJson(null), Is.Null);
        Assert.That(Explanation.FromJson("""{"Kind":"FromTheFuture"}"""), Is.Null);
    }

    [Test]
    public void TiesStandInTheMiddleOfTheirPercentile()
    {
        Assert.That(Ranker.Percentiles([1, 2, 2, 3]), Is.EqualTo(new[] { 0, 0.5, 0.5, 1 }));
        Assert.That(Ranker.Percentiles([7]), Is.EqualTo(new[] { 0.5 }));
    }

    [Test]
    public async Task AFinishedListenRaisesTheReleaseAndTheStyle()
    {
        await using var rig = await TasteRig.CreateAsync();
        var release = await rig.ReleaseAsync("Альбом", "А");
        var track = await rig.TrackAsync("Песня", "А", ["Rock"], release: release);
        await rig.ListenAsync(track);

        var profile = await rig.Affinities.LoadAsync();

        Assert.That(profile.Style("rock").Value, Is.GreaterThan(0.5));
        Assert.That(profile.Release(release, [await rig.ArtistAsync("А")]).Value, Is.GreaterThan(profile.Artist(await rig.ArtistAsync("А")).Value));
        Assert.That(profile.Style("jazz"), Is.EqualTo(Affinity.Neutral));
    }

    [Test]
    public async Task ListeningThatIsNotCountedMakesNothingFamiliarAndTiresNothing()
    {
        await using var rig = await TasteRig.CreateAsync();
        var tracks = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            tracks.Add(await rig.TrackAsync("Песня " + i, "Группа " + i, ["Rock"]));
        }

        var sleep = await rig.PlaylistAsync("Для сна", [tracks[1]]);
        await new PlaylistService(rig.Library.Writer, rig.Library.Time).SetExcludedAsync(sleep, true);
        async Task<(long Track, double Score, Explanation Reason)[]> RankingAsync() =>
            (await rig.AskAsync()).Tracks.Select(t => (t.Track.TrackId, t.Score, t.Reason)).ToArray();
        var before = await RankingAsync();

        var recent = await rig.ListenAsync(tracks[0], ago: TimeSpan.FromHours(6), excluded: true);
        await rig.ListenAsync(tracks[1], ago: TimeSpan.FromHours(5), surface: "playlist", surfaceId: sleep.ToString(CultureInfo.InvariantCulture));

        Assert.That(await RankingAsync(), Is.EqualTo(before), "no track became known, no artist heard, nothing tired");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE play_event SET started_at_utc = started_at_utc + 10800000 WHERE id = @id", ("@id", recent)));
        Assert.That((await RankingAsync()).Select(t => t.Track), Is.EquivalentTo(tracks.Skip(1)), "it still sounded three hours ago");
    }

    [Test]
    public async Task ACopyOutsideOfTheRequestStillRestsAndStillTakesThePlace()
    {
        await using var rig = await TasteRig.CreateAsync();
        var album = await rig.TrackAsync("Песня", "А");
        var single = await rig.TrackAsync("Песня", "А", durationMs: 201_000);
        var other = await rig.TrackAsync("Другая", "Б");
        Assert.That(rig.Recording(album), Is.Not.EqualTo(rig.Recording(single)));
        async Task<long[]> AskAsync(RecommendationRequest request) => (await rig.Recommender.RecommendAsync(request)).Tracks.Select(t => t.Track.TrackId).ToArray();

        Assert.That(await AskAsync(new(RecommendationSurfaces.Mix, 10) { Except = [album] }), Is.EqualTo(new[] { other }), "its copy is already in the queue");

        await rig.ListenAsync(album, ago: TimeSpan.FromHours(1));
        Assert.That(await AskAsync(new(RecommendationSurfaces.Mix, 10) { Among = new HashSet<long> { single, other } }), Is.EqualTo(new[] { other }), "its copy sounded an hour ago");
        Assert.That((await rig.Recommender.RecommendAsync(new(RecommendationSurfaces.Mix, 10) { Among = new HashSet<long> { single } })).Outcome, Is.EqualTo(RecommendationOutcome.AllOnCooldown));
    }

    [TestCase("rus", "Latn", TrackLanguage.Russian)]
    [TestCase("rus", "Cyrl", TrackLanguage.Russian)]
    [TestCase("eng", null, TrackLanguage.Latin)]
    [TestCase("jpn", "Latn", TrackLanguage.Other)]
    [TestCase("ukr", "Cyrl", TrackLanguage.Other)]
    [TestCase("srp", "Latn", TrackLanguage.Latin)]
    [TestCase("eng", "Cyrl", null)]
    [TestCase("mul", "Latn", null)]
    [TestCase("zxx", null, null)]
    [TestCase(null, "Cyrl", null)]
    public void TheLanguageOfAReleaseIsTakenWhenItIsCertain(string? language, string? script, TrackLanguage? expected) =>
        Assert.That(LanguageOf.Release(language, script), Is.EqualTo(expected));

    [Test]
    public async Task TheLanguageOfTheReleaseWinsOverTheLettersOfTheTags()
    {
        await using var rig = await TasteRig.CreateAsync();
        async Task<long> OfReleaseAsync(string title, string artist, int number)
        {
            var release = await rig.ReleaseAsync("Альбом " + number, artist);
            await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE release SET mbid = @mbid WHERE id = @id", ("@mbid", ArtistGraphTests.Mbid(number)), ("@id", release)));
            return await rig.TrackAsync(title, artist, release: release);
        }

        var transliterated = await OfReleaseAsync("Gruppa krovi", "Kino", 1);
        var mixed = await OfReleaseAsync("Песня", "Группа", 2);
        var english = await OfReleaseAsync("Song", "Band", 3);
        var unknown = await OfReleaseAsync("Tune", "Crew", 4);
        var cache = new MetadataCache(rig.Library.Writer, rig.Library.Time, NullLogger<MetadataCache>.Instance);
        Task AnswerAsync(int number, string text) => cache.PutAsync("musicbrainz", "release:" + ArtistGraphTests.Mbid(number), "{\"id\":\"x\"" + text + "}", TimeSpan.FromDays(30));
        await AnswerAsync(1, ",\"text-representation\":{\"language\":\"eng\",\"script\":\"Latn\"}");
        await AnswerAsync(1, ",\"text-representation\":{\"language\":\"rus\",\"script\":\"Latn\"}");
        await AnswerAsync(2, ",\"text-representation\":{\"language\":\"mul\",\"script\":\"Cyrl\"}");
        await AnswerAsync(3, ",\"text-representation\":{\"language\":\"eng\",\"script\":null}");
        await AnswerAsync(4, string.Empty);
        await cache.DeleteAsync("musicbrainz", "release:" + ArtistGraphTests.Mbid(1));

        await rig.Settings.SetAsync(RecommendationSettings.ChosenLanguages, nameof(TrackLanguage.Russian));
        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { transliterated, mixed }), "the letters decide where the release is in several languages");
        await rig.Settings.SetAsync(RecommendationSettings.ChosenLanguages, nameof(TrackLanguage.Latin));
        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { english, unknown }));
    }

    [Test]
    public async Task AKnownTrackWithoutEvidenceIsNotCalledNew()
    {
        await using var rig = await TasteRig.CreateAsync();
        var known = await rig.TrackAsync("Знакомая", "А");
        await rig.TrackAsync("Другая", "Б");
        await rig.SkipAsync(known, second: 110, ago: TimeSpan.FromDays(3));
        await rig.Settings.SetAsync(RecommendationSettings.Novelty, 0);

        var reason = (await rig.AskAsync()).Tracks.Single(t => t.Track.TrackId == known).Reason;

        Assert.That(reason, Is.EqualTo(new Explanation(ExplanationKind.OwnCollection, Artist: "А")));
        Assert.That(RecommendationTexts.Reason(reason), Is.EqualTo("Из вашей коллекции"));
        Assert.That(RecommendationTexts.Evidence(reason), Does.Not.Contain("не слушали"));
    }

    [Test]
    public async Task ANewRequestOfTheRadioTakesThePlaceOfTheOneBeforeIt()
    {
        await using var rig = await TasteRig.CreateAsync();
        for (var i = 0; i < 300; i++)
        {
            await rig.TrackAsync("Песня " + i, "Группа " + i, ["Rock"]);
        }

        var radio = Enumerable.Range(0, 8).Select(_ => rig.AskAsync()).ToArray();
        var mixes = Enumerable.Range(0, 3).Select(_ => rig.AskAsync(surface: RecommendationSurfaces.Mix)).ToArray();

        Assert.That((await radio[^1]).Tracks, Has.Count.EqualTo(50));
        foreach (var old in radio[..^1])
        {
            Assert.That(async () => await old, Throws.InstanceOf<OperationCanceledException>(), "only the last answer fills the queue");
        }

        foreach (var mix in mixes)
        {
            Assert.That((await mix).Tracks, Has.Count.EqualTo(50), "every list is made");
        }
    }

    [Test]
    public void TheRankingStopsInTheMiddle()
    {
        using var stop = new CancellationTokenSource();
        var explained = 0;
        IEnumerable<string> Styles()
        {
            if (++explained == 10)
            {
                stop.Cancel();
            }

            yield break;
        }

        var tracks = Enumerable.Range(1, 1000).Select(i => new TrackCandidate(i, i, [i]) { Styles = new Watched(Styles) }).ToArray();
        var context = new RankingContext { Profile = new TasteProfile(0, new Dictionary<long, RecordingSums>(), new Dictionary<long, RecordingLinks>(), []) };

        Assert.That(() => Ranker.Rank(tracks, context, stop.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(explained, Is.EqualTo(10));
    }

    private sealed class Watched(Func<IEnumerable<string>> read) : IReadOnlyList<string>
    {
        public int Count => 0;

        public string this[int index] => throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<string> GetEnumerator() => read().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
