using System.Text.Json;
using System.Xml;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Podcasts;

public sealed record PodcastsRef : NavRef;
public sealed record PodcastRef(long Id) : NavRef;
public sealed record PodcastSearchRef : NavRef;

public sealed partial class PodcastViewModel(PodcastStore store, PodcastRefresh refresh, PodcastDownloads downloads,
    PodcastSearchClient search, PodcastConsent consent, TimeProvider time, ILogger<PodcastViewModel> logger,
    INavigator? navigation = null, IPodcastPlayback? player = null, IStorageAccess? access = null, IPublishFileSystem? files = null) : ObservableObject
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
    private Dictionary<Uri, Uri> _moved = [];
    internal bool Busy => _actions > 0 || _refreshing;
    internal event Action<Episode>? EpisodeChanged;
    internal bool SearchingAllowed => consent.Main.Enabled && consent.Search.Enabled;
    internal static string Offline => Strings.Podcasts_Offline;
    internal static string Unavailable => Strings.Podcasts_Unavailable;
    private CancellationTokenSource? _lifetime;

    internal void Open(NavRef page) => navigation?.Open(page);

    internal async Task EnterAsync()
    {
        _lifetime = new CancellationTokenSource();
        consent.Main.Changed += ConsentChanged;
        consent.Search.Changed += ConsentChanged;
        if (!SearchPage)
        {
            downloads.Changed += DownloadChanged;
            store.ProgressChanged += ProgressChanged;
        }
        await RunAsync(async token =>
        {
            await Task.WhenAll(consent.Main.Ready, consent.Search.Ready).WaitAsync(token);
            await ReadAsync(token);
            if (consent.Main.Enabled && !SearchPage && Show is null && !await refresh.RefreshAsync(false, token))
                Message = Offline;
        }, Offline, refreshing: true);
    }

    internal void Leave()
    {
        consent.Main.Changed -= ConsentChanged;
        consent.Search.Changed -= ConsentChanged;
        downloads.Changed -= DownloadChanged;
        store.ProgressChanged -= ProgressChanged;
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        Results = [];
        Message = "";
        _actions = 0;
        _refreshing = false;
    }

    private void ConsentChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(() =>
    {
        if (_lifetime is null)
            return;
        if (!SearchingAllowed)
        {
            Results = [];
            Message = "";
        }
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
        if (_lifetime is not { } life)
            return;
        try { await ReadAsync(life.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogInformation("Cannot update episode rows ({Type}).", ex.GetType().Name); }
    });

    private async Task ReadAsync(CancellationToken token)
    {
        Shows = await store.ShowsAsync(token);
        if (SearchPage)
            _moved = await store.MovedAsync(token);
        if (!SearchPage)
            Episodes = await store.EpisodesAsync(token);
        OnPropertyChanged("");
    }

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
            Message = finding && ex is InvalidDataException or JsonException ? Unavailable
                : link && ex is InvalidDataException or XmlException ? Strings.Podcasts_NoFeed : error;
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

    internal Task RefreshAsync(bool force) => RunAsync(async token =>
    {
        if (!await refresh.RefreshAsync(force, token))
            Message = Offline;
    }, Offline, refreshing: true);

    internal Task FindAsync(string text)
    {
        if (Busy || !SearchingAllowed || string.IsNullOrWhiteSpace(text))
            return Task.CompletedTask;
        Results = [];
        return RunAsync(async token =>
        {
            var rows = await search.FindAsync(text, token);
            if (token.IsCancellationRequested || !SearchingAllowed)
                return;
            Results = rows;
            if (rows.Count == 0)
                Message = Strings.Podcasts_NothingFound;
        }, Strings.Podcasts_FindFailed, finding: true);
    }

    // A feed that has moved is saved under its new address, while the search still gives the old one.
    internal bool IsSubscribed(PodcastHit hit) =>
        Shows.Any(show => show.Feed == hit.Feed || _moved.TryGetValue(hit.Feed, out var moved) && show.Feed == moved);

    internal Task SubscribeAsync(string link) => RunAsync(token => refresh.SubscribeAsync(link, token),
        Strings.Podcasts_AddFailed, link: true);

    internal Task ImportAsync(IReadOnlyList<Subscription> list) => RunAsync(async token =>
    {
        // Once confirmed, the import belongs to the owner even after the page closes.
        var complete = await refresh.ImportAsync(list);
        if (!token.IsCancellationRequested)
            Message = complete ? Strings.Podcasts_Imported : Strings.Podcasts_ImportedPartly;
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
        player?.StartEpisode(item.Id, segment) ?? Task.CompletedTask, Strings.Podcasts_PlayFailed);

    internal Task DownloadAsync(Episode item) => RunAsync(async _ =>
    {
        if (!await downloads.EnqueueAsync(item))
            Message = Strings.Podcasts_DownloadRetry;
    }, Strings.Podcasts_DownloadFailed);
}
