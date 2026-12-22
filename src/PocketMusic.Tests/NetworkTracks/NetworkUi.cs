using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.NetworkTracks;
using PocketMusic.Recommendations;
using PocketMusic.Shell;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// The actions of the tracks outside the collection over a real library, for the screens.
/// </summary>
internal sealed class NetworkUi
{
    internal NetworkUi(TempLibrary library, INavigator navigator, SnackbarQueue messages, RecommendationActions? recommendations, IFavoritesService favorites,
        PocketMusic.Sharing.TrackShareActions? sharing = null, PocketMusic.Player.ITrackInfoSource? covers = null)
    {
        Library = library;
        Jobs = new DownloadJobStore(library.Writer, library.Time, library.Log.For<DownloadJobStore>());
        var (files, network) = (new FakeDownloadFiles(), new FakeNetwork());
        var directories = new Core.Platform.AppDirectories(Path.Combine(library.Root, "ui-files"), Path.Combine(library.Root, "ui-nobackup"));
        var runner = new DownloadRunner(Jobs, new FakeEngine(), new FakeVerifier(), new DirectPublishing(() => throw new NotSupportedException()), library.Storage, network, files, directories,
            library.Log.For<DownloadRunner>());
        var downloads = new DownloadCoordinator(Jobs, runner, new FakeBackgroundWork(), network, library.Storage, files, directories, new MemorySettings(), library.Log.For<DownloadCoordinator>());
        var tracks = new NetworkTrackStore(library.Writer, library.Time);
        Favorites = favorites;
        Playback = new FakeNetworkPlayback(Access);
        Actions = new NetworkTrackActions(tracks, new NetworkTrackKeeper(tracks, downloads, library.Writer, NullLogger<NetworkTrackKeeper>.Instance), Jobs, Access, favorites,
            new WishlistStore(library.Writer, library.Time), navigator, messages, library.Time, NullLogger<NetworkTrackActions>.Instance, recommendations,
            network: Playback, share: sharing, covers: covers,
            albums: new SongAlbumFlow(new(library.Writer, tracks, Songs, null, (_, _) => Task.FromResult(1), NullLogger<Core.Acquisition.Discography.SongAlbums>.Instance), navigator, messages,
                library.Time, NullLogger<SongAlbumFlow>.Instance));
    }

    /// <summary>
    /// The streams of the player: the marks of the starts and the addresses asked for ahead.
    /// </summary>
    internal FakeNetworkPlayback Playback { get; }

    /// <summary>
    /// The search of songs that names the album of a track.
    /// </summary>
    internal Discography.AlbumSource Songs { get; } = new();

    internal TempLibrary Library { get; }

    internal FakeNetworkAccess Access { get; } = new();

    internal DownloadJobStore Jobs { get; }

    internal IFavoritesService Favorites { get; }

    internal NetworkTrackActions Actions { get; }

    /// <summary>
    /// A track of the pool; the numbers go -1, -2 and so on.
    /// </summary>
    internal long Add(string title, string artist) => Task.Run(() => Library.Writer.ExecuteAsync(c =>
    {
        NetworkTrackTable.Add(c, new PoolTrack(new RawResult(RawKind.Track, "YouTubeMusic", title, title, [artist], null, 225_000, 1) { ThumbnailUrl = "https://pictures.invalid/" + Uri.EscapeDataString(title) }, title, artist, "original", ["рок"]),
            NetworkTrackTable.ArtistNum(c, artist, null), s_found);
        return -c.Scalar<long>("SELECT num FROM network_track WHERE title = @title", ("@title", title));
    })).GetAwaiter().GetResult();

    private static readonly long s_found = TempLibrary.Start.ToUnixTimeMilliseconds();
}
