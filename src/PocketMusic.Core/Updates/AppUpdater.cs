using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Updates;

/// <summary>
/// What is known about a newer version of the app.
/// </summary>
public enum AppUpdateState
{
    /// <summary>
    /// Nothing was asked yet.
    /// </summary>
    Unknown,

    /// <summary>
    /// The newest release is being read.
    /// </summary>
    Checking,

    /// <summary>
    /// The installed version is the newest.
    /// </summary>
    Current,

    /// <summary>
    /// A newer version can be downloaded.
    /// </summary>
    Available,

    /// <summary>
    /// The package is being downloaded.
    /// </summary>
    Downloading,

    /// <summary>
    /// The package is on the phone, compared with its hash, and can be installed.
    /// </summary>
    Ready,

    /// <summary>
    /// There is no network.
    /// </summary>
    NoNetwork,

    /// <summary>
    /// GitHub has no release to offer.
    /// </summary>
    NotFound,

    /// <summary>
    /// The check or the download failed.
    /// </summary>
    Failed,
}

/// <summary>
/// Finds the newest release of the app on GitHub and downloads its package. A package gets its name only after its SHA-256 matched, so a
/// package on the phone is ready to install also after a restart. The installation itself is confirmed by the owner in the system dialog.
/// </summary>
public sealed class AppUpdater
{
    /// <summary>
    /// The least time between two checks the opening of the app starts while the installed version is the newest one.
    /// </summary>
    internal static readonly TimeSpan OpeningInterval = TimeSpan.FromHours(1);

    private const string CheckedKey = "updates.checked", DismissedKey = "updates.dismissed", DigestKey = "updates.digest";
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

    private readonly AppUpdateSource _source;
    private readonly HttpClient _http;
    private readonly string _folder;
    private readonly Version? _installed;
    private readonly INetworkStatus _network;
    private readonly ExternalServices _services;
    private readonly IAppSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<AppUpdater> _logger;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _work = new(1, 1);
    private AppUpdateState _state;
    private Version? _version;
    private AppRelease? _release;
    private long _received;

    /// <summary>
    /// Looks at what an earlier run left on the phone.
    /// </summary>
    /// <param name="http">
    /// A client of the outbound factory.
    /// </param>
    /// <param name="folder">
    /// The folder of the packages, outside every backup.
    /// </param>
    /// <param name="installedVersion">
    /// The installed version <c>X.Y.Z</c>.
    /// </param>
    /// <param name="network">
    /// Tells a missing network from a failure.
    /// </param>
    /// <param name="services">
    /// Keeps the switch of the automatic check.
    /// </param>
    /// <param name="settings">
    /// Keeps the time of the last check and the version the owner put off.
    /// </param>
    /// <param name="time">
    /// The clock of the timeouts.
    /// </param>
    /// <param name="logger">
    /// The diagnostic log.
    /// </param>
    /// <param name="source">
    /// Which releases belong to this installation; the ones of the phone by default.
    /// </param>
    public AppUpdater(HttpClient http, string folder, string installedVersion, INetworkStatus network, ExternalServices services, IAppSettings settings,
        TimeProvider time, ILogger<AppUpdater> logger, AppUpdateSource? source = null)
    {
        _source = source ?? AppUpdateSource.Phone;
        _http = http;
        _folder = folder;
        _installed = AppRelease.ParseVersion(installedVersion);
        _network = network;
        _services = services;
        _settings = settings;
        _time = time;
        _logger = logger;
        Look();
    }

    /// <summary>
    /// Raised on any thread when the state or the received size changed.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// The state.
    /// </summary>
    public AppUpdateState State
    {
        get { lock (_lock) return _state; }
    }

    /// <summary>
    /// The newer version, or <see langword="null"/> when none is known.
    /// </summary>
    public string? Version
    {
        get { lock (_lock) return _version?.ToString(); }
    }

    /// <summary>
    /// The size of the package of <see cref="Version"/>, or zero when it is not known.
    /// </summary>
    public long Size
    {
        get { lock (_lock) return _release?.Size ?? 0; }
    }

    /// <summary>
    /// The received bytes of the package.
    /// </summary>
    public long Received => Interlocked.Read(ref _received);

    /// <summary>
    /// The path of the package to install, or <see langword="null"/> when none is on the phone.
    /// </summary>
    public string? Package
    {
        get
        {
            lock (_lock)
                return _state == AppUpdateState.Ready && _version is { } version && File.Exists(PathOf(version)) ? PathOf(version) : null;
        }
    }

    /// <summary>
    /// Whether the app looks for a new version by itself once a day and downloads it over Wi-Fi.
    /// </summary>
    public bool Automatic
    {
        get => _services.AutomaticAppUpdates;
        set
        {
            _services.SetAutomaticAppUpdates(value);
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Whether Home offers the newer version: one is known and the owner has not put it off.
    /// </summary>
    public bool IsOffered => Version is { } version && _settings.Get(DismissedKey) != version;

    /// <summary>
    /// «Позже»: Home no longer offers this version; the next one is offered again.
    /// </summary>
    public void Dismiss()
    {
        if (Version is not { } version)
            return;
        _settings.Set(DismissedKey, version);
        Changed?.Invoke();
    }

    /// <summary>
    /// Asks for the newest release when the app is opened, over Wi-Fi and not more often than <see cref="OpeningInterval"/>. Nothing is
    /// downloaded, and a failure changes nothing on the screen.
    /// </summary>
    /// <returns>
    /// A task that completes with the check.
    /// </returns>
    public async Task CheckAtOpeningAsync()
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var last = long.TryParse(_settings.Get(CheckedKey), NumberStyles.None, CultureInfo.InvariantCulture, out var saved) ? saved : 0;
        if (!Automatic || !_network.IsTariffFree || State is not (AppUpdateState.Unknown or AppUpdateState.Current or AppUpdateState.Available or AppUpdateState.Ready) ||
            now >= last && now - last < OpeningInterval.TotalMilliseconds)
            return;
        var before = State;
        await RunAsync(() => FindAsync(automatic: true, default), default).ConfigureAwait(false);
        if (State is AppUpdateState.Failed or AppUpdateState.NoNetwork or AppUpdateState.NotFound)
            Set(before);
    }

    /// <summary>
    /// Asks GitHub for the newest release; the package is not downloaded.
    /// </summary>
    /// <param name="token">
    /// Stops the check.
    /// </param>
    /// <returns>
    /// A task that completes with the outcome in <see cref="State"/>.
    /// </returns>
    public Task CheckAsync(CancellationToken token = default) => RunAsync(() => FindAsync(automatic: false, token), token);

    /// <summary>
    /// Downloads the package of the newest version after <see cref="CheckAsync"/> found one. GitHub is asked again: a later version may
    /// have been released since, and the found one is then skipped.
    /// </summary>
    /// <param name="token">
    /// Stops the download.
    /// </param>
    /// <returns>
    /// A task that completes with the outcome in <see cref="State"/>.
    /// </returns>
    public Task DownloadAsync(CancellationToken token = default) => RunAsync(async () =>
    {
        if (State != AppUpdateState.Available)
            return;
        await FindAsync(automatic: false, token).ConfigureAwait(false);
        if (State == AppUpdateState.Available)
            await TakeAsync(automatic: false, token).ConfigureAwait(false);
    }, token);

    /// <summary>
    /// The daily work: looks for a new version and downloads it.
    /// </summary>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when a package was downloaded now, so the owner has not heard of it yet.
    /// </returns>
    public async Task<bool> RunAutomaticallyAsync(CancellationToken token)
    {
        var downloaded = false;
        if (Automatic)
        {
            await RunAsync(async () =>
            {
                await FindAsync(automatic: true, token).ConfigureAwait(false);
                if (State == AppUpdateState.Available)
                {
                    await TakeAsync(automatic: true, token).ConfigureAwait(false);
                    downloaded = State == AppUpdateState.Ready;
                }
            }, token).ConfigureAwait(false);
        }
        return downloaded;
    }

    /// <summary>
    /// Gives the downloaded version to install. Android looks at the signature of a package itself; on a computer nobody does, so there it
    /// is compared once more with what was downloaded.
    /// </summary>
    /// <returns>
    /// Its path, or <see langword="null"/> when there is none or it is damaged; a damaged one is deleted.
    /// </returns>
    public async Task<string?> TakePackageAsync()
    {
        if (Package is not { } package || ReferenceEquals(_source, AppUpdateSource.Phone))
            return Package;
        try
        {
            await using var input = File.OpenRead(package);
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(input).ConfigureAwait(false)) == _settings.Get(DigestKey))
                return package;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The package of the update could not be read ({ErrorType}).", exception.GetType().Name);
            return null;
        }

        _logger.LogWarning("The package of the update is damaged.");
        File.Delete(package);
        Set(AppUpdateState.Unknown, null, null);
        return null;
    }

    private async Task RunAsync(Func<Task> work, CancellationToken token)
    {
        // A second press while a check or a download runs does nothing.
        if (!await _work.WaitAsync(0, token).ConfigureAwait(false))
            return;
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Look();
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var status = (exception as HttpRequestException)?.StatusCode;
            _logger.LogWarning("The update of the app failed ({ErrorType}, {Status}).", exception.GetType().Name, status);
            Fail(status == HttpStatusCode.NotFound ? AppUpdateState.NotFound
                : exception is OutboundWifiRequiredException || !_network.IsConnected ? AppUpdateState.NoNetwork : AppUpdateState.Failed);
        }
        finally
        {
            _work.Release();
        }
    }

    private async Task FindAsync(bool automatic, CancellationToken token)
    {
        if (!_network.IsConnected)
        {
            Fail(AppUpdateState.NoNetwork);
            return;
        }

        // A downloaded package can be installed while the app looks for a later one by itself.
        if (!automatic || State != AppUpdateState.Ready)
            Set(AppUpdateState.Checking);
        AppRelease? found = null;
        for (var page = 1; found is null && page <= AppRelease.ListPages; page++)
        {
            using var answer = new MemoryStream();
            await FetchAsync(page == 1 ? _source.Address : AppRelease.Page(page), answer, 8_000_000, automatic, null, token).ConfigureAwait(false);
            var json = answer.ToArray();
            found = AppRelease.Parse(json, _source);
            if (!AppRelease.IsFull(json))
                break;
        }

        if (found is not { } release)
        {
            Fail(AppUpdateState.NotFound);
            return;
        }

        if (_installed is null || release.Version <= _installed)
        {
            // Only here: a version that was found lives in memory, so the next start asks again and offers it again.
            _settings.Set(CheckedKey, _time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
            Clean(keep: null);
            Set(AppUpdateState.Current, null, null);
            return;
        }

        // An earlier package stays until this one is downloaded: the dialog of its installation may be open.
        Set(File.Exists(PathOf(release.Version)) ? AppUpdateState.Ready : AppUpdateState.Available, release.Version, release);
    }

    private async Task TakeAsync(bool automatic, CancellationToken token)
    {
        AppRelease? release;
        lock (_lock)
            release = _release;
        if (release is null || State == AppUpdateState.Ready)
            return;

        Interlocked.Exchange(ref _received, 0);
        Set(AppUpdateState.Downloading);
        Directory.CreateDirectory(_folder);
        var part = PathOf(release.Version) + ".part";
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = File.Create(part))
            {
                await FetchAsync(release.Package, output, release.Size, automatic, hash, token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            if (new FileInfo(part).Length != release.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != release.Sha256)
                throw new InvalidDataException("The package differs from the one GitHub describes.");
            _settings.Set(DigestKey, release.Sha256);
            File.Move(part, PathOf(release.Version), overwrite: true);
        }
        finally
        {
            File.Delete(part);
        }
        Clean(keep: release.Version);
        Set(AppUpdateState.Ready);
    }

    private async Task FetchAsync(Uri address, Stream output, long limit, bool automatic, IncrementalHash? hash, CancellationToken token)
    {
        using var silence = new CancellationTokenSource(Silence, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, silence.Token);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Options.Set(OutboundHttpClientFactory.Operation, OutboundIntent.AppUpdate(automatic));
        // The body is read within the audit: a broken download is recorded as a failure.
        request.Options.Set(OutboundHttpClientFactory.ReadBody, async (response, stop) =>
        {
            await using var input = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            long total = 0, shown = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, stop).ConfigureAwait(false)) != 0)
            {
                silence.CancelAfter(Silence);
                if ((total += count) > limit)
                    throw new InvalidDataException("The answer is larger than announced.");
                hash?.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), stop).ConfigureAwait(false);
                if (hash is null || total - shown < limit / 100)
                    continue;
                shown = total;
                Interlocked.Exchange(ref _received, total);
                Changed?.Invoke();
            }
        });
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private string PathOf(Version version) => Path.Combine(_folder, _source.FileName(version));

    private void Look()
    {
        Version? newest = null;
        try
        {
            if (Directory.Exists(_folder) && _installed is not null)
                newest = Directory.EnumerateFiles(_folder).Select(file => _source.VersionOf(Path.GetFileName(file)))
                    .Where(version => version > _installed).Max();
            Clean(keep: newest);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The folder of the updates could not be read ({ErrorType}).", exception.GetType().Name);
        }
        Set(newest is null ? AppUpdateState.Unknown : AppUpdateState.Ready, newest, null);
    }

    // The installed package and the earlier ones are of no use any more.
    private void Clean(Version? keep)
    {
        if (!Directory.Exists(_folder))
            return;
        foreach (var file in Directory.EnumerateFiles(_folder).Where(file => keep is null || Path.GetFileName(file) != _source.FileName(keep)))
            File.Delete(file);
    }

    // A package that is on the phone already stays offered whatever happens to a later check.
    private void Fail(AppUpdateState state)
    {
        Version? version;
        lock (_lock)
            version = _version;
        Set(version is not null && File.Exists(PathOf(version)) ? AppUpdateState.Ready : state);
    }

    private void Set(AppUpdateState state)
    {
        lock (_lock)
            _state = state;
        Changed?.Invoke();
    }

    private void Set(AppUpdateState state, Version? version, AppRelease? release)
    {
        lock (_lock)
            (_state, _version, _release) = (state, version, release);
        Changed?.Invoke();
    }
}
