using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Networking;

/// <summary>
/// Writes the counters of the connection routes to the diagnostic log.
/// </summary>
/// <param name="logger">
/// The diagnostic log.
/// </param>
/// <param name="player">
/// The numbers of the player for a family, in the order of <see cref="RouteOutcome" />.
/// </param>
internal sealed class ConnectionRouteLog(ILogger<ConnectionRouteLog> logger, Func<RouteFamily, int[]> player)
{
    /// <summary>
    /// Writes one line per family with the numbers of the three network stacks since the app started.
    /// </summary>
    public void Write()
    {
        foreach (var family in Enum.GetValues<RouteFamily>())
        {
            logger.LogInformation("Connections by route, {Family}: .NET {Http}; yt-dlp {Extractor}; Media3 {Player}", family,
                Describe(RouteCounters.Http.Read(family)), Describe(RouteCounters.Extractor.Read(family)), Describe(player(family)));
        }
    }

    private static string Describe(int[] counts) => FormattableString.Invariant(
        $"{counts[(int)RouteOutcome.Routed]} made, {counts[(int)RouteOutcome.Failed]} failed, {counts[(int)RouteOutcome.Ordinary]} ordinary after a failure");
}
