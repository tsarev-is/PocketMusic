using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Tests.NetworkTracks;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The radio, the smart shuffle and «Автопродолжение» over the real queue.
/// </summary>
public sealed class EndlessQueueTests
{
    [Test]
    public async Task MyRadioKeepsThreeTracksAheadAndGoesOn()
    {
        await using var rig = await Rig.CreateAsync();

        Assert.That(await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио"), Is.EqualTo(RecommendationOutcome.Ready));
        await rig.SettleAsync();

        Assert.That(rig.Queue.Source, Is.EqualTo(new QueueSource(RecommendationSurfaces.MyRadio, null, "Моё радио")));
        Assert.That(rig.Queue.Upcoming, Has.Exactly(3).Items);
        Assert.That(rig.Queue.Entries.Select(e => e.EffectiveOrigin.ExposureId), Has.None.Null, "the app chose every track, the first one too");
        Assert.That(rig.Queue.Current!.EffectiveOrigin.SurfaceType, Is.EqualTo(RecommendationSurfaces.MyRadio));

        var played = new HashSet<long> { rig.Queue.Current.TrackId };
        for (var i = 0; i < 8; i++)
        {
            rig.Finish();
            await rig.SettleAsync();
            Assert.That(rig.Queue.Upcoming, Has.Exactly(3).Items, "after track " + i);
            Assert.That(played.Add(rig.Queue.Current!.TrackId), Is.True, "nothing plays twice in a row of nine");
        }

        Assert.That(rig.Count("SELECT count(*) FROM exposure"), Is.EqualTo(rig.Count("SELECT count(DISTINCT position) FROM exposure")), "every row has its own place");
    }

    [Test]
    public async Task AShortSeedCanGuideTheRadioWithoutPlayingTheIntro()
    {
        await using var rig = await Rig.CreateAsync();
        var intro = await rig.Taste.TrackAsync("Intro", "Band", ["рок"], durationMs: 30_000);
        var seed = new RadioSeed(RadioSeedKind.Track, intro);
        var (_, queue) = await rig.Endless.ComposeAsync(seed, "Radio");

        Assert.That(queue!.TrackIds, Is.Not.Empty.And.SubsetOf(rig.Rock));
        await rig.Taste.LikeAsync(intro);
        var (_, liked) = await rig.Endless.ComposeAsync(seed, "Radio");
        Assert.That(liked!.TrackIds[0], Is.EqualTo(intro));
    }

    [Test]
    public async Task OnlySmartShuffleSkipsFillersInTheSource()
    {
        await using var rig = await Rig.CreateAsync();
        var intro = await rig.Taste.TrackAsync("Intro", "Band", ["рок"]);
        var own = new[] { intro, rig.Rock[0], rig.Rock[1] };
        var playlist = await rig.Taste.PlaylistAsync("List", own);
        var source = new QueueSource(PlaybackSurfaces.Playlist, playlist.ToString(), "List");
        await rig.Endless.PlaySmartShuffleAsync(source, own, new Random(1));
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Does.Not.Contain(intro));
        await rig.Playback.PlayContext(new QueueContext(source, own));
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(own));
    }

    [Test]
    public async Task SmartShuffleOpensWithAHeartAndSeparatesArtistsAcrossInsertions()
    {
        await using var rig = await Rig.CreateAsync();
        var own = rig.Rock.Take(20).ToArray();
        await rig.Taste.LikeAsync(own[0]);
        await rig.Endless.PlaySmartShuffleAsync(new QueueSource(PlaybackSurfaces.Playlist, "1", "List"), own, new Random(1));

        var tracks = rig.Queue.Entries.Select(e => e.TrackId).ToArray();
        Assert.That(tracks[0], Is.EqualTo(own[0]));
        Assert.That(tracks, Has.Length.GreaterThan(own.Length));
        var artists = tracks.Select(rig.ArtistOf).ToArray();
        for (var i = 0; i < artists.Length; i++)
            Assert.That(artists.Skip(i + 1).Take(3), Does.Not.Contain(artists[i]));
    }

    [Test]
    public async Task ARadioOfATrackBeginsWithItAndStaysNearIt()
    {
        await using var rig = await Rig.CreateAsync();
        var seed = rig.Rock[0];

        await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Track, seed), "Радио · Песня");
        await rig.SettleAsync();

        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(seed));
        Assert.That(rig.Queue.Current.EffectiveOrigin.ExposureId, Is.Null, "the owner chose it");
        Assert.That(rig.Queue.Upcoming.Select(e => e.TrackId), Is.SubsetOf(rig.Rock), "the style of the seed, not the opera");
    }

    [Test]
    public async Task ARadioTheOwnerGoesOnWithDoesNotBeginWithItsDislikedTrack()
    {
        await using var rig = await Rig.CreateAsync();
        var seed = new RadioSeed(RadioSeedKind.Track, rig.Rock[0]);
        await rig.Taste.Reactions.ReactAsync(seed.Id, TasteReaction.LessLike, "now_playing");

        await rig.Endless.PlayAsync(seed, "Радио · Песня", goesOn: true);
        await rig.SettleAsync();
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.Not.Empty.And.None.EqualTo(seed.Id));
        Assert.That(RadioSeed.Of(rig.Queue.Source), Is.EqualTo(seed));

        await rig.Endless.PlayAsync(seed, "Радио · Песня");
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(seed.Id), "its own menu was asked");
    }

    [Test]
    public async Task TracksOfTheOwnerStayWhenASkipRebuildsTheRadio()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
        await rig.SettleAsync();
        await rig.Playback.PlayNext([rig.Opera[0]]);
        await rig.SettleAsync();
        var before = rig.Queue.Upcoming.ToArray();
        Assert.That(before[0].Part, Is.EqualTo(QueuePart.Manual));

        await rig.Playback.Next();
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(rig.Opera[0]));
        await rig.Playback.PlayNext([rig.Opera[1]]);
        await rig.Playback.Next();
        await rig.SettleAsync();

        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(rig.Opera[1]));
        Assert.That(rig.Queue.Upcoming.Count(e => e.Part == QueuePart.Source), Is.EqualTo(3));
        Assert.That(rig.Queue.Upcoming.Select(e => e.EntryId), Is.Not.EqualTo(before.Skip(1).Select(e => e.EntryId)), "chosen anew");
    }

    [Test]
    public async Task AReactionRebuildsWhatComesNext()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
        await rig.SettleAsync();
        var next = rig.Queue.Upcoming.First();

        await rig.Taste.Reactions.NeverAsync(new(FeedbackTargetType.Recording, rig.Taste.Recording(next.TrackId), "Песня"), RecommendationSurfaces.MyRadio);
        await rig.SettleAsync();

        Assert.That(rig.Queue.Upcoming.Select(e => e.TrackId), Has.Exactly(3).Items.And.None.EqualTo(next.TrackId));
    }

    [Test]
    public async Task ATrackWithNothingNearbyHasNoRadio()
    {
        await using var rig = await Rig.CreateAsync();
        var lonely = await rig.Taste.TrackAsync("Одна", "Одиночка", ["полька"]);
        rig.Playback.StartAlbum();
        var before = rig.Queue;

        Assert.That(await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Track, lonely), "Радио · Одна"), Is.EqualTo(RecommendationOutcome.NothingSimilar));
        Assert.That(rig.Queue.Entries, Is.EqualTo(before.Entries), "what played goes on");
    }

    [Test]
    public async Task ARadioThatRunsOutSaysSo()
    {
        await using var rig = await Rig.CreateAsync(rock: 4, opera: 0);
        var ended = 0;
        rig.Endless.Ended += () => ended++;

        await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Track, rig.Rock[0]), "Радио");
        await rig.SettleAsync();
        while (rig.Queue.Upcoming.Any())
        {
            await rig.ListenAsync();
            await rig.SettleAsync();
        }

        Assert.That(ended, Is.EqualTo(1), "once, not for every look");
        Assert.That(rig.Queue.Current, Is.Not.Null, "the last track plays to its end");
    }

    [Test]
    public async Task ARadioGoesOnAfterTheProcessWasUnloaded()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Artist, await rig.Taste.ArtistAsync("Рок 0")), "Радио · Рок 0");
        await rig.SettleAsync();
        rig.Endless.Dispose();
        rig.Finish();
        rig.Finish();
        Assert.That(rig.Queue.Upcoming, Has.Exactly(1).Items);

        // A new feeder knows the radio from the queue alone.
        using var again = rig.Create();
        again.Start();
        await Rig.SettleAsync(again);

        Assert.That(rig.Queue.Upcoming, Has.Exactly(3).Items);
        Assert.That(rig.Queue.Source!.Id, Does.StartWith("artist:"));
    }

    [Test]
    public async Task TheSmartShuffleMarksItsTracksAndLeavesThePlaylistAlone()
    {
        await using var rig = await Rig.CreateAsync();
        var own = rig.Rock.Take(16).ToArray();
        var playlist = await rig.Taste.PlaylistAsync("Дорога", own);

        var inserted = await rig.Endless.PlaySmartShuffleAsync(new QueueSource(PlaybackSurfaces.Playlist, playlist.ToString(), "Дорога"), own, new Random(1));

        // At 30 % of the slider every sixth track of the playlist is followed by one of the app.
        Assert.That(inserted, Is.EqualTo(2));
        Assert.That(rig.Queue.Entries.Select((e, i) => (e, i)).Where(p => p.e.EffectiveOrigin.SurfaceType == RecommendationSurfaces.SmartShuffle).Select(p => p.i), Is.EqualTo(new[] { 6, 13 }));
        var order = rig.Queue.Entries.Where(e => own.Contains(e.TrackId)).Select(e => e.TrackId).ToArray();
        Assert.That(order, Is.Not.EqualTo(own), "the playlist is shuffled");
        Assert.That(rig.Queue.Entries.Where(e => own.Contains(e.TrackId)).Select(e => own[e.SourceIndex]), Is.EqualTo(order), "each entry keeps its place in the source");
        var marked = rig.Queue.Entries.Where(e => e.EffectiveOrigin.SurfaceType == RecommendationSurfaces.SmartShuffle).ToArray();
        Assert.That(marked.Select(e => e.TrackId), Has.Exactly(inserted).Items.And.None.Matches<long>(own.Contains));
        Assert.That(marked.Select(e => e.EffectiveOrigin.ExposureId), Has.None.Null);
        Assert.That(rig.Queue.Entries.Except(marked).Select(e => e.TrackId), Is.EquivalentTo(own), "every track of the playlist once");
        Assert.That(rig.Taste.Library.Read(c => c.Query("SELECT track_id FROM playlist_item WHERE playlist_id = @id ORDER BY pos", r => r.GetInt64(0), ("@id", playlist))), Is.EqualTo(own));

        // The usual shuffle only changes the order, and nothing of the app is left.
        await rig.Playback.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Playlist, playlist.ToString(), "Дорога"), own, Shuffle: true));
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EquivalentTo(own));
        Assert.That(rig.Queue.Entries.Select(e => e.EffectiveOrigin.SurfaceType), Has.None.EqualTo(RecommendationSurfaces.SmartShuffle));
    }

    [Test]
    public async Task AutoplayOpensWithAFullTrackAndLeavesTheAlbumIntact()
    {
        await using var rig = new Rig(await TasteRig.CreateAsync());
        var seed = await rig.Taste.TrackAsync("Outro", "One", ["rock"]);
        var shortTrack = await rig.Taste.TrackAsync("Short", "Two", ["rock"], durationMs: 15_000);
        var full = await rig.Taste.TrackAsync("Road", "Three", ["rock"]);
        await rig.Taste.LikeAsync(shortTrack);
        await rig.Playback.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "7", "Album"), [seed]));
        await rig.Playback.SetAutoplay(true);
        await rig.SettleAsync();
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(seed));
        Assert.That(rig.Guesses.Select(e => e.TrackId), Is.EqualTo(new[] { full, shortTrack }));
    }

    [Test]
    public async Task AutoplayFillsItsSectionOnlyWhenItIsOnAndFollowsTheEndOfTheQueue()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Playback.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "7", "Альбом"), rig.Rock.Take(3).ToArray()));
        await rig.SettleAsync();
        Assert.That(rig.Guesses, Is.Empty, "off by default");

        await rig.Playback.SetAutoplay(true);
        await rig.SettleAsync();
        Assert.That(rig.Guesses, Has.Length.EqualTo(EndlessQueue.AutoplayAhead));
        Assert.That(rig.Guesses.Select(e => e.TrackId), Has.None.Matches<long>(rig.Rock.Take(3).Contains));
        Assert.That(rig.Guesses.Count(e => rig.Rock.Contains(e.TrackId)), Is.GreaterThanOrEqualTo(8), "similar to the last tracks of the queue");

        await rig.Playback.Next();
        await rig.Playback.Next();
        await rig.Playback.Next();
        await rig.SettleAsync();
        Assert.That(rig.Queue.Current!.EffectiveOrigin.SurfaceType, Is.EqualTo(RecommendationSurfaces.Autoplay), "the music goes on");

        await rig.Playback.SetAutoplay(false);
        await rig.SettleAsync();
        Assert.That(rig.Guesses, Is.Empty);
    }

    [Test]
    public async Task TracksTheQueuePassesOverAreNoStockOfTheAutoplay()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Playback.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "7", "Альбом"), rig.Rock.Take(3).ToArray()));
        await rig.Playback.SetAutoplay(true);
        await rig.SettleAsync();

        var disliked = rig.Playback.Catalogue.Disliked;
        disliked.UnionWith(rig.Guesses.Skip(2).Select(e => e.TrackId));
        rig.Playback.Engine.OnTracksAnswered();
        await rig.SettleAsync();

        Assert.That(rig.Guesses.Count(e => !disliked.Contains(e.TrackId)), Is.EqualTo(EndlessQueue.AutoplayAhead));
    }

    [Test]
    public async Task AStationInThePlayer_GetsNoRecommendationsAndRecordsNoExposures()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
        await rig.SettleAsync();
        var upcoming = rig.Queue.Upcoming.Select(e => e.TrackId).ToArray();
        var exposures = rig.Count("SELECT count(*) FROM exposure");

        await rig.Playback.StartRadio(new Core.InternetRadio.RadioStation(Core.InternetRadio.RadioSource.Url, null, "Станция", "http://s.example:8000/live"));
        // A reaction while the station plays would choose the saved queue anew.
        await rig.Taste.Reactions.NeverAsync(new(FeedbackTargetType.Recording, rig.Taste.Recording(upcoming[0]), "Песня"), RecommendationSurfaces.MyRadio);
        await rig.SettleAsync();
        Assert.That(rig.Playback.State.Radio, Is.Not.Null);
        Assert.That(rig.Queue.Upcoming.Select(e => e.TrackId), Is.EqualTo(upcoming), "the saved queue is not touched while a station plays");
        Assert.That(rig.Count("SELECT count(*) FROM exposure"), Is.EqualTo(exposures), "nothing was shown, nothing is recorded");

        await rig.Playback.EndRadio();
        await rig.SettleAsync();
        Assert.That(rig.Queue.Upcoming.Select(e => e.TrackId), Has.Exactly(3).Items.And.None.EqualTo(upcoming[0]),
            "the reaction counts once the queue plays again");
    }

    [Test]
    public async Task ASmallCollectionComesRoundWhenItsTracksHaveRested()
    {
        await using var rig = await Rig.CreateAsync(rock: 20, opera: 0);
        await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
        await rig.SettleAsync();
        var last = new Dictionary<long, int>();
        var again = 0;
        for (var i = 0; i < 50; i++)
        {
            Assert.That(rig.Queue.Upcoming, Is.Not.Empty, "after " + i + " tracks of a quarter of an hour");
            var track = rig.Queue.Current!.TrackId;
            if (last.TryGetValue(track, out var before))
            {
                again++;
                Assert.That(i - before, Is.GreaterThanOrEqualTo(16), "four hours of rest");
            }

            last[track] = i;
            rig.Taste.Library.Time.Advance(TimeSpan.FromMinutes(15));
            await rig.ListenAsync();
            await rig.SettleAsync();
        }

        Assert.That(again, Is.GreaterThanOrEqualTo(30), "more than one pass");
    }

    [Test]
    public async Task TheTrackAfterAnEarlySkipIsChosenWithTheSkipInMind()
    {
        await using var rig = await Rig.CreateAsync(rock: 10, opera: 10);
        foreach (var track in rig.Opera.Take(2))
        {
            await rig.Taste.ListenAsync(track, ago: TimeSpan.FromDays(5));
        }

        await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
        await rig.SettleAsync();
        while (rig.IsRock(rig.Queue.Current!.TrackId) != rig.IsRock(rig.Queue.Upcoming.First().TrackId))
        {
            rig.Finish();
            await rig.SettleAsync();
        }

        var (skipped, queued) = (rig.Queue.Current!.TrackId, rig.Queue.Upcoming.First().TrackId);
        rig.Playback.Player.PositionMs = 8_000;
        await rig.Playback.Next();
        Assert.That(rig.Queue.Current!.TrackId, Is.Not.EqualTo(queued), "what stood next is of the same kind");
        Assert.That(rig.IsRock(rig.Queue.Current.TrackId), Is.Not.EqualTo(rig.IsRock(skipped)));
        Assert.That(rig.Queue.Current.EffectiveOrigin.ExposureId, Is.Not.Null, "recorded as chosen by the app");
        Assert.That(rig.Queue.History.Last().TrackId, Is.EqualTo(skipped));
    }

    [Test]
    public async Task ATrackOfTheOwnerStillGoesFirstAfterASkipAndALateSkipSaysNothing()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
        await rig.SettleAsync();
        var queued = rig.Queue.Upcoming.First().TrackId;
        rig.Playback.Player.PositionMs = 120_000;
        await rig.Playback.Next();
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(queued), "two minutes of a track are no refusal");
        await rig.SettleAsync();

        await rig.Playback.PlayNext([rig.Opera[3]]);
        await rig.SettleAsync();
        rig.Playback.Player.PositionMs = 5_000;
        await rig.Playback.Next();
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(rig.Opera[3]));
        await rig.SettleAsync();
        Assert.That(rig.Queue.Upcoming.Count(e => e.Part == QueuePart.Source), Is.EqualTo(3));
    }

    [Test]
    public async Task AHeartBringsMoreOfTheArtistAndNeverTwiceInARow()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
        await rig.SettleAsync();
        while (rig.IsRock(rig.Queue.Current!.TrackId))
        {
            rig.Finish();
            await rig.SettleAsync();
        }

        var artist = rig.ArtistOf(rig.Queue.Current!.TrackId);
        int Near() => rig.Queue.Upcoming.Count(e => !rig.IsRock(e.TrackId));
        Assert.That(rig.Queue.Upcoming.Select(e => rig.ArtistOf(e.TrackId)), Has.None.EqualTo(artist));
        var before = Near();

        await rig.Taste.LikeAsync(rig.Queue.Current.TrackId);
        await rig.Favorites.AddAsync(rig.Queue.Current.TrackId, "test");
        await rig.SettleAsync();

        var after = rig.Queue.Upcoming.Select(e => rig.ArtistOf(e.TrackId)).ToArray();
        Assert.That(after, Has.None.EqualTo(artist), "the next three places go to other artists");
        Assert.That(Near(), Is.GreaterThanOrEqualTo(before), "and no less of the style");

        // The queue only looks three tracks ahead. Watch the next few refills for the loved artist.
        for (var i = 0; i < 5; i++)
        {
            rig.Finish();
            await rig.SettleAsync();
            if (rig.Queue.Upcoming.Any(e => rig.ArtistOf(e.TrackId) == artist)) return;
        }
        Assert.Fail("the loved artist should come back after the gap");
    }

    [Test]
    public async Task AnotherAlbumOfTheSameArtistIsSomethingSimilar()
    {
        await using var rig = new Rig(await TasteRig.CreateAsync());
        var taste = rig.Taste;
        var first = await taste.ReleaseAsync("Первый", "Единственный");
        var second = await taste.ReleaseAsync("Второй", "Единственный");
        var own = await taste.TrackAsync("Из первого", "Единственный", release: first);
        var other = await taste.TrackAsync("Из второго", "Единственный", release: second);

        Assert.That(await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Album, first), "Радио · Первый"), Is.EqualTo(RecommendationOutcome.Ready));
        await rig.SettleAsync();
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new[] { own }).Or.EqualTo(new[] { other }), "two tracks of one artist never stand together, so it is a short radio");

        Assert.That(await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Track, own), "Радио · Из первого"), Is.EqualTo(RecommendationOutcome.Ready));
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(own));
        Assert.That(await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Artist, await taste.ArtistAsync("Единственный")), "Радио"), Is.EqualTo(RecommendationOutcome.NothingSimilar),
            "every track is of the seed itself");
    }

    [Test]
    public async Task ARepeatSwitchedOnWhileTheTracksWereChosenLeavesNoSection()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Playback.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "7", "Альбом"), rig.Rock.Take(3).ToArray()));
        await rig.SettleAsync();
        rig.Playback.Refilling = _ =>
        {
            rig.Playback.Refilling = null;
            rig.Playback.Engine.SetRepeat(RepeatMode.All);
        };

        await rig.Playback.SetAutoplay(true);
        await rig.SettleAsync();
        Assert.That(rig.Queue.Repeat, Is.EqualTo(RepeatMode.All));
        Assert.That(rig.Guesses, Is.Empty);

        rig.Playback.Engine.SetRepeat(RepeatMode.Off);
        await rig.SettleAsync();
        Assert.That(rig.Guesses, Has.Length.EqualTo(EndlessQueue.AutoplayAhead), "the queue has an end again");

        await rig.Playback.SetAutoplay(false);
        await rig.SettleAsync();
        rig.Finish();
        rig.Finish();
        await rig.SettleAsync();
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(rig.Rock[2]));
        Assert.That(rig.Queue.Upcoming, Is.Empty, "without «Автопродолжение» the music stops at the end");
    }

    [Test]
    public async Task ATrackPutIntoTheQueueWhileItWasRebuiltDoesNotLoseTheRebuild()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
        await rig.SettleAsync();
        var refused = rig.Queue.Upcoming.Select(e => e.TrackId).ToArray();
        rig.Playback.Refilling = refill =>
        {
            if (!refill.OnSkip)
            {
                rig.Playback.Refilling = null;
                rig.Playback.Engine.Insert([rig.Opera[0]], next: true);
            }
        };

        await rig.Taste.Reactions.NeverAsync(new(FeedbackTargetType.Recording, rig.Taste.Recording(refused[0]), "Песня"), RecommendationSurfaces.MyRadio);
        await rig.SettleAsync();

        Assert.That(rig.Queue.Upcoming.First().TrackId, Is.EqualTo(rig.Opera[0]));
        Assert.That(rig.Queue.Upcoming.Where(e => e.Part == QueuePart.Source).Select(e => e.TrackId), Has.Exactly(3).Items.And.None.EqualTo(refused[0]));
    }

    [Test]
    public async Task ContinueRestartsEachSeedWithNewRecommendationsInsteadOfRestoringTheOldQueue()
    {
        await using var rig = await Rig.CreateAsync();
        var library = rig.Taste.Library;
        var repo = new ResumePointRepository(library.Writer);
        var points = new ResumePointStore(repo, library.Time, library.Log.For<ResumePointStore>());
        using var resume = new ContinueService(library.Database, repo, points, library.Events,
            new DatabaseContinuePlaylistSource(library.Database), rig.Playback.Catalogue, rig.Playback,
            library.Log.For<ContinueService>(), radio: rig.Endless);
        var artist = new RadioSeed(RadioSeedKind.Artist, rig.ArtistOf(rig.Rock[0]));
        var calm = RadioSeed.Of(RadioMood.Calm);
        foreach (var track in rig.Rock)
        {
            await rig.Taste.SoundAsync(track, TasteRig.Near(0, (int)track), relaxed: 0.9, arousal: 3);
        }

        foreach (var seed in new[] { RadioSeed.MyRadio, calm, artist })
        {
            var title = seed == artist ? "Радио · Рок 0" : seed == calm ? "Моё радио · Спокойное" : "Моё радио";
            await rig.Endless.PlayAsync(seed, title);
            await rig.SettleAsync();
            points.OnSnapshotSaved(new(rig.Queue, 47000));
            await points.FlushAsync();
        }

        var items = await resume.GetRecentAsync();
        Assert.That(items.Select(i => i.Title), Is.EqualTo(new[] { "Радио · Рок 0", "Моё радио · Спокойное", "Моё радио" }));
        var culture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = TestLanguage.English;
            using var reopened = new ContinueService(library.Database, repo, points, library.Events,
                new DatabaseContinuePlaylistSource(library.Database), rig.Playback.Catalogue, rig.Playback,
                library.Log.For<ContinueService>(), radio: rig.Endless);
            var english = await reopened.GetRecentAsync();
            Assert.That(english.Select(i => i.Title), Is.EqualTo(new[] { "Radio · Рок 0", "My Radio · Calm", "My Radio" }));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = culture;
        }
        foreach (var item in items.Reverse())
        {
            var before = rig.Playback.LastContext!.ListId;
            Assert.That(await resume.ResumeAsync(item.Target), Is.True);
            await rig.SettleAsync();
            Assert.That(RadioSeed.Of(rig.Queue.Source), Is.EqualTo(item.ObjectType != ResumeObjectType.MyRadio ? artist : item.ObjectId == 0 ? RadioSeed.MyRadio : calm));
            Assert.That(rig.Playback.LastContext!.StartPositionMs, Is.Zero);
            Assert.That(rig.Playback.LastContext.ListId, Is.Not.EqualTo(before));
        }
    }

    internal sealed class Rig : IAsyncDisposable
    {
        internal Rig(TasteRig taste)
        {
            Taste = taste;
            Network = new FakeNetworkPlayback(taste.Network);
            Playback.Engine.Network = Network;
            Network.Changed += Playback.Engine.OnNetworkTracksChanged;
            Endless = Create();
            Endless.Start();
        }

        internal TasteRig Taste { get; }

        internal CoordinatorPlayback Playback { get; } = new(3);

        internal FakeNetworkPlayback Network { get; }

        internal EndlessQueue Endless { get; }

        internal List<long> Rock { get; } = [];

        internal List<long> Opera { get; } = [];

        internal PlaybackQueue Queue => Playback.State.Queue;

        internal MemoryFavorites Favorites { get; } = new();

        internal bool IsRock(long track) => Rock.Contains(track);

        internal long ArtistOf(long track) => Taste.Library.Read(c =>
            c.Scalar<long>("SELECT artist_id FROM recording_artist WHERE recording_id = (SELECT recording_id FROM track WHERE id = @id)", ("@id", track)));

        internal QueueEntry[] Guesses => Queue.Upcoming.Where(e => e.Part == QueuePart.Autoplay).ToArray();

        internal static async Task<Rig> CreateAsync(int rock = 40, int opera = 20)
        {
            var taste = await TasteRig.CreateAsync();
            var rig = new Rig(taste);
            for (var i = 0; i < rock; i++)
            {
                rig.Rock.Add(await taste.TrackAsync("Рок-песня " + i, "Рок " + i % 10, ["рок"]));
            }

            for (var i = 0; i < opera; i++)
            {
                rig.Opera.Add(await taste.TrackAsync("Ария " + i, "Опера " + i % 5, ["опера"]));
            }

            foreach (var track in rig.Rock.Take(3))
            {
                await taste.ListenAsync(track, ago: TimeSpan.FromDays(5));
            }

            return rig;
        }

        internal EndlessQueue Create() => new(Playback, Taste.Recommender, Taste.Exposures, Taste.Reactions, Taste.Settings, NullLogger<EndlessQueue>.Instance, Favorites, network: Taste.Network);

        internal Task SettleAsync() => SettleAsync(Endless);

        internal static async Task SettleAsync(EndlessQueue endless)
        {
            Task pending;
            do
            {
                pending = endless.Pending;
                await pending.WaitAsync(TimeSpan.FromSeconds(20));
            }
            while (pending != endless.Pending);
        }

        /// <summary>
        /// The current track plays to its end and the next one begins by itself.
        /// </summary>
        internal void Finish()
        {
            Playback.Player.Seek(Playback.Player.CurrentIndex + 1, 0);
            Playback.Engine.OnMediaTransition();
        }

        /// <summary>
        /// The same, and the journal knows that the track sounded.
        /// </summary>
        internal async Task ListenAsync()
        {
            await Taste.ListenAsync(Queue.Current!.TrackId, automatic: true, surface: RecommendationSurfaces.MyRadio);
            Finish();
        }

        internal long Count(string sql) => Taste.Library.Count(sql);

        public async ValueTask DisposeAsync()
        {
            Endless.Dispose();
            await Taste.DisposeAsync();
        }
    }
}
