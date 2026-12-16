using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// The moments that belong to nobody: the app is not on the screen, no music plays and the network costs nothing. Only then music is received ahead.
/// </summary>
/// <param name="presence">
/// Whether the app is on the screen.
/// </param>
/// <param name="playing">
/// Whether music plays.
/// </param>
/// <param name="network">
/// The network.
/// </param>
public sealed class BackgroundCalm(AppPresence presence, IPlayingTracks playing, INetworkStatus network)
{
    /// <summary>
    /// Whether it is such a moment.
    /// </summary>
    public bool IsCalm => Is(OwnerRun.IsAsked, tariffFree: false);

    /// <summary>
    /// Whether it is such a moment on a Wi-Fi without a tariff: the condition the system keeps for a job that asks for an unmetered network,
    /// for work that runs in a job without that condition.
    /// </summary>
    public bool IsTariffFreeCalm => Is(OwnerRun.IsAsked, tariffFree: true);

    // The owner who starts the work by hand looks at the app at that moment.
    private bool Is(bool asked, bool tariffFree) => (asked || !presence.IsVisible) && !playing.IsPlaying && network is { IsConnected: true, IsUnmetered: true } &&
        (!tariffFree || network.IsTariffFree);

    /// <summary>
    /// Follows the calm for one piece of work.
    /// </summary>
    /// <param name="token">
    /// Ends the work for another reason.
    /// </param>
    /// <param name="tariffFree">
    /// Whether the calm also needs a Wi-Fi without a tariff (<see cref="IsTariffFreeCalm"/>).
    /// </param>
    /// <returns>
    /// The watch; its token is cancelled as soon as the calm ends, and stays cancelled when it comes back.
    /// </returns>
    public Watch Begin(CancellationToken token, bool tariffFree = false) => new(this, token, tariffFree);

    /// <summary>
    /// The calm of one piece of work.
    /// </summary>
    public sealed class Watch : IDisposable
    {
        private readonly BackgroundCalm _calm;
        private readonly CancellationTokenSource _stop;

        // The changes are told from other flows.
        private readonly bool _asked = OwnerRun.IsAsked;
        private readonly bool _tariffFree;

        internal Watch(BackgroundCalm calm, CancellationToken token, bool tariffFree)
        {
            _calm = calm;
            _tariffFree = tariffFree;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            calm.Subscribe(Look, OnEvent);

            // What changed before the subscription is seen here.
            Look();
        }

        /// <summary>
        /// Cancelled when the calm has ended.
        /// </summary>
        public CancellationToken Token => _stop.Token;

        /// <summary>
        /// Whether the calm holds at this moment, asked of the network itself: a change may not have been told yet. Any thread may ask.
        /// </summary>
        public bool Holds => !_stop.IsCancellationRequested && _calm.Is(_asked, _tariffFree);

        /// <inheritdoc />
        public void Dispose()
        {
            _calm.Unsubscribe(Look, OnEvent);
            _stop.Dispose();
        }

        private void OnEvent(object? sender, EventArgs e) => Look();

        private void Look()
        {
            if (_calm.Is(_asked, _tariffFree))
            {
                return;
            }

            try
            {
                // Away from the caller: it may be the thread of the screen, and what is cancelled closes connections.
                _ = _stop.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // The work has ended at the same moment.
            }
        }
    }

    private void Subscribe(Action look, EventHandler handler)
    {
        presence.Changed += look;
        playing.Changed += handler;
        network.Changed += handler;
    }

    private void Unsubscribe(Action look, EventHandler handler)
    {
        presence.Changed -= look;
        playing.Changed -= handler;
        network.Changed -= handler;
    }
}
