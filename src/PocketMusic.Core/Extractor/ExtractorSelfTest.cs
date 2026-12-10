using System.Text.Json;
using PocketMusic.Core.Metadata.Outbound;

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

            var resolved = false;
            var networkError = false;
            exitCode = await boundary.SendAsync(update, OutboundProvider.YouTubeMusic,
                () => host.RunAsync(directory, compiled,
                ["--simulate", "--dump-single-json", "--no-playlist", "--socket-timeout", "15", "--", url],
                staging, line =>
                {
                    if (line.Stream == ExtractorStream.Stdout)
                        resolved |= IsResolvedVideo(line.Text);
                    else
                        networkError |= IsNetworkError(line.Text);
                }, token), exit => exit == 0 && resolved, token).ConfigureAwait(false);

            if (exitCode == 0 && resolved)
                return Outcome.Passed;

            return networkError || !hasNetwork() ? Outcome.Deferred : Outcome.Failed;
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

    private static bool IsNetworkError(string text) => new[]
    {
        "Network is unreachable", "No route to host", "Temporary failure in name resolution",
        "Name or service not known", "Connection reset", "Connection refused", "timed out",
        "No address associated with hostname",
    }.Any(reason => text.Contains(reason, StringComparison.OrdinalIgnoreCase));
}
