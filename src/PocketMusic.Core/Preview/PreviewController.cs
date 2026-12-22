using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.Preview;

/// <summary>
/// Resolves the stream of a network copy.
/// </summary>
public interface IPreviewStreamResolver
{
    /// <summary>
    /// Resolves the address and the headers of a stream the player can open.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <param name="token">
    /// Cancels the resolution.
    /// </param>
    /// <returns>
    /// The stream.
    /// </returns>
    Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token);
}

/// <summary>
/// Resolves the streams of the copies of one source; the controller asks it before the default resolver.
/// </summary>
public interface ISourcePreviewResolver : IPreviewStreamResolver
{
    /// <summary>
    /// Tells whether the resolver serves the copy.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the copy is of its source.
    /// </returns>
    bool Handles(NormalizedCopy copy);
}

/// <summary>
/// Starts previews: shows that the stream is being resolved while the music goes on, plays it, resolves the address once more when it
/// expired, and reports a preview that cannot play. The queue is saved and restored by the playback service.
/// </summary>
/// <param name="playback">
/// The playback, for its notices.
/// </param>
/// <param name="preview">
/// The preview commands of the playback.
/// </param>
/// <param name="resolver">
/// The stream resolver.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="sources">
/// The resolvers of single sources (SoundCloud), asked first.
/// </param>
public sealed class PreviewController : IDisposable
{
    private readonly IPlaybackService _playback;
    private readonly IPreviewPlayback _preview;
    private readonly IPreviewStreamResolver _resolver;
    private readonly IReadOnlyList<ISourcePreviewResolver> _sources;
    private readonly ILogger<PreviewController> _logger;
    private readonly ExternalServices? _services;
    private readonly NetworkTracks.NetworkStartTimeline? _timeline;
    private readonly PlaybackChoices _choices;

    // A preview may be asked for on any thread, and ended on another one.
    private readonly Lock _gate = new();
    private Wait? _wait;
    private readonly Dictionary<string, NormalizedCopy> _copies = [];
    private readonly Dictionary<string, NormalizedCopy> _targets = [];
    private readonly Queue<string> _order = new();
    private int _session;
    private int _retriedSession = -1;
    private int? _renewingSession;

    // The preview whose stream is being found. The screen shows exactly this one, so both change together.
    private sealed record Wait(NormalizedCopy Copy, long Number, CancellationTokenSource Source);

    /// <summary>
    /// Creates the controller and listens to the notices of the playback.
    /// </summary>
    /// <param name="playback">
    /// The playback service.
    /// </param>
    /// <param name="preview">
    /// Plays a preview in place of the queue.
    /// </param>
    /// <param name="resolver">
    /// Finds the streams of the copies of YouTube.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="sources">
    /// Find the streams of the copies of other sources.
    /// </param>
    /// <param name="services">
    /// The switches of the services.
    /// </param>
    /// <param name="timeline">
    /// Measures the start of a preview, or <see langword="null"/>.
    /// </param>
    /// <param name="choices">
    /// The order of what the owner starts, shared with the player, or <see langword="null"/> when only previews are started.
    /// </param>
    public PreviewController(IPlaybackService playback, IPreviewPlayback preview, IPreviewStreamResolver resolver, ILogger<PreviewController> logger,
        IEnumerable<ISourcePreviewResolver>? sources = null, ExternalServices? services = null, NetworkTracks.NetworkStartTimeline? timeline = null,
        PlaybackChoices? choices = null)
    {
        _timeline = timeline;
        _playback = playback;
        _preview = preview;
        _resolver = resolver;
        _sources = sources?.ToList() ?? [];
        _logger = logger;
        _services = services;
        _playback.Message += OnMessage;
        _choices = choices ?? new PlaybackChoices();
        _choices.Taken += OnChoice;
        if (_services is not null)
            _services.Toggled += OnToggled;
    }

    /// <summary>
    /// The reference of the copy whose stream is being resolved, or <see langword="null"/>: the card shows the wait.
    /// </summary>
    public string? PendingRef => PendingCopy?.Ref;

    /// <summary>
    /// Gets the copy whose stream is being found, or <see langword="null"/>.
    /// </summary>
    public NormalizedCopy? PendingCopy => Volatile.Read(ref _wait)?.Copy;

    /// <summary>
    /// The copy that «Скачать» of the mini player downloads while a preview plays: the copy the card shows, even when the fragment is of
    /// another copy of the card; <see langword="null"/> without a preview.
    /// </summary>
    public NormalizedCopy? Current => Playing is { } playing ? _targets.GetValueOrDefault(playing.Ref, playing) : null;

    /// <summary>
    /// The copy whose fragment plays now, or <see langword="null"/>.
    /// </summary>
    public NormalizedCopy? Playing => _playback.State.Preview is { } preview && _copies.TryGetValue(preview.Ref, out var copy) ? copy : null;

    /// <summary>
    /// The source of the fragment when it is of another copy than the one the card shows (the mini player says «ПРЕВЬЮ · YouTube Music»),
    /// otherwise <see langword="null"/>.
    /// </summary>
    public string? OtherCopySource => Playing is { } playing && _targets.TryGetValue(playing.Ref, out var target) && target.Ref != playing.Ref
        ? playing.Raw.Source : null;

    /// <summary>
    /// Raised when <see cref="PendingRef"/> changes.
    /// </summary>
    public event Action? PendingChanged;

    /// <summary>
    /// Raised when a preview cannot play: the screen says «Фрагмент недоступен».
    /// </summary>
    public event Action? Unavailable;

    /// <summary>
    /// Raised when Bandcamp refuses a preview, with the public page the owner can open.
    /// </summary>
    public event Action<string?>? BandcampRestricted;

    /// <summary>
    /// Takes the place of a preview among what the owner starts, at the press, when its copy has to be found before <see cref="StartAsync(NormalizedCopy, NormalizedCopy?, CancellationToken, long?)" />.
    /// </summary>
    /// <returns>
    /// The number of the choice.
    /// </returns>
    public long Choose() => _choices.Take();

    /// <summary>
    /// Resolves the stream of a copy and starts the preview. The music that plays goes on until the stream is ready.
    /// </summary>
    /// <param name="copy">
    /// The copy that the card showed at the moment of the tap.
    /// </param>
    /// <param name="token">
    /// Cancels stream resolution before preview playback starts.
    /// </param>
    /// <returns>
    /// A task that completes when the preview was started or gave up.
    /// </returns>
    public Task StartAsync(NormalizedCopy copy, CancellationToken token = default) => StartAsync(copy, null, token);

    /// <summary>
    /// Resolves the stream of a copy of a card and starts the preview; «Скачать» of the mini player then acts on the copy the card shows.
    /// </summary>
    /// <param name="copy">
    /// The copy whose fragment plays: the copy of the card, or another copy of it with a fragment.
    /// </param>
    /// <param name="shown">
    /// The copy the card shows, or <see langword="null"/> when it is <paramref name="copy"/>.
    /// </param>
    /// <param name="token">
    /// Cancels stream resolution before preview playback starts.
    /// </param>
    /// <param name="choice">
    /// The number <see cref="Choose" /> gave at the press, or <see langword="null"/> when this is the press.
    /// </param>
    /// <returns>
    /// A task that completes when the preview was started or gave up.
    /// </returns>
    public async Task StartAsync(NormalizedCopy copy, NormalizedCopy? shown, CancellationToken token = default, long? choice = null)
    {
        var number = choice ?? Choose();
        if (!CanPreview(copy.Raw.Source))
        {
            Unavailable?.Invoke();
            return;
        }

        // It is not disposed, as whoever ends the wait may hold it; without a timer it has nothing to release.
        var source = new CancellationTokenSource();
        using var outer = token.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), source);
        var wait = new Wait(copy, number, source);
        lock (_gate)
        {
            if (!_choices.IsLast(number))
                return;
            _wait = wait;
        }

        PendingChanged?.Invoke();
        _timeline?.Press(copy.Ref);
        _timeline?.Mark(copy.Ref, NetworkTracks.NetworkStartStage.Ask);
        try
        {
            var item = await ResolverOf(copy).ResolveAsync(copy, source.Token).ConfigureAwait(true);
            if (IsLeft())
            {
                Leave();
                return;
            }

            _timeline?.From(copy.Ref, item.Origin ?? "unknown");
            _timeline?.Mark(copy.Ref, NetworkTracks.NetworkStartStage.Address);
            Remember(copy);
            _targets[copy.Ref] = shown ?? copy;
            _session++;
            await _preview.StartPreview(item with { Choice = number }).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            Leave();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (IsLeft())
            {
                Leave();
                return;
            }

            _timeline?.Fail(copy.Ref);
            _logger.LogWarning(ex, "PREVIEW-RESOLVE The stream of {Copy} could not be resolved.", copy.Ref);
            if (ex is BandcampPreviewRestrictedException)
                BandcampRestricted?.Invoke(copy.Raw.ReleaseUrl ?? copy.Raw.Url);
            else
                Unavailable?.Invoke();
        }
        finally
        {
            End(current => ReferenceEquals(current, wait));
        }

        bool IsLeft() => source.IsCancellationRequested || !_choices.IsLast(number);

        // A cancelled start ends its measurement, unless a newer press of the preview took its place already.
        void Leave()
        {
            if (Volatile.Read(ref _wait) is not { } current || ReferenceEquals(current, wait) || current.Copy.Ref != copy.Ref)
                _timeline?.Abandon(copy.Ref);
        }
    }

    /// <summary>
    /// Leaves the preview and gives the queue back.
    /// </summary>
    /// <returns>
    /// A task that completes when the command is sent.
    /// </returns>
    public Task CloseAsync()
    {
        EndWait();
        _session++;
        return _preview.EndPreview(restore: true);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _playback.Message -= OnMessage;
        _choices.Taken -= OnChoice;
        if (_services is not null)
            _services.Toggled -= OnToggled;
        EndWait();
    }

    private void EndWait() => End(_ => true);

    // The owner started something else while the stream was being found: the preview they no longer wait for must not take its place, and the
    // screen shows it no longer, however long its source takes to answer.
    private void OnChoice() => End(wait => !_choices.IsLast(wait.Number));

    private void End(Func<Wait, bool> which)
    {
        Wait ended;
        lock (_gate)
        {
            if (_wait is not { } wait || !which(wait))
                return;
            (ended, _wait) = (wait, null);
        }

        // Whoever listens may ask the controller again.
        ended.Source.Cancel();
        PendingChanged?.Invoke();
    }

    // A source the owner switched off plays nothing more: its preview stops, and a stream of it that is being resolved is dropped.
    private void OnToggled(object? sender, ServiceToggledEventArgs e)
    {
        if (e.Enabled)
            return;
        End(wait => ProviderOf(wait.Copy) == e.Provider);
        if (Playing is { } playing && ProviderOf(playing) == e.Provider)
        {
            _logger.LogInformation("PREVIEW-OFF The source of the preview was switched off; the preview stops.");
            _ = CloseAsync();
        }
    }

    /// <summary>
    /// Whether the app can play a fragment of a copy of a source. A file of a Soulseek peer has none: its name and its path are never given to
    /// another service.
    /// </summary>
    /// <param name="source">
    /// The source of the copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a source with streams.
    /// </returns>
    public static bool CanPreview(string? source) => source is "YouTubeMusic" or "YouTube" or "SoundCloud" or Sources.SourceIds.Bandcamp;

    private static OutboundProvider ProviderOf(NormalizedCopy copy) => copy.Raw.Source switch
    {
        "SoundCloud" => OutboundProvider.SoundCloud,
        Sources.SourceIds.Bandcamp => OutboundProvider.Bandcamp,
        _ => OutboundProvider.YouTubeMusic,
    };

    private IPreviewStreamResolver ResolverOf(NormalizedCopy copy) => _sources.FirstOrDefault(s => s.Handles(copy)) ?? _resolver;

    private void OnMessage(object? sender, PlaybackMessage message)
    {
        switch (message.Kind)
        {
            case PlaybackMessageKind.PreviewStreamExpired:
                _ = RenewAsync();
                break;
            case PlaybackMessageKind.PreviewRestricted:
                BandcampRestricted?.Invoke(Playing?.Raw.ReleaseUrl ?? Playing?.Raw.Url);
                break;
            case PlaybackMessageKind.PreviewFailed:
                Unavailable?.Invoke();
                break;
        }
    }

    // The copies of the previews that started, to know which copy a notice of the playback is about.
    private void Remember(NormalizedCopy copy)
    {
        if (_copies.TryAdd(copy.Ref, copy))
            _order.Enqueue(copy.Ref);
        else
            _copies[copy.Ref] = copy;
        while (_order.Count > 8)
        {
            var old = _order.Dequeue();
            _copies.Remove(old);
            _targets.Remove(old);
        }
    }

    private async Task RenewAsync()
    {
        // The notice is about the preview that plays now; a later preview or a close makes the answer of this renewal stale.
        if (_playback.State.Preview is not { } playing || !_copies.TryGetValue(playing.Ref, out var copy))
            return;
        var session = _session;
        if (_renewingSession == session)
            return;
        _renewingSession = session;
        try
        {
            if (_retriedSession == session)
                throw new InvalidOperationException("The stream expired again.");
            _retriedSession = session;
            using var source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var item = await ResolverOf(copy).ResolveAsync(copy, source.Token).ConfigureAwait(true);
            if (session != _session)
                return;
            await _preview.ReplacePreviewStream(item).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (session != _session)
                return;
            _logger.LogWarning(ex, "PREVIEW-RENEW The stream of {Copy} could not be renewed; the queue is restored.", copy.Ref);
            await _preview.EndPreview(restore: true).ConfigureAwait(true);
            if (copy.Raw.Source == SourceIds.Bandcamp && ex is not PocketMusic.Core.Sources.SourceSearchException)
                BandcampRestricted?.Invoke(copy.Raw.ReleaseUrl ?? copy.Raw.Url);
            else
                Unavailable?.Invoke();
        }
        finally
        {
            if (_renewingSession == session)
                _renewingSession = null;
        }
    }
}
