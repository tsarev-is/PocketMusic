using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.Links;

namespace PocketMusic.Search;

public sealed partial class SearchViewModel
{
    private readonly IMusicLinkResolver? _resolver;
    private CancellationTokenSource? _reading;
    private CancellationTokenSource? _albumOpening;

    [ObservableProperty]
    public partial MusicLinkState? Music { get; private set; }

    internal void CancelMusicLink()
    {
        _reading?.Cancel();
        _reading = null;
        if (Music is { Status: MusicLinkStatus.Reading } reading)
            Music = reading with { Status = MusicLinkStatus.Waiting };
        // Hiding Search stops automatic navigation. Sources can still finish as in an ordinary search.
        if (_albumOpening is { IsCancellationRequested: false } opening && Music is { } music)
        {
            _albumOpening = null;
            opening.Cancel();
            Music = music with { Status = MusicLinkStatus.Ready };
            SaveSession();
        }
    }

    private void ClearMusicLink()
    {
        CancelMusicLink();
        if (Music is not null)
        {
            _onlineCancellation?.Cancel();
            _online = null;
        }
        Music = null;
    }

    internal async Task ShareMusicLinkAsync(MusicLink link, string text)
    {
        _ownerTyped = true;
        await SelectModeAsync(SearchMode.FindAndDownload);
        ReplaceQuery(text);
        BeginMusicLink(link);
        await ReadMusicLinkAsync(open: true);
    }

    /// <summary>
    /// Shows the card of a link that another app has opened: the text waits in the field and nothing is sent or downloaded.
    /// </summary>
    internal async Task ShowLinkAsync(string text)
    {
        _ownerTyped = true;
        ClearMusicLink();
        await SelectModeAsync(SearchMode.FindAndDownload);
        ReplaceQuery(text);
        ScrollOffset = 0;
        if (InOnline)
            UnsentOnline();
        else
            await SearchAsync();
    }

    private void BeginMusicLink(MusicLink link)
    {
        _searchIntent = null;
        ClearMusicLink();
        _searchCancellation?.Cancel();
        _onlineCancellation?.Cancel();
        _debounce?.Cancel();
        _noNetwork = false;
        ShowSkeleton = false;
        _online = null;
        Link = null;
        Chip = SearchChip.All;
        Music = new(link, MusicLinkStatus.Waiting);
        NotifyOnline();
        SaveSession();
    }

    internal async Task ActivateMusicLinkAsync()
    {
        if (Music is not { } music || music.Status == MusicLinkStatus.Reading ||
            music.Link.Kind is MusicLinkKind.Playlist or MusicLinkKind.Other)
            return;
        _host.HideKeyboard();
        if (!InOnline)
            await SelectModeAsync(SearchMode.FindAndDownload);
        if (music.Status == MusicLinkStatus.Fallback)
        {
            Music = null;
            await FindOnlineAsync(SearchTrigger.Find);
        }
        else if (music.Target is { } target)
            await OpenMusicTargetAsync(music.Link, target);
        else
            await ReadMusicLinkAsync(open: true);
    }

    private async Task ReadMusicLinkAsync(bool open)
    {
        if (Music is not { Link: var link } || link.Kind is MusicLinkKind.Other or MusicLinkKind.Playlist)
            return;
        if (link.Service == OutboundProvider.YouTubeMusic)
        {
            var name = link.Slug ?? MusicLinkTexts.Channel;
            ReplaceQuery(name);
            Music = new(link, MusicLinkStatus.Ready, new(link.Service, link.Kind, name, name));
        }
        else
        {
            Music = new(link, MusicLinkStatus.Reading);
            using var reading = _reading = new CancellationTokenSource();
            var token = reading.Token;
            var offline = _onlineSearch?.HasNetwork == false;
            LinkResolution result;
            try
            {
                result = offline || _resolver is null ? new(link)
                    : await Task.Run(() => _resolver.ResolveAsync(link, token), token);
                if (token.IsCancellationRequested)
                    return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                    return;
                _logger.LogWarning("Reading a music link from {Provider} failed ({Error}).", link.Service, ex.GetType().Name);
                Music = new(link, MusicLinkStatus.Failed);
                SaveSession();
                return;
            }
            finally
            {
                if (_reading == reading)
                    _reading = null;
            }

            link = result.Link;
            if (link.Kind is MusicLinkKind.Playlist or MusicLinkKind.Other)
                Music = new(link, MusicLinkStatus.Waiting);
            else if (result.Query is { } target)
            {
                if (target.Artist.Length == 0 && link.Service == OutboundProvider.Spotify)
                    target = target with { Artist = MusicLinks.SharedArtist(Query, link, target.Title) };
                Music = new(link, MusicLinkStatus.Ready, target);
            }
            else if (MusicLinks.Fallback(Query, link) is { Length: > 0 } fallback)
            {
                ReplaceQuery(fallback);
                Music = new(link, MusicLinkStatus.Fallback);
            }
            else
                Music = new(link, offline ? MusicLinkStatus.Offline : MusicLinkStatus.Failed);
        }

        SaveSession();
        if (open && Music.Target is { } query)
            await OpenMusicTargetAsync(link, query);
    }

    // The tracklists read here and the page opened by itself belong to the search of the link: nothing is read as an artist catalog
    // before the owner touches something.
    private async Task<NetworkAlbumRef?> MatchingAlbumAsync(LinkQuery target, OnlineResults results, HashSet<string> checkedAlbums,
        OutboundIntent search, CancellationToken token)
    {
        foreach (var album in target.AlbumCandidates(results))
        {
            if (!checkedAlbums.Add(album.Ref))
                continue;
            var page = new NetworkAlbumRef(album.Id, album.Title, album.Artists.FirstOrDefault(), album.Source, album.ArtistId, album.ThumbnailUrl);
            page = page with { SharedLink = Music?.Link, LinkSearch = search };
            if (target.CountMatches(album.TrackCount))
                return page;

            // YouTube Music omits the count on its search cards. Reuse the page's own catalog read and pass it the tracklist.
            try
            {
                using var reads = OutboundIntent.BeginSearchReads(search);
                if (await _host.ReadEditionAsync(page, token) is { } edition && target.CountMatches(edition.Tracks.Count))
                    return page with { Prepared = edition };
            }
            catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex))
            {
                _logger.LogInformation("The linked album tracklist was unavailable ({Error}).", ex.GetType().Name);
            }
            token.ThrowIfCancellationRequested();
        }
        return null;
    }

    private async Task OpenMusicTargetAsync(MusicLink link, LinkQuery target)
    {
        _host.HideKeyboard();
        ReplaceQuery(target.SearchText);
        Chip = SearchChip.All;
        Music = new(link, MusicLinkStatus.Opened, target);
        SaveSession();
        if (target.Kind == MusicLinkKind.Artist)
        {
            var channel = link.Service == OutboundProvider.YouTubeMusic ? link.Id : null;
            _host.Open(new NetworkArtistRef(channel, channel is null ? target.Artist : ""));
            return;
        }
        await RunOnlineAsync(Query, OutboundIntent.Search(InOnline, SearchTrigger.MusicLink, Query), target);
    }
}
