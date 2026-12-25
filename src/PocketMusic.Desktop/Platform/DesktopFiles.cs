using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// The files of this computer. The music may lie on another disk than the data of the app: a file is copied there and removed here.
/// Nothing is written into the chosen folder while its disk is not connected.
/// </summary>
/// <param name="storage">
/// The folder with the music.
/// </param>
internal partial class DesktopFiles(DesktopStorage storage) : LocalFileSystem
{
    /// <inheritdoc />
    public override FileStream OpenWrite(string path, bool truncate = true)
    {
        CheckFolder(path);
        return base.OpenWrite(path, truncate);
    }

    /// <inheritdoc />
    public override FileStream OpenNew(string path)
    {
        CheckFolder(path);
        return base.OpenNew(path);
    }

    /// <inheritdoc />
    public override void CreateDirectory(string path)
    {
        CheckFolder(path);
        base.CreateDirectory(path);
    }

    /// <inheritdoc />
    public override void Replace(string from, string to)
    {
        CheckFolder(to);
        base.Replace(from, to);
    }

    /// <inheritdoc />
    public override void Move(string from, string to)
    {
        CheckFolder(to);
        try
        {
            Rename(from, to);
        }
        catch (IOException) when (File.Exists(from) && !File.Exists(to) && Directory.Exists(Path.GetDirectoryName(to)))
        {
            MoveByCopy(from, to);
        }
    }

    /// <summary>
    /// Gives a file another name on the same disk.
    /// </summary>
    /// <param name="from">
    /// Its path.
    /// </param>
    /// <param name="to">
    /// Its new path.
    /// </param>
    protected virtual void Rename(string from, string to) => base.Move(from, to);

    private void CheckFolder(string path)
    {
        if (storage.Folder is { } folder && CollectionPaths.IsInside(path, folder) && !storage.IsMounted)
            throw new IOException("The disk with the music folder is not connected.");
    }

    // The source goes only when the copy is complete, on the disk and in its place, and only if it is still the file that was copied.
    private void MoveByCopy(string from, string to)
    {
        var part = HiddenName.Beside(to, ".pocketmusic.move");
        // While it is open nobody writes into it on Windows; elsewhere a change shows in its size and time.
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var seen = StampOf(source);
        FileStamp copied;
        try
        {
            using (var copy = OpenNew(part))
            {
                Pump(source, copy, null, CancellationToken.None);
                copied = StampOf(copy);
            }

            if (copied.Size != seen.Size || StampOf(source) != seen || !IsSame(source, from))
                throw Changed();
            Rename(part, to);
        }
        catch
        {
            Delete(part);
            throw;
        }

        // Out of the way before the last look: whoever saves a file under this name from now on keeps it.
        var aside = HiddenName.Beside(from, ".pocketmusic.moved");
        try
        {
            FolderHandle.Flush(Path.GetDirectoryName(to)!);
            Rename(from, aside);
            if (!IsSame(source, aside) || StampOf(source) != seen)
            {
                this.PutBack(aside, from);
                throw Changed();
            }
        }
        catch
        {
            // Nothing was moved then: the copy does not stay in the place of the file.
            if (GetStamp(to) == copied)
                Delete(to);
            throw;
        }

        Delete(aside);
    }

    private static IOException Changed() => new("The file changed while it was being moved.");

    private static FileStamp StampOf(FileStream file) =>
        new(file.Length, new DateTimeOffset(File.GetLastWriteTimeUtc(file.SafeFileHandle)).ToUnixTimeMilliseconds());

    // Whether a path leads to the very file that is open.
    private static bool IsSame(FileStream file, string path)
    {
        using var other = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (OperatingSystem.IsWindows())
        {
            return Information(file.SafeFileHandle, out var first) && Information(other.SafeFileHandle, out var second)
                && (first.Volume, first.IndexHigh, first.IndexLow) == (second.Volume, second.IndexHigh, second.IndexLow);
        }

        return PlaceOf(file) is { } place && place == PlaceOf(other);
    }

    // The times are pairs of 32-bit numbers in the system.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation
    {
        public uint Attributes;
        public long Created;
        public long Accessed;
        public long Written;
        public uint Volume;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public uint IndexHigh;
        public uint IndexLow;
    }

    [LibraryImport("kernel32", EntryPoint = "GetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Information(SafeFileHandle handle, out FileInformation information);
}
