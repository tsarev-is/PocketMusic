namespace PocketMusic.Core.Library.Import;

/// <summary>
/// Accesses the phone's media index and the system confirmation for a group of original files.
/// </summary>
public interface IPhoneMusic
{
    /// <summary>
    /// Requests audio access for a discovery initiated by the owner.
    /// </summary>
    Task<bool> RequestReadAsync();
    /// <summary>
    /// Lists audio files visible in the phone media index.
    /// </summary>
    IReadOnlyList<FoundFile> Query(CancellationToken token);
    /// <summary>
    /// Requests deletion of the published originals. A missing activity defers the decision.
    /// </summary>
    /// <returns>
    /// Paths of originals kept, including any missing from the index. Null defers the request.
    /// </returns>
    Task<IReadOnlySet<string>?> DeleteAsync(IReadOnlyList<string> paths);
}

/// <summary>
/// Maps a single media-index confirmation back to the individual originals in the move.
/// </summary>
internal static class PhoneMusicDeletion
{
    internal static async Task<IReadOnlySet<string>?> RequestAsync(IReadOnlyList<string> paths,
        IEnumerable<(string Path, long Id)> rows, Func<IReadOnlyList<long>, Task<bool?>> confirm)
    {
        var kept = paths.ToHashSet(StringComparer.Ordinal);
        var found = rows.Where(row => kept.Contains(row.Path)).ToList();
        if (found.Count > 0)
        {
            var answer = await confirm(found.Select(row => row.Id).Distinct().ToList()).ConfigureAwait(false);
            if (answer is null) return null;
            if (answer.Value) kept.ExceptWith(found.Select(row => row.Path));
        }
        return kept;
    }
}

/// <summary>
/// Owns the answer to one serialized system dialog. The activity dispatches each operation on its UI thread.
/// </summary>
internal sealed class PhoneMusicPrompt<TOwner> where TOwner : class
{
    private (TOwner Owner, int Request, TaskCompletionSource<bool?> Answer)? _pending;

    internal void Show(TOwner owner, int request, bool resumed, TaskCompletionSource<bool?> answer, Action show)
    {
        if (!resumed)
        {
            answer.TrySetResult(null);
            return;
        }

        _pending = (owner, request, answer);
        try { show(); }
        catch (Exception exception)
        {
            _pending = null;
            answer.TrySetException(exception);
        }
    }

    internal void Complete(TOwner owner, int request, bool granted)
    {
        if (_pending is { } pending && ReferenceEquals(pending.Owner, owner) && pending.Request == request)
            Finish(pending.Answer, granted);
    }

    internal void Destroy(TOwner owner)
    {
        if (_pending is { } pending && ReferenceEquals(pending.Owner, owner))
            Finish(pending.Answer, null);
    }

    private void Finish(TaskCompletionSource<bool?> answer, bool? result)
    {
        _pending = null;
        answer.TrySetResult(result);
    }
}
