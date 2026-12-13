namespace PocketMusic.Core.Playback;

/// <summary>
/// Serializes controller creation, release, and command submission onto a thread-affine application looper
/// (such as Android Media3's <c>MediaController</c> application looper) so callers resuming on worker threads
/// never violate the controller's thread check.
/// </summary>
/// <typeparam name="TController">
/// Underlying thread-affine controller type.
/// </typeparam>
public sealed class PlaybackControllerHost<TController>
    where TController : class
{
    private readonly Func<bool> _isOnApplicationThread;
    private readonly Func<Action, bool> _postToApplicationThread;
    private readonly Func<Task<TController>> _connectOnApplicationThread;
    private readonly Action _releaseOnApplicationThread;
    private Task<TController>? _ready;

    /// <summary>
    /// Creates a looper-bound controller host.
    /// </summary>
    /// <param name="isOnApplicationThread">
    /// Returns <see langword="true"/> when the current thread is the controller's application looper.
    /// </param>
    /// <param name="postToApplicationThread">
    /// Enqueues an action onto the controller's application looper, returning <see langword="false"/> if the looper is stopped.
    /// </param>
    /// <param name="connectOnApplicationThread">
    /// Starts building and restoring a controller; always invoked on the application looper.
    /// </param>
    /// <param name="releaseOnApplicationThread">
    /// Releases any active connection handle; always invoked on the application looper.
    /// </param>
    public PlaybackControllerHost(
        Func<bool> isOnApplicationThread,
        Func<Action, bool> postToApplicationThread,
        Func<Task<TController>> connectOnApplicationThread,
        Action releaseOnApplicationThread)
    {
        _isOnApplicationThread = isOnApplicationThread;
        _postToApplicationThread = postToApplicationThread;
        _connectOnApplicationThread = connectOnApplicationThread;
        _releaseOnApplicationThread = releaseOnApplicationThread;
    }

    /// <summary>
    /// Returns the connected controller when already ready and the caller is on the application looper; otherwise <see langword="null"/>.
    /// </summary>
    public TController? TryGetOnApplicationThread()
    {
        return _isOnApplicationThread() && _ready is { IsCompletedSuccessfully: true } ready
            ? ready.Result
            : null;
    }

    /// <summary>
    /// Connects to the playback session, dispatching connection setup to the application looper.
    /// </summary>
    /// <returns>
    /// The connected controller.
    /// </returns>
    public async Task<TController> GetControllerAsync()
    {
        var task = await InvokeOnApplicationThreadAsync(() =>
        {
            if (_ready is { IsFaulted: false, IsCanceled: false })
            {
                return _ready;
            }

            DisconnectOnApplicationThread();
            return _ready = _connectOnApplicationThread();
        }).ConfigureAwait(false);

        return await task.ConfigureAwait(false);
    }

    /// <summary>
    /// Disconnects and releases any active controller on the application looper.
    /// </summary>
    public void Disconnect()
    {
        if (_isOnApplicationThread())
        {
            DisconnectOnApplicationThread();
            return;
        }

        _ = _postToApplicationThread(DisconnectOnApplicationThread);
    }

    /// <summary>
    /// Ensures a controller is connected and invokes <paramref name="command"/> with it on the application looper.
    /// </summary>
    /// <param name="command">
    /// Synchronous controller operation to run on the application looper.
    /// </param>
    /// <returns>
    /// A task that completes after <paramref name="command"/> executes on the application looper.
    /// </returns>
    public async Task InvokeAsync(Action<TController> command)
    {
        var controller = await GetControllerAsync().ConfigureAwait(false);
        await InvokeOnApplicationThreadAsync(() =>
        {
            command(controller);
            return true;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Ensures a controller is connected, invokes <paramref name="submit"/> on the application looper to initiate an asynchronous
    /// controller command, and awaits the returned task.
    /// </summary>
    /// <typeparam name="TResult">
    /// Result type of the submitted operation.
    /// </typeparam>
    /// <param name="submit">
    /// Submission callback executed on the application looper.
    /// </param>
    /// <returns>
    /// Result of the submitted command.
    /// </returns>
    public async Task<TResult> SubmitAsync<TResult>(Func<TController, Task<TResult>> submit)
    {
        var controller = await GetControllerAsync().ConfigureAwait(false);
        var pending = await InvokeOnApplicationThreadAsync(() => submit(controller)).ConfigureAwait(false);
        return await pending.ConfigureAwait(false);
    }

    /// <summary>
    /// Invokes <paramref name="action"/> directly on the application looper.
    /// </summary>
    /// <typeparam name="TResult">
    /// Return type of <paramref name="action"/>.
    /// </typeparam>
    /// <param name="action">
    /// Callback executed on the application looper.
    /// </param>
    /// <returns>
    /// Result of <paramref name="action"/>.
    /// </returns>
    public Task<TResult> InvokeOnApplicationThreadAsync<TResult>(Func<TResult> action)
    {
        if (_isOnApplicationThread())
        {
            try
            {
                return Task.FromResult(action());
            }
            catch (Exception exception)
            {
                return Task.FromException<TResult>(exception);
            }
        }

        var completion = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_postToApplicationThread(() =>
        {
            try
            {
                completion.SetResult(action());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        }))
        {
            completion.TrySetException(new InvalidOperationException("Application looper rejected playback dispatch."));
        }

        return completion.Task;
    }

    private void DisconnectOnApplicationThread()
    {
        _releaseOnApplicationThread();
        _ready = null;
    }
}
