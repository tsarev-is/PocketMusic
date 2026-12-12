using PocketMusic.Core.InternetRadio;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The state of the station that plays.
/// </summary>
public enum RadioStatus
{
    /// <summary>
    /// The stream is being opened.
    /// </summary>
    Connecting,

    /// <summary>
    /// «В эфире»: the stream sounds.
    /// </summary>
    OnAir,

    /// <summary>
    /// The owner paused the station: nothing is requested from its server.
    /// </summary>
    Paused,

    /// <summary>
    /// The stream broke off: the app reconnects after a pause.
    /// </summary>
    Reconnecting,

    /// <summary>
    /// «Станция недоступна»: the reconnections failed or the server refused; nothing is requested until «Повторить».
    /// </summary>
    Unavailable,

    /// <summary>
    /// «Нет сети»: the station goes on when the network comes back, unless the owner paused it.
    /// </summary>
    NoNetwork,

    /// <summary>
    /// «Радио только по Wi-Fi»: the phone is on a mobile network and the owner allowed radio on Wi-Fi only.
    /// </summary>
    WifiOnly,
}

/// <summary>
/// What the screens know about the station of the player.
/// </summary>
/// <param name="Station">
/// The station.
/// </param>
/// <param name="Status">
/// Its state.
/// </param>
/// <param name="NowPlaying">
/// The track the station says it plays.
/// </param>
/// <param name="CanSkip">
/// Whether «следующий» and «предыдущий» have a favourite station to go to.
/// </param>
/// <param name="Wanted">
/// Whether the owner wants the station to sound, also while it connects or waits for the network: the play button shows a pause then.
/// </param>
public sealed record RadioInfo(RadioStation Station, RadioStatus Status, IcyTitle? NowPlaying, bool CanSkip, bool Wanted = false);

/// <summary>
/// The part of the platform player that plays a station.
/// </summary>
public interface IRadioPlayer
{
    /// <summary>
    /// Replaces the timeline with the live stream of the station and opens it.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <param name="generation">
    /// The number of this stream; the songs it announces come back with it.
    /// </param>
    void PlayRadio(RadioStation station, long generation);

    /// <summary>
    /// Releases the stream: no request goes to the server of the station after this.
    /// </summary>
    void StopRadio();

    /// <summary>
    /// Shows the station and its track on the lock screen and in the notification.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <param name="title">
    /// The track, or <see langword="null"/>.
    /// </param>
    void ShowRadioTitle(RadioStation station, IcyTitle? title);
}

/// <summary>
/// What the player needs around a station: the consent and the allowance of its server, the recent stations, the network setting.
/// </summary>
public interface IRadioHost
{
    /// <summary>
    /// Takes the consent «Интернет-радио» that is stored now and allows the server of the station.
    /// </summary>
    /// <param name="station">
    /// The station about to play.
    /// </param>
    /// <param name="reconnect">
    /// Whether this is an automatic reconnection of the same start (after a break or the network coming back): it stays one row of the journal.
    /// </param>
    /// <returns>
    /// <see langword="false"/> without the consent: the stream must not be opened.
    /// </returns>
    bool Open(RadioStation station, bool reconnect);

    /// <summary>
    /// Forbids the server of the station again.
    /// </summary>
    void Close();

    /// <summary>
    /// Notes that the station started: «Недавние» and the station to restore after the process is unloaded.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    void Played(RadioStation station);

    /// <summary>
    /// Forgets the station of the player: the queue of tracks plays again.
    /// </summary>
    void Ended();

    /// <summary>
    /// Whether the owner allowed radio on Wi-Fi only («Радио только по Wi-Fi»).
    /// </summary>
    bool WifiOnly { get; }
}

/// <summary>
/// Plays stations in the main player from the screens of the app.
/// </summary>
public interface IRadioPlayback
{
    /// <summary>
    /// Saves the queue of tracks and plays the station; «следующий» and «предыдущий» step through the favourite stations.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <returns>
    /// A task that completes when the command is sent.
    /// </returns>
    Task StartRadio(RadioStation station);

    /// <summary>
    /// Leaves the station and gives the queue of tracks back paused.
    /// </summary>
    /// <returns>
    /// A task that completes when the command is sent.
    /// </returns>
    Task EndRadio();
}
