using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Sources.Telegram;

/// <summary>
/// The step of the sign-in the settings screen shows.
/// </summary>
public enum TelegramLoginStep
{
    /// <summary>
    /// <c>api_id</c> and <c>api_hash</c>.
    /// </summary>
    AppData,

    /// <summary>
    /// The phone number.
    /// </summary>
    Phone,

    /// <summary>
    /// The code Telegram sent.
    /// </summary>
    Code,

    /// <summary>
    /// The cloud password of the two-step verification.
    /// </summary>
    Password,

    /// <summary>
    /// Signed in.
    /// </summary>
    Ready,
}

/// <summary>
/// The state of the account.
/// </summary>
public enum TelegramStatus
{
    /// <summary>
    /// «Не выполнен вход».
    /// </summary>
    SignedOut,

    /// <summary>
    /// «Сессия завершена»: another client ended the session; «Войти снова».
    /// </summary>
    SessionEnded,

    /// <summary>
    /// «Вход выполнен».
    /// </summary>
    Ready,
}

/// <summary>
/// The outcome of a step of the sign-in.
/// </summary>
public enum TelegramLoginResult
{
    /// <summary>
    /// The next step is open.
    /// </summary>
    Next,

    /// <summary>
    /// Signed in.
    /// </summary>
    Done,

    /// <summary>
    /// The fields of the app are not filled in the expected form.
    /// </summary>
    AppDataInvalid,

    /// <summary>
    /// «Telegram не принял данные приложения. Проверьте api_id и api_hash».
    /// </summary>
    AppDataRejected,

    /// <summary>
    /// «Неверный номер телефона».
    /// </summary>
    PhoneInvalid,

    /// <summary>
    /// «Неверный код. Проверьте сообщение от Telegram».
    /// </summary>
    CodeInvalid,

    /// <summary>
    /// «Код устарел».
    /// </summary>
    CodeExpired,

    /// <summary>
    /// «Неверный пароль. Подсказка: …».
    /// </summary>
    PasswordInvalid,

    /// <summary>
    /// «Telegram просит подождать N мин перед следующей попыткой».
    /// </summary>
    FloodWait,

    /// <summary>
    /// «Telegram недоступен из текущей сети. Попробуйте позже».
    /// </summary>
    Unreachable,
}

/// <summary>
/// How «Выйти» ended.
/// </summary>
public enum TelegramSignOut
{
    /// <summary>
    /// Telegram ended the session and the phone forgot it.
    /// </summary>
    Ended,

    /// <summary>
    /// Without a network only the phone forgot the session: «Сессия удалена с телефона…».
    /// </summary>
    LocalOnly,
}

/// <summary>
/// The Telegram account of the owner: the sign-in, the session in the secret store, the saved FLOOD_WAIT term, the rate limit and the
/// connection that is open only while a sign-in, a search, a feed refresh or a download needs it.
/// </summary>
public sealed class TelegramSession : IDisposable
{
    /// <summary>
    /// The source name in references and jobs.
    /// </summary>
    public const string Source = SourceIds.Telegram;

    internal static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan SessionSaveDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The outbound operations of Telegram; any other operation is refused before it is sent.
    /// </summary>
    internal static readonly IReadOnlySet<OutboundOperation> Operations = new HashSet<OutboundOperation>
    {
        OutboundOperation.TelegramLogin, OutboundOperation.TelegramSession, OutboundOperation.TelegramDialogs,
        OutboundOperation.TelegramFeed, OutboundOperation.TelegramSearch, OutboundOperation.TelegramDownload,
    };

    private readonly LibraryDbWriter _writer;
    private readonly ISecretStore _secrets;
    private readonly OutboundBoundary _boundary;
    private readonly ExternalServices _services;
    private readonly TimeProvider _clock;
    private readonly ILogger<TelegramSession> _logger;
    private readonly Func<TelegramAppData, byte[]?, ITelegramWire> _createWire;
    private readonly TelegramRateLimiter _limiter;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ITimer _idle;
    private readonly ITimer _save;
    private readonly ITimer _waitEnd;
    private readonly ITimer _loginIdle;
    private readonly CancellationTokenSource _dispose = new();
    private readonly Lock _ops = new();
    private volatile TelegramPreferences _preferences = new();
    private volatile TelegramSecret? _secret;
    private string? _reference;
    private volatile Connection? _connection;
    private ITelegramWire? _loginWire;
    private byte[]? _loginSession;
    private byte[]? _pendingSession;
    private OutboundIntent? _loginIntent;
    private string? _phone;
    private volatile TelegramStatus _status;
    private volatile TelegramLoginStep _step;
    private string? _hint;
    private long _retryAfter;
    private long _loginTouched;
    private int _operations;
    private int _generation;
    private bool _abandoned;

    internal TelegramSession(LibraryDbWriter writer, ISecretStore secrets, OutboundBoundary boundary, ExternalServices services, TimeProvider clock,
        ILogger<TelegramSession> logger, Func<TelegramAppData, byte[]?, ITelegramWire> createWire, TelegramRateLimiter? limiter = null)
    {
        _writer = writer;
        _secrets = secrets;
        _boundary = boundary;
        _services = services;
        _clock = clock;
        _logger = logger;
        _createWire = createWire;
        _limiter = limiter ?? new TelegramRateLimiter(clock);
        _idle = clock.CreateTimer(_ => Background(CloseIfIdleAsync()), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _save = clock.CreateTimer(_ => Background(SaveSessionAsync()), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _waitEnd = clock.CreateTimer(_ => WaitEnded(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _loginIdle = clock.CreateTimer(_ => Background(CloseLoginIfIdleAsync()), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        services.OperationToggled += OnOperationToggled;
        Ready = LoadAsync();
    }

    /// <summary>
    /// Completes when the saved state is read.
    /// </summary>
    public Task Ready { get; }

    /// <summary>
    /// The choices of the owner.
    /// </summary>
    public TelegramPreferences Preferences => _preferences;

    /// <summary>
    /// The state of the account.
    /// </summary>
    public TelegramStatus Status => _status;

    /// <summary>
    /// The step of the sign-in.
    /// </summary>
    public TelegramLoginStep Step => _step;

    /// <summary>
    /// Whether the account is signed in.
    /// </summary>
    public bool SignedIn => _status == TelegramStatus.Ready;

    /// <summary>
    /// The hint of the cloud password from Telegram.
    /// </summary>
    public string? PasswordHint => _hint;

    /// <summary>
    /// Whether the connection to Telegram is open now.
    /// </summary>
    public bool Connected => _connection is not null;

    /// <summary>
    /// Whether «Telegram: лента» is allowed in «Приватность → Внешние сервисы».
    /// </summary>
    public bool FeedAllowed => _services.IsOperationEnabled(OutboundOperation.TelegramFeed);

    /// <summary>
    /// The end of the FLOOD_WAIT term, or <see langword="null"/> when there is none.
    /// </summary>
    public DateTimeOffset? RetryAfter
    {
        get
        {
            var until = Interlocked.Read(ref _retryAfter);
            return until > _clock.GetUtcNow().ToUnixTimeMilliseconds() ? DateTimeOffset.FromUnixTimeMilliseconds(until) : null;
        }
    }

    /// <summary>
    /// What is left of the FLOOD_WAIT term.
    /// </summary>
    public TimeSpan? WaitLeft => RetryAfter is { } until ? until - _clock.GetUtcNow() : null;

    /// <summary>
    /// The time of the session: the terms of waits and the countdown on the screen.
    /// </summary>
    public TimeProvider Clock => _clock;

    /// <summary>
    /// Raised (on any thread) when the state, the step, the term of a wait or a preference changes.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Raised (on any thread) when the account signs in, signs out or its session ends, and when a FLOOD_WAIT term ends: the downloads
    /// of Telegram are reconciled with it.
    /// </summary>
    public event EventHandler? AccountChanged;

    private async Task LoadAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        var row = await _writer.Database.ReadAsync(c => c.Query(
            "SELECT settings_json, secret_ref, retry_after_utc FROM source_account WHERE source=@source",
            r => (Settings: r.GetString(0), Reference: r.IsDBNull(1) ? null : r.GetString(1), Retry: r.IsDBNull(2) ? 0L : r.GetInt64(2)),
            ("@source", Source)).SingleOrDefault()).ConfigureAwait(false);
        if (row.Settings is not null)
        {
            try
            {
                _preferences = JsonSerializer.Deserialize(row.Settings, TelegramJson.Default.TelegramPreferences) ?? new();
            }
            catch (JsonException)
            {
                _logger.LogWarning("Telegram account settings could not be read.");
            }
        }

        _reference = row.Reference;
        _secret = ReadSecret(row.Reference);
        Interlocked.Exchange(ref _retryAfter, row.Retry);
        ArmWaitEnd();
        _status = _secret?.Session is not null ? TelegramStatus.Ready : TelegramStatus.SignedOut;
        _step = _secret is null ? TelegramLoginStep.AppData : _secret.Session is null ? TelegramLoginStep.Phone : TelegramLoginStep.Ready;
        Raise();
    }

    private TelegramSecret? ReadSecret(string? reference)
    {
        if (reference is null || _secrets.Read(reference) is not { } json)
            return null;
        try
        {
            return JsonSerializer.Deserialize(json, TelegramJson.Default.TelegramSecret);
        }
        catch (JsonException)
        {
            _logger.LogWarning("The Telegram secret could not be read.");
            return null;
        }
    }

    /// <summary>
    /// «Продолжить» after <c>api_id</c> and <c>api_hash</c>: they go to the secret store, and the sign-in asks for the phone number.
    /// </summary>
    /// <param name="apiId">
    /// The <c>api_id</c>.
    /// </param>
    /// <param name="apiHash">
    /// The <c>api_hash</c>.
    /// </param>
    /// <param name="token">
    /// Cancels the step.
    /// </param>
    /// <returns>
    /// <see cref="TelegramLoginResult.Next"/>, or <see cref="TelegramLoginResult.AppDataInvalid"/> for values of a wrong form.
    /// </returns>
    public async Task<TelegramLoginResult> SubmitAppDataAsync(string apiId, string apiHash, CancellationToken token = default)
    {
        if (ParseAppData(apiId, apiHash) is not { } app)
            return TelegramLoginResult.AppDataInvalid;
        await Ready.WaitAsync(token).ConfigureAwait(false);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CloseLogin();
            await StoreSecretAsync(new TelegramSecret(app.ApiId, app.ApiHash), token).ConfigureAwait(false);
            _step = TelegramLoginStep.Phone;
        }
        finally
        {
            _gate.Release();
        }
        Raise();
        return TelegramLoginResult.Next;
    }

    /// <summary>
    /// Whether the fields of the app have the form Telegram gives: a positive number and 32 hexadecimal digits.
    /// </summary>
    /// <param name="apiId">
    /// The <c>api_id</c>.
    /// </param>
    /// <param name="apiHash">
    /// The <c>api_hash</c>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when «Продолжить» may be pressed.
    /// </returns>
    public static bool IsAppDataComplete(string? apiId, string? apiHash) => ParseAppData(apiId, apiHash) is not null;

    private static TelegramAppData? ParseAppData(string? apiId, string? apiHash)
    {
        var hash = apiHash?.Trim() ?? "";
        return int.TryParse(apiId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 &&
            hash.Length == 32 && hash.All(char.IsAsciiHexDigit) ? new TelegramAppData(id, hash.ToLowerInvariant()) : null;
    }

    /// <summary>
    /// «Изменить данные приложения»: back to <c>api_id</c> and <c>api_hash</c>.
    /// </summary>
    public void ChangeAppData()
    {
        if (_status == TelegramStatus.Ready)
            return;
        CloseLogin();
        _step = TelegramLoginStep.AppData;
        Raise();
    }

    /// <summary>
    /// «Изменить номер»: the sign-in starts again from the phone number.
    /// </summary>
    public void RestartLogin()
    {
        if (_status == TelegramStatus.Ready)
            return;
        // «Войти снова» after a session another client ended.
        _status = TelegramStatus.SignedOut;
        CloseLogin();
        _step = _secret is null ? TelegramLoginStep.AppData : TelegramLoginStep.Phone;
        Raise();
    }

    /// <summary>
    /// Sends the code to the phone number. The number stays in memory only until the sign-in ends.
    /// </summary>
    /// <param name="phone">
    /// The phone number.
    /// </param>
    /// <param name="token">
    /// Cancels the step.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    public async Task<TelegramLoginResult> SubmitPhoneAsync(string phone, CancellationToken token = default)
    {
        var digits = new string(phone.Where(c => char.IsAsciiDigit(c)).ToArray());
        if (digits.Length < 7)
            return TelegramLoginResult.PhoneInvalid;
        return await LoginStepAsync(async () =>
        {
            CloseLogin();
            if (_secret is not { } secret)
            {
                _step = TelegramLoginStep.AppData;
                return TelegramLoginResult.AppDataInvalid;
            }

            var wire = _createWire(new(secret.ApiId, secret.ApiHash), null);
            wire.Gate = LoginGateAsync;
            wire.SessionChanged += OnLoginSession;
            wire.LateFailure += OnLoginLate;
            _loginWire = wire;
            _loginIntent = new OutboundIntent(OutboundOperation.TelegramLogin);
            var reply = await LoginCallAsync(() => wire.SendCodeAsync("+" + digits, token), token).ConfigureAwait(false);
            _phone = digits;
            return await AfterReplyAsync(reply, token).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    /// «Отправить код ещё раз»: a new code to the same number.
    /// </summary>
    /// <param name="token">
    /// Cancels the step.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    public Task<TelegramLoginResult> ResendCodeAsync(CancellationToken token = default) =>
        _phone is { } phone ? SubmitPhoneAsync(phone, token) : Task.FromResult(TelegramLoginResult.CodeExpired);

    /// <summary>
    /// Checks the code.
    /// </summary>
    /// <param name="code">
    /// The code from Telegram.
    /// </param>
    /// <param name="token">
    /// Cancels the step.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    public Task<TelegramLoginResult> SubmitCodeAsync(string code, CancellationToken token = default) => LoginStepAsync(async () =>
    {
        if (_step != TelegramLoginStep.Code || _loginWire is not { } wire)
            return TelegramLoginResult.CodeExpired;
        var reply = await LoginCallAsync(() => wire.SignInAsync(code.Trim(), token), token).ConfigureAwait(false);
        return await AfterReplyAsync(reply, token).ConfigureAwait(false);
    }, token);

    /// <summary>
    /// Checks the cloud password; it is not kept after the sign-in and leaves the phone only as the check value of the protocol.
    /// </summary>
    /// <param name="password">
    /// The cloud password.
    /// </param>
    /// <param name="token">
    /// Cancels the step.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    public Task<TelegramLoginResult> SubmitPasswordAsync(string password, CancellationToken token = default) => LoginStepAsync(async () =>
    {
        if (_step != TelegramLoginStep.Password || _loginWire is not { } wire)
            return TelegramLoginResult.CodeExpired;
        var reply = await LoginCallAsync(() => wire.CheckPasswordAsync(password, token), token).ConfigureAwait(false);
        return await AfterReplyAsync(reply, token).ConfigureAwait(false);
    }, token);

    private async Task<TelegramLoginResult> LoginStepAsync(Func<Task<TelegramLoginResult>> step, CancellationToken token)
    {
        await Ready.WaitAsync(token).ConfigureAwait(false);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        TelegramLoginResult result;
        try
        {
            if (WaitLeft is not null)
                return TelegramLoginResult.FloodWait;
            try
            {
                result = await step().ConfigureAwait(false);
            }
            catch (TelegramException e)
            {
                result = e.Problem switch
                {
                    TelegramProblem.AppDataRejected => TelegramLoginResult.AppDataRejected,
                    TelegramProblem.PhoneInvalid => TelegramLoginResult.PhoneInvalid,
                    TelegramProblem.CodeInvalid => TelegramLoginResult.CodeInvalid,
                    TelegramProblem.CodeExpired => TelegramLoginResult.CodeExpired,
                    TelegramProblem.PasswordInvalid => TelegramLoginResult.PasswordInvalid,
                    TelegramProblem.FloodWait => TelegramLoginResult.FloodWait,
                    _ => TelegramLoginResult.Unreachable,
                };
                if (e.Problem == TelegramProblem.FloodWait && e.Wait is { } wait)
                    await SetWaitAsync(wait).ConfigureAwait(false);
                if (e.PasswordHint is not null)
                    _hint = e.PasswordHint;
                if (result == TelegramLoginResult.AppDataRejected)
                {
                    CloseLogin();
                    _step = TelegramLoginStep.AppData;
                }
                else if (result is TelegramLoginResult.PhoneInvalid or TelegramLoginResult.Unreachable && _step == TelegramLoginStep.Phone)
                    CloseLogin();
                _logger.LogInformation("Telegram sign-in step ended with {Problem}.", e.Problem);
            }
            catch (OutboundServiceDisabledException)
            {
                result = TelegramLoginResult.Unreachable;
            }
        }
        finally
        {
            if (_loginWire is not null)
                ArmLoginIdle();
            _gate.Release();
        }
        Raise();
        return result;
    }

    // The sign-in: the rate limit and the FLOOD_WAIT term before every request, the account is not signed in yet.
    private async Task LoginGateAsync(CancellationToken token)
    {
        CheckFlood();
        await _limiter.WaitAsync(token).ConfigureAwait(false);
        CheckFlood();
    }

    private async Task<TelegramLoginReply> LoginCallAsync(Func<Task<TelegramLoginReply>> call, CancellationToken token)
    {
        var intent = _loginIntent ??= new OutboundIntent(OutboundOperation.TelegramLogin);
        // The run of the sign-in is complete, and so succeeded, once the account is signed in, also after a wrong code or password.
        return await _boundary.SendAsync(intent, OutboundProvider.Telegram, call, reply => true, token, ownerCancellation: token,
            completes: reply => reply.Next == TelegramLoginNext.Done).ConfigureAwait(false);
    }

    private void OnLoginLate(object? sender, TelegramException e)
    {
        if (e.Problem == TelegramProblem.FloodWait && e.Wait is { } wait)
            Background(SetWaitAsync(wait));
    }

    private void ArmLoginIdle()
    {
        Interlocked.Exchange(ref _loginTouched, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        if (!_dispose.IsCancellationRequested)
            _loginIdle.Change(IdleTime, Timeout.InfiniteTimeSpan);
    }

    // An unfinished sign-in left for five minutes: its connection closes and the sign-in goes back to the phone number.
    private async Task CloseLoginIfIdleAsync()
    {
        await _gate.WaitAsync(_dispose.Token).ConfigureAwait(false);
        try
        {
            if (_loginWire is null)
                return;
            var idle = _clock.GetUtcNow().ToUnixTimeMilliseconds() - Interlocked.Read(ref _loginTouched);
            if (idle < (long)IdleTime.TotalMilliseconds)
            {
                _loginIdle.Change(TimeSpan.FromMilliseconds((long)IdleTime.TotalMilliseconds - idle), Timeout.InfiniteTimeSpan);
                return;
            }
            CloseLogin();
            if (_step is TelegramLoginStep.Code or TelegramLoginStep.Password)
                _step = TelegramLoginStep.Phone;
        }
        finally
        {
            _gate.Release();
        }
        Raise();
    }

    private async Task<TelegramLoginResult> AfterReplyAsync(TelegramLoginReply reply, CancellationToken token)
    {
        switch (reply.Next)
        {
            case TelegramLoginNext.Code:
                _step = TelegramLoginStep.Code;
                _hint = null;
                return TelegramLoginResult.Next;
            case TelegramLoginNext.Password:
                _step = TelegramLoginStep.Password;
                _hint = reply.PasswordHint;
                return TelegramLoginResult.Next;
            default:
                await CompleteLoginAsync(reply.Account, token).ConfigureAwait(false);
                return TelegramLoginResult.Done;
        }
    }

    private async Task CompleteLoginAsync(TelegramAccount? account, CancellationToken token)
    {
        var wire = _loginWire!;
        wire.SessionChanged -= OnLoginSession;
        wire.LateFailure -= OnLoginLate;
        _loginIdle.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var session = Convert.ToBase64String(_loginSession ?? []);
        await StoreSecretAsync(_secret! with { Session = session }, token).ConfigureAwait(false);
        await SavePreferencesAsync(_preferences with { AccountName = account?.Name, Premium = account?.Premium == true }, token).ConfigureAwait(false);
        _loginWire = null;
        _loginSession = null;
        _loginIntent = null;
        _phone = null;
        _hint = null;
        Connection? old;
        lock (_ops)
        {
            // A new sign-in is a new generation: a late error of the connection before it does not touch this session.
            _generation++;
            old = _connection;
            _connection = Open(wire, _generation);
            _status = TelegramStatus.Ready;
        }
        if (old is not null)
            Close(old, save: false);
        _step = TelegramLoginStep.Ready;
        ArmIdle();
        AccountChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnLoginSession(object? sender, byte[] session) => _loginSession = session;

    private void CloseLogin()
    {
        var wire = _loginWire;
        _loginWire = null;
        _loginSession = null;
        _loginIntent = null;
        _hint = null;
        if (wire is not null)
        {
            wire.SessionChanged -= OnLoginSession;
            wire.LateFailure -= OnLoginLate;
            wire.Dispose();
        }
    }

    /// <summary>
    /// «Выйти» after the confirmation: the session ends in Telegram and the phone forgets it; without a network only the phone forgets it.
    /// Admission closes first: no request of the account starts after the press, the requests in flight stop, and the session leaves the
    /// secret store before the request that ends it in Telegram.
    /// </summary>
    /// <param name="token">
    /// Cancels the remote part.
    /// </param>
    /// <returns>
    /// Whether Telegram ended the session too.
    /// </returns>
    public async Task<TelegramSignOut> SignOutAsync(CancellationToken token = default)
    {
        await Ready.WaitAsync(token).ConfigureAwait(false);
        var secret = _secret;
        var (closed, connection, generation) = CloseAdmission(null, TelegramStatus.SignedOut, keep: true);
        var outcome = TelegramSignOut.LocalOnly;
        try
        {
            await ForgetSessionAsync(TelegramStatus.SignedOut, closed ? generation : null).ConfigureAwait(false);
            if (closed && secret is { Session: { } session } && WaitLeft is null)
            {
                var wire = connection?.Wire ?? _createWire(new(secret.ApiId, secret.ApiHash), Convert.FromBase64String(session));
                wire.Gate = LoginGateAsync;
                try
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10), _clock);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, token);
                    await _boundary.SendAsync(new OutboundIntent(OutboundOperation.TelegramLogin), OutboundProvider.Telegram, async () =>
                    {
                        await wire.LogOutAsync(linked.Token).ConfigureAwait(false);
                        return true;
                    }, _ => true, linked.Token, ownerCancellation: token).ConfigureAwait(false);
                    outcome = TelegramSignOut.Ended;
                }
                catch (Exception ex) when (ex is TelegramException or OperationCanceledException or OutboundServiceDisabledException && !token.IsCancellationRequested)
                {
                    _logger.LogInformation("Telegram did not end the session ({ErrorType}); the phone forgets it.", ex.GetType().Name);
                }
                finally
                {
                    wire.Dispose();
                }
            }
        }
        finally
        {
            Raise();
            AccountChanged?.Invoke(this, EventArgs.Empty);
        }
        return outcome;
    }

    // Closes the admission of the current generation (or of the given one): from now on the gate of its connection refuses every request
    // and the requests in flight stop. Synchronous, so nothing can start between the event and the close.
    private (bool Closed, Connection? Connection, int Generation) CloseAdmission(int? generation, TelegramStatus status, bool keep = false)
    {
        Connection? old;
        lock (_ops)
        {
            if (_status != TelegramStatus.Ready || generation is { } expected && expected != _generation)
            {
                if (generation is null)
                    _status = status;
                return (false, null, _generation);
            }
            _generation++;
            generation = _generation;
            _status = status;
            old = _connection;
            _connection = null;
        }
        _save.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _pendingSession = null;
        if (old is not null)
        {
            if (keep)
                Detach(old);
            else
                Close(old, save: false);
        }
        return (true, keep ? old : null, generation.Value);
    }

    // The session leaves the secret store; a newer sign-in (another generation) is left as it is.
    private async Task ForgetSessionAsync(TelegramStatus status, int? generation)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation is { } expected && expected != Volatile.Read(ref _generation) || _status == TelegramStatus.Ready)
                return;
            _save.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _pendingSession = null;
            if (_secret is { } secret)
                await StoreSecretAsync(secret with { Session = null }, CancellationToken.None).ConfigureAwait(false);
            await SavePreferencesAsync(_preferences with { AccountName = null, Premium = false }, CancellationToken.None).ConfigureAwait(false);
            _status = status;
            _step = _secret is null ? TelegramLoginStep.AppData : TelegramLoginStep.Phone;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Selects or deselects a channel for the feed and the search.
    /// </summary>
    /// <param name="channel">
    /// The channel.
    /// </param>
    /// <param name="selected">
    /// Whether it is selected.
    /// </param>
    /// <returns>
    /// A task that completes when the choice is saved.
    /// </returns>
    public Task SelectAsync(TelegramChannel channel, bool selected) => ChangeAsync(p =>
    {
        var others = p.Channels.Where(c => c.Id != channel.Id).ToList();
        if (selected)
            others.Add(channel);
        return p with { Channels = others };
    });

    /// <summary>
    /// «Глобальный поиск Telegram».
    /// </summary>
    /// <param name="enabled">
    /// Whether it is on.
    /// </param>
    /// <returns>
    /// A task that completes when the choice is saved.
    /// </returns>
    public Task SetGlobalSearchAsync(bool enabled) => ChangeAsync(p => p with { GlobalSearch = enabled });

    /// <summary>
    /// «Обновлять ленту каналов в фоне».
    /// </summary>
    /// <param name="enabled">
    /// Whether it is on.
    /// </param>
    /// <returns>
    /// A task that completes when the choice is saved.
    /// </returns>
    public Task SetBackgroundRefreshAsync(bool enabled) => ChangeAsync(p => p with { BackgroundRefresh = enabled });

    // Records the start of a background refresh unless another run started less than an interval ago.
    internal async Task<bool> ClaimBackgroundRefreshAsync(DateTimeOffset now, TimeSpan interval)
    {
        await Ready.ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_preferences.LastBackgroundRefresh is { } last && now - DateTimeOffset.FromUnixTimeMilliseconds(last) < interval)
                return false;
            await SavePreferencesAsync(_preferences with { LastBackgroundRefresh = now.ToUnixTimeMilliseconds() }, CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        Raise();
        return true;
    }

    /// <summary>
    /// Raised (on any thread) when the saved feed of a channel changed, by any refresh: the ID of the channel.
    /// </summary>
    public event EventHandler<long>? FeedChanged;

    internal void RaiseFeedChanged(long channelId) => FeedChanged?.Invoke(this, channelId);

    private async Task ChangeAsync(Func<TelegramPreferences, TelegramPreferences> change)
    {
        await Ready.ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var next = change(_preferences);
            if (next.Equals(_preferences))
                return;
            await SavePreferencesAsync(next, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        Raise();
    }

    private async Task SavePreferencesAsync(TelegramPreferences preferences, CancellationToken token)
    {
        var json = JsonSerializer.Serialize(preferences, TelegramJson.Default.TelegramPreferences);
        await _writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO source_account(source,settings_json) VALUES (@source,@settings)
            ON CONFLICT(source) DO UPDATE SET settings_json=excluded.settings_json
            """, ("@source", Source), ("@settings", json)), token).ConfigureAwait(false);
        _preferences = preferences;
    }

    private async Task StoreSecretAsync(TelegramSecret secret, CancellationToken token)
    {
        var old = _reference;
        var saved = _secrets.Save(JsonSerializer.Serialize(secret, TelegramJson.Default.TelegramSecret));
        try
        {
            await _writer.ExecuteAsync(c => c.Execute("""
                INSERT INTO source_account(source,secret_ref) VALUES (@source,@ref)
                ON CONFLICT(source) DO UPDATE SET secret_ref=excluded.secret_ref
                """, ("@source", Source), ("@ref", saved)), token).ConfigureAwait(false);
        }
        catch
        {
            _secrets.Remove(saved);
            throw;
        }
        _reference = saved;
        _secret = secret;
        if (old is not null && old != saved)
            _secrets.Remove(old);
    }

    /// <summary>
    /// Runs one call of an operation of the list: refuses it during a FLOOD_WAIT term or without a session (nothing is sent), opens the
    /// saved session when the connection is closed, writes the attempt to the journal without its content and reacts to the end of the
    /// session and to a new FLOOD_WAIT. Every request of the call passes the gate of the connection: the rate limit and the checks right
    /// before it is sent.
    /// </summary>
    internal async Task<T> RunAsync<T>(OutboundOperation operation, Func<ITelegramWire, CancellationToken, Task<T>> call, CancellationToken token,
        OutboundIntent? intent = null)
    {
        if (!Operations.Contains(operation) || intent is not null && intent.Operation != operation)
        {
            _logger.LogError("{Code}: the Telegram operation {Operation} is not in the list of outbound operations.", "OUT-TG", operation);
            throw new TelegramException(TelegramProblem.NotAllowed, operation.ToString());
        }
        if (!_services.IsOperationEnabled(operation))
            throw new TelegramException(TelegramProblem.NotAllowed, "operation_disabled");

        await Ready.WaitAsync(token).ConfigureAwait(false);
        CheckStatus();
        CheckFlood();
        Connection? connection;
        lock (_ops)
        {
            // Taking the connection and counting the operation are one step: the idle close never takes a connection in use.
            _operations++;
            connection = _connection;
        }
        var abandoned = false;
        try
        {
            connection ??= await ConnectAsync(token).ConfigureAwait(false);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, connection.Stop);
            try
            {
                return await _boundary.SendAsync(intent ?? new OutboundIntent(operation), OutboundProvider.Telegram,
                    () => call(connection.Wire, linked.Token), _ => true, linked.Token, ownerCancellation: token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The caller stopped waiting while a request may still run: its late error comes through the wire, and the connection
                // closes once nothing else uses it.
                abandoned = true;
                throw;
            }
            catch (OperationCanceledException) when (connection.Stop.IsCancellationRequested)
            {
                throw Refusal();
            }
            catch (TelegramException e) when (e.Problem == TelegramProblem.Unreachable && connection.Stop.IsCancellationRequested)
            {
                throw Refusal();
            }
            catch (TelegramException e)
            {
                await ReactAsync(e, connection.Generation).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            Leave(abandoned);
        }
    }

    private void Leave(bool abandoned)
    {
        Connection? close = null;
        lock (_ops)
        {
            _abandoned |= abandoned;
            if (--_operations == 0)
            {
                if (_abandoned)
                {
                    close = _connection;
                    _connection = null;
                    _abandoned = false;
                }
                else
                    ArmIdle();
            }
        }
        if (close is not null)
        {
            Close(close, save: true);
            Raise();
        }
    }

    // Why a stopped connection refused: a wait, the end of the session or the sign-out, or only the close of the connection.
    private TelegramException Refusal() =>
        WaitLeft is { } left ? new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT", left)
        : _status == TelegramStatus.SessionEnded ? new TelegramException(TelegramProblem.SessionEnded)
        : _status != TelegramStatus.Ready ? new TelegramException(TelegramProblem.SignedOut)
        : new TelegramException(TelegramProblem.Unreachable, "CONNECTION_CLOSED");

    private void CheckStatus()
    {
        if (_status != TelegramStatus.Ready)
            throw new TelegramException(_status == TelegramStatus.SessionEnded ? TelegramProblem.SessionEnded : TelegramProblem.SignedOut);
    }

    private void CheckFlood()
    {
        if (WaitLeft is { } left)
            throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT", left);
    }

    // The gate of a connection: awaited by the wire right before each request it sends.
    private async Task RequestGateAsync(Connection connection, CancellationToken token)
    {
        CheckOpen(connection);
        await _limiter.WaitAsync(token).ConfigureAwait(false);
        CheckOpen(connection);
    }

    private void CheckOpen(Connection connection)
    {
        if (connection.Stop.IsCancellationRequested || connection.Generation != Volatile.Read(ref _generation))
            throw Refusal();
        CheckStatus();
        CheckFlood();
    }

    private async Task ReactAsync(TelegramException e, int generation)
    {
        if (e.Problem == TelegramProblem.FloodWait && e.Wait is { } wait)
            await SetWaitAsync(wait).ConfigureAwait(false);
        else if (e.Problem == TelegramProblem.SessionEnded)
            await EndSessionAsync(generation).ConfigureAwait(false);
    }

    private async Task<Connection> ConnectAsync(CancellationToken token)
    {
        TelegramException failure;
        var generation = -1;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_ops)
            {
                if (_connection is { } connected)
                    return connected;
                generation = _generation;
            }
            CheckStatus();
            CheckFlood();
            if (_secret is not { Session: { } session } secret)
                throw new TelegramException(TelegramProblem.SignedOut);
            var wire = _createWire(new(secret.ApiId, secret.ApiHash), Convert.FromBase64String(session));
            var connection = Open(wire, generation);
            try
            {
                var account = await _boundary.SendAsync(new OutboundIntent(OutboundOperation.TelegramSession), OutboundProvider.Telegram,
                    () => wire.ResumeAsync(token), _ => true, token, ownerCancellation: token).ConfigureAwait(false);
                if (account.Name != _preferences.AccountName || account.Premium != _preferences.Premium)
                    await SavePreferencesAsync(_preferences with { AccountName = account.Name, Premium = account.Premium }, token).ConfigureAwait(false);
                lock (_ops)
                {
                    // The admission closed while the session opened (the session ended, «Выйти»): the connection is not kept.
                    if (generation == _generation && _status == TelegramStatus.Ready)
                    {
                        _connection = connection;
                        return connection;
                    }
                }
                throw Refusal();
            }
            catch
            {
                Close(connection, save: false);
                throw;
            }
        }
        catch (TelegramException e) when (e.Problem is TelegramProblem.FloodWait or TelegramProblem.SessionEnded)
        {
            failure = e;
        }
        finally
        {
            _gate.Release();
        }

        // The reaction takes the gate itself (the end of a session forgets it under the gate).
        await ReactAsync(failure, generation).ConfigureAwait(false);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        throw failure;
    }

    private Connection Open(ITelegramWire wire, int generation)
    {
        var connection = new Connection(wire, generation);
        wire.Gate = stop => RequestGateAsync(connection, stop);
        connection.Late = (_, e) => Background(ReactAsync(e, connection.Generation));
        wire.SessionChanged += OnSession;
        wire.LateFailure += connection.Late;
        return connection;
    }

    // Stops the requests of the connection and unhooks its session, without closing the wire. Its late errors stay heard: a wait
    // that comes for a request left before the close still counts, and the end of a session counts only for its own generation.
    private void Detach(Connection connection)
    {
        connection.Wire.SessionChanged -= OnSession;
        connection.Cancel();
    }

    private void Close(Connection connection, bool save)
    {
        Detach(connection);
        if (save && _pendingSession is not null)
            Background(SaveSessionAsync());
        connection.Wire.Dispose();
    }

    private async Task EndSessionAsync(int generation)
    {
        var (closed, _, next) = CloseAdmission(generation, TelegramStatus.SessionEnded);
        if (!closed)
            return;
        _logger.LogInformation("The Telegram session was ended by another client.");
        Raise();
        await ForgetSessionAsync(TelegramStatus.SessionEnded, next).ConfigureAwait(false);
        Raise();
        AccountChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task SetWaitAsync(TimeSpan wait)
    {
        var until = (_clock.GetUtcNow() + wait).ToUnixTimeMilliseconds();
        if (!RaiseWait(until))
            return;
        _logger.LogInformation("Telegram asked to wait {Seconds} s.", (long)wait.TotalSeconds);
        // The connection closes when the pause starts: no request and no keep-alive of the library goes out until it ends.
        Connection? open;
        lock (_ops)
        {
            open = _connection;
            _connection = null;
        }
        if (open is not null)
            Close(open, save: true);
        // The saved term only grows, whatever order parallel waits are written in.
        var stored = await _writer.ExecuteAsync(c =>
        {
            c.Execute("""
                INSERT INTO source_account(source,retry_after_utc) VALUES (@source,@until)
                ON CONFLICT(source) DO UPDATE SET retry_after_utc=max(coalesce(retry_after_utc,0),excluded.retry_after_utc)
                """, ("@source", Source), ("@until", until));
            return c.Scalar<long>("SELECT retry_after_utc FROM source_account WHERE source=@source", ("@source", Source));
        }).ConfigureAwait(false);
        RaiseWait(stored);
        ArmWaitEnd();
        Raise();
        AccountChanged?.Invoke(this, EventArgs.Empty);
    }

    // Moves the end of the wait forward, never back.
    private bool RaiseWait(long until)
    {
        while (true)
        {
            var seen = Interlocked.Read(ref _retryAfter);
            if (until <= seen)
                return false;
            if (Interlocked.CompareExchange(ref _retryAfter, until, seen) == seen)
                return true;
        }
    }

    private void ArmWaitEnd()
    {
        if (_dispose.IsCancellationRequested)
            return;
        var left = WaitLeft;
        _waitEnd.Change(left is { } wait ? wait + TimeSpan.FromMilliseconds(50) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void WaitEnded()
    {
        if (WaitLeft is not null)
        {
            ArmWaitEnd();
            return;
        }
        Raise();
        AccountChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnSession(object? sender, byte[] session)
    {
        if (_connection is { } open && !ReferenceEquals(sender, open.Wire))
            return;
        _pendingSession = session;
        if (!_dispose.IsCancellationRequested)
            _save.Change(SessionSaveDelay, Timeout.InfiniteTimeSpan);
    }

    private async Task SaveSessionAsync()
    {
        await _gate.WaitAsync(_dispose.Token).ConfigureAwait(false);
        try
        {
            await FlushSessionAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task FlushSessionAsync()
    {
        if (Interlocked.Exchange(ref _pendingSession, null) is not { } session || _status != TelegramStatus.Ready || _secret is not { Session: not null } secret)
            return;
        await StoreSecretAsync(secret with { Session = Convert.ToBase64String(session) }, CancellationToken.None).ConfigureAwait(false);
    }

    private void ArmIdle()
    {
        if (!_dispose.IsCancellationRequested)
            _idle.Change(IdleTime, Timeout.InfiniteTimeSpan);
    }

    private async Task CloseIfIdleAsync()
    {
        await _gate.WaitAsync(_dispose.Token).ConfigureAwait(false);
        Connection? idle;
        try
        {
            lock (_ops)
            {
                // An operation that started meanwhile keeps the connection; its end arms the timer again.
                if (_operations != 0)
                    return;
                idle = _connection;
                _connection = null;
            }
            await FlushSessionAsync().ConfigureAwait(false);
            if (idle is not null)
                Close(idle, save: false);
        }
        finally
        {
            _gate.Release();
        }
        if (idle is not null)
            Raise();
    }

    private void OnOperationToggled(object? sender, EventArgs args) => Raise();

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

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
            _logger.LogInformation("Telegram session upkeep failed ({ErrorType}).", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Saves the latest session and closes the connection.
    /// </summary>
    public void Dispose()
    {
        _services.OperationToggled -= OnOperationToggled;
        if (_pendingSession is not null && _secret is { Session: not null })
        {
            try
            {
                FlushSessionAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogInformation("The Telegram session could not be saved on exit ({ErrorType}).", ex.GetType().Name);
            }
        }
        _dispose.Cancel();
        _idle.Dispose();
        _save.Dispose();
        _waitEnd.Dispose();
        _loginIdle.Dispose();
        CloseLogin();
        Connection? open;
        lock (_ops)
        {
            open = _connection;
            _connection = null;
        }
        if (open is not null)
            Close(open, save: false);
    }

    /// <summary>
    /// An open connection of one generation of the session; <see cref="Stop"/> ends the requests in flight when it closes.
    /// </summary>
    private sealed class Connection(ITelegramWire wire, int generation)
    {
        private readonly CancellationTokenSource _stop = new();

        internal ITelegramWire Wire { get; } = wire;

        internal int Generation { get; } = generation;

        internal CancellationToken Stop => _stop.Token;

        internal EventHandler<TelegramException>? Late { get; set; }

        internal void Cancel()
        {
            try
            {
                _stop.Cancel();
            }
            catch (AggregateException)
            {
            }
        }
    }
}
