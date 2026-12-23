using System.Collections.Concurrent;
using System.Net;
using System.Xml;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Podcasts;

/// <summary>
/// Channels and playlists of YouTube as podcasts. New videos are looked for in the public feed, one small request without an account; the lists
/// of the channel are read for the older ones, page by page as the owner scrolls. Shorts are left out, and a stream becomes an episode when it
/// is over.
/// </summary>
public sealed class VideoPodcasts(PodcastStore store, HttpClient client, OutboundHttpClientFactory outbound, ExternalServices services,
    IExtractorRuntime runtime, IAppDirectories directories, YouTubeVideoChannels channels, TimeProvider time, ILogger<VideoPodcasts> logger)
{
    private const int PageSize = 30;

    // The pages of one reading that looks for the videos between the newest ones and the ones that were here before. The next one goes on.
    private static readonly int[] GapSizes = [60, 120, 240, 480, 480];

    // A page of older videos may hold nothing but ones that cannot be listened to.
    private static readonly int[] OlderSizes = [PageSize, 60, 120];

    // How far a stream that waits is looked for when others have been published since.
    private const int StreamsSize = 150;

    // A page begins with some that are here already: it goes on where they end.
    private const int Overlap = 5;

    // A playlist may grow anywhere, and its feed shows only its beginning: it is read whole, so much at a time. YouTube lets nobody add more.
    private const int PlaylistSize = 1000;
    private const int PlaylistLimit = 5000;

    private static readonly TimeSpan FeedPatience = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ListPatience = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PlaylistPatience = TimeSpan.FromSeconds(90);

    // So long a stream that runs or is announced is not asked about again by itself, and neither is a list that could not be read.
    private static readonly TimeSpan Pause = TimeSpan.FromHours(3);

    private readonly PodcastCovers _covers = new(store, client, logger);
    private readonly YouTubeListing _listing = new(runtime, directories, "podcasts");
    private readonly ConcurrentDictionary<(long Show, bool IsStream), Place> _places = PlacesOf(store);

    // How often a playlist that shows nothing new at its beginning is read whole.
    private static readonly TimeSpan PlaylistPause = TimeSpan.FromHours(6);

    // Where the end of the newest run of videos stands in a list. It spares requests only: a page finds its place by the videos it holds.
    private sealed class Place
    {
        /// <summary>
        /// The run the shift belongs to.
        /// </summary>
        internal int Run { get; set; }

        /// <summary>
        /// How much further than its number of videos the run reaches: some cannot be listened to, and others have been deleted.
        /// </summary>
        internal int Shift { get; set; }

        /// <summary>
        /// Whether the videos have been read to the end of the list.
        /// </summary>
        internal bool HasEnded { get; set; }
    }

    private static ConcurrentDictionary<(long, bool), Place> PlacesOf(PodcastStore store)
    {
        var places = new ConcurrentDictionary<(long, bool), Place>();
        store.Removed += id =>
        {
            places.TryRemove((id, false), out _);
            places.TryRemove((id, true), out _);
        };
        return places;
    }

    private Place PlaceOf(long show, bool isStream) => _places.GetOrAdd((show, isStream), _ => new Place());

    public bool IsAllowed => services.AreVideosAllowed;

    internal Task SubscribeAsync(VideoLink link, CancellationToken token) => SubscribeAsync(link, page: null, token);

    // page: a subscription saved with the address of a page, which becomes the subscription to its channel.
    private async Task SubscribeAsync(VideoLink link, Podcast? page, CancellationToken token)
    {
        var intent = services.VideoRequest(OutboundOperation.PodcastFeed, interactive: true);
        using var stop = Linked(intent, token);
        if (link.Kind == VideoLinkKind.Video)
        {
            var channel = await channels.FindAsync(link.Value, intent, stop.Token).ConfigureAwait(false) ?? throw new VideoException(VideoFailure.Unclear);
            await outbound.ConfirmAsync(intent, OutboundProvider.YouTubeMusic).ConfigureAwait(false);
            // YouTube makes a «Topic» channel for the releases of an artist: it has no videos of its own.
            link = channel.IsTopic ? throw new VideoException(VideoFailure.NoVideos) : new(VideoLinkKind.Channel, channel.Id);
        }

        var isPlaylist = link.Kind == VideoLinkKind.Playlist && YouTubeFeed.Playlist(link.Feed!) is not null;
        var list = await (isPlaylist ? WholeAsync(link.Feed!, intent, stop.Token)
            : ListAsync(link.Kind == VideoLinkKind.Page ? link.Value : PageOf(link.Feed!), PageSize, intent, stop.Token)).ConfigureAwait(false);
        var feed = isPlaylist ? link.Feed! : YouTubeFeed.IsChannelId(list.ChannelId) ? YouTubeFeed.OfChannel(list.ChannelId!)
            : link.Feed ?? throw new VideoException(VideoFailure.Unclear);
        if (list.Videos.Count == 0 && list.Streams.Count == 0)
            throw new VideoException(VideoFailure.NoVideos);
        var old = (await store.ShowsAsync(stop.Token).ConfigureAwait(false)).FirstOrDefault(show => show.Feed == feed);
        if (old is not null && page is not null)
            await store.RemoveAsync(page.Id).ConfigureAwait(false);
        old ??= page;
        if (link.Kind == VideoLinkKind.Page)
            list = list with { Pages = [.. list.Pages, link.Value] };
        await SaveListAsync(old, feed, list, intent, stop.Token).ConfigureAwait(false);
    }

    // A page of YouTube among the subscriptions, from a file or an earlier version of the app, is looked up as if the owner added it.
    private Task ResolveAsync(Podcast show, CancellationToken token) =>
        SubscribeAsync(VideoLink.Parse(show.Feed.AbsoluteUri) ?? throw new VideoException(VideoFailure.Unclear), show, token);

    /// <summary>
    /// Reads the first page of the lists of a channel that came from a file or a backup: its feed tells neither the picture nor the durations.
    /// </summary>
    /// <param name="show">
    /// The subscription.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The reading.
    /// </returns>
    public async Task CompleteAsync(Podcast show, CancellationToken token)
    {
        if (!YouTubeFeed.Is(show.Feed))
        {
            await ResolveAsync(show, token).ConfigureAwait(false);
            return;
        }
        var intent = services.VideoRequest(OutboundOperation.PodcastFeed, interactive: true);
        using var stop = Linked(intent, token);
        var list = await (show.IsChannel ? ListAsync(PageOf(show.Feed), PageSize, intent, stop.Token) : WholeAsync(show.Feed, intent, stop.Token))
            .ConfigureAwait(false);
        await SaveListAsync(show, show.Feed, list, intent, stop.Token).ConfigureAwait(false);
    }

    // The lists tell the durations and the older videos, the feed the exact dates of the last ones.
    private async Task SaveListAsync(Podcast? old, Uri feed, VideoList list, OutboundIntent intent, CancellationToken token)
    {
        VideoFeed? dates = null;
        try
        {
            dates = await FeedAsync(intent.ForPodcastFeed(feed), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or XmlException or InvalidDataException
            or OperationCanceledException)
        {
            logger.LogInformation($"The feed of a channel did not answer ({ex.GetType().Name}).");
        }

        var known = old is null ? [] : await store.VideosAsync(old.Id, token).ConfigureAwait(false);
        var isPlaylist = YouTubeFeed.Playlist(feed) is not null;
        var name = isPlaylist ? list.Title : list.Author;
        var about = new VideoShow(dates?.Title is { Length: > 0 } title ? title : name, list.Author, list.Description, list.Image);
        if (isPlaylist)
        {
            await SavePlaylistAsync(old, feed, about, list, dates, known, intent, token).ConfigureAwait(false);
            return;
        }
        about = about with { Pages = list.Pages };
        VideoPage[] pages = [Page(list, isStream: false, 1, PageSize, known, dates), Page(list, isStream: true, 1, PageSize, known, dates)];
        var (show, results) = await SaveAsync(old, feed, about, [], pages, intent, token).ConfigureAwait(false);
        foreach (var (page, result) in pages.Zip(results))
            Settle(show, page, result, list.Length(page.IsStream));
    }

    // A playlist has no order the app could rely on: what was not in it at the last reading is new. A stream in it that is not over waits.
    private async Task SavePlaylistAsync(Podcast? old, Uri feed, VideoShow about, VideoList list, VideoFeed? dates, IReadOnlyDictionary<string, KnownVideo> known,
        OutboundIntent intent, CancellationToken token)
    {
        var rows = Rows(list.Videos, dates, known, isPlaylist: true, isStream: false);
        var here = rows.Select(row => row.Id).Concat(known.Keys).ToHashSet(StringComparer.Ordinal);
        about = about with
        {
            // The feed may hold what the list does not show; it is no reason to read the list again at once.
            Waiting = [.. list.Videos.Where(video => video.IsPending).Select(video => video.Id)
                .Union((dates?.Videos ?? []).Where(video => !video.IsShort).Select(video => video.Id)).Where(id => !here.Contains(id))
                .Select(id => new WaitingVideo(id, IsNew: false))],
            WaitsUntil = store.Now + (long)PlaylistPause.TotalMilliseconds,
        };
        await SaveAsync(old, feed, about, rows, [], intent, token).ConfigureAwait(false);
    }

    private VideoPage Page(VideoList list, bool isStream, int first, int count, IReadOnlyDictionary<string, KnownVideo> known, VideoFeed? dates)
    {
        var videos = list.Of(isStream);
        var rows = Rows(videos, dates, known, isPlaylist: false, isStream).ToDictionary(row => row.Id);
        return new(isStream, [.. videos.DistinctBy(video => video.Id).Select(video => new PageItem(video.Id, rows.GetValueOrDefault(video.Id), video.IsPending))],
            IsHead: first == 1, HasEnded: !list.IsCut && list.Length(isStream) < count, Top(known, isStream));
    }

    // The number of the newest run of videos; zero when none is here.
    private static int Top(IReadOnlyDictionary<string, KnownVideo> known, bool isStream) =>
        known.Values.Where(video => video.IsStream == isStream).Max(video => video.Run) ?? 0;

    private static bool HasGap(IReadOnlyDictionary<string, KnownVideo> known, bool isStream) =>
        known.Values.Where(video => video.IsStream == isStream && video.Run is not null).DistinctBy(video => video.Run).Count() > 1;

    private void Settle(long show, VideoPage page, PageResult result, int last)
    {
        if (!result.IsSaved)
            return;
        var place = PlaceOf(show, page.IsStream);
        // After two runs have become one its end is where the older one ended.
        place.Shift = result.Run < page.Top ? 0 : last - result.Count;
        place.Run = result.Run;
        place.HasEnded = page.HasEnded || place.HasEnded && !result.IsRestart && page.Top > 0;
    }

    private async Task<(long Show, IReadOnlyList<PageResult> Pages)> SaveAsync(Podcast? old, Uri feed, VideoShow show, IReadOnlyList<VideoRow> rows,
        IReadOnlyList<VideoPage> pages, OutboundIntent intent, CancellationToken token)
    {
        var saved = await store.SaveVideosAsync(old, feed, show, rows, pages, token).ConfigureAwait(false);
        if ((show.Image ?? PodcastHttp.Address(old?.Image)) is { } image && _covers.IsNeeded(old, saved.Show, image))
            await _covers.LoadAsync(saved.Show, image, intent.ForPodcastCover(image), token).ConfigureAwait(false);
        return saved;
    }

    /// <summary>
    /// Looks for the new videos of a subscription in its feeds. What they do not tell is in the lists, which the extractor reads.
    /// </summary>
    /// <param name="show">
    /// The subscription.
    /// </param>
    /// <param name="force">
    /// Whether the owner asks: nothing waits for its time then.
    /// </param>
    /// <param name="night">
    /// The conditions of the refresh at night, or <see langword="null"/>. The night reads the feeds only and starts no extractor.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// Reads the lists; <see langword="null"/> when it is not their time.
    /// </returns>
    internal async Task<Func<CancellationToken, Task>?> RefreshAsync(Podcast show, bool force, Func<bool>? night, CancellationToken token)
    {
        var mayRead = night is null && (force || show.RetryAt <= store.Now);
        if (!YouTubeFeed.Is(show.Feed))
            return mayRead ? Reading(show, stop => ResolveAsync(show, stop)) : null;

        var intent = services.VideoRequest(OutboundOperation.PodcastFeed, show.Feed, night);
        using var stop = Linked(intent, token);
        var feed = await FeedAsync(intent, stop.Token).ConfigureAwait(false);
        var known = await store.VideosAsync(show.Id, stop.Token).ConfigureAwait(false);
        // What the feed tells of the videos that are here already: a new title, the exact date.
        var rows = feed.Videos.Where(video => known.ContainsKey(video.Id)).Select(video => Row(video, isStream: false)).ToList();
        var unknown = feed.Videos.Where(video => !video.IsShort && !known.ContainsKey(video.Id)).ToList();
        var isFull = feed.Videos.Count >= VideoFeed.Size;
        var about = new VideoShow(feed.Title.Length > 0 ? feed.Title : null, feed.Author.Length > 0 ? feed.Author : null);

        if (!show.IsChannel)
        {
            await SaveAsync(show, show.Feed, about, rows, [], intent, stop.Token).ConfigureAwait(false);
            // A new video of a long playlist may stand anywhere, out of sight of its feed.
            var isDue = known.Count == 0 || unknown.Any(video => show.Waiting.All(waiting => waiting.Id != video.Id)) ||
                (isFull || show.Waiting.Count > 0) && (force || show.WaitsUntil <= store.Now);
            return mayRead && isDue ? Reading(show, token => PlaylistAsync(show, feed, token)) : null;
        }

        IReadOnlyList<FeedVideo> longs = [];
        if (unknown.Count > 0 || isFull && rows.Count == 0)
            // The feed of a channel mixes everything it publishes: the videos have a feed of their own, and a flood of Shorts does not hide them.
            longs = [.. (await LongVideosAsync(show, intent, stop.Token).ConfigureAwait(false)).Where(video => !video.IsShort).DistinctBy(video => video.Id)];
        // What the feed of the channel has and the feed of its videos does not are its streams.
        about = about with
        {
            Waiting = [.. unknown.ExceptBy(longs.Select(video => video.Id), video => video.Id)
                .Select(video => new WaitingVideo(video.Id, IsNew: known.Count > 0 && video.Published > show.NewAfter))],
        };
        VideoPage[] pages = longs.Count == 0 ? []
            : [new(IsStream: false, [.. longs.Select(video => new PageItem(video.Id, Row(video, isStream: false), IsPending: false))], IsHead: true, HasEnded: false,
                Top(known, isStream: false))];
        var (_, results) = await SaveAsync(show, show.Feed, about, rows, pages, intent, stop.Token).ConfigureAwait(false);
        if (results.Any(result => result.HasGap || result.IsRestart))
            PlaceOf(show.Id, isStream: false).HasEnded = false;
        return mayRead ? Reading(show, token => CatchUpAsync(show.Id, feed, force, token)) : null;
    }

    // A list that could not be read is not read again by itself for a while. What was read of it is here, and the next reading goes on from there.
    private Func<CancellationToken, Task> Reading(Podcast show, Func<CancellationToken, Task> read) => async token =>
    {
        try
        {
            await read(token).ConfigureAwait(false);
            await store.RetryAsync(show.Id, 0).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && IsAllowed && ex is not InvalidOperationException)
        {
            await store.RetryAsync(show.Id, store.Now + (long)Pause.TotalMilliseconds).ConfigureAwait(false);
            throw;
        }
    };

    private async Task PlaylistAsync(Podcast show, VideoFeed feed, CancellationToken token)
    {
        var intent = services.VideoRequest(OutboundOperation.PodcastFeed, show.Feed, night: null);
        using var stop = Linked(intent, token);
        var list = await WholeAsync(show.Feed, intent, stop.Token).ConfigureAwait(false);
        var known = await store.VideosAsync(show.Id, stop.Token).ConfigureAwait(false);
        await SavePlaylistAsync(show, show.Feed, new(null, null, list.Description, list.Image), list, feed, known, intent, stop.Token).ConfigureAwait(false);
    }

    // Reads what the feeds of a channel could not tell: the videos between the newest ones and the ones that were here, and its streams.
    private async Task CatchUpAsync(long id, VideoFeed feed, bool force, CancellationToken token)
    {
        if ((await store.ShowsAsync(token).ConfigureAwait(false)).FirstOrDefault(show => show.Id == id) is not { } show)
            return;
        var intent = services.VideoRequest(OutboundOperation.PodcastFeed, show.Feed, night: null);
        using var stop = Linked(intent, token);
        await CloseAsync(show, isStream: false, intent, stop.Token).ConfigureAwait(false);
        if (show.Waiting.Count > 0 && (force || show.WaitsUntil <= store.Now))
            await FinishedStreamsAsync(show, feed, intent, stop.Token).ConfigureAwait(false);
        await CloseAsync(show, isStream: true, intent, stop.Token).ConfigureAwait(false);
    }

    // Only the list of the streams tells which of them are over.
    private async Task FinishedStreamsAsync(Podcast show, VideoFeed feed, OutboundIntent intent, CancellationToken token)
    {
        var pending = feed.Videos.Select(video => video.Id).ToHashSet(StringComparer.Ordinal);
        try
        {
            foreach (var size in (int[])[PageSize, StreamsSize])
            {
                var known = await store.VideosAsync(show.Id, token).ConfigureAwait(false);
                var (list, _) = await PageAsync(show, isStream: true, 1, size, known, feed, intent, token).ConfigureAwait(false);
                pending.UnionWith(list.Streams.Where(video => video.IsPending).Select(video => video.Id));
                if (list.StreamsLength < size || show.Waiting.All(waiting => list.Streams.Any(video => video.Id == waiting.Id)))
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or VideoException)
        {
            // The videos are not lost for it, and the streams go on waiting.
            logger.LogInformation($"The streams of a channel could not be read ({ex.GetType().Name}).");
            pending.UnionWith(show.Waiting.Select(waiting => waiting.Id));
        }
        // One that has gone from the list is not waited for any more.
        await store.WaitAsync(show.Id, [.. show.Waiting.Select(waiting => waiting.Id).Where(id => !pending.Contains(id))],
            store.Now + (long)Pause.TotalMilliseconds).ConfigureAwait(false);
    }

    // Reads on from the newest run of videos until it meets the older one.
    private async Task CloseAsync(Podcast show, bool isStream, OutboundIntent intent, CancellationToken token)
    {
        foreach (var size in GapSizes)
        {
            if (!HasGap(await store.VideosAsync(show.Id, token).ConfigureAwait(false), isStream))
                return;
            await ExtendAsync(show, isStream, size, intent, token).ConfigureAwait(false);
        }
        if (HasGap(await store.VideosAsync(show.Id, token).ConfigureAwait(false), isStream))
            throw new IOException("The list of a channel has not come to the videos that were here before.");
    }

    // Reads the next page after the newest run of videos.
    private async Task<PageResult> ExtendAsync(Podcast show, bool isStream, int size, OutboundIntent intent, CancellationToken token)
    {
        var known = await store.VideosAsync(show.Id, token).ConfigureAwait(false);
        var top = Top(known, isStream);
        var place = PlaceOf(show.Id, isStream);
        var end = top == 0 ? 0 : known.Values.Count(video => video.IsStream == isStream && video.Run == top) + (place.Run == top ? place.Shift : 0);
        var first = Math.Max(1, end + 1 - Overlap);
        for (var count = size; ; size *= 2)
        {
            var (list, result) = await PageAsync(show, isStream, first, count, known, feed: null, intent, token).ConfigureAwait(false);
            if (first == 1 || list.Of(isStream).Any(video => known.TryGetValue(video.Id, out var saved) && saved.IsStream == isStream && saved.Run == top))
                return result;
            // The author has deleted videos, and the list has moved up.
            var back = Math.Min(size, first - 1);
            first -= back;
            count += back;
        }
    }

    private async Task<(VideoList List, PageResult Result)> PageAsync(Podcast show, bool isStream, int first, int count,
        IReadOnlyDictionary<string, KnownVideo> known, VideoFeed? feed, OutboundIntent intent, CancellationToken token)
    {
        var list = await ListAsync(PageOf(show.Feed) + (isStream ? "/streams" : "/videos"), count, intent, token, first).ConfigureAwait(false);
        var page = Page(list, isStream, first, count, known, feed);
        var result = await store.AddPageAsync(show.Id, page, token).ConfigureAwait(false);
        Settle(show.Id, page, result, first - 1 + list.Length(isStream));
        return list.IsCut && list.Length(isStream) < count ? throw new IOException("The reading of a list broke off.") : (list, result);
    }

    /// <summary>
    /// Whether the lists of a channel may have older videos than the ones that are here.
    /// </summary>
    /// <param name="show">
    /// The subscription.
    /// </param>
    /// <returns>
    /// <see langword="false"/> for a playlist, which is read whole, and for a channel read to its end.
    /// </returns>
    public bool HasOlder(Podcast show) => YouTubeFeed.Channel(show.Feed) is not null &&
        !(PlaceOf(show.Id, isStream: false).HasEnded && PlaceOf(show.Id, isStream: true).HasEnded);

    /// <summary>
    /// Reads the next page of older videos: of the videos or of the streams, whichever have been read less far back. Videos that are missing
    /// between the ones that are here come first.
    /// </summary>
    /// <param name="show">
    /// The channel.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The reading.
    /// </returns>
    public async Task OlderAsync(Podcast show, CancellationToken token)
    {
        var intent = services.VideoRequest(OutboundOperation.PodcastFeed, interactive: true);
        using var stop = Linked(intent, token);
        await CloseAsync(show, isStream: false, intent, stop.Token).ConfigureAwait(false);
        await CloseAsync(show, isStream: true, intent, stop.Token).ConfigureAwait(false);
        var known = await store.VideosAsync(show.Id, stop.Token).ConfigureAwait(false);
        var (videos, streams) = (PlaceOf(show.Id, isStream: false), PlaceOf(show.Id, isStream: true));
        // The first page of the channel tells its streams; one that has none is not asked for them.
        streams.HasEnded |= !known.Values.Any(video => video.IsStream);
        foreach (var size in OlderSizes)
        {
            var isStream = videos.HasEnded || !streams.HasEnded && Oldest(true) > Oldest(false);
            if ((isStream ? streams : videos).HasEnded || (await ExtendAsync(show, isStream, size, intent, stop.Token).ConfigureAwait(false)).Added > 0)
                return;
        }

        long Oldest(bool isStream) => known.Values.Where(video => video.IsStream == isStream && video.Run is not null).Select(video => video.Published)
            .DefaultIfEmpty(long.MaxValue).Min();
    }

    /// <summary>
    /// Looks for channels by their name.
    /// </summary>
    /// <param name="text">
    /// The text the owner entered.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The channels.
    /// </returns>
    public async Task<IReadOnlyList<PodcastHit>> FindAsync(string text, CancellationToken token)
    {
        var term = PodcastSearchClient.Term(text);
        if (term.Length == 0)
            return [];
        var intent = services.VideoRequest(OutboundOperation.PodcastChannelSearch, interactive: true);
        using var stop = Linked(intent, token);
        // The filter «Channels» of the page of the search.
        var (page, _) = await ReadAsync($"https://www.youtube.com/results?search_query={Uri.EscapeDataString(term)}&sp=EgIQAg%3D%3D", 1, 20, ListPatience, intent, stop.Token)
            .ConfigureAwait(false);
        return VideoList.Channels(page);
    }

    private static string PageOf(Uri feed) => YouTubeFeed.Channel(feed) is { } channel ? "https://www.youtube.com/channel/" + channel
        : "https://www.youtube.com/playlist?list=" + YouTubeFeed.Playlist(feed);

    private async Task<VideoList> ListAsync(string url, int count, OutboundIntent intent, CancellationToken token, int first = 1)
    {
        var (page, isCut) = await ReadAsync(url, first, count, count > GapSizes[0] ? PlaylistPatience : ListPatience, intent, token).ConfigureAwait(false);
        return VideoList.Parse(page) with { IsCut = isCut };
    }

    // A playlist from its beginning to its end. A part of it would make what comes later look new.
    private async Task<VideoList> WholeAsync(Uri feed, OutboundIntent intent, CancellationToken token)
    {
        VideoList? whole = null;
        for (var first = 1; first < PlaylistLimit; first += PlaylistSize)
        {
            var page = await ListAsync(PageOf(feed), PlaylistSize, intent, token, first).ConfigureAwait(false);
            whole = whole is null ? page : whole with { Videos = [.. whole.Videos, .. page.Videos] };
            if (page.VideosLength >= PlaylistSize)
                continue;
            if (page.IsCut)
                throw new IOException("The reading of a playlist broke off.");
            break;
        }
        return whole!;
    }

    private async Task<(System.Text.Json.JsonElement Page, bool IsCut)> ReadAsync(string url, int first, int count, TimeSpan patience, OutboundIntent intent,
        CancellationToken token)
    {
        var answer = await _listing.ReadAsync([url], intent, OutboundProvider.YouTube, patience, token,
            ["-I", $"{first}:{first + count - 1}", "--extractor-args", "youtubetab:approximate_date"]).ConfigureAwait(false);
        if (answer.Pages.Count > 0)
            return (answer.Pages[0], answer.Error is not null || answer.Failure is not null);
        throw answer.Failure is OperationCanceledException ? new IOException("The listing took too long.", answer.Failure) : VideoException.From(answer.Error);
    }

    private async Task<IReadOnlyList<FeedVideo>> LongVideosAsync(Podcast show, OutboundIntent intent, CancellationToken token)
    {
        try
        {
            var address = YouTubeFeed.LongVideos(YouTubeFeed.Channel(show.Feed)!);
            return (await FeedAsync(intent.ForPodcastFeed(address), token, isTentative: true).ConfigureAwait(false)).Videos;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The channel has Shorts or streams only.
            return [];
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or XmlException or InvalidDataException
            or OperationCanceledException)
        {
            // Without the videos the refresh has failed, whatever the feed of the channel answered.
            await outbound.FailAsync(intent, OutboundProvider.YouTube).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<VideoFeed> FeedAsync(OutboundIntent intent, CancellationToken token, bool isTentative = false)
    {
        using var timeout = new CancellationTokenSource(FeedPatience, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        using var request = PodcastHttp.Request(intent);
        request.Options.Set(OutboundHttpClientFactory.Tentative, isTentative);
        VideoFeed? feed = null;
        request.Options.Set(OutboundHttpClientFactory.ReadBody, async (answer, cancellation) =>
            feed = VideoFeed.Parse(await PodcastHttp.BytesAsync(answer.Content, FeedParser.Limit, cancellation).ConfigureAwait(false)));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return feed ?? throw new InvalidDataException();
    }

    private static VideoRow Row(FeedVideo video, bool isStream) =>
        new(video.Id, video.Title, video.Published, IsRough: false, 0, video.Description, isStream, IsArrived: false);

    /// <summary>
    /// Makes episodes of a list. The dates of a list are rough («2 years ago»), so they are kept in the order of the list, next to the exact ones.
    /// </summary>
    /// <param name="videos">
    /// The videos in the order of the list.
    /// </param>
    /// <param name="feed">
    /// The feed with the exact dates and the original titles of some of them, or <see langword="null"/>.
    /// </param>
    /// <param name="known">
    /// The videos that are here already.
    /// </param>
    /// <param name="isPlaylist">
    /// Whether the list is a playlist: its order is the choice of its author, and an unknown video is new once some are here.
    /// </param>
    /// <param name="isStream">
    /// Whether the list is the one of the streams.
    /// </param>
    /// <returns>
    /// The episodes; what cannot be listened to is left out.
    /// </returns>
    internal List<VideoRow> Rows(IReadOnlyList<ListedVideo> videos, VideoFeed? feed, IReadOnlyDictionary<string, KnownVideo> known, bool isPlaylist,
        bool isStream)
    {
        var exact = (feed?.Videos ?? []).Where(video => video.Published > 0).DistinctBy(video => video.Id).ToDictionary(video => video.Id, StringComparer.Ordinal);
        long? Date(ListedVideo video) => exact.TryGetValue(video.Id, out var published) ? published.Published
            : known.TryGetValue(video.Id, out var saved) ? saved.Published : null;

        var ordered = videos.Where(video => exact.GetValueOrDefault(video.Id)?.IsShort != true).DistinctBy(video => video.Id).ToList();
        var isInOrder = !isPlaylist;
        if (isPlaylist && ordered.Count > 1)
        {
            if ((Date(ordered[0]) ?? ordered[0].At) < (Date(ordered[^1]) ?? ordered[^1].At))
                ordered.Reverse();
            isInOrder = ordered.Zip(ordered.Skip(1)).All(pair => pair.First.At is not { } newer || pair.Second.At is not { } older || newer >= older);
        }

        // A video stands above the exact date of what lies below it, however rough its own is.
        var lowest = new long[ordered.Count];
        for (var i = ordered.Count - 1; i >= 0; i--)
            lowest[i] = Date(ordered[i]) ?? (i + 1 < ordered.Count ? lowest[i + 1] + 1 : 0);

        var rows = new List<VideoRow>();
        var previous = long.MaxValue;
        for (var i = 0; i < ordered.Count; i++)
        {
            var video = ordered[i];
            if (!video.IsReady)
                continue;
            var at = Date(video);
            if (at is null)
            {
                at = video.At ?? (previous == long.MaxValue ? store.Now : previous);
                at = isInOrder ? Math.Min(Math.Max(at.Value, lowest[i]), previous - 1) : at - i;
            }
            previous = Math.Min(previous, at.Value);
            var original = exact.GetValueOrDefault(video.Id);
            rows.Add(new(video.Id, original?.Title ?? video.Title, at.Value, IsRough: original is null, video.Duration, original?.Description ?? "", isStream,
                IsArrived: isPlaylist && known.Count > 0 && !known.ContainsKey(video.Id)));
        }
        return rows;
    }

    private CancellationTokenSource Linked(OutboundIntent intent, CancellationToken token) => CancellationTokenSource.CreateLinkedTokenSource(
        token, intent.OwnerCancellation, intent.AdditionalGrant?.OwnerCancellation ?? default, services.ServiceLifetime(OutboundProvider.YouTube));
}
