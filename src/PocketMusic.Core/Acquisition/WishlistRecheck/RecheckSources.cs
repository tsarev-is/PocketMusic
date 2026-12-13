using System.Globalization;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Acquisition.WishlistRecheck;

/// <summary>
/// How often the recheck may ask each source: at most five requests a minute, and nothing
/// for 24 hours, or longer when the source names a longer wait, after it limited the rate or blocked the requests.
/// </summary>
public sealed class RecheckSources(IAppSettings settings, TimeProvider time, ILogger<RecheckSources> logger)
{
    /// <summary>
    /// The requests a source gets in a minute.
    /// </summary>
    internal const int PerMinute = 5;

    /// <summary>
    /// The shortest pause of a source.
    /// </summary>
    internal static readonly TimeSpan BlockedPause = TimeSpan.FromHours(24);

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private readonly Lock _gate = new();
    private readonly Dictionary<OutboundProvider, Queue<DateTimeOffset>> _sent = [];

    /// <summary>
    /// Tells whether a source may be asked now.
    /// </summary>
    internal bool MayAsk(OutboundProvider source) =>
        !(long.TryParse(settings.Get(Key(source)), NumberStyles.None, CultureInfo.InvariantCulture, out var until) && until > time.GetUtcNow().ToUnixTimeMilliseconds());

    /// <summary>
    /// Leaves a source alone.
    /// </summary>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <param name="retryAfter">
    /// The wait it asked for.
    /// </param>
    internal void Pause(OutboundProvider source, TimeSpan? retryAfter)
    {
        var wait = retryAfter is { } asked && asked > BlockedPause ? asked : BlockedPause;
        var until = time.GetUtcNow() + wait;
        lock (_gate)
        {
            if (long.TryParse(settings.Get(Key(source)), NumberStyles.None, CultureInfo.InvariantCulture, out var saved) && saved >= until.ToUnixTimeMilliseconds())
                return;
            settings.Set(Key(source), until.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        }

        logger.LogWarning("{Source} limits or blocks the requests of the wishlist recheck: it is not asked until {Until}.", source, until);
    }

    /// <summary>
    /// Waits for the turn of one request.
    /// </summary>
    internal async Task PaceAsync(OutboundProvider source, CancellationToken token)
    {
        while (true)
        {
            TimeSpan wait;
            lock (_gate)
            {
                source = OutboundIntent.SourceOf(source);
                if (!_sent.TryGetValue(source, out var sent))
                    _sent[source] = sent = new();
                var now = time.GetUtcNow();
                while (sent.TryPeek(out var first) && now - first >= Minute)
                    sent.Dequeue();
                if (sent.Count < PerMinute)
                {
                    sent.Enqueue(now);
                    return;
                }

                wait = sent.Peek() + Minute - now;
            }

            await Task.Delay(wait, time, token).ConfigureAwait(false);
        }
    }

    private static string Key(OutboundProvider source) => "wishlist.recheck.paused." + OutboundIntent.SourceOf(source);
}
