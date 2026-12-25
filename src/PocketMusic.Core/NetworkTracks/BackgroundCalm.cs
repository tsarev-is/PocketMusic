using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// The moments that belong to nobody: the app is not on the screen, no music plays, the network costs nothing and the phone has the power. Only then
/// music is received ahead.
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
/// <param name="power">
/// The charger and the battery; without it the phone counts as charging.
/// </param>
public sealed class BackgroundCalm(AppPresence presence, IPlayingTracks playing, INetworkStatus network, BackgroundPower? power = null)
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

    /// <summary>
    /// Whether the phone has the power for work nobody waits for, or the owner has asked for it.
    /// </summary>
    public bool HasPower => OwnerRun.IsAsked || power?.Allows != false;

    /// <summary>
    /// Whether a job of the schedule may work, with or without the network: the phone has the power, the app is not on the screen and no music plays.
    /// </summary>
    public bool MayWork => Works(OwnerRun.IsAsked);

    /// <summary>
    /// Follows <see cref="MayWork"/> for one job of the schedule.
    /// </summary>
    /// <param name="token">
    /// Ends the work for another reason.
    /// </param>
    /// <returns>
    /// The watch; its token is cancelled as soon as the job may not work any more.
    /// </returns>
    public ConditionWatch FollowWork(CancellationToken token)
    {
        // The changes are told from other flows.
        var asked = OwnerRun.IsAsked;
        IDisposable? changes = null;
        return new ConditionWatch(() => Works(asked), look => changes = FollowChanges(look), _ => changes!.Dispose(), token);
    }

    /// <summary>
    /// Hears every change that may begin or end the calm.
    /// </summary>
    /// <param name="look">
    /// Called from any thread.
    /// </param>
    /// <returns>
    /// Ends the hearing.
    /// </returns>
    internal IDisposable FollowChanges(Action look)
    {
        var changes = new Changes(this, look);
        Subscribe(look, changes.OnEvent);
        return changes;
    }

    private bool Works(bool asked) => asked || !presence.HoldsWork(playing.IsPlaying) && power?.Allows != false;

    // The owner who starts the work by hand looks at the app at that moment.
    private bool Is(bool asked, bool tariffFree) => (asked || !presence.HoldsWork(false) && power?.Allows != false) && (presence.WorksBeside || !playing.IsPlaying) && network is { IsConnected: true, IsUnmetered: true } &&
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

    private sealed class Changes(BackgroundCalm calm, Action look) : IDisposable
    {
        internal void OnEvent(object? sender, EventArgs e) => look();

        public void Dispose() => calm.Unsubscribe(look, OnEvent);
    }

    private void Subscribe(Action look, EventHandler handler)
    {
        presence.Changed += look;
        playing.Changed += handler;
        network.Changed += handler;
        if (power is not null)
        {
            power.Changed += look;
        }
    }

    private void Unsubscribe(Action look, EventHandler handler)
    {
        presence.Changed -= look;
        playing.Changed -= handler;
        network.Changed -= handler;
        if (power is not null)
        {
            power.Changed -= look;
        }
    }
}
