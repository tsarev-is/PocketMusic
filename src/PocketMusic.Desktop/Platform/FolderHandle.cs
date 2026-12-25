using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// An open folder, which .NET does not offer: for the disk it lies on and for writing its names to that disk.
/// </summary>
internal static partial class FolderHandle
{
    private const int CloseOnExec = 0x80000;

    /// <summary>
    /// Opens a folder on Linux. A disk that is mounted on demand is there after it.
    /// </summary>
    /// <param name="folder">
    /// Its path.
    /// </param>
    /// <returns>
    /// The handle, invalid when the folder cannot be opened.
    /// </returns>
    public static SafeFileHandle Open(string folder) => new(OpenPath(folder, CloseOnExec), ownsHandle: true);

    /// <summary>
    /// Writes the names in a folder to the disk, so that a new file is found after a power cut as well.
    /// </summary>
    /// <param name="folder">
    /// Its path.
    /// </param>
    public static void Flush(string folder)
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var handle = Open(folder);
        // Some file systems do not offer it for folders; their files are flushed all the same.
        if (!handle.IsInvalid)
            _ = Sync(handle);
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenPath(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync")]
    private static partial int Sync(SafeFileHandle handle);
}
