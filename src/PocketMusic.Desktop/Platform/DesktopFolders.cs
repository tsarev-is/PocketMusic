using PocketMusic.Composition;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Where the app keeps its data: the XDG folders on Linux, the local application data on Windows.
/// </summary>
/// <param name="Data">
/// The library database, the secrets, the copies: what must not be lost.
/// </param>
/// <param name="Config">
/// The settings of this computer.
/// </param>
/// <param name="Cache">
/// What can be made again.
/// </param>
internal sealed record DesktopFolders(string Data, string Config, string Cache)
{
    private const string Name = "pocket-music";

    /// <summary>
    /// Finds the folders of this computer.
    /// </summary>
    /// <returns>
    /// The folders; they may not exist yet.
    /// </returns>
    public static DesktopFolders Find() => OperatingSystem.IsWindows()
        ? OnWindows(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
        : OnLinux(Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// The folders of the XDG base directory specification.
    /// </summary>
    /// <param name="variable">
    /// Reads a variable of the environment.
    /// </param>
    /// <param name="home">
    /// The home folder.
    /// </param>
    /// <returns>
    /// The folders.
    /// </returns>
    internal static DesktopFolders OnLinux(Func<string, string?> variable, string home)
    {
        // The specification tells to ignore a relative path.
        string Base(string name, params string[] usual) =>
            variable(name) is { Length: > 0 } path && Path.IsPathFullyQualified(path) ? path : Path.Combine([home, .. usual]);
        return new(Path.Combine(Base("XDG_DATA_HOME", ".local", "share"), Name), Path.Combine(Base("XDG_CONFIG_HOME", ".config"), Name),
            Path.Combine(Base("XDG_CACHE_HOME", ".cache"), Name));
    }

    /// <summary>
    /// The folders below the local application data of Windows.
    /// </summary>
    /// <param name="local">
    /// <c>%LOCALAPPDATA%</c>.
    /// </param>
    /// <returns>
    /// The folders.
    /// </returns>
    internal static DesktopFolders OnWindows(string local)
    {
        var root = Path.Combine(local, "PocketMusic");
        return new(Path.Combine(root, "data"), Path.Combine(root, "config"), Path.Combine(root, "cache"));
    }

    /// <summary>
    /// The private folders in the layout every head of the app shares.
    /// </summary>
    public AppFolders App => new(Data, Path.Combine(Data, "local"), Cache);

    /// <summary>
    /// The collection the app keeps for itself when the owner's folder is an ordinary folder with music: the incoming files, the
    /// playlists and the backups never go into it.
    /// </summary>
    public string Collection => Path.Combine(Data, "collection");

    /// <summary>
    /// Creates the folders, readable by the owner only.
    /// </summary>
    public void Create()
    {
        foreach (var folder in new[] { Data, Config, Cache, App.NoBackup })
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(folder);
            else
                Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
