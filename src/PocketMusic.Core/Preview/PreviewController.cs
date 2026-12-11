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
    private CancellationTokenSource? _resolving;
    private NormalizedCopy? _resolvingCopy;
    private readonly Dictionary<string, NormalizedCopy> _copies = [];
    private readonly Queue<string> _order = new();
    private int _session;
    private int _retriedSession = -1;
    private int? _renewingSession;

    /// <summary>
    /// Creates the controller and listens to the notices of the playback.
    /// </summary>
    public PreviewController(IPlaybackService playback, IPreviewPlayback preview, IPreviewStreamResolver resolver, ILogger<PreviewController> logger,
        IEnumerable<ISourcePreviewResolver>? sources = null, ExternalServices? services = null)
    {
        _playback = playback;
        _preview = preview;
        _resolver = resolver;
        _sources = sources?.ToList() ?? [];
        _logger = logger;
        _services = services;
        _playback.Message += OnMessage;
        if (_services is not null)
            _services.Toggled += OnToggled;
    }

    /// <summary>
    /// The reference of the copy whose stream is being resolved, or <see langword="null"/>: the card shows the wait.
    /// </summary>
    public string? PendingRef { get; private set; }

    /// <summary>
    /// The copy that plays as a preview now (for «Скачать» in the mini player), or <see langword="null"/>.
    /// </summary>
    public NormalizedCopy? Current => _playback.State.Preview is { } preview && _copies.TryGetValue(preview.Ref, out var copy) ? copy : null;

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
    public async Task StartAsync(NormalizedCopy copy, CancellationToken token = default)
    {
        _resolving?.Cancel();
        using var source = _resolving = CancellationTokenSource.CreateLinkedTokenSource(token);
        _resolvingCopy = copy;
        SetPending(copy.Ref);
        try
        {
            var item = await ResolverOf(copy).ResolveAsync(copy, source.Token).ConfigureAwait(true);
            if (source.IsCancellationRequested)
                return;
            Remember(copy);
            _session++;
            await _preview.StartPreview(item).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (source.IsCancellationRequested) return;
            _logger.LogWarning(ex, "PREVIEW-RESOLVE The stream of {Copy} could not be resolved.", copy.Ref);
            if (ex is BandcampPreviewRestrictedException)
                BandcampRestricted?.Invoke(copy.Raw.ReleaseUrl ?? copy.Raw.Url);
            else
                Unavailable?.Invoke();
        }
        finally
        {
            if (ReferenceEquals(_resolving, source))
            {
                _resolving = null;
                _resolvingCopy = null;
                SetPending(null);
            }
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
        _resolving?.Cancel();
        _session++;
        return _preview.EndPreview(restore: true);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _playback.Message -= OnMessage;
        if (_services is not null)
            _services.Toggled -= OnToggled;
        _resolving?.Cancel();
    }

    // A source the owner switched off plays nothing more: its preview stops, and a stream of it that is being resolved is dropped.
    private void OnToggled(object? sender, ServiceToggledEventArgs e)
    {
        if (e.Enabled)
            return;
        if (_resolvingCopy is { } waiting && ProviderOf(waiting) == e.Provider)
            _resolving?.Cancel();
        if (Current is { } playing && ProviderOf(playing) == e.Provider)
        {
            _logger.LogInformation("PREVIEW-OFF The source of the preview was switched off; the preview stops.");
            _ = CloseAsync();
        }
    }

    private static OutboundProvider ProviderOf(NormalizedCopy copy) => copy.Raw.Source switch
    {
        "SoundCloud" => OutboundProvider.SoundCloud,
        Sources.SourceIds.Bandcamp => OutboundProvider.Bandcamp,
        _ => OutboundProvider.YouTubeMusic,
    };

    private IPreviewStreamResolver ResolverOf(NormalizedCopy copy) => _sources.FirstOrDefault(s => s.Handles(copy)) ?? _resolver;

    private void SetPending(string? reference)
    {
        if (PendingRef == reference)
            return;
        PendingRef = reference;
        PendingChanged?.Invoke();
    }

    private void OnMessage(object? sender, PlaybackMessage message)
    {
        switch (message.Kind)
        {
            case PlaybackMessageKind.PreviewStreamExpired:
                _ = RenewAsync();
                break;
            case PlaybackMessageKind.PreviewRestricted:
                BandcampRestricted?.Invoke(Current?.Raw.ReleaseUrl ?? Current?.Raw.Url);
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
            _copies.Remove(_order.Dequeue());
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
