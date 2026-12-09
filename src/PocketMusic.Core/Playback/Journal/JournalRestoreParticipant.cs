using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Favorites;

namespace PocketMusic.Core.Playback.Journal;

/// <summary>
/// Quiets listening-journal, Continue, and Favorites persistence and readers while a backup restore swaps <c>library.db</c>,
/// and reloads all cached database state (dangling event recovery, session continuity, resume-point caches, Continue feed,
/// and in-memory ♥ recording and release-group sets) from the newly installed database after the switch.
/// </summary>
public sealed class JournalRestoreParticipant : IRestoreParticipant
{
    private readonly ListeningJournal _journal;
    private readonly ResumePointStore _resumePoints;
    private readonly ContinueService _continueService;
    private readonly FavoritesService _favorites;
    private int _paused;

    /// <summary>
    /// Creates the restore participant coordinating journal, Continue, and Favorites caches.
    /// </summary>
    /// <param name="journal">
    /// Listening journal state machine.
    /// </param>
    /// <param name="resumePoints">
    /// Per-object resume-point store.
    /// </param>
    /// <param name="continueService">
    /// Observable Continue feed service.
    /// </param>
    /// <param name="favorites">
    /// Favorites ♥ service with in-memory sets.
    /// </param>
    public JournalRestoreParticipant(
        ListeningJournal journal,
        ResumePointStore resumePoints,
        ContinueService continueService,
        FavoritesService favorites)
    {
        _journal = journal;
        _resumePoints = resumePoints;
        _continueService = continueService;
        _favorites = favorites;
    }

    /// <inheritdoc />
    public async Task BeforeSwitchAsync()
    {
        _paused = 0;
        await _journal.BeforeRestoreSwitchAsync().ConfigureAwait(false);
        _paused = 1;
        await _resumePoints.BeforeRestoreSwitchAsync().ConfigureAwait(false);
        _paused = 2;
        await _continueService.BeforeRestoreSwitchAsync().ConfigureAwait(false);
        _paused = 3;
        await _favorites.BeforeRestoreSwitchAsync().ConfigureAwait(false);
        _paused = 4;
    }

    /// <inheritdoc />
    public async Task AfterSwitchAsync(bool switched)
    {
        // Only what was paused is resumed (a step that failed holds no lock to give back), and each step is resumed even when
        // the one before it failed.
        var paused = _paused;
        _paused = 0;
        try
        {
            if (paused >= 4)
            {
                await _favorites.AfterRestoreSwitchAsync(switched).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (paused >= 2)
                {
                    _resumePoints.AfterRestoreSwitch(switched);
                }

                if (paused >= 3)
                {
                    await _continueService.AfterRestoreSwitchAsync(switched).ConfigureAwait(false);
                }
            }
            finally
            {
                if (paused >= 1)
                {
                    await _journal.AfterRestoreSwitchAsync(switched).ConfigureAwait(false);
                }
            }
        }
    }
}
