using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Sync;

/// <summary>
/// What a paired device takes part in. Everything is on until the owner says otherwise; a thing goes over only when both devices allow it.
/// </summary>
/// <param name="settings">
/// The settings of the app.
/// </param>
public sealed class SyncSwitches(ISettingsStore settings)
{
    /// <summary>
    /// Whether the two exchange by themselves.
    /// </summary>
    /// <param name="device">
    /// The ID of the other device.
    /// </param>
    /// <returns>
    /// The setting.
    /// </returns>
    public static SettingKey<bool> Auto(string device) => Key("auto", device);

    /// <summary>
    /// Whether what was played on one device goes on at the same second on the other.
    /// </summary>
    /// <param name="device">
    /// The ID of the other device.
    /// </param>
    /// <returns>
    /// The setting.
    /// </returns>
    public static SettingKey<bool> Playback(string device) => Key("playback", device);

    /// <summary>
    /// Whether both show the same generated lists.
    /// </summary>
    /// <param name="device">
    /// The ID of the other device.
    /// </param>
    /// <returns>
    /// The setting.
    /// </returns>
    public static SettingKey<bool> Mixes(string device) => Key("mixes", device);

    /// <summary>
    /// Whether the files of the music are copied.
    /// </summary>
    /// <param name="device">
    /// The ID of the other device.
    /// </param>
    /// <returns>
    /// The setting.
    /// </returns>
    public static SettingKey<bool> Music(string device) => Key("music", device);

    internal bool IsOn(SettingKey<bool> key) => settings.Get(key);

    private static SettingKey<bool> Key(string name, string device) =>
        new($"sync.{name}.{device}", true, value => !bool.TryParse(value, out var on) || on, value => value ? "true" : "false");
}
