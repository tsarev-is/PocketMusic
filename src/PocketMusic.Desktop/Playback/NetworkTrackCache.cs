using Microsoft.Extensions.Logging;
using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// The received streams of the tracks outside the collection, in the folder <c>network-tracks</c> of the cache. <see cref="TrackFile" />
/// keeps the bytes of a track, the policy of the app decides what leaves. The folder is read by the first question.
/// </summary>
internal sealed class NetworkTrackCache : INetworkTrackCache, INetworkPrefetcher, INetworkStockFiller, IDisposable
{
    /// <summary>
    /// The name of the folder.
    /// </summary>
    public const string Folder = "network-tracks";

    // The reader has its own patience; this one only ends a wait for nothing.
    private static readonly TimeSpan OpenLimit = NetworkStreamResolver.FirstPatience + TimeSpan.FromSeconds(5);

    private readonly string _folder;
    private readonly TimeProvider _clock;
    private readonly ILogger<NetworkTrackCache> _logger;
    private readonly Func<ITrackStreams> _streams;
    private readonly Func<Func<bool>, ITrackStreams> _ofStock;
    private readonly NetworkCachePolicy _policy;

    // Over the lists below; never held during work with the disk but the first reading of the folder.
    private readonly Lock _gate = new();
    private readonly HashSet<NetworkTrackReader> _readers = [];
    private readonly Dictionary<string, CancellationTokenSource> _fills = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _closing = [];
    private Dictionary<string, TrackFile>? _files;
    private string?[] _held = [];
    private bool _disposed;

    /// <summary>
    /// Prepares the cache without opening it.
    /// </summary>
    /// <param name="folder">
    /// The folder of the streams.
    /// </param>
    /// <param name="limit">
    /// The limit, bytes.
    /// </param>
    /// <param name="clock">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="streams">
    /// The streams of the player; they ask this cache, so they are made later.
    /// </param>
    /// <param name="ofStock">
    /// The streams of the stock under its conditions.
    /// </param>
    public NetworkTrackCache(string folder, long limit, TimeProvider clock, ILogger<NetworkTrackCache> logger, Func<ITrackStreams> streams,
        Func<Func<bool>, ITrackStreams> ofStock)
    {
        (_folder, _clock, _logger, _streams, _ofStock) = (folder, clock, logger, streams, ofStock);
        _policy = new(limit, clock);
    }

    /// <summary>
    /// The stream of a track for the player.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// The stream, which is not open yet.
    /// </returns>
    public NetworkSource Open(string id)
    {
        var reader = new NetworkTrackReader(id, this, _streams(), _clock);
        return new(async (position, token) =>
        {
            reader.Position = position;
            await reader.OpenAsync(token).ConfigureAwait(false);
            return new(new Body(reader), reader.Length);
        }, seekable: true, OpenLimit)
        {
            Ended = reader.Dispose,
        };
    }

    /// <inheritdoc />
    public long CachedBytes(string id) => Find(id)?.From(0) ?? 0;

    /// <inheritdoc />
    public long? Length(string id) => Find(id)?.Length;

    /// <inheritdoc />
    public long? Missing(string id) => Find(id) is { Length: { } length } file ? Math.Max(0, length - file.Total) : null;

    /// <inheritdoc />
    public bool IsWhole(string id) => Find(id)?.IsWhole == true;

    /// <inheritdoc />
    public async Task<bool> CopyAsync(string id, string path, CancellationToken token)
    {
        if (Find(id) is not { IsWhole: true, Length: { } length } file || !file.Lease())
            return false;
        try
        {
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true);
            var buffer = new byte[256 * 1024];
            for (long position = 0; position < length;)
            {
                var read = file.Read(position, buffer);
                if (read == 0)
                    return false;
                await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                position += read;
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation($"A cached stream could not be copied ({exception.GetType().Name}).");
            return false;
        }
        finally
        {
            Release(file);
        }
    }

    /// <inheritdoc />
    public void Remove(string id)
    {
        TrackFile? file;
        lock (_gate)
        {
            if (!Files().Remove(id, out file))
                return;
            _policy.Removed(id, long.MaxValue);
            if (_fills.GetValueOrDefault(id) is { } fill)
                Cancel(fill);
        }

        file.Discard();
    }

    /// <summary>
    /// Removes a track, unless another one has taken its place already.
    /// </summary>
    /// <param name="file">
    /// The track.
    /// </param>
    public void Remove(TrackFile file)
    {
        lock (_gate)
        {
            if (Files().GetValueOrDefault(file.Id) == file)
            {
                _files!.Remove(file.Id);
                _policy.Removed(file.Id, long.MaxValue);
            }
        }

        file.Discard();
    }

    /// <inheritdoc />
    public IReadOnlySet<string> Whole()
    {
        lock (_gate)
            return Files().Values.Where(file => file.IsWhole).Select(file => file.Id).ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public void Keep(IReadOnlyCollection<string> ids) => _policy.Keep(ids);

    /// <inheritdoc />
    public void Hold(string? current, string? next)
    {
        lock (_gate)
            _held = [current, next];
        _policy.Hold(current, next);

        // What was held may have been all that kept the cache above its limit. The player does not wait for the disk.
        if (_policy.MakeRoom(0) is { Count: > 0 })
            _ = Task.Run(() => RemoveAll(_policy.MakeRoom(0)));
    }

    /// <inheritdoc />
    public long Size()
    {
        lock (_gate)
            _ = Files();
        return _policy.Size;
    }

    /// <inheritdoc />
    public long Clear()
    {
        var before = Size();
        RemoveAll(_policy.Clear());
        return Math.Max(0, before - Size());
    }

    /// <inheritdoc />
    public void SetLimit(long bytes)
    {
        // The files of the last run are counted once the folder is read.
        Size();
        RemoveAll(_policy.SetLimit(bytes));
    }

    /// <inheritdoc />
    public void Start(string id, long bytes)
    {
        CancellationTokenSource fill;
        lock (_gate)
        {
            if (_disposed)
                return;
            // Another beginning of the same track takes the place of the one before, and nobody waits for a track that is not next any more.
            foreach (var (other, before) in _fills)
            {
                if (other == id || !_held.Contains(other))
                    Cancel(before);
            }

            _fills[id] = fill = new();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ReceiveAsync(id, bytes, _streams(), fill.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The player asks for the same bytes itself when the track comes.
                _logger.LogInformation($"The beginning of a stream could not be received ({exception.GetType().Name}).");
            }
            finally
            {
                Forget(id, fill);
            }
        });
    }

    /// <inheritdoc />
    public void Stop()
    {
        NetworkTrackReader[] readers;
        lock (_gate)
        {
            foreach (var fill in _fills.Values)
                Cancel(fill);
            readers = [.. _readers];
        }

        foreach (var reader in readers)
            reader.Break();
    }

    /// <inheritdoc />
    public async Task<bool> FillAsync(string id, CancellationToken token, Func<bool> holds)
    {
        token.ThrowIfCancellationRequested();
        CancellationTokenSource fill;
        lock (_gate)
        {
            // What comes for the player is left alone.
            if (_disposed || _fills.ContainsKey(id))
                return Files().GetValueOrDefault(id)?.IsWhole == true;
            _fills[id] = fill = CancellationTokenSource.CreateLinkedTokenSource(token);
        }

        try
        {
            await Task.Run(() => ReceiveAsync(id, long.MaxValue, _ofStock(holds), fill.Token), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            _logger.LogInformation($"A stream could not be received ahead ({(exception.InnerException ?? exception).GetType().Name}, {CachedBytes(id)} bytes are here).");
        }
        finally
        {
            Forget(id, fill);
        }

        token.ThrowIfCancellationRequested();
        return IsWhole(id);
    }

    /// <summary>
    /// Opens a track for a reader.
    /// </summary>
    /// <param name="reader">
    /// The reader.
    /// </param>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// The track; <see cref="Leave" /> gives it back.
    /// </returns>
    public TrackFile Enter(NetworkTrackReader reader, string id)
    {
        while (true)
        {
            TrackFile file;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!Files().TryGetValue(id, out file!))
                    _files![id] = file = TrackFile.Create(_folder, id);
                _readers.Add(reader);
            }

            if (file.Lease())
            {
                Note(file, 0);
                return file;
            }

            // Its bytes are gone, or it was removed in this moment.
            Remove(file);
        }
    }

    /// <summary>
    /// A reader does not need a track any more.
    /// </summary>
    /// <param name="reader">
    /// The reader.
    /// </param>
    /// <param name="file">
    /// The track it has read, or <c>null</c> when it had not begun.
    /// </param>
    public void Leave(NetworkTrackReader reader, TrackFile? file)
    {
        lock (_gate)
            _readers.Remove(reader);
        if (file is not null)
            Release(file);
    }

    /// <summary>
    /// Keeps received bytes; tracks that played longest ago make room for them.
    /// </summary>
    /// <param name="file">
    /// The track.
    /// </param>
    /// <param name="incoming">
    /// The request that brought them.
    /// </param>
    /// <param name="bytes">
    /// The bytes.
    /// </param>
    public void Add(TrackFile file, TrackFile.Incoming incoming, ReadOnlySpan<byte> bytes)
    {
        if (file.Write(incoming, bytes) is > 0 and var added && Note(file, added))
            RemoveAll(_policy.MakeRoom(0));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Task[] closing;
        lock (_gate)
        {
            _disposed = true;
            foreach (var fill in _fills.Values)
                Cancel(fill);
            closing = [.. _closing];
        }

        Task.WaitAll(closing, TimeSpan.FromSeconds(2));
        foreach (var file in _files?.Values.ToArray() ?? [])
            file.Close();
    }

    // Under the lock. A folder that cannot be read is an empty cache: the tracks play from the network.
    private Dictionary<string, TrackFile> Files()
    {
        if (_files is { } known)
            return known;
        var files = _files = new(StringComparer.Ordinal);
        try
        {
            Directory.CreateDirectory(_folder);
            var kept = new HashSet<string>(StringComparer.Ordinal);
            foreach (var map in new DirectoryInfo(_folder).EnumerateFiles("*" + TrackFile.MapEnding))
            {
                if (Read(map.FullName) is not { } file)
                    continue;
                files[file.Id] = file;
                kept.Add(file.DataName);
                kept.Add(map.Name);
                _policy.Added(file.Id, file.Total, new DateTimeOffset(map.LastWriteTimeUtc).ToUnixTimeMilliseconds());
            }

            // Left by an app that ended before it could write the map, or damaged.
            foreach (var left in Directory.EnumerateFiles(_folder).Where(path => TrackFile.IsOwn(Path.GetFileName(path)) && !kept.Contains(Path.GetFileName(path))).ToArray())
                File.Delete(left);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning($"The cache of the streams could not be read ({exception.GetType().Name}).");
        }

        return files;
    }

    private static TrackFile? Read(string map)
    {
        try
        {
            return TrackFile.Read(map);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private TrackFile? Find(string id)
    {
        lock (_gate)
            return Files().GetValueOrDefault(id);
    }

    // Bytes of a track that was removed meanwhile are not counted.
    private bool Note(TrackFile file, long added)
    {
        lock (_gate)
        {
            if (Files().GetValueOrDefault(file.Id) != file)
                return false;
            _policy.Added(file.Id, added);
            return true;
        }
    }

    private void Release(TrackFile file)
    {
        if (!file.Release())
            return;
        // Not on this thread: it may be the one of the player, and the disk may take its time.
        var closing = Task.Run(() =>
        {
            // Without room on the disk, or without a single byte, there is nothing to come back to.
            if (file.Close() && (file.IsInMemory || file.Total == 0))
                Remove(file);
        });
        lock (_gate)
            _closing.Add(closing);
        _ = closing.ContinueWith(done =>
        {
            lock (_gate)
                _closing.Remove(done);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void RemoveAll(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            Remove(id);
    }

    private void Forget(string id, CancellationTokenSource fill)
    {
        lock (_gate)
        {
            // A later one may have taken its place.
            if (_fills.GetValueOrDefault(id) == fill)
                _fills.Remove(id);
        }

        fill.Dispose();
    }

    // Away from the caller: it may be the thread of the interface, and what is cancelled closes connections.
    private static void Cancel(CancellationTokenSource source)
    {
        try
        {
            _ = source.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // It has ended at the same moment.
        }
    }

    // What is here already is not asked for again.
    private async Task ReceiveAsync(string id, long bytes, ITrackStreams streams, CancellationToken token)
    {
        using var reader = new NetworkTrackReader(id, this, streams, _clock);
        var buffer = new byte[64 * 1024];
        await reader.OpenAsync(token).ConfigureAwait(false);
        while (reader.File is not { IsDiscarded: true })
        {
            reader.Position += reader.File?.From(reader.Position) ?? 0;
            if (reader.Position >= Math.Min(bytes, reader.Length ?? long.MaxValue)
                || await reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, bytes - reader.Position)), token).ConfigureAwait(false) == 0)
                return;
        }
    }

    private sealed class Body(NetworkTrackReader reader) : ForwardStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

        // The reader stays for another place of the stream.
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                reader.Disconnect();
            base.Dispose(disposing);
        }
    }
}
