using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Discography;
using PocketMusic.Downloads;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Editions;

/// <summary>
/// The buttons of a release or an artist outside the collection, the same in «Радар релизов» and on «Можно скачать»: what they do and
/// what they say.
/// </summary>
/// <param name="offers">
/// Does the work.
/// </param>
/// <param name="messages">
/// The snackbar.
/// </param>
/// <param name="navigator">
/// Opens the pages.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class OfferActions(IReleaseOffers offers, SnackbarQueue messages, INavigator navigator, ILogger<OfferActions> logger)
{
    private readonly Dictionary<long, string> _busy = [];

    /// <summary>
    /// Raised on the UI thread when a search for an offer begins or ends.
    /// </summary>
    internal event Action? Changed;

    internal IReleaseOffers Offers => offers;

    /// <summary>
    /// What is being done for an offer now.
    /// </summary>
    internal string? BusyWith(ReleaseOffer offer) => _busy.GetValueOrDefault(offer.Id);

    internal void Download(ReleaseOffer offer, string listId, string surface) => Run(offer, EditionTexts.SearchingSource, async () =>
    {
        // The touch proves that the row was seen: the download is credited to it even when a second has not passed.
        await offers.ShownAsync(listId, surface, [offer]);
        var outcome = await offers.DownloadAsync(offer);
        switch (outcome)
        {
            case OfferOutcome.Started:
                messages.Show(new(EditionTexts.DownloadStarted, ActionLabel: OnlineSearchTexts.Open,
                    Action: () => navigator.Open(new DownloadsRef(DownloadSegment.Downloads))));
                break;
            case OfferOutcome.NoSource:
                OfferWish(EditionTexts.NoSource, offer);
                break;
            default:
                messages.Show(new(outcome switch
                {
                    OfferOutcome.Owned => EditionTexts.AlreadyOwned,
                    OfferOutcome.NoSpace => EditionTexts.NoSpace,
                    _ => EditionTexts.Failed,
                }));
                break;
        }
    });

    internal void Preview(ReleaseOffer offer) => Run(offer, offer.Copy is null ? EditionTexts.PreviewPending : null, async () =>
    {
        if (!await offers.PreviewAsync(offer))
        {
            OfferWish(EditionTexts.PreviewMissing, offer);
        }
    });

    internal void Wish(ReleaseOffer offer) => Run(offer, null, async () =>
    {
        await offers.WishAsync(offer);
        messages.Show(new(EditionTexts.Wished, ActionLabel: OnlineSearchTexts.Open,
            Action: () => navigator.Open(new DownloadsRef(DownloadSegment.Wishlist))));
    });

    internal void Refuse(ReleaseOffer offer) => Run(offer, null, async () =>
    {
        await offers.DismissAsync(offer);
        messages.Show(new(EditionTexts.Refused, new Undoable(() => Run(offer, null, () => offers.DismissAsync(offer, false)))));
    });

    /// <summary>
    /// Opens the release with its tracks, or the artist with the discography.
    /// </summary>
    internal void Open(ReleaseOffer offer)
    {
        NavRef page = offer switch
        {
            { Title: { } title, ReleaseGroup: { } group } => new DiscographyAlbumRef(new DiscographyArtist(offer.Artist, offer.ArtistId),
                new CatalogRelease(group, title, ReleaseTypes.Album, offer.Date), offer.ArtistMbid),
            { Title: { } title, Copy: { Source: SourceIds.Bandcamp, AlbumId: { } album } copy } => new NetworkAlbumRef(album, title, offer.Artist, SourceIds.Bandcamp, copy.ArtistId),
            _ => new NetworkArtistRef(string.Empty, offer.Artist, Mbid: offer.ArtistMbid),
        };
        navigator.Open(page);
    }

    internal void ShowReleaseMenu(ReleaseOffer offer, SheetHost host, ShellViewModel? shell)
    {
        if (offer.Title is not { } title)
            return;

        var copy = offer.Copy;
        var origin = SearchCopyOrigin.Create(copy?.Source, copy?.Kind == RawKind.Album ? copy.Id : copy?.AlbumId);
        var actions = new List<MenuAction>();
        if (origin is not null && Ui.Service<NetworkSearchActions>() is { } network && (offer.Url ?? copy?.ReleaseUrl) is { } url)
            actions.Add(new(OnlineSearchTexts.OpenIn(OnlineSearchTexts.SourceLabel(origin.Source)), Icons.ChevronRight,
                () => { network.OpenSource(url); return null; }));
        actions.Add(FindElsewhere.Action(SearchIntent.Album(offer.Artist, title, origin), shell));
        host.Show(ActionMenu.Create(title, offer.Artist, null, [actions], host, messages,
            Core.Presentation.ArtworkPlaceholders.ForAlbum(offer.Artist, title)));
    }

    private void OfferWish(string text, ReleaseOffer offer) => messages.Show(offer.Status == OfferStatus.Offered
        ? new(text, ActionLabel: EditionTexts.Wish, Action: () => Wish(offer)) : new(text));

    private void Run(ReleaseOffer offer, string? doing, Func<Task> work) => _ = RunAsync(offer, doing, work);

    private async Task RunAsync(ReleaseOffer offer, string? doing, Func<Task> work)
    {
        if (_busy.ContainsKey(offer.Id))
        {
            return;
        }

        if (doing is not null)
        {
            _busy[offer.Id] = doing;
            Changed?.Invoke();
        }

        try
        {
            await work();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "An action with a release outside the collection failed.");
            messages.Show(new(EditionTexts.Failed));
        }
        finally
        {
            if (doing is not null)
            {
                _busy.Remove(offer.Id);
                Changed?.Invoke();
            }
        }
    }

    private sealed class Undoable(Action undo) : IUndoableOperation
    {
        public void Undo() => undo();
    }
}
