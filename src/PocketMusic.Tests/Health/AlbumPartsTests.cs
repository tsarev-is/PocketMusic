using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Health;

/// <summary>
/// One album that came to the library in parts, from a folder, from MusicBrainz and from a download, becomes one album.
/// </summary>
public sealed class AlbumPartsTests
{
    private const string Edition = "OLAK5uy_edition";
    private AlbumRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await AlbumRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private async Task<AlbumRig.Added> AddAsync(string folder, string title, string album, int? number, int? year, string? mbid = null, string? page = null, string? edition = null)
    {
        var path = AudioFiles.Tagged(_rig.Library.Lib(folder, $"{number:00} - {title}.mp3"), title, "ST1M", album, trackNo: number, year: year);
        var sniff = ContainerSniffer.Sniff(path);
        var facts = new FileFacts(path, new FileInfo(path).Length, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), sniff, null);
        var tags = _rig.Library.Tags.Read(path, sniff) with { AlbumArtist = "ST1M", ReleaseMbid = mbid, SourceEdition = edition };
        var outcome = await _rig.Library.Writer.ExecuteAsync(c => LibraryIndexer.Index(c, new IndexRequest(facts, tags, _rig.Rig.Files.ComputeSha256(path),
            new Provenance(page is null ? ProvenanceSource.LocalScan : ProvenanceSource.Download, page is null ? null : "YouTubeMusic:" + title, null))
        { ReleaseSourceKey = page is null ? null : "YouTubeMusic:" + page }, 0));
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE enrichment_item SET outcome = 'not_found' WHERE file_id = @f", ("@f", outcome.FileId)));
        return new AlbumRig.Added(outcome.FileId, outcome.TrackId!.Value, path);
    }

    private long LengthOf(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<long>("SELECT duration_ms FROM file WHERE id = @f", ("@f", file.File)));

    private IReadOnlyList<(string Title, string? Date, int Songs)> Albums() => _rig.Library.Read(c => c.Query(
        """
        SELECT r.title, r.date, count(t.id) FROM release r JOIN track t ON t.release_id = r.id AND t.state = 'active' WHERE r.hidden_at IS NULL GROUP BY r.id ORDER BY r.id
        """, r => (r.GetString(0), r.GetStringOrNull(1), r.GetInt32(2))));

    private int? NumberOf(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<int?>("SELECT track_no FROM track WHERE id = @t", ("@t", file.Track)));

    [Test]
    public async Task PartsOfOneNameBecomeOneAlbumInTheOrderOfItsPageAndComeBackByTheUndo()
    {
        var first = await AddAsync("Folder", "Intro", "Я - рэп (2007)", 1, 2012);
        var third = await AddAsync("Folder", "City", "Я - рэп (2007)", 3, 2012);
        var fourth = await AddAsync("Folder", "Night", "Я - рэп (2007)", 4, 2012);
        var second = await AddAsync("Download", "Я - рэп (feat. SERYOGA)", "Я - рэп", 2, 2007, page: "MPREb_rap", edition: "YouTubeMusic:" + Edition);
        var last = await AddAsync("Other", "Outro", "Я — рэп", 5, 2007, mbid: "d6776024-c0f4-418b-a24b-c00c38fdf3b2");
        _rig.Pages.Albums["MPREb_rap"] = [.. new[] { "Intro", "Я - рэп", "City", "Night", "Outro", "Bonus" }.Select((t, i) => new AlbumCopyTrack(i + 1, "id" + i, t, LengthOf(first)))];
        Assert.That(Albums(), Has.Count.EqualTo(3));

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.Multiple(() =>
        {
            Assert.That(Albums(), Is.EqualTo(new[] { ("Я — рэп", "2007", 5) }), "the name of the known edition");
            Assert.That(new[] { first, second, third, fourth, last }.Select(NumberOf), Is.EqualTo(new int?[] { 1, 2, 3, 4, 5 }));
            Assert.That(_rig.Disk().Select(Path.GetDirectoryName).Distinct().Count(), Is.EqualTo(1), "one folder");
            var item = _rig.Library.Read(c => HealthQueries.Items(c, HealthCategory.AutoFixed)).Single();
            Assert.That((item.Title, item.Matched, item.Total), Is.EqualTo(("Я — рэп", 5, 6)));
        });
        Assert.That(await _rig.PassAsync(), Is.Zero);

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(new[] { first, second, last }.Select(f => _rig.TagsOf(f).Album), Is.EqualTo(new[] { "Я - рэп (2007)", "Я - рэп", "Я — рэп" }));
        Assert.That(Albums(), Has.Count.EqualTo(2), "the library itself takes two albums of the same letters for one");
        Assert.That(_rig.PathOf(first), Is.EqualTo(first.Path));
        Assert.That(await _rig.PassAsync(), Is.Zero, "what the owner took back stays");
    }

    [Test]
    public async Task PartsFromFoldersKeepTheirNumbersAndASongWithoutAPlaceGoesBehind()
    {
        var a = await AddAsync("A", "One", "Album", 1, 2001);
        var b = await AddAsync("A", "Two", "Album", 2, 2001);
        var c = await AddAsync("B", "Three", "ALBUM (2001)", 2, 2001);

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.That(Albums().Single(), Is.EqualTo(("Album", "2001", 3)));
        Assert.That(new[] { a, b, c }.Select(NumberOf), Is.EqualTo(new int?[] { 1, 2, 3 }));
    }

    [TestCase("editions")]
    [TestCase("pages")]
    [TestCase("years")]
    [TestCase("offline")]
    [TestCase("live")]
    public async Task ADoubtLeavesTheAlbumsApart(string doubt)
    {
        var name = doubt switch { "live" => "Album (Live)", "years" => "Album (2011)", "offline" => "Album (2001)", _ => "Album" };
        var first = await AddAsync("A", "One", "Album", 1, 2001, doubt == "editions" ? "11111111-1111-1111-1111-111111111111" : null,
            doubt is "pages" or "offline" ? "MPREb_a" : null, doubt == "pages" ? "YouTubeMusic:a" : null);
        await AddAsync("B", "Two", name, 2, doubt == "years" ? 2011 : 2001, doubt == "editions" ? "22222222-2222-2222-2222-222222222222" : null,
            doubt == "pages" ? "MPREb_b" : null, doubt == "pages" ? "YouTubeMusic:b" : null);
        _rig.Pages.Offline = doubt == "offline";

        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(Albums(), Has.Count.EqualTo(2));
        Assert.That(_rig.PathOf(first), Is.EqualTo(first.Path));
        Assert.That((await _rig.Albums.DueAsync(default)).Count, doubt == "offline" ? Is.EqualTo(1) : Is.Zero, "only an answer that did not come is asked for again");
    }
}
