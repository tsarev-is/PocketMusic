namespace PocketMusic.Core.Background;

/// <summary>
/// Marks work a job of the schedule does without the owner, with the condition it runs on (<see cref="NetworkTracks.BackgroundCalm.MayWork"/>). The
/// condition is read again before every piece of the work and before every request: the news of a change may come later than the next piece.
/// </summary>
public static class ScheduledRun
{
    private static readonly AsyncLocal<Scope?> Running = new();

    /// <summary>
    /// Whether the current flow may begin its next piece. Work of the owner always may, and so may what a run has left going after its end.
    /// </summary>
    public static bool MayGoOn => Running.Value is not { HasEnded: false } run || run.MayWork();

    /// <summary>
    /// The run of the current flow, for a queue that does the requests of many flows in one of its own.
    /// </summary>
    internal static Scope? Current
    {
        get => Running.Value;
        set => Running.Value = value;
    }

    /// <summary>
    /// Marks the current flow.
    /// </summary>
    /// <param name="mayWork">
    /// Reads the condition. Any thread may ask.
    /// </param>
    /// <returns>
    /// Ends the mark.
    /// </returns>
    public static IDisposable Begin(Func<bool> mayWork) => Running.Value = new Scope(mayWork, Running.Value);

    /// <summary>
    /// Ends the work between two pieces when it may not go on.
    /// </summary>
    /// <param name="token">
    /// The stop of the work.
    /// </param>
    /// <exception cref="OperationCanceledException">
    /// The work was stopped, or its condition has ended.
    /// </exception>
    public static void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!MayGoOn)
        {
            throw new OperationCanceledException(token);
        }
    }

    /// <summary>
    /// The mark of one run.
    /// </summary>
    /// <param name="mayWork">
    /// Reads the condition.
    /// </param>
    /// <param name="before">
    /// The mark of the flow before it.
    /// </param>
    internal sealed class Scope(Func<bool> mayWork, Scope? before) : IDisposable
    {
        private volatile bool _ended;

        internal bool HasEnded => _ended;

        internal bool MayWork() => mayWork();

        /// <inheritdoc />
        public void Dispose()
        {
            _ended = true;
            Running.Value = before;
        }
    }
}
