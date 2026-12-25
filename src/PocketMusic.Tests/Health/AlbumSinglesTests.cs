using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Health;

/// <summary>
/// A song downloaded from the page of its single goes to its album, when the library has songs of that album.
/// </summary>
public sealed class AlbumSinglesTests
{
    private const string Single = "MPREb_single";
    private const string Album = "MPREb_album";
    private static readonly string[] Tracks = ["Zaritsa", "Slavic Blood", "From Hamburg To Minsk", "Kalinka", "Cheburashka"];
    private AlbumRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await AlbumRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    // The names of a WebM are in the library only, those of an MP3 also in the file.
    private async Task<AlbumRig.Added> DownloadAsync(string title, string album, string page, int number, bool webm = false, string artist = "Kraenkova", int year = 2023)
    {
        var place = _rig.Library.Lib(artist, $"{year} - {album}", $"{number:00} - {title}{(webm ? ".webm" : ".mp3")}");
        var path = webm ? AudioFiles.Copy("webm-opus.webm", place) : AudioFiles.Tagged(place, title, artist, album, trackNo: number, year: year);
        var sniff = ContainerSniffer.Sniff(path);
        var facts = new FileFacts(path, new FileInfo(path).Length, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), sniff, null);
        var tags = _rig.Library.Tags.Read(path, sniff) with { Title = title, Artists = [artist], Album = album, TrackNumber = number, Date = $"{year}", Year = year };
        var outcome = await _rig.Library.Writer.ExecuteAsync(c => LibraryIndexer.Index(c, new IndexRequest(facts, tags, _rig.Rig.Files.ComputeSha256(path),
            new Provenance(ProvenanceSource.Download, "YouTubeMusic:" + title, null)) { ReleaseSourceKey = "YouTubeMusic:" + page }, 0));
        await SqlAsync("UPDATE enrichment_item SET outcome = 'not_found' WHERE file_id = @f", outcome.FileId);
        return new AlbumRig.Added(outcome.FileId, outcome.TrackId!.Value, path);
    }

    private Task SqlAsync(string sql, long file) => _rig.Library.Writer.ExecuteAsync(c => c.Execute(sql, ("@f", file)));

    private long LengthOf(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<long>("SELECT duration_ms FROM file WHERE id = @f", ("@f", file.File)));

    private void Page(string id, long length, params string[] titles) => _rig.Pages.Albums[id] = [.. titles.Select((t, i) => new AlbumCopyTrack(i + 1, id + i, t, length))];

    private string AlbumTitleOf(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<string>(
        "SELECT r.title FROM track t JOIN release r ON r.id = t.release_id WHERE t.id = @t", ("@t", file.Track)))!;

    private long Count(string sql) => _rig.Library.Read(c => c.Scalar<long>(sql));

    // The single and two songs of the album, each downloaded alone.
    private async Task<(AlbumRig.Added Song, AlbumRig.Added Second, AlbumRig.Added Third)> ScatteredAsync(bool webm = false)
    {
        var song = await DownloadAsync(Tracks[0], Tracks[0], Single, 1, webm);
        var second = await DownloadAsync(Tracks[1], "Slavic Roots", Album, 2, webm);
        var third = await DownloadAsync(Tracks[2], "Slavic Roots", Album, 3, webm);
        Page(Single, LengthOf(song), Tracks[0]);
        Page(Album, LengthOf(song), Tracks);
        return (song, second, third);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TheSongOfASingleGoesToItsAlbumAndComesBackByItsUndo(bool webm)
    {
        var (song, second, _) = await ScatteredAsync(webm);
        var other = await DownloadAsync("Падшие Ангелы", "Daemones", "MPREb_other", 4, webm, year: 2021);
        Page("MPREb_other", LengthOf(other), "Intro", "Two", "Three", "Падшие Ангелы");

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        var extension = webm ? ".webm" : ".mp3";
        Assert.Multiple(() =>
        {
            Assert.That(_rig.AlbumOf(song), Is.EqualTo(_rig.AlbumOf(second)));
            Assert.That(AlbumTitleOf(song), Is.EqualTo("Slavic Roots"));
            Assert.That(AlbumTitleOf(other), Is.EqualTo("Daemones"));
            Assert.That(_rig.Relative(song), Is.EqualTo("Kraenkova/2023 - Slavic Roots/01 - Zaritsa" + extension));
            Assert.That(_rig.Disk(), Has.Count.EqualTo(4));
            Assert.That(Count("SELECT count(*) FROM release"), Is.EqualTo(2), "nothing is left of the single");
            Assert.That(Count("SELECT track_no FROM track WHERE title_norm = 'zaritsa'"), Is.EqualTo(1));
            Assert.That(Count("SELECT count(*) FROM release WHERE title = 'Slavic Roots' AND download_source_key = 'YouTubeMusic:MPREb_album'"), Is.EqualTo(1));
            Assert.That(Count($"SELECT count(*) FROM sync_change WHERE kind = 'tags' AND key = '{song.File}'"), Is.EqualTo(1), "a paired device hears of it");
            Assert.That(_rig.Library.Read(c => c.Query("SELECT matched, total, automatic FROM album_change", r => (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2)))),
                Is.EqualTo(new[] { (3, 5, 1) }));
        });

        // Something touched the file: the scanner reads it again.
        File.SetLastWriteTimeUtc(_rig.PathOf(song), DateTime.UtcNow.AddMinutes(1));
        await _rig.Library.ScanAsync();
        Assert.That(AlbumTitleOf(song), Is.EqualTo("Slavic Roots"));
        Assert.That(await _rig.PassAsync(), Is.Zero);

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That((AlbumTitleOf(song), _rig.Relative(song)), Is.EqualTo(("Zaritsa", "Kraenkova/2023 - Zaritsa/01 - Zaritsa" + extension)));
        Assert.That(await _rig.PassAsync(), Is.Zero, "what the owner took back stays");
        Assert.That(AlbumTitleOf(song), Is.EqualTo("Zaritsa"));
    }

    [TestCase("length")]
    [TestCase("absent")]
    [TestCase("taken")]
    [TestCase("album")]
    [TestCase("twice")]
    [TestCase("owner")]
    public async Task ADoubtLeavesTheSingleAsItIs(string doubt)
    {
        var (song, _, _) = await ScatteredAsync();
        switch (doubt)
        {
            case "length":
                Page(Album, LengthOf(song) + 5000, Tracks);
                break;
            case "absent":
                Page(Album, LengthOf(song), [Tracks[0] + " (Remix)", .. Tracks[1..]]);
                break;
            case "taken":
                await DownloadAsync("Another", "Slavic Roots", Album, 1);
                break;
            case "album":
                Page(Single, LengthOf(song), [Tracks[0], "b", "c", "d"]);
                break;
            case "twice":
                await DownloadAsync("Best One", "The Best", "MPREb_best", 7);
                await DownloadAsync("Best Two", "The Best", "MPREb_best", 8);
                Page("MPREb_best", LengthOf(song), [Tracks[0], "b", "c", "d"]);
                break;
            case "owner":
                await SqlAsync("UPDATE enrichment_item SET outcome = 'kept' WHERE file_id = @f", song.File);
                break;
        }

        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That((AlbumTitleOf(song), _rig.PathOf(song)), Is.EqualTo(("Zaritsa", song.Path)));
        Assert.That(Count("SELECT count(*) FROM album_change"), Is.Zero);

        // It was looked at: the next pass asks nothing.
        _rig.Pages.Asked.Clear();
        await _rig.PassAsync();
        Assert.That(_rig.Pages.Asked, Is.Empty);
    }

    [Test]
    public async Task WithoutTheNetworkOrTheServiceTheSingleKeepsItsTurn()
    {
        var (song, _, _) = await ScatteredAsync();
        _rig.Pages.Offline = true;
        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(_rig.Library.Read(AlbumRegroups.HasChanged), Is.True);

        _rig.Pages.Offline = false;
        _rig.Rig.Services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        _rig.Pages.Asked.Clear();
        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(_rig.Pages.Asked, Is.Empty);

        await _rig.Albums.CleanAsync();
        _rig.Rig.Services.SetEnabled(OutboundProvider.YouTubeMusic, true);
        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));
        Assert.That(AlbumTitleOf(song), Is.EqualTo("Slavic Roots"));
        Assert.That(_rig.Library.Read(AlbumRegroups.HasChanged), Is.False);
    }

    // MusicBrainz may not answer for hours, and nothing here depends on it.
    [Test]
    public async Task ASongThatWaitsForMusicBrainzGoesToItsAlbumAllTheSame()
    {
        var (song, _, _) = await ScatteredAsync();
        await SqlAsync("UPDATE enrichment_item SET outcome = 'pending' WHERE file_id = @f", song.File);
        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));
        Assert.That(AlbumTitleOf(song), Is.EqualTo("Slavic Roots"));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT outcome FROM enrichment_item WHERE file_id = @f", ("@f", song.File))), Is.EqualTo("pending"));
    }

    [Test]
    public async Task ASongThatPlaysIsMovedAfterIt()
    {
        var (song, _, _) = await ScatteredAsync();
        _rig.Rig.Playing.Play(song.Track);
        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(_rig.PathOf(song), Is.EqualTo(song.Path));

        _rig.Rig.Playing.Release();
        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);
        Assert.That(AlbumTitleOf(song), Is.EqualTo("Slavic Roots"));
    }
}
