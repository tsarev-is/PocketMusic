using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// The process failed as a whole (its exit code), after the events of its items.
/// </summary>
/// <param name="Error">
/// The class of the error of the process.
/// </param>
/// <param name="Code">
/// The technical code.
/// </param>
public sealed class EngineFailedException(EngineError Error, string Code) : IOException("The download process failed: " + Code.Split('\n')[0] + ".")
{
    /// <summary>
    /// Gets the class of the error.
    /// </summary>
    public EngineError Error { get; } = Error;

    /// <summary>
    /// Gets the technical code.
    /// </summary>
    public string Code { get; } = Code;

    /// <summary>
    /// Gets how long the source asked to wait, when it did.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>
/// Downloads the items of a unit into staging and reports per item.
/// </summary>
public interface IDownloadEngine
{
    /// <summary>
    /// Pins the engine version for the jobs of a unit; the version is written to the jobs before the process starts.
    /// </summary>
    /// <param name="persist">
    /// Writes the version to the jobs.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the wait.
    /// </param>
    /// <returns>
    /// The pinned version.
    /// </returns>
    Task<string> PinVersionAsync(Func<string, CancellationToken, Task> persist, CancellationToken cancellationToken);

    /// <summary>
    /// Runs one process.
    /// </summary>
    /// <param name="unit">
    /// The process: an album with its missing tracks, or a track.
    /// </param>
    /// <param name="stagingRoot">
    /// The staging folder of the unit's owner.
    /// </param>
    /// <param name="version">
    /// The pinned version.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the process; partial files stay.
    /// </param>
    /// <returns>
    /// The events of the items; a failed process throws <see cref="EngineFailedException"/> after them.
    /// </returns>
    IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version, CancellationToken cancellationToken);
}

/// <summary>
/// The engine of M2: yt-dlp in the APK, every process through the outbound boundary with the operation «Download».
/// </summary>
public sealed class YtDlpDownloadEngine(IExtractorRuntime runtime, ILogger<YtDlpDownloadEngine> logger, IEnumerable<ISource>? sources = null) : IDownloadEngine
{
    /// <inheritdoc />
    public async Task<string> PinVersionAsync(Func<string, CancellationToken, Task> persist, CancellationToken cancellationToken)
    {
        var version = await runtime.PinActiveVersionAsync((v, token) => persist(v.Id, token), cancellationToken).ConfigureAwait(false);
        return version.Id;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version, CancellationToken cancellationToken)
    {
        var capability = unit.Owner.Kind == DownloadKind.Link ? SourceCapabilities.Resolve : SourceCapabilities.Download;
        var source = sources?.FirstOrDefault(s => s.Handles(ProviderOf(unit.Owner.Source)) && s.Capabilities.HasFlag(capability));
        return source?.RunAsync(unit, stagingRoot, version, cancellationToken)
            ?? RunExtractorAsync(runtime, logger, unit, stagingRoot, version, cancellationToken);
    }

    internal static async IAsyncEnumerable<EngineEvent> RunExtractorAsync(IExtractorRuntime runtime, ILogger logger,
        DownloadUnit unit, string stagingRoot, string version, [EnumeratorCancellation] CancellationToken cancellationToken,
        AlbumEdition? edition = null, Func<EngineError?, Task>? recordHealth = null, IReadOnlyList<string>? arguments = null)
    {
        var provider = ProviderOf(unit.Owner.Source);
        // The label is created by the owner's action and carries its network condition through every retry.
        var intent = unit.Intent;
        var owner = unit.Owner;
        // A source that resolved the item itself gives the whole command; the extractor then only transfers what it was given.
        var listing = arguments is null && owner.Kind == DownloadKind.Link && owner.Link?.Type is LinkType.Playlist or LinkType.Album;
        var args = arguments?.ToList() ?? (listing ? new List<string> { "--flat-playlist", "--dump-single-json", "--", owner.Url! }
            : YtDlpProtocol.Arguments(unit, stagingRoot).ToList());
        var unknownCollection = arguments is null && owner.Kind == DownloadKind.Link && owner.Url is { } url && DownloadLinks.Parse(url)?.Type == LinkType.Unknown;
        if (unknownCollection)
            args.InsertRange(0, ["--playlist-end", (LinkOutput.DiscoveryLimit + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        var lines = runtime.RunAsync(intent, provider, args, stagingRoot, version, cancellationToken);
        await using var enumerator = lines.GetAsyncEnumerator(cancellationToken);
        ItemFailed? lastError = null;
        // The last error that names no item and came while none ran: what the process itself failed with.
        ItemFailed? ownError = null;
        // The item of a list the process works on; an error without an ID is about it.
        ItemStarted? running = null;
        var reached = false;
        // The process of one track has no other its error could belong to.
        var single = arguments is not null || unit.Tracks.Count == 1;
        TimeSpan? retryAfter = null;
        var problems = new Dictionary<string, EngineError>();
        // stdout and stderr are read independently (Android): a format error may come before the format list that explains it.
        // Such an error is held and classified once both streams have drained.
        var deferred = new List<ItemFailed>();
        var completed = false;
        var ended = false;
        ExtractorProcessException? processFailure = null;
        while (true)
        {
            EngineEvent? item = null;
            try
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    ended = true;
                }
                else
                {
                    var line = enumerator.Current;
                    var output = line.Text;
                    retryAfter = line.Stream == ExtractorStream.Stdout && YtDlpProtocol.RetryAfter(output) is { } wait && !(retryAfter > wait) ? wait : retryAfter;
                    if (line.Stream == ExtractorStream.Stdout && (listing && output.StartsWith('{') || output.StartsWith("PMPLAYLIST\t", StringComparison.Ordinal)))
                        item = LinkOutput.Collection(listing ? output : output[11..], owner, edition);
                    else if (line.Stream == ExtractorStream.Stdout && output.StartsWith("PMCHECK\t", StringComparison.Ordinal))
                    {
                        EngineEvent? diagnostic = null;
                        using var doc = System.Text.Json.JsonDocument.Parse(output[8..]);
                        var key = doc.RootElement.Text("id") ?? "";
                        if (LinkOutput.FormatProblem(doc.RootElement) is { } problem)
                        {
                            problems[key] = problem;
                            if (problem == EngineError.Live)
                            {
                                lastError = new(problem, doc.RootElement.Text("live_status")!) { SourceId = key };
                                diagnostic = lastError;
                            }
                        }
                        item = diagnostic;
                    }
                    else
                        item = YtDlpProtocol.Parse(output, line.Stream == ExtractorStream.Stderr, owner);
                    if (line.Stream == ExtractorStream.Stderr && output.Contains("no impersonate target", StringComparison.OrdinalIgnoreCase))
                        lastError = new(EngineError.Unsupported, "impersonation");
                    if (item is ItemFailed failed)
                    {
                        if (lastError?.Code == "impersonation") failed = failed with { Error = EngineError.Unsupported, Code = "impersonation" };
                        failed = Settle(failed);
                        if (!single && failed is { SourceId: null, Index: null })
                        {
                            // Only an error that may pass (the connection broke) is one of the tracks behind it too.
                            ownError = !reached || failed.Error == EngineError.Transient ? failed : null;
                            if (running is not null)
                                failed = failed with { SourceId = running.SourceId, Index = running.Index };
                        }
                        else
                        {
                            ownError = null;
                            reached = true;
                        }

                        lastError = failed;
                        item = failed;
                        if (failed.Error == EngineError.FormatUnsupported)
                        {
                            deferred.Add(failed);
                            item = null;
                        }
                    }
                    if (item is ItemStarted started)
                    {
                        ownError = null;
                        running = started;
                        reached = true;
                    }
                    else if (item is ItemFinished)
                        running = null;
                    completed |= item is ItemFinished or LinkCollection;
                }
            }
            catch (ExtractorProcessException exception)
            {
                processFailure = exception;
            }
            catch (OutboundWifiRequiredException)
            {
                throw new EngineFailedException(EngineError.Transient, "wifi_required");
            }
            catch (OutboundServiceDisabledException)
            {
                throw new EngineFailedException(EngineError.SourceDisabled, "service_disabled");
            }
            catch (OutboundBlockedException)
            {
                throw new EngineFailedException(EngineError.Blocked, "outbound_blocked");
            }

            if (ended || processFailure is not null)
            {
                foreach (var held in deferred)
                {
                    var settled = Settle(held);
                    if (ReferenceEquals(lastError, held)) lastError = settled;
                    yield return settled;
                }
                if (lastError is not null) lastError = Settle(lastError);

                if (processFailure is not null)
                {
                    // A process that ended without saying why (the system took its memory) tells nothing about the tracks it left: they are
                    // tried again. The error of one item of a list is that item's alone, also when only the item that ran tells whose it is.
                    var exit = "exit_" + processFailure.ExitCode;
                    await RecordAsync(lastError?.Error ?? EngineError.Unavailable, lastError?.Code ?? exit).ConfigureAwait(false);
                    var error = (single ? lastError : ownError) ?? new(EngineError.Other, exit);
                    logger.LogInformation("Download process ended with {ExitCode} ({Code}).", processFailure.ExitCode, error.Code.Split('\n')[0]);
                    throw new EngineFailedException(error.Error, error.Code) { RetryAfter = retryAfter };
                }

                if (!completed && lastError is null)
                    lastError = new(EngineError.Unavailable, "no_output");
                await RecordAsync(lastError?.Error, lastError?.Code).ConfigureAwait(false);
                if (!completed && lastError is not null)
                    throw new EngineFailedException(lastError.Error, lastError.Code) { RetryAfter = retryAfter };
                break;
            }

            if (item is not null)
            {
                // Some generic extractors return full video entries even in flat mode. Stop the
                // discovery process before a collection item can be attributed to the single link.
                if (owner is { Kind: DownloadKind.Link, Link.Type: LinkType.Unknown } && item is ItemStarted { Index: > 0 })
                {
                    yield return new PlaylistDiscovered();
                    yield break;
                }
                yield return item;
            }
        }

        ItemFailed Settle(ItemFailed failed) =>
            failed.Error == EngineError.FormatUnsupported
                && problems.TryGetValue(failed.SourceId ?? (problems.Count == 1 ? problems.Keys.First() : ""), out var problem)
                ? failed with { Error = problem }
                : failed;

        async Task RecordAsync(EngineError? error, string? code)
        {
            var outcome = error switch
            {
                null => ExtractionOutcome.Success,
                EngineError.ExtractorBroken => ExtractionOutcome.ExtractorBroken,
                EngineError.Transient => ExtractionOutcome.Network,
                EngineError.Blocked => ExtractionOutcome.Blocked,
                _ => ExtractionOutcome.Other,
            };
            await runtime.RecordExtractionAsync(version, owner.TargetRef, outcome, cancellationToken).ConfigureAwait(false);
            if (recordHealth is not null)
                await recordHealth(error == EngineError.Transient && code == "connection" ? EngineError.Blocked : error).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The provider of a source name stored in the job.
    /// </summary>
    /// <param name="source">
    /// The stored name.
    /// </param>
    /// <returns>
    /// The provider; an unknown name is another site of the extractor.
    /// </returns>
    public static OutboundProvider ProviderOf(string? source)
    {
        return source switch
        {
            "YouTube" => OutboundProvider.YouTube,
            "YouTubeMusic" => OutboundProvider.YouTubeMusic,
            "SoundCloud" => OutboundProvider.SoundCloud,
            SourceIds.Bandcamp => OutboundProvider.Bandcamp,
            SourceIds.Soulseek => OutboundProvider.Soulseek,
            _ => OutboundProvider.ExtractorSite,
        };
    }
}
