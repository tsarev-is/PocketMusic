using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Platform;
using PocketMusic.Player;
using PocketMusic.Shell;

namespace PocketMusic.Library;

public static class LibraryPages
{
    public static PageRegistry Register(PageRegistry pages, IServiceProvider services)
    {
        void Page<T>() where T : NavRef => pages.Register<T>(target => new LibraryScreenModel(services.GetRequiredService<LibraryActions>(), target),
            m => new LibraryScreen((LibraryScreenModel)m));
        // An album opened for one of its tracks (a finished download) scrolls to that track.
        pages.Register<AlbumRef>(target => new LibraryScreenModel(services.GetRequiredService<LibraryActions>(), target) { AnchorId = target.FocusTrackId },
            m => new LibraryScreen((LibraryScreenModel)m));
        pages.Register<ArtistRef>(target => new LibraryScreenModel(services.GetRequiredService<LibraryActions>(), target),
            m => new LibraryScreen((LibraryScreenModel)m, services.GetService<PocketMusic.Discography.DiscographyPages>()));
        Page<PlaylistRef>();
        Page<FavoritesRef>();
        Page<FolderRef>();
        Page<RecentlyAddedRef>();
        Page<RecentlyPlayedRef>();
        Page<AddTracksRef>();
        Page<GenreRef>();
        pages.Register<TrackLyricsRef>(r => r, m =>
        {
            var host = new ContentControl();
            var actions = services.GetRequiredService<LibraryActions>();
            var id = ((TrackLyricsRef)m).TrackId;
            LyricsViewModel? lyrics = null;
            int generation = 0;
            host.AttachedToVisualTree += (_, _) => actions.Run(async () =>
            {
                var current = ++generation;
                var text = await services.GetRequiredService<ILyricsSource>().GetAsync(id);
                if (current != generation || text == null) return;
                lyrics = new(services.GetRequiredService<PlaybackSession>(), text, actions.Time, services.GetService<IShareText>(),
                    services.GetService<IAccessibilityAnnouncer>(), id);
                host.Content = new LyricsView(lyrics, () => actions.Shell?.SelectedTab.Stack.Pop());
            });
            host.DetachedFromVisualTree += (_, _) => { generation++; host.Content = null; lyrics?.Dispose(); };
            return host;
        });
        return pages;
    }

    public static TabRootRegistry Root(TabRootRegistry roots, LibraryActions actions)
    {
        roots.Register(TabId.Library, () => new ShellPage(new LibraryScreenModel(actions), m => new LibraryScreen((LibraryScreenModel)m)));
        return roots;
    }
}

public sealed class PlaylistLookup(PocketMusic.Core.Library.Ui.PlaylistService playlists) : IPlaylistLookup
{
    public Task<long?> FindByNameAsync(string name) => playlists.FindByNameAsync(name);
}
