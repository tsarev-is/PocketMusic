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
            Notify(PlaybackMessageKind.EpisodeFailed);
        }
        Publish();
    }

    public void DownloadsChanged(IReadOnlyDictionary<string, string> paths)
    {
        if (_episode is not { } item)
            return;
        _episode = item with { FilePath = paths.GetValueOrDefault(item.Id) };
        _upcoming = new(_upcoming.Select(next => next with { FilePath = paths.GetValueOrDefault(next.Id) }));
        Publish();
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
        var played = ended || duration > 0 && position >= duration * .95;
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
            _upcoming.TryDequeue(out next);
        // One write: a restart finds either the end of this episode with the next one, or neither.
        CloseEpisode(true, next?.Id);
        _player.Pause();
        UpdateTimer(trackEnded: true);
        if (next is not null)
            StartEpisode(next, _upcoming, restore: !goesOn);
        else
        {
            _episodePosition = 0;
            Publish();
        }
    }

    public void RevokePodcasts()
    {
        _upcoming = new(_upcoming.Where(item => item.Downloaded));
        if (_episode is not null && (_streaming || !_episodeOpen && !_episode.Downloaded))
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
            _ => !item.Played && item.Position == 0,
        }).OrderByDescending(item => item.Published);
}
