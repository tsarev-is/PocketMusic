using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;

namespace PocketMusic.Tests.Recommendations;

public sealed class RecommendationChoiceTests
{
    [TestCase(RecommendationSurfaces.MyRadio)]
    [TestCase(RecommendationSurfaces.Radio)]
    [TestCase(RecommendationSurfaces.Autoplay)]
    [TestCase(RecommendationSurfaces.SmartShuffle)]
    public async Task OnlyHeartsLetShortTracksAndAlbumMarkersThrough(string surface)
    {
        await using var rig = await TasteRig.CreateAsync();
        var number = 0;
        Task<long> Add(string title, long duration = 180_000) => rig.TrackAsync(title, "Band " + ++number, ["rock"], durationMs: duration);
        var seed = await Add("Seed");
        foreach (var title in new[] { "аутро", "СКИТ 4", "Интро", "Вступление", "интерлюдия", "Skit", "Intro", "Outro", "Interlude", "Prelude", "Da gewesen (Outro) [Instrumental]" })
            await Add(title);
        await Add("Brief", 59_999);
        await rig.NetworkTrackAsync("Intro", "Outside", ["rock"]);
        var shortTrack = await Add("Short", 15_000);
        var intro = await Add("Intro 2");
        await rig.LikeAsync(shortTrack);
        await rig.LikeAsync(intro);
        long[] kept = [shortTrack, intro, await Add("Exactly", 60_000), await Add("Скиталец"), await Add("Intro to the City"), await Add("A Prelude to Love")];
        var request = new RecommendationRequest(surface, 50)
        {
            Except = [seed],
            Seed = surface == RecommendationSurfaces.Radio ? new RadioSeed(RadioSeedKind.Track, seed) : null,
            SeedTracks = surface is RecommendationSurfaces.Autoplay or RecommendationSurfaces.SmartShuffle ? [seed] : null,
        };

        var tracks = (await rig.Recommender.RecommendAsync(request)).Tracks;

        Assert.That(tracks.Select(t => t.Track.TrackId), Is.EquivalentTo(kept));
    }

    [Test]
    public async Task InstrumentalVersionsNeedEvidenceAndNeverDoubleTheOriginal()
    {
        await using var rig = await TasteRig.CreateAsync();
        var version = await rig.TrackAsync("Home [Instrumental]", "A");
        var original = await rig.TrackAsync("Home", "A");
        var tagged = await rig.TrackAsync("Alone", "B", version: "instrumental");
        var album = await rig.ReleaseAsync("Streets (Instrumentals)", "C");
        var onAlbum = await rig.TrackAsync("Corner", "C", release: album);
        var other = await rig.TrackAsync("Home", "D");
        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { original, other }));

        await rig.LikeAsync(version);
        await rig.LikeAsync(tagged);
        await rig.ListenAsync(onAlbum, ago: TimeSpan.FromDays(2));
        await rig.ListenAsync(onAlbum, ago: TimeSpan.FromDays(3));

        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { original, other, tagged, onAlbum }));
    }

    [Test]
    public async Task AskingForInstrumentalsAllowsAVersionWhenTheOriginalHasVocals()
    {
        await using var rig = await TasteRig.CreateAsync();
        var original = await rig.TrackAsync("Home", "A");
        var version = await rig.TrackAsync("Home (Instrumental)", "A");
        await rig.SoundAsync(original, TasteRig.Near(0, 1), voice: 0.9);
        await rig.SoundAsync(version, TasteRig.Near(0, 2), voice: 0.1);
        await rig.Settings.SetAsync(RecommendationSettings.Voice, VoiceFilter.Instrumental);
        Assert.That(await rig.RadioAsync(), Is.EqualTo(new[] { version }));
    }

    [Test]
    public async Task AHeartCanKeepAnIntroWithoutMakingItTheOpener()
    {
        await using var rig = await TasteRig.CreateAsync();
        var intro = await rig.TrackAsync("Intro", "One");
        var favorite = await rig.TrackAsync("Road", "Two");
        await rig.LikeAsync(intro);
        await rig.LikeAsync(favorite);
        await rig.TrackAsync("Wild", "Three");
        var start = new RecommendationRequest(RecommendationSurfaces.MyRadio, 3) { Starts = true, Novelty = 1 };
        var tracks = (await rig.Recommender.RecommendAsync(start)).Tracks;
        Assert.That(tracks[0].Track.TrackId, Is.EqualTo(favorite));
        Assert.That(tracks.Select(t => t.Track.TrackId), Does.Contain(intro));
    }

    [Test]
    public async Task AHeartedIntroDoesNotOpenTheFavoritesMix()
    {
        await using var rig = await EditionRig.CreateAsync();
        var intro = await rig.Taste.TrackAsync("Intro", "One");
        var full = await rig.Taste.TrackAsync("Road", "Two");
        foreach (var id in new[] { intro, full })
        {
            await rig.Taste.LikeAsync(id);
            await rig.Taste.ListenAsync(id, ago: TimeSpan.FromDays(10));
        }
        var mix = await rig.MakeAsync(EditionCatalog.FavoritesMix);
        Assert.That(EditionRig.Tracks(mix), Is.EqualTo(new[] { full, intro }));
    }

    [Test]
    public async Task ARefillRemembersAllThreePreviousArtists()
    {
        await using var rig = await TasteRig.CreateAsync();
        long[] last = [await rig.TrackAsync("One", "A"), await rig.TrackAsync("Two", "B"), await rig.TrackAsync("Three", "C")];
        await rig.LikeAsync(await rig.TrackAsync("Again", "A"));
        await rig.TrackAsync("More", "B");
        var other = await rig.TrackAsync("Other", "D");
        var request = new RecommendationRequest(RecommendationSurfaces.MyRadio, 1) { Session = last, Except = last, PreviousTrackId = last[^1] };

        Assert.That((await rig.Recommender.RecommendAsync(request)).Tracks.Single().Track.TrackId, Is.EqualTo(other));
    }

    [Test]
    public async Task RadioUsesTheWholeCollectionBeforeRepeatingAnArtistTooOften()
    {
        await using var rig = await TasteRig.CreateAsync();
        for (var i = 0; i < 20; i++)
            await rig.LikeAsync(await rig.TrackAsync("Favorite " + i, "Band"));
        for (var i = 0; i < 30; i++)
            await rig.TrackAsync("Other " + i, "Other " + i);
        var radio = (await rig.AskAsync(20)).Tracks;
        Assert.That(radio, Has.Count.EqualTo(20));
        AssertSpread(radio.Select(t => t.Track.ArtistIds.Single().ToString()).ToArray());
    }

    [Test]
    public async Task AShortMixAndDiscoveriesSkipFillersAndOpenCloseToTheTaste()
    {
        await using var rig = await EditionRig.CreateAsync();
        var filler = await rig.Taste.TrackAsync("аутро", "SCHOKK", ["rap"]);
        var skit = await rig.Taste.TrackAsync("скит 4", "SCHOKK", ["rap"], durationMs: 15_000);
        var outro = await rig.Taste.TrackAsync("Da gewesen (Outro) [Instrumental]", "SCHOKK", ["rap"]);
        await rig.ArtistAsync("SCHOKK", 36, style: "rap");
        for (var i = 0; i < 5; i++)
            await rig.ArtistAsync("Other " + i, 5, style: "rap");
        var heart = await rig.Taste.TrackAsync("Favorite", "Other 2", ["rap"]);
        await rig.Taste.LikeAsync(heart);

        var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
        var discoveries = (await rig.ShownAsync(EditionCatalog.Discoveries))!;
        Assert.That(EditionRig.Tracks(mix).Concat(EditionRig.Tracks(discoveries)), Has.None.Matches<long>(id => id == filler || id == skit || id == outro));
        Assert.That(EditionRig.Tracks(mix)[0], Is.EqualTo(heart));
        Assert.That(discoveries.Rows[0].Artist, Is.EqualTo("Other 2"));
        AssertSpread(mix.Rows.Select(r => r.Artist).ToArray());
        AssertSpread(discoveries.Rows.Select(r => r.Artist).ToArray());
    }

    private static void AssertSpread(string[] artists)
    {
        Assert.That(artists.GroupBy(a => a).Max(g => g.Count()), Is.LessThanOrEqualTo((artists.Length + 4) / 5));
        for (var i = 0; i < artists.Length; i++)
            Assert.That(artists.Skip(i + 1).Take(3), Does.Not.Contain(artists[i]), $"after row {i}");
    }
}
