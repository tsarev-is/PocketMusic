using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Metadata.Lrclib;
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
        pages.Register<FolderRef>(target => new LibraryScreenModel(services.GetRequiredService<LibraryActions>(), target) { AnchorId = target.FocusTrackId },
            m => new LibraryScreen((LibraryScreenModel)m));
        pages.Register<ArtistRef>(target => new LibraryScreenModel(services.GetRequiredService<LibraryActions>(), target),
            m => new LibraryScreen((LibraryScreenModel)m, services.GetService<PocketMusic.Discography.DiscographyPages>()));
        Page<PlaylistRef>();
        Page<PlaylistFolderRef>();
        Page<FavoritesRef>();
        Page<RecentlyAddedRef>();
        Page<RecentlyPlayedRef>();
        Page<AddTracksRef>();
        Page<GenreRef>();
        void PodcastPage<T>() where T : NavRef => pages.Register<T>(target => target,
            target => new Podcasts.PodcastView(services.GetRequiredService<Podcasts.PodcastViewModel>(), (NavRef)target));
        PodcastPage<Podcasts.PodcastsRef>();
        PodcastPage<Podcasts.PodcastRef>();
        PodcastPage<Podcasts.PodcastSearchRef>();
        pages.Register<InternetRadio.RadioRef>(_ => services.GetRequiredService<InternetRadio.RadioViewModel>(), m => new InternetRadio.RadioView((InternetRadio.RadioViewModel)m,
            () => services.GetService<INavigator>()?.Open(new Settings.SettingsExternalServicesRef())));
        pages.Register<TrackLyricsRef>(r => r, m => LyricsPage(services, (TrackLyricsRef)m));
        return pages;
    }

    /// <summary>
    /// The lyrics screen of a track the menu «Текст» or a search result opened: its lyrics, or the state that says why it has
    /// none, with «Найти текст». A touch on a timed line of a track that does not play starts it from that line.
    /// </summary>
    private static Control LyricsPage(IServiceProvider services, TrackLyricsRef target)
    {
        // The page takes the whole screen, dark like the lyrics over «Сейчас играет», whatever the theme of the app.
        var host = new ContentControl { Name = "TrackLyricsPage", Background = LyricsView.PageBrush };
        FullScreenPage.SetIsFullScreen(host, true);
        host.PropertyChanged += (_, e) =>
        {
            if (e.Property == FullScreenPage.InsetsProperty && (host.Content as ThemeVariantScope)?.Child is LyricsView shown)
                shown.SetInsets(FullScreenPage.GetInsets(host));
        };
        var actions = services.GetRequiredService<LibraryActions>();
        var id = target.TrackId;
        LyricsViewModel? lyrics = null;
        IDisposable? mode = null;
        var generation = 0;

        void OnLyricsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // «Назад» while lines are being selected ends the selection; the page stays.
            if (e.PropertyName != nameof(LyricsViewModel.IsSelecting) || lyrics is null) return;
            mode?.Dispose();
            mode = lyrics.IsSelecting ? actions.Shell?.Modes.Enter(lyrics.ClearSelection) : null;
        }

        void Release()
        {
            generation++;
            mode?.Dispose();
            mode = null;
            host.Content = null;
            if (lyrics is not null) lyrics.PropertyChanged -= OnLyricsChanged;
            lyrics?.Dispose();
            lyrics = null;
        }

        host.AttachedToVisualTree += (_, _) => actions.Run(async () =>
        {
            var current = ++generation;
            var facts = services.GetRequiredService<ITrackFacts>();
            var state = await facts.GetLyricsStateAsync(id);
            var track = (await actions.Artwork.GetTracksAsync([id])).GetValueOrDefault(id);
            if (current != generation) return;
            lyrics = new(services.GetRequiredService<PlaybackSession>(), state, actions.Time, services.GetService<IShareText>(),
                services.GetService<IAccessibilityAnnouncer>(), id, services.GetService<ILyricsFinder>(), facts, track,
                position => actions.PlayFromLineAsync(id, position), target.Line);
            lyrics.PropertyChanged += OnLyricsChanged;
            var view = new LyricsView(lyrics, () => actions.Shell?.SelectedTab.Stack.Pop()) { Sheets = actions.Sheets, Snackbars = actions.Messages };
            view.SetInsets(FullScreenPage.GetInsets(host));
            host.Content = new ThemeVariantScope { RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark, Child = view };
        });
        host.DetachedFromVisualTree += (_, _) => Release();
        return host;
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
