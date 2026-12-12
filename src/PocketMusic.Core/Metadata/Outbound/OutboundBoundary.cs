using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// Admits HTTP requests and networked extractor processes and records their outcomes.
/// </summary>
public sealed class OutboundBoundary(OutboundJournal journal, ExternalServices services, Func<bool> hasWifi, ILogger<OutboundBoundary> logger,
    Func<bool>? isTariffFree = null)
{
    internal CancellationToken ServiceLifetime(OutboundProvider provider) => services.ServiceLifetime(provider);

    /// <summary>
    /// The addresses the operations of «Интернет-радио» may reach now.
    /// </summary>
    internal RadioAllowlist Radio => services.RadioAddresses;

    internal CancellationToken AutomaticUpdatesLifetime => services.AutomaticUpdatesLifetime;

    internal void SetAutomaticUpdates(bool enabled) => services.SetAutomaticUpdates(enabled);

    internal async Task<OutboundBlockedException> BlockedAsync(OutboundIntent? intent, OutboundProvider? provider, CancellationToken token)
    {
        logger.LogWarning("{Code}: outbound operation blocked.", "OUT-001");
        await journal.BeginAsync(intent, provider, blocked: true, token).ConfigureAwait(false);
        return new OutboundBlockedException();
    }

    internal void CheckPreferences(OutboundIntent intent, OutboundProvider provider)
    {
        if (!services.IsEnabled(provider) || !services.IsOperationEnabled(intent.Operation) ||
            intent is { Automatic: true, Operation: OutboundOperation.ExtractorUpdate } && !services.AutomaticUpdates ||
            !services.HasCurrentGrant(intent) || intent.MayAsk?.Invoke(provider) == false)
            throw new OutboundServiceDisabledException();
        if (intent.WifiOnly && !hasWifi())
            throw new OutboundWifiRequiredException();
        if (intent.TariffFreeOnly && !(isTariffFree ?? hasWifi)())
            throw new OutboundWifiRequiredException();
        // Work under a consent starts no process while music plays either; an HTTP request is asked once more right before it leaves.
        if (intent.GrantEpoch is not null)
            PlaybackDeferredException.ThrowIfHeld(intent.MayDispatch);
        // Automatic work carries its conditions to every request it makes, also to those it makes through the actions of the owner.
        if (OutboundIntent.CurrentAutomatic is { } automatic)
        {
            if (!automatic.Allowed())
                throw new OutboundServiceDisabledException();
            if (!hasWifi())
                throw new OutboundWifiRequiredException();
            PlaybackDeferredException.ThrowIfHeld(automatic.MayDispatch);
        }
    }

    internal async Task<T> SendAsync<T>(OutboundIntent intent, OutboundProvider provider, Func<Task<T>> send,
        Func<T, bool> succeeded, CancellationToken token, CancellationToken ownerCancellation = default,
        bool optional = false, bool completesRun = false, CancellationToken serviceRevocation = default, Func<T, bool>? completes = null)
    {
        CheckPreferences(intent, provider);
        // Commit before dispatch so a killed process or failed transport still leaves an audit record.
        var id = await journal.BeginAsync(intent, provider, blocked: false, token, optional).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            CheckPreferences(intent, provider);
        }
        catch
        {
            await journal.DiscardAsync(id, optional).ConfigureAwait(false);
            throw;
        }

        T result;
        try
        {
            result = await send().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OutboundServiceDisabledException or OutboundWifiRequiredException or PlaybackDeferredException or RequestBudgetException)
        {
            // The service was switched off, or music started, while the request waited for its turn, or the operation has no request left:
            // nothing was sent, so nothing is recorded.
            await journal.DiscardAsync(id, optional).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (ownerCancellation.IsCancellationRequested ||
            intent.OwnerCancellation.IsCancellationRequested || intent.AdditionalGrant?.OwnerCancellation.IsCancellationRequested == true || serviceRevocation.IsCancellationRequested)
        {
            if (!optional) await journal.CancelAsync(id).ConfigureAwait(false);
            throw;
        }
        catch (OutboundBlockedException)
        {
            logger.LogWarning("{Code}: outbound result blocked.", "OUT-001");
            await journal.BlockAsync(id).ConfigureAwait(false);
            throw;
        }

        if (!optional && succeeded(result))
        {
            try
            {
                await journal.SucceedAsync(id, completesRun || completes?.Invoke(result) == true).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // Dispatch already succeeded. The committed attempt remains if its outcome cannot be updated.
                logger.LogWarning("Could not update the outbound journal result ({ErrorType}).", exception.GetType().Name);
            }
        }
        return result;
    }

    internal Task RecordOfflineUpdateAsync(OutboundIntent update, CancellationToken token) =>
        journal.BeginAsync(update, OutboundProvider.GitHub, false, token);
}
