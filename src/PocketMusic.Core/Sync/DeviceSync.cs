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
    /// For a question, what would be removed here.
    /// </summary>
    public SyncQuestion? Question { get; init; }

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
    public bool IsRunning => Phase is SyncPhase.Comparing or SyncPhase.Question or SyncPhase.QuestionThere or SyncPhase.Copying or SyncPhase.Applying;
}

/// <summary>
/// The sync with another device of the owner in the local network. It is only ever started by hand: the computer listens while its page is
/// open or a sync runs, the phone connects when the owner presses the button. No server and nothing on the internet takes part.
/// </summary>
public sealed class DeviceSync : IRestoreParticipant, IDisposable
{
    internal const int Version = 1;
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

    private readonly SyncLibrary _library;
    private readonly SyncKeys _keys;
    private readonly ISyncKeeper _keeper;
    private readonly TimeProvider _time;
    private readonly ILogger<DeviceSync> _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _greeting = new(4, 4);
    private CancellationTokenSource? _listening;
    private CancellationTokenSource? _running;
    private TaskCompletionSource? _over;
    private TaskCompletionSource<SyncDecision>? _question;
    private SyncQuestion? _asked;
    private string? _with;
    private (byte[] Secret, DateTimeOffset Until)? _secret;
    private ITimer? _renewal;
    private int _tries;
    private int _port;
    private bool _isOpen;
    private bool _isPaused;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="library">
    /// The library.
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
    public DeviceSync(SyncLibrary library, ISecretStore secrets, IAppDirectories directories, ISyncKeeper keeper, TimeProvider time, ILogger<DeviceSync> logger)
    {
        (_library, _keeper, _time, _logger) = (library, keeper, time, logger);
        _keys = new(secrets, directories);
    }

    /// <summary>
    /// The status changed, on any thread.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// What is going on.
    /// </summary>
    public SyncStatus Status { get; private set; } = new(SyncPhase.Idle);

    /// <summary>
    /// The port this device listens on; 0 while it does not.
    /// </summary>
    public int Port => _port;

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
        await _library.ForgetAsync(id).ConfigureAwait(false);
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
    /// Begins to listen, as long as the page is open.
    /// </summary>
    public void Open()
    {
        lock (_gate)
        {
            _isOpen = true;
            if (_listening is not null)
                return;
            _listening = new();
            _ = ListenAsync(_listening);
        }
    }

    /// <summary>
    /// The page was closed: nobody new is let in. A sync that runs goes on to its end.
    /// </summary>
    public void Close()
    {
        lock (_gate)
        {
            _isOpen = false;
            if (_running is not null)
                return;
            StopListening();
        }

        Show(new(SyncPhase.Idle));
    }

    private void StopListening()
    {
        _listening?.Cancel();
        _listening = null;
        _secret = null;
        _renewal?.Dispose();
        _renewal = null;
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
    /// Answers the question about the removals.
    /// </summary>
    /// <param name="decision">
    /// The answer.
    /// </param>
    public void Answer(SyncDecision decision)
    {
        lock (_gate)
            _question?.TrySetResult(decision);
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
            listens = _listening is not null && _port != 0;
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
            if (_listening is null)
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
            _port = door.Port;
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
            if (!token.IsCancellationRequested)
                Show(new(SyncPhase.Stopped) { Failure = exception is SyncException known ? known.Reason : SyncFailure.NoNetwork });
        }
        finally
        {
            _port = 0;
            lock (_gate)
            {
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
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(listening))
            {
                limit.CancelAfter(GreetingLimit);
                var secure = await SyncKeys.SecureHostAsync(Wrap?.Invoke(plain) ?? plain, _keys.Certificate(), limit.Token).ConfigureAwait(false);
                channel = new(secure);
                try
                {
                    peer = await GreetAsHostAsync(channel, limit.Token).ConfigureAwait(false);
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
            if (!TryBegin(peer.Id, out var running))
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

    private async Task<SyncPeer> GreetAsHostAsync(SyncChannel channel, CancellationToken token)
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

        channel.Open();
        return peer;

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
    /// Syncs with a paired computer. It may open its page a little later: it is looked for during two minutes.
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
            peer = await Task.Run(() => _keys.Load().Peers.FirstOrDefault(p => p.Id == id)).ConfigureAwait(false);
        }
        catch (SyncException exception)
        {
            Show(new(SyncPhase.Stopped) { Failure = exception.Reason });
            return;
        }

        if (peer is not { Fingerprint: { } fingerprint })
        {
            Show(new(SyncPhase.Stopped) { Failure = SyncFailure.NotPaired });
            return;
        }

        var addresses = peer.Addresses.Select(a => IPAddress.TryParse(a, out var address) ? address : null).Where(LanSockets.IsLocal).OfType<IPAddress>().ToList();
        await ConnectAsync(peer, addresses, peer.Port, Convert.FromHexString(peer.Key), fingerprint).ConfigureAwait(false);
    }

    private async Task ConnectAsync(SyncPeer? peer, IReadOnlyList<IPAddress> addresses, int port, byte[] key, string? fingerprint)
    {
        if (!TryBegin(peer?.Id, out var running))
            return;
        Show(new(SyncPhase.Waiting) { Device = peer?.Name });
        try
        {
            await _keeper.RunAsync(async stopped =>
            {
                using var stop = stopped.Register(running.Cancel);
                await WorkAsync(running, async token =>
                {
                    var plain = await FindAsync(addresses, port, peer is null ? TimeSpan.FromSeconds(10) : SearchTime, token).ConfigureAwait(false);
                    await using (plain.ConfigureAwait(false))
                    {
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                        limit.CancelAfter(GreetingLimit);
                        SyncChannel channel;
                        SyncPeer known;
                        try
                        {
                            var (secure, found) = await SyncKeys.SecureGuestAsync(Wrap?.Invoke(plain) ?? plain, fingerprint, limit.Token).ConfigureAwait(false);
                            channel = new(secure);
                            try
                            {
                                known = await GreetAsGuestAsync(channel, peer, key, found, addresses, port, limit.Token).ConfigureAwait(false);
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

                        return await SyncAsync(channel, isHost: false, known, token).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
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

    // The page on the computer may be opened after the button on the phone was pressed.
    private async Task<Stream> FindAsync(IReadOnlyList<IPAddress> addresses, int port, TimeSpan time, CancellationToken token)
    {
        var begun = _time.GetTimestamp();
        while (true)
        {
            foreach (var address in addresses)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(ConnectLimit);
                try
                {
                    return await LanSockets.ConnectAsync(address, port, limit.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException || exception is OperationCanceledException && !token.IsCancellationRequested)
                {
                    // The next address, or the same ones a little later.
                }
            }

            if (addresses.Count == 0 || _time.GetElapsedTime(begun) >= time)
                throw new SyncException(SyncFailure.NotFound);
            await Task.Delay(TimeSpan.FromSeconds(1), _time, token).ConfigureAwait(false);
        }
    }

    private async Task<SyncPeer> GreetAsGuestAsync(SyncChannel channel, SyncPeer? peer, byte[] key, string fingerprint, IReadOnlyList<IPAddress> addresses, int port,
        CancellationToken token)
    {
        var hello = new SyncHello(Version, peer is null, _keys.Load().Id, _keeper.DeviceName, SyncKeys.Random(32));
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
                Done = done, Total = total, Title = title, Device = peer.Name, Question = phase == SyncPhase.Question ? _asked : null,
            }), AskAsync);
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

    private async Task<SyncDecision> AskAsync(SyncQuestion asked, CancellationToken token)
    {
        TaskCompletionSource<SyncDecision> question = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
            (_question, _asked) = (question, asked);
        try
        {
            return await question.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
                _question = null;
        }
    }

    // One sync at a time.
    private bool TryBegin(string? peer, out CancellationTokenSource running)
    {
        lock (_gate)
        {
            running = new();
            if (_running is not null || _isPaused)
                return false;
            (_running, _with) = (running, peer);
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
            (_running, _with) = (null, null);
            _over?.TrySetResult();
            if (!_isOpen)
                StopListening();
        }

        // Nothing ran: the system did not let it.
        if (Status.Phase is not (SyncPhase.Done or SyncPhase.Stopped))
            Show(new(SyncPhase.Stopped) { Failure = SyncFailure.Unexpected });
    }

    private async Task WorkAsync(CancellationTokenSource running, Func<CancellationToken, Task<SyncResult>> work)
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
            var failure = running.IsCancellationRequested ? SyncFailure.Cancelled : exception is SyncException known ? known.Reason : SyncFailure.Unexpected;
            end = new(SyncPhase.Stopped) { Failure = failure, Device = Status.Device ?? device };
            _logger.LogInformation($"The sync ended: {failure} ({exception.GetType().Name}).");
        }

        Show(end);
        End(running);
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
        await over.ConfigureAwait(false);
    }

    Task IRestoreParticipant.AfterSwitchAsync(bool switched)
    {
        lock (_gate)
            _isPaused = false;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Cancel();
        lock (_gate)
            StopListening();
        _keys.Dispose();
    }
}
