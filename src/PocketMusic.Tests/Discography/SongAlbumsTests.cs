using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Sources;

namespace PocketMusic.Tests.Discography;

/// <summary>
/// The whole album of one song: by the source the song came from, then by its names.
/// </summary>
public sealed class SongAlbumsTests
{
    private const string OwnSet = """
        {"id":1474786,"kind":"playlist","title":"Live in Red Hot Chilli","is_album":true,"set_type":"compilation","track_count":10,"user":{"id":10547390,"username":"Aparatba"},"tracks":[{"id":5,"kind":"track"},{"id":32666857,"kind":"track"}]}
        """;

    private const string OtherSet = """
        {"id":77,"kind":"playlist","title":"Rock","is_album":true,"set_type":"album","track_count":20,"user":{"id":10547390,"username":"Aparatba"},"tracks":[{"id":6,"kind":"track"}]}
        """;

    private SoundCloudRig _rig = null!;
    private AlbumSource _songs = null!;
    private Dictionary<string, int> _counts = null!;
    private List<string> _counted = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await SoundCloudRig.CreateAsync();
        (_songs, _counts, _counted) = (new(), [], []);
        _rig.Web.Json(u => u.AbsolutePath == "/tracks", """[{"id":32666857,"kind":"track","title":"01. Change - live","user":{"id":10547390,"username":"Aparatba"}}]""");
        Sets("albums");
        Sets("playlists_without_albums");
    }

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private SongAlbums Albums() => new(_rig.Library.Writer, new NetworkTrackStore(_rig.Library.Writer, _rig.Library.Time), _songs, _rig.NewCatalog(), (album, _) =>
    {
        _counted.Add(album.Id);
        return Task.FromResult(_counts.GetValueOrDefault(album.Id, 1));
    }, NullLogger<SongAlbums>.Instance);

    private void Sets(string kind, params string[] sets) => _rig.Web.Json(u => u.AbsolutePath == $"/users/10547390/{kind}" && !u.Query.Contains("cursor", StringComparison.Ordinal), Page(null, sets));

    private static string Page(string? next, params string[] sets) =>
        "{\"collection\":[" + string.Join(',', sets) + "],\"next_href\":" + (next is null ? "null" : "\"" + next + "\"") + "}";

    private async Task OwnAsync(string title, string artist, string? album, string reference, string? json = null)
    {
        AudioFiles.Tagged(Path.Combine(_rig.Library.LibraryRoot, "Music", "song.mp3"), title, artist, album);
        await _rig.Library.ScanAsync();
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO provenance (file_id, source, source_id, fetched_at, verification_json) SELECT id, 'download', @r, 1, @j FROM file", ("@r", reference), ("@j", json)));
    }

    private long Network(RawResult raw) => Task.Run(() => _rig.Library.Writer.ExecuteAsync(c =>
    {
        var artist = raw.Artists[0];
        NetworkTrackTable.Add(c, new PoolTrack(raw, raw.Title, artist, "original", []), NetworkTrackTable.ArtistNum(c, artist, null), 1);
        return -c.Scalar<long>("SELECT max(num) FROM network_track");
    })).GetAwaiter().GetResult();

    private static RawResult Song(string id, string title, string artist, string? album = null, string? albumId = null) =>
        new(RawKind.Track, "YouTubeMusic", id, title, [artist], album, 200_000, 1) { AlbumId = albumId };

    [Test]
    public async Task ASongDownloadedFromSoundCloudLeadsToTheAlbumOfItsAccount_NotToTheSetsOfOtherPeople()
    {
        await OwnAsync("Change - live", "Aparatba", null, "SoundCloud:32666857", """{"account":"Aparatba"}""");
        Sets("albums", OtherSet, OwnSet);

        var album = await Albums().FindAsync(1, default);

        Assert.That((album!.Source, album.Id, album.Title, album.Artist, album.ArtistId), Is.EqualTo(("SoundCloud", "1474786", "Live in Red Hot Chilli", "Aparatba", "10547390")));
        Assert.That(_rig.Api.Select(u => u.AbsolutePath), Is.EqualTo(new[] { "/tracks", "/users/10547390/albums" }));
        Assert.That(_songs.Asked, Is.Empty);
        Assert.That(await Albums().FindOfReleaseAsync(_rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track")), default), Is.EqualTo(album));
    }

    [Test]
    public async Task AnAccountThatKeepsItsAlbumAsAPlainPlaylistIsFoundWhenNothingElseIs()
    {
        await OwnAsync("Change - live", "Aparatba", null, "SoundCloud:32666857", """{"account":"Aparatba"}""");
        Sets("albums", OtherSet);
        Sets("playlists_without_albums", OtherSet, OwnSet);

        Assert.That((await Albums().FindAsync(1, default))!.Id, Is.EqualTo("1474786"));
        Assert.That(_songs.Asked, Is.EqualTo(new[] { "Aparatba Change - live" }));
    }

    [Test]
    public async Task TheSetsOfAnAccountAreReadPageByPageUntilTheOneWithTheSong()
    {
        await OwnAsync("Change - live", "Aparatba", null, "SoundCloud:32666857");
        const string next = "https://api-v2.soundcloud.com/users/10547390/albums?cursor=";
        _rig.Web.Json(u => u.AbsolutePath == "/users/10547390/albums" && !u.Query.Contains("cursor", StringComparison.Ordinal), Page(next + "2", OtherSet, OwnSet.Replace("1474786", "9").Replace("\"track_count\":10", "\"track_count\":1")));
        _rig.Web.Json(u => u.Query.Contains("cursor=2", StringComparison.Ordinal), Page(next + "3", OwnSet));

        Assert.That((await Albums().FindAsync(1, default))!.Id, Is.EqualTo("1474786"));
        Assert.That(_rig.Api, Has.Count.EqualTo(3), "the third page is not needed");
    }

    [Test]
    public async Task ASingleOfTheNamesakeGivesWayToThePlaylistOfTheUploader()
    {
        await OwnAsync("Change - live", "Aparatba", null, "SoundCloud:32666857");
        _songs.Found = [Song("a", "Change - live", "Aparatba", "Change - live", "MPREb_single")];
        Assert.That((await Albums().FindAsync(1, default))!.Id, Is.EqualTo("MPREb_single"));

        Sets("playlists_without_albums", OwnSet);
        Assert.That((await Albums().FindAsync(1, default))!.Id, Is.EqualTo("1474786"));
    }

    [Test]
    public async Task ATrackOfTheNetworkWithItsAlbumNeedsNoSearch()
    {
        var track = Network(Song("a", "Numb", "Linkin Park", "Meteora", "MPREb_meteora"));

        var album = await Albums().FindAsync(track, default);

        Assert.That((album!.Source, album.Id, album.Title, album.Artist), Is.EqualTo(("YouTubeMusic", "MPREb_meteora", "Meteora", "Linkin Park")));
        Assert.That((_songs.Asked.Count, _counted.Count), Is.EqualTo((0, 0)));
    }

    [Test]
    public async Task TheSingleOfASongGivesWayToItsAlbum()
    {
        var track = Network(Song("a", "Numb", "Linkin Park", "Numb", "MPREb_single"));
        _songs.Found = [Song("x", "Numb", "Somebody Else", "Covers", "MPREb_covers"), Song("a", "Numb", "Linkin Park", "Numb", "MPREb_single"), Song("b", "Numb", "Linkin Park", "Meteora", "MPREb_meteora")];

        Assert.That((await Albums().FindAsync(track, default))!.Id, Is.EqualTo("MPREb_meteora"));
        Assert.That(_counted, Is.EqualTo(new[] { "MPREb_single" }));

        _songs.Found = [];
        Assert.That((await Albums().FindAsync(track, default))!.Id, Is.EqualTo("MPREb_single"), "better than nothing");
    }

    [Test]
    public async Task AnAlbumNamedAfterTheSongIsKnownByItsTracks()
    {
        await OwnAsync("Black Sabbath", "Black Sabbath", null, "Soulseek:x");
        _songs.Found = [Song("a", "Black Sabbath", "Black Sabbath", "Black Sabbath", "MPREb_album"), Song("b", "Black Sabbath", "Black Sabbath", "Past Lives", "MPREb_live")];
        _counts["MPREb_album"] = 10;

        Assert.That((await Albums().FindAsync(1, default))!.Id, Is.EqualTo("MPREb_album"));
    }

    [Test]
    public async Task TheAlbumTagOfTheSongIsPreferredAndTheRecordingItselfComesBeforeItsOtherVersions()
    {
        await OwnAsync("Karma Police", "Radiohead", "OK Computer", "Soulseek:x");
        _songs.Found = [Song("a", "Karma Police", "Radiohead", "The Best Of", "MPREb_best"), Song("b", "Karma Police", "Radiohead", "OK Computer", "MPREb_ok")];
        Assert.That((await Albums().FindAsync(1, default))!.Id, Is.EqualTo("MPREb_ok"));

        var studio = Network(Song("c", "Numb", "Linkin Park"));
        _songs.Found = [Song("d", "Numb (Live)", "Linkin Park", "Live in Texas", "MPREb_texas"), Song("c", "Numb", "Linkin Park", "Meteora", "MPREb_meteora")];
        Assert.That((await Albums().FindAsync(studio, default))!.Id, Is.EqualTo("MPREb_meteora"));
    }

    [Test]
    public async Task ATrackOfBandcampLeadsToItsRelease()
    {
        await OwnAsync("Song", "Band", "The Record", "Bandcamp:12", """{"bandId":"5","releaseId":"34"}""");

        Assert.That(await Albums().FindAsync(1, default), Is.EqualTo(new SongAlbum("Bandcamp", "34", "The Record", "Band", "5")));
        Assert.That((_rig.Web.Requests.Count, _songs.Asked.Count), Is.EqualTo((0, 0)));

        // A track sold by itself is its own release.
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE provenance SET source_id = 'Bandcamp:34'"));
        Assert.That(await Albums().FindAsync(1, default), Is.Null);
        Assert.That(_songs.Asked, Has.Count.EqualTo(1), "its names may tell the album");
    }

    [Test]
    public async Task ASilentSourceIsAnErrorOnlyWhenNoOtherOneKnowsTheAlbum()
    {
        await OwnAsync("Change - live", "Aparatba", null, "SoundCloud:32666857", """{"account":"Aparatba"}""");
        Sets("albums", OwnSet);
        _songs.Error = new SourceSearchException(SourceFailure.Unreachable);
        Assert.That((await Albums().FindAsync(1, default))!.Id, Is.EqualTo("1474786"));

        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE provenance SET source_id = 'Soulseek:x'"));
        Assert.ThrowsAsync<SourceSearchException>(() => Albums().FindAsync(1, default));

        _songs.Error = null;
        Assert.That(await Albums().FindAsync(1, default), Is.Null, "nobody knows it");
        Assert.That(await Albums().FindAsync(99, default), Is.Null);
    }

    [Test]
    public async Task ASwitchedOffServiceIsNotAsked()
    {
        await OwnAsync("Change - live", "Aparatba", null, "SoundCloud:32666857", """{"account":"Aparatba"}""");
        _rig.Services.SetEnabled(OutboundProvider.SoundCloud, false);
        _songs.IsEnabled = false;

        Assert.That(await Albums().FindAsync(1, default), Is.Null);
        Assert.That((_rig.Web.Requests.Count, _songs.Asked.Count), Is.EqualTo((0, 0)));
    }
}

/// <summary>
/// A search of songs that answers with what the test gave.
/// </summary>
internal sealed class AlbumSource : ICandidateSource
{
    internal List<string> Asked { get; } = [];

    internal IReadOnlyList<RawResult> Found { get; set; } = [];

    internal Exception? Error { get; set; }

    internal TaskCompletionSource? Gate { get; set; }

    public string Id => "YouTubeMusic";

    public bool IsEnabled { get; set; } = true;

    public async Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, OutboundIntent intent, CancellationToken token)
    {
        Asked.Add(query);
        if (Gate is { } gate)
            await gate.Task.WaitAsync(token);
        return Error is null ? Found : throw Error;
    }
}
