using Android.App;
using Android.Content;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Diagnostics;

namespace PocketMusic.Android.Diagnostics;

/// <summary>
/// Reads the system's record of earlier process ends (<c>ApplicationExitInfo</c>) and hands the new ones to the log.
/// </summary>
internal sealed class AndroidProcessExits(Context context, ProcessExitLog log, ILogger<AndroidProcessExits> logger)
{
    // Android keeps about 16 records per package.
    private const int Requested = 16;
    private const int TraceReadLimit = 2 * 1024 * 1024;

    /// <summary>
    /// Records the exits since the last start. Runs once per process, off the main thread.
    /// </summary>
    internal void Record()
    {
        try
        {
            if (context.GetSystemService(Context.ActivityService) is not ActivityManager manager) return;
            var infos = manager.GetHistoricalProcessExitReasons(context.PackageName, 0, Requested);
            if (infos is null) return;
            var sources = new Dictionary<ProcessExit, ApplicationExitInfo>(ReferenceEqualityComparer.Instance);
            foreach (var info in infos)
            {
                var exit = new ProcessExit(DateTimeOffset.FromUnixTimeMilliseconds(info.Timestamp), info.Pid, (int)info.Reason,
                    info.Status, info.Description, info.Pss, info.Rss, (int)info.Importance);
                sources[exit] = info;
            }
            try
            {
                log.Record(sources.Keys, exit => ReadTrace(sources[exit]));
            }
            finally
            {
                foreach (var info in sources.Values) info.Dispose();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning("Earlier process exits could not be read ({ErrorType}).", exception.GetType().Name);
        }
    }

    /// <summary>
    /// Whether the system says that the owner (force stop, removed task) or an app update ended this earlier process.
    /// </summary>
    /// <param name="context">
    /// The application context.
    /// </param>
    /// <param name="pid">
    /// The ID of the earlier process.
    /// </param>
    /// <returns>
    /// <see langword="false"/> for any other end, including crashes, signals and low memory, and when there is no record.
    /// </returns>
    internal static bool StoppedFromOutside(Context context, int pid)
    {
        if (context.GetSystemService(Context.ActivityService) is not ActivityManager manager) return false;
        var infos = manager.GetHistoricalProcessExitReasons(context.PackageName, pid, 1);
        if (infos is null) return false;
        try
        {
            return (ApplicationExitInfoReason?)infos.FirstOrDefault(info => info.Pid == pid)?.Reason is ApplicationExitInfoReason.UserRequested
                or ApplicationExitInfoReason.PackageUpdated or ApplicationExitInfoReason.UserStopped;
        }
        finally
        {
            foreach (var info in infos) info.Dispose();
        }
    }

    private static byte[]? ReadTrace(ApplicationExitInfo info)
    {
        try
        {
            using var stream = info.TraceInputStream;
            if (stream is null) return null;
            using var memory = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while (memory.Length < TraceReadLimit && (read = stream.Read(buffer, 0, buffer.Length)) > 0)
                memory.Write(buffer, 0, read);
            return memory.ToArray();
        }
        catch (Java.IO.IOException exception)
        {
            throw new IOException("The exit trace could not be read.", exception);
        }
    }
}
