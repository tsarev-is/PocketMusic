using PocketMusic.Core.Sources;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.Links;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Discography;

internal sealed record DiscographyAlbumRef(DiscographyArtist Artist, CatalogRelease Release, string? ArtistMbid) : NavRef
{
    /// <summary>
    /// The album of the library «Дополнить альбом» opened the page for, or <see langword="null"/>.
    /// </summary>
    internal PocketMusic.Core.Library.Health.AlbumCompletionTarget? Completion { get; init; }
    internal DiscographyEdition? Prepared { get; init; }
    internal SearchCopyOrigin? SourceCopy { get; init; }
    internal MusicLink? SharedLink { get; init; }
    internal Core.Metadata.Outbound.OutboundIntent? LinkSearch { get; init; }
}

/// <summary>
/// Connects the artist and album pages to the shared catalog and download services.
/// </summary>
public sealed class DiscographyPages(IServiceProvider services)
{
    internal INavigator? Navigator => services.GetService<INavigator>();
    internal ShellViewModel? Shell => services.GetService<ShellViewModel>();
    internal DiscographyStore Store => services.GetRequiredService<DiscographyStore>();
    internal DiscographyCatalog Catalog => services.GetRequiredService<DiscographyCatalog>();
    internal DiscographyDownloads Downloads => services.GetRequiredService<DiscographyDownloads>();
    internal DownloadJobStore Jobs => services.GetRequiredService<DownloadJobStore>();

    internal DiscographyViewModel Artist(DiscographyArtist artist, string? mbid = null, PlaceholderArt? placeholder = null) =>
        new(artist, Store, Catalog, Downloads, Jobs, Logger<DiscographyViewModel>(), services.GetService<Core.Platform.INetworkStatus>(), mbid, placeholder);

    /// <summary>
    /// «Ещё треки» of the artist of a discography, or <see langword="null"/> when the app has no search for them.
    /// </summary>
    /// <param name="discography">
    /// The discography of the page.
    /// </param>
    /// <param name="anchor">
    /// The page.
    /// </param>
    /// <returns>
    /// The section.
    /// </returns>
    internal Control? Songs(DiscographyViewModel discography, Control anchor) => services.GetService<ArtistSongSearch>() is { } search
        ? new ArtistSongsSection(new(discography, search, Logger<ArtistSongsViewModel>(), services.GetService<Core.Platform.INetworkStatus>()), this, anchor) : null;

    internal IArtworkSource? Artwork => services.GetService<IArtworkSource>();

    internal void OpenSource(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https")
            services.GetService<Core.Platform.ISourceLinkLauncher>()?.Open(address);
    }

    internal Core.Playback.IPlaybackService Playback => services.GetRequiredService<Core.Playback.IPlaybackService>();
    internal bool Offline => services.GetService<Core.Platform.INetworkStatus>()?.IsConnected == false;
    internal DownloadCoordinator Queue => services.GetRequiredService<DownloadCoordinator>();
    internal SnackbarQueue Messages => services.GetRequiredService<SnackbarQueue>();
    internal ICandidatePreview? CandidatePreview => services.GetService<ICandidatePreview>();
    internal NetworkSearchActions? Network => services.GetService<NetworkSearchActions>();
    internal Player.PlaybackSession? Session => services.GetService<Player.PlaybackSession>();

    internal ILogger<T> Logger<T>() => services.GetRequiredService<ILogger<T>>();

    internal void Register(PageRegistry pages)
    {
        if (services.GetService<Core.Acquisition.Follow.ArtistFollows>() is { } follows)
            pages.Register<FollowedArtistsRef>(target => target, _ => new FollowedArtistsView(follows,
                services.GetService<Core.Metadata.Outbound.ExternalServices>(), Navigator, services.GetService<TimeProvider>() ?? TimeProvider.System,
                services.GetService<DownloadJobStore>()));
        pages.Register<DiscographyAlbumRef>(target => target, context => Album((DiscographyAlbumRef)context));
        pages.Register<NetworkArtistRef>(target => Artist(new(target.Name, NetworkId: target.BrowseId, NetworkImage: target.Thumbnail, Source: target.Source),
                target.Mbid, target.ArtistPlaceholder),
            context => ArtistPage((DiscographyViewModel)context));
        pages.Register<NetworkAlbumRef>(AlbumTarget, context => Album((DiscographyAlbumRef)context));
    }

    internal static DiscographyAlbumRef AlbumTarget(NetworkAlbumRef target) =>
        new(new(target.Artist ?? ""),
            target.Source == SourceIds.Bandcamp
                ? new CatalogRelease(Core.Sources.Bandcamp.BandcampDiscography.Key("a", target.BrowseId), target.Title, ReleaseTypes.None)
                    { Source = target.Source, SourceId = target.BrowseId, SourcePageId = target.SourcePageId, SourceType = "a", Artist = target.Artist }
                : target.Source == Core.Sources.SoundCloud.SoundCloudParser.SourceName
                ? new CatalogRelease(DiscographyCatalog.SoundCloudPrefix + target.BrowseId, target.Title, ReleaseTypes.None, CoverUrl: target.Thumbnail)
                    { Source = target.Source, SourceId = target.BrowseId, Artist = target.Artist }
                : new CatalogRelease(target.BrowseId, target.Title, ReleaseTypes.None, CoverUrl: target.Thumbnail), null)
        {
            Prepared = target.Prepared,
            SourceCopy = new(target.Source, target.BrowseId),
            SharedLink = target.SharedLink,
            LinkSearch = target.LinkSearch,
        };

    private Control Album(DiscographyAlbumRef target) => new DiscographyAlbumView(new(target, this), this);

    private Control ArtistPage(DiscographyViewModel model)
    {
        var page = new Grid { Name = "NetworkArtist", RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        var heading = model.Artist.Name.Length == 0 ? MusicLinkTexts.Channel : model.Artist.Name;
        var lead = new ContentControl { Name = "NetworkArtistHeader" };
        var releases = new ContentControl { Name = "NetworkArtistReleases" };
        var section = new DiscographySection(model, this, page);
        var body = new StackPanel { Margin = new Thickness(16, 8, 16, 24), Spacing = 16, Children = { lead, releases, section } };
        if (Songs(model, page) is { } songs)
            body.Children.Add(songs);
        void UpdateArtist()
        {
            var leadContent = new StackPanel { Spacing = 8 };
            var art = DiscographySection.Picture(model.ArtistPicture, 120, model.ArtistPlaceholder);
            art.CornerRadius = new CornerRadius(60);
            leadContent.Children.Add(art);
            var name = Ui.Text(model.NetworkPage?.Name ?? heading, "Title1", 2);
            AutomationProperties.SetHeadingLevel(name, 1);
            leadContent.Children.Add(name);
            if (ArtistFollowUi.Button(() => new(model.NetworkPage?.Name ?? model.Artist.Name, model.Artist.LocalId, null,
                    model.Artist.NetworkId is null ? null : model.Artist.Source, model.Artist.NetworkId), () => model, () => section) is { } follow)
                leadContent.Children.Add(follow);
            if (model.NetworkPage?.Description is { Length: > 0 } description)
            {
                var text = Ui.Text(description, "Body", 3);
                leadContent.Children.Add(text);
                if (description.Length > 120)
                    leadContent.Children.Add(Ui.Button(Strings.Discography_More, () => text.MaxLines = text.MaxLines == 0 ? 3 : 0, "secondary"));
            }
            lead.Content = leadContent;
        }
        // The releases of the page of YouTube Music that the discography does not show as cards, usable while the discography loads. A
        // card hides the chip of its own release (its ID, or the very title with the note of its edition): a deluxe edition keeps its chip.
        void UpdateReleases()
        {
            var shown = model.Shown.Select(row => row.Release).ToList();
            var ids = shown.SelectMany(release => release.AllIds).ToHashSet(StringComparer.Ordinal);
            var titles = shown.Where(release => release.IsMusicBrainz).Select(release => DiscographyMatching.ExactKey(release.Title))
                .ToHashSet(StringComparer.Ordinal);
            var rest = model.NetworkPage is not { } network ? []
                : network.Releases.Where(release => !ids.Contains(release.BrowseId) && !titles.Contains(DiscographyMatching.ExactKey(release.Title)))
                    .ToList();
            if (rest.Count == 0)
            {
                releases.Content = null;
                return;
            }
            releases.Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    Ui.Text(Strings.Discography_YouTubeMusicReleases, "Headline"),
                    new ChipStrip(rest.Select(release =>
                        Ui.Button(release.Title, () => Navigator?.Open(new NetworkAlbumRef(release.BrowseId, release.Title, model.Artist.Name)), "chip"))),
                },
            };
        }
        UpdateArtist();
        UpdateReleases();
        IDisposable? mode = null;
        var footer = new ContentControl();
        page.Place(NetworkPageParts.Header(heading, Shell), 0);
        page.Place(new ScrollViewer { Content = body, ClipToBounds = true }, 0, 1);
        page.Place(footer, 0, 2);
        ViewLifetime.Observe(page, model, property =>
        {
            if (property is null or nameof(model.NetworkPage) or nameof(model.ArtistPicture))
                UpdateArtist();
            if (property is null or "" or nameof(model.NetworkPage))
                UpdateReleases();
            if (property is null or nameof(model.Selecting) or nameof(model.Selected) or nameof(model.Estimating))
                footer.Content = model.Selecting ? SelectionBar(page, model) : null;
            if (property is null or nameof(model.Selecting))
            {
                mode?.Dispose();
                mode = model.Selecting ? Shell?.Modes.Enter(model.ExitSelection) : null;
            }
        });
        page.DetachedFromVisualTree += (_, _) => { mode?.Dispose(); mode = null; };
        return page;
    }

    internal Control SelectionBar(Control anchor, DiscographyViewModel model)
    {
        var rows = model.Selected;
        var button = Ui.Button(DiscographyText.Download, () =>
        {
            var selected = model.Selected.Select(row => new ConfirmationAlbum(row.Release, row.Edition, MissingSingles: false)).ToList();
            ShowConfirmation(anchor, model.Artist, model.Catalog?.ArtistMbid, selected, false, model.ExitSelection);
        }, "primary");
        button.Name = "DiscographyConfirmSelection";
        button.IsEnabled = rows.Count != 0 && !model.Estimating;
        var panel = new Border
        {
            Name = "DiscographySelectionBar",
            Padding = new Thickness(16, 8),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    Ui.Text(model.Estimating ? Loc.Format(Strings.Discography_SelectionEstimating, rows.Count, DiscographyText.Size(model.Free))
                        : DiscographyText.Selection(rows.Count, rows.Sum(r => r.Estimate), model.Free), "Subhead", 2),
                    button,
                },
            },
        };
        panel.Role(Border.BackgroundProperty, "Surface.Card");
        panel.Role(Border.BorderBrushProperty, "Line.Divider");
        return panel;
    }

    internal void ShowConfirmation(Control anchor, DiscographyArtist artist, string? mbid, IReadOnlyList<ConfirmationAlbum> rows,
        bool albumOnly, Action? success = null)
    {
        if (anchor.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var model = new DiscographyConfirmationModel(artist, mbid, rows, Catalog, Downloads, albumOnly, Logger<DiscographyConfirmationModel>());
        host.Show(DiscographyConfirmation.Create(host, model, Navigator, () =>
        {
            success?.Invoke();
            Message(Strings.Discography_AddedToDownloads);
        }, WishAsync));
    }

    internal void RememberNetworkTracks(DiscographyEdition edition)
    {
        if (!edition.IsMusicBrainz && services.GetService<AlbumTotals>() is { } totals)
            totals.Set(edition.Source + ":" + (edition.SourceId ?? edition.Id), [.. edition.Tracks.Select(t => new EditionTrackKey(t.Title, t.DurationMs))]);
    }

    internal async Task WishAsync(DownloadJob album)
    {
        if (await Jobs.GetAsync(album.Id) is not { Discography.Edition: { } edition })
            return;
        await WishAsync(edition);
        await Jobs.MarkDiscographyHandledAsync(album.Id);
    }

    internal async Task WishAsync(DiscographyEdition edition)
    {
        var added = await services.GetRequiredService<WishlistStore>().AddAsync(WishlistItem.ForEdition(edition));
        Message(added ? OnlineSearchTexts.AddedToWishlist : OnlineSearchTexts.AlreadyInWishlist, OnlineSearchTexts.Open, OpenWishlist);
    }

    internal async Task RetryAsync(DownloadJob album, bool missingTracks = false)
    {
        if (await Downloads.RetryAsync(album, missingTracks) is > 0 and var missing)
            Message(DiscographyText.Shortage(missing));
    }

    internal async Task ChooseAsync(DownloadJob album, int candidate)
    {
        if (await Downloads.ChooseAsync(album, candidate) is > 0 and var missing)
            Message(DiscographyText.Shortage(missing));
    }

    internal void Message(string text, string? label = null, Action? action = null) =>
        services.GetService<SnackbarQueue>()?.Show(new SnackbarMessage(text, ActionLabel: label, Action: action));

    private void OpenWishlist()
    {
        Shell?.SelectTab(TabId.Downloads);
        services.GetService<DownloadsViewModel>()?.SelectSegment(DownloadSegment.Wishlist);
    }

    internal async Task PlayAsync(long album, string title)
    {
        var jobs = await Jobs.GetOverviewAsync();
        if (jobs.FirstOrDefault(j => j.ParentId == album && j.TrackId.HasValue && j.Reason != DownloadReason.AlreadyInCollection)?.TrackId is { } track &&
            await Jobs.ReleaseOfAsync(track) is { } release && services.GetService<ISearchHost>() is { } playback)
            await playback.PlayAsync(new AlbumRef(release), title);
    }
}
