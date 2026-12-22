using System.Text.Json;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Extractor;

internal sealed class ExtractorSelfTest(
    IExtractorHost host, string url, string staging, Func<bool> hasNetwork, TimeProvider clock, OutboundBoundary boundary)
{
    internal enum Outcome { Passed, Failed, Deferred }

    public async Task<Outcome> CheckAsync(string directory, string tag, bool compiled, CancellationToken cancellationToken, OutboundIntent? update)
    {
        // Measured: up to 2 s for import and up to 12 s to resolve a video, including its QuickJS challenge.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked.Token;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(
            boundary.ServiceLifetime(OutboundProvider.YouTubeMusic),
            update is { Automatic: true } ? boundary.AutomaticUpdatesLifetime : default);
        try
        {
            string? reported = null;
            var exitCode = await host.RunAsync(directory, compiled, ["--version"], staging, line =>
            {
                if (line.Stream == ExtractorStream.Stdout)
                    reported ??= line.Text.Trim();
            }, token).ConfigureAwait(false);
            if (exitCode != 0 || reported != tag)
                return Outcome.Failed;

            if (update is null || !hasNetwork())
                return Outcome.Deferred;

            using var process = CancellationTokenSource.CreateLinkedTokenSource(token, owner.Token);
            var resultHosts = new ExtractorResultHosts(update.Operation, OutboundProvider.YouTubeMusic);
            var resolved = false;
            var networkError = false;
            var refused = false;
            exitCode = await boundary.SendAsync(update, OutboundProvider.YouTubeMusic,
                () => host.RunAsync(directory, compiled,
                ["--simulate", "--dump-single-json", "--no-playlist", "--socket-timeout", "15", "-f", "bestaudio/best", "--", url],
                staging, line =>
                {
                    if (line.Stream == ExtractorStream.Stdout && RouteCounters.Extractor.TryTake(line.Text))
                        return;
                    if (line.Stream == ExtractorStream.Stdout && line.Text.StartsWith(ExtractorResultHosts.Redirect, StringComparison.Ordinal))
                    {
                        if (!resultHosts.AllowsRedirect(line.Text[ExtractorResultHosts.Redirect.Length..]))
                            throw new OutboundBlockedException();
                    }
                    else if (line.Stream == ExtractorStream.Stdout && IsResolvedVideo(line.Text))
                    {
                        if (resultHosts.ReadPair(line.Text) is null)
                            throw new OutboundBlockedException();
                        resolved = true;
                    }
                    else
                    {
                        networkError |= IsNetworkError(line.Text);
                        refused |= IsRefusal(line.Text);
                    }
                }, process.Token, () => boundary.CheckPreferences(update, OutboundProvider.YouTubeMusic)),
                exit => exit == 0 && resolved, process.Token, owner.Token).ConfigureAwait(false);

            if (exitCode == 0 && resolved)
                return Outcome.Passed;

            return networkError || refused || !hasNetwork() ? Outcome.Deferred : Outcome.Failed;
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The owner turned YouTube or the automatic updates off meanwhile: that says nothing about the version.
            throw new OutboundServiceDisabledException();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return hasNetwork() ? Outcome.Failed : Outcome.Deferred;
        }
        catch (IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Outcome.Failed;
        }
        catch (OutboundBlockedException)
        {
            return Outcome.Failed;
        }
    }

    private static bool IsResolvedVideo(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(id.GetString());
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // YouTube asks for a sign-in or limits the requests of this address: any version would get that answer, so this one is not tested.
    private static bool IsRefusal(string text) => text.StartsWith("ERROR:", StringComparison.Ordinal) &&
        new[] { "not a bot", "HTTP Error 429", "rate-limited" }.Any(reason => text.Contains(reason, StringComparison.OrdinalIgnoreCase));

    private static bool IsNetworkError(string text) => new[]
    {
        "Network is unreachable", "No route to host", "Temporary failure in name resolution",
        "Name or service not known", "Connection reset", "Connection refused", "timed out",
        "No address associated with hostname",
    }.Any(reason => text.Contains(reason, StringComparison.OrdinalIgnoreCase));
}
