using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Extractor;

internal sealed partial class ExtractorRuntime
{
    private const string GrantedResult = "PMGRANTED\t";
    private const string GrantedUrls = GrantedResult + ExtractorResultHosts.AddressFields;

    internal sealed record GrantedStream(OutboundIntent Intent, OutboundProvider Provider, Uri Page, Uri Stream, string Version);

    internal async Task<GrantedStream> ResolveGrantedAsync(OutboundIntent intent, OutboundProvider provider, Uri page,
        string stagingDir, string version, CancellationToken token)
    {
        await CheckGrantedInputAsync(intent, provider, page, stream: false, token).ConfigureAwait(false);
        var staging = CreateGrantedStaging(stagingDir);
        try
        {
            var urls = await RunGrantedStepAsync(intent, provider,
                ["--simulate", "--no-playlist", "--no-cache-dir", "--print", GrantedUrls, "--", page.AbsoluteUri],
                staging, version, token).ConfigureAwait(false);
            return new(intent, provider, urls.Page, urls.Stream, version);
        }
        finally
        {
            ExtractorVersionStore.Delete(staging);
        }
    }

    internal async Task<string> DownloadGrantedAsync(GrantedStream resolved, string stagingDir, CancellationToken token)
    {
        var (intent, provider, page, stream, version) = resolved;
        await CheckGrantedInputAsync(intent, provider, page, stream: false, token).ConfigureAwait(false);
        await CheckGrantedInputAsync(intent, provider, stream, stream: true, token).ConfigureAwait(false);
        var staging = CreateGrantedStaging(stagingDir);
        var path = Path.Combine(staging, "download");
        var completed = false;
        try
        {
            await RunGrantedStepAsync(intent, provider,
                ["--no-simulate", "--no-playlist", "--no-cache-dir", "--print", "after_move:" + GrantedUrls,
                    "-o", path, "--", stream.AbsoluteUri], staging, version, token, output: path).ConfigureAwait(false);
            completed = true;
            return path;
        }
        finally
        {
            if (!completed)
                ExtractorVersionStore.Delete(staging);
        }
    }

    private async Task CheckGrantedInputAsync(OutboundIntent intent, OutboundProvider provider, Uri uri, bool stream, CancellationToken token)
    {
        if (!OutboundRegistry.AllowsProcess(intent.Operation, provider) ||
            !OutboundRegistry.AllowsProcessResult(intent.Operation, provider, uri, stream))
            throw await _boundary.BlockedAsync(intent, provider, token).ConfigureAwait(false);
        _boundary.CheckPreferences(intent, provider);
    }

    private async Task<(Uri Page, Uri Stream)> RunGrantedStepAsync(OutboundIntent intent, OutboundProvider provider,
        IReadOnlyList<string> args, string staging, string version, CancellationToken token, string? output = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, intent.OwnerCancellation, _boundary.ServiceLifetime(provider));
        await HoldVersionAsync(version, stop.Token).ConfigureAwait(false);
        var resultHosts = new ExtractorResultHosts(intent.Operation, provider);
        (Uri Page, Uri Stream) result;
        try
        {
            using var turn = await intent.TakeTurnAsync(_boundary.Turns, provider, stop.Token).ConfigureAwait(false);
            result = await _boundary.SendAsync(intent, provider, async () =>
            {
                string? urls = null;
                var multipleResults = false;
                var exit = await _host.RunAsync(_store.DirectoryOf(version), true, args, staging, line =>
                {
                    if (line.Stream != ExtractorStream.Stdout)
                        return;
                    if (line.Text.StartsWith(GrantedResult, StringComparison.Ordinal))
                    {
                        multipleResults |= urls is not null;
                        urls = line.Text[GrantedResult.Length..];
                    }
                    if (line.Text.StartsWith(ExtractorResultHosts.Redirect, StringComparison.Ordinal) &&
                        !resultHosts.AllowsRedirect(line.Text[ExtractorResultHosts.Redirect.Length..]))
                        throw new OutboundBlockedException();
                }, stop.Token, CheckAtLaunch, ExtractorStopMode.Immediate, quiet: intent.IsBackground || !intent.Interactive && output is not null).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (exit != 0)
                    throw new ExtractorProcessException(exit);
                if (multipleResults || urls is null || resultHosts.ReadPair(urls) is not { } parsed)
                    throw new OutboundBlockedException();
                if (output is not null && !File.Exists(output))
                    throw new IOException("The extractor did not produce the staged file.");
                return parsed;
            }, _ => true, stop.Token, ownerCancellation: intent.OwnerCancellation).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseVersionAsync(version).ConfigureAwait(false);
        }

        stop.Token.ThrowIfCancellationRequested();
        _boundary.CheckPreferences(intent, provider);
        return result;

        void CheckAtLaunch()
        {
            _boundary.CheckPreferences(intent, provider);
            PlaybackDeferredException.ThrowIfHeld(intent.MayDispatch);
        }
    }

    private static string CreateGrantedStaging(string parent)
    {
        if (!Path.IsPathFullyQualified(parent))
            throw new ArgumentException("Extraction staging must be an absolute path.", nameof(parent));
        return Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N"))).FullName;
    }
}
