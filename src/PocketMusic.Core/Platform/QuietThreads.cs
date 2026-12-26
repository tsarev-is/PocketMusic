namespace PocketMusic.Core.Platform;

/// <summary>
/// Threads for heavy work nobody waits for by the frame: reading tags, comparing sound. The system gives the processor to the interface and the
/// music first and to these threads what is left. They are threads of their own, because a thread of the pool would carry the low priority into
/// the next work.
/// </summary>
public static class QuietThreads
{
    private static Action? _lower;

    /// <summary>
    /// Gets the scheduler that runs tasks on the quiet threads. The threads start with the work and end some seconds after it.
    /// </summary>
    public static TaskScheduler Scheduler { get; } = new Workers(Math.Max(2, Environment.ProcessorCount), TimeSpan.FromSeconds(10));

    /// <summary>
    /// Sets how the platform lowers the priority of the calling thread. Without it <see cref="Thread.Priority"/> does, which has no effect on Linux
    /// and on Android.
    /// </summary>
    /// <param name="lower">
    /// Lowers the priority of the thread that calls it, or <see langword="null"/> for the way of .NET.
    /// </param>
    public static void Use(Action? lower) => _lower = lower;

    /// <summary>
    /// Lowers the priority of the calling thread for the rest of its life. Only for a thread that belongs to the work, never for one of the pool.
    /// </summary>
    public static void LowerCurrent()
    {
        try
        {
            if (_lower is { } lower)
            {
                lower();
            }
            else
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The work is worth more than its priority.
        }
    }

    /// <summary>
    /// Runs work on a quiet thread.
    /// </summary>
    /// <typeparam name="T">
    /// Type of the result.
    /// </typeparam>
    /// <param name="work">
    /// The work, without waits for other tasks.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the work before it starts; the work itself has to look at it.
    /// </param>
    /// <returns>
    /// The result of <paramref name="work"/>.
    /// </returns>
    public static Task<T> RunAsync<T>(Func<T> work, CancellationToken cancellationToken = default) =>
        Task.Factory.StartNew(work, cancellationToken, TaskCreationOptions.DenyChildAttach, Scheduler);

    internal sealed class Workers(int most, TimeSpan idle) : TaskScheduler
    {
        [ThreadStatic]
        private static Workers? _current;

        private readonly Queue<Task> _tasks = [];
        private int _threads;
        private int _waiting;

        public override int MaximumConcurrencyLevel => most;

        internal int Threads
        {
            get
            {
                lock (_tasks)
                {
                    return _threads;
                }
            }
        }

        protected override void QueueTask(Task task)
        {
            lock (_tasks)
            {
                _tasks.Enqueue(task);
                if (_tasks.Count <= _waiting || _threads == most)
                {
                    Monitor.Pulse(_tasks);
                    return;
                }

                _threads++;
            }

            try
            {
                // Without the context of the caller: the thread outlives its task and serves others.
                new Thread(Work) { IsBackground = true, Name = "Quiet work" }.UnsafeStart();
            }
            catch
            {
                lock (_tasks)
                {
                    _threads--;
                }

                throw;
            }
        }

        // Work that waits for its own parts runs them itself. A thread of the pool or of the interface never takes the work over.
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => _current == this && TryExecuteTask(task);

        protected override IEnumerable<Task> GetScheduledTasks()
        {
            lock (_tasks)
            {
                return _tasks.ToArray();
            }
        }

        private void Work()
        {
            _current = this;
            LowerCurrent();
            while (Next() is { } task)
            {
                TryExecuteTask(task);
            }
        }

        private Task? Next()
        {
            lock (_tasks)
            {
                while (_tasks.Count == 0)
                {
                    _waiting++;
                    var called = Monitor.Wait(_tasks, idle);
                    _waiting--;
                    if (!called && _tasks.Count == 0)
                    {
                        _threads--;
                        return null;
                    }
                }

                return _tasks.Dequeue();
            }
        }
    }
}
