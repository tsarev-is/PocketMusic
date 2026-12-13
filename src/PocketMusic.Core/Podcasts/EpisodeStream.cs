using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Podcasts;

// Media3 calls this ticket on its loader thread, once before each connection.
public sealed class EpisodeStream(OutboundBoundary boundary, ExternalServices services, OutboundJournal journal, ILogger<EpisodeStream> log)
{
    internal Ticket? Open(Episode item)
    {
        try { return new Ticket(this, services.PodcastRequest(OutboundOperation.PodcastEpisode, item.Audio)); }
        catch (OutboundServiceDisabledException) { return null; }
    }

    internal sealed class Ticket(EpisodeStream stream, OutboundIntent intent)
    {
        private readonly ConcurrentDictionary<long, string> _pending = [];
        private long _number;
        private volatile bool _closed;

        internal void Close() => _closed = true;

        internal bool Allows(string? url, bool redirect)
        {
            if (_closed || intent.OwnerCancellation.IsCancellationRequested || PodcastHttp.Address(url) is not { } address ||
                OutboundRegistry.HttpProvider(intent.Operation, address, HttpMethod.Get, redirect, podcastAddress: intent.PodcastAddress)
                    != OutboundProvider.PodcastHost)
                return false;
            return stream.Allowed(intent);
        }

        internal long Begin(string? url)
        {
            if (!Allows(url, false) || stream.Begin(intent) is not { } id)
                return -1;
            var attempt = Interlocked.Increment(ref _number);
            _pending[attempt] = id;
            if (Allows(url, false))
                return attempt;
            Opened(attempt, false);
            return -1;
        }

        internal void Opened(long attempt, bool ok)
        {
            if (_pending.TryRemove(attempt, out var id))
                stream.Complete(id, ok, _closed || intent.OwnerCancellation.IsCancellationRequested);
        }
    }

    private bool Allowed(OutboundIntent intent)
    {
        try { boundary.CheckPreferences(intent, OutboundProvider.PodcastHost); return true; }
        catch (Exception ex) { log.LogInformation("Podcast stream held ({Type}).", ex.GetType().Name); return false; }
    }

    private string? Begin(OutboundIntent intent)
    {
        try { return journal.BeginAsync(intent, OutboundProvider.PodcastHost, false, default).GetAwaiter().GetResult(); }
        catch (Exception ex) { log.LogWarning("Cannot audit podcast stream ({Type}).", ex.GetType().Name); return null; }
    }

    private void Complete(string id, bool ok, bool cancelled)
    {
        try
        {
            if (ok) journal.SucceedAsync(id).GetAwaiter().GetResult();
            else if (cancelled) journal.CancelAsync(id).GetAwaiter().GetResult();
        }
        catch (Exception ex) { log.LogWarning("Cannot complete podcast audit ({Type}).", ex.GetType().Name); }
    }
}
