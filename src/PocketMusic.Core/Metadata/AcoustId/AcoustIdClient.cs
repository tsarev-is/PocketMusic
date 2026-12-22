using System.Net;
using System.Text.Json;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Metadata.AcoustId;

/// <summary>
/// Private build configuration for the AcoustID application credential.
/// </summary>
public sealed record AcoustIdConfiguration(string? ClientKey);
/// <summary>
/// A lookup outcome and the recording selected by the confidence policy.
/// </summary>
public sealed record LookupResult(string State, string? Recording = null, bool RejectedKey = false)
{
    internal IReadOnlyDictionary<Guid, double>? Scores { get; init; }
    internal bool ApplicationKey { get; init; }

    internal LookupResult ForTarget(string? target)
    {
        if (Scores == null || !Guid.TryParse(target, out var mbid) || !Scores.TryGetValue(mbid, out var score)) return this;
        return score >= 0.8 ? this with { State = VerificationState.Confirmed, Recording = mbid.ToString() }
            : this;
    }
}

/// <summary>
/// Looks up an existing fingerprint without submitting new audio data.
/// </summary>
public interface IAcoustIdLookup
{
    /// <summary>
    /// Looks up one fingerprint with the full file duration in milliseconds.
    /// </summary>
    Task<LookupResult> LookupAsync(string fingerprint, long durationMs, string? userKey, CancellationToken token, OutboundIntent? intent = null);
}

/// <summary>
/// Sends rate-limited AcoustID requests through the outbound privacy boundary.
/// </summary>
public sealed class AcoustIdClient : IAcoustIdLookup, IDisposable
{
    private readonly HttpClient _client;
    private readonly AcoustIdConfiguration _configuration;

    /// <summary>
    /// Creates the lookup client and installs the provider rate limiter.
    /// </summary>
    public AcoustIdClient(OutboundHttpClientFactory factory, TimeProvider time, AcoustIdConfiguration configuration)
        : this(factory.CreateClient(inner => new HostRequestSpacing(inner, TimeSpan.FromMilliseconds(334), time, "api.acoustid.org")), configuration)
    {
    }

    internal AcoustIdClient(HttpClient client, AcoustIdConfiguration configuration)
    {
        _configuration = configuration;
        _client = client;
        _client.Timeout = TimeSpan.FromSeconds(30);
        _client.MaxResponseContentBufferSize = 1024 * 1024;
    }

    /// <summary>
    /// Looks up the recording candidates for a fingerprint.
    /// </summary>
    public async Task<LookupResult> LookupAsync(string fingerprint, long durationMs, string? userKey, CancellationToken token, OutboundIntent? intent = null)
    {
        if (string.IsNullOrWhiteSpace(_configuration.ClientKey)) return new(VerificationState.KeyRequired) { ApplicationKey = true };
        var seconds = (durationMs + 500) / 1000;
        var url = FormattableString.Invariant($"https://api.acoustid.org/v2/lookup?meta=recordings&duration={seconds}&fingerprint={Uri.EscapeDataString(fingerprint)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(OutboundHttpClientFactory.Operation, intent ?? new OutboundIntent(OutboundOperation.AcoustIdLookup));
        request.Headers.Add("Acoustid-App-Key", _configuration.ClientKey);
        if (!string.IsNullOrEmpty(userKey)) request.Headers.Add("Acoustid-User-Key", userKey);
        try
        {
            using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) return new(VerificationState.Deferred);
            LookupResult answer;
            try
            {
                answer = Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false), durationMs);
            }
            catch (JsonException)
            {
                // A page of something between the phone and the service says nothing about the recording: it is asked about again. These say that the
                // request itself is refused, and it would be the same next time.
                return new(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.RequestUriTooLong
                    ? VerificationState.InvalidRequest : VerificationState.Deferred);
            }

            return response.IsSuccessStatusCode || answer.State == VerificationState.KeyRequired ? answer : new(VerificationState.InvalidRequest);
        }
        catch (OutboundServiceDisabledException) { return new(VerificationState.Disabled); }
        catch (Exception ex) when (ex is OutboundWifiRequiredException or OutboundBlockedException && intent is not null) { throw; }
        catch (InvalidOperationException)
        {
            return new(VerificationState.InvalidRequest);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(VerificationState.Deferred); }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new(VerificationState.Deferred);
        }
    }

    internal static LookupResult Parse(string json, long durationMs)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            int code = error.TryGetProperty("code", out var value) && value.TryGetInt32(out var n) ? n : 0;
            return code switch
            {
                6 => new(VerificationState.KeyRequired, RejectedKey: true), // Invalid user API key.
                4 or 17 => new(VerificationState.KeyRequired) { ApplicationKey = true },
                21 => new(VerificationState.KeyRequired),
                _ => new(VerificationState.InvalidRequest),
            };
        }
        if (!root.TryGetProperty("status", out var status) || status.GetString() != "ok"
            || !root.TryGetProperty("results", out var results)) return new(VerificationState.InvalidRequest);
        var recordings = new Dictionary<Guid, double>();
        foreach (var hit in results.EnumerateArray())
        {
            if (!hit.TryGetProperty("score", out var score) || !score.TryGetDouble(out var confidence)
                || !hit.TryGetProperty("recordings", out var records)) continue;
            foreach (var recording in records.EnumerateArray())
            {
                if (!recording.TryGetProperty("id", out var id) || !Guid.TryParse(id.GetString(), out var mbid)) continue;
                if (recording.TryGetProperty("duration", out var duration) && duration.ValueKind != JsonValueKind.Null &&
                    (!duration.TryGetDouble(out var seconds) || Math.Abs(seconds * 1000 - durationMs) > 7000)) continue;
                recordings[mbid] = Math.Max(recordings.GetValueOrDefault(mbid), confidence);
            }
        }
        var best = recordings.OrderByDescending(r => r.Value).Take(2).ToArray();
        return best.Length > 0 && best[0].Value >= 0.8 && (best.Length == 1 || best[0].Value - best[1].Value >= 0.1 - 1e-10)
            ? new(VerificationState.Confirmed, best[0].Key.ToString()) { Scores = recordings } : new(VerificationState.Unrecognized) { Scores = recordings };
    }

    /// <summary>
    /// Releases the outbound HTTP client.
    /// </summary>
    public void Dispose() => _client.Dispose();
}
