using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.InternetRadio;

/// <summary>
/// «Поток радиостанции» around the player (privacy delta: «Операция „Поток радиостанции“»). Opening a station takes the consent
/// «Интернет-радио» known now and allows the server of that station only. Each stream given to the player gets a ticket of its own
/// (<see cref="Ticket"/>), and the player asks it before every request of the stream and every redirect, so a request leaves only for the
/// chosen station, only while that stream is open, and only while the consent has the same number. A start of a station is one row of the
/// journal, «Поток радиостанции · &lt;хост&gt;»: its automatic reconnections are further attempts of the same row.
/// </summary>
public sealed class RadioStreamGuard : IRadioHost
{
    /// <summary>
    /// The key of the setting «Радио только по Wi-Fi» (off by default).
    /// </summary>
    public const string WifiOnlyKey = "radio.wifi-only";

    private readonly ExternalServices _services;
    private readonly OutboundJournal _journal;
    private readonly RadioStations? _stations;
    private readonly IAppSettings? _settings;
    private readonly ILogger<RadioStreamGuard> _logger;
    private readonly Lock _gate = new();
    private RadioStreamTicket? _session;

    // The start the last stream belonged to: an automatic reconnection of the same station continues it.
    private (string Key, OutboundIntent Intent)? _start;

    /// <summary>
    /// Creates the guard.
    /// </summary>
    /// <param name="services">
    /// The consent and the allowed addresses.
    /// </param>
    /// <param name="journal">
    /// The journal «Что приложение отправляло».
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="stations">
    /// The recent stations and the station of the player.
    /// </param>
    /// <param name="settings">
    /// The settings of the app.
    /// </param>
    public RadioStreamGuard(ExternalServices services, OutboundJournal journal, ILogger<RadioStreamGuard> logger, RadioStations? stations = null,
        IAppSettings? settings = null)
    {
        _services = services;
        _journal = journal;
        _logger = logger;
        _stations = stations;
        _settings = settings;
    }

    /// <inheritdoc />
    public bool WifiOnly => _settings?.Get(WifiOnlyKey) == "on";

    /// <summary>
    /// The stream that is open now, for the player to bind its source to; <see langword="null"/> when no station is open.
    /// </summary>
    public RadioStreamTicket? Ticket
    {
        get
        {
            lock (_gate)
                return _session;
        }
    }

    /// <summary>
    /// Called after the row of a request is committed and before the request is checked again (tests hold the request here).
    /// </summary>
    internal Action? JournalWritten { get; set; }

    /// <inheritdoc />
    public bool Open(RadioStation station, bool reconnect)
    {
        Close();
        if (!Uri.TryCreate(station.StreamUrl, UriKind.Absolute, out var uri) || RadioLinks.ParseAddress(station.StreamUrl) is null)
            return false;

        OutboundIntent? intent;
        lock (_gate)
            intent = reconnect && _start is { } start && start.Key == station.Key && !start.Intent.OwnerCancellation.IsCancellationRequested
                ? start.Intent
                : null;
        intent ??= _services.InternetRadio.Start(OutboundOperation.RadioStream)?.ForStream(uri.IdnHost);
        if (intent is null)
            return false;

        var session = new RadioStreamTicket(this, intent, _services.RadioAddresses.AllowStream(station.StreamUrl));
        lock (_gate)
        {
            _session = session;
            _start = (station.Key, intent);
        }

        return true;
    }

    /// <inheritdoc />
    public void Close()
    {
        RadioStreamTicket? closed;
        lock (_gate)
        {
            closed = _session;
            _session = null;
        }

        closed?.Allowance.Dispose();
    }

    /// <summary>
    /// Tells whether a request of the open stream may leave, and completes its row at once (the player itself uses <see cref="Ticket"/>).
    /// </summary>
    /// <param name="url">
    /// The address of the request.
    /// </param>
    /// <param name="redirect">
    /// Whether the address came from a redirect.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the request may leave.
    /// </returns>
    public bool Allows(string url, bool redirect)
    {
        if (Ticket is not { } ticket)
            return false;
        if (redirect)
            return ticket.Allows(url, redirect: true);
        var attempt = ticket.Begin(url);
        if (attempt < 0)
            return false;
        ticket.Opened(attempt, ok: true);
        return true;
    }

    /// <inheritdoc />
    public void Played(RadioStation station) => Fire(_stations?.PlayedAsync(station));

    /// <inheritdoc />
    public void Ended()
    {
        lock (_gate)
            _start = null;
        Fire(_stations?.EndSessionAsync());
    }

    // Whether the ticket is the stream that is open now and its consent is the stored one.
    internal bool IsLive(RadioStreamTicket ticket)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_session, ticket))
                return false;
        }

        return !ticket.Intent.OwnerCancellation.IsCancellationRequested && _services.InternetRadio.IsCurrent(ticket.Intent);
    }

    internal bool IsStream(Uri uri, bool redirect) => _services.RadioAddresses.IsStream(uri, redirect);

    internal void Refused() => _logger.LogWarning("{Code}: a request of a station stream was refused.", "OUT-001");

    // The row is committed before the request leaves, so a killed process still leaves it.
    internal string? Begin(OutboundIntent intent)
    {
        try
        {
            var id = _journal.BeginAsync(intent, OutboundProvider.RadioStation, blocked: false, CancellationToken.None).GetAwaiter().GetResult();
            JournalWritten?.Invoke();
            return id;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning("Could not write the outbound journal ({ErrorType}).", exception.GetType().Name);
            return null;
        }
    }

    internal void Complete(string id, bool ok, bool cancelled)
    {
        try
        {
            // A failed open leaves the attempt unsuccessful as it was begun; a reconnection that reaches the station completes the start.
            if (ok)
                _journal.SucceedAsync(id, completesRun: true).GetAwaiter().GetResult();
            else if (cancelled)
                _journal.CancelAsync(id).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning("Could not write the outbound journal ({ErrorType}).", exception.GetType().Name);
        }
    }

    private void Fire(Task? task) => task?.ContinueWith(
        t => _logger.LogWarning("Could not write the recent stations ({ErrorType}).", t.Exception?.InnerException?.GetType().Name),
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
}

/// <summary>
/// One stream of a station given to the player, from <see cref="RadioStreamGuard.Ticket"/>. Its requests are asked on the loader threads of
/// the player: the first request of the stream writes its attempt to the journal, is checked once more after the write, and its outcome
/// (the server answered with sound, failed, or the stream was closed meanwhile) completes the attempt.
/// </summary>
public sealed class RadioStreamTicket
{
    private readonly RadioStreamGuard _guard;
    private readonly Lock _gate = new();
    private readonly Dictionary<long, string> _pending = [];
    private long _next;
    private bool _recorded;

    internal RadioStreamTicket(RadioStreamGuard guard, OutboundIntent intent, IDisposable allowance)
    {
        _guard = guard;
        Intent = intent;
        Allowance = allowance;
    }

    internal OutboundIntent Intent { get; }

    internal IDisposable Allowance { get; }

    /// <summary>
    /// Asks before the first request of an opening of the stream (the playlist, a segment, the progressive stream).
    /// </summary>
    /// <param name="url">
    /// The address of the request.
    /// </param>
    /// <returns>
    /// A number to pass to <see cref="Opened"/> when the request may leave; a negative number when it may not.
    /// </returns>
    public long Begin(string url)
    {
        if (!Check(url, redirect: false))
            return -1;

        bool record;
        long attempt;
        lock (_gate)
        {
            attempt = ++_next;
            record = !_recorded && _pending.Count == 0;
        }

        if (!record)
            return attempt;

        var id = _guard.Begin(Intent);
        if (id is null)
            return -1;
        // The stream may have been closed or the consent withdrawn while the row was written: the request does not leave then.
        if (!_guard.IsLive(this))
        {
            _guard.Complete(id, ok: false, cancelled: true);
            _guard.Refused();
            return -1;
        }

        lock (_gate)
            _pending[attempt] = id;
        return attempt;
    }

    /// <summary>
    /// Asks before a redirected request, or a request that is not the first of its opening.
    /// </summary>
    /// <param name="url">
    /// The address of the request.
    /// </param>
    /// <param name="redirect">
    /// Whether the address came from a redirect.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the request may leave.
    /// </returns>
    public bool Allows(string url, bool redirect) => Check(url, redirect);

    /// <summary>
    /// Takes the outcome of an opening that <see cref="Begin"/> allowed.
    /// </summary>
    /// <param name="attempt">
    /// The number <see cref="Begin"/> gave.
    /// </param>
    /// <param name="ok">
    /// Whether the server answered and the stream started to arrive.
    /// </param>
    public void Opened(long attempt, bool ok)
    {
        string? id;
        lock (_gate)
        {
            if (!_pending.Remove(attempt, out id))
                return;
            if (ok)
                _recorded = true;
        }

        _guard.Complete(id, ok, cancelled: !ok && !_guard.IsLive(this));
    }

    private bool Check(string url, bool redirect)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (_guard.IsStream(uri, redirect) && _guard.IsLive(this))
            return true;
        _guard.Refused();
        return false;
    }
}
