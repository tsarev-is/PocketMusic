using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback.Journal;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The preview of a network copy: the stream plays in the main player while the queue before it stays saved. While a preview plays the
/// logical queue and its saved copy in the database are untouched, the window of the native player is empty, nothing is written to the
/// listening journal, and the checkpoints stop; leaving the preview installs the saved queue again.
/// </summary>
public sealed partial class PlaybackCoordinator
{
    private PreviewSession? _preview;

    private sealed record PreviewSession(PreviewItem Item, long PositionMs, bool WasPlaying, PlaybackQueue Queue, bool Ended)
    {
        public PreviewInfo Info => new(Item.Ref, Item.Title, Item.Artist, Item.DurationMs);
    }

    /// <summary>
    /// Gets whether a preview plays.
    /// </summary>
    public bool IsPreviewing => _preview is not null;

    /// <summary>
    /// Checks the address of a stream before the player opens it; a stream that fails the check is reported as a failed preview.
    /// </summary>
    public Func<string, bool>? PreviewAddressPolicy { get; set; }

    /// <summary>
    /// Saves the queue, the position and whether the music played, and plays the stream. A second preview keeps the first snapshot.
    /// </summary>
    /// <param name="item">
    /// The stream.
    /// </param>
    public void StartPreview(PreviewItem item)
    {
        if (_player is not IPreviewPlayer previewer || PreviewAddressPolicy?.Invoke(item.StreamUrl) == false)
        {
            Notify(PlaybackMessageKind.PreviewFailed);
            return;
        }

        // A preview of a found copy ends a station; the queue of tracks is what it gives back.
        LeaveEpisode(restore: true);
        LeaveRadio(restore: true);

        OnMediaTransition();
        if (_preview is null)
        {
            var position = PositionMs;
            var playing = _player.WantsPlayback;
            if (_journal?.HasOpenEvent == true)
                _journal.Stopped(StopReason.Stop, position);
            LeaveRefillWait(position);
            _position = position;
            Save(writeQueue: true);
            _preview = new PreviewSession(item, position, playing, _queue, _ended);
            _window = PlaybackWindow.Empty;
            _reportedSeeks.Clear();
            Fire(_previewMarker?.SetAsync(position, playing));
        }
        else
        {
            _preview = _preview with { Item = item };
        }

        // A fragment of a track never loops, whatever the repeat mode of the queue is; restoring the queue sets the mode again.
        _player.SetRepeatOne(false);
        previewer.PlayPreview(item, 0, play: true);
        UpdateTimer();
        Publish();
    }

    /// <summary>
    /// Replaces the stream of the preview that plays, keeping the position (the address expired).
    /// </summary>
    /// <param name="item">
    /// The stream with a fresh address.
    /// </param>
    public void ReplacePreviewStream(PreviewItem item)
    {
        if (_preview is null || _player is not IPreviewPlayer previewer)
            return;
        if (PreviewAddressPolicy?.Invoke(item.StreamUrl) == false)
        {
            OnPreviewError(PlaybackIssue.DecodeFailed);
            return;
        }

        var position = Math.Max(0, _player.PositionMs);
        _preview = _preview with { Item = item };
        previewer.PlayPreview(item, position, _player.WantsPlayback);
        Publish();
    }

    /// <summary>
    /// Leaves the preview.
    /// </summary>
    /// <param name="restore">
    /// <see langword="true"/> to give the saved track, position and queue back, and to play only if the music played before the preview;
    /// <see langword="false"/> when the owner starts another playback, which wins.
    /// </param>
    public void EndPreview(bool restore = true)
    {
        if (_preview is not { } session)
            return;
        _preview = null;
        Fire(_previewMarker?.ClearAsync());
        if (restore)
        {
            StartCurrent(session.PositionMs, !session.Ended && session.WasPlaying && _player.WantsPlayback);
            _ended |= session.Ended && _queue.Current is not null;
            Save(writeQueue: _queue != session.Queue, skipResumePoint: session.Ended);
        }
        else
        {
            _position = session.PositionMs;
            _ended |= session.Ended && _queue.Current is not null;
            _player.Pause();
        }

        UpdateTimer();
        Publish();
    }

    // The preview has played to its end. The timer «до конца трека» ends with it: the queue comes back paused at its own place, and the track
    // that waited in it did not play to its end.
    private void FinishPreview()
    {
        if (_timer.Choice == SleepChoice.EndOfTrack)
        {
            _player.Pause();
            UpdateTimer(trackEnded: true);
        }

        EndPreview(restore: true);
    }

    /// <summary>
    /// Ends a preview, an episode or a station and gives the queue of tracks back: a command for the queue does it first.
    /// </summary>
    internal void LeavePreview()
    {
        EndPreview(restore: true);
        LeaveEpisode(restore: true);
        LeaveRadio(restore: true);
    }

    private void DropPreview()
    {
        EndPreview(restore: false);
        LeaveEpisode(restore: false);
        LeaveRadio(restore: false);
    }

    private void PlayPreviewState(bool play)
    {
        if (play)
        {
            _player.Play();
        }
        else
        {
            _focus.Observe(false, false);
            _transientFocusLoss = false;
            _player.Pause();
        }

        Publish();
    }

    private void SeekPreview(long positionMs)
    {
        _player.Seek(Math.Max(0, _player.CurrentIndex), Math.Clamp(positionMs, 0, _player.DurationMs ?? long.MaxValue));
        Publish();
    }

    private void OnPreviewError(PlaybackIssue issue)
    {
        if (issue == PlaybackIssue.StreamExpired)
        {
            // The caller resolves the address once more; the saved queue stays untouched until it gives up.
            Notify(PlaybackMessageKind.PreviewStreamExpired);
            return;
        }

        Notify(issue == PlaybackIssue.StreamRestricted ? PlaybackMessageKind.PreviewRestricted : PlaybackMessageKind.PreviewFailed);
        EndPreview(restore: true);
    }

    private void Fire(Task? task)
    {
        task?.ContinueWith(
            t => _log.LogError(t.Exception, "Could not save player session state"),
            TaskContinuationOptions.OnlyOnFaulted);
    }
}
