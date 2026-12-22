using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Follow;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.Sources.Bandcamp;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// What the owner does with a release outside the collection.
/// </summary>
public sealed class ReleaseOffersTests
{
    private static readonly FollowAnswers.Group NewAlbum = new("group-new", "Kid A", "2026-02-20");

    [Test]
    public async Task DownloadQueuesTheOriginalEditionAndCreditsTheRecommendation()
    {
        await using var rig = await Rig.CreateAsync();
        FollowAnswers.Edition(rig.Discography.Metadata.Network, NewAlbum);
        var offer = await rig.OfferAsync(Radar(NewAlbum.Id, NewAlbum.Title));
        await rig.Offers.ShownAsync("issue:1", RecommendationSurfaces.ReleaseRadar, [offer]);
        await rig.Offers.ShownAsync("issue:1", RecommendationSurfaces.ReleaseRadar, [offer]);
        Assert.That(rig.Count("SELECT count(*) FROM exposure"), Is.EqualTo(1), "shown once");

        Assert.That(await rig.Offers.DownloadAsync(offer), Is.EqualTo(OfferOutcome.Started));

        offer = await rig.ReadAsync(offer);
        var album = (await rig.Offers.DownloadOfAsync(offer))!;
        Assert.That(offer.Status, Is.EqualTo(OfferStatus.Queued));
        Assert.That((album.Kind, album.Discography?.Edition?.Id), Is.EqualTo((DownloadKind.Album, "edition-" + NewAlbum.Id)));
        Assert.That(album.Discography?.Subscription, Is.False, "the owner asked for it");

        // The first track of the album to arrive stands for the recommendation, the next ones change nothing.
        var track = (await rig.Discography.Work.Store.GetAllAsync()).First(j => j.ParentId == album.Id);
        await rig.Discography.Work.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute(
                """
                INSERT INTO recording (id, title, duration_ms) VALUES (900, 'Track 1', 1), (901, 'Track 2', 1);
                INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (900, 900, 'a', 1), (901, 901, 'b', 1);
                """);
            ExposureLog.Downloaded(c, track.Id, 900, 5);
            ExposureLog.Downloaded(c, track.Id, 901, 6);
        });
        Assert.That(rig.Discography.Work.Library.Read(c => c.Query("SELECT track_id, saved_at, external_item_id FROM exposure", r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)))),
            Is.EqualTo(new[] { (900L, 5L, offer.Id) }));
        Assert.That(rig.Count("SELECT count(*) FROM taste_signal WHERE kind = 'download'"), Is.EqualTo(1));
    }

    [Test]
    public async Task TheRowBecomesATrackOnlyWhenTheEditionOfTheOwnerIsHereWhole()
    {
        await using var rig = await Rig.CreateAsync();
        FollowAnswers.Edition(rig.Discography.Metadata.Network, NewAlbum, tracks: 2);
        rig.Tracks = 2;
        var release = Radar(NewAlbum.Id, NewAlbum.Title);
        await rig.Store.PublishAsync([new EditionDraft(EditionCatalog.ReleaseRadar, 0, new DateOnly(2026, 2, 27), [new DraftRow(new ExposureEntry("follow", 1, null, release.Reason), 0, release)])]);
        var issue = (await rig.Store.StateAsync(EditionCatalog.ReleaseRadar, 0)).IssueId!.Value;
        async Task<EditionRow> RowAsync() => (await rig.Store.OpenAsync(issue))!.Rows.Single();

        // Another edition of the same title is in the collection.
        await rig.Discography.Work.Library.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO artist (id, name, name_norm, sort_name) VALUES (900, 'Radiohead', 'radiohead', 'Radiohead');
            INSERT INTO release (id, title, title_norm, album_artist_id, created_at) VALUES (900, 'Kid A', 'kid a', 900, 1);
            INSERT INTO recording (id, title, duration_ms) VALUES (900, 'Live', 1);
            INSERT INTO track (id, recording_id, release_id, title_norm, added_at) VALUES (900, 900, 900, 'live', 1);
            INSERT INTO file (id, path, size, mtime, container, codec, duration_ms, tags_read_at) VALUES (900, '/x/900.mp3', 1, 1, 'mp3', 'mp3', 1, 1);
            INSERT INTO track_file (track_id, file_id, is_primary) VALUES (900, 900, 1);
            """));
        Assert.That((await RowAsync()).Offer, Is.Not.Null);

        Assert.That(await rig.Offers.DownloadAsync((await RowAsync()).Offer!), Is.EqualTo(OfferOutcome.Started));
        var album = (await rig.Offers.DownloadOfAsync((await RowAsync()).Offer!))!;
        var work = rig.Discography.Work;
        var children = await work.ChildrenAsync(album.Id);
        Assert.That(children, Has.Count.GreaterThan(1));
        work.Verifier.Probe = _ => new MediaProbe(true, 130_000);
        await work.Store.ApplyAsync(children[^1].Id, DownloadTrigger.Fail, DownloadReason.Unavailable);
        await work.RunAsync();
        var row = await RowAsync();
        Assert.That((await work.ChildrenAsync(album.Id)).Count(j => j.State == DownloadState.Imported), Is.EqualTo(children.Count - 1));
        Assert.That((row.TrackId, row.Offer?.Status), Is.EqualTo(((long?)null, (OfferStatus?)OfferStatus.Queued)), "a part of the album is not the album");

        work.Verifier.Probe = _ => new MediaProbe(true, 140_000);
        await rig.Discography.Downloads.RetryAsync(await work.JobAsync(album.Id), missingTracks: false);
        await work.RunAsync();
        Assert.That((await work.JobAsync(album.Id)).State, Is.EqualTo(DownloadState.Imported));
        row = await RowAsync();
        Assert.That((row.Offer, row.Playable), Is.EqualTo(((ReleaseOffer?)null, true)));
        Assert.That(row.TrackId, Is.EqualTo((await work.ChildrenAsync(album.Id)).MinBy(j => j.ItemIndex)!.TrackId), "a track of that edition");

        await work.Store.RemoveAsync([album.Id]);
        Assert.That((await RowAsync()).TrackId, Is.EqualTo(row.TrackId), "also after «Загрузки» are cleared");
    }

    [Test]
    public async Task AReleaseWithoutAnOfficialEditionHasNoSource()
    {
        await using var rig = await Rig.CreateAsync();
        FollowAnswers.Edition(rig.Discography.Metadata.Network, NewAlbum, status: "Bootleg");
        var offer = await rig.OfferAsync(Radar(NewAlbum.Id, NewAlbum.Title));

        Assert.That(await rig.Offers.DownloadAsync(offer), Is.EqualTo(OfferOutcome.NoSource));
        Assert.That((await rig.ReadAsync(offer)).Status, Is.EqualTo(OfferStatus.Offered));
    }

    [Test]
    public async Task AReleaseOfBandcampIsDownloadedWholeFromBandcamp()
    {
        var work = await DownloadHarness.CreateAsync();
        var bandcamp = new BandcampFixture(work);
        bandcamp.Web.Json(BandcampFixture.Band("11"), BandcampFixture.Read("band-artist")).Json(FakeWeb.Path(BandcampAddresses.Release), BandcampFixture.Read("release-paid"));
        await using var rig = new Rig(new DiscographyRig(work, new BandcampDiscography(bandcamp.Client())));
        var offer = await rig.OfferAsync(new ReleaseOffer(0, "bandcamp:101", "Atlas Field", "Signal Atlas")
        {
            Url = "https://artist-11.bandcamp.com/album/signal-atlas",
            Copy = new RawResult(RawKind.Track, SourceIds.Bandcamp, "201", "Трек", ["Atlas Field"], "Signal Atlas", 200_000, 1) { AlbumId = "101", ArtistId = "11" },
        });

        Assert.That(await rig.Offers.DownloadAsync(offer), Is.EqualTo(OfferOutcome.Started));

        var job = (await rig.Offers.DownloadOfAsync(await rig.ReadAsync(offer)))!;
        Assert.That((job.Kind, job.Title, job.Reason), Is.EqualTo((DownloadKind.Album, "Signal Atlas", DownloadReason.None)), "a job that can run");
        var tracks = (await work.Store.GetAllAsync()).Where(j => j.ParentId == job.Id).ToArray();
        Assert.That(tracks, Is.Not.Empty.And.All.Matches<DownloadJob>(t => t.Source == SourceIds.Bandcamp));
    }

    [Test]
    public async Task TheFragmentOfTheShelfNeedsNoSearchAndLeavesTheHistoryAndTheQueueAlone()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Playback.StartAlbum(1);
        rig.Playback.Player.PositionMs = 42_000;
        var offer = await rig.OfferAsync(new ReleaseOffer(0, "mbid:x", "Radiohead", null) { Copy = new RawResult(RawKind.Track, "YouTubeMusic", "vid1", "Creep", ["Radiohead"], null, 200_000, 1) });

        Assert.That(await rig.Offers.PreviewAsync(offer), Is.True);
        Assert.That(rig.Playback.State.Preview?.Ref, Is.EqualTo("YouTubeMusic:vid1"));
        Assert.That(rig.Discography.Metadata.Network.Requests, Is.Empty);

        rig.Playback.Engine.EndPreview();
        Assert.That(rig.Playback.State.Preview, Is.Null);
        Assert.That(rig.Playback.State.Queue.Current?.TrackId, Is.EqualTo(2));
        Assert.That(rig.Count("SELECT count(*) FROM play_event"), Is.Zero);
    }

    [Test]
    public async Task TheFragmentOfARadarReleaseIsLookedForOnTheTouch()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Discography.RecordingSearch();
        var found = await rig.OfferAsync(Radar("g1", "Creep", "Radiohead"));
        var missing = await rig.OfferAsync(Radar("g2", "Такого нет", "Никто"));
        Assert.That(rig.Discography.Metadata.Network.Requests, Is.Empty, "a row that is only shown asks nothing");

        Assert.That(await rig.Offers.PreviewAsync(found), Is.True);
        Assert.That(rig.Playback.State.Preview, Is.Not.Null);
        Assert.That(await rig.Offers.PreviewAsync(missing), Is.False);
        Assert.That((await rig.Discography.Metadata.Journal.ReadAsync()).Select(e => e.Operation), Is.All.EqualTo(OutboundOperation.CopyLookup));
    }

    [Test]
    public async Task AStationStartedWhileTheFragmentIsLookedForIsNotReplacedByIt()
    {
        await using var rig = await Rig.CreateAsync();
        var offer = await rig.OfferAsync(Radar("g1", "Creep", "Radiohead"));
        rig.Discography.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/search", _ =>
        {
            rig.Playback.StartRadio(new(PocketMusic.Core.InternetRadio.RadioSource.RadioBrowser, "uuid", "Station", "http://s.example/live")).GetAwaiter().GetResult();
            return FakeWeb.JsonAnswer(DiscographyRig.SearchPage("radiohead-songs.json"));
        });

        Assert.That(await rig.Offers.PreviewAsync(offer), Is.True);

        Assert.That((rig.Playback.State.Radio?.Station.Name, rig.Playback.State.Preview), Is.EqualTo(("Station", (PreviewInfo?)null)));
    }

    [Test]
    public async Task TheWishlistTakesAReleaseAndTheFoundSongOfAnArtist()
    {
        await using var rig = await Rig.CreateAsync();
        var release = await rig.OfferAsync(Radar("g1", "Kid A"));
        var artist = await rig.OfferAsync(new ReleaseOffer(0, "mbid:x", "Radiohead", null) { Copy = new RawResult(RawKind.Track, "YouTubeMusic", "vid1", "Creep", ["Radiohead"], null, 200_000, 1) });

        await rig.Offers.WishAsync(release);
        await rig.Offers.WishAsync(artist);

        Assert.That((await rig.Discography.Wishlist.ListAsync()).Select(i => (i.Kind, i.Title, i.Artist)),
            Is.EquivalentTo(new[] { (WishlistKind.Release, "Kid A", "Radiohead"), (WishlistKind.Recording, "Creep", (string?)"Radiohead") }));
        Assert.That((await rig.ReadAsync(release)).Status, Is.EqualTo(OfferStatus.Saved));
    }

    private static ReleaseOffer Radar(string group, string title, string artist = "Radiohead") => new(0, ReleaseOffer.ReleaseGroupPrefix + group, artist, title)
    {
        ArtistMbid = FollowAnswers.Radiohead, Date = "2026-02-20", Reason = new Explanation(ExplanationKind.NewRelease, artist, artist),
    };

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ExcludedSession _session;
        private readonly PreviewController _preview;

        internal Rig(DiscographyRig discography)
        {
            Discography = discography;
            var library = discography.Work.Library;
            Store = new EditionStore(library.Writer, library.Time);
            _session = new ExcludedSession(library.Time);
            _preview = new PreviewController(Playback, Playback, new Resolver(), NullLogger<PreviewController>.Instance, choices: Playback.Choices);
            Offers = new ReleaseOffers(library.Writer, Store, new ExposureLog(library.Writer, library.Time, _session), discography.Catalog, discography.Downloads,
                discography.Work.Coordinator, discography.Search, _preview, discography.Wishlist, library.Time);
            discography.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal) ? [DiscographyRig.Read("yt-channel.json")]
                : args[^1].EndsWith("/releases", StringComparison.Ordinal) ? [DiscographyRig.Read("yt-releases.json")]
                : args.SkipWhile(a => a != "--").Skip(1).Select(a => a.Split('=')[^1]).Select(id =>
                    JsonSerializer.Serialize(new { id, entries = Enumerable.Range(1, Tracks).Select(i => new { id = $"vid{id}{i}", title = "Track " + i, duration = 120 + i * 10 }) }));
            discography.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/search"), DiscographyRig.SearchPage("radiohead-albums.json"));
        }

        internal DiscographyRig Discography { get; }

        internal int Tracks { get; set; } = 1;

        internal EditionStore Store { get; }

        internal ReleaseOffers Offers { get; }

        internal CoordinatorPlayback Playback { get; } = new(3);

        internal static async Task<Rig> CreateAsync() => new(await DiscographyRig.CreateAsync());

        internal async Task<ReleaseOffer> OfferAsync(ReleaseOffer offer) => await ReadAsync(offer with
        {
            Id = await Discography.Work.Library.Writer.ExecuteAsync(c => EditionStore.WriteOffer(c, RecommendationSurfaces.ReleaseRadar, offer, null, 0, 1)),
        });

        internal Task<ReleaseOffer> ReadAsync(ReleaseOffer offer) => Task.FromResult(Discography.Work.Library.Read(c =>
            c.Query($"SELECT {EditionStore.OfferColumns} FROM release_offer o WHERE o.id = @id", r => EditionStore.ReadOffer(r), ("@id", offer.Id)).Single()));

        internal long Count(string sql) => Discography.Work.Library.Count(sql);

        public async ValueTask DisposeAsync()
        {
            _preview.Dispose();
            _session.Dispose();
            await Discography.DisposeAsync();
        }
    }

    private sealed class Resolver : IPreviewStreamResolver
    {
        public Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token) =>
            Task.FromResult(new PreviewItem(copy.Ref, "https://stream.example/a", new Dictionary<string, string>(), copy.Title, copy.Artists.FirstOrDefault(), copy.Raw.DurationMs));
    }
}
