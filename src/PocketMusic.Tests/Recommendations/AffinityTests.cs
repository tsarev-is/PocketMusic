using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// Affinities: explicit signals, decay, priors, the mood of the day, the reset and the cache.
/// </summary>
public sealed class AffinityTests
{
    private static readonly TimeSpan Year = TimeSpan.FromDays(365);

    [Test]
    public async Task ArtistRadioRanksPlayableArtistsOnceAndPrefersAReleaseCover()
    {
        await using var rig = await TasteRig.CreateAsync();
        for (var i = 1; i <= 16; i++)
            await rig.LikeAsync(await rig.TrackAsync("Песня", $"Группа {i}"));
        var release = await rig.ReleaseAsync("Альбом", "Группа 2");
        var track = await rig.TrackAsync("Ещё", "Группа 2", release: release);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime)
            VALUES (1,'one','folder','a','image/png'),(2,'two','folder','b','image/png');
            UPDATE file SET publish_state='missing' WHERE id=1;
            UPDATE release SET artwork_id=1 WHERE id=@release;
            UPDATE file SET artwork_id=2 WHERE id=@track;
            """, ("@release", release), ("@track", track)));
        var artists = await rig.Affinities.RadioArtistsAsync();
        Assert.That(artists.Select(a => a.Id), Is.EqualTo(Enumerable.Range(2, 12)));
        Assert.That(artists.First().ArtworkId, Is.EqualTo(1));
    }

    [Test]
    public async Task AddingToAPlaylistIsWorthMoreThanOneFinish()
    {
        await using var rig = await TasteRig.CreateAsync();
        var listed = await rig.TrackAsync("Первая", "А");
        var finished = await rig.TrackAsync("Вторая", "Б");

        await rig.PlaylistAsync("Дорога", [listed]);
        await rig.ListenAsync(finished);

        Assert.That(await rig.OfAsync(listed), Is.GreaterThan(await rig.OfAsync(finished)));
    }

    [Test]
    public async Task TheTrashCostsLessThanLessLikeThis()
    {
        await using var rig = await TasteRig.CreateAsync();
        var trashed = await rig.TrackAsync("Первая", "А");
        var disliked = await rig.TrackAsync("Вторая", "Б");
        var before = await rig.OfAsync(trashed);

        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE track SET state = 'trashed', trashed_at = @now WHERE id = @id", ("@now", rig.Now.ToUnixTimeMilliseconds()), ("@id", trashed)));
        await rig.Reactions.ReactAsync(disliked, TasteReaction.LessLike, "test");

        var after = await rig.OfAsync(trashed);
        Assert.That(after, Is.LessThan(before));
        Assert.That(await rig.OfAsync(disliked), Is.LessThan(after));
    }

    [Test]
    public async Task AnOldSkipIsAlmostForgottenAndAnOldHeartIsNot()
    {
        await using var rig = await TasteRig.CreateAsync();
        var untouched = await rig.TrackAsync("Новая", "А");
        var skipped = await rig.TrackAsync("Первая", "Б");
        var fresh = await rig.TrackAsync("Вторая", "В");
        var loved = await rig.TrackAsync("Третья", "Г");
        var neutral = await rig.OfAsync(untouched);

        await rig.SkipAsync(skipped, ago: Year);
        await rig.SkipAsync(fresh);
        await rig.LikeAsync(loved, Year);

        Assert.That(neutral - await rig.OfAsync(skipped), Is.LessThan((neutral - await rig.OfAsync(fresh)) / 4).And.GreaterThanOrEqualTo(0));
        Assert.That(await rig.OfAsync(loved), Is.GreaterThan(neutral + 0.15));
    }

    [Test]
    public async Task ANewTrackTakesTheAffinityOfItsArtist()
    {
        await using var rig = await TasteRig.CreateAsync();
        var heard = await rig.TrackAsync("Хит", "Любимые");
        var next = await rig.TrackAsync("Новая", "Любимые");
        var unknown = await rig.TrackAsync("Другая", "Неизвестные");
        for (var i = 0; i < 5; i++)
        {
            await rig.ListenAsync(heard, ago: TimeSpan.FromDays(i));
        }

        Assert.That(await rig.OfAsync(next), Is.GreaterThan(await rig.OfAsync(unknown)));
        Assert.That(await rig.OfAsync(unknown), Is.EqualTo(0.5 + TasteTuning.LibraryBonus).Within(1e-9), "neutral with the bonus of the library");
    }

    [Test]
    public async Task ASkipOfALovedTrackHoldsItForTheDayAndKeepsItsAffinity()
    {
        await using var rig = await TasteRig.CreateAsync();
        var loved = await rig.TrackAsync("Любимая", "Группа");
        await rig.TrackAsync("Другая", "Вторая");
        await rig.LikeAsync(loved, TimeSpan.FromDays(3));
        await rig.ListenAsync(loved, ago: TimeSpan.FromDays(2));
        var before = await rig.OfAsync(loved);

        await rig.SkipAsync(loved, 5);

        Assert.That(await rig.OfAsync(loved), Is.EqualTo(before).Within(1e-9));
        Assert.That(await rig.RadioAsync(), Has.No.Member(loved));

        // The skip was at noon: at eleven in the evening the cooldown is over, the day is not.
        rig.Library.Time.Advance(TimeSpan.FromHours(11));
        Assert.That(await rig.RadioAsync(), Has.No.Member(loved));

        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        Assert.That(await rig.RadioAsync(), Has.Member(loved));
        Assert.That(await rig.OfAsync(loved), Is.EqualTo(before).Within(0.01));
    }

    [Test]
    public async Task TheStyleOfTodayLeadsTheRadioAndNotTheMixes()
    {
        await using var rig = await TasteRig.CreateAsync();
        var old = await rig.TrackAsync("Джаз 1", "Джазисты", ["Jazz"]);
        for (var i = 0; i < 12; i++)
        {
            await rig.ListenAsync(old, ago: TimeSpan.FromDays(10 + i));
        }

        var today = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            today.Add(await rig.TrackAsync("Техно " + i, "Техно " + i, ["Techno"]));
            await rig.ListenAsync(today[^1], ago: TimeSpan.FromHours(1));
        }

        var jazz = await rig.TrackAsync("Джаз новый", "Новый джаз", ["Jazz"]);
        var techno = await rig.TrackAsync("Техно новое", "Новое техно", ["Techno"]);

        var radio = (await rig.AskAsync()).Tracks.ToDictionary(t => t.Track.TrackId);
        var mix = (await rig.AskAsync(surface: RecommendationSurfaces.Mix)).Tracks.ToDictionary(t => t.Track.TrackId);

        Assert.That(radio[techno].Score, Is.GreaterThan(radio[jazz].Score));
        Assert.That(mix[jazz].Score, Is.GreaterThan(mix[techno].Score));
    }

    [Test]
    public async Task TheCacheEqualsTheFullCalculationAfterAnyChange()
    {
        await using var rig = await TasteRig.CreateAsync();
        var tracks = new List<long>();
        for (var i = 0; i < 8; i++)
        {
            tracks.Add(await rig.TrackAsync("Песня " + i, "Группа " + i % 3, ["Rock"]));
        }

        async Task SameAsync(string change)
        {
            var cached = new List<double>();
            foreach (var track in tracks)
            {
                cached.Add(await rig.OfAsync(track));
            }

            await rig.Affinities.RebuildAsync();
            for (var i = 0; i < tracks.Count; i++)
            {
                Assert.That(cached[i], Is.EqualTo(await rig.OfAsync(tracks[i])).Within(1e-9), $"{change}: track {i}");
            }
        }

        for (var i = 0; i < 6; i++)
        {
            await rig.ListenAsync(tracks[i], ago: TimeSpan.FromDays(i));
        }

        await SameAsync("listens");
        await rig.LikeAsync(tracks[0]);
        await SameAsync("a heart");
        var playlist = await rig.PlaylistAsync("Дорога", [tracks[1], tracks[6]]);
        await rig.ListenAsync(tracks[2], surface: "playlist", surfaceId: playlist.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await SameAsync("a playlist");
        await new PlaylistService(rig.Library.Writer, rig.Library.Time).SetExcludedAsync(playlist, true);
        await SameAsync("a playlist that is not counted");
        var reaction = await rig.Reactions.ReactAsync(tracks[3], TasteReaction.LessLike, "test");
        await SameAsync("a reaction");
        rig.Library.Time.Advance(TimeSpan.FromDays(30));
        await SameAsync("a month");
        await rig.Reactions.UndoAsync(reaction!);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM feedback"));
        await SameAsync("everything taken back");
    }

    [Test]
    public async Task APlaylistThatIsNotCountedGivesNoSignalsAndNoEdges()
    {
        await using var rig = await TasteRig.CreateAsync();
        var tracks = new[] { await rig.TrackAsync("Шум", "Дождь"), await rig.TrackAsync("Ветер", "Лес"), await rig.TrackAsync("Гроза", "Дождь"), await rig.TrackAsync("Листья", "Лес") };
        var before = await rig.OfAsync(tracks[0]);
        var playlist = await rig.PlaylistAsync("Для сна", tracks);
        await new PlaylistService(rig.Library.Writer, rig.Library.Time).SetExcludedAsync(playlist, true);

        await rig.ListenAsync(tracks[0], surface: "playlist", surfaceId: playlist.ToString(System.Globalization.CultureInfo.InvariantCulture), session: "night");
        await rig.ListenAsync(tracks[1], surface: "playlist", surfaceId: playlist.ToString(System.Globalization.CultureInfo.InvariantCulture), session: "night");
        await rig.Graph.RebuildLocalAsync();

        Assert.That(await rig.OfAsync(tracks[0]), Is.EqualTo(before).Within(1e-9));
        Assert.That(rig.Library.Count("SELECT count(*) FROM artist_edge"), Is.Zero);
        Assert.That(rig.Library.Count("SELECT count(*) FROM play_event"), Is.EqualTo(2), "the history keeps the listens");

        await new PlaylistService(rig.Library.Writer, rig.Library.Time).SetExcludedAsync(playlist, false);
        await rig.Graph.RebuildLocalAsync();
        Assert.That(await rig.OfAsync(tracks[0]), Is.GreaterThan(before));
        Assert.That(rig.Library.Count("SELECT count(*) FROM artist_edge"), Is.EqualTo(1));
    }

    [Test]
    public async Task AResetKeepsHeartsAndForgetsTheRest()
    {
        await using var rig = await TasteRig.CreateAsync();
        var heard = await rig.TrackAsync("Слышанная", "А");
        var loved = await rig.TrackAsync("Любимая", "Б");
        var listed = await rig.TrackAsync("В списке", "В");
        var neutral = await rig.OfAsync(heard);
        await rig.ListenAsync(heard, ago: TimeSpan.FromDays(1));
        await rig.LikeAsync(loved, TimeSpan.FromDays(1));
        await rig.PlaylistAsync("Дорога", [listed]);
        var withHeart = await rig.OfAsync(loved);
        rig.Library.Time.Advance(TimeSpan.FromMinutes(1));

        await new TasteReset(rig.Affinities, rig.Graph).ResetAsync();

        Assert.That(await rig.OfAsync(heard), Is.EqualTo(neutral).Within(1e-9));
        Assert.That(await rig.OfAsync(listed), Is.EqualTo(neutral).Within(1e-9));
        Assert.That(await rig.OfAsync(loved), Is.EqualTo(withHeart).Within(1e-3));
        Assert.That(rig.Library.Count("SELECT count(*) FROM play_event"), Is.EqualTo(1));
        Assert.That(rig.Library.Count("SELECT count(*) FROM playlist_item"), Is.EqualTo(1));

        await rig.ListenAsync(heard);
        Assert.That(await rig.OfAsync(heard), Is.GreaterThan(neutral), "signals after the reset count");
    }

    [Test]
    public async Task TheGraphForgetsAPlaylistAsSoonAsItIsLeftOut()
    {
        await using var rig = await TasteRig.CreateAsync();
        var tracks = new List<long>();
        for (var i = 0; i < 6; i++)
        {
            tracks.Add(await rig.TrackAsync("Песня " + i, i % 2 == 0 ? "А" : "Б"));
        }

        var artist = await rig.ArtistAsync("А");
        var playlist = await rig.PlaylistAsync("Для сна", [.. tracks]);
        await rig.Graph.RebuildLocalAsync();
        Assert.That(await rig.Graph.SimilarAsync(artist), Has.Count.EqualTo(1));
        var service = new PlaylistService(rig.Library.Writer, rig.Library.Time);

        await service.SetExcludedAsync(playlist, true);
        Assert.That((await rig.Graph.LoadAsync()).Count, Is.Zero);
        Assert.That(await rig.Graph.SimilarAsync(artist), Is.Empty);

        await service.SetExcludedAsync(playlist, false);
        await rig.RadioAsync();
        Assert.That(rig.Library.Count("SELECT count(*) FROM artist_edge WHERE kind = 'cooc_own'"), Is.EqualTo(1), "the radio reads the graph as it is now");
        Assert.That(rig.Library.Count("SELECT count(*) FROM graph_stale"), Is.Zero);
    }

    [Test]
    public async Task ASkipOfALovedTrackIsSeenInTheShortProfileOnly()
    {
        await using var rig = await TasteRig.CreateAsync();
        var loved = await rig.TrackAsync("Любимая", "А", ["Rock"]);
        await rig.LikeAsync(loved, TimeSpan.FromDays(30));
        await rig.ListenAsync(loved, ago: TimeSpan.FromDays(10));
        var recording = rig.Recording(loved);
        var artist = await rig.ArtistAsync("А");
        var before = await rig.Affinities.LoadAsync();
        Assert.That(before.RecentTrack(recording).Value, Is.EqualTo(0.5));

        await rig.SkipAsync(loved);
        var after = await rig.Affinities.LoadAsync();

        Assert.Multiple(() =>
        {
            Assert.That(after.RecentTrack(recording).Value, Is.LessThan(0.5));
            Assert.That(after.Track(recording, [artist]).Value, Is.EqualTo(before.Track(recording, [artist]).Value).Within(1e-9));
            Assert.That(after.RecentArtist(artist), Is.EqualTo(before.RecentArtist(artist)), "the artist has nothing to do with it");
            Assert.That(after.RecentStyle("rock"), Is.EqualTo(before.RecentStyle("rock")));
        });
        rig.Library.Time.Advance(TimeSpan.FromDays(4));
        Assert.That((await rig.Affinities.LoadAsync()).RecentTrack(recording).Value, Is.EqualTo(0.5));
    }
}
