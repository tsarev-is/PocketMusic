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
        string? searchParams = null, Action<int>? onStatus = null, bool tentative = false, Func<bool>? mayAsk = null, bool forLyrics = false, bool asPhone = false)
    {
        using var client = decorate is null ? clients.CreateClient() : clients.CreateClient(decorate);
        await intent.WaitForTurnAsync(OutboundProvider.YouTubeMusic, token).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(endpoint == "browse" ? 30 : 15));
        var body = new JsonObject
        {
            ["context"] = new JsonObject { ["client"] = new JsonObject
                { ["clientName"] = asPhone ? "ANDROID_MUSIC" : "WEB_REMIX", ["clientVersion"] = asPhone ? "8.10.52" : "1.20261123.01.00", ["hl"] = "en" } },
            [key] = value,
        };
        if (searchParams is not null)
            body["params"] = searchParams;
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://music.youtube.com/youtubei/v1/" + endpoint)
        { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        if (tentative)
            request.Options.Set(OutboundHttpClientFactory.Tentative, true);
        if (mayAsk is not null)
            request.Options.Set(OutboundHttpClientFactory.MayAsk, mayAsk);
        request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, intent.OwnerCancellation.CanBeCanceled ? intent.OwnerCancellation : token);
        byte[]? payload = null;
        request.Options.Set(OutboundHttpClientFactory.ReadBody, async (response, ct) =>
            payload = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            onStatus?.Invoke((int)response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new SourceRateLimitException(response.Headers.RetryAfter is { } wait ? wait.Delta ?? wait.Date - health.Now : null);
            response.EnsureSuccessStatusCode();
            var doc = JsonDocument.Parse(payload ?? []);
            await RecordAsync(null).ConfigureAwait(false);
            return doc;
        }
        catch (HttpRequestException) when (token.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw;
        }
        catch (HttpRequestException ex)
        {
            await RecordAsync(ex.StatusCode is null or HttpStatusCode.UnavailableForLegalReasons ? EngineError.Blocked : EngineError.Unavailable)
                .ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            await RecordAsync(EngineError.Blocked).ConfigureAwait(false);
            throw;
        }
        catch (JsonException)
        {
            await RecordAsync(EngineError.ExtractorBroken).ConfigureAwait(false);
            throw;
        }

        // A tentative request has another way when it fails: it neither tells the health of the search nor fails the line of its journal.
        // The lyrics have a line of their own in the journal, and say nothing about the search either.
        Task RecordAsync(EngineError? error) => tentative || forLyrics ? Task.CompletedTask : health.RecordAsync(error);
    }
}
