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
                // The worker ends after every work: that is no end of the app.
                if (info.ProcessName?.EndsWith(Worker.WorkerService.ProcessSuffix, StringComparison.Ordinal) == true) info.Dispose();
                else sources[Read(info)] = info;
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
    /// How the system says an earlier process ended.
    /// </summary>
    /// <param name="context">
    /// The application context.
    /// </param>
    /// <param name="pid">
    /// The ID of the earlier process.
    /// </param>
    /// <returns>
    /// The record, or <see langword="null"/> when there is none.
    /// </returns>
    internal static ProcessExit? Find(Context context, int pid)
    {
        if (context.GetSystemService(Context.ActivityService) is not ActivityManager manager) return null;
        var infos = manager.GetHistoricalProcessExitReasons(context.PackageName, pid, 1);
        if (infos is null) return null;
        try
        {
            return infos.FirstOrDefault(info => info.Pid == pid) is { } found ? Read(found) : null;
        }
        finally
        {
            foreach (var info in infos) info.Dispose();
        }
    }

    private static ProcessExit Read(ApplicationExitInfo info) => new(DateTimeOffset.FromUnixTimeMilliseconds(info.Timestamp), info.Pid, (int)info.Reason,
        info.Status, info.Description, info.Pss, info.Rss, (int)info.Importance);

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
