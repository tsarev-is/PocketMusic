using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.Sources.Telegram;

/// <summary>
/// A row of the feed or of a search in a channel.
/// </summary>
/// <param name="Audio">
/// The message.
/// </param>
/// <param name="Track">
/// What the message is: audio, an archive or an unsupported file, with its tags.
/// </param>
/// <param name="Owned">
/// «есть»: the collection has this file or this recording.
/// </param>
/// <param name="New">
/// «новое»: the message came after the previous visit of the channel.
/// </param>
public sealed record TelegramFeedEntry(TelegramAudio Audio, TelegramTrack Track, bool Owned, bool New)
{
    /// <summary>
    /// Whether «Скачать» is offered: audio of a supported format or a ZIP archive that the collection does not have.
    /// </summary>
    public bool CanDownload => Track.Kind != TelegramItemKind.Unsupported && !Owned;
}

/// <summary>
/// The saved state of the feed of a channel.
/// </summary>
/// <param name="NewestId">
/// The newest message of the feed; a refresh asks only for newer ones.
/// </param>
/// <param name="SeenId">
/// The newest message at the previous visit: newer ones are «новое».
/// </param>
/// <param name="RefreshedAt">
/// When the feed was last refreshed.
/// </param>
public sealed record TelegramFeedState(int NewestId, int SeenId, DateTimeOffset? RefreshedAt);

/// <summary>
/// How a background refresh of the feed ended.
/// </summary>
public enum TelegramFeedRun
{
    /// <summary>
    /// The feed of every selected channel was asked for new messages.
    /// </summary>
    Done,

    /// <summary>
    /// Nothing was due: switched off, not signed in, no channels, less than 6 h since the previous run, or a FLOOD_WAIT term.
    /// </summary>
    NotDue,

    /// <summary>
    /// Telegram asked to wait or did not answer: the run ends and the next one tries again.
    /// </summary>
    Stopped,
}

/// <summary>
/// The feed of the selected channels: new audio messages and documents with audio, cached on this phone (not more than 500 a channel),
/// refreshed on opening, by «Обновить» and in the background not more often than every 6 hours. Files are never downloaded here.
/// </summary>
public sealed class TelegramFeed(TelegramSession session, LibraryDbWriter writer, ILogger<TelegramFeed> logger, CollectionMatcher? collection = null)
{
    /// <summary>
    /// The least time between two background refreshes.
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    /// <summary>
    /// The most audio messages kept for a channel.
    /// </summary>
    public const int Limit = 500;

    internal const int PageSize = 100;

    /// <summary>
    /// The session.
    /// </summary>
    public TelegramSession Session => session;

    /// <summary>
    /// Whether a background refresh is due now.
    /// </summary>
    /// <param name="now">
    /// The current time.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the owner allows it, the account is signed in, channels are selected, no FLOOD_WAIT term runs and
    /// 6 hours passed since the previous run.
    /// </returns>
    public bool IsDue(DateTimeOffset now)
    {
        var preferences = session.Preferences;
        return session.SignedIn && preferences.BackgroundRefresh && session.FeedAllowed && preferences.Channels.Count > 0 &&
            session.WaitLeft is null && (preferences.LastBackgroundRefresh is not { } last ||
                now - DateTimeOffset.FromUnixTimeMilliseconds(last) >= Interval);
    }

    /// <summary>
    /// The background refresh: asks every selected channel for messages newer than the newest known one and keeps them as «новое»;
    /// the journal gets one row for the run.
    /// </summary>
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// How the run ended.
    /// </returns>
    public async Task<TelegramFeedRun> RefreshInBackgroundAsync(CancellationToken token)
    {
        await session.Ready.WaitAsync(token).ConfigureAwait(false);
        var now = session.Clock.GetUtcNow();
        // The run is recorded before its first request, under the gate of the session: a run that stops halfway still counts, and two
        // runs that start together send the requests of one.
        if (!IsDue(now) || !await session.ClaimBackgroundRefreshAsync(now, Interval).ConfigureAwait(false))
            return TelegramFeedRun.NotDue;
        var intent = new OutboundIntent(OutboundOperation.TelegramFeed);
        var outcome = TelegramFeedRun.Done;
        foreach (var channel in session.Preferences.Channels)
        {
            try
            {
                await RefreshAsync(channel, token, intent).ConfigureAwait(false);
            }
            catch (TelegramException e) when (e.Problem is TelegramProblem.ChannelUnavailable)
            {
            }
            catch (TelegramException e)
            {
                logger.LogInformation("The background refresh of the Telegram feed stopped ({Problem}).", e.Problem);
                outcome = TelegramFeedRun.Stopped;
                break;
            }
        }
        return outcome;
    }

    /// <summary>
    /// Asks a channel for its new audio («Обновить», opening the channel).
    /// </summary>
    /// <param name="channel">
    /// The channel.
    /// </param>
    /// <param name="token">
    /// Cancels the refresh.
    /// </param>
    /// <param name="intent">
    /// The journal row of a run that asks several channels.
    /// </param>
    /// <returns>
    /// The number of messages that were not in the feed.
    /// </returns>
    public async Task<int> RefreshAsync(TelegramChannel channel, CancellationToken token, OutboundIntent? intent = null)
    {
        var state = await StateAsync(channel.Id, token).ConfigureAwait(false);
        // Page by page down to the newest known message (or the window of 500): more than a page of new messages is not lost, and the
        // newest known message moves only after the whole range is read.
        var found = await session.RunAsync(OutboundOperation.TelegramFeed, async (wire, stop) =>
        {
            var range = new Dictionary<int, TelegramAudio>();
            foreach (var filter in new[] { TelegramFilter.Music, TelegramFilter.Document })
            {
                var offset = 0;
                var seen = 0;
                while (seen < Limit)
                {
                    var page = await wire.SearchAsync(channel, "", filter, state.NewestId, offset, PageSize, stop).ConfigureAwait(false);
                    seen += page.Count;
                    foreach (var item in page.Where(item => item.MessageId > state.NewestId && TelegramFormats.Classify(item) is not null))
                        range.TryAdd(item.MessageId, item);
                    if (page.Count < PageSize)
                        break;
                    var oldest = page.Min(item => item.MessageId);
                    if (oldest <= state.NewestId + 1 || offset != 0 && oldest >= offset)
                        break;
                    offset = oldest;
                }
            }
            return range;
        }, token, intent).ConfigureAwait(false);
        var newest = found.Values.OrderByDescending(item => item.MessageId).Take(Limit).ToList();
        var added = await AddAsync(channel, newest, token).ConfigureAwait(false);
        session.RaiseFeedChanged(channel.Id);
        return added;
    }

    /// <summary>
    /// Searches the audio of a channel for the owner's text (operation «Telegram: поиск»).
    /// </summary>
    /// <param name="channel">
    /// The channel.
    /// </param>
    /// <param name="query">
    /// The text.
    /// </param>
    /// <param name="token">
    /// Cancels the search.
    /// </param>
    /// <returns>
    /// The rows, newest first.
    /// </returns>
    public async Task<IReadOnlyList<TelegramFeedEntry>> SearchAsync(TelegramChannel channel, string query, CancellationToken token)
    {
        var intent = new OutboundIntent(OutboundOperation.TelegramSearch);
        var found = new Dictionary<int, TelegramAudio>();
        foreach (var filter in new[] { TelegramFilter.Music, TelegramFilter.Document })
        {
            var items = await session.RunAsync(OutboundOperation.TelegramSearch,
                (wire, stop) => wire.SearchAsync(channel, query.Trim(), filter, 0, 0, PageSize, stop), token, intent).ConfigureAwait(false);
            foreach (var item in items.Where(item => TelegramFormats.Classify(item) is not null))
                found.TryAdd(item.MessageId, item);
        }
        return await EntriesAsync(found.Values.OrderByDescending(item => item.MessageId).ToList(), int.MaxValue, token).ConfigureAwait(false);
    }

    /// <summary>
    /// The channels the account is subscribed to (operation «Telegram: каналы»).
    /// </summary>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The channels.
    /// </returns>
    public Task<IReadOnlyList<TelegramChannel>> ChannelsAsync(CancellationToken token) =>
        session.RunAsync(OutboundOperation.TelegramDialogs, (wire, stop) => wire.ChannelsAsync(stop), token);

    /// <summary>
    /// The saved feed of a channel, newest first, with «есть» and «новое».
    /// </summary>
    /// <param name="channelId">
    /// The channel.
    /// </param>
    /// <param name="seenId">
    /// The newest message at the previous visit; newer messages are «новое».
    /// </param>
    /// <param name="token">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The rows.
    /// </returns>
    public async Task<IReadOnlyList<TelegramFeedEntry>> ItemsAsync(long channelId, int seenId, CancellationToken token)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var items = await writer.Database.ReadAsync(c => c.Query(
            "SELECT item_json FROM telegram_feed_item WHERE channel_id=@channel ORDER BY message_id DESC",
            r => r.GetString(0), ("@channel", channelId)), token).ConfigureAwait(false);
        return await EntriesAsync(items.Select(TelegramJsonText.ReadAudio).OfType<TelegramAudio>().ToList(), seenId, token).ConfigureAwait(false);
    }

    /// <summary>
    /// The saved state of the feed of a channel.
    /// </summary>
    /// <param name="channelId">
    /// The channel.
    /// </param>
    /// <param name="token">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The state; zeros for a channel never refreshed.
    /// </returns>
    public async Task<TelegramFeedState> StateAsync(long channelId, CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(
            "SELECT newest_id, seen_id, refreshed_at FROM telegram_feed_state WHERE channel_id=@channel",
            r => new TelegramFeedState(r.GetInt32(0), r.GetInt32(1), r.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2))),
            ("@channel", channelId)).SingleOrDefault() ?? new TelegramFeedState(0, 0, null), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Remembers the newest message the owner saw; the next visit marks only newer ones as «новое».
    /// </summary>
    /// <param name="channelId">
    /// The channel.
    /// </param>
    /// <param name="seenId">
    /// The newest message shown.
    /// </param>
    /// <returns>
    /// A task that completes when it is saved.
    /// </returns>
    public Task MarkSeenAsync(long channelId, int seenId) => writer.ExecuteAsync(c => c.Execute("""
        INSERT INTO telegram_feed_state(channel_id,seen_id) VALUES (@channel,@seen)
        ON CONFLICT(channel_id) DO UPDATE SET seen_id=max(seen_id,excluded.seen_id)
        """, ("@channel", channelId), ("@seen", seenId)));

    private async Task<int> AddAsync(TelegramChannel channel, IEnumerable<TelegramAudio> items, CancellationToken token)
    {
        var list = items.ToList();
        var now = session.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        return await writer.ExecuteAsync(c =>
        {
            var added = 0;
            foreach (var item in list)
                added += c.Execute("INSERT OR IGNORE INTO telegram_feed_item(channel_id,message_id,date,item_json) VALUES (@channel,@id,@date,@json)",
                    ("@channel", channel.Id), ("@id", item.MessageId), ("@date", item.Date.ToUnixTimeMilliseconds()), ("@json", TelegramJsonText.Write(item)));
            c.Execute("""
                DELETE FROM telegram_feed_item WHERE channel_id=@channel AND message_id NOT IN
                    (SELECT message_id FROM telegram_feed_item WHERE channel_id=@channel ORDER BY message_id DESC LIMIT @limit)
                """, ("@channel", channel.Id), ("@limit", Limit));
            var newest = list.Count == 0 ? 0 : list.Max(item => item.MessageId);
            c.Execute("""
                INSERT INTO telegram_feed_state(channel_id,newest_id,refreshed_at) VALUES (@channel,@newest,@now)
                ON CONFLICT(channel_id) DO UPDATE SET newest_id=max(newest_id,excluded.newest_id), refreshed_at=excluded.refreshed_at
                """, ("@channel", channel.Id), ("@newest", newest), ("@now", now));
            return added;
        }, token).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<TelegramFeedEntry>> EntriesAsync(IReadOnlyList<TelegramAudio> items, int seenId, CancellationToken token)
    {
        var downloaded = await writer.Database.ReadAsync(c => c.Query(
            "SELECT DISTINCT source_id FROM provenance WHERE source='download' AND source_id LIKE 'Telegram:%'", r => r.GetString(0))
            .ToHashSet(StringComparer.Ordinal), token).ConfigureAwait(false);
        var entries = new List<TelegramFeedEntry>(items.Count);
        foreach (var item in items)
        {
            if (TelegramFormats.Parse(item) is not { } track)
                continue;
            var owned = downloaded.Contains(SourceIds.Telegram + ":" + item.ReferenceId);
            if (!owned && track.Kind == TelegramItemKind.Audio && collection is not null)
            {
                try
                {
                    var mark = await collection.TrackAsync(ResultNormalizer.Normalize(TelegramResults.Raw(item, track)), token).ConfigureAwait(false);
                    owned = mark.State == OwnedState.Yes;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogInformation("The «есть» mark of a Telegram message could not be computed ({ErrorType}).", ex.GetType().Name);
                }
            }
            entries.Add(new TelegramFeedEntry(item, track, owned, item.MessageId > seenId));
        }
        return entries;
    }
}
