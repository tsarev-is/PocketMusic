using System.Text.Json;
using System.Text.Json.Serialization;
using PocketMusic.Core.Platform;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// The settings of this computer in one JSON file. A file that cannot be read is set aside and the usual values are taken.
/// </summary>
internal sealed partial class FileSettings : IAppSettings
{
    private readonly string _path;
    private readonly Lock _gate = new();
    private SortedDictionary<string, string> _values;

    /// <summary>
    /// Reads the settings.
    /// </summary>
    /// <param name="path">
    /// The file; it may not exist yet.
    /// </param>
    public FileSettings(string path)
    {
        _path = path;
        _values = Read();
    }

    /// <inheritdoc />
    public string? Get(string key)
    {
        lock (_gate)
            return _values.GetValueOrDefault(key);
    }

    /// <inheritdoc />
    public void Set(string key, string value) => Set((key, value));

    /// <summary>
    /// Saves settings that belong together: the file gets all of them or none.
    /// </summary>
    /// <param name="settings">
    /// The keys with their values.
    /// </param>
    public void Set(params ReadOnlySpan<(string Key, string Value)> settings)
    {
        lock (_gate)
        {
            var values = new SortedDictionary<string, string>(_values, StringComparer.Ordinal);
            var changed = false;
            foreach (var (key, value) in settings)
            {
                changed |= values.GetValueOrDefault(key) != value;
                values[key] = value;
            }

            if (!changed)
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            using (var stream = File.Create(temporary))
            {
                JsonSerializer.Serialize(stream, values, SettingsJson.Default.SortedDictionaryStringString);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _path, overwrite: true);
            // Only what the file holds is known: a value that was not written is not taken for the saved one when it is set again.
            _values = values;
        }
    }

    private SortedDictionary<string, string> Read()
    {
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize(File.ReadAllBytes(_path), SettingsJson.Default.SortedDictionaryStringString) is { } values)
                return new(values, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            File.Move(_path, _path + ".damaged", overwrite: true);
        }

        return new(StringComparer.Ordinal);
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(SortedDictionary<string, string>))]
    private sealed partial class SettingsJson : JsonSerializerContext;
}
