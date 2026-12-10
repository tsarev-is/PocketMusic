using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// Atomically commits private journal entries. Callers hold their operation lock while reading or writing.
/// </summary>
internal sealed class DocumentJournalFiles<T>(string directory, string prefix, Func<BinaryReader, T> read,
    Action<BinaryWriter, T> write, ILogger? logger)
{
    private Dictionary<string, T>? _entries;

    public Dictionary<string, T> Entries
    {
        get
        {
            if (_entries is not null) return _entries;
            var entries = new Dictionary<string, T>();
            if (Directory.Exists(directory))
            {
                foreach (var journal in Directory.EnumerateFiles(directory, prefix + "*").Where(p => !p.EndsWith(".new", StringComparison.Ordinal)))
                {
                    try
                    {
                        using var reader = new BinaryReader(File.OpenRead(journal));
                        entries[journal] = read(reader);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
                    {
                        logger?.LogWarning(e, "Could not read private storage journal {Journal}. Keeping it for recovery.", journal);
                    }
                }
            }
            return _entries = entries;
        }
    }

    public string NewPath() => Path.Combine(directory, prefix + "-" + Guid.NewGuid().ToString("N"));

    public void Save(string journal, T entry)
    {
        var entries = Entries;
        Directory.CreateDirectory(directory);
        var next = journal + ".new";
        using (var stream = File.Create(next))
        using (var writer = new BinaryWriter(stream))
        {
            write(writer, entry);
            writer.Flush();
            stream.Flush(true);
        }
        File.Move(next, journal, overwrite: true);
        entries[journal] = entry;
    }

    public void Close(string journal)
    {
        File.Delete(journal);
        Entries.Remove(journal);
    }
}
