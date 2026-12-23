using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Podcasts;

/// <summary>
/// A video to save as an episode.
/// </summary>
/// <param name="Id">
/// The ID of the video.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Published">
/// When it was published.
/// </param>
/// <param name="IsRough">
/// Whether the date is a rough one of a list: it never replaces the exact one of a feed, and neither does the title of the list, which YouTube
/// may have translated.
/// </param>
/// <param name="Duration">
/// The duration in milliseconds, or zero when it is not known.
/// </param>
/// <param name="Description">
/// The description, or an empty text when it is not known.
/// </param>
/// <param name="IsStream">
/// Whether it is the recording of a stream.
/// </param>
/// <param name="IsArrived">
/// Whether it appeared after the subscription.
/// </param>
internal sealed record VideoRow(string Id, string Title, long Published, bool IsRough, long Duration, string Description, bool IsStream, bool IsArrived);

/// <summary>
/// What is known of a saved video.
/// </summary>
/// <param name="Published">
/// When it was published.
/// </param>
/// <param name="IsStream">
/// Whether it is a stream.
/// </param>
/// <param name="Run">
/// The run of videos without a gap it belongs to; <see langword="null"/> when its place in the list is not known.
/// </param>
internal sealed record KnownVideo(long Published, bool IsStream, int? Run);

/// <summary>
/// A video that cannot be listened to yet.
/// </summary>
/// <param name="Id">
/// The ID of the video.
/// </param>
/// <param name="IsNew">
/// Whether it is new once it can be.
/// </param>
internal sealed record WaitingVideo(string Id, bool IsNew)
{
    internal static IReadOnlyList<WaitingVideo> ReadAll(string text) =>
        [.. text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(id => new WaitingVideo(id.TrimStart('+'), id.StartsWith('+')))];

    public override string ToString() => IsNew ? "+" + Id : Id;
}

/// <summary>
/// A piece of the list of a channel: videos that follow one another, the newest first.
/// </summary>
/// <param name="IsStream">
/// Whether it is the list of the streams.
/// </param>
/// <param name="Items">
/// The videos of the piece.
/// </param>
/// <param name="IsHead">
/// Whether the piece is the beginning of the list.
/// </param>
/// <param name="HasEnded">
/// Whether the list has nothing after the piece.
/// </param>
/// <param name="Top">
/// The newest run that was here before the piece was asked for.
/// </param>
internal sealed record VideoPage(bool IsStream, IReadOnlyList<PageItem> Items, bool IsHead, bool HasEnded, int Top);

/// <summary>
/// One of the videos of a piece of a list.
/// </summary>
/// <param name="Id">
/// The ID of the video.
/// </param>
/// <param name="Row">
/// Its episode; <see langword="null"/> when it cannot be listened to.
/// </param>
/// <param name="IsPending">
/// Whether it is a stream that is not over.
/// </param>
internal sealed record PageItem(string Id, VideoRow? Row, bool IsPending);

/// <summary>
/// What became of a piece of a list.
/// </summary>
/// <param name="IsSaved">
/// Whether its place was found; nothing of it is kept otherwise.
/// </param>
/// <param name="Run">
/// The number of its run.
/// </param>
/// <param name="Count">
/// How many videos its run has now.
/// </param>
/// <param name="Added">
/// How many of its videos were not here.
/// </param>
/// <param name="HasGap">
/// Whether the videos that are here have a gap between them.
/// </param>
/// <param name="IsRestart">
/// Whether its run is the only one because the videos below it are not looked for any more.
/// </param>
internal sealed record PageResult(bool IsSaved, int Run, int Count, int Added, bool HasGap, bool IsRestart);

/// <summary>
/// What is known of a channel or a playlist; <see langword="null"/> leaves what was saved before.
/// </summary>
internal sealed record VideoShow(string? Title, string? Author = null, string? Description = null, Uri? Image = null)
{
    /// <summary>
    /// Videos that cannot be listened to yet: they join the ones that wait, and one that did not wait is asked about at once.
    /// </summary>
    internal IReadOnlyCollection<WaitingVideo> Waiting { get; init; } = [];

    /// <summary>
    /// Until when nothing asks about them by itself: a playlist was read whole, and no other video of it waits.
    /// </summary>
    internal long? WaitsUntil { get; init; }

    /// <summary>
    /// The pages of the channel by its names; the subscription is found by them.
    /// </summary>
    internal IReadOnlyCollection<string> Pages { get; init; } = [];
}

public sealed partial class PodcastStore
{
    // The ID of an entry in the feeds of YouTube.
    private const string VideoGuid = "yt:video:";

    internal Task<Dictionary<string, KnownVideo>> VideosAsync(long show, CancellationToken token) => writer.Database.ReadAsync(c =>
        c.Query("SELECT substr(guid,@from),published_at,stream,run FROM podcast_episode WHERE podcast_id=@id",
            r => (Id: r.GetString(0), Video: new KnownVideo(r.GetInt64(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetInt32(3))),
            ("@id", show), ("@from", VideoGuid.Length + 1)).ToDictionary(row => row.Id, row => row.Video), token);

    /// <summary>
    /// Saves a channel or a playlist after a refresh, together with the videos it brought.
    /// </summary>
    /// <param name="old">
    /// The subscription as it was read before the requests; <see langword="null"/> for a new one.
    /// </param>
    /// <param name="feed">
    /// The address of its feed.
    /// </param>
    /// <param name="show">
    /// What is known of it now.
    /// </param>
    /// <param name="videos">
    /// Videos whose place in the list does not matter: the ones of a playlist, and what is known better of the ones that are here.
    /// </param>
    /// <param name="pages">
    /// The pieces of the lists of a channel.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The ID of the subscription, and what became of the pieces.
    /// </returns>
    internal Task<(long Show, IReadOnlyList<PageResult> Pages)> SaveVideosAsync(Podcast? old, Uri feed, VideoShow show, IReadOnlyList<VideoRow> videos,
        IReadOnlyList<VideoPage> pages, CancellationToken token) =>
        writer.ExecuteAsync(c =>
        {
            // The answer can arrive after the owner removed the subscription.
            if (old is not null && !c.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM podcast WHERE id=@id)", ("@id", old.Id)))
                throw new InvalidOperationException("Subscription changed during refresh.");
            // The page of a channel that was subscribed to turns into the feed of the channel.
            if (old is not null && old.Feed != feed)
                c.Execute("UPDATE podcast SET feed_url=@feed WHERE id=@id", ("@id", old.Id), ("@feed", feed.AbsoluteUri));
            var id = c.Scalar<long>("""
                INSERT INTO podcast(feed_url,title,author,description,image_url,refreshed_at,attempted_at,added_at,looked_at)
                VALUES(@feed,coalesce(@title,''),coalesce(@author,''),coalesce(@description,''),@image,@now,@now,@now,@now)
                ON CONFLICT(feed_url) DO UPDATE SET title=coalesce(@title,title),author=coalesce(@author,author),
                    description=coalesce(@description,description),image_url=coalesce(@image,image_url),
                    refreshed_at=@now,attempted_at=@now,last_failed=0,failures=0 RETURNING id
                """, ("@feed", feed.AbsoluteUri), ("@title", show.Title), ("@author", show.Author), ("@description", show.Description),
                ("@image", show.Image?.AbsoluteUri), ("@now", Now));
            // YouTube does not tell the names apart by case: one spelling keeps one row for each.
            foreach (var page in show.Pages)
                c.Execute("INSERT OR REPLACE INTO app_state(key,value) VALUES(@moved||@page,@feed)",
                    ("@moved", MovedKey), ("@page", page.ToLowerInvariant()), ("@feed", feed.AbsoluteUri));
            // Without a video that is here (a new subscription, a restored backup) everything begins now.
            c.Execute("""
                UPDATE podcast SET new_after=@now,waiting='',waits_until=0
                WHERE id=@id AND NOT EXISTS(SELECT 1 FROM podcast_episode WHERE podcast_id=@id)
                """, ("@id", id), ("@now", Now));
            var waiting = Waiting(c, id);
            if (show.WaitsUntil is { } until)
                Wait(c, id, show.Waiting, until);
            else if (show.Waiting.Where(video => !waiting.ContainsKey(video.Id)).ToList() is { Count: > 0 } added)
                Wait(c, id, waiting.Values.Concat(added), until: 0);
            foreach (var video in videos)
            {
                token.ThrowIfCancellationRequested();
                Write(c, id, video, video.IsArrived, run: null);
            }
            IReadOnlyList<PageResult> results = pages.Select(page => Add(c, id, page, token)).ToList();
            return (id, results);
        }, token);

    /// <summary>
    /// Remembers that the list of the streams was read.
    /// </summary>
    /// <param name="id">
    /// The subscription.
    /// </param>
    /// <param name="gone">
    /// What was waited for and is not in the list.
    /// </param>
    /// <param name="until">
    /// Until when nothing asks about the others by itself.
    /// </param>
    /// <returns>
    /// The write.
    /// </returns>
    internal Task WaitAsync(long id, IReadOnlyCollection<string> gone, long until) => writer.ExecuteAsync(c =>
        Wait(c, id, Waiting(c, id).Values.Where(video => !gone.Contains(video.Id)), until));

    /// <summary>
    /// Remembers how the reading of the lists ended.
    /// </summary>
    /// <param name="id">
    /// The subscription.
    /// </param>
    /// <param name="until">
    /// Until when none is read by itself.
    /// </param>
    /// <returns>
    /// The write.
    /// </returns>
    internal Task RetryAsync(long id, long until) => writer.ExecuteAsync(c =>
        c.Execute("UPDATE podcast SET retry_at=@until WHERE id=@id", ("@id", id), ("@until", until)));

    private static Dictionary<string, WaitingVideo> Waiting(Microsoft.Data.Sqlite.SqliteConnection c, long show) =>
        WaitingVideo.ReadAll(c.Scalar<string>("SELECT waiting FROM podcast WHERE id=@id", ("@id", show)) ?? "").ToDictionary(video => video.Id);

    private static void Wait(Microsoft.Data.Sqlite.SqliteConnection c, long show, IEnumerable<WaitingVideo> videos, long? until = null) =>
        c.Execute("UPDATE podcast SET waiting=@waiting,waits_until=coalesce(@until,waits_until) WHERE id=@id",
            ("@id", show), ("@waiting", string.Join(' ', videos)), ("@until", until));

    /// <summary>
    /// Saves a piece of the list of a channel.
    /// </summary>
    /// <param name="show">
    /// The subscription.
    /// </param>
    /// <param name="page">
    /// The piece.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What became of it.
    /// </returns>
    internal Task<PageResult> AddPageAsync(long show, VideoPage page, CancellationToken token) => writer.ExecuteAsync(c =>
        c.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM podcast WHERE id=@id)", ("@id", show)) ? Add(c, show, page, token)
            : throw new InvalidOperationException("Subscription removed during the reading of a list."), token);

    // So many videos are read in search of the ones that were here before: the author has deleted them, or they are too old by now.
    private const int RunLimit = 900;

    // The videos of a run follow one another in the list. A piece of the list goes on with a run only when it holds a video of it, and joins every
    // run it holds a video of; the beginning of the list without any starts a new run above the others, and there is a gap between them then.
    private PageResult Add(Microsoft.Data.Sqlite.SqliteConnection c, long show, VideoPage page, CancellationToken token)
    {
        var stored = c.Query("SELECT substr(guid,@from),run FROM podcast_episode WHERE podcast_id=@id AND stream=@stream",
            r => (Id: r.GetString(0), Run: r.IsDBNull(1) ? (int?)null : r.GetInt32(1)), ("@id", show), ("@stream", page.IsStream),
            ("@from", VideoGuid.Length + 1)).ToDictionary(row => row.Id, row => row.Run);
        var top = stored.Values.Max() ?? 0;
        var runs = page.Items.Select(item => stored.GetValueOrDefault(item.Id)).ToList();
        var isJoined = runs.Any(run => run is not null);
        // The beginning that was asked for before another one was saved does not lie above it.
        if (!isJoined && (!page.IsHead || top != page.Top))
            return new(false, 0, 0, 0, HasGap: true, IsRestart: false);

        var run = isJoined ? runs.Min()!.Value : top + 1;
        var upper = isJoined ? runs.Max()!.Value : run;
        if (upper > run)
            // Now it is known that they stand above videos that were here before.
            c.Execute("UPDATE podcast_episode SET arrived_at=coalesce(arrived_at,@now) WHERE podcast_id=@id AND stream=@stream AND run>@run AND run<=@upper",
                ("@id", show), ("@stream", page.IsStream), ("@run", run), ("@upper", upper), ("@now", Now));
        // A run above one that begins the list has gone from it.
        if (page.IsHead && isJoined && top == page.Top)
            upper = top;
        if (upper > run)
            c.Execute("UPDATE podcast_episode SET run=@run WHERE podcast_id=@id AND stream=@stream AND run>@run AND run<=@upper",
                ("@id", show), ("@stream", page.IsStream), ("@run", run), ("@upper", upper));

        var newAfter = c.Scalar<long>("SELECT new_after FROM podcast WHERE id=@id", ("@id", show));
        var waiting = Waiting(c, show);
        var before = isJoined ? runs.IndexOf(run) : 0;
        var added = 0;
        var isBelow = false;
        // What stands above the first video of a run in the middle of the list has a place of its own, which the beginning of the list tells.
        for (var i = page.IsHead ? 0 : runs.FindIndex(met => met is not null); i < page.Items.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (page.Items[i] is { IsPending: true, Id: var id })
                waiting[id] = new(id, IsNew: true);
            if (page.Items[i].Row is not { } row)
                continue;
            var isStored = stored.ContainsKey(row.Id);
            waiting.Remove(row.Id, out var waited);
            Write(c, show, row, waited?.IsNew == true || !row.IsRough && row.Published > newAfter || !isStored && i < before, run);
            added += isStored ? 0 : 1;
            isBelow |= !page.IsStream && !row.IsRough && row.Published <= newAfter;
        }
        Wait(c, show, waiting.Values);

        int Count(string condition) => c.Scalar<int>("SELECT count(*) FROM podcast_episode WHERE podcast_id=@id AND stream=@stream AND run" + condition,
            ("@id", show), ("@stream", page.IsStream), ("@run", run));
        var count = Count("=@run");
        var isRestart = false;
        if (Count("<@run") > 0 && (page.HasEnded || isBelow || count >= RunLimit))
        {
            // None of the videos below is in the list any more: it ends without them, or it has come to a video older than the subscription, which
            // stood below all of them. Or they are too far to be looked for: only what is published from now on is new then.
            isRestart = true;
            c.Execute("UPDATE podcast_episode SET run=NULL WHERE podcast_id=@id AND stream=@stream AND run<@run",
                ("@id", show), ("@stream", page.IsStream), ("@run", run));
            if (!page.HasEnded && !isBelow)
                c.Execute("UPDATE podcast SET new_after=@now WHERE id=@id", ("@id", show), ("@now", Now));
        }
        return new(true, run, count, added, Count("<>@run") > 0, isRestart);
    }

    private void Write(Microsoft.Data.Sqlite.SqliteConnection c, long show, VideoRow video, bool isNew, int? run) => c.Execute("""
        INSERT INTO podcast_episode(id,podcast_id,guid,title,published_at,approximate,duration_ms,enclosure_url,mime,size,description,explicit,stream,arrived_at,run)
        VALUES(@key,@show,@guid,@title,@date,@rough,@duration,@page,'audio/webm',0,@description,0,@stream,@arrived,@run)
        ON CONFLICT(id) DO UPDATE SET
            title=CASE WHEN @rough AND NOT approximate THEN title ELSE @title END,
            published_at=CASE WHEN @rough THEN published_at ELSE @date END,
            approximate=min(approximate,@rough),
            duration_ms=CASE WHEN @duration>0 THEN @duration ELSE duration_ms END,
            description=CASE WHEN @description<>'' THEN @description ELSE description END,
            stream=max(stream,@stream),arrived_at=coalesce(arrived_at,@arrived),
            run=CASE WHEN @run IS NULL OR stream>@stream THEN run ELSE @run END
        """, ("@key", Key(show, VideoGuid + video.Id)), ("@show", show), ("@guid", VideoGuid + video.Id), ("@title", video.Title),
        ("@date", video.Published), ("@rough", video.IsRough), ("@duration", video.Duration), ("@page", YouTubeFeed.Watch(video.Id).AbsoluteUri),
        ("@description", video.Description), ("@stream", video.IsStream), ("@arrived", isNew ? Now : null), ("@run", run));

    /// <summary>
    /// Remembers that the owner looks at the videos of a subscription now.
    /// </summary>
    /// <param name="show">
    /// The subscription.
    /// </param>
    /// <returns>
    /// The write.
    /// </returns>
    public Task LookedAsync(long show) => writer.ExecuteAsync(c => c.Execute("UPDATE podcast SET looked_at=@now WHERE id=@id", ("@id", show), ("@now", Now)));

    internal Task PauseVideosAsync() => writer.ExecuteAsync(c =>
    {
        foreach (var id in c.Query(Select + " WHERE d.state='queued'", Read).Where(item => item.Video is not null).Select(item => item.Id))
            c.Execute("UPDATE podcast_download SET state='paused' WHERE episode_id=@id", ("@id", id));
    });
}
