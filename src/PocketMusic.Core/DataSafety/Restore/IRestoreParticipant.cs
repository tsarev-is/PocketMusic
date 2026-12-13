using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Scanning;

namespace PocketMusic.Core.DataSafety.Restore;

/// <summary>
/// A part of the app that must let go of the database while it is replaced: playback (stop, clear the saved queue), the
/// scanner, the publication queue. Called in registration order before the switch and in reverse order after it.
/// </summary>
public interface IRestoreParticipant
{
    /// <summary>
    /// Stops using the database.
    /// </summary>
    /// <returns>
    /// A task that completes when the participant no longer touches the database.
    /// </returns>
    Task BeforeSwitchAsync();

    /// <summary>
    /// Starts using the database again.
    /// </summary>
    /// <param name="switched">
    /// Whether the restored database is now in place; <see langword="false"/> when the restore failed and the old one stays.
    /// </param>
    /// <returns>
    /// A task that completes when the participant is working again.
    /// </returns>
    Task AfterSwitchAsync(bool switched);
}

/// <summary>
/// Pauses the publication queue during a restore.
/// </summary>
public sealed class PublishQueueRestoreParticipant : IRestoreParticipant
{
    private readonly PublishQueue _queue;
    private readonly PublishJournal _journal;

    /// <summary>
    /// Creates the participant.
    /// </summary>
    /// <param name="queue">
    /// The queue.
    /// </param>
    /// <param name="journal">
    /// The journal whose reserved paths are loaded again from the installed database.
    /// </param>
    public PublishQueueRestoreParticipant(PublishQueue queue, PublishJournal journal)
    {
        _queue = queue;
        _journal = journal;
    }

    /// <inheritdoc />
    public Task BeforeSwitchAsync()
    {
        return _queue.PauseAsync();
    }

    /// <inheritdoc />
    public async Task AfterSwitchAsync(bool switched)
    {
        try
        {
            if (switched)
            {
                await _journal.ReloadReservationsAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _queue.Resume();
        }
    }
}

/// <summary>
/// Pauses the scanner during a restore and scans again after it: files the restored database does not know become tracks.
/// </summary>
public sealed class ScannerRestoreParticipant : IRestoreParticipant
{
    private readonly ILibraryScanner _scanner;

    /// <summary>
    /// Creates the participant.
    /// </summary>
    /// <param name="scanner">
    /// The scanner.
    /// </param>
    public ScannerRestoreParticipant(ILibraryScanner scanner)
    {
        _scanner = scanner;
    }

    /// <inheritdoc />
    public Task BeforeSwitchAsync()
    {
        return _scanner.PauseAsync();
    }

    /// <inheritdoc />
    public Task AfterSwitchAsync(bool switched)
    {
        _scanner.Resume();
        return switched ? _scanner.RequestScanAsync(ScanScope.Full) : Task.CompletedTask;
    }
}

/// <summary>
/// What the playback service offers to a restore: stop the sound and empty the queue, live and saved.
/// </summary>
public interface IPlaybackReset
{
    /// <summary>
    /// Stops playback and clears the queue; the saved queue goes with it.
    /// </summary>
    /// <returns>
    /// A task that completes when nothing is playing and the queue is empty.
    /// </returns>
    Task StopAndClearQueueAsync();
}

/// <summary>
/// Stops playback before the database is replaced, so that the queue that is empty afterwards is the one the owner sees.
/// Without a playback service registered it does nothing.
/// </summary>
public sealed class PlaybackRestoreParticipant : IRestoreParticipant
{
    private readonly IReadOnlyList<IPlaybackReset> _playback;

    /// <summary>
    /// Creates the participant.
    /// </summary>
    /// <param name="playback">
    /// The playback services that must stop.
    /// </param>
    public PlaybackRestoreParticipant(IEnumerable<IPlaybackReset> playback)
    {
        _playback = playback.ToList();
    }

    /// <inheritdoc />
    public async Task BeforeSwitchAsync()
    {
        foreach (var playback in _playback)
        {
            await playback.StopAndClearQueueAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task AfterSwitchAsync(bool switched)
    {
        return Task.CompletedTask;
    }
}
