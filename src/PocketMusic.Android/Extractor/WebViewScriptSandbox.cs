using Android.Content;
using Com.Pocketmusic.Extractor;
using PocketMusic.Core.Extractor;

namespace PocketMusic.Android.Extractor;

/// <summary>
/// The JavaScript sandbox of the system WebView (AndroidX JavaScriptEngine): V8 in an isolated process of the WebView, with one isolate that
/// serves the next scripts.
/// </summary>
internal sealed class WebViewScriptSandbox : IScriptSandbox
{
    // The solver parses the whole player of YouTube, 2–3 MB of script, into a syntax tree: about 40 MB of heap in V8 on a desktop.
    private const long HeapBytes = 512L * 1024 * 1024;

    // The output carries the reworked player too, about as large as the player.
    private const int ResultBytes = 32 * 1024 * 1024;

    private readonly ScriptSandbox _sandbox;

    private WebViewScriptSandbox(ScriptSandbox sandbox) => _sandbox = sandbox;

    /// <summary>
    /// Whether the last sandbox is still closing in the background: until it has, no new one can be bound.
    /// </summary>
    public static bool IsClosing => ScriptSandbox.IsClosing;

    /// <summary>
    /// Binds the sandbox service of the WebView.
    /// </summary>
    /// <param name="context">
    /// A context of the app.
    /// </param>
    /// <param name="timeout">
    /// How long the binding may take.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up before the binding starts.
    /// </param>
    /// <returns>
    /// The sandbox; <see cref="NotSupportedException"/> when the WebView of the device has no sandbox that takes scripts of megabytes and can
    /// end a running one, <see cref="ScriptSandboxClosingException"/> at once while the last sandbox is still closing.
    /// </returns>
    public static Task<IScriptSandbox> ConnectAsync(Context context, TimeSpan timeout, CancellationToken cancellationToken) =>
        Task.Run<IScriptSandbox>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var sandbox = ScriptSandbox.Connect(context, Milliseconds(timeout), HeapBytes, ResultBytes)
                    ?? throw new ScriptFailedException("The sandbox did not connect.");
                return new WebViewScriptSandbox(sandbox);
            }
            catch (ScriptSandbox.StillClosing exception)
            {
                throw new ScriptSandboxClosingException(exception.Message ?? "The last sandbox is still closing.");
            }
            catch (Java.Lang.Throwable exception) when (exception is Java.Lang.UnsupportedOperationException
                || JavaName(exception) == "SandboxUnsupportedException")
            {
                throw new NotSupportedException(exception.Message, exception);
            }
            catch (Java.Util.Concurrent.TimeoutException exception)
            {
                throw new TimeoutException("The V8 sandbox did not start in " + timeout.TotalSeconds + " s.", exception);
            }
            catch (Java.Lang.Throwable exception)
            {
                throw Failure(exception);
            }
        }, cancellationToken);

    /// <inheritdoc />
    public Task<string> EvaluateAsync(string script, TimeSpan timeout, CancellationToken cancellationToken) => Task.Run(() =>
    {
        using var evaluation = _sandbox.Prepare() ?? throw new ScriptFailedException("The sandbox has no evaluation.");
        // Registered before the script is handed over: a cancellation that comes first keeps it from starting, a later one closes its isolate.
        using var abort = cancellationToken.Register(evaluation.Abort);
        try
        {
            return evaluation.Run(script, Milliseconds(timeout)) ?? string.Empty;
        }
        catch (Java.Lang.Throwable) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Java.Lang.Throwable exception)
        {
            throw Failure(exception);
        }
    }, cancellationToken);

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            _sandbox.Close();
        }
        finally
        {
            _sandbox.Dispose();
        }
    }

    private static long Milliseconds(TimeSpan time) => Math.Max(1, (long)time.TotalMilliseconds);

    private static ScriptFailedException Failure(Java.Lang.Throwable exception) => new(JavaName(exception) + ": " + exception.Message, exception);

    private static string JavaName(Java.Lang.Throwable exception) => exception.Class?.SimpleName ?? exception.GetType().Name;
}
