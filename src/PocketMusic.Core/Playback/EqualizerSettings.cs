using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The kinds of output that keep a setting of their own: the segments «Динамик», «Наушники», «Bluetooth», «Машина».
/// </summary>
public enum EqualizerProfile
{
    /// <summary>
    /// The speaker of the phone.
    /// </summary>
    Speaker,

    /// <summary>
    /// Wired headphones and other wired outputs.
    /// </summary>
    Wired,

    /// <summary>
    /// Bluetooth devices.
    /// </summary>
    Bluetooth,

    /// <summary>
    /// Bluetooth devices the owner has confirmed as cars.
    /// </summary>
    Car,
}

/// <summary>
/// The settings of the equalizer: <c>playback.eq.*</c>.
/// </summary>
public static class EqualizerSettings
{
    /// <summary>
    /// Whether the equalizer is on; off after installation and after an update from a version without it.
    /// </summary>
    public static readonly SettingKey<bool> Enabled = Flag("playback.eq.enabled");

    /// <summary>
    /// «Одна настройка для всех»: the curve for every output while it is on, <see langword="null"/> while each output has its own.
    /// The switch and its curve are one value, so they are saved in one write.
    /// </summary>
    public static readonly SettingKey<EqualizerCurve?> Shared = new("playback.eq.shared", null,
        EqualizerCurve.TryParse, value => value?.ToJson() ?? "");

    /// <summary>
    /// The curve of the speaker of the phone.
    /// </summary>
    public static readonly SettingKey<EqualizerCurve> Speaker = Curve("playback.eq.speaker");

    /// <summary>
    /// The curve of wired headphones.
    /// </summary>
    public static readonly SettingKey<EqualizerCurve> Wired = Curve("playback.eq.wired");

    /// <summary>
    /// The curve of Bluetooth devices.
    /// </summary>
    public static readonly SettingKey<EqualizerCurve> Bluetooth = Curve("playback.eq.bluetooth");

    /// <summary>
    /// The curve shared by confirmed cars, initialized on the first confirmation.
    /// </summary>
    public static readonly SettingKey<EqualizerCurve> Car = Curve("playback.eq.car");

    /// <summary>
    /// Every key of the equalizer.
    /// </summary>
    public static IReadOnlySet<string> Names { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Enabled.Name, Shared.Name, Speaker.Name, Wired.Name, Bluetooth.Name, Car.Name,
    };

    /// <summary>
    /// The setting an output plays with.
    /// </summary>
    /// <param name="output">
    /// The kind of output; other outputs (USB, line out) use the setting of wired headphones.
    /// </param>
    /// <returns>
    /// The profile.
    /// </returns>
    public static EqualizerProfile ProfileOf(OutputKind output) => output switch
    {
        OutputKind.Car => EqualizerProfile.Car,
        OutputKind.Speaker => EqualizerProfile.Speaker,
        OutputKind.Bluetooth => EqualizerProfile.Bluetooth,
        _ => EqualizerProfile.Wired,
    };

    /// <summary>
    /// The key of the curve of a profile, without «Одна настройка для всех».
    /// </summary>
    /// <param name="profile">
    /// The profile.
    /// </param>
    /// <returns>
    /// The key.
    /// </returns>
    public static SettingKey<EqualizerCurve> KeyOf(EqualizerProfile profile) => profile switch
    {
        EqualizerProfile.Car => Car,
        EqualizerProfile.Speaker => Speaker,
        EqualizerProfile.Bluetooth => Bluetooth,
        _ => Wired,
    };

    /// <summary>
    /// The curve a profile edits and plays with: the shared one while «Одна настройка для всех» is on.
    /// </summary>
    /// <param name="settings">
    /// The settings.
    /// </param>
    /// <param name="profile">
    /// The profile.
    /// </param>
    /// <returns>
    /// The curve.
    /// </returns>
    public static EqualizerCurve CurveOf(ISettingsStore settings, EqualizerProfile profile) =>
        settings.Get(Shared) ?? settings.Get(KeyOf(profile));

    /// <summary>
    /// Saves the curve a profile edits: the shared one while «Одна настройка для всех» is on.
    /// </summary>
    /// <param name="settings">
    /// The settings.
    /// </param>
    /// <param name="profile">
    /// The profile.
    /// </param>
    /// <param name="curve">
    /// The curve.
    /// </param>
    /// <returns>
    /// A task that completes when the setting is saved.
    /// </returns>
    public static Task SaveCurveAsync(ISettingsStore settings, EqualizerProfile profile, EqualizerCurve curve) =>
        settings.Get(Shared) is not null ? settings.SetAsync(Shared, curve) : settings.SetAsync(KeyOf(profile), curve);

    /// <summary>
    /// The curve the effect plays with on an output.
    /// </summary>
    /// <param name="settings">
    /// The settings.
    /// </param>
    /// <param name="output">
    /// The current output.
    /// </param>
    /// <returns>
    /// The curve, or <see langword="null"/> while the equalizer is off.
    /// </returns>
    public static EqualizerCurve? Effective(ISettingsStore settings, OutputKind output) =>
        settings.Get(Enabled) ? CurveOf(settings, ProfileOf(output)) : null;

    internal static string? Normalize(string key, string? value)
    {
        if (value is null)
            return null;
        if (key == Enabled.Name)
            return Normalize(Enabled, value);
        if (key == Shared.Name)
            return Normalize(Shared, value);
        foreach (var curve in (SettingKey<EqualizerCurve>[])[Speaker, Wired, Bluetooth, Car])
            if (key == curve.Name)
                return Normalize(curve, value);
        return value;
    }

    private static string? Normalize<T>(SettingKey<T> key, string value) => key.FormatOverride(key.Parse(value));

    private static SettingKey<bool> Flag(string name) =>
        new(name, false, value => value == "true", value => value ? "true" : "false");

    private static SettingKey<EqualizerCurve> Curve(string name) =>
        new(name, EqualizerCurve.Flat, EqualizerCurve.Parse, value => value.ToJson());
}
