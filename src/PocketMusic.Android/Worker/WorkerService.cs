using System.Net.Sockets;
using Android.App;
using Android.Content;
using Android.OS;
using PocketMusic.Core.Worker;

namespace PocketMusic.Android.Worker;

/// <summary>
/// The process that reads the files and does the large calculations, with a runtime and a heap of its own: its collections do not stop the
/// interface. It lives while <see cref="AndroidWorkerLauncher"/> is bound to it.
/// </summary>
[Service(Name = "com.pocketmusic.worker.WorkerService", Process = ProcessSuffix, Exported = false)]
internal sealed class WorkerService : Service
{
    internal const string ProcessSuffix = ":worker";

    /// <inheritdoc />
    public override IBinder OnBind(Intent? intent) => new Gate(new WorkerFileSystem(this));

    /// <inheritdoc />
    public override void OnDestroy()
    {
        base.OnDestroy();
        // Android would keep the empty process with all its memory.
        Process.KillProcess(Process.MyPid());
    }

    // Takes the socket; everything after it goes past Binder, because every Java object of a message would wake the collector of the bridge.
    private sealed class Gate(WorkerFileSystem files) : Binder
    {
        protected override bool OnTransact(int code, Parcel data, Parcel? reply, int flags)
        {
            if (code != IBinder.FirstCallTransaction)
            {
                return base.OnTransact(code, data, reply, flags);
            }

            using var parcel = data.ReadFileDescriptor()!;
            var host = new WorkerHost(new NetworkStream(new Socket(new SafeSocketHandle(parcel.DetachFd(), ownsHandle: true)), ownsSocket: true), files);
            new System.Threading.Thread(host.Run) { IsBackground = true, Name = "Worker requests" }.Start();
            return true;
        }
    }
}
