using PocketMusic.Core.DataSafety.Restore;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// Stops the import while a restore replaces the database, and lets it go on in the new one. It is notified before the
/// publication queue is paused: the import waits for its publications, which a paused queue would never finish.
/// </summary>
public sealed class ImportRestoreParticipant : IRestoreParticipant
{
    private readonly ImportService _import;

    /// <summary>
    /// Creates the participant.
    /// </summary>
    /// <param name="import">
    /// The import queue.
    /// </param>
    public ImportRestoreParticipant(ImportService import)
    {
        _import = import;
    }

    /// <inheritdoc />
    public Task BeforeSwitchAsync()
    {
        return _import.PauseAsync();
    }

    /// <inheritdoc />
    public Task AfterSwitchAsync(bool switched)
    {
        return _import.ContinueAsync(switched);
    }
}
