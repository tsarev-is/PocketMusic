namespace PocketMusic.Core.Worker;

/// <summary>
/// Starts the process that runs a <see cref="WorkerHost"/>, and lets it end. The calls never overlap.
/// </summary>
public interface IWorkerLauncher
{
    /// <summary>
    /// Whether the calling thread may wait for another process: the one of the interface may not.
    /// </summary>
    bool MayWait => true;

    /// <summary>
    /// Starts the process and waits for it.
    /// </summary>
    /// <returns>
    /// The stream to its host, or <see langword="null"/> when it did not start in time.
    /// </returns>
    Stream? Start();

    /// <summary>
    /// Lets the process end; it may have ended already.
    /// </summary>
    void Stop();

    /// <summary>
    /// Waits until no process that was started is left, and may end it by force. Called after <see cref="Stop"/>.
    /// </summary>
    /// <param name="limit">
    /// How long to wait.
    /// </param>
    /// <returns>
    /// Whether there is none.
    /// </returns>
    bool WaitForEnd(TimeSpan limit);
}
