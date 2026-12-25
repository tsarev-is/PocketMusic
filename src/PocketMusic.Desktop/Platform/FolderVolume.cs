using System.Globalization;
using System.Runtime.InteropServices;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Tells which file system a folder lies on, by what the system knows: nothing is written into the folder. Under the mount point of a
/// disk that is not connected there is another file system, usually with an empty folder.
/// </summary>
internal static partial class FolderVolume
{
    /// <summary>
    /// Reads the file system of a folder.
    /// </summary>
    /// <param name="folder">
    /// The folder.
    /// </param>
    /// <returns>
    /// Its identity, the same after a restart, or <c>null</c> when the system does not tell.
    /// </returns>
    public static string? Of(string folder)
    {
        try
        {
            return OperatingSystem.IsLinux() ? OnLinux(folder) : OperatingSystem.IsWindows() ? OnWindows(folder) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Compares the remembered file system with the present one.
    /// </summary>
    /// <param name="kept">
    /// The remembered one.
    /// </param>
    /// <param name="now">
    /// The present one.
    /// </param>
    /// <param name="isEmpty">
    /// Whether the folder is empty now.
    /// </param>
    /// <returns>
    /// <see langword="true" /> when the folder is the one that was chosen.
    /// </returns>
    public static bool IsSame(string kept, string now, Func<bool> isEmpty) =>
        // Another part of the same disk with music in it: a system rolled back to a snapshot, for example. An empty one is a mount point.
        kept == now || kept.Split(' ')[0] == now.Split(' ')[0] && !isEmpty();

    /// <summary>
    /// Finds a mount in the list of the system.
    /// </summary>
    /// <param name="mounts">
    /// The lines of <c>mountinfo</c>.
    /// </param>
    /// <param name="id">
    /// The number of the mount.
    /// </param>
    /// <param name="uuidOf">
    /// Finds the identifier of a disk by its device.
    /// </param>
    /// <returns>
    /// The file system and the part of it that is mounted, separated by a space.
    /// </returns>
    internal static string? Find(IEnumerable<string> mounts, long id, Func<string, string?> uuidOf)
    {
        var prefix = id.ToString(CultureInfo.InvariantCulture) + " ";
        if (mounts.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?.Split(' ') is not { Length: > 6 } parts)
            return null;
        // A changing number of optional fields ends with a dash. Spaces inside a field are written as a code.
        var dash = Array.IndexOf(parts, "-", 6);
        if (dash < 0 || dash + 2 >= parts.Length)
            return null;
        var (type, source, root) = (parts[dash + 1], parts[dash + 2], parts[3]);
        // The name of a device changes with the order the disks are connected in, its identifier does not.
        var disk = !source.StartsWith("/dev/", StringComparison.Ordinal) ? $"{type}:{source}" : uuidOf(source) is { } uuid ? $"uuid:{uuid}" : $"device:{source}";
        return $"{disk} {root}";
    }

    private static string? OnLinux(string folder)
    {
        using var handle = FolderHandle.Open(folder);
        if (handle.IsInvalid)
            return null;
        const string field = "mnt_id:";
        var line = File.ReadLines($"/proc/self/fdinfo/{handle.DangerousGetHandle()}").FirstOrDefault(text => text.StartsWith(field, StringComparison.Ordinal));
        return line is not null && long.TryParse(line.AsSpan(field.Length).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? Find(File.ReadLines("/proc/self/mountinfo"), id, UuidOf) : null;
    }

    private static string? UuidOf(string device)
    {
        const string names = "/dev/disk/by-uuid";
        if (!Directory.Exists(names))
            return null;
        var target = Target(device);
        return Directory.EnumerateFileSystemEntries(names).FirstOrDefault(name => Target(name) == target) is { } found ? Path.GetFileName(found) : null;
    }

    private static string Target(string path) => File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;

    private static string? OnWindows(string folder)
    {
        var root = new char[1024];
        return VolumePath(folder, root, root.Length) && VolumeInformation(new string(root).TrimEnd('\0'), 0, 0, out var serial, 0, 0, 0, 0)
            ? string.Create(CultureInfo.InvariantCulture, $"serial:{serial:x8} /") : null;
    }

    [LibraryImport("kernel32", EntryPoint = "GetVolumePathNameW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VolumePath(string path, [Out] char[] root, int length);

    [LibraryImport("kernel32", EntryPoint = "GetVolumeInformationW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VolumeInformation(string root, nint name, int nameLength, out uint serial, nint longest, nint flags, nint system, int systemLength);
}
