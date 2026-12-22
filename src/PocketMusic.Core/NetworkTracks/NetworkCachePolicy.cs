namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// Which tracks leave the cache of the streams when it is full: the ones that played longest ago, whole tracks at a time, the ones received ahead
/// after all others, but never the track that plays or the one after it. The Android cache only carries its decisions out.
/// </summary>
/// <param name="limit">
/// The limit of «Запас новой музыки», bytes.
/// </param>
/// <param name="clock">
/// The clock, for tracks used in this process.
/// </param>
public sealed class NetworkCachePolicy(long limit, TimeProvider clock)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (long Bytes, long UsedAt)> _tracks = new(StringComparer.Ordinal);
    private string[] _held = [];
    private HashSet<string> _kept = [];
    private string? _current;
    private long _limit = limit;
    private long _lastUse;

    /// <summary>
    /// How many bytes the policy knows of.
    /// </summary>
    public long Size
    {
        get
        {
            lock (_lock)
            {
                return _tracks.Values.Sum(t => t.Bytes);
            }
        }
    }

    /// <summary>
    /// The tracks that may not be evicted.
    /// </summary>
    public IReadOnlyCollection<string> Held
    {
        get
        {
            lock (_lock)
            {
                return [.. _held];
            }
        }
    }

    /// <summary>
    /// Takes note of bytes that were written for a track, or found at the start.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="bytes">
    /// How many.
    /// </param>
    /// <param name="usedAt">
    /// When the track was last used, Unix milliseconds; <see langword="null"/> for now.
    /// </param>
    public void Added(string id, long bytes, long? usedAt = null)
    {
        lock (_lock)
        {
            var known = _tracks.GetValueOrDefault(id);
            _tracks[id] = (known.Bytes + bytes, Math.Max(known.UsedAt, usedAt ?? Now()));
        }
    }

    /// <summary>
    /// Takes note of bytes of a track that are gone.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="bytes">
    /// How many.
    /// </param>
    public void Removed(string id, long bytes)
    {
        lock (_lock)
        {
            if (!_tracks.TryGetValue(id, out var known))
            {
                return;
            }

            if (known.Bytes <= bytes)
            {
                _tracks.Remove(id);
            }
            else
            {
                _tracks[id] = known with { Bytes = known.Bytes - bytes };
            }
        }
    }

    /// <summary>
    /// Replaces the tracks that may not be evicted; they count as used now.
    /// </summary>
    /// <param name="current">
    /// The track that plays.
    /// </param>
    /// <param name="next">
    /// The one after it.
    /// </param>
    public void Hold(string? current, string? next)
    {
        lock (_lock)
        {
            _current = current;
            _held = new[] { current, next }.OfType<string>().ToArray();
            foreach (var id in _held)
            {
                if (_tracks.TryGetValue(id, out var known))
                {
                    _tracks[id] = known with { UsedAt = Now() };
                }
            }
        }
    }

    /// <summary>
    /// Names the tracks that were or will be received ahead: they leave after all others.
    /// </summary>
    /// <param name="ids">
    /// Their stable IDs, in place of the ones before.
    /// </param>
    public void Keep(IReadOnlyCollection<string> ids)
    {
        lock (_lock)
        {
            _kept = ids.ToHashSet(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Changes the limit.
    /// </summary>
    /// <param name="bytes">
    /// The new one.
    /// </param>
    /// <returns>
    /// The tracks to remove at once.
    /// </returns>
    public IReadOnlyList<string> SetLimit(long bytes)
    {
        lock (_lock)
        {
            _limit = bytes;
        }

        return MakeRoom(0);
    }

    /// <summary>
    /// Finds what has to go before bytes are written.
    /// </summary>
    /// <param name="bytes">
    /// How many bytes come.
    /// </param>
    /// <returns>
    /// The tracks to remove, the one that played longest ago first and the ones received ahead last.
    /// </returns>
    public IReadOnlyList<string> MakeRoom(long bytes)
    {
        lock (_lock)
        {
            var over = _tracks.Values.Sum(t => t.Bytes) + bytes - _limit;
            if (over <= 0)
            {
                return [];
            }

            var result = new List<string>();
            foreach (var (id, track) in _tracks.Where(t => !_held.Contains(t.Key)).OrderBy(t => _kept.Contains(t.Key)).ThenBy(t => t.Value.UsedAt).ThenBy(t => t.Key, StringComparer.Ordinal))
            {
                if (over <= 0)
                {
                    break;
                }

                result.Add(id);
                over -= track.Bytes;
            }

            return result;
        }
    }

    /// <summary>
    /// «Очистить»: the next track goes too, only the one that plays stays.
    /// </summary>
    /// <returns>
    /// The tracks to remove.
    /// </returns>
    public IReadOnlyList<string> Clear()
    {
        lock (_lock)
        {
            return [.. _tracks.Keys.Where(id => id != _current)];
        }
    }

    // Two uses within a millisecond still have an order.
    private long Now() => _lastUse = Math.Max(_lastUse + 1, clock.GetUtcNow().ToUnixTimeMilliseconds());
}
