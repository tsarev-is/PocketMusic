using System.Globalization;

namespace PocketMusic.Core.Diagnostics;

/// <summary>
/// Writes unhandled exceptions to the crash file before the process ends.
/// </summary>
public sealed class CrashReporter(FileLoggerProvider logs)
{
    /// <summary>
    /// The category of crash records in the diagnostic log.
    /// </summary>
    public const string Category = "PocketMusic.Crash";

    internal const int StackLimit = 64 * 1024;
    internal const int MessageLimit = 4 * 1024;
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(1);
    private int _installed;

    /// <summary>
    /// Subscribes to the .NET unhandled exception events. Platform hosts add their own sources through <see cref="Report"/>.
    /// </summary>
    public void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) == 1) return;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception)
                Report(exception, "AppDomain", Thread.CurrentThread.Name, e.IsTerminating);
        };
        TaskScheduler.UnobservedTaskException += (_, e) => Report(e.Exception, "TaskScheduler", null, terminating: false);
    }

    /// <summary>
    /// Writes the exception type, message, full stack and thread to the crash file.
    /// </summary>
    /// <param name="exception">
    /// The unhandled exception.
    /// </param>
    /// <param name="source">
    /// Which handler saw it, for example <c>AppDomain</c> or <c>Java</c>.
    /// </param>
    /// <param name="thread">
    /// The name of the thread the exception escaped from, if known.
    /// </param>
    /// <param name="terminating">
    /// Whether the process ends after the handler returns. Pending log records are flushed first.
    /// </param>
    public void Report(Exception exception, string source, string? thread, bool terminating) =>
        Report(exception.GetType().FullName ?? exception.GetType().Name, exception.Message, exception.ToString(), source,
            thread, terminating);

    /// <summary>
    /// Writes a crash described by text, for exceptions that come from outside .NET.
    /// </summary>
    /// <param name="type">
    /// The exception class name.
    /// </param>
    /// <param name="message">
    /// The exception message.
    /// </param>
    /// <param name="stack">
    /// The full stack, including causes.
    /// </param>
    /// <param name="source">
    /// Which handler saw it.
    /// </param>
    /// <param name="thread">
    /// The name of the thread the exception escaped from, if known.
    /// </param>
    /// <param name="terminating">
    /// Whether the process ends after the handler returns.
    /// </param>
    public void Report(string type, string? message, string? stack, string source, string? thread, bool terminating)
    {
        try
        {
            var threadName = string.IsNullOrEmpty(thread)
                ? "#" + Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture)
                : thread;
            var safeMessage = LogRedactor.DiagnosticText(message ?? "", logs.Privacy);
            if (safeMessage.Length > MessageLimit) safeMessage = safeMessage[..MessageLimit] + " [truncated]";
            var safeStack = LogRedactor.DiagnosticText(stack ?? "", logs.Privacy);
            if (safeStack.Length > StackLimit) safeStack = safeStack[..StackLimit] + Environment.NewLine + "[truncated]";
            var props = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Source"] = source,
                ["Thread"] = threadName,
                ["ExceptionType"] = type,
                ["Terminating"] = terminating ? "true" : "false",
                ["Stack"] = safeStack,
            };
            logs.WriteNow(new DiagnosticEntry(logs.Clock.GetUtcNow(), terminating ? "Critical" : "Error", Category,
                terminating ? "unhandled_exception" : "unobserved_exception",
                $"Unhandled {type} on thread {threadName}: {safeMessage}", props));
            if (terminating) logs.Drain(DrainTimeout);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // The handler must never replace the original crash with its own.
        }
    }
}
