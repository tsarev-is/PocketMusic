using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// Whether the network tracks may play, as the test says.
/// </summary>
internal sealed class FakeNetworkAccess : INetworkTrackAccess
{
    public event Action? Changed;

    public NetworkTrackRefusal Refusal
    {
        get
        {
            Asked++;
            return _refusal;
        }
    }

    /// <summary>
    /// How often somebody asked: on the phone each time is a call to the system.
    /// </summary>
    internal int Asked { get; private set; }

    private NetworkTrackRefusal _refusal;

    internal void Set(NetworkTrackRefusal refusal)
    {
        _refusal = refusal;
        Changed?.Invoke();
    }
}

/// <summary>
/// The streams as the queue sees them: what it asked for, and how much of each is here.
/// </summary>
internal sealed class FakeNetworkPlayback : INetworkPlayback
{
    private readonly FakeNetworkAccess _access;

    internal FakeNetworkPlayback(FakeNetworkAccess access)
    {
        _access = access;
        access.Changed += () => Changed?.Invoke();
    }

    public event Action? Changed;

    public event Action<string>? Unavailable;

    public NetworkTrackRefusal Refusal => _access.Refusal;

    internal HashSet<string> Broken { get; } = [];

    internal List<(string? Current, string? Next)> Followed { get; } = [];

    internal List<string> Prefetched { get; } = [];

    internal List<string> Completed { get; } = [];

    internal long Buffered { get; set; } = long.MaxValue;

    public bool CanPlay(string id) => !Broken.Contains(id) && Refusal == NetworkTrackRefusal.None;

    public bool IsWhole(string id) => false;

    public void Follow(string? current, string? next)
    {
        if (Followed.Count == 0 || Followed[^1] != (current, next))
        {
            Followed.Add((current, next));
        }
    }

    public void Prefetch(string id, long? durationMs, long milliseconds)
    {
        if (!Prefetched.Contains(id))
        {
            Prefetched.Add(id);
        }
    }

    public void Complete(string id) => Completed.Add(id);

    public long BufferedMs(string id, long? durationMs) => Buffered;

    public void Failed(string id) => Broken.Add(id);

    /// <summary>
    /// The marks of the starts: «press:ID», «sound:ID» and «left:ID».
    /// </summary>
    internal List<string> Starts { get; } = [];

    /// <summary>
    /// How long before each press its command came.
    /// </summary>
    internal List<TimeSpan> Waited { get; } = [];

    /// <summary>
    /// The tracks whose address was asked for ahead.
    /// </summary>
    internal List<string> Intended { get; } = [];

    public void Starting(string id, TimeSpan waited)
    {
        Starts.Add("press:" + id);
        Waited.Add(waited);
    }

    public void Abandoned(string id) => Starts.Add("left:" + id);

    public void Sounding(string id) => Starts.Add("sound:" + id);

    public void Intend(string id) => Intended.Add(id);

    internal void Lose(string id)
    {
        Broken.Add(id);
        Unavailable?.Invoke(id);
    }
}

/// <summary>
/// The cache of the streams in memory.
/// </summary>
internal sealed class FakeStreamCache : INetworkTrackCache, INetworkPrefetcher, INetworkStockFiller
{
    internal Dictionary<string, (byte[] Bytes, long Length)> Tracks { get; } = [];

    /// <summary>
    /// Whole streams of the size the test names, without their bytes in memory.
    /// </summary>
    internal Dictionary<string, long> Sizes { get; } = [];

    private string? _current;

    internal IReadOnlyCollection<string> Held { get; private set; } = [];

    internal int Stopped { get; private set; }

    internal List<string> Removed { get; } = [];

    /// <summary>
    /// Called when the bytes of a copy are written, before the copy ends.
    /// </summary>
    internal Action? Copied { get; set; }

    internal List<(string Id, long Bytes)> Started { get; } = [];

    internal long Limit { get; private set; }

    public long CachedBytes(string id) => Sizes.TryGetValue(id, out var size) ? size : Tracks.TryGetValue(id, out var track) ? track.Bytes.Length : 0;

    public long? Length(string id) => Sizes.TryGetValue(id, out var size) ? size : Tracks.TryGetValue(id, out var track) ? track.Length : null;

    public long? Missing(string id) => Sizes.ContainsKey(id) ? 0 : Tracks.TryGetValue(id, out var track) ? track.Length - track.Bytes.Length : null;

    public bool IsWhole(string id) => Missing(id) == 0;

    public async Task<bool> CopyAsync(string id, string path, CancellationToken token)
    {
        if (!IsWhole(id))
        {
            return false;
        }

        await File.WriteAllBytesAsync(path, Tracks[id].Bytes, token);
        Copied?.Invoke();
        token.ThrowIfCancellationRequested();
        return true;
    }

    public void Remove(string id)
    {
        Removed.Add(id);
        Tracks.Remove(id);
    }

    public IReadOnlySet<string> Whole() => Tracks.Keys.Where(IsWhole).ToHashSet();

    internal IReadOnlyCollection<string> Kept { get; private set; } = [];

    public void Keep(IReadOnlyCollection<string> ids) => Kept = ids;

    /// <summary>
    /// The tracks that were asked for ahead.
    /// </summary>
    internal List<string> Filled { get; } = [];

    /// <summary>
    /// What receiving a track does; by default it brings a small whole stream.
    /// </summary>
    internal Func<string, CancellationToken, Task<bool>>? Filling { get; set; }

    /// <summary>
    /// The conditions of the work that receives now, as the requests ask them.
    /// </summary>
    internal Func<bool>? Holds { get; private set; }

    public async Task<bool> FillAsync(string id, CancellationToken token, Func<bool> holds)
    {
        Holds = holds;
        Filled.Add(id);
        if (Filling is { } filling && !await filling(id, token))
        {
            return false;
        }

        Tracks[id] = (new byte[100], 100);
        return true;
    }

    public void Hold(string? current, string? next) => (Held, _current) = (new[] { current, next }.OfType<string>().ToArray(), current);

    public long Size() => Tracks.Values.Sum(t => (long)t.Bytes.Length);

    public long Clear()
    {
        var before = Size();
        foreach (var id in Tracks.Keys.Where(id => id != _current).ToArray())
        {
            Tracks.Remove(id);
        }

        return before - Size();
    }

    /// <summary>
    /// Called before a limit is applied.
    /// </summary>
    internal Action? Limiting { get; set; }

    public void SetLimit(long bytes)
    {
        Limiting?.Invoke();
        Limit = bytes;
    }

    public void Start(string id, long bytes) => Started.Add((id, bytes));

    public void Stop() => Stopped++;
}
