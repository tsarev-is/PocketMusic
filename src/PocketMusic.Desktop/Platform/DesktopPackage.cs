using System.Diagnostics;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Updates;
using PocketMusic.Settings;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// How the app came to this computer. Only an AppImage and what the installer has put in place can be replaced by a later version; a
/// build in a folder is the business of whoever has built it.
/// </summary>
/// <param name="Path">
/// The file the owner starts: the AppImage, or the program the installer has put in place.
/// </param>
/// <param name="Source">
/// The releases with its updates.
/// </param>
internal sealed record DesktopPackage(string Path, AppUpdateSource Source)
{
    private readonly (long, DateTime) _stamp = StampOf(Path);

    /// <summary>
    /// Gets a value indicating whether the file this process was started from still stands in its place, and not another one of that name.
    /// </summary>
    internal bool IsInPlace => File.Exists(Path) && StampOf(Path) == _stamp;

    private static (long, DateTime) StampOf(string path) => new FileInfo(path) is { Exists: true } file ? (file.Length, file.LastWriteTimeUtc) : default;

    /// <summary>
    /// The file the uninstaller of Windows is in; it stands beside an installed program.
    /// </summary>
    internal const string Uninstaller = "Uninstall.exe";

    /// <summary>
    /// Finds out how this process was installed.
    /// </summary>
    /// <returns>
    /// The package, or <see langword="null"/> for a build in a folder.
    /// </returns>
    public static DesktopPackage? Find() => OperatingSystem.IsWindows()
        ? Environment.ProcessPath is { } program && File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, Uninstaller)) ? new(program, AppUpdateSource.Windows) : null
        : OfAppImage(Environment.GetEnvironmentVariable, AppContext.BaseDirectory);

    /// <summary>
    /// Finds the AppImage a program runs from.
    /// </summary>
    /// <param name="variable">
    /// The environment.
    /// </param>
    /// <param name="folder">
    /// The folder of the program.
    /// </param>
    /// <returns>
    /// The package, or <see langword="null"/> when it runs from none.
    /// </returns>
    internal static DesktopPackage? OfAppImage(Func<string, string?> variable, string folder)
    {
        // A program started from another AppImage, say a terminal, inherits both variables: they count only when the program is inside.
        var isInside = variable("APPDIR") is { Length: > 0 } root && folder.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);
        return isInside && variable("APPIMAGE") is { Length: > 0 } path && File.Exists(path) ? new(path, AppUpdateSource.Linux) : null;
    }
}

/// <summary>
/// Puts a downloaded version in the place of the running one and starts it.
/// </summary>
/// <param name="package">
/// The installation.
/// </param>
/// <param name="quit">
/// Ends the app; the queue and the position are saved.
/// </param>
/// <param name="logger">
/// The diagnostic log.
/// </param>
/// <param name="start">
/// Starts a program; the tests take its place.
/// </param>
internal sealed class DesktopInstaller(DesktopPackage package, Action quit, ILogger<DesktopInstaller> logger, Action<string, string[]>? start = null) : IAppInstaller
{
    /// <summary>
    /// What tells the installer of Windows to ask nothing, to wait for the end of the app and to start it again.
    /// </summary>
    internal static string[] Quietly { get; } = ["/S", "/UPDATE"];

    private readonly Action<string, string[]> _start = start ?? Start;

    /// <inheritdoc />
    public bool Install(string file)
    {
        try
        {
            if (ReferenceEquals(package.Source, AppUpdateSource.Windows))
            {
                _start(file, Quietly);
            }
            else
            {
                if (!package.IsInPlace)
                    throw new InvalidOperationException("Another file has taken the place of the app.");
                Replace(file, package.Path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            logger.LogWarning($"The update could not be installed ({exception.GetType().Name}).");
            return false;
        }

        quit();
        return true;
    }

    // The running app keeps reading its own file: the name goes over to the new one in a single step, and a full disk changes nothing.
    // A version that does not even start gives the place back.
    private void Replace(string file, string target)
    {
        var former = Core.Platform.HiddenName.Beside(target, ".pocketmusic.former");
        var part = Core.Platform.HiddenName.Beside(target, ".pocketmusic.update");
        try
        {
            using (var input = File.OpenRead(file))
            using (var output = new FileStream(part, FileMode.Create, FileAccess.Write))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }

            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(part, File.GetUnixFileMode(target) | UnixFileMode.UserExecute);
            File.Replace(part, target, former);
            try
            {
                _start(target, ["--after", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            }
            catch
            {
                File.Move(former, target, overwrite: true);
                throw;
            }

            File.Delete(former);
        }
        finally
        {
            File.Delete(part);
        }
    }

    private static void Start(string program, string[] arguments)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(program)! };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info);
    }
}
