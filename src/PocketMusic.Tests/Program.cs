using System.Runtime.CompilerServices;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Tests.Worker;

namespace PocketMusic.Tests;

/// <summary>
/// The entry point of the test assembly. The test runner does not use it; <c>crash-probe &lt;folder&gt;</c> starts a process
/// whose worker thread dies of an unhandled exception after the crash handler is installed; <c>worker &lt;socket&gt;</c> starts the
/// second process that reads files for the app.
/// </summary>
internal static class Program
{
    /// <summary>
    /// The thread name the probe's worker carries.
    /// </summary>
    internal const string WorkerName = "Probe worker";

    private static int Main(string[] args)
    {
        if (args is ["worker", var socket])
        {
            WorkerProcess.Serve(socket);
            return 0;
        }

        if (args is not ["crash-probe", var folder]) return 0;
        var provider = new FileLoggerProvider(folder, TimeProvider.System);
        new CrashReporter(provider).Install();
        var worker = new Thread(ThrowFromProbe) { Name = WorkerName };
        worker.Start();
        worker.Join();
        // Unreachable: the unhandled exception ends the process.
        return 3;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFromProbe() => throw new InvalidOperationException("The probe worker failed.");
}
