using Microsoft.Extensions.Logging;
using PocketMusic.Texts;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sharing;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Downloads;

/// <summary>
/// Receives text shared by Android or selected on a search card.
/// </summary>
public interface ILinkIntake
{
    /// <summary>
    /// Queues distinct links and reports the result to the owner.
    /// </summary>
    Task ReceiveAsync(string text);

    /// <summary>
    /// Shows the card «Скачать по ссылке» in the search: a link another app opens here downloads nothing without a touch of the owner.
    /// </summary>
    Task OfferAsync(string text);

    /// <summary>
    /// Opens the card of a track a link of the site carries; nothing plays or downloads without a press. A link without names, a file of
    /// another phone or a card that cannot be shown waits in the search as <see cref="OfferAsync"/> shows it.
    /// </summary>
    /// <param name="track">
    /// The track of the link.
    /// </param>
    /// <returns>
    /// A task that completes when the card or the search is shown.
    /// </returns>
    Task OpenSharedTrackAsync(SharedTrack track);
}

/// <summary>
/// Creates acquisition jobs and provides the appropriate snackbar action.
/// </summary>
public sealed class LinkIntake(DownloadCoordinator downloads, SnackbarQueue messages, IServiceProvider services,
    ILogger<LinkIntake>? logger = null) : ILinkIntake
{
    /// <inheritdoc />
    public async Task OfferAsync(string text)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (DownloadLinks.Extract(text) is not [var first, ..])
            {
                messages.Show(new(DownloadTexts.NoLink));
                return;
            }

            var shell = services.GetRequiredService<ShellViewModel>();
            shell.CloseNowPlaying();
            shell.OpenFindAndDownload();
            if (shell.SelectedTab.Stack.Root.ViewModel is Search.SearchViewModel search)
                // The address alone does not say which song it is.
                await search.ShowLinkAsync(first.Soulseek is { } file ? SharedTrackText.Names(file.Artist, file.Title) + " " + file.Address : text);
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task OpenSharedTrackAsync(SharedTrack track)
    {
        if (track.Card() is not { } card || !await ShowCardAsync(card).ConfigureAwait(false))
            await OfferAsync(track.Address).ConfigureAwait(false);
    }

    // The card opens over the screen that is shown. A link may have started the app: the card waits for the shell a while.
    private async Task<bool> ShowCardAsync(TrackCard card)
    {
        try
        {
            card = card with { Owned = await OwnedAsync(card.Primary).ConfigureAwait(false) };
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (services.GetService<SheetPresenter>() is not { } sheets)
                    return false;
                SheetHost? host;
                for (var wait = 0; (host = sheets.Host) is null || TopLevel.GetTopLevel(host) is null; wait++)
                {
                    if (wait == ShellWaits)
                        return false;
                    await Task.Delay(ShellPoll);
                }

                var shown = host.Current;
                var artwork = services.GetService<IArtworkSource>();
                Search.NetworkTrackMenu.Show(host, card, services.GetService<Search.NetworkSearchActions>(), services.GetService<ShellViewModel>(), messages,
                    (art, copy) => Search.NetworkThumbnail.Bind(art, artwork, OutboundIntent.ArtistDiscography, copy.Raw.ThumbnailUrl, art.Width));
                // A sheet that does not let itself be closed keeps its place: the link waits in the search below it.
                return host.Current is { } opened && !ReferenceEquals(opened, shown);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger?.LogWarning("Opening the card of a shared track failed ({Error}).", ex.GetType().Name);
            return false;
        }
    }

    // A track of the collection shows as one: the card offers no download of it.
    private async Task<OwnedMark> OwnedAsync(NormalizedCopy copy)
    {
        try
        {
            return services.GetService<CollectionMatcher>() is { } collection ? await collection.TrackAsync(copy).ConfigureAwait(false) : OwnedMark.None;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger?.LogInformation("The collection could not be checked for the shared track ({Error}).", ex.GetType().Name);
            return OwnedMark.None;
        }
    }

    private const int ShellWaits = 150;
    private static readonly TimeSpan ShellPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Queues shared links or offers to open an existing recording.
    /// </summary>
    public async Task ReceiveAsync(string text)
    {
        var links = DownloadLinks.Extract(text);
        if (links.Count == 0)
        {
            Dispatcher.UIThread.Post(() => messages.Show(new(DownloadTexts.NoLink)));
            return;
        }

        var music = links.Where(link => link.Music is not null).ToArray();
        if (music.Length > 0)
        {
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    var shell = services.GetRequiredService<ShellViewModel>();
                    shell.OpenFindAndDownload();
                    if (music.Length > 1)
                        messages.Show(new(Loc.Format(Strings.Downloads_SkippedLinks, music.Length - 1)));
                    if (shell.SelectedTab.Stack.Root.ViewModel is Search.SearchViewModel search)
                        await search.ShareMusicLinkAsync(music[0].Music!, text);
                }
                catch (Exception ex)
                {
                    logger?.LogWarning("Opening the shared music link failed ({Error}).", ex.GetType().Name);
                }
            });
        }
        var supported = links.Where(link => link.Type is not (LinkType.Bandcamp or LinkType.MusicService)).ToArray();
        if (links.Any(link => link.Type == LinkType.Bandcamp))
        {
            Dispatcher.UIThread.Post(() => messages.Show(new(DownloadTexts.Reason(DownloadReason.Bandcamp),
                ActionLabel: Search.OnlineSearchTexts.ModeFindAndDownload,
                Action: () => services.GetRequiredService<ShellViewModel>().OpenFindAndDownload())));
        }
        if (supported.Length == 0)
            return;

        var collected = new List<long>();
        var failed = 0;
        foreach (var link in supported)
        {
            try
            {
                if (await downloads.ReceiveLinkAsync(link).ConfigureAwait(false) is { } existing)
                    collected.Add(existing);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // One link does not take the others with it.
                failed++;
                logger?.LogWarning(ex, "A shared link could not be added to the downloads.");
            }
        }

        if (failed == supported.Length)
        {
            Dispatcher.UIThread.Post(() => messages.Show(new(Strings.LibActionFailed)));
            return;
        }

        var missed = failed > 0 ? " · " + Loc.Format(Strings.Wishlist_FailedCount, failed) : "";
        if (collected.Count == 0 && supported.All(link => link.Soulseek is not null) && !downloads.SourceEnabled(Core.Sources.SourceIds.Soulseek))
        {
            Dispatcher.UIThread.Post(() => messages.Show(new(Strings.Downloads_SoulseekLinkWaits + missed, ActionLabel: Strings.Shell_Settings,
                Action: () => services.GetRequiredService<INavigator>().Open(new Settings.SettingsSoulseekRef()))));
            return;
        }

        var alreadyCollected = collected.Count == supported.Length - failed;
        var tracks = collected.Distinct().ToArray();
        var release = alreadyCollected && tracks.Length == 1
            ? await downloads.Store.ReleaseOfAsync(tracks[0]).ConfigureAwait(false) : null;
        Dispatcher.UIThread.Post(() => messages.Show(new((alreadyCollected ? DownloadTexts.AlreadyCollected : DownloadTexts.LinkAdded) + missed,
            ActionLabel: DownloadTexts.Open, Action: () =>
            {
                if (alreadyCollected)
                    services.GetRequiredService<INavigator>().Open(release is { } album ? new AlbumRef(album, tracks[0]) : new RecentlyAddedRef(tracks));
                else
                    services.GetRequiredService<INavigator>().Open(new DownloadsRef(DownloadSegment.Downloads));
            })));
    }
}
