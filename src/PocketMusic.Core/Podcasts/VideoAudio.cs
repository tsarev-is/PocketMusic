using System.Collections.Specialized;
using System.Globalization;
using System.Net;
using System.Text.Json;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Podcasts;

/// <summary>
/// The audio of a video, for some hours.
/// </summary>
/// <param name="Url">
/// The address.
/// </param>
/// <param name="Headers">
/// The headers it needs.
/// </param>
/// <param name="Version">
/// What names the file behind the address whatever the address is: its format, its length and the time it was made. Two addresses of one
/// version give the same bytes. <see langword="null"/> when the address does not tell.
/// </param>
internal sealed record VideoStream(string Url, IReadOnlyDictionary<string, string> Headers, string? Version);

/// <summary>
/// Finds the address of the audio of a video among the podcasts, with the resolver of the streams of YouTube. An address answers for a few
/// hours and only in the network it was asked from, so it is kept in memory only and asked for again when it is refused.
/// </summary>
public sealed class VideoAudio(YouTubeStreamResolver resolver, TimeProvider time)
{
    // An address that ends in the middle of an episode is renewed anyway: the margin saves the first refusal.
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);
    private const int Capacity = 8;

    private readonly Lock _lock = new();
    private readonly List<(string Video, VideoStream Stream, DateTimeOffset Until)> _streams = [];

    /// <summary>
    /// Finds the address of the audio.
    /// </summary>
    /// <param name="episode">
    /// The episode of a channel.
    /// </param>
    /// <param name="intent">
    /// The label of the requests.
    /// </param>
    /// <param name="refused">
    /// The address the media servers do not serve any more, or <see langword="null"/>.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The audio. A <see cref="VideoException" /> tells that YouTube does not give it, an <see cref="IOException" /> that the network failed.
    /// </returns>
    internal async Task<VideoStream> FindAsync(Episode episode, OutboundIntent intent, string? refused, CancellationToken token)
    {
        var video = episode.Video ?? throw new ArgumentException("The episode is no video.", nameof(episode));
        lock (_lock)
        {
            _streams.RemoveAll(known => known.Until <= time.GetUtcNow() || known.Stream.Url == refused);
            if (_streams.FindLast(known => known.Video == video).Stream is { } known)
                return known;
        }

        var copy = new NormalizedCopy(new RawResult(RawKind.Track, "YouTube", video, episode.Title, [episode.Show], null, null, 0)
            { Url = YouTubeFeed.Watch(video).AbsoluteUri }, episode.Title, [episode.Show], default);
        PreviewItem item;
        try
        {
            item = await resolver.ResolveAsync(copy, intent, YouTubeStreamResolver.FormatSelector, token).ConfigureAwait(false);
        }
        catch (ExtractorProcessException ex)
        {
            throw VideoException.From(ex.Error);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.TooManyRequests)
        {
            throw new VideoException(VideoFailure.Refused);
        }
        catch (HttpRequestException ex)
        {
            throw new IOException("The media servers did not answer.", ex);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested && !intent.OwnerCancellation.IsCancellationRequested)
        {
            throw new IOException("The address was not found in time.", ex);
        }
        catch (Exception ex) when (ex is JsonException || ex.GetType() == typeof(InvalidOperationException))
        {
            throw new VideoException(VideoFailure.Unclear);
        }

        var query = Query(item.StreamUrl);
        var stream = new VideoStream(item.StreamUrl, item.Headers,
            query["itag"] is { } format && query["clen"] is { } length && query["lmt"] is { } made ? $"itag={format};clen={length};lmt={made}" : null);
        if (long.TryParse(query["expire"], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds < 1e11)
        {
            lock (_lock)
            {
                _streams.RemoveAll(known => known.Video == video);
                if (_streams.Count == Capacity)
                    _streams.RemoveAt(0);
                _streams.Add((video, stream, DateTimeOffset.FromUnixTimeSeconds(seconds) - Margin));
            }
        }
        return stream;
    }

    private static NameValueCollection Query(string url)
    {
        var values = new NameValueCollection();
        foreach (var part in new Uri(url).Query.TrimStart('?').Split('&'))
        {
            if (part.IndexOf('=') is > 0 and var split)
                values[part[..split]] = Uri.UnescapeDataString(part[(split + 1)..]);
        }
        return values;
    }
}
