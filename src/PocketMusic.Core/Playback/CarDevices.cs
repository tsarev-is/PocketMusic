using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Playback;

/// <summary>
/// A Bluetooth output identified only within this installation. A missing answer means the owner has not decided yet.
/// </summary>
public sealed record CarDevice(string Id, string Name, bool Candidate, bool? IsCar);

internal sealed record DeviceAnswer(string Id, string Name, bool IsCar);
internal sealed record CarPreferences(DeviceAnswer[] Answers);

[JsonSerializable(typeof(CarPreferences))]
internal partial class CarJson : JsonSerializerContext;

/// <summary>
/// Keeps the installation salt outside the library and remembers both positive and negative answers in the library.
/// </summary>
public sealed partial class CarDevices(ISettingsStore settings, IAppSettings installation)
{
    private const string SaltKey = "car.salt";
    private static readonly SettingKey<bool> Automatic = new("car.automatic", false, value => value == "true", value => value ? "true" : "false");
    private static readonly SettingKey<bool> ProfileCreated = new("car.profile_created", false, value => value == "true", value => value ? "true" : "false");
    private static readonly CarPreferences Empty = new([]);
    private static readonly SettingKey<CarPreferences> Devices = new("car.devices", Empty, Parse,
        value => JsonSerializer.Serialize(value, CarJson.Default.CarPreferences));
    private readonly SemaphoreSlim _edits = new(1, 1);
    private readonly Lazy<string> _salt = new(() =>
    {
        if (installation.Get(SaltKey) is { Length: > 0 } saved) return saved;
        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        installation.Set(SaltKey, salt);
        return salt;
    });

    public bool Enabled => settings.Get(Automatic);
    public Task SetEnabledAsync(bool enabled) => SaveAsync(Automatic, enabled);
    public IReadOnlyList<CarDevice> Cars => settings.Get(Devices).Answers.Where(a => a.IsCar)
        .Select(a => new CarDevice(a.Id, a.Name, false, true)).ToArray();

    // Some devices use the address as their display name. Keep it out of both settings and the journal.
    [GeneratedRegex(@"(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Address();

    public static string DisplayName(string? name) =>
        string.IsNullOrWhiteSpace(name) || Address().IsMatch(name) ? "Bluetooth" : name;

    public CarDevice? Identify(bool granted, string? address, string? name, int deviceClass)
    {
        if (!granted || address is not { Length: 17 } || !Address().IsMatch(address)
            || address is "02:00:00:00:00:00" or "00:00:00:00:00:00") return null;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_salt.Value + address.ToUpperInvariant())));
        var answer = settings.Get(Devices).Answers.FirstOrDefault(a => a.Id == id);
        // Bluetooth Class of Device: Audio/Video, Car Audio or Hands-Free.
        return new(id, DisplayName(name), deviceClass is 0x420 or 0x408, answer?.IsCar);
    }

    // With multiple A2DP sinks, prefer a known car, then an unanswered candidate. Keep ties stable across route changes.
    public static CarDevice? SelectConnected(IEnumerable<CarDevice> devices, CarDevice? previous) =>
        devices.OrderByDescending(device => device.IsCar == true)
            .ThenByDescending(device => device is { Candidate: true, IsCar: null })
            .ThenByDescending(device => device.Id == previous?.Id)
            .FirstOrDefault();

    public static OutputDevice Output(string? name, CarDevice? device) =>
        new(device?.IsCar == true ? OutputKind.Car : OutputKind.Bluetooth, DisplayName(name));

    public Task AnswerAsync(CarDevice device, bool isCar) => EditAsync(device.Id, new(device.Id, device.Name, isCar));
    public Task RemoveAsync(string id) => EditAsync(id, null);

    private async Task EditAsync(string id, DeviceAnswer? answer)
    {
        await _edits.WaitAsync().ConfigureAwait(false);
        try
        {
            var saved = settings.Get(Devices);
            var answers = saved.Answers.Where(a => a.Id != id).ToList();
            if (answer is not null) answers.Add(answer);
            Task SaveAnswers() => SaveAsync(Devices, new(answers.ToArray()));
            // The marker survives backups independently of the devices, including when a flat curve has no stored override.
            if (answer?.IsCar == true && !settings.Get(ProfileCreated))
                await SaveAsync(EqualizerSettings.Car, settings.Get(EqualizerSettings.Bluetooth),
                    () => SaveAsync(ProfileCreated, true, SaveAnswers)).ConfigureAwait(false);
            else
                await SaveAnswers().ConfigureAwait(false);
        }
        finally
        {
            _edits.Release();
        }
    }

    // SetAsync updates the cache before persistence. Unwind every step of a failed first confirmation in reverse order.
    private async Task SaveAsync<T>(SettingKey<T> key, T value, Func<Task>? next = null)
    {
        var previous = settings.Get(key);
        try
        {
            await settings.SetAsync(key, value).ConfigureAwait(false);
            if (next is not null) await next().ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            try
            {
                await settings.SetAsync(key, previous).ConfigureAwait(false);
            }
            catch (Exception rollback) when (rollback is not OutOfMemoryException)
            {
                throw new AggregateException(failure, rollback);
            }
            throw;
        }
    }

    private static CarPreferences Parse(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize(json, CarJson.Default.CarPreferences) is { Answers: { Length: > 0 } answers } value
                && answers.All(a => a is { Id.Length: 64, Name.Length: > 0 })) return value;
        }
        catch (JsonException) { }
        return Empty;
    }
}
