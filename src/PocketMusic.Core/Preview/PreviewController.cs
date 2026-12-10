using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using Microsoft.Extensions.Logging;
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
public sealed class PreviewController : IDisposable
{
    private readonly IPlaybackService _playback;
    private readonly IPreviewPlayback _preview;
    private readonly IPreviewStreamResolver _resolver;
    private readonly ILogger<PreviewController> _logger;
    private CancellationTokenSource? _resolving;
    private readonly Dictionary<string, NormalizedCopy> _copies = [];
    private readonly Queue<string> _order = new();
    private int _session;
    private int _retriedSession = -1;
    private int? _renewingSession;

    /// <summary>
    /// Creates the controller and listens to the notices of the playback.
    /// </summary>
    public PreviewController(IPlaybackService playback, IPreviewPlayback preview, IPreviewStreamResolver resolver, ILogger<PreviewController> logger)
    {
        _playback = playback;
        _preview = preview;
        _resolver = resolver;
        _logger = logger;
        _playback.Message += OnMessage;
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
    /// <returns>
    /// A task that completes when the preview was started or gave up.
    /// </returns>
    public async Task StartAsync(NormalizedCopy copy)
    {
        _resolving?.Cancel();
        var source = _resolving = new CancellationTokenSource();
        SetPending(copy.Ref);
        try
        {
            var item = await _resolver.ResolveAsync(copy, source.Token).ConfigureAwait(true);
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
        _resolving?.Cancel();
    }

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
            var item = await _resolver.ResolveAsync(copy, source.Token).ConfigureAwait(true);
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
