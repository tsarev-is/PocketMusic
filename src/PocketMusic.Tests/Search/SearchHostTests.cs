using Avalonia.Headless.NUnit;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Library;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.LibraryUi;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

/// <summary>
/// «Играть» of the best result plays what the page of the object plays.
/// </summary>
public sealed class SearchHostTests
{
    private sealed class Continue : IContinueProvider
    {
        public IReadOnlyList<ContinueItem> Items => [];

        public event EventHandler<IReadOnlyList<ContinueItem>>? Changed
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<ContinueItem>> GetRecentAsync(int limit = 6, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ContinueItem>>([]);

        public Task<long?> GetPlaceAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);

        public Task<bool> ResumeAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class Picker : IImagePicker
    {
        public Task<string?> PickCoverAsync(long playlist) => Task.FromResult<string?>(null);
    }

    [AvaloniaTest]
    public async Task PlaylistPlay_UsesTheFiltersSavedForThePlaylistPage()
    {
        LibraryActions? actions = null;
        long playlist = 0;
        await using var h = ShellHarness.Create(tracks: 24, configureRoots: (harness, _) =>
        {
            var lib = harness.Library;
            Task.Run(() => UiCollection.Seed(lib, 24)).GetAwaiter().GetResult();
            var playlists = new PlaylistService(lib.Writer, lib.Time);
            actions = new(new(lib.Database, lib.Time), new(lib.Writer), new(lib.Writer), playlists,
                new(lib.Writer, lib.Time, playlists, lib.Events, harness.Favorites), harness.Navigator, lib.Commands, harness.Favorites,
                harness.Playback, new Continue(), harness.TrackInfo, harness.Snackbars, lib.Events, lib.Storage, new AppDirectories(lib.Root, lib.Root),
                new Picker(), harness.Playback.Clock, NullLogger<LibraryActions>.Instance, harness.Haptics, harness.Announcer, null);
            Task.Run(async () =>
            {
                playlist = await actions.Playlists.CreateAsync("Любимое для работы", [1, 2, 3, 4, 5, 6]);
                await lib.Writer.ExecuteAsync(c => PocketMusic.Core.Library.Data.Sql.Execute(c,
                    "INSERT INTO feedback(target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', 3, 'like', 20, 'tracks')"));
                await actions.States.SaveAsync("playlist." + playlist, new ListState(ListSort.Position, Filters: new(OnlyFavorite: true)));
            }).GetAwaiter().GetResult();
        });
        var host = new SearchHost(actions!, h.Menu, h.Playback, h.TrackInfo, h.Snackbars);

        await host.PlayAsync(new PlaylistRef(playlist), "Любимое для работы");
        ShellHarness.PumpUntil(() => h.Playback.Calls.Any(c => c.StartsWith("PlayContext", StringComparison.Ordinal)));

        // The page with its saved filter shows track 3 only, so that is what plays.
        Assert.That(h.Playback.Engine.State.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new long[] { 3 }));
    }
}
