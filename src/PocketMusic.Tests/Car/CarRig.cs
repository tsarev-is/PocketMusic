using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Search;
using PocketMusic.Tests.Recommendations;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Car;

/// <summary>
/// The tree of Android Auto and its playback over a synthetic library and the real queue.
/// </summary>
internal sealed class CarRig : IAsyncDisposable
{
    private readonly ContinueService _resume;

    private CarRig(EditionRig editions)
    {
        Editions = editions;
        var library = editions.Taste.Library;
        Files = new LibraryFiles(new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem()));
        _resume = new ContinueService(library.Database, Points, new ResumePointStore(Points, library.Time, NullLogger<ResumePointStore>.Instance), library.Events,
            new DatabaseContinuePlaylistSource(library.Database), Files, Playback, NullLogger<ContinueService>.Instance,
            editions: editions.Store);
        Radio = new EndlessQueue(Playback, Taste.Recommender, Taste.Exposures, Taste.Reactions, Taste.Settings, NullLogger<EndlessQueue>.Instance);
        Catalogue = new CarCatalogue(library.Writer, new LibraryCatalogue(library.Database), editions.Store, library.SearchIndex, NullLogger<SearchService>.Instance, library.Time,
            network: Taste.Network);
        Tree = new CarBrowseTree(Catalogue, _resume, library.Time);
        Player = new CarPlayback(Catalogue, Files, _resume, Radio, Taste.Exposures);
    }

    internal EditionRig Editions { get; }

    internal TasteRig Taste => Editions.Taste;

    internal ResumePointRepository Points => new(Taste.Library.Writer);

    internal CoordinatorPlayback Playback { get; } = new();

    internal EndlessQueue Radio { get; }

    internal LibraryFiles Files { get; }

    internal CarCatalogue Catalogue { get; }

    internal CarBrowseTree Tree { get; }

    internal CarPlayback Player { get; }

    internal PlaybackQueue Queue => Playback.State.Queue;

    internal static async Task<CarRig> CreateAsync() => new(await EditionRig.CreateAsync());

    /// <summary>
    /// Adds an album with numbered tracks.
    /// </summary>
    internal async Task<(long Id, long[] Tracks)> AlbumAsync(string title, string artist, int tracks)
    {
        var release = await Taste.ReleaseAsync(title, artist);
        var ids = new List<long>();
        for (var i = 1; i <= tracks; i++)
        {
            var track = await Taste.TrackAsync($"{title}, песня {i}", artist, release: release);
            await Taste.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET track_no = @no WHERE id = @id", ("@no", i), ("@id", track)));
            ids.Add(track);
        }

        return (release, ids.ToArray());
    }

    internal Task ExecuteAsync(string sql, params (string, object?)[] parameters) => Taste.Library.Writer.ExecuteAsync(c => c.Execute(sql, parameters));

    /// <summary>
    /// Saves a place in an album, as if it had been left there.
    /// </summary>
    internal Task SavePlaceAsync(long album, long track, int index, long positionMs) =>
        Points.UpsertAsync(new ResumePointRecord(ResumeObjectType.Album, album, track, index, positionMs, false, null, Taste.Now.ToUnixTimeMilliseconds()));

    internal Task NeverAsync(FeedbackTargetType type, long id, string name) => Taste.Reactions.NeverAsync(new(type, id, name), "test");

    /// <summary>
    /// The titles of a list.
    /// </summary>
    internal async Task<string[]> TitlesAsync(string id, int page = 0, int pageSize = int.MaxValue) => (await Tree.ChildrenAsync(id, page, pageSize))!.Select(n => n.Title).ToArray();

    /// <summary>
    /// Touches an item the way the service does: the resolved queue goes to the coordinator.
    /// </summary>
    internal async Task<CarRequest> TouchAsync(string id) => await ApplyAsync(await Player.ResolveAsync(id));

    /// <summary>
    /// Says a query.
    /// </summary>
    internal async Task<CarRequest> SayAsync(string? query) => await ApplyAsync(await Player.ResolveQueryAsync(query, () => Task.FromResult(Queue.Current is not null)));

    private async Task<CarRequest> ApplyAsync(CarRequest request)
    {
        if (request.Queue is { } queue)
        {
            await Playback.PlayContext(queue);
        }

        return request;
    }

    internal static string Id(string prefix, long id) => prefix + id.ToString(CultureInfo.InvariantCulture);

    public async ValueTask DisposeAsync()
    {
        Radio.Dispose();
        _resume.Dispose();
        await Editions.DisposeAsync();
    }

    /// <summary>
    /// The files the library knows; each can be read unless a test takes it away.
    /// </summary>
    internal sealed class LibraryFiles(LibraryPlaybackCatalogue library) : IPlaybackCatalogue
    {
        internal bool Gone { get; set; }

        internal HashSet<long> Missing { get; } = [];

        public bool CanReadFiles => !Gone && library.CanReadFiles;

        /// <summary>
        /// How many times the other copies were asked for.
        /// </summary>
        internal int CopyReads { get; private set; }

        public ILookup<long, string> CopiesOf(IReadOnlyList<long> trackIds)
        {
            CopyReads++;
            return library.CopiesOf(trackIds);
        }

        public IReadOnlySet<long> ExcludedTracks() => library.ExcludedTracks();

        public IReadOnlySet<long> DislikedTracks() => library.DislikedTracks();

        public IReadOnlyDictionary<long, PlaybackTrack> GetTracks(IReadOnlyList<long> trackIds) => library.GetTracks(trackIds);

        // TasteRig names the file of a track after its ID.
        public bool FileExists(string path) => !Missing.Contains(long.TryParse(Path.GetFileNameWithoutExtension(path), out var id) ? id : 0);

        public Task RescanAsync() => Task.CompletedTask;
    }
}
