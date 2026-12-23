using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Podcasts;

// Media3 calls this ticket on its loader thread, once before each connection.
public sealed class EpisodeStream(OutboundBoundary boundary, ExternalServices services, OutboundJournal journal, ILogger<EpisodeStream> log,
    VideoAudio? videos = null)
{
    internal Ticket? Open(Episode item)
    {
        try
        {
            return new Ticket(this, item.Video is null ? services.PodcastRequest(OutboundOperation.PodcastEpisode, item.Audio)
                : services.VideoRequest(OutboundOperation.PodcastEpisode, interactive: true), item);
        }
        catch (OutboundServiceDisabledException) { return null; }
    }

    internal sealed class Ticket(EpisodeStream stream, OutboundIntent intent, Episode item)
    {
        private readonly ConcurrentDictionary<long, string> _pending = [];
        private long _number;
        private volatile bool _closed;

        private readonly CancellationTokenSource _stop = new();

        /// <summary>
        /// Why YouTube does not give the audio of the video, once it has told that.
        /// </summary>
        internal VideoFailure? Failure { get; private set; }

        /// <summary>
        /// Whether a fresh address leads to another file than the one that plays: a place in bytes means nothing in it, and the player has to open
        /// the episode anew at its time.
        /// </summary>
        internal bool HasChanged { get; private set; }

        // What the player reads.
        private VideoStream? _given;

        internal void Close()
        {
            _closed = true;
            _stop.Cancel();
        }

        /// <summary>
        /// Finds the address of the audio of a video. Waits for it: the loader thread of the player has nothing else to do.
        /// </summary>
        /// <param name="refused">
        /// The address the media servers refused, or <see langword="null"/>.
        /// </param>
        /// <returns>
        /// The address and the headers it needs (address, name, value, name, value...); an empty array when the network failed and it is worth
        /// asking again; <see langword="null"/> when there is nothing to play, or another file than before.
        /// </returns>
        internal string[]? Find(string? refused)
        {
            if (_closed || HasChanged || Failure is not null || stream.Videos is not { } videos)
                return null;
            try
            {
                using var end = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, intent.OwnerCancellation);
                var found = videos.FindAsync(item, intent, refused, end.Token).GetAwaiter().GetResult();
                if (_given is { } given && given.Url != found.Url && (found.Version is null || found.Version != given.Version))
                {
                    HasChanged = true;
                    return null;
                }
                _given = found;
                return [found.Url, .. found.Headers.SelectMany(header => new[] { header.Key, header.Value })];
            }
            catch (VideoException ex)
            {
                Failure = ex.Reason;
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                stream.Log.LogInformation($"The audio of a video was not found ({ex.GetType().Name}).");
                return ex is IOException && !_closed ? [] : null;
            }
        }

        internal bool Allows(string? url, bool redirect)
        {
            if (_closed || intent.OwnerCancellation.IsCancellationRequested || PodcastHttp.Address(url) is not { } address ||
                OutboundRegistry.HttpProvider(intent.Operation, address, HttpMethod.Get, redirect, podcastAddress: intent.PodcastAddress,
                    podcastVideos: intent.Videos) != Server(intent))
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

    private VideoAudio? Videos => videos;
    private ILogger Log => log;

    // The media servers of YouTube stand on the line of YouTube Music, as for its tracks.
    private static OutboundProvider Server(OutboundIntent intent) => intent.Videos ? OutboundProvider.YouTubeMusic : OutboundProvider.PodcastHost;

    private bool Allowed(OutboundIntent intent)
    {
        try { boundary.CheckPreferences(intent, Server(intent)); return true; }
        catch (Exception ex) { log.LogInformation("Podcast stream held ({Type}).", ex.GetType().Name); return false; }
    }

    private string? Begin(OutboundIntent intent)
    {
        try { return journal.BeginAsync(intent, Server(intent), false, default).GetAwaiter().GetResult(); }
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
