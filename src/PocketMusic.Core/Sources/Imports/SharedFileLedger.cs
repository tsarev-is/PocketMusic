namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// What the state of the activity says about the shared files that are not received yet.
/// </summary>
/// <param name="Addresses">
/// The addresses of the files; <see langword="null"/> when they are in a file, or could not be saved.
/// </param>
/// <param name="FileName">
/// The name of the file with the addresses when they are too many for the state.
/// </param>
public sealed record SavedShare(IReadOnlyList<string>? Addresses, string? FileName);

/// <summary>
/// Remembers which shared files this process has taken and which of them are received. Android may end the process in between and give the
/// share once more later: a file counts as handled only when it was received.
/// </summary>
/// <param name="folder">
/// The private folder for the lists that are too long for the state of an activity.
/// </param>
public sealed class SharedFileLedger(string folder)
{
    /// <summary>
    /// The state of an activity travels through a buffer of one megabyte that the whole process shares. More addresses than this are
    /// written to a file, and the state holds its name.
    /// </summary>
    internal const int MostSaved = 500;

    private readonly Lock _gate = new();
    private readonly HashSet<string> _taken = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private string? _fileName;
    private bool _opened;

    /// <summary>
    /// Notes that files are being received.
    /// </summary>
    /// <param name="addresses">
    /// The addresses of the files.
    /// </param>
    public void Take(IEnumerable<string> addresses)
    {
        lock (_gate)
        {
            foreach (var address in addresses)
            {
                _taken.Add(address);
                _pending.Add(address);
            }
        }
    }

    /// <summary>
    /// Notes that files were received: the app has them, or a queue on the disk does. The saved list goes with the last of them.
    /// </summary>
    /// <param name="addresses">
    /// The addresses of the files.
    /// </param>
    public void Receive(IEnumerable<string> addresses)
    {
        lock (_gate)
        {
            _pending.ExceptWith(addresses);
            if (_pending.Count == 0 && _fileName is { } name && Delete(Path.Combine(folder, name)))
            {
                _fileName = null;
            }
        }
    }

    /// <summary>
    /// Gets what the state of the activity has to say; a long list is written to its file.
    /// </summary>
    /// <returns>
    /// The files that are not received yet. Without addresses and a name the list could not be written: the share is then taken again from
    /// its intent.
    /// </returns>
    public SavedShare Save()
    {
        lock (_gate)
        {
            if (_pending.Count <= MostSaved)
            {
                return new SavedShare([.. _pending], null);
            }

            // One file for the life of the process: the state saved before names it too.
            var name = _fileName ?? Guid.NewGuid().ToString("N");
            var path = Path.Combine(folder, name);
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(path + ".part", string.Join('\0', _pending));
                File.Move(path + ".part", path, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new SavedShare(null, null);
            }

            _fileName = name;
            return new SavedShare(null, name);
        }
    }

    /// <summary>
    /// Reads the list a state names. The first call of a process also deletes the lists no state names any more.
    /// </summary>
    /// <param name="fileName">
    /// The name in the state, or <see langword="null"/> without one.
    /// </param>
    /// <returns>
    /// The files that were not received, empty when the list is gone because all were; <see langword="null"/> without a name or when the
    /// list cannot be read.
    /// </returns>
    public IReadOnlyList<string>? Open(string? fileName)
    {
        lock (_gate)
        {
            var name = Path.GetFileName(fileName);
            if (!_opened)
            {
                _opened = true;
                _fileName = string.IsNullOrEmpty(name) ? null : name;
                DeleteOthers();
            }

            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            try
            {
                var text = File.ReadAllText(Path.Combine(folder, name));
                return text.Length == 0 ? null : text.Split('\0');
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return [];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Gets the files to take when Android gives an old intent again.
    /// </summary>
    /// <param name="saved">
    /// The addresses <see cref="Save"/> gave or <see cref="Open"/> read, or <see langword="null"/> without them.
    /// </param>
    /// <param name="shared">
    /// The files of the intent.
    /// </param>
    /// <returns>
    /// The files that were not received, without those this process has taken itself.
    /// </returns>
    public IReadOnlyList<string> Again(IEnumerable<string>? saved, IEnumerable<string> shared)
    {
        lock (_gate)
        {
            return (saved ?? shared).Where(address => !_taken.Contains(address)).ToList();
        }
    }

    private void DeleteOthers()
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return;
            }

            foreach (var path in Directory.GetFiles(folder).Where(path => Path.GetFileName(path) != _fileName))
            {
                Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next start tries again.
        }
    }

    private static bool Delete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
