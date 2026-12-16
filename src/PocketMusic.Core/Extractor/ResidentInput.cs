using System.Text;

namespace PocketMusic.Core.Extractor;

/// <summary>
/// The standard input of a resident extractor and the end of its process. One line is written at a time; ending the process does not wait
/// for a write, because a write of a large answer blocks while Python does not read, and only ending the process frees it. The handle of
/// the process is let go only when no line is being written.
/// </summary>
/// <param name="write">
/// Writes the bytes of one line and flushes them; throws <see cref="IOException"/> when the process does not take them.
/// </param>
/// <param name="kill">
/// Ends the process and the processes it started, at once.
/// </param>
internal sealed class ResidentInput(Action<byte[]> write, Action kill) : IResidentProcess
{
    private readonly Lock _writing = new();

    // Guards the fields below; held only for a moment, never during a write.
    private readonly Lock _state = new();
    private int _killed;
    private bool _writes;
    private bool _ended;
    private Action? _release;

    /// <inheritdoc />
    public void Send(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        lock (_writing)
        {
            lock (_state)
            {
                if (_ended || Volatile.Read(ref _killed) != 0)
                    throw new IOException("The resident extractor has ended.");
                _writes = true;
            }

            try
            {
                write(bytes);
            }
            catch (ObjectDisposedException exception)
            {
                throw new IOException("The resident extractor has ended.", exception);
            }
            finally
            {
                Action? release;
                lock (_state)
                {
                    _writes = false;
                    release = _release;
                    _release = null;
                }

                release?.Invoke();
            }
        }
    }

    /// <inheritdoc />
    public void Kill()
    {
        // Without the lock of the writes: the end of the process is what lets a blocked write fail.
        if (Interlocked.Exchange(ref _killed, 1) == 0)
            kill();
    }

    /// <summary>
    /// Takes no more lines and lets go of the handle of the process: at once when no line is being written, after the write otherwise.
    /// </summary>
    /// <param name="release">
    /// Lets go of the handle.
    /// </param>
    public void Release(Action release)
    {
        lock (_state)
        {
            _ended = true;
            if (_writes)
            {
                _release = release;
                return;
            }
        }

        release();
    }
}
