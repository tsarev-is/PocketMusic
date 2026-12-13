using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// One extractor process: an album or a playlist with the tracks it still has to download, or one track.
/// </summary>
/// <param name="Owner">
/// The album (or link) whose playlist the process opens, or the track itself.
/// </param>
/// <param name="Tracks">
/// The track jobs the process downloads, in playlist order.
/// </param>
public sealed record DownloadUnit(DownloadJob Owner, IReadOnlyList<DownloadJob> Tracks)
{
    private OutboundIntent? _intent;

    /// <summary>
    /// The permission and the budget of a unit that is one upgrade.
    /// </summary>
    internal UpgradeTransfer? Upgrade { get; init; }

    internal OutboundIntent Intent
    {
        get
        {
            if (Upgrade is { } upgrade)
                return upgrade.Intent;
            var wifiOnly = WifiOnly;
            return _intent is { } current && current.WifiOnly == wifiOnly
                ? current : _intent = OutboundIntent.SelectedDownload(wifiOnly);
        }
    }

    /// <summary>
    /// Gets whether the process opens a playlist and selects items by index.
    /// </summary>
    public bool IsPlaylist => !Owner.IsWorkItem && !IsSeparateAlbum;

    internal bool IsSeparateAlbum => Owner is { Kind: DownloadKind.Album, Discography: not null, Url: null };

    /// <summary>
    /// Gets the playlist indexes of the tracks (<c>-I</c>), in order.
    /// </summary>
    public IReadOnlyList<int> Indexes => Tracks.Where(t => t.ItemIndex is not null).Select(t => t.ItemIndex!.Value).ToList();

    /// <summary>
    /// Gets whether every track of the unit waits for Wi-Fi.
    /// </summary>
    public bool WifiOnly => Tracks.All(t => t.WifiOnly);

    /// <summary>
    /// Finds the track of an output line of the process by playlist index or by source ID.
    /// </summary>
    /// <param name="index">
    /// The <c>playlist_index</c> of the line.
    /// </param>
    /// <param name="sourceId">
    /// The <c>id</c> of the line.
    /// </param>
    /// <returns>
    /// The track job, or <see langword="null"/> when the line belongs to no track of the unit.
    /// </returns>
    public DownloadJob? Match(int? index, string? sourceId)
    {
        if (IsSeparateAlbum)
            return Tracks.FirstOrDefault(t => t.SourceId == sourceId);
        if (!IsPlaylist)
            return Tracks.Count == 1 ? Tracks[0] : null;

        // The position in the list decides, the ID confirms it: a recording listed twice has two rows, and a list that changed
        // since it was read must not hand another recording to this row.
        if (index is { } i && Tracks.FirstOrDefault(t => t.ItemIndex == i) is { } atIndex)
        {
            return MismatchAt(index, sourceId) is null ? atIndex : null;
        }

        return sourceId is { Length: > 0 } && Tracks.Count(t => t.SourceId == sourceId) == 1 && index is null
            ? Tracks.First(t => t.SourceId == sourceId)
            : null;
    }

    /// <summary>
    /// Finds the track planned at <paramref name="index"/> when the item the process reports there is another recording.
    /// </summary>
    /// <param name="index">
    /// The position the process reports.
    /// </param>
    /// <param name="sourceId">
    /// The ID the process reports.
    /// </param>
    /// <returns>
    /// The track whose position now holds something else, or <see langword="null"/> when the item is the expected one.
    /// </returns>
    public DownloadJob? MismatchAt(int? index, string? sourceId)
    {
        if (!IsPlaylist || index is not { } i || sourceId is not { Length: > 0 }
            || Tracks.FirstOrDefault(t => t.ItemIndex == i) is not { SourceId: { Length: > 0 } expected } track)
        {
            return null;
        }

        return expected == sourceId ? null : track;
    }
}

/// <summary>
/// Turns the stored jobs into extractor processes: an album gives one process with the list of its missing tracks
/// (<c>-I</c>), a track without a playlist gives its own process.
/// </summary>
public static class DownloadPlanner
{
    /// <summary>
    /// The number of extractor processes that may run at once.
    /// </summary>
    public const int MaxProcesses = 2;

    /// <summary>
    /// Plans the processes for the queued track jobs.
    /// </summary>
    /// <param name="jobs">
    /// Every stored job.
    /// </param>
    /// <param name="busy">
    /// Track jobs already in a running process.
    /// </param>
    /// <param name="night">
    /// Whether the nightly recheck plans: it gets its own jobs (<see cref="DownloadJob.RunsAtNight"/>) and the queue every other one.
    /// </param>
    /// <returns>
    /// The processes, oldest first.
    /// </returns>
    public static IReadOnlyList<DownloadUnit> Plan(IReadOnlyList<DownloadJob> jobs, IReadOnlySet<long>? busy = null, bool night = false)
    {
        var byId = jobs.ToDictionary(j => j.Id);
        var units = new List<DownloadUnit>();
        var ready = jobs
            .Where(j => j.IsWorkItem && j.State == DownloadState.Queued && j.RunsAtNight == night && busy?.Contains(j.Id) != true)
            .OrderBy(j => j.CreatedAt).ThenBy(j => j.ParentId ?? j.Id).ThenBy(j => j.ItemIndex ?? 0).ThenBy(j => j.Id);
        var grouped = new Dictionary<(long, string?), List<DownloadJob>>();
        // One transfer per recording: a track that another job (another album, a single request) is already getting waits, and
        // finds the imported track when that one is done.
        var active = jobs
            .Where(j => j.IsWorkItem && (DownloadStateMachine.IsActive(j.State) || busy?.Contains(j.Id) == true))
            .ToList();
        var transferring = active.Select(TransferIdentity).OfType<string>().ToHashSet(StringComparer.Ordinal);
        string? PositionOf(DownloadJob job)
        {
            if (job.Discography?.Position is not { } position)
                return null;
            var edition = job.Discography.Edition ?? (job.ParentId is { } parent ? byId.GetValueOrDefault(parent)?.Discography?.Edition : null);
            return edition?.PositionKey(position);
        }
        var positions = active.Select(PositionOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var track in ready)
        {
            // A paused or retried track can become queued before its album process has released the slot.
            if (track.ParentId is { } held && byId.TryGetValue(held, out var owner) && owner.Discography is not null &&
                (owner.State == DownloadState.Cancelled || jobs.Any(j => j.ParentId == held && busy?.Contains(j.Id) == true)))
                continue;

            var position = PositionOf(track);
            if (position is not null && positions.Contains(position) ||
                track.StagedFile is null && TransferIdentity(track) is { } recording && !transferring.Add(recording))
            {
                continue;
            }

            if (position is not null) positions.Add(position);

            // A track whose file is already in staging has nothing to download; it gets its own unit for the check and publication.
            // A copy the owner chose is its own download (its own address and source), and so is a track that lost its place in
            // the list. Tracks of one album share a process only when they hold the same version of the extractor.
            if (track.StagedFile is null && track.ParentId is { } parentId && byId.TryGetValue(parentId, out var parent)
                && (parent.Kind is DownloadKind.Album or DownloadKind.Link && parent.Url is not null &&
                    track.ItemIndex is not null && track.CandidateRef is null ||
                    parent is { Kind: DownloadKind.Album, Discography: not null, Url: null } &&
                    (track.Source == SourceIds.Soulseek) == (parent.Source == SourceIds.Soulseek) &&
                    track.SourceId is not null && track.Url is not null))
            {
                if (!grouped.TryGetValue((parentId, track.EngineVersion), out var list))
                {
                    list = [];
                    grouped[(parentId, track.EngineVersion)] = list;
                    units.Add(new DownloadUnit(parent, list));
                }

                list.Add(track);
            }
            else
            {
                units.Add(new DownloadUnit(track, [track]));
            }
        }

        return units;
    }

    private static string? TransferIdentity(DownloadJob job) =>
        job.Discography?.TrackDetails?.RecordingMbid is { Length: > 0 } mbid ? "MusicBrainz:" + mbid : job.ProvenanceId;
}
