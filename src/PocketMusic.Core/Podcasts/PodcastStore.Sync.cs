using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Sync;

namespace PocketMusic.Core.Podcasts;

public sealed partial class PodcastStore
{
    // The clocks of two devices are compared anew in every talk: a decision that is here already does not get later by that.
    private const long SameDecision = 2000;

    /// <summary>
    /// Reads the subscriptions, the ended ones and the addresses that have moved, as another device is told of them.
    /// </summary>
    /// <param name="c">
    /// The database.
    /// </param>
    /// <returns>
    /// The subscriptions.
    /// </returns>
    internal static List<NewsPodcast> Told(SqliteConnection c) => c.Query(
        """
        SELECT p.feed_url, p.title, coalesce(s.at, p.added_at), 0, NULL FROM podcast p LEFT JOIN sync_podcast s ON s.feed = p.feed_url
        UNION ALL SELECT s.feed, '', s.at, 1, a.value FROM sync_podcast s LEFT JOIN app_state a ON a.key = @moved || s.feed
            WHERE s.gone = 1 AND s.feed NOT IN (SELECT feed_url FROM podcast)
        """, r => new NewsPodcast(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetBoolean(3)) { To = r.GetStringOrNull(4) }, ("@moved", MovedKey));

    /// <summary>
    /// Takes over the subscriptions another device has begun, ended or moved, where that was later than what was done here.
    /// </summary>
    /// <param name="peer">
    /// The device.
    /// </param>
    /// <param name="told">
    /// Its subscriptions.
    /// </param>
    /// <param name="here">
    /// Gives the time by the clock of this device.
    /// </param>
    /// <returns>
    /// A task that ends when they are written.
    /// </returns>
    internal async Task TakeShowsAsync(string peer, IReadOnlyList<NewsPodcast> told, Func<long, long> here)
    {
        var removed = await writer.ExecuteAsync(c =>
        {
            var gone = new List<long>();
            var live = told.Where(p => !p.Gone).ToLookup(p => p.At);
            var times = told.Where(p => !p.Gone).GroupBy(p => p.Feed).ToDictionary(p => p.Key, p => p.First().At);
            // An app that does not name the new address yet marks both in the same moment.
            string? To(NewsPodcast p) => !p.Gone ? null : p.To ?? (live[p.At].Take(2).ToList() is [var one] ? one.Feed : null);
            // The moves first: the new address would become a second subscription.
            foreach (var podcast in told.OrderBy(p => To(p) is null))
            {
                if (!IsAddress(podcast.Feed) || !SyncMoments.IsNews(c, peer, "podcast:" + podcast.Feed, podcast.At, podcast.Gone))
                    continue;
                var at = here(podcast.At);
                var show = c.Scalar<long?>("SELECT id FROM podcast WHERE feed_url = @feed", ("@feed", podcast.Feed));
                var mine = c.Scalar<long?>("SELECT coalesce((SELECT at FROM sync_podcast WHERE feed = @feed), (SELECT added_at FROM podcast WHERE feed_url = @feed))", ("@feed", podcast.Feed));
                var isSame = show is null == podcast.Gone;
                if (mine is { } known && at <= known + (isSame ? SameDecision : 0))
                    continue;
                if (show is { } id && To(podcast) is { } to && IsAddress(to) && to != podcast.Feed)
                {
                    // With both of them here none is taken away: each has places and files of its own.
                    if (c.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM podcast WHERE feed_url = @to)", ("@to", to)))
                        continue;
                    c.Execute("UPDATE podcast SET feed_url = @to, etag = NULL, last_modified = NULL WHERE id = @id", ("@to", to), ("@id", id));
                    Rename(c, podcast.Feed, to);
                    Mark(c, to, times.TryGetValue(to, out var moved) ? here(moved) : at, gone: false);
                }
                else if (show is { } ended && podcast.Gone)
                {
                    Remove(c, ended);
                    gone.Add(ended);
                }
                else if (show is null && !podcast.Gone)
                {
                    c.Execute("INSERT INTO podcast(feed_url,title,author,description,refreshed_at,added_at) VALUES(@url,@title,'','',0,@now)",
                        ("@url", podcast.Feed), ("@title", podcast.Title), ("@now", Now));
                }

                // The triggers have written the time of this moment.
                Mark(c, podcast.Feed, at, podcast.Gone);
            }

            return gone;
        }).ConfigureAwait(false);
        removed.ForEach(Clear);
    }

    private static bool IsAddress(string text) => Uri.TryCreate(text, UriKind.Absolute, out var feed) && feed.Scheme is "https" or "http" && feed.AbsoluteUri == text;

    private static void Mark(SqliteConnection c, string feed, long at, bool gone) =>
        c.Execute("INSERT OR REPLACE INTO sync_podcast VALUES (@feed, @at, @gone)", ("@feed", feed), ("@at", at), ("@gone", gone));
}
