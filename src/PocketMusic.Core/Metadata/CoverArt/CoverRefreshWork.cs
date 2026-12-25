using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.CoverArt;

/// <summary>
/// Refreshes missing and small covers in the next Wi-Fi maintenance portion.
/// </summary>
public sealed class CoverRefreshWork(CoverPolicy policy, IPlayingTracks? playing = null, AppPresence? presence = null) : IMaintenanceWork
{
    private OutboundIntent? _sourceGrant;

    // Keep this after the existing metadata work in the Android scheduler's job ID order.
    public string Name => "metadata-enrichment-covers";
    public MaintenanceConstraints Constraints { get; } = new(MaintenanceNetwork.Unmetered);

    private bool MayAsk() => (presence is { WorksBeside: true } || playing is not { IsPlaying: true }) && !IsOnScreen;

    // Reading the covers of the whole collection would be felt in the lists.
    internal bool IsOnScreen => presence?.HoldsWork(false) == true;

    public async Task PrepareAsync(CancellationToken cancellationToken) =>
        _sourceGrant = await policy.StartSourceRefreshAsync(OutboundIntent.AutomaticEnrichment(MayAsk, wifiOnly: true),
            wifiOnly: true, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<long>> NextAsync(long? after, int count, CancellationToken cancellationToken)
    {
        if (IsOnScreen)
            return [];
        if (after is null)
            await policy.PrepareRefreshAsync(cancellationToken).ConfigureAwait(false);
        return policy.Enabled && MayAsk() ? await policy.RefreshableAsync(after, count, cancellationToken).ConfigureAwait(false) : [];
    }

    public async Task ProcessAsync(long item, CancellationToken cancellationToken)
    {
        try
        {
            var intent = OutboundIntent.AutomaticEnrichment(MayAsk, wifiOnly: true);
            await policy.RefreshWithGrantAsync(item, intent, _sourceGrant, cancellationToken, discoverOtherEdition: true).ConfigureAwait(false);
        }
        catch (PlaybackDeferredException)
        {
            // The coordinator schedules a new portion when playback pauses.
        }
    }
}
