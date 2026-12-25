using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Sync;

// The names of tracks, lists and episodes for a remote control: both devices have numbers of their own.
public sealed partial class SyncMoments
{
    /// <summary>
    /// The names of tracks of this library, in their order. Both are <see langword="null"/> for one that has none.
    /// </summary>
    internal async Task<(RemoteTrack[] Tracks, NewsTrack[] Outside)> NamesAsync(IReadOnlyList<long> ids)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c =>
        {
            var found = new Dictionary<long, RemoteTrack>();
            foreach (var part in ids.Distinct().Chunk(500))
            {
                var (own, parameters) = Sql.InList(part.Where(id => !NetworkTrackIds.IsNetwork(id)).ToArray());
                foreach (var (id, uid) in c.Query($"SELECT id, uid FROM track WHERE id IN {own}", r => (r.GetInt64(0), r.GetString(1)), parameters))
                    found[id] = new(uid, null);
                (var network, parameters) = Sql.InList(part.Where(NetworkTrackIds.IsNetwork).Select(id => -id).ToArray());
                foreach (var (id, name) in c.Query($"SELECT -num, id FROM network_track WHERE num IN {network}", r => (r.GetInt64(0), r.GetString(1)), parameters))
                    found[id] = new(null, name);
            }

            return (ids.Select(id => found.GetValueOrDefault(id) ?? new(null, null)).ToArray(), Outside(c, [.. found.Values.Select(track => track.Net).OfType<string>()]));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The numbers here of tracks the other device named, in their order.
    /// </summary>
    internal async Task<long?[]> NumbersAsync(string peer, IReadOnlyList<RemoteTrack> tracks, NewsTrack[] outside)
    {
        await writer.Ready.ConfigureAwait(false);
        if (outside.Length > 0)
            await writer.ExecuteAsync(c => Outside(c, outside)).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c =>
        {
            var (own, network) = (TracksOf(c, peer, tracks.Select(t => t.Uid)), NetworkOf(c, tracks.Select(t => t.Net)));
            return tracks.Select(t => (t.Uid is { } uid ? own.TryGetValue(uid, out var id) : network.TryGetValue(t.Net ?? "", out id)) ? id : (long?)null).ToArray();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether one of these tracks is in the library here, so that a sync can bring it to the other device.
    /// </summary>
    internal async Task<bool> CanBringAsync(IReadOnlyList<long> ids)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => ids.Distinct().Chunk(500).Any(part =>
        {
            var (list, parameters) = Sql.InList(part);
            return c.Scalar<bool>($"SELECT EXISTS (SELECT 1 FROM track WHERE state = 'active' AND id IN {list})", parameters);
        })).ConfigureAwait(false);
    }

    /// <summary>
    /// A queue of this device in the words of both, with the entries that are in it.
    /// </summary>
    internal async Task<(NewsPlayback Queue, NewsTrack[] Outside, long[] Entries)?> TellAsync(PlaybackSnapshot snapshot)
    {
        var queue = snapshot.Queue;
        var (names, outside) = await NamesAsync([.. queue.Entries.Select(entry => entry.TrackId)]).ConfigureAwait(false);
        var kept = queue.Entries.Select((entry, i) => (entry, name: names[i], i)).Where(row => row.name.Uid is not null || row.name.Net is not null).ToList();
        var current = kept.FindIndex(row => row.i == queue.CurrentIndex);
        if (current < 0)
            return null;
        var id = await TellSourceAsync(queue.Source?.Type, queue.Source?.Id).ConfigureAwait(false);
        return (new(Now, false, snapshot.PositionMs, current, [.. kept.Select(row => new NewsEntry(row.name.Uid, row.name.Net, (int)row.entry.Part, row.entry.SourceIndex,
            row.entry.EffectiveOrigin.SurfaceType, row.entry.EffectiveOrigin.InitiatedBy == PlaybackInitiator.User)
        {
            OfSource = IsOfSource(row.entry, queue.Source),
        })])
        {
            Shuffle = queue.Shuffle, Seed = queue.ShuffleSeed, Repeat = (int)queue.Repeat, Autoplay = queue.Autoplay, SourceType = queue.Source?.Type, SourceId = id,
            SourceTitle = queue.Source?.Title, Stops = queue.StopAfterCurrent,
        }, outside, [.. kept.Select(row => row.entry.EntryId)]);
    }

    /// <summary>
    /// Whether an entry came with the list a queue plays, and not by a button of the owner or by a radio.
    /// </summary>
    internal static bool IsOfSource(QueueEntry entry, QueueSource? source) => source?.Id is { } id && entry.EffectiveOrigin.SurfaceId == id;

    /// <summary>
    /// A queue the other device told; <see langword="null"/> when its current track is not here.
    /// </summary>
    internal async Task<PlaybackSnapshot?> QueueAsync(string peer, NewsPlayback told, NewsTrack[] outside)
    {
        await writer.Ready.ConfigureAwait(false);
        if (outside.Length > 0)
            await writer.ExecuteAsync(c => Outside(c, outside)).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => QueueOf(c, peer, told)).ConfigureAwait(false);
    }

    /// <summary>
    /// The list a queue comes from, by the name the other device knows.
    /// </summary>
    internal async Task<string?> TellSourceAsync(string? type, string? id) => id is null ? null
        : await writer.Database.ReadAsync(c => SourceThere(c, type, id)).ConfigureAwait(false);

    /// <summary>
    /// The list of this device the other one named.
    /// </summary>
    internal async Task<string?> SourceAsync(string peer, string? type, string? id) => type is null || id is null ? null
        : await writer.Database.ReadAsync(c => SourceHere(c, peer, type, id, [])).ConfigureAwait(false);

    /// <summary>
    /// The feed and the ID in it of an episode of this device.
    /// </summary>
    internal async Task<(string Feed, string Guid)?> EpisodeNameAsync(string id)
    {
        var found = await writer.Database.ReadAsync(c => c.Query("SELECT p.feed_url, e.guid FROM podcast_episode e JOIN podcast p ON p.id = e.podcast_id WHERE e.id = @id",
            r => (r.GetString(0), r.GetString(1)), ("@id", id))).ConfigureAwait(false);
        return found.Count == 0 ? null : found[0];
    }

    /// <summary>
    /// The number here of an episode; <see langword="null"/> when the podcast is not here.
    /// </summary>
    internal Task<string?> EpisodeAsync(string feed, string guid) => writer.Database.ReadAsync(c => c.Scalar<string?>(
        "SELECT e.id FROM podcast_episode e JOIN podcast p ON p.id = e.podcast_id WHERE p.feed_url = @feed AND e.guid = @guid", ("@feed", feed), ("@guid", guid)));

    /// <summary>
    /// Writes down where an episode is to go on.
    /// </summary>
    internal Task ProgressAsync(string feed, string guid, long position, bool played) => podcasts.TakeProgressAsync([new(feed, guid, position, played, Now)]);
}
