using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.NetworkTracks;

public sealed class NetworkCoversTests
{
    private const string Picture = "https://lh3.googleusercontent.com/cover=w120-h120";

    [Test]
    public async Task ATrackFromTheNetworkShowsItsPictureAndAsksForItOnce()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.Writer.ExecuteAsync(c => Add(c, "with", Picture) && Add(c, "without", null));
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new LocalFileSystem());
        var artwork = new Pictures();
        var access = new FakeNetworkAccess();
        var covers = new NetworkCovers(artwork, access, () => true, library.Thumbnails);

        var known = catalogue.GetTracks([-1, -2]);
        var key = known[-1].ArtworkHash;
        Assert.That(key, Is.Not.Null);
        Assert.That(known[-2].ArtworkHash, Is.Null, "a track without a picture keeps the placeholder");

        access.Set(NetworkTrackRefusal.NoNetwork);
        Assert.That(await covers.GetThumbnailAsync(key!, ThumbnailSizes.Small), Is.Null);
        Assert.That(artwork.Calls, Is.Empty, "nothing is asked while the tracks of the network may not play");

        access.Set(NetworkTrackRefusal.None);
        var path = await covers.GetThumbnailAsync(key!, ThumbnailSizes.Small);
        Assert.That(path, Is.EqualTo(library.Thumbnails.GetPath(key!, ThumbnailSizes.Small)));
        Assert.That(await covers.GetThumbnailAsync(key!, ThumbnailSizes.Small), Is.EqualTo(path));
        var call = artwork.Calls.Single();
        Assert.That((call.Url, call.Intent!.Operation, call.Intent.WifiOnly), Is.EqualTo((Picture, OutboundOperation.NetworkTrackStream, true)));
    }

    [Test]
    public void ThePictureComesFromTheServiceOfTheTrackOnly()
    {
        static OutboundProvider? Provider(string url) => OutboundRegistry.HttpProvider(OutboundOperation.NetworkTrackStream, new Uri(url), HttpMethod.Get, redirect: false);
        Assert.That(Provider(Picture), Is.EqualTo(OutboundProvider.YouTubeMusic));
        Assert.That(Provider("https://i1.sndcdn.com/artworks-1-t300x300.jpg"), Is.Null);
        Assert.That(Provider("https://example.com/cover.jpg"), Is.Null);
    }

    private sealed class Pictures : IArtworkSource
    {
        internal List<(OutboundIntent? Intent, string Url)> Calls { get; } = [];

        public Task<byte[]?> LoadAsync(OutboundIntent? intent, string url, int sizePx, CancellationToken token)
        {
            Calls.Add((intent, url));
            return Task.FromResult<byte[]?>(File.ReadAllBytes(AudioFiles.Fixture("cover-red.jpg")));
        }
    }

    private static bool Add(Microsoft.Data.Sqlite.SqliteConnection c, string id, string? picture)
    {
        var artist = NetworkTrackTable.ArtistNum(c, "Кино", null);
        return NetworkTrackTable.Add(c, new PoolTrack(new RawResult(RawKind.Track, "YouTubeMusic", id, id, ["Кино"], null, 200_000, 1) { ThumbnailUrl = picture }, id, "Кино", "original", []), artist, 1);
    }
}
