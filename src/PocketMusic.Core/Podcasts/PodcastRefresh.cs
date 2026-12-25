using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Xml;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Podcasts;

/// <summary>
/// What an import of subscriptions has done.
/// </summary>
/// <param name="IsComplete">
/// Whether every feed that was added has answered.
/// </param>
/// <param name="LeftOut">
/// The names of the channels that were not added: only YouTube tells their feeds, and it is switched off or has not found them.
/// </param>
public sealed record ImportResult(bool IsComplete, IReadOnlyList<string> LeftOut);

/// <summary>
/// A refresh that has read the feeds.
/// </summary>
/// <param name="IsComplete">
/// Whether every feed has answered.
/// </param>
/// <param name="Lists">
/// Reads the lists of the channels of YouTube whose feeds do not tell everything.
/// </param>
public sealed record RefreshedFeeds(bool IsComplete, IReadOnlyList<(Podcast Show, Func<CancellationToken, Task> Read)> Lists);

public sealed class PodcastRefresh(PodcastStore store, HttpClient client, ExternalServices services, TimeProvider time,
    PodcastDownloads downloads, ILogger<PodcastRefresh> logger, VideoPodcasts? videos = null)
{
    private readonly PodcastCovers _covers = new(store, client, logger);
    private readonly SemaphoreSlim _slots = new(4);
    private readonly SemaphoreSlim _pass = new(1);
    private readonly SemaphoreSlim _lists = new(1);

    // The system stops a job after about ten minutes.
    private static readonly TimeSpan AskedPortion = TimeSpan.FromMinutes(8);

    private static readonly TimeSpan From = TimeSpan.FromHours(2);
    private static readonly TimeSpan To = TimeSpan.FromHours(5);

    private static bool IsNight(TimeSpan now) => now >= From && now < To;

    /// <summary>
    /// The wait until the podcasts may be refreshed at night.
    /// </summary>
    /// <param name="now">
    /// The local time.
    /// </param>
    /// <param name="completed">
    /// Whether the refresh of this night is over.
    /// </param>
    /// <returns>
    /// The wait; zero while the night lasts.
    /// </returns>
    public static TimeSpan UntilNight(DateTime now, bool completed) => IsNight(now.TimeOfDay) && !completed ? TimeSpan.Zero
        : (now.TimeOfDay < From ? now.Date : now.Date.AddDays(1)) + From - now;

    public async Task SubscribeAsync(string link, CancellationToken token = default)
    {
        if (VideoLink.Parse(link) is { } video)
        {
            await (videos ?? throw new OutboundServiceDisabledException()).SubscribeAsync(video, token).ConfigureAwait(false);
            return;
        }
        // Another page of YouTube names no channel, and nobody asks it for a feed of the ordinary kind.
        var address = PodcastHttp.Address(link.Trim()) is { } feed && !YouTubeFeed.IsHost(feed) ? feed : throw new InvalidDataException();
        var old = (await store.ShowsAsync(token).ConfigureAwait(false)).FirstOrDefault(s => s.Feed == address);
        await LoadAsync(old, address, null, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds the subscriptions of a file.
    /// </summary>
    /// <param name="subscriptions">
    /// The subscriptions.
    /// </param>
    /// <returns>
    /// What was added.
    /// </returns>
    public async Task<ImportResult> ImportAsync(IReadOnlyList<Subscription> subscriptions)
    {
        var grant = services.Podcasts.Start(OutboundOperation.PodcastFeed) ?? throw new OutboundServiceDisabledException();
        var feeds = subscriptions.Where(row => !YouTubeFeed.IsHost(row.Feed) || YouTubeFeed.Is(row.Feed)).ToList();
        await store.ImportAsync(feeds).ConfigureAwait(false);
        var urls = feeds.Select(s => s.Feed).ToHashSet();
        var refreshed = await RefreshFeedsAsync(true, null, grant.OwnerCancellation, urls).ConfigureAwait(false);
        var isComplete = await ReadListsAsync(refreshed, grant.OwnerCancellation).ConfigureAwait(false);

        // The other pages of YouTube are no feeds: the channel is looked up as when the owner adds its address.
        var leftOut = new List<string>();
        foreach (var page in subscriptions.Except(feeds))
        {
            var isAdded = false;
            try
            {
                if (videos is { IsAllowed: true } && VideoLink.Parse(page.Feed.AbsoluteUri) is { } link)
                {
                    await videos.SubscribeAsync(link, grant.OwnerCancellation).ConfigureAwait(false);
                    isAdded = true;
                }
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                grant.OwnerCancellation.ThrowIfCancellationRequested();
                logger.LogInformation($"A channel of a file was not added ({ex.GetType().Name}).");
            }
            if (!isAdded)
                leftOut.Add(page.Title == page.Feed.IdnHost ? page.Feed.AbsoluteUri : page.Title);
        }
        return new(isComplete, leftOut);
    }

    private static bool IsExpected(Exception ex) => ex is HttpRequestException or IOException or InvalidDataException or XmlException
        or OperationCanceledException or InvalidOperationException or PlaybackDeferredException or UriFormatException or SqliteException or VideoException;

    public async Task<bool> RefreshAsync(bool force, CancellationToken token = default) =>
        await ReadListsAsync(await RefreshFeedsAsync(force, token).ConfigureAwait(false), token).ConfigureAwait(false);

    /// <summary>
    /// Reads the feeds of the subscriptions, which takes seconds.
    /// </summary>
    /// <param name="force">
    /// Whether the owner asks: nothing waits for its time then.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The refresh, with the lists that are still to be read.
    /// </returns>
    public Task<RefreshedFeeds> RefreshFeedsAsync(bool force, CancellationToken token = default) => RefreshFeedsAsync(force, null, token);

    /// <summary>
    /// Reads the lists after the feeds, one channel after another. It can take minutes, and the next refresh of the feeds does not wait for it.
    /// </summary>
    /// <param name="refreshed">
    /// The refresh of the feeds.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// Whether the feeds and the lists have all been read.
    /// </returns>
    public async Task<bool> ReadListsAsync(RefreshedFeeds refreshed, CancellationToken token = default)
    {
        var isComplete = refreshed.IsComplete;
        if (refreshed.Lists.Count == 0)
            return isComplete;
        await _lists.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (var (show, read) in refreshed.Lists)
                if (videos is { IsAllowed: true })
                    isComplete &= await TryAsync(() => AttemptAsync(show, () => read(token), token), token).ConfigureAwait(false);
            return isComplete;
        }
        finally { _lists.Release(); }
    }

    private async Task<bool> TryAsync(Func<Task> update, CancellationToken token)
    {
        try
        {
            await update().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            token.ThrowIfCancellationRequested();
            logger.LogInformation("Podcast refresh failed ({Type}).", ex.GetType().Name);
            return false;
        }
    }

    private async Task<RefreshedFeeds> RefreshFeedsAsync(bool force, Func<bool>? night, CancellationToken token, HashSet<Uri>? urls = null,
        long? since = null)
    {
        var lists = new ConcurrentQueue<(Podcast Show, Func<CancellationToken, Task> Read)>();
        await _pass.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await downloads.ClearAsync(expired: true).ConfigureAwait(false);
            if (!services.Podcasts.Enabled || night?.Invoke() == false)
                return new(false, []);
            var shows = await store.ShowsAsync(token).ConfigureAwait(false);
            var results = await Task.WhenAll(shows.Where(s => urls is null || urls.Contains(s.Feed))
                .Where(s => since is null || s.LastFailed || s.Refreshed < since)
                .Where(s => force || s.LastFailed || s.Refreshed == 0 || store.Now - s.Refreshed > 3600000).Select(show =>
                    TryAsync(() => UpdateAsync(show), token))).ConfigureAwait(false);
            return new(results.All(ok => ok), [.. lists]);
        }
        finally { _pass.Release(); }

        async Task UpdateAsync(Podcast show)
        {
            if (!show.IsVideos)
                await LoadAsync(show, show.Feed, night, token).ConfigureAwait(false);
            // Switched off, YouTube is not asked: that says nothing about the channel, and what is saved stays as it is.
            else if (videos is { IsAllowed: true })
                await AttemptAsync(show, async () =>
                {
                    await _slots.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (await videos.RefreshAsync(show, force, night, token).ConfigureAwait(false) is { } read)
                            lists.Enqueue((show, read));
                    }
                    finally { _slots.Release(); }
                }, token).ConfigureAwait(false);
        }
    }

    private async Task AttemptAsync(Podcast show, Func<Task> update, CancellationToken token)
    {
        try
        {
            await update().ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && videos!.IsAllowed &&
            ex is HttpRequestException or IOException or XmlException or InvalidDataException or VideoException or OperationCanceledException)
        {
            await store.AttemptAsync(show.Id, false, ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone }
                or VideoException { Reason: VideoFailure.Gone }).ConfigureAwait(false);
            throw;
        }
    }

    private async Task LoadAsync(Podcast? old, Uri address, Func<bool>? night, CancellationToken token)
    {
        await _slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var intent = services.PodcastRequest(OutboundOperation.PodcastFeed, address, night);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20), time);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token, intent.OwnerCancellation,
                intent.AdditionalGrant?.OwnerCancellation ?? default);
            using var request = PodcastHttp.Request(intent);
            if (EntityTagHeaderValue.TryParse(old?.ETag, out var etag))
                request.Headers.IfNoneMatch.Add(etag);
            if (DateTimeOffset.TryParse(old?.Modified, out var modified))
                request.Headers.IfModifiedSince = modified;
            PodcastFeed? parsed = null;
            request.Options.Set(OutboundHttpClientFactory.ReadBody, async (answer, cancellation) =>
            {
                var bytes = await PodcastHttp.BytesAsync(answer.Content, FeedParser.Limit, cancellation).ConfigureAwait(false);
                parsed = FeedParser.Parse(bytes, cancellation);
            });
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && old is not null)
            {
                await store.AttemptAsync(old.Id, true).ConfigureAwait(false);
                if (PodcastHttp.Address(old.Image) is { } previous && _covers.IsNeeded(old, old.Id, previous))
                    await _covers.LoadAsync(old.Id, previous, intent.ForPodcastCover(previous), stop.Token).ConfigureAwait(false);
                return;
            }
            response.EnsureSuccessStatusCode();
            var feed = parsed ?? throw new InvalidDataException();
            var url = request.Options.TryGetValue(OutboundHttpClientFactory.PermanentFeed, out var permanent) ? permanent : address;
            var show = await store.SaveAsync(old, address, url, feed, response.Headers.ETag?.ToString(),
                response.Content.Headers.LastModified?.ToString("R"), stop.Token).ConfigureAwait(false);
            if (feed.Image is { } image && _covers.IsNeeded(old, show, image))
                await _covers.LoadAsync(show, image, intent.ForPodcastCover(image), stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (old is not null && !token.IsCancellationRequested && services.Podcasts.Enabled &&
            ex is HttpRequestException or IOException or XmlException or InvalidDataException or OperationCanceledException)
        {
            await store.AttemptAsync(old.Id, false, ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
                .ConfigureAwait(false);
            throw;
        }
        finally { _slots.Release(); }
    }

    /// <summary>
    /// Refreshes the podcasts and downloads their new episodes at night, as long as the conditions hold.
    /// </summary>
    /// <param name="playing">
    /// The player: no request is made while it plays.
    /// </param>
    /// <param name="conditions">
    /// Reads the power and the network.
    /// </param>
    /// <param name="token">
    /// Stops the pass.
    /// </param>
    /// <returns>
    /// Whether the pass met the end of its conditions and has to go on this night. The owner who asks for it and a night that is over leave nothing.
    /// </returns>
    public async Task<bool> NightAsync(IPlayingTracks playing, Func<bool> conditions, CancellationToken token)
    {
        bool Allowed() => services.Podcasts.Enabled && services.PodcastNightRefresh.Enabled;
        // The changes of the player are told from other flows.
        var asked = OwnerRun.IsAsked;
        bool IsOpen() => Allowed() && (asked || IsNight(time.GetLocalNow().TimeOfDay));
        // Whoever reads the end of the conditions gives its feed or episode up: the pass is not over, even when they come back at once.
        var isCut = false;
        bool CanRun()
        {
            if (IsOpen() && conditions() && !playing.IsPlaying)
                return true;
            Volatile.Write(ref isCut, true);
            return false;
        }
        bool GoesOn() => Volatile.Read(ref isCut) && !asked && IsOpen();
        if (!CanRun())
            return GoesOn();
        var left = asked ? AskedPortion : To - time.GetLocalNow().TimeOfDay;
        if (left <= TimeSpan.Zero)
            return false;
        using var end = new CancellationTokenSource(left, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, end.Token);
        void Changed(object? sender, EventArgs args)
        {
            if (!CanRun())
                stop.Cancel();
        }
        playing.Changed += Changed;
        try
        {
            using var scope = OutboundIntent.BeginAutomatic(new AutomaticWork(Allowed, CanRun));
            // A night that was interrupted goes on with the feeds it has not come to. The owner who asks now gets all of them.
            var since = asked ? (long?)null : new DateTimeOffset(time.GetLocalNow().Date + From, time.GetLocalNow().Offset).ToUnixTimeMilliseconds();
            await RefreshFeedsAsync(true, CanRun, stop.Token, since: since).ConfigureAwait(false);
            if (CanRun())
                await downloads.RunNightAsync(DateOnly.FromDateTime(time.GetLocalNow().Date).DayNumber, CanRun, stop.Token)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { playing.Changed -= Changed; }
        return GoesOn();
    }
}
