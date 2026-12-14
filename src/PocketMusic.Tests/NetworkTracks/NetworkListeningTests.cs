using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.Tests.Recommendations;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// The journal, the taste and the statistics count a track outside the collection like any other.
/// </summary>
public sealed class NetworkListeningTests
{
    [Test]
    public async Task OnlyTheDownloadedRecordingGetsTheLibraryBonus()
    {
        await using var rig = await TasteRig.CreateAsync();
        var stream = await rig.NetworkTrackAsync("New", "Band", id: "new");
        Assert.That(await rig.OfAsync(stream), Is.EqualTo(0.5));
        var local = await rig.TrackAsync("New", "Band");
        await rig.Library.Writer.ExecuteAsync(c => NetworkTrackAdoption.Adopt(c, "YouTubeMusic:new", local, 1));
        Assert.That(await rig.OfAsync(local), Is.EqualTo(0.7));
    }

    [Test]
    public async Task TwoTenOfFourMinutesCountAndTheEventNamesTheStableId()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.NetworkTrackAsync("Песня", "Чужой", ["рок"], durationMs: 240_000, id: "abc");

        await rig.ListenAsync(track, 130.0 / 240, PlayEndReason.SkipNext);
        await rig.ListenAsync(track, 110.0 / 240, PlayEndReason.SkipNext);

        Assert.That(rig.Library.Read(c => c.Query("SELECT network_track_id, track_id IS NULL, counted FROM play_event ORDER BY id", r => (r.GetString(0), r.GetBoolean(1), r.GetBoolean(2)))),
            Is.EqualTo(new[] { ("YouTubeMusic:abc", true, true), ("YouTubeMusic:abc", true, false) }));
        Assert.That(rig.Library.Count("SELECT count(*) FROM listen_stats"), Is.Zero, "the counter of the library waits for the download");
    }

    [Test]
    public async Task AnEarlySkipIsASignalForTheTrackAndItsArtist()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.NetworkTrackAsync("Песня", "Чужой", ["рок"]);

        var artist = -rig.Library.Count("SELECT num FROM network_artist");
        var before = await rig.Affinities.LoadAsync();
        var (artistBefore, trackBefore) = (before.Artist(artist).Value, before.Track(track, [artist]).Value);

        var listen = await rig.SkipAsync(track, second: 8);

        Assert.That(rig.Outcome(listen), Is.EqualTo("early_skip"));
        var profile = await rig.Affinities.LoadAsync();
        Assert.That(profile.Artist(artist).Value, Is.LessThan(artistBefore));
        Assert.That(profile.Track(track, [artist]).Value, Is.LessThan(trackBefore));
    }

    [Test]
    public async Task AFinishedTrackRaisesItsArtistAndStyle()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.NetworkTrackAsync("Песня", "Чужой", ["рок"]);
        for (var i = 0; i < 3; i++)
        {
            await rig.ListenAsync(track, ago: TimeSpan.FromDays(i));
        }

        var profile = await rig.Affinities.LoadAsync();
        Assert.That(profile.Artist(-rig.Library.Count("SELECT num FROM network_artist")).Value, Is.Positive);
        Assert.That(await rig.OfStyleAsync("рок"), Is.Positive);
    }

    [Test]
    public async Task RecentlyPlayedHoldsTheArtistOfARadioTrackBeforeAndAfterTheDownload()
    {
        await using var rig = await TasteRig.CreateAsync();
        var own = await rig.TrackAsync("Своя", "Группа");
        var group = await rig.ArtistAsync("Группа");
        var (first, second) = (await rig.NetworkTrackAsync("Первая", "Чужой", id: "a"), await rig.NetworkTrackAsync("Вторая", "Чужой", id: "b"));
        await rig.ListenAsync(first, ago: TimeSpan.FromHours(9), surface: "radio");
        await rig.ListenAsync(own, ago: TimeSpan.FromHours(5), surface: "artist");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE play_event SET surface_id = @id WHERE surface_type = 'artist'", ("@id", group.ToString())));
        await rig.ListenAsync(second, ago: TimeSpan.FromHours(3), surface: "my_radio");
        await rig.ListenAsync(second, 0.1, PlayEndReason.SkipNext, TimeSpan.FromHours(1), surface: "my_radio");
        async Task<(long, string)[]> HistoryAsync() => [.. (await new LibraryListSource(rig.Library.Database, new ListSpec(Section.History, new(ListSort.LastPlayed, true))).GetPageAsync(0))
            .Select(r => (r.Id, r.Title))];
        var recent = new ListenStatsRepository(rig.Library.Writer);

        var artist = -rig.Library.Count("SELECT num FROM network_artist");
        Assert.That(await HistoryAsync(), Is.EqualTo(new[] { (artist, "Чужой"), (group, "Группа") }), "once, by its last counted listen");
        Assert.That((await recent.GetRecentlyPlayedAsync()).Select(s => (s.TrackId, s.PlayCount)), Is.EqualTo(new[] { (second, 1L), (own, 1L), (first, 1L) }));

        var track = await rig.TrackAsync("Вторая", "Чужой");
        await rig.Library.Writer.ExecuteAsync(c => NetworkTrackAdoption.Adopt(c, "YouTubeMusic:b", track, 1));
        Assert.That(await HistoryAsync(), Is.EqualTo(new[] { (await rig.ArtistAsync("Чужой"), "Чужой"), (group, "Группа") }), "the artist of the collection, still once");
        Assert.That((await recent.GetRecentlyPlayedAsync()).Select(s => (s.TrackId, s.PlayCount)), Is.EqualTo(new[] { (track, 1L), (own, 1L), (first, 1L) }));
    }

    [Test]
    public async Task TheStatisticsOfTheWeekNameTheArtistAndTheTrack()
    {
        await using var rig = await TasteRig.CreateAsync();
        var own = await rig.TrackAsync("Своя", "Группа");
        var track = await rig.NetworkTrackAsync("Песня", "Чужой", ["рок"], durationMs: 210_000);
        await rig.ListenAsync(own, ago: TimeSpan.FromHours(5));
        await rig.ListenAsync(track, ago: TimeSpan.FromHours(3));
        await rig.ListenAsync(track, ago: TimeSpan.FromHours(1));

        var week = await new StatisticsReader(rig.Library.Writer, rig.Library.Time).ListeningAsync(ListeningPeriod.Week, default);

        Assert.That(week.TopArtists.Select(a => a.Name), Is.EqualTo(new[] { "Чужой", "Группа" }));
        Assert.That(week.TopTracks.Select(t => (t.Id, t.Name)), Is.EqualTo(new[] { (track, "Песня"), (own, "Своя") }));
    }
}
