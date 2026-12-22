using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// Keeps a share in private staging while an upgraded database waits for its first folder grant.
/// A completed stream becomes visible to the importer by renaming its private directory.
/// </summary>
public sealed class DeferredShares(IAppDirectories directories, IImportStreams streams, IStagingWriter writer, ILogger<DeferredShares>? logger = null)
{
    private readonly string _root = Path.Combine(directories.StagingDirectory, "awaiting-folder");
    private readonly SemaphoreSlim _gate = new(1);

    /// <summary>
    /// Counts complete private share copies awaiting a grant.
    /// </summary>
    public int WaitingCount => Directory.Exists(_root)
        ? Directory.EnumerateDirectories(_root).Count(folder => !folder.EndsWith(".partial", StringComparison.Ordinal))
        : 0;

    /// <summary>
    /// Signals a change in the number of waiting shares.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Copies each shared stream into private storage before the sending activity returns. A source that cannot be read does not stop the
    /// others: they are only readable now. Its error is thrown at the end.
    /// </summary>
    public async Task SaveAsync(IReadOnlyList<ImportSource> sources, CancellationToken token, Action<string>? settled = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Exception? failure = null;
            foreach (var source in sources)
            {
                var ready = Path.Combine(_root, Guid.NewGuid().ToString("N"));
                var pending = ready + ".partial";
                var name = Path.GetFileName(source.DisplayName);
                var safe = LibraryLayout.SanitizeComponent(Path.GetFileNameWithoutExtension(name), Path.GetExtension(name));
                try
                {
                    using var input = streams.OpenRead(source.Reference);
                    writer.Write(input, Path.Combine(pending, safe), _ => { }, token);
                    Directory.Move(pending, ready);
                }
                catch (Exception exception)
                {
                    try { if (Directory.Exists(pending)) Directory.Delete(pending, recursive: true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        logger?.LogWarning(e, "Could not remove partial share {Folder}.", pending);
                    }
                    if (exception is OperationCanceledException or OutOfMemoryException) throw;
                    failure ??= exception;
                    continue;
                }
                settled?.Invoke(source.Reference);
                Changed?.Invoke(this, EventArgs.Empty);
            }
            if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Adopts completed shares and discards interrupted copies after access returns.
    /// </summary>
    public async Task DrainAsync(ImportIntake intake, ImportStore store)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_root)) return;
            foreach (var folder in Directory.GetDirectories(_root))
            {
                try
                {
                    if (!folder.EndsWith(".partial", StringComparison.Ordinal) &&
                        !await AdoptAsync(folder, intake, store).ConfigureAwait(false)) continue;
                    Directory.Delete(folder, recursive: true);
                    Changed?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
                {
                    logger?.LogWarning(e, "Could not recover staged share {Folder}.", folder);
                }
            }
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> AdoptAsync(string folder, ImportIntake intake, ImportStore store)
    {
        var paths = Directory.GetFiles(folder);
        if (paths.Length != 1)
        {
            logger?.LogWarning("Expected one file in staged share {Folder}, found {Count}.", folder, paths.Length);
            return paths.Length == 0;
        }
        var path = paths[0];
        var items = await store.GetAllItemsAsync().ConfigureAwait(false);
        if (items.Any(i => i.SourceRef == path && i.State == ImportItemState.Receiving)) return false;
        if (items.Any(i => i.SourceRef == path && i.State != ImportItemState.Failed)) return true;
        var source = new ImportSource(path, Path.GetFileName(path), new FileInfo(path).Length);
        var batch = await intake.ReceiveAsync(ImportOrigin.Share, [source]).ConfigureAwait(false);
        return (await store.GetItemsAsync(batch.BatchId).ConfigureAwait(false)).All(i => i.State != ImportItemState.Failed);
    }
}
