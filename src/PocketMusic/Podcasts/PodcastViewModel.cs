using System.Text.Json;
using System.Xml;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Podcasts;

/// <summary>
/// The podcasts.
/// </summary>
/// <param name="Link">
/// The address to offer a subscription to; <see langword="null"/> opens the page as it is.
/// </param>
public sealed record PodcastsRef(string? Link = null) : NavRef;
public sealed record PodcastRef(long Id) : NavRef;

/// <summary>
/// The search of podcasts.
/// </summary>
/// <param name="Channels">
/// Whether channels of YouTube are looked for.
/// </param>
public sealed record PodcastSearchRef(bool Channels = false) : NavRef;

public sealed partial class PodcastViewModel(PodcastStore store, PodcastRefresh refresh, PodcastDownloads downloads,
    PodcastSearchClient search, PodcastConsent consent, TimeProvider time, ILogger<PodcastViewModel> logger,
    INavigator? navigation = null, IPodcastPlayback? player = null, IStorageAccess? access = null, IPublishFileSystem? files = null,
    VideoPodcasts? videos = null) : ObservableObject
{
    internal PodcastConsent Consent => consent;
    internal TimeProvider Time => time;
    internal PodcastStore Store => store;
    internal PodcastDownloads Downloads => downloads;
    internal List<Podcast> Shows { get; private set; } = [];
    internal List<Episode> Episodes { get; private set; } = [];
    internal IReadOnlyList<PodcastHit> Results { get; private set; } = [];
    internal bool SearchPage { get; set; }
    internal long? Show { get; set; }
    internal string Message { get; private set; } = "";
    private int _actions;
    private bool _refreshing;

    // The visit whose refresh reads the lists of channels now.
    private CancellationTokenSource? _reading;
    private Dictionary<Uri, Uri> _moved = [];
    internal bool Busy => _actions > 0 || _refreshing;
    internal event Action<Episode>? EpisodeChanged;
    internal bool SearchingAllowed => consent.Main.Enabled && (SearchChannels ? AreVideosAllowed : consent.Search.Enabled);

    /// <summary>
    /// Whether the search looks for channels of YouTube.
    /// </summary>
    internal bool SearchChannels { get; private set; }

    /// <summary>
    /// Whether YouTube may be asked.
    /// </summary>
    internal bool AreVideosAllowed => videos is not null && consent.AreVideosAllowed;

    /// <summary>
    /// Whether the last action needs YouTube, which is switched off.
    /// </summary>
    internal bool NeedsYouTube { get; private set; }

    /// <summary>
    /// The podcast whose page is open.
    /// </summary>
    internal Podcast? Current => Show is { } id ? Shows.FirstOrDefault(show => show.Id == id) : null;

    /// <summary>
    /// Whether older videos of the open channel can be loaded.
    /// </summary>
    internal bool HasOlder => AreVideosAllowed && Current is { IsVideos: true } show && videos!.HasOlder(show);

    /// <summary>
    /// Whether older videos are loading.
    /// </summary>
    internal bool IsLoadingOlder { get; private set; }

    /// <summary>
    /// Why the last loading of older videos failed; empty when it did not.
    /// </summary>
    internal string OlderMessage { get; private set; } = "";

    /// <summary>
    /// The loading of older videos has begun or ended; the episodes that were there stay.
    /// </summary>
    internal event Action? OlderChanged;

    // The page opened marks everything as seen, while its rows still show what was new.
    private long? _lookedBefore;
    private bool _isReading;
    private bool _isStale;
    internal static string Offline => Strings.Podcasts_Offline;
    internal static string Unavailable => Strings.Podcasts_Unavailable;
    private CancellationTokenSource? _lifetime;

    internal void Open(NavRef page) => navigation?.Open(page);

    internal async Task EnterAsync()
    {
        _lifetime = new CancellationTokenSource();
        consent.Main.Changed += ConsentChanged;
        consent.Search.Changed += ConsentChanged;
        consent.SourceToggled += SourceToggled;
        if (!SearchPage)
        {
            downloads.Changed += DownloadChanged;
            store.ProgressChanged += ProgressChanged;
        }
        RefreshedFeeds? feeds = null;
        await RunAsync(async token =>
        {
            await Task.WhenAll(consent.Main.Ready, consent.Search.Ready).WaitAsync(token);
            await ReadAsync(token);
            if (consent.Main.Enabled && !SearchPage && Show is null)
                feeds = await RefreshFeedsAsync(false, token);
            // A channel from a file or a backup has only what its feed tells: the rest is read when it is opened first.
            if (AreVideosAllowed && Current is { IsVideos: true } show && !Episodes.Any(item => item.PodcastId == show.Id && item.Duration > 0))
                await videos!.CompleteAsync(show, token);
        }, Offline, refreshing: true);
        await ReadListsAsync(feeds);
    }

    private async Task<RefreshedFeeds> RefreshFeedsAsync(bool force, CancellationToken token)
    {
        var feeds = await refresh.RefreshFeedsAsync(force, token);
        if (!feeds.IsComplete)
            Message = Offline;
        return feeds;
    }

    // The lists of channels can take minutes. The page is not busy meanwhile, and the podcasts can be refreshed again.
    private async Task ReadListsAsync(RefreshedFeeds? feeds)
    {
        if (feeds is not { Lists.Count: > 0 } || _lifetime is not { } life || _reading == life)
            return;
        _reading = life;
        try
        {
            var isComplete = await refresh.ReadListsAsync(feeds with { IsComplete = true }, life.Token);
            await ReadAsync(life.Token);
            if (isComplete || _lifetime != life)
                return;
            Message = Offline;
            OnPropertyChanged("");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation($"The lists of the channels could not be read ({ex.GetType().Name}).");
        }
        finally
        {
            if (_reading == life)
                _reading = null;
        }
    }

    internal void Leave()
    {
        consent.Main.Changed -= ConsentChanged;
        consent.Search.Changed -= ConsentChanged;
        consent.SourceToggled -= SourceToggled;
        downloads.Changed -= DownloadChanged;
        store.ProgressChanged -= ProgressChanged;
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        Results = [];
        Message = "";
        NeedsYouTube = false;
        OlderMessage = "";
        IsLoadingOlder = false;
        _lookedBefore = null;
        _actions = 0;
        _refreshing = false;
    }

    private void SourceToggled(object? sender, ServiceToggledEventArgs args) => ConsentChanged(sender, args);

    private void ConsentChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(() =>
    {
        if (_lifetime is null)
            return;
        if (!SearchingAllowed)
        {
            Results = [];
            Message = "";
        }
        if (AreVideosAllowed)
            NeedsYouTube = false;
        OnPropertyChanged("");
        if (sender == consent.Main && consent.Main.Enabled && !SearchPage)
            _ = RefreshAsync(false);
    });

    private void ProgressChanged(Episode change) => Dispatcher.UIThread.Post(() =>
    {
        if (_lifetime is null)
            return;
        var index = Episodes.FindIndex(item => item.Id == change.Id);
        if (index < 0)
            return;
        var updated = Episodes[index] with { Position = change.Position, Played = change.Played, Duration = change.Duration };
        Episodes[index] = updated;
        EpisodeChanged?.Invoke(updated);
    });

    private void DownloadChanged() => Dispatcher.UIThread.Post(async () =>
    {
        // Several episodes put in the queue at once need one reading.
        _isStale = true;
        if (_isReading)
            return;
        _isReading = true;
        try
        {
            while (_isStale && _lifetime is { } life)
            {
                _isStale = false;
                await ReadAsync(life.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogInformation("Cannot update episode rows ({Type}).", ex.GetType().Name); }
        finally { _isReading = false; }
    });

    private async Task ReadAsync(CancellationToken token)
    {
        Shows = await store.ShowsAsync(token);
        if (SearchPage)
            _moved = await store.MovedAsync(token);
        if (!SearchPage)
            Episodes = await store.EpisodesAsync(token);
        if (Current is { IsVideos: true } show)
        {
            _lookedBefore ??= show.LookedAt;
            if (show.Fresh > 0)
                await store.LookedAsync(show.Id);
        }
        OnPropertyChanged("");
    }

    /// <summary>
    /// Whether the video has appeared since the owner last looked.
    /// </summary>
    /// <param name="item">
    /// The episode.
    /// </param>
    /// <returns>
    /// <see langword="true"/> on the page of its channel only.
    /// </returns>
    internal bool IsFresh(Episode item) => item is { IsNew: true, Arrived: { } arrived } && arrived > _lookedBefore;

    internal async Task RunAsync(Func<CancellationToken, Task> action, string error, bool finding = false,
        bool refreshing = false, bool link = false)
    {
        if (_lifetime is not { } life || refreshing && _refreshing)
            return;
        var token = life.Token;
        if (refreshing)
            _refreshing = true;
        else
            _actions++;
        Message = "";
        NeedsYouTube = false;
        OnPropertyChanged("");
        try
        {
            await action(token);
            if (!token.IsCancellationRequested)
                await ReadAsync(token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation("Podcast action failed ({Type}).", ex.GetType().Name);
            if (token.IsCancellationRequested || finding && !SearchingAllowed)
                return;
            if (ex is OutboundServiceDisabledException && consent.Main.Enabled && !consent.AreVideosAllowed)
            {
                NeedsYouTube = true;
                return;
            }
            Message = ex switch
            {
                VideoException when finding => Strings.Podcasts_ChannelsUnavailable,
                VideoException { Reason: var reason } => VideoTexts.ChannelFailure(reason),
                _ => finding && ex is InvalidDataException or JsonException ? SearchChannels ? Strings.Podcasts_ChannelsUnavailable : Unavailable
                    : link && ex is InvalidDataException or XmlException ? Strings.Podcasts_NoFeed : error,
            };
        }
        finally
        {
            if (_lifetime == life)
            {
                if (refreshing)
                    _refreshing = false;
                else
                    _actions--;
                OnPropertyChanged("");
            }
        }
    }

    internal async Task RefreshAsync(bool force)
    {
        RefreshedFeeds? feeds = null;
        await RunAsync(async token => feeds = await RefreshFeedsAsync(force, token), Offline, refreshing: true);
        await ReadListsAsync(feeds);
    }

    internal Task FindAsync(string text)
    {
        if (Busy || !SearchingAllowed || string.IsNullOrWhiteSpace(text))
            return Task.CompletedTask;
        Results = [];
        var channels = SearchChannels;
        return RunAsync(async token =>
        {
            var rows = channels ? await videos!.FindAsync(text, token) : await search.FindAsync(text, token);
            if (token.IsCancellationRequested || !SearchingAllowed || channels != SearchChannels)
                return;
            Results = rows;
            if (rows.Count == 0)
                Message = Strings.Podcasts_NothingFound;
        }, Strings.Podcasts_FindFailed, finding: true);
    }

    /// <summary>
    /// Chooses what the search looks for.
    /// </summary>
    /// <param name="channels">
    /// Whether it is channels of YouTube.
    /// </param>
    internal void SearchFor(bool channels)
    {
        SearchChannels = channels;
        Results = [];
        Message = "";
        NeedsYouTube = false;
        OnPropertyChanged("");
    }

    /// <summary>
    /// Loads the next older videos of the open channel.
    /// </summary>
    /// <returns>
    /// The loading.
    /// </returns>
    internal async Task OlderAsync()
    {
        if (_lifetime is not { } life || IsLoadingOlder || !HasOlder || Current is not { } show)
            return;
        IsLoadingOlder = true;
        OlderMessage = "";
        OlderChanged?.Invoke();
        try
        {
            await videos!.OlderAsync(show, life.Token);
            Episodes = await store.EpisodesAsync(life.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation($"Older videos could not be loaded ({ex.GetType().Name}).");
            if (_lifetime == life)
                OlderMessage = ex is VideoException { Reason: var reason } ? VideoTexts.ChannelFailure(reason) : Strings.Podcasts_OlderFailed;
        }
        finally
        {
            if (_lifetime == life)
            {
                IsLoadingOlder = false;
                OlderChanged?.Invoke();
            }
        }
    }

    // A feed that has moved is saved under its new address, while the search still gives the old one.
    internal bool IsSubscribed(PodcastHit hit) =>
        Shows.Any(show => show.Feed == hit.Feed || _moved.TryGetValue(hit.Feed, out var moved) && show.Feed == moved);

    internal Task SubscribeAsync(string link) => RunAsync(token => refresh.SubscribeAsync(link, token),
        Strings.Podcasts_AddFailed, link: true);

    internal Task ImportAsync(IReadOnlyList<Subscription> list) => RunAsync(async token =>
    {
        // Once confirmed, the import belongs to the owner even after the page closes.
        var result = await refresh.ImportAsync(list);
        if (token.IsCancellationRequested)
            return;
        var added = result.LeftOut.Count == list.Count ? "" : result.IsComplete ? Strings.Podcasts_Imported : Strings.Podcasts_ImportedPartly;
        var names = string.Join(", ", result.LeftOut);
        NeedsYouTube = result.LeftOut.Count > 0 && !AreVideosAllowed;
        var leftOut = result.LeftOut.Count == 0 ? "" : Loc.Format(NeedsYouTube ? Strings.Podcasts_ImportNeedsYouTube : Strings.Podcasts_ImportNotFound, names);
        Message = string.Join('\n', new[] { added, leftOut }.Where(text => text.Length > 0));
    }, Strings.Podcasts_ImportFailed);

    internal Task ResetAsync(Episode item) => RunAsync(async _ =>
    {
        if (player is not null)
            await player.ResetEpisode(item.Id);
        await store.ProgressAsync(item, 0, false, reset: true);
    }, Strings.Podcasts_ResetFailed);

    internal Task ExportAsync() => RunAsync(async token =>
    {
        if (files is null || access is not { HasCollectionAccess: true })
        {
            Message = Strings.Podcasts_NeedAccess;
            return;
        }
        // An empty list would replace the one saved before.
        if (Shows.Count == 0)
        {
            Message = Strings.Podcasts_EmptySubscriptions;
            return;
        }
        var path = Path.Combine(access.CollectionRoot, "Playlists", "podcasts.opml");
        var list = Shows.Select(s => new Subscription(s.Title, s.Feed)).ToList();
        await Task.Run(() => Opml.Save(files, path, list), token);
        Message = Strings.Podcasts_Exported;
    }, Strings.Podcasts_ExportFailed);

    internal Task PlayAsync(Episode item, PodcastSegment segment) => RunAsync(_ =>
        item is { Video: not null, Downloaded: false } && consent.Main.Enabled && !AreVideosAllowed ? throw new OutboundServiceDisabledException()
            : player?.StartEpisode(item.Id, segment) ?? Task.CompletedTask, Strings.Podcasts_PlayFailed);

    internal Task DownloadAsync(params IReadOnlyList<Episode> items) => RunAsync(async _ =>
    {
        if (!await downloads.EnqueueAsync(items))
            Message = Strings.Podcasts_DownloadRetry;
    }, Strings.Podcasts_DownloadFailed);
}
