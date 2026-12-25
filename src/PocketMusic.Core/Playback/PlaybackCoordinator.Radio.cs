using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.InternetRadio;

namespace PocketMusic.Core.Playback;

/// <summary>
/// A radio station in the main player. Like a preview, the stream replaces the native
/// window while the queue of tracks stays saved, and nothing about it reaches the listening journal, the resume points or the
/// recommendations. «следующий» and «предыдущий» step through the favourite stations; there is no seeking. A broken stream is opened
/// again after 2, 5 and 10 seconds, then the station is «недоступна» until «Повторить»; without a network it waits for the network.
/// </summary>
public sealed partial class PlaybackCoordinator
{
    private static readonly TimeSpan[] RadioRetries = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    private RadioSession? _radio;
    private long _radioGeneration;
    private IReadOnlyList<RadioStation> _radioFavorites = [];
    private bool _networkConnected = true;
    private bool _networkUnmetered = true;

    private sealed class RadioSession(RadioStation station)
    {
        public RadioStation Station { get; } = station;

        public RadioStatus Status { get; set; } = RadioStatus.Connecting;

        public IcyTitle? NowPlaying { get; set; }

        // Whether the owner wants the station to sound: a pause clears it, and only then the network coming back starts nothing.
        public bool Wanted { get; set; } = true;

        // How many reconnections were scheduled since the stream last sounded.
        public int Failures { get; set; }

        public long? RetryFrom { get; set; }

        public TimeSpan RetryDelay { get; set; }

        // Whether the server of the station is allowed and its stream given to the player.
        public bool Open { get; set; }

        // The number of the stream given to the player: the song a stream announced counts only for the stream that is open now.
        public long Generation { get; set; }

        // Whether the station sounded and went to «Недавние»: a start that never sounds leaves no trace.
        public bool Recorded { get; set; }
    }

    /// <summary>
    /// The consent, the allowance of the station servers and the recent stations; without it a station plays with no checks (tests).
    /// </summary>
    public IRadioHost? RadioHost { get; set; }

    /// <summary>
    /// Gets whether a station is in the player.
    /// </summary>
    public bool IsRadio => _radio is not null;

    private RadioInfo? RadioState => _radio is { } radio
        ? new RadioInfo(radio.Station, radio.Status, radio.NowPlaying, NextStation(radio.Station, 1) is not null, radio.Wanted)
        : null;

    /// <summary>
    /// Plays a station. The queue of tracks, its position and modes stay saved; the first station leaves the listening journal closed.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <param name="favorites">
    /// The favourite stations, for «следующий» and «предыдущий»; the known ones when <see langword="null"/>.
    /// </param>
    public void StartRadio(RadioStation station, IReadOnlyList<RadioStation>? favorites = null)
    {
        LeaveEpisode(restore: false);
        if (_player is not IRadioPlayer)
            return;
        if (favorites is not null)
            _radioFavorites = favorites;
        if (_radio is null)
        {
            EndPreview(restore: false);
            OnMediaTransition();
            var position = PositionMs;
            if (_journal?.HasOpenEvent == true)
                _journal.Stopped(StopReason.Stop, position);
            LeaveRefillWait(position);
            _position = position;
            Save(writeQueue: true);
            _player.Pause();
            _window = PlaybackWindow.Empty;
            _reportedSeeks.Clear();
            _player.SetRepeatOne(false);
            // A station has no end of a track to stop at.
            if (_timer.Choice == SleepChoice.EndOfTrack)
            {
                _timer.Set(SleepChoice.Off);
                _player.SetPauseAtEnd(false);
            }
        }
        else
        {
            CloseRadioStream();
        }

        _radio = new RadioSession(station) { Generation = _radioGeneration };
        OpenRadio();
        UpdateTimer();
        Publish();
    }

    /// <summary>
    /// Puts the station the player held before the process was unloaded back, paused: the stream is opened only by «Играть».
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <param name="favorites">
    /// The favourite stations; the known ones when <see langword="null"/>.
    /// </param>
    public void RestoreRadio(RadioStation station, IReadOnlyList<RadioStation>? favorites = null)
    {
        if (_player is not IRadioPlayer)
            return;
        _radioFavorites = favorites ?? _radioFavorites;
        _player.Pause();
        if (!_window.Items.IsEmpty)
            Install(PlaybackWindow.Empty, 0, reset: true);
        _window = PlaybackWindow.Empty;
        _radio = new RadioSession(station) { Status = RadioStatus.Paused, Wanted = false };
        Publish();
    }

    /// <summary>
    /// Replaces the favourite stations that «следующий» and «предыдущий» step through.
    /// </summary>
    /// <param name="favorites">
    /// The favourite stations in the owner's order.
    /// </param>
    public void SetRadioFavorites(IReadOnlyList<RadioStation> favorites)
    {
        _radioFavorites = favorites;
        if (_radio is not null)
            Publish();
    }

    /// <summary>
    /// Leaves the station: its stream is released at once and the queue of tracks comes back paused («Интернет-радио» was switched off).
    /// </summary>
    public void EndRadio() => LeaveRadio(restore: true);

    /// <summary>
    /// Takes the track the stream of the station announced.
    /// </summary>
    /// <param name="title">
    /// The track, or <see langword="null"/> when the station plays none it names.
    /// </param>
    /// <param name="generation">
    /// The number of the stream that announced it; a song of a stream that is already closed is dropped.
    /// </param>
    public void OnRadioTitle(IcyTitle? title, long? generation = null)
    {
        if (_radio is not { Open: true } radio || generation is { } number && number != radio.Generation || radio.NowPlaying == title)
            return;
        radio.NowPlaying = title;
        (_player as IRadioPlayer)?.ShowRadioTitle(radio.Station, title);
        Publish();
    }

    /// <summary>
    /// Takes the state of the network: a station waits for it, and stops on a mobile network when radio is allowed on Wi-Fi only.
    /// </summary>
    /// <param name="connected">
    /// Whether the phone has a network.
    /// </param>
    /// <param name="unmetered">
    /// Whether the network is Wi-Fi (not metered).
    /// </param>
    public void OnNetworkChanged(bool connected, bool unmetered)
    {
        var changed = _networkConnected != connected || _networkUnmetered != unmetered;
        _networkConnected = connected;
        _networkUnmetered = unmetered;
        if (!changed || _radio is not { Wanted: true } radio)
            return;

        if (radio.Status is RadioStatus.NoNetwork or RadioStatus.WifiOnly)
        {
            // The network came back: the same start of the station goes on, one entry of the journal.
            radio.Failures = 0;
            OpenRadio(reconnect: radio.Status == RadioStatus.NoNetwork);
        }
        else if (radio.Status is RadioStatus.Connecting or RadioStatus.OnAir or RadioStatus.Reconnecting && !AllowsRadio(out var status))
        {
            CloseRadioStream();
            radio.Status = status;
        }

        Publish();
    }

    private void LeaveRadio(bool restore)
    {
        if (_radio is null)
            return;
        CloseRadioStream();
        _radio = null;
        RadioHost?.Ended();
        if (restore)
        {
            BringBackPaused();
            Save();
        }
        else
        {
            _player.Pause();
        }

        UpdateTimer();
        Publish();
    }

    private void SkipStation(int direction)
    {
        if (_radio is { } radio && NextStation(radio.Station, direction) is { } next)
            StartRadio(next);
    }

    private RadioStation? NextStation(RadioStation current, int direction)
    {
        var favorites = _radioFavorites;
        if (favorites.Count == 0)
            return null;
        var index = -1;
        for (var i = 0; i < favorites.Count; i++)
        {
            if (favorites[i].Key == current.Key)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
            return direction > 0 ? favorites[0] : favorites[^1];
        if (favorites.Count == 1)
            return null;
        return favorites[(index + direction + favorites.Count) % favorites.Count];
    }

    private bool AllowsRadio(out RadioStatus refusal)
    {
        refusal = !_networkConnected ? RadioStatus.NoNetwork : RadioStatus.WifiOnly;
        return _networkConnected && (_networkUnmetered || RadioHost?.WifiOnly != true);
    }

    private void OpenRadio(bool reconnect = false)
    {
        var radio = _radio!;
        radio.RetryFrom = null;
        radio.NowPlaying = null;
        if (!AllowsRadio(out var refusal))
        {
            CloseRadioStream();
            _player.Pause();
            radio.Status = refusal;
            return;
        }

        if (RadioHost is { } host && !host.Open(radio.Station, reconnect))
        {
            CloseRadioStream();
            _player.Pause();
            radio.Status = RadioStatus.Unavailable;
            radio.Wanted = false;
            Notify(PlaybackMessageKind.RadioConsentRequired, radio.Station.Name);
            return;
        }

        radio.Status = radio.Failures > 0 ? RadioStatus.Reconnecting : RadioStatus.Connecting;
        radio.Open = true;
        radio.Generation = ++_radioGeneration;
        ((IRadioPlayer)_player).PlayRadio(radio.Station, radio.Generation);
    }

    private void CloseRadioStream()
    {
        if (_radio is not { Open: true } radio)
            return;
        radio.Open = false;
        (_player as IRadioPlayer)?.StopRadio();
        RadioHost?.Close();
    }

    private void PlayRadioState()
    {
        var radio = _radio!;
        radio.Wanted = true;
        radio.Failures = 0;
        if (radio.Open && radio.Status is RadioStatus.OnAir or RadioStatus.Connecting)
            _player.Play();
        else
        {
            CloseRadioStream();
            OpenRadio();
        }

        UpdateTimer();
        Publish();
    }

    private void PauseRadio()
    {
        var radio = _radio!;
        radio.Wanted = false;
        radio.RetryFrom = null;
        _focus.Observe(false, false);
        _transientFocusLoss = false;
        _player.Pause();
        // A paused station sends nothing to its server: the stream is released and opened again by «Играть».
        CloseRadioStream();
        if (radio.Status is not RadioStatus.Unavailable)
            radio.Status = RadioStatus.Paused;
        UpdateTimer();
        Publish();
    }

    private void ObserveRadio()
    {
        var radio = _radio!;
        if (_player.IsPlaying && radio.Open)
        {
            radio.Status = RadioStatus.OnAir;
            radio.Failures = 0;
            if (!radio.Recorded)
            {
                radio.Recorded = true;
                RadioHost?.Played(radio.Station);
            }
        }
        else if (!_player.WantsPlayback && radio.Wanted && radio.Open && !_transientFocusLoss &&
                 radio.Status is RadioStatus.OnAir or RadioStatus.Connecting or RadioStatus.Reconnecting)
        {
            // The system paused the stream (the headphones were unplugged): it is the owner's pause.
            radio.Wanted = false;
            CloseRadioStream();
            radio.Status = RadioStatus.Paused;
        }
    }

    private void OnRadioError(PlaybackIssue issue)
    {
        var radio = _radio!;
        CloseRadioStream();
        if (!radio.Wanted)
        {
            radio.Status = RadioStatus.Paused;
        }
        else if (issue == PlaybackIssue.StationRefused)
        {
            radio.Status = RadioStatus.Unavailable;
            radio.Failures = 0;
        }
        else if (issue == PlaybackIssue.NetworkLost || !_networkConnected)
        {
            radio.Status = RadioStatus.NoNetwork;
        }
        else if (radio.Failures >= RadioRetries.Length)
        {
            radio.Status = RadioStatus.Unavailable;
            radio.Failures = 0;
        }
        else
        {
            radio.RetryDelay = RadioRetries[radio.Failures];
            radio.RetryFrom = _clock.GetTimestamp();
            radio.Failures++;
            radio.Status = RadioStatus.Reconnecting;
        }

        UpdateTimer();
        Publish();
    }

    private void TickRadio()
    {
        if (_radio is { RetryFrom: { } from } radio && _clock.GetElapsedTime(from) >= radio.RetryDelay)
            OpenRadio(reconnect: true);
    }
}
