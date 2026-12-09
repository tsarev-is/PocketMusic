using System.Runtime.InteropServices;

namespace PocketMusic.Core.Platform;

/// <summary>
/// Renames a file so that an existing file at the destination is never replaced, even by a file that appears at the very moment
/// of the rename: <c>renameat2(RENAME_NOREPLACE)</c>, then <c>link</c> + <c>unlink</c> where the file system lacks it.
/// </summary>
public static class AtomicRename
{
    private const int AtFdCwd = -100;
    private const uint NoReplace = 1;
    private const int NoEntry = 2;
    private const int AccessDenied = 13;
    private const int Exists = 17;
    private const int InvalidArgument = 22;
    private const int NotImplemented = 38;
    private const int NotSupported = 95;
    private const int NotPermitted = 1;

    /// <summary>
    /// Moves a file without ever replacing the destination.
    /// </summary>
    /// <param name="from">
    /// Existing file.
    /// </param>
    /// <param name="to">
    /// Destination that must not exist.
    /// </param>
    /// <exception cref="IOException">
    /// The destination exists, or the file system cannot rename without replacing; the source is left as it was.
    /// </exception>
    /// <summary>
    /// Told which way a rename went (<c>renameat2</c>, <c>link</c>, <c>file-move</c>) and why a way was left; for the device check of the file system.
    /// </summary>
    public static Action<string>? Observer { get; set; }

    public static void Move(string from, string to)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
        {
            Observer?.Invoke("file-move");
            File.Move(from, to, overwrite: false);
            return;
        }

        int error;
        try
        {
            if (RenameAt2(AtFdCwd, from, AtFdCwd, to, NoReplace) == 0)
            {
                Observer?.Invoke("renameat2");
                return;
            }

            error = Marshal.GetLastPInvokeError();
        }
        catch (EntryPointNotFoundException)
        {
            // The C library of this system has no renameat2.
            error = NotImplemented;
        }

        if (error is InvalidArgument or NotImplemented or NotSupported or NotPermitted)
        {
            Observer?.Invoke("renameat2 refused (errno " + error.ToString(System.Globalization.CultureInfo.InvariantCulture) + "), link");
            MoveByLink(from, to);
            return;
        }

        Observer?.Invoke("renameat2 failed (errno " + error.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
        Throw(error, from, to);
    }

    private static void MoveByLink(string from, string to)
    {
        if (Link(from, to) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is InvalidArgument or NotImplemented or NotSupported or NotPermitted)
            {
                throw new IOException("This file system cannot rename a file without replacing an existing one: " + to);
            }

            Throw(error, from, to);
        }

        // Both names point to the same bytes now; dropping the old name is the only step left.
        File.Delete(from);
    }

    private static void Throw(int error, string from, string to)
    {
        throw error switch
        {
            Exists => new IOException("The file already exists: " + to),
            NoEntry => new FileNotFoundException("The file to move is gone.", from),
            AccessDenied => new UnauthorizedAccessException("Access denied: " + to),
            _ => new IOException("Renaming failed (errno " + error.ToString(System.Globalization.CultureInfo.InvariantCulture) + "): " + to),
        };
    }

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int RenameAt2(int oldDirectory, string oldPath, int newDirectory, string newPath, uint flags);

    [DllImport("libc", EntryPoint = "link", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Link(string oldPath, string newPath);
}
