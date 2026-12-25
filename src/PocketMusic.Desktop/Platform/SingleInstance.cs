using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Lets only one process at a time work with the library of a user: two would write into one database. A second start brings the window of
/// the first one to the front, also out of the tray.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(3);

    private readonly FileStream _lock;
    private readonly string _pipe;
    private readonly CancellationTokenSource _lifetime = new();

    private SingleInstance(FileStream held, string pipe) => (_lock, _pipe) = (held, pipe);

    /// <summary>
    /// Takes the place of the running app.
    /// </summary>
    /// <param name="path">
    /// The lock file.
    /// </param>
    /// <returns>
    /// The lock until it is disposed, or <c>null</c> when the app runs already.
    /// </returns>
    public static SingleInstance? TryTake(string path)
    {
        try
        {
            // The system lets go of the lock also when the process is killed.
            return new(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), Pipe(path));
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Asks the running app to show its window.
    /// </summary>
    /// <param name="path">
    /// The lock file.
    /// </param>
    /// <returns>
    /// Whether it heard.
    /// </returns>
    public static bool Raise(string path)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", Pipe(path), PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(AskLimit);
            pipe.WriteByte(1);
            return true;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Listens for a second start.
    /// </summary>
    /// <param name="raise">
    /// Shows the window; called on any thread.
    /// </param>
    /// <returns>
    /// A task that ends with the app.
    /// </returns>
    public async Task ListenAsync(Action raise)
    {
        var token = _lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var pipe = new NamedPipeServerStream(_pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await using (pipe.ConfigureAwait(false))
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(AskLimit);
                    if (await pipe.ReadAsync(new byte[1], limit.Token).ConfigureAwait(false) == 1)
                        raise();
                }
            }
            catch (OperationCanceledException)
            {
                // The app ends, or the other side said nothing.
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Without the pipe a second start only says that the app is running.
                await Task.Delay(AskLimit, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _lifetime.Cancel();
        _lock.Dispose();
    }

    // Short, because on Linux the name becomes the path of a socket.
    private static string Pipe(string path) => "pocket-music-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))))[..16];
}
