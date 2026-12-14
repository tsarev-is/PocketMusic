using System.Globalization;
using System.Runtime.InteropServices;

namespace PocketMusic.Core.Platform;

/// <summary>
/// Publishes a temporary file with a no-replace rename where the file system supports it.
/// </summary>
public static class AtomicRename
{
    private const int AtFdCwd = -100;
    private const uint NoReplace = 1;
    private const int NoEntry = 2;
    private const int AccessDenied = 13;
    private const int Exists = 17;
    private const int CrossDevice = 18;
    private const int InvalidArgument = 22;
    private const int TooManyLinks = 31;
    private const int NotImplemented = 38;
    private const int NotSupported = 95;
    private const int NotPermitted = 1;
    private static readonly Lock CheckedRenameGate = new();

    /// <summary>
    /// Reports the attempted rename paths for the device probe.
    /// </summary>
    public static Action<string>? Observer { get; set; }

    /// <summary>
    /// Moves a file to a destination that must not already exist.
    /// </summary>
    /// <remarks>
    /// Android shared storage may reject both no-replace rename and hard links. In that case the destination is checked
    /// immediately before a plain atomic rename. The app serializes this fallback, and publication reserves the target path
    /// in its journal. An external writer can still create the destination in the small check-to-rename window.
    /// </remarks>
    public static void Move(string from, string to)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
        {
            Observer?.Invoke("file-move");
            File.Move(from, to, overwrite: false);
            return;
        }

        MoveUnix(from, to, TryRenameNoReplace,
            (source, target) => Link(source, target) == 0 ? 0 : Marshal.GetLastPInvokeError(),
            (source, target) => Rename(source, target) == 0 ? 0 : Marshal.GetLastPInvokeError());
    }

    internal static void MoveUnix(string from, string to, Func<string, string, int> renameNoReplace,
        Func<string, string, int> link, Func<string, string, int> rename)
    {
        var error = renameNoReplace(from, to);
        if (error == 0)
        {
            Observer?.Invoke("renameat2");
            return;
        }

        if (error is not (InvalidArgument or NotImplemented or NotSupported or NotPermitted or AccessDenied))
        {
            Observer?.Invoke(FormattableString.Invariant($"renameat2 failed (errno {error})"));
            Throw(error, from, to);
        }

        Observer?.Invoke(FormattableString.Invariant($"renameat2 refused (errno {error}), link"));
        error = link(from, to);
        if (error == 0)
        {
            // Both names point at the same bytes. Publication reconciliation handles a crash before unlink.
            File.Delete(from);
            Observer?.Invoke("link");
            return;
        }

        if (error is not (InvalidArgument or NotImplemented or NotSupported or NotPermitted or AccessDenied or CrossDevice or TooManyLinks))
            Throw(error, from, to);

        Observer?.Invoke(FormattableString.Invariant($"link refused (errno {error}), checked rename"));
        lock (CheckedRenameGate)
        {
            if (DestinationExists(to)) Throw(Exists, from, to);
            error = rename(from, to);
            if (error != 0) Throw(error, from, to);
        }
        Observer?.Invoke("checked rename");
    }

    internal static bool DestinationExists(string path)
    {
        try
        {
            // Unlike a file existence check, this also rejects directories and dangling symlinks.
            _ = File.GetAttributes(path);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static int TryRenameNoReplace(string from, string to)
    {
        try
        {
            return RenameAt2(AtFdCwd, from, AtFdCwd, to, NoReplace) == 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        catch (EntryPointNotFoundException)
        {
            return NotImplemented;
        }
    }

    private static void Throw(int error, string from, string to)
    {
        throw error switch
        {
            Exists => new IOException("The file already exists: " + to),
            NoEntry => new FileNotFoundException("The file to move is gone.", from),
            AccessDenied or NotPermitted => new UnauthorizedAccessException("Access denied: " + to),
            _ => new IOException("Renaming failed (errno " + error.ToString(CultureInfo.InvariantCulture) + "): " + to),
        };
    }

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int RenameAt2(int oldDirectory, string oldPath, int newDirectory, string newPath, uint flags);

    [DllImport("libc", EntryPoint = "link", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Link(string oldPath, string newPath);

    [DllImport("libc", EntryPoint = "rename", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Rename(string oldPath, string newPath);
}
