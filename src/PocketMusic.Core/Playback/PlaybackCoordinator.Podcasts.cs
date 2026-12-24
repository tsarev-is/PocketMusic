using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Podcasts;

namespace PocketMusic.Core.Playback;

public interface IPodcastPlayback
{
    Task StartEpisode(string id, PodcastSegment segment);
    Task EpisodeSpeed(int tenths);
    Task ResetEpisode(string id);
}

public enum PodcastSegment { New, Continue, Show, Downloads }

public interface IEpisodePlayer
{
    bool OpenEpisode(Episode episode, long position, bool local);
    void SetSpeed(int tenths);
    void CloseEpisode();

    /// <summary>
    /// Why YouTube does not give the audio of the open episode; <see langword="null"/> for any other failure.
    /// </summary>
    VideoFailure? EpisodeFailure => null;

    /// <summary>
    /// Whether the open episode has ended because its file is another one now: it goes on when it is opened anew at its time.
    /// </summary>
    bool HasEpisodeChanged => false;
}

public sealed partial class PlaybackCoordinator
{
    public PodcastStore? Podcasts { get; set; }
    private Queue<Episode> _upcoming = new();
    private Episode? _episode;
    private long _checkpoint;
    private Task<bool>? _episodeCheckpoint;
    private long _episodePosition;
    private bool _episodeOpen;

    // Where the episode was last opened anew for a changed file; it is not opened twice at one place.
    private long? _reopenedAt;

    private bool _streaming;

    public void StartEpisode(Episode episode, IEnumerable<Episode>? remaining = null, bool restore = false)
    {
        if (_player is not IEpisodePlayer)
            return;
        if (_episode is null)
        {
            DropPreview();
            OnMediaTransition();
            _position = PositionMs;
            _journal?.Stopped(StopReason.Stop, _position);
            LeaveRefillWait(_position);
            Save(writeQueue: true);
            _window = PlaybackWindow.Empty;
            _reportedSeeks.Clear();
            _player.SetRepeatOne(false);
            _player.Pause();
        }
        else if (_episodeOpen)
            CloseEpisode();
        _episode = episode;
        _upcoming = new(remaining ?? []);
        _episodePosition = episode.Resume;
        _reopenedAt = null;
        if (restore)
            _player.SetWindow(PlaybackWindow.Empty, 0);
        else
        {
            Fire(Podcasts?.SessionAsync(episode.Id));
            PlayEpisode();
        }
        Publish();
    }

    private void PlayEpisode()
    {
        if (_episode is not { } episode || _player is not IEpisodePlayer player)
            return;
        _episode = episode = Podcasts?.WithDownload(episode) ?? episode;
        _streaming = !episode.Downloaded;
        _checkpoint = _clock.GetTimestamp();
        _episodeOpen = player.OpenEpisode(episode, _episodePosition, !_streaming);
        if (_episodeOpen)
            player.SetSpeed(episode.Speed);
        else
        {
            _player.Pause();
            Notify(episode.Video is null ? PlaybackMessageKind.EpisodeFailed : PlaybackMessageKind.VideosOff);
        }
        Publish();
    }

    private static PlaybackMessageKind MessageOf(VideoFailure failure) => failure switch
    {
        VideoFailure.Gone => PlaybackMessageKind.VideoGone,
        VideoFailure.Private => PlaybackMessageKind.VideoPrivate,
        VideoFailure.AgeRestricted => PlaybackMessageKind.VideoAgeRestricted,
        VideoFailure.RegionRestricted => PlaybackMessageKind.VideoRegionRestricted,
        VideoFailure.MembersOnly => PlaybackMessageKind.VideoMembersOnly,
        VideoFailure.NotOver => PlaybackMessageKind.VideoNotOver,
        VideoFailure.Refused => PlaybackMessageKind.VideoRefused,
        _ => PlaybackMessageKind.EpisodeFailed,
    };

    public void DownloadsChanged(IReadOnlyDictionary<string, string> paths)
    {
        if (_episode is not { } item)
            return;
        _episode = item with { FilePath = paths.GetValueOrDefault(item.Id) };
        _upcoming = new(_upcoming.Select(next => next with { FilePath = paths.GetValueOrDefault(next.Id) }));
        Publish();
    }

    /// <summary>
    /// The owner removed a subscription. Its episode that is open plays to its end; the ones that wait after it have gone, and one that is not
    /// open is not asked for any more.
    /// </summary>
    /// <param name="show">
    /// The subscription.
    /// </param>
    public void PodcastRemoved(long show)
    {
        _upcoming = new(_upcoming.Where(next => next.PodcastId != show));
        if (_episode is null)
            return;
        if (_episode.PodcastId == show && !_episodeOpen)
            LeaveEpisode(true);
        else
            Publish();
    }

    // The news that a subscription was removed comes later than the removal itself: whatever opens an episode or goes on to one asks here.
    private bool IsHere(Episode? episode) => episode is not null && Podcasts?.Has(episode) != false;

    /// <summary>
    /// The app is closed: the open stream ends, and nothing looks for its address any more. The next press opens it at its place.
    /// </summary>
    public void SuspendEpisode()
    {
        if (!_episodeOpen || !_streaming)
            return;
        CloseEpisode();
        if (IsHere(_episode))
            Publish();
        else
            LeaveEpisode(true);
    }

    private void OnEpisodeError(PlaybackIssue issue)
    {
        var player = _player as IEpisodePlayer;
        var (failure, hasChanged, goesOn) = (player?.EpisodeFailure, player?.HasEpisodeChanged == true, _player.WantsPlayback);
        CloseEpisode();
        // One whose subscription was removed played only as long as its stream lasted.
        var isHere = IsHere(_episode);
        if (isHere && hasChanged && _reopenedAt != _episodePosition)
        {
            _reopenedAt = _episodePosition;
            // One that is paused is opened by the next press.
            if (goesOn)
                PlayEpisode();
            else
                Publish();
            return;
        }
        _player.Pause();
        Publish();
        Notify(failure is { } reason ? MessageOf(reason)
            : issue == PlaybackIssue.NetworkLost ? PlaybackMessageKind.EpisodeOffline : PlaybackMessageKind.EpisodeFailed);
        if (!isHere)
            LeaveEpisode(true);
    }

    private void ResumeEpisode()
    {
        if (_episode is not { } episode)
            return;
        if (_episodeOpen && !_player.WantsPlayback)
        {
            _episode = Podcasts?.WithDownload(episode) ?? episode;
            if (_streaming && _episode.Downloaded)
            {
                CloseEpisode();
                _episodePosition = Math.Max(0, _episodePosition - 3000);
            }
            else
                SeekTo(Math.Max(0, PositionMs - 3000));
        }
        if (_episodeOpen)
            _player.Play();
        else
            PlayEpisode();
        Publish();
    }

    public void ResetEpisode(string id)
    {
        _upcoming = new(_upcoming.Select(item => item.Id == id ? item with { Position = 0, Played = false } : item));
        if (_episode is not { } current || current.Id != id)
            return;
        _episode = current with { Position = 0, Played = false };
        _episodePosition = 0;
        if (_episodeOpen)
            _player.Seek(0, 0);
        _checkpoint = _clock.GetTimestamp();
        Publish();
    }

    /// <summary>
    /// The place in an episode came from another device, where it was listened to later. One that does not sound here goes on from there.
    /// </summary>
    /// <param name="moved">
    /// The episode with its new place.
    /// </param>
    public void EpisodeMoved(Episode moved)
    {
        _upcoming = new(_upcoming.Select(item => item.Id == moved.Id ? item with { Position = moved.Position, Played = moved.Played } : item));
        if (_episode is not { } current || current.Id != moved.Id || _episodeOpen && _player.WantsPlayback)
            return;
        // One that was heard to its end begins anew.
        var place = moved.Resume == 0 ? 0 : moved.Position;
        _episode = current with { Position = place, Played = moved.Played };
        (_episodePosition, _reopenedAt) = (moved.Resume, null);
        if (_episodeOpen)
            _player.Seek(0, place);
        _checkpoint = _clock.GetTimestamp();
        Publish();
    }

    public void EpisodeSpeed(int tenths)
    {
        if (_episode is not { } item || tenths is < 8 or > 20)
            return;
        _episode = item with { Speed = tenths };
        if (_episodeOpen)
            ((IEpisodePlayer)_player).SetSpeed(tenths);
        _upcoming = new(_upcoming.Select(next => next.PodcastId == item.PodcastId ? next with { Speed = tenths } : next));
        Fire(Podcasts?.SpeedAsync(item.PodcastId, tenths));
        Publish();
    }

    private void CheckpointEpisode(bool force, bool ended = false, string? next = null)
    {
        if (_episode is not { } item || !_episodeOpen)
            return;
        var duration = _player.DurationMs is > 0 and { } measured ? measured : item.Duration;
        var position = ended && duration > 0 ? duration : PositionMs;
        // It plays on after it was opened anew: another change at that place is not the same one.
        if (position > _reopenedAt + 1000)
            _reopenedAt = null;
        var played = ended || duration > 0 && position >= duration * .95;
        // Nothing was listened to since it was written down: the time of that would beat what was listened to on another device meanwhile.
        if (!ended && next is null && _episodeCheckpoint is null or { IsCompletedSuccessfully: true, Result: true }
            && position > 0 && position == item.Position && duration == item.Duration && (item.Played || !played))
            return;
        if (!force && !(played && !item.Played) && _clock.GetElapsedTime(_checkpoint) < TimeSpan.FromSeconds(10))
            return;
        _checkpoint = _clock.GetTimestamp();
        _episodePosition = position;
        _episode = item with { Played = played || item.Played, Position = position, Duration = duration };
        if (Podcasts is { } store)
        {
            _episodeCheckpoint = SaveCore(() => store.ProgressAsync(item, position, played, measured: _player.DurationMs is > 0 ? duration : null, next: next));
        }
    }

    private void CloseEpisode(bool ended = false, string? next = null)
    {
        CheckpointEpisode(true, ended, next);
        // What waits after it is not a stream yet, and may be a file.
        _episodeOpen = _streaming = false;
        ((IEpisodePlayer)_player).CloseEpisode();
    }

    private void FinishEpisode()
    {
        if (!_episodeOpen)
            return;

        // The end is told also when the owner moved a paused episode to it: the next one then waits too.
        var goesOn = _player.WantsPlayback;
        Episode? next = null;
        if (_timer.Choice != SleepChoice.EndOfTrack)
            while (_upcoming.TryDequeue(out next) && !IsHere(next)) { }
        // One write: a restart finds either the end of this episode with the next one, or neither.
        CloseEpisode(true, next?.Id);
        _player.Pause();
        UpdateTimer(trackEnded: true);
        if (next is not null)
            StartEpisode(next, _upcoming, restore: !goesOn);
        else if (!IsHere(_episode))
            LeaveEpisode(true);
        else
        {
            _episodePosition = 0;
            Publish();
        }
    }

    /// <summary>
    /// Ends the streams of the podcasts after the owner took their permission back.
    /// </summary>
    /// <param name="videosOnly">
    /// Only the ones of YouTube: it was switched off, and the podcasts are still allowed.
    /// </param>
    public void RevokePodcasts(bool videosOnly = false)
    {
        _upcoming = new(_upcoming.Where(item => item.Downloaded || videosOnly && item.Video is null));
        if (_episode is not null && (!videosOnly || _episode.Video is not null) && (_streaming || !_episodeOpen && !_episode.Downloaded))
        {
            if (_episode.Downloaded && _episodeOpen && !_player.WantsPlayback)
            {
                CloseEpisode();
                _streaming = false;
                _episodePosition = Math.Max(0, _episodePosition - 3000);
                Publish();
            }
            else
                LeaveEpisode(true);
        }
    }

    private void LeaveEpisode(bool restore)
    {
        if (_episode is null)
            return;
        CloseEpisode();
        _episode = null;
        _upcoming.Clear();
        Fire(Podcasts?.SessionAsync(null));
        if (restore)
        {
            BringBackPaused();
            Publish();
        }
    }
}

public static class EpisodeQueue
{
    public static IEnumerable<Episode> For(IEnumerable<Episode> items, PodcastSegment segment, long show = 0) =>
        items.Where(item => segment switch
        {
            PodcastSegment.Show => item.PodcastId == show,
            PodcastSegment.Downloads => item.Downloaded,
            PodcastSegment.Continue => !item.Played && item.Position > 0,
            _ => item.IsNew,
        }).OrderByDescending(item => item.Published);
}
