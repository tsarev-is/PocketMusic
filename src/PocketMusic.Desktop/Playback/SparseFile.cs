using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// Files with gaps. Linux leaves the gaps free by itself; Windows fills them, unless it is told that the file is sparse.
/// </summary>
internal static partial class SparseFile
{
    private const uint SetSparse = 0x000900C4;

    /// <summary>
    /// Lets the gaps of an empty file take no space. Where the disk cannot do it, nothing changes.
    /// </summary>
    /// <param name="file">
    /// The file.
    /// </param>
    public static void Allow(SafeFileHandle file)
    {
        if (OperatingSystem.IsWindows())
            _ = DeviceIoControl(file, SetSparse, 0, 0, 0, 0, out _, 0);
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle file, uint code, nint input, uint inputSize, nint output, uint outputSize, out uint returned, nint overlapped);
}
