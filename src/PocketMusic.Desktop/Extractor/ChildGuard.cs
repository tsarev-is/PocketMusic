using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PocketMusic.Desktop.Extractor;

/// <summary>
/// Ends a program with everything it has started when the app goes, also when the app is killed or crashes.
/// </summary>
/// <remarks>
/// On Linux the program is the leader of a session of its own, and a small shell beside it waits at a pipe only the app holds open: the
/// system closes it with the app, whatever the reason. On Windows the program belongs to a job that ends with its last handle.
/// </remarks>
internal static partial class ChildGuard
{
    // The number of the shell is the one of the program that takes its place, and of the group. An interrupt first: yt-dlp closes its files.
    private const string Script = """
        exec 3<&0 </dev/null
        (
            read -r _ <&3
            kill -s INT $$
            n=0
            while [ $n -lt 30 ] && kill -s 0 $$; do sleep 0.1; n=$((n+1)); done
            kill -s KILL -- -$$
        ) >/dev/null 2>&1 &
        exec "$@" 3<&-
        """;

    private const string Shell = "/bin/sh";
    private static readonly string? Session = OperatingSystem.IsLinux() && File.Exists(Shell)
        ? new[] { "/usr/bin/setsid", "/bin/setsid" }.FirstOrDefault(File.Exists) : null;

    private static readonly Lazy<nint> Job = new(MakeJob);

    /// <summary>
    /// The command that starts a program under the guard. Its standard input must be redirected.
    /// </summary>
    /// <param name="program">
    /// The program.
    /// </param>
    /// <param name="arguments">
    /// Its arguments.
    /// </param>
    /// <returns>
    /// The file to start and its arguments: the program itself where there is no such guard.
    /// </returns>
    public static (string File, IReadOnlyList<string> Arguments) Command(string program, IReadOnlyList<string> arguments) =>
        Session is null ? (program, arguments) : (Session, [Shell, "-c", Script, "sh", program, .. arguments]);

    /// <summary>
    /// Begins to guard a program that has just started.
    /// </summary>
    /// <param name="process">
    /// The program.
    /// </param>
    public static void Watch(Process process)
    {
        if (Session is not null)
            return;
        // Without the guard nobody reads there, and the program sees at once that nothing comes.
        process.StandardInput.Close();
        if (OperatingSystem.IsWindows() && Job.Value != 0)
            _ = AssignProcessToJobObject(Job.Value, process.Handle);
    }

    /// <summary>
    /// Lets the guard end what is left of a program.
    /// </summary>
    /// <param name="process">
    /// The program.
    /// </param>
    /// <returns>
    /// Whether there is a guard that does it.
    /// </returns>
    public static bool Release(Process process)
    {
        if (Session is null)
            return false;
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The pipe is closed all the same.
        }

        return true;
    }

    private static nint MakeJob()
    {
        const int extendedLimits = 9;
        const uint endWithLastHandle = 0x2000;
        if (!OperatingSystem.IsWindows())
            return 0;
        var job = CreateJobObject(0, 0);
        var limits = new ExtendedLimits { Flags = endWithLastHandle };
        // The handle is never closed by the app: the system closes it with the process.
        return job != 0 && SetInformationJobObject(job, extendedLimits, limits, Marshal.SizeOf<ExtendedLimits>()) ? job : 0;
    }

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION; only the flags are used.
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long ProcessTime;
        public long JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet;
        public nuint MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority;
        public uint Scheduling;
        public ulong ReadOperations;
        public ulong WriteOperations;
        public ulong OtherOperations;
        public ulong ReadBytes;
        public ulong WrittenBytes;
        public ulong OtherBytes;
        public nuint ProcessMemory;
        public nuint JobMemory;
        public nuint PeakProcessMemory;
        public nuint PeakJobMemory;
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32", EntryPoint = "CreateJobObjectW")]
    private static partial nint CreateJobObject(nint security, nint name);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int kind, in ExtendedLimits limits, int length);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);
}
