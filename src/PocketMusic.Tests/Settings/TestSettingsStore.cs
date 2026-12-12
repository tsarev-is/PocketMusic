using PocketMusic.Core.Settings;

namespace PocketMusic.Tests.Settings;

internal sealed class TestSettingsStore : ISettingsStore
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public event Action<string>? Changed;
    internal Func<string, Task>? Persist { get; set; }

    public T Get<T>(SettingKey<T> key)
    {
        key.EnsurePublic();
        return _values.TryGetValue(key.Name, out var value) ? key.Parse(value) : key.Default;
    }

    public Task SetAsync<T>(SettingKey<T> key, T value)
    {
        key.EnsurePublic();
        var next = key.FormatOverride(value);
        if (_values.GetValueOrDefault(key.Name) == next) return Task.CompletedTask;
        if (next is null) _values.Remove(key.Name);
        else _values[key.Name] = next;
        Changed?.Invoke(key.Name);
        return Persist?.Invoke(key.Name) ?? Task.CompletedTask;
    }

    public void Reload()
    {
    }
}
