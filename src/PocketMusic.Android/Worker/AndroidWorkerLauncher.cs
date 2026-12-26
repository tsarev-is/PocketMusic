using System.Diagnostics;
using System.Net.Sockets;
using Android.App;
using Android.Content;
using Android.OS;
using Java.Util.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Worker;

namespace PocketMusic.Android.Worker;

/// <summary>
/// Binds <see cref="WorkerService"/> and hands it one end of a pair of sockets. The end of the socket tells of the death of the process, so
/// a lost service is bound anew instead of waiting for the system to restart it.
/// </summary>
internal sealed class AndroidWorkerLauncher(Context context, ILogger<AndroidWorkerLauncher> logger) : IWorkerLauncher
{
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(10);

    private Connection? _connection;

    /// <inheritdoc />
    public bool MayWait => Looper.MainLooper?.IsCurrentThread != true;

    /// <inheritdoc />
    public Stream? Start()
    {
        Stop();
        var started = Stopwatch.GetTimestamp();
        try
        {
            _connection = new Connection();
            using var intent = new Intent(context, typeof(WorkerService));
            if (!context.BindService(intent, Bind.AutoCreate, _connection, _connection) || !_connection.Service.Task.Wait(StartLimit))
            {
                return null;
            }

            var pair = ParcelFileDescriptor.CreateSocketPair()!;
            using var here = pair[0];
            using var there = pair[1];
            using var data = Parcel.Obtain()!;
            data.WriteFileDescriptor(there.FileDescriptor!);
            _connection.Service.Task.Result.Transact(IBinder.FirstCallTransaction, data, null, 0);
            data.Recycle();
            logger.LogInformation($"The worker started in {(long)Stopwatch.GetElapsedTime(started).TotalMilliseconds} ms.");
            return new NetworkStream(new Socket(new SafeSocketHandle(here.DetachFd(), ownsHandle: true)), ownsSocket: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The worker could not be bound.");
            return null;
        }
    }

    /// <inheritdoc />
    public void Stop()
    {
        if (_connection is not { } connection)
        {
            return;
        }

        _connection = null;
        try
        {
            context.UnbindService(connection);
        }
        catch (Java.Lang.IllegalArgumentException)
        {
            // It was never bound.
        }
    }

    /// <inheritdoc />
    public bool WaitForEnd(TimeSpan limit)
    {
        using var manager = (ActivityManager)context.GetSystemService(Context.ActivityService)!;
        for (var started = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(started) < limit; System.Threading.Thread.Sleep(20))
        {
            // Only the processes of the app itself are listed.
            if (manager.RunningAppProcesses?.FirstOrDefault(process => process.ProcessName == context.PackageName + WorkerService.ProcessSuffix) is not { } worker)
            {
                return true;
            }

            // Nobody is bound to it any more, so the system does not start it again.
            global::Android.OS.Process.KillProcess(worker.Pid);
        }

        return false;
    }

    // The callbacks run on the thread that brings them: at the start of the app the main thread is busy for seconds.
    private sealed class Connection : Java.Lang.Object, IServiceConnection, IExecutor
    {
        public TaskCompletionSource<IBinder> Service { get; } = new();

        public void Execute(Java.Lang.IRunnable? command) => command!.Run();

        public void OnServiceConnected(ComponentName? name, IBinder? service) => Service.TrySetResult(service!);

        public void OnServiceDisconnected(ComponentName? name)
        {
        }
    }
}
