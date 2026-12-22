using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;
using Soulseek;
using PeerDirectory = Soulseek.Directory;
using PeerFile = Soulseek.File;

namespace PocketMusic.Core.Sources.Soulseek;

public sealed record SoulseekShareSummary(int Files, long Bytes);

internal sealed record SoulseekShareFile(string VirtualPath, string LocalPath, long Size, Func<Stream> Open);

internal sealed class SoulseekShares(LibraryDbWriter writer, IStorageAccess storage, IPublishFileSystem files,
    INetworkStatus network, ILogger<SoulseekShares> logger) : IUploadingFiles
{
    private const string Root = "Library\\";
    private readonly object _sync = new();
    private readonly List<Upload> _uploads = [];
    private readonly List<Hold> _holds = [];
    private readonly Dictionary<string, long> _outdated = new(StringComparer.Ordinal);
    private long _changes;
    private TaskCompletionSource _slotsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IReadOnlyDictionary<string, SoulseekShareFile> _index = new Dictionary<string, SoulseekShareFile>();

    // What peers may see of the index, built once for the many searches of the network that come between two changes.
    private IReadOnlyList<SoulseekShareFile>? _shown;
    private IReadOnlyCollection<string>? _phrases;
    private ISoulseekWire? _wire;
    private CancellationTokenSource? _active;
    private int _slots = 2;

    /// <inheritdoc />
    public event Action? TransferEnded;

    /// <inheritdoc />
    public bool IsUploading(string path)
    {
        lock (_sync)
            return _uploads.Any(u => u.LocalPath == path);
    }

    /// <inheritdoc/>
    public IUploadHold? TryHold(IReadOnlyCollection<string> paths)
    {
        lock (_sync)
        {
            if (_uploads.Any(u => paths.Contains(u.LocalPath)))
                return null;
            var hold = new Hold(this, paths);
            _holds.Add(hold);
            _shown = null;
            return hold;
        }
    }

    // The files of a hold are about to be gone or to have other bytes: neither the lists for peers nor a request of theirs finds them. What was changed
    // stays hidden after the hold until a list that was read later replaces this one.
    private sealed class Hold(SoulseekShares shares, IReadOnlyCollection<string> paths) : IUploadHold
    {
        private bool _changed;
        private bool _ended;

        internal IReadOnlyCollection<string> Paths => paths;

        public void Changed()
        {
            lock (shares._sync)
                _changed = true;
        }

        public void Dispose()
        {
            lock (shares._sync)
            {
                if (_ended)
                    return;
                _ended = true;
                shares._holds.Remove(this);
                shares._shown = null;
                if (_changed)
                {
                    shares._changes++;
                    foreach (var path in paths)
                        shares._outdated[path] = shares._changes;
                }
            }

            if (_changed)
                shares.Outdated?.Invoke();
        }
    }

    /// <summary>
    /// Raised when files that peers are shown have changed: the list has to be read again before they are shown any more.
    /// </summary>
    internal event Action? Outdated;

    /// <summary>
    /// How many changes of shown files have ended. Taken before the list is read, it tells <see cref="UpdateIndex"/> which of them the list knows of.
    /// </summary>
    internal long Changes
    {
        get
        {
            lock (_sync)
                return _changes;
        }
    }

    // Under the lock.
    private bool IsHidden(string path) => _outdated.ContainsKey(path) || _holds.Exists(hold => hold.Paths.Contains(path));

    private IReadOnlyList<SoulseekShareFile> Shown()
    {
        lock (_sync)
            return _shown ??= _outdated.Count == 0 && _holds.Count == 0 ? [.. _index.Values] : [.. _index.Values.Where(file => !IsHidden(file.LocalPath))];
    }

    internal int Slots => Volatile.Read(ref _slots);
    internal bool Active => Volatile.Read(ref _active) is not null && Volatile.Read(ref _wire)?.Connected == true
        && network.IsUnmetered && storage.HasCollectionAccess && storage.IsMounted;
    internal bool FreeSlot => Active && QueueLength == 0 && ActiveUploads < Slots;
    internal int ActiveUploads { get { lock (_sync) return _uploads.Count(u => u.Started); } }
    internal int UploadCount { get { lock (_sync) return _uploads.Count; } }
    internal int QueueLength { get { lock (_sync) return _uploads.Count(u => !u.Started); } }

    internal async Task<IReadOnlyList<SoulseekShareFile>> ReadAsync(CancellationToken token)
    {
        if (!storage.HasCollectionAccess || !storage.IsMounted)
            return [];
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var root = CollectionPaths.Library(storage.CollectionRoot);
        var rows = await new SharingIndex(writer.Database).ReadAsync(includeHidden: true, token).ConfigureAwait(false);
        var index = new List<SoulseekShareFile>();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (Entry(row, root) is { } file)
                index.Add(file);
        }
        return index;
    }

    /// <summary>
    /// The file of one track as the peers see it, or <see langword="null"/> when it is not a part of the shared collection.
    /// </summary>
    internal async Task<SoulseekShareFile?> FindAsync(long trackId, CancellationToken token)
    {
        if (!storage.HasCollectionAccess || !storage.IsMounted)
            return null;
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await new SharingIndex(writer.Database).FindAsync(trackId, token).ConfigureAwait(false) is { } row
            ? Entry(row, CollectionPaths.Library(storage.CollectionRoot)) : null;
    }

    /// <summary>
    /// The track a path of the own shared collection stands for.
    /// </summary>
    internal async Task<long?> TrackAtAsync(string virtualPath, CancellationToken token)
    {
        if (!virtualPath.StartsWith(Root, StringComparison.Ordinal))
            return null;
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var path = Path.Combine(CollectionPaths.Library(storage.CollectionRoot), virtualPath[Root.Length..].Replace('\\', Path.DirectorySeparatorChar));
        return await new SharingIndex(writer.Database).TrackAtAsync(path, token).ConfigureAwait(false);
    }

    private SoulseekShareFile? Entry(ShareableFile row, string root)
    {
        if (!CollectionPaths.IsInLibrary(row.Path, root, checkLinks: true) || !files.FileExists(row.Path)
            || new FileInfo(row.Path).LinkTarget is not null)
            return null;
        var localPath = row.Path;
        return new(Root + Path.GetRelativePath(root, row.Path).Replace(Path.DirectorySeparatorChar, '\\'), localPath, row.Size,
            () => files.OpenRead(localPath));
    }

    /// <summary>
    /// Shows peers another list of files.
    /// </summary>
    /// <param name="index">
    /// The files.
    /// </param>
    /// <param name="changes">
    /// <see cref="Changes"/> as it was before the list was read: files that changed later stay hidden until the next list.
    /// </param>
    internal void UpdateIndex(IReadOnlyList<SoulseekShareFile> index, long changes)
    {
        var next = index.ToDictionary(file => file.VirtualPath, StringComparer.Ordinal);
        lock (_sync)
        {
            Volatile.Write(ref _index, next);
            _shown = null;
            foreach (var path in _outdated.Where(entry => entry.Value <= changes).Select(entry => entry.Key).ToList())
                _outdated.Remove(path);
            SignalSlots();
        }
    }

    internal void UpdatePhrases(IReadOnlyCollection<string>? phrases) => Volatile.Write(ref _phrases, phrases);

    internal static bool Excludes(IReadOnlyCollection<string> phrases, string text) =>
        phrases.Any(phrase => !string.IsNullOrWhiteSpace(phrase) && text.Contains(phrase, StringComparison.OrdinalIgnoreCase));

    internal void Start(ISoulseekWire wire)
    {
        lock (_sync)
        {
            _wire = wire;
            _active ??= new();
        }
    }

    internal void Stop()
    {
        CancellationTokenSource? stopped;
        lock (_sync)
        {
            stopped = _active;
            _active = null;
            _wire = null;
            _uploads.Clear();
            SignalSlots();
        }
        if (stopped is null)
            return;
        _ = CancelAsync(stopped);
    }

    private static async Task CancelAsync(CancellationTokenSource stopped)
    {
        using (stopped)
            await stopped.CancelAsync().ConfigureAwait(false);
    }

    internal void SetSlots(int slots)
    {
        lock (_sync)
        {
            _slots = slots;
            SignalSlots();
        }
    }

    internal (int Directories, int Files) Counts()
    {
        var index = Shown();
        return (index.Select(file => SoulseekPaths.Folder(file.VirtualPath)).Distinct().Count(), index.Count);
    }

    internal IEnumerable<PeerDirectory> Browse(string? folder = null)
    {
        if (!Active)
            return [];
        return Shown()
            .GroupBy(file => SoulseekPaths.Folder(file.VirtualPath))
            .Where(group => folder is null || folder == group.Key)
            .Select(group => new PeerDirectory(group.Key, group.Select(file => ProtocolFile(file, fullPath: false))))
            .ToArray();
    }

    internal SearchResponse? Search(int token, SearchQuery query)
    {
        if (!Active || Volatile.Read(ref _phrases) is not { } phrases)
            return null;
        // The words of the search come first: hardly any file has them all, and the server's list of phrases is long.
        var matching = Shown().Where(f =>
            query.Terms.All(word => f.VirtualPath.Contains(word, StringComparison.OrdinalIgnoreCase)) &&
            !query.Exclusions.Any(word => f.VirtualPath.Contains(word, StringComparison.OrdinalIgnoreCase)) &&
            !Excludes(phrases, f.VirtualPath))
            .Take(250).Select(f => ProtocolFile(f, fullPath: true)).ToArray();
        return matching.Length == 0 || !Active || !ReferenceEquals(phrases, Volatile.Read(ref _phrases)) ? null : new SearchResponse(UserName, token, FreeSlot, 0, QueueLength, matching);
    }

    internal string UserName { get; set; } = "";

    private static PeerFile ProtocolFile(SoulseekShareFile file, bool fullPath) =>
        new(1, fullPath ? file.VirtualPath : SoulseekPaths.Name(file.VirtualPath), file.Size,
            Path.GetExtension(file.VirtualPath).TrimStart('.'));

    internal Task EnqueueAsync(ISoulseekWire wire, string peer, string path)
    {
        lock (_sync)
        {
            if (!Active || _active is null || wire != _wire ||
                !Volatile.Read(ref _index).TryGetValue(path, out var file) || IsHidden(file.LocalPath) ||
                !files.FileExists(file.LocalPath))
                return Task.FromException(new DownloadEnqueueException("File not shared"));

            if (_uploads.Any(u => u.Peer == peer && u.Path == path))
                return Task.CompletedTask;
            if (_uploads.Count >= 1000)
                return Task.FromException(new DownloadEnqueueException("Upload queue is full"));
            var upload = new Upload(peer, path, file.LocalPath);
            _uploads.Add(upload);
            _ = TransferAsync(wire, upload, file, _active.Token);
            return Task.CompletedTask;
        }
    }

    internal int? Position(string peer, string path)
    {
        lock (_sync)
        {
            if (!Active)
                return null;
            var position = _uploads.Where(u => !u.Started).ToList().FindIndex(u => u.Peer == peer && u.Path == path);
            return position < 0 ? null : position + 1;
        }
    }

    private async Task TransferAsync(ISoulseekWire wire, Upload upload, SoulseekShareFile file, CancellationToken token)
    {
        try
        {
            await Task.Yield();
            await wire.UploadAsync(upload.Peer, file, cancel => WaitForSlotAsync(upload, cancel), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation("Soulseek upload ended ({ErrorType}).", ex.GetType().Name);
        }
        finally
        {
            lock (_sync)
            {
                _uploads.Remove(upload);
                SignalSlots();
            }
            TransferEnded?.Invoke();
        }
    }

    private async Task WaitForSlotAsync(Upload upload, CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                if (!Active || !_uploads.Contains(upload) || !Volatile.Read(ref _index).ContainsKey(upload.Path))
                    throw new DownloadEnqueueException("File not shared");
                if (_uploads.Count(u => u.Started) < _slots && _uploads.FirstOrDefault(u => !u.Started) == upload)
                {
                    upload.Started = true;
                    SignalSlots();
                    return;
                }
                wait = _slotsChanged.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private void SignalSlots()
    {
        _slotsChanged.TrySetResult();
        _slotsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Upload(string Peer, string Path, string LocalPath)
    {
        internal bool Started { get; set; }
    }
}
