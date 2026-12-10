using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// Sends anonymous YouTube Music lookups authorized by the current owner action.
/// </summary>
public sealed class YouTubeMusicClient(OutboundHttpClientFactory clients, YouTubeHealth health, Func<HttpMessageHandler, HttpMessageHandler>? decorate = null)
{
    internal async Task<JsonDocument> PostAsync(string endpoint, string key, string value, OutboundIntent intent, CancellationToken token,
        string? searchParams = null)
    {
        using var client = decorate is null ? clients.CreateClient() : clients.CreateClient(decorate);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var body = new JsonObject
        {
            ["context"] = new JsonObject { ["client"] = new JsonObject
                { ["clientName"] = "WEB_REMIX", ["clientVersion"] = "1.20261123.01.00", ["hl"] = "en" } },
            [key] = value,
        };
        if (searchParams is not null)
            body["params"] = searchParams;
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://music.youtube.com/youtubei/v1/" + endpoint)
        { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        try
        {
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
            await health.RecordAsync(null).ConfigureAwait(false);
            return doc;
        }
        catch (HttpRequestException ex)
        {
            await health.RecordAsync(ex.StatusCode is null or HttpStatusCode.UnavailableForLegalReasons ? EngineError.Blocked : EngineError.Unavailable)
                .ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            await health.RecordAsync(EngineError.Blocked).ConfigureAwait(false);
            throw;
        }
        catch (JsonException)
        {
            await health.RecordAsync(EngineError.ExtractorBroken).ConfigureAwait(false);
            throw;
        }
    }
}
