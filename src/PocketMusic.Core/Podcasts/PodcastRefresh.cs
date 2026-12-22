using System.Net;
using System.Net.Http.Headers;
using System.Xml;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Podcasts;

public sealed class PodcastRefresh(PodcastStore store, HttpClient client, ExternalServices services, TimeProvider time,
    PodcastDownloads downloads, ILogger<PodcastRefresh> logger)
{
    private readonly SemaphoreSlim _slots = new(4);
    private readonly SemaphoreSlim _pass = new(1);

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
        var address = PodcastHttp.Address(link.Trim()) ?? throw new InvalidDataException();
        var old = (await store.ShowsAsync(token).ConfigureAwait(false)).FirstOrDefault(s => s.Feed == address);
        await LoadAsync(old, address, null, token).ConfigureAwait(false);
    }

    public async Task<bool> ImportAsync(IReadOnlyList<Subscription> subscriptions)
    {
        var grant = services.Podcasts.Start(OutboundOperation.PodcastFeed) ?? throw new OutboundServiceDisabledException();
        await store.ImportAsync(subscriptions).ConfigureAwait(false);
        var urls = subscriptions.Select(s => s.Feed).ToHashSet();
        return await RefreshAsync(true, null, grant.OwnerCancellation, urls).ConfigureAwait(false);
    }

    public Task<bool> RefreshAsync(bool force, CancellationToken token = default) => RefreshAsync(force, null, token);

    private async Task<bool> RefreshAsync(bool force, Func<bool>? night, CancellationToken token, HashSet<Uri>? urls = null,
        long? since = null)
    {
        await _pass.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await downloads.ClearAsync(expired: true).ConfigureAwait(false);
            if (!services.Podcasts.Enabled || night?.Invoke() == false)
                return false;
            var shows = await store.ShowsAsync(token).ConfigureAwait(false);
            var results = await Task.WhenAll(shows.Where(s => urls is null || urls.Contains(s.Feed))
                .Where(s => since is null || s.LastFailed || s.Refreshed < since)
                .Where(s => force || s.LastFailed || s.Refreshed == 0 || store.Now - s.Refreshed > 3600000).Select(UpdateAsync))
                .ConfigureAwait(false);
            return results.All(ok => ok);
        }
        finally { _pass.Release(); }

        async Task<bool> UpdateAsync(Podcast show)
        {
            try
            {
                await LoadAsync(show, show.Feed, night, token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or XmlException
                or OperationCanceledException or InvalidOperationException or PlaybackDeferredException or UriFormatException or SqliteException)
            {
                token.ThrowIfCancellationRequested();
                logger.LogInformation("Podcast refresh failed ({Type}).", ex.GetType().Name);
                return false;
            }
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
                if (PodcastHttp.Address(old.Image) is { } previous && NeedsCover(old, old.Id, previous))
                    await CoverAsync(old.Id, previous, intent.ForPodcastCover(previous), stop.Token).ConfigureAwait(false);
                return;
            }
            response.EnsureSuccessStatusCode();
            var feed = parsed ?? throw new InvalidDataException();
            var url = request.Options.TryGetValue(OutboundHttpClientFactory.PermanentFeed, out var permanent) ? permanent : address;
            var show = await store.SaveAsync(old, address, url, feed, response.Headers.ETag?.ToString(),
                response.Content.Headers.LastModified?.ToString("R"), stop.Token).ConfigureAwait(false);
            if (feed.Image is { } image && NeedsCover(old, show, image))
                await CoverAsync(show, image, intent.ForPodcastCover(image), stop.Token).ConfigureAwait(false);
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

    private bool NeedsCover(Podcast? old, long show, Uri image) =>
        old?.LoadedImage != image.AbsoluteUri || !File.Exists(store.Cover(show));

    private async Task CoverAsync(long id, Uri image, OutboundIntent cover, CancellationToken token)
    {
        try
        {
            using var request = PodcastHttp.Request(cover);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return;
            var bytes = await PodcastHttp.BytesAsync(response.Content, 4 * 1024 * 1024, token).ConfigureAwait(false);
            // The sign-in page of a public network, an error of the server and a damaged picture can come with success and the type of a picture
            // too: kept as the cover, they would never be asked again.
            if (CoverImageFacts.Read(bytes, 1, requireSquare: false) is null)
                return;
            var path = store.Cover(id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(temp, bytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, true);
                await store.CoverLoadedAsync(id, image).ConfigureAwait(false);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation("Podcast artwork unavailable ({Type}).", ex.GetType().Name);
        }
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
            await RefreshAsync(true, CanRun, stop.Token, since: since).ConfigureAwait(false);
            if (CanRun())
                await downloads.RunNightAsync(DateOnly.FromDateTime(time.GetLocalNow().Date).DayNumber, CanRun, stop.Token)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { playing.Changed -= Changed; }
        return GoesOn();
    }
}
