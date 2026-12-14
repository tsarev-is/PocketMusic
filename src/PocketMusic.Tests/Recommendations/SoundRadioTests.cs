using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The radio by the sound, how its seed moves within a session, and «Моё радио» of a mood.
/// </summary>
public sealed class SoundRadioTests
{
    private const string List = "radio:1";

    private static Task<RecommendationResult> AskAsync(TasteRig rig, RadioSeed seed, int count = 10, params long[] session) =>
        rig.Recommender.RecommendAsync(new RecommendationRequest(seed.Surface, count) { Seed = seed, Except = session, Session = session, SessionLists = [List] });

    // A radio goes by the sound once the taste has facets. These sound like nothing else in the tests.
    private static async Task LikeElsewhereAsync(TasteRig rig)
    {
        await rig.LikedAsync("Любимое", 12, 40, "Rock---Post Rock");
        Assert.That(await rig.Facets.RebuildAsync(), Is.EqualTo(4));
    }

    [Test]
    public async Task ASeededRadioRefillsAfterFinishingAndSkippingStreams()
    {
        await using var rig = await TasteRig.CreateAsync();
        var seed = await rig.TrackAsync("Seed", "Band");
        var next = await rig.TrackAsync("Next", "Other");
        await rig.SoundAsync(seed, TasteRig.Near(0, 1));
        await rig.SoundAsync(next, TasteRig.Near(0, 2));
        await LikeElsewhereAsync(rig);
        var accepted = await rig.NetworkTrackAsync("Accepted", "First");
        var skipped = await rig.NetworkTrackAsync("Skipped", "Second");
        await rig.ListenAsync(accepted, automatic: true, ago: TimeSpan.FromMinutes(5), surface: RecommendationSurfaces.Radio, session: "now", list: List);
        await rig.SkipAsync(skipped, surface: RecommendationSurfaces.Radio, session: "now", list: List);

        var refill = await AskAsync(rig, new(RadioSeedKind.Track, seed), 5, seed, accepted, skipped);

        Assert.That(refill.Tracks.Select(t => t.Track.TrackId), Does.Contain(next));
        var session = rig.Library.Read(c => SeedSound.ReadSession(c, [List], rig.Now.ToUnixTimeMilliseconds()));
        Assert.That(session.Accepted, Is.EqualTo(new[] { accepted }));
        Assert.That(session.Skipped, Is.EqualTo(new[] { skipped }));
    }

    [Test]
    public async Task ARadioOfATrackFindsStrangersThatSoundLikeIt()
    {
        await using var rig = await TasteRig.CreateAsync();
        var seed = await rig.TrackAsync("Дорога", "Известный");
        await rig.SoundAsync(seed, TasteRig.Near(0, 1), voice: 0.05);
        var alike = new List<long>();
        for (var i = 0; i < 8; i++)
        {
            alike.Add(await rig.TrackAsync("Похожая " + i, "Незнакомец " + i));
            await rig.SoundAsync(alike[^1], TasteRig.Near(0, 10 + i));
            await rig.SoundAsync(await rig.TrackAsync("Другая " + i, "Прочий " + i), TasteRig.Near(7, i));
        }

        Assert.That((await AskAsync(rig, new(RadioSeedKind.Track, seed), 20)).Outcome, Is.EqualTo(RecommendationOutcome.NothingSimilar), "the radio of v1 until the taste has facets");
        await LikeElsewhereAsync(rig);
        var result = await AskAsync(rig, new(RadioSeedKind.Track, seed), 20);

        Assert.That(result.Outcome, Is.EqualTo(RecommendationOutcome.Ready));
        Assert.That(result.Tracks.Select(t => t.Track.TrackId).Where(id => id != seed), Is.EquivalentTo(alike), "no connection in the graph, no common style");
        var reason = result.Tracks.First(t => t.Track.TrackId != seed).Reason;
        Assert.That(reason with { Artist = null }, Is.EqualTo(new Explanation(ExplanationKind.SoundsLike, "Дорога", null, "Известный", seed)));
        Assert.That(RecommendationTexts.Reason(reason), Is.EqualTo("Похоже по звучанию на „Дорога“, Известный"));
    }

    [Test]
    public async Task TheSeedOfAnAlbumIsItsMiddleAndAnUnanalysedOneWorksAsBefore()
    {
        await using var rig = await TasteRig.CreateAsync();
        var release = await rig.ReleaseAsync("Альбом", "Группа");
        var own = new[] { await rig.TrackAsync("Первая", "Группа", ["рок"], release: release), await rig.TrackAsync("Вторая", "Группа", ["рок"], release: release) };
        var (near, styled) = (await rig.TrackAsync("Близкая", "А"), await rig.TrackAsync("По стилю", "Б", ["рок"]));
        await rig.SoundAsync(near, TasteRig.Near(0, 5));
        var seed = new RadioSeed(RadioSeedKind.Album, release);

        var before = await AskAsync(rig, seed);
        Assert.That(before.Tracks.Select(t => t.Track.TrackId), Does.Contain(styled).And.Not.Contain(near));
        Assert.That(before.Tracks.Select(t => t.Parts.Content), Is.All.Null);

        await rig.SoundAsync(own[0], TasteRig.Near(0, 1));
        await rig.SoundAsync(own[1], TasteRig.Near(0, 2));
        var without = await AskAsync(rig, seed);
        Assert.That(without.Tracks.Select(t => (t.Track.TrackId, t.Score)), Is.EqualTo(before.Tracks.Select(t => (t.Track.TrackId, t.Score))), "vectors alone change nothing");
        await LikeElsewhereAsync(rig);
        Assert.That((await AskAsync(rig, seed)).Tracks.Select(t => t.Track.TrackId), Does.Contain(styled).And.Contain(near));
    }

    [Test]
    public async Task TheRadioMovesToWhatWasAccepted()
    {
        await using var rig = await TasteRig.CreateAsync();
        await LikeElsewhereAsync(rig);

        // The seed stands between the fast (direction 0) and the slow (direction 1).
        static float[] Between(double fast, int seed) => [.. TasteRig.Near(0, seed, 0.1).Zip(TasteRig.Near(1, seed, 0.1), (a, b) => (float)(fast * a + (1 - fast) * b))];
        var start = await rig.TrackAsync("Сид", "Сид");
        await rig.SoundAsync(start, Between(0.5, 0));
        var (fast, slow) = (new List<long>(), new List<long>());
        for (var i = 0; i < 12; i++)
        {
            fast.Add(await rig.TrackAsync("Быстрая " + i, "Быстрый " + i));
            await rig.SoundAsync(fast[^1], Between(0.75, i + 1));
            slow.Add(await rig.TrackAsync("Медленная " + i, "Медленный " + i));
            await rig.SoundAsync(slow[^1], Between(0.25, i + 1));
        }

        var seed = new RadioSeed(RadioSeedKind.Track, start);
        async Task<int> FastAmongAsync(params long[] session) => (await AskAsync(rig, seed, 6, [start, .. session])).Tracks.Count(t => fast.Contains(t.Track.TrackId));
        Assert.That(await FastAmongAsync(), Is.InRange(1, 5), "both kinds at first");

        foreach (var track in fast.Take(3))
        {
            await rig.ListenAsync(track, automatic: true, surface: RecommendationSurfaces.Radio, ago: TimeSpan.FromMinutes(20), session: "now", list: List);
        }

        foreach (var track in slow.Take(3))
        {
            await rig.SkipAsync(track, surface: RecommendationSurfaces.Radio, ago: TimeSpan.FromMinutes(10), session: "now", list: List);
        }

        Assert.That(await FastAmongAsync([.. fast.Take(3), .. slow.Take(3)]), Is.EqualTo(6));
    }

    [Test]
    public async Task OnlyTheListensOfThisRadioInThisSessionMoveTheSeed()
    {
        await using var rig = await TasteRig.CreateAsync();
        var (seed, accepted, skipped) = (await rig.TrackAsync("Сид", "А"), await rig.TrackAsync("Принятая", "Б"), await rig.TrackAsync("Скип", "В"));
        await rig.SoundAsync(seed, [1, 0, 0]);
        await rig.SoundAsync(accepted, [0, 1, 0]);
        await rig.SoundAsync(skipped, [0, 0, 1]);
        float[] Sound()
        {
            var now = rig.Now.ToUnixTimeMilliseconds();
            return rig.Library.Read(c =>
            {
                var (yes, no) = SeedSound.ReadSession(c, [List], now);
                return SeedSound.Find(SoundSpace.Read(c), [rig.Recording(seed)], yes, no)!;
            });
        }

        var still = Is.EqualTo(new[] { 1f, 0, 0 }).Within(1e-5);
        Assert.That(Sound(), still, "what waits in the queue has not sounded");

        // The same tracks from an album, from a radio of another start and from this one before a break.
        await rig.ListenAsync(accepted, ago: TimeSpan.FromHours(5), surface: PlaybackSurfaces.Album, surfaceId: "1", session: "album");
        Assert.That(Sound(), still);
        await rig.ListenAsync(accepted, automatic: true, ago: TimeSpan.FromHours(1), surface: RecommendationSurfaces.Radio, session: "before", list: List);
        Assert.That(Sound(), still, "more than half an hour ago");
        await rig.ListenAsync(seed, ago: TimeSpan.FromMinutes(20), surface: RecommendationSurfaces.Radio, session: "now", list: List);
        await rig.ListenAsync(accepted, automatic: true, ago: TimeSpan.FromMinutes(15), surface: RecommendationSurfaces.Radio, session: "now", list: "radio:2");
        await rig.ListenAsync(skipped, ago: TimeSpan.FromMinutes(12), surface: PlaybackSurfaces.Album, surfaceId: "1", session: "now");
        Assert.That(Sound(), still);

        await rig.ListenAsync(accepted, automatic: true, ago: TimeSpan.FromMinutes(5), surface: RecommendationSurfaces.Radio, session: "now", list: List);
        await rig.SkipAsync(skipped, surface: RecommendationSurfaces.Radio, session: "now", list: List);
        var moved = Sound();
        Assert.That(moved[1], Is.GreaterThan(0.1));
        Assert.That(moved[2], Is.LessThan(-0.1));
        Assert.That(moved[0], Is.GreaterThan(0.8), "the seed is never lost");

        rig.Library.Time.Advance(TimeSpan.FromMinutes(29));
        Assert.That(Sound(), Is.EqualTo(moved).Within(1e-5), "a short break ends nothing");
        rig.Library.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.That(Sound(), still, "the next session begins from the seed");
        await rig.ListenAsync(skipped, 0.4, PlayEndReason.SkipNext, automatic: true, surface: RecommendationSurfaces.Radio, session: "later", list: List);
        await rig.LikeAsync(skipped);
        Assert.That(Sound()[2], Is.GreaterThan(0.3), "a ♥ accepts");
    }

    [Test]
    public async Task TheRadioFollowsTheOutputOfNowAndNotOfTheLastListen()
    {
        await using var rig = await EndlessQueueTests.Rig.CreateAsync(0, 0);
        var taste = rig.Taste;

        // At this hour of a Sunday rock sounds from the speaker and jazz in the car.
        await taste.LikedAsync("Рок", 0, 30, "Rock---Post Rock", 3, ago: TimeSpan.FromDays(7) - TimeSpan.FromHours(1));
        var jazz = await taste.LikedAsync("Джаз", 5, 30, "Jazz---Bop", 3, EventRoute.BtCar, TimeSpan.FromDays(7) - TimeSpan.FromHours(1));
        foreach (var (artist, direction) in new[] { ("Рок", 0), ("Джаз", 5) })
        {
            for (var i = 0; i < 20; i++)
            {
                var track = await taste.TrackAsync($"{artist}, новая {i}", $"{artist} {i % 5}");
                await taste.SoundAsync(track, TasteRig.Near(direction, 100 + i));
                if (direction == 5) jazz.Add(track);
            }
        }

        await taste.Facets.RebuildAsync();
        await taste.ListenAsync(await taste.TrackAsync("Последняя", "Кто-то"), ago: TimeSpan.FromHours(1), route: EventRoute.Speaker);

        // The first request, and the ones that continue the radio.
        async Task<(int First, int Later)> JazzAsync(OutputKind output)
        {
            rig.Playback.Engine.SetOutput(new OutputDevice(output));
            await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
            await rig.SettleAsync();
            var first = rig.Queue.Entries.Count(e => jazz.Contains(e.TrackId));
            for (var i = 0; i < 12; i++)
            {
                rig.Finish();
                await rig.SettleAsync();
            }

            return (first, rig.Queue.Entries.Skip(4).Count(e => jazz.Contains(e.TrackId)));
        }

        var (speaker, car) = (await JazzAsync(OutputKind.Speaker), await JazzAsync(OutputKind.Car));
        Assert.That(car.First, Is.GreaterThan(speaker.First));
        Assert.That(car.Later, Is.GreaterThan(speaker.Later + 4));

        // The output changes while the radio plays: what is chosen next follows it.
        rig.Playback.Engine.SetOutput(new OutputDevice(OutputKind.Speaker));
        var before = rig.Queue.Entries.Length;
        for (var i = 0; i < 12; i++)
        {
            rig.Finish();
            await rig.SettleAsync();
        }

        Assert.That(rig.Queue.Entries.Skip(before).Count(e => jazz.Contains(e.TrackId)), Is.LessThan(car.Later));
    }

    [Test]
    public async Task TheRadioAsksAboutItsOwnListensOnly()
    {
        await using var rig = await EndlessQueueTests.Rig.CreateAsync();
        var (seed, taste) = (rig.Rock[0], rig.Taste);
        await LikeElsewhereAsync(taste);
        foreach (var track in rig.Rock)
        {
            await taste.SoundAsync(track, TasteRig.Near(0, (int)track));
        }

        await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Track, seed), "Радио · Песня");
        await rig.SettleAsync();
        var lists = new List<string?>();
        for (var i = 0; i < 4; i++)
        {
            var origin = rig.Queue.Current!.EffectiveOrigin;
            lists.Add(origin.ListId);
            await taste.ListenAsync(rig.Queue.Current.TrackId, automatic: true, surface: origin.SurfaceType, surfaceId: origin.SurfaceId, session: "now", list: origin.ListId);
            rig.Finish();
            await rig.SettleAsync();
        }

        Assert.That(lists, Has.None.Null);
        var accepted = taste.Library.Read(c => SeedSound.ReadSession(c, lists.OfType<string>().Distinct().ToArray(), taste.Now.ToUnixTimeMilliseconds()).Accepted);
        Assert.That(accepted, Is.EqualTo(rig.Queue.History.Select(e => taste.Recording(e.TrackId))), "the tracks that waited are not among them");
    }

    [Test]
    public void AMoodIsPartOfTheSeedInTheQueue()
    {
        foreach (var mood in Enum.GetValues<RadioMood>())
        {
            var seed = RadioSeed.Of(mood);
            var source = seed.ToSource(EditionTexts.MoodRadio(mood));
            Assert.That(source.Type, Is.EqualTo(RecommendationSurfaces.MyRadio));
            Assert.That(RadioSeed.Of(source), Is.EqualTo(seed));
            Assert.That(RadioSeed.Of(source)!.Mood, Is.EqualTo(mood));
        }

        Assert.That(RadioSeed.MyRadio.ToSource("Моё радио").Id, Is.Null);
        Assert.That(RadioSeed.MyRadio.Mood, Is.Null);
        Assert.That(RadioSeed.Of(new QueueSource(RecommendationSurfaces.MyRadio, "taste:99", "Моё радио")), Is.EqualTo(RadioSeed.MyRadio), "a mood of a later version");
        Assert.That(RadioSeed.Of(new QueueSource(RecommendationSurfaces.Radio, "taste:1")), Is.Null);
        Assert.That(new RadioSeed(RadioSeedKind.Track, 1).Mood, Is.Null);
        Assert.That(ShellTexts.PlayingFrom(RadioSeed.Of(RadioMood.Calm).ToSource("x")), Is.EqualTo("Играет из: Моё радио · Спокойное"));
    }

    private static SoundTraits Traits(double voice = 0.9, double arousal = 5.2, double relaxed = 0.2, double sad = 0.1, double valence = 5, double dance = 0.3, double? bpm = 120) =>
        new([]) { Voice = voice, Arousal = arousal, Relaxed = relaxed, Sad = sad, Valence = valence, Dance = dance, Bpm = bpm };

    [Test]
    public void EveryMoodHasItsOwnLimits()
    {
        Assert.That(MoodFilter.All.Where(mood => MoodFilter.Fits(Traits(), mood)), Is.Empty);
        Assert.That(MoodFilter.All.Where(mood => MoodFilter.Fits(new([]), mood)), Is.Empty, "nothing is known");
        Assert.That(MoodFilter.Fits(Traits(relaxed: 0.8, arousal: 3.9), RadioMood.Calm), Is.True);
        Assert.That(MoodFilter.Fits(Traits(relaxed: 0.8, arousal: 6), RadioMood.Calm), Is.False);
        Assert.That(MoodFilter.Fits(Traits(arousal: 6), RadioMood.Energetic), Is.True);
        Assert.That(MoodFilter.Fits(Traits(sad: 0.7), RadioMood.Sad), Is.True);
        Assert.That(MoodFilter.Fits(Traits(valence: 3.5), RadioMood.Sad), Is.True);
        Assert.That(MoodFilter.Fits(Traits(dance: 0.9), RadioMood.Dance), Is.True);
        Assert.That(MoodFilter.Fits(Traits(voice: 0.1, arousal: 4.5), RadioMood.Focus), Is.True);
        Assert.That(MoodFilter.Fits(Traits(voice: 0.9, arousal: 4.5), RadioMood.Focus), Is.False);
        Assert.That(MoodFilter.Fits(Traits(voice: 0.1, arousal: 7), RadioMood.Focus), Is.False);
        foreach (var (bpm, fits) in new[] { (164.0, false), (165, true), (175, true), (176, false), (81, false), (82, true), (88, true), (89, false), (170, true), (120, false) })
        {
            Assert.That(MoodFilter.Fits(Traits(bpm: bpm), RadioMood.Run), Is.EqualTo(fits), bpm + " BPM");
        }
    }

    [Test]
    public async Task TheRadioOfAMoodPlaysOnlyWhatFitsAndGoesOnWithoutIt()
    {
        await using var rig = await EndlessQueueTests.Rig.CreateAsync();
        var calm = rig.Rock.Take(12).ToArray();
        foreach (var track in calm)
        {
            await rig.Taste.SoundAsync(track, TasteRig.Near(0, (int)track), relaxed: 0.9, arousal: 3.5);
        }

        var seed = RadioSeed.Of(RadioMood.Calm);
        Assert.That(await rig.Endless.PlayAsync(RadioSeed.Of(RadioMood.Run), "Моё радио · Бег"), Is.EqualTo(RecommendationOutcome.NoCandidates));
        Assert.That(await rig.Endless.PlayAsync(seed, EditionTexts.MoodRadio(RadioMood.Calm)), Is.EqualTo(RecommendationOutcome.Ready));
        await rig.SettleAsync();
        for (var i = 0; i < 3; i++)
        {
            Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.SubsetOf(calm));
            Assert.That(rig.Queue.Upcoming, Has.Exactly(3).Items);
            rig.Finish();
            await rig.SettleAsync();
        }

        var current = rig.Queue.Current;
        await rig.Endless.ClearMoodAsync(EditionTexts.MyRadio);
        await rig.SettleAsync();

        Assert.That(rig.Queue.Source, Is.EqualTo(new QueueSource(RecommendationSurfaces.MyRadio, null, "Моё радио")));
        Assert.That(rig.Queue.Current, Is.EqualTo(current), "the track that sounds goes on");
        Assert.That(rig.Queue.Upcoming, Has.Exactly(3).Items);
        var seen = new HashSet<long>();
        for (var i = 0; i < 12; i++)
        {
            rig.Finish();
            await rig.SettleAsync();
            seen.Add(rig.Queue.Current!.TrackId);
        }

        Assert.That(seen, Is.Not.SubsetOf(calm), "everything may play again");
        await rig.Endless.ClearMoodAsync(EditionTexts.MyRadio);
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(seen.Last()), "without a mood nothing changes");
    }
}
