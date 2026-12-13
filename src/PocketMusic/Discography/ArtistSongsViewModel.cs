using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Discography;

/// <summary>
/// What «Ещё треки» shows.
/// </summary>
internal enum ArtistSongsState
{
    /// <summary>
    /// The search was not run: the button offers it.
    /// </summary>
    Offered,

    /// <summary>
    /// The sources are asked.
    /// </summary>
    Searching,

    /// <summary>
    /// The songs are shown.
    /// </summary>
    Ready,

    /// <summary>
    /// The sources know no other song.
    /// </summary>
    Nothing,

    /// <summary>
    /// The phone has no network.
    /// </summary>
    Offline,

    /// <summary>
    /// Every source is switched off.
    /// </summary>
    Disabled,

    /// <summary>
    /// No source answered.
    /// </summary>
    Failed,
}

/// <summary>
/// The songs of the artist of a page that no catalog lists. They are looked for at once when the discography knows little of the artist,
/// otherwise by the button; leaving the page stops the search.
/// </summary>
internal sealed class ArtistSongsViewModel(DiscographyViewModel discography, ArtistSongSearch search, ILogger<ArtistSongsViewModel> logger,
    INetworkStatus? network = null) : ObservableObject
{
    private CancellationTokenSource? _page;
    private CancellationTokenSource? _running;
    private ArtistCatalog? _considered;
    private Task? _memory;
    private bool _resume;
    private (IReadOnlyList<TrackCard> Songs, IReadOnlyList<TrackCard> Namesakes) _found = ([], []);
    private ArtistCatalog? _listed;

    internal ArtistSongsState State { get; private set; }

    /// <summary>
    /// Whether the page knows the name of the artist: without it there is nothing to look for.
    /// </summary>
    internal bool HasArtist => !string.IsNullOrWhiteSpace(discography.Artist.Name) && discography.Artist.Name != discography.Artist.NetworkId;

    internal IReadOnlyList<TrackCard> Songs { get; private set; } = [];

    internal IReadOnlyList<TrackCard> Namesakes { get; private set; } = [];

    internal bool Partial { get; private set; }

    /// <summary>
    /// The page is shown: what an earlier search found comes first, and a search the owner left goes on.
    /// </summary>
    internal async Task AttachAsync()
    {
        if (_page is not null)
            return;
        _page = new CancellationTokenSource();
        discography.PropertyChanged += OnDiscography;
        if (_resume)
        {
            await FindAsync();
            return;
        }

        await ConsiderAsync();
    }

    internal void Detach()
    {
        discography.PropertyChanged -= OnDiscography;
        if (State == ArtistSongsState.Searching)
        {
            _resume = true;
            State = ArtistSongsState.Offered;
        }

        _running?.Cancel();
        _running = null;
        _page?.Cancel();
        _page?.Dispose();
        _page = null;
        _memory = null;
        _considered = null;
    }

    internal async Task FindAsync()
    {
        if (_page is not { } page || !HasArtist)
            return;
        _running?.Cancel();
        _running = null;
        _resume = false;
        if (network?.IsConnected == false)
        {
            Set(ArtistSongsState.Offline);
            return;
        }

        using var running = _running = CancellationTokenSource.CreateLinkedTokenSource(page.Token);
        var token = running.Token;
        Set(ArtistSongsState.Searching);
        var outcome = ArtistSongsState.Failed;
        try
        {
            await ShowAsync(await search.FindAsync(discography.Artist, token), ArtistSongsState.Searching, token);
            return;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (SourceSearchException ex)
        {
            outcome = ex.Failure == SourceFailure.Disabled ? ArtistSongsState.Disabled
                : network?.IsConnected == false ? ArtistSongsState.Offline : ArtistSongsState.Failed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation("The other songs of an artist could not be read ({Error}).", ex.GetType().Name);
        }
        finally
        {
            if (_running == running)
                _running = null;
        }

        Set(outcome);
    }

    private async Task ShowAsync(ArtistSongs found, ArtistSongsState asked, CancellationToken token)
    {
        var songs = await search.CardsAsync(found.Songs, token);
        var namesakes = await search.CardsAsync(found.Namesakes, token);
        token.ThrowIfCancellationRequested();
        // The owner may start a search while the remembered answer is read: the search is what the page waits for.
        if (State != asked)
            return;
        (_found, Partial) = ((songs, namesakes), found.FailedSources.Count > 0);
        Publish();
    }

    // The releases of the page hold some of the songs: those are not shown twice.
    private void Publish()
    {
        _listed = discography.Catalog;
        (Songs, Namesakes) = (Unlisted(_found.Songs), Unlisted(_found.Namesakes));
        Set(Songs.Count + Namesakes.Count > 0 ? ArtistSongsState.Ready : ArtistSongsState.Nothing);

        IReadOnlyList<TrackCard> Unlisted(IReadOnlyList<TrackCard> cards) =>
            _listed is { Releases.Count: > 0 } catalog ? cards.Where(card => !ArtistSongSearch.IsListed(catalog, card)).ToList() : cards;
    }

    private void OnDiscography(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or ""))
            return;
        if (State is ArtistSongsState.Ready or ArtistSongsState.Nothing && discography.Catalog != _listed && discography.Catalog is not null)
            Publish();
        _ = ConsiderAsync();
    }

    // What an earlier search found needs no request. Otherwise a catalog that knows little of the artist starts the search without a press,
    // once for a catalog.
    private async Task ConsiderAsync()
    {
        if (_page is not { } page || State != ArtistSongsState.Offered || !HasArtist)
            return;
        var token = page.Token;
        try
        {
            await (_memory ??= RememberAsync(token));
            if (token.IsCancellationRequested || State != ArtistSongsState.Offered)
                return;
            OnPropertyChanged(nameof(State));
            if (discography.Loading || discography.LoadingPresence || discography.Failed || discography.Catalog is not { } catalog || catalog == _considered)
                return;
            _considered = catalog;
            if (network?.IsConnected != false && await search.IsWorthAskingAsync(discography.Artist, catalog, token) &&
                !token.IsCancellationRequested && State == ArtistSongsState.Offered)
                await FindAsync();
        }
        catch (Exception ex) when (token.IsCancellationRequested || DiscographyViewModel.IsReadFailure(ex))
        {
            // The button stays.
        }
    }

    private async Task RememberAsync(CancellationToken token)
    {
        if (await search.RememberedAsync(discography.Artist, token) is { } remembered && State == ArtistSongsState.Offered)
            await ShowAsync(remembered, ArtistSongsState.Offered, token);
    }

    private void Set(ArtistSongsState state)
    {
        State = state;
        OnPropertyChanged(nameof(State));
    }
}
