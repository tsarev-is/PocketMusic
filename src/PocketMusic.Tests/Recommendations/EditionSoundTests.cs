using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Texts;
using PocketMusic.Tests.Worker;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The lists that follow the sound: «Открытия недели» of M5, «Настроение недели», «Сейчас подходит» and the order of the tracks.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
public sealed class EditionSoundTests(bool worker)
{
    private readonly ComparedWorker? _worker = worker ? new ComparedWorker() : null;

    [OneTimeTearDown]
    public void EndTheWorker() => _worker?.Dispose();

    private static EditionPick Pick(long id, params long[] artists) => new(new DraftRow(new ExposureEntry("library", 1, null, null, id), id), artists, null, false);

    private static SoundTraits Traits(double? arousal, double? bpm) => new([1], SoundSeeds.CalmMoods, 0.5, arousal, 5, bpm);

    [Test]
    public void NeighboursInAnEditionAreCloserInTempoAndEnergyThanInARandomOrder()
    {
        var random = new Random(7);
        var sound = Enumerable.Range(1, 40).ToDictionary(i => (long)i, _ => Traits(1 + 8 * random.NextDouble(), 70 + 110 * random.NextDouble()));
        var picks = sound.Keys.Select(id => Pick(id, id % 12)).ToArray();

        var rows = EditionComposer.Compose(picks, new EditionRules(40) { LimitRepeats = false }, sound: sound);

        double Jumps(IReadOnlyList<long> ids) => ids.Zip(ids.Skip(1), (a, b) => EditionFlow.Step(sound[a], sound[b])).Sum();
        var mean = Enumerable.Range(0, 50).Average(_ => Jumps([.. sound.Keys.OrderBy(_ => random.Next())]));
        Assert.That(rows, Has.Count.EqualTo(40));
        Assert.That(Jumps([.. rows.Select(r => r.RecordingId)]), Is.LessThan(mean / 2));
        Assert.That(rows.Zip(rows.Skip(1)), Has.None.Matches<(DraftRow A, DraftRow B)>(p => p.A.RecordingId % 12 == p.B.RecordingId % 12));
    }

    [Test]
    public void FourTemposGoStepByStepAndADoubledOneIsTheSame()
    {
        var sound = new Dictionary<long, SoundTraits> { [1] = Traits(3, 90), [2] = Traits(7, 128), [3] = Traits(3.2, 95), [4] = Traits(7.2, 132) };

        var order = EditionFlow.Arrange([Pick(1, 1), Pick(2, 2), Pick(3, 3), Pick(4, 4)], sound).Select(p => p.Row.RecordingId).ToArray();

        Assert.That(Math.Abs(Array.IndexOf(order, 1) - Array.IndexOf(order, 3)), Is.EqualTo(1));
        Assert.That(Math.Abs(Array.IndexOf(order, 2) - Array.IndexOf(order, 4)), Is.EqualTo(1));
        Assert.That(EditionFlow.Step(Traits(5, 70), Traits(5, 140)), Is.Zero);
    }

    [Test]
    public void TracksWithoutADescriptionStandBetweenTheOthersAndNeverBesideTheirArtist()
    {
        var sound = Enumerable.Range(1, 12).ToDictionary(i => (long)i, i => Traits(1 + i % 8, 80 + 5 * i));
        var picks = Enumerable.Range(1, 12).Select(i => Pick(i, i % 4)).Concat(Enumerable.Range(100, 4).Select(i => Pick(i, i % 4))).ToArray();

        var rows = EditionComposer.Compose(picks, new EditionRules(16) { LimitRepeats = false }, sound: sound);

        Assert.That(rows.Select(r => r.RecordingId), Is.EquivalentTo(picks.Select(p => p.Row.RecordingId)));
        Assert.That(rows.Zip(rows.Skip(1)), Has.None.Matches<(DraftRow A, DraftRow B)>(p => p.A.RecordingId % 4 == p.B.RecordingId % 4));
        Assert.That(EditionFlow.Arrange(picks, new Dictionary<long, SoundTraits>()), Is.EqualTo(picks), "without descriptions nothing moves");
    }

    [Test]
    public void ACollaborationFindsItsPlaceWhenThereIsOne()
    {
        // A with C, then C, B and A: from the middle energy always to the nearest one leaves no place for the first.
        var sound = Enumerable.Range(1, 4).ToDictionary(i => (long)i, i => Traits(2 * i, 100));
        EditionPick[] picks = [Pick(1, 1, 3), Pick(2, 3), Pick(3, 2), Pick(4, 1)];

        var rows = EditionComposer.Compose(picks, new EditionRules(4) { LimitRepeats = false }, sound: sound);

        Assert.That(rows, Has.Count.EqualTo(4));
        AssertApart(rows, picks);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AnOrderThatKeepsEveryTrackIsFoundWheneverThereIsOne(bool withSound)
    {
        var random = new Random(11);
        for (var round = 0; round < 300; round++)
        {
            var count = random.Next(3, 8);
            var sound = Enumerable.Range(1, count).Where(_ => random.Next(4) > 0).ToDictionary(i => (long)i, _ => Traits(1 + 8 * random.NextDouble(), 70 + 100 * random.NextDouble()));
            var picks = Enumerable.Range(1, count).Select(i => Pick(i, [.. Enumerable.Range(0, random.Next(1, 3)).Select(_ => (long)random.Next(1, 5)).Distinct()])).ToArray();
            if (withSound && sound.Count == 0)
            {
                continue;
            }

            var rows = EditionComposer.Compose(picks, new EditionRules(count) { LimitRepeats = false }, sound: withSound ? sound : null);

            // No track is left out; they stand apart whenever some order lets them.
            Assert.That(rows.Select(r => r.RecordingId), Is.EquivalentTo(picks.Select(p => p.Row.RecordingId)), string.Join(" | ", picks.Select(p => string.Join('+', p.Artists))));
            if (CanStandApart(picks, []))
            {
                AssertApart(rows, picks);
            }
        }

        static bool CanStandApart(EditionPick[] left, IReadOnlyList<long> previous) => left.Length == 0 ||
            left.Any(p => !p.Artists.Any(previous.Contains) && CanStandApart([.. left.Where(o => o != p)], p.Artists));
    }

    private static void AssertApart(List<DraftRow> rows, EditionPick[] picks)
    {
        var artists = picks.ToDictionary(p => p.Row.RecordingId, p => p.Artists);
        Assert.That(rows.Zip(rows.Skip(1)), Has.None.Matches<(DraftRow A, DraftRow B)>(p => artists[p.A.RecordingId].Intersect(artists[p.B.RecordingId]).Any()));
    }

    [Test]
    public void TheHourChoosesBetweenTwoKindsOfSound()
    {
        // As many calm listens as loud ones, but the calm ones belong to the hour.
        var sound = Enumerable.Range(1, 40).ToDictionary(i => (long)i, i => Traits(5, 100) with { Vector = SoundMath.Normalize(i <= 20 ? [1, 0.01f * i, 0] : [0.01f * i, 1, 0]) });
        var calm = HourFacets.Find(sound.Keys.Select(id => (id, id <= 20)), sound, default)!;
        var loud = HourFacets.Find(sound.Keys.Select(id => (id, id > 20)), sound, default)!;

        Assert.That(calm.Shares, Has.Count.EqualTo(4));
        Assert.That(calm.Shares.Sum(), Is.EqualTo(1).Within(1e-9));
        Assert.That(calm.Fit([1, 0, 0]), Is.GreaterThan(calm.Fit([0, 1, 0]) * 1.5));
        Assert.That(loud.Fit([0, 1, 0]), Is.GreaterThan(loud.Fit([1, 0, 0]) * 1.5));
        Assert.That(HourFacets.Find(sound.Keys.Select(id => (id, false)), sound, default), Is.Null, "nobody knows how the hour sounds");
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.Throws<OperationCanceledException>(() => HourFacets.Find(sound.Keys.Select(id => (id, true)), sound, stopped.Token));
    }

    [Test]
    public async Task TheSameStrangersStandInTheMorningOrInTheEveningByTheirSound()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await HabitsAsync(rig, artists: 1);
        var (calm, loud) = (new List<long>(), new List<long>());
        for (var i = 0; i < 60; i++)
        {
            // No listen, no style and no artist the hour knows: only the sound tells them apart.
            calm.Add(await rig.Taste.TrackAsync("Тихая " + i, "Одиночка " + i));
            loud.Add(await rig.Taste.TrackAsync("Громкая " + i, "Громкий " + i));
        }

        await rig.Taste.CalmAsync(calm);
        await rig.Taste.LoudAsync(loud);

        rig.At(3, 4, 8, 10);
        await rig.Service.RunDueAsync(ahead: false);
        var morning = EditionRig.Tracks(await rig.ShownAsync(EditionCatalog.RightNow));
        rig.At(3, 4, 20, 10);
        await rig.Service.RunDueAsync(ahead: false);
        var evening = EditionRig.Tracks(await rig.ShownAsync(EditionCatalog.RightNow));

        Assert.That((morning.Length, morning.Count(calm.Contains) >= 26, morning.Count(loud.Contains)), Is.EqualTo((30, true, 0)));
        Assert.That((evening.Length, evening.Count(loud.Contains) >= 26, evening.Count(calm.Contains)), Is.EqualTo((30, true, 0)));
    }

    [Test]
    public async Task AMissedHourIsMadeEvenWhenTheNextOneIsReady()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await HabitsAsync(rig, noon: true);
        rig.At(3, 4, 8, 10);
        await rig.Service.RunDueAsync(ahead: false);

        // Nothing ran at noon; the job of 16:00 wakes at half past three.
        rig.At(3, 4, 15, 30);
        Assert.That((await rig.Store.StateAsync(EditionCatalog.RightNow, 0)).Delayed, Is.True);
        Assert.That(await rig.Service.RunSlotAsync(), Is.True);

        var state = await rig.Store.StateAsync(EditionCatalog.RightNow, 0);
        Assert.That((state.Hour, state.Delayed, state.IssueId is not null), Is.EqualTo(((int?)12, false, true)));
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'right_now' AND issue_date = '2026-03-04T16'"), Is.EqualTo(1));

        // Also when only the next one was made, as an earlier version did: the app in the foreground catches up.
        await rig.Writer.ExecuteAsync(c => c.Execute("DELETE FROM generated_issue WHERE generator = 'right_now' AND issue_date = '2026-03-04T12'"));
        rig.At(3, 4, 15, 40);
        Assert.That((await rig.Store.StateAsync(EditionCatalog.RightNow, 0)).Delayed, Is.True);
        await rig.Service.RunDueAsync(ahead: false);
        Assert.That((await rig.Store.StateAsync(EditionCatalog.RightNow, 0)).Delayed, Is.False);
        Assert.That(await rig.Service.RunSlotAsync(), Is.False, "nothing is missing");

        rig.At(3, 4, 16);
        Assert.That((await rig.Store.StateAsync(EditionCatalog.RightNow, 0)).Hour, Is.EqualTo(16));
        Assert.That(await rig.Service.RunSlotAsync(), Is.False);
    }

    [Test]
    public async Task AnHourThePhoneHasSeenInTheEastIsNotMadeAgain()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await HabitsAsync(rig);
        rig.Taste.Library.Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("east", TimeSpan.FromHours(8), "east", "east"));
        rig.At(3, 4, 20, 10);
        await rig.Service.RunDueAsync(ahead: false);

        rig.Taste.Library.Time.SetLocalTimeZone(TimeZoneInfo.Utc);
        Assert.That(await rig.Service.RunSlotAsync(), Is.False, "noon there was the evening here");
    }

    [Test]
    public async Task ADeletedModelTakesTheSoundOutOfTheNewListsThoughTheDescriptionsStay()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        var loved = await rig.ArtistAsync("Любимый", 6, listens: 5, style: "рок");
        await rig.Taste.CalmAsync(loved);
        var (calm, rock) = (new List<long>(), new List<long>());
        for (var i = 0; i < 40; i++)
        {
            calm.Add(await rig.Taste.TrackAsync("Тихая " + i, "Одиночка " + i));
            rock.Add(await rig.Taste.TrackAsync("Громкая " + i, "Громкий " + i, ["рок"]));
        }

        await rig.Taste.CalmAsync(calm);
        await rig.Taste.LoudAsync(rock);
        rig.Model.IsReady = false;

        var edition = (await rig.MakeAsync(EditionCatalog.Discoveries))!;

        Assert.That(rig.Count("SELECT count(*) FROM track_vec WHERE state = 'done'"), Is.EqualTo(86));
        Assert.That(EditionRig.Tracks(edition).Count(rock.Contains), Is.GreaterThanOrEqualTo(25), "by the style, as in M4");
        Assert.That(edition.Rows.Select(r => r.Reason!.Kind), Has.None.EqualTo(ExplanationKind.SimilarSound));
        Assert.That(await rig.ShownAsync(EditionCatalog.WeeklyMood), Is.Null);
        Assert.That((await rig.Store.StateAsync(EditionCatalog.WeeklyMood, 0)).Hint, Is.EqualTo(EditionHint.NoSoundOfWeek));
    }

    [Test]
    public async Task InTheFirstWeeksTheSoundOfAFewListensAlreadyLeads()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.Taste.CalmAsync(await rig.ArtistAsync("Любимый", 4, listens: 5));
        var calm = new List<long>();
        for (var i = 0; i < 40; i++)
        {
            calm.Add(await rig.Taste.TrackAsync("Тихая " + i, "Одиночка " + i));
        }

        // The artists the collection has most of, which lead without the sound.
        var loud = new List<long>();
        for (var i = 0; i < 20; i++)
        {
            loud.AddRange(await rig.ArtistAsync("Громкий " + i, 5));
        }

        await rig.Taste.CalmAsync(calm);
        await rig.Taste.LoudAsync(loud);

        var edition = (await rig.MakeAsync(EditionCatalog.Discoveries))!;

        Assert.That(edition.ColdStart, Is.True);
        Assert.That(edition.Rows, Has.Count.EqualTo(30));
        Assert.That(EditionRig.Tracks(edition).Count(calm.Contains), Is.EqualTo(30));
        Assert.That(edition.Rows[0].Reason!.Kind, Is.EqualTo(ExplanationKind.SimilarSound));
    }

    [Test]
    public async Task DiscoveriesSoundLikeTheLastWeeksAlsoByArtistsNobodyConnects()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        var loved = await rig.ArtistAsync("Любимый", 6, listens: 5, style: "эмбиент");
        await rig.Taste.CalmAsync(loved);
        var calm = new List<long>();
        var loud = new List<long>();
        for (var i = 0; i < 40; i++)
        {
            // The calm ones have no style and no connection; the loud ones share the style of the loved artist.
            calm.Add(await rig.Taste.TrackAsync("Тихая " + i, "Одиночка " + i));
            loud.Add(await rig.Taste.TrackAsync("Громкая " + i, "Громкий " + i, ["эмбиент"]));
        }

        await rig.Taste.CalmAsync(calm);
        await rig.Taste.LoudAsync(loud);

        var edition = (await rig.MakeAsync(EditionCatalog.Discoveries))!;

        Assert.That(edition.Rows, Has.Count.EqualTo(30));
        Assert.That(EditionRig.Tracks(edition).Count(calm.Contains), Is.GreaterThanOrEqualTo(25));
        var reason = edition.Rows.First(r => calm.Contains(r.TrackId!.Value)).Reason!;
        Assert.That((reason.Kind, reason.Detail), Is.EqualTo((ExplanationKind.SimilarSound, "Любимый")));
        Assert.That(RecommendationTexts.Reason(reason), Does.Match("^Похоже по звучанию на „Любимый \\d“, Любимый$"));
    }

    [Test]
    public async Task WithHalfOfTheCollectionHeardTheOtherHalfTakesPartByTheGraphAndTheStyles()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        await rig.Taste.CalmAsync(await rig.ArtistAsync("Любимый", 6, listens: 5, style: "рок"));
        var (heard, unheard) = (new List<long>(), new List<long>());
        for (var i = 0; i < 40; i++)
        {
            heard.Add(await rig.Taste.TrackAsync("Слышная " + i, "А" + i, ["рок"]));
            unheard.Add(await rig.Taste.TrackAsync("Новая " + i, "Б" + i, ["рок"]));
        }

        await rig.Taste.CalmAsync(heard);

        var tracks = EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries));
        Assert.That(tracks.Count(heard.Contains), Is.InRange(5, 25));
        Assert.That(tracks.Count(unheard.Contains), Is.InRange(5, 25));
    }

    [Test]
    public async Task WithoutAModelDiscoveriesAreThoseOfTheGraphAndTheMoodSaysWhatItWaitsFor()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        await rig.ArtistAsync("Любимый", 6, listens: 5, style: "рок");
        for (var i = 0; i < 40; i++)
        {
            await rig.Taste.TrackAsync("Новая " + i, "А" + i, [i < 20 ? "рок" : "опера"]);
        }

        var edition = (await rig.MakeAsync(EditionCatalog.Discoveries))!;

        Assert.That(edition.Rows, Has.Count.EqualTo(30));
        Assert.That(edition.Rows.Take(20).Count(r => int.Parse(r.Artist[1..], System.Globalization.CultureInfo.InvariantCulture) < 20), Is.EqualTo(20), "the order of the score, as in M4");
        Assert.That(edition.Rows.Select(r => r.Reason!.Kind), Has.None.EqualTo(ExplanationKind.SimilarSound));
        Assert.That((await rig.Store.StateAsync(EditionCatalog.WeeklyMood, 0)).Hint, Is.EqualTo(EditionHint.NoSoundOfWeek));
        Assert.That(EditionTexts.Hint(EditionHint.NoSoundOfWeek).Text, Is.EqualTo("Появится после недели прослушиваний с анализом звучания"));
    }

    [Test]
    public async Task ACalmWeekGivesTwentyFiveCalmTracksAndAName()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var (calm, loud) = (new List<long>(), new List<long>());
        for (var i = 0; i < 20; i++)
        {
            calm.AddRange(await rig.ArtistAsync("Тихий " + i, 3, style: "Пост-рок"));
            loud.AddRange(await rig.ArtistAsync("Громкий " + i, 3, style: "Метал"));
        }

        await rig.Taste.CalmAsync(calm);
        await rig.Taste.LoudAsync(loud);
        for (var i = 0; i < 24; i++)
        {
            await rig.Taste.ListenAsync(calm[i], ago: TimeSpan.FromHours(3 + 5 * i));
        }

        for (var i = 0; i < 5; i++)
        {
            await rig.Taste.ListenAsync(loud[i], ago: TimeSpan.FromHours(4 + 20 * i));
        }

        // Two weeks ago it was loud; that is another mood.
        for (var i = 10; i < 50; i++)
        {
            await rig.Taste.ListenAsync(loud[i], ago: TimeSpan.FromDays(14) + TimeSpan.FromMinutes(5 * i));
        }

        rig.At(3, 2, 4, 10);
        var edition = (await rig.MakeAsync(EditionCatalog.WeeklyMood))!;

        Assert.That(edition.Title, Is.EqualTo("Медленные вечера · пост-рок"));
        Assert.That(edition.Rows, Has.Count.EqualTo(25));
        Assert.That(EditionRig.Tracks(edition), Is.All.Matches<long>(calm.Contains));
        Assert.That(EditionRig.Tracks(edition).Count(t => calm.IndexOf(t) >= 24), Is.InRange(8, 12), "about 40 % did not sound this week");
        Assert.That(edition.Rows.Zip(edition.Rows.Skip(1)), Has.None.Matches<(EditionRow A, EditionRow B)>(p => p.A.Artist == p.B.Artist));
        Assert.That(EditionTexts.PlaylistName(edition), Is.EqualTo("Медленные вечера · пост-рок · 2 мар."));
        Assert.That((await rig.Store.StateAsync(EditionCatalog.WeeklyMood, 0)).Day, Is.EqualTo(new DateOnly(2026, 3, 2)));
    }

    [Test]
    public async Task AWeekWithoutAnAnalyzedListenHasNoMood()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var tracks = await rig.ArtistAsync("А", 10, listens: 1);
        await rig.Taste.CalmAsync(await rig.ArtistAsync("Б", 10));
        Assert.That(await rig.MakeAsync(EditionCatalog.WeeklyMood), Is.Null);
        Assert.That((await rig.Store.StateAsync(EditionCatalog.WeeklyMood, 0)).Hint, Is.EqualTo(EditionHint.NoSoundOfWeek), tracks.Count + " listens nobody analyzed");
    }

    [Test]
    public void EveryMoodAndEnergyHasAnOwnName()
    {
        var names = Enumerable.Range(0, 5).SelectMany(mood => Enumerable.Range(0, 3).Select(energy => WeekMood.Words(mood, energy))).ToArray();
        Assert.That(names, Is.Unique.And.All.Matches<string>(n => n.Length > 5 && !n.Contains('—')));
    }

    [Test]
    public async Task AWorkdayMorningGetsWhatUsuallyPlaysThen()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var (instrumental, songs) = await HabitsAsync(rig);

        // Wednesday.
        rig.At(3, 4, 7, 30);
        await rig.Service.RunDueAsync(ahead: true);
        var waiting = await rig.Store.StateAsync(EditionCatalog.RightNow, 0);
        Assert.That(waiting.Hour, Is.Not.EqualTo(8), "made, but not out yet");
        rig.At(3, 4, 8);
        var state = await rig.Store.StateAsync(EditionCatalog.RightNow, 0);
        var morning = (await rig.Store.OpenAsync(state.IssueId!.Value))!;

        Assert.That((state.Hour, state.NextHour, state.Delayed), Is.EqualTo(((int?)8, (int?)12, false)));
        Assert.That(EditionTexts.Next(state, new DateOnly(2026, 3, 4)), Is.EqualTo("Обновится в 12:00"));
        Assert.That(morning.Rows, Has.Count.EqualTo(30));
        Assert.That(EditionRig.Tracks(morning).Count(instrumental.Contains), Is.GreaterThanOrEqualTo(24));
        Assert.That(EditionTexts.PlaylistName(morning), Is.EqualTo("Сейчас подходит · 4 мар., 08:00"));
        Assert.That(morning.Rows[0].Reason!.Kind, Is.EqualTo(ExplanationKind.UsualNow));

        rig.At(3, 4, 20);
        await rig.Service.RunDueAsync(ahead: false);
        var evening = (await rig.ShownAsync(EditionCatalog.RightNow))!;
        Assert.That(evening.Hour, Is.EqualTo(20));
        Assert.That(EditionRig.Tracks(evening).Count(songs.Contains), Is.GreaterThan(evening.Rows.Count * 0.8));
    }

    [Test]
    public async Task TheJobOfTheHoursLeavesTheListsOfTheNightAlone()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await HabitsAsync(rig);
        rig.At(3, 4, 3, 30);

        Assert.That(await rig.Service.RunSlotAsync(), Is.True);

        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'right_now' AND issue_date = '2026-03-04T04'"), Is.EqualTo(1));
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator <> 'right_now'"), Is.Zero);
        Assert.That(await rig.Service.RunSlotAsync(), Is.False);
    }

    [Test]
    public async Task ASlotWithLittleHistoryKeepsTheLastEditionOnHomeAndALateOneSaysSo()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await HabitsAsync(rig);
        rig.At(3, 4, 8, 10);
        await rig.Service.RunDueAsync(ahead: false);
        var morning = (await rig.ShownAsync(EditionCatalog.RightNow))!;

        rig.At(3, 4, 12, 5);
        var late = (await rig.Store.HomeAsync(EditionCatalog.RightNow)).Single();
        Assert.That((late.IssueId, late.Delayed), Is.EqualTo(((long?)morning.Id, true)), "the edition of eight o'clock with «обновление задержалось»");

        await rig.Service.RunDueAsync(ahead: false);
        Assert.That((await rig.Store.StateAsync(EditionCatalog.RightNow, 0)).Hint, Is.EqualTo(EditionHint.QuietSlot), "nothing plays at noon");
        var home = (await rig.Store.HomeAsync(EditionCatalog.RightNow)).Single();
        Assert.That((home.IssueId, home.Delayed), Is.EqualTo(((long?)morning.Id, false)));

        rig.At(3, 7, 8, 10);
        await rig.Service.RunDueAsync(ahead: false);
        Assert.That((await rig.Store.StateAsync(EditionCatalog.RightNow, 0)).Hint, Is.EqualTo(EditionHint.QuietSlot), "Saturday is another kind of day");
    }

    [Test]
    public async Task TheSlotFollowsTheTimeZoneOfThePhone()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await HabitsAsync(rig);
        rig.At(3, 4, 8, 10);
        await rig.Service.RunDueAsync(ahead: false);
        Assert.That((await rig.ShownAsync(EditionCatalog.RightNow))!.Hour, Is.EqualTo(8));

        rig.Taste.Library.Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("east", TimeSpan.FromHours(12), "east", "east"));
        await rig.Service.RunDueAsync(ahead: false);

        var state = await rig.Store.StateAsync(EditionCatalog.RightNow, 0);
        Assert.That((state.Day, state.Hour), Is.EqualTo(((DateOnly?)new DateOnly(2026, 3, 4), (int?)20)), "ten past eight in the evening there");
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'right_now'"), Is.EqualTo(2));
    }

    [Test]
    public async Task WithoutAModelTheHoursStillKnowTheirArtists()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var (instrumental, _) = await HabitsAsync(rig);
        await rig.Writer.ExecuteAsync(c => c.Execute("DELETE FROM track_vec"));
        rig.At(3, 4, 8, 10);
        await rig.Service.RunDueAsync(ahead: false);

        var morning = (await rig.ShownAsync(EditionCatalog.RightNow))!;

        Assert.That(morning.Rows, Is.Not.Empty);
        Assert.That(EditionRig.Tracks(morning), Is.All.Matches<long>(instrumental.Contains));
    }

    // Six weeks of instrumental music on workday mornings and of songs in the evenings, at noon of both when asked.
    private static async Task<(List<long> Instrumental, List<long> Songs)> HabitsAsync(EditionRig rig, int artists = 20, bool noon = false)
    {
        var (instrumental, songs) = (new List<long>(), new List<long>());
        for (var i = 0; i < artists; i++)
        {
            instrumental.AddRange(await rig.ArtistAsync("Без слов " + i, 4, style: "эмбиент"));
            songs.AddRange(await rig.ArtistAsync("Песни " + i, 4, style: "поп"));
        }

        await rig.Taste.CalmAsync(instrumental);
        await rig.Taste.LoudAsync(songs);
        for (var day = 3; day < 42; day++)
        {
            var date = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero).AddDays(-day);
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                continue;
            }

            await rig.Taste.ListenAsync(instrumental[day % Math.Min(30, instrumental.Count)], ago: TimeSpan.FromDays(day) + TimeSpan.FromHours(3));
            await rig.Taste.ListenAsync(songs[day % Math.Min(30, songs.Count)], ago: TimeSpan.FromDays(day) - TimeSpan.FromHours(9));
            if (noon)
            {
                await rig.Taste.ListenAsync(instrumental[day % 30], ago: TimeSpan.FromDays(day) - TimeSpan.FromHours(1));
            }
        }

        return (instrumental, songs);
    }
}
