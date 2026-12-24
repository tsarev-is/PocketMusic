using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Sync;

/// <summary>
/// Keeps the player of the phone within reach of the paired computers. A phone cannot be called, so it leaves a connection with each of them while it is in use:
/// the app is on the screen, music plays, or it was paused a moment ago. Only over a network without a tariff.
/// </summary>
public sealed class RemoteOffers(DeviceSync sync, RemotePlayback playback, AppPresence presence, INetworkStatus network, TimeProvider time, ILogger<RemoteOffers> logger)
{
    // The system lets a paused player live about ten minutes.
    private static readonly TimeSpan AfterPause = TimeSpan.FromMinutes(9);
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    // A connection that lasted so long was a good one.
    private static readonly TimeSpan Lasted = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Lock _gate = new();
    private bool _plays;
    private long? _pausedAt;

    /// <summary>
    /// Begins to work.
    /// </summary>
    /// <param name="token">
    /// Ends with the app.
    /// </param>
    /// <returns>
    /// A task that ends when it is stopped.
    /// </returns>
    public async Task RunAsync(CancellationToken token)
    {
        void Heard(object? sender, EventArgs e) => Signal();
        void Paired()
        {
            if (sync.Status.Phase == SyncPhase.Done)
                Signal();
        }

        presence.Changed += Signal;
        network.Changed += Heard;
        playback.StateChanged += OnState;
        sync.Changed += Paired;
        OnState(null, playback.State);
        var open = new Dictionary<string, Task>();
        CancellationTokenSource? offering = null;
        try
        {
            while (true)
            {
                var left = Left();
                if (left == TimeSpan.Zero || !network.IsConnected || !network.IsUnmetered || !sync.HasPeers)
                {
                    if (offering is not null)
                        await offering.CancelAsync().ConfigureAwait(false);
                    offering = null;
                    open.Clear();
                    left = Timeout.InfiniteTimeSpan;
                }
                else
                {
                    offering ??= CancellationTokenSource.CreateLinkedTokenSource(token);
                    foreach (var computer in (await sync.DevicesAsync().ConfigureAwait(false) ?? []).Where(device => device.IsComputer))
                    {
                        if (!open.TryGetValue(computer.Id, out var running) || running.IsCompleted)
                            open[computer.Id] = OfferAsync(computer.Id, offering.Token);
                    }
                }

                await _signal.WaitAsync(left, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is being closed.
        }
        finally
        {
            presence.Changed -= Signal;
            network.Changed -= Heard;
            playback.StateChanged -= OnState;
            sync.Changed -= Paired;
        }
    }

    // How long the phone still counts as used.
    private TimeSpan Left()
    {
        lock (_gate)
        {
            if (presence.IsVisible || _plays)
                return Timeout.InfiniteTimeSpan;
            var left = _pausedAt is { } at ? AfterPause - time.GetElapsedTime(at) : TimeSpan.Zero;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    private void OnState(object? sender, PlaybackState state)
    {
        lock (_gate)
        {
            if (_plays == state.IsPlaying)
                return;
            _plays = state.IsPlaying;
            _pausedAt = _plays ? null : time.GetTimestamp();
        }

        Signal();
    }

    private void Signal()
    {
        lock (_gate)
        {
            if (_signal.CurrentCount == 0)
                _signal.Release();
        }
    }

    private async Task OfferAsync(string id, CancellationToken token)
    {
        try
        {
            for (var tries = 0; !token.IsCancellationRequested; tries++)
            {
                var begun = time.GetTimestamp();
                if (await sync.OfferAsync(id, token).ConfigureAwait(false) == SyncFailure.NotPaired)
                    return;
                if (time.GetElapsedTime(begun) > Lasted)
                    tries = 0;
                await Task.Delay(Pauses[Math.Min(tries, Pauses.Length - 1)], time, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The phone is not used any more.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The phone could not be left within reach of a computer.");
        }
    }
}
