using PocketMusic.Core.DataSafety.Restore;

namespace PocketMusic.Core.Search.Index;

/// <summary>
/// Keeps the search index out of the way of a restore: a running build stops before the database file is replaced, and the index of
/// the restored database (backups do not hold it) is built after the switch even though the collection stays «ready».
/// </summary>
public sealed class SearchRestoreParticipant : IRestoreParticipant
{
    private readonly SearchIndexMaintainer _index;

    /// <summary>
    /// Creates the participant.
    /// </summary>
    /// <param name="index">
    /// The index maintainer.
    /// </param>
    public SearchRestoreParticipant(SearchIndexMaintainer index)
    {
        _index = index;
    }

    /// <inheritdoc />
    public Task BeforeSwitchAsync() => _index.QuiesceAsync();

    /// <inheritdoc />
    public Task AfterSwitchAsync(bool switched)
    {
        if (switched)
        {
            _index.ResetAfterRestore();
        }

        return Task.CompletedTask;
    }
}
