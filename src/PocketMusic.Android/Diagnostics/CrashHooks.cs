using Android.Runtime;
using PocketMusic.Core.Diagnostics;

namespace PocketMusic.Android.Diagnostics;

/// <summary>
/// Sends unhandled .NET and Java exceptions to the crash file before the process ends.
/// </summary>
internal static class CrashHooks
{
    private static int _installed;

    /// <summary>
    /// Subscribes once per process: the .NET events, the Android bridge and the Java default handler.
    /// </summary>
    internal static void Install(CrashReporter reporter)
    {
        if (Interlocked.Exchange(ref _installed, 1) == 1) return;
        reporter.Install();
        // Raised when a managed exception is about to cross into Java, where it ends the process.
        AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
            reporter.Report(e.Exception, "AndroidEnvironment", Java.Lang.Thread.CurrentThread()?.Name, terminating: true);
        var previous = Java.Lang.Thread.DefaultUncaughtExceptionHandler;
        Java.Lang.Thread.DefaultUncaughtExceptionHandler = new JavaHandler(reporter, previous);
    }

    /// <summary>
    /// The full Java stack with its causes. <c>Log.getStackTraceString</c> is not used: it returns an empty string when the
    /// cause chain holds an <c>UnknownHostException</c>.
    /// </summary>
    internal static string StackOf(Java.Lang.Throwable exception)
    {
        using var text = new Java.IO.StringWriter();
        using var writer = new Java.IO.PrintWriter(text);
        exception.PrintStackTrace(writer);
        writer.Flush();
        return text.ToString();
    }

    /// <summary>
    /// Writes a Java uncaught exception, then hands it to the handler that was there before, which ends the process.
    /// </summary>
    private sealed class JavaHandler(CrashReporter reporter, Java.Lang.Thread.IUncaughtExceptionHandler? previous)
        : Java.Lang.Object, Java.Lang.Thread.IUncaughtExceptionHandler
    {
        public void UncaughtException(Java.Lang.Thread thread, Java.Lang.Throwable exception)
        {
            try
            {
                reporter.Report(exception.Class?.Name ?? "java.lang.Throwable", exception.Message, StackOf(exception), "Java",
                    thread.Name, terminating: true);
            }
            finally
            {
                previous?.UncaughtException(thread, exception);
            }
        }
    }
}
