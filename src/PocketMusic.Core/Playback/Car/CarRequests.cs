namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// One wish of the car to play something.
/// </summary>
public sealed class CarTurn
{
    private readonly CancellationTokenSource _cancellation;

    internal CarTurn(CancellationToken lifetime)
    {
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Token = _cancellation.Token;
    }

    /// <summary>
    /// Cancelled when something newer was asked for or the service ended.
    /// </summary>
    public CancellationToken Token { get; }

    /// <summary>
    /// Whether this is still what the owner wants. Asked on the thread of the player right before the queue changes.
    /// </summary>
    public bool IsCurrent => !Token.IsCancellationRequested;

    internal void Cancel() => _cancellation.Cancel();
}

/// <summary>
/// The last wish wins: a radio or a voice query that took long to find does not replace what was chosen after it. Also carries the lifetime
/// of the service for everything the car reads.
/// </summary>
public sealed class CarRequests : IDisposable
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CarTurn? _last;

    /// <summary>
    /// Creates the order of requests.
    /// </summary>
    public CarRequests() => Lifetime = _lifetime.Token;

    /// <summary>
    /// Cancelled when the service ends.
    /// </summary>
    public CancellationToken Lifetime { get; }

    /// <summary>
    /// Begins a request and gives up the one before it. Called in the order the requests came in.
    /// </summary>
    /// <returns>
    /// The request.
    /// </returns>
    public CarTurn Begin()
    {
        lock (_lock)
        {
            _last?.Cancel();
            return _last = new CarTurn(Lifetime);
        }
    }

    /// <summary>
    /// Gives up the request on its way: something else was started on the phone.
    /// </summary>
    public void Supersede()
    {
        lock (_lock)
        {
            _last?.Cancel();
            _last = null;
        }
    }

    /// <summary>
    /// Ends every request.
    /// </summary>
    public void Dispose() => _lifetime.Cancel();
}
