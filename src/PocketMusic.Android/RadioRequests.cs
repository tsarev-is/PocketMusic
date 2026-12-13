using Com.Pocketmusic.Playback;
using PocketMusic.Core.InternetRadio;

namespace PocketMusic.Android;

/// <summary>
/// The policy of one radio stream, called on the loader threads of Media3 before every request of the stream and every redirect. It is
/// bound to the stream the player was given: once the station is closed or another stream is opened, it refuses everything.
/// </summary>
/// <param name="ticket">
/// The stream that was open when the player got it, or <see langword="null"/> when none was.
/// </param>
internal sealed class RadioRequests(RadioStreamTicket? ticket) : Java.Lang.Object, IRadioStreamPolicy
{
    /// <summary>
    /// Tells whether a redirected request, or a later request of an opening, may leave.
    /// </summary>
    /// <param name="url">
    /// The address of the request.
    /// </param>
    /// <param name="redirect">
    /// Whether the address came from a redirect.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the address is the server of the station and the stream is still open.
    /// </returns>
    public bool Allows(string? url, bool redirect) => url is not null && ticket?.Allows(url, redirect) == true;

    /// <summary>
    /// Asks before the first request of an opening and writes its attempt to the journal.
    /// </summary>
    /// <param name="url">
    /// The address of the request.
    /// </param>
    /// <returns>
    /// A number for <see cref="Opened"/>, or a negative number when the request may not leave.
    /// </returns>
    public long Begin(string? url) => url is null || ticket is null ? -1 : ticket.Begin(url);

    /// <summary>
    /// Completes the attempt from the outcome of the opening.
    /// </summary>
    /// <param name="attempt">
    /// The number <see cref="Begin"/> gave.
    /// </param>
    /// <param name="ok">
    /// Whether the server answered and the stream started to arrive.
    /// </param>
    public void Opened(long attempt, bool ok) => ticket?.Opened(attempt, ok);
}
