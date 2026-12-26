using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// The consent of the owner to new tracks received ahead: one choice for the search and for the receiving, «Кандидаты "Открытий"».
/// </summary>
internal static class StockConsent
{
    /// <summary>
    /// Whether new music may be looked for.
    /// </summary>
    /// <param name="services">
    /// The switches of the external services.
    /// </param>
    /// <returns>
    /// <see langword="true"/> while the owner agrees.
    /// </returns>
    internal static bool IsGiven(ExternalServices services) => services.IsOperationEnabled(OutboundOperation.DiscoveryCandidates);

    /// <summary>
    /// Runs the stock, which ends as soon as the owner switches the search off.
    /// </summary>
    /// <param name="services">
    /// The switches of the external services.
    /// </param>
    /// <param name="run">
    /// One run of the stock.
    /// </param>
    /// <param name="token">
    /// Stops the run for another reason.
    /// </param>
    /// <returns>
    /// How long to wait before the next run, or <see langword="null"/> when the consent was not there or was taken back.
    /// </returns>
    internal static async Task<TimeSpan?> RunAsync(ExternalServices services, Func<CancellationToken, Task<StockRun>> run, CancellationToken token)
    {
        EventHandler? toggled = null;
        using var given = new ConditionWatch(() => IsGiven(services), look => services.OperationToggled += toggled = (_, _) => look(),
            _ => services.OperationToggled -= toggled, token);
        try
        {
            token.ThrowIfCancellationRequested();
            return given.Holds ? (await run(given.Token).ConfigureAwait(false)).Wait : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }
}
