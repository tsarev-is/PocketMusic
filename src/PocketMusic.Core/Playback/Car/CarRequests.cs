namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// One request to play something from the phone or the car.
/// </summary>
public sealed class CarTurn
{
    private readonly CancellationTokenSource _cancellation = new();

    internal CarTurn() { }

    /// <summary>
    /// Cancelled when something newer was asked for or the service ended.
    /// </summary>
    public CancellationToken Token => _cancellation.Token;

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
            var turn = new CarTurn();
            if (Lifetime.IsCancellationRequested)
            {
                turn.Cancel();
                return turn;
            }

            var previous = _last;
            _last = turn;
            previous?.Cancel();
            return turn;
        }
    }

    /// <summary>
    /// Gives up the request on its way: something else was started on the phone.
    /// </summary>
    public void Supersede()
    {
        lock (_lock)
        {
            var previous = _last;
            _last = null;
            previous?.Cancel();
        }
    }

    /// <summary>
    /// Ends every request.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (Lifetime.IsCancellationRequested)
                return;

            // Only the latest request can still run. Linking every token to the service would keep old requests alive.
            try
            {
                _lifetime.Cancel();
            }
            finally
            {
                _lifetime.Dispose();
                Supersede();
            }
        }
    }
}
