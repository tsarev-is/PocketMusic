using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Podcasts;

public sealed record Podcast(long Id, Uri Feed, string Title, string Author, string Description, string? Image, string? ETag,
    string? Modified, long Refreshed, int Failures, bool Automatic, int Speed, string? LoadedImage, bool LastFailed)
{
    /// <summary>
    /// When the owner last opened the page of the podcast.
    /// </summary>
    public long LookedAt { get; init; }

    /// <summary>
    /// How many videos have appeared since then and are not listened to. Feeds do not count theirs.
    /// </summary>
    public int Fresh { get; init; }

    /// <summary>
    /// Whether it is a channel or a playlist of YouTube.
    /// </summary>
    public bool IsVideos => YouTubeFeed.IsHost(Feed);

    /// <summary>
    /// Whether it is a channel of YouTube.
    /// </summary>
    public bool IsChannel => IsVideos && YouTubeFeed.Playlist(Feed) is null;

    /// <summary>
    /// When the first videos of the subscription were read: only what was published later can be new.
    /// </summary>
    internal long NewAfter { get; init; }

    /// <summary>
    /// The videos that could not be listened to yet when they were last seen, such as a stream that was not over.
    /// </summary>
    internal IReadOnlyList<WaitingVideo> Waiting { get; init; } = [];

    /// <summary>
    /// Until when nothing asks about them by itself; a playlist is not read whole by itself so long either.
    /// </summary>
    internal long WaitsUntil { get; init; }

    /// <summary>
    /// Until when no list is read by itself after one could not be read.
    /// </summary>
    internal long RetryAt { get; init; }
}

public sealed record Episode(string Id, long PodcastId, string Show, string Title, long Published, long Duration, Uri Audio,
    string Mime, long Size, long Position, bool Played, int Speed, string? FilePath, bool Pending, bool Failed = false)
{
    /// <summary>
    /// The ID of the video of YouTube the episode is; <see langword="null"/> for an episode of a feed.
    /// </summary>
    public string? Video { get; init; }

    /// <summary>
    /// When the video appeared after the subscription; <see langword="null"/> for one that was there before, and for an episode of a feed.
    /// </summary>
    public long? Arrived { get; init; }

    /// <summary>
    /// Whether the date is known only roughly.
    /// </summary>
    public bool IsDateRough { get; init; }

    /// <summary>
    /// Why YouTube did not give the audio of a failed download.
    /// </summary>
    public VideoFailure? Failure { get; init; }

    /// <summary>
    /// Whether the episode belongs to the new ones: a video from before the subscription does not.
    /// </summary>
    public bool IsNew => !Played && Position == 0 && (Video is null || Arrived is not null);

    public string MediaId => "podcast:" + Id;
    public long Resume => Played && (Duration <= 0 || Position >= Duration * .95) ? 0 : Math.Max(0, Position - 3000);
    public bool Downloaded => FilePath is not null && File.Exists(FilePath);
}

public sealed partial class PodcastStore(LibraryDbWriter writer, TimeProvider time, string directory)
{
    internal LibraryDbWriter Writer => writer;
    internal string DirectoryPath => directory;
    internal TimeProvider Clock => time;
    internal long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    public string Cover(long show) => Path.Combine(directory, show.ToString(), "cover");

    public async Task<List<Podcast>> ShowsAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query("""
            SELECT id,feed_url,title,author,description,image_url,etag,last_modified,refreshed_at,failures,auto_download,speed,loaded_image_url,last_failed,
                looked_at,(SELECT count(*) FROM podcast_episode e LEFT JOIN podcast_progress g ON g.episode_id=e.id
                    WHERE e.podcast_id=podcast.id AND e.arrived_at>podcast.looked_at AND coalesce(g.played,0)=0 AND coalesce(g.position_ms,0)=0),
                new_after,waiting,waits_until,retry_at
            FROM podcast ORDER BY title
            """, r => new Podcast(r.GetInt64(0), new(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetString(4),
            r.GetStringOrNull(5), r.GetStringOrNull(6), r.GetStringOrNull(7), r.GetInt64(8), r.GetInt32(9), r.GetBoolean(10),
            r.GetInt32(11), r.GetStringOrNull(12), r.GetBoolean(13))
            {
                LookedAt = r.GetInt64(14), Fresh = r.GetInt32(15), NewAfter = r.GetInt64(16), WaitsUntil = r.GetInt64(18), RetryAt = r.GetInt64(19),
                Waiting = WaitingVideo.ReadAll(r.GetString(17)),
            }), token).ConfigureAwait(false);
    }

    // The key in app_state of the address a feed was asked for by before it moved, or of the page of a channel by its name; the value is the
    // address it is saved under.
    private const string MovedKey = "podcast.moved:";

    /// <summary>
    /// Reads the other addresses of the feeds, the earlier ones and the pages of channels by their names: a podcast is still found by them.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The addresses the feeds are saved under, by the other ones.
    /// </returns>
    public async Task<Dictionary<Uri, Uri>> MovedAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query("SELECT substr(key,length(@moved)+1),value FROM app_state WHERE key GLOB @moved||'*'",
            r => (From: new Uri(r.GetString(0)), To: new Uri(r.GetString(1))), ("@moved", MovedKey)).ToDictionary(row => row.From, row => row.To), token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the subscription to the channel or the playlist of a link.
    /// </summary>
    /// <param name="link">
    /// The link.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The ID of the subscription; <see langword="null"/> without one, or when the name in the link is not known yet.
    /// </returns>
    public async Task<long?> FindAsync(VideoLink link, CancellationToken token = default)
    {
        var shows = await ShowsAsync(token).ConfigureAwait(false);
        var feed = link.Feed;
        if (link.Kind == VideoLinkKind.Page)
            feed = (await MovedAsync(token).ConfigureAwait(false)).Where(row => IsPage(row.Key)).Select(row => row.Value).FirstOrDefault()
                ?? shows.Select(show => show.Feed).FirstOrDefault(IsPage);
        return shows.FirstOrDefault(show => show.Feed == feed)?.Id;

        bool IsPage(Uri address) => address.AbsoluteUri.Equals(link.Value, StringComparison.OrdinalIgnoreCase);
    }

    private const string Select = """
        SELECT e.id,p.id,p.title,e.title,e.published_at,coalesce(e.measured_ms,e.duration_ms),e.enclosure_url,e.mime,e.size,
            coalesce(g.position_ms,0),coalesce(g.played,0),p.speed,CASE WHEN d.state='done' THEN d.path END,
            coalesce(d.state IN ('queued','paused'),0),coalesce(d.state='failed',0),
            p.feed_url,e.arrived_at,e.approximate,CASE WHEN d.state='failed' THEN d.failure END
        FROM podcast_episode e JOIN podcast p ON p.id=e.podcast_id
        LEFT JOIN podcast_progress g ON g.episode_id=e.id LEFT JOIN podcast_download d ON d.episode_id=e.id
        """;

    private static Episode Read(SqliteDataReader r) => new(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
        r.GetInt64(5), new(r.GetString(6)), r.GetString(7), r.GetInt64(8), r.GetInt64(9), r.GetBoolean(10), r.GetInt32(11),
        r.GetStringOrNull(12), r.GetBoolean(13), r.GetBoolean(14))
    {
        Video = YouTubeFeed.Is(new(r.GetString(15))) ? YouTubeFeed.Video(new(r.GetString(6))) : null,
        Arrived = r.IsDBNull(16) ? null : r.GetInt64(16),
        IsDateRough = r.GetBoolean(17),
        Failure = Enum.TryParse<VideoFailure>(r.GetStringOrNull(18), out var failure) ? failure : null,
    };

    public async Task<List<Episode>> EpisodesAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(Select + " ORDER BY e.published_at DESC,e.rowid", Read), token).ConfigureAwait(false);
    }

    internal Task<List<Episode>> QueuedAsync(CancellationToken token) => writer.Database.ReadAsync(c =>
        c.Query(Select + " WHERE d.state='queued' ORDER BY d.rowid", Read), token);

    internal Task<List<Episode>> WantedAsync(int day, CancellationToken token) => writer.Database.ReadAsync(c =>
        c.Query(Select + """
             WHERE e.wanted AND p.auto_download AND d.episode_id IS NULL
                AND (SELECT count(*) FROM podcast_episode done WHERE done.podcast_id=p.id AND done.night=@day)<3
             ORDER BY p.id,e.published_at DESC,e.rowid
            """, Read, ("@day", day)), token);

    public Task<Dictionary<string, string>> DownloadPathsAsync() => writer.Database.ReadAsync(c =>
        c.Query("SELECT episode_id,path FROM podcast_download WHERE state='done'", r => (r.GetString(0), r.GetString(1)))
            .ToDictionary(pair => pair.Item1, pair => pair.Item2));

    internal Episode WithDownload(Episode item) => item with
    {
        FilePath = writer.Database.Read(c => c.Scalar<string>("SELECT path FROM podcast_download WHERE episode_id=@id AND state='done'",
            ("@id", item.Id))),
    };

    internal Task ImportAsync(IReadOnlyList<Subscription> subscriptions) => writer.ExecuteAsync(c =>
    {
        foreach (var row in subscriptions)
            c.Execute("""
                INSERT INTO podcast(feed_url,title,author,description,refreshed_at,added_at)
                VALUES(@url,@title,'','',0,@now) ON CONFLICT(feed_url) DO NOTHING
                """, ("@url", row.Feed.AbsoluteUri), ("@title", row.Title), ("@now", Now));
    });

    public async Task<Episode?> SessionAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(Select + " JOIN podcast_session s ON s.episode_id=e.id", Read).SingleOrDefault())
            .ConfigureAwait(false);
    }

    public Task SessionAsync(string? id) => writer.ExecuteAsync(c => c.Execute(id is null ? "DELETE FROM podcast_session" :
        "INSERT OR REPLACE INTO podcast_session VALUES(1,@id)", ("@id", id)));

    public Task SpeedAsync(long id, int speed) => writer.ExecuteAsync(c =>
        c.Execute("UPDATE podcast SET speed=@speed WHERE id=@id", ("@speed", speed), ("@id", id)));

    public Task AutomaticAsync(long id, bool value) => writer.ExecuteAsync(c =>
        c.Execute("UPDATE podcast SET auto_download=@value WHERE id=@id", ("@value", value), ("@id", id)));

    internal event Action<long>? Removed;

    /// <summary>
    /// Whether the episode is still here: the end of an episode can come before the news that its subscription was removed.
    /// </summary>
    /// <param name="item">
    /// The episode.
    /// </param>
    /// <returns>
    /// <see langword="false"/> after its subscription was removed.
    /// </returns>
    internal bool Has(Episode item) => writer.Database.Read(c => c.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM podcast_episode WHERE id=@id)", ("@id", item.Id)));

    public async Task RemoveAsync(long id)
    {
        await writer.ExecuteAsync(c => Remove(c, id)).ConfigureAwait(false);
        Clear(id);
    }

    private static void Remove(SqliteConnection c, long id)
    {
        c.Execute("DELETE FROM app_state WHERE key GLOB @moved||'*' AND value=(SELECT feed_url FROM podcast WHERE id=@id)",
            ("@moved", MovedKey), ("@id", id));
        c.Execute("DELETE FROM podcast WHERE id=@id", ("@id", id));
    }

    // Whoever plays or loads it stops first.
    private void Clear(long id)
    {
        Removed?.Invoke(id);
        var path = Path.Combine(directory, id.ToString());
        if (Directory.Exists(path))
            Directory.Delete(path, true);
    }

    // From now on the feed is found by its former addresses too.
    private static void Rename(SqliteConnection c, string from, string to)
    {
        c.Execute("UPDATE app_state SET value=@to WHERE key GLOB @moved||'*' AND value=@from", ("@moved", MovedKey), ("@from", from), ("@to", to));
        c.Execute("INSERT OR REPLACE INTO app_state(key,value) VALUES(@moved||@from,@to)", ("@moved", MovedKey), ("@from", from), ("@to", to));
    }

    public event Action<Episode>? ProgressChanged;

    /// <summary>
    /// Raised with an episode after the place in it came from another device, on any thread.
    /// </summary>
    internal event Action<Episode>? ProgressTaken;

    public async Task ProgressAsync(Episode item, long position, bool played, bool reset = false, long? measured = null, string? next = null)
    {
        var savedPlayed = false;
        await writer.SavePlaybackCheckpointAsync(c =>
        {
            if (measured > 0)
                c.Execute("UPDATE podcast_episode SET measured_ms=@duration WHERE id=@id AND measured_ms IS NOT @duration",
                    ("@id", item.Id), ("@duration", measured));
            savedPlayed = c.Scalar<bool>("""
                INSERT INTO podcast_progress(episode_id,podcast_id,position_ms,played,updated_at)
                SELECT id,podcast_id,@position,@played,@now FROM podcast_episode WHERE id=@id
                ON CONFLICT(episode_id) DO UPDATE SET position_ms=@position,
                    updated_at=CASE WHEN played AND NOT @reset THEN updated_at ELSE @now END,
                    played=CASE WHEN @reset THEN 0 ELSE max(played,@played) END RETURNING played
                """, ("@position", position), ("@played", played), ("@reset", reset), ("@now", Now), ("@id", item.Id));
            // The episode that takes its place; one that has gone from its feed meanwhile does not fail the write.
            if (next is not null)
                c.Execute("INSERT OR REPLACE INTO podcast_session SELECT 1,id FROM podcast_episode WHERE id=@id", ("@id", next));
        }).ConfigureAwait(false);
        ProgressChanged?.Invoke(item with { Position = position, Played = savedPlayed, Duration = measured ?? item.Duration });
    }

    /// <summary>
    /// Takes over where the owner stopped on another device, when that was later than here. An episode that is not in the list yet is left out.
    /// </summary>
    /// <param name="episodes">
    /// The places.
    /// </param>
    /// <returns>
    /// A task that ends when they are written.
    /// </returns>
    internal async Task TakeProgressAsync(IReadOnlyList<Sync.NewsEpisode> episodes)
    {
        var taken = await writer.ExecuteAsync(c => episodes.SelectMany(e => c.Query("""
            INSERT INTO podcast_progress(episode_id,podcast_id,position_ms,played,updated_at)
            SELECT e.id,e.podcast_id,@position,@played,@at FROM podcast_episode e JOIN podcast p ON p.id=e.podcast_id WHERE p.feed_url=@feed AND e.guid=@guid
            ON CONFLICT(episode_id) DO UPDATE SET position_ms=excluded.position_ms,played=excluded.played,updated_at=excluded.updated_at
                WHERE excluded.updated_at>podcast_progress.updated_at RETURNING episode_id
            """, r => r.GetString(0), ("@position", Math.Max(0, e.Position)), ("@played", e.Played), ("@at", e.At), ("@feed", e.Feed), ("@guid", e.Guid))).ToHashSet()).ConfigureAwait(false);
        if (taken.Count == 0)
            return;
        foreach (var episode in (await EpisodesAsync().ConfigureAwait(false)).Where(e => taken.Contains(e.Id)))
        {
            ProgressTaken?.Invoke(episode);
            ProgressChanged?.Invoke(episode);
        }
    }

    internal Task AttemptAsync(long id, bool success, bool gone = false) => writer.ExecuteAsync(c => c.Execute("""
        UPDATE podcast SET attempted_at=@now,last_failed=NOT @success,refreshed_at=CASE WHEN @success THEN @now ELSE refreshed_at END,
            failures=CASE WHEN @gone THEN failures+1 ELSE 0 END WHERE id=@id
        """, ("@id", id), ("@success", success), ("@gone", gone), ("@now", Now)));

    internal Task CoverLoadedAsync(long id, Uri image) => writer.ExecuteAsync(c =>
        c.Execute("UPDATE podcast SET loaded_image_url=@url WHERE id=@id", ("@id", id), ("@url", image.AbsoluteUri)));

    private static string Key(long show, string guid) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{show}:{guid}")));

    internal Task<long> SaveAsync(Podcast? old, Uri asked, Uri address, PodcastFeed feed, string? etag,
        string? modified, CancellationToken token) => writer.ExecuteAsync(c =>
    {
        // A feed response can arrive after the owner removed or redirected the subscription.
        if (old is not null && !c.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM podcast WHERE id=@id AND feed_url=@url)",
            ("@id", old.Id), ("@url", old.Feed.AbsoluteUri)))
            throw new InvalidOperationException("Subscription changed during refresh.");
        // Preserve both subscriptions (and their private progress) when two feeds converge.
        if (old is not null && old.Feed != address && c.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM podcast WHERE feed_url=@url)",
            ("@url", address.AbsoluteUri)))
            address = old.Feed;
        var id = c.Scalar<long>("""
            INSERT INTO podcast(id,feed_url,title,author,description,image_url,etag,last_modified,refreshed_at,attempted_at,added_at)
            VALUES(@id,@address,@title,@author,@description,@image,@etag,@modified,@now,@now,@now)
            ON CONFLICT DO UPDATE SET feed_url=@address,title=@title,author=@author,description=@description,
                image_url=@image,etag=@etag,last_modified=@modified,refreshed_at=@now,attempted_at=@now,last_failed=0,failures=0 RETURNING id
            """, ("@id", old?.Id), ("@address", address.AbsoluteUri), ("@title", feed.Title), ("@author", feed.Author),
            ("@description", feed.Description), ("@image", feed.Image?.AbsoluteUri), ("@etag", etag), ("@modified", modified), ("@now", Now));
        if (asked != address)
        {
            Rename(c, asked.AbsoluteUri, address.AbsoluteUri);
        }

        var automatic = c.Scalar<bool>("SELECT auto_download FROM podcast WHERE id=@id", ("@id", id));
        foreach (var item in feed.Items)
        {
            token.ThrowIfCancellationRequested();
            var key = Key(id, item.Guid);
            c.Execute("""
                INSERT INTO podcast_episode(id,podcast_id,guid,title,published_at,duration_ms,enclosure_url,mime,size,description,season,episode,explicit,wanted)
                VALUES(@key,@id,@guid,@title,@date,@duration,@audio,@mime,@size,@description,@season,@number,@explicit,@wanted)
                ON CONFLICT(id) DO UPDATE SET title=@title,published_at=@date,duration_ms=@duration,enclosure_url=@audio,
                    mime=@mime,size=@size,description=@description,season=@season,episode=@number,explicit=@explicit
                WHERE (title,published_at,duration_ms,enclosure_url,mime,size,description,season,episode,explicit)
                    IS NOT (@title,@date,@duration,@audio,@mime,@size,@description,@season,@number,@explicit)
                """, ("@key", key), ("@id", id), ("@guid", item.Guid), ("@title", item.Title), ("@date", item.Published),
                ("@duration", item.Duration), ("@audio", item.Audio.AbsoluteUri), ("@mime", item.Mime), ("@size", item.Size),
                ("@description", item.Description), ("@season", item.Season), ("@number", item.Number), ("@explicit", item.Explicit),
                ("@wanted", automatic));
        }
        return id;
    }, token);
}
