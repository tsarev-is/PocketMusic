using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// The folder with the music the owner chose. A folder that is a collection of Pocket Music itself (copied from the phone, for
/// example) is used as one; for any other folder the app keeps its incoming files, playlists and backups in its own data.
/// </summary>
internal sealed class DesktopStorage : IStorageAccess
{
    /// <summary>
    /// The key of the chosen folder among the settings of this computer.
    /// </summary>
    public const string FolderKey = "desktop.music-folder";

    /// <summary>
    /// The key of the file system the chosen folder lay on.
    /// </summary>
    public const string VolumeKey = "desktop.music-folder-volume";

    private readonly Lock _gate = new();
    private readonly FileSettings _settings;
    private readonly Func<string, string?> _volumeOf;
    private readonly string _own;
    private readonly ILogger<DesktopStorage> _logger;
    private volatile Place _place;
    private bool _wasThere;

    private sealed record Place(string? Folder, string? Volume, bool Seen, string Collection, string Library);

    /// <summary>
    /// Reads the chosen folder.
    /// </summary>
    /// <param name="settings">
    /// The settings of this computer.
    /// </param>
    /// <param name="own">
    /// The collection the app keeps for itself.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="volumeOf">
    /// Tells the file system of a folder; <c>null</c> asks the system.
    /// </param>
    public DesktopStorage(FileSettings settings, string own, ILogger<DesktopStorage> logger, Func<string, string?>? volumeOf = null)
    {
        _settings = settings;
        _own = own;
        _logger = logger;
        _volumeOf = volumeOf ?? FolderVolume.Of;
        _place = PlaceOf(settings.Get(FolderKey), settings.Get(VolumeKey), seen: false);
        _wasThere = IsThere();
    }

    /// <summary>
    /// Asks the owner for a folder; set by the window, which owns the dialog.
    /// </summary>
    public Func<string?, Task<string?>>? Picker { get; set; }

    /// <summary>
    /// The chosen folder, or <c>null</c> before the first choice.
    /// </summary>
    public string? Folder => _place.Folder;

    /// <inheritdoc />
    public bool HasCollectionAccess => IsThere();

    /// <inheritdoc />
    public bool IsMounted => _place.Folder is null || IsThere();

    /// <inheritdoc />
    public bool FolderIsAway => !IsMounted;

    /// <inheritdoc />
    public string CollectionRoot => _place.Collection;

    /// <inheritdoc />
    public string LibraryRoot => _place.Library;

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public async void RequestAccess()
    {
        try
        {
            if (Picker is { } pick && await pick(Folder) is { } folder)
                Choose(folder);
            else
                Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The folder dialog failed.");
        }
    }

    /// <summary>
    /// Writes a folder down as the chosen one before the storage exists. The same folder keeps what is known about its disk.
    /// </summary>
    /// <param name="settings">
    /// The settings of this computer.
    /// </param>
    /// <param name="folder">
    /// Its path.
    /// </param>
    public static void Remember(FileSettings settings, string folder)
    {
        folder = Normal(folder);
        if (settings.Get(FolderKey) == folder)
            return;
        settings.Set((FolderKey, folder), (VolumeKey, ""));
    }

    /// <summary>
    /// Takes a folder as the one with the music.
    /// </summary>
    /// <param name="folder">
    /// Its absolute path.
    /// </param>
    public void Choose(string folder)
    {
        folder = Normal(folder);
        // The empty place of a disk that is not connected, chosen once more, is not an empty library.
        if (folder == Folder && !IsThere() && IsEmpty(folder))
        {
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        lock (_gate)
        {
            var volume = _volumeOf(folder);
            _settings.Set((FolderKey, folder), (VolumeKey, volume ?? ""));
            _place = PlaceOf(folder, volume, seen: true);
            _wasThere = true;
        }

        _logger.LogInformation("The music folder was chosen.");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Looks whether the disk of the folder was taken away or connected again, and tells when it was.
    /// </summary>
    public void Check()
    {
        lock (_gate)
        {
            var there = IsThere();
            if (there == _wasThere)
                return;
            _wasThere = there;
            _logger.LogInformation(there ? "The music folder is there again." : "The music folder is not there: its disk is not connected.");
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private bool IsThere()
    {
        var place = _place;
        if (place.Folder is not { } folder || !Directory.Exists(folder))
            return false;
        // A system that does not tell the file system leaves only the folder itself to go by.
        var now = _volumeOf(folder);
        var known = !string.IsNullOrEmpty(place.Volume);
        if (known && now is not null && !FolderVolume.IsSame(place.Volume!, now, () => IsEmpty(folder)))
            return false;
        if (place.Seen && (known || now is null))
            return true;
        // Seen for the first time since the start: only now it shows whether the folder is a collection itself.
        lock (_gate)
        {
            if (_place == place)
            {
                _place = PlaceOf(folder, known ? place.Volume : now, seen: true);
                if (!known)
                    SaveVolume(now ?? "");
            }
        }

        return true;
    }

    // A file that cannot be written does not keep the folder away: the next start looks at its disk again.
    private void SaveVolume(string volume)
    {
        try
        {
            _settings.Set(VolumeKey, volume);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning($"The disk of the music folder was not saved ({exception.GetType().Name}).");
        }
    }

    private static bool IsEmpty(string folder)
    {
        try
        {
            return !Directory.EnumerateFileSystemEntries(folder).Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string Normal(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private Place PlaceOf(string? folder, string? volume, bool seen)
    {
        if (string.IsNullOrEmpty(folder))
            return new(null, null, seen, _own, CollectionPaths.Library(_own));
        var isCollection = Directory.Exists(CollectionPaths.Library(folder)) && Directory.Exists(Path.Combine(folder, CollectionPaths.BackupFolder));
        return isCollection ? new(folder, volume, seen, folder, CollectionPaths.Library(folder)) : new(folder, volume, seen, _own, folder);
    }
}
