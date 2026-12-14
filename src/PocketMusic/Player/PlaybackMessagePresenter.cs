using PocketMusic.Resources;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// Turns playback messages into snackbars and the mini player's «+N в очереди»: removals and clearing get «Отменить», a missing
/// file «Подробнее», missing queue files «Пересканировать».
/// </summary>
public sealed class PlaybackMessagePresenter : IDisposable
{
    private readonly PlaybackSession _session;
    private readonly SnackbarQueue _snackbars;
    private readonly MiniPlayerViewModel? _miniPlayer;
    private readonly ITrackDetailsPresenter? _details;

    /// <summary>
    /// Creates the presenter and subscribes it.
    /// </summary>
    /// <param name="session">
    /// What plays.
    /// </param>
    /// <param name="snackbars">
    /// The snackbar queue.
    /// </param>
    /// <param name="miniPlayer">
    /// Shows «+N в очереди».
    /// </param>
    /// <param name="details">
    /// Opens «О треке» for «Подробнее».
    /// </param>
    public PlaybackMessagePresenter(PlaybackSession session, SnackbarQueue snackbars, MiniPlayerViewModel? miniPlayer = null,
        ITrackDetailsPresenter? details = null)
    {
        _session = session;
        _snackbars = snackbars;
        _miniPlayer = miniPlayer;
        _details = details;
        _session.Message += OnMessage;

        // The service may have restored a queue with no file left before the screen existed: its offer is shown now.
        if (_session.State.QueueFilesMissing)
        {
            OnMessage(new PlaybackMessage(PlaybackMessageKind.QueueFilesMissing));
        }
        else if (_session.State.Queue.Current is { } current &&
                 _session.State.Unavailable.GetValueOrDefault(current.EntryId) == PlaybackIssue.DecodeFailed)
        {
            OnMessage(new PlaybackMessage(PlaybackMessageKind.DecodeFailed, _session.Current?.Title, current.TrackId));
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _session.Message -= OnMessage;
    }

    private void OnMessage(PlaybackMessage message)
    {
        var playback = _session.Playback;
        switch (message.Kind)
        {
            case PlaybackMessageKind.Added:
                _miniPlayer?.ShowIncrement(Math.Max(1, message.Count));
                break;
            case PlaybackMessageKind.PlayNext:
                _miniPlayer?.ShowIncrement(Math.Max(1, message.Count));
                break;
            case PlaybackMessageKind.Moved:
            // PreviewController handles renewal and reports preview failures.
            case PlaybackMessageKind.PreviewFailed or PlaybackMessageKind.PreviewRestricted or PlaybackMessageKind.PreviewStreamExpired:
                return;
            case PlaybackMessageKind.QueueFilesMissing:
                _snackbars.Show(new SnackbarMessage(PlaybackTexts.Notice(message), ActionLabel: PlaybackTexts.Action(message),
                    Action: () => _ = playback.Rescan()));
                return;
            case PlaybackMessageKind.FileMissing or PlaybackMessageKind.DecodeFailed:
                var trackId = message.TrackId;
                _snackbars.Show(_details is not null && trackId is { } id
                    ? new SnackbarMessage(PlaybackTexts.Notice(message), ActionLabel: PlaybackTexts.Action(message), Action: () => _details.Show(id))
                    : new SnackbarMessage(PlaybackTexts.Notice(message)));
                return;
        }

        _snackbars.Show(message.UndoToken is { } token
            ? new SnackbarMessage(message.Kind == PlaybackMessageKind.Added ? Strings.Queued : PlaybackTexts.Notice(message), new PlaybackUndo(playback, token))
            : new SnackbarMessage(PlaybackTexts.Notice(message)));
    }

    private sealed class PlaybackUndo(IPlaybackService playback, Guid token) : IUndoableOperation
    {
        public void Undo()
        {
            _ = playback.Undo(token);
        }
    }
}
