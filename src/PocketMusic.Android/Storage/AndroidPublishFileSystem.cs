using Android.OS;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// The publication file system on Android: the copy flushes to the disk (<c>FileStream.Flush(true)</c>), a rename never
/// replaces a file (<c>File.Move(…, overwrite: false)</c>), free space comes from <c>StatFs</c>.
/// </summary>
internal sealed class AndroidPublishFileSystem : LocalFileSystem
{
    /// <inheritdoc />
    public override long GetFreeSpace(string path)
    {
        var current = Path.GetDirectoryName(Path.GetFullPath(path));
        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
        {
            current = Path.GetDirectoryName(current);
        }

        if (string.IsNullOrEmpty(current))
        {
            return long.MaxValue;
        }

        using var stat = new StatFs(current);
        return stat.AvailableBytes;
    }
}
