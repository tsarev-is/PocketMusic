using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Search;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The check of the downloaded albums over a library, with the answers of the sources given by the test, or over the real client of YouTube Music
/// on a fake network.
/// </summary>
internal sealed class AlbumQualityRig : IAsyncDisposable
{
    private AlbumQualityRig(DiscographyRig albums)
    {
        Discography = albums;
        var library = Library;
        var swaps = H.Swaps();
        var rejections = new ReplacementRejections(library.Writer, library.Time);
        var replacement = new AlbumReplacement(library.Writer, swaps, H.Store, H.Safety.Directories, rejections, library.Time, library.Log.For<AlbumReplacement>());
        var tracks = new BetterCopySearch(library.Writer, OnlineRig.Create(library, new FakeSource(), H.Network), rejections, swaps, H.Coordinator, library.Time,
            library.Log.For<BetterCopySearch>());
        Copies = new AlbumBetterCopy(library.Writer, albums.Downloads, rejections, replacement, tracks, H.Coordinator, library.Log.For<AlbumBetterCopy>());
        Offers = new AlbumQualityOffers(library.Writer, library.Time);
        var calm = new BackgroundCalm(Presence, Playing, H.Network);
        Check = new AlbumQualityCheck(Offers, Copies, Services, calm, library.Time, library.Log.For<AlbumQualityCheck>(), isWarm: () => Warm)
        {
            Search = async (album, token) =>
            {
                Asked.Add(album.Title);
                Intents.Add(OutboundIntent.CurrentAutomatic?.Intent);
                return await Answer(album, token).ConfigureAwait(false);
            },
        };
        RealCheck = new AlbumQualityCheck(Offers, Copies, Services, calm, library.Time, library.Log.For<AlbumQualityCheck>());
    }

    public DiscographyRig Discography { get; }

    public DownloadHarness H => Discography.Work;

    public TempLibrary Library => H.Library;

    public Microsoft.Extensions.Time.Testing.FakeTimeProvider Time => Library.Time;

    public ExternalServices Services => Discography.Metadata.Services;

    public AppPresence Presence { get; } = new();

    public FakePlaying Playing { get; } = new();

    public bool Warm { get; set; }

    public AlbumBetterCopy Copies { get; }

    public AlbumQualityOffers Offers { get; }

    /// <summary>
    /// The check whose sources answer with <see cref="Answer"/>.
    /// </summary>
    public AlbumQualityCheck Check { get; }

    /// <summary>
    /// The check that asks the fake network.
    /// </summary>
    public AlbumQualityCheck RealCheck { get; }

    public List<string> Asked { get; } = [];

    public List<OutboundIntent?> Intents { get; } = [];

    public Func<AlbumCopyFacts, CancellationToken, Task<AlbumCopyChoices>> Answer { get; set; } = (album, _) => Task.FromResult(Found(album, "mp3", 320));

    public static async Task<AlbumQualityRig> CreateAsync(bool on = true)
    {
        var rig = new AlbumQualityRig(new DiscographyRig(await DownloadHarness.CreateAsync()));
        if (on)
            await rig.Services.AlbumQuality.SetAsync(true);
        return rig;
    }

    public static AlbumCopyChoices Found(AlbumCopyFacts album, string codec, int kbps, bool failed = false, bool partial = false) =>
        new(BetterCopyChoices.Choose(album.Quality, null, [new CopyCandidate(new CandidateRef("Soulseek:" + codec + kbps), "Soulseek",
                new QualityFacts(codec, kbps) { Evidence = QualityEvidence.Declared }) { Coverage = $"{(partial ? 1 : album.Tracks.Count)}/{album.Tracks.Count}", IsPartial = partial }], new HashSet<string>()),
            Prepared(album, failed));

    public static AlbumCopyChoices Nothing(AlbumCopyFacts album, bool failed = false) =>
        new(new BetterCopyChoices(BetterCopyState.NoneBetter, [], [], []), Prepared(album, failed));

    private static PreparedAlbum Prepared(AlbumCopyFacts album, bool failed) =>
        new(album.Edition, new EditionPresence(new Dictionary<int, OwnedTrack>(), album.Tracks.Count), [], SearchFailed: failed);

    /// <summary>
    /// Puts an album of three tracks into the library.
    /// </summary>
    public async Task<long> AlbumAsync(string title, string codec = "mp3", int kbps = 128, bool downloaded = true, int tracks = 3)
    {
        var edition = new DiscographyEdition("yt-" + title, "yt-" + title, title, "Кино", "1988", null, true,
            Enumerable.Range(1, tracks).Select(i => new DiscographyTrack(i, 1, i, title + " " + i, 200_000)).ToList());
        var release = await Discography.SeedAlbumAsync(edition, tracks, tagged: false);
        await Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE file SET codec = @codec, bitrate = @kbps WHERE id IN (SELECT tf.file_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE t.release_id = @r)",
                ("@codec", codec), ("@kbps", kbps), ("@r", release));
            c.Execute("""
                INSERT INTO provenance (file_id, source, fetched_at)
                SELECT tf.file_id, @source, 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE t.release_id = @r ORDER BY t.id LIMIT 1
                """, ("@source", downloaded ? "download" : "inbox"), ("@r", release));
        });
        return release;
    }

    /// <summary>
    /// Runs the check; the pauses between the albums pass on the clock of the test.
    /// </summary>
    public async Task<AlbumQualityOutcome> RunAsync(CancellationToken token = default, AlbumQualityCheck? check = null)
    {
        var running = Task.Run(() => (check ?? Check).RunAsync(token), CancellationToken.None);
        for (var i = 0; i < 4000 && !running.IsCompleted; i++)
        {
            await Task.Delay(2, CancellationToken.None);
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        return await running.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
    }

    public Task<AlbumQualityOutcome> RunLaterAsync(int days)
    {
        Time.Advance(TimeSpan.FromDays(days));
        return RunAsync();
    }

    /// <summary>
    /// A replaced file: the first track of the album gets another one.
    /// </summary>
    public Task ReplaceFileAsync(long release) => Library.Writer.ExecuteAsync(c =>
    {
        var track = c.Scalar<long>("SELECT min(id) FROM track WHERE release_id = @r", ("@r", release));
        var file = c.Insert("INSERT INTO file (path, size, mtime, container, codec, bitrate, duration_ms, tags_read_at) VALUES (@p, 1, 0, 'mp3', 'mp3', 128, 200000, 0)",
            ("@p", $"new-{track}-{Guid.NewGuid():N}.mp3"));
        c.Execute("UPDATE track_file SET is_primary = 0 WHERE track_id = @t", ("@t", track));
        c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", track), ("@f", file));
        c.Execute("INSERT INTO provenance (file_id, source, fetched_at) VALUES (@f, 'download', 1)", ("@f", file));
    });

    public ValueTask DisposeAsync() => Discography.DisposeAsync();
}
