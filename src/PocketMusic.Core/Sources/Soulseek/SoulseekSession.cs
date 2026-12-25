using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Sources.Soulseek;

public sealed record SoulseekPreferences
{
    public string? Name { get; init; }
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// The own switch of Soulseek up to 0.9.0: read once to switch on the common rule of the downloads.
    /// </summary>
    public bool WifiOnly { get; init; }

    public bool Share { get; init; }
    public bool ShareConfirmed { get; init; }
    public int Slots { get; init; } = 2;
    public int Speed { get; init; } = 500;

    /// <summary>
    /// Until when a song whose link the owner sent keeps the client online while the app is on the screen.
    /// </summary>
    public DateTimeOffset? OfferedUntil { get; init; }
}

[JsonSerializable(typeof(SoulseekPreferences))]
[JsonSerializable(typeof(SoulseekHit))]
internal partial class SoulseekJson : JsonSerializerContext;

public enum SoulseekAccountStatus { SignedOut, Idle, Connecting, Connected, ConnectionLost, SecretUnavailable }
public enum SoulseekSignIn { Connected, Created, WrongPassword, InvalidUsername, Unreachable }

public sealed class SoulseekSession : IDisposable
{
    private static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OfferTime = TimeSpan.FromDays(7);
    private static readonly TimeSpan LoginTime = TimeSpan.FromSeconds(10);
    private const int MaxReconnects = 5;
    private readonly LibraryDbWriter _writer;
    private readonly ISecretStore _secrets;
    private readonly OutboundBoundary _boundary;
    private readonly INetworkStatus _network;
    private readonly IStorageAccess _storage;
    private readonly LibraryEvents _library;
    private readonly SoulseekShares _shares;
    private readonly TimeProvider _clock;
    private readonly ILogger<SoulseekSession> _logger;
    private readonly Func<ISoulseekWire> _createWire;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ITimer _idle;
    private readonly ITimer _shareRefresh;
    private readonly CancellationTokenSource _dispose = new();
    private volatile SoulseekPreferences _preferences = new();
    private volatile string? _reference;
    private volatile ISoulseekWire? _wire;
    private volatile SoulseekAccountStatus _status;
    private volatile bool _foreground;
    private int _operations;
    private int _downloads;
    private int _shareRevision;
    private int _indexedRevision = -1;
    private (int Directories, int Files, int Speed)? _advertisedShares;
    private volatile bool _listenerUnavailable;
    private bool _listening;
    private bool _shareLogged;
    private readonly Lock _reconnectLock = new();
    // When the last attempt was and how long the next one waits, in monotonic time: a corrected clock of the phone must not stop the attempts.
    private (long Since, TimeSpan Wait)? _reconnect;
    private int _reconnectAttempts;
    private volatile TaskCompletionSource<IReadOnlyCollection<string>> _phrases = NewPhrases();

    internal SoulseekSession(LibraryDbWriter writer, ISecretStore secrets, OutboundBoundary boundary, INetworkStatus network,
        IStorageAccess storage, LibraryEvents library, SoulseekShares shares, TimeProvider clock, ILogger<SoulseekSession> logger,
        Func<ISoulseekWire> createWire)
    {
        _writer = writer;
        _secrets = secrets;
        _boundary = boundary;
        _network = network;
        _storage = storage;
        _library = library;
        _shares = shares;
        _clock = clock;
        _logger = logger;
        _createWire = createWire;
        shares.TransferEnded += ArmIdle;
        shares.Outdated += ReadSharesAgain;
        _idle = clock.CreateTimer(_ => Background(CheckIdleAsync()), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _shareRefresh = clock.CreateTimer(_ => Background(RefreshAsync()), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Ready = LoadAsync();
        network.Changed += OnConditionsChanged;
        storage.Changed += OnConditionsChanged;
        library.Changed += OnLibraryChanged;
        Background(ResumeOfferAsync());
    }

    public Task Ready { get; }
    public SoulseekPreferences Preferences => _preferences;
    public SoulseekAccountStatus Status => _status;
    public bool SignedIn => _reference is not null;
    public bool CanUse => _preferences.Enabled && SignedIn;
    public bool SharingActive => _shares.Active;
    public bool SharingUnavailable => _preferences.Share && _listenerUnavailable;
    public event EventHandler? Changed;

    private async Task LoadAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        var account = await _writer.Database.ReadAsync(c => c.Query(
            "SELECT settings_json, secret_ref FROM source_account WHERE source='Soulseek'",
            r => (Settings: r.GetString(0), Reference: r.IsDBNull(1) ? null : r.GetString(1))).SingleOrDefault()).ConfigureAwait(false);
        if (account.Settings is not null)
        {
            try
            {
                var saved = JsonSerializer.Deserialize(account.Settings, SoulseekJson.Default.SoulseekPreferences) ?? new();
                _preferences = saved with { Share = saved.Share && saved.ShareConfirmed, Slots = Math.Clamp(saved.Slots, 1, 5),
                    Speed = saved.Speed == 0 ? 0 : Math.Max(100, saved.Speed) };
            }
            catch (JsonException)
            {
                _logger.LogWarning("Soulseek account settings could not be read.");
            }
        }
        if (_preferences.Name is not null && _secrets.GetState(account.Reference) == SourceSignInState.Ready)
            _reference = account.Reference;
        else if (_preferences.Name is not null && account.Reference is not null && _secrets.IsUnavailable)
        {
            // The password is there and only cannot be read now: the owner stays signed in.
            _reference = account.Reference;
            SetStatus(SoulseekAccountStatus.SecretUnavailable);
            return;
        }

        SetStatus(SignedIn ? SoulseekAccountStatus.Idle : SoulseekAccountStatus.SignedOut);
    }

    public async Task<SoulseekSignIn> SignInAsync(string name, string password, CancellationToken token = default)
    {
        await Ready.WaitAsync(token).ConfigureAwait(false);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_preferences.Enabled || string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(password))
                return SoulseekSignIn.Unreachable;
            name = name.Trim();
            Close();
            var result = await LoginAsync(name, password, listen: false, token).ConfigureAwait(false);
            if (!LoginSucceeded(result))
                return result switch
                {
                    SoulseekLoginResult.WrongPassword => SoulseekSignIn.WrongPassword,
                    SoulseekLoginResult.InvalidUsername => SoulseekSignIn.InvalidUsername,
                    _ => SoulseekSignIn.Unreachable,
                };

            ResetReconnect();
            var old = _reference;
            string? saved = null;
            try
            {
                saved = _secrets.Save(password);
                await SaveAsync(_preferences with { Name = name }, saved, token).ConfigureAwait(false);
            }
            catch
            {
                Close();
                if (saved is not null)
                    _secrets.Remove(saved);
                throw;
            }

            if (old is not null)
                _secrets.Remove(old);
            _shares.UserName = name;
            SetStatus(SoulseekAccountStatus.Connected);
            await SyncSharingAsync(token).ConfigureAwait(false);
            ArmIdle();
            return result == SoulseekLoginResult.Created ? SoulseekSignIn.Created : SoulseekSignIn.Connected;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SignOutAsync(CancellationToken token = default)
    {
        await Ready.WaitAsync(token).ConfigureAwait(false);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var old = _reference;
            // The password could not be removed: a sign-out by halves would leave it behind.
            if (old is not null && _secrets.IsUnavailable)
                throw new IOException("The stored password cannot be removed now.");
            Close();
            await SaveAsync(_preferences, null, token).ConfigureAwait(false);
            if (old is not null)
                _secrets.Remove(old);
            SetStatus(SoulseekAccountStatus.SignedOut);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Signs out although the stored password cannot be read or removed: every credential of the app is given up with its key.
    /// </summary>
    /// <param name="token">
    /// Cancels the wait.
    /// </param>
    /// <returns>
    /// A task that completes when the owner can sign in again.
    /// </returns>
    public async Task ForgetAsync(CancellationToken token = default)
    {
        await Ready.WaitAsync(token).ConfigureAwait(false);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // The key store may have come back since the owner was asked: then nothing has to be given up.
            if (!_secrets.IsUnavailable)
            {
                SetStatus(SignedIn ? SoulseekAccountStatus.Idle : SoulseekAccountStatus.SignedOut);
                return;
            }
            Close();
            _secrets.ForgetAll();
            await SaveAsync(_preferences, null, token).ConfigureAwait(false);
            SetStatus(SoulseekAccountStatus.SignedOut);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SetEnabledAsync(bool enabled) => ChangeAsync(p => p with { Enabled = enabled });
    internal Task ClearWifiOnlyAsync() => ChangeAsync(p => p with { WifiOnly = false });
    public Task SetShareAsync(bool enabled, bool confirmed = false) => ChangeAsync(p =>
        p with { Share = enabled && (confirmed || p.ShareConfirmed), ShareConfirmed = confirmed || p.ShareConfirmed }, startSharing: enabled);
    public Task SetLimitsAsync(int slots, int speed) => ChangeAsync(p =>
        p with { Slots = Math.Clamp(slots, 1, 5), Speed = speed == 0 ? 0 : Math.Max(100, speed) });

    public async Task<SoulseekShareSummary> ShareSummaryAsync(CancellationToken token = default)
    {
        var index = await _shares.ReadAsync(token).ConfigureAwait(false);
        return new(index.Count, index.Sum(file => file.Size));
    }

    /// <summary>
    /// A link to a file of the collection was sent: for a week the client is online whenever the app is on the screen and the collection
    /// may be shared, so that the other phone finds the file. Without this it would sleep after five minutes.
    /// </summary>
    public Task OfferAsync() => ChangeAsync(p => p with { OfferedUntil = _clock.GetUtcNow() + OfferTime }, startSharing: true);

    /// <summary>
    /// The file of a track as the peers see it, or <see langword="null"/> when the collection is not shared or the file is not a part of it.
    /// </summary>
    internal async Task<SoulseekShareFile?> SharedFileAsync(long trackId, CancellationToken token = default)
    {
        await Ready.WaitAsync(token).ConfigureAwait(false);
        return CanUse && _preferences.Share ? await _shares.FindAsync(trackId, token).ConfigureAwait(false) : null;
    }

    /// <summary>
    /// The track of this phone a link of its own stands for.
    /// </summary>
    internal async Task<long?> OwnTrackAsync(SoulseekLink link, CancellationToken token = default)
    {
        await Ready.WaitAsync(token).ConfigureAwait(false);
        return SignedIn && string.Equals(link.User, _preferences.Name, StringComparison.Ordinal)
            ? await _shares.TrackAtAsync(link.Path, token).ConfigureAwait(false) : null;
    }

    public void SetForeground(bool visible)
    {
        _foreground = visible;
        OnConditionsChanged(this, EventArgs.Empty);
    }

    public async Task RetryAsync(CancellationToken token = default)
    {
        using var use = Use(download: false);
        ResetReconnect();
        await ConnectAsync(token).ConfigureAwait(false);
    }

    private async Task ChangeAsync(Func<SoulseekPreferences, SoulseekPreferences> change, bool startSharing = false)
    {
        await Ready.ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var next = change(_preferences);
            if (next == _preferences)
                return;
            if (!next.Enabled || !next.Share)
            {
                _shares.Stop();
                _listenerUnavailable = false;
                _indexedRevision = -1;
            }
            await SaveAsync(next, _reference, _dispose.Token).ConfigureAwait(false);
            if (!next.Enabled)
            {
                ResetReconnect();
                Close();
            }
            else
                await SyncSharingAsync(_dispose.Token).ConfigureAwait(false);
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _gate.Release();
        }

        if (startSharing && MayShare)
            await RefreshAsync(connectForShare: true).ConfigureAwait(false);
    }

    private async Task SaveAsync(SoulseekPreferences preferences, string? reference, CancellationToken token)
    {
        var json = JsonSerializer.Serialize(preferences, SoulseekJson.Default.SoulseekPreferences);
        await _writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO source_account(source,settings_json,secret_ref) VALUES ('Soulseek',@settings,@ref)
            ON CONFLICT(source) DO UPDATE SET settings_json=excluded.settings_json, secret_ref=excluded.secret_ref
            """, ("@settings", json), ("@ref", reference)), token).ConfigureAwait(false);
        _preferences = preferences;
        _reference = reference;
    }

    private bool MayShare => CanUse && _preferences.Share && _network.IsUnmetered && _storage.HasCollectionAccess
        && _storage.IsMounted && (_foreground || Volatile.Read(ref _downloads) > 0);

    private bool Offers => _preferences.OfferedUntil > _clock.GetUtcNow() && _foreground && MayShare;

    private async Task ResumeOfferAsync()
    {
        await Ready.ConfigureAwait(false);
        if (Offers)
            await RefreshAsync(connectForShare: true).ConfigureAwait(false);
    }

    internal IDisposable Use(bool download)
    {
        Interlocked.Increment(ref _operations);
        if (download)
            Interlocked.Increment(ref _downloads);
        return new Lease(this, download);
    }

    private void EndUse(bool download)
    {
        if (download && Interlocked.Decrement(ref _downloads) == 0 && !_foreground)
            OnConditionsChanged(this, EventArgs.Empty);
        if (Interlocked.Decrement(ref _operations) == 0)
        {
            ArmIdle();
            if (MayShare && !SharingActive && !SharingUnavailable && _wire is { Connected: true })
                Background(RefreshAsync());
        }
    }

    internal async Task<ISoulseekWire> ConnectAsync(CancellationToken token)
    {
        await Ready.WaitAsync(token).ConfigureAwait(false);
        while (true)
        {
            TimeSpan delay;
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!_preferences.Enabled || _reference is not { } reference || !_network.IsConnected)
                    break;
                if (_wire is { Connected: true } connected)
                    return connected;

                var retry = ReconnectDelay();
                if (retry is null)
                    break;
                delay = retry.Value;
                if (delay <= TimeSpan.Zero)
                {
                    if (_secrets.Read(reference) is not { } password)
                    {
                        if (_secrets.IsUnavailable)
                        {
                            SetStatus(SoulseekAccountStatus.SecretUnavailable);
                            throw new SoulseekTransferException(SoulseekProblem.ConnectionLost);
                        }

                        _reference = null;
                        SetStatus(SoulseekAccountStatus.SignedOut);
                        break;
                    }

                    _shares.UserName = _preferences.Name!;
                    var result = await LoginAsync(_preferences.Name!, password, MayShare, token).ConfigureAwait(false);
                    if (LoginSucceeded(result) && _wire is { } wire)
                    {
                        ResetReconnect();
                        await SyncSharingAsync(token).ConfigureAwait(false);
                        ArmIdle();
                        return wire;
                    }
                    if (result == SoulseekLoginResult.WrongPassword)
                    {
                        await SaveAsync(_preferences, null, token).ConfigureAwait(false);
                        _secrets.Remove(reference);
                        SetStatus(SoulseekAccountStatus.SignedOut);
                        break;
                    }
                    if (!ScheduleReconnect())
                        break;
                    continue;
                }
            }
            finally
            {
                _gate.Release();
            }

            await Task.Delay(delay, _clock, token).ConfigureAwait(false);
        }

        if (SignedIn && _preferences.Enabled)
            SetStatus(SoulseekAccountStatus.ConnectionLost);
        throw new SoulseekTransferException(SoulseekProblem.ConnectionLost);
    }

    // Null when the server did not answer several times in a row: a request does not wait for it then, but one made later asks once more.
    private TimeSpan? ReconnectDelay()
    {
        lock (_reconnectLock)
        {
            if (_reconnect is not { } reconnect)
                return TimeSpan.Zero;
            var left = reconnect.Wait - _clock.GetElapsedTime(reconnect.Since);
            return left <= TimeSpan.Zero ? TimeSpan.Zero : _reconnectAttempts >= MaxReconnects ? null : left;
        }
    }

    private bool ScheduleReconnect()
    {
        lock (_reconnectLock)
        {
            if (_reconnect is null)
                return false;
            _reconnectAttempts = Math.Min(_reconnectAttempts + 1, MaxReconnects);
            _reconnect = (_clock.GetTimestamp(), TimeSpan.FromSeconds(Math.Min(60, 2 * (1 << _reconnectAttempts))));
            return _reconnectAttempts < MaxReconnects;
        }
    }

    private void ResetReconnect()
    {
        lock (_reconnectLock)
        {
            _reconnect = null;
            _reconnectAttempts = 0;
        }
    }

    private async Task<SoulseekLoginResult> LoginAsync(string name, string password, bool listen, CancellationToken token)
    {
        SetStatus(SoulseekAccountStatus.Connecting);
        var wire = Wire();
        _listening = false;
        _listenerUnavailable = false;
        _advertisedShares = null;
        _indexedRevision = -1;
        _phrases = NewPhrases();
        _shares.UpdatePhrases(null);
        using var timeout = new CancellationTokenSource(LoginTime, _clock);
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
        SoulseekLoginResult result;
        try
        {
            result = await SendAsync(OutboundOperation.SoulseekLogin,
                () => wire.LoginAsync(name, password, listen, combined.Token),
                LoginSucceeded, combined.Token).ConfigureAwait(false);
            if (LoginSucceeded(result))
            {
                _listenerUnavailable = result == SoulseekLoginResult.ConnectedWithoutListener;
                _listening = listen && !_listenerUnavailable;
                SetStatus(SoulseekAccountStatus.Connected);
                return result;
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            result = SoulseekLoginResult.Unreachable;
        }
        catch
        {
            Close();
            throw;
        }
        Close();
        return result;
    }

    private static bool LoginSucceeded(SoulseekLoginResult result) =>
        result is SoulseekLoginResult.Connected or SoulseekLoginResult.Created or SoulseekLoginResult.ConnectedWithoutListener;

    internal Task<T> SendAsync<T>(OutboundOperation operation, Func<Task<T>> send, Func<T, bool> success, CancellationToken token,
        bool wifiOnly = false) => _boundary.SendAsync(IntentOf(operation, wifiOnly), OutboundProvider.Soulseek, send,
            success, token, ownerCancellation: token);

    // The sign-in and the searches of the check of the albums go out under its consent, and the journal names it; so do the sign-in, the look
    // at the folder and the download of the automatic replacement.
    private static OutboundIntent IntentOf(OutboundOperation operation, bool wifiOnly) => OutboundIntent.CurrentAutomatic?.Intent switch
    {
        { Operation: OutboundOperation.AlbumQualityCheck } check when operation is OutboundOperation.SoulseekLogin or OutboundOperation.SoulseekSearch
            => check,
        { Operation: OutboundOperation.QualityReplacement } replacement when operation is OutboundOperation.SoulseekLogin
            or OutboundOperation.SoulseekSearch or OutboundOperation.SoulseekDownload => replacement,
        _ => new OutboundIntent(operation, wifiOnly),
    };

    /// <summary>
    /// The open connection, or <see langword="null"/>. It is only looked at: reading it neither connects nor puts off the close of an idle
    /// client.
    /// </summary>
    internal ISoulseekWire? OpenWire => CanUse && _wire is { Connected: true } wire ? wire : null;

    /// <summary>
    /// Sends something under a permission of its own over the open connection, without taking a lease of the client.
    /// </summary>
    internal Task<T> SendAsync<T>(OutboundIntent intent, Func<Task<T>> send, Func<T, bool> success, CancellationToken token) =>
        _boundary.SendAsync(intent, OutboundProvider.Soulseek, send, success, token, ownerCancellation: token);

    internal async Task WaitForPhrasesAsync(CancellationToken token)
    {
        try
        {
            await _phrases.Task.WaitAsync(TimeSpan.FromSeconds(5), _clock, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    internal bool PhrasesReceived => _phrases.Task.IsCompletedSuccessfully;

    internal IReadOnlyCollection<string> LatestPhrases => _phrases.Task.IsCompletedSuccessfully ? _phrases.Task.Result : [];

    private ISoulseekWire Wire()
    {
        if (_wire is { } wire)
            return wire;
        wire = _createWire();
        wire.Phrases += (_, phrases) =>
        {
            _shares.UpdatePhrases(phrases);
            var first = _phrases;
            if (!first.TrySetResult(phrases))
            {
                var latest = NewPhrases();
                latest.SetResult(phrases);
                _phrases = latest;
            }
        };
        wire.Disconnected += (_, _) =>
        {
            _shares.Stop();
            if (_status == SoulseekAccountStatus.Connected)
            {
                lock (_reconnectLock)
                {
                    _reconnectAttempts = 0;
                    _reconnect = (_clock.GetTimestamp(), TimeSpan.FromSeconds(2));
                }
                SetStatus(SoulseekAccountStatus.ConnectionLost);
                // The other phone may come for the file at any time: nothing else would ask for the connection.
                if (Offers)
                    Background(RefreshAsync(connectForShare: true));
            }
        };
        _wire = wire;
        return wire;
    }

    private static TaskCompletionSource<IReadOnlyCollection<string>> NewPhrases() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void OnConditionsChanged(object? sender, EventArgs args)
    {
        if (!MayShare)
            _shares.Stop();
        if (Offers && !SharingActive)
            Background(RefreshAsync(connectForShare: true));
        else if (_wire is not null)
            Background(RefreshAsync());
    }

    private void OnLibraryChanged(object? sender, LibraryChange args)
    {
        // A primary-file swap is a catalogue change even though the track remains active.
        if (!_preferences.Share || _dispose.IsCancellationRequested ||
            (!args.PrimaryFilesChanged && args.Kind is not (LibraryChangeKind.Added or LibraryChangeKind.Trashed or
                LibraryChangeKind.Restored or LibraryChangeKind.Deleted or LibraryChangeKind.Missing)))
            return;

        ReadSharesAgain();
    }

    private void ReadSharesAgain()
    {
        if (_dispose.IsCancellationRequested)
            return;
        Interlocked.Increment(ref _shareRevision);
        if (MayShare && _wire is { Connected: true })
            _shareRefresh.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
    }

    private async Task RefreshAsync(bool connectForShare = false)
    {
        await Ready.ConfigureAwait(false);
        if (connectForShare && MayShare)
        {
            using var use = Use(download: false);
            await ConnectAsync(_dispose.Token).ConfigureAwait(false);
        }

        await _gate.WaitAsync(_dispose.Token).ConfigureAwait(false);
        try
        {
            await SyncSharingAsync(_dispose.Token).ConfigureAwait(false);
            if (!_foreground && Volatile.Read(ref _operations) == 0)
                Close();
        }
        finally
        {
            _gate.Release();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task SyncSharingAsync(CancellationToken token)
    {
        if (_wire is not { Connected: true } wire)
            return;

        if (!MayShare)
        {
            _shares.Stop();
            if (_listening || _shareLogged)
            {
                _listening = false;
                await wire.SetSharingAsync(false, 0, 0, int.MaxValue, token).ConfigureAwait(false);
            }
            _shareLogged = false;
            _advertisedShares = null;
            return;
        }

        // Soulseek.NET starts its listener on connect. Defer reconnect while another operation uses this session.
        if (!_listening)
        {
            if (_listenerUnavailable || Volatile.Read(ref _operations) != 0 || _reference is not { } reference ||
                _secrets.Read(reference) is not { } password)
                return;

            Close();
            if (!LoginSucceeded(await LoginAsync(_preferences.Name!, password, listen: true, token).ConfigureAwait(false)) || !_listening)
                return;
        }

        var revision = Volatile.Read(ref _shareRevision);
        if (revision != _indexedRevision)
        {
            var changes = _shares.Changes;
            var files = await _shares.ReadAsync(token).ConfigureAwait(false);
            if (!MayShare || revision != Volatile.Read(ref _shareRevision))
                return;
            _shares.UpdateIndex(files, changes);
            _indexedRevision = revision;
        }
        _shares.SetSlots(_preferences.Slots);
        var counts = _shares.Counts();
        var speed = _preferences.Speed == 0 ? int.MaxValue : _preferences.Speed;
        var advertised = (counts.Directories, counts.Files, speed);
        if (_advertisedShares == advertised)
        {
            _shares.Start(wire);
            return;
        }

        async Task<bool> SendCounts()
        {
            await wire.SetSharingAsync(true, counts.Directories, counts.Files, speed, token).ConfigureAwait(false);
            _advertisedShares = advertised;
            if (MayShare)
                _shares.Start(wire);
            return true;
        }

        if (!_shareLogged)
            _shareLogged = await SendAsync(OutboundOperation.SoulseekShare, SendCounts, success => success, token, wifiOnly: true).ConfigureAwait(false);
        else
            await SendCounts().ConfigureAwait(false);
    }

    private void ArmIdle()
    {
        if (!_dispose.IsCancellationRequested)
            _idle.Change(IdleTime, Timeout.InfiniteTimeSpan);
    }

    private async Task CheckIdleAsync()
    {
        var retry = false;
        await _gate.WaitAsync(_dispose.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _operations) == 0 && _shares.UploadCount == 0 && !Offers)
                Close();
            else
            {
                ArmIdle();
                retry = Offers && Volatile.Read(ref _operations) == 0 && _wire is not { Connected: true };
            }
        }
        finally
        {
            _gate.Release();
        }

        // The server did not answer for several attempts in a row: one more round every time the client looks whether it is idle.
        if (retry)
        {
            ResetReconnect();
            Background(RefreshAsync(connectForShare: true));
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Close()
    {
        _shares.Stop();
        _listening = false;
        _shareLogged = false;
        SetStatus(SignedIn ? SoulseekAccountStatus.Idle : SoulseekAccountStatus.SignedOut);
        _wire?.Disconnect();
    }

    private void SetStatus(SoulseekAccountStatus status)
    {
        _status = status;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async void Background(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_dispose.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogInformation("Soulseek session update failed ({ErrorType}).", ex.GetType().Name);
        }
    }

    public void Dispose()
    {
        _network.Changed -= OnConditionsChanged;
        _storage.Changed -= OnConditionsChanged;
        _library.Changed -= OnLibraryChanged;
        _shares.TransferEnded -= ArmIdle;
        _shares.Outdated -= ReadSharesAgain;
        _dispose.Cancel();
        _idle.Dispose();
        _shareRefresh.Dispose();
        _shares.Stop();
        _wire?.Dispose();
    }

    private sealed class Lease(SoulseekSession owner, bool download) : IDisposable
    {
        public void Dispose() => owner.EndUse(download);
    }
}
