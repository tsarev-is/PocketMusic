using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// The channel that published a video.
/// </summary>
/// <param name="Id">
/// The ID of the channel (<c>UC...</c>).
/// </param>
/// <param name="Name">
/// The name of the channel.
/// </param>
/// <param name="IsTopic">
/// Whether YouTube made the channel for the releases of an artist («- Topic»): it has no list of uploads.
/// </param>
public sealed record VideoChannel(string Id, string Name, bool IsTopic);

/// <summary>
/// Finds the channel a downloaded video came from. The downloads do not keep it, so it is asked for once and remembered for good.
/// </summary>
/// <param name="client">
/// The client of YouTube Music.
/// </param>
/// <param name="cache">
/// The remembered answers.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class YouTubeVideoChannels(YouTubeMusicClient client, MetadataCache cache, ILogger<YouTubeVideoChannels> logger)
{
    private const string Provider = "youtube-video-channel";

    /// <summary>
    /// Finds the channel of a video.
    /// </summary>
    /// <param name="videoId">
    /// The ID of the video.
    /// </param>
    /// <param name="intent">
    /// The label of the request.
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The channel, or <see langword="null"/> when YouTube does not tell it.
    /// </returns>
    public async Task<VideoChannel?> FindAsync(string videoId, OutboundIntent intent, CancellationToken token)
    {
        if (await cache.TryGetAsync(Provider, videoId, token).ConfigureAwait(false) is { } stored)
            return JsonSerializer.Deserialize(stored.Payload, DiscographyJson.Default.VideoChannel);
        try
        {
            using var answer = await client.PostAsync("player", "videoId", videoId, intent, token, tentative: true).ConfigureAwait(false);
            if (Parse(answer.RootElement, videoId) is not { } channel)
                return null;
            await cache.PutAsync(Provider, videoId, JsonSerializer.Serialize(channel, DiscographyJson.Default.VideoChannel), null, token).ConfigureAwait(false);
            return channel;
        }
        catch (Exception ex) when (YouTubeDiagnostics.IsFailure(ex, token))
        {
            logger.LogInformation("The channel of a video could not be read ({Error}).", ex.GetType().Name);
            return null;
        }
    }

    internal static VideoChannel? Parse(JsonElement root, string videoId)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("videoDetails", out var details) || Text(details, "videoId") != videoId ||
            Text(details, "channelId") is not { } id || !id.StartsWith("UC", StringComparison.Ordinal) || Text(details, "author") is not { } name ||
            string.IsNullOrWhiteSpace(name))
            return null;
        return new(id, name.Trim(), name.EndsWith(" - Topic", StringComparison.Ordinal) || Text(details, "musicVideoType") == "MUSIC_VIDEO_TYPE_ATV");
    }

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
