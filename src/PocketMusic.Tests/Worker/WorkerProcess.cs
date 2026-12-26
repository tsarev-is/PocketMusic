using System.Diagnostics;
using System.Net.Sockets;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Worker;

namespace PocketMusic.Tests.Worker;

/// <summary>
/// Starts the worker as a real second process; <see cref="Program"/> is its entry point.
/// </summary>
/// <param name="requests">
/// After how many requests each process in turn is killed, the last of them unanswered; the processes after these live on.
/// </param>
internal sealed class WorkerProcess(params int[] requests) : IWorkerLauncher
{
    private Process? _process;

    public int Starts { get; private set; }

    /// <summary>
    /// The processes that were started, the ended ones too.
    /// </summary>
    public List<int> Ids { get; } = [];

    public static void Serve(string socket)
    {
        var connection = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        connection.Connect(new UnixDomainSocketEndPoint(socket));
        new WorkerHost(new NetworkStream(connection, ownsSocket: true), new LocalFileSystem()).Run();
    }

    public Stream? Start()
    {
        var address = Path.Combine(Path.GetTempPath(), "pm-w-" + Guid.NewGuid().ToString("N")[..12]);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(address));
        listener.Listen(1);
        try
        {
            var assembly = typeof(Program).Assembly.Location;
            var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path && File.Exists(path) ? path : "dotnet";
            var start = new ProcessStartInfo(host) { UseShellExecute = false };
            foreach (var argument in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(assembly, ".runtimeconfig.json"),
                "--depsfile", Path.ChangeExtension(assembly, ".deps.json"), assembly, "worker", address })
            {
                start.ArgumentList.Add(argument);
            }

            var process = _process = Process.Start(start)!;
            Ids.Add(process.Id);
            var stream = new NetworkStream(listener.Accept(), ownsSocket: true);
            return Starts++ < requests.Length ? new Deadly(stream, requests[Starts - 1], process.Kill) : stream;
        }
        finally
        {
            File.Delete(address);
        }
    }

    // As on Android, where the process ends by itself once nobody is bound to it.
    public void Stop()
    {
        if (_process is { } process)
        {
            _process = null;
            Assert.That(process.WaitForExit(20_000), Is.True, "the worker ends when the app is gone");
            process.Dispose();
        }
    }

    private sealed class Deadly(Stream inner, int requests, Action kill) : Stream
    {
        private int _left = requests;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        // The channel writes a message at a time, followed by an empty body.
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > 0 && --_left <= 0)
            {
                kill();
            }

            inner.Write(buffer);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
