namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Progress of a parent job, summed over its track jobs.
/// </summary>
/// <param name="Imported">
/// Imported tracks.
/// </param>
/// <param name="Total">
/// Tracks that were not cancelled alone.
/// </param>
/// <param name="BytesDone">
/// Downloaded bytes.
/// </param>
/// <param name="BytesTotal">
/// Known size, or <see langword="null"/> when a size is unknown.
/// </param>
/// <param name="AlbumsDone">
/// Albums of a discography that are imported.
/// </param>
/// <param name="Albums">
/// Albums of a discography.
/// </param>
public sealed record DownloadProgress(int Imported, int Total, long BytesDone, long? BytesTotal, int AlbumsDone = 0, int Albums = 0, int NotFound = 0);

/// <summary>
/// How a parent job (album, link, discography) follows its children: its state, its progress and «повтор только недостающего».
/// </summary>
public static class DownloadAggregation
{
    /// <summary>
    /// Computes the state of a parent from its children.
    /// </summary>
    /// <param name="parent">
    /// The parent as stored.
    /// </param>
    /// <param name="children">
    /// Its direct children.
    /// </param>
    /// <returns>
    /// The state and the reason the parent shows.
    /// </returns>
    public static (DownloadState State, DownloadReason Reason, StopKind StopKind) StateOf(DownloadJob parent, IReadOnlyList<DownloadJob> children)
    {
        if (children.Count == 0)
        {
            // A link before it is parsed and a discography before its albums are known keep their own state.
            return (parent.State, parent.Reason, parent.StopKind);
        }

        if (children.Any(c => DownloadStateMachine.IsActive(c.State)))
        {
            return (DownloadState.Downloading, DownloadReason.None, StopKind.None);
        }

        if (children.FirstOrDefault(c => c.State == DownloadState.WaitingForUser) is { } waiting)
        {
            return (DownloadState.WaitingForUser, waiting.Reason, waiting.StopKind);
        }

        if (children.FirstOrDefault(c => c.State == DownloadState.WaitingForNetwork) is { } network)
        {
            return (DownloadState.WaitingForNetwork, network.Reason, StopKind.Network);
        }

        if (children.FirstOrDefault(c => c.State == DownloadState.Queued) is { } queued)
        {
            return (DownloadState.Queued, DownloadReason.None, queued.StopKind);
        }

        if (children.FirstOrDefault(c => c.State == DownloadState.Paused) is { } paused)
        {
            return (DownloadState.Paused, DownloadReason.None, paused.StopKind);
        }

        // Every child is final.
        var imported = children.Count(c => c.State == DownloadState.Imported);
        var failed = children.Where(c => c.State == DownloadState.Failed).ToList();
        if (parent.Discography is not null)
        {
            if (parent.Kind == DownloadKind.Album)
            {
                if (imported == children.Count)
                    return (DownloadState.Imported, children.All(c => c.Reason == DownloadReason.AlreadyInCollection)
                        ? DownloadReason.AlreadyInCollection : DownloadReason.None, StopKind.None);
                return (DownloadState.Failed, children.All(c => c.Reason == DownloadReason.NoMatchingCopy)
                    ? DownloadReason.NoMatchingCopy : DownloadReason.PartialAlbum, StopKind.None);
            }
            if (parent.Kind == DownloadKind.Discography)
                return (children.All(c => c.State == DownloadState.Imported || c.Discography?.Handled == true || c.State == DownloadState.Cancelled)
                    ? DownloadState.Imported : DownloadState.Failed, failed.Count > 0 ? DownloadReason.PartialAlbum : DownloadReason.None, StopKind.None);
        }

        if (failed.Count == 0)
        {
            // Tracks the owner cancelled one by one leave the album incomplete: it is done, but «Повторить альбом» stays.
            var cancelled = children.Any(c => c.State == DownloadState.Cancelled);
            return imported > 0
                ? (DownloadState.Imported, cancelled ? DownloadReason.PartialAlbum : DownloadReason.None, StopKind.None)
                : (DownloadState.Cancelled, DownloadReason.None, StopKind.None);
        }

        if (parent.Link is { Total: > 0 } && failed.Count == children.Count && failed.All(c => c.Reason is DownloadReason.Private or DownloadReason.AgeRestricted or DownloadReason.Unavailable or DownloadReason.Protected))
            return (DownloadState.Failed, DownloadReason.EmptyPlaylist, StopKind.None);

        if (imported > 0 && failed.All(c => DownloadActions.IsFinalReason(c.Reason)))
            return (DownloadState.Imported, DownloadReason.PartialAlbum, StopKind.None);

        if (imported == 0 && failed.Select(f => f.Reason).Distinct().Count() == 1 && parent.Kind != DownloadKind.Discography)
        {
            return (DownloadState.Failed, failed[0].Reason, StopKind.None);
        }

        return (DownloadState.Failed, DownloadReason.PartialAlbum, StopKind.None);
    }

    /// <summary>
    /// Sums the progress of a parent over its tracks.
    /// </summary>
    /// <param name="tracks">
    /// Every track below the parent (for a discography, the tracks of all its albums).
    /// </param>
    /// <param name="albums">
    /// The albums of a discography, or empty.
    /// </param>
    /// <returns>
    /// The progress.
    /// </returns>
    public static DownloadProgress ProgressOf(IReadOnlyList<DownloadJob> tracks, IReadOnlyList<DownloadJob>? albums = null)
    {
        var counted = tracks.Where(t => t.State != DownloadState.Cancelled || t.Discography is not null).ToList();
        var known = counted.All(t => t.BytesTotal is not null || t.State == DownloadState.Imported);
        return new DownloadProgress(
            counted.Count(t => t.State == DownloadState.Imported),
            counted.Count,
            counted.Sum(t => t.BytesDone),
            known ? counted.Sum(t => t.BytesTotal ?? t.BytesDone) : null,
            albums?.Count(a => a.State == DownloadState.Imported) ?? 0,
            albums?.Count(a => a.State != DownloadState.Cancelled || a.Discography is not null) ?? 0,
            albums?.Count(a => a.Reason == DownloadReason.NoMatchingCopy) ?? 0);
    }

    /// <summary>
    /// The children «Повторить» of the parent queues again: those that failed or were cancelled. Imported tracks are never
    /// downloaded again.
    /// </summary>
    /// <param name="children">
    /// The children.
    /// </param>
    /// <returns>
    /// The children to retry.
    /// </returns>
    public static IReadOnlyList<DownloadJob> MissingOf(IEnumerable<DownloadJob> children)
    {
        return children.Where(c => c.State is DownloadState.Failed or DownloadState.Cancelled && !DownloadActions.IsFinalReason(c.Reason)).ToList();
    }

    /// <summary>
    /// Counts what waits for the owner: an error, an album with missing tracks, a choice, a sign-in, an access, a place to free. What
    /// runs, waits by itself (Wi-Fi, the queue, the night), was paused or is done is not counted.
    /// </summary>
    /// <param name="jobs">
    /// Every job.
    /// </param>
    /// <returns>
    /// The number of decisions: one album with a problem is one, however many of its tracks have it.
    /// </returns>
    public static int CountForOwner(IReadOnlyList<DownloadJob> jobs)
    {
        var children = jobs.Where(j => j.ParentId is not null).ToLookup(j => j.ParentId!.Value);
        return jobs.Where(j => j.ParentId is null).Sum(CountOf);

        int CountOf(DownloadJob job)
        {
            if (job.State == DownloadState.Cancelled)
            {
                // The errors of its albums went from the screen with it.
                return 0;
            }

            var parts = children[job.Id].ToList();
            if (parts.Any(part => !part.IsWorkItem))
            {
                // A discography is the sum of its albums.
                return parts.Sum(CountOf);
            }

            // A version is chosen for every track by itself; a sign-in or an access ends the wait of the whole album.
            var waiting = parts.Append(job).Where(j => j.State == DownloadState.WaitingForUser).ToList();
            var choices = waiting.Count(j => j.IsWorkItem && j.Reason is DownloadReason.ChoiceRequired or DownloadReason.RecheckMismatch);
            return choices > 0 ? choices
                : waiting.Count > 0 || job is { State: DownloadState.Failed, Discography: null or { Handled: false } } ? 1 : 0;
        }
    }
}
