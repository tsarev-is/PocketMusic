using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Extractor;

internal sealed partial class ExtractorRuntime : IExtractorRuntime
{
    internal const string ChannelKey = "extractor.channel";
    internal const string AutomaticKey = ExternalServices.AutomaticUpdateKey;
    internal const string LastCheckKey = "extractor.last-check";
    private static readonly TimeSpan RollbackWindow = TimeSpan.FromHours(72);
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);
    internal static readonly TimeSpan CheckFlex = CheckInterval / 20;

    private readonly ExtractorVersionStore _store;
    private readonly IExtractorHost _host;
    private readonly IExtractorVersionReferences? _references;
    private readonly GitHubExtractorReleases _releases;
    private readonly OutboundBoundary _boundary;
    private readonly ExtractorSelfTest _selfTest;
    private readonly IAppSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Func<bool> _hasNetwork;
    private readonly byte[] _publicKey;
    private readonly string _fingerprint;
    private readonly string _apkKey;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly Dictionary<string, int> _running = new(StringComparer.Ordinal);
    private readonly object _statusLock = new();
    private ExtractorStatus _status;
    private VersionPointer _pointer;
    private bool _ready;

    public ExtractorRuntime(ExtractorVersionStore store, IExtractorHost host, IExtractorVersionReferences? references,
        HttpClient http, OutboundBoundary boundary, byte[] publicKey, string fingerprint, string testUrl, string staging, string apkKey,
        Func<bool> hasNetwork, IAppSettings settings, TimeProvider clock, ILogger<ExtractorRuntime> logger)
    {
        _store = store;
        _host = host;
        _references = references;
        _releases = new GitHubExtractorReleases(http);
        _boundary = boundary;
        _selfTest = new ExtractorSelfTest(host, testUrl, staging, hasNetwork, clock, boundary);
        _settings = settings;
        _clock = clock;
        _logger = logger;
        _hasNetwork = hasNetwork;
        _publicKey = publicKey;
        _fingerprint = fingerprint;
        _apkKey = apkKey;
        _pointer = store.Read();
        if (_pointer.Rollback is { Time: null } rollback && _pointer.ActivatedAt is { } rollbackTime)
            _pointer = _pointer with { Rollback = rollback with { Time = rollbackTime } };

        _status = new ExtractorStatus(ExtractorVersionStore.Describe(_pointer.Active), Previous(_pointer),
            _settings.Get(ChannelKey) == "nightly" ? ExtractorChannel.Nightly : ExtractorChannel.Stable,
            _settings.Get(AutomaticKey) != "off", false, ReadLastCheck(), _pointer.Rollback, _store.BundledId);
    }

    public ExtractorStatus Status => Volatile.Read(ref _status);
    public ExtractorVersion ActiveVersion => Status.Active;
    public event EventHandler? StatusChanged;

    public Task EnsureReadyAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => PrepareAsync(cancellationToken), cancellationToken);

    private async Task<bool> PrepareAsync(CancellationToken cancellationToken, OutboundIntent? update = null)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ready && _pointer.Apk == _apkKey)
                return true;
            if (_ready && update is null)
                return false;

            if (!_ready)
            {
                await _host.PreparePythonAsync(cancellationToken).ConfigureAwait(false);
                await _store.EnsureBundledAsync(_host, cancellationToken).ConfigureAwait(false);
            }

            var next = _pointer;
            if (!_store.Exists(next.Active))
            {
                next = next.SwitchTo(_store.BundledId, null, _clock.GetUtcNow());
            }
            else if (next.Apk != _apkKey)
            {
                var active = ExtractorVersionStore.Describe(next.Active);
                var bundled = ExtractorVersionStore.Describe(_store.BundledId);
                if (active.IsBundled && active.Id != bundled.Id ||
                    Version.Parse(bundled.Number) > Version.Parse(active.Number))
                {
                    next = next.SwitchTo(bundled.Id, active.Id, _clock.GetUtcNow());
                }
                else if (!active.IsBundled)
                {
                    var outcome = await _selfTest.CheckAsync(_store.DirectoryOf(active.Id), active.Number,
                        compiled: true, cancellationToken, update).ConfigureAwait(false);
                    if (outcome == ExtractorSelfTest.Outcome.Deferred)
                    {
                        // Keep the previous APK key until a permitted update check can resolve the test URL.
                        _ready = true;
                        return false;
                    }

                    if (outcome == ExtractorSelfTest.Outcome.Failed)
                        next = next.SwitchTo(bundled.Id, null, _clock.GetUtcNow());
                }
            }

            if (next.Previous is { } previous && !_store.Exists(previous))
                next = next with { Previous = null };

            if (next.Apk != _apkKey || next != _pointer)
                Commit(next with { Apk = _apkKey });

            await CollectAsync().ConfigureAwait(false);
            _ready = true;
            return true;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <summary>
    /// Starts the resident extractor of the active version ahead, so that the next extraction the owner waits for does not wait for Python.
    /// It sends nothing.
    /// </summary>
    /// <param name="cancellationToken">
    /// Gives up the preparation.
    /// </param>
    /// <returns>
    /// A task that completes when the extractor is started.
    /// </returns>
    internal async Task WarmAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await _host.WarmAsync(_store.DirectoryOf(ActiveVersion.Id), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the resident extractor: the system is short of memory.
    /// </summary>
    internal void Unload() => _host.Unload();

    public async Task<ExtractorVersion> PinActiveVersionAsync(
        Func<ExtractorVersion, CancellationToken, Task> persist, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var version = ActiveVersion;
            await persist(version, cancellationToken).ConfigureAwait(false);
            return version;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async IAsyncEnumerable<ExtractorLine> RunAsync(OutboundIntent? operation, OutboundProvider provider,
        IReadOnlyList<string> args, string stagingDir, string version,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (operation is null || operation.Operation is OutboundOperation.CoverFromSources or OutboundOperation.ExtractorUpdate ||
            // An ordinary podcast has nothing for the extractor.
            operation.Operation is OutboundOperation.PodcastFeed or OutboundOperation.PodcastEpisode && !operation.Videos ||
            !OutboundRegistry.AllowsProcess(operation.Operation, provider))
            throw await _boundary.BlockedAsync(operation, provider, cancellationToken).ConfigureAwait(false);

        _boundary.CheckPreferences(operation, provider);
        if (!Path.IsPathFullyQualified(stagingDir))
            throw new ArgumentException("Extraction staging must be an absolute path.", nameof(stagingDir));

        var serviceLifetime = _boundary.ServiceLifetime(provider);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operation.OwnerCancellation, serviceLifetime);
        try
        {
            await HoldVersionAsync(version, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (serviceLifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new OutboundServiceDisabledException();
        }
        var selectedSites = provider == OutboundProvider.ExtractorSite ? args.SkipWhile(arg => arg != "--").Skip(1)
            .Select(arg => Uri.TryCreate(arg, UriKind.Absolute, out var address) ? address.Authority : null)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var resultHosts = new ExtractorResultHosts(operation.Operation, provider, selectedSites);
        IReadOnlyList<string> command = args.Contains("--no-simulate")
            ? ["--print", "after_move:" + ExtractorResultHosts.Route + ExtractorResultHosts.AddressFields, .. args] : args;
        var verifiedDownload = false;
        var channel = Channel.CreateBounded<ExtractorLine>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });
        var process = Task.Run(async () =>
        {
            try
            {
                // An interactive process holds the turn of its source while it runs: the background ones wait so long.
                using var turn = await operation.TakeTurnAsync(_boundary.Turns, provider, stop.Token).ConfigureAwait(false);
                var exit = await _boundary.SendAsync(operation, provider,
                    async () =>
                    {
                        // The turn is decided again as the process starts: the owner may have pressed a track while background work
                        // waited for its journal.
                        if (operation.IsBackground)
                            await _boundary.Turns.WaitForInteractiveAsync(provider, stop.Token).ConfigureAwait(false);
                        return await _host.RunAsync(_store.DirectoryOf(version), true, command, stagingDir, RelayLine, stop.Token,
                            () =>
                            {
                                _boundary.CheckPreferences(operation, provider);
                                operation.Timeline?.Invoke(NetworkTracks.NetworkStartStage.Extract);
                            }, resident: operation.Interactive || operation.ForStock, started: operation.Launched,
                            // Only a download: every look-up of an address or a list has a limit of time, which QuickJS could miss at a low priority.
                            quiet: !operation.Interactive && args.Contains("--no-simulate")).ConfigureAwait(false);
                    },
                    result => result == 0, stop.Token,
                    ownerCancellation: cancellationToken, serviceRevocation: serviceLifetime).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                channel.Writer.TryComplete(exit == 0 ? null : new ExtractorProcessException(exit));
            }
            catch (OperationCanceledException) when (serviceLifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                channel.Writer.TryComplete(new OutboundServiceDisabledException());
            }
            catch (Exception exception)
            {
                channel.Writer.TryComplete(exception);
            }
        });

        try
        {
            await foreach (var line in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return line;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await process.ConfigureAwait(false);
            await ReleaseVersionAsync(version).ConfigureAwait(false);
        }

        void RelayLine(ExtractorLine line)
        {
            if (line.Stream == ExtractorStream.Stdout)
            {
                var output = line.Text;
                if (RouteCounters.Extractor.TryTake(output))
                    return;
                if (output.StartsWith(ExtractorResultHosts.Redirect, StringComparison.Ordinal))
                {
                    if (!resultHosts.AllowsRedirect(output[ExtractorResultHosts.Redirect.Length..]))
                        throw new OutboundBlockedException();
                    return;
                }
                if (output.StartsWith(ExtractorResultHosts.Route, StringComparison.Ordinal))
                {
                    if (resultHosts.ReadPair(output[ExtractorResultHosts.Route.Length..]) is null)
                        throw new OutboundBlockedException();
                    verifiedDownload = true;
                    return;
                }
                if (output.StartsWith("PMDONE\t", StringComparison.Ordinal))
                {
                    if (!verifiedDownload)
                        throw new OutboundBlockedException();
                    verifiedDownload = false;
                }
                else if (output.StartsWith("PMMETA\t", StringComparison.Ordinal) && resultHosts.ReadPair(output[7..]) is null ||
                         output.StartsWith("PMPLAYLIST\t", StringComparison.Ordinal) && !resultHosts.AllowsListing(output[11..]) ||
                         output.StartsWith('{') && (operation.Operation is OutboundOperation.Preview or OutboundOperation.DiscoveryCandidates or OutboundOperation.NetworkTrackStream
                             or OutboundOperation.PodcastEpisode
                             ? resultHosts.ReadPair(output) is null : !resultHosts.AllowsListing(output)))
                    throw new OutboundBlockedException();
            }
            channel.Writer.WriteAsync(line, stop.Token).AsTask().GetAwaiter().GetResult();
        }
    }

    private async Task HoldVersionAsync(string version, CancellationToken token)
    {
        await EnsureReadyAsync(token).ConfigureAwait(false);
        await _stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_store.Exists(version))
                throw new FileNotFoundException("The selected extractor version is unavailable.", version);

            _running[version] = _running.GetValueOrDefault(version) + 1;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private async Task ReleaseVersionAsync(string version)
    {
        await _stateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (--_running[version] == 0)
                _running.Remove(version);

            await CollectAsync().ConfigureAwait(false);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async Task<ExtractorUpdateResult> CheckForUpdateAsync(CancellationToken cancellationToken = default) =>
        (await CheckAsync(automatic: false, cancellationToken).ConfigureAwait(false)).GetValueOrDefault(ExtractorUpdateResult.Failed);

    internal Task<ExtractorUpdateResult?> CheckAutomaticallyAsync(CancellationToken cancellationToken) =>
        CheckAsync(automatic: true, cancellationToken);

    private async Task<ExtractorUpdateResult?> CheckAsync(bool automatic, CancellationToken cancellationToken)
    {
        await _checkGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var started = false;
        try
        {
            var status = Status;
            var checkStarted = _clock.GetUtcNow();
            // Periodic jobs may start at either edge of their flex window.
            if (automatic && (!status.AutomaticUpdates ||
                !OwnerRun.IsAsked && status.LastCheck is { } last && checkStarted - (last.StartedAt ?? last.Time) < CheckInterval - CheckFlex))
            {
                return null;
            }

            started = true;
            ChangeStatus(current => current with { IsChecking = true });
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3), _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

            ExtractorUpdateResult result;
            try
            {
                var update = OutboundIntent.Update(automatic);
                var ready = await Task.Run(() => PrepareAsync(linked.Token, update), linked.Token).ConfigureAwait(false);
                result = ready || !_hasNetwork()
                    ? await UpdateAsync(status.Channel, update, linked.Token).ConfigureAwait(false)
                    : ExtractorUpdateResult.WaitingForNetwork;
            }
            catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                result = ExtractorUpdateResult.TryLater;
            }
            catch (HttpRequestException exception) when (!_hasNetwork() ||
                exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError)
            {
                result = ExtractorUpdateResult.NoNetwork;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                result = _hasNetwork() ? ExtractorUpdateResult.TryLater : ExtractorUpdateResult.NoNetwork;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or InvalidOperationException
                or UnauthorizedAccessException or InvalidDataException)
            {
                result = _hasNetwork() ? ExtractorUpdateResult.Failed : ExtractorUpdateResult.NoNetwork;
                _logger.LogWarning("Extractor update failed ({ErrorType}).", exception.GetType().Name);
            }

            var check = new ExtractorCheck(_clock.GetUtcNow(), result, checkStarted);
            _settings.Set(LastCheckKey, JsonSerializer.Serialize(check, ExtractorJsonContext.Default.ExtractorCheck));
            ChangeStatus(current => current with { LastCheck = check });
            _logger.LogInformation("Extractor update check finished with {Result}.", result);
            return result;
        }
        finally
        {
            if (started)
                ChangeStatus(current => current with { IsChecking = false });

            _checkGate.Release();
        }
    }

    private async Task<ExtractorUpdateResult> UpdateAsync(ExtractorChannel channel, OutboundIntent update, CancellationToken cancellationToken)
    {
        var automatic = update.Automatic;
        if (!_hasNetwork())
        {
            if (automatic)
                await _boundary.RecordOfflineUpdateAsync(update, cancellationToken).ConfigureAwait(false);
            return ExtractorUpdateResult.NoNetwork;
        }

        var release = await _releases.LatestAsync(channel, update, cancellationToken).ConfigureAwait(false);
        var tag = release.Tag;
        if (ActiveVersion.Number == tag)
            return ExtractorUpdateResult.Current;

        if (automatic && await IsRejectedAsync(tag, cancellationToken).ConfigureAwait(false))
            return ExtractorUpdateResult.Rejected;

        var incoming = _store.Incoming;
        var verified = _store.Verified;
        var savedTag = Path.Combine(verified, "tag");
        var reusable = File.Exists(savedTag) && File.ReadAllText(savedTag) == tag
            && File.Exists(Path.Combine(verified, ExtractorVersionStore.Zipapp))
            && File.Exists(Path.Combine(verified, GitHubExtractorReleases.Hashes))
            && File.Exists(Path.Combine(verified, GitHubExtractorReleases.Signature));
        ExtractorVersionStore.Delete(incoming);
        try
        {
            if (!reusable)
            {
                ExtractorVersionStore.Delete(verified);
                if (!release.Assets.TryGetValue(GitHubExtractorReleases.Signature, out var signature))
                    return ExtractorUpdateResult.BadSignature;

                if (!release.Assets.TryGetValue(GitHubExtractorReleases.Hashes, out var sums) ||
                    !release.Assets.TryGetValue(ExtractorVersionStore.Zipapp, out var zipapp))
                {
                    return ExtractorUpdateResult.MissingAsset;
                }

                Directory.CreateDirectory(incoming);
                await _releases.FetchAsync(sums, Path.Combine(incoming, GitHubExtractorReleases.Hashes), 256 * 1024, update, cancellationToken).ConfigureAwait(false);
                await _releases.FetchAsync(signature, Path.Combine(incoming, GitHubExtractorReleases.Signature), 256 * 1024, update, cancellationToken).ConfigureAwait(false);
                await _releases.FetchAsync(zipapp, Path.Combine(incoming, ExtractorVersionStore.Zipapp), 20 * 1024 * 1024, update, cancellationToken).ConfigureAwait(false);
            }

            var candidate = reusable ? verified : incoming;
            var hashBytes = await File.ReadAllBytesAsync(Path.Combine(candidate, GitHubExtractorReleases.Hashes), cancellationToken).ConfigureAwait(false);
            var signatureBytes = await File.ReadAllBytesAsync(Path.Combine(candidate, GitHubExtractorReleases.Signature), cancellationToken).ConfigureAwait(false);
            var check = ReleaseVerifier.Verify(_publicKey, _fingerprint, hashBytes, signatureBytes, Path.Combine(candidate, ExtractorVersionStore.Zipapp));
            if (check != ReleaseCheck.Ok)
            {
                ExtractorVersionStore.Delete(verified);
                return check is ReleaseCheck.HashMismatch or ReleaseCheck.NotListed
                    ? ExtractorUpdateResult.HashMismatch : ExtractorUpdateResult.BadSignature;
            }

            if (!reusable)
            {
                File.WriteAllText(Path.Combine(incoming, "tag"), tag);
                Directory.Move(incoming, verified);
            }

            var test = await _selfTest.CheckAsync(verified, tag, compiled: false, cancellationToken, update).ConfigureAwait(false);
            if (test == ExtractorSelfTest.Outcome.Deferred)
                return ExtractorUpdateResult.WaitingForNetwork;
            if (test == ExtractorSelfTest.Outcome.Failed)
            {
                ExtractorVersionStore.Delete(verified);
                return ExtractorUpdateResult.SelfTestFailed;
            }

            try
            {
                await _host.CompileAsync(verified, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                ExtractorVersionStore.Delete(verified);
                _logger.LogWarning("Extractor bytecode preparation failed ({ErrorType}).", exception.GetType().Name);
                return ExtractorUpdateResult.SelfTestFailed;
            }

            return await ActivateAsync(tag, automatic, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExtractorVersionStore.Delete(incoming);
        }
    }

    private async Task<bool> IsRejectedAsync(string tag, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return IsRejected(tag);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private bool IsRejected(string tag) => _pointer.Rejected.Contains(tag, StringComparer.Ordinal);

    private async Task<ExtractorUpdateResult> ActivateAsync(string tag, bool automatic, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (ActiveVersion.Number == tag)
            {
                ExtractorVersionStore.Delete(_store.Verified);
                return ExtractorUpdateResult.Current;
            }

            if (automatic && IsRejected(tag))
            {
                ExtractorVersionStore.Delete(_store.Verified);
                return ExtractorUpdateResult.Rejected;
            }

            if (_store.Exists(tag))
            {
                // A reinstalled tag may still be in use. Its signed bytes must match before reusing its immutable directory.
                var signed = Path.Combine(_store.Verified, ExtractorVersionStore.Zipapp);
                var installed = Path.Combine(_store.DirectoryOf(tag), ExtractorVersionStore.Zipapp);
                using var first = File.OpenRead(signed);
                using var second = File.OpenRead(installed);
                if (!SHA256.HashData(first).SequenceEqual(SHA256.HashData(second)))
                {
                    ExtractorVersionStore.Delete(_store.Verified);
                    return ExtractorUpdateResult.HashMismatch;
                }

                ExtractorVersionStore.Delete(_store.Verified);
            }
            else
            {
                _store.Install(_store.Verified, tag);
            }

            var next = _pointer.SwitchTo(tag, _pointer.Active, _clock.GetUtcNow()) with
            {
                Rejected = _pointer.Rejected.Where(rejected => rejected != tag).ToArray(),
            };
            Commit(next);
            await CollectAsync().ConfigureAwait(false);
            return ExtractorUpdateResult.Activated;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async Task<bool> RollbackAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_store.RollbackTarget(_pointer) is not { } target)
                return false;

            await RollbackToAsync(target, automatic: false).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async Task RecordExtractionAsync(string version, string linkIdentity, ExtractionOutcome outcome,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = _pointer;
            if (outcome == ExtractionOutcome.Success && _store.Exists(version) && !next.Successful.Contains(version))
                next = next with { Successful = [.. next.Successful.Where(_store.Exists), version] };

            var now = _clock.GetUtcNow();
            if (next.Active == version && next.ActivatedAt is { } activated && now >= activated && now - activated <= RollbackWindow)
            {
                var linkHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(linkIdentity)));
                next = next with { Attempts = [.. next.Attempts.TakeLast(4), new ExtractionAttempt(linkHash, outcome)] };

                if (next.Previous is { } previous && next.Successful.Contains(previous) && _store.Exists(previous)
                    && next.Attempts.Where(attempt => attempt.Outcome == ExtractionOutcome.ExtractorBroken)
                        .DistinctBy(attempt => attempt.LinkHash).Count() >= 3)
                {
                    await RollbackToAsync(previous, automatic: true).ConfigureAwait(false);
                    return;
                }
            }

            if (next != _pointer)
                Commit(next);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private async Task RollbackToAsync(string target, bool automatic)
    {
        var now = _clock.GetUtcNow();
        var from = ExtractorVersionStore.Describe(_pointer.Active);
        var next = _pointer.SwitchTo(target, null, now) with
        {
            Rejected = [.. _pointer.Rejected.Append(from.Number).Distinct()],
            Rollback = new ExtractorRollback(from.Number, ExtractorVersionStore.Describe(target).Number, automatic, now),
        };
        Commit(next);
        _logger.LogInformation("Extractor rollback to {Version}, automatic {Automatic}.", next.Active, automatic);
        await CollectAsync().ConfigureAwait(false);
    }

    private async Task CollectAsync()
    {
        try
        {
            var held = new HashSet<string>(_running.Keys, StringComparer.Ordinal);
            if (_references is not null)
                held.UnionWith(await _references.GetUnfinishedVersionsAsync(CancellationToken.None).ConfigureAwait(false));

            _store.Collect(_pointer, held);
        }
        catch (Exception exception)
        {
            // If persisted job state cannot be read, keep all versions until the next collection.
            _logger.LogWarning("Extractor version collection deferred ({ErrorType}).", exception.GetType().Name);
        }
    }

    private void Commit(VersionPointer pointer)
    {
        _store.Write(pointer);
        _pointer = pointer;
        ChangeStatus(current => current with
        {
            Active = ExtractorVersionStore.Describe(pointer.Active),
            Previous = Previous(pointer),
            LastRollback = pointer.Rollback,
        });
    }

    private ExtractorVersion? Previous(VersionPointer pointer) =>
        pointer.Previous is { } previous && previous != pointer.Active && _store.Exists(previous)
            ? ExtractorVersionStore.Describe(previous) : null;

    public void SetChannel(ExtractorChannel channel)
    {
        if (channel is not (ExtractorChannel.Stable or ExtractorChannel.Nightly))
            throw new ArgumentOutOfRangeException(nameof(channel));

        ChangeStatus(current =>
        {
            _settings.Set(ChannelKey, channel == ExtractorChannel.Nightly ? "nightly" : "stable");
            return current with { Channel = channel };
        });
    }

    public void SetAutomaticUpdates(bool enabled) => ChangeStatus(current =>
    {
        _boundary.SetAutomaticUpdates(enabled);
        return current with { AutomaticUpdates = enabled };
    });

    private ExtractorCheck? ReadLastCheck()
    {
        try
        {
            var saved = _settings.Get(LastCheckKey);
            return saved is null ? null : JsonSerializer.Deserialize(saved, ExtractorJsonContext.Default.ExtractorCheck);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void ChangeStatus(Func<ExtractorStatus, ExtractorStatus> change)
    {
        lock (_statusLock)
            Volatile.Write(ref _status, change(_status));

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
