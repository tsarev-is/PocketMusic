using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// A recording offered by an explicit artist search.
/// </summary>
public sealed record ArtistTrack(string Title, string Url);

/// <summary>
/// Handles the explicit artist lookup offered for a channel link.
/// </summary>
public sealed class ChannelSearch(YouTubeMusicClient client, ILogger<ChannelSearch> logger)
{
    /// <summary>
    /// Looks up recordings for the supplied artist name.
    /// </summary>
    public async Task<IReadOnlyList<ArtistTrack>> FindAsync(string name, CancellationToken token)
    {
        var intent = OutboundIntent.Search(true, SearchTrigger.FindArtist, name);
        if (intent is null) return [];
        var started = Stopwatch.GetTimestamp();
        int? status = null;
        try
        {
            using var doc = await client.PostAsync("search", "query", name, intent, token, onStatus: code => status = code).ConfigureAwait(false);
            var tracks = new List<ArtistTrack>();
            foreach (var row in YouTubeAlbums.Properties(doc.RootElement, "musicResponsiveListItemRenderer"))
            {
                var id = YouTubeAlbums.Properties(row, "videoId").FirstOrDefault().ToString();
                if (id.Length > 0 && row.TryGetProperty("flexColumns", out var columns) && columns.GetArrayLength() > 0)
                {
                    var title = YouTubeAlbums.Properties(columns[0], "text").FirstOrDefault(p => p.ValueKind == JsonValueKind.String).ToString();
                    if (title.Length > 0) tracks.Add(new(title, "https://music.youtube.com/watch?v=" + Uri.EscapeDataString(id)));
                }
            }
            return tracks.DistinctBy(t => t.Url).ToList();
        }
        catch (Exception ex) when (YouTubeDiagnostics.IsFailure(ex, token))
        {
            YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Search, "channel", ex, started, status: status);
            throw;
        }
    }
}
