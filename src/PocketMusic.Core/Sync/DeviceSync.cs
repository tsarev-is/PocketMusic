using System.Net;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Sync;

/// <summary>
/// Keeps a sync running while the screen is off, as far as the system allows it.
/// </summary>
public interface ISyncKeeper
{
    /// <summary>
    /// The name the other device shows for this one.
    /// </summary>
    string DeviceName { get; }

    /// <summary>
    /// Runs a sync under the protection of the system.
    /// </summary>
    /// <param name="work">
    /// The sync; its token is cancelled when the system or the owner stops it from outside the app.
    /// </param>
    /// <returns>
    /// A task that ends with the sync.
    /// </returns>
    Task RunAsync(Func<CancellationToken, Task> work);
}

/// <summary>
/// Runs a sync as ordinary work, where nothing puts the app to sleep.
/// </summary>
/// <param name="name">
/// The name of the device.
/// </param>
public sealed class PlainSyncKeeper(string name) : ISyncKeeper
{
    /// <inheritdoc />
    public string DeviceName => name;

    /// <inheritdoc />
    public Task RunAsync(Func<CancellationToken, Task> work) => work(CancellationToken.None);
}

/// <summary>
/// A device this one is paired with.
/// </summary>
/// <param name="Id">
/// Its ID.
/// </param>
/// <param name="Name">
/// The name it gave itself.
/// </param>
/// <param name="IsComputer">
/// Whether it is the one that listens.
/// </param>
/// <param name="LastAt">
/// When a sync with it was last finished.
/// </param>
public sealed record SyncDevice(string Id, string Name, bool IsComputer, DateTimeOffset? LastAt);

/// <summary>
/// The code a phone is let in with.
/// </summary>
/// <param name="Picture">
/// The text of the QR code.
/// </param>
/// <param name="Typed">
/// The text to type by hand.
/// </param>
/// <param name="Until">
/// When it stops working.
/// </param>
public sealed record SyncOffer(string Picture, string Typed, DateTimeOffset Until);

/// <summary>
/// What the screen of the sync shows.
/// </summary>
public sealed record SyncStatus(SyncPhase Phase)
{
    /// <summary>
    /// How many files or changes are done.
    /// </summary>
    public int Done { get; init; }

    /// <summary>
    /// Of how many.
    /// </summary>
    public int Total { get; init; }

    /// <summary>
    /// The track that is being copied.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// The name of the other device, once it is known.
    /// </summary>
    public string? Device { get; init; }

    /// <summary>
    /// What a finished sync did here.
    /// </summary>
    public SyncResult? Result { get; init; }

    /// <summary>
    /// Why it ended without a result.
    /// </summary>
    public SyncFailure Failure { get; init; }

    /// <summary>
    /// The code to be scanned while this device listens.
    /// </summary>
    public SyncOffer? Offer { get; init; }

    /// <summary>
    /// Whether two devices are connected and at work.
    /// </summary>
    public bool IsRunning => Phase is SyncPhase.Comparing or SyncPhase.Copying or SyncPhase.Applying;
}

/// <summary>
/// The exchange with another device of the owner in the local network. A new device is let in only while the page of the computer is open and
/// shows its code. Once the two are paired the computer listens for it as long as the app runs, and the phone comes by itself or when the owner
/// presses the button. No server and nothing on the internet takes part.
/// </summary>
public sealed class DeviceSync : IRestoreParticipant, IDisposable
{
    internal const int Version = 2;
    private const int MaxTries = 5;
    private const int MaxAddresses = 4;

    /// <summary>
    /// How long a code works.
    /// </summary>
    internal static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan GreetingLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How soon the network is looked for again.
    /// </summary>
    internal static readonly TimeSpan NetworkPause = TimeSpan.FromSeconds(3);

    // How often the computer looks whether it still listens.
    private static readonly TimeSpan WatchEvery = TimeSpan.FromMinutes(1);

    private readonly SyncLibrary _library;
    private readonly SyncMoments _moments;
    private readonly SyncSwitches _switches;
    private readonly SyncKeys _keys;
    private readonly ISyncKeeper _keeper;
    private readonly TimeProvider _time;
    private readonly ILogger<DeviceSync> _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _greeting = new(4, 4);
    private readonly SemaphoreSlim _talk = new(1, 1);
    private CancellationTokenSource _talks = new();
    private CancellationTokenSource _remotes = new();
    private readonly Dictionary<string, Offered> _offers = [];

    // The connections nobody controls anything by yet: over them the two tell whether they sound.
    private readonly Dictionary<SyncChannel, string> _links = [];
    private CancellationTokenSource? _listening;
    private CancellationTokenSource? _running;
    private TaskCompletionSource? _over;
    private string? _with;
    private (byte[] Secret, DateTimeOffset Until)? _secret;
    private ITimer? _renewal;
    private int _tries;
    private int _port;
    private bool _isOpen;
    private bool _isPaused;
    private bool _stays;
    // Not known before the store of the passwords was asked for the first time.
    private bool? _isPaired;
    private bool _isQuiet;
    private bool _holdsTalks;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="library">
    /// The library.
    /// </param>
    /// <param name="moments">
    /// What is told besides it.
    /// </param>
    /// <param name="switches">
    /// What the owner lets each device take part in.
    /// </param>
    /// <param name="secrets">
    /// Keeps the keys.
    /// </param>
    /// <param name="directories">
    /// The folders of the app.
    /// </param>
    /// <param name="keeper">
    /// Keeps the work alive.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public DeviceSync(SyncLibrary library, SyncMoments moments, SyncSwitches switches, ISecretStore secrets, IAppDirectories directories, ISyncKeeper keeper, TimeProvider time,
        ILogger<DeviceSync> logger)
    {
        (_library, _moments, _switches, _keeper, _time, _logger) = (library, moments, switches, keeper, time, logger);
        _keys = new(secrets, directories);
    }

    /// <summary>
    /// The status changed, on any thread.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// A talk is over, on any thread. The connection is closed by then.
    /// </summary>
    public event Action<SyncTalked>? Talked;

    /// <summary>
    /// A phone has left its connection here, or it is gone; on any thread.
    /// </summary>
    public event Action? OffersChanged;

    /// <summary>
    /// Whether generated lists are being made here, so that the other device waits for them.
    /// </summary>
    internal Func<bool> IsMaking { get; set; } = () => false;

    /// <summary>
    /// Gets or sets what lets a paired phone control the player of this device; <see langword="null"/> where nothing does.
    /// </summary>
    internal Func<SyncChannel, SyncPeer, CancellationToken, Task>? Remote { get; set; }

    /// <summary>
    /// Raised on any thread when a paired device can be told whether this one sounds.
    /// </summary>
    internal event Action? Linked;

    /// <summary>
    /// Raised on any thread with the ID of a paired device that tells whether it sounds; with <see langword="null"/> when it cannot tell it any more.
    /// </summary>
    internal event Action<string, RemoteSound?>? Sounded;

    /// <summary>
    /// Tells the paired devices within reach whether this one sounds.
    /// </summary>
    /// <param name="of">
    /// What the device with an ID is told.
    /// </param>
    internal void Tell(Func<string, RemoteSound> of)
    {
        KeyValuePair<SyncChannel, string>[] links;
        lock (_gate)
            links = [.. _links];
        foreach (var (channel, id) in links)
            _ = TellAsync(channel, of(id));
    }

    private static async Task TellAsync(SyncChannel channel, RemoteSound sound)
    {
        try
        {
            await channel.SendAsync(SyncFrame.Sounding, sound, SyncJson.Default.RemoteSound, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SyncException or ObjectDisposedException)
        {
            // The connection is over; whoever reads from it finds it out too.
        }
    }

    private void Unlink(SyncChannel channel)
    {
        string? id;
        lock (_gate)
        {
            if (!_links.Remove(channel, out id) || _links.ContainsValue(id))
                return;
        }

        Sounded?.Invoke(id, null);
    }

    private void Hear(string id, byte[] body) => Sounded?.Invoke(id, SyncChannel.Read(body, SyncJson.Default.RemoteSound));

    /// <summary>
    /// What is going on.
    /// </summary>
    public SyncStatus Status { get; private set; } = new(SyncPhase.Idle);

    /// <summary>
    /// The port this device listens on; 0 while it does not.
    /// </summary>
    public int Port => _port;

    /// <summary>
    /// Whether a device is paired.
    /// </summary>
    internal bool HasPeers => _keys.HasPeers;

    /// <summary>
    /// Whether a computer is paired that this device goes to.
    /// </summary>
    public bool HasComputer => _keys.HasComputer;

    internal string Id => _keys.Load().Id;

    // Tests listen on any port and wait less.
    internal int[] Ports { get; init; } = [LanSockets.UsualPort, LanSockets.UsualPort + 1, LanSockets.UsualPort + 2, 0];

    internal TimeSpan SearchTime { get; init; } = TimeSpan.FromMinutes(2);

    internal Func<IReadOnlyList<IPAddress>> Addresses { get; init; } = LanSockets.Addresses;

    // Tests break the connection at a chosen place.
    internal Func<Stream, Stream>? Wrap { get; init; }

    private void Show(SyncStatus status)
    {
        Status = status;
        Changed?.Invoke();
    }

    /// <summary>
    /// The paired devices.
    /// </summary>
    /// <returns>
    /// The devices by name, or <c>null</c> when the secret store cannot be read.
    /// </returns>
    public Task<IReadOnlyList<SyncDevice>?> DevicesAsync() => Task.Run<IReadOnlyList<SyncDevice>?>(async () =>
    {
        try
        {
            var times = await _library.TimesAsync().ConfigureAwait(false);
            return [.. _keys.Load().Peers.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => new SyncDevice(p.Id, p.Name, p.Fingerprint is not null, times.TryGetValue(p.Id, out var at) ? at : null))];
        }
        catch (SyncException)
        {
            return null;
        }
    });

    /// <summary>
    /// Forgets a device: it cannot sync any more until it is paired again. What was copied stays.
    /// </summary>
    /// <param name="id">
    /// The ID of the device.
    /// </param>
    /// <returns>
    /// Whether it was forgotten; not when the secret store cannot be written.
    /// </returns>
    public Task<bool> ForgetAsync(string id) => Task.Run(async () =>
    {
        try
        {
            _keys.Forget(id);
        }
        catch (SyncException)
        {
            return false;
        }

        EndRemotes();
        CancellationTokenSource talks;
        lock (_gate)
            (talks, _talks) = (_talks, new());
        await talks.CancelAsync().ConfigureAwait(false);
        // Its key is gone, so a sync that begins now is refused; one that runs already ends here.
        var over = Task.CompletedTask;
        lock (_gate)
        {
            if (_with == id && _running is not null)
            {
                _running.Cancel();
                over = _over!.Task;
            }
        }

        await over.ConfigureAwait(false);
        // A talk writes down what it was told last before it ends: nothing of the device may come after it is forgotten.
        await _talk.WaitAsync().ConfigureAwait(false);
        try
        {
            await _library.ForgetAsync(id).ConfigureAwait(false);
        }
        finally
        {
            _talk.Release();
        }

        lock (_gate)
        {
            _isPaired = _keys.HasPeers;
            if (!_isOpen && _isPaired == false && _running is null)
                StopListening();
        }

        Changed?.Invoke();
        return true;
    });

    /// <summary>
    /// The playlists a sync deleted here because they were deleted on the other device.
    /// </summary>
    /// <returns>
    /// The playlists, the last one first.
    /// </returns>
    public Task<IReadOnlyList<RemovedPlaylist>> RemovedPlaylistsAsync() => _library.RemovedAsync();

    /// <summary>
    /// Brings such a playlist back; the next sync brings it back on the other device too.
    /// </summary>
    /// <param name="uid">
    /// The playlist.
    /// </param>
    /// <returns>
    /// A task that ends when it is there.
    /// </returns>
    public Task BringBackAsync(string uid) => _library.BringBackAsync(uid);

    /// <summary>
    /// Begins to let a new device in, as long as the page is open.
    /// </summary>
    public void Open()
    {
        lock (_gate)
        {
            if (_isOpen && _listening is not null)
                return;
            _isOpen = true;
            if (_listening is null)
            {
                Listen();
                return;
            }
        }

        if (!Status.IsRunning && Status.Phase != SyncPhase.Done)
            ShowRest();
    }

    /// <summary>
    /// The page was closed: nobody new is let in. A sync that runs goes on to its end.
    /// </summary>
    public void Close()
    {
        lock (_gate)
        {
            _isOpen = false;
            HideCode();
            if (_running is not null)
                return;
            if (!Remains)
                StopListening();
        }

        Show(new(SyncPhase.Idle));
    }

    /// <summary>
    /// Listens for the paired devices from now on, also without the page. As long as nothing is paired no port is open.
    /// </summary>
    /// <param name="token">
    /// Ends with the app.
    /// </param>
    /// <returns>
    /// A task that ends when it is stopped.
    /// </returns>
    public async Task StayAsync(CancellationToken token)
    {
        lock (_gate)
            _stays = true;
        try
        {
            while (true)
            {
                // The store of the passwords may open later than the app, and a port may be given back later.
                var isPaired = await Task.Run(() => _keys.HasPeers, token).ConfigureAwait(false);
                lock (_gate)
                {
                    _isPaired = isPaired;
                    if (isPaired && _listening is null)
                        Listen();
                    else if (!isPaired && !_isOpen && _running is null)
                        StopListening();
                }

                await Task.Delay(WatchEvery, _time, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is being closed.
        }
    }

    internal bool IsSyncing
    {
        get
        {
            lock (_gate)
                return _running is not null;
        }
    }

    // Under the lock.
    private bool Remains => _stays && _isPaired != false;

    // Under the lock.
    private void Listen()
    {
        _listening = new();
        _ = ListenAsync(_listening);
    }

    private void HideCode()
    {
        _secret = null;
        _renewal?.Dispose();
        _renewal = null;
    }

    private void StopListening()
    {
        _listening?.Cancel();
        _listening = null;
        _port = 0;
        HideCode();
    }

    /// <summary>
    /// Cancels what is going on. Files that have arrived stay in the library.
    /// </summary>
    public void Cancel()
    {
        lock (_gate)
            _running?.Cancel();
    }

    /// <summary>
    /// Goes back from a result or a failure to the beginning.
    /// </summary>
    public void Dismiss()
    {
        if (Status.Phase is SyncPhase.Done or SyncPhase.Stopped)
            ShowRest();
    }

    private void ShowRest()
    {
        SyncOffer? offer = null;
        bool listens;
        lock (_gate)
        {
            listens = _isOpen && _listening is not null && _port != 0;
            if (listens && (offer = Offer()) is null)
            {
                // Nobody can come without a network. It may be back at any time.
                _renewal?.Dispose();
                _renewal = _time.CreateTimer(_ => Renew(), null, NetworkPause, Timeout.InfiniteTimeSpan);
            }
        }

        Show(new(listens ? SyncPhase.Waiting : SyncPhase.Idle) { Offer = offer, Failure = listens && offer is null ? SyncFailure.NoNetwork : SyncFailure.None });
    }

    // Under the lock.
    private SyncOffer? Offer()
    {
        var addresses = Addresses();
        if (addresses.Count == 0)
            return null;
        if (_secret is not { } secret || secret.Until <= _time.GetUtcNow())
        {
            _secret = secret = (System.Security.Cryptography.RandomNumberGenerator.GetBytes(SyncCode.SecretBytes), _time.GetUtcNow() + CodeLife);
            _tries = 0;
            _renewal?.Dispose();
            _renewal = _time.CreateTimer(_ => Renew(), null, CodeLife, Timeout.InfiniteTimeSpan);
        }

        var code = new SyncCode([.. addresses.Take(MaxAddresses)], _port, secret.Secret, Convert.FromHexString(SyncKeys.Fingerprint(_keys.Certificate())));
        return new(code.ToPicture(), code.ToTyped(addresses[0]), secret.Until);
    }

    // The code on the screen is replaced when its time is over or it was used.
    private void Renew()
    {
        lock (_gate)
        {
            if (_listening is null || !_isOpen)
                return;
            _secret = null;
        }

        if (Status.Phase == SyncPhase.Waiting)
            ShowRest();
    }

    private async Task ListenAsync(CancellationTokenSource listening)
    {
        await Task.Yield();
        var token = listening.Token;
        try
        {
            using var door = LanSockets.Listen(Ports);
            // The keys come from the store of the system, which may ask the owner first.
            await Task.Run(_keys.Certificate, token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_listening != listening)
                    return;
                _port = door.Port;
            }

            _ = LanProbe.AnswerAsync(door.Port, door.Port, _keys.Shared, token);
            // The result of a sync that went on without its page is still to be read.
            if (!Status.IsRunning && Status.Phase != SyncPhase.Done)
                ShowRest();

            while (true)
            {
                var stream = await door.AcceptAsync(token).ConfigureAwait(false);
                if (!await _greeting.WaitAsync(0, token).ConfigureAwait(false))
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                _ = WelcomeAsync(stream, token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning($"The sync cannot listen ({exception.GetType().Name}).");
            if (!token.IsCancellationRequested && _isOpen)
                Show(new(SyncPhase.Stopped) { Failure = exception is SyncException known ? known.Reason : SyncFailure.NoNetwork });
        }
        finally
        {
            lock (_gate)
            {
                // Another one may listen by now.
                if (_listening == listening)
                    StopListening();
            }

            listening.Dispose();
        }
    }

    // A connection from the network: until it has proved a key it can do nothing but fail.
    private async Task WelcomeAsync(Stream plain, CancellationToken listening)
    {
        var greeted = false;
        try
        {
            SyncChannel channel;
            SyncPeer peer;
            SyncPurpose purpose;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(listening))
            {
                limit.CancelAfter(GreetingLimit);
                var secure = await SyncKeys.SecureHostAsync(Wrap?.Invoke(plain) ?? plain, _keys.Certificate(), limit.Token).ConfigureAwait(false);
                channel = new(secure);
                try
                {
                    (peer, purpose) = await GreetAsHostAsync(channel, limit.Token).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    if (exception is SyncException { Reason: not SyncFailure.Lost } refused)
                        await channel.StopAsync(refused.Reason).ConfigureAwait(false);
                    await channel.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            _greeting.Release();
            greeted = true;
            if (purpose == SyncPurpose.Remote)
            {
                await ServeAsync(channel, peer).ConfigureAwait(false);
                return;
            }

            if (purpose == SyncPurpose.Offer)
            {
                await HoldAsync(channel, peer).ConfigureAwait(false);
                return;
            }

            var refuses = purpose != SyncPurpose.Library && !_switches.IsOn(SyncSwitches.Auto(peer.Id));
            // While the library is being changed by a sync its tracks are not told yet by the names of the other device.
            if (purpose == SyncPurpose.Talk && !refuses && !_isPaused && !IsSyncing)
            {
                var news = await TalkAsync(channel, isHost: true, peer, _talks.Token).ConfigureAwait(false);
                Talked?.Invoke(news);
                return;
            }

            if (refuses || purpose == SyncPurpose.Talk || !TryBegin(peer.Id, purpose == SyncPurpose.Quiet, out var running))
            {
                await using (channel.ConfigureAwait(false))
                    await channel.StopAsync(SyncFailure.Busy).ConfigureAwait(false);
                return;
            }

            await WorkAsync(running, token => SyncAsync(channel, isHost: true, peer, token)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SyncException or OperationCanceledException or IOException)
        {
            _logger.LogInformation($"A device was not let in ({(exception as SyncException)?.Reason.ToString() ?? exception.GetType().Name}).");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning($"A greeting failed ({exception.GetType().Name}).");
        }
        finally
        {
            if (!greeted)
                _greeting.Release();
            await plain.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<(SyncPeer Peer, SyncPurpose Purpose)> GreetAsHostAsync(SyncChannel channel, CancellationToken token)
    {
        var hello = await channel.ReceiveAsync(SyncFrame.Hello, SyncJson.Default.SyncHello, token).ConfigureAwait(false);
        if (hello.Version != Version)
            throw new SyncException(SyncFailure.Version);
        if (hello.Id is not { Length: 32 } || !hello.Id.All(char.IsAsciiHexDigitLower) || hello.Nonce is not { Length: 64 })
            throw new SyncException(SyncFailure.Unexpected);
        var known = _keys.Load();
        byte[] key;
        byte[]? next = null;
        (byte[] Secret, DateTimeOffset Until)? offered = null;
        if (hello.Pairing)
        {
            lock (_gate)
            {
                // The code on the screen, while it is there; every try is counted before it is looked at.
                offered = _secret is { } secret && secret.Until > _time.GetUtcNow() && ++_tries <= MaxTries ? secret : null;
            }

            if (offered is null)
            {
                // Too many tries end the code itself: the screen shows a new one.
                Renew();
                throw new SyncException(SyncFailure.CodeRefused);
            }

            key = offered.Value.Secret;
        }
        else
        {
            var paired = known.Peers.FirstOrDefault(p => p.Id == hello.Id) ?? throw new SyncException(SyncFailure.NotPaired);
            key = Convert.FromHexString(paired.Key);
            next = paired.NextKey is { } waiting ? Convert.FromHexString(waiting) : null;
        }

        var fingerprint = SyncKeys.Fingerprint(_keys.Certificate());
        var nonce = SyncKeys.Random(32);
        await channel.SendAsync(SyncFrame.Welcome, new(known.Id, _keeper.DeviceName, nonce, Prove(key, true), [.. Addresses().Take(MaxAddresses).Select(a => a.ToString())], _port)
        {
            NextProof = next is null ? null : Prove(next, true),
        }, SyncJson.Default.SyncWelcome, token).ConfigureAwait(false);
        var proof = await channel.ReceiveAsync(SyncFrame.Proof, SyncJson.Default.SyncProof, token).ConfigureAwait(false);
        var isNext = next is not null && SyncKeys.Same(proof.Proof, Prove(next, false));
        if (!isNext && !SyncKeys.Same(proof.Proof, Prove(key, false)))
            throw new SyncException(hello.Pairing ? SyncFailure.CodeRefused : SyncFailure.NotPaired);

        var name = SyncGuard.Text(hello.Name, 60) ?? "?";
        SyncPeer peer;
        if (hello.Pairing)
        {
            lock (_gate)
            {
                // The first one who proved it has used it up.
                if (_secret != offered)
                    throw new SyncException(SyncFailure.CodeRefused);
                _secret = null;
            }

            peer = new(hello.Id, name, SyncKeys.Random(32));
            // Paired before: the phone may fail to store the new key and would come with the old one.
            var former = _keys.Load().Peers.FirstOrDefault(p => p.Id == hello.Id);
            _keys.Save(former is null ? peer : former with { Name = name, NextKey = peer.Key });
            await channel.SendAsync(SyncFrame.Accepted, new(peer.Key), SyncJson.Default.SyncAccepted, token).ConfigureAwait(false);
            await channel.ReceiveAsync(SyncFrame.Saved, token).ConfigureAwait(false);
            if (former is not null)
                _keys.Update(hello.Id, _ => peer);
        }
        else
        {
            peer = known.Peers.First(p => p.Id == hello.Id);
            peer = new(peer.Id, name, isNext ? peer.NextKey! : peer.Key) { Addresses = peer.Addresses, Port = peer.Port, Fingerprint = peer.Fingerprint };
            // The key that was proved is the one the phone has: the other one is of no use any more.
            if (next is not null)
                _keys.Update(hello.Id, _ => peer);
            await channel.SendAsync(SyncFrame.Accepted, new(null), SyncJson.Default.SyncAccepted, token).ConfigureAwait(false);
        }

        lock (_gate)
            _isPaired = true;
        channel.Open();
        return (peer, hello.Pairing || !Enum.IsDefined(hello.Purpose) ? SyncPurpose.Library : hello.Purpose);

        string Prove(byte[] secret, bool host) => SyncKeys.Prove(secret, host, hello, known.Id, nonce, fingerprint);
    }

    /// <summary>
    /// Pairs with the computer whose code was scanned or typed, and syncs with it at once.
    /// </summary>
    /// <param name="code">
    /// The text of the code.
    /// </param>
    /// <returns>
    /// A task that ends with the sync; the status says how.
    /// </returns>
    public Task PairAsync(string? code)
    {
        if (SyncCode.Parse(code) is { } found)
        {
            return ConnectAsync(null, found.Addresses, found.Port, found.Secret, found.Fingerprint is { } print ? Convert.ToHexStringLower(print) : null);
        }

        if (!Status.IsRunning)
            Show(new(SyncPhase.Stopped) { Failure = SyncFailure.BadCode });
        return Task.CompletedTask;
    }

    /// <summary>
    /// Syncs with a paired computer. It may be started a little later: it is looked for during two minutes.
    /// </summary>
    /// <param name="id">
    /// The ID of the computer.
    /// </param>
    /// <returns>
    /// A task that ends with the sync; the status says how.
    /// </returns>
    public async Task SyncAsync(string id)
    {
        SyncPeer? peer;
        try
        {
            peer = await ComputerAsync(id).ConfigureAwait(false);
        }
        catch (SyncException exception)
        {
            Show(new(SyncPhase.Stopped) { Failure = exception.Reason });
            return;
        }

        if (peer is null)
        {
            Show(new(SyncPhase.Stopped) { Failure = SyncFailure.NotPaired });
            return;
        }

        await ConnectAsync(peer, AddressesOf(peer), peer.Port, Convert.FromHexString(peer.Key), peer.Fingerprint).ConfigureAwait(false);
    }

    private Task<SyncPeer?> ComputerAsync(string id) => Task.Run(() => _keys.Load().Peers.FirstOrDefault(p => p.Id == id && p.Fingerprint is not null));

    private static List<IPAddress> AddressesOf(SyncPeer peer) =>
        [.. peer.Addresses.Select(a => IPAddress.TryParse(a, out var address) ? address : null).Where(LanSockets.IsLocal).OfType<IPAddress>()];

    /// <summary>
    /// Syncs the library with a paired computer without a word to the owner: nothing but the progress is shown, and no result to be read.
    /// </summary>
    /// <param name="id">
    /// The ID of the computer.
    /// </param>
    /// <param name="token">
    /// Stops it: what has arrived stays.
    /// </param>
    /// <returns>
    /// Why it did not come to its end, or <see cref="SyncFailure.None"/>.
    /// </returns>
    public async Task<SyncFailure> QuietAsync(string id, CancellationToken token)
    {
        try
        {
            if (await ComputerAsync(id).ConfigureAwait(false) is not { } peer)
                return SyncFailure.NotPaired;
            if (!TryBegin(peer.Id, quiet: true, out var running))
                return SyncFailure.Busy;
            using var stop = token.Register(running.Cancel);
            return (await WorkAsync(running, stopped => VisitAsync(peer, AddressesOf(peer), peer.Port, Convert.FromHexString(peer.Key), peer.Fingerprint, SyncPurpose.Quiet,
                (channel, known) => SyncAsync(channel, isHost: false, known, stopped), stopped)).ConfigureAwait(false)).Failure;
        }
        catch (SyncException exception)
        {
            return exception.Reason;
        }
    }

    /// <summary>
    /// Talks with a paired computer: what plays, the listens, the generated lists, the settings and the podcasts. It takes about a second.
    /// </summary>
    /// <param name="id">
    /// The ID of the computer.
    /// </param>
    /// <param name="token">
    /// Stops it.
    /// </param>
    /// <returns>
    /// What it brought, or why nothing came.
    /// </returns>
    public async Task<(SyncTalked? News, SyncFailure Failure)> TalkAsync(string id, CancellationToken token)
    {
        CancellationTokenSource? both = null;
        try
        {
            if (await ComputerAsync(id).ConfigureAwait(false) is not { } peer)
                return (null, SyncFailure.NotPaired);
            if (_isPaused)
                return (null, SyncFailure.Busy);
            both = CancellationTokenSource.CreateLinkedTokenSource(token, _talks.Token);
            var news = await VisitAsync(peer, AddressesOf(peer), peer.Port, Convert.FromHexString(peer.Key), peer.Fingerprint, SyncPurpose.Talk,
                (channel, known) => TalkAsync(channel, isHost: false, known, both.Token), both.Token).ConfigureAwait(false);
            Talked?.Invoke(news);
            return (news, SyncFailure.None);
        }
        catch (OperationCanceledException)
        {
            return (null, SyncFailure.Cancelled);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var failure = exception is SyncException known ? known.Reason : SyncFailure.Unexpected;
            if (failure is not (SyncFailure.NotFound or SyncFailure.Busy))
                _logger.LogInformation($"A talk ended: {failure} ({exception.GetType().Name}).");
            return (null, failure);
        }
        finally
        {
            both?.Dispose();
        }
    }

    /// <summary>
    /// Becomes the remote control of a paired device until the connection ends. A computer is called, a phone must have left its connection here.
    /// </summary>
    /// <param name="id">
    /// The device.
    /// </param>
    /// <param name="control">
    /// What is done over the connection.
    /// </param>
    /// <param name="token">
    /// Ends it.
    /// </param>
    /// <returns>
    /// Why it ended.
    /// </returns>
    internal async Task<SyncFailure> ControlAsync(string id, Func<SyncChannel, SyncPeer, CancellationToken, Task> control, CancellationToken token)
    {
        CancellationTokenSource? both = null;
        try
        {
            // Before the key is looked at: a device that is forgotten from here on ends this too.
            lock (_gate)
                both = CancellationTokenSource.CreateLinkedTokenSource(token, _remotes.Token);
            if (await Task.Run(() => _keys.Load().Peers.FirstOrDefault(p => p.Id == id)).ConfigureAwait(false) is not { } peer)
                return SyncFailure.NotPaired;
            if (_isPaused)
                return SyncFailure.Busy;
            if (peer.Fingerprint is null)
                return await TakeAsync(id, control, both.Token).ConfigureAwait(false);
            return await VisitAsync(peer, AddressesOf(peer), peer.Port, Convert.FromHexString(peer.Key), peer.Fingerprint, SyncPurpose.Remote, async (channel, known) =>
            {
                await using (channel.ConfigureAwait(false))
                    await control(channel, known, both.Token).ConfigureAwait(false);
                return SyncFailure.None;
            }, both.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return SyncFailure.Cancelled;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var failure = exception is SyncException known ? known.Reason : SyncFailure.Unexpected;
            if (failure != SyncFailure.NotFound)
                _logger.LogInformation($"The remote control ended: {failure} ({exception.GetType().Name}).");
            return failure;
        }
        finally
        {
            both?.Dispose();
        }
    }

    /// <summary>
    /// Whether the player of a paired phone can be reached now.
    /// </summary>
    /// <param name="id">
    /// The phone.
    /// </param>
    /// <returns>
    /// Whether it has left its connection here.
    /// </returns>
    public bool IsOffered(string id)
    {
        lock (_gate)
            return _offers.ContainsKey(id);
    }

    private async Task<SyncFailure> TakeAsync(string id, Func<SyncChannel, SyncPeer, CancellationToken, Task> control, CancellationToken token)
    {
        Offered? offer;
        lock (_gate)
            _offers.Remove(id, out offer);
        if (offer is null)
            return SyncFailure.NotFound;
        Unlink(offer.Channel);
        OffersChanged?.Invoke();
        try
        {
            await offer.Channel.SendAsync(SyncFrame.Begin, token).ConfigureAwait(false);
            await control(offer.Channel, offer.Peer, token).ConfigureAwait(false);
            return SyncFailure.None;
        }
        finally
        {
            offer.Over.TrySetResult();
        }
    }

    // The connection of a phone lies here until the owner wants to control its player, or until the phone is gone.
    private async Task HoldAsync(SyncChannel channel, SyncPeer peer)
    {
        await using (channel.ConfigureAwait(false))
        {
            CancellationToken token;
            lock (_gate)
                token = _remotes.Token;
            if (_isPaused || !_keys.Knows(peer))
            {
                await channel.StopAsync(SyncFailure.Busy).ConfigureAwait(false);
                return;
            }

            var offer = new Offered(channel, peer, new(TaskCreationOptions.RunContinuationsAsynchronously));
            Task<(SyncFrame Kind, byte[] Body)> next;
            Offered? former;
            lock (_gate)
            {
                _offers.Remove(peer.Id, out former);
                _offers[peer.Id] = offer;
                _links[channel] = peer.Id;
                next = channel.WatchAsync();
            }

            // The phone came anew: the former connection is one it does not know any more.
            if (former is not null)
            {
                Unlink(former.Channel);
                former.Over.TrySetResult();
            }

            OffersChanged?.Invoke();
            Linked?.Invoke();
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var stopped = Task.Delay(Timeout.Infinite, stop.Token);
                while (await Task.WhenAny(next, offer.Over.Task, stopped).ConfigureAwait(false) == next && next.IsCompletedSuccessfully)
                {
                    var (kind, body) = await next.ConfigureAwait(false);
                    if (kind != SyncFrame.Sounding)
                        break;
                    // Once the connection is taken, whoever controls the phone reads on.
                    lock (_gate)
                    {
                        if (!_offers.TryGetValue(peer.Id, out var mine) || mine != offer)
                            break;
                        next = channel.WatchAsync();
                    }

                    try
                    {
                        Hear(peer.Id, body);
                    }
                    catch (SyncException)
                    {
                        break;
                    }
                }

                await stop.CancelAsync().ConfigureAwait(false);
            }

            Unlink(channel);

            bool isLeft;
            lock (_gate)
                isLeft = _offers.TryGetValue(peer.Id, out var last) && last == offer && _offers.Remove(peer.Id);
            if (isLeft)
                OffersChanged?.Invoke();
            else
                await offer.Over.Task.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Leaves a connection with a paired computer, by which it may control the player of this device, and serves it once it does.
    /// </summary>
    /// <param name="id">
    /// The computer.
    /// </param>
    /// <param name="token">
    /// Takes the connection back, unless the computer uses it already.
    /// </param>
    /// <returns>
    /// Why it ended.
    /// </returns>
    internal async Task<SyncFailure> OfferAsync(string id, CancellationToken token)
    {
        try
        {
            if (await ComputerAsync(id).ConfigureAwait(false) is not { } peer)
                return SyncFailure.NotPaired;
            if (_isPaused)
                return SyncFailure.Busy;
            return await VisitAsync(peer, AddressesOf(peer), peer.Port, Convert.FromHexString(peer.Key), peer.Fingerprint, SyncPurpose.Offer, async (channel, known) =>
            {
                await using (channel.ConfigureAwait(false))
                {
                    CancellationTokenSource both;
                    lock (_gate)
                        both = CancellationTokenSource.CreateLinkedTokenSource(token, _remotes.Token);
                    try
                    {
                        using (both)
                        {
                            if (!_keys.Knows(known))
                                throw new SyncException(SyncFailure.NotPaired);
                            lock (_gate)
                                _links[channel] = known.Id;
                            Linked?.Invoke();
                            while (true)
                            {
                                var (kind, body) = await channel.ReadAsync(both.Token).ConfigureAwait(false);
                                if (kind == SyncFrame.Begin)
                                    break;
                                if (kind != SyncFrame.Sounding)
                                    throw new SyncException(SyncFailure.Unexpected);
                                Hear(known.Id, body);
                            }
                        }
                    }
                    finally
                    {
                        Unlink(channel);
                    }

                    await ServeAsync(channel, known).ConfigureAwait(false);
                }

                return SyncFailure.None;
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return SyncFailure.Cancelled;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // It ends whenever the computer or the network does: nothing to be written down.
            return exception is SyncException known ? known.Reason : SyncFailure.Unexpected;
        }
    }

    // The other side of it. The keys of the peer were proved; it may do here what its owner may do with the player.
    private async Task ServeAsync(SyncChannel channel, SyncPeer peer)
    {
        await using (channel.ConfigureAwait(false))
        {
            CancellationToken token;
            lock (_gate)
                token = _remotes.Token;
            if (Remote is not { } serve || _isPaused || !_keys.Knows(peer))
            {
                await channel.StopAsync(SyncFailure.Busy).ConfigureAwait(false);
                return;
            }

            await serve(channel, peer, token).ConfigureAwait(false);
        }
    }

    private void EndRemotes()
    {
        CancellationTokenSource former;
        lock (_gate)
            (former, _remotes) = (_remotes, new());
        former.Cancel();
    }

    private async Task<SyncTalked> TalkAsync(SyncChannel channel, bool isHost, SyncPeer peer, CancellationToken token)
    {
        await using (channel.ConfigureAwait(false))
        {
            // One at a time, and none while a restored library takes the place of this one.
            await _talk.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!_keys.Knows(peer))
                    throw new SyncException(SyncFailure.NotPaired);
                var shares = new SyncMoments.Shares(_switches.IsOn(SyncSwitches.Playback(peer.Id)), _switches.IsOn(SyncSwitches.Mixes(peer.Id)))
                {
                    Music = _switches.IsOn(SyncSwitches.Music(peer.Id)),
                };
                return await new SyncTalk(channel, isHost, _moments, peer, _keys.Load().Id, shares, IsMaking, _time).RunAsync(token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not SyncException { Reason: SyncFailure.Lost or SyncFailure.CancelledThere })
            {
                await channel.StopAsync(exception is SyncException known ? known.Reason : token.IsCancellationRequested ? SyncFailure.Cancelled : SyncFailure.Unexpected)
                    .ConfigureAwait(false);
                throw;
            }
            finally
            {
                _talk.Release();
            }
        }
    }

    private async Task ConnectAsync(SyncPeer? peer, IReadOnlyList<IPAddress> addresses, int port, byte[] key, string? fingerprint)
    {
        if (await JoinAsync(peer).ConfigureAwait(false) || !TryBegin(peer?.Id, quiet: false, out var running))
            return;
        Show(new(SyncPhase.Waiting) { Device = peer?.Name });
        try
        {
            await _keeper.RunAsync(async stopped =>
            {
                using var stop = stopped.Register(running.Cancel);
                await WorkAsync(running, token => VisitAsync(peer, addresses, port, key, fingerprint, SyncPurpose.Library,
                    (channel, known) => SyncAsync(channel, isHost: false, known, token), token), stopped).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning($"The sync could not be started ({exception.GetType().Name}).");
        }
        finally
        {
            End(running);
        }
    }

    // The owner presses the button while the app syncs by itself: with the same computer that sync becomes theirs, another one makes room.
    private async Task<bool> JoinAsync(SyncPeer? peer)
    {
        Task over;
        bool same;
        lock (_gate)
        {
            if (_running is null || !_isQuiet)
                return false;
            same = peer is not null && _with == peer.Id;
            if (same)
                _isQuiet = false;
            else
                _running.Cancel();
            over = _over!.Task;
        }

        if (same && !Status.IsRunning)
            Show(new(SyncPhase.Waiting) { Device = peer!.Name });
        await over.ConfigureAwait(false);
        return same;
    }

    // Finds the computer, proves the key and does what was wanted there.
    private async Task<T> VisitAsync<T>(SyncPeer? peer, IReadOnlyList<IPAddress> addresses, int port, byte[] key, string? fingerprint, SyncPurpose purpose,
        Func<SyncChannel, SyncPeer, Task<T>> visit, CancellationToken token)
    {
        // Where another device answers: it has got an address the computer had before.
        var others = new HashSet<IPEndPoint>();
        while (true)
        {
            var (plain, place) = await FindAsync(peer, addresses, port, purpose, others, token).ConfigureAwait(false);
            await using var closing = plain.ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(GreetingLimit);
            SyncChannel channel;
            SyncPeer known;
            var isSecure = false;
            try
            {
                var (secure, found) = await SyncKeys.SecureGuestAsync(Wrap?.Invoke(plain) ?? plain, fingerprint, limit.Token).ConfigureAwait(false);
                isSecure = true;
                channel = new(secure);
                try
                {
                    known = await GreetAsGuestAsync(channel, peer, key, found, addresses, port, purpose, limit.Token).ConfigureAwait(false);
                }
                catch
                {
                    await channel.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new SyncException(SyncFailure.Lost);
            }
            catch (SyncException exception) when (exception.Reason == SyncFailure.NotPaired && !isSecure && peer is not null && others.Add(place))
            {
                continue;
            }

            return await visit(channel, known).ConfigureAwait(false);
        }
    }

    // The app on the computer may be started after the button on the phone was pressed, and the computer may have another address since the last time.
    private async Task<(Stream Stream, IPEndPoint Place)> FindAsync(SyncPeer? peer, IReadOnlyList<IPAddress> addresses, int port, SyncPurpose purpose, HashSet<IPEndPoint> others,
        CancellationToken token)
    {
        var begun = _time.GetTimestamp();
        while (true)
        {
            foreach (var address in addresses)
            {
                if (await TryAsync(new(address, port)).ConfigureAwait(false) is { } stream)
                    return (stream, new(address, port));
            }

            if (peer is not null && await LanProbe.FindAsync(peer.Key, [.. Ports.Append(port).Where(p => p > 0).Distinct()], token).ConfigureAwait(false) is { } found
                && await TryAsync(found).ConfigureAwait(false) is { } there)
                return (there, found);
            // A sync the app began may have become one the owner waits for.
            var time = peer is null ? TimeSpan.FromSeconds(10) : others.Count > 0 || purpose is SyncPurpose.Talk or SyncPurpose.Remote or SyncPurpose.Offer || _isQuiet ? TimeSpan.Zero : SearchTime;
            if (addresses.Count == 0 && peer is null || _time.GetElapsedTime(begun) >= time)
                throw new SyncException(others.Count > 0 ? SyncFailure.NotPaired : SyncFailure.NotFound);
            await Task.Delay(TimeSpan.FromSeconds(1), _time, token).ConfigureAwait(false);
        }

        async Task<Stream?> TryAsync(IPEndPoint place)
        {
            if (others.Contains(place))
                return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(ConnectLimit);
            try
            {
                return await LanSockets.ConnectAsync(place.Address, place.Port, limit.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException || exception is OperationCanceledException && !token.IsCancellationRequested)
            {
                // The next address, or the same ones a little later.
                return null;
            }
        }
    }

    private async Task<SyncPeer> GreetAsGuestAsync(SyncChannel channel, SyncPeer? peer, byte[] key, string fingerprint, IReadOnlyList<IPAddress> addresses, int port,
        SyncPurpose purpose, CancellationToken token)
    {
        var hello = new SyncHello(Version, peer is null, _keys.Load().Id, _keeper.DeviceName, SyncKeys.Random(32)) { Purpose = purpose };
        await channel.SendAsync(SyncFrame.Hello, hello, SyncJson.Default.SyncHello, token).ConfigureAwait(false);
        var welcome = await channel.ReceiveAsync(SyncFrame.Welcome, SyncJson.Default.SyncWelcome, token).ConfigureAwait(false);
        // The computer proves first: one that only stands in between learns nothing from this side.
        if (welcome.Id is not { Length: 32 } || !welcome.Id.All(char.IsAsciiHexDigitLower) || peer is not null && welcome.Id != peer.Id
            || !SyncKeys.Same(welcome.Proof, Expected()) && !(peer is not null && SyncKeys.Same(welcome.NextProof, Expected())))
        {
            throw new SyncException(peer is null ? SyncFailure.CodeRefused : SyncFailure.NotPaired);
        }

        await channel.SendAsync(SyncFrame.Proof, new(SyncKeys.Prove(key, false, hello, welcome.Id, welcome.Nonce, fingerprint)), SyncJson.Default.SyncProof, token)
            .ConfigureAwait(false);
        var accepted = await channel.ReceiveAsync(SyncFrame.Accepted, SyncJson.Default.SyncAccepted, token).ConfigureAwait(false);
        if (peer is null && !SyncGuard.IsHash(accepted.Key))
            throw new SyncException(SyncFailure.Unexpected);
        // The computer may have moved to another address since.
        var known = new SyncPeer(welcome.Id, SyncGuard.Text(welcome.Name, 60) ?? "?", peer?.Key ?? accepted.Key!)
        {
            Fingerprint = fingerprint,
            Port = welcome.Port is > 0 and < 65536 ? welcome.Port : port,
            Addresses = [.. (welcome.Addresses ?? []).Take(MaxAddresses).Where(a => IPAddress.TryParse(a, out var address) && LanSockets.IsLocal(address))
                .Union(addresses.Select(a => a.ToString())).Take(MaxAddresses)],
        };
        if (peer is null)
        {
            _keys.Save(known);
            await channel.SendAsync(SyncFrame.Saved, token).ConfigureAwait(false);
        }
        else if (peer.Name != known.Name || peer.Port != known.Port || !peer.Addresses.SequenceEqual(known.Addresses))
        {
            _keys.Update(known.Id, _ => known);
        }

        channel.Open();
        return known;

        string Expected() => SyncKeys.Prove(key, true, hello, welcome.Id, welcome.Nonce, fingerprint);
    }

    private async Task<SyncResult> SyncAsync(SyncChannel channel, bool isHost, SyncPeer peer, CancellationToken token)
    {
        await using (channel.ConfigureAwait(false))
        {
            var session = new SyncSession(channel, isHost, _library, peer.Id, (phase, done, total, title) => Show(new(phase)
            {
                Done = done, Total = total, Title = title, Device = peer.Name,
            }), _switches.IsOn(SyncSwitches.Music(peer.Id)));
            try
            {
                lock (_gate)
                    _with = peer.Id;
                // Forgotten between the greeting and now.
                if (!_keys.Knows(peer))
                    throw new SyncException(SyncFailure.NotPaired);
                return await session.RunAsync(token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not SyncException { Reason: SyncFailure.Lost or SyncFailure.CancelledThere })
            {
                await channel.StopAsync(exception is SyncException known ? known.Reason : token.IsCancellationRequested ? SyncFailure.Cancelled : SyncFailure.Unexpected)
                    .ConfigureAwait(false);
                throw;
            }
        }
    }

    // One sync at a time.
    private bool TryBegin(string? peer, bool quiet, out CancellationTokenSource running)
    {
        lock (_gate)
        {
            running = new();
            if (_running is not null || _isPaused)
                return false;
            (_running, _with, _isQuiet) = (running, peer, quiet);
            _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    private void End(CancellationTokenSource running)
    {
        lock (_gate)
        {
            if (_running != running)
                return;
            (_running, _with, _isQuiet) = (null, null, false);
            if (!_isOpen && !Remains)
                StopListening();
            _over?.TrySetResult();
        }

        // Nothing ran: the system did not let it.
        if (Status.Phase is not (SyncPhase.Done or SyncPhase.Stopped))
            Show(new(SyncPhase.Stopped) { Failure = SyncFailure.Unexpected });
    }

    private async Task<SyncStatus> WorkAsync(CancellationTokenSource running, Func<CancellationToken, Task<SyncResult>> work, CancellationToken stopped = default)
    {
        var device = Status.Device;
        SyncStatus end;
        try
        {
            var result = await Task.Run(() => work(running.Token)).ConfigureAwait(false);
            end = new(SyncPhase.Done) { Result = result, Device = Status.Device ?? device };
            _logger.LogInformation($"Synced: {result.Added} added, {result.Changed} changed, {result.Trashed} to the trash, {result.Failed} failed.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The system stops the job when the network is gone, before the connection itself tells: nobody has cancelled anything.
            var failure = stopped.IsCancellationRequested ? SyncFailure.Lost
                : running.IsCancellationRequested ? SyncFailure.Cancelled : exception is SyncException known ? known.Reason : SyncFailure.Unexpected;
            end = new(SyncPhase.Stopped) { Failure = failure, Device = Status.Device ?? device };
            _logger.LogInformation($"The sync ended: {failure} ({exception.GetType().Name}).");
        }

        bool quiet;
        lock (_gate)
            quiet = _isQuiet;
        // What the app did by itself leaves no result to be read. The page goes back to where it was.
        if (quiet)
            Status = new(SyncPhase.Done);
        else
            Show(end);
        End(running);
        if (quiet)
            ShowRest();
        return end;
    }

    // The library is about to be replaced by a restored one: a sync must not write into either.
    async Task IRestoreParticipant.BeforeSwitchAsync()
    {
        Task over;
        lock (_gate)
        {
            _isPaused = true;
            over = _running is null ? Task.CompletedTask : _over!.Task;
        }

        Cancel();
        EndRemotes();
        await over.ConfigureAwait(false);
        await _talks.CancelAsync().ConfigureAwait(false);
        await _talk.WaitAsync().ConfigureAwait(false);
        _holdsTalks = true;
    }

    Task IRestoreParticipant.AfterSwitchAsync(bool switched)
    {
        lock (_gate)
            (_isPaused, _talks) = (false, new());
        if (_holdsTalks)
            _talk.Release();
        _holdsTalks = false;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Cancel();
        _talks.Cancel();
        EndRemotes();
        lock (_gate)
            StopListening();
        _keys.Dispose();
    }

    // A connection a phone has left here. It is over when the control by it is.
    private sealed record Offered(SyncChannel Channel, SyncPeer Peer, TaskCompletionSource Over);
}
