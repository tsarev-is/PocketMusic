using Android.Content;
using Android.Net.Wifi;
using Android.OS;
using AndroidX.Media3.Common;
using Com.Pocketmusic.Playback;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Sync;

namespace PocketMusic.Android.Playback;

/// <summary>
/// A paired computer in the place of the player of the media session: the notification, the lock screen, the headset and the volume keys control it.
/// </summary>
/// <remarks>
/// While the computer plays, the phone stays awake like with music of its own, so that the notification shows what plays there.
/// </remarks>
internal sealed class RemoteOutputSession : IDisposable
{
    private readonly RemotePlayback _remote;
    private readonly Func<IReadOnlyList<long>, IReadOnlyDictionary<long, PlaybackTrack>> _tracks;
    private readonly Func<WindowItem, MediaItem> _item;
    private readonly Func<string, string, string?, MediaItem> _other;
    private readonly Handler _handler;
    private readonly ILogger _logger;
    private readonly PowerManager.WakeLock? _awake;
    private readonly WifiManager.WifiLock? _wifi;
    private readonly Commands _commands;
    private object? _shown;
    private bool _isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RemoteOutputSession"/> class.
    /// </summary>
    /// <param name="context">
    /// The service.
    /// </param>
    /// <param name="remote">
    /// The remote control.
    /// </param>
    /// <param name="tracks">
    /// Reads the tracks of the library.
    /// </param>
    /// <param name="item">
    /// The item of a track with its cover.
    /// </param>
    /// <param name="other">
    /// The item of anything else, by its ID, title and artist.
    /// </param>
    /// <param name="handler">
    /// The thread of the player.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public RemoteOutputSession(Context context, RemotePlayback remote, Func<IReadOnlyList<long>, IReadOnlyDictionary<long, PlaybackTrack>> tracks,
        Func<WindowItem, MediaItem> item, Func<string, string, string?, MediaItem> other, Handler handler, ILogger logger)
    {
        (_remote, _tracks, _item, _other, _handler, _logger) = (remote, tracks, item, other, handler, logger);
        _commands = new(this);
        Player = new(Looper.MainLooper!, _commands);
        _awake = ((PowerManager?)context.GetSystemService(Context.PowerService))?.NewWakeLock(WakeLockFlags.Partial, "PocketMusic:remote");
        _awake?.SetReferenceCounted(false);
#pragma warning disable CA1422 // The mode Media3 itself holds while a stream plays with the screen off.
        _wifi = ((WifiManager?)context.ApplicationContext?.GetSystemService(Context.WifiService))?.CreateWifiLock(global::Android.Net.WifiMode.FullHighPerf, "PocketMusic:remote");
#pragma warning restore CA1422
        _wifi?.SetReferenceCounted(false);
    }

    /// <summary>
    /// Gets the player the session has while a computer plays.
    /// </summary>
    public RemotePlayer Player { get; }

    /// <summary>
    /// Gets the track the item was made of.
    /// </summary>
    public PlaybackTrack? Track { get; private set; }

    /// <summary>
    /// Raised when <see cref="Track"/> was read.
    /// </summary>
    public event Action? TrackRead;

    /// <summary>
    /// Makes the item of the track anew: its cover is there now.
    /// </summary>
    public void Refresh()
    {
        _shown = null;
        Show();
    }

    /// <summary>
    /// Shows what the computer does. Called on the thread of the player.
    /// </summary>
    public void Show()
    {
        if (_isDisposed)
            return;
        var isChosen = _remote.Chosen is not null;
        var state = _remote.State;
        Stay(isChosen && _remote.IsReachable && (state.IsPlaying || state.IsLoading));
        if (!isChosen)
        {
            (_shown, Track) = (null, null);
            return;
        }

        object? key = state.Episode is { } e ? (e.Id, e.Title) : state.Radio is { } r ? (r.Station.Key, r.NowPlaying) : state.Preview is { } p ? p : state.Queue.Current is { } c ? (c.EntryId, c.TrackId) : null;
        if (!Equals(key, _shown))
        {
            _shown = key;
            if (state.Episode is { } episode)
                ShowOther(episode.MediaId, episode.Title, episode.Show, episode.Duration);
            else if (state.Radio is { } radio)
                ShowOther(radio.Station.MediaId, radio.NowPlaying?.Title ?? radio.Station.Name, radio.NowPlaying is { } now ? now.Artist ?? radio.Station.Name : null, 0);
            else if (state.Preview is { } preview)
                ShowOther("preview:" + preview.Ref, preview.Title, preview.Artist, preview.DurationMs ?? 0);
            else if (state.Queue.Current is { } entry)
                _ = ReadAsync(entry, key);
            else
                Player.Show(null, 0, 0);
        }

        Player.UpdateVolume((int)Math.Round(_remote.Volume * RemotePlayer.MaxVolume));
        Player.Update(Math.Max(0, _remote.PositionMs), state.IsPlaying || state.Radio is { Wanted: true }, state.IsLoading, state.Radio is null, state.IsQueueActive, state.Queue.Shuffle, (int)state.Queue.Repeat);
    }

    private void ShowOther(string id, string title, string? artist, long duration)
    {
        Track = null;
        using var item = _other(id, title, artist);
        Player.Show(item, id.GetHashCode(), duration);
    }

    private async Task ReadAsync(QueueEntry entry, object? key)
    {
        try
        {
            var track = await Task.Run(() => _tracks([entry.TrackId]).GetValueOrDefault(entry.TrackId)).ConfigureAwait(false);
            _handler.Post(() =>
            {
                if (_isDisposed || !Equals(key, _shown) || track?.Path is null)
                    return;
                Track = track;
                using var item = _item(new(entry, track));
                Player.Show(item, entry.EntryId, track.DurationMs ?? 0);
                Show();
                TrackRead?.Invoke();
            });
        }
        catch (Exception exception) when (exception is not System.OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The track of the computer could not be read.");
        }
    }

    private void Stay(bool isAwake)
    {
        if (isAwake)
        {
            if (_awake is { IsHeld: false })
                _awake.Acquire();
            if (_wifi is { IsHeld: false })
                _wifi.Acquire();
            return;
        }

        if (_awake is { IsHeld: true })
            _awake.Release();
        if (_wifi is { IsHeld: true })
            _wifi.Release();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _isDisposed = true;
        Stay(false);
        Player.Release();
        Player.Dispose();
        _commands.Dispose();
        _awake?.Dispose();
        _wifi?.Dispose();
    }

    private sealed class Commands(RemoteOutputSession session) : Java.Lang.Object, RemotePlayer.IRemoteCommands
    {
        private RemotePlayback Remote => session._remote;

        public void Play() => Do(Remote.Play);

        public void Pause() => Do(Remote.Pause);

        public void Next() => Do(Remote.Next);

        public void Previous() => Do(Remote.Previous);

        public void Seek(long positionMs) => Do(() => Remote.SeekTo(positionMs));

        public void SetShuffle(bool enabled) => Do(() => Remote.SetShuffle(enabled));

        public void SetRepeat(int repeat) => Do(() => Remote.SetRepeatAsync((RepeatMode)repeat));

        public void SetVolume(int volume) => Do(() => Remote.SetVolumeAsync((double)volume / RemotePlayer.MaxVolume));

        // A command of the session that was on its way when the phone took the music back is not one for the phone.
        private void Do(Func<Task> command)
        {
            if (Remote.Chosen is not null)
                _ = RunAsync(command);
        }

        private async Task RunAsync(Func<Task> command)
        {
            try
            {
                await command().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not System.OutOfMemoryException)
            {
                session._logger.LogWarning(exception, "A command for the computer failed.");
            }
        }
    }
}
