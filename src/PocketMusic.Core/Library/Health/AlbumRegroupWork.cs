using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// The second half of «Исправлять названия и обложки»: the tracks of an import or a folder whose names are tidied are gathered into their albums, at the
/// same moments and under the same switch as <see cref="TidyWork"/>.
/// </summary>
/// <param name="albums">
/// Gathers the albums.
/// </param>
/// <param name="switches">
/// The switch of the work.
/// </param>
/// <param name="calm">
/// The moments when the app is not on the screen, no music plays and the network costs nothing.
/// </param>
/// <param name="logger">
/// Log.
/// </param>
/// <param name="copies">
/// Merges the copies of one song, once the albums are gathered: only then it is seen that two songs of one album are one.
/// </param>
public sealed class AlbumRegroupWork(AlbumRegroups albums, BackgroundSwitches switches, BackgroundCalm calm, ILogger<AlbumRegroupWork> logger,
    DuplicateCopies? copies = null) : IMaintenanceWork
{
    /// <summary>
    /// The name of the work. It sorts after the works that came before it, so that their jobs keep their numbers.
    /// </summary>
    public const string WorkName = "whole-library-tidy-albums";

    // What this run looked at already: an import that could not be looked up keeps its turn for the next run, not for the next portion.
    private readonly ConcurrentDictionary<(long Id, string Stamp), bool> _tried = new();
    private IReadOnlyDictionary<long, string> _due = new Dictionary<long, string>();

    /// <inheritdoc />
    public string Name => WorkName;

    /// <inheritdoc />
    public MaintenanceConstraints Constraints { get; } = new(MaintenanceNetwork.Unmetered);

    private bool MayWork => switches.Tidy && calm.IsCalm;

    /// <inheritdoc />
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        _tried.Clear();
        if (!MayWork)
        {
            return;
        }

        await GuardAsync(() => albums.RunPlannedAsync(ownerOnly: false, () => MayWork, cancellationToken)).ConfigureAwait(false);
        await albums.CleanAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> NextAsync(long? after, int count, CancellationToken cancellationToken)
    {
        if (!MayWork)
        {
            return [];
        }

        if (copies is not null)
        {
            // Before every portion and after the last one: the albums may wait long for MusicBrainz, the copies need nobody.
            await GuardAsync(() => copies.RunAsync(() => MayWork, cancellationToken)).ConfigureAwait(false);
        }

        var due = (await albums.DueAsync(cancellationToken).ConfigureAwait(false)).Where(d => !_tried.ContainsKey(d)).Take(count).ToDictionary(d => d.Id, d => d.Stamp);
        _due = due;
        return [.. due.Keys.Order()];
    }

    /// <inheritdoc />
    public async Task ProcessAsync(long item, CancellationToken cancellationToken)
    {
        if (!MayWork)
        {
            return;
        }

        if (_due.TryGetValue(item, out var stamp))
        {
            _tried[(item, stamp)] = true;
        }

        await GuardAsync(() => albums.CheckAsync(item, OutboundIntent.AutomaticEnrichment(() => calm.IsCalm, wifiOnly: true), () => MayWork, cancellationToken))
            .ConfigureAwait(false);
    }

    // One album never stops the pass.
    private async Task GuardAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            logger.LogWarning(TidyWork.FailureCode, exception, "An album was not gathered.");
        }
    }
}
